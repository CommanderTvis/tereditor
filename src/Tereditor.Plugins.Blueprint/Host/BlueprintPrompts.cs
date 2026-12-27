using System.Text;
using System.Text.Json;

namespace Tereditor.Plugins.Blueprint.Host;

internal static class BlueprintPrompts
{
    /// <summary>The part of the session opening that is about this conversation: the panel beside it and the file at its root.</summary>
    private const string Session = """
        You are drafting an interactive specification with the person you are talking to. It lives in a single file, `BLUEPRINT.md`, at the root of this directory. Write it there and keep it there: they are reading that file, rendered, in a panel beside this conversation.
        """;

    /// <summary>The complete example of the format. A check proves it reads without a note.</summary>
    public const string Example = """
        ```yaml
        surfaceId: clinic_booking
        components:
          - id: database
            component: ChoicePicker
            label: Database
            options:
              - {label: SQLite — zero setup, value: sqlite}
              - {label: Postgres — concurrent writers, value: postgres}
            value: {"@path": /database}
          - id: rollout
            component: Card
            child: rollout_fields
          - id: rollout_fields
            component: Column
            children: [regions, reminders]
          - id: regions
            component: ChoicePicker
            label: First regions
            variant: multipleSelection
            options:
              - {label: Europe — our first clinics, value: eu}
              - {label: North America — needs HIPAA first, value: na}
            value: {"@path": /regions}
          - id: reminders
            component: CheckBox
            label: Send reminders by text message
            value: {"@path": /reminders}
        dataModel:
          database: [sqlite]
          regions: [eu]
          reminders: true
        ```

        # Clinic booking

        ## Goal

        Small clinics take bookings online instead of by phone.

        ## Decisions

        One server runs everything, so the database runs on it too.

        <!-- A2UI object ref database

        Database: choice between
        SQLite — zero setup,
        Postgres — concurrent writers
        Chosen: SQLite — zero setup
        -->

        We start where our first clinics are.

        <!-- A2UI object ref rollout

        card:
        - one below another:
          - First regions: any of
            Europe — our first clinics,
            North America — needs HIPAA first
            Chosen: Europe — our first clinics
          - Send reminders by text message: checkbox, checked
        -->
        """;

    /// <summary>
    /// The Blueprint format itself, shared by the session appendix and the specification file written to the state directory,
    /// so the two cannot drift.
    /// </summary>
    public const string Format = "The file is Markdown with one addition: live A2UI 1.0 components. It has two parts, as in this complete example:\n\n````markdown\n" + Example + "\n````\n\n" + Rules;

