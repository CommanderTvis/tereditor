using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.SpecDialect;

namespace Tereditor.Plugins.Blueprint.UI;

internal sealed class BlueprintStore(IPluginUIContext context) : IDisposable
{
    private readonly Dictionary<string, BlueprintState?> states = [];
    private readonly Dictionary<string, IDisposable> subscriptions = [];
    private readonly Dictionary<string, IReadOnlyList<SpecGraphNode>> graphs = [];
    private readonly Dictionary<string, int> revisions = [];
    private bool disposed;
    public event Action<string>? Changed;
    public bool Loaded(string workspace) => states.ContainsKey(workspace);
    public BlueprintState? Get(string workspace) => states.GetValueOrDefault(workspace);
    public string? SpecPath(string workspace, string id) => graphs.GetValueOrDefault(workspace)?.FirstOrDefault(node => node.Id == id)?.Path;
    private bool Known(string workspace) => context.Host().Workspaces.Values.Any(workspaces => workspaces.Any(known => known.Id == workspace));

    public void Follow(string workspace)
    {
        if (disposed || !Known(workspace) || subscriptions.ContainsKey(workspace)) return;
        subscriptions[workspace] = context.Subscribe(BlueprintContract.Changed, payload => Set(payload.WorkspaceId, payload.State), new BlueprintScope(workspace));
        _ = Watch(workspace);
        RefreshGraph(workspace);
    }

#pragma warning disable TDT001 // A change event refreshes the graph; nothing awaits it, and it handles its own failures.
    public async void RefreshGraph(string workspace)
#pragma warning restore TDT001
    {
        if (disposed || !Known(workspace)) return;
        var revision = context.Host().WorkspaceRevisions.GetValueOrDefault(workspace);
        if (revisions.TryGetValue(workspace, out var known) && known == revision) return;
        revisions[workspace] = revision;
        try
        {
            var graph = await context.Dependency(SpecDialectContract.Contract).RequestAsync(SpecDialectContract.Graph, new(workspace));
            if (disposed || !Known(workspace) || revisions.GetValueOrDefault(workspace) != revision) return;
            graphs[workspace] = graph.Nodes;
            Changed?.Invoke(workspace);
        }
        catch (Exception error) { if (!disposed && Known(workspace)) context.Log.Warn("Could not read Blueprint's spec links", new Dictionary<string, string> { ["workspace"] = workspace, ["message"] = error.Message }); }
    }

    private async Task Watch(string workspace)
    {
        try { await context.WatchWorkspaceAsync(workspace); }
        catch (Exception error) { context.Log.Warn("Could not watch Blueprint's workspace", new Dictionary<string, string> { ["workspace"] = workspace, ["message"] = error.Message }); }
    }

    public void Set(string workspace, BlueprintState? state)
    {
        states[workspace] = state;
        Changed?.Invoke(workspace);
        context.Invalidate();
        if (state?.Author is BlueprintTerminalAuthor author && context.Host().Terminals.GetValueOrDefault(workspace)?.Any(tab => tab.TabKey == author.TabKey) == true)
            context.FocusCompanion(new(workspace, author.TabKey), "blueprint");
    }

    public void Evict(string workspace)
    {
        if (subscriptions.Remove(workspace, out var subscription)) subscription.Dispose();
        states.Remove(workspace);
        graphs.Remove(workspace); revisions.Remove(workspace);
    }

    public void Dispose()
    {
        disposed = true;
        foreach (var subscription in subscriptions.Values) subscription.Dispose();
        subscriptions.Clear();
        states.Clear();
    }
}