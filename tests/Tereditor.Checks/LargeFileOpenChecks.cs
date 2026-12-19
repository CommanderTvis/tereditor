using System.Diagnostics;
using System.Text;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit.Editor;
using Tereditor.Scintilla;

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

    internal sealed record Timing(double Window, double Ready, double Colored, double Typing, double Scroll, double Middle, long Shaped);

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
            var scrolled = (timer.Elapsed - scrollStart).TotalMilliseconds / 10;
            // An edit deep in the text, where a long line is laid out from the middle.
            var middle = timer.Elapsed;
            var at = frame.Editor.Text.Length / 2;
            frame.Editor.SelectRange(at, 0);
            window.KeyTextInput("y");
            Pump();
            if (frame.Editor.Text[at] != 'y') throw new InvalidOperationException("Typing in the middle did not reach the document.");
            return new(shown, ready, colored, typing, scrolled, (timer.Elapsed - middle).TotalMilliseconds, frame.Editor.Document.ShapedBytes);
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
                    Console.WriteLine($"{size / 1_000_000.0:0.0} M {shape.Name}{(wrap ? ", wrapped" : "")}: window {timing.Window:0} ms, revealed {timing.Ready:0} ms, colored {timing.Colored:0} ms, key {timing.Typing:0} ms, middle key {timing.Middle:0} ms, shaped {timing.Shaped / 1024.0:0} KiB, scroll step {timing.Scroll:0} ms");
                }
    }

    // A loaded CI runner is several times slower than this machine; the old code took 20 s for 300 K characters and minutes for 1.6 M.
    private static readonly double Ceiling = 5000;

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    internal static void Run()
    {
        Policies();
        Rows();
        ColorsStay();
        Open(Html(2000, 80), wrap: true);
        // The old code took 20 s here, so a failure shows at once rather than after the 1.6 M cases.
        Check(new("300 K long lines", Html(300_000, 20_000)), wrap: true);
        foreach (var shape in Shapes(1_600_000)) foreach (var wrap in new[] { true, false }) Check(shape, wrap);
        Check(new("one minified line", Html(20_000_000, 0)), wrap: true);
        Check(new("normal lines", Html(20_000_000, 80)), wrap: false);
        Console.WriteLine("PASS Large files: 1.6 M and 20 M characters open at once in every line shape, stay editable and are never shaped whole");
    }

    private static void Check(Shape shape, bool wrap)
    {
        var timing = Open(shape.Text, wrap);
        var label = $"{shape.Name} of {shape.Text.Length / 1_000_000.0:0.0} M{(wrap ? ", wrapped" : "")}";
        Console.WriteLine($"{label}: window {timing.Window:0} ms, revealed {timing.Ready:0} ms, key {timing.Typing:0} ms, middle key {timing.Middle:0} ms, shaped {timing.Shaped / 1024} KiB");
        Require(timing.Window < Ceiling && timing.Ready < Ceiling, $"{label} took {timing.Ready:0} ms to show its text.");
        Require(timing.Typing < Ceiling && timing.Middle < Ceiling, $"{label} took {Math.Max(timing.Typing, timing.Middle):0} ms to take a key.");
        Require(timing.Scroll < Ceiling / 5, $"{label} took {timing.Scroll:0} ms per scroll step.");
        // Work, not time: a line past the limit is cut into rows, so shaping covers the rows on screen and never the line.
        if (!shape.Name.StartsWith("normal", StringComparison.Ordinal))
            Require(timing.Shaped < Math.Min(256 * 1024, shape.Text.Length / 4), $"{label} shaped {timing.Shaped} bytes of {shape.Text.Length}.");
    }

    /// <summary>The line and time limits of the colorer, without a window.</summary>
    private static void Policies()
    {
        var highlighter = new TextMateHighlighter();
        var tag = (byte)Array.IndexOf(TextMateHighlighter.Roles, "tag");
        var text = "<div>" + new string('a', TextMateHighlighter.MaximumLineCharacters + 1) + "</div>\n<p>x</p>\n";
        var styles = highlighter.Highlight(text, "a.html", null, default);
        Require(highlighter.TokenizedLines == 3, "A long line was not counted as a line.");
        Require(styles[1] == 0 && styles[TextMateHighlighter.MaximumLineCharacters] == 0, "A line past the limit was colored.");
        var next = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf("<p>", StringComparison.Ordinal) + 1));
        Require(styles[next] == tag, "The line after a skipped long line lost its colors.");

        var lines = string.Concat(Enumerable.Range(0, 300).Select(index => $"<div class=\"a\" id=\"{index}\">text</div>\n"));
        var whole = new TextMateHighlighter().Highlight(lines, "a.html", null, default);
        var stepped = new TextMateHighlighter();
        var passes = 0;
        byte[] last;
        do { last = stepped.Highlight(lines, "a.html", null, default, budget: TimeSpan.Zero); passes++; }
        while (!stepped.Complete && passes < 1000);
        Require(stepped.Complete && passes > 1, "A pass with no time left did not stop.");
        Require(last.SequenceEqual(whole), "Passes cut by the time budget color differently from one whole pass.");
        Require(new TextMateHighlighter().Highlight(lines, "a.html", null, default, budget: TimeSpan.FromMinutes(1)).SequenceEqual(whole), "A generous budget changed the colors.");
    }

    /// <summary>A long line's rows stay inside the pane whatever they hold, and a line that grows past the limit by an edit wraps too.</summary>
    private static void Rows()
    {
        // Wide characters and tabs count more than a space does, so no row runs past the pane and clips text nobody can scroll to.
        var wide = string.Concat(Enumerable.Repeat("漢字\tabc", 4000));
        var editor = new ScintillaEditor(wide, EditorChecks.Font) { WrapToPane = true };
        var window = new Window { Width = 700, Height = 400, Content = editor };
        try
        {
            window.Show();
            Pump();
            var right = 0;
            for (var position = 0; position < 8000; position += 97) right = Math.Max(right, (int)editor.Document.Send(Tereditor.Scintilla.ScintillaMessage.PointXFromPosition, 0, position));
            Require(right <= editor.Bounds.Width, $"A row of a long line with wide characters and tabs ran to {right} px in a pane of {editor.Bounds.Width:0} px.");
            Require(editor.ContentHeight > 50 * 14, "A long line did not wrap into rows.");
        }
        finally { window.Close(); }

        // Joining two lines past the limit, with wrapping off, wraps the joined line.
        var halves = new string('a', 6000) + "\n" + new string('b', 6000);
        var joiner = new ScintillaEditor(halves, EditorChecks.Font);
        window = new Window { Width = 700, Height = 400, Content = joiner };
        try
        {
            window.Show();
            Pump();
            var before = joiner.ContentHeight;
            joiner.Focus();
            joiner.SelectRange(6000, 1);
            window.KeyPress(Avalonia.Input.Key.Delete, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.None, null);
            window.KeyRelease(Avalonia.Input.Key.Delete, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.None, null);
            for (var turn = 0; turn < 20; turn++) { Pump(); Thread.Sleep(5); }
            Require(joiner.Text.Length == 12_000, "The newline was not deleted.");
            Require(joiner.ContentHeight > before * 10, $"A line joined past the limit did not wrap ({before:0} px before, {joiner.ContentHeight:0} after).");
        }
        finally { window.Close(); }
    }

    /// <summary>An edit that changes the tokenizer state of a whole colored file never blanks the colors below it while the new pass runs.</summary>
    private static void ColorsStay()
    {
        // Under the 1 Mi limit and long enough that a pass outlasts its time budget.
        var text = Html(1_000_000, 80);
        var frame = new EditorFrame(text, "stay");
        var window = new Window { Width = 1000, Height = 700, Content = frame };
        var budget = EditorFrame.PassBudget;
        try
        {
            frame.Highlight("stay.html");
            window.Show();
            var tail = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.LastIndexOf("</html>", StringComparison.Ordinal) + 2));
            long Style(int at) => frame.Editor.Document.Send(ScintillaMessage.GetStyleAt, at);
            var timer = Stopwatch.StartNew();
            // Colored text sits at style 40 and up, one per role; 40 is plain foreground, 0 is not styled yet.
            while (Style(tail) is 0 or 40) { Pump(); Thread.Sleep(2); if (timer.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("The text never got colors."); }
            // From here a budget far below a pass makes every pass that has one stop early, however fast the machine is.
            EditorFrame.PassBudget = TimeSpan.FromMilliseconds(1);
            frame.Editor.Focus();
            frame.Editor.SelectRange(0, 0);
            Pump();
            // "<!--" opens a comment that runs to the end of the file.
            foreach (var key in "<!--")
            {
                window.KeyTextInput(key.ToString());
                tail++;
                Require(Style(tail) != 40, "Typing blanked the colors at the end of a colored file.");
            }
            timer.Restart();
            while (timer.Elapsed < TimeSpan.FromSeconds(2))
            {
                Pump();
                Require(Style(tail) != 40, "The colors at the end of a colored file blanked while the new pass ran.");
                Thread.Sleep(5);
            }
            var comment = (byte)Array.IndexOf(TextMateHighlighter.Roles, "comment");
            timer.Restart();
            while (Style(tail) != 40 + comment)
            {
                Pump();
                if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new InvalidOperationException($"The new pass did not color the rest of the file as a comment (style {Style(tail)}).");
                Thread.Sleep(5);
            }
        }
        finally { EditorFrame.PassBudget = budget; window.Close(); }
    }
}