    private const string Rules = """
        **The YAML block.** The file begins with one ```yaml block; no frontmatter, no title before it. It holds the whole A2UI tree: `surfaceId`, `components` (each with an `id`, its `component` name and its properties), and `dataModel`, the current values. `catalogId` is optional and names the A2UI basic catalog. Every component of that catalog works: Text, Image, Icon, Video, AudioPlayer, Row, Column, List, Card, Tabs, Modal, Divider, Button, TextField, CheckBox, ChoicePicker, Slider, DateTimeInput. An id is a letter or `_`, then letters, digits and `_`. An input keeps its value in `dataModel` and binds to it: `value: {"@path": /database}`. Quote every key that starts with `@`. A ChoicePicker's value is a list of option values, also when it takes only one. No YAML tags, anchors or aliases. If a line in the block begins with three backticks, open and close the block with more.

        **The text.** Everything after the block is prose. Where a component belongs, write an HTML comment on its own lines, at the left edge: `<!-- A2UI object ref` and the component's id, an empty line, a description, `-->`. The panel shows the live component there, with all its children, so refer to a Card or Column once and not to each child. There is no `root`: every component you refer to is one. Refer to each at most once, and leave none unused.

        **The descriptions** are for people who read the raw file. They are generated from the YAML and never read back: change the YAML, not the words. You may leave a description out (`<!-- A2UI object ref database -->`); `blueprint_check` gives you the right one, and tereditor rewrites them all whenever it saves the file.

        Begin the text with one `# ` title. Then structure it: `## Goal` (what it is, who it is for, in a few sentences), then the substance, then `## Decisions`, then `## Invariants` for the things that must stay true, then `## Out of scope` for what is deliberately not being built. Prose is the argument, not decoration: a decision says what it buys, and headings do not stand in for it. Write in plain declarative sentences; skip adjectives that carry no information.

        Wherever the design makes a real choice (a language, a datastore, a protocol, a hosting model, an auth model), do not hedge in prose. Pick one and make it a component. A ChoicePicker with two to four options fits most decisions; `variant: multipleSelection` is for "any number of these". Write every option as `Name — the one property that would make you pick it`: people choose along a property ("fastest", "most conventional", "cheapest at idle"), not by recognizing a name. Options you did not take stay in the list, so the argument survives the decision. Use a Slider for a number in a range, a CheckBox for yes or no, a TextField for a name or a short answer, a DateTimeInput for a date, and a Card or Tabs to group what belongs together. The id names the *question*, never the answer (`database`, not `postgres`), and stays byte-identical in every rewrite. Never leave a value empty and never ask the reader a question: every decision is already made, and the reader changes the ones they care about.

        The panel renders GitHub-flavored Markdown, and the document should use what it renders. Every code fence names its language. A comparison of two or more things across the same properties is a table. A list of steps someone will tick off is a task list (`- [ ]`). A caveat that must not be skimmed past is a callout: a blockquote opening with `[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]` on its first line. When a picture carries the argument better than a paragraph, draw it as a Mermaid diagram in a ```mermaid fence. Never draw ASCII art.

        After you write the file, and after every rewrite of it, call `blueprint_check`. It names every problem with its line: invalid YAML, unknown components or properties, ids that are unknown, used twice or not used, and descriptions that are out of date, with the right text. Fix what it reports before you answer.

        The person can also change the file from tereditor's Blueprint panel: choosing an option, moving a slider or rewriting a passage edits `BLUEPRINT.md` directly, and you may be told what changed. Whenever the file changes under you, re-read it before you write, and bring the rest of the document back into line with it. Keep what the person set exactly as they set it, and change only the lines you need to.
        """;

    public const string Appendix = Session + "\n\n" + Format;

    /// <summary>The file written to the state directory: the format for any session, with or without the Blueprint panel.</summary>
    public const string FormatDocument = "# The Blueprint format\n\nA Blueprint is an interactive specification kept in a single file, `BLUEPRINT.md`, at the root of a project. Read this before writing or editing one.\n\n" + Format + "\n";

    public const string Coverage = """
        Cover what it is, who it is for, the shape of the system, and how it is built and run. Aim for at least six decisions as live components spread through the document, and take several values wherever the honest answer is a set rather than a single pick.
        """;

    public const string Takeover = """
        Every decision that is already made is the component's **current value** in the data model, written the way it actually is — not the way it should have been. The alternatives are the ones a rewrite would seriously consider, each with the property that would make someone switch to it: this document is what a person reads before deciding to move off what is there. Do not invent a decision to fill a slot; a question the source does not answer is not a component.
        """;

    private static string Product() => $$"""
        Read this project and write down the specification it is already living by, into {{BlueprintContract.File}}.

        Work from the code: the build files and dependency manifests, the entrypoints, the configuration, how it is deployed and tested. {{Coverage}}

        {{Takeover}}

        Read first, then write the file, then tell me in one line what this project turned out to be — do not paste the document into this conversation.
        """;

    private static string Spec(string path) => $$"""
        Read {{path}} and write it out as an interactive specification, into {{BlueprintContract.File}}.

        Keep what it says. Its prose is the argument and stays the argument; what changes is that every decision buried in it becomes a live component someone can change. Where it states a choice, that is the current value; where it hedges between two, pick the one the rest of the document assumes. {{Coverage}}

        {{Takeover}}

        Leave {{path}} exactly as it is — it is the source, not the draft. Write the file, then tell me in one line what it turned out to specify — do not paste the document into this conversation.
        """;

