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
    /// Gives <paramref name="page"/> the height of the settings body (at least <paramref name="minHeight"/>) while it is on screen and follows the body when it
    /// resizes. The body then only scrolls when it is shorter than the minimum; the list and the pane scroll on their own. Does nothing outside a scroll viewer.
    /// </summary>
    public static void FillHeight(Control page, double minHeight = 360)
    {
        IDisposable? watch = null;
        page.AttachedToVisualTree += (_, _) =>
        {
            watch?.Dispose();
            watch = null;
            if (page.FindAncestorOfType<ScrollViewer>() is not { } scroller) return;
            void Fit() => page.Height = Math.Max(minHeight, scroller.Bounds.Height - scroller.Padding.Top - scroller.Padding.Bottom);
            Fit();
            watch = scroller.GetObservable(Visual.BoundsProperty).Subscribe(new Avalonia.Reactive.AnonymousObserver<Rect>(_ => Fit()));
        };
        page.DetachedFromVisualTree += (_, _) =>
        {
            watch?.Dispose();
            watch = null;
        };
    }
}