using System.Globalization;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>
/// The global tabs: terminals and agent chats above all projects, in a strip on top of the main column. They run in the host's home
/// folder, which is never opened as a workspace here: no layout, Git, file list or watcher knows it. The host's terminal catalog and
/// <see cref="HostState.GlobalChats"/> are what is open; this window only draws them, so every client shows the same tabs. A shown
/// global tab covers the project's center, and the side panels keep showing the project.
/// </summary>
public sealed partial class WorkbenchWindow
{
    private GlobalTabStrip? globalStrip;
    private IReadOnlyList<DockTab> globalTabs = [];
    private string? activeGlobal;
    // A tab to show as soon as the host's answer brings it.
    private string? awaitedGlobal;
    // Terminals the host has not recorded yet, and tabs it still lists although they were closed here.
    private readonly Dictionary<string, TerminalTab> openingGlobals = [];
    private readonly HashSet<string> closingGlobals = [];
    // Closes still on their way to the host: an undo waits for its own, or the host would get the reopen first and then close it.
    private readonly Dictionary<string, Task> endingGlobals = [];
    // Document keys of global tabs this window drew or opened: a project's cleanup leaves them alone.
    private readonly HashSet<string> globalDocuments = [];
    private readonly Dictionary<string, string> globalChatTitles = [];
    private IReadOnlyList<PluginRow<WorkspaceScopedActionRegistration>>? globalActions;
    // Whether the last press or key was in the strip, so a chat its buttons start is a global one even when ~ is also an open project.
    private bool launchedGlobally;

    /// <summary>The host's home folder while global tabs are on; null when they are off or this is the phone layout.</summary>
    private string? GlobalHome => state.Current is { Settings.GlobalTabs: true, HomeDirectory: { Length: > 0 } home } && !workbench.Compact ? home : null;

    internal IReadOnlyList<DockTab> OpenGlobalTabs => globalTabs;
    internal string? ActiveGlobalTab => activeGlobal;

    /// <summary>Whether a tab is one of the global tabs of this window.</summary>
    internal bool IsGlobalTab(string workspace, string tabId) => GlobalHome == workspace && globalTabs.Any(tab => tab.Id == tabId);

    private void WireGlobalTabs()
    {
        Layout.CenterPicked += ShowProject;
        workbench.TerminalCatalogChanged += RefreshGlobalTabs;
        state.Changed += GlobalStateChanged;
        Plugins.Changed += GlobalPluginsChanged;
        void Origin(object? _, RoutedEventArgs e) => launchedGlobally = globalStrip is { } strip && e.Source is Avalonia.Visual source && (source == strip || strip.IsVisualAncestorOf(source));
        AddHandler(PointerPressedEvent, Origin, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, Origin, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closed += (_, _) =>
        {
            workbench.TerminalCatalogChanged -= RefreshGlobalTabs; state.Changed -= GlobalStateChanged; Plugins.Changed -= GlobalPluginsChanged;
        };
        // Reads memory only and draws at most the strip: a global tab's content waits until it is picked, so the project comes first.
        RefreshGlobalTabs();
    }

    private void GlobalStateChanged(HostState previous, HostState next)
    {
        if (!next.Settings.GlobalTabs && !previous.Settings.GlobalTabs) return;
        if (next.Settings.GlobalTabs == previous.Settings.GlobalTabs && next.HomeDirectory == previous.HomeDirectory && next.GlobalChats.SequenceEqual(previous.GlobalChats) &&
            next.TerminalTitles.SequenceEqual(previous.TerminalTitles) && next.Projects.SequenceEqual(previous.Projects)) return;
        TitleGlobalChats(next);
        RefreshGlobalTabs();
    }

    private void GlobalPluginsChanged(PluginTables tables)
    {
        if (GlobalHome is null) return;
        if ((tables & (PluginTables.Roster | PluginTables.Active | PluginTables.TabDecorators | PluginTables.FileIconSlots | PluginTables.Documents | PluginTables.WorkspaceActions)) != 0) RefreshGlobalTabs();
    }

    // An agent's set_title reaches the chat itself, as it does for a chat in a project; a name given here already has.
    private void TitleGlobalChats(HostState host)
    {
        foreach (var held in host.TerminalTitles.Where(title => title.Terminal.WorkspaceId == host.HomeDirectory))
        {
            if (globalTabs.FirstOrDefault(tab => tab.Kind == PluginDocumentKind && tab.Path[(tab.Path.IndexOf(':') + 1)..] == held.Terminal.TabKey) is not { } tab) continue;
            if (globalChatTitles.GetValueOrDefault(tab.Id, tab.Title) == held.Title) continue;
            globalChatTitles[tab.Id] = held.Title;
            if (PluginDocumentOwner(tab)?.Value.Rename is not { } rename) continue;
            try { rename(new PluginDocumentProps(held.Terminal.WorkspaceId, held.Terminal.TabKey, held.Title), held.Title); }
            catch (Exception error) { Report(error); }
        }
    }

    // A global terminal's key tells when it was opened; one opened under another key (a teammate's) keeps its place after the one before it.
    private static long OpenedAt(string key, long before) =>
        GlobalTabs.IsTerminal(key) && key[GlobalTabs.TerminalPrefix.Length..].Split('-')[0] is var stamp && long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var opened) ? opened : before;

