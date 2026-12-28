using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// What Antigravity over ACP does not give that the Claude Code plugin does, or what is not confirmed, by pane tab. Read from antigravity-acp 1.5.2,
/// which was never run: a browser subagent's steps carry no parent id; the server starts telemetry at <c>initialize</c> and nothing in its archive
/// calls <c>settings.read_telemetry</c> (its Go harness was not read). A tool filter exists only on the wire (<c>_meta.antigravity.enabledTools</c>).
/// </summary>
internal static class AntigravityGaps
{
    public static readonly IReadOnlyList<AcpChildNote> All =
    [
        new("context", "Antigravity reads these files, but ACP does not confirm it."),
        new("context", "Imported files are not listed."),
        new("capabilities", "Hooks marked \u201cneeds trust\u201d are in this workspace. Antigravity runs them only after you trust the workspace."),
        new("capabilities", "Antigravity has no subagents and no tool filter. Tereditor cannot turn skills, hooks or servers on or off for it: edit the files."),
        new("capabilities", "Plugins are listed where Antigravity's guide puts them. Its ACP server is not confirmed to load them."),
        new("settings", "Tereditor shows these settings and never changes them. Edit settings.json to change them."),
        new("settings", "Antigravity starts its telemetry when a chat starts. Its ACP server never calls its own reader of the telemetry settings, so they may not turn it off. Not confirmed."),
        new("account", "Antigravity's ACP server gives no quota numbers and no cost. The usage above comes from the Antigravity program. In a chat, /usage shows the quota as text."),
        new("account", "A login kept in the macOS keychain is not seen here."),
        new("capabilities", "MCP servers from Antigravity's IDE settings are not listed. Only its config/mcp_config.json is."),
    ];
}