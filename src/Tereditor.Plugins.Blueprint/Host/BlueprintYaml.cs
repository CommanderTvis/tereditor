using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.A2ui;

using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Tereditor.Plugins.Blueprint.Host;

internal enum YamlKind { Scalar, Mapping, Sequence }

/// <summary>A YAML value with the characters it takes in the text, so a change can replace only those.</summary>
internal sealed class YamlValue(YamlKind kind, int start, int line)
{
    public YamlKind Kind { get; } = kind;
    public int Start { get; } = start;
    public int End { get; set; } = start;

    /// <summary>The one-based line in the YAML text.</summary>
    public int Line { get; } = line;

    /// <summary>Written with brackets or braces.</summary>
    public bool Flow { get; init; }
    public ScalarStyle Style { get; init; }
    public string Text { get; init; } = "";
    public List<(YamlValue Key, YamlValue Value)> Entries { get; } = [];
    public List<YamlValue> Items { get; } = [];

    public YamlValue? this[string key] => Entries.FirstOrDefault(entry => entry.Key.Text == key).Value;

    /// <summary>The JSON this value stands for: YAML's core types as JSON has them, everything else a string.</summary>
    public JsonNode? Json() => Kind switch
    {
        YamlKind.Mapping => new JsonObject(Entries.Select(entry => KeyValuePair.Create(entry.Key.Text, entry.Value.Json()))),
        YamlKind.Sequence => new JsonArray([.. Items.Select(item => item.Json())]),
        _ => Style == ScalarStyle.Plain ? BlueprintYaml.Plain(Text) : JsonValue.Create(Text)
    };
}

/// <summary>A place in the YAML text that cannot be read, with its one-based line.</summary>
internal sealed record YamlProblem(int Line, string Message);

/// <summary>
/// Reads the YAML of a blueprint. The text is untrusted: it is read as parser events, never as the library's object tree, tags, anchors
/// and aliases are refused, and depth and size are bounded, so no text can build a type, refer to itself (GHSA-r5w3-c3gf-w53h), loop or
/// exhaust the stack or the memory.
/// </summary>
internal static partial class BlueprintYaml
{
    /// <summary>The most values one block may hold, keys included.</summary>
    internal const int MaxValues = 50_000;

    // The surface travels inside an A2UI message, which adds a level of its own.
    internal const int MaxDepth = A2uiProtocol.MaxDepth - 2;

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?$")]
    private static partial Regex Number();

    internal static JsonNode? Plain(string text) => text switch
    {
        "" or "~" or "null" or "Null" or "NULL" => null,
        "true" or "True" or "TRUE" => JsonValue.Create(true),
        "false" or "False" or "FALSE" => JsonValue.Create(false),
        _ => text.Length <= 64 && Number().IsMatch(text) ? JsonNode.Parse(text) : JsonValue.Create(text)
    };

    public static (YamlValue? Root, YamlProblem? Problem) Read(string text)
    {
        var open = new Stack<(YamlValue Value, YamlValue? Key, HashSet<string> Keys)>();
        YamlValue? root = null;
        var count = 0;
        var documents = 0;
        try
        {
            var parser = new Parser(new StringReader(text));
            while (parser.MoveNext())
            {
                var current = parser.Current!;
                var line = (int)current.Start.Line;
                if (current is DocumentStart && ++documents > 1) return Failed(line, "the block holds more than one YAML document");
                if (current is MappingEnd or SequenceEnd)
                {
                    var (closed, _, _) = open.Pop();
                    closed.End = closed.Flow ? (int)current.End.Index + 1 : closed.Kind == YamlKind.Mapping
                        ? closed.Entries.Count > 0 ? closed.Entries[^1].Value.End : closed.Start
                        : closed.Items.Count > 0 ? closed.Items[^1].End : closed.Start;
                    continue;
                }
                if (current is AnchorAlias) return Failed(line, "aliases (*name) are not allowed; write the value out");
                if (current is not NodeEvent node) continue;
                if (!node.Anchor.IsEmpty) return Failed(line, "anchors (&name) are not allowed");
                if (!node.Tag.IsEmpty) return Failed(line, "tags (!name) are not allowed");
                if (++count > MaxValues) return Failed(line, $"the block holds more than {MaxValues} values");
                var value = current switch
                {
                    Scalar scalar => new YamlValue(YamlKind.Scalar, (int)scalar.Start.Index, line) { Text = scalar.Value, Style = scalar.Style, End = (int)scalar.End.Index },
                    MappingStart mapping => new YamlValue(YamlKind.Mapping, (int)mapping.Start.Index, line) { Flow = mapping.Style == MappingStyle.Flow },
                    SequenceStart sequence => new YamlValue(YamlKind.Sequence, (int)sequence.Start.Index, line) { Flow = sequence.Style == SequenceStyle.Flow },
                    _ => null
                };
                if (value is null) continue;
                if (open.TryPop(out var parent))
                {
                    if (parent.Value.Kind == YamlKind.Sequence) parent.Value.Items.Add(value);
                    else if (parent.Key is null)
                    {
                        if (value.Kind != YamlKind.Scalar) return Failed(line, "a key must be plain text");
                        if (!parent.Keys.Add(value.Text)) return Failed(line, $"the key \"{value.Text}\" stands twice in one mapping");
                        open.Push((parent.Value, value, parent.Keys));
                        continue;
                    }
                    else parent.Value.Entries.Add((parent.Key, value));
                    open.Push((parent.Value, null, parent.Keys));
                }
                else root ??= value;
                if (value.Kind == YamlKind.Scalar) continue;
                if (open.Count >= MaxDepth) return Failed(line, $"the values nest deeper than {MaxDepth} levels");
                open.Push((value, null, new HashSet<string>(StringComparer.Ordinal)));
            }
        }
        catch (Exception error) when (error is YamlException or ArgumentException or InvalidOperationException)
        {
            var line = error is YamlException { Start.Line: > 0 } at ? (int)at.Start.Line : 1;
            var source = text.Split('\n').ElementAtOrDefault(line - 1) ?? "";
            return Failed(line, "invalid YAML: " + error.Message.TrimEnd('.') + (UnquotedAt().IsMatch(source) ? ". Quote a key that starts with @: {\"@path\": /name}" : ""));
        }
        return root is null ? Failed(1, "the block is empty") : (root, null);

        static (YamlValue?, YamlProblem?) Failed(int line, string message) => (null, new YamlProblem(line, message));
    }

    [GeneratedRegex(@"(^|[\s{,])@")]
    private static partial Regex UnquotedAt();

    /// <summary>The value a path names, or the deepest one on the way there, with the line it starts on (its key's, when it has one).</summary>
    public static (YamlValue Value, int Line, bool Whole) Find(YamlValue root, IReadOnlyList<string> path)
    {
        var (value, line) = (root, root.Line);
        foreach (var token in path)
        {
            if (value.Kind == YamlKind.Mapping && value.Entries.FirstOrDefault(entry => entry.Key.Text == token) is { Value: { } next } found) (value, line) = (next, found.Key.Line);
            else if (value.Kind == YamlKind.Sequence && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.Items.Count) (value, line) = (value.Items[index], value.Items[index].Line);
            else return (value, line, false);
        }
        return (value, line, true);
    }
}