    private IReadOnlyList<DockTab> ReadGlobalTabs(string home)
    {
        var host = state.Current;
        var titles = host.TerminalTitles.Where(title => title.Terminal.WorkspaceId == home).ToDictionary(title => title.Terminal.TabKey, title => title.Title);
        var only = host.OnlyGlobal(home) && workspaceRoot != home;
        var terminals = (workbench.TerminalCatalog?.Workspaces.GetValueOrDefault(home) ?? []).Where(tab => only || GlobalTabs.IsTerminal(tab.Key)).ToList();
        terminals.AddRange(openingGlobals.Values.Where(tab => terminals.All(known => known.Key != tab.Key)));
        List<(long Opened, DockTab Tab)> tabs = [];
        foreach (var tab in terminals) tabs.Add((OpenedAt(tab.Key, tabs.Count > 0 ? tabs[^1].Opened : 0), new(tab.Key, titles.GetValueOrDefault(tab.Key) ?? tab.Title, "terminal")));
        foreach (var chat in host.GlobalChats) tabs.Add((chat.Opened, new(AttentionNotification.DocumentTabKey(chat.Scheme, chat.Id), titles.GetValueOrDefault(chat.Id) ?? chat.Title, PluginDocumentKind, chat.Key)));
        return [.. tabs.Where(entry => !closingGlobals.Contains(entry.Tab.Id)).OrderBy(entry => entry.Opened).Select(entry => entry.Tab)];
    }

    /// <summary>Draws the tabs the host holds: adds and removes the strip with the setting, and drops the content of tabs that are gone.</summary>
    private void RefreshGlobalTabs()
    {
        if (lifetime.IsCancellationRequested) return;
        var home = GlobalHome;
        if (home is null && globalStrip is null) return;
        var before = globalTabs;
        globalTabs = home is null ? [] : ReadGlobalTabs(home);
        // The tab beside a closed one takes its place, as in a project; without one the project shows again.
        if (activeGlobal is { } active && globalTabs.All(tab => tab.Id != active))
        {
            var index = before.ToList().FindIndex(tab => tab.Id == active);
            var focused = surface.GlobalFocused;
            if (globalTabs.Count > 0 && home is not null) { activeGlobal = globalTabs[Math.Clamp(index, 0, globalTabs.Count - 1)].Id; if (focused) FocusGlobal(); }
            else { ShowProject(); if (focused) surface.FocusGroupContent(Layout.View.FocusedCenter); }
        }
        PruneGlobalDocuments();
        if (home is null)
        {
            surface.GlobalStrip = null; globalStrip = null; globalActions = null;
            return;
        }
        if (globalStrip is null)
        {
            globalStrip = new GlobalTabStrip
            {
                Selected = id => ShowGlobalTab(id),
                CloseRequested = id => _ = CloseGlobalTabAsync(id),
                Menu = GlobalTabMenu,
                Icon = (tab, brush) => TabIcon(tab, brush, GlobalHome),
                Mark = tab => TabAdornment(tab, GlobalHome)
            };
            surface.GlobalStrip = globalStrip;
        }
        FillGlobalActions(home);
        globalStrip.Show(globalTabs, activeGlobal, tab => TabDecorationSignature(tab, home));
        RenderGlobal();
        if (awaitedGlobal is { } awaited && globalTabs.Any(tab => tab.Id == awaited)) ShowGlobalTab(awaited);
    }

    // New terminal, then every agent's own start button. An action that needs a project has none here.
    private void FillGlobalActions(string home)
    {
        if (globalActions is not null && globalActions.SequenceEqual(Plugins.WorkspaceActions)) return;
        globalActions = [.. Plugins.WorkspaceActions];
        List<Control> controls = [];
        if (workbench.HasTerminals)
        {
            var terminal = Ui.IconButton("terminal", "New global terminal", () => _ = NewGlobalTerminalAsync());
            terminal.Name = "NewGlobalTerminal";
            controls.Add(terminal);
        }
        controls.AddRange(globalActions.Where(action => !action.Value.NeedsProject).Select(action => Mount(action.PluginId, () => action.Value.Create(home, GlobalTabs.Group))));
        globalStrip!.SetActions(controls);
    }

