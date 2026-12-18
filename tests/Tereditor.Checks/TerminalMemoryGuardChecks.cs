using System.Diagnostics;
using System.Text;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;

namespace Tereditor.Checks;

/// <summary>
/// The terminals' memory guard: limit calculation, the per-terminal state machine with a fake clock, sampler and killer (warning, stop,
/// kill, tree kill, protect list, agents, total limit, pressure), the process-tree membership, the settings round trip, one real
/// runaway child process under a small limit and the same in a real PTY terminal whose shell survives.
/// </summary>
internal static class TerminalMemoryGuardChecks
{
    private const long Gb = 1L << 30;

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private sealed class Fake : IGuardSampler, IGuardKiller
    {
        internal readonly Dictionary<int, List<GuardedProcess>> Trees = [];
        internal readonly List<string> Signals = [];
        internal bool ObeysTerminate, Pressure;
        public long PhysicalBytes { get; set; } = 32 * Gb;
        public bool UnderPressure() => Pressure;
        public string PressureDetail => "macOS memory pressure level 4 (critical)";
        public void Refresh() { }
        public IReadOnlyList<GuardedProcess> Tree(int shellPid) => Trees.TryGetValue(shellPid, out var tree) ? [.. tree] : [];
        public void Terminate(GuardedProcess process) { Signals.Add("TERM " + process.Pid); if (ObeysTerminate) Remove(process.Pid); }
        public void Kill(GuardedProcess process) { Signals.Add("KILL " + process.Pid); Remove(process.Pid); }
        private void Remove(int pid) { foreach (var tree in Trees.Values) tree.RemoveAll(process => process.Pid == pid); }
        internal void Set(int shell, params GuardedProcess[] processes) => Trees[shell] = [.. processes];
    }

    private static GuardedProcess P(int pid, string name, double gigabytes, int parent = 10, string? agent = null) => new(pid, name, (long)(gigabytes * Gb), 1, parent, agent);

    private static (TerminalMemoryGuard Guard, Fake Fake, List<GuardEvent> Events, Func<TimeSpan> Now, Action<TimeSpan> Advance) Make(TerminalMemoryLimits limits)
    {
        var fake = new Fake();
        var events = new List<GuardEvent>();
        var now = TimeSpan.Zero;
        var guard = new TerminalMemoryGuard(fake, fake, () => limits, events.Add) { Clock = () => now, OwnPid = 1 };
        return (guard, fake, events, () => now, by => now += by);
    }

    private static TerminalMemoryLimits Limits(int perTerminalMb = 8192, int totalMb = 0, IReadOnlyList<string>? protect = null) =>
        new(true, perTerminalMb, totalMb == 0 ? 1_000_000 : totalMb, 10, protect ?? []);

    internal static async Task Run(string root)
    {
        Defaults();
        PerTerminal();
        await Persisted(Path.Combine(root, "terminal-memory-limits"));
        LimitCalculation();
        AutomaticWording();
        Parsing();
        Membership();
        Transitions();
        await Settings(Path.Combine(root, "terminal-memory"));
        await Notices(Path.Combine(root, "terminal-memory-notices"));
        StatusReport(Path.Combine(root, "terminal-memory-status"));
        await RealProcess();
        await RealTerminal();
    }

