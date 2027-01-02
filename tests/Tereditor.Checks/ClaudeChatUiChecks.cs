using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Docking;
using Tereditor.UI.Plugins;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

/// <summary>The Claude Code chat view against a scripted client: bounded realization, streaming, nesting, permissions, chips, menus and the mode switch.</summary>
internal static partial class ClaudeChatUiChecks
{
    private static readonly ChatAgent TestAgent = Tereditor.Plugins.ClaudeCode.UI.Chat.ClaudeChat.Agent(() => Task.FromResult(Tereditor.Plugins.ClaudeCode.UI.PermissionModeSource.Current));

    private const string Workspace = "ws", Chat = "chat-1";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeChat : IChatClient
    {
        public List<ChatPush> Snapshot { get; } = [];
        public Action<ChatPush>? Handler { get; private set; }
        public List<ChatAnswerParams> Answers { get; } = [];
        public List<ChatRewindParams> Rewinds { get; } = [];
        public List<ChatAnswerQuestionParams> QuestionAnswers { get; } = [];
        public bool FailQueue { get; set; }

        /// <summary>The host answers a removal without pushing a removal (the message was already taken up).</summary>
        public bool TakenQueue { get; set; }
        public List<string> Calls { get; } = [];
        public List<string> Sends { get; } = [];
        public List<ChatSendParams> SendParams { get; } = [];
        public List<string> DraftWrites { get; } = [];
        public List<(string Method, string Value)> Sets { get; } = [];
        /// <summary>What the fake host's debug log holds.</summary>
        public List<ChatDebugEntry> Debug { get; } = [];
        public List<(string Option, string Value)> OptionSets { get; } = [];
        public TaskCompletionSource<ChatHeader>? ModelGate { get; set; }
        public ChatHeader Header { get; set; } = new(ChatStatus.Idle);
        public int Subscriptions { get; private set; }
        public Exception? OpenFailure { get; set; }
        /// <summary>The files each root lists, by root; null lists the default three for every root.</summary>
        public Dictionary<string, string[]>? RootFiles { get; set; }
        public ChatRewindPreview RewindPreview { get; set; } = new(true) { FilesChanged = ["/w/a.cs", "/w/b.cs"], Insertions = 3, Deletions = 1 };

        public IDisposable Subscribe(ChatKey key, Action<ChatPush> handler)
        {
            Handler = handler;
            Subscriptions++;
            foreach (var push in Snapshot) handler(push);
            return new Release(() => Handler = null);
        }

        private sealed class Release(Action action) : IDisposable { public void Dispose() => action(); }

        public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default)
        {
            // This fake host does not share drafts: it answers like a host without the method. The writes are kept apart from Calls.
            if (parameters is ChatSetDraftParams draft)
            {
                DraftWrites.Add(draft.Text);
                await Task.Yield();
                throw new PluginCallException(PluginCallError.Unknown, "The claude-code plugin registered no handler for chatSetDraft.");
            }
            // File lookups arrive from pool threads, several at once.
            lock (Calls) Calls.Add(method.Name);
            if (parameters is ChatSendParams sending) { Sends.Add(sending.Text); SendParams.Add(sending); }
            await Task.Yield();
            if (OpenFailure is not null && method.Name == ChatContract.Open.Name) throw OpenFailure;
            object? result = parameters switch
            {
                ChatOpenParams => Header,
                ChatSetParams { Value: var value } when method.Name == ChatContract.SetModel.Name =>
                    ModelGate is { } gate ? await gate.Task : Header with { Model = value },
                ChatSetParams plain => Plain(method.Name, plain),
                ChatSetOptionParams option => SetOption(option),
                ChatPathParams { Prefix: var prefix } => PathHost(prefix),
                ChatFilesParams { WorkspaceId: var root, Query: var query } => new ChatFileList([.. (RootFiles?.GetValueOrDefault(root) ?? ["src/Alpha.cs", "src/Beta.cs", "README.md"]).Where(path => path.Contains(query, StringComparison.OrdinalIgnoreCase))]),
                ChatAnswerParams answer => Answered(answer),
                ChatAnswerQuestionParams asked => Asked(asked),
                ChatQueuedParams now when method.Name == ChatContract.SendQueuedNow.Name => SentNow(now),
                ChatQueuedParams queued => Queued(queued, null),
                ChatEditQueuedParams edited => Queued(new ChatQueuedParams(edited.WorkspaceId, edited.ChatId, edited.ItemId), edited.Text),
                ChatRewindParams rewind when method.Name == ChatContract.Rewind.Name => Rewound(rewind),
                ChatRewindParams when method.Name == ChatContract.RewindPreview.Name => RewindPreview,
                ChatSessionsParams => new ChatSessionList([new ChatSessionInfo("s1", "Fix the parser", "today"), new ChatSessionInfo("s2", "Write docs", "yesterday")]),
                ChatSendParams => new Ack(),
                ChatKey when method.Name == ChatContract.DebugLog.Name => new ChatDebugLogResult([.. Debug]),
                ChatKey => new Ack(),
                ChatDetailParams => new ChatDetail("full output"),
                _ => new Ack()
            };
            return (TResult)result!;
        }

        /// <summary>What the fake host lists per directory text; a directory it does not know is empty, and a null listing fails the call.</summary>
        public Dictionary<string, ChatPathEntry[]> Directories { get; } = [];
        public List<string> PathCalls { get; } = [];

        private ChatPathList PathHost(string prefix)
        {
            PathCalls.Add(prefix);
            var cut = prefix.LastIndexOf('/') + 1;
            var name = prefix[cut..];
            return new([.. (Directories.GetValueOrDefault(prefix[..cut]) ?? []).Where(entry => entry.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))]);
        }

        private Ack Asked(ChatAnswerQuestionParams asked)
        {
            QuestionAnswers.Add(asked);
            var item = Snapshot.OfType<ChatItemPush>().Select(push => push.Item).OfType<ChatQuestionItem>().Last(question => question.RequestId == asked.RequestId);
            Dispatcher.UIThread.Post(() => Handler?.Invoke(new ChatItemPush(Workspace, Chat, item with
            {
                Decision = asked.Cancelled == true ? ChatPermissionDecision.Denied : ChatPermissionDecision.Allowed,
                Answers = asked.Answers
            })));
            return new Ack();
        }

        public List<string> SentNowIds { get; } = [];

        private Ack SentNow(ChatQueuedParams now) { SentNowIds.Add(now.ItemId); return new Ack(); }

        private Ack Queued(ChatQueuedParams queued, string? replacement)
        {
            if (FailQueue) throw new PluginCallException(PluginCallError.Failed, "cancelled:false");
            if (TakenQueue) return new Ack();
            Dispatcher.UIThread.Post(() =>
            {
                Handler?.Invoke(new ChatRemovePush(Workspace, Chat, queued.ItemId));
                if (replacement is not null) Handler?.Invoke(Item(new ChatUserItem(queued.ItemId + "-edited", 99, replacement) { Queued = true }));
            });
            return new Ack();
        }

        private ChatHeader SetOption(ChatSetOptionParams option) { OptionSets.Add((option.OptionId, option.Value)); return Header; }

        private ChatHeader Plain(string method, ChatSetParams set) { Sets.Add((method, set.Value)); return Header; }

        private Ack Rewound(ChatRewindParams rewind) { Rewinds.Add(rewind); return new Ack(); }

        private Ack Answered(ChatAnswerParams answer)
        {
            Answers.Add(answer);
            var item = Snapshot.OfType<ChatItemPush>().Select(push => push.Item).OfType<ChatPermissionItem>().Last(permission => permission.RequestId == answer.RequestId);
            Dispatcher.UIThread.Post(() => Handler?.Invoke(new ChatItemPush(Workspace, Chat, item with { Decision = answer.Allow ? ChatPermissionDecision.Allowed : ChatPermissionDecision.Denied })));
            return new Ack();
        }

        public void Push(ChatPush push) { Snapshot.Add(push); Handler?.Invoke(push); }
    }

    private static ChatItemPush Item(ChatItem item) => new(Workspace, Chat, item);

    private static ChatItem Sample(int index) => (index % 5) switch
    {
        0 => new ChatUserItem("i" + index, index, $"Question {index}: please explain how item {index} behaves when the window is resized"),
        1 => new ChatAssistantItem("i" + index, index, $"Answer {index}\n\nSome **bold** text and `code` for item {index}.\n\n```cs\nvar value = {index};\n```"),
        2 => new ChatThinkingItem("i" + index, index, "Thinking about it for a while. " + new string('x', 200)),
        3 => new ChatToolItem("i" + index, index, "Bash", JsonSerializer.SerializeToElement(new { command = "echo " + index }), ChatToolState.Done) { Summary = "echo " + index, Output = "line\nline\nline" },
        _ => new ChatNoticeItem("i" + index, index, ChatNoticeLevel.Info, "Interrupted") { Category = ChatNoticeKinds.Interrupt }
    };

    // The resume offer of a session open in another process: a close cross after Start fresh, the same size as the chat notice's,
    // hides it for that view without answering, and a different owner brings it back. A plain offer has no cross.
    internal static void ResumeOfferDismiss()
    {
        var backend = new FileDropChecks.RecordingTerminal();
        using var terminal = new TerminalView(_ => backend, new(Path.GetTempPath(), "offer-probe", "", "offer-client"));
        var window = new Window { Content = terminal, Width = 900, Height = 300 };
        window.Show(); Frame(window);
        try
        {
            var answers = 0;
            const string owner = "is open in pid 8432 (started 24 minutes ago), which tereditor did not start.";
            var row = terminal.FindControl<Control>("TerminalResumeOffer")!;
            var holder = terminal.FindControl<ContentControl>("TerminalResumeOfferDismiss")!;
            var cross = (Button)holder.Content!;
            var fresh = terminal.FindControl<Button>("TerminalResumeOfferFresh")!;
            terminal.ShowResumeOffer("Claude session 1aec5204 was running here.", () => answers++, () => answers++, key: null); Frame(window);
            Require(row.IsVisible && !holder.IsEffectivelyVisible, "A plain offer waiting for an answer has no close cross.");
            terminal.ShowResumeOffer("Claude session 1aec5204 " + owner, null, () => answers++, key: "s|" + owner); Frame(window);
            Require(row.IsVisible && holder.IsEffectivelyVisible && ToolTip.GetTip(cross) as string == "Dismiss", "A session open elsewhere shows a Dismiss cross.");
            var reference = Ui.IconButton("close", "Dismiss", () => { });
            Require(cross.Bounds.Width == reference.Width && cross.Bounds.Height == reference.Height, $"The cross is the app's icon button size ({cross.Bounds.Size}).");
            var at = cross.TranslatePoint(default, row)!.Value;
            var freshAt = fresh.TranslatePoint(default, row)!.Value;
            Require(at.X >= freshAt.X + fresh.Bounds.Width && Math.Abs(at.X + cross.Bounds.Width - (row.Bounds.Width - 8)) < 0.5, $"The cross follows Start fresh at the right edge (x {at.X}, row {row.Bounds.Width}).");
            Require(Math.Abs(at.Y + cross.Bounds.Height / 2 - row.Bounds.Height / 2) <= 1, "The cross is centered in the row (the row border is 1px).");
            cross.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window);
            Require(!row.IsVisible && answers == 0, "Dismissing hides the row and answers nothing.");
            terminal.ShowResumeOffer("Claude session 1aec5204 " + owner, null, () => answers++, key: "s|" + owner); Frame(window);
            Require(!row.IsVisible, "The same state keeps it dismissed.");
            terminal.ShowResumeOffer("Claude session 1aec5204 is open in pid 9001.", null, () => answers++, key: "s|pid 9001"); Frame(window);
            Require(row.IsVisible && holder.IsEffectivelyVisible, "A different owner brings it back.");
            terminal.ShowResumeOffer(null, null, null); Frame(window);
            terminal.ShowResumeOffer("Claude session 1aec5204 is open in pid 9001.", null, () => answers++, key: "s|pid 9001"); Frame(window);
            Require(row.IsVisible, "A withdrawn and renewed offer shows again.");
        }
        finally { window.Close(); }
    }

    private static void Frame(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }

    // The pixel in the area that is farthest from its top-left pixel (the text's own colour at its core), as the frame holds it.
    // Antialiased edges blend with the wash under them, so full strength is equal within a few levels; a dimmed glyph is tens of levels off.
    private static bool Near(uint a, uint b) => Enumerable.Range(0, 3).All(channel => Math.Abs((int)((a >> (channel * 8)) & 0xFF) - (int)((b >> (channel * 8)) & 0xFF)) <= 6);

    private static uint Extreme(Window window, Rect area)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var (left, top) = ((int)area.Left, (int)area.Top);
        uint At(int x, int y) => (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address + y * buffer.RowBytes + x * 4);
        var background = At(left, top);
        static int Distance(uint a, uint b) => Enumerable.Range(0, 3).Sum(channel => Math.Abs((int)((a >> (channel * 8)) & 0xFF) - (int)((b >> (channel * 8)) & 0xFF)));
        var best = background;
        for (var y = top; y < top + (int)area.Height; y++)
            for (var x = left; x < left + (int)area.Width; x++)
                if (Distance(At(x, y), background) > Distance(best, background)) best = At(x, y);
        return best;
    }

    private static void Press(ChatView view, string name) =>
        view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static ChatItem Sample2() => new ChatPermissionItem("perm3", 9, "req-3", "Bash", JsonSerializer.SerializeToElement(new { command = "ls" }));

    private static void Await(Task task) => E2eWorkspace.Until(() => task.IsCompleted);

    private static string ChipText(Control root, string name) =>
        string.Join(" ", root.GetVisualDescendants().OfType<Control>().First(control => control.Name == name).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));

    // One gate case runs the three parts in turn; CI times them apart (Linux, headless): the first about 6 minutes, the second under 2, the third about 13.
    internal static void Run()
    {
        RunSurfaces();
        RunComposer();
        RunTranscript();
    }

    // Each check's time goes to the log, so a slow one is named in the CI output.
    private static void T(string name, Action check)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        check();
        Console.WriteLine($"TIMING {name} {watch.ElapsedMilliseconds} ms");
    }

    internal static void RunSurfaces()
    {
        T(nameof(Placeholders), Placeholders);
        T(nameof(GlyphAlignment), GlyphAlignment);
        T(nameof(ToolTitleWidth), ToolTitleWidth);
        T(nameof(ItemKinds), ItemKinds);
        T(nameof(ImageMarkers), ImageMarkers);
        T(nameof(Requests), Requests);
        T(nameof(AcpOffered), AcpOffered);
        T(nameof(AcpCopilot), AcpCopilot);
        T(nameof(Pickers), Pickers);
        T(nameof(PopupFamily), PopupFamily);
        T(nameof(FableMenu), FableMenu);
        T(nameof(PopupLook), PopupLook);
        T(nameof(ComposerLook), ComposerLook);
        T(nameof(SelectionChip), SelectionChip);
        T(nameof(DocumentSelection), DocumentSelection);
        T(nameof(Grouping), Grouping);
        T(nameof(Bounded), Bounded);
        T(nameof(ClosedViewsCollectable), ClosedViewsCollectable);
        T(nameof(ClosedRunningViewHasNoTimer), ClosedRunningViewHasNoTimer);
        T(nameof(ClosedChatForgetsLocalState), ClosedChatForgetsLocalState);
        T(nameof(StreamingStable), StreamingStable);
        T(nameof(Composer), Composer);
        T(nameof(PageZoomSteps), PageZoomSteps);
        T(nameof(ResizeDrag), ResizeDrag);
        T(nameof(ChatZoom), ChatZoom);
        T(nameof(ChatZoomOnePass), ChatZoomOnePass);
        T(nameof(BottomPinned), BottomPinned);
        T(nameof(ScrollbarClearOfRows), ScrollbarClearOfRows);
        T(nameof(QuestionStable), QuestionStable);
        T(nameof(PastConversations), PastConversations);
        T(nameof(SessionsPopupStable), SessionsPopupStable);
        T(nameof(CommandMenu), CommandMenu);
        T(nameof(HoverAffordance), HoverAffordance);
        T(nameof(UserMarkdown), UserMarkdown);
        T(nameof(InlineStylesCompose), InlineStylesCompose);
        T(nameof(ThinkingMarkdown), ThinkingMarkdown);
        T(nameof(UserBubbleDrawsText), UserBubbleDrawsText);
        T(nameof(QueuedMessageHasNoBubble), QueuedMessageHasNoBubble);
        T(nameof(SelectedThoughtRow), SelectedThoughtRow);
        T(nameof(SelectionFrameInsets), SelectionFrameInsets);
        T(nameof(WrappedCodeLinkFocus), WrappedCodeLinkFocus);
        T(nameof(TextStartsAlign), TextStartsAlign);
    }

    internal static void RunComposer()
    {
        T(nameof(NarrowChat), NarrowChat);
        T(nameof(AttachmentChipsContained), AttachmentChipsContained);
        T(nameof(StructuredContextChips), StructuredContextChips);
        T(nameof(MentionMenus), MentionMenus);
        T(nameof(PasteImages), PasteImages);
        T(nameof(ImageTokens), ImageTokens);
        T(nameof(ImageHistoryRecall), ImageHistoryRecall);
        T(nameof(PasteCollapse), PasteCollapse);
        T(nameof(PasteAgain), PasteAgain);
        T(nameof(WrappedHistory), WrappedHistory);
        T(nameof(DraftSurvivesHistory), DraftSurvivesHistory);
        T(nameof(DraftWithoutHost), DraftWithoutHost);
        T(nameof(DebugPanel), DebugPanel);
        T(nameof(DebugChip), DebugChip);
        T(nameof(TaskNoticeBounded), TaskNoticeBounded);
        T(nameof(DurationFormat), DurationFormat);
        T(nameof(OnlyRunningChips), OnlyRunningChips);
        T(nameof(StopButtonsStayWithChips), StopButtonsStayWithChips);
        T(nameof(RunningFooter), RunningFooter);
        T(nameof(NarrowComposer), NarrowComposer);
        T(nameof(FooterChipEdges), FooterChipEdges);
        T(nameof(ChipVisibility), ChipVisibility);
        T(nameof(ChipColours), ChipColours);
        T(nameof(ChromeChip), ChromeChip);
        T(nameof(PrimaryContrast), PrimaryContrast);
    }

    internal static void RunTranscript()
    {
        T(nameof(QuestionPreview), QuestionPreview);
        T(nameof(ToolCardsText), ToolCardsText);
        T("CodeModeRows", ClaudeChatCodeModeChecks.Layout);
        T(nameof(WorkflowDisplay), WorkflowDisplay);
        T(nameof(ToolFileLines), ToolFileLines);
        T(nameof(ToolFileNames), ToolFileNames);
        T(nameof(Selection), Selection);
        T(nameof(TextCursors), TextCursors);
        T(nameof(CopiesLinks), CopiesLinks);
        T(nameof(CodeCopyButton), CodeCopyButton);
        T(nameof(SelectionGeometry), SelectionGeometry);
        T(nameof(MarkdownBounded), MarkdownBounded);
        T(nameof(RuntimeOffer), RuntimeOffer);
        T(nameof(FailureDetails), FailureDetails);
        T(nameof(Behaviour), Behaviour);
        T(nameof(CompanionSplit), CompanionSplit);
        T(nameof(PromptInsert), PromptInsert);
        T(nameof(InlineA2ui), InlineA2ui);
    }

    // Without the Visualize plugin a tool result's A2UI shows as plain text. With it, the surface draws inline under the card
    // with live controls; a streamed update patches it (the field keeps its instance, focus and caret); a button press is
    // sent to the idle chat as its own message and the user's draft stays. Turning the plugin off again brings the plain text back.
    private static void InlineA2ui()
    {
        // A chat of its own, so no earlier test's draft is in its composer.
        const string InlineChat = "chat-inline-a2ui";
        const string Catalog = "https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json";
        var payload = string.Join("\n",
            $$$"""{"version":"1.0","createSurface":{"surfaceId":"inline","catalogId":"{{{Catalog}}}"}}""",
            """{"version":"1.0","updateComponents":{"surfaceId":"inline","components":[{"id":"root","component":"Column","children":["name","go"]},{"id":"name","component":"TextField","label":"Name","value":{"@path":"/name"}},{"id":"go","component":"Button","child":"goText","action":{"event":{"name":"pick","context":{"name":{"@path":"/name"}}}}},{"id":"goText","component":"Text","text":"Pick"}]}}""");
        var found = ChatA2ui.FromText("[" + payload.Replace("\n", ",", StringComparison.Ordinal) + "]");
        Require(found == payload, $"Tool text that is only A2UI messages is found, got '{found}'.");
        Require(ChatA2ui.FromText("[1, 2]") is null && ChatA2ui.FromText("{\"version\":\"1.0\",\"rm\":{}}") is null, "Other JSON output is not taken for A2UI.");
        var resource = System.Text.Json.Nodes.JsonNode.Parse($$$"""{"type":"resource","resource":{"uri":"a2ui://x","mimeType":"{{{ChatA2ui.MimeType}}}","text":{{{JsonValue.Create(payload).ToJsonString()}}}}}""");
        Require(ChatA2ui.FromBlock(resource) == payload, "An application/a2ui+json resource block is found.");

        var chat = new FakeChat();
        chat.Snapshot.Add(new ChatItemPush(Workspace, InlineChat, new ChatUserItem("u1", 1, "Show a form")));
        var input = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();
        var tool = new ChatToolItem("t1", 2, "mcp__demo__form", input, ChatToolState.Done) { Output = "form", A2ui = payload };
        chat.Snapshot.Add(new ChatItemPush(Workspace, InlineChat, tool));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, InlineChat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(ChatInlineRenderers.A2ui is null, "No A2UI renderer is registered before the plugin is on.");
            SelectableTextBlock? Plain() => view.GetVisualDescendants().OfType<SelectableTextBlock>().SingleOrDefault(block => block.Classes.Contains("chat-a2ui-plain"));
            var plain = Plain();
            Require(plain is { IsEffectivelyVisible: true } && plain.Text!.Contains("\"createSurface\"", StringComparison.Ordinal),
                $"Without the plugin the payload shows as plain text, got {(plain is null ? "none" : $"visible={plain.IsEffectivelyVisible} '{plain.Text}'")}.");
            Require(!view.GetVisualDescendants().OfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>().Any(), "Without the plugin no A2UI controls are made.");
            var notes = new List<string>();
            using var registration = ChatInlineRenderers.RegisterA2ui(new Tereditor.Plugins.Visualize.UI.A2uiChatRenderer(() => false, new Tereditor.Plugins.Visualize.UI.A2uiDelivery(), notes.Add));
            Frame(window); Frame(window);
            var surface = view.GetVisualDescendants().OfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>().SingleOrDefault();
            Require(surface is { IsEffectivelyVisible: true } && surface.Bounds.Height > 40, "The tool result's surface shows inline.");
            var box = surface!.GetVisualDescendants().OfType<TextBox>().Single();
            box.Focus();
            box.Text = "Ada";
            box.CaretIndex = 2;
            Frame(window);

            // The agent streams another message: the same controls patch.
            chat.Push(new ChatItemPush(Workspace, InlineChat, tool with { A2ui = payload + "\n" + """{"version":"1.0","updateComponents":{"surfaceId":"inline","components":[{"id":"goText","component":"Text","text":"Pick this"}]}}""" }));
            Frame(window); Frame(window);
            Require(ReferenceEquals(view.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(candidate => candidate.Name != "ChatInput" && candidate.FindAncestorOfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>() is not null), box) && box.IsFocused && box.CaretIndex == 2 && box.Text == "Ada",
                "A streamed update keeps the inline field, its focus, caret and text.");

            view.Input.Text = "my draft";
            var button = surface!.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Classes.Contains("a2ui-button"));
            // A real press on the label's words: the row around the surface and the words themselves leave it to the button.
            var clicks = 0;
            button.Click += (_, _) => clicks++;
            A2uiRenderChecks.Press(window, A2uiRenderChecks.Words(button, "Pick this"), touch: false);
            E2eWorkspace.Until(() => chat.Sends.Count == 1, "the inline button press is sent");
            Require(clicks == 1, $"A press on the label fires the inline button once, got {clicks}.");
            Require(chat.Sends[0].StartsWith("[A2UI action \"pick\" on surface inline]", StringComparison.Ordinal) && chat.Sends[0].Contains("\"Ada\"", StringComparison.Ordinal) && chat.SendParams[0].DraftRevision is null,
                $"The idle chat gets the action as its own message, got '{chat.Sends[0]}'.");
            Require(view.Input.Text == "my draft" && notes.Count == 0, $"The user's draft stays in the composer and nothing needs saying, got '{view.Input.Text}' and {notes.Count} notes.");
            view.Input.Text = "";
            A2uiRenderChecks.Press(window, A2uiRenderChecks.Words(button, "Pick this"), touch: true);
            Require(clicks == 2, $"A touch on the label fires the inline button once, got {clicks - 1}.");

            // The plugin turns off: the live surface goes and the plain text comes back.
            registration.Dispose();
            Frame(window); Frame(window);
            Require(ChatInlineRenderers.A2ui is null && Plain() is { IsEffectivelyVisible: true } && !view.GetVisualDescendants().OfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>().Any(),
                "Turning the plugin off shows the payload as plain text again.");
        }
        finally { window.Close(); }
    }

    // A surface button press reaches a mounted chat through its AgentPrompts target: sent as its own message when the
    // chat is idle, or while a turn runs where the host queues prompts; held while a permission request waits or a turn
    // runs on a host that does not queue, and sent once the chat is idle; put in the composer unsent when the chat failed.
    // The user's draft never goes with it.
    internal static void SubmitToChat()
    {
        const string SubmitChat = "chat-a2ui-submit";
        var chat = new FakeChat();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, SubmitChat);
        var window = new Window { Width = 800, Height = 600, Content = view, Background = Ui.Surface };
        var clock = DateTime.UtcNow;
        var delivery = new Tereditor.Plugins.Visualize.UI.A2uiDelivery(() => clock);
        Require(!Tereditor.Plugins.Visualize.UI.A2uiDelivery.Delivers(Workspace, SubmitChat), "A chat that is not mounted is not a target.");
        window.Show();
        try
        {
            Frame(window);
            Require(Tereditor.Plugins.Visualize.UI.A2uiDelivery.Delivers(Workspace, SubmitChat), "A mounted chat is a target.");
            void Header(ChatHeader header) { chat.Push(new ChatHeaderPush(Workspace, SubmitChat, header)); Frame(window); }
            void Press(string text)
            {
                clock += TimeSpan.FromSeconds(10);
                var pressed = delivery.Add(Workspace, SubmitChat, text);
                E2eWorkspace.Until(() => pressed.IsCompleted, "the press is offered");
                Frame(window);
            }
            void Retry()
            {
                clock += TimeSpan.FromSeconds(10);
                var retried = delivery.Retry();
                E2eWorkspace.Until(() => retried.IsCompleted, "held presses are offered again");
                Frame(window);
            }
            Header(new ChatHeader(ChatStatus.Idle));
            view.Input.Text = "my draft";

            // Idle: sent at once, on its own; the draft stays.
            Press("idle");
            Require(chat.Sends.SequenceEqual(["idle"]) && view.Input.Text == "my draft" && delivery.Held(Workspace, SubmitChat) == 0 && delivery.Note(Workspace, SubmitChat) is null,
                $"An idle chat gets the press as its own message and keeps the draft, got sends [{string.Join(", ", chat.Sends)}], draft '{view.Input.Text}'.");

            // A permission request: held, said so, then sent once the chat is idle again.
            Header(new ChatHeader(ChatStatus.AwaitingPermission));
            Press("dialog");
            Require(chat.Sends.Count == 1 && delivery.Held(Workspace, SubmitChat) == 1 && delivery.Note(Workspace, SubmitChat)?.Contains("is asking you something", StringComparison.Ordinal) == true,
                $"A permission request holds the press, got note '{delivery.Note(Workspace, SubmitChat)}'.");
            Header(new ChatHeader(ChatStatus.Idle));
            Retry();
            Require(chat.Sends.SequenceEqual(["idle", "dialog"]) && delivery.Held(Workspace, SubmitChat) == 0, "The held press goes once the chat is idle.");

            // A turn runs: the press goes at once, flagged to be delivered now, held by nothing, with no draft in it.
            Header(new ChatHeader(ChatStatus.Running));
            Press("busy");
            Require(chat.Sends.SequenceEqual(["idle", "dialog", "busy"]) && delivery.Held(Workspace, SubmitChat) == 0 && chat.SendParams[^1].Now && !chat.SendParams[0].Now, "A running turn gets the press at once, as a send-now.");
            Header(new ChatHeader(ChatStatus.Running) { CanSendQueuedNow = true });
            Press("queued");
            Require(chat.Sends.SequenceEqual(["idle", "dialog", "busy", "queued"]) && delivery.Held(Workspace, SubmitChat) == 0 && chat.SendParams[^1].Now, "A host that queues gets it as a send-now too.");

            // A failed chat: nothing is sent; the press waits in the composer after the draft.
            Header(new ChatHeader(ChatStatus.Failed));
            Press("failed");
            Require(chat.Sends.Count == 4 && view.Input.Text == "my draft failed" && delivery.Note(Workspace, SubmitChat)?.Contains("unsent", StringComparison.Ordinal) == true,
                $"A failed chat gets the press in the composer, unsent, got '{view.Input.Text}'.");
            Require(chat.SendParams.All(sent => sent.DraftRevision is null), "No press claims the user's draft.");
            view.Input.Text = "";
            Frame(window);
        }
        finally { window.Close(); }
        Require(!Tereditor.Plugins.Visualize.UI.A2uiDelivery.Delivers(Workspace, SubmitChat), "A closed chat is no longer a target.");
    }

    // A surface action with no waiting tool call joins the chat's draft, unsent, and syncs like typed text; a chat not
    // mounted here takes nothing.
    private static void PromptInsert()
    {
        var chat = new FakeChat();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 800, Height = 600, Content = view, Background = Ui.Surface };
        Require(!ChatPrompts.Insert(Workspace, Chat, "early"), "A chat that is not mounted takes no prompt.");
        window.Show();
        try
        {
            Frame(window);
            view.Input.Text = "Draft";
            Require(ChatPrompts.Insert(Workspace, Chat, "[A2UI action \"go\" on surface s] {}"), "A mounted chat takes the prompt.");
            Require(view.Input.Text == "Draft [A2UI action \"go\" on surface s] {}" && view.Input.CaretIndex == view.Input.Text.Length, $"The action joins the draft after the user's text, got '{view.Input.Text}'.");
            Require(chat.Sends.Count == 0, "Inserting never sends.");
            E2eWorkspace.Until(() => chat.DraftWrites.Any(text => text.Contains("A2UI action", StringComparison.Ordinal)), "the inserted text syncs as the draft");
            // The draft outlives the view; later checks of this chat start from an empty composer.
            view.Input.Text = "";
            Frame(window);
        }
        finally { window.Close(); }
        Require(!ChatPrompts.Insert(Workspace, Chat, "late"), "A closed chat takes no prompt.");
    }

    /// <summary>A chat with a few messages, for checks of what surrounds it.</summary>
    internal static Control PlainChat()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, "Hello")));
        return new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
    }

    // A chat tab's body is a companion host like a terminal's: the chat stays the left column and the pane takes the right one, the close button folds it away and a later open restores the width.
    private static void CompanionSplit()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, "Hello")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var document = new CompanionDocument("claude-code", new Tereditor.Plugins.Api.UI.CompanionHost(Workspace, Chat), view);
        var window = new Window { Width = 1000, Height = 700, Content = document, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            ContentControl Frame_() => document.GetVisualDescendants().OfType<ContentControl>().Single(control => control.Name == "DocumentCompanion");
            Require(document.Name == "PluginMount_claude-code" && !Frame_().IsVisible && document.Companion is null && view.Bounds.Width >= 990, "A chat tab embeds the companion frame, closed, with the chat taking the whole body.");
            var closed = 0;
            document.Companion = new CompanionPane(new TextBlock { Text = "drawing" }, () => { closed++; document.Companion = null; });
            Frame(window); Frame(window);
            var width = Frame_().Bounds.Width;
            Require(Frame_().IsVisible && width > 300 && view.Bounds.Width > 300 && view.Bounds.Width + width < 1005 && view.IsEffectivelyVisible, $"A visualization arriving shows the pane beside the conversation ({width} next to {view.Bounds.Width}).");
            document.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CompanionClose").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window);
            Require(closed == 1 && !Frame_().IsVisible && document.Companion is null && view.Bounds.Width >= 990, "The pane's close button folds it back, leaving the chat the whole body.");
            document.Companion = new CompanionPane(new TextBlock { Text = "drawing" }, () => document.Companion = null);
            Frame(window); Frame(window);
            Require(Frame_().IsVisible && Math.Abs(Frame_().Bounds.Width - width) < 2, "Reopening restores the pane's width.");
            CloseClearsHeaderControls();
        }
        finally { window.Close(); }
    }

    // The frame's × has a row of its own: a content with a right-aligned header control (the teammate pane's "Open as Tab", say) never sits under it.
    private static void CloseClearsHeaderControls()
    {
        var header = new Button { Name = "RightHeaderControl", Content = "Open as Tab", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var pane = new CompanionPane(new Grid { Children = { header } }, () => { });
        var window = new Window { Width = 520, Height = 300, Content = pane };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var close = pane.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CompanionClose");
            var closeBox = new Rect(close.TranslatePoint(default, pane)!.Value, close.Bounds.Size);
            var headerBox = new Rect(header.TranslatePoint(default, pane)!.Value, header.Bounds.Size);
            Require(close.IsEffectivelyVisible && !closeBox.Intersects(headerBox), $"A right-aligned header control does not sit under the frame's × ({closeBox} and {headerBox}).");
            foreach (var button in pane.GetVisualDescendants().OfType<Button>().Where(button => button != close && button.IsEffectivelyVisible))
                Require(!closeBox.Intersects(new Rect(button.TranslatePoint(default, pane)!.Value, button.Bounds.Size)), "No control intersects the companion frame's ×.");
        }
        finally { window.Close(); }
    }

    private static ChatToolItem Tool(string name, object input, ChatToolState state = ChatToolState.Done, string? output = null, string? summary = null) =>
        new("t-" + name, 1, name, JsonSerializer.SerializeToElement(input), state) { Output = output, Summary = summary };

    // Tool cards say what the extension's tool table says: headers, the line under them, dots, thinking labels, the clip rule.
    private static void ToolCardsText()
    {
        static void Is(ChatToolItem tool, string name, string secondary, string? line = null, string? because = null)
        {
            var head = ToolCards.Header(tool);
            Require(head.Name == name && head.Secondary == secondary, $"{because ?? tool.Name} header: expected '{name}' / '{secondary}', got '{head.Name}' / '{head.Secondary}'.");
            Require(ToolCards.Secondary(tool) == line, $"{because ?? tool.Name} line: expected '{line}', got '{ToolCards.Secondary(tool)}'.");
        }
        Is(Tool("Bash", new { command = "ls -la", description = "List files" }), "Bash", "List files");
        Is(Tool("Bash", new { command = "ls -la" }), "Bash", "ls -la", because: "Bash without description");
        Is(Tool("Read", new { file_path = "/a/b/c.cs" }), "Read", "c.cs");
        Is(Tool("Read", new { file_path = "/a/b/c.cs", offset = 10, limit = 11 }), "Read", "c.cs (lines 10-20)");
        Is(Tool("Read", new { file_path = "/a/b/c.cs", offset = 7 }), "Read", "c.cs (from line 7)");
        Is(Tool("Edit", new { file_path = "/a/x.cs", old_string = "", new_string = "a\nb\nc" }), "Edit", "x.cs", "Added 3 lines");
        Is(Tool("Edit", new { file_path = "/a/x.cs", old_string = "a\nb", new_string = "" }), "Edit", "x.cs", "Removed 2 lines");
        Is(Tool("Edit", new { file_path = "/a/x.cs", old_string = "a", new_string = "b\nc" }), "Edit", "x.cs", "Added 2 lines, removed 1 line");
        Is(Tool("Edit", new { file_path = "/a/x.cs", old_string = "a", new_string = "b" }), "Edit", "x.cs", "Modified");
        Is(Tool("Edit", new { file_path = "/a/x.cs", old_string = "a", new_string = "b" }, ChatToolState.Failed), "Edit", "x.cs", "Edit failed");
        Is(Tool("Write", new { file_path = "/a/y.cs", content = "1\n2\n" }, ChatToolState.Running), "Write", "y.cs", "2 lines");
        Is(Tool("Write", new { file_path = "/a/y.cs", content = "1" }), "Write", "y.cs", "Write succeeded");
        Is(Tool("Write", new { file_path = "/a/y.cs", content = "1" }, ChatToolState.Failed), "Write", "y.cs", "Write failed");
        Is(Tool("Glob", new { pattern = "**/*.cs" }, output: "a.cs\nb.cs"), "Glob", "pattern: \"**/*.cs\"", "2\u00A0lines of output");
        Is(Tool("Grep", new { pattern = "foo", path = "src", glob = "*.cs", type = "cs" }, output: ""), "Grep", "\"foo\" (in src, glob: *.cs, type: cs)", "No matches found");
        Is(Tool("Grep", new { pattern = "foo" }, output: "one hit"), "Grep", "\"foo\"", "1\u00A0line of output");
        Is(Tool("Search", new { pattern = "foo" }, ChatToolState.Running), "Search", "pattern: \"foo\"");
        Is(Tool("Skill", new { skill = "/review" }), "review skill", "");
        Is(Tool("TodoWrite", new { todos = Array.Empty<object>() }), "Update Todos", "");
        Is(Tool("WebFetch", new { url = "https://example.com/a" }), "Web Fetch", "https://example.com/a", "Fetched from https://example.com/a");
        Is(Tool("WebSearch", new { query = "avalonia", allowed_domains = new[] { "a.com", "b.com" }, blocked_domains = new[] { "c.com" } }), "Web Search", "avalonia", "Allowed: a.com, b.com \u00B7 Blocked: c.com");
        Is(Tool("NotebookEdit", new { notebook_path = "/n/nb.ipynb", cell_id = "c1", new_source = "x" }), "Edit Notebook Cell", "nb.ipynb:c1", "Success");
        Is(Tool("Artifact", new { file_path = "/p/page.html" }), "Artifact", "/p/page.html");
        Is(Tool("SendUserFile", new { files = new[] { "/a/one.txt", "/a/two.txt" } }), "Sent", "one.txt, two.txt");
        Is(Tool("Agent", new { description = "Find usages", prompt = "Look" }), "Agent:", "Find usages");
        Is(Tool("mcp__slack__post", new { channel = "general", text = "x" }), "Slack [post]", "#general");
        Is(Tool("mcp__web_tools__fetch", new { url = "https://docs.example.com/x/y" }), "Web Tools [fetch]", "docs.example.com");
        Is(Tool("mcp__srv__t", new { text = new string('q', 50) }), "Srv [t]", new string('q', 30) + "\u2026");
        Is(Tool("mcp__srv__t", new { query = new string('q', 50), text = "ignored" }), "Srv [t]", new string('q', 40) + "\u2026");
        Is(Tool("mcp__plugin_tereditor_tereditor__lsp_navigate", new { operation = "references", query = "ChatView", workspace = "/very/long/path" }), "tereditor [LSP navigate]", "references ChatView");
        Is(Tool("mcp__plugin_tereditor_tereditor__lsp_diagnostics", new { paths = new[] { "a.cs", "b.cs" }, workspace = "/w" }), "tereditor [LSP diagnostics]", "a.cs (+1 more)");
        Is(Tool("mcp__tereditor__context_search", new { query = "tool cards" }), "tereditor [Context search]", "tool cards");
        Is(Tool("mcp__plugin:tereditor:tereditor__set_title", new { title = "Fix cards" }), "tereditor [Set title]", "Fix cards");
        Require(!ToolCards.InText(Tool("mcp__plugin_tereditor_tereditor__lsp_navigate", new { query = "x", workspace = "/w" })).Contains("workspace"), "tereditor IN text hides workspace.");
        Is(Tool("mcp__claude-in-chrome__navigate", new { url = "https://a.example/b" }), "Claude in Chrome [Navigate]", "a.example");
        Is(Tool("Mystery", new { a = 1 }, summary: "sum"), "Mystery", "sum");
        Require(ToolCards.InText(Tool("Mystery", new { a = 1 })).Contains("\n") && ToolCards.InText(Tool("Agent", new { prompt = "P" })) == "P" && ToolCards.InText(Tool("Bash", new { command = "c" })) == "c", "IN is pretty JSON, the agent's prompt, or the command.");
        Require(ToolCards.Rows(Tool("Agent", new { })) == (true, true) && ToolCards.Rows(Tool("Mystery", new { })) == (true, true), "An agent card has IN and its report; a generic card has IN and OUT.");
        Require(ToolCards.StatusOf(Tool("Bash", new { }, ChatToolState.Running)) == ToolCards.Dot.Progress && ToolCards.StatusOf(Tool("Bash", new { }, ChatToolState.Failed)) == ToolCards.Dot.Failure &&
            ToolCards.StatusOf(Tool("Bash", new { })) == ToolCards.Dot.Success, "The dot is progress while pending, failure for an error, success otherwise.");
        Require(ToolCards.ThinkingLabel(new ChatThinkingItem("t", 1, "x") { Streaming = true, Tokens = 12 }) == "Thinking... \u00B7 12 tokens" &&
            ToolCards.ThinkingLabel(new ChatThinkingItem("t", 1, "x") { Streaming = true }) == "Thinking..." && ToolCards.ThinkingLabel(new ChatThinkingItem("t", 1, "x")) == "Thinking" && ToolCards.ThinkingLabel(new ChatThinkingItem("t", 1, "x") { DurationMs = 4600 }) == "Thought for 5s" && ToolCards.ThinkingLabel(new ChatThinkingItem("t", 1, "x") { DurationMs = 200 }) == "Thought for 1s", "A thinking summary counts tokens while streaming.");
        Require(!ToolCards.Openable(new string('a', 250)) && ToolCards.Openable(new string('a', 251)) && !ToolCards.Openable("1\n2\n3") && ToolCards.Openable("1\n2\n3\n4"), "A text over 250 characters or three lines is openable.");

        // Layout: ToolSearch takes no room; a long IN is clipped to 60 pixels and opens; a short one does not.
        Require(Height(Tool("ToolSearch", new { query = "x" }), true, out _) == 0, "ToolSearch is never drawn.");
        var longIn = Tool("Mystery", new { text = string.Join("\n", Enumerable.Range(0, 30).Select(i => "line " + i)) });
        var shortIn = Tool("Mystery", new { a = 1 });
        var longHeight = Height(longIn, true, out var longHits);
        var shortHeight = Height(shortIn, true, out var shortHits);
        Require(longHits.Any(hit => hit.Kind == ChatHitKind.OpenText && hit.Arg == "in") && !shortHits.Any(hit => hit.Kind == ChatHitKind.OpenText), "Only a long IN opens in full.");
        Require(longHeight < shortHeight + 60, $"A long IN is clipped to about 60 pixels ({longHeight} against {shortHeight}).");
        var outputCard = Tool("Bash", new { command = "x" }, output: new string('o', 400));
        Require(Height(outputCard, true, out var outHits) > Height(outputCard, false, out _) && outHits.Any(hit => hit.Kind == ChatHitKind.OpenText && hit.Arg == "out"), "A long OUT opens in full.");
        Require(Height(Tool("Agent", new { description = "d", prompt = "p" }, output: "result"), true, out var agentHits) > Height(Tool("Agent", new { description = "d", prompt = "p" }), true, out _) &&
            agentHits.Any(hit => hit.Kind == ChatHitKind.OpenThread), "An agent card shows its final report as OUT and offers its thread.");
        Is(Tool("Monitor", new { description = "Watch the build", command = "tail -f log" }, ChatToolState.Done), "Monitor", "Watch the build", "Started in background");
        Require(ToolCards.InText(Tool("Monitor", new { command = "tail -f log" })) == "tail -f log" && ToolCards.StatusOf(Tool("Monitor", new { })) == ToolCards.Dot.Success, "A monitor's IN is its command.");
        // Dynamic workflows: a dedicated card, its script collapsed, and nothing wider than a narrow pane.
        var script = "export const meta = {\n  name: 'audit',\n  description: '" + new string('d', 300) + "',\n  phases: ['One', 'Two']\n}\n" + string.Join("\n", Enumerable.Range(0, 80).Select(i => "await agent('step " + i + "')"));
        var workflow = new ChatToolItem("wf", 1, "Workflow", JsonSerializer.SerializeToElement(new { script, args = new { path = new string('p', 200) }, resumeFromRunId = "run-1" }), ChatToolState.Done)
        { TaskId = "tk", TaskStatus = ChatTaskStatus.Done, TaskSummary = "Finished", TaskResult = string.Join("\n", Enumerable.Range(0, 40).Select(i => "finding " + i)) };
        var closedHeight = Height(workflow, false, out _);
        var openHeight = Height(workflow, true, out var workflowHits);
        Require(openHeight > closedHeight && openHeight < closedHeight + 900 && workflowHits.Any(hit => hit.Kind == ChatHitKind.OpenText && hit.Arg == "in"), $"An open workflow card clips its long script and result and opens the script in full ({closedHeight} closed, {openHeight} open).");
        foreach (var width in new[] { 220.0, 320.0 })
        {
            using var narrow = ChatRowLayout.Build(new ChatRow(workflow, 0, 1, true, null), width, true);
            Require(narrow.OwnHits.All(hit => hit.Bounds.Right <= width + 0.5 && hit.Bounds.Left >= -0.5), $"A workflow card's targets stay inside a {width} pixel pane.");
        }
        // Workflow components: the open card lists phases and agents; a live update changes only the open card's height, never the collapsed one's.
        var agentsBefore = new[] { new ChatWorkflowAgent(0, "find-routes", ChatAgentState.Done) { Phase = "Discover", Result = "12 routes", DurationMs = 3000 }, new ChatWorkflowAgent(1, "audit-a", ChatAgentState.Running) { Phase = "Audit", Activity = "Read routes.cs" } };
        var running = new ChatToolItem("wf2", 1, "Workflow", JsonSerializer.SerializeToElement(new { script }), ChatToolState.Done)
        { TaskId = "tk2", TaskStatus = ChatTaskStatus.Running, WorkflowPhases = ["Discover", "Audit"], WorkflowAgents = agentsBefore };
        var bare = running with { WorkflowPhases = null, WorkflowAgents = null };
        var runningClosed = Height(running, false, out _);
        var runningOpen = Height(running, true, out _);
        Require(runningOpen > Height(bare, true, out _) && runningClosed > Height(bare, false, out _) && runningClosed < runningOpen, $"An open workflow card lists its agents ({runningOpen}); collapsed it shows them as chips ({runningClosed}).");
        var updated = running with { WorkflowAgents = [agentsBefore[0], agentsBefore[1] with { State = ChatAgentState.Failed, Error = "Timed out" }, new ChatWorkflowAgent(2, "audit-b", ChatAgentState.Queued) { Phase = "Audit" }] };
        Require(Height(updated, false, out _) > runningClosed && Height(updated, true, out _) > runningOpen, "A new agent and a failure grow the card.");
        using (var many = ChatRowLayout.Build(new ChatRow(updated, 0, 1, true, null), 220, true))
            Require(many.OwnHits.All(hit => hit.Bounds.Right <= 220.5), "The agent rows stay inside a narrow pane.");
    }

    // Composer and chrome: Shift+Tab, the pie, the working word, banners, Esc, mention chips and the rewind dialog.
    private static void Composer()
    {
        ChatMode[] modes = [new("default", "Manual", "Claude will ask for approval before making each edit"), new("acceptEdits", "Edit automatically", "Claude will edit your selected text or the whole file"), new("plan", "Plan", "Claude will explore the code and present a plan before editing")];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { PermissionMode = "default", PermissionModes = modes, Model = "opus" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "first") { Uuid = "u-1" }));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var chip = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "TerminalAgentFact_permission");
            Require(ToolTip.GetTip(chip) as string == "Claude will ask for approval before making each edit. Click to change, or press Shift+Tab to cycle.", $"The mode button tooltip is the extension's (got '{ToolTip.GetTip(chip)}').");
            view.Input.Focus();
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab, KeyModifiers = KeyModifiers.Shift });
            E2eWorkspace.Until(() => chat.Sets.Contains((ChatContract.SetPermissionMode.Name, "acceptEdits")));
            Require(chat.Sets.Count(set => set.Method == ChatContract.SetPermissionMode.Name) == 1, "Shift+Tab moves to the next mode.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { PermissionMode = "plan" })); Frame(window);
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab, KeyModifiers = KeyModifiers.Shift });
            E2eWorkspace.Until(() => chat.Sets.Contains((ChatContract.SetPermissionMode.Name, "default")));
            Require(true, "Shift+Tab wraps from the last mode to the first.");

            // The pie shows only under half the context left, says how much, and compacts on a click.
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Usage = new ChatUsage { ContextTokens = 50_000, ContextWindow = 200_000, MaxOutputTokens = 64_000 } })); Frame(window);
            Require(view.ContextPie.IsVisible && !(ToolTip.GetTip(view.ContextPie) as string)!.Contains("until auto-compact", StringComparison.Ordinal), "With most of the context left the usage chip does not warn.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Usage = new ChatUsage { ContextTokens = 120_000, ContextWindow = 200_000, MaxOutputTokens = 64_000 } })); Frame(window);
            Require(view.ContextPie.IsVisible && (ToolTip.GetTip(view.ContextPie) as string)!.StartsWith("28% of context remaining until auto-compact.\n" + Tereditor.Plugins.Agent.UI.TerminalFacts.FormatTokens(120_000) + " of " + Tereditor.Plugins.Agent.UI.TerminalFacts.FormatTokens(200_000) + " tokens used.", StringComparison.Ordinal), $"Under half the context left the pie says so (tip '{ToolTip.GetTip(view.ContextPie)}').");
            var sends = chat.Calls.Count(call => call == ChatContract.Send.Name);
            // The chip opens a popover with the stats, the meter and Compact now; that button compacts.
            var usagePanel = view.BuildUsagePanel();
            Require(usagePanel is Panel { Children.Count: > 2 } stats && stats.Children.OfType<TextBlock>().Any(text => text.Name == "ChatStats" && text.Text!.Length > 0), "The usage popover holds the stats.");
            ((Panel)usagePanel).Children.OfType<Button>().First(button => button.Name == "ChatCompact").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => chat.Calls.Count(call => call == ChatContract.Send.Name) == sends + 1);

            // The working word comes from the CLI's activity.
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Activity = "Compacting" })); Frame(window);
            var working = view.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatWorking");
            Require(working.IsVisible && working.Text == "Compacting...", $"The working indicator shows the activity (got '{working.Text}').");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Activity = null })); Frame(window);
            Require(!working.IsVisible, "It goes when the activity does.");

            // A rate-limit banner is dismissible, and a new key brings it back.
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Banner = new ChatBanner("rl-1", "You've used 90% of your limit", ChatNoticeLevel.Warning) })); Frame(window);
            var notice = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatNoticeBanner");
            Require(notice.IsVisible && notice.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "You've used 90% of your limit"), "The host's banner text is shown.");
            view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatNoticeDismiss").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window);
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Banner = new ChatBanner("rl-1", "You've used 91% of your limit", ChatNoticeLevel.Warning) })); Frame(window);
            Require(!notice.IsVisible, "A dismissed banner stays dismissed for its key.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Banner = new ChatBanner("rl-2", "Limit reached", ChatNoticeLevel.Error) })); Frame(window);
            Require(notice.IsVisible, "A banner with a new key shows.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Banner = null })); Frame(window);

            // Esc interrupts a running turn from anywhere, but not while a request waits.
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Status = ChatStatus.Running })); Frame(window);
            var interrupts = chat.Calls.Count(call => call == ChatContract.Interrupt.Name);
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            E2eWorkspace.Until(() => chat.Calls.Count(call => call == ChatContract.Interrupt.Name) == interrupts + 1);
            chat.Push(Item(new ChatPermissionItem("p", 5, "req-p", "Bash", JsonSerializer.SerializeToElement(new { command = "ls" })))); Frame(window);
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape }); Frame(window);
            Require(chat.Calls.Count(call => call == ChatContract.Interrupt.Name) == interrupts + 1, "Esc does not interrupt while a permission request is pending.");

            // Mentions: a quoted path and a range are chips; the text keeps the extension's form.
            var found = ChatView.Mentions("see @\"my dir/a b.cs\"#L10-20 and @src/x.cs#L3 and @plain.cs ");
            Require(found.Count == 3 && found[0].Path == "my dir/a b.cs" && found[0].Range == "#L10-20" && found[1].Path == "src/x.cs" && found[1].Range == "#L3" && found[2].Range == "", "Mentions read quoted paths and line ranges.");
            view.Input.Text = "see @\"my dir/a b.cs\"#L10-20 now";
            Frame(window);
            Require(view.GetVisualDescendants().OfType<Button>().Count(button => button.Name == "ChatMention") == 1, "A finished mention is a chip.");

            // Rewind: the dialog checks the code, then summarises, with Never mind.
            view.Activate(view.Transcript.Row("u")!, ChatHitKind.Rewind);
            E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Any(owned => Equals(owned.Tag, "ChatRewindDialog")));
            var rewind = Tereditor.Plugins.UI.Kit.DialogWindow.On(window).First(owned => Equals(owned.Tag, "ChatRewindDialog"));
            string Summary() => rewind.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "DialogExplanation").Text ?? "";
            E2eWorkspace.Until(() => Summary().Contains("1 line will be removed and 3 lines will be added across 2 files:", StringComparison.Ordinal));
            Require(rewind.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ChatRewindCancel" && Equals((button.Content as TextBlock)?.Text ?? button.Content, "Never mind")) &&
                rewind.GetVisualDescendants().OfType<RadioButton>().First(box => box.Name == "ChatRewindFiles").IsEnabled, "The dialog lists the changed files and offers Never mind.");
            rewind.Dismiss();
            Require(ChatView.RewindSummary(new ChatRewindPreview(true)).StartsWith("The code has not changed, so no code will be restored.", StringComparison.Ordinal), "Nothing to restore reads 'has not changed'.");
            Require(ChatView.RewindSummary(new ChatRewindPreview(false) { Error = "no checkpoint" }) == "no checkpoint", "A refusal shows its reason.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // A single-select question with previews shows a pane that follows the hovered option after a pause; a multi-select question shows none.
    private static void QuestionPreview()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.AwaitingPermission) };
        chat.Snapshot.Add(Item(new ChatQuestionItem("q", 1, "req-q", [new("Which layout?", [new("Grid") { Preview = "# Grid layout\n\nRows and columns" }, new("Stack")])])));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            string Pane() => string.Join(" ", view.RequestPanel.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatQuestionPreview").GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? string.Concat(text.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text) ?? [])));
            E2eWorkspace.Until(() => Pane().Contains("Grid layout", StringComparison.Ordinal));
            Require(view.Placeholder() == "Waiting for your answer\u2026", "A waiting question names itself in the composer's placeholder.");
            var stack = view.RequestPanel.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ChatQuestionOption").Last();
            var spot = stack.TranslatePoint(new Point(stack.Bounds.Width / 2, stack.Bounds.Height / 2), window)!.Value;
            window.MouseMove(new Point(spot.X + 1, spot.Y)); window.MouseMove(spot);
            E2eWorkspace.Until(() => Pane().Contains("No preview for this option", StringComparison.Ordinal));
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }

        var multi = new FakeChat { Header = new ChatHeader(ChatStatus.AwaitingPermission) };
        multi.Snapshot.Add(Item(new ChatQuestionItem("q", 1, "req-q", [new("Which checks?", [new("Unit") { Preview = "# Unit" }, new("E2E")]) { MultiSelect = true }])));
        var multiView = new ChatView(new ChatEnvironment(multi, TestAgent), Workspace, Chat);
        var multiWindow = new Window { Width = 900, Height = 700, Content = multiView, Background = Ui.Surface };
        multiWindow.Show();
        try
        {
            Frame(multiWindow); Frame(multiWindow);
            Require(multiView.RequestPanel.IsVisible && !multiView.RequestPanel.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatQuestionPreview"), "A multi-select question shows no preview pane.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { multiWindow.Close(); }
    }

    // In a narrow pane the composer's chips wrap onto more rows under the "+" instead of stacking one per line at the right edge: at every width
    // from 200 to 600px, idle and running, at 100% and 150% zoom, no chip leaves the footer or the chat, no two controls overlap, and the
    // input never runs under Send, Stop or the queue arrow.
    internal static void NarrowComposer()
    {
        foreach (var status in new[] { ChatStatus.Idle, ChatStatus.Running })
            foreach (var zoom in new[] { 1.0, 1.5 })
            {
                var chat = new FakeChat { Header = new ChatHeader(status) { Model = "claude-opus-4-1-extended-preview", Effort = "medium", PermissionMode = "default", Cwd = "/work/some-long-project-directory-name", Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 } } };
                chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
                var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
                var host = new LayoutTransformControl { LayoutTransform = new ScaleTransform(zoom, zoom), Child = view };
                var window = new Window { Width = 900, Height = 700, Content = host, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    var stackedSeen = false;
                    var partialSeen = false;
                    foreach (var width in new[] { 600, 520, 440, 380, 320, 260, 230, 200 })
                    {
                        window.Width = width * zoom; Frame(window); Frame(window); Frame(window);
                        var where = $"at {width}px, zoom {zoom}, {status}";
                        T Find<T>(string name) where T : Control => view.GetVisualDescendants().OfType<T>().First(control => control.Name == name);
                        Rect Box(Control control) => new(control.TranslatePoint(new Point(0, 0), view)!.Value, control.Bounds.Size);
                        var footer = Find<ChatFooterPanel>("ChatFooter");
                        stackedSeen |= footer.Wrapped;
                        var footerBox = Box(footer);
                        var chipsPanel = Find<WrapPanel>("ChatChips");
                        var controls = new List<(string Name, Rect Box)> { ("ChatPlus", Box(Find<Button>("ChatPlus"))) };
                        var pie = view.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "ChatContextPie" && button.IsEffectivelyVisible);
                        if (pie is not null) controls.Add(("ChatContextPie", Box(pie)));
                        controls.AddRange(chipsPanel.Children.Where(child => child.IsEffectivelyVisible).Select((child, index) => ((child.Name ?? "chip") + "#" + index, Box(child))));
                        Require(controls.Count >= 5, $"The footer shows its chips {where} ({controls.Count}).");
                        foreach (var (name, box) in controls)
                        {
                            Require(box.Width > 0 && box.Height > 0, $"{name} has a size {where}.");
                            Require(box.Left >= footerBox.Left - 0.5 && box.Right <= footerBox.Right + 0.5 && box.Top >= footerBox.Top - 0.5 && box.Bottom <= footerBox.Bottom + 0.5,
                                $"{name} stays inside the footer {where} (x {box.Left:0}..{box.Right:0} of {footerBox.Left:0}..{footerBox.Right:0}, y {box.Top:0}..{box.Bottom:0} of {footerBox.Top:0}..{footerBox.Bottom:0}).");
                            Require(box.Left >= -0.5 && box.Right <= view.Bounds.Width + 0.5, $"{name} stays inside the chat {where}.");
                        }
                        for (var a = 0; a < controls.Count; a++)
                            for (var b = a + 1; b < controls.Count; b++)
                            {
                                var overlap = controls[a].Box.Intersect(controls[b].Box);
                                Require(overlap.Width <= 0.5 || overlap.Height <= 0.5, $"{controls[a].Name} and {controls[b].Name} do not overlap {where}.");
                            }
                        // A tidy strip: "+" and the pie packed with the chip gap, the first chip one gap after them, both centered on the first chip row,
                        // and the "+" starting at the footer's left edge, which is where every continuation row starts.
                        {
                            var plusBox = controls[0].Box;
                            var gap = ChatView.Space.Gap;
                            Require(Math.Abs(plusBox.Left - footerBox.Left) <= 0.5, $"The + starts at the footer's left edge {where} ({plusBox.Left:0.#} vs {footerBox.Left:0.#}).");
                            var icons = controls.Where(control => control.Name is "ChatPlus" or "ChatContextPie").Select(control => control.Box).ToList();
                            if (icons.Count == 2) Require(Math.Abs(icons[1].Left - icons[0].Right - gap) <= 0.5, $"The + and the pie sit one gap apart {where} ({icons[1].Left - icons[0].Right:0.#}).");
                            var iconsRight = icons.Max(box => box.Right);
                            var chipBoxes = chipsPanel.Children.Where(child => child.IsEffectivelyVisible).Select(Box).ToList();
                            var rowChips = chipBoxes.Where(box => box.Top < plusBox.Bottom - 0.5 && box.Bottom > plusBox.Top + 0.5).ToList();
                            if (rowChips.Count > 0)
                            {
                                var first = rowChips.OrderBy(box => box.Left).First();
                                Require(Math.Abs(first.Left - iconsRight - gap) <= 0.5 || !footer.Wrapped && first.Left - iconsRight >= gap - 0.5, $"The first chip follows the icons by one gap {where} ({first.Left - iconsRight:0.#}).");
                                var rowCenter = (rowChips.Min(box => box.Top) + rowChips.Max(box => box.Bottom)) / 2;
                                foreach (var icon in icons) Require(Math.Abs(icon.Top + icon.Height / 2 - rowCenter) <= 1, $"An icon is vertically centered on the first chip row {where} ({icon.Top + icon.Height / 2:0.#} vs {rowCenter:0.#}).");
                                foreach (var chip in rowChips) Require(Math.Abs(chip.Top + chip.Height / 2 - rowCenter) <= 1, $"Chips on the first row share one center {where}.");
                            }
                            var below = chipBoxes.Where(box => box.Top >= plusBox.Bottom - 0.5).ToList();
                            if (below.Count > 0) Require(Math.Abs(below.Min(box => box.Left) - plusBox.Left) <= 0.5, $"Row 2 starts at the + button's left edge {where} ({below.Min(box => box.Left):0.#} vs {plusBox.Left:0.#}).");
                        }
                        // Only some chips fit beside the icons: those stay on the first row to the right of the "+" and the pie, and the rest
                        // continue on rows that start at the footer's left edge, under the "+".
                        if (footer.Wrapped && !footer.ChipsBelow)
                        {
                            partialSeen = true;
                            var shown = chipsPanel.Children.Where(child => child.IsEffectivelyVisible).Select(Box).ToList();
                            var plusBox = controls[0].Box;
                            var iconsRight = controls.Where(control => control.Name is "ChatPlus" or "ChatContextPie").Max(control => control.Box.Right);
                            var firstRow = shown.Where(box => Math.Abs(box.Top - plusBox.Top) <= 2).ToList();
                            var later = shown.Where(box => box.Top > plusBox.Top + 2).ToList();
                            Require(firstRow.Count >= 1 && firstRow.All(box => box.Left >= iconsRight - 0.5), $"Some chips sit on the first row beside the icons {where}.");
                            Require(later.Count >= 1 && later.GroupBy(box => Math.Round(box.Top / 4)).All(group => Math.Abs(group.Min(box => box.Left) - footerBox.Left) <= 0.5),
                                $"Each continuation row starts at the footer's left edge {where} (footer {footerBox.Left:0.#}; plus top {plusBox.Top:0.#}; chips {string.Join(",", shown.Select(box => box.Left.ToString("0") + "@" + box.Top.ToString("0") + "w" + box.Width.ToString("0")))}; rows {string.Join(" / ", later.GroupBy(box => Math.Round(box.Top / 4)).Select(group => group.Min(box => box.Left).ToString("0.#") + "@" + group.Key))}).");
                        }
                        // A chip keeps its label or shortens it inside its own bounds: its content never runs wider than the button.
                        foreach (var button in chipsPanel.Children.OfType<Button>().Where(button => button.IsEffectivelyVisible))
                            if (button.Presenter?.Child is { } inner)
                                Require(inner.Bounds.Width <= button.Bounds.Width + 0.5, $"{button.Name} holds its content in its own bounds {where} ({inner.Bounds.Width:0} in {button.Bounds.Width:0}).");

                        // The input stops before the controls at its right, and the controls stay inside the shell.
                        var shell = Box(Find<Border>("ChatComposerShell"));
                        var input = Box(view.Input);
                        var right = new[] { "ChatStop", "ChatSend", "ChatSendMenu", "ChatWorking" }
                            .Select(name => view.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name)).Where(control => control is { IsEffectivelyVisible: true }).Cast<Control>().Select(Box).ToList();
                        Require(right.Count >= 1, $"Send or Stop shows {where}.");
                        foreach (var box in right)
                        {
                            Require(input.Right <= box.Left + 0.5, $"The input ends before the send controls {where} (input right {input.Right:0}, control left {box.Left:0}).");
                            Require(box.Left >= shell.Left - 0.5 && box.Right <= shell.Right + 0.5, $"The send controls stay inside the box {where}.");
                        }
                        Require(input.Left >= shell.Left - 0.5, $"The input stays inside the box {where}.");
                    }
                    Require(partialSeen, $"Some width shows only some chips beside the icons (zoom {zoom}, {status}).");
                    Require(stackedSeen, $"The chips wrap onto more rows in a narrow pane (zoom {zoom}, {status}).");
                }
                catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
                finally { window.Close(); }
            }
    }

    // While the turn runs the footer holds Stop, Queue, the send menu, history and the working text: at every width, and at 150% zoom,
    // none is clipped by the edge or covers another, and Stop, Send and the model chip always stay.
    private static void RunningFooter()
    {
        foreach (var zoom in new[] { 1.0, 1.5 })
        {
            var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Running) { Model = "opus", Effort = "high", PermissionMode = "default", Cwd = "/work/project", Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 } } };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
            var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
            var host = new LayoutTransformControl { LayoutTransform = new ScaleTransform(zoom, zoom), Child = view };
            var window = new Window { Width = 900, Height = 700, Content = host, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window);
                view.Input.Text = "queue this";
                var levels = new List<int>();
                foreach (var width in new[] { 900, 700, 520, 400, 320, 260, 200, 140 })
                {
                    window.Width = width; Frame(window); Frame(window); Frame(window);
                    levels.Add(view.DensityLevel);
                    if (width < 260) continue;
                    var shown = new[] { "ChatStop", "ChatSend", "ChatSendMenu", "ChatWorking", "TerminalAgentFact_model" }
                        .Select(name => view.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name)).Where(control => control is { IsEffectivelyVisible: true }).Cast<Control>().ToList();
                    foreach (var control in shown)
                    {
                        var left = control.TranslatePoint(new Point(0, 0), view)!.Value.X;
                        Require(left >= -0.5 && left + control.Bounds.Width <= view.Bounds.Width + 0.5, $"{control.Name} stays inside the chat at {width}px, zoom {zoom} (x {left:0}..{left + control.Bounds.Width:0} of {view.Bounds.Width:0}).");
                    }
                    // The round Send sits the same distance from the shell's top, right and bottom edges.
                    var shellBox = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatComposerShell");
                    var sendBox = view.SendButton;
                    var shellOrigin = shellBox.TranslatePoint(new Point(0, 0), view)!.Value;
                    var sendOrigin = sendBox.TranslatePoint(new Point(0, 0), view)!.Value;
                    var edge = new[] { "ChatSend", "ChatSendMenu" }.Select(name => view.GetVisualDescendants().OfType<Control>().First(control => control.Name == name)).Where(control => control.IsEffectivelyVisible).MaxBy(control => control.TranslatePoint(new Point(control.Bounds.Width, 0), view)!.Value.X)!;
                    var rightInset = shellOrigin.X + shellBox.Bounds.Width - (edge.TranslatePoint(new Point(edge.Bounds.Width, 0), view)!.Value.X);
                    var bottomInset = shellOrigin.Y + shellBox.Bounds.Height - (sendOrigin.Y + sendBox.Bounds.Height);
                    var topInset = sendOrigin.Y - shellOrigin.Y;
                    var chipsHeight = view.GetVisualDescendants().OfType<WrapPanel>().First(panel => panel.Name == "ChatChips").Bounds.Height;
                    var oneLine = chipsHeight <= sendBox.Bounds.Height + 1;
                    if (width / zoom >= 520) Require(oneLine, $"The footer is one line at {width}px, zoom {zoom}.");
                    if (oneLine) Require(Math.Abs(rightInset - bottomInset) <= 1 && Math.Abs(topInset - bottomInset) <= 1.5 && Math.Abs(topInset - rightInset) <= 1.5,
                        $"Send is inset equally at {width}px, zoom {zoom} (input {view.Input.Bounds.Height:0.0}, top {topInset:0.0}, right {rightInset:0.0}, bottom {bottomInset:0.0}; send height {sendBox.Bounds.Height:0}, chips {chipsHeight:0}).");
                    var names = shown.Select(control => control.Name).ToHashSet();
                    Require(names.Contains("ChatStop") && names.Contains("ChatSend") && names.Contains("TerminalAgentFact_model"), $"Stop, Send and the model chip stay at {width}px, zoom {zoom}.");
                    var row = shown.Where(control => control.Name is "ChatStop" or "ChatSend" or "ChatSendMenu").OrderBy(control => control.TranslatePoint(new Point(0, 0), view)!.Value.X).ToList();
                    for (var i = 1; i < row.Count; i++)
                        Require(row[i - 1].TranslatePoint(new Point(row[i - 1].Bounds.Width, 0), view)!.Value.X <= row[i].TranslatePoint(new Point(0, 0), view)!.Value.X + 0.5, $"Stop, Queue and the menu do not overlap at {width}px, zoom {zoom}.");
                }
                Require(levels.Zip(levels.Skip(1), (x, y) => y >= x).All(ok => ok) && levels[^1] >= 1, $"The running footer collapses monotonically ({string.Join(",", levels)}, zoom {zoom}).");
            }
            catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
            finally { window.Close(); }
        }
    }

    private static double Channel(byte value) { var c = value / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }

    private static double Luminance(Color color) => 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);

    private static Color Over(Color top, Color below)
    {
        var a = top.A / 255.0;
        return Color.FromRgb((byte)Math.Round(top.R * a + below.R * (1 - a)), (byte)Math.Round(top.G * a + below.G * (1 - a)), (byte)Math.Round(top.B * a + below.B * (1 - a)));
    }

    /// <summary>The contrast ratio between a button's resolved label colour and its resolved fill, both laid over the surface.</summary>
    private static double ContrastOf(Button button)
    {
        var surface = ((ISolidColorBrush)Ui.Surface).Color;
        var label = button.GetVisualDescendants().OfType<TextBlock>().First();
        var fill = button.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name == "PART_ContentPresenter").Background as ISolidColorBrush;
        var back = Over(fill?.Color ?? Colors.Transparent, surface);
        var front = Over(((ISolidColorBrush)label.Foreground!).Color, back);
        var (hi, lo) = (Math.Max(Luminance(front), Luminance(back)), Math.Min(Luminance(front), Luminance(back)));
        return (hi + 0.05) / (lo + 0.05);
    }

    // The footer chips wrap on a narrow chat: each wrapped row starts at the same left edge, and a chip without an icon (model, mode)
    // keeps the same inset between its box and its content as the others, so no chip sits further in than its neighbours.
    private static void FooterChipEdges()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Effort = "high", PermissionMode = "default", Cwd = "/work/some/long/project/directory-name", Chrome = true } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        // The environment plugin mounts its row first; each plugin's row is hidden until it has something to show, as in the running app; three of them stand in for the plugins that offer one.
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { WorkspaceChips = () => [.. Enumerable.Range(0, 3).Select(_ => (Control)new ContentControl { Name = "PluginMount_env", Content = new WrapPanel { Name = "TerminalEnvironmentChips", Margin = new Thickness(8, 0), IsVisible = false } })] }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var wrapped = false;
            foreach (var width in new[] { 560, 500, 460, 420, 380, 340, 300 })
            {
                window.Width = width; Frame(window); Frame(window); Frame(window);
                var panel = view.GetVisualDescendants().OfType<WrapPanel>().First(candidate => candidate.Name == "ChatChips");
                var chips = panel.Children.OfType<Control>().Where(chip => chip.IsVisible && chip.Bounds.Width > 0).ToList();
                var rows = chips.GroupBy(chip => Math.Round(chip.TranslatePoint(new Point(0, 0), panel)!.Value.Y / 4)).OrderBy(group => group.Key).Select(group => group.OrderBy(chip => chip.TranslatePoint(new Point(0, 0), panel)!.Value.X).ToList()).ToList();
                // A chip's content starts at its first icon or text; the inset is the distance from the chip's box.
                static double Content(Control chip, Control panel) => chip.GetVisualDescendants().OfType<Visual>().Where(visual => visual is TextBlock or Border { OpacityMask: not null }).Min(visual => visual.TranslatePoint(new Point(0, 0), panel)!.Value.X);
                static double Box(Control chip, Control panel) => chip.TranslatePoint(new Point(0, 0), panel)!.Value.X;
                if (rows.Count < 2) continue;
                wrapped = true;
                // The "+" and the context pie sit on the first chips row, not centred against the wrapped block; when the chips drop to their own
                // rows under them (a narrow pane), they sit on a row of their own above the first chip row instead.
                var firstTop = rows[0][0].TranslatePoint(new Point(0, 0), view)!.Value.Y;
                var left = view.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Name == "ChatPlus").GetVisualParent()!.GetVisualChildren().OfType<Button>().ToList();
                var dropped = view.GetVisualDescendants().OfType<ChatFooterPanel>().First().ChipsBelow;
                Require(left.Count == 2 && left.All(button => dropped
                        ? button.TranslatePoint(new Point(0, button.Bounds.Height), view)!.Value.Y <= firstTop + 0.5
                        : Math.Abs(button.TranslatePoint(new Point(0, 0), view)!.Value.Y - firstTop) <= 2),
                    $"The plus and the context meter align to the first footer row, or sit above the chips when they drop, at {width}px (tops {string.Join(",", left.Select(button => button.TranslatePoint(new Point(0, 0), view)!.Value.Y.ToString("0.#")))}, first row {firstTop:0.#}, dropped {dropped}).");
                // The first row starts beside the "+" and the pie; the continuation rows start at the left edge.
                var edges = rows.Skip(1).Select(row => Box(row[0], panel) + 0d).ToList();
                var contents = rows.Skip(1).Select(row => Content(row[0], panel)).ToList();
                Require(edges.All(edge => Math.Abs(edge - edges[0]) <= 0.5) && contents.All(edge => Math.Abs(edge - contents[0]) <= 0.5),
                    $"Every continuation footer row starts at one left edge at {width}px (boxes {string.Join(",", edges.Select(edge => edge.ToString("0.#")))}, content {string.Join(",", contents.Select(edge => edge.ToString("0.#")))}).");
                var insets = new[] { "TerminalAgentFact_model", "TerminalAgentFact_permission" }
                    .Select(name => (name, chip: chips.FirstOrDefault(chip => chip.Name == name))).Where(pair => pair.chip is not null)
                    .Select(pair => (pair.name, inset: Content(pair.chip!, panel) - Box(pair.chip!, panel))).ToList();
                Require(insets.Count >= 2 && insets.All(pair => Math.Abs(pair.inset - insets[0].inset) <= 0.5),
                    $"The model and mode chips share one left inset at {width}px ({string.Join(", ", insets.Select(pair => pair.name + " " + pair.inset.ToString("0.#")))}).");
                break;
            }
            Require(wrapped, "The footer chips wrap at some narrow width, so the row edges can be compared.");
            // Wide: one line, and the "+" and the pie still share the chips' top.
            window.Width = 900; Frame(window); Frame(window); Frame(window);
            var wide = view.GetVisualDescendants().OfType<WrapPanel>().First(candidate => candidate.Name == "ChatChips");
            var wideTop = wide.TranslatePoint(new Point(0, 0), view)!.Value.Y;
            var plusTop = view.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Name == "ChatPlus").TranslatePoint(new Point(0, 0), view)!.Value.Y;
            Require(Math.Abs(wideTop - plusTop) <= 2, $"At a wide width the single-line footer keeps the plus and the chips on one top ({plusTop:0.#} vs {wideTop:0.#}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // The strip behind the footer chips has no fill, so the chips sit on the chat page; each chip is filled with the shared chip fill so it floats on the page, and its text reads on that fill.
    private static void ChipColours()
    {
        var original = Ui.Theme;
        try
        {
            foreach (var theme in Tereditor.UI.Rendering.Themes.All.Select(candidate => candidate.Id))
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Effort = "high", PermissionMode = "default", Cwd = "/work/project", Chrome = true };
                var chat = new FakeChat { Header = header };
                chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
                var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
                view.SetChipShown("cwd", true);
                var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window); Frame(window);
                    var panel = view.GetVisualDescendants().OfType<WrapPanel>().First(candidate => candidate.Name == "ChatChips");
                    Require(panel.Background is null or ISolidColorBrush { Color.A: 0 }, $"{theme}: the strip behind the chips has no fill of its own.");
                    var strip = ((ISolidColorBrush)Ui.Surface).Color; // the page the chips sit on
                    var chips = panel.Children.OfType<Control>().Where(chip => chip.IsVisible && chip.Name is { } name && name.StartsWith("TerminalAgentFact_", StringComparison.Ordinal)).ToList();
                    Require(chips.Count >= 3, $"{theme}: the fact and picker chips are in the strip ({chips.Count}).");
                    foreach (var chip in chips)
                    {
                        var fill = chip switch { Border border => border.Background, Button button => button.Background, _ => null } as ISolidColorBrush;
                        Require(fill is not null && ReferenceEquals(fill, Ui.ChipFill), $"{theme}: {chip.Name} is filled with the shared chip fill.");
                        var (fillHi, fillLo) = (Math.Max(Luminance(fill!.Color), Luminance(strip)), Math.Min(Luminance(fill.Color), Luminance(strip)));
                        var floating = (fillHi + 0.05) / (fillLo + 0.05);
                        Console.WriteLine($"CHIPFLOAT {theme} {floating:0.000}"); Require(floating >= 1.1, $"{theme}: {chip.Name} floats on the page (contrast {floating:0.00}).");
                        foreach (var text in chip.GetVisualDescendants().OfType<TextBlock>().Where(text => !string.IsNullOrEmpty(text.Text)))
                        {
                            var back = fill.Color;
                            var front = Over(((ISolidColorBrush)text.Foreground!).Color, back);
                            var (hi, lo) = (Math.Max(Luminance(front), Luminance(back)), Math.Min(Luminance(front), Luminance(back)));
                            var ratio = (hi + 0.05) / (lo + 0.05);
                            Require(ratio >= 4.5, $"{theme}: the text of {chip.Name} reads on its fill (contrast {ratio:0.0}).");
                        }
                    }
                }
                catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
                finally { window.Close(); }
            }
            // The strip under a terminal (the environment chips) paints the colour the terminal itself paints, in every theme and for a custom palette.
            var custom = original with { Id = "custom-strip", Colors = new Dictionary<string, Avalonia.Media.Color?>(original.Colors) { ["sidebar"] = Avalonia.Media.Color.Parse("#123456") } };
            foreach (var theme in Tereditor.UI.Rendering.Themes.All.Concat([custom]))
            {
                Ui.Apply(theme);
                using var terminal = new TerminalView(_ => new FileDropChecks.RecordingTerminal(), new("/tmp", "strip-probe", "", "strip-client"));
                terminal.Accessories.Children.Add(new Border { Height = 20 });
                var window = new Window { Width = 400, Height = 200, Content = terminal, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    var strip = (terminal.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "TerminalAccessoriesStrip").Background as ISolidColorBrush)?.Color;
                    Require(strip == Tereditor.UI.Terminal.TerminalTheme.Colors().Background, $"{theme.Id}: the strip under the terminal is the color the terminal paints.");
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(original); }
    }

    // A primary button reads when enabled and when disabled: its label takes the button's colour, never its own.
    // The gear chip lists the chips the user may hide. A fresh profile hides the working directory and the token spending; a toggle applies
    // at once, the popup stays open and inside the window, and the choice is read back by a rebuilt view.
    private static void ChipVisibility()
    {
        var header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Effort = "high", PermissionMode = "default", Cwd = "/work/project", Chrome = true, Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 } };
        var choices = ChatChipChoices.InMemory();
        ChatView Make()
        {
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
            return new ChatView(new ChatEnvironment(chat, TestAgent) { ChipChoices = choices }, Workspace, Chat);
        }
        static bool Has(ChatView view, string name) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);
        var view = Make();
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window); Frame(window);
            Require(!Has(view, "TerminalAgentFact_cwd") && !view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "ChatHint" && text.IsVisible),
                "By default the working directory and the token spending are not shown.");
            Require(Has(view, "TerminalAgentFact_chrome") && Has(view, "TerminalIdeContextToggle") && Has(view, "TerminalAttachFile") && Has(view, "TerminalAgentFact_model") && Has(view, "ChatPlus"), "The other chips stay on by default.");
            var gear = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatChipSettings");
            Require(ToolTip.GetTip(gear) as string == "Configure chips", "The gear chip says what it does.");
            gear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window); Frame(window);
            var flyout = view.ChipSettingsFlyout;
            Require(flyout is { IsOpen: true }, "The gear chip opens the chip popup.");
            var content = (Control)flyout!.Content!;
            var toggles = content.GetVisualDescendants().OfType<CheckBox>().ToList();
            Require(toggles.Count == ChatView.ConfigurableChips.Length && toggles.Single(box => box.Name == "ChatChipToggle_cwd").IsChecked == false && toggles.Single(box => box.Name == "ChatChipToggle_ide").IsChecked == true, "The popup lists every configurable chip with its state.");
            Require(!toggles.Any(box => box.Name is "ChatChipToggle_model" or "ChatChipToggle_plus" or "ChatChipToggle_gear"), "The model chip, the plus and the gear are not in the list.");
            var root = TopLevel.GetTopLevel(content);
            Require(root is not null && content.Bounds.Width <= window.Width && content.Bounds.Height <= window.Height, "The chip popup is smaller than the window.");
            var origin = root!.PointToScreen(new Point(0, 0));
            Require(origin.X >= window.Position.X - 1 && origin.Y >= window.Position.Y - 1 && origin.X + content.Bounds.Width <= window.Position.X + window.Width + 1, $"The chip popup sits inside the window (at {origin.X},{origin.Y}, window at {window.Position.X},{window.Position.Y}).");
            toggles.Single(box => box.Name == "ChatChipToggle_cwd").IsChecked = true;
            toggles.Single(box => box.Name == "ChatChipToggle_chrome").IsChecked = false;
            Frame(window); Frame(window);
            Require(flyout.IsOpen, "Toggling a chip does not close the popup.");
            Require(Has(view, "TerminalAgentFact_cwd") && !Has(view, "TerminalAgentFact_chrome"), "A toggle shows or hides its chip at once.");
            flyout.Hide();
        }
        finally { window.Close(); }
        var again = Make();
        var second = new Window { Width = 900, Height = 700, Content = again, Background = Ui.Surface };
        second.Show();
        try
        {
            Frame(second); Frame(second); Frame(second);
            Require(Has(again, "TerminalAgentFact_cwd") && !Has(again, "TerminalAgentFact_chrome"), "A rebuilt view reads the saved chip choice.");
            // A hidden context chip still shows when little context is left: that needs an action.
            again.SetChipShown("context", false);
            Frame(second);
            Require(Has(again, "ChatContextPie") == false, "A hidden context chip stays hidden while plenty of context is left.");
            Console.WriteLine("PASS chat chip visibility: defaults, gear popup, immediate toggles and persistence");
        }
        finally { second.Close(); }
    }

    // The Chrome fact chip looks and sits as the terminal's: lowercase "chrome" with the Chrome mark, right after the IDE switch.
    private static void ChromeChip()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "opus", PermissionMode = "default", Cwd = "/work/project", Chrome = true } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var panel = view.GetVisualDescendants().OfType<WrapPanel>().First(candidate => candidate.Name == "ChatChips");
            var chrome = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "TerminalAgentFact_chrome");
            Require(ChipText(view, "TerminalAgentFact_chrome").Trim() == "chrome", "The chat's Chrome chip reads lowercase \"chrome\" like the terminal's.");
            Require(chrome.GetVisualDescendants().OfType<Border>().Any(border => border.OpacityMask is not null), "The chat's Chrome chip carries the Chrome mark.");
            var order = panel.Children.OfType<Control>().Select(child => child.Name ?? child.GetVisualDescendants().OfType<Control>().FirstOrDefault(inner => inner.Name?.StartsWith("TerminalAgentFact_", StringComparison.Ordinal) == true)?.Name).ToList();
            var ide = order.FindIndex(name => name is not null && name.Contains("ide", StringComparison.OrdinalIgnoreCase));
            var at = order.IndexOf("TerminalAgentFact_chrome");
            Require(at >= 0 && (ide < 0 || at > ide), $"The Chrome chip follows the IDE switch ({string.Join(",", order)}).");
            Console.WriteLine("PASS chat Chrome chip: lowercase with the Chrome mark, after the IDE switch");
        }
        finally { window.Close(); }
    }

    private static void PrimaryContrast()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.AwaitingPermission) };
        chat.Snapshot.Add(Item(new ChatQuestionItem("q", 1, "req-q", [new("Which?", [new("A"), new("B")])])));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var submit = view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQuestionSubmit");
            var disabled = ContrastOf(submit);
            view.Input.Text = "";
            Frame(window);
            var sendDisabled = ContrastOf(view.SendButton);
            view.Input.Text = "hello";
            Frame(window);
            var sendEnabled = ContrastOf(view.SendButton);
            Console.WriteLine($"contrast: send enabled {sendEnabled:0.0}, send disabled {sendDisabled:0.0}, submit disabled {disabled:0.0}");
            Require(sendEnabled >= 4.5, $"An enabled primary button reads (contrast {sendEnabled:0.0}).");
            Require(sendDisabled >= MinimumDisabledContrast && disabled >= MinimumDisabledContrast, $"A disabled primary button still reads (send {sendDisabled:0.0}, submit {disabled:0.0}).");
            view.QuestionPick((ChatQuestionItem)view.Transcript.Item("q")!, 0, "A");
            Frame(window);
            Require(ContrastOf(view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQuestionSubmit")) >= 4.5, "Submit answers reads once enabled.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private const double MinimumDisabledContrast = 3.0;

    // Up/Down recall history only from the first/last visual line: a soft-wrapped draft moves the caret between its wrapped lines first.
    // A finished background command's notice carries one trimmed line of the command, not the whole heredoc.
    // A short conversation fills its pane: the chat content spans the view and the composer sits on the pane's bottom edge, at every zoom and after a resize.
    private static void BottomPinned()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        for (var index = 0; index < 4; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 700, Height = 600, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            void Pinned(string when)
            {
                Frame(window); Frame(window);
                var content = view.GetVisualDescendants().OfType<Grid>().First(grid => grid.RowDefinitions.Count == 8);
                var top = content.TranslatePoint(default, view)!.Value.Y;
                var composer = content.Children.OfType<Control>().First(child => Grid.GetRow(child) == 6);
                var bottom = composer.TranslatePoint(new Point(0, composer.Bounds.Height + composer.Margin.Bottom), view)!.Value.Y;
                var scaled = content.Bounds.Height * view.Zoom;
                Require(Math.Abs(top) < 1 && Math.Abs(scaled - view.Bounds.Height) < 2, $"{when}: the chat content must fill the view (top {top:0.#}, height {scaled:0.#} of {view.Bounds.Height:0.#}).");
                Require(Math.Abs(view.Bounds.Height - bottom) < 2, $"{when}: the composer must sit on the pane's bottom edge (it ends {bottom:0.#} of {view.Bounds.Height:0.#}).");
            }
            Pinned("zoom 100%");
            view.SetZoom(1.25); Pinned("zoom 125%");
            view.SetZoom(0.8); Pinned("zoom 80%");
            window.Height = 900; Pinned("after growing");
            view.SetZoom(1); window.Height = 500; Pinned("after shrinking");
            window.Content = null; Frame(window); view.SetZoom(1.5); window.Content = new ContentControl { Content = view }; Pinned("remounted zoomed");
            ((ContentControl)window.Content).Content = null; window.Content = null; Frame(window); window.Content = view; view.SetZoom(1); Pinned("remounted");
            view.SetZoom(1); window.Height = 600;
            foreach (var width in new[] { 480, 360, 300, 240 }) { window.Width = width; Pinned($"width {width}"); }
            window.Width = 700; view.SetZoom(2.5); Pinned("zoom 250%");
            view.SetZoom(1); window.Width = 700;
            // A host that measures the chat unbounded and then arranges it narrower than it asked for must not leave it short and centred.
            window.Content = null; Frame(window); window.Content = new MeasureUnbounded { Child = view }; window.Width = 300; Pinned("measured unbounded, arranged narrow");
            var unbounded = (MeasureUnbounded)window.Content!; window.Content = null; unbounded.Child = null; Frame(window); window.Content = view; window.Width = 700;
            for (var index = 4; index < 40; index++) chat.Push(Item(Sample(index)));
            Pinned("long conversation");
            window.Height = 700; Pinned("long conversation, taller");
            view.SetZoom(1.75); Pinned("long conversation, zoomed");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // The overlay scrollbar of a long transcript must not lie over the rows' right edge (a focused row's border is drawn there).
    private static void ScrollbarClearOfRows()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        for (var index = 0; index < 40; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 700, Height = 400, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List.Scroller!;
            var bar = list.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().First(scroll => scroll.Orientation == Avalonia.Layout.Orientation.Vertical);
            Require(list.Extent.Height > list.Viewport.Height && bar.Bounds.Width > 0, "a long transcript must show its vertical scrollbar.");
            var content = (Control)list.Content!;
            var rowsRight = content.TranslatePoint(new Point(content.Bounds.Width, 0), window)!.Value.X;
            var barLeft = bar.TranslatePoint(default, window)!.Value.X;
            Require(rowsRight <= barLeft, $"the rows end at {rowsRight:0.#}, under the scrollbar that starts at {barLeft:0.#}.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private sealed class MeasureUnbounded : Decorator
    {
        protected override Size MeasureOverride(Size availableSize) { Child!.Measure(Size.Infinity); return availableSize; }
        protected override Size ArrangeOverride(Size finalSize) { Child!.Arrange(new Rect(finalSize)); return finalSize; }
    }

    private static void TaskNoticeBounded()
    {
        var command = "python3 - <<'EOF'\n" + string.Join("\n", Enumerable.Range(0, 40).Select(i => $"print('line {i}')")) + "\nEOF";
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Tasks = [new ChatTask("t1", ChatTaskKind.Shell, command, ChatTaskStatus.Running)] } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Tasks = [new ChatTask("t1", ChatTaskKind.Shell, command, ChatTaskStatus.Done)] }));
            Frame(window); Frame(window);
            var notice = view.Transcript.Rows.Select(row => row.Item).OfType<ChatNoticeItem>().Single(item => item.Id == "bg:t1");
            Require(!notice.Text.Contains('\n') && notice.Text.Length <= 160 && notice.Text.StartsWith("Background command finished: python3"), $"The notice shows one trimmed line ({notice.Text.Length} chars, newline {notice.Text.Contains('\n')}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // The task chips above the transcript are the running tasks only; finished ones are left as notices.
    private static void OnlyRunningChips()
    {
        ChatTask Shell(string id, ChatTaskStatus status) => new(id, ChatTaskKind.Shell, "echo " + id, status);
        var finished = Enumerable.Range(0, 5).Select(i => Shell("old" + i, ChatTaskStatus.Done)).ToList();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Tasks = [.. finished, Shell("live", ChatTaskStatus.Running)] } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            List<Control> Named(string prefix) => [.. view.GetVisualDescendants().OfType<Control>().Where(control => control.Name?.StartsWith(prefix) == true)];
            Require(Named("ChatTask_").Count == 1 && Named("ChatTask_")[0].Name == "ChatTask_live" && Named("ChatTaskStop_live").Count == 1, $"One running task keeps its chip and Stop among six ({Named("ChatTask_").Count} chips).");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Tasks = [.. finished, Shell("live", ChatTaskStatus.Done)] }));
            Frame(window); Frame(window);
            Require(Named("ChatTask_").Count == 0 && !view.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.Name == "ChatTaskStrip").IsVisible, "A finished task's chip goes and the strip hides.");
            Require(view.Transcript.Rows.Select(row => row.Item).OfType<ChatNoticeItem>().Any(item => item.Id == "bg:live"), "The finished task leaves its notice.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // Background items stay compact and capped: one line per item, a summary row when more than three run, a scroll inside a quarter of the pane.
    private static void StopButtonsStayWithChips()
    {
        static ChatTask Item(int i) => new("t" + i, i < 5 ? ChatTaskKind.Subagent : ChatTaskKind.Shell, new string('x', 6 + i * 3) + " task " + i, ChatTaskStatus.Running);
        foreach (var (width, height) in new[] { (380.0, 360.0), (700.0, 360.0), (700.0, 900.0) })
        {
            var tasksList = Enumerable.Range(0, 12).Select(Item).ToList();
            var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Tasks = tasksList } };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
            var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
            var window = new Window { Width = width, Height = height, Content = view, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window);
                var strip = view.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.Name == "ChatTaskStrip");
                var list = view.GetVisualDescendants().OfType<ScrollViewer>().First(panel => panel.Name == "ChatTasksScroll");
                var summary = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatTasksSummary");
                var label = (summary.Content as StackPanel)!.Children.OfType<TextBlock>().Single().Text;
                var cap = Math.Min(height * 0.25, height < 480 ? 3 * 28 : double.MaxValue);
                Require(strip.IsVisible && summary.IsVisible && !list.IsVisible, $"{width}x{height}: 12 items start collapsed behind the summary row.");
                Require(label == "5 subagents · 7 shells running", $"{width}x{height}: the summary names the kinds ({label}).");
                Require(strip.Bounds.Height <= 30, $"{width}x{height}: collapsed strip is one row ({strip.Bounds.Height}px).");
                summary.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Frame(window); Frame(window);
                Require(list.IsVisible, $"{width}x{height}: the toggle opens the list.");
                Require(strip.Bounds.Height <= cap + 1, $"{width}x{height}: expanded strip ({strip.Bounds.Height}px) stays within the cap ({cap}px).");
                Require(list.Extent.Height > list.Viewport.Height, $"{width}x{height}: the list scrolls inside the cap ({list.Extent.Height} in {list.Viewport.Height}).");
                var body = view.GetVisualDescendants().OfType<ChatList>().Single();
                Require(body.Bounds.Height >= height * 0.4, $"{width}x{height}: the thread keeps a usable height ({body.Bounds.Height}px).");
                foreach (var unit in list.GetVisualDescendants().OfType<StackPanel>().Where(panel => panel.Name?.StartsWith("ChatTaskUnit_") == true))
                {
                    var id = unit.Name!["ChatTaskUnit_".Length..];
                    Require(unit.Children.Count == 2 && unit.Children[0].Name == "ChatTask_" + id && unit.Children[1].Name == "ChatTaskStop_" + id, $"{width}x{height}: unit {id} holds its chip then its stop.");
                    Require(unit.Bounds.Height <= 28, $"{width}x{height}: unit {id} is one compact line ({unit.Bounds.Height}px).");
                    var stop = (Control)unit.Children[1];
                    Require(stop.Bounds.Width <= 28 && stop.Bounds.Height <= 28, $"{width}x{height}: stop {id} is small.");
                }
                // The first row's stop is reachable inside the list; a later row's after scrolling.
                var stopFirst = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatTaskStop_t0");
                Require(stopFirst.TranslatePoint(default, list) is { } at && at.Y >= -0.5 && at.Y + stopFirst.Bounds.Height <= list.Bounds.Height + 0.5, $"{width}x{height}: the first stop button is inside the list.");
                summary.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Frame(window); Frame(window);
                Require(!list.IsVisible, $"{width}x{height}: the toggle folds the list again.");
            }
            catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
            finally { window.Close(); }
        }
    }

    // The input history state machine alone (no window): gating, the one-press guard, the stash and its restore.
    internal static void InputHistoryMachine()
    {
        string[] entries = ["first", "second"];
        var nav = new InputHistory();
        const string draft = "my draft";
        Require(nav.Down(draft, 8, true, entries).Step == InputHistoryStep.None, "Down at the end outside history does nothing.");
        Require(nav.Down(draft, 3, true, entries).Step == InputHistoryStep.CaretToEnd && nav.State == InputHistoryState.Idle, "Down on the last line moves the caret to the end.");
        Require(nav.Down(draft, 3, false, entries).Step == InputHistoryStep.None, "Down off the last line is caret movement.");
        Require(new InputHistory().Up(draft, 8, 8, 8, true, []).Step == InputHistoryStep.CaretToStart, "Up on the first line moves the caret to the start even without history.");
        Require(nav.Up(draft, 8, 8, 8, false, entries).Step == InputHistoryStep.None && nav.State == InputHistoryState.Idle, "Up off the first line is caret movement.");
        Require(nav.Up(draft, 8, 8, 8, true, entries).Step == InputHistoryStep.CaretToStart && nav.State == InputHistoryState.Idle, "The first Up on a draft only moves to the start.");
        var move = nav.Up(draft, 0, 0, 0, true, entries);
        Require(move is { Step: InputHistoryStep.Show, Text: "second" } && nav.State == InputHistoryState.Browsing && nav.Stash == draft, "The second Up recalls the newest entry and stashes the draft.");
        move = nav.Up("second", 6, 6, 6, true, entries);
        Require(move.Text == "first", "Up on an unmodified recalled entry recalls the next older one directly.");
        Require(nav.Down("first", 5, false, entries).Step == InputHistoryStep.None, "Down off the last line is caret movement.");
        Require(nav.Down("first", 5, true, entries).Text == "second", "Down recalls the newer entry.");
        move = nav.Down("second", 6, true, entries);
        Require(move is { Step: InputHistoryStep.Show, Text: draft, SelectionStart: 8, SelectionEnd: 8 } && nav.State == InputHistoryState.Idle && nav.Stash is null, "Down past the newest entry restores the draft exactly.");
        nav.Up(draft, 3, 8, 8, true, entries); nav.Up(draft, 3, 8, 0, true, entries);
        move = nav.Escape();
        Require(move is { Text: draft, SelectionStart: 3, SelectionEnd: 8 } && nav.State == InputHistoryState.Idle, "Esc restores the draft with its selection.");
        Require(nav.Escape().Step == InputHistoryStep.None, "Esc outside history is not ours.");
        nav.Up("", 0, 0, 0, true, entries);
        Require(nav.State == InputHistoryState.Browsing && nav.Stash == "", "Up on an empty box recalls at once.");
        nav.TextChanged("second");
        Require(nav.State == InputHistoryState.Browsing, "The shown entry arriving as a change is not an edit.");
        nav.TextChanged("second!");
        Require(nav.State == InputHistoryState.BrowsingEdited && nav.Stash == "", "Editing a recalled entry keeps the stash.");
        Require(nav.Up("second!", 7, 7, 7, true, entries).Step == InputHistoryStep.CaretToStart, "Up on an edited entry first moves to the start.");
        Require(nav.Down("second!", 0, true, entries).Step == InputHistoryStep.CaretToEnd, "Down on an edited entry first moves to the end.");
        nav.TextChanged("second!!");
        Require(nav.Down("second!!", 8, true, entries) is { Step: InputHistoryStep.Show, Text: "" } && nav.State == InputHistoryState.Idle, "Down past the newest from an edited entry restores the stashed draft, not the edit.");
        nav.Up("", 0, 0, 0, true, entries);
        nav.Reset();
        Require(nav.State == InputHistoryState.Idle && nav.Stash is null, "Sending clears the stash.");
    }

    // Elapsed seconds read "45s", "10m 27s", "1h 02m 05s" everywhere in the chat.
    private static void DurationFormat()
    {
        foreach (var (seconds, expected) in new[] { (0L, "0s"), (59, "59s"), (60, "1m 00s"), (627, "10m 27s"), (3599, "59m 59s"), (3600, "1h 00m 00s"), (3725, "1h 02m 05s") })
            Require(ChatDuration.Format(seconds) == expected, $"{seconds}s reads '{expected}', got '{ChatDuration.Format(seconds)}'.");
    }

    // Up/Down history never destroys a draft: Down outside history is plain caret movement, and leaving history restores what was typed.
    private static void DraftSurvivesHistory()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatView.Histories[(Workspace, Chat)] = [new SentPrompt("first", [], 0), new SentPrompt("second", [], 0)];
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            void Press(Key key) => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            view.Input.Focus();
            view.Input.Text = "my draft"; view.Input.CaretIndex = 8; Frame(window);
            Press(Key.Down);
            Require(view.Input.Text == "my draft", $"Down outside history keeps the draft (got '{view.Input.Text}').");
            Press(Key.Up);
            Require(view.Input.Text == "my draft" && view.Input.CaretIndex == 0, "One Up on a draft only moves the caret to the start.");
            Press(Key.Up);
            Require(view.Input.Text == "second", "A second Up at the start recalls the newest prompt.");
            Press(Key.Down);
            Require(view.Input.Text == "my draft", $"Down past the newest entry restores the draft (got '{view.Input.Text}').");
            // The restored draft is Idle again with the caret at its end: the next Up first moves to the start, the one after recalls the newest, then older ones.
            Press(Key.Up);
            Require(view.Input.Text == "my draft" && view.Input.CaretIndex == 0, "Up on the restored draft only moves the caret to the start again.");
            Press(Key.Up); Press(Key.Up);
            Require(view.Input.Text == "first", "Up again reaches the older prompt.");
            Press(Key.Down); Press(Key.Down);
            Require(view.Input.Text == "my draft", $"Up Up Up Down Down returns to the draft (got '{view.Input.Text}').");
            Press(Key.Up); Press(Key.Up);
            view.Input.Text = "edited recall"; Frame(window);
            Press(Key.Down);
            Require(view.Input.Text == "edited recall" && view.Input.CaretIndex == 13, $"Editing a recalled entry keeps it; Down only moves the caret to the end (got '{view.Input.Text}').");
            Press(Key.Escape);
            Require(view.Input.Text == "my draft", $"Esc while browsing restores the stashed draft, not the edit (got '{view.Input.Text}').");
            // Down on the last visual line jumps to the end; mid-text it is plain one-line movement. Newline and soft-wrapped lines both count.
            foreach (var text in new[] { "alpha\nbeta\ngamma", string.Join(' ', Enumerable.Repeat("wrapping words", 60)) })
            {
                view.Input.Text = text; Frame(window); Frame(window);
                TextLayout Layout() => view.Input.GetVisualDescendants().OfType<TextPresenter>().First().TextLayout;
                var layout = Layout();
                Require(layout.TextLines.Count >= 3, $"The sample has several visual lines (got {layout.TextLines.Count}).");
                view.Input.CaretIndex = text.Length - 2; Frame(window);
                Press(Key.Down);
                Require(view.Input.CaretIndex == text.Length && view.Input.Text == text, $"Down on the last line moves the caret to the end (caret {view.Input.CaretIndex} of {text.Length}).");
                view.Input.CaretIndex = 1; Frame(window);
                var first = layout.GetLineIndexFromCharacterIndex(1, false);
                Press(Key.Down); Frame(window);
                var after = Layout().GetLineIndexFromCharacterIndex(view.Input.CaretIndex, false);
                Require(first == 0 && after == 1 && view.Input.Text == text, $"Down mid-text moves one line only (line {first} to {after}).");
            }
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    // A host that does not share drafts answers the draft method with an error: the view stops asking and keeps the draft client-locally.
    // Debug mode on: a quiet "Debug" chip with the line count toggles the panel; a chat without a log shows the restart hint on its chip and in the + menu; mode off shows neither.
    private static void DebugChip()
    {
        var on = true;
        Action? changed = null;
        var agent = TestAgent with { DebugModeOn = () => on, WatchDebugMode = callback => { changed = callback; return new Tereditor.Plugins.Chat.UI.EmptyWatch(); } };
        static Button? Chip(ChatView view) => view.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "TerminalAgentFact_debug");
        static bool Hint(ChatView view) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "TerminalAgentFact_debug" && control is not Button);
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { DebugLog = true } };
        chat.Debug.Add(new ChatDebugEntry(1, 1_700_000_001_000, ChatDebugDirection.ToAgent, 10, "user", "user", "{}"));
        chat.Debug.Add(new ChatDebugEntry(2, 1_700_000_002_000, ChatDebugDirection.FromAgent, 10, "system", "system/init", "{}"));
        var view = new ChatView(new ChatEnvironment(chat, agent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        try
        {
            for (var frame = 0; frame < 6; frame++) Frame(window);
            var chip = Chip(view);
            Require(chip is not null && view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "2") && !Hint(view), "With Debug mode on and a log, the composer row has a Debug chip with the line count.");
            Require(!view.DebugPanel!.IsVisible, "The panel starts closed.");
            chip!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(view.DebugPanel.IsVisible, "The chip opens the panel.");
            chip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(!view.DebugPanel.IsVisible, "The chip closes it again.");
            on = false;
            changed!();
            for (var frame = 0; frame < 4; frame++) Frame(window);
            Require(Chip(view) is null && !Hint(view), "With Debug mode off the chip is gone.");
        }
        finally { window.Close(); }

        on = true;
        var bare = new FakeChat();
        var bareView = new ChatView(new ChatEnvironment(bare, agent), Workspace, Chat);
        var bareWindow = new Window { Width = 900, Height = 600, Content = bareView };
        bareWindow.Show();
        try
        {
            for (var frame = 0; frame < 6; frame++) Frame(bareWindow);
            Require(Chip(bareView) is null && Hint(bareView), "A chat started before Debug mode was turned on shows the restart hint instead of the chip.");
            var row = bareView.BuildPlusMenu().Items.OfType<MenuItem>().Single(item => item.Name == "ChatDebugHint");
            Require(ToolTip.GetTip(row)?.ToString() == ChatView.DebugHint, "The + menu row names the hint.");
            on = false;
            changed!();
            for (var frame = 0; frame < 4; frame++) Frame(bareWindow);
            Require(!Hint(bareView) && bareView.BuildPlusMenu().Items.OfType<MenuItem>().All(item => item.Name != "ChatDebugHint"), "With Debug mode off the hint is gone from the row and the + menu.");
        }
        finally { bareWindow.Close(); }
    }

    // The debug log panel: offered only when the host keeps a log; lines in order with direction and summary, stream events hidden until asked for,
    // a filter, expandable pretty JSON, Copy and Copy all, Clear, a bound, and a virtualized list.
    private static void DebugPanel()
    {
        static ChatDebugEntry Line(long seq, ChatDebugDirection direction, string type, string summary, string text = "") =>
            new(seq, 1_700_000_000_000 + seq * 1000, direction, 100 + (int)seq, type, summary, text.Length > 0 ? text : "{\n  \"type\": \"" + type + "\"\n}");
        var plain = new FakeChat();
        var quietView = new ChatView(new ChatEnvironment(plain, TestAgent), Workspace, Chat);
        var quiet = new Window { Width = 900, Height = 600, Content = quietView };
        quiet.Show();
        try
        {
            Frame(quiet); Frame(quiet);
            Require(quietView.BuildPlusMenu().Items.OfType<MenuItem>().All(item => item.Name != "ChatDebugToggle") && !quietView.DebugPanel!.IsVisible, "A chat whose host keeps no debug log offers none.");
        }
        finally { quiet.Close(); }

        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { DebugLog = true } };
        chat.Debug.Add(Line(1, ChatDebugDirection.ToAgent, "control_request", "control_request/initialize"));
        chat.Debug.Add(Line(2, ChatDebugDirection.FromAgent, "system", "system/init"));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        try
        {
            for (var frame = 0; frame < 6; frame++) Frame(window);
            var panel = view.DebugPanel!;
            Require(panel.Total == 2 && !panel.IsVisible && chat.Calls.Contains(ChatContract.DebugLog.Name), "The log the host holds is fetched once the header says there is one, and the panel starts closed.");
            var toggle = view.BuildPlusMenu().Items.OfType<MenuItem>().Single(item => item.Name == "ChatDebugToggle");
            toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            for (var frame = 0; frame < 3; frame++) Frame(window);
            Require(panel.IsVisible, "The + menu's Debug log row opens the panel.");
            Require(view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "ChatDebugNote" && text.Text == "Credentials are hidden"), "The header says the credentials are hidden.");
            chat.Handler!(new ChatDebugPush(Workspace, Chat, [
                Line(3, ChatDebugDirection.ToAgent, "user", "user (text: hello)", "{\n  \"type\": \"user\"\n}"),
                Line(4, ChatDebugDirection.FromAgent, "stream_event", "stream_event/content_block_delta"),
                Line(5, ChatDebugDirection.FromAgent, "assistant", "assistant (text: Hi there)"),
                Line(6, ChatDebugDirection.Stderr, "stderr", "warning text"),
                Line(2, ChatDebugDirection.FromAgent, "system", "system/init")]));
            for (var frame = 0; frame < 3; frame++) Frame(window);
            Require(panel.Total == 6 && panel.Shown == 5 && panel.Rows.Select(row => row.Entry.Seq).SequenceEqual([1, 2, 3, 5, 6]), "Lines arrive in order, a line already held is not listed twice, and stream events are hidden by default.");
            panel.ShowStreamEvents = true; Frame(window);
            Require(panel.Shown == 6, "The Stream events toggle brings the stream lines back.");
            panel.ShowStreamEvents = false;
            panel.Filter = "ASSISTANT"; Frame(window);
            Require(panel.Shown == 1 && panel.Rows[0].Entry.Seq == 5, "The filter matches a line's type or summary, ignoring case.");
            panel.Filter = ""; Frame(window);
            var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
            Require(texts.Contains("to Claude") && texts.Contains("from Claude") && texts.Contains("stderr") && texts.Contains("user (text: hello)"), "Each line names its direction and carries its summary.");
            // Open one line: the pretty JSON shows in a read-only box.
            panel.Toggle(panel.Rows[2]); Frame(window); Frame(window);
            Require(view.GetVisualDescendants().OfType<TextBox>().Any(box => box.Name == "ChatDebugText" && box.IsReadOnly && (box.Text ?? "").Contains("\"type\": \"user\"")), "Opening a line shows its JSON.");
            // Copy.
            var copied = new List<string>();
            panel.Copier = text => { copied.Add(text); return Task.CompletedTask; };
            view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatDebugCopy").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatDebugCopyAll").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(copied.Count == 2 && copied[0] == panel.Rows[0].Entry.Text, "A line's Copy puts its text on the clipboard.");
            var all = copied[1];
            Require(all.Contains("to Claude") && all.Contains("from Claude") && all.Contains("stderr") && all.Contains("control_request/initialize") && all.IndexOf("system/init", StringComparison.Ordinal) < all.IndexOf("assistant (text: Hi there)", StringComparison.Ordinal)
                && !all.Contains("content_block_delta") && all.Contains("\"type\": \"user\""), "Copy all gives the shown lines in order, each with its heading and text.");
            Require(ChatDebugPanel.Heading(Line(1, ChatDebugDirection.ToAgent, "x", "s"), "Claude").EndsWith(" to Claude 101 B s", StringComparison.Ordinal), "A heading reads direction, size and summary.");

            // The bound, and a list that realizes only what it shows.
            panel.ShowStreamEvents = true;
            chat.Handler!(new ChatDebugPush(Workspace, Chat, [.. Enumerable.Range(10, 2100).Select(seq => Line(seq, ChatDebugDirection.FromAgent, "stream_event", "stream_event/content_block_delta"))]));
            for (var frame = 0; frame < 4; frame++) Frame(window);
            Require(panel.Total == ChatDebugLimits.MaxEntries && panel.Rows[0].Entry.Seq == 2109 - ChatDebugLimits.MaxEntries + 1 && panel.Rows[^1].Entry.Seq == 2109, $"The view keeps the last {ChatDebugLimits.MaxEntries} lines ({panel.Total}).");
            Require(panel.List.GetVisualDescendants().OfType<ListBoxItem>().Count() is > 0 and < 100, "Only the visible lines are realized.");
            // A selected line moves up as the bound drops older ones; the list must still show every line once (ListEdits).
            var picked = panel.Rows[panel.Rows.Count / 2];
            panel.List.SelectedItem = picked;
            for (var frame = 0; frame < 4; frame++) Frame(window);
            panel.List.ScrollIntoView(panel.Rows.Count - 1);
            for (var frame = 0; frame < 4; frame++) Frame(window);
            chat.Handler!(new ChatDebugPush(Workspace, Chat, [.. Enumerable.Range(2200, 3).Select(seq => Line(seq, ChatDebugDirection.FromAgent, "stream_event", "stream_event/content_block_delta"))]));
            for (var frame = 0; frame < 4; frame++) Frame(window);
            var drawn = panel.List.GetRealizedContainers().Select(item => (At: panel.List.IndexFromContainer(item), item.DataContext)).ToList();
            var wrong = drawn.Count(row => row.At < 0 || !ReferenceEquals(panel.Rows[row.At], row.DataContext));
            Require(drawn.Any(row => ReferenceEquals(row.DataContext, picked)) && wrong == 0,
                $"Dropping older lines brings the selected one into view with every row at its own place ({wrong} of {drawn.Count} are not).");
            chat.Handler!(new ChatDebugPush(Workspace, Chat, [.. Enumerable.Range(3000, 12).Select(seq => Line(seq, ChatDebugDirection.FromAgent, "assistant", "big", new string('x', 900_000)))]));
            Frame(window);
            Require(panel.Chars <= ChatDebugLimits.MaxChars, "The view keeps under 8 MB of text.");

            // Clear empties the view and asks the host to empty its copy.
            view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatDebugClear").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var frame = 0; frame < 3; frame++) Frame(window);
            Require(panel.Total == 0 && chat.Calls.Contains(ChatContract.DebugClear.Name), "Clear empties the list and the host's log.");
            view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatDebugClose").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window);
            Require(!panel.IsVisible, "Close hides the panel.");
        }
        finally { window.Close(); }
    }

    private static void DraftWithoutHost()
    {
        Require(ChatView.MapCaret("hello world", "hello brave world", 11) == 17 && ChatView.MapCaret("hello world", "hello brave world", 3) == 3 &&
            ChatView.MapCaret("hello world", "hello brave world", 8) == 14 && ChatView.MapCaret("abc", "", 2) == 0 && ChatView.MapCaret("abcdef", "abXYef", 3) == 3,
            "A remote draft keeps the caret at the end, before the change and after it, and clamps in the changed part.");
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatView.ForgetLocalDrafts();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window);
            view.Input.Text = "typed here"; Frame(window);
            E2eWorkspace.Settle(500);
            Require(chat.DraftWrites.SequenceEqual(["typed here"]), $"The view tries the draft method once, debounced ({chat.DraftWrites.Count} writes).");
            view.Input.Text = "typed here too"; Frame(window);
            E2eWorkspace.Settle(500);
            Require(chat.DraftWrites.Count == 1, "After the host refused the draft method the view stops sending drafts.");
            window.Close();
            var again = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
            window = new Window { Width = 600, Height = 500, Content = again, Background = Ui.Surface };
            window.Show();
            Frame(window);
            Require(again.Input.Text == "typed here too", "Without a draft host the local copy still restores the text.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); ChatView.ForgetLocalDrafts(); }
    }

    private static void WrappedHistory()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatView.Histories[(Workspace, Chat)] = [new SentPrompt("previous prompt", [], 0)];
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 260, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            void Press(Key key) => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            view.Input.Focus();
            var wrapped = string.Join(" ", Enumerable.Repeat("wrapping", 20));
            view.Input.Text = wrapped; Frame(window); Frame(window);
            view.Input.CaretIndex = wrapped.Length; Frame(window);
            Press(Key.Up);
            Require(view.Input.Text == wrapped && view.Input.CaretIndex < wrapped.Length, $"Up on a wrapped second visual line moves the caret and keeps the draft (caret {view.Input.CaretIndex}).");
            view.Input.CaretIndex = 0; Frame(window);
            Press(Key.Down);
            Require(view.Input.Text == wrapped && view.Input.CaretIndex > 0, $"Down on the first visual line of a wrapped draft moves the caret and keeps the draft (caret {view.Input.CaretIndex}).");
            view.Input.CaretIndex = 0; Frame(window);
            Press(Key.Up);
            Require(view.Input.Text == "previous prompt", "Up on the first visual line recalls the previous prompt.");
            view.Input.Text = "short"; view.Input.CaretIndex = 5; Frame(window);
            Press(Key.Up); Press(Key.Up);
            Require(view.Input.Text == "previous prompt", "A single-line draft recalls history on the second Up.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    // A sent message comes back from history with its pointers and images, and the send carries them again. A draft's own image is kept
    // beside a recalled message and comes back on Esc. Over the recall budget the oldest images go: their pointers recall as plain text with a note.
    private static void ImageHistoryRecall()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
        void PressUp() => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
        void PressEsc() => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        var budget = ChatView.RecalledImageBudget;
        var file = Path.Combine(Path.GetTempPath(), "tereditor-recall-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        File.WriteAllBytes(file, png);
        try
        {
            Frame(window); Frame(window);
            view.Input.Text = "see"; view.Input.CaretIndex = 3;
            view.AddPasted(png, "image/png");
            view.Input.CaretIndex = view.Input.Text!.Length;
            view.AddPasted(png, "image/png");
            view.Input.Text += "now";
            Await(view.Submit());
            Require(chat.SendParams.Last() is { Text: "see [Image #1] [Image #2] now", Attachments: [{ Name: "Image #1" }, { Name: "Image #2" }] }, "The first send carries two images.");

            // Up on the empty box recalls the message: the pointers, both images and their chips come back.
            PressUp(); Frame(window);
            Require(view.Input.Text == "see [Image #1] [Image #2] now" && view.Attachments is [{ Name: "Image #1", Data.Length: > 0 }, { Name: "Image #2", Data.Length: > 0 }], $"Up recalls the sent text with its images ('{view.Input.Text}').");
            Require(view.GetVisualDescendants().OfType<Button>().Count(button => button.Name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true) == 2, "The recalled images draw their chips.");
            Require(view.DraftNote is null, "A recall whose images are all kept shows no note.");

            // The send carries the recalled pointers and images again.
            Await(view.Submit());
            Require(chat.SendParams.Last() is { Text: "see [Image #1] [Image #2] now", Attachments: [{ Name: "Image #1", Data.Length: > 0 }, { Name: "Image #2", Data.Length: > 0 }] }, "The send after a recall carries the same pointers and images.");

            // A draft's own image is kept beside the recalled message and comes back on Esc.
            ChatView.ForgetLocalDrafts();
            view.Input.Text = "";
            view.AddPasted(png, "image/png");
            Require(view.Input.Text == "[Image #1] ", "A draft gets its own image.");
            PressUp(); PressUp();
            Require(view.Input.Text == "see [Image #1] [Image #2] now" && view.Attachments.Count == 2, $"Up recalls the message over the draft ('{view.Input.Text}').");
            PressEsc();
            Require(view.Input.Text == "[Image #1] " && view.Attachments is [{ Name: "Image #1", Data.Length: > 0 }], $"Esc puts the draft back with its own image ('{view.Input.Text}').");

            // An image that came from a file is not kept: the file is read again for the recall, and one that is gone is plain text.
            ChatView.ForgetLocalDrafts();
            view.Input.Text = "";
            view.AddAttachment(file);
            Await(view.Submit());
            Require(chat.SendParams.Last() is { Attachments: [{ Data.Length: > 0 }] }, "A picked image goes out with its bytes.");
            Require(ChatView.Histories[(Workspace, Chat)][^1].Images is [{ Item: { Data: null, Path.Length: > 0 } }], "The history keeps a picked image's path, not its bytes.");
            PressUp();
            Await(view.Submit());
            Require(chat.SendParams.Last() is { Attachments: [{ Name: "Image #1", Data.Length: > 0 }] }, "A recalled message reads its picked image again before it goes out.");
            File.Delete(file);
            PressUp();
            E2eWorkspace.Until(() => view.Attachments.Count == 0 && view.DraftNote is not null);
            Require(view.Input.Text!.Contains("[Image #1]", StringComparison.Ordinal), "A picked image whose file is gone recalls as plain text.");

            // Over the budget the images are dropped: the pointer recalls as plain text, the composer says so, and nothing is sent for it.
            ChatView.ForgetLocalDrafts();
            ChatView.RecalledImageBudget = 0;
            view.Input.Text = "";
            view.AddPasted(png, "image/png");
            view.Input.Text += "dropped";
            Await(view.Submit());
            PressUp(); Frame(window);
            Require(view.Input.Text == "[Image #1] dropped" && view.Attachments.Count == 0, $"A dropped image recalls as plain text ('{view.Input.Text}').");
            Require(view.DraftNote is { } note && note.Contains("no longer kept", StringComparison.Ordinal), $"A recalled pointer without its image has a note ('{view.DraftNote}').");
            Await(view.Submit());
            Require(chat.SendParams.Last() is { Text: "[Image #1] dropped", Attachments: null or [] }, "A send of a dropped pointer carries no image.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); File.Delete(file); ChatView.RecalledImageBudget = budget; ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    // A long file name and a pasted image in a narrow composer: every chip stays inside the composer (trimmed or wrapped, never cut off at its edge)
    // and its close mark is inside too, so it can still be reached.
    // An image is one [Image #N] token in the box and the token is the only handle: numbers count up, a token is one unit for Backspace and the
    // caret, deleting it (or its chip) drops the image, Undo brings both back, and a send carries exactly the images whose token is in the text.
    private static void ImageTokens()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
        var file = Path.Combine(Path.GetTempPath(), "tereditor-token-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        File.WriteAllBytes(file, png);
        try
        {
            Frame(window); Frame(window);
            view.Input.Text = "compare with";
            view.Input.CaretIndex = 8;
            view.AddPasted(png, "image/png");
            Require(view.Input.Text == "compare [Image #1] with" && view.Attachments is [{ Name: "Image #1", Data.Length: > 0 }], $"A pasted image puts a token at the caret ('{view.Input.Text}').");
            view.Input.CaretIndex = view.Input.Text.Length;
            view.AddPasted(png, "image/png");
            Require(view.Input.Text == "compare [Image #1] with [Image #2] " && view.Attachments.Select(item => item.Name).SequenceEqual(["Image #1", "Image #2"]), $"The next image is #2, after a space ('{view.Input.Text}').");
            view.AddAttachment(file);
            E2eWorkspace.Until(() => view.Attachments.Count == 3 && view.Attachments[2].Data is { Length: > 0 });
            Require(view.Attachments[2] is { Name: "Image #3", Path: var picked } && picked == file && view.Input.Text!.EndsWith("[Image #3] ", StringComparison.Ordinal), "A picked or dropped image file is a token too, with its path kept and its bytes read.");

            // Backspace next to a token removes it whole, and its image leaves the message.
            var at = view.Input.Text!.IndexOf("[Image #2]", StringComparison.Ordinal) + "[Image #2]".Length;
            view.Input.CaretIndex = at;
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Back, KeyModifiers = KeyModifiers.None });
            Require(!view.Input.Text!.Contains("[Image #2]", StringComparison.Ordinal) && view.Attachments.Select(item => item.Name).SequenceEqual(["Image #1", "Image #3"]), $"Backspace removes the whole token and its image ('{view.Input.Text}').");
            Frame(window);
            var chipNames = view.GetVisualDescendants().OfType<Button>().Select(button => button.Name).Where(name => name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true).ToArray();
            Require(chipNames.SequenceEqual(["ChatAttachment_Image #1", "ChatAttachment_Image #3"]), "The preview chips follow the tokens: " + string.Join(",", chipNames));

            // Its chip's close mark removes the token from the text.
            view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatAttachment_Image #1").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(!view.Input.Text!.Contains("[Image #1]", StringComparison.Ordinal) && view.Attachments.Select(item => item.Name).SequenceEqual(["Image #3"]), $"A chip's remove takes its token out of the text ('{view.Input.Text}').");

            // Hand-typed or recalled tokens with no image are plain text, and a new image goes past them.
            view.Input.Text = "see [Image #7] and [Image #9]";
            Require(view.Attachments.Count == 0, "A token with no image is plain text and carries nothing.");
            view.Input.CaretIndex = view.Input.Text.Length;
            view.AddPasted(png, "image/png");
            Require(view.Attachments is [{ Name: "Image #10" }] && view.Input.Text.EndsWith(" [Image #10] ", StringComparison.Ordinal), $"A new token never reads as an old one ('{view.Input.Text}').");

            // A send keeps the pointer text and carries only the images that are in it; the draft starts again at #1.
            view.Input.Text += "now";
            Await(view.Submit());
            var sent = chat.SendParams.Last();
            Require(sent.Text == "see [Image #7] and [Image #9] [Image #10] now" && sent.Attachments is [{ Name: "Image #10", Kind: "image", MediaType: "image/png", Data.Length: > 0 }], $"The send keeps the pointer text with one image ('{sent.Text}', {sent.Attachments?.Count}).");
            Require(view.Attachments.Count == 0 && view.Input.Text is null or "", "The box and its images are empty after a send.");
            view.AddPasted(png, "image/png");
            Require(view.Input.Text == "[Image #1] ", "Numbering starts again with the next message.");

            // The bubble keeps the pointer in its text and draws no second chip for the image.
            using var bubble = ChatRowLayout.Build(new ChatRow(new ChatUserItem("m9", 9, "look at [Image #1] now") { Attachments = [new ChatAttachment("Image #1", "") { Kind = "image" }] }, 0, 1, false, null), 500, true);
            Require(string.Join("|", bubble.Parts().Select(part => part.Text)) == "look at [Image #1] now", "A sent message shows its pointer text, once.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); File.Delete(file); ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    private static void AttachmentChipsContained()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 300, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            view.AddAttachment("/tmp/a-very-long-attachment-file-name-that-cannot-fit-the-narrow-composer-at-all.md");
            view.AddPasted(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII="), "image/png");
            Frame(window); Frame(window);
            var chips = view.GetVisualDescendants().OfType<Button>().Where(button => button.Name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true).ToArray();
            Require(chips.Length == 2, "Both attachment chips are drawn.");
            var limit = view.Bounds.Width;
            foreach (var chip in chips)
            {
                var left = chip.TranslatePoint(new Point(), view)!.Value.X;
                Require(left >= 0 && left + chip.Bounds.Width <= limit + 0.5, $"Chip {chip.Name} lies inside the composer ({left}..{left + chip.Bounds.Width} of {limit}).");
                var close = chip.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "\u00D7");
                var closeRight = close.TranslatePoint(new Point(close.Bounds.Width, 0), view)!.Value.X;
                Require(closeRight <= limit + 0.5, $"Chip {chip.Name} keeps its close mark reachable ({closeRight} of {limit}).");
            }
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); ChatView.ForgetLocalDrafts(); }
    }

    // Paste is the composer's own: an image (or files) on the clipboard becomes an attachment chip with its bytes, by the key, Shift+Insert and
    // the box's Paste; a clipboard of text only still goes into the box. Exercised on the headless in-memory clipboard, not the real macOS pasteboard.
    private static void PasteImages()
    {
        var notes = new List<string>();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { Notify = (_, title, detail) => notes.Add(title + ": " + detail) }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
        var file = Path.Combine(Path.GetTempPath(), "tereditor-paste-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        File.WriteAllBytes(file, png);
        try
        {
            Frame(window); Frame(window);
            view.Input.Text = "";
            view.Input.Focus();
            var clipboard = window.Clipboard!;
            void Paste(KeyModifiers modifiers, Key key) => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            int Chips() => view.GetVisualDescendants().OfType<Button>().Count(button => button.Name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true);

            // The in-memory clipboard hands back the very bitmap it was given, which a paste disposes: each paste gets a fresh one.
            void SetImage() => Await(Avalonia.Input.Platform.ClipboardExtensions.SetBitmapAsync(clipboard, new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png))));
            SetImage();
            Paste(KeyModifiers.Meta, Key.V);
            E2eWorkspace.Until(() => view.Attachments.Count == 1);
            Require(view.Attachments[0] is { Kind: "image", MediaType: "image/png", Data.Length: > 0 } && Chips() == 1 && view.Input.Text == "[Image #1] ", $"Cmd+V with an image on the clipboard attaches it with its bytes, a chip and an [Image #1] token ({view.Attachments[0]}, chips {Chips()}, text '{view.Input.Text}').");
            E2eWorkspace.Until(() => view.GetVisualDescendants().OfType<Image>().Any(image => image.Name == "ChatAttachmentPreview" && image.Source is not null));
            SetImage();
            Paste(KeyModifiers.Shift, Key.Insert);
            E2eWorkspace.Until(() => view.Attachments.Count == 2);
            SetImage();
            Paste(KeyModifiers.Control, Key.V);
            E2eWorkspace.Until(() => view.Attachments.Count == 3);
            view.GetVisualDescendants().OfType<Button>().First(button => button.Name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(view.Attachments.Count == 2 && Chips() == 2, "A chip removes its attachment, and the others stay.");

            // Files on the clipboard: an image file is read and sent inline too.
            var item = window.StorageProvider.TryGetFileFromPathAsync(new Uri(file));
            Await(item);
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetFileAsync(clipboard, item.Result!));
            Paste(KeyModifiers.Meta, Key.V);
            E2eWorkspace.Until(() => view.Attachments.Count == 3 && view.Attachments.All(image => image.Data is { Length: > 0 }));
            Require(view.Attachments.Any(image => image.Path == file && image.MediaType == "image/png"), "A file on the clipboard attaches by path, with its bytes read for an image.");

            // Text only: the box takes it as before, and nothing is attached.
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, "plain words"));
            Paste(KeyModifiers.Meta, Key.V);
            E2eWorkspace.Until(() => view.Input.Text?.Contains("plain words", StringComparison.Ordinal) == true);
            Require(view.Attachments.Count == 3, "A text-only clipboard is pasted into the box.");

            // Nothing usable: the note says what the clipboard had, so the next failure can be told apart.
            Await(clipboard.ClearAsync());
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetValueAsync(clipboard, Avalonia.Input.DataFormat.CreateStringApplicationFormat("tereditor-test"), "x"));
            view.Input.Text = "";
            Frame(window);
            Await(view.PasteAttachments());
            var note = view.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatPasteNote");
            try { E2eWorkspace.Until(() => note.IsVisible); } catch (InvalidOperationException) { Console.WriteLine("paste notes: note '" + note.Text + "' visible " + note.IsVisible + " " + string.Join("|", notes) + " formats: " + string.Join(",", Avalonia.Input.Platform.ClipboardExtensions.GetDataFormatsAsync(clipboard).GetAwaiter().GetResult().Select(format => format.Identifier)) + " attachments " + view.Attachments.Count + " text '" + view.Input.Text + "'"); throw; }
            Require(note.Text!.StartsWith("Nothing to paste. The clipboard has: ", StringComparison.Ordinal) && note.Text.Contains("tereditor-test", StringComparison.Ordinal), "A paste of nothing usable says so and what the clipboard held: " + note.Text);
            var command = view.BuildPlusMenu().Items.OfType<MenuItem>().First(item => item.Name == "ChatCommandMenu");
            Require(ToolTip.GetTip(command) as string == "Show command menu (/)" && command.Icon is not null && ((Panel)command.Header!).Children.OfType<TextBlock>().All(text => text.Text != "/"), "The command menu row has an icon and its tooltip, not a bare slash.");

            // Over the cap: refused with a message.
            view.AddPasted(new byte[ChatView.MaxAttachmentBytes + 1], "image/png");
            Require(view.Attachments.Count == 0 && notes.Any(note => note.Contains("too large", StringComparison.Ordinal)), "An image over the cap is refused with a message (the box was cleared, so no token is left).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); File.Delete(file); ChatView.ForgetLocalDrafts(); }
    }

    // A big paste goes into the box as one token and is sent as what was pasted. Cmd+Shift+V pastes plainly, Backspace and Delete take the whole
    // token, the caret never rests inside one, the box's menu puts the text back, and a rebuilt view keeps the token and its text.
    private static void PasteCollapse()
    {
        static string Lines(int count) => string.Join('\n', Enumerable.Range(1, count).Select(line => "line " + line));
        Require(!PastedTexts.Collapses(Lines(10)) && PastedTexts.Collapses(Lines(11)) && !PastedTexts.Collapses(Lines(10) + "\n")
            && !PastedTexts.Collapses(new string('x', 1000)) && PastedTexts.Collapses(new string('x', 1001)),
            "A paste collapses over 10 lines or over 1000 characters; a final line break starts no line.");
        Require(PastedTexts.Token(3, 12) == "[Pasted text #3 +12 lines]" && PastedTexts.Token(1, 1) == "[Pasted text #1 +1 line]", "The token names the paste and its lines.");
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatView.ForgetLocalDrafts();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        var big = Lines(12);
        string Token(int number) => PastedTexts.Token(number, 12);
        void Press(Key key, KeyModifiers modifiers = KeyModifiers.None) { view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers }); Frame(window); }
        try
        {
            Frame(window);
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(window.Clipboard!, big));
            view.Input.Focus();
            view.Input.Text = "see "; view.Input.SelectionStart = view.Input.SelectionEnd = view.Input.CaretIndex = 4; Frame(window);
            Press(Key.V, KeyModifiers.Meta);
            E2eWorkspace.Until(() => view.Input.Text == "see " + Token(1));
            Press(Key.End); // any other key ends the paste-again window
            Press(Key.V, KeyModifiers.Control);
            E2eWorkspace.Until(() => view.Input.Text == "see " + Token(1) + Token(2));

            // Delete before a token and Backspace after one take it whole.
            view.Input.SelectionStart = view.Input.SelectionEnd = view.Input.CaretIndex = ("see " + Token(1)).Length; Frame(window);
            Press(Key.Delete);
            Require(view.Input.Text == "see " + Token(1), $"Delete before a token removes the whole token (got '{view.Input.Text}').");
            Press(Key.V, KeyModifiers.Meta);
            E2eWorkspace.Until(() => view.Input.Text == "see " + Token(1) + Token(3));
            Press(Key.Back);
            Require(view.Input.Text == "see " + Token(1), $"Backspace after a token removes the whole token (got '{view.Input.Text}').");

            // A caret put inside a token goes to one of its edges.
            view.Input.SelectionStart = view.Input.SelectionEnd = view.Input.CaretIndex = 6; Frame(window); Frame(window);
            Require(view.Input.CaretIndex is 4 || view.Input.CaretIndex == 4 + Token(1).Length, $"The caret never rests inside a token (at {view.Input.CaretIndex}).");

            // The override: Cmd+Shift+V puts the text itself in the box.
            view.Input.SelectionStart = view.Input.SelectionEnd = view.Input.CaretIndex = view.Input.Text!.Length; Frame(window);
            Press(Key.V, KeyModifiers.Meta | KeyModifiers.Shift);
            E2eWorkspace.Until(() => view.Input.Text == "see " + Token(1) + big);
            Require(view.Input.ContextFlyout is MenuFlyout { Items: var items } && items.OfType<MenuItem>().Any(item => item.Name == "ChatInputPastePlain") && items.OfType<MenuItem>().Any(item => item.Name == "ChatExpandPasted"),
                "The box's menu offers a plain paste and expanding a token.");

            // A rebuilt view keeps the token and its text, and the send carries the text.
            window.Close();
            view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
            window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
            window.Show();
            Frame(window);
            Require(view.Input.Text == "see " + Token(1) + big, $"A rebuilt view restores the draft with its token (got '{view.Input.Text}').");
            Await(view.Submit()); Frame(window);
            Require(chat.Sends.LastOrDefault() == "see " + big + big, $"The send replaces the token by the pasted text (sent '{chat.Sends.LastOrDefault()}').");
            Require(chat.DraftWrites.LastOrDefault() == "see " + big + big, "The draft that goes to the host carries the pasted text, not the token.");
            Require(view.Input.Text is null or "" && view.Pasted is null, "A send clears the draft's pastes.");

            // Numbering starts again with the next draft, and the menu's Expand puts the text back.
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(window.Clipboard!, big));
            view.Input.Focus();
            Press(Key.V, KeyModifiers.Meta);
            E2eWorkspace.Until(() => view.Input.Text == Token(1));
            Require(view.ExpandPasted() && view.Input.Text == big, $"Expand puts the pasted text back in the box (got '{view.Input.Text}').");
            view.Input.Text = Token(1).Replace("12", "13", StringComparison.Ordinal); Frame(window);
            Require(!view.ExpandPasted(), "A token edited by hand is plain text.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    // Pressing paste again right after a paste that collapsed puts the text in full; the note says so while the window is open.
    private static void PasteAgain()
    {
        static string Lines(int count) => string.Join('\n', Enumerable.Range(1, count).Select(line => "line " + line));
        Require(ChatView.PasteKeyName(KeyModifiers.Meta) == "Cmd" && ChatView.PasteKeyName(KeyModifiers.Control) == "Ctrl", "The hint names Cmd where the command key is Meta and Ctrl elsewhere.");
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatView.ForgetLocalDrafts();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 600, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        var big = Lines(12);
        var small = Lines(3);
        var saved = ChatView.PasteAgainWindow;
        string Token(int number) => PastedTexts.Token(number, 12);
        void Press(Key key, KeyModifiers modifiers = KeyModifiers.None) { view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers }); Frame(window); }
        void Clip(string text) => Await(Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(window.Clipboard!, text));
        void Caret(int at) { view.Input.SelectionStart = view.Input.SelectionEnd = view.Input.CaretIndex = at; Frame(window); Frame(window); }
        void Reset() { view.Input.Text = ""; Frame(window); }
        void PasteKey() { Press(Key.V, KeyModifiers.Meta); }
        var note = () => view.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatPasteNote");
        try
        {
            Frame(window);
            view.Input.Focus();
            Clip(big);

            // The second paste inside the window expands the token; the hint shows meanwhile and goes with it.
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text == Token(1));
            Require(note().IsVisible && note().Text!.Contains("again to paste all 12 lines", StringComparison.Ordinal) && note().Text!.Contains("+V", StringComparison.Ordinal), $"A collapsed paste shows the hint (got '{note().Text}').");
            Require(OperatingSystem.IsAndroid() || note().Text!.StartsWith("Press Cmd+V", StringComparison.Ordinal) || note().Text!.StartsWith("Press Ctrl+V", StringComparison.Ordinal), "The hint names the key.");
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text == big);
            Require(!note().IsVisible, "The hint goes when the text is pasted in full.");

            // Shift+Insert and the box's own Paste count as paste.
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text == Token(1) || view.Input.Text == Token(2));
            Press(Key.Insert, KeyModifiers.Shift);
            E2eWorkspace.Until(() => view.Input.Text == big);

            // After the window a second paste adds a second token, and the hint is gone.
            ChatView.PasteAgainWindow = TimeSpan.FromMilliseconds(300);
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("[Pasted", StringComparison.Ordinal));
            var first = view.Input.Text!;
            E2eWorkspace.Until(() => !note().IsVisible);
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.Length > first.Length);
            Require(view.Input.Text!.StartsWith(first, StringComparison.Ordinal) && view.Input.Text != first + big && view.Input.Text!.Count(c => c == '[') == 2, $"After the window a paste adds a second token (got '{view.Input.Text}').");
            ChatView.PasteAgainWindow = saved;

            // An edit or a caret move in between resets the window.
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("[Pasted", StringComparison.Ordinal));
            var one = view.Input.Text!;
            view.Input.Text = one + "x"; Caret(one.Length + 1); Caret(one.Length);
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.Length > one.Length + 1);
            Require(view.Input.Text!.Count(c => c == '[') == 2, $"An edit between two pastes resets the window (got '{view.Input.Text}').");
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("[Pasted", StringComparison.Ordinal));
            var two = view.Input.Text!;
            Caret(0); Caret(two.Length);
            Require(!note().IsVisible, "A caret move takes the hint off.");
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.Length > two.Length);
            Require(view.Input.Text!.Count(c => c == '[') == 2, $"A caret move between two pastes resets the window (got '{view.Input.Text}').");
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("[Pasted", StringComparison.Ordinal));
            Press(Key.Left); Press(Key.Right);
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.Count(c => c == '[') == 2);

            // Another text on the clipboard does not expand, and a small paste has no token and no hint.
            Reset(); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("[Pasted", StringComparison.Ordinal));
            var other = Lines(13) + "!";
            Clip(other); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text!.Count(c => c == '[') == 2);
            Reset(); Clip(small); PasteKey();
            E2eWorkspace.Until(() => view.Input.Text == small);
            Require(!note().IsVisible, "A small paste shows no hint.");
            PasteKey();
            E2eWorkspace.Until(() => view.Input.Text == small + small);
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { ChatView.PasteAgainWindow = saved; window.Close(); ChatView.Histories.Remove((Workspace, Chat)); ChatView.ForgetLocalDrafts(); }
    }

    // Every clickable text in the drawn list shows it: a hand, a wash and an underline under the pointer, and a ring on the target keyboard focus is on.
    private static void HoverAffordance()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "a short prompt") { Uuid = "u-1" }));
        chat.Snapshot.Add(Item(new ChatUserItem("long", 2, string.Join(" ", Enumerable.Repeat("a long prompt that folds with Show more", 12)))));
        chat.Snapshot.Add(Item(new ChatToolItem("tool", 3, "Bash", JsonSerializer.SerializeToElement(new { command = "echo hello world" }), ChatToolState.Done) { Summary = "echo hello world" }));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            Point In(string id, double x, double y) => new(origin.X + x, origin.Y + list.RowTop(id) + y);
            // Sweep the long prompt for its Show more: the pointer becomes a hand over it and the painted state changes.
            var paints = list.HoverPaints;
            var found = false;
            for (double y = 10; y < list.VisibleRows().First(row => row.Row.Id == "long").Height && !found; y += 4)
                for (double x = 20; x < 400 && !found; x += 10)
                {
                    window.MouseMove(In("long", x, y));
                    found = list.HoveredHit is { Kind: ChatHitKind.Toggle };
                }
            Frame(window);
            Require(found && list.SurfaceCursor is { } && list.HoverPaints > paints, "Show more has a hover affordance: a hand and a painted state.");
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            window.MouseMove(In("u", 300, -1)); window.MouseMove(new Point(origin.X + 1, origin.Y + list.Bounds.Height + 40)); Frame(window);
            Require(list.HoveredHit is null && list.SurfaceCursor is null, "Moving away clears the hover and the cursor.");

            // The hover wash lies under the text: the strongest pixel of a tool header is the same colour hovered or not.
            var toolRow = list.VisibleRows().First(row => row.Row.Id == "tool");
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            Rect header = default;
            for (double x = 10; x < 400 && header == default; x += 10)
            {
                window.MouseMove(In("tool", x, 10)); Frame(window);
                if (list.HoveredHit is { Kind: ChatHitKind.Toggle } found2) header = found2.Bounds;
            }
            Require(header != default, "The tool header is a click target.");
            var area = new Rect(origin.X + header.X, origin.Y + list.RowTop("tool") + header.Y, header.Width, header.Height);
            var hovered = Extreme(window, area);
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            var plain = Extreme(window, area);
            Require(hovered == plain, $"Hovering a tool call must not tint its text: {hovered:X8} hovered, {plain:X8} not.");

            // One hover look: the same box and the same wash wherever the pointer is over the header, and the chevron and the dot keep full strength.
            var glyphs = new[] { new Rect(origin.X + header.X, origin.Y + list.RowTop("tool") + header.Y + 4, 10, header.Height - 8), new Rect(origin.X + header.X + 14, origin.Y + list.RowTop("tool") + header.Y + 4, 8, header.Height - 8) };
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            var plainGlyphs = glyphs.Select(glyph => Extreme(window, glyph)).ToArray();
            var boxes = new List<Rect>();
            var washes = new List<uint>();
            foreach (var x in new[] { 1.0, header.X - 3, 120, header.Right + 5 })
            {
                window.MouseMove(new Point(origin.X + x, origin.Y + list.RowTop("tool") + header.Y + 10)); Frame(window);
                Require(list.HoveredHit is { Kind: ChatHitKind.Toggle } over && over.RowId == "tool", $"The header is hovered at x={x}.");
                boxes.Add(list.HoveredHit!.Value.Bounds);
                washes.Add(PixelAt(window, new Point(origin.X + header.X - 2, origin.Y + list.RowTop("tool") + header.Y + header.Height / 2)));
                for (var i = 0; i < glyphs.Length; i++)
                    Require(Near(Extreme(window, glyphs[i]), plainGlyphs[i]), $"Hovering must not dim the chevron or the dot (glyph {i}, x={x}): {Extreme(window, glyphs[i]):X8} hovered, {plainGlyphs[i]:X8} not.");
            }
            Require(boxes.All(box => box == boxes[0]), "One hover box wherever the pointer is on the header: " + string.Join(", ", boxes));
            Require(washes.All(pixel => pixel == washes[0]) && washes[0] != PixelAt(window, new Point(origin.X + 1, origin.Y + list.RowTop("tool") + header.Y + 10)), "One wash color, just inside the box's left padding, wherever the pointer is.");
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);

            // Rewind and Fork appear on hover, are links like any other, and are reached from the keyboard.
            var prompt = In("u", 200, 10);
            window.MouseMove(prompt); window.MouseMove(new Point(prompt.X + 1, prompt.Y)); Frame(window);
            window.MouseDown(prompt, MouseButton.Left); window.MouseUp(prompt, MouseButton.Left); Frame(window);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Frame(window);
            Require(list.FocusedStop is { Kind: ChatHitKind.Rewind }, "Tab reaches Rewind first, as it reads.");
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Frame(window);
            Require(list.FocusedStop is { Kind: ChatHitKind.Fork }, "Tab reaches Fork next.");
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Frame(window);
            Require(list.FocusedStop is null, "Tab past the last target leaves the row.");

            // A selected row keeps those controls with the pointer elsewhere; selecting another row takes them away.
            var away = In("tool", 200, 10);
            window.MouseMove(away); window.MouseMove(new Point(away.X + 1, away.Y)); Frame(window);
            Require(list.ShowsActions("u"), "A selected prompt shows Rewind and Fork with the pointer on another row."); window.MouseDown(away, MouseButton.Left); window.MouseUp(away, MouseButton.Left); Frame(window);
            Require(!list.ShowsActions("u"), "Once another row is selected and the pointer is away, the prompt hides them again.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private static uint PixelAt(Window window, Point point)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address + (int)point.Y * buffer.RowBytes + (int)point.X * 4);
    }

    // A selected Thought row wears the shared selection ring (same inset and radius as a selected tool row) and no fill, even with the pointer on its header; an unselected one has neither.
    private static void SelectedThoughtRow()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(Item(new ChatThinkingItem("t1", 1, "pondering the question at length") { DurationMs = 4600 }));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 2, "Between the thoughts.")));
        chat.Snapshot.Add(Item(new ChatThinkingItem("t2", 3, "pondering more") { DurationMs = 4600 }));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a2", 4, "And after.")));
        chat.Snapshot.Add(Item(new ChatToolItem("tool", 5, "Bash", JsonSerializer.SerializeToElement(new { command = "echo hello world" }), ChatToolState.Done) { Summary = "echo hello world" }));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            double Height(string id) => list.VisibleRows().First(row => row.Row.Id == id).Height;
            Point At(string id, double x, double y) => new(origin.X + x, origin.Y + list.RowTop(id) + y);
            var far = list.Bounds.Width - 80;
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            var plain = (Ring: PixelAt(window, At("t2", 1, 12)), Body: PixelAt(window, At("t2", far, 10)));
            Require(plain.Ring == plain.Body, "An unselected Thought row has no ring and no fill.");

            window.MouseDown(At("tool", 30, 10), MouseButton.Left); window.MouseUp(At("tool", 30, 10), MouseButton.Left); Frame(window);
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            var toolRing = PixelAt(window, At("tool", ChatRowLayout.TextStart - ChatRowLayout.TextSelectionPadX, 12));
            Require(toolRing != plain.Body, "A selected tool row wears the accent ring.");
            var toolCorner = PixelAt(window, At("tool", ChatRowLayout.TextStart - ChatRowLayout.TextSelectionPadX + 1, 2)) == PixelAt(window, At("tool", 2, 12));

            foreach (var expanded in new[] { true, false })
            {
                window.MouseDown(At("t1", 30, 10), MouseButton.Left); window.MouseUp(At("t1", 30, 10), MouseButton.Left); Frame(window);
                // The pointer stays on the header: its hover wash must not stack on the ring.
                window.MouseMove(At("t1", 40, 11)); Frame(window);
                var ring = PixelAt(window, At("t1", ChatRowLayout.TextStart - ChatRowLayout.TextSelectionPadX, 12));
                var body = PixelAt(window, At("t1", far, 10));
                Require(ring == toolRing, $"A selected Thought row ({(expanded ? "opened" : "folded")}) draws the same ring as a selected tool row: {ring:X8} against {toolRing:X8}.");
                Require(body == plain.Body, $"A selected Thought row ({(expanded ? "opened" : "folded")}) has no fill besides the ring: {body:X8} against {plain.Body:X8}.");
                Require(PixelAt(window, At("t1", ChatRowLayout.TextStart - ChatRowLayout.TextSelectionPadX + 1, 2)) == PixelAt(window, At("t1", 2, 12)) == toolCorner, "The ring's rounded corner matches the tool row's.");
                Require(Height("t1") > 0, "The Thought row is still laid out.");
            }
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // The selection frame sits the same distance from the message on all four sides: from the prompt's bubble and its Rewind and Fork strip, and from a reply's text.
    private static void SelectionFrameInsets()
    {
        const double width = 420;
        var text = string.Join(" ", Enumerable.Repeat("install the fresh build to the phone over USB debugging and check it", 4));
        using var prompt = ChatRowLayout.Build(new ChatRow(new ChatUserItem("u", 1, text) { Uuid = "uuid-1" }, 0, 1, false, null), width, true);
        using var reply = ChatRowLayout.Build(new ChatRow(new ChatAssistantItem("a", 2, text), 0, 1, false, null), width, true);
        var pad = ChatRowLayout.SelectionPad;
        var column = width - ChatRowLayout.Pad;
        void Equal(string what, params double[] gaps) => Gaps(what, pad, pad, gaps);
        void Gaps(string what, double side, double vertical, double[] gaps) =>
            Require(Math.Abs(gaps[0] - side) <= 1 && Math.Abs(gaps[2] - side) <= 1 && Math.Abs(gaps[1] - vertical) <= 1 && Math.Abs(gaps[3] - vertical) <= 1, $"The selection frame around {what} has its gaps on all four sides (left, top, right, bottom: {string.Join(", ", gaps.Select(gap => gap.ToString("0.#")))}).");
        var frame = prompt.SelectionFrame;
        var rewind = prompt.OwnHits.Single(hit => hit.Kind == ChatHitKind.Rewind).Bounds.Deflate(3);
        // A row has 4px above its content and the bubble fills the column that starts at Pad; a reply's column starts at TextStart, where the bubble's text does.
        Equal("a user message", ChatRowLayout.Pad - frame.Left, 4 - frame.Top, frame.Right - column, frame.Bottom - rewind.Bottom);
        frame = reply.SelectionFrame;
        Gaps("an assistant message", ChatRowLayout.TextSelectionPadX, pad, [ChatRowLayout.TextStart - frame.Left, 4 - frame.Top, frame.Right - (width - ChatRowLayout.TextStart), frame.Bottom - (reply.BlocksBottom - ChatRowLayout.Gap)]);
        Require(prompt.SelectionFrame.Bottom <= prompt.Height && prompt.SelectionFrame.Top >= 0 && reply.SelectionFrame.Bottom <= reply.Height, "The selection frame stays inside its row.");
        Console.WriteLine("PASS chat: the selection frame has equal gaps around a prompt and a reply");
    }

    // A code span that names a file is a link. When it wraps, keyboard focus is one stop that washes each of its lines inside that line's box:
    // no outline (it crossed the selection frame and the text beside it), and no rectangle that overlaps another line's.
    private static void WrappedCodeLinkFocus()
    {
        const string path = "src/Tereditor.Plugins.Chat.UI/ChatRowLayout.cs";
        var text = $"Removed the table `x86_64 defconfig progress by directory` from `{path}` and widened `{path}` (id: 104) to the full width of the panel.";
        foreach (var width in new double[] { 900, 420, 300, 200 })
        {
            using var layout = ChatRowLayout.Build(new ChatRow(new ChatAssistantItem("a", 2, text), 0, 1, false, null), width, true);
            layout.Realize(double.NegativeInfinity, double.PositiveInfinity);
            var stops = layout.TabStops(false).Where(hit => hit.Kind == ChatHitKind.Link).ToList();
            var links = stops.SelectMany(stop => layout.StopRects(stop).Select(rect => stop with { Bounds = rect })).ToList();
            var groups = stops.Select(hit => hit.Group).Distinct().ToList();
            Require(stops.Count == 2 && groups.Count == 2, $"At width {width} each file link is one keyboard stop, wrapped or not ({groups.Count} groups, {stops.Count} stops).");
            var frame = layout.SelectionFrame;
            foreach (var stop in stops)
            {
                var rects = layout.StopRects(stop);
                Require(rects.Count == links.Count(hit => hit.Group == stop.Group), $"At width {width} the focus covers every line of the link.");
                foreach (var rect in rects)
                    Require(rect.Left >= frame.Left + ChatRowLayout.TextSelectionPadX - 0.5 && rect.Right <= frame.Right - ChatRowLayout.TextSelectionPadX + 0.5 && rect.Top >= frame.Top && rect.Bottom <= frame.Bottom,
                        $"At width {width} a link's focus stays inside the message, away from the selection frame ({rect} in {frame}).");
                foreach (var other in links.Where(hit => hit.Group != stop.Group).Select(hit => hit.Bounds))
                    foreach (var rect in rects)
                        Require(!rect.Intersects(other.Deflate(0.5)), $"At width {width} the focus of one link does not overlap another link ({rect} against {other}).");
                for (var a = 0; a < rects.Count; a++)
                    for (var b = a + 1; b < rects.Count; b++)
                        Require(rects[a].Bottom <= rects[b].Top + 0.5 || rects[b].Bottom <= rects[a].Top + 0.5, $"At width {width} the lines of one link do not overlap each other.");
            }
        }
        Console.WriteLine("PASS chat: a wrapped file link has one focus stop that stays inside its line boxes");
    }

    // Text starts at the same x in every kind of row: a prompt's text sits inside its bubble, so replies, lists, code, thoughts, tools, errors and the rest start where it does,
    // and their right edge mirrors it, so the scrollbar side stays balanced. Down to a phone's width, light and dark; the images go to the check artifacts.
    private static void TextStartsAlign()
    {
        string[] widths = ["900", "420", "300", "200"];
        var rows = new (string Name, ChatItem Item)[]
        {
            ("reply", new ChatAssistantItem("a", 2, "Meow! 🐱 A reply with a long line that wraps around at narrow widths so the column edge shows.")),
            ("streaming", new ChatAssistantItem("s", 3, "Still typing a reply that is not done") { Streaming = true }),
            ("list", new ChatAssistantItem("l", 4, "- first item\n- second item\n  - nested item\n1. numbered")),
            ("code", new ChatAssistantItem("c", 5, "Run it:\n\n```bash\necho hello\n```\n\n> quoted text\n\n# Heading")),
            ("thinking", new ChatThinkingItem("t", 6, "pondering the question at length") { DurationMs = 4600 }),
            ("tool", new ChatToolItem("tool", 7, "Bash", JsonSerializer.SerializeToElement(new { command = "echo hello world" }), ChatToolState.Done) { Summary = "echo hello world", Output = "hello world" }),
            ("error", new ChatNoticeItem("n", 8, ChatNoticeLevel.Error, "Something went wrong while sending.")),
            ("channel", new ChatUserItem("m", 9, "A message from a plugin") { Origin = new ChatOrigin("channel") }),
        };
        // The rows rendered first, so the images exist even when a measurement below fails.
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "meow-meow") { Uuid = "uuid-1" }));
        for (var index = 0; index < rows.Length; index++) chat.Snapshot.Add(Item(rows[index].Item with { Seq = 10 + index }));
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        var theme = Ui.Theme;
        try
        {
            foreach (var name in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(name));
                app.RequestedThemeVariant = name == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
                var window = new Window { Width = 520, Height = 900, Content = view, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    var origin = view.List.TranslatePoint(new Point(0, 0), window)!.Value;
                    window.MouseDown(new Point(origin.X + 200, origin.Y + view.List.RowTop("a") + 10), MouseButton.Left); window.MouseUp(new Point(origin.X + 200, origin.Y + view.List.RowTop("a") + 10), MouseButton.Left); Frame(window);
                    window.MouseMove(new Point(origin.X + 2, origin.Y - 4)); Frame(window);
                    using var shot = window.CaptureRenderedFrame()!;
                    shot.Save(CheckRoot.Artifact("chat-align", name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(theme); app.RequestedThemeVariant = previous; }
        foreach (var width in widths.Select(double.Parse))
        {
            using var prompt = ChatRowLayout.Build(new ChatRow(new ChatUserItem("u", 1, "meow-meow") { Uuid = "uuid-1" }, 0, 1, false, null), width, true);
            prompt.Realize(0, prompt.Height);
            var promptText = prompt.TextBounds().Min(box => box.Left);
            Require(Math.Abs(promptText - ChatRowLayout.TextStart) < 0.5, $"At {width}px a prompt's text starts at TextStart ({promptText:0.#}).");
            Require(Math.Abs(prompt.Content.Left - ChatRowLayout.Pad) < 0.5 && Math.Abs(prompt.Content.Right - (width - ChatRowLayout.Pad)) < 0.5, $"At {width}px the prompt's bubble keeps its place ({prompt.Content}).");
            foreach (var (name, item) in rows)
            {
                using var layout = ChatRowLayout.Build(new ChatRow(item, 0, 1, false, null), width, true);
                layout.Realize(0, layout.Height);
                var content = layout.Content;
                Require(Math.Abs(content.Left - promptText) < 0.5, $"At {width}px a {name} row's content starts at the prompt's text x ({content.Left:0.#} against {promptText:0.#}).");
                if (width >= 300) Require(Math.Abs(content.Right - (width - promptText)) < 0.5, $"At {width}px a {name} row's right edge mirrors the left ({content.Right:0.#} for width {width}).");
                var left = layout.TextBounds().Select(box => box.Left).DefaultIfEmpty(promptText).Min();
                Require(left >= promptText - 0.5, $"At {width}px no text of a {name} row starts left of the prompt's text ({left:0.#}).");
                if (name is "reply" or "streaming" or "list" or "code")
                    Require(Math.Abs(left - promptText) < 0.5, $"At {width}px a {name} row's text starts at the prompt's text x ({left:0.#} against {promptText:0.#}).");
                var frame = layout.SelectionFrame;
                Require(frame.Left >= ChatRowLayout.Pad && promptText - frame.Left >= ChatRowLayout.SelectionPad - 0.5, $"At {width}px the {name} row's selection frame stays right of the bubble's edge ({frame.Left:0.#}).");
            }
        }

        Console.WriteLine("PASS chat: text starts at the same x in prompts and in every kind of reply row, from 900px down to 200px");
    }

    // Down to a phone's width the chat keeps its text, composer and Send usable: the placeholder stays on one line, Send and the chips stay inside the view, and prompt text wraps between words.
    private static void NarrowChat()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Effort = "high", PermissionMode = "default", Cwd = "/work/some/long/project/directory-name" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, string.Join(" ", Enumerable.Repeat("слово", 6)))));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 2, "Разделение окон не даёт чату стать уже трёхсот шестидесяти пикселей.")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        view.Input.Text = "";
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            foreach (var width in new[] { 480, 360, 300, 240 })
            {
                window.Width = width; Frame(window); Frame(window); Frame(window);
                Require(view.Input.Text is null or "" && view.Input.TextWrapping == TextWrapping.NoWrap && view.Input.Bounds.Height < view.Input.FontSize * 3,
                    $"The placeholder stays on one line at {width}px (height {view.Input.Bounds.Height:0.#}, wrapping {view.Input.TextWrapping}, text '{view.Input.Text}').");
                double Right(Control control) => control.TranslatePoint(new Point(control.Bounds.Width, 0), view)!.Value.X;
                var send = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatSend");
                Require(send.IsVisible && send.Bounds.Width > 0 && Right(send) <= view.Bounds.Width + 0.5 && send.TranslatePoint(new Point(0, 0), view)!.Value.X >= 0,
                    $"Send stays visible inside the view at {width}px.");
                var panel = view.GetVisualDescendants().OfType<WrapPanel>().First(candidate => candidate.Name == "ChatChips");
                Require(panel.Children.OfType<Control>().Where(chip => chip.IsVisible && chip.Bounds.Width > 0).All(chip => Right(chip) <= view.Bounds.Width + 0.5),
                    $"The chips stay inside the view at {width}px.");
                using var prompt = ChatRowLayout.Build(new ChatRow(new ChatUserItem("u1", 1, string.Join(" ", Enumerable.Repeat("слово", 6))), 0, 1, false, null), width, true);
                Require(prompt.Height < 6 * 24 + 2 * ChatRowLayout.BubblePad + 16, $"A prompt wraps between words at {width}px, not inside them (row height {prompt.Height:0.#}).");
            }
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
        Console.WriteLine("PASS chat: the view stays usable at 240 to 480 px");
    }

    // A fenced block gets a copy button at its top-right corner: a hand over it, the exact code on the clipboard, a check that resets; inline code and other rows get none.
    private static void CodeCopyButton()
    {
        const string code = "first line\n  second line";
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 1, "Some `inline` code\n\n```csharp\n" + code + "\n```\n\nafter")));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a2", 2, "no block, only `inline`")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            Point In(string id, double x, double y) => new(origin.X + x, origin.Y + list.RowTop(id) + y);
            bool Find(string id)
            {
                var height = list.VisibleRows().First(row => row.Row.Id == id).Height;
                for (double y = 4; y < height; y += 4)
                    for (double x = 8; x < 900; x += 6)
                    {
                        window.MouseMove(In(id, x, y));
                        if (list.HoveredHit is { Kind: ChatHitKind.CopyCode }) return true;
                    }
                return false;
            }
            Require(!Find("a2"), "Inline code gets no copy button.");
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            Require(Find("a1"), "A fenced block has a copy button under the pointer.");
            Require(list.SurfaceCursor is { } && !list.IsTextCursor, "The copy button shows the pointer, not the text cursor.");
            var hit = list.HoveredHit!.Value;
            Require(hit.Bounds.Width <= 24 && hit.Bounds.Height <= 24, "The copy button is small.");
            var clipboard = window.Clipboard!;
            Await(Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, "before"));
            var at = In("a1", hit.Bounds.Center.X, hit.Bounds.Center.Y);
            window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); Frame(window);
            E2eWorkspace.Until(() => list.CopiedCode is not null);
            var task = Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard);
            Await(task);
            Require(task.Result == code, "Copy puts exactly the block's code on the clipboard: '" + task.Result + "'.");
            E2eWorkspace.Until(() => list.CopiedCode is null);
            Require(list.CopiedCode is null, "The copied feedback resets.");
            // Away from the block there is no button.
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            Require(list.HoveredHit is null, "Without hover nothing is a target.");

            var answer = In("a1", 50, 20);
            window.MouseDown(answer, MouseButton.Left); window.MouseUp(answer, MouseButton.Left); Frame(window);
            window.MouseMove(new Point(origin.X + 5, origin.Y - 4)); Frame(window);
            Require(!list.ShowsActions("a1"), "Selecting an assistant reply does not show its hover-only controls.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // The command menu is a compact popup: bounded in width and height, one line per row, and only the rows in view exist, however many commands.
    private static void CommandMenu()
    {
        var commands = Enumerable.Range(0, 500).Select(index => new ChatCommand("skill-" + index, "A long description of what this skill does.\nIt runs over several lines and says far more than a menu row can hold, so it must be cut to one line. " + new string('x', 200)) { ArgumentHint = "[argument]" }).ToList();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Commands = commands, Model = "opus" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 1400, Height = 800, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            view.Input.Text = "";
            view.Input.Focus();
            view.Input.Text = "/"; view.Input.CaretIndex = 1;
            E2eWorkspace.Until(() => view.MenuOpen);
            Frame(window); Frame(window);
            var frame = view.MenuFrame;
            var rows = view.Menu.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Require(rows.Count is > 0 and < 40, $"Only the rows in view are realized with 500 commands ({rows.Count}).");
            var composer = view.GetVisualDescendants().OfType<Border>().First(border => border.Name == "ChatComposerShell");
            Require(Math.Abs(frame.Bounds.Width - composer.Bounds.Width) <= 0.5, $"The menu is as wide as the composer ({frame.Bounds.Width:0}, {composer.Bounds.Width:0}).");
            Require(frame.Bounds.Height <= view.Bounds.Height * 0.4 + 2, $"The menu is no taller than two fifths of the chat ({frame.Bounds.Height:0} of {view.Bounds.Height:0}).");
            var entryRows = rows.Where(row => row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.StartsWith("/skill-", StringComparison.Ordinal) == true)).ToList();
            Require(entryRows.Count > 3 && entryRows.Select(row => Math.Round(row.Bounds.Height)).Distinct().Count() == 1 && entryRows[0].Bounds.Height <= 30, "Every entry row has the same one-line height.");
            Require(entryRows.All(row => row.GetVisualDescendants().OfType<TextBlock>().All(text => text.Text is null || !text.Text.Contains('\n') && text.Bounds.Height <= 20)), "Every name and description is one line.");
            Require(rows.Any(row => row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "SLASH COMMANDS")), "A section title is a small caps label.");
            Require(ToolTip.GetTip(entryRows[0].GetVisualDescendants().OfType<Grid>().First()) is string tip && tip.Contains("It runs over several lines", StringComparison.Ordinal), "The whole description is in the tooltip.");
            view.Input.Text = "/skill-49"; view.Input.CaretIndex = 9;
            E2eWorkspace.Until(() => view.Menu.ItemCount is > 0 and < 20);
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // Past conversations: dated buckets, one-line rows with a quiet relative time, markers for this chat's and other tabs' sessions, bounded and
    // virtualized, and a session another tab runs is focused rather than started a second time.
    private static void PastConversations()
    {
        var now = new DateTime(2026, 10, 25, 15, 0, 0, DateTimeKind.Local);
        static string Iso(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("o");
        var sessions = new List<ChatSessionInfo>
        {
            new("s-own", "This chat's own session", Iso(now.AddMinutes(-5))),
            new("s-other", "Another tab runs this one", Iso(now.AddHours(-3))) { ChatId = "other-chat", StartedIn = "chat" },
            new("s-yesterday", "Yesterday's work", Iso(now.AddDays(-1).AddHours(-2))),
            new("s-week", "Three days back", Iso(now.AddDays(-3))),
            new("s-old", "Last month", Iso(now.AddDays(-30)))
        };
        sessions.AddRange(Enumerable.Range(0, 300).Select(index => new ChatSessionInfo("s-bulk-" + index, "An old conversation with a long title that must be cut to one line " + index, Iso(now.AddDays(-40 - index)))));
        var opened = new List<(string Chat, string Title, ChatOpenParams? Open)>();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { SessionId = "s-own" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { OpenChat = (id, title, open) => opened.Add((id, title, open)) }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        Window? flyoutHost = null;
        try
        {
            Frame(window); Frame(window);
            var items = ChatView.SessionItems(sessions, "", "s-own", Chat, now);
            Require(items.OfType<ChatView.SessionBucketHeader>().Select(header => header.Title).SequenceEqual(["Today", "Yesterday", "Previous 7 days", "Older"]), "Sessions fall into Today, Yesterday, Previous 7 days and Older.");
            var rows = items.OfType<ChatView.SessionRow>().ToList();
            Require(rows[0].Relative == "5m ago" && rows[1].Relative == "3h ago" && rows[2].Relative == "Yesterday" && rows[3].Relative == "3d ago" && rows[4].Relative == "Sep 25", $"Times read as relative, then a short date ({string.Join(", ", rows.Take(5).Select(row => row.Relative))}).");
            Require(rows[0].Current && !rows[0].Elsewhere && rows[1].Elsewhere && !rows[1].Current && rows.Skip(2).All(row => !row.Current && !row.Elsewhere), "This chat's session and another tab's are marked, no other.");

            var (panel, list, search) = view.BuildSessions(sessions, session => view.ChooseSession(session), now);
            var sessionsTop = TopLevel.GetTopLevel(view)!;
            var plusLeft = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatPlus").TranslatePoint(default, sessionsTop)!.Value.X;
            Require(panel.Width <= sessionsTop.ClientSize.Width - plusLeft - 16 + 0.5, "The sessions flyout fits the window to the right of the + button it opens from.");
            flyoutHost = new Window { Width = 700, Height = 700, Content = panel, Background = Ui.Surface };
            flyoutHost.Show();
            Frame(flyoutHost); Frame(flyoutHost);
            var realized = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Require(realized.Count is > 0 and < 40, $"Only the rows in view exist with 300 sessions ({realized.Count}).");
            Require(panel.Bounds.Width <= ChatView.MenuMaxWidth + 0.5 && list.Bounds.Height <= view.Bounds.Height * 0.4 + 2, $"The flyout is bounded ({panel.Bounds.Width:0} x {list.Bounds.Height:0}).");
            var texts = realized.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).Select(text => text.Text ?? "").ToList();
            Require(texts.Contains("TODAY") && texts.Contains("5m ago") && texts.Contains("this chat") && texts.Contains("open in another tab") && !texts.Any(text => System.Text.RegularExpressions.Regex.IsMatch(text, @"\d{4}-\d\d-\d\dT")), "Headers, relative times and markers show, and no raw timestamp.");
            var sessionRows = realized.Where(row => row.DataContext is ChatView.SessionRow).ToList();
            Require(sessionRows.Count > 3 && sessionRows.All(row => row.GetVisualDescendants().OfType<TextBlock>().All(text => text.Bounds.Height <= 20)), "Session rows are compact.");
            Require(sessionRows.All(row => row.GetVisualDescendants().OfType<Grid>().First().Height == ChatPopup.RowHeight), "Each session is one row of the popup grid.");
            Require(ToolTip.GetTip(sessionRows[0].GetVisualDescendants().OfType<Border>().First(border => border.Name == "ChatSessionRow")) is string tip && tip.Contains("2026", StringComparison.Ordinal), "The tooltip holds the full date and time.");

            // At several flyout widths the time, the count and the markers stay whole inside their row; only the title gives way.
            var twins = new List<ChatSessionInfo>
            {
                new("t1", "meow", Iso(now.AddMinutes(-5))) { Messages = 12 },
                new("t2", "meow", Iso(now.AddHours(-3))) { Messages = 1, ChatId = "other-chat" },
                new("t3", "A very long title that cannot fit a narrow flyout and so is cut with an ellipsis instead of the time", Iso(now.AddDays(-1))) { Messages = 240, StartedIn = "chat" }
            };
            foreach (var width in new[] { 280.0, 340, 460, 700 })
            {
                var (narrowPanel, narrowList, _) = view.BuildSessions(twins, session => { }, now);
                narrowPanel.Width = width;
                var host = new Window { Width = width + 40, Height = 500, Content = narrowPanel, Background = Ui.Surface };
                host.Show();
                try
                {
                    Frame(host); Frame(host);
                    var shown = narrowList.GetVisualDescendants().OfType<ListBoxItem>().Where(row => row.DataContext is ChatView.SessionRow).ToList();
                    Require(shown.Count == 3, $"All rows exist at width {width}.");
                    foreach (var row in shown)
                        foreach (var text in row.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.Name == "ChatSessionSubtitle").Children.OfType<TextBlock>())
                        {
                            var at = text.TranslatePoint(new Point(0, 0), row)!.Value;
                            Require(at.X >= 0 && at.X + text.Bounds.Width <= row.Bounds.Width + 0.5 && text.Bounds.Height > 0, $"The subtitle part '{text.Text}' lies inside its row at width {width} ({at.X + text.Bounds.Width:0} of {row.Bounds.Width:0}).");
                        }
                    var subtitles = shown.Take(2).Select(row => string.Join(" ", row.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.Name == "ChatSessionSubtitle").Children.OfType<TextBlock>().Select(text => text.Text))).ToList();
                    Require(subtitles[0] != subtitles[1] && subtitles[0].Contains("12 messages") && subtitles[1].Contains("1 message") && subtitles[1].Contains("open in another tab"), $"Two chats with one title read differently ({string.Join(" | ", subtitles)}).");
                }
                finally { host.Close(); }
            }
            search.Text = "Another tab";
            E2eWorkspace.Until(() => list.ItemCount == 2);

            // Choosing: this chat's own does nothing, another tab's is focused, any other resumes in a new tab.
            view.ChooseSession(sessions[0]);
            Require(opened.Count == 0, "Choosing this chat's own session opens nothing.");
            view.ChooseSession(sessions[1]);
            Require(opened.Count == 1 && opened[0].Chat == "other-chat" && opened[0].Open is null, "A session another tab runs is focused, not started again.");
            view.ChooseSession(sessions[2]);
            Require(opened.Count == 2 && opened[1].Chat != "other-chat" && opened[1].Open is { ResumeSessionId: "s-yesterday" }, "Any other session resumes in a new tab.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { flyoutHost?.Close(); window.Close(); }
    }

    // The Past conversations popup keeps its width, its font sizes and its row heights while the query changes (many, none, one, cleared); only its list grows and shrinks.
    private static void SessionsPopupStable()
    {
        var now = new DateTime(2026, 10, 25, 15, 0, 0, DateTimeKind.Local);
        static string Iso(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("o");
        var sessions = Enumerable.Range(0, 40).Select(index => new ChatSessionInfo("s" + index, index == 7 ? "The jeep story" : "Conversation number " + index, Iso(now.AddHours(-index)))).ToList();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { SessionId = "s-own" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        Flyout? flyout = null;
        try
        {
            Frame(window); Frame(window);
            var (panel, list, search) = view.BuildSessions(sessions, _ => { }, now);
            flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft, Content = new TextBlock { Text = "Loading sessions" } };
            ChatPopup.Show(flyout, view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatPlus"));
            Frame(window);
            flyout.Content = panel;
            ChatPopup.Bare(flyout);
            Frame(window); Frame(window);
            List<double> Fonts() => panel.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsVisible && !string.IsNullOrEmpty(text.Text)).Select(text => text.FontSize).Distinct().Order().ToList();
            (double Width, double Height, double Header, double Search, double Row, List<double> Fonts) Measure()
            {
                Frame(window); Frame(window);
                var host = panel.GetVisualAncestors().OfType<Control>().First(control => control is FlyoutPresenter);
                var rows = list.GetVisualDescendants().OfType<ListBoxItem>().Where(row => row.DataContext is ChatView.SessionRow).ToList();
                var header = panel.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatSessionsPanelHeader");
                return (panel.Bounds.Width, panel.Bounds.Height, header.Bounds.Height, search.Bounds.Height, rows.Count > 0 ? rows[0].Bounds.Height : 0, Fonts());
            }
            string Show((double Width, double Height, double Header, double Search, double Row, List<double> Fonts) m) => $"{m.Width:0.#}x{m.Height:0.#} header {m.Header:0.#} search {m.Search:0.#} row {m.Row:0.#} fonts [{string.Join(",", m.Fonts)}]";
            var many = Measure();
            Console.WriteLine("sessions popup many:  " + Show(many));
            search.Text = "zzzz"; var none = Measure();
            Console.WriteLine("sessions popup none:  " + Show(none));
            search.Text = "jeep"; var one = Measure();
            Console.WriteLine("sessions popup one:   " + Show(one));
            search.Text = "z"; Measure(); search.Text = "zz"; Measure(); search.Text = "jee"; Measure();
            search.Text = ""; var cleared = Measure();
            Console.WriteLine("sessions popup clear: " + Show(cleared));
            foreach (var (name, state) in new[] { ("none", none), ("one", one), ("cleared", cleared) })
            {
                Require(Math.Abs(state.Width - many.Width) <= 1, $"The sessions popup keeps its width with {name} results ({state.Width:0.#} against {many.Width:0.#}).");
                Require(Math.Abs(state.Header - many.Header) <= 1 && Math.Abs(state.Search - many.Search) <= 1, $"The sessions popup keeps its header and search box heights with {name} results ({Show(state)} against {Show(many)}).");
                Require(state.Fonts.Count == many.Fonts.Count || name == "none" || name == "one", $"The sessions popup keeps its font sizes with {name} results.");
                Require(state.Fonts.Intersect(many.Fonts).Count() == state.Fonts.Count, $"The sessions popup uses no new font size with {name} results ({string.Join(",", state.Fonts)} against {string.Join(",", many.Fonts)}).");
            }
            Require(Math.Abs(cleared.Height - many.Height) <= 1 && Math.Abs(cleared.Row - many.Row) <= 1, $"Clearing the query restores the popup's height ({cleared.Height:0.#} against {many.Height:0.#}).");
            Require(Math.Abs(none.Height - many.Height) <= 1 && Math.Abs(one.Height - many.Height) <= 1, $"The popup keeps its height with no match ({none.Height:0.#}) and one match ({one.Height:0.#}) against {many.Height:0.#}.");
            Require(Math.Abs(one.Row - many.Row) <= 1, $"A matching row keeps its height ({one.Row:0.#} against {many.Row:0.#}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { flyout?.Hide(); window.Close(); }
    }

    // Choosing an answer repaints in place: the same panel, no row replaced or laid out again, no option moves or changes size.
    private static void QuestionStable()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.AwaitingPermission) };
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "do the thing")));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a", 2, "First paragraph.\n\nSecond paragraph with **bold** text.")));
        chat.Snapshot.Add(Item(new ChatQuestionItem("q", 3, "req-q", [new("Which approach?", [new("Fast", "less careful"), new("Careful", "slower"), new("Other way")])])));
        chat.Snapshot.Add(Item(new ChatQuestionItem("q2", 4, "req-q2", [new("Which checks?", [new("Unit"), new("E2E")]) { MultiSelect = true }])));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var item = (ChatQuestionItem)view.Transcript.Item("q")!;
            List<(double X, double Y, double W, double H)> Boxes() => [.. view.RequestPanel.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ChatQuestionOption")
                .Select(button => (button.TranslatePoint(new Point(0, 0), view.RequestPanel)!.Value is var at ? at.X : 0, button.TranslatePoint(new Point(0, 0), view.RequestPanel)!.Value.Y, button.Bounds.Width, button.Bounds.Height))];
            void Same(string when, object panel, ChatRow row, List<(double, double, double, double)> boxes, int built, double extent, Vector offset)
            {
                Frame(window); Frame(window);
                Require(ReferenceEquals(view.QuestionPanelInstance, panel), $"{when}: the panel is the same object.");
                Require(ReferenceEquals(view.Transcript.Row("q"), row), $"{when}: no transcript row was replaced.");
                Require(ChatRowLayout.Built == built, $"{when}: no layout was built ({ChatRowLayout.Built - built}).");
                Require(Math.Abs(view.List.Scroller!.Extent.Height - extent) < 0.5 && view.List.Scroller.Offset == offset, $"{when}: the list did not move or change size.");
                var after = Boxes();
                Require(after.Count == boxes.Count && after.Zip(boxes).All(pair => Math.Abs(pair.First.Item2 - pair.Second.Item2) < 0.5 && Math.Abs(pair.First.Item4 - pair.Second.Item4) < 0.5 && Math.Abs(pair.First.Item3 - pair.Second.Item3) < 0.5),
                    $"{when}: no option changed size or moved.");
            }
            var boxes = Boxes();
            var panel = view.QuestionPanelInstance!;
            var row = view.Transcript.Row("q")!;
            var built = ChatRowLayout.Built;
            var extent = view.List.Scroller!.Extent.Height;
            var offset = view.List.Scroller.Offset;
            view.QuestionPick(item, 0, "Fast");
            Same("Picking an option", panel, row, boxes, built, extent, offset);
            view.QuestionPick(item, 0, "Careful");
            Same("Changing the pick", panel, row, boxes, built, extent, offset);
            view.QuestionPick(item, 0, "Careful");
            Same("Unpicking", panel, row, boxes, built, extent, offset);
            Require(!view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQuestionSubmit").IsEnabled, "Submit stays disabled while nothing is chosen.");
            view.QuestionPick(item, 0, "Fast");
            Frame(window);
            Require(view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQuestionSubmit").IsEnabled, "Submit enables as soon as an answer is chosen, without a rebuild.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private sealed class MemoryZoomStore : Tereditor.Plugins.Api.UI.IPluginPreference
    {
        private string? value;
        public string? Get() => value;
        public void Set(string? next) => value = next;
        public void Remove() => value = null;
    }

    // A chat zooms by itself: keys, wheel and pinch, clamped, remembered per chat, bounded at every scale, and the page zoom stays put.
    private static void ChatZoom()
    {
        var store = new MemoryZoomStore();
        var chat = new FakeChat();
        for (var index = 0; index < 20_000; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ZoomPreference = store }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var page = InterfaceZoom.Current;
            Require(view.Transcript.Rows.Count == 20_000, $"The 20,000 items are rows ({view.Transcript.Rows.Count}).");
            void Chord(KeyModifiers modifiers, Key key) => view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            view.Input.Focus();
            Chord(KeyModifiers.Meta, Key.OemPlus); Require(view.Zoom == 1.1 && view.ZoomPlateVisible && view.ZoomLabelText == "110%", $"Mod+= steps the chat's zoom and shows the level ({view.Zoom}, '{view.ZoomLabelText}').");
            Chord(KeyModifiers.Control, Key.OemPlus); Require(view.Zoom == 1.25, "Ctrl+= does the same.");
            Chord(KeyModifiers.Meta, Key.OemMinus); Chord(KeyModifiers.Meta, Key.OemMinus); Require(view.Zoom == 1, "Mod+- steps back down.");
            Chord(KeyModifiers.Meta, Key.OemPlus); Chord(KeyModifiers.Meta, Key.D0); Require(view.Zoom == 1, "Mod+0 resets the chat.");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.None, PhysicalKey = PhysicalKey.Equal, KeyModifiers = KeyModifiers.Control });
            Require(view.Zoom == 1.1, "Android's Ctrl+= (Key.None on the Equal physical key) zooms the chat in.");
            Chord(KeyModifiers.Control, Key.D0);
            Require(InterfaceZoom.Current == page, "The page zoom did not change.");

            window.MouseWheel(new Point(300, 300), new Vector(0, 3), RawInputModifiers.Meta); Frame(window);
            Require(view.Zoom > 1, $"Cmd with the wheel zooms the chat in ({view.Zoom}).");
            view.StepZoom(0);
            var offset = view.List.Scroller!.Offset;
            window.MouseWheel(new Point(300, 300), new Vector(0, -1), RawInputModifiers.None); Frame(window);
            Require(view.Zoom == 1, "A plain wheel only scrolls.");
            view.MagnifyZoom(0.3); Require(Math.Abs(view.Zoom - 1.3) < 1e-9, $"A pinch magnifies by its delta ({view.Zoom}).");
            view.MagnifyZoom(50); Require(view.Zoom == ChatView.MaxZoom, "The zoom stops at its largest.");
            view.EndZoomGesture();
            view.MagnifyZoom(-0.99); Require(view.Zoom == ChatView.MinZoom, "And at its smallest.");
            view.EndZoomGesture();

            // Linear pinch: the result depends only on the cumulative scale, not on how many events carried it, and halves compose.
            double Pinched(int events, double total)
            {
                view.EndZoomGesture(); view.SetZoom(1);
                for (var i = 1; i <= events; i++) view.RaiseEvent(new PinchEventArgs(1 + (total - 1) * i / events, default));
                var result = view.Zoom; view.RaiseEvent(new PinchEndedEventArgs()); return result;
            }
            var three = Pinched(3, 1.5); var thirty = Pinched(30, 1.5);
            Require(Math.Abs(three - 1.5) < 1e-9 && Math.Abs(thirty - 1.5) < 1e-9, $"A pinch to 1.5 gives 1.5 in 3 events ({three}) and in 30 ({thirty}).");
            double Magnified(int events, double total)
            {
                view.EndZoomGesture(); view.SetZoom(1);
                for (var i = 0; i < events; i++) view.MagnifyZoom(total / events);
                var result = view.Zoom; view.EndZoomGesture(); return result;
            }
            Require(Math.Abs(Magnified(3, 0.5) - Magnified(30, 0.5)) < 1e-9 && Math.Abs(Magnified(3, 0.5) - 1.5) < 1e-9, "Magnify increments of any size add up to the same zoom.");
            view.SetZoom(1); view.EndZoomGesture();
            for (var i = 0; i < 10; i++) view.MagnifyZoom(0.01);
            Require(Math.Abs(view.Zoom - 1.1) < 1e-9, $"Tiny increments are not rounded away ({view.Zoom}).");
            view.EndZoomGesture(); view.SetZoom(1);
            view.MagnifyZoom(0.25); view.EndZoomGesture(); view.MagnifyZoom(0.25); view.EndZoomGesture();
            Require(Math.Abs(view.Zoom - 1.5625) < 1e-9, $"Two half pinches compose from the zoom the first leaves ({view.Zoom}).");
            view.EndZoomGesture();
            view.SetZoom(0.1); Require(view.Zoom == ChatView.MinZoom, "A value outside the range is clamped.");
            Require(InterfaceZoom.Current == page, "Gestures did not touch the page zoom.");

            // A zoom gesture that begins anywhere over the chat stays with the chat: no point of the pane may hit-test past it
            // to the window, whose pinch handler would then zoom the whole app mid-gesture (at either limit, or over a gap between panels).
            var leaked = 0;
            window.AddHandler(InputElement.PointerTouchPadGestureMagnifyEvent, (_, _) => leaked++);
            foreach (var scale in new[] { ChatView.MinZoom, 1.0, ChatView.MaxZoom })
            {
                view.EndZoomGesture(); view.SetZoom(scale);
                Frame(window); Frame(window);
                for (var y = 1; y < view.Bounds.Height; y += 7)
                    for (var x = 1; x < view.Bounds.Width; x += 7)
                    {
                        var hit = window.InputHitTest(new Point(x, y)) as Visual;
                        Require(hit is not null && (hit == view || view.IsVisualAncestorOf(hit)), $"At {scale} the point ({x}, {y}) over the chat hits the chat, not {hit?.GetType().Name ?? "nothing"}.");
                    }
                for (var step = 0; step < 6; step++)
                {
                    var target = (Visual)window.InputHitTest(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2))!;
                    ((Avalonia.Interactivity.Interactive)target).RaiseEvent(new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, target, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0, new PointerPointProperties(), KeyModifiers.None, new Vector(scale > 1 ? 0.5 : scale < 1 ? -0.5 : 0, 0)));
                }
                Require(view.Zoom == scale, $"Pinching past the limit stays clamped at {scale} ({view.Zoom}).");
                view.EndZoomGesture();
            }
            Require(leaked == 0 && InterfaceZoom.Current == page, $"No pinch step reached the window ({leaked}), and the page zoom stayed ({InterfaceZoom.Current}).");

            // Bounded realization at every scale, and the list's width follows the scale.
            foreach (var scale in new[] { 0.7, 1.0, 2.0 })
            {
                view.SetZoom(scale);
                Frame(window); Frame(window); Frame(window);
                Require(view.List.RealizedRows is > 0 and < 60 && ChatRowLayout.Live < 110 && ChatRowLayout.LiveTexts < 900, $"At {scale} only the viewport's rows exist ({view.List.RealizedRows} rows, {ChatRowLayout.Live} layouts; rows {view.Transcript.Rows.Count}; list {view.List.Bounds}, viewport {view.List.Scroller!.Viewport}, extent {view.List.Scroller.Extent}, host {view.Bounds}).");
                Require(Math.Abs(view.List.Bounds.Width * scale - view.Bounds.Width) < 2, $"The list reflows at {scale}: {view.List.Bounds.Width:0} wide in a {view.Bounds.Width:0} view.");
            }

            // Remembered per chat id.
            view.SetZoom(1.5);
            var again = new ChatView(new ChatEnvironment(new FakeChat(), TestAgent) { ZoomPreference = store }, Workspace, Chat);
            var other = new ChatView(new ChatEnvironment(new FakeChat(), TestAgent) { ZoomPreference = store }, Workspace, "chat-zoom-b");
            Require(again.Zoom == 1.5 && other.Zoom == 1, $"A reopened chat keeps its zoom and another chat has its own ({again.Zoom}, {other.Zoom}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // A chat zoom step reflows the whole visible chat in the layout pass that applies it: no control of the chat is made again, no frame after it
    // finds a row's height wrong (the rows would build down the view one frame at a time), the view does not move once that pass is done, and the
    // end (while following) or the row being read stays where it was.
    private static void ChatZoomOnePass()
    {
        var chat = new FakeChat();
        for (var index = 0; index < 400; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ZoomPreference = new MemoryZoomStore() }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var surface = list.Content;
            var input = view.Input;
            // The row stubs for assistive technology follow the rows in range; every other control must be the same one after any zoom.
            var controls = view.GetVisualDescendants().OfType<Control>().Where(control => !ReferenceEquals(control.GetVisualParent(), surface)).ToList();
            void Step(double zoom, string when)
            {
                var corrections = list.Corrections;
                var stuck = list.Stuck;
                var reading = stuck ? null : list.ReadingPosition();
                var passes = list.Passes;
                view.SetZoom(zoom);
                // The one layout pass that applies the step; nothing posted runs before the view is checked.
                window.UpdateLayout();
                var scroller = list.Scroller;
                var offset = scroller.Offset.Y;
                var atEnd = offset >= scroller.Extent.Height - scroller.Viewport.Height - 4;
                var built = ChatRowLayout.Built;
                Frame(window); Frame(window); Frame(window);
                Require(ChatRowLayout.Built - built <= 4, $"{when}: the first layout pass laid out the rows in view; the frames after it laid out {ChatRowLayout.Built - built} more.");
                Require(list.Passes - passes <= 1, $"{when}: a zoom step costs one settling pass ({list.Passes - passes}).");
                Require(Math.Abs(list.Bounds.Width * zoom - view.Bounds.Width) < 2, $"{when}: the list reflows at the new zoom ({list.Bounds.Width:0} wide in a {view.Bounds.Width:0} view).");
                Require(list.Corrections == corrections, $"{when}: no frame after the zoom step found a row's height wrong ({list.Corrections - corrections} corrections).");
                Require(Math.Abs(scroller.Offset.Y - offset) < 1, $"{when}: the first layout pass already puts the view where it settles ({offset:0.#} then {scroller.Offset.Y:0.#}).");
                Require(list.Stuck == stuck, $"{when}: following the end stays as it was ({stuck} then {list.Stuck}).");
                if (stuck) Require(atEnd, $"{when}: a chat that follows the end is at the end in the first layout pass ({offset:0.#} of {scroller.Extent.Height:0.#}).");
                else
                {
                    var now = list.ReadingPosition();
                    Require(now is not null && now.Value.Id == reading!.Value.Id, $"{when}: the row being read stays the row being read ({reading!.Value.Id} then {now?.Id}).");
                }
                Require(ReferenceEquals(list.Content, surface) && ReferenceEquals(view.Input, input) && controls.All(control => TopLevel.GetTopLevel(control) == window),
                    $"{when}: no control of the chat is made again ({controls.Count(control => TopLevel.GetTopLevel(control) != window)} gone).");
                Require(list.RealizedRows is > 0 and < 60, $"{when}: only the rows in view are laid out ({list.RealizedRows}).");
            }
            foreach (var zoom in new[] { 1.25, 1.5, 0.8, 1.0 }) Step(zoom, $"following, zoom {zoom}");
            var transcript = list.Scroller;
            transcript.Offset = new Vector(0, transcript.Extent.Height * 0.5);
            Frame(window); Frame(window); Frame(window);
            Require(!list.Stuck, "Scrolling up lets go of the end.");
            foreach (var zoom in new[] { 0.8, 1.0, 1.25, 1.5, 1.25, 1.0 }) Step(zoom, $"reading, zoom {zoom}");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // Zooming the whole page changes the chat's width in steps: the surface and the scroll position survive each one, only the rows in view are
    // laid out again (once, not once per pass), and the reading position does not move.
    private static void PageZoomSteps()
    {
        var chat = new FakeChat();
        for (var index = 0; index < 20_000; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var transform = new LayoutTransformControl { LayoutTransform = new ScaleTransform(1, 1), Child = view };
        var window = new Window { Width = 1000, Height = 700, Content = transform, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var scroller = view.List.Scroller!;
            scroller.Offset = new Vector(0, scroller.Extent.Height * 0.5);
            Frame(window); Frame(window); Frame(window);
            var content = view.List.Content;
            var reading = view.List.ReadingPosition();
            Require(reading is not null, "A row is being read.");
            var total = 0;
            foreach (var factor in new[] { 1.1, 1.25, 1.5, 1.25, 1.1, 1.0 })
            {
                var before = ChatRowLayout.Built;
                var passes = view.List.Passes;
                var corrections = view.List.Corrections;
                transform.LayoutTransform = new ScaleTransform(factor, factor);
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var offset = scroller.Offset.Y;
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using (window.CaptureRenderedFrame()) { }
                var first = ChatRowLayout.Built - before;
                Frame(window); Frame(window);
                var settled = ChatRowLayout.Built - before;
                total += settled;
                Require(view.List.Passes - passes <= 2, $"A zoom step costs at most two settling passes ({view.List.Passes - passes}, zoom {factor}).");
                Require(view.List.Corrections == corrections, $"No frame after a page zoom step to {factor} found a row's height wrong ({view.List.Corrections - corrections}).");
                Require(Math.Abs(scroller.Offset.Y - offset) < 1, $"The layout pass of a page zoom step to {factor} already puts the view where it settles ({offset:0.#} then {scroller.Offset.Y:0.#}).");
                Require(ReferenceEquals(view.List.Content, content), $"The surface survives a zoom to {factor}.");
                Require(settled - first <= 4, $"A zoom step settles in one pass: {first} layouts in the first frame, {settled} in all (zoom {factor}).");
                Require(settled <= 70, $"A zoom step lays out only the rows in view ({settled} layouts, zoom {factor}).");
                var now = view.List.ReadingPosition();
                Require(now is not null && now.Value.Id == reading!.Value.Id, $"The row being read stays the row being read at {factor} ({reading!.Value.Id} then {now?.Id}).");
                Require(view.List.RealizedRows is > 0 and < 60 && ChatRowLayout.Live < 110, $"Realization stays bounded at {factor}.");
            }
            Require(total <= 360, $"Six zoom steps cost {total} layouts in all.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // Dragging the chat's edge fires many widths in a row: the surface and the reading row survive, each step lays out only what is in view, no frame is
    // drawn for an old width, and the footer's density follows the width monotonically and does not flip at a boundary.
    private static void ResizeDrag()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Effort = "high", PermissionMode = "default", Models = [new("opus", "Opus 5.1")], Usage = new ChatUsage { Input = 12345, Output = 6789, CostUsd = 0.12 } } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        for (var index = 0; index < 400; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var scroller = view.List.Scroller!;
            scroller.Offset = new Vector(0, scroller.Extent.Height * 0.4);
            Frame(window); Frame(window); Frame(window);
            var content = view.List.Content;
            var reading = view.List.ReadingPosition();
            Require(reading is not null, "A row is being read.");
            var worst = 0;
            var staleBefore = view.List.StaleFrames;
            var framesBefore = view.List.Frames;
            int Step(double width)
            {
                var before = ChatRowLayout.Built;
                window.Width = width;
                // One frame per width, as a drag delivers them: no settling in between.
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using (window.CaptureRenderedFrame()) { }
                Dispatcher.UIThread.RunJobs();
                var built = ChatRowLayout.Built - before;
                worst = Math.Max(worst, built);
                Require(built <= 60, $"A drag step lays out only the rows in view ({built} layouts at {width}).");
                Require(ReferenceEquals(view.List.Content, content), $"The surface survives a drag to {width}.");
                return view.DensityLevel;
            }
            void Settled(string phase)
            {
                Frame(window); Frame(window);
                var now = view.List.ReadingPosition();
                Require(now is not null && now.Value.Id == reading!.Value.Id, $"The row being read stays the row being read after {phase} ({reading!.Value.Id} then {now?.Id}).");
                Require(view.List.RealizedRows is > 0 and < 60 && ChatRowLayout.Live < 110, $"Realization stays bounded after {phase}.");
            }
            var shrinking = Enumerable.Range(0, 20).Select(index => Step(900 - index * 42)).ToList();
            Settled("shrinking");
            Require(shrinking.Zip(shrinking.Skip(1)).All(pair => pair.Second >= pair.First), $"Shrinking never relaxes the footer ({string.Join(",", shrinking)}).");
            var growing = Enumerable.Range(0, 20).Select(index => Step(102 + index * 42)).ToList();
            Settled("growing");
            Require(growing.Zip(growing.Skip(1)).All(pair => pair.Second <= pair.First), $"Growing never tightens the footer ({string.Join(",", growing)}).");
            Require(shrinking[0] == growing[^1] || growing[^1] <= shrinking[0] + 0, "The footer relaxes again at the width it started from.");

            // Around a boundary the level changes at most once in a wobble of six pixels either side.
            var boundaries = new List<double>();
            for (var index = 1; index < shrinking.Count; index++)
                if (shrinking[index] != shrinking[index - 1]) boundaries.Add(900 - index * 24);
            Require(boundaries.Count > 0, $"The sweep crosses at least one density boundary ({string.Join(",", shrinking)}).");
            foreach (var coarse in boundaries.Take(3))
            {
                double high = coarse + 24, low = coarse;
                Step(high);
                var upper = view.DensityLevel;
                for (var round = 0; round < 6; round++)
                {
                    var middle = (high + low) / 2;
                    if (Step(middle) == upper) high = middle; else low = middle;
                    Step(high + 24);
                }
                var edge = (high + low) / 2;
                Step(edge + 30);
                var levels = new List<int>();
                for (var index = 0; index < 12; index++) levels.Add(Step(index % 2 == 0 ? edge - 6 : edge + 6));
                var changes = levels.Zip(levels.Skip(1)).Count(pair => pair.First != pair.Second);
                Require(changes <= 1, $"A wobble of +-6px around {edge:0} changes the footer at most once ({string.Join(",", levels)}).");
            }
            Step(900);
            Settled("the wobble");
            Require(view.List.StaleFrames == staleBefore, $"No frame was drawn for an old width ({view.List.StaleFrames - staleBefore} of {view.List.Frames - framesBefore}).");
            Console.WriteLine($"resize drag: at most {worst} layouts built in a step, {view.List.Frames - framesBefore} frames drawn, none stale");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    // Twenty thousand variable-height items: scrolling, resizing and streaming keep the realized rows and text layouts small.
    // A reply streams in as repeated updates of one row: the extent and the offset a viewer sees between frames never step back, and one
    // update costs one settling pass, so the bottom does not jump to a guessed height and back.
    private static void StreamingStable()
    {
        var chat = new FakeChat();
        for (var index = 0; index < 40; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var scroller = view.List.Scroller!;
            var seen = new List<(double Extent, double Offset)>();
            scroller.ScrollChanged += (_, _) => seen.Add((scroller.Extent.Height, scroller.Offset.Y));
            var text = "";
            string[] pieces = ["Here is the plan.\n\n", "- first item\n", "- second item with more words to wrap around the line a bit\n\n", "```cs\n", "var a = 1;\n", "var b = 2;\n", "```\n\n", "| a | b |\n|---|---|\n| 1 | 2 |\n\n", "And a closing paragraph that is long enough to wrap onto a second line of the view, repeated. And a closing paragraph that is long enough to wrap onto a second line."];
            var passes = view.List.Passes;
            var heights = view.List.CachedHeights;
            for (var step = 0; step < pieces.Length; step++)
            {
                text += pieces[step];
                chat.Push(Item(new ChatAssistantItem("stream", 900, text) { Streaming = true }));
                Frame(window);
                Require(view.List.Passes - passes <= 2 * (step + 1), $"Step {step}: an update costs at most two settling passes ({view.List.Passes - passes} so far).");
            }
            Frame(window); Frame(window);
            for (var at = 1; at < seen.Count; at++)
            {
                Require(seen[at].Extent >= seen[at - 1].Extent - 0.5, $"The extent never shrinks while text only grows (step {at}: {seen[at - 1].Extent} then {seen[at].Extent}).");
                Require(seen[at].Offset >= seen[at - 1].Offset - 0.5, $"The pinned offset never steps back while text only grows (step {at}: {seen[at - 1].Offset} then {seen[at].Offset}).");
            }
            Require(view.List.CachedHeights <= heights + 1, $"A streamed reply keeps one height, not one for each of its {pieces.Length} states ({heights} then {view.List.CachedHeights}).");
            Require(view.List.Stuck && scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 4, "The stream keeps following the end.");
        }
        finally { window.Close(); }
    }

    // The theme event is static, so a chat list still subscribed after its tab closed keeps the whole transcript alive for the life of the app.
    // (Headless windows are never collected, so the subscribers are counted instead of weak references.)
    private static int ThemeSubscribers() =>
        ((Action?)typeof(Ui).GetField("ThemeChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null))
            ?.GetInvocationList().Count(handler => handler.Target?.GetType().FullName?.Contains("ChatList", StringComparison.Ordinal) == true) ?? 0;

    internal static void ClosedViewsCollectable()
    {
        var before = ThemeSubscribers();
        for (var round = 0; round < 5; round++)
        {
            var chat = new FakeChat();
            for (var index = 0; index < 50; index++) chat.Snapshot.Add(Item(Sample(index)));
            var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
            var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
            window.Show();
            Frame(window); Frame(window);
            Require(ThemeSubscribers() == before + 1, "An open chat list follows theme changes.");
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Require(ThemeSubscribers() == before, $"Closed chat view {round + 1} is still subscribed to theme changes, so its transcript stays reachable.");
        }
    }

    // A chat closed while its turn runs must not leave a ticking timer (the dispatcher would keep the view alive); shown again, it works again.
    internal static void ClosedRunningViewHasNoTimer()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Running) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show(); Frame(window); Frame(window);
        Require(view.WorkingTimerRunning, "A running chat shows its working timer.");
        window.Content = null; window.Close(); Dispatcher.UIThread.RunJobs();
        Require(!view.WorkingTimerRunning, "A chat closed while running left its working timer ticking.");
        var again = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        again.Show(); Frame(again); Frame(again);
        Require(view.WorkingTimerRunning, "A chat shown again while still running must tick again.");
        again.Content = null; again.Close(); Dispatcher.UIThread.RunJobs();
        Require(!view.WorkingTimerRunning, "A chat closed a second time left its working timer ticking.");
    }

    // A hidden or switched-away chat keeps its draft and input history; one closed for good must not leave them in the static tables.
    internal static void ClosedChatForgetsLocalState()
    {
        ChatView.ForgetLocalDrafts();
        var chat = new FakeChat();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show(); Frame(window);
        view.Input.Text = "half-written message"; Frame(window);
        ChatView.Histories[(Workspace, Chat)] = [new SentPrompt("an earlier prompt", [], 0)];
        Require(ChatView.LocalChatStates > 0, "Typing keeps a client-local draft.");
        window.Content = null; window.Close(); Dispatcher.UIThread.RunJobs();
        Require(ChatView.LocalChatStates > 0 && ChatView.Histories.ContainsKey((Workspace, Chat)), "A hidden chat keeps its draft and history.");
        ChatView.ForgetChat(Workspace, Chat);
        Require(ChatView.LocalChatStates == 0 && !ChatView.Histories.ContainsKey((Workspace, Chat)), "A chat closed for good left its draft or history behind.");
    }

    /// <summary>Tabs opened and closed leave nothing behind in the window's per-tab tables: companion width callbacks of chat documents and diff guards.</summary>
    internal static void ClosedTabsForgetWindowState(string root)
    {
        var directory = Path.Combine(root, "closed-tab-state");
        Directory.CreateDirectory(directory);
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false);
        E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        app.Workbench.PluginRegistry.AddDocument("claude-code", new("fixture-doc", _ => new TextBlock { Text = "fixture" }) { HostsCompanions = true });
        var baseline = (app.Window.WidthSaverCount, app.Window.DiffGuardCount);
        const int Count = 5;
        for (var index = 0; index < Count; index++)
        {
            Await(app.Window.OpenPluginDocumentAsync(app.Root, "fixture-doc", "t" + index, "T" + index));
            app.Window.WidthSaver(new Tereditor.Plugins.Api.UI.CompanionHost(app.Root, "t" + index));
            var diff = new DockTab("diff:working::f" + index, "f" + index + " · Diff", "diff", "f" + index, Scope: "working");
            app.Window.Layout.Open(diff, keep: true);
            app.Window.DiffGuard(diff, app.Root + ":" + diff.Id);
        }
        Require(app.Window.WidthSaverCount == baseline.WidthSaverCount + Count && app.Window.DiffGuardCount == baseline.DiffGuardCount + Count, "Open chat and diff tabs keep their per-tab state.");
        foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
            foreach (var tab in app.Window.Layout.Tabs(group).Where(tab => tab.Kind is "plugin" or "diff").ToArray()) app.Window.Layout.Close(group, tab.Id);
        E2eWorkspace.Until(() => app.Window.WidthSaverCount == baseline.WidthSaverCount && app.Window.DiffGuardCount == baseline.DiffGuardCount);
        Require(app.Window.WidthSaverCount == baseline.WidthSaverCount && app.Window.DiffGuardCount == baseline.DiffGuardCount,
            $"Closed chat and diff tabs left companion width callbacks ({app.Window.WidthSaverCount}) or diff guards ({app.Window.DiffGuardCount}) behind.");
    }

    private static void Bounded()
    {
        var chat = new FakeChat();
        for (var index = 0; index < 20_000; index++) chat.Snapshot.Add(Item(Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(view.Transcript.Rows.Count == 20_000, "All items are rows of the transcript.");
            void Bound(string when)
            {
                Require(view.List.RealizedRows is > 0 and < 60, $"{when}: only viewport rows hold controls (had {view.List.RealizedRows}).");
                Require(ChatRowLayout.Live < 110 && ChatRowLayout.LiveTexts < 900, $"{when}: only viewport rows hold text layouts ({ChatRowLayout.Live} layouts, {ChatRowLayout.LiveTexts} texts).");
            }
            Bound("on mount");
            Require(view.List.Stuck && view.List.Scroller!.Offset.Y >= view.List.Scroller.Extent.Height - view.List.Scroller.Viewport.Height - 8, "A new chat follows its newest item.");
            foreach (var fraction in new[] { 0.5, 0.1, 0.9 })
            {
                var scroller = view.List.Scroller!;
                scroller.Offset = new Vector(0, scroller.Extent.Height * fraction);
                Frame(window); Frame(window);
                Bound("scrolled to " + fraction);
            }
            window.Width = 500; Frame(window); Frame(window);
            Bound("narrowed");
            window.Width = 1100; Frame(window); Frame(window);
            Bound("widened");
            view.List.Scroller!.Offset = new Vector(0, view.List.Scroller.Extent.Height);
            Frame(window); Frame(window);
            Require(view.List.Stuck, "Scrolling to the end follows again.");

            var before = ChatRowLayout.Built;
            for (var step = 0; step < 100; step++)
                chat.Push(Item(new ChatAssistantItem("stream", 30_000, "Streaming " + new string('w', step * 4)) { Streaming = true }));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Frame(window); Frame(window);
            Require(view.Transcript.Rows.Count == 20_001, "Streaming updates one row in place.");
            Require(ChatRowLayout.Built - before < 12, $"A hundred streaming pushes in one frame cost a few layouts, not one per push (cost {ChatRowLayout.Built - before}).");
            Require(view.List.Scroller!.Offset.Y >= view.List.Scroller.Extent.Height - view.List.Scroller.Viewport.Height - 8, "Streaming keeps following the end.");
            Bound("streaming");

            // The user scrolls up: following lets go and "jump to latest" appears.
            view.List.Scroller!.Offset = new Vector(0, view.List.Scroller.Extent.Height * 0.3);
            Frame(window); Frame(window);
            chat.Push(Item(new ChatAssistantItem("late", 30_001, "Arrived while reading")));
            Frame(window);
            Require(!view.List.Stuck && view.List.Scroller.Offset.Y < view.List.Scroller.Extent.Height * 0.5, $"Scrolling up stops following and keeps the position (stuck {view.List.Stuck}, offset {view.List.Scroller.Offset.Y:0}, extent {view.List.Scroller.Extent.Height:0}, viewport {view.List.Scroller.Viewport.Height:0}).");
            var jump = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatJumpToLatest");
            Require(jump.IsVisible, "A jump-to-latest control appears when not following.");
            view.List.JumpToLatest(); Frame(window); Frame(window);
            Require(view.List.Stuck && view.List.Scroller.Offset.Y >= view.List.Scroller.Extent.Height - view.List.Scroller.Viewport.Height - 8, "Jump to latest returns to the end.");

            // Scroll anchoring: a row far above the viewport growing taller moves nothing the reader is looking at.
            var anchored = view.List.Scroller!;
            anchored.Offset = new Vector(0, anchored.Extent.Height * 0.5);
            Frame(window); Frame(window);
            double TopOf(string id) => view.List.RowTop(id);
            var reading = view.List.VisibleRows().First(pair => pair.Top >= 0).Row;
            var readingTop = TopOf(reading.Id);
            chat.Push(Item(new ChatUserItem("i100", 100, string.Join(" ", Enumerable.Repeat("a much longer question that wraps over many lines", 80)))));
            Frame(window); Frame(window);
            Require(Math.Abs(TopOf(reading.Id) - readingTop) < 3 && !view.List.Stuck, $"The row being read stays put when one above grows ({readingTop} then {TopOf(reading.Id)}).");

            // Measuring rows above the one being read (as scrolling up through them would) or removing one moves nothing the reader sees.
            var readingRow = view.List.VisibleRows().First(pair => pair.Top >= 0).Row;
            var held = TopOf(readingRow.Id);
            var readingIndex = view.Transcript.Rows.ToList().FindIndex(row => row.Id == readingRow.Id);
            view.List.MeasureRows(readingIndex - 400, 300);
            Frame(window); Frame(window);
            Require(Math.Abs(TopOf(readingRow.Id) - held) < 1, $"Measuring rows above the reading row moves it {TopOf(readingRow.Id) - held:0.0} px.");
            chat.Push(new ChatRemovePush(Workspace, Chat, "i50"));
            Frame(window); Frame(window);
            Require(view.Transcript.Item("i50") is null && Math.Abs(TopOf(readingRow.Id) - held) < 1, "Removing a row far above the reading row moves nothing in view.");

            // The scrollbar thumb only moves forward as the list is scrolled through, though rows are first measured on the way.
            var thumbScroller = view.List.Scroller;
            thumbScroller.Offset = new Vector(0, 0); Frame(window); Frame(window);
            var thumbStep = thumbScroller.Extent.Height / 60;
            var lastThumb = -1.0;
            for (var at = 0; at < 60; at++)
            {
                thumbScroller.Offset = new Vector(0, thumbStep * at); Frame(window);
                var thumb = thumbScroller.Offset.Y / Math.Max(1, thumbScroller.Extent.Height - thumbScroller.Viewport.Height);
                Require(thumb >= lastThumb - 0.002, $"The thumb stepped back at {at}: {lastThumb:0.0000} then {thumb:0.0000}.");
                lastThumb = thumb;
            }
            Bound("after the long scroll");

            // Estimates stay near what layout measures, so a scroll to a row far away lands close; the reading position survives a tab switch.
            var drift = view.List.VisibleRows().Where(pair => pair.Height > 0)
                .Select(pair => (Estimate: ChatRowEstimates.Estimate(pair.Row, view.List.Bounds.Width), Measured: pair.Height)).ToList();
            Require(drift.Count > 3 && drift.Count(pair => pair.Estimate >= pair.Measured * 0.5 && pair.Estimate <= pair.Measured * 2) * 4 >= drift.Count * 3,
                "Row height estimates stay within half to double of the measured heights: " + string.Join(", ", drift.Select(pair => $"{pair.Estimate:0}/{pair.Measured:0}")));
            var readingBefore = view.List.ReadingPosition();
            window.Content = null; Frame(window);
            window.Content = view; Frame(window); Frame(window); Frame(window);
            var readingAfter = view.List.ReadingPosition();
            Require(readingBefore is { } was && readingAfter is { } now && was.Id == now.Id && Math.Abs(was.Delta - now.Delta) < 60, $"The reading position survives a tab switch ({readingBefore} then {readingAfter}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
        Require(ChatRowLayout.Live < 40, "Closing releases the realized layouts.");
    }

    // The pointer is an I-beam over selectable text (assistant, user, code), a hand over a link and a card header, and stays an I-beam through a drag.
    private static void TextCursors()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, "alpha beta gamma")));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 2, "First paragraph here and a [web](https://x.y) link\n\n```\ncode line one\n```")));
        chat.Snapshot.Add(Item(new ChatToolItem("t1", 3, "Bash", JsonSerializer.SerializeToElement(new { command = "echo hello" }), ChatToolState.Done) { Summary = "echo hello" }));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            Point In(string id, double x, double y) => new(origin.X + x, origin.Y + list.RowTop(id) + y);
            bool Sweep(string id, Func<bool> hit)
            {
                var height = list.VisibleRows().First(row => row.Row.Id == id).Height;
                for (double y = 4; y < height; y += 4)
                    for (double x = 8; x < 500; x += 6)
                    {
                        window.MouseMove(In(id, x, y));
                        if (hit()) return true;
                    }
                return false;
            }
            Require(Sweep("u1", () => list.IsTextCursor), "A user message shows the text cursor over its text.");
            Require(Sweep("a1", () => list.IsTextCursor), "Assistant markdown shows the text cursor over its text.");
            Require(Sweep("a1", () => list.HoveredHit is { Kind: ChatHitKind.Link } && list.SurfaceCursor is { } && !list.IsTextCursor), "A link keeps the hand.");
            var height = list.VisibleRows().First(row => row.Row.Id == "a1").Height;
            var code = false;
            for (double y = height - 40; y < height && !code; y += 3)
                for (double x = 12; x < 200 && !code; x += 4) { window.MouseMove(In("a1", x, y)); code = list.IsTextCursor; }
            Require(code, "A code block shows the text cursor over its text.");
            window.MouseMove(In("t1", 40, 10));
            Require(!list.IsTextCursor, "A card header does not show the text cursor.");
            window.MouseMove(In("u1", 600, 16));
            Require(!list.IsTextCursor, "Empty space beside the text does not show the text cursor.");
            window.MouseDown(In("u1", 24, 16), MouseButton.Left); window.MouseMove(In("u1", 600, 300));
            Require(list.IsTextCursor, "A drag keeps the text cursor even away from the text.");
            window.MouseUp(In("u1", 600, 300), MouseButton.Left);
        }
        finally { window.Close(); }
    }

    // A right click on a link in a reply offers Copy link above Copy and puts the address on the clipboard; elsewhere the menu is Copy alone.
    private static void CopiesLinks()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 1, "Read [the web](https://example.com/a?b=1#top) first.")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            var height = list.VisibleRows().First(row => row.Row.Id == "a1").Height;
            Point? link = null;
            for (double y = 4; y < height && link is null; y += 3)
                for (double x = 8; x < 500 && link is null; x += 4)
                {
                    var at = new Point(origin.X + x, origin.Y + list.RowTop("a1") + y);
                    window.MouseMove(at);
                    if (list.HoveredHit is { Kind: ChatHitKind.Link }) link = at;
                }
            Require(link is not null, "The reply draws its link.");
            window.Clipboard!.SetTextAsync("before").GetAwaiter().GetResult();
            window.MouseDown(link!.Value, MouseButton.Right); window.MouseUp(link.Value, MouseButton.Right);
            Frame(window);
            var menu = list.OpenedMenu;
            var items = menu?.Items.OfType<MenuItem>().ToArray() ?? [];
            Require(items.Select(item => item.Header as string).SequenceEqual(["Copy link", "Copy", "Copy Whole Conversation"]),
                $"A right click on a link offers Copy link, Copy and Copy Whole Conversation, got [{string.Join(", ", items.Select(item => item.Header))}].");
            items[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Frame(window);
            menu!.Close(); Frame(window);
            var copied = window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult();
            Require(copied == "https://example.com/a?b=1#top", $"Copy link copies the address as written, got '{copied}'.");
            var below = new Point(origin.X + 600, origin.Y + list.RowTop("a1") + height / 2);
            window.MouseDown(below, MouseButton.Right); window.MouseUp(below, MouseButton.Right);
            Frame(window);
            Require(list.OpenedMenu?.Items.OfType<MenuItem>().Select(item => item.Header as string).SequenceEqual(["Copy", "Copy Whole Conversation"]) == true,
                "Away from a link the menu is Copy, then Copy Whole Conversation.");
            list.OpenedMenu!.Close();
        }
        finally { window.Close(); }
    }

    // Text selection in the drawn list: drags, words, lines, copy text, streaming, and a whole 20,000-row transcript without realizing rows.
    private static void Selection()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, "alpha beta gamma")));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a1", 2, "First paragraph here\n\nSecond paragraph there")));
        chat.Snapshot.Add(Item(new ChatAssistantItem("s1", 3, "Streaming so far") { Streaming = true }));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            Point Spot(string id, double x, double dy)
            {
                var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
                return new Point(origin.X + x, origin.Y + list.RowTop(id) + dy);
            }
            string Selected() { var task = list.SelectedTextAsync(); Await(task); return task.Result; }

            window.MouseDown(Spot("u1", 24, 16), MouseButton.Left); window.MouseMove(Spot("u1", 600, 16)); window.MouseUp(Spot("u1", 600, 16), MouseButton.Left);
            Frame(window);
            Require(Selected() == "alpha beta gamma", $"Dragging within a row selects its text (got '{Selected()}').");

            window.MouseDown(Spot("u1", 24, 16), MouseButton.Left); window.MouseMove(Spot("a1", 600, 50)); window.MouseUp(Spot("a1", 600, 50), MouseButton.Left);
            Frame(window);
            var across = Selected();
            Require(across.StartsWith("alpha beta gamma\n\nFirst paragraph here") && across.Length > 40, $"Dragging across rows selects the text between (got '{across}').");

            list.SelectAll();
            Require(Selected() == "alpha beta gamma\n\nFirst paragraph here\nSecond paragraph there\n\nStreaming so far", $"Select all reads the whole transcript (got '{Selected()}').");

            var (wordStart, wordEnd) = ChatRowLayout.WordAt("alpha beta gamma", 7);
            Require("alpha beta gamma"[wordStart..wordEnd] == "beta", "A word is the run of letters around the offset.");
            var (lineStart, lineEnd) = ChatRowLayout.ParagraphAt("one\ntwo words\nthree", 6);
            Require("one\ntwo words\nthree"[lineStart..lineEnd] == "two words", "A line is the run between line breaks.");

            // A selection is anchored to ids and offsets: a streaming append and a taller row above leave it where it was.
            list.Select(("s1", 0), ("s1", 9));
            Require(Selected() == "Streaming", "A selection inside the streaming reply reads its first word.");
            chat.Push(Item(new ChatAssistantItem("s1", 3, "Streaming so far and more words") { Streaming = true }));
            chat.Push(Item(new ChatUserItem("u1", 1, string.Join(" ", Enumerable.Repeat("alpha beta gamma", 40)))));
            Frame(window); Frame(window);
            Require(Selected() == "Streaming", $"The selection survives a streaming append and a height change above (got '{Selected()}').");

            window.MouseDown(Spot("s1", 800, 600), MouseButton.Left); window.MouseUp(Spot("s1", 800, 600), MouseButton.Left);
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }

        var big = new FakeChat();
        for (var index = 0; index < 20_000; index++) big.Snapshot.Add(Item(Sample(index)));
        var bigView = new ChatView(new ChatEnvironment(big, TestAgent), Workspace, Chat);
        var bigWindow = new Window { Width = 900, Height = 700, Content = bigView, Background = Ui.Surface };
        bigWindow.Show();
        try
        {
            Frame(bigWindow); Frame(bigWindow);
            bigView.List.SelectAll();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var task = bigView.List.SelectedTextAsync();
            Await(task);
            Require(task.Result.Length > 500_000 && task.Result.StartsWith("Question 0"), $"Select all over 20,000 rows reads them all ({task.Result.Length} characters).");
            Require(bigView.List.RealizedRows is > 0 and < 60 && ChatRowLayout.Live < 110, $"Copying the transcript realizes no rows (realized {bigView.List.RealizedRows}, layouts {ChatRowLayout.Live}, {watch.ElapsedMilliseconds} ms).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { bigWindow.Close(); }
    }

    // The bubble's fill is drawn first and the prompt's blocks over it: a replayed prompt shows its text, not an empty box.
    private sealed class RowSurface(ChatRowLayout layout) : Control
    {
        public override void Render(DrawingContext context)
        {
            context.DrawRectangle(Ui.Surface, null, new Rect(0, 0, 420, layout.Height + 20));
            layout.Draw(context, false, double.NegativeInfinity, double.PositiveInfinity);
        }
    }

    // A queued message lives only in the queue above the composer; it gets its bubble when the host releases it, after what arrived meanwhile.
    private static void QueuedMessageHasNoBubble()
    {
        var transcript = new Tereditor.Plugins.Chat.UI.ChatTranscript();
        var picture = new ChatAttachment("shot.png", "/tmp/shot.png") { Kind = "image" };
        transcript.Upsert(new ChatUserItem("u1", 1, "first"));
        transcript.Upsert(new ChatUserItem("q1", 2, "later") { Queued = true, Attachments = [picture] });
        transcript.Upsert(new ChatNoticeItem("t1", 3, ChatNoticeLevel.Info, "step"));
        transcript.Upsert(new ChatUserItem("q2", 4, "after that") { Queued = true });
        Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u1", "t1"]), "Queued messages have no row in the transcript.");
        Require(transcript.QueuedMessages().Select(message => message.Id).SequenceEqual(["q1", "q2"]) && transcript.QueuedMessages()[0].Attachments is [{ Name: "shot.png" }], "The queue lists them in order, with their attachments.");
        transcript.Upsert(new ChatUserItem("q2", 4, "after that edited") { Queued = true });
        Require(transcript.Rows.Count == 2 && transcript.QueuedMessages()[1].Text == "after that edited", "Editing a queued message changes the queue only.");
        transcript.Remove("q2");
        Require(transcript.QueuedMessages().Count == 1 && transcript.Item("q2") is null, "A removed queued message leaves the queue and holds no state.");
        transcript.Upsert(new ChatNoticeItem("t2", 5, ChatNoticeLevel.Info, "step"));
        transcript.Upsert(new ChatUserItem("q1", 2, "later") { Queued = false, Attachments = [picture] });
        Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u1", "t1", "t2", "q1"]) && transcript.QueuedMessages().Count == 0 && transcript.Rows[^1].Item is ChatUserItem { Attachments: [{ Name: "shot.png" }] },
            "A released message enters the transcript where it was taken, once, with its images.");
        Require(ChatImageMarkers.Chips("[A2UI action \"cloud_message\" on surface platform] {\"name\":\"cloud_message\",\"context\":{}}", null).Text == "Pressed \"cloud_message\" on surface platform" && ChatImageMarkers.Chips("[A2UI is nice] x", null).Text == "[A2UI is nice] x",
            "An A2UI button press reads as its action and surface in the bubble, and other text is left alone.");
        transcript.Upsert(new ChatUserItem("q3", 6, "held") { Queued = true });
        transcript.Reset();
        Require(transcript.QueuedMessages().Count == 0 && transcript.Rows.Count == 0, "A reset clears the queue.");
    }

    private static void UserBubbleDrawsText()
    {
        var long_ = string.Join("\n", Enumerable.Range(0, 20).Select(i => "- item " + i));
        var prompts = new[]
        {
            new ChatUserItem("u1", 1, "implement browser extension in JS"),
            new ChatUserItem("u2", 2, "see the pictures") { Attachments = [new ChatAttachment("pasted-1.png", "/tmp/pasted-1.png"), new ChatAttachment("pasted-2.png", "/tmp/pasted-2.png")] },
            new ChatUserItem("u3", 3, "held back **bold**") { Queued = true },
            new ChatUserItem("u4", 4, long_)
        };
        foreach (var prompt in prompts)
        {
            using var layout = ChatRowLayout.Build(new ChatRow(prompt, 0, 1, false, null), 420, true);
            Require(layout.Height > 30, $"Prompt {prompt.Id} has a height ({layout.Height}).");
            var window = new Window { Width = 420, Height = 300, Content = new RowSurface(layout), Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window);
                // The first line of the prompt's text sits under the bubble's top padding; inside the bubble, away from its edge, ink must differ from the fill.
                var area = new Rect(ChatRowLayout.BubblePad + 14, ChatRowLayout.BubblePad + 3, 200, 14);
                var fillPixel = Extreme(window, new Rect(area.X, 4, 1, 1));
                var ink = Extreme(window, area);
                Require(ink != fillPixel, $"Prompt {prompt.Id}: the bubble shows its text over the fill, not an empty box.");
            }
            finally { window.Close(); }
        }
    }

    // A prompt is read as Markdown like a reply: the backticks of inline code are styling, not text; a prompt without Markdown keeps its words and line breaks.
    private static void UserMarkdown()
    {
        static (string Text, double Height, ChatRowLayout Layout) Of(string text, bool expanded = false)
        {
            var layout = ChatRowLayout.Build(new ChatRow(new ChatUserItem("u", 1, text), 0, 1, expanded, null), 420, true);
            layout.Realize(0, layout.Height);
            return (layout.SelectableText(), layout.Height, layout);
        }
        var (code, _, codeLayout) = Of("implement browser extension in JS in `./tools/`");
        using (codeLayout) Require(code == "implement browser extension in JS in ./tools/", $"Inline code in a prompt shows without its backticks (got '{code}').");
        var (list, _, listLayout) = Of("**bold** and _italic_\n\n- one\n- two\n\n```sh\nls -la\n```");
        using (listLayout) Require(!list.Contains("**") && !list.Contains("```") && list.Contains("one") && list.Contains("ls -la"), $"Bold, lists and fenced code in a prompt are rendered (got '{list}').");
        var (plain, plainHeight, plainLayout) = Of("first line\nsecond line");
        using (plainLayout) Require(plain == "first line\nsecond line", $"A prompt without Markdown keeps its text and single newlines (got '{plain}').");
        var (_, oneHeight, oneLayout) = Of("first line");
        oneLayout.Dispose();
        Require(plainHeight > oneHeight + 10, "A single newline in a prompt stays a visible line break.");
        var long_ = string.Join("\n", Enumerable.Range(0, 20).Select(i => "- item " + i));
        var (_, folded, foldedLayout) = Of(long_);
        foldedLayout.Dispose();
        var (_, open, openLayout) = Of(long_, expanded: true);
        openLayout.Dispose();
        Require(folded < 130 && open > folded + 100, $"A long Markdown prompt folds to a few lines and opens in full ({folded} folded, {open} open).");
    }

    // Inline styles compose: code inside bold, italic, links and headings keeps its monospace face with the weight, slant and link colour around it, and no marker shows.
    private static void InlineStylesCompose()
    {
        static TextRunProperties? At(string text, string word, out string plain)
        {
            var (flat, spans, _) = Markdown.Inline(text, Ui.TextBrush, Ui.Accent, 14);
            plain = flat;
            var at = flat.IndexOf(word, StringComparison.Ordinal);
            foreach (var span in spans) if (at >= span.Start && at < span.Start + span.Length) return span.Value;
            return null;
        }
        var bold = At("**`docs/TASKS.md`**, the task contract", "docs/TASKS.md", out var plain);
        Require(plain == "docs/TASKS.md, the task contract" && bold is { } b && b.Typeface.FontFamily.Name == new Typeface(Ui.CodeFont).FontFamily.Name && b.Typeface.Weight == FontWeight.Bold && Equals(b.ForegroundBrush, Ui.Accent),
            $"Code inside bold is bold monospace without backticks (got '{plain}').");
        var italic = At("*`x.y`* and _`z`_", "x.y", out plain);
        Require(plain == "x.y and z" && italic is { } i && i.Typeface.Style == FontStyle.Italic && i.Typeface.FontFamily.Name == new Typeface(Ui.CodeFont).FontFamily.Name, $"Code inside italic is italic monospace (got '{plain}').");
        var both = At("***`both`***", "both", out plain);
        Require(plain == "both" && both is { } o && o.Typeface.Style == FontStyle.Italic && o.Typeface.Weight == FontWeight.Bold, $"Code inside bold italic keeps both (got '{plain}').");
        var (linkText, _, linkTargets) = Markdown.Inline("[`code` and **bold**](https://x.y)", Ui.TextBrush, Ui.Accent, 14);
        Require(linkText == "code and bold" && linkTargets.Count == 1 && linkTargets[0] is (0, 13, "https://x.y"), $"Code and bold inside link text are one link without markers (got '{linkText}').");
        var linked = At("[`code`](https://x.y)", "code", out _);
        Require(linked is { TextDecorations: { Count: 1 } } && linked.Typeface.FontFamily.Name == new Typeface(Ui.CodeFont).FontFamily.Name, "Code in link text is monospace and underlined.");
        var (open, _, _) = Markdown.Inline("a lone ` tick, 2 * 3 * 4 and **open", Ui.TextBrush, Ui.Accent, 14);
        Require(open == "a lone ` tick, 2 * 3 * 4 and **open", $"Unmatched backticks and asterisks stay literal (got '{open}').");
        var (fenced, _, _) = Markdown.Inline("**not `closed**", Ui.TextBrush, Ui.Accent, 14);
        Require(fenced == "**not `closed**", $"A marker inside an unclosed code span does not make emphasis (got '{fenced}').");
        foreach (var text in new[] { "- **`docs/TASKS.md`**, the task contract. Old text\n  - nested **`a.cs`** one\n  - nested `b`", "# A `code` **`head`**\n\n| h | v |\n|---|---|\n| **`x`** | *`y`* |" })
        {
            using var layout = ChatRowLayout.Build(new ChatRow(new ChatAssistantItem("m", 1, text), 0, 1, false, null), 420, true);
            layout.Realize(0, layout.Height);
            var copied = layout.SelectableText();
            Require(!copied.Contains('`') && !copied.Contains("**") && (copied.Contains("docs/TASKS.md") || copied.Contains("head")), $"Copied text has no markers (got '{copied}').");
        }
    }

    // A thinking block reads as Markdown in its quiet style: bold is bold and shows no asterisks, a code block and a link keep their shape, an unclosed marker
    // closes while the block streams, and the same holds when the block is loaded from history. Copy returns the text as shown, without markers.
    private static void ThinkingMarkdown()
    {
        const string Text = "**Preparing line counts**\n\nI will run `wc -l` and read [the docs](https://example.com/docs) or [a file](file:///etc/passwd).\n\n```bash\nwc -l src/*.cs\n```\n\n- first *step*\n- second step";
        var (flat, spans, links) = Markdown.Inline("**Preparing line counts** and `code`", Ui.Muted, Ui.Accent, 12, italicBody: true);
        var head = spans.First(span => span.Start == 0).Value;
        var code = spans.First(span => span.Start == flat.IndexOf("code", StringComparison.Ordinal)).Value;
        Require(flat == "Preparing line counts and code" && head.Typeface.Weight == FontWeight.Bold && head.Typeface.Style == FontStyle.Italic && code.Typeface.Style == FontStyle.Normal && code.Typeface.FontFamily.Name == new Typeface(Ui.CodeFont).FontFamily.Name,
            $"Thinking bold is bold italic, its code is upright monospace, no marker shows (got '{flat}').");
        var (_, _, unsafeLinks) = Markdown.Inline("[a file](file:///etc/passwd) [b](javascript:alert(1))", Ui.Muted, Ui.Accent, 12, italicBody: true);
        Require(unsafeLinks.Count == 0 && links.Count == 0, "Thinking links follow the reply's safety rules: a file or script address is text.");
        foreach (var streaming in new[] { true, false })
        {
            var label = streaming ? "streaming" : "loaded";
            using var layout = ChatRowLayout.Build(new ChatRow(new ChatThinkingItem("t", 1, Text) { Streaming = streaming, DurationMs = streaming ? null : 4600 }, 0, 1, true, null), 420, true);
            layout.Realize(0, layout.Height);
            var shown = layout.SelectableText();
            Require(!shown.Contains("**") && !shown.Contains('`') && shown.Contains("Preparing line counts") && shown.Contains("wc -l src/*.cs") && shown.Contains("the docs") && shown.Contains("first step"),
                $"A {label} thinking block shows Markdown without markers; copy returns that text (got '{shown}').");
            var stops = layout.TabStops(true);
            Require(stops.Any(hit => hit.Kind == ChatHitKind.Link && hit.Arg == "https://example.com/docs"), $"The {label} block keeps the safe link clickable.");
            Require(!stops.Any(hit => hit.Kind == ChatHitKind.Link && hit.Arg!.StartsWith("file:///", StringComparison.Ordinal)), $"The {label} block does not link an unsafe address.");
        }
        foreach (var streaming in new[] { true, false })
        {
            using var layout = ChatRowLayout.Build(new ChatRow(new ChatThinkingItem("t", 1, "**Preparing line") { Streaming = streaming }, 0, 1, true, null), 420, true);
            layout.Realize(0, layout.Height);
            var shown = layout.SelectableText();
            Require(streaming ? shown.Contains("Preparing line") && !shown.Contains('*') : shown.Contains("**Preparing line"), $"An unclosed marker looks sensible ({(streaming ? "streaming closes it" : "loaded text stays as written")}): '{shown}'.");
        }
        using (var folded = ChatRowLayout.Build(new ChatRow(new ChatThinkingItem("t", 1, Text) { DurationMs = 4600 }, 0, 1, false, null), 420, true))
        using (var open = ChatRowLayout.Build(new ChatRow(new ChatThinkingItem("t", 1, Text) { DurationMs = 4600 }, 0, 1, true, null), 420, true))
            Require(open.Height > folded.Height + 60 && folded.Height < 40, "The block still folds to its summary and opens to the Markdown.");
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "count the lines") { Uuid = "uuid-1" }));
        chat.Snapshot.Add(Item(new ChatThinkingItem("think", 2, Text) { DurationMs = 4600 }));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a", 3, "Done: **12** lines.")));
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        var theme = Ui.Theme;
        try
        {
            foreach (var name in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(name));
                app.RequestedThemeVariant = name == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
                var window = new Window { Width = 520, Height = 520, Content = view, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    var origin = view.List.TranslatePoint(new Point(0, 0), window)!.Value;
                    var click = new Point(origin.X + 30, origin.Y + view.List.RowTop("think") + 10);
                    window.MouseDown(click, MouseButton.Left); window.MouseUp(click, MouseButton.Left); Frame(window);
                    window.MouseMove(new Point(origin.X + 2, origin.Y - 4)); Frame(window);
                    Require(view.List.VisibleRows().First(row => row.Row.Id == "think").Height > 100, $"A click opens the thinking block in the {name} theme.");
                    using var shot = window.CaptureRenderedFrame()!;
                    shot.Save(CheckRoot.Artifact("chat-thinking-markdown", name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(theme); app.RequestedThemeVariant = previous; }
    }

    // Highlights cover glyphs only: inside a text line's box, inside the clip the text draws in, never in a gap, and clipped text is not copied.
    private static void SelectionGeometry()
    {
        var tool = Tool("Mystery", new { text = string.Join("\n", Enumerable.Range(0, 30).Select(i => "input line " + i)) }, output: string.Join("\n", Enumerable.Range(0, 30).Select(i => "output line " + i)));
        var reply = new ChatAssistantItem("g1", 2, "A wrapped paragraph " + string.Join(" ", Enumerable.Repeat("words that wrap over several lines", 12)) + "\n\n```csharp\nvar a = 1;\n\nvar b = 2;\n```\n\nTail text.");
        foreach (var (item, expanded) in new (ChatItem, bool)[] { (tool, true), (reply, false) })
        {
            using var layout = ChatRowLayout.Build(new ChatRow(item, 0, 1, expanded, null), 420, true);
            layout.Realize(0, layout.Height);
            var parts = layout.Parts();
            var text = layout.SelectableText();
            Require(text.Length > 20, "The row has selectable text.");
            var rects = layout.RangeRects(0, text.Length);
            Require(rects.Count > 0, "A selection over the whole row highlights something.");
            foreach (var rect in rects)
            {
                var owner = parts.Where(part => part.Layout is not null).FirstOrDefault(part =>
                {
                    var local = rect.Translate(new Vector(-part.Origin.X, -part.Origin.Y));
                    var line = ChatRowLayout.LineBox(part.Layout!, local.Y + local.Height / 2);
                    var inLine = local.X >= line.X - 0.5 && local.Right <= line.Right + ChatRowLayout.NewlineCue + 0.5 && local.Y >= line.Y - 0.5 && local.Bottom <= line.Bottom + 0.5;
                    return inLine && (part.Clip is not { } clip || clip.Inflate(0.5).Contains(rect));
                });
                Require(owner.Layout is not null, $"Every highlight lies inside a text line's box and its clip ({rect}).");
            }
            Require(parts.All(part => part.Layout is not null), "Every part is realized.");
            if (item == tool)
            {
                var clipped = parts.Where(part => part.Clip is not null).ToList();
                Require(clipped.Count > 0 && clipped.All(part => part.Text.Length < 30 * 14), "Clipped boxes expose only the visible text.");
                Require(clipped.All(part => !part.Text.Contains("line 29", StringComparison.Ordinal)), "Text clipped away is not selectable or copied.");
                Require(rects.All(rect => clipped.Any(part => part.Clip!.Value.Inflate(0.5).Contains(rect)) || parts.Any(part => part.Clip is null)), "No highlight runs past a clipped box.");
            }
            else
            {
                var blocks = parts.Select(part => new Rect(part.Origin, new Size(part.Layout!.Width, part.Layout.Height))).OrderBy(box => box.Y).ToList();
                foreach (var rect in rects)
                    Require(blocks.Any(box => box.Inflate(ChatRowLayout.NewlineCue + 0.5).Contains(rect)), "No highlight is painted in a gap between blocks.");
            }
        }
        using var empty = ChatRowLayout.Build(new ChatRow(new ChatUserItem("e", 1, ""), 0, 1, false, null), 420, true);
        Require(empty.RangeRects(0, 10).Count == 0, "An empty row draws no highlight.");
    }

    // Markdown-heavy replies: blocks come and go with the viewport inside a row, and rows with the viewport in the list.
    private static void MarkdownBounded()
    {
        const string reply = "# Heading\n\nA paragraph with [a link](https://example.com), **bold**, *emphasis* and `code`.\n\n- first\n  - nested one\n  - nested two\n1. ordered\n\n> a quote that goes on\n\n| name | value |\n|---|---|\n| a | 1 |\n| b | 2 |\n\n---\n\n```cs\nvar x = 1;\n```\n\nClosing paragraph.";
        var chat = new FakeChat();
        for (var index = 0; index < 20_000; index++) chat.Snapshot.Add(Item(new ChatAssistantItem("m" + index, index, reply + " " + index)));
        chat.Snapshot.Add(Item(new ChatAssistantItem("big", 30_000, string.Join("\n\n", Enumerable.Range(0, 400).Select(block => $"Paragraph {block} of a very long answer with **weight**.")))));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var scroller = view.List.Scroller!;
            Require(view.Transcript.Rows.Count == 20_001, "Every reply is a row.");
            void Bound(string when)
            {
                Require(view.List.RealizedRows is > 0 and < 60, $"{when}: only viewport rows hold controls (had {view.List.RealizedRows}).");
                Require(ChatRowLayout.Live < 700 && ChatRowLayout.LiveTexts < 3000, $"{when}: only viewport blocks hold text layouts ({ChatRowLayout.Live} layouts, {ChatRowLayout.LiveTexts} texts).");
            }
            Bound("markdown on mount");
            // The last reply has 400 blocks: scrolling inside it realizes only the blocks in range.
            Require(ChatRowLayout.LiveTexts < 300, $"A 400-block reply holds only the blocks near the viewport (held {ChatRowLayout.LiveTexts}).");
            foreach (var fraction in new[] { 0.5, 0.02, 0.97 })
            {
                scroller.Offset = new Vector(0, scroller.Extent.Height * fraction);
                Frame(window); Frame(window);
                Bound("markdown scrolled to " + fraction);
            }
            window.Width = 480; Frame(window); Frame(window);
            Bound("markdown narrowed");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    /// <summary>Opens the chat's model menu from its footer chip in a plain window and hands it to <paramref name="check"/> while it is open.</summary>
    internal static void ModelMenu(Action<ContextMenu> check)
    {
        ChatModel[] models = [new("default", "Default (recommended)"), new("opus", "Opus 5.1") { Efforts = ["low", "medium", "high"], Family = "opus", Description = "Most capable" }, new("sonnet", "Sonnet 5.5") { Family = "sonnet" }];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "opus", Models = models, Effort = "medium" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var button = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "TerminalAgentFact_model");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => button.ContextMenu is { IsOpen: true });
            var menu = button.ContextMenu!;
            MenuPopupChecks.Settle(menu);
            check(menu);
            menu.Close();
        }
        finally { window.Close(); }
    }

    // A family the CLI reports that tereditor has no code for (Fable) leads its own row of the model menu, reads in the chip like the others, and offers the efforts the CLI lists for it.
    // Rows that open a further list (Effort, More models) draw the submenu chevron; plain rows do not.
    private static void FableMenu()
    {
        ChatModel[] models = [new("default", "Default (recommended)"), new("opus", "Opus 5.5") { Family = "opus" }, new("fable", "Fable 5.2") { Family = "fable", Efforts = ["low", "medium", "max"], Description = "For your toughest challenges" }, new("sonnet", "Sonnet 5.5") { Family = "sonnet" }];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "fable", Models = models, Effort = "medium" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var button = view.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Name == "TerminalAgentFact_model");
            var chip = string.Join(" ", button.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            Require(chip.Contains("Fable 5.2", StringComparison.Ordinal), "The chip names the chosen model: Fable 5.2 (got '" + chip + "').");
            Require(view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("medium", StringComparison.Ordinal) == true && button.Parent is { } footerRow && text.GetVisualAncestors().Contains(footerRow)), "The effort sits beside the model in the footer.");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => button.ContextMenu is { IsOpen: true });
            var menu = button.ContextMenu!;
            MenuPopupChecks.Settle(menu);
            var rows = menu.Items.OfType<MenuItem>().ToList();
            Require(rows.Select(item => item.Name).SequenceEqual(["ChatModel_opus", "ChatModel_fable", "ChatModel_sonnet", "ChatModelEffort", "ChatModelMore"]) && rows.Single(item => item.IsChecked).Name == "ChatModel_fable",
                "The model menu lists every family the CLI reports, Fable included, and checks the one in force: " + string.Join(",", rows.Select(item => item.Name)));
            Require(rows.Single(item => item.Name == "ChatModel_fable").Header is Panel { } fableHeader && fableHeader.Children.OfType<TextBlock>().Any(text => text.Text == "For your toughest challenges"), "Fable's row carries the CLI's description.");
            Require(rows.Single(item => item.Name == "ChatModelEffort").Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(["ChatEffort_low", "ChatEffort_medium", "ChatEffort_max"]), "The efforts offered are the ones the CLI lists for Fable.");
            static bool Chevron(MenuItem row) => row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(path => path.Name == "PART_ChevronPath" && path.IsVisible) || row.GetVisualDescendants().OfType<Border>().Any(slot => slot.Name == "ChatMenuChevron");
            Require(Chevron(rows.Single(item => item.Name == "ChatModelEffort")) && Chevron(rows.Single(item => item.Name == "ChatModelMore")) && rows.Where(item => item.Name?.StartsWith("ChatModel_", StringComparison.Ordinal) == true).All(item => !Chevron(item)),
                "Effort and More models draw the submenu chevron; the model rows do not.");
            var effortChevron = rows.Single(item => item.Name == "ChatModelEffort").GetVisualDescendants().OfType<Border>().Single(slot => slot.Name == "ChatMenuChevron");
            var moreChevron = rows.Single(item => item.Name == "ChatModelMore").GetVisualDescendants().OfType<Border>().Single(slot => slot.Name == "ChatMenuChevron");
            Require(!rows.Single(item => item.Name == "ChatModelEffort").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(path => path.Name == "PART_ChevronPath" && path.IsVisible), "Effort hides the theme's own chevron.");
            Require(effortChevron.Child?.GetType() == moreChevron.Child?.GetType() && Math.Round(effortChevron.Bounds.Width, 1) == Math.Round(moreChevron.Bounds.Width, 1) && Math.Round(effortChevron.Bounds.Height, 1) == Math.Round(moreChevron.Bounds.Height, 1)
                && Math.Round(effortChevron.Child!.Bounds.Width, 1) == Math.Round(moreChevron.Child!.Bounds.Width, 1) && Math.Round(effortChevron.Child.Bounds.Height, 1) == Math.Round(moreChevron.Child.Bounds.Height, 1),
                "Effort and More models draw the same chevron glyph at the same size.");
            Require(Math.Round(effortChevron.TranslatePoint(new Point(effortChevron.Bounds.Width, 0), menu)!.Value.X, 1) == Math.Round(moreChevron.TranslatePoint(new Point(moreChevron.Bounds.Width, 0), menu)!.Value.X, 1),
                "Effort and More models end their chevron at the same right edge.");
            Require(Avalonia.Automation.AutomationProperties.GetName(rows.Single(item => item.Name == "ChatModelMore")) == "More models", "More models is written like Effort, with no trailing dots.");
            menu.Close();
        }
        finally { window.Close(); }
    }

    // The "+" menu: icon rows, check rows (on and off) and rows with a hint share one grid, so heights, label x, icon slots and hints line up.
    private sealed class FakeActivity : IChatActivitySource
    {
        public ChatActivity Value;
        public event Action<string, string>? Changed;
        public ChatActivity Of(string workspaceId, string chatId) => workspaceId == Workspace && chatId == Chat ? Value : ChatActivity.Idle;
        public void Set(ChatActivity value) { Value = value; Changed?.Invoke(Workspace, Chat); }
    }

    // A chat's tab mark: a spinner while a turn runs, a warning dot while it waits for the user, nothing when quiet, and the host's board
    // turns the headers it already pushes into one small activity push per change.
    internal static void ActivityMark()
    {
        var board = new ChatActivityBoard();
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Idle))) is null, "A quiet chat that was never seen pushes no activity.");
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Running))) is { Activity: ChatActivity.Working }, "A running turn is working.");
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Running) { Model = "x" })) is null, "A header that changes nothing about the activity pushes nothing.");
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.AwaitingPermission))) is { Activity: ChatActivity.Attention }, "A pending permission needs attention.");
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Idle) { Activity = "Compacting" })) is { Activity: ChatActivity.Working }, "Compacting is working.");
        Require(board.Observe(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Idle))) is { Activity: ChatActivity.Idle }, "A finished turn settles to idle.");
        Require(board.Snapshot(Workspace) is [{ Activity: ChatActivity.Idle }] && board.Snapshot("other").Count == 0, "The snapshot keeps the idle chat so a client replaces a stale state, and lists one workspace only.");

        var source = new FakeActivity();
        var mark = new ChatActivityMark(source, Workspace, Chat);
        var window = new Window { Width = 200, Height = 60, Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { new TextBlock { Text = "Chat" }, mark } } };
        window.Show();
        try
        {
            Frame(window);
            Require(!mark.IsVisible && mark.Content is null, "An idle chat shows no mark.");
            source.Set(ChatActivity.Working); Frame(window);
            Require(mark.IsVisible && mark.Content is ChatSpinner { Width: 8, Height: 8 }, "A working chat shows the spinner an agent terminal's tab shows.");
            source.Set(ChatActivity.Attention); Frame(window);
            Require(mark.IsVisible && mark.Content is Avalonia.Controls.Shapes.Ellipse { Width: 8, Height: 8 } dot && Equals(dot.Fill, Ui.Warning), "A chat that waits for the user shows a warning dot.");
            source.Set(ChatActivity.Idle); Frame(window);
            Require(!mark.IsVisible && mark.Content is null, "A chat that went quiet shows nothing again.");
        }
        finally { window.Close(); }
    }

    internal static void PlusMenuAlignment()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { DebugLog = true } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var button = view.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Name == "ChatPlus");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => button.ContextMenu is { IsOpen: true });
            var menu = button.ContextMenu!;
            MenuPopupChecks.Settle(menu);
            var rows = menu.Items.OfType<MenuItem>().ToList();
            Require(rows.Any(row => row.Name == "TerminalIdeContextToggle") && rows.Any(row => row.Name == "ChatDebugToggle") && rows.Any(row => row.Name == "ChatSessions"), "The + menu has check rows and rows with a hint.");
            double LabelX(MenuItem row) => row.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name != "ChatMenuDetail" && !text.GetVisualAncestors().OfType<Border>().Any(border => border.Name == "ChatMenuIconSlot")).TranslatePoint(default, menu)!.Value.X;
            Require(rows.Select(row => Math.Round(row.Bounds.Height, 1)).Distinct().Count() == 1, "Every row of the + menu is equally tall, check rows included.");
            Require(rows.Select(row => Math.Round(LabelX(row), 1)).Distinct().Count() == 1, "Every label of the + menu starts at the same x.");
            var slots = rows.Select(row => row.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ChatMenuIconSlot")).ToList();
            Require(slots.Select(slot => Math.Round(slot.Bounds.Width, 1)).Distinct().Count() == 1 && slots.Select(slot => Math.Round(slot.TranslatePoint(default, menu)!.Value.X, 1)).Distinct().Count() == 1, "Every row has one icon slot of the same width at the same x.");
            var glyphs = slots.Select(slot => slot.GetVisualDescendants().OfType<Control>().FirstOrDefault(child => child.Bounds.Width > 0 && child != slot)).Where(glyph => glyph is not null).Select(glyph => Math.Round(glyph!.Bounds.Width, 1)).Distinct().ToList();
            Require(glyphs.Count == 1, "The check mark is as large as the icons.");
            var hints = rows.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).Where(text => text.Name == "ChatMenuDetail").Select(text => Math.Round(text.TranslatePoint(new Point(text.Bounds.Width, 0), menu)!.Value.X, 1)).Distinct().ToList();
            Require(hints.Count == 1, "The hints of the + menu end at one x.");
            Require(rows.All(row => ToolTip.GetPlacement(row) == PlacementMode.RightEdgeAlignedTop), "A row's tip opens beside the menu, off the composer.");
            bool Chevron(string name) => rows.Single(row => row.Name == name) is { } row && (row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(path => path.Name == "PART_ChevronPath" && path.IsVisible) || row.GetVisualDescendants().OfType<Border>().Any(slot => slot.Name == "ChatMenuChevron"));
            Require(Chevron("ChatSessions") && Chevron("ChatSkills") && !Chevron("ChatCommandMenu") && !Chevron("TerminalIdeContextToggle") && !Chevron("ChatDebugToggle"),
                "Rows that open a further list (Past conversations, Skills) draw the submenu chevron; rows that act, toggle or open a dialog do not.");
            menu.Close();
        }
        finally { window.Close(); }
    }

    // The model, effort, permission and attach pickers are menus: opened from their footer chip, the value in force a checked radio row, one click chooses and closes.
    // More models opens the hand-built searchable list, which keeps the popup family: a container, a muted header, equal rows with a check column.
    private static void PopupFamily()
    {
        ChatMode[] modes = [new("default", "Manual", "Claude will ask for approval before making each edit"), new("acceptEdits", "Edit automatically", "Claude will edit your selected text or the whole file without asking, and a long description is cut to one line"), new("plan", "Plan", "Claude will explore the code and present a plan before editing")];
        ChatModel[] models = [new("default", "Default (recommended)"), new("opus", "Opus 5.1") { Efforts = ["low", "medium", "high"], Family = "opus", Description = "Most capable" }, new("sonnet", "Sonnet 5.5") { Family = "sonnet" }];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { PermissionMode = "acceptEdits", PermissionModes = modes, Model = "opus", Models = models, Effort = "medium" } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var picked = "/tmp/picked-by-menu.txt";
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { PickFile = () => Task.FromResult<string?>(picked) }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        var closed = 0;
        view.PopupClosed += () => closed++;
        Window? host = null;
        try
        {
            Frame(window); Frame(window);
            var header = chat.Header;
            ContextMenu Open(string chip)
            {
                var button = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == chip);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                E2eWorkspace.Until(() => button.ContextMenu is { IsOpen: true });
                return button.ContextMenu!;
            }
            static string Label(MenuItem item) => item.Header as string ?? ((Panel)item.Header!).Children.OfType<TextBlock>().First().Text!;
            static void Pick(MenuItem item)
            {
                Dispatcher.UIThread.RunJobs();
                var top = TopLevel.GetTopLevel(item)!;
                top.UpdateLayout();
                var middle = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), top)!.Value;
                top.MouseMove(middle); top.MouseDown(middle, MouseButton.Left); top.MouseUp(middle, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }

            // The model menu: a flagship per family as radio rows, the current one checked, then Effort (a submenu of the levels) and More models.
            var modelMenu = Open("TerminalAgentFact_model");
            var rows = modelMenu.Items.OfType<MenuItem>().ToList();
            Require(rows.Select(item => item.Name).SequenceEqual(["ChatModel_opus", "ChatModel_sonnet", "ChatModelEffort", "ChatModelMore"]) && modelMenu.Items.OfType<Separator>().Count() == 1,
                "The model menu lists one flagship per family, then Effort and More models: " + string.Join(",", rows.Select(item => item.Name)));
            Require(rows.Take(2).All(item => item.ToggleType == MenuItemToggleType.Radio) && rows.Single(item => item.IsChecked).Name == "ChatModel_opus" && Label(rows[0]) == "Opus 5.1",
                "The flagships are radio rows and the model in force is checked.");
            Require(ToolTip.GetTip(rows[0]) as string == "Most capable" && ((Panel)rows[0].Header!).Children.OfType<TextBlock>().Any(text => text.Name == "ChatMenuDetail" && text.Text == "Most capable"),
                "A flagship's description is its muted detail and its tooltip.");
            var effort = rows[2];
            var levels = effort.Items.OfType<MenuItem>().ToList();
            Require(levels.Select(Label).SequenceEqual(["low", "medium", "high"]) && levels.All(item => item.ToggleType == MenuItemToggleType.Radio) && levels.Single(item => item.IsChecked).Name == "ChatEffort_medium",
                "Effort is a submenu of the model's levels, lowercase, the level in force checked.");
            Require(((Control)effort.Header!).GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "medium"), "The Effort row names the level in force.");
            Pick(rows[1]);
            E2eWorkspace.Until(() => chat.Calls.Contains(ChatContract.SetModel.Name) && !modelMenu.IsOpen);
            Require(true, "One click on a flagship sets the model and closes the menu.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, header)); Frame(window);

            modelMenu = Open("TerminalAgentFact_model");
            effort = modelMenu.Items.OfType<MenuItem>().Single(item => item.Name == "ChatModelEffort");
            effort.IsSubMenuOpen = true;
            E2eWorkspace.Until(() => effort.Items.OfType<MenuItem>().All(item => TopLevel.GetTopLevel(item) is not null));
            Pick(effort.Items.OfType<MenuItem>().Single(item => item.Name == "ChatEffort_high"));
            E2eWorkspace.Until(() => chat.Sets.Contains((ChatContract.SetEffort.Name, "high")) && !modelMenu.IsOpen);
            Require(true, "A level in the Effort submenu sets the effort and closes the menu.");

            // The permission modes: radio rows with only the name; the description is the tooltip.
            var modeMenu = Open("TerminalAgentFact_permission");
            var modeRows = modeMenu.Items.OfType<MenuItem>().ToList();
            Require(modeRows.Select(Label).SequenceEqual(modes.Select(mode => mode.Label)) && modeRows.All(item => item.ToggleType == MenuItemToggleType.Radio && item.Header is string) &&
                modeRows.Single(item => item.IsChecked).Name == "ChatMode_acceptEdits" && modeRows.Zip(modes).All(pair => ToolTip.GetTip(pair.First) as string == pair.Second.Description),
                "Each mode row shows only its name, the mode in force checked; the description is its tooltip.");
            Pick(modeRows.Single(item => item.Name == "ChatMode_plan"));
            E2eWorkspace.Until(() => chat.Sets.Contains((ChatContract.SetPermissionMode.Name, "plan")) && !modeMenu.IsOpen);
            Require(true, "One click on a mode sets it and closes the menu.");

            // The keys are the menu's own: Esc closes it, the arrows move and Enter chooses.
            void Press(ContextMenu menu, Key key, PhysicalKey physical)
            {
                Dispatcher.UIThread.RunJobs();
                TopLevel.GetTopLevel(menu.Items.OfType<MenuItem>().First())!.KeyPress(key, RawInputModifiers.None, physical, null);
                Dispatcher.UIThread.RunJobs();
            }
            chat.Push(new ChatHeaderPush(Workspace, Chat, header)); Frame(window);
            modeMenu = Open("TerminalAgentFact_permission");
            Press(modeMenu, Key.Escape, PhysicalKey.Escape);
            E2eWorkspace.Until(() => !modeMenu.IsOpen);
            Require(true, "Esc closes a picker menu.");
            modeMenu = Open("TerminalAgentFact_permission");
            var keyedSets = chat.Sets.Count(set => set.Method == ChatContract.SetPermissionMode.Name);
            Press(modeMenu, Key.Down, PhysicalKey.ArrowDown);
            Press(modeMenu, Key.Enter, PhysicalKey.Enter);
            try { E2eWorkspace.Until(() => chat.Sets.Count(set => set.Method == ChatContract.SetPermissionMode.Name) > keyedSets && !modeMenu.IsOpen); }
            catch (InvalidOperationException) { Console.WriteLine($"mode menu by keys: open {modeMenu.IsOpen} focus {TopLevel.GetTopLevel(modeMenu.Items.OfType<MenuItem>().First())?.FocusManager?.GetFocusedElement()} sets {string.Join(",", chat.Sets)}"); throw; }
            Require(true, "Down and Enter choose a mode in the menu without the pointer.");

            // A "+" row runs once the menu has closed: the command menu puts a slash in the input and leaves the focus there.
            view.Input.Text = "";
            var plusMenu = Open("ChatPlus");
            Pick(plusMenu.Items.OfType<MenuItem>().Single(item => item.Name == "ChatCommandMenu"));
            E2eWorkspace.Until(() => !plusMenu.IsOpen && view.Input.Text == "/" && view.Input.IsFocused);
            Require(true, "The command menu row starts a slash command in the focused input.");
            view.Input.Text = "";
            Frame(window);

            // Attach asks file or folder; the choice counts although the menu closes around the click.
            var attachMenu = Open("TerminalAttachFile");
            Require(attachMenu.Items.OfType<MenuItem>().Select(Label).SequenceEqual(["File\u2026", "Folder\u2026"]), "The attach menu offers a file or a folder.");
            Pick(attachMenu.Items.OfType<MenuItem>().Single(item => item.Name == "ChatAttachFile"));
            E2eWorkspace.Until(() => view.Attachments.Any(item => item.Path == picked) && !attachMenu.IsOpen);
            Require(true, "Choosing File\u2026 runs the file picker and attaches its pick.");

            // More models opens the searchable list from the model button: still the hand-built popup, one click chooses and closes it.
            modelMenu = Open("TerminalAgentFact_model");
            Pick(modelMenu.Items.OfType<MenuItem>().Single(item => item.Name == "ChatModelMore"));
            E2eWorkspace.Until(() => !modelMenu.IsOpen && ChatPopup.Shown.Any(flyout => flyout.Content is Border { Name: "ChatModelPicker" } && flyout.IsOpen));
            Require(true, "More models opens the searchable list once the menu has closed.");
            ChatPopup.CloseAll();
            var panel = (Border)view.ModelPanel(header, new Flyout());
            host = new Window { Width = 520, Height = 520, Content = new StackPanel { Children = { panel } }, Background = Ui.Surface };
            host.Show();
            Frame(host); Frame(host);
            Require(panel.Name == "ChatModelPicker", "The searchable list is its own container.");
            var label = panel.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatModelPickerHeader");
            Require(label.Text == "Model" && label.Foreground == Ui.Muted, "The searchable list has the muted header 'Model'.");
            var list = panel.GetVisualDescendants().OfType<ListBox>().First(box => box.Name == "ChatModelList");
            var items = list.GetVisualDescendants().OfType<ListBoxItem>().Where(item => item.DataContext is not PickRow { Kind: PickRowKind.Header }).ToList();
            Require(items.Count >= 3 && items.Select(item => Math.Round(item.Bounds.Height)).Distinct().Count() == 1, $"The model rows are all one height ({string.Join(",", items.Select(item => item.Bounds.Height))}).");
            var checks = items.Select(item => item.GetVisualDescendants().OfType<Border>().First(mark => mark.Name == "ChatPopupCheck")).ToList();
            Require(checks.Count(mark => mark.Child is not null) == 1, "The searchable list marks exactly the current model.");
            var shown = checks.First(mark => mark.Child is not null);
            var current = items[checks.IndexOf(shown)];
            var currentLabel = current.GetVisualDescendants().OfType<TextBlock>().First(text => !string.IsNullOrEmpty(text.Text) && text.Text != "\u2605" && text.Text != "\u2606").Text;
            Require(currentLabel == "Opus 5.1", $"The searchable list marks the right row ('{currentLabel}').");
            Require(checks.All(mark => Math.Abs(mark.TranslatePoint(new Point(0, 0), panel)!.Value.X - shown.TranslatePoint(new Point(0, 0), panel)!.Value.X) < 0.5 && mark.Bounds.Width == ChatPopup.CheckWidth), "The searchable list keeps the check in one column.");
            var target = items.First(item => item.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Sonnet 5.5"));
            var middle = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), host)!.Value;
            var before = closed;
            var calls = chat.Calls.Count(call => call == ChatContract.SetModel.Name);
            host.MouseDown(middle, MouseButton.Left); host.MouseUp(middle, MouseButton.Left);
            E2eWorkspace.Until(() => chat.Calls.Count(call => call == ChatContract.SetModel.Name) > calls);
            Require(closed == before + 1, "One click in the searchable list chose a model and closed it.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { host?.Close(); window.Close(); }
    }

    private static bool IsWash(IBrush? brush) =>
        brush is null || ReferenceEquals(brush, Ui.Hover) || ReferenceEquals(brush, Ui.Selected) || brush is ISolidColorBrush { Color.A: 0 };

    // Every popup of the chat is one visual system in both themes: one surface, transparent lists and rows with only the two washes, equal insets, nothing past
    // the container, text that reads. Set TEREDITOR_POPUP_SHOTS to a folder to also write each popup as a PNG.
    private static void PopupLook()
    {
        ChatMode[] modes = [new("default", "Manual", "Claude will ask for approval before making each edit"), new("acceptEdits", "Edit automatically", "Claude will edit your selected text or the whole file without asking, and a long description is cut to one line"), new("plan", "Plan", "Claude will explore the code and present a plan before editing")];
        ChatModel[] models = [new("default", "Default (recommended)"), new("opus", "Opus 5.1"), new("sonnet", "Sonnet 5.5")];
        ChatCommand[] commands = [.. Enumerable.Range(0, 12).Select(index => new ChatCommand("skill-" + index, "Does something quite useful with a description long enough that it has to be cut to one line " + index))];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { PermissionMode = "acceptEdits", PermissionModes = modes, Model = "opus", Models = models, Effort = "medium", Commands = commands } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        var now = new DateTime(2026, 10, 25, 15, 0, 0, DateTimeKind.Local);
        static string Iso(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("o");
        var sessions = new List<ChatSessionInfo>
        {
            new("a", "meow", Iso(now.AddMinutes(-5))) { Messages = 12 }, new("b", "meow", Iso(now.AddHours(-3))) { Messages = 1 },
            new("c", "A rather long conversation title that must be cut with an ellipsis inside its row", Iso(now.AddDays(-2))) { StartedIn = "chat" },
            new("d", "Last month", Iso(now.AddDays(-30))), new("e", "Older still", Iso(now.AddDays(-60)))
        };
        var shots = Environment.GetEnvironmentVariable("TEREDITOR_POPUP_SHOTS");
        var original = Ui.Theme;
        var hosts = new List<Window>();
        try
        {
            Frame(window); Frame(window);
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                window.Background = Ui.Surface;
                if (shots is not null) Console.WriteLine($"tokens {theme}: " + string.Join(" ", new (string, IBrush)[] { ("Workspace", Ui.Workspace), ("Surface", Ui.Surface), ("Sidebar", Ui.Sidebar), ("Header", Ui.Header), ("Elevated", Ui.Elevated), ("ControlFill", Ui.ControlFill), ("Hover", Ui.Hover), ("Selected", Ui.Selected), ("Border", Ui.BorderBrush), ("ControlBorder", Ui.ControlBorder) }.Select(pair => pair.Item1 + "=" + ((ISolidColorBrush)pair.Item2).Color)));
                var flyout = new Flyout();
                var usage = ChatPopup.Frame("ChatUsagePopup", view.BuildUsagePanel());
                var popups = new (string Name, Control Panel)[]
                {
                    ("model", view.ModelPanel(chat.Header, flyout)),
                    ("sessions", view.BuildSessions(sessions, _ => { }, now).Panel), ("skills", view.BuildSkills(flyout)), ("send", view.BuildSendOptions(flyout)), ("usage", usage)
                };
                foreach (var (name, panel) in popups)
                {
                    var host = new Window { Width = 700, Height = 520, Content = new Border { Padding = new Thickness(20), Child = panel }, Background = Ui.Surface };
                    hosts.Add(host);
                    host.Show();
                    Frame(host); Frame(host);
                    var label = $"{name} ({theme})";
                    var frame = (Border)panel;
                    if (shots is not null) { Directory.CreateDirectory(shots); using var capture = host.CaptureRenderedFrame(); capture!.Save(Path.Combine(shots, $"{name}-{theme}.png"), PngBitmapEncoderOptions.Default); }
                    Require(frame.Padding.Left == frame.Padding.Top && frame.Padding.Top == frame.Padding.Right && frame.Padding.Right == frame.Padding.Bottom && frame.Padding.Left > 0, $"{label}: the container pads all four sides alike.");
                    Require(ReferenceEquals(frame.Background, ChatPopup.Surface) && frame.CornerRadius.TopLeft > 0 && frame.BorderThickness.Left > 0, $"{label}: one surface, border and radius.");
                    var inner = new Rect(frame.BorderThickness.Left + frame.Padding.Left, frame.BorderThickness.Top + frame.Padding.Top, frame.Bounds.Width - 2 * (frame.BorderThickness.Left + frame.Padding.Left), frame.Bounds.Height - 2 * (frame.BorderThickness.Top + frame.Padding.Top));
                    foreach (var control in frame.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.GetVisualAncestors().OfType<ScrollViewer>().Count(scroller => frame.IsVisualAncestorOf(scroller)) == 0))
                    {
                        var at = control.TranslatePoint(new Point(0, 0), frame)!.Value;
                        var box = new Rect(at, control.Bounds.Size);
                        if (control is Avalonia.Controls.Primitives.Popup or ToolTip || control.GetType().Name.Contains("Scroll", StringComparison.Ordinal) || control.GetType().Name.Contains("Adorner", StringComparison.Ordinal)) continue;
                        Require(box.Left >= inner.Left - 0.5 && box.Right <= inner.Right + 0.5 && box.Top >= inner.Top - 0.5 && box.Bottom <= inner.Bottom + 0.5, $"{label}: {control.GetType().Name} '{control.Name}' lies inside the container's inner rect ({box} vs {inner}).");
                    }
                    foreach (var list in frame.GetVisualDescendants().OfType<ListBox>())
                    {
                        Require(IsWash(list.Background) && list.BorderThickness == default, $"{label}: the list has no fill or border of its own.");
                        Require(list.GetVisualDescendants().OfType<ScrollViewer>().All(scroller => IsWash(scroller.Background)), $"{label}: the list's scroll viewer has no fill.");
                        foreach (var item in list.GetVisualDescendants().OfType<ListBoxItem>())
                            Require(IsWash(item.Background) && item.GetVisualDescendants().OfType<ContentPresenter>().All(presenter => IsWash(presenter.Background)), $"{label}: a row is transparent or a wash.");
                        var rowsOf = list.GetVisualDescendants().OfType<ListBoxItem>().Where(item => item.DataContext is not PickRow { Kind: PickRowKind.Header } && item.DataContext is not ChatView.SessionBucketHeader).ToList();
                        if (rowsOf.Count > 0)
                        {
                            var listLeft = list.TranslatePoint(new Point(0, 0), frame)!.Value.X;
                            Require(rowsOf.All(item => Math.Abs(item.TranslatePoint(new Point(0, 0), frame)!.Value.X - listLeft) < 0.5 && item.Bounds.Right <= list.Bounds.Width + 0.5), $"{label}: rows start at the list's left edge and end inside it.");
                            var first = rowsOf[0].GetVisualDescendants().OfType<Control>().First(control => control is TextBlock || control.Name == "ChatPopupCheck");
                            var text = first.TranslatePoint(new Point(0, 0), frame)!.Value.X;
                            foreach (var heading in frame.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Name is { } n && n.EndsWith("Header", StringComparison.Ordinal)))
                                Require(Math.Abs(heading.TranslatePoint(new Point(0, 0), frame)!.Value.X - text) < 0.5, $"{label}: the header label lines up with the rows' text ({heading.TranslatePoint(new Point(0, 0), frame)!.Value.X} vs {text}).");
                            foreach (var box in frame.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible))
                                Require(Math.Abs(box.TranslatePoint(new Point(0, 0), frame)!.Value.X - listLeft) < 0.5 && box.Bounds.Right <= inner.Right + 0.5, $"{label}: the search box lines up with the list and stays inside.");
                        }
                    }
                    // Text reads on the surface it sits on (rows also selected).
                    var surface = ((ISolidColorBrush)ChatPopup.Surface).Color;
                    var worst = double.MaxValue;
                    foreach (var text in frame.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Foreground is ISolidColorBrush && !string.IsNullOrWhiteSpace(block.Text) && block.Text is not ("\u00B7" or "\u2713")))
                        foreach (var back in new[] { surface, Over(((ISolidColorBrush)Ui.Selected).Color, surface), Over(((ISolidColorBrush)Ui.Hover).Color, surface) })
                        {
                            var front = Over(((ISolidColorBrush)text.Foreground!).Color, back);
                            var ratio = (Math.Max(Luminance(front), Luminance(back)) + 0.05) / (Math.Min(Luminance(front), Luminance(back)) + 0.05);
                            if (ratio < 3.0) Console.WriteLine($"low contrast {ratio:0.0}: '{text.Text}' {text.Name} fg {((ISolidColorBrush)text.Foreground!).Color} on {back} in {text.GetVisualAncestors().OfType<Control>().Take(3).Select(a => a.GetType().Name + ':' + a.Name).Aggregate((x, y) => x + '/' + y)}");
                            worst = Math.Min(worst, ratio);
                        }
                    Console.WriteLine($"popup look: {label} worst text contrast {worst:0.0}");
                    Require(worst >= 3.0, $"{label}: popup text reads on the surface and its washes (contrast {worst:0.0}).");
                }
                foreach (var host in hosts) host.Close();
                hosts.Clear();
            }
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { foreach (var host in hosts) host.Close(); Ui.Apply(original); window.Close(); }
    }

    // The composer is one calm bubble: a raised surface with the only border and radius, a borderless input in every state, plain footer controls.
    // Set TEREDITOR_POPUP_SHOTS to a folder to also write the composer in each state as a PNG.
    private static void ComposerLook()
    {
        var shots = Environment.GetEnvironmentVariable("TEREDITOR_POPUP_SHOTS");
        var original = Ui.Theme;
        ChatSelection? selected = new("README.md", 10, 20, true);
        foreach (var theme in new[] { "dark", "light" })
        {
            Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
            foreach (var state in new[] { "idle", "typing", "running", "chips" })
            {
                var chat = new FakeChat { Header = new ChatHeader(state == "running" ? ChatStatus.Running : ChatStatus.Idle) { Model = "sonnet", Models = [new("sonnet", "Sonnet 5.5")], Effort = "medium", PermissionMode = "default", PermissionModes = [new("default", "Manual", "Ask before each edit")], Cwd = "/work/project", Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5 } } };
                chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
                chat.Snapshot.Add(Item(new ChatAssistantItem("a", 2, "An answer above the composer.")));
                var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ActiveSelection = () => state == "chips" ? selected : null }, Workspace, Chat);
                var window = new Window { Width = 760, Height = 300, Content = view, Background = Ui.Surface };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    if (state == "typing" || state == "running") view.Input.Text = "Explain what this function does and why";
                    if (state == "chips") { view.Input.Text = "Look at this"; view.AddPasted(new byte[] { 1, 2, 3 }, "image/png"); view.RefreshSelectionChip(); }
                    Frame(window); Frame(window);
                    var label = $"composer {state} ({theme})";
                    var root = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatComposer");
                    var shell = (Border)root.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatComposerShell");
                    if (shots is not null) { Directory.CreateDirectory(shots); using var capture = window.CaptureRenderedFrame(); capture!.Save(Path.Combine(shots, $"composer-{state}-{theme}.png"), PngBitmapEncoderOptions.Default); }
                    Require(Luminance(((ISolidColorBrush)shell.Background!).Color) > Luminance(((ISolidColorBrush)Ui.Surface).Color), $"{label}: the box is a step lighter than the page.");
                    Require(shell.CornerRadius.TopLeft >= 16 && shell.BorderThickness.Left > 0 && shell.Padding.Top == shell.Padding.Bottom, $"{label}: one large rounded bubble.");
                    var ringed = root.GetVisualDescendants().OfType<Border>().Where(border => border.BorderThickness.Left > 0 && border.CornerRadius.TopLeft > 0).ToList();
                    Require(ringed.Count == 1 && ReferenceEquals(ringed[0], shell), $"{label}: exactly one element, the shell, has a border and a radius ({ringed.Count}).");
                    Require(view.Input.BorderThickness == default && IsWash(view.Input.Background) && view.Input.CornerRadius == default, $"{label}: the input has no border, fill or radius of its own.");
                    var pseudo = (IPseudoClasses)view.Input.Classes;
                    foreach (var pseudoState in new[] { "", ":pointerover", ":focus", ":disabled" })
                    {
                        if (pseudoState.Length > 0) pseudo.Set(pseudoState, true);
                        Frame(window);
                        var inner = view.Input.GetVisualDescendants().OfType<Border>().First(border => border.Name == "PART_BorderElement");
                        Require(inner.BorderThickness == default && inner.CornerRadius == default && IsWash(inner.Background) && !ReferenceEquals(inner.Background, Ui.Hover),
                            $"{label}: the input's own border element stays bare in state '{pseudoState}' (thickness {inner.BorderThickness}, radius {inner.CornerRadius}, fill {inner.Background}, brush {inner.BorderBrush}).");
                        if (pseudoState.Length > 0) pseudo.Set(pseudoState, false);
                    }
                    foreach (var button in root.GetVisualDescendants().OfType<Button>().Where(button => button.Name is "ChatPlus" or "TerminalAgentFact_model" or "TerminalAgentFact_effort" or "TerminalAgentFact_permission"))
                        Require((button.Name == "ChatPlus" ? IsWash(button.Background) : ReferenceEquals(button.Background, Ui.ChipFill)) && button.BorderThickness == default, $"{label}: {button.Name} is a borderless control (the chips filled, the plus plain).");
                    var model = root.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "Sonnet 5.5");
                    var effort = root.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text is { } t && t.StartsWith("medium", StringComparison.Ordinal));
                    Require(ReferenceEquals(model.Foreground, Ui.TextBrush) && ReferenceEquals(effort.Foreground, Ui.Muted), $"{label}: the model reads in the normal tone, the effort muted.");
                }
                catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
                finally { window.Close(); }
            }
        }
        Ui.Apply(original);
    }

    // The composer shows what the next prompt carries from the editor: the selection with its lines, a preview's quote, or the open file; removable, live, cleared by sending.
    private static void DocumentSelection()
    {
        // A selection in a plugin's own document (a Visualize drawing's file, outside the open editors) is what the chat carries, until a real editor takes over.
        var source = new ChatDocuments.SelectionSource();
        var drawing = new Tereditor.Plugins.Api.UI.EditorRef("visualize:w:t", "w", "/state/visualize/abc.md", Tereditor.Plugins.Api.UI.EditorKind.File, false);
        var file = new Tereditor.Plugins.Api.UI.EditorRef("w:notes", "w", "notes.txt", Tereditor.Plugins.Api.UI.EditorKind.File, false);
        bool Listed(Tereditor.Plugins.Api.UI.EditorRef editor) => editor.Id == file.Id;
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(drawing, new(3, 1, 5, 1, "First paragraph\n")), Listed);
        Require(source.Document("w") is { Path: "/state/visualize/abc.md", StartLine: 3, EndLine: 5, HasRange: true } && source.Document("other") is null,
            "A selection in a plugin's document is the chat's selection, with its file and lines, in its own workspace.");
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(drawing, null), Listed);
        Require(source.Document("w") is null, "Collapsing the selection clears it.");
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(drawing, new(1, 1, 2, 1, "again")), Listed);
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(file, new(1, 1, 1, 4, "note")), Listed);
        Require(source.Document("w") is null, "A selection in a real editor takes over.");
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(drawing, new(1, 1, 2, 1, "again")), Listed);
        source.Observe(new Tereditor.Plugins.Api.UI.EditorLifecycleEvent(file, Tereditor.Plugins.Api.UI.EditorLifecycle.Activated), Listed);
        Require(source.Document("w") is null, "Activating a real editor takes over.");
        source.Observe(new Tereditor.Plugins.Api.UI.EditorSelectionEvent(drawing, new(1, 1, 1, 1, "quote") { Mapped = false }), Listed);
        Require(source.Document("w") is null, "Text that maps to no source lines is not offered as lines.");
        Console.WriteLine("PASS chat selection: a plugin document's selection is the chat's until a real editor takes over");
    }

    // An agent that takes structured context (ACP) gets the editor's selection as a chip in the send, not as an @path mention in the text; the chip can still be removed.
    private static void StructuredContextChips()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatSelection? selected = new("src/Alpha.cs", 3, 5, true);
        Action? changed = null;
        var agent = TestAgent with { StructuredContext = true };
        var view = new ChatView(new ChatEnvironment(chat, agent) { ActiveSelection = () => selected, WatchSelection = handler => { changed = handler; return new Subscription(() => changed = null); } }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Control Row() => view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatSelectionRow");
            int Attached() => view.GetVisualDescendants().OfType<Button>().Count(button => button.Name?.StartsWith("ChatAttachment_", StringComparison.Ordinal) == true);
            void Fire() { changed!(); Frame(window); Frame(window); }
            Fire();
            Require(Row().IsVisible, "The selection chip shows for an agent with structured context.");
            view.AddAttachment("/tmp/notes.txt");
            Frame(window);
            Require(Attached() == 1, "A picked file is a chip in the composer.");
            view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatAttachment_notes.txt").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window);
            Require(Attached() == 0, "A file chip is removed before sending.");
            view.AddAttachment("/tmp/notes.txt");
            view.Input.Text = "explain";
            Await(view.Submit()); Frame(window);
            var sent = chat.SendParams.Last();
            Require(sent.Text == "explain" && sent.Attachments is { Count: 2 } files && files[0].Path == "/tmp/notes.txt" && files[1] is { Kind: "selection", Path: "src/Alpha.cs", StartLine: 3, EndLine: 5, Name: "Alpha.cs:3-5" },
                $"The prompt text stays as typed and the selection rides as a chip ({sent.Text}).");
            Require(!Row().IsVisible && Attached() == 0, "Sending clears both chips.");

            selected = new("src/Alpha.cs", 1, 1, false) { Quote = "from the preview" }; Fire();
            Row().GetVisualDescendants().OfType<Button>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window);
            view.Input.Text = "no context";
            Await(view.Submit()); Frame(window);
            Require(chat.SendParams.Last().Attachments is null, "A removed selection chip sends nothing.");
            selected = new("src/Alpha.cs", 1, 1, false) { Quote = "from another preview" }; Fire();
            view.Input.Text = "what is this";
            Await(view.Submit()); Frame(window);
            Require(chat.SendParams.Last() is { Text: "what is this", Attachments: [{ Kind: "selection", Quote: "from another preview", Name: "Alpha.cs (selected text)" }] }, "Text selected in a preview rides as the quote of a selection chip.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private static void SelectionChip()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        ChatSelection? selected = new("README.md", 10, 20, true);
        Action? changed = null;
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ActiveSelection = () => selected, WatchSelection = handler => { changed = handler; return new Subscription(() => changed = null); } }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Control Row() => view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatSelectionRow");
            string Label() => Row().GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatSelectionChipLabel").Text!;
            string All() => string.Join(" ", Row().GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            void Fire() { changed!(); Frame(window); Frame(window); }
            Require(changed is not null, "The view watches the editor's selection.");
            Fire();
            Require(Row().IsVisible && Label() == "README.md, 11 lines" && All().Contains("#L10-20", StringComparison.Ordinal), $"A line selection shows 'name, N lines' with its range ({All()}).");
            selected = new("README.md", 3, 3, true); Fire();
            Require(Label() == "README.md, 1 line" && All().Contains("#L3-3", StringComparison.Ordinal), "The chip follows the selection as it changes.");
            var quote = "Some selected text\nfrom the rendered preview that is far too long for a chip label";
            selected = new("README.md", 1, 1, false) { Quote = quote }; Fire();
            Require(Row().IsVisible && Label().StartsWith("README.md: \u201CSome selected text from the ren", StringComparison.Ordinal) && Label().Length < quote.Length && Label().Contains('\u2026'), $"A selection without source lines shows its quote, cut ({Label()}).");
            Require(ToolTip.GetTip(Row().GetVisualDescendants().OfType<Button>().First()) is string tip && tip.Contains("far too long for a chip label", StringComparison.Ordinal), "The tooltip holds the whole quote.");
            selected = new("README.md", 1, 1, false); Fire();
            Require(Row().IsVisible && Label() == "README.md" && Row().GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatSelectionChipLabel").Foreground == Ui.Hint, "With no selection the open file shows alone, lighter.");

            // Removing turns the attachment off for the prompt; a new selection brings it back.
            selected = new("README.md", 4, 6, true); Fire();
            Row().GetVisualDescendants().OfType<Button>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window);
            Require(!Row().IsVisible && view.WithEditorContext("plain") == "plain", "Removing the chip leaves the selection out of the prompt.");
            selected = new("README.md", 7, 9, true); Fire();
            Require(Row().IsVisible && Label() == "README.md, 3 lines", "A new selection brings the chip back.");

            // The prompt carries exactly what the chip shows, and sending clears the chip.
            view.Input.Text = "explain";
            Await(view.Submit()); Frame(window);
            Require(chat.Sends.Last() == "@README.md#L7-9 explain" && !Row().IsVisible, $"The sent text matches the chip and the chip clears ({chat.Sends.Last()}).");
            selected = new("README.md", 1, 1, false) { Quote = "a quoted line" }; Fire();
            view.Input.Text = "what is this";
            Await(view.Submit()); Frame(window);
            Require(chat.Sends.Last() == "@README.md\n> a quoted line\n\nwhat is this" && !Row().IsVisible, $"A quote goes out as a block quote ({chat.Sends.Last().Replace("\n", "|")}).");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }

    // The model picker is one flat list: Favorites and Recent only when they hold something, then the CLI's models with Default first; no headers
    // unless the host names a second provider. A chip shows the list entry's label for an id or alias the entry answers to.
    private static void Pickers()
    {
        ChatModel[] models = [new("opus", "Opus 5.1"), new("default", "Default (recommended)"), new("sonnet", "Sonnet 5.5"), new("haiku", "Haiku 5.5")];
        var none = new HashSet<string>();
        var plain = ModelPicks.Rows(models, ModelPreferences.Empty, "", null, false, none);
        Require(plain.All(row => row.Kind == PickRowKind.Model) && plain.Select(row => row.Model!.Id).SequenceEqual(["default", "opus", "sonnet", "haiku"]),
            "With no favorites or recents the picker is a flat list, the Default entry first and the CLI's order after it.");
        var prefs = ModelPreferences.Empty.ToggleFavorite("haiku").Picked("opus").ToggleHidden("sonnet");
        var ordered = ModelPicks.Rows(models, prefs, "", null, false, none);
        Require(ordered[0] is { Title: "Favorites" } && ordered[1].Model!.Id == "haiku" && ordered[2] is { Title: "Recent" } && ordered[3].Model!.Id == "opus" &&
            ordered.Skip(4).Select(row => row.Model?.Id).SequenceEqual(["default", "opus"]) && !ordered.Any(row => row.Model?.Id == "sonnet"),
            "Favorites and Recent lead when non-empty, then every other model; a hidden model stays out of the list.");
        Require(ModelPicks.Rows(models, prefs, "", null, true, none).Any(row => row.Model?.Id == "sonnet"), "Hidden models come back when asked for.");
        var found = ModelPicks.Rows(models, ModelPreferences.Empty, "son", null, false, none).Where(row => row.Kind == PickRowKind.Model).Select(row => row.Model!.Id).ToList();
        Require(found.Contains("sonnet") && !found.Contains("opus") && ModelPicks.Score("Sonnet 5.5", "s55") > 0 && ModelPicks.Score("Sonnet 5.5", "zz") == 0, "The filter is fuzzy: it ranks word starts and drops non-matches.");
        ChatModel[] two = [new("a", "Alpha") { Provider = "One" }, new("b", "Beta") { Provider = "Two" }];
        Require(ModelPicks.Rows(two, ModelPreferences.Empty, "", "a", false, none).Count(row => row.Kind == PickRowKind.Header) == 2 &&
            !ModelPicks.Rows([new("a", "Alpha") { Provider = "One" }, new("b", "Beta") { Provider = "One" }], ModelPreferences.Empty, "", "a", false, none).Any(row => row.Kind == PickRowKind.Header),
            "Only a second provider adds headers.");
        ChatModel[] catalog = [new("default", "Default (recommended)"), new("sonnet-5-5", "Sonnet 5.5"), new("haiku-5-5", "Haiku 5.5")];
        Require(ModelPicks.Label("haiku-5-5", catalog) == "Haiku 5.5" && ModelPicks.Label("claude-sonnet-5-5", catalog) == "Sonnet 5.5" && ModelPicks.Label("claude-haiku-5-5-20260101", catalog) == "Haiku 5.5" &&
            ModelPicks.Label("default", catalog) == "Default (recommended)" && ModelPicks.Label("mystery-9", catalog) == "mystery-9", "A chip names a model by its list entry, leniently, and by the raw id when none matches.");
        Require(ModelPreferences.Parse(prefs.Serialize()) is { } round && round.Favorites.SequenceEqual(prefs.Favorites) && round.Hidden.SequenceEqual(prefs.Hidden) && ModelPreferences.Parse("not json") == ModelPreferences.Empty,
            "Preferences round-trip through the stored text and survive garbage.");
        // Flyout lists are as tall as their text, and a selected row reads: its text has contrast against its fill.
        var plainList = ChatView.Tight(new ListBox { ItemsSource = new[] { "one", "two", "three" }, SelectedIndex = 1, Width = 200 });
        var tightWindow = new Window { Width = 300, Height = 300, Content = plainList, Background = Ui.Surface };
        tightWindow.Show();
        try
        {
            Frame(tightWindow); Frame(tightWindow);
            var rowsShown = plainList.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Require(rowsShown.Count == 3 && rowsShown.All(item => item.Bounds.Height <= 26), $"List rows are compact (heights {string.Join(", ", rowsShown.Select(item => item.Bounds.Height))}).");
            var chosen = rowsShown[1].GetVisualDescendants().OfType<ContentPresenter>().First();
            static double Luminance(Color color) { static double Channel(byte value) { var c = value / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); } return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B); }
            var fill = ((ISolidColorBrush)Ui.Selected).Color;
            var ink = chosen.Foreground is ISolidColorBrush foreground ? foreground.Color : Colors.Black;
            var (light, dark) = (Math.Max(Luminance(fill), Luminance(ink)), Math.Min(Luminance(fill), Luminance(ink)));
            Require(chosen.Background is ISolidColorBrush shown && shown.Color == fill && (light + 0.05) / (dark + 0.05) >= 4.5, "A selected row is drawn with the selected fill and text that contrasts with it.");
        }
        finally { tightWindow.Close(); }

        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) { Model = "claude-opus-4-5", Models = models } };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(view.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "TerminalAgentFact_model") && !view.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "TerminalAgentFact_effort"),
                "The footer offers one model selector with the effort beside it, and no separate effort chip.");
            // The host's provider groups the picker, a model's own efforts are what the thinking selector offers, and a change under way shows on its chip.
            ChatModel[] hosted = [new("a", "Alpha") { Efforts = ["low", "high"] }];
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Pending = "effort low" }));
            Frame(window);
            Require(ChipText(view, "TerminalAgentFact_model").Contains("\u2026", StringComparison.Ordinal) && !ChipText(view, "TerminalAgentFact_model").Contains('\u2192'), "A change the host reports under way shows an ellipsis on its chip, not an arrow.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Pending = null, Effort = "high" }));
            Frame(window);
            Require(!ChipText(view, "TerminalAgentFact_model").Contains('\u2026'), "The pending marker clears once the host does.");
        }
        finally { window.Close(); }
    }

    // The chevron and the status dot share one vertical centre, the first text line's, for every tool state and for the thinking and activity rows.
    private static void GlyphAlignment()
    {
        var input = JsonSerializer.SerializeToElement(new { command = "ls" });
        var rows = new List<(string Name, ChatItem Item, bool Open, bool Dot)>();
        foreach (var state in new[] { ChatToolState.Done, ChatToolState.Running, ChatToolState.Failed })
            foreach (var open in new[] { false, true })
                rows.Add(($"Bash {state} open={open}", new ChatToolItem("g" + state, 1, "Bash", input, state), open, true));
        rows.Add(("Thought", new ChatThinkingItem("gt", 1, "hmm"), false, false));
        rows.Add(("Thought open", new ChatThinkingItem("gt", 1, "hmm"), true, false));
        foreach (var (name, item, open, dot) in rows)
        {
            using var layout = ChatRowLayout.Build(new ChatRow(item, 0, 1, open, null), 700, true);
            var (chevron, dotY, text) = layout.GlyphCentres();
            Require(chevron is { } c && text is { } t && Math.Abs(c - t) <= 1 && (!dot || dotY is { } d && Math.Abs(d - c) < 0.01),
                $"{name}: chevron {chevron}, dot {dotY} and first line {text} share one vertical center.");
        }
    }

    // A tool title is shown whole while the row has room and trimmed only when it does not fit; it uses the width after the chevron and the dot to within 1px.
    private static void ToolTitleWidth()
    {
        var input = JsonSerializer.SerializeToElement(new { query = "x" });
        var tools = new[]
        {
            new ChatToolItem("tt1", 1, "mcp__plugin_acme_extremely_long_server_name__a_rather_long_tool_name", input, ChatToolState.Done),
            new ChatToolItem("tt2", 2, "Agent", JsonSerializer.SerializeToElement(new { description = "d" }), ChatToolState.Failed)
        };
        foreach (var tool in tools)
            foreach (var open in new[] { false, true })
            {
                using (var wide = ChatRowLayout.Build(new ChatRow(tool, 0, 1, open, null), 900, true))
                {
                    var title = wide.ToolTitle();
                    Require(title is { } t && t.Full <= t.Room && Math.Abs(t.Drawn - t.Full) <= 1, $"{tool.Name} open={open}: at 900px the title is drawn whole ({title}).");
                }
                foreach (var width in new[] { 160d, 220d, 300d })
                {
                    using var narrow = ChatRowLayout.Build(new ChatRow(tool, 0, 1, open, null), width, true);
                    var title = narrow.ToolTitle();
                    Require(title is { } t && t.Drawn <= t.Room + 1 && (t.Full <= t.Room ? Math.Abs(t.Drawn - t.Full) <= 1 : t.Drawn >= t.Room - 24) && TextRight(narrow) <= width,
                        $"{tool.Name} open={open}: at {width}px the title is whole or trimmed to the room, and the row fits ({title}).");
                }
            }
    }

    private static double TextRight(ChatRowLayout layout) => layout.TextBounds().Max(rect => rect.Right);

    private static double Height(ChatItem item, bool expanded, out IReadOnlyList<ChatHit> hits)
    {
        using var layout = ChatRowLayout.Build(new ChatRow(item, 0, 1, expanded, null), 700, true);
        hits = [.. layout.OwnHits];
        return layout.Height;
    }

    // Each kind of item is drawn as the extension draws it: folded rows open, meta lines are plain, empty rows take no room, a long prompt is clipped.
    private static void ItemKinds()
    {
        var peer = new ChatNoticeItem("peer", 1, ChatNoticeLevel.Info, "ignored") { Category = ChatNoticeKinds.Peer, Label = "Message from @ana", Detail = "hello there\nsecond line\nthird line" };
        Require(Height(peer, false, out var peerHits) < Height(peer, true, out _) && peerHits.Any(hit => hit.Kind == ChatHitKind.Toggle), "A peer message is a folded row that opens to its body.");
        var task = new ChatNoticeItem("tn", 2, ChatNoticeLevel.Info, "Background command done") { Category = ChatNoticeKinds.TaskNotification };
        Height(task, false, out var taskHits);
        Require(taskHits.Count == 0, "A task notification without details is a plain line, nothing to open.");
        var compaction = new ChatNoticeItem("c", 3, ChatNoticeLevel.Info, "Compacted chat \u00B7 auto \u00B7 120k tokens freed") { Category = ChatNoticeKinds.Compaction, Detail = "summary\nof\nthe chat" };
        Require(Height(compaction, false, out _) < Height(compaction, true, out _), "A compaction is a folded row that opens to its summary.");
        Require(Height(new ChatAssistantItem("e", 4, "   "), false, out _) == 0 && Height(new ChatUserItem("e2", 5, ""), false, out _) == 0, "Empty rows draw nothing.");
        var longPrompt = new ChatUserItem("long", 6, string.Join("\n", Enumerable.Repeat("a line of a long prompt", 12)));
        Require(Height(longPrompt, false, out var clipHits) < Height(longPrompt, true, out _) && clipHits.Any(hit => hit.Kind == ChatHitKind.Toggle), "A long prompt is clipped, with Show more.");
        var fromPlugin = new ChatUserItem("pl", 7, "automated") { Origin = new ChatOrigin("plugin") { Name = "ci" }, Uuid = "u" };
        Height(fromPlugin, false, out var pluginHits);
        Require(!pluginHits.Any(hit => hit.Kind is ChatHitKind.Fork or ChatHitKind.Rewind), "A prompt that no human typed is a folded row without fork or rewind.");
        // Actions never overlap text: a reply has none (Copy is in the right-click menu), a prompt's Fork and Rewind sit below its bubble, for short, long and wrapped messages.
        foreach (var text in new[] { "ok", string.Join(" ", Enumerable.Repeat("a long wrapped sentence that goes on", 30)), "line one\nline two\nline three\nline four\nline five" })
        {
            using var reply = ChatRowLayout.Build(new ChatRow(new ChatAssistantItem("r", 1, text), 0, 1, false, null), 500, true);
            Require(reply.OwnHits.Count == 0 && reply.Height - reply.BlocksBottom < 24, $"A reply has no hover action and no strip below it (hits {reply.OwnHits.Count}, height {reply.Height}, blocks end {reply.BlocksBottom}).");
            Require(ChatList.CopyText(new ChatAssistantItem("r", 1, text)) == text && ChatList.CopyText(new ChatUserItem("p", 2, text)) == text && ChatList.CopyText(new ChatAssistantItem("e", 3, "")) is null, "Right-click Copy takes a reply's or a prompt's text.");
            using var prompt = ChatRowLayout.Build(new ChatRow(new ChatUserItem("p", 2, text) { Uuid = "u" }, 0, 1, false, null), 500, true);
            prompt.Realize(0, prompt.Height);
            var actions = prompt.OwnHits.Where(hit => hit.Kind is ChatHitKind.Fork or ChatHitKind.Rewind).Select(hit => hit.Bounds).ToList();
            Require(actions.Count == 2 && actions.All(action => !prompt.TextBounds().Any(bounds => bounds.Intersects(action))) && actions.All(action => action.Bottom <= prompt.Height), $"Fork and Rewind clear the prompt's text ({text.Length} chars).");
        }
        // Insets: a bubble pads its text equally on all four sides, the rows' own 4 plus the edge pad equal the side inset, and the gap after a bubble with no actions is the rows' own 8.
        using (var bubble = ChatRowLayout.Build(new ChatRow(new ChatUserItem("b", 9, "is it a multiplexer or an IDE?"), 0, 1, false, null), 500, true))
        {
            bubble.Realize(0, bubble.Height);
            var textBox = bubble.TextBounds().Single();
            Require(textBox.X == ChatRowLayout.Pad + ChatRowLayout.BubblePad && textBox.Y == 4 + ChatRowLayout.BubblePad, $"A bubble's text sits {ChatRowLayout.BubblePad} from its left and top edges (at {textBox.X - ChatRowLayout.Pad}, {textBox.Y - 4}).");
            Require(bubble.Height == 4 + 2 * ChatRowLayout.BubblePad + textBox.Height + 4, $"A bubble with no actions is followed by the rows' own gap of 8 and padded {ChatRowLayout.BubblePad} below its text (height {bubble.Height}).");
        }
        Require(ChatRowLayout.EdgePad + 4 == ChatRowLayout.Pad, "The transcript's top and bottom inset equals its side inset.");
        var held = new ChatUserItem("held", 8, "later") { Queued = true, Uuid = "u2" };
        Height(held, false, out var heldHits);
        Require(!heldHits.Any(hit => hit.Kind is ChatHitKind.Fork or ChatHitKind.Rewind), "A held prompt has no actions.");
    }

    // The CLI's image marker is shown as the file's name with the path in a tooltip; the item keeps the raw text for copy, Rewind and history.
    private static void ImageMarkers()
    {
        const string path = "/private/tmp/claude-501/-Users-x/abc/images/3.png";
        static string Shown(ChatUserItem item, out IReadOnlyList<ChatHit> hits, out double height)
        {
            using var layout = ChatRowLayout.Build(new ChatRow(item, 0, 1, false, null), 500, true);
            hits = [.. layout.OwnHits];
            height = layout.Height;
            return string.Join("|", layout.Parts().Select(part => part.Text));
        }
        var alone = new ChatUserItem("m1", 1, $"[Image: source: {path}]");
        var text = Shown(alone, out var hits, out var aloneHeight);
        Require(text == "3.png" && !text.Contains("tmp", StringComparison.Ordinal) && hits.Any(hit => hit.Kind == ChatHitKind.Tip && hit.Arg == path), $"A bubble of only a marker shows the file name as a chip and the path as its tooltip ('{text}').");
        Require(aloneHeight < Height(new ChatUserItem("m0", 1, "x"), false, out _) + 20 && ChatList.CopyText(alone) == alone.Text, "A marker-only bubble has no empty text line and copies the raw text.");
        text = Shown(new ChatUserItem("m2", 2, $"look at this [Image: source: {path}] please"), out hits, out _);
        Require(text == "look at this please|3.png" && !text.Contains("Image", StringComparison.Ordinal), $"A marker inside text leaves the text and joins the chips ('{text}').");
        text = Shown(new ChatUserItem("m3", 3, $"[Image: source: {path}]\n[Image: source: /tmp/b/4.jpg]\ntwo") { Attachments = [new ChatAttachment("pasted-1.png", "")] }, out hits, out _);
        Require(text == "two|pasted-1.png, |3.png, |4.jpg" && hits.Count(hit => hit.Kind == ChatHitKind.Tip) == 2, $"Two markers and an attachment make one chip row ('{text}').");
        text = Shown(new ChatUserItem("m4", 4, "see [Image #2] there"), out hits, out _);
        Require(text == "see there|Image #2" && hits.Count == 0, $"An [Image #N] reference is a chip without a path ('{text}').");
        Require(Shown(new ChatUserItem("m5", 5, "an [Image of a cat] is fine"), out _, out _) == "an [Image of a cat] is fine", "Other bracketed text is left alone.");

        text = Shown(new ChatUserItem("m6", 6, $"```\n[Image: source: {path}]\n```\nafter"), out hits, out _);
        Require(text.Contains(path, StringComparison.Ordinal) && !hits.Any(hit => hit.Kind == ChatHitKind.Tip), "A marker inside a fenced code block stays as written.");
        text = Shown(new ChatUserItem("m7", 7, $"intro\n\n[Image: source: {path}]\n\n**bold** tail"), out _, out _);
        Require(!text.Contains("tmp", StringComparison.Ordinal) && text.EndsWith("3.png", StringComparison.Ordinal), $"A marker on a line of its own leaves Markdown paragraphs intact and draws no path ('{text}').");

        // The replay of a stored transcript gives the raw marker text in the item; the bubble then shows the chip.
        var directory = Path.Combine(Path.GetTempPath(), "tereditor-chat-marker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "s.jsonl");
            File.WriteAllLines(file, [JsonSerializer.Serialize(new { type = "user", uuid = "r-u", message = new { role = "user", content = $"fix it [Image: source: {path}]" } })]);
            var folder = new Tereditor.Plugins.ClaudeCode.Host.Chat.ChatFolder();
            Tereditor.Plugins.ClaudeCode.Host.Chat.ChatTranscript.Replay(folder, file, null, CancellationToken.None);
            var replayed = folder.Items.OfType<ChatUserItem>().Single();
            Require(replayed.Text == $"fix it [Image: source: {path}]" && Shown(replayed, out _, out _) == "fix it|3.png", "A replayed prompt keeps its marker in the item and shows it as a chip.");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void PressKey(Control target, Key key) => target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    // A request waits above the composer, first in first out: the transcript dims, numbers and Esc answer, Left and Right choose where "don't ask again" is saved.
    private static void Requests()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.AwaitingPermission) };
        ChatDestination[] places = [new("localSettings", "this project (just you)", "Saves to .claude/settings.local.json"), new("userSettings", "all projects", "Saves to ~/.claude/settings.json")];
        ChatPermissionItem Ask(string id, long seq) => new(id, seq, "req-" + id, "Bash", JsonSerializer.SerializeToElement(new { command = "ls" }))
        { Prompt = "Allow this bash command?", AlwaysLabel = "Yes, allow Bash(ls)", AlwaysScoped = true, DefaultDestination = "localSettings", Destinations = places };
        chat.Snapshot.Add(Item(Ask("one", 1)));
        chat.Snapshot.Add(Item(Ask("two", 2)));
        var preference = new MemoryPreference();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ComposerPreference = preference }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(view.RequestPanel.IsVisible && view.RequestPrompt == "Allow this bash command?" && view.List.Opacity < 1 && view.Placeholder() == "Waiting for permission\u2026" && view.Input.PlaceholderText == "Waiting for permission\u2026",
                "The first request shows above the composer, the transcript dims and the composer says it is waiting.");
            var panel = view.RequestPanel.GetVisualDescendants().OfType<StackPanel>().First(item => item.Name == "ChatPermission");
            var always = () => view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatPermAlways");
            Require(string.Join(" ", always().GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)).Contains("for this project (just you)", StringComparison.Ordinal), "The second answer names where it is saved.");
            PressKey(panel, Key.Right); Frame(window);
            Require(string.Join(" ", always().GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)).Contains("for all projects", StringComparison.Ordinal) && preference.Get()!.Contains("userSettings", StringComparison.Ordinal), "Right changes the destination and it is remembered.");
            PressKey(view.RequestPanel.GetVisualDescendants().OfType<StackPanel>().First(item => item.Name == "ChatPermission"), Key.D2);
            E2eWorkspace.Until(() => chat.Answers.Count == 1);
            Require(chat.Answers[0] is { Allow: true, Remember: true, Destination: "userSettings" }, "Key 2 allows and remembers the rule for the chosen destination.");
            E2eWorkspace.Until(() => view.RequestPanel.IsVisible && view.Transcript.FirstPending()?.Id == "two");
            var reason = view.RequestPanel.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ChatPermReason");
            Require(reason.PlaceholderText == "Tell Claude what to do instead", "Rejecting takes a reason.");
            reason.Text = "use rg instead";
            Press(view, "ChatPermNo");
            E2eWorkspace.Until(() => chat.Answers.Count == 2);
            Require(chat.Answers[1] is { Allow: false, Reason: "use rg instead" }, "No carries the reason typed beside it.");
            E2eWorkspace.Until(() => !view.RequestPanel.IsVisible && view.List.Opacity == 1);
            chat.Push(Item(Ask("three", 3)));
            Frame(window);
            PressKey(view.RequestPanel.GetVisualDescendants().OfType<StackPanel>().First(item => item.Name == "ChatPermission"), Key.Escape);
            E2eWorkspace.Until(() => chat.Answers.Count == 3);
            Require(chat.Answers[2] is { Allow: false, Reason: null }, "Esc rejects with the plain refusal.");
        }
        finally { window.Close(); }
    }

    // An ACP agent's chat: the chips are what the agent offered (model, mode, other options), and the approval card shows what the agent said and its own answers.
    private static void AcpOffered()
    {
        var agent = new ChatAgent("ACP agent", "agent", "acp-chat", "acp") { PickersWhenOffered = true };
        static bool Has(ChatView view, string name) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);
        // Nothing offered: no model chip and no permission chip, only the facts.
        var bare = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        bare.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, bare.Header));
        var bareView = new ChatView(new ChatEnvironment(bare, agent), Workspace, Chat);
        var bareWindow = new Window { Width = 900, Height = 700, Content = bareView, Background = Ui.Surface };
        bareWindow.Show();
        try
        {
            Frame(bareWindow); Frame(bareWindow);
            Require(!Has(bareView, "TerminalAgentFact_model") && !Has(bareView, "TerminalAgentFact_permission"), "An agent that offers no model and no mode gets neither chip.");
        }
        finally { bareWindow.Close(); }

        ChatOption thought = new("thought", "Thought level", "select", "high") { Category = "thought_level", Description = "How hard it thinks", Values = [new("low", "Low"), new("high", "High")] };
        ChatOption verbose = new("verbose", "Verbose", "boolean", "false");
        ChatPermissionItem Ask() => new("ask", 1, "req-ask", "Create file", JsonSerializer.SerializeToElement(new { command = new[] { "echo", "hi" }, file_path = "/work/a.txt" }))
        {
            Prompt = "Allow \"Create file\"?",
            ToolKind = "edit",
            Locations = ["/work/a.txt:3"],
            Diffs = [new("/work/a.txt", null, "one\ntwo")],
            Options = [new("once", "Yes, once", "allow_once"), new("always", "Yes, always", "allow_always") { Warning = "Allowing always can be risky: it may re-run" }, new("no", "No", "reject_once"), new("never", "Never", "reject_always")]
        };
        var chat = new FakeChat
        {
            Header = new ChatHeader(ChatStatus.Idle)
            {
                Model = "m1",
                Models = [new("m1", "Mini"), new("m2", "Max") { Description = "The best one" }],
                PermissionMode = "auto",
                PermissionModes = [new("auto", "Auto", "Runs without asking"), new("review", "Review", "Asks before it edits")],
                Options = [thought, verbose]
            }
        };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, agent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(ChipText(view, "TerminalAgentFact_model").Contains("Mini", StringComparison.Ordinal) && ChipText(view, "TerminalAgentFact_permission").Contains("Auto", StringComparison.Ordinal), "The model and mode chips show the agent's names.");
            Require(ChipText(view, "TerminalAgentFact_option_thought").Contains("High", StringComparison.Ordinal) && ChipText(view, "TerminalAgentFact_option_verbose").Contains("Verbose off", StringComparison.Ordinal), "Each other option has a chip with its value.");
            var models = view.ModelMenu(chat.Header, view).Items.OfType<MenuItem>().Select(item => item.Name).ToList();
            Require(models.SequenceEqual(["ChatModel_m1", "ChatModel_m2"]), "The model menu lists the agent's models alone, with no Claude effort levels.");
            view.ModelMenu(chat.Header, view).Items.OfType<MenuItem>().First(item => item.Name == "ChatModel_m2").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => chat.Calls.Contains(ChatContract.SetModel.Name));
            Require(view.ModeMenu(chat.Header).Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(["ChatMode_auto", "ChatMode_review"]), "The mode menu lists the agent's modes.");
            view.OptionMenu(thought).Items.OfType<MenuItem>().First(item => item.Name == "ChatOption_thought_low").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => chat.OptionSets.Contains(("thought", "low")));
            view.OptionMenu(verbose).Items.OfType<MenuItem>().First(item => item.Name == "ChatOption_verbose_on").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => chat.OptionSets.Contains(("verbose", "true")));
            Require(true, "A pick on an option goes to chatSetOption with the option id and value.");

            chat.Push(Item(Ask())); Frame(window); Frame(window);
            var panel = view.RequestPanel;
            string Text() => string.Join("\n", panel.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            E2eWorkspace.Until(() => Text().Contains("+ one", StringComparison.Ordinal));
            Frame(window);
            var buttons = panel.GetVisualDescendants().OfType<Button>().Where(button => button.Name?.StartsWith("ChatPermOption_", StringComparison.Ordinal) == true).ToList();
            Require(view.RequestPrompt == "Allow \"Create file\"?" && buttons.Count == 4 && string.Join("|", buttons.Select(button => string.Concat(button.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text + " ")).Trim())) == "1 Yes, once|2 Yes, always|3 No|4 Never",
                "The card shows the agent's own answers, in its order.");
            Require(panel.GetVisualDescendants().OfType<PathText>().Any(shown => shown.Path == "/work/a.txt") && !Text().Contains("/work/a.txt:3", StringComparison.Ordinal) && Text().Contains("echo hi", StringComparison.Ordinal) && Text().Contains("+ one", StringComparison.Ordinal) && Text().Contains("New file", StringComparison.Ordinal) && Text().Contains("edit", StringComparison.Ordinal),
                "The card shows the kind, the file, the command and the new file's lines.");
            var warning = panel.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name?.StartsWith("ChatPermOptionWarning_", StringComparison.Ordinal) == true);
            var card = panel.GetVisualDescendants().OfType<StackPanel>().First(item => item.Name == "ChatPermission");
            Require(warning.Name == "ChatPermOptionWarning_1" && warning.Text?.EndsWith("warns: Allowing always can be risky: it may re-run", StringComparison.Ordinal) == true &&
                card.Children.IndexOf(warning) == card.Children.IndexOf(buttons[1]) + 1, "The agent's warning sits under the answer it is about, as plain text: " + warning.Text);
            Require(panel.GetVisualDescendants().OfType<Expander>().Any(fold => fold.Name == "ChatPermRaw" && !fold.IsExpanded) && !panel.GetVisualDescendants().OfType<TextBox>().Any(box => box.Name == "ChatPermReason"), "The raw input is folded, and there is no reason box ACP could not send.");
            PressKey(panel.GetVisualDescendants().OfType<StackPanel>().First(item => item.Name == "ChatPermission"), Key.D4);
            E2eWorkspace.Until(() => chat.Answers.Count == 1);
            Require(chat.Answers[0] is { Allow: false, OptionId: "never" }, "Key 4 sends the fourth option's id, and a reject kind is a denial.");

            // Two edits far apart read in place: each removed line beside what replaces it, a gap between them, long lines wrapped.
            var before = Enumerable.Range(0, 600).Select(line => $"line {line} " + string.Concat(Enumerable.Repeat("word ", 40))).ToArray();
            var after = before.Select((line, at) => at is 2 or 300 ? "changed " + at : line).ToArray();
            chat.Push(Item(Ask() with { Id = "diff", RequestId = "req-diff", Locations = ["/work/a.txt"], Diffs = [new("/work/a.txt", string.Join('\n', before), string.Join('\n', after))] }));
            List<SelectableTextBlock> Runs() => [.. panel.GetVisualDescendants().OfType<SelectableTextBlock>().Where(text => text.Name == "ChatPermDiffText")];
            E2eWorkspace.Until(() => Runs().Any(run => run.Text!.Contains("+ changed 300", StringComparison.Ordinal)));
            Frame(window); Frame(window);
            var marks = string.Concat(Runs().Select(run => run.Text![0] == ' ' && run.Text.Contains('…') ? '~' : run.Text[0]));
            Require(marks == " -+ ~ -+ ~", "Each edit shows removed then added lines in place, with the unchanged rest folded: " + marks);
            Require(Runs()[1].TextLayout.TextLines.Count > 1, "A long line wraps.");
            Require(!panel.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.Name == "ChatPermFiles"), "The file the diff names is listed once.");
            Require(panel.Bounds.Bottom <= view.Bounds.Height && panel.GetVisualDescendants().OfType<Button>().Last(button => button.Name?.StartsWith("ChatPermOption_", StringComparison.Ordinal) == true).TranslatePoint(default, view) is { } last && last.Y < view.Bounds.Height,
                "The answers stay on screen under a long diff.");
            // The first request waiting is the one shown, so each is settled before the next.
            chat.Push(Item(Ask() with { Id = "diff", RequestId = "req-diff", Decision = ChatPermissionDecision.Denied }));
            chat.Push(Item(Ask() with { Id = "huge", RequestId = "req-huge", Diffs = [new("/work/a.txt", null, string.Join('\n', before))] }));
            E2eWorkspace.Until(() => panel.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ChatPermDiffAll"));
            panel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatPermDiffAll").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window);
            Require(Runs().Any(run => run.Text!.Contains("line 599 ", StringComparison.Ordinal)), "The whole of a long diff is reachable in the card.");
            chat.Push(Item(Ask() with { Id = "huge", RequestId = "req-huge", Decision = ChatPermissionDecision.Denied }));

            // A request titled with a whole script: the question stays short and bold, the script is monospaced at normal weight inside a box that scrolls.
            var script = string.Join("\n", Enumerable.Range(0, 80).Select(line => $"print('step {line}')"));
            chat.Push(Item(Ask() with { Id = "script", RequestId = "req-script", Title = "python3 -c \"" + script + "\"", Prompt = "Allow \"python3 -c " + script + "\"?" })); Frame(window); Frame(window);
            var scrolled = panel.GetVisualDescendants().OfType<ScrollViewer>().First(box => box.Name == "ChatRequestCommand");
            var code = scrolled.GetVisualDescendants().OfType<TextBlock>().First();
            Require(view.RequestPrompt == "Allow this action?" && code.FontFamily == Ui.CodeFont && code.FontWeight == FontWeight.Normal && scrolled.Bounds.Height <= ChatPopup.CodeMaxHeight + 1 && scrolled.Bounds.Bottom <= panel.Bounds.Height + 1,
                $"A long command is monospaced at normal weight and stays inside a box of at most {ChatPopup.CodeMaxHeight}px (height {scrolled.Bounds.Height}).");
            // A tooltip for code shows a truncated preview, monospaced, with bounds.
            var tip = ChatPopup.CodeTip(script);
            var tipText = (TextBlock)tip.Content!;
            Require(tipText.FontFamily == Ui.CodeFont && tipText.FontWeight == FontWeight.Normal && tipText.Text!.Length <= ChatPopup.TipMaxChars + 1 && tipText.Text.EndsWith('\u2026') && double.IsFinite(tip.MaxHeight) && double.IsFinite(tip.MaxWidth),
                "A tooltip for a command is a bounded, monospaced preview, cut with an ellipsis.");
        }
        finally { window.Close(); }
    }

    // Copilot's header as the host builds it from the real replies: modes by URL, an Allow All select, no model.
    private static void AcpCopilot()
    {
        var agent = new ChatAgent("ACP agent", "agent", "acp-chat", "acp") { PickersWhenOffered = true };
        const string Uri = "https://agentclientprotocol.com/protocol/session-modes";
        ChatOption allowAll = new("allow_all", "Allow All", "select", "off") { Category = "permissions", Values = [new("on", "On"), new("off", "Off")] };
        var chat = new FakeChat
        {
            Header = new ChatHeader(ChatStatus.Idle)
            {
                PermissionMode = Uri + "#agent",
                PermissionModes = [new(Uri + "#agent", "Agent", "Default agent mode"), new(Uri + "#plan", "Plan", "Plan mode"), new(Uri + "#autopilot", "Autopilot", "Autonomous mode")],
                Options = [allowAll]
            }
        };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        var view = new ChatView(new ChatEnvironment(chat, agent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            bool Has(string name) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);
            Require(Has("TerminalAgentFact_permission") && ChipText(view, "TerminalAgentFact_permission").Contains("Agent", StringComparison.Ordinal), "Copilot's mode chip shows Agent.");
            Require(!Has("TerminalAgentFact_model"), "Copilot has no model chip.");
            Require(ChipText(view, "TerminalAgentFact_option_allow_all").Contains("Allow All off", StringComparison.Ordinal), "The Allow All chip reads like a switch and says off.");
            var modeItems = view.ModeMenu(chat.Header).Items.OfType<MenuItem>().ToList();
            Require(modeItems.Select(item => (string?)item.Header).SequenceEqual(["Agent", "Plan", "Autopilot"]) && modeItems[0].IsChecked, "The mode menu lists Agent, Plan and Autopilot with Agent checked.");
            modeItems[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => chat.Sets.Contains((ChatContract.SetPermissionMode.Name, Uri + "#plan")));
            Require(view.OptionMenu(allowAll).Items.OfType<MenuItem>().Select(item => (string?)item.Header).SequenceEqual(["On", "Off"]), "The Allow All menu is On and Off.");
            view.OptionMenu(allowAll).Items.OfType<MenuItem>().First(item => item.Name == "ChatOption_allow_all_on").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => chat.OptionSets.Contains(("allow_all", "on")));
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { PermissionMode = Uri + "#plan", Options = [allowAll with { Current = "on" }] })); Frame(window); Frame(window);
            Require(ChipText(view, "TerminalAgentFact_permission").Contains("Plan", StringComparison.Ordinal) && ChipText(view, "TerminalAgentFact_option_allow_all").Contains("Allow All on", StringComparison.Ordinal), "The chips follow a pushed header.");
        }
        finally { window.Close(); }
    }

    private static ChatToolItem Read(string id, long seq, ChatToolState state = ChatToolState.Done) =>
        new(id, seq, "Read", JsonSerializer.SerializeToElement(new { file_path = id + ".cs" }), state) { Summary = id + ".cs" };

    // Consecutive routine steps fold into one activity row that stays one row as it grows; thousands of them stay bounded.
    private static void Grouping()
    {
        var chat = new FakeChat();
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "look around")));
        chat.Snapshot.Add(Item(Read("r1", 2)));
        chat.Snapshot.Add(Item(Read("r2", 3)));
        chat.Snapshot.Add(Item(new ChatThinkingItem("t", 4, "hmm")));
        chat.Snapshot.Add(Item(new ChatToolItem("g", 5, "Grep", JsonSerializer.SerializeToElement(new { pattern = "x" }), ChatToolState.Running) { Summary = "x" }));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a", 6, "Found it")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 600, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var transcript = view.Transcript;
            Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u", "act:r1", "a"]), "Routine steps fold into one activity row between the messages.");
            var group = (ChatActivityItem)transcript.Row("act:r1")!.Item;
            Require(group.Steps.Count == 4 && ChatRowLayout.Breadcrumb(group.Steps) == "Read 2 files \u00B7 Searched 1 time \u00B7 Thought", "The breadcrumb says what the steps amounted to.");
            var revision = transcript.Row("act:r1")!.Revision;
            chat.Push(Item(Read("r1", 2, ChatToolState.Failed)));
            Frame(window);
            Require(transcript.Rows.Count == 3 && transcript.Row("act:r1")!.Revision > revision && ((ChatActivityItem)transcript.Row("act:r1")!.Item).Steps.Count == 4,
                "An update to a step replaces the group's row in place.");
            chat.Push(Item(Read("r3", 7)));
            chat.Push(Item(Read("r4", 8)));
            Frame(window);
            Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u", "act:r1", "a", "act:r3"]) && transcript.RowFor("r4") is { Id: "act:r3" }, "After a message a new run of steps starts a new group, and a step is found through its group.");
            transcript.Toggle("act:r1");
            Require(transcript.Row("act:r1")!.Expanded, "A group opens to its steps.");
        }
        finally { window.Close(); }

        var many = new FakeChat();
        for (var index = 0; index < 18_000; index++)
            many.Snapshot.Add(Item(index % 6 == 0 ? new ChatUserItem("u" + index, index, "ask " + index) : Read("r" + index, index)));
        var big = new ChatView(new ChatEnvironment(many, TestAgent), Workspace, Chat);
        var host = new Window { Width = 900, Height = 700, Content = big, Background = Ui.Surface };
        host.Show();
        try
        {
            Frame(host); Frame(host);
            Require(big.Transcript.Rows.Count == 6_000, $"Eighteen thousand items fold into six thousand rows (had {big.Transcript.Rows.Count}).");
            var scroller = big.List.Scroller!;
            foreach (var fraction in new[] { 0.5, 0.1 })
            {
                scroller.Offset = new Vector(0, scroller.Extent.Height * fraction);
                Frame(host); Frame(host);
                Require(big.List.RealizedRows is > 0 and < 60 && ChatRowLayout.Live < 120, $"Grouped rows stay bounded at {fraction} ({big.List.RealizedRows} rows, {ChatRowLayout.Live} layouts).");
            }
        }
        finally { host.Close(); }
    }

    // A failed chat with details offers Details beside Restart: a popup with the whole text, selectable in the code font, and Copy. Without details, no button.
    internal static void FailureDetails()
    {
        const string detail = "Step: session/load\nError: Internal error\nCode: -32603 (internal error)\nData:\n{\n  \"details\": \"ValueError: not found\"\n}";
        var failed = new ChatHeader(ChatStatus.Failed) { Error = "The agent couldn't open the earlier conversation: Internal error: ValueError: not found", ErrorDetail = detail };
        var chat = new FakeChat { Header = failed };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, failed));
        var notices = new List<string>();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent) { Notify = (_, title, text) => notices.Add(title) }, Workspace, Chat);
        var window = new Window { Width = 520, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Button? Details() => view.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "ChatErrorDetails");
            Frame(window); Frame(window);
            E2eWorkspace.Until(() => Details() is { IsEffectivelyVisible: true }, "A failure with details shows Details.");
            var banner = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatBanner");
            var line = banner.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text?.Contains("Internal error", StringComparison.Ordinal) == true);
            Require(line.Bounds.Width > 100 && line.Text!.EndsWith("ValueError: not found", StringComparison.Ordinal), "The banner keeps room for the line in a narrow pane: " + line.Bounds.Width);
            Details()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window); Frame(window);
            SelectableTextBlock? popup = null;
            E2eWorkspace.Until(() => (popup = ChatPopup.Shown.Select(flyout => flyout.Content).OfType<Control>()
                .SelectMany(content => content.GetLogicalDescendants().OfType<SelectableTextBlock>()).FirstOrDefault(text => text.Name == "ChatErrorDetailsText")) is not null, "Details opens the popup.");
            Require(popup!.Text == detail && popup.FontFamily == Ui.CodeFont, "The popup shows the details whole in the code font.");
            ChatPopup.CloseAll();
            chat.Push(new ChatHeaderPush(Workspace, Chat, failed with { ErrorDetail = null }));
            Frame(window); Frame(window);
            Require(!Details()!.IsEffectivelyVisible, "A failure without details shows no Details button.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Idle)));
            Frame(window); Frame(window);
            Require(!Details()!.IsEffectivelyVisible, "A chat that runs shows no Details button.");
        }
        finally { window.Close(); }
    }

    // A failed start that needs a runtime while Runtimes is off offers Turn it on: the click downloads with Cancel, then the agent starts again; a failure keeps the button.
    private static void RuntimeOffer()
    {
        var failed = new ChatHeader(ChatStatus.Failed) { Error = "Bun is not installed and Runtimes is off.", RuntimeOffer = new("bun", "Bun") };
        var chat = new FakeChat { Header = failed };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, failed));
        var asked = new List<string>();
        var notices = new List<string>();
        string answer = "offline";
        var gate = new TaskCompletionSource();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent)
        {
            TurnOnRuntime = async (kind, token) => { asked.Add(kind); await gate.Task.WaitAsync(token); return answer; },
            Notify = (_, title, text) => notices.Add(title + " " + text)
        }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Button? Turn() => view.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "ChatTurnOnRuntime");
            Frame(window); Frame(window);
            E2eWorkspace.Until(() => Turn() is { IsEffectivelyVisible: true }, "A failed start that needs Bun shows Turn it on.");
            Turn()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => asked.Count == 1 && view.GetVisualDescendants().OfType<StackPanel>().Any(panel => panel.Name == "DownloadStrip"), "Turn it on shows the download with Cancel.");
            Require(asked[0] == "bun" && !Turn()!.IsEffectivelyVisible, "Turn it on asks for Bun and hides itself while it works.");
            gate.SetResult();
            E2eWorkspace.Until(() => notices.Count == 1 && Turn() is { IsEffectivelyVisible: true }, "A failed download says so and keeps Turn it on.");
            Require(notices[0].Contains("offline", StringComparison.Ordinal), "The failure names the reason.");
            answer = "";
            chat.Header = new ChatHeader(ChatStatus.Idle);
            var opens = chat.Calls.Count(call => call == ChatContract.Open.Name);
            Turn()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => chat.Calls.Count(call => call == ChatContract.Open.Name) == opens + 1, "A finished download starts the agent again.");
        }
        finally { window.Close(); }

        var plain = new FakeChat { Header = failed };
        plain.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, failed));
        var without = new ChatView(new ChatEnvironment(plain, TestAgent), Workspace, Chat);
        var other = new Window { Width = 900, Height = 500, Content = without, Background = Ui.Surface };
        other.Show();
        try
        {
            Frame(other); Frame(other);
            Require(!without.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ChatTurnOnRuntime" && button.IsEffectivelyVisible), "Where the host cannot turn the plugin on there is no button.");
        }
        finally { other.Close(); }
    }

    // Before Claude Code reports, the chips read one muted word each; a host without the chat handler says so plainly.
    private static void Placeholders()
    {
        var starting = new FakeChat { Header = new ChatHeader(ChatStatus.Starting) };
        starting.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, starting.Header));
        var view = new ChatView(new ChatEnvironment(starting, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Require(ChipText(view, "TerminalAgentFact_model").Trim() == "model effort" &&
                ChipText(view, "TerminalAgentFact_permission").Trim() == "permissions", "Before the header arrives each chip holds a single placeholder word.");
            starting.Push(new ChatHeaderPush(Workspace, Chat, new ChatHeader(ChatStatus.Idle)));
            Frame(window); Frame(window);
            Require(ChipText(view, "TerminalAgentFact_model").Trim() == "model",
                "An idle chat with no reported model or effort says the CLI's default applies.");
        }
        finally { window.Close(); }

        var missing = new FakeChat { OpenFailure = new PluginCallException(PluginCallError.Unknown, "Plugin claude-code registered no handler for plugin.claude-code.chatOpen") };
        var broken = new ChatView(new ChatEnvironment(missing, TestAgent), Workspace, Chat);
        var host = new Window { Width = 900, Height = 500, Content = broken, Background = Ui.Surface };
        host.Show();
        try
        {
            Frame(host); Frame(host);
            string Banner() => string.Join(" ", broken.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatBanner").GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            E2eWorkspace.Until(() => Banner().Contains("chat mode", StringComparison.Ordinal));
            Require(Banner().Contains("does not provide Claude Code chat mode", StringComparison.Ordinal) && !Banner().Contains("registered no handler", StringComparison.Ordinal),
                "A host without the chat handler gets a plain message, not the wire error.");
        }
        finally { host.Close(); }
    }

    private static void Behaviour()
    {
        var chat = new FakeChat
        {
            Header = new ChatHeader(ChatStatus.Idle)
            {
                Model = "opus",
                Effort = "high",
                PermissionMode = "default",
                Cwd = "/work/project",
                Models = [new("opus", "Opus"), new("sonnet", "Sonnet")],
                Commands = [new("compact", "Compact the conversation") { ArgumentHint = "[focus]" }, new("review", "Review a PR"), new("security-review", "Security review")]
            }
        };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
        chat.Snapshot.Add(Item(new ChatUserItem("u1", 1, "Hello") { Uuid = "m1" }));
        chat.Snapshot.Add(Item(new ChatToolItem("task", 2, "Task", JsonSerializer.SerializeToElement(new { description = "Explore" }), ChatToolState.Running) { Summary = "Explore" }));
        chat.Snapshot.Add(Item(new ChatToolItem("c1", 3, "Read", JsonSerializer.SerializeToElement(new { file_path = "a.cs" }), ChatToolState.Done) { Summary = "a.cs", Output = "x", ParentId = "task" }));
        chat.Snapshot.Add(Item(new ChatToolItem("c2", 4, "Grep", JsonSerializer.SerializeToElement(new { pattern = "x" }), ChatToolState.Running) { Summary = "x", ParentId = "task" }));
        chat.Snapshot.Add(Item(new ChatPermissionItem("perm", 5, "req-1", "Bash", JsonSerializer.SerializeToElement(new { command = "rm -rf build" })) { Suggestions = JsonSerializer.SerializeToElement(new[] { "Bash(rm:*)" }) }));
        var diffs = new List<ChatDiffRequest>();
        var composerPreference = new MemoryPreference();
        var opened = new List<(string Path, int Line)>();
        var fileNotes = new List<string>();
        ChatSelection? selected = new("src/Alpha.cs", 3, 5, true);
        var view = new ChatView(new ChatEnvironment(chat, TestAgent)
        {
            OpenDiff = request => { diffs.Add(request); return Task.CompletedTask; },
            ReadFile = path => Task.FromResult("kept\nold body\n"),
            ActiveSelection = () => selected,
            ComposerPreference = composerPreference,
            OpenFileAt = (path, line, _) => { opened.Add((path, line)); return Task.CompletedTask; },
            Notify = (_, title, text) => fileNotes.Add(title + ": " + text)
        }, Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var transcript = view.Transcript;
            Require(chat.Calls.Contains(ChatContract.Open.Name), "Mounting opens the chat, which is also how a restored tab revives its session.");
            Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u1", "task", "perm"]) && transcript.Item("c1")!.ParentId == "task",
                "Subagent traffic is kept but not drawn in the main list: the Agent card is its only trace there.");
            chat.Push(Item(new ChatToolItem("c3", 6, "Edit", JsonSerializer.SerializeToElement(new { file_path = "b.cs" }), ChatToolState.Running) { ParentId = "task" }));
            Frame(window);
            Require(transcript.Rows.Select(row => row.Id).SequenceEqual(["u1", "task", "perm"]) && transcript.Children("task").Count == 3, "A new child joins the thread, not the list.");
            chat.Push(Item(new ChatResultItem("res", 70, false) { CostUsd = 0.5 }));
            Frame(window);
            Require(transcript.Item("res") is null && transcript.Rows.Count == 3, "A result is never a row.");

            // A permission round trip: the answer comes back as the pushed item, which folds the card to its decision.
            _ = view.Answer((ChatPermissionItem)transcript.Item("perm")!, ChatHitKind.Always);
            E2eWorkspace.Until(() => transcript.Item("perm") is ChatPermissionItem { Decision: ChatPermissionDecision.Allowed });
            Require(chat.Calls.Contains(ChatContract.Answer.Name), "Answering calls the host.");

            // Diffs open in tereditor's own view from the tool input, with paths under the chat's directory made workspace-relative.
            view.Activate(transcript.Row("perm")!, ChatHitKind.OpenDiff);
            chat.Push(Item(new ChatToolItem("edit", 7, "Edit", JsonSerializer.SerializeToElement(new { file_path = "/work/project/src/B.cs", old_string = "a", new_string = "b" }), ChatToolState.Done) { FilePath = "/work/project/src/B.cs" }));
            Frame(window);
            view.Activate(transcript.Row("edit")!, ChatHitKind.OpenDiff);
            Require(diffs.Select(request => request.Path).SequenceEqual(["", "src/B.cs"]) && diffs[1].Propose is null,
                "A finished edit card opens tereditor's diff of the file's changes, relative to the workspace.");
            chat.Push(Item(new ChatPermissionItem("perm2", 8, "req-2", "Edit", JsonSerializer.SerializeToElement(new { file_path = "/work/project/src/C.cs", old_string = "a", new_string = "b" }))));
            Frame(window);
            view.Activate(transcript.Row("perm2")!, ChatHitKind.OpenDiff);
            Require(diffs[2].Path == "src/C.cs" && diffs[2].Propose?.Invoke("x a y") == "x b y",
                "A pending edit's card opens a diff of the file against the proposed text, which works for an unmodified file.");
            var write = ChatView.Proposal("Write", JsonSerializer.SerializeToElement(new { file_path = "w.cs", content = "new" }));
            var multi = ChatView.Proposal("MultiEdit", JsonSerializer.SerializeToElement(new { file_path = "m.cs", edits = new[] { new { old_string = "a", new_string = "b" }, new { old_string = "b", new_string = "c" } } }));
            Require(write?.Invoke("old") == "new" && multi?.Invoke("a") == "c", "Write and MultiEdit propose the whole file from their input.");

            List<string> Shown() => [.. view.RequestPanel.GetVisualDescendants().OfType<SelectableTextBlock>().Where(text => text.Name == "ChatPermDiffText").Select(text => text.Text!)];
            E2eWorkspace.Until(() => Shown().SequenceEqual(["- a", "+ b"]));
            chat.Push(Item(new ChatPermissionItem("perm2", 8, "req-2", "Edit", JsonSerializer.SerializeToElement(new { })) { Decision = ChatPermissionDecision.Denied }));
            Frame(window);
            chat.Push(Item(new ChatPermissionItem("perm2", 8, "req-2w", "Write", JsonSerializer.SerializeToElement(new { file_path = "/work/project/src/C.cs", content = "kept\nnew body\n" }))));
            E2eWorkspace.Until(() => Shown().Contains("- old body") && Shown().Contains("+ new body"));
            Require(Shown().Contains("  kept"), "A Write over a file shows what it replaces, not the whole file as new.");
            chat.Push(Item(new ChatPermissionItem("perm2", 8, "req-2", "Edit", JsonSerializer.SerializeToElement(new { file_path = "/work/project/src/C.cs", old_string = "a", new_string = "b" }))));
            Frame(window);

            // The pending edit is answered; the next request is a Bash command whose text can be changed in the panel before it is allowed.
            Await(view.Answer((ChatPermissionItem)transcript.Item("perm2")!, ChatHitKind.Deny));
            E2eWorkspace.Until(() => transcript.Item("perm2") is ChatPermissionItem { Decision: ChatPermissionDecision.Denied });
            chat.Push(Item(Sample2()));
            Frame(window);
            var bashBox = view.RequestPanel.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ChatPermCommand");
            Require(view.RequestPanel.IsVisible && bashBox.Text == "ls" && view.RequestPrompt == "Do you want to proceed with Bash?", "A Bash request shows its command in an editable box above the composer.");
            bashBox.Text = "ls -la";
            Press(view, "ChatPermYes");
            E2eWorkspace.Until(() => chat.Answers.Count > 0 && chat.Answers.Last() is { Allow: true, UpdatedInput: { } updated } && updated.GetProperty("command").GetString() == "ls -la");
            E2eWorkspace.Until(() => transcript.Item("perm3") is ChatPermissionItem { Decision: ChatPermissionDecision.Allowed });

            // The IDE-context chip is an explicit toggle: the active file and selection lead the next prompt once.
            Require(view.WithEditorContext("fix this") == "@src/Alpha.cs#L3-5 fix this" && view.WithEditorContext("again") == "again",
                "With the toggle on the prompt carries the selection as an @path#Lstart-end mention, once.");
            selected = new("src/Alpha.cs", 1, 1, false);
            Require(view.WithEditorContext("next") == "@src/Alpha.cs next", "Without a selection the open file is mentioned.");

            // A proposed plan is a panel of its own: the plan is read there and approved with the mode to continue in, or sent back with feedback.
            chat.Push(Item(new ChatPermissionItem("plan", 20, "req-plan", "ExitPlanMode", JsonSerializer.SerializeToElement(new { plan = "## Plan\n\n- first step\n- second step" }))));
            Frame(window);
            Require(view.RequestPrompt == "Accept this plan?" && view.RequestPanel.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("first step", StringComparison.Ordinal) == true) &&
                view.RequestPanel.GetVisualDescendants().OfType<Button>().Select(button => button.Name).Contains("ChatPermManual"), "A plan request shows the plan and its three answers.");
            Press(view, "ChatPermManual");
            E2eWorkspace.Until(() => chat.Answers.Last() is { Allow: true, PlanMode: "default" });
            E2eWorkspace.Until(() => transcript.Item("plan") is ChatPermissionItem { Decision: ChatPermissionDecision.Allowed });

            // Selecting text of a plan and commenting sends the quote with the comment.
            chat.Push(Item(new ChatPermissionItem("plan2", 22, "req-plan2", "ExitPlanMode", JsonSerializer.SerializeToElement(new { plan = "## Plan\n\n- first step\n- second step" }))));
            Frame(window);
            var planBody = view.RequestPanel.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Name == "ChatPlanBody");
            planBody.SelectionStart = planBody.Text!.IndexOf("second", StringComparison.Ordinal);
            planBody.SelectionEnd = planBody.SelectionStart + "second step".Length;
            view.RequestPanel.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "ChatPermReason").Text = "Split this step";
            Press(view, "ChatPlanComment");
            Press(view, "ChatPermNo");
            E2eWorkspace.Until(() => chat.Answers.Last() is { Allow: false, PlanComments: [{ Quote: "second step", Comment: "Split this step" }] });

            // A subagent's thread opens in a dialog and follows the live transcript.
            view.ShowThread("task");
            Frame(window);
            Require(view.ThreadTranscript is { } thread && thread.Rows.Select(row => row.Id).SequenceEqual(["act:c1", "c3"]) && Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Any(owned => Equals(owned.Tag, "ChatSubagentThread")),
                "The subagent dialog lists the thread's own items at the top level, its reads and searches grouped.");
            chat.Push(Item(new ChatToolItem("c4", 21, "Glob", JsonSerializer.SerializeToElement(new { pattern = "*" }), ChatToolState.Running) { ParentId = "task" }));
            Frame(window);
            Require(view.ThreadTranscript!.Rows.Count == 3, "The dialog follows the thread while it is open.");
            foreach (var owned in Tereditor.Plugins.UI.Kit.DialogWindow.On(window).ToArray()) owned.Dismiss();

            // A clipped output opens in full in a dialog; one the wire cut is fetched first.
            chat.Push(Item(new ChatToolItem("long", 23, "Bash", JsonSerializer.SerializeToElement(new { command = "big" }), ChatToolState.Done) { Output = new string('o', 400), OutputTruncated = true }));
            Frame(window);
            view.Activate(transcript.Row("long")!, ChatHitKind.OpenText, "out");
            E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Any(owned => Equals(owned.Tag, "ChatToolText")));
            Require(Tereditor.Plugins.UI.Kit.DialogWindow.On(window).First(owned => Equals(owned.Tag, "ChatToolText")).GetVisualDescendants().OfType<TextBox>().Any(box => box.Name == "ChatToolFullText" && box.Text == "full output"), "The full output opens in a dialog after it is fetched.");
            foreach (var owned in Tereditor.Plugins.UI.Kit.DialogWindow.On(window).ToArray()) owned.Dismiss();

            // The model chip changes only once the header confirms it.
            chat.ModelGate = new TaskCompletionSource<ChatHeader>();
            _ = view.SetModel("sonnet");
            E2eWorkspace.Until(() => ChipText(view, "TerminalAgentFact_model").Contains('…'));
            Require(!ChipText(view, "ChatChips").Contains('\u2192'), "A change under way shows no arrow on any chip: " + ChipText(view, "ChatChips"));
            Require(ChipText(view, "TerminalAgentFact_model").Contains("Opus") && !ChipText(view, "TerminalAgentFact_model").StartsWith("Sonnet", StringComparison.Ordinal),
                "A pick is shown as pending while the old model stays.");
            chat.ModelGate.SetResult(chat.Header with { Model = "sonnet" });
            E2eWorkspace.Until(() => ChipText(view, "TerminalAgentFact_model").StartsWith("Sonnet", StringComparison.Ordinal));

            // The model, effort and mode sit in the footer under the box; the folder, IDE switch and attach are chips beside them.
            var chipsTop = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatChips").TranslatePoint(new Point(0, 0), view)!.Value.Y;
            var listBottom = view.List.TranslatePoint(new Point(0, view.List.Bounds.Height), view)!.Value.Y;
            var shell = view.GetVisualDescendants().OfType<Control>().First(control => control.Name == "ChatComposerShell");
            var shellBottom = shell.TranslatePoint(new Point(0, shell.Bounds.Height), view)!.Value.Y;
            Require(chipsTop >= listBottom && shell.Bounds.Height > 0 && chipsTop >= shellBottom - 0.5 && !view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatFacts"),
                "The pickers sit in a footer row below the box and the list; there is no separate chip line.");
            var plusMenu = view.BuildPlusMenu().Items.OfType<MenuItem>().Select(item => item.Name).ToHashSet();
            Require(plusMenu.IsSupersetOf(["ChatSkills", "ChatCommandMenu"]) && !plusMenu.Contains("TerminalAttachFile") && ChipText(view, "ChatChips").Contains("IDE context") && view.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "TerminalAttachFile") && view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatPlus") &&
                view.BuildPlusMenu().Items.OfType<MenuItem>().Any(item => item.Name == "ChatHistory") && !view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatHistory"),
                "The \"+\" popup carries Skills, the command menu, Search history and the MCP servers; attach and the IDE switch are footer chips; the prompt box has no search button.");
            var historyRow = view.BuildPlusMenu().Items.OfType<MenuItem>().First(item => item.Name == "ChatHistory");
            Require(!view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatHistoryOverlay" && control.IsVisible), "History is closed before the row runs.");
            historyRow.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            E2eWorkspace.Until(() => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "ChatHistoryOverlay" && control.IsVisible));
            Require(true, "The Search history row opens the history search.");

            // The model button's menu lists a flagship per family, then Effort and More models.
            var menuModels = new ChatModel[] { new("o1", "Opus 5.5") { Family = "opus" }, new("o0", "Opus 4.8") { Family = "opus" }, new("s1", "Sonnet 5.5") { Family = "sonnet" } };
            var modelMenu = view.ModelMenu(chat.Header with { Models = menuModels }, view);
            Require(modelMenu.Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(["ChatModel_o1", "ChatModel_s1", "ChatModelEffort", "ChatModelMore"]), "The model menu lists one flagship per family plus Effort and More models.");

            // History search finds text across the transcript and scrolls to it.
            var found = ChatView.Search(transcript.AllItems().OrderBy(item => item.Seq).ToArray(), "hello", CancellationToken.None);
            Require(found.Count == 1 && found[0].Id == "u1", "History search matches the transcript's text, newest first.");

            // The history search is an overlay of its own: prompts first, messages and a preview once zoomed, Esc closes.
            ChatItem[] talk = [new ChatUserItem("p1", 1, "find me"), new ChatAssistantItem("m1", 2, "I will find you")];
            Require(ChatView.Search(talk, "find", CancellationToken.None, false).Select(hit => hit.Id).SequenceEqual(["p1"]) &&
                ChatView.Search(talk, "find", CancellationToken.None, true).Select(hit => hit.Id).SequenceEqual(["p1", "m1"]), "The compact stage lists prompts; zoomed adds messages, prompts first.");
            view.OpenHistory();
            Frame(window);
            var overlay = view.GetVisualDescendants().OfType<Border>().First(border => border.Name == "ChatHistoryOverlay");
            Require(view.HistoryOpen && overlay.IsVisible && overlay.Bounds.Width >= view.Bounds.Width - 1 && overlay.Bounds.Height >= view.Bounds.Height - 1, "History opens as a full overlay over the conversation.");
            view.HistoryQuery!.Text = "hello";
            E2eWorkspace.Until(() => view.HistoryResults!.ItemCount == 1);
            view.HistoryQuery.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            Require(view.HistoryZoomed, "Tab zooms the history to messages and a preview.");
            view.HistoryQuery.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Require(!view.HistoryOpen, "Escape closes the history overlay.");

            // Slash and @ menus.
            view.Input.Focus();
            view.Input.Text = "/"; view.Input.CaretIndex = 1;
            E2eWorkspace.Until(() => view.MenuOpen);
            var slash = view.Menu.Items.Cast<object>().Select(item => item.ToString()!).ToList();
            var sectionsShown = slash.Where(line => ChatView.SlashSections.Contains(line)).ToList();
            Require(sectionsShown.SequenceEqual(["Context", "Model", "Slash Commands", "Support"]) && slash.Count(line => line.StartsWith('/')) == 3 && slash.Any(line => line.StartsWith("Attach file\u2026", StringComparison.Ordinal)),
                "A slash lists every command, skill and plugin command under the extension's sections, in its order, after the built-in actions tereditor can do: " + string.Join(" | ", slash));
            view.Input.Text = "/rev"; view.Input.CaretIndex = 4;
            E2eWorkspace.Until(() => view.Menu.ItemCount == 3);
            Require(view.Menu.SelectedIndex == 1, "The selection starts on the first command, not on a section title.");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            E2eWorkspace.Until(() => view.Input.Text!.StartsWith("/review ", StringComparison.Ordinal));
            view.Input.Text = "see @alp"; view.Input.CaretIndex = 8;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 1);
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            E2eWorkspace.Until(() => view.Input.Text == "see @src/Alpha.cs ");

            // Path completion: any host directory, directories first with a slash; choosing one opens its next level.
            chat.Directories["/tmp-fixture/"] = [new("sub", true), new("my dir", true), new("a.txt", false), new("b c.txt", false)];
            chat.Directories["/tmp-fixture/sub/"] = [new("deep.md", false)];
            chat.Directories["~/"] = [new("Downloads", true)];
            view.Input.Text = "@/tmp-fixture/"; view.Input.CaretIndex = view.Input.Text.Length;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 4);
            Require(view.Menu.Items.Cast<object>().Select(item => item.ToString()!).SequenceEqual(["@/tmp-fixture/sub/", "@/tmp-fixture/my dir/", "@/tmp-fixture/a.txt", "@/tmp-fixture/b c.txt"]), "A path after @ lists that directory's entries, directories first with a trailing slash.");
            // The popup sizes to its rows: every row is a full row high and the frame holds them all, after the list grew and after it shrank.
            void RequireFullRows(int count, string when)
            {
                Frame(window); Frame(window);
                var shown = view.Menu.GetVisualDescendants().OfType<ListBoxItem>().ToList();
                Require(shown.Count == count && shown.All(row => row.Bounds.Height >= ChatPopup.RowHeight - 0.5), $"{when}: {count} rows, each a full row high ({string.Join(", ", shown.Select(row => row.Bounds.Height.ToString("0")))}).");
                Require(view.MenuFrame.Bounds.Height >= count * ChatPopup.RowHeight, $"{when}: the frame holds every row ({view.MenuFrame.Bounds.Height:0}).");
            }
            RequireFullRows(4, "Path menu");
            Require((view.MenuPopup.PlacementConstraintAdjustment & (Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.ResizeX | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.ResizeY)) == 0, "The menu popup is never resized by the positioner, so it keeps its rows' height.");
            view.Input.Text = "@/tmp-fixture/S"; view.Input.CaretIndex = view.Input.Text.Length;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 1);
            RequireFullRows(1, "Narrowed path menu");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            E2eWorkspace.Until(() => view.Input.Text == "@/tmp-fixture/sub/" && view.MenuOpen && view.Menu.ItemCount == 1 && view.Menu.Items.Cast<object>().Single().ToString() == "@/tmp-fixture/sub/deep.md");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            E2eWorkspace.Until(() => view.Input.Text == "@/tmp-fixture/sub/deep.md " && !view.MenuOpen);
            view.Input.Text = "@/tmp-fixture/b"; view.Input.CaretIndex = view.Input.Text.Length;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 1);
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            E2eWorkspace.Until(() => view.Input.Text == "@\"/tmp-fixture/b c.txt\" ");
            view.Input.Text = "@~/"; view.Input.CaretIndex = 3;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.Items.Cast<object>().Single().ToString() == "@~/Downloads/");
            Require(chat.PathCalls.Contains("~/"), "A home path goes to the host as typed; the host expands it.");
            view.Input.Text = "@/nowhere/"; view.Input.CaretIndex = view.Input.Text.Length;
            E2eWorkspace.Until(() => chat.PathCalls.Contains("/nowhere/"));
            Frame(window);
            Require(!view.MenuOpen, "A missing directory shows no menu.");
            var before = chat.PathCalls.Count;
            view.Input.Text = "@alp"; view.Input.CaretIndex = 4;
            E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 1);
            Require(chat.PathCalls.Count == before, "A plain query keeps the workspace search and never lists a directory.");
            view.Input.Text = "";

            // Bash mode: a leading "!" in an empty box is the mode; Enter runs the command (never a send), Up recalls it, Esc and Backspace on nothing leave.
            Require(!chat.Header.CanRunShell, "A host that does not offer bash mode leaves a typed ! alone.");
            view.Input.Text = "!ls";
            Frame(window);
            Require(!view.BashMode && view.Input.Text == "!ls", "Without host support a leading ! is plain text.");
            view.Input.Text = "";
            Frame(window);
            chat.Header = chat.Header with { CanRunShell = true };
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header));
            Frame(window);
            view.Input.Text = "!";
            E2eWorkspace.Until(() => view.BashMode && view.Input.Text == "");
            Require(Equals(view.Input.FontFamily, Ui.CodeFont) && Equals(view.ShellMark.FontFamily, Ui.CodeFont), "Shell mode sets the input and its mark in the code font.");
            Require(view.BashMode && view.Input.Text == "" && view.ShellMark.IsVisible && view.Input.PlaceholderText == "Run a shell command", $"A ! typed first turns the box into a shell prompt and is not part of the command ({view.BashMode}, '{view.Input.Text}', {view.ShellMark.IsVisible}, '{view.Input.PlaceholderText}', {view.Transcript.Header?.CanRunShell}).");
            view.Input.Text = "/usr/bin/env @x"; view.Input.CaretIndex = view.Input.Text.Length;
            Frame(window); Frame(window);
            Require(!view.MenuOpen, "A shell command opens no slash or file menu.");
            view.Input.Text = "echo hi";
            var sendsBefore = chat.Sends.Count;
            Await(view.Submit());
            E2eWorkspace.Until(() => !view.BashMode && view.Input.Text == "");
            Require(!Equals(view.Input.FontFamily, Ui.CodeFont), "Leaving shell mode restores the normal font.");
            Require(chat.Calls.Contains(ChatContract.RunShell.Name) && chat.Sends.Count == sendsBefore && !view.BashMode && view.Input.Text == "" && !view.ShellMark.IsVisible,
                "Enter in bash mode runs the command instead of sending it, and the box goes back to messages.");
            view.Input.Text = "!";
            E2eWorkspace.Until(() => view.BashMode && view.Input.Text == "");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
            Require(view.BashMode && view.Input.Text == "echo hi", "Up in bash mode recalls the commands that were run.");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Require(view.BashMode && view.Input.Text == "", "Esc while browsing the commands restores the box first and stays in bash mode.");
            view.Input.Text = "echo hi";
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Require(!view.BashMode && view.Input.Text == "echo hi" && view.Input.PlaceholderText == view.Placeholder(), "Esc leaves bash mode and keeps the text as a message.");
            view.Input.Text = "";
            Frame(window);
            view.Input.Text = "!";
            E2eWorkspace.Until(() => view.BashMode && view.Input.Text == "");
            view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Back });
            Require(!view.BashMode, "Backspace on an empty shell prompt leaves bash mode.");
            // The card: the command and how it ended; while it runs it has Stop, which asks the host to end it.
            var shellCard = new ChatNoticeItem("b1", 70, ChatNoticeLevel.Info, "Terminal command output") { Category = ChatNoticeKinds.BashOutput, Command = "sleep 9", Running = true, Sections = [new("Output", "started")] };
            using (var running = ChatRowLayout.Build(new ChatRow(shellCard, 0, 1, false, null), 700, false))
                Require(running.OwnHits.Any(hit => hit.Kind == ChatHitKind.StopShell), "A running command's card offers Stop.");
            using (var ended = ChatRowLayout.Build(new ChatRow(shellCard with { Running = false, Sections = [new("Output", "started"), new("Exit code", "stopped")] }, 0, 1, false, null), 700, false))
                Require(!ended.OwnHits.Any(hit => hit.Kind == ChatHitKind.StopShell), "A finished command's card has no Stop.");
            view.Activate(new ChatRow(shellCard, 0, 1, false, null), ChatHitKind.StopShell);
            E2eWorkspace.Until(() => chat.Calls.Contains(ChatContract.StopShell.Name));
            // A /btw side answer: its own card with the question and Dismiss, while it is answered and after; Dismiss asks the host to drop it.
            var side = new ChatNoticeItem("s:1", 71, ChatNoticeLevel.Info, "") { Category = ChatNoticeKinds.SideAnswer, Label = "how many languages?", Running = true };
            Require(!ChatRowLayout.IsEmpty(side), "A side question being answered still shows its card.");
            using (var asking = ChatRowLayout.Build(new ChatRow(side, 0, 1, false, null), 700, false))
                Require(asking.OwnHits.Any(hit => hit.Kind == ChatHitKind.DismissSide) && asking.Parts().Any(part => part.Text.Contains("/btw how many languages?", StringComparison.Ordinal)),
                    "A side question's card shows the question and offers Dismiss while it is answered.");
            using (var answeredCard = ChatRowLayout.Build(new ChatRow(side with { Running = false, Text = "Three." }, 0, 1, false, null), 700, false))
                Require(answeredCard.OwnHits.Any(hit => hit.Kind == ChatHitKind.DismissSide), "An answered side question keeps Dismiss.");
            view.Activate(new ChatRow(side, 0, 1, false, null), ChatHitKind.DismissSide);
            E2eWorkspace.Until(() => chat.Calls.Contains(ChatContract.DismissSide.Name));
            view.Input.Text = "";
            // The /mcp card: each server's name and state, what went wrong, and its buttons, all inside the row at any width.
            var servers = new ChatNoticeItem("mcp:1", 72, ChatNoticeLevel.Info, "")
            {
                Category = ChatNoticeKinds.Servers,
                Label = "MCP servers",
                Servers = [new("a-server-with-a-really-long-name-that-has-no-room", "Waiting for your browser", ChatServerTone.Warning) { Requests = [new("Cancel sign-in", "r0")] },
                    new("sentry", "Needs sign-in", ChatServerTone.Warning) { Message = "The sign-in was not finished. Try again.", Requests = [new("Sign in…", "r1"), new("Reconnect", "r2"), new("Turn off", "r3")] }]
            };
            Require(!ChatRowLayout.IsEmpty(servers) && !ChatRowLayout.IsEmpty(servers with { Label = "" }), "A servers card without text still shows.");
            foreach (var width in new[] { 700.0, 220 })
                using (var card = ChatRowLayout.Build(new ChatRow(servers, 0, 1, false, null), width, false))
                {
                    var buttons = card.OwnHits.Where(hit => hit.Kind == ChatHitKind.NoticeRequest).ToArray();
                    Require(buttons.Select(hit => hit.Arg).SequenceEqual(["r0", "r1", "r2", "r3"]) && buttons.All(hit => hit.Bounds.Left >= 0 && hit.Bounds.Right <= width && hit.Bounds.Bottom <= card.Height), $"At {width}px every server's buttons are inside the row.");
                    Require(!buttons.SelectMany((hit, at) => buttons.Skip(at + 1).Select(other => hit.Bounds.Intersects(other.Bounds))).Any(overlap => overlap), $"At {width}px no two buttons overlap.");
                    var said = string.Join("\n", card.Parts().Select(part => part.Text));
                    Require(new[] { "MCP servers", "sentry", "Needs sign-in", "Waiting for your browser", "The sign-in was not finished. Try again." }.All(text => said.Contains(text, StringComparison.Ordinal)), "The card says each server's state and what went wrong: " + said);
                }

            // Sending clears the draft; with the turn running the same button interrupts.
            view.Input.Text = "do it";
            Await(view.Submit());
            Require(chat.Calls.Contains(ChatContract.Send.Name) && view.Input.Text == "", "Sending clears the composer.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Status = ChatStatus.Running }));
            Frame(window);
            Await(view.Submit());
            Require(chat.Calls.Contains(ChatContract.Interrupt.Name), "An empty composer while running interrupts.");
            // File references in replies open the editor at their line; only paths inside the chat's directory are followed.
            Require(Markdown.FileTarget("src/A.cs:12:3") == ("src/A.cs", 12, 3) && Markdown.FileTarget("a/b.cs#L7") == ("a/b.cs", 7, 0) && Markdown.FileTarget("../x.cs") is null &&
                Markdown.FileTarget("https://x.y/a.cs") is null && Markdown.FileTarget("//h/a.cs") is null && Markdown.FileTarget("%2e%2e/x.cs") is null && Markdown.FileTarget("plain words") is null,
                "A file reference reads path, line and column and refuses anything that leaves the worktree.");
            var (_, _, inlineLinks) = Markdown.Inline("see `src/A.cs:9` and [there](b/c.cs:2) or [web](https://x.y)", Ui.TextBrush, Ui.Accent, 14);
            Require(inlineLinks.Select(link => link.Url).SequenceEqual(["file:src/A.cs:9", "file:b/c.cs:2", "https://x.y"]), "Code spans and links naming files become file chips next to web links.");
            Await(view.OpenFileLink("src/Alpha.cs:12")); Await(view.OpenFileLink("/work/project/src/B.cs:3")); Await(view.OpenFileLink("/etc/passwd.txt")); Await(view.OpenFileLink("../up.cs"));
            Require(opened.SequenceEqual([("src/Alpha.cs", 12)]), "A reference opens relative to the chat's directory, and an outside path does not open.");
            Require(fileNotes.Count == 3 && fileNotes.All(note => note.StartsWith("File not found in this workspace", StringComparison.Ordinal)), "A file the workspace lacks says so instead of failing in the editor.");
            fileNotes.Clear();
            // Only files that exist become links: the chat's own directory wins, the workspace is the fallback, and a name found nowhere stays code.
            chat.RootFiles = new() { ["/work/project"] = ["src/B.cs", "presentation/notes.md"], [Workspace] = ["only-in-project.md", "presentation/notes.md"] };
            const string Mention = "see `presentation/notes.md:4` and `nowhere/x.md` and `only-in-project.md` and `file:///work/project/src/B.cs:3` and [b](/work/project/src/B.cs)";
            Require(Markdown.Inline(Mention, Ui.TextBrush, Ui.Accent, 14, view.KnownFile).Links.Count == 0, "A reference is plain text until the background check answers.");
            var checkedLinks = new List<string>();
            E2eWorkspace.Until(() => { Frame(window); checkedLinks = [.. Markdown.Inline(Mention, Ui.TextBrush, Ui.Accent, 14, view.KnownFile).Links.Select(link => link.Url)]; return checkedLinks.Count >= 4; });
            Require(checkedLinks.SequenceEqual(["file:presentation/notes.md:4", "file:only-in-project.md", "file:file:///work/project/src/B.cs:3", "file:/work/project/src/B.cs"]),
                $"Existing files link, a missing one stays plain, and file:// and absolute paths inside the chat's directory work: {string.Join(" | ", checkedLinks)}");
            opened.Clear();
            Await(view.OpenFileLink("presentation/notes.md:4")); Await(view.OpenFileLink("only-in-project.md")); Await(view.OpenFileLink("file:///work/project/src/B.cs:3"));
            Require(opened.SequenceEqual([("presentation/notes.md", 4), ("only-in-project.md", 0), ("src/B.cs", 3)]), "Links open the file where it was found, at its line.");
            Require(view.CopiedLink("file:presentation/notes.md:4") == "/work/project/presentation/notes.md:4" && view.CopiedLink("file:only-in-project.md") == "only-in-project.md" &&
                view.CopiedLink("file:nowhere/x.md") == "nowhere/x.md" && view.CopiedLink("https://x.y/a") == "https://x.y/a",
                "Copy link copies the file a link opens: workspace-relative, absolute in the chat's directory, with its line; a reference not looked up and a web link as written.");
            chat.RootFiles = new() { ["/work/project"] = [], [Workspace] = [] };
            Await(view.OpenFileLink("presentation/notes.md:4"));
            Require(opened.Count == 3 && fileNotes.SequenceEqual(["File not found in this workspace: presentation/notes.md"]) && !view.KnownFile("presentation/notes.md:4"), "A file that vanished says so on click and stops being a link.");
            chat.RootFiles = null;
            Await(view.OpenFileLink("Alpha.cs:4"));
            Require(opened.Last() == ("src/Alpha.cs", 4), "A bare file name the workspace holds once opens that file, as the agent may have named it from another directory.");

            // A long user message folds to a preview with Show more; a Skill call keeps its name in the header; a finished background command leaves a notice.
            var longUser = new ChatUserItem("long", 1, string.Join(" ", Enumerable.Repeat("a very long pasted paragraph of words", 40)));
            using (var folded = ChatRowLayout.Build(new ChatRow(longUser, 0, 1, false, null), 600, true))
            using (var unfolded = ChatRowLayout.Build(new ChatRow(longUser, 0, 2, true, null), 600, true))
                Require(folded.Height < unfolded.Height && folded.OwnHits.Any(hit => hit.Kind == ChatHitKind.Toggle), "A message over 500 characters folds to a preview with Show more.");
            using (var skill = ChatRowLayout.Build(new ChatRow(new ChatToolItem("sk", 1, "Skill", JsonSerializer.SerializeToElement(new { skill = "review", args = "the diff" }), ChatToolState.Done), 0, 1, true, null), 600, true))
                Require(skill.TextCount >= 3, "A Skill card shows its name and the request after it.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Tasks = [new ChatTask("bg1", ChatTaskKind.Shell, "npm test", ChatTaskStatus.Running)] }));
            Frame(window);
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Tasks = [new ChatTask("bg1", ChatTaskKind.Shell, "npm test", ChatTaskStatus.Done)] }));
            Frame(window);
            Require(transcript.Item("bg:bg1") is ChatNoticeItem { Text: var finished } && finished.Contains("finished: npm test", StringComparison.Ordinal), "A background command that finishes leaves a notice.");
            // A shell task's description is its whole command: the chip stays one trimmed line however long and multi-line it is.
            var heredoc = "cd /work && python3 - <<'EOF'\n" + string.Join("\n", Enumerable.Repeat("s=s.replace('a very long line of a script that goes on and on', 'b')", 40)) + "\nEOF";
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Tasks = [new ChatTask("bg2", ChatTaskKind.Shell, heredoc, ChatTaskStatus.Running)] }));
            Frame(window);
            var taskChip = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatTask_bg2");
            Require(taskChip.Bounds.Height < 40 && taskChip.Bounds.Width < 480, $"A long multi-line background command must keep a one-line chip, got {taskChip.Bounds.Width:0}x{taskChip.Bounds.Height:0}.");

            // Composer extras: Enter sends by default and Ctrl or Cmd+Enter when that is switched off; recent prompts are remembered; the send menu
            // appears with a running turn, "stop and send" interrupts first; an image attachment shows a preview chip; a narrow footer is compact.
            Require(view.SendsOnKeys(false, false) && !view.SendsOnKeys(false, true), "Enter sends, Shift+Enter breaks the line.");
            view.SetEnterSends(false);
            Require(!view.SendsOnKeys(false, false) && view.SendsOnKeys(true, false), "With the option off, Ctrl or Cmd+Enter sends.");
            view.SetEnterSends(true);
            Require(composerPreference.Get() is { } stored && stored.Contains("do it", StringComparison.Ordinal), "Sent prompts are remembered as recents.");
            var png = Path.Combine(Path.GetTempPath(), "chat-preview-" + Guid.NewGuid().ToString("N")[..6] + ".png");
            File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII="));
            try
            {
                view.AddAttachment(png);
                Frame(window);
                E2eWorkspace.Until(() => view.GetVisualDescendants().OfType<Image>().Any(image => image.Name == "ChatAttachmentPreview" && image.Source is not null));
            }
            finally { File.Delete(png); }
            // The footer collapses by priority at measured widths; the model chip, history, and Send always stay and nothing is clipped.
            var levels = new List<int>();
            // The widths a footer collapses at depend on the text it measures, which differs with fonts and themes loaded earlier in a process: the sweep
            // goes on below the usual widths until the footer has collapsed, and only the usual widths must still show History and Send.
            foreach (var width in new[] { 900, 700, 520, 400, 320, 260, 200, 140 })
            {
                window.Width = width; Frame(window); Frame(window); Frame(window);
                levels.Add(view.DensityLevel);
                if (width < 320) continue;
                var names = view.GetVisualDescendants().OfType<Control>().Where(control => control.IsVisible).Select(control => control.Name).ToHashSet();
                Require(!names.Contains("ChatHistory") && names.Contains("ChatSend") && view.Bounds.Width <= width, $"Send stays and the prompt box has no search button at {width}px.");
            }
            Require(levels[0] <= 2 && levels.Zip(levels.Skip(1), (x, y) => y >= x).All(ok => ok) && levels[^1] >= 2, $"The footer collapses monotonically as width shrinks ({string.Join(",", levels)}).");
            window.Width = 900; Frame(window); Frame(window);
            // While the turn runs the footer offers Stop beside Queue, shows the working time, the session stats and the queued messages.
            chat.Push(new ChatHeaderPush(Workspace, Chat, chat.Header with { Status = ChatStatus.Running, CanSendQueuedNow = false, Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 } }));
            chat.Push(Item(new ChatUserItem("queued", 40, "do this next") { Queued = true }));
            Frame(window);
            var statsText = view.StatsText;
            Require(view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatSendMenu").IsVisible, "The send options appear while a turn runs.");
            var callsBefore = chat.Calls.Count;
            view.Input.Text = "now please";
            Await(view.InterruptThenSend());
            Require(chat.Calls.Skip(callsBefore).Take(2).SequenceEqual([ChatContract.Interrupt.Name, ChatContract.Send.Name]), "Stop and send interrupts the turn, then sends.");
            Require(view.StopButton.IsVisible && statsText is not null && statsText.Contains("$0.500", StringComparison.Ordinal) && statsText.Contains("20.0%/200k", StringComparison.Ordinal) && statsText.Contains('\u25B0'),
                "Stop appears while the chat runs, and the footer's stats show cost and a context bar: " + statsText);
            var queueStrip = view.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.Name == "ChatQueue");
            Require(!queueStrip.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ChatQueueSendNow"), "A host without send-now gets no Send now button.");
            chat.Push(new ChatHeaderPush(Workspace, Chat, transcript.Header! with { CanSendQueuedNow = true }));
            Frame(window);
            var sendNowButton = queueStrip.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatQueueSendNow");
            Require(Avalonia.Automation.AutomationProperties.GetName(sendNowButton) == "Send now" && sendNowButton.TranslatePoint(default, queueStrip)!.Value.X < queueStrip.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQueueEditButton").TranslatePoint(default, queueStrip)!.Value.X && sendNowButton.Width == 32,
                "Send now sits left of Edit and Remove with the same size and an accessible name.");
            sendNowButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => chat.SentNowIds.SequenceEqual(["queued"]));
            Require(queueStrip.IsVisible && queueStrip.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("do this next", StringComparison.Ordinal) == true),
                "Messages queued behind the turn are listed above the composer.");

            // The queued-message editor: a full-width box with Send and Cancel in a row under it, inside the view at a narrow and a wide pane.
            foreach (var paneWidth in new[] { 300, 700 })
            {
                window.Width = paneWidth; Frame(window); Frame(window);
                queueStrip.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQueueEditButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Frame(window); Frame(window);
                var editBox = view.QueueEditBox!;
                var editButtons = queueStrip.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Name == "ChatQueueEditButtons");
                var boxTop = editBox.TranslatePoint(default, view)!.Value;
                var rowTop = editButtons.TranslatePoint(default, view)!.Value;
                Require(boxTop.X >= 0 && boxTop.X + editBox.Bounds.Width <= view.Bounds.Width + 0.5 && editBox.Bounds.Width >= editButtons.Bounds.Width && editBox.Bounds.Height >= 40,
                    $"The queued editor's box lies inside the view and is at least as wide as its buttons at {paneWidth}px (x {boxTop.X}, width {editBox.Bounds.Width}, view {view.Bounds.Width}).");
                Require(rowTop.Y >= boxTop.Y + editBox.Bounds.Height - 0.5 && rowTop.X >= 0 && rowTop.X + editButtons.Bounds.Width <= view.Bounds.Width + 0.5 && rowTop.Y + editButtons.Bounds.Height <= view.Bounds.Height + 0.5,
                    $"The queued editor's Send and Cancel sit under the box, inside the view at {paneWidth}px.");
                editButtons.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatQueueCancel").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Frame(window);
                Require(view.GetVisualDescendants().OfType<TextBox>().All(box => box.Name != "ChatQueueEdit"), "Cancel closes the queued editor.");
            }
            window.Width = 900; Frame(window); Frame(window);

            // Each queued message can be edited or removed; a message the CLI already took up stays, with a plain note.
            chat.FailQueue = true;
            Await(view.Dequeue((ChatUserItem)transcript.Item("queued")!));
            Frame(window);
            Require(transcript.Item("queued") is not null && view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "ChatQueueNote" && text.Text!.Contains("already took this message up", StringComparison.Ordinal)),
                "A message the CLI already took up cannot be removed: it stays, and the strip says why.");
            chat.FailQueue = false;
            // A row the host reports as taken up drops on X, without a note.
            chat.TakenQueue = true;
            chat.Push(Item(new ChatUserItem("taken", 41, "already running") { Queued = true }));
            Frame(window);
            Await(view.Dequeue((ChatUserItem)transcript.Item("taken")!));
            Frame(window);
            chat.TakenQueue = false;
            Require(transcript.Item("taken") is null && !view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("already running", StringComparison.Ordinal) == true),
                "X on a row the host already took up drops the row and shows no stuck note.");
            Await(view.EditQueued((ChatUserItem)transcript.Item("queued")!, "do that next"));
            E2eWorkspace.Until(() => transcript.Item("queued") is null && transcript.Item("queued-edited") is ChatUserItem { Text: "do that next", Queued: true });
            Frame(window);
            Await(view.Dequeue((ChatUserItem)transcript.Item("queued-edited")!));
            E2eWorkspace.Until(() => transcript.Item("queued-edited") is null);
            Require(transcript.QueuedMessages().Count == 0, "Editing sends the new text as a queued message in place of the old; a removal push drops the item.");

            // AskUserQuestion: single and multi select, Other with typed text, submit and cancel; answered, the card folds to the answers.
            ChatQuestion[] questions =
            [
                new("Which approach?", [new("Fast", "less careful"), new("Careful")]) { Header = "Approach" },
                new("Which checks?", [new("Unit"), new("E2E")]) { MultiSelect = true }
            ];
            chat.Push(Item(new ChatQuestionItem("ask", 50, "req-ask", questions)));
            Frame(window);
            var ask = (ChatQuestionItem)transcript.Item("ask")!;
            Require(view.RequestPanel.IsVisible && view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == "ChatQuestionSubmit").IsEnabled == false, "An incomplete card cannot submit.");
            view.QuestionPick(ask, 0, "Careful");
            view.QuestionPick(ask, 0, "Fast");
            view.QuestionPick(ask, 1, "Unit");
            view.QuestionPick(ask, 1, "E2E");
            view.QuestionOther(ask, 1, "Lint");
            var draft = transcript.DraftOf(ask);
            Require(draft.Chosen[0].SequenceEqual(["Fast"]) && draft.Chosen[1].SequenceEqual(["Unit", "E2E"]) && draft.Other[1] == "Lint" && draft.Complete, "A single-select question keeps one choice, a multi-select several, and Other holds typed text.");
            view.SubmitQuestion(ask);
            E2eWorkspace.Until(() => transcript.Item("ask") is ChatQuestionItem { Decision: ChatPermissionDecision.Allowed });
            Require(chat.QuestionAnswers.Single() is { Cancelled: null, Answers: { } sent } && sent["Which approach?"] == "Fast" && sent["Which checks?"] == "Unit, E2E, Lint", "The answers go back keyed by question, a multi-select as its labels joined.");
            chat.Push(Item(new ChatQuestionItem("ask2", 51, "req-ask2", [questions[0]])));
            Frame(window);
            view.CancelQuestion((ChatQuestionItem)transcript.Item("ask2")!);
            E2eWorkspace.Until(() => transcript.Item("ask2") is ChatQuestionItem { Decision: ChatPermissionDecision.Denied });
            Require(chat.QuestionAnswers.Last().Cancelled == true, "Cancel answers the question as canceled.");

            // Own text typed into the real field counts as the answer on any tab, replaces a picked option, and enables Submit once every question has an answer.
            ChatQuestion[] three = [new("Caption?", [new("A"), new("B")]) { Header = "Caption" }, new("Model?", [new("M1"), new("M2")]) { Header = "Model" }, new("Display?", [new("D1")]) { Header = "Display" }];
            chat.Push(Item(new ChatQuestionItem("ask3", 52, "req-ask3", three)));
            Frame(window);
            var ask3 = (ChatQuestionItem)transcript.Item("ask3")!;
            Button Named(string name) => view.RequestPanel.GetVisualDescendants().OfType<Button>().First(button => button.Name == name);
            void Type(string text) { view.RequestPanel.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ChatQuestionOther").Text = text; Frame(window); }
            void Tab(int at) { Named("ChatQuestionTab_" + at).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Frame(window); }
            Tab(1);
            view.QuestionPick(ask3, 1, "M1");
            Type("what fits on laptop");
            Require(transcript.DraftOf(ask3) is { Complete: false } typed && typed.Chosen[1].Count == 0 && typed.Other[1] == "what fits on laptop", "Typing own text replaces the picked option.");
            // Longer than the pick's own delay before it moves on.
            var typedAt = System.Diagnostics.Stopwatch.StartNew();
            E2eWorkspace.Until(() => { Frame(window); return typedAt.ElapsedMilliseconds > 500; });
            Require(view.RequestPanel.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Model?"), "A pick replaced by typed text does not move to the next question.");
            string Hint() => view.RequestPanel.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "ChatQuestionHint").Text ?? "";
            string TabText(int at) => ((TextBlock)Named("ChatQuestionTab_" + at).Content!).Text ?? "";
            Require(Hint() == "Answer Caption and Display to submit" && TabText(0).StartsWith('\u25CB') && TabText(1).StartsWith('\u2713'), "Unanswered tabs are marked and the hint names them.");
            view.JumpToUnanswered(ask3); Frame(window);
            Require(view.RequestPanel.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Caption?"), "Jumping goes to the first unanswered question.");
            Tab(0); Type("my caption");
            Require(Hint() == "Answer Display to submit", "One missing tab is named alone.");
            Tab(2); Type("my display");
            Require(Named("ChatQuestionSubmit").IsEnabled, "Own text on every question enables Submit.");
            Tab(1);
            Require(view.RequestPanel.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ChatQuestionOther").Text == "what fits on laptop", "The typed text is shown again when its tab is reopened.");
            view.SubmitQuestion(ask3);
            E2eWorkspace.Until(() => transcript.Item("ask3") is ChatQuestionItem { Decision: ChatPermissionDecision.Allowed });
            Require(chat.QuestionAnswers.Last().Answers is { } typedAnswers && typedAnswers["Model?"] == "what fits on laptop" && typedAnswers["Caption?"] == "my caption" && typedAnswers["Display?"] == "my display", "The answers carry the typed text per question.");

            // The card's text is selectable and copies; a plain click on an option or tab text still acts, a drag does not.
            ChatQuestion[] pickable = [new("Pick one?", [new("Alpha", "first letter"), new("Beta")]) { Header = "One" }, new("Pick two?", [new("Gamma")]) { Header = "Two" }];
            chat.Push(Item(new ChatQuestionItem("ask4", 53, "req-ask4", pickable)));
            Frame(window);
            var ask4 = (ChatQuestionItem)transcript.Item("ask4")!;
            var panel = view.RequestPanel;
            SelectableTextBlock Selectable(string text) => panel.GetVisualDescendants().OfType<SelectableTextBlock>().First(block => block.Text == text);
            Require(new[] { "Pick one?", "Alpha", "first letter", "Beta", "Questions" }.All(text => Selectable(text) is not null) && Selectable("\u25CB One") is not null && panel.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Name == "ChatQuestionHint"),
                "The header, tab titles, question, option labels and descriptions and the hint are selectable text.");
            var question = Selectable("Pick one?");
            question.SelectAll();
            Require(question.SelectedText == "Pick one?", "The question text can be selected.");
            Await(window.Clipboard!.ClearAsync());
            question.Copy();
            Frame(window);
            var copied = Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(window.Clipboard!);
            Await(copied);
            Require(copied.Result == "Pick one?", "Copying the selection puts the question on the clipboard.");
            Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            void ClickAt(Point at) { window.MouseMove(at); window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); Frame(window); }
            ClickAt(Middle(Selectable("Beta")));
            Require(transcript.DraftOf(ask4).Chosen[0].SequenceEqual(["Beta"]), "A click on an option's text still picks it.");
            // Picking Beta moves on to the second question after 300 ms of real time; wait for that so a slow machine cannot switch tabs mid-check, then come back.
            E2eWorkspace.Until(() => panel.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Text == "Pick two?"));
            ClickAt(Middle(Selectable("\u2713 One")));
            var alpha = Selectable("Alpha");
            var from = Middle(alpha);
            window.MouseMove(from); window.MouseDown(from, MouseButton.Left); window.MouseMove(new Point(from.X + 20, from.Y)); window.MouseUp(new Point(from.X + 20, from.Y), MouseButton.Left); Frame(window);
            Require(transcript.DraftOf(ask4).Chosen[0].SequenceEqual(["Beta"]), "A drag over an option's text selects text and does not pick the option.");
            ClickAt(Middle(Selectable("\u25CB Two")));
            Require(panel.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Text == "Pick two?"), "A click on a tab's text still switches tabs.");
            Type("typed here");
            Require(panel.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ChatQuestionOther").Text == "typed here" && transcript.DraftOf(ask4).Other[1] == "typed here", "The typed-answer input still edits.");
            view.CancelQuestion(ask4);
            E2eWorkspace.Until(() => transcript.Item("ask4") is ChatQuestionItem { Decision: ChatPermissionDecision.Denied });

            // Notices by category: a failure with Retry sends the last prompt again; compaction and restart are quiet lines; a review verdict is a card.
            chat.Push(Item(new ChatNoticeItem("fail", 60, ChatNoticeLevel.Error, "The turn failed: overloaded") { Category = ChatNoticeKinds.Failure, Subtype = "error_during_execution", Retryable = true }));
            chat.Push(Item(new ChatNoticeItem("compact", 61, ChatNoticeLevel.Info, "auto, 120k tokens") { Category = ChatNoticeKinds.Compaction }));
            Frame(window);
            using (var failure = ChatRowLayout.Build(transcript.Row("fail")!, 700, true))
                Require(failure.OwnHits.Any(hit => hit.Kind == ChatHitKind.Retry), "A retryable failure card offers Try again.");
            using (var plainFailure = ChatRowLayout.Build(new ChatRow(new ChatNoticeItem("f2", 1, ChatNoticeLevel.Error, "no") { Category = ChatNoticeKinds.Failure, Retryable = false }, 0, 1, false, null), 700, true))
                Require(!plainFailure.OwnHits.Any(hit => hit.Kind == ChatHitKind.Retry), "A failure that is not retryable offers no retry.");
            var sentBefore = chat.Calls.Count(call => call == ChatContract.Send.Name);
            Await(view.RetryLast());
            Require(chat.Calls.Count(call => call == ChatContract.Send.Name) == sentBefore + 1, "Try again sends the last prompt once more.");
            Require(ChatRowLayout.ReviewVerdict("mcp__x__request_review", "{\"verdict\":\"changes\",\"itemTitle\":\"Plan A\",\"findings\":[{\"comment\":\"fix the loop\"}]}") is { Summary: var verdictSummary } && verdictSummary.Contains("Changes requested on", StringComparison.Ordinal) &&
                ChatRowLayout.ReviewVerdict("mcp__x__request_review", "{\"verdict\":\"approve\",\"itemTitle\":\"Plan A\"}")!.Value.Summary == "Approved \u201CPlan A\u201D" && ChatRowLayout.ReviewVerdict("Bash", "{}") is null,
                "A review tool's verdict reads as a card summary.");

            // A removal above the reading position moves nothing the reader is looking at is checked with the long list; here the item and its group state go.
            chat.Push(new ChatRemovePush(Workspace, Chat, "compact"));
            Frame(window);
            Require(transcript.Item("compact") is null && transcript.Row("compact") is null, "A remove push drops the item and its row.");

            // A rebuilt view (a restored tab) opens the same chat id and repaints from the replay.
            var revived = new FakeChat { Header = chat.Header };
            revived.Snapshot.Add(Item(new ChatUserItem("u1", 1, "Hello")));
            var again = new ChatView(new ChatEnvironment(revived, TestAgent), Workspace, Chat);
            window.Content = again; Frame(window); Frame(window);
            Require(again.Transcript.Rows.Count == 1 && revived.Calls.Contains(ChatContract.Open.Name), "A restored chat tab opens its chat id and shows the replayed items.");
            revived.Push(new ChatResetPush(Workspace, Chat));
            revived.Push(Item(new ChatUserItem("u1", 1, "Hello")));
            revived.Push(Item(new ChatAssistantItem("a1", 2, "Hi")));
            Frame(window);
            Require(again.Transcript.Rows.Count == 2, "A reset replaces what was shown.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }

    /// <summary>With Mode set to Chat the launcher opens a chat document tab and no terminal; in Terminal mode it opens a terminal.</summary>
    internal static void Launcher(string root)
    {
        var directory = Path.Combine(root, "claude-chat-launcher");
        Directory.CreateDirectory(directory);
        var fake = Path.Combine(directory, "fake-claude");
        File.WriteAllText(fake, "#!/bin/sh\nsleep 60\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false);
        E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        void Settings(object settings) => StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(settings))]));
        Settings(new { enabled = true, command = fake, mode = "Chat" });
        E2eWorkspace.Until(() => app.Window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "NewClaude" && button.IsEffectivelyVisible));
        int Count(string kind) => app.Window.Layout.State.Groups.Sum(group => app.Window.Layout.Tabs(group.Id).Count(tab => tab.Kind == kind)) +
            app.Window.Layout.State.Workspaces.Values.SelectMany(view => view.Documents.Values.SelectMany(tabs => tabs)).Count(tab => tab.Kind == kind);
        var terminals = Count("terminal");
        E2eWorkspace.Settle(550);
        app.Click(app.Window.GetVisualDescendants().OfType<Button>().First(button => button.Name == "NewClaude" && button.IsEffectivelyVisible), freshGesture: false);
        E2eWorkspace.Until(() => app.Window.GetVisualDescendants().OfType<ChatView>().Any() || app.Window.GetLogicalDescendants().OfType<ChatView>().Any());
        Require(Count("terminal") == terminals, "Chat mode starts a chat, not a terminal.");
        // A plugin document's owner hears of its close exactly once: a closed tab, then the window's remaining tabs.
        var closes = new List<string>();
        var renamed = new List<string>();
        app.Workbench.PluginRegistry.AddDocument("claude-code", new("fixture-doc", _ => new TextBlock { Text = "fixture" }) { Closed = props => closes.Add(props.Id), Rename = (props, title) => renamed.Add(props.Id + "=" + title) });
        Await(app.Window.OpenPluginDocumentAsync(app.Root, "fixture-doc", "a", "A"));
        Await(app.Window.OpenPluginDocumentAsync(app.Root, "fixture-doc", "b", "B"));
        var group = app.Window.Layout.State.Groups.First(item => app.Window.Layout.Tabs(item.Id).Any(tab => tab.Kind == "plugin")).Id;
        // An agent's set_title from a chat names its document tab and the document's owner, as a user's Rename does.
        var titled = Task.Run(async () => await new WorkspaceMcpTools(app.State!).Title(new TerminalRef(app.Root, "b")).Call(new JsonObject { ["title"] = "Ship the release" }, default));
        E2eWorkspace.Until(() => titled.IsCompleted);
        Require(!titled.GetAwaiter().GetResult().Error, "set_title accepts a chat's identity: " + titled.GetAwaiter().GetResult().Text);
        E2eWorkspace.Until(() => app.Window.Layout.Tabs(group).Any(tab => tab.Id == "plugin:fixture-doc:b" && tab.Title == "Ship the release") && renamed.SequenceEqual(["b=Ship the release"]));
        app.Window.Layout.Close(group, "plugin:fixture-doc:a");
        E2eWorkspace.Until(() => closes.SequenceEqual(["a"]));
        app.Window.Layout.Close(group, "plugin:fixture-doc:a");
        Require(closes.SequenceEqual(["a"]), "Closing a tab tells its document's owner once.");
        Require(ChatLauncher.Handles("") && ChatLauncher.Handles("--continue") && ChatLauncher.Handles("--resume --fork-session") && ChatLauncher.Handles("--model opus") &&
            !ChatLauncher.Handles("--teleport") && !ChatLauncher.Handles("--add-dir ../x"), "Chat mode takes the presets a chat can honor and leaves the rest to the terminal.");
        var open = ChatLauncher.Params(app.Root, "c1", new ClaudeCodeSettings { Effort = "high" }, "--model opus", "plan");
        Require(open is { Model: "opus", Effort: "high", PermissionMode: "plan" }, "A preset's model and the run's mode reach the chat's open params.");
        app.Window.Close();
        E2eWorkspace.Until(() => closes.SequenceEqual(["a", "b"]));
        E2eWorkspace.Settle(300);
        Require(closes.SequenceEqual(["a", "b"]), "Closing the window tells the owner of each remaining document once.");
    }
}