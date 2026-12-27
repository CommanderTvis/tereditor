using System.Collections.Concurrent;

using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

/// <summary>
/// The one reader of a project's submodules. Whether there are any is read from the index in this process
/// (<see cref="GitIndex"/>), so a project without submodules starts no Git run here. Everything a repository says about its
/// submodules (names, paths, URLs) is untrusted: it is checked before it is used and never run.
/// </summary>
internal static class Submodules
{
    internal const int DepthLimit = 8, CountLimit = 200, Parallel = 4;
    private const long ModulesFileLimit = 1024 * 1024;

    /// <summary>A path resolved to the repository that owns it. <see cref="Prefix"/> is the owner's folder below the project, empty for the project itself.</summary>
    internal sealed record Owned(string Root, string Path, string Prefix, GitIndex.Gitlink? Pointer)
    {
        internal bool IsInner => Prefix.Length > 0;
        /// <summary>A project-relative path at or below the owner, as the owner names it.</summary>
        internal string Inner(string path) => Prefix.Length == 0 ? path : path[(Prefix.Length + 1)..];
        /// <summary>The project-relative path of what the owner calls <paramref name="path"/>.</summary>
        internal string Outer(string path) => Prefix.Length == 0 ? path : Prefix + "/" + path;
    }

    /// <summary>One changed file as Git's status reports it, relative to the submodule.</summary>
    internal sealed record Reading(Submodule Submodule, string Root, IReadOnlyList<GitChange> Changes, bool Tracked);

