using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LanDrop.Models;
using LanDrop.Networking;
using Microsoft.Extensions.Logging.Abstractions;

var checks = new (string Name, Func<Task> Run)[]
{
    ("frame lengths reject oversized and empty data before allocation", CheckFrameLimits),
    ("first-use hotspot credentials are unpredictable", CheckCredentials),
    ("duplicate received names preserve all files", CheckDuplicateNames),
    ("compressed file transfers preserve content", CheckCompressedTransfer),
    ("receive cancellation removes partial files", CheckCancellation),
    ("oversized decompressed chunks fail without saving", CheckDecompressedLimit),
    ("only one incoming connection runs at a time", CheckConnectionLimit),
    ("accepted idle pauses can resume after the read timeout", CheckAcceptedIdlePause),
    ("announced payloads still time out", CheckPayloadTimeout),
    ("stalled handshakes time out", CheckReadTimeout),
    ("a file larger than the accepted total is rejected", CheckTotalSizeLimit),
    ("later files cannot exceed the accepted running total", CheckRunningTotalLimit),
    ("files beyond the accepted count are rejected and reported", CheckFileCountLimit),
    ("a transfer is refused when the disk is too full", CheckDiskSpaceAtStart),
    ("a file is refused when the disk fills up later", CheckDiskSpacePerFile),
    ("promised files that never arrive are reported", CheckMissingFiles),
    ("fewer bytes than promised are reported", CheckMissingBytes),
    ("a dropped connection is reported as incomplete", CheckDroppedConnection),
    ("complete transfers report no error", CheckCompleteTransfer),
    ("the sender passes a PIN and explains a missing one", CheckSenderPin),
    ("repeated wrong PINs lock out the sender for a while", CheckPinLockout),
    ("PIN comparison accepts only the exact PIN", CheckPinMatch),
    ("sending uses the port the device advertises", CheckTargetPort),
    ("saved port changes move the running listeners", CheckPortChange),
    ("a port that cannot be opened keeps the old ports", CheckPortChangeFailure),
    ("changing port does not cut off a running transfer", CheckPortChangeDuringTransfer),
    ("received files are marked before they appear", CheckZoneMark),
    ("path traversal stays inside the save folder", CheckPathTraversal)
};
foreach (var check in checks)
{
    await check.Run();
    Console.WriteLine($"PASS {check.Name}");
}
Console.WriteLine($"{checks.Length} checks passed.");

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task CheckFrameLimits()
{
    foreach (var (type, length) in new[]
    {
        (MsgType.Hello, 64 * 1024 + 1), (MsgType.PinResponse, 129),
        (MsgType.DataChunk, StreamExtensions.MaxChunkSizeBytes + 1), (MsgType.DataChunk, 0),
        (MsgType.CompressedChunk, StreamExtensions.MaxChunkSizeBytes + 5),
        (MsgType.CompressedChunk, 4), (MsgType.Hello, -1)
    })
    {
        byte[] header = new byte[5];
        header[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), length);
        using var stream = new MemoryStream(header);
        try
        {
            await stream.ReadHeaderAsync();
            throw new InvalidOperationException($"Accepted invalid frame length {length}.");
        }
        catch (InvalidDataException) { }
    }
    using var data = new MemoryStream(FrameHelper.BuildFrame(MsgType.DataChunk, new byte[] { 1 }));
    try
    {
        await data.ReadFrameAsync();
        throw new InvalidOperationException("Accepted data before the control handshake.");
    }
    catch (InvalidDataException) { }
    using var hello = new MemoryStream(FrameHelper.BuildJsonFrame(MsgType.Hello,
        new HelloMsg("test", "test", "2", 0, 0, false)));
    var frame = await hello.ReadFrameAsync();
    Assert(frame.MsgType == MsgType.Hello, "Valid Hello was rejected.");
}

static Task CheckCredentials()
{
    var passwords = Enumerable.Range(0, 100).Select(_ => new AppSettings().WifiDirectPass).ToArray();
    Assert(passwords.All(p => p.Length == 24 && p != "11111111"), "Invalid generated hotspot password.");
    Assert(passwords.Distinct().Count() == passwords.Length, "Repeated generated hotspot password.");
    return Task.CompletedTask;
}

