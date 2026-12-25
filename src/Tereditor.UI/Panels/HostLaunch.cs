namespace Tereditor.UI.Panels;

public enum HostOs { Windows, MacOs, Linux, Other }

/// <summary>One way to start a host: some words, and the text to copy when there is any.</summary>
public sealed record LaunchOption(string Id, HostOs Os, string Title, string Steps, string Command);

/// <summary>
/// What the browser's connect screen offers for starting a host, in the order that suits the visitor's system. Only things the
/// nightly release really publishes appear here; a row for a new asset is one more entry in <see cref="All"/>.
/// </summary>
public static class HostLaunch
{

    /// <summary>
    /// Reads the system from the browser's own words: <c>navigator.userAgentData.platform</c> or <c>navigator.platform</c>, then the
    /// user agent. Phones and tablets are <see cref="HostOs.Other"/>, since they cannot run a host.
    /// </summary>
    public static HostOs Detect(string? platform, string? userAgent)
    {
        var text = ((platform ?? "") + " " + (userAgent ?? "")).ToLowerInvariant();
        if (text.Contains("android") || text.Contains("iphone") || text.Contains("ipad") || text.Contains("cros")) return HostOs.Other;
        if (text.Contains("win")) return HostOs.Windows;
        if (text.Contains("mac")) return HostOs.MacOs;
        if (text.Contains("linux") || text.Contains("x11")) return HostOs.Linux;
        return HostOs.Other;
    }

    /// <summary>The options for a system, its own first and the rest after.</summary>
    public static (IReadOnlyList<LaunchOption> First, IReadOnlyList<LaunchOption> Other) Order(HostOs os) =>
        ([.. All.Where(option => option.Os == os)], [.. All.Where(option => option.Os != os)]);

    // The Windows archive holds host/tereditor-host.exe beside the desktop client. SHA256SUMS lists every release file. The host
    // prints its address and a one-time pairing code; the page asks for that code, so no token is copied.
    // Every script keeps all it creates in one per-user folder with a manifest whose first line is the marker. The uninstall scripts
    // read that manifest and delete only the paths it records inside the folder. The folder and the marker are shared constants.
    public const string Marker = "tereditor-host-install v1";
    public const string UnixDirectory = "$HOME/.tereditor/host-install";
    public const string WindowsDirectory = @"%LOCALAPPDATA%\tereditor-host";

    private const string UnixDirLine = "dir=\"" + UnixDirectory + "\"";
    // The start scripts are pasted into an interactive shell, like the uninstall: one function with a subshell body, called on the
    // last line, so set -eu, exit and the trap never reach that shell. The host stays a foreground job, so Ctrl+C still stops it.
    // After the install folder exists, the trap names the step that failed.
    private const string UnixFailed =
        "[ $? -eq 0 ] || echo \"The host did not start. This step failed: $step. Run the uninstall command before you try again.\" >&2";
    private const string UnixHostEnd = """
        [ "$code" -eq 0 ] || [ "$code" -eq 130 ] || echo "The host stopped with exit code $code." >&2
        exit "$code"
        )
        start_tereditor_host
        """;
    private const string UnixGuard = """
        set -eu
        [ "$(id -u)" -ne 0 ] || { echo 'Run this as a normal user, not as root.' >&2; exit 1; }
        [ -n "${HOME:-}" ] && [ "$HOME" != / ] || { echo 'HOME is not set.' >&2; exit 1; }
        """;

