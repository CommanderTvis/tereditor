namespace Tereditor.Host.Core;

/// <summary>
/// The host's filesystem watchers, one set per workspace root however many subscriptions listen. A set is
/// rebuilt when its root was replaced by another directory or its watcher failed, stopped when its root is gone
/// until the next visit, released with its last subscriber, and may be started ahead of the first subscriber from a bounded pre-warm pool. Whatever in the host needs
/// to watch a whole workspace, plugins included, subscribes here instead of creating a recursive watcher of its own.
/// </summary>
internal static partial class WorkspaceWatches
{
    internal const int PrewarmLimit = 8;

    private sealed class Entry(string root, Action<FileSystemWatcher, Action<Exception>>? startWatcher = null)
    {
        public string Root { get; } = root;
        public Action<FileSystemWatcher, Action<Exception>>? StartWatcher { get; } = startWatcher;
        public Timer? Retry { get; set; }
        public int Failures { get; set; }
        public bool Failed { get; set; }
        public bool Replaced { get; set; }
        // Whether the set last started on a directory that was there, so its going away is logged once.
        public bool Present { get; set; }
        public long StartedAt { get; set; }
        public Dictionary<long, (string Owner, Action<string?> Changed, Action? Git)> Subscribers { get; } = [];
        public List<FileSystemWatcher> Watchers { get; set; } = [];
        public HashSet<FileSystemWatcher> Enabled { get; } = [];
        /// <summary>Each Git folder the set watches and whether it existed when the set started.</summary>
        public Dictionary<string, bool> GitFolders { get; } = new(StringComparer.Ordinal);
        public Dictionary<FileSystemWatcher, long> Identities { get; } = [];
        public DateTime Identity { get; set; }
        public int Generation { get; set; }
        public long Warmed { get; set; }
        // The Git metadata digest last verified, null once a Git event told the subscribers about whatever followed it.
        public long? Fingerprint { get; set; }
        // Git folders that did not exist when the set started; the common directory's watcher reports them appearing.
    }

