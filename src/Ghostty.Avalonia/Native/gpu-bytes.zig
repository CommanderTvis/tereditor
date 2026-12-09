// GPU bytes held by every Ghostty renderer's swap chain in the process (font atlas copies, cell and uniform buffers, render
// targets), and how many surfaces hold one. Copied to src/renderer/gav_gpu_bytes.zig. Each renderer publishes what it holds
// under its draw mutex after a draw, a reclaim and a release (Reclaim.patch); gav_ghostty_gpu_bytes (reclaim.zig) reads the
// totals for the embedder's memory counters, from any thread, without touching a surface.
const std = @import("std");

pub const Bytes = struct {
    atlas: usize = 0,
    buffers: usize = 0,
    targets: usize = 0,
    chains: usize = 0,
};

var atlas = std.atomic.Value(usize).init(0);
var buffers = std.atomic.Value(usize).init(0);
var targets = std.atomic.Value(usize).init(0);
var chains = std.atomic.Value(usize).init(0);

/// Replaces one renderer's share of the totals: `previous` is what it published last, and becomes `next`.
pub fn publish(previous: *Bytes, next: Bytes) void {
    move(&atlas, previous.atlas, next.atlas);
    move(&buffers, previous.buffers, next.buffers);
    move(&targets, previous.targets, next.targets);
    move(&chains, previous.chains, next.chains);
    previous.* = next;
}

fn move(total: *std.atomic.Value(usize), from: usize, to: usize) void {
    if (to > from) _ = total.fetchAdd(to - from, .monotonic) else if (from > to) _ = total.fetchSub(from - to, .monotonic);
}

pub fn read() Bytes {
    return .{ .atlas = atlas.load(.monotonic), .buffers = buffers.load(.monotonic), .targets = targets.load(.monotonic), .chains = chains.load(.monotonic) };
}

test "renderers add and remove their shares" {
    var one: Bytes = .{};
    var two: Bytes = .{};
    publish(&one, .{ .atlas = 4 << 20, .buffers = 32 << 10, .targets = 10, .chains = 1 });
    publish(&two, .{ .atlas = 1 << 20, .chains = 1 });
    try std.testing.expectEqual(@as(usize, 5 << 20), read().atlas);
    try std.testing.expectEqual(@as(usize, 2), read().chains);
    publish(&one, .{});
    try std.testing.expectEqual(@as(usize, 1 << 20), read().atlas);
    try std.testing.expectEqual(@as(usize, 0), read().buffers);
    publish(&two, .{});
    try std.testing.expectEqual(Bytes{}, read());
}
