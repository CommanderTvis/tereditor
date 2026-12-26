using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.SubmoduleFixture;

namespace Tereditor.Checks.E2E;

/// <summary>What a window shows of a project with submodules, over the real host. Pictures are printed as RENDER paths.</summary>
internal static class SubmodulesE2E
{
    internal static void Run(string root)
    {
        FilesAndNotices(Path.Combine(root, "submodules-ui-files"));
        Progress(Path.Combine(root, "submodules-ui-progress"));
        Changes(Path.Combine(root, "submodules-ui-changes"));
        Cards(root);
    }

    private static DrawnTree Tree(E2eWorkspace app) => app.Find<DrawnTree>("FilesTree");

    private static DrawnTreeEntry Row(E2eWorkspace app, string path)
    {
        Until(() => Tree(app).Rows.Any(row => row.Id == path), "row " + path);
        return Tree(app).Rows.Single(row => row.Id == path);
    }

    private static Toast? Shown(E2eWorkspace app, string title) => app.Window.Toasts.Items.FirstOrDefault(toast => toast.Title == title);

    /// <summary>The Files tree marks what is not checked out, checks it out on a click only, and says what failed.</summary>
    private static void FilesAndNotices(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        Git(fixture.Super, "submodule", "--quiet", "deinit", "-f", "libs/one", "libs/tool");
        // Without its stored repository a check-out has to ask the remote.
        IsolatedGit.DeleteFixture(Path.Combine(fixture.Super, ".git", "modules", "libs", "tool"));
        using var app = new E2eWorkspace(fixture.Super, profileRoot: Path.Combine(root, "profile"), embedded: true);
        Until(() => app.Window.WorkspaceMounted);
        app.ShowTool("files");
        Tree(app).Expand(Row(app, "libs"), true);
        Until(() => Row(app, "libs/one").Badge == "not checked out");
        Require(Row(app, "libs/relative") is { Badge: null } checkedOut && checkedOut.Tip!.StartsWith("Submodule", StringComparison.Ordinal), "A checked-out submodule must say what it is and carry no mark.");
        Require(Row(app, "libs/one").Tip == "Submodule, not checked out", "The empty folder must say why it is empty: " + Row(app, "libs/one").Tip);
        Settle();
        Require(SubmoduleState(fixture, "libs/one") == '-', "Opening a project must fetch nothing.");
        Pictures(app, "files-not-checked-out");

        MenuItem Item(string path, string name) => Row(app, path).Menu!().Items.OfType<MenuItem>().Single(item => item.Name == name);
        Require(!Row(app, "libs/relative").Menu!().Items.OfType<MenuItem>().Any(item => item.Name == "FileNodeCheckOutSubmodules"), "A checked-out submodule offers no check-out.");
        // One is out of reach: its failure is named, with one button that tries it again.
        Directory.Move(fixture.Tool, fixture.Tool + ".away");
        Require((string)Item("libs/one", "FileNodeCheckOutSubmodules").Header! == "Check out submodules", "The menu must name the action.");
        Item("libs/one", "FileNodeCheckOutSubmodules").RaiseEvent(new(MenuItem.ClickEvent));
        Until(() => Shown(app, "Submodule not checked out") is not null);
        var failed = Shown(app, "Submodule not checked out")!;
        Require(failed.Message.StartsWith("libs/tool: ", StringComparison.Ordinal) && failed.Action?.Label == "Try again", "The notice must name the submodule and offer one button: " + failed.Message);
        Until(() => Row(app, "libs/one").Badge is null && Row(app, "libs/tool").Badge is not null);
        Pictures(app, "files-check-out-failed");
        Directory.Move(fixture.Tool + ".away", fixture.Tool);
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ToastAction" && button.IsEffectivelyVisible));
        Until(() => Row(app, "libs/tool").Badge is null && app.Window.Toasts.Items.Count == 0);

    }

    private static void Progress(string root)
    {
        System.Threading.Channels.ChannelWriter<WorkspaceFileChanges> feed = null!;
        using var app = new E2eWorkspace(IsolatedGit.Repository(Path.Combine(root, "project")), prepare: host => feed = host.FeedWatch(), embedded: true);
        // Progress is one notice whose text moves on, and Cancel sits on it.
        var progress = new SubmoduleCheckout("job", true, 0, 4, "libs/one") { Network = true };
        void Say(SubmoduleCheckout checkout) => feed.TryWrite(new([]) { Submodules = checkout });
        Say(progress);
        Until(() => Shown(app, "Checking out submodules") is { Message: "libs/one (1 of 4)", Action.Label: "Cancel" });
        var id = Shown(app, "Checking out submodules")!.Id;
        Say(progress with { Done = 2, Current = "libs/tool" });
        Until(() => Shown(app, "Checking out submodules") is { Message: "libs/tool (3 of 4)" });
        Require(Shown(app, "Checking out submodules")!.Id == id && app.Window.GetLogicalDescendants().OfType<TextBlock>().Any(text => text is { Name: "ToastMessage", Text: "libs/tool (3 of 4)" }), "Progress must move on in the notice that is shown.");
        Pictures(app, "progress");
        Say(progress with { Running = false, Done = 4, Current = "" });
        Until(() => app.Window.Toasts.Items is [{ Message: "4 submodules checked out" }]);
        app.Window.Toasts.Dismiss(app.Window.Toasts.Items[0].Id);
        Say(new("local", false, 4, 4, "") { Failures = [new("libs/one", "Its commit is not on this computer.", true), new("libs/tool", "Its commit is not on this computer.", true)] });
        Until(() => Shown(app, "2 submodules not checked out") is { Action.Label: "Fetch submodules" });
        Pictures(app, "needs-fetch");
    }

