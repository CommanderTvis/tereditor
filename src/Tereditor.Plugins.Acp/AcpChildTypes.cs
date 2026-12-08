namespace Tereditor.Plugins.Acp;

/// <summary>
/// What a child plugin tells ACP about the agent it serves (Children.SPEC.md): which agents it matches and where that agent reads and writes the
/// few things ACP's wire does not cover. Sent with <see cref="AcpContract.ChildRegister"/> when the child activates; names and paths only, never a value.
/// A path is dotted (<c>_meta.vendor.systemPrompt.append</c>): each part is one JSON property name.
/// </summary>
/// <param name="PluginId">The child plugin's id; a second register from the same id replaces the first.</param>
/// <param name="Label">The child's name as the Plugins page shows it.</param>
public sealed record AcpChildProfile(string PluginId, string Label)
{
    /// <summary>Registry ids the child serves: an installed registry agent with one of these ids matches.</summary>
    public IReadOnlyList<string> AgentIds { get; init; } = [];
    /// <summary><c>agentInfo.name</c> values the child serves (compared without case): a custom agent that answers with one matches after its first start.</summary>
    public IReadOnlyList<string> AgentNames { get; init; } = [];
    /// <summary>Launch variables the child must see to find the agent's files (names only); ACP sends their values in each ask.</summary>
    public IReadOnlyList<string> LaunchVariables { get; init; } = [];
    /// <summary>Where the agent's <c>initialize</c> answer says it takes appended instructions (a true value), for an agent without the standard <c>systemPrompt</c>.</summary>
    public string InstructionsAdvertised { get; init; } = "";
    /// <summary>Where in <c>session/new</c>, <c>load</c> and <c>resume</c> the appended instructions go, as a string.</summary>
    public string InstructionsPath { get; init; } = "";
    /// <summary>Where a session answer carries the name of the user's plan.</summary>
    public string PlanPath { get; init; } = "";
    /// <summary>Workspace folders that control the agent (hooks, rules, settings): a write the agent makes there through the client asks first.</summary>
    public IReadOnlyList<string> ProtectedFolders { get; init; } = [];
    /// <summary>Why a write to <see cref="ProtectedFolders"/> asks, as one plain sentence.</summary>
    public string ProtectedWhy { get; init; } = "";
}

/// <summary>Removes a child's profile: the child stopped. Its agents go back to what ACP gives every agent.</summary>
public sealed record AcpChildWithdraw(string PluginId);