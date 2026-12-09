using Tereditor.UI;

namespace Tereditor.Checks;

/// <summary>
/// The desktop app and the standalone host ship with the memory settings measured in performance/README.md, Android and Browser
/// do not take them, and the idle trim fires once per quiet period, once per input-idle period while the process stays busy
/// (again only after its interval and regrowth), and never during startup.
/// </summary>
internal static class GcSettingsChecks
{
    private static readonly string[] CounterNames =
    [
        "footprint", "footprint-peak", "graphics", "gc-committed-peak", "skia-gpu-owned", "skia-gpu-budgeted", "skia-font-cache",
        "ghostty-targets", "ghostty-views", "terminal-replay", "mask-layers", "masked-scroll-views", "curtain-overlays", "masked-icons",
        "skia-gpu-purged", "skia-gpu-purges", "gc-committed", "skia-cpu-limit", "skia-gpu-textures", "skia-gpu-buffers",
        "skia-gpu-purgeable", "skia-gpu-4mb-textures", "skia-gpu-32k-buffers", "skia-probes", "ghostty-atlas", "ghostty-buffers",
        "ghostty-swap-chains", "ghostty-visible"
    ];

    internal static void Run(string root)
    {
        var repo = FindRepository();
        if (repo is not null)
        {
            foreach (var project in new[] { "src/Tereditor.UI/Tereditor.UI.csproj", "src/Tereditor.Host.Remote/Tereditor.Host.Remote.csproj" })
                Require(File.ReadAllText(Path.Combine(repo, project)).Contains("DesktopGc.props", StringComparison.Ordinal), project + " does not import DesktopGc.props.");
            foreach (var project in new[] { "src/Tereditor.Android/Tereditor.Android.csproj", "src/Tereditor.Browser/Tereditor.Browser.csproj", "Directory.Build.props" })
            {
                var text = File.ReadAllText(Path.Combine(repo, project));
                Require(!text.Contains("DesktopGc.props", StringComparison.Ordinal) && !text.Contains("System.GC.", StringComparison.Ordinal), project + " carries the desktop GC settings.");
            }
            var props = File.ReadAllText(Path.Combine(repo, "DesktopGc.props"));
            Require(props.Contains("System.GC.ConserveMemory", StringComparison.Ordinal) && !props.Contains("System.GC.Concurrent", StringComparison.Ordinal), "DesktopGc.props lost its settings.");
        }
        if (!OperatingSystem.IsWindows())
        {
            if (Environment.GetEnvironmentVariable(PackagedBinaries.ClientVariable) is { Length: > 0 } client) VerifyCompiledIn(Path.Combine(client, PackagedBinaries.AppExecutable));
            if (Environment.GetEnvironmentVariable(PackagedBinaries.HostVariable) is { Length: > 0 } host) VerifyCompiledIn(Path.Combine(host, PackagedBinaries.HostExecutable));
        }
        IdleTrim();
        Counters();
        ScrollTooltips();
        Console.WriteLine("PASS gc settings");
    }

    /// <summary>
    /// Fails unless a packaged NativeAOT binary (ELF or Mach-O) carries the memory setting, so a nightly artifact cannot lose it.
    /// NativeAOT compiles runtimeconfig options into the binary as NUL-terminated names; the GC's own table of setting names
    /// holds the name once in every binary, so the compiled option is a second occurrence.
    /// </summary>
    internal static void VerifyCompiledIn(string binary)
    {
        Require(File.Exists(binary), "No binary at " + binary);
        var bytes = File.ReadAllBytes(binary).AsSpan();
        var name = "\0System.GC.ConserveMemory\0"u8;
        var count = 0;
        for (int index; (index = bytes.IndexOf(name)) >= 0; bytes = bytes[(index + 1)..]) count++;
        Require(count >= 2, binary + " was not published with System.GC.ConserveMemory.");
    }

