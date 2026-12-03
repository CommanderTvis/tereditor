namespace Tereditor.Plugins.Blueprint.Host;

internal static class BlueprintPrompts
{
    /// <summary>The part of the session opening that is about this conversation: the panel beside it and the file at its root.</summary>
    private const string Session = """
        You are drafting an interactive specification with the person you are talking to. It lives in a single file, `BLUEPRINT.md`, at the root of this directory. Write it there and keep it there: they are reading that file, rendered, in a panel beside this conversation.
        """;

    /// <summary>
    /// The Blueprint format itself, shared by the session appendix and the specification file written to the state directory,
    /// so the two cannot drift.
    /// </summary>
    public const string Format = """
        Begin the file with frontmatter, so it registers as a node of the project's spec graph and shows up in the Specs tool. `status` starts at `draft`; a spec becomes `active` once its design firms up:
        
        ---
        id: a-kebab-case-id-for-this-spec
        type: goal-and-requirements
        status: draft
        title: A short name for what is being built
        tags: [product, scope]
        ---
        
        Then structure it the way this project's own specs are structured — `## Goal` (what it is, who it is for, in a few sentences), then the substance, then `## Decisions`, then `## Invariants` for the things that must stay true, then `## Out of scope` for what is deliberately not being built. Prose is the argument, not decoration: a decision says what it buys, and headings do not stand in for it. Write in plain declarative sentences; skip adjectives that carry no information.
        
        Then it is Markdown, plus one construct. Wherever the design makes a real choice — a language, a datastore, a protocol, a hosting model, an auth model — do not hedge in prose. Pick one, and record it as a control block written exactly like this, on its own lines, with a blank line before and after:
        
        !control select stable-kebab-case-id
        = Chosen option — the one property that makes it the right pick
        - Alternative — the one property that would make you pick it instead
        - Alternative — the one property that would make you pick it instead
        
        Where the answer is "any number of these, not exactly one" — deploy targets, supported platforms, integrations to ship — use the other kind, which is the same block with checkboxes instead:
        
        !control multi stable-kebab-case-id
        [x] An option you are including — why it earns its place
        [ ] An option you are leaving out — what would make you add it
        [x] Another option you are including — why it earns its place
        
        Give two to four options either way, and always fill in the reason after the em dash: they choose along a property ("fastest", "widest plugin ecosystem", "most conventional", "cheapest at idle"), not by recognising a name. This is also how this project records **rejected alternatives** — the options you did not take are not deleted, they stay with the reason someone would take them instead, so the argument survives the decision. The id names the *question*, never the answer (`database`, not `postgres`), and it must stay byte-identical every time you rewrite the file. Never leave a value blank and never ask the reader a question in the document — every decision is already made, and the reader changes the ones they care about.
        
        The panel renders GitHub-flavored Markdown, and the document should use what it renders. Every code fence names its language — ```shell, ```kotlin, ```json, ```yaml — so it is highlighted rather than shown as grey text; a bare ``` is a fence with its language left blank. A comparison of two or more things across the same properties is a table. A list of steps someone will tick off is a task list (`- [ ]`). A caveat that must not be skimmed past is a callout: a blockquote opening with `[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]` on its first line. When a picture carries the argument better than a paragraph — the shape of the system, the path a request takes, a state machine — draw it as a Mermaid diagram in a ```mermaid fence; the panel renders it. Never draw ASCII art: boxes and arrows typed into a code block do not wrap, cannot be read at the width of a panel, and are a diagram only to a monospace font.
        
        After you write the file, and after every rewrite of it, call `blueprint_check`. It reads `BLUEPRINT.md` back the way the panel renders it and names anything the parser had to decide for you — a kind word it did not know, an id it invented or renamed, an option with no reason after it. Fix what it reports before you answer.
        
        The person can also change it outside the conversation, for example from tereditor's Blueprint panel: flipping a control or rewriting a passage edits `BLUEPRINT.md` directly, and you may be told what changed. Whenever the file changes under you, re-read it and bring the rest of the document back into line with it — some changes drag half the spec with them and some touch nothing, and that judgement is yours. Keep what the person set exactly as they set it.
        """;

    public const string Appendix = Session + "\n\n" + Format;

    /// <summary>The file written to the state directory: the format for any session, with or without the Blueprint panel.</summary>
    public const string FormatDocument = "# The Blueprint format\n\nA Blueprint is an interactive specification kept in a single file, `BLUEPRINT.md`, at the root of a project. Read this before writing or editing one.\n\n" + Format + "\n";

    public const string Coverage = """
        Cover what it is, who it is for, the shape of the system, and how it is built and run. Aim for at least six control blocks spread through the document, and reach for `multi` wherever the honest answer is a set rather than a single pick.
        """;

    public const string Takeover = """
        Every decision that is already made is the control's **selected** option, written the way it actually is — not the way it should have been. The alternatives are the ones a rewrite would seriously consider, each with the property that would make someone switch to it: this document is what a person reads before deciding to move off what is there. Do not invent a decision to fill a slot; a question the source does not answer is not a control.
        """;

    private static string Product() => $$"""
        Read this project and write down the specification it is already living by, into {{BlueprintContract.File}}.
        
        Work from the code: the build files and dependency manifests, the entrypoints, the configuration, how it is deployed and tested. {{Coverage}}
        
        {{Takeover}}
        
        Read first, then write the file, then tell me in one line what this project turned out to be — do not paste the document into this conversation.
        """;

    private static string Spec(string path) => $$"""
        Read {{path}} and write it out as an interactive specification, into {{BlueprintContract.File}}.
        
        Keep what it says. Its prose is the argument and stays the argument; what changes is that every decision buried in it becomes a control someone can change. Where it states a choice, that is the selected option; where it hedges between two, pick the one the rest of the document assumes. {{Coverage}}
        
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

    public static string Reconcile(BlueprintDoc doc, IReadOnlyList<string> changedIds, IReadOnlyList<BlueprintEdit> edits)
    {
        var changes = BlueprintFormat.Controls(doc).Where(control => changedIds.Contains(control.Id))
            .Select(control => $"- {control.Id} is now \"{BlueprintFormat.SelectedLabels(control)}\"")
            .Concat(edits.Select(edit => "- " + BlueprintReconcile.DescribeEdit(doc, edit)));
        return $"I changed {BlueprintContract.File} from the panel:\n{string.Join('\n', changes)}\n\nRe-read the file and bring the rest of the document back into line with that. Keep those changes exactly as they are, keep every control id byte-identical, and write the result back to {BlueprintContract.File}. Answer here in one line — do not paste the document.";
    }
}