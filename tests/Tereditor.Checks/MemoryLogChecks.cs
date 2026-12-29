using System.Text.Json;
using System.Text.RegularExpressions;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.UI;
using Tereditor.UI.Editor;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>
/// The instrumented build's memory log: every row of the memory-footprint table and the owners, over a real window with an open
/// and edited document and a chat transcript; no path or text of them in the file; a bounded, rotated file.
/// </summary>
internal static class MemoryLogChecks
{
    internal static void Run(string root)
    {
        var folder = Path.Combine(root, "memory-log");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "secretname.txt"), "secretcontent\n");
        var window = new WorkbenchWindow(new E2E.E2eHost(new LocalProjectAdapter(new ProjectServices(folder))), folder,
            new ProfileStore(Path.Combine(folder, ".profile")), E2E.E2eTerminals.Plain);
        window.Show();
        Pump(() => window.WorkspaceMounted, "the workspace to mount");
        try
        {
            var before = MemoryOwners.Measure([window]);
            var opening = window.OpenDocumentAsync("secretname.txt", true);
            Pump(() => opening.IsCompleted, "the document to open");
            opening.GetAwaiter().GetResult();
            CodeDocumentView? view = null;
            Pump(() => (view = window.GetLogicalDescendants().OfType<CodeDocumentView>().FirstOrDefault()) is not null, "the editor");
            view!.Editor.ReplaceRange(0, 0, "secrettyped");
            Dispatcher.UIThread.RunJobs();

            var transcript = new ChatTranscript();
            using var input = JsonDocument.Parse("""{"command":"secretcommand"}""");
            transcript.Apply(new ChatItemPush("w", "c", new ChatUserItem("u1", 1, "secretprompt")));
            transcript.Apply(new ChatItemPush("w", "c", new ChatToolItem("t1", 2, "Bash", input.RootElement.Clone(), ChatToolState.Done) { Output = new string('s', 100_000) }));

            var owners = MemoryOwners.Measure([window]);
            Require(owners.Windows == 1 && owners.Documents >= 1 && owners.DocumentBytes >= "secretcontent".Length * 2, "The open document was not counted.");
            Require(owners.CodeViews >= 1 && owners.Editors >= 1 && owners.EditorTextBytes >= "secrettypedsecretcontent".Length * 2 && owners.EditorUndoBytes >= "secrettyped".Length,
                $"The editor's text and undo history were not counted: {owners.CodeViews} views, {owners.Editors} editors, {owners.EditorTextBytes} and {owners.EditorUndoBytes} bytes.");
            Require(owners.Transcripts.Entries >= before.Transcripts.Entries + 2 && owners.Transcripts.ToolBytes >= before.Transcripts.ToolBytes + 200_000,
                "The chat transcript and its tool output were not counted.");
            Written(Path.Combine(folder, "logs", "memory.log"), owners);
            GC.KeepAlive(transcript);
        }
        finally
        {
            foreach (var view in window.GetLogicalDescendants().OfType<CodeDocumentView>()) view.Editor.MarkSaved();
            window.Close();
        }
        Console.WriteLine("PASS memory log");
    }

    private static void Written(string path, MemoryOwners owners)
    {
        var log = new MemoryLog(path);
        var now = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        log.Write(TimeSpan.FromSeconds(20), now);
        var first = File.ReadAllText(path);
        Require(first.StartsWith($"== 2026-01-02T03:04:05Z pid {Environment.ProcessId} uptime 0:00:20 ==\n", StringComparison.Ordinal), "The sample has no time and uptime: " + first.Split('\n')[0]);
        Require(first.Contains("other owners: not read", StringComparison.Ordinal), "A sample without the UI thread's answer must say so.");

        log.Offer(owners);
        log.Write(TimeSpan.FromHours(30) + TimeSpan.FromSeconds(61), now);
        var second = File.ReadAllText(path)[first.Length..];
        Require(second.Contains("uptime 30:01:01", StringComparison.Ordinal), "The uptime past a day is wrong.");
        foreach (var expected in new[] { "Split: managed heap (GC committed) ", "chat sessions in the host: ", "chat transcripts in views: ", "chat drafts, input history and pastes: ", "open documents: ", "undo history ", "file tree listings: " })
            Require(second.Contains(expected, StringComparison.Ordinal), "The sample lacks \"" + expected + "\".");
        // Same names and units as the memory-footprint table ("footprint (tool)" is the external tool's own total).
        var task = File.ReadAllText(Path.Combine(Repository(), "scripts", "tasks", "memory-footprint.cs"));
        var rows = Regex.Matches(task[task.IndexOf("] rows =", StringComparison.Ordinal)..task.IndexOf("var runs =", StringComparison.Ordinal)], @"\(""(?<key>[^""]+)"", ""(?<title>[^""]+)""\)");
        Require(rows.Count > 20, "The memory-footprint table's rows were not found.");
        foreach (var title in rows.Where(row => row.Groups["key"].Value != "footprint (tool)").Select(row => row.Groups["title"].Value))
            Require(second.Contains("\n" + title + ": ", StringComparison.Ordinal), "The sample lacks the table's row " + title);
        if (!OperatingSystem.IsMacOS()) Require(second.Contains("\nPhysical footprint, counter (MB): NaN\n", StringComparison.Ordinal), "The footprint off macOS must read NaN.");
        var whole = File.ReadAllText(path);
        Require(!whole.Contains("secret", StringComparison.OrdinalIgnoreCase) && !whole.Contains(Path.GetTempPath(), StringComparison.Ordinal), "The memory log holds a path or content.");

        File.WriteAllText(path, new string('x', (int)MemoryLog.Limit + 1));
        log.Write(TimeSpan.FromMinutes(5), now);
        Require(new FileInfo(path).Length < 16 * 1024 && new FileInfo(path + ".1").Length == MemoryLog.Limit + 1, "The full log was not rotated.");
    }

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

    private static string Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tereditor.slnx"))) return directory.FullName;
        throw new InvalidOperationException("No repository above the checks.");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("memory-log: " + message);
    }
}