using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.UI;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>Switching Stacked, One file, Split and Inline reuses the review's controls and loaded diffs.</summary>
internal static class ChangesReviewModeChecks
{
    private const int FileCount = 120;
    private const string BigPath = "pnpm-lock.yaml";
    private const int BigLines = 1267;

    internal static void Run()
    {
        var files = Enumerable.Range(0, FileCount).Select(index => new GitChange($"src/file{index:000}.txt", "M", " ", null, 2, 1))
            .Prepend(new GitChange(BigPath, "A", " ", null, BigLines, 0)).ToArray();
        string Diff(string path) => path == BigPath
            ? $"--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{BigLines} @@\n" + string.Concat(Enumerable.Range(1, BigLines).Select(line => $"+entry {line}\n"))
            : $"--- a/{path}\n+++ b/{path}\n@@ -1,2 +1,2 @@\n context\n-before {path}\n+after {path}\n+extra\n";
        var state = new ChangesReviewState { ActivePath = files[1].Path };
        var single = false;
        var loads = 0; var bigLoads = 0;
        using var pane = new ChangesReviewPane("Changes", state, false,
            _ => Task.FromResult(new GitSnapshot(true, "main", files, [], [])),
            (file, natural, _, _) =>
            {
                loads++;
                if (file.Path == BigPath) bigLoads++;
                return Task.FromResult(new DiffView(Diff(file.Path), file.Path, 800, naturalHeight: natural, embedded: true));
            },
            _ => { }, () => { }, () => { }, () => true, () => single, value => single = value);
        var window = new Window { Width = 1500, Height = 700, Content = pane };
        window.Show();
        try
        {
            T Part<T>(string name) where T : Control => pane.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            void Click(string name)
            {
                var button = Part<Button>(name);
                Until(() => button.Bounds.Width > 0 && button.IsEffectivelyVisible);
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
                Settle();
            }
            var names = new[] { "ReviewStacked", "ReviewSingle", "ReviewSplit", "ReviewInline", "ReviewPrevious", "ReviewNext", "ReviewCollapse", "ReviewExpand" };
            var toolbar = names.ToDictionary(name => name, name => Part<Button>(name));
            var scroller = Part<ScrollViewer>("ReviewScroll");
            void SameChrome(string when)
            {
                Require(ReferenceEquals(scroller, Part<ScrollViewer>("ReviewScroll")), when + ": the scroll viewer must be the same instance.");
                foreach (var (name, button) in toolbar)
                    Require(ReferenceEquals(button, Part<Button>(name)), when + $": the {name} button must be the same instance.");
            }

            // Stacked: scroll far into the list, so the shown file is deep in it.
            Until(() => scroller.Extent.Height > 20000 && pane.DiffFor(files[1].Path) is { Bounds.Height: > 0 });
            scroller.Offset = new Vector(0, 12000);
            Until(() => state.ActivePath != files[1].Path && pane.DiffFor(state.ActivePath!) is { Bounds.Height: > 0 });
            Settle();
            var active = state.ActivePath!;
            var view = pane.DiffFor(active)!;
            state.Viewed.Add(active);
            var stackedOffset = scroller.Offset.Y;
            var builds = pane.BuildCount; var cards = pane.CardCount; var measures = ChangesReviewPane.FrameMeasures; var renders = view.RenderCount;
            var loadsBefore = loads;

            Click("ReviewSingle");
            Require(pane.BuildCount == builds, "Switching to One file must not rebuild the section list.");
            SameChrome("One file");
            Require(state.ActivePath == active && state.Viewed.Contains(active), "One file must keep the current file and its Viewed state.");
            Require(ReferenceEquals(view, pane.DiffFor(active)) && !view.IsDisposed, "One file must keep the shown file's diff view.");
            Require(view.RenderCount - renders <= 1, "One file may draw the shown diff once, not rebuild it.");
            Require(ChangesReviewPane.FrameMeasures - measures <= 8, $"One file must not lay out every file ({ChangesReviewPane.FrameMeasures - measures} frame measures).");
            Require(pane.CardCount - cards <= 1, "One file must reuse card chrome.");
            Require(loads == loadsBefore, "One file must not read the shown diff again.");
            Require(pane.GetLogicalDescendants().OfType<Border>().Count(border => border.Name == "ReviewSection") == 1, "One file attaches only the shown file.");
            if (Tereditor.Scintilla.ScintillaEditor.IsSupported)
                Require(pane.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>().Count() <= 2, "One file must hold only the shown file's editors.");

            // Split and Inline reuse the same view.
            foreach (var (name, split) in new[] { ("ReviewInline", false), ("ReviewSplit", true), ("ReviewInline", false), ("ReviewSplit", true) })
            {
                renders = view.RenderCount; measures = ChangesReviewPane.FrameMeasures;
                Click(name);
                Require(state.Split == split && ReferenceEquals(view, pane.DiffFor(active)), $"{name} must reuse the diff view.");
                Require(view.RenderCount - renders <= 1, $"{name} must draw the diff once.");
                Require(ChangesReviewPane.FrameMeasures - measures <= 8, $"{name} must not lay out every file.");
                SameChrome(name);
                Require(pane.BuildCount == builds, name + " must not rebuild the section list.");
            }

            // A large new file keeps its view across the mode switches too.
            pane.Reveal(BigPath, focusHeader: false);
            Until(() => pane.DiffFor(BigPath) is { Bounds.Height: > 0 });
            var big = pane.DiffFor(BigPath)!;
            if (Tereditor.Scintilla.ScintillaEditor.IsSupported)
                Until(() => big.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>().Any(editor => editor.Text.Contains("entry " + BigLines, StringComparison.Ordinal)));
            Settle();
            var bigRenders = big.RenderCount; builds = pane.BuildCount; var bigLoadsBefore = bigLoads;
            Click("ReviewStacked");
            Require(pane.BuildCount == builds && ReferenceEquals(big, pane.DiffFor(BigPath)) && !big.IsDisposed, "Stacked must keep the large file's view.");
            Require(big.RenderCount - bigRenders <= 1, "Stacked may draw the large diff once.");
            Click("ReviewSingle");
            Require(pane.BuildCount == builds && ReferenceEquals(big, pane.DiffFor(BigPath)) && big.RenderCount - bigRenders <= 2, "One file must keep the large file's view.");
            Require(bigLoads == bigLoadsBefore, "The large file must not be read again.");

            // Back to the file where the list was scrolled: One file, Stacked.
            pane.Reveal(active, focusHeader: false);
            Until(() => pane.DiffFor(active) is { Bounds.Height: > 0 });
            Click("ReviewStacked");
            Until(() => pane.DiffFor(active) is { Bounds.Height: > 0 });
            Require(state.ActivePath == active && state.Viewed.Contains(active), "Stacked must keep the current file and Viewed state.");
            Require(pane.BuildCount == builds, "Stacked must not rebuild the section list.");
            SameChrome("Stacked");

            // A plain round trip returns to the same scroll offset with the same view.
            scroller.Offset = new Vector(0, stackedOffset);
            // A press on the toolbar ends the earlier reveal, so the current file follows the scroll position again.
            Click("ReviewStacked");
            scroller.Offset = new Vector(0, stackedOffset + 3);
            Until(() => state.ActivePath is not null && pane.DiffFor(state.ActivePath) is { Bounds.Height: > 0 });
            Settle();
            active = state.ActivePath!; view = pane.DiffFor(active)!;
            var offset = scroller.Offset.Y; renders = view.RenderCount; measures = ChangesReviewPane.FrameMeasures; builds = pane.BuildCount;
            Click("ReviewSingle");
            Require(ChangesReviewPane.FrameMeasures - measures <= 8, "One file must not lay out every file.");
            Click("ReviewStacked");
            Until(() => pane.DiffFor(active) is { Bounds.Height: > 0 });
            Require(Math.Abs(scroller.Offset.Y - offset) < 2, $"Stacked must return to the scroll offset ({scroller.Offset.Y} instead of {offset}).");
            Require(state.ActivePath == active, $"A round trip must keep the current file ({state.ActivePath} instead of {active}).");
            Require(ReferenceEquals(view, pane.DiffFor(active)), "A round trip must keep the current diff view.");
            Require(view.RenderCount - renders <= 2, $"A round trip draws the view at most twice ({view.RenderCount - renders}).");
            Require(pane.BuildCount == builds, "A round trip must not rebuild the section list.");
            SameChrome("round trip");
            Console.WriteLine("PASS review mode switches: reused controls, diff views and toolbar, kept file, offset and Viewed state, no layout of every file");
        }
        finally { window.Close(); }
    }
}