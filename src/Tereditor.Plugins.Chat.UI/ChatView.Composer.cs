using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

internal sealed partial class ChatView
{
    // The client-local copy of the draft: all there is for a host that does not share drafts, and what a rebuilt view starts from otherwise.
    private static readonly Dictionary<(string, string), string> Drafts = [];
    private static readonly Dictionary<(string, string), (long Revision, string Base)> DraftSyncs = [];
    internal static readonly Dictionary<(string, string), List<SentPrompt>> Histories = [];
    /// <summary>The shell commands a chat's bash mode has run, newest last: what Up recalls there.</summary>
    internal static readonly Dictionary<(string, string), List<string>> ShellHistories = [];
    // The big pastes a draft holds as tokens, kept beside the draft so a rebuilt view still sends their text.
    private static readonly Dictionary<(string, string), PastedTexts> Pastes = [];
    // The images of a draft: each is one [Image #N] token in the box, and goes out with the message exactly while its token is in the text.
    private static readonly Dictionary<(string, string), PastedImages> ImagePastes = [];
    // The draft's own images while a recalled message is in the box; Esc or Down past the newest entry puts them back.
    private static readonly Dictionary<(string, string), PastedImages?> DraftImageStash = [];
    // Bytes of pasted images kept for recall across all chats; the oldest go first (a check sets it). An image that came from a file
    // keeps its path alone and is read again when it is recalled.
    internal static long RecalledImageBudget = 16L * 1024 * 1024;
    private static long sentOrder;

    private static readonly ComposerMemory Measured = ComposerMemory.Register();

    // The drafts, histories and pastes above, for the memory log. Their images of one recalled message can be counted twice.
    private sealed class ComposerMemory : IChatMemory
    {
        internal static ComposerMemory Register()
        {
            var memory = new ComposerMemory();
            ChatMemory.Composers.Add(memory, null);
            return memory;
        }

        void IChatMemory.Measure(ref ChatMemoryTally tally)
        {
            foreach (var draft in Drafts.Values) Count(ref tally, ChatMemoryTally.Text(draft));
            foreach (var sync in DraftSyncs.Values) tally.Bytes += ChatMemoryTally.Text(sync.Base);
            foreach (var history in Histories.Values)
                for (var index = 0; index < history.Count; index++)
                {
                    var bytes = ChatMemoryTally.Text(history[index].Text);
                    for (var image = 0; image < history[index].Images.Count; image++) bytes += ChatMemoryTally.Attachment(history[index].Images[image].Item);
                    Count(ref tally, bytes);
                }
            foreach (var history in ShellHistories.Values)
                for (var index = 0; index < history.Count; index++) Count(ref tally, ChatMemoryTally.Text(history[index]));
            foreach (var pastes in Pastes.Values) Count(ref tally, pastes.Bytes);
            foreach (var images in ImagePastes.Values) Count(ref tally, images.Bytes);
            foreach (var stash in DraftImageStash.Values) Count(ref tally, stash?.Bytes ?? 0);
        }

        private static void Count(ref ChatMemoryTally tally, long bytes)
        {
            tally.Entries++;
            tally.Bytes += bytes;
        }
    }

    private TextBox input = null!;
    private Button send = null!;
    private Popup menu = null!;
    private Border composerShell = null!;
    private ListBox menuList = null!;
    private WrapPanel attachmentRow = null!;
    private readonly List<ChatAttachment> attachments = [];
    private CancellationTokenSource? mentionSearch;
    // Input history per chat, kept across views so a draft stashed by Up survives a tab switch; recalling is set while history writes the box.
    private static readonly Dictionary<(string, string), InputHistory> Navigators = [];
    private static readonly Dictionary<(string, string), InputHistory> ShellNavigators = [];
    private InputHistory Navigator => (bashMode ? ShellNavigators : Navigators) is var all && all.TryGetValue((workspaceId, chatId), out var found) ? found : all[(workspaceId, chatId)] = new();
    internal InputHistory InputHistory => Navigator;
    private bool recalling;
    private ChatStatus status = ChatStatus.Starting;
    // Bash mode: a leading "!" typed into an empty box. The box then holds the command alone; the mode shows as the mark before it.
    private bool bashMode;
    private string? shellPrevious;
    private TextBlock shellMark = null!;

    /// <summary>Whether the box is in bash mode: Enter runs its text as a shell command instead of sending it.</summary>
    internal bool BashMode => bashMode;
    internal TextBlock ShellMark => shellMark;

    /// <summary>Forgets the client-local drafts, as a new process would have none.</summary>
    internal static int LocalChatStates => Drafts.Count + DraftSyncs.Count + Histories.Count + ShellHistories.Count + Navigators.Count + ShellNavigators.Count + Pastes.Count + ImagePastes.Count + DraftImageStash.Count;

    /// <summary>Drops what the client keeps for a chat whose tab is closed for good; a tab merely hidden or left behind by a workspace switch keeps its draft and history.</summary>
    internal static void ForgetChat(string workspaceId, string chatId)
    {
        var key = (workspaceId, chatId);
        Drafts.Remove(key); DraftSyncs.Remove(key); Histories.Remove(key); ShellHistories.Remove(key); Navigators.Remove(key); ShellNavigators.Remove(key); Pastes.Remove(key); ImagePastes.Remove(key); DraftImageStash.Remove(key);
        ChatLaunches.Forget(workspaceId, chatId);
    }

    internal static void ForgetLocalDrafts() { Drafts.Clear(); DraftSyncs.Clear(); Navigators.Clear(); ShellNavigators.Clear(); Pastes.Clear(); ImagePastes.Clear(); DraftImageStash.Clear(); }
    internal string? DraftNote => pasteNote.IsVisible ? pasteNote.Text : null;
    internal TextBox Input => input;
    internal ListBox Menu => menuList;
    internal bool MenuOpen => menu.IsOpen;
    internal Button SendButton => send;
    internal PastedTexts? Pasted => Pastes.GetValueOrDefault((workspaceId, chatId));
    internal PastedImages? PastedPictures => ImagePastes.GetValueOrDefault((workspaceId, chatId));

    // The tokens of both kinds in the box, in order: each is one unit for the caret and for Backspace and Delete.
    private IEnumerable<(int Start, int End, int Number)> AllTokens(string text) =>
        (Pasted?.Tokens(text) ?? []).Concat(PastedPictures?.Tokens(text) ?? []).OrderBy(token => token.Start);

    /// <summary>The draft as it is sent: the box's text with each pasted-text token replaced by its text. The host's draft is this text.</summary>
    private string DraftText => Pasted is { } pastes ? pastes.Expand(input.Text ?? "") : input.Text ?? "";

    private sealed record MenuEntry(string Label, string Detail, string Insert, int From, int To)
    {
        /// <summary>A section title in the slash menu: shown, never chosen.</summary>
        public bool IsHeader { get; init; }
        /// <summary>A title at the top of the menu, or the message of an empty one: no title's space above it, only the side inset.</summary>
        public bool IsFirst { get; init; }
        /// <summary>For a built-in action: what choosing it does instead of inserting text.</summary>
        public Action? Run { get; init; }
        /// <summary>A directory in path completion: choosing it inserts the path and opens the next level.</summary>
        public bool Continue { get; init; }
        public override string ToString() => Detail.Length == 0 ? Label : Label + "  —  " + Detail;
    }

    // Laid out as upstream's composer: queued messages above a bordered shell whose input sits over a footer row (pickers, attach and
    // Skills at the left, session stats between, Stop and Send at the right); the cwd, IDE and MCP facts sit under the shell.
    /// <summary>The size of the round Send and Stop buttons: also the one-line height of the input, so the shell's insets around both are equal.</summary>
    internal const double SendSize = 28;

    /// <summary>The least width a chat document keeps beside another document, so its text and composer stay usable.</summary>
    internal const double MinDocumentWidth = 360;

