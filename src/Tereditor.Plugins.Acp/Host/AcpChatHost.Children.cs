using System.Collections.Concurrent;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>Child plugins: their profiles, and what ACP does with them for the agents they serve.</summary>
internal sealed partial class AcpChatHost
{
    // The plan each agent named in its last session answer, by agent id; kept for this run of the app only.
    private readonly ConcurrentDictionary<string, string> plans = new();

    /// <summary>The child plugins that are on now.</summary>
    internal AcpChildren Children { get; } = new();

    /// <summary>How long the pane waits for a child's answer; then it says the child did not answer.</summary>
    internal static TimeSpan ChildTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<AcpChildAnswer>> childAsks = new();

    /// <summary>The list with the child serving each agent (its label and plugin id) and what the pane shows for the children's terminals.</summary>
    private AcpAgentList WithChildren(AcpAgentList list)
    {
        var terminals = TerminalMap(list);
        var served = list.Agents.Concat(terminals.Values.Where(entry => entry.Origin == "terminal"))
            .Select(agent => (agent.Id, Child: Children.Of(agent))).Where(pair => pair.Child is not null).ToArray();
        return list with
        {
            Children = served.ToDictionary(pair => pair.Id, pair => pair.Child!.Label),
            ChildPlugins = served.ToDictionary(pair => pair.Id, pair => pair.Child!.PluginId),
            Terminals = terminals,
            Bypass = [.. list.Agents.Where(agent => Children.Of(agent)?.SkipsPermissions(agent) == true).Select(agent => agent.Id)],
            ChildRegistrations = [.. Children.All.OrderBy(profile => profile.PluginId, StringComparer.Ordinal).Select(profile => new AcpChildRegistration(profile.PluginId, profile.Label, profile.AgentIds))]
        };
    }

    /// <summary>What the pane shows for each child's terminals, by agent record kind: the first enabled agent the child serves, else the child's own entry.</summary>
    private Dictionary<string, AcpAgentEntry> TerminalMap(AcpAgentList list) =>
        Children.All.Where(profile => profile.Terminal is not null).ToDictionary(profile => profile.Terminal!.Kind, profile =>
            list.Agents.FirstOrDefault(agent => agent.Enabled && Children.Of(agent)?.PluginId == profile.PluginId) ?? AcpChildren.TerminalEntry(profile)!);

