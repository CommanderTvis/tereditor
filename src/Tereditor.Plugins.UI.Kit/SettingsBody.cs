using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// Helpers for a Settings page that wants the whole height of the settings body, such as one built on <see cref="MasterDetail"/>: the body scrolls its page,
/// so a page that gives its list and pane no height would grow without end and put several scroll areas inside each other.
/// </summary>
public static class SettingsBody
{
    /// <summary>
    /// Gives <paramref name="page"/> the height of the settings body below what sits above it (at least <paramref name="minHeight"/>) while it is on screen and
    /// follows the body when it resizes. The body then only scrolls when that room is shorter than the minimum; the list and the pane scroll on their own.
    /// Does nothing outside a scroll viewer.
    /// </summary>
    public static void FillHeight(Control page, double minHeight = 300)
    {
        ScrollViewer? scroller = null;
        // What is above the page (the section heading) and the wrapped text above any MasterDetail list have their heights only
        // after layout, so every pass measures them again. Lifting the floor to each MasterDetail's actual minimum height keeps its
        // list tall enough for a row and its footer button inside the page at any font or window height, while letting the outer
        // scroller scroll when the card is shorter than that minimum.
        void Fit()
        {
            if (scroller?.Content is not Visual content) return;
            var above = page.TranslatePoint(default, content)?.Y ?? 0;
            var floor = minHeight;
            foreach (var master in page.GetVisualDescendants().OfType<MasterDetail>())
                if (master.TranslatePoint(default, page) is { } origin)
                    floor = Math.Max(floor, Math.Ceiling(origin.Y + master.MinimumHeight));
            var height = Math.Max(floor, scroller.Bounds.Height - scroller.Padding.Top - scroller.Padding.Bottom - above);
            if (double.IsNaN(page.Height) || Math.Abs(page.Height - height) > 0.5) page.Height = height;
        }
        void Refit(object? sender, EventArgs e) => Fit();
        page.AttachedToVisualTree += (_, _) =>
        {
            page.LayoutUpdated -= Refit;
            scroller = page.FindAncestorOfType<ScrollViewer>();
            if (scroller is null) return;
            Fit();
            page.LayoutUpdated += Refit;
        };
        page.DetachedFromVisualTree += (_, _) =>
        {
            page.LayoutUpdated -= Refit;
            scroller = null;
        };
    }
}