    public static IReadOnlyList<LaunchOption> All { get; } =
    [
        new("windows-script", HostOs.Windows, "PowerShell script",
            "Run in PowerShell as a normal user, in your project folder. It downloads the nightly build, checks it against SHA256SUMS and starts the host. It installs only into " + WindowsDirectory + " and writes manifest.txt there. It adds no service, PATH entry or registry key.",
            $$"""
            & {
            $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
            $me = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
            if ($me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this as a normal user, not as administrator.' }
            $arch = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
            $name = "tereditor-nightly-win-$arch.zip"
            $base = 'https://github.com/CommanderTvis/tereditor/releases/download/nightly'
            $dir = Join-Path $env:LOCALAPPDATA 'tereditor-host'
            if (Test-Path -LiteralPath $dir) { throw "Already installed in $dir. Run the uninstall command first." }
            $state = Join-Path $env:USERPROFILE '.tereditor\host'
            New-Item -ItemType Directory $dir | Out-Null
            $manifest = Join-Path $dir 'manifest.txt'
            Set-Content -LiteralPath $manifest -Encoding utf8 -Value @('{{Marker}}', "source=$base/$name", 'release=nightly', "date=$((Get-Date).ToUniversalTime().ToString('o'))", "state=$state", "path=$dir\$name", "path=$dir\SHA256SUMS", "path=$dir\files", "path=$dir\host.pid")
            Invoke-WebRequest "$base/$name" -OutFile "$dir\$name"
            Invoke-WebRequest "$base/SHA256SUMS" -OutFile "$dir\SHA256SUMS"
            $want = (Get-Content "$dir\SHA256SUMS" | Where-Object { $_ -match ('  ' + [regex]::Escape($name) + '$') }) -replace '\s.*$', ''
            if (-not $want -or (Get-FileHash "$dir\$name" -Algorithm SHA256).Hash -ne $want) { throw 'The download does not match SHA256SUMS. Not running it.' }
            Add-Content -LiteralPath $manifest -Encoding utf8 -Value "sha256=$want"
            Expand-Archive "$dir\$name" "$dir\files"
            Remove-Item -LiteralPath "$dir\$name"
            $env:TEREDITOR_ROOT = (Get-Location).Path
            $run = Start-Process "$dir\files\host\tereditor-host.exe" -WorkingDirectory $env:TEREDITOR_ROOT -NoNewWindow -PassThru
            Set-Content -LiteralPath "$dir\host.pid" -Value $run.Id
            $run.WaitForExit()
            }
            """),
        new("macos-script", HostOs.MacOs, "Shell script",
            "Run in Terminal as a normal user, in your project folder. Needs an Apple silicon Mac. It downloads the nightly disk image, checks it against SHA256SUMS, copies the app into " + UnixDirectory + " and runs its host without a window. It writes manifest.txt there and changes nothing else.",
            $$"""
            start_tereditor_host() (
            {{UnixGuard}}
            name=tereditor-nightly.dmg
            base=https://github.com/CommanderTvis/tereditor/releases/download/nightly
            {{UnixDirLine}}
            [ ! -e "$dir" ] || { echo "Already installed in $dir. Run the uninstall command first." >&2; exit 1; }
            mkdir -p "$dir"
            step='writing manifest.txt'
            trap '{{UnixFailed}}; hdiutil detach -quiet "$dir/mnt" 2>/dev/null || true' EXIT
            printf '%s\n' '{{Marker}}' "source=$base/$name" release=nightly "date=$(date -u +%Y-%m-%dT%H:%M:%SZ)" "state=$HOME/.tereditor/host" "path=$dir/$name" "path=$dir/SHA256SUMS" "path=$dir/mnt" "path=$dir/tereditor.app" "path=$dir/host.pid" > "$dir/manifest.txt"
            step="download of $name"
            curl -fsSL -o "$dir/$name" "$base/$name"
            step='download of SHA256SUMS'
            curl -fsSL -o "$dir/SHA256SUMS" "$base/SHA256SUMS"
            step="checksum check of $name"
            (cd "$dir" && grep " $name\$" SHA256SUMS | shasum -a 256 -c -)
            echo "sha256=$(grep " $name\$" "$dir/SHA256SUMS" | cut -d' ' -f1)" >> "$dir/manifest.txt"
            step="copy of the app out of $name"
            hdiutil attach -nobrowse -readonly -quiet -mountpoint "$dir/mnt" "$dir/$name"
            ditto "$dir/mnt/tereditor.app" "$dir/tereditor.app"
            hdiutil detach -quiet "$dir/mnt"
            rm -f -- "$dir/$name"
            trap - EXIT
            code=0
            TEREDITOR_ROOT="$PWD" sh -c 'echo $$ >"$0"; exec "$@"' "$dir/host.pid" "$dir/tereditor.app/Contents/MacOS/tereditor" --host-only || code=$?
            {{UnixHostEnd}}
            """),
        new("linux-script", HostOs.Linux, "Shell script",
            "Run in a terminal as a normal user, in your project folder. It downloads the nightly AppImage, checks it against SHA256SUMS, unpacks it into " + UnixDirectory + " and runs its host without a window. It writes manifest.txt there and changes nothing else.",
            $$"""
            start_tereditor_host() (
            {{UnixGuard}}
            case "$(uname -m)" in x86_64) arch=x64 ;; aarch64 | arm64) arch=arm64 ;; *) echo 'No build for this processor.' >&2; exit 1 ;; esac
            name="tereditor-nightly-linux-$arch.AppImage"
            base=https://github.com/CommanderTvis/tereditor/releases/download/nightly
            {{UnixDirLine}}
            [ ! -e "$dir" ] || { echo "Already installed in $dir. Run the uninstall command first." >&2; exit 1; }
            mkdir -p "$dir"
            step='writing manifest.txt'
            trap '{{UnixFailed}}' EXIT
            printf '%s\n' '{{Marker}}' "source=$base/$name" release=nightly "date=$(date -u +%Y-%m-%dT%H:%M:%SZ)" "state=$HOME/.tereditor/host" "path=$dir/$name" "path=$dir/SHA256SUMS" "path=$dir/squashfs-root" "path=$dir/host.pid" > "$dir/manifest.txt"
            step="download of $name"
            curl -fsSL -o "$dir/$name" "$base/$name"
            step='download of SHA256SUMS'
            curl -fsSL -o "$dir/SHA256SUMS" "$base/SHA256SUMS"
            step="checksum check of $name"
            (cd "$dir" && grep " $name\$" SHA256SUMS | sha256sum -c -)
            echo "sha256=$(grep " $name\$" "$dir/SHA256SUMS" | cut -d' ' -f1)" >> "$dir/manifest.txt"
            step="unpacking of $name"
            chmod +x "$dir/$name"
            (cd "$dir" && "./$name" --appimage-extract > /dev/null)
            rm -f -- "$dir/$name"
            trap - EXIT
            code=0
            TEREDITOR_ROOT="$PWD" sh -c 'echo $$ >"$0"; exec "$@"' "$dir/host.pid" "$dir/squashfs-root/AppRun" --host-only || code=$?
            {{UnixHostEnd}}
            """),
    ];

