using System.IO.MemoryMappedFiles;

using Microsoft.Win32.SafeHandles;

namespace Tereditor.Plugins.Isolation;

/// <summary>
/// One surface's frames in memory both processes map (Plugin API spec, UI halves): a few slots, each one whole frame of
/// premultiplied BGRA at the surface's size. The host makes it, as an unnamed file (unlinked at once on Unix, deleted on
/// close on Windows, under <c>/dev/shm</c> where Linux has it), and lends its descriptor to the runner with the answer to
/// <see cref="SurfaceProtocol.Buffer"/>; a runner never sends one. The runner renders into a slot the client is not
/// reading and names it in the frame; the frame's ack returns it, so a slot is written only after the frame that used
/// it was taken.
/// </summary>
public sealed unsafe class SharedFrameBuffer : IDisposable
{
    /// <summary>The one kind of slot made so far: CPU raster pixels, which every host and runner can use.</summary>
    public const string CpuBgra = "cpu-bgra";

    /// <summary>Names reserved for shared GPU textures (a macOS IOSurface, a Windows D3D11 shared handle); none is made yet.</summary>
    public const string IoSurface = "iosurface", D3D11Shared = "d3d11-shared";

    /// <summary>
    /// The kind of buffer a host makes for a runner that can draw into <paramref name="kinds"/> (its preference first, none
    /// meaning the CPU kind): the first one this host can make, else null, and the runner sends tiles.
    /// </summary>
    public static string? Choose(IReadOnlyList<string>? kinds) =>
        kinds is null || kinds.Count == 0 ? CpuBgra : kinds.FirstOrDefault(kind => kind == CpuBgra);

    /// <summary>Slots a buffer holds: the frame the client is reading, the one in flight and the one being drawn.</summary>
    public const int DefaultSlots = 3;

    private readonly FileStream file;
    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private byte* start;
    private int disposed;
    // The owner's hold and every reader's: the mapping goes when the last lets go, so a client still copying a frame out
    // of it never reads unmapped memory after the host replaced or dropped the buffer.
    private int users = 1;

    private SharedFrameBuffer(FileStream file, int width, int height, int slots, long slotBytes)
    {
        (this.file, Width, Height, Slots, SlotBytes) = (file, width, height, slots, slotBytes);
        map = MemoryMappedFile.CreateFromFile(file, null, slots * slotBytes, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        view = map.CreateViewAccessor(0, slots * slotBytes, MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        start = pointer + view.PointerOffset;
    }

    public int Width { get; }
    public int Height { get; }
    public int Slots { get; }
    public long SlotBytes { get; }

    /// <summary>The descriptor the host lends the runner.</summary>
    public SafeFileHandle Handle => file.SafeFileHandle;

    /// <summary>What the host answers with the descriptor.</summary>
    public SurfaceBuffer Description => new(Slots, SlotBytes, CpuBgra);

    /// <summary>The host's side: a new buffer for frames of <paramref name="width"/> by <paramref name="height"/> device pixels.</summary>
    public static SharedFrameBuffer Create(int width, int height, int slots = DefaultSlots)
    {
        if (width is < 1 or > SurfaceLimits.MostSide || height is < 1 or > SurfaceLimits.MostSide || (long)width * height > SurfaceLimits.MostFramePixels)
            throw new ArgumentOutOfRangeException(nameof(width), "A shared frame buffer is at most a surface's largest size.");
        var directory = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        var path = Path.Combine(directory, "tereditor-frames-" + Guid.NewGuid().ToString("N"));
        var options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, options);
        try
        {
            if (!OperatingSystem.IsWindows()) File.Delete(path);
            var slotBytes = 4L * width * height;
            file.SetLength(slots * slotBytes);
            return new SharedFrameBuffer(file, width, height, slots, slotBytes);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The runner's side: maps the buffer the host lent, which must be <paramref name="slots"/> slots of a frame of this
    /// size; the buffer takes the descriptor.
    /// </summary>
    public static SharedFrameBuffer Open(SafeFileHandle descriptor, int width, int height, SurfaceBuffer described)
    {
        if (described.Kind != CpuBgra || described.Slots is < 2 or > 8 || described.SlotBytes != 4L * width * height)
            throw new InvalidDataException("The host lent a frame buffer of another shape.");
        var file = new FileStream(descriptor, FileAccess.ReadWrite, 1);
        try
        {
            if (file.Length < described.Slots * described.SlotBytes) throw new InvalidDataException("The host lent a frame buffer smaller than it said.");
            return new SharedFrameBuffer(file, width, height, described.Slots, described.SlotBytes);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Holds the mapping for a reader; false once it is gone. Each true is paired with <see cref="Release"/>.</summary>
    public bool Acquire()
    {
        while (true)
        {
            var now = Volatile.Read(ref users);
            if (now == 0) return false;
            if (Interlocked.CompareExchange(ref users, now + 1, now) == now) return true;
        }
    }

    /// <summary>A reader is done with the mapping.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref users) != 0) return;
        start = null;
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        map.Dispose();
        file.Dispose();
    }

    /// <summary>One slot's pixels; only while the mapping is held (by its owner, or by a reader that acquired it).</summary>
    public Span<byte> Slot(int index)
    {
        ObjectDisposedException.ThrowIf(start == null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Slots);
        return new Span<byte>(start + index * SlotBytes, (int)SlotBytes);
    }

    /// <summary>
    /// Where one slot starts in this process, for a reader that draws straight from it (the app wraps it as an image without
    /// copying); valid only while the mapping is held.
    /// </summary>
    public nint SlotAddress(int index)
    {
        ObjectDisposedException.ThrowIf(start == null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Slots);
        return (nint)(start + index * SlotBytes);
    }

    /// <summary>Copies the tile at (<paramref name="x"/>, <paramref name="y"/>) out of a slot, row by row, as a raw tile.</summary>
    public void CopyTile(int index, int x, int y, int width, int height, Span<byte> destination)
    {
        var slot = Slot(index);
        var stride = Width * 4;
        for (var row = 0; row < height; row++)
            slot.Slice((y + row) * stride + x * 4, width * 4).CopyTo(destination.Slice(row * width * 4, width * 4));
    }

    /// <summary>The owner lets go; the mapping goes once no reader holds it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Release();
    }
}