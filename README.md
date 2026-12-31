# LanDrop

LanDrop is a Windows app that sends files and folders straight from one PC to another on the same Wi-Fi or wired network. Use it to move things between your own PCs, or to someone nearby, without a USB stick, an account or an internet connection.

It runs on 64-bit Windows 10 and 11 only. There is no Mac or Linux version.

## Quick start

1. Download `LanDrop-2.0.1-rc.1-win-x64.zip` and its SHA-256 checksum from [Releases](https://github.com/sachiyacodes/LanDrop/releases).
2. Verify the checksum, extract the ZIP and run `LanDrop.exe` on both PCs. You do not need to install .NET. The program is unsigned, so Windows may warn about an unknown publisher.
3. When Windows Firewall asks, allow LanDrop on **private networks** (see below).
4. Connect both PCs to the same network. On the sending PC, drop in files, pick the other PC under **Nearby devices** (or type its IP address) and click **Send Files**.
5. On the receiving PC, click **Accept Transfer**. Files go to `Downloads\LanDrop` unless you change the folder in Settings.

**The download is older than this source code.** The v2.0.1-rc.1 download does not have the PIN boxes, the accepted-size check, incomplete-transfer reports, port changes without a restart, or the "from another computer" mark described below. To get those now, [build from source](#build-from-source). It is still a prerelease: transfers between two physical PCs and the hotspot have not been fully tested.

## If Windows Firewall asks, or the other PC does not appear

The first time LanDrop runs, Windows may ask whether to let it use the network. Allow **private networks**. You do not need to allow public networks.

If you clicked Cancel, or the PCs cannot see each other:

1. Open the Start menu, search for **Allow an app through Windows Firewall** and open it.
2. Click **Change settings**, find LanDrop (or add `LanDrop.exe` with **Allow another app**) and tick **Private**.
3. Check that Windows treats your network as **Private** (Settings > Network & internet > your network's properties).
4. Restart LanDrop on both PCs. If the other PC still does not appear, type the IP address shown at the top of its LanDrop window. Guest and public Wi-Fi often block PCs from reaching each other.

## Features

* Finds other PCs running LanDrop on your network, or takes a typed IP address.
* Sends files and whole folders, and keeps the folder structure.
* Pause, resume and cancel, with speed and time left.
* Checks each file with a 64-bit checksum. This finds accidental damage, not deliberate tampering.
* Compresses data while sending, and skips types that are already compressed, such as `.mp4`, `.zip` and `.png`.
* Optional PIN for incoming transfers.
* Hotspot for when there is no router. The app calls this tab **WiFi Direct**, but it starts a normal Windows hotspot; it does not use the Wi-Fi Direct standard. It may need administrator rights and a supported Wi-Fi adapter.
* Transfer history, and dark and light themes.

## Security and receive behavior

Use LanDrop only with trusted peers on a trusted LAN. File contents and the optional PIN travel in plaintext over TCP. A PIN limits who can send to you, but it does not provide encryption or verified peer identity. A local network observer can read traffic; do not use this version for secrets on shared or hostile networks.

**PIN.** Set one under Settings > Receive PIN. The sender types it in the PIN box on the Send tab. After 5 wrong PINs, the receiver refuses that IP address for 5 minutes. This slows down guessing; it does not stop someone who can change their address. The PIN is stored as plain text in your LanDrop settings file.

**Automatic accept.** With this on and no PIN set, anyone on your network can save files to your PC without asking you. Leave it off unless you trust everyone on the network.

**What you accept is what you get.** The receiver rejects any file that would go over the size you accepted, and any file beyond the count. It checks free disk space first, and reports a transfer as incomplete if files or bytes are missing. On NTFS drives, received files get the Windows "from another computer" mark, so Windows can warn before you run one. Drives formatted as FAT32 or exFAT cannot store the mark.

The receiver allows one incoming connection at a time. Control payloads are limited to 64 KiB (PIN responses to 128 bytes), and raw and decompressed chunks to 4 MiB. Handshake reads and announced payload reads time out after 30 seconds. After acceptance, waiting for the next frame has no idle timeout, so a sender can pause and resume without disconnecting. Cancel can still close that session. Existing filenames are preserved: received duplicates use `name (1).ext`, `name (2).ext`, and so on. Cancel removes the current partial file; earlier completed files remain.

New settings use a cryptographically random hotspot password. Loading the old `11111111` default replaces and saves it; custom passwords remain unchanged. Share the displayed password only with intended peers.

## Performance evidence

Throughput and memory use depend on hardware, storage, network, file sizes, and compressibility. No reproducible hardware benchmark is committed, so this README makes no fixed speed, memory, or corruption-rate guarantee. The loopback regression checks below verify selected correctness and failure cases, not multi-gigabyte performance or hotspot hardware support.

## Build from source

### Prerequisites
* Windows 10 / 11 (x64)
* [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build Release Binary
```powershell
dotnet restore LanDrop\LanDrop.csproj
dotnet build LanDrop\LanDrop.csproj -c Release
```

### Publish a Self-Contained Executable
```powershell
dotnet publish LanDrop\LanDrop.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish\
```

## Regression checks

```powershell
dotnet run --project tests/LanDrop.Checks/LanDrop.Checks.csproj -c Release
```

The dependency-free console checks cover frame allocation limits, generated credentials, duplicate filenames, empty files, receive cancellation, decompression bounds, connection limits, idle pause/resume, handshake/payload timeouts, accepted size and count limits, disk space, incomplete transfers, PINs, port changes, the received-file mark, and path traversal. The Windows Actions workflow builds the application and runs these checks. Two PCs, WiFi Direct, and GUI interactions still require manual hardware testing. See [release verification](docs/release-verification.md) for gates and rollback.

## How the code is organised

* `LanDrop/Networking`
  * `FileSender.cs` and `FileReceiver.cs`: send and receive files over TCP.
  * `DeviceDiscovery.cs`: finds other PCs with UDP broadcasts.
  * `FastHash.cs`: 64-bit streaming checksum in plain C#.
  * `FastCompress.cs`: LZ4 block compression in plain C#.
  * `PinGuard.cs`, `PortSettings.cs`, `ZoneMarker.cs`: PIN checks, port changes and the received-file mark.
* `LanDrop/Services`
  * `WiFiDirectService.cs`: starts and stops the Windows hotspot.
  * `TransferHistoryService.cs`: keeps the last 200 transfers in a JSON file.
  * `FileCollectionService.cs`: lists the files in the folders you add.
* `LanDrop/Views` and `LanDrop/ViewModels`: the WPF windows and their logic.

## Ports

* TCP `55001`: file transfers
* UDP `55002`: finding other PCs

You can change both in Settings, and the change applies when you save. PCs find each other only if they use the same discovery port. LanDrop uses the transfer port that a found PC announces. If you type an IP address that LanDrop has not found itself, both PCs must use the same transfer port.

## Licence

MIT. See [LICENSE](LICENSE). Notices for included libraries are in [licenses](licenses).
