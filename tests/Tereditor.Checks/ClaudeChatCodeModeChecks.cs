using System.Text.Json;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.ClaudeCode.Host.Chat;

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
        Require(late.Script is { Dispatched: true, Settled: true, Error: "Error: sleep was cancelled" } && late.Script.SettledIn is { } deliverer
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
}