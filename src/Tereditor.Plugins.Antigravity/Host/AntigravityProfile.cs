using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// What ACP needs to know about Antigravity's ACP server (antigravity-acp 1.5.2, the Linux x86_64 package, read and never run): its registry id
/// and <c>agentInfo.name</c>, where it advertises and takes appended instructions, where session answers carry the plan, and the workspace
/// folders that hold its hooks, rules, skills and settings.
/// </summary>
internal static class AntigravityProfile
{
    /// <summary>The registry id, which is also the name the agent gives in <c>agentInfo.name</c>.</summary>
    public const string AgentId = "antigravity-acp";

    /// <summary>
    /// The variable that moves the agent's home folder away from <c>~/.gemini</c>; an empty one counts as not set (<c>paths.py</c>). Tereditor never
    /// sets it, so the user's skills, hooks and logins work in both places.
    /// </summary>
    public const string HomeVariable = "GEMINI_HOME";

    /// <summary>The variable that makes the agent trust every workspace, so workspace hooks run without asking.</summary>
    public const string TrustOffVariable = "AGY_ACP_DISABLE_WORKSPACE_TRUST";

    public static readonly AcpChildProfile Profile = new(AntigravityManifest.Id, "Google Antigravity")
    {
        AgentIds = [AgentId],
        AgentNames = [AgentId],
        LaunchVariables = [HomeVariable, TrustOffVariable],
        // Its server checks every mcpServers name against ^[a-zA-Z0-9_-]+$ (1.5.2 answers -32602 string_pattern_mismatch) and opens no session.
        PlainMcpNames = true,
        // On the "allow always" answer of a high-risk tool: {severity, risk, title, message} (server.py).
        OptionWarningKey = "agy.security.warning",
        CredentialVariables = [.. AntigravityAccount.Variables.Select(variable => variable.Name)],
        // The server does not advertise the standard systemPrompt, so without these two it would get no instructions (system_prompt.py).
        InstructionsAdvertised = "agentCapabilities._meta.antigravity.systemPrompt.append",
        InstructionsPath = "_meta.antigravity.systemPrompt.append",
        PlanPath = "_meta.antigravity.tier.name",
        ProtectedFolders = [".agents", ".agent", "_agents", "_agent", ".gemini", ".aiexclude", ".antigravityignore"],
        ProtectedWhy = "These hold Antigravity's hooks, rules, skills, settings and ignore rules. Hooks run commands.",
        // Antigravity CLI 1.5.32 serves ACP as `antigravity acp` and prints the account's quota with `antigravity usage --json`:
        // no model turn (its answer counts zero tokens) and no prompt, so it may run by itself while the Account tab is shown.
        UsageArgs = ["usage", "--json"],
        UsageFirstArg = "acp",
        // `antigravity acp` lists no mode that stops the questions (1.6.2: default, accept-edits, plan); only this launch flag does.
        SkipPermissionsArgs = [AntigravityLaunch.SkipPermissions],
        SkipPermissionsFirstArg = "acp",
        // The quota is the account's, so any installed CLI can answer for every way Antigravity is used.
        UsagePrograms = ["agy", "antigravity"],
        UsageMissing = "No Antigravity program was found. Install agy from " + AntigravityLaunch.InstallUrl + " to see your usage.",
        // Without it the CLI starts a background update that replaces its own program (seen: 1.5.32 became 1.6.1), which would swap the
        // checked registry install behind ACP's back. Whether a chat's `antigravity acp` updates itself too was not checked.
        UsageVariables = new Dictionary<string, string> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" }
    };

    /// <summary>The profile while <c>agy</c> is installed: the pane shows a terminal session what it shows the agent's chat.</summary>
    public static AcpChildProfile With(AntigravityStatus? status, bool mcp) => status is not { Installed: true } ? Profile : Profile with
    {
        Terminal = new(AntigravityManifest.Id, status.Command) { Version = status.Version, TereditorSupport = mcp && status.Extras ? "both" : "none" }
    };
}