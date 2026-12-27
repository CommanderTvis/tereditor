using System.Globalization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core;

/// <summary>
/// One process of a terminal's tree. <see cref="Started"/> tells a reused pid from the process it replaced. <see cref="Agent"/> is the
/// agent's name when the sampler recognised one by its executable (a native Claude Code runs as a binary named after its version).
/// </summary>
internal readonly record struct GuardedProcess(int Pid, string Name, long Bytes, long Started, int Parent = 0, string? Agent = null);

/// <summary>Where the guard reads: the real process table in the host, fakes in the checks.</summary>
internal interface IGuardSampler
{
    /// <summary>Takes the snapshot the following <see cref="Tree"/> calls answer from; once per guard tick.</summary>
    void Refresh();

    /// <summary>Every process below a terminal's shell (never the shell itself), each with its memory.</summary>
    IReadOnlyList<GuardedProcess> Tree(int shellPid);

    long PhysicalBytes { get; }

    /// <summary>Whether the system is nearly out of memory right now (the platform's critical pressure signal, not merely little free memory).</summary>
    bool UnderPressure();

    /// <summary>The measurement behind <see cref="UnderPressure"/>, for the event text ("macOS memory pressure level 4 (critical)").</summary>
    string PressureDetail => "";
}

/// <summary>How the guard ends processes: a stop request (SIGTERM, on Windows a close request) and a forced end.</summary>
internal interface IGuardKiller
{
    void Terminate(GuardedProcess process);
    void Kill(GuardedProcess process);
}

internal enum GuardState { Ok, Warned, Terminating, Killing }

internal enum GuardEventKind { Warned, Stopped, Killed, TreeKilled, Protected }

/// <summary>
/// Something the guard did or noticed: <see cref="Text"/> for the notification and the Processes pane, <see cref="Banner"/> for the
/// terminal's banner row ("Memory guard stopped dotnet (pid 7, 2 GB): the system was under memory pressure"). Neither reaches the
/// terminal's output.
/// </summary>
internal sealed record GuardEvent(string Session, GuardEventKind Kind, string Text, DateTimeOffset At, string Banner = "");

/// <summary>Why a terminal is over: as it stands now, for the notice, and as it stood, for the banner that outlives the moment.</summary>
internal readonly record struct GuardReason(string Now, string Then);

/// <summary>A terminal the guard watches: its session, the name shown in notices, its shell's pid and its tab (whose own limit, if any, replaces the default).</summary>
internal readonly record struct GuardTarget(string Session, string Name, int ShellPid, TerminalRef? Terminal = null);

/// <summary>A terminal's memory against its limit, as the last tick saw it.</summary>
internal readonly record struct GuardUsage(long Bytes, long Limit, GuardState State, string Largest);

/// <summary>
/// The terminals' OOM killer. Each <see cref="Tick"/> reads every terminal's process tree and moves a
/// per-terminal state machine: Ok, Warned (at 80% of a limit, until under 70%), Terminating (the largest process was asked to stop and has
/// the grace period), Killing (it was killed; the next tick that still finds the terminal over its limit kills the whole tree). The shell
/// and this host are never ended. The clock, sampler and killer are injected so checks need no real memory pressure.
/// It runs in the host, not in the Processes plugin whose settings it follows, because no plugin entry offers the process table, signals
/// and sessions it needs. It samples, so an allocation between two ticks can overshoot, and a process that left the shell's parent links,
/// session and terminal is not seen. A hard limit would need a Windows job or a delegated cgroup v2; macOS has neither.
/// What it did is never written into the terminal's output, where it would land inside the running program's screen.
/// </summary>
internal sealed class TerminalMemoryGuard(IGuardSampler sampler, IGuardKiller killer, Func<TerminalMemoryLimits> limits, Action<GuardEvent> report)
{
    // Apart, so a terminal that hovers near its limit is warned about once.
    internal const double WarnAt = 0.8, ClearBelow = 0.7;

    /// <summary>Consecutive samples (3 s apart) the system must report critical pressure before the guard acts on it.</summary>
    internal const int PressureSamples = 5;

    /// <summary>A compile over the per-terminal limit is only stopped once it exceeds this multiple of the limit, or stays over it this long.</summary>
    internal const double RunawayFactor = 2;
    internal static readonly TimeSpan RunawayAfter = TimeSpan.FromMinutes(15);
    private static readonly IReadOnlyList<string> AgentNames = AgentExecutables.Names;

    private sealed class Watch
    {
        internal GuardState State;
        internal GuardedProcess Victim;
        internal TimeSpan Deadline;
        internal bool ProtectedReported;
        internal TimeSpan? OverSince;
        internal GuardUsage Usage;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Watch> watches = [];
    private int pressureSamples;
    private readonly Queue<GuardEvent> events = [];
    private readonly List<GuardEvent> raised = [];

