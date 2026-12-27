using System.Collections.Concurrent;
using System.Text.RegularExpressions;

using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

/// <summary>
/// Checks submodules out in a workspace, one job per workspace, in the background. A new workspace gets them from the copies on
/// this disk and never from the network; a clone and the user's own click use Git's <c>submodule update</c>. The status travels
/// with the workspace's file changes, so every window shows it and any of them can cancel.
/// </summary>
internal static partial class SubmoduleCheckouts
{
    /// <summary>The bound on one submodule: as long as a clone may take.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);
    // A finished run is told to windows that open the workspace soon after, then forgotten.
    private static readonly TimeSpan Remembered = TimeSpan.FromMinutes(10);

    // No transport but local files, no lazy fetch of a partial clone, and no download by Git LFS: a new workspace uses no network.
    private static readonly Dictionary<string, string?> Offline = new()
    {
        ["LC_ALL"] = "C",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_ALLOW_PROTOCOL"] = "file",
        ["GIT_NO_LAZY_FETCH"] = "1",
        ["GIT_LFS_SKIP_SMUDGE"] = "1"
    };

    private sealed class Job(string root, bool network)
    {
        internal string Root { get; } = root;
        internal CancellationTokenSource Cancel { get; } = new();
        private readonly Lock gate = new();
        internal volatile SubmoduleCheckout Status = new(Guid.NewGuid().ToString("N"), true, 0, 0, "") { Network = network };
        internal Task Work = Task.CompletedTask;
        internal long Ended;

        internal void Change(Func<SubmoduleCheckout, SubmoduleCheckout> change)
        {
            lock (gate) Status = change(Status);
            Changed?.Invoke(Root);
        }
        internal void Found(int count) => Change(status => status with { Total = status.Total + count });
        internal void Begin(string path) => Change(status => status with { Current = path });
        internal void Finished(SubmoduleFailure? failure) => Change(status => status with { Done = status.Done + 1, Failures = failure is null ? status.Failures : [.. status.Failures, failure] });
    }

    private static readonly ConcurrentDictionary<string, Job> Jobs = new(StringComparer.Ordinal);

    /// <summary>Raised with the workspace root whenever its job moved.</summary>
    internal static event Action<string>? Changed;

    /// <summary>One spelling per folder: a workspace is created by its given path and opened by its real one.</summary>
    internal static string Key(string root) => Path.TrimEndingDirectorySeparator(Posix.RealPath(root) ?? Path.GetFullPath(root));

    /// <summary>The workspace's running or last check-out, or null.</summary>
    internal static SubmoduleCheckout? Status(string root)
    {
        if (!Jobs.TryGetValue(Key(root), out var job)) return null;
        if (job.Status.Running || Environment.TickCount64 - Volatile.Read(ref job.Ended) < Remembered.TotalMilliseconds) return job.Status;
        Jobs.TryRemove(new(Key(root), job));
        return null;
    }

    /// <summary>Stops the workspace's check-out and waits until it left nothing half done.</summary>
    internal static async Task StopAsync(string root)
    {
        if (!Jobs.TryGetValue(Key(root), out var job) || !job.Status.Running) return;
        await job.Cancel.CancelAsync();
        await job.Work;
    }

    /// <summary>Waits, at most <paramref name="timeout"/>, for a running check-out; true when none runs any more.</summary>
    internal static async Task<bool> WhenDoneAsync(string root, TimeSpan timeout, CancellationToken ct)
    {
        if (!Jobs.TryGetValue(Key(root), out var job)) return true;
        try { await job.Work.WaitAsync(timeout, ct); return true; }
        catch (TimeoutException) { return false; }
    }

