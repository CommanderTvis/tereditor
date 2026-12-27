using System.Diagnostics;
using System.Runtime.InteropServices;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.AirGateway.Host;

/// <summary>
/// The plugin's behaviour apart from the host context: detecting Central and the actions the user triggers on it
/// (sign in and out, start the proxy, update, list and switch the AI access source). The plugin never edits an
/// agent's configuration: governed launches are `central run` in the command line, built by the agent's own plugin. The one exception is
/// Pi's extension, which `central add pi` and `central remove pi` write or remove only when the user clicks.
/// Central runs only from a status check (the read-only `central status` and, while an agent's Model source is JetBrains (Air Gateway) and Central is signed in, `central limit --json`, which the pane repeats automatically) or a method the user triggered, and no Central output is stored; the identity and credits reach only the governed agents' Account tabs, on request.
/// </summary>
internal sealed class AirGatewayRuntime : IDisposable
{
    private readonly AirCentralCli cli;
    private readonly Func<IReadOnlySet<string>> chosen;
    private readonly Action<AirStatus> publish;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim probeGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<Process> logins = [];
    private (string Auth, string Proxy) observed = ("unknown", "unknown");
    private string? detail;
    private AirCredits? credits;
    private (string? Email, string? License) identity;
    private int busy;

    public AirGatewayRuntime(AirEnvironment environment, Func<IReadOnlySet<string>> chosen, Action<AirStatus> publish)
    {
        cli = new(environment);
        this.chosen = chosen; this.publish = publish;
    }

