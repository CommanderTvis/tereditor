using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.UI.Docking;
using Tereditor.UI.Plugins;

namespace Tereditor.UI;

// Where plugin contributions render in one window: side tools and their dormant placeholders, tab decorations,
// start actions, file viewers, terminal accessories and companions, and the window operations the plugin
// context binds to. Every plugin control is created inside a mount this window owns, so removing a plugin
// removes everything it created.
public sealed partial class WorkbenchWindow
{
    private readonly Dictionary<string, object?> viewerMounts = [];
    private readonly HashSet<string> railAnswered = [], railAsking = [];
    private string decorationSignature = "";
    private ContextMenu? pluginCatalogMenu;

    private PluginRegistry Plugins => workbench.PluginRegistry;
    internal bool AtHome => atHome;
    internal string BranchName => git.Branch;

    private void WirePlugins()
    {
        surface.TabIcon = TabIcon;
        surface.TabIconHidden = tab => TabIconHidden(tab);
        surface.CenterActions = CenterActions;
        surface.TabAdornment = tab => TabAdornment(tab);
        surface.TabMenuItems = tab => TabMenuItems(tab);
        surface.CanRenameDocument = tab => PluginDocumentOwner(tab)?.Value.Rename is not null;
        surface.RenameDocument = RenamePluginDocument;
        surface.DocumentMinWidth = tab => PluginDocumentOwner(tab)?.Value.MinWidth ?? 0;
        surface.TabOverlay = tab => workbench.Signals.Strip(Layout.State.ActiveWorkspace, tab);
        Plugins.Changed += PluginsChanged;
        state.Changed += HostStateChanged;
        Closed += (_, _) => { Plugins.Changed -= PluginsChanged; state.Changed -= HostStateChanged; ClosePluginDocuments(null); };
        Layout.Changed += workbench.RaiseProjectionChanged;
        Layout.Changed += SyncEditors;
        Layout.Changed += () => decorationSignature = DecorationSignature();
        Layout.SelectionChanged += _ => { workbench.RaiseProjectionChanged(); EmitActivated(); SyncAgentPane(); };
        Layout.Focused += () => { workbench.RaiseProjectionChanged(); SyncAgentPane(); };
        Layout.SetLanguageAvailable(LanguageSupport.Available);
        SyncPluginTools();
    }

    private void PluginsChanged(PluginTables tables)
    {
        if ((tables & PluginTables.Roster) != 0) Layout.SetLanguageAvailable(LanguageSupport.Available);
        if ((tables & (PluginTables.Roster | PluginTables.Active | PluginTables.Manifests | PluginTables.SideTools)) != 0) { SyncPluginTools(); ResolveRailDefaults(); }
        if ((tables & (PluginTables.Roster | PluginTables.Active | PluginTables.AgentPanes | PluginTables.Predicates | PluginTables.Documents)) != 0) SyncAgentPane();
        if ((tables & (PluginTables.Roster | PluginTables.Active | PluginTables.RepoHostUis)) != 0) SyncForgePane();
        if ((tables & (PluginTables.Roster | PluginTables.Active | PluginTables.TabDecorators | PluginTables.FileIconSlots | PluginTables.Documents)) != 0) RefreshDecorations();
        if (tables.HasFlag(PluginTables.WorkspaceActions)) surface.RefreshCenterActions();
        if (tables.HasFlag(PluginTables.ProjectActions)) surface.RefreshEmptyContents();
        if (tables.HasFlag(PluginTables.FileIconSlots))
        {
            RefreshFileIcons();
            RefreshGitPanels();
        }
        if ((tables & (PluginTables.FileViewers | PluginTables.Roster)) != 0) RefreshViewers();
        if ((tables & (PluginTables.Documents | PluginTables.Roster)) != 0) RefreshPluginDocuments();
        if ((tables & (PluginTables.TerminalAccessories | PluginTables.Companions)) != 0)
            foreach (var control in documentContent.Values.ToArray())
            {
                if (control is Terminal.TerminalView terminal) AttachPluginTerminal(terminal);
                else if (control is CompanionDocument document) AttachCompanionDocument(document);
            }
    }

    // The composed catalog: core's tools stay owned by the layout; plugin tools follow the roster, withheld without Git when they need it.
    private void SyncPluginTools()
    {
        // A failed read leaves it unknown whether this is a repository, so the Git panes stay and their Retry stays reachable. A
        // pending read keeps the last answer, or Retry would remove the pane it was pressed in.
        if (!gitLoading) Layout.SetGitAvailable(git.IsRepository || gitError is not null);
        var openMenu = surface.GetLogicalDescendants().OfType<Control>().Select(control => control.ContextMenu).FirstOrDefault(menu => menu?.IsOpen == true);
        if (openMenu is not null)
        {
            if (pluginCatalogMenu is null)
            {
                pluginCatalogMenu = openMenu;
                openMenu.Closed += Closed;
                void Closed(object? sender, EventArgs args)
                {
                    openMenu.Closed -= Closed;
                    pluginCatalogMenu = null;
                    Dispatcher.UIThread.Post(() => { if (!lifetime.IsCancellationRequested) SyncPluginTools(); });
                }
            }
        }
        else KeepingFocus(() => Layout.SetExtraTools([.. Plugins.ToolCatalog
            .Select(tool => new DockToolInfo(tool.Id, tool.Label, PluginIcons.Glyph(tool.Icon), tool.DefaultSide == PluginToolSide.Left ? "left" : "right", tool.RequiresGit, tool.Dormant))]));
        InvalidatePluginTools();
    }

    // The registration a tool tab renders: null while its plugin is not active, which renders the placeholder.
    private SideToolRegistration? LiveTool(string toolId) =>
        PluginIdentity.ParseToolId(toolId) is { } parsed && Plugins.Active.Contains(parsed.PluginId) ? Plugins.SideTool(toolId) : null;

    private Control PluginTool(string toolId)
    {
        return RetainedPluginTool(toolId);
    }

    private void HostStateChanged(HostState previous, HostState next)
    {
        if (!previous.Projects.SequenceEqual(next.Projects)) ResolveRailDefaults();
        if (previous.Settings.TerminalHiddenChips != next.Settings.TerminalHiddenChips && !StaleChipEcho(next.Settings.TerminalHiddenChips))
            foreach (var terminal in documentContent.Values.OfType<Terminal.TerminalView>()) terminal.ShowChips(Terminal.TerminalView.HiddenChipIds(next.Settings.TerminalHiddenChips));
    }

    // The hidden-chip sets this window saved whose broadcast has not come back yet, oldest first.
    private readonly List<string> chipSaves = [];

    // Several toggles in one popup save one after another: the echo of an earlier save, arriving after a later toggle, would undo it.
    private bool StaleChipEcho(string value)
    {
        var index = chipSaves.IndexOf(value);
        if (index < 0) return false;
        chipSaves.RemoveRange(0, index + 1);
        return chipSaves.Count > 0;
    }

    // The chips hidden in one terminal are hidden in all: the set is a host setting every client shares.
    private async void SaveHiddenChips(IReadOnlyList<string> hidden)
    {
        var value = string.Join(",", hidden);
        // The host keeps the set in canonical order, and that is the form its broadcast echoes.
        chipSaves.Add(HostSettings.NormalizeTerminalHiddenChips(value) ?? value);
        if (await ShareAsync(HostStateChange.Setting("terminal-hidden-chips", value))) return;
        chipSaves.Clear();
        foreach (var terminal in documentContent.Values.OfType<Terminal.TerminalView>()) terminal.ShowChips(Terminal.TerminalView.HiddenChipIds(state.Current.Settings.TerminalHiddenChips));
    }

