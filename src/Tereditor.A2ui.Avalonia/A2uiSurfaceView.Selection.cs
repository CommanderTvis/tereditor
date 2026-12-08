using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Tereditor.A2ui.Avalonia;

/// <summary>What the user has selected in a surface, with the surface's text as the lines the selection is counted in.</summary>
/// <param name="Transcript">The text of every shown text block (prose and table cells), one after another, each block starting on its own line.</param>
/// <param name="Text">The selected text, or empty when nothing is selected.</param>
/// <param name="StartLine">The first line of the transcript the selection touches (one-based).</param>
/// <param name="EndLine">The last line of the transcript the selection touches.</param>
public sealed record A2uiSelection(string Transcript, string Text, int StartLine, int EndLine);

public sealed partial class A2uiSurfaceView
{
    /// <summary>
    /// The surface's shown text and the selection in it. Text selection lives in one text component or table cell at a time (each is its
    /// own selectable block, and selecting in one clears the others), so the selection is that block's; if several blocks hold one, they
    /// are joined by newlines. Reads in-memory state only.
    /// </summary>
    public A2uiSelection ReadSelection()
    {
        var transcript = new System.Text.StringBuilder();
        var selected = new List<string>();
        int first = 0, last = 0, line = 1;
        foreach (var block in this.GetVisualDescendants().OfType<SelectableTextBlock>().Where(candidate => candidate.Classes.Contains("a2ui-text") && candidate.IsEffectivelyVisible))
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
