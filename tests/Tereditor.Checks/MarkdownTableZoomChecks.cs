using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.Checks;

/// <summary>
/// A zoom gesture over a Markdown table scales that table only: wheel with Control or Command, trackpad pinch, limits,
/// reset, scrolling, the scale kept across a live edit, split tables and rendering at 60, 100 and 160 percent.
/// <c>TEREDITOR_TABLE_ZOOM_CAPTURE=&lt;folder&gt;</c> saves a frame per theme and scale.
/// </summary>
internal static class MarkdownTableZoomChecks
{
    private static readonly string Wide = Row(3, "wide column text that makes the table wider than the pane");

    internal static void Run()
    {
        var text = Document(first: "alpha", rows: 3, filler: 6);
        var context = new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), _ => null, (_, _) => { }, 14, 100, true);
        var view = new MarkdownDocumentView(text, "table.md", context);
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        Settle(window);
        var preview = view.Preview;

        var tables = Tables(preview);
        Require(tables.Length == 2, "The document has two tables: " + tables.Length);
        var first = tables[0]; var second = tables[1];
        var natural = Natural(first);
        Require(natural > 800 && preview.TableScale(0) == 1 && !Reset(first).IsVisible, "A wide table starts at 100% without a reset control: " + natural);

        // Outside a table, a zoom wheel does not touch any table.
        var paragraph = preview.GetLogicalDescendants().OfType<SelectableTextBlock>().First(block => Words(block).StartsWith("filler", StringComparison.Ordinal));
        window.MouseWheel(Center(paragraph, window), new Vector(0, 1), RawInputModifiers.Control);
        Require(preview.TableScale(0) == 1 && preview.TableScale(1) == 1, "A zoom wheel outside a table leaves tables alone.");

        // A plain wheel over a table scrolls the page and leaves the scale.
        var offset = preview.Offset;
        window.MouseWheel(Center(first, window), new Vector(0, -3));
        Settle(window);
        Require(preview.Offset.Y > offset.Y && preview.TableScale(0) == 1, "A plain wheel over a table still scrolls the page.");
        preview.Offset = default; Settle(window);

        // Control and Command wheel zoom that table by the shared step and consume the scroll.
        window.MouseWheel(Center(first, window), new Vector(0, 1), RawInputModifiers.Control);
        var step = preview.TableScale(0);
        Require(step > 1 && step < 1.2 && preview.TableScale(1) == 1 && preview.Offset == default, "Control-wheel zooms only the table under the pointer: " + step);
        Require(Math.Abs(step - ZoomGesture.ForWheel(1, 1)) < 1e-9, "The step is the shared wheel step.");
        window.MouseWheel(Center(first, window), new Vector(0, -1), RawInputModifiers.Meta);
        Require(Math.Abs(preview.TableScale(0) - 1) < 0.001, "Command-wheel reverses the step.");
        Settle(window);

        // Trackpad pinch over a cell.
        var cell = first.GetLogicalDescendants().OfType<SelectableTextBlock>().First();
        Pinch(cell, window, 0.2);
        Require(Math.Abs(preview.TableScale(0) - 1.2) < 0.001 && preview.TableScale(1) == 1, "Pinch over a cell zooms the table.");
        Pinch(paragraph, window, 0.2);
        Require(Math.Abs(preview.TableScale(0) - 1.2) < 0.001, "Pinch outside a table does not zoom a table.");

        // Limits.
        for (var i = 0; i < 80; i++) Pinch(cell, window, 0.5);
        Require(preview.TableScale(0) == ZoomGesture.MaxScale, "The table stops at the shared maximum.");
        for (var i = 0; i < 80; i++) Pinch(cell, window, -0.5);
        Require(preview.TableScale(0) == ZoomGesture.MinScale, "The table stops at the shared minimum.");

        // Zoomed out the wide table fits the pane; zoomed in it scrolls inside its block and the page stays put.
        Set(preview, first, window, 0.6);
        Require(Zoomed(first).Bounds.Width * 1 < 800 && Zoomed(first).Bounds.Width <= natural * 0.6 + 1 && first.Scroll.Extent.Width <= first.Scroll.Viewport.Width + 1, "At 60% the wide table fits the pane: " + Zoomed(first).Bounds.Width);
        Set(preview, first, window, 1.6);
        Require(first.Scroll.Extent.Width > first.Scroll.Viewport.Width * 1.5 && preview.Extent.Width <= preview.Viewport.Width + 1 && preview.Offset.X == 0, "At 160% the table scrolls inside its block, not the page.");
        first.Scroll.Offset = new Vector(200, 0); Settle(window);
        Require(first.Scroll.Offset.X > 0 && preview.Offset.X == 0, "Horizontal scrolling moves the table only.");
        Require(Reset(first).IsVisible && ((TextBlock)Reset(first).Content!).Text == "160%" && !Reset(second).IsVisible, "A zoomed table shows its level in a reset control.");

        // Text and links keep working at any scale.
        var words = first.GetLogicalDescendants().OfType<SelectableTextBlock>().First();
        Require(words.GetVisualAncestors().OfType<LayoutTransformControl>().Any(), "The table scales its layout, not a bitmap.");

        // A live edit keeps the scale.
        _ = view.RefreshPreviewAsync(Document(first: "beta", rows: 3, filler: 6));
        Until(window, () => !ReferenceEquals(view.Preview, preview));
        var edited = view.Preview;
        Require(Text(edited).Contains("beta", StringComparison.Ordinal) && Math.Abs(edited.TableScale(0) - 1.6) < 0.001 && Math.Abs(Tables(edited)[0].Scale - 1.6) < 0.001 && edited.TableScale(1) == 1,
            "An edit of the file keeps the table's scale: " + edited.TableScale(0));
        Reset(Tables(edited)[0]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(edited.TableScale(0) == 1 && !Reset(Tables(edited)[0]).IsVisible, "The reset control returns the table to 100%.");
        window.Close(); view.Dispose();

        Split();
        Render();
        Console.WriteLine("PASS Markdown table zoom: gesture over a table only, limits, reset, scrolling, scale kept after an edit, split tables, 60/100/160% in light and dark");
    }

    // A table split into chunks (and a long document) keeps virtualizing, and every chunk shares the scale.
    private static void Split()
    {
        var rows = string.Concat(Enumerable.Range(0, 130).Select(i => $"| row {i} | {i} |\n"));
        var source = "| Name | Value |\n| --- | --- |\n" + rows + "\n" + string.Concat(Enumerable.Range(0, 80).Select(i => $"paragraph {i}\n\n"));
        var context = new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), _ => null, (_, _) => { }, 14, 100, true);
        var preview = new MarkdownPreview(source, "big.md", context);
        var window = new Window { Width = 800, Height = 600, Content = preview };
        window.Show(); Settle(window);
        Require(preview.Content is MarkdownBlockList list && list.Children.Count < list.Blocks.Count(), "A large document still realizes only part of its blocks.");
        var realized = Tables(preview);
        Require(realized.Length >= 1, "A split table's chunks are realized.");
        window.MouseWheel(Center(realized[0], window), new Vector(0, 1), RawInputModifiers.Control);
        Settle(window);
        var scale = preview.TableScale(0);
        Require(scale > 1 && Tables(preview).All(table => Math.Abs(table.Scale - scale) < 1e-9), "Every chunk of a split table follows one scale.");
        preview.Offset = new Vector(0, 300); Settle(window);
        Require(Tables(preview).All(table => Math.Abs(table.Scale - scale) < 1e-9), "A chunk realized later takes the table's scale.");
        window.Close(); preview.Dispose();
    }

    private static void Render()
    {
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        var capture = Environment.GetEnvironmentVariable("TEREDITOR_TABLE_ZOOM_CAPTURE");
        var sizes = new Dictionary<(string, double), (double Width, double Height)>();
        var frames = new Dictionary<(string, double), byte[]>();
        try
        {
            foreach (var (name, variant) in new[] { ("light", ThemeVariant.Light), ("dark", ThemeVariant.Dark) })
                foreach (var scale in new[] { 0.6, 1.0, 1.6 })
                {
                    app.RequestedThemeVariant = variant;
                    var context = new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), _ => null, (_, _) => { }, 14, 100, true);
                    var preview = new MarkdownPreview(Document("alpha", 3, 0), "r.md", context);
                    var window = new Window { Width = 800, Height = 420, Content = preview, RequestedThemeVariant = variant };
                    window.Show(); Settle(window);
                    var table = Tables(preview)[0];
                    Set(preview, table, window, scale);
                    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
                    using var stream = new MemoryStream();
                    frame.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    frames[(name, scale)] = stream.ToArray();
                    sizes[(name, scale)] = (Zoomed(table).Bounds.Width, Zoomed(table).Bounds.Height);
                    if (capture is { Length: > 0 }) { Directory.CreateDirectory(capture); File.WriteAllBytes(Path.Combine(capture, $"table-{name}-{scale * 100:0}.png"), frames[(name, scale)]); }
                    window.Close(); preview.Dispose();
                }
        }
        finally { app.RequestedThemeVariant = previous; }
        foreach (var name in new[] { "light", "dark" })
        {
            var (small, normal, large) = (sizes[(name, 0.6)], sizes[(name, 1.0)], sizes[(name, 1.6)]);
            Require(Math.Abs(small.Width - normal.Width * 0.6) < 2 && Math.Abs(large.Width - normal.Width * 1.6) < 2 && Math.Abs(large.Height - normal.Height * 1.6) < 2,
                $"The {name} table scales its width and height with the zoom: {small} {normal} {large}");
            Require(!frames[(name, 0.6)].AsSpan().SequenceEqual(frames[(name, 1.0)]) && !frames[(name, 1.0)].AsSpan().SequenceEqual(frames[(name, 1.6)]), $"The {name} frames differ per scale.");
        }
        Require(!frames[("light", 1.0)].AsSpan().SequenceEqual(frames[("dark", 1.0)]), "Light and dark frames differ.");
    }

    private static string Row(int columns, string cell) => "| " + string.Join(" | ", Enumerable.Range(0, columns).Select(i => $"{cell} {i}")) + " |\n";

    private static string Document(string first, int rows, int filler)
    {
        var header = "| " + string.Join(" | ", Enumerable.Range(0, 3).Select(i => i == 0 ? first : $"Column {i}")) + " |\n| " + string.Join(" | ", Enumerable.Repeat("---", 3)) + " |\n";
        var table = header + string.Concat(Enumerable.Repeat(Wide, rows));
        var fill = string.Concat(Enumerable.Range(0, filler).Select(i => $"filler paragraph {i} with enough words to take a line of its own in the page.\n\n"));
        return "filler first paragraph\n\n" + table + "\n" + fill + "| A | B |\n| --- | --- |\n| 1 | 2 |\n\n" + fill + fill;
    }

    private static ZoomableTable[] Tables(MarkdownPreview preview) => [.. preview.GetLogicalDescendants().OfType<ZoomableTable>()];
    private static Button Reset(ZoomableTable table) => table.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "MarkdownTableZoomReset");
    private static LayoutTransformControl Zoomed(ZoomableTable table) => table.Scroll.GetLogicalDescendants().OfType<LayoutTransformControl>().First();
    private static double Natural(ZoomableTable table) => Zoomed(table).Child!.Bounds.Width;

    private static void Set(MarkdownPreview preview, ZoomableTable table, Window window, double scale)
    {
        var current = preview.TableScale(Array.IndexOf(Tables(preview), table));
        Pinch(table.GetLogicalDescendants().OfType<SelectableTextBlock>().First(), window, scale / current - 1);
        Require(Math.Abs(table.Scale - scale) < 0.01, $"The table is at {scale}: {table.Scale}");
    }

    private static void Pinch(Control target, Window window, double delta)
    {
        var pinch = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, target,
            new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0,
            new PointerPointProperties(), KeyModifiers.None, new Vector(delta, 0));
        target.RaiseEvent(pinch);
        Settle(window);
    }

    private static Point Center(Control control, Window window) => control.TranslatePoint(new Point(control.Bounds.Width / 2, Math.Min(control.Bounds.Height / 2, 8)), window)!.Value;

    private static string Words(SelectableTextBlock block) => block.Text ?? string.Concat(block.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text) ?? []);

    private static string Text(MarkdownPreview preview) => string.Concat(preview.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(Words));

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Until(Window window, Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!done() && DateTime.UtcNow < deadline) { Settle(window); Thread.Sleep(10); }
        Require(done(), "The preview was replaced after the edit.");
        Settle(window);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}