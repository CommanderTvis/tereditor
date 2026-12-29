using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// A setting value in plain text that shows at most <see cref="DefaultMaxLines"/> lines with an ellipsis when it overflows,
/// and expands in full (or collapses back) when clicked or activated with Enter or Space. Short values that fit within the
/// line budget stay plain non-interactive text. Copying, editing and the tooltip keep <see cref="FullText"/>.
/// </summary>
public sealed class TrimmedText : TextBlock
{
    /// <summary>The default number of lines shown before trimming with an ellipsis.</summary>
    public const int DefaultMaxLines = 2;

    private readonly string collapsedText;
    private readonly bool hasExtraLines;
    private readonly int lineLimit;
    private readonly string? explicitTip;
    private bool expanded;
    private bool trimmed;
    private bool pressed;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public TrimmedText(string text, IBrush? color = null, double size = 12, bool code = false, bool italic = false,
        int maxLines = DefaultMaxLines, string? tooltip = null, TextDecorationCollection? decorations = null)
    {
        FullText = text ?? "";
        lineLimit = Math.Max(1, maxLines);
        explicitTip = tooltip;
        collapsedText = CollapseLines(FullText, lineLimit, out hasExtraLines);

        Name = "TrimmedValue";
        Classes.Add("trimmed-value");
        if (ReferenceEquals(color, Ui.Hint)) Classes.Add("trimmed-hint");
        else if (color is not null && !ReferenceEquals(color, Ui.TextBrush)) Foreground = color;
        FontSize = size;
        FontWeight = Ui.InterfaceWeight;
        if (italic) FontStyle = FontStyle.Italic;
        if (code) FontFamily = Ui.CodeFont;
        if (decorations is not null) TextDecorations = decorations;
        Background = Brushes.Transparent;
        VerticalAlignment = VerticalAlignment.Top;
        TextWrapping = TextWrapping.Wrap;
        TextTrimming = TextTrimming.CharacterEllipsis;
        MaxLines = lineLimit;
        Text = collapsedText;

        trimmed = hasExtraLines;
        ApplyInteractiveState();
        ApplyTooltip();
    }

    /// <summary>The full, untrimmed text of this value.</summary>
    public string FullText { get; }

    /// <summary>Whether the full text is currently shown instead of the trimmed preview.</summary>
    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            MaxLines = expanded ? 0 : lineLimit;
            TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            Text = expanded ? FullText : collapsedText;
            Classes.Set("expanded", expanded);
            ApplyInteractiveState();
            ApplyTooltip();
            InvalidateMeasure();
        }
    }

    /// <summary>Whether the collapsed text overflows <see cref="MaxLines"/> at the current layout width.</summary>
    public bool IsTrimmed => trimmed;

    private bool CanToggle => trimmed || expanded;

    /// <summary>Expands a trimmed value or collapses an expanded one.</summary>
    public void Toggle()
    {
        if (!CanToggle) return;
        IsExpanded = !IsExpanded;
    }

    private double lastArrangedWidth = double.NaN;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!expanded && !double.IsNaN(lastArrangedWidth) && availableSize.Width > lastArrangedWidth + 0.5 && Text != collapsedText)
            Text = collapsedText;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!expanded && finalSize.Width > 0 && !double.IsNaN(lastArrangedWidth) && Math.Abs(finalSize.Width - lastArrangedWidth) > 0.5 && Text != collapsedText)
            Text = collapsedText;
        var arranged = base.ArrangeOverride(finalSize);
        if (!expanded && finalSize.Width > 0)
        {
            lastArrangedWidth = finalSize.Width;
            if (ClipAtNewlineWithEllipsis(this, Text ?? "") is { } clipped)
            {
                Text = clipped;
                arranged = base.ArrangeOverride(finalSize);
            }
            var next = hasExtraLines || IsTruncated(this) || Text != FullText;
            if (next != trimmed)
            {
                trimmed = next;
                ApplyInteractiveState();
                ApplyTooltip();
            }
        }
        return arranged;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!CanToggle || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        pressed = true;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!pressed) return;
        pressed = false;
        if (CanToggle && e.InitialPressMouseButton == MouseButton.Left && new Rect(Bounds.Size).Contains(e.GetPosition(this)))
        {
            Toggle();
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        pressed = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!CanToggle || e.Key is not (Key.Enter or Key.Space)) return;
        Toggle();
        e.Handled = true;
    }

    private void ApplyInteractiveState()
    {
        var interactive = CanToggle;
        Classes.Set("expandable", interactive);
        Focusable = interactive;
        Cursor = interactive ? new Cursor(StandardCursorType.Hand) : null;
        if (interactive)
        {
            if (string.IsNullOrEmpty(AutomationProperties.GetName(this))) AutomationProperties.SetName(this, FullText);
            AutomationProperties.SetHelpText(this, expanded ? "Click to collapse" : "Click to expand");
        }
        else
        {
            ClearValue(AutomationProperties.HelpTextProperty);
        }
    }

    private void ApplyTooltip()
    {
        if (explicitTip is not null) ToolTip.SetTip(this, explicitTip);
        else if (trimmed || expanded || FullText.Length > 80) ToolTip.SetTip(this, FullText);
        else ToolTip.SetTip(this, null);
    }

    /// <summary>
    /// Whether <paramref name="block"/>'s current layout truncated its text: either a visible line collapsed characters
    /// or later characters were dropped by <see cref="TextBlock.MaxLines"/>.
    /// </summary>
    internal static bool IsTruncated(TextBlock block)
    {
        var raw = block.Text;
        if (string.IsNullOrEmpty(raw)) return false;
        var lines = block.TextLayout.TextLines;
        if (lines.Count == 0) return false;
        var covered = 0;
        foreach (var line in lines)
        {
            if (line.HasCollapsed) return true;
            covered += line.Length;
        }
        return covered < raw.Length;
    }

    /// <summary>
    /// When a collapsed multi-line string wraps so its last visible line ends at an explicit line break, Avalonia drops the
    /// following lines without drawing an ellipsis; returns the visible prefix with a trailing ellipsis in that case.
    /// </summary>
    internal static string? ClipAtNewlineWithEllipsis(TextBlock block, string source)
    {
        var lines = block.TextLayout.TextLines;
        if (lines.Count == 0 || lines[^1].HasCollapsed) return null;
        var covered = 0;
        foreach (var line in lines) covered += line.Length;
        if (covered >= source.Length) return null;
        var end = covered;
        while (end > 0 && source[end - 1] is '\r' or '\n') end--;
        if (end <= 0 || source[end - 1] == '\u2026') return null;
        return source[..end] + "\u2026";
    }

    /// <summary>
    /// Keeps at most <paramref name="maxLines"/> explicit newline-separated lines; when more non-empty lines follow,
    /// returns the leading lines with a trailing ellipsis so Avalonia always shows one even after an explicit line break.
    /// </summary>
    internal static string CollapseLines(string full, int maxLines, out bool hasExtraLines)
    {
        hasExtraLines = false;
        if (string.IsNullOrEmpty(full) || maxLines <= 0) return full;
        var breaks = 0;
        for (var i = 0; i < full.Length; i++)
        {
            var c = full[i];
            if (c != '\n' && c != '\r') continue;
            var next = c == '\r' && i + 1 < full.Length && full[i + 1] == '\n' ? i + 2 : i + 1;
            breaks++;
            if (breaks == maxLines)
            {
                if (next < full.Length)
                {
                    hasExtraLines = true;
                    return full[..i] + "\u2026";
                }
                return full;
            }
            i = next - 1;
        }
        return full;
    }
}