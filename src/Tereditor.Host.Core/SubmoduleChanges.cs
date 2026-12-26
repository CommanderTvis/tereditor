using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

/// <summary>What Changes shows of submodules: their own changed files, a changed commit as one row, and its diff.</summary>
internal static class SubmoduleChanges
{
    private const string GitlinkMode = "160000";
    private const int ListedCommits = 100;

    /// <summary>
    /// Reads <c>diff --raw -z --no-abbrev --no-renames</c>. A submodule's commit becomes a <see cref="SubmodulePointer"/>; Git gives
    /// no commit for a working-tree side that differs from the index, so that side stays empty until <see cref="AddAsync"/> fills it.
    /// </summary>
    internal static List<GitChange> ParseRaw(string raw)
    {
        var parts = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<GitChange>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var fields = parts[i].TrimStart('\n').Split(' ');
            if (fields.Length != 5) continue;
            var change = new GitChange(parts[i + 1], " ", fields[4][..1], null, 0, 0);
            var (old, next) = (fields[0] == ":" + GitlinkMode, fields[1] == GitlinkMode);
            result.Add(old || next ? change with { Pointer = new(old ? Id(fields[2]) : "", next ? Id(fields[3]) : "") } : change);
        }
        return result;
    }

    private static string Id(string id) => id.All(value => value == '0') ? "" : id;

    /// <summary>
    /// Completes the project's own rows with the commits checked out in its submodules and appends the changed files inside
    /// them, each with the submodule that owns it. Their range is always "not committed there": what is committed shows as the changed commit.
    /// </summary>
    internal static async Task<IReadOnlyList<Submodule>> AddAsync(string root, List<GitChange> changes, string scope, CancellationToken ct)
    {
        var links = await Submodules.LinksAsync(root, ct);
        if (links.Count == 0) return [];
        var read = await Submodules.ReadAsync(root, ct);
        var byPath = read.ToDictionary(reading => reading.Submodule.Path, StringComparer.Ordinal);
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            if (links.FirstOrDefault(link => link.Path == change.Path) is { Conflicted: true } conflict)
                changes[index] = change with { Pointer = new(conflict.Ours ?? "", conflict.Theirs ?? "", true) };
            else if (change.Pointer is { NewCommit.Length: 0 } pointer && change.IndexStatus != "D" && change.WorktreeStatus != "D")
                changes[index] = change with { Pointer = pointer with { NewCommit = byPath.GetValueOrDefault(change.Path)?.Submodule.CheckedOutCommit ?? "" } };
        }
        // Git lists a conflicted submodule twice in some ranges; one row is enough.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        changes.RemoveAll(change => change.Pointer is not null && !seen.Add(change.Path));

        using var slots = new SemaphoreSlim(Submodules.Parallel);
        var inner = await Task.WhenAll(read.Where(reading => reading.Changes.Count > 0).Select(async reading =>
        {
            var staged = scope == "staged";
            var rows = staged ? reading.Changes.Where(change => change.IndexStatus is not (" " or "?")).ToArray() : reading.Changes;
            var stats = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
            if (reading.Tracked && rows.Any(change => change.Pointer is null && change.IndexStatus != "?"))
            {
                await slots.WaitAsync(ct);
                try
                {
                    if (await GitRepository.TryRunAsync(reading.Root, ct, "diff", "--no-renames", "--ignore-submodules=dirty", "--numstat", "-z", staged ? "--cached" : "HEAD", "--") is { } listing)
                        GitRepository.ParseNumstat(listing, stats);
                }
                catch (IOException) { }
                finally { slots.Release(); }
            }
            var prefix = reading.Submodule.Path + "/";
            return rows.Select(change =>
            {
                var path = prefix + change.Path;
                var pointer = change.Pointer is { Conflict: false } moved && change.WorktreeStatus is not (" " or "D") && !staged
                    ? moved with { NewCommit = byPath.GetValueOrDefault(path)?.Submodule.CheckedOutCommit ?? moved.NewCommit } : change.Pointer;
                var (added, removed) = pointer is null ? stats.GetValueOrDefault(change.Path) : default;
                return change with { Path = path, Submodule = reading.Submodule.Path, Pointer = pointer, Added = added, Removed = removed };
            }).ToArray();
        }));
        changes.AddRange(inner.SelectMany(rows => rows));
        return [.. read.Select(reading => reading.Submodule)];
    }

    /// <summary>The changed lines inside the submodules of a workspace, for its totals. The changed commit itself counts none.</summary>
    internal static async Task<(int Added, int Removed)> LinesAsync(string root, CancellationToken ct)
    {
        var total = (Added: 0, Removed: 0);
        foreach (var reading in (await Submodules.ReadAsync(root, ct)).Where(reading => reading.Tracked))
        {
            if (await GitRepository.TryRunAsync(reading.Root, ct, "diff", "--ignore-submodules=all", "--numstat", "-z", "HEAD", "--") is not { } listing) continue;
            var stats = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
            GitRepository.ParseNumstat(listing, stats);
            total = (total.Added + stats.Values.Sum(value => value.Added), total.Removed + stats.Values.Sum(value => value.Removed));
        }
        return total;
    }

    /// <summary>
    /// The diff of <paramref name="path"/> in <paramref name="repository"/> when either side is a submodule's commit; null when it is
    /// an ordinary file.
    /// </summary>
    internal static async Task<SubmoduleDiff?> DiffAsync(string repository, string path, string scope, string comparison, CancellationToken ct)
    {
        var link = (await Submodules.LinksAsync(repository, ct)).FirstOrDefault(entry => entry.Path == path);
        var folder = Submodules.Folder(repository, path);
        var checkedOut = folder is not null && Submodules.GitDirectory(folder) is not null;
        if (scope != "commit" && link is { Conflicted: true })
            return await CommitsAsync(new("conflict", link.Ours ?? "", link.Theirs ?? "") { BaseCommit = link.Base ?? "" }, checkedOut ? folder : null, ct);
        if (scope != "commit" && link is null && checkedOut) return new("repository", "", "");
        var range = await GitRepository.ResolveDiffRangeAsync(repository, path, scope, comparison, ct);
        var old = await CommitAsync(range.Original);
        var next = range.Modified is not null ? await CommitAsync(range.Modified)
            : link is null ? "" : checkedOut ? (await GitRepository.TryRunAsync(folder!, ct, "rev-parse", "--verify", "--quiet", "HEAD"))?.Trim() ?? link.Commit : link.Commit;
        if (old.Length == 0 && next.Length == 0) return null;
        return await CommitsAsync(new(old.Length == 0 ? "added" : next.Length == 0 ? "removed" : "changed", old, next), checkedOut ? folder : null, ct);

        async Task<string> CommitAsync(string? revision)
        {
            if (revision is null) return "";
            if (revision.Length == 0) return link?.Commit ?? "";
            var row = await GitRepository.TryRunAsync(repository, ct, "ls-tree", "-z", revision, "--", path);
            var fields = row?.Split('\t')[0].Split(' ');
            return fields is [GitlinkMode, _, var commit] ? commit : "";
        }
    }

    private static async Task<SubmoduleDiff> CommitsAsync(SubmoduleDiff diff, string? folder, CancellationToken ct)
    {
        if (folder is null || diff.OldCommit.Length == 0 || diff.NewCommit.Length == 0 || diff.OldCommit == diff.NewCommit) return diff;
        // A side that is not here fails, which only means that the commits between cannot be listed.
        if (await GitRepository.TryRunAsync(folder, ct, "rev-list", "--count", "--left-right", "--end-of-options", diff.OldCommit + "..." + diff.NewCommit, "--") is not { } counts) return diff;
        var fields = counts.Trim().Split('\t');
        if (fields.Length != 2 || !int.TryParse(fields[0], out var removed) || !int.TryParse(fields[1], out var added)) return diff;
        return diff with
        {
            Known = true,
            AddedCount = added,
            RemovedCount = removed,
            Added = added == 0 ? [] : await GitRepository.LogAsync(folder, diff.OldCommit, diff.NewCommit, ListedCommits, ct),
            Removed = removed == 0 ? [] : await GitRepository.LogAsync(folder, diff.NewCommit, diff.OldCommit, ListedCommits, ct)
        };
    }

    /// <summary>The diff as text, in the form Git gives a changed submodule commit.</summary>
    internal static string Text(string path, SubmoduleDiff diff)
    {
        if (diff.Kind == "repository") return $"diff --git a/{path} b/{path}\nnew file mode 160000\n";
        static string Line(char sign, string commit) => commit.Length == 0 ? "" : $"{sign}Subproject commit {commit}\n";
        var mode = diff.Kind switch { "added" => "new file mode 160000\n", "removed" => "deleted file mode 160000\n", _ => "" };
        return $"diff --git a/{path} b/{path}\n{mode}--- {(diff.OldCommit.Length == 0 ? "/dev/null" : "a/" + path)}\n+++ {(diff.NewCommit.Length == 0 ? "/dev/null" : "b/" + path)}\n" +
            $"@@ -{(diff.OldCommit.Length == 0 ? "0,0" : "1")} +{(diff.NewCommit.Length == 0 ? "0,0" : "1")} @@\n{Line('-', diff.OldCommit)}{Line('+', diff.NewCommit)}";
    }

    /// <summary>
    /// Puts a submodule back on the commit HEAD records, in the folder and in the index. Refuses whenever something would be
    /// lost: uncommitted changes, or commits that only the detached HEAD holds.
    /// </summary>
    internal static async Task RestoreAsync(string root, string path, CancellationToken ct)
    {
        var owner = await Submodules.OwnerAsync(root, path, ct);
        if (owner.Pointer is not { } link) throw new InvalidOperationException($"{path} is not a submodule.");
        if (link.Conflicted) throw new InvalidOperationException($"{path} is in a merge conflict. Check out the commit you want in it, then stage it.");
        var row = await GitRepository.TryRunAsync(owner.Root, ct, "ls-tree", "-z", "HEAD", "--", owner.Path);
        if (row?.Split('\t')[0].Split(' ') is not [GitlinkMode, _, var target]) throw new InvalidOperationException($"{path} is new, so there is no recorded commit to go back to.");
        var folder = Submodules.Folder(owner.Root, owner.Path) ?? throw new InvalidOperationException($"{path} leaves the project or passes a symbolic link.");
        if (Submodules.GitDirectory(folder) is not null)
        {
            var status = await GitRepository.RunAsync(folder, ct, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=no", "--ignore-submodules=dirty", "--no-renames");
            var (current, branch, changes) = Submodules.ParseStatus(status);
            if (current != target)
            {
                // A nested submodule that only sits on another commit is moved along below, never lost: its own commits stay where they are.
                if (changes.Any(change => change.Pointer is null || change.IndexStatus != " " || change.Pointer.Conflict))
                    throw new InvalidOperationException($"{path} has uncommitted changes. Commit or revert them first.");
                if (!(await GitRepository.ProbeAsync(folder, ct, "cat-file", "-e", target + "^{commit}")).Succeeded)
                    throw new InvalidOperationException($"The recorded commit {target[..7]} is not on this computer. Fetch in {path} first.");
                if (branch.Length == 0 && (await GitRepository.RunAsync(folder, ct, "rev-list", "--max-count=1", current, "--not", target, "--branches", "--remotes", "--tags")).Trim().Length > 0)
                    throw new InvalidOperationException($"Commit {current[..7]} in {path} is on no branch and would be lost. Create a branch for it first.");
                var before = await Submodules.LinksAsync(folder, ct);
                var steady = new List<GitIndex.Gitlink>();
                foreach (var nested in before.Where(nested => !nested.Conflicted))
                    if (Submodules.Folder(folder, nested.Path) is { } at && Submodules.GitDirectory(at) is not null &&
                        (await GitRepository.TryRunAsync(at, ct, "rev-parse", "--verify", "--quiet", "HEAD"))?.Trim() == nested.Commit) steady.Add(nested);
                await GitRepository.RunAsync(folder, ct, "checkout", "--quiet", "--detach", target, "--");
                foreach (var nested in (await Submodules.LinksAsync(folder, ct)).Where(nested => steady.Any(was => was.Path == nested.Path && was.Commit != nested.Commit)))
                    // One that cannot follow shows as changed inside this submodule, where it can be handled on its own.
                    try { await RestoreAsync(folder, nested.Path, ct); } catch (Exception error) when (error is InvalidOperationException or IOException) { }
            }
        }
        if (link.Commit != target) await GitRepository.RunAsync(owner.Root, ct, "restore", "--staged", "--", owner.Path);
    }
}