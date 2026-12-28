using System.Collections.Concurrent;
using System.Diagnostics;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// The account's usage: a program prints it when the agent's child names the arguments. The account's quota does not depend on how the agent is
/// used, so the configured agent's program is asked when it can answer, else an installed one. It is read by the rules of Claude Code's usage
/// (<see cref="AgentUsagePoller"/>), but only while a pane shows it: nothing here starts by itself. The last reading stays in memory for this run
/// of the app.
/// </summary>
internal sealed partial class AcpChatHost
{
    // The last usage reading per agent id, and when each agent's usage is read, per agent and command line: a changed command is asked at once.
    private readonly ConcurrentDictionary<string, AcpChildUsage> usages = new();
    private readonly ConcurrentDictionary<string, AgentUsagePoller> usagePollers = new();
    // Programs that did not answer in time: asked last, so that one that hangs does not hold up every later read.
    private readonly ConcurrentDictionary<string, bool> silent = new();
    private readonly CancellationTokenSource usageStop = new();

    /// <summary>
    /// How long one read may take, all programs together. A program that others follow gets half of what is left, so one that waits for a terminal
    /// or an answer still leaves time for the next.
    /// </summary>
    internal static TimeSpan UsageTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The clock of the freshness rules; a check moves it.</summary>
    internal static Func<DateTimeOffset> UsageClock { get; set; } = () => DateTimeOffset.UtcNow;

    // Where installers put programs, searched after the PATH: under Home, then the system folders (<see cref="AcpHost.SystemPrograms"/>).
    private static readonly string[] HomePrograms = [".local/bin"];
    public IReadOnlyList<string> SystemPrograms { get; init; } = [];

    /// <summary>One program to ask; <see cref="Own"/> is the configured agent's, which runs with that agent's variables.</summary>
    private sealed record UsageCandidate(string Program, bool Own);

    /// <summary>
    /// The usage a pane shows. It starts a read when <see cref="AcpChildUsageParams.Ask"/> makes one due, waits for the one in progress, and answers
    /// the last reading. Canceling stops the wait only: a read that another pane waits for too finishes within its time limit.
    /// </summary>
    internal async Task<AcpChildUsageInfo> ChildUsageAsync(AcpChildUsageParams p, CancellationToken cancellationToken)
    {
        var entry = PaneEntry(p.AgentId) ?? throw new InvalidOperationException("That agent is not set up.");
        if (Children.Of(entry) is not { UsageArgs.Count: > 0 }) throw new InvalidOperationException("No plugin reads this agent's usage.");
        var key = string.Join('\u001f', [entry.Id, entry.LaunchCommand(), .. entry.LaunchArgs()]);
        var poller = usagePollers.GetOrAdd(key, _ => new(() => UsageClock(), _ => ReadUsageAsync(p.WorkspaceId, entry.Id), _ => { }));
        if (p.Ask == AcpUsageAsk.Refresh) _ = poller.RefreshAsync();
        else if (p.Ask == AcpUsageAsk.Tick) poller.Tick();
        else poller.Opened();
        if (poller.Running is { } running) await running.WaitAsync(cancellationToken);
        return new(usages.GetValueOrDefault(entry.Id));
    }

    // Never throws for what a program or the child did: every end leaves a reading or its reason.
    private async Task<UsagePoll> ReadUsageAsync(string workspaceId, string agentId)
    {
        AcpChildUsage reading;
        try { reading = await RunUsageAsync(workspaceId, agentId); }
        catch (Exception error) { reading = new() { Problem = "Could not read the usage: " + error.Message }; }
        var failed = reading.Windows.Count == 0 && reading.Text.Length == 0;
        reading = reading with { FetchedAt = DateTimeOffset.Now };
        // A failed read keeps the numbers of the last good one, with the reason; the reading time and program stay the old ones.
        if (failed && usages.TryGetValue(agentId, out var last) && (last.Windows.Count > 0 || last.Text.Length > 0)) reading = last with { Problem = reading.Problem };
        usages[agentId] = reading;
        return failed ? UsagePoll.Failed : UsagePoll.Ok;
    }