    private const string UnixUninstallSteps =
        "Run in a terminal. It stops the host if it still runs (only the process recorded in the install folder), removes " + UnixDirectory + " and what its manifest.txt lists, " +
        "and prints what it removed. It refuses a folder without the manifest marker and is safe to run twice. Then it asks whether to delete ~/.tereditor/host too. The answer is No unless you type y. " +
        "Pairing codes and browser grants live only in the host's memory, so they end when it stops.";

    // The same script serves macOS and Linux: it detaches a macOS volume left by an interrupted install when hdiutil exists.
    // It is pasted into an interactive shell. The function is parsed whole before it runs, its subshell body keeps set -e and
    // exit away from that shell, and the answer comes from /dev/tty, never from the pasted text or a piped script.
    // Interactive zsh expands "!" followed by a character as history, so no pattern is written [!...].
    private const string UnixUninstall = $$"""
        uninstall_tereditor_host() (
        set -eu
        [ -n "${HOME:-}" ] && [ "$HOME" != / ] || { echo 'HOME is not set.' >&2; exit 1; }
        {{UnixDirLine}}
        [ -e "$dir" ] || { echo "Nothing to uninstall: $dir does not exist."; exit 0; }
        [ -d "$dir" ] && [ ! -L "$dir" ] && [ "$(head -n 1 "$dir/manifest.txt" 2>/dev/null)" = '{{Marker}}' ] || { echo "Refusing: $dir has no tereditor manifest marker. Nothing was removed." >&2; exit 1; }
        pid=$(head -n 1 "$dir/host.pid" 2>/dev/null || true)
        if printf '%s\n' "$pid" | grep -qx '[0-9][0-9]*'; then
          if ps -p "$pid" -o command= 2>/dev/null | grep -qF -- "$dir/"; then
            pkill -P "$pid" 2>/dev/null || true
            kill "$pid" 2>/dev/null || true
            echo "Stopped the host (process $pid)."
          fi
        fi
        if command -v hdiutil > /dev/null 2>&1 && [ -d "$dir/mnt" ]; then hdiutil detach -quiet "$dir/mnt" 2>/dev/null || true; fi
        state=$(sed -n 's/^state=//p' "$dir/manifest.txt" | head -n 1)
        while IFS= read -r line; do
          case "$line" in path=*)
            p=${line#path=}
            case "$p" in
              *..*) echo "Skipped $p (not a plain path)." ;;
              "$dir"/?*) if [ -e "$p" ] || [ -L "$p" ]; then rm -rf -- "$p" && echo "Removed $p"; fi ;;
              *) echo "Skipped $p (outside the install folder)." ;;
            esac ;;
          esac
        done < "$dir/manifest.txt"
        rm -f -- "$dir/manifest.txt"
        if rmdir "$dir" 2>/dev/null; then echo "Removed $dir"; else echo "Left $dir: it holds files this install did not record."; fi
        case "$state" in
          *..*) echo "Kept '$state' (not a plain path)."; exit 0 ;;
          "$HOME"/.tereditor/?*) [ -e "$state" ] || exit 0 ;;
          *) echo "Kept '$state' (not under ~/.tereditor)."; exit 0 ;;
        esac
        if ! (exec < /dev/tty) 2>/dev/null; then echo "Kept $state: there is no terminal to ask in."; exit 0; fi
        echo "$state holds the host's settings and projects list, and the workspaces it created, with any uncommitted work in them."
        printf 'Delete it too? [y/N] '
        answer=
        IFS= read -r answer < /dev/tty || answer=
        case "$answer" in
          [yY] | [yY][eE][sS]) rm -rf -- "$state" && echo "Deleted $state" ;;
          *) echo "Kept $state" ;;
        esac
        )
        uninstall_tereditor_host
        """;