static async Task<TcpClient> Connect(ReceiverFixture fixture, int files, long bytes)
{
    var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, fixture.Port);
    var stream = client.GetStream();
    await stream.WriteJsonFrameAsync(MsgType.Hello, new HelloMsg("test", "test", "2", files, bytes, false));
    var ack = await stream.ReadFrameAsync();
    Assert(ack.MsgType == MsgType.HelloAck && FrameHelper.FromJson<HelloAckMsg>(ack.Payload).Accepted,
        "Transfer was not accepted.");
    return client;
}

static async Task SendFile(NetworkStream stream, int index, string name, byte[] content)
{
    await stream.WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(index, name, content.Length));
    if (content.Length > 0)
        await stream.WriteFrameAsync(MsgType.DataChunk, content);
    var hash = new FastHasher();
    hash.Append(content);
    await stream.WriteJsonFrameAsync(MsgType.FileDone, new FileDoneMsg(index, content.Length, hash.GetHashHex()));
    var result = await stream.ReadFrameAsync();
    Assert(result.MsgType == MsgType.ChecksumAck && FrameHelper.FromJson<ChecksumAckMsg>(result.Payload).HashMatch,
        "File verification failed.");
}

static async Task CheckDuplicateNames()
{
    using var fixture = new ReceiverFixture();
    var original = new byte[] { 9, 8, 7 };
    var savedNames = new List<string>();
    fixture.Receiver.TransferCompleted += (path, _, success) => { if (success) savedNames.Add(path); };
    await File.WriteAllBytesAsync(Path.Combine(fixture.Directory, "report.pdf"), original);
    using var client = await Connect(fixture, 3, 6);
    await SendFile(client.GetStream(), 0, "report.pdf", new byte[] { 1, 2, 3 });
    await SendFile(client.GetStream(), 1, "report.pdf", new byte[] { 4, 5, 6 });
    await SendFile(client.GetStream(), 2, "empty.txt", Array.Empty<byte>());
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(File.ReadAllBytes(Path.Combine(fixture.Directory, "report.pdf")).SequenceEqual(original),
        "Existing file was overwritten.");
    Assert(File.ReadAllBytes(Path.Combine(fixture.Directory, "report (1).pdf")).SequenceEqual(new byte[] { 1, 2, 3 }),
        "First duplicate did not get its own filename.");
    Assert(File.ReadAllBytes(Path.Combine(fixture.Directory, "report (2).pdf")).SequenceEqual(new byte[] { 4, 5, 6 }),
        "Second duplicate did not get its own filename.");
    Assert(new FileInfo(Path.Combine(fixture.Directory, "empty.txt")).Length == 0, "Empty file failed.");
    Assert(savedNames.SequenceEqual(new[] { "report (1).pdf", "report (2).pdf", "empty.txt" }),
        "Receiver did not report the actual saved filenames.");
    AssertNoPartialFiles(fixture);
}

static async Task CheckCancellation()
{
    using var fixture = new ReceiverFixture();
    var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Receiver.Progress += _ => progress.TrySetResult();
    using var client = await Connect(fixture, 1, 1024);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "partial.txt", 1024));
    await client.GetStream().WriteFrameAsync(MsgType.DataChunk, new byte[16]);
    await progress.Task.WaitAsync(TimeSpan.FromSeconds(5));
    fixture.Receiver.Pause();
    fixture.Receiver.CancelTransfer();
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!File.Exists(Path.Combine(fixture.Directory, "partial.txt")), "Cancelled transfer saved a partial file.");
    AssertNoPartialFiles(fixture);
}

static async Task CheckCompressedTransfer()
{
    using var fixture = new ReceiverFixture();
    byte[] content = Enumerable.Repeat((byte)65, 8192).ToArray();
    byte[] compressed = new byte[content.Length];
    int compressedLength = FastCompress.TryCompress(content, compressed);
    Assert(compressedLength > 0, "Compressible input was not compressed.");
    using var client = await Connect(fixture, 1, content.Length);
    var stream = client.GetStream();
    await stream.WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "nested/compressed.txt", content.Length));
    await stream.WriteCompressedChunkFrameAsync(compressed, 0, compressedLength, content.Length);
    var hash = new FastHasher();
    hash.Append(content);
    await stream.WriteJsonFrameAsync(MsgType.FileDone, new FileDoneMsg(0, content.Length, hash.GetHashHex()));
    var ack = await stream.ReadFrameAsync();
    Assert(ack.MsgType == MsgType.ChecksumAck && FrameHelper.FromJson<ChecksumAckMsg>(ack.Payload).HashMatch,
        "Compressed transfer checksum failed.");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(File.ReadAllBytes(Path.Combine(fixture.Directory, "nested", "compressed.txt")).SequenceEqual(content),
        "Compressed transfer changed file contents.");
    AssertNoPartialFiles(fixture);
}

