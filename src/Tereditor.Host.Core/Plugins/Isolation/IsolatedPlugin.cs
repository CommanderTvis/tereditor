using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;

using RunnerProcess = Tereditor.Plugins.Isolation.ChildProcess;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>
/// How this host runs external plugins: each enabled one, host half and UI half, in a runner process of its own while Developer Mode is on.
/// <see cref="PluginRunnerLocation.Seam"/> is what the shipping hosts use.
/// </summary>
public sealed record PluginIsolation
{
    /// <summary>The plugin runner executable; null when this build has none.</summary>
    public required string? Runner { get; init; }

    /// <summary>Variables added to the runner's environment, which otherwise holds nothing of the host's.</summary>
    public IReadOnlyDictionary<string, string> RunnerEnvironment { get; init; } = new Dictionary<string, string>();

    /// <summary>How long a runner may take to start and load its plugin.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long one of a plugin's methods may take before its caller gets an error; the plugin keeps running.</summary>
    public TimeSpan MethodTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a host half may take to describe itself and activate.</summary>
    public TimeSpan ActivateTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The memory a plugin's process may use (its working set); past it the host stops the process and says why.</summary>
    public long MemoryLimit { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>How long a plugin's UI thread may not answer before the host stops the process and says why.</summary>
    public TimeSpan UnresponsiveLimit { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the host looks at a plugin process's memory and asks its UI thread for an answer.</summary>
    public TimeSpan WatchInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Finds the .NET runtime a framework-dependent runner starts on, passed to it as <c>DOTNET_ROOT</c>; null when the
    /// seam's <see cref="RunnerEnvironment"/> names it already. A runner that carries its runtime never asks. The answer is asked for once, off the UI thread.
    /// </summary>
    public Func<string?>? DotnetRoot { get; init; }

    /// <summary>What a person reads when <see cref="Runner"/> does not exist and they did not name it themselves.</summary>
    public string NoRunner { get; init; } = "This copy of tereditor has no plugin runner, so it cannot run external plugins. Install tereditor again. In a source checkout, run scripts/mise run build.";

    /// <summary>Set to 1, it makes the host write what it tells the system's sandbox to each plugin's log.</summary>
    internal const string TraceVariable = "TEREDITOR_PLUGIN_SANDBOX_TRACE";

    /// <summary>Whether a plugin's log gets the text of its sandbox (<see cref="PluginSandbox.Trace"/>).</summary>
    public bool TraceSandbox { get; init; }

    private Lazy<string?>? root;

    /// <summary>Whether the runner needs an installed .NET runtime: it does unless it carries its own.</summary>
    private bool NeedsRuntime => DotnetRoot is not null && !PluginRunnerLocation.HasRuntime(Runner!);

    /// <summary>The runner's <c>DOTNET_ROOT</c>, found once; null when <see cref="DotnetRoot"/> finds none, and for a runner that carries its runtime.</summary>
    internal string? Runtime() => NeedsRuntime ? (root ??= new(DotnetRoot!)).Value : null;

    /// <summary>Why this seam refuses an external plugin that is otherwise runnable, or null when it runs it.</summary>
    internal string? Refusal(PluginManifest manifest)
    {
        if (Runner is null || !File.Exists(Runner))
            return Runner is not null && Runner == Environment.GetEnvironmentVariable(PluginRunnerLocation.RunnerVariable)
                ? $"{PluginRunnerLocation.RunnerVariable} names {Runner}, which does not exist. Correct the path, or remove the variable to use tereditor's own plugin runner."
                : NoRunner;
        if (NeedsRuntime && Runtime() is null)
            return $"The plugin runner needs the .NET {Environment.Version.Major} runtime, which was not found. Install it, or set DOTNET_ROOT to where it is.";
        // There is no way to run a plugin without a sandbox: a computer that has none runs no external plugin.
        if (PluginSandbox.Unavailable(Runner) is { } unavailable) return unavailable;
        if (manifest.Host is null && manifest.Ui is null) return "This external plugin has neither a host half nor a UI half to run.";
        return null;
    }
}

/// <summary>
/// One activation of an external plugin: its runner process, from spawn to exit, its host half and the UI sessions it
/// serves, one per client context. Disposing it ends every session and the process.
/// </summary>
internal sealed class IsolatedPlugin : IAsyncDisposable
{
    /// <summary>A UI session whose client leaves this many calls unread ends.</summary>
    private const int QueuedCalls = 1024;
    /// <summary>An activation that registers more than this is refused.</summary>
    private const int MostRegistrations = 1024;
    /// <summary>A call's arguments larger than this are refused.</summary>
    private const int PayloadChars = 256 * 1024;

    private readonly ConcurrentDictionary<long, Session> sessions = new();
    private RunnerSession? runner;
    private int lastSurface;
    private int requested;
    private TaskCompletionSource? disposal;

    private IsolatedPlugin(string id, TimeSpan methodTimeout, IReadOnlyList<string> granted, Action<string> log) =>
        (Id, MethodDeadline, Granted, this.log) = (id, methodTimeout, granted, log);

    /// <summary>What the user allowed the plugin (<see cref="PluginPermissions"/>), as its process was started with.</summary>
    public IReadOnlyList<string> Granted { get; }

    private readonly Action<string> log;
    private readonly ConcurrentDictionary<int, bool> refused = new();

    // Every member the plugin's process calls is looked up here, before anything serves it: the process is not to be believed about what
    // it may do. A member this host does not know, or that external plugins do not have, is refused like one that was not granted.
    private void Demand(int member)
    {
        if (PluginAccess.Refusal(IsolatedUIMembers.Permissions, member, Granted) is not { } refusal) return;
        if (refused.TryAdd(member, true)) log("The host refused a call. " + refusal.Message);
        throw refusal;
    }

    private TimeSpan MethodDeadline { get; }

    public string Id { get; }
    public int Pid => runner!.Process.Pid;
    public Task<int?> Exited => runner!.Process.Exited;
    // How long the output of an exited process may take to end: a child it left behind can hold the pipe open.
    private static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(2);

    /// <summary>Why the process ended, once it did and its last output was read: a crash's exception is there.</summary>
    public async Task<string> ExitReasonAsync()
    {
        var code = await Exited.ConfigureAwait(false);
        if (Stopped is null) await Task.WhenAny(runner!.Process.LogEnded, Task.Delay(OutputGrace)).ConfigureAwait(false);
        return Stopped ?? Crashed ?? (code is { } exit ? $"The plugin's process exited with code {exit}." : "The plugin's process ended.");
    }

    /// <summary>Set before the host ends the process, so the exit is not a crash.</summary>
    public bool Requested => Volatile.Read(ref requested) != 0;

    /// <summary>Why the host stopped the process itself (memory, or a UI thread that stopped answering); null until it did.</summary>
    public string? Stopped => Volatile.Read(ref stopped)
        ?? (runner?.Peer.Violation is { } violation ? "The plugin broke the plugin protocol and was stopped: " + violation : null);

    private string? stopped, crashed;

    /// <summary>The unhandled exception the process ended with, as the .NET runtime reported it; null unless it did.</summary>
    public string? Crashed => Volatile.Read(ref crashed) is { } exception ? "The plugin crashed: " + (exception.Length > 300 ? exception[..300] + "…" : exception) : null;

    /// <summary>The process's working set and its UI thread's last answer time, as the watch last saw them, for the checks.</summary>
    public long WorkingSet { get; private set; }

    // Watches the process until it exits: a working set past the limit, or a UI thread that has not answered a ping for
    // the unresponsive limit, stops it with the reason, which the activation's failure then shows.
    private async Task WatchAsync(PluginIsolation seam)
    {
        var answered = Environment.TickCount64;
        var exited = runner!.Process.Exited;
        using var process = System.Diagnostics.Process.GetProcessById(Pid);
        while (!exited.IsCompleted && !Requested)
        {
            await Task.WhenAny(exited, Task.Delay(seam.WatchInterval)).ConfigureAwait(false);
            if (exited.IsCompleted || Requested) return;
            try
            {
                process.Refresh();
                WorkingSet = process.WorkingSet64;
            }
            catch (InvalidOperationException) { return; }
            if (WorkingSet > seam.MemoryLimit)
            {
                Stop($"The plugin used more than {seam.MemoryLimit / (1024 * 1024)} MiB of memory and was stopped.");
                return;
            }
            try
            {
                await runner.Peer.CallAsync(RunnerPlugin.Ping, "", deadline: seam.WatchInterval * 2).ConfigureAwait(false);
                answered = Environment.TickCount64;
            }
            catch (IsoCallException error) when (error.Error == IsoError.DeadlineExceeded) { }
            catch (Exception error) when (error is IsoCallException or IOException or ObjectDisposedException) { return; }
            if (Environment.TickCount64 - answered > seam.UnresponsiveLimit.TotalMilliseconds)
            {
                Stop($"The plugin did not respond for {seam.UnresponsiveLimit.TotalSeconds:0} seconds and was stopped.");
                return;
            }
        }
    }

    private void Stop(string reason)
    {
        Interlocked.CompareExchange(ref stopped, reason, null);
        runner!.Process.Kill();
    }

    /// <summary>Whether the host half activated, so its disposer is to run before the process ends.</summary>
    public bool HostActive { get; set; }

    /// <summary>The host half's publishes, set by the runtime before it activates the host half.</summary>
    public Action<HostPublish>? Published { get; set; }

    /// <summary>What the host half registers after its activation answered, set by the runtime with <see cref="Published"/>.</summary>
    public Action<HostRegistrations>? Registered { get; set; }

    /// <summary>The host half's contract as names.</summary>
    public async Task<HostDescription> DescribeHostAsync(CancellationToken cancellationToken) =>
        RunnerPlugin.DecodeDescription((await runner!.Peer.CallAsync(RunnerPlugin.DescribeHost, "", cancellationToken: cancellationToken).ConfigureAwait(false)).Payload);

    /// <summary>Activates the host half with its settings and answers what it registered.</summary>
    public async Task<HostRegistrations> ActivateHostAsync(string settings, TimeSpan deadline, CancellationToken cancellationToken) =>
        RunnerPlugin.DecodeHostRegistrations((await runner!.Peer.CallAsync(RunnerPlugin.ActivateHost, RunnerPlugin.Encode(new HostActivation(settings)),
            deadline: deadline, cancellationToken: cancellationToken).ConfigureAwait(false)).Payload);

    /// <summary>Runs the host half's disposer, bounded.</summary>
    public async Task DisposeHostAsync(TimeSpan deadline) =>
        await runner!.Peer.CallAsync(RunnerPlugin.DisposeHost, "", deadline: deadline).ConfigureAwait(false);

    /// <summary>Hands the host half its settings namespace after a change.</summary>
    public async Task HostSettingsAsync(string settings) =>
        await runner!.Peer.CallAsync(RunnerPlugin.HostSettings, settings, deadline: MethodDeadline).ConfigureAwait(false);

    /// <summary>Calls one of the host half's methods; its error comes back as the plugin call error it was.</summary>
    public async Task<JsonElement> CallMethodAsync(string method, JsonElement parameters, string clientKey, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await runner!.Peer.CallAsync(RunnerPlugin.CallMethod, RunnerPlugin.Encode(new HostMethodCall(method, parameters.GetRawText(), clientKey)),
                deadline: MethodDeadline, cancellationToken: cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(reply.Payload).RootElement.Clone();
        }
        catch (IsoCallException error)
        {
            throw new PluginCallException(error.Error switch
            {
                IsoError.Unknown => PluginCallError.Unknown,
                IsoError.InvalidParams => PluginCallError.InvalidParams,
                IsoError.Disabled => PluginCallError.Disabled,
                _ => PluginCallError.Failed,
            }, error.Error == IsoError.DeadlineExceeded ? $"{PluginIdentity.MethodName(Id, method)} took longer than {MethodDeadline.TotalSeconds:0} seconds." : error.Message);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            throw new PluginCallException(PluginCallError.Disabled, $"Plugin {Id}'s process ended.");
        }
    }

    /// <summary>Runs one of the host half's tools.</summary>
    public async Task<HostToolReply> RunToolAsync(HostToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await runner!.Peer.CallAsync(RunnerPlugin.RunTool, RunnerPlugin.Encode(call), cancellationToken: cancellationToken).ConfigureAwait(false);
            return RunnerPlugin.DecodeToolReply(reply.Payload);
        }
        catch (Exception error) when (error is IsoCallException or IOException or ObjectDisposedException)
        {
            return new($"{call.Tool} failed: {error.Message}", true);
        }
    }

    /// <summary>
    /// Starts the runner for <paramref name="manifest"/> in its sandbox and waits until it has loaded the plugin, or throws with why.
    /// <paramref name="granted"/> is what the user allowed, and <paramref name="projects"/> the folders a permission for projects covers.
    /// </summary>
    public static async Task<IsolatedPlugin> StartAsync(PluginIsolation seam, PluginManifest manifest, string directory, string stateDirectory,
        IReadOnlyList<string> granted, IReadOnlyList<string> projects, Action<string> log, CancellationToken cancellationToken)
    {
        var plugin = new IsolatedPlugin(manifest.Id, seam.MethodTimeout, granted, log);
        var home = Path.Combine(stateDirectory, "plugin-state", manifest.Id, "files");
        var temp = Path.Combine(stateDirectory, "plugin-state", manifest.Id, "temp");
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(temp);
        var environment = RunnerProcess.RunnerEnvironment(home, temp);
        foreach (var (name, value) in seam.RunnerEnvironment) environment[name] = value;
        if (seam.Runtime() is { } dotnet) environment["DOTNET_ROOT"] = dotnet;
        var storage = Path.Combine(stateDirectory, "plugin-state", manifest.Id);
        var sandbox = PluginAccess.Sandbox(seam.Runner!, environment.GetValueOrDefault("DOTNET_ROOT"), environment.GetValueOrDefault("PATH"), directory, stateDirectory, storage, granted, projects, log);
        if (seam.TraceSandbox)
        {
            var trace = log;
            sandbox = sandbox with { Trace = line => trace("[sandbox] " + line) };
        }
        // Where the user keeps programs is the business of a plugin that may start them.
        if (!sandbox.Programs) environment.Remove("PATH");
        string? unconfined = null;
        var output = log;
        // The .NET runtime writes an unhandled exception to standard error before the process ends: its first line is the crash's reason.
        log = line =>
        {
            if (line.StartsWith("Unhandled exception. ", StringComparison.Ordinal)) Interlocked.CompareExchange(ref plugin.crashed, line["Unhandled exception. ".Length..].Trim(), null);
            if (PluginSandbox.Failure(line) is { } failure) Interlocked.CompareExchange(ref unconfined, failure, null);
            output(line);
        };
        var start = new ChildProcessStart { Program = seam.Runner!, Arguments = [RunnerPlugin.Mode], Environment = environment, WorkingDirectory = home, Log = log, Sandbox = sandbox };
        var options = new IsolationPeerOptions
        {
            Calls = (call, token) => call.TargetObject is Session session
                ? session.CallAsync(call, token)
                : throw new IsoCallException(IsoError.Unknown, "The host serves nothing there."),
            OneWays = call =>
            {
                if (call.TargetObject is Session session) session.OneWay(call);
                else if (call.Target == 0 && call.Member == RunnerPlugin.Publish) plugin.Published?.Invoke(RunnerPlugin.DecodePublish(call.Payload));
                else if (call.Target == 0 && call.Member == RunnerPlugin.Register) plugin.Registered?.Invoke(RunnerPlugin.DecodeHostRegistrations(call.Payload));
            },
            Log = log,
        };
        var init = new RunnerInit(manifest.Id, directory, home, temp, manifest.Ui ?? "", manifest.Assets ?? "", manifest.Host ?? "", storage, granted);
        try { plugin.runner = await RunnerSession.StartAsync(start, options, init, seam.StartTimeout, cancellationToken).ConfigureAwait(false); }
        catch (IOException) when (Volatile.Read(ref unconfined) is not null)
        {
            // Nothing of the plugin ran. There is no second try without the sandbox.
            throw new InvalidOperationException("tereditor could not sandbox the plugin, so it did not start: " + unconfined);
        }
        if (plugin.runner.Hello.ApiTableHash.Split('.')[0] != PluginHostContextMembers.Hash)
        {
            await plugin.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("The plugin runner was built against another plugin API.");
        }
        if (plugin.runner.Ready.Error is { Length: > 0 } error)
        {
            await plugin.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException(error);
        }
        _ = Task.Run(() => plugin.WatchAsync(seam), CancellationToken.None);
        _ = plugin.runner.Peer.Completion.ContinueWith(_ => plugin.EndSessions(new IOException("The plugin's process ended.")), TaskScheduler.Default);
        return plugin;
    }

    /// <summary>Activates the UI half on a new context for a client, with <paramref name="settings"/> (the namespace without <c>enabled</c>) mirrored first.</summary>
    /// <summary>
    /// Activates the UI half on a new context for a client, with <paramref name="settings"/> mirrored first. With
    /// <paramref name="sharedFrames"/> (a client in this process) the runner may send frames through shared memory.
    /// </summary>
    public async Task<IIsolatedUISession> OpenAsync(string settings, string clientKey, CancellationToken cancellationToken, bool sharedFrames = false)
    {
        var peer = runner!.Peer;
        var session = new Session(this) { SharedFrames = sharedFrames };
        var context = peer.Handles.Mint(session);
        session.Context = context;
        session.Relay = new UiSessionRelay(peer, context, () => Interlocked.Increment(ref lastSurface));
        sessions[context] = session;
        try
        {
            var reply = await peer.CallAsync(RunnerPlugin.ActivateUI, RunnerPlugin.Encode(new UIActivation(context, settings, clientKey)), cancellationToken: cancellationToken).ConfigureAwait(false);
            session.Registrations = RunnerPlugin.DecodeRegistrations(reply.Payload);
            if (session.Registrations.Count > MostRegistrations || session.Registrations.Any(registration => registration.Payload.Length > PayloadChars))
                throw new IsoCallException(IsoError.InvalidParams, "The plugin registered more than a client takes.");
            foreach (var registration in session.Registrations) Demand(registration.Member);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A surface of any client's session, by the number the host gave it.</summary>
    internal UiSessionRelay.RelaySurface? Surface(int number) =>
        sessions.Values.Select(session => session.Relay.Find(number)).FirstOrDefault(surface => surface is not null);

    private void EndSessions(Exception reason)
    {
        foreach (var session in sessions.Values) session.End(reason);
    }

    // Shutdown and an activation's release can both end the process: the first call starts it, and every call gets the same task.
    public ValueTask DisposeAsync()
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref disposal, mine, null) is { } started) return new(started.Task);
        Volatile.Write(ref requested, 1);
        _ = FinishAsync(mine);
        return new(mine.Task);
    }

