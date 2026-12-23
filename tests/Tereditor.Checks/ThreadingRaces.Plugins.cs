using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Blueprint;
using Tereditor.Plugins.Blueprint.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.ClaudeCode.Host.Chat;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.SpecDialect;

namespace Tereditor.Checks;

internal static partial class ThreadingRaces
{
    internal sealed record RaceNote(string Text);

    [JsonSerializable(typeof(RaceNote))]
    private sealed partial class RaceJson : JsonSerializerContext;

    private sealed class RaceModule(string id, Func<IPluginHostContext, ValueTask<PluginDisposer?>> activate) : PluginHostModule
    {
        public override PluginContract Contract { get; } = PluginContract.Create(id, 1, [], [], RaceJson.Default);
        public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context) => activate(context);
    }

    private static (PluginManifest, PluginHostModule?) Fixture(string id, Func<IPluginHostContext, ValueTask<PluginDisposer?>> activate) =>
        (new(id, id, "puzzle-2-line", "1.0.0", PluginApi.Generation, 1) { EnabledByDefault = true, Host = id + ".dll" }, new RaceModule(id, activate));

    // DisposeAsync gives up waiting for a wedged pass, and the pass goes on to activate the next plugin.
    private static async Task<string> ActivationAfterDispose(string directory)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = 0;
        var released = 0;
        var state = new HostStateStore(directory);
        var runtime = new PluginRuntime(new PluginHostSeams
        {
            StateDirectory = directory,
            State = state,
            Log = (_, _, _) => { },
            DrainTimeout = TimeSpan.FromMilliseconds(50),
            DisposeTimeout = TimeSpan.FromMilliseconds(50),
            Builtins =
            [
                Fixture("race-first", async _ =>
                {
                    entered.TrySetResult();
                    await release.Task;
                    return () => { Interlocked.Increment(ref released); return ValueTask.CompletedTask; };
                }),
                Fixture("race-second", _ => { Interlocked.Increment(ref late); return ValueTask.FromResult<PluginDisposer?>(null); }),
            ]
        });
        var started = runtime.Start();
        try
        {
            await entered.Task.WaitAsync(Bound);
            Require(Volatile.Read(ref late) == 0, "The second plugin waits for the first one's activation.");
            await runtime.DisposeAsync().AsTask().WaitAsync(Bound);
        }
        finally { release.TrySetResult(); }
        await started.WaitAsync(Bound);
        if (Volatile.Read(ref late) != 0)
            throw new Proven("DisposeAsync returned while the first plugin was activating; when that activation finished, the running pass activated the second plugin into the disposed runtime.");
        if (Volatile.Read(ref released) != 1)
            throw new Proven("the first plugin finished activating after the runtime was disposed, and its disposer never ran.");
        return "no plugin activated after the runtime was disposed, and the one that finished late was disposed";
    }

    // Choosing an option types into the author's terminal, and the terminal service calls Blueprint's revive hook for that tab.
    // The two deadlocked when the hook ran under the terminal lock while the choice held Blueprint's lock across its write.
    private static string BlueprintTerminalDeadlock(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        const string document = "Intro.\n\n!control select language\n= Python — most conventional\n- Haskell — strongest types\n";
        var file = Path.Combine(project, BlueprintContract.File);
        var terminals = new PtyTerminalService("/bin/sh");
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            Builtins = [(SpecDialectManifest.Manifest, new SpecDialectHost()), (BlueprintContract.Manifest, new BlueprintHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        async Task Call<P, TResult>(PluginMethod<P, TResult> method, P parameters) => await runtime.CallAsync(new("blueprint", method.Name, parameters, "race"));
        Task.Run(async () =>
        {
            await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(SpecDialectContract.Id, true), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
            await runtime.Start();
            await Call(BlueprintContract.Open, new(project, new BlueprintIdea("a race"), BlueprintAgentId.Codex));
            File.WriteAllText(file, document);
            await Call(BlueprintContract.SetAuthor, new(project, new BlueprintTerminalAuthor("author")));
            // A tab with an agent record, which is what makes the host ask the revive hooks about it.
            state.SetTerminalAgent(new(project, "author"), new("claude", "claude") { SessionId = "race-conversation" });
        }).WaitAsync(Bound).GetAwaiter().GetResult();
        var revive = terminals.RevivePrefill ?? throw new InvalidOperationException("The runtime wires the revive hook.");
        var terminalGate = (Lock)Field(terminals, "gate");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (terminalGate) { held.Set(); release.Wait(); } }) { IsBackground = true, Name = "race-terminal-lock" };
        Exception? selectError = null;
        var select = new Thread(() =>
        {
            try { Call(BlueprintContract.Select, new(project, "language", "haskell")).GetAwaiter().GetResult(); }
            catch (Exception error) { selectError = error; }
        })
        { IsBackground = true, Name = "race-select" };
        TerminalPrefill? offered = null;
        var hook = new Thread(() => offered = revive(new(project, "author"))) { IsBackground = true, Name = "race-revive" };
        bool hooked;
        try
        {
            holder.Start();
            Require(held.Wait(Bound), "The case takes the terminal lock.");
            select.Start();
            // The file changes inside Blueprint's lock, before the choice writes to the terminal, which now waits for the held lock.
            Require(Reached(() => File.ReadAllText(file) != document), "Choosing an option writes the file: " + selectError);
            hook.Start();
            hooked = hook.Join(Bound);
        }
        finally { release.Set(); }
        Require(select.Join(Bound) && hook.Join(Bound) && selectError is null, "Both calls end once the terminal lock is free: " + selectError);
        Task.Run(async () => { await runtime.DisposeAsync(); await terminals.DisposeAsync(); }).WaitAsync(Bound).GetAwaiter().GetResult();
        if (!hooked)
            throw new Proven($"choosing a Blueprint option holds Blueprint's lock while it writes to the terminal: with the terminal lock held, Blueprint's revive hook did not return in {Bound.TotalSeconds} s, which is the deadlock of the two locks.");
        Require(offered is { Submit: true }, "The revive hook offers the author's tab its prefill.");
        return "the revive hook returned while a choice waited for the terminal lock";
    }

    private sealed class ClaudeRace : IAsyncDisposable
    {
        public required PluginRuntime Runtime { get; init; }
        public required PtyTerminalService Terminals { get; init; }
        public required string Project { get; init; }
        public required string Children { get; init; }
        public string Chat { get; } = Guid.NewGuid().ToString();
        public ManualResetEventSlim Held { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public Dictionary<string, string?> Previous { get; } = [];

        public async Task<TResult> Call<P, TResult>(PluginMethod<P, TResult> method, P parameters) =>
            PluginJson.Convert<TResult>(await Runtime.CallAsync(new("claude-code", method.Name, parameters, "race")));

        public int[] Pids() => File.Exists(Children) ? [.. File.ReadAllLines(Children).Where(line => line.Length > 0).Select(int.Parse)] : [];

        // A closed chat has no session left on the host, so no header either.
        public async Task<string> Status() => (await Call(ChatContract.Snapshot, new ChatKey(Project, Chat))).OfType<ChatHeaderPush>().LastOrDefault()?.Header.Status.ToString() ?? "closed";

        private Task? stopped;

        // Disposing the runtime disposes the chats, which returns once every task they started has ended.
        public Task Stop() => stopped ??= Runtime.DisposeAsync().AsTask().WaitAsync(Bound);

        public async ValueTask DisposeAsync()
        {
            Release.Set();
            await Stop();
            await Terminals.DisposeAsync();
            foreach (var (name, value) in Previous) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static bool Alive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }

    // The real plugin over the scripted CLI of the chat checks. A second plugin's launch contribution parks the first start
    // after it took its generation and before it assigns the child, which is where Claude Code's own contributors run. Only the
    // chat's own launch may take the park: the plugin's usage poller reads the same contributions in the background, and when
    // its first read came after the arming it took the park, so the "parked" start spawned a child the case then counted.
    private static async Task<ClaudeRace> StartClaude(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var fake = Path.Combine(directory, "fake", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        var children = Path.Combine(directory, "fake", "children.log");
        const string marker = "echo $! > \"$D/grandchild.pid\"";
        Require(ClaudeChatChecks.FakeClaude.Contains(marker, StringComparison.Ordinal), "The scripted CLI still records its chat spawns.");
        File.WriteAllText(fake, ClaudeChatChecks.FakeClaude.Replace(marker, "echo $$ >> \"$D/children.log\"; " + marker).Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var previous = new Dictionary<string, string?>();
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home"),
            [ClaudeCodeContract.PluginDirectoryVariable] = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin")
        })
        {
            previous[name] = Environment.GetEnvironmentVariable(name);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(name, path);
        }
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var terminals = new PtyTerminalService("/bin/sh");
        ClaudeRace? race = null;
        var armed = 0;
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Log = (_, _, _) => { },
            Builtins =
            [
                (ClaudeCodeManifest.Manifest, new ClaudeCodeHost()),
                Fixture("race-contributor", context =>
                {
                    context.AgentLaunch(_ =>
                    {
                        if (FromChatLaunch() && Interlocked.Exchange(ref armed, 0) == 1) { race!.Held.Set(); race.Release.Wait(TimeSpan.FromMinutes(1)); }
                        return null;
                    });
                    return ValueTask.FromResult<PluginDisposer?>(null);
                }),
            ],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        race = new ClaudeRace { Runtime = runtime, Terminals = terminals, Project = project, Children = children };
        foreach (var (name, value) in previous) race.Previous[name] = value;
        await state.ChangeAsync([HostStateChange.OpenProject(project)]);
        await runtime.Start();
        await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = fake, mode = "Chat" }))]);
        await runtime.Schedule();
        Require((await runtime.ListAsync()).All(entry => entry.Status == PluginStatus.Active), "Both plugins are active.");
        Volatile.Write(ref armed, 1);
        return race;
    }

    // Whether the contributions are read for a chat's start (ClaudeChatHost.Launch, which the session calls through a delegate, so it
    // is never inlined away), not for the Account tab, the usage poller or a revived tab.
    private static bool FromChatLaunch() =>
        new StackTrace().GetFrames().Any(frame => frame.GetMethod() is { Name: "Launch" } method && method.DeclaringType == typeof(ClaudeChatHost));

    private static async Task<string> ClaudeCloseDuringStart(string directory)
    {
        await using var race = await StartClaude(directory);
        await race.Call(ChatContract.Open, new ChatOpenParams(race.Project, race.Chat)).WaitAsync(Bound);
        Require(race.Held.Wait(Bound) && race.Pids().Length == 0, "The start is parked before its child exists.");
        await race.Call(ChatContract.Close, new ChatKey(race.Project, race.Chat)).WaitAsync(Bound);
        var status = await race.Status();
        race.Release.Set();
        await race.Stop();
        if (race.Pids() is [var child, ..])
            throw new Proven($"the chat was closed while it started, at status {status}; its claude process (pid {child}) started afterwards.");
        return "no child was started for the closed chat";
    }

    private static async Task<string> ClaudeReopenDuringStart(string directory)
    {
        await using var race = await StartClaude(directory);
        var open = new ChatOpenParams(race.Project, race.Chat);
        var key = new ChatKey(race.Project, race.Chat);
        await race.Call(ChatContract.Open, open).WaitAsync(Bound);
        Require(race.Held.Wait(Bound) && race.Pids().Length == 0, "The first start is parked before its child exists.");
        await race.Call(ChatContract.Close, key).WaitAsync(Bound);
        await race.Call(ChatContract.Open, open).WaitAsync(Bound);
        Require(Reached(() => race.Pids().Length == 1), "The second start has a child.");
        var second = race.Pids()[0];
        race.Release.Set();
        Require(Alive(second), "The reopened chat keeps its child.");
        await race.Call(ChatContract.Close, key).WaitAsync(Bound);
        if (Alive(second)) throw new Proven($"Close returned while the reopened chat's claude process (pid {second}) still ran.");
        await race.Stop();
        if (race.Pids().Length > 1) throw new Proven($"reopening during a parked start started a second claude process (pids {string.Join(", ", race.Pids().Skip(1))}).");
        return "the parked start started nothing and Close stopped the reopened one";
    }

    private sealed class RacePiLink : IPiLink
    {
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Released;
        public bool Alive => !ended.Task.IsCompleted;
        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) { await ended.Task.WaitAsync(cancellationToken); return null; }
        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken) { Written.TrySetResult(); return default; }
        public ValueTask CloseAsync() { Released = true; ended.TrySetResult(); return default; }
        public void Dispose() { Released = true; ended.TrySetResult(); }
    }

    // PiLinks.InTab is the product's own seam for where Pi runs; here it lends links whose arrival the case decides.
    private static async Task<string> PiCloseDuringStart(string directory)
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrive = new TaskCompletionSource<IPiLink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new RacePiLink();
        var previous = PiLinks.InTab;
        PiLinks.InTab = (_, _, _, _, _, _) => { requested.TrySetResult(); return arrive.Task; };
        try
        {
            var session = new PiChatSession(directory, "race", _ => { }, _ => { }, (_, _) => { });
            var spawn = new PiSpawn("pi", directory);
            session.Begin(spawn);
            var starting = session.StartAsync(spawn);
            await requested.Task.WaitAsync(Bound);
            await session.CloseAsync().WaitAsync(Bound);
            var disposing = session.DisposeAsync().AsTask();
            // This Pi ignores the cancellation, so disposal, which awaits what the session started, cannot be over yet.
            var early = disposing.IsCompleted;
            arrive.SetResult(link);
            await disposing.WaitAsync(Bound);
            await starting.WaitAsync(Bound);
            if (early || !link.Released)
                throw new Proven($"the chat was closed and disposed while Pi started; disposal returned before the start ended: {early}; the Pi that arrived was closed: {link.Released} (chat status {session.Header.Status}).");
            return "disposal waited for the late Pi and released it";
        }
        finally { link.Dispose(); PiLinks.InTab = previous; }
    }

    private static async Task<string> PiReopenDuringStart(string directory)
    {
        var links = new ConcurrentQueue<RacePiLink>();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrive = new TaskCompletionSource<IPiLink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RacePiLink();
        var previous = PiLinks.InTab;
        var agent = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(directory, "agent"));
        // The first Pi arrives when the case says; any further one would be there at once.
        PiLinks.InTab = (_, _, _, _, _, _) =>
        {
            var initial = requested.Task.IsCompleted is false;
            var link = initial ? first : new RacePiLink();
            links.Enqueue(link);
            if (!initial) return Task.FromResult<IPiLink>(link);
            requested.TrySetResult();
            return arrive.Task;
        };
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Builtins = [(PiManifest.Manifest, new PiHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        try
        {
            await state.ChangeAsync([HostStateChange.OpenProject(directory)]);
            await runtime.Start();
            await state.ChangeAsync([HostStateChange.PluginSettings("pi", JsonSerializer.Serialize(new { enabled = true }))]);
            await runtime.Schedule();
            async Task Call<P>(PluginMethodSpec method, P parameters) => await runtime.CallAsync(new("pi", method.Name, parameters, "race")).AsTask().WaitAsync(Bound);
            var open = new ChatOpenParams(directory, "race-chat");
            await Call(ChatContract.Open, open);
            await requested.Task.WaitAsync(Bound);
            // A second view of the chat, or a restored tab, opens it again before the first Pi is there.
            await Call(ChatContract.Open, open);
            arrive.SetResult(first);
            // The first Pi is taken up, or released at once when the second open replaced its start.
            Require(Reached(() => first.Written.Task.IsCompleted || first.Released), "The first Pi was taken up or released.");
            // Close disposes the chat, which returns once every start it made has ended.
            await Call(ChatContract.Close, new ChatKey(directory, "race-chat"));
            var left = links.Count(link => !link.Released);
            if (links.Count != 1 || left != 0) throw new Proven($"opening a Pi chat twice while it started ran {links.Count} Pi processes; after Close, {left} of them was neither closed nor disposed.");
            return "one Pi ran and Close released it";
        }
        finally
        {
            arrive.TrySetResult(first);
            foreach (var link in links) link.Dispose();
            await runtime.DisposeAsync().AsTask().WaitAsync(Bound);
            PiLinks.InTab = previous;
            Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", agent);
        }
    }

    // A Pi that asked a question and then reads nothing more: what it says is fed by the case, and every write once it is stuck
    // waits until the write is canceled, as a full pipe or a busy page does.
    private sealed class StuckPiLink : IPiLink
    {
        private readonly System.Threading.Channels.Channel<string> lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public volatile bool Stuck;
        public volatile bool Released;
        public bool Alive => !Released;
        public void Say(string line) => lines.Writer.TryWrite(line);
        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await lines.Reader.WaitToReadAsync(cancellationToken) && lines.Reader.TryRead(out var line) ? line : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            if (Stuck) await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public ValueTask CloseAsync() { Released = true; lines.Writer.TryComplete(); return default; }
        public void Dispose() { Released = true; lines.Writer.TryComplete(); }
    }

    // Closing a chat whose Pi stopped reading cancels Pi's open dialog with a write that never ends by itself.
    private static async Task<string> PiCloseWithStuckWrite(string directory)
    {
        var link = new StuckPiLink();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = PiLinks.InTab;
        PiLinks.InTab = (_, _, _, _, _, _) => Task.FromResult<IPiLink>(link);
        PiChatSession? session = null;
        try
        {
            session = new PiChatSession(directory, "race", push => { if (push is ChatItemPush) asked.TrySetResult(); }, _ => { }, (_, _) => { });
            var spawn = new PiSpawn("pi", directory);
            session.Begin(spawn);
            _ = session.StartAsync(spawn);
            link.Say("""{"type":"extension_ui_request","id":"d1","method":"confirm","title":"Go on?","message":"A question"}""");
            await asked.Task.WaitAsync(Bound);
            link.Stuck = true;
            var closing = session.CloseAsync();
            if (await Task.WhenAny(closing, Task.Delay(Bound)) != closing)
                throw new Proven($"closing a chat whose Pi reads nothing did not return in {Bound.TotalSeconds} s: canceling its open dialog waited for a write that never ends (Pi closed: {link.Released}).");
            await closing;
            Require(link.Released, "Close released the Pi.");
            return "Close canceled the stuck write and released Pi";
        }
        finally
        {
            link.Dispose();
            PiLinks.InTab = previous;
            // A session left hanging by the bad order is not awaited: its disposal would hang the same way.
            if (session is not null) _ = session.DisposeAsync().AsTask();
        }
    }

    // Pi's output ending fails what waits for a reply. A command sent after that has nobody to answer it.
    private static async Task<string> PiRequestAfterExit(string directory)
    {
        var link = new RacePiLink();
        var previous = PiLinks.InTab;
        PiLinks.InTab = (_, _, _, _, _, _) => Task.FromResult<IPiLink>(link);
        try
        {
            await using var session = new PiChatSession(directory, "race", _ => { }, _ => { }, (_, _) => { });
            var spawn = new PiSpawn("pi", directory);
            session.Begin(spawn);
            var starting = session.StartAsync(spawn);
            await link.Written.Task.WaitAsync(Bound);
            link.Dispose();
            // The start waits for Pi's first reply, so it ends only once the end of the output failed that wait.
            await starting.WaitAsync(Bound);
            var late = session.SendAsync("too late", null);
            if (await Task.WhenAny(late, Task.Delay(Bound)) != late)
                throw new Proven($"a prompt sent after Pi's output ended still waited {Bound.TotalSeconds} s for a reply, with the chat at status {session.Header.Status}.");
            Require(late.Exception?.GetBaseException() is InvalidOperationException, "A prompt to an ended Pi fails: " + late.Exception);
            return "a prompt to an ended Pi failed at once";
        }
        finally { PiLinks.InTab = previous; }
    }

    // Runs the first task it is given and keeps every later one until asked, so the check decides when a call's continuations run.
    private sealed class HeldScheduler : TaskScheduler
    {
        private readonly ConcurrentQueue<Task> held = new();
        protected override void QueueTask(Task task) => held.Enqueue(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => held;

        public Task Call(Func<Task> call)
        {
            var calling = new Task<Task>(call);
            calling.Start(this);
            Require(held.TryDequeue(out var first) && TryExecuteTask(first), "The call runs on the held scheduler.");
            return calling.Unwrap();
        }

        public void RunHeld()
        {
            while (held.TryDequeue(out var task)) TryExecuteTask(task);
        }
    }

    // A child that answers the initialize request and nothing else, so a turn stays running and an interrupt unanswered.
    private const string SilentClaude = """
        #!/bin/sh
        while IFS= read -r line; do
          case "$line" in
            *'"subtype":"initialize"'*)
              id=$(printf '%s' "$line" | sed 's/.*"request_id":"\([^"]*\)".*/\1/')
              printf '{"type":"control_response","response":{"subtype":"success","request_id":"%s","response":{}}}\n' "$id" ;;
          esac
        done
        """;

    // What follows an interrupt runs only after the chat was closed, reopened and given a new turn.
    private static async Task<string> ClaudeInterruptAfterRestart(string directory)
    {
        var fake = Path.Combine(directory, "claude");
        File.WriteAllText(fake, SilentClaude.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var environment = new Dictionary<string, string>();
        var session = new ClaudeChatSession(new ChatRecord(directory, "race"), new ChatDeps(
            (_, _) => new ChatLaunch(fake, [], environment, directory), _ => { }, _ => { }, _ => { }, _ => { },
            (_, _) => Task.FromResult<(IReadOnlyDictionary<string, string>, string)>((environment, directory)), _ => []));
        async Task RunTurn()
        {
            session.Begin();
            await session.StartAsync(new ChatSpawn("race", null, false, null), null).WaitAsync(Bound);
            Require(Reached(() => session.Header.Status == ChatStatus.Idle), "The child answers initialize: " + session.Header.Error);
            await session.SendAsync("work", null).WaitAsync(Bound);
            Require(session.Header.Status == ChatStatus.Running, "A sent prompt runs a turn.");
        }
        try
        {
            await RunTurn();
            var held = new HeldScheduler();
            var interrupt = held.Call(session.InterruptAsync);
            await session.CloseAsync().WaitAsync(Bound);
            await RunTurn();
            Require(Reached(() => { held.RunHeld(); return interrupt.IsCompleted; }), "The interrupt call ends once its continuations run.");
            var status = session.Header.Status;
            if (status != ChatStatus.Running) throw new Proven($"the end of an interrupt sent to the closed child put the reopened chat's running turn at status {status}.");
            return "the old interrupt left the new turn running";
        }
        finally { await session.DisposeAsync(); }
    }

    private sealed class RaceTransport(AcpFakeAgent agent) : IAcpTransport
    {
        public volatile bool Released;
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        public string ErrorTail => "";
        public ValueTask DisposeAsync() { Released = true; return agent.DisposeAsync(); }
    }

    private static async Task<string> AcpCloseDuringConnect(string directory)
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrive = new TaskCompletionSource<IAcpTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RaceTransport(new AcpFakeAgent());
        var session = new AcpChatSession(directory, "race", directory, () => { requested.TrySetResult(); return arrive.Task; }, _ => { }, _ => { });
        session.Begin();
        var starting = session.StartAsync(null);
        await requested.Task.WaitAsync(Bound);
        await session.CloseAsync().WaitAsync(Bound);
        var disposing = session.DisposeAsync().AsTask();
        // This agent ignores the cancellation, so disposal, which awaits what the session started, cannot be over yet.
        var early = disposing.IsCompleted;
        arrive.SetResult(transport);
        await disposing.WaitAsync(Bound);
        await starting.WaitAsync(Bound);
        var released = transport.Released;
        if (!released) await transport.DisposeAsync();
        if (early || !released)
            throw new Proven($"the chat was closed while its agent was connecting; disposal returned before the start ended: {early}; the agent that connected was disposed: {released}.");
        return "disposal waited for the late agent and disposed it";
    }
}