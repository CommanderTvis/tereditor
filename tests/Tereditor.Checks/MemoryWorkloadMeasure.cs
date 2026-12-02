using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text.Json;

using Tereditor.Host.Core;
using Tereditor.Plugins.ClaudeCode.Host;

namespace Tereditor.Checks;

/// <summary>
/// Measurement, not a gate: a repeatable headless workload over the managed paths that feed the desktop app's heap with a
/// restored profile and agent terminals running. It prints one table (allocated bytes, retained bytes, exceptions, pause) and
/// asserts only that it could measure. Run it on a commit and its parent to price a change; the numbers are this machine's.
/// </summary>
internal static class MemoryWorkloadMeasure
{
    private const int Mb = 1024 * 1024;

    internal static async Task Run(string root)
    {
        var directory = Path.Combine(root, "memory-workload");
        Directory.CreateDirectory(directory);
        var rows = new List<(string Step, string Value)>();
        Transcript(directory, rows);
        InterruptPolls(directory, rows);
        await Recordings(directory, rows);
        ChatReplay(directory, rows);
        Compaction(rows);
        Console.WriteLine($"{"step",-58} value");
        foreach (var (step, value) in rows) Console.WriteLine($"{step,-58} {value}");
        if (rows.Count < 12) throw new InvalidOperationException("The memory workload measured too little.");
        Console.WriteLine("PASS memory workload");
    }

