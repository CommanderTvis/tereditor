using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.A2ui.Avalonia;

/// <summary>What the user has selected in a surface, with the surface's text as the lines the selection is counted in.</summary>
/// <param name="Transcript">The text of every shown text block (prose and table cells), one after another, each block starting on its own line.</param>
/// <param name="Text">The selected text, or empty when nothing is selected.</param>
/// <param name="StartLine">The first line of the transcript the selection touches (one-based).</param>
/// <param name="EndLine">The last line of the transcript the selection touches.</param>
public sealed record A2uiSelection(string Transcript, string Text, int StartLine, int EndLine);

public sealed partial class A2uiSurfaceView
{
    private DocumentSelection selection = null!;

    // One selection over every text component, table cell and code body, as the Markdown preview has over its blocks. Text in
    // a clickable control and the words of inputs take no part: a press there belongs to the control.
    private void WireSelection()
    {
        // A press beside the words focuses the surface, so Select All there means the surface. It is no tab stop.
        Background = Brushes.Transparent;
        Focusable = true;
        IsTabStop = false;
        selection = new DocumentSelection(this, SelectableBlocks);
        selection.Wire();
        AddHandler(KeyDownEvent, SelectionKey, RoutingStrategies.Tunnel);
        // A text block's own menu copies only its block; a selection across blocks is copied whole.
        AddHandler(SelectableTextBlock.CopyingToClipboardEvent, (_, args) =>
        {
            if (selection.Refresh().Count(block => block.SelectionStart != block.SelectionEnd) < 2) return;
            args.Handled = true;
            _ = CopySelectionAsync();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private IEnumerable<SelectableTextBlock> TextComponents() =>
        this.GetVisualDescendants().OfType<SelectableTextBlock>().Where(block => block.Classes.Contains("a2ui-text") && block.IsEffectivelyVisible);

    // An open modal covers the surface, so only its own text is in reach.
    private IEnumerable<SelectableTextBlock> SelectableBlocks() => TextComponents().Where(block =>
        (!overlay.IsVisible || overlay.IsVisualAncestorOf(block)) && block.GetVisualAncestors().TakeWhile(ancestor => ancestor != this).All(ancestor => ancestor is not InputElement { IsHitTestVisible: false }));

    // Only on the surface or its text: a focused input keeps its own Select All and Copy.
    private void SelectionKey(object? sender, KeyEventArgs e)
    {
        if (!(e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control))) return;
        if (!ReferenceEquals(e.Source, this) && !(e.Source is SelectableTextBlock focused && focused.Classes.Contains("a2ui-text"))) return;
        if (e.Key == Key.A)
        {
            selection.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.C && ReadSelection().Text.Length > 0)
        {
            _ = CopySelectionAsync();
            e.Handled = true;
        }
    }

    private async Task CopySelectionAsync()
    {
        var text = ReadSelection().Text;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    /// <summary>
    /// The surface's shown text and the selection in it: the selected part of every text block, in reading order, joined by
    /// newlines. Reads in-memory state only.
    /// </summary>
    public A2uiSelection ReadSelection()
    {
        var transcript = new System.Text.StringBuilder();
        var selected = new List<string>();
        int first = 0, last = 0, line = 1;
        foreach (var block in TextComponents())
        {
            var text = (block.Inlines is { Count: > 0 } inlines ? inlines.Text ?? "" : block.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var lines = text.Count(c => c == '\n') + 1;
            if (block.SelectedText is { Length: > 0 } chosen)
            {
                if (selected.Count == 0) first = line;
                last = line + lines - 1;
                selected.Add(chosen.Replace("\r\n", "\n", StringComparison.Ordinal));
            }
            transcript.Append(text).Append('\n');
            line += lines;
        }
        return new A2uiSelection(transcript.ToString(), string.Join('\n', selected), first, last);
    }
}