using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

internal static class SharedControlChecks
{
    internal static void Run()
    {
        var original = Ui.Theme;
        var checkbox = new CheckBox { Content = "Enabled", IsChecked = true };
        var primary = Ui.Button("Confirm", () => { });
        primary.Classes.Add("primary");
        var selected = new ToggleButton { Content = "Selected", IsChecked = true };
        var window = new Window { Width = 400, Height = 250, Content = new StackPanel { Children = { checkbox, primary, selected } } };
        window.Show();
        try
        {
            foreach (var theme in Themes.All)
            {
                window.MouseMove(new Point(390, 240));
                Ui.Apply(theme);
                Settle(20);
                var glyph = checkbox.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(path => path.Name == "CheckGlyph");
                var fill = checkbox.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "NormalRectangle");
                Require(Contrast(((ISolidColorBrush)glyph.Fill!).Color, ((ISolidColorBrush)fill.Background!).Color) >= 3,
                    $"{theme.Id}: the checked glyph must remain readable against its fill.");
                var presenter = primary.GetVisualDescendants().OfType<ContentPresenter>().Single(control => control.Name == "PART_ContentPresenter");
                Require(Contrast(((ISolidColorBrush)((TextBlock)primary.Content!).Foreground!).Color,
                    ((ISolidColorBrush)presenter.Background!).Color) >= 4.5,
                    $"{theme.Id}: a primary button's label must use the shared readable foreground.");
                Require(ReferenceEquals(selected.GetVisualDescendants().OfType<ContentPresenter>().Single(control => control.Name == "PART_ContentPresenter").BorderBrush, Ui.Accent),
                    "Shared selected toggles retain an accent outline, independent of hover.");
                window.MouseMove(checkbox.TranslatePoint(new Point(10, 10), window)!.Value);
                Settle(10);
                Require(Contrast(((ISolidColorBrush)glyph.Fill!).Color, ((ISolidColorBrush)fill.Background!).Color) >= 3,
                    $"{theme.Id}: hovering must preserve checked-glyph contrast.");
                primary.IsEnabled = false;
                Settle(10);
                Require(ReferenceEquals(((TextBlock)primary.Content!).Foreground, Ui.ControlDisabledText),
                    "Factory labels follow the shared disabled foreground.");
                primary.IsEnabled = true;
            }
        }
        finally { window.Close(); Ui.Apply(original); }
        Console.WriteLine("PASS shared checkbox glyphs, primary labels and selected toggles across every bundled theme");
        HoverStyles();
        SourcePathHitArea();
        PathTextWidths();
    }

    /// <summary>
    /// <see cref="PathText"/> at several widths: always one line inside its width, the prefix and the start kept, the file name kept while
    /// it fits and cut in its own middle after that, the whole text as tooltip, and a short path left whole.
    /// </summary>
    private static void PathTextWidths()
    {
        const string path = "/Users/commandertvis/.tereditor/acp/agents/antigravity-acp/1.5.2/agy_acp_server.par";
        var line = new PathText { Prefix = "Runs: ", Path = path };
        var host = new Border { Width = 600, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Child = line };
        var window = new Window { Width = 700, Height = 80, Content = host };
        window.Show();
        try
        {
            var oneLine = 0.0;
            foreach (var width in new double[] { 600, 420, 300, 260, 180, 120, 70 })
            {
                host.Width = width;
                Settle(10);
                var block = line.GetVisualDescendants().OfType<TextBlock>().Single();
                var shown = line.Shown!;
                var lines = block.TextLayout.TextLines;
                if (oneLine == 0) oneLine = lines[0].Height;
                Require(lines.Count == 1 && !lines[0].HasCollapsed && block.Bounds.Height < oneLine * 1.5 && line.Bounds.Width <= width + 0.5 && block.TextLayout.WidthIncludingTrailingWhitespace <= width + 0.5,
                    $"At {width}px the path must stay on one line inside its width, but it showed '{shown}' on {lines.Count} line(s), width {line.Bounds.Width}, height {line.Bounds.Height} against {oneLine}, text {block.TextLayout.WidthIncludingTrailingWhitespace}.");
                Require(shown.StartsWith("Runs: ", StringComparison.Ordinal), $"At {width}px the prefix must stay: '{shown}'.");
                if (width >= 260) Require(shown.EndsWith("/agy_acp_server.par", StringComparison.Ordinal), $"At {width}px the file name must stay whole: '{shown}'.");
                if (width <= 420) Require(shown.Contains('…'), $"At {width}px the middle must become an ellipsis: '{shown}'.");
                if (width == 600) Require(shown == line.FullText, "A path that fits is shown whole.");
                Require(ToolTip.GetTip(line) as string == "Runs: " + path && line.FullText == "Runs: " + path, "The tooltip must be the full text.");
            }
            Require(line.ContextMenu!.Items.OfType<MenuItem>().Any(item => item.Header as string == "Copy path"), "The path's context menu must offer Copy path.");
            line.Path = "/a/b";
            host.Width = 300;
            Settle(10);
            Require(line.Shown == "Runs: /a/b", "A short path stays whole.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS a path text stays on one line at every width, keeps its start and file name, and has the full path as tooltip");
    }

    /// <summary>
    /// In a Context row (chip, path, count) only the path's text is the link: the space beside a short path is inert, and a
    /// long path in a narrow pane trims before the count.
    /// </summary>
    private static void SourcePathHitArea()
    {
        var clicks = 0;
        (DockPanel Row, Button Link, TextBlock Count) Build(string path)
        {
            var row = new DockPanel();
            var count = Ui.Text("~2,969 tok", Ui.Hint, 12);
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
            var chip = ScopedSetting.ScopeChip("project");
            DockPanel.SetDock(chip, Dock.Left);
            row.Children.Add(chip);
            var link = ScopedSetting.SourcePath(path, _ => clicks++);
            row.Children.Add(link);
            return (row, link, count);
        }
        var small = Build("/ws/AGENTS.md");
        var large = Build("/a/very/long/folder/name/that/does/not/fit/in/a/narrow/pane/AGENTS.md");
        var window = new Window { Width = 520, Height = 100, Content = new StackPanel { Children = { small.Row, large.Row } } };
        window.Show();
        try
        {
            Settle(10);
            LinkHitArea.Check(window, small.Link, () => clicks, "A source path in a context row");
            window.Width = 240;
            Settle(10);
            var trimmed = (PathText)large.Link.Content!;
            var right = large.Link.TranslatePoint(new Point(large.Link.Bounds.Width, 0), large.Row)!.Value.X;
            Require(trimmed.Shown!.Contains('…') && trimmed.Shown.EndsWith("/AGENTS.md", StringComparison.Ordinal) && right <= large.Count.Bounds.X + 0.5 &&
                large.Count.Bounds.Width >= large.Count.DesiredSize.Width - 0.5, "A long source path trims with an ellipsis before the count in a narrow pane.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS a source path is clickable on its text only");
    }

    /// <summary>Hover colours of text buttons and the pane separator come from compiled styles and clear when the pointer leaves.</summary>
    private static void HoverStyles()
    {
        var source = ScopedSetting.SourcePath("/tmp/x", _ => { });
        var action = ScopedSetting.RowAction("A", "Del", () => { });
        var danger = ScopedSetting.RowAction("B", "Remove", () => { }, danger: true);
        var separator = new Tereditor.UI.Docking.ResizeHandle(true, _ => { }, _ => { }, () => { });
        separator.Width = 9; separator.Height = 40;
        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel { Children = { source, action, danger, separator } }
        };
        window.Show();
        try
        {
            window.MouseMove(new Point(390, 290));
            Settle(10);
            var sourceText = ((PathText)source.Content!).GetVisualDescendants().OfType<TextBlock>().Single();
            var line = (Border)separator.Child!;
            Require(ReferenceEquals(sourceText.Foreground, Ui.Muted) && sourceText.TextDecorations is null, "A source path rests muted without an underline.");
            Require(ReferenceEquals(line.Background, Ui.BorderBrush), "A pane separator rests in the border color.");
            void Hover(Control control) { window.MouseMove(control.TranslatePoint(new Point(2, 2), window)!.Value); Settle(10); }
            Hover(source);
            Require(ReferenceEquals(sourceText.Foreground, Ui.Accent) && sourceText.TextDecorations is { Count: > 0 }, "Hovering a source path accents and underlines it by style.");
            Hover(action);
            Require(ReferenceEquals(((TextBlock)action.Content!).Foreground, Ui.TextBrush) && ReferenceEquals(sourceText.Foreground, Ui.Muted) && sourceText.TextDecorations is null,
                "Hover clears from the source path and applies to the row action.");
            Hover(danger);
            Require(ReferenceEquals(((TextBlock)danger.Content!).Foreground, Ui.Danger), "A dangerous row action turns red on hover.");
            Hover(separator);
            Require(ReferenceEquals(line.Background, Ui.Accent), "Hovering a pane separator accents its line.");
            window.MouseMove(new Point(390, 290));
            Settle(10);
            Require(ReferenceEquals(line.Background, Ui.BorderBrush) && ReferenceEquals(((TextBlock)danger.Content!).Foreground, Ui.Hint),
                "Leaving clears the hover colors.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS hover colors come from styles and clear on exit");
    }

    private static double Contrast(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255.0;
                return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
            }
            return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
        }
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }
}