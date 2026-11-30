using System.Diagnostics;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Scintilla;

using static Tereditor.Checks.E2E.ChangesFixture;
using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

internal static partial class ThreadingRaces
{
    /// <summary>The one rule a case changes on every project session of its window; it gets the session that was asked.</summary>
    internal sealed class SessionRules
    {
        internal Func<IProjectServices, MethodInfo, object?[], object?>? Rule { get; set; }
    }

    /// <summary>One of the window's project sessions under the case's rule.</summary>
    internal class Session : DispatchProxy
    {
        internal IProjectServices Inner { get; set; } = null!;
        internal SessionRules Rules { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Rules.Rule?.Invoke(Inner, method!, args!) ?? method!.Invoke(Inner, args);
    }

    // Holds one answer of the host, after the host produced it, until the case releases it.
    private sealed class Hold
    {
        private int armed = 1;
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<T> Answer<T>(ValueTask<T> answer, Func<T, bool> wanted)
        {
            var value = await answer;
            if (wanted(value) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Held.TrySetResult();
                await Release.Task;
            }
            return value;
        }
    }

    private static (SessionRules Rules, Func<IProjectServices, IProjectServices> Wrap) Sessions()
    {
        var rules = new SessionRules();
        return (rules, inner =>
        {
            var proxy = DispatchProxy.Create<IProjectServices, Session>();
            var session = (Session)(object)proxy;
            session.Inner = inner;
            session.Rules = rules;
            return proxy;
        }
        );
    }

    // Pumps the dispatcher until the condition holds or the bound passes.
    private static bool Shown(Func<bool> condition, TimeSpan? bound = null)
    {
        var deadline = Awake.Now + (bound ?? Bound);
        while (!condition())
        {
            if (Awake.Now >= deadline) return false;
            Settle(10);
        }
        return true;
    }

    // A committed sample project in a window whose session the case can rule, with one managed workspace shown.
    private static (E2eWorkspace App, SessionRules Rules, string Project, string Workspace) Screen(string directory)
    {
        var project = Path.Combine(directory, "sample-project");
        IsolatedGit.Repository(project);
        var (rules, wrap) = Sessions();
        var app = new E2eWorkspace(project, openFiles: false, wrap: wrap);
        IsolatedGit.Run(project, "add", "-A");
        IsolatedGit.Run(project, "commit", "-m", "fixture");
        Until(() => app.Find<TextBlock>("BranchLabel").Text == "main");
        GoProjectHome(app);
        var workspace = CreateWorkspaceViaDialog(app);
        Settle(500);
        return (app, rules, app.Window.ProjectRoot, workspace);
    }

    private static bool Mounted(E2eWorkspace app, string path) => app.Window.WorkspaceMounted && app.Window.WorkspaceRoot == path;

    // A switch the user already left still holds the window's switch gate until its host call returns.
    private static string SupersededSwitch(string directory)
    {
        var (app, rules, project, workspace) = Screen(directory);
        using var screen = app;
        var hold = new Hold();
        rules.Rule = (session, method, args) => method.Name == nameof(IProjectServices.OpenProjectAsync) && (string)args[0]! == project
            ? new ValueTask<WorkspaceInfo>(hold.Answer(session.OpenProjectAsync(project, (CancellationToken)args[1]!), _ => true)) : null;
        Task left, wanted;
        bool arrived;
        try
        {
            left = app.Window.OpenProjectAsync(project);
            Require(Shown(() => hold.Held.Task.IsCompleted), "The first switch is waiting for its host call.");
            wanted = app.Window.OpenProjectAsync(workspace);
            arrived = Shown(() => Mounted(app, workspace));
        }
        finally { hold.Release.TrySetResult(); }
        Require(Shown(() => wanted.IsCompleted && left.IsCompleted && Mounted(app, workspace)), "The wanted workspace mounts once the old host call returns.");
        if (!arrived) throw new Proven($"after switching away from a slow target, the window did not show the wanted workspace for {Bound.TotalSeconds} s; it appeared when the abandoned host call returned.");
        return "the newer switch mounted while the old host call was held";
    }

