#if !ANDROID && !BROWSER
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

namespace Tereditor.UI;

/// <summary>
/// The idle GPU purge, on by default (memory switch <c>TEREDITOR_MEMORY_GPU_PURGE_SECONDS</c>, 30 s; <c>off</c> turns it off): when
/// the idle trim runs, Skia frees the GPU resources (scratch
/// layers, uploaded images, cached paths) that no frame used for that many seconds. Avalonia never purges Skia's cache, so
/// textures of closed documents, hidden panes and old mask layers stay until the budget pushes them out. The purge runs on the
/// render thread, where the context lives: the UI thread only redraws a 1x1 probe, whose draw does it.
/// </summary>
internal static class SkiaGpuPurge
{
    private static long purged, purges;
    private static int pending;

    /// <summary>Bytes the last purge freed from Skia's budgeted cache.</summary>
    internal static long LastPurgedBytes => Interlocked.Read(ref purged);

    /// <summary>How many purges ran since launch.</summary>
    internal static long Count => Interlocked.Read(ref purges);

    /// <summary>Asks for one purge of what was unused for <paramref name="unused"/>. Safe from any thread; at most one waits at a time.</summary>
    internal static void Request(TimeSpan unused)
    {
        if (Application.Current is null || Interlocked.Exchange(ref pending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref pending, 0);
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            foreach (var window in desktop.Windows)
            {
                if (OverlayLayer.GetOverlayLayer(window) is not { } overlay) continue;
                if (overlay.Children.OfType<Probe>().FirstOrDefault() is not { } probe) overlay.Children.Add(probe = new Probe());
                probe.Unused = unused;
                probe.InvalidateVisual();
            }
        }, DispatcherPriority.Background);
    }

    private sealed class Probe : Control
    {
        public TimeSpan Unused;

        public Probe()
        {
            Width = 1;
            Height = 1;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context) => context.Custom(new Operation(Unused));
    }

    // Runs on the render thread with the Skia context current. The draw list keeps the operation and replays it whenever that
    // corner redraws, so it purges only on its first draw.
    private sealed class Operation(TimeSpan unused) : ICustomDrawOperation
    {
        private int ran;

        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.GrContext is not { } gpu || Interlocked.Exchange(ref ran, 1) != 0) return;
            gpu.GetResourceCacheUsage(out _, out var before);
            gpu.PurgeUnusedResources((long)unused.TotalMilliseconds);
            gpu.GetResourceCacheUsage(out _, out var after);
            Interlocked.Exchange(ref purged, Math.Max(0, before - after));
            Interlocked.Increment(ref purges);
        }
    }
}
#endif