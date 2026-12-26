using System.Collections.Concurrent;

namespace Tereditor.Host.Core;

/// <summary>
/// The remotes of a project's checked-out submodules, and the folder a client means when it names one. Both start from the submodule entries
/// of the index (<see cref="Submodules"/>), so a path that came from a client only selects among them. A project without submodules runs no Git here.
/// </summary>
internal static class SubmoduleRemotes
{
    internal sealed record Reading(string Path, string Folder, IReadOnlyList<GitRemote> Remotes);

    // The configuration files a listing was read from. insteadOf in the user's own configuration is seen when the listing is older than Fresh.
    private sealed record Stamp(long Config, long ConfigLength, long Worktree, long WorktreeLength);
    private sealed record Known(Stamp Stamp, long At, IReadOnlyList<GitRemote> Remotes);

    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    private const int CacheLimit = 1000;
    private static readonly ConcurrentDictionary<string, Known> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// The remotes of every checked-out submodule below <paramref name="root"/>, by path. <paramref name="list"/> runs <c>git remote -v</c> in a folder and
    /// answers null when that failed; such a submodule keeps what was read before, or is left out. A submodule whose configuration did not change is not asked again.
    /// </summary>
    internal static async Task<IReadOnlyList<Reading>> ReadAsync(string root, Func<string, CancellationToken, Task<string?>> list, CancellationToken ct)
    {
        var folders = await Submodules.CheckedOutAsync(root, ct);
        if (folders.Count == 0) return [];
        using var slots = new SemaphoreSlim(Submodules.Parallel);
        var read = await Task.WhenAll(folders.OrderBy(at => at.Path, StringComparer.Ordinal).Select(async at =>
        {
            await slots.WaitAsync(ct);
            try { return await OneAsync(at.Folder, list, ct) is { } remotes ? new Reading(at.Path, at.Folder, remotes) : null; }
            finally { slots.Release(); }
        }));
        return [.. read.OfType<Reading>()];
    }

    private static async Task<IReadOnlyList<GitRemote>?> OneAsync(string folder, Func<string, CancellationToken, Task<string?>> list, CancellationToken ct)
    {
        var stamp = StampOf(folder);
        var before = Cache.GetValueOrDefault(folder);
        if (before is not null && stamp is not null && before.Stamp == stamp && Environment.TickCount64 - before.At < Fresh.TotalMilliseconds) return before.Remotes;
        if (await list(folder, ct) is not { } listing) return before?.Remotes;
        var remotes = GitRemotes.Parse(listing);
        // A file written this moment may change again within the resolution of its time.
        if (stamp is not null && DateTime.UtcNow.Ticks - Math.Max(stamp.Config, stamp.Worktree) > TimeSpan.TicksPerSecond * 2)
        {
            if (Cache.Count >= CacheLimit) Cache.Clear();
            Cache[folder] = new(stamp, Environment.TickCount64, remotes);
        }
        return remotes;
    }

    private static Stamp? StampOf(string folder)
    {
        try
        {
            var (git, common) = ProjectServices.ResolveGitDirectories(folder);
            if (git is null || common is null) return null;
            var (config, worktree) = (new FileInfo(Path.Combine(common, "config")), new FileInfo(Path.Combine(git, "config.worktree")));
            return config.Exists ? new(config.LastWriteTimeUtc.Ticks, config.Length, worktree.Exists ? worktree.LastWriteTimeUtc.Ticks : 0, worktree.Exists ? worktree.Length : -1) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The folder of the submodule at <paramref name="path"/>. It must be exactly the path of a submodule entry, of the project or of a
    /// checked-out submodule, and be checked out inside the project; anything else throws with a sentence for the screen.
    /// </summary>
    internal static async Task<string> FolderAsync(string root, string path, CancellationToken ct)
    {
        var shown = GitRepository.DisplayText(path);
        var owner = await Submodules.OwnerAsync(root, path, ct);
        if (owner.Pointer is not { } link || owner.Outer(link.Path) != path) throw new InvalidOperationException($"The submodule {shown} is gone. This workspace has no submodule there now.");
        if (Submodules.Folder(owner.Root, link.Path) is not { } folder) throw new InvalidOperationException($"The submodule {shown} cannot be used. Its path leaves the project or passes a symbolic link.");
        return Submodules.GitDirectory(folder) is not null ? folder : throw new InvalidOperationException($"The submodule {shown} is not checked out.");
    }
}
