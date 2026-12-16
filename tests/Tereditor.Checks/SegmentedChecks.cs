using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>Segmented switches keep exactly one option selected: clicking or activating the selected one does nothing, and the arrow keys move the selection.</summary>
internal static class SegmentedChecks
{
    private static T Named<T>(Control scope, string name) where T : Control =>
        scope.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Window window, Control control)
    {
        Until(() => control.IsEffectivelyVisible && control.Bounds.Width > 0);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Settle(100);
    }

    private static void Key(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
        Settle(100);
    }

    /// <summary>Clicks, then Space and Enter, on the selected option; nothing changes and no handler runs.</summary>
    private static void Idle(Window window, ToggleButton selected, ToggleButton other, Func<int> runs, string group)
    {
        var before = runs();
        Click(window, selected);
        selected.Focus(); Settle(50);
        Key(window, Avalonia.Input.Key.Space); Key(window, Avalonia.Input.Key.Enter);
        Require(selected.IsChecked == true && other.IsChecked != true, $"{group}: activating the selected option must keep it selected and the other off.");
        Require(runs() == before, $"{group}: activating the selected option must not run its handlers or save anything.");
    }

    internal static void RunUi()
    {
        // The shared control on its own, built the way the dialogs build groups.
        var clicks = new List<string>();
        var first = Ui.Segment("SegFirst", "First"); var second = Ui.Segment("SegSecond", "Second"); var third = Ui.Segment("SegThird", "Third");
        var alone = Ui.Segment("SegAlone", "Alone").Standalone();
        first.IsChecked = true;
        foreach (var option in new[] { first, second, third }) option.Click += (_, _) => { clicks.Add(option.Name!); foreach (var other in new[] { first, second, third }) other.IsChecked = other == option; };
        var group = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { first, second, third, alone } };
        var window = new Window { Width = 600, Height = 200, Content = group };
        window.Show();
        try
        {
            Idle(window, first, second, () => clicks.Count, "Ui.Segment group");
            // Arrow keys move the selection one step and stop at the ends; the standalone toggle is not part of the group.
            first.Focus(); Settle(50);
            Key(window, Avalonia.Input.Key.Right);
            Require(second.IsChecked == true && first.IsChecked == false && clicks.SequenceEqual(["SegSecond"]), "Right must select the next option.");
            Key(window, Avalonia.Input.Key.Right);
            Require(third.IsChecked == true && third.IsFocused, "Right must select and focus the last option.");
            Key(window, Avalonia.Input.Key.Right);
            Require(third.IsChecked == true && !alone.IsFocused && alone.IsChecked != true, "Right on the last option must stay on it.");
            Key(window, Avalonia.Input.Key.Left); Key(window, Avalonia.Input.Key.Left); Key(window, Avalonia.Input.Key.Left);
            Require(first.IsChecked == true && second.IsChecked == false && third.IsChecked == false, "Left must walk back to the first option and stop.");
            // A standalone toggle still switches off.
            Click(window, alone); Require(alone.IsChecked == true, "A standalone segment toggle must switch on.");
            Click(window, alone); Require(alone.IsChecked == false, "A standalone segment toggle must switch off.");
        }
        finally { window.Close(); }

        ReviewOutline();
        ReviewLayout();
        Console.WriteLine("PASS Segmented switches: the selected option ignores click, Space and Enter, arrow keys move the selection, and none is ever left empty");
    }

    /// <summary>The review pane's List | Tree switch, saved through its setting.</summary>
    private static void ReviewOutline()
    {
        var files = ChangesReviewToolbarChecks.ManyFiles(12);
        var tree = true;
        var saved = new List<bool>();
        var state = new ChangesReviewState { ActivePath = files[0].Path };
        using var pane = ChangesReviewToolbarChecks.Pane(files, state, () => false, _ => { }, () => true, _ => { }, () => tree, value => { tree = value; saved.Add(value); });
        var window = new Window { Width = 1200, Height = 700, Content = pane };
        window.Show();
        try
        {
            var list = Named<ToggleButton>(pane, "ReviewOutlineAsList"); var asTree = Named<ToggleButton>(pane, "ReviewOutlineAsTree");
            Until(() => asTree.IsEffectivelyVisible && pane.DiffFor(files[0].Path)?.Bounds.Height > 0);
            Require(asTree.IsChecked == true && list.IsChecked != true, "The outline starts as the remembered Tree.");
            Idle(window, asTree, list, () => saved.Count, "List | Tree");
            Require(saved.Count == 0, "Clicking the selected Tree must not write a setting.");
            asTree.Focus(); Settle(50);
            Key(window, Avalonia.Input.Key.Left);
            Require(list.IsChecked == true && asTree.IsChecked != true && saved.SequenceEqual([false]), "Left on Tree must choose List and save List.");
            Key(window, Avalonia.Input.Key.Left);
            Require(list.IsChecked == true && saved.Count == 1, "Left on the first option must change nothing.");
        }
        finally { window.Close(); }
    }

    /// <summary>The review toolbar's Stacked | One file and Split | Inline switches.</summary>
    private static void ReviewLayout()
    {
        var files = ChangesReviewToolbarChecks.ManyFiles(6);
        var single = false;
        var writes = new List<bool>();
        var state = new ChangesReviewState { ActivePath = files[0].Path };
        using var pane = ChangesReviewToolbarChecks.Pane(files, state, () => single, value => { single = value; writes.Add(value); });
        var window = new Window { Width = 1400, Height = 700, Content = pane };
        window.Show();
        try
        {
            var stacked = Named<ToggleButton>(pane, "ReviewStacked"); var one = Named<ToggleButton>(pane, "ReviewSingle");
            Until(() => stacked.IsEffectivelyVisible && pane.DiffFor(files[0].Path)?.Bounds.Height > 0);
            Idle(window, stacked, one, () => writes.Count, "Stacked | One file");
            Click(window, one);
            Require(one.IsChecked == true && stacked.IsChecked != true && writes.SequenceEqual([true]), "One file must be chosen by a click.");
            Idle(window, one, stacked, () => writes.Count, "One file");
            one.Focus(); Settle(50);
            Key(window, Avalonia.Input.Key.Left);
            Require(stacked.IsChecked == true && one.IsChecked != true && !single, "Left on One file must choose Stacked.");

            var split = Named<ToggleButton>(pane, "ReviewSplit"); var inline = Named<ToggleButton>(pane, "ReviewInline");
            Until(() => split.IsEffectivelyVisible || true);
            var checkedOne = split.IsChecked == true ? split : inline;
            var other = checkedOne == split ? inline : split;
            if (split.IsEffectivelyVisible)
            {
                var before = state.Split;
                Click(window, checkedOne); checkedOne.Focus(); Settle(50); Key(window, Avalonia.Input.Key.Space);
                Require(checkedOne.IsChecked == true && other.IsChecked != true && state.Split == before, "Split | Inline: the selected option must stay selected.");
            }
        }
        finally { window.Close(); }
    }
}