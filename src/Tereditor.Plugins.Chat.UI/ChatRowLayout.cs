using System.Text;
using System.Text.Json;

using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

internal enum ChatHitKind { Toggle, Allow, Deny, Always, Rewind, Fork, OpenDiff, OpenFile, LoadFull, Link, EditInput, OpenThread, OpenText, Pick, OtherText, Submit, CancelAsk, Retry, StopShell, CopyCode, CopyPart, Tip, DismissSide, NoticeAction, NoticeRequest, Jump }

// Group ties the per-line rectangles of one wrapped link together; 0 means the hit is a single rectangle.
internal readonly record struct ChatHit(Rect Bounds, ChatHitKind Kind, string? Arg = null, int Group = 0);

/// <summary>
/// One row laid out for a width: filled rectangles, cached <see cref="TextLayout"/>s and the click targets over them.
/// It exists only while a realized row draws; the row's height is remembered apart from it, so scrolling a row back
/// into view measures nothing.
/// </summary>
internal sealed partial class ChatRowLayout : IDisposable
{
    internal const double Pad = 12, Indent = 18, Gap = 6;
    /// <summary>Space above the first row and below the last, added to the rows' own 4 so the transcript's edges equal its side inset <see cref="Pad"/>.</summary>
    internal const double EdgePad = Pad - 4;
    /// <summary>A human prompt's bubble padding, the same on all four sides.</summary>
    internal const double BubblePad = 12;
    /// <summary>The corner radius of the prompt bubble and of the selection frame around a row: one card radius.</summary>
    internal const double CardRadius = 8;
    /// <summary>The gap between a row's content and its selection frame, the same on all four sides.</summary>
    internal const double SelectionPad = 3;
    /// <summary>The side gap between a reply's text and its selection frame: wider than <see cref="SelectionPad"/>, so the frame does not touch the text; the frame stays inside the row's side room.</summary>
    internal const double TextSelectionPadX = 6;
    /// <summary>
    /// Where text starts in every kind of row, a prompt's text and a reply's alike: a prompt's bubble sits at <see cref="Pad"/> and pads its text by <see cref="BubblePad"/>,
    /// so every other row insets its column by <see cref="BubblePad"/> on both sides instead (the right side keeps the scrollbar gutter balanced).
    /// </summary>
    internal const double TextStart = Pad + BubblePad;
    /// <summary>The narrowest a row's text column gets, so a narrow view cuts the row off instead of wrapping it letter by letter.</summary>
    internal const double MinTextWidth = 120;
    private const int PreviewLines = 12;

    private readonly record struct Fill(Rect Bounds, IBrush Brush, double Radius, IPen? Pen);
    private readonly record struct Placed(Point Origin, TextLayout Text, bool HoverOnly, bool Selectable = true, Rect? Clip = null);

    /// <summary>One run of selectable text: its source string, and its layout and origin while the run is realized.</summary>
    internal readonly record struct Part(string Text, TextLayout? Layout, Point Origin, Rect? Clip = null);

    // The string each text layout was made from, so selection offsets are offsets into what the user reads.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextLayout, string> Sources = new();

    private readonly List<Fill> fills = [];
    // Drawn over the text: the fade at the foot of a clipped row.
    private readonly List<Fill> overlays = [];
    private readonly List<Placed> texts = [];
    private readonly List<ChatHit> hits = [];
    // A fenced block's copy button and the code it copies, in the block's coordinates.
    private readonly List<(Rect Bounds, string Code)> copies = [];
    private int linkGroups;
    private readonly double left;
    private readonly double inner;
    private readonly double rightPad;
    private double y;
    // An assistant reply is a stack of blocks: each is measured once for its height and realized only while it is near the viewport.
    private readonly List<BlockPlan> plans = [];
    // A prompt's blocks sit inside its bubble: each fragment is narrowed by this much on both sides, and a clipped prompt draws them through plansClip.
    private double inset;
    private Rect? plansClip;
    // A thinking block reads as Markdown in the quiet style: muted italic body, small headings, upright code. Its blocks sit shift pixels in from the left.
    private bool quiet;
    private double shift;

    private sealed class BlockPlan(Markdown.Piece piece, double top, double height, bool caret, IReadOnlyList<string> texts)
    {
        public IReadOnlyList<string> Texts { get; } = texts;
        public Markdown.Piece Piece { get; } = piece;
        public double Top { get; } = top;
        public double Height { get; } = height;
        public bool Caret { get; } = caret;
        public ChatRowLayout? Fragment { get; set; }
    }

    public double Height => y;
    private double trimmed;
    private Rect content;

    /// <summary>What the row shows, bubble and action strip included, without the row's own vertical room or a reply's trailing block gap.</summary>
    internal Rect Content => content;

    /// <summary>The selection frame: the content inflated by <see cref="SelectionPad"/> on every side (a bubble) or by <see cref="TextSelectionPadX"/> at the sides and <see cref="SelectionPad"/> above and below (text); empty for a row that draws nothing.</summary>
    internal Rect SelectionFrame => content.Width <= 0 || content.Height <= 0 ? default : bubble ? content.Inflate(SelectionPad) : content.Inflate(new Thickness(TextSelectionPadX, SelectionPad));
    private bool bubble;
    private double blocksBottom;

    /// <summary>The y where a reply's text ends and its action strip begins; zero for rows that have none.</summary>
    internal double BlocksBottom => blocksBottom;

    /// <summary>The bounds of the row's text (realized blocks included), hover-only action labels left out: what an action must not overlap.</summary>
    internal IReadOnlyList<Rect> TextBounds() =>
    [
        .. texts.Where(text => !text.HoverOnly).Select(text => new Rect(text.Origin, new Size(text.Text.Width, text.Text.Height))),
        .. plans.Where(plan => plan.Fragment is not null).SelectMany(plan => plan.Fragment!.TextBounds().Select(bounds => bounds.Translate(new Vector(0, plan.Top))).Select(bounds => plansClip is { } clipped ? bounds.Intersect(clipped) : bounds))
    ];

    /// <summary>The row's own click targets (those of realized blocks not included).</summary>
    public IReadOnlyList<ChatHit> OwnHits => hits;

    public int TextCount => texts.Count + plans.Sum(plan => plan.Fragment?.texts.Count ?? 0);

    /// <summary>The click target at a point of the row, if any.</summary>
    public ChatHit? HitAt(Point point)
    {
        foreach (var hit in hits)
            if (hit.Bounds.Contains(point)) return hit;
        foreach (var plan in plans)
            if (plan.Fragment is { } fragment && point.Y >= plan.Top && point.Y < plan.Top + plan.Height && fragment.HitAt(new Point(point.X, point.Y - plan.Top)) is { } found) return found with { Bounds = found.Bounds.Translate(new Vector(0, plan.Top)) };
        return null;
    }

    // ---- selection: the row's selectable text is its parts joined by a newline; an offset is a position in that string.

    private IEnumerable<Part> OwnParts() => texts.Where(text => text.Selectable).Select(text => new Part(Sources.TryGetValue(text.Text, out var source) ? source : "", text.Text, text.Origin, text.Clip));

    /// <summary>Every run of selectable text in reading order; runs of blocks that are not realized have no layout.</summary>
    internal IReadOnlyList<Part> Parts()
    {
        var list = new List<Part>();
        foreach (var plan in plans)
        {
            if (plan.Fragment is { } fragment) list.AddRange(fragment.OwnParts().Select(part => part with { Origin = new Point(part.Origin.X, part.Origin.Y + plan.Top), Clip = part.Clip?.Translate(new Vector(0, plan.Top)) }));
            else list.AddRange(plan.Texts.Select(text => new Part(text, null, default)));
        }
        list.AddRange(OwnParts());
        return list;
    }

    /// <summary>The row's selectable text.</summary>
    internal string SelectableText() => string.Join("\n", Parts().Select(part => part.Text));

    /// <summary>Realizes the blocks that meet the interval, as drawing would, so a point in it can be hit-tested.</summary>
    internal void Realize(double top, double bottom)
    {
        foreach (var plan in plans)
            if (plan.Fragment is null && plan.Top + plan.Height >= top && plan.Top <= bottom) plan.Fragment = Fragment(plan.Piece, plan.Caret);
    }

    /// <summary>Where a folded long prompt cuts its text off ("Show more"); null when nothing is cut.</summary>
    internal Rect? FoldClip => plansClip;

    /// <summary>Realizes the block that holds a character offset of the selectable text, so <see cref="RangeRects"/> can place it wherever it lies.</summary>
    internal void RealizeOffset(int offset)
    {
        var start = 0;
        foreach (var plan in plans)
        {
            var length = plan.Texts.Sum(text => text.Length + 1);
            if (offset < start + length) { plan.Fragment ??= Fragment(plan.Piece, plan.Caret); return; }
            start += length;
        }
    }

