using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit.Editor;
using Tereditor.UI.Notifications;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>
/// The app-owned composition every window shares: one host (its shared-state subscription and a
/// factory for per-window project sessions), the terminal factory, the host's terminal catalog and the
/// profile. Each window keeps its own layout in its <see cref="WindowProfile"/>.
/// </summary>
public sealed class Workbench : IDisposable
{
    private readonly Func<IProjectServices>? sessions;
    private readonly List<WorkbenchWindow> windows = [];
    private readonly Dictionary<string, int> workspaceRevisions = [];
    private readonly Dictionary<string, int> gitRevisions = [];
    private readonly Dictionary<(string Workspace, string Path), int> fileRevisions = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<bool> terminalCatalogStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorkbenchWindow? activeWindow;
    private AttentionNotifications? attention;
    // When each terminal's agent last asked for the user, so its program's own notification or bell does not repeat it.
    private readonly Dictionary<(string Workspace, string Tab), DateTime> agentAttention = [];
    private static readonly TimeSpan AgentDedupe = TimeSpan.FromSeconds(5);
    private int highlightingVersion;
    private bool disposed;

    /// <summary>
    /// Without a <paramref name="terminalTabs"/> catalog, terminal tabs are shared by this workbench's windows only; without
    /// <paramref name="pluginModules"/>, the builtin plugins' UI halves are the ones composed.
    /// </summary>
    public Workbench(ProfileStore profile, SharedState state, Terminal.TerminalFactory terminals, bool remote, Func<IProjectServices>? sessions, IPluginService? plugins = null,
        ITerminalCatalogService? terminalTabs = null, IReadOnlyList<(PluginManifest, Func<PluginUIModule>)>? pluginModules = null)
    {
        Commands = new AppCommands(this);
        Profile = profile; State = state; Terminals = terminals; Remote = remote; this.sessions = sessions; Plugins = plugins;
        TerminalTabs = terminalTabs ?? new Host.Core.MemoryTerminalCatalog();
        _ = Task.Run(WatchTerminalsAsync);
        _ = Task.Run(WatchSignalsAsync);
        PluginLoader = new(this, pluginModules);
        WorkspaceWatches = new(this, sessions);
        state.Changed += (_, _) => ProjectionChanged?.Invoke();
        state.Changed += HighlightingChanged;
        state.Changed += AgentsChanged;
        AgentsChanged(state.Current, state.Current);
        LoadHighlighting(state.Current.Settings.CustomHighlighting);
        state.Start();
        // The plugins' keymap actions join and leave the live keymap as plugins are enabled and disabled.
        PluginRegistry.Changed += tables => { if ((tables & (PluginTables.KeymapActions | PluginTables.Active | PluginTables.Roster)) != 0) ActiveKeymap.SetPluginActions(PluginRegistry.ActiveKeymapActions()); };
        PluginLoader.Start();
        Tereditor.Scintilla.ScintillaEditor.TextSize = profile.Data.Preferences.CodeFontSize;
        Tereditor.Scintilla.ScintillaEditor.TextSizeChosen += RememberTextSize;
    }

    // A pinch on any editor sizes them all; the size it settles on is this app's to remember.
    private void RememberTextSize()
    {
        Profile.Data.Preferences.CodeFontSize = Tereditor.Scintilla.ScintillaEditor.TextSize;
        Profile.Save();
    }

