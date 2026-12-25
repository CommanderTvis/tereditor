using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The companion header's chips in one line. When they do not all fit, it shows the current chip and as many others as fit, in
/// their order, then the overflow chip with the count of the rest. It decides during layout, so a resize never draws a half
/// state. A chip left out takes no space and cannot be reached by pointer, Tab or a screen reader.
/// </summary>
internal sealed class CompanionChipRow : Panel
{
    private readonly IReadOnlyList<ToggleButton> chips;
    private readonly Button overflow;
    private readonly TextBlock count;
    private bool[] shown;
    private int kept = -1;
    private double keptWidth;

    public CompanionChipRow(IReadOnlyList<ToggleButton> chips, Button overflow, TextBlock count)
    {
        this.chips = chips;
        this.overflow = overflow;
        this.count = count;
        shown = new bool[chips.Count];
        Children.AddRange(chips);
        Children.Add(overflow);
    }

    /// <summary>The entries the overflow menu lists: those without a chip in the row.</summary>
    public IReadOnlyList<int> Hidden => [.. Enumerable.Range(0, chips.Count).Where(index => !shown[index])];

    protected override Size MeasureOverride(Size availableSize)
    {
        var infinite = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (var child in Children) child.Measure(infinite);
        var gap = LayoutRoles.ChipGap;
        var widths = chips.Select(chip => chip.DesiredSize.Width).ToArray();
        var all = widths.Sum() + gap * (chips.Count - 1);
        var next = new bool[chips.Count];
        double used;
        kept = -1;
        if (all <= availableSize.Width + 0.5)
        {
            Array.Fill(next, true);
            used = all;
        }
        else
        {
            var room = Math.Max(0, availableSize.Width - overflow.DesiredSize.Width);
            used = overflow.DesiredSize.Width;
            // The chip that must stay: the current one, else the one holding the keyboard.
            var keep = Index(chip => chip.IsChecked == true);
            if (keep < 0) keep = Index(chip => chip.IsKeyboardFocusWithin);
            if (keep >= 0)
            {
                kept = keep;
                keptWidth = Math.Min(widths[keep], Math.Max(0, room - gap));
                if (keptWidth < widths[keep]) chips[keep].Measure(new Size(keptWidth, availableSize.Height));
                next[keep] = true;
                room -= keptWidth + gap;
                used += keptWidth + gap;
            }
            for (var index = 0; index < chips.Count; index++)
            {
                if (index == keep) continue;
                if (widths[index] + gap > room) break;
                next[index] = true;
                room -= widths[index] + gap;
                used += widths[index] + gap;
            }
        }
        shown = next;
        return new Size(Math.Min(used, availableSize.Width), Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        for (var index = 0; index < chips.Count; index++)
        {
            var chip = chips[index];
            Reach(chip, shown[index]);
            if (!shown[index]) { chip.Arrange(default); continue; }
            var width = index == kept ? keptWidth : chip.DesiredSize.Width;
            chip.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + LayoutRoles.ChipGap;
        }
        var rest = shown.Count(value => !value);
        Reach(overflow, rest > 0);
        if (rest == 0) overflow.Arrange(default);
        else
        {
            count.Text = "+" + rest;
            AutomationProperties.SetName(overflow, rest + " more");
            overflow.Arrange(new Rect(x, 0, overflow.DesiredSize.Width, finalSize.Height));
        }
        return finalSize;
    }

    private int Index(Func<ToggleButton, bool> match)
    {
        for (var index = 0; index < chips.Count; index++) if (match(chips[index])) return index;
        return -1;
    }

    // None of these changes a size, so setting them inside layout asks for no new pass.
    private static void Reach(Control control, bool reachable)
    {
        control.Opacity = reachable ? 1 : 0;
        control.IsHitTestVisible = reachable;
        control.Focusable = reachable;
        AutomationProperties.SetAccessibilityView(control, reachable ? AccessibilityView.Default : AccessibilityView.Raw);
    }
}