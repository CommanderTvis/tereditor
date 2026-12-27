using System.Text;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Scintilla;
using Tereditor.UI;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// A diff whose halves would be too narrow shows inline while Split stays chosen: standalone diffs and the changes review,
/// the hysteresis band, the reader's place, Keep and Revert in both layouts, and renders of both.
/// </summary>
internal static partial class DiffWidthChecks
{
    private static string Diff(int hunks)
    {
        var text = new StringBuilder("--- a/code.cs\n+++ b/code.cs\n");
        for (var hunk = 0; hunk < hunks; hunk++)
        {
            var start = 1 + hunk * 40;
            text.Append($"@@ -{start},3 +{start},3 @@\n context line {start}\n-old line {start + 1} keeps a long tail of text that a narrow half would cut\n")
                .Append($"+new line {start + 1} keeps a long tail of text that a narrow half would cut, now longer\n context line {start + 2}\n");
        }
        return text.ToString();
    }

    private static ScintillaEditor[] Editors(Control view) => [.. view.GetVisualDescendants().OfType<ScintillaEditor>().Where(editor => editor.Name?.StartsWith("Diff", StringComparison.Ordinal) == true)];

    private static string Layout(Control view) => Editors(view).Length switch { 2 => "split", 1 => "inline", var count => "?" + count };

