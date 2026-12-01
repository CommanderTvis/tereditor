using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.State;

using static Tereditor.Checks.E2E.ChangesFixture;
using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>tereditor's own checks of the toast queue and of reverting from a diff tab; no upstream scenario is translated here.</summary>
internal static class ChangeActionChecks
{
    internal static void Run(string root)
    {
        Queue();
        UnitText();
        using var git = new IsolatedGit(Path.Combine(root, "git"));
        var previous = Environment.GetEnvironmentVariable("TEREDITOR_TRASH_DIR");
        Environment.SetEnvironmentVariable("TEREDITOR_TRASH_DIR", Path.Combine(root, "trash"));
        try
        {
            ToastCards(Path.Combine(root, "toasts"));
            DialogFailures(Path.Combine(root, "dialogs"));
            ScopeMenu(Path.Combine(root, "scope-menu"));
            Reverts(Path.Combine(root, "reverts"));
        }
        finally { Environment.SetEnvironmentVariable("TEREDITOR_TRASH_DIR", previous); }
    }

    private static void Queue()
    {
        var queue = new ToastQueue();
        var changes = 0;
        queue.Changed += () => changes++;
        var first = queue.Push(ToastVariant.Info, "saved");
        Require(queue.Push(ToastVariant.Info, "saved") == first && queue.Items.Count == 1 && changes == 1,
            "An identical notification must coalesce into the visible one.");
        Require(queue.Push(ToastVariant.Error, "saved") != first && queue.Push(ToastVariant.Info, "saved", "Title") != first &&
            queue.Push(ToastVariant.Info, "saved", duration: TimeSpan.FromSeconds(1)) != first && queue.Items.Count == 4,
            "A different variant, title or duration is a different notification.");
        var undo = new ToastAction("Undo", () => { });
        var receipts = Enumerable.Range(0, 2).Select(_ => queue.Push(ToastVariant.Success, "Reverted a.txt", action: undo)).ToArray();
        Require(receipts[0] != receipts[1], "Actionable toasts must never coalesce: their actions name different inverses.");
        Require(queue.Items.Count == ToastQueue.Capacity && queue.Items.All(item => item.Id != first) && receipts.All(id => queue.Items.Any(item => item.Id == id)),
            "The cap must evict the oldest actionless toast.");
        for (var index = 0; index < 6; index++) queue.Push(ToastVariant.Success, "receipt " + index, action: undo);
        Require(queue.Items.Count == 8 && queue.Items.All(item => item.Action is not null), "The cap must evict only actionless toasts, so receipts stay.");
        var dropped = queue.Push(ToastVariant.Info, "over the cap");
        Require(queue.Items.All(item => item.Id != dropped), "An actionless toast has no room among more receipts than the cap.");
        queue.Dismiss(receipts[0]);
        Require(queue.Items.All(item => item.Id != receipts[0]) && queue.Items.Count == 7, "Dismissal must remove exactly that toast.");
        Require(new Toast(1, ToastVariant.Error, "x").Lifetime is null && new Toast(1, ToastVariant.Info, "x").Lifetime == ToastQueue.DefaultDuration &&
            new Toast(1, ToastVariant.Error, "x", Duration: TimeSpan.FromSeconds(8)).Lifetime == TimeSpan.FromSeconds(8),
            "Errors stay until dismissed unless a toast carries its own duration.");
        Console.WriteLine("PASS toast queue coalesces identical notifications, caps actionless ones at five and keeps receipts");
    }

    private static void UnitText()
    {
        const char n = '\u00A0';
        Require(Units.Seconds(1) == $"1{n}s" && Units.Count(1, "file") == $"1{n}file" && Units.Count(3, "file") == $"3{n}files" && Units.Count(2, "day") == $"2{n}days",
            "A number and its unit or noun are joined by a no-break space, plural from two.");
        Require(Units.Duration(45) == $"45{n}s" && Units.Duration(303) == $"5{n}min 3{n}s" && Units.Duration(300) == $"5{n}min" && Units.Duration(3900) == $"1{n}h 5{n}min" && Units.Duration(7200) == $"2{n}h" && Units.Duration(-4) == $"0{n}s",
            "A duration keeps each number with its unit and breaks only between the pairs.");
        Require(Units.Size(512) == $"512{n}B" && Units.Size(12345) == $"12{n}KB" && Units.Size(1_572_864) == $"1.5{n}MB",
            "A size keeps its number with its unit.");
        Console.WriteLine("PASS unit text joins numbers and units with a no-break space");
    }

