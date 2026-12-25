using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using YamlDotNet.Core;

namespace Tereditor.Plugins.Blueprint.Host;

/// <summary>
/// Changes one value in YAML text and leaves every other character as it is: key order, comments, quoting and layout. Each result is
/// read back; a change that would not read as exactly the wanted value is written over the next larger value instead.
/// </summary>
internal static partial class BlueprintYamlEdit
{
    private readonly record struct Cut(int Start, int End, string With);

    /// <summary>The text with the value at <paramref name="path"/> set. Missing keys on the way are added.</summary>
    /// <param name="keeps">Whether a result still stands in its file (a value could close the code fence around it).</param>
    public static string Set(string text, IReadOnlyList<string> path, JsonNode value, Func<string, bool>? keeps = null)
    {
        var (root, problem) = BlueprintYaml.Read(text);
        if (root is null) throw new InvalidOperationException($"The YAML cannot be read, line {problem!.Line}: {problem.Message}.");
        var wanted = root.Json();
        Put(ref wanted, path, value);
        for (var depth = path.Count; depth >= 1; depth--)
        {
            var target = path.Take(depth).ToArray();
            if (Get(wanted, target) is not { } whole) continue;
            foreach (var quoted in new[] { false, true })
                if (Change(text, root, target, whole, quoted) is { } changed && BlueprintYaml.Read(changed).Root is { } read && JsonNode.DeepEquals(read.Json(), wanted) && keeps?.Invoke(changed) != false)
                    return changed;
        }
        throw new InvalidOperationException("The value could not be written into the YAML block.");
    }

    private static JsonNode? Get(JsonNode? node, IEnumerable<string> path)
    {
        foreach (var token in path)
            node = node switch { JsonObject map => map[token], JsonArray list => Index(token) is { } index && index < list.Count ? list[index] : null, _ => null };
        return node;
    }

    private static int? Index(string token) => int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;

    private static void Put(ref JsonNode? root, IReadOnlyList<string> path, JsonNode value)
    {
        var node = root ??= new JsonObject();
        for (var at = 0; at < path.Count; at++)
        {
            var last = at == path.Count - 1;
            if (node is JsonObject map)
            {
                if (last) map[path[at]] = value.DeepClone();
                else node = map[path[at]] ??= new JsonObject();
            }
            else if (node is JsonArray list && Index(path[at]) is { } index && index <= list.Count)
            {
                if (index == list.Count) list.Add((JsonNode?)null);
                if (last) list[index] = value.DeepClone();
                else node = list[index] ??= new JsonObject();
            }
            else throw new InvalidOperationException($"\"{path[at]}\" has no place in the YAML block.");
        }
    }

    /// <param name="quoted">Write new text in double quotes on one line instead of as a block or plain.</param>
    private static string? Change(string text, YamlValue root, string[] path, JsonNode value, bool quoted)
    {
        var node = root;
        YamlValue? key = null;
        var inFlow = root.Flow;
        for (var at = 0; at < path.Length; at++)
        {
            var next = node.Kind == YamlKind.Mapping ? node.Entries.FirstOrDefault(entry => entry.Key.Text == path[at])
                : node.Kind == YamlKind.Sequence && Index(path[at]) is { } index && index < node.Items.Count ? (null!, node.Items[index]) : default;
            if (next.Value is null)
            {
                // The rest of the path is new: it goes in as one entry here.
                for (var rest = path.Length - 1; rest > at; rest--) value = new JsonObject { [path[rest]] = value.DeepClone() };
                return Insert(text, node, key, path[at], value, inFlow, quoted);
            }
            (key, node) = (next.Key, next.Value);
            inFlow |= node.Flow;
        }
        return Apply(text, Replace(text, node, key, value, inFlow, quoted));
    }

    private static string? Apply(string text, IReadOnlyList<Cut>? cuts)
    {
        if (cuts is null) return null;
        var result = new StringBuilder(text);
        var windows = text.Contains("\r\n", StringComparison.Ordinal);
        foreach (var cut in cuts.Reverse()) result.Remove(cut.Start, cut.End - cut.Start).Insert(cut.Start, windows ? cut.With.Replace("\n", "\r\n", StringComparison.Ordinal) : cut.With);
        return result.ToString();
    }

