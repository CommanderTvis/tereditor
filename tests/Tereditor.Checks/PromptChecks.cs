using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Language;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.A2ui;
using Tereditor.Plugins.A2ui.Host;
using Tereditor.Plugins.AirContext;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Blueprint;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.Host;
using Tereditor.Plugins.Processes;
using Tereditor.Plugins.SpecDialect;
using Tereditor.Plugins.Visualize;

namespace Tereditor.Checks;

/// <summary>
/// The instructions agent plugins give sessions follow the enabled plugins and the Code Intelligence setting: a disabled
/// plugin leaves no trace, a plugin enabled alone adds exactly its own text, and the moved wording is unchanged (H20).
/// </summary>
internal static class PromptChecks
{
    private static readonly string[] Optional =
        [SpecDialectManifest.Manifest.Id, BlueprintContract.Manifest.Id, VisualizeContract.Manifest.Id, A2uiContract.Manifest.Id];

    private static readonly string[] Traces = ["spec_", "blueprint_check", "BLUEPRINT.md", "visualize", "a2ui", "context_", "Air Context", "jbcontext"];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static (string Claude, string Codex) Prompts(PluginRuntime runtime) =>
    (
        SystemPrompt.Compose(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList), runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section)),
        CodexSystemPrompt.Compose(runtime.PromptTexts(CodexManifest.Id, PromptPlacement.ToolList), runtime.PromptTexts(CodexManifest.Id, PromptPlacement.Section)));

    // One A2UI text names every extension a Text renders; the instructions and the tool description both carry it.
    private static void A2uiCapabilities((string Claude, string Codex) all)
    {
        string[] extensions = ["|---|", "tables", "```mermaid", "diagram", "fenced code", "monospaced", "links", "no HTML", "no images", "Image"];
        foreach (var extension in extensions)
            Require(A2uiStore.TextFeatures.Contains(extension, StringComparison.Ordinal), $"The shared A2UI text does not mention \"{extension}\".");
        string[] rules = ["10 MB", "workspace", "clicks"];
        foreach (var rule in rules)
            Require(A2uiStore.MediaRules.Contains(rule, StringComparison.Ordinal), $"The A2UI media rules do not mention \"{rule}\".");
        foreach (var (name, text) in new[] { ("instructions", A2uiHost.Guidance), ("tool description", A2uiStore.ToolDescription), ("Claude Code prompt", all.Claude), ("Codex prompt", all.Codex) })
            Require(text.Contains(A2uiStore.TextFeatures, StringComparison.Ordinal) && text.Contains(A2uiStore.MediaRules, StringComparison.Ordinal), $"The {name} lacks the shared A2UI text.");
        foreach (var name in new[] { "waitSeconds", "a2ui_read", "tabs", "selection", "600" })
            Require(A2uiHost.Guidance.Contains(name, StringComparison.Ordinal), $"The A2UI instructions do not mention \"{name}\".");
        Require(A2uiHost.Guidance.Length < 1_400, "The A2UI instructions outgrew their budget: " + A2uiHost.Guidance.Length);
    }

    internal static async Task Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var state = new HostStateStore(directory);
        await using var runtime = new PluginRuntime(new PluginHostSeams { StateDirectory = directory, State = state, Builtins = BuiltinPlugins.All });
        await runtime.Start();
        async Task Set(params (string Id, bool On)[] changes)
        {
            await state.ChangeAsync([.. changes.Select(change => HostStateChange.PluginEnabled(change.Id, change.On))]);
            await runtime.Schedule();
        }
        async Task Only(params string[] ids) => await Set([.. Optional.Select(id => (id, ids.Contains(id)))]);

        // Everything optional off: neither agent's instructions name any plugin's tools.
        // The Processes plugin's own section follows the host's text (ProcessesChecks covers it), so it stays off here.
        await Set([.. Optional.Append(AirContextContract.Id).Append(ProcessesPlugin.Id).Select(id => (id, false))]);
        var bare = Prompts(runtime);
        foreach (var prompt in new[] { bare.Claude, bare.Codex })
        {
            foreach (var trace in Traces) Require(!prompt.Contains(trace, StringComparison.Ordinal), $"With every optional plugin off the instructions mention \"{trace}\".");
            Require(!prompt.Contains("Prefer available tereditor MCP tools", StringComparison.Ordinal), "An empty tool list left its introduction behind.");
            Require(prompt.Contains("`set_title`", StringComparison.Ordinal) && prompt.Contains("`workspace_create`", StringComparison.Ordinal) && prompt.Contains("`lsp_navigate`", StringComparison.Ordinal),
                "The host's own text is missing.");
        }

        // Each plugin alone adds exactly its own text.
        var texts = new Dictionary<string, string>
        {
            [SpecDialectManifest.Manifest.Id] = "If this project uses a spec graph and the `spec_*` tools are available, you MUST use them (`spec_graph`, `spec_get`, `spec_grep`) to read the affected specs before changing governed behavior, and maintain and validate (`spec_validate`) them in the same change. Projects without specs need no spec workflow; do not create specs unless asked.",
            [BlueprintContract.Manifest.Id] = "`blueprint_check`: you MUST call it to verify tereditor's rendered view after writing or rewriting BLUEPRINT.md.",
            [VisualizeContract.Manifest.Id] = "`visualize`: Mermaid diagrams, hand-written SVG (theme colors via currentColor/var(--fg|--bg|--accent)) or option comparisons instead of ASCII art/tables when clearer. Each call replaces the live view; `visualize_read` returns what it shows and what the user selected; `visualize_clear` removes the view.",
            [A2uiContract.Manifest.Id] = A2uiHost.Guidance,
        };
        foreach (var (id, text) in texts)
        {
            // Blueprint depends on the spec dialect, so it never runs without its item.
            var items = id == BlueprintContract.Manifest.Id ? new[] { texts[SpecDialectManifest.Manifest.Id], text } : [text];
            await Only(id == BlueprintContract.Manifest.Id ? [id, SpecDialectManifest.Manifest.Id] : [id]);
            Require(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList).SequenceEqual(items), $"{id} alone did not contribute exactly its own item.");
            var alone = Prompts(runtime);
            Require(alone.Claude == SystemPrompt.Compose(items, runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section)) && alone.Codex == CodexSystemPrompt.Compose(items, runtime.PromptTexts(CodexManifest.Id, PromptPlacement.Section)),
                $"{id} alone changed the instructions beyond its own item.");
            foreach (var other in texts.Where(other => !items.Contains(other.Value)))
                Require(!alone.Claude.Contains(other.Value, StringComparison.Ordinal), $"{id} alone brought {other.Key}'s text.");
        }

        // All enabled: the old items in the old order, the Code Intelligence text unchanged, after the host's text.
        await Only(Optional);
        var all = Prompts(runtime);
        A2uiCapabilities(all);
        string[] expected = [texts[VisualizeContract.Manifest.Id], texts[A2uiContract.Manifest.Id], texts[SpecDialectManifest.Manifest.Id], texts[BlueprintContract.Manifest.Id]];
        Require(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList).SequenceEqual(expected), "The order hints did not keep the old order.");
        Require(all.Claude.Contains("Prefer available tereditor MCP tools; disabled plugins may hide tools:\n\n- " + string.Join("\n- ", expected) + "\n\nCall `set_title`", StringComparison.Ordinal),
            "The list is not the old wording.");
        // Plugin sections (Blueprint's format path) follow the host's text, which still ends where the Code Intelligence text does.
        var afterCore = all.Claude[(all.Claude.IndexOf("\n" + CorePrompt.Text() + "\n", StringComparison.Ordinal) + CorePrompt.Text().Length + 2)..];
        Require(all.Claude.Contains("\n" + CorePrompt.Text() + "\n", StringComparison.Ordinal) && afterCore.Count(c => c == '\n') > 0 && afterCore.Contains("blueprint-format.md", StringComparison.Ordinal) && !afterCore.Contains("##", StringComparison.Ordinal) && all.Claude == Prompts(runtime).Claude, "The Code Intelligence text moved or is unstable.");

        // The strict Code Intelligence, server-start and delegation rules ride on the feature, in both agents.
        foreach (var prompt in new[] { all.Claude, all.Codex })
            foreach (var rule in new[] { "You MUST use `lsp_navigate`", "ONLY for literals", "MUST run `lsp_diagnostics` with `paths`", "is NOT a substitute", "NEVER fall back silently to grep", "Only a setting the user disabled", "to EVERY `lsp_*` call", "the brief MUST contain", "The `lsp_*` tools start the language server a file needs and wait for it up to 60 s", "NEVER treat that as \"no results\"", "languageServers: [", "\"operation\": \"workspaceSymbols\"", "with the server ids its task needs", "Subagents do NOT receive this text", "macOS uses a different terminal renderer", "{\"operation\": \"references\", \"query\": ", "zero-based", "misses implementations, overloads, partial classes", "NEVER abandon LSP because of a malformed call", "its final report MUST state how many `lsp_navigate` and `lsp_diagnostics` calls", "reject a report with none", "NEVER push unless the user asks", "NEVER bypass or disable commit signing" })
                Require(prompt.Contains(rule, StringComparison.Ordinal), $"The instructions lack the rule \"{rule}\".");
        Require(CorePrompt.LanguageServices.Length < 3_600, "The Code Intelligence text outgrew its budget: " + CorePrompt.LanguageServices.Length);
        Require(!bare.Claude.Contains("context_search", StringComparison.Ordinal) && !all.Claude.Contains("You MUST call `context_search` first", StringComparison.Ordinal), "Air Context rules appear without the plugin.");

        // Without a workspace no server is named and the catalog is never listed; `lsp_status servers` is.
        Require(Listed(all.Claude).Length == 0 && Listed(all.Codex).Length == 0 && all.Claude.Contains("`lsp_status {\"operation\": \"servers\"}` lists them", StringComparison.Ordinal),
            "The workspace-independent text lists servers.");
        Require(!all.Claude.Contains("DISABLED by the user", StringComparison.Ordinal) && all.Claude.Contains("\"operation\": \"retry\", \"server\": \"<id>\", \"workspace\"", StringComparison.Ordinal), "The server list or the call example is wrong.");
        await ProjectTexts(directory, state, runtime);
        Instructions(directory, state, runtime);
        await state.ChangeAsync([HostStateChange.Setting("language-server:csharp", "{\"disabled\":true}")]);
        Require(Prompts(runtime).Claude == all.Claude, "A retired per-server disabled flag still changes the server list.");
        await state.ChangeAsync([HostStateChange.Setting("language-server:csharp", "{}")]);

        // Language services off: no LSP guidance, and no trace of the tools.
        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "false")]);
        foreach (var prompt in new[] { Prompts(runtime).Claude, Prompts(runtime).Codex })
            Require(!prompt.Contains("lsp_", StringComparison.Ordinal) && !prompt.Contains("language.toml", StringComparison.Ordinal) && !prompt.Contains("LSP", StringComparison.Ordinal),
                "With language services off the instructions advertise them.");
        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "true")]);
        Require(Prompts(runtime).Claude == all.Claude, "Turning language services back on did not restore the text.");

        // The files are rewritten from the current set for the next terminal.
        var previous = Environment.GetEnvironmentVariable("TEREDITOR_STATE_DIR");
        Environment.SetEnvironmentVariable("TEREDITOR_STATE_DIR", Path.Combine(directory, "files"));
        try
        {
            SystemPrompt.Write(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList), runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section));
            Require(File.ReadAllText(SystemPrompt.FilePath()) == all.Claude, "The Claude file is not the composed text.");
            await Only();
            SystemPrompt.Write(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList), runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section));
            Require(File.ReadAllText(SystemPrompt.FilePath()) == bare.Claude, "Disabling the plugins left a stale Claude file.");
        }
        finally { Environment.SetEnvironmentVariable("TEREDITOR_STATE_DIR", previous); }
        Console.WriteLine("PASS prompt contributions: disabled plugins leave no trace, each adds only its own text, old wording and order kept, language services gate their guidance, files follow the current set, Code Intelligence names each project's languages");
    }

    /// <summary>
    /// The project's <c>.tereditor/instructions.toml</c> disable-list: every section has a stable id and starts on, a listed id
    /// leaves its section out of both agents' text, unknown ids are kept and ignored, the file round-trips and is validated,
    /// a broken file disables nothing and refuses changes, and every change is broadcast.
    /// </summary>
    private static void Instructions(string directory, HostStateStore state, PluginRuntime runtime)
    {
        var project = Path.Combine(directory, "instructions-project");
        Directory.CreateDirectory(project);
        var root = state.InstructionsRoot(project);
        var file = ProjectInstructionsFile.PathOf(root);
        string Claude() => SystemPrompt.Compose(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList, project), runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section, project));
        string Codex() => CodexSystemPrompt.Compose(runtime.PromptTexts(CodexManifest.Id, PromptPlacement.ToolList, project), runtime.PromptTexts(CodexManifest.Id, PromptPlacement.Section, project));
        var full = (Claude: Claude(), Codex: Codex());
        var visualize = "plugin." + VisualizeContract.Manifest.Id + ".visualize";
        var formatSection = "plugin." + BlueprintContract.Manifest.Id + ".blueprint-format";
        string[] ids =
        [
            visualize, "plugin." + A2uiContract.Manifest.Id + ".a2ui", "plugin." + SpecDialectManifest.Manifest.Id + ".spec-tools", "plugin." + BlueprintContract.Manifest.Id + ".blueprint-check",
            "core.terminal-title", "core.pull-requests", "core.workspaces", "core.workspace-emigrate", "core.parallel-tasks", "core.workspace-cleanup", "core.push-and-signing", "core.warm-workspaces", "core.checkout", "core.code-intelligence", formatSection,
        ];
        var listed = runtime.InstructionSections(ClaudeCodeContract.Id, project);
        Require(listed.Sections.Select(section => section.Id).SequenceEqual(ids), "The sections are not the expected ids in composition order: " + string.Join(", ", listed.Sections.Select(section => section.Id)));
        Require(listed.Sections.Single(section => section.Id == "core.checkout").Text.StartsWith("This session runs in ", StringComparison.Ordinal), "A session must be told whether it runs in the Default checkout or a worktree workspace.");
        Require(listed.Sections.All(section => section.Enabled && section.Title.Length > 0 && section.Description.Length > 0 && section.Text.Length > 0) && listed.Path == file && !File.Exists(file),
            "Without a file every section is on, titled and described.");
        Require(listed.Sections.All(section => full.Claude.Contains(section.Text.TrimEnd('\n'), StringComparison.Ordinal)), "A listed section's preview is not the text sessions get.");

        var changes = new List<string>();
        void Changed(string changedRoot) { lock (changes) changes.Add(changedRoot); }
        state.InstructionsChanged += Changed;
        try
        {
            state.SetInstructionSection(project, "core.workspaces", false);
            state.SetInstructionSection(project, visualize, false);
            Require(File.ReadAllText(file).Contains("\"core.workspaces\"", StringComparison.Ordinal) && File.ReadAllText(file).Contains("version = 1", StringComparison.Ordinal),
                "Turning sections off did not write the disable-list.");
            foreach (var prompt in new[] { Claude(), Codex() })
                Require(!prompt.Contains("`workspace_create`", StringComparison.Ordinal) && !prompt.Contains("`visualize`:", StringComparison.Ordinal) && prompt.Contains("`set_title`", StringComparison.Ordinal),
                    "A disabled section is still composed, or another one went missing.");
            Require(runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section).Any(text => text.Contains("`workspace_create`", StringComparison.Ordinal)),
                "The workspace-independent text follows one project's choices.");
            Require(changes.Count == 2 && changes.All(item => item == root), "Each change was not broadcast once with the project root.");

            // Unknown ids (a plugin that is off or gone) stay in the file and are ignored; other keys survive a rewrite.
            File.WriteAllText(file, "version = 1\ndisabled = [\"core.workspaces\", \"plugin.gone.thing\"]\nnote = \"kept\"\n");
            listed = runtime.InstructionSections(CodexManifest.Id, project);
            Require(listed.UnknownDisabled.SequenceEqual(["plugin.gone.thing"]) && listed.Sections.Single(section => section.Id == visualize).Enabled && !listed.Sections.Single(section => section.Id == "core.workspaces").Enabled,
                "An edit on disk was not read, or the unknown id was not reported.");
            Require(changes.Count == 3, "A change found on disk was not broadcast.");
            state.SetInstructionSection(project, "core.workspaces", true);
            Require(ProjectInstructionsFile.Read(root).Disabled.SequenceEqual(["plugin.gone.thing"]) && File.ReadAllText(file).Contains("note = \"kept\"", StringComparison.Ordinal),
                "Saving dropped an unknown id or another key.");
            Require(Claude() == full.Claude && Codex() == full.Codex, "With only unknown ids listed the text is not the full text.");

            // A broken file turns nothing off and is never overwritten.
            File.WriteAllText(file, "version = 1\ndisabled = [\"core.workspaces\"");
            Require(Claude() == full.Claude && runtime.InstructionSections(ClaudeCodeContract.Id, project).Diagnostics.Count == 1, "A broken file changed the text or went unreported.");
            try { state.SetInstructionSection(project, visualize, false); throw new InvalidOperationException("A broken file was overwritten."); }
            catch (ArgumentException) { }
            Require(File.ReadAllText(file) == "version = 1\ndisabled = [\"core.workspaces\"", "A refused change touched the file.");
        }
        finally { state.InstructionsChanged -= Changed; File.Delete(file); }

        // A project can turn the Blueprint format path off; the file stays, the prompt line goes.
        state.SetInstructionSection(project, formatSection, false);
        foreach (var prompt in new[] { Claude(), Codex() })
            Require(!prompt.Contains("blueprint-format.md", StringComparison.Ordinal) && prompt.Contains("`blueprint_check`", StringComparison.Ordinal), "A turned-off format section is still composed.");
        state.SetInstructionSection(project, formatSection, true);
        Require(Claude() == full.Claude && full.Claude.Contains("blueprint-format.md", StringComparison.Ordinal) && Codex() == full.Codex, "Turning the format section back on did not restore it.");
        File.Delete(file);

        // Round trip and validation.
        var parsed = ProjectInstructionsFile.Parse(ProjectInstructionsFile.Render(["core.b", "plugin.x.y", "core.a", "core.a"]), "f", "s");
        Require(parsed.Disabled.SequenceEqual(["core.a", "core.b", "plugin.x.y"]) && parsed.Diagnostics.Count == 0 && parsed.Writable, "The file does not round-trip.");
        Require(ProjectInstructionsFile.Parse(ProjectInstructionsFile.Render([]), "f", "s") is { Disabled.Count: 0, Diagnostics.Count: 0 }, "An empty list does not round-trip.");
        Require(ProjectInstructionsFile.Parse("version = 2\ndisabled = [\"core.a\"]\n", "f", "s") is { Disabled.Count: 0, Diagnostics.Count: 1 }, "Another version was used.");
        Require(ProjectInstructionsFile.Parse("version = 1\ndisabled = \"core.a\"\n", "f", "s") is { Disabled.Count: 0, Diagnostics.Count: 1 }, "A non-array list was used.");
        Require(ProjectInstructionsFile.Parse("version = 1\ndisabled = [\"Not An Id\", 3, \"core.ok\"]\n", "f", "s") is { Disabled: ["core.ok"], Diagnostics.Count: 2, Writable: false },
            "Malformed entries were used, or the file would be rewritten without them.");
        Require(!ProjectInstructionsFile.ValidId("core.") && !ProjectInstructionsFile.ValidId("other.a") && ProjectInstructionsFile.ValidId("plugin.air-context.tool-guidance"), "Identifier validation is wrong.");
        Console.WriteLine("PASS instruction sections: stable ids on by default, project disable-list honored by Claude and Codex, unknown ids kept and ignored, round-trip, validation, broadcast");
    }

    /// <summary>The server ids the text lists as the project's, in order.</summary>
    private static string[] Listed(string text) =>
        [.. text.Split('\n').Where(line => line.StartsWith("- `", StringComparison.Ordinal) && line.Contains("` (", StringComparison.Ordinal) && line.EndsWith(" files", StringComparison.Ordinal) || line.EndsWith(" file", StringComparison.Ordinal))
            .Select(line => line[3..line.IndexOf('`', 3)])];

    /// <summary>
    /// The Code Intelligence text for a workspace names only that project's servers, ranked by file count, with examples
    /// on its own symbols; the first session never waits for the census and gets the workspace-independent text.
    /// </summary>
    private static async Task ProjectTexts(string directory, HostStateStore state, PluginRuntime runtime)
    {
        string Project(string name, params (string Path, string Text)[] files)
        {
            var root = Path.Combine(directory, "projects", name);
            foreach (var (path, text) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
                File.WriteAllText(Path.Combine(root, path), text);
            }
            return root;
        }
        string Section(string workspace) => runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section, workspace)[CorePrompt.Fixed.Count + 1];

        var csharp = Project("csharp",
            ("src/Market/OrderBook.cs", "namespace Market;\n\npublic sealed partial class OrderBook\n{\n    public void Match(Order order)\n    {\n    }\n}\n"),
            ("src/Market/OrderBook.Pricing.cs", "namespace Market;\n\npublic sealed partial class OrderBook\n{\n    internal decimal Spread() => 0;\n}\n"),
            ("src/Market/Order.cs", "namespace Market;\n\npublic sealed record Order(decimal Price);\n"),
            ("src/Program.cs", "System.Console.WriteLine();\n"),
            ("README.md", "# Market\n"));
        var typescript = Project("typescript",
            ("src/cart.ts", "export class ShoppingCart {\n  private items: string[] = [];\n\n  addItem(item: string): void {\n    this.items.push(item);\n  }\n}\n"),
            ("src/cart.view.ts", "import { ShoppingCart } from './cart';\nexport const view = new ShoppingCart();\n"),
            ("src/index.ts", "export * from './cart';\n"),
            ("styles/cart.css", ".cart { color: red; }\n"),
            ("styles/base.css", "body { margin: 0; }\n"));
        var c = Project("c",
            ("src/parser.c", "#include \"parser.h\"\n\nint parse_config(const char *path)\n{\n    return path != 0;\n}\n"),
            ("src/parser.h", "int parse_config(const char *path);\n"),
            ("src/main.c", "int main(void) { return 0; }\n"));

        foreach (var workspace in new[] { csharp, typescript, c })
        {
            // Launch never waits: before the census there is no profile and the text is the generic one for this path.
            // The one read that starts the census is the one Section makes: its first read is answered from memory before the census can finish, so the text cannot race it.
            var first = Section(workspace);
            Require(Listed(first).Length == 0 && first.Contains(workspace, StringComparison.Ordinal) && first.Contains("\"query\": \"TypeName\"", StringComparison.Ordinal),
                "Before the census the text is not the generic one: " + first);
            await state.ProjectLanguagesPending(workspace);
        }

        var cs = Section(csharp);
        Require(Listed(cs).SequenceEqual(["csharp"]), "A C#-only project lists other servers: " + string.Join(", ", Listed(cs)));
        Require(cs.Contains("- `csharp` (C#: .cs", StringComparison.Ordinal) && cs.Contains("\"operation\": \"references\", \"query\": \"OrderBook\"", StringComparison.Ordinal) &&
            cs.Contains("\"operation\": \"symbolBody\", \"path\": \"src/Market/OrderBook.cs\", \"query\": \"Match\"", StringComparison.Ordinal) && cs.Contains("languageServers: [\"csharp\"]", StringComparison.Ordinal),
            "The C# project's examples do not use its symbols: " + cs);

        var ts = Section(typescript);
        Require(Listed(ts).SequenceEqual(["typescript", "css"]), "A TypeScript and CSS project lists: " + string.Join(", ", Listed(ts)));
        Require(ts.Contains("Examples in this project (JavaScript / TypeScript)", StringComparison.Ordinal) && ts.Contains("\"query\": \"ShoppingCart\"", StringComparison.Ordinal) &&
            ts.Contains("\"path\": \"src/cart.ts\", \"query\": \"addItem\"", StringComparison.Ordinal), "The TypeScript project's examples do not use its symbols: " + ts);

        var clang = Section(c);
        Require(Listed(clang).SequenceEqual(["clangd"]) && clang.Contains("\"query\": \"parse_config\"", StringComparison.Ordinal), "A C project is not clangd with its own function: " + clang);

        // The full catalog is never emitted, for a project or without one.
        foreach (var text in new[] { cs, ts, clang, Section(Path.Combine(directory, "projects", "missing")) })
            Require(Listed(text).Length <= ProjectLanguageProfile.Shown && LanguageServers.Catalog.Count(server => text.Contains("`" + server.Id + "` (", StringComparison.Ordinal)) <= ProjectLanguageProfile.Shown,
                "The text lists the server catalog.");

        // The agents' files: Claude appends a per-workspace file, Codex's launch text is composed for the workspace.
        var previous = Environment.GetEnvironmentVariable("TEREDITOR_STATE_DIR");
        Environment.SetEnvironmentVariable("TEREDITOR_STATE_DIR", Path.Combine(directory, "project-files"));
        try
        {
            var file = SystemPrompt.WriteFor(csharp, runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.ToolList, csharp), runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section, csharp));
            Require(file != SystemPrompt.FilePath() && File.ReadAllText(file).Contains("\"query\": \"OrderBook\"", StringComparison.Ordinal), "Claude's session file is not the workspace's text.");
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(CodexSystemPrompt.Json(runtime.PromptTexts(CodexManifest.Id, PromptPlacement.ToolList, c), runtime.PromptTexts(CodexManifest.Id, PromptPlacement.Section, c)))!;
            Require(json.Contains("- `clangd` (", StringComparison.Ordinal), "Codex's launch text is not the workspace's.");
        }
        finally { Environment.SetEnvironmentVariable("TEREDITOR_STATE_DIR", previous); }
    }
}