using System.Text;

using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.UI;
using Tereditor.UI.Editor;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>
/// tereditor's own writes never read as a change on disk, and a real one still does. The watcher, reads and save
/// acknowledgements go through gates in <see cref="E2E.E2eHost"/>, so each interleaving is forced, not hoped for.
/// </summary>
internal static class DiskChangeChecks
{
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    // Bounded: runs the dispatcher, timers included, until the condition holds; the watcher's debounce timer is the only
    // real time it waits for.
    private static void Pump(Func<bool> done, string what)
    {
        var deadline = Awake.Now.AddSeconds(20);
        while (!done() && Awake.Now < deadline)
        {
            using var slice = new CancellationTokenSource(10);
            Dispatcher.UIThread.MainLoop(slice.Token);
        }
        Dispatcher.UIThread.RunJobs();
        Require(done(), "Timed out waiting for " + what + ".");
    }

    private static T Await<T>(Task<T> task, string what) { Pump(() => task.IsCompleted, what); return task.GetAwaiter().GetResult(); }
    private static void Await(Task task, string what) { Pump(() => task.IsCompleted, what); task.GetAwaiter().GetResult(); }

    private sealed class Fixture : IDisposable
    {
        internal required string Root { get; init; }
        internal required E2E.E2eHost Host { get; init; }
        internal required System.Threading.Channels.ChannelWriter<WorkspaceFileChanges> Watch { get; init; }
        internal required WorkbenchWindow Window { get; init; }

        internal string Disk(string name) => File.ReadAllText(Path.Combine(Root, name));
        internal void WriteExternally(string name, string text) => File.WriteAllText(Path.Combine(Root, name), text);

        internal CodeDocumentView Open(string name)
        {
            var opening = Window.OpenDocumentAsync(name, true);
            Pump(() => opening.IsCompleted, "opening " + name);
            opening.GetAwaiter().GetResult();
            Pump(() => View(name) is not null, "the editor of " + name);
            return View(name)!;
        }

        internal CodeDocumentView? View(string name) => Window.GetLogicalDescendants().OfType<CodeDocumentView>()
            .FirstOrDefault(view => view.FilePath == name && !view.IsDisposed);

        internal static void Type(CodeDocumentView view, string text)
        {
            view.Editor.ReplaceRange(view.Editor.Text.Length, 0, text);
            Dispatcher.UIThread.RunJobs();
            Require(view.Editor.IsModified, "Typing must leave unsaved edits.");
        }

        internal static void Save(CodeDocumentView view)
        {
            var error = Await(view.TrySaveAsync(), "a save");
            Require(error is null, "The save failed: " + error?.Message);
        }

        // Reports a batch of changed paths and waits until the open documents among them were read and judged
        // (count of applied reads; a stale read and its re-read count twice).
        internal void Report(int reads, params string[] paths)
        {
            var before = Window.DocumentRereads;
            Watch.TryWrite(new WorkspaceFileChanges(paths));
            Pump(() => Window.DocumentRereads >= before + reads, $"{reads} document read(s) after a change to {string.Join(", ", paths)}");
        }

        public void Dispose()
        {
            foreach (var view in Window.GetLogicalDescendants().OfType<CodeDocumentView>()) view.Editor.MarkSaved();
            Window.Close();
        }
    }

    private static Fixture Start(string root, params (string Name, byte[] Bytes)[] files)
    {
        Directory.CreateDirectory(root);
        foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(root, name), bytes);
        var host = new E2E.E2eHost(new LocalProjectAdapter(new ProjectServices(root)));
        var watch = host.FeedWatch();
        var window = new WorkbenchWindow(host, root, new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        window.Show();
        Pump(() => window.WorkspaceMounted, "the workspace to mount");
        return new() { Root = root, Host = host, Watch = watch, Window = window };
    }

    private static (string, byte[]) Text(string name, string text) => (name, Encoding.UTF8.GetBytes(text));

    internal static void Run(string fixtures)
    {
        OwnSaveThenTyping(Path.Combine(fixtures, "disk-own-save"));
        EventDuringSave(Path.Combine(fixtures, "disk-event-during-save"));
        StaleReadAfterNewerSave(Path.Combine(fixtures, "disk-stale-read"));
        AtomicSaveAndBytes(Path.Combine(fixtures, "disk-atomic-bytes"));
        ExternalEdits(Path.Combine(fixtures, "disk-external"));
        Console.WriteLine("PASS disk changes: tereditor's own saves never warn, real external edits still do");
    }

