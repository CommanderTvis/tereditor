using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.A2ui;

namespace Tereditor.Plugins.Blueprint.Host;

/// <summary>Something in the file the pane cannot show as written, or that is out of date, with its one-based line.</summary>
internal sealed record BlueprintNote(int Line, string Message);

/// <summary>A piece of the text after the tree: a passage, or the comment that stands for a component.</summary>
internal sealed class BlueprintPart
{
    public required string Id { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required int Line { get; init; }
    public required int EndLine { get; init; }

    /// <summary>The component a comment refers to; null for a passage.</summary>
    public string? ComponentId { get; init; }

    /// <summary>Why the component does not show.</summary>
    public string? Problem { get; set; }

    /// <summary>The component and its children, when it shows.</summary>
    public A2uiNode? Node { get; set; }
}

/// <summary>An input of the tree the text shows: a component whose value the user can change.</summary>
/// <param name="Path">Where its value stands in the data model; null when it is not bound.</param>
internal sealed record BlueprintInput(string ReferenceId, A2uiNode Node, string? Path);

/// <summary>A BLUEPRINT.md as it was read: its characters, its A2UI tree and the pieces of its text.</summary>
internal sealed class BlueprintFile
{
    public required string Text { get; init; }

    /// <summary>Where the YAML between the fences stands, and its first line; null without a tree.</summary>
    public (int Start, int End, int Line)? Yaml { get; init; }
    public YamlValue? Root { get; init; }
    public A2uiSession? Session { get; init; }
    public A2uiSurface? Surface => Session?.Surfaces.FirstOrDefault();
    public IReadOnlyList<BlueprintPart> Parts { get; init; } = [];
    public IReadOnlyList<BlueprintNote> Notes { get; init; } = [];

    /// <summary>Why no component shows: the first problem of a tree that cannot be read.</summary>
    public string? Problem { get; init; }

    /// <summary>False when writing the text back would lose something (it was not UTF-8, or not read to its end).</summary>
    public bool Writable { get; init; } = true;

    public string NewLine => Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>A passage as the pane shows and edits it: its characters with "\n" line breaks.</summary>
    public string Passage(BlueprintPart part) => Text[part.Start..part.End].ReplaceLineEndings("\n");

    public IEnumerable<BlueprintInput> Inputs() => Parts.Where(part => part.Node is not null).SelectMany(part => BlueprintFormat.Nodes(part.Node!).Where(node => A2uiDescription.IsInput(node.Type))
        .Select(node => new BlueprintInput(part.Id, node, BlueprintFormat.Bound(node))));

    /// <summary>The first top heading of the text, or null.</summary>
    public string? Title()
    {
        foreach (var part in Parts.Where(part => part.ComponentId is null))
            if (BlueprintFormat.Heading().Match(Passage(part)) is { Success: true } heading) return heading.Groups[1].Value.Trim();
        return null;
    }
}

/// <summary>
/// The format of BLUEPRINT.md: one YAML block at the top with the whole A2UI tree and its data, then Markdown, where a comment names the
/// component that shows in its place and says in plain words what it is. The tree is the truth; the words are written from it.
/// </summary>
internal static partial class BlueprintFormat
{
    /// <summary>The longest file the plugin reads, in bytes.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The most comments of one file that show their component.</summary>
    public const int MaxReferences = 200;

    private const string Marker = "A2UI object ref";

    private static readonly string[] TopKeys = ["surfaceId", "catalogId", "components", "dataModel"];

