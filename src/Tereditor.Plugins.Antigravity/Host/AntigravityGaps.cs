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
    ];
}