using System.Diagnostics;
using System.Globalization;
using System.Text;

using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

namespace Tereditor.Checks;

/// <summary>A case that ran far past its bound: the message names the case, the stacks of the stuck processes follow it.</summary>
internal sealed class CaseHungException(string message) : Exception(message);

/// <summary>
/// The case watchdog. A case that runs far past its normal time is stuck: the watchdog records the managed stacks of the
/// runner and every .NET process below it, fails that case with them and ends the run, so a hang in CI leaves its
/// evidence instead of a job canceled at its time limit. It only diagnoses: nothing is retried, skipped or hidden.
/// </summary>
internal static partial class Gate
{
    /// <summary>Seconds a case may run before it counts as hung; unset, a merge case gets 10 minutes and a slow case 15.</summary>
    internal const string LimitVariable = "TEREDITOR_CHECKS_CASE_LIMIT";

    /// <summary>The helper mode that prints the stacks of a process tree: <c>--stacks &lt;pid&gt;</c>.</summary>
    internal const string StacksArgument = "--stacks";

    // The slowest merge case takes about two minutes on a CI runner; five times that is still inside the job's 45 minutes.
    // The slow lane runs all its cases in one job of 45 minutes (nightly.yml), so a slow case past 15 leaves the rest no room.
    private static readonly TimeSpan MergeLimit = TimeSpan.FromMinutes(10), SlowLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StacksLimit = TimeSpan.FromMinutes(3);

    private static readonly object watched = new();
    private static (int Ordinal, string Name, long Started, TimeSpan Limit, int Generation)? watching;
    private static int generation;
    private static Thread? watchdog;

    /// <summary>What the runner does with a hung case once its stacks are recorded: report it as a failure and end the process.</summary>
    internal static Action<CaseHungException>? Hung { get; set; }

