#if !ANDROID && !BROWSER
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Ghostty.Avalonia;

using SkiaSharp;

namespace Tereditor.UI;

/// <summary>
/// Memory counters for `dotnet-counters` and the memory log (<see cref="MemoryLog"/>) (provider <c>Tereditor-Memory</c>, scripts/README.md): the process footprint and its
/// graphics share as macOS accounts them, their high-water marks since launch, Skia's GPU memory, Ghostty's render targets and
/// the terminal replay buffers. Only builds with EventSource support have them (the instrumented NativeAOT build): the app's other
/// builds, JIT and Debug runs included, turn EventSource off because the project publishes NativeAOT, so <see cref="Start"/> returns at
/// once and nothing is sampled. Skia is read only while a listener is attached or the memory log samples: each poll asks the UI thread to redraw a 1x1
/// probe in every window, whose draw reads the Skia context on the render thread, so an unwatched app never wakes for it. Until
/// the first probe has drawn, the values it feeds read NaN (not measured), never 0. Ghostty's numbers are read on the counters'
/// thread from the live views and the native totals, so hidden, detached and never-shown terminals count too.
/// </summary>
[EventSource(Name = "Tereditor-Memory")]
internal sealed class MemoryCounters : EventSource
{
    private const double Mb = 1024 * 1024;

    private static MemoryCounters? log;
    private static long peakCommitted, sampledPeakFootprint, graphicsAtPeak, committedAtPeak;
    private static long skiaBudgeted, skiaLimit, skiaOwned, skiaTextures, skiaBuffers, skiaPurgeable, skia4MbTextures, skia32KbBuffers;
    private static long maskedViews, maskedIcons, maskBytes, curtainOverlays;
    private static int probing, skiaProbes, treeProbes, probeDraws;
    private DiagnosticCounter[]? counters;

    /// <summary>The local terminal host's replay and resume buffers in bytes; null when the terminals are remote.</summary>
    internal static Func<long>? TerminalReplayBytes;

    private MemoryCounters() { }

