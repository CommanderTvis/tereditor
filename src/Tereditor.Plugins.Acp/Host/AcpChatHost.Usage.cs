using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// Check usage: a program prints the account's usage when the agent's child names the arguments. The account's quota does not depend on how the agent
/// is used, so the configured agent's program is asked when it can answer, else an installed one. It runs only when the user presses the button, once
/// at a time per agent, and the last reading stays in memory for this run of the app.
/// </summary>
internal sealed partial class AcpChatHost
{
    // The last usage reading per agent id, and the run in progress per agent id.
    private readonly ConcurrentDictionary<string, AcpChildUsage> usages = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> usageRuns = new();

    /// <summary>How long a program may take to print its usage; then it is stopped.</summary>
    internal static TimeSpan UsageTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // Where installers put programs, searched after the PATH: under Home, then the system folders (<see cref="AcpHost.SystemPrograms"/>).
    private static readonly string[] HomePrograms = [".local/bin"];
    public IReadOnlyList<string> SystemPrograms { get; init; } = [];

    /// <summary>One program to ask; <see cref="Own"/> is the configured agent's, which runs with that agent's variables.</summary>
    private sealed record UsageCandidate(string Program, bool Own);

    /// <summary>Runs Check usage for an agent, or joins the run in progress, and answers what the pane's read answers.</summary>
    internal async Task<AcpChildInfo> ChildUsageAsync(string workspaceId, string agentId, CancellationToken cancellationToken)
    {
        var run = usageRuns.GetOrAdd(agentId, _ => new(() => Task.Run(() => RunUsageAsync(workspaceId, agentId))));
        try { await run.Value.WaitAsync(cancellationToken); }
        finally { usageRuns.TryRemove(new(agentId, run)); }
        return await ChildInfoAsync(workspaceId, agentId, cancellationToken);
    }

    // Not tied to the caller's token: a run another press joined finishes for both.
    private async Task RunUsageAsync(string workspaceId, string agentId)
    {
        var entry = PaneEntry(agentId) ?? throw new InvalidOperationException("That agent is not set up.");
        var child = Children.Of(entry) ?? throw new InvalidOperationException("No plugin reads this agent's usage.");
        if (child.UsageArgs.Count == 0) throw new InvalidOperationException("No plugin reads this agent's usage.");
        var root = (await context.WorkspaceAsync(workspaceId, CancellationToken.None))?.Path ?? workspaceId;
        // A lookup made while the host still resolves the user's PATH could miss an installed program.
        await ExecutableSearch.WhenResolvedAsync();
        AcpChildUsage? numbers = null, text = null, failed = null;
        var failedOwn = false;
        foreach (var candidate in UsageCandidates(entry, child))
        {
            var output = await RunUsageProgramAsync(candidate, entry, child, entry.Cwd.Length > 0 ? entry.Cwd : root);
            AcpChildUsage answer;
            if (output.Problem is { } problem) answer = new() { Problem = problem };
            else
            {
                var info = await AskChildAsync(entry, child, workspaceId, output.Output, CancellationToken.None);
                answer = info.Answer?.Usage ?? new() { Problem = info.Error.Length > 0 ? info.Error : child.Label + " could not read the usage." };
            }
            answer = answer with { Program = Abbreviated(candidate.Program) };
            // Counts only: the program's own words stay out of the log.
            context.Log.Info($"{child.Label} usage read: {answer.Windows.Count} quotas" + (output.Output is { } done ? $", exit code {done.ExitCode}" : ", not run to the end") + (answer.Problem.Length > 0 ? ", with a problem" : ""));
            if (answer.Windows.Count > 0) { numbers = answer; break; }
            if (answer.Problem.Length == 0 && answer.Text.Length > 0) text ??= answer;
            // An installed program's reason says more than the agent's server failing at a command it may not have.
            else if (failed is null || failedOwn && !candidate.Own) (failed, failedOwn) = (answer, candidate.Own);
        }
        var reading = numbers ?? text ?? failed ?? new() { Problem = child.UsageMissing.Length > 0 ? child.UsageMissing : "No program was found to check usage." };
        reading = reading with { FetchedAt = DateTimeOffset.Now };
        // A failed check keeps the numbers of the last good one, with the reason; the reading time and program stay the old ones.
        if (reading.Problem.Length > 0 && reading.Windows.Count == 0 && reading.Text.Length == 0 && usages.TryGetValue(entry.Id, out var last) && (last.Windows.Count > 0 || last.Text.Length > 0))
            reading = last with { Problem = reading.Problem };
        usages[entry.Id] = reading;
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
    /// both streams cut at <see cref="AcpChildUsageOutput.Limit"/>, stopped after <see cref="UsageTimeout"/>. A program that cannot start or answer is
    /// a problem sentence.
    /// </summary>
    private async Task<(AcpChildUsageOutput? Output, string? Problem)> RunUsageProgramAsync(UsageCandidate candidate, AcpAgentEntry entry, AcpChildProfile child, string directory)
    {
        var shown = Path.GetFileName(candidate.Program);
        using var timeout = new CancellationTokenSource(UsageTimeout);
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
            var output = ReadCappedAsync(process.StandardOutput, timeout.Token);
            var error = ReadCappedAsync(process.StandardError, timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return (new(process.ExitCode, await output, await error), null);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (null, $"{shown} did not answer in {(int)UsageTimeout.TotalSeconds} seconds. Try again.");
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (null, $"Couldn't run {shown}.");
        }
    }

    // Reads a stream to its end and keeps the first characters only, so a program that prints without end cannot fill memory.
    private static async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
            if (kept.Length < AcpChildUsageOutput.Limit) kept.Append(buffer, 0, Math.Min(read, AcpChildUsageOutput.Limit - kept.Length));
        return kept.ToString();
    }
}