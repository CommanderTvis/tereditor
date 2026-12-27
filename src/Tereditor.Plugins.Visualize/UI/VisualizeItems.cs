using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>What the host last published, per workspace and terminal tab.</summary>
internal sealed class Drawings
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, TerminalVisualization>> byWorkspace = [];
    private readonly Dictionary<(string Workspace, string Tab), int> lives = [];

    public bool Knows(string workspaceId) => byWorkspace.ContainsKey(workspaceId);

    public TerminalVisualization? Get(CompanionHost host) =>
        byWorkspace.GetValueOrDefault(host.WorkspaceId)?.GetValueOrDefault(host.TabKey);

    /// <summary>Names what a tab shows: a drawing cleared and drawn again counts its revisions from 1, so the revision alone does not.</summary>
    public (int Life, int Revision)? Version(CompanionHost host) => Get(host) is { } drawing ? (lives.GetValueOrDefault((host.WorkspaceId, host.TabKey)), drawing.Revision) : null;

    /// <summary>Replaces a workspace's drawings and returns the tabs whose revision is new.</summary>
    public IReadOnlyList<string> Set(VisualizationsChanged payload)
    {
        var previous = byWorkspace.GetValueOrDefault(payload.WorkspaceId);
        byWorkspace[payload.WorkspaceId] = payload.Visualizations;
        foreach (var tabKey in payload.Visualizations.Keys.Where(tabKey => previous?.ContainsKey(tabKey) != true))
            lives[(payload.WorkspaceId, tabKey)] = lives.GetValueOrDefault((payload.WorkspaceId, tabKey)) + 1;
        return [.. payload.Visualizations.Where(entry => previous?.GetValueOrDefault(entry.Key)?.Revision != entry.Value.Revision).Select(entry => entry.Key)];
    }
}

/// <summary>
/// Everything an agent shows in a tab, as the pane lists it: its live drawing and its A2UI surfaces, in the order they
/// first appeared, with the one the agent changed last and the one the user chose. An item keeps its place while it exists,
/// and for a while after: an agent that draws something anew often deletes it and creates it again under the same key. While
/// that may still happen the chosen item, or the last one in an open pane, stays listed: a surface until the agent's turn ends, a
/// cleared drawing for <see cref="WaitForReturn"/>. UI thread only.
/// </summary>
/// <param name="clock">The time, for how long a deleted item is waited for.</param>
/// <param name="status">What the tab's agent does now; null when no agent of the tab is known here.</param>
internal sealed class VisualizeItems(Func<DateTime>? clock = null, Func<CompanionHost, AgentInputStatus?>? status = null) : IDisposable
{
    /// <summary>The key of a tab's live drawing.</summary>
    internal const string DrawingKey = "drawing";

    /// <summary>How long a deleted item is waited for when it is not known whether the agent's turn still runs.</summary>
    internal static readonly TimeSpan WaitForReturn = TimeSpan.FromSeconds(20);

    private const string SurfacePrefix = "surface:";

    /// <summary>The surface id an item key names; null for the drawing.</summary>
    internal static string? SurfaceId(string key) => key.StartsWith(SurfacePrefix, StringComparison.Ordinal) ? key[SurfacePrefix.Length..] : null;

    private sealed class Slot(string key)
    {
        public string Key { get; } = key;
        public string? Title { get; set; }

        /// <summary>When the item was deleted, or when the turn that deleted it was last seen running; null while it exists.</summary>
        public DateTime? Gone { get; set; }

        /// <summary>Whether the agent's turn ran when the item was deleted.</summary>
        public bool InTurn { get; set; }

        /// <summary>Whether the pane still shows the deleted item.</summary>
        public bool Held { get; set; }

        /// <summary>Whether the user closed the item: it is not waited for.</summary>
        public bool Closed { get; set; }

        public bool Listed => Gone is null || Held;
    }

    private sealed class Tab
    {
        public List<Slot> Slots { get; } = [];
        public string? Latest { get; set; }
        public string? Chosen { get; set; }
        public int Changes { get; set; }