    public ProfileStore Profile { get; }
    public SharedState State { get; }
    /// <summary>The one owner of quit and close commands for every window.</summary>
    public AppCommands Commands { get; }
    public Terminal.TerminalFactory Terminals { get; }
    /// <summary>The host's terminal catalog: which terminal tabs every window of every client shows.</summary>
    public ITerminalCatalogService TerminalTabs { get; }
    /// <summary>Whether this host runs shells; a browser tab's own host does not, so no terminal is offered.</summary>
    public bool HasTerminals { get; init; } = true;
    /// <summary>What the top bar's host chip says while connected to a remote host; a browser tab's own host says so.</summary>
    public string HostLabel { get; init; } = "Remote";
    /// <summary>Whether Welcome shows the Playground's first steps: a browser tab's own host, where a person starts from nothing.</summary>
    public bool PlaygroundGuide { get; init; }
    /// <summary>The folder the clone dialog offers while no project is open; empty leaves the field blank.</summary>
    public string CloneFolder { get; init; } = "";
    /// <summary>The latest catalog snapshot; null until the host has answered.</summary>
    public TerminalCatalog? TerminalCatalog { get; private set; }
    /// <summary>Completes with the first snapshot (true), or once the host turns out to keep no catalog (false).</summary>
    internal Task<bool> TerminalCatalogStarted => terminalCatalogStarted.Task;
    /// <summary>Raised on the UI thread when <see cref="TerminalCatalog"/> advances.</summary>
    public event Action? TerminalCatalogChanged;
    /// <summary>The progress and unseen bell of every terminal, as its host reports them.</summary>
    internal Terminal.TerminalSignalBoard Signals { get; } = new();
    public bool Remote { get; }
    /// <summary>A phone-sized screen: windows show their side panels as drawers over the centre.</summary>
    public bool Compact { get; init; }
    /// <summary>A touch screen: what a pointer's hover reveals elsewhere is always shown.</summary>
    public bool Touch { get; init; }
    /// <summary>Leaves this host for the screen that chooses one; set by a client that has such a screen.</summary>
    public Action? ChangeHost { get; init; }
#if !ANDROID && !BROWSER
    /// <summary>
    /// Optional serving for this app's embedded host, shared by every window. Only the app that owns the listener can approve its
    /// browser connections; a workbench connected to a remote host has none.
    /// </summary>
    public Host.Remote.HostListener? Listener
    {
        get;
        init
        {
            field = value;
            if (value is not null) value.ConfirmLocalBrowserConnection = (origin, ct) => Panels.LocalBrowserApprovalFields.Confirm(this, origin, ct);
        }
    }
#endif
    /// <summary>The host's plugin runtime; null for a workbench composed without one.</summary>
    public IPluginService? Plugins { get; }
    /// <summary>The app's plugin runtime and the registry its windows render contributions from.</summary>
    public PluginLoader PluginLoader { get; }
    public PluginRegistry PluginRegistry => PluginLoader.Registry;
    /// <summary>Workspaces plugins asked to keep watched, beside those windows have mounted.</summary>
    internal PluginWorkspaceWatches WorkspaceWatches { get; }
    /// <summary>A host this workbench composed for itself and stops when it is disposed.</summary>
    internal IAsyncDisposable? OwnedHost { get; init; }
    /// <summary>
    /// Opens an external plugin's UI half, which runs in its own process on the host, as a module for this app: null in
    /// <c>App.cs</c>, where an external row the host reports active stays dormant, and set only by the checks until
    /// external plugins are switched on. It gets the roster row, this app's client key, what to call when the session
    /// ends on the host's side (the process ended or was replaced) and a cancellation.
    /// </summary>
    public Func<PluginRosterEntry, string, Action, CancellationToken, Task<PluginUIModule>>? IsolatedPlugins { get; init; }
    /// <summary>The system's notification channel; a workbench without one raises no desktop notifications.</summary>
    public IDesktopNotifier? Notifier { get; init; }
    /// <summary>How long attention requests collect before they are shown as one notification.</summary>
    public TimeSpan NotificationWindow { get; init; } = AttentionNotifications.DefaultWindow;
    /// <summary>Whether the user is in the app: one of its windows, or a dialog of one, is the active window.</summary>
    public bool Focused => windows.Any(window => window.IsActive || window.OwnedWindows.Any(owned => owned.IsActive));
    /// <summary>Qualifies client-local plugin preferences, so two hosts' plugins never share one.</summary>
    public string Endpoint { get; init; } = "local";
    /// <summary>Removes connection credentials before a failure is displayed.</summary>
    public Func<string, string> RedactError { get; init; } = message => message;
    /// <summary>The window plugins act on: the last one activated, else the first open.</summary>
    public WorkbenchWindow? ActiveWindow => activeWindow is { } window && windows.Contains(window) ? window : windows.FirstOrDefault();
    /// <summary>Raised on the UI thread when anything a plugin's host projection reads may have changed.</summary>
    public event Action? ProjectionChanged;
    /// <summary>Raised when a watched file's revision advances.</summary>
    public event Action? RevisionsChanged;
    public IReadOnlyDictionary<string, int> WorkspaceRevisions => new Dictionary<string, int>(workspaceRevisions);
    public IReadOnlyDictionary<string, int> GitRevisions => new Dictionary<string, int>(gitRevisions);
    public IReadOnlyList<WorkbenchWindow> Windows => windows;
    public bool CanOpenWindows => sessions is not null;
    /// <summary>How a window gets the session each of its workspaces keeps: the session factory, unless a check composes its own.</summary>
    internal Func<IProjectServices>? WindowSessions { get => field ?? sessions; init; }
    /// <summary>A further project session of the same host, for looking at a project a window has not opened; the caller disposes it.</summary>
    public IProjectServices? NewSession() => sessions?.Invoke();
    /// <summary>Set while the app quits, so closing windows keep their profile entries for the next launch.</summary>
    public bool ShuttingDown { get; set; }

