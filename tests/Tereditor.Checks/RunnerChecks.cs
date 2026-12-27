using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Tereditor.Checks;

/// <summary>Checks of the runner itself: case selection, lanes, the repair loop, the idle-sleep assertion and interrupt cleanup.</summary>
internal static class RunnerChecks
{
    internal const string FixtureCases = "TEREDITOR_CHECKS_FIXTURE_CASES", FixtureFailure = "TEREDITOR_CHECKS_FIXTURE_FAIL", FixtureHang = "TEREDITOR_CHECKS_FIXTURE_HANG", FixtureUi = "TEREDITOR_CHECKS_FIXTURE_UI";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    /// <summary>A stand-in gate of numbered cases, so lanes and repair runs are exercised through the real runner without the real suite.</summary>
    internal static Action? FixtureGate => int.TryParse(Environment.GetEnvironmentVariable(FixtureCases), out var count)
        ? () =>
        {
            var failing = Environment.GetEnvironmentVariable(FixtureFailure);
            string[] failures = failing?.Split(',') ?? [];
            if (Environment.GetEnvironmentVariable(FixtureUi) == "1") { MixedGate(count); return; }
            if (failing == Unfinished.Setup) throw new InvalidOperationException("Fixture setup failed.");
            for (var index = 0; index < count; index++)
            {
                var name = "c" + index.ToString(CultureInfo.InvariantCulture);
                Gate.Case(name, () =>
                {
                    // A failed case leaves state behind, as a real one does; keep-going must not let it reach the next.
                    if (Environment.GetEnvironmentVariable("FIXTURE_LEAK") is not null) Console.WriteLine("LEAKED into " + name);
                    if (failures.Contains(name))
                    {
                        if (Environment.GetEnvironmentVariable(Runner.KeepGoingVariable) == "1")
                        {
                            Environment.SetEnvironmentVariable("FIXTURE_LEAK", "1");
                            Directory.CreateDirectory("leak"); Directory.SetCurrentDirectory("leak");
                        }
                        if (name == failures[^1]) throw new NotSupportedException("Fixture case threw: " + name);
                        throw new InvalidOperationException("Fixture case failed: " + name);
                    }
                    if (Environment.GetEnvironmentVariable(FixtureHang) == name) HangForWatchdog();
                    Console.WriteLine("RAN " + name);
                });
            }
        }
    : null;

    // Host cases, the headless setup, then UI cases, as the real gate has them. Every case also leaves the other kind's context behind.
    private static void MixedGate(int count)
    {
        for (var index = 0; index < count; index++)
        {
            Gate.Case("host" + index.ToString(CultureInfo.InvariantCulture), () =>
            {
                HostWork().GetAwaiter().GetResult();
                if (Avalonia.Application.Current is not null) SynchronizationContext.SetSynchronizationContext(DispatcherContext());
            });
        }
        UiChecks.EnsureHeadlessApp();
        SynchronizationContext.SetSynchronizationContext(DispatcherContext());
        for (var index = 0; index < count; index++)
        {
            Gate.Case("ui" + index.ToString(CultureInfo.InvariantCulture), () =>
            {
                Require(SynchronizationContext.Current is Avalonia.Threading.AvaloniaSynchronizationContext, "A UI case must keep the dispatcher's context.");
                var work = UiWork(Environment.CurrentManagedThreadId);
                while (!work.IsCompleted) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
                work.GetAwaiter().GetResult();
                SynchronizationContext.SetSynchronizationContext(null);
            });
        }

        static Avalonia.Threading.AvaloniaSynchronizationContext DispatcherContext() => new(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal);
        static async Task HostWork() => await Task.Delay(1);
        static async Task UiWork(int thread)
        {
            await Task.Delay(1);
            Require(Environment.CurrentManagedThreadId == thread, "A UI case's await must come back to the dispatcher's thread.");
        }
    }

