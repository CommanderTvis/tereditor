using System.ComponentModel;
using System.Text.Json.Serialization;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Blueprint.Host;

internal sealed record BlueprintCheckParams
{
    [Description("Return the full Blueprint format reference instead of checking the file. Read it before writing BLUEPRINT.md.")]
    public bool Reference { get; init; }
}

internal static class BlueprintCheck
{
    public const string Description = "Check BLUEPRINT.md: read it the way the reader's panel shows it, list the live components with their current values, and name every problem with its line: invalid YAML, unknown components or properties, ids that are unknown, used twice or not used, values that do not fit, and descriptions that are out of date, with the right text. Call this after writing or rewriting BLUEPRINT.md. It reads the file and changes nothing. The format in brief: the file begins with one ```yaml block that holds an A2UI 1.0 tree (surfaceId, components, dataModel); the rest is Markdown, where a comment `<!-- A2UI object ref <id>`, an empty line, a generated description and `-->` stands where the component <id> shows. Pass reference=true for the full format reference with an example.";

    /// <summary>The most problems one answer names.</summary>
    private const int MaxNotes = 50;

    /// <summary>The longest answer, in characters.</summary>
    private const int MaxLength = 60_000;

    public static PluginToolResult Run(string path, bool reference = false)
    {
        if (reference) return new(BlueprintPrompts.FormatDocument);
        if (BlueprintSessions.ReadFile(path) is not { } file) return new($"There is no {BlueprintContract.File} at the root of this directory yet — write the file, then check it.") { IsError = true };
        var shown = file.Parts.Where(part => part.Node is not null).ToArray();
        var lines = new List<string> { $"{BlueprintContract.File} — {Count(shown.Length, "component")} in the text, {Count(file.Notes.Count, "problem")}." };
        if (file.Yaml is null)
            lines.AddRange(["", $"No A2UI tree was found. A complete {BlueprintContract.File}:", "", "````markdown", BlueprintPrompts.Example, "````", "", "Call blueprint_check with reference=true for the full format reference."]);
        else if (shown.Length > 0)
        {
            var inputs = file.Inputs().ToLookup(input => input.ReferenceId);
            lines.Add("");
            foreach (var part in shown)
            {
                var node = part.Node!;
                var own = A2uiDescription.IsInput(node.Type) ? ": " + Short(A2uiDescription.Value(file.Session!, node)) : "";
                lines.Add($"{part.ComponentId} ({node.Type}, line {part.Line}){own}");
                if (own.Length == 0) lines.AddRange(inputs[part.Id].Take(20).Select(input => $"  {input.Node.ComponentId}: {Short(A2uiDescription.Value(file.Session!, input.Node))}"));
            }
        }
        if (file.Notes.Count > 0)
        {
            lines.AddRange(["", "Problems:"]);
            var length = 0;
            var named = file.Notes.Take(MaxNotes).Select(note => $"- line {note.Line}: {note.Message}").TakeWhile(note => (length += note.Length) <= MaxLength).ToArray();
            lines.AddRange(named);
            if (named.Length < file.Notes.Count) lines.Add($"- and {file.Notes.Count - named.Length} more");
            lines.AddRange(["", $"Fix these in {BlueprintContract.File} and check again."]);
        }
        return new(string.Join('\n', lines));
    }

    private static string Short(string value) => value.ReplaceLineEndings(" ") is { Length: > 200 } line ? line[..200] + "…" : value.ReplaceLineEndings(" ");

    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}

[JsonSerializable(typeof(BlueprintCheckParams))]
[JsonSerializable(typeof(Dictionary<string, PersistedBlueprint>))]
internal sealed partial class BlueprintHostJson : JsonSerializerContext;