    private static string Idea(string brief, string? ideaFile) => ideaFile is not null
        ? $$"""
        Write the interactive specification for the idea in {{ideaFile}}, into {{BlueprintContract.File}}.

        The idea is long, so it is in that file, exactly as I wrote it. Read all of it first. Leave {{ideaFile}} as it is: it is the source, not the draft.

        {{Coverage}} Write the file first, then tell me in one line what you chose to build — do not paste the document into this conversation.
        """
        : $$"""
        Write the interactive specification for this idea, into {{BlueprintContract.File}}:

        {{brief.Trim()}}

        {{Coverage}} Write the file first, then tell me in one line what you chose to build — do not paste the document into this conversation.
        """;

    /// <summary>Whether the opening prompt for <paramref name="source"/> points at <see cref="BlueprintContract.IdeaFile"/> instead of holding the idea.</summary>
    internal static bool IdeaInFile(BlueprintSource source) => source is BlueprintIdea idea && idea.Brief.Trim().Length > BlueprintContract.IdeaInlineLimit;

    private static string Existing() => $$"""
        Read {{BlueprintContract.File}} in this directory. It is the interactive specification for this project, rendered in a live panel beside this conversation.

        You are the AI author for this specification. When decisions change or passages are edited in the panel, you will receive notifications here to re-read the file and reconcile the rest of the document to keep it consistent.

        Read the file and tell me in one line that you are ready to drive changes to this blueprint.
        """;

    /// <param name="ideaFile">The file holding a long idea, relative to the workspace root; null when the idea is short.</param>
    public static string Opening(BlueprintSource source, string? ideaFile = null) => source switch
    {
        BlueprintProduct => Product(),
        BlueprintSpec spec => Spec(spec.Path),
        BlueprintIdea idea => Idea(idea.Brief, ideaFile),
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static string ExistingBlueprint() => Existing();

    public static string DescribeSource(BlueprintSource source) => source switch
    {
        BlueprintProduct => "Taken over from this project's code",
        BlueprintSpec spec => $"Taken over from {spec.Path}",
        BlueprintIdea idea => idea.Brief.Trim(),
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    /// <summary>The longest part of a message to the agent; the rest is in the file.</summary>
    private const int MaxTold = 4_000;

    /// <summary>
    /// Text a terminal can take: without half characters and control characters other than tabs and line breaks, so text from the file
    /// cannot drive the terminal it is typed into.
    /// </summary>
    public static string Plain(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var rune in text.ReplaceLineEndings("\n").EnumerateRunes())
            if (rune.Value is '\n' or '\t' || !Rune.IsControl(rune) && rune != Rune.ReplacementChar) clean.Append(rune);
        return clean.ToString();
    }

    private static string Short(string text) => text.Length <= MaxTold ? text : text[..MaxTold] + "… (the rest is in the file)";

    /// <summary>What the agent hears after the user changed the file from the pane.</summary>
    public static string Reconcile(IEnumerable<string> changes) =>
        $"I changed {BlueprintContract.File} from the panel:\n{string.Join('\n', changes.Select(change => "- " + Short(change)))}\n\nRe-read the file and bring the rest of the document back into line with that. Keep those changes exactly as they are, keep every component id byte-identical, and write the result back to {BlueprintContract.File}. Answer here in one line — do not paste the document.";

    /// <summary>What the agent hears when the user pressed a button of a component.</summary>
    public static string Pressed(string componentId, JsonElement action)
    {
        string? Part(string name) => action.ValueKind == JsonValueKind.Object && action.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText() : null;
        var context = Part("context") is { } values and not "{}" ? $" with {values}" : "";
        return Short($"I pressed the button {componentId} in {BlueprintContract.File}. It sends \"{Part("name")}\"{context}." + (Part("userMessage") is { Length: > 0 } message ? "\n" + message : ""));
    }
}