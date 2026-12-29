using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Tereditor.Plugins.Chat;

/// <summary>What a holder of chat data keeps: entries and estimated bytes, of which tool payloads. Counts only, never content.</summary>
internal struct ChatMemoryTally
{
    public long Holders, Entries, Bytes, ToolBytes;

    /// <summary>Estimated bytes of one string; 0 for none.</summary>
    internal static long Text(string? text) => text is null ? 0 : 26 + text.Length * 2L;

    // A parsed document keeps the UTF-8 text and about 12 B per token; the text alone is the estimate.
    private static long Json(JsonElement? element) =>
        element is { ValueKind: not JsonValueKind.Undefined } value ? JsonMarshal.GetRawUtf8Value(value).Length : 0;

    private static long Output(ChatScriptOutput? output) => output is null ? 0 :
        Text(output.Logs) + Text(output.Value) + Text(output.Error) + Text(output.Stack) + Text(output.Notes);

    /// <summary>Adds one transcript item. Indexed loops: a sample must not allocate per item.</summary>
    internal void Add(ChatItem item)
    {
        const int Object = 120;
        long bytes = Object, tool = 0;
        switch (item)
        {
            case ChatUserItem user:
                bytes += Text(user.Text);
                for (var index = 0; index < (user.Attachments?.Count ?? 0); index++) bytes += Attachment(user.Attachments![index]);
                break;
            case ChatAssistantItem assistant: bytes += Text(assistant.Text) + Text(assistant.A2ui); break;
            case ChatThinkingItem thinking: bytes += Text(thinking.Text); break;
            case ChatNoticeItem notice: bytes += Text(notice.Text) + Text(notice.Detail); break;
            case ChatToolItem call:
                tool = Json(call.Input) + Text(call.Output) + Text(call.Summary) + Text(call.TaskSummary) + Text(call.TaskResult) + Text(call.A2ui) + Output(call.Script);
                for (var index = 0; index < (call.Events?.Count ?? 0); index++) tool += Object + Text(call.Events![index].Text) + Output(call.Events[index].Output);
                for (var index = 0; index < (call.WorkflowAgents?.Count ?? 0); index++) tool += Object + Text(call.WorkflowAgents![index].Result) + Text(call.WorkflowAgents[index].Activity);
                break;
            case ChatPermissionItem permission:
                tool = Json(permission.Input) + Json(permission.Suggestions);
                for (var index = 0; index < permission.Diffs.Count; index++) tool += Text(permission.Diffs[index].OldText) + Text(permission.Diffs[index].NewText);
                break;
        }
        Entries++;
        Bytes += bytes + tool;
        ToolBytes += tool;
    }

    internal static long Attachment(ChatAttachment attachment) => 80 + Text(attachment.Quote) + (attachment.Data?.Length ?? 0);
}

/// <summary>Something that keeps chat data for as long as it lives.</summary>
internal interface IChatMemory
{
    void Measure(ref ChatMemoryTally tally);
}

/// <summary>
/// The live holders of chat data, for the instrumented build's memory log (Tereditor.UI's MemoryLog). Weak: registering keeps nothing
/// alive, so a holder is listed while something else holds it (which is
/// what a leak looks like), and after that only until the GC collects it. <see cref="Views"/>
/// and <see cref="Composers"/> are measured on the UI thread, which owns their collections; <see cref="Sessions"/> from any thread,
/// under their own locks.
/// </summary>
internal static class ChatMemory
{
    internal static readonly ConditionalWeakTable<IChatMemory, object?> Views = [], Composers = [], Sessions = [];

    internal static ChatMemoryTally Measure(ConditionalWeakTable<IChatMemory, object?> holders)
    {
        var tally = new ChatMemoryTally();
        foreach (var (holder, _) in holders)
        {
            tally.Holders++;
            holder.Measure(ref tally);
        }
        return tally;
    }
}