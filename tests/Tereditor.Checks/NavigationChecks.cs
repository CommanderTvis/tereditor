using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.UI;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class NavigationChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump(Func<bool> done)
    {
        var deadline = Awake.Now.AddSeconds(15);
        while (!done() && Awake.Now < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
        Dispatcher.UIThread.RunJobs(); Require(done(), "Delayed navigation timed out.");
    }

    private static void Await(Task task) { Pump(() => task.IsCompleted); task.GetAwaiter().GetResult(); }

    internal static void Run(string root)
    {
        File.WriteAllText(Path.Combine(root, "navigation.txt"), "Deferred navigation");
        var host = new DelayedHost(new ProjectServices(root));
        var window = new WorkbenchWindow(host, root, new ProfileStore(Path.Combine(root, ".navigation-profile")), E2E.E2eTerminals.Plain);
        window.Show(); Pump(() => window.WorkspaceMounted);
        var primary = window.Layout.State.Center.Leaves().Single();
        Await(window.OpenDocumentAsync("README.md", true));

        var gate = host.Hold("hello.txt");
        var pending = window.OpenDocumentAsync("hello.txt", true);
        window.Layout.Select(primary, "markdown:README.md");
        gate.SetResult(); Await(pending);
        Require(window.Layout.Selected(primary)?.Path == "README.md" && window.Layout.Tabs(primary).Count == 1,
            "Reselecting an active tab failed to defeat a deferred open.");

        window.Layout.Focus(primary); gate = host.Hold("hello.txt");
        pending = window.OpenDocumentAsync("hello.txt", true);
        window.Layout.Close(primary, "file:hello.txt"); gate.SetResult(); Await(pending);
        Require(window.Layout.Tabs(primary).All(tab => tab.Path != "hello.txt"), "Deferred open resurrected a closed tab.");

        gate = host.Hold("hello.txt"); pending = window.OpenDocumentAsync("hello.txt", true);
        Await(window.OpenDocumentAsync("SPEC.md", true)); gate.SetResult(); Await(pending);
        Require(window.Layout.Selected(primary)?.Path == "SPEC.md", "Older navigation overrode a newer open.");
        for (var index = 0; index < 9; index++)
        {
            var path = $"overflow/{index}/same.md";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllText(Path.Combine(root, path), "# Overflow " + index);
            Await(window.OpenDocumentAsync(path, true));
        }
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Require(!window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "TabOverflow_" + primary).IsVisible,
            "Projects document lists must not offer the retired horizontal overflow search.");
        window.Layout.Select(primary, "markdown:overflow/3/same.md");
        window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Tab_markdown_overflow_3_same.md").Focus();
        window.KeyPress(Key.W, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.W, null);
        Dispatcher.UIThread.RunJobs();
        Require(window.Layout.Tabs(primary).All(tab => tab.Path != "overflow/3/same.md"), "Ctrl+W did not close the selected tab.");
        var selectedId = window.Layout.Selected(primary)!.Id;
        var position = window.Layout.Tabs(primary).ToList().FindIndex(tab => tab.Id == selectedId);
        window.KeyPress(Key.Left, RawInputModifiers.Alt | RawInputModifiers.Shift, PhysicalKey.ArrowLeft, null);
        Dispatcher.UIThread.RunJobs();
        Require(window.Layout.Tabs(primary).ToList().FindIndex(tab => tab.Id == selectedId) == position - 1,
            "Keyboard reorder did not move the selected tab left.");
        var selectedButton = window.GetLogicalDescendants().OfType<Button>().Single(button =>
            button.Name == "Tab_" + selectedId.Replace(':', '_').Replace('/', '_'));
        var close = selectedButton.GetLogicalAncestors().OfType<Grid>().First(grid => grid.Name?.StartsWith("DockTab_", StringComparison.Ordinal) == true)
            .GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "CloseTab");
        var point = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point); window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Require(window.Layout.Tabs(primary).All(tab => tab.Id != selectedId), "Inline close did not remove the selected tab.");
        CheckTerminalOverflow(window);
        window.Close();
        Console.WriteLine("PASS delayed navigation: reselect, independent panes, close, removed group and newer open");
    }

    private static void CheckTerminalOverflow(WorkbenchWindow window)
    {
        var anchor = window.Layout.State.Groups.First(group => group.Region == "right").Id;
        Require(window.Layout.NewGroup(anchor, "after"), "The overflow fixture needs a separate right terminal pane.");
        var terminals = window.Layout.State.Groups.Single(group => group.Region == "right" && group.Tools.Count == 0).Id;
        Require(window.Layout.Group(terminals).Region == "right" && window.Layout.Group(terminals).Tools.Count == 0,
            "The overflow fixture must not mix terminal tabs with tools.");
        for (var index = 0; index < 8; index++) window.Layout.NewTerminal(terminals);
        var selected = window.Layout.Tabs(terminals)[2];
        window.Layout.Select(terminals, selected.Id);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        var overflow = window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "TabOverflow_" + terminals);
        Require(overflow.IsVisible, "Clipped tab strip did not reveal overflow search.");
        var point = overflow.TranslatePoint(new Point(overflow.Bounds.Width / 2, overflow.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs();
        var flyout = (Flyout)overflow.Flyout!;
        var content = (Control)flyout.Content!;
        var popup = TopLevel.GetTopLevel(content)!;
        Require(flyout.IsOpen && Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 0 && content.Bounds.Width == 288,
            "Tab search must be an anchored dropdown rather than an owned dialog.");
        var search = content.GetLogicalDescendants().OfType<TextBox>().Single(item => item.Name == "TabOverflowSearch");
        var placeholder = search.GetVisualDescendants().OfType<TextBlock>().Single(item => item.IsVisible && item.Text == "Find an open tab…");
        Require(placeholder.Opacity == 1 && placeholder.Foreground is SolidColorBrush placeholderBrush && placeholderBrush.Color == Ui.Muted.Color,
            $"Dropdown placeholder must use the reference's muted text: {placeholder.Name}, opacity={placeholder.Opacity}, foreground={placeholder.Foreground}.");
        search.Text = selected.Title;
        Dispatcher.UIThread.RunJobs();
        var results = content.GetLogicalDescendants().OfType<ListBox>().Single(item => item.Name == "TabOverflowResults");
        popup.UpdateLayout();
        var selectedRow = results.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.IsSelected);
        var presenter = selectedRow.GetVisualDescendants().OfType<ContentPresenter>().First(item => item.Name == "PART_ContentPresenter");
        Require(presenter.Background is SolidColorBrush background && background.Color == Ui.Hover.Color,
            "The dropdown selected row must use the reference's muted background.");
        Require(results.ItemCount == 1 && (results.SelectedItem as Tereditor.UI.Docking.DockTab)?.Id == selected.Id,
            $"Overflow filter mismatch: {results.ItemCount} results, selected {results.SelectedItem}.");
        popup.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        popup.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Dispatcher.UIThread.RunJobs();
        Require(!flyout.IsOpen && window.Layout.Selected(terminals)?.Id == selected.Id,
            $"Keyboard overflow mismatch: open={flyout.IsOpen}, selected={window.Layout.Selected(terminals)?.Id}.");
        point = overflow.TranslatePoint(new Point(16, 16), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs();
        flyout = (Flyout)overflow.Flyout!; content = (Control)flyout.Content!;
        popup = TopLevel.GetTopLevel(content)!;
        search = content.GetLogicalDescendants().OfType<TextBox>().Single(item => item.Name == "TabOverflowSearch");
        search.Text = "no matching document"; Dispatcher.UIThread.RunJobs();
        Require(content.GetLogicalDescendants().OfType<TextBlock>().Single(item => item.Name == "EmptyResults").IsVisible,
            "An unmatched query must show the dropdown empty state.");
        popup.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Dispatcher.UIThread.RunJobs();
        Require(!flyout.IsOpen && overflow.IsFocused, "Escape must dismiss tab search and restore its trigger focus.");
    }

    private sealed class DelayedHost(IProjectServices inner) : IProjectServices
    {
        public IAsyncEnumerable<WorkspaceFileChanges> WatchFilesAsync(CancellationToken cancellationToken = default) => inner.WatchFilesAsync(cancellationToken);
        private readonly Dictionary<string, TaskCompletionSource> gates = [];
        internal TaskCompletionSource Hold(string path)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gates[path] = gate; return gate;
        }
        public async ValueTask<FileDocument> ReadFileAsync(string path, CancellationToken ct = default)
        {
            gates.Remove(path, out var gate);
            var document = await inner.ReadFileAsync(path, ct);
            if (gate is not null) await gate.Task.WaitAsync(ct);
            return document;
        }
        public ValueTask SaveFileAsync(FileSaveRequest request, CancellationToken ct = default) => inner.SaveFileAsync(request, ct);
        public ValueTask<WorkspaceInfo> OpenProjectAsync(string path, CancellationToken ct = default) => inner.OpenProjectAsync(path, ct);
        public ValueTask<IReadOnlyList<ProjectFile>> ListFilesAsync(string path, CancellationToken ct = default) => inner.ListFilesAsync(path, ct);
        public ValueTask<ProjectPathKind> InspectProjectPathAsync(string path, CancellationToken ct = default) => inner.InspectProjectPathAsync(path, ct);
        public ValueTask<HostDirectoryListing> ListHostDirectoryAsync(string path, CancellationToken ct = default) => inner.ListHostDirectoryAsync(path, ct);
        public ValueTask PrewarmWorkspaceAsync(string path, CancellationToken ct = default) => inner.PrewarmWorkspaceAsync(path, ct);
        public ValueTask<SearchHits> SearchAsync(string query, string folder = "", CancellationToken ct = default) => inner.SearchAsync(query, folder, ct);
        public ValueTask<SearchHits> FindFilesAsync(string query, CancellationToken ct = default) => inner.FindFilesAsync(query, ct);
        public ValueTask<IReadOnlyList<GitCommit>> ListCommitsAsync(string comparison, CancellationToken ct = default) => inner.ListCommitsAsync(comparison, ct);
        public ValueTask<GitCommit?> GetCommitAsync(string sha, CancellationToken ct = default) => inner.GetCommitAsync(sha, ct);
        public ValueTask<string> CreateProjectAsync(string parentPath, string name, CancellationToken ct = default) => inner.CreateProjectAsync(parentPath, name, ct);
        public ValueTask<string> CloneProjectAsync(string url, string parentPath, string name, int? depth = null, CancellationToken ct = default) => inner.CloneProjectAsync(url, parentPath, name, depth, ct);
        public ValueTask<GitSnapshot> GetGitAsync(string comparison = "", CancellationToken ct = default, string scope = "all") => inner.GetGitAsync(comparison, ct, scope);
        public ValueTask<string> GetDiffAsync(string path, string scope, string comparison = "", CancellationToken ct = default) => inner.GetDiffAsync(path, scope, comparison, ct);
        public ValueTask<DiffSides> GetDiffSidesAsync(string path, string scope, string comparison = "", CancellationToken ct = default) => inner.GetDiffSidesAsync(path, scope, comparison, ct);
        public ValueTask<ContentBytes> ReadContentBytesAsync(string path, string? revision, CancellationToken ct = default) => inner.ReadContentBytesAsync(path, revision, ct);
        public ValueTask<ChangeReceipt> RevertChangeAsync(string path, string scope, string comparison, RevertTarget target, ChangeExpectation expect, CancellationToken ct = default) => inner.RevertChangeAsync(path, scope, comparison, target, expect, ct);
        public ValueTask<ChangeReceipt> UndoChangeAsync(string receiptId, string? expectModifiedHash, CancellationToken ct = default) => inner.UndoChangeAsync(receiptId, expectModifiedHash, ct);
        public ValueTask<GitSnapshot> ApplyGitActionAsync(GitAction action, CancellationToken ct = default) => inner.ApplyGitActionAsync(action, ct);
        public ValueTask<BranchCatalog> ListBranchesAsync(bool fetchDefault, CancellationToken ct = default) => inner.ListBranchesAsync(fetchDefault, ct);
        public ValueTask<PrDraft> PreviewPrAsync(CancellationToken ct = default) => inner.PreviewPrAsync(ct);
        public ValueTask<PrResult> OpenPrAsync(PrRequest request, CancellationToken ct = default) => inner.OpenPrAsync(request, ct);
        public ValueTask<IReadOnlyList<EditorInfo>> ListEditorsAsync(CancellationToken ct = default) => inner.ListEditorsAsync(ct);
        public ValueTask ApplyFileActionAsync(FileAction action, CancellationToken ct = default) => inner.ApplyFileActionAsync(action, ct);
        public ValueTask OpenInEditorAsync(string editorId, string worktreePath, CancellationToken ct = default) => inner.OpenInEditorAsync(editorId, worktreePath, ct);
        public ValueTask<WorkspaceCatalog> ListWorkspacesAsync(string projectRoot, CancellationToken ct = default) => inner.ListWorkspacesAsync(projectRoot, ct);
        public ValueTask<WorkspaceRecord?> ApplyWorkspaceActionAsync(WorkspaceAction action, CancellationToken ct = default) => inner.ApplyWorkspaceActionAsync(action, ct);
    }
}