static async Task CheckDecompressedLimit()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 1, 10_000_000);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "invalid.txt", 10_000_000));
    var payload = new byte[5];
    BinaryPrimitives.WriteInt32BigEndian(payload, 10_000_000);
    await client.GetStream().WriteFrameAsync(MsgType.CompressedChunk, payload);
    var error = await fixture.Error.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(error.Contains("Invalid compressed lengths"), "Oversized decompression did not fail at its length check.");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!File.Exists(Path.Combine(fixture.Directory, "invalid.txt")), "Invalid compressed transfer saved a file.");
    AssertNoPartialFiles(fixture);
}

static async Task CheckConnectionLimit()
{
    using var fixture = new ReceiverFixture();
    using var first = await Connect(fixture, 1, 1);
    using var second = new TcpClient();
    await second.ConnectAsync(IPAddress.Loopback, fixture.Port);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    int count = await second.GetStream().ReadAsync(new byte[1], timeout.Token);
    Assert(count == 0, "Second incoming connection was not closed.");
    fixture.Receiver.CancelTransfer();
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
}

static async Task CheckReadTimeout()
{
    using var fixture = new ReceiverFixture(TimeSpan.FromMilliseconds(200));
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, fixture.Port);
    var error = await fixture.Error.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(error.Contains("within 0.2 seconds"), "Stalled handshake did not report its read timeout.");
}

static async Task CheckAcceptedIdlePause()
{
    using var fixture = new ReceiverFixture(TimeSpan.FromMilliseconds(200));
    using var client = await Connect(fixture, 1, 1);
    var stream = client.GetStream();
    await Task.Delay(500);
    await stream.WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "paused.txt", 1));
    await Task.Delay(500);
    await stream.WriteFrameAsync(MsgType.DataChunk, new byte[] { 42 });
    await Task.Delay(500);
    var hash = new FastHasher();
    hash.Append(new byte[] { 42 });
    await stream.WriteJsonFrameAsync(MsgType.FileDone, new FileDoneMsg(0, 1, hash.GetHashHex()));
    var ack = await stream.ReadFrameAsync();
    Assert(ack.MsgType == MsgType.ChecksumAck && FrameHelper.FromJson<ChecksumAckMsg>(ack.Payload).HashMatch,
        "Accepted idle pause interrupted the transfer.");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(File.ReadAllBytes(Path.Combine(fixture.Directory, "paused.txt")).SequenceEqual(new byte[] { 42 }),
        "Resuming an accepted idle pause changed file contents.");
}

static async Task CheckPayloadTimeout()
{
    using var fixture = new ReceiverFixture(TimeSpan.FromMilliseconds(200));
    using var client = await Connect(fixture, 1, 1);
    var header = new byte[5];
    header[0] = MsgType.FileHeader;
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), 10);
    await client.GetStream().WriteAsync(header);
    var error = await fixture.Error.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(error.Contains("within 0.2 seconds"), "Announced control payload did not time out.");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    AssertNoPartialFiles(fixture);
}

static async Task AssertError(ReceiverFixture fixture, string expected)
{
    var error = await fixture.Error.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(error.Contains(expected), $"Expected an error containing '{expected}' but got '{error}'.");
}

static async Task CheckTotalSizeLimit()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 1, 10);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "big.bin", 100_000));
    var reply = await client.GetStream().ReadFrameAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(reply.MsgType == MsgType.Error, "Sender was not told that the file is too large.");
    await AssertError(fixture, "more data than you accepted");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!Directory.EnumerateFileSystemEntries(fixture.Directory).Any(), "Oversized file left something on disk.");
}

static async Task CheckRunningTotalLimit()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 2, 10);
    await SendFile(client.GetStream(), 0, "first.bin", new byte[6]);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(1, "second.bin", 5));
    await AssertError(fixture, "more data than you accepted");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!File.Exists(Path.Combine(fixture.Directory, "second.bin")), "File beyond the accepted total was saved.");
    AssertNoPartialFiles(fixture);
}