    internal static bool Enabled { get; } = AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out var on) ? on : true;

    internal static void Start()
    {
        if (Enabled) log ??= new MemoryCounters();
    }

    /// <summary>Records high-water marks; called every few seconds from launch by the idle trim's timer (a pool thread).</summary>
    internal static void Sample(long committed)
    {
        if (log is null) return;
        if (committed > Volatile.Read(ref peakCommitted)) Volatile.Write(ref peakCommitted, committed);
        if (MacMemory.Read() is not { } mac || mac.Footprint <= Volatile.Read(ref sampledPeakFootprint)) return;
        // The category split at the largest footprint this sampling saw, so a run attached after the peak still learns its makeup.
        Volatile.Write(ref sampledPeakFootprint, mac.Footprint);
        Volatile.Write(ref graphicsAtPeak, mac.Graphics);
        Volatile.Write(ref committedAtPeak, committed);
    }

    /// <summary>One reading: its counter name and display name, the row title of the memory-footprint table (the memory log writes
    /// these), whether it is in MB, and how to read it on any thread. NaN means not measured.</summary>
    internal readonly record struct Reading(string Name, string Title, string Display, bool Megabytes, Func<double> Read);

    /// <summary>Every reading, shared by the counters and the memory log.</summary>
    internal static Reading[] Readings { get; } = CreateReadings();

    private static Reading[] CreateReadings()
    {
        static double Mega(long bytes) => bytes / Mb;
        // A value the probe feeds is not measured until the probe has run at least once.
        static double Probed(ref int probes, long value, bool mega) => Volatile.Read(ref probes) == 0 ? double.NaN : mega ? Mega(value) : value;
        static Reading Counter(string name, string title, string display, Func<double> read) => new(name, title, display, true, read);
        static Reading Count(string name, string title, string display, Func<double> read) => new(name, title, display, false, read);
        return
        [
            Counter("footprint", "Physical footprint, counter (MB)", "Physical footprint (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.Footprint) : double.NaN),
            Counter("footprint-peak", "Physical footprint peak since launch (MB)", "Physical footprint peak since launch (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.FootprintPeak) : double.NaN),
            Counter("graphics", "Owned graphics memory (MB)", "Owned graphics memory (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.Graphics) : double.NaN),
            Counter("sampled-peak-footprint", "Largest sampled footprint (MB)", "Largest footprint sampled every 5 s since launch", () => Mega(Volatile.Read(ref sampledPeakFootprint))),
            Counter("graphics-at-peak", "Owned graphics memory at that sample (MB)", "Owned graphics memory at that sample", () => Mega(Volatile.Read(ref graphicsAtPeak))),
            Counter("gc-committed-at-peak", "GC committed at that sample (MB)", "GC committed at that sample", () => Mega(Volatile.Read(ref committedAtPeak))),
            Counter("gc-committed", "GC committed (MB)", "GC committed now", () => Mega(GC.GetGCMemoryInfo().TotalCommittedBytes)),
            Counter("gc-committed-peak", "GC committed peak since launch (MB)", "GC committed peak since launch (5 s samples)", () => Mega(Volatile.Read(ref peakCommitted))),
            Counter("skia-gpu-owned", "Skia GPU owned (MB)", "Skia GPU memory it owns (cache, layers, atlases)", () => { RequestProbe(); return Probed(ref skiaProbes, Volatile.Read(ref skiaOwned), true); }),
            Counter("skia-gpu-budgeted", "Skia GPU cache in use (MB)", "Skia GPU resource cache in use", () => Probed(ref skiaProbes, Volatile.Read(ref skiaBudgeted), true)),
            Counter("skia-gpu-limit", "Skia GPU cache limit (MB)", "Skia GPU resource cache limit", () => Probed(ref skiaProbes, Volatile.Read(ref skiaLimit), true)),
            Counter("skia-gpu-textures", "Skia GPU textures (MB)", "Skia GPU textures and render targets it owns", () => Probed(ref skiaProbes, Volatile.Read(ref skiaTextures), true)),
            Counter("skia-gpu-buffers", "Skia GPU buffers (MB)", "Skia GPU buffers it owns (vertex, index, uniform)", () => Probed(ref skiaProbes, Volatile.Read(ref skiaBuffers), true)),
            Counter("skia-gpu-purgeable", "Skia GPU purgeable (MB)", "Skia GPU memory it could free at once", () => Probed(ref skiaProbes, Volatile.Read(ref skiaPurgeable), true)),
            Count("skia-gpu-4mb-textures", "Skia 4 MiB textures", "Skia GPU textures of exactly 4 MiB (compare footprint's 4096K regions)", () => Probed(ref skiaProbes, Volatile.Read(ref skia4MbTextures), false)),
            Count("skia-gpu-32k-buffers", "Skia 32 KiB buffers", "Skia GPU buffers of exactly 32 KiB (compare footprint's 32K regions)", () => Probed(ref skiaProbes, Volatile.Read(ref skia32KbBuffers), false)),
            Count("skia-probes", "Skia probe draws", "Skia probe draws since the counters were enabled", () => Volatile.Read(ref skiaProbes)),
            Counter("skia-font-cache", "Skia glyph cache (MB)", "Skia glyph cache (CPU)", () => Mega(SKGraphics.GetFontCacheUsed())),
            Counter("skia-cpu-cache", "Skia CPU cache (MB)", "Skia resource cache (CPU)", () => Mega(SKGraphics.GetResourceCacheTotalBytesUsed())),
            Counter("skia-cpu-limit", "Skia CPU cache limit (MB)", "Skia resource cache limit (CPU)", () => Mega(SKGraphics.GetResourceCacheTotalByteLimit())),
            Counter("ghostty-targets", "Ghostty targets and kept frames (MB)", "Ghostty render targets of its swap chains, plus frames hidden views keep", () => Ghostty(gpu => gpu.Targets, views => views.KeptFrameBytes)),
            Counter("ghostty-atlas", "Ghostty atlas textures (MB)", "Ghostty font atlas textures (three copies per surface holding a swap chain)", () => Ghostty(gpu => gpu.Atlas, null)),
            Counter("ghostty-buffers", "Ghostty buffers (MB)", "Ghostty cell and uniform buffers", () => Ghostty(gpu => gpu.Buffers, null)),
            Count("ghostty-swap-chains", "Ghostty swap chains", "Ghostty surfaces holding a swap chain (shown, or not yet released)", () => OperatingSystem.IsMacOS() && GhosttyMemory.Gpu() is { } gpu ? gpu.SwapChains : double.NaN),
            Count("ghostty-views", "Ghostty views", "Ghostty texture views alive (shown or not)", () => OperatingSystem.IsMacOS() ? GhosttyMemory.Views().Live : double.NaN),
            Count("ghostty-visible", "Ghostty views shown", "Ghostty texture views shown", () => OperatingSystem.IsMacOS() ? GhosttyMemory.Views().Shown : double.NaN),
            Counter("terminal-replay", "Terminal replay buffers (MB)", "Terminal replay and resume buffers", () => TerminalReplayBytes is { } read ? Mega(read()) : double.NaN),
            Counter("mask-layers", "Mask layers shown, upper bound (MB)", "Opacity mask layers shown, upper bound (Skia scratch textures)", () => Probed(ref treeProbes, Volatile.Read(ref maskBytes), true)),
            Count("masked-scroll-views", "Curtain masks shown", "Scroll views with a curtain mask shown", () => Probed(ref treeProbes, Volatile.Read(ref maskedViews), false)),
            Count("curtain-overlays", "Curtain overlays shown", "Scroll views with curtain overlays shown", () => Probed(ref treeProbes, Volatile.Read(ref curtainOverlays), false)),
            Count("masked-icons", "Masked icons shown", "Masked icons shown", () => Probed(ref treeProbes, Volatile.Read(ref maskedIcons), false)),
            Counter("skia-gpu-purged", "Last idle GPU purge freed (MB)", "Skia GPU memory the last idle purge freed", () => Mega(SkiaGpuPurge.LastPurgedBytes)),
            Count("skia-gpu-purges", "Idle GPU purges", "Idle GPU purges since launch", () => SkiaGpuPurge.Count),
        ];
    }

    protected override void OnEventCommand(EventCommandEventArgs command)
    {
        if (command.Command != EventCommand.Enable || counters is not null) return;
        counters = [.. Readings.Select(reading => new PollingCounter(reading.Name, this, reading.Read) { DisplayName = reading.Display, DisplayUnits = reading.Megabytes ? "MB" : "" })];
        // Probe now, so the first poll after enabling already has numbers.
        RequestProbe();
    }

    // Ghostty's bytes in MB: the native swap-chain totals, plus a view-side share; NaN off macOS or with an older library.
    private static double Ghostty(Func<(long Atlas, long Buffers, long Targets, int SwapChains), long> native, Func<(int Live, int Shown, long KeptFrameBytes), long>? views)
    {
        if (!OperatingSystem.IsMacOS() || GhosttyMemory.Gpu() is not { } gpu) return double.NaN;
        return (native(gpu) + (views is null ? 0 : views(GhosttyMemory.Views()))) / Mb;
    }

    // Called from the counters' timer thread: one probe at a time, all UI work posted. Normal priority: a Background post can
    // wait behind a busy dispatcher for longer than a poll interval.
    internal static void RequestProbe()
    {
        if (Application.Current is null || Interlocked.Exchange(ref probing, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref probing, 0);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) Probe(desktop.Windows);
        }, DispatcherPriority.Normal);
    }

    /// <summary>On the UI thread: counts the windows' opacity masks and asks each window to draw the Skia probe.</summary>
    internal static void Probe(IEnumerable<Window> windows)
    {
        var masks = new MaskCount();
        foreach (var window in windows)
        {
            if (window.IsVisible) CountMasks(window, ref masks);
            if (OverlayLayer.GetOverlayLayer(window) is { } overlay)
            {
                if (overlay.Children.OfType<SkiaProbe>().FirstOrDefault() is not { } probe) overlay.Children.Add(probe = new SkiaProbe());
                probe.InvalidateVisual();
            }
        }
        Volatile.Write(ref maskedViews, masks.Views);
        Volatile.Write(ref maskedIcons, masks.Icons);
        Volatile.Write(ref maskBytes, masks.Bytes);
        Volatile.Write(ref curtainOverlays, masks.Overlays);
        Interlocked.Increment(ref treeProbes);
    }

    /// <summary>For checks: tree walks, probe draws, and probe draws that found a GPU context and read it.</summary>
    internal static int TreeProbes => Volatile.Read(ref treeProbes);
    internal static int ProbeDraws => Volatile.Read(ref probeDraws);
    internal static int SkiaProbes => Volatile.Read(ref skiaProbes);

    internal struct MaskCount
    {
        public long Views, Icons, Bytes, Overlays;
    }

    /// <summary>Counts the opacity masks a window shows and the scratch textures they take, as an upper bound: Skia gives each
    /// mask a layer of its bounds in device pixels for the frame, rounded up as <see cref="ScratchSize"/> does, and keeps it in
    /// its budgeted cache afterwards. Layers of the same size share a texture, so the real number is lower.</summary>
    internal static void CountMasks(Window window, ref MaskCount count, double? scale = null)
    {
        var factor = scale ?? window.RenderScaling;
        foreach (var visual in window.GetVisualDescendants())
        {
            if (!visual.IsEffectivelyVisible) continue;
            if (Tereditor.Plugins.UI.Kit.QuietScroll.IsOverlay(visual)) count.Overlays++;
            if (visual is not Visual { OpacityMask: not null } masked) continue;
            var size = masked.Bounds.Size;
            count.Bytes += (long)ScratchSize(size.Width * factor) * ScratchSize(size.Height * factor) * 4;
            if (masked is Avalonia.Controls.Presenters.ScrollContentPresenter) count.Views++;
            else count.Icons++;
        }
    }

    /// <summary>Skia's approximate-fit size for a scratch texture side (GrResourceProvider::MakeApprox): the next power of two up
    /// to 1024, then the next of 1.5 and 2 times a power of two; at least 16.</summary>
    internal static int ScratchSize(double pixels)
    {
        var value = Math.Max(16, (int)Math.Ceiling(pixels));
        var ceiling = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)value);
        if (ceiling == value || value <= 1024) return ceiling;
        var middle = ceiling / 2 + ceiling / 4;
        return value <= middle ? middle : ceiling;
    }

    private sealed class SkiaProbe : Control
    {
        public SkiaProbe()
        {
            Width = 1;
            Height = 1;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context) => context.Custom(new Operation());
    }

    // Runs on the render thread with the Skia context current.
    private sealed class Operation : ICustomDrawOperation
    {
        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            Interlocked.Increment(ref probeDraws);
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            // A probe without a GPU context (a software renderer) leaves the values unmeasured.
            if (lease.GrContext is not { } gpu) return;
            gpu.GetResourceCacheUsage(out _, out var budgeted);
            using var dump = new Dump();
            gpu.DumpMemoryStatistics(dump);
            var totals = dump.Totals();
            Volatile.Write(ref skiaBudgeted, budgeted);
            Volatile.Write(ref skiaLimit, gpu.GetResourceCacheLimit());
            Volatile.Write(ref skiaOwned, totals.Owned);
            Volatile.Write(ref skiaTextures, totals.Textures);
            Volatile.Write(ref skiaBuffers, totals.Buffers);
            Volatile.Write(ref skiaPurgeable, totals.Purgeable);
            Volatile.Write(ref skia4MbTextures, totals.Textures4Mb);
            Volatile.Write(ref skia32KbBuffers, totals.Buffers32Kb);
            Interlocked.Increment(ref skiaProbes);
        }
    }

    /// <summary>Sums Skia's dump of every GPU resource the context owns, budgeted or not; textures it only wraps (window
    /// drawables, Ghostty's IOSurfaces) are left out. Each resource reports its size, type ("Buffer", "Texture",
    /// "RenderTarget" and so on) and, when it could be freed at once, a purgeable size.</summary>
    internal sealed class Dump() : SKTraceMemoryDump(detailedDump: false, dumpWrappedObjects: false)
    {
        private readonly Dictionary<string, (long Size, long Purgeable, string? Type)> resources = new(StringComparer.Ordinal);

        protected override void OnDumpNumericValue(string dumpName, string valueName, string units, ulong value) => Numeric(dumpName, valueName, units, value);

        protected override void OnDumpStringValue(string dumpName, string valueName, string value) => Text(dumpName, valueName, value);

        internal void Numeric(string dumpName, string valueName, string units, ulong value)
        {
            if (units != "bytes") return;
            var entry = resources.GetValueOrDefault(dumpName);
            if (valueName == "size") entry.Size += (long)value;
            else if (valueName == "purgeable_size") entry.Purgeable += (long)value;
            else return;
            resources[dumpName] = entry;
        }

        internal void Text(string dumpName, string valueName, string value)
        {
            if (valueName != "type") return;
            var entry = resources.GetValueOrDefault(dumpName);
            entry.Type = value;
            resources[dumpName] = entry;
        }

        internal (long Owned, long Textures, long Buffers, long Purgeable, long Textures4Mb, long Buffers32Kb) Totals()
        {
            long owned = 0, textures = 0, buffers = 0, purgeable = 0, textures4Mb = 0, buffers32Kb = 0;
            foreach (var (size, free, type) in resources.Values)
            {
                owned += size;
                purgeable += free;
                // Entries without a type are caches, not GPU resources (the text blob cache).
                if (type is null) continue;
                if (type == "Buffer") { buffers += size; if (size == 32 << 10) buffers32Kb++; }
                else { textures += size; if (size == 4 << 20) textures4Mb++; }
            }
            return (owned, textures, buffers, purgeable, textures4Mb, buffers32Kb);
        }
    }

    /// <summary>The kernel's accounting of this process, as <c>footprint</c> and <c>vmmap</c> report it.</summary>
    internal static class MacMemory
    {
        // task_info(TASK_VM_INFO): struct task_vm_info in osfmk/mach/task_info.h.
        private const int TaskVmInfo = 22;
        private const int PhysFootprintOffset = 144, FootprintPeakOffset = 168, GraphicsFootprintOffset = 272;
        private const int RequiredWords = (GraphicsFootprintOffset + 8) / 4;
        private const int BufferWords = 128;
        private static readonly uint task = OperatingSystem.IsMacOS() ? TaskSelf() : 0;

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "task_info")]
        private static extern unsafe int TaskInfo(uint task, int flavor, int* info, ref uint count);

        private static uint TaskSelf()
        {
            try
            {
                var library = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
                return NativeLibrary.TryGetExport(library, "mach_task_self_", out var self) ? (uint)Marshal.ReadInt32(self) : 0;
            }
            catch (DllNotFoundException) { return 0; }
        }

        internal static unsafe (long Footprint, long FootprintPeak, long Graphics)? Read()
        {
            if (task == 0) return null;
            var info = stackalloc int[BufferWords];
            var count = (uint)BufferWords;
            // An older kernel returns a shorter struct: no numbers rather than wrong ones.
            if (TaskInfo(task, TaskVmInfo, info, ref count) != 0 || count < RequiredWords) return null;
            var bytes = (byte*)info;
            return (*(long*)(bytes + PhysFootprintOffset), *(long*)(bytes + FootprintPeakOffset), *(long*)(bytes + GraphicsFootprintOffset));
        }
    }
}
#endif