    /// <summary>The agents whose Model source changed: forgets the credits when no agent is governed and tells the pane and the header.</summary>
    public async Task ChosenChangedAsync()
    {
        try
        {
            var central = await cli.InspectAsync(lifetime.Token);
            if (!AirLaunch.Wired(chosen())) { credits = null; identity = default; }
            publish(Build(central));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Where <c>central</c> is on this host, read from the file system only.</summary>
    public string? CentralPath() => cli.Locate();

    public async Task<AirStatus> StatusAsync(bool probe, CancellationToken cancellationToken)
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (probe && central.Path is not null && central.State is "supported" or "outdated")
        {
            await probeGate.WaitAsync(cancellationToken);
            try
            {
                observed = await cli.ProbeAsync(central.Path, cancellationToken);
                detail = null;
                await RefreshCreditsAsync(central, cancellationToken);
            }
            finally { probeGate.Release(); }
        }
        return Build(central);
    }

    /// <summary>Reads the remaining credits (read-only <c>central limit --json</c>) only while an agent's Model source is Central and Central is signed in; otherwise forgets them.</summary>
    private async Task RefreshCreditsAsync(AirCentral central, CancellationToken cancellationToken)
    {
        if (AirLaunch.Wired(chosen()) && observed.Auth == "connected" && central is { State: "supported", Path: not null })
        {
            var read = await cli.LimitReadAsync(central.Path, cancellationToken);
            credits = read.Credits is { } fresh ? fresh with { ReadAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } : null;
            identity = read.Credits is null ? default : (read.Email, read.License);
        }
        else { credits = null; identity = default; }
    }

    /// <summary>
    /// What the agents' panels show for a launcher Central governs: a fresh probe and <c>central limit --json</c> read
    /// (the same read the pane repeats), reported as the account the agent runs under. An unavailable Central is reported
    /// in <see cref="AgentGovernedAccount.Problem"/>. The identity is passed on, never stored or logged.
    /// </summary>
    public async ValueTask<AgentGovernedAccount> AccountAsync(CancellationToken cancellationToken)
    {
        const string Source = "Central";
        try
        {
            var status = await StatusAsync(true, cancellationToken);
            publish(status);
            var central = status.Central;
            if (central.State == "absent") return new(Source, Problem: "Central is not installed. See Settings › Plugins › Model providers.");
            if (central.State is not ("supported" or "outdated")) return new(Source, Problem: "Central cannot be used on this host. See Settings › Plugins › Model providers.");
            if (central.Auth == "signed-out") return new(Source, Problem: "Not signed in to Central. Sign in under Settings › Plugins › Model providers.");
            if (central.Auth != "connected") return new(Source, Problem: "Could not check whether Central is signed in.");
            if (central.State == "outdated") return new(Source, Problem: "Central is outdated. Update it under Settings › Plugins › Model providers.");
            if (status.Credits is not { } left) return new(Source, Problem: "Could not read the remaining credits from Central.");
            return new(Source, identity.Email, identity.License, left.Remaining, left.Total, left.TopUp, left.RefillNext);
        }
        catch (Exception error) when (error is not OperationCanceledException) { return new(Source, Problem: "Could not read the remaining credits from Central."); }
    }

    /// <summary>The host-side contribution: <see cref="AirLaunch.Contribution"/> plus the account the governed launcher runs under.</summary>
    public AgentLaunchContribution? Contribution(string launcherId) =>
        AirLaunch.Contribution(chosen(), launcherId, cli.Locate(), PiConnection()) is { } contribution
            ? contribution with { Account = new("Central", AccountAsync), Provider = AirLaunch.Provider.Name } : null;

    /// <summary>
    /// Whether Central's Pi extension is installed, read from the file system only: the global file Pi loads itself
    /// (<c>~/.pi/agent/extensions/jetbrains-central.ts</c>, written by <c>central add pi</c>) wins over the per-run file.
    /// </summary>
    public AirPiConnection PiConnection()
    {
        var home = cli.Environment.Home;
        if (File.Exists(Path.Combine(home, ".pi", "agent", "extensions", "jetbrains-central.ts"))) return new("global");
        var run = Path.Combine(home, ".jetbrains-central", "pi", "jetbrains-central.run.ts");
        return File.Exists(run) ? new("run", run) : new("none");
    }

    private AirStatus Build(AirCentral central)
    {
        var current = chosen();
        var agents = AirLaunch.Agents.Select(agent => new AirAgent(agent.AgentId, agent.Label, current.Contains(agent.AgentId), AirLaunch.Shape(current, agent.LauncherId, central.Path))).ToArray();
        return new(central with { Auth = observed.Auth, Proxy = observed.Proxy }, agents, Volatile.Read(ref busy) > 0, detail, AirLaunch.Wired(current) && observed.Auth == "connected" ? credits : null, PiConnection().State == "none" ? "not-connected" : "connected");
    }

    private async Task<AirOutcome> ExclusiveAsync(Func<CancellationToken, Task<(bool Ok, string Message)>> work)
    {
        await gate.WaitAsync(lifetime.Token);
        (bool Ok, string Message) result;
        try
        {
            Interlocked.Increment(ref busy);
            publish(Build(await cli.InspectAsync(lifetime.Token)));
            result = await work(lifetime.Token);
            detail = result.Message;
        }
        finally { Interlocked.Decrement(ref busy); gate.Release(); }
        var status = Build(await cli.InspectAsync(lifetime.Token));
        publish(status);
        return new(result.Ok, result.Message, status);
    }

    private async Task<(bool, string)> RunAsync(AirCentral central, string label, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await cli.RunAsync(central.Path!, arguments, timeout, false, cancellationToken);
        return result.Outcome switch
        {
            "exited" when result.ExitCode == 0 => (true, ""),
            "exited" => (false, $"{label} failed (central exited {result.ExitCode})."),
            "timed-out" => (false, $"{label} timed out."),
            _ => (false, $"{label} could not be started.")
        };
    }

    public Task<AirOutcome> SignInAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.State != "supported" && central.State != "outdated") return (false, "Central is not available to sign in.");
        var (outcome, code, running) = await cli.LaunchAsync(central.Path!, ["login"], TimeSpan.FromMilliseconds(1500), cancellationToken);
        if (running is not null) { lock (logins) logins.Add(running); observed = ("unknown", observed.Proxy); return (true, "Complete sign-in in the browser, it is detected automatically."); }
        if (outcome == "exited" && code == 0) { observed = await cli.ProbeAsync(central.Path!, cancellationToken); return (true, "Signed in."); }
        return (false, outcome == "exited" ? $"Sign-in failed (central exited {code})." : "Sign-in could not be started.");
    });

    public Task<AirOutcome> SignOutAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.Path is null) return (false, "Central is not installed.");
        var (ok, message) = await RunAsync(central, "Sign-out", ["logout"], AirCentralCli.ActionTimeout, cancellationToken);
        if (ok) { observed = ("signed-out", "unknown"); credits = null; }
        return (ok, ok ? "Signed out of Central." : message);
    });

    public Task<AirOutcome> ConnectPiAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.State != "supported") return (false, "Central is not available to connect Pi.");
        var (ok, message) = await RunAsync(central, "Connecting Pi", ["add", "pi"], AirCentralCli.ActionTimeout, cancellationToken);
        return ok && PiConnection().State == "none" ? (false, "Central did not write its Pi extension.") : (ok, ok ? "Pi is connected to JetBrains AI." : message);
    });

    public Task<AirOutcome> DisconnectPiAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.Path is null) return (false, "Central is not installed.");
        var (ok, message) = await RunAsync(central, "Disconnecting Pi", ["remove", "pi"], AirCentralCli.ActionTimeout, cancellationToken);
        return (ok, ok ? "Pi is disconnected from JetBrains AI." : message);
    });

    public Task<AirOutcome> StartProxyAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.State != "supported") return (false, "Central is not available to start its proxy.");
        var (ok, message) = await RunAsync(central, "Starting the proxy", ["proxy", "start"], AirCentralCli.ActionTimeout, cancellationToken);
        if (ok) observed = await cli.ProbeAsync(central.Path!, cancellationToken);
        return ok && observed.Proxy == "stopped" ? (false, "The proxy did not stay running.") : (ok, ok ? "The proxy is running." : message);
    });

    public Task<AirOutcome> UpdateAsync() => ExclusiveAsync(async cancellationToken =>
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.Path is null) return (false, "Central is not installed.");
        var (ok, message) = await RunAsync(central, "Update", ["update", "--install"], AirCentralCli.UpdateTimeout, cancellationToken);
        return (ok, ok ? "Central was updated." : message);
    });

    private readonly SemaphoreSlim listing = new(1, 1);
    private readonly object switchLock = new();
    private (string Id, Task<AirOutcome> Task)? latestSwitch;

    /// <summary>
    /// Lists the sources through the signed-in session (see <see cref="AirAccessLister"/>), one listing at a time
    /// so two requests never refresh the same credential concurrently. The pane asks for it on its own, but only while Central governs an
    /// agent and is signed in.
    /// </summary>
    public async Task<AirAccessList> AccessSourcesAsync(CancellationToken cancellationToken)
    {
        var central = await cli.InspectAsync(cancellationToken);
        if (central.State != "supported") return new([], "Central is not available.");
        await listing.WaitAsync(cancellationToken);
        try
        {
            var result = await AirAccessLister.ListAsync(cli, central.Path!, cancellationToken);
            if (result.Sources is not { } sources) return new([], result.Failure);
            return new(sources, sources.Count == 0 ? "Central listed no selectable AI access sources." : null);
        }
        finally { listing.Release(); }
    }

    /// <summary>
    /// Switches serialise behind the gate. A request for the source already queued last shares that switch; any other
    /// source queues its own, so A, B, A runs all three in order and ends on A. A switch affects every app that uses this user's Central.
    /// </summary>
    public Task<AirOutcome> SwitchAccessAsync(string id)
    {
        lock (switchLock)
        {
            if (latestSwitch is { } last && last.Id == id && !last.Task.IsCompleted) return last.Task;
            var task = SwitchCoreAsync(id);
            latestSwitch = (id, task);
            return task;
        }
    }

    private Task<AirOutcome> SwitchCoreAsync(string id) => ExclusiveAsync(async cancellationToken =>
    {
        if (!AirCentralCli.IsSelectionId(id)) return (false, "That is not an AI access source id.");
        var central = await cli.InspectAsync(cancellationToken);
        if (central.State != "supported") return (false, "Central is not available to switch sources.");
        var (ok, message) = await RunAsync(central, "Switching the AI access source", ["access", id], AirCentralCli.ActionTimeout, cancellationToken);
        if (!ok) return (false, message);
        var (restarted, _) = await RunAsync(central, "Restarting the proxy", ["proxy", "restart"], AirCentralCli.ActionTimeout, cancellationToken);
        if (observed.Auth == "connected") await RefreshCreditsAsync(central, cancellationToken);
        return (true, restarted ? "Switched. The proxy was restarted." : "Switched, but the proxy could not be restarted. Run `central proxy restart` in a terminal.");
    });

    public void Dispose()
    {
        lifetime.Cancel();
        lock (logins) foreach (var login in logins) { AirCentralCli.Kill(login); login.Dispose(); }
        lifetime.Dispose();
    }
}