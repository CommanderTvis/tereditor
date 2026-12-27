using Tereditor.Plugins.Api;

namespace Tereditor.UI.Docking;

/// <summary>A side tool the layout can name, show and restore: one of core's, or one the workbench composes in.</summary>
public sealed record DockToolInfo(string Id, string Title, string Icon, string Region, bool RequiresGit = false, bool Hidden = false);

public sealed record DockTab(string Id, string Title, string Kind, string Path = "", bool Preview = false, string Scope = "", string Comparison = "")
{
    public bool IsTool => Kind == "tool";
}

/// <summary>A tree only because older profiles stored center splits: <see cref="DockState.MergeCenter"/> folds those, and a valid layout has one leaf.</summary>
public sealed class CenterNode
{
    public string GroupId { get; set; } = "";
    public string Axis { get; set; } = "horizontal";
    public double Ratio { get; set; } = .5;
    public CenterNode? First { get; set; }
    public CenterNode? Second { get; set; }
    public bool IsLeaf => First is null;
    public CenterNode Copy() => new() { GroupId = GroupId, Axis = Axis, Ratio = Ratio, First = First?.Copy(), Second = Second?.Copy() };
    public IEnumerable<string> Leaves() => IsLeaf ? [GroupId] : First!.Leaves().Concat(Second!.Leaves());
}

public sealed class DockGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Region { get; set; } = "center";
    public List<DockTab> Tools { get; set; } = [];
    public bool Folded { get; set; }
    public double Weight { get; set; } = 1;
    public DockGroup Copy() => new() { Id = Id, Region = Region, Tools = [.. Tools], Folded = Folded, Weight = Weight };
}

/// <summary>What one workspace adds to the window's frame: its tabs, selection and focus. Layout records only, never live controls, so a stale view costs no UI.</summary>
public sealed class WorkspaceView
{
    public Dictionary<string, List<DockTab>> Documents { get; set; } = [];
    /// <summary>Per centre group, its tabs shown together; workspace state because members are this workspace's tabs.</summary>
    public Dictionary<string, List<DockPane>> Panes { get; set; } = [];
    public Dictionary<string, string> Selected { get; set; } = [];
    /// <summary>Accepted from older layouts and cleared: it placed terminals among the tools of a pane that held both.</summary>
    public Dictionary<string, string> BeforeToolByTabId { get; set; } = [];
    /// <summary>Set once this view's terminals were reconciled with the host's catalog, which decides them from then on. Until then the view, saved before the catalog existed, brings its own tabs to it.</summary>
    public bool TerminalsShared { get; set; }
    public string FocusedCenter { get; set; } = "";
    public string FocusedGroup { get; set; } = "";
    public Dictionary<string, string> FocusedAuxiliary { get; set; } = [];
    public WorkspaceView Copy() => new()
    {
        Documents = Documents.ToDictionary(pair => pair.Key, pair => pair.Value.ToList()),
        Panes = Panes.ToDictionary(pair => pair.Key, pair => pair.Value.Select(pane => pane.Copy()).ToList()),
        Selected = new(Selected),
        BeforeToolByTabId = new(BeforeToolByTabId),
        TerminalsShared = TerminalsShared,
        FocusedCenter = FocusedCenter,
        FocusedGroup = FocusedGroup,
        FocusedAuxiliary = new(FocusedAuxiliary)
    };
}

/// <summary>The tools and visibility one project remembers within the window's shared frame.</summary>
public sealed class ProjectPaneState
{
    public List<string> OpenTools { get; set; } = [];
    public HashSet<string> FoldedGroups { get; set; } = [];
    public Dictionary<string, string> SelectedTools { get; set; } = [];
    public bool LeftVisible { get; set; } = true;
    public bool RightVisible { get; set; } = true;
    public bool HomeProjectsVisible { get; set; } = true;
    public ProjectPaneState Copy() => new()
    {
        OpenTools = [.. OpenTools],
        FoldedGroups = [.. FoldedGroups],
        SelectedTools = new(SelectedTools),
        LeftVisible = LeftVisible,
        RightVisible = RightVisible,
        HomeProjectsVisible = HomeProjectsVisible
    };
}

