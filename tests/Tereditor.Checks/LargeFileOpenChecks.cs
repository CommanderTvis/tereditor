using System.Diagnostics;
using System.Text;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit.Editor;

namespace Tereditor.Checks;

/// <summary>
/// Opening a large HTML file in the editor: the text shows at once, whatever its line lengths, and typing stays quick.
/// `--large-file-open` prints the phases; the gate case holds each shape to a ceiling a loaded runner meets and the old behavior misses.
/// </summary>
internal static class LargeFileOpenChecks
{
    internal readonly record struct Shape(string Name, string Text);

    private static void Pump()
    { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }

    /// <summary>An HTML-looking document of about <paramref name="characters"/> characters whose lines run about <paramref name="lineLength"/> characters (0 for one line).</summary>
    internal static string Html(int characters, int lineLength)
    {
        var builder = new StringBuilder(characters + 256);
        builder.Append("<!doctype html><html><head><title>Large</title><style>body{margin:0}</style></head><body>");
        var item = 0;
        var line = 0;
        while (builder.Length < characters)
        {
            builder.Append("<div class=\"row\" data-id=\"").Append(item++).Append("\"><a href=\"/page/").Append(item).Append("\">Item ").Append(item).Append("</a><span>text &amp; more</span></div>");
            line += 90;
            if (lineLength > 0 && line >= lineLength) { builder.Append('\n'); line = 0; }
        }
        builder.Append("</body></html>");
        return builder.ToString();
    }

    internal static Shape[] Shapes(int characters) =>
    [
        new("normal lines", Html(characters, 80)),
        new("long lines", Html(characters, 20_000)),
        new("one minified line", Html(characters, 0))
    ];

    internal sealed record Timing(double Window, double Ready, double Colored, double Typing, double Scroll);

    /// <summary>Opens <paramref name="text"/> as an HTML file in a 1000×700 window. Window is open until the first frame, Ready until the editor is revealed, Colored until the end of the text has colors (-1 when the text is too large to color), Typing is the median of five keys after a first one.</summary>
    internal static Timing Open(string text, bool wrap)
    {
        var timer = Stopwatch.StartNew();
        var frame = new EditorFrame(text, "large");
        // The workbench wraps files at a bounded column (120 symbols) by default.
        if (wrap) frame.Editor.WrapWidth = Tereditor.Plugins.UI.Kit.LineWidths.File(Tereditor.Plugins.UI.Kit.LineWidths.FileDefault, true);
        var window = new Window { Width = 1000, Height = 700, Content = frame };
        try
        {
            frame.Highlight("large.html");
            window.Show();
            Pump();
            var shown = timer.Elapsed.TotalMilliseconds;
            while (!frame.HighlightingReady.IsCompleted)
            {
                Pump();
                if (timer.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("Highlighting never finished.");
                Thread.Sleep(2);
            }
            Pump();
            var ready = timer.Elapsed.TotalMilliseconds;
            var colored = -1d;
            if (text.Length <= 1_048_576)
            {
                var tail = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.LastIndexOf("</html>", StringComparison.Ordinal) + 2));
                while (frame.Editor.Document.Send(Tereditor.Scintilla.ScintillaMessage.GetStyleAt, tail) == 0)
                {
                    Pump();
                    if (timer.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("The end of the text never got colors.");
                    Thread.Sleep(2);
                }
                colored = timer.Elapsed.TotalMilliseconds;
            }
            frame.Editor.Focus();
            frame.Editor.SelectRange(0, 0);
            Pump();
            var keys = new List<double>();
            for (var key = 0; key < 6; key++)
            {
                var start = timer.Elapsed;
                window.KeyTextInput("x");
                Pump();
                keys.Add((timer.Elapsed - start).TotalMilliseconds);
            }
            var typing = keys.Skip(1).Order().ElementAt(2);
            if (!frame.Editor.Text.StartsWith("xxxxxx", StringComparison.Ordinal)) throw new InvalidOperationException("Typing did not reach the document.");
            var scrollStart = timer.Elapsed;
            for (var step = 1; step <= 10; step++) { frame.Editor.ScrollToPixel(step * 300); Pump(); }
            return new(shown, ready, colored, typing, (timer.Elapsed - scrollStart).TotalMilliseconds / 10);
        }
        finally { window.Close(); }
    }

    /// <summary>Prints the phases for every shape at 1.6 M and 20 M characters.</summary>
    internal static void Report(int[] args)
    {
        foreach (var size in args)
            foreach (var shape in Shapes(size))
                foreach (var wrap in new[] { true, false })
            {
                var timing = Open(shape.Text, wrap);
                Console.WriteLine($"{size / 1_000_000.0:0.0} M {shape.Name}{(wrap ? ", wrapped" : "")}: window {timing.Window:0} ms, revealed {timing.Ready:0} ms, colored {timing.Colored:0} ms, key {timing.Typing:0} ms, scroll step {timing.Scroll:0} ms");
            }
    }
}
