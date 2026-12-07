using System.Diagnostics;
using System.Net;
using System.Threading.Channels;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;

namespace Tereditor.Checks;

/// <summary>
/// Every repository change reaches the shared change stream as a Git signal, whoever made it and in whichever worktree:
/// real Git operations on an isolated, unsigned fixture, watched from the main checkout, a linked worktree, a folder
/// below the repository root and a WebSocket client. Waits are on stream events with a bounded timeout, never on time.
/// </summary>
internal static class GitEventChecks
{
    // A liveness bound, not a latency assertion: a missing signal fails here instead of hanging the run.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Git(string directory, params string[] arguments) => IsolatedGit.Run(directory, arguments).Trim();

    /// <summary>One subscription to a workspace's change stream, read in the background so a wait can be bounded.</summary>
    internal sealed class Observer : IAsyncDisposable
    {
        private readonly Channel<WorkspaceFileChanges> batches = Channel.CreateUnbounded<WorkspaceFileChanges>();
        private readonly CancellationTokenSource end = new();
        private readonly Task pump;
        public string Name { get; }

        private Observer(string name, IProjectServices session)
        {
            Name = name;
            pump = Task.Run(async () =>
            {
                try { await foreach (var batch in session.WatchFilesAsync(end.Token)) await batches.Writer.WriteAsync(batch); }
                catch (OperationCanceledException) when (end.IsCancellationRequested) { }
                finally { batches.Writer.TryComplete(); }
            });
        }

        public static async Task<Observer> StartAsync(string name, IProjectServices session)
        {
            var observer = new Observer(name, session);
            // The first batch confirms the watchers are registered; nothing before it is promised.
            Require(await observer.NextAsync(batch => batch.Rescan) is not null, $"{name}: the stream never confirmed its registration.");
            return observer;
        }

        public void Drain()
        {
            while (batches.Reader.TryRead(out _)) { }
        }

        /// <summary>The first batch that matches, or null when none came within the bound.</summary>
        public async Task<WorkspaceFileChanges?> NextAsync(Func<WorkspaceFileChanges, bool> wanted)
        {
            using var timeout = new CancellationTokenSource(Bound);
            try
            {
                while (true)
                {
                    var batch = await batches.Reader.ReadAsync(timeout.Token);
                    if (wanted(batch)) return batch;
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return null; }
            catch (ChannelClosedException) { return null; }
        }

        public async ValueTask DisposeAsync()
        {
            await end.CancelAsync();
            try { await pump; }
            // A remote stream ends with the RPC's own cancellation error.
            catch (Exception error) when (error is OperationCanceledException or IOException or Tereditor.Host.Protocol.RpcException) { }
            end.Dispose();
        }
    }

    internal sealed record Fixture(string Repo, string Worktree, string Origin, string Other, string Sub);

    /// <summary>A main checkout tracking a bare origin, a linked worktree on its own branch outside it, and a second clone that pushes.</summary>
    internal static Fixture Create(string directory)
    {
        Directory.CreateDirectory(directory);
        var origin = Path.Combine(directory, "origin.git");
        Git(directory, "init", "-q", "--bare", "-b", "main", origin);
        var repo = IsolatedGit.Repository(Path.Combine(directory, "repo"));
        var sub = Path.Combine(repo, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "inner.txt"), "inner\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "add sub");
        Git(repo, "remote", "add", "origin", origin);
        Git(repo, "push", "-q", "-u", "origin", "main");
        var worktree = Path.Combine(directory, "linked");
        Git(repo, "worktree", "add", "-q", "-b", "feature", worktree, "main");
        var other = Path.Combine(directory, "other");
        Git(directory, "clone", "-q", origin, other);
        return new(Posix.RealPath(repo) ?? repo, Posix.RealPath(worktree) ?? worktree, origin, other, Posix.RealPath(sub) ?? sub);
    }