    // The guard is off until the user turns it on, in a fresh profile and for a plugin whose settings never named it.
    private static void Defaults()
    {
        Require(!new Tereditor.Plugins.Processes.ProcessesSettings().MemoryGuard, "The memory guard is off by default.");
        var parsed = System.Text.Json.JsonSerializer.Deserialize<Tereditor.Plugins.Processes.ProcessesSettings>("{}", new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = Tereditor.Plugins.Processes.ProcessesContract.Contract.Json[0] });
        Require(parsed is { MemoryGuard: false }, "Settings stored without a memory guard value read as off.");
    }

    // A terminal's own limit replaces the Settings value for that terminal only: a smaller one stops sooner, a larger one later, "no limit" never.
    private static void PerTerminal()
    {
        var a = new Tereditor.Plugins.Api.TerminalRef("/w", "a"); var b = new Tereditor.Plugins.Api.TerminalRef("/w", "b");
        var c = new Tereditor.Plugins.Api.TerminalRef("/w", "c"); var d = new Tereditor.Plugins.Api.TerminalRef("/w", "d");
        var own = new Dictionary<Tereditor.Plugins.Api.TerminalRef, int> { [a] = 2048, [b] = TerminalMemoryLimits.NoLimit, [d] = 16384 };
        var (guard, fake, events, _, _) = Make(Limits() with { Terminals = own });
        GuardTarget[] targets = [new("a", "A", 10, a), new("b", "B", 20, b), new("c", "C", 30, c), new("d", "D", 40, d)];
        fake.Set(10, P(11, "node", 3));
        fake.Set(20, P(21, "node", 20));
        fake.Set(30, P(31, "node", 3));
        fake.Set(40, P(41, "node", 12));
        guard.Tick(targets);
        Require(fake.Signals.SequenceEqual(["TERM 11"]), "Only the terminal over its own 2 GB limit is stopped; the unlimited one, the one under the 8 GB default and the one under its larger own limit are not: " + string.Join(",", fake.Signals));
        Require(guard.UsageOf("a")!.Value.Limit == 2 * Gb && guard.UsageOf("b")!.Value.Limit == TerminalMemoryLimits.NoLimitBytes && guard.UsageOf("c")!.Value.Limit == 8 * Gb && guard.UsageOf("d")!.Value.Limit == 16 * Gb,
            "Each terminal's reading shows its own limit, or the default.");
        Require(events.Count == 1 && events[0].Text.Contains("over its limit of 2 GB", StringComparison.Ordinal), "The notice names the terminal's own limit: " + string.Join("|", events.Select(e => e.Text)));
        Require(TerminalMemoryGuard.Limit(TerminalMemoryLimits.NoLimitBytes) == "no limit" && TerminalMemoryGuard.Limit(8 * Gb) == "8 GB", "An unlimited terminal reads as no limit, never as a huge number.");
        fake.Set(30, P(31, "node", 9));
        guard.Tick(targets);
        Require(fake.Signals.SequenceEqual(["TERM 11", "TERM 31"]), "A terminal without its own limit follows the default: " + string.Join(",", fake.Signals));

        // A limit that is out of range is dropped, so the terminal follows the default again; the total limit can be off, and is not for an unlimited terminal otherwise.
        var parsed = TerminalMemoryLimits.From(0, TerminalMemoryLimits.NoLimit, 10, [], new Dictionary<Tereditor.Plugins.Api.TerminalRef, int> { [a] = 10, [b] = TerminalMemoryLimits.NoLimit });
        Require(parsed.TotalMb == TerminalMemoryLimits.NoLimit && parsed.TotalBytes(32 * Gb) == TerminalMemoryLimits.NoLimitBytes, "The total limit can be turned off.");
        Require(parsed.LimitFor(a, 32 * Gb) == parsed.PerTerminalBytes(32 * Gb) && parsed.LimitFor(b, 32 * Gb) == TerminalMemoryLimits.NoLimitBytes && parsed.LimitFor(null, 32 * Gb) == parsed.PerTerminalBytes(32 * Gb), "An own limit below the minimum falls back to the default.");
        foreach (var total in new[] { 0, TerminalMemoryLimits.NoLimit })
        {
            var (all, fakeAll, _, _, _) = Make(new(true, 8192, total, 10, [], new Dictionary<Tereditor.Plugins.Api.TerminalRef, int> { [b] = TerminalMemoryLimits.NoLimit }));
            fakeAll.Set(20, P(21, "node", 25));
            all.Tick([new("b", "B", 20, b)]);
            Require(fakeAll.Signals.Count == (total == 0 ? 1 : 0), $"The total limit (60% of 32 GB) still applies to a terminal without its own limit unless the user turned it off (total {total}): " + string.Join(",", fakeAll.Signals));
        }
    }

    // The limits live in the plugin's settings, which the host keeps: a terminal's own limit survives a restart and Automatic removes it.
    private static async Task Persisted(string directory)
    {
        var tab = new Tereditor.Plugins.Api.TerminalRef("/w", "tab-1");
        var settings = new Tereditor.Plugins.Processes.ProcessesSettings { MemoryGuard = true, PerTerminalMb = 4096 }.WithTerminalLimit(tab, TerminalMemoryLimits.NoLimit)
            .WithTerminalLimit(new("/w", "tab-2"), 2048);
        var options = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = Tereditor.Plugins.Processes.ProcessesContract.Contract.Json[0], PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        var state = new HostStateStore(directory);
        await state.ChangeAsync([HostStateChange.PluginSettings("processes", System.Text.Json.JsonSerializer.Serialize(settings, options))]);
        var restored = System.Text.Json.JsonSerializer.Deserialize<Tereditor.Plugins.Processes.ProcessesSettings>(new HostStateStore(directory).Current.PluginSettings["processes"].GetRawText(), options)!;
        Require(restored.TerminalLimitOf(tab) == TerminalMemoryLimits.NoLimit && restored.TerminalLimitOf(new("/w", "tab-2")) == 2048 && restored.TerminalLimitOf(new("/w", "other")) == 0 && restored.MemoryGuard,
            "A terminal's own limit, 'no limit' included, is kept by the host across a restart: " + System.Text.Json.JsonSerializer.Serialize(restored, options));
        var cleared = restored.WithTerminalLimit(tab, 0);
        Require(cleared.TerminalLimitOf(tab) == 0 && cleared.TerminalLimits.Length == 1, "Automatic removes the terminal's own limit and keeps the others.");
    }

    // Settings and the status tool name the automatic limits in this machine's real numbers, from the code that enforces them; a bound that applies
    // is said in words. Unknown memory (0) has no wording rather than a guess.
    private static void AutomaticWording()
    {
        (double Gigabytes, string PerTerminal, string Total)[] sizes =
        [
            (2, "4 GB, the minimum (a third of 2 GB is only 0.7 GB)", "1.2 GB (60% of 2 GB)"),
            (8, "4 GB, the minimum (a third of 8 GB is only 2.7 GB)", "4.8 GB (60% of 8 GB)"),
            (12, "4 GB (a third of 12 GB)", "7.2 GB (60% of 12 GB)"),
            (15.5, "5.2 GB (a third of 15.5 GB)", "9.3 GB (60% of 15.5 GB)"),
            (24, "8 GB (a third of 24 GB)", "14 GB (60% of 24 GB)"),
            (96, "32 GB (a third of 96 GB)", "58 GB (60% of 96 GB)"),
            (128, "32 GB, the maximum (a third of 128 GB would be 43 GB)", "77 GB (60% of 128 GB)")
        ];
        foreach (var (gigabytes, perTerminal, total) in sizes)
        {
            var physical = (long)(gigabytes * Gb);
            var said = TerminalMemoryLimits.DescribeAutomaticPerTerminal(physical);
            Require(said == perTerminal, $"On {gigabytes} GiB the automatic per-terminal limit reads '{perTerminal}', got '{said}'.");
            Require(said!.StartsWith(TerminalMemoryGuard.Size(TerminalMemoryLimits.Default.PerTerminalBytes(physical)) + " ", StringComparison.Ordinal) ||
                said.StartsWith(TerminalMemoryGuard.Size(TerminalMemoryLimits.Default.PerTerminalBytes(physical)) + ",", StringComparison.Ordinal), "The wording leads with the limit the guard enforces: " + said);
            var saidTotal = TerminalMemoryLimits.DescribeAutomaticTotal(physical);
            Require(saidTotal == total && saidTotal.StartsWith(TerminalMemoryGuard.Size(TerminalMemoryLimits.Default.TotalBytes(physical)) + " ", StringComparison.Ordinal),
                $"On {gigabytes} GiB the automatic total limit reads '{total}', got '{saidTotal}'.");
        }
        Require(TerminalMemoryLimits.DescribeAutomaticPerTerminal(0) is null && TerminalMemoryLimits.DescribeAutomaticTotal(0) is null, "Unknown memory has no wording, never a guess.");

        // The code-intelligence budget says how the host's memory gave it, in the MiB its own setting uses.
        Require(Tereditor.Host.Core.Language.LanguageServerLimits.DescribeAutomaticBudget(24 * Gb) == "30% of 24,576\u00A0MiB", "On 24 GiB the budget is 30% of it.");
        Require(Tereditor.Host.Core.Language.LanguageServerLimits.DescribeAutomaticBudget(8 * Gb) == "the minimum, since 30% of 8,192\u00A0MiB is only 2,457\u00A0MiB", "On 8 GiB the 3 GiB minimum applies and says so.");
        Require(Tereditor.Host.Core.Language.LanguageServerLimits.DescribeAutomaticBudget(128 * Gb) == "the maximum, since 30% of 131,072\u00A0MiB would be 39,321\u00A0MiB", "On 128 GiB the 24 GiB maximum applies and says so.");
        Require(Tereditor.Host.Core.Language.LanguageServerLimits.DescribeAutomaticBudget(0) is null, "Unknown memory gives no budget wording.");
        Console.WriteLine("PASS terminal memory wording: the automatic limits name the real number on 2 to 128 GiB, and both bounds are said in words");
    }

    private static void LimitCalculation()
    {
        Require(TerminalMemoryLimits.AutomaticPerTerminal(4 * Gb) == 4 * Gb, "A small machine is bounded to 4 GiB per terminal.");
        Require(TerminalMemoryLimits.AutomaticPerTerminal(24 * Gb) == 8 * Gb, "A third of 24 GiB is 8 GiB.");
        Require(TerminalMemoryLimits.AutomaticPerTerminal(48 * Gb) == 16 * Gb, "A third of 48 GiB is 16 GiB.");
        Require(TerminalMemoryLimits.AutomaticPerTerminal(512 * Gb) == 32 * Gb, "A big machine is bounded to 32 GiB per terminal.");
        Require(TerminalMemoryLimits.AutomaticTotal(10 * Gb) == 6 * Gb, "The total limit is 60% of physical memory.");
        Require(TerminalMemoryLimits.Default.PerTerminalBytes(24 * Gb) == 8 * Gb && TerminalMemoryLimits.Default.TotalBytes(10 * Gb) == 6 * Gb, "Zero means automatic.");
        var fixedLimits = TerminalMemoryLimits.From(100, 2048, 10, []);
        Require(fixedLimits.PerTerminalBytes(64 * Gb) == 100L << 20 && fixedLimits.TotalBytes(64 * Gb) == 2 * Gb, "A fixed value wins over the automatic one.");
        Require(TerminalMemoryGuard.Size((long)(7.9 * Gb)) == "7.9 GB" && TerminalMemoryGuard.Size(8 * Gb) == "8 GB" && TerminalMemoryGuard.Size((long)(12.3 * Gb)) == "12 GB", "Sizes read like '7.9 GB', '8 GB'.");
    }

    private static void Parsing()
    {
        var parsed = TerminalMemoryLimits.From(4096, 0, 3, ["Postgres", " mysqld ", "postgres"]);
        Require(parsed.Enabled && parsed.PerTerminalMb == 4096 && parsed.GraceSeconds == 3 && parsed.Protect.SequenceEqual(["Postgres", "mysqld"]), "The limits were not built from the plugin's settings: " + parsed);
        Require(parsed.Protects("POSTGRES") && !parsed.Protects("node"), "The protect list compares names without case.");
        // A hand-edited value out of range never stops the guard: it falls back to automatic, the default grace, or is dropped.
        var odd = TerminalMemoryLimits.From(10, -5, 0, ["a/b", "", "ok"]);
        Require(odd.PerTerminalMb == 0 && odd.TotalMb == 0 && odd.GraceSeconds == TerminalMemoryLimits.DefaultGraceSeconds && odd.Protect.SequenceEqual(["ok"]), "Out-of-range values fall back: " + odd);
        Require(TerminalMemoryLimits.From(0, 0, TerminalMemoryLimits.DefaultGraceSeconds, []) is { Enabled: true, PerTerminalMb: 0, TotalMb: 0, GraceSeconds: TerminalMemoryLimits.DefaultGraceSeconds, Protect.Count: 0 } && TerminalMemoryLimits.Default.Enabled, "No values means the defaults, on.");
    }

    private static void Membership()
    {
        static ProcessEntry E(int pid, int ppid, long group, string name = "x") => new(pid, ppid, group, name, 1);
        // macOS: terminal devices. A build server that was reparented to init keeps the terminal and is still the terminal's.
        var table = new[] { E(1, 0, 0), E(10, 1, 55, "zsh"), E(11, 10, 55), E(12, 11, 55), E(99, 1, 55, "VBCSCompiler"), E(100, 1, 0), E(101, 100, 77) };
        Require(ProcessEntries.Members(table, 10).Select(entry => entry.Pid).Order().SequenceEqual([11, 12, 99]), "A terminal's processes are its descendants and the processes on its terminal.");
        // Linux: the group is a session id, claimed only by a shell that leads its own session.
        var sessions = new[] { E(1, 0, 1), E(10, 1, 10), E(11, 10, 10), E(98, 1, 10), E(50, 1, 50), E(51, 50, 50), E(20, 1, 1) };
        Require(ProcessEntries.Members(sessions, 10, sessionIds: true).Select(entry => entry.Pid).Order().SequenceEqual([11, 98]), "Linux claims the shell's own session.");
        Require(ProcessEntries.Members(sessions, 20, sessionIds: true).Count == 0, "A shell that does not lead its session claims no session, or the host's own processes would join.");
        var stat = ProcessEntries.ParseLinuxStat(42, "42 (tmux: server (x)) S 7 42 42 0 -1 4194560 100 0 0 0 1 2 0 0 20 0 1 0 987654 1000 100 18446744073709551615");
        Require(stat is { Pid: 42, Ppid: 7, Group: 42, Name: "tmux: server (x)", Started: 987654 }, "Parsing /proc stat with parentheses in the name: " + stat);
        if (OperatingSystem.IsWindows()) return;
        var own = ProcessEntries.Read().FirstOrDefault(entry => entry.Pid == Environment.ProcessId);
        Require(own.Pid == Environment.ProcessId, "The sampler does not see this process.");
        var parent = RunText("ps", "-o", "ppid=", "-p", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Require(own.Ppid.ToString(System.Globalization.CultureInfo.InvariantCulture) == parent.Trim(), $"The parent pid {own.Ppid} read natively differs from ps's {parent.Trim()}.");
        Require(own.Name.Length > 0 && own.Started > 0, "The sampler reads no name or start time.");
        Require(ProcessEntries.Bytes(Environment.ProcessId) is > 10_000_000, "The sampler reads no memory for this process.");
    }

    private static string RunText(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }

    private static void Transitions()
    {
        // Warning: once per crossing of 80%, silent again below 70%, and again on the next crossing.
        {
            var (guard, fake, events, _, _) = Make(Limits());
            GuardTarget[] targets = [new("s", "Terminal in app", 10)];
            fake.Set(10, P(10, "zsh", 0.1), P(11, "node", 3));
            guard.Tick(targets);
            Require(events.Count == 0 && guard.UsageOf("s") is { State: GuardState.Ok }, "Under 80% nothing is said.");
            fake.Set(10, P(11, "node", 7.9));
            guard.Tick(targets); guard.Tick(targets);
            Require(events is [{ Kind: GuardEventKind.Warned, Text: "Terminal in app uses 7.9 GB of 8 GB: node" }], "The warning is one line naming the terminal and the largest process: " + string.Join("|", events.Select(e => e.Text)));
            Require(events[0].Banner == "Memory guard warns: this terminal uses 7.9 GB of its 8 GB limit, most of it node", "The warning's banner line: " + events[0].Banner);
            Require(guard.UsageOf("s") is { State: GuardState.Warned, Bytes: > 0 } warned && warned.Limit == 8 * Gb, "The usage shows the warned state against the limit.");
            fake.Set(10, P(11, "node", 6.0));
            guard.Tick(targets);
            Require(guard.UsageOf("s")!.Value.State == GuardState.Warned, "Between 70% and 80% the warning stays (hysteresis).");
            fake.Set(10, P(11, "node", 2));
            guard.Tick(targets);
            Require(guard.UsageOf("s")!.Value.State == GuardState.Ok, "Under 70% the terminal is Ok again.");
            fake.Set(10, P(11, "node", 7));
            guard.Tick(targets);
            Require(events.Count == 2, "A new crossing warns again.");
            Require(fake.Signals.Count == 0, "A warning ends nothing.");
        }
        // Over the limit: the largest process is asked to stop, killed after the grace, the shell is never touched.
        {
            var (guard, fake, events, _, advance) = Make(Limits());
            GuardTarget[] targets = [new("s", "Terminal in app", 10)];
            fake.Set(10, P(10, "zsh", 9.5), P(11, "node", 9.2), P(12, "git", 0.5));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "The largest descendant, not the shell, is asked to stop: " + string.Join(",", fake.Signals));
            Require(events[0].Text == "tereditor memory guard: stopped node (pid 11, 9.2 GB) because this terminal uses 9.7 GB, over its limit of 8 GB. To keep it running, add node to Protected processes in Settings > Processes.", "The notice text: " + events[0].Text);
            Require(events[0].Banner == "Memory guard stopped node (pid 11, 9.2 GB): this terminal used 9.7 GB, over its limit of 8 GB", "The banner line: " + events[0].Banner);
            Require(guard.UsageOf("s")!.Value.State == GuardState.Terminating, "The terminal is Terminating.");
            advance(TimeSpan.FromSeconds(9)); guard.Tick(targets);
            Require(fake.Signals.Count == 1, "Nothing more happens within the grace period.");
            advance(TimeSpan.FromSeconds(2)); guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11", "KILL 11"]) && events[1].Kind == GuardEventKind.Killed && guard.UsageOf("s")!.Value.State == GuardState.Killing, "After the grace the process is killed: " + string.Join(",", fake.Signals));
            Require(events[1].Text.StartsWith("tereditor memory guard: killed node (pid 11, 9.2 GB) because it did not stop within 10 s and this terminal uses", StringComparison.Ordinal), "The kill notice says who and why: " + events[1].Text);
            Require(events[1].Banner.StartsWith("Memory guard killed node (pid 11, 9.2 GB): it did not stop within 10 s, and this terminal used", StringComparison.Ordinal), "The kill's banner line: " + events[1].Banner);
            guard.Tick(targets);
            Require(guard.UsageOf("s")!.Value.State == GuardState.Ok && fake.Signals.Count == 2, "Once under the limit the terminal is Ok and the rest is left alone.");
        }
        // A process that obeys the stop request is not killed.
        {
            var (guard, fake, _, _, advance) = Make(Limits());
            fake.ObeysTerminate = true;
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "node", 9));
            guard.Tick(targets); advance(TimeSpan.FromSeconds(30)); guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]) && guard.UsageOf("s")!.Value.State == GuardState.Ok, "A process that exits when asked is not killed.");
        }
        // Still over a cycle after the kill: everything below the shell goes, except protected programs.
        {
            var (guard, fake, events, _, advance) = Make(Limits(protect: ["postgres"]));
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "node", 5), P(12, "ruby", 4.5), P(13, "cc", 4), P(14, "postgres", 1));
            guard.Tick(targets);
            advance(TimeSpan.FromSeconds(11)); guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11", "KILL 11"]), "First the largest: " + string.Join(",", fake.Signals));
            guard.Tick(targets);
            Require(events.Last().Kind == GuardEventKind.TreeKilled && fake.Signals.Contains("KILL 12") && fake.Signals.Contains("KILL 13") && !fake.Signals.Contains("KILL 14"), "The rest of the tree is killed, the protected program is not: " + string.Join(",", fake.Signals));
        }
        // Protect list: the biggest process is protected, so it is only warned about, once.
        {
            var (guard, fake, events, _, advance) = Make(Limits(protect: ["Postgres"]));
            GuardTarget[] targets = [new("s", "Database", 10)];
            fake.Set(10, P(11, "postgres", 9), P(12, "node", 1));
            guard.Tick(targets); guard.Tick(targets); advance(TimeSpan.FromMinutes(5)); guard.Tick(targets);
            Require(fake.Signals.Count == 0 && events is [{ Kind: GuardEventKind.Protected }], "A protected program is never ended and the warning is not repeated: " + string.Join(",", fake.Signals));
        }
        // Agents: the agent's heaviest subprocess is stopped, before any other program and never the agent while one is left.
        {
            var (guard, fake, events, _, _) = Make(Limits(perTerminalMb: 4096));
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "claude", 3), P(12, "python", 2), P(13, "make", 0.5, parent: 11), P(14, "tsc", 1, parent: 13));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 14"]), "The agent's heaviest descendant is stopped, not the agent or an unrelated program: " + string.Join(",", fake.Signals));
            Require(events[0].Text.StartsWith("tereditor memory guard: stopped tsc (pid 14, 1 GB) because", StringComparison.Ordinal), "The notice names the subprocess: " + events[0].Text);
        }
        {
            var (guard, fake, _, _, _) = Make(Limits());
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "claude", 7), P(12, "node", 1.5, parent: 11));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 12"]), "An agent far larger than its subprocess is still passed over while a subprocess is left: " + string.Join(",", fake.Signals));
        }
        // Last resort: an agent alone over the limit is ended; a native Claude Code is recognised by its version-named binary.
        {
            var (guard, fake, events, _, _) = Make(Limits(perTerminalMb: 4096));
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "2.1.323", 5, agent: "claude"));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]) && events[0].Text.StartsWith("tereditor memory guard: stopped claude (pid 11, 5 GB)", StringComparison.Ordinal), "An agent alone over the limit is ended, named as the user knows it: " + string.Join(",", events.Select(e => e.Text)));
        }
        // An agent over the limit by itself is asked to stop at once: ending its small subprocess could not help.
        {
            var (guard, fake, _, _, _) = Make(Limits());
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "claude", 9), P(12, "node", 0.1, parent: 11));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "An agent alone over the limit gets the stop request, not a later tree kill: " + string.Join(",", fake.Signals));
        }
        // An agent under the limit by itself with nothing else to end is only warned about, once.
        {
            var (guard, fake, events, _, _) = Make(Limits(perTerminalMb: 4096, protect: ["postgres"]));
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "claude", 3.5), P(12, "postgres", 1));
            guard.Tick(targets); guard.Tick(targets);
            Require(fake.Signals.Count == 0 && events is [{ Kind: GuardEventKind.Protected }] && events[0].Text.Contains("claude is an agent", StringComparison.Ordinal), "An agent under the limit is not ended: " + string.Join("|", events.Select(e => e.Text)));
        }
        // The tree kill spares an agent that is under the limit by itself.
        {
            var (guard, fake, events, _, advance) = Make(Limits(perTerminalMb: 4096));
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, P(11, "claude", 3), P(12, "node", 3, parent: 11), P(13, "cc", 2, parent: 11));
            guard.Tick(targets);
            advance(TimeSpan.FromSeconds(11)); guard.Tick(targets);
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 12", "KILL 12", "KILL 13"]) && events.Last() is { Kind: GuardEventKind.TreeKilled } last && last.Text.Contains("sparing claude", StringComparison.Ordinal), "The agent survives the tree kill: " + string.Join(",", fake.Signals) + " " + events.Last().Text);
        }
        Require(TerminalMemoryGuard.AgentOf("2.1.323", "/Users/u/.local/share/claude/versions/2.1.323") == "claude" && TerminalMemoryGuard.AgentOf("codex", null) == "codex"
            && TerminalMemoryGuard.AgentOf("node", "/usr/local/bin/node") is null && TerminalMemoryGuard.AgentOf("x", "/home/u/.local/share/claude/versions/2.0.1 (deleted)") == "claude", "Agents are recognized by name or executable path.");
        Require(TerminalMemoryGuard.AgentOf("pi", null) == "pi" && TerminalMemoryGuard.AgentOf("x", "/Users/u/.local/bin/pi") == "pi" && TerminalMemoryGuard.AgentOf("goose", null) == "goose"
            && TerminalMemoryGuard.AgentOf("x", @"C:\Users\u\goose-package\goose.exe") == "goose" && TerminalMemoryGuard.AgentOf("pip", "/usr/bin/pip") is null, "Pi and the ACP registry's goose are agents too, by name or executable path.");
        // Pi in a terminal is spared like Claude Code: its build is stopped, not Pi.
        {
            var (guard, fake, _, _, _) = Make(Limits(perTerminalMb: 4096));
            fake.Set(10, P(11, "pi", 3), P(12, "make", 2, parent: 11));
            guard.Tick([new("s", "t", 10)]);
            Require(fake.Signals.SequenceEqual(["TERM 12"]), "Pi's subprocess is stopped, not Pi: " + string.Join(",", fake.Signals));
        }
        // The host's own pid and a pid below another terminal are never victims of this terminal.
        {
            var (guard, fake, _, _, _) = Make(Limits(perTerminalMb: 4096));
            fake.Set(10, P(1, "tereditor", 20), P(11, "node", 5));
            guard.Tick([new("s", "t", 10)]);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "The host process is never a victim: " + string.Join(",", fake.Signals));
        }
        // Total limit: the biggest terminal pays, not everyone.
        {
            var (guard, fake, events, _, _) = Make(Limits(totalMb: 8192));
            GuardTarget[] targets = [new("a", "A", 10), new("b", "B", 20)];
            fake.Set(10, P(11, "node", 4));
            fake.Set(20, P(21, "java", 5));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 21"]) && events[0].Text.Contains("all terminals use 9 GB, over their total limit of 8 GB", StringComparison.Ordinal), "The biggest terminal's biggest process is stopped: " + string.Join(",", fake.Signals));
        }
        // System memory pressure: only a terminal using at least half its limit is touched, and only after a sustained critical signal.
        {
            var (guard, fake, events, _, _) = Make(Limits());
            fake.Pressure = true;
            GuardTarget[] targets = [new("a", "A", 10)];
            fake.Set(10, P(11, "vim", 0.6));
            for (var i = 0; i < 2 * TerminalMemoryGuard.PressureSamples; i++) guard.Tick(targets);
            Require(fake.Signals.Count == 0, "Pressure alone does not end a small program.");
            fake.Set(10, P(11, "node", 5));
            fake.Pressure = false; guard.Tick(targets); fake.Pressure = true;
            for (var i = 0; i < TerminalMemoryGuard.PressureSamples - 1; i++) guard.Tick(targets);
            Require(fake.Signals.Count == 0, "A pressure signal that has not lasted several samples ends nothing: " + string.Join(",", fake.Signals));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]) && events.Last().Text.Contains("because the system is nearly out of memory (macOS memory pressure level 4 (critical), 5 samples in a row, this terminal uses 5 GB)", StringComparison.Ordinal), "Sustained pressure ends the biggest offender: " + string.Join(",", events.Select(e => e.Text)));
            Require(events.Last().Banner == "Memory guard stopped node (pid 11, 5 GB): the system was nearly out of memory (macOS memory pressure level 4 (critical), 5 samples in a row, this terminal uses 5 GB)", "The pressure banner line: " + events.Last().Banner);
        }
        // Build tools are spared by the per-terminal limit and by pressure until they run away; the user's own list adds to them.
        {
            var (guard, fake, events, _, advance) = Make(Limits());
            GuardTarget[] targets = [new("a", "A", 10)];
            fake.Set(10, P(11, "csc", 9), P(12, "git", 0.2));
            guard.Tick(targets);
            Require(fake.Signals.Count == 0 && events.Single().Kind == GuardEventKind.Protected && events[0].Text.Contains("csc is a build tool", StringComparison.Ordinal), "A compiler over the limit is only warned about: " + string.Join(",", events.Select(e => e.Text)));
            advance(TimeSpan.FromMinutes(14)); guard.Tick(targets);
            Require(fake.Signals.Count == 0, "A compiler over the limit for under 15 minutes is spared.");
            advance(TimeSpan.FromMinutes(2)); guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "A compiler over the limit for 15 minutes is a runaway: " + string.Join(",", fake.Signals));
        }
        {
            var (guard, fake, _, _, _) = Make(Limits());
            GuardTarget[] targets = [new("a", "A", 10)];
            fake.Set(10, P(11, "dotnet", 17), P(12, "git", 0.2));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "A compiler over twice the limit is a runaway: " + string.Join(",", fake.Signals));
        }
        {
            var (guard, fake, events, _, _) = Make(Limits());
            fake.Pressure = true;
            GuardTarget[] targets = [new("a", "A", 10)];
            fake.Set(10, P(11, "VBCSCompiler", 5));
            for (var i = 0; i < 2 * TerminalMemoryGuard.PressureSamples; i++) guard.Tick(targets);
            Require(fake.Signals.Count == 0 && events.All(e => e.Kind != GuardEventKind.Stopped), "Pressure does not end a compiler: " + string.Join(",", fake.Signals));
        }
        {
            var (guard, fake, _, _, _) = Make(Limits());
            GuardTarget[] targets = [new("a", "A", 10)];
            fake.Set(10, P(11, "java", 9, parent: 12), P(12, "gradle", 0.1), P(13, "git", 0.2));
            guard.Tick(targets);
            Require(fake.Signals.Count == 0, "A java below gradle is a build.");
            fake.Set(10, P(11, "java", 9), P(13, "git", 0.2));
            guard.Tick(targets);
            Require(fake.Signals.SequenceEqual(["TERM 11"]), "Any other java is stopped: " + string.Join(",", fake.Signals));
        }
        Require(TerminalMemoryLimits.IsBuildTool("MSBuild.exe") && TerminalMemoryLimits.IsBuildTool("cargo") && !TerminalMemoryLimits.IsBuildTool("node"), "Build tool names ignore case and .exe.");
        // Off: nothing is sampled or ended.
        {
            var fake = new Fake();
            var guard = new TerminalMemoryGuard(fake, fake, () => TerminalMemoryLimits.Default with { Enabled = false }, _ => { });
            fake.Set(10, P(11, "node", 99));
            guard.Tick([new("s", "t", 10)]);
            Require(fake.Signals.Count == 0 && guard.UsageOf("s") is null, "A disabled guard does nothing.");
        }
        // A pid that was reused is not the sampled process.
        {
            var (guard, fake, _, _, advance) = Make(Limits());
            GuardTarget[] targets = [new("s", "t", 10)];
            fake.Set(10, new GuardedProcess(11, "node", 9 * Gb, 1));
            guard.Tick(targets);
            fake.Set(10, new GuardedProcess(11, "other", 9 * Gb, 2));
            advance(TimeSpan.FromSeconds(11)); guard.Tick(targets);
            Require(!fake.Signals.Take(1).Contains("KILL 11") && fake.Signals.Count(signal => signal.StartsWith("KILL", StringComparison.Ordinal)) == 0, "A reused pid is not killed as the victim: " + string.Join(",", fake.Signals));
        }
    }

    // The old host setting moves into the Processes plugin's settings once; a value the plugin already has wins, and the old key leaves the file.
    private static async Task Settings(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "state.json");
        var old = """{"enabled":false,"perTerminalMb":4096,"totalMb":16384,"graceSeconds":3,"protect":["postgres"]}""";
        File.WriteAllText(file, new System.Text.Json.Nodes.JsonObject { ["Settings"] = new System.Text.Json.Nodes.JsonObject { ["TerminalMemory"] = old } }.ToJsonString());
        var state = new HostStateStore(directory);
        var moved = state.Current.PluginSettings["processes"];
        Require(!moved.GetProperty("memoryGuard").GetBoolean() && moved.GetProperty("perTerminalMb").GetInt32() == 4096 && moved.GetProperty("totalMb").GetInt32() == 16384
            && moved.GetProperty("graceSeconds").GetInt32() == 3 && moved.GetProperty("protect")[0].GetString() == "postgres", "The old setting did not move into the plugin's settings: " + moved);
        Require(!File.ReadAllText(file).Contains("TerminalMemory", StringComparison.Ordinal), "The old key left the file in the same save.");
        Require(new HostStateStore(directory).Current.PluginSettings["processes"].GetProperty("perTerminalMb").GetInt32() == 4096, "The moved values survive a restart.");

        var kept = Path.Combine(directory, "kept");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "state.json"), new System.Text.Json.Nodes.JsonObject
        {
            ["Settings"] = new System.Text.Json.Nodes.JsonObject { ["TerminalMemory"] = old },
            ["PluginSettings"] = new System.Text.Json.Nodes.JsonObject { ["processes"] = new System.Text.Json.Nodes.JsonObject { ["perTerminalMb"] = 2048, ["enabled"] = true } }
        }.ToJsonString());
        var explicitState = new HostStateStore(kept).Current.PluginSettings["processes"];
        Require(explicitState.GetProperty("perTerminalMb").GetInt32() == 2048 && explicitState.GetProperty("totalMb").GetInt32() == 16384 && explicitState.GetProperty("enabled").GetBoolean(),
            "A value the plugin already has wins; the others still move: " + explicitState);

        var defaults = Path.Combine(directory, "defaults");
        Directory.CreateDirectory(defaults);
        File.WriteAllText(Path.Combine(defaults, "state.json"), """{"Settings":{"TerminalMemory":""}}""");
        Require(!new HostStateStore(defaults).Current.PluginSettings.ContainsKey("processes"), "An empty old setting (the defaults) adds nothing.");
        Require(!File.ReadAllText(Path.Combine(defaults, "state.json")).Contains("TerminalMemory", StringComparison.Ordinal), "The empty old key leaves the file too.");
        try { await state.ChangeAsync([HostStateChange.Setting("terminal-memory", "{}")]); Require(false, "The retired setting was accepted."); }
        catch (ArgumentException) { }
    }

    // The tab's banner in the shared state: notices collapse, a dismissal clears what the client saw for every client, a newer notice
    // survives a stale dismissal, the next notice shows the banner again counting from one, and an ended terminal takes its banner along.
    private static async Task Notices(string directory)
    {
        var state = new HostStateStore(directory);
        var tab = new Tereditor.Plugins.Api.TerminalRef(directory, "guard-tab");
        var other = new Tereditor.Plugins.Api.TerminalRef(directory, "other-tab");
        GuardEvent Stop(int pid) => new("s", GuardEventKind.Stopped, $"tereditor memory guard: stopped cc (pid {pid}, 1 GB) because the system is under memory pressure",
            DateTimeOffset.UtcNow, $"Memory guard stopped cc (pid {pid}, 1 GB): the system was under memory pressure");
        TerminalGuardNotice? Of(Tereditor.Plugins.Api.TerminalRef terminal) => state.Current.GuardNotices.SingleOrDefault(notice => notice.Terminal == terminal);
        state.NoteGuard(tab, Stop(1));
        Require(Of(tab) is { Count: 1, Text: "Memory guard stopped cc (pid 1, 1 GB): the system was under memory pressure", Lines.Count: 1 }, "One notice is the banner as it is.");
        state.NoteGuard(tab, Stop(2));
        state.NoteGuard(tab, Stop(3));
        state.NoteGuard(other, Stop(4));
        Require(Of(tab) is { Count: 3, Lines.Count: 3 } three && three.Text == "Memory guard stopped 3 processes in this terminal. Latest: stopped cc (pid 3, 1 GB): the system was under memory pressure"
            && Of(other) is { Count: 1 }, "Repeated notices collapse per tab: " + Of(tab)?.Text);
        for (var pid = 5; pid < 5 + TerminalGuardNotice.MaxLines; pid++) state.NoteGuard(tab, Stop(pid));
        Require(Of(tab) is { Count: 3 + TerminalGuardNotice.MaxLines } many && many.Lines.Count == TerminalGuardNotice.MaxLines && many.Lines[^1].Contains("pid 24,", StringComparison.Ordinal),
            "The list keeps the newest notices and the count keeps them all.");
        var seen = Of(tab)!.Sequence;
        state.NoteGuard(tab, Stop(99));
        await state.ChangeAsync([HostStateChange.DismissGuardNotice(tab, seen)]);
        Require(Of(tab) is { Sequence: > 0 } kept && kept.Sequence > seen, "A dismissal of an older notice keeps the newer one the client has not shown.");
        await state.ChangeAsync([HostStateChange.DismissGuardNotice(tab, Of(tab)!.Sequence)]);
        Require(Of(tab) is null && Of(other) is not null, "A dismissal clears that tab's banner only.");
        state.NoteGuard(tab, Stop(100));
        Require(Of(tab) is { Count: 1, Lines.Count: 1 }, "A new action after a dismissal shows the banner again, counting from one.");
        state.NoteGuard(tab, new("s", GuardEventKind.Warned, "tereditor memory guard: cc uses 1 GB", DateTimeOffset.UtcNow, "Memory guard warns: cc uses 1 GB"));
        Require(Of(tab) is { Count: 1, Lines.Count: 2, Text: "Memory guard warns: cc uses 1 GB" }, "A warning shows but does not count as a stop.");
        state.NoteGuard(tab, null);
        Require(Of(tab) is null, "An ended terminal takes its banner along.");
        Require(!File.ReadAllText(Path.Combine(directory, "state.json")).Contains("Memory guard", StringComparison.Ordinal), "Guard notices are never persisted.");
    }

    // The status tool's answer (the Processes plugin's processes_status): limits, each terminal against its limit and the events, which a log file
    // keeps past a restart and a closed terminal; only the guard's own terminals appear and nothing like a command line.
    private static void StatusReport(string directory)
    {
        Directory.CreateDirectory(directory);
        var saved = GuardEventLog.Path;
        GuardEventLog.Path = Path.Combine(directory, "logs", "memory-guard.log");
        try
        {
            var (guard, fake, events, _, _) = Make(Limits(perTerminalMb: 4096));
            GuardTarget[] targets = [new("a", "Terminal in app", 10), new("b", "Terminal in other", 20)];
            fake.Set(10, P(11, "mongod", 5, parent: 10));
            fake.Set(20, P(21, "node", 1, parent: 20));
            guard.Tick(targets);
            Require(events.Single().Kind == GuardEventKind.Stopped, "The runaway mongod was stopped: " + string.Join(",", events.Select(e => e.Text)));
            var app = new Tereditor.Plugins.Api.TerminalRef("/work/app", "t1");
            var other = new Tereditor.Plugins.Api.TerminalRef("/work/other", "t2");
            GuardEventLog.Append(events.Single(), "Terminal in app", app.WorkspaceId);
            // A restarted host has no memory of the event: the file answers.
            var persisted = GuardEventLog.Recent(TerminalMemoryReport.MaxEvents);
            Require(persisted.Count == 1 && persisted[0] is { Kind: "Stopped", Terminal: "Terminal in app", Workspace: "/work/app" } first && first.Text == events.Single().Text, "The event is read back from the log file.");

            var terminals = new[] { new GuardTerminal("Terminal in app", app, guard.UsageOf("a")), new GuardTerminal("Terminal in other", other, guard.UsageOf("b")) };
            var text = TerminalMemoryReport.Build(true, Limits(perTerminalMb: 4096), 24 * Gb, terminals, persisted, "/work/app");
            using var document = System.Text.Json.JsonDocument.Parse(text);
            var root = document.RootElement;
            Require(root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(["eventLog", "events", "guard", "terminals", "workspace"]), "The report has only its documented parts: " + text);
            var settings = root.GetProperty("guard");
            Require(settings.GetProperty("on").GetBoolean() && settings.GetProperty("physical").GetString() == "24 GB" && settings.GetProperty("perTerminalLimit").GetString() == "4 GB"
                && settings.GetProperty("totalLimit").GetString() == "977 GB" && settings.GetProperty("graceSeconds").GetInt32() == 10 && settings.GetProperty("protect").GetArrayLength() == 0, "The guard's switch and limits: " + settings);
            Require(!settings.TryGetProperty("perTerminalAutomatic", out _) && !settings.TryGetProperty("totalAutomatic", out _), "Fixed limits carry no automatic wording: " + settings);
            using (var automatic = System.Text.Json.JsonDocument.Parse(TerminalMemoryReport.Build(true, TerminalMemoryLimits.Default, 24 * Gb, terminals, persisted, null)))
            {
                var guardFacts = automatic.RootElement.GetProperty("guard");
                Require(guardFacts.GetProperty("perTerminalLimit").GetString() == "8 GB" && guardFacts.GetProperty("perTerminalAutomatic").GetString() == "8 GB (a third of 24 GB)"
                    && guardFacts.GetProperty("totalAutomatic").GetString() == "14 GB (60% of 24 GB)", "Automatic limits tell an agent how this machine's memory gave them: " + guardFacts);
            }
            var listed = root.GetProperty("terminals").EnumerateArray().ToArray();
            Require(listed.Length == 2 && listed[0].GetProperty("name").GetString() == "Terminal in app" && listed[0].GetProperty("here").GetBoolean() && !listed[1].GetProperty("here").GetBoolean()
                && listed[0].GetProperty("used").GetString() == "5 GB" && listed[0].GetProperty("limit").GetString() == "4 GB" && listed[0].GetProperty("state").GetString() == "Terminating" && listed[0].GetProperty("largest").GetString() == "mongod"
                && listed[1].GetProperty("state").GetString() == "Ok", "Each terminal against its limit with the guard state and its largest program: " + text);
            var allowed = new[] { "name", "workspace", "here", "used", "limit", "state", "largest" };
            Require(listed.All(item => item.EnumerateObject().All(property => allowed.Contains(property.Name))), "A terminal carries no process list, command line or environment.");
            var event0 = root.GetProperty("events")[0];
            Require(event0.GetProperty("kind").GetString() == "Stopped" && event0.GetProperty("text").GetString()!.Contains("stopped mongod (pid 11, 5 GB)", StringComparison.Ordinal)
                && event0.GetProperty("terminal").GetString() == "Terminal in app", "The event names the program, its pid and size: " + event0);

            // Off, the guard shows no terminal, but what it did earlier is still there to read.
            using var off = System.Text.Json.JsonDocument.Parse(TerminalMemoryReport.Build(false, TerminalMemoryLimits.Default, 24 * Gb, terminals, persisted, null));
            Require(!off.RootElement.GetProperty("guard").GetProperty("on").GetBoolean() && off.RootElement.GetProperty("terminals").GetArrayLength() == 0 && off.RootElement.GetProperty("events").GetArrayLength() == 1
                && !off.RootElement.TryGetProperty("workspace", out _), "Off, the report has no terminals and keeps the events.");

            // Bounded: the newest 50 survive, oldest first, and a rotation keeps one older copy that is still read.
            for (var i = 0; i < 70; i++) GuardEventLog.Append(new("a", GuardEventKind.Warned, "line " + i + new string('x', 5000), DateTimeOffset.UtcNow), "Terminal in app", null);
            var recent = GuardEventLog.Recent(TerminalMemoryReport.MaxEvents);
            Require(recent.Count == TerminalMemoryReport.MaxEvents && recent[^1].Text.StartsWith("line 69", StringComparison.Ordinal) && recent[0].Text.StartsWith("line 20", StringComparison.Ordinal), "The newest 50 events, newest last.");
            Require(File.Exists(GuardEventLog.Path + ".1") && new FileInfo(GuardEventLog.Path).Length <= GuardEventLog.Limit + 6000 && new FileInfo(GuardEventLog.Path + ".1").Length <= GuardEventLog.Limit + 6000, "The log rotates at its limit and keeps one copy.");
            File.AppendAllText(GuardEventLog.Path, "not json\n");
            Require(GuardEventLog.Recent(500).Count > 50, "A damaged line is skipped, the rest is read.");
            using var bounded = System.Text.Json.JsonDocument.Parse(TerminalMemoryReport.Build(true, Limits(), 24 * Gb, terminals, GuardEventLog.Recent(500), null));
            Require(bounded.RootElement.GetProperty("events").GetArrayLength() == TerminalMemoryReport.MaxEvents, "The report carries at most 50 events.");
        }
        finally { GuardEventLog.Path = saved; }
    }

    private static string? Perl() => OperatingSystem.IsWindows() ? null : new[] { "/usr/bin/perl", "/usr/local/bin/perl", "/bin/perl" }.FirstOrDefault(File.Exists);

    // A real runaway: a child of a throwaway shell allocates 300 MB under a 100 MB limit and is ended; the shell lives on.
    private static async Task RealProcess()
    {
        if (Perl() is not { } perl) { Console.WriteLine("SKIP terminal memory guard real process: no perl."); return; }
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"{perl} -e '$x = \"a\" x (300 << 20); sleep 60' & wait; sleep 120");
        using var shell = Process.Start(start)!;
        try
        {
            var sampler = new NativeGuardSampler();
            var events = new List<GuardEvent>();
            var limits = new TerminalMemoryLimits(true, 100, 0, 1, []);
            var guard = new TerminalMemoryGuard(sampler, sampler, () => limits, events.Add);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!events.Any(e => e.Kind is GuardEventKind.Stopped))
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("The guard did not stop the runaway child.");
                guard.Tick([new("real", "Real", shell.Id)]);
                await Task.Delay(100);
            }
            // The child may be sampled between 80% and 100% of the limit first, which raises a warning before the stop.
            var stopped = events.First(e => e.Kind is GuardEventKind.Stopped);
            Require(stopped.Text.StartsWith("tereditor memory guard: stopped perl (pid ", StringComparison.Ordinal) && stopped.Text.Contains("over its limit of 0.1 GB", StringComparison.Ordinal), "The notice names the child: " + stopped.Text);
            while (sampler.Tree(shell.Id).Any(process => process.Name == "perl") && DateTime.UtcNow < deadline) { guard.Tick([new("real", "Real", shell.Id)]); sampler.Refresh(); await Task.Delay(100); }
            sampler.Refresh();
            Require(sampler.Tree(shell.Id).All(process => process.Name != "perl"), "The runaway child is still running.");
            Require(!shell.HasExited, "The shell was ended with its child.");
        }
        finally { if (!shell.HasExited) shell.Kill(true); }
    }

    // The same in a real PTY terminal: the notice appears in the tab's banner, never in its output, and the shell answers afterwards.
    private static async Task RealTerminal()
    {
        if (Perl() is not { } perl) { Console.WriteLine("SKIP terminal memory guard PTY: no perl."); return; }
        var directory = Directory.CreateTempSubdirectory("tereditor-guard").FullName;
        try
        {
            await using var pty = new PtyTerminalService("/bin/sh") { GuardInterval = TimeSpan.FromMilliseconds(200) };
            // Off at first, as when the plugin's switch is off: a runaway under the limit's reach is left alone, nothing is read, no banner shows.
            var on = false;
            pty.SetGuardPolicy(() => on ? (100, 0, 1, [], new Dictionary<Tereditor.Plugins.Api.TerminalRef, int>()) : null);
            var state = new HostStateStore(Path.Combine(directory, "state")) { Terminals = pty };
            var tab = new Tereditor.Plugins.Api.TerminalRef(directory, "guard-tab");
            var attached = await pty.AttachAsync(new(PtyTerminalService.SessionFor(tab), directory, "client", 100, 30) { TabKey = tab.TabKey });
            var text = new StringBuilder(Encoding.UTF8.GetString(attached.Replay.Span));
            _ = Task.Run(async () =>
            {
                try { await foreach (var chunk in attached.ReadAsync()) lock (text) text.Append(Encoding.UTF8.GetString(chunk.Span)); }
                catch (Exception) { }
            });
            async Task Await(string expected, string what)
            {
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (true)
                {
                    lock (text) if (text.ToString().Contains(expected, StringComparison.Ordinal)) return;
                    if (DateTime.UtcNow > deadline) { lock (text) throw new TimeoutException($"Timed out waiting for {what}: {text}"); }
                    await Task.Delay(50);
                }
            }
            // The shell integration's marks around a foreground command, as zsh and bash print them: neither while the command runs nor
            // after it ends does the guard write into the output; the tab's banner in the shared state says what it did.
            await attached.WriteAsync(Encoding.UTF8.GetBytes($"printf '\\033]133;C\\007'; {perl} -e '$x = \"a\" x (300 << 20); sleep 60'; printf '\\033]133;D;0\\007'\r"));
            await Task.Delay(2500);
            Require(!pty.GuardOn && state.Current.GuardNotices.Count == 0 && pty.GuardOf(tab) is (null, { Count: 0 }) && pty.MemoryGuard!.Events().Count == 0, "While the guard is off it reads nothing, stops nothing and shows no banner.");
            on = true;
            var until = DateTime.UtcNow.AddSeconds(60);
            while (state.Current.GuardNotices.SingleOrDefault(notice => notice.Terminal == tab) is not { } notice || !notice.Text.StartsWith("Memory guard stopped perl (pid ", StringComparison.Ordinal))
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("The tab's banner never named the stop: " + string.Join("|", state.Current.GuardNotices.Select(item => item.Text)));
                await Task.Delay(50);
            }
            Require(state.Current.GuardNotices.Single(notice => notice.Terminal == tab).Text.Contains("over its limit of 0.1 GB", StringComparison.Ordinal), "The banner says why.");
            await Await("\u001b]133;D;0\u0007", "the command to end");
            Require(pty.GuardOf(tab).Events.Count > 0 && pty.GuardOn, "Switched on, the guard records its events for the Processes pane.");
            await attached.WriteAsync(Encoding.UTF8.GetBytes("echo SHELL_ALIVE_$((6*7))\r"));
            await Await("SHELL_ALIVE_42", "the shell to answer after the guard acted");
            Require(pty.MemoryGuard!.Events().Any(e => e.Kind == GuardEventKind.Stopped), "The Processes pane has no event for the stop.");
            lock (text) Require(!text.ToString().Contains("emory guard", StringComparison.Ordinal), "No guard text reaches the terminal's output: " + text);
            // The status tool reads the same service: the stop is in the answer for this workspace, from the log file, and the command line is not.
            var report = await Task.Run(() => pty.GuardReport(directory));
            using (var status = System.Text.Json.JsonDocument.Parse(report))
            {
                var stop = status.RootElement.GetProperty("events").EnumerateArray().Last(item => item.GetProperty("kind").GetString() == "Stopped");
                Require(status.RootElement.GetProperty("guard").GetProperty("on").GetBoolean() && stop.GetProperty("text").GetString()!.Contains("stopped perl (pid ", StringComparison.Ordinal) && stop.GetProperty("workspace").GetString() == directory
                    && status.RootElement.GetProperty("terminals").EnumerateArray().Any(item => item.GetProperty("here").GetBoolean()), "The status answer holds the guard's stop for the caller's workspace: " + report);
                Require(!report.Contains("sleep 60", StringComparison.Ordinal) && !report.Contains("300 << 20", StringComparison.Ordinal), "No command line reaches the status answer.");
            }
            var replay = await pty.AttachAsync(new(PtyTerminalService.SessionFor(tab), directory, "second", 100, 30) { TabKey = tab.TabKey });
            Require(!Encoding.UTF8.GetString(replay.Replay.Span).Contains("emory guard", StringComparison.Ordinal), "Nor its recording, which a later client replays.");
            // Switched off again: its banner, events and readings go with the next sample.
            on = false;
            // The loop may be mid-sample when the switch flips, so a last step can land just after the first clear; the next sample clears again.
            var cleared = DateTime.UtcNow.AddSeconds(10);
            while (!(state.Current.GuardNotices.Count == 0 && pty.GuardOf(tab) is (null, { Count: 0 })))
            {
                if (DateTime.UtcNow > cleared) throw new InvalidOperationException("Switching the guard off did not take its banner, events and readings away.");
                pty.GuardTick();
                await Task.Delay(100);
            }
        }
        finally { try { Directory.Delete(directory, true); } catch (IOException) { } }
    }
}