#if !ANDROID && !BROWSER
using System.Diagnostics;
using System.Globalization;
using System.Text;

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

using Tereditor.Plugins.Chat;

namespace Tereditor.UI;

/// <summary>
/// The instrumented build's memory readings in <c>~/.tereditor/logs/memory.log</c>, with no command to run: shortly after start, then
/// every <see cref="Every"/>. Only where <see cref="MemoryCounters.Enabled"/>, so release builds and packages write nothing and start
/// no timer. Plain text of about 3 KB a sample, one rotated copy <c>.1</c>, about <see cref="Limit"/> bytes each. Numbers and fixed
/// labels only: never a path, title, text or environment value.
///
/// A sample takes two ticks. The first asks the UI thread for the Skia probe (drawn on the render thread) and the owner counts; the
/// second, <see cref="Settle"/> later, writes from the timer's pool thread. A UI thread too busy to answer costs the owner rows of that
/// sample, never a wait.
/// </summary>
internal sealed class MemoryLog(string path)
{
    internal static readonly TimeSpan First = TimeSpan.FromSeconds(20), Every = TimeSpan.FromMinutes(5), Settle = TimeSpan.FromSeconds(3);
    internal const long Limit = 1024 * 1024;

    private const double Mb = 1024 * 1024;
    private readonly StringBuilder text = new(8192);
    private MemoryOwners? owners;
    private static Timer? timer;

    internal static void Start()
    {
        if (!MemoryCounters.Enabled || timer is not null) return;
        var log = new MemoryLog(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor", "logs", "memory.log"));
        var launched = Stopwatch.StartNew();
        var asked = false;
        // One-shot ticks, re-armed at the end of each, so two never run at once.
        timer = new Timer(_ =>
        {
            try
            {
                if (asked = !asked) log.Ask();
                else log.Write(launched.Elapsed, DateTime.UtcNow);
            }
            catch (Exception error) { Trace.WriteLine("Memory log: " + error.Message); }
            timer?.Change(asked ? Settle : Every - Settle, Timeout.InfiniteTimeSpan);
        }, null, First - Settle, Timeout.InfiniteTimeSpan);
    }

    private void Ask()
    {
        if (Application.Current is null) return;
        MemoryCounters.RequestProbe();
        Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                Volatile.Write(ref owners, MemoryOwners.Measure(desktop.Windows));
        }, DispatcherPriority.Normal);
    }

    /// <summary>Hands the owner counts to the next <see cref="Write"/> (checks; the app's come from <see cref="Ask"/>).</summary>
    internal void Offer(MemoryOwners measured) => Volatile.Write(ref owners, measured);

    /// <summary>Appends one sample. Any thread but the UI's.</summary>
    internal void Write(TimeSpan uptime, DateTime now)
    {
        text.Clear();
        text.Append(CultureInfo.InvariantCulture, $"== {now:yyyy-MM-dd'T'HH:mm:ss'Z'} pid {Environment.ProcessId} uptime {(int)uptime.TotalHours}:{uptime:mm\\:ss} ==\n");
        foreach (var reading in MemoryCounters.Readings) Row(reading.Title, reading.Read());
        var gc = GC.GetGCMemoryInfo();
        Row("GC heap size (MB)", GC.GetTotalMemory(false) / Mb);
        Row("GC fragmented (MB)", gc.FragmentedBytes / Mb);
        Row("Process working set (MB)", Environment.WorkingSet / Mb);
        var mac = MemoryCounters.MacMemory.Read();
        double committed = gc.TotalCommittedBytes / Mb, footprint = mac?.Footprint / Mb ?? double.NaN, graphics = mac?.Graphics / Mb ?? double.NaN;
        text.Append(CultureInfo.InvariantCulture, $"Split: managed heap (GC committed) {committed:0.0} MB, owned graphics {graphics:0.0} MB, rest of the footprint {footprint - committed - graphics:0.0} MB\n");

        var sessions = ChatMemory.Measure(ChatMemory.Sessions);
        var measured = Interlocked.Exchange(ref owners, null);
        text.Append("Owners (estimated MB; an entry is a chat item, draft, document or listed file)\n");
        Chat("chat sessions in the host", sessions);
        if (measured is null) text.Append("  other owners: not read, the UI thread did not answer\n");
        else
        {
            Chat("chat transcripts in views", measured.Transcripts);
            Chat("chat drafts, input history and pastes", measured.Composers);
            text.Append(CultureInfo.InvariantCulture, $"  windows: {measured.Windows}\n");
            text.Append(CultureInfo.InvariantCulture, $"  open documents: {measured.Documents}, {measured.DocumentBytes / Mb:0.0} MB\n");
            text.Append(CultureInfo.InvariantCulture, $"  document views kept: {measured.CodeViews} code, {measured.DiffViews} diff, {measured.ChatViews} chat, {measured.TerminalViews} terminal, {measured.OtherDocumentViews} other\n");
            text.Append(CultureInfo.InvariantCulture, $"  editors: {measured.Editors}, text and styles {measured.EditorTextBytes / Mb:0.0} MB, undo history {measured.EditorUndoBytes / Mb:0.0} MB\n");
            text.Append(CultureInfo.InvariantCulture, $"  diff texts: {measured.DiffTextBytes / Mb:0.0} MB; proposed diffs: {measured.ProposedDiffs}, {measured.ProposedDiffBytes / Mb:0.0} MB\n");
            text.Append(CultureInfo.InvariantCulture, $"  side panes: {measured.ToolPanes} built, {measured.RetainedToolPanes} kept for {measured.RetainedWorkspaces} workspaces, {measured.RetainedActionSets} action sets\n");
            text.Append(CultureInfo.InvariantCulture, $"  file tree listings: {measured.FolderListings} folders, {measured.FolderEntries} entries, {measured.FolderBytes / Mb:0.0} MB\n");
        }
        text.Append('\n');
        Append();
    }

    private void Row(string title, double value) => text.Append(CultureInfo.InvariantCulture, $"{title}: {value:0.0}\n");

    private void Chat(string name, ChatMemoryTally tally) =>
        text.Append(CultureInfo.InvariantCulture, $"  {name}: {tally.Holders} holders, {tally.Entries} entries, {tally.Bytes / Mb:0.0} MB (tool payloads {tally.ToolBytes / Mb:0.0} MB)\n");

    private void Append()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var file = new FileInfo(path);
            if (file.Exists && file.Length > Limit) File.Move(path, path + ".1", true);
            using var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            foreach (var chunk in text.GetChunks()) writer.Write(chunk.Span);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Trace.WriteLine("Memory log: " + failure.Message); }
    }
}
#endif