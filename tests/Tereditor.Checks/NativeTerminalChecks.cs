using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Ghostty.Avalonia;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.State;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

[SupportedOSPlatform("macos")]
internal static class NativeTerminalChecks
{
    private const string ProfileDirectory = "profile 'images";
    public static void Run(string[] args)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Native terminal checks require macOS.");
        var fixture = CheckRoot.Create("native-terminal");
        NativeTextureChecks.UseFixtureShell();
        File.WriteAllText(Path.Combine(fixture, ".git"), "gitdir: " + Path.Combine(fixture, "absent"));
        var profile = new ProfileStore(Path.Combine(fixture, ProfileDirectory));
        var layout = new LayoutSession(profile.Data.Windows[0].Layout);
        // Start with an empty workspace; the check explicitly opens its terminal.
        layout.SwitchWorkspace(fixture);
        profile.Data.Windows[0].Layout = layout.State;
        profile.Save();
        Environment.SetEnvironmentVariable("TEREDITOR_ROOT", fixture);
        // The app draws terminals with Skia only, so its own window stays out of the way and the check opens windows on the Metal factory.
        Environment.SetEnvironmentVariable("TEREDITOR_PROFILE", Path.Combine(fixture, "app-profile"));
        // Shutdown(1) only sets the lifetime's return value; drop it and a failed scenario exits 0.
        if (AppBuilder.Configure<App>().UsePlatformDetect()
            .With(new AvaloniaNativePlatformOptions { RenderingMode = [AvaloniaNativeRenderingMode.Metal] }).AfterSetup(_ =>
            Dispatcher.UIThread.Post(async () =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                    throw new InvalidOperationException("The native check needs a desktop lifetime.");
                // Keyboard encoding depends on the layout, and Ghostty reloads it asynchronously; use U.S. for the whole
                // run rather than switching mid-check, and give the user's layout back at the end.
                var previousLayout = Native.SelectLayout("com.apple.keylayout.US");
                try
                {
                    await using var pty = new PtyTerminalService();
                    var metal = MetalTerminals.Direct(new LocalTerminalAdapter(pty));
                    var window = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(fixture)), fixture,
                        new ProfileStore(Path.Combine(fixture, ProfileDirectory)), metal)
                    { Width = 1000, Height = 700 };
                    desktop.MainWindow!.Hide();
                    window.Show();
                    await Check(window, fixture);
                    Console.WriteLine("PASS native Avalonia embedded terminal: keyboard routing, Mod+Shift+J from the terminal, image/text paste, theme propagation, Metal rendering, shell, session retention, workspace isolation and close disposal");
                    await CheckLocalSessions(fixture, metal);
                    Console.WriteLine("PASS native local terminal sessions: Ghostty relay to the app's host PTY with input latency, resize, reattach after its window closes, and the real exit status");
                    await CheckRemote(fixture);
                    Console.WriteLine("PASS native remote terminal: Ghostty relay to an authenticated WebSocket RPC host PTY with I/O, worktree root, resize, busy foreground and exit status");
                    desktop.Shutdown(0);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    foreach (var view in desktop.Windows.SelectMany(window => window.GetVisualDescendants().OfType<GhosttyTextureView>()))
                        Console.Error.WriteLine(view.ReadScreen());
                    desktop.Shutdown(1);
                }
                finally { Native.SelectLayout(previousLayout); }
            })).StartWithClassicDesktopLifetime(args) != 0)
            throw new InvalidOperationException("Native terminal check failed; see the assertion above.");
    }

    private static async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? description = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Native terminal condition timed out: " + description);
            Native.KeepActive();
            await Task.Delay(50);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Native terminal condition timed out: " + description);
            Native.KeepActive();
            await Task.Delay(50);
        }
    }

    private static string Read(GhosttyTextureView view) => view.ReadScreen();

    private static async Task Check(WorkbenchWindow window, string root)
    {
        await Until(() => window.WorkspaceMounted);
        var center = window.Layout.State.Center.Leaves().First();
        window.Layout.NewTerminal(center);
        GhosttyTextureView? host = null;
        await Until(() => (host = window.GetVisualDescendants().OfType<GhosttyTextureView>().SingleOrDefault()) is not null && host.RetainedTextureCount != 0);
        var original = host!;
        Native.Activate(original);
        await Until(() => Native.Ready(original));
        await Task.Delay(1000);
        var tab = window.Layout.Tabs(center).Single();
        var button = window.GetVisualDescendants().OfType<Button>().Single(item => item.Name == "Tab_" + tab.Id.Replace(':', '_'));
        ((ISelectionItemProvider)ControlAutomationPeer.CreatePeerForElement(button)!).Select();
        await Until(() => Native.Focused(original));
        window.Layout.Open(new("fixture", "Fixture", "file", "README.md"), true);
        await Until(() => !window.GetVisualDescendants().Contains(host));
        window.Layout.Select(center, tab.Id);
        await Until(() => window.GetVisualDescendants().Contains(host));
        if (host! != original) throw new InvalidOperationException("Switching tabs replaced the shell.");
        Button? shown = null;
        await Until(() => (shown = window.GetVisualDescendants().OfType<Button>().SingleOrDefault(item => item.Name == "Tab_" + tab.Id.Replace(':', '_'))) is not null);
        ((ISelectionItemProvider)ControlAutomationPeer.CreatePeerForElement(shown!)!).Select();
        await Until(() => Native.Focused(original));
        // The terminal takes the theme's sidebar colour (the container-terminal-bg role), not the content colour.
        static uint TerminalBackground(string name) => Tereditor.UI.Rendering.Themes.Resolve(name)["sidebar"].ToUInt32() & 0xffffff;
        await Until(() => Native.Background(original) == TerminalBackground("dark"));
        Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve("light"));
        await Until(() => Native.Background(original) == TerminalBackground("light"));
        foreach (var theme in Tereditor.UI.Rendering.Themes.All)
        {
            Ui.Apply(theme);
            await Until(() => Native.Background(original) == (theme["sidebar"].ToUInt32() & 0xffffff));
        }
        Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve("dark"));
        await Until(() => Native.Background(original) == TerminalBackground("dark"));
        await Type(original, "printf 'TAB_%s_OK\\n' KEYBOARD\r");
        await Until(() => Read(original).Contains("TAB_KEYBOARD_OK", StringComparison.Ordinal));
        for (var format = 1; format <= 2; format++)
        {
            await Send(original, "image=");
            Native.Paste(original, format);
            await Send(original, $"; test -s \"$image\" && printf 'IMAGE_%s_OK\\n' {format}\r");
            try { await Until(() => Read(original).Contains($"IMAGE_{format}_OK", StringComparison.Ordinal)); }
            catch (InvalidOperationException error) { throw new InvalidOperationException(Read(original), error); }
        }
        var images = Directory.GetFiles(Path.Combine(root, ProfileDirectory, "clipboard"), "*.png");
        if (images.Length != 2 || images.Any(path => !File.ReadAllBytes(path).Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })))
            throw new InvalidOperationException("Clipboard images were not saved as distinct PNG files.");
        await Send(original, "printf '%s\\n' ");
        Native.Paste(original, 0);
        await Send(original, "\r");
        await Until(() => Read(original).Contains("TEXT_PASTE_OK", StringComparison.Ordinal));
        Native.Click(original, 30, 30);
        await Task.Delay(100);
        await Until(() => Native.Focused(original));
        await Type(original, "printf 'CLICK_%s_OK\\n' KEYBOARD\r");
        await Until(() => Read(original).Contains("CLICK_KEYBOARD_OK", StringComparison.Ordinal));
        await Type(original, "printf 'EDIT_%s_OK\\n' KEYBOARX");
        Native.Key(original, "\x7f", 51, false);
        await Type(original, "D\r");
        await Until(() => Read(original).Contains("EDIT_KEYBOARD_OK", StringComparison.Ordinal));
        // Option acts as Alt on U.S. layouts, as in Ghostty's app: Option+Backspace deletes the previous word.
        await Type(original, "printf 'WORD_%s_OK\\n' KEYBOARD extra");
        Native.OptionBackspace(original);
        await Type(original, "\r");
        await Until(() => Read(original).Contains("WORD_KEYBOARD_OK", StringComparison.Ordinal));
        if (Read(original).Contains("WORD_ext", StringComparison.Ordinal))
            throw new InvalidOperationException("Option+Backspace did not delete the previous word.");
        // Programs that enable the kitty keyboard protocol (for example Claude Code) must still see Alt on Option+Backspace.
        await Type(original, "printf '\\033[>1u'; stty raw -echo; printf 'KITTY_%s' READY; dd bs=1 count=8 2>/dev/null | od -An -tx1 | tr -d ' \\n' | sed 's/^/KITTY_/;s/$/_END/'; stty sane; printf '\\033[<u\\n'\r");
        // The marker follows the protocol request on the same output stream, so once it shows, Ghostty has applied it.
        await Until(() => Read(original).Contains("KITTY_READY", StringComparison.Ordinal));
        Native.OptionBackspace(original);
        await Type(original, "ZZZZZZZZ");
        await Until(() => Read(original).Contains("_END", StringComparison.Ordinal) && Read(original).Contains("KITTY_", StringComparison.Ordinal));
        if (!Read(original).Contains("KITTY_1b5b3132373b3375", StringComparison.Ordinal))
            throw new InvalidOperationException("Option+Backspace lost Alt under the kitty keyboard protocol: " +
                Read(original)[Read(original).LastIndexOf("KITTY_", StringComparison.Ordinal)..]);
        await Type(original, "discard_me");
        Native.Key(original, "\x03", 8, true);
        await Type(original, "printf 'CTRL_%s_OK\\n' KEYBOARD\r");
        await Until(() => Read(original).Contains("CTRL_KEYBOARD_OK", StringComparison.Ordinal));
        await Send(original, $"export TEREDITOR_SESSION=original; test \"$PWD\" = '{root.Replace("'", "'\\''")}' && printf '\\nNATIVE_%s_OK\\n' SHELL\r");
        await Until(() => Read(original).Contains("NATIVE_SHELL_OK", StringComparison.Ordinal) && Native.Rendered(original));
        await Send(original, "printf '\\nNATIVE_PID_%s\\n' \"$$\"\r");
        await Until(() => System.Text.RegularExpressions.Regex.IsMatch(Read(original), @"NATIVE_PID_\d+"));
        var processId = int.Parse(System.Text.RegularExpressions.Regex.Match(Read(original), @"NATIVE_PID_(\d+)").Groups[1].Value);
        // Terminals never share a pane with tools, so the terminal moves into a new pane beside the left tools.
        var tools = window.Layout.State.Groups.First(group => group.Region == "left").Id;
        if (!window.Layout.Move(tab.Id, center, tools, 0, "after")) throw new InvalidOperationException("Terminal move refused.");
        var side = window.Layout.State.Groups.Single(group => window.Layout.Tabs(group.Id).Any(item => item.Id == tab.Id)).Id;
        await Until(() => window.GetVisualDescendants().Contains(host));
        if (host! != original) throw new InvalidOperationException("Moving a tab replaced the shell.");
        window.Layout.Fold(side);
        await Task.Delay(150);
        window.Layout.Fold(side);
        await Until(() => window.GetVisualDescendants().Contains(host));
        // Folding the pane moved focus out of it; focus the restored terminal as selecting its tab would.
        original.FindAncestorOfType<TerminalView>()!.FocusTerminal();
        await Until(() => Native.Focused(original));
        await Send(original, "printf '\\nRETAINED_%s\\n' \"$TEREDITOR_SESSION\"\r");
        await Until(() => Read(original).Contains("RETAINED_original", StringComparison.Ordinal));
        var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, ".git"), "gitdir: " + Path.Combine(other, "absent"));
        await window.OpenProjectAsync(other);
        window.Layout.NewTerminal(center);
        GhosttyTextureView? initial = null;
        await Until(() => (initial = window.GetVisualDescendants().OfType<GhosttyTextureView>().SingleOrDefault()) is not null && initial.RetainedTextureCount != 0);
        window.GetVisualDescendants().OfType<Button>().Single(item => item.Name == "NewTerminal_" + center)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        GhosttyTextureView? second = null;
        await Until(() => (second = window.GetVisualDescendants().OfType<GhosttyTextureView>().SingleOrDefault()) is not null &&
            !ReferenceEquals(second, initial) && second.RetainedTextureCount != 0);
        await Until(() => Native.Focused(second!));
        await Type(second!, "printf 'NEW_%s_OK\\n' KEYBOARD\r");
        await Until(() => Read(second!).Contains("NEW_KEYBOARD_OK", StringComparison.Ordinal));
        await Send(second!, $"test \"$PWD\" = '{other.Replace("'", "'\\''")}' && printf '\\nISOLATED_%s\\n' \"${{TEREDITOR_SESSION-unset}}\"\r");
        await Until(() => Read(second!).Contains("ISOLATED_unset", StringComparison.Ordinal));
        await window.OpenProjectAsync(root);
        window.Layout.Select(side, tab.Id);
        await Until(() => window.GetVisualDescendants().Contains(host));
        if (host! != original) throw new InvalidOperationException("Workspace switching replaced the shell.");
        window.Width -= 100;
        await Until(() => Native.Rendered(original));
        window.Layout.Close(side, tab.Id);
        if (host!.RetainedTextureCount != 0) throw new InvalidOperationException("Closing a terminal did not dispose its native session.");
        await Until(() => Native.Kill(processId, 0) == -1 && Marshal.GetLastPInvokeError() == 3);
    }

    // Local tabs attach to the app's own host sessions, so a shell outlives its window and reports its real exit code.
    private static async Task CheckLocalSessions(string fixture, TerminalFactory terminals)
    {
        var root = Path.Combine(fixture, "local sessions");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "absent"));
        var profile = Path.Combine(fixture, "local-sessions-profile");
        WorkbenchWindow Open() => new(new LocalProjectAdapter(new Tereditor.Host.Core.ProjectServices(root)), root, new ProfileStore(profile), terminals) { Width = 1000, Height = 700 };
        async Task<GhosttyTextureView> Surface(WorkbenchWindow window)
        {
            await Until(() => window.WorkspaceMounted);
            GhosttyTextureView? host = null;
            await Until(() => (host = window.GetVisualDescendants().OfType<GhosttyTextureView>().SingleOrDefault()) is not null && host.RetainedTextureCount != 0);
            var view = host!;
            Native.Activate(view);
            await Until(() => Native.Ready(view));
            await Task.Delay(1000);
            window.GetVisualDescendants().OfType<TerminalView>().Single().FocusTerminal();
            await Until(() => Native.Focused(view));
            return view;
        }
        var first = Open();
        first.Show();
        // A new workspace opens without a terminal; the reopened window below restores this one from its profile.
        await Until(() => first.WorkspaceMounted);
        first.Layout.NewTerminal(first.Layout.State.Center.Leaves().First());
        var view = await Surface(first);
        await Send(view, "export TR_RELOAD=survived; printf 'LOCAL_PID_%s_\\n' \"$$\"\r");
        await Until(() => System.Text.RegularExpressions.Regex.IsMatch(Read(view), @"LOCAL_PID_\d+_"));
        var pid = System.Text.RegularExpressions.Regex.Match(Read(view), @"LOCAL_PID_(\d+)_").Groups[1].Value;
        first.GetVisualDescendants().OfType<TerminalView>().Single().FocusTerminal();
        await Until(() => Native.Focused(view));
        var delays = new List<double>();
        for (var sample = 0; sample < 10; sample++)
        {
            var marker = "LAT" + sample + "X";
            await Active(view);
            await Until(() => Native.Focused(view));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Native.Key(view, marker[..1], 0, false);
            foreach (var character in marker[1..]) Native.Key(view, character.ToString(), 0, false);
            await Until(() => Read(view).Contains(marker, StringComparison.Ordinal));
            delays.Add(clock.Elapsed.TotalMilliseconds);
            Native.Key(view, "\x15", 32, true);
        }
        delays.Sort();
        Console.WriteLine($"TEREDITOR_TERMINAL_ECHO median={delays[5]:F1}ms max={delays[^1]:F1}ms");
        if (delays[5] > 100) throw new InvalidOperationException($"Local relay input echo is too slow: median {delays[5]:F1} ms.");
        await Send(view, "printf 'SIZE_%s_\\n' \"$(stty size | tr ' ' x)\"\r");
        await Until(() => System.Text.RegularExpressions.Regex.IsMatch(Read(view), @"SIZE_\d+x\d+_"));
        var before = System.Text.RegularExpressions.Regex.Match(Read(view), @"SIZE_(\d+x\d+)_").Groups[1].Value;
        first.Width -= 300;
        await Task.Delay(500);
        await Send(view, "printf 'RESIZED_%s_\\n' \"$(stty size | tr ' ' x)\"\r");
        await Until(() => System.Text.RegularExpressions.Regex.Match(Read(view), @"RESIZED_(\d+x\d+)_") is { Success: true } match && match.Groups[1].Value != before);
        first.Close();
        await Task.Delay(500);
        if (Native.Kill(int.Parse(pid), 0) != 0) throw new InvalidOperationException("Closing the window ended the local shell.");
        var second = Open();
        second.Show();
        try
        {
            var reopened = await Surface(second);
            await Send(reopened, "printf 'AGAIN_%s_%s_\\n' \"$$\" \"$TR_RELOAD\"\r");
            await Until(() => Read(reopened).Contains($"AGAIN_{pid}_survived_", StringComparison.Ordinal));
            var terminal = second.GetVisualDescendants().OfType<TerminalView>().Single();
            await Send(reopened, "exit 3\r");
            await Until(() => terminal.IsExited);
            var notice = terminal.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "TerminalExited").Text;
            if (notice != "[process exited with code 3]") throw new InvalidOperationException("The local exit status did not reach the tab: " + notice);
        }
        finally { second.Close(); }
    }

    // A remote workspace's Ghostty tab runs this executable's relay against a real WebSocket RPC host PTY.
    private static async Task CheckRemote(string fixture)
    {
        const string token = "native-remote-token";
        var root = Path.Combine(fixture, "remote workspace");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "absent"));
        await using var server = RemoteServer.Create(root, IPAddress.Loopback, 0, token);
        await server.StartAsync();
        var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        using var terminals = new RemoteTerminalAdapter(address, token);
        using var projects = new RemoteProjectAdapter(address, token);
        var window = new WorkbenchWindow(projects, root, new ProfileStore(Path.Combine(fixture, "remote-profile")),
            MetalTerminals.Relayed(new RemoteTerminalConnection(address, token, terminals)), remote: true)
        { Width = 1000, Height = 700 };
        window.Show();
        try
        {
            await Until(() => window.WorkspaceMounted);
            // A new workspace opens without a terminal.
            window.Layout.NewTerminal(window.Layout.State.Center.Leaves().First());
            GhosttyTextureView? host = null;
            await Until(() => (host = window.GetVisualDescendants().OfType<GhosttyTextureView>().SingleOrDefault()) is not null && host.RetainedTextureCount != 0);
            var view = host!;
            var terminal = window.GetVisualDescendants().OfType<TerminalView>().Single();
            Native.Activate(view);
            await Until(() => Native.Ready(view));
            await Task.Delay(1000);
            terminal.FocusTerminal();
            await Until(() => Native.Focused(view));
            await Send(view, "printf 'REMOTE_%s_\\n' \"$(pwd -P)\"\r");
            await Until(() => Read(view).Contains("REMOTE_" + root + "_", StringComparison.Ordinal));
            await Send(view, "printf 'SIZE_%s_\\n' \"$(stty size | tr ' ' x)\"\r");
            await Until(() => System.Text.RegularExpressions.Regex.IsMatch(Read(view), @"SIZE_\d+x\d+_"));
            var before = System.Text.RegularExpressions.Regex.Match(Read(view), @"SIZE_(\d+x\d+)_").Groups[1].Value;
            window.Width -= 300;
            await Task.Delay(500);
            await Send(view, "printf 'RESIZED_%s_\\n' \"$(stty size | tr ' ' x)\"\r");
            await Until(() => System.Text.RegularExpressions.Regex.Match(Read(view), @"RESIZED_(\d+x\d+)_") is { Success: true } match && match.Groups[1].Value != before);
            if (await terminal.IsBusyAsync()) throw new InvalidOperationException("An idle remote shell reported a busy foreground.");
            await Send(view, "sleep 30\r");
            await UntilAsync(async () => await terminal.IsBusyAsync(), "remote busy foreground");
            terminal.FocusTerminal();
            await Until(() => Native.Focused(view));
            Native.Key(view, "\x03", 8, true);
            await UntilAsync(async () => !await terminal.IsBusyAsync(), "remote interrupted foreground");
            await Send(view, "exit 3\r");
            await Until(() => terminal.IsExited);
            var notice = terminal.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "TerminalExited").Text;
            if (notice != "[process exited with code 3]") throw new InvalidOperationException("The remote exit status did not reach the tab: " + notice);
        }
        finally { window.Close(); await server.StopAsync(); }
    }

    // Other apps on the machine (concurrent checks, agents) can take activation between keys, and keys sent to an
    // inactive window are dropped; activate again before every key rather than once per string.
    private static async Task Active(GhosttyTextureView view)
    {
        if (!Native.Ready(view)) Native.Activate(view);
        await Until(() => { if (!Native.Ready(view)) Native.Activate(view); return Native.Ready(view); });
    }

    private static async Task Send(GhosttyTextureView view, string text)
    {
        foreach (var character in text)
        {
            await Active(view);
            Native.Key(view, character.ToString(), character == '\r' ? (ushort)36 : (ushort)0, false);
        }
    }

    private static async Task Type(GhosttyTextureView view, string text)
    {
        Native.Activate(view);
        foreach (var character in text)
        {
            await Active(view);
            await Until(() => Native.Ready(view) && Native.Focused(view));
            Native.Key(view, character.ToString(), character == '\r' ? (ushort)36 : (ushort)0, false);
            await Task.Delay(5);
        }
    }

    private static class Native
    {
        private static nint Content(GhosttyTextureView view)
        {
            var window = (Window)TopLevel.GetTopLevel(view)!;
            return window.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow", Handle: not 0 } handle
                ? WindowContentOf(handle.Handle) : WindowContent(window.Title!);
        }
        [DllImport("TerminalEvents", EntryPoint = "sr_check_keep_active")]
        internal static extern void KeepActive();
        [DllImport("TerminalEvents", EntryPoint = "sr_window_content")]
        private static extern nint WindowContentOf(nint window);
        internal static void Paste(GhosttyTextureView view, int format) => PasteNative(Content(view), format);
        internal static uint Background(GhosttyTextureView view) => view.Colors.Background.ToUInt32() & 0xffffff;
        internal static void Activate(GhosttyTextureView view) => ActivateNative(Content(view));
        internal static bool Ready(GhosttyTextureView view) => ReadyNative(Content(view));
        internal static void OptionBackspace(GhosttyTextureView view) => OptionBackspaceNative(Content(view));
        internal static void Click(GhosttyTextureView view, double x, double y)
        {
            var point = view.TranslatePoint(new Point(x, y), TopLevel.GetTopLevel(view)!)!.Value;
            ClickNative(Content(view), point.X, point.Y);
        }
        internal static bool Focused(GhosttyTextureView view) => view.IsKeyboardFocusWithin;
        internal static void Key(GhosttyTextureView view, string text, ushort keyCode, bool control) => KeyNative(Content(view), text, keyCode, control);
        internal static bool Rendered(GhosttyTextureView view) => view.Frames > 0;
        [DllImport("TerminalEvents", EntryPoint = "sr_texture_content")]
        private static extern nint WindowContent([MarshalAs(UnmanagedType.LPUTF8Str)] string title);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_paste")]
        private static extern void PasteNative(nint view, int format);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_activate")]
        private static extern void ActivateNative(nint view);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_ready")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool ReadyNative(nint view);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_select_layout")]
        [return: MarshalAs(UnmanagedType.LPUTF8Str)]
        internal static extern string SelectLayout([MarshalAs(UnmanagedType.LPUTF8Str)] string identifier);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_option_backspace")]
        private static extern void OptionBackspaceNative(nint view);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_click")]
        private static extern void ClickNative(nint view, double x, double y);
        [DllImport("TerminalEvents", EntryPoint = "sr_check_key")]
        private static extern void KeyNative(nint view, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, ushort keyCode, [MarshalAs(UnmanagedType.I1)] bool control);
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "kill", SetLastError = true)]
        internal static extern int Kill(int processId, int signal);
    }
}