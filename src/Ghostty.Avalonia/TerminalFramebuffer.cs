using System.Diagnostics;

using Avalonia;

using SkiaSharp;

namespace Ghostty.Avalonia;

// Retained rows/framebuffer inspired by Royal Apps' RoyalTerminal (MIT).
// Pinned sources and attribution: README.md, "Skia rendering design".
internal readonly record struct RowAppearance(uint Background, uint Foreground, int CursorX,
    uint CursorColor, byte CursorStyle, bool CursorOn, bool Focused, string Preedit, int Images);

internal sealed unsafe class TerminalRowPicture
{
    private static long sequence;
    private int references = 1;
    private readonly Cell[] cells;
    private readonly uint[] text;
    private readonly uint textStart;
    private readonly RowAppearance appearance;
    internal long Id { get; } = Interlocked.Increment(ref sequence);
    internal SKPicture Picture { get; }

    internal TerminalRowPicture(Frame frame, int row, RowAppearance appearance, SKPicture picture)
    {
        this.appearance = appearance;
        Picture = picture;
        cells = new ReadOnlySpan<Cell>(frame.Cells + row * frame.Columns, frame.Columns).ToArray();
        var first = 0;
        while (first < cells.Length && cells[first].Length == 0) first++;
        var last = cells.Length - 1;
        while (last >= first && cells[last].Length == 0) last--;
        textStart = first < cells.Length ? cells[first].Text : 0;
        var end = last >= first ? cells[last].Text + cells[last].Length : 0;
        text = new ReadOnlySpan<uint>(frame.Text + textStart, (int)(end - textStart)).ToArray();
    }

    internal bool Matches(Frame frame, int row, RowAppearance next)
    {
        if (appearance != next || cells.Length != frame.Columns) return false;
        for (var x = 0; x < cells.Length; x++)
        {
            var a = cells[x]; var b = frame.Cells[row * frame.Columns + x];
            if (a.Length != b.Length || a.Wide != b.Wide || a.Underline != b.Underline || a.Flags != b.Flags ||
                a.Foreground != b.Foreground || a.Background != b.Background || a.UnderlineColor != b.UnderlineColor ||
                a.Length != 0 && !text.AsSpan((int)(a.Text - textStart), a.Length).SequenceEqual(new ReadOnlySpan<uint>(frame.Text + b.Text, b.Length))) return false;
        }
        return true;
    }

    internal void Retain() => Interlocked.Increment(ref references);
    internal void Release() { if (Interlocked.Decrement(ref references) == 0) Picture.Dispose(); }
}

internal sealed class TerminalFramebuffer : IDisposable
{
    private readonly object gate = new();
    private SKSurface? surface;
    private GRContext? context;
    private SKImageInfo info;
    private double scale;
    private long[] versions = [];
    private bool disposed;
    private bool gpuBacked;
    private long lastDraw;
    private static int liveSurfaces;
    private static long liveBytes;
    internal bool IsGpuBacked { get { lock (gate) return gpuBacked; } }

    /// <summary>Framebuffer surfaces alive in the process, and their pixel bytes: a hidden terminal must hold none.</summary>
    internal static int LiveSurfaces => Volatile.Read(ref liveSurfaces);
    internal static long LiveBytes => Interlocked.Read(ref liveBytes);

    /// <summary>Whether this framebuffer holds a surface now.</summary>
    internal bool HoldsSurface { get { lock (gate) return surface is not null; } }

    /// <summary>How long since the last draw; zero when it never drew.</summary>
    internal TimeSpan IdleFor { get { lock (gate) return lastDraw == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(lastDraw); } }

    /// <summary>
    /// Gives the surface back (a hidden terminal needs none). The row pictures stay with the view, so the next draw recreates the
    /// surface at the pane's size and repaints every row at once, with no blank frame.
    /// </summary>
    internal void Release()
    {
        lock (gate) Free();
    }

    // Under the gate.
    private void Free()
    {
        if (surface is null) return;
        Interlocked.Add(ref liveBytes, -(long)info.BytesSize);
        Interlocked.Decrement(ref liveSurfaces);
        surface.Dispose();
        surface = null;
        versions = [];
    }

    internal void Draw(SKCanvas canvas, GRContext? gpu, Rect bounds, double nextScale, TerminalRowPicture[] rows)
    {
        lock (gate)
        {
            if (disposed || rows.Length == 0) return;
            var next = new SKImageInfo(Math.Max(1, (int)Math.Ceiling(bounds.Width * nextScale)),
                Math.Max(1, (int)Math.Ceiling(bounds.Height * nextScale)), SKColorType.Bgra8888, SKAlphaType.Premul);
            if (surface is null || next != info || context != gpu || scale != nextScale || versions.Length != rows.Length)
            {
                Free();
                surface = gpu is null ? SKSurface.Create(next) : SKSurface.Create(gpu, false, next);
                gpuBacked = gpu is not null && surface is not null;
                surface ??= SKSurface.Create(next);
                info = next; context = gpu; scale = nextScale; versions = new long[rows.Length];
                Interlocked.Increment(ref liveSurfaces);
                Interlocked.Add(ref liveBytes, info.BytesSize);
            }
            lastDraw = Stopwatch.GetTimestamp();
            if (surface is null) throw new InvalidOperationException("Could not allocate the terminal framebuffer.");
            var target = surface.Canvas;
            target.Save();
            target.Scale((float)scale);
            for (var y = 0; y < rows.Length; y++)
            {
                if (versions[y] == rows[y].Id) continue;
                target.DrawPicture(rows[y].Picture);
                versions[y] = rows[y].Id;
            }
            target.Restore();
            using var image = surface.Snapshot();
            var nearest = new SKSamplingOptions(SKFilterMode.Nearest);
            var matrix = canvas.TotalMatrix;
            if (Math.Abs(matrix.ScaleX - nextScale) < 1e-3 && Math.Abs(matrix.ScaleY - nextScale) < 1e-3 && matrix.SkewX == 0 && matrix.SkewY == 0)
            {
                // The framebuffer is already at device density: copy it pixel for pixel from a whole-pixel origin. Stretching it to a
                // fractional destination makes Nearest drop pixel columns, so the same glyph looks thinner in some cells.
                canvas.Save();
                canvas.ClipRect(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height));
                canvas.SetMatrix(SKMatrix.CreateTranslation((float)Math.Round(matrix.TransX), (float)Math.Round(matrix.TransY)));
                canvas.DrawImage(image, 0, 0, nearest, null);
                canvas.Restore();
                return;
            }
            canvas.DrawImage(image, new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height), nearest);
        }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Free(); }
    }
}