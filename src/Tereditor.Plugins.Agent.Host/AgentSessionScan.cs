using System.Text;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>
/// Reads the session files of terminal agents (Pi, omp) for a "Resume a session" list. Everything is bounded and cancellable: it lists at most a
/// fixed number of files per call and reads only the start of each, so a store with thousands of sessions or a line holding an inline image cannot
/// stall the host. It never writes.
/// </summary>
internal static class AgentSessionScan
{
    /// <summary>How many files one call looks at, newest first, before it stops. Omp's store holds every project of the machine, so a busy machine can push an old session of this folder out of the window.</summary>
    public const int ScanLimit = 1500;

    /// <summary>The most characters one line may have to be used; a longer line is skipped, as it holds a pasted image or a tool result.</summary>
    public const int LineLimit = 64 * 1024;

    /// <summary>The most lines read from the start of a file when it looks for a title.</summary>
    public const int TitleLines = 200;

    /// <summary>The most characters read from one file in all, lines that are skipped included.</summary>
    public const int FileBudget = 512 * 1024;

    /// <summary>The top-level <c>*.jsonl</c> files of each directory, newest first, at most <paramref name="take"/>. A missing directory adds none. Sub-folders are not read: a subagent's files live there.</summary>
    public static IReadOnlyList<FileInfo> Newest(IEnumerable<string> directories, int take, CancellationToken cancellationToken)
    {
        var found = new List<FileInfo>();
        foreach (var directory in directories.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    found.Add(file);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return [.. found.OrderByDescending(file => file.LastWriteTimeUtc).Take(Math.Max(take, 0))];
    }

    /// <summary>The directory itself and each directory directly in it, so a store that groups sessions by project is read in one pass.</summary>
    public static IReadOnlyList<string> WithChildren(string root, CancellationToken cancellationToken)
    {
        var all = new List<string> { root };
        try
        {
            if (Directory.Exists(root))
                foreach (var child in Directory.EnumerateDirectories(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    all.Add(child);
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return all;
    }

    /// <summary>
    /// The first lines of a file, at most <paramref name="maxLines"/>, each skipped when longer than <see cref="LineLimit"/>. Stops at once when
    /// <paramref name="cancellationToken"/> is canceled, and on a file that cannot be read it ends quietly.
    /// </summary>
    public static IEnumerable<string> Lines(string path, int maxLines, CancellationToken cancellationToken)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        using (stream)
        using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096))
        {
            var line = new StringBuilder();
            var count = 0;
            var read = 0;
            var tooLong = false;
            while (count < maxLines && read++ < FileBudget)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int next;
                try { next = reader.Read(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
                if (next < 0)
                {
                    if (line.Length > 0 && !tooLong) yield return line.ToString();
                    yield break;
                }
                if (next == '\n')
                {
                    count++;
                    if (!tooLong) yield return line.ToString();
                    line.Clear();
                    tooLong = false;
                    continue;
                }
                if (tooLong) continue;
                if (line.Length >= LineLimit) { tooLong = true; line.Clear(); continue; }
                line.Append((char)next);
            }
        }
    }
}