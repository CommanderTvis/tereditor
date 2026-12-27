using System.Diagnostics;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;

using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>The browser's host commands and the scripts they download: detection, order, Copy buttons, notices, and real runs of the scripts.</summary>
internal static partial class HostLaunchChecks
{
    internal static void RunUi()
    {
        Require(HostLaunch.Detect("Windows", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)") == HostOs.Windows, "Windows is detected from userAgentData.");
        Require(HostLaunch.Detect("Win32", "") == HostOs.Windows, "Windows is detected from navigator.platform.");
        Require(HostLaunch.Detect("macOS", "") == HostOs.MacOs && HostLaunch.Detect("MacIntel", "") == HostOs.MacOs, "macOS is detected.");
        Require(HostLaunch.Detect("Linux x86_64", "Mozilla/5.0 (X11; Linux x86_64)") == HostOs.Linux, "Linux is detected.");
        Require(HostLaunch.Detect("", "Mozilla/5.0 (X11; Ubuntu; Linux aarch64)") == HostOs.Linux, "Linux is detected from the user agent alone.");
        Require(HostLaunch.Detect("Linux armv8l", "Mozilla/5.0 (Linux; Android 15; Pixel 8)") == HostOs.Other, "Android is not Linux.");
        Require(HostLaunch.Detect("iPhone", "") == HostOs.Other && HostLaunch.Detect(null, null) == HostOs.Other, "Phones and the unknown get no system of their own.");

        foreach (var os in new[] { HostOs.Windows, HostOs.MacOs, HostOs.Linux, HostOs.Other })
        {
            string[] order = os == HostOs.Windows ? ["windows", "unix"] : ["unix", "windows"];
            Require(HostLaunch.Start(os).Select(option => option.Id).SequenceEqual(order) && HostLaunch.Uninstall(os).Select(option => option.Id).SequenceEqual(order.Select(id => id + "-uninstall")), $"{os}: its own commands come first, and the others follow.");
        }
        CheckLinks();
        CheckScriptTexts();
        CheckPowerShell();
        CheckShellRuns();
        var workflow = File.ReadAllText(Path.Combine(FindRepo(), ".github", "workflows", "nightly.yml"));
        foreach (var asset in new[] { "tereditor-nightly-linux-x64.AppImage", "tereditor-nightly-linux-arm64.AppImage", "tereditor-nightly-win-x64.zip", "tereditor-nightly-win-arm64.zip", "SHA256SUMS", "tereditor-nightly.dmg" })
            Require(workflow.Contains(asset), "The nightly workflow must publish " + asset);
        Require(HostLaunch.LocalNetworkNotice.Contains("Local network access") && HostLaunch.LocalNetworkNotice.Contains("Access other apps and services on this device") && HostLaunch.LocalNetworkNotice.Contains("Safari") && HostLaunch.LocalNetworkNotice.Contains("Firefox"), "The notice must name the browser prompts.");

        // The view: both systems on screen, the visitor's own first, and a Copy button in each box.
        var copied = new List<string>();
        var view = new HostLaunchView(HostOs.MacOs, text => { copied.Add(text); return Task.FromResult(true); });
        var window = new Window { Width = 400, Height = 900, Content = view };
        window.Show();
        try
        {
            static Control Named(Control view, string name) => view.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name) ?? throw new InvalidOperationException("The view lacks " + name);
            static string Text(Control view, string name) => ((TextBlock)Named(view, name)).Text!;
            static string?[] Cards(Control view, string name) => [.. ((Panel)Named(view, name)).Children.Select(card => card.Name)];
            static Button Copy(Control view, string id) => (Button)((TextBox)Named(view, "LaunchCommand_" + id)).InnerRightContent!;
            Require(Cards(view, "LaunchStart").SequenceEqual(["Launch_unix", "Launch_windows"]) && Cards(view, "LaunchUninstall").SequenceEqual(["Launch_unix-uninstall", "Launch_windows-uninstall"]), "macOS: its commands come first.");
            Require(view.GetLogicalDescendants().OfType<Expander>().Select(expander => (expander.Name, expander.IsExpanded)).SequenceEqual([("LaunchUninstallExpander", false), ("LaunchHelpExpander", false)]), "Only uninstall and troubleshooting are folded.");
            Require(Text(view, "LaunchNotice") == HostLaunch.LocalNetworkNotice && Text(view, "LaunchPairing") == HostLaunch.PairingNotice && Text(view, "LaunchUninstallNotice") == HostLaunch.UninstallNotice, "The notices are on screen.");
            foreach (var option in HostLaunch.Start(HostOs.MacOs).Concat(HostLaunch.Uninstall(HostOs.MacOs)))
            {
                copied.Clear();
                var copy = Copy(view, option.Id);
                Require((string?)ToolTip.GetTip(copy) == "Copy", option.Id + ": the button says what it does.");
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(copied.SequenceEqual([option.Command]) && (string?)ToolTip.GetTip(copy) == "Copied" && !Named(view, "LaunchCopyFailed_" + option.Id).IsVisible, option.Id + ": Copy puts the exact command on the clipboard and says so.");
            }
            var failing = new HostLaunchView(HostOs.Windows, _ => Task.FromResult(false));
            window.Content = failing;
            Copy(failing, "windows").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(Named(failing, "LaunchCopyFailed_windows").IsVisible && (string?)ToolTip.GetTip(Copy(failing, "windows")) == "Copy", "A refused clipboard is reported, not hidden.");
            Require(Cards(failing, "LaunchStart").SequenceEqual(["Launch_windows", "Launch_unix"]) && Cards(failing, "LaunchUninstall").SequenceEqual(["Launch_windows-uninstall", "Launch_unix-uninstall"]), "Windows: its commands come first.");
            var phone = new HostLaunchView(HostOs.Other, _ => Task.FromResult(true));
            window.Content = phone;
            Require(Cards(phone, "LaunchStart").SequenceEqual(["Launch_unix", "Launch_windows"]), "A visitor with no known system sees both start commands.");
        }
        finally { window.Close(); }
        CheckLayout();
        Console.WriteLine("PASS host launch: system detection, order, links, scripts, release asset names, Copy buttons, notices and layout");
    }