    private sealed class Subscription(Entry entry, long id) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate)
                if (entry.Subscribers.Remove(id, out var subscription))
                {
                    WatcherTelemetry.Log.Lease("release", entry.Root, id, subscription.Owner);
                    if (entry.Subscribers.Count == 0) Remove(entry);
                }
        }
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static long clock;
    private static long leaseId;
    private static long created;
    private static long disposed;

    /// <summary>
    /// Calls <paramref name="changed"/> with a workspace-relative path, or null when everything must be re-read. A
    /// repository change (a ref, a worktree's HEAD, the index) calls <paramref name="git"/> when given, else
    /// <paramref name="changed"/> with null.
    /// </summary>
    internal static IDisposable Subscribe(string root, Action<string?> changed, Action<FileSystemWatcher, Action<Exception>>? startWatcher = null, string owner = "project-stream", Action? git = null)
    {
        root = Normalize(root);
        lock (Gate)
        {
            var entry = Ensure(root, startWatcher);
            var id = ++leaseId;
            entry.Subscribers.Add(id, (owner, changed, git));
            WatcherTelemetry.Log.Lease("acquire", root, id, owner);
            return new Subscription(entry, id);
        }
    }

    /// <summary>Starts watching a workspace a client is about to open. The pool keeps the most recent few without subscribers.</summary>
    internal static void Prewarm(string root)
    {
        root = Normalize(root);
        lock (Gate)
        {
            if (!Directory.Exists(root)) { Reap(); return; }
            try { Ensure(root).Warmed = ++clock; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.Error.WriteLine($"Could not pre-warm the watcher for {root}: {error.Message}");
                return;
            }
            var idle = Entries.Values.Where(entry => entry.Subscribers.Count == 0).OrderBy(entry => entry.Warmed).ToArray();
            foreach (var oldest in idle.Take(Math.Max(0, idle.Length - PrewarmLimit))) Remove(oldest);
        }
    }

    /// <summary>
    /// The safety net for a file system whose events go missing: compares the repository's metadata digest with the one
    /// last verified and sends a repository change when it moved. The first call for a watcher set only records it. Runs
    /// on the caller's thread and stats files, so callers are off the UI thread; the lock is never held across the reads.
    /// </summary>
    internal static void Verify(string root)
    {
        root = Normalize(root);
        Entry? entry;
        lock (Gate) entry = Entries.GetValueOrDefault(root);
        if (entry is null) return;
        var (gitDirectory, commonDirectory) = GitMetadata.Find(root);
        var digest = GitMetadata.Fingerprint(gitDirectory, commonDirectory);
        if (digest is null) return;
        bool moved;
        lock (Gate)
        {
            if (Entries.GetValueOrDefault(root) != entry) return;
            moved = entry.Fingerprint is { } known && known != digest;
            entry.Fingerprint = digest;
        }
        if (moved)
        {
            WatcherTelemetry.Log.Watcher("verified-change", root, commonDirectory!, entry.Generation, 0);
            NotifyGit(entry, keep: true);
        }
    }

    /// <summary>Drops a pre-warmed watcher of a workspace that is gone; one with subscribers ends with them.</summary>
    internal static void Forget(string root)
    {
        root = Normalize(root);
        lock (Gate)
            if (Entries.TryGetValue(root, out var entry) && entry.Subscribers.Count == 0) Remove(entry);
    }

    /// <summary>Subscribers and how many times the root's watchers were started, or null when it is not watched.</summary>
    internal static (int Subscribers, int Generation)? Inspect(string root)
    {
        root = Normalize(root);
        lock (Gate) return Entries.TryGetValue(root, out var entry) ? (entry.Subscribers.Count, entry.Generation) : null;
    }

    private static Entry Ensure(string root, Action<FileSystemWatcher, Action<Exception>>? startWatcher = null)
    {
        Reap();
        if (Entries.TryGetValue(root, out var entry))
        {
            // The same path can become another directory (a worktree removed and created again); its watchers follow the old one.
            // One that already reported the old directory lost does not wait for its retry once a directory is there again.
            if (entry.Replaced ? Directory.Exists(root) : entry.Retry is null && entry.Identity != Identity(root)) Restart(entry);
            return entry;
        }
        entry = new(root, startWatcher);
        Entries[root] = entry;
        try { Start(entry); }
        catch
        {
            Remove(entry);
            throw;
        }
        return entry;
    }

    private static void Reap()
    {
        foreach (var gone in Entries.Values.Where(entry => entry.Subscribers.Count == 0 && !Directory.Exists(entry.Root)).ToArray()) Remove(gone);
    }

    private static void Remove(Entry entry)
    {
        Entries.Remove(entry.Root);
        entry.Retry?.Dispose();
        entry.Retry = null;
        foreach (var watcher in entry.Watchers) Release(entry, watcher);
        entry.Watchers = [];
    }

    // The aliases of one root (a link, a trailing separator) share one set.
    private static string Normalize(string root) => Path.TrimEndingDirectorySeparator(Posix.RealPath(ProjectPaths.Resolve(root)) ?? ProjectPaths.Resolve(root));

    private static void Release(Entry entry, FileSystemWatcher watcher)
    {
        watcher.Dispose();
        entry.Enabled.Remove(watcher);
        entry.Identities.Remove(watcher, out var id);
        disposed++;
        WatcherTelemetry.Log.Watcher("dispose", entry.Root, watcher.Path, entry.Generation, id);
    }

    // The creation time stands in for an inode, which .NET does not offer on every platform.
    private static DateTime Identity(string root) => Directory.GetCreationTimeUtc(root);

    private static void Restart(Entry entry)
    {
        try { Start(entry); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Failed(entry, error);
        }
        Notify(entry, null);
    }

    private static void Failed(Entry entry, Exception error)
    {
        if (entry.Failed) return;
        entry.Failed = true;
        WatcherTelemetry.Log.Watcher("failed", entry.Root, "", entry.Generation, 0);
        // A set that ran for 30 seconds starts the backoff over.
        if (Environment.TickCount64 - entry.StartedAt >= 30_000) entry.Failures = 0;
        // A watched root that was deleted or moved is an error that stops its watcher (.NET 11).
        entry.Replaced = entry.Identity != Identity(entry.Root);
        entry.Identity = default;
        // A folder that is gone is no failure to retry: the set restarts once, off the watcher's callback, and Start stops there.
        if (!Directory.Exists(entry.Root))
        {
            Schedule(entry, TimeSpan.Zero);
            return;
        }
        Console.Error.WriteLine($"Workspace watcher error for {entry.Root}: {error.Message}");
        var delay = TimeSpan.FromMilliseconds(Math.Min(30_000, 250 * Math.Pow(2, Math.Min(entry.Failures++, 7))));
        Schedule(entry, delay);
    }

    // A watched Git folder appeared or went away (the first linked worktree added, the last removed, a move to reftable):
    // the set restarts off the watcher's callback so it watches what is there now, unless a retry is already due to.
    // Only a folder whose existence changed counts: a parent reporting its child as changed restarts nothing.
    private static void Rewatch(Entry entry)
    {
        lock (Gate)
            if (Entries.GetValueOrDefault(entry.Root) == entry && entry.Retry is null &&
                entry.GitFolders.Any(folder => Directory.Exists(folder.Key) != folder.Value))
                Schedule(entry, TimeSpan.Zero);
    }

    // A set recovers on a timer, never on the watcher callback that reported the error.
    private static void Schedule(Entry entry, TimeSpan delay)
    {
        entry.Retry = new Timer(_ =>
        {
            lock (Gate)
            {
                // A late retry must not bring back a set that was removed or replaced.
                if (Entries.GetValueOrDefault(entry.Root) != entry) return;
                entry.Retry?.Dispose();
                entry.Retry = null;
                try { Start(entry); }
                catch (Exception retryError) when (retryError is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Failed(entry, retryError);
                }
            }
            Notify(entry, null);
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private static void Start(Entry entry)
    {
        var previous = entry.Watchers;
        entry.Watchers = [];
        foreach (var watcher in previous) Release(entry, watcher);
        entry.Retry?.Dispose();
        entry.Retry = null;
        entry.Failed = false;
        entry.Replaced = false;
        entry.StartedAt = Environment.TickCount64;
        var root = entry.Root;
        entry.Identity = Identity(root);
        // Nothing watches or looks for a folder that is gone: the next visit (Ensure) sees another directory there and starts again.
        var present = Directory.Exists(root);
        if (entry.Present && !present) Console.Error.WriteLine($"Stopped watching {root}: the folder is gone.");
        entry.Present = present;
        if (!present) return;
        entry.Generation++;
        void Watch(string path, bool recursive, Func<string, bool> relevant, bool workspace, bool appears = false, bool optional = false)
        {
            // A browser tab's runtime has no file system events: without a watcher the stream only rescans on request.
            if (OperatingSystem.IsBrowser() || entry.Failed || !Directory.Exists(path)) return;
            var watcher = new FileSystemWatcher(path) { IncludeSubdirectories = recursive, InternalBufferSize = 64 * 1024 };
            entry.Watchers.Add(watcher);
            var id = ++created;
            entry.Identities.Add(watcher, id);
            WatcherTelemetry.Log.Watcher("allocate", root, watcher.Path, entry.Generation, id);
            void Raise(string fullPath)
            {
                if (!relevant(fullPath))
                {
                    if (workspace && Embedded(fullPath)) NotifyGit(entry);
                    return;
                }
                if (workspace) Notify(entry, Path.GetRelativePath(root, fullPath).Replace('\\', '/'));
                else
                {
                    NotifyGit(entry);
                    if (appears && Path.GetFileName(fullPath) is "worktrees" or "reftable" or "modules") Rewatch(entry);
                }
            }
            watcher.Created += (_, e) => Raise(e.FullPath);
            watcher.Changed += (_, e) => Raise(e.FullPath);
            watcher.Deleted += (_, e) => Raise(e.FullPath);
            watcher.Renamed += (_, e) => { Raise(e.OldFullPath); Raise(e.FullPath); };
            void Error(Exception error)
            {
                lock (Gate)
                    if (Entries.GetValueOrDefault(root) == entry && entry.Watchers.Contains(watcher))
                    {
                        entry.Enabled.Remove(watcher);
                        // A Git folder that went away is no failure: the set restarts without it and watches for it to return.
                        if (!workspace && !Directory.Exists(path))
                        {
                            if (entry.Retry is null) Schedule(entry, TimeSpan.Zero);
                            return;
                        }
                        // The verified digest still finds what this one misses, so it must not stop the others.
                        if (optional)
                        {
                            Console.Error.WriteLine($"Submodule watcher error for {root}: {error.Message}");
                            return;
                        }
                        Failed(entry, error);
                    }
            }
            watcher.Error += (_, e) => Error(e.GetException());
            try
            {
                if (entry.StartWatcher is { } start) start(watcher, Error);
                else watcher.EnableRaisingEvents = true;
                if (!entry.Failed && watcher.EnableRaisingEvents)
                {
                    entry.Enabled.Add(watcher);
                    WatcherTelemetry.Log.Watcher("enabled", root, watcher.Path, entry.Generation, id);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Error(error);
            }
        }
        // Git watchers start first: a workspace root too big or busy to watch must not take repository changes down with it.
        var (gitDirectory, commonDirectory) = GitMetadata.Find(root);
        entry.GitFolders.Clear();
        if (gitDirectory is not null)
            foreach (var target in GitMetadata.Targets(gitDirectory, commonDirectory!))
            {
                entry.GitFolders[target.Directory] = Directory.Exists(target.Directory);
                Watch(target.Directory, target.Recursive, target.Relevant, false, appears: target.Directory == commonDirectory || target.Directory == gitDirectory, optional: target.Optional);
            }
        // A submodule that keeps its Git directory in its own folder is seen by the watcher of the workspace.
        bool Embedded(string path)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var at = relative.IndexOf("/.git/", StringComparison.Ordinal);
            return at > 0 && GitMetadata.InRepositoryState(relative[(at + 6)..]) &&
                GitIndex.Gitlinks(root) is { Count: > 0 } links && links.Any(link => relative.StartsWith(link.Path + "/", StringComparison.Ordinal));
        }
        // The project's .tereditor is reported like any directory: its config is edited in Files and its appearance refreshes Git.
        Watch(root, true, path =>
            !Path.GetRelativePath(root, path).Replace('\\', '/').Split('/').Any(part => part is ".git" or ".tools" or "node_modules" or ".DS_Store" || part.StartsWith(ProjectServices.FileTransferPrefix, StringComparison.Ordinal)), true);
    }

    private static void Notify(Entry entry, string? path)
    {
        // A rescan (path null) covers the repository too; a subscriber's stream reports it as both.
        Action<string?>[] subscribers;
        lock (Gate) subscribers = entry.Subscribers.Values.Select(subscription => subscription.Changed).ToArray();
        foreach (var subscriber in subscribers) subscriber(path);
    }

    private static void NotifyGit(Entry entry, bool keep = false)
    {
        (Action<string?> Changed, Action? Git)[] subscribers;
        lock (Gate)
        {
            if (!keep) entry.Fingerprint = null;
            subscribers = entry.Subscribers.Values.Select(subscription => (subscription.Changed, subscription.Git)).ToArray();
        }
        foreach (var (changed, git) in subscribers)
            if (git is null) changed(null);
            else git();
    }
}