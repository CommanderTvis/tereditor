using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Blueprint.UI;

internal sealed class BlueprintStore(IPluginUIContext context) : IDisposable
{
    private readonly Dictionary<string, BlueprintState?> states = [];
    private readonly Dictionary<string, IDisposable> subscriptions = [];
    private bool disposed;
    public event Action<string>? Changed;
    public bool Loaded(string workspace) => states.ContainsKey(workspace);
    public BlueprintState? Get(string workspace) => states.GetValueOrDefault(workspace);

    // A terminal can belong to a directory that is no workspace, such as the home directory; that one must get no subscription or file watch.
    private bool Known(string workspace) => context.Host().Workspaces.Values.Any(workspaces => workspaces.Any(known => known.Id == workspace));

    public void Follow(string workspace)
    {
        if (disposed || !Known(workspace) || subscriptions.ContainsKey(workspace)) return;
        subscriptions[workspace] = context.Subscribe(BlueprintContract.Changed, payload => Set(payload.WorkspaceId, payload.State), new BlueprintScope(workspace));
        _ = Watch(workspace);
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
    }

    public void Dispose()
    {
        disposed = true;
        foreach (var subscription in subscriptions.Values) subscription.Dispose();
        subscriptions.Clear();
        states.Clear();
    }
}