    private void PruneGlobalDocuments()
    {
        var live = GlobalDocumentKeys().ToHashSet();
        foreach (var key in globalDocuments.Where(key => !live.Contains(key)).ToArray())
        {
            // Dropping only detaches: whoever closed the tab ends its process, and one hidden by the setting keeps running.
            globalDocuments.Remove(key);
            DropDocumentContent(key);
            ForgetGlobalChat(key, ends: false);
        }
    }

    private IEnumerable<string> GlobalDocumentKeys() => GlobalHome is { } home ? globalTabs.Select(tab => home + ":" + tab.Id) : [];

    // The owner of a chat ends its process when told; the companion bar's state goes either way.
    private void ForgetGlobalChat(string key, bool ends)
    {
        if (!pluginDocuments.Remove(key, out var document)) return;
        var (registration, props) = document;
        widthSavers.Remove(CompanionKey(new CompanionHost(props.WorkspaceId, props.Id)));
        if (ends)
            try { registration.Closed?.Invoke(props); }
            catch (Exception error) { Console.Error.WriteLine($"Plugin document {registration.Scheme} failed to close: {error.Message}"); }
        if (registration.HostsCompanions) NotifyCompanionHost(new CompanionHost(props.WorkspaceId, props.Id), false);
    }

    /// <summary>Shows a global tab over the project's center; its content is built the first time it shows.</summary>
    internal void ShowGlobalTab(string id, bool focus = true)
    {
        if (GlobalHome is not { } home || globalTabs.All(tab => tab.Id != id)) return;
        awaitedGlobal = null;
        activeGlobal = id;
        workbench.Signals.ClearFailed(home, id);
        RenderGlobal();
        globalStrip?.Show(globalTabs, activeGlobal, tab => TabDecorationSignature(tab, home));
        if (focus) FocusGlobal();
        workbench.RaiseProjectionChanged();
    }

    /// <summary>Shows the project's center again. The global tabs stay in the strip and keep running.</summary>
    internal void ShowProject()
    {
        awaitedGlobal = null;
        if (activeGlobal is null) return;
        activeGlobal = null;
        surface.ShowGlobal(null);
        if (GlobalHome is { } home) globalStrip?.Show(globalTabs, null, tab => TabDecorationSignature(tab, home));
        workbench.RaiseProjectionChanged();
    }

    private void RenderGlobal()
    {
        if (GlobalHome is not { } home || globalTabs.FirstOrDefault(tab => tab.Id == activeGlobal) is not { } tab) return;
        surface.ShowGlobal(GlobalContent(home, tab));
    }

    private Control GlobalContent(string home, DockTab tab)
    {
        var key = home + ":" + tab.Id;
        globalDocuments.Add(key);
        if (documentContent.TryGetValue(key, out var existing)) return existing;
        if (tab.Kind != "terminal") return PluginDocumentContent(tab, key, home);
        return openingGlobals.ContainsKey(tab.Id) ? Ui.Text("Loading terminal…") : TerminalContent(home, tab, key);
    }

    private void FocusGlobal(int attempts = 20) => Dispatcher.UIThread.Post(() =>
    {
        if (activeGlobal is not { } id || GlobalHome is not { } home) return;
        var content = documentContent.GetValueOrDefault(home + ":" + id);
        if (content is Terminal.TerminalView terminal) { terminal.FocusTerminal(); return; }
        // A new terminal mounts once the host has recorded it.
        if (openingGlobals.ContainsKey(id) && attempts > 0) { Dispatcher.UIThread.Post(() => FocusGlobal(attempts - 1), DispatcherPriority.Background); return; }
        globalStrip?.FocusTab(id);
    }, DispatcherPriority.Loaded);

    internal async Task<string?> NewGlobalTerminalAsync(string? command = null, string? title = null, string? tabKey = null)
    {
        if (GlobalHome is not { } home) return null;
        // The number a new terminal takes is the lowest free one, as in a project.
        var used = globalTabs.Where(tab => tab.Kind == "terminal").Select(tab => tab.Title).ToHashSet();
        var number = 1;
        while (used.Contains("Terminal " + number)) number++;
        var key = tabKey ?? GlobalTabs.TerminalPrefix + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        if (command is not null) terminalCommands[home + ":" + key] = command;
        await ReserveGlobalTerminalAsync(home, new(key, title is { Length: > 0 and <= TerminalTab.MaxTitleLength } ? title : "Terminal " + number));
        return key;
    }

