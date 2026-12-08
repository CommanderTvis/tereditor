using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading.Channels;

using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.BranchGraph;
using Tereditor.Plugins.BranchGraph.UI;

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
        ReftableWorktreeLayout(Path.Combine(directory, "reftable-layout"));
    }

    // With reftable a linked worktree keeps its HEAD in worktrees/<name>/reftable and never rewrites its HEAD file, so those
    // tables must be watched and fingerprinted. This needs no Git that can write reftable, so it runs everywhere.
    private static void ReftableWorktreeLayout(string directory)
    {
        var common = Path.Combine(directory, ".git");
        var linkedGit = Path.Combine(common, "worktrees", "linked");
        Directory.CreateDirectory(Path.Combine(common, "reftable"));
        Directory.CreateDirectory(Path.Combine(linkedGit, "reftable"));
        File.WriteAllText(Path.Combine(common, "HEAD"), "ref: refs/heads/.invalid\n");
        File.WriteAllText(Path.Combine(linkedGit, "HEAD"), "ref: refs/heads/.invalid\n");
        var list = Path.Combine(linkedGit, "reftable", "tables.list");
        File.WriteAllText(list, "0x000000000001-0x000000000001-aaaa.ref\n");
        var target = GitMetadata.Targets(common, common).Single(t => t.Directory == Path.Combine(common, "worktrees"));
        Require(target.Relevant(list), "A linked worktree's reftable tables are watched.");
        Require(target.Relevant(Path.Combine(linkedGit, "reftable", "0x000000000002-0x000000000002-bbbb.ref")), "A new table in a linked worktree is watched.");
        Require(target.Relevant(Path.Combine(linkedGit, "HEAD")) && target.Relevant(linkedGit), "A linked worktree's HEAD and folder stay watched.");
        Require(!target.Relevant(Path.Combine(linkedGit, "gitdir")), "Other files of a linked worktree stay unwatched.");
        var before = GitMetadata.Fingerprint(common, common);
        File.WriteAllText(list, "0x000000000001-0x000000000001-aaaa.ref\n0x000000000002-0x000000000002-cccc.ref\n");
        Require(GitMetadata.Fingerprint(common, common) != before, "A detached checkout in a linked reftable worktree changes the fingerprint.");
        Console.WriteLine("PASS Git events: a linked worktree's reftable tables are watched and fingerprinted");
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
        // Once the worktrees folder exists, more worktrees coming and going change no watched folder: the set does not
        // restart (a parent reporting its child as changed is not a folder appearing), so no rescan storm follows.
        var generation = WorkspaceWatches.Inspect(repo)?.Generation;
        var second = Path.Combine(directory, "second");
        Git(repo, "worktree", "add", "-q", "--detach", second, "main");
        Git(second, "commit", "-q", "--allow-empty", "-m", "detached in the second worktree");
        Git(repo, "worktree", "remove", "--force", second);
        main.Drain();
        Git(repo, "branch", "after-second-worktree");
        Require(await main.NextAsync(batch => batch.GitChanged) is not null, "A branch made after the second worktree went reaches the main checkout.");
        Require(WorkspaceWatches.Inspect(repo)?.Generation == generation, $"Worktrees coming and going beside an existing one restart nothing (generation {generation} → {WorkspaceWatches.Inspect(repo)?.Generation}).");
        // Removing the only linked worktree deletes the watched worktrees folder: the set restarts without it rather than
        // failing, so later changes still arrive, and a worktree added again is watched again.
        main.Drain();
        Git(repo, "worktree", "remove", linked);
        Require(await main.NextAsync(batch => batch.Rescan && batch.GitChanged) is not null, "Removing the last linked worktree restarts the watchers without the worktrees folder.");
        main.Drain();
        Git(repo, "branch", "after-last-worktree");
        Require(await main.NextAsync(batch => batch.GitChanged) is not null, "A branch made after the last worktree went away reaches the main checkout.");
        main.Drain();
        Git(repo, "worktree", "add", "-q", "--detach", linked, "main");
        Require(await main.NextAsync(batch => batch.Rescan && batch.GitChanged) is not null, "A worktree added again restarts the watchers.");
        main.Drain();
        Git(linked, "commit", "-q", "--allow-empty", "-m", "detached in the returning worktree");
        Require(await main.NextAsync(batch => batch.GitChanged) is not null, "A detached commit in a worktree added again reaches the main checkout.");
        Console.WriteLine("PASS Git events: linked worktrees are watched as the first appears, the last goes and one returns");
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

    // History older than the first page, dated in the past so new commits sort above it: enough to scroll and to page.
    private static void Seed(string repo, int count)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "fast-import", "--quiet" }) start.ArgumentList.Add(argument);
        var stream = new StringBuilder();
        var parent = Git(repo, "rev-parse", "main");
        for (var index = 0; index < count; index++)
        {
            var message = $"old {index}\n";
            stream.Append($"commit refs/heads/main\ncommitter Checks <checks@tereditor.invalid> {1_600_000_000 + index * 60} +0000\ndata {Encoding.UTF8.GetByteCount(message)}\n{message}");
            stream.Append(index == 0 ? $"from {parent}\n\n" : "\n");
        }
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(stream.ToString());
        process.StandardInput.Close();
        process.WaitForExit();
        Require(process.ExitCode == 0, "fast-import failed: " + error.GetAwaiter().GetResult());
    }

    private static int clock;

    // Git under a committer date one second after the last, so the graph's date order never depends on how ties break.
    private static string Dated(string directory, params string[] arguments)
    {
        var date = $"{1_700_000_000 + ++clock} +0000";
        Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", date);
        Environment.SetEnvironmentVariable("GIT_AUTHOR_DATE", date);
        try { return Git(directory, arguments); }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", null);
            Environment.SetEnvironmentVariable("GIT_AUTHOR_DATE", null);
        }
    }

    private static GraphPanel Panel(E2eWorkspace app) =>
        app.Window.GetLogicalDescendants().OfType<GraphPanel>().Single(panel => panel.IsEffectivelyVisible);

    private static IReadOnlyList<GraphCommitRow> Rows(GraphPanel panel) =>
        [.. panel.GetLogicalDescendants().OfType<GraphCommitRow>().OrderBy(row => row.Bounds.Y)];

    private static string Help(GraphCommitRow row) => Avalonia.Automation.AutomationProperties.GetHelpText(row) ?? "";

    /// <summary>
    /// An open Git Graph follows Git run outside the app, in the main checkout and in a linked worktree, with no manual
    /// refresh: commits, refs, another worktree's HEAD, a rebase storm; a reader scrolled into history, paged past the
    /// first page, stays on the commit they were reading.
    /// </summary>
    internal static void RunUi(string root)
    {
        foreach (var remote in new[] { false, true }) Ui(root, remote);
    }

    private static void Ui(string root, bool remote)
    {
        var mode = remote ? "remote" : "local";
        var directory = Path.Combine(root, "git-events-ui", mode);
        using var isolated = new IsolatedGit(Path.Combine(directory, "git"));
        var fixture = Create(Path.Combine(directory, "fixture"));
        var (repo, linked, _, _, _) = fixture;
        Seed(repo, 450);
        // Published, so a later pull rebases only the scenario's own commits.
        Git(repo, "push", "-q", "origin", "main");
        Git(fixture.Other, "pull", "-q", "--ff-only", "origin", "main");
        var server = remote ? RemoteServer.Create(repo, IPAddress.Loopback, 0, "git-events-ui", Path.Combine(directory, "state")) : null;
        try
        {
            if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            HeldGraph? held = null;
            using var app = server is null ? new E2eWorkspace(repo, profileRoot: Path.Combine(directory, "profile"), plugins: inner => held = new HeldGraph(inner))
                : new E2eWorkspace(new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "git-events-ui", repo,
                    Path.Combine(directory, "profile"), repo);
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted && app.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
            E2eWorkspace.Until(() => app.Window.Layout.Tool("plugin:branch-graph:graph") is not null);
            app.Window.Layout.RestoreTool("plugin:branch-graph:graph");
            E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.Rows > 0));
            var panel = Panel(app);
            string Top() => Rows(panel)[0].Model.Commit.Subject;

            // Each step is Git outside the app; the graph is never asked to refresh.
            Dated(repo, "commit", "-q", "--allow-empty", "-m", "outside commit");
            E2eWorkspace.Until(() => Top() == "outside commit");
            Dated(linked, "commit", "-q", "--allow-empty", "-m", "linked commit");
            E2eWorkspace.Until(() => Top() == "linked commit" && Help(Rows(panel)[0]).Contains("feature", StringComparison.Ordinal));
            Git(repo, "tag", "ui-tag", "main");
            E2eWorkspace.Until(() => Rows(panel).Any(row => row.Model.Commit.Subject == "outside commit" && Help(row).Contains("tag: ui-tag", StringComparison.Ordinal)));
            Git(linked, "branch", "ui-branch");
            E2eWorkspace.Until(() => Help(Rows(panel)[0]).Contains("ui-branch", StringComparison.Ordinal));
            Git(repo, "branch", "-D", "ui-branch");
            E2eWorkspace.Until(() => !Help(Rows(panel)[0]).Contains("ui-branch", StringComparison.Ordinal));
            // A checkout in the linked worktree moves its mark in the main checkout's graph: only that worktree's HEAD changed.
            Git(linked, "switch", "-q", "--detach", "main");
            E2eWorkspace.Until(() => Rows(panel).Any(row => row.Model.Commit.Subject == "outside commit" && Help(row).Contains("linked", StringComparison.Ordinal)));
            Git(linked, "switch", "-q", "feature");
            E2eWorkspace.Until(() => Help(Rows(panel)[0]).Contains("linked", StringComparison.Ordinal));
            Dated(repo, "commit", "-q", "--amend", "--allow-empty", "-m", "outside commit, amended");
            E2eWorkspace.Until(() => Rows(panel).Any(row => row.Model.Commit.Subject == "outside commit, amended") && Rows(panel).All(row => row.Model.Commit.Subject != "outside commit"));
            Console.WriteLine($"PASS Git Graph {mode}: commits, amend, tags, branches and another worktree's checkout show without a manual refresh");

            // Another clone pushes; pull brings its commit in, push moves origin/main onto the tip.
            var other = fixture.Other;
            Dated(other, "commit", "-q", "--allow-empty", "-m", "from elsewhere");
            Git(other, "push", "-q", "origin", "main");
            Dated(repo, "pull", "-q", "--rebase", "--autostash", "origin", "main");
            var elsewhere = Git(other, "rev-parse", "HEAD");
            E2eWorkspace.Until(() => Enumerable.Range(0, panel.Rows).Any(index => panel.ShaAt(index) == elsewhere));
            Git(repo, "push", "-q", "origin", "main");
            E2eWorkspace.Until(() => Help(Rows(panel)[0]).Contains("origin/main", StringComparison.Ordinal));
            // The graph draws branches, so a fetched commit no local branch holds, or a stash, only makes it read again.
            Dated(other, "pull", "-q", "--rebase", "origin", "main");
            Dated(other, "commit", "-q", "--allow-empty", "-m", "fetched only");
            Git(other, "push", "-q", "origin", "main");
            var reads = panel.Reads;
            Git(repo, "fetch", "-q", "origin");
            E2eWorkspace.Until(() => panel.Reads > reads);
            File.WriteAllText(Path.Combine(linked, "stashed.txt"), "stashed\n");
            Git(linked, "add", "stashed.txt");
            reads = panel.Reads;
            Dated(linked, "stash", "-q");
            E2eWorkspace.Until(() => panel.Reads > reads);
            Git(linked, "stash", "pop", "-q");
            Git(linked, "reset", "-q", "--hard");
            Console.WriteLine($"PASS Git Graph {mode}: pull, push, fetch and stash refresh the graph without a manual refresh");

            // A reader paged past the first page and scrolled into history stays on the same commit while new ones arrive above.
            var scroll = panel.GetLogicalDescendants().OfType<ScrollViewer>().Single();
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            E2eWorkspace.Until(() => panel.Rows > 400);
            scroll.Offset = new Vector(0, 420 * LaneArt.RowHeight + 13);
            E2eWorkspace.Until(() => Rows(panel).Count > 0 && Math.Abs(scroll.Offset.Y - (420 * LaneArt.RowHeight + 13)) < 0.5);
            var loaded = panel.Rows;
            var reading = panel.ShaAt(420);
            Dated(repo, "commit", "-q", "--allow-empty", "-m", "while reading");
            var tipNow = Git(repo, "rev-parse", "HEAD");
            E2eWorkspace.Until(() => panel.ShaAt(0) == tipNow);
            Require(panel.Rows >= loaded && panel.ShaAt(421) == reading && Math.Abs(scroll.Offset.Y - (421 * LaneArt.RowHeight + 13)) < 0.5 &&
                Rows(panel).Any(row => row.Model.Commit.Sha == reading),
                $"A refresh keeps the reader on their commit, paged history included (offset {scroll.Offset.Y}).");
            scroll.Offset = default;
            E2eWorkspace.Until(() => Top() == "while reading");
            Console.WriteLine($"PASS Git Graph {mode}: a refresh keeps paged history and the commit being read in place");

            // A rebase writes HEAD and refs once per commit: one read at a time, ending on the rebased history.
            for (var index = 0; index < 30; index++) Dated(linked, "commit", "-q", "--allow-empty", "-m", $"to rebase {index}");
            E2eWorkspace.Until(() => Top() == "to rebase 29");
            Dated(repo, "commit", "-q", "--allow-empty", "-m", "rebase base");
            E2eWorkspace.Until(() => Top() == "rebase base");
            var before = panel.Reads;
            Dated(linked, "rebase", "-q", "--keep-empty", "main");
            var tip = Git(linked, "rev-parse", "HEAD");
            E2eWorkspace.Until(() => Rows(panel)[0].Model.Commit.Sha == tip);
            Require(panel.PeakRefreshes == 1, $"Refreshes never overlap ({panel.PeakRefreshes} at once).");
            Console.WriteLine($"PASS Git Graph {mode}: a 30-commit rebase took {panel.Reads - before} reads, one at a time, ending on its result");

            // Changes that land while a read is out are not lost and not read one by one: the read in flight finishes,
            // then exactly one more read follows and shows the last of them.
            if (held is not null)
            {
                var revision = () => app.Workbench.GitRevisions.Values.Sum();
                var release = held.Hold();
                var calls = held.Calls;
                // Each change is one ref write, so each arrives as one repository change.
                Git(linked, "branch", "held-first");
                E2eWorkspace.Until(() => held.Calls == calls + 1);
                var seen = revision();
                Git(linked, "branch", "held-second");
                E2eWorkspace.Until(() => panel.Behind && revision() > seen);
                seen = revision();
                Git(linked, "branch", "held-third");
                E2eWorkspace.Until(() => revision() > seen);
                Require(held.Calls == calls + 1, $"No read starts while one is out ({held.Calls - calls} started).");
                release();
                E2eWorkspace.Until(() => Help(Rows(panel)[0]).Contains("held-third", StringComparison.Ordinal) && !panel.Behind && held.Pending == 0);
                Require(held.Calls == calls + 2, $"Two changes during a read cost exactly one more read ({held.Calls - calls - 1} more).");
                Console.WriteLine($"PASS Git Graph {mode}: changes during a read coalesce into one more read that shows the last");
            }
        }
        finally
        {
            if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }

    /// <summary>Passes plugin calls through; while held, Git Graph reads wait until released, as a slow repository would.</summary>
    private sealed class HeldGraph(IPluginService inner) : IPluginService
    {
        private TaskCompletionSource? gate;
        private int calls, pending;
        public int Calls => Volatile.Read(ref calls);
        public int Pending => Volatile.Read(ref pending);

        /// <summary>Holds graph reads from now on; the returned action lets the held ones through and stops holding.</summary>
        public Action Hold()
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gate = hold;
            return () => { gate = null; hold.TrySetResult(); };
        }

        public ValueTask<IReadOnlyList<PluginRosterEntry>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public ValueTask<IReadOnlyList<PluginRosterEntry>> RescanAsync(CancellationToken cancellationToken = default) => inner.RescanAsync(cancellationToken);
        public ValueTask<IReadOnlyList<PluginRosterEntry>> RetryAsync(string id, CancellationToken cancellationToken = default) => inner.RetryAsync(id, cancellationToken);
        public IAsyncEnumerable<object?> SubscribeAsync(PluginSubscription subscription, CancellationToken cancellationToken = default) => inner.SubscribeAsync(subscription, cancellationToken);
        public ValueTask<byte[]?> ReadFileAsync(string id, string path, CancellationToken cancellationToken = default) => inner.ReadFileAsync(id, path, cancellationToken);

        public async ValueTask<object?> CallAsync(PluginCallRequest request, CancellationToken cancellationToken = default)
        {
            if (request.PluginId != BranchGraphPlugin.Id || request.Method != BranchGraphContract.Graph.Name) return await inner.CallAsync(request, cancellationToken);
            Interlocked.Increment(ref calls);
            Interlocked.Increment(ref pending);
            try
            {
                if (gate is { } hold) await hold.Task.WaitAsync(cancellationToken);
                return await inner.CallAsync(request, cancellationToken);
            }
            finally { Interlocked.Decrement(ref pending); }
        }
    }
}