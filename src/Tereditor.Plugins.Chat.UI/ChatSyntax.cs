using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit.Editor;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// Syntax runs for the code a chat row shows (a script, a JSON result), worked out on the thread pool and kept by text. A row laid out before
/// its runs are ready draws the code plain; <see cref="Ready"/> then asks the lists to lay out again. Colors are not kept, so a theme change
/// recolors from the same runs.
/// </summary>
internal static class ChatSyntax
{
    // Longer texts are drawn plain: the chat shows a preview of them, and a pass over a large block is not worth the work.
    internal const int Limit = 60_000;
    private const int Kept = 256;
    // Characters of text the cache holds on to: a few screens of the largest blocks.
    private const int KeptCharacters = 1_000_000;
    private static long characters;
    private static readonly Dictionary<(string Text, string Language), IReadOnlyList<SyntaxRun>?> Known = [];
    private static readonly Queue<(string, string)> Order = new();

    /// <summary>Raised on the UI thread when new runs are ready.</summary>
    internal static event Action? Ready;

    /// <summary>The runs of a text in a language ("js", "json"), or null while they are being worked out (or for a text too long to color).</summary>
    internal static IReadOnlyList<SyntaxRun>? Runs(string text, string language)
    {
        if (text.Length == 0 || text.Length > Limit) return null;
        var key = (text, language);
        lock (Known)
        {
            if (Known.TryGetValue(key, out var runs)) return runs;
            Known[key] = null;
            Order.Enqueue(key);
            characters += text.Length;
            while (Order.Count > 1 && (Order.Count > Kept || characters > KeptCharacters))
            {
                var oldest = Order.Dequeue();
                characters -= oldest.Item1.Length;
                Known.Remove(oldest);
            }
        }
        _ = Task.Run(() =>
        {
            IReadOnlyList<SyntaxRun> found;
            try { found = SyntaxRuns.Of(text, "block." + language); }
            catch (Exception error) when (error is not OutOfMemoryException) { found = []; }
            lock (Known) if (Known.ContainsKey(key)) Known[key] = found;
            if (found.Count > 0) Dispatcher.UIThread.Post(() => Ready?.Invoke(), DispatcherPriority.Background);
        });
        return null;
    }

    /// <summary>For checks: whether runs for this text are ready.</summary>
    internal static bool Has(string text, string language)
    {
        lock (Known) return Known.TryGetValue((text, language), out var runs) && runs is not null;
    }
}