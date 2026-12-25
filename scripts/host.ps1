# Starts a tereditor host from the nightly build on Windows, or uninstalls it:
#   irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1 | iex
#   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1))) uninstall
# Everything goes into %LOCALAPPDATA%\tereditor-host. manifest.txt there lists each path, and the uninstall removes only those.
# It runs in the visitor's own session, in Windows PowerShell 5.1 or PowerShell 7: one block keeps its variables and functions
# out of that session, an error throws and never closes the window, and the file is ASCII because 5.1 guesses the encoding.
& {
    param([string]$Action)
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'
    $marker = 'tereditor-host-install v1'
    $base = 'https://github.com/CommanderTvis/tereditor/releases/download/nightly'
    $dir = Join-Path $env:LOCALAPPDATA 'tereditor-host'
    $manifest = Join-Path $dir 'manifest.txt'
    $pidFile = Join-Path $dir 'host.pid'

    # The folder is ours when it is a real folder whose manifest starts with the marker.
    function Test-Ours {
        if ((Get-Item -LiteralPath $dir -Force).LinkType -or -not (Test-Path -LiteralPath $manifest)) { return $false }
        (Get-Content -LiteralPath $manifest -TotalCount 1 -Encoding utf8) -eq $marker
    }

    # The recorded host, if it still runs from the install folder. Another process may have taken the number since.
    function Find-RunningHost {
        $id = if (Test-Path -LiteralPath $pidFile) { Get-Content -LiteralPath $pidFile -TotalCount 1 }
        if ("$id" -notmatch '^\d+$') { return }
        $process = Get-Process -Id ([int]$id) -ErrorAction SilentlyContinue
        if ($process -and $process.Path -and $process.Path.StartsWith("$dir\", [StringComparison]::OrdinalIgnoreCase)) { $process }
    }

    function Install-TereditorHost {
        Write-Host "Downloading $name to $dir"
        New-Item -ItemType Directory $dir | Out-Null
        $step = 'writing manifest.txt'
        try {
            $state = Join-Path $env:USERPROFILE '.tereditor\host'
            Set-Content -LiteralPath $manifest -Encoding utf8 -Value @($marker, "source=$base/$name", 'release=nightly', "date=$((Get-Date).ToUniversalTime().ToString('o'))", "state=$state", "path=$dir\$name", "path=$dir\SHA256SUMS", "path=$dir\files", "path=$dir\host.pid")
            $step = "download of $name"
            Invoke-WebRequest "$base/$name" -OutFile "$dir\$name" -UseBasicParsing
            $step = 'download of SHA256SUMS'
            Invoke-WebRequest "$base/SHA256SUMS" -OutFile "$dir\SHA256SUMS" -UseBasicParsing
            $step = "checksum check of $name"
            $want = (Get-Content -LiteralPath "$dir\SHA256SUMS" | Where-Object { $_ -match ('  ' + [regex]::Escape($name) + '$') }) -replace '\s.*$', ''
            if (-not $want -or (Get-FileHash -LiteralPath "$dir\$name" -Algorithm SHA256).Hash -ne $want) { throw 'The download does not match SHA256SUMS.' }
            Add-Content -LiteralPath $manifest -Encoding utf8 -Value "sha256=$want"
            $step = "unpacking of $name"
            Expand-Archive -LiteralPath "$dir\$name" -DestinationPath "$dir\files"
            # The last step: a folder that still holds the download is an unfinished install.
            Remove-Item -LiteralPath "$dir\$name"
        }
        catch { throw "The host did not start. This step failed: $step. Run the uninstall command before you try again. $($_.Exception.Message)" }
    }

    function Start-TereditorHost {
        $me = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        if ($me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this as a normal user, not as administrator.' }
        if (-not [Environment]::Is64BitOperatingSystem) { throw 'There is no build for 32-bit Windows. Builds exist for x64 and arm64.' }
        $arch = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
        $name = "tereditor-nightly-win-$arch.zip"
        $exe = "$dir\files\host\tereditor-host.exe"
        if (Test-Path -LiteralPath $dir) {
            if (-not (Test-Ours)) { throw "$dir exists, but this script did not make it. Move it away and try again." }
            $verified = Get-Content -LiteralPath $manifest -Encoding utf8 | Where-Object { $_.StartsWith('sha256=') }
            if (-not $verified -or (Test-Path -LiteralPath "$dir\$name") -or -not (Test-Path -LiteralPath $exe)) { throw "The install in $dir is not complete. Run the uninstall command, then try again." }
            $running = Find-RunningHost
            if ($running) { throw "The host already runs (process $($running.Id)). Press Enter in its window for a new pairing code." }
            Write-Host 'Starting the installed host. To get a newer nightly, uninstall it and run this again.'
        }
        else { Install-TereditorHost }
        $before = $env:TEREDITOR_ROOT
        $env:TEREDITOR_ROOT = (Get-Location).ProviderPath
        try { $run = Start-Process $exe -WorkingDirectory $env:TEREDITOR_ROOT -NoNewWindow -PassThru }
        finally { $env:TEREDITOR_ROOT = $before }
        # Windows PowerShell gives no exit code unless the handle was read while the process ran.
        $null = $run.Handle
        Set-Content -LiteralPath $pidFile -Value $run.Id
        $run.WaitForExit()
        # Ctrl+C ends a program with 130 or with STATUS_CONTROL_C_EXIT.
        if ($run.ExitCode -notin 0, 130, -1073741510) { throw "The host stopped with exit code $($run.ExitCode)." }
    }

    function Uninstall-TereditorHost {
        if (-not (Test-Path -LiteralPath $dir)) { "Nothing to uninstall: $dir does not exist."; return }
        if (-not (Test-Ours)) { throw "Refusing: $dir has no tereditor manifest marker. Nothing was removed." }
        $lines = Get-Content -LiteralPath $manifest -Encoding utf8
        $running = Find-RunningHost
        if ($running) { Stop-Process -Id $running.Id -Force; $running.WaitForExit(5000) | Out-Null; "Stopped the host (process $($running.Id))." }
        $root = [IO.Path]::GetFullPath($dir).TrimEnd('\') + '\'
        foreach ($line in $lines) {
            if (-not $line.StartsWith('path=')) { continue }
            $path = [IO.Path]::GetFullPath($line.Substring(5))
            if ($path.Length -le $root.Length -or -not $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { "Skipped $path (outside the install folder)."; continue }
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force; "Removed $path" }
        }
        Remove-Item -LiteralPath $manifest -Force
        if (@(Get-ChildItem -LiteralPath $dir -Force).Count -eq 0) { Remove-Item -LiteralPath $dir; "Removed $dir" } else { "Left ${dir}: it holds files this install did not record." }
        $state = $lines | Where-Object { $_.StartsWith('state=') } | Select-Object -First 1
        $state = if ($state) { $state.Substring(6) }
        $parent = Join-Path $env:USERPROFILE '.tereditor\'
        if (-not $state -or -not [IO.Path]::GetFullPath($state).StartsWith($parent, [StringComparison]::OrdinalIgnoreCase)) { "Kept '$state' (not under .tereditor)."; return }
        if (-not (Test-Path -LiteralPath $state)) { return }
        $answer = $null
        if ([Environment]::UserInteractive -and -not [Console]::IsInputRedirected) {
            Write-Host "$state holds the host's settings, projects list and workspaces, with any uncommitted work in them."
            try { $answer = Read-Host 'Delete it too? [y/N]' } catch { $answer = $null }
        }
        if ($null -eq $answer) { "Kept ${state}: there is no terminal to ask in." }
        elseif ($answer -match '^(y|yes)$') { Remove-Item -LiteralPath $state -Recurse -Force; "Deleted $state" }
        else { "Kept $state" }
    }

    switch ($Action) {
        '' { Start-TereditorHost }
        'start' { Start-TereditorHost }
        'uninstall' { Uninstall-TereditorHost }
        default { throw "Unknown command: $Action. Use no argument to start the host, or uninstall." }
    }
} "$args"
