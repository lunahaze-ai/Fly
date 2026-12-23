# FlickFile

Copy files on one Windows computer (Ctrl+C), paste them on the other (Ctrl+V), over the local network. Made to run next to Deskflow.

## Set up

1. Copy `publish\FlickFile.exe` to both computers, into a folder where it can stay, and start it on both.
2. Answer **Yes** to the firewall question and approve the admin prompt.
3. In the **Peers** window on one computer, select the other one and choose **Pair with selected**. If it isn't listed, enter its IP address.
4. Check that both screens show the same six digits, then choose **Codes match** on both.

The tray dot is green when connected, yellow during a transfer and gray when the other computer can't be found.

## Use

- **Copy and paste:** copies up to 100 MB (see Settings) are sent at once. For larger ones, click the notification or use the tray menu. Cut (Ctrl+X) is never sent.
- **Send:** drag files onto the drop area at the screen edge, or use the tray menu. They land in `%USERPROFILE%\FlickFile`. Existing files are never overwritten.
- **Resume:** send the same files again after an interruption, and the transfer continues where it stopped.

## How it works with Deskflow

Deskflow 1.26 shares only text, images and HTML. It empties the clipboard on the other computer when files are copied, and again on each screen switch. FlickFile recognizes that and puts the files back. See `src/FlickFile/Clipboard/ClipboardPolicy.cs`.

## Security

- Pairing uses an ECDH key exchange with a commitment; the six digits prove that nobody is in between.
- Every connection gets fresh AES-256-GCM keys. File names are encrypted too, and each file is checked with SHA-256 before it appears.
- Pairing keys are stored in Windows Credential Manager.
- Computer names, IP addresses and the fact that FlickFile is running are visible on the local network.

## Build and test

Needs the .NET 10 SDK.

```powershell
dotnet publish src\FlickFile -c Release -o publish
dotnet test FlickFile.sln
powershell -ExecutionPolicy Bypass -File tests\smoke.ps1
```

`FlickFile.exe --profile NAME` runs a separate copy with its own settings, for testing on one computer.