    // The connect page at a phone's, a laptop's and a wide monitor's width, everything open.
    private static void CheckLayout()
    {
        foreach (var width in new[] { 390, 1000, 1800 })
        {
            var view = new HostLaunchView(HostOs.MacOs, _ => Task.FromResult(true));
            var instructions = new ContentControl { Content = view };
            var form = new Border { Height = 300 };
            var columns = new ConnectColumns { Margin = new Thickness(24), Children = { instructions, form } };
            var window = new Window
            {
                Width = width,
                Height = 3200,
                Content = new ScrollViewer { Content = columns, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
                RequestedThemeVariant = Ui.Theme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark,
                Background = Ui.Workspace,
                Foreground = Ui.TextBrush,
                FontFamily = Ui.InterfaceFont,
                FontSize = 14
            };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                foreach (var expander in view.GetLogicalDescendants().OfType<Expander>()) expander.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Rect In(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
                var (left, right) = (In(instructions), In(form));
                var what = $"At {width} px";
                Require(left.X >= 24 && left.Right <= width - 24 && right.X >= 24 && right.Right <= width - 24, $"{what}: both parts stay inside the margins: {left} {right}");
                if (width == 390) Require(left.Width == 342 && right.Width == 342 && right.Y >= left.Bottom, $"{what}: one column, instructions first: {left} {right}");
                else if (width == 1000) Require(left.Width == ConnectColumns.InstructionsWidth && right.Width == ConnectColumns.FormWidth && right.Y >= left.Bottom && Math.Abs(left.Center.X - right.Center.X) <= 1, $"{what}: one centered column, instructions first: {left} {right}");
                else Require(left.Width == ConnectColumns.InstructionsWidth && right.Width == ConnectColumns.FormWidth && right.X == left.Right + ConnectColumns.ColumnGap && right.Y == left.Y, $"{what}: side by side: {left} {right}");

                var boxes = view.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible).ToArray();
                Require(boxes.Length == 4, what + ": the start and uninstall commands are on screen.");
                foreach (var box in boxes)
                {
                    var copy = box.GetVisualDescendants().OfType<Button>().Single(button => button.Name?.StartsWith("LaunchCopy_", StringComparison.Ordinal) == true);
                    var presenter = box.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().Single();
                    var (code, button, text) = (In(box), In(copy), In(presenter));
                    var lines = presenter.TextLayout.TextLines;
                    Require(button.X >= text.X + lines.Max(line => line.Width) && button.Right <= code.Right && code.Right - button.Right <= 4 && button.Y >= code.Y && button.Bottom <= code.Bottom, $"{what}: Copy sits inside the box at its right end, beside the text: {button} {text} {code}");
                    Require(Math.Abs(button.Center.Y - (text.Y + lines[0].Height / 2)) <= 1, $"{what}: Copy is level with the first line: {button} {text} {lines[0].Height}");
                    var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().Single();
                    Require(scroll.Extent.Width <= scroll.Viewport.Width + 1 && scroll.Extent.Height <= scroll.Viewport.Height + 1 && Math.Abs(code.X - left.X) <= 1 && Math.Abs(code.Right - left.Right) <= 1, $"{what}: the whole command is on screen: {scroll.Extent} {scroll.Viewport} {code}");
                    if (width > 390 && !box.Name!.EndsWith("-uninstall", StringComparison.Ordinal)) Require(lines.Count == 1, $"{what}: {box.Name} takes one line.");
                }
                foreach (var prose in view.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("prose") && text.IsEffectivelyVisible))
                    Require(prose.Bounds.Width <= 540 && In(prose).Right <= left.Right + 1, $"{what}: prose keeps a readable measure: {prose.Bounds}");
            }
            finally { window.Close(); }
        }
    }

    private const string Marker = "tereditor-host-install v1";
    private const string Raw = "https://raw.githubusercontent.com/CommanderTvis/tereditor/main/";
    private static readonly string ShellStart = HostLaunch.Start(HostOs.Linux)[0].Command;
    private static readonly string ShellUninstall = HostLaunch.Uninstall(HostOs.Linux)[0].Command;
    private static readonly string PowerShellStart = HostLaunch.Start(HostOs.Windows)[0].Command;
    private static readonly string PowerShellUninstall = HostLaunch.Uninstall(HostOs.Windows)[0].Command;

    private static string Script(string name) => File.ReadAllText(Path.Combine(FindRepo(), "scripts", name)).ReplaceLineEndings("\n");

    // The page runs what these addresses serve, so each must name a file of this repository.
    private static void CheckLinks()
    {
        foreach (var (command, file) in new[] { (ShellStart, "host.sh"), (ShellUninstall, "host.sh"), (PowerShellStart, "host.ps1"), (PowerShellUninstall, "host.ps1") })
        {
            var link = System.Text.RegularExpressions.Regex.Matches(command, @"https://[^\s)]+").Single().Value;
            Require(link == Raw + "scripts/" + file && File.Exists(Path.Combine(FindRepo(), link[Raw.Length..])), "The command must download a script of this repository: " + command);
            Require(!command.Contains('\n') && Script(file).Contains("#   " + command + "\n"), file + " names the page's command: " + command);
            Require(System.Net.WebUtility.HtmlDecode(File.ReadAllText(Path.Combine(FindRepo(), "website", "docs", "content", "use", "remote.xml"))).Contains(command), "The documentation names the page's command: " + command);
        }
    }

    private static void CheckScriptTexts()
    {
        var (unix, windows) = (Script("host.sh"), Script("host.ps1"));
        Require(unix.Contains("marker='" + Marker + "'") && windows.Contains("$marker = '" + Marker + "'"), "Both scripts write and check the marker of earlier installs.");
        Require(unix.Contains("dir=\"$HOME/.tereditor/host-install\"") && windows.Contains("Join-Path $env:LOCALAPPDATA 'tereditor-host'"), "The install folders are those of earlier installs.");
        Require(unix.Contains("--host-only") && !unix.Contains("sudo") && !unix.Contains("mktemp") && !unix.Contains("--appimage-extract-and-run") && !unix.Contains("TEREDITOR_TOKEN"), "The shell script installs only into its folder, asks for no root rights and handles no token.");
        Require(!unix.Contains("pkill -f") && !unix.Contains("killall") && !unix.Contains("kill -9"), "The uninstall kills no process it did not record.");
        foreach (var line in unix.Split('\n').Select(line => line.Trim()).Where(line => !line.StartsWith('#') && (line.Contains("rm -") || line.Contains("rmdir"))))
        {
            // Outside double and single quotes no dollar sign may remain, and an empty value must stop an rm.
            var bare = System.Text.RegularExpressions.Regex.Replace(line, "\"[^\"]*\"|'[^']*'", "");
            Require(!bare.Contains('$') && (!line.Contains("rm -") || System.Text.RegularExpressions.Regex.IsMatch(line, @"rm -r?f -- ""\$\{\w+:\?\}")), "An rm command must quote its variable and refuse an empty one: " + line);
        }
        Require(unix.EndsWith("\n{ main \"$@\" </dev/null; }\n", StringComparison.Ordinal), "The shell script calls one function on its last line.");

        var code = string.Join('\n', windows.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        Require(windows.All(char.IsAscii), "Windows PowerShell reads a file without a byte order mark in the system's code page, so the script stays ASCII.");
        Require(code.StartsWith("& {\n", StringComparison.Ordinal) && code.EndsWith("\n} \"$args\"\n", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(code, @"(^|[;{])\s*exit\b", System.Text.RegularExpressions.RegexOptions.Multiline), "The PowerShell script is one block and never exits the visitor's window.");
        Require(windows.Contains("tereditor-nightly-win-$arch.zip") && windows.Contains("SHA256SUMS") && windows.Contains("Get-FileHash") && windows.Contains("IsInRole") && windows.Contains("host\\tereditor-host.exe"), "The PowerShell script must verify the checksum, refuse administrators and run the packaged host.");
        Require(!windows.Contains("TEREDITOR_TOKEN") && !code.Contains("Invoke-Expression") && !code.Contains("New-Service") && !code.Contains("HKCU") && !code.Contains("SetEnvironmentVariable"), "The PowerShell script handles no token and makes no system-wide change.");
        Require(code.Contains("StartsWith($root") && code.Contains("$process.Path.StartsWith(\"$dir\\\"") && !code.Contains("Stop-Process -Name") && !code.Contains("Get-Process -Name"), "The Windows uninstall stays inside the folder and stops only the recorded process.");
        foreach (var line in code.Split('\n'))
        {
            Require(!line.Contains("Remove-Item") || line.Contains("-LiteralPath"), "Remove-Item must use -LiteralPath: " + line.Trim());
            Require(!line.Contains("Invoke-WebRequest") || line.Contains("-UseBasicParsing"), "Windows PowerShell asks a question without -UseBasicParsing: " + line.Trim());
        }
        Require(code.Contains("Read-Host") && code.Contains("IsInputRedirected") && code.Contains("$answer -match '^(y|yes)$'"), "The Windows uninstall asks on a console and deletes only on yes.");
        Require(!System.Text.RegularExpressions.Regex.IsMatch(code, @"\$(?!env:|script:|global:)\w+:(?!:)"), "PowerShell reads $name: as a scope or drive, so such a script does not parse.");
        // Interactive bash and zsh expand "!" followed by a character as history.
        Require(!ShellStart.Contains('!') && !ShellUninstall.Contains('!'), "A pasted command must not set off history expansion.");
    }

    // Each PowerShell here parses the script and runs the page's commands, with a stand-in for the network. The install itself needs Windows.
    private static void CheckPowerShell()
    {
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(folder => OperatingSystem.IsWindows() ? new[] { Path.Combine(folder, "pwsh.exe"), Path.Combine(folder, "powershell.exe") } : [Path.Combine(folder, "pwsh")])
            .Where(File.Exists).DistinctBy(Path.GetFileName).ToArray();
        if (found.Length == 0) { Console.WriteLine("SKIP host.ps1 runs: no PowerShell here"); return; }
        foreach (var shell in found)
        {
            var scratch = Directory.CreateDirectory(Path.Combine(CheckRoot.Root, "host-ps1-" + Guid.NewGuid().ToString("N"))).FullName;
            var local = Directory.CreateDirectory(Path.Combine(scratch, "local")).FullName;
            var folder = Path.Combine(local, "tereditor-host");
            var probe = Path.Combine(scratch, "probe.ps1");
            File.WriteAllText(probe, $$"""
                $errors = $null
                [void][Management.Automation.Language.Parser]::ParseFile($env:HOST_PS1, [ref]$null, [ref]$errors)
                "parse errors: $($errors.Count) $errors"
                function Get-Page($link) { if ($link -ne '{{Raw}}scripts/host.ps1') { throw "Unexpected address $link" }; [IO.File]::ReadAllText($env:HOST_PS1) }
                function Invoke-WebRequest { throw 'no network here' }
                Set-Alias irm Get-Page -Scope Global -Force
                {{PowerShellUninstall}}
                try { {{PowerShellStart}} } catch { "start threw: $_" }
                if (Test-Path -LiteralPath '{{folder}}') { {{PowerShellUninstall}} }
                New-Item -ItemType Directory '{{folder}}' | Out-Null
                Set-Content -LiteralPath '{{Path.Combine(folder, "mine.txt")}}' -Value x
                try { {{PowerShellUninstall}} } catch { "uninstall threw: $_" }
                "leaked: $(@(Get-Variable marker, manifest, pidFile -ErrorAction SilentlyContinue).Count) $ErrorActionPreference"
                """);
            var info = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = scratch };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", probe }) info.ArgumentList.Add(argument);
            info.Environment["HOST_PS1"] = Path.Combine(FindRepo(), "scripts", "host.ps1");
            info.Environment["LOCALAPPDATA"] = local;
            info.Environment["USERPROFILE"] = scratch;
            using var process = Process.Start(info)!;
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            output += error.GetAwaiter().GetResult();
            Require(output.Contains("parse errors: 0 ") && output.Contains("Nothing to uninstall: "), shell + ": host.ps1 parses, and the page's uninstall command runs it: " + output);
            Require(output.Contains("start threw: ") && output.Contains("uninstall threw: Refusing: ") && File.Exists(Path.Combine(folder, "mine.txt")), shell + ": a failure throws, and a folder without the marker is left alone: " + output);
            Require(output.Contains("leaked: 0 Continue"), shell + ": the session keeps running with its own settings: " + output);
            Console.WriteLine("host.ps1 parsed and ran in " + shell);
        }
    }

    // The shell script runs as the page runs it, with a fake download, in homes under a temp folder.
    private static void CheckShellRuns()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "tereditor-uninstall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            if (!File.Exists("/bin/bash") || OperatingSystem.IsWindows()) { Console.WriteLine("SKIP host launch shell checks: no /bin/bash here"); return; }
            var parsed = Sh(scratch, "bash -n \"$REPO/scripts/host.sh\"");
            Require(parsed.Code == 0, "host.sh does not parse with bash -n: " + parsed.Output);
            WriteFakes(scratch);
            CheckCutScript(scratch);

            var home = Path.Combine(scratch, "home");
            var install = Path.Combine(home, ".tereditor", "host-install");
            var state = Path.Combine(home, ".tereditor", "host");
            var outside = Path.Combine(scratch, "outside.txt");
            Directory.CreateDirectory(Path.Combine(install, "squashfs-root"));
            Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(state, "settings.toml"), "x");
            File.WriteAllText(outside, "x");
            File.WriteAllText(Path.Combine(install, "squashfs-root", "AppRun"), "#!/bin/sh\nsleep 60\n");
            File.WriteAllText(Path.Combine(install, "SHA256SUMS"), "x");
            void WriteManifest(string pidLine) => File.WriteAllText(Path.Combine(install, "manifest.txt"), string.Join('\n', Marker, "state=" + state, "path=" + Path.Combine(install, "SHA256SUMS"), "path=" + Path.Combine(install, "squashfs-root"), "path=" + Path.Combine(install, "gone"), "path=" + outside, "path=" + install + "/../outside.txt", "path=" + Path.Combine(install, "host.pid")) + "\n");
            WriteManifest("");
            // A running fake host inside the folder is stopped; an unrelated process whose pid is also on file would be left alone (checked first).
            using var stranger = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
            File.WriteAllText(Path.Combine(install, "host.pid"), stranger.Id.ToString());
            using var host = Process.Start(new ProcessStartInfo("/bin/sh", $"\"{Path.Combine(install, "squashfs-root", "AppRun")}\"") { UseShellExecute = false })!;
            try
            {
                var first = Sh(scratch, ShellUninstall, home);
                Require(first.Code == 0 && !stranger.HasExited, "The uninstall must not stop a process that is not from the install folder: " + first.Output);
                Require(!Directory.Exists(install), "The uninstall must remove the install folder: " + first.Output);
                Require(File.Exists(outside) && File.Exists(Path.Combine(state, "settings.toml")), "The uninstall must keep files outside the folder and the host state by default.");
                Require(first.Output.Contains("Skipped") && first.Output.Contains("Kept " + state), "The uninstall must say what it skipped and kept: " + first.Output);
                Directory.CreateDirectory(Path.Combine(install, "squashfs-root"));
                File.WriteAllText(Path.Combine(install, "squashfs-root", "AppRun"), "#!/bin/sh\nsleep 60\n");
                File.WriteAllText(Path.Combine(install, "SHA256SUMS"), "x");
                WriteManifest("");
                File.WriteAllText(Path.Combine(install, "host.pid"), host.Id.ToString());
                var second = Sh(scratch, ShellUninstall, home);
                Require(second.Code == 0 && host.WaitForExit(5000) && second.Output.Contains("Stopped the host"), "The uninstall must stop the host recorded in the install folder: " + second.Output);
                Require(Sh(scratch, ShellUninstall, home).Output.Contains("Nothing to uninstall"), "A second uninstall is a no-op.");

                Directory.CreateDirectory(install);
                File.WriteAllText(Path.Combine(install, "mine.txt"), "x");
                var refused = Sh(scratch, ShellUninstall, home);
                Require(refused.Code != 0 && File.Exists(Path.Combine(install, "mine.txt")), "A folder without the marker must be refused and left alone: " + refused.Output);
                File.Delete(Path.Combine(install, "mine.txt"));
                Require(Sh(scratch, ShellUninstall, "").Code != 0, "An empty HOME must stop the uninstall.");
            }
            finally
            {
                if (!stranger.HasExited) stranger.Kill();
                if (!host.HasExited) host.Kill();
            }
            // Off the UI thread: the checks' dispatcher is not pumped while this waits.
            Task.Run(() => CheckUninstallQuestion(scratch)).GetAwaiter().GetResult();
            Task.Run(() => CheckStartCommands(scratch)).GetAwaiter().GetResult();
        }
        finally { Directory.Delete(scratch, true); }
    }

    // Runs a line without a terminal. The fakes stand before the system's programs once WriteFakes has made them.
    private static (int Code, string Output) Sh(string work, string script, string? home = null, params (string Name, string Value)[] settings)
    {
        var info = new ProcessStartInfo("/usr/bin/perl") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
        info.Environment.Clear();
        info.Environment["PATH"] = Path.Combine(work, "fakes") + ":/usr/bin:/bin:/usr/sbin:/sbin";
        info.Environment["FAKES"] = Path.Combine(work, "fakes");
        info.Environment["REPO"] = FindRepo();
        if (home is not null) info.Environment["HOME"] = home;
        foreach (var (name, value) in settings) info.Environment[name] = value;
        foreach (var argument in new[] { "-MPOSIX", "-e", "setsid; exec @ARGV", "/bin/sh", "-c", script }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }

    private static string FindRepo()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tereditor.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The repository root was not found.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}