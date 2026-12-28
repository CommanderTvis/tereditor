using System.Globalization;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// The Claude Code side tool: what a Claude session in this workspace loads (context, settings, capabilities) with the
/// provenance of each part, and the account. It describes one session: the focused chat or terminal, else the first shown tab
/// running Claude, else a chat on screen, else what a new session at the workspace root would load. Every change is composed, scoped, reviewed as a diff, then written.
/// </summary>
internal sealed class ClaudeConfigPanel : DockPanel, IClaudeCapabilityHost, IClaudeSettingsHost
{
    private enum Surface { Context, Settings, Capabilities, Account }

    private readonly IPluginUIContext context;
    private readonly ClaudeContextUsageView usageView = new();
    private ClaudeContextUsage? contextUsage;
    private int usageGeneration;
    private bool usagePending;
    // Reads in flight, for the refresh button: a forced measurement's request, and the latest configuration, subfolder and server reads.
    private bool measureAsked, configPending, nestedPending, serversPending;
    private DateTimeOffset? requestedAt;
    private readonly ClaudeAutoRefresh auto;
    private DispatcherTimer? minute;
    private IDisposable? usageChannel, configChannel;
    private string memoryKey = "";
    private readonly ClaudeGlyph glyph;
    private string workspaceId;
    private readonly StackPanel scopeBlock = new() { Name = "ClaudeConfigScope", Margin = new Thickness(8, 0, 8, 4) };
    private readonly StackPanel notices = new();
    private readonly RefreshHost headerHost, bodyHost;
    // One button for every surface: the title's host holds it on Context, the body's host elsewhere, over the one RefreshSlot in there.
    private readonly RefreshButton refresh;
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Surface surface = Surface.Context;
    private ClaudeConfigSnapshot? snapshot;
    // The rules of subfolders, searched apart from the snapshot; the key stays empty while there is nothing to draw.
    private ClaudeNestedRules? nested;
    private string nestedKey = "";
    private CancellationTokenSource? nestedRead;
    private IReadOnlyList<ClaudeCapability> reached = [];
    // What the health check said about declared servers, and what a sign-in or another action has said since.
    private IReadOnlyList<ClaudeMcpState> declaredStates = [], liveStates = [];
    private IDisposable? mcpChannel;
    private string liveKey = "";
    private string? error;
    private ClaudeAccountSurface? account;
    private int generation;
    private TerminalTabInfo? session;
    private TerminalTabInfo? activeTab;
    // The terminal the Agent pane says the user is looking at: null follows the first shown Claude. A focused chat is the follow's.
    private string? subject;
    private readonly AgentChatFollow chats;
    // The chat described now; null while a terminal, or nothing, is.
    private string? chatSession;
    private string settingsQuery = "";
    private bool showDocumented;
    private IDisposable? watch;
    private string snapshotKey = "", reachedKey = "";
    private (Surface, string, string, string, string?, string, string, bool)? rendered;
    private (Surface, string?, string?, string?, string?, string?, string?, string?)? renderedScope;

    public ClaudeConfigPanel(IPluginUIContext context, ClaudeGlyph glyph, string workspaceId)
    {
        this.context = context; this.glyph = glyph; this.workspaceId = workspaceId;
        chats = new AgentChatFollow(new PluginChatClient(context), ClaudeChat.DocumentScheme, null, ChatChanged);
        usageView.RetryRequested += () => LoadUsage(refresh: true);
        Name = "ClaudeConfigPanel";
        Background = Ui.Sidebar;
        auto = new ClaudeAutoRefresh(() => DateTimeOffset.UtcNow, () => TopLevel.GetTopLevel(this) is Window { IsActive: true, WindowState: not WindowState.Minimized } && IsEffectivelyVisible,
            () => usagePending || contextUsage?.Running == true || account?.Busy == true, LastRead, Refresh);
        refresh = new RefreshButton { Name = "ClaudeConfigRefresh", Tip = "Refresh usage and context (also runs hourly)" };
        refresh.Click += (_, _) => Refresh();
        headerHost = new RefreshHost(scopeBlock);
        headerHost.Take(refresh);
        headerHost.Margin = new Thickness(0, 4, 0, 0);
        SetDock(headerHost, Dock.Top);
        Children.Add(headerHost);
        SetDock(notices, Dock.Top);
        Children.Add(notices);
        bodyHost = new RefreshHost(body);
        Children.Add(new ScrollViewer { Name = "ClaudeConfigBody", Content = bodyHost, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        AttachedToVisualTree += (_, _) => Start();
        DetachedFromVisualTree += (_, _) =>
        {
            watch?.Dispose(); watch = null;
            usageChannel?.Dispose(); usageChannel = null;
            configChannel?.Dispose(); configChannel = null;
            mcpChannel?.Dispose(); mcpChannel = null;
            minute?.Stop(); minute = null;
            chats.Stop();
            Ui.ThemeChanged -= ThemeChanged;
        };
    }

    /// <summary>
    /// Points this pane at another workspace (the side tool's <c>Retarget</c>): the snapshot, usage, error, search text, expanded
    /// rows and the surface (back to Context) of the old workspace are dropped, reads and usage replies still in flight for it
    /// are rejected, and the new workspace is read. The account surface is not workspace data and stays.
    /// </summary>
    internal bool Retarget(string next)
    {
        if (next == workspaceId) return true;
        workspaceId = next;
        generation++; usageGeneration++;
        usagePending = measureAsked = configPending = nestedPending = serversPending = false; requestedAt = null;
        nestedRead?.Cancel();
        snapshot = null; nested = null; reached = []; declaredStates = liveStates = []; liveKey = ""; error = null; contextUsage = null; session = activeTab = null; subject = null; chatSession = null;
        chats.Retarget(next);
        snapshotKey = nestedKey = reachedKey = memoryKey = ""; settingsQuery = ""; surface = Surface.Context;
        expandedRows.Clear();
        collapsedGroups.Clear();
        rendered = null; renderedScope = null;
        ShowUsage();
        RenderScope();
        Render();
        Spin();
        // The host watch compares against the old workspace's tab, and the usage channel is keyed by the workspace, so both are
        // registered again for the new one.
        watch?.Dispose(); watch = null;
        usageChannel?.Dispose(); usageChannel = null;
        if (TopLevel.GetTopLevel(this) is not null) Start();
        return true;
    }

    /// <summary>
    /// Points the pane at the session the Agent pane reports as focused, a terminal or a chat of Claude's (null: none, so the
    /// default session is described).
    /// </summary>
    internal void Focus(TabRef? tab)
    {
        var before = SessionKey();
        subject = (tab as TerminalTabRef)?.TabKey;
        chats.Focus(tab);
        SessionMoved(before);
    }

    private void ChatChanged() => SessionMoved(SessionKey());

    // What a session loads is asked by this key: a terminal tab, else a chat.
    private string? SessionTab => session?.TabKey ?? chatSession;
    private (string?, string?) SessionKey() => (SessionTab, session?.Agent?.Command);

    private void SessionMoved((string?, string?) before)
    {
        Resolve(context.Host());
        if (SessionKey() != before)
        {
            Load();
            LoadUsage(refresh: false);
        }
        RenderScope();
    }

    private void Resolve(PluginHostProjection host)
    {
        (session, activeTab) = Shown(host);
        chatSession = session is null ? chats.ChatId : null;
    }

    // The terminal session this pane describes: the focused one, else among the terminals the workspace shows the first running
    // Claude, unless the user looks at a chat.
    private (TerminalTabInfo? Session, TerminalTabInfo? Active) Shown(PluginHostProjection host)
    {
        var tabs = host.Terminals.GetValueOrDefault(workspaceId) ?? [];
        var shownKeys = host.ShownTerminalTabKeys.GetValueOrDefault(workspaceId) ?? [];
        // Pinned only while its tab is still visible: a terminal hidden behind an editor is no longer what the user looks at.
        var pinned = subject is not null && shownKeys.Contains(subject) ? tabs.FirstOrDefault(tab => tab.TabKey == subject && tab.Agent?.Kind == "claude") : null;
        if (pinned is not null) return (pinned, pinned);
        var shown = shownKeys.Select(key => tabs.FirstOrDefault(tab => tab.TabKey == key)).OfType<TerminalTabInfo>().ToArray();
        return (chats.Focused ? null : shown.FirstOrDefault(tab => tab.Agent?.Kind == "claude"), shown.FirstOrDefault());
    }

    private void Start()
    {
        // The host measures in the background and says when a baseline for this workspace is ready.
        usageChannel ??= context.Subscribe(ClaudeCodeContract.ContextUsage, change =>
        {
            if (change.WorkspaceId == workspaceId) LoadUsage(refresh: false);
        }, new StatusSnapshotParams(workspaceId));
        // The one way a change reaches every surface: whoever wrote the configuration through the host, this pane reads it again.
        configChannel ??= context.Subscribe(ClaudeCodeContract.ConfigChange, change =>
        {
            if (change.WorkspaceId is null || change.WorkspaceId == workspaceId) Dispatcher.UIThread.Post(Load);
        });
        mcpChannel ??= context.Subscribe(ClaudeCodeContract.McpStates, states => Dispatcher.UIThread.Post(() => ApplyStates(states)));
        LoadStates();
        Ui.ThemeChanged -= ThemeChanged;
        Ui.ThemeChanged += ThemeChanged;
        if (minute is null)
        {
            minute = new DispatcherTimer { Interval = ClaudeAutoRefresh.TickEvery };
            minute.Tick += (_, _) => auto.Tick();
            minute.Start();
        }
        chats.Start(workspaceId);
        Resolve(context.Host());
        watch ??= context.WatchHost(host =>
        {
            var (found, active) = Shown(host);
            return (found?.TabKey, found?.Title, found?.Agent?.Command, active?.TabKey, active?.Title);
        }, (_, _) => SessionMoved(SessionKey()));
        RenderScope();
        Load();
        LoadUsage(refresh: false);
    }

    private void ApplyStates(ClaudeMcpStates states)
    {
        if (states.WorkspaceId != workspaceId) return;
        statesTurn++;
        var key = PluginJson.Serialize(states);
        if (key == liveKey) return;
        liveKey = key;
        liveStates = states.Servers;
        if (surface == Surface.Capabilities) Render();
    }

    private int statesTurn;

    // A sign-in may already wait for the browser when the pane opens. A push that arrives first is newer than this read.
    private void LoadStates()
    {
        var (asked, turn) = (workspaceId, statesTurn);
        _ = Task.Run(async () =>
        {
            try
            {
                var found = await context.RequestAsync(ClaudeCodeContract.McpStatesSnapshot, new StatusSnapshotParams(asked));
                Dispatcher.UIThread.Post(() => { if (turn == statesTurn) foreach (var states in found) ApplyStates(states); });
            }
            catch (Exception failure) when (failure is not OperationCanceledException) { }
        });
    }

    private void ThemeChanged()
    {
        rendered = null;
        Render();
        ShowUsage();
    }

    private void ShowUsage() => usageView.Show(contextUsage);

    // The button turns while what the shown surface draws is being read or measured.
    private void Spin()
    {
        var measuring = surface == Surface.Context && (measureAsked || contextUsage?.Running == true || contextUsage is null && usagePending);
        var reading = surface switch
        {
            Surface.Account => account?.Reading == true,
            Surface.Context => configPending || nestedPending,
            Surface.Capabilities => configPending || serversPending,
            _ => configPending
        };
        refresh.Work = measuring ? "Measuring" : reading ? "Refreshing" : null;
    }

    // The button and the hourly tick are the same refresh: on the account surface it also asks Claude Code for fresh usage numbers.
    private void Refresh()
    {
        if (surface == Surface.Account) account?.Read(refresh: true);
        Load();
        if (surface == Surface.Context) LoadUsage(refresh: true);
        requestedAt = DateTimeOffset.UtcNow;
    }

    // The newer of the baseline's own stamp and our last request, so a failed refresh is not retried every minute.
    private DateTimeOffset? LastRead()
    {
        DateTimeOffset? measured = contextUsage?.MeasuredAt is { } stamp && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        return measured is null ? requestedAt : requestedAt is { } asked && asked > measured ? asked : measured;
    }

    // The host answers at once with what it has cached and measures in the background when that is missing or stale.
    private void LoadUsage(bool refresh)
    {
        var mine = ++usageGeneration;
        usagePending = true;
        measureAsked |= refresh;
        Spin();
        var owner = workspaceId;
        var tabKey = SessionTab;
        _ = Task.Run(async () =>
        {
            ClaudeContextUsage result;
            try { result = await context.RequestAsync(ClaudeCodeContract.ContextUsageGet, new ContextUsageParams(workspaceId) { TabKey = tabKey, Refresh = refresh }); }
            catch (Exception failure) { result = new(false) { Error = ClaudeParts.ErrorText(failure), Breakdown = contextUsage?.Breakdown }; }
            var key = PluginJson.Serialize(result.Breakdown);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (mine != usageGeneration)
                {
                    // A later read may have been answered before this request started the measurement, so ask once more.
                    if (refresh && owner == workspaceId) { measureAsked = false; LoadUsage(refresh: false); }
                    return;
                }
                usagePending = measureAsked = false;
                contextUsage = result;
                ShowUsage();
                Spin();
                if (!refresh) auto.Tick();
                if (key != memoryKey)
                {
                    memoryKey = key;
                    Render();
                }
            });
        });
    }

