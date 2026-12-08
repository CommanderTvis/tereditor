using System.Text.Json;

using Avalonia;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Checks;

/// <summary>"Copy Whole Conversation": the text it builds (order, speakers, tool calls, fences, images, thinking, cut outputs) and where the menu offers it.</summary>
internal static class ChatCopyChecks
{
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Actions(bool offers) : IChatRowActions
    {
        public void Activate(ChatRow row, ChatHitKind kind, string? arg = null) { }
        public bool CanCopyConversation => offers;
    }

    // The product formats on the thread pool (ChatView.Copy.cs); so does this check. Blocking on the UI thread's context instead
    // would hang the gate: the formatter's yield posts back to a dispatcher that nothing pumps while this thread waits.
    private static string Format(IEnumerable<ChatItem> items, Func<string, string?> full) =>
        Task.Run(() => ChatConversationText.FormatAsync(items, full)).GetAwaiter().GetResult();

    internal static void Run()
    {
        var input = JsonDocument.Parse("""{"command":"echo ```hi```"}""").RootElement.Clone();
        var other = JsonDocument.Parse("""{"file_path":"a.cs"}""").RootElement.Clone();
        var items = new List<ChatItem>
        {
            // Out of order on purpose: the copy follows Seq.
            new ChatToolItem("t2", 5, "Read", other, ChatToolState.Done) { Output = "cut" + "x", OutputTruncated = true },
            new ChatAssistantItem("a1", 3, "Here is `code`:\n\n```cs\nvar x = 1;\n```\n"),
            new ChatUserItem("u1", 1, "Look at this") { Attachments = [new ChatAttachment("shot.png", "/tmp/shot.png") { Kind = "image" }, new ChatAttachment("n.txt", "/tmp/n.txt")] },
            new ChatThinkingItem("k1", 2, "I should run it."),
            new ChatToolItem("t1", 4, "Bash", input, ChatToolState.Done) { Output = "hi\n````\nfour ticks" },
            new ChatThinkingItem("k2", 6, "  "),
            new ChatUserItem("q1", 7, "queued later") { Queued = true },
            new ChatToolItem("t3", 8, "Bash", input, ChatToolState.Done) { ParentId = "t0", Output = "inner" },
            new ChatNoticeItem("n1", 9, ChatNoticeLevel.Info, "This agent continues the conversation but does not show the earlier messages."),
            new ChatResultItem("r1", 10, false),
        };
        var text = Format(items, id => id == "t2" ? "the whole output" : null);
        var order = new[] { "## You", "Look at this", "[image]", "[attachment: n.txt]", "### Thinking", "I should run it.", "## Assistant", "### Tool: Bash", "echo ```hi```", "four ticks", "### Tool: Read", "the whole output", "### Tool: Bash (subagent)", "### Notice", "does not show the earlier messages" };
        var at = -1;
        foreach (var part in order)
        {
            var next = text.IndexOf(part, at + 1, StringComparison.Ordinal);
            Require(next > at, $"'{part}' is missing or out of order in:\n{text}");
            at = next;
        }
        Require(!text.Contains("queued later") && !text.Contains("cutx") && text.Split("### Thinking").Length == 2, "A queued message, a cut output with the whole one known, and an empty thinking block stay out.");
        Require(text.Contains("Here is `code`:\n\n```cs\nvar x = 1;\n```"), "A reply is copied as its Markdown source.");
        Require(text.Contains("````bash\necho ```hi```\n````") && text.Contains("`````\nhi\n````\nfour ticks\n`````"), "A fence is longer than any run of backticks inside it.");
        var cut = Format(items, _ => null);
        Require(cut.Contains("cutx") && cut.Contains("[output cut"), "An output still cut says so instead of passing as whole.");
        Require(ChatConversationText.NeedingFull(items, _ => null).Select(tool => tool.Id).SequenceEqual(["t2"]) && ChatConversationText.NeedingFull(items, id => "x").Count == 0, "Only a cut output without its whole text needs a fetch.");

        // A long conversation is built in slices that yield, and is still whole and in order.
        var many = Enumerable.Range(0, 5000).Select(n => (ChatItem)new ChatAssistantItem("m" + n, n, "reply " + n)).ToList();
        var big = Format(many, _ => null);
        Require(big.Contains("reply 0") && big.Contains("reply 4999") && big.IndexOf("reply 4999", StringComparison.Ordinal) > big.IndexOf("reply 10\n", StringComparison.Ordinal), "A long conversation is whole and in order.");
    }

    internal static void Menu()
    {
        var transcript = new ChatTranscript();
        transcript.Apply(new ChatItemPush("w", "c", new ChatUserItem("u1", 1, "hello")));
        transcript.Apply(new ChatItemPush("w", "c", new ChatAssistantItem("a1", 2, "world")));
        var offering = new ChatList(transcript, new Actions(true));
        var plain = new ChatList(transcript, new Actions(false));
        foreach (var list in new[] { offering, plain }) { list.Width = 600; list.Height = 400; list.Measure(new Size(600, 400)); list.Arrange(new Rect(0, 0, 600, 400)); }
        static string[] Labels(ChatList list, Point point) => [.. list.MenuItemsAt(point).Select(item => item.Header?.ToString() ?? "")];
        Require(Labels(offering, new Point(20, 10)).SequenceEqual(["Copy", "Copy Whole Conversation"]), "Over a message the menu has Copy, then Copy Whole Conversation: " + string.Join(",", Labels(offering, new Point(20, 10))));
        Require(Labels(offering, new Point(20, 390)).SequenceEqual(["Copy Whole Conversation"]), "On empty space below the messages the menu still has Copy Whole Conversation.");
        Require(Labels(plain, new Point(20, 390)).Length == 0, "A list whose owner does not offer it (a subagent's dialog) has no such item.");
        var empty = new ChatList(new ChatTranscript(), new Actions(true));
        Require(empty.MenuItemsAt(new Point(1, 1)).Count == 0, "An empty conversation has nothing to copy.");
    }
}