    // The user's report: save, keep typing, then the watcher event for that save arrives. The window compared the
    // read with the hash from when the file was opened, which a save never updated, so the dirty buffer was flagged.
    private static void OwnSaveThenTyping(string root)
    {
        using var app = Start(root, Text("a.txt", "one\n"));
        var view = app.Open("a.txt");
        Fixture.Type(view, "two\n");
        Fixture.Save(view);
        Require(app.Disk("a.txt") == "one\ntwo\n", "The save did not write the buffer.");
        Fixture.Type(view, "three\n");
        app.Report(1, "a.txt");
        Require(!view.ChangedOnDisk && view.Editor.Text == "one\ntwo\nthree\n" && view.Editor.IsModified,
            "The watcher event for our own save, read after more typing, must not say the file changed on disk.");
        // A clean buffer after a save, then typing, then an unrelated rescan of the same file: still nothing.
        Fixture.Save(view);
        app.Report(1, "a.txt");
        Require(!view.Editor.IsModified && view.Editor.Text == "one\ntwo\nthree\n", "Our own save must not reload or dirty a clean buffer.");
        Fixture.Type(view, "four\n");
        app.Report(1, "a.txt");
        app.Report(1, "a.txt");
        Require(!view.ChangedOnDisk, "Repeated events for our own save must not warn once the buffer has new edits.");
        // A save after all that is not refused as a conflict either.
        Fixture.Save(view);
        Require(app.Disk("a.txt") == "one\ntwo\nthree\nfour\n", "The later save did not write.");
        Console.WriteLine("PASS disk changes: our own save's event, read after more typing, does not warn");
    }

    // A slow host acknowledges the save after its watcher already reported the write, and the user typed meanwhile.
    private static void EventDuringSave(string root)
    {
        using var app = Start(root, Text("b.txt", "base\n"));
        var view = app.Open("b.txt");
        Fixture.Type(view, "mine\n");
        var ack = app.Host.HoldSaveAck();
        var written = app.Host.SavesWritten;
        var saving = view.TrySaveAsync();
        Pump(() => app.Host.SavesWritten > written, "the held save to write");
        Fixture.Type(view, "more\n");
        // Read while the save is unacknowledged: judged stale, read again once the save ends.
        app.Report(1, "b.txt");
        Require(!view.ChangedOnDisk, "A read during our own save must not warn.");
        var reads = app.Window.DocumentRereads;
        ack.SetResult();
        Require(Await(saving, "the save to finish") is null, "The held save failed.");
        Pump(() => app.Window.DocumentRereads > reads, "the read after the save ended");
        Require(!view.ChangedOnDisk && view.Editor.Text == "base\nmine\nmore\n" && view.Editor.IsModified,
            "Our own save's event that arrived before its acknowledgement must not warn, and the newer typing stays.");
        Console.WriteLine("PASS disk changes: an event that arrives before our save's acknowledgement does not warn");
    }

    // An older read (taken before our newer save) is applied after that save finished.
    private static void StaleReadAfterNewerSave(string root)
    {
        using var app = Start(root, Text("c.txt", "v0\n"));
        var view = app.Open("c.txt");
        Fixture.Type(view, "v1\n");
        Fixture.Save(view);
        var gate = app.Host.Hold("c.txt");
        var held = app.Host.HeldReads;
        var before = app.Window.DocumentRereads;
        app.Watch.TryWrite(new WorkspaceFileChanges(["c.txt"]));
        Pump(() => app.Host.HeldReads > held, "the read of v1 to be held");
        Fixture.Type(view, "v2\n");
        Fixture.Save(view);
        Require(app.Disk("c.txt") == "v0\nv1\nv2\n", "The newer save did not write.");
        gate.SetResult();
        // The held read (v1) is stale; the re-read sees v2.
        Pump(() => app.Window.DocumentRereads >= before + 2, "the stale read and its re-read");
        Require(view.Editor.Text == "v0\nv1\nv2\n" && !view.Editor.IsModified && !view.ChangedOnDisk,
            "A read from before our newer save must neither roll the buffer back nor warn.");
        // The same with unsaved typing after the newer save.
        gate = app.Host.Hold("c.txt");
        held = app.Host.HeldReads;
        before = app.Window.DocumentRereads;
        app.Watch.TryWrite(new WorkspaceFileChanges(["c.txt"]));
        Pump(() => app.Host.HeldReads > held, "the read of v2 to be held");
        Fixture.Type(view, "v3\n");
        Fixture.Save(view);
        Fixture.Type(view, "typing\n");
        gate.SetResult();
        Pump(() => app.Window.DocumentRereads >= before + 2, "the stale read and its re-read");
        Require(view.Editor.Text == "v0\nv1\nv2\nv3\ntyping\n" && view.Editor.IsModified && !view.ChangedOnDisk,
            "A read from before our newer save must not warn over newer typing.");
        Fixture.Save(view);
        Console.WriteLine("PASS disk changes: a read taken before our newer save neither rolls back nor warns");
    }

