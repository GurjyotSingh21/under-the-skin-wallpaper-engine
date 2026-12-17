# underTheSkin

A live wallpaper engine for Windows that plays videos, web pages and pictures behind your desktop icons, with a clock that can stand **behind the subject** of the wallpaper.

![Four depth wallpapers, each with the clock behind the mountain](docs/desktop.jpg)

**You bring the wallpapers.** The app comes with the clock faces and their fonts, but no wallpapers, so your library starts empty.

It draws on top of the Windows wallpaper instead of replacing it. Your Windows wallpaper setting is never changed, no administrator rights are needed, and closing the app brings the normal desktop straight back.

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Setup](#setup)
- [Using it](#using-it)
- [How it works](#how-it-works)
- [Project layout](#project-layout)
- [Development](#development)
- [Where your data lives](#where-your-data-lives)
- [Troubleshooting](#troubleshooting)
- [Known limits](#known-limits)
- [Privacy](#privacy)
- [Credits and licences](#credits-and-licences)

## Features

- **Live wallpapers:** videos, animated GIFs, local web pages (HTML, CSS, JS, canvas, WebGL) and websites.
- **Depth wallpapers:** the clock sits behind the person or object in a picture. It works for videos too, and the subject keeps moving.
- **On-device cut-outs:** two AI models find the subject on your own PC. *Quick* is built in; *Refined* is a one-time download.
- **17 clock faces:** 11 oversized ones made for depth and 6 for everyday use. You can drag them into place and set the size, colour and spacing.
- **A clock for each type:** still, live and depth wallpapers each remember their own clock.
- **Slideshows:** mix any wallpapers, in order or shuffled, changing every 5 minutes to once a day.
- **Several monitors:** one wallpaper everywhere, or a different one on each display.
- **Auto-import folder:** files you drop in are added to your library automatically.
- **Power saving:** can stop drawing behind full-screen apps and hold wallpapers still on battery.

![The Depth page, with the clock panel on the right](docs/depth-page.jpg)

## Requirements

| | |
|---|---|
| **Windows** | Windows 11, 64-bit. Built and used on 24H2. The code also supports the older desktop layout, but that is not tested. |
| **Microsoft Edge WebView2 Runtime** | Included with Windows 11. |
| **.NET 10 SDK** | Needed only to build. The installed app carries its own runtime. |
| **Disk space** | About 140 MB installed, plus 224 MB if you download *Refined*. |
| **Memory** | *Refined* needs about 5 GB free while it works. *Quick* uses about 0.4 GB. |

## Setup

1. **Install the .NET 10 SDK** if you don't have it. Download it from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0), or run:

   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```

2. **Get the code:**

   ```powershell
   git clone https://github.com/GurjyotSingh21/wallpaper-engine.git
   cd wallpaper-engine
   ```

3. **Build and install** for your user account:

   ```powershell
   powershell -ExecutionPolicy Bypass -File install.ps1
   ```

   This installs to `%LOCALAPPDATA%\Programs\underTheSkin` and adds Desktop and Start menu shortcuts. If underTheSkin is already running, the script closes it first.

4. **Open underTheSkin** from either shortcut and add your first wallpaper, or drag a file onto the window. It goes onto your desktop straight away.

**To update,** run `git pull`, then step 3 again. Your library and settings are kept.

**To uninstall,** run:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall
```

This keeps your library. Delete `%LOCALAPPDATA%\underTheSkin` as well to remove everything.

## Using it

Pick on the left, preview and adjust on the right. Selecting a wallpaper only previews it. **Use**, a double-click or Enter puts it on the desktop, and you can undo that from the message that follows.

| Page | What it's for |
|---|---|
| **Wallpapers** | Still pictures: JPG, PNG, BMP, WebP, AVIF, SVG |
| **Live** | Videos (MP4, M4V, WebM, MOV, OGV), GIFs, web folders with an `index.html`, and websites. Point at a local one to see it move. |
| **Depth** | Pictures and videos with a cut-out. **Make from a picture or video** creates more. |
| **Clock** | Every face shown on a wallpaper you choose. **Use** applies the face and the picture together. |
| **Slideshows** | Groups of wallpapers that change on a timer |
| **Settings** | Cut-out method, power saving, auto-import folder, fonts and Exit |

The footer shows what is on your desktop, with only the controls that apply to it. Closing the window leaves your wallpaper running in the system tray. Choose **Exit** in the tray menu or Settings to stop it.

![The Clock page, showing the faces on a chosen wallpaper](docs/clock-page.jpg)

### Making a depth wallpaper

Select a picture or video, then choose a method:

| | Quick | Refined |
|---|---|---|
| **Model** | U²-Net-P, 4.6 MB, built in | BiRefNet-lite, 224 MB, downloaded once |
| **Time for a picture** | 3 to 5 seconds | 15 to 45 seconds |
| **Time for a video** | 10 to 25 seconds | 1 to 4 minutes (estimated) |
| **Best for** | One clear subject on a simple background | Hair, fine edges and busy scenes |

Quick checks its own result and declines rather than give you a poor cut-out. For pictures, you can also supply your own transparent PNG.

A video gets one cut-out for its whole loop. This works when the subject stays roughly in place, and is declined when the subject moves too much or the scene changes.

### Keyboard

| Key | Action |
|---|---|
| Arrow keys | Move between wallpapers |
| Enter | Use the selected wallpaper |
| F2 | Rename |
| Delete | Remove from the library |
| Ctrl+F | Search |

## How it works

```mermaid
flowchart LR
    UI["App window<br/>(HTML in WebView2)"] -- commands --> MF[ManagerForm]
    MF -- state --> UI
    MF --> AC[AppController]
    AC --> LIB["Library<br/>and settings"]
    AC --> WW["One wallpaper window<br/>per display (WebView2)"]
    WW --> DL["DesktopLayer:<br/>behind the icons"]
    AC --> CUT["Cut-out process<br/>(ONNX Runtime)"]
```

**Getting behind the icons.** `DesktopLayer` asks Explorer to split the desktop into layers, using an undocumented message, then places one borderless window per display between the wallpaper and the icons:

| Windows | Where the window goes |
|---|---|
| 11 24H2 and later | Inside `Progman`, directly below the icons |
| Earlier | Inside the `WorkerW` window that holds the wallpaper |

A check every 1.5 seconds reattaches the windows if Explorer restarts or the displays change.

**Drawing.** Each window is a WebView2. `player.html` plays pictures and videos, and `clock.js` is added to every page, so the clock works over websites too.

**Depth.** For a picture, the cut-out subject is drawn over the clock. For a video, the clock is hidden where the subject is, using a CSS mask. The video itself is never copied or frozen, so it can't drift out of step.

**Cut-outs.** The models run on the CPU in a separate low-priority process that exits when it's done, so nothing stays in memory. Video frames are read through a hidden WebView2, so no video decoder is bundled.

**The app window** is a local page. `UiServer` answers its requests inside the app, so no network port is opened.

## Project layout

| Path | Contents |
|---|---|
| `Program.cs` | Entry point, single-instance check and the cut-out process switch |
| `AppController.cs` | Tray icon, wallpaper windows, slideshows, auto-import and cut-out jobs |
| `DesktopLayer.cs`, `Native.cs` | Placing windows behind the icons, and the Windows API calls |
| `WallpaperWindow.cs` | The window that draws on one display |
| `Library.cs` | Wallpapers, slideshows and settings |
| `Clock.cs` | Clock faces, placement and fonts |
| `DepthCutter.cs`, `DepthCutter.Quick.cs`, `VideoFrames.cs` | Finding the subject in pictures and videos |
| `ManagerForm.cs`, `UiServer.cs` | The app window's host, and its in-process file server |
| `Problems.cs` | Turns errors into plain messages |
| `Assets/` | The app's interface, player, clock, fonts and Quick model |
| `licenses/` | Licences of the bundled fonts and Quick model |
| `install.ps1` | Build, install and uninstall |

## Development

Build a release into `bin/`:

```powershell
dotnet build -c Release
```

Only one copy can run at a time, and every build uses the same library and settings. Exit the installed app before you run a development build, and keep old builds out of any startup or launcher list: an older build may not understand newer settings.

The interface is plain HTML, CSS and JavaScript with no build step. The files are embedded in the app, so rebuild after changing them.

There is no automated test suite yet.

## Where your data lives

Everything is in `%LOCALAPPDATA%\underTheSkin`:

| Item | Contents |
|---|---|
| `library\` | Copies of your wallpapers and their cut-outs. Your originals are never changed. |
| `settings.json` | Settings, clocks and slideshows |
| `models\` | The Refined model, if downloaded |
| `fonts\` | Fonts you supply |
| `thumbs\` | Previews, remade when needed |
| `undertheskin.log` | Log file |

If the settings file can't be read, the app keeps it as `settings.unreadable-<date>-<time>.json`, starts empty and tells you. Values it doesn't recognise fall back to their defaults.

## Troubleshooting

| Problem | What to do |
|---|---|
| The window says WebView2 is missing | Install the [Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), then restart the app. |
| A video won't play | Convert it to MP4 with H.264, then add it again. |
| Quick declines a picture | Try Refined, or use your own transparent PNG. |
| Refined says there isn't enough memory | Close some large apps and try again. It needs about 5 GB free. |
| The wallpaper vanished after Explorer restarted | Wait a few seconds. The app reattaches by itself. |
| Something else | Check `undertheskin.log` in the data folder. |

## Known limits

- The app does not start with Windows. This is deliberate: adding itself to startup was flagged by endpoint security software.
- GIFs, web wallpapers and websites can't have depth.
- Quick misses many complicated pictures, especially where the subject blends into the background.
- The method for drawing behind the icons is undocumented, so a future Windows update could break it.
- The lock screen is not changed.

## Privacy

Your wallpapers stay on your PC, and the app has no account, telemetry or analytics of its own. It goes online only to:

- download the Refined model once, from Hugging Face, when you ask for it. The file is checked against a fixed SHA-256 hash.
- show a website you chose as a wallpaper.
- open a font's download page in your browser when you click its link.

## Credits and licences

The code is released under the [MIT licence](LICENSE). The bundled parts below keep their own licences.

| Component | Licence |
|---|---|
| [U²-Net](https://github.com/xuebinqin/U-2-Net) (Quick model) | Apache 2.0, in [`licenses/`](licenses/Apache-2.0-U2-Net.txt) |
| [BiRefNet](https://github.com/ZhengPeng7/BiRefNet) (Refined model, downloaded separately) | MIT |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | MIT |
| [Microsoft WebView2 SDK](https://www.nuget.org/packages/Microsoft.Web.WebView2) | Microsoft licence, included in the package |
| Clock fonts, reduced to the characters the clock uses | SIL Open Font License 1.1, in [`licenses/`](licenses/OFL-1.1.txt) |

The Weekday and Greeting faces look best with the Anurati and Osaka Pulse fonts. Both are free for personal use only, so they aren't included. You can add them in **Settings**.

The scenes in the screenshots were generated for this page and aren't part of the app.
