using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;

using Log = Tereditor.Host.Abstractions.CodeIntelligenceLog;

namespace Tereditor.UI.Panels;

internal sealed partial class LanguagePanel : UserControl
{
    internal sealed record ServerRow(LanguageServerState Server, LanguageConfigurationView ConfigurationView, bool Expanded = false, bool ExitOpen = false, bool Hidden = false)
    {
        private IEnumerable<LanguageDependencyState> MissingDependencies => (Server.Dependencies ?? []).Where(item => item.Required && item.State is not ("found" or "download"));
        public bool HasMissing => LanguageDependencyList.HasMissing(Server.Dependencies);
        /// <summary>The tools the next start needs and cannot find, shown before any start fails.</summary>
        public string Needs => string.Join(", ", MissingDependencies.Select(LanguageDependencyList.NeedsText));
        /// <summary>The short Needs line, unless a failed start's detail already says it.</summary>
        public bool ShowNeeds => HasMissing && !LanguageDependencyList.RepeatsNeeds(Server.Detail, Needs);
        public bool IsRunning => Server.State is "ready" or "initializing" or "installing" or "actionRequired";
        /// <summary>Suggested or unavailable rows offer an inline Hide; running servers hide from the context menu, which stops them first.</summary>
        public bool ShowHide => !Hidden && !IsRunning;
        public bool ShowHideActions => ShowHide || Hidden;
        public bool ShowSourceLine => HasSource || ShowHideActions;
        public bool ShowDependencies => Server.Dependencies is { Count: > 0 } && Server.Dependencies.Any(item => item.Required) && (Expanded || HasMissing);
        public bool HasExit => Server.Exit is not null && Server.State is not ("ready" or "initializing" or "installing");
        public bool ShowExit => HasExit && Server.Exit!.Unexpected;
        public string ExitToggle => ExitOpen ? "Hide details" : "Details";
        public bool ShowExitDetails => ShowExit && ExitOpen;
        public string ExitDetails => Server.Exit?.Details ?? "";
        public bool IsBusy => Server.State is "installing" or "initializing";
        public bool ShowStatusIcon => !IsBusy;
        public bool ShowDetail => Expanded || ShowExit || Server.State is "error" or "unavailable" or "installing" or "initializing" or "actionRequired" or "requiresAcceptance";
        public bool ShowLogs => Expanded || ShowExit || Server.State is "error" or "unavailable";
        public bool HasSource => Server.Path.Length > 0;
        /// <summary>The server's detail as shown: capped, since a host may report thousands of characters while a server loads and text layout of that costs the UI thread on every poll.</summary>
        public string DetailText => Brief(Server.Detail);
        /// <summary>The plugin's license notice (a trial ending soon, a grace period, a parked server), shown in the row without opening the settings.</summary>
        public string LicenseNotice
        {
            get
            {
                if (Server.PluginState.Length == 0) return "";
                try { return System.Text.Json.Nodes.JsonNode.Parse(Server.PluginState)?["notice"]?.ToString() ?? ""; }
                catch (System.Text.Json.JsonException) { return ""; }
            }
        }
        public bool HasLicenseNotice => LicenseNotice.Length > 0;
        /// <summary>Whether the plugin says the server has no usable license, which is when the row offers to activate one.</summary>
        public bool NeedsLicense
        {
            get
            {
                if (Server.PluginState.Length == 0) return false;
                try { return System.Text.Json.Nodes.JsonNode.Parse(Server.PluginState)?["kind"]?.ToString() is "unlicensed" or "parked"; }
                catch (System.Text.Json.JsonException) { return false; }
            }
        }
        public bool RestartRequired => Server.ActiveConfiguration.Length > 0 && Server.Configuration != Server.ActiveConfiguration;
        public string SettingsTooltip => RestartRequired ? "Workspace settings · restart needed" : "Workspace settings";
        public Control SettingsIcon => Ui.Icon("settings", RestartRequired ? Ui.Accent : Ui.Muted);
        public bool HasProvenance => Server.State is "ready" or "initializing" or "installing" or "actionRequired";
        /// <summary>Who started the running server and whether agents use it, so the user sees at a glance whether the tools are used.</summary>
        public string Provenance => (Server.StartedBy.Length > 0 ? "started by " + Server.StartedBy + " · " : "") + (Server.Usage is { Calls: > 0 } use
            ? $"Agent calls: {use.Calls} (last: {LanguageNotes.Ago(use.LastUsed, DateTime.UtcNow)})" : "Agent calls: none yet");
        public bool CanStart => Server.State is "idle" or "stopped" or "error" or "unavailable" or "requiresAcceptance";
        public string Disclosure => CanStart ? Server.State is "error" or "unavailable" ? "Retry ▷" : Server.State == "requiresAcceptance" ? "Review terms ▷" : "Start ▷" : Expanded ? "▾" : "▸";
        public Avalonia.Media.IBrush DetailBrush => ShowExit || Server.State is "error" or "unavailable" ? Ui.Danger : Ui.Muted;
        public string Detection => Server.Path.Length > 0 ? "Suggested by file: " + Server.Path : "No matching files detected.";
        public string Version => "Managed version: " + Server.Version;
        public Control Icon => Ui.Icon(Server.State switch
        {
            "ready" => "check",
            "installing" => "loader",
            "initializing" => "refresh",
            "stopped" or "disabled" => "close",
            "error" or "unavailable" or "actionRequired" or "requiresAcceptance" => "alertWarning",
            _ => "checkboxBlankCircle"
        }, Server.State == "ready" ? Ui.Success : Server.State == "error" ? Ui.Danger : Ui.Muted);
        public string StatusDescription => Server.State switch
        {
            "requiresAcceptance" => "Accept EULA",
            "actionRequired" => "Needs configuration",
            _ => Server.State
        };
        public override string ToString() => LanguageServerNameConverter.Display(Server.Id);