    private static Border[] Cards(E2eWorkspace app) =>
        app.Window.GetLogicalDescendants().OfType<Border>().Where(border => border.Name == "Toast").ToArray();

    private static T Part<T>(Control owner, string name) where T : Control =>
        owner.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    private static string[] Messages(E2eWorkspace app) => Cards(app).Select(card => Part<TextBlock>(card, "ToastMessage").Text!).ToArray();

    private static void ToastCards(string directory)
    {
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var toasts = app.Window.Toasts;
        Require(Cards(app).Length == 0, "A window starts without toasts.");
        var invoked = 0;
        toasts.Push(ToastVariant.Error, "The host refused.", "Couldn't revert the file");
        toasts.Push(ToastVariant.Success, "Reverted a.txt", duration: TimeSpan.FromSeconds(30), action: new("Undo", () => invoked++));
        var brief = toasts.Push(ToastVariant.Info, "Brief", duration: TimeSpan.FromMilliseconds(300));
        Until(() => Cards(app).Length == 3);
        var cards = Cards(app);
        Require(Part<TextBlock>(cards[0], "ToastTitle").Text == "Couldn't revert the file" && Messages(app).SequenceEqual(["The host refused.", "Reverted a.txt", "Brief"]),
            "Toasts must stack oldest first with their title and message.");
        Require(cards[0].Bounds.Width == 356 && cards.All(card => card.Bounds.Height > 0), "Toasts take the notification width.");
        Until(() => toasts.Items.All(item => item.Id != brief) && Cards(app).Length == 2);
        Require(ReferenceEquals(Cards(app)[0], cards[0]) && ReferenceEquals(Cards(app)[1], cards[1]), "Another toast ending must not rebuild the remaining cards.");
        app.Click(Part<Button>(cards[1], "ToastAction"));
        Until(() => invoked == 1 && Cards(app).Length == 1);
        app.Click(Part<Button>(cards[0], "ToastDismiss"));
        Until(() => Cards(app).Length == 0 && toasts.Items.Count == 0);
        var first = 0; var second = 0;
        toasts.Push(ToastVariant.Info, "Moved", action: new("Undo", () => first++), secondary: new("Keep", () => second++), duration: TimeSpan.FromSeconds(30));
        Until(() => Cards(app).Length == 1);
        var pair = Cards(app)[0];
        Require(pair.GetLogicalDescendants().OfType<Button>().Count(button => button.Name == "ToastAction" && button.IsVisible) == 1 &&
            Part<Button>(pair, "ToastSecondaryAction").IsVisible, "A two-action toast shows both actions on one row.");
        app.Click(Part<Button>(pair, "ToastSecondaryAction"));
        Until(() => second == 1 && first == 0 && Cards(app).Length == 0);
        for (var index = 0; index < ToastQueue.Capacity + 2; index++) toasts.Push(ToastVariant.Info, $"n{index}", duration: TimeSpan.FromSeconds(30));
        Until(() => Cards(app).Length == ToastQueue.Capacity);
        Require(Messages(app).SequenceEqual(["n2", "n3", "n4", "n5", "n6"]), "Past the cap the oldest actionless toasts leave and the newest stay, oldest first.");
        foreach (var item in toasts.Items.ToArray()) toasts.Dismiss(item.Id);
        Until(() => Cards(app).Length == 0);
        CountdownKeepsUnit(app);
        Console.WriteLine("PASS toasts render stacked cards with their own duration, one or two actions, the cap and dismissal");
    }

