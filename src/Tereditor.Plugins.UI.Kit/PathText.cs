using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// A path in plain text on one line, cut in the middle to the width it gets: the start and the file name stay, whole middle segments
/// become one ellipsis (<c>/Users/…/1.5.2/agy_acp_server.par</c>), and a file name that alone is too wide is cut in its middle too. An
/// optional <see cref="Prefix"/> (<c>Runs: </c>) is never cut. The full text is the tooltip and the context menu's "Copy path" copies it.
/// Use it for every path printed as plain text; editable path boxes and code blocks keep their own controls.
/// </summary>
public sealed class PathText : Control
{
    private const string Ellipsis = "…";
    private readonly TextBlock text = new() { TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.None, FontSize = 12, Foreground = Ui.Muted };
    private string path = "";
    private string prefix = "";

    public PathText()
    {
        Name = "PathText";
        text.Name = "PathTextBlock";
        text.TextWrapping = TextWrapping.NoWrap;
        VisualChildren.Add(text);
        LogicalChildren.Add(text);
        ClipToBounds = true;
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        menu.Items.Add(Ui.Menu("Copy path", () => _ = CopyAsync()));
        ContextMenu = menu;
    }

    /// <summary>The whole text, prefix and path; what the tooltip shows and what is copied.</summary>
    public string FullText => prefix + path;

    /// <summary>The text on screen now, after trimming.</summary>
    public string? Shown => text.Text;

    /// <summary>Fixed text before the path, such as <c>Runs: </c>.</summary>
    public string Prefix { get => prefix; set { prefix = value ?? ""; Changed(); } }

    /// <summary>The path to show. Copying and the tooltip keep it whole.</summary>
    public string Path { get => path; set { path = value ?? ""; Changed(); } }

    public double FontSize { get => text.FontSize; set { text.FontSize = value; InvalidateMeasure(); } }

    /// <summary>The text color; null takes it from the parent, as a button's style does.</summary>
    public IBrush? Foreground { get => text.Foreground; set { if (value is null) text.ClearValue(TextBlock.ForegroundProperty); else text.Foreground = value; } }

    public FontFamily FontFamily { get => text.FontFamily; set { text.FontFamily = value; InvalidateMeasure(); } }

    private void Changed()
    {
        ToolTip.SetTip(this, FullText.Length == 0 ? null : FullText);
        InvalidateMeasure();
    }

    private async Task CopyAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(path.Length > 0 ? path : FullText);
    }

    protected override Size MeasureOverride(Size available)
    {
        text.Text = Fit(available.Width);
        text.Measure(new Size(double.PositiveInfinity, available.Height));
        return new Size(Math.Min(text.DesiredSize.Width, double.IsInfinity(available.Width) ? double.PositiveInfinity : available.Width), text.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The arranged width can differ from the measured one (a stretching parent): fit again so the text matches the width it really has.
        text.Text = Fit(finalSize.Width);
        text.Measure(Size.Infinity);
        text.Arrange(new Rect(0, 0, Math.Max(finalSize.Width, 0), Math.Min(finalSize.Height, text.DesiredSize.Height)));
        return finalSize;
    }

    private double WidthOf(string candidate)
    {
        text.Text = candidate;
        text.Measure(Size.Infinity);
        return text.DesiredSize.Width;
    }

    private string Fit(double width)
    {
        var full = FullText;
        if (double.IsInfinity(width) || double.IsNaN(width) || WidthOf(full) <= width) return full;
        foreach (var candidate in Candidates(prefix, path))
            if (WidthOf(candidate) <= width) return candidate;
        return CutMiddle(full, width);
    }

    /// <summary>
    /// The shortened forms of a path, longest first: the leading segments, an ellipsis and the trailing segments. The head is kept at least as
    /// long as one segment so the start stays recognizable, the last segment always stays.
    /// </summary>
    internal static IEnumerable<string> Candidates(string prefix, string path)
    {
        var segments = path.Split('/');
        // A leading slash belongs to the first name: "/Users", not "" then "Users".
        if (segments.Length > 1 && segments[0].Length == 0) { segments = segments[1..]; segments[0] = "/" + segments[0]; }
        for (var kept = segments.Length - 1; kept >= 2; kept--)
        {
            var head = Math.Max(1, kept / 2);
            var tail = kept - head;
            yield return prefix + string.Join('/', segments[..head]) + "/" + Ellipsis + "/" + string.Join('/', segments[^tail..]);
        }
        if (segments.Length >= 2) yield return prefix + string.Join('/', segments[..1]) + "/" + Ellipsis + "/" + segments[^1];
    }

    /// <summary>The last resort: the start and the end of the whole text with an ellipsis between, as many characters as fit.</summary>
    private string CutMiddle(string full, double width)
    {
        var lowest = 0;
        var highest = full.Length - 1;
        var best = Ellipsis;
        while (lowest <= highest)
        {
            var keep = (lowest + highest) / 2;
            var candidate = Join(full, keep);
            if (WidthOf(candidate) <= width) { best = candidate; lowest = keep + 1; }
            else highest = keep - 1;
        }
        return best;
    }

    // The prefix stays whole while the characters kept are counted from the path; the tail gets the extra one so the file name's end shows.
    private string Join(string full, int keep)
    {
        var head = Math.Min(prefix.Length + (keep / 2), full.Length);
        var tail = Math.Min(keep - keep / 2, full.Length - head);
        return full[..head] + Ellipsis + full[^tail..];
    }
}