    /// <summary>The configured agent with this id, or the entry of a child's terminal sessions; null when there is neither.</summary>
    private AcpAgentEntry? PaneEntry(string agentId) =>
        ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId)
        ?? Children.All.Select(AcpChildren.TerminalEntry).FirstOrDefault(entry => entry?.Id == agentId);

    /// <summary>
    /// Asks the agent's child about its files in a workspace and waits a few seconds for the answer. The child sees the agent's id, its working
    /// folder and the values of the launch variables it named (the entry's own first, then the host's); nothing else of the environment.
    /// </summary>
    internal async Task<AcpChildInfo> ChildInfoAsync(string workspaceId, string agentId, CancellationToken cancellationToken)
    {
        var entry = PaneEntry(agentId);
        if (entry is null || Children.Of(entry) is not { } child) return new("", null);
        var info = await AskChildAsync(entry, child, workspaceId, null, cancellationToken);
        return info with { HasUsage = child.UsageArgs.Count > 0, Usage = usages.GetValueOrDefault(entry.Id) };
    }

    private async Task<AcpChildInfo> AskChildAsync(AcpAgentEntry entry, AcpChildProfile child, string workspaceId, AcpChildUsageOutput? usage, CancellationToken cancellationToken)
    {
        var root = (await context.WorkspaceAsync(workspaceId, cancellationToken))?.Path ?? workspaceId;
        var folder = entry.Cwd.Length > 0 ? entry.Cwd : root;
        var variables = new Dictionary<string, string>();
        foreach (var name in child.LaunchVariables.Distinct(StringComparer.Ordinal))
            if ((entry.Env.TryGetValue(name, out var own) ? own : EnvironmentVariable(name)) is { } value) variables[name] = value;
        // Credentials: whether each is set, never the value.
        IReadOnlyList<string> set = [.. child.CredentialVariables.Distinct(StringComparer.Ordinal)
            .Where(name => (entry.Env.TryGetValue(name, out var own) ? own : EnvironmentVariable(name)) is { Length: > 0 })];
        var id = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<AcpChildAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        childAsks[id] = reply;
        try
        {
            context.Publish(AcpContract.ChildAsk, new AcpChildAsk(id, child.PluginId, entry.Id, workspaceId, folder, variables) { WorkspaceRoot = root, SetVariables = set, UsageOutput = usage });
            return new(child.Label, await reply.Task.WaitAsync(ChildTimeout, cancellationToken));
        }
        catch (TimeoutException) { return new(child.Label, null, child.Label + " did not answer in time. Try again."); }
        finally { childAsks.TryRemove(id, out _); }
    }

    /// <summary>Creates a file the child offered, empty, after asking the child again: only a path it offers now, inside the agent's folder, and not there yet.</summary>
    internal async Task<AcpChildInfo> ChildCreateAsync(AcpChildCreateParams p, CancellationToken cancellationToken)
    {
        var info = await ChildInfoAsync(p.WorkspaceId, p.AgentId, cancellationToken);
        if (info.Answer?.Offers.FirstOrDefault(offer => offer.Path == p.Path) is null) throw new InvalidOperationException("The agent's plugin does not offer that file now.");
        var entry = PaneEntry(p.AgentId) ?? throw new InvalidOperationException("That agent is not set up.");
        var root = Path.GetFullPath(entry.Cwd.Length > 0 ? entry.Cwd : (await context.WorkspaceAsync(p.WorkspaceId, cancellationToken))?.Path ?? p.WorkspaceId);
        var path = Path.GetFullPath(p.Path);
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Only a file inside the workspace can be created.");
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        }, cancellationToken);
        return await ChildInfoAsync(p.WorkspaceId, p.AgentId, cancellationToken);
    }

    private void RegisterChildren()
    {
        Children.Changed += () => context.Publish(AcpContract.ChildrenChanged, new AcpNoParams());
        context.Method(AcpContract.ChildAnswer, (p, _, _) =>
        {
            if (childAsks.TryRemove(p.QueryId, out var waiting)) waiting.TrySetResult(p);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(AcpContract.Child, async (p, _, ct) => await ChildInfoAsync(p.WorkspaceId, p.AgentId, ct));
        context.Method(AcpContract.ChildCreate, async (p, _, ct) => await ChildCreateAsync(p, ct));
        context.Method(AcpContract.ChildUsage, async (p, _, ct) => await ChildUsageAsync(p, ct));
        context.Method(AcpContract.ChildRegister, (p, _, _) =>
        {
            Children.Register(p);
            context.Log.Info($"{p.Label} serves {string.Join(", ", p.AgentIds.Concat(p.AgentNames).Distinct())}.");
            return ValueTask.FromResult(new Ack());
        });
        context.Method(AcpContract.ChildWithdraw, (p, _, _) =>
        {
            Children.Withdraw(p.PluginId);
            return ValueTask.FromResult(new Ack());
        });
    }

    /// <summary>The child serving an agent now, by its id or by the name it gave at its last start; null when none is on.</summary>
    internal AcpChildProfile? ChildOf(string agentId) =>
        ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) is { } entry ? Children.Of(entry) : Children.Of(agentId, null);

    /// <summary>The plan the agent named, while a child that reads it is on.</summary>
    private string PlanOf(AcpAgentEntry entry) => ChildOf(entry.Id) is { PlanPath.Length: > 0 } ? plans.GetValueOrDefault(entry.Id, "") : "";

    /// <summary>Reads the plan name where the agent's child says a session answer carries it; an answer without it keeps the last one.</summary>
    private void NotePlan(string agentId, JsonObject answer)
    {
        if (ChildOf(agentId) is { PlanPath.Length: > 0 } child && AcpJsonPath.Text(answer, child.PlanPath) is { Length: > 0 } plan)
            plans[agentId] = plan.Length > 80 ? plan[..80] : plan;
    }

    /// <summary>Keeps the name the agent gave in <c>agentInfo.name</c>, so a child can match a custom agent before it starts again.</summary>
    private void RememberAgentName(string id, string? name)
    {
        if (name is null) return;
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            if (all.FirstOrDefault(existing => existing.Id == id) is not { } entry || entry.AgentName == name) return;
            entry.AgentName = name;
            context.WriteState(AgentsState, all);
        }
    }
}