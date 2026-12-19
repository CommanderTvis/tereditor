using System.Text;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;

using Ghostty.Avalonia;

using Tereditor.Host.Core;

namespace Tereditor.Checks;

// File paths that wrap across rows are one link: the Skia view joins the rows by their wrap flags, the host scanner
// resolves the joined line, and a click on any row opens the whole path. Runs wherever libghostty-vt is built.
internal static class TerminalWrappedLinkChecks
{
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException("Terminal wrapped links: " + message); }

    private static void Pump()
    { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }

    private static void Until(Func<bool> condition, Func<string> describe)
    {
        var deadline = Awake.Now.AddSeconds(20);
        while (!condition())
        {
            if (Awake.Now > deadline) throw new InvalidOperationException("Terminal wrapped links timed out: " + describe());
            Pump();
            Thread.Sleep(5);
        }
    }

    internal static void Run(string root)
    {
        var directory = Path.Combine(root, "wrapped-links");
        var folder = Path.Combine(directory, "ecoscan.nmmRiefU");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "idle390.png");
        File.WriteAllText(file, "png");
        try { RunView(file, folder); }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine("PASS terminal wrapped file links: every wrap position, wide characters, parentheses, punctuation, width changes and clicks");
    }

    // The resolver the product wires, minus the transport: the host scanner on the joined text.
    private static Func<string, CancellationToken, Task<IReadOnlyList<TerminalLink>>> Resolver(string directory) => (text, token) =>
    {
        IReadOnlyList<TerminalLink> links = [.. TerminalFileLinks.Find(text, directory, directory, token)
            .Select(link => new TerminalLink(link.Start, link.Length, link.Path, link.Line, link.Column, link.IsDirectory))];
        return Task.FromResult(links);
    };

    private static void RunView(string file, string folder)
    {
        using var view = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14 };
        var opened = new List<TerminalLink>();
        view.ResolveHighlightedLinks = Resolver(folder);
        view.ResolveFileLinks = view.ResolveHighlightedLinks;
        view.OpenFileLink = link => { opened.Add(link); return Task.CompletedTask; };
        var window = new Window { Width = 280, Height = 200, Content = view };
        window.Show(); Pump();
        try
        {
            Until(() => view.Frames > 0, () => "the first frame");
            // Every column the path can wrap at, with plain, wide-character and punctuated surroundings.
            var forms = new (string Before, string After)[] { ("", ""), ("(", ")"), ("", "."), ("see ", ","), ("", ":12:3"), ("[", "]:"), ("界 ", ""), ("界界 (", ").") };
            foreach (var width in new[] { 280, 232 })
            {
                window.Width = width; Pump(); Pump();
                var columns = view.Size.Columns;
                Require(columns > 8 && columns < file.Length, $"the grid ({columns} columns) must wrap the {file.Length}-character path.");
                foreach (var (before, after) in forms)
                    for (var pad = 0; pad < columns; pad++)
                        Check(view, window, opened, file, new string('x', pad) + " " + before + file + after, $"{columns} columns, pad {pad}, '{before}…{after}'");
            }
            // A program that wraps its own output ends a row in the middle of the path with no wrap flag: each row's piece is the link.
            window.Width = 280; Pump(); Pump();
            foreach (var cut in new[] { file.LastIndexOf('/') + 1, file.LastIndexOf('/') - 4, file.Length - 3 })
                foreach (var indent in new[] { "", "  " })
                {
                    Clear(view);
                    view.Write(Encoding.UTF8.GetBytes("\e[?25l\e[2;1Hread " + file[..cut] + "\r\n" + indent + file[cut..] + "\r\ndone"));
                    var where = $"hard wrap at {cut}, indent '{indent}'";
                    Until(() => view.LinkCells.Count == file.Length && view.HighlightedLinks.Count == 2 && view.HighlightedLinks.All(item => item.Link.Path == file && !item.Link.IsDirectory),
                        () => "both pieces underlined (" + where + "): " + Describe(view));
                    var last = view.LinkCells[^1];
                    var point = view.CellCenter(last % view.Size.Columns, last / view.Size.Columns)!.Value;
                    opened.Clear();
                    window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
                    Until(() => opened.Count == 1, () => "the click on the second piece (" + where + ", " + opened.Count + " opens, cell " + last + " of " + string.Join(",", view.LinkCells) + ")");
                    Require(opened[0].Path == file && !opened[0].IsDirectory, $"the click opened {opened[0].Path} ({where}).");
                }
            // A width change reflows output that is already on screen; its path stays one link.
            window.Width = 280; Pump(); Pump();
            view.Write(Encoding.UTF8.GetBytes("\e[H\e[2J\e[?25l" + new string('y', 7) + " " + file + " done"));
            Until(() => Joined(view, file), () => "the path before a width change: " + Describe(view));
            foreach (var width in new[] { 200, 340, 240, 520, 280 })
            {
                window.Width = width; Pump(); Pump();
                Until(() => Joined(view, file) && Covered(view, file), () => $"the path after resizing to {width}: " + Describe(view));
            }
        }
        finally { window.Close(); Pump(); }
    }

    private static void Check(GhosttySkiaView view, Window window, List<TerminalLink> opened, string file, string text, string where)
    {
        Clear(view);
        view.Write(Encoding.UTF8.GetBytes("\e[?25l" + text));
        Pump();
        Until(() => Joined(view, file) && Covered(view, file), () => "the whole path underlined (" + where + "): " + Describe(view));
        // A plain click on the last cell of the link opens the file, wherever the rows broke.
        var last = view.LinkCells[^1];
        var columns = view.Size.Columns;
        var point = view.CellCenter(last % columns, last / columns)!.Value;
        opened.Clear();
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Until(() => opened.Count == 1, () => "the click opening the file (" + where + ")");
        Require(opened[0].Path == file && !opened[0].IsDirectory, $"the click opened {opened[0].Path} ({where}).");
    }

    // The last output's underlines are gone before the next output is written, so none of them can pass for its own.
    private static void Clear(GhosttySkiaView view)
    {
        view.Write("\e[H\e[2J"u8);
        Until(() => view.LinkCells.Count == 0, () => "the screen cleared of underlines: " + Describe(view));
    }

    private static bool Joined(GhosttySkiaView view, string file) => view.HighlightedLinks.Any(item => item.Visible.StartsWith(file, StringComparison.Ordinal) && item.Link.Path == file);

    // The underlined cells are exactly the link's cells: no gap at a row end, nothing extra.
    private static bool Covered(GhosttySkiaView view, string file) =>
        view.HighlightedLinks.Where(item => item.Link.Path == file).Select(item => item.Visible.Length).DefaultIfEmpty(-1).First() == view.LinkCells.Count;

    private static string Describe(GhosttySkiaView view) =>
        "links [" + string.Join(" | ", view.HighlightedLinks.Select(item => item.Visible + (item.Link.IsDirectory ? " (folder)" : ""))) + "], cells " + view.LinkCells.Count + ", screen: " + view.ReadScreen();
}
