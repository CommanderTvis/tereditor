using System.Diagnostics;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;

using static Tereditor.Checks.E2E.ChangesFixture;
using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

/// <summary>
/// Upstream's live-refresh cases. WebSocket fsChanged frames become the window's coalesced watcher
/// refreshes, and the host health probe becomes a direct host call timed during the storm.
/// </summary>
internal static class LiveRefreshE2E
{
    private static int runs;

    internal static void Run(string root)
    {
        // The gate runs this class from several cases in one process; a project folder of an earlier run keeps its tabs and Git state, which a new run would meet.
        root = Path.Combine(root, "refresh-run-" + Interlocked.Increment(ref runs));
        if (Source is not { } source)
        {
            Console.WriteLine("SKIP upstream live refresh: set TEREDITOR_TEST_GIT_SOURCE.");
            return;
        }
        Panels(root, source);
        Storm(root, source);
        if (OperatingSystem.IsMacOS()) Editors(root, source);
    }

    private static bool HasFile(E2eWorkspace app, string path) =>
        app.Find<DrawnTree>("FilesTree").Rows.Any(item => item.Tag is ProjectFile file && file.Path == path);

    private static string PreviewText(E2eWorkspace app) => string.Concat(app.Window.GetLogicalDescendants().OfType<MarkdownPreview>()
        .Where(preview => preview.IsEffectivelyVisible && preview.Name == "MarkdownPreview")
        .SelectMany(preview => preview.GetLogicalDescendants().OfType<SelectableTextBlock>())
        .SelectMany(block => block.Inlines?.OfType<Run>() ?? []).Select(run => run.Text));

    private static void Panels(string root, string source)
    {
        var (app, worktree) = OpenSample(root, "live-panels", source);
        using var _ = app;
        Directory.CreateDirectory(Path.Combine(worktree, "module-live"));
        File.WriteAllText(Path.Combine(worktree, "module-live", "SPEC.md"), "# Live Module\n\nWritten on disk mid-session by the e2e suite.\n");

        app.ShowTool("files");
        Until(() => HasFile(app, "README.md"));
        File.WriteAllText(Path.Combine(worktree, "fresh-file.txt"), "hello\n");
        Until(() => HasFile(app, "fresh-file.txt"));
        File.Delete(Path.Combine(worktree, "fresh-file.txt"));
        Until(() => !HasFile(app, "fresh-file.txt"));

        ShowChanges(app);
        Until(() => Paths(app).Contains("module-live/SPEC.md"));
        Require(!Paths(app).Contains("README.md"), "A clean README must not be listed.");
        File.WriteAllText(Path.Combine(worktree, "README.md"), "# sample-project\n\nedited live by e2e\n");
        Until(() => RenderedDiffE2E.Modified(app, "README.md"));
        ClickRow(app, "README.md", twice: true);
        UntilDiff(app, text => text.Contains("edited live by e2e", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(worktree, "README.md"), "# sample-project\n\nedited twice by e2e\n");
        UntilDiff(app, text => text.Contains("edited twice by e2e", StringComparison.Ordinal));

        PickScope(app, "Staged");
        Until(() => !Paths(app).Contains("README.md"));
        Settle(500);
        Git(worktree, "add", "README.md");
        Until(() => Paths(app).Contains("README.md"));
        Git(worktree, "reset", "HEAD", "--", "README.md");
        Until(() => !Paths(app).Contains("README.md"));
        PickScope(app, "All changes");

        app.ShowTool("files");
        app.Click(app.FileRow("README.md"), twice: true);
        Until(() => PreviewText(app).Contains("edited twice by e2e", StringComparison.Ordinal));
        ShowChanges(app);
        Settle(500);
        var heldRead = app.Host.Hold("README.md");
        try
        {
            File.WriteAllText(Path.Combine(worktree, "README.md"), "# sample-project\n\nlive tab reload\n");
            File.WriteAllText(Path.Combine(worktree, "agent-created.txt"), "agent change\n");
            Until(() => Paths(app).Contains("agent-created.txt"));
            Require(!PreviewText(app).Contains("live tab reload", StringComparison.Ordinal),
                "Git must refresh while an open document read is still held.");
        }
        finally { heldRead.TrySetResult(); }
        Until(() => PreviewText(app).Contains("live tab reload", StringComparison.Ordinal) && !PreviewText(app).Contains("edited twice by e2e", StringComparison.Ordinal));
        app.Click(app.Find<Button>("MarkdownSourceMode"));
        var documentView = app.Find<Button>("MarkdownSourceMode");
        var sourceView = app.Find<Control>("MarkdownSource");
        var replacement = Path.Combine(worktree, "README.md.tmp");
        File.WriteAllText(replacement, "# atomically replaced by agent\n");
        File.Move(replacement, Path.Combine(worktree, "README.md"), true);
        Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(view => view.Name == "MarkdownSource" &&
            view.IsEffectivelyVisible && MarkdownSourceText(view).Contains("atomically replaced by agent", StringComparison.Ordinal)));
        if (OperatingSystem.IsMacOS())
            Require(ReferenceEquals(sourceView, app.Find<Control>("MarkdownSource")), "Reload must retain the Scintilla source editor.");
        Require(ReferenceEquals(documentView, app.Find<Button>("MarkdownSourceMode")), "Reload must preserve the Markdown mode controls.");
        app.Click(app.Find<Button>("MarkdownPreviewMode"));
        Until(() => PreviewText(app).Contains("atomically replaced by agent", StringComparison.Ordinal));
        Console.WriteLine("PASS upstream live-refresh.spec.ts: worktree changes on disk appear live in Specs, Files, Changes, and an open file tab");
    }