    // The sentinel and KillTree signal a whole group only for a process outside the owner's group. A snapshot taken while the owner
    // dies no longer lists it, so its group reads as 0; every process left in the runner's own group then counted as a separate group
    // and kill(-group) took the runner itself (one --runner run ended with SIGKILL and no output). The runner's group is never one.
    private static void OwnGroupSpared()
    {
        if (OperatingSystem.IsWindows()) return;
        var self = ProcessTree.Snapshot().Single(process => process.Pid == Environment.ProcessId);
        var plain = new ProcessTree.Entry(int.MaxValue - 1, int.MaxValue - 2, self.Group, false);
        var lane = new ProcessTree.Entry(int.MaxValue - 3, int.MaxValue - 2, int.MaxValue - 3, false);
        foreach (var owner in new[] { 0, self.Group, int.MaxValue - 5 })
        {
            var targets = ProcessTree.Targets.Of([plain, lane], owner);
            Require(!targets.Groups.Contains(self.Group) && targets.Pids.Contains(plain.Pid),
                $"With the owner's group read as {owner}, the runner's own group {self.Group} must not be signaled whole: groups {string.Join(',', targets.Groups)}.");
        }
        Require(ProcessTree.Targets.Of([plain, lane], self.Group).Groups.SequenceEqual([lane.Group]), "A lane's own group is still signaled whole.");
        // A root that is gone from the snapshot leaves no owner group: its children are signaled one by one.
        var orphans = ProcessTree.Descendants([plain, lane], int.MaxValue - 2);
        Require(!orphans.Groups.Contains(self.Group) && orphans.Pids.Contains(plain.Pid), "A gone root's children in the runner's group are signaled one by one.");
    }

    // A case that never returns, with a child process below it, as the hung claude-chat-e2e was: only the watchdog ends it.
    private static void HangForWatchdog()
    {
        using var child = Process.Start(new ProcessStartInfo("sleep", "300"))!;
        Console.WriteLine("HUNG CHILD " + child.Id.ToString(CultureInfo.InvariantCulture));
        using var never = new ManualResetEventSlim();
        never.Wait();
    }

    internal static void Run(string root)
    {
        OwnGroupSpared();
        CheckSelection();
        CheckOptions();
        CheckLanes(Path.Combine(root, "runner"));
        IdleSleepAssertion();
        Interrupt();
        KilledRunner();
        Packaged(Path.Combine(root, "packaged"));
        HungCase(Path.Combine(root, "hung"));
        Console.WriteLine("PASS runner: shard composition, lanes, last-failed repair, idle-sleep assertion, interrupt cleanup, the hung-case watchdog and packaged-file identity");
    }