    // Every read is issued; a reply is applied only if no later read was issued after it, which is ordering, not a gate.
    private void Load()
    {
        var mine = ++generation;
        var tabKey = SessionTab;
        configPending = serversPending = true;
        Spin();
        LoadNestedRules(mine, tabKey);
        _ = Task.Run(async () =>
        {
            ClaudeConfigSnapshot result;
            try { result = await context.RequestAsync(ClaudeCodeContract.ConfigGet, new WorkspaceParams(workspaceId) { TabKey = tabKey }); }
            catch (Exception failure)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (mine != generation) return;
                    configPending = serversPending = false;
                    Spin();
                    if (failure is OperationCanceledException) return;
                    error = ClaudeParts.ErrorText(failure);
                    Render();
                });
                return;
            }
            var key = PluginJson.Serialize(result);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (mine != generation) return;
                configPending = false;
                snapshot = result;
                snapshotKey = key;
                error = null;
                RenderScope();
                Render();
                Spin();
            });
            // What Claude itself reaches beyond the files costs a health check, so it is asked after and never holds the pane.
            try
            {
                var listed = await context.RequestAsync(ClaudeCodeContract.McpList, new WorkspaceParams(workspaceId) { TabKey = tabKey });
                var capabilitiesKey = PluginJson.Serialize(listed);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (mine != generation) return;
                    reached = listed.Capabilities;
                    declaredStates = listed.Declared;
                    reachedKey = capabilitiesKey;
                    if (surface == Surface.Capabilities) Render();
                });
            }
            catch (Exception failure) when (failure is not OperationCanceledException) { }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (mine != generation) return;
                    serversPending = false;
                    Spin();
                });
            }
        });
    }

    // Searching the subfolders can take seconds, so it is asked on its own and never holds the pane. A newer read cancels it.
    private void LoadNestedRules(int mine, string? tabKey)
    {
        nestedRead?.Cancel();
        var token = (nestedRead = new()).Token;
        nestedPending = true;
        Spin();
        _ = Task.Run(async () =>
        {
            try
            {
                var found = await context.RequestAsync(ClaudeCodeContract.NestedRules, new WorkspaceParams(workspaceId) { TabKey = tabKey }, token);
                var key = found.Rules.Count + found.Problems.Count == 0 ? "" : PluginJson.Serialize(found);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (mine != generation) return;
                    nested = found;
                    nestedKey = key;
                    if (surface == Surface.Context) Render();
                });
            }
            catch (Exception failure) when (failure is not OperationCanceledException) { }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (mine != generation) return;
                    nestedPending = false;
                    Spin();
                });
            }
        });
    }

    /// <summary>Shows one of the four tabs the Agent pane offers; the pane draws no switcher of its own.</summary>
    internal void ShowTab(AgentPaneTab tab)
    {
        var next = (Surface)(int)tab;
        if (next == surface) return;
        surface = next;
        RenderScope();
        Render();
        Spin();
    }

    private static TextBlock Wrapped(TextBlock text) { text.TextWrapping = TextWrapping.Wrap; return text; }

    private void RenderScope()
    {
        var tokens = chatSession is null ? null : AgentSessionWords.ChatTokens(chats.Header?.Usage.ContextTokens, chats.Header?.Usage.ContextWindow);
        var chatTitle = chatSession is null ? null : chats.Header?.Title;
        var key = (surface, session?.TabKey, session?.Title, activeTab?.Title, snapshot?.Root, chatSession, chatTitle, tokens);
        if (renderedScope == key) return;
        renderedScope = key;
        scopeBlock.Children.Clear();
        scopeBlock.IsVisible = surface == Surface.Context;
        scopeBlock.Tag = session is not null ? "session" : chatSession is not null ? "chat" : "workspace";
        if (session is not null)
        {
            scopeBlock.Children.Add(RefreshSlot.Title(Wrapped(Ui.Text(AgentSessionWords.Tab("Claude", session.Title), Ui.Muted, 13))));
            scopeBlock.Children.Add(new PathLine { Path = snapshot?.Root });
        }
        else if (chatSession is not null)
        {
            scopeBlock.Children.Add(RefreshSlot.Title(Wrapped(Ui.Text(AgentSessionWords.Chat("Claude", chatTitle), Ui.Muted, 13))));
            scopeBlock.Children.Add(new PathLine { Path = snapshot?.Root });
            if (tokens is not null)
            {
                var line = Ui.Note(tokens, Ui.Muted, 12);
                line.Name = "ClaudeChatTokens";
                scopeBlock.Children.Add(line);
            }
        }
        else
        {
            scopeBlock.Children.Add(RefreshSlot.Title(Wrapped(Ui.Text(activeTab is not null ? $"No Claude in tab {TabNames.Quote(activeTab.Title)}" : AgentSessionWords.NoSession, Ui.Muted, 13))));
            scopeBlock.Children.Add(Ui.Note(AgentSessionWords.WouldLoad, Ui.Hint, 12));
        }
        var rightClick = Ui.Text("Right-click to turn off tool/skill to save tokens", Ui.Hint, 12);
        rightClick.Name = "ClaudeContextHint";
        scopeBlock.Children.Add(rightClick);
    }

    private void OpenSource(string path, IReadOnlyList<string>? keyPath) =>
        _ = context.Editors.OpenAsync(workspaceId, path, keyPath is null ? null : new EditorOpenOptions { KeyPath = keyPath }).AsTask()
            .ContinueWith(_ => { }, TaskScheduler.Default);

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    private async void Edit(PendingEdit pending)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is not { } owner) return;
        await ReviewDialogs.EditAsync(context, owner, workspaceId, SessionTab, pending);
    }

    private void Render()
    {
        var key = (surface, snapshotKey, nestedKey, reachedKey + liveKey, error, settingsQuery, memoryKey, chatSession is not null);
        if (rendered == key) return;
        rendered = key;
        (surface == Surface.Context ? headerHost : bodyHost).Take(refresh);
        headerHost.IsVisible = surface == Surface.Context;
        notices.Children.Clear();
        if (error is not null)
        {
            var text = ClaudeParts.Wrapped(error, Ui.Danger, 13);
            text.Name = "ClaudeConfigError";
            text.Margin = new Thickness(8, 4);
            notices.Children.Add(text);
        }
        var below = surface == Surface.Context && nested?.Root == snapshot?.Root ? nested : null;
        foreach (var problem in (snapshot?.Problems ?? []).Concat(below?.Problems ?? []))
        {
            var row = new DockPanel { Name = "ClaudeConfigProblem", Tag = problem.Severity, Margin = new Thickness(8, 4) };
            var icon = problem.Severity == ClaudeProblemSeverity.Warning ? Ui.Icon("alertWarning", Ui.Warning, 14) : Ui.Icon("alertInfo", Ui.Info, 14);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(0, 2, 4, 0);
            SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var column = new StackPanel();
            column.Children.Add(Ui.Text(problem.Title, Ui.TextBrush, 13));
            column.Children.Add(ClaudeParts.Wrapped(problem.Detail));
            if (problem.Path is { } path) column.Children.Add(ClaudeParts.SourceButton(path, null, OpenSource));
            row.Children.Add(column);
            notices.Children.Add(row);
        }
        body.Content = snapshot is null
            ? Padded(new RefreshSlot(Ui.Note("Reading configuration…", Ui.Muted, 13)))
            : surface switch
            {
                Surface.Context => ContextSurface(WithNestedRules(snapshot.Context, below?.Rules ?? [])),
                Surface.Settings => ClaudeSettingsSurface.Create(this, snapshot),
                Surface.Account => Account(),
                _ => new ClaudeCapabilitiesSurface(this, ClaudeCapabilitiesSurface.WithStates([.. snapshot.Capabilities, .. reached], declaredStates, liveStates)).View
            };
    }

    RefreshSlot? IClaudeCapabilityHost.RefreshSlot() => new();

    private ClaudeAccountSurface Account()
    {
        if (account is not null) return account;
        account = new ClaudeAccountSurface(context) { Name = "ClaudeAccount", Spacing = 16, Margin = new Thickness(8) };
        account.ReadingChanged += Spin;
        account.Read(refresh: false);
        return account;
    }

    private static Control Padded(Control child)
    {
        child.Margin = new Thickness(8);
        return child;
    }

    private static Button Offer(string name, string title, string description, Action open) => AgentContextList.Offer(name, title, description, open);

    // The size column docks right and is measured first, so the left column only gets what is left: the name ellipsizes
    // within it and the badge wraps below the name instead of running under the size.
    private static Border SizeColumn(Control size) => AgentContextList.SizeColumn(size, "ClaudeContextSize");

    private static WrapPanel Title(string label, bool denied = false) => AgentContextList.Title(label, "ClaudeContextTitle", "ClaudeContextName", denied);

    // Tokens as /context counts them; nothing else, since only tokens take up the window.
    // "1 token", "23.2k tokens", or "tok"/"toks" when the row is narrow.
    private static Control Measure(long tokens, IBrush color, string suffix = "") =>
        new TokenAmount(ClaudeContextUsageView.Tokens(tokens), tokens, color, suffix) { Name = "ClaudeContextTokens", VerticalAlignment = VerticalAlignment.Center };

    // Until a baseline exists there is no count to show.
    private static Control Unmeasured()
    {
        var pending = ClaudeParts.Code("…", Ui.Hint);
        ToolTip.SetTip(pending, "Measuring with claude /context");
        return pending;
    }

    private static Control NotReported()
    {
        var text = Ui.Text("—", Ui.Hint, 11);
        text.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(text, "/context does not report a size for each built-in tool");
        return text;
    }

    // A row the user turned off: said in words at the right, where the size would be, at the same 11px as the dash it replaces.
    private static Control Denied(string? tip = null)
    {
        var text = Ui.Text("Denied", Ui.Danger, 11);
        text.Name = "ClaudeContextDenied";
        text.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(text, tip ?? "Turned off in the Claude Code settings");
        return text;
    }

    private static Control NotLoaded()
    {
        var text = Ui.Text("not loaded", Ui.Hint, 11);
        text.Name = "ClaudeContextNotLoaded";
        text.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(text, "/context does not list this file for a fresh session here");
        return text;
    }

    // The built-in tools the tools reference names that a user can hide with a bare deny rule. EndConversation (cannot be
    // removed) and ToolSearch (loads the deferred MCP tools) are left out on purpose.
    internal static readonly string[] BuiltInTools =
    [
        "Agent", "AskUserQuestion", "Bash", "CronCreate", "CronDelete", "CronList", "Edit", "EnterPlanMode", "EnterWorktree", "Glob", "Grep",
        "ListMcpResourcesTool", "LSP", "Monitor", "NotebookEdit", "Read", "ReadMcpResourceTool", "Skill", "TodoWrite", "WebFetch", "WebSearch", "Workflow", "Write"
    ];

    /// <summary>
    /// One context-menu entry of a Context row: its label and the edit the review dialog then reviews. An entry of a denied
    /// row (Off) either removes one denial in the file that holds it or, with no edit, opens that file at the entry (Where).
    /// </summary>
    internal sealed record RowAction(string Label, PendingEdit? Edit, bool Off = false)
    {
        public ClaudeConfigOrigin? Where { get; init; }
        /// <summary>Anything else the entry does: open, reveal or delete the row's file. An entry with no edit, place or run only informs.</summary>
        public Action? Run { get; init; }
    }

    /// <summary>
    /// The file entries of a skill or command row: open its file, show it in the file manager and delete it, for the user's
    /// and the project's own. A plugin's, a bundled or an only-reported skill says where it comes from instead.
    /// </summary>
    internal static List<RowAction> EntryActions(BaselineEntry entry, IReadOnlyList<ClaudeSkillFile> files, string? revealLabel,
        Action<string> open, Action<string> reveal, Action<ClaudeEntryKind, string, string> delete)
    {
        if (!entry.Key.StartsWith("skills/", StringComparison.Ordinal) || entry.Children.Count > 0) return [];
        var name = entry.Key["skills/".Length..];
        // The row's Source says whose it is: a user and a project skill may share a name, and delete must take the right one.
        if (files.FirstOrDefault(file => file.Name == name && file.Scope is ClaudeConfigScope.User or ClaudeConfigScope.Project && ClaudeDenials.ScopeSource(file.Scope) == entry.Tip) is { } own)
        {
            var folder = System.IO.Path.GetDirectoryName(own.Path)!;
            var skill = System.IO.Path.GetFileName(own.Path) == "SKILL.md" && System.IO.Path.GetFileName(folder) == own.Key;
            var target = skill ? folder : own.Path;
            List<RowAction> actions = [new(skill ? "Open SKILL.md" : "Open command file", null) { Run = () => open(own.Path) }];
            if (revealLabel is not null) actions.Add(new(revealLabel, null) { Run = () => reveal(target) });
            actions.Add(new(skill ? "Delete skill…" : "Delete command…", null) { Run = () => delete(skill ? ClaudeEntryKind.Skill : ClaudeEntryKind.Command, target, name) });
            return actions;
        }
        var source = entry.Tip ?? "";
        var from = source.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase) && name.Contains(':') ? $"From the plugin {name[..name.IndexOf(':')]}"
            : source is "Built-in" or "" ? "Built into Claude Code" : $"From {source}, as Claude Code reports it";
        return [new(from + ": it cannot be deleted here", null)];
    }

    // Claude Code writes a server's name into tool names with every "." and space as "_".
    internal static string ServerToolPrefix(string server) => "mcp__" + server.Replace('.', '_').Replace(' ', '_');

    private const string RestartNote = "Sessions you start afterwards use this. A session that is already running may keep what it loaded.";

    /// <summary>
    /// What a Context row can turn off, from the documented switches only: a skill through <c>skillOverrides</c> under its
    /// folder's name (a plugin's skill through a <c>Skill(name)</c> deny rule, since overrides skip plugin skills), an MCP
    /// server or tool and a built-in tool through <c>permissions.deny</c>. Rows that cannot be turned off, like the system
    /// prompt, get none. A denied row offers one entry per denial: removing exactly that entry from the file that holds it,
    /// or, for a file the pane does not write (managed settings, <c>~/.claude.json</c>) or a list it has no edit for, opening it there.
    /// </summary>
    internal static List<RowAction> RowActions(BaselineEntry entry, ClaudeDenials denials)
    {
        List<RowAction> Back(string noun, string name, IReadOnlyList<ClaudeDenial> found) =>
        [
            .. found.Select(denial => ClaudeDenials.Removal(denial) is { } removal
                ? new RowAction(found.Count == 1 && IsExact(denial, name) ? $"Turn {noun} back on…" : $"Turn back on: remove {ClaudeDenials.Describe(denial)}…",
                    new(removal, $"Turn \"{name}\" back on", RestartNote) { Scope = ClaudeDenials.WritableScope(denial) }, Off: true)
                : new RowAction($"Denied by {ClaudeDenials.Describe(denial)}: open it", null, Off: true) { Where = denial.Origin })
        ];
        RowAction Off(string noun, ClaudeEdit edit, string name) => new($"Turn off this {noun}…", new(edit, $"Turn off \"{name}\"", RestartNote));
        if (entry.Key.StartsWith("skills/", StringComparison.Ordinal))
        {
            var name = entry.Key["skills/".Length..];
            var plugin = entry.Tip?.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase) == true;
            if (denials.Skill(name, plugin, entry.Tip) is { Count: > 0 } found) return Back("skill", name, found);
            // A plugin's skill file is read-only, but the skill can still be denied by rule.
            return [plugin ? Off("skill", new DenyToolEdit($"Skill({name})", true), name) : Off("skill", new SkillEdit(denials.OverrideKey(name, entry.Tip), false), name)];
        }
        if (entry.Key.StartsWith("mcp-tools/", StringComparison.Ordinal))
        {
            var rest = entry.Key["mcp-tools/".Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
                return denials.Server(rest) is { Count: > 0 } found ? Back("MCP server", rest, found) : [Off("MCP server", new DenyToolEdit(ServerToolPrefix(rest) + "__*", true), rest)];
            if (entry.Tip is not { } tool) return [];
            return denials.Tool(tool, rest[..slash]) is { Count: > 0 } denied ? Back("MCP tool", tool, denied) : [Off("MCP tool", new DenyToolEdit(tool, true), tool)];
        }
        if (entry.Key.StartsWith("system-tools/", StringComparison.Ordinal))
            return denials.Tool(entry.Label) is { Count: > 0 } found ? Back("tool", entry.Label, found) : [Off("tool", new DenyToolEdit(entry.Label, true), entry.Label)];
        return [];
    }

    // The entry the row's own "Turn off" writes, so its way back reads the same.
    private static bool IsExact(ClaudeDenial denial, string name) => denial.Kind != ClaudeDenialKind.Rule || denial.Rule == name || denial.Rule == $"Skill({name})" ||
        denial.Rule == ServerToolPrefix(name) + "__*";

    /// <summary>
    /// The SKILL.md each skill name of the Context table opens, read from the snapshot's capabilities: a plugin's skills from
    /// the files its manifest declares (named <c>plugin:skill</c>), user and project skills from their folder. A skill with
    /// no file on disk, such as one compiled into Claude Code, is absent.
    /// </summary>
    internal static Dictionary<string, string> SkillFiles(IReadOnlyList<ClaudeCapability> capabilities, IReadOnlyList<ClaudeSkillFile>? skillFiles = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        // By the name /context lists: a skill whose SKILL.md names it otherwise, and a command by its path.
        foreach (var file in skillFiles ?? []) files.TryAdd(file.Name, file.Path);
        foreach (var item in capabilities)
        {
            if (item.Kind == ClaudeCapabilityKind.Skill && item.Origin.Path is { } folder) files.TryAdd(item.Name, System.IO.Path.Combine(folder, "SKILL.md"));
            foreach (var part in item.Parts ?? [])
                if (part.Kind == ClaudePluginPartKind.Skill && part.Path is { } file) files.TryAdd(part.Name, file);
        }
        return files;
    }

    private ClaudeDenials rowDenials = ClaudeDenials.None;
    private Dictionary<string, string> rowSkillFiles = [];

    // Suffix follows the count, as " if loaded" on a server whose tools /context counts whether loaded or deferred.
    // Absent: /context did not list it (it is denied), so its 0 tokens are not a measurement.
    internal sealed record BaselineEntry(string Key, string Label, string Icon, long Tokens, IReadOnlyList<BaselineEntry> Children, string? Tip = null, string Suffix = "", bool Absent = false);

    // Rows the user opened, by key, so a re-render keeps them open.
    private readonly HashSet<string> expandedRows = [];

    // Marketplaces (and the group without one) the user folded in the capabilities surface; all start open.
    private readonly HashSet<string> collapsedGroups = [];

    // /context's categories that a fresh session pays for, besides the memory files listed above: deferred tools load
    // only when searched for, free space and the autocompact reserve are not content, and the one message is /context itself.
    internal static List<BaselineEntry> BaselineRows(ClaudeContextBreakdown breakdown, long? claudePrompt, ClaudeDenials? denials = null,
        IEnumerable<ClaudeContextItem>? knownSkills = null, IEnumerable<string>? knownServers = null)
    {
        var rows = new List<BaselineEntry>();
        // What settings deny and /context therefore left out stays listed, as denied, in the group it belongs to.
        var absent = AbsentDenied(breakdown, denials ?? ClaudeDenials.None, knownSkills ?? [], knownServers ?? []);
        var absentNames = absent.Skills.Concat(absent.Tools).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<ClaudeContextItem> mcpTools = [.. breakdown.McpTools, .. absent.Tools];
        var skills = breakdown.Skills.Concat(absent.Skills);
        // The "MCP tools" category counts the tools loaded at start; /context's tool table lists every tool, deferred
        // ones included, so a server's subtotal is what all its tools would cost and can exceed the category.
        var deferredMcp = breakdown.Categories.FirstOrDefault(category => category.Name == "MCP tools (deferred)")?.Tokens ?? 0;
        static string ToolLabel(string tool, string server) =>
            tool.StartsWith("mcp__" + server + "__", StringComparison.Ordinal) ? tool[(server.Length + 7)..]
            : tool.StartsWith(ServerToolPrefix(server) + "__", StringComparison.Ordinal) ? tool[(ServerToolPrefix(server).Length + 2)..] : tool;
        var servers = mcpTools.GroupBy(tool => tool.Source).Select(group => (Name: group.Key, Tools: group.ToList()))
            .Concat(absent.Servers.Where(server => mcpTools.All(tool => tool.Source != server)).Select(server => (Name: server, Tools: new List<ClaudeContextItem>())));
        BaselineEntry McpRow(long loaded) => new("mcp-tools", "MCP tools", "server", loaded,
            [.. servers.OrderBy(server => absent.Servers.Contains(server.Name)).ThenByDescending(server => server.Tools.Sum(tool => tool.Tokens)).Select(server =>
                new BaselineEntry("mcp-tools/" + server.Name, server.Name, "server", server.Tools.Sum(tool => tool.Tokens),
                    [.. server.Tools.OrderBy(tool => absentNames.Contains(tool.Name)).ThenByDescending(tool => tool.Tokens).Select(tool => new BaselineEntry("mcp-tools/" + server.Name + "/" + tool.Name,
                        ToolLabel(tool.Name, server.Name), "code", tool.Tokens, [], tool.Name, Absent: absentNames.Contains(tool.Name)))],
                    deferredMcp > 0 ? "What all of this server's tools cost if loaded. Deferred tools load only when Claude searches for them." : null,
                    deferredMcp > 0 ? " if loaded" : "", absent.Servers.Contains(server.Name)))],
            deferredMcp > 0 ? $"Tools loaded at start. Deferred tools take {ClaudeContextUsageView.Tokens(deferredMcp)} tokens more: they load only when Claude searches for them." : null);
        // With every MCP tool deferred /context prints no "MCP tools" category; the row still lists the servers, at 0 loaded.
        var anyLoaded = breakdown.Categories.Any(category => category.Name == "MCP tools");
        foreach (var category in breakdown.Categories)
        {
            var name = category.Name;
            if (name == "MCP tools (deferred)" && !anyLoaded)
            {
                rows.Add(McpRow(0));
                continue;
            }
            if (name is "Memory files" or "Messages" or "Free space" || name.EndsWith("(deferred)", StringComparison.Ordinal) ||
                name.StartsWith("Autocompact", StringComparison.Ordinal)) continue;
            rows.Add(name switch
            {
                "System prompt" => new("system-prompt", "Claude Code system prompt", "robot", Math.Max(0, claudePrompt ?? category.Tokens), [],
                    "Claude Code's own prompt; tereditor's appended instructions are counted on their own row"),
                "System tools" => new("system-tools", "Built-in tools", "terminal", category.Tokens,
                    [.. BuiltInTools.Select(tool => new BaselineEntry("system-tools/" + tool, tool, "terminal", -1, [], tool))],
                    "/context reports one total for these. Turning a tool off removes its definition from Claude's context."),
                "MCP tools" => McpRow(category.Tokens),
                "MCP server instructions" => new("mcp-instructions", "MCP server instructions", "book", category.Tokens, []),
                "Skills" => new("skills", "Skills", "sparkling", category.Tokens, SkillRows(skills, absentNames)),
                _ => new(name, name, "box", category.Tokens, [])
            });
        }
        // Every MCP tool or every skill denied: /context prints no category at all, and the group still lists them, at 0.
        if ((absent.Tools.Count > 0 || absent.Servers.Count > 0) && !rows.Any(row => row.Key == "mcp-tools"))
        {
            var at = rows.FindIndex(row => row.Key == "system-tools");
            rows.Insert(at < 0 ? rows.Count : at + 1, McpRow(0));
        }
        if (absent.Skills.Count > 0 && !rows.Any(row => row.Key == "skills"))
            rows.Add(new("skills", "Skills", "sparkling", 0, SkillRows(skills, absentNames)));
        return rows;
    }

    // A plugin's skills are named "plugin:skill": they sit together under one row for the plugin, the rest (user and project skills) stay loose.
    // The order is by size, a plugin by what all its skills take.
    // A denied skill /context left out follows the ones that load, in its own group.
    private static BaselineEntry[] SkillRows(IEnumerable<ClaudeContextItem> skills, IReadOnlySet<string> absent)
    {
        var entries = new List<BaselineEntry>();
        foreach (var plugin in skills.GroupBy(skill => skill.Name.Contains(':') ? skill.Name[..skill.Name.IndexOf(':')] : ""))
        {
            if (plugin.Key.Length == 0)
                entries.AddRange(plugin.Select(skill => new BaselineEntry("skills/" + skill.Name, skill.Name, "sparkling", skill.Tokens, [], skill.Source, Absent: absent.Contains(skill.Name))));
            else
                entries.Add(new("skills-plugin/" + plugin.Key, plugin.Key, "puzzle", plugin.Sum(skill => skill.Tokens),
                    [.. plugin.OrderBy(skill => absent.Contains(skill.Name)).ThenByDescending(skill => skill.Tokens).Select(skill =>
                        new BaselineEntry("skills/" + skill.Name, skill.Name[(plugin.Key.Length + 1)..], "sparkling", skill.Tokens, [], skill.Source, Absent: absent.Contains(skill.Name)))],
                    "Skills from the plugin " + plugin.Key, Absent: plugin.All(skill => absent.Contains(skill.Name))));
        }
        return [.. entries.OrderBy(entry => entry.Absent).ThenByDescending(entry => entry.Tokens)];
    }

    /// <summary>The denied skills, MCP tools and servers <c>/context</c> did not list, each at 0 tokens.</summary>
    internal sealed record AbsentItems(IReadOnlyList<ClaudeContextItem> Skills, IReadOnlyList<ClaudeContextItem> Tools, IReadOnlySet<string> Servers);

    /// <summary>
    /// The denied items <c>/context</c> left out. Candidates: what an earlier run listed, the skill files and servers the
    /// snapshot knows, and what a denial names outright (a bundled skill no file describes). Only denied ones are kept: an
    /// item that is missing for another reason is not this table's to show.
    /// </summary>
    internal static AbsentItems AbsentDenied(ClaudeContextBreakdown breakdown, ClaudeDenials denials, IEnumerable<ClaudeContextItem> knownSkills, IEnumerable<string> knownServers)
    {
        static bool IsPlugin(string source) => source.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase);
        var listedSkills = breakdown.Skills.Select(skill => skill.Name).ToHashSet(StringComparer.Ordinal);
        var named = denials.NamedSkills().Select(name => new ClaudeContextItem(name, name.Contains(':') ? $"Plugin ({name[..name.IndexOf(':')]})" : "Built-in", 0));
        var skills = breakdown.EarlierSkills.Concat(knownSkills).Concat(named).DistinctBy(skill => skill.Name)
            .Where(skill => !listedSkills.Contains(skill.Name) && denials.Skill(skill.Name, IsPlugin(skill.Source), skill.Source).Count > 0)
            .Select(skill => skill with { Tokens = 0 }).ToList();
        var listedServers = breakdown.McpTools.Select(tool => tool.Source).ToHashSet(StringComparer.Ordinal);
        var candidates = breakdown.EarlierMcpTools.Select(tool => tool.Source).Concat(knownServers).Distinct(StringComparer.Ordinal).ToList();
        // A rule names a server by its tool prefix ("." and space as "_"); a server known by its real name stands for it.
        bool Known(string name) => candidates.Concat(listedServers).Any(known => known == name || ServerToolPrefix(known) == "mcp__" + name);
        candidates.AddRange(denials.NamedServers().Where(name => !Known(name)).Distinct(StringComparer.Ordinal));
        var everyServer = listedServers.Concat(candidates).Distinct(StringComparer.Ordinal).ToList();
        // A tool rule's server is the known one whose prefix it starts with, else the name before its second "__".
        string ServerOf(string tool) => everyServer.FirstOrDefault(server => tool.StartsWith(ServerToolPrefix(server) + "__", StringComparison.Ordinal)) ?? tool[5..tool.IndexOf("__", 5, StringComparison.Ordinal)];
        var ruled = denials.NamedTools().Select(tool => new ClaudeContextItem(tool, ServerOf(tool), 0));
        var listedTools = breakdown.McpTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var tools = breakdown.EarlierMcpTools.Concat(ruled).DistinctBy(tool => tool.Name)
            .Where(tool => !listedTools.Contains(tool.Name) && denials.Tool(tool.Name, tool.Source).Count > 0)
            .Select(tool => tool with { Tokens = 0 }).ToList();
        // An absent server stays when it is denied, or when a tool of it is: with its only tool denied it drops out too.
        var servers = candidates.Concat(tools.Select(tool => tool.Source)).Where(server => !listedServers.Contains(server) &&
            (denials.Server(server).Count > 0 || tools.Any(tool => tool.Source == server))).ToHashSet(StringComparer.Ordinal);
        return new(skills, tools, servers);
    }

    /// <summary>Adds the row's context menu. Every row kind (tool, skill, MCP server, plugin) shows nothing on hover: its actions are in the right-click menu only.</summary>
    internal static void AttachRowActions(DockPanel line, IReadOnlyList<RowAction> actions, Action<PendingEdit> edit, Action<ClaudeConfigOrigin>? open = null)
    {
        if (actions.Count == 0) return;
        var menu = new ContextMenu { Name = "ClaudeContextRowMenu", Placement = PlacementMode.Pointer };
        foreach (var action in actions)
        {
            var item = Ui.Menu(action.Label, () =>
            {
                if (action.Edit is { } pending) edit(pending);
                else if (action.Where is { } where) open?.Invoke(where);
                else action.Run?.Invoke();
            });
            item.IsEnabled = action.Edit is not null || action.Where is not null || action.Run is not null;
            menu.Items.Add(item);
        }
        line.ContextMenu = menu;
        var title = line.Children[^1];
        line.Children.Remove(title);
        var named = title is DockPanel { Name: "ClaudeContextNamed" } existing ? existing : new DockPanel { Name = "ClaudeContextNamed", Children = { title } };
        named.HorizontalAlignment = HorizontalAlignment.Left;
        line.Children.Add(named);
    }

    /// <summary>A left click on the name of a built-in tool's row, or of a bundled skill's row (one with no file), opens its docs page; other rows get nothing.</summary>
    internal static void AttachToolLink(DockPanel line, BaselineEntry entry, bool denied, Action<string> open, bool hasFile = false)
    {
        var url = entry.Key.StartsWith("system-tools/", StringComparison.Ordinal) ? ClaudeToolDocs.Url(entry.Key["system-tools/".Length..])
            : entry.Key.StartsWith("skills/", StringComparison.Ordinal) && entry.Children.Count == 0 && !hasFile ? ClaudeSkillDocs.Url(entry.Key["skills/".Length..]) : null;
        if (url is null) return;
        AttachNameLink(line, denied, entry.Label + ": open its docs", () => open(url));
    }

    // Only the row's name is the link: the hand cursor, the hover look and the click stay on it, never on the space around it.
    // A turned-off row keeps its struck-through look.
    internal static void AttachNameLink(DockPanel line, bool denied, string tip, Action open)
    {
        var name = line.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Name == "ClaudeContextName");
        name.Background = Brushes.Transparent;
        if (denied) name.Cursor = new Cursor(StandardCursorType.Hand); else HoverLink.Apply(name);
        ToolTip.SetTip(name, tip);
        name.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(name).Properties.IsLeftButtonPressed) return;
            open();
            args.Handled = true;
        };
    }

    // The same row as a file's: tokens docked right, a glyph, the name. A row with parts keeps its glyph, adds a
    // chevron after its name and opens them below it, indented a step.
    private void AddBaselineRow(Panel list, BaselineEntry entry, int depth)
    {
        var open = expandedRows.Contains(entry.Key);
        var actions = RowActions(entry, rowDenials);
        var line = BaselineLine(entry, depth, open, denied: IsOff(actions), DeniedTip(entry, rowDenials));
        actions = [.. actions, .. EntryActions(entry, snapshot?.Skills ?? [], context.RevealLabel(), file => OpenSource(file, null), Reveal, DeleteEntry)];
        list.Children.Add(line);
        AttachRowActions(line, actions, Edit, where => OpenSource(where.Path!, where.KeyPath));
        var skillHasFile = entry.Key.StartsWith("skills/", StringComparison.Ordinal) && rowSkillFiles.ContainsKey(entry.Key["skills/".Length..]);
        AttachToolLink(line, entry, IsOff(actions), url => TopLevel.GetTopLevel(line)?.Launcher.LaunchUriAsync(ClaudeSkillDocs.ToUri(url)), skillHasFile);
        if (entry.Key.StartsWith("skills/", StringComparison.Ordinal) && entry.Children.Count == 0 && rowSkillFiles.TryGetValue(entry.Key["skills/".Length..], out var skillFile))
            AttachNameLink(line, IsOff(actions), entry.Label + "\n" + skillFile, () => OpenSource(skillFile, null));
        if (entry.Children.Count == 0) return;
        var parts = new StackPanel { Name = "ClaudeContextBaselineParts", Tag = entry.Key, IsVisible = open };
        foreach (var child in entry.Children) AddBaselineRow(parts, child, depth + 1);
        list.Children.Add(parts);
        line.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(line).Properties.IsLeftButtonPressed) return;
            var nowOpen = !parts.IsVisible;
            if (nowOpen) expandedRows.Add(entry.Key); else expandedRows.Remove(entry.Key);
            parts.IsVisible = nowOpen;
            line.GetLogicalDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(path => path.Name == "ClaudeContextChevron").Data = Geometry.Parse(nowOpen ? "M 3,5 L 7,9 L 11,5" : "M 5,3 L 9,7 L 5,11");
            args.Handled = true;
        };
    }

    // One row's line. The name trims with an ellipsis (its tooltip has it whole) so it never runs under the chevron
    // or the count: the chevron docks right inside a left-aligned panel, so it follows a short name and holds its
    // place at the end of the name's room when the name is long.
    /// <summary>Whether the row's one action is the way back, so the row is turned off.</summary>
    internal static bool IsOff(IReadOnlyList<RowAction> actions) => actions.Any(action => action.Off);

    /// <summary>The tooltip of a denied row's "Denied": every entry that denies it, and whether /context still counts it.</summary>
    internal static string? DeniedTip(BaselineEntry entry, ClaudeDenials denials)
    {
        var found = entry.Key.StartsWith("skills/", StringComparison.Ordinal)
            ? denials.Skill(entry.Key["skills/".Length..], entry.Tip?.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase) == true, entry.Tip)
            : entry.Key.StartsWith("mcp-tools/", StringComparison.Ordinal) && entry.Key["mcp-tools/".Length..] is var rest
                ? rest.IndexOf('/') is var slash and >= 0 ? entry.Tip is { } tool ? denials.Tool(tool, rest[..slash]) : [] : denials.Server(rest)
            : entry.Key.StartsWith("system-tools/", StringComparison.Ordinal) ? denials.Tool(entry.Label) : [];
        if (found.Count == 0) return null;
        var lines = string.Join("\n", found.Select(denial => "Denied by " + ClaudeDenials.Describe(denial)));
        return lines + (entry.Absent ? "\nClaude Code leaves it out of /context, so it takes no tokens." : "") + "\nRight-click to turn it back on.";
    }

    internal static DockPanel BaselineLine(BaselineEntry entry, int depth, bool open, bool denied = false, string? deniedTip = null)
    {
        var line = new DockPanel { Name = "ClaudeContextBaseline", Tag = entry.Key, Margin = new Thickness(8 + depth * 16, 4, 8, 4), Background = Brushes.Transparent };
        line.Children.Add(SizeColumn(denied ? Denied(deniedTip) : entry.Tokens < 0 ? NotReported() : Measure(entry.Tokens, Ui.Muted, entry.Suffix)));
        var glyph = Ui.Icon(entry.Icon, denied ? Ui.Muted : Ui.Hint, 14);
        glyph.Margin = new Thickness(0, 0, 8, 0);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        SetDock(glyph, Dock.Left);
        line.Children.Add(glyph);
        var title = Title(entry.Label, denied);
        ToolTip.SetTip(title.Children[0], entry.Label);
        if (entry.Children.Count > 0)
        {
            var chevron = new Avalonia.Controls.Shapes.Path
            {
                Name = "ClaudeContextChevron",
                Data = Geometry.Parse(open ? "M 3,5 L 7,9 L 11,5" : "M 5,3 L 9,7 L 5,11"),
                Width = 14,
                Height = 14,
                Stroke = Ui.Muted,
                StrokeThickness = 1.5,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            line.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            SetDock(chevron, Dock.Right);
            line.Children.Add(new DockPanel { Name = "ClaudeContextNamed", HorizontalAlignment = HorizontalAlignment.Left, Children = { chevron, title } });
        }
        else line.Children.Add(title);
        if (entry.Tip is not null) ToolTip.SetTip(line, entry.Tip);
        return line;
    }

    // Subfolder rules follow the rules loaded at start, ahead of memory and the appended prompt.
    private static IReadOnlyList<ClaudeContextLayer> WithNestedRules(IReadOnlyList<ClaudeContextLayer> layers, IReadOnlyList<ClaudeContextLayer> rules)
    {
        var all = layers.ToList();
        var at = all.FindIndex(layer => layer.Kind is ClaudeContextKind.Memory or ClaudeContextKind.SystemPrompt);
        all.InsertRange(at < 0 ? all.Count : at, rules);
        return all;
    }

    private static readonly AgentContextNames ClaudeNames = AgentContextNames.For("Claude");

    private Control ContextSurface(IReadOnlyList<ClaudeContextLayer> layers)
    {
        (usageView.Parent as Panel)?.Children.Remove(usageView);
        ShowUsage();
        if (layers.Count == 0)
        {
            var empty = new StackPanel();
            empty.Children.Add(usageView);
            empty.Children.Add(Padded(Ui.Note("No instruction files reach this workspace.", Ui.Muted, 13)));
            return empty;
        }
        var list = new StackPanel();
        list.Children.Add(usageView);
        // /context's memory table, keyed by the host-normalised path; null until a baseline exists, so nothing says "not loaded" early.
        var measured = contextUsage?.Breakdown?.MemoryFiles;
        var memoryTokens = (measured ?? []).GroupBy(file => file.Name).ToDictionary(group => group.Key, group => group.First().Tokens);
        var hasProjectInstructions = layers.Any(layer => layer.Kind == ClaudeContextKind.Instructions && layer.Origin.Scope == ClaudeConfigScope.Project &&
            !layer.Path.Contains("/.claude/", StringComparison.Ordinal) && !layer.Path.Contains("\\.claude\\", StringComparison.Ordinal));
        if (!hasProjectInstructions)
            list.Children.Add(Offer("ClaudeOfferProjectMd", "Add CLAUDE.md", "Shared instructions for everyone on this project. Commit it and it stays with the repo.",
                () => Edit(new(new FileEdit(ClaudeFileTemplate.ProjectInstructions), "Create CLAUDE.md"))));
        if (!layers.Any(layer => layer.Path.EndsWith("CLAUDE.local.md", StringComparison.Ordinal)))
            list.Children.Add(Offer("ClaudeOfferLocalMd", "Add CLAUDE.local.md", "Local instructions, like which toolchain to use on this machine.",
                () => Edit(new(new FileEdit(ClaudeFileTemplate.ProjectLocalInstructions), "Create CLAUDE.local.md"))));
        if (!layers.Any(layer => layer is { Kind: ClaudeContextKind.Rules, Folder: null, Origin.Scope: ClaudeConfigScope.Project }))
            list.Children.Add(Offer("ClaudeOfferRule", "Add a rule", "A rule is an instruction file that loads in every session or only for some files.",
                () => Edit(new(new FileEdit(ClaudeFileTemplate.ProjectRule), "Create .claude/rules/general.md"))));
        // The appended prompt is not a memory file: /context folds it into the system prompt, and the host measures it
        // as the difference against a run without it. With several appended files the first row carries their sum.
        var appended = contextUsage?.Breakdown?.AppendedPromptTokens;
        var appendedRow = layers.FirstOrDefault(layer => layer.Kind == ClaudeContextKind.SystemPrompt);
        var breakdown = contextUsage?.Breakdown;
        var claudePrompt = breakdown?.Categories.FirstOrDefault(category => category.Name == "System prompt")?.Tokens is { } systemTokens
            ? systemTokens - (appendedRow is not null ? appended ?? 0 : 0) : (long?)null;
        rowDenials = ClaudeDenials.From(snapshot);
        var baseline = breakdown is null ? [] : ContextRows(breakdown, claudePrompt, snapshot, reached);
        var sum = memoryTokens.Values.Sum() + (appendedRow is not null ? appended ?? 0 : 0) + baseline.Sum(row => row.Tokens);
        list.Children.Add(AgentContextList.Heading(measured is null ? Unmeasured() : Measure(sum, Ui.TextBrush, chatSession is null ? " in new session" : " at chat start"), ClaudeNames));
        // The appended prompt is drawn as tereditor's instructions entry below, not as a file row.
        var files = layers.Where(layer => !ReferenceEquals(layer, appendedRow)).ToList();
        layers = files;
        // An @-import hangs under the file that pulled it in: a rule per ancestor level, then a tee or an elbow into the row.
        var rulesExplained = false;
        for (var index = 0; index < layers.Count; index++)
        {
            var layer = layers[index];
            if (layer.Kind == ClaudeContextKind.Rules && !rulesExplained)
            {
                var hint = ClaudeParts.Wrapped("Rules are instruction files in .claude/rules folders. A rule in a subfolder loads only when Claude works in that folder.", Ui.Hint, 11);
                hint.Name = "ClaudeRulesHint";
                hint.Margin = new Thickness(8, 8, 8, 4);
                list.Children.Add(hint);
                rulesExplained = true;
            }
            var depth = Math.Min(layer.Depth ?? 0, 4);
            var nextDepth = index + 1 < layers.Count ? layers[index + 1].Depth ?? 0 : 0;
            var badges = new List<Control>();
            if (layer.Kind == ClaudeContextKind.Rules)
            {
                if (layer.Lazy == false) badges.Add(Ui.Text("ALWAYS", Ui.Hint, 10));
                // A subfolder rule whose paths are ignored still waits for its folder.
                else if (layer.Lazy == true && (layer.Note is null || layer.PathGlobs is null)) badges.Add(Ui.Text("ON DEMAND", Ui.Hint, 10));
            }
            list.Children.Add(AgentContextList.FileRow(new AgentContextFile
            {
                Label = layer.Label,
                Path = layer.Path,
                Scope = layer.Origin.Scope.Name(),
                Open = path => OpenSource(path, null),
                Size = measured is null ? Unmeasured()
                    : memoryTokens.TryGetValue(layer.Path, out var tokens) ? Measure(tokens, Ui.Muted)
                    : layer.Lazy == true ? ClaudeParts.Code("—", Ui.Hint) : NotLoaded(),
                Depth = depth,
                HasChildren = nextDepth > (layer.Depth ?? 0),
                LastChild = nextDepth < (layer.Depth ?? 0),
                NameTip = layer.Kind == ClaudeContextKind.Rules ? layer.Label : null,
                Badges = badges,
                Below = RuleLine(layer) is { } when ? [when] : [],
                RowName = "ClaudeContextLayer",
                RowTag = layer.Kind,
                Names = ClaudeNames
            }));
        }
        // Files /context loaded that the resolver does not list (nested instructions, rules, imports) join with its label.
        var listed = layers.Select(layer => layer.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in measured ?? [])
        {
            if (listed.Contains(file.Name)) continue;
            var line = new DockPanel { Name = "ClaudeContextMeasuredFile", Tag = file.Name, Margin = new Thickness(8, 4) };
            var size = Measure(file.Tokens, Ui.Muted);
            line.Children.Add(SizeColumn(size));
            var icon = Ui.Icon("fileText", Ui.Hint, 14);
            icon.Margin = new Thickness(0, 0, 8, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            SetDock(icon, Dock.Left);
            line.Children.Add(icon);
            var column = new StackPanel();
            var title = Title(System.IO.Path.GetFileName(file.Name));
            title.Children.Add(ClaudeParts.ScopeChip(file.Source));
            column.Children.Add(title);
            column.Children.Add(ClaudeParts.SourceButton(file.Name, null, OpenSource));
            line.Children.Add(column);
            list.Children.Add(line);
        }
        // tereditor's instructions: one entry sized by the appended file, opening a popup of the sections the project can turn off.
        if (appendedRow is not null || context.Settings<ClaudeCodeSettings>().AppendSystemPrompt)
        {
            var instructions = InstructionSections(workspaceId);
            instructions.SetEntry(appendedRow is null ? null : measured is null ? Unmeasured() : appended is { } prompt ? Measure(prompt, Ui.Muted) : NotLoaded(),
                appendedRow is null ? null : ClaudeParts.SourceButton(appendedRow.Path, null, OpenSource));
            list.Children.Add(instructions);
        }
        // What else a fresh session starts with, as /context counts it: Claude's own prompt and tools, MCP and skills.
        rowSkillFiles = SkillFiles(snapshot?.Capabilities ?? [], snapshot?.Skills);
        foreach (var entry in baseline) AddBaselineRow(list, entry, depth: 0);
        return list;
    }

    /// <summary>The skills the snapshot knows from files: user and project skills and commands, and every plugin's skills and commands.</summary>
    internal static IEnumerable<ClaudeContextItem> KnownSkills(ClaudeConfigSnapshot? snapshot) =>
        snapshot is null ? [] : snapshot.Skills.Select(file => new ClaudeContextItem(file.Name, ClaudeDenials.ScopeSource(file.Scope), 0))
            .Concat(snapshot.Capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Plugin).SelectMany(plugin => (plugin.Parts ?? [])
                .Where(part => part.Kind is ClaudePluginPartKind.Skill or ClaudePluginPartKind.Command && part.Name.Contains(':'))
                .Select(part => new ClaudeContextItem(part.Name, $"Plugin ({part.Name[..part.Name.IndexOf(':')]})", 0))));

    /// <summary>The MCP servers the snapshot declares, and those <c>claude mcp list</c> reached.</summary>
    internal static IEnumerable<string> KnownServers(ClaudeConfigSnapshot? snapshot, IEnumerable<ClaudeCapability> reached) =>
        (snapshot?.Capabilities ?? []).Concat(reached).Where(item => item.Kind == ClaudeCapabilityKind.Mcp).Select(item => item.Name);

    /// <summary>The table's baseline rows as the pane draws them: <c>/context</c>'s, with what the snapshot's settings deny kept listed.</summary>
    internal static List<BaselineEntry> ContextRows(ClaudeContextBreakdown breakdown, long? claudePrompt, ClaudeConfigSnapshot? snapshot, IEnumerable<ClaudeCapability> reached) =>
        BaselineRows(breakdown, claudePrompt, ClaudeDenials.From(snapshot), KnownSkills(snapshot), KnownServers(snapshot, reached));

    // Under a rule's path: its subfolder, then which files load it or why it does not load as written.
    private static TextBlock? RuleLine(ClaudeContextLayer layer)
    {
        var patterns = layer.PathGlobs is { } globs ? string.Join(", ", globs) : null;
        var when = layer.Note ?? (patterns is not null ? "Loads when Claude reads or edits: " + patterns
            : layer.Folder is not null ? "Loads when Claude reads or edits a file there." : null);
        if (when is null) return null;
        var text = layer.Folder is { } folder ? $"In {folder}/. {when}" : when;
        var line = ClaudeParts.Wrapped(text, Ui.Muted, 11);
        line.Name = "ClaudeRuleWhen";
        line.MaxLines = 3;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(line, patterns is null ? text : $"{patterns}\nPatterns start at {layer.PatternBase}");
        return line;
    }

    private InstructionSectionsView InstructionSections(string workspace)
    {
        var view = new InstructionSectionsView("Claude Code",
            () => context.RequestAsync(ClaudeCodeContract.InstructionsList, new InstructionSectionQuery { WorkspaceId = workspace }).AsTask(),
            (id, enabled) => context.RequestAsync(ClaudeCodeContract.InstructionsSet, new InstructionSectionToggle { WorkspaceId = workspace, Id = id, Enabled = enabled }).AsTask(),
            message => context.Notify(PluginNotificationKind.Error, "Couldn't change tereditor's instructions", message));
        IDisposable? subscription = null;
        view.AttachedToVisualTree += (_, _) => subscription ??= context.Subscribe(ClaudeCodeContract.InstructionsChanged, _ => view.Refresh());
        view.DetachedFromVisualTree += (_, _) => { subscription?.Dispose(); subscription = null; };
        return view;
    }

#pragma warning disable TDT001 // A button opens the setting dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeSettingsHost.Compose(string key, JsonElement? value, IReadOnlyList<string> knownKeys)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is not { } owner) return;
        var composed = await SettingValueDialog.ShowAsync(owner,
            new("Claude", key, value, knownKeys, "Review the change")
            {
                KeyPlaceholder = "permissions.defaultMode",
                Suggestions = ClaudeSettingSuggestions.For,
                ShapeFor = ClaudeSettingSuggestions.ShapeFor
            });
        if (composed is not { } result) return;
        Edit(new(new SettingEdit(result.Key, result.Value), key.Length == 0 || value is null ? $"Add \"{result.Key}\"" : $"Change \"{result.Key}\""));
    }

    // What the settings surface asks of the pane.
    string IClaudeSettingsHost.Query { get => settingsQuery; set => settingsQuery = value; }
    bool IClaudeSettingsHost.ShowDocumented { get => showDocumented; set => showDocumented = value; }
    void IClaudeSettingsHost.Open(string path, IReadOnlyList<string>? keyPath) => OpenSource(path, keyPath);
    void IClaudeSettingsHost.Review(PendingEdit pending) => Edit(pending);
    void IClaudeSettingsHost.Copy(string text) => context.CopyText(text, "Copied");

    // What the capabilities surface asks of the pane: open a source, review an edit, run one of Claude's commands.
    void IClaudeCapabilityHost.Open(string path, IReadOnlyList<string>? keyPath) => OpenSource(path, keyPath);
    void IClaudeCapabilityHost.Review(PendingEdit pending) => Edit(pending);
    bool IClaudeCapabilityHost.IsCollapsed(string key) => collapsedGroups.Contains(key);
    void IClaudeCapabilityHost.SetCollapsed(string key, bool collapsed) { if (collapsed) collapsedGroups.Add(key); else collapsedGroups.Remove(key); }

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeCapabilityHost.Uninstall(PluginUninstallTarget target)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is { } owner) await ReviewDialogs.UninstallAsync(context, owner, workspaceId, SessionTab, target);
    }

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeCapabilityHost.Move(PluginMoveTarget target)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is { } owner) await ReviewDialogs.MoveAsync(context, owner, workspaceId, SessionTab, target);
    }

    string? IClaudeCapabilityHost.ProjectRoot => snapshot?.Root;
    Control IClaudeCapabilityHost.TereditorTools() => new TereditorToolsView(context, () => workspaceId, TereditorToolsState.Provided, agentName: "Claude Code");

    string? IClaudeCapabilityHost.RevealLabel => context.RevealLabel();

    bool IClaudeCapabilityHost.CanSignIn(string server) => ClaudeMcpFlow.CanSignIn(server, context.RevealLabel() is not null);

    void IClaudeCapabilityHost.Mcp(string server, ClaudeMcpAction action) => _ = RunMcpAsync(new(workspaceId, server, action) { TabKey = SessionTab });

    private async Task RunMcpAsync(ClaudeMcpActionParams action)
    {
        if (await ClaudeMcpFlow.RunAsync(context, action) is { } problem) context.Notify(PluginNotificationKind.Error, action.Server, problem);
    }

    void IClaudeCapabilityHost.Reveal(string path) => Reveal(path);

    void IClaudeCapabilityHost.Delete(ClaudeEntryKind kind, string path, string name) => DeleteEntry(kind, path, name);

    IReadOnlyList<string> IClaudeCapabilityHost.SkillFolderFiles(string folder) =>
        snapshot?.Skills.FirstOrDefault(file => System.IO.Path.GetDirectoryName(file.Path) == folder)?.Files ?? [];

