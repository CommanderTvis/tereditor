# Remote hosts and clients

Your files, Git operations and shells run on the host machine. A client gives you the workbench to use them.

## Clients

| Client | Platforms | Notes |
| --- | --- | --- |
| Desktop | macOS, Windows (x64, ARM64), Linux (x64, ARM64) | Works on local projects directly, or connects to a remote host. Each window keeps its own layout. |
| [Android](android.md) | Android 7.0 or later | Connects to a host on another machine. |
| Browser | WebAssembly | Connects to a host too. |

iOS is not supported yet. See [Windows](windows.md) and
[Linux](linux.md) for setup and platform limits.

## Hosting

There are two ways to run a host.

- In the desktop app, turn on the listener in Settings › Host. Local work keeps using direct calls while it listens for
  remote clients. Turn on Serve on start there to start listening each time the app starts. It uses the address and
  port shown on that page, and a new token each time. If it cannot start, for example because the port is in use, the
  Host page says so.
- As a standalone host, run `tereditor-host` without a desktop window.

The host keeps its settings in `~/.tereditor/host` (or the folder in `TEREDITOR_STATE_DIR`) and its terminals until it
stops.

### Try the standalone host

This example runs the host and the app on your own machine, with the same token.

```sh
TEREDITOR_TOKEN=your-token artifacts/host/tereditor-host
TEREDITOR_REMOTE=http://127.0.0.1:54123 TEREDITOR_TOKEN=your-token artifacts/tereditor.app/Contents/MacOS/tereditor
```

### Start a host from the browser page

Run this in your project folder. The browser client shows the same commands under "Start a host on this computer".

macOS and Linux:

```sh
curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash
```

Windows (PowerShell):

```powershell
irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1 | iex
```

The host prints its address and a pairing code. Enter both in the page and leave the token blank. The code works once, for five minutes.

The script downloads the nightly build, checks it against `SHA256SUMS` and starts the host. Ctrl+C stops it. Run the command again to start the installed host. To get a newer nightly, uninstall it first. Builds exist for Apple silicon Macs, and for Linux and Windows on x64 and ARM64.

Everything goes into `~/.tereditor/host-install`, or `%LOCALAPPDATA%\tereditor-host` on Windows. It needs a normal user and changes nothing system-wide.

If Chrome, Edge or Brave asks for "Local network access", click Allow. If you blocked it, click the icon left of the address bar, open Site settings and allow it.

To uninstall on macOS or Linux:

```sh
curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash -s -- uninstall
```

On Windows:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1))) uninstall
```

It stops the host and removes the install folder. Then it asks whether to delete `~/.tereditor/host` too, which holds the host's settings, projects list and workspaces.

### Use another machine

1. Set the host's `TEREDITOR_BIND` to its Tailscale IP.
2. Use that address in `TEREDITOR_REMOTE` on the client.

Remote connections are not encrypted by themselves, so use an encrypted network such as Tailscale. To skip addresses and
tokens entirely, see [Pair over Tailscale](tailscale.md).

## See also

- [Building](develop/building.md) for the desktop run instructions.
- [Android client](android.md).