    /// <summary>One row for a moved commit, the files inside under the submodule's name, and a page instead of a diff.</summary>
    private static void Changes(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var recorded = Git(fixture.In("libs/one"), "rev-parse", "HEAD");
        var ahead = fixture.CommitIn("libs/one", message: "Read the settings before the first window opens");
        File.AppendAllText(Path.Combine(fixture.In("libs/tool"), "src", "a.txt"), "three\nfour\n");
        File.WriteAllText(Path.Combine(fixture.In("libs/tool/vendor/inner"), "new.txt"), "a\nb\n");
        // The workspace fixture's own files would only push the rows out of view.
        File.AppendAllText(Path.Combine(fixture.Super, ".git", "info", "exclude"), "*.md\nlogo.png\nnotes.txt\nstyles/\nthemes/\n");
        using var app = new E2eWorkspace(fixture.Super, profileRoot: Path.Combine(root, "profile"), embedded: true);
        Until(() => app.Window.WorkspaceMounted);
        app.ShowTool("files");
        app.Window.Layout.Geometry(state => state.LeftWidth = state.RightWidth = .4);
        Tree(app).Expand(Row(app, "libs"), true);
        Until(() => Row(app, "libs/one").Badge == "M");
        var tip = Row(app, "libs/one").Tip!;
        Require(tip == $"Submodule on main at {ahead[..7]}\nDifferent commit: the project records {recorded[..7]}", "The folder must say which commit it is on: " + tip);
        Require(Row(app, "libs/tool") is { Dot: true } tool && tool.Tip!.EndsWith("\n" + Units.Count(1, "changed file"), StringComparison.Ordinal), "The folder of a submodule with changes must be marked: " + Row(app, "libs/tool").Dot + Row(app, "libs/tool").Badge + Row(app, "libs/tool").Tip!.Replace("\n", "|"));
        Tree(app).Expand(Row(app, "libs/tool"), true);
        Tree(app).Expand(Row(app, "libs/tool/src"), true);
        Until(() => Row(app, "libs/tool/src/a.txt").Badge == "M");

        app.ShowTool("changes");
        string[] Groups() => [.. app.Window.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Name == "GroupName" && text.IsEffectivelyVisible).Select(text => text.Text!)];
        Until(() => Groups().SequenceEqual(["libs/tool", "libs/tool/vendor/inner"]));
        Border Frame(string path) => app.Window.GetLogicalDescendants().OfType<Border>().Single(frame => frame.Classes.Contains("change-row") && frame.IsEffectivelyVisible &&
            frame.GetLogicalDescendants().OfType<Button>().Any(button => Avalonia.Automation.AutomationProperties.GetName(button) == path));
        Button RowButton(string path) => Frame(path).GetLogicalDescendants().OfType<Button>().First();
        Require(Frame("libs/one").GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ChangeCommits" && text.Text == $"{recorded[..7]} → {ahead[..7]}"), "A moved commit must show both short commits.");
        string[] Labels(string path) => [.. RowButton(path).ContextMenu!.Items.OfType<MenuItem>().Select(item => (string)item.Header!)];
        Require(Labels("libs/one").Contains("Go back to recorded commit") && Labels("libs/one").Contains("Stage submodule commit") && !Labels("libs/one").Contains("Jump to file"), "The menu of a moved commit: " + string.Join(", ", Labels("libs/one")));
        Require(Labels("libs/tool/src/a.txt").Contains("Stage file") && !Labels("libs/tool/src/a.txt").Contains("Go back to recorded commit"), "A file inside has a file's menu.");

        app.Click(RowButton("libs/one"));
        Until(() => app.Window.GetLogicalDescendants().OfType<SubmoduleDiffCard>().Any(card => card.IsEffectivelyVisible && card.Added.Count == 1));
        Until(() => app.Window.GetLogicalDescendants().OfType<DiffView>().Count(view => view.IsEffectivelyVisible) >= 2);
        Settle();
        Require(app.Window.GetLogicalDescendants().OfType<DiffView>().First(view => view.GetLogicalDescendants().OfType<SubmoduleDiffCard>().Any()).Bounds.Height < 240, "A submodule's page must be as tall as its content.");
        Pictures(app, "changes-list");
        app.Click(app.Find<Avalonia.Controls.Primitives.ToggleButton>("ChangesTree"));
        Until(() => app.Window.GetLogicalDescendants().OfType<TreeView>().Any(tree => tree.Name == "ChangesTree" && tree.Items.OfType<TreeViewItem>().Any(node => Equals(node.Tag, "libs/tool"))));
        Pictures(app, "changes-tree");
        app.Click(app.Find<Avalonia.Controls.Primitives.ToggleButton>("ChangesList"));
        Until(() => Groups().Length == 2);
        // The host's refusal is told, and the way back works once nothing would be lost.
        RowButton("libs/one").ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Go back to recorded commit")).RaiseEvent(new(MenuItem.ClickEvent));
        Until(() => !app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(button) == "libs/one"));
        Require(Git(fixture.In("libs/one"), "rev-parse", "HEAD") == recorded, "Going back must check out the recorded commit.");

