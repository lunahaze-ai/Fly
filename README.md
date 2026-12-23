# FlickFile

Copy files on one Windows computer (Ctrl+C), paste them on the other (Ctrl+V), over the local network. Made to run next to Deskflow.

## Set up

1. Put `FlickFile.exe` on both computers, in a folder where it can stay, and start it on both.
2. Choose **Allow connections** and approve the Windows prompt.
3. When the other computer appears, choose **Pair**. If it doesn't, enter the address that the other computer shows.
4. Check that both screens show the same code, then choose **The codes match** on both.

## Use

- **Copy and paste:** press Ctrl+C on one computer and Ctrl+V on the other. FlickFile asks before it sends copies above 100 MB (you can change this in Settings). Cut (Ctrl+X) is never sent.
- **Send:** drop files anywhere in the window or on the slim tab at the screen edge, or choose them with Ctrl+O. Existing files are never overwritten.
- **After an interruption:** choose **Send again** in Activity. The transfer continues where it stopped.
- **Tray icon:** a full green dot means connected, a hollow ring means not connected, and a filling yellow pie shows a transfer. Closing the window keeps FlickFile running there.

| Key | Action |
|---|---|
| Ctrl+O / Ctrl+Shift+O | Choose files / a folder to send |
| Ctrl+V | Send the copied files |
| Ctrl+1, 2, 3 | Home, Activity, Settings |
| Esc | Close a dialog or the window |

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
powershell -ExecutionPolicy Bypass -File tests\ui-pairing.ps1
```

`FlickFile.exe --profile NAME` runs a separate copy with its own settings, for testing on one computer.
