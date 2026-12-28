using System.Text;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>
/// One output stream of a short program, read from the start and cut at <paramref name="limit"/> characters. A program can exit while a process it
/// left behind (an updater, a language server) still holds the stream open, so the end of the stream may never come: <see cref="AfterExitAsync"/>
/// then takes what arrived. Never wait for the end of the stream itself, not even with a token: on Windows such a read cannot be canceled.
/// </summary>
internal sealed class ProgramOutput
{
    /// <summary>How long the stream of a program that exited may stay silent before what arrived counts as everything.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    private readonly StringBuilder kept = new();
    private readonly Task end;
    private readonly int limit;
    private long reads;

    /// <summary>Starts reading <paramref name="reader"/> in the background.</summary>
    public ProgramOutput(StreamReader reader, int limit = int.MaxValue)
    {
        this.limit = limit;
        end = Task.Run(() => ReadAsync(reader));
    }

    private async Task ReadAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                // Past the limit it reads on, so a program that prints without end does not block and memory stays bounded.
                lock (kept) kept.Append(buffer, 0, Math.Min(read, limit - kept.Length));
                Interlocked.Increment(ref reads);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>The text of a program that exited or was stopped: the whole stream, or what arrived once it stays silent.</summary>
    public async Task<string> AfterExitAsync()
    {
        // A process left behind that keeps printing must not hold this either.
        var deadline = Environment.TickCount64 + 4 * (long)Quiet.TotalMilliseconds;
        while (!end.IsCompleted && Environment.TickCount64 < deadline)
        {
            var before = Interlocked.Read(ref reads);
            if (await Task.WhenAny(end, Task.Delay(Quiet)) == end || Interlocked.Read(ref reads) == before) break;
        }
        lock (kept) return kept.ToString();
    }
}