    // A switch the user leaves cancels the open it asked the host for, and the newer one mounts without waiting for it.
    private static string SupersededSwitchStops(string directory)
    {
        var (app, rules, project, workspace) = Screen(directory);
        using var screen = app;
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A host that answers only when its caller cancels.
        static async Task<WorkspaceInfo> Unanswered(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new UnreachableException();
        }
        rules.Rule = (_, method, args) =>
        {
            if (method.Name != nameof(IProjectServices.OpenProjectAsync) || (string)args[0]! != project) return null;
            var token = (CancellationToken)args[1]!;
            asked.TrySetResult(token);
            return new ValueTask<WorkspaceInfo>(Unanswered(token));
        };
        var left = app.Window.OpenProjectAsync(project);
        Require(Shown(() => asked.Task.IsCompleted), "The first switch is waiting for its host call.");
        var wanted = app.Window.OpenProjectAsync(workspace);
        var arrived = Shown(() => Mounted(app, workspace));
        if (!asked.Task.Result.IsCancellationRequested || !Shown(() => left.IsCompleted))
            throw new Proven("the switch the user left kept its host call running after a newer switch started.");
        Require(arrived && Shown(() => wanted.IsCompletedSuccessfully && left.IsCompletedSuccessfully), "Both switches end quietly, on the wanted workspace.");
        return "the superseded switch canceled its host call and the newer one mounted";
    }

    // A workspace creation holds the registry gate across git worktree add; the rail's listing holds the window's session while it waits.
    private static string SwitchDuringCreation(string directory)
    {
        var (app, rules, project, workspace) = Screen(directory);
        using var screen = app;
        var other = Path.Combine(directory, "other-project");
        IsolatedGit.Repository(other);
        var adding = app.State!.ChangeAsync([HostStateChange.OpenProject(other)]).AsTask();
        Require(Shown(() => adding.IsCompleted), "The other project is registered.");
        Settle(1500);
        var listing = 0;
        rules.Rule = (_, method, _) => { if (method.Name == nameof(IProjectServices.ListWorkspacesAsync)) Interlocked.Increment(ref listing); return null; };
        var locking = app.State.LockWorkspacesAsync(CancellationToken.None);
        Require(Shown(() => locking.IsCompleted), "The case holds the creation gate.");
        var creating = locking.Result;
        bool first, second = false;
        try
        {
            _ = app.Window.OpenProjectAsync(other);
            first = Shown(() => Mounted(app, other));
            if (first)
            {
                Require(Shown(() => Volatile.Read(ref listing) > 0), "The rail lists the newly shown project's workspaces.");
                _ = app.Window.OpenProjectAsync(workspace);
                second = Shown(() => Mounted(app, workspace));
            }
        }
        finally { creating.Dispose(); }
        Require(Shown(() => Mounted(app, first ? workspace : other)), "The switch completes once the creation gate is free.");
        if (!first || !second)
            throw new Proven($"while a workspace creation held the registry gate, the {(first ? "second" : "first")} switch did not show its target for {Bound.TotalSeconds} s; it did once the gate was released.");
        return "both switches mounted while the creation gate was held";
    }

    // A file dialog opened in one workspace stays up when that workspace is removed by someone else, and its action names no workspace.
    private static string FileDialogAfterRemoval(string directory, string action)
    {
        var (app, rules, project, workspace) = Screen(directory);
        using var screen = app;
        var sent = new List<(FileAction Action, Task Applied)>();
        rules.Rule = (session, method, args) =>
        {
            if (method.Name != nameof(IProjectServices.ApplyFileActionAsync)) return null;
            var asked = (FileAction)args[0]!;
            // The real host would use this user's Trash. A rename inside the root the host resolves keeps the same target in the fixture.
            var applied = asked.Kind == "trash" ? asked with { Kind = "rename", To = "moved-to-trash/" + asked.Path } : asked;
            var task = session.ApplyFileActionAsync(applied, (CancellationToken)args[1]!).AsTask();
            sent.Add((asked, task));
            return new ValueTask(task);
        };
        var own = Path.Combine(project, "notes.txt");
        Require(File.Exists(own) && File.Exists(Path.Combine(workspace, "notes.txt")), "Both checkouts have the file.");
        app.ShowTool("files");
        var row = app.FileRow("notes.txt");
        app.Click(row, mouseButton: MouseButton.Right);
        var menu = row.ContextMenu!;
        Until(() => menu.IsOpen);
        app.Click(menu.Items.OfType<MenuItem>().Single(item => item.Name == action), freshGesture: false);
        var dialog = Dialog(app);
        var record = app.State!.Current.Workspaces.Single(item => item.Path == workspace);
        var removing = Task.Run(() => new ProjectServices(project, app.State).ApplyWorkspaceActionAsync(WorkspaceAction.ForceRemove(record.Id)).AsTask());
        Require(Shown(() => removing.IsCompleted && Mounted(app, project), TimeSpan.FromSeconds(30)), "Removing the shown workspace moves the window to the project's own checkout.");
        removing.GetAwaiter().GetResult();
        Settle(500);
        if (!Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Contains(dialog))
        {
            Require(sent.Count == 0 && !Directory.Exists(workspace) && File.Exists(own), "Closing the dialog changes nothing.");
            var message = app.Find<TextBlock>("GestureToastMessage").Text!;
            Require(message.Contains(Path.GetFileName(workspace), StringComparison.Ordinal) && message.Contains("dialog was closed", StringComparison.Ordinal),
                "The window says why the dialog closed: " + message);
            return "the dialog closed when its workspace was removed, and the window said so";
        }
        if (action == "FileNodeRename") dialog.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PathNameInput").Text = "renamed.txt";
        if (action == "FileNodeNewFile") dialog.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PathNameInput").Text = "created.txt";
        Settle(200);
        var confirm = action == "FileNodeDelete" ? "FileNodeDeleteConfirm" : "PathNameConfirm";
        app.Click(dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == confirm), freshGesture: false);
        if (!Shown(() => sent.Count > 0 && sent[0].Applied.IsCompleted, TimeSpan.FromSeconds(5))) return "confirming sent no file action";
        var (asked, task) = sent[0];
        if (task.IsFaulted) return "the host refused the action: " + task.Exception!.GetBaseException().Message;
        var harmed = action switch
        {
            "FileNodeDelete" => !File.Exists(own),
            "FileNodeRename" => !File.Exists(own) && File.Exists(Path.Combine(project, "renamed.txt")),
            _ => File.Exists(Path.Combine(project, "created.txt")),
        };
        if (!harmed) return "the project's own checkout did not change";
        var verb = action switch { "FileNodeDelete" => "moved to the trash", "FileNodeRename" => "renamed", _ => "created" };
        var name = action == "FileNodeNewFile" ? "created.txt" : "notes.txt";
        throw new Proven($"a dialog opened in workspace {Path.GetFileName(workspace)} was confirmed after that workspace was removed, and {name} was {verb} in the project's own checkout (the request named workspace \"{asked.WorkspaceRoot}\").");
    }