    /// <summary>The Git operations a user or agent runs, each from the directory it names.</summary>
    internal static IReadOnlyList<(string Name, Action Run)> Operations(Fixture fixture)
    {
        var (repo, linked, _, other, _) = fixture;
        var count = 0;
        void Change(string directory) => File.WriteAllText(Path.Combine(directory, "work.txt"), $"change {++count}\n");
        return
        [
            ("commit in the main checkout", () => Git(repo, "commit", "-q", "--allow-empty", "-m", "main commit")),
            ("amend in the main checkout", () => Git(repo, "commit", "-q", "--amend", "--allow-empty", "-m", "main commit, amended")),
            ("commit in the linked worktree", () => { Change(linked); Git(linked, "add", "work.txt"); Git(linked, "commit", "-q", "-m", "feature commit"); }),
            ("branch create in the linked worktree", () => Git(linked, "branch", "made-in-linked")),
            ("branch delete in the main checkout", () => Git(repo, "branch", "-D", "made-in-linked")),
            ("tag create in the main checkout", () => Git(repo, "tag", "v-event", "main")),
            ("tag delete in the linked worktree", () => Git(linked, "tag", "-d", "v-event")),
            ("checkout of a detached HEAD in the linked worktree", () => Git(linked, "switch", "-q", "--detach", "HEAD~1")),
            ("commit on a detached HEAD in the linked worktree", () => Git(linked, "commit", "-q", "--allow-empty", "-m", "detached commit")),
            ("checkout of a branch in the linked worktree", () => Git(linked, "switch", "-q", "feature")),
            ("reset in the linked worktree", () => Git(linked, "reset", "-q", "--soft", "HEAD~1")),
            ("rebase in the linked worktree", () => { Git(linked, "commit", "-q", "-m", "feature again"); Git(repo, "commit", "-q", "--allow-empty", "-m", "base moves"); Git(linked, "rebase", "-q", "main"); }),
            ("stash in the linked worktree", () => { Change(linked); Git(linked, "stash", "-q"); }),
            ("stash drop in the main checkout", () => Git(repo, "stash", "drop", "-q")),
            ("push from the linked worktree", () => Git(linked, "push", "-q", "origin", "feature")),
            ("fetch in the main checkout", () => { Git(other, "commit", "-q", "--allow-empty", "-m", "from elsewhere"); Git(other, "push", "-q", "origin", "main"); Git(repo, "fetch", "-q", "origin"); }),
            ("pull in the main checkout", () => Git(repo, "pull", "-q", "--rebase", "origin", "main")),
            ("pack refs in the main checkout", () => Git(repo, "pack-refs", "--all")),
            ("packed branch delete in the linked worktree", () => Git(linked, "branch", "-D", "made-to-pack")),
            ("worktree add in the main checkout", () => Git(repo, "worktree", "add", "-q", "--detach", Path.Combine(Path.GetDirectoryName(linked)!, "third"), "main")),
            ("worktree remove in the main checkout", () => Git(repo, "worktree", "remove", Path.Combine(Path.GetDirectoryName(linked)!, "third"))),
        ];
    }

