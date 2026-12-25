using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>What the host last published, per workspace and terminal tab.</summary>
internal sealed class Drawings
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, TerminalVisualization>> byWorkspace = [];

    public bool Knows(string workspaceId) => byWorkspace.ContainsKey(workspaceId);

    public TerminalVisualization? Get(CompanionHost host) =>
        byWorkspace.GetValueOrDefault(host.WorkspaceId)?.GetValueOrDefault(host.TabKey);

    /// <summary>Replaces a workspace's drawings and returns the tabs whose revision is new.</summary>
    public IReadOnlyList<string> Set(VisualizationsChanged payload)
    {
        var previous = byWorkspace.GetValueOrDefault(payload.WorkspaceId);
        byWorkspace[payload.WorkspaceId] = payload.Visualizations;
        return [.. payload.Visualizations.Where(entry => previous?.GetValueOrDefault(entry.Key)?.Revision != entry.Value.Revision).Select(entry => entry.Key)];
    }
}

/// <summary>
/// Everything an agent shows in a tab, as the pane lists it: its live drawing and its A2UI surfaces, in the order they
/// first appeared, with the one the agent changed last. An item keeps its place while it exists, so an update never
/// moves a field the user types in. UI thread only.
/// </summary>
internal sealed class VisualizeItems
{
    /// <summary>The key of a tab's live drawing.</summary>
    internal const string DrawingKey = "drawing";

    private const string SurfacePrefix = "surface:";

    /// <summary>The surface id an item key names; null for the drawing.</summary>
    internal static string? SurfaceId(string key) => key.StartsWith(SurfacePrefix, StringComparison.Ordinal) ? key[SurfacePrefix.Length..] : null;

    private sealed class Tab
    {
        public List<string> Keys { get; } = [];
        public string? Latest { get; set; }
        public int Changes { get; set; }
    }

    private readonly Dictionary<(string Workspace, string Tab), Tab> tabs = [];

    public Drawings Drawings { get; } = new();

    public A2uiClients Surfaces { get; } = new();

    /// <summary>Raised after a publish of either kind was applied.</summary>
    public event Action? Changed;

    /// <summary>Applies the drawings of a workspace and returns the tabs whose revision is new.</summary>
    public IReadOnlyList<string> Apply(VisualizationsChanged payload)
    {
        // What the host held before this client looked is not news, and leads its tab's surfaces whichever arrives first.
        var held = !Drawings.Knows(payload.WorkspaceId);
        var drawn = Drawings.Set(payload);
        Sync(payload.WorkspaceId, payload.Visualizations.Keys, held);
        if (!held)
            foreach (var tabKey in drawn) Touch(payload.WorkspaceId, tabKey, DrawingKey);
        Changed?.Invoke();
        return drawn;
    }

    /// <summary>Applies the surfaces of a workspace and returns the tabs that gained their first one.</summary>
    public IReadOnlyList<string> Apply(A2uiChanged payload)
    {
        var held = !Surfaces.Knows(payload.WorkspaceId);
        var changes = Surfaces.Apply(payload);
        Sync(payload.WorkspaceId, payload.Tabs.Keys, false);
        if (!held)
            foreach (var change in changes)
                if (change.Surface is { } surfaceId) Touch(payload.WorkspaceId, change.TabKey, SurfacePrefix + surfaceId);
        Changed?.Invoke();
        return [.. changes.Where(change => change.Opened).Select(change => change.TabKey)];
    }

    /// <summary>The tab's items, by key, in the order the pane shows them.</summary>
    public IReadOnlyList<string> Keys(CompanionHost host) => Of(host)?.Keys ?? [];

    /// <summary>The item the agent changed last, else the newest one, and a number that grows with every change.</summary>
    public (string? Key, int Changes) Latest(CompanionHost host) => Of(host) is { } tab ? (tab.Latest ?? tab.Keys.LastOrDefault(), tab.Changes) : (null, 0);

    public string? Title(CompanionHost host, string key) => SurfaceId(key) is { } surfaceId
        ? Surfaces.Get(host)?.Session.Surface(surfaceId) is { } surface ? A2uiClients.Title(surface) : null
        : Drawings.Get(host)?.Title;

    private Tab? Of(CompanionHost host) => tabs.GetValueOrDefault((host.WorkspaceId, host.TabKey));

    private void Touch(string workspaceId, string tabKey, string key)
    {
        if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return;
        tab.Latest = key;
        tab.Changes++;
    }

    private void Sync(string workspaceId, IEnumerable<string> tabKeys, bool drawingLeads)
    {
        foreach (var tabKey in tabs.Keys.Where(key => key.Workspace == workspaceId).Select(key => key.Tab).Union(tabKeys).ToArray())
        {
            var host = new CompanionHost(workspaceId, tabKey);
            var present = new List<string>();
            if (Drawings.Get(host) is not null) present.Add(DrawingKey);
            if (Surfaces.Get(host) is { } client) present.AddRange(client.Surfaces.Select(surface => SurfacePrefix + surface.Id));
            if (present.Count == 0) { tabs.Remove((workspaceId, tabKey)); continue; }
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) tabs[(workspaceId, tabKey)] = tab = new Tab();
            tab.Keys.RemoveAll(key => !present.Contains(key));
            foreach (var key in present.Where(key => !tab.Keys.Contains(key)).ToArray())
                if (drawingLeads && key == DrawingKey) tab.Keys.Insert(0, key);
                else tab.Keys.Add(key);
            if (tab.Latest is { } latest && !tab.Keys.Contains(latest)) tab.Latest = null;
        }
    }
}
