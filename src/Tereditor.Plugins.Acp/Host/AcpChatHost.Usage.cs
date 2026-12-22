using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// Check usage (Children.SPEC.md): the agent's own program prints the account's usage when its child names the arguments. It runs only when the
/// user presses the button, once at a time per agent, and the last reading stays in memory for this run of the app.
/// </summary>
internal sealed partial class AcpChatHost
{
    // The last usage reading per agent id, and the run in progress per agent id.
    private readonly ConcurrentDictionary<string, AcpChildUsage> usages = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> usageRuns = new();

    /// <summary>How long the agent's program may take to print its usage; then it is stopped.</summary>
    internal static TimeSpan UsageTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Why the agent's program cannot print its usage, or null when it can (or the child reads none).</summary>
    private static string? UsageProgram(AcpAgentEntry entry, AcpChildProfile child)
    {
        if (child.UsageArgs.Count == 0) return null;
        if (child.UsageFirstArg.Length > 0 && entry.LaunchArgs().FirstOrDefault() != child.UsageFirstArg)
            return $"Check usage needs {entry.Name} started with \"{child.UsageFirstArg}\". Update or reinstall it in Settings › ACP and keep its default arguments. In a chat, type /usage to see the quota.";
        return null;
    }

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
        var entry = ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) ?? throw new InvalidOperationException("That agent is not set up.");
        var child = Children.Of(entry.Id, entry.AgentName) ?? throw new InvalidOperationException("No plugin reads this agent's usage.");
        if (child.UsageArgs.Count == 0) throw new InvalidOperationException("No plugin reads this agent's usage.");
        if (UsageProgram(entry, child) is { } why) throw new InvalidOperationException(why);
        var root = (await context.WorkspaceAsync(workspaceId, CancellationToken.None))?.Path ?? workspaceId;
        var output = await RunUsageProgramAsync(entry, child, entry.Cwd.Length > 0 ? entry.Cwd : root);
        AcpChildUsage reading;
        if (output.Problem is { } problem) reading = new() { Problem = problem };
        else
        {
            var info = await AskChildAsync(entry, child, workspaceId, output.Output, CancellationToken.None);
            reading = info.Answer?.Usage ?? new() { Problem = info.Error.Length > 0 ? info.Error : child.Label + " could not read the usage." };
        }
        reading = reading with { FetchedAt = DateTimeOffset.Now };
        // A failed check keeps the numbers of the last good one, with the reason; the reading time stays the old one.
        if (reading.Problem.Length > 0 && reading.Windows.Count == 0 && reading.Text.Length == 0 && usages.TryGetValue(entry.Id, out var last) && (last.Windows.Count > 0 || last.Text.Length > 0))
            reading = last with { Problem = reading.Problem };
        usages[entry.Id] = reading;
        // Counts only: the program's own words stay out of the log.
        context.Log.Info($"{child.Label} usage read: {reading.Windows.Count} quotas" + (output.Output is { } done ? $", exit code {done.ExitCode}" : ", not run to the end") + (reading.Problem.Length > 0 ? ", with a problem" : ""));
    }

    /// <summary>
    /// The agent's program with the child's usage arguments: its own environment as a chat gets it, standard input closed, both streams cut at
    /// <see cref="AcpChildUsageOutput.Limit"/>, stopped after <see cref="UsageTimeout"/>. A program that cannot start or answer is a problem sentence.
    /// </summary>
    private async Task<(AcpChildUsageOutput? Output, string? Problem)> RunUsageProgramAsync(AcpAgentEntry entry, AcpChildProfile child, string directory)
    {
        var command = entry.LaunchCommand();
        var program = Path.IsPathRooted(command) ? command : ExecutableSearch.Find(command, EnvironmentVariable("PATH") ?? "") ?? command;
        var shown = Path.GetFileName(program);
        using var timeout = new CancellationTokenSource(UsageTimeout);
        try
        {
            var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Directory.Exists(directory) ? directory : "" };
            foreach (var argument in child.UsageArgs) start.ArgumentList.Add(argument);
            foreach (var (name, value) in child.UsageVariables) start.Environment[name] = value;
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