    internal static async Task RunAsync(string root)
    {
        var directory = Path.Combine(root, "git-events");
        using var isolated = new IsolatedGit(Path.Combine(directory, "git"));
        var fixture = Create(Path.Combine(directory, "matrix"));
        // A branch only the packed-refs file holds after `pack-refs`, deleted later by rewriting that file.
        Git(fixture.Repo, "branch", "made-to-pack", "main");
        await using var server = RemoteServer.Create(fixture.Repo, IPAddress.Loopback, 0, "git-events", Path.Combine(directory, "state"));
        await server.StartAsync();
        var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        await server.Services.GetRequiredService<IHostStateService>().ChangeAsync([HostStateChange.OpenProject(fixture.Repo)]);
        using var remote = new RemoteProjectAdapter(address, "git-events");
        await remote.OpenProjectAsync(fixture.Repo);
        var observers = new List<Observer>();
        try
        {
            observers.Add(await Observer.StartAsync("main checkout", new LocalProjectAdapter(new ProjectServices(fixture.Repo))));
            observers.Add(await Observer.StartAsync("linked worktree", new LocalProjectAdapter(new ProjectServices(fixture.Worktree))));
            observers.Add(await Observer.StartAsync("folder below the repository root", new LocalProjectAdapter(new ProjectServices(fixture.Sub))));
            observers.Add(await Observer.StartAsync("WebSocket client of the main checkout", remote));
            var missed = new List<string>();
            foreach (var (name, run) in Operations(fixture))
            {
                foreach (var observer in observers) observer.Drain();
                var clock = Stopwatch.StartNew();
                run();
                var ran = clock.Elapsed;
                var seen = await Task.WhenAll(observers.Select(async observer => (observer.Name, Batch: await observer.NextAsync(batch => batch.GitChanged), At: clock.Elapsed)));
                foreach (var (observer, batch, at) in seen)
                    if (batch is null) missed.Add($"{name}: no Git signal for the {observer}");
                Console.WriteLine($"  {name}: " + string.Join(", ", seen.Select(item => item.Batch is null ? $"{item.Name} missed" : $"{item.Name} {(item.At - ran).TotalMilliseconds:0} ms")));
            }
            Require(missed.Count == 0, "Repository changes went unseen:\n" + string.Join('\n', missed));
            Console.WriteLine("PASS Git events: every operation reaches the main checkout, a linked worktree, a folder below the root and a remote client");
            await SafetyNetAsync(Path.Combine(directory, "safety-net"), remote);
        }
        finally
        {
            foreach (var observer in observers) await observer.DisposeAsync();
            await server.StopAsync();
        }
        await FirstWorktreeAsync(Path.Combine(directory, "first-worktree"));
        await UnwatchableRootAsync(Path.Combine(directory, "unwatchable-root"));
        await ReftableAsync(Path.Combine(directory, "reftable"));
    }

    private static async Task<bool> Within(Task task)
    {
        using var timeout = new CancellationTokenSource(Bound);
        try { await task.WaitAsync(timeout.Token); return true; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return false; }
    }

    // A repository with no linked worktree yet has no worktrees folder to watch: the one `worktree add` creates is watched
    // from then on, so a checkout in the new worktree still reaches the main checkout.
    private static async Task FirstWorktreeAsync(string directory)
    {
        var repo = IsolatedGit.Repository(Path.Combine(directory, "repo"));
        await using var main = await Observer.StartAsync("main checkout", new LocalProjectAdapter(new ProjectServices(repo)));
        var linked = Path.Combine(directory, "linked");
        Git(repo, "worktree", "add", "-q", "--detach", linked, "main");
        // The add itself is a repository change; the new folder is watched once the watcher set restarts, which it reports
        // with a full rescan, often in the same batch.
        Require(await main.NextAsync(batch => batch.Rescan && batch.GitChanged) is not null, "The first worktree add restarts the watchers to cover the new worktrees folder.");
        main.Drain();
        Git(linked, "commit", "-q", "--allow-empty", "-m", "detached in the first worktree");
        Require(await main.NextAsync(batch => batch.GitChanged) is not null, "A detached commit in the first linked worktree reaches the main checkout.");
        Console.WriteLine("PASS Git events: the first linked worktree is watched from the moment it appears");
    }