        /// <summary>The keys the last publish brought back.</summary>
        public HashSet<string> Returned { get; } = [];

        public Slot? Listed(string? key) => Slots.Find(slot => slot.Key == key && slot.Listed);
    }

    private readonly Func<DateTime> now = clock ?? (() => DateTime.UtcNow);
    private readonly Func<CompanionHost, AgentInputStatus?> statusOf = status ?? (host => AgentPrompts.Find(host.WorkspaceId, host.TabKey)?.Status);
    private readonly Dictionary<(string Workspace, string Tab), Tab> tabs = [];
    private readonly Dictionary<(string Workspace, string Tab), int> panes = [];
    private DispatcherTimer? timer;

    public Drawings Drawings { get; } = new();

    public A2uiClients Surfaces { get; } = new();

    /// <summary>Raised after a publish of either kind was applied, and when a deleted item is no longer waited for.</summary>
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

    /// <summary>The tab's items, by key, in the order the pane shows them; one that is deleted but still waited for in the pane is among them.</summary>
    public IReadOnlyList<string> Keys(CompanionHost host) => Of(host) is { } tab ? [.. tab.Slots.Where(slot => slot.Listed).Select(slot => slot.Key)] : [];

    /// <summary>The item the agent changed last, else the newest one, and a number that grows with every change.</summary>
    public (string? Key, int Changes) Latest(CompanionHost host) =>
        Of(host) is { } tab ? (tab.Latest ?? tab.Slots.FindLast(slot => slot.Listed)?.Key, tab.Changes) : (null, 0);

    public string? Title(CompanionHost host, string key) => Of(host)?.Slots.Find(slot => slot.Key == key)?.Title;

    /// <summary>The item the user chose in the tab's pane, while it is listed.</summary>
    public string? Chosen(CompanionHost host) => Of(host) is { } tab ? tab.Listed(tab.Chosen)?.Key : null;

    /// <summary>The user chose an item: pressed, scrolled to, zoomed, typed or selected in it.</summary>
    public void Choose(CompanionHost host, string key)
    {
        if (Of(host) is { } tab && tab.Listed(key) is not null) tab.Chosen = key;
    }

    /// <summary>
    /// Whether what the last publish brought to the tab may take its pane from another companion: not when it only came back,
    /// and not while the user has chosen an item here.
    /// </summary>
    public bool MayOpen(CompanionHost host, bool drawing) =>
        Of(host) is { } tab && tab.Listed(tab.Chosen) is null && !tab.Returned.Any(key => key == DrawingKey == drawing);

    /// <summary>The user closes an item: when it goes it is not waited for, and one already deleted goes now.</summary>
    public void Close(CompanionHost host, string key)
    {
        if (Of(host) is not { } tab || tab.Slots.Find(slot => slot.Key == key) is not { } slot) return;
        slot.Closed = true;
        if (slot.Gone is null) return;
        tab.Slots.Remove(slot);
        Tidy((host.WorkspaceId, host.TabKey), tab);
        Watch();
        Changed?.Invoke();
    }

    /// <summary>A pane shows the tab's items from now on, until <see cref="Leave"/>.</summary>
    public void Enter(CompanionHost host) => panes[(host.WorkspaceId, host.TabKey)] = panes.GetValueOrDefault((host.WorkspaceId, host.TabKey)) + 1;

    public void Leave(CompanionHost host)
    {
        var key = (host.WorkspaceId, host.TabKey);
        if (panes.GetValueOrDefault(key) is var count && count > 1) panes[key] = count - 1;
        else panes.Remove(key);
    }

    /// <summary>Drops the deleted items that are no longer waited for; the timer calls it, and so can a check.</summary>
    internal void Sweep()
    {
        var listed = false;
        foreach (var (key, tab) in tabs.ToArray())
        {
            listed |= Expire(key, tab);
            Tidy(key, tab);
        }
        Watch();
        if (listed) Changed?.Invoke();
    }

    public void Dispose()
    {
        timer?.Stop();
        timer = null;
    }

