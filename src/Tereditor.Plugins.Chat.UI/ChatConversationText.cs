using System.Text;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The whole conversation as plain Markdown, for "Copy Whole Conversation": speaker headings, replies as their Markdown source, tool
/// calls with input and output, every block in a fence long enough to hold any backticks inside it. It reads items, not rows, so what
/// is virtualized off screen or folded is in it; images are a placeholder.
/// </summary>
internal static class ChatConversationText
{
    /// <summary>Whether an item belongs in the copy. Requests and results are not conversation; a queued message has not been said yet.</summary>
    internal static bool Included(ChatItem item) => item switch
    {
        ChatUserItem user => !user.Queued,
        ChatAssistantItem or ChatToolItem => true,
        ChatThinkingItem thinking => !string.IsNullOrWhiteSpace(thinking.Text),
        ChatNoticeItem notice => !string.IsNullOrWhiteSpace(notice.Text) || !string.IsNullOrWhiteSpace(notice.Detail),
        _ => false
    };

    /// <summary>Tool calls whose output the wire cut and that the host must be asked for.</summary>
    internal static IReadOnlyList<ChatToolItem> NeedingFull(IEnumerable<ChatItem> items, Func<string, string?> full) =>
        [.. items.OfType<ChatToolItem>().Where(tool => tool.OutputTruncated && full(tool.Id) is null)];

    /// <summary>
    /// The conversation text. <paramref name="full"/> gives a tool's whole output where it is known; an output still cut says so in the text.
    /// Long conversations are built in slices that hand the thread back, so a caller on the UI thread stays responsive.
    /// </summary>
    internal static async Task<string> FormatAsync(IEnumerable<ChatItem> items, Func<string, string?> full, CancellationToken cancel = default)
    {
        var ordered = items.Where(Included).OrderBy(item => item.Seq).ToList();
        var builder = new StringBuilder();
        for (var i = 0; i < ordered.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            Append(builder, ordered[i], full);
            if (i % 200 == 199) await Task.Yield();
        }
        return builder.ToString().TrimEnd() + "\n";
    }

    private static void Append(StringBuilder builder, ChatItem item, Func<string, string?> full)
    {
        var nested = item.ParentId is null ? "" : " (subagent)";
        switch (item)
        {
            case ChatUserItem user:
                Heading(builder, "## You" + nested);
                if (user.Text.Length > 0) builder.Append(user.Text.TrimEnd()).Append("\n\n");
                foreach (var attachment in user.Attachments ?? [])
                    builder.Append(attachment.Kind == "image" || attachment.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true ? "[image]" : $"[attachment: {attachment.Name}]").Append("\n\n");
                break;
            case ChatAssistantItem reply:
                Heading(builder, "## Assistant" + nested);
                builder.Append(reply.Text.TrimEnd()).Append("\n\n");
                break;
            case ChatThinkingItem thinking:
                Heading(builder, "### Thinking" + nested);
                Fence(builder, thinking.Text.Trim(), "");
                break;
            case ChatToolItem tool:
                Heading(builder, $"### Tool: {tool.Name}{nested}");
                var input = ToolCards.InText(tool);
                if (input.Length > 0)
                {
                    builder.Append("Input:\n\n");
                    Fence(builder, input.TrimEnd(), tool.Name is "Bash" or "PowerShell" ? "bash" : input.TrimStart() is ['{' or '[', ..] ? "json" : "");
                }
                var output = full(tool.Id) ?? tool.Output;
                if (!string.IsNullOrEmpty(output))
                {
                    builder.Append(tool.State == ChatToolState.Failed ? "Output (failed):\n\n" : "Output:\n\n");
                    Fence(builder, output.TrimEnd(), "");
                    if (tool.OutputTruncated && full(tool.Id) is null) builder.Append("[output cut: the rest could not be loaded]\n\n");
                }
                break;
            case ChatNoticeItem notice:
                Heading(builder, "### Notice" + nested);
                builder.Append(string.Join("\n\n", new[] { notice.Text, notice.Detail ?? "" }.Where(part => part.Trim().Length > 0).Select(part => part.TrimEnd()))).Append("\n\n");
                if (notice.Servers.Count > 0) builder.AppendJoin('\n', notice.Servers.Select(server => "- " + server.Name + ": " + server.State)).Append("\n\n");
                break;
        }
    }

    private static void Heading(StringBuilder builder, string text) => builder.Append(text).Append("\n\n");

    /// <summary>A fenced block whose fence is one backtick longer than the longest run inside, and at least three.</summary>
    internal static void Fence(StringBuilder builder, string text, string language)
    {
        var longest = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '`') continue;
            var run = 1;
            while (i + 1 < text.Length && text[i + 1] == '`') { run++; i++; }
            longest = Math.Max(longest, run);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        builder.Append(fence).Append(language).Append('\n').Append(text).Append('\n').Append(fence).Append("\n\n");
    }
}