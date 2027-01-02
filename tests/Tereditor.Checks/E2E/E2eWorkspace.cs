using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Remote;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.State;

namespace Tereditor.Checks.E2E;

internal sealed class E2eWorkspace : IDisposable
{
    internal static string MarkdownSourceText(Control source) => source is Tereditor.Scintilla.ScintillaEditor editor
        ? editor.Text
        : string.Join('\n', source.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(block =>
            string.Concat(block.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text) ?? [])));

    /// <summary>The platform command modifier, as the product's <c>CommandKeys.Modifier</c>: Meta on macOS, Control elsewhere.</summary>
    internal static RawInputModifiers Command => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    /// <summary>Selects to the document start (Cmd+Shift+Up on macOS, Ctrl+Shift+Home elsewhere).</summary>
    internal static void SelectToDocumentStart(Window window)
    {
        var (key, physical) = OperatingSystem.IsMacOS() ? (Key.Up, PhysicalKey.ArrowUp) : (Key.Home, PhysicalKey.Home);
        window.KeyPress(key, Command | RawInputModifiers.Shift, physical, null);
        window.KeyRelease(key, Command | RawInputModifiers.Shift, physical, null);
    }

    internal WorkbenchWindow Window { get; }
    internal E2eHost Host { get; }
    internal E2eTerminals Terminals { get; }
    internal Workbench Workbench { get; }
    /// <summary>The local host's shared state behind every window of this workbench.</summary>
    internal HostStateStore? State { get; }
    internal PluginRuntime? PluginRuntime => pluginRuntime;
    internal string Center => Window.Layout.View.FocusedCenter;
    internal IReadOnlyList<DockTab> Tabs => Window.Layout.Tabs(Center);
    internal string Root { get; }
    private readonly bool ownsTerminals;
    private readonly bool peer;

    private E2eWorkspace(E2eWorkspace owner, WorkbenchWindow window)
    {
        Root = owner.Root; Host = owner.Host; Terminals = owner.Terminals; Workbench = owner.Workbench; State = owner.State;
        Window = window; peer = true;
    }

    /// <summary>Opens another window of the same app with Mod+Shift+N and drives it like the first.</summary>
    internal E2eWorkspace NewWindow()
    {
        var count = Workbench.Windows.Count;
        Window.Focus();
        Window.KeyPress(Key.N, (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | RawInputModifiers.Shift, PhysicalKey.N, null);
        Until(() => Workbench.Windows.Count == count + 1);
        var window = Workbench.Windows[^1];
        Until(() => window.WorkspaceMounted || window.ShowsWelcome);
        return new(this, window);
    }

    private readonly IDisposable? remoteState;
    // Every project session a remote workbench opened; each holds a counted connection that only its disposal releases.
    private readonly List<RemoteProjectAdapter> remoteSessions = [];
    private readonly RemotePluginAdapter? remotePlugins;
    private readonly PluginRuntime? pluginRuntime;
    private readonly LoopbackServer? loopback;

    /// <summary>
    /// A remote client of a real WebSocket RPC host at <paramref name="endpoint"/>, restoring <paramref name="startPath"/>;
    /// with <paramref name="plugins"/> it reaches the host's plugin runtime as the app does, composing <paramref name="uiPlugins"/>
    /// instead of the builtin UI halves when given.
    /// </summary>
    internal E2eWorkspace(Uri endpoint, string token, string root, string profileRoot, string startPath, bool plugins = true, E2eTerminals? terminals = null, Action<ProfileStore>? prepare = null, bool compact = false,
        IReadOnlyList<(Tereditor.Plugins.Api.PluginManifest, Func<Tereditor.Plugins.Api.UI.PluginUIModule>)>? uiPlugins = null,
        Tereditor.Plugins.Isolation.IIsolatedUIHost? isolated = null, bool touch = false)
    {
        Root = root;
        var profile = DockFrames.Profile(profileRoot);
        prepare?.Invoke(profile);
        var service = new RemoteStateAdapter(endpoint, token);
        remoteState = service;
        // A check may start a client while its relay is cut on purpose; an earlier client of that host enabled them.
        if (plugins) try { EnableOptionalPlugins(service); } catch (Tereditor.Host.Protocol.RpcException) { }
        remotePlugins = plugins ? new RemotePluginAdapter(endpoint, token) : null;
        State = null;
        var firstAdapter = new RemoteProjectAdapter(endpoint, token);
        remoteSessions.Add(firstAdapter);
        Host = new(firstAdapter);
        Terminals = terminals ?? new();
        var first = true;
        // As the app does, every further session of this client shares one connection.
        var connection = new HostConnection();
        RemoteProjectAdapter Adapter() { var adapter = new RemoteProjectAdapter(endpoint, token, connection); lock (remoteSessions) remoteSessions.Add(adapter); return adapter; }
        Workbench = new(profile, new SharedState(service, profile.Data.Preferences), Terminals.Factory, true,
            () => { if (!first) return new E2eHost(Adapter()); first = false; return Host; }, remotePlugins, Terminals.Catalog, uiPlugins)
        {
            // A workspace's own session obeys the rules a check sets on Host.
            WindowSessions = () => new E2eHost(Adapter(), Host),
            Endpoint = endpoint.ToString(),
            Compact = compact,
            Touch = touch,
            // As the app's seam: an external plugin's UI half opens on the remote host only when a check asks for it.
            IsolatedPlugins = isolated is null ? null : async (entry, client, ended, token) =>
                await Tereditor.Plugins.Isolation.UI.RemotePluginUIModule.OpenAsync(isolated, entry.Id, client, ended,
                    Tereditor.UI.Plugins.RemoteSurface.For(entry), Tereditor.UI.Plugins.RemoteSurface.ThemeJson, token)
        };
        Window = latest = Workbench.Open(profile.Data.Windows[0], startPath);
        Window.Width = 1352; Window.Height = 848;
        Window.Show();
    }

    /// <summary>
    /// A workbench on its own in-process host, as the app composes it; <paramref name="hostPlugins"/> and <paramref name="uiPlugins"/>
    /// replace the builtin plugins' halves when given.
    /// </summary>
    internal E2eWorkspace(string root, bool openFiles = true, string? profileRoot = null, E2eTerminals? terminals = null, string? startPath = null,
        Action<E2eHost>? prepare = null, Func<IHostStateService, IHostStateService>? state = null,
        Func<IPluginService, IPluginService>? plugins = null, bool serving = false, Tereditor.UI.Notifications.IDesktopNotifier? notifier = null, bool embedded = false,
        bool pluginTerminals = false, Func<IProjectServices, IProjectServices>? wrap = null,
        IReadOnlyList<(Tereditor.Plugins.Api.PluginManifest, Tereditor.Plugins.Api.Host.PluginHostModule?)>? hostPlugins = null,
        IReadOnlyList<(Tereditor.Plugins.Api.PluginManifest, Func<Tereditor.Plugins.Api.UI.PluginUIModule>)>? uiPlugins = null,
        Tereditor.Host.Core.Plugins.Isolation.PluginIsolation? isolation = null, bool playground = false, bool defaultLayout = false, bool sharedFrames = false)
    {
        Root = root;
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "README.md"), "# sample-project\n");
        File.WriteAllText(Path.Combine(root, "notes.txt"), "plain-text-fixture\n");
        File.WriteAllText(Path.Combine(root, "DIAGRAM.md"), "# Diagram demo\n\n```mermaid\nflowchart TD; Start --> Finish; Finish --> Step0; " + string.Join("; ", Enumerable.Range(0, 12).Select(i => $"Step{i} --> Step{i + 1}")) + "\n```\n\n```mermaid\nflowchart TD; Start --> --> broken\n```\n\n```bash\necho plain-fence-stays-code\n```\n");
        File.WriteAllText(Path.Combine(root, "LARGE.md"), "# Large document\n\n" + string.Join("\n\n", Enumerable.Repeat("A fixture paragraph.", 100)));
        File.WriteAllText(Path.Combine(root, "ALERTS.md"), "# Alert callouts\n\n> [!NOTE]\n> Useful information users should know.\n\n> [!TIP]\n> Helpful advice for doing things better.\n\n> [!IMPORTANT]\n> Key information to achieve a goal.\n\n> [!WARNING]\n> Urgent info needing immediate attention.\n\n> [!CAUTION]\n> Advises about risky outcomes.\n\n> A plain blockquote, no marker, so it stays a quote.\n");
        File.WriteAllText(Path.Combine(root, "LINKS.md"), "# Link demo\n\nJump to [Section two](#section-two), open [the spec](SPEC.md), and see the logo:\n\n![logo](logo.png)\n\n## Section two\n\nTarget of the in-document anchor.\n");
        File.WriteAllText(Path.Combine(root, "SPEC.md"), "---\nid: sample-root\ntype: goal-and-requirements\ntitle: Sample Project\n---\n\n## Goal\n\nA throwaway fixture project.\n");
        Directory.CreateDirectory(Path.Combine(root, "styles"));
        File.WriteAllText(Path.Combine(root, "styles", "COLOR.md"), "# Color system\n\nSee [`themes/SPEC.md`](../themes/SPEC.md).\n");
        Directory.CreateDirectory(Path.Combine(root, "themes"));
        File.WriteAllText(Path.Combine(root, "themes", "SPEC.md"), "# Theme spec target\n\nReached through a parent-relative Markdown link.\n");
        File.WriteAllBytes(Path.Combine(root, "logo.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII="));
        // Panel checks start from two right panes (see DockFrames); a check of the default layout asks for it.
        var profile = defaultLayout ? new ProfileStore(profileRoot ?? root + "-profile") : DockFrames.Profile(profileRoot ?? root + "-profile");
        State = profile.OpenState();
        EnableOptionalPlugins(State);
        // As in App.cs: the app's own host runs its plugins in process, from the profile directory's plugins/.
        // As in the app, plugins can see the host's terminals (process table, revive hooks) when a check asks for it, and the loopback server
        // resolves their MCP tokens, so a plugin can read the tool list the way a session would.
        var pty = pluginTerminals && terminals is null ? new PtyTerminalService("/bin/sh") : null;
        var server = loopback = new LoopbackServer(pty, State);
        var hosted = pty is null ? null : new E2eTerminals(pty);
        pluginRuntime = new PluginRuntime(new()
        {
            StateDirectory = profile.DirectoryPath,
            State = State,
            PublicBaseUrl = () => server.BaseUrl,
            Terminals = hosted?.HostService,
            Builtins = hostPlugins ?? Tereditor.Host.Core.Plugins.BuiltinPlugins.All,
            Isolation = isolation
        });
        loopback.Plugins = pluginRuntime;
        pluginRuntime.Start();
        var allowsExternalFile = (Func<string, string, bool>)pluginRuntime.AllowsExternalFile;
        // The app's embedded host is reached through its local adapter, which keeps Core off the dispatcher; checks of that opt in.
        IProjectServices Services() => embedded ? new LocalProjectAdapter(new ProjectServices(root, State, allowsExternalFile, pluginRuntime.RepoHostFor, isReadOnlyExternalFile: pluginRuntime.IsReadOnlyExternalFile)) : new ProjectServices(root, State, allowsExternalFile, pluginRuntime.RepoHostFor, isReadOnlyExternalFile: pluginRuntime.IsReadOnlyExternalFile);
        IProjectServices Ruled() => wrap?.Invoke(Services()) ?? Services();
        Host = new(Ruled());
        prepare?.Invoke(Host);
        ownsTerminals = terminals is null;
        Terminals = terminals ?? hosted ?? E2eTerminals.ForProfile(profile.DirectoryPath);
        State.Terminals = Terminals.HostService;
        IHostStateService service = new LocalStateAdapter(State);
        var first = true;
        Workbench = new(profile, new SharedState(state?.Invoke(service) ?? service, profile.Data.Preferences, State.Current), Terminals.Factory, false,
            () => { if (!first) return new E2eHost(Services()); first = false; return Host; },
            plugins?.Invoke(new LocalPluginAdapter(pluginRuntime)) ?? new LocalPluginAdapter(pluginRuntime), Terminals.Catalog, uiPlugins)
        {
            // A workspace's own session is wrapped as the first is and obeys the rules a check sets on Host.
            WindowSessions = () => new E2eHost(Ruled(), Host),
            Listener = serving ? new HostListener(root, State, Terminals.HostService, pluginRuntime) : null,
            // As the host's seam: an external plugin's UI half opens on the in-process host only when a check asks for it, its frames
            // as tiles unless the check asks for shared memory, as the app's own host uses.
            IsolatedPlugins = isolation is null ? null : async (entry, client, ended, token) =>
                await Tereditor.Plugins.Isolation.UI.RemotePluginUIModule.OpenAsync(sharedFrames ? pluginRuntime.Local : pluginRuntime, entry.Id, client, ended,
                    Tereditor.UI.Plugins.RemoteSurface.For(entry), Tereditor.UI.Plugins.RemoteSurface.ThemeJson, token),
            PlaygroundGuide = playground,
            Notifier = notifier,
            NotificationWindow = TimeSpan.FromMilliseconds(150)
        };
        Window = latest = Workbench.Open(profile.Data.Windows[0], startPath ?? root);
        Window.Width = 1352; Window.Height = 848;
        Window.Show();
        if (startPath is not null) return;
        Until(() => Window.WorkspaceMounted);
        if (openFiles) ShowTool("files");
    }

    /// <summary>
    /// Blueprint and Review are off by default; checks use both, so a host without a stored choice for them turns them on explicitly, and a stored choice (a check that disabled one first) is kept. Checks that
    /// open a workbench window on their own profile call it for that profile's state.
    /// </summary>
    internal static void EnableOptionalPlugins(IHostStateService state) => Task.Run(async () =>
    {
        var stored = (await state.GetStateAsync()).PluginSettings;
        var changes = ((string[])["blueprint", "review"]).Where(id => !stored.ContainsKey(id)).Select(id => HostStateChange.PluginEnabled(id, true)).ToList();
        if (changes.Count > 0) await state.ChangeAsync(changes);
    }).GetAwaiter().GetResult();

    /// <summary>The change that turns Developer Mode on, which an external plugin needs to run.</summary>
    internal static HostStateChange DeveloperMode { get; } = HostStateChange.Setting("developer-mode", "true");

    internal static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static WorkbenchWindow? latest;

    internal static void Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? waitingFor = null)
    {
        // A liveness bound, not an assertion: workspace flows start a dozen Git processes, which a loaded machine stretches past ten seconds.
        var deadline = Awake.Now.AddSeconds(30);
        while (!Met())
        {
            if (Awake.Now >= deadline) throw new InvalidOperationException($"E2E condition timed out waiting for: {waitingFor}\n{Pressure()}\n{Describe()}");
            Pump();
        }

        // The caller goes on after the queued jobs have run, so the condition must hold then. One of them may undo what
        // the first look saw; that is more waiting, not a timeout.
        bool Met()
        {
            if (!condition()) return false;
            Dispatcher.UIThread.RunJobs();
            return condition();
        }
    }

    /// <summary>The process's thread pool and the host calls still pending, which tell a starved or stalled host from a slow one.</summary>
    private static string Pressure()
    {
        ThreadPool.GetAvailableThreads(out var workers, out _);
        ThreadPool.GetMaxThreads(out var maxWorkers, out _);
        return $"thread pool: {ThreadPool.ThreadCount} threads, {maxWorkers - workers} busy, {ThreadPool.PendingWorkItemCount} queued, {ThreadPool.CompletedWorkItemCount} completed; "
            + $"pending host calls: [{string.Join(", ", RpcChannel.PendingCalls())}]";
    }

    /// <summary>What a timed-out wait leaves behind: the focused tabs and the visible named controls of the latest window, for CI logs.</summary>
    private static string Describe()
    {
        try
        {
            var window = latest;
            if (window is null) return "(no window)";
            var lines = new List<string> { $"window {window.Bounds.Width:0}x{window.Bounds.Height:0}, center {window.Layout.View.FocusedCenter}" };
            foreach (var tab in window.Layout.Tabs(window.Layout.View.FocusedCenter)) lines.Add($"tab {tab.Kind} {tab.Path}");
            var selected = window.Layout.Selected(window.Layout.View.FocusedCenter);
            lines.Add($"selected {selected?.Kind} {selected?.Path}");
            lines.Add("diff tabs " + string.Join(", ", window.Layout.State.Workspaces[window.WorkspaceRoot].Documents.Values.SelectMany(tabs => tabs).Where(tab => tab.Kind == "diff").Select(tab => tab.Path)));
            foreach (var control in window.GetLogicalDescendants().OfType<Control>().Where(item => !string.IsNullOrEmpty(item.Name)))
                lines.Add($"control {control.GetType().Name} {control.Name} visible={control.IsEffectivelyVisible} size={control.Bounds.Width:0}x{control.Bounds.Height:0}"
                    + (control is TextBlock { Text: { Length: > 0 } text } ? $" text='{text}'" : ""));
            return string.Join('\n', lines);
        }
        catch (Exception error) { return "(describe failed: " + error.Message + ")"; }
    }

    internal static void Settle(int milliseconds = 300)
    {
        var deadline = Awake.Now.AddMilliseconds(milliseconds);
        while (Awake.Now < deadline) Pump();
    }

    private static void Pump()
    {
        using var stop = new CancellationTokenSource(10);
        Dispatcher.UIThread.MainLoop(stop.Token);
    }

    internal T Find<T>(string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs(); Window.UpdateLayout();
        return Window.GetLogicalDescendants().OfType<T>().Single(item => item.Name == name);
    }

    /// <summary>Shows a side tool through its rail entry; the entry already pressed would fold its pane instead, so it is left alone.</summary>
    internal void ShowTool(string id)
    {
        // Changes is Files' Changed mode; All is chosen explicitly when Files itself is asked for.
        if (id is "changes" or "files")
        {
            ShowTool("tool:files");
            var mode = id == "changes" ? "FilesModeChanged" : "FilesModeAll";
            Until(() => Window.GetLogicalDescendants().OfType<ToggleButton>().Any(button => button.Name == mode && button.IsEffectivelyVisible));
            var toggle = Window.GetLogicalDescendants().OfType<ToggleButton>().First(button => button.Name == mode && button.IsEffectivelyVisible);
            if (toggle.IsChecked != true) Click(toggle);
            Until(() => Window.FilesShowChanged == (id == "changes"));
            return;
        }
        if (id == "tool:files") id = "files";
        // Settle first, as a fresh click does: a restore still landing may select the tool meanwhile.
        Window.MouseMove(new Point(Window.Bounds.Width - 2, Window.Bounds.Height - 2));
        Settle(550);
        // On a loaded machine the rail can still be mounting after the settle.
        var name = "Tab_" + id.Replace(':', '_');
        var deadline = Awake.Now.AddSeconds(10);
        while (Awake.Now < deadline && !Window.GetLogicalDescendants().OfType<Button>().Any(item => item.Name == name)) Pump();
        var entry = Find<ToggleButton>(name);
        if (entry.IsChecked != true) Click(entry, freshGesture: false);
    }

    internal Button Tab(string path) => Find<Button>("Tab_" + (path.EndsWith(".txt", StringComparison.Ordinal) ? "file_" : "markdown_") + path.Replace('/', '_'));

    internal Control FileRow(string path)
    {
        // A window whose right pane still shows another tool opens Files first, as a user does.
        bool Tree() => Window.GetLogicalDescendants().OfType<DrawnTree>().Any(item => item.Name == "FilesTree");
        Until(() => Tree() || Window.GetLogicalDescendants().OfType<ToggleButton>().Any(item => item is { Name: "Tab_files", IsChecked: false }));
        if (!Tree()) ShowTool("files");
        Until(Tree);
        var tree = Find<DrawnTree>("FilesTree");
        Until(() => tree.Items.Count > 0);
        return TreeRow(tree, path);
    }

    internal static DrawnTreeLabel TreeRow(DrawnTree tree, string path)
    {
        var entry = tree.Rows.Single(item => item.Id == path);
        tree.ScrollIntoView(entry);
        tree.UpdateLayout();
        Until(() => tree.GetVisualDescendants().OfType<DrawnTreeLabel>().Any(label => ReferenceEquals(label.Entry, entry)));
        return tree.GetVisualDescendants().OfType<DrawnTreeLabel>().Single(label => ReferenceEquals(label.Entry, entry));
    }

    internal void ExpandFolder(string path)
    {
        var tree = Find<DrawnTree>("FilesTree");
        var node = tree.Rows.Single(item => item.Id == path);
        Click(TreeRow(tree, path));
        Until(() => node.Expanded && node.Children.All(item => item.Tag is ProjectFile));
    }

    /// <summary>
    /// Waits until no dialog is open and the dim behind it is gone. A dialog dims the workbench when it opens and lifts the dim when its
    /// window has closed, which lands after the code that closed it has moved on; a click made in between hits the full-window scrim.
    /// A terminal's close confirmation, which appears after the busy check of a terminal a check just closed, is answered with
    /// <paramref name="confirmButton"/> when one is named.
    /// </summary>
    internal void UntilDialogsGone(string? confirmButton = null) => Until(() =>
    {
        ConfirmDialog(confirmButton);
        return Tereditor.Plugins.UI.Kit.DialogWindow.On(Window).Count == 0 && !Find<Grid>("WorkbenchRoot").Children.OfType<Border>().Any(border => ReferenceEquals(border.Background, Ui.Overlay));
    });

    /// <summary>Presses the named button of an open dialog, if one is showing it.</summary>
    internal void ConfirmDialog(string? confirmButton)
    {
        if (confirmButton is not null && Tereditor.Plugins.UI.Kit.DialogWindow.On(Window).OfType<Window>().SelectMany(dialog => dialog.GetLogicalDescendants().OfType<Button>())
                .FirstOrDefault(button => button.Name == confirmButton && button.IsEffectivelyVisible) is { } confirm)
            Click(confirm, freshGesture: false);
    }

    /// <summary>Opens Settings the way the user does: the header's gear, or the rail header's menu where the window has no gear.</summary>
    internal void OpenSettings()
    {
        if (Find<Button>("SettingsButton").IsEffectivelyVisible) { Click(Find<Button>("SettingsButton")); return; }
        // The rail header's context menu is the View menu, which lists Settings.
        Find<StackPanel>("RailHeader").RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent });
        Until(() => Window.ViewMenu.IsOpen);
        var item = Window.ViewMenu.Items.OfType<MenuItem>().Single(entry => entry.Name == "SettingsMenu");
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Window.ViewMenu.Close();
    }

    internal Control Click(Control control, bool twice = false, bool freshGesture = true, MouseButton mouseButton = MouseButton.Left)
    {
        var name = control.Name;
        var tag = control.Tag;
        var row = control.GetLogicalAncestors().OfType<Control>().FirstOrDefault(item => item.Name is not null && item.Tag is string);
        var rowName = row?.Name;
        var rowTag = row?.Tag;
        var owner = control.GetLogicalAncestors().OfType<Control>().FirstOrDefault(item => item.Name?.StartsWith("DockTab_", StringComparison.Ordinal) == true)?.Name;
        var filePath = control is DrawnTreeLabel { Entry.Tag: ProjectFile file } ? file.Path :
            control.GetLogicalAncestors().OfType<TreeViewItem>().Select(item => item.Tag).OfType<ProjectFile>().FirstOrDefault()?.Path;
        if (freshGesture)
        {
            Window.MouseMove(new Point(Window.Bounds.Width - 2, Window.Bounds.Height - 2));
            Settle(550);
        }
        TopLevel input;
        Point point;
        while (true)
        {
            if (TopLevel.GetTopLevel(control) is null)
            {
                if (name is not null && rowName is not null)
                {
                    var currentRow = Window.GetLogicalDescendants().OfType<Control>().Single(item => item.Name == rowName && Equals(item.Tag, rowTag));
                    control = currentRow.GetLogicalDescendants().OfType<Control>().Single(item => item.Name == name && (tag is null || Equals(item.Tag, tag)));
                }
                else if (name is not null && owner is not null) control = Find<Control>(owner).GetLogicalDescendants().OfType<Control>().Single(item => item.Name == name);
                else if (name is not null && tag is not null)
                {
                    Dispatcher.UIThread.RunJobs(); Window.UpdateLayout();
                    control = Window.GetLogicalDescendants().OfType<Control>().Single(item => item.Name == name && Equals(item.Tag, tag));
                }
                else if (name is not null) control = Find<Control>(name);
                else if (filePath is not null) control = FileRow(filePath);
            }
            Window.UpdateLayout();
            control.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            TopLevel.GetTopLevel(control)!.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            input = TopLevel.GetTopLevel(control)!;
            var targetX = control is DrawnTreeLabel label ? label.Entry.Depth * 12 + 52 : 24;
            point = control.TranslatePoint(new Point(Math.Min(targetX, control.Bounds.Width / 2), control.Bounds.Height / 2), input)!.Value;
            Require(control.Bounds.Width > 0 && control.Bounds.Height > 0, "E2E input target is not arranged.");
            input.MouseMove(point);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            // A deferred refresh (a tab strip rebuilt by a preview settle timer) can replace the target while the pointer moves onto it; aim at its successor.
            if (TopLevel.GetTopLevel(control) is not null) break;
        }
        var hit = input.InputHitTest(point) as Control;
        Require(hit is not null && (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control)),
            $"E2E target {control.Name ?? control.GetType().Name} ({control.Bounds}) is occluded at {point} by {hit?.GetType().Name}/{hit?.Name} ({hit?.Bounds}, classes {hit?.Classes}, background {(hit as Border)?.Background}/{(hit as Border)?.Background == Ui.Overlay}, z {hit?.ZIndex}, row span {(hit is null ? 0 : Grid.GetRowSpan(hit))}, owned windows {string.Join("|", Tereditor.Plugins.UI.Kit.DialogWindow.On(Window).Select(owned => owned.GetType().Name + "/" + owned.Title + "/" + owned.Tag))}, in {hit?.Parent?.GetType().Name}/{(hit?.Parent as Control)?.Name}); ancestors: {string.Join(",", hit?.GetVisualAncestors().OfType<Control>().Select(item => item.GetType().Name + "/" + item.Name) ?? [])}.");
        if (twice)
        {
            // Avalonia counts a double click from the timestamps of the raw presses, and the first release runs the tab or row's whole open
            // on the UI thread, which a loaded runner can stretch past the double-tap time. The headless helpers stamp each event from the
            // wall clock, so the four raw events are stamped here instead, one millisecond apart: a double click is then one by construction,
            // whatever the first click's handlers cost, and the product's DoubleTapped path runs as for a real double click.
            var first = HeadlessTimestamp(input);
            for (var click = 0; click < 2; click++)
            {
                RawPointer(input, point, mouseButton, press: true, first + (ulong)(click * 2));
                RawPointer(input, point, mouseButton, press: false, first + (ulong)(click * 2 + 1));
            }
        }
        else
        {
            // A RepeatButton (stepper, scrollbar arrow, slider track) clicks on press and keeps clicking from a wall-clock timer while it
            // stays pressed, so a slow runner between the press and release would step it more than once. The repeat is switched off for
            // the gesture (only the press's own click remains) and restored after.
            var repeats = RepeatButtonsAt(hit!, control).Select(button => (button, button.Delay)).ToArray();
            foreach (var (button, _) in repeats) button.Delay = int.MaxValue;
            try
            {
                input.MouseDown(point, mouseButton);
                input.MouseUp(point, mouseButton);
            }
            finally { foreach (var (button, delay) in repeats) button.Delay = delay; }
        }
        Dispatcher.UIThread.RunJobs();
        return control;
    }

    /// <summary>
    /// One click whose raw press and release carry the given timestamps. A check that does work between the two clicks of a double
    /// click stamps them itself (first at <see cref="HeadlessTimestamp"/>, the second two milliseconds on), so a loaded runner cannot
    /// stretch the pair past the double-tap time.
    /// </summary>
    internal static void StampedClick(TopLevel input, Point point, ulong pressed, MouseButton button = MouseButton.Left)
    {
        RawPointer(input, point, button, press: true, pressed);
        RawPointer(input, point, button, press: false, pressed + 1);
        Dispatcher.UIThread.RunJobs();
    }

    internal static ulong HeadlessTimestamp(TopLevel input) => (ulong)HeadlessMember(input.PlatformImpl!, "Timestamp")!;

    static object? HeadlessMember(object impl, string name) =>
        impl.GetType().GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(impl);

    /// <summary>Sends one raw mouse button event as the headless window's own helpers do, but with an explicit timestamp.</summary>
    static void RawPointer(TopLevel input, Point point, MouseButton button, bool press, ulong timestamp)
    {
        var impl = input.PlatformImpl!;
        var device = (IInputDevice)HeadlessMember(impl, "MouseDevice")!;
        var raiseInput = (Action<RawInputEventArgs>)HeadlessMember(impl, "Input")!;
        var (down, up, flag) = button switch
        {
            MouseButton.Right => (RawPointerEventType.RightButtonDown, RawPointerEventType.RightButtonUp, RawInputModifiers.RightMouseButton),
            MouseButton.Middle => (RawPointerEventType.MiddleButtonDown, RawPointerEventType.MiddleButtonUp, RawInputModifiers.MiddleMouseButton),
            _ => (RawPointerEventType.LeftButtonDown, RawPointerEventType.LeftButtonUp, RawInputModifiers.LeftMouseButton),
        };
        // The constructor is private API, absent from Avalonia's reference assembly: it is reached by reflection.
        raiseInput((RawInputEventArgs)Activator.CreateInstance(typeof(RawInputEventArgs).Assembly.GetType("Avalonia.Input.Raw.RawPointerEventArgs")!,
            device, timestamp, HeadlessMember(impl, "InputRoot"), press ? down : up, point, press ? flag : RawInputModifiers.None)!);
    }

    static IEnumerable<RepeatButton> RepeatButtonsAt(Control hit, Control target) =>
        hit.GetSelfAndVisualAncestors().Concat(target.GetSelfAndVisualAncestors()).OfType<RepeatButton>().Distinct();

    internal void ContextAction(Control control, string title)
    {
        control = Click(control, mouseButton: MouseButton.Right);
        var menu = control.ContextMenu!;
        Until(() => menu.IsOpen);
        var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, title));
        Require(item.IsEnabled, "E2E menu action is disabled: " + title);
        TopLevel.GetTopLevel(item)!.UpdateLayout();
        Click(item, freshGesture: false);
    }

    internal MenuItem SplitItem(Control control, string title)
    {
        var menu = control.ContextMenu!;
        var split = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Split"));
        return split.Items.OfType<MenuItem>().Single(item => item.Header is string header && header.StartsWith(title, StringComparison.Ordinal));
    }

    internal void SplitAction(Control control, string title)
    {
        control = Click(control, mouseButton: MouseButton.Right);
        Until(() => control.ContextMenu!.IsOpen);
        var item = SplitItem(control, title);
        Require(item.IsEnabled, "E2E split action is disabled: " + title);
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        control.ContextMenu!.Close();
    }

    internal void Open(string path, bool keep = false)
    {
        Click(FileRow(path), keep);
        Until(() => Tabs.Any(tab => tab.Path == path && (!keep || !tab.Preview)) && Window.Layout.Selected(Center)?.Path == path);
    }

    // Closing detaches the windows' terminals; an app that shares its terminals with a later window keeps them.
    public void Dispose()
    {
        if (!peer)
        {
            // A window asks before it closes on a working agent or unsaved edits. Nobody answers a finished check, so the
            // window would stay open behind the question, rendering for the rest of the process.
            Workbench.ExitConfirmed = true;
            foreach (var other in Workbench.Windows.Where(window => window != Window).ToArray()) other.Close();
        }
        Window.Close();
        if (peer) return;
        // The workbench owns the state, terminal and plugin watches; they must end before the channels they read from.
        if (remoteState is not null) Workbench.Dispose();
        remoteState?.Dispose();
        remotePlugins?.Dispose();
        lock (remoteSessions) foreach (var session in remoteSessions) session.Dispose();
        // As the app's exit does: plugins first, then the loopback server, then the host's language service and its timers.
        if (pluginRuntime is not null || loopback is not null || State is not null)
            Task.Run(async () =>
            {
                if (Workbench.Listener is { } listener) await listener.DisposeAsync();
                if (pluginRuntime is not null) await pluginRuntime.DisposeAsync();
                if (loopback is not null) await loopback.DisposeAsync();
                if (State is not null) await State.StopLanguagesAsync();
            }).GetAwaiter().GetResult();
        if (ownsTerminals) Terminals.Quit();
        // Checks share one headless PTY host, which outlives this store: subscribed to it, the store would keep this
        // workbench and its windows alive for the rest of the process, and every later theme change would walk them.
        if (State is not null) State.Terminals = null;
        if (latest == Window) latest = null;
    }
}