    private async Task ReserveGlobalTerminalAsync(string home, TerminalTab tab)
    {
        openingGlobals[tab.Key] = tab;
        RefreshGlobalTabs();
        ShowGlobalTab(tab.Key);
        await ReserveTerminalAsync(home, tab);
        openingGlobals.Remove(tab.Key);
        RefreshGlobalTabs();
    }

    /// <summary>
    /// Whether a plugin's open belongs to the global tabs: it came from the strip's buttons, or it names the home folder while that is
    /// no open project. The home folder must never open as a workspace for it.
    /// </summary>
    private bool OpensGlobally(string workspace, string? group = null, string? tabId = null)
    {
        if (tabId is not null && IsGlobalTab(workspace, tabId)) return true;
        if (state.Current.HomeDirectory != workspace) return false;
        if (state.Current.OnlyGlobal(workspace) && workspaceRoot != workspace) return true;
        return GlobalHome is not null && (group == GlobalTabs.Group || group is null && launchedGlobally);
    }

    private async Task<string> OpenGlobalTerminalAsync(TerminalOpenOptions options)
    {
        if (GlobalHome is null) throw new InvalidOperationException("Global tabs are off. Turn them on in Settings, Layout.");
        if (options.TabKey is { } known && globalTabs.Any(tab => tab.Id == known)) { ShowGlobalTab(known); return known; }
        return (await NewGlobalTerminalAsync(options.Command, options.Title, options.TabKey))!;
    }

    private async Task OpenGlobalChatAsync(string scheme, string id, string title)
    {
        if (GlobalHome is null || Plugins.Document(scheme) is not { } owner) return;
        if (!owner.Value.HostsCompanions)
        {
            Toasts.Push(ToastVariant.Info, "Global tabs hold terminals and agent chats only.");
            return;
        }
        var tabId = AttentionNotification.DocumentTabKey(scheme, id);
        if (globalTabs.Any(tab => tab.Id == tabId)) { ShowGlobalTab(tabId); return; }
        awaitedGlobal = tabId;
        closingGlobals.Remove(tabId);
        // Shown when the host's broadcast brings it, which every other client gets too.
        if (!await ShareAsync(HostStateChange.OpenGlobalChat(scheme, id, title)) && awaitedGlobal == tabId) awaitedGlobal = null;
    }

    /// <summary>Closes a global tab for every client and ends what runs in it; a busy terminal asks first, as in a project.</summary>
    internal async Task CloseGlobalTabAsync(string id)
    {
        if (GlobalHome is not { } home || globalTabs.FirstOrDefault(tab => tab.Id == id) is not { } tab) return;
        if (tab.Kind == "terminal" && openingGlobals.ContainsKey(id)) return;
        try { if (tab.Kind == "terminal" && !await ResolveTerminalsAsync([(home, id)])) return; }
        finally { approvedTerminalCloses.Remove(home + ":" + id); }
        // The question took time: another client may have closed the tab meanwhile.
        if (GlobalHome != home || globalTabs.ToList().FindIndex(open => open.Id == id) is not (>= 0 and var index)) return;
        RememberClosedTab(new(home, GlobalTabs.Group, index, tab, null));
        var ending = EndGlobalTabAsync(home, tab, undoableTerminalCloses.Contains(home + ":" + id));
        endingGlobals[id] = ending;
        try { await ending; }
        finally { endingGlobals.Remove(id); }
    }

    private async Task<bool> EndGlobalTabAsync(string home, DockTab tab, bool undoable)
    {
        var key = home + ":" + tab.Id;
        closingGlobals.Add(tab.Id);
        try
        {
            if (tab.Kind == "terminal")
            {
                if (!undoable) (documentContent.GetValueOrDefault(key) as Terminal.TerminalView)?.Close();
                RefreshGlobalTabs();
                await CloseTerminalAsync(home, tab.Id, undoable);
                return workbench.TerminalCatalog?.Workspaces.GetValueOrDefault(home)?.Any(open => open.Key == tab.Id) != true;
            }
            var split = tab.Path.IndexOf(':');
            // Known here even when the chat was never shown, so its owner still hears of the close.
            if (!pluginDocuments.ContainsKey(key) && Plugins.Document(tab.Path[..split]) is { } owner) pluginDocuments[key] = (owner.Value, new PluginDocumentProps(home, tab.Path[(split + 1)..], tab.Title));
            ForgetGlobalChat(key, ends: true);
            RefreshGlobalTabs();
            return await ShareAsync(HostStateChange.CloseGlobalChat(tab.Path[..split], tab.Path[(split + 1)..]));
        }
        finally { closingGlobals.Remove(tab.Id); RefreshGlobalTabs(); }
    }