    private static string Megabytes(long bytes) => (bytes / (double)Mb).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    // An agent transcript of about 40 MB: streamed assistant lines with usage, and large tool results like Read and Bash output.
    internal static string WriteTranscript(string path, int targetBytes)
    {
        using var writer = new StreamWriter(path);
        var output = new string('x', 200 * 1024);
        long written = 0;
        for (var turn = 0; written < targetBytes; turn++)
        {
            var assistant = JsonSerializer.Serialize(new { type = "assistant", message = new { id = "m" + turn, content = new[] { new { type = "text", text = "Working on it." } }, usage = new { input_tokens = 10, output_tokens = turn, cache_read_input_tokens = 1000 } } });
            var user = JsonSerializer.Serialize(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = "t" + turn, content = output } } } });
            writer.Write(assistant); writer.Write('\n');
            writer.Write(user); writer.Write('\n');
            written += assistant.Length + user.Length + 2;
        }
        return path;
    }

    private static void Transcript(string directory, List<(string, string)> rows)
    {
        var path = WriteTranscript(Path.Combine(directory, "agent.jsonl"), 40 * Mb);
        var size = new FileInfo(path).Length;
        GC.Collect();
        var usage = new TranscriptUsage();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = usage.Read(path);
        var first = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        usage.Read(path);
        var again = GC.GetAllocatedBytesForCurrentThread() - before;
        if (total.Output <= 0) throw new InvalidOperationException("The transcript usage read nothing.");
        rows.Add(($"transcript usage, first read of {Megabytes(size)}: allocated", Megabytes(first)));
        rows.Add(("transcript usage, unchanged reread: allocated", Megabytes(again)));
    }

    private static void InterruptPolls(string directory, List<(string, string)> rows)
    {
        var path = Path.Combine(directory, "agent.jsonl");
        var thrown = 0;
        var thread = Environment.CurrentManagedThreadId;
        void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == thread) thrown++;
        }
        AppDomain.CurrentDomain.FirstChanceException += Count;
        var before = GC.GetAllocatedBytesForCurrentThread();
        // Two running agent tabs for one minute: the watch polls each transcript tail once a second.
        try { for (var poll = 0; poll < 120; poll++) InterruptWatch.InterruptedSince(path, DateTimeOffset.UtcNow); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Count; }
        rows.Add(("interrupt watch, 2 tabs x 60 s: exceptions thrown", thrown.ToString(CultureInfo.InvariantCulture)));
        rows.Add(("interrupt watch, 2 tabs x 60 s: allocated", Megabytes(GC.GetAllocatedBytesForCurrentThread() - before)));
    }

    // A restored profile whose host kept 40 terminal screens at the largest replay size.
    private static async Task Recordings(string directory, List<(string, string)> rows)
    {
        var recordings = Path.Combine(directory, "terminals");
        Directory.CreateDirectory(recordings);
        var screen = new byte[TerminalRecorder.MaxSnapshotBytes];
        Array.Fill(screen, (byte)'x');
        for (var index = 0; index < 40; index++)
            File.WriteAllBytes(Path.Combine(recordings, Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("session-" + index)) + ".rec"), screen);
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        var clock = Stopwatch.StartNew();
        var service = new PtyTerminalService("/bin/sh", recordingsDirectory: recordings);
        var started = clock.Elapsed;
        var retained = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(service);
        await service.DisposeAsync();
        rows.Add(("terminal host with 40 stored 1 MB screens: retained", Megabytes(retained)));
        rows.Add(("terminal host with 40 stored 1 MB screens: construction", started.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"));
    }

    // A long chat as a restored chat tab replays it: 300 tool calls with the size mix of a coding session (reads of a few to 60 KB,
    // build output, edits, writes, searches). Retained bytes of the folded chat, then of the same chat with every tool input and
    // output emptied: the difference is the most that keeping tool payloads on disk could save, per chat tab.
    internal static string WriteChat(string path, bool payloads, int calls = 300)
    {
        var random = new Random(1);
        string Text(int length) => payloads ? new string((char)('a' + random.Next(26)), length) : "";
        int Size(int low, int high, int large) => random.Next(20) == 0 ? large : random.Next(low, high);
        using var writer = new StreamWriter(path);
        for (var call = 0; call < calls; call++)
        {
            var kind = random.Next(100);
            var (name, input, output) = kind switch
            {
                < 40 => ("Read", (object)new { file_path = "/repo/src/File" + call + ".cs" }, Text(Size(2_000, 30_000, 60_000))),
                < 65 => ("Bash", new { command = "scripts/mise run build " + call }, Text(Size(500, 8_000, 50_000))),
                < 85 => ("Edit", new { file_path = "/repo/src/File" + call + ".cs", old_string = Text(random.Next(500, 4_000)), new_string = Text(random.Next(500, 4_000)) }, Text(200)),
                < 90 => ("Write", new { file_path = "/repo/src/New" + call + ".cs", content = Text(random.Next(4_000, 20_000)) }, Text(200)),
                _ => ("Grep", new { pattern = "Memory" + call }, Text(random.Next(1_000, 6_000))),
            };
            if (!payloads) input = new { };
            var id = "toolu_" + call;
            writer.Write(JsonSerializer.Serialize(new { type = "assistant", uuid = "a" + call, message = new { id = "msg_" + call, role = "assistant", content = new object[] { new { type = "text", text = "Next I will look at this. " + Text(300) }, new { type = "tool_use", id, name, input } } } }));
            writer.Write('\n');
            writer.Write(JsonSerializer.Serialize(new { type = "user", uuid = "u" + call, message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = id, content = output } } } }));
            writer.Write('\n');
        }
        return path;
    }

    private static void ChatReplay(string directory, List<(string, string)> rows)
    {
        static long Retained(string path)
        {
            var baseline = GC.GetTotalMemory(forceFullCollection: true);
            var folder = new Tereditor.Plugins.ClaudeCode.Host.Chat.ChatFolder();
            Tereditor.Plugins.ClaudeCode.Host.Chat.ChatTranscript.Replay(folder, path, null, CancellationToken.None);
            var retained = GC.GetTotalMemory(forceFullCollection: true) - baseline;
            if (folder.Items.Count < 600) throw new InvalidOperationException("The chat replay folded too little: " + folder.Items.Count);
            GC.KeepAlive(folder);
            return retained;
        }
        var full = WriteChat(Path.Combine(directory, "chat.jsonl"), payloads: true);
        var empty = WriteChat(Path.Combine(directory, "chat-empty.jsonl"), payloads: false);
        var size = new FileInfo(full).Length;
        var withPayloads = Retained(full);
        var without = Retained(empty);
        rows.Add(($"chat tab, 300 tool calls ({Megabytes(size)} transcript): retained", Megabytes(withPayloads)));
        rows.Add(("chat tab, same calls with empty payloads: retained", Megabytes(without)));
        rows.Add(("chat tab: payloads on disk could save at most", Megabytes(withPayloads - without)));
        rows.Add(("chat tab: that saving per MB of transcript", Megabytes((long)((withPayloads - without) / (size / (double)Mb)))));
    }

    // The heap shape the Mac counters showed (gen2 about 93 MB with 26 MB free, LOH 65 MB with 27 MB free), rebuilt with
    // small live objects and large arrays freed between live ones; then the idle trim's compaction on it.
    private static void Compaction(List<(string, string)> rows)
    {
        var small = new List<byte[]>();
        for (var index = 0; index < 700_000; index++) small.Add(new byte[96]);
        var large = new List<byte[]?>();
        for (var index = 0; index < 64; index++) large.Add(new byte[Mb]);
        for (var index = 0; index < large.Count; index += 2) large[index] = null;
        for (var index = 0; index < small.Count; index += 4) small[index] = null!;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var fragmented = info.GenerationInfo[2].FragmentationAfterBytes + info.GenerationInfo[3].FragmentationAfterBytes;
        var committed = info.TotalCommittedBytes;
        var clock = Stopwatch.StartNew();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var pause = clock.Elapsed;
        var after = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        GC.KeepAlive(small);
        GC.KeepAlive(large);
        rows.Add(("heap like the Mac's: committed before trim", Megabytes(committed)));
        rows.Add(("heap like the Mac's: gen2 + LOH free space before trim", Megabytes(fragmented)));
        rows.Add(("heap like the Mac's: committed after trim", Megabytes(after.TotalCommittedBytes)));
        rows.Add(("heap like the Mac's: trim pause", pause.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"));
    }
}