        // Every host reply carries freshly built arrays and lists (presentation, dependencies), which compare by reference; compare their contents, or each poll replaces every row.
        public bool Equals(ServerRow? other) => other is not null && ReferenceEquals(ConfigurationView, other.ConfigurationView)
            && Expanded == other.Expanded && ExitOpen == other.ExitOpen && Hidden == other.Hidden
            && Server with { Presentation = null, Dependencies = null } == other.Server with { Presentation = null, Dependencies = null }
            && SamePresentation(Server.Presentation, other.Server.Presentation)
            && (Server.Dependencies ?? []).SequenceEqual(other.Server.Dependencies ?? []);
        public override int GetHashCode() => HashCode.Combine(Server.Id, Server.State, Server.Detail, Expanded, ExitOpen, Hidden);

        private static bool SamePresentation(LanguageServerPresentation? left, LanguageServerPresentation? right) => left is null || right is null ? left is null && right is null
            : left.Name == right.Name && left.IconFormat == right.IconFormat && (left.Icon ?? []).AsSpan().SequenceEqual(right.Icon ?? [])
            && (left.OptionGroups ?? []).SequenceEqual(right.OptionGroups ?? []) && (left.Replaces ?? []).SequenceEqual(right.Replaces ?? [])
            && left.HasTerms == right.HasTerms && left.TermsNote == right.TermsNote && left.ReplacesLabel == right.ReplacesLabel;
    }
    private const int MaxShownDetail = 400;

    /// <summary>A host text capped to what one status line can usefully show.</summary>
    internal static string Brief(string text) => text.Length <= MaxShownDetail ? text : text[..MaxShownDetail] + "…";

    private readonly IProjectServices host;
    private readonly Tereditor.UI.State.SharedState? state;
    private string workspace;
    private readonly LanguageRunningView running;
    private readonly Tereditor.UI.Plugins.PluginSlot? slot;
    private readonly Func<LanguageItem, Task> navigate;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private CancellationTokenSource? lifetime;
    // The lifetime a request is running under; a retarget replaces the lifetime, so a request of the old workspace cannot block the new one.
    private CancellationTokenSource? busyOn;
    // A Start/Retry or Stop the user asked for while another request ran; it runs next instead of being dropped.
    private (string Operation, LanguageServerState? Target, bool AcceptanceReviewed)? pending;
    private IReadOnlyList<LanguageServerState> inventory = [];
    // True once the host answered for this workspace, so an empty inventory means "no language server plugins" and not "still reading".
    private bool inventoryRead;
    // Each configuration view's save count when the inventory was requested, so an inventory read before a save cannot revert it.
    private Dictionary<string, int> inventorySaves = [];
    // Views are kept per workspace and server, so a retarget swaps the views shown and a workspace's unsaved draft stays in its own view.
    private readonly Dictionary<(string Workspace, string Server), LanguageConfigurationView> configurations = [];
    private readonly System.Collections.ObjectModel.ObservableCollection<ServerRow> items = [];
    private readonly HashSet<string> added = [];
    private readonly HashSet<string> expanded = [];
    private readonly HashSet<string> exitOpen = [];
    // Servers hidden in this project (host state, per project); shown again only while showHidden is on.
    private IReadOnlySet<string> hidden = new HashSet<string>();
    private bool showHidden;
    /// <summary>How long a read of the inventory or a stop may take before the pane shows an error with Retry; a start may take longer (a first start installs the server).</summary>
    internal static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(20);
    internal static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(120);
    private long lastScrollLog;
    private bool servicesOff;
    private const int QuietPolls = 10;
    private int quietTicks;
    private bool pollSoon;