    // Our save writes a temporary file and renames it over the target; byte order marks and line endings survive.
    private static void AtomicSaveAndBytes(string root)
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        const string Mixed = "first\r\nsecond\nthird\r\nno final newline";
        using var app = Start(root, ("d.txt", [.. bom, .. Encoding.UTF8.GetBytes(Mixed)]));
        var view = app.Open("d.txt");
        Require(view.Editor.Text == "﻿" + Mixed, "The editor must hold the byte order mark and line endings as read.");
        Fixture.Type(view, "\r\nadded");
        Fixture.Save(view);
        var bytes = File.ReadAllBytes(Path.Combine(root, "d.txt"));
        Require(bytes.AsSpan().StartsWith(bom) && Encoding.UTF8.GetString(bytes.AsSpan(3)) == Mixed + "\r\nadded",
            "A save must keep the byte order mark and every line ending.");
        Require(!Directory.EnumerateFiles(root, ".tereditor-save-*").Any(), "The save left its temporary file behind.");
        Fixture.Type(view, "\r\nmore");
        // The watcher can report the temporary name and the target, or the target as removed and created again.
        app.Report(1, ".tereditor-save-0123456789abcdef", "d.txt");
        app.Report(1, "d.txt");
        Require(!view.ChangedOnDisk && !view.DeletedOnDisk && view.Editor.IsModified, "An atomic save's events must not warn or mark the file deleted.");
        Fixture.Save(view);
        Console.WriteLine("PASS disk changes: atomic save events, byte order mark, mixed line endings and no final newline do not warn");
    }

    private static void ExternalEdits(string root)
    {
        using var app = Start(root, Text("e.txt", "start\n"), Text("f.txt", "clean\n"));
        var view = app.Open("e.txt");
        // A dirty buffer whose file another program changed warns, keeps the edits and refuses a silent save.
        Fixture.Type(view, "mine\n");
        app.WriteExternally("e.txt", "agent\n");
        app.Report(1, "e.txt");
        Require(view.ChangedOnDisk && view.Editor.Text == "start\nmine\n", "A real external edit under unsaved edits must warn and keep them.");
        var refused = Await(view.TrySaveAsync(), "the conflicting save");
        Require(refused is HostException { Code: HostErrorCode.FileChangedOnDisk } && app.Disk("e.txt") == "agent\n",
            "Saving over a real external edit must be refused, not overwrite it.");
        Require(Await(view.TrySaveAsync(overwrite: true), "the overwrite") is null && !view.ChangedOnDisk, "Overwrite must still work.");

        // An external revert to text we saved earlier is still an external change.
        Fixture.Type(view, "later\n");
        Fixture.Save(view);
        app.WriteExternally("e.txt", "start\nmine\n");
        Fixture.Type(view, "typing\n");
        app.Report(1, "e.txt");
        Require(view.ChangedOnDisk, "Another program restoring an older version we saved must still warn.");
        Require(Await(view.TrySaveAsync(overwrite: true), "the overwrite") is null, "Overwrite must still work.");

        // An external edit that lands while our save is unacknowledged is found when the save ends.
        Fixture.Type(view, "x\n");
        var ack = app.Host.HoldSaveAck();
        var written = app.Host.SavesWritten;
        var saving = view.TrySaveAsync();
        Pump(() => app.Host.SavesWritten > written, "the held save to write");
        app.WriteExternally("e.txt", "agent again\n");
        Fixture.Type(view, "y\n");
        app.Report(1, "e.txt");
        var reads = app.Window.DocumentRereads;
        ack.SetResult();
        Require(Await(saving, "the save to finish") is null, "The held save failed.");
        Pump(() => app.Window.DocumentRereads > reads, "the read after the save ended");
        Require(view.ChangedOnDisk && view.Editor.Text.EndsWith("x\ny\n", StringComparison.Ordinal),
            "An external edit during our own save must still warn, and keep the newer typing.");
        Require(Await(view.TrySaveAsync(overwrite: true), "the overwrite") is null, "Overwrite must still work.");

        // Another client of the same host (a second window or device) saved exactly the unsaved text: the buffer takes it as saved.
        Fixture.Type(view, "same\n");
        Await(app.Host.SaveFileAsync(new(root, "e.txt", app.Disk("e.txt"), view.Editor.Text)).AsTask(), "the other client's save");
        app.Report(1, "e.txt");
        Require(!view.ChangedOnDisk && !view.Editor.IsModified, "A file that now holds exactly the buffer's text is not a conflict.");
        // Its different text over this buffer's unsaved edits is a real divergence: warn, keep both.
        Fixture.Type(view, "here\n");
        var mine = view.Editor.Text;
        Await(app.Host.SaveFileAsync(new(root, "e.txt", app.Disk("e.txt"), "other client\n")).AsTask(), "the other client's save");
        app.Report(1, "e.txt");
        Require(view.ChangedOnDisk && view.Editor.Text == mine && app.Disk("e.txt") == "other client\n", "Another client's different save under unsaved edits must warn and keep both texts.");
        Require(Await(view.TrySaveAsync(overwrite: true), "the overwrite") is null, "Overwrite must still work.");

        // A clean buffer follows an external edit, as before.
        var clean = app.Open("f.txt");
        app.WriteExternally("f.txt", "edited elsewhere\n");
        app.Report(1, "f.txt");
        Pump(() => app.View("f.txt") is { } shown && shown.Editor.Text == "edited elsewhere\n", "the clean editor to reload");
        Require(app.View("f.txt") is { Editor.IsModified: false, ChangedOnDisk: false }, "A clean editor must reload an external edit without warning.");
        GC.KeepAlive(clean);
        Console.WriteLine("PASS disk changes: real external edits still warn (dirty), reload (clean), and are found after our own save");
    }
}