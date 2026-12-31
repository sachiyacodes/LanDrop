// Networking/FileReceiver.cs
// TCP listener that accepts incoming LanDrop connections and saves files

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LanDrop.Models;
using Microsoft.Extensions.Logging;

namespace LanDrop.Networking
{
    /// <summary>
    /// Raised when an incoming transfer request arrives and needs user acceptance.
    /// Set <see cref="Accepted"/> to false to reject, or populate <see cref="SaveDirectory"/>.
    /// </summary>
    public class IncomingTransferEventArgs : EventArgs
    {
        public required HelloMsg    Hello          { get; init; }
        public required string      RemoteAddress  { get; init; }
        public bool                 Accepted       { get; set; } = true;
        public string               Reason         { get; set; } = string.Empty;
        public required string      SaveDirectory  { get; set; }
    }

    /// <summary>
    /// Listens on a TCP port for incoming LanDrop transfer sessions.
    /// </summary>
    public class FileReceiver : IDisposable
    {
        internal TimeSpan NetworkReadTimeout { get; init; } = TimeSpan.FromSeconds(30);
        /// <summary>How long to wait, once every promised file is saved, for the sender to say it is done.</summary>
        internal TimeSpan SessionDoneTimeout { get; init; } = TimeSpan.FromSeconds(2);
        /// <summary>Free bytes for a folder, or null when unknown (for example a network share).</summary>
        internal Func<string, long?> GetFreeSpace { get; init; } = ReadFreeSpace;
        internal Func<string, bool> MarkReceivedFile { get; init; } = ZoneMarker.TryMark;
        internal PinGuard PinGuard { get; init; } = new();

        private const long MaxInboundFileSizeBytes = 512L * 1024 * 1024 * 1024; // 512 GiB hard cap
        private const int MaxInboundChunkPayloadBytes = 64 * 1024 * 1024; // 64 MiB frame payload cap
        private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private readonly AppSettings _settings;
        private readonly ILogger     _logger;
        private TcpListener?         _listener;
        private int                  _listeningPort;
        private CancellationTokenSource? _cts;
        private readonly object _sessionLock = new();
        private CancellationTokenSource? _sessionCts;

        // Events
        public event EventHandler<IncomingTransferEventArgs>?   IncomingTransfer;
        public event Action<TransferProgress>?                   Progress;
        public event Action<string, long, bool>?                 TransferCompleted; // (relPath, sizeBytes, success)
        public event Action?                                     SessionCompleted;
        public event Action<string>?                             TransferError;

        // Pause gate
        private readonly object _pauseLock = new();
        private TaskCompletionSource<bool>? _pauseTcs;
        private volatile bool _paused;

        public FileReceiver(AppSettings settings, ILogger<FileReceiver> logger)
        {
            _settings = settings;
            _logger   = logger;
        }

        // ── Public API ────────────────────────────────────────────────────────

        public void StartListening()
        {
            int port     = _settings.TransferPort;
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start();
            }
            catch
            {
                listener.Stop();
                throw;
            }

            _listeningPort = port;
            _listener      = listener;
            _cts           = new CancellationTokenSource();

            _ = AcceptLoopAsync(listener, _cts.Token);
            _logger.LogInformation("FileReceiver listening on TCP port {Port}.", port);
        }

        /// <summary>
        /// Move to the port in settings. The new port is opened first, so a failure leaves the old
        /// one listening. A transfer already in progress carries on.
        /// </summary>
        public void Restart()
        {
            if (_listener != null && _listeningPort == _settings.TransferPort) return;
            var oldCts      = _cts;
            var oldListener = _listener;
            StartListening();
            oldCts?.Cancel();
            oldListener?.Stop();
        }

        public void StopListening()
        {
            _cts?.Cancel();
            _listener?.Stop();
            CancelTransfer();
            Resume();
        }

        public void CancelTransfer()
        {
            lock (_sessionLock)
                _sessionCts?.Cancel();
            Resume();
        }