    /// <summary>Whether a window already offered the first-run guide in this run; only one window ever offers it on its own.</summary>
    internal bool OnboardingOffered { get; set; }
    /// <summary>Whether any window has an agent in the middle of a turn, which quitting would cut off.</summary>
    internal bool AgentInProgress => windows.Any(window => window.AgentInProgress());
    /// <summary>Set while the quit confirmation is on screen, so the other windows a quit closes do not ask again, and once it is answered yes so they close.</summary>
    internal bool AskingToExit, ExitConfirmed;
    public event Action<WorkbenchWindow>? WindowOpened;

    /// <summary>Opens a window for a profile entry, starting at <paramref name="root"/> when given.</summary>
    public WorkbenchWindow Open(WindowProfile slot, string root)
    {
        StartupPhases.Mark("window-create-start");
        var window = new WorkbenchWindow(this, sessions?.Invoke() ?? throw new InvalidOperationException("This workbench cannot open windows."), slot, root);
        StartupPhases.Mark("window-create-end");
        return Attach(window);
    }

    internal WorkbenchWindow Attach(WorkbenchWindow window)
    {
        windows.Add(window);
        activeWindow ??= window;
        window.Activated += (_, _) => { activeWindow = window; ProjectionChanged?.Invoke(); };
        window.Closed += (_, _) =>
        {
            windows.Remove(window);
            if (activeWindow == window) activeWindow = null;
            ProjectionChanged?.Invoke();
            if (!ShuttingDown && windows.Count > 0) Profile.Data.Windows.Remove(window.Slot);
            Profile.Save();
            // A window composed around a session its caller owns (no factory) leaves it to the caller.
            if (sessions is not null) window.DisposeSessions();
            if (windows.Count == 0) Dispose();
        };
        WindowOpened?.Invoke(window);
        return window;
    }

    /// <summary>Opens another window at the Project Home of <paramref name="source"/>'s project, with a fresh frame.</summary>
    public WorkbenchWindow? NewWindow(WorkbenchWindow source)
    {
        if (!CanOpenWindows) return null;
        var project = source.ProjectRoot;
        var slot = new WindowProfile { LastProject = project, LastProjectRoot = project, LastAtHome = project.Length > 0 };
        Profile.Data.Windows.Add(slot);
        Profile.Save();
        var window = Open(slot, project);
        window.Width = source.Width; window.Height = source.Height;
        window.Show();
        return window;
    }