    private const string WindowsUninstallSteps =
        "Run in PowerShell. It stops the host if it still runs (only the process recorded in the install folder), removes " + WindowsDirectory + " and what its manifest.txt lists, " +
        "and prints what it removed. It refuses a folder without the manifest marker and is safe to run twice. Then it asks whether to delete .tereditor\\host in your user folder too. The answer is No unless you type y. " +
        "Pairing codes and browser grants live only in the host's memory, so they end when it stops.";

    private const string WindowsUninstall = $$"""
        & {
        $ErrorActionPreference = 'Stop'
        $dir = Join-Path $env:LOCALAPPDATA 'tereditor-host'
        $manifest = Join-Path $dir 'manifest.txt'
        if (-not (Test-Path -LiteralPath $dir)) { "Nothing to uninstall: $dir does not exist."; return }
        $first = if (Test-Path -LiteralPath $manifest) { Get-Content -LiteralPath $manifest -TotalCount 1 }
        if ((Get-Item -LiteralPath $dir -Force).LinkType -or $first -ne '{{Marker}}') { throw "Refusing: $dir has no tereditor manifest marker. Nothing was removed." }
        $lines = Get-Content -LiteralPath $manifest
        $pidFile = Join-Path $dir 'host.pid'
        $id = if (Test-Path -LiteralPath $pidFile) { (Get-Content -LiteralPath $pidFile -TotalCount 1) }
        if ("$id" -match '^\d+$') {
            $proc = Get-Process -Id ([int]$id) -ErrorAction SilentlyContinue
            if ($proc -and $proc.Path -and $proc.Path.StartsWith("$dir\", [StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $proc.Id -Force; $proc.WaitForExit(5000) | Out-Null; "Stopped the host (process $id)."
            }
        }
        $root = [IO.Path]::GetFullPath($dir).TrimEnd('\') + '\'
        foreach ($line in $lines) {
            if (-not $line.StartsWith('path=')) { continue }
            $p = [IO.Path]::GetFullPath($line.Substring(5))
            if ($p.Length -le $root.Length -or -not $p.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { "Skipped $p (outside the install folder)."; continue }
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force; "Removed $p" }
        }
        $state = ($lines | Where-Object { $_.StartsWith('state=') } | Select-Object -First 1)
        $state = if ($state) { $state.Substring(6) }
        Remove-Item -LiteralPath $manifest -Force
        if (@(Get-ChildItem -LiteralPath $dir -Force).Count -eq 0) { Remove-Item -LiteralPath $dir; "Removed $dir" } else { "Left ${dir}: it holds files this install did not record." }
        $home2 = Join-Path $env:USERPROFILE '.tereditor\'
        if (-not $state -or -not [IO.Path]::GetFullPath($state).StartsWith($home2, [StringComparison]::OrdinalIgnoreCase)) { "Kept '$state' (not under .tereditor)." }
        elseif (Test-Path -LiteralPath $state) {
            $answer = $null
            if ([Environment]::UserInteractive -and -not [Console]::IsInputRedirected) {
                Write-Host "$state holds the host's settings and projects list, and the workspaces it created, with any uncommitted work in them."
                try { $answer = Read-Host 'Delete it too? [y/N]' } catch { $answer = $null }
            }
            if ($null -eq $answer) { "Kept $state (no terminal to ask in)." }
            elseif ($answer -match '^(y|yes)$') { Remove-Item -LiteralPath $state -Recurse -Force; "Deleted $state" }
            else { "Kept $state" }
        }
        }
        """;

    /// <summary>The commands that remove what the start commands installed, each for one system.</summary>
    public static IReadOnlyList<LaunchOption> Uninstall { get; } =
    [
        new("windows-uninstall", HostOs.Windows, "Uninstall the host started from this page", WindowsUninstallSteps, WindowsUninstall),
        new("macos-uninstall", HostOs.MacOs, "Uninstall the host started from this page", UnixUninstallSteps, UnixUninstall),
        new("linux-uninstall", HostOs.Linux, "Uninstall the host started from this page", UnixUninstallSteps, UnixUninstall),
    ];

    /// <summary>What the visitor must allow, and what to do after a refusal, in plain words.</summary>
    public const string LocalNetworkNotice =
        "This page must be allowed to reach your own computer. Chrome, Edge and Brave ask first: \"Local network access\" or \"Access other apps and services on this device\". Click Allow. " +
        "If you blocked it, click the icon at the left of the address bar, open Site settings, set that permission to Allow, and reload this page. " +
        "Safari and Firefox may not ask. If the connection fails there, turn off content blockers or extensions for this site, and check that the host is running.";

    /// <summary>Why the code is safe to type, and what it does.</summary>
    public const string PairingNotice =
        "The host prints its address and a pairing code. Enter both in the connect form and leave the token blank. The code works once, for five minutes. No long-lived secret is copied.";
}