namespace Tereditor.Host.Core;

/// <summary>
/// What a push would publish without its submodules: the rule of <c>git push --recurse-submodules=check</c>. The project's push
/// never pushes a submodule itself.
/// </summary>
internal static class SubmodulePush
{
    /// <summary>
    /// Says which submodules a push to <paramref name="remote"/> would record at a commit that no remote of the submodule has; null when there is none.
    /// As in Git, a submodule that is not checked out, lacks the commit or knows no remote branch is not judged,
    /// and one inside another is judged when that one is pushed.
    /// </summary>
    internal static async Task<string?> MissingAsync(string root, string remote, CancellationToken ct)
    {
        var links = await Submodules.LinksAsync(root, ct);
        if (links.Count == 0) return null;
        // Merges are compared with each parent, so a commit recorded only by a merge is seen too.
        var log = await GitRepository.RunAsync(root, ct, ["--literal-pathspecs", "log", "-m", "--format=", "--raw", "-z", "--no-abbrev", "--no-renames", "--ignore-submodules=none",
            "HEAD", "--not", "--remotes=" + remote, "--", .. links.Select(link => link.Path)]);
        var recorded = SubmoduleChanges.ParseRaw(log).Where(change => change.Pointer is { NewCommit.Length: > 0 })
            .GroupBy(change => change.Path, change => change.Pointer!.NewCommit, StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var group in recorded)
        {
            if (Submodules.Folder(root, group.Key) is not { } folder || Submodules.GitDirectory(folder) is null) continue;
            if (await GitRepository.TryRunAsync(folder, ct, "for-each-ref", "--count=1", "--format=%(objectname)", "refs/remotes") is not { Length: > 0 }) continue;
            // Asked in groups: a remote that was never fetched makes every commit of the history new to it.
            foreach (var commits in group.Distinct(StringComparer.Ordinal).Chunk(200))
            {
                if (await GitRepository.TryRunAsync(folder, ct, ["rev-list", "--ignore-missing", "--max-count=1", .. commits, "--not", "--remotes", "--"]) is not { Length: > 0 }) continue;
                missing.Add(group.Key);
                break;
            }
        }
        if (missing.Count == 0) return null;
        missing.Sort(StringComparer.Ordinal);
        var names = missing.Count <= 3 ? string.Join(", ", missing) : string.Join(", ", missing.Take(3)) + $" and {missing.Count - 3} more";
        return $"This branch uses commits that are not pushed in {(missing.Count == 1 ? "the submodule" : "the submodules")} {names}. Others cannot check them out until you push them there.";
    }
}