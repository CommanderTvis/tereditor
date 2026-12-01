using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Tereditor.Checks;

/// <summary>
/// Makes the runner the one signal manager of everything it started: an interrupt is forwarded to every
/// descendant and whatever survives the grace period is killed, even once the runner itself is going.
/// </summary>
internal static class ProcessTree
{
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    private const int Interrupt = 2, Kill = 9, Terminate = 15;
    private static readonly List<PosixSignalRegistration> registrations = [];
    private static int stopping;

    [DllImport("libc", EntryPoint = "kill")] private static extern int Signal(int pid, int signal);
    [DllImport("libc", EntryPoint = "signal")] private static extern nint SetHandler(int signal, nint handler);
    [DllImport("libc", EntryPoint = "setpgid")] private static extern int SetProcessGroup(int pid, int group);
    [DllImport("libc", EntryPoint = "getppid")] private static extern int ParentId();
    [DllImport("libc", EntryPoint = "getpgrp")] private static extern int OwnGroup();

    /// <summary>A process of the snapshot; <paramref name="Start"/> tells a reused pid from the process that was seen.</summary>
    internal readonly record struct Entry(int Pid, int Parent, int Group, bool Zombie, string Start = "");

    /// <summary>The groups to signal as a whole and the processes that share the runner's own group.</summary>
    internal readonly record struct Targets(int[] Groups, int[] Pids)
    {
        internal bool Alive(IEnumerable<Entry> processes) => processes.Any(Contains);

        /// <summary>
        /// Groups other than <paramref name="own"/> are signaled whole; the rest one process at a time. An owner whose group is not known
        /// (0: it was gone from the snapshot) has no other groups, and the caller's own group is never signaled whole: kill(-group) on it
        /// would end the caller too.
        /// </summary>
        internal static Targets Of(IReadOnlyList<Entry> found, int own)
        {
            var caller = OperatingSystem.IsWindows() ? 0 : OwnGroup();
            bool Separate(Entry process) => own > 1 && process.Group > 1 && process.Group != own && process.Group != caller;
            return new([.. found.Where(Separate).Select(process => process.Group).Distinct()], [.. found.Where(process => !Separate(process)).Select(process => process.Pid)]);
        }

        private bool Contains(Entry process) => !process.Zombie && (Pids.Contains(process.Pid) || Groups.Contains(process.Group));
    }

    /// <summary>A lane leads its own group, so the owner can signal the lane and its children in one call.</summary>
    internal static void LeadGroup()
    {
        if (!OperatingSystem.IsWindows()) _ = SetProcessGroup(0, 0);
    }

    internal static void Send(int pid, PosixSignal signal) => _ = Signal(pid, signal == PosixSignal.SIGINT ? Interrupt : Terminate);

    /// <summary>Kills one process outright, as a memory guard or a closed terminal would.</summary>
    internal static void Slay(int pid) => _ = Signal(pid, Kill);

    /// <summary>Kills a process and everything below it; a check uses it to leave no orphans behind.</summary>
    internal static void KillTree(int pid, params int[] known)
    {
        if (OperatingSystem.IsWindows()) return;
        Deliver(Descendants(Snapshot(), pid), Kill);
        foreach (var process in known.Append(pid)) _ = Signal(process, Kill);
    }

    private static Process? reaper;