/// <summary>
/// The frame of one window, saved in its profile and never sent to the host: groups, tools, sizes and visibility. Every workspace
/// shares it, so a switch between workspaces of one project leaves it alone; only another project brings its own open tools and folds.
/// </summary>
public sealed class DockState
{
    public int Schema { get; set; } = 1;
    public string ActiveProject { get; set; } = "";
    public ProjectPaneState? DefaultProjectPanes { get; set; }
    public Dictionary<string, ProjectPaneState> ProjectPanes { get; set; } = [];
    public CenterNode Center { get; set; } = new();
    public List<DockGroup> Groups { get; set; } = [];
    public Dictionary<string, WorkspaceView> Workspaces { get; set; } = [];
    public Dictionary<string, string> ToolRestore { get; set; } = [];
    public Dictionary<string, int> ToolRestorePositions { get; set; } = [];
    public string ActiveWorkspace { get; set; } = "";
    public bool LeftVisible { get; set; } = true;
    public bool RightVisible { get; set; } = true;
    public double LeftWidth { get; set; } = .18;
    public double RightWidth { get; set; } = .28;
    /// <summary>How many groups a side may hold before a new one is refused. A layout already over it stays valid, and its groups still move and join.</summary>
    public int SideLimit { get; set; } = 6;
    /// <summary>Project Home's own Projects pane: shown or hidden, and its width, independent of the workspace frame's left side.</summary>
    public bool HomeProjectsVisible { get; set; } = true;
    public double HomeProjectsWidth { get; set; } = .22;
    public DockState Copy() => new()
    {
        ActiveProject = ActiveProject,
        DefaultProjectPanes = DefaultProjectPanes?.Copy(),
        ProjectPanes = ProjectPanes.ToDictionary(pair => pair.Key, pair => pair.Value.Copy()),
        Center = Center.Copy(),
        Groups = Groups.Select(group => group.Copy()).ToList(),
        Workspaces = Workspaces.ToDictionary(pair => pair.Key, pair => pair.Value.Copy()),
        ToolRestore = new(ToolRestore),
        ToolRestorePositions = new(ToolRestorePositions),
        ActiveWorkspace = ActiveWorkspace,
        LeftVisible = LeftVisible,
        RightVisible = RightVisible,
        LeftWidth = LeftWidth,
        RightWidth = RightWidth,
        SideLimit = SideLimit,
        HomeProjectsVisible = HomeProjectsVisible,
        HomeProjectsWidth = HomeProjectsWidth
    };

    public static readonly string[] ToolNames = ["projects", "files", "lsp", "agent", "forge"];
    /// <summary>Tools retired from layouts: Changes became Files' Changed mode (ThinkRail #779), and the Specs panel is gone.</summary>
    public static readonly IReadOnlySet<string> RetiredToolIds = new HashSet<string> { "changes", "specs", "plugin:spec-dialect:specs", "plugin:claude-code:config", "plugin:codex:config", "plugin:pi:pane", "plugin:omp:context" };
    /// <summary>The Review plugin's tool, which the default layout places on the right.</summary>
    public const string ReviewTool = "plugin:review:review";
    /// <summary>Core tool ids that moved into a plugin, and the plugin tool id a persisted layout reads them as.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyToolIds = new Dictionary<string, string> { ["review"] = ReviewTool };
    public static DockTab Tool(string id)
    {
        var name = PluginIdentity.ParseToolId(id)?.Tool ?? id;
        return new(id, id == "lsp" ? "Code Intelligence" : char.ToUpperInvariant(name[0]) + name[1..], "tool");
    }
    public static string ToolRegion(string id) => id == "projects" ? "left" : "right";
    /// <summary>Core's tools and any <c>plugin:&lt;id&gt;:&lt;tool&gt;</c>, so a tab from a plugin since removed keeps its slot.</summary>
    public static bool IsToolId(string id) => ToolNames.Contains(id) || PluginIdentity.ParseToolId(id) is not null;

