using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// Shows a flyout by a button but holds it to a control around the button, so it stays put when the button moves while the flyout is
/// open. It opens over the button with their left edges in line; under it when only that side has the room; with their right edges in
/// line when it would pass the window's right edge; and it scrolls when neither side is tall enough. Popup offsets are window units, so
/// every distance here is measured in the window: a position taken inside the zoomed page is off by the zoom.
/// </summary>
internal static class PinnedFlyout
{
    private const double Gap = 4;

    internal static void Show(Flyout flyout, Control button, Control holder)
    {
        if (TopLevel.GetTopLevel(button) is not { } window || button.TransformToVisual(window) is not { } toWindow
            || holder.TranslatePoint(default, window) is not { } origin) return;
        var at = new Rect(button.Bounds.Size).TransformToAABB(toWindow);
        var room = window.ClientSize;
        var over = at.Top - Gap;
        var under = room.Height - at.Bottom - Gap;
        flyout.Placement = PlacementMode.Custom;
        flyout.CustomPopupPlacementCallback = placement =>
        {
            var above = placement.PopupSize.Height <= over + 0.5 || over >= under;
            var leftInLine = at.Left + placement.PopupSize.Width <= room.Width || at.Right < placement.PopupSize.Width;
            placement.Anchor = PopupAnchor.TopLeft;
            placement.Gravity = above
                ? leftInLine ? PopupGravity.TopRight : PopupGravity.TopLeft
                : leftInLine ? PopupGravity.BottomRight : PopupGravity.BottomLeft;
            // Added to the offset the popup already has: the app's keep-in-window shift arrives there.
            placement.Offset += new Point((leftInLine ? at.Left : at.Right) - origin.X, (above ? at.Top - Gap : at.Bottom + Gap) - origin.Y);
            placement.ConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY;
        };
        // The presenter scrolls its content. Its limit is in its own units: the popup's zoom, which need not be the button's (a zoomed chat
        // opens its menus at the interface zoom).
        flyout.Opened += (_, _) =>
        {
            if (flyout.Content is Control { Parent: FlyoutPresenter presenter })
                presenter.MaxHeight = Math.Max(over, under) / presenter.GetVisualAncestors().OfType<LayoutTransformControl>().Aggregate(1.0, (scale, zoom) => scale * (zoom.LayoutTransform?.Value.M22 ?? 1));
        };
        flyout.ShowAt(holder);
    }
}