    private Tab? Of(CompanionHost host) => tabs.GetValueOrDefault((host.WorkspaceId, host.TabKey));

    private void Touch(string workspaceId, string tabKey, string key)
    {
        if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return;
        tab.Latest = key;
        tab.Changes++;
    }

    private static bool Runs(AgentInputStatus? status) => status is AgentInputStatus.Busy or AgentInputStatus.Dialog;

    // Whether an item the pane showed went.
    private bool Expire((string Workspace, string Tab) key, Tab tab)
    {
        if (!tab.Slots.Exists(slot => slot.Gone is not null)) return false;
        var agent = statusOf(new CompanionHost(key.Workspace, key.Tab));
        var time = now();
        var listed = false;
        tab.Slots.RemoveAll(slot =>
        {
            if (slot.Gone is not { } since) return false;
            if (slot.InTurn && Runs(agent)) { slot.Gone = time; return false; }
            // The turn that deleted it ended without it; a turn no longer known leaves the time to decide.
            if (!(slot.InTurn && agent == AgentInputStatus.Idle) && time - since < WaitForReturn) return false;
            listed |= slot.Held;
            return true;
        });
        return listed;
    }

    private void Tidy((string Workspace, string Tab) key, Tab tab)
    {
        if (tab.Listed(tab.Latest) is null) tab.Latest = null;
        if (!tab.Slots.Exists(slot => slot.Key == tab.Chosen)) tab.Chosen = null;
        if (tab.Slots.Count > 0) return;
        tabs.Remove(key);
        Surfaces.Drop(new CompanionHost(key.Workspace, key.Tab));
    }

    private void Watch()
    {
        var waiting = tabs.Values.Any(tab => tab.Slots.Exists(slot => slot.Gone is not null));
        if (waiting && timer is null)
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => Sweep();
            timer.Start();
        }
        else if (!waiting) Dispose();
    }

    private void Sync(string workspaceId, IEnumerable<string> tabKeys, bool drawingLeads)
    {
        foreach (var tabKey in tabs.Keys.Where(key => key.Workspace == workspaceId).Select(key => key.Tab).Union(tabKeys).ToArray())
        {
            var host = new CompanionHost(workspaceId, tabKey);
            var present = new Dictionary<string, string>();
            if (Drawings.Get(host) is { } drawing) present.Add(DrawingKey, drawing.Title);
            if (Surfaces.Get(host) is { } client)
                foreach (var surface in client.Surfaces) present.Add(SurfacePrefix + surface.Id, A2uiClients.Title(surface));
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab))
            {
                if (present.Count == 0) continue;
                tabs[(workspaceId, tabKey)] = tab = new Tab();
            }
            Expire((workspaceId, tabKey), tab);
            tab.Returned.Clear();
            tab.Slots.RemoveAll(slot => slot.Closed && !present.ContainsKey(slot.Key));
            foreach (var slot in tab.Slots.Where(slot => slot.Gone is null && !present.ContainsKey(slot.Key)))
            {
                slot.Gone = now();
                // A new drawing replaces the old one without a clear, so a cleared one is most often meant to go: it is waited for only briefly.
                slot.InTurn = slot.Key != DrawingKey && Runs(statusOf(host));
                // Only what the user looks at stays in sight: the item they chose, and what would leave an open pane empty.
                slot.Held = panes.ContainsKey((workspaceId, tabKey)) && (slot.Key == tab.Chosen || present.Count == 0);
            }
            foreach (var (key, title) in present)
            {
                if (tab.Slots.Find(slot => slot.Key == key) is not { } slot)
                {
                    slot = new Slot(key);
                    if (drawingLeads && key == DrawingKey) tab.Slots.Insert(0, slot);
                    else tab.Slots.Add(slot);
                }
                else if (slot.Gone is not null)
                {
                    slot.Gone = null;
                    slot.Held = false;
                    tab.Returned.Add(key);
                }
                slot.Title = title;
            }
            Tidy((workspaceId, tabKey), tab);
        }
        Watch();
    }
}