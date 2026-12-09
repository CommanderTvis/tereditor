#if !ANDROID && !BROWSER
using System.Globalization;

using SkiaSharp;

namespace Tereditor.UI;

/// <summary>
/// Memory levers read once at startup from environment variables, so one Mac run can measure each with <c>footprint</c> and the
/// <c>Tereditor-Memory</c> counters without a rebuild (scripts/README.md, "Memory switches"; performance/memory-budget.md).
/// An unset or invalid value keeps the default: the idle GPU purge is on (<see cref="DefaultPurgeSeconds"/>; <c>off</c> or
/// <c>0</c> turns it off), the others are off.
/// </summary>
internal sealed record MemorySwitches(int? SkiaGpuMegabytes, int? SkiaCpuMegabytes, int? GpuPurgeSeconds, bool CurtainOverlays)
{
    internal const string SkiaGpuVariable = "TEREDITOR_MEMORY_SKIA_GPU_MB";
    internal const string SkiaCpuVariable = "TEREDITOR_MEMORY_SKIA_CPU_MB";
    internal const string GpuPurgeVariable = "TEREDITOR_MEMORY_GPU_PURGE_SECONDS";
    internal const string CurtainOverlaysVariable = "TEREDITOR_MEMORY_CURTAIN_OVERLAYS";

    /// <summary>Every variable this reads, for the measurement script and the docs.</summary>
    internal static readonly string[] Variables = [SkiaGpuVariable, SkiaCpuVariable, GpuPurgeVariable, CurtainOverlaysVariable];

    // A budget under a few MB makes Skia evict glyph and path textures inside one frame; over 1 GB is a typo.
    private const int MinCacheMegabytes = 4, MaxCacheMegabytes = 1024;
    private const int MinPurgeSeconds = 1, MaxPurgeSeconds = 3600;

    /// <summary>The idle GPU purge's default age: it frees only what no frame used for this long, and only when the idle trim runs.</summary>
    internal const int DefaultPurgeSeconds = 30;

    internal static MemorySwitches Default { get; } = new(null, null, DefaultPurgeSeconds, false);

    /// <summary>The switches of this process, read on first use.</summary>
    internal static MemorySwitches Current { get; } = Read(Environment.GetEnvironmentVariable);

    internal static MemorySwitches Read(Func<string, string?> variable) => new(
        Number(variable(SkiaGpuVariable), MinCacheMegabytes, MaxCacheMegabytes),
        Number(variable(SkiaCpuVariable), MinCacheMegabytes, MaxCacheMegabytes),
        variable(GpuPurgeVariable)?.Trim() is "off" or "0" ? null : Number(variable(GpuPurgeVariable), MinPurgeSeconds, MaxPurgeSeconds) ?? DefaultPurgeSeconds,
        variable(CurtainOverlaysVariable)?.Trim() is "1" or "true" or "on");

    private static int? Number(string? text, int min, int max) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value : null;

    /// <summary>The switches that differ from the default, as <c>NAME=value</c>; empty when none does.</summary>
    internal IReadOnlyList<string> Active()
    {
        var on = new List<string>();
        if (SkiaGpuMegabytes is { } gpu) on.Add($"{SkiaGpuVariable}={gpu}");
        if (SkiaCpuMegabytes is { } cpu) on.Add($"{SkiaCpuVariable}={cpu}");
        if (GpuPurgeSeconds != DefaultPurgeSeconds) on.Add($"{GpuPurgeVariable}={(GpuPurgeSeconds is { } purge ? purge.ToString(CultureInfo.InvariantCulture) : "off")}");
        if (CurtainOverlays) on.Add($"{CurtainOverlaysVariable}=1");
        return on;
    }

    /// <summary>Skia's GPU resource budget in bytes; null keeps Avalonia's default (28.1 MB).</summary>
    internal long? SkiaGpuBytes => SkiaGpuMegabytes is { } megabytes ? megabytes * 1024L * 1024 : null;

    /// <summary>Applies the switches that need no window: the CPU cache limit and the curtain mode. Called once before the first frame.</summary>
    internal void ApplyEarly()
    {
        if (SkiaCpuMegabytes is { } cpu) SKGraphics.SetResourceCacheTotalByteLimit(cpu * 1024L * 1024);
        Tereditor.Plugins.UI.Kit.QuietScroll.OverlayCurtains = CurtainOverlays;
        if (Active() is { Count: > 0 } on) Console.WriteLine("TEREDITOR_MEMORY_SWITCHES " + string.Join(' ', on));
    }
}
#endif