static async Task CheckFileCountLimit()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 1, 4);
    await SendFile(client.GetStream(), 0, "first.bin", new byte[4]);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(1, "extra.bin", 0));
    await AssertError(fixture, "more files than you accepted");
    Assert(!File.Exists(Path.Combine(fixture.Directory, "extra.bin")), "Extra file was saved.");
}

static async Task CheckDiskSpaceAtStart()
{
    using var fixture = new ReceiverFixture(freeSpace: _ => 9);
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, fixture.Port);
    await client.GetStream().WriteJsonFrameAsync(MsgType.Hello, new HelloMsg("test", "test", "2", 1, 10, false));
    var reply = await client.GetStream().ReadFrameAsync();
    var ack = FrameHelper.FromJson<HelloAckMsg>(reply.Payload);
    Assert(!ack.Accepted && ack.Reason.Contains("disk space"), "Transfer was accepted without enough disk space.");
    await AssertError(fixture, "disk space");
}

static async Task CheckDiskSpacePerFile()
{
    long free = 100;
    using var fixture = new ReceiverFixture(freeSpace: _ => Interlocked.Read(ref free));
    using var client = await Connect(fixture, 1, 10);
    Interlocked.Exchange(ref free, 9);
    await client.GetStream().WriteJsonFrameAsync(MsgType.FileHeader, new FileHeaderMsg(0, "a.bin", 10));
    await AssertError(fixture, "disk space");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!Directory.EnumerateFileSystemEntries(fixture.Directory).Any(), "Refused file left something on disk.");
}

static async Task CheckMissingFiles()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 3, 10);
    await client.GetStream().WriteFrameAsync(MsgType.SessionDone, null);
    await AssertError(fixture, "Incomplete transfer: 0 of 3 file(s)");
}

static async Task CheckMissingBytes()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 1, 10);
    await SendFile(client.GetStream(), 0, "short.bin", new byte[4]);
    await AssertError(fixture, "4 of 10 bytes");
}

static async Task CheckDroppedConnection()
{
    using var fixture = new ReceiverFixture();
    using (var client = await Connect(fixture, 2, 10))
        await SendFile(client.GetStream(), 0, "one.bin", new byte[4]);
    await AssertError(fixture, "Incomplete transfer: 1 of 2 file(s)");
    AssertNoPartialFiles(fixture);
}

static async Task SendWithApp(ReceiverFixture fixture, string? pin)
{
    string source = Path.GetTempFileName();
    try
    {
        await File.WriteAllBytesAsync(source, new byte[5000]);
        var entries = new List<FileEntry>
        {
            new() { FullPath = source, RelativePath = "sub/a.txt", SizeBytes = 5000 },
            new() { FullPath = source, RelativePath = "b.txt", SizeBytes = 5000 }
        };
        await new FileSender(new AppSettings(), NullLogger<FileSender>.Instance)
            .SendAsync("127.0.0.1", fixture.Port, entries, pin, _ => { }, CancellationToken.None);
    }
    finally { File.Delete(source); }
}

static async Task CheckCompleteTransfer()
{
    using var fixture = new ReceiverFixture();
    await SendWithApp(fixture, null);
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!fixture.Error.Task.IsCompleted, "Complete transfer reported an error.");
    Assert(File.Exists(Path.Combine(fixture.Directory, "sub", "a.txt")) &&
           File.Exists(Path.Combine(fixture.Directory, "b.txt")), "Complete transfer lost a file.");
}

static async Task<string> SendExpectingRefusal(ReceiverFixture fixture, string? pin)
{
    try { await SendWithApp(fixture, pin); }
    catch (InvalidOperationException ex)
    {
        // The receiver handles one connection at a time; let it finish this one.
        await Task.Delay(100);
        return ex.Message;
    }
    throw new InvalidOperationException("Transfer went through without the right PIN.");
}

static async Task CheckSenderPin()
{
    using var fixture = new ReceiverFixture(pin: "2468");
    Assert((await SendExpectingRefusal(fixture, null)).Contains("asks for a PIN"), "Missing PIN was not explained.");
    Assert((await SendExpectingRefusal(fixture, "1111")).Contains("Incorrect PIN"), "Wrong PIN was not explained.");
    await SendWithApp(fixture, "2468");
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(File.Exists(Path.Combine(fixture.Directory, "b.txt")), "Right PIN did not deliver the file.");
}