    private async Task FinishAsync(TaskCompletionSource done)
    {
        try
        {
            await EndAsync().ConfigureAwait(false);
            done.SetResult();
        }
        catch (Exception error) { done.SetException(error); }
    }

    private async Task EndAsync()
    {
        EndSessions(new IOException("The plugin was turned off."));
        if (runner is not null) await runner.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The namespace a client's context starts with: the stored settings without <c>enabled</c>.</summary>
    public static string Settings(JsonElement? stored)
    {
        var settings = stored is { ValueKind: JsonValueKind.Object } value ? JsonObject.Create(value.Clone())! : [];
        settings.Remove("enabled");
        return settings.ToJsonString();
    }

    /// <summary>One client context: the handle the runner calls on, and the queue its calls wait in for the client.</summary>
    private sealed class Session(IsolatedPlugin plugin) : IIsolatedUISession
    {
        private readonly Channel<IsoUICall> calls = System.Threading.Channels.Channel.CreateUnbounded<IsoUICall>();
        private int disposed;

        public long Context { get; set; }
        public UiSessionRelay Relay { get; set; } = null!;
        public IPluginSurfaceService Surfaces => Relay;
        public string ApiTableHash => plugin.runner!.Hello.ApiTableHash;
        public IReadOnlyList<UIRegistration> Registrations { get; set; } = [];
        public ChannelReader<IsoUICall> Calls => calls.Reader;

        /// <summary>Whether this client is in the host's process, so frames may come through shared memory.</summary>
        public bool SharedFrames { get; init; }

        public async ValueTask<IsoResult> CallAsync(IsoCall call, CancellationToken cancellationToken)
        {
            // A shared frame buffer is the host's to make; a client in another process gets tiles.
            if (call.Member == SurfaceProtocol.Buffer)
                return SharedFrames ? Relay.Buffer(call.Payload) : throw new IsoCallException(IsoError.Unknown, "This client takes frames as tiles.");
            plugin.Demand(call.Member);
            var queued = Queue(call, answered: true);
            using var cancelled = cancellationToken.Register(queued.Abandon);
            return IsoResult.Of(await queued.Reply.ConfigureAwait(false));
        }

        public void OneWay(IsoCall call)
        {
            try
            {
                if (call.Member == SurfaceProtocol.Frame) Relay.Frame(call.Payload, call.Bytes);
                else if (call.Member == SurfaceProtocol.FocusLeave) Relay.FocusLeave(call.Payload);
                else if (call.Member == SurfaceProtocol.Popup) Relay.Popup(call.Payload);
                else if (call.Member == SurfaceProtocol.Cursor) Relay.Cursor(call.Payload);
                else if (call.Member == SurfaceProtocol.Ime) Relay.Ime(call.Payload);
                else if (call.Member == SurfaceProtocol.Automation) Relay.Automation(call.Payload);
                else if (call.Member == SurfaceProtocol.Clipboard) Relay.Clipboard(call.Payload);
                else if (call.Member == SurfaceProtocol.Drag) Relay.Drag(call.Payload);
                else
                {
                    plugin.Demand(call.Member);
                    Queue(call, answered: false);
                }
            }
            catch (IsoCallException) { }
        }

        private IsoUICall Queue(IsoCall call, bool answered)
        {
            if (call.Payload.Length > PayloadChars) throw new IsoCallException(IsoError.InvalidParams, "The arguments are larger than a client takes.");
            if (calls.Reader.Count >= QueuedCalls)
            {
                End(new IOException("The plugin sent more than its client could take."));
                throw new IsoCallException(IsoError.Failed, "The client is not keeping up.");
            }
            var queued = new IsoUICall(call.Member, call.Payload, answered);
            if (!calls.Writer.TryWrite(queued)) throw new IsoCallException(IsoError.Disabled, "The client's session has ended.");
            return queued;
        }

        public async ValueTask<string> CallAsync(int member, long handle, string payload, CancellationToken cancellationToken = default) =>
            (await plugin.runner!.Peer.CallAsync(member, payload, handle, cancellationToken: cancellationToken).ConfigureAwait(false)).Payload;

        public void OneWay(int member, long handle, string payload) => plugin.runner!.Peer.OneWay(member, payload, handle);

        public async ValueTask MirrorAsync(int member, string arguments, string json, CancellationToken cancellationToken = default) =>
            await plugin.runner!.Peer.CallAsync(RunnerPlugin.Mirror, RunnerPlugin.Encode(new UIMirror(Context, member, arguments, json)), cancellationToken: cancellationToken).ConfigureAwait(false);

        public void End(Exception? reason)
        {
            Relay.End(reason);
            if (!calls.Writer.TryComplete(reason)) return;
            while (calls.Reader.TryRead(out var left)) left.Abandon();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            End(null);
            if (!plugin.sessions.TryRemove(Context, out _)) return;
            var peer = plugin.runner!.Peer;
            try { await peer.CallAsync(RunnerPlugin.DisposeUI, Context.ToString(System.Globalization.CultureInfo.InvariantCulture)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception error) when (error is IsoCallException or IOException or TimeoutException or OperationCanceledException or ObjectDisposedException) { }
            peer.Handles.Release(Context);
        }
    }
}