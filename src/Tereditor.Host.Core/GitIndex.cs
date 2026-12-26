using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Tereditor.Host.Core;

/// <summary>
/// The submodule entries (gitlinks) of a repository's index, read from the index file itself. This is what makes a
/// project without submodules cost nothing: whether there are any is answered without starting Git.
/// </summary>
internal static class GitIndex
{
    /// <summary>One gitlink. A conflicted one has no agreed commit: it carries the sides of the merge instead (null for a side without it).</summary>
    internal sealed record Gitlink(string Path, string Commit)
    {
        internal bool Conflicted { get; init; }
        internal string? Base { get; init; }
        internal string? Ours { get; init; }
        internal string? Theirs { get; init; }
    }

    private const int Regular = 0x8, Link = 0xA, Submodule = 0xE, Tree = 0x4;
    private const int CacheLimit = 256;
    // Past this an index is not read into memory for the question; Git answers it.
    private const long SizeLimit = 512L * 1024 * 1024;

    private sealed record Known(long Ticks, long Length, IReadOnlyList<Gitlink>? Links);

    private static readonly ConcurrentDictionary<string, Known> Cache = new(StringComparer.Ordinal);

    /// <summary>How many index files were read and parsed, for checks that prove an unchanged index is not read again.</summary>
    internal static long Reads;

    /// <summary>
    /// The gitlinks of the repository whose working tree is <paramref name="root"/>, in path order; empty outside a repository.
    /// Null when this reader does not understand the index (a split index), so the caller has to ask Git.
    /// </summary>
    internal static IReadOnlyList<Gitlink>? Gitlinks(string root)
    {
        // A host without processes reads its repositories elsewhere and has no submodules.
        if (GitBackends.Current is not null) return [];
        for (var directory = root; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (!Path.Exists(Path.Combine(directory, ".git"))) continue;
            var git = ProjectServices.ResolveGitDirectories(directory).GitDirectory;
            return git is null || directory != root ? [] : ReadFile(Path.Combine(git, "index"));
        }
        return [];
    }

    private static IReadOnlyList<Gitlink>? ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            var (ticks, length) = (info.LastWriteTimeUtc.Ticks, info.Length);
            if (Cache.TryGetValue(path, out var known) && known.Ticks == ticks && known.Length == length) return known.Links;
            if (length > SizeLimit) return null;
            Interlocked.Increment(ref Reads);
            var links = Parse(File.ReadAllBytes(path));
            // An index written again within the clock's step would keep its time and size: only a settled one is remembered.
            if (DateTime.UtcNow.Ticks - ticks > TimeSpan.TicksPerSecond * 2)
            {
                if (Cache.Count >= CacheLimit) Cache.Clear();
                Cache[path] = new(ticks, length, links);
            }
            return links;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Parses versions 2 to 4 with SHA-1 or SHA-256 ids; null for anything else, a split index included.</summary>
    internal static IReadOnlyList<Gitlink>? Parse(ReadOnlySpan<byte> data) => Parse(data, 20) ?? Parse(data, 32);

    private static IReadOnlyList<Gitlink>? Parse(ReadOnlySpan<byte> data, int hash)
    {
        if (data.Length < 12 + hash || !data[..4].SequenceEqual("DIRC"u8)) return null;
        var version = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
        var count = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
        if (version is < 2 or > 4 || count < 0) return null;
        var end = data.Length - hash;
        var position = 12;
        var stages = new List<(string Path, int Stage, string Commit)>();
        // Version 4 stores each path as the part that differs from the one before, so every path is built.
        var path = new List<byte>();
        for (var entry = 0; entry < count; entry++)
        {
            var start = position;
            if (start + 42 + hash > end) return null;
            var mode = BinaryPrimitives.ReadUInt32BigEndian(data[(start + 24)..]);
            var kind = (int)(mode >> 12);
            if (kind is not (Regular or Link or Submodule or Tree)) return null;
            var flags = BinaryPrimitives.ReadUInt16BigEndian(data[(start + 40 + hash)..]);
            position = start + 42 + hash;
            if ((flags & 0x4000) != 0)
            {
                if (version < 3) return null;
                position += 2;
            }
            if (version == 4)
            {
                if (!Offset(data[..end], ref position, out var strip) || strip > path.Count) return null;
                path.RemoveRange(path.Count - strip, strip);
            }
            if (position > end) return null;
            var name = data[position..end];
            var terminator = name.IndexOf((byte)0);
            if (terminator < 0) return null;
            name = name[..terminator];
            if (version == 4) { path.AddRange(name); position += terminator + 1; }
            // Entries are padded with one to eight NUL bytes to a multiple of eight.
            else position = start + ((position + terminator - start + 8) & ~7);
            if (position > end) return null;
            if (kind != Submodule) continue;
            stages.Add((version == 4 ? Encoding.UTF8.GetString([.. path]) : Encoding.UTF8.GetString(name), (flags >> 12) & 3,
                Convert.ToHexStringLower(data.Slice(start + 40, hash))));
        }
        while (position + 8 <= end)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(position + 4)..]);
            // A split index keeps most entries in another file.
            if (data.Slice(position, 4).SequenceEqual("link"u8) || size > (uint)(end - position - 8)) return null;
            position += 8 + (int)size;
        }
        return position == end ? Group(stages) : null;
    }

    internal static IReadOnlyList<Gitlink> Group(IEnumerable<(string Path, int Stage, string Commit)> stages) => [.. stages.GroupBy(entry => entry.Path, StringComparer.Ordinal).Select(group =>
    {
        string? At(int stage) => group.FirstOrDefault(entry => entry.Stage == stage).Commit;
        return At(0) is { } agreed ? new Gitlink(group.Key, agreed)
            : new(group.Key, At(2) ?? At(3) ?? At(1) ?? "") { Conflicted = true, Base = At(1), Ours = At(2), Theirs = At(3) };
    })];

    private static bool Offset(ReadOnlySpan<byte> data, ref int position, out int value)
    {
        value = 0;
        long result = -1;
        do
        {
            if (position >= data.Length || result > int.MaxValue >> 8) return false;
            result = ((result + 1) << 7) | (uint)(data[position] & 0x7F);
        }
        while ((data[position++] & 0x80) != 0);
        value = (int)result;
        return true;
    }
}