        public void Pause()
        {
            lock (_pauseLock)
            {
                if (!_paused)
                {
                    _paused = true;
                    _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        public void Resume()
        {
            lock (_pauseLock)
            {
                if (_paused)
                {
                    _paused = false;
                    _pauseTcs?.TrySetResult(true);
                    _pauseTcs = null;
                }
            }
        }

        private async Task WaitIfPausedAsync(CancellationToken ct)
        {
            Task? waitTask = null;
            lock (_pauseLock)
            {
                if (_paused && _pauseTcs != null)
                {
                    waitTask = _pauseTcs.Task;
                }
            }

            if (waitTask != null)
            {
                await waitTask.WaitAsync(ct);
            }
        }

        // ── Accept loop ───────────────────────────────────────────────────────

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    CancellationTokenSource sessionCts;
                    lock (_sessionLock)
                    {
                        if (_sessionCts != null || ct.IsCancellationRequested)
                        {
                            client.Dispose();
                            continue;
                        }
                        // Not linked to ct: changing the port must not cut off a running transfer.
                        sessionCts = new CancellationTokenSource();
                        _sessionCts = sessionCts;
                    }
                    _ = RunSessionAsync(client, sessionCts);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    _logger.LogWarning(ex, "Accept error.");
                }
            }
        }

        // ── Per-client handler ────────────────────────────────────────────────

        private async Task RunSessionAsync(TcpClient client, CancellationTokenSource sessionCts)
        {
            try
            {
                await HandleClientAsync(client, sessionCts.Token);
            }
            catch (Exception ex)
            {
                client.Dispose();
                _logger.LogWarning(ex, "Receive session failed.");
            }
            finally
            {
                lock (_sessionLock)
                {
                    _sessionCts = null;
                    sessionCts.Dispose();
                }
            }
        }