    private static int? TopNumber(ScintillaEditor editor)
    {
        var lines = editor.Text.Split('\n');
        for (var row = editor.DocumentPosition.Line; row < lines.Length; row++)
            if (Regex.Match(lines[row], @"line (\d+)") is { Success: true } match) return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    internal static void Run()
    {
        if (!ScintillaEditor.IsSupported) { Console.WriteLine("SKIP diff width: no native editor"); return; }
        Standalone();
        Hysteresis();
        Place();
        Actions();
        Headers();
        ReviewPane();
    }

    private static ToggleButton Split(DiffView view) => view.GetLogicalDescendants().OfType<ToggleButton>().Single(button => button.Name == "DiffSplit");

    private static void Standalone()
    {
        using var view = new DiffView(Diff(12), "code.cs", double.PositiveInfinity);
        var window = new Window { Width = 1600, Height = 500, Content = view };
        window.Show(); Settle();
        try
        {
            Require(Layout(view) == "split" && !view.InlineForWidth, "A wide pane shows the diff side by side.");
            window.Width = 560; Settle();
            Require(Layout(view) == "inline" && view.InlineForWidth, "A narrow pane shows the diff inline.");
            Require(Split(view).IsChecked == true && Split(view).IsVisible, "Split stays chosen and offered while the diff is inline.");
            Require(ToolTip.GetTip(Split(view)) as string == "Too narrow for side by side" && Split(view).Opacity < 1, "The Split toggle says why it shows inline.");
            window.Width = 1600; Settle();
            Require(Layout(view) == "split" && ToolTip.GetTip(Split(view)) as string == "Side-by-side diff" && Split(view).Opacity == 1, "Widening brings side by side and the plain tooltip back.");
            // An explicit Inline choice is not overridden by a wide pane.
            Split(view).IsChecked = false; Split(view).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle();
            window.Width = 560; Settle(); window.Width = 1600; Settle();
            Require(Layout(view) == "inline" && Split(view).IsChecked == false, "A reader who chose Inline stays inline at any width.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS diff width: narrow inline, wide split, Split stays chosen with a tooltip, Inline stays inline");
    }

    private static void Hysteresis()
    {
        using var view = new DiffView(Diff(12), "code.cs", double.PositiveInfinity);
        var window = new Window { Width = 1700, Height = 500, Content = view };
        window.Show(); Settle();
        try
        {
            var changes = 0;
            view.WidthLayoutChanged += () => changes++;
            var down = new List<(double Width, string Layout)>(); var up = new List<(double Width, string Layout)>();
            for (var width = 1700.0; width >= 420; width -= 10) { window.Width = width; Settle(30); down.Add((width, Layout(view))); }
            for (var width = 420.0; width <= 1700; width += 10) { window.Width = width; Settle(30); up.Add((width, Layout(view))); }
            var flipDown = down.First(point => point.Layout == "inline").Width;
            var flipUp = up.First(point => point.Layout == "split").Width;
            Require(down.SkipWhile(point => point.Layout == "split").All(point => point.Layout == "inline") &&
                up.SkipWhile(point => point.Layout == "inline").All(point => point.Layout == "split"), "A sweep flips the layout once in each direction.");
            Require(changes == 2, $"A full sweep down and up changes the layout twice, not {changes} times.");
            Require(flipUp - flipDown >= 80, $"The pane must grow by a band before side by side returns (inline at {flipDown}, split again at {flipUp}).");
            var below = view.VisibleSplitColumns(flipDown); var above = view.VisibleSplitColumns(flipUp);
            Require(below < DiffView.InlineBelowColumns && above >= DiffView.SplitAgainColumns, $"The flips happen at the thresholds ({below:0.0} and {above:0.0} columns).");
            // Jitter inside the band changes nothing, whichever side it came from.
            var middle = (flipDown + flipUp) / 2;
            foreach (var from in new[] { 1700.0, 420 })
            {
                window.Width = from; Settle();
                window.Width = middle; Settle();
                var layout = Layout(view); changes = 0;
                for (var step = 0; step < 24; step++) { window.Width = middle + (step % 2 == 0 ? 6 : -6); Settle(20); }
                Require(changes == 0 && Layout(view) == layout, "Jitter inside the band must not flip the layout.");
                Require(layout == (from > middle ? "split" : "inline"), "Inside the band the layout stays as it was.");
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS diff width: one flip per direction, a band between them, no change from jitter inside it");
    }

    private static void Place()
    {
        using var view = new DiffView(Diff(12), "code.cs", double.PositiveInfinity);
        var window = new Window { Width = 560, Height = 300, Content = view };
        window.Show(); Settle();
        try
        {
            Require(Layout(view) == "inline", "The place check starts inline.");
            foreach (var row in new[] { 14, 31, 47 })
            {
                window.Width = 560; Settle();
                Editors(view).Single().ScrollToDocumentPosition(row, 0); Settle();
                var before = TopNumber(Editors(view).Single());
                Require(before is not null, "The inline editor shows a numbered line at its top.");
                window.Width = 1700; Settle();
                Require(Layout(view) == "split", "Widening shows two halves.");
                var split = Editors(view);
                Require(TopNumber(split[0]) == before && split[0].DocumentPosition.Line > 0, $"Side by side keeps line {before} at the top (saw {TopNumber(split[0])}).");
                window.Width = 560; Settle();
                Require(TopNumber(Editors(view).Single()) is { } back && Math.Abs(back - before!.Value) <= 1, $"Going back to inline keeps line {before} at the top.");
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS diff width: the line at the top stays put when the layout changes either way");
    }

    private static void Actions()
    {
        var reverted = new List<RevertTarget>(); var kept = new HashSet<string>(); var keys = new List<string>();
        var triage = new DiffTriage(key => kept.Contains(key), (key, value, all) => { if (value) kept.Add(key); else kept.Remove(key); keys = [.. all]; }, all => keys = [.. all]);
        using var view = new DiffView(Diff(3), "code.cs", double.PositiveInfinity, revert: target => { reverted.Add(target); return Task.CompletedTask; }, triage: triage);
        var window = new Window { Width = 1700, Height = 500, Content = view };
        window.Show(); Settle();
        try
        {
            var seen = new List<(string Layout, RevertTarget Target, string Key)>();
            foreach (var width in new[] { 1700.0, 560, 1700 })
            {
                window.Width = width; Settle();
                var layout = Layout(view);
                var keep = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "DiffKeepBlock" && button.IsEffectivelyVisible);
                var revert = view.GetVisualDescendants().OfType<Button>().First(button => button.Name == "DiffRevertBlock" && button.IsEffectivelyVisible);
                foreach (var editor in Editors(view))
                    foreach (var button in new[] { keep, revert })
                        Require(button.TranslatePoint(default, view)!.Value.X >= editor.TranslatePoint(new Point(editor.Bounds.Width, 0), view)!.Value.X &&
                            button.TranslatePoint(new Point(button.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width, $"{button.Name} sits beside the code, not over it, in the {layout} layout.");
                var before = kept.Count; var count = reverted.Count;
                keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle(50);
                Require(kept.Count == before + 1 && keep.Content as string == "Kept", $"Keep works in the {layout} layout.");
                keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle(50);
                Require(kept.Count == before, $"Keep toggles back in the {layout} layout.");
                revert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Until(() => reverted.Count == count + 1);
                seen.Add((layout, reverted[^1], (string)keep.Tag!));
            }
            Require(seen.Select(item => item.Layout).SequenceEqual(["split", "inline", "split"]), "The actions ran in split, inline and split.");
            Require(seen.All(item => item.Target == seen[0].Target && item.Key == seen[0].Key), "Revert and Keep name the same change in both layouts.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS diff width: Keep and Revert work and name the same change in split and inline");
    }

    /// <summary>A review's card names its file, so the patch's own header lines show only for a patch without a hunk, which has nothing else to show.</summary>
    private static void Headers()
    {
        const string header = "diff --git a/code.cs b/code.cs\nindex 1111111..2222222 100644\n";
        const string mode = "diff --git a/code.cs b/code.cs\nold mode 100644\nnew mode 100755\n";
        foreach (var (diff, shown) in new[] { (header + Diff(2), false), (mode, true) })
        {
            using var pane = Pane(diff, new ChangesReviewState { ActivePath = "code.cs" });
            var window = new Window { Width = 1200, Height = 500, Content = pane };
            window.Show();
            try
            {
                Until(() => pane.DiffFor("code.cs") is { Bounds.Height: > 0 }); Settle();
                var texts = pane.GetVisualDescendants().Select(part => part switch { TextBlock text => text.Text, ScintillaEditor editor => editor.Text, _ => null }).OfType<string>().ToArray();
                Require(texts.Any(text => text.Contains("diff --git", StringComparison.Ordinal) || text.Contains("new mode", StringComparison.Ordinal)) == shown,
                    shown ? "A mode change must still say what changed." : "A review card must not show the patch's header lines.");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS diff width: review cards leave out the patch's header lines");
    }

    private static ChangesReviewPane Pane(string diff, ChangesReviewState state, bool mutable = false)
    {
        var single = false;
        var files = new[] { new GitChange("code.cs", "M", " ", null, 1, 1) };
        return new ChangesReviewPane("Changes", state, mutable,
            _ => Task.FromResult(new GitSnapshot(true, "main", files, [], [])),
            (file, natural, _, _) => Task.FromResult(new DiffView(diff, file.Path, 800, naturalHeight: natural, embedded: true)),
            _ => { }, () => { }, () => { }, () => true, () => single, value => single = value);
    }

    private static int? AnchorHunk(ChangesReviewPane pane, ScrollViewer scroll, out double top)
    {
        top = 0;
        foreach (var host in pane.DiffFor("code.cs")!.AnchorCandidates)
            if (host.TranslatePoint(default, scroll) is { } point && point.Y <= 0 && point.Y + host.Bounds.Height > 0) { top = point.Y; return (int?)host.Tag; }
        return null;
    }

    private static void ReviewPane()
    {
        var state = new ChangesReviewState { ActivePath = "code.cs" };
        using var pane = Pane(Diff(60), state);
        var window = new Window { Width = 1700, Height = 520, Content = pane };
        window.Show();
        try
        {
            Until(() => pane.DiffFor("code.cs") is { } view && view.HunkRealization.Slots == 60);
            var scroll = pane.GetLogicalDescendants().OfType<ScrollViewer>().Single(item => item.Name == "ReviewScroll");
            Settle();
            Require(!pane.ShowsInlineForWidth, "A wide review draws side by side.");
            scroll.Offset = new Vector(0, 2600); Settle();
            var hunk = AnchorHunk(pane, scroll, out var offset);
            Require(hunk is > 5, "The review has a hunk at the top of its viewport.");
            window.Width = 560; Settle();
            Require(pane.ShowsInlineForWidth && pane.DiffFor("code.cs")!.GetLogicalDescendants().OfType<ScintillaEditor>().All(editor => editor.Name == "DiffInlineText"), "A narrow review draws every hunk inline.");
            var split = pane.GetLogicalDescendants().OfType<ToggleButton>().Single(button => button.Name == "ReviewSplit");
            Require(split.IsChecked == true && ToolTip.GetTip(split) as string == "Too narrow for side by side", "The review's Split stays selected and says why.");
            Require(AnchorHunk(pane, scroll, out var narrow) == hunk && Math.Abs(narrow - offset) < 3, $"The review keeps hunk {hunk} at its top when it goes inline.");
            window.Width = 1700; Settle();
            Require(!pane.ShowsInlineForWidth && AnchorHunk(pane, scroll, out var wide) == hunk && Math.Abs(wide - offset) < 3, $"The review keeps hunk {hunk} at its top when side by side returns.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS diff width: the review follows the width, keeps Split selected and keeps its hunk in place");
    }

    /// <summary>Standalone diff and review, wide and narrow, in both themes, saved as RENDER paths (kept with TEREDITOR_CHECKS_KEEP=1).</summary>
    internal static void Renders(string label)
    {
        if (!ScintillaEditor.IsSupported) return;
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Themes.Resolve(theme));
                foreach (var (width, name) in new[] { (1500, "wide"), (560, "narrow") })
                {
                    using var view = new DiffView(Diff(4), "code.cs", double.PositiveInfinity);
                    using var pane = Pane(Diff(4), new ChangesReviewState { ActivePath = "code.cs" });
                    foreach (var (kind, content) in new (string, Control)[] { ("diff", view), ("review", pane) })
                    {
                        var window = new Window { Width = width, Height = 420, Content = content, Background = Ui.Surface };
                        window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                        window.Show();
                        try
                        {
                            Settle(500);
                            using var frame = window.CaptureRenderedFrame();
                            var path = CheckRoot.Artifact("diff-width", $"{label}-{kind}-{name}-{theme}.png");
                            frame?.Save(path, PngBitmapEncoderOptions.Default);
                            Console.WriteLine("RENDER " + path);
                        }
                        finally { window.Close(); window.Content = null; }
                    }
                }
            }
        }
        finally { Ui.Apply(original); }
    }
}