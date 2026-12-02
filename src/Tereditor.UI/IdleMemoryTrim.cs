#if !ANDROID && !BROWSER
using System.Diagnostics;
using System.Runtime;

using Avalonia.Input;
using Avalonia.Interactivity;

namespace Tereditor.UI;

/// <summary>
/// Returns managed memory to the OS when nobody is using the app: a fragmented large-object heap and Gen2 garbage otherwise
/// stay committed for hours. Two cases, never within <see cref="StartupGrace"/> of launch:
/// quiet, no input for <see cref="IdleFor"/> and the process under <see cref="BusyCpu"/> of a core for as long, trims once
/// per quiet period (input or busy work starts a new one); busy, no input for <see cref="BusyIdleFor"/> while the process
/// keeps working (an agent terminal streaming output), trims once per input-idle period, then again only after
/// <see cref="BusyInterval"/> and when the committed heap has grown by <see cref="RegrowBytes"/> since the last trim, so a
/// long stream cannot make it repeat. Times and sizes are passed in so a check can drive it with a fake clock.
/// </summary>
internal sealed class IdleMemoryTrim
{
    internal static readonly TimeSpan IdleFor = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan BusyIdleFor = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan BusyInterval = TimeSpan.FromMinutes(10);
    internal const long RegrowBytes = 64L << 20;
    internal const double BusyCpu = 0.05;

    private long lastInput;
    private TimeSpan lastTick, lastCpu, lastBusy, lastTrim;
    private long trimmedCommitted;
    private bool quietArmed = true, busyArmed = true;

    /// <summary>Records user input at <paramref name="now"/> (time since launch); safe from any thread.</summary>
    internal void Activity(TimeSpan now)
    {
        Volatile.Write(ref lastInput, now.Ticks);
        Volatile.Write(ref quietArmed, true);
        Volatile.Write(ref busyArmed, true);
    }

    /// <summary>True when a compaction should run now. Called periodically from one thread with the process CPU time and
    /// the GC's committed bytes.</summary>
    internal bool ShouldTrim(TimeSpan now, TimeSpan cpu, long committed)
    {
        var elapsed = now - lastTick;
        if (elapsed > TimeSpan.Zero && (cpu - lastCpu) / elapsed > BusyCpu)
        {
            lastBusy = now;
            Volatile.Write(ref quietArmed, true);
        }
        lastTick = now;
        lastCpu = cpu;
        if (now < StartupGrace) return false;
        var inputIdle = now - TimeSpan.FromTicks(Volatile.Read(ref lastInput));
        var quiet = Volatile.Read(ref quietArmed) && inputIdle >= IdleFor && now - lastBusy >= IdleFor;
        var busy = inputIdle >= BusyIdleFor && now - lastBusy < IdleFor &&
            (Volatile.Read(ref busyArmed) || now - lastTrim >= BusyInterval && committed >= trimmedCommitted + RegrowBytes);
        if (!quiet && !busy) return false;
        Volatile.Write(ref quietArmed, false);
        Volatile.Write(ref busyArmed, false);
        lastTrim = now;
        return true;
    }

    /// <summary>Discounts the CPU the compaction itself used, so it does not read as activity, and keeps the committed
    /// bytes it left as the base for regrowth.</summary>
    internal void Rebase(TimeSpan now, TimeSpan cpu, long committed)
    {
        lastTick = now;
        lastCpu = cpu;
        trimmedCommitted = committed;
    }

    internal static void Start()
    {
        var trim = new IdleMemoryTrim();
        var process = Process.GetCurrentProcess();
        var launched = Stopwatch.StartNew();
        // The timer runs on a pool thread, so a compaction never occupies the UI thread.
        var timer = new Timer(_ =>
        {
            try
            {
                process.Refresh();
                var committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
                MemoryCounters.Sample(committed);
                if (!trim.ShouldTrim(launched.Elapsed, process.TotalProcessorTime, committed)) return;
                var before = GC.GetTotalMemory(false);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                var after = GC.GetGCMemoryInfo().TotalCommittedBytes;
                Trace.WriteLine($"Idle memory trim: heap {before >> 20} MB -> {GC.GetTotalMemory(false) >> 20} MB, committed {committed >> 20} MB -> {after >> 20} MB");
                process.Refresh();
                trim.Rebase(launched.Elapsed, process.TotalProcessorTime, after);
                if (MemorySwitches.Current.GpuPurgeSeconds is { } unused) SkiaGpuPurge.Request(TimeSpan.FromSeconds(unused));
            }
            catch (Exception error) { Trace.WriteLine("Idle memory trim: " + error.Message); }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        // Any input to any window counts, handled or not; the handlers only stamp a time.
        void Stamp(object? sender, RoutedEventArgs e) => trim.Activity(launched.Elapsed);
        foreach (var routed in new RoutedEvent[] { InputElement.KeyDownEvent, InputElement.PointerPressedEvent, InputElement.PointerMovedEvent, InputElement.PointerWheelChangedEvent })
            routed.AddClassHandler(typeof(InputElement), Stamp, RoutingStrategies.Tunnel, true);
        Rooted = timer;
    }

    private static Timer? Rooted;
}
#endif