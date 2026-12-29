using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Core;
using Tereditor.UI;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class GitUiChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump(Func<bool> done)
    {
        var deadline = Awake.Now.AddSeconds(15);
        while (!done() && Awake.Now < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
        Dispatcher.UIThread.RunJobs(); Require(done(), "Git UI operation timed out.");
    }

    private static IEnumerable<Button> Buttons(Window window) => window.GetLogicalDescendants().OfType<Button>();
    private static IEnumerable<MenuItem> MenuItems(IEnumerable<object?> items) => items.OfType<MenuItem>().SelectMany(item => new[] { item }.Concat(MenuItems(item.Items)));
    private static MenuItem Action(Button button, string name) => MenuItems(button.ContextMenu!.Items).Single(item => Equals(item.Tag, name) || item.Tag is null && Equals(item.Header, name));
    private static void Invoke(MenuItem item)
    {
        Require(item.IsEnabled, "Git menu action is disabled.");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Button button)
    {
        // A dialog's card is shown in its owner's overlay, so the window to press in is the one that holds the button.
        Pump(() => TopLevel.GetTopLevel(button) is Window);
        window = (Window)TopLevel.GetTopLevel(button)!;
        button.BringIntoView();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Opens the changed-file list as a user does: the Files tab, then its Changed switch. A new window starts in All.</summary>
    private static void ShowChanges(WorkbenchWindow window)
    {
        ToggleButton? Toggle(string name) => window.GetLogicalDescendants().OfType<ToggleButton>().FirstOrDefault(button => button.Name == name && button.IsEffectivelyVisible);
        Pump(() => window.WorkspaceMounted && Toggle("Tab_files") is not null);
        if (Toggle("Tab_files")!.IsChecked != true) Click(window, Toggle("Tab_files")!);
        Pump(() => Toggle("FilesModeChanged") is not null);
        Click(window, Toggle("FilesModeChanged")!);
        Pump(() => window.FilesShowChanged && Buttons(window).Any(button => button.Name == "ChangesBranch"));
    }

    internal static void Run(string root)
    {
        E2E.GitCloneFixture.Clone(root);
        E2E.GitCloneFixture.AddNestedBranches(root, "HEAD^");
        E2E.IsolatedGit.Run(root, "worktree", "add", "-b", "tereditor-fork", root + "-fork", "HEAD^");
        File.WriteAllText(Path.Combine(root, E2E.GitCloneFixture.UnusualFile), "Untracked content\n");
        var profile = DockFrames.Profile(root + "-ui-profile");
        var state = profile.OpenState();
        var window = new WorkbenchWindow(new ProjectServices(root, state), root, profile, E2E.E2eTerminals.Plain, state: state);
        window.Show();
        ShowChanges(window);
        Button Change() => Buttons(window).Single(button => ToolTip.GetTip(button) is string tip &&
            tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal) &&
            button.ContextMenu?.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Stage file")) == true);
        var changeButton = Change();
        var changeRow = (Grid)changeButton.Content!;
        var pathLabel = (Grid)changeRow.Children[0];
        var basename = pathLabel.Children.OfType<TextBlock>().Single(text => text.Classes.Contains("change-path-base"));
        var originalName = basename.Text;
        basename.Text = new string('W', 100) + ".cs";
        changeButton.Content = null;
        var rowWindow = new Window { Content = changeRow, Width = 180, Height = 80 };
        rowWindow.Show();
        foreach (var width in new[] { 180d, 320d, 140d })
        {
            rowWindow.Width = width;
            Dispatcher.UIThread.RunJobs();
            rowWindow.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var counts = changeRow.Children[1];
            Require(pathLabel.Bounds.Right + 8 <= counts.Bounds.Left + 0.1,
                "Long change labels must reserve the gap before line counts.");
            Require(basename.Bounds.Right <= pathLabel.Bounds.Width + 0.1,
                $"Long change basenames must truncate inside the path column: row {width}, path {pathLabel.Bounds}, basename {basename.Bounds}, max {basename.MaxWidth}.");
        }
        rowWindow.Content = null;
        rowWindow.Close();
        changeButton.Content = changeRow;
        basename.Text = originalName;
        window.UpdateLayout();
        Button Named(string name) => Buttons(window).Single(button => button.Name == name);
        // The scope menu reads its commit rows on a click and opens once it has them.
        void ReadCommits()
        {
            var scope = Named("ChangesScope");
            Click(window, scope);
            Pump(() => scope.ContextMenu!.IsOpen && Named("ChangesScope").ContextMenu!.Items.OfType<MenuItem>().Any(item => item.Name?.StartsWith("ChangesCommit_", StringComparison.Ordinal) == true));
            scope.ContextMenu!.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Require(Named("ChangesBranch").ContextMenu!.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Local") && item.Items.Count > 0),
            "Comparison branches must be grouped under Local.");
        var localGroup = Action(Named("ChangesBranch"), "Local");
        var feature = localGroup.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "feature"));
        var folder = feature.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "tree"));
        Require(folder.Items.OfType<MenuItem>().Single().Tag is "feature/tree/local",
            "Local branch paths must form nested folders and retain their full reference.");
        var remoteGroup = Action(Named("ChangesBranch"), "Remote");
        var owner = remoteGroup.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "tree/remote"));
        Require(MenuItems(owner.Items).Any(item => item.Tag is "tree/remote/feature/tree/local") &&
            !MenuItems(remoteGroup.Items).Any(item => item.Tag is string reference && reference.EndsWith("/HEAD", StringComparison.Ordinal)),
            "Remote branch folders must preserve configured remote ownership and omit HEAD aliases.");
        Click(window, Named("ChangesTree"));
        Require(window.GetLogicalDescendants().OfType<TreeView>().Any(tree => tree.GetLogicalAncestors().OfType<Grid>().Any(grid => grid.Name == "ChangesPanel")),
            "Changes Tree control did not switch the view.");
        Click(window, Named("ChangesList"));
        Require(!window.GetLogicalDescendants().OfType<TreeView>().Any(tree => tree.GetLogicalAncestors().OfType<Grid>().Any(grid => grid.Name == "ChangesPanel")),
            "Changes List control did not restore the flat view.");
        Require(Named("ChangesScope").Bounds.Height == 24 && Named("ChangesList").Bounds.Height == 20,
            "Changes toolbar does not match the compact reference geometry.");
        Invoke(Action(Named("ChangesScope"), "Staged"));
        Pump(() => Action(Named("ChangesScope"), "Staged").IsChecked);
        Require(!Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)),
            "Staged scope displayed an untracked file.");
        Invoke(Action(Named("ChangesScope"), "All changes"));
        Pump(() => Action(Named("ChangesScope"), "All changes").IsChecked &&
            Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)));
        Invoke(Action(Change(), "Stage file"));
        Pump(() => Action(Change(), "Unstage file").IsEnabled);
        File.WriteAllText(Path.Combine(root, "space ü\tfile.txt"), "Untracked content\nPending second line\n");
        Invoke(Action(Named("ChangesScope"), "Staged"));
        Pump(() => Action(Named("ChangesScope"), "Staged").IsChecked &&
            Change().GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "+1"));
        Invoke(Action(Named("ChangesScope"), "Uncommitted"));
        Pump(() => Action(Named("ChangesScope"), "Uncommitted").IsChecked &&
            Change().GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "+2"));
        Invoke(Action(Change(), "Open as tab"));
        Pump(() => window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Any(tab => tab.Kind == "diff" && tab.Scope == "uncommitted"));
        Require(window.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>().Any(editor =>
            editor.Text.Contains("Untracked content", StringComparison.Ordinal)),
            "Uncommitted scope did not include the staged-only file and its diff.");
        Invoke(Action(Named("ChangesScope"), "All changes"));
        Pump(() => Action(Named("ChangesScope"), "All changes").IsChecked);
        Invoke(Action(Change(), "Open as tab"));
        Pump(() => window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Any(tab => tab.Kind == "diff" && tab.Scope == "all"));
        Require(window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Count(tab => tab.Kind == "diff") == 2,
            "All changes and Uncommitted reused the same diff tab.");
        File.WriteAllText(Path.Combine(root, "space ü\tfile.txt"), "Untracked content\n");
        Invoke(Action(Named("ChangesScope"), "Staged"));
        Pump(() => Action(Named("ChangesScope"), "Staged").IsChecked);
        Invoke(Action(Change(), "Unstage file"));
        Pump(() => !Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)));
        Require(Action(Named("ChangesScope"), "Staged").IsChecked, "Unstaging reset the selected scope.");
        Invoke(Action(Named("ChangesScope"), "All changes"));
        Pump(() => Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)));
        Pump(() => !Action(Change(), "Unstage file").IsEnabled);

        Invoke(Action(Named("ChangesBranch"), "tree/remote/feature/tree/local"));
        Pump(() => Action(Named("ChangesBranch"), "tree/remote/feature/tree/local").IsChecked);
        Invoke(Action(Named("ChangesBranch"), "feature/tree/local"));
        Pump(() => Action(Named("ChangesBranch"), "feature/tree/local").IsChecked);
        Require(!Action(Named("ChangesBranch"), "tree/remote/feature/tree/local").IsChecked,
            "Identical local and remote leaf names must select independent full references.");
        Invoke(Action(Named("ChangesBranch"), "tereditor-fork"));
        Pump(() => Action(Named("ChangesBranch"), "tereditor-fork").IsChecked);
        ReadCommits();
        MenuItem Commit() => Named("ChangesScope").ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Name?.StartsWith("ChangesCommit_", StringComparison.Ordinal) == true);
        var commitId = Commit().Name!["ChangesCommit_".Length..];
        var subject = ToolTip.GetTip(Commit());
        Invoke(Commit());
        Pump(() => Commit().IsChecked && Equals(ToolTip.GetTip(Named("ChangesScope")), subject));
        Require(Named("ChangesScope").GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text is { } label && commitId.StartsWith(label, StringComparison.Ordinal) && label.Length >= 7),
            "Commit scope header must show a short SHA and retain its subject tooltip.");
        Require(!Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)),
            "Commit selection displayed an untracked working file.");
        var committedRow = Buttons(window).First(button => button.ContextMenu?.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Stage file")) == true);
        Require(!Action(committedRow, "Stage file").IsEnabled && !Action(committedRow, "Unstage file").IsEnabled,
            "A committed diff row must not mutate working files.");
        Click(window, committedRow);
        Pump(() => window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Any(tab => tab.Scope == "commit" && tab.Comparison == commitId));
        Invoke(Action(Named("ChangesScope"), "Uncommitted"));
        Pump(() => Action(Named("ChangesScope"), "Uncommitted").IsChecked && Buttons(window).Any(button => ToolTip.GetTip(button) is string tip && tip.StartsWith("space ü\tfile.txt", StringComparison.Ordinal)));
        Require(Action(Named("ChangesBranch"), "tereditor-fork").IsChecked, "Changing scope discarded the independent comparison target.");
        Require(Action(Change(), "Stage file").IsEnabled, "A retained target disabled staging in Uncommitted scope.");
        Invoke(Commit());
        Pump(() => Commit().IsChecked);

        Click(window, Named("AddWorkspace"));
        Pump(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Any(item => Equals(item.Tag, "NewWorkspaceDialog")));
        var prompt = Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Single(item => Equals(item.Tag, "NewWorkspaceDialog"));
        Click(prompt, Buttons(prompt).Single(button => button.IsDefault));
        Pump(() => window.WorkspaceRoot != root && window.WorkspaceMounted);
        var worktree = window.WorkspaceRoot;
        Require(Path.GetDirectoryName(Path.GetDirectoryName(worktree)) == Path.Combine(window.Workbench.Profile.DirectoryPath, "worktrees"),
            "A new workspace must be created under the host's worktrees directory.");
        IEnumerable<Button> Rows(string path) => Buttons(window).Where(button => button.Name == "WorkspaceSelect" && Equals(button.Tag, path));
        Pump(() => window.WorkspaceRoot == worktree && window.WorkspaceMounted && Rows(root).Any());
        var main = Rows(root).Single();
        Pump(() => Action(Named("ChangesScope"), "All changes").IsChecked);
        Require(!Named("ChangesScope").ContextMenu!.Items.OfType<MenuItem>().Any(item => item.Name?.StartsWith("ChangesCommit_", StringComparison.Ordinal) == true),
            "A new workspace inherited the previous workspace's commit selection or catalog.");
        Require(!main.ContextMenu!.Items.OfType<MenuItem>().Any(item => item.Name == "WorkspaceRemove"), "Main worktree removal was offered.");
        Click(window, main); Pump(() => window.WorkspaceRoot == root && window.WorkspaceMounted && Rows(worktree).Any());
        // Opening the menu puts the measured size into this item's text, so it is found by name.
        MenuItem Remove() => Rows(worktree).Single().ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Name == "WorkspaceRemove");
        Window[] Confirmations() => [.. Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Where(item => item.Title == "Remove worktree?")];
        Pump(() => Named("ChangesScope").ContextMenu!.Items.OfType<MenuItem>().Any(item =>
            item.Name == "ChangesCommit_" + commitId && item.IsChecked));
        Require(Action(Named("ChangesBranch"), "tereditor-fork").IsChecked, "Returning to a workspace lost its target and commit selection.");
        Invoke(Remove());
        Pump(() => Confirmations().Length == 1);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Pump(() => Confirmations().Length == 0);
        Require(Directory.Exists(worktree), "Canceling removal deleted the worktree.");
        Invoke(Remove());
        Pump(() => Confirmations().Length == 1);
        Click(window, Buttons(Confirmations()[0]).Single(button => button.Content is TextBlock { Text: "Remove worktree" }));
        Pump(() => !Directory.Exists(worktree) && !Rows(worktree).Any());
        window.Close();
        var saved = new ProfileStore(root + "-ui-profile");
        Require(saved.Data.GitSelections[root].Target == "tereditor-fork" && saved.Data.GitSelections[root].Commit?.Sha == commitId,
            "The profile did not persist the independent target and commit.");
        state = saved.OpenState();
        window = new WorkbenchWindow(new ProjectServices(root, state), root, saved, E2E.E2eTerminals.Plain, state: state);
        window.Show();
        ShowChanges(window);
        Pump(() => Named("ChangesScope").ContextMenu!.Items.OfType<MenuItem>().Any(item => item.Name == "ChangesCommit_" + commitId));
        Require(Commit().IsChecked && Equals(ToolTip.GetTip(Named("ChangesScope")), subject) &&
            Action(Named("ChangesBranch"), "tereditor-fork").IsChecked,
            "A reopened window lost the persisted target, commit catalog or selected commit.");
        Invoke(Action(Named("ChangesScope"), "Uncommitted"));
        Pump(() => Action(Named("ChangesScope"), "Uncommitted").IsChecked);
        window.Close();
        saved = new ProfileStore(root + "-ui-profile");
        Require(saved.Data.GitSelections[root].Scope == "Uncommitted" && saved.Data.GitSelections[root].Commit is null &&
            saved.Data.GitSelections[root].Target == "tereditor-fork",
            "A changed pending scope did not persist independently of its target.");
        Console.WriteLine("PASS Git query restoration across fresh windows with commit catalogs and independent pending scope");
        Console.WriteLine("PASS Git UI stage/unstage, diff, create/switch worktree, cancel/confirm removal and main-worktree protection");
    }
}