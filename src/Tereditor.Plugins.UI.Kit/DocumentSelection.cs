using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// One selection over many text blocks, for a view that draws each paragraph, cell and code body as its own block: a drag
/// that leaves the block it started in extends through every block between it and the pointer, and Shift+click extends
/// from where the selection began, as in a browser. The view says which blocks take part, in reading order.
/// </summary>
internal sealed class DocumentSelection(Control root, Func<IEnumerable<SelectableTextBlock>> readingOrder)
{
    private SelectableTextBlock[] selectable = [];
    private readonly Dictionary<SelectableTextBlock, int> indexes = [];
    private readonly HashSet<SelectableTextBlock> selected = [];
    private (int First, int Last)? extendedRange;
    // What the selection began with: a caret, or the word or paragraph a double or triple click chose. Dragging and
    // Shift+click extend from it to the pointer, in either direction and across blocks.
    private (int Block, int Start, int End)? origin;
    private bool dragging;

    /// <summary>Listens for the pointer on the root; the blocks' own selection by click and drag stays theirs.</summary>
    public void Wire()
    {
        root.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        root.AddHandler(InputElement.PointerPressedEvent, Chosen, RoutingStrategies.Bubble, handledEventsToo: true);
        root.AddHandler(InputElement.PointerMovedEvent, Moved, RoutingStrategies.Bubble, handledEventsToo: true);
        root.AddHandler(InputElement.PointerReleasedEvent, (_, _) => dragging = false, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>The blocks in reading order, read again because a view builds, hides and replaces them.</summary>
    public SelectableTextBlock[] Refresh()
    {
        indexes.Clear();
        selectable = readingOrder().ToArray();
        for (var index = 0; index < selectable.Length; index++)
        {
            indexes[selectable[index]] = index;
            Track(selectable[index]);
        }
        return selectable;
    }

    /// <summary>Notes whether a block holds a selection now.</summary>
    public void Track(SelectableTextBlock block)
    {
        if (block.SelectionStart != block.SelectionEnd) selected.Add(block);
        else selected.Remove(block);
    }

    /// <summary>The blocks that hold a selection, also ones no longer shown.</summary>
    public IReadOnlyCollection<SelectableTextBlock> Selected => selected;

    /// <summary>A block's place in the reading order of the last <see cref="Refresh"/>, or <see cref="int.MaxValue"/>.</summary>
    public int IndexOf(SelectableTextBlock block) => indexes.GetValueOrDefault(block, int.MaxValue);

    public void SelectAll()
    {
        foreach (var block in Refresh())
        {
            block.SelectAll();
            Track(block);
        }
    }

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        dragging = false;
        if (!e.GetCurrentPoint(root).Properties.IsLeftButtonPressed) return;
        extendedRange = null;
        var blocks = Refresh();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && origin is { } from && from.Block < blocks.Length)
        {
            // The block's own Shift+click knows only itself; the document extends from where the selection began.
            Extend(from, Locate(e));
            dragging = true; e.Handled = true;
            return;
        }
        var target = BlockOf(e.Source);
        foreach (var block in selected.ToArray())
            if (block != target) { block.ClearSelection(); Track(block); }
    }

    // After the block has applied its own click (a caret, a word, its whole text), that choice becomes the origin.
    private void Chosen(object? sender, PointerPressedEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || !e.GetCurrentPoint(root).Properties.IsLeftButtonPressed) return;
        var target = BlockOf(e.Source);
        var index = target is not null ? indexes.GetValueOrDefault(target, -1) : -1;
        if (index < 0) { origin = null; return; }
        var (start, end) = target!.SelectionStart == target.SelectionEnd
            ? (Hit(target, e.GetPosition(target)), Hit(target, e.GetPosition(target)))
            : (Math.Min(target.SelectionStart, target.SelectionEnd), Math.Max(target.SelectionStart, target.SelectionEnd));
        Track(target);
        origin = (index, start, end);
        dragging = true;
    }

    private void Moved(object? sender, PointerEventArgs e)
    {
        if (!dragging || origin is not { } from || !e.GetCurrentPoint(root).Properties.IsLeftButtonPressed) return;
        var to = Locate(e);
        // A plain drag inside its own block is the block's to draw.
        if (to.Block == from.Block && from.Start == from.End && selected.Count <= 1) return;
        Extend(from, to);
    }

    private static SelectableTextBlock? BlockOf(object? source) => (source as Visual)?.FindLogicalAncestorOfType<SelectableTextBlock>(includeSelf: true);

    private void Extend((int Block, int Start, int End) from, (int Block, int Index) to)
    {
        var before = to.Block < from.Block || (to.Block == from.Block && to.Index < from.Start);
        var (first, last) = before ? (to, (from.Block, from.End)) : ((from.Block, from.Start), to);
        if (extendedRange is { } previous)
        {
            for (var index = previous.First; index <= Math.Min(previous.Last, first.Item1 - 1); index++) Select(selectable[index], 0, 0);
            for (var index = Math.Max(previous.First, last.Item1 + 1); index <= previous.Last; index++) Select(selectable[index], 0, 0);
        }
        else
            foreach (var block in selected.ToArray())
                if (!indexes.TryGetValue(block, out var index) || index < first.Item1 || index > last.Item1) Select(block, 0, 0);
        for (var index = first.Item1; index <= last.Item1; index++)
        {
            if (extendedRange is { } unchanged && index > unchanged.First && index < unchanged.Last && index > first.Item1 && index < last.Item1)
            {
                index = Math.Min(unchanged.Last, last.Item1) - 1;
                continue;
            }
            var block = selectable[index];
            Select(block, index == first.Item1 ? first.Item2 : 0, index == last.Item1 ? last.Item2 : Length(block));
        }
        extendedRange = (first.Item1, last.Item1);
    }

    private void Select(SelectableTextBlock block, int start, int end)
    {
        if (start == end) block.ClearSelection();
        else
        {
            block.SelectionStart = start;
            block.SelectionEnd = end;
        }
        Track(block);
    }

    /// <summary>
    /// The block under the pointer, or the nearest one (by lines first, then sideways: a row of a view can hold columns side
    /// by side), with the caret position there.
    /// </summary>
    private (int Block, int Index) Locate(PointerEventArgs e)
    {
        var candidate = -1;
        var nearest = (Down: double.MaxValue, Across: double.MaxValue);
        // Only mounted blocks: a virtualized view holds more than it shows.
        foreach (var block in root.GetVisualDescendants().OfType<SelectableTextBlock>().Where(indexes.ContainsKey))
        {
            var position = e.GetPosition(block);
            var distance = (Math.Max(0, Math.Max(-position.Y, position.Y - block.Bounds.Height)), Math.Max(0, Math.Max(-position.X, position.X - block.Bounds.Width)));
            if (distance.CompareTo(nearest) >= 0) continue;
            (nearest, candidate) = (distance, indexes[block]);
        }
        if (candidate < 0) return (0, 0);
        var target = selectable[candidate];
        var local = e.GetPosition(target);
        return (candidate, local.Y >= target.Bounds.Height ? Length(target) : local.Y < 0 ? 0 : Hit(target, local));
    }

    private static int Hit(SelectableTextBlock block, Point point) =>
        Math.Clamp(block.TextLayout.HitTestPoint(new Point(Math.Max(0, point.X), Math.Max(0, point.Y))).TextPosition, 0, Length(block));

    private static int Length(SelectableTextBlock block) => block.Text?.Length ?? block.Inlines?.Text?.Length ?? 0;
}