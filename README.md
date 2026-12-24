# Fly

Copy files on one Windows computer (Ctrl+C), paste them on the other (Ctrl+V), over the local network. Made to run next to Deskflow.

## Set up

1. Put `Fly.exe` on both computers, in a folder where it can stay, and start it on both. A small panel opens above the taskbar.
2. Choose **Allow** and approve the Windows prompt.
3. Keep the panel open on both. When the other computer appears, choose **Pair** on one of them. If it doesn't, choose **Not listed? Use its address**.
4. Check that both screens show the same code, then choose **Yes, pair** on both.

If you used version 0.1 (then called FlickFile), quit it first. Fly takes over its settings and pairing, and it can still connect to a computer that runs the old version.

## Use

- **Copy and paste:** press Ctrl+C on one computer and Ctrl+V on the other. Fly asks before it sends copies above 100 MB (you can change this in Settings). Cut (Ctrl+X) is never sent.
- **Send:** drag files to the thin line at the screen edge or onto the panel, or choose them with **Send files**. Existing files are never overwritten.
- **After an interruption:** click the notification, or send the same files again. The transfer continues where it stopped.
- **Tray icon:** a solid plane means connected, an outline means not connected, and a line below the plane shows a transfer. Click it to open the panel; click anywhere else to close it.

- **Updates:** Fly looks for a new release on GitHub every six hours and downloads it in the background. It restarts with the new version when nothing is being sent and the computer hasn't been used for three minutes. Copied files can still be pasted afterwards. You can turn this off, or install at once, in Settings.

Fly keeps no list of what you sent or received.

Fly stays quiet: small copies arrive without any message, and notifications make no sound. They appear when files that were sent to you arrive, when a large copy is ready or waits for your OK, and when something fails.

| Key | Action |
|---|---|
| Ctrl+O / Ctrl+Shift+O | Choose files / a folder to send |
| Ctrl+V | Send the copied files |
| Ctrl+, | Settings |
| Esc | Go back or close the panel |

## How it works with Deskflow

Deskflow 1.26 shares only text, images and HTML. It empties the clipboard on the other computer when files are copied, and again on each screen switch. Fly recognizes that and puts the files back. See `src/Fly/Clipboard/ClipboardPolicy.cs`.

## Security

- An unpaired computer accepts pairing requests only while its panel is open, and a paired one accepts none.
- Pairing uses an ECDH key exchange with a commitment; the six digits prove that nobody is in between.
- Every connection gets fresh AES-256-GCM keys. File names are encrypted too, and each file is checked with SHA-256 before it appears.
- Pairing keys are stored in Windows Credential Manager.
- Updates come only from this repository over HTTPS and must match the SHA-256 that GitHub lists. They are not signed separately, so whoever can publish releases here can update every copy of Fly.
- The update check sends GitHub nothing but the Fly version. Nothing else leaves your network.
- Computer names, IP addresses and the fact that Fly is running are visible on the local network.

## Build and test

Needs the .NET 10 SDK.

```powershell
dotnet publish src\Fly -c Release -o publish
dotnet test Fly.sln
powershell -ExecutionPolicy Bypass -File tests\smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ui-pairing.ps1
powershell -ExecutionPolicy Bypass -File tests\update.ps1
```

To release: raise `Version` in `src/Fly/Fly.csproj`, publish, and create a GitHub release with the tag `vX.Y.Z` and the file `Fly.exe`. Every copy with updates on installs it, pre-releases included; drafts are ignored.

`Fly.exe --profile NAME` runs a separate copy with its own settings, for testing on one computer.
