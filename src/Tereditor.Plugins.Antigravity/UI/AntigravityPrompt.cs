using System.Text.RegularExpressions;

using Tereditor.Plugins.Agent.UI;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>
/// Reads Antigravity's prompt box on a screen: a <c>&gt;</c> between two horizontal rules (its docs' screenshots). Its menus and suggestion lists
/// also mark their row with <c>&gt;</c>, under the box or in place of it, so a <c>&gt;</c> without a rule above and below is never the prompt.
/// The layout is from the CLI's docs and program, not from a signed-in session.
/// </summary>
internal static class AntigravityPrompt
{
    private static readonly Regex Glyph = new(@"^\s*>(?:\s|$)", RegexOptions.CultureInvariant);

    // A row of a numbered choice, such as a permission question.
    private static readonly Regex PickerRow = new(@"^\s*>\s*\d+\.\s+", RegexOptions.CultureInvariant);

    private static bool IsRule(string line) => line.Count(character => character == '─') >= 4;

    /// <summary>What the prompt shows on these screen rows. Text tereditor does not know as a placeholder counts as a draft, which is never sent.</summary>
    public static PromptState Read(IReadOnlyList<string> lines)
    {
        var last = -1;
        for (var index = 0; index < lines.Count; index++) if (Glyph.IsMatch(lines[index])) last = index;
        return last < 1 || !IsRule(lines[last - 1]) || !lines.Skip(last + 1).Any(IsRule) ? PromptState.NotAtPrompt
            : PromptGuard.Classify(lines, ">", PickerRow, _ => false);
    }

    /// <summary>What the last report says about the prompt.</summary>
    public static AgentInputStatus Status(AntigravityActivity? activity) => activity switch
    {
        AntigravityActivity.Idle or AntigravityActivity.Done => AgentInputStatus.Idle,
        AntigravityActivity.Running => AgentInputStatus.Busy,
        AntigravityActivity.Blocked => AgentInputStatus.Dialog,
        _ => AgentInputStatus.Unknown
    };
}