static async Task CheckPinLockout()
{
    var clock = new TestClock();
    using var fixture = new ReceiverFixture(pin: "2468", clock: clock);
    for (int i = 0; i < 2 * PinGuard.MaxWrongAttempts; i++)
        await SendExpectingRefusal(fixture, null); // no PIN typed is not a guess
    for (int i = 0; i < PinGuard.MaxWrongAttempts; i++)
        Assert((await SendExpectingRefusal(fixture, "000" + i)).Contains("Incorrect PIN"), "Locked out too early.");
    Assert((await SendExpectingRefusal(fixture, "2468")).Contains("Too many wrong PINs"),
        "Repeated wrong PINs were not limited.");
    clock.Now += PinGuard.LockoutPeriod;
    await SendWithApp(fixture, "2468");
}

static Task CheckPinMatch()
{
    static bool Match(string pin) => PinGuard.Matches("2468", System.Text.Encoding.UTF8.GetBytes(pin));
    Assert(Match("2468"), "Right PIN was refused.");
    Assert(new[] { "", "246", "24680", "2469" }.All(p => !Match(p)), "Wrong PIN was accepted.");
    return Task.CompletedTask;
}

static Task CheckTargetPort()
{
    var settings = new AppSettings { TransferPort = 50_000 };
    Assert(PortSettings.TargetPort(new DeviceInfo { Port = 60_000 }, settings) == 60_000, "Peer port was ignored.");
    Assert(PortSettings.TargetPort(new DeviceInfo { Port = 0 }, settings) == 50_000, "Invalid peer port was used.");
    Assert(PortSettings.TargetPort(null, settings) == 50_000, "Typed address did not use the default port.");
    return Task.CompletedTask;
}

static DeviceDiscovery StartDiscovery(ReceiverFixture fixture)
{
    fixture.Settings.DiscoveryPort = ReceiverFixture.FreeUdpPort();
    var discovery = new DeviceDiscovery(fixture.Settings, NullLogger<DeviceDiscovery>.Instance);
    discovery.Start();
    return discovery;
}

static bool CanConnect(int port)
{
    try { using var client = new TcpClient("127.0.0.1", port); return true; }
    catch (SocketException) { return false; }
}

static bool UdpInUse(int port) =>
    System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
        .GetActiveUdpListeners().Any(e => e.Port == port);

static async Task CheckPortChange()
{
    using var fixture = new ReceiverFixture();
    using var discovery = StartDiscovery(fixture);
    int oldTcp = fixture.Settings.TransferPort, oldUdp = fixture.Settings.DiscoveryPort;
    int newTcp = ReceiverFixture.FreeTcpPort(), newUdp = ReceiverFixture.FreeUdpPort();
    PortSettings.Apply(fixture.Settings, newTcp, newUdp, fixture.Receiver, discovery);
    await Task.Delay(200);
    Assert(CanConnect(newTcp) && !CanConnect(oldTcp), "Transfer port change did not take effect.");
    Assert(UdpInUse(newUdp) && !UdpInUse(oldUdp), "Discovery port change did not take effect.");
}

static async Task CheckPortChangeFailure()
{
    using var fixture = new ReceiverFixture();
    using var discovery = StartDiscovery(fixture);
    int oldTcp = fixture.Settings.TransferPort, oldUdp = fixture.Settings.DiscoveryPort;
    using var blocker = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
    blocker.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
    int blocked = ((IPEndPoint)blocker.Client.LocalEndPoint!).Port;
    try
    {
        PortSettings.Apply(fixture.Settings, ReceiverFixture.FreeTcpPort(), blocked, fixture.Receiver, discovery);
        throw new InvalidOperationException("Port in use was accepted.");
    }
    catch (SocketException) { }
    await Task.Delay(200);
    Assert(fixture.Settings.TransferPort == oldTcp && fixture.Settings.DiscoveryPort == oldUdp, "Old ports were not restored.");
    Assert(CanConnect(oldTcp) && UdpInUse(oldUdp), "Old listeners were not kept.");
}

static async Task CheckPortChangeDuringTransfer()
{
    using var fixture = new ReceiverFixture();
    using var client = await Connect(fixture, 1, 4);
    fixture.Settings.TransferPort = ReceiverFixture.FreeTcpPort();
    fixture.Receiver.Restart();
    await SendFile(client.GetStream(), 0, "kept.bin", new byte[4]);
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!fixture.Error.Task.IsCompleted, "Running transfer was cut off.");
}

