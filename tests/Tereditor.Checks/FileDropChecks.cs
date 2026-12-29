using System.Net;
using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

internal static class FileDropChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task Host(string root)
    {
        var fixture = Path.Combine(root, "file-drop-host");
        Directory.CreateDirectory(fixture);
        var stateDirectory = Path.Combine(root, "file-drop-state");
        var core = new ProjectServices(fixture, new HostStateStore(stateDirectory));
        IProjectServices local = new LocalProjectAdapter(core);
        await using var server = RemoteServer.Create(fixture, IPAddress.Loopback, 0, "file-drop", stateDirectory: stateDirectory);
        await server.StartAsync();
        try
        {
            var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var remote = new RemoteProjectAdapter(new Uri(address), "file-drop");
            foreach (var (host, label) in new[] { (local, "local"), ((IProjectServices)remote, "remote") })
            {
                await host.OpenProjectAsync(fixture);
                var name = label + " folder";
                var data = Encoding.UTF8.GetBytes("binary\0bytes 🚀");
                var entries = new FileTransferEntry[] { new(name, true, []), new(name + "/empty", true, []), new(name + "/file.txt", false, data) };
                var paths = await host.ImportFilesAsync(new(fixture, "", entries));
                Require(paths.SequenceEqual([Path.Combine(fixture, name)]) && Directory.Exists(Path.Combine(paths[0], "empty")) && File.ReadAllBytes(Path.Combine(paths[0], "file.txt")).SequenceEqual(data), "Uploads preserve binary bytes, names and empty directories on both hosts.");
                await Reject(() => host.ImportFilesAsync(new(fixture, "", entries)).AsTask());
                Require(File.ReadAllBytes(Path.Combine(paths[0], "file.txt")).SequenceEqual(data), "A collision must preserve the existing bytes.");
                foreach (var bad in new[] { "../escape", "/absolute", ".git/config", "folder/../escape", "folder\\escape" })
                    await Reject(() => host.ImportFilesAsync(new(fixture, "", [new(bad, false, data)])).AsTask());
                await Reject(() => host.ImportFilesAsync(new(fixture + "-other", "", [new("wrong", false, data)])).AsTask());
                await Reject(() => host.ApplyFileActionAsync(new("copy", name, name + "/child")).AsTask());
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(paths[0], "file.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                await host.ApplyFileActionAsync(new("copy", name, label + "-copy") { WorkspaceRoot = fixture });
                Require(File.ReadAllBytes(Path.Combine(fixture, label + "-copy", "file.txt")).SequenceEqual(data) && Directory.Exists(paths[0]), "Copy preserves its source and nested contents.");
                if (!OperatingSystem.IsWindows()) Require(File.GetUnixFileMode(Path.Combine(fixture, label + "-copy", "file.txt")) == File.GetUnixFileMode(Path.Combine(paths[0], "file.txt")), "Host copies preserve executable permissions.");
                await host.ApplyFileActionAsync(new("rename", label + "-copy", label + "-moved") { WorkspaceRoot = fixture });
                Require(!Directory.Exists(Path.Combine(fixture, label + "-copy")) && Directory.Exists(Path.Combine(fixture, label + "-moved")), "Move relocates the folder.");
                await Reject(() => host.ApplyFileActionAsync(new("copy", name, label + "-wrong") { WorkspaceRoot = fixture + "-other" }).AsTask());
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                await Reject(() => host.ImportFilesAsync(new(fixture, "", [new(label + "-cancelled", false, data)]), cancelled.Token).AsTask());
                Require(!File.Exists(Path.Combine(fixture, label + "-cancelled")), "Cancellation must not install files.");
                var attachment = await host.ImportFilesAsync(new(fixture, null, [new("prompt.txt", false, data)]));
                Require(attachment.Count == 1 && File.ReadAllBytes(attachment[0]).SequenceEqual(data) && attachment[0].StartsWith(stateDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal), "Agent uploads return a private path on the host.");
                if (!OperatingSystem.IsWindows()) Require(File.GetUnixFileMode(attachment[0]) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Uploaded attachments must remain private.");
                if (!OperatingSystem.IsWindows())
                {
                    var link = Path.Combine(paths[0], "link");
                    File.CreateSymbolicLink(link, Path.Combine(paths[0], "file.txt"));
                    await Reject(() => host.ApplyFileActionAsync(new("copy", name, label + "-linked")).AsTask());
                    Require(!Path.Exists(Path.Combine(fixture, label + "-linked")), "A linked descendant must reject the whole copy.");
                    File.Delete(link);
                }
                Require(!Directory.EnumerateFileSystemEntries(fixture).Any(path => Path.GetFileName(path).StartsWith(".tereditor-transfer-", StringComparison.Ordinal)), "Completed and refused transfers leave no staging folders.");
            }
        }
        finally { await server.StopAsync(); }
        Console.WriteLine("PASS file drop host: direct/remote uploads, binary and empty folders, copy/move, containment, collisions, private attachments and cancellation");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or Tereditor.Host.Protocol.RpcException) { return; }
        throw new InvalidOperationException("An invalid transfer was accepted.");
    }

    private static void Deactivate(Window window)
    {
        var platform = window.PlatformImpl!;
        ((Action)platform.GetType().GetProperty("Deactivated")!.GetValue(platform)!)();
        Dispatcher.UIThread.RunJobs();
        Require(!window.IsActive, "Deactivating the headless window must clear IsActive.");
    }

    private static void Activate(Window window)
    {
        var platform = window.PlatformImpl!;
        ((Action)platform.GetType().GetProperty("Activated")!.GetValue(platform)!)();
        Dispatcher.UIThread.RunJobs();
        Require(window.IsActive, "Activating the headless window must restore IsActive.");
    }

    private static Point RowPoint(E2eWorkspace app, string path)
    {
        var row = app.FileRow(path);
        row.BringIntoView();
        app.Window.UpdateLayout();
        return row.TranslatePoint(new Point(Math.Max(60, row.Bounds.Width / 2), row.Bounds.Height / 2), app.Window)!.Value;
    }

    internal static void WorkbenchDrops(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "file-drop-ui"));
        Until(() => app.Window.IsActive);
        var source = new WorkbenchWindow.WorkspaceFileDrag(app.Workbench, app.Root, "notes.txt");
        var initialStorage = app.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(Path.Combine(app.Root, "notes.txt")));
        Until(() => initialStorage.IsCompleted);
        var nativeFile = initialStorage.GetAwaiter().GetResult()!;
        using var data = WorkbenchWindow.CreateWorkspaceFileData(source, nativeFile);
        Require(data.Items.Count == 1 && ReferenceEquals(data.Items[0].TryGetValue(WorkbenchWindow.WorkspaceFileFormat), source)
            && ReferenceEquals(data.Items[0].TryGetFile(), nativeFile) && data.TryGetFiles()!.Single().Path == nativeFile.Path,
            "One local file must supply its internal reference and native file URL on the same drag item.");
        using var remoteData = WorkbenchWindow.CreateWorkspaceFileData(source, null);
        Require(remoteData.Items.Count == 1 && ReferenceEquals(remoteData.TryGetValue(WorkbenchWindow.WorkspaceFileFormat), source)
            && remoteData.Items[0].Formats.Any(format => format.Kind != DataFormatKind.InProcess)
            && remoteData.TryGetText() == "notes.txt" && !remoteData.Formats.Contains(DataFormat.File),
            "Remote or unavailable local files need a native text representation without claiming a client-local file URL.");

        // A stray internal drop that did not originate from an active drag session must be refused.
        var folder = app.FileRow("styles");
        var strayOver = new DragEventArgs(DragDrop.DragOverEvent, data, folder, new Point(60, 12), KeyModifiers.None);
        folder.RaiseEvent(strayOver);
        Require(strayOver.DragEffects == DragDropEffects.None, "A stray Files drop with no active drag session must offer no drop effect.");
        folder.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, folder, new Point(60, 12), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        Require(File.Exists(Path.Combine(app.Root, "notes.txt")) && !File.Exists(Path.Combine(app.Root, "styles", "notes.txt")),
            "A stray Files drop with no active drag session must not move files.");

        // Real drag from Files tree: single-file move, duplicate-release rejection, and copy with platform modifier.
        void PerformDrag(string sourcePath, Func<DataTransfer, DragDropEffects> duringDrag)
        {
            var ran = false;
            app.Window.StartFileDrag = (_, payload, _) =>
            {
                ran = true;
                return Task.FromResult(duringDrag(payload));
            };
            try
            {
                var at = RowPoint(app, sourcePath);
                app.Window.MouseMove(at); Dispatcher.UIThread.RunJobs();
                app.Window.MouseDown(at, MouseButton.Left);
                app.Window.MouseMove(at + new Vector(20, 0), RawInputModifiers.LeftMouseButton);
                Until(() => ran);
                app.Window.MouseUp(at + new Vector(20, 0), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            finally { app.Window.StartFileDrag = null; }
        }

        PerformDrag("notes.txt", payload =>
        {
            var stylesRow = app.FileRow("styles");
            var over = new DragEventArgs(DragDrop.DragOverEvent, payload, stylesRow, new Point(60, 12), KeyModifiers.None);
            stylesRow.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.Move, "A live tree drag offers move by default.");
            stylesRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, stylesRow, new Point(60, 12), KeyModifiers.None));
            // A duplicate release after the drop already consumed the drag session must be ignored.
            var duplicateOver = new DragEventArgs(DragDrop.DragOverEvent, payload, stylesRow, new Point(60, 12), KeyModifiers.None);
            stylesRow.RaiseEvent(duplicateOver);
            Require(duplicateOver.DragEffects == DragDropEffects.None, "Once dropped, the drag session is spent and offers no further drop.");
            return DragDropEffects.Move;
        });
        Until(() => File.Exists(Path.Combine(app.Root, "styles", "notes.txt")));
        Require(!File.Exists(Path.Combine(app.Root, "notes.txt")), "The tree's live drag drop must perform the move.");
        Until(() => !app.Window.GetVisualDescendants().OfType<Tereditor.UI.Panels.FileTransferProgress>().Any(progress => progress.Busy));

        Until(() => app.Find<DrawnTree>("FilesTree").Rows.Any(node => node.Tag is ProjectFile { Path: "styles/notes.txt" }));
        var copyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control;
        PerformDrag("styles/notes.txt", payload =>
        {
            var themesRow = app.FileRow("themes");
            var over = new DragEventArgs(DragDrop.DragOverEvent, payload, themesRow, new Point(60, 12), copyModifier);
            themesRow.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.Copy, "The platform modifier offers copy.");
            themesRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, themesRow, new Point(60, 12), copyModifier));
            return DragDropEffects.Copy;
        });
        Until(() => File.Exists(Path.Combine(app.Root, "themes", "notes.txt")));
        Require(File.Exists(Path.Combine(app.Root, "styles", "notes.txt")), "Copy must preserve the tree source.");
        Until(() => !app.Window.GetVisualDescendants().OfType<Tereditor.UI.Panels.FileTransferProgress>().Any(progress => progress.Busy));

        StrayDropsAndFolderMove(app, PerformDrag);

        using var moved = WorkbenchWindow.CreateWorkspaceFileData(new(app.Workbench, app.Root, "styles/notes.txt"), null);
        var storage = app.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(Path.Combine(app.Root, "styles", "notes.txt")));
        Until(() => storage.IsCompleted);
        using var external = new DataTransfer();
        external.Add(DataTransferItem.CreateFile(storage.GetAwaiter().GetResult()!));
        var read = WorkbenchWindow.ReadDroppedFilesAsync([storage.GetAwaiter().GetResult()!], CancellationToken.None);
        Until(() => read.IsCompleted);
        Require(read.GetAwaiter().GetResult() is [{ Path: "notes.txt", IsDirectory: false }] && read.Result[0].Data.SequenceEqual(File.ReadAllBytes(Path.Combine(app.Root, "styles", "notes.txt"))), "External drops read storage bytes off the dispatcher.");

        var backend = new RecordingTerminal();
        using var terminal = new TerminalView(_ => backend, new(app.Root, "drop-probe", "", "drop-client"));
        var receiver = new Border();
        var attached = new List<string>();
        var accepts = true;
        receiver.SetValue(FileDrop.AcceptsProperty, () => accepts);
        receiver.SetValue(FileDrop.AttachProperty, paths => attached.AddRange(paths));
        terminal.Accessories.Children.Add(receiver);
        app.Window.WireTerminalFileDrop(terminal);
        var window = new Window { Content = terminal, Width = 400, Height = 200 };
        window.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            var over = new DragEventArgs(DragDrop.DragOverEvent, moved, terminal, new Point(30, 30), KeyModifiers.None);
            terminal.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.Copy && terminal.FindControl<Border>("FileDropHighlight")!.IsVisible, "An agent accepts references and highlights the surface.");
            terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, moved, terminal, new Point(30, 30), KeyModifiers.None));
            Require(attached.SequenceEqual([Path.Combine(app.Root, "styles/notes.txt")]) && backend.Writes.Count == 0, "A terminal routes host references to the plugin without submitting a prompt.");
            terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, external, terminal, new Point(30, 30), KeyModifiers.None));
            Require(attached.Count == 2 && attached[1] == Path.Combine(app.Root, "styles", "notes.txt"), "A native external file is shared directly with a local agent.");
            accepts = false;
            terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, moved, terminal, new Point(30, 30), KeyModifiers.None));
            Require(attached.Count == 2, "An accessory for an inactive agent cannot accept files.");
            // With no agent the terminal is a plain shell: a workspace file is pasted quoted, with a space and no Enter; an external file is refused.
            var shellPath = WorkbenchWindow.ShellQuotePath(Path.Combine(app.Root, "styles/notes.txt")) + " ";
            Require(backend.Writes.SequenceEqual([shellPath]) && !shellPath.Contains('\n'), "A plain shell takes the workspace file's path as quoted text: " + string.Join("|", backend.Writes));
            backend.Writes.Clear();
            terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, external, terminal, new Point(30, 30), KeyModifiers.None));
            Require(backend.Writes.Count == 0, "A plain shell takes no external file, which has no host path.");
            accepts = true; backend.Displace(); Dispatcher.UIThread.RunJobs();
            Until(() => terminal.IsWatching);
            terminal.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, moved, terminal, new Point(30, 30), KeyModifiers.None));
            Require(attached.Count == 2, "A watching terminal cannot accept attachments or take over through a drop.");
        }
        finally { window.Close(); }
        AttachButton(app);
        Console.WriteLine("PASS workbench file drops: routed tree move/copy, stray-drop rejection, folder confirmation and undo, agent callbacks, highlight, inactive agent and watcher rejection");
    }

    private static void StrayDropsAndFolderMove(E2eWorkspace app, Action<string, Func<DataTransfer, DragDropEffects>> performDrag)
    {
        // Mirrors the reported macOS screenshot incident: a source folder ("Language") and a sibling target ("obj").
        Directory.CreateDirectory(Path.Combine(app.Root, "Language"));
        File.WriteAllText(Path.Combine(app.Root, "Language", "sample.cs"), "// file\n");
        Directory.CreateDirectory(Path.Combine(app.Root, "obj"));
        Until(() => app.Find<DrawnTree>("FilesTree").Rows.Any(node => node.Tag is ProjectFile { Path: "Language" })
            && app.Find<DrawnTree>("FilesTree").Rows.Any(node => node.Tag is ProjectFile { Path: "obj" }));

        var starts = 0;
        app.Window.StartFileDrag = (_, _, _) => { starts++; return Task.FromResult(DragDropEffects.None); };
        try
        {
            // 1. Deactivated window (e.g. macOS Cmd+Shift+4 overlay active): pressing and dragging over Language starts no drag.
            var at = RowPoint(app, "Language");
            Deactivate(app.Window);
            app.Window.MouseMove(at); Dispatcher.UIThread.RunJobs();
            app.Window.MouseDown(at, MouseButton.Left);
            app.Window.MouseMove(at + new Vector(24, 24), RawInputModifiers.LeftMouseButton);
            app.Window.MouseUp(at + new Vector(24, 24), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(starts == 0 && Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
                "A press and drag over an inactive window must never start a Files drag.");
            Activate(app.Window);

            // 2. Press on active window, then window loses activation before threshold (system overlay takes over): no drag starts.
            app.Window.MouseMove(at); Dispatcher.UIThread.RunJobs();
            app.Window.MouseDown(at, MouseButton.Left);
            Deactivate(app.Window);
            app.Window.MouseMove(at + new Vector(24, 24), RawInputModifiers.LeftMouseButton);
            app.Window.MouseUp(at + new Vector(24, 24), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(starts == 0, "Window deactivation must cancel a pending Files drag.");
            Activate(app.Window);

            // 3. Stray move with left button pressed and no prior press on this window starts no drag.
            app.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
            app.Window.MouseMove(at + new Vector(24, 24), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Require(starts == 0, "A move without a prior press on this window must never start a Files drag.");
        }
        finally { app.Window.StartFileDrag = null; }

        // 4. Window deactivates mid-drag before release: DragOver offers None and Drop moves nothing.
        performDrag("Language", payload =>
        {
            var objRow = app.FileRow("obj");
            Deactivate(app.Window);
            var over = new DragEventArgs(DragDrop.DragOverEvent, payload, objRow, new Point(60, 12), KeyModifiers.None);
            objRow.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.None, "After window deactivation an active Files drag must offer no drop.");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, objRow, new Point(60, 12), KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
            Activate(app.Window);
            return DragDropEffects.None;
        });
        Require(Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
            "Deactivating the window mid-drag must cancel the drop and leave Language untouched.");

        // 5. Escape pressed mid-drag before release: DragOver offers None and Drop moves nothing.
        performDrag("Language", payload =>
        {
            var objRow = app.FileRow("obj");
            app.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            app.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            var over = new DragEventArgs(DragDrop.DragOverEvent, payload, objRow, new Point(60, 12), KeyModifiers.None);
            objRow.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.None, "After Escape an active Files drag must offer no drop.");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, objRow, new Point(60, 12), KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
            return DragDropEffects.None;
        });
        Require(Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
            "Pressing Escape mid-drag must cancel the drop and leave Language untouched.");

        // 6. A stray DropEvent raised after the drag already ended (e.g. a release that did not come from that drag) moves nothing.
        WorkbenchWindow.WorkspaceFileDrag? staleDrag = null;
        performDrag("Language", payload => { staleDrag = payload.TryGetValue(WorkbenchWindow.WorkspaceFileFormat); return DragDropEffects.None; });
        Require(staleDrag is not null && staleDrag.Session is { IsLive: false }, "Completing a drag must end its drag session.");
        using (var stalePayload = WorkbenchWindow.CreateWorkspaceFileData(staleDrag!, null))
        {
            var objRow = app.FileRow("obj");
            var over = new DragEventArgs(DragDrop.DragOverEvent, stalePayload, objRow, new Point(60, 12), KeyModifiers.None);
            objRow.RaiseEvent(over);
            Require(over.DragEffects == DragDropEffects.None, "A completed drag session must never accept a stray DragOver.");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, stalePayload, objRow, new Point(60, 12), KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
        }
        Require(Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
            "A stray release after a drag ended must never move a folder.");

        // 7. Intentional folder move by drag asks for confirmation first; Cancel leaves it untouched.
        performDrag("Language", payload =>
        {
            var objRow = app.FileRow("obj");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, objRow, new Point(60, 12), KeyModifiers.None));
            return DragDropEffects.Move;
        });
        var confirm = WorkspaceFixture.Dialog(app);
        Require(confirm.Title == "Move Language?" &&
            WorkspaceFixture.Named<TextBlock>(confirm, "DialogExplanation").Text == "Move Language into obj?",
            "Moving a folder by drag must ask for confirmation naming source and destination.");
        Require(Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
            "The folder must not move before the user confirms.");
        app.Click(confirm.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: "Cancel" }));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());
        Require(Directory.Exists(Path.Combine(app.Root, "Language")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")),
            "Canceling folder move confirmation must keep Language in place.");

        // 8. Confirming the folder move relocates it and offers an Undo toast that moves it back.
        performDrag("Language", payload =>
        {
            var objRow = app.FileRow("obj");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, objRow, new Point(60, 12), KeyModifiers.None));
            return DragDropEffects.Move;
        });
        confirm = WorkspaceFixture.Dialog(app);
        app.Click(WorkspaceFixture.Named<Button>(confirm, "FileDropMoveFolderConfirm"));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && File.Exists(Path.Combine(app.Root, "obj", "Language", "sample.cs")));
        Require(!Directory.Exists(Path.Combine(app.Root, "Language")), "Confirming folder move must relocate the folder.");
        Until(() => app.Window.Toasts.Items.Any(toast => toast.Message == "Moved Language into obj" && toast.Action?.Label == "Undo"));
        var undoToast = app.Window.Toasts.Items.Last(toast => toast.Message == "Moved Language into obj");
        var undoTask = undoToast.Action!.RunAsync!();
        Until(() => undoTask.IsCompleted);
        undoTask.GetAwaiter().GetResult();
        Until(() => File.Exists(Path.Combine(app.Root, "Language", "sample.cs")) && !Directory.Exists(Path.Combine(app.Root, "obj", "Language")));

        // 9. Copying a folder by drag (platform copy modifier) needs no destructive confirmation and keeps the source.
        var copyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control;
        performDrag("Language", payload =>
        {
            var objRow = app.FileRow("obj");
            objRow.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, payload, objRow, new Point(60, 12), copyModifier));
            return DragDropEffects.Copy;
        });
        Until(() => File.Exists(Path.Combine(app.Root, "obj", "Language", "sample.cs")));
        Require(File.Exists(Path.Combine(app.Root, "Language", "sample.cs")) && !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(),
            "Copying a folder by drag must preserve the source without a move confirmation.");
        Until(() => !app.Window.GetVisualDescendants().OfType<Tereditor.UI.Panels.FileTransferProgress>().Any(progress => progress.Busy));
    }

    // The phone's Attach button and share target: picked or shared bytes are uploaded, never shared by client path.
    private static void AttachButton(E2eWorkspace app)
    {
        var backend = new RecordingTerminal();
        using var terminal = new TerminalView(_ => backend, new(app.Root, "attach-probe", "", "attach-client"));
        var receiver = new Border();
        var attached = new List<string>();
        var runsAgent = false;
        receiver.SetValue(FileDrop.AcceptsProperty, () => runsAgent);
        receiver.SetValue(FileDrop.AttachProperty, paths => attached.AddRange(paths));
        terminal.Accessories.Children.Add(receiver);
        // A real picker result: even with a client-local path, the button uploads rather than sharing that path.
        var source = Path.Combine(Path.GetDirectoryName(app.Root)!, "picked", "screenshot.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        byte[] bytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        File.WriteAllBytes(source, bytes);
        var lookup = app.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(source));
        Until(() => lookup.IsCompleted);
        var picked = lookup.GetAwaiter().GetResult()!;
        var picks = 0;
        app.Window.AttachButtons = true;
        app.Window.PickAttachments = () => { picks++; return Task.FromResult<IReadOnlyList<IStorageItem>>([picked]); };
        // Host browsing: a sibling folder the client cannot read, and a file beside the workspace.
        var outside = Path.GetDirectoryName(app.Root)!;
        var locked = Path.Combine(outside, "locked-folder");
        Directory.CreateDirectory(locked);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(locked, UnixFileMode.None);
        app.Window.PickWorkspaceFile = () => Task.FromResult<string?>("styles/notes.txt");
        app.Window.WireTerminalFileDrop(terminal);
        var window = new Window { Content = terminal, Width = 400, Height = 200 };
        window.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            var attach = terminal.Accessories.Children.OfType<Button>().Single(button => button.Name == "TerminalAttach");
            Require(!attach.IsVisible && terminal.AcceptsAttachments?.Invoke() == false, "A plain shell (no running agent) hides Attach and refuses shares.");
            runsAgent = true;
            terminal.Accessories.Children.Add(new Border()); Dispatcher.UIThread.RunJobs();
            Require(attach.IsVisible, "A running agent session that accepts files shows Attach.");
            var menu = attach.ContextMenu!;
            Require(menu.Name == "TerminalAttachMenu" && menu.Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(["TerminalAttachUpload", "TerminalAttachHostPath", "TerminalAttachWorkspace"]),
                "The Attach menu offers exactly upload, host path and workspace file.");
            MenuItem Item(string name) => menu.Items.OfType<MenuItem>().Single(item => item.Name == name);
            Require(menu.Items.OfType<MenuItem>().All(item => item.Header is string label && label.EndsWith('…')),
                "Every Attach item opens a picker or a browser, so each label ends with an ellipsis.");
            Item("TerminalAttachUpload").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Until(() => attached.Count == 1);
            Require(picks == 1 && attached[0] != source && File.ReadAllBytes(attached[0]).SequenceEqual(bytes) && backend.Writes.Count == 0,
                "A picked file is uploaded to the host and its host path inserted without submitting the prompt.");
            Item("TerminalAttachHostPath").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var browser = WorkspaceFixture.Dialog(app, "PathBrowserDialog");
            TextBlock Location() => browser.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "PathBrowserLocation");
            TextBlock Status() => browser.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "PathBrowserStatus");
            Button Find(string name, string? tag = null)
            {
                Until(() => browser.GetVisualDescendants().OfType<Button>().Any(button => button.Name == name && (tag is null || Equals(button.Tag, tag))));
                return browser.GetVisualDescendants().OfType<Button>().First(button => button.Name == name && (tag is null || Equals(button.Tag, tag)));
            }
            void Press(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
            Until(() => Location().Text == app.Root);
            Require(Find("PathBrowserHome").IsVisible && Find("PathBrowserUp").IsEnabled, "The host browser starts at the workspace root with Up and Home.");
            Press(Find("PathBrowserUp"));
            Until(() => Location().Text == outside);
            Press(Find("PathBrowserFolder", locked));
            // Root reads the locked folder, so no error comes; the move into it must still have landed before the next look.
            Until(() => Location().Text == locked && (Status().Text?.StartsWith("Couldn't open this folder", StringComparison.Ordinal) == true || OperatingSystem.IsWindows() || Environment.UserName == "root"));
            Require(Location().Text == locked && Find("PathBrowserUp").IsEnabled, "An unreadable host folder shows its error inline and Up still leads out.");
            Press(Find("PathBrowserHome"));
            Until(() => Location().Text == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            Press(Find("PathBrowserUp"));
            Until(() => Location().Text != Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            Press(Find("PathBrowserHome"));
            Until(() => Location().Text == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            // Navigate back to the workspace by folders, then pick a file inside it.
            browser.Dismiss(null); Dispatcher.UIThread.RunJobs();
            Item("TerminalAttachHostPath").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            browser = WorkspaceFixture.Dialog(app, "PathBrowserDialog");
            Until(() => Location().Text == app.Root);
            Press(Find("PathBrowserFolder", WorkbenchWindow.HostChild(app.Root, "styles")));
            Until(() => Location().Text == WorkbenchWindow.HostChild(app.Root, "styles"));
            Press(Find("PathBrowserFile", WorkbenchWindow.HostChild(WorkbenchWindow.HostChild(app.Root, "styles"), "notes.txt")));
            Until(() => attached.Count == 2);
            Require(attached[1] == Path.Combine(app.Root, "styles", "notes.txt") && backend.Writes.Count == 0 && File.Exists(attached[1]),
                "A browsed host file's absolute path is inserted unsent and without uploading.");
            Item("TerminalAttachWorkspace").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Until(() => attached.Count == 3);
            Require(attached[2] == Path.Combine(app.Root, "styles/notes.txt") && backend.Writes.Count == 0,
                "A workspace file is inserted like a dragged workspace file, unsent.");
            attached.RemoveRange(1, 2);

            Tereditor.UI.Terminal.SharedAttachments.Add([new("shared.png", false, [9, 8, 7])]);
            Dispatcher.UIThread.RunJobs();
            Require(attached.Count == 1 && Tereditor.UI.Terminal.SharedAttachments.HasPending, "A share waits while no agent terminal of the shown workspace is mounted.");
            Tereditor.UI.Terminal.SharedAttachments.Take();

            backend.Displace(); Dispatcher.UIThread.RunJobs();
            Until(() => terminal.IsWatching);
            terminal.Accessories.Children.Add(new Border()); Dispatcher.UIThread.RunJobs();
            Require(!attach.IsVisible && terminal.AcceptsAttachments?.Invoke() == false, "A watching terminal hides Attach and refuses attachments.");
            attach.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(picks == 1 && attached.Count == 1, "A watching terminal never opens the picker or attaches.");
        }
        finally
        {
            window.Close(); app.Window.AttachButtons = false; app.Window.PickAttachments = null; app.Window.PickWorkspaceFile = null;
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Console.WriteLine("PASS attach button: hidden without a running agent, three-option menu, upload, host browse (up/home/error/pick) and workspace file inserted unsubmitted, share queued without an agent, watcher rejected");
    }

    internal sealed class RecordingTerminal : ITerminalBackend
    {
        private readonly TaskCompletionSource detached = new();
        public Control View { get; } = new Border();
        public Task Started => Task.CompletedTask;
        public Task<int> Exited { get; } = new TaskCompletionSource<int>().Task;
        public Task Detached => detached.Task;
        public bool Yielded => Watching;
        public bool Watching { get; private set; }
        internal List<string> Writes { get; } = [];
        internal void Displace() { Watching = true; detached.TrySetResult(); }
        public ValueTask<bool> IsBusyAsync() => ValueTask.FromResult(false);
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public void FocusTerminal() { }
        public void Write(string data) => Writes.Add(data);
        public string ReadScreen() => "";
        public void SetAgentNewline(bool enabled) { }
        public void Dispose() { }
    }

    internal static void Gestures()
    {
        var tree = new DrawnTree { Width = 400, Height = 200 };
        var activated = 0; var dragged = 0;
        var entry = new DrawnTreeEntry("notes.txt", "notes.txt") { Activate = _ => activated++ };
        Func<DrawnTreeDrag, Task>? customDrag = null;
        tree.Drag = async drag =>
        {
            if (customDrag is not null) { await customDrag(drag); return; }
            if (drag.BeginNativeDrag()) dragged++;
        };
        tree.SetRoots([entry]);
        var window = new Window { Width = 400, Height = 200, Content = tree };
        window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Until(() => window.IsActive);
        try
        {
            // Normal click opens on release without dragging.
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            Require(activated == 0 && tree.IsDragPending, "A draggable file must not open on press.");
            window.MouseUp(new Point(100, 12), MouseButton.Left);
            Require(activated == 1 && dragged == 0 && !tree.IsDragPending, "A normal click still opens a file.");

            // Dragging past threshold with left button down starts a drag without opening.
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            window.MouseMove(new Point(130, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(130, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "Dragging begins after a threshold without opening the file.");

            // A stray PointerMoved with left button down and no prior press on this window starts nothing.
            window.MouseMove(new Point(100, 12), RawInputModifiers.LeftMouseButton);
            window.MouseMove(new Point(160, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(160, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "Moving with left button down without a real press on this window must not start a drag.");

            // A press while the window is inactive neither arms a drag nor opens the row.
            Deactivate(window);
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            Require(!tree.IsDragPending, "An inactive window must not arm a drag.");
            window.MouseMove(new Point(140, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(140, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "Pressing and dragging on an inactive window must not drag or activate.");
            Activate(window);

            // Losing activation before threshold cancels the pending drag.
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            Require(tree.IsDragPending, "Press on an active window arms the pending drag.");
            Deactivate(window);
            Require(!tree.IsDragPending, "Window deactivation must cancel a pending drag.");
            window.MouseMove(new Point(140, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(140, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "After deactivation, moving and releasing must not drag or activate.");
            Activate(window);

            // Pressing Escape cancels a pending drag.
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            Require(tree.IsDragPending, "Press arms pending drag before Escape.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Require(!tree.IsDragPending, "Escape must cancel a pending drag.");
            window.MouseMove(new Point(140, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(140, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "After Escape, moving and releasing must not drag or activate.");

            // A missed PointerReleased (seen as a PointerMoved with left button up) cancels the pending drag so a later left-button move cannot hijack it.
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            Require(tree.IsDragPending, "Press arms pending drag before missed release.");
            window.MouseMove(new Point(102, 12), RawInputModifiers.None);
            Require(!tree.IsDragPending, "Seeing the left button released during move must cancel the pending drag.");
            window.MouseMove(new Point(140, 12), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(140, 12), MouseButton.Left);
            Require(dragged == 1 && activated == 1, "A later left-button drag after a missed release must not start a stale drag.");

            // Losing pointer capture cancels a pending drag (e.g. a system overlay or popup taking capture).
            IPointer? realPointer = null;
            void CapturePointer(object? _, PointerPressedEventArgs e) => realPointer = e.Pointer;
            window.AddHandler(InputElement.PointerPressedEvent, CapturePointer, RoutingStrategies.Tunnel, handledEventsToo: true);
            try
            {
                window.MouseDown(new Point(100, 12), MouseButton.Left);
                Require(tree.IsDragPending && realPointer is not null, "Press arms pending drag and captures the pointer.");
                realPointer!.Capture(tree);
                Require(!tree.IsDragPending, "Losing pointer capture must cancel a pending drag.");
                window.MouseMove(new Point(140, 12), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(140, 12), MouseButton.Left);
                Require(dragged == 1 && activated == 1, "After pointer capture loss, moving and releasing must not drag or activate.");
            }
            finally { window.RemoveHandler(InputElement.PointerPressedEvent, CapturePointer); }
            var activatedAfterCapture = activated;
            // Real capture loss: capture by another control during async prep before BeginNativeDrag.
            var releaseGate = new TaskCompletionSource();
            var beganNative = true;
            customDrag = async drag =>
            {
                await releaseGate.Task;
                beganNative = drag.BeginNativeDrag();
                if (beganNative) dragged++;
            };
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            window.MouseMove(new Point(130, 12), RawInputModifiers.LeftMouseButton);
            Require(tree.IsDragging, "Moving past threshold enters the pre-native drag phase.");
            // Release button while async lookup is still in flight (before BeginNativeDrag).
            window.MouseUp(new Point(130, 12), MouseButton.Left);
            releaseGate.SetResult();
            Dispatcher.UIThread.RunJobs();
            Require(!beganNative && dragged == 1 && !tree.IsDragging, "Releasing the mouse during async drag prep must cancel before native drag starts.");

            // Deactivating during async prep before BeginNativeDrag also aborts native drag start.
            var deactivateGate = new TaskCompletionSource();
            beganNative = true;
            customDrag = async drag =>
            {
                await deactivateGate.Task;
                beganNative = drag.BeginNativeDrag();
                if (beganNative) dragged++;
            };
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            window.MouseMove(new Point(130, 12), RawInputModifiers.LeftMouseButton);
            Deactivate(window);
            deactivateGate.SetResult();
            Dispatcher.UIThread.RunJobs();
            Require(!beganNative && dragged == 1 && !tree.IsDragging, "Deactivating during async drag prep must cancel before native drag starts.");
            window.MouseUp(new Point(130, 12), MouseButton.Left);
            Activate(window);

            // Losing pointer capture during async prep before BeginNativeDrag aborts native drag start.
            var captureGate = new TaskCompletionSource();
            beganNative = true;
            customDrag = async drag =>
            {
                drag.Trigger.Pointer.Capture(tree);
                await captureGate.Task;
                beganNative = drag.BeginNativeDrag();
                if (beganNative) dragged++;
            };
            window.MouseDown(new Point(100, 12), MouseButton.Left);
            window.MouseMove(new Point(130, 12), RawInputModifiers.LeftMouseButton);
            captureGate.SetResult();
            Dispatcher.UIThread.RunJobs();
            Require(!beganNative && dragged == 1 && !tree.IsDragging, "Losing pointer capture before native drag starts must cancel the drag.");
            window.MouseUp(new Point(130, 12), MouseButton.Left);
            customDrag = null;
            Require(activated == activatedAfterCapture, "Canceled drags must not spuriously activate the row.");

            Require(!WorkbenchWindow.CanDropPath("src", "src/nested") && !WorkbenchWindow.CanDropPath("src/file", "src") && WorkbenchWindow.CanDropPath("src/file", "other"), "Self and descendant destinations are rejected.");
            Require(WorkbenchWindow.CanTransferPath("src/file", "src/copy") && !WorkbenchWindow.CanTransferPath("src\\folder", "src/folder/child"),
                "An explicit destination can change the name, while mixed path separators must not bypass descendant rejection.");
            var quoted = TerminalFacts.QuoteAttachPath("folder/é file with space\n.txt");
            Require(quoted.StartsWith('"') && quoted.Contains('é') && !quoted.Contains('\n') && quoted.EndsWith('"'), "Unsafe prompt path characters must be quoted without literal newlines.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS file drag gestures: deferred activation, threshold, stray-gesture cancellation, destination rules and prompt quoting");
    }
}