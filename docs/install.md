# Install

Nightly builds are on the [releases page](https://github.com/CommanderTvis/tereditor/releases/tag/nightly). The `nightly`
release moves every night. Every night also gets a dated release, such as
[nightly-2026-11-15](https://github.com/CommanderTvis/tereditor/releases/tag/nightly-2026-11-15), whose links never change. Old days stay. To build
from source instead, see [Building](develop/building.md).

## macOS

With [Homebrew](https://brew.sh), install from the [tap](https://github.com/CommanderTvis/homebrew):

```sh
brew trust --tap commandertvis/homebrew
brew tap commandertvis/homebrew https://github.com/CommanderTvis/homebrew
brew install --cask commandertvis/homebrew/tereditor
```

The cask always downloads the current nightly, so update it with
`brew upgrade --cask --greedy commandertvis/homebrew/tereditor`.

If you use the `.dmg`, move the app to Applications, then run this in Terminal:

```sh
xattr -dr com.apple.quarantine /Applications/tereditor.app
```

## Windows

Download the x64 or ARM64 ZIP, right-click it and choose Extract All. Then open `client\tereditor.exe`.
Windows may show “Windows protected your PC”, because the app has no publisher signature. Click More info, then Run anyway.
The standalone host is `host\tereditor-host.exe`. Windows 10 1809 or later and Git for Windows are required. See
[Windows](windows.md) for running a host and platform limits.

WinGet also works through the [WinGet source](https://github.com/CommanderTvis/winget). To add the
source, right-click the Start button and choose Terminal (Admin) or Windows PowerShell (Admin). Add it once, then install. If you added it earlier under the old name, run
`winget source remove --name thinkrail` first.

```powershell
winget source add --name commandertvis --arg https://commandertvis-winget.vercel.app --type Microsoft.Rest
winget install --id CommanderTvis.Tereditor --exact --source commandertvis --scope user
```

WinGet adds no command alias, so launch `client\tereditor.exe` from the install folder.

## Linux

Download the AppImage for x64 or ARM64. It needs glibc 2.35 or newer (Ubuntu 22.04 or newer), an X11 or XWayland session and Git 2.36 or newer.

```sh
chmod +x tereditor-nightly-linux-x64.AppImage
./tereditor-nightly-linux-x64.AppImage
```

Without FUSE, run it with `--appimage-extract-and-run`. See [Linux](linux.md) for the libraries it needs and how it
differs from macOS.

## Android

Install the APK from the releases page. The app is a client for a tereditor host on another machine, so set up
a host first. See [Android client](android.md) and [Pair over Tailscale](tailscale.md).

## Host for the browser client

One command downloads and starts a host without a window. See [Start a host from the browser page](remote.md#start-a-host-from-the-browser-page).

## Tools not found

An app started from the Dock, Finder, a desktop launcher or the Start menu does not get your shell's PATH. So at start
tereditor asks your login shell for its PATH in the background (on Windows it reads the system and user PATH), and
finds `gh`, `git`, `go`, language servers and agent CLIs there. Settings › Host › Tool PATH shows the PATH in use and
where it came from. If a tool is still not found, add its folder under Extra folders, or fix your shell start-up files
and choose Read again. The host sets `TEREDITOR_RESOLVING_ENVIRONMENT=1` while it asks, so a slow start-up file can
skip work then.

## First run

Open a project with **+** in Projects or ⌘O, then create a workspace with ⌘N. [Using tereditor](using.md) covers the
rest.