    // A dialog still open after the window switched away acts on the checkout it was opened in.
    private static string DialogAfterSwitch(string directory)
    {
        var (app, _, project, workspace) = Screen(directory);
        using var screen = app;
        app.ShowTool("files");
        var row = app.FileRow("notes.txt");
        app.Click(row, mouseButton: MouseButton.Right);
        var menu = row.ContextMenu!;
        Until(() => menu.IsOpen);
        app.Click(menu.Items.OfType<MenuItem>().Single(item => item.Name == "FileNodeRename"), freshGesture: false);
        var dialog = Dialog(app);
        var switching = app.Window.OpenProjectAsync(project);
        Require(Shown(() => switching.IsCompleted && Mounted(app, project)), "The window switches while the dialog is open.");
        Settle(500);
        dialog.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PathNameInput").Text = "renamed.txt";
        Settle(200);
        app.Click(dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "PathNameConfirm"), freshGesture: false);
        var applied = Shown(() => File.Exists(Path.Combine(workspace, "renamed.txt")) || File.Exists(Path.Combine(project, "renamed.txt")));
        Require(applied, "Confirming renames a file.");
        if (File.Exists(Path.Combine(project, "renamed.txt")) || !File.Exists(Path.Combine(project, "notes.txt")))
            throw new Proven("a rename dialog opened in a workspace renamed the file in the project's own checkout after the window switched.");
        return "the rename reached the workspace the dialog was opened in";
    }

    // The same for Git: a Changes row's menu opened in one workspace stages there, whatever the window shows by then.
    private static string StageAfterSwitch(string directory)
    {
        var (app, _, project, workspace) = Screen(directory);
        using var screen = app;
        File.WriteAllText(Path.Combine(project, "notes.txt"), "changed in the project\n");
        File.WriteAllText(Path.Combine(workspace, "notes.txt"), "changed in the workspace\n");
        ShowChanges(app);
        Until(() => Paths(app).Contains("notes.txt"));
        Settle(1000);
        var row = Row(app, "notes.txt");
        app.Click(row, mouseButton: MouseButton.Right);
        var menu = row.ContextMenu!;
        Until(() => menu.IsOpen);
        var stage = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Stage file"));
        var switching = app.Window.OpenProjectAsync(project);
        Require(Shown(() => switching.IsCompleted && Mounted(app, project)), "The window switches while the menu is open.");
        Settle(500);
        stage.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        static string Staged(string checkout) => IsolatedGit.Run(checkout, "diff", "--cached", "--name-only").Trim();
        Require(Shown(() => Staged(project).Length > 0 || Staged(workspace).Length > 0), "The menu item stages a file.");
        if (Staged(project).Length > 0) throw new Proven("staging from a workspace's menu staged the file in the project's own checkout after the window switched.");
        return "the file was staged in the workspace whose row was asked";
    }

    private static string EditorText(E2eWorkspace app) =>
        string.Join('\n', app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Where(editor => editor.IsEffectivelyVisible).Select(editor => editor.Text));

    private static string StaleWatcherReload(string directory)
    {
        var project = Path.Combine(directory, "project");
        var (rules, wrap) = Sessions();
        using var app = new E2eWorkspace(project, wrap: wrap);
        app.Click(app.FileRow("notes.txt"), twice: true);
        Until(() => EditorText(app).Contains("plain-text-fixture", StringComparison.Ordinal));
        Settle(1000);
        var hold = new Hold();
        // The held read ignores cancellation, as a late answer from a remote host would: only the apply step can drop it.
        rules.Rule = (session, method, args) => method.Name == nameof(IProjectServices.ReadFileAsync)
            ? new ValueTask<FileDocument>(hold.Answer(session.ReadFileAsync((string)args[0]!, CancellationToken.None), file => file.Text.Contains("older edit", StringComparison.Ordinal))) : null;
        var file = Path.Combine(project, "notes.txt");
        bool stale;
        try
        {
            File.WriteAllText(file, "older edit\n");
            Require(Shown(() => hold.Held.Task.IsCompleted), "The first refresh has read the older text and not applied it.");
            File.WriteAllText(file, "newer edit\n");
            Require(Shown(() => EditorText(app).Contains("newer edit", StringComparison.Ordinal)), "The second refresh shows the newer text.");
            hold.Release.TrySetResult();
            stale = Shown(() => EditorText(app).Contains("older edit", StringComparison.Ordinal), TimeSpan.FromSeconds(3));
        }
        finally { hold.Release.TrySetResult(); }
        if (stale) throw new Proven($"the editor showed the newer file and then went back to the older read; the file on disk says \"{File.ReadAllText(file).Trim()}\" and the editor says \"{EditorText(app).Trim()}\".");
        return "the older read was dropped";
    }

    // Only a diff described by its sides awaits again after the refresh's last check: byte diffs and Git LFS pointers.
    private static string StaleDiffRefresh(string directory)
    {
        var (app, rules, _, workspace) = Screen(directory);
        using var screen = app;
        var file = Path.Combine(workspace, "asset.dat");
        static string Pointer(string edit) => "version https://git-lfs.github.com/spec/v1\n" + edit + "\n";
        File.WriteAllText(file, Pointer("first edit"));
        ShowChanges(app);
        ClickRow(app, "asset.dat", twice: true);
        UntilDiff(app, text => text.Contains("first edit", StringComparison.Ordinal));
        Settle(1500);
        var hold = new Hold();
        rules.Rule = (session, method, args) => method.Name == nameof(IProjectServices.GetDiffSidesAsync)
            ? new ValueTask<DiffSides>(hold.Answer(session.GetDiffSidesAsync((string)args[0]!, (string)args[1]!, (string)args[2]!, CancellationToken.None), sides => sides.Modified.Contains("older edit", StringComparison.Ordinal))) : null;
        bool stale;
        try
        {
            File.WriteAllText(file, Pointer("older edit"));
            Require(Shown(() => hold.Held.Task.IsCompleted), "The first refresh has the older diff and is describing it. Shown: " + DiffText(app));
            File.WriteAllText(file, Pointer("newer edit"));
            Require(Shown(() => DiffText(app).Contains("newer edit", StringComparison.Ordinal)), "The second refresh shows the newer diff. Shown: " + DiffText(app));
            hold.Release.TrySetResult();
            stale = Shown(() => DiffText(app).Contains("older edit", StringComparison.Ordinal) && !DiffText(app).Contains("newer edit", StringComparison.Ordinal), TimeSpan.FromSeconds(3));
        }
        finally { hold.Release.TrySetResult(); }
        if (stale) throw new Proven("a Git LFS pointer diff showed the newer change and then went back to the older diff, while the file on disk holds the newer one.");
        return "the older diff was dropped";
    }

    // A push that arrives while the snapshot is read is newer than the snapshot, and must stay the last value the plugin sees.
    private static string StaleChannelSnapshot(string directory)
    {
        var seen = PluginUiChecks.PushDuringSnapshot(directory);
        if (!seen.SequenceEqual([1, 2])) throw new Proven($"a state channel handler saw {string.Join(", ", seen)}: the snapshot (1), read before the push (2), was delivered after it.");
        return "the snapshot was delivered before the push";
    }
}