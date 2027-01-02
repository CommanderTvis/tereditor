// Chat.UI compiles this file too: a UI project does not reference an agent host.
#if CHAT_UI
namespace Tereditor.Plugins.Chat.UI;
#else
namespace Tereditor.Plugins.Agent.Host;
#endif

/// <summary>A line diff, so a change can be read before it is written: every review of an agent plugin shows this one.</summary>
internal static class AgentLineDiff
{
    public const char Added = '+', Removed = '-', Same = ' ', Gap = '~';

    private const int ContextLines = 3;

    // The table of the comparison has a cell for each pair of lines. Beyond this the changed part shows as removed and added whole.
    private const long MaxCells = 4_000_000;

    public static IReadOnlyList<(char Kind, string Text)> Lines(string before, string after)
    {
        var from = before.Length == 0 ? [] : before.Split('\n');
        var to = after.Length == 0 ? [] : after.Split('\n');
        var lines = new List<(char Kind, string Text)>();
        int i = 0, j = 0;
        foreach (var (fromIndex, toIndex) in Common(from, to))
        {
            while (i < fromIndex) lines.Add((Removed, from[i++]));
            while (j < toIndex) lines.Add((Added, to[j++]));
            lines.Add((Same, from[fromIndex]));
            i = fromIndex + 1;
            j = toIndex + 1;
        }
        while (i < from.Length) lines.Add((Removed, from[i++]));
        while (j < to.Length) lines.Add((Added, to[j++]));
        return Elide(lines);
    }

    // Unchanged runs far from any change collapse: ~/.claude.json holds tokens, and a diff is not the place to show them.
    private static List<(char Kind, string Text)> Elide(List<(char Kind, string Text)> lines)
    {
        var near = new HashSet<int>();
        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].Kind == Same) continue;
            for (var at = index - ContextLines; at <= index + ContextLines; at++) near.Add(at);
        }
        var output = new List<(char Kind, string Text)>();
        var skipped = 0;
        void Flush()
        {
            if (skipped == 0) return;
            output.Add((Gap, $"{skipped} unchanged line{(skipped == 1 ? "" : "s")}"));
            skipped = 0;
        }
        for (var index = 0; index < lines.Count; index++)
        {
            if (near.Contains(index)) { Flush(); output.Add(lines[index]); }
            else skipped++;
        }
        Flush();
        return output;
    }

    // The longest common subsequence as pairs of indexes, or only the common start and end when the middle is too large to compare.
    private static List<(int, int)> Common(string[] from, string[] to)
    {
        var (start, end) = (0, 0);
        if ((long)from.Length * to.Length > MaxCells)
        {
            while (start < from.Length && start < to.Length && from[start] == to[start]) start++;
            while (end < from.Length - start && end < to.Length - start && from[^(end + 1)] == to[^(end + 1)]) end++;
        }
        var pairs = Enumerable.Range(0, start).Select(at => (at, at)).ToList();
        if ((long)(from.Length - start - end) * (to.Length - start - end) <= MaxCells)
            pairs.AddRange(LongestCommonSubsequence(from.AsSpan(start, from.Length - start - end), to.AsSpan(start, to.Length - start - end)).Select(pair => (pair.Item1 + start, pair.Item2 + start)));
        pairs.AddRange(Enumerable.Range(0, end).Select(at => (from.Length - end + at, to.Length - end + at)));
        return pairs;
    }

    private static List<(int, int)> LongestCommonSubsequence(ReadOnlySpan<string> from, ReadOnlySpan<string> to)
    {
        var table = new int[from.Length + 1, to.Length + 1];
        for (var i = from.Length - 1; i >= 0; i--)
            for (var j = to.Length - 1; j >= 0; j--)
                table[i, j] = from[i] == to[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
        var pairs = new List<(int, int)>();
        int a = 0, b = 0;
        while (a < from.Length && b < to.Length)
        {
            if (from[a] == to[b]) { pairs.Add((a, b)); a++; b++; continue; }
            if (table[a + 1, b] >= table[a, b + 1]) a++;
            else b++;
        }
        return pairs;
    }
}