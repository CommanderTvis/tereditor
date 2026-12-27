namespace Tereditor.Host.Core;

/// <summary>
/// Where a workspace's repository keeps the state that history views read: refs (loose, packed or reftable), every
/// worktree's <c>HEAD</c>, the configuration with its remotes, and this worktree's index. Found from the <c>.git</c> entry of the workspace or the nearest
/// folder above it, never by running Git, so a watcher or a check can use it on any thread without a process.
/// </summary>
internal static class GitMetadata
{
    /// <summary>A folder to watch, whether below it too, and which changed paths in it are repository changes.</summary>
    internal sealed record Target(string Directory, bool Recursive, Func<string, bool> Relevant)
    {
        /// <summary>Whether the other folders are watched without this one when the system refuses it.</summary>
        internal bool Optional { get; init; }
    }

    /// <summary>The Git directory of the worktree holding <paramref name="root"/> and the common directory it shares, or nulls outside a repository.</summary>
    internal static (string? GitDirectory, string? CommonDirectory) Find(string root)
    {
        for (var directory = root; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var found = ProjectServices.ResolveGitDirectories(directory);
            if (found.GitDirectory is not null) return (Real(found.GitDirectory), Real(found.CommonDirectory!));
            // A folder holding a .git entry that is neither a repository nor a link file ends the search, as Git does.
            if (Path.Exists(Path.Combine(directory, ".git"))) return (null, null);
        }
        return (null, null);
    }

    private static string Real(string path) => Path.TrimEndingDirectorySeparator(Posix.RealPath(path) ?? path);

    /// <summary>
    /// The folders whose changes are repository changes. Folders that do not exist yet (<c>worktrees</c> before the first
    /// linked worktree) are reported by the common directory's own watcher when they appear, so the set is rebuilt then.
    /// </summary>
    internal static IReadOnlyList<Target> Targets(string gitDirectory, string commonDirectory)
    {
        var main = gitDirectory == commonDirectory;
        var targets = new List<Target>
        {
            // config holds the remotes and what each branch tracks. HEAD here is the main worktree's; index only when this workspace is the main worktree. The two folders are
            // reported so a repository that gains its first linked worktree, or moves to reftable, is watched there too.
            new(commonDirectory, false, path => Path.GetFileName(path) is "HEAD" or "packed-refs" or "config" or "worktrees" or "reftable" || main && Path.GetFileName(path) == "modules" || main && Path.GetFileName(path) == "index"),
            new(Path.Combine(commonDirectory, "refs"), true, _ => true),
            new(Path.Combine(commonDirectory, "reftable"), true, _ => true),
            // Every linked worktree's HEAD, and worktrees appearing or going: a checkout elsewhere moves its mark here.
            // With reftable a linked worktree's HEAD is a table under its own reftable folder (its HEAD file never changes).
            new(Path.Combine(commonDirectory, "worktrees"), true, path => InWorktreeState(Path.Combine(commonDirectory, "worktrees"), path)),
        };
        if (!main) targets.Add(new(gitDirectory, false, path => Path.GetFileName(path) is "HEAD" or "index" or "config.worktree" or "modules"));
        // One watcher for the Git directories of all submodules of this worktree, however many there are.
        var modules = Path.Combine(gitDirectory, "modules");
        targets.Add(new(modules, true, path => InRepositoryState(Path.GetRelativePath(modules, path).Replace('\\', '/'))) { Optional = true });
        return targets;
    }

    private static bool InWorktreeState(string worktrees, string path)
    {
        var relative = Path.GetRelativePath(worktrees, path);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return false;
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length == 1 || parts.Length == 2 && parts[1] == "HEAD" || parts.Length >= 2 && parts[1] == "reftable";
    }

    /// <summary>
    /// Whether a path below submodules' Git directories (<c>one/HEAD</c>, <c>libs/tool/refs/heads/main</c>) is a ref, a HEAD, an index or the configuration with its remotes.
    /// Objects and logs, which every commit and fetch writes by the hundred, are not.
    /// </summary>
    internal static bool InRepositoryState(string relative)
    {
        var parts = relative.Split('/');
        if (parts[^1].EndsWith(".lock", StringComparison.Ordinal) || parts.Contains("logs") || parts.Contains("objects")) return false;
        return parts[^1] is "HEAD" or "index" or "packed-refs" or "config" || parts[..^1].Any(part => part is "refs" or "reftable");
    }

    /// <summary>
    /// A digest of the repository state the targets cover, from file sizes and modification times only: equal digests
    /// mean no ref, HEAD, index or configuration moved. Null outside a repository. Costs one stat per loose ref; it reads no file content.
    /// A submodule that keeps its Git directory in its own folder is not covered.
    /// </summary>
    internal static long? Fingerprint(string? gitDirectory, string? commonDirectory)
    {
        if (gitDirectory is null || commonDirectory is null) return null;
        var hash = new HashCode();
        void Add(string path)
        {
            var info = new FileInfo(path);
            hash.Add(path, StringComparer.Ordinal);
            if (!info.Exists) { hash.Add(-1L); return; }
            hash.Add(info.Length);
            hash.Add(info.LastWriteTimeUtc.Ticks);
        }
        void Tree(string directory)
        {
            if (!Directory.Exists(directory)) { hash.Add(directory, StringComparer.Ordinal); return; }
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).Order(StringComparer.Ordinal))
                    Add(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { hash.Add(error.GetType().Name, StringComparer.Ordinal); }
        }
        try
        {
            Add(Path.Combine(gitDirectory, "HEAD"));
            Add(Path.Combine(gitDirectory, "index"));
            Add(Path.Combine(commonDirectory, "HEAD"));
            Add(Path.Combine(commonDirectory, "config"));
            Add(Path.Combine(gitDirectory, "config.worktree"));
            Add(Path.Combine(commonDirectory, "packed-refs"));
            Tree(Path.Combine(commonDirectory, "refs"));
            Tree(Path.Combine(commonDirectory, "reftable"));
            var worktrees = Path.Combine(commonDirectory, "worktrees");
            if (Directory.Exists(worktrees))
                foreach (var worktree in Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal))
                {
                    Add(Path.Combine(worktree, "HEAD"));
                    Tree(Path.Combine(worktree, "reftable"));
                }
            foreach (var submodule in Submodules.StoredGitDirectories(gitDirectory).Order(StringComparer.Ordinal))
            {
                foreach (var name in new[] { "HEAD", "index", "packed-refs", "config" }) Add(Path.Combine(submodule, name));
                Tree(Path.Combine(submodule, "refs"));
                Tree(Path.Combine(submodule, "reftable"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { hash.Add(error.GetType().Name, StringComparer.Ordinal); }
        return hash.ToHashCode();
    }
}