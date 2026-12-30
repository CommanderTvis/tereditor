using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Ghostty.Avalonia;

using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.UI.Docking;
using Tereditor.UI.Panels;
using Tereditor.UI.State;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

// The Skia renderer: libghostty-vt state drawn by Avalonia's Skia, with real headless input and pixels.
internal static class GhosttySkiaChecks
{
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException("Skia terminal: " + message); }

    private static void Pump()
    { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }

    private static void Until(Func<bool> condition, string description)
    {
        var deadline = Awake.Now.AddSeconds(20);
        while (!condition())
        {
            if (Awake.Now > deadline) throw new InvalidOperationException("Skia terminal condition timed out: " + description);
            Pump();
            Thread.Sleep(10);
        }
    }

    private static void Press(Window window, Key key, PhysicalKey physical, string? symbol, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, symbol);
        window.KeyRelease(key, modifiers, physical, symbol);
        Pump();
    }

    internal static void Run(string root)
    {
        // Settings › Terminal needs no terminal renderer, so it runs wherever the checks do.
        TerminalHostChecks.ReplaySetting(root);
        CheckOnlyRenderer(root);
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) { Console.WriteLine("SKIP Skia terminal renderer"); return; }
        CheckClusters();
        CheckLigatures();
        CheckImages();
        TerminalDeclarationChecks.Run();
        CheckScrollbackLimit();
        CheckPlaceholderCells();
        CheckUrls();
        CheckUrlHover();
        CheckHiddenTerminalsHoldNoSurface();
        CheckRightClickOpensNoMenu();
        CheckHighlightedLinkRightClick();
        CheckFileLinks();
        CheckHyperlinks();
        CheckPointerShapes();
        CheckZoomedDensity();
        CheckEvenGlyphInk();
        if (OperatingSystem.IsMacOS()) Osc52Checks.RunSkia();
        CheckView();
        CheckSelectionAutoscroll();
        CheckShiftClickExtends();
        CheckBlockSelection();
        CheckResizeSettles();
        CheckTouchAndSoftKeyboard();
        CheckIncrementalRendering();
        SkiaOutputChecks.Run(root);
        CheckSession(root);
        CheckWatching(root);
        Console.WriteLine("PASS Skia terminal renderer: libghostty-vt cells, colors, wide/combining text, box drawing, cursor, keyboard and mouse encoding, paste, selection, scrollback, resize, touch and soft-keyboard input, and a host PTY session that survives a renderer restart");
    }

    // History is limited by bytes, not lines, as Ghostty limits it: far more than 10,000 short lines stay, and the oldest go.
    private static void CheckScrollbackLimit()
    {
        using var vt = new Vt(80, 24, GhosttySkiaView.DefaultScrollbackBytes, _ => { });
        const int written = 200_000;
        var output = new StringBuilder();
        for (var i = 0; i < written; i++) output.Append("line ").Append(i).Append("\r\n");
        vt.Write(Encoding.UTF8.GetBytes(output.ToString()));
        var lines = vt.ScreenText().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Require(lines.Length is > 10_500 and < written, $"the byte limit kept {lines.Length} lines.");
        Require(lines[^1].TrimEnd() == $"line {written - 1}" && lines[0] != "line 0", "the newest lines must stay and the oldest go.");
        Console.WriteLine($"PASS Skia scrollback limit: {GhosttySkiaView.DefaultScrollbackBytes / 1_000_000} MB holds {lines.Length} short lines of 80 columns");
    }

    // The terminal font's ligatures form across cells, keep the grid, and break at the cursor and at a change of color.
    private static void CheckLigatures()
    {
        using var view = new GhosttySkiaView { Typeface = TerminalTheme.Typeface.Value, FontSize = 16 };
        var window = new Window { Width = 320, Height = 120, Content = view };
        window.Show(); Pump();
        try
        {
            // Which pixels of the first row hold ink, whatever its color.
            bool[] Ink(string output)
            {
                view.Write(Encoding.UTF8.GetBytes("\ec\e[?25l" + output)); Pump();
                using var frame = window.CaptureRenderedFrame()!;
                var pixels = Pixels(frame);
                var background = pixels[^1];
                var row = frame.PixelSize.Width * (int)(view.Padding.Top + view.CellCenter(0, 0)!.Value.Y);
                return [.. pixels.Take(row).Select(pixel => pixel != background)];
            }
            // The same characters, shaped apart because each has its own color.
            bool[] Apart(string text) => Ink(string.Concat(text.Select((character, i) => $"\e[{(i % 2 == 0 ? 97 : 93)}m{character}")));
            foreach (var ligature in new[] { "->", "!=", "===", "=>" })
                Require(!Ink(ligature).SequenceEqual(Apart(ligature)), $"'{ligature}' drew no ligature.");
            Require(Ink("plain").Count(set => set) is > 0 and var plain && Math.Abs(plain - Apart("plain").Count(set => set)) < plain / 10,
                "shaping a word moved its letters.");
            // The cursor inside a ligature shows its characters as typed.
            view.Write("\ec->\e[1G"u8); Pump();
            using var broken = window.CaptureRenderedFrame()!;
            view.Write("\ec->\e[10G"u8); Pump();
            using var joined = window.CaptureRenderedFrame()!;
            var second = view.CellCenter(1, 0)!.Value;
            var half = (int)((view.CellCenter(1, 0)!.Value.X - view.CellCenter(0, 0)!.Value.X) / 2);
            Color[] Cell(Bitmap frame) => [.. Enumerable.Range(-half + 1, half * 2 - 2).SelectMany(dx =>
                Enumerable.Range(-6, 13).Select(dy => Pixels(frame)[((int)second.Y + dy) * frame.PixelSize.Width + (int)second.X + dx]))];
            Require(!Cell(broken).SequenceEqual(Cell(joined)), "the cursor did not break the ligature.");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia ligatures: the terminal font's ligatures form across cells and break at the cursor and at a color change");
    }

    // Kitty graphics, the one image protocol Ghostty draws: raw and PNG pixels, a temporary file, placement under and over
    // text, placeholder cells, scrolling, deletion, animation and the size query image programs make.
    private static void CheckImages()
    {
        var replies = new List<byte>();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        view.Input += (_, data) => replies.AddRange(data.ToArray());
        var window = new Window { Width = 480, Height = 240, Content = view };
        window.Show(); Pump();
        try
        {
            void Write(string output) { view.Write(Encoding.UTF8.GetBytes(output)); Pump(); }
            string Kitty(string control, byte[] data) => $"\e_G{control};{Convert.ToBase64String(data)}\e\\";
            byte[] Solid(byte r, byte g, byte b) => [.. Enumerable.Repeat(new[] { r, g, b }, 40 * 40).SelectMany(pixel => pixel)];
            int Count(Color color)
            {
                using var frame = window.CaptureRenderedFrame()!;
                return Pixels(frame).Count(pixel => pixel == color);
            }
            var red = Color.FromRgb(255, 0, 0);
            var green = Color.FromRgb(0, 255, 0);
            var blue = Color.FromRgb(0, 0, 255);

            Write("\e[?25l\e[16t");
            var report = Encoding.ASCII.GetString([.. replies]);
            Require(report.StartsWith("\e[6;", StringComparison.Ordinal) && report.EndsWith('t'), "the cell size was not reported: " + report);
            replies.Clear();

            Write(Kitty("a=T,f=24,s=40,v=40,i=1", Solid(255, 0, 0)));
            Require(Encoding.ASCII.GetString([.. replies]).Contains("i=1;OK", StringComparison.Ordinal), "the transmission was not acknowledged.");
            Require(Count(red) > 1000, "a raw image drew no pixels.");
            Require(view.ImageCopies == (1, 40 * 40 * 4), $"the copy of a 40x40 image is {view.ImageCopies}.");

            using var bitmap = new SkiaSharp.SKBitmap(40, 40);
            bitmap.Erase(new SkiaSharp.SKColor(0, 255, 0));
            using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            Write("\ec\e[?25l" + Kitty("a=T,f=100,i=2,q=2", png.ToArray()));
            Require(Count(green) > 1000 && Count(red) == 0, "a PNG image was not decoded and drawn.");

            var file = Path.Combine(Path.GetTempPath(), $"tty-graphics-protocol-{Guid.NewGuid():N}");
            File.WriteAllBytes(file, Solid(0, 0, 255));
            Write("\ec\e[?25l" + Kitty("a=T,t=t,f=24,s=40,v=40,i=3,q=2", Encoding.UTF8.GetBytes(file)));
            Require(Count(blue) > 1000 && !File.Exists(file), "a temporary-file image was not drawn and removed.");

            // Below text, the glyphs stay; above it, the image covers them.
            Write("\ec\e[?25l\e[38;2;0;255;0m\u2588\u2588\e[H" + Kitty("a=T,f=24,s=40,v=40,i=4,z=-1,q=2", Solid(255, 0, 0)));
            var under = Count(green);
            Write("\ec\e[?25l\e[38;2;0;255;0m\u2588\u2588\e[H" + Kitty("a=T,f=24,s=40,v=40,i=5,q=2", Solid(255, 0, 0)));
            Require(under > 100 && Count(green) == 0, $"image layers: {under} glyph pixels under, {Count(green)} over.");

            Write("\ec\e[?25l" + Kitty("a=T,U=1,f=24,s=40,v=40,i=6,c=2,r=1,q=2", Solid(0, 0, 255)) + "\e[38;5;6m\U0010EEEE\u0305\u0305\U0010EEEE\u0305\u030D");
            Require(Count(blue) > 100, "placeholder cells showed no image.");

            Write("\ec\e[?25l" + Kitty("a=T,f=24,s=40,v=40,i=7,q=2", Solid(255, 0, 0)) + new string('\n', 60));
            Require(Count(red) == 0 && view.ImageCopies.Count == 0, "an image scrolled out of view kept its copy.");
            // One wheel event scrolls at most 50 lines.
            for (var i = 0; i < 2; i++) window.MouseWheel(new Point(100, 100), new Vector(0, 100));
            Pump();
            Require(Count(red) > 1000, "scrolling back did not show the image again.");
            Write("\e_Ga=d,d=I,i=7\e\\");
            Require(Count(red) == 0 && view.ImageCopies.Count == 0, "deleted images stayed.");

            // A second frame, then play: the picture changes without any further output.
            Write("\ec\e[?25l" + Kitty("a=T,f=24,s=40,v=40,i=8,q=2", Solid(255, 0, 0)) + Kitty("a=f,f=24,s=40,v=40,i=8,z=40,q=2", Solid(0, 0, 255)) +
                "\e_Ga=a,i=8,r=1,z=40,q=2\e\\\e_Ga=a,i=8,s=3,q=2\e\\");
            Until(() => Count(blue) > 1000, "the animation's second frame");
            Until(() => Count(red) > 1000, "the animation's first frame again");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia images: Kitty raw, PNG and temporary-file images draw under and over text, in placeholder cells and in scrollback, animate, give their copies back, and the cell size is reported");
    }

    // An agent's empty prompt draws its hint faint, with its own cursor as an inverse cell on the hint's first glyph. The
    // viewport read blanks both, so only typed text is left for the draft guard. The attributes are the SGR the agents
    // emit (2 faint, 7 inverse), not captured from a live session.
    private static void CheckPlaceholderCells()
    {
        const string Faint = "\e[2m", Inverse = "\e[7m", Reset = "\e[0m";
        static string Screen(string content)
        {
            using var view = new GhosttySkiaView();
            view.Write(Encoding.UTF8.GetBytes(content));
            return view.ReadViewport(omitFaint: true);
        }
        Require(Screen($"❯ {Inverse}P{Reset}{Faint}ress up to edit queued messages{Reset}").Contains("ress up", StringComparison.Ordinal) is false, "a faint placeholder is blanked");
        Require(Screen("❯ fix the build").Contains("fix the build", StringComparison.Ordinal), "typed text stays");
        Require(Screen($"❯ fix the build {Faint}(tab to accept a suggestion){Reset}") is { } mixed && mixed.Contains("fix the build", StringComparison.Ordinal) && !mixed.Contains("accept", StringComparison.Ordinal), "a faint suggestion beside typed text is blanked");
        using var plain = new GhosttySkiaView();
        plain.Write(Encoding.UTF8.GetBytes($"❯ {Faint}hint{Reset}"));
        Require(plain.ReadViewport(omitFaint: false).Contains("hint", StringComparison.Ordinal), "without omitFaint the hint stays in the read");
    }

    private static void CheckUrls()
    {
        using var vt = new Vt(16, 8, 1_000_000, _ => { });
        const string url = "https://example.com/long/path?q=1";
        vt.Write(Encoding.UTF8.GetBytes(url));
        Require(vt.Snapshot(out var frame), "URL snapshot failed.");
        var links = GhosttySkiaView.FindUrls(frame);
        Require(links.Count == url.Length && links.Values.All(value => value == url), "wrapped URL lost cells or changed its target.");
        vt.Resize(10, 8, 8, 16);
        Require(vt.Snapshot(out frame), "reflow snapshot failed.");
        links = GhosttySkiaView.FindUrls(frame);
        Require(links.Count == url.Length && links.Values.All(value => value == url), "resizing broke the wrapped URL.");
        vt.Resize(16, 8, 8, 16);
        vt.Write("\ec"u8);
        vt.Write("https://one.test\r\n/other"u8);
        Require(vt.Snapshot(out frame), "hard-break snapshot failed.");
        links = GhosttySkiaView.FindUrls(frame);
        Require(links.Count == "https://one.test".Length && links.Values.All(value => value == "https://one.test") && !links.ContainsKey(16), "hard line break joined unrelated text into a URL.");
        vt.Resize(80, 8, 8, 16);
        vt.Write("\ec(https://example.com/a_(b))."u8);
        Require(vt.Snapshot(out frame), "punctuation snapshot failed.");
        links = GhosttySkiaView.FindUrls(frame);
        Require(links.Values.All(value => value == "https://example.com/a_(b)") && links.Count == 25, "URL punctuation or balanced parentheses were not preserved.");
        foreach (var address in new[] { "mailto:a@example.com", "ftp://ftp.example.com/x", "ssh:me@host", "ssh://me@host:22", "git://example.com/r.git",
            "tel:+12125550100", "magnet:?xt=urn:btih:abc", "ipfs://bafy/x", "ipns://name", "gemini://example.org/", "gopher://example.org/1", "news:comp.lang" })
        {
            vt.Write(Encoding.UTF8.GetBytes($"\ec see {address}."));
            Require(vt.Snapshot(out frame), "scheme snapshot failed.");
            links = GhosttySkiaView.FindUrls(frame);
            Require(links.Count == address.Length && links.Values.All(value => value == address), $"{address} was not linked: '{links.Values.FirstOrDefault()}'.");
        }
        vt.Write("\ec over ssh: then http:// and file:///etc/hosts"u8);
        Require(vt.Snapshot(out frame) && GhosttySkiaView.FindUrls(frame).Count == 0, "a bare scheme or a file URL was linked as text.");
    }

    private static void CheckUrlHover()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        window.Show(); Pump();
        try
        {
            view.Focus();
            view.Write("\e[?25lhttps://example.com/a/very/long/wrapped/path"u8); Pump();
            var cw = (view.Bounds.Width - view.Padding.Left - view.Padding.Right) / view.Size.Columns;
            var ch = (view.Bounds.Height - view.Padding.Top - view.Padding.Bottom) / view.Size.Rows;
            var point = new Point(view.Padding.Left + cw * 1.5, view.Padding.Top + ch * 1.5);
            window.MouseMove(point); Pump();
            using var plain = window.CaptureRenderedFrame()!;
            var before = view.RowsRecorded;
            var link = LinkModifier();
            window.KeyPress(link.Key, link.Raw, link.Physical, null); Pump();
            Require(view.Cursor?.ToString() == "Hand", "wrapped continuation did not show the link cursor.");
            Require(view.RowsRecorded >= before + 2, "hover did not repaint all wrapped URL rows.");
            using var underlined = window.CaptureRenderedFrame()!;
            Require(!Pixels(plain).SequenceEqual(Pixels(underlined)), "hover did not visibly underline the URL.");
            window.KeyRelease(link.Key, RawInputModifiers.None, link.Physical, null); Pump();
            using var cleared = window.CaptureRenderedFrame()!;
            Require(Pixels(plain).SequenceEqual(Pixels(cleared)), "removing the modifier left stale underlines.");
        }
        finally { window.Close(); Pump(); }
    }

    // Only the terminal on screen owns a framebuffer surface: hidden ones hold none, a hidden one gives its surface back after
    // the grace period, showing it again repaints it identically, and resizing keeps one surface at the pane's size.
    internal static void CheckHiddenTerminalsHoldNoSurface()
    {
        var views = Enumerable.Range(0, 3).Select(index => new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14, ReleaseDelay = TimeSpan.FromMilliseconds(100) }).ToArray();
        var host = new Grid();
        foreach (var view in views) { view.IsVisible = view == views[0]; host.Children.Add(view); view.Write("\e[?25lhello hidden terminals"u8); }
        var window = new Window { Width = 300, Height = 200, Content = host };
        var baseline = GhosttySkiaView.LiveSurfaceCount;
        window.Show(); Pump();
        try
        {
            Until(() => views[0].HoldsSurface, "the visible terminal draws");
            Require(views.Count(view => view.HoldsSurface) == 1 && GhosttySkiaView.LiveSurfaceCount == baseline + 1, "with three terminals and one visible exactly one must hold a surface.");
            using var before = window.CaptureRenderedFrame()!;
            var bytes = GhosttySkiaView.LiveSurfaceBytes;
            Require(bytes > 0, "the surface must have a size.");
            views[0].IsVisible = false; Pump();
            Until(() => !views[0].HoldsSurface, "a hidden terminal gives its surface back after the grace period");
            Require(GhosttySkiaView.LiveSurfaceCount == baseline && GhosttySkiaView.LiveSurfaceBytes == 0, "no terminal on screen must leave no surface.");
            views[0].IsVisible = true; Pump();
            Until(() => views[0].HoldsSurface, "showing the terminal again recreates its surface");
            Require(GhosttySkiaView.LiveSurfaceCount == baseline + 1 && GhosttySkiaView.LiveSurfaceBytes == bytes, "showing again must hold one surface of the same size.");
            using var after = window.CaptureRenderedFrame()!;
            Require(Pixels(before).SequenceEqual(Pixels(after)), "a recreated surface must repaint the same pixels at once.");
            // Switching away detaches the view: the same release applies.
            host.Children.Remove(views[0]);
            Until(() => !views[0].HoldsSurface, "a detached terminal gives its surface back");
            host.Children.Add(views[0]); Pump();
            Until(() => views[0].HoldsSurface, "reattaching recreates the surface");
            // Resizing replaces the surface, never adds one.
            for (var step = 0; step < 6; step++)
            {
                window.Width = 300 + 20 * (step + 1); window.Height = 200 + 10 * (step + 1); Pump(); Pump();
                Require(GhosttySkiaView.LiveSurfaceCount == baseline + 1, $"resize step {step} must keep exactly one surface, got {GhosttySkiaView.LiveSurfaceCount - baseline}.");
            }
        }
        finally
        {
            window.Close(); Pump();
            foreach (var view in views) view.Dispose();
        }
        Require(GhosttySkiaView.LiveSurfaceCount == baseline, "disposing the terminals must leave no surface.");
        Console.WriteLine("PASS hidden terminals hold no surface: three terminals with one visible held 1 surface, hiding or detaching released it after the grace period, showing repainted identically, six resizes kept one, and disposal left none");
    }

    // A plain right-click opens no menu anywhere: a program tracking the mouse gets it, otherwise it is ignored.
    private static void CheckRightClickOpensNoMenu()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        window.Show(); Pump();
        try
        {
            const string url = "https://example.com/a/very/long/wrapped/path";
            view.Write(Encoding.UTF8.GetBytes("\e[?25l" + url)); Pump();
            var cw = (view.Bounds.Width - view.Padding.Left - view.Padding.Right) / view.Size.Columns;
            var ch = (view.Bounds.Height - view.Padding.Top - view.Padding.Bottom) / view.Size.Rows;
            var point = new Point(view.Padding.Left + cw * 1.5, view.Padding.Top + ch * 1.5);
            void RightClick(RawInputModifiers modifiers = RawInputModifiers.None)
            {
                window.MouseDown(point, MouseButton.Right, modifiers); window.MouseUp(point, MouseButton.Right, modifiers); Pump();
            }
            var output = new List<byte>();
            view.Input += (_, bytes) => output.AddRange(bytes.ToArray());
            RightClick();
            Require(view.ClipboardMenu is null && output.Count == 0, "RMB on a wrapped URL opened a menu or reached a program that does not track the mouse.");
            point = new Point(view.Padding.Left + cw * 1.5, view.Padding.Top + ch * .5);
            RightClick(RawInputModifiers.Shift);
            Require(view.ClipboardMenu is null && output.Count == 0, "Shift+RMB opened a menu or reached a program that does not track the mouse.");
            view.Write("\e[?1000h\e[?1006h"u8); Pump();
            RightClick();
            Require(view.ClipboardMenu is null && Encoding.UTF8.GetString(output.ToArray()).Contains("\e[<2;", StringComparison.Ordinal),
                "RMB must reach programs tracking the mouse and open no menu.");
        }
        finally { window.Close(); Pump(); }
    }

    private static void CheckHighlightedLinkRightClick()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        var opened = new List<TerminalLink>();
        TerminalLink Link(string text) => new(text.IndexOf("abcdef12", StringComparison.Ordinal), 8, "tereditor-commit:abcdef12", 1, 1, false);
        Task<IReadOnlyList<TerminalLink>> Resolve(string text, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TerminalLink>>(text.Contains("abcdef12", StringComparison.Ordinal) ? [Link(text)] : []);
        view.ResolveFileLinks = Resolve;
        view.OpenFileLink = link => { opened.Add(link); return Task.CompletedTask; };
        window.Show(); Pump();
        try
        {
            view.Write("\e[?25l\e[?1000h\e[?1006habcdef12 plain"u8); Pump();
            using var plain = window.CaptureRenderedFrame()!;
            view.ResolveHighlightedLinks = Resolve;
            view.Write("\r"u8);
            var output = new List<byte>();
            view.Input += (_, bytes) => output.AddRange(bytes.ToArray());
            var cw = (view.Bounds.Width - view.Padding.Left - view.Padding.Right) / view.Size.Columns;
            var ch = (view.Bounds.Height - view.Padding.Top - view.Padding.Bottom) / view.Size.Rows;
            Until(() =>
            {
                Pump();
                using var frame = window.CaptureRenderedFrame()!;
                return !Pixels(plain).SequenceEqual(Pixels(frame));
            }, "validated hash underline");
            void RightClick(double column)
            {
                var point = new Point(view.Padding.Left + cw * column, view.Padding.Top + ch * .5);
                window.MouseDown(point, MouseButton.Right); window.MouseUp(point, MouseButton.Right); Pump();
            }
            RightClick(2.5);
            Require(view.ClipboardMenu is null && opened.Count == 0 && Encoding.UTF8.GetString(output.ToArray()).Contains("\e[<2;", StringComparison.Ordinal),
                "Right-click on an underlined hash must reach the tracking program, open no menu and navigate nowhere.");
        }
        finally { window.Close(); Pump(); }
    }

    internal static void CheckPersistentHighlights()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        window.Show(); Pump();
        try
        {
            view.Write("\e[?25lcommit abcdef12 and deadbeef"u8); Pump();
            using var plain = window.CaptureRenderedFrame()!;
            var calls = 0;
            view.ResolveHighlightedLinks = (text, token) =>
            {
                Require(!Dispatcher.UIThread.CheckAccess(), "visible-link resolution ran on the dispatcher.");
                Interlocked.Increment(ref calls);
                var start = text.IndexOf("abcdef12", StringComparison.Ordinal);
                return Task.FromResult<IReadOnlyList<TerminalLink>>(start < 0 ? [] : [new(start, 8, "validated-commit", 1, 1, false)]);
            };
            view.Write("\r"u8); Pump();
            Until(() =>
            {
                using var frame = window.CaptureRenderedFrame()!;
                return calls > 0 && !Pixels(plain).SequenceEqual(Pixels(frame));
            }, "persistent link highlight without modifier or pointer");
            using var underlined = window.CaptureRenderedFrame()!;
            Require(!Pixels(plain).SequenceEqual(Pixels(underlined)), "validated commit did not gain visible underlines without hover.");
            var resolvedCalls = calls;
            view.Write("\r"u8); Pump();
            Require(calls == resolvedCalls, "unchanged visible text bypassed the highlight cache.");
            view.ResolveHighlightedLinks = null;
            view.Write("\r"u8); Pump();
            using var cleared = window.CaptureRenderedFrame()!;
            Require(Pixels(plain).SequenceEqual(Pixels(cleared)), "removing resolved highlights left stale pixels.");
            Console.WriteLine("PASS visible terminal links: background lookup, no-modifier pixels, bounded cache reuse and stale underline removal");
        }
        finally { window.Close(); Pump(); }
    }

    // A frame never shows a line without the underlines a later frame adds: new lines wait for their first
    // resolution before they are presented, and output elsewhere keeps the underlines already shown.
    internal static void CheckUnderlinesBeforeFrame()
    {
        const string url = "https://example.test/x", path = "src/Main.cs";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = GhosttySkiaView.HoldLimit;
        GhosttySkiaView.HoldLimit = TimeSpan.FromSeconds(10);
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        view.ResolveHighlightedLinks = async (text, token) =>
        {
            if (text.Contains(path, StringComparison.Ordinal)) await gate.Task;
            var links = new List<TerminalLink>();
            foreach (var target in new[] { url, path })
                for (var at = text.IndexOf(target, StringComparison.Ordinal); at >= 0; at = text.IndexOf(target, at + 1, StringComparison.Ordinal))
                    links.Add(new(at, target.Length, "/project/" + target, 1, 1, false));
            return links;
        };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            const string line = "see " + url + " and " + path;
            var below = 2 * view.Size.Columns; // the two failed commands above take the first rows
            int[] expected = [.. Enumerable.Range(below + 4, url.Length), .. Enumerable.Range(below + line.Length - path.Length, path.Length)];
            Until(() => view.Frames > 0, "first frame");
            Pump(); Pump();
            // Two failed commands show two badges; they must stay drawn in every frame, held ones included.
            const string failed = "\e]133;A\a$ \e]133;B\afalse\r\n\e]133;C\a\e]133;D;1\a";
            view.Write(Encoding.UTF8.GetBytes(failed + failed));
            Until(() => view.FailedCommandRows.Count == 2 && view.BadgesDrawn == 2, "two failed-command badges");
            var frames = view.Frames;
            view.Write(Encoding.UTF8.GetBytes("\e[?25l" + line + "\r\n")); Pump(); Pump();
            Require(view.BadgesDrawn == 2, $"the failed-command badges vanished from a held frame ({view.BadgesDrawn} drawn).");
            Require(view.Frames == frames && view.HeldFrames > 0, $"a frame showed a new link line before its underlines resolved (frames {frames} to {view.Frames}, held {view.HeldFrames}).");
            gate.SetResult();
            Until(() => view.Frames > frames, "the link line presented once resolved");
            Require(view.LinkCells.SequenceEqual(expected), "the first frame showing the link line lacked its underlines: [" + string.Join(", ", view.LinkCells) + "].");
            foreach (var (output, row) in new[] { ("\e[5;1Htyped", "the cursor row"), ("\e[6;1Hother\e[8;1H", "an unrelated row") })
            {
                frames = view.Frames;
                view.Write(Encoding.UTF8.GetBytes(output));
                Until(() => view.Frames > frames, "output on " + row);
                Require(view.LinkCells.SequenceEqual(expected), "output on " + row + " cleared the shown underlines.");
            }
        }
        finally { GhosttySkiaView.HoldLimit = limit; window.Close(); Pump(); }
        Console.WriteLine("PASS Skia terminal underlines resolve before the frame showing their line, and survive output on other rows");
    }

    // A line being edited keeps the underline of a resolved name from its first frame, before it resolves again: the
    // name moves with the text through wrapping and scrolling, and a changed or removed one loses it at once.
    internal static void CheckEditedLineKeepsUnderlines()
    {
        const string name = "docs/foo.md", added = "bar.md";
        var gate = Task.CompletedTask;
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        view.ResolveHighlightedLinks = async (text, token) =>
        {
            await gate.WaitAsync(token);
            return [.. System.Text.RegularExpressions.Regex.Matches(text, @"(?<![\w/])(docs/foo\.md|bar\.md)(?!\w)")
                .Select(match => new TerminalLink(match.Index, match.Length, "/project/" + match.Value, 1, 1, false))];
        };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            Until(() => view.Frames > 0, "first frame");
            Pump(); Pump();
            var (columns, rows) = (view.Size.Columns, view.Size.Rows);
            view.Write(Encoding.UTF8.GetBytes("$ cat " + name));
            Until(() => view.LinkCells.SequenceEqual(Enumerable.Range(6, name.Length)), "the typed name's underline");

            // From here no resolution finishes until the gate opens.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gate = release.Task;
            void Redraw(string output, string step, params int[] cells)
            {
                var frames = view.Frames;
                view.Write(Encoding.UTF8.GetBytes("\e[H\e[2J" + output));
                Until(() => view.Frames > frames, step);
                Require(view.LinkCells.SequenceEqual(cells),
                    $"{step}: expected underlined cells [{string.Join(",", cells)}], got [{string.Join(",", view.LinkCells)}].");
            }
            int[] At(int first) => [.. Enumerable.Range(first, name.Length)];
            Redraw($"$ cat {name} -n", "typing after the name", At(6));
            Redraw($"$ sudo cat {name} -n", "typing before the name", At(11));
            Redraw($"$ cat {name}.", "a period typed after the name", At(6));
            var padding = new string('a', columns - 5);
            Redraw($"{padding} {name}", "the name wrapping onto the next row", At(columns - 4));
            Redraw($"\e[{rows};1H{padding} {name}", "the wrapped line scrolling the screen", At((rows - 1) * columns - 4));
            Redraw($"│ > edit {name}     │", "a name inside a program's input box", At(9));
            Redraw($"$ cat {name}\r\nnew {name}", "the name repeated on a new line under the resolved one", At(6));
            Redraw($"$ cat {name}x", "a character added to the name");
            Redraw($"$ cat x{name}", "a character added before the name");
            Redraw($"$ cat docs/fo.md", "a character removed from the name");
            Redraw("$ cat ", "the removed name");
            Redraw($"$ cat {added} ", "a newly typed name");
            release.SetResult();
            Until(() => view.LinkCells.SequenceEqual(Enumerable.Range(6, added.Length)), "the new name's underline once resolved");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia terminal underlines stay on a resolved name while its line is edited, and leave a changed one");
    }

    // A failed-command badge sits on the command line it belongs to: it moves with that line while output scrolls,
    // is not drawn on the alternate screen, and goes when a program erases or overwrites the line or it scrolls out.
    internal static void CheckFailedBadgesFollowContent()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            Until(() => view.Frames > 0, "first frame");
            var last = view.Size.Rows;
            const string failed = "\e]133;A\a$ \e]133;B\afalse\r\n\e]133;C\a\e]133;D;1\a";
            void Send(string text) { view.Write(Encoding.UTF8.GetBytes(text)); Pump(); Pump(); }
            void Expect(string description, params int[] rows)
            {
                Until(() => view.FailedCommandRows.SequenceEqual(rows) && view.BadgesDrawn == rows.Length,
                    description + ": expected badge rows [" + string.Join(", ", rows) + "], got [" + string.Join(", ", view.FailedCommandRows) + "] (" + view.BadgesDrawn + " drawn)");
            }
            Send("\e[4;1H" + failed);
            Expect("failed command on its line", 3);
            Send("\e[" + last + ";1H\r\n\r\n");
            Expect("two lines of output scrolled", 1);
            Send("\e[?1049h\e[H\e[2Jfull-screen program\e[3;1Hmore");
            Expect("alternate screen");
            Send("\e[?1049l");
            Expect("back from the alternate screen", 1);
            Send("\e[2;1H\e[2Kredrawn by a program");
            Expect("command line overwritten");
            Send("\e[6;1H" + failed + "\e[" + last + ";1H" + string.Concat(Enumerable.Repeat("\r\n", 6)));
            Expect("command line scrolled out");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia failed-command badges follow their line, skip the alternate screen and go with erased lines");
    }

    // The key that arms terminal links: Command on macOS, Control elsewhere, as GhosttySkiaView reads it from the platform.
    private static (Key Key, PhysicalKey Physical, RawInputModifiers Raw) LinkModifier() =>
        Application.Current!.PlatformSettings!.HotkeyConfiguration.CommandModifiers == KeyModifiers.Meta
            ? (Key.LWin, PhysicalKey.MetaLeft, RawInputModifiers.Meta)
            : (Key.LeftCtrl, PhysicalKey.ControlLeft, RawInputModifiers.Control);

    internal static void CheckFileLinks()
    {
        var link = LinkModifier();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        var opened = new List<TerminalLink>();
        var calls = 0;
        const string path = "src/a/very/long/path/Main.cs:12:3";
        view.ResolveFileLinks = (text, token) =>
        {
            Interlocked.Increment(ref calls);
            Require(!Dispatcher.UIThread.CheckAccess(), "file lookup ran on the dispatcher.");
            IReadOnlyList<TerminalLink> links = text.TrimEnd() == path ? [new(0, path.Length, "/project/Main.cs", 12, 3, false)] : [];
            return Task.FromResult(links);
        };
        view.OpenFileLink = link => { opened.Add(link); return Task.CompletedTask; };
        window.Show(); Pump();
        try
        {
            view.Focus(); view.Write(Encoding.UTF8.GetBytes("\e[?25l" + path)); Pump();
            var cw = (view.Bounds.Width - view.Padding.Left - view.Padding.Right) / view.Size.Columns;
            var ch = (view.Bounds.Height - view.Padding.Top - view.Padding.Bottom) / view.Size.Rows;
            var point = new Point(view.Padding.Left + cw * 1.5, view.Padding.Top + ch * 1.5);
            window.MouseMove(point); Pump();
            Require(calls == 0, "ordinary pointer movement queried files.");
            window.KeyPress(link.Key, link.Raw, link.Physical, null);
            Until(() => view.Cursor?.ToString() == "Hand", "file link on wrapped continuation");
            window.MouseDown(point, MouseButton.Left, link.Raw);
            window.MouseUp(point, MouseButton.Left, link.Raw);
            Until(() => opened.Count == 1, "file navigation");
            Require(opened[0].Line == 12 && opened[0].Column == 3, "file click lost source coordinates.");
            window.KeyRelease(link.Key, RawInputModifiers.None, link.Physical, null); Pump();
            Require(view.Cursor?.ToString() != "Hand", "file hover survived modifier release.");
            window.MouseDown(point, MouseButton.Right); window.MouseUp(point, MouseButton.Right); Pump();
            Require(view.ClipboardMenu is null && opened.Count == 1, "Right-click on a file link opened a menu or navigated.");
            view.Write("\r\e[2Kmissing.cs"u8); Pump();
            window.KeyPress(link.Key, link.Raw, link.Physical, null); Pump();
            Require(view.Cursor?.ToString() != "Hand", "changed output kept stale file link.");
        }
        finally { window.Close(); Pump(); }
    }

    // OSC 8 hyperlinks, read from libghostty-vt's cells: their whole range (wrapped too) underlines under Command-hover,
    // the target shows as the tooltip, and Command-click routes as Metal does: file URLs to the editor through the
    // resolver, never the system launcher; web URLs to the launcher. Text-detected URLs keep working beside them.
    internal static void CheckHyperlinks()
    {
        var link = LinkModifier();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        var launched = new List<Uri>();
        var previousLaunch = TerminalLinkLauncher.Launch;
        TerminalLinkLauncher.Launch = (_, uri) => { launched.Add(uri); return Task.CompletedTask; };
        var opened = new List<TerminalLink>();
        var resolved = new List<string>();
        view.ResolveFileLinks = (text, _) =>
        {
            lock (resolved) resolved.Add(text);
            return Task.FromResult<IReadOnlyList<TerminalLink>>(text == "file:///project/Main.cs" ? [new(0, text.Length, "/project/Main.cs", 1, 1, false)] : []);
        };
        view.OpenFileLink = link => { opened.Add(link); return Task.CompletedTask; };
        window.Show(); Pump();
        try
        {
            var columns = view.Size.Columns;
            var label = new string('w', columns + 4);
            view.Focus();
            view.Write(Encoding.UTF8.GetBytes("\e[?25l\e[H\e]8;;https://example.com/docs\e\\Docs label\e]8;;\e\\ https://p.io/x\r\n" +
                "\e]8;;file://some-host/project/Main.cs\e\\main file\e]8;;\e\\\r\n\e]8;id=w;https://example.com/wrapped\e\\" + label + "\e]8;;\e\\"));
            Until(() => view.ReadScreen().Contains("main file", StringComparison.Ordinal) && view.ReadScreen().Contains("wwww", StringComparison.Ordinal), "hyperlink output");
            Point Cell(int column, int row) => view.CellCenter(column, row) ?? throw new InvalidOperationException("Skia terminal: no cell geometry.");
            void Hover(int column, int row)
            {
                window.MouseMove(Cell(column, row), link.Raw);
                window.KeyPress(link.Key, link.Raw, link.Physical, null); Pump();
            }
            void Click(int column, int row)
            {
                Hover(column, row);
                window.MouseDown(Cell(column, row), MouseButton.Left, link.Raw);
                window.MouseUp(Cell(column, row), MouseButton.Left, link.Raw);
                window.KeyRelease(link.Key, RawInputModifiers.None, link.Physical, null); Pump();
            }
            Hover(3, 0);
            Require(view.HoveredLink == "https://example.com/docs" && view.Cursor?.ToString() == "Hand" && Equals(ToolTip.GetTip(view), "https://example.com/docs"),
                $"an OSC 8 label did not hover its target: {view.HoveredLink}, {view.Cursor}");
            Require(view.LinkCells.SequenceEqual(Enumerable.Range(0, "Docs label".Length)), "the OSC 8 underline range was not exactly its label: " + string.Join(",", view.LinkCells));
            Hover(columns - 1, 2);
            Require(view.HoveredLink == "https://example.com/wrapped" && view.LinkCells.SequenceEqual(Enumerable.Range(2 * columns, label.Length)),
                $"a soft-wrapped OSC 8 link did not underline across both rows ({view.HoveredLink}, {columns}x{view.Size.Rows}): " + string.Join(",", view.LinkCells) + " screen: " + view.ReadScreen());
            Hover("Docs label ".Length + 2, 0);
            Require(view.HoveredLink == "https://p.io/x", "text-detected URLs stopped working beside OSC 8 links.");
            Click(2, 0);
            Until(() => launched.Count == 1, "OSC 8 web link launch");
            Require(launched[0].AbsoluteUri == "https://example.com/docs", "Command-click opened " + launched[0]);
            Click(2, 1);
            Until(() => opened.Count == 1, "OSC 8 file link navigation");
            Require(launched.Count == 1 && opened[0].Path == "/project/Main.cs",
                "an OSC 8 file link must open in the application, never the launcher; resolved: " + string.Join(", ", resolved));
            window.MouseMove(new Point(1, 1)); Pump();
            Require(view.HoveredLink is null && ToolTip.GetTip(view) is null, "the link tooltip outlived the hover.");
            Console.WriteLine("PASS Skia OSC 8 hyperlinks: exact and wrapped ranges, tooltip target, Command-click to the editor (file) and the browser (web), beside text-detected URLs");
        }
        finally { TerminalLinkLauncher.Launch = previousLaunch; window.Close(); Pump(); }
    }

    // OSC 22 asks for a pointer shape; the view maps Ghostty's names to Avalonia cursors, and a hovered link still shows a hand.
    internal static void CheckPointerShapes()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 240, Height = 160, Content = view };
        window.Show(); Pump();
        try
        {
            Require(view.PointerShape == StandardCursorType.Ibeam, "the terminal pointer did not start as an I-beam.");
            foreach (var (name, expected) in new[] { ("pointer", StandardCursorType.Hand), ("wait", StandardCursorType.Wait), ("crosshair", StandardCursorType.Cross),
                ("ew-resize", StandardCursorType.SizeWestEast), ("not-allowed", StandardCursorType.No), ("default", StandardCursorType.Arrow), ("text", StandardCursorType.Ibeam) })
            {
                view.Write(Encoding.UTF8.GetBytes($"\e]22;{name}\e\\")); Pump();
                Require(view.PointerShape == expected && view.Cursor?.ToString() == expected.ToString(), $"OSC 22 {name} showed {view.PointerShape}, not {expected}.");
            }
            Console.WriteLine("PASS Skia OSC 22 pointer shapes map to Avalonia cursors");
        }
        finally { window.Close(); Pump(); }
    }

    private static void CheckZoomedDensity()
    {
        static List<Color> Render(double fontSize, double zoom)
        {
            using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = fontSize, Padding = default };
            var window = new Window
            {
                Width = 320,
                Height = 160,
                Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(zoom, zoom), Child = view },
            };
            window.Show(); Pump();
            try
            {
                view.Write("\e[?25lZoom ┼ é"u8); Pump();
                using var frame = window.CaptureRenderedFrame()!;
                return Pixels(frame);
            }
            finally { window.Close(); Pump(); }
        }
        // Hinting at 14pt×2 and 28pt moves a few glyph-edge pixels; resampling a 1× framebuffer changes most of the ink.
        var (zoomed, plain) = (Render(14, 2), Render(28, 1));
        var ink = plain.Count(color => color != plain[0]);
        Require(zoomed.Count == plain.Count && zoomed.Zip(plain).Count(pair => pair.First != pair.Second) < ink / 10,
            "a terminal under a zoomed ancestor must rasterize cells at the displayed density instead of resampling them.");
    }

    // The same glyph in every column must have the same ink: the framebuffer is blitted pixel for pixel, never resampled,
    // so fractional scales and sizes cannot drop a pixel column out of some cells ("partly too thin" letters).
    private static void CheckEvenGlyphInk()
    {
        foreach (var zoom in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 13, Padding = default };
            var window = new Window
            {
                Width = 641.3,
                Height = 90.7,
                Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(zoom, zoom), Child = view },
            };
            window.Show(); Pump();
            try
            {
                const int Columns = 40;
                view.Write(Encoding.UTF8.GetBytes("\e[?25l" + new string('o', Columns) + "\r\n" + new string('c', Columns))); Pump();
                using var cells = new CellFonts(EditorChecks.Font, "", 13, zoom);
                var cellPixels = (int)Math.Round(cells.CellWidth * zoom);
                using var frame = window.CaptureRenderedFrame()!;
                var pixels = Pixels(frame);
                var width = frame.PixelSize.Width;
                var rowPixels = (int)Math.Round(cells.CellHeight * zoom);
                var background = pixels[0];
                foreach (var row in new[] { 0, 1 })
                {
                    var ink = new double[width];
                    for (var y = row * rowPixels; y < (row + 1) * rowPixels; y++)
                        for (var x = 0; x < width; x++)
                        {
                            var c = pixels[y * width + x];
                            ink[x] += Math.Abs(c.R - background.R) + Math.Abs(c.G - background.G) + Math.Abs(c.B - background.B);
                        }
                    var first = Enumerable.Range(0, cellPixels).Select(x => ink[x]).ToArray();
                    for (var column = 1; column < Columns && (column + 1) * cellPixels <= width; column++)
                    {
                        var drift = Enumerable.Range(0, cellPixels).Max(x => Math.Abs(ink[column * cellPixels + x] - first[x]));
                        Require(drift <= first.Max() * 0.05,
                            $"row {row} column {column} at zoom {zoom} draws its glyph with different ink than column 0 (max column difference {drift:0} of {first.Max():0}); cells must be blitted at one pixel phase.");
                    }
                }
            }
            finally { window.Close(); Pump(); }
        }
    }

    private static void CheckClusters()
    {
        var replies = new List<byte>();
        using var vt = new Vt(80, 24, 1_000_000, bytes => replies.AddRange(bytes.ToArray()));
        foreach (var reset in new[] { "", "\ec" })
        {
            replies.Clear();
            vt.Write(Encoding.UTF8.GetBytes(reset + "é👍🏽\e[6n"));
            Require(Encoding.UTF8.GetString([.. replies]) == "\e[1;4R",
                "combining marks and emoji modifiers must stay with their base cell, including after terminal reset.");
        }
    }

    private static void CheckIncrementalRendering()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            view.Write("\e[?25l\e[Hfirst unchanged\r\nsecond row\r\nthird unchanged"u8); Pump();
            var recorded = view.RowsRecorded;
            view.Write("\e[2;1Hshort\e[K"u8); Pump();
            Require(view.RowsRecorded == recorded + 1, "a one-row edit rebuilt unchanged rows.");
            using var incremental = window.CaptureRenderedFrame()!;
            view.Typeface = view.Typeface; Pump();
            using var rebuilt = window.CaptureRenderedFrame()!;
            Require(Pixels(incremental).SequenceEqual(Pixels(rebuilt)), "incremental erasure differs from a complete repaint.");

            view.Write("\e[1;1H\e[?25h\e[2 q"u8); Pump();
            recorded = view.RowsRecorded;
            view.Write("\e[3;2H"u8); Pump();
            Require(view.RowsRecorded == recorded + 2, "moving the cursor must redraw only its old and new rows.");
            using var moved = window.CaptureRenderedFrame()!;
            view.Typeface = view.Typeface; Pump();
            using var cursorRebuilt = window.CaptureRenderedFrame()!;
            Require(Pixels(moved).SequenceEqual(Pixels(cursorRebuilt)), "cursor movement left stale pixels.");

            view.Write("\e[?25l\e[2;1H漢é\e[K"u8); Pump();
            recorded = view.RowsRecorded;
            view.Write("\e[2;1H\e[2K"u8); Pump();
            Require(view.RowsRecorded == recorded + 1, "erasing wide/combining text rebuilt unrelated rows.");
            using var erased = window.CaptureRenderedFrame()!;
            view.Typeface = view.Typeface; Pump();
            using var erasedRebuilt = window.CaptureRenderedFrame()!;
            Require(Pixels(erased).SequenceEqual(Pixels(erasedRebuilt)), "wide/combining text left stale pixels.");
        }
        finally { window.Close(); }
    }

    // A drag resizes the control many times; the grid, and so the program's PTY, follows once after it settles.
    private static void CheckResizeSettles()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14, ResizeQuiet = TimeSpan.FromMilliseconds(150) };
        var sizes = new List<TerminalSize>();
        view.GridResized += (_, size) => sizes.Add(size);
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            Require(sizes.Count == 1, $"the first layout did not size the grid at once ({sizes.Count} resizes).");
            var first = sizes[0];
            for (var step = 1; step <= 10; step++) { window.Width = 640 + step * 20; window.Height = 320 + step * 10; Pump(); }
            Require(sizes.Count == 1 && view.Size == first, $"the grid changed during the gesture ({sizes.Count} resizes).");
            Until(() => sizes.Count > 1, "the grid to follow after the quiet period");
            var settled = view.Size;
            Thread.Sleep(300); Pump();
            Require(sizes.Count == 2 && sizes[1] == settled && settled != first, $"expected exactly one final resize, got {sizes.Count - 1}.");
            window.Width = 400; Pump();
            Require(sizes.Count == 2, "a later change applied before the quiet period.");
            Until(() => sizes.Count == 3, "the later change to settle");
        }
        finally { window.Close(); Pump(); }
    }

    private static void CheckOptionComposition(Window window, GhosttySkiaView view, Func<string> sent)
    {
        TerminalKeyboard.OptionAsAlt = false;
        try
        {
            // Option composes: the key press carries no text of its own, the composed text follows through TextInput.
            Press(window, Key.OemMinus, PhysicalKey.Minus, "—", RawInputModifiers.Alt | RawInputModifiers.Shift);
            window.KeyTextInput("—"); Pump();
            Require(sent() == "—", "Option+Shift+- did not type an em dash.");
            Press(window, Key.OemMinus, PhysicalKey.Minus, "–", RawInputModifiers.Alt);
            window.KeyTextInput("–"); Pump();
            Require(sent() == "–", "Option+- did not type an en dash.");
            Press(window, Key.E, PhysicalKey.E, null, RawInputModifiers.Alt);
            Require(sent() == "", "the Option+E dead key sent bytes.");
            window.KeyTextInput("é"); Pump();
            Require(sent() == "é", "the dead key did not compose.");
            Press(window, Key.Back, PhysicalKey.Backspace, null, RawInputModifiers.Alt);
            Require(sent() == "\e\x7f", "Option+Backspace did not delete a word.");
            TerminalKeyboard.OptionAsAlt = true;
            Press(window, Key.B, PhysicalKey.B, "∫", RawInputModifiers.Alt);
            Require(sent() == "\eb", "Option as Alt did not send ESC b.");
        }
        finally { TerminalKeyboard.OptionAsAlt = false; }
    }

    private static void CheckView()
    {
        var input = new List<byte>();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        view.Input += (_, data) => input.AddRange(data.ToArray());
        var sizes = new List<TerminalSize>();
        view.GridResized += (_, size) => sizes.Add(size);
        var bubbled = new List<Key>();
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => bubbled.Add(e.Key));
        window.Show(); Pump(); view.Focus(); Pump();
        string Sent() { var text = Encoding.UTF8.GetString([.. input]); input.Clear(); return text; }
        try
        {
            Require(sizes.Count > 0 && view.Size.Columns > 60 && view.Size.Rows > 10, $"the grid did not fit the control ({view.Size}).");
            view.Write("\e[1;31mred\e[0m plain ╭─╮ 漢字 é 👍🏽\r\n"u8);
            view.Write("\e[48;2;0;0;255m  blue  \e[0m\r\n"u8);
            Pump();
            var screen = view.ReadScreen();
            Require(screen.Contains("red plain ╭─╮ 漢字 é 👍🏽", StringComparison.Ordinal), "the screen text was not kept: " + screen);
            using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Skia terminal did not render."))
            {
                frame.Save(CheckRoot.Artifact("ghostty-skia.png"), PngBitmapEncoderOptions.Default);
                var pixels = Pixels(frame);
                Require(pixels.Any(p => p.R > 0xb0 && p.G < 0x80 && p.B < 0x80), "SGR red text drew no red pixels.");
                Require(pixels.Count(p => p == Color.FromRgb(0, 0, 255)) > 100, "the 24-bit background drew no blue cells.");
                Require(pixels.Distinct().Count() > 8, "the frame is not varied enough to contain text.");
            }

            window.KeyTextInput("ls -l"); Pump();
            Require(Sent() == "ls -l", "typed text did not reach the program.");
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Require(Sent() == "\r", "Return did not send a carriage return.");
            Press(window, Key.C, PhysicalKey.C, "c", RawInputModifiers.Control);
            Require(Sent() == "\u0003", "Control-C did not send ETX.");
            Press(window, Key.Up, PhysicalKey.ArrowUp, null);
            Require(Sent() == "\e[A", "Up did not send the normal cursor sequence.");
            view.Write("\e[?1h"u8);
            Press(window, Key.Up, PhysicalKey.ArrowUp, null);
            Require(Sent() == "\eOA", "Up ignored application cursor mode.");
            TerminalKeyboard.OptionAsAlt = true;
            Press(window, Key.B, PhysicalKey.B, "∫", RawInputModifiers.Alt);
            Require(Sent() == "\eb", "Option did not act as Alt.");
            TerminalKeyboard.OptionAsAlt = false;
            if (OperatingSystem.IsMacOS()) CheckOptionComposition(window, view, Sent);
            Press(window, Key.Tab, PhysicalKey.Tab, "\t");
            Require(Sent() == "\t" && view.IsKeyboardFocusWithin, "Tab moved focus instead of reaching the program.");
            bubbled.Clear();
            var mac = LinkModifier().Raw == RawInputModifiers.Meta;
            // The clipboard shortcuts are Command-C/V on macOS and Control-Shift-C/V elsewhere.
            var clipboardKeys = mac ? RawInputModifiers.Meta : RawInputModifiers.Control | RawInputModifiers.Shift;
            if (mac)
            {
                Press(window, Key.J, PhysicalKey.J, "j", RawInputModifiers.Meta | RawInputModifiers.Shift);
                Require(Sent() == "" && bubbled.Contains(Key.J), "Command shortcuts did not reach the application.");
            }
            view.Write("\e[6n"u8);
            Require(Sent().EndsWith('R'), "the cursor position report was not answered.");

            view.Write("\e[?2004h"u8);
            var set = window.Clipboard!.SetTextAsync("one\ntwo");
            while (!set.IsCompleted) Pump();
            Press(window, Key.V, PhysicalKey.V, "v", clipboardKeys);
            Until(() => input.Count > 0, "bracketed paste");
            var pasted = Sent();
            Require(pasted.StartsWith("\e[200~", StringComparison.Ordinal) && pasted.EndsWith("\e[201~", StringComparison.Ordinal) && pasted.Contains("two"), "paste was not bracketed: " + pasted);

            // Drag across "red" on the first row.
            var cell = view.Bounds.Width / view.Size.Columns;
            window.MouseDown(new Point(view.Padding.Left + cell * 0.2, 12), MouseButton.Left);
            window.MouseMove(new Point(view.Padding.Left + cell * 2.8, 12));
            window.MouseUp(new Point(view.Padding.Left + cell * 2.8, 12), MouseButton.Left); Pump();
            Require(view.SelectedText == "red", $"dragging selected '{view.SelectedText}'.");
            Press(window, Key.C, PhysicalKey.C, "c", clipboardKeys);
            var copied = window.Clipboard!.TryGetTextAsync();
            while (!copied.IsCompleted) Pump();
            Require(copied.Result == "red", "Command-C did not copy the selection.");

            view.Write("\e[?1000h\e[?1006h"u8);
            window.MouseDown(new Point(view.Padding.Left + cell * 4.5, 12), MouseButton.Left);
            window.MouseUp(new Point(view.Padding.Left + cell * 4.5, 12), MouseButton.Left); Pump();
            var mouse = Sent();
            Require(mouse == "\e[<0;5;1M\e[<0;5;1m", "a tracked press and release were not reported in SGR form: " + mouse);
            view.Write("\e[?1000l"u8);

            for (var i = 0; i < 200; i++) view.Write(Encoding.UTF8.GetBytes($"line {i}\r\n"));
            Pump();
            Require(view.IsAtBottom, "new output did not stay at the bottom.");
            window.MouseWheel(new Point(200, 100), new Vector(0, 5)); Pump();
            Require(!view.IsAtBottom, "the wheel did not scroll into history.");
            window.KeyTextInput("x"); Pump();
            Require(view.IsAtBottom && Sent() == "x", "typing did not return to the prompt.");

            var frames = view.Frames;
            view.Colors = TerminalColors.Default with { Background = Color.FromRgb(0x10, 0x80, 0x10) };
            Pump();
            using (var frame = window.CaptureRenderedFrame()!)
                Require(Pixels(frame).Count(p => p == Color.FromRgb(0x10, 0x80, 0x10)) > 1000 && view.Frames > frames, "a color change did not repaint.");

            sizes.Clear();
            window.Width = 400; Pump();
            Until(() => sizes.Count > 0, "the shrunk control to resize the grid");
            Require(sizes.Count == 1 && sizes[0].Columns < 60, "shrinking the control did not resize the grid.");
        }
        finally { window.Close(); }
    }

    // A later Shift-click moves the selection's end there, even while the program tracks the mouse.
    private static void CheckShiftClickExtends()
    {
        var input = new List<byte>();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        view.Input += (_, data) => input.AddRange(data.ToArray());
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            view.Write("alpha bravo charlie\r\ndelta echo foxtrot\e[?1000h\e[?1006h"u8); Pump();
            // Right of a cell's middle, so an end there takes the cell, as Ghostty's selection threshold decides.
            Point At(int column, int row) => view.CellCenter(column, row)!.Value + new Vector((view.CellCenter(1, 0)!.Value.X - view.CellCenter(0, 0)!.Value.X) * .3, 0);
            void Drag(int from, int to, RawInputModifiers modifiers)
            {
                window.MouseDown(view.CellCenter(from, 0)!.Value, MouseButton.Left, modifiers);
                window.MouseMove(At(to, 0), modifiers | RawInputModifiers.LeftMouseButton);
                window.MouseUp(At(to, 0), MouseButton.Left, modifiers); Pump();
            }
            void Click(int column, int row)
            {
                window.MouseDown(At(column, row), MouseButton.Left, RawInputModifiers.Shift);
                window.MouseUp(At(column, row), MouseButton.Left, RawInputModifiers.Shift); Pump();
            }
            Drag(0, 4, RawInputModifiers.Shift);
            var first = view.SelectedText;
            Require(first == "alpha", $"Shift-drag selected '{first}'.");
            // A click within the double-click interval counts toward a double click, so wait past it.
            var after = Awake.Now.AddMilliseconds(600);
            Until(() => Awake.Now > after, "the double-click interval to pass");
            Click(10, 0);
            Require(view.SelectedText == "alpha bravo", $"Shift-click on the same row selected '{view.SelectedText}'.");
            Click(9, 1);
            Require(view.SelectedText.ReplaceLineEndings("\n") == "alpha bravo charlie\ndelta echo", $"Shift-click below selected '{view.SelectedText}'.");
            Require(input.Count == 0, "the Shift-clicks reached the program.");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia Shift-click: it extends the selection to the clicked cell, on its row and across rows, with mouse tracking on");
    }

    // Option (Control and Alt off macOS) drags a block: the same columns of every row it crosses.
    private static void CheckBlockSelection()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            view.Write("ab123cd\r\nef456gh\r\nij789kl"u8); Pump();
            var block = LinkModifier().Raw == RawInputModifiers.Meta ? RawInputModifiers.Alt : RawInputModifiers.Control | RawInputModifiers.Alt;
            var cell = view.CellCenter(1, 0)!.Value.X - view.CellCenter(0, 0)!.Value.X;
            var from = view.CellCenter(2, 0)!.Value - new Vector(cell * .3, 0);
            var to = view.CellCenter(4, 2)!.Value + new Vector(cell * .3, 0);
            window.MouseDown(from, MouseButton.Left, block);
            window.MouseMove(to, block | RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left, block); Pump();
            Require(view.SelectedText.ReplaceLineEndings("\n") == "123\n456\n789", $"the block drag selected '{view.SelectedText}'.");
        }
        finally { window.Close(); Pump(); }
        Console.WriteLine("PASS Skia block selection: the modifier drag selects the same columns of each row");
    }

    // Dragging a selection past the top edge scrolls the history and keeps extending it, until the button is released.
    private static void CheckSelectionAutoscroll()
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        try
        {
            for (var i = 0; i < 200; i++) view.Write(Encoding.UTF8.GetBytes($"line {i}\r\n"));
            Pump();
            Require(view.IsAtBottom, "autoscroll: new output did not stay at the bottom.");
            var rows = view.Size.Rows;
            var row = (view.Bounds.Height - view.Padding.Top - view.Padding.Bottom) / rows;
            var start = new Point(view.Padding.Left + 4, view.Padding.Top + row * (rows - 1) + 2);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(start.X + 20, view.Padding.Top + 2)); Pump();
            Require(view.IsAtBottom, "autoscroll: a drag inside the grid scrolled.");
            var above = new Point(start.X + 20, -row * 3);
            window.MouseMove(above); Pump();
            Until(() => !view.IsAtBottom && view.SelectedText.Split('\n').Length > rows + 2, "a drag above the grid to scroll the history and extend the selection");
            window.MouseUp(above, MouseButton.Left); Pump();
            var selected = view.SelectedText;
            Thread.Sleep(200); Pump();
            Require(view.SelectedText == selected, "autoscroll kept going after the button was released.");
        }
        finally { window.Close(); }
    }

    // What an Android client drives: a finger taps, drags and holds, and Avalonia's input connection replaces what it
    // composes by selecting it, pressing a Delete that has no scan code and typing again.
    private static void CheckTouchAndSoftKeyboard()
    {
        var input = new List<byte>();
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14, InputField = true };
        view.Input += (_, data) => input.AddRange(data.ToArray());
        var window = new Window { Width = 640, Height = 320, Content = view };
        window.Show(); Pump();
        string Sent() { var text = Encoding.UTF8.GetString([.. input]); input.Clear(); return text; }
        void Touch(Point from, Point? to = null, bool held = false)
        {
            var touch = window.TouchBegin(from, RawInputModifiers.None);
            if (held)
            {
                using var wait = new CancellationTokenSource(Application.Current!.PlatformSettings!.HoldWaitDuration + TimeSpan.FromMilliseconds(250));
                Dispatcher.UIThread.MainLoop(wait.Token);
            }
            for (var step = 1; to is { } end && step <= 5; step++) window.TouchMove(touch, from + (end - from) * step / 5, RawInputModifiers.None);
            window.TouchEnd(touch, to ?? from, RawInputModifiers.None); Pump();
        }
        try
        {
            view.Write("alpha beta\r\n"u8); Pump();
            Touch(new Point(300, 100));
            Require(view.IsFocused && view.SelectedText == "" && view.ClipboardMenu is null, "a tap did not just focus the terminal.");
            var request = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            view.RaiseEvent(request);
            var ime = request.Client ?? throw new InvalidOperationException("The terminal offered the soft keyboard no input client.");

            window.KeyTextInput("h"); ime.Selection = new(1, 1);
            ime.Selection = new(0, 1);
            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyTextInput("he"); ime.Selection = new(2, 2);
            Require(Sent() == "h\u007fhe" && ime.SurroundingText == "he", "replacing composed text did not erase and retype it.");
            window.KeyTextInput("\n");
            Require(Sent() == "\r" && ime.SurroundingText == "", "a committed line feed did not send Return and start a new field.");
            Press(window, Key.Back, PhysicalKey.None, null);
            Press(window, Key.Enter, PhysicalKey.None, null);
            Press(window, Key.Up, PhysicalKey.None, null);
            Require(Sent() == "\u007f\r\e[A", "soft keys without scan codes were not encoded.");

            var bar = new TerminalKeyBar(view);
            var up = bar.FindControl<Button>("UpKey")!;
            var ctrl = bar.FindControl<Avalonia.Controls.Primitives.ToggleButton>("CtrlKey")!;
            Require(bar.GetLogicalDescendants().OfType<Button>().Count() == 12 && !up.Focusable && !ctrl.Focusable,
                "the touch key bar did not offer twelve keys that preserve terminal focus.");
            Require(!bar.IsVisible, "the touch key bar showed without an open soft keyboard.");
            bar.KeyboardOpen = true;
            Require(bar.IsVisible == view.IsFocused, "the touch key bar did not follow terminal focus while the keyboard was open.");
            bar.Measure(new Size(2000, 2000));
            Require(bar.DesiredSize.Height <= 36,
                $"the touch key bar is {bar.DesiredSize.Height} tall, more than one compact row.");
            bar.KeyboardOpen = false;
            Require(!bar.IsVisible, "the touch key bar stayed after the soft keyboard closed.");
            up.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ctrl.IsChecked = true;
            ctrl.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            window.KeyTextInput("c");
            Require(ctrl.IsChecked == false && view.IsFocused, "a consumed modifier stayed selected or took terminal focus.");
            window.KeyTextInput("x");
            view.PendingModifiers = KeyModifiers.Alt;
            window.KeyTextInput("b");
            Require(Sent() == "\e[A\u0003x\eb" && view.PendingModifiers == KeyModifiers.None,
                "on-screen keys or one-shot soft-keyboard modifiers were not encoded.");


            var cell = view.Bounds.Width / view.Size.Columns;
            Touch(new Point(view.Padding.Left + cell * 7.5, 12), held: true);
            Require(view.SelectedText == "beta", $"a long press selected '{view.SelectedText}'.");
            Require(view.ClipboardMenu?.IsOpen == true, "lifting a long press did not offer the clipboard.");
            view.ClipboardMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Copy")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            view.ClipboardMenu.Close(); Pump();
            var copied = window.Clipboard!.TryGetTextAsync();
            while (!copied.IsCompleted) Pump();
            Require(copied.Result == "beta", "the long-press menu did not copy the selection.");

            for (var i = 0; i < 200; i++) view.Write(Encoding.UTF8.GetBytes($"line {i}\r\n"));
            Pump();
            Touch(new Point(250, 60), new Point(250, 250));
            Require(!view.IsAtBottom && view.SelectedText == "beta", $"a finger drag did not scroll into history instead of selecting ('{view.SelectedText}').");
        }
        finally { window.Close(); }
    }

    // Skia is the app's only terminal: Settings offers no other, and a profile that stored the Metal one still loads and opens Skia.
    private static void CheckOnlyRenderer(string root)
    {
        var stored = Path.Combine(root, "stored-renderer");
        Directory.CreateDirectory(stored);
        File.WriteAllText(Path.Combine(stored, "profile.json"), """{"Preferences":{"TerminalRenderer":"texture","PreviewTabs":false},"Windows":[{}]}""");
        var profile = new ProfileStore(stored);
        Require(profile.LastError is null && !profile.Data.Preferences.PreviewTabs, "a profile with a stored renderer did not load: " + profile.LastError);
        var directory = Path.Combine(root, "renderer-setting");
        using var app = new E2E.E2eWorkspace(directory, openFiles: false);
        var settings = new SettingsView(app.Window, () => { });
        app.Window.ShowInOverlay(settings);
        settings.ShowSection("Terminal");
        try
        {
            E2E.E2eWorkspace.Settle();
            var texts = settings.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            Require(texts.Contains("Replayed output", StringComparer.OrdinalIgnoreCase), "the Terminal page did not build.");
            Require(!texts.Any(text => text.Contains("renderer", StringComparison.OrdinalIgnoreCase) || text.Contains("Metal", StringComparison.Ordinal)),
                "Settings still offers a terminal renderer: " + string.Join(" | ", texts));
        }
        finally { settings.Close(); }
        var pty = new PtyTerminalService();
        try
        {
            using var backend = TerminalBackends.Ghostty(new LocalTerminalAdapter(pty))(new(root, "only-renderer-" + Guid.NewGuid().ToString("N"), Path.Combine(root, ".clipboard"), "skia-check"));
            Require(backend is SkiaTerminal, "the app's terminal factory did not build a Skia terminal.");
        }
        finally { Task.Run(async () => await pty.DisposeAsync()).GetAwaiter().GetResult(); }
        Console.WriteLine("PASS terminal renderer: Settings offers none, a stored Metal choice loads and the app builds Skia terminals");
    }

    // A real host shell behind the Skia backend: output, input and grid size, then a restart keeps the shell.
    private static void CheckSession(string root)
    {
        var pty = new PtyTerminalService();
        var factory = TerminalBackends.Ghostty(new LocalTerminalAdapter(pty));
        var launch = new TerminalLaunch(root, "skia-" + Guid.NewGuid().ToString("N"), Path.Combine(root, ".clipboard"), "skia-check");
        var terminal = new TerminalView(factory, launch);
        var window = new Window { Width = 700, Height = 360, Content = terminal };
        window.Show(); Pump();
        try
        {
            GhosttySkiaView View() => terminal.Backend!.View.GetVisualDescendants().OfType<GhosttySkiaView>().Single();
            Until(() => terminal.Backend?.Started.IsCompletedSuccessfully == true, "the shell attached");
            var first = terminal.Backend!;
            first.FocusTerminal(); Pump();
            window.KeyTextInput("printf 'SKIA_%s_%s_\\n' $((6*7)) \"$(stty size | tr ' ' x)\"; echo PID_$$"); Pump();
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            var size = View().Size;
            Until(() => View().ReadScreen().Contains($"SKIA_42_{size.Rows}x{size.Columns}_", StringComparison.Ordinal), "shell output at the grid's size");
            var pid = PidOf(View().ReadScreen());

            // The shell's window size carries the grid's pixels, at the start and after a zoom: image programs read it.
            var request = OperatingSystem.IsMacOS() ? "0x40087468" : "0x5413";
            // The resize reaches the host after the zoom settles, so the question repeats until the answers agree.
            void ShellPixels(string tag)
            {
                for (var attempt = 0; ; attempt++)
                {
                    var mark = tag + attempt;
                    window.KeyTextInput($"perl -e 'ioctl(STDIN,{request},$b=pack(q(x8)));@s=unpack(q(S4),$b);print qq({mark}_$s[2]x$s[3]_\\n)'"); Pump();
                    Press(window, Key.Enter, PhysicalKey.Enter, "\r");
                    var pattern = new System.Text.RegularExpressions.Regex($@"{mark}_(\d+)x(\d+)_");
                    Until(() => pattern.IsMatch(View().ReadScreen()), "the shell's window size");
                    var match = pattern.Match(View().ReadScreen());
                    var (width, height) = View().PixelSize;
                    if (match.Groups[1].Value == width.ToString() && match.Groups[2].Value == height.ToString()) return;
                    Require(attempt < 20, $"the shell's window size {match.Value} never matched the view's {width}x{height} pixels.");
                }
            }
            ShellPixels("PXA");
            var unzoomed = View().PixelSize;
            ((SkiaTerminal)first).SetFontSizeOffset(4); Pump();
            Until(() => View().PixelSize != unzoomed, "the zoomed grid");
            ShellPixels("PXB");

            terminal.Restart(); Pump();
            Until(() => terminal.Backend is { } next && next != first && next.Started.IsCompletedSuccessfully, "the restarted renderer attached");
            var second = terminal.Backend!;
            Require(View().ReadScreen().Contains("SKIA_42_", StringComparison.Ordinal), "the restarted view did not replay the screen.");
            second.FocusTerminal(); Pump();
            window.KeyTextInput("echo PID_$$; exit 7"); Pump();
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Until(() => terminal.IsExited, "the shell exit");
            Require(PidOf(View().ReadScreen()) == pid, "restarting the renderer started another shell.");
            Require(second.Exited.Result == 7, "the exit status was lost.");
        }
        finally
        {
            window.Close();
            terminal.Close();
            Task.Run(async () => await pty.DisposeAsync()).GetAwaiter().GetResult();
        }

        static string PidOf(string screen) =>
            screen.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith("PID_", StringComparison.Ordinal) && line.Length > 4 && char.IsDigit(line[4]))
            ?? throw new InvalidOperationException("Skia terminal: no shell PID on screen: " + screen);
    }

    // The Skia view of a terminal another client holds: the holder's grid whatever the pane's size, its live
    // output, and nothing sent back, neither keys nor the reply to a terminal query; Enter on its offer takes over.
    private static void CheckWatching(string root)
    {
        var pty = new PtyTerminalService("/bin/sh");
        var terminals = new LocalTerminalAdapter(pty);
        var id = "skia-watch-" + Guid.NewGuid().ToString("N");
        var holder = Task.Run(async () => await terminals.AttachAsync(new(id, root, "skia-holder", 132, 43))).GetAwaiter().GetResult();
        var held = new StringBuilder();
        _ = Task.Run(async () => { await foreach (var chunk in holder.ReadAsync()) lock (held) held.Append(Encoding.UTF8.GetString(chunk.Span)); });
        void Run(string command) => Task.Run(async () => await holder.WriteAsync(Encoding.UTF8.GetBytes(command + "\r"))).GetAwaiter().GetResult();
        var factory = TerminalBackends.Ghostty(terminals);
        var terminal = new TerminalView(launch =>
        {
            var backend = factory(launch);
            // Reproduce Android's key-bar container before the watch attachment completes.
            var border = (Border)backend.View;
            var surface = border.Child!;
            border.Child = null;
            var panel = new Avalonia.Controls.DockPanel();
            panel.Children.Add(new TerminalKeyBar((GhosttySkiaView)surface));
            panel.Children.Add(surface);
            border.Child = panel;
            return backend;
        },
            new TerminalLaunch(root, id, Path.Combine(root, ".clipboard"), "skia-watcher") { Yield = true });
        var window = new Window { Width = 420, Height = 300, Content = terminal };
        window.Show(); Pump();
        try
        {
            GhosttySkiaView View() => terminal.Backend!.View.GetVisualDescendants().OfType<GhosttySkiaView>().Single();
            Until(() => terminal.IsWatching, "the watching view attached");
            Until(() => View().Size == new TerminalSize(132, 43), "the holder's grid on the watching view");
            var scroller = terminal.GetVisualDescendants().OfType<ScrollViewer>().Single(viewer => viewer.Name == "TerminalWatched");
            Require(View().Bounds.Width > scroller.Viewport.Width && scroller.Extent.Width >= View().Bounds.Width && !View().Focusable && !View().IsHitTestVisible,
                "a watched terminal larger than its pane must keep the holder's grid, scroll, and take no input.");
            Run("printf 'WATCH_%s_\\n' $((6*7)); printf '\\033[6n'");
            Until(() => View().ReadScreen().Contains("WATCH_42_", StringComparison.Ordinal), "live output on the watching view");
            terminal.FocusTerminal(); Pump();
            var offer = terminal.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "TerminalTakeBack");
            Require(offer.IsFocused, "a watched terminal's keyboard focus must be its offer.");
            window.KeyTextInput("echo GHOST_$((40+2))"); Pump();
            Task.Run(async () => await holder.ResizeAsync(100, 20)).GetAwaiter().GetResult();
            Until(() => View().Size == new TerminalSize(100, 20), "the holder's resize on the watching view");
            Run("printf 'AFTER_%s_\\n' \"$(stty size | tr ' ' x)\"");
            Until(() => View().ReadScreen().Contains("AFTER_20x100_", StringComparison.Ordinal), "the holder's size after watching");
            string Held() { lock (held) return held.ToString(); }
            Require(!holder.Detached.IsCompleted && !Held().Contains("GHOST", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(Held(), @"\[\d+;\d+R"),
                "a watching view typed into, resized or answered a query of the terminal it watches: " + Held());

            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Until(() => terminal is { IsWatching: false, Backend: { Watching: false, Started.IsCompletedSuccessfully: true } }, "the take-over");
            Until(() => holder.Detached.IsCompleted, "the previous holder's detach");
            var size = View().Size;
            Require(size != new TerminalSize(100, 20) && View().IsFocused, "after a take-over the view must fit its own pane and take the keyboard.");
            window.KeyTextInput("printf 'TOOK_%s_\\n' \"$(stty size | tr ' ' x)\""); Pump();
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Until(() => View().ReadScreen().Contains($"TOOK_{size.Rows}x{size.Columns}_", StringComparison.Ordinal), "the shell at the new holder's grid");
            Console.WriteLine("PASS Skia watching: a held terminal shows live at its holder's grid in a scrolling pane, follows its resize, sends no keys or query replies, and Enter on the offer takes it over at the pane's size");
        }
        finally
        {
            window.Close();
            terminal.Close();
            Task.Run(async () => { await holder.DisposeAsync(); await pty.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }

    private static List<Color> Pixels(Bitmap frame)
    {
        var size = frame.PixelSize;
        var bytes = new byte[size.Width * size.Height * 4];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { frame.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), bytes.Length, size.Width * 4); }
        finally { pinned.Free(); }
        var bgra = frame.Format == Avalonia.Platform.PixelFormats.Bgra8888;
        var colors = new List<Color>(size.Width * size.Height);
        for (var i = 0; i < bytes.Length; i += 4)
            colors.Add(bgra ? Color.FromRgb(bytes[i + 2], bytes[i + 1], bytes[i]) : Color.FromRgb(bytes[i], bytes[i + 1], bytes[i + 2]));
        return colors;
    }
}