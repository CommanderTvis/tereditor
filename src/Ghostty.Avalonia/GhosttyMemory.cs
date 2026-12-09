using System.Runtime.Versioning;

namespace Ghostty.Avalonia;

/// <summary>
/// What the Metal terminal views hold, for an app's memory counters. Safe from any thread: it never walks a visual tree, so
/// views that are hidden, detached or never shown are counted too.
/// </summary>
[SupportedOSPlatform("macos")]
public static class GhosttyMemory
{
    /// <summary>Live texture views, how many are shown, and the bytes of the last frames hidden ones still keep.</summary>
    public static (int Live, int Shown, long KeptFrameBytes) Views() => GhosttyTextureView.Census();

    /// <summary>
    /// Bytes held by every Ghostty swap chain in the process (one per surface that is shown or not yet released): font atlas
    /// copies (three per surface), cell and uniform buffers, render targets, and the number of surfaces holding one. Null when
    /// the native library predates this export.
    /// </summary>
    public static (long Atlas, long Buffers, long Targets, int SwapChains)? Gpu() => GhosttyTextureView.GpuBytes();
}