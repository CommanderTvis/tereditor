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
            Events = SettleScripts(id, CodeModeOutput.Events(text)),
            Output = Cut(text, out var cut),
            OutputTruncated = cut
        });
        if (cut) fullText[id] = text; else fullText.Remove(id);
    }
}