using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.UI;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// Dragging a workspace or project row from the rail into a terminal or a chat composer (<c>--path-drop</c>): the host path lands at the
/// caret, quoted like any dropped file, unsent; invalid targets refuse; the rail's click still opens; the highlight shows in both themes.
/// </summary>
internal static partial class ClaudeChatUiChecks
{
    private const string OddPath = "/home/u/my work/it's \"x\" $HOME";

    internal static void PathDrops(string root)
    {
        using (var git = new IsolatedGit(Path.Combine(root, "path-drop-git")))
        using (var rail = WorkspaceFixture.OpenFixtureProject(Path.Combine(root, "path-drop-rail"))) RailDrag(rail);
        using var app = new E2eWorkspace(Path.Combine(root, "path-drop-ui"));
        TerminalPathDrop(app);
        ChatPathDrop(app, root);
        Console.WriteLine("PASS path drops: rail rows drag past a threshold and still click, shells and agents and chats take exact quoted text unsent, invalid targets refuse, highlights render in light and dark");
    }

    private static void RailDrag(E2eWorkspace app)
    {
        var window = app.Window;
        var worktree = WorkspaceFixture.CreateWorkspaceViaDialog(app);
        var seen = new List<WorkbenchWindow.WorkspacePathDrag>();
        window.StartPathDrag = (_, source) => { seen.Add(source); return Task.CompletedTask; };
        try
        {
            Point Center(Control control) { control.BringIntoView(); window.UpdateLayout(); return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value; }
            void Drag(Control control, double dx)
            {
                window.MouseMove(new Point(window.Bounds.Width - 2, window.Bounds.Height - 2)); Settle(550);
                var at = Center(control);
                window.MouseMove(at); Dispatcher.UIThread.RunJobs();
                window.MouseDown(at, MouseButton.Left);
                window.MouseMove(new Point(at.X + dx, at.Y), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(at.X + dx, at.Y), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            var project = WorkspaceFixture.ProjectName(app, window.ProjectRoot);
            Require(!window.AtProjectHome, "The new workspace is shown, not the project home.");
            Drag(project, 2);
            Require(seen.Count == 0, "A pointer that moves less than a few pixels is a click, not a drag.");
            Until(() => window.AtProjectHome);
            WorkspaceFixture.Select(app, worktree);
            app.Click(WorkspaceFixture.Select(app, worktree));
            Until(() => !window.AtProjectHome && window.WorkspaceRoot == worktree);
            Drag(project, 30);
            Require(seen is [{ } projectDrag] && projectDrag.Path == window.ProjectRoot && ReferenceEquals(projectDrag.Owner, app.Workbench), "A project row drags its Default checkout path.");
            Require(!window.AtProjectHome && window.WorkspaceRoot == worktree, "A drag must not also click the row.");
            Drag(WorkspaceFixture.Select(app, worktree), 30);
            Require(seen.Count == 2 && seen[1].Path == worktree, "A workspace row drags its absolute host path.");
            Require(window.WorkspaceRoot == worktree && !window.AtProjectHome, "Dragging the open workspace does not reopen it.");
            app.Click(project);
            Until(() => window.AtProjectHome);
            Require(seen.Count == 2, "A plain click after a drag opens the row and starts no drag.");
            // Deactivation, Escape, and missed releases cancel rail drags so screenshot gestures never paste paths.
            var worktreeButton = WorkspaceFixture.Select(app, worktree);
            var atWorktree = Center(worktreeButton);
            var platform = window.PlatformImpl!;
            ((Action)platform.GetType().GetProperty("Deactivated")!.GetValue(platform)!)();
            Dispatcher.UIThread.RunJobs();
            window.MouseMove(atWorktree); Dispatcher.UIThread.RunJobs();
            window.MouseDown(atWorktree, MouseButton.Left);
            window.MouseMove(new Point(atWorktree.X + 30, atWorktree.Y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(atWorktree.X + 30, atWorktree.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(seen.Count == 2, "Dragging a rail row on an inactive window must start no path drag.");
            ((Action)platform.GetType().GetProperty("Activated")!.GetValue(platform)!)();
            Dispatcher.UIThread.RunJobs();
            window.MouseMove(atWorktree); Dispatcher.UIThread.RunJobs();
            window.MouseDown(atWorktree, MouseButton.Left);
            window.MouseMove(new Point(atWorktree.X + 2, atWorktree.Y), RawInputModifiers.None);
            window.MouseMove(new Point(atWorktree.X + 30, atWorktree.Y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(atWorktree.X + 30, atWorktree.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(seen.Count == 2, "Seeing the left button up after a rail press must cancel the pending drag.");
            // The Files tree is no target for a path: it neither moves nor imports the workspace.
            app.Click(WorkspaceFixture.Select(app, worktree));
            Until(() => !window.AtProjectHome && window.WorkspaceRoot == worktree);
        }
        finally { window.StartPathDrag = null; }
    }

    private static void TerminalPathDrop(E2eWorkspace app)
    {
        var drag = (string path, object? owner) => WorkbenchWindow.CreateWorkspacePathData(new((Workbench)owner!, path));
        var backend = new FileDropChecks.RecordingTerminal();
        using var terminal = new TerminalView(_ => backend, new(app.Root, "path-drop-shell", "", "path-drop-client"));
        app.Window.WireTerminalFileDrop(terminal);
        var host = new Window { Content = terminal, Width = 400, Height = 200 };
        host.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            DragEventArgs Over(DataTransfer data) { var over = new DragEventArgs(DragDrop.DragOverEvent, data, terminal, new Point(30, 30), KeyModifiers.None); terminal.RaiseEvent(over); return over; }
            void Drop(DataTransfer data) => terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, terminal, new Point(30, 30), KeyModifiers.None));
            bool Highlighted() => terminal.FindControl<Border>("FileDropHighlight")!.IsVisible;
            using var odd = drag(OddPath, app.Workbench);
            Require(odd.TryGetText() == OddPath && !odd.Formats.Contains(DataFormat.File) && odd.TryGetValue(WorkbenchWindow.WorkspaceFileFormat) is null, "A path drag carries the host path as text and no file or tree reference.");
            Require(Over(odd).DragEffects == DragDropEffects.Copy && Highlighted(), "A plain shell takes a dragged workspace path and highlights.");
            Drop(odd);
            Require(!Highlighted() && backend.Writes.SequenceEqual(["'/home/u/my work/it'\\''s \"x\" $HOME' "]), "The pasted text is the single-quoted path and one space, with no Enter: " + string.Join("|", backend.Writes));
            backend.Writes.Clear();
            using var plain = drag("/home/u/proj-1/src", app.Workbench);
            Drop(plain);
            using var windows = drag(@"C:\Users\me\my work", app.Workbench);
            Drop(windows);
            using var dollar = drag(@"C:\Users\me\$work", app.Workbench);
            Drop(dollar);
            Require(backend.Writes.SequenceEqual(["/home/u/proj-1/src ", "\"C:\\Users\\me\\my work\" ", "'C:\\Users\\me\\$work' "]), "Plain paths stay bare and Windows hosts get Windows quoting: " + string.Join("|", backend.Writes));
            backend.Writes.Clear();
            // A Files pane entry takes the same road into a shell, with the workspace's absolute path.
            using var file = WorkbenchWindow.CreateWorkspaceFileData(new(app.Workbench, "/w/my proj", "a b/c.txt"), null);
            Drop(file);
            Require(backend.Writes.SequenceEqual(["'/w/my proj/a b/c.txt' "]), "A Files pane entry is pasted quoted into a shell: " + string.Join("|", backend.Writes));
            backend.Writes.Clear();
            // Invalid: another workbench's rail, a control character, nothing in the drag.
            using var foreign = WorkbenchWindow.CreateWorkspacePathData(new(null!, "/w/other"));
            using var control = drag("/w/line\nbreak", app.Workbench);
            using var text = new DataTransfer(); var textItem = new DataTransferItem(); textItem.SetText("/w/just text"); text.Add(textItem);
            foreach (var invalid in new[] { foreign, control, text })
            {
                Require(Over(invalid).DragEffects == DragDropEffects.None && !Highlighted(), "An invalid drag shows no highlight and offers nothing.");
                Drop(invalid);
            }
            Require(backend.Writes.Count == 0, "Invalid drops write nothing.");

            // An agent terminal takes the worktree through its own prompt syntax, absolute; a file keeps its attachment form.
            var receiver = new Border();
            var inserted = new List<string>(); var attached = new List<string>();
            receiver.SetValue(Tereditor.Plugins.UI.Kit.FileDrop.AcceptsProperty, () => true);
            receiver.SetValue(Tereditor.Plugins.UI.Kit.FileDrop.AttachProperty, paths => attached.AddRange(paths));
            terminal.Accessories.Children.Add(receiver);
            Drop(odd);
            Require(inserted.Count == 0 && attached.SequenceEqual([OddPath]) && backend.Writes.Count == 0, "An agent without a path callback gets the path through its attachment callback, unsent.");
            attached.Clear();
            receiver.SetValue(Tereditor.Plugins.UI.Kit.FileDrop.InsertPathProperty, inserted.Add);
            Drop(odd);
            Require(inserted.SequenceEqual([OddPath]) && attached.Count == 0 && backend.Writes.Count == 0, "An agent with a path callback gets the exact absolute path and nothing is written to the shell.");
            Drop(file);
            Require(attached.SequenceEqual(["/w/my proj/a b/c.txt"]) && inserted.Count == 1, "A dropped file keeps the agent's attachment form.");
            Drop(foreign);
            Require(attached.Count == 1 && inserted.Count == 1, "A foreign workbench's path never reaches an agent.");
            terminal.Accessories.Children.Remove(receiver);

            // The Files tree takes no workspace path: it must neither move nor import.
            var folder = app.FileRow("styles");
            var tree = new DragEventArgs(DragDrop.DragOverEvent, odd, folder, new Point(60, 12), KeyModifiers.None);
            folder.RaiseEvent(tree);
            Require(tree.DragEffects == DragDropEffects.None, "The Files tree refuses a workspace path.");
            var before = Directory.EnumerateFileSystemEntries(app.Root, "*", SearchOption.AllDirectories).Count();
            folder.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, odd, folder, new Point(60, 12), KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
            Require(Directory.EnumerateFileSystemEntries(app.Root, "*", SearchOption.AllDirectories).Count() == before, "A dropped path creates nothing in the workspace.");

            // The highlight in both themes: the outline's pixels are the accent at the left edge.
            var original = Ui.Theme;
            try
            {
                foreach (var theme in new[] { "light", "dark" })
                {
                    Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                    host.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                    Over(odd); Frame(host);
                    using var frame = host.CaptureRenderedFrame() ?? throw new InvalidOperationException("The terminal did not render.");
                    var picture = CheckRoot.Artifact("path-drop", $"terminal-{theme}.png");
                    frame.Save(picture, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + picture);
                    var accent = ((ISolidColorBrush)Ui.Accent).Color;
                    Require(Pixel(frame, 1, (int)(host.Bounds.Height / 2)) == (accent.R, accent.G, accent.B), $"Terminal ({theme}): the drop outline is not the accent.");
                    terminal.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, odd, terminal, new Point(30, 30), KeyModifiers.None));
                    Require(!Highlighted(), "Leaving the terminal clears the outline.");
                }
            }
            finally { Ui.Apply(original); }
        }
        finally { host.Close(); }
    }

    private static void ChatPathDrop(E2eWorkspace app, string root)
    {
        var header = new ChatHeader(ChatStatus.Idle) { Model = "m", PermissionMode = "default", Cwd = "/work/project", Chrome = true };
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var chat = new FakeChat { Header = header };
                chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
                var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ChipChoices = ChatChipChoices.InMemory() }, Workspace, Chat);
                app.Window.WirePathDrop(view);
                var window = new Window { Width = 900, Height = 600, Content = view, Background = Ui.Surface, RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark };
                window.Show();
                try
                {
                    Frame(window); Frame(window);
                    var input = view.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "ChatInput");
                    var shell = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ChatComposerShell");
                    DragEventArgs Over(DataTransfer data) { var over = new DragEventArgs(DragDrop.DragOverEvent, data, view, new Point(30, 30), KeyModifiers.None); view.RaiseEvent(over); return over; }
                    void Drop(DataTransfer data) => view.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, view, new Point(30, 30), KeyModifiers.None));
                    using var odd = WorkbenchWindow.CreateWorkspacePathData(new(app.Workbench, OddPath));
                    using var plain = WorkbenchWindow.CreateWorkspacePathData(new(app.Workbench, "/home/u/proj"));
                    input.Text = "see "; input.CaretIndex = 4;
                    Require(Over(odd).DragEffects == DragDropEffects.Copy && shell.BorderBrush == Ui.Accent, $"Chat ({theme}): a path over the composer offers copy and outlines it.");
                    Frame(window);
                    using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The chat did not render."))
                    {
                        var picture = CheckRoot.Artifact("path-drop", $"chat-{theme}.png");
                        frame.Save(picture, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + picture);
                        var accent = ((ISolidColorBrush)Ui.Accent).Color;
                        var edge = shell.TranslatePoint(new Point(0, shell.Bounds.Height / 2), window)!.Value;
                        Require(Pixel(frame, (int)edge.X + 1, (int)edge.Y) == (accent.R, accent.G, accent.B), $"Chat ({theme}): the composer outline is not the accent.");
                    }
                    Drop(odd);
                    Require(input.Text == "see \"/home/u/my work/it's \\\"x\\\" $HOME\" " && input.CaretIndex == input.Text.Length && shell.BorderBrush != Ui.Accent, $"Chat ({theme}): the quoted path lands at the caret with a space after it: {input.Text}");
                    input.Text = "ab cd"; input.CaretIndex = 3;
                    Drop(plain);
                    Require(input.Text == "ab /home/u/proj cd" && input.CaretIndex == "ab /home/u/proj ".Length, $"Chat ({theme}): a plain path goes in at the caret: {input.Text}");
                    input.Text = "ab cd"; input.SelectionStart = 0; input.SelectionEnd = 2;
                    Drop(plain);
                    Require(input.Text == "/home/u/proj  cd" || input.Text == "/home/u/proj cd", $"Chat ({theme}): a selection is replaced: {input.Text}");
                    Require(chat.Sends.Count == 0, "A dropped path is never sent.");
                    using var foreign = WorkbenchWindow.CreateWorkspacePathData(new(null!, "/w/other"));
                    input.Text = "keep";
                    Require(Over(foreign).DragEffects == DragDropEffects.None && shell.BorderBrush != Ui.Accent, "A foreign path shows no outline.");
                    Drop(foreign);
                    Require(input.Text == "keep", "A foreign path is not inserted.");
                    view.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, odd, view, new Point(30, 30), KeyModifiers.None));
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(original); }
        _ = root;
    }
}