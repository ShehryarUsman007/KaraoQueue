# KaraoQueue

A **very basic** karaoke singer rotation app. It was made at the request of a karaoke group in Windsor, Ontario, and built around exactly what they needed, nothing more. It isn't meant to be a general-purpose karaoke tool, so **anyone is free to modify it however they like** for their own group (see [LICENSE](LICENSE)).

## Download

Get the latest version from the [Releases page](https://github.com/ShehryarUsman007/KaraoQueue/releases/latest). Nothing else needs to be installed: .NET is bundled.

- **Windows:** `…-Setup.exe` (installer, no admin rights needed)
- **Ubuntu / Debian:** `.deb`
- **Fedora / openSUSE:** `.rpm`
- **Any Linux:** `.AppImage`
- **Mac:** `…-macOS-AppleSilicon.zip` (M1–M4) or `…-macOS-Intel.zip`. The Mac app isn't signed by Apple, so the first time it's blocked: open it once, then go to System Settings → Privacy & Security → **Open Anyway**.

So far it has been tested on **Fedora 45 Workstation**, **Ubuntu 24.04 LTS** and **Windows 11**. The other downloads (AppImage, Mac) are built the same way but haven't been tried yet.

## What it does

- Pick tonight's singers from a saved list and shuffle the order (Fisher–Yates shuffle).
- **Next / Previous** move through the turns; the current singer is highlighted in a scrollable list, which scrolls by itself to keep the highlight on screen when Next or Previous is used (button or remote).
- **Presentation remote** (keyboards named "…Present…", e.g. "Wireless Present Keyboard"), whether or not KaraoQueue is the focused window:
  - down = **Next**, up = **Previous** (the button flashes as if clicked)
  - hold down = **Add** menu, hold up = **Remove** menu (the remote itself decides how long a hold is, about 1–2 s). Holding up sends **Shift+F5** one time and **Escape** the next (a slideshow start/end button); KaraoQueue treats both as hold up.
  - in those menus: down/up move through the names, **Tab** ticks/unticks, hold down = Add/Remove, hold up = Cancel. The remote sends Tab about 0.6 s late, so a quick Tab then down still ticks the name you were on.
  - **Linux**: the .rpm/.deb install a udev rule so KaraoQueue reads the remote directly; the remote's buttons then only go to KaraoQueue and your real keyboard keeps all its keys. The AppImage can't install it by itself: when a remote is plugged in, KaraoQueue asks once and installs the rule with your password (**Allow**). Until then (or after **Don't ask again**), only down/up work, through GNOME's global shortcuts (GNOME asks once to allow them; Page Down/Page Up then go to KaraoQueue from every keyboard).
  - **Windows**: Page Down/Page Up go only to KaraoQueue, from every keyboard, whether KaraoQueue or another app is in front. The remote's hold and Tab keys are picked out from the remote only, but they also reach the app in front (Tab doesn't move the focus between KaraoQueue's buttons). What the remote sends is written to `%AppData%\KaraoQueue\remote-log.txt`, for finding problems.
    > ⚠️ **Windows: browsers in the background.** Holding up sends Shift+F5, and on Windows that also reaches whatever app is in front. In browsers (Firefox, Chrome, Edge) Shift+F5 reloads the page, so a page can reload while you use the remote. Change any shortcut that is Shift+F5 in the apps you keep open (or keep the browser out of the front) while running KaraoQueue.
  - **macOS**: asks once for Accessibility and Input Monitoring permission (System Settings → Privacy & Security).
- **Late singers** are inserted right before whoever is singing, so they are skipped for the rest of this round and sing from the next round.
- **Add / Remove** open an alphabetical checklist of names. The first add of the night shuffles automatically; a **Shuffle** button for reshuffling later can be turned on in Options.
- **Options → Settings** lets you set the RGB colours and transparency (A, 0–255; not for the gradient) of the button text, background gradient, highlight, names in this round and names waiting for the next round, make the button and name text bigger or smaller, and turn the Shuffle button on or off.
- **Options → Edit File** opens the saved singer list (one name per line) in your default text editor.
- **Options → Add/Change Image** picks a .png or .jpg of max **400 × 225 pixels** (e.g. your group's logo) to show in the bottom-left corner (smaller pictures keep their size, with see-through space around them). Picking a new one replaces the old one; **Options → Remove Image** takes it away.
- The window is as tall as the screen and everything in it scales, so it looks the same on HD, 1440p or 4K displays. Dragging it onto a screen with a different resolution resizes it to fit, and it reopens where it was last closed.

## Where the data is stored

| File | Contents |
|---|---|
| `%AppData%\KaraoQueue\singers.txt` | saved singer names, one per line |
| `%AppData%\KaraoQueue\remote-log.txt` | Windows only: the presentation remote's key presses since KaraoQueue started (for finding problems) |
| `%AppData%\KaraoQueue\logo.png` | the picture chosen with Add/Change Image (always saved as PNG) |
| `%AppData%\KaraoQueue\settings.txt` | colours, text sizes and the Shuffle setting chosen in Options → Settings, and where the window was last closed |

(On Linux/macOS this is `~/.config/KaraoQueue/`. Version 1.0.0, then called Karaoke Shuffler, used a `Singer_Selector` folder; KaraoQueue copies it over on first start.)

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). The app uses the [Uno Platform](https://platform.uno/) (C# only, no XAML), which is pulled in automatically through NuGet.

```
dotnet run --project Singer_Selector.csproj
```

It runs on Windows, Linux and macOS.

### Building the release files

`packaging/build.sh` builds the Windows installer, .deb, .rpm, AppImage and macOS zips into `dist/`. It needs `makensis` (NSIS), `rpmbuild`, `dpkg-deb`, `rsvg-convert` and `zip`.

GitHub Actions runs the same script only when a tag like `v1.3.0` (matching `<Version>` in `Singer_Selector.csproj`) is pushed, and publishes a release with all the files attached. Pushes to `main` don't build anything; **Actions → Build → Run workflow** builds by hand without a release.

## Code layout

- `Program.cs`: the window, layout, buttons, pop-up menus and screen scaling
- `Selector.cs`: the rotation logic (shuffle, late singers, next/previous, add/remove)
- `AppSettings.cs`: the Options colours and text sizes, and saving/loading them
- `packaging/`: icon, installer/package definitions and the build script