    internal static void Own()
    {
        if (OperatingSystem.IsWindows()) return;
        // A parent that ignores SIGINT (a background job, a harness) passes that on, and the runtime then never handles it.
        _ = SetHandler(Interrupt, 0);
        foreach (var (signal, number) in new[] { (PosixSignal.SIGINT, Interrupt), (PosixSignal.SIGTERM, Terminate) })
            registrations.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                if (Interlocked.Exchange(ref stopping, 1) != 0) return;
                Stop(number);
                Environment.Exit(128 + number);
            }));
        // After the handlers: starting a process first would make the runtime record SIGINT as ignored.
        StartReaper();
    }

    internal static List<Entry> Snapshot()
    {
        var start = new ProcessStartInfo("ps") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "-axo", "pid=,ppid=,pgid=,stat=,lstart=" }) start.ArgumentList.Add(argument);
        using var ps = Process.Start(start)!;
        var entries = new List<Entry>();
        while (ps.StandardOutput.ReadLine() is { } line)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[0] == ps.Id.ToString(CultureInfo.InvariantCulture)) continue;
            entries.Add(new(int.Parse(fields[0], CultureInfo.InvariantCulture), int.Parse(fields[1], CultureInfo.InvariantCulture),
                int.Parse(fields[2], CultureInfo.InvariantCulture), fields[3].StartsWith('Z'), string.Join(' ', fields[4..])));
        }
        ps.WaitForExit();
        return entries;
    }

    /// <summary>Every process below <paramref name="root"/>, however deep.</summary>
    internal static List<Entry> Below(IReadOnlyList<Entry> processes, int root)
    {
        var found = new List<Entry>();
        var parents = new Queue<int>([root]);
        while (parents.TryDequeue(out var parent))
            foreach (var child in processes.Where(process => process.Parent == parent && found.All(seen => seen.Pid != process.Pid)))
            {
                found.Add(child); parents.Enqueue(child.Pid);
            }
        return found;
    }

    internal static Targets Descendants(IReadOnlyList<Entry> processes, int root) => Targets.Of(Below(processes, root), processes.FirstOrDefault(process => process.Pid == root).Group);

    private static void Stop(int signal)
    {
        var targets = Descendants(Snapshot(), Environment.ProcessId);
        Deliver(targets, signal);
        var deadline = DateTime.UtcNow + Grace;
        while (DateTime.UtcNow < deadline && targets.Alive(Snapshot())) Thread.Sleep(100);
        Deliver(targets, Kill);
    }

    private static void Deliver(Targets targets, int signal)
    {
        foreach (var group in targets.Groups) _ = Signal(-group, signal);
        foreach (var pid in targets.Pids) _ = Signal(pid, signal);
    }

    // A killed runner cannot clean up after itself, so a sentinel process holds a pipe to it and remembers everything below it.
    // When the pipe closes, however the runner ended, the sentinel kills what is left.
    private static void StartReaper()
    {
        var start = RunnerChecks.Self(ReaperArgument);
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.UseShellExecute = false;
        reaper = Process.Start(start);
    }

    internal const string ReaperArgument = "--reaper";

    /// <summary>
    /// Has the sentinel look at the process tree now and waits for its answer. The sentinel looks on its own every
    /// quarter second; a process that starts and is orphaned within that window is not known to it.
    /// </summary>
    internal static void Track()
    {
        if (reaper is null) return;
        reaper.StandardInput.WriteLine();
        reaper.StandardInput.Flush();
        if (reaper.StandardOutput.ReadLine() is null) throw new InvalidOperationException("The process sentinel is gone.");
    }

    /// <summary>The sentinel: tracks the owner's descendants and kills the survivors when the owner is gone.</summary>
    internal static int Reap()
    {
        var owner = ParentId();
        var wake = new AutoResetEvent(false);
        var requests = 0;
        var closed = false;
        new Thread(() =>
        {
            try
            {
                using var input = new StreamReader(Console.OpenStandardInput());
                while (input.ReadLine() is not null) { Interlocked.Increment(ref requests); wake.Set(); }
            }
            catch (IOException) { }
            Volatile.Write(ref closed, true);
            wake.Set();
        })
        { IsBackground = true }.Start();
        var tracked = new Dictionary<int, Entry>();
        var ownGroup = 0;
        var self = Environment.ProcessId;
        while (true)
        {
            wake.WaitOne(250);
            if (Volatile.Read(ref closed) || ParentId() != owner) break;
            var asked = Volatile.Read(ref requests);
            var processes = Snapshot();
            // A snapshot taken while the owner dies no longer lists it; its group stays the one last seen.
            if (processes.FirstOrDefault(process => process.Pid == owner) is { Pid: > 0 } seen) ownGroup = seen.Group;
            foreach (var process in Below(processes, owner).Where(process => process.Pid != self)) tracked[process.Pid] = process;
            for (; asked > 0; asked--) { Interlocked.Decrement(ref requests); Console.Out.WriteLine("ok"); Console.Out.Flush(); }
        }
        var alive = Snapshot().Where(process => !process.Zombie && tracked.TryGetValue(process.Pid, out var seen) && seen.Start == process.Start).ToList();
        Deliver(Targets.Of(alive, ownGroup), Kill);
        return 0;
    }

    /// <summary>
    /// Ends a fixture process of the checks binary when its parent goes away, and at the latest after <paramref name="lifetime"/>,
    /// together with everything it started. A parent that was killed cannot stop its fixtures, so they stop themselves.
    /// </summary>
    internal static void BindToParent(TimeSpan lifetime)
    {
        var parent = OperatingSystem.IsWindows() ? 0 : ParentId();
        var started = Stopwatch.StartNew();
        static void End()
        {
            KillTree(Environment.ProcessId);
            _ = Signal(Environment.ProcessId, Kill);
            Environment.Exit(137);
        }
        if (parent == 1) End();
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(250);
                if (started.Elapsed > lifetime || (parent != 0 && ParentId() != parent)) End();
            }
        })
        { IsBackground = true, Name = "parent watch" }.Start();
    }

    /// <summary>
    /// Reports and kills what is still below this process after a whole run. It does not fail the run: the product's own
    /// terminal shells and language watchdogs live until the in-process host ends, so they show up here by design.
    /// </summary>
    internal static void ReportSurvivors()
    {
        if (OperatingSystem.IsWindows()) return;
        var self = Environment.ProcessId;
        List<Entry> Left() => [.. Below(Snapshot(), self).Where(process => !process.Zombie && process.Pid != reaper?.Id && process.Pid != IdleSleep.HeldBy)];
        // A process that is already exiting gets the grace period; one that is still there after it is a leak.
        var deadline = DateTime.UtcNow + Grace;
        var left = Left();
        while (left.Count > 0 && DateTime.UtcNow < deadline) { Thread.Sleep(100); left = Left(); }
        if (left.Count == 0) return;
        var named = new ProcessStartInfo("ps") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "-o", "pid=,ppid=,args=", "-p", string.Join(',', left.Select(process => process.Pid)) }) named.ArgumentList.Add(argument);
        using var ps = Process.Start(named)!;
        var listing = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        Deliver(Targets.Of(left, Snapshot().FirstOrDefault(process => process.Pid == self).Group), Kill);
        Console.WriteLine("LEFT RUNNING at the end of the run (pid, parent, command); they were killed:\n" + listing.TrimEnd());
    }
}