        // Push says that a recorded commit is on no remote, and pushes only after a second yes.
        fixture.CommitIn("libs/one");
        Git(fixture.Super, "commit", "-qm", "Record it", "--", "libs/one");
        var remote = Path.Combine(root, "super.git");
        var before = Git(remote, "rev-parse", "main");
        app.Window.RefreshBranchStatus();
        Until(() => app.Find<Button>("RemotePush").IsEffectivelyVisible && app.Find<Button>("RemotePush").IsEnabled);
        app.Click(app.Find<Button>("RemotePush"));
        Button? Answer(string name) => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).SelectMany(dialog => dialog.GetLogicalDescendants().OfType<Button>()).FirstOrDefault(button => button.Name == name);
        Until(() => Answer("RemotePushConfirm") is not null);
        Answer("RemotePushConfirm")!.RaiseEvent(new(Button.ClickEvent));
        Until(() => Answer("PushSubmodulesConfirm") is not null);
        var question = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).SelectMany(dialog => dialog.GetLogicalDescendants().OfType<TextBlock>()).Single(text => text.Name == "DialogExplanation" && text.IsVisible).Text!;
        Require(question.Contains("the submodule libs/one", StringComparison.Ordinal) && Git(remote, "rev-parse", "main") == before, "The question must name the submodule before anything is pushed: " + question);
        Answer("PushSubmodulesConfirm")!.RaiseEvent(new(Button.ClickEvent));
        Until(() => Git(remote, "rev-parse", "main") != before);
    }

    /// <summary>The page of each kind, at a narrow and a wide width.</summary>
    private static void Cards(string root)
    {
        GitCommit[] commits = [new(new string('a', 40), "aaaaaaa", "Read the settings before the first window opens, also when the profile is new", "A. Writer", "2026-01-02T03:04:05Z"), new(new string('b', 40), "bbbbbbb", "Fix the build", "B. Writer", "2026-01-01T03:04:05Z")];
        var (old, next) = (new string('1', 40), new string('2', 40));
        SubmoduleDiff[] diffs = [new("changed", old, next) { Known = true, AddedCount = 120, RemovedCount = 1, Added = commits, Removed = commits[..1] }, new("changed", old, next), new("conflict", old, next) { BaseCommit = new('0', 40), Known = true, AddedCount = 1, RemovedCount = 1, Added = commits[..1], Removed = commits[1..] }, new("added", "", next), new("removed", old, ""), new("repository", "", "")];
        var original = Themes.Resolve("dark");
        foreach (var dark in new[] { false, true })
            foreach (var width in new[] { 300, 720 })
            {
                Ui.Apply(Themes.Resolve(dark ? "dark" : "light"));
                var stack = new StackPanel();
                foreach (var diff in diffs) stack.Children.Add(new SubmoduleDiffCard(diff));
                var window = new Window { Width = width, Height = 900, Background = Ui.Sidebar, Content = stack };
                window.Show();
                Settle(50);
                Require(stack.GetLogicalDescendants().OfType<TextBlock>().All(text => text.Bounds.Right <= width), $"A card must fit {width} pixels.");
                using (var frame = window.CaptureRenderedFrame())
                {
                    var path = CheckRoot.Artifact("submodules", $"cards-{width}-{(dark ? "dark" : "light")}.png");
                    frame?.Save(path, PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + path);
                }
                window.Close();
            }
        Ui.Apply(original);
    }

    private static char SubmoduleState(SubmoduleFixture fixture, string path) => Raw(fixture.Super, "submodule", "status", "--", path)[0];

    /// <summary>The window with its side pane at about 300 and at 640 pixels, light and dark.</summary>
    private static void Pictures(E2eWorkspace app, string name)
    {
        var (left, right) = (app.Window.Layout.State.LeftWidth, app.Window.Layout.State.RightWidth);
        foreach (var dark in new[] { false, true })
            foreach (var width in new[] { 300, 640 })
            {
                Ui.Apply(Themes.Resolve(dark ? "dark" : "light"));
                app.Window.Layout.Geometry(state => state.LeftWidth = state.RightWidth = width / app.Window.Width);
                Settle(50);
                using var frame = app.Window.CaptureRenderedFrame();
                var path = CheckRoot.Artifact("submodules", $"{name}-{width}-{(dark ? "dark" : "light")}.png");
                frame?.Save(path, PngBitmapEncoderOptions.Default);
                Console.WriteLine("RENDER " + path);
            }
        app.Window.Layout.Geometry(state => (state.LeftWidth, state.RightWidth) = (left, right));
    }
}