    private async Task ReopenGlobalAsync(ClosedTab closed)
    {
        if (endingGlobals.GetValueOrDefault(closed.Tab.Id) is { } ending) await ending;
        if (GlobalHome != closed.Workspace) return;
        if (closed.Tab.Kind == "terminal") await ReserveGlobalTerminalAsync(closed.Workspace, new(closed.Tab.Id, closed.Tab.Title));
        else if (closed.Tab.Path.IndexOf(':') is > 0 and var split) await OpenGlobalChatAsync(closed.Tab.Path[..split], closed.Tab.Path[(split + 1)..], closed.Tab.Title);
    }

    /// <summary>
    /// Turns the global tabs on or off for every client. Off with tabs open asks first, since it closes them and ends what runs in
    /// them; nothing changes when the user keeps them. Returns whether the setting now has the asked value.
    /// </summary>
    internal async Task<bool> SetGlobalTabsAsync(bool on)
    {
        if (!on && GlobalHome is { } home && ReadGlobalTabs(home) is { Count: > 0 } open)
        {
            if (!await Dialogs.Confirm(this, open.Count == 1 ? "Close the global tab?" : $"Close {open.Count} global tabs?",
                "Turning global tabs off closes them for every client and ends what runs in them.", "Close and turn off", "GlobalTabsOffConfirm")) return false;
            // Read again: a tab opened while the question was up closes too, instead of running on with no strip to show it.
            foreach (var tab in ReadGlobalTabs(home))
                if (!await EndGlobalTabAsync(home, tab, undoable: false)) return false;
        }
        return await ShareAsync(HostStateChange.Setting("global-tabs", on ? "true" : "false"));
    }

    /// <summary>The tab chords while a global tab shows: they walk the global tabs. False leaves the key alone, as with a project's tabs.</summary>
    private bool SelectGlobalTab(int number, int step)
    {
        var index = globalTabs.ToList().FindIndex(tab => tab.Id == activeGlobal);
        if (number > 0) index = number - 1;
        else if (index < 0 || globalTabs.Count < 2) return false;
        else index = (index + step + globalTabs.Count) % globalTabs.Count;
        if (index >= globalTabs.Count) return false;
        ShowGlobalTab(globalTabs[index].Id);
        return true;
    }

    // A side pane with the keyboard keeps the close chord for its own tab.
    private bool ClosesGlobalTab() => activeGlobal is not null &&
        !(FocusManager?.GetFocusedElement() is Avalonia.Visual focused && surface.InSidePanel(focused) &&
          Layout.State.Groups.FirstOrDefault(group => group.Id == Layout.View.FocusedGroup) is { Region: not "center" });

    private ContextMenu GlobalTabMenu(DockTab tab)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        DockTab Current() => globalTabs.FirstOrDefault(open => open.Id == tab.Id) ?? tab;
        if (tab.Kind == "terminal") menu.Items.Add(Ui.Menu("Rename…", () => { if (GlobalHome is { } home) RenameTerminal(home, Current()); }));
        else menu.Items.Add(Ui.Menu("Rename…", () => { if (GlobalHome is { } home) RenamePluginDocument(home, Current()); }));
        menu.Items.Add(Ui.Menu("Close", () => _ = CloseGlobalTabAsync(tab.Id)));
        DockSurface.AddLazyItems(menu, () => TabMenuItems(Current(), GlobalHome));
        return menu;
    }

    // A link printed in a global terminal opens in the project that is open, when the file is in it. The host lets a project read only its
    // own files and what its own terminals named, and a global tab must not widen that.
    private async Task OpenGlobalLinkAsync(Ghostty.Avalonia.TerminalLink link)
    {
        var path = link.Path.TrimEnd('/', '\\');
        if (WorkspaceMounted && !atHome && workspaceRoot.Length > 0 && (path == workspaceRoot || HostPaths.Relative(workspaceRoot, path).Replace('\\', '/') != path.Replace('\\', '/')))
        {
            ShowProject();
            await OpenTerminalLinkAsync(workspaceRoot, link);
        }
        else Toasts.Push(ToastVariant.Info, "Open the project that holds this file first.", "Not in the open project");
    }
}