    private Control BuildComposer()
    {
        input = new TextBox
        {
            Name = "ChatInput",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = SendSize,
            MaxHeight = 200,
            Padding = new Thickness(2, 4),
            FontSize = 13,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(0),
            PlaceholderText = $"Ask {env.Agent.Short} to edit…",
            PlaceholderForeground = Ui.Muted,
            Text = StartDraft()
        };
        // An empty box does not wrap, so a narrow one keeps its placeholder on one line instead of breaking it word by word; typed text wraps as before.
        void KeepPlaceholderOnOneLine() => input.TextWrapping = string.IsNullOrEmpty(input.Text) ? TextWrapping.NoWrap : TextWrapping.Wrap;
        input.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) KeepPlaceholderOnOneLine(); };
        KeepPlaceholderOnOneLine();
        Avalonia.Automation.AutomationProperties.SetName(input, $"Message {env.Agent.Short}");
        send = new Button { Name = "ChatSend", Padding = new Thickness(12, 6), VerticalAlignment = VerticalAlignment.Center };
        send.Classes.Add("primary");
        send.Click += (_, _) => _ = Submit();
        sendMore = new Button { Name = "ChatSendMenu", Content = Ui.Icon("arrowDown", Ui.Muted, 12), Padding = new Thickness(4, 6), VerticalAlignment = VerticalAlignment.Center, IsVisible = false, Background = Brushes.Transparent };
        Avalonia.Automation.AutomationProperties.SetName(sendMore, "Send options");
        sendMore.Click += (_, _) => ShowSendMenu();
        stop = new Button { Name = "ChatStop", Padding = new Thickness(10, 6), VerticalAlignment = VerticalAlignment.Center, IsVisible = false, Content = Ui.Text("Stop", Ui.Danger, 13) };
        Avalonia.Automation.AutomationProperties.SetName(stop, "Interrupt the turn");
        stop.Click += (_, _) => _ = Interrupt();
        menuList = MenuList("ChatMenu");
        menuList.PointerReleased += (_, _) => AcceptMenu();
        menuList.ContainerPrepared += (_, e) =>
        {
            if (e.Container is ListBoxItem { DataContext: MenuEntry { IsHeader: true } } header) { header.IsEnabled = false; header.Focusable = false; }
        };
        menuFrame = ChatPopup.Frame("ChatMenuFrame", menuList);
        menu = new Popup
        {
            Name = "ChatMenuPopup",
            // The menu keeps its rows' height: where it cannot fit it slides or flips, and is never resized to the room the positioner finds.
            PlacementConstraintAdjustment = MenuConstraintAdjustment,
            IsLightDismissEnabled = false,
            Child = menuFrame
        };
        attachmentRow = new WrapPanel { Name = "ChatAttachmentRow", Orientation = Orientation.Horizontal, ItemSpacing = Space.Gap, LineSpacing = Space.Gap, IsVisible = false };
        var plusContent = new Grid { Width = 16, Height = 16 };
        plusContent.Children.Add(Ui.Icon("add", Ui.Muted, 14));
        plus = TerminalFacts.ChipButton("ChatPlus", plusContent, "Conversations, skills, commands, IDE context, MCP servers", () => ChatPopup.ShowMenu(BuildPlusMenu(), plus!));
        Avalonia.Automation.AutomationProperties.SetName(plus, "Add to the chat");
        // One small usage chip: the context pie, and a popover with the session's tokens, cost and context meter.
        pie = TerminalFacts.ChipButton("ChatContextPie", new PieGlyph(), "Session usage", ShowUsage);
        pie.IsVisible = false;
        mentionRow = new WrapPanel { Name = "ChatMentions", Orientation = Orientation.Horizontal, IsVisible = false, Margin = new Thickness(8, 6, 8, 0) };
        queue = new StackPanel { Name = "ChatQueue", Spacing = 2, IsVisible = false, Margin = new Thickness(4, 0, 4, 4) };
        working = new TextBlock { Name = "ChatWorking", FontSize = 11, Foreground = Ui.Accent, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };

        // Inside the box, at the right of the input: the working time, and the round Stop and Send (Queue is the chevron after them).
        // One height for all of them, so none sets the row's height and all are centred in it.
        foreach (var control in new Button[] { stop, send, sendMore })
        {
            control.Height = SendSize; control.VerticalAlignment = VerticalAlignment.Center; control.VerticalContentAlignment = VerticalAlignment.Center; control.HorizontalContentAlignment = HorizontalAlignment.Center;
            control.Padding = new Thickness(control.Padding.Left, 0);
        }
        foreach (var round in new Button[] { stop, send })
        {
            round.Width = SendSize; round.MinWidth = 0; round.Padding = new Thickness(0, 2); round.Padding = new Thickness(0); round.CornerRadius = new CornerRadius(SendSize / 2); round.BorderThickness = new Thickness(0);
        }
        stop.Background = Ui.Hover;
        foreach (var plain in new Button[] { sendMore }) { plain.Background = Brushes.Transparent; plain.BorderThickness = new Thickness(0); plain.CornerRadius = new CornerRadius(SendSize / 2); }
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Space.Gap, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(working);
        right.Children.Add(sendMore);
        right.Children.Add(stop);
        right.Children.Add(send);
        inputControls = right;
        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = Space.Gap, Name = "ChatInputRow" };
        input.VerticalAlignment = VerticalAlignment.Center;
        // In a narrow box the input gives way to the controls: its text and placeholder clip at its own edge and never run under Send.
        input.MinWidth = 0; input.ClipToBounds = true;
        shellMark = new TextBlock { Name = "ChatShellMark", Text = "!", FontSize = 13, FontWeight = FontWeight.Bold, Foreground = Ui.Accent, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        inputRow.Children.Add(shellMark);
        Grid.SetColumn(input, 1);
        inputRow.Children.Add(input);
        Grid.SetColumn(right, 2);
        inputRow.Children.Add(right);
        ShowShellMode();
        // The chips that are content (the selection, attachments, mentions) sit above the input inside the box.
        var content = new WrapPanel { Name = "ChatContext", Orientation = Orientation.Horizontal, ItemSpacing = Space.Gap, LineSpacing = Space.Gap, Margin = new Thickness(0, 0, 0, 4), IsVisible = false };
        contextRow = content;
        content.Children.Add(selectionRow);
        content.Children.Add(attachmentRow);
        pasteNote = new TextBlock { Name = "ChatPasteNote", FontSize = 11, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(2, 4, 2, 0) };
        mentionRow.Margin = new Thickness(0, 0, 0, 4);
        var shellBody = new StackPanel();
        shellBody.Children.Add(content);
        shellBody.Children.Add(mentionRow);
        shellBody.Children.Add(inputRow);
        shellBody.Children.Add(pasteNote);
        shellBody.Children.Add(menu);
        var shell = new Border
        {
            Name = "ChatComposerShell",
            Background = ChatPopup.Raised,
            BorderBrush = Ui.ControlBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 10, 10, 10),
            Child = shellBody
        };
        // The shell is the one bubble: the input sits on it with no border, fill or radius in any state, and focus shows as a ring on the shell.
        static Style Bare(Func<Selector, Selector> state) => new(x => state(x.OfType<TextBox>().Name("ChatInput")).Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent), new Setter(Border.BorderBrushProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0)), new Setter(Border.CornerRadiusProperty, new CornerRadius(0))
            }
        };
        composerShell = shell;
        ChatPopup.Above(menu, shell);
        shell.SizeChanged += (_, _) => { if (menu.IsOpen) SizeMenu(); };
        shell.Styles.Add(Bare(box => box));
        shell.Styles.Add(Bare(box => box.Class(":pointerover")));
        shell.Styles.Add(Bare(box => box.Class(":focus")));
        shell.Styles.Add(Bare(box => box.Class(":focus").Class(":pointerover")));
        shell.Styles.Add(Bare(box => box.Class(":disabled")));
        shell.Styles.Add(new Style(x => x.OfType<Border>().Name("ChatComposerShell").Class(":focus-within"))
        {
            Setters = { new Setter(Border.BorderBrushProperty, Ui.ControlBorderActive) }
        });
        // Below the box, outside it: plain controls with only a hover wash. The "+" and the context pie at the left, a quiet usage line between,
        // and the model, effort and mode as plain text at the right.
        hint = new TextBlock { Name = "ChatHint", FontSize = 11, Foreground = Ui.Hint, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 }; // the footer panel keeps the gaps around it
        var leftGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Space.Gap, VerticalAlignment = VerticalAlignment.Center };
        leftGroup.Children.Add(plus);
        leftGroup.Children.Add(pie);
        chips.VerticalAlignment = VerticalAlignment.Top;
        chips.HorizontalAlignment = HorizontalAlignment.Stretch; // the footer panel places the flow itself
        // The strip behind the chips has no fill of its own: it is the chat page, so only the chips are drawn.
        var footer = new ChatFooterPanel { Name = "ChatFooter", Margin = new Thickness(Space.Inset, 0) };
        footer.Children.Add(leftGroup);
        footer.Children.Add(hint);
        footer.Children.Add(chips);
        footerPanel = footer;
        footerLeft = leftGroup;
        footerRight = chips;
        footer.Styles.Add(new Style(x => x.OfType<Button>().Class("plain"))
        {
            Setters = { new Setter(Button.BackgroundProperty, Brushes.Transparent), new Setter(Button.BorderThicknessProperty, new Thickness(0)), new Setter(Button.PaddingProperty, new Thickness(0, 2)) }
        });
        footer.Styles.Add(new Style(x => x.OfType<Button>().Class("plain").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Ui.Hover) }
        });
        plus.Classes.Add("plain");
        pie.Classes.Add("plain");
        plus.Background = pie.Background = Brushes.Transparent;
        // Same height and padding rhythm as a chip, so the icons pack with the usual gap and center on the first chip row. The glyph is the button's left edge, which is the edge continuation rows start at.
        foreach (var round in new Button[] { plus, pie }) { round.CornerRadius = new CornerRadius(4); round.MinWidth = 0; round.Padding = new Thickness(0, 2); round.HorizontalContentAlignment = HorizontalAlignment.Center; round.VerticalContentAlignment = VerticalAlignment.Center; }
        var root = new StackPanel { Name = "ChatComposer", Margin = new Thickness(12, 4, 12, 10), Spacing = Space.Inset };
        root.Children.Add(queue);
        root.Children.Add(shell);
        root.Children.Add(footer);
        input.TextChanged += (_, _) =>
        {
            // "!" typed (or pasted first) into an empty box turns it into a shell prompt; the "!" itself is the mode, not part of the command.
            if (!bashMode && !recalling && !applyingRemote && transcript.Header?.CanRunShell == true && string.IsNullOrEmpty(shellPrevious) && (input.Text ?? "").StartsWith('!'))
            {
                var command = (input.Text ?? "")[1..];
                bashMode = true;
                ShowShellMode();
                input.Text = command;
                input.CaretIndex = command.Length;
                return;
            }
            shellPrevious = input.Text;
            Navigator.TextChanged(input.Text ?? "");
            // The box raises its change after the setter returns, so a change that left the text a remote draft put there is told by its text.
            if (!applyingRemote && input.Text != appliedText) { appliedText = null; if (collapsedPaste?.Box != input.Text && Navigator.State != InputHistoryState.Browsing) pasteNote.IsVisible = false; lastTyped = Environment.TickCount64; ScheduleDraft(); }
            Drafts[(workspaceId, chatId)] = (bashMode ? "!" : "") + (input.Text ?? "");
            if (ImageSignature() != shownImages) RebuildAttachmentChips();
            UpdateMenu(); UpdateSend(); UpdateMentions();
        };
        input.LostFocus += (_, _) => _ = FlushDraft();
        input.AddHandler(KeyDownEvent, InputKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // The box's own Paste (its context menu) takes the same road.
        input.PastingFromClipboard += (_, e) => { e.Handled = true; _ = PasteAttachments(); };
        input.ContextFlyout = InputMenu();
        // A pasted-text or image token is one unit: a caret moved into it goes on to its far edge.
        input.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty) Dispatcher.UIThread.Post(SnapCaret); };
        SetValue(FileDrop.AcceptsProperty, () => true);
        SetValue(FileDrop.AttachProperty, paths => { foreach (var path in paths) AddAttachment(path); });
        SetValue(FileDrop.InsertPathProperty, InsertPath);
        // A valid path drag outlines the composer, as a dragged file outlines a terminal.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != FileDrop.ActiveProperty) return;
            var active = GetValue(FileDrop.ActiveProperty);
            shell.BorderBrush = active ? Ui.Accent : Ui.ControlBorder;
            shell.BorderThickness = new Thickness(active ? 2 : 1);
            shell.Padding = active ? new Thickness(13, 9, 9, 9) : new Thickness(14, 10, 10, 10);
        };
        UpdateSend();
        return root;
    }


    // The shared draft (ChatDraft): unsent local text wins and goes out again as the next revision. baseText is the text this client last
    // sent to the host or took from it; the box differs from it exactly when there are local edits the host has not seen.
    private readonly string clientId = Guid.NewGuid().ToString("N");
    private long hostRevision;
    private string baseText = "";
    private bool draftSync = true, draftInFlight, repush, applyingRemote;
    private long lastTyped;
    private string? appliedText;
    private Task? draftLoop;
    private DispatcherTimer? draftTimer, deferTimer;
    private ChatDraft? deferred;
    internal static readonly TimeSpan DraftDebounce = TimeSpan.FromMilliseconds(250);
    private const long TypingQuiet = 400;

    internal long DraftRevision => hostRevision;

    private string StartDraft()
    {
        if (DraftSyncs.TryGetValue((workspaceId, chatId), out var known)) { hostRevision = known.Revision; baseText = known.Base; }
        var kept = Drafts.GetValueOrDefault((workspaceId, chatId), "");
        // A draft that was a shell command comes back as one.
        if (kept.StartsWith('!')) { bashMode = true; kept = kept[1..]; }
        shellPrevious = kept;
        return kept;
    }

    private void ShowShellMode()
    {
        shellMark.IsVisible = bashMode;
        // A shell command is code: the box (text, caret and placeholder) and the "!" use the code font, then the inherited one again.
        if (bashMode) { input.FontFamily = Ui.CodeFont; shellMark.FontFamily = Ui.CodeFont; }
        else { input.ClearValue(TemplatedControl.FontFamilyProperty); shellMark.ClearValue(TextBlock.FontFamilyProperty); }
        input.PlaceholderText = Placeholder();
        Avalonia.Automation.AutomationProperties.SetName(input, bashMode ? "Shell command" : $"Message {env.Agent.Short}");
        if (send is not null) UpdateSend();
    }

    /// <summary>Leaves bash mode, keeping what was typed as an ordinary message.</summary>
    internal void LeaveShellMode()
    {
        if (!bashMode) return;
        bashMode = false;
        ShellNavigators.Remove((workspaceId, chatId));
        ShowShellMode();
        menu.IsOpen = false;
        Drafts[(workspaceId, chatId)] = input.Text ?? "";
        if (!applyingRemote) { appliedText = null; ScheduleDraft(); }
        UpdateMenu(); UpdateMentions();
    }

    private void RememberSync() => DraftSyncs[(workspaceId, chatId)] = (hostRevision, baseText);

    private void ScheduleDraft()
    {
        if (!draftSync || bashMode) return;
        draftTimer ??= new DispatcherTimer { Interval = DraftDebounce };
        draftTimer.Tick -= DraftTick;
        draftTimer.Tick += DraftTick;
        draftTimer.Stop();
        draftTimer.Start();
    }

    private void DraftTick(object? sender, EventArgs e) => _ = FlushDraft();

    /// <summary>Sends the box's text to the host when it differs from what the host has; completes when it is there.</summary>
    internal Task FlushDraft()
    {
        draftTimer?.Stop();
        if (!draftSync || bashMode) return Task.CompletedTask;
        return draftLoop is { IsCompleted: false } running ? running : draftLoop = SendDrafts();
    }

    private async Task SendDrafts()
    {
        while (draftSync && (DraftText != baseText || repush))
        {
            var text = DraftText;
            var before = baseText;
            repush = false;
            draftInFlight = true;
            baseText = text;
            try
            {
                var reply = await Task.Run(() => env.Client.RequestAsync(ChatContract.SetDraft, new ChatSetDraftParams(workspaceId, chatId, hostRevision, text, clientId)).AsTask());
                // Someone wrote after this write was ordered: the local text wins for now and goes out again.
                if (hostRevision > reply.Revision) repush = true;
                hostRevision = Math.Max(hostRevision, reply.Revision);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                baseText = before;
                // A host without the method keeps nothing for us: the local copy is all there is. Any other failure is tried again with the next edit.
                if (error is PluginCallException { Error: PluginCallError.Unknown or PluginCallError.Disabled } || error.Message.Contains("registered no handler", StringComparison.Ordinal)) draftSync = false;
                break;
            }
            finally { draftInFlight = false; RememberSync(); }
        }
    }

    /// <summary>A draft from the host: newer ones replace the box only when nothing local is unsent.</summary>
    private void OnDraft(ChatDraft draft)
    {
        if (!draftSync || draft.Revision <= hostRevision) return;
        hostRevision = draft.Revision;
        RememberSync();
        if (draft.Origin == clientId) return;
        var text = DraftText;
        if (draftInFlight || text != baseText)
        {
            deferred = null;
            repush = true;
            ScheduleDraft();
            return;
        }
        if (draft.Text == text) return;
        if (input.IsKeyboardFocusWithin && Environment.TickCount64 - lastTyped < TypingQuiet)
        {
            deferred = draft;
            deferTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TypingQuiet) };
            deferTimer.Tick -= DeferTick;
            deferTimer.Tick += DeferTick;
            deferTimer.Stop();
            deferTimer.Start();
            return;
        }
        ApplyRemote(draft.Text);
    }

    private void DeferTick(object? sender, EventArgs e)
    {
        deferTimer?.Stop();
        if (deferred is not { } draft) return;
        deferred = null;
        if (draftInFlight || DraftText != baseText) { repush = true; ScheduleDraft(); return; }
        ApplyRemote(draft.Text);
    }

    private void ApplyRemote(string text)
    {
        var old = input.Text ?? "";
        var caret = input.CaretIndex;
        applyingRemote = true;
        appliedText = text;
        try { input.Text = text; }
        finally { applyingRemote = false; }
        input.CaretIndex = MapCaret(old, text, caret);
        baseText = text;
        RememberSync();
    }

    /// <summary>Where a caret at <paramref name="caret"/> in <paramref name="old"/> belongs in <paramref name="next"/>: at the end stays at the end, before the change stays, after it moves with it.</summary>
    internal static int MapCaret(string old, string next, int caret)
    {
        if (caret >= old.Length) return next.Length;
        var prefix = 0;
        var most = Math.Min(old.Length, next.Length);
        while (prefix < most && old[prefix] == next[prefix]) prefix++;
        if (caret <= prefix) return caret;
        var suffix = 0;
        while (suffix < most - prefix && old[old.Length - 1 - suffix] == next[next.Length - 1 - suffix]) suffix++;
        return caret >= old.Length - suffix ? Math.Max(prefix, caret + next.Length - old.Length) : Math.Clamp(caret, 0, next.Length);
    }

    private Button stop = null!;
    private StackPanel queue = null!;
    private string statsText = "";
    private TextBlock pasteNote = null!;
    internal string StatsText => statsText;
    private TextBlock working = null!;
    private Avalonia.Threading.DispatcherTimer? workingTimer;
    private DateTime workingSince;

    internal Button StopButton => stop;
    private Button pie = null!;
    private Button? plus;
    private WrapPanel contextRow = null!;

    /// <summary>The row of content chips above the input takes room only while it holds one.</summary>
    private void ShowContextRow() => contextRow.IsVisible = selectionRow.IsVisible || attachmentRow.IsVisible;
    private TextBlock hint = null!;
    private bool workingActive;
    private WrapPanel mentionRow = null!;
    private string mentionSignature = "";
    private string? activity;

    internal Button ContextPie => pie;
    /// <summary>What a send carries: the images whose token is in the box, in order, then the other attachments.</summary>
    internal IReadOnlyList<ChatAttachment> Attachments => [.. LiveImages().Select(image => image.Item), .. attachments];

    private IReadOnlyList<(int Number, ChatAttachment Item)> LiveImages() => PastedPictures?.Live(input.Text ?? "") ?? [];

    // The images the chip row last showed, by number: a change in the box that adds or drops a token rebuilds the row.
    private string shownImages = "";
    private string ImageSignature() => string.Join(',', LiveImages().Select(image => image.Number));

    private async Task AttachFromPicker()
    {
        try { if (await env.PickFile() is { Length: > 0 } picked) AddAttachment(picked); }
        catch (Exception error) when (error is not OperationCanceledException) { env.Notify(PluginNotificationKind.Error, "Couldn't open the file picker", ChatErrors.Text(error)); }
    }

    /// <summary>The mentions in a text as (label, range text, the span in the text), the range split off an unquoted path.</summary>
    internal static IReadOnlyList<(string Path, string Range, int Start, int Length)> Mentions(string text) => ChatMentions.Parse(text);

    private void UpdateMentions()
    {
        var text = bashMode ? "" : input.Text ?? "";
        var mentions = Mentions(text);
        var signature = string.Join("|", mentions.Select(mention => mention.Path + mention.Range + mention.Start));
        if (signature == mentionSignature) return;
        mentionSignature = signature;
        mentionRow.Children.Clear();
        mentionRow.IsVisible = mentions.Count > 0;
        foreach (var mention in mentions)
        {
            var name = mention.Path.Replace('\\', '/').Split('/')[^1];
            var label = name + (mention.Range.Length > 0 ? " " + mention.Range[1..] : "");
            var span = (mention.Start, mention.Length);
            var chip = TerminalFacts.ChipButton("ChatMention", Ui.Text("@" + label + "  \u00D7", Ui.Accent, 11), "Remove the mention of " + mention.Path, () =>
            {
                var current = input.Text ?? "";
                if (span.Start + span.Length > current.Length) return;
                input.Text = (current[..span.Start] + current[(span.Start + span.Length)..]).TrimStart(' ');
            });
            chip.Margin = new Thickness(0, 0, 4, 4);
            mentionRow.Children.Add(chip);
        }
    }

    /// <summary>
    /// The context left before auto-compact, in percent, or null when the window is unknown. The extension's window is the model's context
    /// window less the output it reserves (at most 20,000 tokens) and a 13,000-token buffer.
    /// </summary>
    internal static double? ContextRemaining(ChatUsage usage)
    {
        if (usage.ContextTokens is not { } used || usage.ContextWindow is not { } full) return null;
        var window = full - Math.Min(usage.MaxOutputTokens ?? ReservedOutput, ReservedOutput) - CompactBuffer;
        return window > 0 ? Math.Clamp(100.0 - used * 100.0 / window, 0, 100) : null;
    }

    private const long ReservedOutput = 20_000, CompactBuffer = 13_000;

    // The usage chip is there whenever the window is known; under half the context left its tooltip says how much, as the extension's pie does.
    private void ShowPie(ChatUsage usage)
    {
        var remaining = ContextRemaining(usage);
        // A user who hid the chip still sees it when under half the context is left: that needs an action. An agent that cannot show it never does.
        pie.IsVisible = (remaining is not null || statsText.Length > 0) && env.Agent.Chips.Contains(ChatChips.Context) && (ChipShown(ChatChips.Context) || remaining is < 50);
        if (remaining is not { } left) { ToolTip.SetTip(pie, "Session usage"); return; }
        var percent = (int)Math.Round(left);
        // A remaining share exists only when both token counts do.
        var tokens = $"{TerminalFacts.FormatTokens(usage.ContextTokens!.Value)} of {TerminalFacts.FormatTokens(usage.ContextWindow!.Value)} tokens used.";
        ToolTip.SetTip(pie, left < 50 ? $"{percent}% of context remaining until auto-compact.\n{tokens}\nClick for usage, or to compact now." : $"{percent}% of context remaining.\n{tokens}\nClick for usage.");
        Avalonia.Automation.AutomationProperties.SetName(pie, $"{(int)Math.Round(100 - left)}% context used \u2014 click for usage");
        if (pie.Content is PieGlyph glyph) glyph.Fraction = 1 - left / 100;
    }

    /// <summary>A small circle with the used part of the context filled.</summary>
    private sealed class PieGlyph : Control
    {
        private double fraction;
        internal double Fraction { get => fraction; set { fraction = value; InvalidateVisual(); } }
        protected override Size MeasureOverride(Size availableSize) => new(14, 14);

        public override void Render(DrawingContext context)
        {
            var center = new Point(7, 7);
            context.DrawEllipse(null, new Pen(Ui.Muted, 1.2), center, 6, 6);
            if (fraction <= 0) return;
            if (fraction >= 0.999) { context.DrawEllipse(Ui.Muted, null, center, 6, 6); return; }
            var angle = fraction * 2 * Math.PI;
            var end = new Point(7 + 6 * Math.Sin(angle), 7 - 6 * Math.Cos(angle));
            var wedge = new StreamGeometry();
            using (var g = wedge.Open())
            {
                g.BeginFigure(center, true);
                g.LineTo(new Point(7, 1));
                g.ArcTo(end, new Size(6, 6), 0, fraction > 0.5, SweepDirection.Clockwise);
                g.EndFigure(true);
            }
            context.DrawGeometry(Ui.Muted, null, wedge);
        }
    }

    private async Task Interrupt()
    {
        try { await env.Client.RequestAsync(ChatContract.Interrupt, key); }
        catch (Exception error) when (error is not OperationCanceledException) { env.Notify(PluginNotificationKind.Error, "Couldn't interrupt", ChatErrors.Text(error)); }
    }

    // Upstream's session stats bar: token counts and cost, then a five-cell context bar.
    private void ShowStats(ChatUsage usage)
    {
        var parts = new List<string>(TerminalFacts.TokenUsageParts(new(usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite)));
        if (usage.CostUsd > 0) parts.Add("$" + usage.CostUsd.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        if (usage.ContextTokens is { } used && usage.ContextWindow is > 0 and var window)
        {
            var percent = Math.Min(100.0, used * 100.0 / window);
            var filled = (int)Math.Round(percent / 20);
            parts.Add($"{new string('\u25B0', filled)}{new string('\u25B1', 5 - filled)} {percent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%/{TerminalFacts.FormatTokens(window)}");
        }
        statsText = string.Join("  \u00B7  ", parts);
        hint.Text = statsText;
        ToolTip.SetTip(hint, "Session usage\n\u2191 input tokens\n\u2193 output tokens\nR tokens read from the prompt cache\nW tokens written to the prompt cache\n$ cost so far\nThe bar: context used / the model's context window");
        hint.IsVisible = densityLevel < 1 && statsText.Length > 0 && ChipShown("usage");
    }

    /// <summary>The usage popover: the session's tokens, cost and context meter, and a way to compact now.</summary>
    internal Control BuildUsagePanel()
    {
        var panel = new StackPanel { Name = "ChatUsagePanel", Spacing = Space.Gap, MinWidth = 240 };
        panel.Children.Add(Ui.Text("Session usage", Ui.TextBrush, 13));
        // The footer line already shows the figures; the popup names each one.
        var usage = transcript.Header?.Usage ?? new ChatUsage();
        var lines = new List<string>();
        if (usage.Input != 0) lines.Add("Input  " + TerminalFacts.FormatTokens(usage.Input));
        if (usage.Output != 0) lines.Add("Output  " + TerminalFacts.FormatTokens(usage.Output));
        if (usage.CacheRead != 0) lines.Add("Cache read  " + TerminalFacts.FormatTokens(usage.CacheRead));
        if (usage.CacheWrite != 0) lines.Add("Cache write  " + TerminalFacts.FormatTokens(usage.CacheWrite));
        if (usage.CostUsd > 0) lines.Add("Cost  $" + usage.CostUsd.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        if (usage.ContextTokens is { } used && usage.ContextWindow is > 0 and var window)
            lines.Add($"Context window  {TerminalFacts.FormatTokens(used)} of {TerminalFacts.FormatTokens(window)}");
        panel.Children.Add(new TextBlock { Name = "ChatStats", Text = lines.Count > 0 ? string.Join("\n", lines) : "No usage yet", FontSize = 11, Foreground = Ui.Muted, LineHeight = 17 });
        var compactNow = Ui.Button("Compact now", () => _ = SendText("/compact", null));
        compactNow.Name = "ChatCompact";
        panel.Children.Add(compactNow);
        return panel;
    }

    private void ShowUsage() => ChatPopup.Show(new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft, Content = ChatPopup.Frame("ChatUsagePopup", BuildUsagePanel()) }, pie);

    // The streaming indicator: elapsed seconds while the chat works. A UI timer, no I/O.
    private void ShowWorking(bool running)
    {
        workingActive = running;
        working.IsVisible = running && densityLevel < 3;
        if (!running) { workingTimer?.Stop(); return; }
        if (workingTimer is { IsEnabled: true }) { TickWorking(null, EventArgs.Empty); return; }
        workingSince = DateTime.UtcNow;
        workingTimer ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        workingTimer.Tick -= TickWorking;
        workingTimer.Tick += TickWorking;
        TickWorking(null, EventArgs.Empty);
        workingTimer.Start();
    }

    internal bool WorkingTimerRunning => workingTimer is { IsEnabled: true };

    // A view that is not shown ticks nothing (a running timer is rooted by the dispatcher, so it would keep a closed tab alive); the elapsed time
    // keeps counting from when the turn began.
    private void PauseWorking() => workingTimer?.Stop();

    private void ResumeWorking()
    {
        if (!workingActive || workingTimer is not { IsEnabled: false } timer) return;
        TickWorking(null, EventArgs.Empty);
        timer.Start();
    }

    private void TickWorking(object? sender, EventArgs e) => working.Text = activity is { Length: > 0 } word
        ? word.TrimEnd('.', '\u2026', ' ') + "..."
        : $"Working \u00B7 {ChatDuration.Format((long)(DateTime.UtcNow - workingSince).TotalSeconds)}";

    private string? editingQueued;
    private readonly Dictionary<string, string> queueNotes = [];
    private string queueSignature = "";

    // Upstream's queue strip: each message waiting behind the turn with Edit and Remove. A message the CLI already took up cannot be
    // changed: the call fails, the message stays, and the strip says so.
    private void ShowQueue()
    {
        var queued = transcript.QueuedMessages();
        var signature = string.Join("\n", queued.Select(message => message.Id + "\t" + message.Text)) + "|" + (transcript.Header?.CanSendQueuedNow == true) + "|" + editingQueued + "|" + string.Join(",", queueNotes.Keys);
        if (signature == queueSignature) return;
        queueSignature = signature;
        queue.Children.Clear();
        queue.IsVisible = queued.Count > 0;
        foreach (var message in queued)
        {
            var row = new DockPanel { Name = "ChatQueueItem", Margin = new Thickness(0, 1) };
            if (editingQueued == message.Id)
            {
                // A full-width box with Send and Cancel in a row under it, so the editor fits any pane width and nothing is clipped.
                var box = new TextBox
                {
                    Name = "ChatQueueEdit",
                    Text = message.Text,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 56,
                    MaxHeight = 160,
                    Padding = new Thickness(8, 6),
                    FontSize = 13,
                    BorderBrush = Ui.ControlBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8)
                };
                Avalonia.Automation.AutomationProperties.SetName(box, "Edit the queued message");
                void Cancel() { editingQueued = null; ShowQueue(); }
                var save = Ui.Button("Send", () => _ = EditQueued(message, box.Text ?? ""));
                save.Name = "ChatQueueSave";
                var cancel = Ui.Button("Cancel", Cancel);
                cancel.Name = "ChatQueueCancel";
                foreach (var button in new[] { save, cancel }) { button.MinHeight = SendSize; button.VerticalContentAlignment = VerticalAlignment.Center; }
                // Same keys as the main composer: Enter sends, Shift+Enter breaks the line, Escape leaves.
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) { Cancel(); e.Handled = true; }
                    else if (e.Key == Key.Enter && SendsOnKeys(e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta), e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                    {
                        _ = EditQueued(message, box.Text ?? "");
                        e.Handled = true;
                    }
                };
                var buttons = new StackPanel { Name = "ChatQueueEditButtons", Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
                buttons.Children.Add(save); buttons.Children.Add(cancel);
                var editor = new StackPanel { Name = "ChatQueueEditor", Spacing = 8, Margin = new Thickness(0, 2, 0, 4) };
                editor.Children.Add(box); editor.Children.Add(buttons);
                row.Children.Add(editor);
                editBox = box;
            }
            else
            {
                var remove = Ui.IconButton("close", "Remove the queued message", () => _ = Dequeue(message));
                remove.Name = "ChatQueueRemove";
                var edit = Ui.IconButton("pencil", "Edit the queued message", () => { editingQueued = message.Id; ShowQueue(); });
                edit.Name = "ChatQueueEditButton";
                DockPanel.SetDock(remove, Dock.Right); DockPanel.SetDock(edit, Dock.Right);
                Button? sendNowButton = null;
                if (transcript.Header?.CanSendQueuedNow == true)
                {
                    var sendNow = Ui.IconButton("arrowRight", "Send now", () => _ = SendQueuedNow(message));
                    sendNow.Name = "ChatQueueSendNow";
                    DockPanel.SetDock(sendNow, Dock.Right);
                    sendNowButton = sendNow;
                }
                var line = new TextBlock { Foreground = Ui.Muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Text = "Queued: " + message.Text.ReplaceLineEndings(" ") + QueueAttachmentNote(message) };
                ToolTip.SetTip(line, message.Text + " \u2014 runs after the agent finishes");
                row.Children.Add(remove); row.Children.Add(edit);
                if (sendNowButton is not null) row.Children.Add(sendNowButton);
                row.Children.Add(line);
            }
            queue.Children.Add(row);
            if (queueNotes.TryGetValue(message.Id, out var note))
                queue.Children.Add(new TextBlock { Name = "ChatQueueNote", Text = note, Foreground = Ui.Danger, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        }
    }

    // An attached image or file stays identifiable in the queue row, since the message has no bubble in the list yet.
    private static string QueueAttachmentNote(ChatUserItem message)
    {
        var names = message.Attachments?.Select(attachment => attachment.Name).Where(name => name.Length > 0).ToList() ?? [];
        return names.Count == 0 ? "" : " \u00B7 " + string.Join(", ", names);
    }

    private TextBox? editBox;
    internal TextBox? QueueEditBox => editBox;

    internal async Task Dequeue(ChatUserItem message)
    {
        try
        {
            await env.Client.RequestAsync(ChatContract.Dequeue, new ChatQueuedParams(workspaceId, chatId, message.Id));
            queueNotes.Remove(message.Id);
            // The host answered: the message is gone from its queue, whether it was cancelled or already taken up. Drop the row either way.
            if (transcript.Item(message.Id) is ChatUserItem { Queued: true }) transcript.Remove(message.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The row was released or removed while the request ran: nothing is left to cancel.
            if (transcript.Item(message.Id) is not ChatUserItem { Queued: true }) { queueNotes.Remove(message.Id); ShowQueue(); return; }
            queueNotes[message.Id] = $"{env.Agent.Name} already took this message up, so it can no longer be removed.";
            env.Notify(PluginNotificationKind.Error, "The message is already running", ChatErrors.Text(error));
        }
        ShowQueue();
    }

    internal async Task SendQueuedNow(ChatUserItem message)
    {
        try
        {
            await env.Client.RequestAsync(ChatContract.SendQueuedNow, new ChatQueuedParams(workspaceId, chatId, message.Id));
            queueNotes.Remove(message.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            queueNotes[message.Id] = $"{env.Agent.Name} already took this message up, so it can no longer be sent now.";
            env.Notify(PluginNotificationKind.Error, "The message is already running", ChatErrors.Text(error));
        }
        ShowQueue();
    }

    internal async Task EditQueued(ChatUserItem message, string text)
    {
        try
        {
            await env.Client.RequestAsync(ChatContract.EditQueued, new ChatEditQueuedParams(workspaceId, chatId, message.Id, text));
            queueNotes.Remove(message.Id);
            editingQueued = null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            queueNotes[message.Id] = $"{env.Agent.Name} already took this message up, so it can no longer be changed.";
            editingQueued = null;
            env.Notify(PluginNotificationKind.Error, "The message is already running", ChatErrors.Text(error));
        }
        ShowQueue();
    }

    internal void ShowSkills()
    {
        var flyout = new Flyout { Placement = PlacementMode.Top };
        flyout.Content = BuildSkills(flyout);
        ChatPopup.ShowAbove(flyout, composerShell);
    }

    internal Control BuildSkills(Flyout flyout)
    {
        var header = transcript.Header;
        var filter = ChatPopup.Search(new TextBox { Name = "ChatSkillsFilter", PlaceholderText = "Filter skills" });
        var list = MenuList("ChatSkillsList");
        list.MaxHeight = Math.Max(120, Bounds.Height * 0.4);
        void Fill()
        {
            var query = filter.Text ?? "";
            list.ItemsSource = header is null ? [] : header.Commands.Where(command => command.Source is "skill" || command.Source is null)
                .Where(command => command.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || (command.Description ?? "").Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(command => new MenuEntry("/" + command.Name, command.Description ?? "", "/" + command.Name + " ", 0, 0)).ToList();
            // An empty list would still take the space between it and the filter.
            list.IsVisible = list.ItemCount > 0;
        }
        filter.TextChanged += (_, _) => Fill();
        list.PointerReleased += (_, _) =>
        {
            if (list.SelectedItem is not MenuEntry entry) return;
            input.Text = entry.Insert + (input.Text ?? "");
            input.CaretIndex = input.Text.Length;
            flyout.Hide();
            input.Focus();
        };
        Fill();
        var panel = ChatPopup.Container("ChatSkillsPopup", "Skills", filter, list);
        panel.Width = ComposerWidth;
        return panel;
    }

    private void ShowState(ChatHeader header)
    {
        status = header.Status;
        input.PlaceholderText = Placeholder();
        activity = header.Activity;
        ShowWorking(header.Status == ChatStatus.Running || activity is { Length: > 0 });
        ShowStats(header.Usage);
        ShowPie(header.Usage);
        UpdateSend();
        ApplyDensity(true);
    }

    // The extension's placeholder: waiting while a request is open, queueing while Claude works, else the plain invitation. The key-hint variants
    // ("Esc to focus or unfocus", "Esc to attach selected text") belong to keybindings tereditor does not have.
    internal string Placeholder() => bashMode ? "Run a shell command" : transcript.PendingCount > 0 ? (transcript.FirstPending() is ChatQuestionItem ? "Waiting for your answer…" : "Waiting for permission…") : Busy ? "Queue another message…" : $"Ask {env.Agent.Short} to edit…";

    private bool Busy => status is ChatStatus.Running or ChatStatus.AwaitingPermission;

    private void UpdateSend()
    {
        var empty = string.IsNullOrWhiteSpace(input.Text) && attachments.Count == 0;
        stop.IsVisible = Busy;
        sendMore.IsVisible = Busy;
        stop.Content = Ui.Text("\u25A0", Ui.Danger, 12);
        send.Content = Inherit("\u2191", 15);
        send.IsEnabled = !empty && status is not (ChatStatus.Failed or ChatStatus.Exited);
        Avalonia.Automation.AutomationProperties.SetName(send, bashMode ? "Run the command" : Busy ? "Queue the message until the turn ends" : "Send the message");
        Avalonia.Automation.AutomationProperties.SetName(stop, "Interrupt the turn");
    }

    internal static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";

    // The preview chip's picture is decoded small and off the UI thread, then set.
    private static async Task LoadThumbnail(byte[] data, Image target)
    {
        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = new MemoryStream(data);
                return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, 64);
            });
            Avalonia.Threading.Dispatcher.UIThread.Post(() => target.Source = bitmap);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
    }

    /// <summary>The most one pasted or attached image may weigh; a bigger one is refused with a message.</summary>
    internal const int MaxAttachmentBytes = 5 * 1024 * 1024;

    private readonly List<Task> attachmentLoads = [];
    private int pastedCount;

    private static string? MediaTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        _ => null
    };

    /// <summary>A file: a path the CLI reads, except an image or PDF, whose bytes are read here (off the UI thread) and sent inline.</summary>
    /// <summary>
    /// Writes a dragged absolute host path at the caret (over the selection), quoted like a mention when it has spaces or quotes, with
    /// a space after it; a space also goes before it when text touches the caret. Nothing is sent.
    /// </summary>
    internal void InsertPath(string path)
    {
        var text = TerminalFacts.QuoteAttachPath(path) + " ";
        var current = input.Text ?? "";
        var start = Math.Clamp(Math.Min(input.SelectionStart, input.SelectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(input.SelectionStart, input.SelectionEnd), start, current.Length);
        if (start == end) start = end = Math.Clamp(input.CaretIndex, 0, current.Length);
        if (start > 0 && !char.IsWhiteSpace(current[start - 1])) text = " " + text;
        input.Text = current[..start] + text + current[end..];
        input.CaretIndex = start + text.Length;
        input.Focus();
    }

    internal void AddAttachment(string path)
    {
        var name = path.Replace('\\', '/').Split('/')[^1];
        var mediaType = MediaTypeOf(path);
        // An image is a token in the box, like a pasted one; its bytes are read off the UI thread and the send waits for them.
        if (mediaType?.StartsWith("image/", StringComparison.Ordinal) == true)
        {
            if (LiveImages().Any(image => image.Item.Path == path)) return;
            if (AddImage(new ChatAttachment(name, path) { Kind = "image" }, mediaType) is { } number) attachmentLoads.Add(LoadImage(number, path, mediaType));
            return;
        }
        if (attachments.Any(item => item.Path == path)) return;
        var entry = new ChatAttachment(name, path) { Kind = mediaType is null ? null : mediaType.StartsWith("image/", StringComparison.Ordinal) ? "image" : "document" };
        attachments.Add(entry);
        RebuildAttachmentChips();
        if (mediaType is null) return;
        attachmentLoads.Add(LoadAttachment(entry, mediaType));
    }

    private async Task LoadAttachment(ChatAttachment entry, string mediaType)
    {
        try
        {
            var data = await Task.Run(() =>
            {
                if (new FileInfo(entry.Path).Length > MaxAttachmentBytes) throw new InvalidOperationException($"{entry.Name} is larger than {MaxAttachmentBytes / (1024 * 1024)} MB.");
                return File.ReadAllBytes(entry.Path);
            });
            var at = attachments.IndexOf(entry);
            if (at < 0) return;
            attachments[at] = entry with { Data = data, MediaType = mediaType };
            RebuildAttachmentChips();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            attachments.Remove(entry);
            RebuildAttachmentChips();
            env.Notify(PluginNotificationKind.Error, "Couldn't attach " + entry.Name, error.Message);
        }
    }

    /// <summary>Bytes from the clipboard (or a drop): kept inline, with a thumbnail chip, up to <see cref="MaxAttachmentBytes"/>.</summary>
    internal void AddPasted(byte[] data, string mediaType, string? name = null)
    {
        if (data.Length > MaxAttachmentBytes)
        {
            env.Notify(PluginNotificationKind.Error, "That image is too large to attach", $"{data.Length / (1024 * 1024)} MB; the most is {MaxAttachmentBytes / (1024 * 1024)} MB.");
            return;
        }
        if (mediaType.StartsWith("image/", StringComparison.Ordinal)) { AddImage(new ChatAttachment("", "") { Kind = "image", Data = data, MediaType = mediaType }, mediaType); return; }
        var extension = mediaType switch { "application/pdf" => "pdf", _ => mediaType.Split('/')[^1] };
        attachments.Add(new ChatAttachment(name ?? $"pasted-{++pastedCount}.{extension}", "") { Kind = "document", Data = data, MediaType = mediaType });
        RebuildAttachmentChips();
    }

    /// <summary>
    /// Keeps an image and puts its <c>[Image #N]</c> token at the caret, with a space on each side that needs one; returns its number, or null in bash mode
    /// (a shell command has no images).
    /// </summary>
    private int? AddImage(ChatAttachment image, string mediaType)
    {
        if (bashMode)
        {
            pasteNote.Text = "A shell command can't take an image.";
            pasteNote.IsVisible = true;
            return null;
        }
        var key = (workspaceId, chatId);
        var images = ImagePastes.TryGetValue(key, out var found) ? found : ImagePastes[key] = new PastedImages();
        var number = images.Add(image with { MediaType = mediaType }, input.Text ?? "");
        var text = input.Text ?? "";
        var start = Math.Min(input.SelectionStart, input.SelectionEnd);
        var end = Math.Max(input.SelectionStart, input.SelectionEnd);
        var lead = start > 0 && !char.IsWhiteSpace(text[start - 1]) ? " " : "";
        var trail = end < text.Length && char.IsWhiteSpace(text[end]) ? "" : " ";
        input.SelectedText = lead + PastedImages.Token(number) + trail;
        RebuildAttachmentChips();
        return number;
    }

    private async Task LoadImage(int number, string path, string mediaType)
    {
        var images = PastedPictures;
        try
        {
            var data = await Task.Run(() =>
            {
                if (new FileInfo(path).Length > MaxAttachmentBytes) throw new InvalidOperationException($"{Path.GetFileName(path)} is larger than {MaxAttachmentBytes / (1024 * 1024)} MB.");
                return File.ReadAllBytes(path);
            });
            if (images?.Item(number) is { } entry) images.Set(number, entry with { Data = data, MediaType = mediaType });
            RebuildAttachmentChips();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            RemoveImageToken(number);
            images?.Remove(number);
            env.Notify(PluginNotificationKind.Error, "Couldn't attach " + Path.GetFileName(path), error.Message);
        }
    }

    // Takes every token of an image out of the box (each with the space after it), so the image is not sent; one edit per token keeps Undo whole.
    private void RemoveImageToken(int number)
    {
        var text = input.Text ?? "";
        var spans = (PastedPictures?.Tokens(text) ?? []).Where(token => token.Number == number).Reverse().ToList();
        foreach (var (start, end, _) in spans)
        {
            input.SelectionStart = start;
            input.SelectionEnd = end < (input.Text ?? "").Length && input.Text![end] == ' ' ? end + 1 : end;
            input.SelectedText = "";
        }
        RebuildAttachmentChips();
    }

    private void RebuildAttachmentChips()
    {
        attachmentRow.Children.Clear();
        shownImages = ImageSignature();
        var shown = LiveImages().Select(image => (Number: (int?)image.Number, image.Item)).Concat(attachments.Select(item => (Number: (int?)null, item))).ToArray();
        attachmentRow.IsVisible = shown.Length > 0;
        ShowContextRow();
        foreach (var (number, item) in shown)
        {
            // Thumbnail and close mark keep their size; the name between them gives way, trimmed with an ellipsis (the chip's tooltip has it whole).
            var chip = new DockPanel { LastChildFill = true };
            if (item.Kind == "image")
            {
                var thumb = new Image { Width = 20, Height = 20, Stretch = Stretch.UniformToFill, Name = "ChatAttachmentPreview" };
                thumb.Margin = new Thickness(0, 0, 4, 0);
                DockPanel.SetDock(thumb, Dock.Left);
                chip.Children.Add(thumb);
                if (item.Data is { } bytes) _ = LoadThumbnail(bytes, thumb);
                else if (item.Path.Length > 0) _ = LoadThumbnail(item.Path, thumb);
            }
            var close = Ui.Text("×", Ui.Muted, 11);
            close.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(close, Dock.Right);
            chip.Children.Add(close);
            var label = Ui.Text(item.Name, Ui.Muted, 11);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.TextWrapping = TextWrapping.NoWrap;
            chip.Children.Add(label);
            var remove = TerminalFacts.ChipButton("ChatAttachment_" + item.Name, chip, "Remove " + (item.Path.Length > 0 ? item.Path : item.Name), () =>
            {
                if (number is { } picture) { RemoveImageToken(picture); return; }
                attachments.Remove(item);
                RebuildAttachmentChips();
            });
            remove.Background = Ui.Hover;
            attachmentRow.Children.Add(remove);
        }
        UpdateSend();
        ApplyDensity();
    }

    private static async Task LoadThumbnail(string path, Image target)
    {
        try { await LoadThumbnail(await File.ReadAllBytesAsync(path), target); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal async Task Submit()
    {
        if (bashMode) { await RunShell(); return; }
        var text = DraftText.Trim();
        if (text.Length == 0 && attachments.Count == 0)
        {
            if (!Busy) return;
            try { await env.Client.RequestAsync(ChatContract.Interrupt, key); }
            catch (Exception error) when (error is not OperationCanceledException) { env.Notify(PluginNotificationKind.Error, "Couldn't interrupt", ChatErrors.Text(error)); }
            return;
        }
        // An image still being read from disk is waited for, so it goes out with the message.
        if (attachmentLoads.Count > 0) { await Task.WhenAll(attachmentLoads.ToArray()); attachmentLoads.Clear(); }
        var pictures = LiveImages().Select(image => image.Item.Path.Length > 0 ? (image.Number, image.Item with { Data = null }) : image).ToList();
        var sent = Attachments.ToList();
        text = WithEditorContext(text, sent);
        await FlushDraft();
        if (await SendText(text, sent.Count > 0 ? sent : null, draft: true))
        {
            var history = Histories.TryGetValue((workspaceId, chatId), out var existing) ? existing : Histories[(workspaceId, chatId)] = [];
            if (text.Length > 0) { history.Add(new SentPrompt(text, pictures, ++sentOrder)); TrimRecalledImages(); RememberPrompt(text); }
            Navigators.Remove((workspaceId, chatId));
            input.Text = "";
            Pastes.Remove((workspaceId, chatId));
            ImagePastes.Remove((workspaceId, chatId));
            DraftImageStash.Remove((workspaceId, chatId));
            baseText = "";
            RememberSync();
            attachments.Clear();
            RebuildAttachmentChips();
        }
    }

    // Bash mode's Enter: the host runs the command and streams its card; the box goes back to messages, as the CLI's does.
    private async Task RunShell()
    {
        var command = (input.Text ?? "").Trim();
        if (command.Length == 0) return;
        try { await env.Client.RequestAsync(ChatContract.RunShell, new ChatShellParams(workspaceId, chatId, command)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            env.Notify(PluginNotificationKind.Error, "Couldn't run the command", ChatErrors.Text(error));
            return;
        }
        var history = ShellHistories.TryGetValue((workspaceId, chatId), out var existing) ? existing : ShellHistories[(workspaceId, chatId)] = [];
        history.Add(command);
        ShellNavigators.Remove((workspaceId, chatId));
        bashMode = false;
        shellPrevious = "";
        recalling = true;
        try { input.Text = ""; }
        finally { recalling = false; }
        ShowShellMode();
        Drafts[(workspaceId, chatId)] = "";
        UpdateMenu(); UpdateMentions();
    }

    /// <summary>Ends the running bash-mode command; its card settles with what it printed.</summary>
    internal async Task StopShell()
    {
        try { await env.Client.RequestAsync(ChatContract.StopShell, key); }
        catch (Exception error) when (error is not OperationCanceledException) { env.Notify(PluginNotificationKind.Error, "Couldn't stop the command", ChatErrors.Text(error)); }
    }

    // While a turn runs the host queues the message and marks its item; the composer does not wait.
    private async Task<bool> SendText(string text, IReadOnlyList<ChatAttachment>? files, bool draft = false, bool now = false)
    {
        try
        {
            await env.Client.RequestAsync(ChatContract.Send, new ChatSendParams(workspaceId, chatId, text) { Attachments = files, DraftRevision = draft && draftSync ? hostRevision : null, ClientId = clientId, Now = now });
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Another client sent this draft first: a quiet note, and its clearing of the draft empties the box.
            if (error.Message.Contains(ChatContract.AlreadySent, StringComparison.Ordinal))
            {
                pasteNote.Text = ChatContract.AlreadySent;
                pasteNote.IsVisible = true;
                return false;
            }
            env.Notify(PluginNotificationKind.Error, "Couldn't send the message", ChatErrors.Text(error));
            return false;
        }
    }

    private void InputKeyDown(object? sender, KeyEventArgs e)
    {
        // A key the input method is handling (a composition being confirmed with Enter) is never a send.
        if (e.Key == Key.ImeProcessed) return;
        if (menu.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Down: StepMenu(1); e.Handled = true; return;
                case Key.Up: StepMenu(-1); e.Handled = true; return;
                case Key.Tab or Key.Enter: AcceptMenu(); e.Handled = true; return;
                case Key.Escape: menu.IsOpen = false; e.Handled = true; return;
            }
        }
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && Navigator.Escape() is { Step: not InputHistoryStep.None } restored) { ApplyHistoryMove(restored, e); return; }
        if (bashMode && e.Key == Key.Escape) { LeaveShellMode(); e.Handled = true; return; }
        if (bashMode && e.Key == Key.Back && string.IsNullOrEmpty(input.Text) && e.KeyModifiers == KeyModifiers.None) { LeaveShellMode(); e.Handled = true; return; }
        // Backspace and Delete next to a pasted-text or image token remove the whole token.
        if (e.Key is Key.Back or Key.Delete && e.KeyModifiers == KeyModifiers.None && RemovePastedToken(e.Key == Key.Back)) { e.Handled = true; return; }
        // Paste is ours, before the box sees it: a clipboard may hold an image or files and no text at all, which the box would silently ignore.
        // Text-only clipboards are inserted below; everything else becomes attachments. With Shift, Cmd+V (Ctrl+V) pastes big text plainly.
        if (e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.V or Key.Insert)) ResetPasteAgain();
        if (e.Key == Key.V && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) || e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift)
        {
            e.Handled = true;
            _ = PasteAttachments(plain: e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            return;
        }
        var primary = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (e.Key == Key.Enter && SendsOnKeys(primary, e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            _ = Submit();
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None) { ApplyHistory(e); return; }
    }

    private void ApplyHistory(KeyEventArgs e)
    {
        var prompts = bashMode ? new List<SentPrompt>() : RecentPrompts();
        var history = bashMode ? (ShellHistories.GetValueOrDefault((workspaceId, chatId)) ?? []) : prompts.ConvertAll(prompt => prompt.Text);
        var text = input.Text ?? "";
        var move = e.Key == Key.Up
            ? Navigator.Up(text, input.SelectionStart, input.SelectionEnd, input.CaretIndex, OnEdgeLine(true), history)
            : Navigator.Down(text, input.CaretIndex, OnEdgeLine(false), history);
        ApplyHistoryMove(move, e, prompts);
    }

    private void ApplyHistoryMove(InputHistoryMove move, KeyEventArgs e, IReadOnlyList<SentPrompt>? prompts = null)
    {
        if (move.Step == InputHistoryStep.None) return;
        e.Handled = true;
        switch (move.Step)
        {
            case InputHistoryStep.CaretToStart: input.SelectionStart = input.SelectionEnd = input.CaretIndex = 0; break;
            case InputHistoryStep.CaretToEnd: input.SelectionStart = input.SelectionEnd = input.CaretIndex = (input.Text ?? "").Length; break;
            default:
                if (!bashMode) ShowRecalledPictures(move, prompts ?? []);
                recalling = true;
                try { input.Text = move.Text; }
                finally { recalling = false; }
                input.SelectionStart = move.SelectionStart;
                input.SelectionEnd = move.SelectionEnd;
                input.CaretIndex = move.SelectionEnd;
                if (!bashMode)
                {
                    RebuildAttachmentChips();
                    if (move.Index >= 0) NoteMissingImages();
                }
                break;
        }
    }

    // A recalled message brings its own images back under their numbers; the draft's images wait beside them until Esc or Down past the newest entry.
    private void ShowRecalledPictures(InputHistoryMove move, IReadOnlyList<SentPrompt> prompts)
    {
        var key = (workspaceId, chatId);
        if (move.Index < 0)
        {
            if (!DraftImageStash.Remove(key, out var draft)) return;
            if (draft is null) ImagePastes.Remove(key); else ImagePastes[key] = draft;
            return;
        }
        DraftImageStash.TryAdd(key, ImagePastes.GetValueOrDefault(key));
        var images = ImagePastes[key] = PastedImages.Recalled(prompts[move.Index].Images);
        foreach (var (number, item) in prompts[move.Index].Images)
            if (item.Data is null && item.Path.Length > 0) attachmentLoads.Add(ReloadImage(images, number, item));
    }

    // A recalled image that came from a file: its bytes are read again, and a send waits for them. One whose file is gone is no longer kept.
    private async Task ReloadImage(PastedImages images, int number, ChatAttachment item)
    {
        byte[]? data = null;
        try { data = await Task.Run(() => new FileInfo(item.Path).Length <= MaxAttachmentBytes ? File.ReadAllBytes(item.Path) : null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (data is null) images.Remove(number);
        else images.Set(number, item with { Data = data });
        // Another message may have been recalled meanwhile: the box then shows that one's images.
        if (!ReferenceEquals(PastedPictures, images)) return;
        RebuildAttachmentChips();
        if (data is null) NoteMissingImages();
    }

    // A recalled pointer whose image is gone is plain text, and the composer says so; a recall that has none clears that note.
    private void NoteMissingImages()
    {
        const string note = "Some images are no longer kept. Their pointers are plain text.";
        IReadOnlyList<int>? missing = PastedPictures?.Unkept(input.Text ?? "");
        if (missing is { Count: > 0 })
        {
            pasteNote.Text = note;
            pasteNote.IsVisible = true;
        }
        else if (pasteNote.Text == note) pasteNote.IsVisible = false;
    }

    // Recalled images stay under the budget across all chats: the oldest go first, and their pointers recall as plain text with a note.
    private static void TrimRecalledImages()
    {
        static long Bytes(SentPrompt prompt) => prompt.Images.Sum(image => (long)(image.Item.Data?.Length ?? 0));
        var kept = Histories.Values.SelectMany(history => history).Where(prompt => prompt.Images.Count > 0).ToList();
        var total = kept.Sum(Bytes);
        foreach (var prompt in kept.OrderBy(prompt => prompt.Order))
        {
            if (total <= RecalledImageBudget) break;
            total -= Bytes(prompt);
            foreach (var history in Histories.Values)
            {
                var index = history.FindIndex(entry => ReferenceEquals(entry, prompt));
                if (index >= 0) history[index] = prompt with { Images = [] };
            }
        }
    }

    private const int RecentLimit = 30;
    private ComposerPreferences? composerPreferences;

    internal sealed record ComposerPreferences(bool EnterSends, IReadOnlyList<string> Recents, string? Destination = null)
    {
        public static ComposerPreferences Parse(string? json)
        {
            if (string.IsNullOrEmpty(json)) return new(true, []);
            try { return System.Text.Json.JsonSerializer.Deserialize(json, ChatUIJson.Default.ComposerPreferences) is { } read ? read with { Recents = read.Recents ?? [] } : new(true, []); }
            catch (System.Text.Json.JsonException) { return new(true, []); }
        }
    }

    private ComposerPreferences Composer => composerPreferences ??= ComposerPreferences.Parse(env.ComposerPreference.Get());

    private void SaveComposer(ComposerPreferences next)
    {
        composerPreferences = next;
        env.ComposerPreference.Set(System.Text.Json.JsonSerializer.Serialize(next, ChatUIJson.Default.ComposerPreferences));
    }

    /// <summary>Whether Enter with these modifiers sends: by default Enter sends and Shift+Enter breaks the line; with the option off, Ctrl or Cmd+Enter sends.</summary>
    internal bool SendsOnKeys(bool primary, bool shift) => Composer.EnterSends ? !shift : primary;

    internal bool EnterSends => Composer.EnterSends;

    /// <summary>The chips the user can hide, in the order the popup lists them, with the icon each wears there.</summary>
    internal static readonly (string Key, string Label, string Icon)[] ConfigurableChips =
    [
        (ChatChips.Environment, "Environment", "stack"), (ChatChips.Cwd, "Working directory", "folder"), (ChatChips.Ide, "IDE context", "code"),
        (ChatChips.Chrome, "Chrome", "chrome"), (ChatChips.Attach, "Attach file", "attachment"), (ChatChips.Mode, "Permission mode", "shield"), (ChatChips.Context, "Context usage", "barChartBox"), (ChatChips.Usage, "Token spending", "coins")
    ];

    /// <summary>The chips this chat's agent can show, in the popup's order.</summary>
    internal IEnumerable<(string Key, string Label, string Icon)> OfferedChips => ConfigurableChips.Where(chip => env.Agent.Chips.Contains(chip.Key));

    /// <summary>The chips the user hid in this agent's chats: the host's value, which already holds a save still on its way.</summary>
    private IReadOnlyList<string> HiddenChips => env.ChipChoices.Hidden(workspaceId, chatId) ?? ChatChips.DefaultHidden;

    /// <summary>Whether a chip shows: the agent can show it and the user did not hide it.</summary>
    internal bool ChipShown(string key) => env.Agent.Chips.Contains(key) && !HiddenChips.Contains(key);

    internal void SetChipShown(string key, bool shown)
    {
        if (!env.Agent.Chips.Contains(key) || ChipShown(key) == shown) return;
        var hidden = HiddenChips.Where(other => other != key).ToList();
        if (!shown) hidden.Add(key);
        _ = SaveChipChoice(hidden);
        // The store reads the write at once; the broadcast that follows refreshes every other chat of the agent the same way.
        ApplyChipChoice();
    }

    private async Task SaveChipChoice(IReadOnlyList<string> hidden)
    {
        try { await env.ChipChoices.SaveAsync(workspaceId, chatId, hidden); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            env.Notify(PluginNotificationKind.Error, "Couldn't save the chip choice", ChatErrors.Text(error));
            ApplyChipChoice();
        }
    }

    private IDisposable? chipWatch;
    private bool syncingChipToggles;

    // Another chat or client changed the choice, or the host answered: the chips and an open popup follow it.
    private void WatchChipChoice() => chipWatch ??= env.ChipChoices.Watch(workspaceId, chatId, () => Dispatcher.UIThread.Post(ApplyChipChoice));

    private void UnwatchChipChoice()
    {
        chipWatch?.Dispose();
        chipWatch = null;
    }

    // The chips rebuild only when the choice (or something else they show) changed: the signature holds the hidden set.
    private void ApplyChipChoice()
    {
        if (ChipSettingsFlyout?.Content is Control popup)
        {
            syncingChipToggles = true;
            try { foreach (var box in popup.GetLogicalDescendants().OfType<CheckBox>()) if (box.Name?.StartsWith("ChatChipToggle_", StringComparison.Ordinal) == true) box.IsChecked = ChipShown(box.Name["ChatChipToggle_".Length..]); }
            finally { syncingChipToggles = false; }
        }
        if (transcript.Header is { } header)
        {
            RebuildChips(header);
            ShowStats(header.Usage);
            ShowPie(header.Usage);
        }
    }

    /// <summary>The gear chip's popup: one check per chip this agent can show. It stays open while the user toggles; each change applies at once.</summary>
    internal Control BuildChipSettings()
    {
        var list = new StackPanel { Spacing = 2 };
        foreach (var (key, label, icon) in OfferedChips)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(Ui.Icon(icon, Ui.Muted, 14));
            row.Children.Add(Ui.Text(label, Ui.TextBrush, 13));
            var box = new CheckBox { Name = "ChatChipToggle_" + key, Content = row, IsChecked = ChipShown(key) };
            box.IsCheckedChanged += (_, _) => { if (!syncingChipToggles) SetChipShown(key, box.IsChecked == true); };
            list.Children.Add(box);
        }
        return ChatPopup.Container("ChatChipSettings", "Chips under the input", list);
    }

    internal Flyout? ChipSettingsFlyout { get; private set; }

    // It opens by the gear but is pinned to the view: a toggle reflows the chips and moves the gear, the popup stays under the pointer.
    // A click on the gear while its popup shows closes it.
    private void ShowChipSettings()
    {
        if (ChipSettingsFlyout is { IsOpen: true } open) { open.Hide(); return; }
        var flyout = new Flyout { Placement = PlacementMode.Custom, Content = BuildChipSettings() };
        ChipSettingsFlyout = flyout;
        ChatPopup.ShowPinned(flyout, gear!, this);
    }

    internal void SetEnterSends(bool value) => SaveComposer(Composer with { EnterSends = value });

    // Upstream's recent prompts: this chat's own sends, then those of earlier chats, newest last, remembered between sessions.
    private List<SentPrompt> RecentPrompts()
    {
        var own = Histories.TryGetValue((workspaceId, chatId), out var history) ? history : [];
        return [.. Composer.Recents.Where(prompt => !own.Any(entry => entry.Text == prompt)).Select(prompt => new SentPrompt(prompt, [], 0)), .. own];
    }

    private void RememberPrompt(string text)
    {
        if (text.Length == 0) return;
        var recents = Composer.Recents.Where(prompt => prompt != text).Append(text).ToList();
        SaveComposer(Composer with { Recents = recents.Skip(Math.Max(0, recents.Count - RecentLimit)).ToList() });
    }

    // The send button's menu while a turn runs, as upstream's send options: queue behind the turn, or stop it and send now.
    private void ShowSendMenu()
    {
        var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedRight };
        flyout.Content = BuildSendOptions(flyout);
        ChatPopup.Show(flyout, sendMore);
    }

    internal Control BuildSendOptions(Flyout flyout)
    {
        var options = new StackPanel { Spacing = 2 };
        Button Option(string name, string title, string meaning, Action run)
        {
            var body = new StackPanel();
            body.Children.Add(Ui.Text(title, Ui.TextBrush, 13));
            body.Children.Add(Ui.Text(meaning, Ui.Muted, 11));
            var button = new Button { Name = name, Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            button.Click += (_, _) => { flyout.Hide(); run(); };
            return button;
        }
        options.Children.Add(Option("ChatSendQueue", "Queue", "Runs after the agent finishes.", () => _ = Submit()));
        options.Children.Add(Option("ChatSendNow", "Stop and send", "Interrupts the turn, then sends this message.", () => _ = InterruptThenSend()));
        var enter = new CheckBox { Name = "ChatEnterSends", Content = "Enter sends (Shift+Enter breaks the line)", IsChecked = Composer.EnterSends };
        enter.IsCheckedChanged += (_, _) => SetEnterSends(enter.IsChecked == true);
        options.Children.Add(enter);
        var panel = ChatPopup.Container("ChatSendOptions", "Send options", options);
        panel.MinWidth = 280;
        return panel;
    }

    internal async Task InterruptThenSend()
    {
        await Interrupt();
        await Submit();
    }

    private Button sendMore = null!;
    private bool compact;
    private int densityLevel;
    private double densityWidth;
    private Panel inputControls = null!;
    private Panel footerLeft = null!, footerRight = null!, footerPanel = null!;

    internal bool Compact => compact;
    internal int DensityLevel => densityLevel;

    /// <summary>The spacing the composer uses everywhere: one step between neighbours, one inset around the footer.</summary>
    internal static class Space
    {
        public const double Gap = 4;
        public const double Inset = 6;
        public const double ControlHeight = 28;
    }

    /// <summary>The "+" menu: Past conversations, Skills, the command menu, the IDE switch and the MCP servers. The IDE switch is also a footer chip while there is room.</summary>
    internal ContextMenu BuildPlusMenu()
    {
        var header = transcript.Header;
        var menu = ChatPopup.Menu("ChatPlusMenu");
        // A row runs once the menu has closed and handed focus back, so the popup it opens or the focus it moves to the input stays.
        MenuItem Row(string name, string icon, string label, string? detail, Action run, string? tip = null, bool submenu = false) =>
            ChatPopup.Item(name, label, () => Dispatcher.UIThread.Post(run, DispatcherPriority.Background), detail, tip ?? (detail is { Length: > 0 } ? label + "\n" + detail : label), Ui.Icon(icon, Ui.Muted, 12), submenu, chevronSlot: true);
        if (header?.NoResume != true) menu.Items.Add(Row("ChatSessions", "list", "Past conversations", "Resume a session", () => _ = ShowSessions(), submenu: true));
        menu.Items.Add(Row("ChatHistory", "search", "Search history", "Prompts and conversation", ShowHistory, submenu: true));
        menu.Items.Add(Row("ChatSkills", "sparkling", "Skills", null, ShowSkills, submenu: true));
        menu.Items.Add(Row("ChatCommandMenu", "terminal", "Command menu", "Slash commands", () =>
        {
            var text = input.Text ?? "";
            if (!text.StartsWith('/')) input.Text = "/" + text;
            input.Focus();
            input.CaretIndex = 1;
        }, tip: "Show command menu (/)"));
        // A check row: the check sits in the icon slot, so it lines up with the other rows.
        menu.Items.Add(ChatPopup.CheckItem("TerminalIdeContextToggle", "IDE context", ide, () => _ = ToggleIde(), tip: ide ? "Stop sending IDE context to this session" : "Send IDE context to this session"));
        if (header is { McpServers.Count: > 0 })
        {
            var down = header.McpServers.Count(server => server.Status is not ("connected" or "ok"));
            menu.Items.Add(Row("TerminalAgentFact_mcp", "server", "MCP servers", down > 0 ? $"{header.McpServers.Count} ({down} down)" : header.McpServers.Count.ToString(),
                () => { }, tip: string.Join("\n", header.McpServers.Select(server => $"{server.Name} \u2014 {server.Status}"))));
        }
        AddDebugRow(menu);
        return menu;
    }

    // The levels, in the order things give way as the measured width shrinks: 1 the usage line goes, 2 the values shorten ("default effort" is
    // "default", "Accept edits" is "edits"), 3 the working time goes, 4 nothing more. Send, Stop and the model stay; the facts wrap into a second row instead of going.
    private const int LastDensity = 4;

    private void SetDensity(int level)
    {
        if (level == densityLevel) return;
        densityLevel = level;
        compact = level >= 2;
        hint.IsVisible = level < 1 && hint.Text is { Length: > 0 } && ChipShown("usage");
        working.IsVisible = workingActive && level < 3;
        if (transcript.Header is { } header) { chipSignature = ""; RebuildChips(header); }
        UpdateSend();
    }

    // The footer row, and the controls at the right of the input (shell padding and a sliver of input around them), whichever needs more.
    private double FooterNeeds() => Math.Max(inputControls.DesiredSize.Width + 24 + 40, FooterRowNeeds());

    private double FooterRowNeeds() => footerLeft.DesiredSize.Width + (densityLevel < 2 || chips.Children.Count == 0 ? footerRight.DesiredSize.Width : chips.Children.Max(chip => chip.DesiredSize.Width)) + (hint.IsVisible ? hint.DesiredSize.Width : 0) + 2 * Space.Gap;

    private bool applyingDensity;

    /// <summary>How much wider than a width where a level did not fit the view must be before it relaxes back to that level: a drag back and forth over a boundary must not flip the chips.</summary>
    internal const double RelaxMargin = 28;

    // The widest view at which each level was found not to fit. A freshly rebuilt footer can measure smaller than the settled one (icons and
    // templates arrive later), so a relax cannot trust its own measurement alone: it also needs the view to be wider than the width that shrank it.
    private readonly double[] failedAt = new double[LastDensity + 1];

    /// <summary>Finds the lowest level that fits. A header push only ever raises the level; a wider view, or a smaller footer, tries from the start, but a wider view relaxes only to a level that fits and that failed at least <see cref="RelaxMargin"/> narrower.</summary>
    private void ApplyDensity(bool relax = false)
    {
        if (applyingDensity || footerPanel is null || ZoomedWidth <= 0) return;
        applyingDensity = true;
        try
        {
            var available = ZoomedWidth - 24 - 2 * Space.Inset;
            var wider = !relax && ZoomedWidth > densityWidth + 0.5;
            var from = relax || wider ? 0 : densityLevel;
            var held = densityLevel;
            if (relax) Array.Clear(failedAt);
            densityWidth = ZoomedWidth;
            for (var level = from; level <= LastDensity; level++)
            {
                SetDensity(level);
                footerLeft.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                footerRight.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                inputControls.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var relaxing = wider && level < held;
                var room = relaxing ? available - RelaxMargin : available;
                var fits = FooterNeeds() <= room
                    && (!relaxing || ZoomedWidth >= failedAt[level] + RelaxMargin);
                if (fits) break;
                if (!relaxing && level < LastDensity) failedAt[level] = Math.Max(failedAt[level], ZoomedWidth);
            }
        }
        finally { applyingDensity = false; }
    }

    /// <summary>
    /// What a paste does, in this order: files become attachments, an image (Avalonia reads PNG and, on macOS, TIFF) becomes a PNG attachment,
    /// and text is inserted where the caret is. Every paste path (the key, Shift+Insert and the box's own Paste menu) comes here.
    /// Big text goes in as a pasted-text token unless <paramref name="plain"/> is set or the box is in bash mode.
    /// </summary>
    internal async Task PasteAttachments(bool plain = false)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            var files = await Avalonia.Input.Platform.ClipboardExtensions.TryGetFilesAsync(clipboard);
            if (files is { Length: > 0 })
            {
                foreach (var file in files)
                    if (file.Path is { IsAbsoluteUri: true, IsFile: true } uri && uri.LocalPath is { Length: > 0 } path) AddAttachment(path);
                return;
            }
            if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetBitmapAsync(clipboard) is { } bitmap)
            {
                using (bitmap)
                {
                    var png = await Task.Run(() =>
                    {
                        using var stream = new MemoryStream();
                        bitmap.Save(stream, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                        return stream.ToArray();
                    });
                    AddPasted(png, "image/png");
                }
                return;
            }
            if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) is { Length: > 0 } text) { InsertPasted(text, plain); return; }
            // Nothing the box can use: say what the clipboard did hold, so a failure can be told from an empty clipboard.
            var formats = (await Avalonia.Input.Platform.ClipboardExtensions.GetDataFormatsAsync(clipboard)).Select(format => format.Identifier).ToList();
            pasteNote.Text = formats.Count == 0 ? "Nothing to paste. The clipboard is empty." : "Nothing to paste. The clipboard has: " + string.Join(", ", formats);
            pasteNote.IsVisible = true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            env.Notify(PluginNotificationKind.Error, "Couldn't attach the pasted content", ChatErrors.Text(error));
        }
    }

    /// <summary>How long after a paste that collapsed the same paste shortcut, pressed again, pastes the text in full.</summary>
    internal static TimeSpan PasteAgainWindow = TimeSpan.FromSeconds(3);

    /// <summary>The name of the paste shortcut's command key for the hint: Cmd where the command key is Meta, Ctrl elsewhere.</summary>
    internal static string PasteKeyName(KeyModifiers command) => command.HasFlag(KeyModifiers.Meta) ? "Cmd" : "Ctrl";

    // The last paste that collapsed to a token: the box as it was left, the token's span and the clipboard text, until the window ends.
    private (string Box, int Start, int End, string Clip, long Tick)? collapsedPaste;

    /// <summary>Puts pasted text at the caret: big text as a token (its text kept for the send), the rest as it is. The same paste again right after a token puts the text in full.</summary>
    private void InsertPasted(string text, bool plain)
    {
        var again = collapsedPaste;
        ResetPasteAgain();
        if (again is { } last && !plain && !bashMode && text == last.Clip && Environment.TickCount64 - last.Tick <= PasteAgainWindow.TotalMilliseconds
            && input.Text == last.Box && input.SelectionStart == input.SelectionEnd && input.CaretIndex == last.End)
        {
            input.SelectionStart = last.Start;
            input.SelectionEnd = last.End;
            input.SelectedText = text;
            return;
        }
        if (plain || bashMode || !PastedTexts.Collapses(text)) { input.SelectedText = text; return; }
        var key = (workspaceId, chatId);
        var pastes = Pastes.TryGetValue(key, out var found) ? found : Pastes[key] = new PastedTexts();
        var start = Math.Min(input.SelectionStart, input.SelectionEnd);
        var token = pastes.Add(text);
        input.SelectedText = token;
        var tick = Environment.TickCount64;
        collapsedPaste = (input.Text ?? "", start, start + token.Length, text, tick);
        if (OperatingSystem.IsAndroid()) return;
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        var name = PasteKeyName(command);
        var lines = PastedTexts.Lines(text);
        var hint = $"Press {name}+V again to paste {(lines == 1 ? "all of it" : $"all {lines} lines")}. {name}+Shift+V pastes plain text.";
        pasteHint = pasteNote.Text = hint;
        pasteNote.IsVisible = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (collapsedPaste is { } now && now.Tick == tick) ResetPasteAgain();
        }, PasteAgainWindow);
    }

    private string? pasteHint;

    // Ends the double-paste window and takes its hint off the note.
    private void ResetPasteAgain()
    {
        collapsedPaste = null;
        if (pasteHint is null) return;
        if (pasteNote.Text == pasteHint) pasteNote.IsVisible = false;
        pasteHint = null;
    }

    /// <summary>Removes the whole pasted-text or image token before the caret (Backspace) or after it (Delete); false when there is none.</summary>
    private bool RemovePastedToken(bool back)
    {
        if (input.SelectionStart != input.SelectionEnd) return false;
        var caret = input.CaretIndex;
        foreach (var (start, end, _) in AllTokens(input.Text ?? "").ToList())
        {
            if (back ? start < caret && caret <= end : start <= caret && caret < end)
            {
                input.SelectionStart = start;
                input.SelectionEnd = end;
                input.SelectedText = "";
                return true;
            }
        }
        return false;
    }

    private int lastCaret;

    // The caret never rests inside a token: moving right it goes to the token's end, moving left (or clicked in) to its start.
    // A selection is left alone, so Shift+arrows still select; a selection that cuts a token makes it plain text when edited.
    private void SnapCaret()
    {
        var caret = input.CaretIndex;
        var previous = lastCaret;
        lastCaret = caret;
        if (collapsedPaste is { } pasted && caret != pasted.End) ResetPasteAgain();
        if (input.SelectionStart != input.SelectionEnd || AllTokens(input.Text ?? "").Where(token => token.Start <= caret && caret <= token.End).Select(token => ((int Start, int End, int Number)?)token).FirstOrDefault() is not { } token || caret == token.Start || caret == token.End) return;
        var target = caret > previous && previous >= token.Start ? token.End : token.Start;
        input.SelectionStart = input.SelectionEnd = input.CaretIndex = lastCaret = target;
    }

    /// <summary>Puts back the text of the token at the caret, or of every token when the caret is on none; false when the box has no token.</summary>
    internal bool ExpandPasted()
    {
        if (Pasted is not { } pastes) return false;
        var text = input.Text ?? "";
        var tokens = pastes.Tokens(text).ToList();
        if (tokens.Count == 0) return false;
        var caret = input.CaretIndex;
        var chosen = tokens.Where(token => token.Start <= caret && caret <= token.End).Take(1).ToList() is { Count: > 0 } at ? at : tokens;
        // From the last to the first, so the earlier spans stay where they are.
        for (var index = chosen.Count - 1; index >= 0; index--)
        {
            input.SelectionStart = chosen[index].Start;
            input.SelectionEnd = chosen[index].End;
            input.SelectedText = pastes.Text(chosen[index].Number) ?? "";
        }
        return true;
    }

    // The box's own menu, with a plain paste and the way back from a token.
    private MenuFlyout InputMenu()
    {
        MenuItem Item(string name, string header, Action action)
        {
            var item = new MenuItem { Name = name, Header = header };
            item.Click += (_, _) => action();
            return item;
        }
        var cut = Item("ChatInputCut", "Cut", () => input.Cut());
        var copy = Item("ChatInputCopy", "Copy", () => input.Copy());
        var paste = Item("ChatInputPaste", "Paste", () => _ = PasteAttachments());
        var plain = Item("ChatInputPastePlain", "Paste as plain text", () => _ = PasteAttachments(plain: true));
        var expand = Item("ChatExpandPasted", "Expand pasted text", () => ExpandPasted());
        var flyout = new MenuFlyout { Placement = PlacementMode.Pointer, Items = { cut, copy, paste, plain, expand } };
        flyout.Opening += (_, _) =>
        {
            cut.IsEnabled = input.CanCut;
            copy.IsEnabled = input.CanCopy;
            paste.IsEnabled = plain.IsEnabled = input.CanPaste;
            expand.IsVisible = Pasted is { } pastes && pastes.Tokens(input.Text ?? "").Any();
        };
        return flyout;
    }

    private bool OnEdgeLine(bool up)
    {
        var text = input.Text ?? "";
        var caret = Math.Clamp(input.CaretIndex, 0, text.Length);
        if (input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.TextLayout is { TextLines.Count: > 0 } layout)
        {
            // Soft-wrapped lines count: the caret must sit on the first (Up) or last (Down) visual line.
            var line = layout.GetLineIndexFromCharacterIndex(caret, caret == text.Length);
            return up ? line <= 0 : line >= layout.TextLines.Count - 1;
        }
        return up ? text.IndexOf('\n') is var first && (first < 0 || caret <= first) : text.LastIndexOf('\n') is var last && caret > last;
    }

    /// <summary>The widest the past-conversations flyout is, whatever the window.</summary>
    internal const double MenuMaxWidth = 640;
    private const double MenuNameWidth = 168, MenuRowHeight = ChatPopup.RowHeight;

    private Border menuFrame = null!;
    internal Border MenuFrame => menuFrame;
    internal const Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment MenuConstraintAdjustment = Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideX | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.FlipY;
    internal Popup MenuPopup => menu;

    // One row per entry, one line each: the name in a column of its own, the description after it, ellipsized and muted, the whole text in a
    // tooltip and the accessible name. A section title is a small muted label with room above it. The list virtualizes, so only the rows in
    // view exist however many commands there are.
    internal static ListBox MenuList(string name)
    {
        var list = ChatPopup.Rows(new ListBox { Name = name });
        list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<MenuEntry>((entry, _) => entry is null ? null : entry.IsHeader ? MenuHeader(entry) : MenuRow(entry), false);
        Avalonia.Controls.ScrollViewer.SetHorizontalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        return list;
    }

    private static Control MenuHeader(MenuEntry entry) => new TextBlock
    {
        Text = entry.Label.ToUpperInvariant(),
        FontSize = 10,
        FontWeight = FontWeight.SemiBold,
        Foreground = Ui.Muted,
        IsHitTestVisible = false,
        // At the top, the space above (frame and row) equals the frame and row inset at the sides; a message alone has the same below.
        Margin = entry.IsFirst ? new Thickness(0, ChatPopup.RowInset - ChatPopup.RowPadding.Top, 0, entry.Label == NoCommands ? ChatPopup.RowInset - ChatPopup.RowPadding.Bottom : 2)
            : new Thickness(0, Space.Inset + Space.Gap, 0, 2),
        MaxLines = 1,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Control MenuRow(MenuEntry entry)
    {
        var detail = entry.Detail.ReplaceLineEndings(" ");
        var row = new Grid { Height = MenuRowHeight, ColumnDefinitions = new ColumnDefinitions(detail.Length > 0 ? $"{MenuNameWidth},*" : "*"), ColumnSpacing = Space.Inset };
        row.Children.Add(new TextBlock { Text = entry.Label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush, MaxLines = 1, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (detail.Length > 0)
        {
            var description = new TextBlock { Text = detail, FontSize = 11, Foreground = Ui.Muted, MaxLines = 1, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(description, 1);
            row.Children.Add(description);
        }
        var full = detail.Length > 0 ? entry.Label + "\n" + entry.Detail : entry.Label;
        ToolTip.SetTip(row, full);
        Avalonia.Automation.AutomationProperties.SetName(row, full.ReplaceLineEndings(" "));
        return row;
    }

    // The composer box's width; before the first layout, the chat's width less the composer's side margins.
    private double ComposerWidth => composerShell.Bounds.Width > 0 ? composerShell.Bounds.Width : Math.Max(240, ZoomedWidth - 24);

    // The menu is as wide as the composer and no taller than two fifths of the chat.
    private void SizeMenu()
    {
        menuFrame.Width = ComposerWidth;
        menuList.MaxHeight = Math.Max(96, Bounds.Height * 0.4 - 2 * (ChatPopup.ContainerPadding.Top + 1));
    }

    // Section titles are never chosen: the selection moves over them.
    private void StepMenu(int step)
    {
        var at = menuList.SelectedIndex;
        for (var next = at + step; next >= 0 && next < menuList.ItemCount; next += step)
            if (menuList.Items[next] is MenuEntry { IsHeader: false }) { menuList.SelectedIndex = next; return; }
    }

    private void AcceptMenu()
    {
        if (menuList.SelectedItem is not MenuEntry { IsHeader: false } entry) return;
        var text = input.Text ?? "";
        input.Text = text[..entry.From] + entry.Insert + text[entry.To..];
        input.CaretIndex = entry.From + entry.Insert.Length;
        input.Focus();
        if (entry.Continue) { UpdateMenu(); return; }
        menu.IsOpen = false;
        entry.Run?.Invoke();
    }

    private const string NoCommands = "No matching commands";

    /// <summary>The sections of the slash menu, in the extension's order; sections the host names that are not here follow Slash Commands.</summary>
    internal static readonly string[] SlashSections = ["Context", "Model", "Customize", "Settings", "Slash Commands", "Support", "MCP servers"];

    // Built-in actions are only those tereditor can honestly do: attach a file, resume or start a conversation, switch the model, open the docs.
    private List<MenuEntry> SlashEntries(ChatHeader header, string query, int from, int to)
    {
        bool Matches(string label, string? detail = null) => label.Contains(query, StringComparison.OrdinalIgnoreCase);
        var groups = new Dictionary<string, List<MenuEntry>>();
        void Add(string section, MenuEntry entry)
        {
            if (!groups.TryGetValue(section, out var list)) groups[section] = list = [];
            list.Add(entry);
        }
        void Action(string section, string label, string detail, Action run)
        {
            if (Matches(label)) Add(section, new MenuEntry(label, detail, "", from, to) { Run = run });
        }
        Action("Context", "Attach file\u2026", "Upload a file to include in conversation", () => _ = AttachFromPicker());
        if (header.NoResume != true) Action("Context", "Resume conversation", "Continue a previous conversation", () => _ = ShowSessions());
        Action("Context", "New conversation", "Open a new conversation in a new tab or the sidebar", () => _ = StartAnother(env.Agent.Name, null));
        Action("Model", "Switch model\u2026", header.Model is { } model ? ModelLabel(model, header) : "", () => chips.Children.OfType<Button>().FirstOrDefault(chip => chip.Name == "TerminalAgentFact_model")?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        if (env.Agent.HelpUrl is { } helpUrl) Action("Support", "View help docs", "", () => OpenUrl(helpUrl));
        foreach (var command in header.Commands.Where(command => Matches(command.Name)).OrderBy(command => !command.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)))
            Add(command.Section, new MenuEntry("/" + command.Name, string.Join("  ", new[] { command.ArgumentHint, command.Description }.Where(part => !string.IsNullOrEmpty(part))), "/" + command.Name + " ", from, to));
        foreach (var server in header.McpServers.Where(server => Matches(server.Name)))
            Add("MCP servers", new MenuEntry(server.Name, server.Status, "", from, to) { Run = () => { } });
        var entries = new List<MenuEntry>();
        foreach (var section in SlashSections.Take(5).Concat(groups.Keys.Except(SlashSections)).Concat(SlashSections.Skip(5)))
            if (groups.TryGetValue(section, out var list) && list.Count > 0)
            {
                entries.Add(new MenuEntry(section, "", "", from, to) { IsHeader = true, IsFirst = entries.Count == 0 });
                entries.AddRange(list.Take(50));
            }
        if (entries.Count == 0) entries.Add(new MenuEntry(NoCommands, "", "", from, to) { IsHeader = true, IsFirst = true });
        return entries;
    }

    // "/" at the start lists commands, skills and plugin commands; "@" after whitespace searches the workspace's files.
    private void UpdateMenu()
    {
        mentionSearch?.Cancel();
        if (bashMode) { menu.IsOpen = false; return; }
        var text = input.Text ?? "";
        var caret = Math.Min(input.CaretIndex, text.Length);
        var (start, token) = MentionToken(text, caret);
        if (token.StartsWith('/') && start == 0 && transcript.Header is { } header)
        {
            ShowMenu(SlashEntries(header, token[1..], start, caret));
        }
        else if (token.StartsWith('@')) _ = SearchFiles(token.StartsWith("@\"", StringComparison.Ordinal) ? token[2..] : token[1..], start, caret);
        else menu.IsOpen = false;
    }

    /// <summary>
    /// The word the caret ends and where it starts. A quoted mention (<c>@"/a/My Docs/x</c>, its quote still open) is one word with its spaces, which
    /// is how a folder with a space in its name can be entered level by level.
    /// </summary>
    internal static (int Start, string Token) MentionToken(string text, int caret)
    {
        var quote = text.LastIndexOf("@\"", Math.Max(caret - 1, 0), StringComparison.Ordinal);
        if (caret >= 2 && quote >= 0 && quote + 2 <= caret && (quote == 0 || char.IsWhiteSpace(text[quote - 1])) && text.IndexOf('"', quote + 2, caret - quote - 2) < 0)
            return (quote, text[quote..caret]);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        return (start, text[start..caret]);
    }

    /// <summary>What choosing a path inserts: a folder leaves a quoted path open so the next level can follow, a file closes it and adds a space.</summary>
    internal static string MentionInsert(string path, bool directory)
    {
        var quoted = TerminalFacts.QuoteAttachPath(path);
        return directory ? "@" + (quoted == path ? path : quoted[..^1]) : "@" + quoted + " ";
    }

    // Path mode: an absolute, home or explicitly relative path (or a drive); other queries search the workspace's files.
    internal static bool IsPathQuery(string query) => query.StartsWith('/') || query.StartsWith('~') || query.StartsWith("./", StringComparison.Ordinal) || query.StartsWith("../", StringComparison.Ordinal) ||
        query.StartsWith(@".\", StringComparison.Ordinal) || query.StartsWith(@"..\", StringComparison.Ordinal) || query.Length >= 3 && char.IsAsciiLetter(query[0]) && query[1] == ':' && query[2] is '\\' or '/';

    private async Task SearchFiles(string query, int from, int to)
    {
        var search = mentionSearch = new CancellationTokenSource();
        try
        {
            await Task.Delay(120, search.Token);
            var pathFirst = IsPathQuery(query);
            List<MenuEntry>? entries = null;
            if (pathFirst) entries = await CompletePath(query, from, to, search.Token);
            if (entries is not { Count: > 0 } && !(pathFirst && entries is not null))
            {
                var found = await env.Client.RequestAsync(ChatContract.Files, new ChatFilesParams(workspaceId, query), search.Token);
                entries = [.. found.Paths.Take(50).Select(path => new MenuEntry("@" + path, "", MentionInsert(path, path.EndsWith('/')), from, to) { Continue = path.EndsWith('/') })];
                if (entries.Count == 0 && !pathFirst && query.AsSpan().IndexOfAny('/', '\\') >= 0) entries = await CompletePath(query, from, to, search.Token) ?? entries;
            }
            if (search.IsCancellationRequested) return;
            ShowMenu(entries);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { menu.IsOpen = false; }
    }

    // The host's listing of the directory the query names; null when the host cannot answer (the caller falls back to the workspace search).
    private async Task<List<MenuEntry>?> CompletePath(string query, int from, int to, CancellationToken cancellationToken)
    {
        if (query == "~") query = "~/";
        var directoryText = query[..(query.LastIndexOfAny(['/', '\\']) + 1)];
        try
        {
            var listing = await env.Client.RequestAsync(ChatContract.CompletePath, new ChatPathParams(workspaceId, chatId, query), cancellationToken);
            return [.. listing.Entries.Take(50).Select(entry => entry.IsDirectory
                ? new MenuEntry("@" + directoryText + entry.Name + "/", "", MentionInsert(directoryText + entry.Name + "/", true), from, to) { Continue = true }
                : new MenuEntry("@" + directoryText + entry.Name, "", MentionInsert(directoryText + entry.Name, false), from, to))];
        }
        catch (Exception error) when (error is not OperationCanceledException) { return null; }
    }

    private void ShowMenu(List<MenuEntry> entries)
    {
        SizeMenu();
        menuList.ItemsSource = entries;
        menuList.SelectedIndex = entries.FindIndex(entry => !entry.IsHeader);
        menu.IsOpen = entries.Count > 0;
    }
}