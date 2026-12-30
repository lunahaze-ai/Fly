<div align="center">

<img src="src/Fly.Linux/Assets/fly.png" alt="Fly icon" width="96">

# Fly

**Copy on one PC, paste on the other. No cloud, no login, no setup.**

<!-- HERO: record a short GIF (Ctrl+C on one screen, Ctrl+V on the other), save it as docs/hero.gif,
     then replace the line below with:
     <img src="docs/hero.gif" alt="Copying a file on one PC and pasting it on the other" width="800"> -->
<sub>🎬 Demo GIF coming soon</sub>

![Platform: Windows and Linux](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0078D6)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![Stars](https://img.shields.io/github/stars/lunahaze-ai/Fly?style=flat&logo=github)](https://github.com/lunahaze-ai/Fly/stargazers)
[![Latest release](https://img.shields.io/github/v/release/lunahaze-ai/Fly?include_prereleases&label=release)](https://github.com/lunahaze-ai/Fly/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)

</div>

## Features

- 📋 **Unified clipboard:** Ctrl+C here, Ctrl+V there. Text, HTML and pictures.
- 📁 **File transfer:** copy and paste files. Interrupted transfers continue where they stopped.
- 🖱️ **One mouse and keyboard (trial):** push the pointer over the screen edge to the other computer.
- 🔒 **Encrypted:** AES-256-GCM with fresh keys for every connection.
- 🔄 **Auto-updates:** new versions install when you're not using Fly. You can turn this off.

Windows ↔ Windows, Windows ↔ Linux, Linux ↔ Linux.

## Install

1. **Download** `Fly.exe` (Windows) or `Fly-linux-x64` (Linux) from [Releases](https://github.com/lunahaze-ai/Fly/releases), on both computers.
2. **Run** it on both. On Linux: `chmod +x Fly-linux-x64 && ./Fly-linux-x64`
3. **Pair:** choose **Pair** on one, check that both show the same code, and choose **Yes, pair** on both.

## How it works

Fly's two copies find each other on your local network and connect directly, with no server in between. Pairing is an ECDH key exchange, and the six-digit code you compare proves that nobody is in the middle. After that, every connection gets fresh AES-256-GCM keys, and each file is checked with SHA-256 before it appears. What you copy never touches a cloud. The only thing that goes online is the update check on GitHub, which you can turn off.

## Documentation

<details>
<summary><b>🚀 Setup, step by step</b></summary>

1. Put Fly on both computers, in a folder where it can stay, and start it on both. A small panel opens near the tray.
   - **Windows:** `Fly.exe`
   - **Linux:** `Fly-linux-x64`. Make it runnable once: `chmod +x Fly-linux-x64 && ./Fly-linux-x64`. After that, Fly is in the app menu.
2. If Fly asks about the firewall, choose **Allow** and approve the prompt. (Ubuntu's firewall is off unless you turned it on, and then Fly doesn't ask.)
3. Keep the panel open on both. When the other computer appears, choose **Pair** on one of them. If it doesn't, choose **Not listed? Use its address**.
4. Check that both screens show the same code, then choose **Yes, pair** on both.

If you used version 0.1 (then called FlickFile), quit it first. Fly takes over its settings and pairing, and it can still connect to a computer that runs the old version.

</details>

<details>
<summary><b>📋 Everyday use</b></summary>

- **Copy and paste:** press Ctrl+C on one computer and Ctrl+V on the other. Fly asks before it sends copies above 100 MB (you can change this in Settings). Files you cut (Ctrl+X) are never sent. If the other computer is off or asleep, what you copied follows once it is back within 15 minutes, unless something newer was copied there. Copies that a password manager marked as secret don't follow later.
- **Text and pictures:** text, HTML and pictures up to 15 MB are sent as soon as you copy them. Both computers need version 0.5 or later. Copy while the other computer is in reach; an earlier copy isn't sent later. To stop sharing, turn off **Share the clipboard**.
- **Drag files (Windows):** drop them on the thin line at the screen edge or on the panel, and they go to the other computer's Fly folder. Existing files are never overwritten.
- **After an interruption:** click the notification, or send the same files again. The transfer continues where it stopped.
- **Tray icon:** the same as the app icon. A line at its lower edge shows a transfer; point at it to see whether you are connected. Click it to open the panel. To close the panel, click anywhere else, click the icon again, press Esc or use its close button. In GNOME, a click opens a menu with **Open Fly**.
- **Updates:** Fly looks for a new release on GitHub every six hours and downloads it in the background. It restarts with the new version when nothing is being sent and the panel is closed; on Windows it also waits until the computer hasn't been used for three minutes. Copied files can still be pasted afterwards. You can turn this off, or install at once, in Settings.

Fly keeps no list of what you sent or received.

Fly stays quiet: small copies arrive without any message, and notifications make no sound. They appear when files that were sent to you arrive, when a large copy is ready or waits for your OK, and when something fails.

| Key | Action |
|---|---|
| Ctrl+V | Send the copied files (Windows) |
| Ctrl+, | Settings |
| Esc | Go back or close the panel |

</details>

<details>
<summary><b>🖱️ Mouse and keyboard (trial)</b></summary>

Fly can move the mouse and keyboard to the other computer, as Deskflow does. It is off until you turn it on.

1. Stop Deskflow on both computers. Fly doesn't share the mouse while Deskflow runs. On Windows, Deskflow is a service that starts again with Windows, so closing its window isn't enough. In PowerShell as administrator: `Stop-Service Deskflow; Set-Service Deskflow -StartupType Manual`.
2. Click the Fly icon on one computer and turn on **Share mouse and keyboard**. The other one asks whether it may: choose **Share** there. In Settings, under **Mouse and keyboard**, choose where the other computer is; that one follows by itself, also later if it was off.
3. Move the pointer over that edge of the screen. Ctrl+Alt+Backspace takes it over without touching the edge, and on either keyboard brings it back.

The pointer doesn't leave by accident:

- In the upper right corner of the screen, where close buttons are, keep pushing for a moment (an eighth of a second). On Linux also in the upper left one, where GNOME has its Activities. Everywhere else the pointer crosses at once.
- While a program fills the screen, such as a video, keep pushing against the edge for a moment (a fifth of a second). A game that hides or confines the pointer keeps it on the computer you are using; the shortcut still works. On Linux this works with X11 only, and only the push: Wayland doesn't tell what is in front.
- **Cross the edge** in Settings can ask for that push always, or leave crossing to the shortcut alone. It is about leaving the computer you set it on. Under Wayland the shortcut can't take the mouse over, so that choice is missing there. If a game scrolls at the edge of the screen, choose **Shortcut only**.

It is meant to feel like one computer: Shift, Ctrl, Alt and the Windows key can be held while crossing, Caps Lock and Num Lock are the same on both, the pointer keeps its speed on screens of different scale, and a little light shows for a moment where it arrived.

**Arrival effect** in Settings chooses that light, for the computer you set it on. Each takes your accent colour, some with its neighbours too, and only fades if you turned animations off:

- **Ripple:** a fine ring opens, like a drop on water.
- **Glow:** a soft pool of light comes on and goes out.
- **Echo:** three rings, one inside the other.
- **Settle:** a ring comes in from outside and rests around the pointer.
- **Comet:** a point of light draws one circle.
- **Bloom:** a blossom of five petals opens.
- **Glass:** a small pane of glass, and a gleam that runs across it.
- **Silk:** three fine threads swing through each other.
- **Mosaic:** a field of small tiles lights up from the middle outwards.
- **Stardust:** points of light drift apart and twinkle.
- **Focus:** four corners close in on the pointer.

**Effect size** makes it smaller or larger. Linux desktops that can't show see-through windows show a plain ring instead.

**Pointer** in Settings, under **Mouse and keyboard**, changes how the pointer itself looks on that computer, in all programs. Each style has every shape: arrow, hand, text, resizing, busy and so on.

- **Onyx:** black with a fine white rim.
- **Pearl:** white and full, with a soft shadow.
- **Glass:** clear with a bright edge.
- **Ember:** amber, coral and magenta.
- **Halo:** a ring around a point, without an arrow. The point is what clicks.
- **Contour:** one fine line in wine red, with a breath of frost inside.
- **Fold:** folded paper in petrol, one side in the light and one in the shade.
- **Vertex:** an open arrow in cobalt blue, two strokes that meet.
- **Aurum:** a drop of liquid champagne gold.
- **Eclipse:** deep plum, with light on its edge alone.

It keeps the pointer size you chose in Windows. Your own pointers come back when you choose **Standard** or quit Fly; on Windows nothing is written into your settings, and in high contrast they stay as they are. A program that draws its own pointer, such as a game, still does. On Linux this needs GNOME, and programs that are already open may follow only after they start again.

**Windows+L** locks the computer that the mouse is on, if that is a Windows computer.

**Stay awake together:** while you use one computer, the other one doesn't go to sleep, so the mouse can always cross. This works between Windows computers and not on battery. The screen still turns off and locks as usual. You can turn it off in Settings.

The paired computer can then type and click on this one. If the connection drops, held keys are released within about two seconds and the mouse comes back. It also comes back when the computer you sit at is locked or shows a UAC prompt, and when either one goes to sleep. Point at the line below **Share mouse and keyboard** in Settings to see how long a round trip takes.

**Linux:** With Wayland, which Ubuntu uses, your desktop asks for permission. It needs GNOME 45 (Ubuntu 24.04) or Plasma 6.1. There are two questions: turn on the switch in each and choose **Share**. GNOME remembers the first answer; it asks the second one again each time Fly starts. While sharing is on, GNOME shows an orange symbol in the top bar; click it to stop. With X11 there are no questions.

Under Wayland, Ctrl+Alt+Backspace only brings the mouse back, and only on the keyboard whose mouse is in use, not on the Linux computer that is being controlled. There, use the orange symbol.

The lock screen of a Linux computer can't be controlled from the other one: the mouse goes back when it is locked.

**Windows lock screen, UAC prompts and administrator windows:** Windows keeps normal programs away from these. To control them on a Windows computer, Fly there asks for your OK as soon as both computers share the mouse: choose **Allow**. If you chose **Not now**, you find it in Settings under **Mouse and keyboard**, next to **Lock screen and UAC**. Windows asks for permission, then both computers show a code to compare. This also works on the sign-in screen after a restart. It can't send Ctrl+Alt+Del.

This installs a small service, a copy of Fly in `C:\Program Files\Fly Guard`. The service has a key of its own that only Windows and administrators can read, and accepts input only from the paired computer. Other programs on your computer can't use it to confirm a UAC prompt. But whoever controls the paired computer can, so set it up only if you trust that computer as much as this one. Updates of Fly don't change the service; Settings says when it needs one. While Fly is closed, the service rests until Fly or the computer starts again. **Remove** takes everything away again.

Without it:

- The mouse goes back when the controlled computer is locked or shows a UAC prompt.
- While an administrator window is in front on the controlled computer, such as Task Manager or an administrator's terminal, you can't click or type in it. Fly puts that window aside as soon as you move the mouse on, or brings the mouse back if Windows doesn't allow that.
- Fly tells you when one of these happens. Once the controlled computer is unlocked again, Fly there offers to set up the service.

While an administrator window is in front on the computer you sit at, Fly takes the focus from it when the mouse crosses, and gives it back when the mouse returns. If Windows doesn't allow that, the mouse stays, because your typing would go to that window, and Fly tells you.

Windows hides the pointer of a computer that has no mouse or touchpad. While the other computer moves it, Fly turns on Mouse Keys, an accessibility setting of Windows, so that you see it. The number pad still types numbers, nothing is saved, and it ends with Fly or as soon as a mouse is connected.

If Fly itself is ended by force on the computer you are controlling, a key you held at that moment can stay down. Press it once there to release it.

</details>

<details>
<summary><b>🤝 Using Fly with Deskflow</b></summary>

Fly shares the whole clipboard, so Deskflow no longer has to. You can turn off clipboard sharing in Deskflow's server settings. Leaving it on works too:

Deskflow 1.26 shares only text, images and HTML. It empties the clipboard on the other computer when files are copied, and again on each screen switch. Fly recognizes that and puts them back. See `src/Shared/Clipboard/ClipboardPolicy.cs`. On Linux, Fly puts them back only while the pointer is on that computer; `src/Fly.Linux/X11Clipboard.cs` explains why.

</details>

<details>
<summary><b>🐧 Linux notes</b></summary>

- Needs a 64-bit PC and a desktop with X11 or XWayland, such as Ubuntu (GNOME), KDE Plasma, Cinnamon or Xfce.
- The tray icon needs a tray. Ubuntu has one; plain GNOME needs the "AppIndicator" extension. Without a tray, start Fly again to open its panel.
- After you copy files, Fly offers them as files only. Pasting them into a text field no longer gives their paths. Otherwise Deskflow would carry the paths over in place of the files.
- Names that Windows can't store are changed there: `12:30.txt` becomes `12_30.txt`. Links are sent as the files they point to; links to folders are left out.
- With `firewalld`, open the ports yourself if the other computer can't connect: `sudo firewall-cmd --permanent --add-port=52526/tcp --add-port=52525/udp && sudo firewall-cmd --reload`.

</details>

<details>
<summary><b>🔒 Security</b></summary>

- An unpaired computer accepts pairing requests only while its panel is open, and a paired one accepts none.
- Pairing uses an ECDH key exchange with a commitment; the six digits prove that nobody is in between.
- Copied text and pictures are kept in memory only, never on disk. That includes passwords: Fly sends them like other text. If the password manager marks them, clipboard histories on the other computer are asked not to keep them, and they are removed there when the password manager clears them here.
- Every connection gets fresh AES-256-GCM keys. File names are encrypted too, and each file is checked with SHA-256 before it appears.
- Pairing keys are stored in Windows Credential Manager. On Linux they are in `~/.config/Fly/keys`, readable only by you, like SSH keys.
- Updates come only from this repository over HTTPS and must match the SHA-256 that GitHub lists. They are not signed separately, so whoever can publish releases here can update every copy of Fly.
- The update check sends GitHub nothing but the Fly version. Nothing else leaves your network.
- Computer names, IP addresses and the fact that Fly is running are visible on the local network.

</details>

<details>
<summary><b>🛠️ Build and test</b></summary>

Needs the .NET 10 SDK.

```powershell
dotnet publish src\Fly -c Release -o publish
dotnet publish src\Fly.Linux -c Release -o publish\linux
dotnet test Fly.sln
powershell -ExecutionPolicy Bypass -File tests\smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ui-pairing.ps1
powershell -ExecutionPolicy Bypass -File tests\update.ps1
```

`src/Shared` is the same on both systems; `src/Fly` is the Windows app and `src/Fly.Linux` the Linux app, which uses [Avalonia](https://avaloniaui.net). Avalonia's build tools report anonymous statistics unless `AVALONIA_TELEMETRY_OPTOUT=1` is set; the app itself doesn't.

On Linux (the tests run on virtual screens of their own; see each script for what it needs):

```bash
dotnet publish tests/Fly.Linux.Tests -c Debug --self-contained -o publish/linux-tests
tests/linux.sh publish/linux-tests
tests/linux-wayland.sh publish/linux-tests  # needs gnome-shell and xdg-desktop-portal-gnome
tests/linux-update.sh publish/linux/Fly NEWER_FLY
tests/linux-peer.sh publish/linux/Fly    # Windows with Linux
```

To release: raise `Version` in `src/Directory.Build.props`, publish both, and create a GitHub release with the tag `vX.Y.Z` and the files `Fly.exe` and `Fly-linux-x64` (the published `Fly`, renamed). Every copy with updates on installs it, pre-releases included; drafts are ignored.

`Fly.exe --profile NAME` runs a separate copy with its own settings, for testing on one computer.

</details>

## Contributing

Bug reports, ideas and pull requests are welcome. [Open an issue](https://github.com/lunahaze-ai/Fly/issues) first for anything big. To build Fly and run the tests, see **Build and test** above.

<!-- TODO: add a CONTRIBUTING.md and link it here -->

---

<div align="center">

**Star this repo if you find it useful ⭐**

</div>