    /// <summary>
    /// A rail seeded onto a plugin tool that is off, or whose <c>RailDefault</c> refuses this workspace, opens on the next
    /// tab of its group instead. Answered once per workspace, once the host knows the workspace and the plugins have
    /// said, and applied only to a group still on the tool it was seeded with: anything picked afterwards is the user's.
    /// </summary>
    private async void ResolveRailDefaults()
    {
        if (!WorkspaceMounted || atHome) return;
        var workspace = workspaceRoot;
        if (railAnswered.Contains(workspace) || railAsking.Contains(workspace) || !state.Current.Projects.Contains(projectRoot)) return;
        var seeded = new List<(string Group, string Tool, SideToolRegistration? Live)>();
        foreach (var group in Layout.State.Groups.Where(group => group.Region != "center"))
        {
            // The stored selection, not the shown one: a hidden (disabled) plugin tool is still what the rail was seeded with.
            if (StoredTool(group.Id) is not { } selectedId || PluginIdentity.ParseToolId(selectedId) is not { } parsed) continue;
            var live = LiveTool(selectedId);
            // Until the roster arrives and an active plugin's UI half mounts, its answer is not known yet. Nor is it while
            // an enabled plugin waits for its turn in the host's start-up pass, which lists it as disabled until it runs.
            if (live is null && workbench.Plugins is not null && (Plugins.Roster.Count == 0 || Plugins.Entry(parsed.PluginId) is { } entry && (entry.Status == PluginStatus.Active || Starting(entry)))) return;
            seeded.Add((group.Id, selectedId, live));
        }
        railAsking.Add(workspace);
        try
        {
            foreach (var (group, tool, live) in seeded)
            {
                if (live is not null && await RailDefaultAsync(live, workspace)) continue;
                if (workspace != workspaceRoot || atHome || Layout.State.Groups.All(item => item.Id != group) || StoredTool(group) != tool) continue;
                if (Layout.Tabs(group).FirstOrDefault(tab => tab.Id != tool) is { } next) Layout.Reseat(group, next.Id);
            }
            if (workspace == workspaceRoot) railAnswered.Add(workspace);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { railAsking.Remove(workspace); }
    }

    // Turned on but not run yet: listed as disabled with no reason while the host's stored flag, or a builtin's default, wants it on.
    private bool Starting(PluginRosterEntry entry) =>
        entry is { Status: PluginStatus.Disabled, Reason: null } &&
        (state.Current.PluginSettings.TryGetValue(entry.Id, out var space) && space.ValueKind == System.Text.Json.JsonValueKind.Object && space.TryGetProperty("enabled", out var flag)
            ? flag.ValueKind == System.Text.Json.JsonValueKind.True
            : entry.Origin == PluginOrigin.Builtin && Plugins.Manifests.GetValueOrDefault(entry.Id)?.EnabledByDefault == true);

    private string? StoredTool(string group) =>
        (Layout.View.Selected.GetValueOrDefault(group) ?? Layout.Selected(group)?.Id) is { } id && DockState.IsToolId(id) ? id : null;

    private async Task<bool> RailDefaultAsync(SideToolRegistration registration, string workspace)
    {
        if (registration.RailDefault is not { } railDefault) return true;
        try { return await railDefault(workspace, lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine("Plugin rail default failed: " + error.Message);
            return true;
        }
    }

    // Only the gap before an active plugin's tool mounts: a disabled plugin's tool has no tab, so nothing is drawn for it.
    private static Control DormantTool() => new Border { Name = "PluginToolDormant" };

    /// <summary>The host control one plugin contribution renders in; a throwing factory shows its failure instead of breaking the window.</summary>
    internal static Control Mount(string pluginId, Func<Control> create)
    {
        var host = new ContentControl { Name = "PluginMount_" + pluginId, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        try { host.Content = create(); }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Plugin {pluginId} failed to render: {error}");
            host.Content = Ui.Text($"This part of {pluginId} failed to render: {error.Message}", Ui.Danger, 12);
        }
        return host;
    }

    // A tab of the active workspace unless another is named, as the rail's read-only lists of other workspaces do.
    private TabRef TabRef(DockTab tab, string? workspace = null) => tab.Kind switch
    {
        "terminal" => new TerminalTabRef(workspace ?? Layout.State.ActiveWorkspace, tab.Id),
        "tool" => new ToolTabRef(workspace ?? workspaceRoot, tab.Id),
        "diff" => new FileTabRef(workspace ?? workspaceRoot, EditorKind.Diff, tab.Path),
        PluginDocumentKind when tab.Path.IndexOf(':') is var split and > 0 => new PluginDocumentTabRef(workspace ?? Layout.State.ActiveWorkspace, tab.Path[..split], tab.Path[(split + 1)..]),
        _ => new FileTabRef(workspace ?? workspaceRoot, EditorKind.File, tab.Path)
    };

    private (string PluginId, TabDecoration Decoration)? Decoration(DockTab tab, string? workspace = null) =>
        Plugins.TabDecorators.Count == 0 ? null : Plugins.Decorate(TabRef(tab, workspace));

    private Control? TabAdornment(DockTab tab, string? workspace = null)
    {
        var plugin = Decoration(tab, workspace) is { Decoration.Adornment: { } adornment } decoration ? Mount(decoration.PluginId, adornment) : null;
        var owner = workspace ?? Layout.State.ActiveWorkspace;
        if (workbench.Signals.BellMark(owner, tab) is { } bell)
        {
            var marks = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
            if (plugin is not null) marks.Children.Add(plugin);
            marks.Children.Add(bell);
            if (workbench.Signals.FailedMark(owner, tab, () => FailedAgentTip(owner, tab.Id)) is { } failedMark) marks.Children.Add(failedMark);
            return plugin is null && marks.Children.Count == 1 ? bell : marks;
        }
        if (tab.Kind != "file" || !ExternalSource(tab.Path, workspace ?? workspaceRoot)) return plugin;
        var mark = Ui.Text("↗", Ui.Muted, 12);
        mark.Name = "ExternalSourceMark";
        ToolTip.SetTip(mark, "Outside workspace");
        if (plugin is null) return mark;
        return new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4, Children = { plugin, mark } };
    }

    private Control? TabIcon(DockTab tab, IBrush brush) => TabIcon(tab, brush, null);

    private Control? TabIcon(DockTab tab, IBrush brush, string? workspace)
    {
        if (Decoration(tab, workspace) is { Decoration.IconSvg: { Length: > 0 } svg })
            return PluginIcons.ResolveSvg(svg, brush, 14);
        if (Decoration(tab, workspace) is { Decoration.Icon: { } decorated } decoration)
            return PluginIcons.Resolve(decorated, Plugins.Entry(decoration.PluginId), brush, 14);
        if (tab.IsTool && Plugins.Tool(tab.Id) is { } tool)
            return PluginIcons.Resolve(tool.Icon, Plugins.Entry(tool.PluginId), brush, 14);
        // A plugin's own document wears the icon its scheme registered.
        if (tab.Kind == PluginDocumentKind && Plugins.Document(tab.Path.Split(':')[0]) is { Value.Icon: { } documentIcon } owner)
            return PluginIcons.Resolve(documentIcon, Plugins.Entry(owner.PluginId), brush, 14);
        if (TerminalAgentPlugin(tab, workspace) is { } agent)
            return PluginIcons.Resolve(agent.Icon, agent, brush, 14, "terminal");
        if (tab.Path.Length > 0 && !tab.IsTool && FileIconAnswer(tab.Path) is { } icon)
            return ResolveFileIcon(icon, brush);
        return null;
    }

    /// <summary>
    /// The plugin of the agent the host sees in a terminal, whose icon the tab wears when no decoration gives one. It reads the host's
    /// record and roster only, not the plugin's UI half: that half stays off while this app and the host speak different wire versions
    /// (a phone behind the desktop), and an external plugin has none on a client that cannot open it.
    /// </summary>
    private PluginRosterEntry? TerminalAgentPlugin(DockTab tab, string? workspace)
    {
        if (tab.Kind != "terminal") return null;
        var terminal = new TerminalRef(workspace ?? Layout.State.ActiveWorkspace, tab.Id);
        if (state.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == terminal)?.Record.Kind is not { } kind) return null;
        // An agent record names its plugin, except Claude Code's, which names the launcher.
        var entry = Plugins.Entry(kind == "claude" ? ClaudeCodeContract.Id : kind);
        return entry is { Status: PluginStatus.Active, Icon.Length: > 0 } ? entry : null;
    }