        private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
        {
            var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.ToString();
            _logger.LogInformation("Incoming connection from {Remote}.", remote);

            tcp.ReceiveBufferSize = _settings.SocketBufferSize;
            tcp.SendBufferSize    = _settings.SocketBufferSize;
            tcp.NoDelay = true;

            string? activeTempPath = null;
            bool transferSessionStarted = false;
            bool sessionCompletedRaised = false;
            bool failureReported = false;
            bool allReceived = false;
            int  filesPromised = 0;
            int  filesSaved = 0;
            void ReportFailure(string message)
            {
                if (failureReported) return;
                failureReported = true;
                TransferError?.Invoke(message);
            }
            string IncompleteMessage() =>
                $"Incomplete transfer: {filesSaved} of {filesPromised} file(s) received.";
            void CompleteSession()
            {
                if (sessionCompletedRaised) return;
                sessionCompletedRaised = true;
                SessionCompleted?.Invoke();
            }

            using (tcp)
            using (var stream = tcp.GetStream())
            {
                try
                {
                    // ── Handshake ─────────────────────────────────────────────
                    var (msg1Type, msg1Payload) = await stream.ReadFrameAsync(ct, NetworkReadTimeout);
                    if (msg1Type != MsgType.Hello)
                    {
                        await SendError(stream, "UNEXPECTED_MSG", "Expected Hello.", ct);
                        return;
                    }

                    var hello = FrameHelper.FromJson<HelloMsg>(msg1Payload);
                    _logger.LogInformation("Hello from {Name}, {N} file(s), {Bytes} bytes.",
                        hello.SenderName, hello.FileCount, hello.TotalBytes);

                    if (hello.FileCount < 0 || hello.TotalBytes < 0)
                    {
                        await stream.WriteJsonFrameAsync(MsgType.HelloAck,
                            new HelloAckMsg(false, "Invalid file count or size.", string.Empty), ct);
                        return;
                    }

                    // PIN check
                    if (!string.IsNullOrEmpty(_settings.PinCode))
                    {
                        if (PinGuard.IsLockedOut(remote))
                        {
                            _logger.LogWarning("Refused {Remote}: too many wrong PINs.", remote);
                            await stream.WriteJsonFrameAsync(MsgType.HelloAck, new HelloAckMsg(false,
                                $"Too many wrong PINs. Try again in {PinGuard.LockoutPeriod.TotalMinutes:0} minutes.",
                                string.Empty), ct);
                            return;
                        }

                        await stream.WriteJsonFrameAsync(MsgType.PinChallenge,
                            new { required = true }, ct);

                        var (pinType, pinPayload) = await stream.ReadFrameAsync(ct, NetworkReadTimeout);
                        if (pinType != MsgType.PinResponse)
                        {
                            await SendError(stream, "PIN_REQUIRED", "PIN response expected.", ct);
                            return;
                        }
                        if (!PinGuard.Matches(_settings.PinCode, pinPayload))
                        {
                            // An empty reply means the sender had no PIN to give, not a wrong guess.
                            if (pinPayload.Length > 0)
                                PinGuard.RecordWrong(remote);
                            await stream.WriteJsonFrameAsync(MsgType.HelloAck,
                                new HelloAckMsg(false, "Incorrect PIN.", string.Empty), ct);
                            return;
                        }
                        PinGuard.RecordCorrect(remote);
                    }

                    // Ask UI to accept/reject
                    var args = new IncomingTransferEventArgs
                    {
                        Hello         = hello,
                        RemoteAddress = remote,
                        SaveDirectory = _settings.ReceiveSavePath
                    };
                    IncomingTransfer?.Invoke(this, args);

                    if (!args.Accepted)
                    {
                        await stream.WriteJsonFrameAsync(MsgType.HelloAck,
                            new HelloAckMsg(false, args.Reason, string.Empty), ct);
                        return;
                    }

                    Directory.CreateDirectory(args.SaveDirectory);
                    if (GetFreeSpace(args.SaveDirectory) is long free && free < hello.TotalBytes)
                    {
                        string spaceError = NotEnoughSpaceMessage(hello.TotalBytes, free);
                        await stream.WriteJsonFrameAsync(MsgType.HelloAck,
                            new HelloAckMsg(false, spaceError, string.Empty), ct);
                        ReportFailure(spaceError);
                        return;
                    }

                    filesPromised = hello.FileCount;
                    await stream.WriteJsonFrameAsync(MsgType.HelloAck,
                        new HelloAckMsg(true, string.Empty, args.SaveDirectory), ct);
                    transferSessionStarted = true;

                    // ── Receive files ─────────────────────────────────────────
                    long totalBytes = hello.TotalBytes;
                    long received   = 0;
                    var  speedometer = new Speedometer();
                    int  chunkSize   = Math.Clamp(_settings.ChunkSize, 64 * 1024, StreamExtensions.MaxChunkSizeBytes);
                    byte[] chunkBuf  = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize);
                    var  hasher      = new FastHasher();

                    try
                    {
                        for (int i = 0; i < hello.FileCount; i++)
                        {
                            // Accepted peers may pause between frames; announced payload reads still have a deadline.
                            var (hdrType, hdrPayload) = await stream.ReadFrameAsync(ct, payloadTimeout: NetworkReadTimeout);
                            if (hdrType == MsgType.SessionDone) break;
                            if (hdrType == MsgType.Cancel)
                            {
                                _logger.LogWarning("Transfer cancelled by sender.");
                                ReportFailure("Cancelled by sender.");
                                return;
                            }
                            if (hdrType != MsgType.FileHeader)
                            {
                                await SendError(stream, "UNEXPECTED_MSG", "Expected FileHeader.", ct);
                                return;
                            }

                            var fileHeader = FrameHelper.FromJson<FileHeaderMsg>(hdrPayload);
                            _logger.LogInformation("Receiving file [{Idx}] {Name} ({Size} bytes).",
                                fileHeader.FileIndex, fileHeader.RelativePath, fileHeader.SizeBytes);

                            if (fileHeader.SizeBytes < 0 || fileHeader.SizeBytes > MaxInboundFileSizeBytes)
                            {
                                string sizeError = $"Rejected file '{fileHeader.RelativePath}': invalid size {fileHeader.SizeBytes} bytes.";
                                await SendError(stream, "INVALID_FILE_SIZE", sizeError, ct);
                                throw new InvalidDataException(sizeError);
                            }

                            // The user accepted a total size. Hold the sender to it.
                            if (fileHeader.SizeBytes > totalBytes - received)
                            {
                                string offerError = $"Rejected file '{fileHeader.RelativePath}': the sender tried to send more data than you accepted.";
                                await SendError(stream, "EXCEEDS_ACCEPTED_SIZE", offerError, ct);
                                throw new InvalidDataException(offerError);
                            }

                            if (GetFreeSpace(args.SaveDirectory) is long freeNow && freeNow < fileHeader.SizeBytes)
                            {
                                string diskError = NotEnoughSpaceMessage(fileHeader.SizeBytes, freeNow);
                                await SendError(stream, "DISK_FULL", diskError, ct);
                                throw new IOException(diskError);
                            }

                            // Prepare destination path — sanitise relative path
                            string safePath = SanitisePath(fileHeader.RelativePath);
                            string destPath = Path.Combine(args.SaveDirectory, safePath);
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                            // Write to a temp file first, then rename on success
                            string tempPath = destPath + "." + Guid.NewGuid().ToString("N") + ".landrop_tmp";
                            activeTempPath = tempPath;
                            bool   success  = false;
                            string? actualHash = null;
                            bool cancelled = false;

                            try
                            {
                                hasher.Reset();

                                var fsOptions = new FileStreamOptions
                                {
                                    Mode = FileMode.CreateNew,
                                    Access = FileAccess.Write,
                                    Share = FileShare.None,
                                    Options = FileOptions.Asynchronous,
                                    BufferSize = chunkSize
                                };

                                using (var fs = new FileStream(tempPath, fsOptions))
                                {
                                    // Contiguous NVMe SSD cluster pre-allocation
                                    if (fileHeader.SizeBytes > 0)
                                    {
                                        fs.SetLength(fileHeader.SizeBytes);
                                    }

                                    long fileBytesReceived = 0;

                                    while (fileBytesReceived < fileHeader.SizeBytes)
                                    {
                                        // Pause gate
                                        await WaitIfPausedAsync(ct);

                                        var (chunkType, chunkLen) = await stream.ReadHeaderAsync(ct);

                                        if (chunkType == MsgType.Cancel)
                                        {
                                            _logger.LogWarning("Transfer cancelled by sender.");
                                            ReportFailure("Cancelled by sender.");
                                            cancelled = true;
                                            break;
                                        }

                                        if (chunkType == MsgType.FileDone)
                                        {
                                            _logger.LogWarning("File ended prematurely on sender at {Received}/{Expected} bytes.",
                                                fileBytesReceived, fileHeader.SizeBytes);

                                            byte[] prematurePayload = chunkLen > 0 ? new byte[chunkLen] : Array.Empty<byte>();
                                            if (chunkLen > 0)
                                                await StreamExtensions.ReadExactlyAsync(stream, prematurePayload, 0, chunkLen, ct, NetworkReadTimeout);

                                            // Send ChecksumAck with failure
                                            await stream.WriteJsonFrameAsync(MsgType.ChecksumAck,
                                                new ChecksumAckMsg(i, false, hasher.GetHashHex()), ct);

                                            ReportFailure(IncompleteMessage());
                                            cancelled = true;
                                            break;
                                        }

                                        if (chunkType != MsgType.DataChunk && chunkType != MsgType.CompressedChunk)
                                        {
                                            string errDetail = $"Expected DataChunk or CompressedChunk but got 0x{chunkType:X2} (ASCII '{(chunkType >= 32 && chunkType < 127 ? (char)chunkType : '?')}') with len {chunkLen} at {fileBytesReceived}/{fileHeader.SizeBytes} bytes.";
                                            _logger.LogError("{Error}", errDetail);
                                            await SendError(stream, "UNEXPECTED_MSG", errDetail, ct);
                                            throw new InvalidOperationException(errDetail);
                                        }

                                        long remainingFileBytes = fileHeader.SizeBytes - fileBytesReceived;
                                        if (chunkLen < 0 || chunkLen > MaxInboundChunkPayloadBytes)
                                        {
                                            string lenError = $"Invalid chunk length {chunkLen} for '{fileHeader.RelativePath}'.";
                                            await SendError(stream, "INVALID_CHUNK_LENGTH", lenError, ct);
                                            throw new InvalidDataException(lenError);
                                        }

                                        // Read directly into pooled buffer
                                        if (chunkLen > chunkBuf.Length)
                                        {
                                            System.Buffers.ArrayPool<byte>.Shared.Return(chunkBuf);
                                            chunkBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkLen);
                                        }

                                        await StreamExtensions.ReadExactlyAsync(stream, chunkBuf, 0, chunkLen, ct, NetworkReadTimeout);

                                        if (chunkType == MsgType.CompressedChunk)
                                        {
                                            if (chunkLen < 4)
                                            {
                                                const string compressedHeaderErr = "Compressed chunk missing uncompressed length header.";
                                                await SendError(stream, "INVALID_COMPRESSED_CHUNK", compressedHeaderErr, ct);
                                                throw new InvalidDataException(compressedHeaderErr);
                                            }

                                            int uncompressedLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(chunkBuf.AsSpan(0, 4));
                                            int compressedPayloadLen = chunkLen - 4;
                                            if (uncompressedLen <= 0 || uncompressedLen > StreamExtensions.MaxChunkSizeBytes ||
                                                uncompressedLen > remainingFileBytes || compressedPayloadLen <= 0)
                                            {
                                                string decompErr = $"Invalid compressed lengths: compressed={compressedPayloadLen}, uncompressed={uncompressedLen}, remaining={remainingFileBytes}.";
                                                await SendError(stream, "INVALID_COMPRESSED_LENGTH", decompErr, ct);
                                                throw new InvalidDataException(decompErr);
                                            }

                                            byte[] decompBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(uncompressedLen);
                                            try
                                            {
                                                int actualDecompressed = FastCompress.Decompress(chunkBuf.AsSpan(4, compressedPayloadLen), decompBuf.AsSpan(0, uncompressedLen));
                                                if (actualDecompressed != uncompressedLen)
                                                {
                                                    string mismatchErr = $"Compressed chunk decompressed to {actualDecompressed} bytes, expected {uncompressedLen}.";
                                                    await SendError(stream, "INVALID_COMPRESSED_LENGTH", mismatchErr, ct);
                                                    throw new InvalidDataException(mismatchErr);
                                                }
                                                hasher.Append(decompBuf.AsSpan(0, uncompressedLen));
                                                await fs.WriteAsync(decompBuf.AsMemory(0, uncompressedLen), ct);

                                                fileBytesReceived += uncompressedLen;
                                                received          += uncompressedLen;
                                                speedometer.Add(uncompressedLen);
                                            }
                                            finally
                                            {
                                                System.Buffers.ArrayPool<byte>.Shared.Return(decompBuf);
                                            }
                                        }
                                        else
                                        {
                                            if (chunkLen > remainingFileBytes)
                                            {
                                                string overshootErr = $"Chunk length {chunkLen} exceeds remaining file bytes {remainingFileBytes} for '{fileHeader.RelativePath}'.";
                                                await SendError(stream, "INVALID_CHUNK_LENGTH", overshootErr, ct);
                                                throw new InvalidDataException(overshootErr);
                                            }

                                            hasher.Append(chunkBuf.AsSpan(0, chunkLen));
                                            await fs.WriteAsync(chunkBuf.AsMemory(0, chunkLen), ct);

                                            fileBytesReceived += chunkLen;
                                            received          += chunkLen;
                                            speedometer.Add(chunkLen);
                                        }

                                        Progress?.Invoke(new TransferProgress(
                                            totalBytes, received,
                                            speedometer.BytesPerSecond,
                                            i, fileHeader.RelativePath));
                                    }

                                }

                                if (cancelled)
                                {
                                    return;
                                }

                                actualHash = hasher.GetHashHex();

                                // Consume FileDone message before sending ChecksumAck
                                var (doneType, donePayload) = await stream.ReadFrameAsync(ct, payloadTimeout: NetworkReadTimeout);
                                if (doneType == MsgType.Cancel)
                                {
                                    _logger.LogWarning("Transfer cancelled by sender.");
                                    ReportFailure("Cancelled by sender.");
                                    return;
                                }
                                if (doneType != MsgType.FileDone)
                                {
                                    await SendError(stream, "UNEXPECTED_MSG", "Expected FileDone.", ct);
                                    throw new InvalidOperationException($"Expected FileDone but got 0x{doneType:X2}");
                                }

                                var doneMsg = FrameHelper.FromJson<FileDoneMsg>(donePayload);
                                bool hashMatch = string.Equals(actualHash,
                                    doneMsg.Checksum, StringComparison.OrdinalIgnoreCase);

                                if (hashMatch)
                                {
                                    // Mark before the rename, so the file never appears without the mark
                                    if (!MarkReceivedFile(tempPath))
                                        _logger.LogDebug("Could not mark {Path} as coming from another computer.", tempPath);

                                    // Rename temp → final
                                    destPath = MoveToAvailablePath(tempPath, destPath);
                                    activeTempPath = null;
                                    success = true;
                                    filesSaved++;
                                    _logger.LogInformation("File saved: {Path} (checksum OK).", destPath);
                                }
                                else
                                {
                                    if (File.Exists(tempPath)) File.Delete(tempPath);
                                    activeTempPath = null;
                                    _logger.LogError("Checksum MISMATCH! Expected {Expected}, got {Actual}.",
                                        doneMsg.Checksum, actualHash);
                                }

                                // Send pipelined checksum ack
                                await stream.WriteJsonFrameAsync(MsgType.ChecksumAck,
                                    new ChecksumAckMsg(i, hashMatch, actualHash), ct);

                                if (!success) failureReported = true;
                                TransferCompleted?.Invoke(success ? Path.GetRelativePath(args.SaveDirectory, destPath) :
                                    fileHeader.RelativePath, fileHeader.SizeBytes, success);
                            }
                            finally
                            {
                                if (activeTempPath != null && File.Exists(activeTempPath))
                                {
                                    try { File.Delete(activeTempPath); } catch { }
                                    activeTempPath = null;
                                }
                            }
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(chunkBuf);
                    }

                    if (filesSaved == filesPromised && received == totalBytes)
                    {
                        if (await SenderHasMoreAsync(stream, ct))
                        {
                            const string countError = "The sender tried to send more files than you accepted. The extra files were not saved.";
                            await SendError(stream, "EXCEEDS_ACCEPTED_COUNT", countError, ct);
                            ReportFailure(countError);
                            return;
                        }
                        allReceived = true;
                        _logger.LogInformation("Session complete from {Remote}.", remote);
                    }
                    else
                    {
                        string incomplete = filesSaved == filesPromised
                            ? $"Incomplete transfer: {received} of {totalBytes} bytes received."
                            : IncompleteMessage();
                        _logger.LogWarning("{Message}", incomplete);
                        ReportFailure(incomplete);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error handling client {Remote}.", remote);
                    ReportFailure(ex is EndOfStreamException && transferSessionStarted
                        ? IncompleteMessage() + " The connection was closed."
                        : ex.Message);
                    try { await SendError(stream, "INTERNAL_ERROR", ex.Message, ct); } catch { }
                }
                finally
                {
                    if (transferSessionStarted)
                    {
                        // Any early exit that did not explain itself is still not a success.
                        if (!allReceived && !ct.IsCancellationRequested)
                            ReportFailure(IncompleteMessage());
                        CompleteSession();
                    }

                    if (activeTempPath != null && File.Exists(activeTempPath))
                    {
                        try { File.Delete(activeTempPath); } catch { }
                        activeTempPath = null;
                    }
                }
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// After the last promised file, returns true if the sender starts another one. Silence, a
        /// closed connection or SessionDone all mean it has finished.
        /// </summary>
        private async Task<bool> SenderHasMoreAsync(Stream stream, CancellationToken ct)
        {
            try
            {
                var (type, _) = await stream.ReadHeaderAsync(ct, SessionDoneTimeout);
                return type is MsgType.FileHeader or MsgType.DataChunk or MsgType.CompressedChunk;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
            {
                return false;
            }
        }

        private static long? ReadFreeSpace(string directory)
        {
            try { return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        private static string NotEnoughSpaceMessage(long needed, long free) =>
            $"Not enough free disk space: {needed / 1048576.0:N1} MB needed, {free / 1048576.0:N1} MB free.";

        private static string MoveToAvailablePath(string tempPath, string destination)
        {
            string candidate = destination;
            for (int suffix = 1; ; suffix++)
            {
                try
                {
                    File.Move(tempPath, candidate);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    candidate = Path.Combine(Path.GetDirectoryName(destination)!,
                        $"{Path.GetFileNameWithoutExtension(destination)} ({suffix}){Path.GetExtension(destination)}");
                }
            }
        }

        private static Task SendError(Stream stream, string code, string msg, CancellationToken ct) =>
            stream.WriteJsonFrameAsync(MsgType.Error, new ErrorMsg(code, msg), ct);

        /// <summary>
        /// Strip any path-traversal attempts from a relative path sent by the peer.
        /// </summary>
        private static string SanitisePath(string relativePath)
        {
            // Normalise directory separators
            relativePath = relativePath.Replace('/', Path.DirectorySeparatorChar)
                                       .Replace('\\', Path.DirectorySeparatorChar);

            // Split and filter out dangerous components
            var parts = relativePath.Split(Path.DirectorySeparatorChar);
            var safe  = new System.Collections.Generic.List<string>();
            foreach (var part in parts)
            {
                if (part is ".." or "." or "") continue;
                // Remove chars invalid in Windows file names
                var cleaned = string.Concat(part.Split(Path.GetInvalidFileNameChars()));
                cleaned = cleaned.Trim().TrimEnd('.', ' ');
                if (string.IsNullOrWhiteSpace(cleaned))
                    continue;

                if (IsReservedWindowsPathPart(cleaned))
                    cleaned = "_" + cleaned;

                safe.Add(cleaned);
            }
            return safe.Count > 0
                ? Path.Combine(safe.ToArray())
                : "received_file";
        }

        private static bool IsReservedWindowsPathPart(string part)
        {
            string candidate = part;
            int dotIndex = candidate.IndexOf('.');
            if (dotIndex >= 0)
                candidate = candidate.Substring(0, dotIndex);

            return ReservedWindowsNames.Contains(candidate);
        }

        // ── IDisposable ───────────────────────────────────────────────────────
        public void Dispose()
        {
            StopListening();
            _cts?.Dispose();
        }
    }
}