    internal Func<TimeSpan> Clock { get; init; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);
    internal Func<DateTimeOffset> Wall { get; init; } = () => DateTimeOffset.UtcNow;
    internal int OwnPid { get; init; } = Environment.ProcessId;
    internal const int MaxEvents = 50;

    /// <summary>The terminal's memory against its limit as of the last tick, or null when it was not watched.</summary>
    internal GuardUsage? UsageOf(string session)
    {
        lock (gate) return watches.TryGetValue(session, out var watch) ? watch.Usage : null;
    }

    /// <summary>Forgets every reading and event, as when the guard is switched off.</summary>
    internal void Clear()
    {
        lock (gate) { watches.Clear(); events.Clear(); raised.Clear(); }
    }

    /// <summary>The most recent events, oldest first.</summary>
    internal IReadOnlyList<GuardEvent> Events()
    {
        lock (gate) return [.. events];
    }

    /// <summary>The agent a process is, by its executable path (<c>…/claude/versions/2.1.3</c> or <c>…/codex</c>) or its name, against <see cref="AgentExecutables"/>; null for any other program.</summary>
    internal static string? AgentOf(string name, string? path)
    {
        if (AgentNames.FirstOrDefault(agent => agent.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        if (string.IsNullOrEmpty(path)) return null;
        var parts = path.Split('/', '\\');
        var file = Path.GetFileNameWithoutExtension(parts[^1]);
        if (AgentNames.FirstOrDefault(agent => agent.Equals(file, StringComparison.OrdinalIgnoreCase)) is { } executable) return executable;
        return parts.Length >= 3 && parts[^2] == "versions" ? AgentNames.FirstOrDefault(agent => agent.Equals(parts[^3], StringComparison.OrdinalIgnoreCase)) : null;
    }

    private static string? AgentOf(GuardedProcess process) => process.Agent ?? AgentOf(process.Name, null);

    // An agent is named as the user knows it, not by its version-numbered binary.
    private static string Shown(GuardedProcess process) => AgentOf(process) ?? process.Name;

    internal static string Limit(long bytes) => bytes == TerminalMemoryLimits.NoLimitBytes ? "no limit" : Size(bytes);

    internal static string Size(long bytes) => (bytes / (double)(1L << 30)).ToString(bytes >= 10L << 30 ? "0" : "0.#", CultureInfo.InvariantCulture) + " GB";

    internal void Tick(IReadOnlyList<GuardTarget> targets)
    {
        var setting = limits();
        lock (gate)
        {
            foreach (var gone in watches.Keys.Where(session => targets.All(target => target.Session != session)).ToArray()) watches.Remove(gone);
            if (!setting.Enabled) { watches.Clear(); pressureSamples = 0; return; }
        }
        try { Run(targets, setting); }
        finally { Flush(); }
    }

    // Events are reported after the lock is released: the report publishes the terminal's banner and raises a notification.
    private void Flush()
    {
        GuardEvent[] pending;
        lock (gate) { pending = [.. raised]; raised.Clear(); }
        foreach (var item in pending) report(item);
    }

    private void Run(IReadOnlyList<GuardTarget> targets, TerminalMemoryLimits setting)
    {
        sampler.Refresh();
        var physical = sampler.PhysicalBytes;
        var perTerminal = setting.PerTerminalBytes(physical);
        var limitsOf = targets.Select(target => setting.LimitFor(target.Terminal, physical)).ToArray();
        var trees = targets.Select(target => (Target: target, Tree: sampler.Tree(target.ShellPid).Where(process => process.Pid != target.ShellPid && process.Pid != OwnPid).ToArray())).ToArray();
        var sums = trees.Select(item => item.Tree.Sum(process => process.Bytes)).ToArray();
        // The host-wide limit and system memory pressure both single out the biggest terminal rather than everyone.
        var biggest = sums.Length == 0 ? -1 : Array.IndexOf(sums, sums.Max());
        var overTotal = setting.TotalMb != TerminalMemoryLimits.NoLimit && sums.Sum() > setting.TotalBytes(physical);
        // Pressure counts only when it is critical and has lasted several samples in a row, so a brief spike during a build ends nothing.
        pressureSamples = sampler.UnderPressure() ? pressureSamples + 1 : 0;
        // Half the default limit at least, so another program's appetite never costs a small terminal its work.
        var pressure = biggest >= 0 && sums[biggest] > 0 && sums[biggest] >= perTerminal / 2 && pressureSamples >= PressureSamples;
        var detail = pressure ? $"{sampler.PressureDetail}, {pressureSamples} samples in a row, this terminal uses {Size(sums[biggest])}" : "";
        lock (gate)
            for (var i = 0; i < trees.Length; i++)
            {
                var (target, tree) = trees[i];
                GuardReason? reason = null;
                var limit = limitsOf[i];
                if (sums[i] > limit)
                    reason = new($"this terminal uses {Size(sums[i])}, over its limit of {Size(limit)}", $"this terminal used {Size(sums[i])}, over its limit of {Size(limit)}");
                else if (i == biggest && overTotal)
                    reason = new($"all terminals use {Size(sums.Sum())}, over their total limit of {Size(setting.TotalBytes(physical))}",
                        $"all terminals used {Size(sums.Sum())}, over their total limit of {Size(setting.TotalBytes(physical))}");
                else if (i == biggest && pressure) reason = new($"the system is nearly out of memory ({detail})", $"the system was nearly out of memory ({detail})");
                Step(target, tree, sums[i], limit, reason, setting);
            }
    }

    private void Step(GuardTarget target, GuardedProcess[] tree, long bytes, long limit, GuardReason? why, TerminalMemoryLimits setting)
    {
        if (!watches.TryGetValue(target.Session, out var watch)) watches[target.Session] = watch = new();
        var now = Clock();
        var over = why is not null;
        var (reason, then) = why ?? default;
        var largest = tree.Length == 0 ? "" : Shown(tree.MaxBy(process => process.Bytes));
        // A terminal without a limit never warns or crosses; it only reports its use.
        watch.Usage = new(bytes, limit, watch.State, largest);
        // A compile is spared by the per-terminal limit until it runs away: far over the limit, or over it for a long time.
        if (bytes > limit) watch.OverSince ??= now; else watch.OverSince = null;
        var runaway = bytes > limit && (bytes > limit * RunawayFactor || now - watch.OverSince >= RunawayAfter);
        switch (watch.State)
        {
            case GuardState.Terminating:
                {
                    if (!over) { Settle(watch); break; }
                    var alive = tree.Any(process => Same(process, watch.Victim));
                    if (alive && now < watch.Deadline) break;
                    if (!alive) { Settle(watch); goto default; }
                    var victim = tree.First(process => Same(process, watch.Victim));
                    killer.Kill(victim);
                    Raise(target, GuardEventKind.Killed, $"tereditor memory guard: killed {Shown(victim)} (pid {victim.Pid}, {Size(victim.Bytes)}) because it did not stop within {setting.GraceSeconds} s and {reason}. {Advice(victim)}",
                        $"Memory guard killed {Shown(victim)} (pid {victim.Pid}, {Size(victim.Bytes)}): it did not stop within {setting.GraceSeconds} s, and {then}");
                    watch.State = GuardState.Killing;
                    break;
                }
            case GuardState.Killing:
                {
                    if (!over) { Settle(watch); break; }
                    // An agent is spared unless it alone is over the limit: ending its subprocesses brings the terminal back under.
                    var rest = tree.Where(process => !setting.Protects(process.Name) && (runaway || !Compiling(process, tree)) && (AgentOf(process) is null || process.Bytes > limit)).ToArray();
                    // Children first, so a parent cannot restart what was just ended.
                    foreach (var process in rest.OrderByDescending(process => process.Pid)) killer.Kill(process);
                    var spared = tree.Length > rest.Length ? $", sparing {string.Join(", ", tree.Except(rest).Select(Shown).Distinct())}" : "";
                    if (rest.Length > 0)
                        Raise(target, GuardEventKind.TreeKilled, $"tereditor memory guard: killed everything below the shell ({rest.Length} processes, {Size(rest.Sum(process => process.Bytes))}{spared}) because {reason} after its largest process was killed",
                            $"Memory guard killed everything below the shell ({rest.Length} processes, {Size(rest.Sum(process => process.Bytes))}{spared}): {then}, even after its largest process was killed");
                    Settle(watch);
                    break;
                }
            default:
                {
                    if (over && Victim(tree, setting, limit, runaway) is { } victim)
                    {
                        killer.Terminate(victim);
                        Raise(target, GuardEventKind.Stopped, $"tereditor memory guard: stopped {Shown(victim)} (pid {victim.Pid}, {Size(victim.Bytes)}) because {reason}. {Advice(victim)}",
                            $"Memory guard stopped {Shown(victim)} (pid {victim.Pid}, {Size(victim.Bytes)}): {then}");
                        watch.State = GuardState.Terminating;
                        watch.Victim = victim;
                        watch.Deadline = now + TimeSpan.FromSeconds(setting.GraceSeconds);
                        watch.ProtectedReported = false;
                    }
                    else if (over)
                    {
                        // The biggest process is protected, or an agent with nothing else to end: only warn, once per episode.
                        watch.State = GuardState.Warned;
                        if (!watch.ProtectedReported)
                        {
                            watch.ProtectedReported = true;
                            var top = tree.MaxBy(process => process.Bytes);
                            var spared = AgentOf(top) is not null ? "is an agent with no subprocess to stop and is under the limit by itself"
                                : !setting.Protects(top.Name) && Compiling(top, tree) ? "is a build tool, spared until it runs away (over twice the limit, or over it for 15 minutes)" : "is protected";
                            Raise(target, GuardEventKind.Protected, $"tereditor memory guard: {target.Name} is over its limit ({reason}), but {largest} {spared}, so tereditor will not stop it",
                                $"Memory guard left {largest} running: {then}, but it {spared}");
                        }
                    }
                    else if (bytes >= limit * WarnAt && watch.State == GuardState.Ok)
                    {
                        watch.State = GuardState.Warned;
                        Raise(target, GuardEventKind.Warned, $"{target.Name} uses {Size(bytes)} of {Size(limit)}: {largest}",
                            $"Memory guard warns: this terminal uses {Size(bytes)} of its {Size(limit)} limit, most of it {largest}");
                    }
                    else if (watch.State == GuardState.Warned && bytes < limit * ClearBelow)
                    {
                        watch.State = GuardState.Ok;
                        watch.ProtectedReported = false;
                    }
                    else if (watch.State == GuardState.Warned && !over) watch.ProtectedReported = false;
                    break;
                }
        }
        watch.Usage = watch.Usage with { State = watch.State };
    }

    private static void Settle(Watch watch) { watch.State = GuardState.Ok; watch.Victim = default; }

    private static bool Same(GuardedProcess left, GuardedProcess right) => left.Pid == right.Pid && left.Started == right.Started && left.Name == right.Name;

    /// <summary>
    /// The process to end: the largest one, unless it is protected (then none). A known agent is what the user works with, so it is
    /// passed over for its heaviest subprocess (a build, a test run, a language server), then for the heaviest other program; it is
    /// ended only as a last resort, when it alone is over the per-terminal <paramref name="limit"/>.
    /// </summary>
    internal static GuardedProcess? Victim(IReadOnlyList<GuardedProcess> tree, TerminalMemoryLimits setting, long limit, bool runaway = false)
    {
        if (tree.Count == 0) return null;
        var ordered = tree.OrderByDescending(process => process.Bytes).ThenBy(process => process.Pid).ToArray();
        var largest = ordered[0];
        if (setting.Protects(largest.Name) || (!runaway && Compiling(largest, tree))) return null;
        // An agent alone over the limit: no subprocess can bring the terminal back under, so it is asked to stop like any other.
        if (AgentOf(largest) is null || largest.Bytes > limit) return largest;
        var below = Descendants(tree, largest.Pid);
        var endable = ordered.Where(process => AgentOf(process) is null && !setting.Protects(process.Name) && (runaway || !Compiling(process, tree))).ToArray();
        return endable.Where(process => below.Contains(process.Pid)).Concat(endable).Cast<GuardedProcess?>().FirstOrDefault()
            ?? (largest.Bytes > limit ? largest : null);
    }

    /// <summary>
    /// Whether a process is a build tool (<see cref="TerminalMemoryLimits.BuildTools"/>), or a java started below gradle: a compile that the
    /// per-terminal limit and system pressure spare unless it runs away.
    /// </summary>
    internal static bool Compiling(GuardedProcess process, IReadOnlyList<GuardedProcess> tree)
    {
        if (TerminalMemoryLimits.IsBuildTool(process.Name)) return true;
        if (!process.Name.Equals("java", StringComparison.OrdinalIgnoreCase)) return false;
        var byPid = tree.GroupBy(item => item.Pid).ToDictionary(group => group.Key, group => group.First());
        for (var parent = process.Parent; byPid.TryGetValue(parent, out var up) && parent != up.Parent; parent = up.Parent)
            if (up.Name.StartsWith("gradle", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string Advice(GuardedProcess process) => $"To keep it running, add {process.Name} to Protected processes in Settings > Processes.";

    private static HashSet<int> Descendants(IReadOnlyList<GuardedProcess> tree, int pid)
    {
        var children = tree.ToLookup(process => process.Parent);
        var found = new HashSet<int>();
        var queue = new Queue<int>([pid]);
        while (queue.Count > 0)
            foreach (var child in children[queue.Dequeue()])
                if (found.Add(child.Pid)) queue.Enqueue(child.Pid);
        return found;
    }

    private void Raise(GuardTarget target, GuardEventKind kind, string text, string banner)
    {
        var item = new GuardEvent(target.Session, kind, text, Wall(), banner);
        events.Enqueue(item);
        while (events.Count > MaxEvents) events.Dequeue();
        raised.Add(item);
    }
}