    /// <summary>The offset of the character nearest a point of the row, or -1 when no text is realized.</summary>
    internal int OffsetAt(Point point)
    {
        var parts = Parts();
        var start = 0;
        var best = -1;
        var bestDistance = double.MaxValue;
        foreach (var part in parts)
        {
            if (part.Layout is { } layout)
            {
                var distance = point.Y < part.Origin.Y ? part.Origin.Y - point.Y : point.Y > part.Origin.Y + layout.Height ? point.Y - part.Origin.Y - layout.Height : 0;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    var local = new Point(point.X - part.Origin.X, Math.Clamp(point.Y - part.Origin.Y, 0, Math.Max(0, layout.Height - 1)));
                    best = start + Math.Clamp(layout.HitTestPoint(local).TextPosition, 0, part.Text.Length);
                }
            }
            start += part.Text.Length + 1;
        }
        return best;
    }

    /// <summary>Whether a point of the row lies on selectable text that is realized (inside its glyph lines and its clip).</summary>
    internal bool IsOverText(Point point)
    {
        foreach (var part in Parts())
            if (part.Layout is { } layout && (part.Clip is not { } clip || clip.Contains(point)) && layout.HitTestPoint(new Point(point.X - part.Origin.X, point.Y - part.Origin.Y)).IsInside) return true;
        return false;
    }

    /// <summary>The rectangles, in the row's coordinates, that cover the realized characters from <paramref name="from"/> to <paramref name="to"/>.</summary>
    internal List<Rect> RangeRects(int from, int to)
    {
        var rects = new List<Rect>();
        var start = 0;
        foreach (var part in Parts())
        {
            var s = Math.Max(from, start) - start;
            var e = Math.Min(to, start + part.Text.Length) - start;
            if (part.Layout is { } layout && e > s)
                foreach (var rect in layout.HitTestTextRange(s, e - s))
                {
                    // Only the glyphs: never past the end of the line's last glyph but a small newline cue, and never outside the clip the text is drawn in.
                    var line = LineBox(layout, rect.Y + rect.Height / 2);
                    var right = Math.Min(rect.Right, line.Right + NewlineCue);
                    if (right - rect.X <= 0) continue;
                    var box = new Rect(part.Origin.X + rect.X, part.Origin.Y + rect.Y, right - rect.X, rect.Height);
                    if (part.Clip is { } clip) box = box.Intersect(clip);
                    if (box.Width > 0 && box.Height > 0) rects.Add(box);
                }
            start += part.Text.Length + 1;
        }
        return rects;
    }

    internal const double NewlineCue = 4;

    /// <summary>The box of the line of <paramref name="layout"/> at a y, up to its last glyph (trailing blanks left out).</summary>
    internal static Rect LineBox(TextLayout layout, double y)
    {
        var top = 0.0;
        Rect last = default;
        foreach (var line in layout.TextLines)
        {
            last = new Rect(line.Start, top, line.Width, line.Height);
            if (y < top + line.Height) return last;
            top += line.Height;
        }
        return last;
    }

    /// <summary>The word around an offset of <paramref name="text"/>.</summary>
    internal static (int Start, int End) WordAt(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';
        var a = offset; var b = offset;
        if (offset < text.Length && Word(text[offset]) || offset > 0 && Word(text[offset - 1]))
        {
            while (a > 0 && Word(text[a - 1])) a--;
            while (b < text.Length && Word(text[b])) b++;
        }
        else if (offset < text.Length && text[offset] != '\n') b = offset + 1;
        return (a, b);
    }

    /// <summary>The paragraph (one run of text, or one line of a code block) around an offset of <paramref name="text"/>.</summary>
    internal static (int Start, int End) ParagraphAt(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        var a = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
        var b = text.IndexOf('\n', offset);
        return (a, b < 0 ? text.Length : b);
    }

    /// <summary>The row's click targets in reading order, those of realized blocks included, for keyboard focus; whole-line toggles and (unless the row is hovered) the hover-only actions are left out.</summary>
    internal IReadOnlyList<ChatHit> TabStops(bool hovered)
    {
        var seen = new HashSet<(string?, int, double)>();
        return [.. AllHits().Where(hit => hit.Kind != ChatHitKind.Toggle && (hovered || hit.Kind is not (ChatHitKind.Fork or ChatHitKind.Rewind))).OrderBy(hit => Math.Round(hit.Bounds.Y)).ThenBy(hit => hit.Bounds.X)
            // A link that wraps is one stop, its first line, not one per line.
            .Where(hit => hit.Group == 0 || seen.Add((hit.Arg, hit.Group, PlanOf(hit))))];
    }

    /// <summary>The target now laid out where <paramref name="old"/> was (same kind, argument and group, nearest to its old place), in the row's coordinates; null once the row no longer has it. A stored target goes stale when the row folds, streams or reflows.</summary>
    internal ChatHit? Rebound(ChatHit old)
    {
        ChatHit? best = null;
        var gap = double.MaxValue;
        foreach (var hit in AllHits())
        {
            if (hit.Kind != old.Kind || hit.Arg != old.Arg || hit.Group != old.Group) continue;
            var d = Math.Abs(hit.Bounds.Y - old.Bounds.Y) + Math.Abs(hit.Bounds.X - old.Bounds.X);
            if (d < gap) { gap = d; best = hit; }
        }
        return best;
    }

    private IEnumerable<ChatHit> AllHits()
    {
        foreach (var hit in hits) yield return hit;
        foreach (var plan in plans)
            if (plan.Fragment is { } fragment)
                foreach (var hit in fragment.hits) yield return hit with { Bounds = hit.Bounds.Translate(new Vector(0, plan.Top)) };
    }

    // Groups count per layout, so the block a hit sits in tells two groups with the same number apart.
    private double PlanOf(ChatHit hit)
    {
        for (var at = 0; at < plans.Count; at++)
            if (plans[at].Fragment is not null && hit.Bounds.Top >= plans[at].Top && hit.Bounds.Top < plans[at].Top + plans[at].Height) return at;
        return -1;
    }

    /// <summary>Every line rectangle of the link a focused stop belongs to (just the stop for anything else), in the row's coordinates.</summary>
    internal IReadOnlyList<Rect> StopRects(ChatHit stop) =>
        stop.Group == 0 ? [stop.Bounds] : [.. AllHits().Where(hit => hit.Group == stop.Group && hit.Arg == stop.Arg && PlanOf(hit) == PlanOf(stop)).Select(hit => hit.Bounds)];

    /// <summary>True when the row has blocks that come and go with the viewport, so scrolling must redraw it.</summary>
    public bool Blocked => plans.Count > 1;

    // Whether a file reference names a file that exists: unknown or missing ones stay plain text. Null accepts every reference.
    private readonly Func<string, bool>? known;

    private ChatRowLayout(double left, double width, Func<string, bool>? known, double rightPad = Pad)
    {
        this.known = known;
        this.left = left;
        this.rightPad = rightPad;
        inner = Math.Max(MinTextWidth, width - left - rightPad);
    }

    /// <summary>A human prompt draws its own bubble at the row's edge; every other row is a text column inset to line up with the bubble's text.</summary>
    private static bool IsBubble(ChatItem item) => item is ChatUserItem { Origin: null or { Kind: "human" } };

    /// <summary>Where the row's inline A2UI surfaces sit: their top within the row, or a negative value when it has none.</summary>
    internal double EmbedTop { get; private set; } = -1;

    internal double EmbedHeight { get; private set; }

    internal double EmbedLeft => left;

    internal double EmbedWidth => inner;

    /// <param name="embed">The height of the row's inline A2UI surfaces at a width (0 for none); the layout reserves it under the row's content.</param>
    public static ChatRowLayout Build(ChatRow row, double width, bool expandable, Func<string, bool>? known = null, Func<ChatRow, double, double>? embed = null)
    {
        var layout = IsBubble(row.Item)
            ? new ChatRowLayout(Pad + row.Depth * Indent, width, known)
            : new ChatRowLayout(TextStart + row.Depth * Indent, width, known, Pad + BubblePad);
        // An empty row draws nothing and takes no room.
        if (IsEmpty(row.Item))
        {
            Interlocked.Increment(ref live);
            Interlocked.Increment(ref built);
            return layout;
        }
        layout.bubble = IsBubble(row.Item);
        layout.y = 4;
        switch (row.Item)
        {
            case ChatUserItem user: layout.User(user, row.Expanded); break;
            case ChatAssistantItem assistant: layout.Assistant(assistant); break;
            case ChatThinkingItem thinking: layout.Thinking(thinking, row.Expanded); break;
            case ChatActivityItem activity: layout.Activity(activity, row.Expanded); break;
            case ChatToolItem tool: layout.Tool(tool, row, expandable); break;
            case ChatNoticeItem notice: layout.Notice(notice, row.Expanded); break;
            case ChatQuestionItem question: layout.Question(question); break;
        }
        if (embed is not null && row.Item is ChatAssistantItem { A2ui: not null } or ChatToolItem { A2ui: not null } && embed(row, layout.inner) is > 0 and var height)
        {
            layout.y += 6;
            layout.EmbedTop = layout.y;
            layout.EmbedHeight = height;
            layout.y += height + 4;
        }
        layout.content = new Rect(layout.left, 4, layout.inner, Math.Max(0, layout.y - layout.trimmed - 4));
        layout.y += 4;
        Interlocked.Increment(ref live);
        Interlocked.Increment(ref built);
        Interlocked.Add(ref liveTexts, layout.texts.Count);
        return layout;
    }

    /// <summary>A row with nothing to show: a reply without text, a prompt without text or attachments.</summary>
    internal static bool IsEmpty(ChatItem item) => item switch
    {
        ChatAssistantItem { Streaming: false } assistant => string.IsNullOrWhiteSpace(assistant.Text) && assistant.A2ui is null,
        ChatUserItem user => string.IsNullOrWhiteSpace(user.Text) && user.Attachments is not { Count: > 0 },
        // A request is answered in the panel above the composer; the tool's own card is what stays in the list.
        ChatPermissionItem => true,
        ChatToolItem tool when ToolCards.Hidden(tool.Name) => true,
        ChatQuestionItem { Decision: ChatPermissionDecision.Pending } => true,
        ChatNoticeItem notice => string.IsNullOrWhiteSpace(notice.Text) && string.IsNullOrWhiteSpace(notice.Label) && notice.Sections.Count == 0 && notice.Servers.Count == 0,
        _ => false
    };

    public void Draw(DrawingContext context, bool hovered, double top = double.NegativeInfinity, double bottom = double.PositiveInfinity, IReadOnlyList<Rect>? marks = null, Rect? wash = null, string? copied = null)
    {
        // The row's own fills (a prompt's bubble) go under the blocks that sit inside them, never over.
        // A hover wash lies on the row's backdrop but under its small marks (a tool's status dot), so fills that hold the wash go first and the rest after it.
        var washed = wash is { } area && !plans.Any(plan => area.Bottom > plan.Top && area.Top < plan.Top + plan.Height);
        foreach (var fill in fills)
            if (!washed || fill.Bounds.Contains(wash!.Value)) context.DrawRectangle(fill.Brush, fill.Pen, fill.Bounds, fill.Radius, fill.Radius);
        if (washed) context.DrawRectangle(new SolidColorBrush(((ISolidColorBrush)Ui.Hover).Color, 0.6), null, wash!.Value, 4, 4);
        if (washed)
            foreach (var fill in fills)
                if (!fill.Bounds.Contains(wash!.Value)) context.DrawRectangle(fill.Brush, fill.Pen, fill.Bounds, fill.Radius, fill.Radius);
        foreach (var plan in plans)
        {
            var near = plan.Top + plan.Height >= top && plan.Top <= bottom;
            if (!near)
            {
                if (plan.Fragment is { } far) { far.Dispose(); plan.Fragment = null; }
                continue;
            }
            plan.Fragment ??= Fragment(plan.Piece, plan.Caret);
            var inside = marks?.Where(mark => mark.Bottom > plan.Top && mark.Top < plan.Top + plan.Height).Select(mark => mark.Translate(new Vector(0, -plan.Top))).ToList();
            var washInside = wash is { } over && over.Bottom > plan.Top && over.Top < plan.Top + plan.Height ? over.Translate(new Vector(0, -plan.Top)) : (Rect?)null;
            using (plansClip is { } shown ? context.PushClip(shown) : default)
            using (context.PushTransform(Matrix.CreateTranslation(0, plan.Top))) plan.Fragment.Draw(context, hovered, double.NegativeInfinity, double.PositiveInfinity, inside, washInside, copied);
        }
        DrawShapes(context);
        if (marks is not null)
            foreach (var mark in marks)
                if (!plans.Any(plan => mark.Bottom > plan.Top && mark.Top < plan.Top + plan.Height)) context.DrawRectangle(Ui.TextSelection, null, mark);
        foreach (var text in texts)
        {
            if (text.HoverOnly && !hovered) continue;
            if (text.Clip is { } clip)
                using (context.PushClip(clip)) text.Text.Draw(context, text.Origin);
            else text.Text.Draw(context, text.Origin);
        }
        foreach (var fade in overlays) context.DrawRectangle(fade.Brush, null, fade.Bounds);
        if (hovered || OperatingSystem.IsAndroid())
            foreach (var (bounds, code) in copies) DrawCopy(context, bounds, code == copied);
    }

    // The copy button over a code block's top-right corner: two sheets, or a check for a moment after a copy.
    private static void DrawCopy(DrawingContext context, Rect box, bool done)
    {
        context.DrawRectangle(Ui.Elevated, new Pen(Ui.BorderBrush), box, 4, 4);
        if (done)
        {
            var tick = new StreamGeometry();
            using (var g = tick.Open())
            {
                g.BeginFigure(new Point(box.X + 5, box.Y + 10), false);
                g.LineTo(new Point(box.X + 9, box.Y + 14));
                g.LineTo(new Point(box.X + 15, box.Y + 6));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(Ui.Accent, 1.6), tick);
            return;
        }
        var pen = new Pen(Ui.Muted, 1.2);
        context.DrawRectangle(null, pen, new Rect(box.X + 7, box.Y + 4, 8, 9), 1.5, 1.5);
        context.DrawRectangle(Ui.Elevated, pen, new Rect(box.X + 4, box.Y + 7, 8, 9), 1.5, 1.5);
    }

    public void Dispose()
    {
        foreach (var plan in plans) { plan.Fragment?.Dispose(); plan.Fragment = null; }
        foreach (var text in texts) text.Text.Dispose();
        Interlocked.Decrement(ref live);
        Interlocked.Add(ref liveTexts, -texts.Count);
        texts.Clear(); fills.Clear(); overlays.Clear(); hits.Clear(); copies.Clear(); geometries.Clear(); Spinners.Clear();
    }

    private (string Text, double Room, double Full)? toolTitle;

    /// <summary>For checks: the tool title, the width it was given and the width it needs untrimmed; null where the row has no tool header. Its drawn width is the first text's.</summary>
    internal (string Text, double Room, double Full, double Drawn)? ToolTitle() =>
        toolTitle is { } title && texts.Count > 0 ? (title.Text, title.Room, title.Full, texts[0].Text.Width) : null;

    private static int live, liveTexts, built;

    /// <summary>Layouts built since start; streaming and scrolling are bounded by how few of these they cost.</summary>
    public static int Built => Volatile.Read(ref built);

    /// <summary>Layouts built and not yet disposed, and the text layouts they hold: what the checks bound.</summary>
    public static int Live => Volatile.Read(ref live);

    public static int LiveTexts => Volatile.Read(ref liveTexts);

    private static Typeface Face(bool bold = false, bool italic = false) =>
        new(Ui.InterfaceFont, italic ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.SemiBold : Ui.InterfaceWeight);

    private static readonly Typeface Mono = new(Ui.CodeFont);

    private TextLayout Make(string text, IBrush brush, double size, double width, bool mono = false, bool bold = false, bool italic = false,
        int maxLines = 0, IReadOnlyList<ValueSpan<TextRunProperties>>? spans = null, bool noWrap = false) =>
        Sourced(text, new(text, mono ? Mono : Face(bold, italic), size, brush, textWrapping: noWrap ? TextWrapping.NoWrap : TextWrapping.Wrap, maxWidth: Math.Max(1, width),
            maxLines: maxLines, textTrimming: maxLines > 0 ? TextTrimming.CharacterEllipsis : null, textStyleOverrides: spans));

    private static TextLayout Sourced(string text, TextLayout layout)
    {
        Sources.AddOrUpdate(layout, text);
        return layout;
    }

    // A path too long for its room loses its leading folders, never the file name at its end.
    private string FitPath(string path, double room, double size)
    {
        bool Fits(string text)
        {
            using var layout = Make(text, Ui.TextBrush, size, 100000, mono: true, noWrap: true);
            return layout.Width <= room;
        }
        if (Fits(path)) return path;
        for (var at = path.IndexOf('/', 1); at >= 0; at = path.IndexOf('/', at + 1))
            if (Fits("\u2026" + path[at..])) return "\u2026" + path[at..];
        var from = path.LastIndexOf('/') + 1;
        while (from < path.Length - 1 && !Fits("\u2026" + path[from..])) from++;
        return "\u2026" + path[from..];
    }

    // The file name in a tool row becomes a target of its own, ahead of the row's toggle. A file that is gone or outside the chat's
    // folders stays plain text, as a reference to it in a reply does.
    private void FileHit(TextLayout layout, Point origin, int start, int length, (string Path, int Line) file)
    {
        if (length <= 0 || !(known?.Invoke(ToolPathReference + file.Path) ?? true)) return;
        foreach (var rect in layout.HitTestTextRange(start, length))
        {
            var width = Math.Min(rect.Width, layout.Width - rect.X);
            if (width > 0) hits.Add(new(new Rect(origin.X + rect.X, origin.Y + rect.Y, width, rect.Height), ChatHitKind.OpenFile, file.Line.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + file.Path));
        }
    }

    /// <summary>Marks a file reference as a tool call's own path, taken as written: it may hold spaces or have no extension.</summary>
    internal const char ToolPathReference = '\n';

    private Rect Place(TextLayout text, double x, double top, bool hoverOnly = false, bool selectable = true, Rect? clip = null)
    {
        texts.Add(new(new Point(x, top), text, hoverOnly, selectable && !hoverOnly, clip));
        return new Rect(x, top, text.Width, text.Height);
    }

    // A block of text at the running position; returns its bounds and advances.
    private Rect Block(string text, IBrush brush, double size, double indent = 0, bool mono = false, bool bold = false, bool italic = false,
        int maxLines = 0, IReadOnlyList<ValueSpan<TextRunProperties>>? spans = null, bool code = false)
    {
        if (code) (text, spans) = CodeSpans(text, brush, size);
        var layout = Make(text.Length == 0 ? " " : text, brush, size, inner - indent, mono, bold, italic, maxLines, spans);
        var bounds = Place(layout, left + indent, y);
        y += layout.Height;
        return bounds;
    }

    // A notice line is not Markdown: only its inline code is read, so paths, globs and underscores stay as written.
    private static (string Plain, IReadOnlyList<ValueSpan<TextRunProperties>> Spans) CodeSpans(string text, IBrush brush, double size)
    {
        var (plain, spans, _) = Markdown.Inline(text, brush, Ui.Accent, size, codeOnly: true);
        return (plain, spans);
    }

    private void Boxed(string text, IBrush brush, IBrush background, int maxLines = 0, double reserve = 0)
    {
        var layout = Make(text.Length == 0 ? " " : text, brush, 12, inner - 16 - reserve, mono: true, maxLines: maxLines);
        fills.Add(new(new Rect(left, y, inner, layout.Height + 12), background, 4, null));
        Place(layout, left + 8, y + 6);
        y += layout.Height + 12 + 2;
    }

    // Chevron and status dot share one centre: the middle of the header's first line, taken from its laid-out text.
    private static double LineCentre(TextLayout text, double top) => top + text.Height / 2;

    /// <summary>The vertical centres of the first chevron, the first status dot and the first text line, for checks; null where the row has none.</summary>
    internal (double? Chevron, double? Dot, double? Text) GlyphCentres() =>
        (geometries.Count > 0 ? geometries[0].Shape.Bounds.Center.Y : null,
            fills.Where(fill => fill.Bounds.Width == 7 && fill.Radius == 3.5).Select(fill => (double?)fill.Bounds.Center.Y).FirstOrDefault(),
            texts.Count > 0 ? texts[0].Origin.Y + texts[0].Text.Height / 2 : null);

    private void Chevron(double mid, bool open)
    {
        var pen = new Pen(Ui.Muted, 1.3);
        var x = left;
        var stroke = new StreamGeometry();
        using (var context = stroke.Open())
        {
            if (open) { context.BeginFigure(new Point(x + 1, mid - 1.5), false); context.LineTo(new Point(x + 4, mid + 1.5)); context.LineTo(new Point(x + 7, mid - 1.5)); }
            else { context.BeginFigure(new Point(x + 2, mid - 3), false); context.LineTo(new Point(x + 5, mid)); context.LineTo(new Point(x + 2, mid + 3)); }
            context.EndFigure(false);
        }
        geometries.Add((stroke, pen));
    }

    internal readonly List<(Geometry Shape, IPen Pen)> geometries = [];

    internal void DrawShapes(DrawingContext context)
    {
        foreach (var (shape, pen) in geometries) context.DrawGeometry(null, pen, shape);
    }

    // A fade to the fill of the box it sits in over the foot of a clipped block.
    private void Fade(Rect area, IBrush fill)
    {
        if (fill is not ISolidColorBrush solid) return;
        var color = solid.Color;
        var fade = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0), new GradientStop(color, 1)]
        };
        overlays.Add(new(area, fade, 0, null));
    }

    private const double UserClipHeight = 60;

    // The space a block leaves below itself, which the last block of a bubble does not need.
    private static double TrailingGap(Markdown.Piece piece) => piece.Kind switch { Markdown.Kind.Item => 2, Markdown.Kind.Code => Gap - 2, Markdown.Kind.Rule => 9, _ => Gap };

    // A human prompt is the one bubble: Markdown like a reply, clipped to about 60 pixels with Show more and Show less. A prompt that did not come from
    // a human is a collapsed row instead, as the extension draws a message from a plugin, channel or the SDK.
    private void User(ChatUserItem user, bool expanded)
    {
        if (user.Origin is { Kind: not "human" } origin)
        {
            var who = origin.Name is { Length: > 0 } name ? "@" + name : origin.Kind;
            Disclosure("Message from " + who, Preview(user.Text), expanded, () => Block(user.Text, Ui.TextBrush, 12, indent: 14));
            return;
        }
        var textWidth = inner - 2 * BubblePad;
        // The prompt is read as Markdown, like a reply; a prompt without any reads as the plain text it is, newlines kept.
        var boxTop = y;
        inset = BubblePad;
        var start = y + BubblePad;
        y = start;
        // An image marker the CLI wrote into the prompt is shown as a name with the path in its tooltip, never given to the renderer; the item's own text keeps it.
        var (shownText, chips) = ChatImageMarkers.Chips(user.Text, user.Attachments);
        var pieces = shownText.Length == 0 && chips.Count > 0 ? [] : Blocks(shownText, false);
        var contentHeight = pieces.Count == 0 ? 0 : y - start - TrailingGap(pieces[^1]);
        if (pieces.Count == 0 && chips.Count == 0)
        {
            using var blank = Make(" ", Ui.TextBrush, Ui.FontSize, textWidth);
            contentHeight = blank.Height;
        }
        var large = contentHeight > 64;
        var shown = large && !expanded ? UserClipHeight : contentHeight;
        if (large && !expanded)
        {
            plansClip = new Rect(left, start, inner, shown);
            Fade(new Rect(left + 1, start + shown - 11, inner - 2, 11), Ui.PromptFill);
        }
        var extra = (chips.Count > 0 ? 18 : 0) + (user.Queued ? 16 : 0) + (large ? 20 : 0);
        var box = new Rect(left, boxTop, inner, shown + 2 * BubblePad + extra);
        // The prompt wears the accent: a calm accent wash over the raised surface inside an accent-tinted outline.
        fills.Add(new(box, Ui.PromptFill, CardRadius, new Pen(Ui.PromptBorder)));
        var cursor = start + shown;
        if (chips.Count > 0)
        {
            var x = left + BubblePad;
            for (var index = 0; index < chips.Count; index++)
            {
                var (name, path) = chips[index];
                var piece = Make(index < chips.Count - 1 ? name + ", " : name, Ui.Muted, 12, Math.Max(1, left + BubblePad + textWidth - x), maxLines: 1);
                var bounds = Place(piece, x, cursor + 2);
                if (path.Length > 0) hits.Add(new(bounds, ChatHitKind.Tip, path));
                x += piece.WidthIncludingTrailingWhitespace;
            }
            cursor += 18;
        }
        if (user.Queued) { Place(Make("queued", Ui.Warning, 11, textWidth, maxLines: 1), left + BubblePad, cursor + 2, selectable: false); cursor += 16; }
        if (large)
        {
            var more = Make(expanded ? "Show less" : "Show more", Ui.Accent, 11, 120, maxLines: 1);
            var moreBox = Place(more, left + BubblePad, cursor + 2, selectable: false);
            hits.Add(new(moreBox.Inflate(4), ChatHitKind.Toggle));
        }
        y = box.Bottom;
        if (user.RanAhead) Block("Ran at once, while the assistant was working.", Ui.Muted, 11, italic: true);
        // Fork and rewind sit in a strip below a human prompt that has been taken up, so they never cover its text; the strip is one label high.
        if (user.Uuid is not null && !user.Queued)
        {
            var fork = Make("Fork", Ui.Accent, 11, 80);
            var rewind = Make("Rewind", Ui.Accent, 11, 80);
            var forkBox = Place(fork, box.Right - BubblePad - fork.Width, y + 2, hoverOnly: true);
            var rewindBox = Place(rewind, forkBox.Left - 12 - rewind.Width, y + 2, hoverOnly: true);
            hits.Add(new(forkBox.Inflate(3), ChatHitKind.Fork));
            hits.Add(new(rewindBox.Inflate(3), ChatHitKind.Rewind));
            y += fork.Height + 2;
        }
    }

    /// <summary>The first non-blank line, whitespace collapsed, cut at 512 characters: a collapsed row's preview.</summary>
    internal static string Preview(string? text)
    {
        var line = (text ?? "").Split('\n').Select(item => item.Trim()).FirstOrDefault(item => item.Length > 0) ?? "";
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\s+", " ");
        return line.Length > 512 ? line[..512] + "\u2026" : line;
    }

    // A row folded to one line with a chevron: its label, a colon and a preview, the body when opened.
    private void Disclosure(string label, string? preview, bool open, Action body, bool italic = false, bool code = false)
    {
        var text = preview is { Length: > 0 } ? label + ": " + preview : label;
        IReadOnlyList<ValueSpan<TextRunProperties>>? spans = null;
        if (code) (text, spans) = CodeSpans(text, Ui.Muted, 12);
        var head = Make(text, Ui.Muted, 12, inner - 20, italic: italic, maxLines: 1, spans: spans);
        Chevron(LineCentre(head, y + 3), open);
        Place(head, left + 14, y + 3);
        hits.Add(new(new Rect(left, y, inner, 22), ChatHitKind.Toggle));
        y += 24;
        if (open) { body(); y += 2; }
    }

    // Each block is laid out once to learn its height and let go; the ones near the viewport are laid out again when drawn.
    private void Assistant(ChatAssistantItem assistant)
    {
        var pieces = Blocks(assistant.Text, assistant.Streaming);
        if (assistant.Streaming && pieces.Count == 0)
        {
            fills.Add(new(new Rect(left, y + 2, 7, 14), Ui.Accent, 1, null));
            y += 22;
        }
        // A reply has no hover action: Copy is in the right-click menu.
        if (!assistant.Streaming) blocksBottom = y;
        if (pieces.Count > 0) trimmed = TrailingGap(pieces[^1]);
    }

    private IReadOnlyList<Markdown.Piece> Blocks(string text, bool streaming)
    {
        // A streaming reply ends in a caret; a streaming thinking block has none, and its last block closes dangling markers instead.
        var pieces = Markdown.Parse(text);
        for (var index = 0; index < pieces.Count; index++)
        {
            var caret = streaming && index == pieces.Count - 1;
            using var fragment = Fragment(pieces[index], caret);
            plans.Add(new BlockPlan(pieces[index], y, fragment.y, caret, [.. fragment.OwnParts().Select(part => part.Text)]));
            y += fragment.y;
        }
        return pieces;
    }

    private ChatRowLayout Fragment(Markdown.Piece piece, bool caret)
    {
        var fragment = new ChatRowLayout(left + inset + shift, left + inner - inset + rightPad, known, rightPad) { quiet = quiet };
        fragment.Piece(piece, caret);
        Interlocked.Increment(ref live);
        Interlocked.Add(ref liveTexts, fragment.texts.Count);
        return fragment;
    }

    private void Piece(Markdown.Piece piece, bool caret)
    {
        switch (piece.Kind)
        {
            case Markdown.Kind.Code:
                var boxTop = y;
                // The right edge is kept free for the copy button, so it never covers code.
                Boxed(piece.Text, Ui.TextBrush, Ui.Hover, 0, reserve: 24);
                var button = new Rect(left + inner - 26, boxTop + 4, 20, 20);
                hits.Add(new(button, ChatHitKind.CopyCode, piece.Text));
                copies.Add((button, piece.Text));
                y += Gap - 2;
                break;
            case Markdown.Kind.Rule:
                y += 6;
                fills.Add(new(new Rect(left, y, inner, 1), Ui.BorderBrush, 0, null));
                y += 9;
                break;
            case Markdown.Kind.Table:
                Table(piece);
                y += Gap;
                break;
            case Markdown.Kind.Item:
                var bullet = piece.Level * Indent + 16;
                var marker = Make(piece.Marker, Ui.Muted, BodySize, 40, maxLines: 1, italic: quiet);
                Place(marker, left + piece.Level * Indent, y, selectable: false);
                Rich(piece.Text, Body, BodySize, bullet, caret);
                y += 2;
                break;
            case Markdown.Kind.Quote:
                var top = y;
                Rich(piece.Text, Ui.Muted, BodySize, 12, caret);
                fills.Add(new(new Rect(left, top, 3, y - top), Ui.BorderBrush, 1, null));
                y += Gap;
                break;
            case Markdown.Kind.Heading:
                Rich(piece.Text, Body, quiet ? BodySize : Ui.FontSize + Math.Max(0, 4 - piece.Level), 0, caret, bold: true);
                y += Gap;
                break;
            default:
                Rich(piece.Text, Body, BodySize, 0, caret);
                y += Gap;
                break;
        }
    }

    private IBrush Body => quiet ? Ui.Muted : Ui.TextBrush;
    private double BodySize => quiet ? 12 : Ui.FontSize;

    // Inline Markdown as one layout: emphasis, code and links are style runs over it, and each link keeps the rectangles it covers as click targets.
    private void Rich(string markdown, IBrush ink, double size, double indent, bool caret, bool bold = false)
    {
        // In the quiet style the caret flag means "last block of a streaming text": no caret, but markers still open at its end close there.
        var (plain, spans, links) = Markdown.Inline(markdown, ink, Ui.Accent, size, known, italicBody: quiet, openEnd: quiet && caret);
        var layout = Make(plain.Length == 0 ? " " : plain, ink, size, inner - indent, bold: bold, italic: quiet, spans: spans);
        var origin = new Point(left + indent, y);
        texts.Add(new(origin, layout, false));
        foreach (var (start, length, url) in links)
        {
            linkGroups++;
            foreach (var rect in layout.HitTestTextRange(start, length))
                hits.Add(new(new Rect(origin.X + rect.X, origin.Y + rect.Y, rect.Width, rect.Height), ChatHitKind.Link, url, linkGroups));
        }
        if (caret && !quiet)
        {
            var end = layout.HitTestTextPosition(plain.Length);
            fills.Add(new(new Rect(origin.X + end.Right + 2, origin.Y + end.Y + 2, 7, Math.Max(10, end.Height - 4)), Ui.Accent, 1, null));
        }
        y += layout.Height;
    }

    private void Table(Markdown.Piece piece)
    {
        var rows = piece.Rows ?? [];
        var columns = Math.Max(1, rows.Count == 0 ? 1 : rows.Max(row => row.Count));
        var cellWidth = inner / columns;
        var top = y;
        for (var r = 0; r < rows.Count; r++)
        {
            var layouts = new List<TextLayout>();
            for (var c = 0; c < columns; c++)
            {
                var text = c < rows[r].Count ? rows[r][c] : "";
                var (plain, spans, _) = Markdown.Inline(text, Ui.TextBrush, Ui.Accent, 12, known);
                layouts.Add(Make(plain.Length == 0 ? " " : plain, Ui.TextBrush, 12, cellWidth - 12, bold: r == 0, spans: spans));
            }
            var height = layouts.Max(layout => layout.Height) + 8;
            if (r == 0) fills.Add(new(new Rect(left, y, inner, height), Ui.Hover, 0, null));
            for (var c = 0; c < columns; c++) Place(layouts[c], left + c * cellWidth + 6, y + 4);
            y += height;
            fills.Add(new(new Rect(left, y - 1, inner, 1), Ui.BorderBrush, 0, null));
        }
        for (var c = 0; c <= columns; c++) fills.Add(new(new Rect(left + c * cellWidth, top, 1, y - top), Ui.BorderBrush, 0, null));
        fills.Add(new(new Rect(left, top, inner, 1), Ui.BorderBrush, 0, null));
    }

    // Upstream's activity breadcrumb: what the steps amounted to, then the steps themselves when opened.
    internal static string Breadcrumb(IReadOnlyList<ChatItem> steps)
    {
        var parts = new List<string>();
        void Count(string what, int count, string one, string many) { if (count > 0) parts.Add($"{what} {count} {(count == 1 ? one : many)}"); }
        Count("Read", steps.Count(step => step is ChatToolItem { Name: "Read" or "NotebookRead" }), "file", "files");
        Count("Searched", steps.Count(step => step is ChatToolItem { Name: "Grep" or "Glob" or "LS" }), "time", "times");
        Count("Fetched", steps.Count(step => step is ChatToolItem { Name: "WebFetch" or "WebSearch" }), "page", "pages");
        if (steps.Any(step => step is ChatThinkingItem)) parts.Add("Thought");
        return string.Join(" \u00B7 ", parts);
    }

    private void Activity(ChatActivityItem activity, bool open)
    {
        var live = activity.Steps.Any(step => step is ChatToolItem { State: ChatToolState.Running or ChatToolState.Pending } or ChatThinkingItem { Streaming: true });
        var tag = Make(live ? "Working\u2026" : "Done", live ? Ui.Accent : Ui.Success, 11, 120, maxLines: 1);
        var tagBox = Place(tag, left + inner - tag.Width - 2, y + 4);
        var crumb = Make(Breadcrumb(activity.Steps), Ui.Muted, 12, Math.Max(40, tagBox.Left - left - 24), maxLines: 1);
        Chevron(LineCentre(crumb, y + 3), open);
        Place(crumb, left + 14, y + 3);
        hits.Add(new(new Rect(left, y, inner, 22), ChatHitKind.Toggle));
        y += 24;
        if (!open) return;
        // Thinking with the tools it led to nested beneath it, as upstream's thinking group.
        var nest = 0;
        foreach (var step in activity.Steps)
        {
            var line = step switch
            {
                ChatToolItem tool => $"{tool.Name}  {tool.Summary}",
                ChatThinkingItem thinking => "Thinking  " + Markdown.Inline(thinking.Text.ReplaceLineEndings(" "), Ui.Muted, Ui.Accent, 11).Plain,
                _ => ""
            };
            if (step is ChatThinkingItem) nest = 0;
            var indent = 14 + nest;
            // A step that read a file names it, and opens it.
            var file = step is ChatToolItem read && ToolCards.FileOf(read) is { } found && found.Path.StartsWith(read.Summary ?? "", StringComparison.Ordinal) ? found : ((string Path, int Line)?)null;
            var lead = 0;
            if (file is { } opened)
            {
                var prefix = ((ChatToolItem)step).Name + "  ";
                using var measured = Make(prefix, Ui.Muted, 11, 100000, mono: true, noWrap: true);
                lead = prefix.Length;
                line = prefix + FitPath(opened.Path, inner - indent - measured.WidthIncludingTrailingWhitespace, 11);
            }
            var origin = new Point(left + indent, y);
            Block(line, Ui.Muted, 11, indent: indent, mono: true, maxLines: 1);
            if (file is { } target) FileHit(texts[^1].Text, origin, lead, line.Length - lead, target);
            if (step is ChatThinkingItem) nest = 14;
        }
        y += 2;
    }

    private void Thinking(ChatThinkingItem thinking, bool open)
    {
        // Without text there is nothing to open: a static label, no chevron.
        var empty = string.IsNullOrWhiteSpace(thinking.Text);
        var head = Make(ToolCards.ThinkingLabel(thinking), Ui.Muted, 12, inner - 20, italic: true, maxLines: 1);
        if (!empty) Chevron(LineCentre(head, y + 2), open);
        var bounds = Place(head, left + (empty ? 0 : 14), y + 2);
        if (!empty) hits.Add(new(new Rect(left, y, inner, 22), ChatHitKind.Toggle));
        y += Math.Max(22, bounds.Height + 4);
        if (!open || empty) return;
        quiet = true;
        shift = 14;
        var pieces = Blocks(thinking.Text, thinking.Streaming);
        if (pieces.Count > 0) trimmed = TrailingGap(pieces[^1]);
    }

    private static string InputText(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Head(string text, int lines, out bool cut)
    {
        var index = -1;
        for (var count = 0; count < lines; count++)
        {
            index = text.IndexOf('\n', index + 1);
            if (index < 0) { cut = false; return text; }
        }
        cut = true;
        return text[..index];
    }

    /// <summary>
    /// A review verdict read from a tereditor review tool's output (the MCP <c>request_review</c> call), after upstream's RequestReviewCard:
    /// a one-line summary and the findings' comments. Null when the output is not a verdict, and the card is an ordinary tool card.
    /// </summary>
    internal static (string Summary, IReadOnlyList<string> Findings)? ReviewVerdict(string toolName, string? output)
    {
        if (!toolName.EndsWith("request_review", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(output)) return null;
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object) root = details;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("verdict", out var verdict) || verdict.ValueKind != JsonValueKind.String) return null;
            var title = root.TryGetProperty("itemTitle", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : "the change set";
            var findings = root.TryGetProperty("findings", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(finding => finding.ValueKind == JsonValueKind.String ? finding.GetString() ?? "" :
                    finding.ValueKind == JsonValueKind.Object ? (new[] { "comment", "text", "message", "title" }.Select(name => finding.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null).FirstOrDefault(text => text is not null) ?? "") : "").Where(text => text.Length > 0).ToList()
                : [];
            var blocked = root.TryGetProperty("blockedByOpenFindings", out var open) && open.TryGetInt32(out var count) ? count : 0;
            var summary = verdict.GetString() == "approve"
                ? $"Approved \u201C{title}\u201D" + (blocked > 0 ? $" \u00B7 {blocked} still open" : "")
                : $"Changes requested on \u201C{title}\u201D \u00B7 {findings.Count} {(findings.Count == 1 ? "finding" : "findings")}";
            return (summary, findings);
        }
        catch (JsonException) { return null; }
    }

    // One IN or OUT row: a label, and the text in a bordered box clipped to 60 pixels with a fade; a long text opens in full on a click.
    private void Grid(string label, string text, bool mono, string which)
    {
        const double labelWidth = 30, clip = 60;
        var top = y;
        var shown = Head(text, 12, out _);
        if (shown.Length > 700) shown = shown[..700];
        var layout = Make(shown.Length == 0 ? " " : shown, Ui.TextBrush, 12, inner - labelWidth - 14 - 16, mono: mono);
        var visible = Math.Min(layout.Height, clip);
        var box = new Rect(left + 14 + labelWidth, top, inner - 14 - labelWidth, visible + 10);
        fills.Add(new(box, Ui.Elevated, 4, new Pen(Ui.BorderBrush, 0.5)));
        Place(Make(label, Ui.Hint, 11, labelWidth, mono: true, maxLines: 1), left + 14, top + 5, selectable: false);
        Place(layout, box.X + 8, top + 5, clip: new Rect(box.X, top + 5, box.Width, visible));
        // Text clipped away is neither highlighted, selectable nor copied: the layout's source is the part that shows.
        var shownChars = 0;
        var lineTop = 0.0;
        foreach (var line in layout.TextLines)
        {
            if (lineTop >= visible) break;
            shownChars += line.Length;
            lineTop += line.Height;
        }
        if (shownChars < shown.Length) Sources.AddOrUpdate(layout, shown[..shownChars]);
        if (layout.Height > clip) Fade(new Rect(box.X + 1, box.Bottom - 5 - 11, box.Width - 2, 11), Ui.Elevated);
        if (ToolCards.Openable(text)) hits.Add(new(box, ChatHitKind.OpenText, which));
        y = box.Bottom + 4;
    }

    private void Tool(ChatToolItem tool, ChatRow row, bool expandable)
    {
        if (tool.Display == ChatToolDisplay.Wait) { Wait(tool, row.Expanded); return; }
        var review = ReviewVerdict(tool.Name, tool.Output);
        var checklist = tool.Name == "TodoWrite";
        var plan = tool.Name == "ExitPlanMode";
        var open = row.Expanded || checklist || plan;
        var dot = ToolCards.StatusOf(tool) switch
        {
            ToolCards.Dot.Failure => Ui.Danger,
            ToolCards.Dot.Denied => Ui.Warning,
            ToolCards.Dot.Success => Ui.Success,
            _ => Ui.Accent
        };
        var head = ToolCards.Header(tool);
        // The title takes the row's width after the chevron, the dot and the subagent link; the summary gets what it leaves.
        var thread = tool.Name is "Task" or "Agent" ? Make("Open thread", Ui.Accent, 11, 100, maxLines: 1) : null;
        var nameRoom = inner - 30 - (thread is null ? 0 : thread.Width + 12);
        var name = Make(head.Name, Ui.TextBrush, 12, nameRoom, bold: true, maxLines: 1, noWrap: true);
        toolTitle = (head.Name, nameRoom, Make(head.Name, Ui.TextBrush, 12, 100000, bold: true, maxLines: 1, noWrap: true).Width);
        var centre = LineCentre(name, y + 3);
        Chevron(centre, open);
        fills.Add(new(new Rect(left + 14, centre - 3.5, 7, 7), dot, 3.5, null));
        var nameBox = Place(name, left + 28, y + 3);
        var right = left + inner - 2;
        // A subagent's thread opens in its own dialog, live.
        if (thread is not null)
        {
            var threadBox = Place(thread, right - thread.Width, y + 4);
            hits.Add(new(threadBox.Inflate(3), ChatHitKind.OpenThread, tool.Id));
            right = threadBox.Left - 12;
        }
        if (right - nameBox.Right - 8 >= 20)
        {
            var room = right - nameBox.Right - 8;
            var text = review?.Summary ?? head.Secondary;
            // What of the text names the call's file: all of it (a path), or the file name it starts with.
            var file = review is null ? ToolCards.FileOf(tool) : null;
            var named = 0;
            if (file is { } found)
            {
                var basename = ToolCards.Basename(found.Path);
                if (text.Length > 0 && found.Path.StartsWith(text, StringComparison.Ordinal) && text != basename) named = (text = FitPath(found.Path, room, 12)).Length;
                else if (basename.Length > 0 && text.StartsWith(basename, StringComparison.Ordinal)) named = basename.Length;
            }
            var summary = Make(text, Ui.Muted, 12, room, mono: true, maxLines: 1);
            var origin = new Point(nameBox.Right + 8, y + 3);
            Place(summary, origin.X, origin.Y);
            if (file is { } target) FileHit(summary, origin, 0, named, target);
        }
        hits.Add(new(new Rect(left, y, inner, 22), ChatHitKind.Toggle));
        y += 24;
        if (tool.Name == "Workflow" && tool.State is not (ChatToolState.Failed or ChatToolState.Denied))
        {
            WorkflowProgress(tool);
            if (!open) WorkflowChips(tool);
        }
        else if (ToolCards.Secondary(tool) is { Length: > 0 } line)
        {
            var lineBox = Block(line, Ui.Muted, 11, indent: 28);
            if (tool.Name is "Grep" or "Glob" or "Search" && !string.IsNullOrEmpty(tool.Output)) hits.Add(new(lineBox, ChatHitKind.OpenText, "out"));
            y += 2;
        }
        if (!open) return;
        if (tool.Display == ChatToolDisplay.Script) { ScriptBody(tool); return; }
        var input = tool.Input;
        switch (tool.Name)
        {
            case "ExitPlanMode":
                PlanBody(InputText(input, "plan"));
                break;
            case "Skill":
                // The skill's name stays in the header; the request after it reads as ordinary text.
                if (InputText(input, "args") is { Length: > 0 } request) Block(request, Ui.TextBrush, 12, indent: 14);
                break;
            case "Edit" or "MultiEdit" or "Write" or "NotebookEdit":
                var path = tool.FilePath ?? InputText(input, "file_path");
                if (path.Length > 0)
                {
                    const string label = "Open diff: ";
                    using var measured = Make(label, Ui.Accent, 12, 100000, mono: true, noWrap: true);
                    var link = Make(label + FitPath(path, inner - 8 - measured.WidthIncludingTrailingWhitespace, 12), Ui.Accent, 12, inner - 8, mono: true, maxLines: 1);
                    var linkBox = Place(link, left + 4, y);
                    hits.Add(new(linkBox.Inflate(2), ChatHitKind.OpenDiff));
                    y += link.Height + 4;
                }
                var oldText = InputText(input, "old_string");
                var newText = tool.Name == "Write" ? InputText(input, "content") : tool.Name == "NotebookEdit" ? InputText(input, "new_source") : InputText(input, "new_string");
                if (oldText.Length > 0) Boxed(Prefixed("- ", Head(oldText, PreviewLines, out _)), Ui.Danger, Ui.DangerWash);
                if (newText.Length > 0) Boxed(Prefixed("+ ", Head(newText, PreviewLines, out _)), Ui.Success, Ui.SuccessWash);
                break;
            case "TodoWrite":
                Checklist(input);
                break;
            case "Workflow":
                foreach (var detail in ToolCards.WorkflowLines(tool)) Block(Head(detail, 6, out _), Ui.Muted, 12, indent: 14);
                WorkflowAgents(tool);
                if (tool.TaskResult is { Length: > 0 } report) Block(Head(report, PreviewLines, out _), Ui.TextBrush, 12, indent: 14);
                break;
        }
        var rows = ToolCards.Rows(tool);
        if (rows.In && InTextOf(tool) is { Length: > 0 } inText) Grid("IN", inText, tool.Name is "Bash" or "PowerShell" || tool.Input.ValueKind == JsonValueKind.Object, "in");
        var output = row.Full ?? tool.Output;
        if (review is { Findings.Count: > 0 } verdictCard)
        {
            foreach (var finding in verdictCard.Findings) Block("\u2022 " + finding, Ui.TextBrush, 12, indent: 14);
            output = null;
        }
        if (!string.IsNullOrEmpty(output) && (rows.Out || tool.State == ChatToolState.Failed))
            Grid("OUT", output, true, "out");
        if (tool.OutputTruncated && row.Full is null)
        {
            var load = Make("Load full output", Ui.Accent, 12, 200, maxLines: 1);
            var box = Place(load, left + 4, y);
            hits.Add(new(box.Inflate(2), ChatHitKind.LoadFull));
            y += load.Height + 4;
        }
    }

    private static string InTextOf(ChatToolItem tool) => ToolCards.InText(tool);

    /// <summary>The input field a user may change before allowing the call, by tool; null when the tool has none.</summary>
    internal static string? Editable(ChatPermissionItem permission) => permission.Input.ValueKind != JsonValueKind.Object ? null : permission.ToolName switch
    {
        "Bash" => "command",
        "Edit" => "new_string",
        "Write" => "content",
        "WebFetch" => "url",
        "Grep" or "Glob" => "pattern",
        _ => null
    } is { } field && permission.Input.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? field : null;

    private static string Prefixed(string prefix, string text) => prefix + text.Replace("\n", "\n" + prefix);

    /// <summary>Where the turning marks of running agents go, in the row's coordinates; the list puts a <see cref="ChatSpinner"/> on each.</summary>
    internal List<Point> Spinners { get; } = [];

    private const double SpinnerSize = 8;

    // The workflow's one line under its header: "3/6", a thin bar (done, then failed) and how it stands.
    private void WorkflowProgress(ChatToolItem tool)
    {
        var (count, text) = ToolCards.WorkflowStatus(tool);
        var x = left + 28;
        var right = left + inner;
        var height = 0.0;
        if (count is not null)
        {
            var agents = tool.WorkflowAgents!;
            var label = Make(count, Ui.TextBrush, 11, 80, maxLines: 1);
            Place(label, x, y);
            height = label.Height;
            x += label.Width + 8;
            var width = Math.Clamp(right - x - 120, 24, 96);
            var track = new Rect(x, y + height / 2 - 2, width, 4);
            fills.Add(new(track, Ui.BorderBrush, 2, null));
            var done = width * agents.Count(agent => agent.State == ChatAgentState.Done) / agents.Count;
            var failed = width * agents.Count(agent => agent.State == ChatAgentState.Failed) / agents.Count;
            if (done > 0) fills.Add(new(new Rect(track.X, track.Y, done, track.Height), Ui.Success, 2, null));
            if (failed > 0) fills.Add(new(new Rect(track.X + done, track.Y, failed, track.Height), Ui.Danger, 2, null));
            x += width + 8;
        }
        var status = Make(text, tool.TaskStatus == ChatTaskStatus.Failed ? Ui.Danger : Ui.Muted, 11, Math.Max(20, right - x), maxLines: 1);
        Place(status, x, y);
        height = Math.Max(height, status.Height);
        // The task id is for whoever asks for it, not for the line.
        if (tool.TaskId is { Length: > 0 } id) hits.Add(new(new Rect(left + 28, y, Math.Max(1, inner - 28), height), ChatHitKind.Tip, "Task " + id));
        y += height + 3;
    }

    /// <summary>How many agents a closed workflow card shows as chips before it counts the rest.</summary>
    internal const int ChipLimit = 16;

    // A closed card names each agent in a chip with its state, in spawn order; what failed is also said below, so no one has to open the card.
    private void WorkflowChips(ChatToolItem tool)
    {
        var live = ToolCards.WorkflowLive(tool);
        if (tool.WorkflowAgents is { Count: > 0 } agents)
        {
            // Past the limit the failed and running ones keep their places.
            var shown = agents.OrderBy(agent => agent.State switch { ChatAgentState.Failed => 0, ChatAgentState.Running => 1, _ => 2 }).Take(ChipLimit).OrderBy(agent => agent.Index).ToList();
            const double chipHeight = 18, gap = 4;
            var from = left + 28;
            var right = left + inner;
            var x = from;
            void Chip(string label, IBrush mark, string? glyph, bool spins, bool failed, string tip)
            {
                var lead = glyph is null && !spins ? 6 : 19;
                var text = Make(label, failed ? Ui.Danger : Ui.TextBrush, 11, Math.Clamp(right - from - lead - 6, 20, 180), maxLines: 1);
                var width = lead + text.Width + 6;
                if (x > from && x + width > right) { x = from; y += chipHeight + gap; }
                var box = new Rect(x, y, width, chipHeight);
                fills.Add(new(box, failed ? Ui.DangerWash : Ui.Elevated, 4, new Pen(failed ? Ui.Danger : Ui.BorderBrush, 0.5)));
                if (spins) Spinners.Add(new Point(x + 6, y + (chipHeight - SpinnerSize) / 2));
                else if (glyph is not null)
                {
                    var symbol = Make(glyph, mark, 11, 14, maxLines: 1);
                    Place(symbol, x + 5, y + (chipHeight - symbol.Height) / 2, selectable: false);
                }
                Place(text, x + lead, y + (chipHeight - text.Height) / 2);
                hits.Add(new(box, ChatHitKind.Tip, tip));
                x += width + gap;
            }
            foreach (var agent in shown)
            {
                var (mark, text) = ToolCards.AgentRow(agent, live);
                var spins = live && agent.State == ChatAgentState.Running;
                var brush = agent.State switch { ChatAgentState.Done => Ui.Success, ChatAgentState.Failed => Ui.Danger, _ => Ui.Muted };
                Chip(Preview(agent.Label), brush, spins ? null : mark, spins, agent.State == ChatAgentState.Failed, text);
            }
            if (agents.Count > shown.Count) Chip($"+{agents.Count - shown.Count} more", Ui.Muted, null, false, false, "Open the card to see every agent.");
            y += chipHeight + 3;
            var failures = agents.Where(agent => agent.State == ChatAgentState.Failed).ToList();
            foreach (var agent in failures.Take(3))
                Block(ToolCards.AgentRow(agent, live).Text, Ui.Danger, 11, indent: 28, maxLines: 1);
            if (failures.Count > 3) Block($"+{failures.Count - 3} more failed", Ui.Danger, 11, indent: 28, maxLines: 1);
        }
        // A run that failed as a whole says why even when no agent did.
        if (tool.TaskStatus == ChatTaskStatus.Failed && tool.TaskSummary is { Length: > 0 } reason) Block(Preview(reason), Ui.Danger, 11, indent: 28, maxLines: 2);
        y += 2;
    }

    // The agents of a workflow under their phases, one line each: a status mark, the label, what it last did or its result, and how long it took.
    private void WorkflowAgents(ChatToolItem tool)
    {
        if (tool.WorkflowAgents is not { Count: > 0 } agents) return;
        var live = ToolCards.WorkflowLive(tool);
        void Rows(IEnumerable<ChatWorkflowAgent> group, double indent)
        {
            foreach (var agent in group)
            {
                var (mark, text) = ToolCards.AgentRow(agent, live);
                var brush = agent.State switch { ChatAgentState.Done => Ui.Success, ChatAgentState.Failed => Ui.Danger, _ => Ui.Muted };
                if (live && agent.State == ChatAgentState.Running) Spinners.Add(new Point(left + indent + 2, y + 4));
                else Place(Make(mark, brush, 12, 14, maxLines: 1), left + indent, y, selectable: false);
                Block(text, agent.State == ChatAgentState.Failed ? Ui.Danger : Ui.TextBrush, 12, indent: indent + 16, maxLines: 2);
            }
        }
        var phases = tool.WorkflowPhases ?? [];
        Rows(agents.Where(agent => agent.Phase is null or "" || !phases.Contains(agent.Phase)), 14);
        foreach (var phase in phases)
        {
            var group = agents.Where(agent => agent.Phase == phase).ToList();
            var done = group.Count(agent => agent.State == ChatAgentState.Done);
            Block(group.Count == 0 ? phase : $"{phase} \u00B7 {done} of {group.Count}", Ui.Muted, 11, indent: 14, bold: true, maxLines: 1);
            Rows(group, 22);
        }
        y += 2;
    }

    private void Checklist(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("todos", out var todos) || todos.ValueKind != JsonValueKind.Array) return;
        foreach (var todo in todos.EnumerateArray())
        {
            var status = InputText(todo, "status");
            var content = InputText(todo, status == "in_progress" && InputText(todo, "activeForm").Length > 0 ? "activeForm" : "content");
            var mark = status switch { "completed" => "☑", "in_progress" => "◐", _ => "☐" };
            var done = status == "completed";
            IReadOnlyList<ValueSpan<TextRunProperties>>? spans = done ? [new ValueSpan<TextRunProperties>(2, content.Length, new GenericTextRunProperties(Face(), 12, TextDecorations.Strikethrough, Ui.Muted))] : null;
            Block(mark + " " + content, done ? Ui.Muted : Ui.TextBrush, 12, indent: 14, spans: spans);
        }
        y += 2;
    }

    // The plan Claude proposes, read as Markdown inside a tinted card.
    private void PlanBody(string plan)
    {
        var top = y;
        y += 6;
        foreach (var piece in Markdown.Parse(plan.Length == 0 ? "(no plan text)" : plan)) Piece(piece, false);
        fills.Insert(0, new(new Rect(left, top, inner, y - top), Ui.InfoWash, 6, new Pen(Ui.BorderBrush)));
    }

    // Notices by category, after the extension: interrupts and meta lines are italic, a task notification is its summary, a peer message or a
    // wrapped notice is a folded row, a command is its record, a compaction a folded row, and a failure a card with Try again.
    private void Notice(ChatNoticeItem notice, bool open)
    {
        switch (notice.Category)
        {
            case ChatNoticeKinds.Interrupt or ChatNoticeKinds.Meta or ChatNoticeKinds.Skipped or ChatNoticeKinds.RefusalFallback:
                Block(notice.Text, Ui.Muted, 12, italic: notice.Category != ChatNoticeKinds.Skipped, code: true);
                return;
            case ChatNoticeKinds.TaskNotification:
                if (notice.Sections.Count == 0) Block(notice.Text, Ui.Muted, 12, italic: true, code: true);
                else Disclosure(notice.Text, null, open, () => Sections(notice), italic: true, code: true);
                return;
            case ChatNoticeKinds.Peer:
                Disclosure(notice.Label is { Length: > 0 } lead ? lead : "Sender not recorded", Preview(notice.Detail ?? notice.Text), open, () => Block(notice.Detail ?? notice.Text, Ui.TextBrush, 12, indent: 14), code: true);
                return;
            case ChatNoticeKinds.Wrapped:
                Disclosure(notice.Label ?? notice.Text, null, open, () => Block(notice.Detail ?? notice.Text, Ui.TextBrush, 12, indent: 14));
                return;
            case ChatNoticeKinds.BashOutput when notice.Command is { } command:
                BashCard(notice, command, open);
                return;
            case ChatNoticeKinds.BashOutput:
                Disclosure(notice.Label ?? "Terminal command output", null, open, () => Sections(notice));
                return;
            case ChatNoticeKinds.Command:
                if (notice.Sections.Count == 0) Block(notice.Text, Ui.TextBrush, 12, mono: true);
                else Disclosure(notice.Text, null, open, () => Sections(notice));
                return;
            case ChatNoticeKinds.CommandResult:
                if (notice.Detail is null && notice.Level != ChatNoticeLevel.Error)
                {
                    var (line, spans) = CodeSpans(notice.Text, Ui.Muted, 12);
                    var chip = Make(line, Ui.Muted, 12, inner - 20, italic: true, maxLines: 1, spans: spans);
                    fills.Add(new(new Rect(left, y, Math.Min(inner, chip.Width + 16), chip.Height + 6), Ui.Hover, 4, null));
                    Place(chip, left + 8, y + 3);
                    y += chip.Height + 8;
                }
                else Boxed(notice.Detail ?? notice.Text, notice.Level == ChatNoticeLevel.Error ? Ui.Danger : Ui.TextBrush, notice.Level == ChatNoticeLevel.Error ? Ui.DangerWash : Ui.Hover);
                return;
            case ChatNoticeKinds.Diagnostics:
                Block("\u26A0 " + notice.Text, Ui.Warning, 12, code: true);
                foreach (var section in notice.Sections) Block(section.Label + (section.Text.Length > 0 ? ": " + section.Text : ""), Ui.Muted, 11, indent: 14, mono: true);
                return;
            case ChatNoticeKinds.Compaction:
                Disclosure(notice.Text.StartsWith("Compacted", StringComparison.Ordinal) ? notice.Text : "Compacted chat \u00B7 " + notice.Text, null, open,
                    () => Block(notice.Detail ?? "Conversation was compacted to free up context.", Ui.Muted, 12, indent: 14));
                return;
            case ChatNoticeKinds.Failure:
                var top = y;
                y += 6;
                Block(notice.Text, Ui.Danger, 12, indent: 10, code: true);
                if (notice.Subtype is { Length: > 0 } subtype) Block(subtype, Ui.Muted, 11, indent: 10, mono: true);
                // What is known behind the line (codes, the agent's reason, its error output): closed by default, selectable when open.
                if (notice.Detail is { Length: > 0 } failureDetail) Disclosure("Details", null, open, () => Block(failureDetail, Ui.TextBrush, 11, indent: 14, mono: true));
                if (notice.Retryable == true)
                {
                    var label = Make("Try again", Ui.TextBrush, 12, 120, maxLines: 1, bold: true);
                    var box = new Rect(left + 10, y + 2, label.Width + 20, label.Height + 10);
                    fills.Add(new(box, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
                    Place(label, box.X + 10, box.Y + 5);
                    hits.Add(new(box, ChatHitKind.Retry));
                    y = box.Bottom;
                }
                if (notice.Action is { } noticeAction)
                {
                    // The button runs one command line in a terminal; hovering shows the whole line.
                    var actionLabel = Make(noticeAction.Label, Ui.TextBrush, 12, Math.Max(80, inner - 40), maxLines: 1, bold: true);
                    var actionBox = new Rect(left + 10, y + 2, actionLabel.Width + 20, actionLabel.Height + 10);
                    fills.Add(new(actionBox, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
                    Place(actionLabel, actionBox.X + 10, actionBox.Y + 5);
                    hits.Add(new(actionBox, ChatHitKind.NoticeAction, noticeAction.Command));
                    y = actionBox.Bottom;
                }
                foreach (var request in notice.Requests)
                {
                    var requestLabel = Make(request.Label, Ui.TextBrush, 12, Math.Max(80, inner - 40), maxLines: 1, bold: true);
                    var requestBox = new Rect(left + 10, y + 2, requestLabel.Width + 20, requestLabel.Height + 10);
                    fills.Add(new(requestBox, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
                    Place(requestLabel, requestBox.X + 10, requestBox.Y + 5);
                    hits.Add(new(requestBox, ChatHitKind.NoticeRequest, request.Request));
                    y = requestBox.Bottom;
                }
                y += 6;
                fills.Insert(0, new(new Rect(left, top, inner, y - top), Ui.DangerWash, 6, new Pen(Ui.Danger)));
                return;
            case ChatNoticeKinds.Retry:
                Block("\u21BB " + notice.Text, Ui.Warning, 12, italic: true, code: true);
                return;
            case ChatNoticeKinds.Restart:
                Block("\u21BA " + notice.Text, Ui.Muted, 12, italic: true, code: true);
                return;
            case ChatNoticeKinds.SideAnswer:
                SideCard(notice);
                return;
            case ChatNoticeKinds.Servers:
                ServersCard(notice);
                return;
        }
        Block(notice.Text, notice.Level switch { ChatNoticeLevel.Error => Ui.Danger, ChatNoticeLevel.Warning => Ui.Warning, _ => Ui.Muted }, 12, italic: notice.Level == ChatNoticeLevel.Info, code: true);
    }

    // A /btw side question: a tinted card apart from the conversation with the question, the answer as Markdown and Dismiss at the right.
    private void SideCard(ChatNoticeItem notice)
    {
        var top = y;
        var failed = notice.Level == ChatNoticeLevel.Error;
        y += 6;
        var dismiss = Make("Dismiss", Ui.TextBrush, 12, 80, maxLines: 1);
        var box = new Rect(left + inner - dismiss.Width - 18, y, dismiss.Width + 12, 20);
        fills.Add(new(box, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
        Place(dismiss, box.X + 6, box.Y + 2, selectable: false);
        hits.Add(new(box, ChatHitKind.DismissSide));
        var head = Make("/btw " + notice.Label, Ui.Muted, 12, Math.Max(1, inner - 28 - box.Width), bold: true, maxLines: 2);
        Place(head, left + 10, y + 2);
        y += Math.Max(head.Height + 6, 24);
        if (notice.Running && notice.Text.Length == 0) Block("Answering\u2026", Ui.Muted, 12, indent: 10, italic: true);
        else if (failed) Block(notice.Text, Ui.Danger, 12, indent: 10, code: true);
        else foreach (var piece in Markdown.Parse(notice.Text)) Piece(piece, false);
        Block("Side question. It is not added to the conversation.", Ui.Hint, 11, indent: 10, italic: true);
        y += 6;
        fills.Insert(0, new(new Rect(left, top, inner, y - top), failed ? Ui.DangerWash : Ui.InfoWash, 6, new Pen(failed ? Ui.Danger : Ui.Accent)));
    }

    // The agent's servers: a name and its state on one line, what went wrong under it, then the row's buttons, which wrap when the chat is narrow.
    private void ServersCard(ChatNoticeItem notice)
    {
        var top = y;
        y += 6;
        if (notice.Label is { Length: > 0 } title) Block(title, Ui.Muted, 12, indent: 10);
        if (notice.Text.Length > 0) Block(notice.Text, Ui.Muted, 12, indent: 10);
        foreach (var server in notice.Servers)
        {
            y += 4;
            var state = Make(server.State, server.Tone switch { ChatServerTone.Good => Ui.Success, ChatServerTone.Warning => Ui.Warning, ChatServerTone.Bad => Ui.Danger, _ => Ui.Muted }, 11, Math.Max(1, inner / 2), maxLines: 1);
            var name = Make(server.Name, Ui.TextBrush, 12, Math.Max(1, inner - 32 - state.Width), maxLines: 1, bold: true);
            Place(name, left + 10, y);
            Place(state, left + 10 + name.Width + 8, y + 1);
            y += Math.Max(name.Height, state.Height) + 2;
            if (server.Message is { Length: > 0 } message) Block(message, server.Tone == ChatServerTone.Bad ? Ui.Danger : Ui.Muted, 11, indent: 10);
            var x = left + 10;
            var bottom = y;
            foreach (var request in server.Requests)
            {
                var label = Make(request.Label, Ui.TextBrush, 12, Math.Max(40, inner - 40), maxLines: 1);
                if (x > left + 10 && x + label.Width + 16 > left + inner - 10) (x, y) = (left + 10, bottom + 4);
                var box = new Rect(x, y, label.Width + 16, label.Height + 6);
                fills.Add(new(box, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
                Place(label, box.X + 8, box.Y + 3, selectable: false);
                hits.Add(new(box, ChatHitKind.NoticeRequest, request.Request));
                x = box.Right + 6;
                bottom = box.Bottom;
            }
            y = bottom + 4;
        }
        y += 4;
        fills.Insert(0, new(new Rect(left, top, inner, y - top), Ui.Hover, 6, new Pen(Ui.BorderBrush)));
    }

    // A bash-mode command: "! command" with how it ended, its output below, and Stop at the right while it runs.
    private void BashCard(ChatNoticeItem notice, string command, bool open)
    {
        var code = notice.Sections.FirstOrDefault(section => section.Label == "Exit code")?.Text;
        var state = notice.Running ? "running\u2026" : code is null ? "" : code == "stopped" ? "stopped" : "exit " + code;
        var line = command.Split('\n')[0].Trim();
        var text = "! " + line + (command.Contains('\n') ? " \u2026" : "") + (state.Length > 0 ? " \u00B7 " + state : "");
        var reserved = 0.0;
        if (notice.Running)
        {
            var stop = Make("Stop", Ui.Danger, 12, 80, maxLines: 1, bold: true);
            var box = new Rect(left + inner - stop.Width - 16, y + 1, stop.Width + 12, 20);
            fills.Add(new(box, Ui.Elevated, 4, new Pen(Ui.BorderBrush)));
            Place(stop, box.X + 6, box.Y + 2);
            hits.Add(new(box, ChatHitKind.StopShell));
            reserved = box.Width + 8;
        }
        var head = Make(text, code is not null && code != "" && !notice.Running ? Ui.Danger : Ui.Muted, 12, inner - 20 - reserved, maxLines: 1, mono: true);
        var expanded = open || notice.Running;
        Chevron(LineCentre(head, y + 3), expanded);
        Place(head, left + 14, y + 3);
        hits.Add(new(new Rect(left, y, inner - reserved, 22), ChatHitKind.Toggle));
        y += 24;
        if (expanded) { Sections(notice); y += 2; }
    }

    private void Sections(ChatNoticeItem notice)
    {
        foreach (var section in notice.Sections)
        {
            Block(section.Label, Ui.Hint, 11, indent: 14, bold: true);
            Block(section.Text, Ui.TextBrush, 12, indent: 14, mono: true);
        }
    }

    // A settled AskUserQuestion is a status line, as the extension's answered card: Answered with the count and the answers, No answer, Declined or
    // Session ended before an answer. A pending one is shown above the composer, not here.
    private void Question(ChatQuestionItem item)
    {
        switch (item.Outcome ?? (item.Decision == ChatPermissionDecision.Allowed ? "answered" : "declined"))
        {
            case "answered":
                var count = item.Questions.Count;
                Block($"Answered \u00B7 {count} {(count == 1 ? "question" : "questions")}", Ui.Success, 12, bold: true);
                foreach (var question in item.Questions)
                    Block($"{question.Question} \u2192 {(item.Answers is { } answers && answers.TryGetValue(question.Question, out var answer) ? answer : "")}", Ui.Muted, 12, indent: 14);
                break;
            case "no-answer": Block("No answer", Ui.Muted, 12, italic: true); break;
            case "session-ended": Block("Session ended before an answer", Ui.Muted, 12, italic: true); break;
            default:
                Block("Declined", Ui.Warning, 12, bold: true);
                if (item.Reason is { Length: > 0 } reason) Block(reason, Ui.Muted, 12, indent: 14);
                break;
        }
    }
}

/// <summary>
/// A small Markdown reader for drawn rows (a reply is read here rather than through the kit preview, whose control tree
/// per block would break bounded realization): fenced code, headings, nested and ordered lists, block quotes, rules,
/// tables, and inline emphasis, code, strikethrough and links. A link is clickable only when <see cref="SafeLink"/> says so.
/// </summary>
internal static class Markdown
{
    internal enum Kind { Paragraph, Heading, Code, Item, Quote, Rule, Table }

    internal sealed record Piece(Kind Kind, string Text, int Level = 0, string Marker = "", IReadOnlyList<IReadOnlyList<string>>? Rows = null);

    // One backtick on each side and something between them on one line: a run of two or more never opens or closes it.
    private static readonly System.Text.RegularExpressions.Regex LoneCodeSpan = new(@"(?<!`)`(?!`)([^`\n]+)`(?!`)");
    private static readonly System.Text.RegularExpressions.Regex ItemLine = new(@"^(\s*)([-*+]|\d{1,9}[.)])\s+(.*)$");
    private static readonly System.Text.RegularExpressions.Regex RuleLine = new(@"^\s*([-*_])(\s*\1){2,}\s*$");
    private static readonly System.Text.RegularExpressions.Regex TableSeparator = new(@"^\s*\|?\s*:?-{1,}:?\s*(\|\s*:?-{1,}:?\s*)*\|?\s*$");

    private static IReadOnlyList<string> Cells(string line)
    {
        var text = line.Trim();
        if (text.StartsWith('|')) text = text[1..];
        if (text.EndsWith('|')) text = text[..^1];
        return [.. text.Split('|').Select(cell => cell.Trim())];
    }

    public static IReadOnlyList<Piece> Parse(string text)
    {
        var pieces = new List<Piece>();
        var paragraph = new StringBuilder();
        var code = new StringBuilder();
        var fence = "";
        var lines = text.Replace("\r", "").Split('\n');
        void Flush()
        {
            if (paragraph.Length > 0) pieces.Add(new(Kind.Paragraph, paragraph.ToString()));
            paragraph.Clear();
        }
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.TrimStart();
            if (fence.Length > 0)
            {
                if (trimmed.StartsWith(fence, StringComparison.Ordinal)) { pieces.Add(new(Kind.Code, code.ToString().TrimEnd('\n'))); code.Clear(); fence = ""; }
                else code.Append(line).Append('\n');
                continue;
            }
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                Flush();
                fence = trimmed[..3];
                continue;
            }
            if (line.Trim().Length == 0) { Flush(); continue; }
            var level = trimmed.TakeWhile(c => c == '#').Count();
            if (level is > 0 and <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                Flush();
                pieces.Add(new(Kind.Heading, trimmed[(level + 1)..].Trim(), level));
                continue;
            }
            if (RuleLine.IsMatch(line)) { Flush(); pieces.Add(new(Kind.Rule, "")); continue; }
            if (trimmed.StartsWith('>'))
            {
                Flush();
                var quote = new StringBuilder();
                while (index < lines.Length && lines[index].TrimStart().StartsWith('>'))
                {
                    var inner = lines[index].TrimStart()[1..];
                    quote.Append(inner.StartsWith(' ') ? inner[1..] : inner).Append('\n');
                    index++;
                }
                index--;
                pieces.Add(new(Kind.Quote, quote.ToString().TrimEnd('\n')));
                continue;
            }
            if (line.Contains('|') && index + 1 < lines.Length && TableSeparator.IsMatch(lines[index + 1]) && lines[index + 1].Contains('-'))
            {
                Flush();
                var rows = new List<IReadOnlyList<string>> { Cells(line) };
                index += 2;
                while (index < lines.Length && lines[index].Contains('|') && lines[index].Trim().Length > 0) rows.Add(Cells(lines[index++]));
                index--;
                pieces.Add(new(Kind.Table, "", Rows: rows));
                continue;
            }
            if (ItemLine.Match(line) is { Success: true } item)
            {
                Flush();
                var depth = Math.Min(4, item.Groups[1].Value.Replace("\t", "    ").Length / 2);
                var marker = item.Groups[2].Value;
                pieces.Add(new(Kind.Item, item.Groups[3].Value, depth, char.IsDigit(marker[0]) ? marker : depth switch { 0 => "\u2022", 1 => "\u25E6", _ => "\u25AA" }));
                continue;
            }
            // A line indented under an item continues it.
            if (paragraph.Length == 0 && pieces.Count > 0 && pieces[^1].Kind == Kind.Item && line.StartsWith("  ", StringComparison.Ordinal))
            {
                pieces[^1] = pieces[^1] with { Text = pieces[^1].Text + "\n" + trimmed };
                continue;
            }
            if (paragraph.Length > 0) paragraph.Append('\n');
            paragraph.Append(line);
        }
        if (fence.Length > 0 && code.Length > 0) pieces.Add(new(Kind.Code, code.ToString().TrimEnd('\n')));
        Flush();
        return pieces;
    }

    private static readonly System.Text.RegularExpressions.Regex FilePattern =
        new(@"^(?<path>[\w@./\\-]+\.[A-Za-z0-9]{1,8})(?:(?::|#L)(?<line>\d+)(?::(?<col>\d+))?)?$");

    /// <summary>
    /// A worktree-relative file reference, <c>path[:line[:col]]</c> or <c>path#Lline</c>: no scheme, no parent segments, no absolute or
    /// protocol-relative form (an absolute path inside the chat's directory is made relative by the view). Percent-encoding is decoded once first.
    /// </summary>
    public static (string Path, int Line, int Column)? FileTarget(string text)
    {
        string decoded;
        try { decoded = Uri.UnescapeDataString(text.Trim()); }
        catch (UriFormatException) { return null; }
        // A file:// address names an absolute path (no host); the view decides whether it lies inside the chat's directory or project.
        if (decoded.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) { decoded = decoded[7..]; if (!decoded.StartsWith('/')) return null; }
        if (decoded.StartsWith("//", StringComparison.Ordinal) || decoded.Contains("://", StringComparison.Ordinal) || decoded.StartsWith('#')) return null;
        if (FilePattern.Match(decoded) is not { Success: true } match) return null;
        var path = match.Groups["path"].Value.Replace('\\', '/');
        if (path.Split('/').Contains("..")) return null;
        return (path, match.Groups["line"].Success ? int.Parse(match.Groups["line"].Value) : 0, match.Groups["col"].Success ? int.Parse(match.Groups["col"].Value) : 0);
    }

    /// <summary>Whether a link may be followed: web and mail links only; anything else (file:, javascript:, custom schemes) is shown as text.</summary>
    public static bool SafeLink(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";

    public static (string Plain, IReadOnlyList<ValueSpan<TextRunProperties>> Spans, IReadOnlyList<(int Start, int Length, string Url)> Links) Inline(
        string text, IBrush ink, IBrush accent, double size, Func<string, bool>? known = null, bool italicBody = false, bool openEnd = false, bool codeOnly = false)
    {
        var plain = new StringBuilder();
        var spans = new List<ValueSpan<TextRunProperties>>();
        var links = new List<(int, int, string)>();
        void Run(string inner, Typeface face, double em, IBrush brush, TextDecorationCollection? decorations = null)
        {
            if (inner.Length == 0) return;
            spans.Add(new(plain.Length, inner.Length, new GenericTextRunProperties(face, em, decorations, brush)));
            plain.Append(inner);
        }
        var underline = () => new TextDecoration { Location = TextDecorationLocation.Underline };
        var literal = new StringBuilder();
        // Styles compose: emphasis, strikethrough and link text recurse into their content with the style added, and a code span is a leaf that takes the current weight, slant and decorations.
        void Flush(bool bold, bool italic, bool strike, bool link)
        {
            if (literal.Length == 0) return;
            var inner = literal.ToString();
            literal.Clear();
            if (!bold && !italic && !strike && !link) { plain.Append(inner); return; }
            var face = new Typeface(Ui.InterfaceFont, italic || italicBody ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.Bold : italic ? Ui.InterfaceWeight : FontWeight.Normal);
            Run(inner, face, size, link ? accent : ink, Decorations(strike, link));
        }
        TextDecorationCollection? Decorations(bool strike, bool link, bool extraUnderline = false)
        {
            if (!strike && !link && !extraUnderline) return null;
            var collection = new TextDecorationCollection();
            if (link || extraUnderline) collection.Add(underline());
            if (strike) collection.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
            return collection;
        }
        // The closing marker at or after from, skipping code spans so a marker inside backticks does not end the emphasis.
        // With openEnd (the last block of a streaming text) a marker still open at the end closes there, so half-typed bold does not show its asterisks.
        int Close(string value, int from, string marker)
        {
            var missing = openEnd && value.Length > from ? value.Length : -1;
            for (var at = from; at < value.Length; at++)
            {
                if (value[at] == '`') { if (value.IndexOf('`', at + 1) is var tick and > 0) { at = tick; continue; } return missing; }
                if (string.CompareOrdinal(value, at, marker, 0, marker.Length) == 0) return at;
            }
            return missing;
        }
        void Scan(string value, bool bold, bool italic, bool strike, bool link)
        {
            var index = 0;
            while (index < value.Length)
            {
                var rest = value.AsSpan(index);
                if (value[index] == '`' && value.IndexOf('`', index + 1) is var end and > 0)
                {
                    Flush(bold, italic, strike, link);
                    var code = value[(index + 1)..end];
                    // A code span that names a file is a chip that opens it, unless it already sits in link text.
                    var file = !link && FileTarget(code) is not null && (known?.Invoke(code) ?? true);
                    if (file) links.Add((plain.Length, code.Length, "file:" + code));
                    Run(code, new Typeface(Ui.CodeFont, italic ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal), size - 1, accent, Decorations(strike, link, file));
                    index = end + 1;
                }
                else if ((rest.StartsWith("***") || rest.StartsWith("___")) && Close(value, index + 3, value.Substring(index, 3)) is var triple and > 0)
                {
                    Flush(bold, italic, strike, link);
                    Scan(value[(index + 3)..triple], true, true, strike, link);
                    index = triple + 3;
                }
                else if ((rest.StartsWith("**") || rest.StartsWith("__")) && Close(value, index + 2, value.Substring(index, 2)) is var close and > 0)
                {
                    Flush(bold, italic, strike, link);
                    Scan(value[(index + 2)..close], true, italic, strike, link);
                    index = close + 2;
                }
                else if (rest.StartsWith("~~") && Close(value, index + 2, "~~") is var cut and > 0)
                {
                    Flush(bold, italic, strike, link);
                    Scan(value[(index + 2)..cut], bold, italic, true, link);
                    index = cut + 2;
                }
                else if ((value[index] == '*' || value[index] == '_') && index + 1 < value.Length && !char.IsWhiteSpace(value[index + 1]) &&
                    (value[index] == '*' || index == 0 || !char.IsLetterOrDigit(value[index - 1])) &&
                    Close(value, index + 1, value[index].ToString()) is var em and > 0 && em > index + 1 && !char.IsWhiteSpace(value[em - 1]))
                {
                    Flush(bold, italic, strike, link);
                    Scan(value[(index + 1)..em], bold, true, strike, link);
                    index = em + 1;
                }
                else if (value[index] == '[' && value.IndexOf("](", index + 1, StringComparison.Ordinal) is var mid and > 0 && value.IndexOf(')', mid + 2) is var stop and > 0)
                {
                    Flush(bold, italic, strike, link);
                    var label = value[(index + 1)..mid];
                    var url = value[(mid + 2)..stop].Trim();
                    var target = SafeLink(url) ? url : FileTarget(url) is not null && (known?.Invoke(url) ?? true) ? "file:" + url : null;
                    var start = plain.Length;
                    Scan(label, bold, italic, strike, link || target is not null);
                    if (target is not null) links.Add((start, plain.Length - start, target));
                    index = stop + 1;
                }
                else if ((rest.StartsWith("http://") || rest.StartsWith("https://")) && (index == 0 || !char.IsLetterOrDigit(value[index - 1])))
                {
                    Flush(bold, italic, strike, link);
                    var stopAt = index;
                    while (stopAt < value.Length && !char.IsWhiteSpace(value[stopAt]) && value[stopAt] != ')' && value[stopAt] != '>') stopAt++;
                    var url = value[index..stopAt].TrimEnd('.', ',', ';', ':', '!', '?');
                    links.Add((plain.Length, url.Length, url));
                    Run(url, new Typeface(Ui.InterfaceFont, italic ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal), size, accent, Decorations(strike, true));
                    index += url.Length;
                }
                else literal.Append(value[index++]);
            }
            Flush(bold, italic, strike, link);
        }
        // Code spans alone, for text that is not Markdown: everything else stays as written.
        void ScanCode()
        {
            var from = 0;
            foreach (System.Text.RegularExpressions.Match match in LoneCodeSpan.Matches(text))
            {
                plain.Append(text, from, match.Index - from);
                Run(match.Groups[1].Value, new Typeface(Ui.CodeFont, italicBody ? FontStyle.Italic : FontStyle.Normal), size - 1, accent);
                from = match.Index + match.Length;
            }
            plain.Append(text, from, text.Length - from);
        }
        if (codeOnly) ScanCode();
        else Scan(text, false, false, false, false);
        return (plain.ToString(), spans, links);
    }
}