    internal void RaiseProjectionChanged() => ProjectionChanged?.Invoke();

    /// <summary>Queues a desktop notification for a terminal that needs the user; shown only while the app is away.</summary>
    internal void RequestAttention(AttentionNotification notification)
    {
        agentAttention[(notification.WorkspaceId, notification.TabKey)] = DateTime.UtcNow;
        foreach (var window in windows) window.NoteTabActivity(notification.WorkspaceId, notification.TabKey);
        // A result the user is not looking at leaves its workspace unread for every window and client (ThinkRail #770).
        if (notification.Reason != "failed") Signals.ClearFailed(notification.WorkspaceId, notification.TabKey);
        // A global tab is in no workspace to mark: its own tab carries the failure until it is shown.
        if (InGlobalTab(notification.WorkspaceId, notification.TabKey))
        {
            if (notification.Reason == "failed" && !windows.Any(window => window.IsActive && window.ActiveGlobalTab == notification.TabKey)) Signals.SetFailed(notification.WorkspaceId, notification.TabKey);
        }
        else if (!windows.Any(window => window.IsActive && window.ShowsWorkspace(notification.WorkspaceId)))
        {
            if (notification.Reason == "failed") Signals.SetFailed(notification.WorkspaceId, notification.TabKey);
            _ = MarkUnreadAsync(notification.WorkspaceId, notification.Reason is "blocked" or "failed" ? notification.Reason : "done");
        }
        if (Notifier is null) return;
        (attention ??= new(this, Notifier, NotificationWindow)).Request(notification);
    }

    internal bool InGlobalTab(string workspace, string tabKey) => State.Current.OnlyGlobal(workspace) || windows.Any(window => window.IsGlobalTab(workspace, tabKey));

    private async Task MarkUnreadAsync(string workspace, string reason)
    {
        try { await Task.Run(() => State.ChangeAsync([HostStateChange.MarkUnread(workspace, reason)])); }
        catch (Exception error) { Console.Error.WriteLine("Couldn't mark the workspace unread: " + error.Message); }
    }

    internal WorkbenchWindow? WindowHolding(string workspace, string tabKey) => windows.FirstOrDefault(window =>
        window.TerminalTabs().Any(open => open.Workspace == workspace && open.Tabs.Any(tab => tab.Id == tabKey)) || window.HoldsDocument(workspace, tabKey));