    // The tab-close toast ends in "(30 s)". At a width that fits the text up to the number and no further, the number and its unit must still share a line.
    private static void CountdownKeepsUnit(E2eWorkspace app)
    {
        var toasts = app.Window.Toasts;
        toasts.Push(ToastVariant.Success, "Closed \u201CTerminal 2\u201D", duration: TimeSpan.FromSeconds(30), action: new("Undo", () => { }), countdown: true);
        Until(() => Cards(app).Length == 1 && Part<TextBlock>(Cards(app)[0], "ToastMessage").Text!.EndsWith("s)", StringComparison.Ordinal));
        var message = Part<TextBlock>(Cards(app)[0], "ToastMessage");
        var text = message.Text!;
        var number = text.IndexOf('\u00A0', StringComparison.Ordinal);
        Require(number > 0 && !text.Contains(" s)", StringComparison.Ordinal), "The countdown must join its number and unit with a no-break space.");
        TextLayout Layout(string value, double width) => new(value, new Typeface(message.FontFamily, message.FontStyle, message.FontWeight), message.FontSize, null, textWrapping: TextWrapping.Wrap, maxWidth: width);
        var upToNumber = Layout(text[..number], double.PositiveInfinity).WidthIncludingTrailingWhitespace;
        var width = Math.Ceiling(upToNumber) + 2;
        Require(Layout(text, double.PositiveInfinity).WidthIncludingTrailingWhitespace > width + 4, "The probe width must be narrower than the whole message.");
        var broken = Layout(text.Replace('\u00A0', ' '), width);
        Require(broken.TextLines.Any(line => text[Math.Min(line.FirstTextSourceIndex, text.Length)..Math.Min(line.FirstTextSourceIndex + line.Length, text.Length)].TrimEnd().EndsWith(text[..number][^2..], StringComparison.Ordinal)),
            "With an ordinary space the probe width must split the number from its unit; otherwise it measures nothing.");
        message.MaxWidth = width;
        Until(() => message.TextLayout.TextLines.Count > 1 && message.TextLayout.TextLines.Sum(line => line.Length) >= message.Text!.Length);
        foreach (var line in message.TextLayout.TextLines)
        {
            var current = message.Text ?? "";
            var shown = current[Math.Min(line.FirstTextSourceIndex, current.Length)..Math.Min(line.FirstTextSourceIndex + line.Length, current.Length)].Trim();
            Require(!shown.EndsWith(text[..number][^2..], StringComparison.Ordinal) && !shown.StartsWith("s)", StringComparison.Ordinal),
                $"The countdown number and its unit must share a line, got \"{shown}\" of \"{message.Text}\" in {message.TextLayout.TextLines.Count} lines at {width}.");
        }
        foreach (var item in toasts.Items.ToArray()) toasts.Dismiss(item.Id);
        Until(() => Cards(app).Length == 0);
        Console.WriteLine("PASS the tab-close countdown keeps its number and unit on one line at the width that would split them");
    }

