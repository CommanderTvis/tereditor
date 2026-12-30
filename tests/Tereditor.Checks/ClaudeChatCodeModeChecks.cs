using System.Text.Json;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode.Host.Chat;
using Tereditor.Plugins.UI.Kit.Editor;

namespace Tereditor.Checks;

/// <summary>
/// Claude Code's code mode in chat (the REPL and Poll tools), folded from a stream-json fixture. Code mode does not start in a cloud
/// session, so the fixture's tool_result texts are rebuilt from the Claude Code 2.1.348 bundle's own strings: <c>&lt;repl-output eval="N"&gt;</c>
/// with <c>&lt;log&gt;</c>, <c>&lt;result&gt;</c> and <c>&lt;error&gt;</c> children, the receipt <c>(dispatched #N)</c>, and Poll's
/// <c>&lt;event nonce kind at&gt;</c> elements closed by <c>&lt;/event nonce="…"&gt;</c>.
/// </summary>
internal static class ClaudeChatCodeModeChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-mode", "session.jsonl");

    /// <summary>The fixture folded as the live chat folds it, every item at the end.</summary>
    internal static IReadOnlyList<ChatItem> Folded()
    {
        var folder = new ChatFolder();
        foreach (var line in File.ReadLines(FixturePath))
            if (line.Length > 0)
            {
                using var document = JsonDocument.Parse(line);
                folder.Apply(document.RootElement.Clone());
            }
        return folder.Items;
    }

    internal static void Run()
    {
        var items = Folded();
        ChatToolItem Tool(string id) => items.OfType<ChatToolItem>().Single(item => item.Id == id);

        var json = Tool("toolu_repl_json");
        Require(json is { Display: ChatToolDisplay.Script, State: ChatToolState.Done, Script: { Eval: 1, Logs: "found 2\nfirst src/a.cs", ValueIsJson: true, Error: null } }
            && json.Script.Value == "{\n  \"count\": 2,\n  \"sample\": [\n    \"src/a.cs\",\n    \"src/b.cs\"\n  ]\n}" && json.Summary == "Count the C# sources",
            $"A REPL result reads into logs and an indented JSON value (got {JsonSerializer.Serialize(json.Script?.Value)}).");

        var error = Tool("toolu_repl_error");
        Require(error is { State: ChatToolState.Failed, Script: { Error: "TypeError: Cannot read properties of undefined (reading 'split')", Value: null } }
            && error.Script.Stack == "    at repl-tool-code.js:2:11\n    at async run (repl-tool-code.js:1:1)", $"A thrown error keeps its message and its stack apart (got {error.Script?.Error} / {error.Script?.Stack}).");

        var cut = Tool("toolu_repl_cut");
        Require(cut.Script is { ValueIsJson: false, Tools: ["Bash"] } && cut.Script.Value == "<html><head><title>A &amp; B</title> ... [4000 chars elided] ... </html>",
            $"Escapes are undone once (an escaped escape stays one), the cut marker stays as text, and the tools line is read (got {cut.Script?.Value}).");
        Require(cut.Summary == "// Show the page head", "Without a description the summary is the first code line.");

        var dispatched = Tool("toolu_repl_bg");
        Require(dispatched.Script is { Dispatched: true, Settled: true, Eval: 4, Value: "built", Logs: "0", SettledIn: "toolu_poll" },
            "A dispatched script's card takes the result its Poll delivered, and names the Poll that brought it.");

        var poll = Tool("toolu_poll");
        Require(poll is { Display: ChatToolDisplay.Wait, Events.Count: 5 }, $"The Poll reads five parts (got {poll.Events?.Count}).");
        var events = poll.Events!;
        Require(events[0] is { Kind: "note", Label: "" } && events[0].Text!.StartsWith("One or more messages", StringComparison.Ordinal), "The system line is a plain note without its tags.");
        Require(events[1] is { Kind: "repl-eval", Label: "script #4 finished", Eval: 4, CallId: "toolu_repl_bg", Output.Value: "built" }, "The script's result names its dispatching call.");
        Require(events[2] is { Kind: "repl-status", Text: "#6 still running (12s)" } && events[3] is { Kind: "task-notification", Label: "task finished", Text: "Background tests passed" },
            "A status line and a task notification read plainly.");
        Require(events[4] is { Kind: "user-message", Label: "user message", FromUser: true, Text: "Also check the README" }, "A user's message in a Poll is marked as the user's.");

        var late = Tool("toolu_repl_late");
        Require(late.Script is { Dispatched: true, Settled: true, Error: "Error: sleep was stopped" } && late.Script.SettledIn is { } deliverer
            && items.OfType<ChatToolItem>().Single(item => item.Id == deliverer) is { Display: ChatToolDisplay.Wait, Name: "Events", Events: [{ Kind: "repl-eval", CallId: "toolu_repl_late" }] },
            "A result delivered between turns is a quiet events row that settles its card.");
        Require(!items.OfType<ChatUserItem>().Any(), "No code mode text becomes a prompt row.");

        // Lenient reading: attributes in any order, no nonce, unknown children and stray text kept as notes, unstructured text as the value.
        Require(CodeModeOutput.Script("plain words", false) is { Value: "plain words", Error: null } && CodeModeOutput.Script("REPL: the person stopped this code while it was running.", true) is { Error: "REPL: the person stopped this code while it was running." },
            "Text without the wrapper is the value, or the error of a failed call.");
        Require(CodeModeOutput.Script("<repl-output>\n<log>a &lt; b</log>\n<refused>Bash: denied</refused>\nlate line\n</repl-output>", false) is { Logs: "a < b", Value: null } wrapped && wrapped.Notes!.Contains("denied", StringComparison.Ordinal) && wrapped.Notes.Contains("late line", StringComparison.Ordinal),
            "An unknown child and loose text are kept as notes.");
        Require(CodeModeOutput.Events("<event kind=\"repl-eval\" eval=\"9\"><result>[1,2]</result></event>") is [{ Eval: 9, Output: { ValueIsJson: true } }], "An event without a nonce closes at the plain tag.");
        Require(CodeModeOutput.Events("") is [] && CodeModeOutput.Events("nothing new") is [{ Kind: "note", Text: "nothing new" }], "A Poll with no events keeps its words.");
        Require(CodeModeOutput.DisplayOf("Bash") == ChatToolDisplay.Card && CodeModeOutput.DisplayOf("Workflow") == ChatToolDisplay.Card, "Other tools keep their cards.");
    }

    // A script that logs and returns more than the wire takes: the item holds the start of each part and how many lines it has, the host
    // gives each part whole when asked, and the whole output it reads them from is held packed.
    internal static void LargeParts()
    {
        var folder = new ChatFolder();
        var logs = string.Join("\n", Enumerable.Range(0, 60_000).Select(i => "log line " + i));
        var value = string.Join("\n", Enumerable.Range(0, 20_000).Select(i => "value line " + i));
        void Apply(object line)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(line));
            folder.Apply(document.RootElement.Clone());
        }
        void Call(string id, string name) => Apply(new { type = "assistant", message = new { id = "m-" + id, content = new object[] { new { type = "tool_use", id, name, input = new { code = "x()" } } } } });
        void Result(string id, string text) => Apply(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = id, content = text } } } });
        ChatToolItem Tool(string id) => folder.Items.OfType<ChatToolItem>().Single(item => item.Id == id);

        Call("direct", "REPL");
        Result("direct", $"<repl-output eval=\"1\"><log>{logs}</log><result>{value}</result></repl-output>");
        var direct = Tool("direct").Script!;
        Require(direct.Logs!.Length == ChatContract.OutputLimit && direct.LogsLines == 60_000 && direct.Value!.Length == ChatContract.OutputLimit && direct.ValueLines == 20_000,
            $"A long log and value are cut and say how long they are ({direct.Logs.Length}, {direct.LogsLines}, {direct.Value!.Length}, {direct.ValueLines}).");
        Require(folder.ScriptPart("direct", ChatContract.LogsPart, null) == logs && folder.ScriptPart("direct", ChatContract.ValuePart, null) == value, "The host gives each part whole.");

        // A dispatched script's result comes with a wait: both rows find the parts there.
        Call("sent", "REPL");
        Result("sent", "(dispatched #2)");
        Call("wait", "Poll");
        Result("wait", $"<event nonce=\"n\" kind=\"repl-eval\" eval=\"2\"><log>{logs}</log><result>ok</result></event nonce=\"n\">");
        Require(Tool("sent").Script is { Settled: true, LogsLines: 60_000, Value: "ok", ValueLines: null } && Tool("wait").Events is [{ Output.LogsLines: 60_000 }], "Both rows of a dispatched script hold the start of its log.");
        Require(folder.ScriptPart("sent", ChatContract.LogsPart, null) == logs && folder.ScriptPart("wait", ChatContract.LogsPart, 2) == logs, "Both rows give the log whole.");

        // An ordinary output after them leaves one plain text at most: the earlier ones are packed and still come back unchanged.
        Call("read", "Read");
        Result("read", new string('r', 20_000));
        var characters = 2 * (logs.Length + value.Length) + 20_000;
        Require(folder.FullText("direct")!.Contains(value, StringComparison.Ordinal) && folder.FullText("read")!.Length == 20_000 && folder.FullTextBytes < characters / 2,
            $"Whole outputs are held packed: {folder.FullTextBytes} bytes for {characters} characters.");
    }

    /// <summary>The rows these items draw, headless: script cards and wait rows read well, fit a narrow pane, and their text is searchable and copied.</summary>
    internal static void Layout()
    {
        var items = Folded();
        ChatToolItem Tool(string id) => items.OfType<ChatToolItem>().Single(item => item.Id == id);
        ChatRowLayout Build(ChatItem item, bool open, double width = 600) => ChatRowLayout.Build(new ChatRow(item, 0, 1, open, null), width, true);

        var json = Tool("toolu_repl_json");
        Require(ToolCards.Header(json) is { Name: "Count the C# sources", Secondary: "#1 \u00B7 timeout 2m 00s" } && ToolCards.Secondary(json) == "Returned 7 lines, logged 2 lines"
            && ToolCards.StatusOf(json) == ToolCards.Dot.Success && ToolCards.Rows(json) == (false, false), $"A script card's title is its description; the line says what it returned (got {ToolCards.Header(json)} / {ToolCards.Secondary(json)}).");
        Require(ToolCards.Header(Tool("toolu_repl_cut")) is { Name: "// Show the page head", Secondary: "#3" }, "Without a description the first code line is the title, and no timeout shows when none was set.");
        var error = Tool("toolu_repl_error");
        Require(ToolCards.Secondary(error) == "Failed: TypeError: Cannot read properties of undefined (reading 'split')" && ToolCards.StatusOf(error) == ToolCards.Dot.Failure, "A failed script says why, with a red dot.");
        var background = Tool("toolu_repl_bg");
        Require(ToolCards.Secondary(background) == "Finished later. Returned built, logged 1 line" && ToolCards.StatusOf(background) == ToolCards.Dot.Success, $"A settled dispatched script reads as finished (got {ToolCards.Secondary(background)}).");
        var running = background with { Script = new ChatScriptOutput { Eval = 4, Dispatched = true } };
        Require(ToolCards.Secondary(running) == "Running in the background as #4" && ToolCards.StatusOf(running) == ToolCards.Dot.Progress, "A dispatched script keeps the progress dot until its result comes.");

        using (var closed = Build(json, false))
        using (var open = Build(json, true))
        {
            var text = open.SelectableText();
            Require(open.Height > closed.Height + 80 && text.Contains("filenames.slice(0, 2)", StringComparison.Ordinal) && text.Contains("first src/a.cs", StringComparison.Ordinal) && text.Contains("\"sample\": [", StringComparison.Ordinal),
                "An open script card shows its code, its logs and its indented JSON, all as searchable text.");
            var copies = open.OwnHits.Where(hit => hit.Kind == ChatHitKind.CopyCode).Select(hit => hit.Arg).ToList();
            Require(copies.Contains(ToolCards.ScriptCode(json)) && copies.Contains(json.Script!.Value) && copies.Contains(json.Script.Logs), "The code, the logs and the result each have a copy button that copies them whole.");
            Require(!closed.SelectableText().Contains("filenames.slice", StringComparison.Ordinal), "A closed card keeps its code folded away.");
        }
        using (var open = Build(error, true))
            Require(open.SelectableText().Contains("at async run (repl-tool-code.js:1:1)", StringComparison.Ordinal), "An error shows its short stack.");
        var deep = error with { Script = error.Script! with { Stack = string.Join("\n", Enumerable.Range(0, 9).Select(i => "    at frame" + i)) } };
        using (var open = Build(deep, true))
            Require(open.SelectableText().Contains("6 more stack lines", StringComparison.Ordinal) && !open.SelectableText().Contains("frame8", StringComparison.Ordinal), "A long stack is folded after three lines.");
        // A part the wire cut names its real length, and its button and link fetch it.
        var partial = json with { Script = json.Script! with { Logs = string.Join("\n", Enumerable.Range(0, 900).Select(i => "l" + i)), LogsLines = 5000, Value = "short", ValueIsJson = false } };
        using (var open = Build(partial, true))
            Require(open.OwnHits.Any(hit => hit is { Kind: ChatHitKind.CopyPart, Arg: "logs" }) && open.OwnHits.Any(hit => hit is { Kind: ChatHitKind.OpenText, Arg: "logs" })
                && ToolCards.Secondary(partial)!.Contains("logged 5000 lines", StringComparison.Ordinal),
                $"A cut log says its whole length and fetches the rest (got {ToolCards.Secondary(partial)}).");
        using (var open = Build(Tool("toolu_repl_cut"), true))
            Require(open.SelectableText().Contains("<title>A &amp; B</title> ... [4000 chars elided] ...", StringComparison.Ordinal) && open.SelectableText().Contains("1 tool call: Bash", StringComparison.Ordinal),
                "Decoded text and the cut marker show plainly, with the tools line.");
        using (var open = Build(background, true))
            Require(open.OwnHits.Any(hit => hit.Kind == ChatHitKind.Jump && hit.Arg == "toolu_poll"), "A settled card links to the wait that brought its result.");
        var longCode = json with { Input = JsonSerializer.SerializeToElement(new { code = string.Join("\n", Enumerable.Range(0, 500).Select(i => "step" + i + "()")), description = "Many steps" }) };
        using (var open = Build(longCode, true))
            Require(open.OwnHits.Any(hit => hit.Kind == ChatHitKind.OpenText && hit.Arg == "in") && !open.SelectableText().Contains("step499()", StringComparison.Ordinal), "A very long script shows its head and opens in full.");

        var poll = Tool("toolu_poll");
        Require(ToolCards.WaitLine(poll) == "Script #4 finished, status, task finished, user message" && ToolCards.WaitLine(poll with { State = ChatToolState.Running, Events = null }) == "Waiting for events\u2026"
            && ToolCards.WaitLine(poll with { Events = [] }) == "No new events", $"A wait row says what came, or that it waits (got {ToolCards.WaitLine(poll)}).");
        using (var closed = Build(poll, false))
        using (var open = Build(poll, true))
        {
            Require(closed.Height < 34 && !closed.OwnHits.Any(hit => hit.Kind == ChatHitKind.CopyCode), $"A closed wait row is one quiet line ({closed.Height}).");
            var text = open.SelectableText();
            Require(text.Contains("You: Also check the README", StringComparison.Ordinal) && text.Contains("Background tests passed", StringComparison.Ordinal) && text.Contains("#6 still running", StringComparison.Ordinal),
                "An open wait row lists its events, the user's message labeled as theirs.");
            Require(open.OwnHits.Any(hit => hit.Kind == ChatHitKind.Jump && hit.Arg == "toolu_repl_bg"), "A script's result links to the card that dispatched it.");
        }
        foreach (var width in new[] { 220.0, 320.0 })
            foreach (var item in new[] { json, error, background, poll, longCode })
            {
                using var narrow = Build(item, true, width);
                Require(narrow.OwnHits.All(hit => hit.Bounds.Right <= width + 0.5 && hit.Bounds.Left >= -0.5), $"{item.Id} keeps its targets inside a {width} pixel pane.");
            }

        // Highlighting is worked out off the UI thread; the editor's grammar colors the script and the JSON.
        var runs = SyntaxRuns.Of(ToolCards.ScriptCode(json), "x.js");
        Require(runs.Any(run => run.Role == "keyword") && runs.Any(run => run.Role == "string"), "The script is highlighted as JavaScript.");
        Require(SyntaxRuns.Of(json.Script!.Value!, "x.json").Any(run => run.Role == "string"), "The result is highlighted as JSON.");
        Require(ChatSyntax.Runs(ToolCards.ScriptCode(json), "js") is null || ChatSyntax.Has(ToolCards.ScriptCode(json), "js"), "The first ask for runs returns at once.");
        Require(SpinWait.SpinUntil(() => ChatSyntax.Has(ToolCards.ScriptCode(json), "js"), 30_000), "The runs arrive from the thread pool.");

        // Every other tool draws as before.
        Require(ToolCards.Header(new ChatToolItem("b", 1, "Bash", JsonSerializer.SerializeToElement(new { command = "ls", description = "List" }), ChatToolState.Done)) is { Name: "Bash", Secondary: "List" }, "An ordinary card is unchanged.");
    }
}