    internal LanguagePanel(IProjectServices host, string workspace, Func<LanguageItem, Task> navigate, Tereditor.UI.State.SharedState? state = null, Tereditor.UI.Plugins.PluginRegistry? plugins = null, Action? openPlugins = null)
    {
        this.host = host; this.workspace = workspace; this.navigate = navigate; this.state = state;
        AvaloniaXamlLoader.Load(this);
        AddHandler(global::Tereditor.Plugins.UI.Kit.LinkedTextBlock.LinkClickedEvent, LanguageProviderLinks.OnLinkClicked);
        Name = "LspPanel";
        this.FindControl<LanguageBlockedNotice>("StartNotice")!.Attach(host, () => this.workspace);
        Log.Info("pane.created", ("workspace", workspace));
        this.FindControl<Button>("RetryRead")!.Click += (_, _) => { Log.Info("pane.retry-clicked", ("workspace", this.workspace)); ShowRetry(false); RefreshNow(); };
        this.FindControl<ScrollViewer>("PaneScroll")!.ScrollChanged += (_, _) =>
        {
            if (Environment.TickCount64 - lastScrollLog < 250) return;
            lastScrollLog = Environment.TickCount64;
            LogLayout("scroll");
        };
        LanguageDependencyList.SetHostState(this, state);
        AddHandler(LanguageDependencyList.StatusEvent, (_, e) => SetStatus(e.Text));
        // Turn it on switched Runtimes on: start the server again, which downloads the tool with the pane's install progress and Stop.
        AddHandler(LanguageDependencyList.TurnedOnEvent, async (_, e) => { if ((e.Source as Control)?.DataContext is ServerRow row) await StartAsync(row.Server); });
        this.FindControl<Tereditor.Plugins.UI.Kit.PathLine>("Workspace")!.Path = workspace;
        this.FindControl<TextBlock>("LifetimeNote")!.Text = LanguageNotes.Lifetime;
        if (plugins is not null) this.FindControl<StackPanel>("PaneBody")!.Children.Add(slot = new Tereditor.UI.Plugins.PluginSlot(plugins, Tereditor.Plugins.Api.UI.UiSlots.WorkspaceLanguages, workspace));
        // The running list belongs to the Language servers section, above the plugin sections such as Air Context.
        this.FindControl<StackPanel>("LanguageServersSection")!.Children.Add(running = new LanguageRunningView(host, workspace));
        var servers = this.FindControl<ListBox>("Servers")!;
        servers.ItemsSource = items;
        servers.ContextRequested += ServerContextRequested;
        servers.Tapped += async (_, e) =>
        {
            var source = e.Source as Avalonia.Visual;
            if (source is Button || source?.FindAncestorOfType<Button>() is not null || source is LanguageConfigurationView || source?.FindAncestorOfType<LanguageConfigurationView>() is not null) return;
            var container = source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>();
            if (container?.Content is ServerRow row) await ActivateAsync(row);
        };
        servers.KeyDown += async (_, e) =>
        {
            if (e.Source is Avalonia.Visual source && (source is Button || source.FindAncestorOfType<Button>() is not null || source is LanguageConfigurationView || source.FindAncestorOfType<LanguageConfigurationView>() is not null)) return;
            if (e.Key is Key.Enter or Key.Space && servers.SelectedItem is ServerRow row)
            { e.Handled = true; await ActivateAsync(row); }
        };
        var add = this.FindControl<ComboBox>("AddServer")!;
        add.SelectionChanged += (_, _) =>
        {
            if (add.SelectedItem is not string id) return;
            added.Add(id);
            RefreshRows(id);
            add.SelectedIndex = -1;
        };
        this.FindControl<Button>("ServicesOffTurnOn")!.IsVisible = state is not null;
        this.FindControl<Button>("ServicesOffTurnOn")!.Click += async (_, _) => await TurnOnAsync();
        this.FindControl<Button>("NoPluginsOpen")!.Click += (_, _) => openPlugins?.Invoke();
        this.FindControl<Button>("NoPluginsOpen")!.IsVisible = openPlugins is not null;
        this.FindControl<Button>("HiddenToggle")!.Click += (_, _) => { showHidden = !showHidden; RefreshRows(); };
        // Poll every 3 s only while a server is changing state or after an action of this pane; otherwise every 30 s (host broadcasts cover settings changes).
        timer.Tick += async (_, _) =>
        {
            if (!IsEffectivelyVisible) return;
            if (!pollSoon && ++quietTicks < QuietPolls && inventory.Count > 0 && !inventory.Any(server => server.State is "installing" or "initializing" or "starting")) return;
            quietTicks = 0; pollSoon = false;
            await RunAsync("servers");
        };
        void ConfigurationChanged(HostState previous, HostState next)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => ConfigurationChanged(previous, next)); return; }
            // A tool path the user chose or cleared changes what every row's probe finds.
            if (next.Settings.LanguageTools != previous.Settings.LanguageTools) _ = RunAsync("servers");
            if (next.ProjectLanguageHidden.GetValueOrDefault(ProjectOf(next)) != previous.ProjectLanguageHidden.GetValueOrDefault(ProjectOf(previous)))
            { hidden = HiddenIn(next); RefreshRows(); }
            var saved = next.WorkspaceLanguages.GetValueOrDefault(workspace) ?? "{}";
            var project = next.Workspaces.FirstOrDefault(item => item.Path == workspace)?.ProjectRoot ?? workspace;
            var fileChanged = next.ProjectLanguageFiles.GetValueOrDefault(project) != previous.ProjectLanguageFiles.GetValueOrDefault(project);
            if (saved == (previous.WorkspaceLanguages.GetValueOrDefault(workspace) ?? "{}") && !fileChanged) return;
            // Effective values merge host state with the project file, so ask the host rather than reading the local copy.
            foreach (var view in CurrentViews()) _ = view.ReloadAsync();
            _ = RunAsync("servers");
        }
        AttachedToVisualTree += (_, _) => { Log.Info("pane.attached", ("workspace", this.workspace)); LogLayout("attached"); lifetime = new(); if (state is not null) { hidden = HiddenIn(state.Current); state.Changed += ConfigurationChanged; } timer.Start(); _ = RunAsync("servers"); };
        DetachedFromVisualTree += (_, _) => { Log.Info("pane.detached", ("workspace", this.workspace), ("busy", busyOn is not null)); if (state is not null) state.Changed -= ConfigurationChanged; foreach (var view in configurations.Values) view.SettingsWindow?.Close(); busyOn = null; timer.Stop(); lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property.Name == nameof(IsEffectivelyVisible)) Log.Info(IsEffectivelyVisible ? "pane.shown" : "pane.hidden", ("workspace", workspace));
        else if (change.Property == IsHitTestVisibleProperty || change.Property == IsEnabledProperty)
            Log.Info("pane.state", ("property", change.Property.Name), ("value", change.NewValue), ("workspace", workspace), ("setBy", Callers()));
    }

    private static string Callers() => string.Join('<', new System.Diagnostics.StackTrace(2, false).GetFrames().Select(System.Diagnostics.DiagnosticMethodInfo.Create).Where(method => method is not null)
        .Select(method => method!.DeclaringTypeName[(method.DeclaringTypeName.LastIndexOfAny(['.', '+']) + 1)..] + "." + method.Name).Take(5));

    /// <summary>The nearest ancestor that makes this pane inert (not hit-test visible or disabled), as the log names it.</summary>
    private string BlockedBy()
    {
        for (var ancestor = this.GetVisualParent(); ancestor is not null; ancestor = ancestor.GetVisualParent())
            if (ancestor is InputElement { IsHitTestVisible: false } or InputElement { IsEnabled: false }) return ancestor.GetType().Name + "#" + (ancestor as StyledElement)?.Name;
        return "none";
    }

    private void LogLayout(string why)
    {
        var scroll = this.FindControl<ScrollViewer>("PaneScroll")!;
        Log.Info("pane.layout", ("why", why), ("size", $"{Bounds.Width:0}x{Bounds.Height:0}"), ("viewport", $"{scroll.Viewport.Width:0}x{scroll.Viewport.Height:0}"),
            ("extent", $"{scroll.Extent.Width:0}x{scroll.Extent.Height:0}"), ("offsetY", (long)scroll.Offset.Y), ("rows", items.Count),
            ("hitTest", IsHitTestVisible), ("enabled", IsEnabled), ("visible", IsEffectivelyVisible), ("blockedBy", BlockedBy()));
    }

    private void ShowRetry(bool shown) => this.FindControl<Button>("RetryRead")!.IsVisible = shown;

    /// <summary>One host call of this pane: logged with its correlation id and duration, and bounded so a call that never completes surfaces as a <see cref="TimeoutException"/> instead of an endless wait.</summary>
    internal async Task<T> HostCall<T>(string method, string parent, TimeSpan timeout, CancellationToken token, Func<CancellationToken, Task<T>> call, bool cancelOnTimeout = true)
    {
        var operation = Log.Begin("pane.rpc", ("method", method), ("workspace", workspace), ("parent", parent), ("timeoutMs", (long)timeout.TotalMilliseconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<T>? running = null;
        try
        {
            running = Task.Run(() => call(linked.Token), linked.Token);
            var result = await running.WaitAsync(timeout, token);
            operation.Succeed();
            return result;
        }
        catch (TimeoutException)
        {
            // Only a read is abandoned: cancelling a start would kill a server that is still loading (IntelliJ and Roslyn can take minutes under load).
            if (cancelOnTimeout) linked.Cancel();
            else if (running is not null) _ = running.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var error = new TimeoutException($"The host did not answer {method} within {timeout.TotalSeconds:0} s.");
            operation.Fail(error, ("timeout", true));
            throw error;
        }
        catch (Exception error) { operation.Fail(error); throw; }
    }

    /// <summary>True when no host request of this pane is in flight. The pane keeps itself fresh (on mount, on host broadcasts and every few seconds while visible), so there is no Refresh button.</summary>
    internal bool Idle => busyOn is null;

    /// <summary>Re-reads the inventory now, as the visible-pane poll does; a request already in flight absorbs it.</summary>
    internal void RefreshNow() => _ = RunAsync("servers");

    /// <summary>The workspace the pane describes.</summary>
    internal string WorkspaceRoot => workspace;

    private IEnumerable<LanguageConfigurationView> CurrentViews() => configurations.Where(item => item.Key.Workspace == workspace).Select(item => item.Value);

    /// <summary>
    /// Points this pane at another workspace instead of building a new one. Everything of the old workspace goes: the inventory and rows,
    /// the rows the user added, expanded or opened, the status line and the plugin slot's sections; its requests in flight are cancelled
    /// (the lifetime is replaced, so their replies are rejected) and its settings windows close. Each workspace keeps its own configuration
    /// views, so an unsaved draft stays with its workspace and returns with it, never written into the new one. The new inventory is read at once.
    /// </summary>
    internal void Retarget(string next)
    {
        if (next == workspace) return;
        Log.Info("pane.retarget", ("from", workspace), ("to", next), ("busy", busyOn is not null));
        ShowRetry(false);
        foreach (var view in configurations.Values) view.SettingsWindow?.Close();
        workspace = next; running.Workspace = next;
        if (state is not null)
            foreach (var gone in configurations.Keys.Where(key => key.Workspace != next && state.Current.Workspaces.All(item => item.Path != key.Workspace)).ToArray())
                configurations.Remove(gone);
        if (lifetime is not null) { lifetime.Cancel(); lifetime.Dispose(); lifetime = new(); }
        busyOn = null; pending = null;
        inventory = []; inventorySaves = []; inventoryRead = false; servicesOff = false;
        added.Clear(); expanded.Clear(); exitOpen.Clear(); showHidden = false;
        hidden = state is null ? new HashSet<string>() : HiddenIn(state.Current);
        items.Clear();
        this.FindControl<Tereditor.Plugins.UI.Kit.PathLine>("Workspace")!.Path = next;
        SetStatus("Reading language servers…");
        RefreshRows();
        slot?.Retarget(next);
        if (lifetime is not null) _ = RunAsync("servers");
    }

    private string ProjectOf(HostState current) => current.Workspaces.FirstOrDefault(item => item.Path == workspace)?.ProjectRoot ?? workspace;

    private IReadOnlySet<string> HiddenIn(HostState current) => current.ProjectLanguageHidden.TryGetValue(ProjectOf(current), out var json)
        ? (System.Text.Json.JsonSerializer.Deserialize(json, AppJson.Default.StringArray) ?? []).ToHashSet() : new HashSet<string>();

    private async void HideClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: ServerRow row }) await SetHiddenAsync(row, !row.Hidden);
    }

    /// <summary>
    /// Hides or unhides a server in this project through the host; the rows follow the broadcast (or the reply, without shared state).
    /// Hiding is personal, so it is host state and never written to the project's shared <c>language.toml</c>.
    /// Hiding a running server stops it first, since a hidden server is not shown, suggested or started for agents.
    /// </summary>
    private async Task SetHiddenAsync(ServerRow row, bool hide)
    {
        if (lifetime is not { } current) return;
        try
        {
            if (hide && row.IsRunning) await RunAsync("stop", row.Server);
            var request = new LanguageRequest(workspace, Operation: "setProjectHidden", Server: row.Server.Id, Configuration: hide ? "true" : "false");
            var result = await HostCall("setProjectHidden", "", ReadTimeout, current.Token, async t => await host.LanguageAsync(request, t));
            // Apply on the UI thread even when the caller had no dispatcher context.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (current != lifetime) return;
                hidden = (System.Text.Json.JsonSerializer.Deserialize(result.Configuration, AppJson.Default.StringArray) ?? []).ToHashSet();
                if (hidden.Count == 0) showHidden = false;
                RefreshRows();
                SetStatus(hide ? $"{row} is hidden in this project." : "");
            });
        }
        catch (OperationCanceledException) when (current != lifetime || current.IsCancellationRequested) { }
        catch (Exception error) { Dispatcher.UIThread.Post(() => { if (current == lifetime) SetStatus("Couldn't change hidden servers: " + Brief(error.Message)); }); }
    }

    /// <summary>One plain line for a host reply: the detail without the internal state name; the state only when the host gave no detail.</summary>
    private static string StatusLine(string state, string detail) => Brief(detail.Length > 0 ? detail : state);

    /// <summary>Turns language services back on through host state, the same switch as Settings › Code Intelligence.</summary>
    private async Task TurnOnAsync()
    {
        if (state is null) return;
        var turnOn = this.FindControl<Button>("ServicesOffTurnOn")!;
        turnOn.IsEnabled = false;
        string? failure = null;
        try { await Task.Run(async () => await state.ChangeAsync(HostStateChange.Setting("lsp-enabled", "true"))); }
        catch (Exception error) { failure = "Couldn't turn on language services. " + Brief(error.Message); }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            turnOn.IsEnabled = true;
            if (failure is not null) SetStatus(failure); else RefreshNow();
        });
    }

    private void SetStatus(string text)
    {
        var status = this.FindControl<TextBlock>("Status")!;
        status.Text = text;
        status.IsVisible = text.Length > 0;
    }

    private async void SourceClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: ServerRow row } || !row.HasSource) return;
        try { await navigate(new(row.Server.Path, 0, 0, 0, 0)); }
        catch (Exception error) { SetStatus(error.Message); }
    }

    private void LogsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerRow row }) ShowLogs(row);
        e.Handled = true;
    }

    private void ExitDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: ServerRow row }) return;
        if (!exitOpen.Add(row.Server.Id)) exitOpen.Remove(row.Server.Id);
        RefreshRows(row.Server.Id);
    }

    private async void CopyExitClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: ServerRow { Server.Exit: { } exit } }) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException("No clipboard.");
            await clipboard.SetTextAsync(exit.Reason + "\n\n" + exit.Details);
            SetStatus("Exit details copied.");
        }
        catch (Exception error) { SetStatus("Couldn't copy the details: " + error.Message); }
    }

    private void ShowLogs(ServerRow row)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            new LanguageLogsWindow(host, workspace, row.Server.Id).Show(owner);
    }

    private void ActivateClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: ServerRow row } || TopLevel.GetTopLevel(this) is not Window owner) return;
        var id = row.Server.Id;
        var root = workspace;
        new LicenseActivationWindow((action, arguments, token) => LicenseActivationWindow.HostSubmitAsync(host, root, id, action, arguments, token), LanguageConfigurationView.CanBrowseHostPaths(host), RefreshNow).Show(owner);
    }

    private async void SettingsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerRow row }) await row.ConfigurationView.ShowSettingsAsync((Button)sender);
        e.Handled = true;
    }

    // What stopped the last Start, kept so the refresh that follows it does not wipe it: a Start never fails silently.
    private bool startBlocked;
    private string startFailure = "";

    private async Task StartAsync(LanguageServerState server, bool acceptanceReviewed = false)
    {
        await RunAsync("retry", server, acceptanceReviewed);
        if (!startBlocked) await RunAsync("servers");
    }

    private async Task ActivateAsync(ServerRow row)
    {
        if (row.CanStart) await StartAsync(row.Server);
        else Toggle(row);
    }

    private void Toggle(ServerRow row)
    {
        if (!expanded.Add(row.Server.Id)) expanded.Remove(row.Server.Id);
        RefreshRows(row.Server.Id);
    }

    /// <summary>Check hook: shows <paramref name="servers"/> as the host's inventory without a host request.</summary>
    internal void ShowInventory(IReadOnlyList<LanguageServerState> servers) { inventory = servers; inventoryRead = true; RefreshRows(); }

    private void RefreshRows(string? selectedId = null)
    {
        var list = this.FindControl<ListBox>("Servers")!;
        selectedId ??= (list.SelectedItem as ServerRow)?.Server.Id;
        var rows = inventory.Where(server => !hidden.Contains(server.Id) || showHidden)
            .Where(server => hidden.Contains(server.Id) || server.Path.Length > 0 || added.Contains(server.Id) || server.Presentation?.HasTerms != true && server.State is not ("idle" or "disabled") || server.Configured)
            .Select(server =>
            {
                if (!configurations.TryGetValue((workspace, server.Id), out var view))
                    configurations[(workspace, server.Id)] = view = new(host, workspace, server);
                else view.Update(server, inventorySaves.GetValueOrDefault(server.Id));
                return new ServerRow(server, view, expanded.Contains(server.Id), exitOpen.Contains(server.Id), hidden.Contains(server.Id));
            }).ToArray();
        // The "Reading…" placeholder ends with the first inventory.
        if (inventoryRead && this.FindControl<TextBlock>("Status")!.Text == "Reading language servers…") SetStatus("");
        var count = inventory.Count(server => hidden.Contains(server.Id));
        var toggle = this.FindControl<Button>("HiddenToggle")!;
        // The host knows no language server at all: every language server comes from an enabled plugin, so say that instead of showing empty controls.
        // With services off nothing else applies, so the section is that one line and its action.
        var noPlugins = inventoryRead && inventory.Count == 0 && !servicesOff;
        this.FindControl<StackPanel>("ServicesOff")!.IsVisible = servicesOff;
        this.FindControl<TextBlock>("LifetimeNote")!.IsVisible = !servicesOff && !noPlugins;
        running.Suppressed = servicesOff;
        if (servicesOff) { this.FindControl<LanguageBlockedNotice>("StartNotice")!.Hide(); ShowRetry(false); }
        this.FindControl<StackPanel>("NoPlugins")!.IsVisible = noPlugins;
        list.IsVisible = !noPlugins && !servicesOff;
        this.FindControl<ComboBox>("AddServer")!.IsVisible = !noPlugins && !servicesOff;
        toggle.IsVisible = count > 0 && !servicesOff;
        toggle.Content = $"{count} hidden · {(showHidden ? "Collapse" : "Show")}";
        // Reconcile by server id: unchanged rows keep their container, only changed ones are replaced, new ones inserted and gone ones removed.
        for (var index = items.Count - 1; index >= 0; index--)
            if (rows.All(row => row.Server.Id != items[index].Server.Id)) items.RemoveAt(index);
        for (var index = 0; index < rows.Length; index++)
        {
            if (index < items.Count && items[index].Server.Id == rows[index].Server.Id)
            {
                if (!items[index].Equals(rows[index])) items[index] = rows[index];
                continue;
            }
            var at = items.ToList().FindIndex(item => item.Server.Id == rows[index].Server.Id);
            if (at < 0) items.Insert(index, rows[index]);
            else
            {
                items.Move(at, index);
                if (!items[index].Equals(rows[index])) items[index] = rows[index];
            }
        }
        var current = items.FirstOrDefault(row => row.Server.Id == selectedId);
        if (!ReferenceEquals(list.SelectedItem, current)) list.SelectedItem = current;
        var add = this.FindControl<ComboBox>("AddServer")!;
        var choices = inventory.Where(server => !hidden.Contains(server.Id) && !rows.Any(row => row.Server.Id == server.Id)).Select(server => server.Id).ToArray();
        if (!(add.ItemsSource?.Cast<string>() ?? []).SequenceEqual(choices)) add.ItemsSource = choices;
        add.IsEnabled = choices.Length > 0;
    }

    private void ServerContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var list = this.FindControl<ListBox>("Servers")!;
        var source = e.Source as Avalonia.Visual;
        var container = source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>();
        if (container is null && !e.TryGetPosition(list, out _))
            container = list.ContainerFromIndex(list.SelectedIndex) as ListBoxItem;
        if (container?.Content is not ServerRow row) return;
        list.SelectedItem = row;
        var start = new MenuItem { Header = "Start / Retry" };
        var stop = new MenuItem { Header = "Stop", IsEnabled = row.Server.State is not ("idle" or "stopped" or "disabled") };
        start.Click += async (_, _) => await StartAsync(row.Server);
        stop.Click += async (_, _) => await RunAsync("stop", row.Server);
        var logs = new MenuItem { Header = "View logs" };
        logs.Click += (_, _) => ShowLogs(row);
        var hide = new MenuItem { Header = row.Hidden ? "Unhide" : row.IsRunning ? "Stop and hide" : "Hide" };
        hide.Click += async (_, _) => await SetHiddenAsync(row, !row.Hidden);
        var menu = new ContextMenu { Placement = PlacementMode.Pointer, ItemsSource = new[] { start, stop, logs, hide } };
        menu.Closed += (_, _) => container.ContextMenu = null;
        container.ContextMenu = menu;
        menu.Open(container);
        e.Handled = true;
    }

    private async Task RunAsync(string operation, LanguageServerState? target = null, bool acceptanceReviewed = false)
    {
        if (lifetime is not { } current) return;
        var selected = (this.FindControl<ListBox>("Servers")!.SelectedItem as ServerRow)?.Server;
        if (operation is "retry" or "stop" && (target ?? selected) is null) return;
        if (busyOn is not null && busyOn == current)
        {
            // A background refresh must not swallow the user's Start or Stop: remember it for when the running request ends.
            if (operation != "servers") pending = (operation, target ?? selected, acceptanceReviewed);
            return;
        }
        busyOn = current;
        var timeout = operation is "retry" ? StartTimeout : ReadTimeout;
        var refresh = Log.Begin("pane.refresh", ("operation", operation), ("workspace", workspace), ("server", target?.Id ?? selected?.Id ?? ""));
        string outcome = "ok";
        try
        {
            var token = current.Token;
            var notice = this.FindControl<LanguageBlockedNotice>("StartNotice")!;
            if (operation == "retry") { notice.Hide(); startBlocked = false; startFailure = ""; }
            if (operation == "retry" && !acceptanceReviewed && (target ?? selected) is { Presentation.HasTerms: true } gated)
            {
                if (gated.Presentation.Replaces is { Count: > 0 })
                {
                    var saved = await HostCall("javaKotlinProvider", refresh.Id, timeout, token, async t => await host.LanguageAsync(new(workspace, Operation: "javaKotlinProvider"), t));
                    if (current != lifetime || token.IsCancellationRequested) return;
                    if (saved.Configuration != gated.Id)
                    {
                        SetStatus("");
                        startBlocked = true;
                        notice.Show(gated.Id, needsProvider: true, needsTerms: true, reviewed => StartAsync(gated, reviewed));
                        return;
                    }
                }
                var acknowledgement = await HostCall("terms", refresh.Id, timeout, token, async t => await host.LanguageTermsAsync(new(workspace, gated.Id), t));
                if (current != lifetime || token.IsCancellationRequested) return;
                if (!acknowledgement.Accepted)
                {
                    // Start opens the review itself; the notice stays for a user who closes it.
                    SetStatus("");
                    startBlocked = true;
                    notice.Show(gated.Id, needsProvider: false, needsTerms: true, reviewed => StartAsync(gated, reviewed));
                    if (TopLevel.GetTopLevel(this) is Window owner)
                    {
                        var terms = new LanguageTermsWindow(host, workspace, gated.Id, startAfterAcceptance: true);
                        terms.Closed += async (_, _) => { if (terms.StartRequested) { notice.Hide(); await StartAsync(gated, true); } };
                        terms.Show(owner);
                    }
                    return;
                }
            }
            var request = new LanguageRequest(workspace, Operation: operation, Server: operation is "retry" or "stop" ? (target ?? selected)!.Id : "");
            var saves = configurations.Where(item => item.Key.Workspace == workspace).ToDictionary(item => item.Key.Server, item => item.Value.Saves);
            var result = await HostCall(operation, refresh.Id, timeout, token, async t => await host.LanguageAsync(request, t), cancelOnTimeout: operation is not "retry");
            if (current != lifetime || token.IsCancellationRequested) { outcome = "superseded"; return; }
            ShowRetry(false);
            SetStatus(StatusLine(result.State, result.Detail));
            if (operation == "retry" && result.State == "requiresAcceptance" && (target ?? selected) is { } needing)
            {
                SetStatus("");
                startBlocked = true;
                notice.Show(needing.Id, needsProvider: false, needsTerms: true, reviewed => StartAsync(needing, reviewed));
            }
            else if (operation == "retry" && result.State is "error" or "unavailable" or "disabled") startFailure = StatusLine(result.State, result.Detail);
            if (operation == "servers")
            {
                LanguageServerNameConverter.Remember(result.Servers);
                inventory = result.Servers;
                inventoryRead = true;
                inventorySaves = saves;
                servicesOff = result.State == "disabled";
                RefreshRows(selected?.Id);
                if (servicesOff) SetStatus("");
                else if (result.State == "ready") SetStatus(startFailure);
                LogLayout("data");
            }
        }
        catch (OperationCanceledException) when (current != lifetime || current.IsCancellationRequested) { outcome = "cancelled"; }
        catch (Exception error)
        {
            outcome = error is TimeoutException ? "timeout" : "error";
            refresh.Fail(error);
            if (current == lifetime)
            {
                if (error is TimeoutException && operation is "retry")
                {
                    // The start keeps running in the host; the pane's own refresh shows the server when it is ready or failed.
                    SetStatus("Still starting. A first start can take several minutes. The list updates when it is ready.");
                    ShowRetry(false);
                }
                else
                {
                    SetStatus(error is TimeoutException ? Brief(error.Message + " Retry to ask again.") : Brief("Couldn't reach the language services. " + error.Message));
                    ShowRetry(true);
                }
            }
        }
        finally
        {
            refresh.Succeed(outcome);
            // After a retarget the new lifetime owns the button and the queue; this request only lets go of what is still its own.
            if (busyOn == current) busyOn = null;
            if (operation != "servers") pollSoon = true;
            if (pending is { } next && current == lifetime)
            {
                pending = null;
#pragma warning disable TDT001 // A queued operation posted to the dispatcher; nothing awaits it, so a failure reaches the UI error guard.
                Dispatcher.UIThread.Post(async () =>
                {
                    await RunAsync(next.Operation, next.Target, next.AcceptanceReviewed);
                    // The caller's own refresh was dropped while this waited, so the row would keep its old state next to the new status line.
                    if (!startBlocked) await RunAsync("servers");
                });
#pragma warning restore TDT001
            }
        }
    }
}