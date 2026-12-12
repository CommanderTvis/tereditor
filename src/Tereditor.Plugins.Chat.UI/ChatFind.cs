using System.Collections.Specialized;
using System.Diagnostics;

using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// Find in chat: the find bar's source over the transcript's rows, not the rows that happen to be laid out. Each row's text (as it reads
/// unfolded) is read on the UI thread in short slices and kept by revision, then the matching runs on the thread pool over that copy;
/// a newer query, or a closed bar, drops the old result. Stepping to a match in a folded tool call or thinking block opens it.
/// While the bar is open a changed row is searched again and the current match stays where it was.
/// </summary>
internal sealed class ChatFind : IFindSource
{
    // About half a frame of reading per slice, then the UI thread is handed back.
    private const int SliceMilliseconds = 8;

    private readonly ChatList list;
    private readonly Action<string> unfold;
    private readonly Dictionary<string, (int Revision, string Text)> texts = [];
    private string query = "";
    private List<(string Id, int Row, int Start)> matches = [];
    private Dictionary<string, (string Text, IReadOnlyList<int> Starts)> byRow = [];
    private int current = -1;
    private CancellationTokenSource? job;
    private bool refreshPosted;
    // A new query waits to be scrolled to until a run applies; a refresh that cancels its run must not drop that.
    private bool revealPending;

    internal ChatFind(ChatList list, Action<string> unfold)
    {
        this.list = list;
        this.unfold = unfold;
        if (list.Rows is INotifyCollectionChanged changes) changes.CollectionChanged += (_, _) => RowsChanged();
    }

    public event Action<int, int>? Found;

    /// <summary>The matches found, in conversation order: row id and offset.</summary>
    internal IReadOnlyList<(string Id, int Start)> Matches => [.. matches.Select(match => (match.Id, match.Start))];

    internal int Current => current;

    /// <summary>Searches still running (reading rows or matching); a check waits for none.</summary>
    internal bool Busy => job is not null;

    /// <summary>The rows read for find so far, to show a long search reads each row once.</summary>
    internal int RowsRead { get; private set; }

    /// <summary>The longest stretch the UI thread spent on find at once: a slice of reading rows, or applying a result.</summary>
    internal TimeSpan LongestSlice { get; private set; }

    /// <summary>Searches again now, as a changed row does after its pause; the current match stays.</summary>
    internal void Refresh() { if (query.Length > 0) _ = RunAsync(); }

    public void Search(string next)
    {
        query = next;
        revealPending = true;
        _ = RunAsync();
    }

    public void Step(int direction)
    {
        if (matches.Count == 0) return;
        current = ((current + direction) % matches.Count + matches.Count) % matches.Count;
        Show(reveal: true);
    }

    public void Clear()
    {
        job?.Cancel();
        job = null;
        revealPending = false;
        query = "";
        matches = [];
        byRow = [];
        current = -1;
        list.SetFound(null, 0, null);
    }

    // A row arrived, streamed or unfolded: search again once the burst is over, keeping the current match.
    private void RowsChanged()
    {
        if (query.Length == 0 || refreshPosted) return;
        refreshPosted = true;
        DispatcherTimer.RunOnce(() =>
        {
            refreshPosted = false;
            if (query.Length > 0) _ = RunAsync();
        }, TimeSpan.FromMilliseconds(150));
    }

