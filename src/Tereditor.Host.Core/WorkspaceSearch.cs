using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

public sealed partial class ProjectServices
{
    internal const int SearchHitLimit = 200;
    private const long SearchFileBytes = 512 * 1024;
    private const int SearchLineChars = 400;

    /// <summary>
    /// A plain case-insensitive substring sweep of the worktree: Git-ignored files, <c>.git</c>, files over 512 KB
    /// and anything carrying a NUL byte are skipped, and the sweep stops at <see cref="SearchHitLimit"/> hits.
    /// A <paramref name="folder"/> limits the sweep to it. One that Git lists nothing in is ignored, and is swept whole:
    /// the user asked for that folder by name.
    /// </summary>
    public async ValueTask<SearchHits> SearchAsync(string query, string folder = "", CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        // Refuses a folder outside the workspace, Git's own directory and a path through a link.
        var start = folder.Length == 0 ? currentRoot : Resolve(currentRoot, folder);
        var hits = new List<SearchHit>();
        if (query.Length == 0) return new(hits, false);
        var paths = await SearchablePathsAsync(currentRoot, cancellationToken);
        if (folder.Length > 0)
        {
            var inside = paths.Where(path => path.StartsWith(folder + "/", StringComparison.Ordinal)).ToArray();
            paths = inside.Length > 0 ? inside : Walk(currentRoot, start, cancellationToken);
        }
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = new FileInfo(Path.Combine(currentRoot, path));
            string text;
            try
            {
                if (!file.Exists || file.LinkTarget is not null || file.Length > SearchFileBytes) continue;
                text = await File.ReadAllTextAsync(file.FullName, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            if (text.Contains('\0')) continue;
            var lines = text.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                if (!lines[index].Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                var line = lines[index].TrimEnd('\r');
                hits.Add(new(path.Replace('\\', '/'), index + 1, line.Length > SearchLineChars ? line[..SearchLineChars] : line));
                if (hits.Count >= SearchHitLimit) return new(hits, true);
            }
        }
        return new(hits, false);
    }

    /// <summary>
    /// Go to file: the files content search sweeps whose path matches <paramref name="query"/> (<see cref="FileNameMatch"/>),
    /// best first, stopping at <see cref="SearchHitLimit"/>. Each hit names a file, with line 0 and no text.
    /// </summary>
    public async ValueTask<SearchHits> FindFilesAsync(string query, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        var hits = new List<SearchHit>();
        if (query.Trim().Length == 0) return new(hits, false);
        var paths = (await SearchablePathsAsync(currentRoot, cancellationToken)).Select(path => path.Replace('\\', '/'));
        foreach (var path in FileNameMatch.Rank(paths, query))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The index still lists a file deleted from the worktree; it has nothing to open.
            if (!File.Exists(Path.Combine(currentRoot, path))) continue;
            if (hits.Count >= SearchHitLimit) return new(hits, true);
            hits.Add(new(path, 0, ""));
        }
        return new(hits, false);
    }

    /// <summary>Tracked and untracked-but-not-ignored files; a folder without Git has nothing ignored.</summary>
    internal static async Task<IEnumerable<string>> SearchablePathsAsync(string currentRoot, CancellationToken cancellationToken)
    {
        try { return await GitPathsAsync(currentRoot, cancellationToken); }
        catch (IOException) { return Walk(currentRoot, currentRoot, cancellationToken); }
    }

    private static IEnumerable<string> Walk(string currentRoot, string start, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var found = new List<string>();
        var pending = new Stack<string>([start]);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                if (Hidden(Path.GetFileName(entry))) continue;
                if (Directory.Exists(entry)) pending.Push(entry);
                else found.Add(Path.GetRelativePath(currentRoot, entry).Replace(Path.DirectorySeparatorChar, '/'));
            }
        }
        return found.Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// What Git lists for a folder and for each checked-out submodule below it, sorted, with forward slashes; plugins get the same
    /// list (<see cref="Tereditor.Plugins.Api.Host.IPluginHostContext.ListFilesAsync"/>). Throws <see cref="IOException"/> outside a repository.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> GitPathsAsync(string currentRoot, CancellationToken cancellationToken)
    {
        var listed = await GitRepository.RunAsync(currentRoot, cancellationToken, "ls-files", "--cached", "--others", "--exclude-standard", "-z");
        var paths = listed.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        // Git lists a submodule as one entry; its files are listed by its own repository, under its own ignore rules.
        var submodules = await Submodules.CheckedOutAsync(currentRoot, cancellationToken);
        foreach (var group in submodules.Chunk(Submodules.Parallel))
            foreach (var (submodule, inner) in await Task.WhenAll(group.Select(async submodule =>
                (submodule.Path, await GitRepository.TryRunAsync(submodule.Folder, cancellationToken, "ls-files", "--cached", "--others", "--exclude-standard", "-z")))))
                foreach (var path in (inner ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries)) paths.Add(submodule + "/" + path);
        // The entry itself is a folder, not a file.
        foreach (var (submodule, _) in submodules) paths.Remove(submodule);
        return [.. paths.Order(StringComparer.Ordinal)];
    }
}