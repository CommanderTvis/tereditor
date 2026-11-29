using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Language;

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
            Host("open-project-behind-creation", OpenProjectBehindCreation),
            Host("hook-under-terminal-lock", HookUnderTerminalLock) with { Fixed = true },
            Host("canceled-attach-during-revival", CanceledAttachDuringRevival) with { Fixed = true },
            Host("activation-after-runtime-dispose", ActivationAfterDispose) with { Fixed = true },
            Host("claude-close-during-start", ClaudeCloseDuringStart),
            Host("claude-reopen-during-start", ClaudeReopenDuringStart),
            Host("pi-close-during-start", PiCloseDuringStart),
            Host("pi-reopen-during-start", PiReopenDuringStart),
            Host("acp-close-during-connect", AcpCloseDuringConnect),
        ];
        RaceCase[] screens =
        [
            new("superseded-switch-holds-gate", SupersededSwitch),
            new("switch-during-workspace-creation", SwitchDuringCreation),
            new("trash-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeDelete")),
            new("rename-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeRename")),
            new("create-after-workspace-removed", directory => FileDialogAfterRemoval(directory, "FileNodeNewFile")),
            new("stale-watcher-reload", StaleWatcherReload),
            new("stale-diff-refresh", StaleDiffRefresh),
        ];
        RaceCase[] deadlocks =
        [
            new("blueprint-terminal-deadlock", BlueprintTerminalDeadlock) { Fixed = true },
            new("state-language-file-deadlock", StateLanguageFileDeadlock),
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
        if (only is null && !gate)
            Console.WriteLine("SUSPECTED undo-expiry-kills-restored-tab: needs a hook between the lock's end and EndAsync in PtyTerminalService.ExpireAsync; no existing seam orders those two lines.");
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
            Require(!listing.IsCompleted && ((SemaphoreSlim)Field(session, "mutations")).CurrentCount == 0, "The listing holds the session while it waits for the creation gate.");
            opening = session.OpenProjectAsync(other).AsTask();
            opened = await Finishes(opening);
        }
        finally { creating.Dispose(); }
        Require(await Finishes(Task.WhenAll(listing, opening)), "Both calls end once the creation gate is free.");
        if (!opened) throw new Proven($"OpenProjectAsync for another folder did not finish in {Bound.TotalSeconds} s while a workspace creation held the registry gate; it finished as soon as the gate was released.");
        return "opening another folder finished while the creation gate was held";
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

    // HostStateStore.gate -> languageFileGate (SaveWorkspaceLanguage) against languageFileGate -> gate (ProjectLanguage publishing a changed file).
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
        // The workspace's language metadata is read under the state lock. A FIFO there parks the writer inside that lock.
        var metadata = (string)typeof(HostStateStore).GetMethod("LanguageMetadataPath", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(state, [project, server])!;
        Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
        if (File.Exists(metadata)) File.Delete(metadata);
        using (var fifo = Process.Start("mkfifo", [metadata])) Require(fifo.WaitForExit((int)Bound.TotalMilliseconds) && fifo.ExitCode == 0, "mkfifo failed.");
        var stateGate = Field(state, "gate");
        var fileGate = (Lock)Field(state, "languageFileGate");
        var fileGateHolder = Field(state, "languageFileGate");
        var ownerField = typeof(Lock).GetField("_owningThreadId", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("System.Threading.Lock no longer has _owningThreadId; update the case.");
        bool Waiting(Thread thread, object holds) => Convert.ToInt64(ownerField.GetValue(holds)) == thread.ManagedThreadId && (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;

        Exception? writerError = null, reloaderError = null;
        // Saving the shared values with no local override: Localize gives "{}", so the save asks the file again under the state lock.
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
        // Opening the write end returns only once the writer has opened the read end, inside the state lock.
        var opening = Task.Run(() => new FileStream(metadata, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        Require(opening.Wait(Bound), "The writer never read the language metadata: " + writerError);
        reloader.Start();
        Require(fileHeld.Wait(Bound), "The reloader takes the language file lock while the writer holds the state lock.");
        Share("--second");
        var contended = Monitor.LockContentionCount;
        using (var pipe = opening.Result)
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(new HostStateStore.LanguageMetadata(project, server, "{}"), HostJson.Default.LanguageMetadata));
        Require(Reached(() => Monitor.LockContentionCount > contended && Waiting(writer, stateGate)),
            "The writer waits for the language file lock while it holds the state lock: " + writerError);
        publish.Set();
        var writerDone = writer.Join(Bound);
        var reloaderDone = reloader.Join(TimeSpan.FromSeconds(1));
        if (!writerDone && !reloaderDone && Waiting(writer, stateGate) && Waiting(reloader, fileGateHolder))
        {
            var read = new Thread(() => _ = state.Current) { IsBackground = true };
            read.Start();
            var blocked = !read.Join(TimeSpan.FromSeconds(2));
            throw new Proven($"SaveWorkspaceLanguage holds the state lock and waits for languageFileGate, while a language file reload holds languageFileGate and waits for the state lock; both still waited after {Bound.TotalSeconds} s. A plain read of the host state then {(blocked ? "hung too" : "returned")}.");
        }
        Require(writerError is null && reloaderError is null, $"A thread failed: {writerError}{reloaderError}");
        return "both threads finished";
    }
}