    private async Task RunAsync()
    {
        job?.Cancel();
        var cancel = new CancellationTokenSource();
        job = cancel;
        var token = cancel.Token;
        var needle = query;
        if (needle.Length == 0) { job = null; revealPending = false; Apply(needle, [], false, null); return; }
        // The rows as they are now, and each one's text: a row whose revision is known is not read again.
        var rows = list.Rows.ToArray();
        var snapshot = new (string Id, string Text)[rows.Length];
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (!texts.TryGetValue(row.Id, out var known) || known.Revision != row.Revision)
            {
                known = (row.Revision, list.FindText(row));
                texts[row.Id] = known;
                RowsRead++;
            }
            snapshot[i] = (row.Id, known.Text);
            if (clock.ElapsedMilliseconds >= SliceMilliseconds)
            {
                if (clock.Elapsed > LongestSlice) LongestSlice = clock.Elapsed;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (token.IsCancellationRequested) return;
                clock.Restart();
            }
        }
        if (texts.Count > rows.Length * 2 + 64)
        {
            var live = rows.Select(row => row.Id).ToHashSet();
            foreach (var gone in texts.Keys.Where(id => !live.Contains(id)).ToArray()) texts.Remove(gone);
        }
        if (clock.Elapsed > LongestSlice) LongestSlice = clock.Elapsed;
        List<(string Id, int Row, int Start)> found;
        try { found = await Task.Run(() => Match(snapshot, needle, token), token); }
        catch (OperationCanceledException) { return; }
        if (token.IsCancellationRequested || !ReferenceEquals(job, cancel)) return;
        job = null;
        clock.Restart();
        var rowsFound = new Dictionary<string, (string Text, IReadOnlyList<int> Starts)>();
        foreach (var group in found.GroupBy(match => match.Row))
            rowsFound[snapshot[group.Key].Id] = (snapshot[group.Key].Text, [.. group.Select(match => match.Start)]);
        // Read now, not when the run started: a step taken while it ran is the match to keep.
        var kept = current >= 0 && current < matches.Count ? matches[current] : ((string Id, int Row, int Start)?)null;
        var reveal = revealPending;
        revealPending = false;
        matches = found;
        byRow = rowsFound;
        Apply(needle, rowsFound, reveal, kept);
        if (clock.Elapsed > LongestSlice) LongestSlice = clock.Elapsed;
    }

    /// <summary>Every occurrence of <paramref name="needle"/>, case-insensitively, without overlaps, in row order.</summary>
    internal static List<(string Id, int Row, int Start)> Match(IReadOnlyList<(string Id, string Text)> rows, string needle, CancellationToken token = default)
    {
        var found = new List<(string, int, int)>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (i % 256 == 0) token.ThrowIfCancellationRequested();
            var text = rows[i].Text;
            for (var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.OrdinalIgnoreCase))
                found.Add((rows[i].Id, i, at));
        }
        return found;
    }

    private void Apply(string needle, Dictionary<string, (string Text, IReadOnlyList<int> Starts)> rowsFound, bool reveal, (string Id, int Row, int Start)? kept)
    {
        if (needle.Length == 0) { matches = []; byRow = []; }
        if (matches.Count == 0) current = -1;
        else if (!reveal && kept is { } before)
        {
            // The same match if it is still there, else the first one after where it was.
            current = matches.FindIndex(match => match.Id == before.Id && match.Start == before.Start);
            if (current < 0) current = Math.Max(0, matches.FindIndex(match => match.Row >= before.Row));
        }
        else
        {
            // A new query starts at the first match from the top of the viewport down, as an editor's find starts at the caret.
            var top = list.FirstRowInView();
            current = Math.Max(0, matches.FindIndex(match => match.Row >= top));
        }
        Show(reveal);
    }

    private void Show(bool reveal)
    {
        var at = current >= 0 && current < matches.Count ? matches[current] : ((string Id, int Row, int Start)?)null;
        if (reveal && at is { } match && list.Rows.FirstOrDefault(row => row.Id == match.Id) is { } row && byRow.TryGetValue(match.Id, out var shown) && list.HidesMatch(row, shown.Text, match.Start, query.Length))
            unfold(match.Id);
        list.SetFound(byRow, query.Length, at is { } target ? (target.Id, target.Start) : null);
        if (reveal && at is { } go) list.ScrollToMatch(go.Id, go.Start, query.Length);
        Found?.Invoke(matches.Count, current);
    }
}