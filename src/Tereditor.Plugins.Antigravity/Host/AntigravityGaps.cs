using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// What Antigravity over ACP does not give that the Claude Code plugin does, or what is not confirmed, by pane tab. Read from antigravity-acp 1.5.2,
/// which was never run: a browser subagent's steps carry no parent id; the server starts telemetry at <c>initialize</c> and nothing in its archive
/// calls <c>settings.read_telemetry</c> (its Go harness was not read). A tool filter exists only on the wire (<c>_meta.antigravity.enabledTools</c>).
/// </summary>
internal static class AntigravityGaps
{
    /// <summary>The notes for one answer. The hook note shows only when a hook waits for the workspace's trust.</summary>
    public static IReadOnlyList<AcpChildNote> Notes(bool hooksNeedTrust)
    {
        var notes = new List<AcpChildNote>
        {
            new("context", "Antigravity reads these files, but ACP does not confirm it."),
            new("context", "Imported files are not listed."),
        };
        if (hooksNeedTrust) notes.Add(new("capabilities", "Trust this workspace to run hooks marked 'needs trust'."));
        notes.Add(new("settings", "Tereditor shows these settings and never changes them. Edit settings.json to change them."));
        notes.Add(new("settings", "Antigravity starts its telemetry when a chat starts. Its ACP server never calls its own reader of the telemetry settings, so they may not turn it off. Not confirmed."));
        return notes;
    }
}