    /// <summary>Brings forward the window holding a terminal or plugin document tab, on that tab's workspace with the tab selected.</summary>
    internal async Task RevealTerminalAsync(string workspace, string tabKey)
    {
        if (WindowHolding(workspace, tabKey) is not { } window) return;
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized) window.WindowState = Avalonia.Controls.WindowState.Normal;
        window.Activate();
        await window.RevealTerminalAsync(workspace, tabKey);
    }

    /// <summary>
    /// Takes a snapshot from the subscription or from a change's reply, whichever arrives first, on the UI thread.
    /// The first of a subscription always applies, since a restarted host counts its revisions again.
    /// </summary>
    internal void OfferTerminalCatalog(TerminalCatalog snapshot, bool first = false)
    {
        if (!first && TerminalCatalog is { } current && snapshot.Revision <= current.Revision) return;
        TerminalCatalog = snapshot;
        TerminalCatalogChanged?.Invoke();
        ProjectionChanged?.Invoke();
    }

    private async Task WatchTerminalsAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                var first = true;
                await foreach (var snapshot in TerminalTabs.WatchAsync(lifetime.Token))
                {
                    var opening = first; first = false;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (lifetime.IsCancellationRequested) return;
                        OfferTerminalCatalog(snapshot, opening);
                        terminalCatalogStarted.TrySetResult(true);
                    });
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            // A host that predates the catalog: every window keeps its own terminal tabs.
            catch (NotSupportedException) { terminalCatalogStarted.TrySetResult(false); return; }
            catch (Exception) { }
            try { await Task.Delay(State.RetryDelay, lifetime.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task WatchSignalsAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                var first = true;
                await foreach (var signal in TerminalTabs.WatchSignalsAsync(lifetime.Token))
                {
                    var opening = first; first = false;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (lifetime.IsCancellationRequested) return;
                        if (opening) Signals.ResetProgress();
                        OfferSignal(signal);
                    });
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            // A host that predates terminal signals, or a catalog without shells: tabs show no progress or bells.
            catch (NotSupportedException) { return; }
            catch (Exception) { }
            try { await Task.Delay(State.RetryDelay, lifetime.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Applies one terminal signal on the UI thread: progress to every tab, a bell or a program's notification to its terminal.</summary>
    internal void OfferSignal(TerminalSignal signal)
    {
        if (signal.Kind == TerminalSignalKind.Progress) { Signals.SetProgress(signal.SessionId, signal.Progress, signal.Percent); return; }
        if (TerminalFor(signal.SessionId) is not { } terminal) return;
        var settings = State.Current.Settings;
        // An agent's attention for this terminal moments ago already notified and asked for attention.
        var agent = agentAttention.TryGetValue(terminal, out var at) && DateTime.UtcNow - at < AgentDedupe;
        if (signal.Kind == TerminalSignalKind.Bell)
        {
            if (settings.Bell("system")) Notifier?.Beep();
            if (ShowsTerminal(terminal.Workspace, terminal.Tab, focused: true)) return;
            foreach (var window in windows) window.NoteTabActivity(terminal.Workspace, terminal.Tab);
            if (settings.Bell("title")) Signals.RingBell(signal.SessionId);
            if (settings.Bell("attention") && !agent && !Focused) Notifier?.RequestAttention();
            return;
        }
        if (agent || !settings.TerminalNotificationsEnabled || Notifier is null) return;
        var tabTitle = TerminalCatalog?.Workspaces.GetValueOrDefault(terminal.Workspace)?.FirstOrDefault(tab => tab.Key == terminal.Tab)?.Title ?? "Terminal";
        foreach (var window in windows) window.NoteTabActivity(terminal.Workspace, terminal.Tab);
        (attention ??= new(this, Notifier, NotificationWindow)).RequestProgram(
            new(terminal.Workspace, terminal.Tab, signal.Title.Length > 0 ? signal.Title : tabTitle, signal.Body), tabTitle);
    }

    // The catalogued tab a host session belongs to.
    private (string Workspace, string Tab)? TerminalFor(string session)
    {
        foreach (var (workspace, tabs) in TerminalCatalog?.Workspaces ?? new Dictionary<string, IReadOnlyList<TerminalTab>>())
            foreach (var tab in tabs)
                if (TerminalTab.SessionFor(workspace, tab.Key) == session) return (workspace, tab.Key);
        return null;
    }

    /// <summary>Whether a terminal is on screen in an active window, and with <paramref name="focused"/> also has keyboard focus.</summary>
    internal bool ShowsTerminal(string workspace, string tabKey, bool focused = false) =>
        windows.Any(window => window.IsActive && window.ShowsTerminal(workspace, tabKey, focused));

    public int FileRevision(string workspace, string path) => fileRevisions.GetValueOrDefault((workspace, path));

    internal IDisposable ObserveFileRevision(string workspace, string path, Action<int> handler)
    {
        TrackRevision(workspace, path);
        var last = FileRevision(workspace, path);
        void Changed()
        {
            var revision = FileRevision(workspace, path);
            if (revision == last) return;
            last = revision;
            handler(revision);
        }
        RevisionsChanged += Changed;
        return new Plugins.EditorEvents.Subscription(() => RevisionsChanged -= Changed);
    }

    /// <summary>Advances the revisions of changed files in a watched workspace.</summary>
    internal void BumpRevisions(string workspace, IEnumerable<string> paths)
    {
        workspaceRevisions[workspace] = workspaceRevisions.GetValueOrDefault(workspace) + 1;
        foreach (var path in paths) fileRevisions[(workspace, path)] = fileRevisions.GetValueOrDefault((workspace, path)) + 1;
        RevisionsChanged?.Invoke();
        ProjectionChanged?.Invoke();
    }

    /// <summary>Advances a workspace's repository revision: a ref, a worktree's HEAD or the index moved, or anything may have.</summary>
    internal void BumpGitRevision(string workspace)
    {
        gitRevisions[workspace] = gitRevisions.GetValueOrDefault(workspace) + 1;
        ProjectionChanged?.Invoke();
    }

    /// <summary>Records an observed path, so a broad invalidation of its workspace reaches it before it first changes.</summary>
    internal void TrackRevision(string workspace, string path) => fileRevisions.TryAdd((workspace, path), 0);

    /// <summary>Advances a workspace's revision and every file revision recorded for it, for changes that may have gone unseen.</summary>
    internal void InvalidateRevisions(string workspace) =>
        BumpRevisions(workspace, [.. fileRevisions.Keys.Where(key => key.Workspace == workspace).Select(key => key.Path)]);

    /// <summary>Reads a workspace file through a window already on it, else through a session opened for the read.</summary>
    internal async Task<byte[]> ReadWorkspaceFileAsync(string workspace, string path, CancellationToken cancellationToken)
    {
        // A window's session belongs to the UI thread; a plugin reading from elsewhere opens its own.
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            windows.FirstOrDefault(window => window.WorkspaceMounted && window.WorkspaceRoot == workspace) is { } window)
            return (await window.Host.ReadContentBytesAsync(path, null, cancellationToken)).Data;
        var session = sessions?.Invoke() ?? throw new InvalidOperationException("This workbench cannot open workspaces.");
        try
        {
            await session.OpenProjectAsync(workspace, cancellationToken);
            return (await session.ReadContentBytesAsync(path, null, cancellationToken)).Data;
        }
        finally { (session as IDisposable)?.Dispose(); }
    }

    public void Dispose()
    {
        Tereditor.Scintilla.ScintillaEditor.TextSizeChosen -= RememberTextSize;
        lifetime.Cancel(); terminalCatalogStarted.TrySetCanceled();
        disposed = true;
        highlightingVersion++;
        State.Changed -= HighlightingChanged;
        State.Changed -= AgentsChanged;
        PluginLoader.Stop();
        attention?.Stop();
        State.Dispose();
        if (OwnedHost is { } host) _ = Task.Run(async () => await host.DisposeAsync());
    }

    // An agent terminal shows its agent's status instead of the agent CLI's own OSC 9;4 progress (TerminalSignalBoard.Progress).
    private void AgentsChanged(HostState previous, HostState next)
    {
        if (!ReferenceEquals(previous, next) && previous.TerminalAgents.SequenceEqual(next.TerminalAgents)) return;
        Signals.SetAgents(next.TerminalAgents.Select(agent => TerminalTab.SessionFor(agent.Terminal.WorkspaceId, agent.Terminal.TabKey)));
    }

    private void HighlightingChanged(HostState previous, HostState next)
    {
        if (previous.Settings.CustomHighlighting != next.Settings.CustomHighlighting)
            LoadHighlighting(next.Settings.CustomHighlighting);
    }

    private async void LoadHighlighting(string json)
    {
        var version = ++highlightingVersion;
        try
        {
            var definitions = await Task.Run(() => CustomHighlighting.Read(json).Select(definition =>
                CustomHighlighting.Import(definition.Grammar, string.Join(",", definition.Patterns))).ToArray());
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!disposed && version == highlightingVersion) CustomHighlighting.Apply(definitions);
            });
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Custom highlighting could not be loaded: " + error.Message);
        }
    }
}