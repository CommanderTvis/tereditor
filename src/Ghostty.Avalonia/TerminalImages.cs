using SkiaSharp;

namespace Ghostty.Avalonia;

/// <summary>
/// The Skia copies of the Kitty images on screen, four bytes a pixel beside the terminal's own storage. An image scrolled
/// out of view gives its copy back and is copied again when it returns. UI thread only.
/// </summary>
internal sealed class TerminalImages : IDisposable
{
    private readonly Dictionary<(uint Id, ulong Generation), SKImage> images = [];
    private readonly HashSet<(uint Id, ulong Generation)> shown = [];

    /// <summary>The placements of the last snapshot, in drawing order within each layer.</summary>
    internal ImagePlacement[] Placements { get; private set; } = [];
    internal SKImage? this[uint id, ulong generation] => images.GetValueOrDefault((id, generation));
    internal int Count => images.Count;
    internal long Bytes => images.Values.Sum(image => (long)image.Info.BytesSize);

    internal void Begin(ReadOnlySpan<ImagePlacement> placements)
    {
        Placements = placements.ToArray();
        shown.Clear();
    }

    /// <summary>Marks an image as on screen; true when its copy is already here.</summary>
    internal bool Keep(uint id, ulong generation)
    {
        shown.Add((id, generation));
        return images.ContainsKey((id, generation));
    }

    // Formats as GhosttyKittyImageFormat: RGB, RGBA, PNG (never stored), gray with alpha, gray.
    internal unsafe void Add(uint id, ulong generation, int width, int height, int format, ReadOnlySpan<byte> pixels)
    {
        var channels = format switch { 0 => 3, 1 => 4, 3 => 2, 4 => 1, _ => 0 };
        var count = (long)width * height;
        if (channels == 0 || count <= 0 || count * 4 > int.MaxValue || pixels.Length < count * channels) return;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var data = SKData.Create((int)(count * 4));
        var target = new Span<byte>((void*)data.Data, (int)(count * 4));
        if (channels == 4) pixels[..target.Length].CopyTo(target);
        else
            for (int from = 0, to = 0; to < target.Length; from += channels, to += 4)
            {
                var gray = channels < 3;
                target[to] = pixels[from];
                target[to + 1] = pixels[gray ? from : from + 1];
                target[to + 2] = pixels[gray ? from : from + 2];
                target[to + 3] = channels == 2 ? pixels[from + 1] : (byte)255;
            }
        if (SKImage.FromPixels(info, data, info.RowBytes) is { } image) images[(id, generation)] = image;
    }

    internal void End()
    {
        foreach (var key in images.Keys.Where(key => !shown.Contains(key)).ToArray())
        {
            // A recorded row keeps its own reference for as long as it draws the image.
            images[key].Dispose();
            images.Remove(key);
        }
    }

    public void Dispose()
    {
        foreach (var image in images.Values) image.Dispose();
        images.Clear();
    }
}