    /// <summary>
    /// Renames tool ids that moved out of core wherever a persisted layout names them, and separates the mixed
    /// tool and terminal panes older layouts allowed (<see cref="SeparatePanes"/>); a malformed layout is left to validation.
    /// </summary>
    public void MigrateLegacyTools()
    {
        try { SeparatePanes(); }
        catch (Exception error) when (error is NullReferenceException or InvalidOperationException or ArgumentException) { }
        static string Rename(string id) => LegacyToolIds.GetValueOrDefault(id) ?? id;
        try { DropRetiredTools(); }
        catch (NullReferenceException) { }
        try
        {
            foreach (var group in Groups)
                for (var index = 0; index < group.Tools.Count; index++)
                    if (group.Tools[index] is { IsTool: true } tab && LegacyToolIds.TryGetValue(tab.Id, out var renamed))
                        group.Tools[index] = Tool(renamed);
            foreach (var (legacy, renamed) in LegacyToolIds)
            {
                if (ToolRestore.Remove(legacy, out var group)) ToolRestore[renamed] = group;
                if (ToolRestorePositions.Remove(legacy, out var position)) ToolRestorePositions[renamed] = position;
            }
            foreach (var panes in ProjectPanes.Values.Concat(DefaultProjectPanes is { } defaults ? [defaults] : []))
            {
                panes.OpenTools = panes.OpenTools.Select(Rename).Distinct().ToList();
                foreach (var key in panes.SelectedTools.Keys.ToArray()) panes.SelectedTools[key] = Rename(panes.SelectedTools[key]);
            }
            foreach (var view in Workspaces.Values)
                foreach (var map in new[] { view.Selected, view.BeforeToolByTabId })
                    foreach (var (key, value) in map.ToArray())
                        map[key] = Rename(value);
        }
        catch (NullReferenceException) { }
    }

    /// <summary>
    /// Removes retired core tools wherever a persisted layout names them, so an older layout keeps its arrangement
    /// rather than failing validation and resetting; a group left without tools stays as an empty slot.
    /// </summary>
    private void DropRetiredTools()
    {
        foreach (var group in Groups) group.Tools.RemoveAll(tab => tab.IsTool && RetiredToolIds.Contains(tab.Id));
        foreach (var id in RetiredToolIds) { ToolRestore.Remove(id); ToolRestorePositions.Remove(id); }
        foreach (var panes in ProjectPanes.Values.Concat(DefaultProjectPanes is { } defaults ? [defaults] : []))
        {
            panes.OpenTools.RemoveAll(RetiredToolIds.Contains);
            foreach (var (key, value) in panes.SelectedTools.ToArray()) if (RetiredToolIds.Contains(value)) panes.SelectedTools.Remove(key);
        }
        foreach (var view in Workspaces.Values)
            foreach (var map in new[] { view.Selected, view.BeforeToolByTabId })
                foreach (var (key, value) in map.ToArray()) if (RetiredToolIds.Contains(value)) map.Remove(key);
    }

