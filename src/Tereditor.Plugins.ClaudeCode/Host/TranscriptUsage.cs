using System.Text.Json;

namespace Tereditor.Plugins.ClaudeCode.Host;

/// <summary>
/// A session's token spending, read forward from its own transcript. Claude Code writes one assistant line per content
/// block, every line of a message sharing its id with a usage that grows while it streams, so usage is kept per message
/// id, last line wins, and the session total is the sum, subagent transcripts beside it included.
/// </summary>
internal sealed class TranscriptUsage
{
    private sealed class FileState
    {
        public long Offset;
        public readonly Dictionary<string, AgentTokenUsage> ByMessage = [];
        // The context the latest assistant line sent: what the window holds now.
        public long? LastContext;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, FileState> files = [];

    private static long Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : 0;

    private static IEnumerable<string> SubagentTranscripts(string transcript)
    {
        var directory = Path.Combine(transcript.EndsWith(".jsonl", StringComparison.Ordinal) ? transcript[..^6] : transcript, "subagents");
        try { return Directory.GetFiles(directory).Where(path => path.EndsWith(".jsonl", StringComparison.Ordinal)).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    // Read in chunks, each complete line parsed from its UTF-8 bytes: a long transcript's first read never holds the whole
    // file, its UTF-16 copy and its lines at once (a 40 MB transcript allocated 201 MB that way). A line longer than the chunk
    // grows the buffer, which lives only for this read. Complete lines only: a turn mid-write is picked up on the next read.
    internal const int ChunkBytes = 64 * 1024;

    private FileState Advance(string path)
    {
        if (!files.TryGetValue(path, out var state)) files[path] = state = new FileState();
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length <= state.Offset) return state;
            stream.Seek(state.Offset, SeekOrigin.Begin);
            var buffer = new byte[ChunkBytes];
            var filled = 0;
            while (true)
            {
                if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                var read = stream.Read(buffer, filled, buffer.Length - filled);
                if (read == 0) break;
                filled += read;
                var start = 0;
                for (int newline; (newline = Array.IndexOf(buffer, (byte)'\n', start, filled - start)) >= 0; start = newline + 1)
                    Count(state, buffer.AsMemory(start, newline - start));
                state.Offset += start;
                buffer.AsSpan(start, filled - start).CopyTo(buffer);
                filled -= start;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return state;
    }

    private static void Count(FileState state, ReadOnlyMemory<byte> line)
    {
        if (line.Length < 2 || line.Span[0] != (byte)'{') return;
        try
        {
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            if (!entry.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("assistant")) return;
            if (!entry.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;
            if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) return;
            if (!message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
            var counted = new AgentTokenUsage(Count(usage, "input_tokens"), Count(usage, "output_tokens"),
                Count(usage, "cache_read_input_tokens"), Count(usage, "cache_creation_input_tokens"));
            state.ByMessage[id.GetString()!] = counted;
            state.LastContext = counted.Input + counted.CacheRead + counted.CacheWrite;
        }
        catch (JsonException) { }
    }

    /// <summary>The session's spending so far: its own transcript plus every subagent transcript beside it; <see cref="AgentTokenUsage.Context"/> is the main transcript's latest message alone.</summary>
    public AgentTokenUsage Read(string transcript)
    {
        lock (gate)
        {
            long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
            var context = Advance(transcript).LastContext;
            foreach (var path in SubagentTranscripts(transcript).Prepend(transcript))
                foreach (var usage in Advance(path).ByMessage.Values)
                {
                    input += usage.Input; output += usage.Output; cacheRead += usage.CacheRead; cacheWrite += usage.CacheWrite;
                }
            return new(input, output, cacheRead, cacheWrite) { Context = context };
        }
    }

    public void Forget(string transcript)
    {
        var prefix = (transcript.EndsWith(".jsonl", StringComparison.Ordinal) ? transcript[..^6] : transcript) + "/";
        lock (gate)
            foreach (var path in files.Keys.Where(path => path == transcript || path.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                files.Remove(path);
    }
}