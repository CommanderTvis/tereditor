using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Tereditor.UI;

/// <summary>Keeps the workbench window on a visible screen and its title bar draggable, also while an overlay covers it.</summary>
public sealed partial class WorkbenchWindow
{
    /// <summary>
    /// Fits <paramref name="frame"/> (the window's outer pixels) into <paramref name="work"/>: it shrinks to the work area when larger,
    /// then moves so every edge is inside, which keeps the title bar on screen and out from under the taskbar.
    /// </summary>
    public static PixelRect ClampToWorkArea(PixelRect frame, PixelRect work)
    {
        if (work.Width <= 0 || work.Height <= 0) return frame;
        var width = Math.Min(frame.Width, work.Width);
        var height = Math.Min(frame.Height, work.Height);
        var x = Math.Clamp(frame.X, work.X, work.Right - width);
        var y = Math.Clamp(frame.Y, work.Y, work.Bottom - height);
        return new PixelRect(x, y, width, height);
    }

    /// <summary>Moves the window into the work area of the screen that holds most of it (the primary screen when it is on none).</summary>
    private void KeepOnScreen()
    {
#if !ANDROID && !BROWSER
        if (WindowState != WindowState.Normal || Screens is not { } screens) return;
        var frame = new PixelRect(Position, PixelSize.FromSize(FrameSize ?? ClientSize, DesktopScaling));
        var screen = screens.ScreenFromWindow(this) ?? screens.Primary ?? screens.All.FirstOrDefault();
        if (screen is null) return;
        var fitted = ClampToWorkArea(frame, screen.WorkingArea);
        if (fitted.Position != Position) Position = fitted.Position;
        if (fitted.Size != frame.Size) Width = fitted.Width / DesktopScaling;
        if (fitted.Size != frame.Size) Height = fitted.Height / DesktopScaling;
#endif
    }

    /// <summary>
    /// An overlay (onboarding, Settings, a dialog) spans the whole window, header included, so its scrim takes the press the header would
    /// use to start a move. A press on the scrim over the header starts the move instead, and a double-click zooms as on the header.
    /// </summary>
    private void WireOverlayTitleDrag()
    {
        var frame = this.FindControl<Border>("WindowTitleBar")!;
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Handled || e.Source is not Border { Name: "OverlayScrim" } source || source.FindAncestorOfType<OverlayHost>() is null) return;
            var point = e.GetCurrentPoint(frame);
            if (!point.Properties.IsLeftButtonPressed || !new Rect(frame.Bounds.Size).Contains(point.Position)) return;
            e.Handled = true;
            if (e.ClickCount == 2) TitleBarDoubleClicked();
            else BeginMoveDrag(e);
        }, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }
}