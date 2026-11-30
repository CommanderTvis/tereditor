using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.UI.Kit.Markdown;

/// <summary>An inline link button whose baseline aligns with the text around it.</summary>
public sealed class MarkdownLink(TextBlock label) : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>What "Copy link" puts on the clipboard, asked for as the menu opens; null offers no item.</summary>
    internal Func<string?>? CopyTarget { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (label.TextLayout.TextLines.Count > 0)
            TextBlock.SetBaselineOffset(this, label.TextLayout.TextLines[0].Baseline + (size.Height - label.DesiredSize.Height) / 2);
        return size;
    }
}