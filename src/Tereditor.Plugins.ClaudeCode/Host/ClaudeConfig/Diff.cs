using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.ClaudeCode.Host.ClaudeConfig;

/// <summary>
/// A line diff, so an edit can be read before it is written. The point is spotting what an edit removed: a generated
/// config change that quietly drops a key is exactly the failure the approval step exists to catch.
/// </summary>
internal static partial class LineDiff
{
    public static IReadOnlyList<ClaudeDiffLine> Lines(string before, string after) =>
        [.. AgentLineDiff.Lines(before, after).Select(line => new ClaudeDiffLine(line.Kind switch
        {
            AgentLineDiff.Added => ClaudeDiffKind.Add,
            AgentLineDiff.Removed => ClaudeDiffKind.Remove,
            AgentLineDiff.Gap => ClaudeDiffKind.Gap,
            _ => ClaudeDiffKind.Context
        }, line.Text))];

    [GeneratedRegex(@"\n([ \t]+)\S")]
    private static partial Regex Indent();

    /// <summary>Re-serializes JSON the way the file already writes it, so an edit shows as the lines it changed.</summary>
    public static string FormatJson(string existing, JsonNode value)
    {
        var indent = Indent().Match(existing) is { Success: true } match ? match.Groups[1].Value : "  ";
        var trailingNewline = existing.Length == 0 || existing.EndsWith('\n');
        return Json.Stringify(value, indent) + (trailingNewline ? "\n" : "");
    }
}