
// Frees an occluded surface's render targets on its render thread (appended to apprt/embedded.zig); see Reclaim.patch.
export fn gav_ghostty_reclaim_targets(surface: *Surface) void {
    surface.core_surface.gavReclaimTargets();
}

// The process-wide GPU bytes of Ghostty's swap chains (gpu-bytes.zig): atlas copies, buffers, targets, surfaces holding one.
const gav_gpu_bytes_totals = @import("../renderer/gav_gpu_bytes.zig");
export fn gav_ghostty_gpu_bytes(out: *[4]u64) void {
    const bytes = gav_gpu_bytes_totals.read();
    out.* = .{ bytes.atlas, bytes.buffers, bytes.targets, bytes.chains };
}
