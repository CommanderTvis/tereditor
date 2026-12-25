using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

using Tereditor.A2ui;
using Tereditor.Plugins.Blueprint.Host;

namespace Tereditor.Checks;

/// <summary>
/// The BLUEPRINT.md format without a host: reading, the words for every catalog component, changes that touch only the characters they
/// must, every problem blueprint_check names with its line, and hostile files.
/// </summary>
internal static class BlueprintFormatChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>One of each basic catalog component, referenced from the text, with the words expected for it.</summary>
    internal static readonly (string Id, string Yaml, string Words)[] Kinds =
    [
        ("note", "component: Text\n    text: |-\n      First line\n      second line", "First line\nsecond line"),
        ("photo", "component: Image\n    url: https://example.com/a.png\n    description: The clinic", "image \"The clinic\" (https://example.com/a.png)"),
        ("mark", "component: Icon\n    name: home", "icon \"home\""),
        ("clip", "component: Video\n    url: https://example.com/a.mp4", "video (https://example.com/a.mp4)"),
        ("talk", "component: AudioPlayer\n    url: https://example.com/a.mp3\n    description: Interview", "audio \"Interview\" (https://example.com/a.mp3)"),
        ("pair", "component: Row\n    children: [leaf_a, leaf_b]", "side by side:\n- Leaf A\n- Leaf B"),
        ("stack", "component: Column\n    children: [leaf_a, leaf_b]", "one below another:\n- Leaf A\n- Leaf B"),
        ("steps", "component: List\n    children: {componentId: step, path: /steps}", "list:\n- Draft\n- Build"),
        ("panel", "component: Card\n    child: leaf_a", "card:\n- Leaf A"),
        ("views", "component: Tabs\n    tabs:\n      - {title: One, child: leaf_a}\n      - {title: Two, child: leaf_b}", "tabs:\n- One\n  Leaf A\n- Two\n  Leaf B"),
        ("ask", "component: Modal\n    trigger: leaf_a\n    content: leaf_b", "dialog:\n- opened by Leaf A\n- shows Leaf B"),
        ("line", "component: Divider", "dividing line"),
        ("save", "component: Button\n    child: leaf_a\n    action: {event: {name: save}}", "button \"Leaf A\", sends \"save\" to the agent"),
        ("project", "component: TextField\n    label: Project\n    value: {\"@path\": /project}", "Project: text field, Clinic"),
        ("docker", "component: CheckBox\n    label: Docker\n    value: {\"@path\": /docker}", "Docker: checkbox, checked"),
        ("database", "component: ChoicePicker\n    label: Database\n    options:\n      - {label: SQLite — zero setup, value: sqlite}\n      - {label: Postgres, value: postgres}\n    value: {\"@path\": /database}",
            "Database: choice between\nSQLite — zero setup,\nPostgres\nChosen: SQLite — zero setup"),
        ("budget", "component: Slider\n    label: Budget\n    min: 0\n    max: 10\n    value: {\"@path\": /budget}", "Budget: slider from 0 to 10, 5"),
        ("launch", "component: DateTimeInput\n    label: Launch\n    enableDate: true\n    value: {\"@path\": /launch}", "Launch: date, 2027-03-01")
    ];

    private const string Leaves = "  - id: leaf_a\n    component: Text\n    text: Leaf A\n  - id: leaf_b\n    component: Text\n    text: Leaf B\n  - id: step\n    component: Text\n    text: {\"@path\": name}\n";

    private const string Data = "dataModel:\n  steps:\n    - name: Draft\n    - name: Build\n  project: Clinic\n  docker: true\n  database: [sqlite]\n  budget: 5\n  launch: 2027-03-01\n";

    /// <summary>A document with every component, each in its place in the text with its generated words.</summary>
    internal static string Everything() =>
        "```yaml\nsurfaceId: everything\ncomponents:\n" + string.Concat(Kinds.Select(kind => $"  - id: {kind.Id}\n    {kind.Yaml}\n")) + Leaves + Data + "```\n\n# Everything\n\n"
        + string.Join("\n\n", Kinds.Select(kind => $"About {kind.Id}.\n\n<!-- A2UI object ref {kind.Id}\n\n{kind.Words}\n-->")) + "\n\n## The end\n\nLast words.\n";

    // Comments, odd spacing, mixed quoting and key order: everything a change must leave alone.
    private const string Handwritten = """
        ````yml
        # The tree of this plan.
        surfaceId:   plan   # any name

        dataModel:
          team: {name: 'Ada', size: 3,  tags: [ "b", a ]}   # who
          targets:
            - eu      # first
            - na
          note: |
            Two lines
            of text

          done: false
          empty:
        components:
        - component: TextField
          label: "Team"
          id: team
          value: { "@path": /team/name }
        - {id: tags, component: ChoicePicker, variant: multipleSelection, label: Tags, value: {"@path": /team/tags}, options: [{label: A, value: a}, {label: B, value: b}, {label: C, value: c}]}
        - id: targets
          component: ChoicePicker
          variant: multipleSelection
          options:
            - {value: eu, label: Europe}
            - {value: na, label: North America}
            - {value: asia, label: Asia}
          value:
            "@path": /targets
        - {id: note, component: TextField, label: Note, variant: longText, value: {"@path": /note}}
        - {id: done, component: CheckBox, label: Done, value: {"@path": /done}}
        - {id: owner, component: TextField, label: Owner, value: {"@path": /empty}}
        - {id: size, component: Slider, label: Size, max: 9, value: {"@path": /team/size}}
        ````

        # A plan   

        Text with  odd   spacing.	Tab.
        <!-- A2UI object ref team -->
        <!-- A2UI object ref tags -->

        <!-- a note to myself
        <!-- A2UI object ref not_this
        -->
        * item
        <!-- A2UI object ref targets -->

        ```md
        <!-- A2UI object ref in_code -->
        ```

        <!-- A2UI object ref note -->
        <!-- A2UI object ref done --> trailing words
        <!-- A2UI object ref owner -->
        <!-- A2UI object ref size -->
        The end, with no line break
        """;

    internal static void Run()
    {
        Example();
        Descriptions();
        RoundTrip();
        Changes();
        Problems();
        Hostile();
        Console.WriteLine("PASS Blueprint format: words for every component, byte-exact changes, problems with lines and hostile files");
    }

    private static string Notes(BlueprintFile file) => string.Join("\n", file.Notes.Select(note => $"{note.Line}: {note.Message}"));

    private static void Example()
    {
        var example = BlueprintFormat.Read(BlueprintPrompts.Example);
        Require(example.Notes.Count == 0 && example.Parts.Count(part => part.Node is not null) == 2, "The example in the format reference reads without a problem: " + Notes(example));
        Require(BlueprintPrompts.FormatDocument.Contains(BlueprintPrompts.Example, StringComparison.Ordinal) && BlueprintPrompts.Appendix.Contains(BlueprintPrompts.Example, StringComparison.Ordinal), "The reference and the session appendix show the example.");
        foreach (var type in A2uiCatalog.Basic.Components.Keys) Require(BlueprintPrompts.Format.Contains(type, StringComparison.Ordinal), $"The format reference names {type}.");
    }

    private static void Descriptions()
    {
        var missing = A2uiCatalog.Basic.Components.Keys.Except(A2uiDescription.Described).ToArray();
        Require(missing.Length == 0, "No words for " + string.Join(", ", missing));
        var file = BlueprintFormat.Read(Everything());
        Require(file.Notes.Count == 0, "Every component's words are as expected: " + Notes(file));
        var types = file.Parts.Where(part => part.Node is not null).Select(part => part.Node!.Type).ToHashSet();
        Require(types.SetEquals(A2uiCatalog.Basic.Components.Keys), "The sample refers to every catalog component; missing: " + string.Join(", ", A2uiCatalog.Basic.Components.Keys.Except(types)));
        Require(BlueprintFormat.Describe(file).Text == file.Text, "A file whose words are right is written back as it is.");
        Require(file.Title() == "Everything", "The first heading is the title.");

        // Words that would end the comment, or start another, cannot.
        var tricky = BlueprintFormat.Describe(BlueprintFormat.Read("```yaml\nsurfaceId: s\ncomponents:\n  - {id: t, component: Text, text: \"a --> b <!-- c --!> d\"}\n```\n<!-- A2UI object ref t -->\nAfter\n"));
        Require(tricky.Notes.Count == 0 && tricky.Text.EndsWith("a --&gt; b &lt;!-- c --!&gt; d\n-->\nAfter\n", StringComparison.Ordinal), "Text cannot close its comment: " + tricky.Text);

        var invalid = BlueprintFormat.Describe(BlueprintFormat.Read("```yaml\nsurfaceId: s\ncomponents:\n  - {id: mail, component: TextField, label: Mail, value: {\"@path\": /mail}, \"@checks\": [{condition: {\"@call\": email, args: {value: {\"@path\": /mail}}}, message: Not an address}]}\ndataModel: {mail: nope}\n```\n<!-- A2UI object ref mail -->\n"));
        Require(invalid.Text.Contains("Mail: text field, nope\nNot valid: Not an address\n-->", StringComparison.Ordinal), "A failing check is part of the words: " + invalid.Text);
    }

    private static void RoundTrip()
    {
        foreach (var source in new[] { Handwritten, Handwritten.Replace("\n", "\r\n", StringComparison.Ordinal), "\uFEFF" + Handwritten })
        {
            var file = BlueprintFormat.Read(Encoding.UTF8.GetBytes(source));
            Require(file.Text == source, "Reading keeps every character.");
            Require(file.Notes.All(note => note.Message.Contains("is missing. The comment must read", StringComparison.Ordinal) || note.Message.Contains("/empty", StringComparison.Ordinal)), "Only the missing words are named: " + Notes(file));
            Require(file.Parts.Count(part => part.Node is not null) == 7, "Seven components stand in the text: " + string.Join(", ", file.Parts.Select(part => part.Id)));
            // The parts and what is between them are the file: nothing is dropped or doubled.
            var end = file.Yaml!.Value.End;
            foreach (var part in file.Parts)
            {
                Require(part.Start >= end && source[end..part.Start].All(c => char.IsWhiteSpace(c) || c == '`'), $"Between parts stands only space, before {part.Id}: '{source[end..part.Start]}'.");
                Require(source[..part.Start].Count(c => c == '\n') + 1 == part.Line && source[..part.End].Count(c => c == '\n') + 1 == part.EndLine, $"{part.Id} stands on lines {part.Line} to {part.EndLine}.");
                end = part.End;
            }
            var described = BlueprintFormat.Describe(file);
            Require(described.Notes.All(note => note.Message.Contains("/empty", StringComparison.Ordinal)), "Writing the words leaves no stale one: " + Notes(described));
            Require(BlueprintFormat.Describe(described).Text == described.Text, "Writing the words twice changes nothing more.");
            Require(!source.Contains('\r') || !described.Text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'), "The words use the file's own line breaks.");
            Require(described.Text.Contains("--> trailing words", StringComparison.Ordinal) && described.Text.Contains("<!-- A2UI object ref in_code -->", StringComparison.Ordinal) && described.Text.Contains("<!-- A2UI object ref not_this", StringComparison.Ordinal),
                "Text after a comment, code and other comments stay.");
        }
    }

    /// <summary>The lines that differ, as "-old" and "+new", without their line breaks.</summary>
    private static string[] Changed(string before, string after)
    {
        var (a, b) = (before.Split('\n'), after.Split('\n'));
        int head = 0, tail = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        return [.. a[head..^tail].Select(line => "-" + line), .. b[head..^tail].Select(line => "+" + line)];
    }

    private static void Changes()
    {
        static void Case(string path, string json, params string[] expected)
        {
            foreach (var windows in new[] { false, true })
            {
                var source = windows ? Handwritten.Replace("\n", "\r\n", StringComparison.Ordinal) : Handwritten;
                var file = BlueprintFormat.Read(source);
                var next = BlueprintFormat.Set(file, path, JsonNode.Parse(json)!);
                Require(JsonNode.DeepEquals(JsonPointer.Get(next.Surface!.Data, path), JsonNode.Parse(json)), $"{path} holds {json}.");
                Require(!windows || !next.Text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'), $"{path} = {json} keeps the file's line breaks.");
                var changed = Changed(source.ReplaceLineEndings("\n"), next.Text.ReplaceLineEndings("\n"));
                Require(changed.SequenceEqual(expected), $"{path} = {json} changes only its own characters. Got:\n{string.Join("\n", changed)}");
            }
        }
        const string team = "  team: {name: 'Ada', size: 3,  tags: [ \"b\", a ]}   # who";
        Case("/team/name", "\"Bo's\"", "-" + team, "+" + team.Replace("'Ada'", "'Bo''s'", StringComparison.Ordinal));
        Case("/team/name", "\"two\\nlines\"", "-" + team, "+" + team.Replace("'Ada'", "\"two\\nlines\"", StringComparison.Ordinal));
        Case("/team/size", "4.5", "-" + team, "+" + team.Replace("size: 3", "size: 4.5", StringComparison.Ordinal));
        Case("/team/tags", "[\"b\",\"c\"]", "-" + team, "+" + team.Replace("[ \"b\", a ]", "[\"b\", \"c\"]", StringComparison.Ordinal));
        Case("/team/tags", "[]", "-" + team, "+" + team.Replace("[ \"b\", a ]", "[]", StringComparison.Ordinal));
        Case("/targets", "[\"eu\",\"na\",\"asia\"]", "+    - asia");
        Case("/targets", "[\"na\"]", "-    - eu      # first");
        Case("/targets", "[\"asia\",\"eu\",\"na\"]", "+    - asia");
        Case("/targets", "[\"asia\",\"na\"]", "-    - eu      # first", "+    - asia      # first");
        Case("/targets", "[]", "-  targets:", "-    - eu      # first", "-    - na", "+  targets: []");
        Case("/done", "true", "-  done: false", "+  done: true");
        Case("/empty", "\"Zoë: the 2nd\"", "-  empty:", "+  empty: \"Zoë: the 2nd\"");
        Case("/empty", "\"Zoë\"", "-  empty:", "+  empty: Zoë");
        // Text YAML would read as something else is quoted.
        foreach (var text in new[] { "true", "12", "null", "~", "- a", "a: b", "a #b", "", " x", "@home", "no", "`", "😀", "\u2028" })
            Require(JsonPointer.Get(BlueprintFormat.Set(BlueprintFormat.Read(Handwritten), "/empty", JsonValue.Create(text)).Surface!.Data, "/empty")!.GetValue<string>() == text, $"'{text}' stays text.");
        Case("/note", "\"One\\n\\n  two\"", "-  note: |", "-    Two lines", "-    of text", "+  note: |-", "+    One", "+", "+      two");
        Case("/note", "\"short\"", "-  note: |", "-    Two lines", "-    of text", "+  note: short");
        // A value that would close the code fence around the tree is written on one line.
        var fence = BlueprintFormat.Set(BlueprintFormat.Read(Handwritten), "/note", JsonValue.Create("a\n````\nb"));
        Require(fence.Surface!.Data["note"]!.GetValue<string>() == "a\n````\nb" && fence.Parts.Count == BlueprintFormat.Read(Handwritten).Parts.Count, "A value cannot close the block.");

        // A path that does not exist yet, and a tree without data.
        var bare = BlueprintFormat.Read("```yaml\nsurfaceId: s\ncomponents:\n  - {id: a, component: CheckBox, label: A, value: {\"@path\": /x/on1}}\n```\n\n<!-- A2UI object ref a -->\n");
        var filled = BlueprintFormat.Describe(BlueprintFormat.Set(bare, "/x/on1", JsonValue.Create(true)));
        Require(filled.Text == "```yaml\nsurfaceId: s\ncomponents:\n  - {id: a, component: CheckBox, label: A, value: {\"@path\": /x/on1}}\ndataModel:\n  x:\n    on1: true\n```\n\n<!-- A2UI object ref a\n\nA: checkbox, checked\n-->\n", "Missing data is added at the end of the tree: " + filled.Text);
        Require(BlueprintFormat.Set(filled, "/x/z", JsonValue.Create("n")).Text.Contains("    on1: true\n    z: \"n\"\n```", StringComparison.Ordinal), "A new key goes after its neighbors.");

        // A changed choice rewrites its words and nothing else in the text.
        var everything = Everything();
        var chosen = BlueprintFormat.Describe(BlueprintFormat.Set(BlueprintFormat.Read(everything), "/database", new JsonArray("postgres")));
        Require(chosen.Text == everything.Replace("  database: [sqlite]", "  database: [postgres]", StringComparison.Ordinal).Replace("Chosen: SQLite — zero setup", "Chosen: Postgres", StringComparison.Ordinal), "A choice changes its value and its words, no other character.");

        var passage = chosen.Parts.First(part => part.ComponentId is null);
        var edited = BlueprintFormat.Replace(chosen, passage, "# New title");
        Require(edited.Title() == "New title" && edited.Text.Length - chosen.Text.Length == "# New title".Length - (passage.End - passage.Start), "A passage is replaced in place.");
    }

    private static void Problems()
    {
        const string tree = "```yaml\nsurfaceId: s\ncomponents:\n  - {id: a, component: CheckBox, label: A, value: {\"@path\": /a}}\ndataModel: {a: true}\n```\n";
        const string shown = "<!-- A2UI object ref a\n\nA: checkbox, checked\n-->\n";
        Require(BlueprintFormat.Read(tree + shown).Notes.Count == 0, "The base of the problem cases has none.");
        var wrong = new List<string>();
        void Case(string name, string text, int line, string part, int count = 1)
        {
            var file = BlueprintFormat.Read(text);
            if (file.Notes.Count != count || !file.Notes.Any(note => note.Line == line && note.Message.Contains(part, StringComparison.Ordinal)))
                wrong.Add($"{name}: expected {count} with line {line} '{part}', got:\n{Notes(file)}");
        }
        string With(string components, string data = "dataModel: {a: true}", string text = shown) => $"```yaml\nsurfaceId: s\ncomponents:\n{components}\n{data}\n```\n{text}";
        const string a = "  - {id: a, component: CheckBox, label: A, value: {\"@path\": /a}}";
        const string card = "<!-- A2UI object ref c\n\ncard:\n- A: checkbox, checked\n-->\n";

        Case("empty file", "", 1, "the file is empty");
        Case("frontmatter", "---\ntitle: x\n---\n" + tree + shown, 1, "it takes no frontmatter");
        Case("late tree", "# Title\n" + tree + shown, 1, "must begin with a ```yaml block");
        Case("open fence", "```yaml\nsurfaceId: s\n", 1, "the YAML block is not closed");
        Case("invalid yaml", "```yaml\nsurfaceId: s\ncomponents: [}\n```\n", 3, "invalid YAML");
        Case("unquoted @", "```yaml\nsurfaceId: s\ncomponents:\n  - id: a\n    component: CheckBox\n    value:\n      @path: /a\n```\n", 7, "Quote a key that starts with @");
        Case("duplicate key", With(a, "dataModel: {a: true, a: false}"), 5, "stands twice");
        Case("tag", With(a, "dataModel: {a: !!bool true}"), 5, "tags");
        Case("no surface id", tree.Replace("surfaceId: s\n", "", StringComparison.Ordinal) + shown, 2, "surfaceId");
        Case("unknown top key", With(a, "dataModel: {a: true}\ntheme: dark"), 6, "\"theme\" is not a key of the tree");
        Case("unknown component", With("  - {id: a, component: Knob}", text: "<!-- A2UI object ref a\n\nunknown component Knob \"a\"\n-->\n"), 4, "Unknown component type 'Knob'");
        Case("unknown properties", With("  - id: a\n    component: CheckBox\n    label: A\n    tint: red\n    value: {\"@path\": /a}\n    size: 3"), 7, "a: CheckBox has no property 'tint'", 2);
        Case("unknown properties, the second", With("  - id: a\n    component: CheckBox\n    label: A\n    tint: red\n    value: {\"@path\": /a}\n    size: 3"), 9, "a: CheckBox has no property 'size'", 2);
        Case("missing property", With("  - {id: a, component: CheckBox, value: {\"@path\": /a}}"), 4, "CheckBox needs 'label'");
        Case("number as id", With("  - {id: 123456, component: Divider}", text: "<!-- A2UI object ref 123456 -->\n"), 4, "must be a valid", 1);
        Case("duplicate id", With(a + "\n" + a), 5, "the id \"a\" is already used on line 4");
        Case("unknown reference", With(a) + "\n<!-- A2UI object ref b -->\n", 12, "no component with the id \"b\"");
        Case("second reference", With(a) + "\n" + shown, 12, "\"a\" already shows above, on line 7");
        Case("reference without an id", With(a) + "\n<!-- A2UI object ref -->\n", 12, "names no component");
        Case("missing child", With("  - {id: c, component: Card, child: nope}", text: "<!-- A2UI object ref c\n\ncard:\n- missing component \"nope\"\n-->\n"), 4, "c: child names \"nope\"");
        Case("unused component", With(a + "\n  - {id: b, component: Divider}"), 5, "nothing uses \"b\"");
        Case("child is used", With(a + "\n  - {id: c, component: Card, child: a}", text: card.Replace("ref c", "ref c", StringComparison.Ordinal)) + "\n<!-- A2UI object ref zz -->\n", 14, "\"zz\"");
        Case("cycle", With("  - {id: c, component: Card, child: c}", text: "<!-- A2UI object ref c\n\ncard:\n- \"c\" again (it contains itself)\n-->\n"), 4, "it contains itself");
        Case("stale words", tree + shown.Replace("checked", "unchecked", StringComparison.Ordinal), 7, "out of date. The comment must read:\n" + shown.TrimEnd());
        Case("missing words", tree + "\n<!-- A2UI object ref a -->\n", 8, "missing. The comment must read:\n" + shown.TrimEnd());
        Case("open comment", tree + "\n<!-- A2UI object ref a\n\nA: checkbox\n", 8, "the comment is not closed");
        Case("comment open before the next", With(a + "\n  - {id: b, component: Divider}", text: "<!-- A2UI object ref a\n\nWords\n\nProse\n\n<!-- A2UI object ref b\n\ndividing line\n-->\n"), 8, "not closed before the next one on line 14");
        Case("in a list", tree + shown + "- <!-- A2UI object ref a -->\n", 11, "on its own lines");
        Case("unbound input", With("  - {id: a, component: CheckBox, label: A, value: true}"), 4, "not bound to the data model");
        Case("no data", With(a, "dataModel: {}", shown.Replace("checked", "not checked", StringComparison.Ordinal)), 4, "no value at /a");
        Case("wrong type", With(a, "dataModel: {a: [1]}", shown.Replace("checked", "not checked", StringComparison.Ordinal)), 4, "must be true or false");
        const string pick = "  - {id: a, component: ChoicePicker, options: [{label: X, value: x}, {label: Y, value: y}], value: {\"@path\": /a}}";
        Case("not an option", With(pick, "dataModel: {a: [z]}", "<!-- A2UI object ref a\n\nchoice between\nX,\nY\nChosen: z (not an option)\n-->\n"), 4, "\"z\" at /a is not one of its options");
        Case("too many chosen", With(pick, "dataModel: {a: [x, y]}", "<!-- A2UI object ref a\n\nchoice between\nX,\nY\nChosen: X, Y\n-->\n"), 4, "takes one");

        Require(wrong.Count == 0, string.Join("\n\n", wrong));

        // Nothing is written over a comment that is not closed: the words after it are the user's.
        var open = BlueprintFormat.Read(tree + "\n<!-- A2UI object ref a\n\nMy own prose\n");
        Require(BlueprintFormat.Describe(open).Text == open.Text, "An open comment is left alone.");
        var latin = BlueprintFormat.Read([.. Encoding.UTF8.GetBytes(tree + shown), 0xE9, (byte)'\n']);
        Require(!latin.Writable && latin.Notes.Single().Message.Contains("UTF-8", StringComparison.Ordinal) && latin.Surface is not null, "A file that is not UTF-8 shows and is not written.");

        var directory = CheckScratch();
        try
        {
            Require(BlueprintCheck.Run(directory) is { IsError: true } none && none.Text.StartsWith("There is no BLUEPRINT.md", StringComparison.Ordinal), "No file is an error.");
            File.WriteAllText(Path.Combine(directory, "BLUEPRINT.md"), Everything());
            var clean = BlueprintCheck.Run(directory).Text;
            Require(clean.StartsWith("BLUEPRINT.md — 18 components in the text, 0 problems.", StringComparison.Ordinal) && clean.Contains("database (ChoicePicker, line ", StringComparison.Ordinal) && clean.Contains("): SQLite — zero setup\n", StringComparison.Ordinal) && !clean.Contains("Problems", StringComparison.Ordinal), "The tool lists the components and their values: " + clean);
            File.WriteAllText(Path.Combine(directory, "BLUEPRINT.md"), "# Plan\n");
            var bare = BlueprintCheck.Run(directory).Text;
            Require(bare.Contains(BlueprintPrompts.Example, StringComparison.Ordinal) && bare.Contains("- line 1: the file must begin", StringComparison.Ordinal), "A file without a tree gets the example.");
            File.WriteAllText(Path.Combine(directory, "BLUEPRINT.md"), tree + shown + string.Concat(Enumerable.Range(0, 120).Select(index => $"\n<!-- A2UI object ref x{index} -->\n")));
            var many = BlueprintCheck.Run(directory).Text;
            Require(many.Contains("120 problems", StringComparison.Ordinal) && many.Contains("- and 70 more", StringComparison.Ordinal), "A long list of problems is cut: " + many[^200..]);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static string CheckScratch() => Directory.CreateTempSubdirectory("blueprint-format-").FullName;

    private static void Hostile()
    {
        void Refused(string name, string yaml, string part)
        {
            var clock = Stopwatch.StartNew();
            var file = BlueprintFormat.Read("```yaml\n" + yaml + "\n```\n\nProse\n\n<!-- A2UI object ref a -->\n");
            Require(file.Surface is null && file.Problem is not null && file.Notes.Any(note => note.Message.Contains(part, StringComparison.Ordinal)), $"{name} is refused with '{part}': {Notes(file)[..Math.Min(500, Notes(file).Length)]}");
            Require(file.Parts.Count == 2 && file.Parts[1].Problem is not null, $"{name}: the prose still shows, and the component says why it does not.");
            Require(BlueprintFormat.Describe(file).Text == file.Text, $"{name}: nothing is written.");
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), $"{name} took {clock.Elapsed}.");
        }
        // The key of GHSA-r5w3-c3gf-w53h: it contains itself.
        Refused("self-referencing key", "paths: far/*.cs\n? &a [*a]\n: x", "anchors");
        Refused("a mapping as a key", "? {a: 1}\n: x", "a key must be plain text");
        Refused("self-referencing value", "surfaceId: &a [*a]", "anchors");
        Refused("alias", "surfaceId: *a", "aliases");
        Refused("alias bomb", "a: &a [x,x]\nb: &b [*a,*a]\nc: [*b,*b]", "anchors");
        Refused("type tag", "surfaceId: !!System.IO.FileInfo x", "tags");
        Refused("merge key", "x: &d {a: 1}\ny: {<<: *d}", "anchors");
        Refused("deep flow", "a: " + new string('[', 100_000) + new string(']', 100_000), "");
        Refused("deep block", string.Concat(Enumerable.Range(0, 2_000).Select(depth => new string(' ', depth) + "a:\n")), "deeper than");
        Refused("many values", "a: [" + string.Join(",", Enumerable.Repeat("1", BlueprintYaml.MaxValues + 10)) + "]", $"more than {BlueprintYaml.MaxValues} values");
        Refused("two documents", "surfaceId: s\n---\nsurfaceId: t", "more than one YAML document");

        var large = BlueprintFormat.Read(new byte[BlueprintFormat.MaxBytes + 1]);
        Require(large is { Writable: false, Problem: not null, Parts.Count: 0 }, "A file over the limit is not read.");

        // Many components, references, a template over many items, and a tree that doubles at every level.
        var crowd = BlueprintFormat.Read("```yaml\nsurfaceId: s\ncomponents:\n" + string.Concat(Enumerable.Range(0, 2_100).Select(index => $"  - {{id: c{index}, component: Divider}}\n")) + "```\n"
            + string.Concat(Enumerable.Range(0, 2_100).Select(index => $"\n<!-- A2UI object ref c{index} -->\n")));
        Require(crowd.Parts.Count(part => part.Node is not null) == BlueprintFormat.MaxReferences && crowd.Surface!.Components.Count == A2uiProtocol.MaxComponents, "Components and references are capped.");
        var doubling = "```yaml\nsurfaceId: s\ncomponents:\n" + string.Concat(Enumerable.Range(0, 40).Select(level => $"  - {{id: c{level}, component: Row, children: [c{level + 1}, c{level + 1}]}}\n")) + "  - {id: c40, component: Divider}\n```\n"
            + string.Concat(Enumerable.Range(0, 40).Select(level => $"\n<!-- A2UI object ref c{level} -->\n"));
        var clock = Stopwatch.StartNew();
        var doubled = BlueprintFormat.Describe(BlueprintFormat.Read(doubling));
        Require(doubled.Text.Length < doubling.Length + 40 * 25_000 && doubled.Notes.Any(note => note.Message.Contains("more than 5000 components", StringComparison.Ordinal)) && clock.Elapsed < TimeSpan.FromSeconds(20), $"A doubling tree stays small: {doubled.Text.Length} characters in {clock.Elapsed}.");
        // A long run of openings is read once, not once per opening.
        clock.Restart();
        BlueprintFormat.Read("```yaml\nsurfaceId: s\n```\n" + string.Concat(Enumerable.Repeat("<!-- A2UI object ref a\n", 80_000)));
        BlueprintFormat.Read("```yaml\nsurfaceId: s\n```\n" + string.Concat(Enumerable.Repeat("<!-- x\n<!-- A2UI object ref a -->\n", 40_000)));
        Require(clock.Elapsed < TimeSpan.FromSeconds(20), $"Many comments took {clock.Elapsed}.");
    }
}