    private static string? Insert(string text, YamlValue node, YamlValue? key, string name, JsonNode value, bool inFlow, bool quoted)
    {
        // "key:" with nothing after it holds null; the new entry makes it a mapping.
        if (node.Kind == YamlKind.Scalar)
            return BlueprintYaml.Plain(node.Text) is null && node.Style == ScalarStyle.Plain ? Apply(text, Replace(text, node, key, new JsonObject { [name] = value.DeepClone() }, inFlow, quoted)) : null;
        if (node.Kind == YamlKind.Sequence) return null;
        var entry = Name(name) + ": " + Flow(value);
        if (node.Flow) return Apply(text, [node.Entries.Count == 0 ? new(node.Start, node.End, "{" + entry + "}") : new(node.Entries[^1].Value.End, node.Entries[^1].Value.End, ", " + entry)]);
        if (node.Entries.Count == 0) return null;
        var indent = Column(text, node.Entries[0].Key.Start);
        var at = LineEnd(text, node.End);
        var line = new string(' ', indent) + Name(name) + ":" + Nested(value, indent, quoted) + "\n";
        return Apply(text, [new(at, at, at > 0 && text[at - 1] != '\n' ? "\n" + line : line)]);
    }

    private static IReadOnlyList<Cut>? Replace(string text, YamlValue node, YamlValue? key, JsonNode value, bool inFlow, bool quoted)
    {
        if (!quoted && node.Kind == YamlKind.Sequence && value is JsonArray list && list.All(item => item is JsonValue) && node.Items.All(item => item.Kind == YamlKind.Scalar))
            return node.Flow ? [new(node.Start, node.End, Row(text, node, list))] : Lines(text, node, key, list);
        if (node.Kind != YamlKind.Scalar) return [new(node.Start, node.End, Flow(value))];
        // An empty value has no characters of its own; it goes right after the key's colon.
        if (node.Start == node.End)
        {
            if (key is null) return null;
            var colon = Colon(text, key);
            return [new(colon, colon, inFlow ? " " + Flow(value) : Nested(value, Column(text, key.Start), quoted))];
        }
        if (value is not JsonValue) return [new(node.Start, node.End, Flow(value))];
        var block = node.Style is ScalarStyle.Literal or ScalarStyle.Folded;
        // A block's characters include the empty lines after it; those stay.
        var end = block ? node.Start + text[node.Start..node.End].TrimEnd().Length : node.End;
        return [new(node.Start, end, !quoted && !inFlow && key is not null && Block(value, Column(text, key.Start)) is { } lines ? lines : Scalar(value, block ? ScalarStyle.Plain : node.Style))];
    }

    /// <summary>A list in brackets: an item that stays keeps its own writing.</summary>
    private static string Row(string text, YamlValue node, JsonArray list)
    {
        var style = node.Items.Count > 0 ? node.Items[0].Style : ScalarStyle.Plain;
        return "[" + string.Join(", ", list.Select(item => node.Items.FirstOrDefault(old => JsonNode.DeepEquals(old.Json(), item)) is { } same ? text[same.Start..same.End] : Scalar(item, style))) + "]";
    }

    /// <summary>A list with one item per line: lines of items that stay are not touched, comments included.</summary>
    private static List<Cut>? Lines(string text, YamlValue node, YamlValue? key, JsonArray list)
    {
        var old = node.Items;
        if ((long)old.Count * list.Count > 1_000_000 || old.Any(item => item.Style is ScalarStyle.Literal or ScalarStyle.Folded || !Dash().IsMatch(text[LineStart(text, item.Start)..item.Start]))) return null;
        var cuts = new List<Cut>();
        if (list.Count == 0)
        {
            if (key is null || old.Count == 0) return null;
            var colon = Colon(text, key);
            cuts.Add(new(colon, colon, " []"));
            cuts.AddRange(old.Select(Line));
            return cuts;
        }
        var common = new int[old.Count + 1, list.Count + 1];
        for (var a = old.Count - 1; a >= 0; a--)
            for (var b = list.Count - 1; b >= 0; b--)
                common[a, b] = JsonNode.DeepEquals(old[a].Json(), list[b]) ? common[a + 1, b + 1] + 1 : Math.Max(common[a + 1, b], common[a, b + 1]);
        int i = 0, j = 0;
        while (i < old.Count || j < list.Count)
        {
            var (fromOld, fromNew) = (i, j);
            while (i < old.Count || j < list.Count)
            {
                if (i < old.Count && j < list.Count && common[i, j] == common[i + 1, j + 1] + 1 && JsonNode.DeepEquals(old[i].Json(), list[j])) break;
                if (j >= list.Count || (i < old.Count && common[i + 1, j] >= common[i, j + 1])) i++;
                else j++;
            }
            // Between two lines that stay: the first ones change in place, the rest go or come.
            var changed = Math.Min(i - fromOld, j - fromNew);
            for (var at = 0; at < changed; at++) cuts.Add(new(old[fromOld + at].Start, old[fromOld + at].End, Scalar(list[fromNew + at], old[fromOld + at].Style)));
            for (var at = fromOld + changed; at < i; at++) cuts.Add(Line(old[at]));
            if (fromNew + changed < j)
            {
                var near = old[Math.Max(0, fromOld + changed - 1)];
                var before = text[LineStart(text, near.Start)..near.Start];
                var where = fromOld + changed > 0 ? LineEnd(text, near.End) : LineStart(text, near.Start);
                var added = string.Concat(Enumerable.Range(fromNew + changed, j - fromNew - changed).Select(at => before + Scalar(list[at], near.Style) + "\n"));
                cuts.Add(new(where, where, where > 0 && text[where - 1] != '\n' ? "\n" + added : added));
            }
            if (i < old.Count && j < list.Count) { i++; j++; }
        }
        return cuts;

        Cut Line(YamlValue item) => new(LineStart(text, item.Start), LineEnd(text, item.End), "");
    }