    private static void Storm(string root, string source)
    {
        var (app, worktree) = OpenSample(root, "live-storm", source);
        using var _ = app;
        app.ShowTool("files");
        Until(() => HasFile(app, "README.md"));
        Settle(1200);
        var before = app.Window.WatchRefreshes;
        Directory.CreateDirectory(Path.Combine(worktree, "storm"));
        var probe = TimeSpan.MinValue;
        for (var burst = 0; burst < 20; burst++)
        {
            for (var index = 0; index < 10; index++)
                File.WriteAllText(Path.Combine(worktree, "storm", $"f-{burst}-{index}.txt"), $"{burst}:{index}\n");
            if (burst == 10)
            {
                var timer = Stopwatch.StartNew();
                // The worktree's own session: the app's first host serves the project's Default checkout, where no storm folder exists.
                var listing = app.Window.Host.ListFilesAsync("storm").AsTask();
                Until(() => listing.IsCompleted);
                Require(listing.Result.Count > 0, "The host must answer during the storm.");
                probe = timer.Elapsed;
            }
            Settle(150);
        }
        File.WriteAllText(Path.Combine(worktree, "storm-done.txt"), "done\n");
        Until(() => HasFile(app, "storm-done.txt"));
        Settle(1500);
        app.ExpandFolder("storm");
        Until(() => HasFile(app, "storm/f-19-9.txt"));
        var refreshes = app.Window.WatchRefreshes - before;
        Require(refreshes is >= 2 and <= 8, $"A write storm must coalesce into 2–8 refreshes, not {refreshes}.");
        Require(probe >= TimeSpan.Zero && probe < TimeSpan.FromSeconds(1), $"The host took {probe.TotalMilliseconds:F0} ms to answer during the storm.");
        Console.WriteLine($"PASS upstream live-refresh.spec.ts: churn canary: a write storm coalesces to a few frames and the host stays responsive ({refreshes} refreshes, host {probe.TotalMilliseconds:F0} ms)");
    }

    private static void Editors(string root, string source)
    {
        var (app, worktree) = OpenSample(root, "live-editor", source);
        using var _ = app;
        var path = Path.Combine(worktree, "live.txt");
        File.WriteAllText(path, "first version\n");
        app.ShowTool("files");
        Until(() => HasFile(app, "live.txt"));
        app.Click(app.FileRow("live.txt"), twice: true);
        Until(() => app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Any(editor => editor.IsEffectivelyVisible && editor.Text.Contains("first version", StringComparison.Ordinal)));
        var editor = app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Single(item => item.IsEffectivelyVisible);
        File.WriteAllText(path, "second version\n");
        Until(() => editor.Text == "second version\n");
        Require(!editor.IsModified && app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Contains(editor),
            "A clean editor must reload in place without becoming modified.");

        editor.Focus();
        app.Window.KeyTextInput("typed ");
        Dispatcher.UIThread.RunJobs();
        Require(editor.IsModified && editor.Text.Contains("typed", StringComparison.Ordinal), "Typing must modify the editor.");
        var edited = editor.Text;
        var reloads = app.Window.WatchRefreshes;
        File.WriteAllText(path, "external version\n");
        Until(() => app.Window.WatchRefreshes > reloads);
        Settle(500);
        Require(editor.Text == edited && editor.IsModified, "An editor with unsaved edits must keep them when the file changes on disk.");
        Require(app.Window.GetLogicalDescendants().OfType<Border>().Any(border => border.Name == "FileChangedOnDisk" && border.IsVisible),
            "A dirty editor whose file changed on disk must say so before Save is pressed.");
        editor.Focus();
        app.Window.KeyPress(Key.S, Command, PhysicalKey.S, "s");
        app.Window.KeyRelease(Key.S, Command, PhysicalKey.S, "s");
        Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Any(dialog => dialog.Tag as string == "SaveConflictDialog" && dialog.IsVisible));
        var conflict = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Single(dialog => dialog.Tag as string == "SaveConflictDialog");
        Dispatcher.UIThread.RunJobs();
        var card = conflict.Surface!.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "DialogCard");
        var actions = card.GetLogicalDescendants().OfType<Button>().Where(button => button.IsVisible).ToArray();
        Require(actions.Length == 4 && actions.All(button => button.TranslatePoint(default, card)!.Value.X >= card.Padding.Left &&
            button.TranslatePoint(new Point(button.Bounds.Width, 0), card)!.Value.X <= card.Bounds.Width - card.Padding.Right),
            "Every button of the conflict dialog keeps the card's inset: " + string.Join(", ", actions.Select(button => $"{button.Name} {button.TranslatePoint(default, card)}+{button.Bounds.Width}")) + $" in {card.Bounds.Width}.");
        conflict.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: "Cancel" })
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Until(() => !conflict.IsShown());
        Require(editor.IsModified && File.ReadAllText(path) == "external version\n", "Saving over an external change must ask what to do and keep both versions until it is answered.");
        Console.WriteLine("PASS live refresh reloads a clean Scintilla tab and keeps unsaved edits for the save conflict");
        Discard(app, "file:live.txt");
    }

    private static void Discard(E2eWorkspace app, string tab)
    {
        app.Window.Layout.Close(app.Center, tab);
        Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Any());
        var dialog = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Single();
        dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: "Don't Save" })
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Until(() => app.Tabs.All(item => item.Id != tab));
    }
}