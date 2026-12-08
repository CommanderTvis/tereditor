using System.Collections.Concurrent;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>Child plugins (Children.SPEC.md): their profiles, and what ACP does with them for the agents they serve.</summary>
internal sealed partial class AcpChatHost
{
    // The plan each agent named in its last session answer, by agent id; kept for this run of the app only.
    private readonly ConcurrentDictionary<string, string> plans = new();

    /// <summary>The child plugins that are on now.</summary>
    internal AcpChildren Children { get; } = new();

    private void RegisterChildren()
    {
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
        Children.Of(agentId, ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId)?.AgentName);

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