    private object FileTreeIconKey(ProjectFile file) =>
        (FileIconAnswer(file.Path, file.IsDirectory), file.IsDirectory, file.GitIgnored, FileIconsHidden);

    /// <summary>A file tab that the Hidden choice leaves without an icon: one whose fallback would be the generic file glyph.</summary>
    private bool TabIconHidden(DockTab tab, string? workspace = null) =>
        FileIconsHidden && !tab.IsTool && tab.Kind is not ("terminal" or "diff" or "changes") && TabIcon(tab, Ui.TextBrush, workspace) is null;

    /// <summary>A custom icon, bundled file-type icon, or generic glyph for the path; none with the Hidden choice.</summary>
    private Control? FileIcon(string path, bool directory, string glyph, IBrush? color = null)
    {
        if (FileIconsHidden) return null;
        if (FileIconAnswer(path, directory) is { } icon)
            return ResolveFileIcon(icon, color);
        var fallback = Ui.Icon(directory ? glyph : "file", color, 14);
        fallback.Tag = directory ? glyph : "file";
        return fallback;
    }

    // Rebuilding tabs closes menus and drops focus, so only a change in what decorations and icon slots answer rebuilds
    // them; a layout change re-renders tabs itself and only records the answers.
    private void RefreshDecorations()
    {
        var signature = DecorationSignature(); if (signature != decorationSignature)
        {
            decorationSignature = signature;
            // Icons live in the tab strips only: the bodies, a terminal among them, stay mounted and focused.
            surface.RefreshChrome();
        }
        PlaceWorkspaceTabs();
    }

    private string DecorationSignature() => (FileIconsHidden ? "hidden\n" : "") + string.Join("\n", Layout.State.Groups.SelectMany(group => Layout.Tabs(group.Id))
        .Select(tab => TabDecorationSignature(tab)).Where(line => line.Length > 0));

    private string TabDecorationSignature(DockTab tab, string? workspace = null)
    {
        var decoration = Decoration(tab, workspace);
        var icon = tab.IsTool ? Plugins.Tool(tab.Id)?.Icon : tab.Kind == PluginDocumentKind ? PluginDocumentOwner(tab)?.Value.Icon : tab.Path.Length > 0 ? FileIconAnswer(tab.Path)?.Icon : null;
        icon ??= TerminalAgentPlugin(tab, workspace)?.Icon;
        return decoration is null && icon is null ? "" : $"{tab.Id}\t{decoration?.PluginId}\t{decoration?.Decoration.Icon}\t{decoration?.Decoration.IconSvg?.GetHashCode()}\t{decoration?.Decoration.Adornment is not null}\t{icon}";
    }

    // Like the fork's renderCenterActions: every workspace action follows New terminal in each center group's strip.
    private IEnumerable<Control> CenterActions(string group)
    {
        return RetainedCenterActions(group);
    }

    private void AddProjectActions(Panel buttons)
    {
        var project = projectRoot;
        foreach (var action in Plugins.ProjectActions)
            buttons.Children.Add(Mount(action.PluginId, () => action.Value.Create(project)));
    }