static async Task CheckZoneMark()
{
    var marked = new List<string>();
    using (var fixture = new ReceiverFixture(mark: path =>
    {
        // Fail as a FAT32 drive would: the transfer must still succeed.
        if (File.Exists(path) && path.EndsWith(".landrop_tmp")) marked.Add(path);
        return false;
    }))
    {
        await SendWithApp(fixture, null);
        await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!fixture.Error.Task.IsCompleted, "Missing mark failed the transfer.");
    }
    Assert(marked.Count == 2, "Received files were not marked before being renamed.");
    Assert(ZoneMarker.Content.Contains("ZoneId=3"), "Wrong zone.");
    Assert(!ZoneMarker.TryMark(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "missing.txt")),
        "Failure to mark was not ignored.");

    if (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("NOTE Zone.Identifier contents are only checked on Windows.");
        return;
    }
    using var real = new ReceiverFixture();
    await SendWithApp(real, null);
    await real.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    string saved = Path.Combine(real.Directory, "b.txt");
    Assert(File.ReadAllText(ZoneMarker.StreamPath(saved)).Contains("ZoneId=3"), "Received file has no mark.");
}

static async Task CheckPathTraversal()
{
    using var fixture = new ReceiverFixture();
    string[] names =
    {
        "../../escape.txt", "..\\..\\escape.txt", "/etc/escape.txt", "C:\\Windows\\escape.txt",
        "ok/../../../escape.txt", ".. /escape.txt", "\\\\server\\share\\escape.txt", "..", "CON"
    };
    var saved = new List<string>();
    fixture.Receiver.TransferCompleted += (path, _, success) => { if (success) saved.Add(path); };
    using var client = await Connect(fixture, names.Length, names.Length);
    for (int i = 0; i < names.Length; i++)
        await SendFile(client.GetStream(), i, names[i], new byte[1]);
    await fixture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    string root = Path.GetFullPath(fixture.Directory) + Path.DirectorySeparatorChar;
    Assert(saved.Count == names.Length &&
           saved.All(p => Path.GetFullPath(Path.Combine(root, p)).StartsWith(root, StringComparison.Ordinal)),
        "A received name was saved outside the save folder.");
    Assert(Directory.EnumerateFiles(fixture.Directory, "*", SearchOption.AllDirectories).Count() == names.Length,
        "A received file is missing from the save folder.");
    Assert(!saved.Contains("CON"), "Reserved Windows name was used.");
}

static void AssertNoPartialFiles(ReceiverFixture fixture) =>
    Assert(!System.IO.Directory.EnumerateFiles(fixture.Directory, "*.landrop_tmp", SearchOption.AllDirectories).Any(),
        "Temporary receive file was not cleaned up.");

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class ReceiverFixture : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "LanDrop-check-" + Guid.NewGuid());
    public int Port { get; } = FreeTcpPort();
    public AppSettings Settings { get; }
    public FileReceiver Receiver { get; }
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Error { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ReceiverFixture(TimeSpan? readTimeout = null, string? pin = null, TimeProvider? clock = null,
        Func<string, long?>? freeSpace = null, Func<string, bool>? mark = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        Settings = new AppSettings { TransferPort = Port, ReceiveSavePath = Directory, PinCode = pin };
        Receiver = new FileReceiver(Settings, NullLogger<FileReceiver>.Instance)
        {
            NetworkReadTimeout = readTimeout ?? TimeSpan.FromSeconds(30),
            SessionDoneTimeout = TimeSpan.FromMilliseconds(500),
            GetFreeSpace = freeSpace ?? (_ => null),
            MarkReceivedFile = mark ?? ZoneMarker.TryMark,
            PinGuard = new PinGuard(clock)
        };
        Receiver.SessionCompleted += () => Completed.TrySetResult();
        Receiver.TransferError += message => Error.TrySetResult(message);
        Receiver.StartListening();
    }

    public static int FreeTcpPort()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        return ((IPEndPoint)reservation.LocalEndpoint).Port;
    }

    public static int FreeUdpPort()
    {
        using var reservation = new UdpClient(0, AddressFamily.InterNetwork);
        return ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    }

    public void Dispose()
    {
        Receiver.Dispose();
        System.IO.Directory.Delete(Directory, true);
    }
}
