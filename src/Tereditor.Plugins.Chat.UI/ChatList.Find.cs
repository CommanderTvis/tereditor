using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// Find in chat, the list's half: the text a row is searched in (the row as it reads unfolded), the matches drawn over the rows in view,
/// and scrolling a match into view. Matches are a row id and an offset into that text, like the selection, so they outlive
/// virtualization; they are drawn apart from the selection and never change it.
/// </summary>
internal sealed partial class ChatList
{
    private IReadOnlyDictionary<string, (string Text, IReadOnlyList<int> Starts)>? found;
    private int foundLength;
    private (string Id, int Start)? foundCurrent;
    // Whether the row as drawn reads the same as the text it was searched in (false while it is folded over a match), by layout key.
    private readonly Dictionary<(string Id, int Revision, int Width), bool> foundShown = [];

    /// <summary>Highlights drawn in the last frame, the current match included.</summary>
    internal int FoundMarksDrawn { get; private set; }

    /// <summary>The rows in order, for a search to copy.</summary>
    internal IReadOnlyList<ChatRow> Rows => rows;

    /// <summary>The index of the first row in the viewport, or -1 for an empty list.</summary>
    internal int FirstRowInView() => rows.Count == 0 ? -1 : Math.Max(0, RowAt(Offset.Y));

    /// <summary>
    /// The text find searches in a row: its selectable text as it reads unfolded, so a match in a folded tool call or thinking block
    /// counts and has the offset it will have once the row is opened. A row far from the viewport is laid out only to read it.
    /// </summary>
    internal string FindText(ChatRow row)
    {
        // A reply has no fold: its text is the one kept for selection, so a streaming reply is not laid out twice.
        if (row.Expanded || row.Item is ChatAssistantItem) return TextOfRow(row);
        using var open = ChatRowLayout.Build(row with { Expanded = true }, width, true, KnownFile);
        return open.SelectableText();
    }

    /// <summary>
    /// Whether the row as drawn now hides a match: a folded tool call or thinking block leaves the text out, and a folded long prompt
    /// keeps it but cuts it off below "Show more".
    /// </summary>
    internal bool HidesMatch(ChatRow row, string text, int start, int length)
    {
        if (!row.Expanded && TextOfRow(row) != text) return true;
        var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
        if (layout.FoldClip is not { } clip) return false;
        layout.RealizeOffset(start);
        var rects = layout.RangeRects(start, start + length);
        return rects.Count == 0 || rects.Any(rect => rect.Bottom > clip.Bottom + 0.5);
    }

    /// <summary>Sets the matches to draw (null clears them) and the current one.</summary>
    internal void SetFound(IReadOnlyDictionary<string, (string Text, IReadOnlyList<int> Starts)>? rowsFound, int length, (string Id, int Start)? currentMatch)
    {
        found = rowsFound is { Count: > 0 } ? rowsFound : null;
        foundLength = length;
        foundCurrent = found is null ? null : currentMatch;
        foundShown.Clear();
        if (found is null) FoundMarksDrawn = 0;
        surface.Redraw();
    }

    // Over the row's text, in the row's coordinates: a wash on every match the row shows, a stronger one with a ring on the current match.
    private int DrawFound(DrawingContext context, ChatRow row, ChatRowLayout layout, (string, int, int) key)
    {
        if (found is null || !found.TryGetValue(row.Id, out var matches)) return 0;
        if (!foundShown.TryGetValue(key, out var shown))
        {
            shown = row.Expanded || layout.SelectableText() == matches.Text;
            foundShown[key] = shown;
        }
        if (!shown) return 0;
        // The theme's warning hue, as find marks read in other apps: faint on every match, stronger with an accent ring on the current one.
        var hue = ((ISolidColorBrush)Ui.Warning).Color;
        IBrush wash = new SolidColorBrush(hue, 0.28), strong = new SolidColorBrush(hue, 0.55);
        var ring = new Pen(Ui.Accent, 1);
        var drawn = 0;
        // A folded long prompt draws its text through a clip; so do its marks.
        using var clipped = layout.FoldClip is { } clip ? context.PushClip(clip) : default;
        foreach (var start in matches.Starts)
        {
            var isCurrent = foundCurrent is { } at && at.Id == row.Id && at.Start == start;
            foreach (var rect in layout.RangeRects(start, start + foundLength))
            {
                if (layout.FoldClip is { } cut && rect.Top >= cut.Bottom) continue;
                context.DrawRectangle(isCurrent ? strong : wash, isCurrent ? ring : null, rect, 2, 2);
                drawn++;
            }
        }
        return drawn;
    }

    /// <summary>
    /// Scrolls so the match lies in the upper third of the viewport, unless it is in view already. The list lets go of the end and holds
    /// the match's row on the reading band, so heights corrected above it as rows are laid out do not move it away.
    /// </summary>
    internal void ScrollToMatch(string id, int start, int length)
    {
        var index = IndexOfId(id);
        if (index < 0) return;
        var row = rows[index];
        var layout = LayoutOf(row, (row.Id, row.Revision, (int)Math.Round(width)));
        layout.RealizeOffset(start);
        var rect = layout.RangeRects(start, start + length).FirstOrDefault();
        if (Math.Abs(layout.Height - current[index]) > 0.5) { current[index] = layout.Height; topsDirty = true; }
        EnsureTops();
        var top = tops[index] + rect.Y;
        if (rect.Height > 0 && top >= Offset.Y + 8 && top + rect.Height <= Offset.Y + ViewportHeight - 8) { surface.Redraw(); return; }
        var delta = Math.Max(0, rect.Y - ViewportHeight / 3);
        if (Stuck) { Stuck = false; StuckChanged?.Invoke(false); }
        anchorId = id;
        anchorIntra = delta + Inset;
        programmatic = true;
        Offset = new Vector(Offset.X, Math.Clamp(tops[index] + delta, 0, Math.Max(0, Extent.Height - ViewportHeight)));
        Dispatcher.UIThread.Post(() => programmatic = false, DispatcherPriority.Background);
        SchedulePass();
        surface.Redraw();
    }

    /// <summary>The current match's first rectangle relative to the viewport, while its row is laid out; null otherwise.</summary>
    internal Rect? CurrentMatchInViewport()
    {
        if (foundCurrent is not { } at) return null;
        var index = IndexOfId(at.Id);
        if (index < 0) return null;
        var row = rows[index];
        if (!layouts.TryGetValue((row.Id, row.Revision, (int)Math.Round(width)), out var layout)) return null;
        layout.RealizeOffset(at.Start);
        var rect = layout.RangeRects(at.Start, at.Start + foundLength).FirstOrDefault();
        if (rect.Height <= 0) return null;
        EnsureTops();
        return rect.Translate(new Vector(0, tops[index] - Offset.Y));
    }
}