    internal static TimeSpan LimitFor(bool slow) =>
        int.TryParse(Environment.GetEnvironmentVariable(LimitVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : slow ? SlowLimit : MergeLimit;

    private static void Watch(int index, string name, bool slow)
    {
        lock (watched)
        {
            watching = (index, name, Stopwatch.GetTimestamp(), LimitFor(slow), ++generation);
            if (watchdog is null)
            {
                // Its own thread: a hang that starves the thread pool or blocks the dispatcher must not stop the watchdog too.
                watchdog = new Thread(WatchLoop) { IsBackground = true, Name = "case watchdog" };
                watchdog.Start();
            }
            Monitor.PulseAll(watched);
        }
    }

    private static void Unwatch()
    {
        lock (watched) { watching = null; Monitor.PulseAll(watched); }
    }

    private static void WatchLoop()
    {
        while (true)
        {
            (int Ordinal, string Name, long Started, TimeSpan Limit, int Generation) current;
            lock (watched)
            {
                while (watching is null) Monitor.Wait(watched);
                current = watching.Value;
                var left = current.Limit - Stopwatch.GetElapsedTime(current.Started);
                if (left > TimeSpan.Zero)
                {
                    Monitor.Wait(watched, left < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : left);
                    continue;
                }
                if (watching?.Generation != current.Generation) continue;
            }
            Report(current.Ordinal, current.Name, Stopwatch.GetElapsedTime(current.Started), current.Limit);
            return;
        }
    }

    private static void Report(int index, string name, TimeSpan elapsed, TimeSpan limit)
    {
        var headline = string.Create(CultureInfo.InvariantCulture,
            $"HUNG {name}: the case ran {elapsed.TotalMinutes:F1} minutes, past its {limit.TotalMinutes:F1} minute bound ({LimitVariable}). The stacks of its processes follow.");
        Console.Error.WriteLine(headline);
        var stacks = Stacks(Environment.ProcessId);
        Console.Error.WriteLine(stacks);
        Console.Error.Flush();
        var file = SaveStacks(name, headline + "\n" + stacks);
        if (file is not null) Console.Error.WriteLine("The stacks are also in " + file);
        var error = new CaseHungException(headline + "\n" + stacks);
        results.Add(new(name, index, false, DateTimeOffset.UtcNow - elapsed, elapsed, headline, error.ToString(), headline));
        timings.Add(new(name, elapsed, true));
        if (Hung is { } hung) hung(error);
        Environment.Exit(1);
    }

    private static string? SaveStacks(string name, string text)
    {
        try
        {
            var directory = TestResults.Directory ?? CheckRoot.Root;
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, $"hung-{name}-{Environment.ProcessId}.txt");
            File.WriteAllText(file, text);
            return file;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Runs the stacks helper against <paramref name="root"/> and returns what it printed, or why it printed nothing.</summary>
    internal static string Stacks(int root)
    {
        try
        {
            var start = RunnerChecks.Self(StacksArgument, root.ToString(CultureInfo.InvariantCulture));
            start.RedirectStandardOutput = start.RedirectStandardError = true;
            using var helper = Process.Start(start)!;
            var output = helper.StandardOutput.ReadToEndAsync();
            var error = helper.StandardError.ReadToEndAsync();
            // A dedicated thread, not the pool: bounded waits on the helper's exit and its pipes.
            if (!helper.WaitForExit(StacksLimit))
            {
                ProcessTree.KillTree(helper.Id);
                return $"The stacks helper did not finish within {StacksLimit.TotalMinutes:F0} minutes; partial output:\n" + (output.Wait(TimeSpan.FromSeconds(5)) ? output.Result : "");
            }
            return output.Wait(TimeSpan.FromSeconds(30)) && error.Wait(TimeSpan.FromSeconds(30)) ? (output.Result + error.Result).TrimEnd() : "The stacks helper's output did not close.";
        }
        catch (Exception error) { return "Could not start the stacks helper: " + error.Message; }
    }

    /// <summary>
    /// The helper: names <paramref name="root"/> and every process below it with its command line, then prints the managed
    /// stacks of each .NET one, read from a dump the runtime writes on request. A process the helper cannot read is named
    /// with the reason; the others are still printed.
    /// </summary>
    internal static int PrintStacks(int root)
    {
        var self = Environment.ProcessId;
        List<int> pids = [root];
        if (!OperatingSystem.IsWindows()) pids.AddRange(ProcessTree.Below(ProcessTree.Snapshot(), root).Where(process => !process.Zombie && process.Pid != self).Select(process => process.Pid));
        HashSet<int> managed;
        try { managed = [.. DiagnosticsClient.GetPublishedProcesses().Where(Published)]; }
        catch (Exception error) { managed = []; Console.WriteLine("Could not list the .NET processes: " + error.Message); }
        Console.WriteLine("PROCESSES (pid: command)");
        foreach (var pid in pids) Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {pid}{(managed.Contains(pid) ? " [.NET]" : "")}: {CommandLine(pid)}"));
        foreach (var pid in pids.Where(managed.Contains))
        {
            Console.WriteLine();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"MANAGED STACKS of {pid}: {CommandLine(pid)}"));
            try { Console.Write(ManagedStacks(pid)); }
            catch (Exception error) { Console.WriteLine("  Could not read its stacks: " + error.GetType().Name + ": " + error.Message); }
            Console.Out.Flush();
        }
        return 0;
    }

    // The runtime names its diagnostic socket dotnet-diagnostic-<pid>-<start>-socket, where start is the process's start time
    // in clock ticks. A socket left by a killed process (a restarted machine keeps /tmp) can match a new process that reuses
    // its pid, so on Linux a process counts as .NET only when a socket carries its own start time.
    private static bool Published(int pid)
    {
        if (!OperatingSystem.IsLinux()) return true;
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var start = stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
            var directory = Environment.GetEnvironmentVariable("TMPDIR") is { Length: > 0 } temp ? temp : "/tmp";
            return File.Exists(Path.Combine(directory, $"dotnet-diagnostic-{pid}-{start}-socket"));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string CommandLine(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ').Trim();
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return "(gone)"; }
    }

    private static string ManagedStacks(int pid)
    {
        var dump = Path.Combine(Path.GetTempPath(), $"tereditor-stacks-{pid}-{Environment.ProcessId}.dmp");
        try
        {
            // The runtime of the process writes the dump itself, so no debugger has to attach to it.
            new DiagnosticsClient(pid).WriteDump(DumpType.Normal, dump, logDumpGeneration: false);
            using var target = DataTarget.LoadDump(dump);
            var text = new StringBuilder();
            foreach (var clr in target.ClrVersions)
            {
                // The data access library comes from the runtime the process ran on; no symbol server is asked.
                var dac = Path.Combine(Path.GetDirectoryName(clr.ModuleInfo.FileName)!,
                    OperatingSystem.IsWindows() ? "mscordaccore.dll" : OperatingSystem.IsMacOS() ? "libmscordaccore.dylib" : "libmscordaccore.so");
                using var runtime = clr.CreateRuntime(dac, ignoreMismatch: true);
                foreach (var thread in runtime.Threads.Where(thread => thread.IsAlive))
                {
                    var walked = thread.EnumerateStackTrace().Take(200).ToList();
                    // A thread with no managed method on it (the finalizer's wait, the debugger's) says nothing about a hang.
                    if (!walked.Any(frame => frame.Method is not null)) continue;
                    var frames = walked.Select(frame => frame.Method?.Signature ?? (frame.Kind == ClrStackFrameKind.Runtime ? "[" + frame.FrameName + "]" : null))
                        .Where(frame => frame is not null).ToList();
                    text.AppendLine(CultureInfo.InvariantCulture, $"  Thread {thread.ManagedThreadId} (OS 0x{thread.OSThreadId:x}){(thread.CurrentException is { } thrown ? " throwing " + thrown.Type?.Name : "")}");
                    foreach (var frame in frames) text.AppendLine("    " + frame);
                }
            }
            return text.ToString();
        }
        finally
        {
            try { File.Delete(dump); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}