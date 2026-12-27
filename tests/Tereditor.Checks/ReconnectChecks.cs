using System.Diagnostics;
using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;

namespace Tereditor.Checks;

/// <summary>Named host failures and reconnect behaviour, through the embedded host and a real WebSocket RPC host.</summary>
internal static class ReconnectChecks
{
    private const string Token = "reconnect-checks";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    internal static async Task Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "reconnect-git"));
        await NamedErrors(Path.Combine(root, "named-errors"));
        ReplayableNamesMatchHost();
        await ReplayedMutations();
        await ReplayCache();
        await ReplayedSave(Path.Combine(root, "replayed-save"));
        await TimeoutOverride();
        await StopDrain();
        await Terminate(Path.Combine(root, "terminate"));
    }

    /// <summary>
    /// The standalone host ends on SIGTERM while a client watches it, and its log has no web server lines. A server inside another
    /// process leaves that process's signals alone, or the app would swallow SIGTERM.
    /// </summary>
    private static async Task Terminate(string root)
    {
        Directory.CreateDirectory(root);
        var state = new HostStateStore(Path.Combine(root, "embedded"));
        await using (var plugins = new Tereditor.Host.Core.Plugins.PluginRuntime(new() { StateDirectory = Path.Combine(root, "embedded"), State = state, Builtins = [], Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]) }))
        await using (var embedded = RemoteServer.CreateListener(root, IPAddress.Loopback, 0, Token, state, null, plugins))
            Require(embedded.Services.GetRequiredService<IHostLifetime>() is not Microsoft.Extensions.Hosting.Internal.ConsoleLifetime, "An embedded listener takes the process's SIGTERM.");
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP host SIGTERM: Windows has no signals"); return; }
        var program = Path.Combine(AppContext.BaseDirectory, "Tereditor.Host.Remote.dll");
        if (!File.Exists(program)) { Console.WriteLine("SKIP host SIGTERM: a packaged run has no host assembly"); return; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var reserved = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var port = ((IPEndPoint)reserved.LocalEndpoint).Port;
        reserved.Stop();
        var start = new ProcessStartInfo(Environment.ProcessPath is { } running && Path.GetFileNameWithoutExtension(running) == "dotnet" ? running : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", [program])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            Environment = { ["TEREDITOR_ROOT"] = root, ["TEREDITOR_STATE_DIR"] = Path.Combine(root, "state"), ["TEREDITOR_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["TEREDITOR_TOKEN"] = Token }
        };
        using var host = Process.Start(start)!;
        try
        {
            var lines = new List<string>();
            while (lines.LastOrDefault()?.StartsWith("In the browser", StringComparison.Ordinal) != true)
                lines.Add(await host.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("The host ended early: " + string.Join('\n', lines)));
            using var channel = new RpcChannel(new Uri($"http://127.0.0.1:{port}"));
            var watch = channel.CreateService<IStateRpc>().WatchAsync(new(), new(new CallOptions(new Metadata { { "authorization", "Bearer " + Token } }, null, timeout.Token))).GetAsyncEnumerator(timeout.Token);
            Require(await watch.MoveNextAsync(), "The host answers a client.");
            async Task End() { while (await watch.MoveNextAsync()) { } }
            var open = End();
            using (var kill = Process.Start("kill", ["-TERM", host.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])!) await kill.WaitForExitAsync(timeout.Token);
            await host.WaitForExitAsync(timeout.Token);
            Require(host.ExitCode == 0, $"SIGTERM must end the host with 0, got {host.ExitCode}.");
            var ended = await Status(() => open);
            Require(ended is StatusCode.Unavailable or StatusCode.Cancelled, $"The client's stream ends with the host, got {ended}.");
            await watch.DisposeAsync();
            lines.AddRange((await host.StandardOutput.ReadToEndAsync(timeout.Token)).Split('\n'));
            Require(!lines.Any(line => line.StartsWith("info:", StringComparison.Ordinal)), "The host prints web server lines: " + string.Join('\n', lines));
        }
        finally { if (!host.HasExited) host.Kill(true); }
        Console.WriteLine("PASS the standalone host prints only its own lines and ends on SIGTERM with a client connected");
    }

    /// <summary>
    /// The client sends replay metadata exactly for the methods the host runs through its replay cache: one the host dedups but the client
    /// leaves out fails on a dropped connection instead of being sent again, and one the client replays but the host does not would run twice.
    /// </summary>
    private static void ReplayableNamesMatchHost()
    {
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP replayable names: no source checkout"); return; }
        var remote = Path.Combine(checkout, "src", "Tereditor.Host.Remote");
        var wrapped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "ProjectRpc.cs", "StateRpc.cs" })
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(remote, file)),
                @"ValueTask<\w+> (\w+)Async\(\w+ request, CallContext context = default\)\s*=>\s*(Replayed\(context|replay\.RunAsync\(context)"))
                wrapped.Add(match.Groups[1].Value);
        var methods = typeof(IProjectRpc).GetMethods().Concat(typeof(IStateRpc).GetMethods()).Select(method => method.Name.Replace("Async", "", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        Require(wrapped.Count >= 10, $"The host's replayed methods were not found ({string.Join(", ", wrapped)}); update ReplayableNamesMatchHost.");
        var replayable = methods.Where(ReplayHeaders.IsReplayable).ToHashSet(StringComparer.Ordinal);
        Require(replayable.SetEquals(wrapped),
            $"ReplayHeaders.IsReplayable and the host's replay cache disagree. Only the host: {string.Join(", ", wrapped.Except(replayable))}. Only the client: {string.Join(", ", replayable.Except(wrapped))}.");
        Console.WriteLine($"PASS replayable names: {wrapped.Count} methods replayed on both sides");
    }

    /// <summary>
    /// A reply the stop itself caused still reaches its client: the handler returns only after the listener began
    /// stopping (the bad order, forced). Streams and stuck calls cannot hold the stop open, and new calls are refused.
    /// </summary>
    private static async Task StopDrain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // Registered before any connection, so it runs after every connection's own stopping callback.
        async Task<(WebApplication App, Task Stopped)> Start(StoppingState state, TimeSpan drain)
        {
            var app = await Serve(state, drain: drain);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
            state.Stop = () =>
            {
                // Known before the stop starts: the stop's own callbacks may run before Task.Run returns.
                var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                state.Stopping = stopping.Task;
                _ = Task.Run(async () =>
                {
                    try { await app.StopAsync(); stopping.TrySetResult(); }
                    catch (Exception error) { stopping.TrySetException(error); }
                });
                return stopped.Task;
            };
            return (app, stopped.Task);
        }
        CallContext Plain() => new(new CallOptions(new Metadata { { "authorization", "Bearer " + Token } }, null, timeout.Token));
        var change = new StateChangeRequest { Changes = [new() { Kind = "label", Key = "drain", Value = "{}" }] };

        // The reply survives, the open stream does not hold the stop (the drain bound is unlimited here), and a call
        // opened after the stop began is refused.
        var state = new StoppingState();
        var (app, stopped) = await Start(state, Timeout.InfiniteTimeSpan);
        await using (app)
        using (var channel = new Tereditor.Host.Client.RpcChannel(new Uri(Address(app))))
        {
            var rpc = channel.CreateService<IStateRpc>();
            var watch = rpc.WatchAsync(new(), Plain()).GetAsyncEnumerator(timeout.Token);
            Task<bool>? watching = null;
            try
            {
                Require(await watch.MoveNextAsync(), "The watch stream opens.");
                watching = watch.MoveNextAsync().AsTask();
                var reply = rpc.ChangeAsync(change, Plain()).AsTask();
                await stopped.WaitAsync(timeout.Token);
                try { await rpc.GetStateAsync(new(), Plain()); throw new InvalidOperationException("A call opened while the listener stops was served."); }
                catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable && error.Status.Detail == "The host is stopping.") { }
                state.Release.TrySetResult();
                await reply.WaitAsync(timeout.Token);
                await state.Stopping!.WaitAsync(timeout.Token);
                Require(await Status(async () => await watching) == StatusCode.Unavailable, "A stream ends with the connection, not with a clean reply.");
            }
            // Disposing during a pending read would throw and hide the failure that left it pending.
            finally { if (watching is null || watching.IsCompleted) await watch.DisposeAsync(); }
        }
        state.Streams.TrySetResult();

        // A stuck call is cut off once the drain bound passes.
        var stuck = new StoppingState();
        (app, stopped) = await Start(stuck, TimeSpan.FromMilliseconds(100));
        await using (app)
        using (var channel = new Tereditor.Host.Client.RpcChannel(new Uri(Address(app))))
        {
            var failure = Status(async () => await channel.CreateService<IStateRpc>().ChangeAsync(change, Plain()));
            await stopped.WaitAsync(timeout.Token);
            await stuck.Stopping!.WaitAsync(timeout.Token);
            Require(await failure.WaitAsync(timeout.Token) == StatusCode.Unavailable, "A call still running when the drain bound passes ends with the connection.");
        }
        stuck.Release.TrySetResult();

        // A replayable mutation that the stop itself cancels still ends with the connection, as before, so its client
        // retries it instead of reporting it canceled.
        var canceled = new StoppingState { CancelOnStop = true };
        (app, stopped) = await Start(canceled, Timeout.InfiniteTimeSpan);
        await using (app)
        using (var channel = new Tereditor.Host.Client.RpcChannel(new Uri(Address(app))))
        {
            var status = await Status(async () => await channel.CreateService<IStateRpc>().ChangeAsync(change, Call("drain-client", "1")));
            await canceled.Stopping!.WaitAsync(timeout.Token);
            Require(status == StatusCode.Unavailable, $"A mutation the stop canceled ends with the connection, not as {status}.");
        }
        Console.WriteLine("PASS a stopping listener delivers in-flight replies, bounded, without waiting for streams");
    }

    /// <summary>A state service whose change starts the listener's stop and answers only after it began.</summary>
    private sealed class StoppingState : IHostStateService
    {
        internal Func<Task> Stop { get; set; } = () => Task.CompletedTask;
        internal Task? Stopping { get; set; }
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Streams { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool CancelOnStop { get; init; }
        public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => new(new HostHandshake(HostProtocol.Current, ""));
        public ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default) => new(new HostState());
        public async ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default)
        {
            await Stop();
            // The replay cache runs a mutation on the host's stopping token, which is canceled by now.
            if (CancelOnStop) cancellationToken.ThrowIfCancellationRequested();
            // Ignores the call's token: like a real change, the work is done and only the reply is left.
            await Release.Task;
            return new HostState();
        }
        public async IAsyncEnumerable<HostState> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new();
            // Ignores stopping on purpose: a long-lived call that would hold the stop open if the drain waited for it.
            await Streams.Task;
        }
        public async IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Streams.Task;
            yield break;
        }
    }

    /// <summary>A caller's timeout replaces the adapter's deadline for the calls it wraps, and only for those.</summary>
    private static async Task TimeoutOverride()
    {
        var wait = TimeSpan.Zero;
        var sent = 0.0;
        var host = new FakeState(HostProtocol.Current, (_, _) => new(new HostState()), () => Task.Delay(wait));
        await using var server = await Serve(host, inspect: context => sent = (context.Options.Deadline!.Value - DateTime.UtcNow).TotalSeconds);
        using var remote = new RemoteStateAdapter(new Uri(Address(server)), Token);
        await remote.GetStateAsync();
        Require(sent is > 50 and <= 60, $"A state call waits a minute by default, not {sent} s.");
        using (HostRequest.WithTimeout(TimeSpan.FromMinutes(10)))
        {
            await remote.GetStateAsync();
            Require(sent is > 590 and <= 600, $"A raised timeout must reach the call, not {sent} s.");
            await remote.ChangeAsync([HostStateChange.Label("slow", "{}")]);
            Require(sent is > 590 and <= 600, $"A raised timeout must reach a mutation, not {sent} s.");
            using (HostRequest.WithTimeout(TimeSpan.FromSeconds(2)))
            {
                await Task.Run(async () => await remote.GetStateAsync());
                Require(sent <= 2, $"The innermost timeout applies, also on another thread of the same flow, not {sent} s.");
            }
            await remote.GetStateAsync();
            Require(sent > 590, "Leaving a scope restores the enclosing timeout.");
        }
        await remote.GetStateAsync();
        Require(sent is > 50 and <= 60, "Leaving the last scope restores the adapter's deadline.");
        wait = TimeSpan.FromSeconds(2);
        using (HostRequest.WithTimeout(TimeSpan.FromMilliseconds(300)))
            Require(await Status(async () => await remote.GetStateAsync()) == StatusCode.DeadlineExceeded, "The overriding timeout is the one that expires.");
        Console.WriteLine("PASS a per-request timeout replaces the adapter deadline within its scope");
    }

    private static async Task Wait(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 20)
        {
            Require(waited < 20_000, "Timed out waiting for a host or client transition.");
            await Task.Delay(20);
        }
    }

    private static int Port(WebApplication app) => new Uri(Address(app)).Port;

    /// <summary>A mutation whose connection dies in flight is sent again under its id and answered with the first run's outcome.</summary>
    private static async Task ReplayedMutations()
    {
        var runs = 0;
        var cancelled = false;
        TaskCompletionSource gate = new();
        var host = new FakeState(HostProtocol.RequestReplay, async (changes, token) =>
        {
            var run = Interlocked.Increment(ref runs);
            await gate.Task;
            cancelled |= token.IsCancellationRequested;
            if (changes[0].Key == "refuse") throw new InvalidOperationException("refused once");
            return new() { Revision = run };
        });
        await using var server = await Serve(host);
        using var proxy = new CutProxy(Port(server));
        var connection = new HostConnection();
        using var remote = new RemoteStateAdapter(proxy.Endpoint, Token, connection);
        await remote.GetHandshakeAsync();
        Require(connection.HostVersion == HostProtocol.RequestReplay, "The connection learns the host's version from the handshake.");

        async Task<string> Lost(string key)
        {
            var before = runs;
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = Failure(async () => Require((await remote.ChangeAsync([HostStateChange.Label(key, "{}")])).Revision == before + 1, "A replay must return the first run's reply."));
            await Wait(() => runs == before + 1);
            proxy.Cut();
            gate.SetResult();
            await Task.Delay(400);
            Require(!call.IsCompleted, "A mutation lost with its connection stays pending while the host is unreachable.");
            proxy.Allow();
            var outcome = await call;
            Require(runs == before + 1, $"The host ran a replayed mutation {runs - before} times.");
            return outcome;
        }

        Require(await Lost("kept") == "ok", "An accepted mutation must not report a failure after its reply was lost.");
        Require(await Lost("refuse") == "unnamed failure", "A refused mutation replays its refusal instead of running again.");
        Require(!cancelled && proxy.Accepted >= 3, "The host finishes a mutation whose connection dropped.");

        // An older host has no deduplication, so a lost mutation is not sent again and fails to the caller as before.
        connection.HostVersion = HostProtocol.RequestReplay - 1;
        var ran = runs;
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = Failure(async () => await remote.ChangeAsync([HostStateChange.Label("old", "{}")]));
        await Wait(() => runs == ran + 1);
        proxy.Cut();
        Require(await failing == "unnamed failure", "Without host deduplication a lost mutation fails to its caller.");
        gate.SetResult(); proxy.Allow();
        await Task.Delay(700);
        Require(runs == ran + 1, "Nothing is replayed against a host that predates request replay.");
        Require(HostProtocol.Current >= HostProtocol.RequestReplay == new HostHandshake(HostProtocol.Current, "").Supports(HostProtocol.RequestReplay),
            "Replay is gated on the host's reported version.");
        Console.WriteLine("PASS a mutation lost with its connection is replayed under its request id and runs once");
    }

    private static CallContext Call(string client, string request, string? resume = null)
    {
        var headers = new Metadata { { "authorization", "Bearer " + Token }, { ReplayHeaders.Client, client }, { ReplayHeaders.Request, request } };
        if (resume is not null) headers.Add(ReplayHeaders.Resume, resume);
        return new(new CallOptions(headers, DateTime.UtcNow.AddSeconds(20)));
    }

    private static StateChangeRequest Labelled(string name) => new() { Changes = [new() { Kind = "workspace-label", Key = name, Value = "{}" }] };

    private static async Task<StatusCode?> Status(Func<Task> action)
    {
        try { await action(); return null; }
        catch (RpcException error) { return error.StatusCode; }
        // A named failure reaches the client as its typed exception, which the transport sent as a failed precondition.
        catch (HostException) { return StatusCode.FailedPrecondition; }
    }

    /// <summary>The host's side of the bargain, driven with explicit request ids.</summary>
    private static async Task ReplayCache()
    {
        var runs = 0;
        TaskCompletionSource gate = new();
        gate.SetResult();
        var host = new FakeState(HostProtocol.RequestReplay, async (_, _) => { var run = Interlocked.Increment(ref runs); await gate.Task; return new() { Revision = run }; });
        await using var server = await Serve(host, maxRequests: 2);
        using var channel = RpcChannel.ForAddress(Address(server));
        var rpc = channel.CreateService<IStateRpc>();
        Require((await rpc.ChangeAsync(Labelled("a"), Call("one", "1", "1"))).Revision == 1 && (await rpc.ChangeAsync(Labelled("a"), Call("one", "1", "1"))).Revision == 1 && runs == 1,
            "A reply stays replayable until its client stops naming the request.");
        Require(await Status(async () => await rpc.ChangeAsync(Labelled("b"), Call("one", "1", "1"))) == StatusCode.InvalidArgument && runs == 1,
            "A request id reused with another payload is refused.");
        Require((await rpc.ChangeAsync(Labelled("a"), Call("two", "1", "1"))).Revision == 2, "Request ids are scoped to their client.");
        Require((await rpc.ChangeAsync(Labelled("b"), Call("one", "2", "2"))).Revision == 3, "A second request runs.");
        Require((await rpc.ChangeAsync(Labelled("a"), Call("one", "1", "1,2"))).Revision == 4,
            "A result its client no longer names as unresolved is released, so the id runs afresh.");
        Require((await rpc.ChangeAsync(Labelled("c"), new CallContext(new CallOptions(new Metadata { { "authorization", "Bearer " + Token } }, deadline: DateTime.UtcNow.AddSeconds(20))))).Revision == 5 &&
            (await rpc.ChangeAsync(Labelled("c"), new CallContext(new CallOptions(new Metadata { { "authorization", "Bearer " + Token } }, deadline: DateTime.UtcNow.AddSeconds(20))))).Revision == 6,
            "A call without replay metadata runs every time, as from an older client.");

        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rpc.ChangeAsync(Labelled("d"), Call("full", "1", "1")).AsTask();
        var second = rpc.ChangeAsync(Labelled("e"), Call("full", "2", "1,2")).AsTask();
        await Wait(() => runs == 8);
        Require(await Status(async () => await rpc.ChangeAsync(Labelled("f"), Call("full", "3", "1,2,3"))) == StatusCode.ResourceExhausted && runs == 8,
            "A client holding its limit of unresolved requests is refused another.");
        gate.SetResult();
        await Task.WhenAll(first, second);

        await using var small = await Serve(host, maxWeight: 1);
        using var smallChannel = RpcChannel.ForAddress(Address(small));
        var tight = smallChannel.CreateService<IStateRpc>();
        await tight.ChangeAsync(Labelled("g"), Call("one", "1", "1"));
        var before = runs;
        Require(await Status(async () => await tight.ChangeAsync(Labelled("g"), Call("one", "1", "1"))) == StatusCode.FailedPrecondition && runs == before,
            "A reply beyond the retention budget is not kept, and its request still never runs twice.");
        Console.WriteLine("PASS the host deduplicates requests per client and releases results on resume");
    }

    /// <summary>The real host: a save sent twice under one id succeeds twice, where a second run would report a conflict.</summary>
    private static async Task ReplayedSave(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "note.txt");
        await File.WriteAllTextAsync(file, "before");
        await using var server = RemoteServer.Create(directory, IPAddress.Loopback, 0, Token);
        await server.StartAsync();
        using var channel = RpcChannel.ForAddress(Address(server));
        var rpc = channel.CreateService<IProjectRpc>();
        static CallContext Authorized(CallContext call)
        {
            return call;
        }
        var save = new SaveFileRequest { WorkspaceRoot = Path.GetFullPath(directory), Path = "note.txt", OriginalText = "before", Text = "after" };
        await rpc.SaveFileAsync(save, Authorized(Call("editor", "1", "1")));
        await rpc.SaveFileAsync(save, Authorized(Call("editor", "1", "1")));
        Require(await File.ReadAllTextAsync(file) == "after", "The save applied.");
        Require(await Status(async () => await rpc.SaveFileAsync(save, Authorized(Call("editor", "2", "2")))) == StatusCode.FailedPrecondition,
            "The same save under a new id is a second save and meets the conflict check.");
        await server.StopAsync();
        Console.WriteLine("PASS a replayed save answers with its first outcome through the real host");
    }

    private static async Task<string> Failure(Func<Task> action)
    {
        try { await action(); return "ok"; }
        catch (HostException error) { return error.Code + ": " + error.Message; }
        catch (Exception error) { return "unnamed " + (error is RpcException or IOException or ArgumentException ? "failure" : error.GetType().Name); }
    }

    private static async Task NamedErrors(string directory)
    {
        var repo = IsolatedGit.Repository(Path.Combine(directory, "repo"));
        var gone = new string('0', 40);
        var local = new LocalProjectAdapter(new ProjectServices(repo));
        await using var server = RemoteServer.Create(repo, IPAddress.Loopback, 0, Token);
        await server.StartAsync();
        using var remote = new RemoteProjectAdapter(new Uri(Address(server)), Token);
        await remote.OpenProjectAsync(repo);
        var logs = new List<string[]>();
        foreach (var host in new IProjectServices[] { local, remote })
            logs.Add(
            [
                await Failure(async () => await host.GetGitAsync(gone, scope: "commit")),
                await Failure(async () => await host.GetDiffAsync("README.md", "commit", gone)),
                await Failure(async () => await host.GetDiffSidesAsync("README.md", "commit", gone)),
                await Failure(async () => await host.ReadContentBytesAsync("README.md", gone)),
                await Failure(async () => await host.GetGitAsync("--all", scope: "commit")),
                await Failure(async () => await host.ReadFileAsync("missing.txt")),
                await Failure(async () => await host.GetGitAsync()),
                await Failure(async () => await host.SaveFileAsync(new(repo, "README.md", "not what is on disk\n", "edited\n")))
            ]);
        Require(logs[0].SequenceEqual(logs[1]), "Local and remote hosts name failures differently:\n" + string.Join('\n', logs[0].Zip(logs[1])));
        Require(logs[0][..4].All(line => line == $"{HostErrorCode.UnknownCommit}: Unknown commit: {gone}"), "A vanished commit is named on every read that resolves it: " + string.Join(" | ", logs[0]));
        Require(logs[0][4] == "unnamed failure" && logs[0][5] == "unnamed failure" && logs[0][6] == "ok", "Only named failures carry a code: " + string.Join(" | ", logs[0]));
        Require(logs[0][7].StartsWith($"{HostErrorCode.FileChangedOnDisk}: The file changed on disk.", StringComparison.Ordinal),
            "A save over a changed file is a named failure on local and remote hosts: " + logs[0][7]);
        await server.StopAsync();

        // No operation refuses with these two yet; a host that does must reach the client with the code intact.
        foreach (var code in new[] { HostErrorCode.NotGit, HostErrorCode.AlreadyOpen })
        {
            ValueTask<HostState> Refuse(IReadOnlyList<HostStateChange> changes, CancellationToken token) => throw new HostException(code, "refused " + changes[0].Key);
            await using var refusing = await Serve(new FakeState(HostProtocol.Current, Refuse));
            using var state = new RemoteStateAdapter(new Uri(Address(refusing)), Token);
            Require(await Failure(async () => await state.ChangeAsync([HostStateChange.OpenProject(repo)])) == $"{code}: refused {repo}",
                $"{code} must survive the state service's transport.");
            Require(await Failure(async () => await new LocalStateAdapter(new FakeState(HostProtocol.Current, Refuse)).ChangeAsync([HostStateChange.OpenProject(repo)])) == $"{code}: refused {repo}",
                $"{code} must pass through the local adapter.");
        }
        Console.WriteLine("PASS named host failures reach local and remote clients as the same typed exception");
    }

    /// <summary>A WebSocket RPC host serving only shared state from <paramref name="state"/>.</summary>
    private static async Task<WebApplication> Serve(IHostStateService state, int maxRequests = 512, long maxWeight = 16 * 1024 * 1024,
        Action<CallContext>? inspect = null, TimeSpan? drain = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(services => new RequestReplayCache(services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), maxRequests, maxWeight));
        var app = builder.Build();
        WebSocketRpc.Map(app, Token, observe: inspect, drain: drain);
        await app.StartAsync();
        return app;
    }

    private sealed class FakeState(int version, Func<IReadOnlyList<HostStateChange>, CancellationToken, ValueTask<HostState>> change, Func<Task>? read = null) : IHostStateService
    {
        public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => new(new HostHandshake(version, ""));
        public async ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default)
        {
            if (read is not null) await read();
            return new();
        }
        public ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default) => change(changes, cancellationToken);
        public async IAsyncEnumerable<HostState> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public async IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }
}