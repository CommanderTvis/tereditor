using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// What Antigravity over ACP does not give that the Claude Code plugin does, or what is not confirmed, by pane tab. The one list: the pane notes,
/// this plugin's SPEC and the job report all name these. Every fact was read from antigravity-acp 1.5.2; the agent was never run.
/// </summary>
internal static class AntigravityGaps
{
    public static readonly IReadOnlyList<AcpChildNote> All =
    [
        new("context", "Antigravity's guide says it reads these files. Its ACP server passes no rule paths, so this is not confirmed for ACP."),
        new("context", "Files a rule imports are not listed."),
        new("capabilities", "Hooks marked \u201cneeds trust\u201d are in this workspace. Antigravity runs them only after you trust the workspace."),
        new("capabilities", "Antigravity has no subagents and no tool filter. Tereditor cannot turn skills, hooks or servers on or off for it: edit the files."),
        new("capabilities", "Plugins are listed where Antigravity's guide puts them. Its ACP server is not confirmed to load them."),
        new("settings", "Tereditor shows these settings and never changes them. Edit settings.json to change them."),
        new("settings", "Antigravity starts its telemetry when a chat starts. Its ACP server never calls its own reader of the telemetry settings, so they may not turn it off. Not confirmed."),
        new("account", "Antigravity gives no quota numbers and no cost. Type /usage in a chat to see its quota as text."),
        new("account", "A login kept in the macOS keychain is not seen here."),
        new("capabilities", "MCP servers from Antigravity's IDE settings are not listed. Only its config/mcp_config.json is."),
    ];
}