    private static void DialogFailures(string directory)
    {
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var project = app.Window.ProjectRoot;
        var missing = Path.Combine(directory, "no-such-folder");
        WorkspaceFixture.AddProject(app, "Open project…", missing);
        var notice = WorkspaceFixture.Dialog(app, "NoticeDialog");
        Require(Part<TextBlock>(notice, "DialogHeading").Text == "Couldn't open project" && Part<TextBlock>(notice, "DialogExplanation").Text is { Length: > 0 } &&
            notice.GetLogicalDescendants().OfType<Button>().Select(button => button.Name).SequenceEqual(["NoticeDismiss"]),
            "A failed open must say so in a notice with one button.");
        Require(!app.Find<TextBlock>("WorkspaceError").IsVisible && Cards(app).Length == 0, "The notice replaces the error line for a failed open.");
        app.Click(Part<Button>(notice, "NoticeDismiss"));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());
        Require(app.Window.ProjectRoot == project, "A failed open must leave the shown project in place.");
        Console.WriteLine("PASS a project that cannot be opened is reported in a single-button notice dialog");
    }

    private static void ScopeMenu(string directory)
    {
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var worktree = WorkspaceFixture.CreateWorkspaceViaDialog(app);
        File.WriteAllText(Path.Combine(worktree, "scoped.txt"), "scoped\n");
        IsolatedGit.Run(worktree, "add", "scoped.txt");
        IsolatedGit.Run(worktree, "commit", "-m", "scope menu commit");
        ShowChanges(app);
        bool Rows() => HasMenuItem(app, "ChangesScope", item => item.Name?.StartsWith("ChangesCommit_", StringComparison.Ordinal) == true);
        UntilRows(app, "scoped.txt");
        Require(!Rows() && HasMenuItem(app, "ChangesScope", item => item.Name == "ChangesCommitsLoading"),
            "Commit rows must not be read before the scope menu opens.");
        var probe = MenuFillProbe.Watch(app.Find<Button>("ChangesScope").ContextMenu!, "Changes scope menu");
        OpenMenu(app, "ChangesScope");
        Until(() => HasMenuItem(app, "ChangesScope", CommitItem("scope menu commit")));
        Until(() => HasMenuItem(app, "ChangesScope", item => Equals(item.Header, "No uncommitted changes") && !item.IsEnabled));
        probe.RequireOpenedFilled();
        CloseMenu(app.Find<Button>("ChangesScope"));
        IsolatedGit.Run(worktree, "branch", "menu-fill-probe");
        probe = MenuFillProbe.Watch(app.Find<Button>("ChangesBranch"), "Changes comparison branch menu");
        OpenMenu(app, "ChangesBranch");
        Until(() => HasMenuItem(app, "ChangesBranch", item => Equals(item.Tag, "menu-fill-probe")) && app.Find<Button>("ChangesBranch").ContextMenu!.IsOpen);
        probe.RequireOpenedFilled();
        CloseMenu(app.Find<Button>("ChangesBranch"));

        File.WriteAllText(Path.Combine(worktree, "dirty.txt"), "dirty\n");
        UntilRows(app, "dirty.txt", "scoped.txt");
        Require(Rows(), "A rebuilt panel keeps the rows the menu last read.");
        probe = MenuFillProbe.Watch(app.Find<Button>("ChangesScope").ContextMenu!, "Changes scope menu");
        OpenMenu(app, "ChangesScope");
        Until(() => HasMenuItem(app, "ChangesScope", item => Equals(item.Header, "Uncommitted") && item.IsEnabled));
        probe.RequireOpenedFilled();
        CloseMenu(app.Find<Button>("ChangesScope"));
        Pick(app, "ChangesScope", CommitItem("scope menu commit"));
        UntilRows(app, "scoped.txt");
        Until(() => Equals(ToolTip.GetTip(app.Find<Button>("ChangesScope")), "scope menu commit") && Rows());
        Console.WriteLine("PASS the scope menu reads its commit rows and the uncommitted probe when it opens");
    }

    private static Button[] BlockReverts(E2eWorkspace app)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return Pane(app)?.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "DiffRevertBlock" && button.IsVisible)
            .OrderBy(button => Canvas.GetTop(button)).ToArray() ?? [];
    }

    private static Button? FileRevert(E2eWorkspace app) =>
        Pane(app)?.GetLogicalDescendants().OfType<Button>().SingleOrDefault(button => button.Name == "DiffRevertFile");

    private static void OpenDiff(E2eWorkspace app, string path)
    {
        ClickRow(app, path, twice: true);
        Until(() => DiffTabs(app).Any(tab => tab.Path == path) && Pane(app) is not null &&
            app.Window.Layout.Selected(app.Center) is { Kind: "diff" } selected && selected.Path == path);
    }

    private static void Undo(E2eWorkspace app, string message)
    {
        Until(() => Messages(app).Contains(message));
        var card = Cards(app).Single(card => Part<TextBlock>(card, "ToastMessage").Text == message);
        Require(((Toast)card.Tag!).Lifetime == app.Window.UndoWindow, "An Undo receipt stays for its own few seconds.");
        app.Click(Part<Button>(card, "ToastAction"));
    }

    private static void Reverts(string directory)
    {
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        // A loaded machine must not let a receipt expire between the revert and the click on its Undo.
        Require(app.Window.UndoWindow == TimeSpan.FromSeconds(8), "An Undo receipt stays for eight seconds.");
        app.Window.UndoWindow = TimeSpan.FromMinutes(2);
        var lines = Enumerable.Range(1, 40).Select(index => "line " + index).ToArray();
        string Write(string name, params (int Line, string Text)[] edits)
        {
            var text = (string[])lines.Clone();
            foreach (var (line, value) in edits) text[line - 1] = value;
            var content = string.Join("\n", text) + "\n";
            File.WriteAllText(Path.Combine(app.Root, name), content);
            return content;
        }
        string Read(string name) => File.ReadAllText(Path.Combine(app.Root, name));
        var committed = Write("blocks.txt");
        IsolatedGit.Run(app.Root, "add", "-A");
        IsolatedGit.Run(app.Root, "commit", "-m", "blocks");
        DefaultWorkspaceE2E.EnterDefaultWorkspace(app);
        var edited = Write("blocks.txt", (5, "first change"), (30, "second change"));
        File.WriteAllText(Path.Combine(app.Root, "new.txt"), "added\n");
        ShowChanges(app);
        UntilRows(app, "blocks.txt", "new.txt");

        OpenDiff(app, "blocks.txt");
        Until(() => FileRevert(app) is not null);
        if (OperatingSystem.IsMacOS())
        {
            Until(() => BlockReverts(app).Length == 2);
            var targets = BlockReverts(app).Select(button => (RevertTarget)button.Tag!).ToArray();
            Require(targets[0] == new RevertTarget(new(5, 1), new(5, 1)) && targets[1] == new RevertTarget(new(30, 1), new(30, 1)),
                "Each change block must carry its own line spans on both sides.");
            app.Click(BlockReverts(app)[0]);
            Until(() => Read("blocks.txt") == Write("expected.tmp", (30, "second change")));
            Until(() => BlockReverts(app).Length == 1 && !DiffText(app).Contains("first change", StringComparison.Ordinal));
            Undo(app, "Reverted hunk in blocks.txt");
            Until(() => Read("blocks.txt") == edited && BlockReverts(app).Length == 2);
            File.Delete(Path.Combine(app.Root, "expected.tmp"));
            Console.WriteLine("PASS a change block reverts alone from its diff and Undo restores it");
        }

        // The file moves after the tab drew it: nothing is reverted and the tab shows the new diff.
        var moved = "";
        app.Host.BeforeRevert = () => moved = Write("blocks.txt", (5, "first change"), (12, "moved under the view"), (30, "second change"));
        app.Click(FileRevert(app)!);
        Until(() => Messages(app).Contains("This file changed since you opened it — review the new diff"));
        app.Host.BeforeRevert = null;
        Require(moved.Length > 0 && Read("blocks.txt") == moved, "A stale view must not revert anything.");
        UntilDiff(app, text => text.Contains("moved under the view", StringComparison.Ordinal));
        Console.WriteLine("PASS a diff that changed since it was drawn reloads with a notice instead of reverting");

        app.Click(FileRevert(app)!);
        Until(() => Read("blocks.txt") == committed);
        Until(() => Pane(app)!.GetLogicalDescendants().OfType<TextBlock>().Any(text => text is { Name: "DiffEmpty", Text: "No differences between the two sides." }) &&
            FileRevert(app) is { IsVisible: false } && DiffTabs(app).Any(tab => tab.Path == "blocks.txt"));
        Undo(app, "Reverted blocks.txt");
        Until(() => Read("blocks.txt") == moved);
        UntilDiff(app, text => text.Contains("moved under the view", StringComparison.Ordinal));
        Require(FileRevert(app) is { IsVisible: true }, "A diff that has changes again offers Revert file again.");
        Console.WriteLine("PASS Revert file restores the original side, the emptied tab says so, and Undo brings the edit back");

        // An out-of-band commit takes the file out of the change set; the open tab announces identical sides.
        IsolatedGit.Run(app.Root, "commit", "-am", "out of band");
        Until(() => Pane(app)!.GetLogicalDescendants().OfType<TextBlock>().Any(text => text is { Name: "DiffEmpty", Text: "No differences between the two sides." }) &&
            FileRevert(app) is { IsVisible: false } && DiffTabs(app).Any(tab => tab.Path == "blocks.txt"));
        IsolatedGit.Run(app.Root, "reset", "HEAD~1");
        UntilDiff(app, text => text.Contains("moved under the view", StringComparison.Ordinal));
        Console.WriteLine("PASS a diff whose file left the change set after an out-of-band commit says its sides are identical");

        OpenDiff(app, "new.txt");
        Until(() => FileRevert(app) is not null);
        Require(BlockReverts(app).Length == 0, "A file that is all added has no block to revert, only the file.");
        app.Click(FileRevert(app)!);
        Until(() => !File.Exists(Path.Combine(app.Root, "new.txt")));
        Undo(app, "Moved new.txt to the trash");
        Until(() => File.Exists(Path.Combine(app.Root, "new.txt")) && Read("new.txt") == "added\n");
        Console.WriteLine("PASS reverting a new file moves it to the trash and Undo puts it back");

        // The index change rebuilds the panel; the menu is opened once the row shows the staged status.
        IsolatedGit.Run(app.Root, "add", "blocks.txt");
        Until(() => Paths(app).Contains("blocks.txt") && ToolTip.GetTip(Row(app, "blocks.txt")) is string tip && tip.EndsWith("[M ]", StringComparison.Ordinal));
        PickScope(app, "Staged");
        UntilRows(app, "blocks.txt");
        OpenDiff(app, "blocks.txt");
        Until(() => DiffTabs(app).Any(tab => tab.Scope == "staged") && Pane(app) is not null);
        Settle();
        Require(FileRevert(app) is null && BlockReverts(app).Length == 0, "A staged diff's modified side is the index, so it offers no revert.");
        Console.WriteLine("PASS a diff whose modified side is not the worktree offers no revert");
    }
}