    // A viewer tab is one a plugin's declared viewer claimed; it shows that viewer's control while the plugin is live.
    private Control ViewerContent(DockTab tab, string key, FileDocument? document)
    {
        var viewer = Plugins.FileViewer(tab.Path);
        // Profiles made before PDF became a core renderer retain viewer-kind tabs.
        if (viewer is null && Path.GetExtension(tab.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) && document is not null)
            return FileBody(document, tab, key);
        viewerMounts[key] = viewer?.Registration;
        if (viewer is null)
        {
            var panel = new StackPanel { Name = "FileViewerGone", Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(Ui.Text("The viewer for this file is off."));
            var open = Ui.Button("Open as text", () => _ = OpenDocumentAsync(tab.Path, true, raw: true), "fileText");
            open.Name = "FileViewerOpenAsText";
            open.HorizontalAlignment = HorizontalAlignment.Center;
            panel.Children.Add(open);
            return panel;
        }
        var props = new FileViewerProps(workspaceRoot, tab.Path, workbench.FileRevision(workspaceRoot, tab.Path), viewer.Read == PluginFileRead.Text ? document?.Text : null);
        return Mount(viewer.PluginId, () => viewer.Registration.Create(props));
    }

    // A plugin that went away takes its documents' controls with it; a returning one mounts them again.
    private void RefreshPluginDocuments()
    {
        var stale = documentContent.Where(pair => pair.Value is ContentControl { Name: { } name } && name.StartsWith("PluginMount_", StringComparison.Ordinal) &&
            Layout.State.Workspaces.Values.SelectMany(view => view.Documents.Values.SelectMany(tabs => tabs)).Concat(globalTabs).Any(tab => tab.Kind == PluginDocumentKind && pair.Key.EndsWith(tab.Id, StringComparison.Ordinal) &&
            Plugins.Document(tab.Path.Split(':')[0]) is null)).Select(pair => pair.Key).ToArray();
        foreach (var key in stale) DropDocumentContent(key);
        // The center is rebuilt only when a plugin document needs it: one whose plugin went away, or one waiting on a plugin that is back.
        // Startup and every other plugin change leave it alone.
        var waiting = Layout.State.Workspaces.Values.SelectMany(view => view.Documents.Values.SelectMany(tabs => tabs))
            .Any(tab => tab.Kind == PluginDocumentKind && Plugins.Document(tab.Path.Split(':')[0]) is not null && !documentContent.Keys.Any(key => key.EndsWith(tab.Id, StringComparison.Ordinal)));
        if (stale.Length > 0 || waiting) surface.RefreshContents();
    }

    private const string PluginDocumentKind = "plugin";

    private PluginRow<PluginDocumentRegistration>? PluginDocumentOwner(DockTab tab) =>
        tab.Kind == PluginDocumentKind ? Plugins.Document(tab.Path.Split(':')[0]) : null;

    private async void RenamePluginDocument(string workspace, DockTab tab)
    {
        if (PluginDocumentOwner(tab) is not { Value.Rename: { } rename } owner) return;
        var result = await Panels.Dialogs.Prompt(this, "Rename " + tab.Title, ("Name", tab.Title));
        if (result is not [var raw] || raw.Trim() is not { Length: > 0 } title || title == tab.Title) return;
        var id = tab.Path[(tab.Path.IndexOf(':') + 1)..];
        if (IsGlobalTab(workspace, tab.Id)) globalChatTitles[tab.Id] = title;
        else Layout.Retitle(workspace, tab.Id, title);
        try { rename(new PluginDocumentProps(workspace, id, title), title); }
        catch (Exception error) { Report(error); }
        // The host holds the name as the user's, so an agent's set_title does not replace it.
        await ShareAsync(HostStateChange.TitleTerminal(new TerminalRef(workspace, id), title));
    }

    /// <summary>A renamable plugin document takes the title the host holds for its id, such as an agent's <c>set_title</c> from a chat.</summary>
    private void TitlePluginDocuments(HostState host)
    {
        foreach (var held in host.TerminalTitles)
        {
            var stale = (Layout.State.Workspaces.GetValueOrDefault(held.Terminal.WorkspaceId)?.Documents.Values.SelectMany(tabs => tabs) ?? [])
                .Where(tab => tab.Kind == PluginDocumentKind && tab.Title != held.Title && tab.Path.IndexOf(':') is var split and >= 0 && tab.Path[(split + 1)..] == held.Terminal.TabKey).ToArray();
            foreach (var tab in stale)
            {
                if (PluginDocumentOwner(tab)?.Value.Rename is not { } rename) continue;
                Layout.Retitle(held.Terminal.WorkspaceId, tab.Id, held.Title);
                try { rename(new PluginDocumentProps(held.Terminal.WorkspaceId, held.Terminal.TabKey, held.Title), held.Title); }
                catch (Exception error) { Report(error); }
            }
        }
    }

    internal Task OpenPluginDocumentAsync(string workspace, string scheme, string id, string title)
    {
        if (OpensGlobally(workspace, tabId: AttentionNotification.DocumentTabKey(scheme, id))) return OpenGlobalChatAsync(scheme, id, title);
        if (!WorkspaceMounted || workspace != workspaceRoot || Plugins.Document(scheme) is null) return Task.CompletedTask;
        Layout.Open(new(AttentionNotification.DocumentTabKey(scheme, id), title, PluginDocumentKind, $"{scheme}:{id}"), keep: true);
        // Known from the open, so closing a tab that was never shown still reaches its owner.
        if (Plugins.Document(scheme) is { } owner) pluginDocuments[workspaceRoot + ":plugin:" + scheme + ":" + id] = (owner.Value, new PluginDocumentProps(workspaceRoot, id, title));
        return Task.CompletedTask;
    }

    // The documents whose tabs are open and have been mounted, so their owner hears of the close exactly once.
    private readonly Dictionary<string, (PluginDocumentRegistration Registration, PluginDocumentProps Props)> pluginDocuments = [];

    /// <summary>Tells owners of the documents that are no longer live (every one when <paramref name="live"/> is null); each is told once.</summary>
    private void ClosePluginDocuments(HashSet<string>? live)
    {
        foreach (var key in pluginDocuments.Keys.Where(key => live is null || !live.Contains(key)).ToArray())
        {
            // Another window still shows the global tabs: closing this one ends none of their chats.
            if (globalDocuments.Contains(key)) { ForgetGlobalChat(key, ends: live is null && !workbench.Windows.Any(window => window != this)); continue; }
            var (registration, props) = pluginDocuments[key];
            pluginDocuments.Remove(key);
            widthSavers.Remove(CompanionKey(new CompanionHost(props.WorkspaceId, props.Id)));
            try { registration.Closed?.Invoke(props); }
            catch (Exception error) { Console.Error.WriteLine($"Plugin document {registration.Scheme} failed to close: {error.Message}"); }
            if (registration.HostsCompanions) NotifyCompanionHost(new CompanionHost(props.WorkspaceId, props.Id), false);
        }
    }

    // A plugin document is not a file: nothing is read, and the control exists only while its plugin is live.
    private Control PluginDocumentContent(DockTab tab, string key, string? workspace = null)
    {
        var split = tab.Path.IndexOf(':');
        var scheme = split < 0 ? tab.Path : tab.Path[..split];
        if (Plugins.Document(scheme) is not { } owner) return Ui.Text($"This document needs the plugin that owns \"{scheme}\".", Ui.Muted, 12);
        var props = new PluginDocumentProps(workspace ?? workspaceRoot, split < 0 ? "" : tab.Path[(split + 1)..], tab.Title);
        var content = Mount(owner.PluginId, () => owner.Value.Create(props));
        WirePathDrop(content);
        pluginDocuments[key] = (owner.Value, props);
        if (owner.Value.HostsCompanions)
        {
            var hostRef = new CompanionHost(props.WorkspaceId, props.Id);
            var document = new CompanionDocument(owner.PluginId, hostRef, content);
            documentContent[key] = document;
            NotifyCompanionHost(hostRef, true);
            AttachCompanionDocument(document);
            return document;
        }
        documentContent[key] = content;
        return content;
    }

    // Companions learn that a document can host them (a chat tab opened or closed); terminals are never reported.
    private void NotifyCompanionHost(CompanionHost host, bool present)
    {
        foreach (var companion in Plugins.Companions)
        {
            if (companion.Value.HostChanged is not { } changed) continue;
            try { changed(host, present); }
            catch (Exception error) { Console.Error.WriteLine("Plugin companion host notice failed: " + error.Message); }
        }
    }

    /// <summary>Whether a tab of this window is a document that hosts companions with this workspace and id.</summary>
    internal bool HoldsCompanionDocument(CompanionHost host) =>
        host.WorkspaceId == GlobalHome && globalTabs.Any(tab => tab.Kind == PluginDocumentKind && tab.Path.EndsWith(":" + host.TabKey, StringComparison.Ordinal)) ||
        Layout.State.Workspaces.GetValueOrDefault(host.WorkspaceId)?.Documents.Values.SelectMany(tabs => tabs)
            .Any(tab => tab.Kind == PluginDocumentKind && PluginDocumentOwner(tab) is { Value.HostsCompanions: true } && tab.Path.EndsWith(":" + host.TabKey, StringComparison.Ordinal)) == true;

    private void AttachCompanionDocument(CompanionDocument document)
    {
        var hostRef = document.Host;
        foreach (var child in document.Accessories.Children.ToArray()) document.Accessories.Children.Remove(child);
        var available = Plugins.Companions.Where(row => Safely(() => row.Value.IsAvailable(hostRef))).ToArray();
        var openKey = slot.Companions.GetValueOrDefault(hostRef.WorkspaceId + "\n" + hostRef.TabKey);
        FillCompanionStrips(document.Strips, "DocumentCompanion_", hostRef, available, openKey,
            companion => ToggleCompanion(document, companion.PluginId, companion.Value.Kind), companion => OpenCompanion(document, companion.PluginId, companion.Value.Kind));
        var open = openKey;
        var shown = open is null ? null : available.FirstOrDefault(row => row.PluginId + ":" + row.Value.Kind == open);
        if (shown is null) document.Companion = null;
        else if (!Equals((document.Companion as CompanionPane)?.Tag, shown))
        {
            var pane = new CompanionPane(Mount(shown.PluginId, () => shown.Value.Create(hostRef)),
                () => ToggleCompanion(document, shown.PluginId, shown.Value.Kind));
            pane.Tag = shown;
            document.WidthChanged -= WidthSaver(hostRef);
            document.Companion = pane;
            document.WidthChanged += WidthSaver(hostRef);
            if (slot.CompanionWidths.TryGetValue(CompanionKey(hostRef), out var width)) document.CompanionWidth = width;
        }
    }

    private static string CompanionKey(CompanionHost host) => host.WorkspaceId + "\n" + host.TabKey;

    // One delegate per tab, so the subscription made on a pane's first opening is the one removed on the next.
    private readonly Dictionary<string, Action<double>> widthSavers = [];

    internal int WidthSaverCount => widthSavers.Count;
    /// <summary>The tab tails the dock surface keeps, by tab id, for leak checks: only open tabs may have one.</summary>
    internal IReadOnlyCollection<string> TabTailIds => surface.TabTails.Keys.ToArray();

    internal Action<double> WidthSaver(CompanionHost host)
    {
        var key = CompanionKey(host);
        if (!widthSavers.TryGetValue(key, out var saver))
            widthSavers[key] = saver = width => { slot.CompanionWidths[key] = width; SaveProfile(); };
        return saver;
    }

    // One row per tab: the plain row while its companions hold one item between them, else chips across all of them.
    private void FillCompanionStrips(Panel strips, string prefix, CompanionHost hostRef, PluginRow<CompanionRegistration>[] available, string? openKey,
        Action<PluginRow<CompanionRegistration>> toggle, Action<PluginRow<CompanionRegistration>> open)
    {
        var entries = available.SelectMany(companion => CompanionEntries(companion, hostRef, openKey, () => open(companion))).ToArray();
        // A row that stands for the same companions is updated in place: its menus, the keyboard and a press stay on it, also while it moves to the pane.
        Control[] rows;
        if (entries.Length <= 1)
            rows = [.. available.Select((companion, index) => CompanionStripFor(strips.Children.ElementAtOrDefault(index), prefix, companion, hostRef, openKey, () => toggle(companion)))];
        else
        {
            var shown = available.FirstOrDefault(row => openKey == row.PluginId + ":" + row.Value.Kind);
            rows = [CompanionStrip.UpdateSelector(strips.Children.FirstOrDefault(), prefix + "Selector", entries, shown is null ? null : () => toggle(shown))];
        }
        if (strips.Children.SequenceEqual(rows)) return;
        // A new row (an item came or went) keeps the keyboard on the chip or button of the same name.
        var focusedName = strips.IsKeyboardFocusWithin ? (TopLevel.GetTopLevel(strips)?.FocusManager?.GetFocusedElement() as Control)?.Name : null;
        strips.Children.Clear();
        strips.Children.AddRange(rows);
        if (focusedName is not null && rows.SelectMany(row => row.GetLogicalDescendants()).OfType<Button>().FirstOrDefault(button => button.Name == focusedName) is { } again)
            again.Focus(Avalonia.Input.NavigationMethod.Directional);
    }

    // A companion's entries for the selector: its detailed items, its titled items, or itself (also when its pane shows all its items at once). Only the shown companion has a current item.
    private IEnumerable<CompanionStrip.Entry> CompanionEntries(PluginRow<CompanionRegistration> companion, CompanionHost hostRef, string? openKey, Action open)
    {
        var shown = openKey == companion.PluginId + ":" + companion.Value.Kind;
        var key = companion.PluginId + "_" + companion.Value.Kind + "_";
        var entry = Plugins.Entry(companion.PluginId);
        Action Select(int index) => () => { open(); if (companion.Value.SelectItem is { } select) Safely(() => select(hostRef, index)); };
        if (companion.Value.ItemDetails is { } details && Safely(() => details(hostRef)) is { Count: > 0 } items)
            return items.Select((item, index) => new CompanionStrip.Entry(key + index, () => PluginIcons.Resolve(item.Icon ?? companion.Value.Icon, entry, Ui.Muted, 14),
                item.Title, item.Status, shown && item.Current, Select(index))
            { IconName = item.Icon ?? companion.Value.Icon });
        IReadOnlyList<string> titles = !companion.Value.ShowsAllItems && companion.Value.Items is { } list ? Safely(() => list(hostRef)) : [];
        if (titles.Count > 0)
            return titles.Select((title, index) => new CompanionStrip.Entry(key + index, () => PluginIcons.Resolve(companion.Value.Icon, entry, Ui.Muted, 14),
                title, CompanionItemStatus.None, shown && titles.Count == 1, Select(index)));
        var name = (companion.Value.InstanceTitle is { } instance ? Safely(() => instance(hostRef)) : null) ?? companion.Value.Title;
        return [new CompanionStrip.Entry(key + "0", () => PluginIcons.Resolve(companion.Value.Icon, entry, Ui.Muted, 14), name, CompanionItemStatus.None, shown, open)];
    }

    private Control CompanionStripFor(Control? current, string prefix, PluginRow<CompanionRegistration> companion, CompanionHost hostRef, string? openKey, Action toggle)
    {
        var title = (companion.Value.InstanceTitle is { } instance ? Safely(() => instance(hostRef)) : null) ?? companion.Value.Title;
        var items = companion.Value.Items is { } list ? Safely(() => list(hostRef)) : [];
        return CompanionStrip.Update(current, prefix + companion.PluginId + "_" + companion.Value.Kind,
            PluginIcons.Resolve(companion.Value.Icon, Plugins.Entry(companion.PluginId), Ui.Muted, 14), title, companion.Value.Title.ToLowerInvariant(), items,
            openKey == companion.PluginId + ":" + companion.Value.Kind, toggle);
    }

    private void ToggleCompanion(CompanionDocument document, string pluginId, string kind)
    {
        var key = document.Host.WorkspaceId + "\n" + document.Host.TabKey;
        if (slot.Companions.GetValueOrDefault(key) == pluginId + ":" + kind) slot.Companions.Remove(key);
        else slot.Companions[key] = pluginId + ":" + kind;
        SaveProfile();
        AttachCompanionDocument(document);
    }

    private void OpenCompanion(CompanionDocument document, string pluginId, string kind)
    {
        var key = document.Host.WorkspaceId + "\n" + document.Host.TabKey;
        if (slot.Companions.GetValueOrDefault(key) == pluginId + ":" + kind) return;
        slot.Companions[key] = pluginId + ":" + kind;
        SaveProfile();
        AttachCompanionDocument(document);
    }

    private void RefreshViewers()
    {
        var stale = viewerMounts.Where(mount => documentContent.ContainsKey(mount.Key) &&
            !Equals(mount.Value, Plugins.FileViewer(mount.Key[(mount.Key.IndexOf(":viewer:", StringComparison.Ordinal) + 8)..])?.Registration)).Select(mount => mount.Key).ToArray();
        foreach (var key in stale) { viewerMounts.Remove(key); DropDocumentContent(key); }
        if (stale.Length > 0) surface.RefreshContents();
    }

    /// <summary>The tab kind an open uses: a live plugin viewer's claim, unless the caller wants the raw text.</summary>
    private string DocumentKind(string path, bool raw) =>
        !raw && Plugins.FileViewer(path) is not null ? "viewer" : Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" ? "markdown" : "file";

    // A viewer with read strategy None never has its text read.
    private async Task<FileDocument> ReadForKindAsync(string path, string kind, CancellationToken token) =>
        IsDependencySource(path) ? await ReadDependencySourceAsync(path, token) :
        kind == "viewer" && Plugins.FileViewer(path)?.Read == PluginFileRead.None ? new FileDocument(path, "") : await host.ReadFileAsync(path, token);

    private void AttachPluginTerminal(Terminal.TerminalView terminal)
    {
        if (!terminal.FileDropWired) { WireTerminalFileDrop(terminal); terminal.FileDropWired = true; }
        if (!terminal.ChipsWired) { terminal.SaveHiddenChips = SaveHiddenChips; terminal.ChipsWired = true; }
        var tabKey = terminal.Launch.TabKey;
        var workspace = terminal.Launch.WorkspaceRoot;
        foreach (var child in terminal.Accessories.Children.Where(child =>
                     child.Tag is PluginRow<TerminalAccessoryRegistration> row && !Plugins.TerminalAccessories.Contains(row)).ToArray())
            terminal.Accessories.Children.Remove(child);
        var hostRef = new CompanionHost(workspace, tabKey);
        var available = Plugins.Companions.Where(row => Safely(() => row.Value.IsAvailable(hostRef))).ToArray();
        var openKey = slot.Companions.GetValueOrDefault(workspace + "\n" + tabKey);
        FillCompanionStrips(terminal.CompanionStrips, "TerminalCompanion_", hostRef, available, openKey,
            companion => ToggleCompanion(terminal, companion.PluginId, companion.Value.Kind), companion => OpenCompanion(terminal, companion.PluginId, companion.Value.Kind));
        foreach (var accessory in Plugins.TerminalAccessories)
        {
            if (terminal.Accessories.Children.Any(child => Equals(child.Tag, accessory))) continue;
            var control = Mount(accessory.PluginId, () => accessory.Value.Create(new TerminalAccessory(terminal, workspace, tabKey)));
            control.Tag = accessory;
            terminal.Accessories.Children.Add(control);
        }
        terminal.ChipChoiceSupported = state.Supports(HostProtocol.TerminalHiddenChips);
        terminal.ShowChips(Terminal.TerminalView.HiddenChipIds(state.Current.Settings.TerminalHiddenChips));
        var open = slot.Companions.GetValueOrDefault(workspace + "\n" + tabKey);
        var shown = open is null ? null : available.FirstOrDefault(row => row.PluginId + ":" + row.Value.Kind == open);
        if (shown is null) terminal.Companion = null;
        else if (!Equals(terminal.Companion?.Tag, shown))
        {
            var companion = new CompanionPane(Mount(shown.PluginId, () => shown.Value.Create(hostRef)),
                () => ToggleCompanion(terminal, shown.PluginId, shown.Value.Kind));
            companion.Tag = shown;
            terminal.CompanionWidthChanged -= WidthSaver(hostRef);
            terminal.Companion = companion;
            terminal.CompanionWidthChanged += WidthSaver(hostRef);
            if (slot.CompanionWidths.TryGetValue(CompanionKey(hostRef), out var width)) terminal.CompanionWidth = width;
        }
    }

    private void ToggleCompanion(Terminal.TerminalView terminal, string pluginId, string kind)
    {
        var key = terminal.Launch.WorkspaceRoot + "\n" + terminal.Launch.TabKey;
        if (slot.Companions.GetValueOrDefault(key) == pluginId + ":" + kind) slot.Companions.Remove(key);
        else slot.Companions[key] = pluginId + ":" + kind;
        SaveProfile();
        AttachPluginTerminal(terminal);
    }

    private void OpenCompanion(Terminal.TerminalView terminal, string pluginId, string kind)
    {
        var key = terminal.Launch.WorkspaceRoot + "\n" + terminal.Launch.TabKey;
        if (slot.Companions.GetValueOrDefault(key) == pluginId + ":" + kind) return;
        slot.Companions[key] = pluginId + ":" + kind;
        SaveProfile();
        AttachPluginTerminal(terminal);
    }

    internal void FocusCompanion(CompanionHost companionHost, string pluginId, string kind)
    {
        var key = companionHost.WorkspaceId + "\n" + companionHost.TabKey;
        slot.Companions[key] = pluginId + ":" + kind;
        SaveProfile();
        NoteTabActivity(companionHost.WorkspaceId, companionHost.TabKey);
        if (documentContent.GetValueOrDefault(companionHost.WorkspaceId + ":" + companionHost.TabKey) is Terminal.TerminalView terminal)
        {
            AttachPluginTerminal(terminal);
        }
        else if (documentContent.FirstOrDefault(pair => pair.Value is CompanionDocument held && held.Host == companionHost) is { Value: CompanionDocument document, Key: var documentKey })
        {
            NoteTabActivity(companionHost.WorkspaceId, documentKey[(companionHost.WorkspaceId.Length + 1)..]);
            AttachCompanionDocument(document);
        }
    }

    private static bool Safely(Func<bool> predicate)
    {
        try { return predicate(); }
        catch (Exception error) { Console.Error.WriteLine("Plugin predicate failed: " + error.Message); return false; }
    }

    private static IReadOnlyList<string> Safely(Func<IReadOnlyList<string>> items)
    {
        try { return items(); }
        catch (Exception error) { Console.Error.WriteLine("Plugin companion items failed: " + error.Message); return []; }
    }

    private static IReadOnlyList<CompanionItem> Safely(Func<IReadOnlyList<CompanionItem>> items)
    {
        try { return items(); }
        catch (Exception error) { Console.Error.WriteLine("Plugin companion items failed: " + error.Message); return []; }
    }

    private static void Safely(Action action)
    {
        try { action(); }
        catch (Exception error) { Console.Error.WriteLine("Plugin companion item selection failed: " + error.Message); }
    }

    private static string? Safely(Func<string?> predicate)
    {
        try { return predicate(); }
        catch (Exception error) { Console.Error.WriteLine("Plugin predicate failed: " + error.Message); return null; }
    }

    private sealed class TerminalAccessory(Terminal.TerminalView terminal, string workspace, string tabKey) : ITerminalAccessoryApi
    {
        public string WorkspaceId => workspace;
        public string TabKey => tabKey;
        public void Write(string data) => terminal.Write(data);

        public void Paste(string text) => terminal.Paste(text);

        public bool AcceptsInput => terminal.AcceptsInput;

        public IDisposable HoldInput() => terminal.HoldInput();

        public Task<IReadOnlyList<string>> ReadScreenTailAsync(int lines) => Task.Run<IReadOnlyList<string>>(() =>
        {
            var all = terminal.ReadScreen(true).Replace("\r", "").TrimEnd('\n').Split('\n');
            return all.Length <= lines ? all : all[^lines..];
        });

        public void Focus() => terminal.FocusTerminal();

        public void SetKeyEncoding(TerminalKeyEncoding encoding) => terminal.SetAgentNewline(encoding == TerminalKeyEncoding.AgentNewline);
    }

    /// <summary>Whether any agent terminal of this window is in the middle of a turn, as its plugin's decoration reports; reads in-memory state only.</summary>
    internal bool AgentInProgress() => Plugins.TabDecorators.Count > 0 && TerminalTabs().Any(item => item.Tabs.Any(tab =>
        Decoration(tab, item.Workspace) is { Decoration.IsWorking: { } working } && Safely(working)));

    internal IEnumerable<(string Workspace, IReadOnlyList<DockTab> Tabs, IReadOnlyList<string> Shown)> TerminalTabs()
    {
        if (GlobalHome is { } home && globalTabs.Where(tab => tab.Kind == "terminal").ToArray() is { Length: > 0 } global)
            yield return (home, global, activeGlobal is { } active && global.Any(tab => tab.Id == active) ? [active] : []);
        foreach (var (workspace, view) in Layout.State.Workspaces)
        {
            if (workspace.StartsWith("home:", StringComparison.Ordinal)) continue;
            var tabs = view.Documents.Values.SelectMany(items => items).Where(tab => tab.Kind == "terminal").ToArray();
            if (tabs.Length == 0) continue;
            IEnumerable<string> ShownIn(string group)
            {
                if (view.Selected.GetValueOrDefault(group) is not { } selected) return [];
                var pane = view.Panes.GetValueOrDefault(group)?.FirstOrDefault(candidate => candidate.TabIds.Contains(selected));
                return new[] { selected }.Concat(pane?.TabIds ?? []).Where(id => tabs.Any(tab => tab.Id == id));
            }
            var shown = ShownIn(view.FocusedCenter)
                .Concat(view.Documents.Keys.SelectMany(ShownIn)).Distinct().ToArray();
            yield return (workspace, tabs, shown);
        }
    }

    internal EditorRef? ActiveEditor()
    {
        if (!WorkspaceMounted || atHome) return null;
        return Layout.Selected(Layout.View.FocusedCenter) is { } tab ? EditorRef(workspaceRoot, tab) : null;
    }

    private readonly Dictionary<string, EditorRef> diffEditors = [];

    private void ReportDiffSelection(string workspace, DockTab tab, string path, EditorSelection? selection)
    {
        if (workspace != workspaceRoot || Layout.Selected(Layout.View.FocusedCenter)?.Id != tab.Id) return;
        var reference = new EditorRef(workspace + ":" + tab.Id, workspace, path, EditorKind.Diff, false);
        diffEditors[reference.Id] = reference;
        if (openEditors.ContainsKey(reference.Id)) openEditors[reference.Id] = reference;
        workbench.PluginLoader.Editors.Emit(new EditorSelectionEvent(reference, selection));
    }

    private EditorRef? EditorRef(string workspace, DockTab tab) => tab.Kind switch
    {
        "file" or "markdown" or "viewer" => new(workspace + ":" + tab.Id, workspace, tab.Path, EditorKind.File, PendingDocument(workspace, tab.Id) is not null),
        "diff" or "changes" => diffEditors.GetValueOrDefault(workspace + ":" + tab.Id) ?? new(workspace + ":" + tab.Id, workspace, tab.Path, EditorKind.Diff, false),
        _ => null
    };

    internal IEnumerable<EditorRef> EditorRefs() =>
        Layout.State.Workspaces.SelectMany(pair => pair.Value.Documents.Values.SelectMany(tabs => tabs).Select(tab => EditorRef(pair.Key, tab))).OfType<EditorRef>();

    private string? lastActivated;

    private void EmitActivated()
    {
        if (ActiveEditor() is not { } editor || editor.Id == lastActivated) return;
        lastActivated = editor.Id;
        workbench.PluginLoader.Editors.Emit(new EditorLifecycleEvent(editor, EditorLifecycle.Activated));
    }

    private Dictionary<string, EditorRef> openEditors = [];

    // Opened and Closed follow the editor tabs the layout holds, whichever window gesture added or removed them.
    private void SyncEditors()
    {
        var next = EditorRefs().DistinctBy(editor => editor.Id).ToDictionary(editor => editor.Id);
        var previous = openEditors;
        openEditors = next;
        foreach (var editor in next.Values.Where(editor => !previous.ContainsKey(editor.Id)))
            workbench.PluginLoader.Editors.Emit(new EditorLifecycleEvent(editor, EditorLifecycle.Opened));
        foreach (var editor in previous.Values.Where(editor => !next.ContainsKey(editor.Id)))
        {
            diffEditors.Remove(editor.Id);
            workbench.PluginLoader.Editors.Emit(new EditorLifecycleEvent(editor, EditorLifecycle.Closed));
        }
        EmitActivated();
    }

    private void EmitSaved(string key)
    {
        if (EditorRefs().FirstOrDefault(editor => editor.Id == key) is { } editor)
            workbench.PluginLoader.Editors.Emit(new EditorLifecycleEvent(editor, EditorLifecycle.Saved));
    }

    internal async Task<EditorRef?> OpenEditorAsync(string workspace, string path, EditorOpenOptions options)
    {
        if (!WorkspaceMounted || workspace != workspaceRoot && !atHome) return null;
        var line = options.Line ?? 0;
        if (options.KeyPath is { Count: > 0 } keys)
            try { line = KeyLine((await host.ReadFileAsync(path, lifetime.Token)).Text, keys); }
            catch (IOException) { line = 0; }
        // A plain open takes the same preview-then-keep flow as a click in Files, so a double click keeps one tab.
        if (line == 0 && !options.Raw) await BrowseDocumentAsync(path, !options.Preview);
        else await OpenDocumentAsync(path, !options.Preview, line: line, raw: options.Raw, column: options.KeyPath is { Count: > 0 } ? 0 : options.Column ?? 0);
        return EditorRefs().FirstOrDefault(editor => editor.WorkspaceId == workspaceRoot && editor.Path == path);
    }

    // The one-based line declaring the last key of a JSON key path, found key by key in order; 0 when unresolved.
    internal static int KeyLine(string text, IReadOnlyList<string> keys)
    {
        var position = 0;
        foreach (var key in keys)
        {
            var found = text.IndexOf("\"" + key.Replace("\"", "\\\"") + "\"", position, StringComparison.Ordinal);
            if (found < 0) return 0;
            position = found + key.Length + 2;
        }
        return text.AsSpan(0, position).Count('\n') + 1;
    }

    internal void CloseEditor(string id)
    {
        foreach (var group in Layout.State.Groups)
            if (Layout.State.Workspaces.GetValueOrDefault(workspaceRoot)?.Documents.GetValueOrDefault(group.Id)?.FirstOrDefault(tab => workspaceRoot + ":" + tab.Id == id) is { } tab)
            { Layout.Close(group.Id, tab.Id); return; }
    }

    internal string? UnsavedText(string id) => Body<Tereditor.UI.Editor.CodeDocumentView>(id) is { HasPendingChanges: true } view ? view.Editor.Text : null;

    internal async Task SaveEditorAsync(string id)
    {
        if (EditableDocument(documentContent.GetValueOrDefault(id)) is { } view) await SaveEditorAsync(view);
    }

    internal async Task<string> OpenPluginTerminalAsync(string workspace, TerminalOpenOptions options)
    {
        if (OpensGlobally(workspace, options.GroupId, options.TabKey)) return await OpenGlobalTerminalAsync(options);
        if (options.Command is not null)
        {
            try { await Host.LanguageAsync(new(workspace, Operation: "prepareAgent")); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("Language server startup: " + error.Message); }
        }
        if (!WorkspaceMounted || workspace != workspaceRoot) await OpenWorkspaceAsync(workspace, false);
        var tabKey = options.TabKey ?? "terminal:" + Guid.NewGuid().ToString("N");
        var existing = Layout.State.Groups.FirstOrDefault(group => Layout.Tabs(group.Id).Any(tab => tab.Id == tabKey));
        if (existing is not null) { Layout.Select(existing.Id, tabKey); return tabKey; }
        var leaves = Layout.State.Center.Leaves().ToArray();
        var target = options.GroupId is { } requested && Layout.State.Groups.Any(group => group.Id == requested) ? requested
            : leaves.Contains(Layout.View.FocusedCenter) ? Layout.View.FocusedCenter : leaves[0];
        if (options.Command is { } command) terminalCommands[workspaceRoot + ":" + tabKey] = command;
        Layout.NewTerminal(target, tabKey);
        if (options.Title is { Length: > 0 and <= TerminalTab.MaxTitleLength } title)
        {
            Layout.Retitle(workspaceRoot, tabKey, title);
            await ShareAsync(HostStateChange.TitleTerminal(new TerminalRef(workspaceRoot, tabKey), title));
        }
        return tabKey;
    }

    /// <summary>Whether this window has a plugin document's tab open in the workspace, shown or not; reads the layout only.</summary>
    internal bool HoldsDocument(string workspace, string tabKey) =>
        tabKey.StartsWith("plugin:", StringComparison.Ordinal) && IsGlobalTab(workspace, tabKey) || tabKey.StartsWith("plugin:", StringComparison.Ordinal) && Layout.State.Workspaces.TryGetValue(workspace, out var view) &&
        view.Documents.Values.Any(tabs => tabs.Any(tab => tab.Id == tabKey && tab.Kind == PluginDocumentKind));

    internal async Task RevealTerminalAsync(string workspace, string tabKey)
    {
        if (IsGlobalTab(workspace, tabKey)) { ShowGlobalTab(tabKey); return; }
        // The home folder is no workspace to open, whatever once pointed there.
        if (state.Current.OnlyGlobal(workspace) && workspaceRoot != workspace) return;
        if (!WorkspaceMounted || atHome || workspace != workspaceRoot) await OpenWorkspaceAsync(workspace, false);
        if (!WorkspaceMounted || atHome || workspace != workspaceRoot) return;
        // A plugin document (an agent's chat) is placed with the workspace: select its tab where it is.
        if (tabKey.StartsWith("plugin:", StringComparison.Ordinal))
        {
            if (Layout.State.Groups.FirstOrDefault(candidate => Layout.Tabs(candidate.Id).Any(tab => tab.Id == tabKey)) is { } holder) Layout.Select(holder.Id, tabKey);
            return;
        }
        // A terminal this window has not placed yet is shown once the host's catalog has brought it; where tabs live
        // in Projects that also moves it out of a hidden region, which must not be revealed for it meanwhile.
        if (!terminalWorkspaces.Contains(workspace) ||
            Layout.State.Groups.FirstOrDefault(candidate => Layout.Tabs(candidate.Id).Any(tab => tab.Id == tabKey)) is not { } group)
        {
            awaitedTerminal = (workspace, tabKey);
            return;
        }
        awaitedTerminal = null;
        if (group.Region != "center")
        {
            Layout.Visible(group.Region, true);
            if (group.Folded) Layout.Fold(group.Id);
        }
        Layout.Select(group.Id, tabKey);
    }

    internal async Task<HostWorkspace?> EnterDefaultWorkspaceAsync(string project)
    {
        await OpenWorkspaceAsync(project, true);
        return WorkspaceMounted && projectRoot == project
            ? new HostWorkspace(workspaceRoot, projectRoot, state.Label(workspaceRoot), git.Branch, workspaceRoot, workspaceRoot == projectRoot) : null;
    }

    internal async Task<string?> PickHostPathAsync(FilePickOptions options)
    {
        if (remote) return await Panels.Dialogs.HostPath(this, options.WorkspaceId ?? workspaceRoot, null, true, options.Directory);
        if (options.Directory)
            return (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
        return (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
    }

    internal void RevealToolFor(string workspace, string tool)
    {
        // The changed-file list is Files' Changed mode, no longer a tool of its own.
        if (workspace == workspaceRoot && tool == "changes") { RevealChanges(); return; }
        if (workspace != workspaceRoot || !Layout.IsToolAvailable(tool)) return;
        var group = Layout.State.Groups.FirstOrDefault(item => item.Tools.Any(tab => tab.Id == tool));
        if (group is null) Layout.RestoreTool(tool);
        else { Layout.Visible(group.Region, true); if (group.Folded) Layout.Fold(group.Id); if (Layout.View.Selected.GetValueOrDefault(group.Id) != tool) Layout.Reseat(group.Id, tool); Layout.Select(group.Id, tool); }
    }

    internal void SetDiffScope(string workspace, GitDiffScope scope)
    {
        if (workspace != workspaceRoot) return;
        switch (scope)
        {
            case UncommittedDiffScope: changeScope = "Uncommitted"; selectedCommit = null; break;
            case CommitDiffScope commit:
                selectedCommit = scopeCommits?.FirstOrDefault(item => item.Sha == commit.Sha || item.ShortSha == commit.Sha) ??
                    new GitCommit(commit.Sha, commit.Sha[..Math.Min(7, commit.Sha.Length)], "", "", "");
                changeScope = "Commit";
                break;
            case PinnedDiffScope pinned: changeScope = "All changes"; selectedCommit = null; comparison = pinned.BaseRef; RetargetDiffTabs(); break;
            default: changeScope = "All changes"; selectedCommit = null; break;
        }
        SaveGitSelection();
        _ = RefreshAsync();
    }

    internal void Notify(bool failure, string message)
    {
        if (failure) Console.Error.WriteLine(message);
        ShowNotification(message);
    }

    // The reset of a zoomed terminal and plugins' items for a terminal tab's menu, read as the menu opens so their labels and
    // availability are current. The reset is here because the native macOS terminal has no menu of its own.
    internal List<Control> TabMenuItems(DockTab tab, string? workspace = null)
    {
        if (tab.Kind == PluginDocumentKind) return DocumentMenuItems(tab, workspace);
        if (tab.Kind != "terminal") return [];
        List<Control> items = [];
        if (documentContent.GetValueOrDefault((workspace ?? workspaceRoot) + ":" + tab.Id) is Terminal.TerminalView { FontSizeOffset: not 0 } zoomed)
        {
            var reset = Ui.Menu("Reset Font Size", zoomed.ResetFontSize);
            reset.Name = "TerminalResetFontSize";
            items.Add(reset);
        }
        if (Plugins.TerminalTabActions.Count == 0) return items;
        var terminal = (TerminalTabRef)TabRef(tab, workspace);
        return [.. items, .. Plugins.TerminalTabActionsFor(terminal).Select(offer =>
        {
            var item = Ui.Menu(offer.Label, () =>
            {
                try { offer.Action.Run(terminal); }
                catch (Exception error) { UiErrorGuard.Shared.Plugin(offer.PluginId, error); }
            });
            item.Name = $"TerminalTabAction_{offer.PluginId}_{offer.Action.Id}";
            if (offer.Action.Icon is { } icon) item.Icon = PluginIcons.Resolve(icon, Plugins.Entry(offer.PluginId), null, 14);
            return (Control)item;
        })];
    }

    // The entries a document's plugin adds to its tab menu: one group after the built-in entries, a separator first. Each runs off the UI thread.
    private List<Control> DocumentMenuItems(DockTab tab, string? workspace)
    {
        var split = tab.Path.IndexOf(':');
        if (split < 0) return [];
        var props = new PluginDocumentProps(workspace ?? workspaceRoot, tab.Path[(split + 1)..], tab.Title);
        var offers = Plugins.DocumentMenuEntriesFor(props, tab.Path[..split]);
        if (offers.Count == 0) return [];
        List<Control> items = [new Separator()];
        foreach (var (pluginId, entry, enabled) in offers)
        {
            var item = Ui.Menu(entry.Label, () => _ = Task.Run(async () =>
            {
                try { await entry.Run(props); }
                catch (Exception error) { UiErrorGuard.Shared.Plugin(pluginId, error); }
            }), enabled);
            item.Name = $"DocumentMenu_{pluginId}_{entry.Id}";
            if (entry.Icon is { } icon) item.Icon = PluginIcons.Resolve(icon, Plugins.Entry(pluginId), null, 14);
            items.Add(item);
        }
        return items;
    }

    /// <summary>Copies text to this window's clipboard (the platform's own on desktop, Android and Browser) and confirms with a notification.</summary>
    internal async void CopyText(string text, string? confirmation)
    {
        try
        {
            if (Clipboard is null) throw new InvalidOperationException("No clipboard.");
            await Clipboard.SetTextAsync(text);
            if (confirmation is not null) ShowNotification(confirmation);
        }
        catch (Exception) { Toasts.Push(State.ToastVariant.Error, "Couldn't write to the clipboard.", "Copy failed"); }
    }

    // Plugins' file actions for a target, read as a menu opens so their labels and availability are current.
    private List<Control> FileActionItems(FileActionTarget target) => [.. Plugins.FileActionsFor(target).Select(offer =>
    {
        var item = Ui.Menu(offer.Label, () =>
        {
            try { offer.Action.Run(target); }
            catch (Exception error) { UiErrorGuard.Shared.Plugin(offer.PluginId, error); }
        });
        item.Name = $"FileAction_{offer.PluginId}_{offer.Action.Id}";
        if (offer.Action.Icon is { } icon) item.Icon = PluginIcons.Resolve(icon, Plugins.Entry(offer.PluginId), null, 14);
        return (Control)item;
    })];

    // The code editor's context menu holds plugins' file actions only, so it opens when one is offered.
    private void OfferFileActions(Tereditor.Scintilla.ScintillaEditor editor, string path)
    {
        if (Path.IsPathRooted(path)) return;
        var workspace = workspaceRoot;
        var menu = new ContextMenu { Name = "EditorFileActions", Placement = PlacementMode.Pointer };
        menu.Opening += (_, e) =>
        {
            var selection = editor.Selection;
            // A selection that stops at the start of a line does not include that line.
            var last = selection.EndColumn == 1 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
            var target = new FileActionTarget(workspace, path, false);
            menu.Items.Clear();
            foreach (var item in FileActionItems(selection.Text.Length == 0 ? target : target with { StartLine = selection.StartLine, EndLine = last }))
                menu.Items.Add(item);
            e.Cancel = menu.Items.Count == 0;
        };
        editor.ContextMenu = menu;
    }

    private void OfferFileActions(MarkdownPreview preview, string path)
    {
        var workspace = workspaceRoot;
        preview.ContextActions = () => FileActionItems(preview.SelectedLines is { } lines
            ? new(workspace, path, false) { StartLine = lines.Start, EndLine = lines.End } : new(workspace, path, false));
    }

    // The Markdown preview reports its selections into the same editor-event stream as the code editor.
    private void ReportSelections(MarkdownPreview preview, DockTab tab)
    {
        var workspace = workspaceRoot;
        preview.SelectionChanged += text =>
        {
            if (EditorRef(workspace, tab) is not { } editor) return;
            // The preview knows which source blocks a selection touches, not the columns: it reports their whole lines. Text that maps to no
            // lines is still reported, unmapped, so a consumer can quote it.
            workbench.PluginLoader.Editors.Emit(new EditorSelectionEvent(editor, text.Length == 0 ? null
                : preview.SelectedLines is { } lines ? new EditorSelection(lines.Start, 1, lines.End + 1, 1, text)
                : new EditorSelection(1, 1, 1, 1, text) { Mapped = false }));
        };
    }

    // The code editor reports its selections like the reference's Monaco editor; a collapsed one reports presence only.
    private void ReportSelections(Tereditor.Scintilla.ScintillaEditor editor, DockTab tab)
    {
        var workspace = workspaceRoot;
        editor.SelectionChanged += (_, _) =>
        {
            if (EditorRef(workspace, tab) is not { } reference) return;
            var selection = editor.Selection;
            workbench.PluginLoader.Editors.Emit(new EditorSelectionEvent(reference, selection.Text.Length == 0 ? null
                : new EditorSelection(selection.StartLine, selection.StartColumn, selection.EndLine, selection.EndColumn, selection.Text)));
        };
    }

    // A rendered document's link goes through the plugins' document-link slot first, then core's own resolution.
    private void FollowLink(string path, string? anchor) =>
        _ = OpenDocumentAsync(Plugins.DocumentLink(workspaceRoot, path) ?? path, false, anchor);
}