/// <summary>
/// A project session with the rules a check sets. The sessions a window opens for its workspaces take <paramref name="shared"/>,
/// so a rule set on the first session holds on all of them.
/// </summary>
internal sealed class E2eHost(IProjectServices inner, E2eHost? shared = null) : IProjectServices
{
    private E2eHost Rules => shared ?? this;
    /// <summary>A slow status read: every branch status waits this long first.</summary>
    internal TimeSpan StatusDelay { get; set; }
    /// <summary>When set, every branch status read answers this (checks drive the Remote block's content variants with it).</summary>
    internal Func<BranchStatus?, BranchStatus?>? StatusMap { get; set; }
    public async ValueTask<BranchStatus?> GetBranchStatusAsync(bool fresh, CancellationToken cancellationToken = default)
    {
        if (Rules.StatusDelay > TimeSpan.Zero) await Task.Delay(Rules.StatusDelay, cancellationToken);
        var status = await inner.GetBranchStatusAsync(fresh, cancellationToken);
        if (Rules.StatusMap is not null) status = Rules.StatusMap(status);
        return status is null || Rules.Review is null ? status : status with { Review = Rules.Review(status.Review) };
    }
    public ValueTask<BranchActionResult> ApplyBranchActionAsync(BranchAction action, CancellationToken cancellationToken = default) => inner.ApplyBranchActionAsync(action, cancellationToken);
    internal Func<LanguageRequest, LanguageResult?>? LanguageReply { get; set; }
    public ValueTask<LanguageResult> LanguageAsync(LanguageRequest request, CancellationToken cancellationToken = default) =>
        Rules.LanguageReply?.Invoke(request) is { } result ? ValueTask.FromResult(result) : inner.LanguageAsync(request, cancellationToken);
    internal Func<LanguageTermsRequest, LanguageTermsResult?>? TermsReply { get; set; }
    /// <summary>Awaited before every terms read answers, so a check can hold a read open or let it fail.</summary>
    internal Func<LanguageTermsRequest, CancellationToken, Task>? TermsBefore { get; set; }
    public async ValueTask<LanguageTermsResult> LanguageTermsAsync(LanguageTermsRequest request, CancellationToken cancellationToken = default)
    {
        if (Rules.TermsBefore is { } before) await before(request, cancellationToken);
        return Rules.TermsReply?.Invoke(request) is { } result ? result : await inner.LanguageTermsAsync(request, cancellationToken);
    }
    private TaskCompletionSource? watchGate;
    internal TaskCompletionSource HoldWatch() => watchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private System.Threading.Channels.Channel<WorkspaceFileChanges>? watchFeed;
    /// <summary>From now on the watcher reports only the batches a check writes here, never the real file system's.</summary>
    internal System.Threading.Channels.ChannelWriter<WorkspaceFileChanges> FeedWatch() =>
        (watchFeed = System.Threading.Channels.Channel.CreateUnbounded<WorkspaceFileChanges>()).Writer;
    public async IAsyncEnumerable<WorkspaceFileChanges> WatchFilesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Rules.watchFeed is { } feed)
        {
            await foreach (var batch in feed.Reader.ReadAllAsync(cancellationToken)) yield return batch;
            yield break;
        }
        var gate = Rules.watchGate; Rules.watchGate = null;
        if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
        await foreach (var changes in inner.WatchFilesAsync(cancellationToken)) yield return changes;
    }
    private readonly Dictionary<string, TaskCompletionSource> gates = [];
    private TaskCompletionSource? openGate;
    internal TaskCompletionSource HoldOpen() => openGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? gitGate;
    internal TaskCompletionSource HoldGit() => gitGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Dictionary<string, int> Reads { get; } = [];
    internal TaskCompletionSource Hold(string path)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Rules.gates.Add(path, gate); return gate;
    }
    /// <summary>When it answers a path, the read completes at once with that answer, as a viewer that reads nothing does.</summary>
    internal Func<string, FileDocument?>? ReadAnswer { get; set; }
    public async ValueTask<FileDocument> ReadFileAsync(string path, CancellationToken ct = default)
    {
        Rules.Reads[path] = Rules.Reads.GetValueOrDefault(path) + 1;
        if (Rules.ReadAnswer?.Invoke(path) is { } answer) return answer;
        Rules.gates.Remove(path, out var gate);
        var document = await inner.ReadFileAsync(path, ct);
        if (gate is not null)
        {
            Interlocked.Increment(ref Rules.heldReads);
            await gate.Task.WaitAsync(ct);
        }
        return document;
    }
    private int heldReads;
    /// <summary>Reads that have read the file and now wait at a <see cref="Hold"/> gate (or waited there).</summary>
    internal int HeldReads => Volatile.Read(ref Rules.heldReads);
    public ValueTask<IReadOnlyList<string>> ImportFilesAsync(FileTransferRequest request, CancellationToken cancellationToken = default) => inner.ImportFilesAsync(request, cancellationToken);
    public ValueTask<string> SavePromptImageAsync(byte[] data, CancellationToken cancellationToken = default) => inner.SavePromptImageAsync(data, cancellationToken);
    private TaskCompletionSource? saveGate;
    private int savesWritten;
    /// <summary>The next save writes the file, then holds its acknowledgement until the gate opens, as a slow remote host would.</summary>
    internal TaskCompletionSource HoldSaveAck() => Rules.saveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Saves the host has carried out, acknowledged or not.</summary>
    internal int SavesWritten => Volatile.Read(ref Rules.savesWritten);
    public async ValueTask SaveFileAsync(FileSaveRequest request, CancellationToken ct = default)
    {
        var gate = Rules.saveGate; Rules.saveGate = null;
        try { await inner.SaveFileAsync(request, ct); }
        finally { Interlocked.Increment(ref Rules.savesWritten); }
        if (gate is not null) await gate.Task.WaitAsync(ct);
    }
    public async ValueTask<WorkspaceInfo> OpenProjectAsync(string path, CancellationToken ct = default)
    {
        var gate = Rules.openGate; Rules.openGate = null;
        var workspace = await inner.OpenProjectAsync(path, ct);
        if (gate is not null) await gate.Task.WaitAsync(ct);
        return workspace;
    }
    public ValueTask<IReadOnlyList<ProjectFile>> ListFilesAsync(string path, CancellationToken ct = default) => inner.ListFilesAsync(path, ct);
    public ValueTask<ProjectPathKind> InspectProjectPathAsync(string path, CancellationToken ct = default) => inner.InspectProjectPathAsync(path, ct);
    public ValueTask<HostDirectoryListing> ListHostDirectoryAsync(string path, CancellationToken ct = default) => inner.ListHostDirectoryAsync(path, ct);
    public ValueTask PrewarmWorkspaceAsync(string path, CancellationToken ct = default) => inner.PrewarmWorkspaceAsync(path, ct);
    public ValueTask<SearchHits> SearchAsync(string query, string folder = "", CancellationToken ct = default) => inner.SearchAsync(query, folder, ct);
    /// <summary>While set, a Go to file query waits on the gate this returns for it (checks reply out of order with it).</summary>
    internal Func<string, Task?>? FindGate { get; set; }
    /// <summary>The Go to file queries held at their gate, in order.</summary>
    internal List<string> FindHeld { get; } = [];
    public async ValueTask<SearchHits> FindFilesAsync(string query, CancellationToken ct = default)
    {
        if (Rules.FindGate?.Invoke(query) is not { } gate) return await inner.FindFilesAsync(query, ct);
        // A held query ignores cancellation, so a superseded one still answers late, as a slow remote host would.
        var found = await inner.FindFilesAsync(query, CancellationToken.None);
        lock (Rules.FindHeld) Rules.FindHeld.Add(query);
        await gate;
        return found;
    }
    public ValueTask<IReadOnlyList<GitCommit>> ListCommitsAsync(string comparison, CancellationToken ct = default) => inner.ListCommitsAsync(comparison, ct);
    public ValueTask<GitCommit?> GetCommitAsync(string sha, CancellationToken ct = default) => inner.GetCommitAsync(sha, ct);
    public ValueTask<string> CreateProjectAsync(string parentPath, string name, CancellationToken ct = default) => inner.CreateProjectAsync(parentPath, name, ct);
    public ValueTask<string> CloneProjectAsync(string url, string parentPath, string name, int? depth = null, CancellationToken ct = default) => inner.CloneProjectAsync(url, parentPath, name, depth, ct);
    public async ValueTask<GitSnapshot> GetGitAsync(string comparison = "", CancellationToken ct = default, string scope = "all")
    {
        var gate = Rules.gitGate;
        var snapshot = await inner.GetGitAsync(comparison, ct, scope);
        if (gate is not null) await gate.Task.WaitAsync(ct);
        if (ReferenceEquals(Rules.gitGate, gate)) Rules.gitGate = null;
        return snapshot;
    }
    public ValueTask<string> GetDiffAsync(string path, string scope, string comparison = "", CancellationToken ct = default) => inner.GetDiffAsync(path, scope, comparison, ct);
    public ValueTask<DiffSides> GetDiffSidesAsync(string path, string scope, string comparison = "", CancellationToken ct = default) => inner.GetDiffSidesAsync(path, scope, comparison, ct);
    public ValueTask<ContentBytes> ReadContentBytesAsync(string path, string? revision, CancellationToken ct = default) => inner.ReadContentBytesAsync(path, revision, ct);
    /// <summary>Runs once the client has read what it will revert, so a check can move the file under it.</summary>
    internal Action? BeforeRevert { get; set; }
    public ValueTask<ChangeReceipt> RevertChangeAsync(string path, string scope, string comparison, RevertTarget target, ChangeExpectation expect, CancellationToken ct = default)
    {
        Rules.BeforeRevert?.Invoke();
        return inner.RevertChangeAsync(path, scope, comparison, target, expect, ct);
    }
    public ValueTask<ChangeReceipt> UndoChangeAsync(string receiptId, string? expectModifiedHash, CancellationToken ct = default) => inner.UndoChangeAsync(receiptId, expectModifiedHash, ct);
    private TaskCompletionSource? actionGate;
    internal bool GitActionPending { get; private set; }
    internal TaskCompletionSource HoldGitAction() => actionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask<GitSnapshot> ApplyGitActionAsync(GitAction action, CancellationToken ct = default)
    {
        await WaitForActionAsync(ct);
        return await inner.ApplyGitActionAsync(action, ct);
    }
    private async Task WaitForActionAsync(CancellationToken ct)
    {
        var gate = Rules.actionGate; Rules.actionGate = null;
        if (gate is not null)
        {
            Rules.GitActionPending = true;
            try { await gate.Task.WaitAsync(ct); }
            finally { Rules.GitActionPending = false; }
        }
    }
    public ValueTask<BranchCatalog> ListBranchesAsync(bool fetchDefault, CancellationToken ct = default) => inner.ListBranchesAsync(fetchDefault, ct);
    public ValueTask<IReadOnlyList<Submodule>> ListSubmodulesAsync(CancellationToken ct = default) => inner.ListSubmodulesAsync(ct);
    public ValueTask ApplySubmoduleActionAsync(SubmoduleAction action, CancellationToken ct = default) => inner.ApplySubmoduleActionAsync(action, ct);
    public ValueTask<DiffStats?> GetDiffStatsAsync(string workspacePath, CancellationToken ct = default) => inner.GetDiffStatsAsync(workspacePath, ct);
    public ValueTask<TereditorDirectoryStatus> GetTereditorDirectoryAsync(CancellationToken ct = default) => inner.GetTereditorDirectoryAsync(ct);
    public ValueTask<TereditorDirectoryStatus> ExcludeTereditorDirectoryAsync(CancellationToken ct = default) => inner.ExcludeTereditorDirectoryAsync(ct);
    /// <summary>Rewrites the branch status' pull request, for states a fixture origin cannot produce.</summary>
    internal Func<PullRequest?, PullRequest?>? Review { get; set; }
    public ValueTask<PrDraft> PreviewPrAsync(CancellationToken ct = default) => inner.PreviewPrAsync(ct);
    public ValueTask<PrResult> OpenPrAsync(PrRequest request, CancellationToken ct = default) => inner.OpenPrAsync(request, ct);
    public ValueTask<IReadOnlyList<EditorInfo>> ListEditorsAsync(CancellationToken ct = default) => inner.ListEditorsAsync(ct);
    /// <summary>When set, a reveal is handed here instead of the host, so no check starts a file manager.</summary>
    internal Action<FileAction>? Revealing { get; set; }
    public ValueTask ApplyFileActionAsync(FileAction action, CancellationToken ct = default)
    {
        if (action.Kind != "reveal" || Rules.Revealing is not { } fake) return inner.ApplyFileActionAsync(action, ct);
        fake(action);
        return default;
    }
    public ValueTask OpenInEditorAsync(string editorId, string worktreePath, CancellationToken ct = default) => inner.OpenInEditorAsync(editorId, worktreePath, ct);
    /// <summary>Runs as a listing of a project's workspaces reaches the host, off the dispatcher.</summary>
    internal Action<string>? Listing { get; set; }
    public ValueTask<WorkspaceCatalog> ListWorkspacesAsync(string projectRoot, CancellationToken ct = default)
    {
        Rules.Listing?.Invoke(projectRoot);
        return inner.ListWorkspacesAsync(projectRoot, ct);
    }
    public async ValueTask<WorkspaceRecord?> ApplyWorkspaceActionAsync(WorkspaceAction action, CancellationToken ct = default)
    {
        await WaitForActionAsync(ct);
        return await inner.ApplyWorkspaceActionAsync(action, ct);
    }
}