    /// <summary>The submodule entries of the repository at <paramref name="root"/>; Git is asked only for an index this process does not understand.</summary>
    internal static async ValueTask<IReadOnlyList<GitIndex.Gitlink>> LinksAsync(string root, CancellationToken ct)
    {
        if (GitIndex.Gitlinks(root) is { } links) return links;
        if (await GitRepository.TryRunAsync(root, ct, "ls-files", "--stage", "-z") is not { } listing) return [];
        return GitIndex.Group(listing.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(row => row.StartsWith("160000 ", StringComparison.Ordinal)).Select(row =>
        {
            var tab = row.IndexOf('\t');
            var fields = row[..tab].Split(' ');
            return (row[(tab + 1)..], int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture), fields[1]);
        }));
    }

    /// <summary>The full path of a submodule's folder, or null when its path leaves the repository or passes a symbolic link.</summary>
    internal static string? Folder(string root, string path)
    {
        try { return path.Length == 0 || path.Contains('\0') ? null : ProjectServices.Contain(root, path); }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException or IOException) { return null; }
    }

    /// <summary>
    /// The Git directory of a checked-out submodule, or null when its folder holds none. Git must never run in a folder
    /// without one: it would climb to the project and answer, or act, for that.
    /// </summary>
    internal static string? GitDirectory(string folder)
    {
        var git = ProjectServices.ResolveGitDirectories(folder).GitDirectory;
        return git is not null && File.Exists(Path.Combine(git, "HEAD")) ? git : null;
    }

    /// <summary>Which repository owns <paramref name="path"/>: the project, or the innermost checked-out submodule above it.</summary>
    internal static async ValueTask<Owned> OwnerAsync(string root, string path, CancellationToken ct)
    {
        var inner = (Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path).TrimEnd('/');
        var (owner, prefix) = (root, "");
        for (var depth = 0; depth <= DepthLimit; depth++)
        {
            var link = (await LinksAsync(owner, ct)).FirstOrDefault(entry => inner == entry.Path || inner.StartsWith(entry.Path + "/", StringComparison.Ordinal));
            if (link is null) return new(owner, prefix.Length == 0 ? path : inner, prefix, null);
            if (inner == link.Path) return new(owner, inner, prefix, link);
            if (Folder(owner, link.Path) is not { } folder || GitDirectory(folder) is null) return new(owner, inner, prefix, null);
            (owner, inner, prefix) = (folder, inner[(link.Path.Length + 1)..], prefix.Length == 0 ? link.Path : prefix + "/" + link.Path);
        }
        return new(owner, inner, prefix, null);
    }

    /// <summary>The repository that owns what is in the folder at <paramref name="path"/>: for the folder of a checked-out submodule, the submodule.</summary>
    internal static async ValueTask<Owned> InsideAsync(string root, string path, CancellationToken ct)
    {
        var owner = await OwnerAsync(root, path, ct);
        return owner.Pointer is { } link && Folder(owner.Root, link.Path) is { } folder && GitDirectory(folder) is not null ? new(folder, "", owner.Outer(link.Path), null) : owner;
    }

    /// <summary>The scope a file of a submodule is read in: what is committed there shows as the submodule's own change, so every range means "uncommitted".</summary>
    internal static string InnerScope(string scope) => scope is "all" or "branch" or "pinned" ? "uncommitted" : scope;

    /// <summary>
    /// Every submodule below <paramref name="root"/>, each before those it holds, with its own uncommitted changes. One
    /// that cannot be read is reported as such and stops nothing else.
    /// </summary>
    internal static async Task<IReadOnlyList<Reading>> ReadAsync(string root, CancellationToken ct)
    {
        var links = await LinksAsync(root, ct);
        if (links.Count == 0) return [];
        using var slots = new SemaphoreSlim(Parallel);
        var room = CountLimit;
        return await Level(root, "", links, 0);

        async Task<IReadOnlyList<Reading>> Level(string repository, string prefix, IReadOnlyList<GitIndex.Gitlink> entries, int depth)
        {
            var modules = await ModulesAsync(repository, ct);
            var read = await Task.WhenAll(entries.Select(async link =>
            {
                if (Interlocked.Decrement(ref room) < 0) return (IReadOnlyList<Reading>)[];
                var reading = await One(repository, prefix, link, modules.GetValueOrDefault(link.Path)?.Name ?? link.Path);
                if (reading.Submodule.CheckedOutCommit.Length == 0 || depth + 1 >= DepthLimit) return [reading];
                var nested = await LinksAsync(reading.Root, ct);
                return nested.Count == 0 ? [reading] : [reading, .. await Level(reading.Root, reading.Submodule.Path, nested, depth + 1)];
            }));
            return [.. read.SelectMany(part => part)];
        }

        async Task<Reading> One(string repository, string prefix, GitIndex.Gitlink link, string name)
        {
            var submodule = new Submodule(name, prefix.Length == 0 ? link.Path : prefix + "/" + link.Path, link.Conflicted ? "" : link.Commit, "", "",
                link.Conflicted ? SubmoduleState.Conflict : SubmoduleState.NotCheckedOut)
            { Parent = prefix };
            if (Folder(repository, link.Path) is not { } folder)
                return new(submodule with { State = SubmoduleState.Unreadable, Detail = "Its path leaves the project or passes a symbolic link." }, "", [], false);
            if (GitDirectory(folder) is null) return new(submodule, folder, [], false);
            await slots.WaitAsync(ct);
            try
            {
                var status = await GitRepository.ProbeAsync(folder, ct, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignore-submodules=dirty", "--no-renames");
                if (!status.Succeeded) return new(submodule with { State = SubmoduleState.Unreadable, Detail = GitRepository.DisplayText(status.Error.Trim()) }, folder, [], false);
                var (commit, branch, changes) = ParseStatus(status.Output);
                return new(submodule with
                {
                    CheckedOutCommit = commit,
                    Branch = branch,
                    Changes = changes.Count,
                    State = link.Conflicted ? SubmoduleState.Conflict : commit == link.Commit ? SubmoduleState.Current : SubmoduleState.Different
                }, folder, changes, changes.Any(change => change.IndexStatus != "?"));
            }
            catch (IOException error) { return new(submodule with { State = SubmoduleState.Unreadable, Detail = GitRepository.DisplayText(error.Message) }, folder, [], false); }
            finally { slots.Release(); }
        }
    }

    /// <summary>Reads <c>status --porcelain=v2 --branch -z --no-renames</c>: the commit and branch, and one change per path in the letters of the first version.</summary>
    internal static (string Commit, string Branch, List<GitChange> Changes) ParseStatus(string status)
    {
        string commit = "", branch = "";
        var changes = new List<GitChange>();
        foreach (var row in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (row.StartsWith("# branch.oid ", StringComparison.Ordinal)) commit = row[13..] is { } id && id != "(initial)" ? id : "";
            else if (row.StartsWith("# branch.head ", StringComparison.Ordinal)) branch = row[14..] is { } head && head != "(detached)" ? head : "";
            else if (row.StartsWith("? ", StringComparison.Ordinal)) changes.Add(new(row[2..].TrimEnd('/'), "?", "?", null, 0, 0));
            else if (row[0] is '1' or 'u' && row.Split(' ', row[0] == '1' ? 9 : 11) is { } fields && fields.Length == (row[0] == '1' ? 9 : 11))
                changes.Add(new(fields[^1], fields[1][..1].Replace('.', ' '), fields[1][1..2].Replace('.', ' '), null, 0, 0)
                {
                    // Ordinary: hH hI. Conflicted: the ids of base, ours and theirs.
                    Pointer = fields[2][0] != 'S' ? null : row[0] == '1' ? new(Known(fields[6]), Known(fields[7])) : new(Known(fields[8]), Known(fields[9]), true)
                });
        }
        return (commit, branch, changes);

        static string Known(string id) => id.All(value => value == '0') ? "" : id;
    }

    /// <summary>What <c>.gitmodules</c> says about one path; <see cref="Skipped"/> is <c>update = none</c>: the project does not want it checked out unasked.</summary>
    internal sealed record Module(string Name, string Url, bool Skipped);

    private sealed record KnownModules(long Ticks, long Length, IReadOnlyDictionary<string, Module> Modules);
    private static readonly ConcurrentDictionary<string, KnownModules> ModulesCache = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, Module> NoModules = new Dictionary<string, Module>();

    /// <summary>
    /// The names and URLs <c>.gitmodules</c> gives, by path. Git parses the file, without following includes; only names Git
    /// itself would accept are kept. Of <c>update</c> only the word <c>none</c> means anything; a command in it is nothing to us.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, Module>> ModulesAsync(string root, CancellationToken ct)
    {
        var path = Path.Combine(root, ".gitmodules");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > ModulesFileLimit) return NoModules;
            var (ticks, length) = (info.LastWriteTimeUtc.Ticks, info.Length);
            if (ModulesCache.TryGetValue(path, out var known) && known.Ticks == ticks && known.Length == length) return known.Modules;
            if (await GitRepository.TryRunAsync(root, ct, "config", "--file", ".gitmodules", "-z", "--get-regexp", @"^submodule\..*\.(path|url|update)$") is not { } listing) return NoModules;
            var (paths, urls) = (new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));
            var skipped = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = row.IndexOf('\n');
                if (line < 0) continue;
                var (key, value) = (row[..line], row[(line + 1)..]);
                var dot = key.LastIndexOf('.');
                if (dot <= "submodule.".Length) continue;
                var name = key["submodule.".Length..dot];
                if (!SafeName(name)) continue;
                switch (key[dot..])
                {
                    case ".path": paths[name] = value; break;
                    case ".url": urls[name] = value; break;
                    case ".update" when value == "none": skipped.Add(name); break;
                }
            }
            var modules = new Dictionary<string, Module>(StringComparer.Ordinal);
            foreach (var (name, at) in paths) modules.TryAdd(at.TrimEnd('/'), new(name, urls.GetValueOrDefault(name) ?? "", skipped.Contains(name)));
            if (DateTime.UtcNow.Ticks - ticks > TimeSpan.TicksPerSecond * 2)
            {
                if (ModulesCache.Count >= 256) ModulesCache.Clear();
                ModulesCache[path] = new(ticks, length, modules);
            }
            return modules;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return NoModules; }
    }

    /// <summary>A name becomes a folder below <c>modules</c>, so it follows Git's rule for them, and never reads as an option.</summary>
    internal static bool SafeName(string name) => name.Length is > 0 and <= 1024 && name[0] is not ('-' or '/' or '\\') && !name.Any(char.IsControl) &&
        !name.Split('/', '\\').Any(part => part is ".." or "." or "") && !(OperatingSystem.IsWindows() && name.Contains(':'));

    /// <summary>A URL without its user info, for the screen and logs.</summary>
    internal static string ShownUrl(string url)
    {
        var shown = GitRepository.DisplayText(url);
        var scheme = shown.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return shown;
        var host = shown.AsSpan(scheme + 3);
        var end = host.IndexOf('/');
        var at = (end < 0 ? host : host[..end]).LastIndexOf('@');
        return at < 0 ? shown : string.Concat(shown.AsSpan(0, scheme + 3), host[(at + 1)..]);
    }

    /// <summary>
    /// Runs Git on a repository's Git directory alone. <c>--work-tree</c> is given because a submodule's configuration names
    /// a working tree that may be gone, and Git would refuse to start.
    /// </summary>
    internal static Task<GitRepository.Probe> InGitDirectoryAsync(string gitDirectory, CancellationToken ct, params string[] args) =>
        GitRepository.ProbeAsync(gitDirectory, ct, ["--git-dir=.", "--work-tree=.", .. args]);

    /// <summary>
    /// The working tree of a submodule whose Git directory is <paramref name="gitDirectory"/>. Git names the Git directory itself as the main
    /// worktree of such a repository, because the way back is only in its configuration. Null for every other folder. Reads files, runs nothing.
    /// </summary>
    internal static string? WorkingTree(string gitDirectory)
    {
        if (Path.Exists(Path.Combine(gitDirectory, ".git")) || !File.Exists(Path.Combine(gitDirectory, "HEAD"))) return null;
        try
        {
            foreach (var name in new[] { "config.worktree", "config" })
            {
                var file = new FileInfo(Path.Combine(gitDirectory, name));
                if (!file.Exists || file.Length > 1024 * 1024) continue;
                var core = false;
                foreach (var line in File.ReadLines(file.FullName).Select(line => line.Trim()))
                {
                    if (line.StartsWith('[')) { core = line.StartsWith("[core]", StringComparison.OrdinalIgnoreCase); continue; }
                    var equals = line.IndexOf('=');
                    if (!core || equals < 0 || !line[..equals].Trim().Equals("worktree", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line[(equals + 1)..].Trim();
                    if (value is ['"', .., '"']) value = value[1..^1];
                    var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal), gitDirectory));
                    // The folder has to point back, or it is not this repository's.
                    return GitDirectory(folder) is { } back && (Posix.RealPath(back) ?? back) == (Posix.RealPath(gitDirectory) ?? gitDirectory) ? Posix.RealPath(folder) ?? folder : null;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    /// <summary>The checked-out submodules, those of submodules included, as path in the project and folder on disk. Runs no Git.</summary>
    internal static async Task<IReadOnlyList<(string Path, string Folder)>> CheckedOutAsync(string root, CancellationToken ct)
    {
        var found = new List<(string Path, string Folder)>();
        await Level(root, "", 0);
        return found;

        async Task Level(string repository, string prefix, int depth)
        {
            if (depth >= DepthLimit) return;
            foreach (var link in await LinksAsync(repository, ct))
            {
                if (found.Count >= CountLimit) return;
                if (Folder(repository, link.Path) is not { } folder || GitDirectory(folder) is null) continue;
                found.Add((prefix + link.Path, folder));
                await Level(folder, prefix + link.Path + "/", depth + 1);
            }
        }
    }

    /// <summary>The Git directories of submodules kept below <paramref name="gitDirectory"/>, also those whose folder is gone. Links are not followed.</summary>
    internal static IReadOnlyList<string> StoredGitDirectories(string gitDirectory)
    {
        var found = new List<string>();
        Walk(Path.Combine(gitDirectory, "modules"), 0);
        return found;

        void Walk(string directory, int depth)
        {
            var info = new DirectoryInfo(directory);
            if (depth > 32 || found.Count >= CountLimit * 2 || !info.Exists || info.LinkTarget is not null) return;
            if (File.Exists(Path.Combine(directory, "HEAD")) && Directory.Exists(Path.Combine(directory, "objects")))
            {
                found.Add(directory);
                Walk(Path.Combine(directory, "modules"), depth + 1);
                return;
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) Walk(child, depth + 1);
        }
    }

    /// <summary>
    /// What deleting the linked worktree at <paramref name="path"/> would lose inside its submodules, one text per submodule: files
    /// not committed, commits no remote and no other checkout has, stashes. Empty when nothing would be lost. Ignored files are not
    /// looked at, as Git does not for the worktree itself.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> UnsavedAsync(string projectRoot, string path, CancellationToken ct)
    {
        var git = ProjectServices.ResolveGitDirectories(path).GitDirectory;
        if (git is null) return [];
        var losses = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var main = ProjectServices.ResolveGitDirectories(projectRoot).CommonDirectory;
        var stored = Path.Combine(git, "modules");
        await Level(path, projectRoot, "", 0);
        // Taken out of the working tree, but its commits still live only here.
        foreach (var orphan in StoredGitDirectories(git).Where(directory => !seen.Contains(directory)))
        {
            var name = Path.GetRelativePath(stored, orphan).Replace(Path.DirectorySeparatorChar, '/').Replace("/modules/", "/");
            await Add(name, orphan, null, main is null ? [] : [Path.Combine(main, "modules", Path.GetRelativePath(stored, orphan))]);
        }
        return losses;

        async Task Level(string repository, string counterpart, string prefix, int depth)
        {
            if (depth >= DepthLimit) return;
            foreach (var link in await LinksAsync(repository, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (Folder(repository, link.Path) is not { } folder) continue;
                var shown = prefix + link.Path;
                if (GitDirectory(folder) is not { } directory)
                {
                    // Files in a folder Git thinks is empty are in no repository, and Git's status does not name them.
                    if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) losses.Add($"{shown} (files that are in no repository)");
                    continue;
                }
                seen.Add(directory);
                var other = Path.Combine(counterpart, link.Path);
                string[] elsewhere = [.. new[] { GitDirectory(other), main is null || !Within(stored, directory) ? null : Path.Combine(main, "modules", Path.GetRelativePath(stored, directory)) }.OfType<string>()];
                await Add(shown, directory, folder, elsewhere);
                await Level(folder, other, shown + "/", depth + 1);
            }
        }

        async Task Add(string shown, string directory, string? folder, string[] elsewhere)
        {
            var parts = new List<string>();
            try
            {
                if (folder is not null)
                {
                    var status = await GitRepository.RunAsync(folder, ct, "status", "--porcelain", "-z", "--untracked-files=normal", "--ignore-submodules=dirty");
                    if (status.Length > 0) parts.Add("uncommitted changes");
                }
                // A Git directory that lives outside this worktree stays when the worktree goes.
                if (Within(git, directory) || Within(path, directory))
                {
                    if (await UnpushedAsync(directory, elsewhere, ct) is > 0 and var commits) parts.Add(commits == 1 ? "1 commit that is not pushed" : $"{commits} commits that are not pushed");
                    var stash = await InGitDirectoryAsync(directory, ct, "rev-list", "-g", "--count", "refs/stash", "--");
                    if (stash.Succeeded && int.TryParse(stash.Output.Trim(), out var stashes) && stashes > 0) parts.Add(stashes == 1 ? "1 stash" : $"{stashes} stashes");
                }
            }
            catch (IOException error) { parts.Add("could not be checked: " + GitRepository.DisplayText(error.Message)); }
            if (parts.Count > 0) losses.Add($"{shown} ({string.Join(", ", parts)})");
        }
    }

    private static bool Within(string directory, string path) => path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>How many commits of the checked-out commit and the branches are on no remote and reachable in none of the other Git directories.</summary>
    private static async Task<int> UnpushedAsync(string directory, IReadOnlyList<string> elsewhere, CancellationToken ct)
    {
        var tips = (await Read("for-each-ref", "--format=%(objectname)", "refs/heads")).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var head = await InGitDirectoryAsync(directory, ct, "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        if (head.Succeeded) tips.Add(head.Output.Trim());
        if (tips.Count == 0) return 0;
        if (await Count(tips) == 0) return 0;
        foreach (var other in elsewhere.Where(other => other != directory && File.Exists(Path.Combine(other, "HEAD"))))
            foreach (var tip in tips.Take(100).ToArray())
                // Fails when the other directory does not have the commit at all.
                if (await InGitDirectoryAsync(other, ct, "rev-list", "--count", tip, "--not", "--all", "HEAD", "--") is { Succeeded: true } kept && kept.Output.Trim() == "0") tips.Remove(tip);
        return tips.Count == 0 ? 0 : await Count(tips);

        async Task<string> Read(params string[] args) => await InGitDirectoryAsync(directory, ct, args) is { Succeeded: true } run ? run.Output : throw new IOException("Git cannot read it.");
        async Task<int> Count(IEnumerable<string> of) => int.Parse((await Read(["rev-list", "--count", .. of, "--not", "--remotes", "--"])).Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
}