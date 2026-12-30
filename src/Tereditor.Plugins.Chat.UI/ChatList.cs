using System.Collections.Specialized;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

internal interface IChatRowActions
{
    void Activate(ChatRow row, ChatHitKind kind, string? arg = null);

    /// <summary>What "Copy link" copies for a link hit's argument.</summary>
    string CopiedLink(string arg) => arg.StartsWith("file:", StringComparison.Ordinal) ? arg[5..] : arg;

    /// <summary>Whether this list's menu offers "Copy Whole Conversation": only the chat itself does, not a subagent's dialog.</summary>
    bool CanCopyConversation => false;

    /// <summary>Puts the whole conversation, as Markdown, on the clipboard.</summary>
    Task CopyConversationAsync() => Task.CompletedTask;
}

/// <summary>
/// The transcript, drawn like the kit's trees: one surface the height of the whole conversation inside a scroll viewer, and only the rows
/// in (or just beside) the viewport are laid out and drawn; no row owns a control. A row's height is its measured height once it has been
/// laid out at this width (kept by item, revision and width) and <see cref="ChatRowEstimates"/> until then, so the scrollbar is sized from
/// guesses that are refined as rows come into view, and the row being read stays where it is while that happens: the reading band, a line
/// inset from the viewport's top (after upstream's turn inset), names the row and the offset into it that scrolling restores.
/// </summary>
internal sealed partial class ChatList : ScrollViewer
{
    private const int HeightLimit = 200_000;
    private const int KeptLayouts = 6;

    /// <summary>Kept free at the right edge for the overlay scrollbar (6 wide), so a row's border never lies under its thumb.</summary>
    internal const double ScrollGutter = 10;
    private readonly AvaloniaList<ChatRow> rows;
    private readonly IChatRowActions actions;
    private readonly Surface surface;
    private readonly Dictionary<(string Id, int Revision, int Width), double> measured = [];
    private readonly List<double> current = [];
    private readonly Dictionary<(string Id, int Revision, int Width), ChatRowLayout> layouts = [];
    private readonly List<(string Id, int Revision, int Width)> recent = [];
    private readonly List<(ChatRow Row, int Index)> visible = [];
    private double[] tops = [0];

    private bool topsDirty = true;
    private double width = 600;
    private string? anchorId;
    private double anchorIntra;
    private bool reflowed;
    private double availableHeight;
    private bool programmatic;
    private bool passScheduled;
    private bool followScheduled;
    private int hovered = -1;

    // Hover controls follow the pointer; a selected prompt also keeps its Rewind and Fork actions visible.
    private bool ActionsShown(int index) => index >= 0 && (hovered == index || index < rows.Count && rows[index].Item is ChatUserItem && rows[index].Id == selectedId);

    /// <summary>Whether the row with this id currently shows hover-only controls (pointer over it, or a selected prompt's actions).</summary>
    internal bool ShowsActions(string rowId) => ActionsShown(IndexOfId(rowId));