#pragma warning disable TDT001 // A row action shows a file in the file manager; it handles its own failures.
    private async void Reveal(string path)
#pragma warning restore TDT001
    {
        try { await context.RevealAsync(path); }
        catch (Exception failure) { context.Notify(PluginNotificationKind.Error, "Couldn't show it in the file manager", ClaudeParts.ErrorText(failure)); }
    }

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    private async void DeleteEntry(ClaudeEntryKind kind, string path, string name)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is { } owner) await ReviewDialogs.DeleteEntryAsync(context, owner, workspaceId, SessionTab, kind, path, name);
    }

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeCapabilityHost.MoveSkill(SkillMoveTarget target)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is { } owner) await ReviewDialogs.MoveSkillAsync(context, owner, workspaceId, SessionTab, target);
    }

#pragma warning disable TDT001 // A button opens a review dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeCapabilityHost.Marketplace(ClaudeMarketplaceAction action)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is { } owner) await ReviewDialogs.MarketplaceAsync(context, owner, workspaceId, SessionTab, action);
    }

#pragma warning disable TDT001 // A button opens a compose dialog; nothing awaits it, so a failure reaches the UI error guard.
    async void IClaudeCapabilityHost.Add(string kind)
#pragma warning restore TDT001
    {
        if (ClaudeParts.Owner(this) is not { } owner) return;
        if (kind == "addSkill")
        {
            if (await AgentSkillDialog.ShowAsync(context, owner, workspaceId, ClaudeCodeContract.Id)) Load();
            return;
        }
        var pending = kind switch
        {
            "mcp" => await ComposeDialogs.McpServerAsync(owner),
            "skill" => await ComposeDialogs.SkillAsync(owner),
            "hook" => await ComposeDialogs.HookAsync(owner),
            _ => await ComposeDialogs.PluginAsync(owner)
        };
        if (pending is not null) Edit(pending);
    }
}