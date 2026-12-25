using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;

using Tereditor.UI.Docking;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

internal static class DropHintsE2E
{
    internal static void Run(string root)
    {
        Destinations(root);
        HiddenBottom(root);
    }

    private static Rect Bounds(Control control, Visual relative) =>
        new(control.TranslatePoint(default, relative)!.Value, control.Bounds.Size);

    private static Rect PaintedBounds(Border hint) => new(Canvas.GetLeft(hint), Canvas.GetTop(hint), hint.Width, hint.Height);
    private static bool Same(Rect first, Rect second) => Math.Abs(first.X - second.X) < .01 && Math.Abs(first.Y - second.Y) < .01 &&
        Math.Abs(first.Width - second.Width) < .01 && Math.Abs(first.Height - second.Height) < .01;
    private static bool Tint(IBrush? brush, byte alpha) => brush is ISolidColorBrush color && color.Color.A == alpha;
    private static Canvas Overlay(DockSurface surface) => surface.Children.OfType<Canvas>().Single();

    private static void Start(E2eWorkspace app, Button tab)
    {
        Settle(550);
        var start = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), app.Window)!.Value;
        app.Window.MouseMove(start); app.Window.MouseDown(start, MouseButton.Left);
        app.Window.MouseMove(start + new Vector(12, 8)); Settle();
        Require(app.Find<DockSurface>("WorkspaceWorkbench").IsDragging, "Pointer movement must start a drag and reveal its legal destinations.");
    }

    private static Rect Section(E2eWorkspace app, DockSurface surface)
    {
        var body = Bounds(app.Find<Border>("DockBody_" + app.Center), surface);
        return body;
    }

    private static void Move(E2eWorkspace app, DockSurface surface, Point point)
    {
        app.Window.MouseMove(surface.TranslatePoint(point, app.Window)!.Value); Settle();
    }

    private static void Destinations(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "drop-hint-destinations"));
        app.Open("README.md", true); app.Open("notes.txt", true);
        var surface = app.Find<DockSurface>("WorkspaceWorkbench");
        Require(Overlay(surface).Children.Count == 0, "No drop hints may remain before a drag starts.");
        Start(app, app.Tab("README.md"));
        var section = Section(app, surface);
        Move(app, surface, section.Center);
        var header = Bounds(app.Find<Grid>("GroupHeader_" + app.Center), surface);
        var rightId = app.Window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == DockFrames.TopTool)).Id;
        var rightHeader = Bounds(app.Find<Grid>("GroupHeader_" + rightId), surface);
        var hints = Overlay(surface).Children.OfType<Border>().ToArray();
        Require(!hints.Any(hint => Same(PaintedBounds(hint), header)) &&
            !hints.Any(hint => Same(PaintedBounds(hint), rightHeader)) && !hints.Any(hint => hint.Height == 24),
            "A file drag must not frame tab strips (tabs are their only targets), exclude side tools and omit the hidden-bottom target.");
        Require(!hints.Any(hint => PaintedBounds(hint).Intersects(section)),
            "The main column offers tab groups only, so its body paints no split destination.");
        var notes = app.Tab("notes.txt");
        var after = notes.TranslatePoint(new Point(notes.Bounds.Width / 2, notes.Bounds.Height - 2), surface)!.Value;
        Move(app, surface, after);
        hints = Overlay(surface).Children.OfType<Border>().ToArray();
        Require(hints.Any(hint => hint.Height == 2) && hints.Any(hint => Tint(hint.BorderBrush, 51)),
            "Hovering an insertion must emphasize its marker while other valid destinations remain subtle.");
        app.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        app.Window.MouseUp(surface.TranslatePoint(after, app.Window)!.Value, MouseButton.Left); Settle();
        Require(!surface.IsDragging && Overlay(surface).Children.Count == 0 && app.Window.Layout.State.Center.IsLeaf && app.Tabs.Count == 2,
            "Escape and release must remove every hint without changing the frame or resource placement.");
        Console.WriteLine("PASS upstream layout.spec.ts: a tab drag reveals every valid destination subtly, then emphasizes the one under the pointer");
    }

    private static void HiddenBottom(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "drop-hint-hidden-bottom"));
        app.Window.Layout.NewTerminal(app.Center);
        var terminal = app.Window.Layout.Tabs(app.Center).Single(tab => tab.Kind == "terminal");
        Start(app, app.Find<Button>("Tab_" + terminal.Id.Replace(':', '_')));
        var surface = app.Find<DockSurface>("WorkspaceWorkbench");
        Require(!Overlay(surface).Children.OfType<Border>().Any(hint => hint.Height == 24 && hint.BorderThickness == new Thickness(0, 1, 0, 0)),
            "Dragging a terminal must not offer a hidden bottom-zone target.");
        app.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Console.WriteLine("PASS bottom-zone removal: no hidden bottom drop target");
    }
}