    private static void IdleTrim()
    {
        var trim = new IdleMemoryTrim();
        var cpu = TimeSpan.Zero;
        long committed = 200L << 20;
        bool Tick(double seconds, double busy = 0)
        {
            cpu += TimeSpan.FromSeconds(busy);
            return trim.ShouldTrim(TimeSpan.FromSeconds(seconds), cpu, committed);
        }
        void Trimmed(double seconds, long after)
        {
            committed = after;
            trim.Rebase(TimeSpan.FromSeconds(seconds), cpu, after);
        }
        Require(!Tick(5) && !Tick(40) && !Tick(59), "The trim fired during startup.");
        Require(Tick(65), "The trim did not fire after the startup grace and idle time.");
        Trimmed(65, 120L << 20);
        Require(!Tick(70) && !Tick(300), "The trim fired twice in one idle period.");
        trim.Activity(TimeSpan.FromSeconds(310));
        Require(!Tick(320) && !Tick(335), "The trim fired before the idle time after input.");
        Require(Tick(345), "The trim did not fire after the next idle period.");
        Trimmed(345, 120L << 20);
        Require(!Tick(350), "The trim fired twice after input.");
        // Busy work after a trim, with no input since: no second trim while it runs, one once it has been quiet again.
        var seconds = 350.0;
        for (var i = 0; i < 12; i++) Require(!Tick(seconds += 5, 5 * 0.5), "The trim fired again while the process was busy.");
        Require(!Tick(seconds + 5), "The trim fired before the idle time after being busy.");
        Require(Tick(seconds + 40), "The trim did not fire once the process was quiet again.");
        // The compaction's own CPU does not count as activity.
        cpu += TimeSpan.FromSeconds(1);
        Trimmed(seconds + 41, 120L << 20);
        Require(!Tick(seconds + 50, 0), "The trim fired again after its own compaction.");

        // An agent terminal streams while nobody touches the app: busy, so the quiet rule never applies.
        trim = new IdleMemoryTrim();
        cpu = TimeSpan.Zero;
        committed = 200L << 20;
        trim.Activity(TimeSpan.FromSeconds(60));
        seconds = 60;
        bool Busy() => Tick(seconds += 5, 5 * 0.4);
        while (seconds < 60 + IdleMemoryTrim.BusyIdleFor.TotalSeconds - 5) Require(!Busy(), "The busy trim fired before the input-idle time.");
        var fired = false;
        for (var i = 0; i < 3 && !fired; i++) fired = Busy();
        Require(fired, "The busy trim did not fire after the input-idle time.");
        Trimmed(seconds, 120L << 20);
        var first = seconds;
        // It repeats only after the interval and only when the heap has grown back by the threshold.
        while (seconds < first + IdleMemoryTrim.BusyInterval.TotalSeconds + 60) Require(!Busy(), "The busy trim repeated without the heap growing.");
        committed = (120L << 20) + IdleMemoryTrim.RegrowBytes - 1;
        Require(!Busy(), "The busy trim repeated below the regrowth threshold.");
        committed = (120L << 20) + IdleMemoryTrim.RegrowBytes;
        Require(Busy(), "The busy trim did not repeat after the heap grew back.");
        Trimmed(seconds, 125L << 20);
        committed = 300L << 20;
        Require(!Busy() && !Tick(seconds += 300, 300 * 0.4), "The busy trim repeated within its interval.");
        // Input ends the input-idle period: the busy trim waits the full time again.
        trim.Activity(TimeSpan.FromSeconds(seconds));
        Require(!Busy() && !Busy(), "The busy trim fired right after input.");
    }

    // The instrumented build's memory counters reach a listener: the provider name scripts/README.md gives, every counter,
    // the high-water mark from the trim timer's samples and the terminal buffers from the host.
    private static void Counters()
    {
        MemoryCounters.Start();
        MemoryCounters.Sample(123L << 20);
        MemoryCounters.TerminalReplayBytes = () => 5L << 20;
        using var listener = new CounterListener();
        Require(listener.Seen.Wait(TimeSpan.FromSeconds(20)), "The memory counters did not report within 20 s: " + string.Join(", ", listener.Values.Keys));
        foreach (var name in CounterNames)
            Require(listener.Values.ContainsKey(name), "The memory counters lack " + name + ".");
        Require(listener.Values["gc-committed-peak"] >= 123 && listener.Values["terminal-replay"] == 5, "The memory counters report wrong values.");
        // Nothing has probed here (no app), so the probe-fed values are unmeasured, not 0; Ghostty reads NaN off macOS.
        // Another case in the same process may already have probed a window, so each half is checked only while unprobed.
        if (MemoryCounters.SkiaProbes == 0)
            foreach (var name in new[] { "skia-gpu-owned", "skia-gpu-budgeted", "skia-gpu-textures", "skia-gpu-4mb-textures" })
                Require(double.IsNaN(listener.Values[name]), name + " must read NaN before any probe, not " + listener.Values[name] + ".");
        if (MemoryCounters.TreeProbes == 0)
            foreach (var name in new[] { "mask-layers", "masked-icons" })
                Require(double.IsNaN(listener.Values[name]), name + " must read NaN before any probe, not " + listener.Values[name] + ".");
        if (!OperatingSystem.IsMacOS())
            foreach (var name in new[] { "ghostty-views", "ghostty-targets", "ghostty-atlas", "ghostty-swap-chains" })
                Require(double.IsNaN(listener.Values[name]), name + " must read NaN off macOS, not " + listener.Values[name] + ".");
        Require(OperatingSystem.IsMacOS() ? listener.Values["footprint"] > 0 && listener.Values["footprint-peak"] >= listener.Values["footprint"] : double.IsNaN(listener.Values["footprint"]),
            "The footprint counter is wrong for this system.");
        MemoryCounters.TerminalReplayBytes = null;
    }

    private sealed class CounterListener : System.Diagnostics.Tracing.EventListener
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> Values = new();
        public readonly ManualResetEventSlim Seen = new();

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Tereditor-Memory")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.LogAlways, System.Diagnostics.Tracing.EventKeywords.All, new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            if (data.EventName != "EventCounters" || data.Payload is not [IDictionary<string, object?> payload] || payload["Name"] is not string name) return;
            Values[name] = Convert.ToDouble(payload["Mean"], System.Globalization.CultureInfo.InvariantCulture);
            if (CounterNames.All(Values.ContainsKey)) Seen.Set();
        }
    }

    private static void ScrollTooltips()
    {
        var gate = new ScrollTooltipGate();
        static TimeSpan At(int ms) => TimeSpan.FromMilliseconds(ms);
        Require(!gate.IsScrolling(At(0)), "Tooltips were suppressed before any scroll.");
        for (var ms = 0; ms < 1000; ms += 50)
        {
            gate.Scrolled(At(ms));
            Require(gate.IsScrolling(At(ms)), "Tooltips were not suppressed during a scroll burst.");
        }
        Require(gate.IsScrolling(At(950 + 100)), "Tooltips came back before the quiet period.");
        Require(!gate.IsScrolling(At(950) + ScrollTooltipGate.Quiet), "Tooltips stayed suppressed after the quiet period.");
    }

    private static string? FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tereditor.slnx"))) return directory.FullName;
        return null;
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}