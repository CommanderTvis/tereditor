namespace Tereditor.Plugins.ClaudeCode.Host.Chat;

/// <summary>
/// Code mode's two tools: a REPL call's result read into script parts, and the events a Poll (or a delivery between turns) brings. A script
/// still running when its call returned gave a receipt "(dispatched #N)"; its result arrives later as a <c>repl-eval</c> event with the same
/// number, which settles the card that dispatched it and names that card on the event.
/// </summary>
internal sealed partial class ChatFolder
{
    // The REPL call that dispatched each script number, and results that came before their receipt (a replayed transcript out of order).
    private readonly Dictionary<int, string> scriptCalls = [];
    private readonly Dictionary<int, (ChatScriptOutput Output, string Deliverer)> lateScripts = [];

    // The chat draws a part's first lines and fetches the rest (ScriptPart), so an item never holds a megabyte of log.
    private static ChatScriptOutput CutParts(ChatScriptOutput output)
    {
        var logs = Cut(output.Logs ?? "", out var cutLogs);
        var value = Cut(output.Value ?? "", out var cutValue);
        return output with
        {
            Logs = output.Logs is null ? null : logs,
            LogsLines = cutLogs ? Lines(output.Logs!) : null,
            Value = output.Value is null ? null : value,
            ValueLines = cutValue ? Lines(output.Value!) : null,
            Error = output.Error is null ? null : Cut(output.Error, out _),
            Stack = output.Stack is null ? null : Cut(output.Stack, out _),
            Notes = output.Notes is null ? null : Cut(output.Notes, out _)
        };
    }

    private static IReadOnlyList<ChatScriptEvent> CutParts(IReadOnlyList<ChatScriptEvent> events) =>
        [.. events.Select(item => item with { Text = item.Text is null ? null : Cut(item.Text, out _), Output = item.Output is null ? null : CutParts(item.Output) })];

    private static int Lines(string text) => text.AsSpan(0, text.Length - 1).Count('\n') + 1;

    /// <summary>A script's whole logs or value, read again from the row's own output, or from the row that delivered a dispatched script's result.</summary>
    internal string? ScriptPart(string id, string part, int? eval)
    {
        if (items.GetValueOrDefault(id) is not ChatToolItem tool) return null;
        var source = tool.Script is { Settled: true, SettledIn: { } deliverer } && items.GetValueOrDefault(deliverer) is ChatToolItem delivered ? delivered : tool;
        if ((FullText(source.Id) ?? source.Output) is not { } text) return null;
        var output = source.Display == ChatToolDisplay.Wait
            ? CodeModeOutput.Events(text).FirstOrDefault(item => item.Output is not null && item.Eval == (eval ?? tool.Script?.Eval))?.Output
            : CodeModeOutput.Script(text, source.State == ChatToolState.Failed);
        return part switch { ChatContract.LogsPart => output?.Logs, ChatContract.ValuePart => output?.Value, _ => null };
    }

    private ChatScriptOutput ScriptResult(string callId, ChatScriptOutput output)
    {
        if (!output.Dispatched || output.Eval is not { } eval) return output;
        scriptCalls[eval] = callId;
        if (items.GetValueOrDefault(callId) is ChatToolItem { Script.Settled: true } known) return known.Script!;
        if (lateScripts.Remove(eval, out var late)) return Settled(late.Output, output, eval, late.Deliverer);
        return output;
    }

    private static ChatScriptOutput Settled(ChatScriptOutput result, ChatScriptOutput? receipt, int eval, string deliverer) =>
        result with { Eval = eval, Dispatched = true, Settled = true, SettledIn = deliverer, Tools = result.Tools ?? receipt?.Tools, Notes = result.Notes ?? receipt?.Notes };

    private IReadOnlyList<ChatScriptEvent> SettleScripts(string deliverer, IReadOnlyList<ChatScriptEvent> events)
    {
        var linked = new List<ChatScriptEvent>(events.Count);
        foreach (var item in events)
        {
            if (item.Kind != "repl-eval" || item.Eval is not { } eval || item.Output is not { } output) { linked.Add(item); continue; }
            if (scriptCalls.TryGetValue(eval, out var callId) && items.GetValueOrDefault(callId) is ChatToolItem call)
            {
                Put(call with { Script = Settled(output, call.Script, eval, deliverer) });
                linked.Add(item with { CallId = callId });
            }
            else
            {
                lateScripts[eval] = (output, deliverer);
                linked.Add(item);
            }
        }
        return linked;
    }

    // Script events the CLI delivered as a message (a result that landed after the turn ended) are a quiet events row, never a prompt.
    private void PutScriptEvents(string id, string text)
    {
        var existing = items.GetValueOrDefault(id);
        Put(new ChatToolItem(id, existing?.Seq ?? Next(), "Events", ClaudeJson.EmptyObject(), ChatToolState.Done)
        {
            Display = ChatToolDisplay.Wait,
            Events = SettleScripts(id, CutParts(CodeModeOutput.Events(text))),
            Output = Cut(text, out var cut),
            OutputTruncated = cut
        });
        if (cut) fullText.Set(id, text); else fullText.Remove(id);
    }
}