    // Where no watcher event ever arrives (a network file system, a dropped event stream), a client checking in, as a window
    // taking focus does, finds the repository moved and gets one repository change; unchanged, it gets none.
    private static async Task SafetyNetAsync(string directory, RemoteProjectAdapter remote)
    {
        var repo = IsolatedGit.Repository(Path.Combine(directory, "repo"));
        var signals = 0;
        // Watchers that start but never raise an event.
        using var lease = WorkspaceWatches.Subscribe(repo, _ => { }, (_, _) => { }, owner: "safety-net", git: () => Interlocked.Increment(ref signals));
        WorkspaceWatches.Verify(repo);
        var local = new LocalProjectAdapter(new ProjectServices(repo));
        await local.PrewarmWorkspaceAsync(repo);
        Require(signals == 0, "An unchanged repository sends nothing when a client checks in.");
        Git(repo, "commit", "-q", "--allow-empty", "-m", "unseen by the watchers");
        await local.PrewarmWorkspaceAsync(repo);
        Require(signals == 1, $"A client checking in finds the unseen commit once ({signals}).");
        await local.PrewarmWorkspaceAsync(repo);
        Require(signals == 1, "Checking in again without a change sends nothing more.");
        Git(repo, "branch", "unseen-branch");
        await remote.PrewarmWorkspaceAsync(repo);
        Require(signals == 2, $"A remote client checking in finds the unseen branch ({signals}).");
        Console.WriteLine("PASS Git events: a client checking in catches repository changes the watchers missed, and only those");
    }

    // A workspace root that cannot be watched (too many folders, a failing event stream) leaves the repository watched.
    private static async Task UnwatchableRootAsync(string directory)
    {
        var repo = Posix.RealPath(IsolatedGit.Repository(Path.Combine(directory, "repo")))!;
        var started = new List<string>();
        var rootStarts = 0;
        void Start(FileSystemWatcher watcher, Action<Exception> error)
        {
            if (Path.TrimEndingDirectorySeparator(watcher.Path) != repo) { watcher.EnableRaisingEvents = true; started.Add(watcher.Path); return; }
            // The first start fails as a full inotify table or a refused FSEventStream does; later ones quietly watch nothing.
            if (++rootStarts == 1) error(new IOException("Simulated root watcher failure"));
        }
        var rescans = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lease = WorkspaceWatches.Subscribe(repo, path => { if (path is null) rescans.TrySetResult(); }, Start, owner: "unwatchable-root", git: () => git.TrySetResult());
        Require(started.Any(path => path.EndsWith(Path.Combine(".git", "refs"), StringComparison.Ordinal)),
            "The repository's watchers start even though the workspace root's watcher failed first.");
        Require(await Within(rescans.Task), "The failed set retries and asks for a rescan.");
        Git(repo, "branch", "while-root-unwatched");
        Require(await Within(git.Task), "A repository change arrives while the workspace root is unwatched.");
        Console.WriteLine("PASS Git events: an unwatchable workspace root leaves the repository watched");
    }

    // Git 2.45 and later can keep refs in reftable; this Git is checked only when it can create such a repository.
    private static async Task ReftableAsync(string directory)
    {
        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(repo);
        try { Git(repo, "init", "-q", "-b", "main", "--ref-format=reftable"); }
        catch (InvalidOperationException error)
        {
            Console.WriteLine("SKIP Git events with reftable: this Git cannot create one (" + Git(directory, "--version") + "): " + error.Message.Trim().Split('\n')[0]);
            return;
        }
        Git(repo, "commit", "-q", "--allow-empty", "-m", "seed");
        var linked = Path.Combine(directory, "linked");
        Git(repo, "worktree", "add", "-q", "-b", "feature", linked, "main");
        await using var main = await Observer.StartAsync("main checkout", new LocalProjectAdapter(new ProjectServices(repo)));
        foreach (var (name, run) in new (string, Action)[]
        {
            ("commit", () => Git(repo, "commit", "-q", "--allow-empty", "-m", "reftable commit")),
            ("branch create in the linked worktree", () => Git(linked, "branch", "reftable-branch")),
            ("detached checkout in the linked worktree", () => Git(linked, "switch", "-q", "--detach", "HEAD")),
        })
        {
            main.Drain();
            run();
            Require(await main.NextAsync(batch => batch.GitChanged) is not null, $"Reftable {name} reaches the main checkout.");
        }
        Console.WriteLine("PASS Git events: reftable repositories refresh like loose and packed refs");
    }
}