    /// <summary>The file for bytes from disk; text that is not UTF-8 is shown but never written back.</summary>
    public static BlueprintFile Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes)
            return new() { Text = "", Problem = $"{BlueprintContract.File} is larger than {MaxBytes / 1024 / 1024} MB.", Notes = [new(1, $"the file is larger than {MaxBytes / 1024 / 1024} MB")], Writable = false };
        try { return Read(new UTF8Encoding(false, true).GetString(bytes)); }
        catch (DecoderFallbackException) { return Read(Encoding.UTF8.GetString(bytes), utf8: false); }
    }

    public static BlueprintFile Read(string text, bool utf8 = true)
    {
        var notes = new List<BlueprintNote>();
        if (!utf8) notes.Add(new(1, "the file is not valid UTF-8, so the pane cannot change it"));
        var lines = Lines(text);
        var (yaml, next) = Fence(text, lines, notes);
        YamlValue? root = null;
        A2uiSession? session = null;
        string? problem = null;
        if (yaml is { } at)
        {
            (root, var broken) = BlueprintYaml.Read(text[at.Start..at.End]);
            if (broken is not null)
            {
                notes.Add(new(at.Line + broken.Line - 1, broken.Message));
                problem = $"The YAML block cannot be read, line {at.Line + broken.Line - 1}: {broken.Message}.";
            }
            else if (root!.Kind != YamlKind.Mapping) notes.Add(new(at.Line, problem = "the YAML block must be a mapping with surfaceId, components and dataModel"));
            else session = Surface(root, at.Line, notes);
        }
        if (yaml is null || session?.Surfaces.Count == 0) problem ??= notes.Count > 0 ? Sentence(notes[^1]) : null;
        var parts = Parts(text, lines, next, notes);
        var file = new BlueprintFile { Text = text, Yaml = yaml, Root = root, Session = session, Parts = parts, Notes = notes, Problem = problem, Writable = utf8 };
        if (file.Surface is not null) Connect(file, notes);
        else foreach (var part in parts.Where(part => part.ComponentId is not null)) part.Problem ??= problem ?? "The file has no A2UI tree.";
        notes.Sort((a, b) => a.Line.CompareTo(b.Line));
        return file;
    }

    private static string Sentence(BlueprintNote note) => $"Line {note.Line}: {note.Message}.";

    // --- The text -------------------------------------------------------------------------------------------------------------------

    /// <summary>Each line's start and its end without the line break.</summary>
    private static List<(int Start, int End)> Lines(string text)
    {
        var lines = new List<(int, int)>();
        for (var start = 0; ;)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) { lines.Add((start, text.Length)); return lines; }
            lines.Add((start, end > start && text[end - 1] == '\r' ? end - 1 : end));
            start = end + 1;
        }
    }

    private static string At(string text, (int Start, int End) line) => text[line.Start..line.End];

    /// <summary>The YAML block that opens the file, and the index of the line after it.</summary>
    private static ((int Start, int End, int Line)? Yaml, int Next) Fence(string text, List<(int Start, int End)> lines, List<BlueprintNote> notes)
    {
        var first = lines.FindIndex(line => At(text, line).Trim(' ', '\t', '\uFEFF').Length > 0);
        if (first < 0) { notes.Add(new(1, "the file is empty")); return (null, lines.Count); }
        var open = YamlFence().Match(At(text, lines[first]).TrimStart('\uFEFF'));
        if (!open.Success)
        {
            var later = lines.FindIndex(first, line => YamlFence().IsMatch(At(text, line)));
            notes.Add(new(first + 1, "the file must begin with a ```yaml block that holds the A2UI tree"
                + (At(text, lines[first]).TrimStart('\uFEFF') == "---" ? "; it takes no frontmatter" : later > 0 ? $" (one stands on line {later + 1}: move it to the top)" : "")));
            return (null, first);
        }
        var fence = open.Groups[1].Value;
        for (var index = first + 1; index < lines.Count; index++)
            if (Closes(At(text, lines[index]), fence[0], fence.Length)) return ((lines[first + 1].Start, lines[index].Start, first + 2), index + 1);
        notes.Add(new(first + 1, $"the YAML block is not closed: end it with a line {fence}"));
        return (null, lines.Count);
    }

    private static bool Closes(string line, char mark, int length)
    {
        var body = line.TrimEnd(' ', '\t');
        var indent = body.Length - body.TrimStart(' ').Length;
        return indent <= 3 && body.Length - indent >= length && body.AsSpan(indent).IndexOfAnyExcept(mark) < 0;
    }

    private static List<BlueprintPart> Parts(string text, List<(int Start, int End)> lines, int next, List<BlueprintNote> notes)
    {
        var parts = new List<BlueprintPart>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var from = next < lines.Count ? lines[next].Start : text.Length;
        var fromLine = next;
        (char Mark, int Length)? code = null;
        void Passage(int end, int endLine)
        {
            var (start, line) = (from, fromLine);
            // Blank lines around a passage belong to no part.
            while (line < endLine && string.IsNullOrWhiteSpace(text[start..lines[line].End])) start = ++line < lines.Count ? lines[line].Start : text.Length;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (end <= start) return;
            var last = line;
            while (last + 1 < lines.Count && lines[last + 1].Start < end) last++;
            parts.Add(new() { Id = "prose-" + parts.Count, Start = start, End = end, Line = line + 1, EndLine = last + 1 });
        }
        for (var index = next; index < lines.Count; index++)
        {
            var line = At(text, lines[index]);
            if (code is { } inside) { if (Closes(line, inside.Mark, inside.Length)) code = null; continue; }
            if (CodeFence().Match(line) is { Success: true } fence) { code = (fence.Groups[1].Value[0], fence.Groups[1].Length); continue; }
            if (Reference().Match(line) is not { Success: true } reference)
            {
                var misplaced = line.IndexOf("<!-- " + Marker, StringComparison.Ordinal);
                if (misplaced >= 0 && !line[..misplaced].Contains('`')) notes.Add(new(index + 1, "a reference must stand on its own lines, at the left edge, outside lists and quotes"));
                else if (Comment().IsMatch(line) && !line.Contains("-->", StringComparison.Ordinal))
                    while (index + 1 < lines.Count && !At(text, lines[++index]).Contains("-->", StringComparison.Ordinal)) { }
                continue;
            }
            var id = reference.Groups[1].Value;
            int last = index, close;
            string? broken = null;
            while ((close = text.IndexOf("-->", lines[last].Start, lines[last].End - lines[last].Start, StringComparison.Ordinal)) < 0)
            {
                if (last + 1 >= lines.Count) { broken = "the comment is not closed: end it with a line -->"; break; }
                if (Comment().IsMatch(At(text, lines[last + 1]))) { broken = $"the comment is not closed before the next one on line {last + 2}: end it with a line -->"; break; }
                last++;
            }
            Passage(lines[index].Start, index);
            var count = seen[id] = seen.GetValueOrDefault(id) + 1;
            var end = broken is null ? close + 3 : lines[last].End;
            var part = new BlueprintPart { Id = "ref-" + id + (count > 1 ? "-" + count : ""), Start = lines[index].Start, End = end, Line = index + 1, EndLine = last + 1, ComponentId = id, Problem = broken };
            parts.Add(part);
            if (broken is not null) notes.Add(new(index + 1, broken));
            else if (id.Length == 0) notes.Add(new(index + 1, part.Problem = $"the reference names no component: write <!-- {Marker} database"));
            else if (count > 1) notes.Add(new(index + 1, part.Problem = $"\"{id}\" already shows above, on line {parts.First(other => other.ComponentId == id).Line}; refer to each component once"));
            else if (parts.Count(other => other.ComponentId is not null) > MaxReferences) notes.Add(new(index + 1, part.Problem = $"a file shows at most {MaxReferences} references"));
            (from, fromLine, index) = (end, last, last);
        }
        Passage(text.Length, lines.Count);
        return parts;
    }

    // --- The tree -------------------------------------------------------------------------------------------------------------------

    private static A2uiSession Surface(YamlValue root, int firstLine, List<BlueprintNote> notes)
    {
        var body = (JsonObject)root.Json()!;
        foreach (var (key, _) in root.Entries.Where(entry => !TopKeys.Contains(entry.Key.Text)))
        {
            notes.Add(new(firstLine + key.Line - 1, $"\"{key.Text}\" is not a key of the tree; it takes {string.Join(", ", TopKeys)}"));
            body.Remove(key.Text);
        }
        if (body["catalogId"] is null) body["catalogId"] = A2uiProtocol.BasicCatalogId;
        if (body["dataModel"] is null) body.Remove("dataModel");
        if (body["components"] is not JsonArray { Count: > 0 })
        {
            notes.Add(new(Line([]), "the tree needs components: a list with an id and a component name each"));
            body.Remove("components");
        }
        var session = new A2uiSession();
        foreach (var error in session.Process([new JsonObject { ["version"] = A2uiProtocol.Version, ["createSurface"] = body }]).Select(message => message["error"]).OfType<JsonObject>())
        {
            var message = error["message"]!.GetValue<string>().TrimEnd('.');
            var path = error["path"]?.GetValue<string>() is { } pointer ? JsonPointer.Parse(pointer) : [];
            if (path is ["components", var index, ..] && int.TryParse(index, out var at) && root["components"]!.Items.ElementAtOrDefault(at) is { } item)
            {
                var name = item["id"]?.Text;
                if (path is [_, _, "id"] && message.StartsWith("Duplicate", StringComparison.Ordinal))
                {
                    var first = root["components"]!.Items.First(other => other["id"]?.Text == name);
                    notes.Add(new(Line(path), $"the id \"{name}\" is already used on line {firstLine + first["id"]!.Line - 1}"));
                    continue;
                }
                notes.Add(new(Line(path), name is null ? message : $"{name}: {message}"));
                // The engine stops at a component's first problem; the others show without it.
                if (path is [_, _, "id" or "component", ..] or [_, _] || session.Surfaces.FirstOrDefault() is not { } surface || body["components"]![at]!.DeepClone() is not JsonObject rest) continue;
                while (path.Count > 2 && rest.Remove(path[2]) && A2uiValidation.Component(session, surface, rest, $"/components/{index}") is { } more && !more.Message.Contains($"needs '{path[2]}'", StringComparison.Ordinal))
                {
                    path = JsonPointer.Parse(more.Path);
                    notes.Add(new(Line(path), $"{name}: {more.Message.TrimEnd('.')}"));
                }
            }
            else notes.Add(new(Line(path), message));
        }
        return session;

        int Line(IReadOnlyList<string> path) => firstLine + BlueprintYaml.Find(root, path).Line - 1;
    }

    /// <summary>Puts the components in their places in the text and names what does not fit together.</summary>
    private static void Connect(BlueprintFile file, List<BlueprintNote> notes)
    {
        var (session, surface, firstLine) = (file.Session!, file.Surface!, file.Yaml!.Value.Line);
        var items = file.Root!["components"]?.Items ?? [];
        var written = new Dictionary<string, YamlValue>(StringComparer.Ordinal);
        foreach (var item in items) if (item["id"]?.Text is { } id) written.TryAdd(id, item);
        int LineOf(string id, string? property = null) => firstLine + (written.GetValueOrDefault(id) is { } item
            ? property is null ? item.Line : BlueprintYaml.Find(item, property.Split('.', '[')[..1]).Line : 1) - 1;

        var used = new HashSet<string>(StringComparer.Ordinal);
        var budget = A2uiProtocol.MaxRenderedNodes;
        foreach (var part in file.Parts.Where(part => part.ComponentId is not null))
        {
            var id = part.ComponentId!;
            if (written.ContainsKey(id)) Reach(id);
            if (part.Problem is not null) continue;
            if (!surface.Components.ContainsKey(id))
            {
                part.Problem = written.ContainsKey(id)
                    ? notes.Find(note => note.Message.StartsWith(id + ": ", StringComparison.Ordinal)) is { } why ? Sentence(why) : $"\"{id}\" has an error in the YAML block."
                    : $"The YAML block has no component \"{id}\".";
                if (!written.ContainsKey(id)) notes.Add(new(part.Line, $"the YAML block has no component with the id \"{id}\"" + (id.Length > 0 && !A2uiProtocol.IsIdentifier(id) ? "; an id starts with a letter or _ and holds letters, digits and _" : "")));
                continue;
            }
            var node = A2uiTree.Build(session, surface, id)!;
            budget -= Nodes(node).Count();
            if (budget < 0)
            {
                notes.Add(new(part.Line, $"the text shows more than {A2uiProtocol.MaxRenderedNodes} components"));
                part.Problem = "Too many components to show.";
                continue;
            }
            part.Node = node;
            var actual = file.Text[part.Start..part.End].ReplaceLineEndings("\n");
            var right = Comment(session, node);
            if (actual != right) notes.Add(new(part.Line, $"the description of \"{id}\" is {(actual.Contains('\n') ? "out of date" : "missing")}. The comment must read:\n{right}"));
        }
        foreach (var (id, definition) in surface.Components)
            foreach (var (field, child) in A2uiTree.Fields(session, surface, definition))
                if (!written.ContainsKey(child)) notes.Add(new(LineOf(id, field), $"{id}: {field} names \"{child}\", which does not exist"));
        foreach (var id in written.Keys)
            if (!used.Contains(id)) notes.Add(new(LineOf(id), $"nothing uses \"{id}\": refer to it in the text (<!-- {Marker} {id} -->), make it a child of another component, or remove it"));
        foreach (var cycle in file.Parts.Where(part => part.Node is not null).Select(part => A2uiTree.FindCycle(session, surface, part.ComponentId!)).OfType<string>().Distinct())
            notes.Add(new(LineOf(cycle), $"{cycle}: it contains itself"));
        foreach (var group in file.Inputs().GroupBy(input => input.Node.ComponentId))
            foreach (var message in group.Select(input => Value(session, surface, input)).OfType<string>().Distinct().Take(3))
                notes.Add(new(LineOf(group.Key, "value"), $"{group.Key}: {message}"));

        void Reach(string start)
        {
            var queue = new Queue<string>([start]);
            while (queue.TryDequeue(out var id))
                if (used.Add(id) && surface.Components.TryGetValue(id, out var definition))
                    foreach (var child in A2uiTree.References(session, surface, definition)) queue.Enqueue(child);
                // The children of a component with an error are not known to be unused.
                else if (written.TryGetValue(id, out var item) && !surface.Components.ContainsKey(id) && item.Json() is JsonObject raw)
                    foreach (var child in A2uiTree.References(session, surface, raw).Where(child => !used.Contains(child))) queue.Enqueue(child);
        }
    }

    private static string? Value(A2uiSession session, A2uiSurface surface, BlueprintInput input)
    {
        if (input.Path is null) return "its value is not bound to the data model, so the pane cannot change it; write value: {\"@path\": /" + input.Node.ComponentId + "} and put the value in dataModel";
        if (!JsonPointer.Exists(surface.Data, input.Path)) return $"the data model has no value at {input.Path}";
        if (input.Node.Type != "ChoicePicker") return Fits(input.Node.Type, JsonPointer.Get(surface.Data, input.Path)) ? null : $"the value at {input.Path} must be {Wanted(input.Node.Type)}";
        if (JsonPointer.Get(surface.Data, input.Path) is not JsonArray chosen || !Fits("ChoicePicker", chosen)) return $"the value at {input.Path} must be {Wanted("ChoicePicker")}";
        var options = (input.Node["options"] as JsonArray ?? []).Select(option => A2uiFormat.Stringify(option?["value"])).ToHashSet(StringComparer.Ordinal);
        if (chosen.Select(A2uiFormat.Stringify).FirstOrDefault(value => !options.Contains(value)) is { } unknown) return $"the value \"{unknown}\" at {input.Path} is not one of its options";
        return chosen.Count > 1 && input.Node["variant"]?.GetValue<string>() != "multipleSelection" ? $"{chosen.Count} values are chosen at {input.Path}, and it takes one; set variant: multipleSelection to take more" : null;
    }

    /// <summary>Whether a value is of the type an input of this kind holds.</summary>
    public static bool Fits(string type, JsonNode? value) => (type, value?.GetValueKind()) switch
    {
        ("CheckBox", System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) => true,
        ("Slider", System.Text.Json.JsonValueKind.Number) => true,
        ("ChoicePicker", System.Text.Json.JsonValueKind.Array) => ((JsonArray)value!).All(item => item?.GetValueKind() == System.Text.Json.JsonValueKind.String),
        ("TextField", System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number) => true,
        ("DateTimeInput", System.Text.Json.JsonValueKind.String) => true,
        _ => false
    };

    private static string Wanted(string type) => type switch
    {
        "CheckBox" => "true or false",
        "Slider" => "a number",
        "ChoicePicker" => "a list of option values, such as [postgres]",
        _ => "text"
    };

    /// <summary>A node and everything under it.</summary>
    public static IEnumerable<A2uiNode> Nodes(A2uiNode node)
    {
        var open = new Stack<A2uiNode>([node]);
        while (open.TryPop(out var next))
        {
            yield return next;
            foreach (var child in next.Children.Concat(next.Slots.Values).Reverse()) open.Push(child);
        }
    }

    /// <summary>The path in the data model that holds an input's value, or null when the value is not a plain binding.</summary>
    public static string? Bound(A2uiNode node)
    {
        if (node["value"] is not JsonObject { Count: 1 } binding || binding["@path"] is not JsonValue path || path.GetValueKind() != System.Text.Json.JsonValueKind.String) return null;
        try { return JsonPointer.Resolve(path.GetValue<string>(), node.Context.Scope); }
        catch (A2uiException) { return null; }
    }

    // --- Writing --------------------------------------------------------------------------------------------------------------------

    /// <summary>The comment for a component, with "\n" line breaks.</summary>
    public static string Comment(A2uiSession session, A2uiNode node) =>
        // The words may not end the comment early or look like the start of another.
        $"<!-- {Marker} {node.ComponentId}\n\n{A2uiDescription.Of(session, node).Replace("-->", "--&gt;", StringComparison.Ordinal).Replace("--!>", "--!&gt;", StringComparison.Ordinal).Replace("<!--", "&lt;!--", StringComparison.Ordinal)}\n-->";

    /// <summary>The file with every description that is out of date written anew. Comments with a problem stay as they are.</summary>
    public static BlueprintFile Describe(BlueprintFile file)
    {
        if (file.Session is not { } session) return file;
        var text = new StringBuilder(file.Text);
        foreach (var part in file.Parts.Where(part => part.Node is not null).Reverse())
        {
            var right = Comment(session, part.Node!).Replace("\n", file.NewLine, StringComparison.Ordinal);
            if (!file.Text.AsSpan(part.Start, part.End - part.Start).SequenceEqual(right)) text.Remove(part.Start, part.End - part.Start).Insert(part.Start, right);
        }
        var described = text.ToString();
        return described == file.Text ? file : Read(described, file.Writable);
    }

    /// <summary>The file with a value of the data model changed. Only the value's own characters change, and the descriptions that name it.</summary>
    public static BlueprintFile Set(BlueprintFile file, string path, JsonNode value)
    {
        if (file is not { Yaml: { } at, Surface: not null }) throw new InvalidOperationException(file.Problem ?? "The file has no A2UI tree.");
        var fence = file.Text[..at.Start].TrimEnd().Split('\n')[^1].TrimStart('\uFEFF');
        var length = fence.Length - fence.TrimStart(fence[0]).Length;
        var yaml = BlueprintYamlEdit.Set(file.Text[at.Start..at.End], ["dataModel", .. JsonPointer.Parse(path)], value,
            changed => !changed.Split('\n').Any(line => Closes(line.TrimEnd('\r'), fence[0], length)));
        return Read(string.Concat(file.Text.AsSpan(0, at.Start), yaml, file.Text.AsSpan(at.End)), file.Writable);
    }

    /// <summary>The file with a passage replaced.</summary>
    public static BlueprintFile Replace(BlueprintFile file, BlueprintPart passage, string text) =>
        Read(string.Concat(file.Text.AsSpan(0, passage.Start), text.ReplaceLineEndings(file.NewLine), file.Text.AsSpan(passage.End)), file.Writable);

    [GeneratedRegex(@"^(`{3,}|~{3,})[ \t]*ya?ml[ \t]*$", RegexOptions.IgnoreCase)] private static partial Regex YamlFence();
    [GeneratedRegex(@"^ {0,3}(`{3,}(?=[^`]*$)|~{3,})")] private static partial Regex CodeFence();
    [GeneratedRegex(@"^ {0,3}<!--")] private static partial Regex Comment();
    [GeneratedRegex(@"^ {0,3}<!--[ \t]*A2UI object ref(?:[ \t]+(?!-->)([^\s]+?))?[ \t]*(?:-->.*)?$")] private static partial Regex Reference();
    [GeneratedRegex(@"^ {0,3}#[ \t]+(.+?)[ \t]*#*[ \t]*$", RegexOptions.Multiline)] public static partial Regex Heading();
}