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