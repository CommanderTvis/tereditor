using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.SpecDialect;

/// <summary>The spec dialect's host half: the per-workspace graph read, its eviction on workspace removal, and the MCP spec tools.</summary>
public sealed class SpecDialectHost : PluginHostModule
{
    public override PluginContract Contract => SpecDialectContract.Contract;

    public override IJsonTypeInfoResolver Json => SpecHostJson.Default;

    /// <summary>The list item about the <c>spec_*</c> tools in the instructions agent plugins give sessions (H20).</summary>
    internal const string Guidance = "If this project uses a spec graph and the `spec_*` tools are available, you MUST use them (`spec_graph`, `spec_get`, `spec_grep`) to read the affected specs before changing governed behavior, and maintain and validate (`spec_validate`) them in the same change. Projects without specs need no spec workflow; do not create specs unless asked.";

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        context.Prompt(new PromptContribution { Id = "spec-tools", Title = "Spec tools", Description = "Read, maintain and validate the project's spec graph with the spec_* tools.", Text = Guidance, Order = 20 });
        // A workspace id is its worktree root; once resolved, its index is reused until the workspace goes away.
        var indexes = new ConcurrentDictionary<string, SpecIndex>(StringComparer.Ordinal);

        async ValueTask<SpecGraphSnapshot> GraphAsync(string workspaceId, CancellationToken ct)
        {
            var workspace = await context.WorkspaceAsync(workspaceId, ct) ?? throw new InvalidOperationException($"Unknown workspace: {workspaceId}");
            await context.WatchWorkspaceAsync(workspaceId, ct);
            if (!indexes.TryGetValue(workspaceId, out var index))
            {
                index = indexes.GetOrAdd(workspaceId, _ => new SpecIndex(workspace.Path));
            }
            return new(await Task.Run(() => index.ReadAsync(ct), ct));
        }

        context.Method(SpecDialectContract.Graph, (parameters, _, ct) => GraphAsync(parameters.WorkspaceId, ct));
        context.OnWorkspace(change =>
        {
            if (change is not WorkspaceRemoved removed) return;
            indexes.TryRemove(removed.Id, out _);
            SpecTools.Forget(removed.Id);
        });
        // A tool works on the caller's own checkout unless it names another workspace of the same project.
        async ValueTask<(string? Root, string? Error)> ResolveRoot(PluginToolContext call, string? workspace, CancellationToken ct)
        {
            if (workspace is null) return (call.Cwd, null);
            if (!Path.IsPathFullyQualified(workspace)) return (null, "workspace must be an absolute path.");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            var own = await context.WorkspaceAsync(call.WorkspaceId ?? call.Cwd, ct);
            var target = await context.WorkspaceAsync(path, ct);
            return own is not null && target is not null && target.ProjectId == own.ProjectId ? (target.Path, null) : (null, $"{workspace} is not a workspace of this project.");
        }
        foreach (var tool in SpecTools.All(ResolveRoot)) context.Tool(tool);
        return ValueTask.FromResult<PluginDisposer?>(null);
    }
}