    /// <summary>Moves document tabs into the centre before discarding the retired bottom zone and its terminal placements.</summary>
    public void RemoveBottomZone()
    {
        if (Groups is null || Workspaces is null) return;
        var removed = Groups.Where(group => group is not null && group.Region == "bottom").Select(group => group.Id).ToList();
        Groups.RemoveAll(group => group is not null && removed.Contains(group.Id));
        var centers = Center?.Leaves().Where(id => Groups.Any(group => group?.Id == id && group.Region == "center")).ToList() ?? [];
        foreach (var view in Workspaces.Values)
        {
            if (view?.Documents is null || view.Selected is null || view.Panes is null || view.FocusedAuxiliary is null) continue;
            var target = centers.Contains(view.FocusedCenter) ? view.FocusedCenter : centers.FirstOrDefault();
            var present = view.Documents.Where(pair => !removed.Contains(pair.Key)).SelectMany(pair => pair.Value).Select(tab => tab.Id).ToHashSet();
            foreach (var id in removed)
            {
                if (view.Documents.Remove(id, out var tabs))
                {
                    var migrated = new HashSet<string>();
                    foreach (var tab in tabs)
                    {
                        view.BeforeToolByTabId?.Remove(tab.Id);
                        if (target is null || tab.IsTool || tab.Kind == "terminal" || !present.Add(tab.Id)) continue;
                        if (!view.Documents.TryGetValue(target, out var documents)) view.Documents[target] = documents = [];
                        documents.Add(tab);
                        migrated.Add(tab.Id);
                    }
                    if (target is not null && migrated.Count > 0)
                    {
                        var documents = view.Documents[target];
                        if (!documents.Any(tab => tab.Id == view.Selected.GetValueOrDefault(target)))
                            view.Selected[target] = migrated.Contains(view.Selected.GetValueOrDefault(id) ?? "") ? view.Selected[id] : documents[0].Id;
                        foreach (var pane in view.Panes.GetValueOrDefault(id) ?? [])
                        {
                            var members = pane.TabIds.Where(migrated.Contains).Distinct().ToList();
                            if (members.Count < DockPane.MinMembers) continue;
                            if (!view.Panes.TryGetValue(target, out var panes)) view.Panes[target] = panes = [];
                            var copy = pane.Copy();
                            copy.TabIds = members;
                            if (members.Count != pane.TabIds.Count) copy.Weights = DockPane.Even(members.Count);
                            panes.Add(copy);
                        }
                    }
                }
                view.Selected.Remove(id);
                view.Panes.Remove(id);
                if (view.FocusedGroup == id) view.FocusedGroup = target ?? "";
            }
            view.FocusedAuxiliary.Remove("bottom");
        }
        foreach (var tool in ToolRestore.Where(pair => removed.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
        {
            ToolRestore.Remove(tool);
            ToolRestorePositions.Remove(tool);
        }
    }

    /// <summary>
    /// Folds a centre split by an older layout into its first centre group: the main column holds one
    /// group whose tabs combine only as tab groups (panes). Each view keeps every tab once, in tree order, with its
    /// panes, selection and focus; a second preview stays open as an ordinary tab.
    /// </summary>
    public void MergeCenter()
    {
        if (Center is null || Center.IsLeaf || Groups is null || Workspaces is null) return;
        List<string> leaves;
        try { leaves = Center.Leaves().Where(id => Groups.Any(group => group?.Id == id && group.Region == "center")).Distinct().ToList(); }
        catch (NullReferenceException) { return; }
        if (leaves.Count == 0) return;
        var keep = leaves[0];
        var removed = leaves.Skip(1).ToList();
        foreach (var view in Workspaces.Values)
        {
            if (view?.Documents is null || view.Selected is null || view.Panes is null) continue;
            if (!view.Documents.TryGetValue(keep, out var documents)) view.Documents[keep] = documents = [];
            var present = documents.Select(tab => tab.Id).ToHashSet();
            var preview = documents.Any(tab => tab.Preview);
            foreach (var id in removed)
            {
                var migrated = new HashSet<string>();
                if (view.Documents.Remove(id, out var tabs))
                    foreach (var tab in tabs)
                    {
                        if (!present.Add(tab.Id)) continue;
                        documents.Add(tab.Preview && preview ? tab with { Preview = false } : tab);
                        preview |= tab.Preview;
                        migrated.Add(tab.Id);
                    }
                foreach (var pane in view.Panes.GetValueOrDefault(id) ?? [])
                {
                    var members = pane.TabIds.Where(migrated.Contains).Distinct().ToList();
                    if (members.Count < DockPane.MinMembers) continue;
                    if (!view.Panes.TryGetValue(keep, out var panes)) view.Panes[keep] = panes = [];
                    var copy = pane.Copy();
                    copy.TabIds = members;
                    if (members.Count != pane.TabIds.Count) copy.Weights = DockPane.Even(members.Count);
                    panes.Add(copy);
                }
                if (view.FocusedCenter == id && view.Selected.GetValueOrDefault(id) is { } selected && migrated.Contains(selected))
                    view.Selected[keep] = selected;
                view.Selected.Remove(id);
                view.Panes.Remove(id);
                if (view.FocusedCenter == id) view.FocusedCenter = keep;
                if (view.FocusedGroup == id) view.FocusedGroup = keep;
            }
            if (documents.Count > 0 && !documents.Any(tab => tab.Id == view.Selected.GetValueOrDefault(keep))) view.Selected[keep] = documents[0].Id;
        }
        Groups.RemoveAll(group => group is not null && removed.Contains(group.Id));
        foreach (var tool in ToolRestore?.Where(pair => removed.Contains(pair.Value)).Select(pair => pair.Key).ToArray() ?? [])
        {
            ToolRestore!.Remove(tool);
            ToolRestorePositions?.Remove(tool);
        }
        Center = new() { GroupId = keep };
    }

    /// <summary>Whether an auxiliary group may hold <paramref name="tab"/>: tools and terminals never share a pane.</summary>
    public bool CanJoin(WorkspaceView view, DockGroup group, DockTab tab) => group.Region == "center" || (tab.IsTool
        ? (view.Documents.GetValueOrDefault(group.Id)?.Count ?? 0) == 0
        : group.Tools.Count == 0);

    /// <summary>
    /// Where a terminal goes that may not stay near <paramref name="near"/>: the same region's nearest tool-free
    /// pane, then the last-focused centre group.
    /// </summary>
    public string TerminalTarget(WorkspaceView view, DockGroup? near)
    {
        if (near is not null && near.Region != "center")
        {
            var regional = Groups.Where(group => group.Region == near.Region).ToList();
            var origin = regional.IndexOf(near);
            var sibling = regional.Where(group => group.Id != near.Id && group.Tools.Count == 0)
                .OrderBy(group => Math.Abs(regional.IndexOf(group) - origin)).ThenBy(group => regional.IndexOf(group)).FirstOrDefault();
            if (sibling is not null) return sibling.Id;
        }
        var leaves = Center.Leaves().ToArray();
        return leaves.Contains(view.FocusedCenter) ? view.FocusedCenter : leaves[0];
    }

    /// <summary>
    /// Moves every workspace view's terminals out of tool panes to <see cref="TerminalTarget"/>, keeping their order,
    /// selecting nothing and unfolding nothing, and discards the mixed-order anchors that only a mixed pane needed.
    /// </summary>
    public void SeparatePanes()
    {
        foreach (var view in Workspaces.Values)
        {
            view.BeforeToolByTabId.Clear();
            foreach (var group in Groups.Where(group => group.Region != "center" && group.Tools.Count > 0))
            {
                if (!view.Documents.TryGetValue(group.Id, out var tabs)) continue;
                view.Documents.Remove(group.Id);
                if (tabs.Count == 0) continue;
                var target = TerminalTarget(view, group);
                if (!view.Documents.TryGetValue(target, out var destination)) view.Documents[target] = destination = [];
                destination.AddRange(tabs.Select(tab => tab with { Preview = false }));
                if (!group.Tools.Any(tool => tool.Id == view.Selected.GetValueOrDefault(group.Id))) view.Selected.Remove(group.Id);
            }
        }
    }

    /// <summary>
    /// Makes the left side the fixed Projects rail: every other tool moves to the right side (documents of a left group go to
    /// the centre), extra left groups go, and the side is shown and unfolded. Returns whether anything changed.
    /// </summary>
    public bool PinLeft()
    {
        var lefts = Groups.Where(group => group.Region == "left").ToList();
        var keep = lefts.FirstOrDefault(group => group.Tools.Any(tab => tab.Id == "projects"));
        if (LeftVisible && lefts.Count == 1 && keep is { Folded: false } && keep.Tools.Count == 1) return false;
        var moved = lefts.SelectMany(group => group.Tools).Where(tab => tab.Id != "projects").DistinctBy(tab => tab.Id).ToList();
        var removed = lefts.Where(group => group != keep).Select(group => group.Id).ToHashSet();
        if (keep is null) { keep = new DockGroup { Region = "left" }; Groups.Add(keep); }
        keep.Tools = [Tool("projects")]; keep.Folded = false;
        Groups.RemoveAll(group => group.Region == "left" && group != keep);
        var target = Groups.FirstOrDefault(group => group.Region == "right");
        if (moved.Count > 0)
        {
            if (target is null) { target = new DockGroup { Region = "right" }; Groups.Add(target); }
            target.Tools.AddRange(moved.Where(tab => target.Tools.All(existing => existing.Id != tab.Id)));
            RightVisible = true;
        }
        LeftVisible = true;
        var center = Center.Leaves().FirstOrDefault();
        foreach (var tool in ToolRestore.Where(entry => removed.Contains(entry.Value)).Select(entry => entry.Key).ToArray())
            ToolRestore.Remove(tool);
        foreach (var view in Workspaces.Values)
        {
            foreach (var id in removed)
            {
                if (view.Documents.Remove(id, out var documents) && center is not null)
                {
                    if (!view.Documents.TryGetValue(center, out var list)) view.Documents[center] = list = [];
                    list.AddRange(documents.Select(tab => tab with { Preview = false }));
                }
                view.Selected.Remove(id);
            }
            if (view.FocusedAuxiliary.GetValueOrDefault("left") is { } focused && removed.Contains(focused)) view.FocusedAuxiliary.Remove("left");
        }
        try { SeparatePanes(); }
        catch (Exception error) when (error is NullReferenceException or InvalidOperationException or ArgumentException) { }
        return true;
    }

    /// <summary>The layout a new window starts with: Projects on the left, one center group and one right pane showing Files.</summary>
    public static DockState Default()
    {
        var center = new DockGroup();
        var left = new DockGroup { Region = "left", Tools = [Tool("projects")] };
        var right = new DockGroup { Region = "right", Tools = [Tool("files"), Tool(ReviewTool), Tool("agent"), Tool("forge")] };
        return new() { Center = new() { GroupId = center.Id }, Groups = [center, left, right] };
    }
}