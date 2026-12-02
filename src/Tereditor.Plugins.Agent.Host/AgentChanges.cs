using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>One run of an agent's own command for a change the user confirmed (omp's <c>plugin install</c>, Pi's <c>install</c>).</summary>
internal sealed record AgentCommandStart(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    /// <summary>The tool's name in the messages: "omp ran past 5 minutes and was stopped."</summary>
    public string Tool { get; init; } = "The agent";
    /// <summary>Variables added to the host's own; a model source's variables, a fixture home, or color turned off.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    /// <summary>How long the run may take before its process tree is killed.</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Called with the process id once it started, so a runtime can track it.</summary>
    public Action<int>? Started { get; init; }
}

/// <summary>
/// The changes an agent's pane starts on the host, shared by omp and Pi: one at a time, canceled on request, each command run with no shell
/// (the target is one argument), stdin closed, color off, a time bound that kills the whole process tree, and only the last lines of output kept.
/// </summary>
internal sealed partial class AgentChanges
{
    /// <summary>What a second change answers while one runs.</summary>
    public const string BusyMessage = "Another change is still running.";
    /// <summary>What a canceled change answers.</summary>
    public const string CanceledMessage = "Canceled.";

    private readonly SemaphoreSlim gate = new(1, 1);
    private CancellationTokenSource? running;

    /// <summary>Whether a change is running now.</summary>
    public bool Busy => gate.CurrentCount == 0;

    /// <summary>Stops the running change, if any; its process tree is killed.</summary>
    public void Cancel() => Volatile.Read(ref running)?.Cancel();

    /// <summary>
    /// Runs <paramref name="work"/> alone. Answers <paramref name="busy"/> while another change runs and <paramref name="canceled"/> when
    /// <see cref="Cancel"/> or the caller stops it.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, Func<string, T> busy, Func<string, T> canceled, CancellationToken cancellationToken)
    {
        if (!await gate.WaitAsync(0, cancellationToken)) return busy(BusyMessage);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref running, cancel);
        try { return await work(cancel.Token); }
        catch (OperationCanceledException) { return canceled(CanceledMessage); }
        finally
        {
            Volatile.Write(ref running, null);
            gate.Release();
        }
    }

    /// <summary>
    /// Runs the command and answers whether it exited 0, with its last output lines. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> stops it; the time bound answers a failure instead. Either way the process tree is killed.
    /// </summary>
    public static async Task<(bool Ok, string Output)> CommandAsync(AgentCommandStart command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(command.Executable, command.Arguments)
        {
            WorkingDirectory = command.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.Environment["NO_COLOR"] = "1";
        start.Environment["FORCE_COLOR"] = "0";
        foreach (var (name, value) in command.Environment) start.Environment[name] = value;
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException($"{command.Tool} could not be started."); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return (false, $"{command.Executable} could not be run: {error.Message}"); }
        using (process)
        {
            command.Started?.Invoke(process.Id);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(command.Limit);
            try
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(bound.Token);
                var errors = process.StandardError.ReadToEndAsync(bound.Token);
                await process.WaitForExitAsync(bound.Token);
                var text = Tail((await output) + "\n" + (await errors));
                return (process.ExitCode == 0, text.Length > 0 ? text : process.ExitCode == 0 ? "Done." : $"{command.Tool} exited {process.ExitCode}.");
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (cancellationToken.IsCancellationRequested) throw;
                return (false, $"{command.Tool} ran past {Duration(command.Limit)} and was stopped.");
            }
            catch (IOException error) { return (false, error.Message); }
        }
    }

    private static string Duration(TimeSpan limit) => limit.TotalMinutes >= 1 ? Count(limit.TotalMinutes, "minute") : Count(limit.TotalSeconds, "second");

    private static string Count(double amount, string unit) => Math.Round(amount) == 1 ? "1 " + unit : $"{amount:0} {unit}s";

    /// <summary>The last lines of a tool's output, without terminal color codes, so a long install log does not reach the pane whole.</summary>
    public static string Tail(string text)
    {
        var lines = Ansi().Replace(text, "").Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).ToArray();
        return string.Join("\n", lines.TakeLast(12));
    }

    [GeneratedRegex(@"\x1b\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();
}