    private static Job? Start(string root, bool network, Func<Job, CancellationToken, Task> work)
    {
        root = Key(root);
        var job = new Job(root, network);
        var added = Jobs.AddOrUpdate(root, job, (_, current) => current.Status.Running ? current : job);
        if (added != job) return null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.Work = Task.Run(async () =>
        {
            await ready.Task;
            var canceled = false;
            SubmoduleFailure? failure = null;
            try { await work(job, job.Cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { failure = new("", Shown(error.Message), false); }
            Volatile.Write(ref job.Ended, Environment.TickCount64);
            job.Change(status => status with { Running = false, Current = "", Canceled = canceled, Failures = failure is null ? status.Failures : [.. status.Failures, failure] });
        });
        ready.SetResult();
        return job;
    }

    /// <summary>
    /// Gives the new workspace <paramref name="target"/> the submodules checked out in <paramref name="source"/>, at the commits the new
    /// branch records. Starts nothing for a project without submodules.
    /// </summary>
    internal static void StartLocal(string source, string project, string target)
    {
        if (GitIndex.Gitlinks(target) is { Count: 0 }) return;
        Start(target, false, async (job, ct) =>
        {
            await LocalLevel(job, [source, project], target, "", 0, ct);
            // What the project keeps warm inside its submodules can only follow once they are there.
            foreach (var (path, _) in await Submodules.CheckedOutAsync(target, ct))
                if (Submodules.Folder(project, path) is { } folder && Submodules.GitDirectory(folder) is not null)
                    await WorkspaceClone.CloneConfiguredAsync(project, target, ct, inside: path);
        });
    }

    /// <summary>Checks out over the network: <paramref name="paths"/>, or every submodule that is not checked out. <paramref name="automatic"/> leaves out those the project marks as not to be checked out.</summary>
    internal static bool StartNetwork(string root, IReadOnlyList<string> paths, bool automatic = false)
    {
        if (GitIndex.Gitlinks(root) is { Count: 0 }) return false;
        return Start(root, true, async (job, ct) =>
        {
            if (paths.Count == 0) { await NetworkLevel(job, root, "", null, automatic, 0, ct); return; }
            foreach (var path in paths)
            {
                var owner = await Submodules.OwnerAsync(root, path, ct);
                if (owner.Pointer is null) throw new ArgumentException($"{path} is not a submodule.");
                await NetworkLevel(job, owner.Root, owner.Prefix, owner.Path, false, 0, ct);
            }
        }) is not null;
    }

    private static string Join(string prefix, string path) => prefix.Length == 0 ? path : prefix + "/" + path;

    private static async Task NetworkLevel(Job job, string repository, string prefix, string? only, bool automatic, int depth, CancellationToken ct)
    {
        if (depth >= Submodules.DepthLimit) return;
        var modules = await Submodules.ModulesAsync(repository, ct);
        var links = (await Submodules.LinksAsync(repository, ct)).Where(link => !link.Conflicted && (only is null || link.Path == only))
            .Where(link => !automatic || modules.GetValueOrDefault(link.Path) is { Skipped: false }).Take(Submodules.CountLimit).ToArray();
        job.Found(links.Length);
        foreach (var link in links)
        {
            ct.ThrowIfCancellationRequested();
            var shown = Join(prefix, link.Path);
            job.Begin(shown);
            SubmoduleFailure? failure = null;
            var folder = Submodules.Folder(repository, link.Path);
            if (folder is null) failure = new(shown, "Its path leaves the project or passes a symbolic link.", false);
            else if (!modules.ContainsKey(link.Path)) failure = new(shown, "The project's .gitmodules does not name a usable remote for it.", false);
            else if (Submodules.GitDirectory(folder) is null)
            {
                // --checkout overrides whatever update way a configuration names, so nothing but a checkout can run. Which
                // transports a submodule may use stays Git's own rule (file and ext are off unless the user's Git allows them).
                var run = await GitRepository.RunBoundedAsync(repository, ["--literal-pathspecs", "submodule", "update", "--init", "--checkout", "--", link.Path], new(Budget, Network: true), ct);
                if (!run.Ok) failure = new(shown, run.Failure == Tereditor.Plugins.Api.Host.GitRunFailure.Timeout ? "The check-out did not finish within ten minutes." : Reason(run.Err), true);
            }
            job.Finished(failure);
            if (failure is null && folder is not null) await NetworkLevel(job, folder, shown, null, automatic, depth + 1, ct);
        }
    }

    // sources: the same repository in the workspace the new one comes from, then in the project's own folder.
    private static async Task LocalLevel(Job job, IReadOnlyList<string> sources, string target, string prefix, int depth, CancellationToken ct)
    {
        if (depth >= Submodules.DepthLimit) return;
        var links = await Submodules.LinksAsync(target, ct);
        if (links.Count == 0) return;
        var modules = await Submodules.ModulesAsync(target, ct);
        var from = new List<(IReadOnlyDictionary<string, string> Paths, string Root)>();
        foreach (var source in sources.Distinct())
            from.Add(((await Submodules.ModulesAsync(source, ct)).GroupBy(entry => entry.Value.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal), source));
        var work = new List<(GitIndex.Gitlink Link, string Name, string[] Folders)>();
        foreach (var link in links.Take(Submodules.CountLimit))
        {
            // The branch may keep the submodule at another path than the source does: the name is what stays.
            var name = modules.GetValueOrDefault(link.Path)?.Name;
            if (name is null) continue;
            string?[] folders = [.. from.Select(source => Submodules.Folder(source.Root, source.Paths.GetValueOrDefault(name) ?? link.Path) is { } folder && Submodules.GitDirectory(folder) is not null ? folder : null)];
            if (folders[0] is not null) work.Add((link, name, [.. folders.OfType<string>()]));
        }
        job.Found(work.Count);
        foreach (var (link, name, folders) in work)
        {
            ct.ThrowIfCancellationRequested();
            var shown = Join(prefix, link.Path);
            job.Begin(shown);
            var failure = await LocalOne(folders, target, link, name, shown, ct);
            job.Finished(failure);
            if (failure is null) await LocalLevel(job, folders, Path.Combine(target, link.Path), shown, depth + 1, ct);
        }
    }

    /// <summary>
    /// One submodule from a copy on this disk: a local clone of its Git directory (objects are hard links where the disk allows it, so it
    /// is quick, small and stays whole when the source goes), with the source's remotes and what was last fetched from them, but none of
    /// its branches. A commit that is on no remote therefore still shows as not pushed.
    /// </summary>
    private static async Task<SubmoduleFailure?> LocalOne(IReadOnlyList<string> folders, string target, GitIndex.Gitlink link, string name, string shown, CancellationToken ct)
    {
        if (Submodules.Folder(target, link.Path) is not { } folder) return new(shown, "Its path leaves the project or passes a symbolic link.", false);
        if (Submodules.GitDirectory(folder) is not null) return null;
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) return new(shown, "Its folder already holds files.", false);
        string? source = null;
        foreach (var candidate in folders.Select(Submodules.GitDirectory).OfType<string>())
            if ((await Run(candidate, ct, "--git-dir=.", "--work-tree=.", "cat-file", "-e", link.Commit + "^{commit}")).ExitCode == 0) { source = candidate; break; }
        if (source is null) return new(shown, $"Commit {Short(link.Commit)} is not on this computer yet.", true);
        if (ProjectServices.ResolveGitDirectories(target).GitDirectory is not { } parent) return new(shown, "The workspace is no repository any more.", false);
        var store = Path.Combine(parent, "modules", name);
        // Left by a submodule that was here before. It may hold work, so Git, not this copy, decides about it.
        if (Path.Exists(store)) return new(shown, "Git already keeps a copy of it for this workspace.", true);
        var stage = Path.Combine(parent, ".tereditor-submodule-" + Guid.NewGuid().ToString("N"));
        var placed = false;
        try
        {
            await Must(parent, ct, "clone", "--quiet", "--bare", "--local", "--dissociate", "--no-tags", "--", source, stage);
            await Must(stage, ct, "update-ref", "--no-deref", "HEAD", link.Commit);
            await CopyRefsAsync(source, stage, ct);
            await CopyConfigAsync(source, stage, ct);
            await Must(stage, ct, "config", "core.worktree", Path.GetRelativePath(store, folder).Replace(Path.DirectorySeparatorChar, '/'));
            await Must(stage, ct, "config", "core.bare", "false");
            if (Directory.Exists(Path.Combine(source, "lfs", "objects")))
            {
                Directory.CreateDirectory(Path.Combine(stage, "lfs"));
                await Task.Run(() => WorkspaceClone.TryClone(Path.Combine(source, "lfs", "objects"), Path.Combine(stage, "lfs", "objects")), ct);
            }
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            placed = true;
            Directory.Move(stage, store);
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, ".git"), "gitdir: " + Path.GetRelativePath(folder, store).Replace(Path.DirectorySeparatorChar, '/') + "\n", ct);
            await Must(folder, ct, "-c", "submodule.recurse=false", "-c", "advice.detachedHead=false", "checkout", "--quiet", "--force", "--detach", link.Commit);
            // Fills in what the copied store has; it never downloads.
            if (Directory.Exists(Path.Combine(store, "lfs"))) await Run(folder, ct, "lfs", "checkout");
            await ActivateAsync(folders, target, name, ct);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException)
        {
            await CleanAsync(source, link.Commit, folder, store, stage, placed);
            if (error is OperationCanceledException) throw;
            return new(shown, Shown(error.Message), true);
        }
    }

    // Only files the commit holds are removed, so anything someone else put into the folder meanwhile stays.
    private static async Task CleanAsync(string source, string commit, string folder, string store, string stage, bool placed)
    {
        try
        {
            if (placed && Directory.Exists(folder))
            {
                var listed = await Run(source, CancellationToken.None, "--git-dir=.", "--work-tree=.", "ls-tree", "-r", "--name-only", "-z", "--full-tree", commit);
                var files = listed.ExitCode == 0 ? listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
                foreach (var file in files)
                    if (Submodules.Folder(folder, file) is { } full && File.Exists(full)) File.Delete(full);
                File.Delete(Path.Combine(folder, ".git"));
                foreach (var directory in files.Select(Path.GetDirectoryName).OfType<string>().Where(at => at.Length > 0).SelectMany(Parents).Distinct().OrderByDescending(at => at.Length))
                    if (Path.Combine(folder, directory) is var full && Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any()) Directory.Delete(full);
            }
            foreach (var directory in placed ? new[] { stage, store } : [stage])
                if (Directory.Exists(directory)) { MakeDeletable(directory); Directory.Delete(directory, true); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException) { System.Diagnostics.Trace.TraceWarning("Could not clean up a submodule check-out: " + error.Message); }

        static IEnumerable<string> Parents(string path)
        {
            for (var at = path; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at)) yield return at;
        }
        // Objects are read-only files, which only Windows refuses to delete.
        static void MakeDeletable(string directory)
        {
            if (!OperatingSystem.IsWindows()) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    // The clone has the source's branches as its own; what it should have instead is what the source knows of the remotes, and its tags.
    private static async Task CopyRefsAsync(string source, string stage, CancellationToken ct)
    {
        var commands = new System.Text.StringBuilder();
        foreach (var name in (await Must(stage, ct, "for-each-ref", "--format=%(refname)", "refs/heads")).Split('\n', StringSplitOptions.RemoveEmptyEntries)) commands.Append("delete ").Append(name).Append('\n');
        var symbolic = new List<(string Name, string To)>();
        foreach (var row in (await Must(source, ct, "--git-dir=.", "--work-tree=.", "for-each-ref", "--format=%(refname)%09%(objectname)%09%(symref)", "refs/remotes", "refs/tags")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = row.Split('\t');
            if (fields.Length != 3) continue;
            if (fields[2].Length > 0) symbolic.Add((fields[0], fields[2]));
            else commands.Append("update ").Append(fields[0]).Append(' ').Append(fields[1]).Append('\n');
        }
        if (commands.Length > 0 && await GitRepository.RunBoundedAsync(stage, ["update-ref", "--stdin"], new(Budget), ct, commands.ToString()) is { Ok: false } failed) throw new IOException(failed.Err);
        foreach (var (name, to) in symbolic) await Run(stage, ct, "symbolic-ref", name, to);
    }

    // The remote is the submodule's real one, not the folder it was copied from. A partial clone stays one.
    private static async Task CopyConfigAsync(string source, string stage, CancellationToken ct)
    {
        await Run(stage, ct, "config", "--remove-section", "remote.origin");
        foreach (var (key, value) in await ConfigAsync(Path.Combine(source, "config"), @"^(remote\..*\.(url|pushurl|fetch|promisor|partialclonefilter|tagopt)|extensions\.partialclone)$", source, ct))
        {
            if (key == "extensions.partialclone") await Must(stage, ct, "config", "core.repositoryformatversion", "1");
            await Must(stage, ct, "config", "--add", key, value);
        }
    }

    // Git calls a submodule initialized when its repository's configuration has a URL for it. Worktrees share that of the project; a
    // submodule's own copy starts without.
    private static async Task ActivateAsync(IReadOnlyList<string> folders, string target, string name, CancellationToken ct)
    {
        var config = Path.Combine(ProjectServices.ResolveGitDirectories(target).CommonDirectory!, "config");
        if ((await Run(target, ct, "config", "--file", config, "--get", $"submodule.{name}.url")).ExitCode == 0) return;
        foreach (var url in new[] { await RemoteUrlAsync(folders[0], ct) }.OfType<string>())
        {
            await Must(target, ct, "config", "--file", config, $"submodule.{name}.active", "true");
            await Must(target, ct, "config", "--file", config, $"submodule.{name}.url", url);
        }
    }

    private static async Task<string?> RemoteUrlAsync(string folder, CancellationToken ct) =>
        await Run(folder, ct, "config", "--get", "remote.origin.url") is { ExitCode: 0 } run && run.Output.TrimEnd('\n') is { Length: > 0 } url ? url : null;

    /// <summary>Entries of one configuration file, in order; values may hold anything but NUL.</summary>
    internal static async Task<IReadOnlyList<(string Key, string Value)>> ConfigAsync(string file, string pattern, string directory, CancellationToken ct)
    {
        var run = await Run(directory, ct, "config", "--file", file, "-z", "--get-regexp", pattern);
        if (run.ExitCode != 0) return [];
        return [.. run.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row => row.IndexOf('\n') is var line and >= 0 ? (row[..line], row[(line + 1)..]) : (row, ""))];
    }

    private static Task<ChildProcess.Result> Run(string directory, CancellationToken ct, params string[] args)
    {
        Interlocked.Increment(ref GitRepository.Invocations);
        return ChildProcess.RunAsync("git", directory, ["--literal-pathspecs", "-c", "core.quotepath=false", .. args], Budget, ct, Offline);
    }

    private static async Task<string> Must(string directory, CancellationToken ct, params string[] args)
    {
        var run = await Run(directory, ct, args);
        return run.ExitCode == 0 ? run.Output : throw new IOException(Reason(run.Error));
    }

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    // Git's own last word on it, without the hints around it.
    private static string Reason(string error)
    {
        var lines = error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var line = lines.FirstOrDefault(text => text.StartsWith("fatal: ", StringComparison.Ordinal) && !text.Contains("submodule path", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(text => text.StartsWith("fatal: ", StringComparison.Ordinal) || text.StartsWith("error: ", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "Git gave no reason.";
        return Shown(line.StartsWith("fatal: ", StringComparison.Ordinal) || line.StartsWith("error: ", StringComparison.Ordinal) ? line[7..] : line);
    }

    /// <summary>Text from Git for the screen: no control characters, no user info in a URL, and not endless.</summary>
    internal static string Shown(string text)
    {
        var shown = UserInfo().Replace(GitRepository.DisplayText(text), "://");
        return shown.Length <= 300 ? shown : shown[..300] + "…";
    }

    [GeneratedRegex(@"://[^/\s'""]*@")]
    private static partial Regex UserInfo();
}