    private async Task<AcpChildUsage> RunUsageAsync(string workspaceId, string agentId)
    {
        var clock = Stopwatch.StartNew();
        var entry = PaneEntry(agentId) ?? throw new InvalidOperationException("That agent is not set up.");
        var child = Children.Of(entry) ?? throw new InvalidOperationException("No plugin reads this agent's usage.");
        var root = (await context.WorkspaceAsync(workspaceId, CancellationToken.None))?.Path ?? workspaceId;
        // A lookup made while the host still resolves the user's PATH could miss an installed program. A shell that never answers must not hold it up.
        try { await ExecutableSearch.WhenResolvedAsync().WaitAsync(UsageTimeout / 4); }
        catch (TimeoutException) { }
        AcpChildUsage? text = null, failed = null;
        var failedOwn = false;
        var candidates = UsageCandidates(entry, child).OrderBy(candidate => silent.ContainsKey(candidate.Program)).ToArray();
        for (var index = 0; index < candidates.Length; index++)
        {
            var candidate = candidates[index];
            var left = UsageTimeout - clock.Elapsed;
            if (left <= TimeSpan.Zero) break;
            var output = await RunUsageProgramAsync(candidate, entry, child, entry.Cwd.Length > 0 ? entry.Cwd : root, index == candidates.Length - 1 ? left : left / 2);
            AcpChildUsage answer;
            var childSilent = false;
            if (output.Problem is { } problem) answer = new() { Problem = problem };
            else
            {
                var info = await AskChildAsync(entry, child, workspaceId, output.Output, CancellationToken.None);
                childSilent = info.Answer is null;
                answer = info.Answer?.Usage ?? new() { Problem = info.Error.Length > 0 ? info.Error : child.Label + " could not read the usage." };
            }
            answer = answer with { Program = Abbreviated(candidate.Program) };
            // Counts only: the program's own words stay out of the log.
            context.Log.Info($"{child.Label} usage read: {answer.Windows.Count} quotas" + (output.Output is { } done ? $", exit code {done.ExitCode}" : ", not run to the end") + (answer.Problem.Length > 0 ? ", with a problem" : ""));
            if (answer.Windows.Count > 0) return answer;
            if (answer.Problem.Length == 0 && answer.Text.Length > 0) text ??= answer;
            // An installed program's reason says more than the agent's server failing at a command it may not have.
            else if (failed is null || failedOwn && !candidate.Own) (failed, failedOwn) = (answer, candidate.Own);
            // Without the child no other program's output can be read either.
            if (childSilent) break;
        }
        return text ?? failed ?? new() { Problem = child.UsageMissing.Length > 0 ? child.UsageMissing : "No program was found that tells the usage." };
    }

    /// <summary>
    /// The programs to ask, best first and each once: the configured agent's when it takes the usage arguments, the child's terminal program, then
    /// each of its program names on the PATH or in the usual install folders. It reads the file system.
    /// </summary>
    private IReadOnlyList<UsageCandidate> UsageCandidates(AcpAgentEntry entry, AcpChildProfile child)
    {
        var path = EnvironmentVariable("PATH") ?? "";
        var found = new List<UsageCandidate>();
        void Add(string? program, bool own)
        {
            if (program is not null && found.All(other => other.Program != program)) found.Add(new(program, own));
        }
        if (entry.Origin != "terminal" && (child.UsageFirstArg.Length == 0 || entry.LaunchArgs().FirstOrDefault() == child.UsageFirstArg))
            Add(Path.IsPathRooted(entry.LaunchCommand()) ? entry.LaunchCommand() : ExecutableSearch.Find(entry.LaunchCommand(), path), true);
        if (child.Terminal?.Command is { } terminal)
            Add(ExecutableSearch.Find(terminal, path), false);
        var folders = string.Join(Path.PathSeparator, HomePrograms.Select(folder => Path.Combine(Home, folder)).Concat(SystemPrograms));
        foreach (var name in child.UsagePrograms)
        {
            var program = ExecutableSearch.Find(name, path) ?? ExecutableSearch.Find(name, folders);
            if (program is not null && !IsEditorLauncher(program)) Add(program, false);
        }
        return found;
    }

    // An editor built on VS Code installs a command of its own name that opens a window: it must not be run as the CLI.
    private static bool IsEditorLauncher(string program)
    {
        try
        {
            var target = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
            return target.Replace('\\', '/').Contains("/resources/app/bin/", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }

    private string Abbreviated(string program) =>
        Home.Length > 0 && program.StartsWith(Home.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~" + program[Home.TrimEnd(Path.DirectorySeparatorChar).Length..] : program;

    /// <summary>
    /// A program with the child's usage arguments: the environment a chat gets (the agent's own variables for its own program), standard input closed,
    /// both streams cut at <see cref="AcpChildUsageOutput.Limit"/>, stopped after <paramref name="limit"/>. A program that cannot start or answer is
    /// a problem sentence.
    /// </summary>
    private async Task<(AcpChildUsageOutput? Output, string? Problem)> RunUsageProgramAsync(UsageCandidate candidate, AcpAgentEntry entry, AcpChildProfile child, string directory, TimeSpan limit)
    {
        var shown = Path.GetFileName(candidate.Program);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(usageStop.Token);
        timeout.CancelAfter(limit);
        try
        {
            var start = new ProcessStartInfo(candidate.Program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Directory.Exists(directory) ? directory : "" };
            foreach (var argument in child.UsageArgs) start.ArgumentList.Add(argument);
            foreach (var (name, value) in child.UsageVariables) start.Environment[name] = value;
            if (candidate.Own)
                foreach (var (name, value) in entry.Env) start.Environment[name] = value;
            start.Environment["NO_COLOR"] = "1";
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            process.StandardInput.Close();
            var output = new ProgramOutput(process.StandardOutput, AcpChildUsageOutput.Limit);
            var error = new ProgramOutput(process.StandardError, AcpChildUsageOutput.Limit);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                silent.TryRemove(candidate.Program, out _);
                return (new(process.ExitCode, await output.AfterExitAsync(), await error.AfterExitAsync()), null);
            }
            catch (OperationCanceledException)
            {
                // Its own children may already be gone or refuse: the read ends all the same.
                try { process.Kill(entireProcessTree: true); }
                catch (Exception refused) when (refused is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception) { }
                silent[candidate.Program] = true;
                return (null, $"{shown} did not answer in time.");
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (null, $"Couldn't run {shown}.");
        }
    }
}