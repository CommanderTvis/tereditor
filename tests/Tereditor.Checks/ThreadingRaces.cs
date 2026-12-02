using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Language;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;

namespace Tereditor.Checks;

/// <summary>
/// <c>--threading-races [case]</c>: known races and deadlocks, each forced into its bad order through locks, held calls and
/// seams of the product. A case reports PROVEN when the harmful outcome happened, REFUTED when it did not, and ERROR
/// when it could not set up the order. The mode fails while anything is proven. A case marked fixed also runs in the merge
/// gate, where it must be refuted. No sleep decides a race: a bound only turns a hang into a failure. Deadlock cases run last,
/// because their threads stay stuck until the process exits.
/// </summary>
internal static partial class ThreadingRaces
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Proven(string seen) : Exception(seen);

    private sealed record RaceCase(string Name, Func<string, string> Body)
    {
        /// <summary>The race is fixed: the case belongs to the merge gate.</summary>
        public bool Fixed { get; init; }
    }

    internal static void Run(string root, string? only, bool gate = false)
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP threading races: the fixtures use /bin/sh and mkfifo"); return; }
        RaceCase Host(string name, Func<string, Task<string>> body) => new(name, directory => body(directory).GetAwaiter().GetResult());
        // Cases block this thread, so no dispatcher context an earlier gate case left on it may stay: nobody would pump it.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        RaceCase[] hosts =
        [
            Host("open-project-behind-creation", OpenProjectBehindCreation) with { Fixed = true },
            Host("mutation-after-folder-removed", MutationAfterFolderRemoved) with { Fixed = true },
            Host("open-is-safe-to-cancel", OpenIsSafeToCancel) with { Fixed = true },
            Host("diff-reads-are-safe-to-cancel", DiffReadsAreSafeToCancel) with { Fixed = true },
            Host("hook-under-terminal-lock", HookUnderTerminalLock) with { Fixed = true },
            Host("canceled-attach-during-revival", CanceledAttachDuringRevival) with { Fixed = true },
            Host("activation-after-runtime-dispose", ActivationAfterDispose) with { Fixed = true },
            Host("spawn-under-terminal-lock", SpawnUnderTerminalLock) with { Fixed = true },
            Host("undo-expiry-kills-restored-tab", UndoExpiryKillsRestoredTab) with { Fixed = true },
            Host("undo-expiry-forgets-restored-tab", UndoExpiryForgetsRestoredTab) with { Fixed = true },
            Host("revived-tab-closed-reports-once", RevivedTabClosedReportsOnce) with { Fixed = true },
            Host("claude-close-during-start", ClaudeCloseDuringStart) with { Fixed = true },
            Host("claude-reopen-during-start", ClaudeReopenDuringStart) with { Fixed = true },
            Host("pi-close-during-start", PiCloseDuringStart) with { Fixed = true },
            Host("pi-reopen-during-start", PiReopenDuringStart) with { Fixed = true },
            Host("acp-close-during-connect", AcpCloseDuringConnect) with { Fixed = true },
            Host("pi-request-after-exit", PiRequestAfterExit) with { Fixed = true },
            Host("claude-interrupt-after-restart", ClaudeInterruptAfterRestart) with { Fixed = true },
            Host("pi-close-with-stuck-write", PiCloseWithStuckWrite) with { Fixed = true },
        ];
        RaceCase[] screens =
        [
            new("superseded-switch-holds-gate", SupersededSwitch) { Fixed = true },
            new("superseded-switch-stops-host-work", SupersededSwitchStops) { Fixed = true },
            new("switch-during-workspace-creation", SwitchDuringCreation) { Fixed = true },
            new("trash-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeDelete")) { Fixed = true },
            new("rename-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeRename")) { Fixed = true },
            new("create-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeNewFile")) { Fixed = true },
            new("dialog-after-switch", DialogAfterSwitch) { Fixed = true },
            new("stage-after-switch", StageAfterSwitch) { Fixed = true },
            new("stage-after-workspace-removed", StageAfterRemoval) { Fixed = true },
            new("stale-watcher-reload", StaleWatcherReload) { Fixed = true },
            new("stale-diff-refresh", StaleDiffRefresh) { Fixed = true },
            new("stale-channel-snapshot", StaleChannelSnapshot) { Fixed = true },
        ];
        RaceCase[] deadlocks =
        [
            new("blueprint-terminal-deadlock", BlueprintTerminalDeadlock) { Fixed = true },
            new("state-language-file-deadlock", StateLanguageFileDeadlock) { Fixed = true },
            new("state-callbacks-under-lock", StateCallbacksUnderLock) { Fixed = true },
            new("state-write-under-lock", StateWriteUnderLock) { Fixed = true },
            new("state-concurrent-changes", StateConcurrentChanges) { Fixed = true },
        ];
        var names = hosts.Concat(screens).Concat(deadlocks).Select(item => item.Name).ToArray();
        if (only is not null && !names.Contains(only)) throw new ArgumentException($"Unknown case {only}. Cases: {string.Join(", ", names)}");
        var verdicts = new List<string>();
        void Each(IEnumerable<RaceCase> cases)
        {
            foreach (var item in cases.Where(item => (only is null || item.Name == only) && (!gate || item.Fixed)))
            {
                var directory = Path.Combine(root, "races", item.Name);
                Directory.CreateDirectory(directory);
                var clock = Stopwatch.StartNew();
                string verdict, detail;
                try { detail = item.Body(directory); verdict = "REFUTED"; }
                catch (Proven proven) { verdict = "PROVEN"; detail = proven.Message; }
                catch (Exception error) { verdict = "ERROR"; detail = error.ToString(); }
                Console.WriteLine($"{verdict} {item.Name} ({clock.Elapsed.TotalSeconds:F1} s): {detail}");
                verdicts.Add(verdict);
            }
        }
        Each(hosts);
        if (screens.Any(item => (only is null || item.Name == only) && (!gate || item.Fixed)))
        {
            UiChecks.EnsureHeadlessApp();
            Avalonia.Threading.Dispatcher.UIThread.VerifyAccess();
            SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
            Each(screens);
            SynchronizationContext.SetSynchronizationContext(null);
        }
        Each(deadlocks);
        var summary = $"threading races: {verdicts.Count(v => v == "PROVEN")} proven, {verdicts.Count(v => v == "REFUTED")} refuted, {verdicts.Count(v => v == "ERROR")} errors";
        SynchronizationContext.SetSynchronizationContext(context);
        if (verdicts.Any(verdict => verdict != "REFUTED")) throw new InvalidOperationException(summary);
        Console.WriteLine("PASS " + summary);
    }

    // A precondition of a case: without it the bad order was never set up, so the case reports ERROR, not a verdict.
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<bool> Finishes(Task task, TimeSpan? bound = null)
    {
        if (await Task.WhenAny(task, Task.Delay(bound ?? Bound)) != task) return false;
        await task;
        return true;
    }

    private static bool Reached(Func<bool> condition, TimeSpan? bound = null) => SpinWait.SpinUntil(condition, bound ?? Bound);

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
        ?? throw new InvalidOperationException($"{owner.GetType().Name}.{name} is gone; update the case.");

    // ProjectServices.OpenProjectAsync waits for the same semaphore a workspace listing holds while it waits for the host-wide creation gate.
    private static async Task<string> OpenProjectBehindCreation(string directory)
    {
        var project = Path.Combine(directory, "project");
        var other = Path.Combine(directory, "other");
        IsolatedGit.Repository(project);
        IsolatedGit.Repository(other);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project)]);
        var session = new ProjectServices(project, state);
        var creating = await state.LockWorkspacesAsync(CancellationToken.None);
        Task listing, opening;
        bool opened;
        try
        {
            listing = session.ListWorkspacesAsync(project).AsTask();
            Require(!listing.IsCompleted, "The listing waits for the creation gate.");
            opening = session.OpenProjectAsync(other).AsTask();
            opened = await Finishes(opening);
        }
        finally { creating.Dispose(); }
        Require(await Finishes(Task.WhenAll(listing, opening)), "Both calls end once the creation gate is free.");
        if (!opened) throw new Proven($"OpenProjectAsync for another folder did not finish in {Bound.TotalSeconds} s while a workspace creation held the registry gate; it finished as soon as the gate was released.");
        return "opening another folder finished while the creation gate was held";
    }

    // A session bound to a checkout that is then removed must not bring its folder back by creating parents.
    private static async Task<string> MutationAfterFolderRemoved(string directory)
    {
        var project = Path.Combine(directory, "project");
        var removed = Path.Combine(directory, "removed");
        IsolatedGit.Repository(project);
        IsolatedGit.Repository(removed);
        var session = new ProjectServices(project, new HostStateStore(Path.Combine(directory, "state")));
        await session.OpenProjectAsync(removed);
        Directory.Delete(removed, true);
        var refused = false;
        try { await session.ApplyFileActionAsync(new("create-file", "sub/created.txt")); }
        catch (DirectoryNotFoundException) { refused = true; }
        if (Directory.Exists(removed)) throw new Proven("creating a file through a session whose workspace was removed brought the removed folder back.");
        Require(refused, "The host refuses the action.");
        return "the host refused to write into a removed workspace";
    }

    // A superseded switch cancels its OpenProjectAsync: canceled while it waits for the session or inside Git, it changes
    // nothing, leaves no Git child and the session opens the next folder.
    private static async Task<string> OpenIsSafeToCancel(string directory)
    {
        var project = Path.Combine(directory, "project");
        var blocked = Path.Combine(directory, "blocked");
        IsolatedGit.Repository(project);
        IsolatedGit.Repository(blocked);
        // Not a checkout root, so opening it asks Git.
        var inside = Path.Combine(blocked, "inside");
        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(project, "here.txt"), "here");
        var session = new ProjectServices(project, new HostStateStore(Path.Combine(directory, "state")));
        static async Task<bool> Canceled(Task call)
        {
            try { return !await Finishes(call); }
            catch (OperationCanceledException) { return true; }
        }

        var mutations = (SemaphoreSlim)Field(session, "mutations");
        await mutations.WaitAsync();
        using (var cancel = new CancellationTokenSource())
        {
            var waiting = session.OpenProjectAsync(blocked, cancel.Token).AsTask();
            Require(!waiting.IsCompleted, "The open waits for the session's gate.");
            await cancel.CancelAsync();
            var canceled = await Canceled(waiting);
            mutations.Release();
            if (!canceled) throw new Proven("an open canceled while it waited for its session did not end as canceled.");
        }

        var config = Path.Combine(blocked, ".git", "config");
        File.Delete(config);
        using (var fifo = Process.Start("mkfifo", [config])) Require(fifo.WaitForExit((int)Bound.TotalMilliseconds) && fifo.ExitCode == 0, "mkfifo failed.");
        using (var cancel = new CancellationTokenSource())
        {
            var running = session.OpenProjectAsync(inside, cancel.Token).AsTask();
            // Opening the write end returns once Git has opened the read end; it then waits for configuration that never comes.
            var opening = Task.Run(() => new FileStream(config, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0));
            Require(await Finishes(opening), "Git reads the repository's configuration.");
            await using var pipe = await opening;
            Require(!running.IsCompleted, "The open is inside Git.");
            await cancel.CancelAsync();
            if (!await Canceled(running)) throw new Proven("an open canceled inside Git did not end as canceled.");
            // A pipe nobody reads any more breaks: no Git child is left behind.
            if (!Reached(() =>
            {
                try { pipe.Write("\n"u8); return false; }
                catch (IOException) { return true; }
            })) throw new Proven("a canceled open left its Git process reading.");
        }
        Require(mutations.CurrentCount == 1, "The session's gate is free again.");
        Require((await session.ReadFileAsync("here.txt")).Text == "here", "A canceled open leaves the session on its folder.");
        await session.OpenProjectAsync(directory);
        return "canceled at the gate and inside Git: same folder, free gate, no Git child";
    }

    // A newer read of a document cancels the older one's GetDiffAsync and GetDiffSidesAsync (LatestRequest). Canceled inside
    // Git, each ends as canceled and leaves no Git child, and the session answers the next read. ReadFileAsync only reads bytes
    // and holds no gate, so it changes nothing when canceled either.
    private static async Task<string> DiffReadsAreSafeToCancel(string directory)
    {
        var project = Path.Combine(directory, "project");
        IsolatedGit.Repository(project);
        File.WriteAllText(Path.Combine(project, "notes.txt"), "one\n");
        IsolatedGit.Run(project, "add", "-A");
        IsolatedGit.Run(project, "commit", "-m", "fixture");
        File.WriteAllText(Path.Combine(project, "notes.txt"), "two\n");
        var session = new ProjectServices(project, new HostStateStore(Path.Combine(directory, "state")));
        var config = Path.Combine(project, ".git", "config");
        var saved = File.ReadAllBytes(config);
        (string Name, Func<CancellationToken, Task> Read)[] reads =
        [
            ("GetDiffAsync", token => session.GetDiffAsync("notes.txt", "working", "", token).AsTask()),
            ("GetDiffSidesAsync", token => session.GetDiffSidesAsync("notes.txt", "working", "", token).AsTask()),
        ];
        foreach (var (name, read) in reads)
        {
            File.Delete(config);
            using (var fifo = Process.Start("mkfifo", [config])) Require(fifo.WaitForExit((int)Bound.TotalMilliseconds) && fifo.ExitCode == 0, "mkfifo failed.");
            using (var cancel = new CancellationTokenSource())
            {
                var running = read(cancel.Token);
                // Opening the write end returns once Git has opened the read end; it then waits for configuration that never comes.
                var opening = Task.Run(() => new FileStream(config, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0));
                Require(await Finishes(opening), name + " runs Git, which reads the repository's configuration.");
                await using var pipe = await opening;
                Require(!running.IsCompleted, name + " is inside Git.");
                await cancel.CancelAsync();
                var canceled = false;
                try { canceled = !await Finishes(running); }
                catch (OperationCanceledException) { canceled = true; }
                if (!canceled) throw new Proven(name + " canceled inside Git did not end as canceled.");
                if (!Reached(() =>
                {
                    try { pipe.Write("\n"u8); return false; }
                    catch (IOException) { return true; }
                })) throw new Proven("a canceled " + name + " left its Git process reading.");
            }
            File.Delete(config);
            File.WriteAllBytes(config, saved);
        }
        Require((await session.GetDiffAsync("notes.txt", "working")).Contains("+two", StringComparison.Ordinal), "The session reads the diff after the canceled reads.");
        Require((await session.GetDiffSidesAsync("notes.txt", "working")).Modified == "two\n", "The session reads the diff's sides after the canceled reads.");
        return "canceled inside Git, both diff reads ended as canceled with no Git child, and the session reads on";
    }

    // A plugin's terminal hook must not run under PtyTerminalService.gate, which every other terminal call needs.
    private static async Task<string> HookUnderTerminalLock(string directory)
    {
        var terminals = new PtyTerminalService("/bin/sh");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var offers = new List<bool>();
        var closedStarts = 0;
        terminals.EnvironmentContributor = terminal =>
        {
            if (terminal.TabKey == "slow" || terminal.TabKey == "closed" && Interlocked.Increment(ref closedStarts) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromMinutes(1));
            }
            return new Dictionary<string, string>();
        };
        terminals.RevivePrefill = terminal => terminal.TabKey == "slow" ? new TerminalPrefill("echo revived", false) : null;
        // The offer is published once the shell it is about runs.
        terminals.ReviveGate = (terminal, _) => () => offers.Add(terminals.List().Any(process => process.Terminal == terminal && process.Pid is not null));
        TerminalAttachRequest Request(string tab) => new(tab, directory, "client") { TabKey = tab };
        Task<ITerminalSession> Start(string tab) => Task.Run(() => terminals.AttachAsync(Request(tab)).AsTask());
        try
        {
            var attaching = Start("slow");
            bool unrelated;
            Task other;
            Task<ITerminalSession> joining;
            try
            {
                Require(entered.Wait(Bound), "The environment hook runs for a new terminal.");
                other = Task.Run(async () =>
                {
                    await terminals.IsBusyAsync("some-other-session");
                    await (await terminals.AttachAsync(Request("quick"))).DisposeAsync();
                });
                unrelated = await Finishes(other);
                if (!unrelated) throw new Proven($"calls for an unrelated terminal did not return in {Bound.TotalSeconds} s while a plugin's environment hook was running.");
                joining = terminals.AttachAsync(Request("slow")).AsTask();
                Require(!joining.IsCompleted, "A second attach for a shell that is starting waits for it.");
            }
            finally { release.Set(); }
            await using var first = await attaching.WaitAsync(Bound);
            await using var second = await joining.WaitAsync(Bound);
            Require(first.Created && !second.Created && terminals.List().Count(process => process.Terminal.TabKey == "slow") == 1,
                "Both attaches share the one shell the first started.");
            Require(offers is [true], "The resume offer was published once, after its shell started.");

            entered.Reset();
            release.Reset();
            var closing = Start("closed");
            try
            {
                Require(entered.Wait(Bound), "The environment hook runs for the terminal that is closed while it starts.");
                var close = Task.Run(() => terminals.CloseAsync("closed").AsTask());
                if (!await Finishes(close)) throw new Proven($"closing a terminal did not return in {Bound.TotalSeconds} s while a plugin's hook was starting its shell.");
                var reopening = Start("closed");
                if (!await Finishes(reopening)) throw new Proven("a tab reopened while its closed start was still running got no shell until that start ended.");
                await (await reopening).DisposeAsync();
            }
            finally { release.Set(); }
            try
            {
                await (await closing.WaitAsync(Bound)).DisposeAsync();
                throw new Proven("a terminal closed while its shell was starting still got a shell.");
            }
            catch (IOException) { }
            Require(terminals.List().Count(process => process.Terminal.TabKey == "closed") == 1, "Only the reopened tab has a shell.");
            return "a running hook delayed only its own shell, a second attach joined it, and a closed start spawned nothing";
        }
        finally { await terminals.DisposeAsync(); }
    }

    // A slow shell spawn and a slow folder check must delay their own shell only: PtyTerminalService.gate serves every other
    // terminal call, so neither may run under it. A close that arrives while the spawn waits still ends in no shell and no process.
    private static async Task<string> SpawnUnderTerminalLock(string directory)
    {
        var slowFolder = Path.Combine(directory, "slow-folder");
        Directory.CreateDirectory(slowFolder);
        foreach (var (stage, seam) in new[] { ("spawn", true), ("folder check", false) })
        {
            var terminals = new PtyTerminalService("/bin/sh");
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var marker = "sleep 71" + (seam ? "23" : "24") + ".5";
            if (seam) terminals.SpawnSeam = request => { if (request.SessionId == "slow") { entered.Set(); release.Wait(TimeSpan.FromMinutes(1)); } };
            else terminals.FolderExists = path => { if (path == slowFolder) { entered.Set(); release.Wait(TimeSpan.FromMinutes(1)); } return Directory.Exists(path); };
            var slowRoot = seam ? directory : slowFolder;
            try
            {
                var attaching = Task.Run(() => terminals.AttachAsync(new("slow", slowRoot, "client") { TabKey = "slow", Program = marker }).AsTask());
                Task<ITerminalSession> joining;
                try
                {
                    Require(entered.Wait(Bound), $"The {stage} of the slow terminal runs.");
                    var other = Task.Run(async () =>
                    {
                        _ = terminals.List();
                        await terminals.IsBusyAsync("some-other-session");
                        await using var quick = await terminals.AttachAsync(new("quick", directory, "client") { TabKey = "quick" });
                        await quick.ResizeAsync(100, 30);
                        _ = terminals.List();
                        await terminals.CloseAsync("quick");
                    });
                    if (!await Finishes(other)) throw new Proven($"list, attach, resize and close of another terminal did not return in {Bound.TotalSeconds} s while a {stage} was slow: the terminal lock was held across it.");
                    joining = terminals.AttachAsync(new("slow", slowRoot, "second") { TabKey = "slow" }).AsTask();
                    Require(!joining.IsCompleted, $"A second attach for a shell whose {stage} runs waits for it.");
                    // Closed while it starts: the slow shell must never appear, and the process the spawn made must end.
                    var close = Task.Run(() => terminals.CloseAsync("slow").AsTask());
                    if (!await Finishes(close)) throw new Proven($"closing a terminal did not return in {Bound.TotalSeconds} s while its {stage} was slow.");
                }
                finally { release.Set(); }
                foreach (var attach in new[] { attaching, joining })
                    try
                    {
                        await (await attach.WaitAsync(Bound)).DisposeAsync();
                        throw new Proven($"a terminal closed during its {stage} still got a shell.");
                    }
                    catch (IOException) { }
                Require(terminals.List().Count(process => process.Terminal.TabKey == "slow") == 0, "The closed terminal has no shell.");
                if (seam && !Reached(() => !Pgrep(marker)))
                    throw new Proven("the shell a closed start spawned was left running.");
            }
            finally { release.Set(); await terminals.DisposeAsync(); }
        }
        return "another terminal's calls went through a slow spawn and a slow folder check, and a start closed meanwhile left no shell";
    }

    private static bool Pgrep(string text)
    {
        using var pgrep = Process.Start(new ProcessStartInfo("pgrep", ["-f", text]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        pgrep.StandardOutput.ReadToEnd();
        pgrep.WaitForExit();
        return pgrep.ExitCode == 0;
    }

    // The undo window passes just as the tab is restored: the restored tab must keep a shell.
    private static async Task<string> UndoExpiryKillsRestoredTab(string directory)
    {
        var terminals = new PtyTerminalService("/bin/sh", undoCloseSeconds: () => 1);
        var tab = new TerminalTab("tab", "Terminal");
        var session = TerminalTab.SessionFor(directory, tab.Key);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ITerminalSession>? restoring = null;
        terminals.SessionClosed = (_, _) => ended.TrySetResult();
        terminals.ExpiryDecided = async () =>
        {
            await terminals.ReserveAsync(directory, tab);
            restoring = terminals.AttachAsync(new(session, directory, "second") { TabKey = tab.Key }).AsTask();
        };
        try
        {
            await terminals.ReserveAsync(directory, tab);
            await using var first = await terminals.AttachAsync(new(session, directory, "first") { TabKey = tab.Key });
            await terminals.CloseTabForUndoAsync(directory, tab.Key);
            Require(await Finishes(ended.Task), "The undo window passes and the closed session ends.");
            Require(restoring is not null, "The tab was restored after the expiry decided and before the session ended.");
            await using var restored = await restoring!.WaitAsync(Bound);
            if (!terminals.List().Any(process => process.Terminal.TabKey == tab.Key && process.Pid is not null))
                throw new Proven("a tab restored as its undo window passed got its old shell, which the expiry then ended: the restored tab has no shell.");
            Require(restored.Created, "A tab restored after the expiry took the old shell starts a new one.");
            return "the tab restored as its undo window passed has a shell of its own";
        }
        finally { await terminals.DisposeAsync(); }
    }

    // A tab restored just after its undo window decided to end the session either keeps the session with its title and agent
    // record, or is a fresh tab that was reported closed before its new shell began. The expiry's close report must never land
    // on the restored shell: the plugin runtime would drop the record and the title of a tab that is alive.
    private static async Task<string> UndoExpiryForgetsRestoredTab(string directory)
    {
        var terminals = new PtyTerminalService("/bin/sh", undoCloseSeconds: () => 1);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await using var runtime = new PluginRuntime(new() { StateDirectory = null, State = state, Terminals = terminals, Builtins = [], Log = (_, _, _) => { } });
        await runtime.Start();
        var tab = new TerminalTab("tab", "Terminal");
        var terminal = new TerminalRef(directory, tab.Key);
        var session = TerminalTab.SessionFor(directory, tab.Key);
        var reported = new List<bool>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var parked = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        var pause = false;
        var real = terminals.SessionClosed!;
        terminals.SessionClosed = (id, closed) =>
        {
            // The close is reported while the restore either has a shell already (the bug) or waits for this report.
            if (pause)
            {
                parked.Set();
                released.Wait(Bound);
            }
            reported.Add(terminals.List().Any(process => process.Terminal == terminal && process.Pid is not null));
            real(id, closed);
            ended.TrySetResult();
        };
        void Remember()
        {
            state.SetTerminalAgent(terminal, new TerminalAgentRecord("claude", "claude") { SessionId = "conversation" });
            state.SetTerminalTitle(terminal, "Build", TerminalTitleSource.User);
        }
        bool Remembered() => state.Current.TerminalAgents.Any(agent => agent.Terminal == terminal) && state.Current.TerminalTitles.Any(title => title.Terminal == terminal);
        try
        {
            // Restored inside the window: the same shell, its record and its title.
            await terminals.ReserveAsync(directory, tab);
            await using (var first = await terminals.AttachAsync(new(session, directory, "first") { TabKey = tab.Key }))
            {
                Remember();
                await terminals.CloseTabForUndoAsync(directory, tab.Key);
                await terminals.ReserveAsync(directory, tab);
                await using var again = await terminals.AttachAsync(new(session, directory, "second") { TabKey = tab.Key });
                Require(!again.Created && Remembered() && reported.Count == 0, "A tab restored inside its undo window keeps its shell, record and title, and is not reported closed.");
            }

            // Restored once the expiry has decided: the restore starts a new shell, which must not be forgotten by the old close.
            Task<ITerminalSession>? restoring = null;
            pause = true;
            terminals.ExpiryDecided = async () =>
            {
                await terminals.ReserveAsync(directory, tab);
                restoring = terminals.AttachAsync(new(session, directory, "third") { TabKey = tab.Key }).AsTask();
            };
            Require(terminals.List().Any(process => process.Terminal == terminal && process.Pid is not null), "The tab's shell runs before it is closed.");
            await terminals.CloseTabForUndoAsync(directory, tab.Key);
            Require(parked.Wait(Bound), "The undo window passes and the close is about to be reported.");
            // Either the restored shell is already running (the bug) or the restore waits for the report (the fix).
            Require(Reached(() => restoring is not null && (terminals.EndWaiters > 0 || terminals.List().Any(process => process.Terminal == terminal && process.Pid is not null))),
                "The restore reaches its wait or its shell.");
            released.Set();
            await Finishes(ended.Task);
            await using var restored = await restoring!.WaitAsync(Bound);
            if (reported is not [false])
                throw new Proven($"a tab restored as its undo window passed was reported closed after its new shell ran ({string.Join(", ", reported)}): the runtime dropped the agent record and title of a live tab. Record and title kept: {Remembered()}.");
            Require(restored.Created, "A tab restored after the expiry decided starts a new shell.");
            if (Remembered()) throw new InvalidOperationException("The expired session's record and title are forgotten before the new shell.");

            // The same through a close that ends the shell at once (a plain close, and the exit of a shell whose tab waits for undo).
            Remember();
            parked.Reset();
            released.Reset();
            reported.Clear();
            restoring = null;
            var closingNow = Task.Run(() => terminals.CloseAsync(session).AsTask());
            Require(parked.Wait(Bound), "The close is about to be reported.");
            await terminals.ReserveAsync(directory, tab);
            restoring = terminals.AttachAsync(new(session, directory, "fourth") { TabKey = tab.Key }).AsTask();
            Require(Reached(() => terminals.EndWaiters > 0 || terminals.List().Any(process => process.Terminal == terminal && process.Pid is not null)),
                "The restore reaches its wait or its shell.");
            released.Set();
            await closingNow.WaitAsync(Bound);
            await using var afterClose = await restoring.WaitAsync(Bound);
            if (reported is not [false])
                throw new Proven($"a tab restored while its plain close was being reported was reported closed after its new shell ran ({string.Join(", ", reported)}). Record and title kept: {Remembered()}.");
            Require(afterClose.Created && !Remembered(), "The tab restored after a plain close is fresh, with its old record and title forgotten.");
            return "a tab restored as its undo window passed, or while a plain close was reported, is fresh: its old record was forgotten before its new shell started";
        }
        finally { released.Set(); await terminals.DisposeAsync(); }
    }

    // A revived tab's resume offer is published once its shell runs. A close that comes while the offer is published ends the
    // session and reports it closed; the attach used to report it closed again, so every listener (the plugin runtime forgets the
    // agent record and the offer, plugin hosts end their watch of the tab) ran twice. One close is reported once, after the offer.
    private static async Task<string> RevivedTabClosedReportsOnce(string directory)
    {
        var terminals = new PtyTerminalService("/bin/sh");
        var log = new List<string>();
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        terminals.RevivePrefill = _ => new TerminalPrefill("echo revived", false);
        terminals.ReviveGate = (_, _) => () =>
        {
            parked.Set();
            release.Wait(Bound);
            lock (log) log.Add("offer");
        };
        terminals.SessionClosed = (_, _) => { lock (log) log.Add("closed"); };
        try
        {
            var attaching = Task.Run(() => terminals.AttachAsync(new("revived", directory, "client") { TabKey = "tab" }).AsTask());
            Require(parked.Wait(Bound), "The shell runs and its offer is being published.");
            var closing = Task.Run(() => terminals.CloseAsync("revived").AsTask());
            // The session has left the service in the close's first step, whether or not its report waits for the offer.
            Require(Reached(() => !terminals.List().Any(process => process.Terminal.TabKey == "tab")), "The close takes the session.");
            release.Set();
            await closing.WaitAsync(Bound);
            await (await attaching.WaitAsync(Bound)).DisposeAsync();
            string[] seen;
            lock (log) seen = [.. log];
            if (seen.Count(entry => entry == "closed") > 1)
                throw new Proven($"a revived tab closed while its offer was published was reported closed {seen.Count(entry => entry == "closed")} times ({string.Join(", ", seen)}).");
            Require(seen is ["offer", "closed"], "The close is reported once, after the offer it forgets: " + string.Join(", ", seen));
            return "the close was reported once, after the offer";
        }
        finally { release.Set(); await terminals.DisposeAsync(); }
    }

    // The attach creates the holder, then awaits revival preparation with the caller's token: canceling there leaves a holder nobody reads.
    private static async Task<string> CanceledAttachDuringRevival(string directory)
    {
        var marker = Path.Combine(directory, "shell-finished");
        var terminals = new PtyTerminalService("/bin/sh");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        terminals.RevivePrefill = _ => new TerminalPrefill("echo revived", false);
        terminals.PrepareRevival = async (_, token) => { entered.TrySetResult(); await never.Task.WaitAsync(token); };
        using var cancel = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        try
        {
            // Four times the output an unread holder may queue (TerminalRecorder.ResumeBytes), then a marker file.
            var request = new TerminalAttachRequest("revived", directory, "first")
            { TabKey = "tab", Program = $"head -c {4 * TerminalRecorder.ResumeBytes} /dev/zero | tr '\\0' x; : > '{marker}'" };
            var attaching = terminals.AttachAsync(request, cancel.Token).AsTask();
            await entered.Task.WaitAsync(Bound);
            await cancel.CancelAsync();
            try { await attaching.WaitAsync(Bound); throw new InvalidOperationException("The canceled attach returned a session."); }
            catch (OperationCanceledException) { }
            terminals.PrepareRevival = null;
            var drained = Reached(() => File.Exists(marker));
            await using var viewer = await terminals.AttachAsync(new("revived", directory, "second") { TabKey = "tab", Yield = true });
            var refused = viewer.Detached.IsCompleted;
            // Taking over proves the cause: with a reader, the same shell finishes.
            await using var holder = await terminals.AttachAsync(new("revived", directory, "second") { TabKey = "tab" });
            var reading = Task.Run(async () => { try { await foreach (var _ in holder.ReadAsync(stop.Token)) { } } catch (OperationCanceledException) { } });
            Require(Reached(() => File.Exists(marker)), "The shell finishes once a client takes the session over and reads it.");
            await stop.CancelAsync();
            await reading.WaitAsync(Bound);
            if (!drained && refused)
                throw new Proven($"after the canceled attach the session still has a holder nobody reads: the shell blocked on its output and did not finish in {Bound.TotalSeconds} s, and another client's yielding attach came back already detached. A take-over let it finish.");
            Require(drained && !refused, $"The two signs of a stuck holder agree: output drained: {drained}, yielding attach refused: {refused}.");
            return "the canceled attach let go: the shell finished its output and another client's yielding attach held it";
        }
        finally { await terminals.DisposeAsync(); }
    }

    // A save of language options and a reload of the project's language file must not wait for each other. They did: the save
    // asked for the file under the state lock, while the reload published under the file's lock.
    private static string StateLanguageFileDeadlock(string directory)
    {
        const string server = "csharp";
        var project = Path.Combine(directory, "project");
        IsolatedGit.Repository(project);
        string Portable(string value) => new System.Text.Json.Nodes.JsonObject { ["arguments"] = new System.Text.Json.Nodes.JsonArray(value) }.ToJsonString();
        void Share(string value) => ProjectLanguageFile.Save(project, server, ProjectLanguageFile.PortableOf(WorkspaceLanguageConfiguration.Parse(Portable(value), server)));
        Share("--first");
        var state = new HostStateStore(Path.Combine(directory, "state"));
        Task.Run(async () =>
        {
            await state.ChangeAsync([HostStateChange.OpenProject(project)]);
            await new ProjectServices(project, state).ListWorkspacesAsync(project);
        }).WaitAsync(Bound).GetAwaiter().GetResult();
        var shared = state.ProjectLanguage(project);
        Require(shared.Servers.ContainsKey(server), "The project file shares the server's options: " + shared.ToJson());
        // A save reads the workspace's language metadata. A FIFO there parks the writer in the middle of its save.
        var metadata = (string)typeof(HostStateStore).GetMethod("LanguageMetadataPath", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(state, [project, server])!;
        Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
        if (File.Exists(metadata)) File.Delete(metadata);
        Fifo(metadata);
        var fileGate = (Lock)Field(state, "languageFileGate");

        Exception? writerError = null, reloaderError = null;
        // Saving the shared values with no local override: Localize gives "{}", so the save asks what the file shares again.
        var writer = new Thread(() =>
        {
            try { state.SaveWorkspaceLanguage(project, server, shared.Servers[server].ToJsonString()); }
            catch (Exception error) { writerError = error; }
        })
        { IsBackground = true, Name = "race-writer" };
        var fileHeld = new ManualResetEventSlim();
        var publish = new ManualResetEventSlim();
        // What a watcher's debounce timer or any first load does: it is inside languageFileGate when it publishes a changed file.
        var reloader = new Thread(() =>
        {
            try
            {
                lock (fileGate)
                {
                    fileHeld.Set();
                    publish.Wait();
                    state.ProjectLanguage(project);
                }
            }
            catch (Exception error) { reloaderError = error; }
        })
        { IsBackground = true, Name = "race-reloader" };
        writer.Start();
        // Opening the write end returns only once the writer has opened the read end.
        var opening = Task.Run(() => new FileStream(metadata, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        Require(opening.Wait(Bound), "The writer never read the language metadata: " + writerError);
        reloader.Start();
        Require(fileHeld.Wait(Bound), "The reloader takes the language file lock while the writer is parked.");
        Share("--second");
        var contended = Monitor.LockContentionCount;
        publish.Set();
        Require(Reached(() => Monitor.LockContentionCount > contended && Blocked(reloader)),
            "The reload waits to publish behind the parked save: " + reloaderError);
        var read = Task.Run(() => state.Current);
        var readable = read.Wait(Bound);
        using (var pipe = opening.Result)
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(new HostStateStore.LanguageMetadata(project, server, "{}"), HostJson.Default.LanguageMetadata));
        var finished = writer.Join(Bound) && reloader.Join(Bound);
        if (!finished)
            throw new Proven($"a save of language options and a reload of the language file still waited for each other after {Bound.TotalSeconds} s, and every later change of the host state waits behind them.");
        if (!readable) throw new Proven($"a read of the host state did not return in {Bound.TotalSeconds} s while a save of language options read a file.");
        Require(writerError is null && reloaderError is null, $"A thread failed: {writerError}{reloaderError}");
        return "the save and the reload both finished";
    }

    // The settings validator, the dependency cascade and a registry rewrite are outside code: the state computes with them
    // while any other change and any read go through, and computes again if the state moved meanwhile.
    private static string StateCallbacksUnderLock(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var record = new TerminalAgentRecord("claude", "claude");
        // Runs `change`, parks it in the callback's run number `parkAt` and changes the state from here meanwhile.
        void Interleave(string callback, int parkAt, Action<Action> install, Action change, Func<HostState, bool> applied)
        {
            var runs = 0;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            install(() =>
            {
                if (Interlocked.Increment(ref runs) != parkAt) return;
                entered.Set();
                release.Wait(TimeSpan.FromMinutes(1));
            });
            Exception? error = null;
            var changing = new Thread(() =>
            {
                try { change(); }
                catch (Exception thrown) { error = thrown; }
            })
            { IsBackground = true, Name = "race-" + callback };
            changing.Start();
            Require(entered.Wait(Bound), $"The {callback} runs: {error}");
            var other = new TerminalRef(project, callback);
            var meanwhile = Task.Run(() =>
            {
                state.SetTerminalAgent(other, record);
                _ = state.Current;
            });
            var passed = meanwhile.Wait(Bound);
            release.Set();
            if (!passed) throw new Proven($"another change and a read of the host state did not finish in {Bound.TotalSeconds} s while the {callback} ran.");
            Require(changing.Join(Bound) && error is null, $"The change with the {callback} ends: {error}");
            var current = state.Current;
            Require(runs == parkAt + 1, $"The {callback} ran again on the newer state: {runs} runs.");
            Require(applied(current) && current.TerminalAgents.Any(agent => agent.Terminal == other), $"Both the change with the {callback} and the one made meanwhile hold.");
        }

        var settings = JsonSerializer.Serialize(new { level = 1 });
        // A batch runs its callbacks once before it acts and once in the step that applies it, which is the run to interleave.
        // Not on the dispatcher: Interleave runs each act on a thread of its own, the thread its hook parks.
        Interleave("validator", 2,
            hook => state.PluginNamespaceValidator = (_, value) => { hook(); return value; },
            () => state.ChangeAsync([HostStateChange.PluginSettings("race", settings)]).AsTask().GetAwaiter().GetResult(),
            current => current.PluginSettings.ContainsKey("race"));
        state.PluginNamespaceValidator = null;
        // Not on the dispatcher: Interleave runs each act on a thread of its own, the thread its hook parks.
        Interleave("cascade", 2,
            hook => state.PluginDependents = (_, _) => { hook(); return [("race-dependent", null)]; },
            () => state.ChangeAsync([HostStateChange.PluginEnabled("race", false)]).AsTask().GetAwaiter().GetResult(),
            current => current.PluginSettings.ContainsKey("race-dependent"));
        state.PluginDependents = null;
        Action rewriting = () => { };
        Interleave("registry-rewrite", 1,
            hook => rewriting = hook,
            () => state.ChangeWorkspaces(current =>
            {
                rewriting();
                return current.Append(new("race", project, WorkspaceKinds.Default, project, "main", "main"));
            }),
            current => current.Workspaces.Any(workspace => workspace.Id == "race"));

        // A callback that changes the state would make its own change run for ever, so it is refused.
        state.PluginNamespaceValidator = (_, value) =>
        {
            state.SetTerminalAgent(new(project, "reentrant"), record);
            return value;
        };
        try
        {
            StateWrites.Wait(() => state.ChangeAsync([HostStateChange.PluginSettings("race", JsonSerializer.Serialize(new { level = 2 }))]));
            throw new Proven("a settings validator changed the state while its own change was applied.");
        }
        catch (InvalidOperationException) { }
        return "changes and reads went through while the validator, the cascade and a registry rewrite ran";
    }

    // The state file is written outside the lock that reads and watchers take, and before anyone sees the change.
    private static string StateWriteUnderLock(string directory)
    {
        var project = Path.Combine(directory, "project");
        var home = Path.Combine(directory, "state");
        Directory.CreateDirectory(project);
        var state = new HostStateStore(home);
        var temporary = Path.Combine(home, HostStateStore.FileName + ".tmp");
        Fifo(temporary);
        var slow = new TerminalRef(project, "slow");
        // Far more than a pipe holds, so the write cannot end before the case reads it.
        var command = new string('x', 1 << 20);
        Exception? error = null;
        var writer = new Thread(() =>
        {
            try { state.SetTerminalAgent(slow, new("claude", command)); }
            catch (Exception thrown) { error = thrown; }
        })
        { IsBackground = true, Name = "race-writer" };
        writer.Start();
        // Opening the read end returns only once the writer has opened the write end.
        var opening = Task.Run(() => new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        Require(opening.Wait(Bound), "The writer never opened the state file: " + error);
        var reading = Task.Run(async () =>
        {
            _ = state.Current;
            await foreach (var snapshot in state.WatchAsync()) return snapshot;
            throw new InvalidOperationException("The watch ended.");
        });
        var readable = reading.Wait(Bound);
        using var written = new MemoryStream();
        using (var pipe = opening.Result) pipe.CopyTo(written);
        Require(writer.Join(Bound) && error is null, "The change ends once its file is written: " + error);
        if (!readable) throw new Proven($"a read and a new watcher of the host state did not finish in {Bound.TotalSeconds} s while the state file was being written.");
        if (reading.Result.TerminalAgents.Any(agent => agent.Terminal == slow)) throw new Proven("a watcher saw a change before it was on disk.");
        Require(Encoding.UTF8.GetString(written.ToArray()).Contains(command, StringComparison.Ordinal) && state.Current.TerminalAgents.Any(agent => agent.Terminal == slow),
            "The change was written and then published.");
        return "reads and watchers went on while the state file was written, and saw the change only after it";
    }

    // Changes computed at the same time must all hold, reach a watcher in revision order and be on disk.
    private static string StateConcurrentChanges(string directory)
    {
        const int writers = 8, each = 40;
        var project = Path.Combine(directory, "project");
        var home = Path.Combine(directory, "state");
        Directory.CreateDirectory(project);
        var state = new HostStateStore(home);
        using var limit = new CancellationTokenSource(Bound * 3);
        var revisions = new List<long>();
        var watcher = state.WatchStoredAsync(limit.Token).GetAsyncEnumerator();
        Require(watcher.MoveNextAsync().AsTask().Wait(Bound), "A watcher starts with the current snapshot.");
        revisions.Add(watcher.Current.Revision);
        var watching = Task.Run(async () =>
        {
            while (watcher.Current.TerminalAgents.Count < writers * each && await watcher.MoveNextAsync()) revisions.Add(watcher.Current.Revision);
            await watcher.DisposeAsync();
        });
        var changing = Enumerable.Range(0, writers).Select(writer => Task.Run(() =>
        {
            for (var index = 0; index < each; index++) state.SetTerminalAgent(new(project, $"{writer}-{index}"), new("claude", "claude"));
        })).ToArray();
        Require(Task.WhenAll(changing).Wait(Bound * 2) && watching.Wait(Bound), "Every change ends and reaches the watcher.");
        if (!revisions.SequenceEqual(Enumerable.Range(0, writers * each + 1).Select(step => revisions[0] + step)))
            throw new Proven("a watcher did not see every concurrent change once, in revision order.");
        var reloaded = new HostStateStore(home).Current.TerminalAgents.Count;
        if (state.Current.TerminalAgents.Count != writers * each || reloaded != writers * each)
            throw new Proven($"concurrent changes were lost: {state.Current.TerminalAgents.Count} in memory and {reloaded} on disk of {writers * each}.");
        return "every concurrent change held, in order, and is on disk";
    }

    private static bool Blocked(Thread thread) => (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;

    private static void Fifo(string path)
    {
        using var fifo = Process.Start("mkfifo", [path]);
        Require(fifo.WaitForExit((int)Bound.TotalMilliseconds) && fifo.ExitCode == 0, "mkfifo failed.");
    }
}