using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core.Language;

/// <summary>
/// The newest output of one server in one workspace. It survives stops and retries until the workspace closes, and stays
/// readable while language services are off. Protocol payloads and source text are never added.
/// </summary>
internal sealed class LanguageLog
{
    private const int Capacity = 32 * 1024;
    private readonly object gate = new();
    private readonly Queue<string> chunks = new();
    private int length;
    private bool truncated;

    internal void Add(string source, string message)
    {
        var text = $"[{DateTime.UtcNow:HH:mm:ss} UTC] {source}: {message.TrimEnd()}\n";
        lock (gate)
        {
            if (text.Length > Capacity) { text = text[^Capacity..]; truncated = true; }
            chunks.Enqueue(text); length += text.Length;
            while (length > Capacity) { length -= chunks.Dequeue().Length; truncated = true; }
        }
    }

    /// <summary>The last <paramref name="lines"/> lines the server itself wrote (stderr and window messages), each cut to 300 characters.</summary>
    internal string ServerTail(int lines)
    {
        lock (gate)
            return string.Join("\n", string.Concat(chunks).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.Contains("] stderr: ", StringComparison.Ordinal) || line.Contains("] window/", StringComparison.Ordinal))
                .TakeLast(lines).Select(line => line.Length > 300 ? line[..300] + "…" : line));
    }

    internal LanguageResult Read(string server)
    {
        lock (gate)
            return new("ready", length == 0 ? "No logs yet. Viewing logs does not start the server." : string.Concat(chunks), server)
            { Truncated = truncated };
    }
}