    private (string RowId, ChatHit Hit)? hoverHit;
    private ChatHit? focusStop;
    private string? focusRowId;
    private static readonly Cursor Hand = new(StandardCursorType.Hand);
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);
    private string? selectedId;
    private (string Id, double Delta)? remembered;
    private (string Id, int Offset)? anchorAt, focusAt;
    private bool selecting, dragged;
    private Point pressedAt;
    private double pointerX, pointerY;
    private (ChatRow Row, string? Arg)? pendingLink;
    private DispatcherTimer? edgeTimer;
    private readonly Dictionary<(string Id, int Revision), string> rowTexts = [];

    /// <summary>The rows' inline A2UI payloads (live when a plugin renders them, else plain text); set by the view. Null draws none.</summary>
    internal ChatInline? Inline
    {
        get => inline;
        set
        {
            inline = value;
            if (value is not null) value.Resized += Remeasure;
        }
    }

    private ChatInline? inline;

    private double Embed(ChatRow row, double contentWidth) =>
        inline?.For(row.Id, row.Item, surface) is { } embed ? ChatInline.Measure(embed, contentWidth) : 0;

    // The Visualize plugin turned on or off: every embed is made again by the new renderer (or as plain text).
    private void RenderersChanged()
    {
        if (inline is null) return;
        inline.Clear(surface);
        DropLayouts();
        measured.Clear();
        Reset();
        InvalidateMeasure();
        surface.Redraw();
    }

    /// <summary>A row whose inline surfaces changed height is laid out again; its neighbors keep their place.</summary>
    private void Remeasure(string id)
    {
        foreach (var key in layouts.Keys.Where(key => key.Id == id).ToArray())
        {
            layouts[key].Dispose();
            layouts.Remove(key);
            recent.Remove(key);
        }
        foreach (var key in measured.Keys.Where(key => key.Id == id).ToArray()) measured.Remove(key);
        var index = IndexOfId(id);
        if (index < 0) return;
        var row = rows[index];
        current[index] = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width))).Height;
        topsDirty = true;
        surface.InvalidateMeasure();
        surface.InvalidateArrange();
        surface.Redraw();
    }

    internal ChatList(ChatTranscript transcript, IChatRowActions actions)
    {
        this.actions = actions;
        rows = transcript.Rows;
        Name = "ChatTranscript";
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        AutomationProperties.SetName(this, "Conversation");
        surface = new Surface(this);
        surface.Margin = new Thickness(0, 0, ScrollGutter, 0);
        Content = surface;
        rows.CollectionChanged += OnRows;
        Reset();
        ScrollChanged += Scrolled;
    }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    /// <summary>True while the view follows the newest item; scrolling up lets go, reaching the bottom (or "jump to latest") takes hold again.</summary>
    internal bool Stuck { get; private set; } = true;

    internal event Action<bool>? StuckChanged;

    /// <summary>How much of a screen the view must be above the end before "Jump to latest" is worth showing.</summary>
    internal const double AwayFraction = 0.25;

    /// <summary>True when the view let go of the end and is more than <see cref="AwayFraction"/> of a screen above it; never when the content fits.</summary>
    internal bool AwayFromEnd => !Stuck && Extent.Height - ViewportHeight - Offset.Y > ViewportHeight * AwayFraction;

    /// <summary>Raised when the viewport moves, so a tall reply redraws the blocks that came into range.</summary>
    internal event Action? ViewportMoved;

    internal int RealizedRows => visible.Count;

    /// <summary>Settling passes run so far: a size change should cost one or two.</summary>
    internal int Passes { get; private set; }

    internal int CachedHeights => measured.Count;

    internal int CachedTexts => rowTexts.Count;

    /// <summary>Frames drawn, and those drawn while the surface was already arranged at another width than the rows were laid out for; the second must stay zero.</summary>
    internal int Frames { get; private set; }

    internal int StaleFrames { get; private set; }

    /// <summary>Frames that found a row's height wrong and had to settle again: a zoom step or a resize must leave none, or the rows build down the view over several frames.</summary>
    internal int Corrections { get; private set; }

    internal ScrollViewer Scroller => this;

    internal double TotalHeight { get { EnsureTops(); return tops[^1]; } }

    /// <summary>The rows laid out in the last pass, with their top relative to the viewport and the height the list currently gives them.</summary>
    internal IReadOnlyList<(ChatRow Row, double Top, double Height)> VisibleRows()
    {
        EnsureTops();
        return [.. visible.Select(pair => (pair.Row, tops[pair.Index] - Offset.Y, current[pair.Index]))];
    }

    internal double RowTop(string id)
    {
        EnsureTops();
        foreach (var (row, index) in visible)
            if (row.Id == id) return tops[index] - Offset.Y;
        return double.NaN;
    }

    internal double EstimatedHeightOf(string id) => rows.ToList().FindIndex(row => row.Id == id) is var index and >= 0 ? current[index] : double.NaN;

    internal static string Describe(ChatItem item) => item switch
    {
        ChatUserItem user => "You: " + user.Text,
        ChatAssistantItem assistant => "Assistant: " + assistant.Text,
        ChatThinkingItem => "Thinking",
        ChatActivityItem activity => "Activity: " + ChatRowLayout.Breadcrumb(activity.Steps),
        ChatToolItem tool => tool.Name + " " + tool.Summary + " " + tool.State,
        ChatPermissionItem permission => "Permission: " + permission.ToolName + " " + permission.Decision,
        ChatNoticeItem { Category: ChatNoticeKinds.Servers } card => card.Label + ": " + card.Text + " " + string.Join(", ", card.Servers.Select(server => server.Name + " " + server.State)),
        ChatNoticeItem notice => notice.Text,
        ChatQuestionItem question => "Question: " + string.Join(" ", question.Questions.Select(item => item.Question)),
        _ => ""
    };

    // The line below the viewport's top that names what is being read, after upstream's turn inset: a tenth of the viewport, 48 to 80 pixels.
    private double Inset => InsetFor(ViewportHeight);

    private static double InsetFor(double viewport) => Math.Clamp(viewport * 0.1, 48, 80);

    private double ViewportHeight => base.Viewport.Height > 0 ? base.Viewport.Height : surface.Bounds.Height;

    // ---- rows and heights

    private double HeightFor(ChatRow row) => measured.TryGetValue((row.Id, row.Revision, (int)Math.Round(width)), out var known) ? known : ChatRowEstimates.Estimate(row, width);

    private void Reset()
    {
        current.Clear();
        foreach (var row in rows) current.Add(HeightFor(row));
        topsDirty = true;
    }

    private void OnRows(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                for (var k = 0; k < e.NewItems!.Count; k++) current.Insert(e.NewStartingIndex + k, HeightFor((ChatRow)e.NewItems[k]!));
                break;
            case NotifyCollectionChangedAction.Remove:
                current.RemoveRange(e.OldStartingIndex, e.OldItems!.Count);
                foreach (var gone in e.OldItems.OfType<ChatRow>()) { inline?.Drop(gone.Id, surface); ForgetRevision(gone); }
                break;
            case NotifyCollectionChangedAction.Replace:
                foreach (var replaced in e.OldItems!.OfType<ChatRow>()) ForgetRevision(replaced);
                for (var k = 0; k < e.NewItems!.Count; k++) current[e.NewStartingIndex + k] = HeightFor((ChatRow)e.NewItems[k]!);
                break;
            default:
                Reset();
                if (inline is not null)
                {
                    var ids = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var (id, _) in inline.All.ToArray()) if (!ids.Contains(id)) inline.Drop(id, surface);
                }
                break;
        }
        topsDirty = true;
        SchedulePass();
    }

    // A revision never comes back: a streaming reply makes a new one per update, and each would otherwise leave its height and its text here.
    private void ForgetRevision(ChatRow row)
    {
        measured.Remove((row.Id, row.Revision, (int)Math.Round(width)));
        rowTexts.Remove((row.Id, row.Revision));
    }

    private void EnsureTops()
    {
        if (!topsDirty && tops.Length == current.Count + 1) return;
        if (tops.Length != current.Count + 1) tops = new double[current.Count + 1];
        // The first row starts EdgePad down and the extent ends EdgePad past the last, so the top and bottom insets equal the side inset.
        var sum = current.Count == 0 ? 0.0 : ChatRowLayout.EdgePad;
        for (var i = 0; i < current.Count; i++) { tops[i] = sum; sum += current[i]; }
        tops[^1] = sum + (current.Count == 0 ? 0 : ChatRowLayout.EdgePad);
        topsDirty = false;
    }

    private int RowAt(double y)
    {
        EnsureTops();
        if (current.Count == 0) return -1;
        int low = 0, high = current.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (tops[mid] <= y) low = mid; else high = mid - 1;
        }
        return low;
    }

    // The rows in and near the viewport, laid out at the current width before the first frame: their heights are exact, not estimates to be
    // corrected by a second pass. The range is where the view is going (the end it follows, or the reading row), not the old offset, which
    // means another place once a new width has changed the heights above it; it is taken again until the corrections stop moving it.
    private void Prelayout()
    {
        if (rows.Count == 0) return;
        var w = (int)Math.Round(width);
        // While the pane changes size the viewport still has its old height; the height the list was just measured with is the new one.
        var height = Math.Max(ViewportHeight, availableHeight);
        for (var round = 0; round < 4; round++)
        {
            EnsureTops();
            var top = TargetOffset(height);
            var from = top - height / 4;
            var to = top + height * 1.25;
            var changed = false;
            for (var i = Math.Max(0, RowAt(from)); i < rows.Count && tops[i] <= to; i++)
            {
                var row = rows[i];
                var key = (row.Id, row.Revision, w);
                var layout = LayoutOf(row, key);
                measured[key] = layout.Height;
                if (Math.Abs(layout.Height - current[i]) > 0.5) { current[i] = layout.Height; changed = true; }
            }
            if (!changed) break;
            topsDirty = true;
        }
        EnsureTops();
    }

    private int IndexOfId(string id)
    {
        for (var i = 0; i < rows.Count; i++) if (rows[i].Id == id) return i;
        return -1;
    }

    // One pass per frame at most: new tops, a new extent, then the reading row or the end put back where they belong.
    private void SchedulePass()
    {
        if (passScheduled) return;
        passScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            passScheduled = false;
            Passes++;
            // A replaced row has only an estimate until drawn: lay out the rows in view first, so the extent and the end the list follows are
            // exact in this pass and the draw finds nothing to correct (a streaming reply would otherwise jump to a guess and back each update).
            Prelayout();
            EnsureTops();
            surface.InvalidateMeasure();
            surface.Redraw();
            UpdateLayout();
            if (Stuck) FollowEnd();
            else RestoreAnchor();
        }, DispatcherPriority.Render);
    }

    // ---- the reading band

    private void CaptureAnchor()
    {
        if (Stuck || rows.Count == 0) return;
        EnsureTops();
        var line = Offset.Y + Inset;
        var index = RowAt(line);
        if (index < 0) return;
        anchorId = rows[index].Id;
        anchorIntra = line - tops[index];
    }

    // The offset the view settles at: the end while following, else the reading row back on the reading band, else where it is.
    private double TargetOffset(double height)
    {
        EnsureTops();
        if (Stuck) return Math.Max(0, tops[^1] - height);
        if (anchorId is not null && IndexOfId(anchorId) is var index and >= 0) return Math.Max(0, tops[index] + anchorIntra - InsetFor(height));
        return Offset.Y;
    }

    // After a new width the row being read has a new height: the band keeps its place in the row's text, not its distance from the row's top.
    private void RescaleAnchor(double before)
    {
        if (Stuck || anchorId is null || before <= 0) return;
        var index = IndexOfId(anchorId);
        if (index < 0) return;
        anchorIntra = Math.Min(anchorIntra * current[index] / before, current[index]);
    }

    private double AnchorHeight() => anchorId is not null && IndexOfId(anchorId) is var index and >= 0 ? current[index] : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (availableSize.Height is > 0 and < double.PositiveInfinity) availableHeight = availableSize.Height;
        return base.MeasureOverride(availableSize);
    }

    // A new width (a zoom step, a resize) puts the end or the reading row back in the same layout pass, once the viewport and the extent are
    // the new ones, so the first frame at the new width already shows the rows where they belong; the pass that follows finds nothing to move.
    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (!reflowed) return size;
        reflowed = false;
        if (Stuck || anchorId is not null)
        {
            var viewport = finalSize.Height - Padding.Top - Padding.Bottom;
            var target = Math.Clamp(TargetOffset(viewport), 0, Math.Max(0, tops[^1] - viewport));
            if (Math.Abs(target - Offset.Y) >= 0.5)
            {
                programmatic = true;
                Offset = new Vector(Offset.X, target);
                Dispatcher.UIThread.Post(() => programmatic = false, DispatcherPriority.Background);
            }
        }
        return size;
    }

    private void RestoreAnchor()
    {
        if (anchorId is null || Stuck) return;
        var index = IndexOfId(anchorId);
        if (index < 0) return;
        EnsureTops();
        var target = Math.Clamp(tops[index] + anchorIntra - Inset, 0, Math.Max(0, Extent.Height - ViewportHeight));
        if (Math.Abs(target - Offset.Y) < 0.5) return;
        programmatic = true;
        Offset = new Vector(Offset.X, target);
        Dispatcher.UIThread.Post(() => programmatic = false, DispatcherPriority.Background);
    }

    /// <summary>The reading position: the row on the reading band and how far into it the band lies, so it survives a change of heights.</summary>
    internal (string Id, double Delta)? ReadingPosition()
    {
        CaptureAnchor();
        return anchorId is null ? null : (anchorId, anchorIntra);
    }

    internal void RestoreReading((string Id, double Delta) position)
    {
        anchorId = position.Id;
        anchorIntra = position.Delta;
        Stuck = false;
        SchedulePass();
    }

    // ---- following the end

    private void Scrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta != default) { ViewportMoved?.Invoke(); surface.Redraw(); surface.InvalidateArrange(); }
        var atEnd = Offset.Y >= Extent.Height - ViewportHeight - 4;
        var was = Stuck;
        if (!programmatic && e.OffsetDelta.Y < -0.5 && !atEnd) Stuck = false;
        else if (atEnd && !(programmatic && !Stuck)) Stuck = true;
        if (was != Stuck) StuckChanged?.Invoke(Stuck);
        // Only a move of the offset says what is being read; a changed extent alone must not re-read the band, or the anchor would follow the shift.
        if (!programmatic && e.OffsetDelta != default) CaptureAnchor();
        if (Stuck && !atEnd && !programmatic) FollowEnd();
    }

    /// <summary>Scrolls to the newest item, once per frame however many items arrived.</summary>
    internal void FollowEnd() => FollowEnd(4);

    // The end is first an estimate: laying out the last rows corrects the extent, so a few passes settle it; never more.
    private void FollowEnd(int passes)
    {
        if (followScheduled) return;
        followScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            followScheduled = false;
            programmatic = true;
            ScrollToEnd();
            Dispatcher.UIThread.Post(() =>
            {
                programmatic = false;
                var atEnd = Offset.Y >= Extent.Height - ViewportHeight - 4;
                if (Stuck && !atEnd && passes > 1) FollowEnd(passes - 1);
            }, DispatcherPriority.Background);
        }, DispatcherPriority.Render);
    }

    internal void JumpToLatest()
    {
        Stuck = true;
        StuckChanged?.Invoke(true);
        FollowEnd();
    }

    internal void ScrollToRow(ChatRow row)
    {
        var index = IndexOfId(row.Id);
        if (index < 0) return;
        EnsureTops();
        // Nothing to scroll: every row is in view, and the view keeps following what comes next.
        if (tops[^1] <= ViewportHeight) return;
        Stuck = false;
        StuckChanged?.Invoke(false);
        anchorId = row.Id;
        anchorIntra = Inset;
        programmatic = true;
        Offset = new Vector(Offset.X, Math.Clamp(tops[index] - Inset + Inset, 0, Math.Max(0, Extent.Height - ViewportHeight)));
        Dispatcher.UIThread.Post(() => programmatic = false, DispatcherPriority.Background);
        if (selectedId != row.Id) ClearFocusStop();
        selectedId = row.Id;
        SchedulePass();
    }

    // ---- attach and detach

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ChatInlineRenderers.Changed -= RenderersChanged;
        remembered = ReadingPosition();
        // A hidden tab keeps no text layouts and no row texts; they are made again when it is shown.
        DropLayouts();
        rowTexts.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ChatInlineRenderers.Changed += RenderersChanged;
        // A tab that was hidden comes back where the user left it, or at the newest item when it was following.
        Dispatcher.UIThread.Post(() =>
        {
            if (Stuck) FollowEnd();
            else if (remembered is { } position) RestoreReading(position);
        }, DispatcherPriority.Render);
    }

    // ---- drawing

    private ChatRowLayout LayoutOf(ChatRow row, (string, int, int) key)
    {
        if (!layouts.TryGetValue(key, out var layout))
        {
            layout = ChatRowLayout.Build(row, width, true, KnownFile, Embed);
            layouts[key] = layout;
        }
        recent.Remove(key);
        recent.Add(key);
        return layout;
    }

    private void Trim(HashSet<(string, int, int)> used)
    {
        for (var i = 0; i < recent.Count && layouts.Count > used.Count + KeptLayouts;)
        {
            if (used.Contains(recent[i])) { i++; continue; }
            layouts[recent[i]].Dispose();
            layouts.Remove(recent[i]);
            recent.RemoveAt(i);
        }
    }

    private void DrawRows(DrawingContext context)
    {
        EnsureTops();
        visible.Clear();
        if (rows.Count == 0) return;
        var height = ViewportHeight;
        var from = Offset.Y - height / 4;
        var to = Offset.Y + height * 1.25;
        var used = new HashSet<(string, int, int)>();
        var changed = false;
        var w = (int)Math.Round(width);
        var marksDrawn = 0;
        Frames++;
        if (Math.Abs(surface.Bounds.Width - width) >= 1) StaleFrames++;
        for (var i = Math.Max(0, RowAt(from)); i < rows.Count && tops[i] <= to; i++)
        {
            var row = rows[i];
            var key = (row.Id, row.Revision, w);
            var layout = LayoutOf(row, key);
            if (measured.Count > HeightLimit) measured.Clear();
            measured[key] = layout.Height;
            if (Math.Abs(layout.Height - current[i]) > 0.5) { current[i] = layout.Height; changed = true; }
            used.Add(key);
            visible.Add((row, i));
            RebindTargets(row, layout);
            using (context.PushTransform(Matrix.CreateTranslation(0, tops[i])))
            {
                // A folded row's whole line is its Toggle target; once the row wears the selection ring that line is not washed as well, so a selected row is the ring alone.
                layout.Draw(context, ActionsShown(i) || focusStop is { Kind: ChatHitKind.CopyCode or ChatHitKind.CopyPart } && row.Id == selectedId, from - tops[i], to - tops[i], MarksFor(i, layout), hoverHit is { } washed && washed.RowId == row.Id && !(washed.Hit.Kind == ChatHitKind.Toggle && row.Id == selectedId && surface.IsFocused) ? washed.Hit.Kind == ChatHitKind.Link ? washed.Hit.Bounds : washed.Hit.Kind == ChatHitKind.Toggle ? washed.Hit.Bounds.Inflate(new Thickness(4, 2)) : washed.Hit.Bounds.Inflate(2) : null, copiedCode);
                marksDrawn += DrawFound(context, row, layout, key);
                if (hoverHit is { } over && over.RowId == row.Id) DrawHover(context, over.Hit);
                if (focusStop is { } stop && row.Id == selectedId && surface.IsFocused)
                {
                    // A link's focus is a wash over each of its lines, inside the line box: an outline around one wrapped piece crossed the bubble's border and its neighbors.
                    if (stop.Kind == ChatHitKind.Link)
                        foreach (var part in layout.StopRects(stop)) context.DrawRectangle(new SolidColorBrush(((ISolidColorBrush)Ui.Accent).Color, 0.28), null, part, 3, 3);
                    else context.DrawRectangle(null, new Pen(Ui.Accent, 1.5), stop.Bounds.Inflate(2), 3, 3);
                }
                if (row.Id == selectedId && surface.IsFocused && layout.SelectionFrame is { Width: > 0 } frame)
                    context.DrawRectangle(null, new Pen(Ui.Accent, 1), frame, ChatRowLayout.CardRadius, ChatRowLayout.CardRadius);
            }
        }
        // A hover or focus target whose row is not drawn (scrolled away, removed) must not wait to reappear at old bounds.
        if (hoverHit is { } gone && !visible.Any(v => v.Row.Id == gone.RowId)) { hoverHit = null; surface.Cursor = null; }
        if (focusStop is not null && !visible.Any(v => v.Row.Id == focusRowId)) ClearFocusStop();
        Trim(used);
        FoundMarksDrawn = marksDrawn;
        if (changed) { Corrections++; topsDirty = true; SchedulePass(); }
    }

    /// <summary>Lays out rows <paramref name="count"/> from <paramref name="first"/> without drawing them, as scrolling past them would.</summary>
    internal void MeasureRows(int first, int count)
    {
        for (var i = Math.Max(0, first); i < Math.Min(rows.Count, first + count); i++)
        {
            var key = (rows[i].Id, rows[i].Revision, (int)Math.Round(width));
            using var layout = ChatRowLayout.Build(rows[i], width, true, KnownFile, Embed);
            measured[key] = layout.Height;
            current[i] = layout.Height;
        }
        topsDirty = true;
        SchedulePass();
    }

    // ---- hover: the hit under the pointer gets a wash (drawn under the row's text by the layout) and an underline, and the pointer a hand; only the previous and the current hit are touched

    internal int HoverPaints { get; private set; }

    private void ClearFocusStop() { focusStop = null; focusRowId = null; }

    // Hover and keyboard focus keep a target and its bounds from the layout they were found in. Each frame they are matched to the row's current layout: moved to where the target is now, or dropped when it is gone (row folded, reflowed or no longer selected), so one outline exists and it fits its row.
    private void RebindTargets(ChatRow row, ChatRowLayout layout)
    {
        if (hoverHit is { } over && over.RowId == row.Id)
        {
            if (layout.Rebound(over.Hit) is { } now) { if (now != over.Hit) hoverHit = (row.Id, now); }
            else { hoverHit = null; surface.Cursor = null; }
        }
        if (focusStop is { } stop && focusRowId == row.Id)
        {
            if (row.Id != selectedId) ClearFocusStop();
            else if (layout.Rebound(stop) is { } now) focusStop = now;
            else ClearFocusStop();
        }
    }

    /// <summary>The click target under the pointer, if any: its row, kind and bounds in the row's coordinates.</summary>
    internal (string RowId, ChatHitKind Kind, Rect Bounds)? HoveredHit => hoverHit is { } over ? (over.RowId, over.Hit.Kind, over.Hit.Bounds) : null;

    internal Cursor? SurfaceCursor => surface.Cursor;

    internal bool IsTextCursor => ReferenceEquals(surface.Cursor, TextCursor);

    /// <summary>The click target keyboard focus is on, if any.</summary>
    internal ChatHit? FocusedStop => focusStop;

    private void DrawHover(DrawingContext context, ChatHit hit)
    {
        HoverPaints++;
        if (hit.Kind is not (ChatHitKind.Toggle or ChatHitKind.CopyCode or ChatHitKind.CopyPart or ChatHitKind.Tip)) context.DrawLine(new Pen(Ui.Accent, 1), new Point(hit.Bounds.Left, hit.Bounds.Bottom), new Point(hit.Bounds.Right, hit.Bounds.Bottom));
    }

    private (string Text, ToolTip Tip)? codeTip;

    private ToolTip? CodeTipFor(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (codeTip is { } known && known.Text == text) return known.Tip;
        var tip = ChatPopup.CodeTip(text);
        codeTip = (text, tip);
        return tip;
    }

    /// <summary>The row's own header toggle for a point on its first line outside the header's box (the side margins), so the wash and the click area stay the one box wherever the pointer is.</summary>
    private static ChatHit? HeaderToggle(ChatRow row, ChatRowLayout layout, Point local) =>
        row.Item is ChatToolItem or ChatThinkingItem or ChatActivityItem && local.Y < 24
            ? layout.OwnHits.Where(hit => hit.Kind == ChatHitKind.Toggle).Select(hit => (ChatHit?)hit).FirstOrDefault()
            : null;

    private void TrackHover(Point point, int index)
    {
        (string, ChatHit)? next = null;
        if (index >= 0 && point.Y <= tops[^1])
        {
            var row = rows[index];
            var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
            var local = new Point(point.X, point.Y - tops[index]);
            if (layout.HitAt(local) is { } hit && !(hit.Kind is ChatHitKind.Rewind or ChatHitKind.Fork && !ActionsShown(index)))
                next = (row.Id, hit);
            else if (HeaderToggle(row, layout, local) is { } header) next = (row.Id, header);
        }
        var overText = next is null && index >= 0 && point.Y <= tops[^1] && OverText(index, point);
        // A path or command is code: its tooltip is monospaced and bounded, built once per text.
        object? tip = next?.Item2.Kind switch { ChatHitKind.CopyCode or ChatHitKind.CopyPart => copiedCode == next?.Item2.Arg ? "Copied" : "Copy code", ChatHitKind.Tip => CodeTipFor(next?.Item2.Arg), ChatHitKind.NoticeAction => CodeTipFor("Opens a terminal and runs: " + next?.Item2.Arg), _ => null };
        ToolTip.SetTip(surface, tip);
        surface.Cursor = next is not null && next.Value.Item2.Kind != ChatHitKind.Tip ? Hand : selecting || overText ? TextCursor : null;
        if (next?.Item1 == hoverHit?.RowId && next?.Item2 == hoverHit?.Hit) return;
        hoverHit = next;
        surface.Redraw();
    }

    private bool OverText(int index, Point point)
    {
        var row = rows[index];
        var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
        var local = new Point(point.X, point.Y - tops[index]);
        layout.Realize(local.Y - 1, local.Y + 1);
        return layout.IsOverText(local);
    }

    // ---- input

    private void Pressed(PointerPressedEventArgs e)
    {
        var properties = e.GetCurrentPoint(surface).Properties;
        if (properties.IsRightButtonPressed) { OpenMenu(e.GetPosition(surface)); return; }
        if (!properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(surface);
        var index = RowAt(point.Y);
        if (index < 0 || point.Y > tops[^1]) { ClearSelection(); return; }
        var row = rows[index];
        if (selectedId != row.Id) ClearFocusStop();
        selectedId = row.Id;
        var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
        var local = new Point(point.X, point.Y - tops[index]);
        var hovering = ActionsShown(index);
        pendingLink = null;
        if (layout.HitAt(local) is { } hit && hit.Kind != ChatHitKind.Tip && !(hit.Kind is ChatHitKind.Rewind or ChatHitKind.Fork && !hovering))
        {
            if (hit.Kind == ChatHitKind.Link) pendingLink = (row, hit.Arg);
            else
            {
                Activate(row, hit.Kind, hit.Arg);
                e.Handled = true;
                surface.Focus();
                surface.Redraw();
                return;
            }
        }
        else if (HeaderToggle(row, layout, local) is not null)
        {
            actions.Activate(row, ChatHitKind.Toggle);
            e.Handled = true;
            surface.Focus();
            surface.Redraw();
            return;
        }
        surface.Focus();
        BeginSelection(e, row, layout, local);
        surface.Redraw();
    }

    // ---- text selection: anchor and focus are a row id and a character offset in the row's selectable text, so they outlive virtualization, streaming and height changes

    private bool HasSelection => anchorAt is { } a && focusAt is { } f && (a.Id != f.Id || a.Offset != f.Offset);

    private void BeginSelection(PointerPressedEventArgs e, ChatRow row, ChatRowLayout layout, Point local)
    {
        layout.Realize(local.Y - 1, local.Y + 1);
        var offset = layout.OffsetAt(local);
        if (offset < 0) { ClearSelection(); return; }
        var text = layout.SelectableText();
        pressedAt = e.GetPosition(surface);
        dragged = false;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && anchorAt is not null) focusAt = (row.Id, offset);
        else if (e.ClickCount == 2)
        {
            var (start, end) = ChatRowLayout.WordAt(text, offset);
            anchorAt = (row.Id, start); focusAt = (row.Id, end);
        }
        else if (e.ClickCount >= 3)
        {
            var (start, end) = ChatRowLayout.ParagraphAt(text, offset);
            anchorAt = (row.Id, start); focusAt = (row.Id, end);
        }
        else { anchorAt = focusAt = (row.Id, offset); }
        selecting = true;
        e.Pointer.Capture(surface);
    }

    private void ClearSelection()
    {
        if (anchorAt is null && focusAt is null) return;
        anchorAt = focusAt = null;
        surface.Redraw();
    }

    /// <summary>The selection ordered by position, or null when nothing is selected.</summary>
    private ((int Row, int Offset) From, (int Row, int Offset) To)? Ordered()
    {
        if (!HasSelection) return null;
        var a = IndexOfId(anchorAt!.Value.Id);
        var f = IndexOfId(focusAt!.Value.Id);
        if (a < 0 || f < 0) return null;
        var first = (a, anchorAt.Value.Offset);
        var second = (f, focusAt.Value.Offset);
        return first.CompareTo(second) <= 0 ? (first, second) : (second, first);
    }

    private List<Rect>? MarksFor(int index, ChatRowLayout layout)
    {
        if (Ordered() is not { } range || index < range.From.Row || index > range.To.Row) return null;
        var from = index == range.From.Row ? range.From.Offset : 0;
        var to = index == range.To.Row ? range.To.Offset : int.MaxValue;
        var marks = layout.RangeRects(from, to);
        return marks.Count == 0 ? null : marks;
    }

    private void Dragged(PointerEventArgs e)
    {
        if (!selecting) return;
        var point = e.GetPosition(surface);
        if (!dragged && Math.Abs(point.X - pressedAt.X) + Math.Abs(point.Y - pressedAt.Y) < 4) return;
        dragged = true;
        pendingLink = null;
        var inViewport = e.GetPosition(this);
        pointerX = point.X;
        pointerY = inViewport.Y;
        MoveFocus();
        var near = pointerY < 24 || pointerY > ViewportHeight - 24;
        if (near && edgeTimer is null)
        {
            edgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            edgeTimer.Tick += (_, _) => EdgeScroll();
            edgeTimer.Start();
        }
        else if (!near) StopEdgeTimer();
    }

    private void EdgeScroll()
    {
        if (!selecting) { StopEdgeTimer(); return; }
        var step = pointerY < 24 ? -(24 - Math.Max(pointerY, -24)) : pointerY - (ViewportHeight - 24);
        Offset = new Vector(Offset.X, Math.Clamp(Offset.Y + step, 0, Math.Max(0, Extent.Height - ViewportHeight)));
        MoveFocus();
    }

    private void StopEdgeTimer()
    {
        edgeTimer?.Stop();
        edgeTimer = null;
    }

    private void MoveFocus()
    {
        EnsureTops();
        if (rows.Count == 0) return;
        var y = Math.Clamp(Offset.Y + pointerY, 0, Math.Max(0, tops[^1] - 1));
        var index = RowAt(y);
        if (index < 0) return;
        var row = rows[index];
        var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
        var local = new Point(pointerX, y - tops[index]);
        layout.Realize(local.Y - 1, local.Y + 1);
        var offset = layout.OffsetAt(local);
        if (offset < 0) return;
        focusAt = (row.Id, offset);
        surface.Redraw();
    }

    private void Released(PointerReleasedEventArgs e)
    {
        if (!selecting) return;
        selecting = false;
        StopEdgeTimer();
        e.Pointer.Capture(null);
        if (!dragged && pendingLink is { } link) actions.Activate(link.Row, ChatHitKind.Link, link.Arg);
        pendingLink = null;
        // A plain click selects nothing: the caret-less anchor is dropped.
        if (!HasSelection) { anchorAt = focusAt = null; surface.Redraw(); }
    }

    internal void SelectAll()
    {
        if (rows.Count == 0) return;
        anchorAt = (rows[0].Id, 0);
        focusAt = (rows[^1].Id, int.MaxValue);
        surface.Redraw();
    }

    internal bool Selecting => HasSelection;

    internal ((string Id, int Offset) Anchor, (string Id, int Offset) Focus)? SelectionRange => HasSelection ? (anchorAt!.Value, focusAt!.Value) : null;

    /// <summary>Sets the selection directly, as a drag or a word select would.</summary>
    internal void Select((string Id, int Offset) from, (string Id, int Offset) to)
    {
        anchorAt = from;
        focusAt = to;
        surface.Redraw();
    }

    private string TextOfRow(ChatRow row)
    {
        var key = (row.Id, row.Revision);
        if (rowTexts.TryGetValue(key, out var known)) return known;
        string text;
        var width = (int)Math.Round(this.width);
        if (layouts.TryGetValue((row.Id, row.Revision, width), out var layout)) text = layout.SelectableText();
        else
        {
            // A row that is not near the viewport is laid out only to read its text, and let go at once.
            using var transient = ChatRowLayout.Build(row, this.width, true, KnownFile, Embed);
            text = transient.SelectableText();
        }
        if (rowTexts.Count > 60_000) rowTexts.Clear();
        rowTexts[key] = text;
        return text;
    }

    /// <summary>The selected text, rows separated by a blank line. Rows far from the viewport are read in short slices, so the UI thread never waits on a long transcript.</summary>
    internal async Task<string> SelectedTextAsync()
    {
        if (Ordered() is not { } range) return "";
        var builder = new System.Text.StringBuilder();
        for (var i = range.From.Row; i <= range.To.Row && i < rows.Count; i++)
        {
            var text = TextOfRow(rows[i]);
            var from = i == range.From.Row ? Math.Min(range.From.Offset, text.Length) : 0;
            var to = i == range.To.Row ? Math.Min(range.To.Offset, text.Length) : text.Length;
            if (to > from)
            {
                if (builder.Length > 0) builder.Append("\n\n");
                builder.Append(text, from, to - from);
            }
            if (i % 100 == 99) await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        return builder.ToString();
    }

    private string? copiedCode;
    private DispatcherTimer? copiedTimer;

    /// <summary>Puts a block's text on the clipboard and shows a check on its button for a moment; <paramref name="button"/> names the button of a text that was fetched.</summary>
    internal async Task CopyCodeAsync(string code, string? button = null)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, code);
        copiedCode = button ?? code;
        surface.Redraw();
        copiedTimer?.Stop();
        copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        copiedTimer.Tick += (_, _) => { copiedTimer.Stop(); copiedCode = null; surface.Redraw(); };
        copiedTimer.Start();
    }

    /// <summary>The code whose button shows the check, if any.</summary>
    internal string? CopiedCode => copiedCode;

    internal async Task CopySelectionAsync()
    {
        var text = await SelectedTextAsync();
        if (text.Length == 0) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    // What Copy takes from a message with nothing selected: a reply's markdown, a prompt's text.
    internal static string? CopyText(ChatItem item) => item switch
    {
        ChatAssistantItem { Text.Length: > 0 } reply => reply.Text,
        ChatUserItem { Text.Length: > 0 } prompt => prompt.Text,
        _ => null
    };

    // Right-click copies the selection when there is one, else the message under the pointer; over a link it also offers Copy link.
    private void OpenMenu(Point point)
    {
        var items = MenuItemsAt(point);
        if (items.Count == 0) return;
        var menu = new ContextMenu { Placement = PlacementMode.Pointer, ItemsSource = items };
        menu.Closed += (_, _) => { if (ReferenceEquals(OpenedMenu, menu)) OpenedMenu = null; };
        OpenedMenu = menu;
        menu.Open(surface);
    }

    /// <summary>The items of the right-click menu at a point; the whole-conversation copy is last, and also there on empty space.</summary>
    internal List<MenuItem> MenuItemsAt(Point point)
    {
        var index = RowAt(point.Y);
        var inside = index >= 0 && point.Y <= tops[^1];
        var message = HasSelection || !inside ? null : CopyText(rows[index].Item);
        var link = inside && LayoutOf(rows[index], (rows[index].Id, rows[index].Revision, (int)Math.Round(width)))
            .HitAt(new Point(point.X, point.Y - tops[index])) is { Kind: ChatHitKind.Link, Arg: { } arg } ? actions.CopiedLink(arg) : null;
        var items = new List<MenuItem>();
        if (link is not null) items.Add(Ui.Menu("Copy link", () => _ = CopyTextAsync(link)));
        if (HasSelection || message is not null)
            items.Add(Ui.Menu("Copy", () => _ = message is null ? CopySelectionAsync() : CopyTextAsync(message)));
        if (actions.CanCopyConversation && rows.Count > 0)
            items.Add(Ui.Menu("Copy Whole Conversation", () => _ = actions.CopyConversationAsync()));
        return items;
    }

    /// <summary>The right-click menu while it shows; the checks read it here, as it is not attached to a control.</summary>
    internal ContextMenu? OpenedMenu { get; private set; }

    private async Task CopyTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    private void Moved(PointerEventArgs e)
    {
        Dragged(e);
        var position = e.GetPosition(surface);
        var index = RowAt(position.Y);
        TrackHover(position, index);
        if (index == hovered) return;
        hovered = index;
        surface.Redraw();
    }

    private void Left()
    {
        if (hoverHit is not null) { hoverHit = null; surface.Cursor = null; surface.Redraw(); }
        if (hovered < 0) return;
        hovered = -1;
        surface.Redraw();
    }

    private void Key(KeyEventArgs e)
    {
        if (rows.Count == 0) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Avalonia.Input.Key.A) { SelectAll(); e.Handled = true; }
            else if (e.Key == Avalonia.Input.Key.C && HasSelection) { _ = CopySelectionAsync(); e.Handled = true; }
            return;
        }
        var index = selectedId is null ? -1 : IndexOfId(selectedId);
        if (e.Key == Avalonia.Input.Key.Tab && index >= 0 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            var row = rows[index];
            var stops = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width))).TabStops(ActionsShown(index));
            var at = focusStop is { } current ? stops.ToList().FindIndex(stop => stop == current) : -1;
            var next = e.KeyModifiers == KeyModifiers.Shift ? (at < 0 ? stops.Count - 1 : at - 1) : at + 1;
            if (next >= 0 && next < stops.Count) { focusStop = stops[next]; focusRowId = rows[index].Id; surface.Redraw(); e.Handled = true; return; }
            ClearFocusStop();
            surface.Redraw();
            return;
        }
        if (e.Key is Avalonia.Input.Key.Enter or Avalonia.Input.Key.Space && focusStop is { } focused && index >= 0)
        {
            Activate(rows[index], focused.Kind, focused.Arg);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Avalonia.Input.Key.Down: Select(Math.Min(rows.Count - 1, index + 1)); break;
            case Avalonia.Input.Key.Up: Select(Math.Max(0, index < 0 ? rows.Count - 1 : index - 1)); break;
            case Avalonia.Input.Key.Home: Select(0); break;
            case Avalonia.Input.Key.End: JumpToLatest(); ClearFocusStop(); selectedId = rows[^1].Id; surface.Redraw(); break;
            case Avalonia.Input.Key.PageDown: Offset = new Vector(Offset.X, Offset.Y + ViewportHeight * 0.9); break;
            case Avalonia.Input.Key.PageUp: Offset = new Vector(Offset.X, Math.Max(0, Offset.Y - ViewportHeight * 0.9)); break;
            case Avalonia.Input.Key.Enter or Avalonia.Input.Key.Space when index >= 0: actions.Activate(rows[index], ChatHitKind.Toggle); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Select(int index)
    {
        if (index < 0 || index >= rows.Count) return;
        ClearFocusStop();
        selectedId = rows[index].Id;
        EnsureTops();
        // Keep the selected row inside the viewport.
        if (tops[index] < Offset.Y) Offset = new Vector(Offset.X, tops[index]);
        else if (tops[index + 1] > Offset.Y + ViewportHeight) Offset = new Vector(Offset.X, Math.Max(0, tops[index + 1] - ViewportHeight));
        surface.Redraw();
        surface.InvalidateArrange();
    }

    internal void Activate(ChatRow row, ChatHitKind kind, string? arg = null)
    {
        if (kind == ChatHitKind.CopyCode && arg is not null) _ = CopyCodeAsync(arg);
        else actions.Activate(row, kind, arg);
    }

    // ---- the surface and its accessibility stubs

    private sealed class Surface : Panel
    {
        private readonly ChatList owner;
        private readonly List<RowStub> stubs = [];
        private readonly List<ChatSpinner> spinners = [];

        private readonly Drawing drawing;

        internal Surface(ChatList owner)
        {
            this.owner = owner;
            drawing = new Drawing(owner) { IsHitTestVisible = false };
            Children.Add(drawing);
            Focusable = true;
            ClipToBounds = false;
            Background = Brushes.Transparent;
            // An inline A2UI surface handles its own pointer and keys; the list's selection and shortcuts leave them alone.
            PointerPressed += (_, e) => { if (!ChatInline.Inside(e.Source)) owner.Pressed(e); };
            PointerMoved += (_, e) => owner.Moved(e);
            PointerReleased += (_, e) => { if (!ChatInline.Inside(e.Source)) owner.Released(e); };
            PointerExited += (_, _) => owner.Left();
            KeyDown += (_, e) => { if (!ChatInline.Inside(e.Source)) owner.Key(e); };
            GotFocus += (_, _) => Redraw();
            LostFocus += (_, _) => Redraw();
        }

        // Only while attached: the static event would otherwise keep every chat view ever opened, with its transcript, alive. A detached
        // list has dropped its layouts and lays them out again on attaching, so it misses nothing.
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Ui.ThemeChanged += Retheme;
            ChatSyntax.Ready += Retheme;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Ui.ThemeChanged -= Retheme;
            ChatSyntax.Ready -= Retheme;
            base.OnDetachedFromVisualTree(e);
        }

        internal void Redraw() => drawing.InvalidateVisual();

        private void Retheme() { owner.DropLayouts(); Redraw(); }

        protected override Size MeasureOverride(Size availableSize)
        {
            var w = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
            if (Math.Abs(w - owner.width) >= 1)
            {
                owner.CaptureAnchor();
                var before = owner.AnchorHeight();
                owner.width = w;
                // Layouts are keyed by width, so the old ones simply stop matching and are trimmed after the next draw: nothing is dropped
                // here, and the rows in view are laid out now, once, so the first frame at the new width already has their true heights.
                owner.Reset();
                owner.Prelayout();
                owner.RescaleAnchor(before);
                owner.reflowed = true;
                owner.SchedulePass();
            }
            owner.EnsureTops();
            return new Size(w, owner.tops[^1]);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            owner.EnsureTops();
            drawing.Arrange(new Rect(finalSize));
            // One stub per row in range, so assistive technology sees a list of items without any row owning a control.
            var height = owner.ViewportHeight;
            var first = Math.Max(0, owner.RowAt(owner.Offset.Y - height / 4));
            var count = 0;
            for (var i = first; i < owner.rows.Count && owner.tops[i] <= owner.Offset.Y + height * 1.25; i++, count++)
            {
                if (count >= stubs.Count) { var stub = new RowStub(); stubs.Add(stub); Children.Add(stub); }
                var item = stubs[count];
                AutomationProperties.SetName(item, Describe(owner.rows[i].Item));
                item.Arrange(new Rect(0, owner.tops[i], finalSize.Width, Math.Max(1, owner.current[i])));
            }
            while (stubs.Count > count) { Children.Remove(stubs[^1]); stubs.RemoveAt(stubs.Count - 1); }
            ArrangeEmbeds(first, first + count);
            ArrangeSpinners(first, first + count);
            return finalSize;
        }

        // A drawn row cannot turn a mark, so each running agent of a workflow in range gets a spinner control over its place.
        private void ArrangeSpinners(int from, int to)
        {
            var used = 0;
            for (var i = from; i < to && i < owner.rows.Count; i++)
            {
                var row = owner.rows[i];
                if (row.Item is not ChatToolItem { Name: "Workflow" }) continue;
                foreach (var at in owner.LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(owner.width))).Spinners)
                {
                    if (used == spinners.Count) { var added = new ChatSpinner { IsHitTestVisible = false }; spinners.Add(added); Children.Add(added); }
                    spinners[used++].Arrange(new Rect(at.X, owner.tops[i] + at.Y, 8, 8));
                }
            }
            while (spinners.Count > used) { Children.Remove(spinners[^1]); spinners.RemoveAt(spinners.Count - 1); }
        }

        // Rows in range place their inline surfaces in the slot their layout reserved; the rest stay alive but hidden.
        private void ArrangeEmbeds(int from, int to)
        {
            if (owner.inline is not { } inline) return;
            var slots = new Dictionary<string, Rect>(StringComparer.Ordinal);
            for (var i = from; i < to && i < owner.rows.Count; i++)
            {
                var row = owner.rows[i];
                if (ChatInline.PayloadOf(row.Item) is null) continue;
                var layout = owner.LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(owner.width)));
                if (layout.EmbedTop >= 0) slots[row.Id] = new Rect(layout.EmbedLeft, owner.tops[i] + layout.EmbedTop, layout.EmbedWidth, layout.EmbedHeight);
            }
            foreach (var (id, embed) in inline.All.ToArray()) inline.Arrange(id, embed, slots.TryGetValue(id, out var slot) ? slot : null);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new ListPeer(this);
    }

    /// <summary>Whether a file reference in a reply names an existing file (answered from memory); set by the view.</summary>
    internal Func<string, bool>? KnownFile { get; set; }

    /// <summary>Lays rows out again, as when a file reference turns out to exist.</summary>
    internal void RefreshLinks() { DropLayouts(); surface.Redraw(); }

    internal void DropLayouts()
    {
        foreach (var layout in layouts.Values) layout.Dispose();
        layouts.Clear();
        recent.Clear();
    }

    // The layer that draws the visible rows; the surface around it is a panel only so the stubs can be its children.
    private sealed class Drawing(ChatList owner) : Control
    {
        protected override Size MeasureOverride(Size availableSize) => default;

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            owner.DrawRows(context);
        }
    }

    private sealed class ListPeer(Control owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;
        protected override string? GetNameCore() => "Conversation";
    }

    private sealed class RowStub : Control
    {
        internal RowStub() { IsHitTestVisible = false; Focusable = false; }
        protected override AutomationPeer OnCreateAutomationPeer() => new ItemPeer(this);
    }

    private sealed class ItemPeer(Control owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
    }
}