    /// <summary>What follows "key:" for a value on a new line: a mapping goes one entry per line, everything else stays on the key's line.</summary>
    private static string Nested(JsonNode? value, int indent, bool quoted)
    {
        if (value is JsonObject { Count: > 0 } map)
            return string.Concat(map.Select(entry => "\n" + new string(' ', indent + 2) + Name(entry.Key) + ":" + Nested(entry.Value, indent + 2, quoted)));
        return " " + (!quoted && value is JsonValue scalar && Block(scalar, indent) is { } block ? block : Flow(value));
    }

    /// <summary>Text of several lines as a literal block under its key, or null when it is one line or a block cannot hold it exactly.</summary>
    private static string? Block(JsonNode value, int indent)
    {
        if (value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { } content || !content.Contains('\n')) return null;
        if (content[0] is ' ' or '\n' || content.EndsWith('\n') || content.Any(c => c != '\n' && Special(c))) return null;
        return "|-" + string.Concat(content.Split('\n').Select(line => "\n" + (line.Length == 0 ? "" : new string(' ', indent + 2) + line)));
    }

    private static string Flow(JsonNode? value) => value switch
    {
        JsonObject map => "{" + string.Join(", ", map.Select(entry => Name(entry.Key) + ": " + Flow(entry.Value))) + "}",
        JsonArray list => "[" + string.Join(", ", list.Select(Flow)) + "]",
        _ => Scalar(value, ScalarStyle.Plain)
    };

    private static string Name(string key) => Scalar(JsonValue.Create(key), ScalarStyle.Plain);

    private static string Scalar(JsonNode? value, ScalarStyle style)
    {
        if (value is null) return "null";
        if (value.GetValueKind() != JsonValueKind.String) return value.ToJsonString();
        var text = value.GetValue<string>();
        if (style == ScalarStyle.SingleQuoted && !text.Any(Special)) return "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
        if (style == ScalarStyle.Plain && text.Length <= 200 && (Word().IsMatch(text) && !Reserved().IsMatch(text) || Date().IsMatch(text))) return text;
        var result = new StringBuilder("\"");
        foreach (var c in text)
            result.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\t' => "\\t",
                '\r' => "\\r",
                _ when Special(c) => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString()
            });
        return result.Append('"').ToString();
    }

    // Characters YAML reads as a line break, drops or refuses when they stand as they are.
    private static bool Special(char c) => char.IsControl(c) || c is '\u2028' or '\u2029' or '\uFEFF' or '\uFFFE' or '\uFFFF';

    // Text that reads as the same text in every YAML version, in brackets too.
    [GeneratedRegex(@"^[\p{L}_][\p{L}\p{Nd}_./()+-]*(?:[ ][\p{L}\p{Nd}_./()+-]+)*$")]
    private static partial Regex Word();

    [GeneratedRegex("^(null|true|false|yes|no|on|off|y|n)$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex Date();

    [GeneratedRegex(@"^[ ]*-[ ]+$")]
    private static partial Regex Dash();

    private static int Colon(string text, YamlValue key) => text.IndexOf(':', key.End) + 1;

    private static int LineStart(string text, int at) => at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1;

    /// <summary>The start of the line after a value that ends at <paramref name="end"/>.</summary>
    private static int LineEnd(string text, int end)
    {
        if (end > 0 && text[end - 1] == '\n') return end;
        var next = text.IndexOf('\n', end);
        return next < 0 ? text.Length : next + 1;
    }

    private static int Column(string text, int at) => at - LineStart(text, at);
}