    private static void Packaged(string directory)
    {
        var shipped = Path.Combine(directory, "tereditor.app", "Contents", "MacOS");
        var staged = Path.Combine(directory, "stage");
        var executable = OperatingSystem.IsWindows() ? "Tereditor.UI.exe" : "Tereditor.UI";
        foreach (var folder in new[] { shipped, staged })
        {
            Directory.CreateDirectory(Path.Combine(folder, "nested"));
            File.WriteAllText(Path.Combine(folder, executable), "native app");
            File.WriteAllText(Path.Combine(folder, "libnative.so"), "native library");
            File.WriteAllText(Path.Combine(folder, "nested", "resource.txt"), "resource");
        }
        // A fixture assembly is its name and version in text; anything else is a native file.
        static AssemblyName? Identity(string file) => File.ReadAllText(file).Split(' ') is [var name, var version, ..] && Version.TryParse(version, out var parsed) ? new(name) { Version = parsed } : null;
        void Ship(string name, string text) => File.WriteAllText(Path.Combine(shipped, name), text);
        void Stage(string name, string text) => File.WriteAllText(Path.Combine(staged, name), text);
        void Rejects(string message)
        {
            try { PackagedApp.Verify(shipped, staged, "Tereditor.UI", Identity); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException(message);
        }
        Require(PackagedApp.Verify(shipped, staged, "Tereditor.UI", Identity) == 3, "A stage holding the bundle's own files must pass.");
        var checks = Path.Combine(directory, "checks");
        Directory.CreateDirectory(checks);
        File.WriteAllText(Path.Combine(checks, "Tereditor.Checks.dll"), "Tereditor.Checks 1.0");
        File.WriteAllText(Path.Combine(checks, "libnative.so"), "the checks' native library");
        File.WriteAllText(Path.Combine(checks, executable), "the checks' launcher");
        PackagedApp.AddCheckFiles(checks, staged);
        Require(PackagedApp.Verify(shipped, staged, "Tereditor.UI", Identity) == 3 && File.Exists(Path.Combine(staged, "Tereditor.Checks.dll")),
            "Staging must add the checks' own files and keep every shipped file's bytes.");
        foreach (var (name, text, message) in new[]
        {
            ("Tereditor.UI.dll", "Tereditor.UI 1.0", "A shipped managed assembly must fail: the app is NativeAOT."),
            ("Tereditor.UI.runtimeconfig.json", "{}", "A shipped runtimeconfig.json must fail."),
            ("libcoreclr.so", "runtime", "A shipped JIT runtime must fail."),
        })
        {
            Ship(name, text);
            Stage(name, text);
            Rejects(message);
            File.Delete(Path.Combine(shipped, name));
        }
        Stage(Path.Combine("nested", "resource.txt"), "edited");
        Rejects("A shipped file that differs beside the checks must fail.");
        File.Delete(Path.Combine(staged, "nested", "resource.txt"));
        Rejects("A shipped file missing from the stage must fail.");
        Stage(Path.Combine("nested", "resource.txt"), "resource");
        File.Delete(Path.Combine(shipped, executable));
        Rejects("A package without the app's executable must fail.");
        Directory.Delete(shipped, true);
        Rejects("A missing bundle must fail.");
    }

    private static void CheckSelection()
    {
        foreach (var (jobs, lanes) in new[] { (1, 1), (1, 4), (3, 1), (2, 3), (4, 2) })
            for (var ordinal = 0; ordinal < 60; ordinal++)
            {
                var owners = Enumerable.Range(1, jobs).SelectMany(job => Enumerable.Range(1, lanes).Select(lane => new Shard(lane, lanes).Within(new(job, jobs))))
                    .Where(shard => shard.Total == jobs * lanes && shard.Owns(ordinal));
                Require(owners.Count() == 1, $"Case {ordinal} must run exactly once across {jobs} jobs of {lanes} lanes.");
            }
        foreach (var text in new[] { "0/2", "3/2", "1", "a/b", "1/0", "-1/2", "1/2/3" })
            try { Shard.Parse(text); throw new InvalidOperationException("Accepted the shard " + text); }
            catch (ArgumentException) { }

        int[] Chosen(Selection selection) => [.. Enumerable.Range(0, 10).Where(ordinal => selection.Selects("c" + ordinal, ordinal))];
        var second = new Selection(new(2, 3));
        Require(Chosen(second).SequenceEqual([1, 4, 7]), "A shard must own every third case.");
        var afterFour = second.Remaining((4, "c4"));
        Require(afterFour.SequenceEqual([new Unfinished(4, new(2, 3), "c4")]), "A failed lane owes the failing case and the rest of its shard.");
        var repair = new Selection(Shard.Whole, afterFour);
        Require(Chosen(repair).SequenceEqual([4, 7]), "A repair run must cover only the failing case and what it kept from running.");
        Require(Chosen(new(Shard.Whole, repair.Remaining((7, "c7")))).SequenceEqual([7]), "A repair run that fails later must not repeat what it repaired.");
        var both = new Selection(Shard.Whole, [new(3, new(1, 3), "c3"), new(4, new(2, 3), "c4")]);
        Require(Chosen(both).SequenceEqual([3, 4, 6, 7, 9]), "Unfinished lanes must combine.");
        Require(Chosen(new(Shard.Whole, both.Remaining((6, "c6")))).SequenceEqual([6, 7, 9]), "A failed repair must keep every lane's remainder.");
        Require(Chosen(new(Shard.Whole, second.Remaining(null))).SequenceEqual([1, 4, 7]), "A lane that failed in setup owes its whole shard.");
        Require(Chosen(new(Shard.Whole, Only: new HashSet<string> { "c2", "c9" })).SequenceEqual([2, 9]), "Named cases must select only themselves.");
        int[] Lane(CaseLane? lane) => [.. Enumerable.Range(0, 6).Where(ordinal => new Selection(Shard.Whole, Lane: lane).Selects("c" + ordinal, ordinal, slow: ordinal % 3 == 2))];
        Require(Lane(CaseLane.Merge).SequenceEqual([0, 1, 3, 4]) && Lane(CaseLane.Slow).SequenceEqual([2, 5]) && Lane(null).Length == 6, "The merge lane must take the fast cases, the slow lane the slow ones, and no lane every case.");
        Require(new Selection(Shard.Whole, Lane: CaseLane.Merge).Selects("c2", 2, slow: false) && Chosen(new(new(2, 3), Lane: CaseLane.Merge)).SequenceEqual([1, 4, 7]), "A lane must not change which shard owns a case.");
        Require(Unfinished.Parse(afterFour[0].ToString()) == afterFour[0], "The last-run record must round-trip.");
    }

    private static void CheckOptions()
    {
        static void Rejects(string? job, params string[] args)
        {
            try { RunnerOptions.Parse(args, job); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("The runner accepted: " + string.Join(' ', args) + " with job shard " + job);
        }
        Rejects("1/2", "--shard", "1/2");
        Rejects(null, "--lanes", "2", "--shard", "1/2");
        Rejects(null, "--lanes", "0");
        Rejects(null, "--lanes", "17");
        Rejects(null, "--lanes");
        Rejects(null, "--lanes", "2", "--terminals");
        Rejects(null, "--lane", "fast");
        Rejects(null, "--lane");
        Rejects(null, "--lane", "slow", "--terminals");
        Rejects(null, "--last-failed", "--lanes", "2");
        Rejects("2/3", "--last-failed");
        Rejects("3/2");
        Require(RunnerOptions.Parse(["--lane", "slow", "--lanes", "2"], null) is { Lane: CaseLane.Slow, Lanes: 2 }, "A case lane must compose with process lanes.");
        var plain = RunnerOptions.Parse(["--terminals"], null);
        Require(plain is { Lanes: 1, Shard: null, Job: null, LastFailed: false, Cases: null } && plain.Rest.SequenceEqual(["--terminals"]),
            "A focused mode must reach the gate untouched.");
        var child = RunnerOptions.Parse(["--fake-codex", "control.json"], "1/2");
        Require(child is { Job: null } && child.Rest.SequenceEqual(["--fake-codex", "control.json"]),
            "A job's slice must not reach the children its checks start with arguments of their own.");
        var composed = RunnerOptions.Parse(["--lanes", "3"], "2/4");
        Require(composed is { Lanes: 3, Job: { Index: 2, Total: 4 } } && composed.Rest.Length == 0, "A job shard must compose with local lanes.");
        Require(RunnerOptions.Parse(["--lanes", "auto"], null).Lanes == RunnerOptions.AutomaticLanes && RunnerOptions.AutomaticLanes is >= 1 and <= 8,
            "The automatic lane count must stay within 1-8.");
        Require(RunnerOptions.Parse(["--last-failed", "--lanes", "1"], null).LastFailed, "A serial repair run must be accepted.");
    }

    private static bool keepGoing;

    private static (string Name, string Value)[] extra = [];

    // A case stuck on its own thread is failed by the watchdog at its bound, with the stacks of the runner and the names of
    // the processes below it, and the record owes that case and the rest of its shard. The child it left is reaped.
    private static void HungCase(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(directory);
        var lastRun = Path.Combine(directory, ".bench", "checks-last-run.txt");
        extra = [(FixtureHang, "c3"), (Gate.LimitVariable, "3")];
        (int Code, string[] Ran, string Output) hung;
        try
        {
            // CI keeps going after a failed case, but a hung case still ends the run: its thread never comes back.
            keepGoing = true;
            var kept = RunGate(directory, null, null);
            Require(kept.Code == 1 && kept.Ran.SequenceEqual(["c0", "c1", "c2"]) && kept.Output.Contains("HUNG c3: the case ran", StringComparison.Ordinal),
                $"Keep-going must not wait for a hung case either (exit {kept.Code}, ran {string.Join(' ', kept.Ran)}):\n{kept.Output}");
            Require(File.ReadAllLines(lastRun).Contains("3 1/1 c3"), "Keep-going must record the hung case and the rest of its shard.");
            keepGoing = false;
            hung = RunGate(directory, null, null);
        }
        finally { extra = []; keepGoing = false; }
        Require(hung.Code == 1 && hung.Ran.SequenceEqual(["c0", "c1", "c2"]), $"A hung case must fail the run at its bound, after the cases before it passed (exit {hung.Code}, ran {string.Join(' ', hung.Ran)}):\n{hung.Output}");
        Require(hung.Output.Contains("HUNG c3: the case ran", StringComparison.Ordinal), "The watchdog must name the hung case:\n" + hung.Output);
        // Reading the dump is proven on Linux, where CI's gate runs; elsewhere the case is still failed and named.
        if (OperatingSystem.IsLinux())
            Require(hung.Output.Contains("RunnerChecks.HangForWatchdog", StringComparison.Ordinal) && hung.Output.Contains("Gate.Execute", StringComparison.Ordinal),
                "The report must hold the hung thread's managed stack:\n" + hung.Output);
        var child = hung.Output.Split('\n').Select(line => line.Trim()).First(line => line.StartsWith("HUNG CHILD ", StringComparison.Ordinal))["HUNG CHILD ".Length..];
        var childLine = hung.Output.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith(child + ":", StringComparison.Ordinal));
        Require(childLine is not null && childLine.Contains("sleep", StringComparison.Ordinal), "The report must name the processes below the runner:\n" + hung.Output);
        Require(File.ReadAllLines(lastRun).SequenceEqual(["3 1/1 c3"]), "The record must owe the hung case and the rest of its shard.");
        bool Alive() => Output("ps", "-o", "stat=", "-p", child).Split('\n').Any(line => line.Trim().Length > 0 && !line.Trim().StartsWith('Z'));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && Alive()) Thread.Sleep(100);
        Require(!Alive(), "The hung case's child must not outlive the run.");
    }

