using System.Runtime.CompilerServices;
using System.Threading.Channels;

using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

public sealed partial class HostStateStore
{
    private readonly List<Channel<LifecycleEvent>> lifecycleWatchers = [];
    private readonly SemaphoreSlim workspaceGate = new(1, 1);

    private sealed class Gate(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    /// <summary>
    /// Serialises work that reads worktrees from Git and then rewrites the registry, across every session of this
    /// host: a slow list must not write back what a create or removal has changed since it read. Slow work that needs no
    /// registry, such as a fetch or deleting a checkout, stays outside, or every list and project open would wait for it.
    /// </summary>
    public async Task<IDisposable> LockWorkspacesAsync(CancellationToken cancellationToken)
    {
        // A contended gate must not resume on the caller's UI thread just to hand back the lease.
        await workspaceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Gate(workspaceGate);
    }

    private static bool ValidWorkspace(WorkspaceRecord? workspace) => workspace is { Id.Length: > 0, Branch: not null, BaseBranch: not null } &&
        workspace.Kind is WorkspaceKinds.Default or WorkspaceKinds.Managed or WorkspaceKinds.External &&
        ValidPath(workspace.ProjectRoot ?? "") && ValidPath(workspace.Path ?? "") &&
        (workspace.Kind == WorkspaceKinds.Default) == (workspace.Path == workspace.ProjectRoot);

    /// <summary>
    /// Rewrites the workspace registry atomically. A record that leaves it loses its label, creation base and
    /// review target, and <see cref="WorkspaceRemoved"/> is raised with its path; the result is saved before the snapshot
    /// and the lifecycle events of the difference are published. <paramref name="change"/> runs with no lock held and may
    /// run more than once, the last run being the one that counts; it must not change the state.
    /// </summary>
    public IReadOnlyList<WorkspaceRecord> ChangeWorkspaces(Func<IReadOnlyList<WorkspaceRecord>, IEnumerable<WorkspaceRecord>> change)
    {
        string[] removed = [];
        var published = Mutate(current =>
        {
            removed = [];
            // Each project's Default workspace leads its rows, as every client lists them.
            var next = change(current.Workspaces).Where(ValidWorkspace).OrderBy(workspace => workspace.Kind != WorkspaceKinds.Default).ToArray();
            if (next.SequenceEqual(current.Workspaces)) return current;
            var paths = next.Select(workspace => workspace.Path).ToHashSet();
            removed = current.Workspaces.Select(workspace => workspace.Path).Where(path => !paths.Contains(path)).ToArray();
            var configurations = current.WorkspaceLanguages.ToDictionary();
            foreach (var added in next.Where(workspace => !current.Workspaces.Any(known => known.Path == workspace.Path)))
                if (added.Kind != WorkspaceKinds.Default && !configurations.ContainsKey(added.Path))
                    configurations[added.Path] = WithoutAutoStart(configurations.GetValueOrDefault(added.ProjectRoot) ?? "{}");
            var result = current with { Workspaces = next, WorkspaceLanguages = configurations };
            foreach (var gone in removed)
                result = result with
                {
                    WorkspaceLanguages = Without(result.WorkspaceLanguages, gone),
                    WorkspaceLabels = Without(result.WorkspaceLabels, gone),
                    UnreadWorkspaces = Without(result.UnreadWorkspaces, gone),
                    WorkspaceBases = Without(result.WorkspaceBases, gone),
                    WorkspaceDiffBases = Without(result.WorkspaceDiffBases, gone)
                };
            // A path is reused by the next workspace made there, so its creator must not outlive it.
            if (result.WorkspaceCreators.Any(entry => removed.Contains(entry.Workspace)))
                result = result with { WorkspaceCreators = result.WorkspaceCreators.Where(entry => !removed.Contains(entry.Workspace)).ToArray() };
            return result;
        });
        foreach (var path in removed) WorkspaceRemoved?.Invoke(path);
        return published.Workspaces;
    }

    /// <summary>A created workspace inherits a server's options but not its autoStart: it starts servers on demand.</summary>
    private static string WithoutAutoStart(string configurations)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(configurations) is not System.Text.Json.Nodes.JsonObject servers) return "{}";
        foreach (var server in servers) if (server.Value is System.Text.Json.Nodes.JsonObject options) options.Remove("autoStart");
        return servers.ToJsonString();
    }

    internal void SetInferredWorkspaceLabel(string path, string title) => Mutate(current =>
        current.WorkspaceLabels.ContainsKey(path) || !current.Workspaces.Any(workspace => workspace.Path == path) ? current
            : current with { WorkspaceLabels = new Dictionary<string, string>(current.WorkspaceLabels) { [path] = title } });

    /// <summary>Records the ref a workspace was just created from as its review target, clearing any override left at that path.</summary>
    public void RecordWorkspaceBase(string path, string reference) => Mutate(current => current with
    {
        WorkspaceBases = new Dictionary<string, string>(current.WorkspaceBases) { [path] = GitRefs.Require(reference) },
        WorkspaceDiffBases = Without(current.WorkspaceDiffBases, path)
    });

    /// <summary>What opens, closes, appears and goes from now on. It replays nothing: read the snapshot for the present state.</summary>
    public async IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<LifecycleEvent>(new() { SingleReader = true });
        lock (gate) lifecycleWatchers.Add(channel);
        try
        {
            // Like WatchAsync, a lifecycle stream never resumes on its caller's synchronization context.
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return item;
        }
        finally { lock (gate) lifecycleWatchers.Remove(channel); }
    }

    private void PublishLifecycle(HostState previous, HostState next)
    {
        if (lifecycleWatchers.Count == 0 || ReferenceEquals(previous.Projects, next.Projects) && ReferenceEquals(previous.Workspaces, next.Workspaces)) return;
        var events = new List<LifecycleEvent>();
        events.AddRange(previous.Projects.Except(next.Projects).Select(project => new LifecycleEvent(LifecycleEvent.Projects, "closed", project)));
        events.AddRange(next.Projects.Except(previous.Projects).Select(project => new LifecycleEvent(LifecycleEvent.Projects, "opened", project)));
        var before = previous.Workspaces.ToDictionary(workspace => workspace.Id);
        foreach (var workspace in next.Workspaces)
        {
            if (!before.Remove(workspace.Id, out var known)) events.Add(new(LifecycleEvent.Workspaces, "created", workspace.ProjectRoot, workspace.Id, workspace));
            else if (known != workspace) events.Add(new(LifecycleEvent.Workspaces, "updated", workspace.ProjectRoot, workspace.Id, workspace));
        }
        events.AddRange(before.Values.Select(workspace => new LifecycleEvent(LifecycleEvent.Workspaces, "removed", workspace.ProjectRoot, workspace.Id)));
        foreach (var item in events)
            foreach (var watcher in lifecycleWatchers) watcher.Writer.TryWrite(item);
    }
}