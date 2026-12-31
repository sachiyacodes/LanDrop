# 2.1.0-rc.1 release verification

## What changed since 2.0.1-rc.1

- A sender cannot send more data or files than the receiver accepted, and free disk space is checked first.
- Both sides have a PIN box. Five wrong PINs block that address for five minutes. In older versions the app never sent a PIN.
- Sending uses the other PC's advertised port, and a new port works without a restart.
- Missing files are reported as an incomplete transfer, not a success.
- Received files get the Windows "from another computer" mark.
- Settings warns that automatic accept lets anyone on the network save files.

The transfer protocol is compatible with 2.0.1-rc.1, but transfers between different versions have not been tested on separate PCs. Existing settings and received files stay in place.

## What was checked

- Windows build and all automated checks, including path traversal and oversized transfers, on GitHub Actions.
- By hand on one Windows PC sending to itself: transfer, PIN and changing the port.

## Not checked

Two separate PCs, losing the connection between them, the hotspot, mixed versions on separate PCs, and speed claims. This is why it is a prerelease.

The executable is unsigned. A checksum verifies the downloaded bytes, not who published them. Files and the PIN travel as plain text, so use LanDrop only with people and networks you trust.

## Rollback

Earlier releases and their files stay available and unchanged. Settings and received files need no migration.