    private static (int Code, string[] Ran, string Output) RunGate(string directory, string? failing, string? job, params string[] args)
    {
        var start = Self(args);
        start.WorkingDirectory = directory;
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        start.Environment[FixtureCases] = "10";
        if (keepGoing) start.Environment[Runner.KeepGoingVariable] = "1"; else start.Environment.Remove(Runner.KeepGoingVariable);
        start.Environment.Remove(FixtureHang); start.Environment.Remove(Gate.LimitVariable);
        foreach (var (name, value) in extra) start.Environment[name] = value;
        if (failing is null) start.Environment.Remove(FixtureFailure); else start.Environment[FixtureFailure] = failing;
        if (job is null) start.Environment.Remove(Runner.JobShardVariable); else start.Environment[Runner.JobShardVariable] = job;
        start.Environment.Remove(Runner.OwnerVariable);
        start.Environment.Remove(Runner.ResultVariable);
        start.Environment.Remove(TestResults.Variable);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var ran = output.Split('\n').Select(line => line.Trim()).Where(line => line.Contains("RAN ", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf("RAN ", StringComparison.Ordinal) + 4)..]).Order(StringComparer.Ordinal).ToArray();
        return (process.ExitCode, ran, output + error.GetAwaiter().GetResult());
    }

    internal static ProcessStartInfo Self(params string[] args)
    {
        var self = Environment.ProcessPath!;
        var start = new ProcessStartInfo(self);
        if (Path.GetFileNameWithoutExtension(self) == "dotnet") start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }

    private static void CheckLanes(string directory)
    {
        Directory.CreateDirectory(directory);
        var lastRun = Path.Combine(directory, ".bench", "checks-last-run.txt");
        string[] Names(params int[] ordinals) => [.. ordinals.Select(ordinal => "c" + ordinal)];
        void Expect((int Code, string[] Ran, string Output) run, int code, string[] ran, string message)
            => Require(run.Code == code && run.Ran.SequenceEqual(ran), $"{message} Exit {run.Code}, ran {string.Join(',', run.Ran)}.\n{run.Output}");

        var whole = RunGate(directory, null, null, "--lanes", "3");
        Expect(whole, 0, Names(0, 1, 2, 3, 4, 5, 6, 7, 8, 9), "Three lanes must run every case exactly once.");
        Require(whole.Output.Contains("PASS 10 cases across 3 lanes", StringComparison.Ordinal) && File.ReadAllText(lastRun).Length == 0,
            "A passing lane run must merge into one result and leave nothing unfinished.");
        Require(Enumerable.Range(1, 3).All(lane => whole.Output.Contains($"[lane {lane}] RAN ", StringComparison.Ordinal)), "Every lane must own cases.");
        Require(!Directory.EnumerateDirectories(Path.Combine(directory, ".bench")).Any(), "A run must leave no fixture or lane folder in the checkout.");

        var failed = RunGate(directory, "c4", null, "--lanes", "3");
        Expect(failed, 1, Names(0, 1, 2, 3, 5, 6, 8, 9), "A failing lane must stop at its failure while the others finish.");
        Require(File.ReadAllLines(lastRun).SequenceEqual(["4 2/3 c4"]) && failed.Output.Contains("FAIL lane 2 (shard 2/3) at c4", StringComparison.Ordinal),
            "The merged result must record the failing lane's unfinished cases.");
        Expect(RunGate(directory, "c4", null, "--last-failed"), 1, [], "A repair run that still fails must run nothing else.");
        Require(File.ReadAllLines(lastRun).SequenceEqual(["4 2/3 c4"]), "A failed repair must keep the record.");
        Expect(RunGate(directory, null, null, "--last-failed"), 0, Names(4, 7), "The repair run must cover only the failing case and its lane's remainder.");
        Require(File.ReadAllText(lastRun).Length == 0, "A passing repair must clear the record.");
        var nothing = RunGate(directory, null, null, "--last-failed");
        Expect(nothing, 0, [], "A repair run with nothing unfinished must run nothing.");

        Expect(RunGate(directory, "c5", null), 1, Names(0, 1, 2, 3, 4), "The serial gate must stop at its first failure.");
        Expect(RunGate(directory, null, null, "--last-failed"), 0, Names(5, 6, 7, 8, 9), "A serial failure leaves the failing case and everything after it.");
        keepGoing = true;
        try
        {
            var all = RunGate(directory, "c1,c3,c6", null);
            Expect(all, 1, Names(0, 2, 4, 5, 7, 8, 9), "Keep-going must run the cases behind a failure and exit nonzero.");
            Require(all.Output.Contains("FAIL c1 ", StringComparison.Ordinal) && all.Output.Contains("FAIL c3 ", StringComparison.Ordinal) && all.Output.Contains("FAIL c6 ", StringComparison.Ordinal) &&
                all.Output.Contains("passed 7, failed 3", StringComparison.Ordinal), "Keep-going must report every failure, the thrown one included.");
            Require(!all.Output.Contains("LEAKED", StringComparison.Ordinal), "A failed case must not leak its environment into the next.");
            Require(File.ReadAllLines(lastRun).SequenceEqual(["!1 1/1 c1", "!3 1/1 c3", "!6 1/1 c6"]), "Keep-going must record each failed case alone.");
            Expect(RunGate(directory, null, null, "--last-failed"), 0, Names(1, 3, 6), "A repair run after keep-going must run only the failed cases.");
            Expect(RunGate(directory, "c4,c7", null, "--lanes", "3"), 1, Names(0, 1, 2, 3, 5, 6, 8, 9), "Keep-going must run on in every lane and fail the merge.");
            Require(File.ReadAllLines(lastRun).Order().SequenceEqual(["!4 2/3 c4", "!7 2/3 c7"]), "Lanes must merge their keep-going failures.");
            Expect(RunGate(directory, null, "2/2"), 0, Names(1, 3, 5, 7, 9), "Keep-going must leave a passing shard passing.");
        }
        finally { keepGoing = false; }
        Expect(RunGate(directory, Unfinished.Setup, null, "--lanes", "2"), 1, [], "A setup failure must fail every lane.");
        Expect(RunGate(directory, null, null, "--last-failed"), 0, Names(0, 1, 2, 3, 4, 5, 6, 7, 8, 9), "Lanes that failed in setup owe their whole shards.");

        Expect(RunGate(directory, null, "2/2", "--lanes", "2"), 0, Names(2, 3, 6, 7), "A job's lanes must subdivide only that job's slice.");
        Expect(RunGate(directory, null, "1/2"), 0, Names(0, 2, 4, 6, 8), "A job shard must select its slice without lanes.");
        Expect(RunGate(directory, null, null, "--shard", "3/4"), 0, Names(2, 6), "An explicit shard must select its slice.");
        Expect(RunGate(directory, null, "1/2", "--shard", "1/2"), 2, [], "An explicit shard must be rejected beside the job shard.");
        Expect(RunGate(directory, "c1", null, "--case", "c8,c3"), 0, Names(3, 8), "Named cases must run alone.");
        Require(File.ReadAllText(lastRun).Length == 0, "A run of named cases must not rewrite the record.");
        var listed = RunGate(directory, null, null, "--list-cases", "--shard", "2/5");
        Require(listed.Code == 0 && listed.Ran.Length == 0 && listed.Output.Contains("CASE c1", StringComparison.Ordinal) && listed.Output.Contains("CASE c6", StringComparison.Ordinal),
            "Listing must name the selected cases without running them.");
    }

    private static void IdleSleepAssertion()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Require(IdleSleep.Hold() is null, "The idle-sleep assertion must be a no-op off macOS.");
            return;
        }
        // A lane reuses its owner's assertion instead of holding another.
        var owner = Environment.GetEnvironmentVariable(Runner.OwnerVariable) is { Length: > 0 } pid ? pid : Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var held = Output("ps", "-axo", "pid=,ppid=,command=").Split('\n').Select(line => line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length == 3 && fields[1] == owner && fields[2].Trim() == "/usr/bin/caffeinate -i -w " + owner).ToArray();
        Require(held.Length == 1, "The runner must hold exactly one idle-sleep assertion scoped to its own pid.");
        Require(Output("pmset", "-g", "assertions").Split('\n').Any(line => line.Contains($"pid {held[0][0]}(caffeinate)", StringComparison.Ordinal) &&
            line.Contains("PreventUserIdleSystemSleep", StringComparison.Ordinal)), "The assertion must prevent idle system sleep.");
        try
        {
            IdleSleep.Hold("/usr/bin/false");
            throw new InvalidOperationException("An assertion that exits at startup must fail the run.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("exited during startup", StringComparison.Ordinal)) { }
    }

    private static string Output(string command, params string[] args)
    {
        var start = new ProcessStartInfo(command) { RedirectStandardOutput = true };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    /// <summary>An owning runner with a child in its own group, a grandchild in a lane's group and a child that ignores the signal.</summary>
    internal static int TreeFixture()
    {
        ProcessTree.Own();
        var plain = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "sleep 300" } })!;
        var deaf = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "trap '' TERM INT; sleep 300 & wait" } })!;
        var leaf = Self("--tree-fixture-leaf");
        leaf.RedirectStandardOutput = true;
        var lane = Process.Start(leaf)!;
        var nested = lane.StandardOutput.ReadLine();
        ProcessTree.Track();
        Console.WriteLine($"PIDS {plain.Id} {deaf.Id} {lane.Id} {nested}");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    internal static int TreeFixtureLeaf()
    {
        ProcessTree.LeadGroup();
        var deaf = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "trap '' TERM INT; exec sleep 300" } })!;
        Console.WriteLine(deaf.Id);
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    /// <summary>A runner that is killed outright cannot clean up; nothing it started may stay behind.</summary>
    private static void KilledRunner()
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP killed runner cleanup: POSIX signals"); return; }
        var start = Self("--tree-fixture");
        start.RedirectStandardOutput = true;
        using var owner = Process.Start(start)!;
        var pids = Array.Empty<int>();
        try
        {
            var line = owner.StandardOutput.ReadLine();
            Require(line?.StartsWith("PIDS ", StringComparison.Ordinal) == true, "The kill fixture did not start: " + line);
            pids = line![5..].Split(' ').Select(int.Parse).ToArray();
            Require(pids.All(Running), "The kill fixture's descendants must be running.");
            ProcessTree.Slay(owner.Id);
            Require(owner.WaitForExit(TimeSpan.FromSeconds(20)), "A killed runner must be gone.");
            WaitGone(pids, "Every descendant of a runner that was killed with SIGKILL must end by itself, including ones that ignore the signal.");
        }
        finally
        {
            ProcessTree.KillTree(owner.Id, pids);
        }

        // A fixture ends with its parent even when no sentinel is watching: the parent is a shell killed outright.
        var holder = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        var leaf = Self("--tree-fixture-leaf");
        holder.ArgumentList.Add("-c");
        holder.ArgumentList.Add($"'{leaf.FileName}' {string.Join(' ', leaf.ArgumentList.Select(argument => $"'{argument}'"))} & echo $!; wait");
        using var shell = Process.Start(holder)!;
        var fixture = new List<int>();
        try
        {
            fixture.Add(int.Parse(shell.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture));
            // The fixture prints the pid of the child that ignores signals once it runs.
            fixture.Add(int.Parse(shell.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture));
            Require(fixture.All(Running), "The orphan fixture and its child must be running.");
            ProcessTree.Slay(shell.Id);
            shell.WaitForExit();
            WaitGone([.. fixture], "A fixture must end by itself when its parent is killed, and take its children along.");
        }
        finally
        {
            ProcessTree.KillTree(shell.Id, [.. fixture]);
        }
    }

    private static bool Running(int pid) => ProcessTree.Snapshot().Any(process => process.Pid == pid && !process.Zombie);

    private static void WaitGone(int[] pids, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (pids.Any(Running) && DateTime.UtcNow < deadline) Thread.Sleep(50);
        Require(!pids.Any(Running), message);
    }

    private static void Interrupt()
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP interrupt cleanup: POSIX signals"); return; }
        foreach (var (signal, code) in new[] { (PosixSignal.SIGTERM, 143), (PosixSignal.SIGINT, 130) })
        {
            var start = Self("--tree-fixture");
            start.RedirectStandardOutput = true;
            using var owner = Process.Start(start)!;
            var pids = Array.Empty<int>();
            try
            {
                var line = owner.StandardOutput.ReadLine();
                Require(line?.StartsWith("PIDS ", StringComparison.Ordinal) == true, "The interrupt fixture did not start: " + line);
                pids = line![5..].Split(' ').Select(int.Parse).ToArray();
                Require(pids.Length == 4 && ProcessTree.Snapshot().Count(process => pids.Contains(process.Pid)) == 4, "The interrupt fixture's descendants must be running.");
                var before = ProcessTree.Descendants(ProcessTree.Snapshot(), owner.Id);
                bool Alive() => before.Alive(ProcessTree.Snapshot());
                Require(before.Groups.Length == 1 && before.Pids.Length >= 3, "A lane must lead its own group while plain children share the owner's.");
                var sent = Stopwatch.StartNew();
                ProcessTree.Send(owner.Id, signal);
                Require(owner.WaitForExit(ProcessTree.Grace + TimeSpan.FromSeconds(20)), "An interrupted runner must exit.");
                Require(owner.ExitCode == code, $"An interrupted runner must report the signal: {owner.ExitCode}.");
                Require(sent.Elapsed >= ProcessTree.Grace - TimeSpan.FromMilliseconds(200), $"Descendants that ignore the signal must get the grace period before being killed ({signal} {sent.Elapsed}).");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (Alive() && DateTime.UtcNow < deadline) Thread.Sleep(50);
                Require(!Alive(), "Every descendant of an interrupted runner must be gone, including ones that ignore the signal.");
            }
            finally
            {
                ProcessTree.KillTree(owner.Id, pids);
            }
        }
    }
}