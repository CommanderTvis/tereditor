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

/// <summary>The browser's host commands: system detection, the order of the options, the Copy buttons and the local-access notice.</summary>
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
            var (first, other) = HostLaunch.Order(os);
            Require(first.All(option => option.Os == os) && other.All(option => option.Os != os) && first.Count + other.Count == HostLaunch.All.Count, $"{os}: its own options come first, the rest follow, none is lost.");
        }
        Require(HostLaunch.Order(HostOs.Windows).First.Single().Id == "windows-script" && HostLaunch.Order(HostOs.MacOs).Other.Any(option => option.Id == "windows-script"), "Windows gets the script first; macOS finds it under the others.");

        // The script names only files the nightly workflow uploads, checks the sum, and refuses administrators.
        var script = HostLaunch.All.Single(option => option.Id == "windows-script").Command;
        Require(script.Contains("tereditor-nightly-win-$arch.zip") && script.Contains("SHA256SUMS") && script.Contains("Get-FileHash") && script.Contains("IsInRole") && script.Contains("host\\tereditor-host.exe"), "The script must verify the checksum, refuse administrators and run the packaged host.");
        Require(!script.Contains("TEREDITOR_TOKEN") && !script.Contains("Invoke-Expression") && !script.Contains("iex"), "The script must neither handle a token nor run downloaded text.");
        foreach (var id in new[] { "macos-script", "linux-script" })
        {
            var unix = HostLaunch.All.Single(option => option.Id == id).Command;
            Require(unix.Contains("--host-only") && unix.Contains("SHA256SUMS") && unix.Contains("id -u") && !unix.Contains("sudo") && !unix.Contains("| sh ") && !unix.Contains("| sh\n") && !unix.Contains("| bash") && !unix.Contains("TEREDITOR_TOKEN"), id + " must check the sum, refuse root and start the host without a window.");
        }
        CheckUninstall(script);
        var workflow = File.ReadAllText(Path.Combine(FindRepo(), ".github", "workflows", "nightly.yml"));
        foreach (var asset in new[] { "tereditor-nightly-linux-x64.AppImage", "tereditor-nightly-linux-arm64.AppImage", "tereditor-nightly-win-x64.zip", "tereditor-nightly-win-arm64.zip", "SHA256SUMS", "tereditor-nightly.dmg", "tereditor-nightly-linux-x64.AppImage" })
            Require(workflow.Contains(asset), "The nightly workflow must publish " + asset);
        Require(HostLaunch.LocalNetworkNotice.Contains("Local network access") && HostLaunch.LocalNetworkNotice.Contains("Access other apps and services on this device") && HostLaunch.LocalNetworkNotice.Contains("Safari") && HostLaunch.LocalNetworkNotice.Contains("Firefox"), "The notice must name the browser prompts.");

        // The view: the visitor's system first, the rest under Other options, a Copy button per command.
        var copied = new List<string>();
        var view = new HostLaunchView(HostOs.MacOs, text => { copied.Add(text); return Task.FromResult(true); });
        var window = new Window { Width = 400, Height = 900, Content = view };
        window.Show();
        try
        {
            var all = view.GetLogicalDescendants().OfType<Control>().ToArray();
            Control Named(string name) => all.FirstOrDefault(control => control.Name == name) ?? throw new InvalidOperationException("The view lacks " + name);
            var firstPanel = (Panel)Named("LaunchFirst");
            var otherPanel = (Panel)Named("LaunchOther");
            Require(((Panel)Named("LaunchUninstall")).Children.Select(card => card.Name).SequenceEqual(["Launch_macos-uninstall", "Launch_windows-uninstall", "Launch_linux-uninstall"]), "macOS: its uninstall command comes first.");
            Require(!((Expander)Named("LaunchUninstallExpander")).IsExpanded && !((Expander)Named("LaunchHelpExpander")).IsExpanded && !((Expander)Named("LaunchOtherExpander")).IsExpanded, "Uninstall, troubleshooting and other options start collapsed.");
            var uninstallCopy = (Button)Named("LaunchCopy_macos-uninstall");
            uninstallCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(copied.SequenceEqual([HostLaunch.Uninstall.Single(option => option.Id == "macos-uninstall").Command]), "Copy puts the exact uninstall command on the clipboard.");
            copied.Clear();
            Require(firstPanel.Children.Single().Name == "Launch_macos-script" && otherPanel.Children.Select(card => card.Name).SequenceEqual(["Launch_windows-script", "Launch_linux-script"]), "macOS: its option first, the others under Other options.");
            Require(((TextBlock)Named("LaunchNotice")).Text == HostLaunch.LocalNetworkNotice && ((TextBlock)Named("LaunchPairing")).Text == HostLaunch.PairingNotice, "The local-access and pairing notices are on screen.");
            var copy = (Button)Named("LaunchCopy_windows-script");
            var confirmation = (TextBlock)Named("LaunchCopied_windows-script");
            Require(!confirmation.IsVisible, "Nothing is confirmed before a click.");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(copied.SequenceEqual([script]) && confirmation.IsVisible && confirmation.Text == "Copied", "Copy puts the exact command on the clipboard and says so.");
            var failing = new HostLaunchView(HostOs.Windows, _ => Task.FromResult(false));
            window.Content = failing;
            var failed = failing.GetLogicalDescendants().OfType<Control>().ToArray();
            ((Button)failed.First(control => control.Name == "LaunchCopy_windows-script")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var message = (TextBlock)failed.First(control => control.Name == "LaunchCopied_windows-script");
            Require(message.IsVisible && message.Text!.StartsWith("Copy failed"), "A refused clipboard is reported, not hidden.");
            Require(((Panel)failed.First(control => control.Name == "LaunchFirst")).Children.Single().Name == "Launch_windows-script", "Windows: the script comes first.");
            Require(((Panel)failed.First(control => control.Name == "LaunchUninstall")).Children[0].Name == "Launch_windows-uninstall", "Windows: its uninstall command comes first.");
            var phone = new HostLaunchView(HostOs.Other, _ => Task.FromResult(true));
            window.Content = phone;
            var phoneAll = phone.GetLogicalDescendants().OfType<Control>().ToArray();
            Require(HostLaunch.Uninstall.All(option => phoneAll.Any(control => control.Name == "LaunchCopy_" + option.Id)), "A visitor with no known system still finds every uninstall command.");
            Require(((Expander)phoneAll.First(control => control.Name == "LaunchOtherExpander")).IsExpanded, "With no system of their own, the visitor sees the start commands open.");
        }
        finally { window.Close(); }
        CheckLayout();
        Console.WriteLine("PASS host launch: system detection, option order, release asset names, Copy buttons and the local-access notice");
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
                foreach (var expander in view.GetLogicalDescendants().OfType<Expander>()) expander.IsExpanded = expander.Name != "LaunchOtherExpander";
                Dispatcher.UIThread.RunJobs();
                Rect In(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
                var (left, right) = (In(instructions), In(form));
                var what = $"At {width} px";
                Require(left.X >= 24 && left.Right <= width - 24 && right.X >= 24 && right.Right <= width - 24, $"{what}: both parts stay inside the margins: {left} {right}");
                if (width == 390) Require(left.Width == 342 && right.Width == 342 && right.Y >= left.Bottom, $"{what}: one column, instructions first: {left} {right}");
                else if (width == 1000) Require(left.Width == ConnectColumns.InstructionsWidth && right.Width == ConnectColumns.FormWidth && right.Y >= left.Bottom && Math.Abs(left.Center.X - right.Center.X) <= 1, $"{what}: one centered column, instructions first: {left} {right}");
                else Require(left.Width == ConnectColumns.InstructionsWidth && right.Width == ConnectColumns.FormWidth && right.X == left.Right + ConnectColumns.ColumnGap && right.Y == left.Y, $"{what}: side by side: {left} {right}");

                var boxes = view.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible).ToArray();
                Require(boxes.Length >= 4, what + ": the start and uninstall commands are on screen.");
                foreach (var box in boxes)
                {
                    var card = (Panel)box.Parent!;
                    var copy = card.GetVisualDescendants().OfType<Button>().Single(button => button.Name?.StartsWith("LaunchCopy_", StringComparison.Ordinal) == true);
                    var (code, button) = (In(box), In(copy));
                    Require(Math.Abs(button.Right - code.Right) <= 1 && button.Bottom <= code.Y && code.Y - button.Bottom <= 12, $"{what}: Copy sits at the top right of its block: {button} {code}");
                    var label = copy.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Copy");
                    var icon = copy.GetVisualDescendants().OfType<Border>().Single(border => border.OpacityMask is not null);
                    var padding = (button.Right - In(label).Right) - (In(icon).X - button.X);
                    Require(Math.Abs(padding) <= 1 && button.Width < 100, $"{what}: Copy is as wide as its icon and label: {button}");
                    var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().Single();
                    Require(scroll.Extent.Width <= scroll.Viewport.Width + 1 && code.X >= left.X && code.Right <= left.Right + 1, $"{what}: no command line is cut off: {scroll.Extent} {scroll.Viewport}");
                    Require(code.Height > 200 && code.Height <= 440, $"{what}: the command block is tall enough to read: {code}");
                }
                foreach (var prose in view.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("prose") && text.IsEffectivelyVisible))
                    Require(prose.Bounds.Width <= 540 && In(prose).Right <= left.Right + 1, $"{what}: prose keeps a readable measure: {prose.Bounds}");
                if (width == 1800)
                {
                    // Most lines of the start scripts fit on one row of the block.
                    var start = boxes.First(box => box.Name == "LaunchCommand_macos-script");
                    var presenter = start.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().Single();
                    var lines = start.Text!.Split('\n').Length;
                    Require(presenter.TextLayout.TextLines.Count <= lines * 3 / 2, $"{what}: {lines} script lines take {presenter.TextLayout.TextLines.Count} rows.");
                }
            }
            finally { window.Close(); }
        }
    }

    // The scripts are checked as text, parsed with sh -n where a shell exists, and the shell uninstall runs against a fake install in a temp HOME.
    private static void CheckUninstall(string windowsInstall)
    {
        var windowsUninstall = HostLaunch.Uninstall.Single(option => option.Id == "windows-uninstall").Command;
        var unixUninstall = HostLaunch.Uninstall.Single(option => option.Id == "macos-uninstall").Command;
        Require(HostLaunch.Uninstall.Single(option => option.Id == "linux-uninstall").Command == unixUninstall, "macOS and Linux share one uninstall script.");
        var dirLine = "dir=\"" + HostLaunch.UnixDirectory + "\"";
        foreach (var id in new[] { "macos-script", "linux-script" })
        {
            var install = HostLaunch.All.Single(option => option.Id == id).Command;
            Require(install.Contains(dirLine) && unixUninstall.Contains(dirLine), id + ": install and uninstall use the same folder.");
            Require(install.Contains("'" + HostLaunch.Marker + "'") && unixUninstall.Contains("'" + HostLaunch.Marker + "'"), id + ": install writes and uninstall checks the same marker.");
            Require(install.Contains("\"$dir/manifest.txt\"") && !install.Contains("mktemp") && !install.Contains("$PWD/") && !install.Contains("--appimage-extract-and-run"), id + ": it installs only into its folder and records a manifest.");
        }
        Require(windowsInstall.Contains("Join-Path $env:LOCALAPPDATA 'tereditor-host'") && windowsUninstall.Contains("Join-Path $env:LOCALAPPDATA 'tereditor-host'"), "Windows: install and uninstall use the same folder.");
        Require(windowsInstall.Contains("'" + HostLaunch.Marker + "'") && windowsUninstall.Contains("'" + HostLaunch.Marker + "'"), "Windows: install writes and uninstall checks the same marker.");
        Require(!windowsInstall.Contains("-Force") && !windowsInstall.Contains("New-Service") && !windowsInstall.Contains("HKCU") && !windowsInstall.Contains("SetEnvironmentVariable") && !windowsInstall.Contains("Get-Location).Path\n&"), "The Windows install makes no system-wide change.");
        Require(windowsUninstall.Contains("-LiteralPath") && windowsUninstall.Contains("StartsWith($root") && windowsUninstall.Contains("$proc.Path.StartsWith(\"$dir\\\"") && !windowsUninstall.Contains("Stop-Process -Name") && !windowsUninstall.Contains("Get-Process -Name"), "The Windows uninstall checks the marker, stays inside the folder and stops only the recorded process.");
        foreach (var line in windowsUninstall.Split('\n').Where(line => line.Contains("Remove-Item")))
            Require(line.Contains("-LiteralPath"), "Remove-Item must use -LiteralPath: " + line.Trim());
        Require(!unixUninstall.Contains("pkill -f") && !unixUninstall.Contains("killall") && !unixUninstall.Contains("kill -9") && !unixUninstall.Contains("sudo"), "The uninstall kills no process it did not record.");
        foreach (var line in (unixUninstall + "\n" + HostLaunch.All.Single(option => option.Id == "macos-script").Command).Split('\n').Where(line => line.Contains("rm -") || line.Contains("rmdir")))
        {
            // Outside double and single quotes no dollar sign may remain, and the path must not start with a variable.
            var bare = System.Text.RegularExpressions.Regex.Replace(line, "\"[^\"]*\"|'[^']*'", "");
            Require(!bare.Contains('$'), "An rm command expands a variable without quotes: " + line.Trim());
        }

        Require(HostLaunch.All.Concat(HostLaunch.Uninstall).All(option => !option.Command.Contains("purge") && !option.Steps.Contains("purge") && !option.Steps.Contains("change ", StringComparison.OrdinalIgnoreCase) && !option.Steps.Contains(" line first")), "No command asks the reader to edit it first.");
        Require(windowsInstall.StartsWith("& {", StringComparison.Ordinal) && windowsInstall.TrimEnd().EndsWith('}') && !System.Text.RegularExpressions.Regex.IsMatch(windowsInstall, @"\bexit\b"), "The Windows start command runs as one block and never exits the visitor's PowerShell.");
        foreach (var id in new[] { "macos-script", "linux-script" })
        {
            var start = HostLaunch.All.Single(option => option.Id == id).Command;
            Require(start.StartsWith("start_tereditor_host() (\nset -eu\n", StringComparison.Ordinal) && start.TrimEnd().EndsWith("\n)\nstart_tereditor_host", StringComparison.Ordinal), id + " is one function with a subshell body, called last.");
        }
        Require(windowsUninstall.Contains("Read-Host") && windowsUninstall.Contains("IsInputRedirected") && windowsUninstall.Contains("$answer -match '^(y|yes)$'") && windowsUninstall.StartsWith("& {", StringComparison.Ordinal) && windowsUninstall.TrimEnd().EndsWith('}'), "The Windows uninstall asks on a console, deletes only on yes and runs as one block.");
        Require(unixUninstall.Contains("read -r answer < /dev/tty") && unixUninstall.TrimEnd().EndsWith("\n)\nuninstall_tereditor_host", StringComparison.Ordinal), "The shell uninstall is one function, called last, that reads its answer from the terminal.");

        Require(HostLaunch.All.Concat(HostLaunch.Uninstall).Where(option => option.Os != HostOs.Windows).All(option => !System.Text.RegularExpressions.Regex.IsMatch(option.Command, "![^ =]")), "A pasted command must not set off history expansion in an interactive shell.");
        Require(!System.Text.RegularExpressions.Regex.IsMatch(windowsUninstall + windowsInstall, @"\$(?!env:|script:|global:)\w+:(?!:)"), "PowerShell reads $name: as a scope or drive, so such a script does not parse.");
        var shell = File.Exists("/bin/sh") && !OperatingSystem.IsWindows();
        var scratch = Path.Combine(Path.GetTempPath(), "tereditor-uninstall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            if (!shell) { Console.WriteLine("SKIP host launch shell checks: no /bin/sh here"); return; }
            foreach (var id in new[] { "macos-script", "linux-script" })
            {
                var parsed = Sh(scratch, HostLaunch.All.Single(option => option.Id == id).Command, parseOnly: true);
                Require(parsed.Code == 0, id + " does not parse with sh -n: " + parsed.Output);
            }
            Require(Sh(scratch, unixUninstall, parseOnly: true).Code == 0, "The uninstall does not parse with sh -n.");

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
            void WriteManifest(string pidLine) => File.WriteAllText(Path.Combine(install, "manifest.txt"), string.Join('\n', HostLaunch.Marker, "state=" + state, "path=" + Path.Combine(install, "SHA256SUMS"), "path=" + Path.Combine(install, "squashfs-root"), "path=" + Path.Combine(install, "gone"), "path=" + outside, "path=" + install + "/../outside.txt", "path=" + Path.Combine(install, "host.pid")) + "\n");
            WriteManifest("");
            // A running fake host inside the folder is stopped; an unrelated process whose pid is also on file would be left alone (checked first).
            using var stranger = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
            File.WriteAllText(Path.Combine(install, "host.pid"), stranger.Id.ToString());
            using var host = Process.Start(new ProcessStartInfo("/bin/sh", $"\"{Path.Combine(install, "squashfs-root", "AppRun")}\"") { UseShellExecute = false })!;
            try
            {
                var first = Sh(scratch, unixUninstall, home);
                Require(first.Code == 0 && !stranger.HasExited, "The uninstall must not stop a process that is not from the install folder: " + first.Output);
                Require(!Directory.Exists(install), "The uninstall must remove the install folder: " + first.Output);
                Require(File.Exists(outside) && File.Exists(Path.Combine(state, "settings.toml")), "The uninstall must keep files outside the folder and the host state by default.");
                Require(first.Output.Contains("Skipped") && first.Output.Contains("Kept " + state), "The uninstall must say what it skipped and kept: " + first.Output);
                Directory.CreateDirectory(Path.Combine(install, "squashfs-root"));
                File.WriteAllText(Path.Combine(install, "squashfs-root", "AppRun"), "#!/bin/sh\nsleep 60\n");
                File.WriteAllText(Path.Combine(install, "SHA256SUMS"), "x");
                WriteManifest("");
                File.WriteAllText(Path.Combine(install, "host.pid"), host.Id.ToString());
                var second = Sh(scratch, unixUninstall, home);
                Require(second.Code == 0 && host.WaitForExit(5000) && second.Output.Contains("Stopped the host"), "The uninstall must stop the host recorded in the install folder: " + second.Output);
                Require(Sh(scratch, unixUninstall, home).Output.Contains("Nothing to uninstall"), "A second uninstall is a no-op.");

                Directory.CreateDirectory(install);
                File.WriteAllText(Path.Combine(install, "mine.txt"), "x");
                var refused = Sh(scratch, unixUninstall, home);
                Require(refused.Code != 0 && File.Exists(Path.Combine(install, "mine.txt")), "A folder without the marker must be refused and left alone: " + refused.Output);
                File.Delete(Path.Combine(install, "mine.txt"));
                Require(Sh(scratch, unixUninstall, "").Code != 0, "An empty HOME must stop the uninstall.");
            }
            finally
            {
                if (!stranger.HasExited) stranger.Kill();
                if (!host.HasExited) host.Kill();
            }
            // Off the UI thread: the checks' dispatcher is not pumped while this waits.
            Task.Run(() => CheckUninstallQuestion(scratch, unixUninstall)).GetAwaiter().GetResult();
            Task.Run(() => CheckStartCommands(scratch, unixUninstall)).GetAwaiter().GetResult();
        }
        finally { Directory.Delete(scratch, true); }
    }

    private static (int Code, string Output) Sh(string work, string script, string? home = null, bool parseOnly = false)
    {
        var info = new ProcessStartInfo("/usr/bin/perl") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";
        if (home is not null) info.Environment["HOME"] = home;
        foreach (var argument in new[] { "-MPOSIX", "-e", "setsid; exec @ARGV", "/bin/sh" }) info.ArgumentList.Add(argument);
        if (parseOnly) info.ArgumentList.Add("-n");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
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