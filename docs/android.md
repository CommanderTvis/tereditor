# Android client

The Android app is a client for a tereditor host on another machine. It shows the same workbench, while projects,
settings, plugins and shells stay on the host.

## What you can do

- Browse files, edit code and review changes.
- Use the host's terminals and agents.
- Share a file, a screenshot or text from another app to tereditor. It goes to the next Claude Code or Codex terminal that is
  ready. One share holds up to 64 MB.
- Close the app or lose the connection, and the work keeps running on the host.

## Layout

- A wide window gets the desktop layout: the project rail, the center and the side tools, with Settings in the top bar.
  That is a tablet in either orientation, an unfolded foldable, or the app's window on a monitor in Android's desktop
  mode (with a mouse and keyboard, as on the desktop). A window at least 600 dp wide counts as wide.
- A phone, in either orientation, and any window narrower than 600 dp put Projects, the current tab, Tools and
  Settings on separate pages, reached from a bottom bar.
- The layout follows the window as it is resized, turned, unfolded or moved to another display, and opens again on
  the same workspace and tab. While a file has unsaved edits, the change waits until they are saved or discarded;
  agents and terminals keep running on the host through it.

## Requirements

- Android 7.0 or later, on arm64 or x86-64.
- A running host, either the desktop app with its listener on or the standalone `tereditor-host`. See
  [Remote hosts and clients](remote.md).
- A network the phone shares with the host. The connection is not encrypted by itself, so use an encrypted network such
  as Tailscale.

## Connect

Choose one of three ways on the connect screen.

1. Over Tailscale, which needs no addresses or tokens. See [Pair over Tailscale](tailscale.md).
2. By QR code. In the desktop app, show the code in Settings › Host, then choose Scan QR code.
3. By hand. Enter the host's address and token. The port is 54123 when none is given.

The app remembers the host and connects by itself on the next launch. Settings › Host › Disconnect forgets the token.
If the host does not answer for 45 seconds while the app is open, the app returns to the connect screen. The address and token
stay filled in.

<img src="screenshots/desktop-host-pairing.png" alt="Desktop Host settings with the listener running and a QR code for pairing a phone" width="640">

## Screenshots

| Connect over Tailscale | Claude Code terminal | Agent tools |
| --- | --- | --- |
| <img src="screenshots/android-tailscale-connect.png" alt="The Android connect screen with a Tailscale host found and a Pair and connect button" width="240"> | <img src="screenshots/android-terminal.png" alt="Claude Code running in a terminal on the host, shown on an Android phone" width="240"> | <img src="screenshots/android-tools.png" alt="The Android Tools page with the Claude Code pane's Context tab listing instruction files and token counts" width="240"> |

## Build from source

The build commands are in [scripts/README.md](../scripts/README.md).
