using System.Text;
using System.Xml;
using System.Xml.Linq;

using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;

using SkiaSharp;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>
/// A decoded raster or vector picture ready to display in <see cref="PanZoomView"/> or an <see cref="Avalonia.Controls.Image"/>.
/// Vector pictures stay as <see cref="SvgSource"/> (never rasterized), so they remain sharp at any zoom level.
/// </summary>
public sealed class PictureContent : IDisposable
{
    private PictureContent(Bitmap? bitmap, SvgSource? svg, DiagramText? text, string? rawSvg, Size naturalSize)
    {
        Bitmap = bitmap;
        Svg = svg;
        Text = text;
        RawSvg = rawSvg;
        NaturalSize = naturalSize;
    }

    internal static PictureContent FromBitmap(Bitmap bitmap) =>
        new(bitmap, null, null, null, new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height));

    internal static PictureContent FromSvg(SvgSource svg, DiagramText text, string rawSvg, Size naturalSize) =>
        new(null, svg, text, rawSvg, naturalSize);

    /// <summary>The decoded raster bitmap, or null for a vector picture.</summary>
    public Bitmap? Bitmap { get; }

    /// <summary>The parsed vector SVG, or null for a raster picture.</summary>
    public SvgSource? Svg { get; }

    /// <summary>The original SVG text, kept for re-theming and Copy SVG Source.</summary>
    public string? RawSvg { get; }

    /// <summary>Selectable text runs extracted from a vector picture, or null for a raster picture.</summary>
    internal DiagramText? Text { get; }

    /// <summary>The natural size of the picture in pixels (raster) or SVG user units (vector).</summary>
    public Size NaturalSize { get; }

    /// <summary>True when the picture is vector content that stays sharp when scaled up.</summary>
    public bool IsVector => Svg is not null;

    /// <summary>Creates an <see cref="IImage"/> suitable for a plain <see cref="Avalonia.Controls.Image"/> control.</summary>
    public IImage CreateImage() => Svg is not null ? new SvgImage { Source = Svg } : (IImage)Bitmap!;

    public void Dispose()
    {
        Bitmap?.Dispose();
        Svg?.Dispose();
    }
}

/// <summary>
/// Decodes raster and SVG bytes off the UI thread. Rasters keep their natural pixel size up to the width limit
/// (never upscaling small images); SVGs are sanitized inert, themed to the current palette and parsed as vectors.
/// </summary>
public static class PictureDecode
{
    private const int MaxSvgBytes = 4 * 1024 * 1024;
    private const int MaxSvgElements = 25_000;

    private static readonly XNamespace SvgNs = "http://www.w3.org/2000/svg";

    private static readonly HashSet<string> DroppedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "foreignObject", "iframe", "object", "embed", "audio", "video", "handler", "listener", "set",
        "animate", "animateMotion", "animateTransform", "animateColor", "discard"
    };

    private static readonly HashSet<string> InlineRasterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/jpg", "image/gif", "image/webp", "image/bmp"
    };

    /// <summary>
    /// Decodes <paramref name="bytes"/> as either vector SVG or raster <see cref="Bitmap"/> off the UI thread.
    /// Captures the current theme palette on the caller's thread before hopping to the thread pool.
    /// </summary>
    public static Task<PictureContent?> DecodeAsync(byte[] bytes, string? mimeType, string? url, int maxWidth, CancellationToken token)
    {
        var palette = SvgSanitizer.Current();
        return Task.Run(() => Decode(bytes, mimeType, url, maxWidth, palette), token);
    }

    /// <summary>Re-themes and parses raw SVG text off the UI thread (for theme changes).</summary>
    public static Task<PictureContent?> DecodeSvgAsync(string rawSvg, CancellationToken token)
    {
        var palette = SvgSanitizer.Current();
        return Task.Run(() => DecodeSvg(rawSvg, palette), token);
    }

    private static PictureContent? Decode(byte[] bytes, string? mimeType, string? url, int maxWidth, SvgSanitizer.Palette palette)
    {
        if (bytes.Length == 0) return null;
        if (LooksLikeSvg(bytes, mimeType, url))
        {
            if (bytes.Length > MaxSvgBytes) return null;
            var raw = Encoding.UTF8.GetString(bytes);
            return DecodeSvg(raw, palette);
        }
        return DecodeRaster(bytes, maxWidth);
    }

    private static PictureContent? DecodeSvg(string rawSvg, SvgSanitizer.Palette palette)
    {
        if (SanitizeInert(rawSvg, palette) is not { } inert) return null;
        SvgSource? loaded = null;
        try
        {
            loaded = SvgSource.LoadFromSvg(inert);
            if (loaded.Picture is not { CullRect: { Width: > 0, Height: > 0 } cull })
            {
                loaded.Dispose();
                return null;
            }
            var text = DiagramText.From(loaded.Svg?.Model, outline: false);
            return PictureContent.FromSvg(loaded, text, rawSvg, new Size(cull.Width, cull.Height));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            loaded?.Dispose();
            return null;
        }
    }

    private static PictureContent? DecodeRaster(byte[] bytes, int maxWidth)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;
            stream.Position = 0;
            // Only downscale rasters that exceed the memory limit; never upscale a small image beyond its natural size.
            var bitmap = info.Width > maxWidth
                ? Bitmap.DecodeToWidth(stream, maxWidth, BitmapInterpolationMode.MediumQuality)
                : info.Height > maxWidth * 2
                    ? Bitmap.DecodeToHeight(stream, maxWidth * 2, BitmapInterpolationMode.MediumQuality)
                    : new Bitmap(stream);
            return PictureContent.FromBitmap(bitmap);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the media type, URL extension, or leading bytes indicate an SVG document rather than raster pixels.</summary>
    internal static bool LooksLikeSvg(byte[] bytes, string? mimeType, string? url)
    {
        if (mimeType is not null && mimeType.Contains("svg", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsKnownRasterMagic(bytes)) return false;
        if (url is not null && HasSvgExtension(url)) return true;
        var span = bytes.AsSpan();
        // Skip UTF-8 BOM.
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
        var start = 0;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        if (start >= span.Length || span[start] != (byte)'<') return false;
        var prefix = Encoding.UTF8.GetString(span.Slice(start, Math.Min(span.Length - start, 1024)));
        return prefix.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || ((prefix.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
                || prefix.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || prefix.StartsWith("<!--", StringComparison.Ordinal))
                && prefix.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsKnownRasterMagic(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G')
        || (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        || (bytes.Length >= 4 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
        || (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        || (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M');

    private static bool HasSvgExtension(string url)
    {
        var cut = url.IndexOfAny(['?', '#']);
        var path = cut >= 0 ? url.AsSpan(0, cut) : url.AsSpan();
        return path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strips scripts, event handlers, foreign content, DTDs, processing instructions and external references so external
    /// or generated SVGs (including Graphviz / dot outputs with DOCTYPE headers) render safely as inert vectors.
    /// </summary>
    internal static string? SanitizeInert(string svg, SvgSanitizer.Palette palette)
    {
        if (Encoding.UTF8.GetByteCount(svg) > MaxSvgBytes) return null;
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersFromEntities = 0 };
            using var reader = XmlReader.Create(new StringReader(svg), settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException) { return null; }
        if (document.Root is not { Name.LocalName: "svg" } root) return null;
        document.DocumentType?.Remove();
        foreach (var node in document.DescendantNodes().Where(node => node is XProcessingInstruction).ToArray()) node.Remove();
        var elements = root.DescendantsAndSelf().ToArray();
        if (elements.Length > MaxSvgElements) return null;
        foreach (var element in elements)
        {
            if (element.Parent is null && element != root) continue;
            var name = element.Name.LocalName;
            if (element != root && (DroppedElements.Contains(name) || (name.Equals("style", StringComparison.OrdinalIgnoreCase) && HasExternalCss(element.Value))))
            {
                element.Remove();
                continue;
            }
            foreach (var attribute in element.Attributes().ToArray())
            {
                if (attribute.IsNamespaceDeclaration) continue;
                var local = attribute.Name.LocalName;
                if (local.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || local.Equals("base", StringComparison.OrdinalIgnoreCase)
                    || (local.Equals("href", StringComparison.OrdinalIgnoreCase) && !IsSafeHref(attribute.Value, name))
                    || (!local.Equals("href", StringComparison.OrdinalIgnoreCase) && HasExternalCss(attribute.Value)))
                {
                    attribute.Remove();
                }
            }
        }
        var kept = root.DescendantsAndSelf().ToArray();
        foreach (var element in kept)
        {
            if (element.Name.Namespace == XNamespace.None) element.Name = SvgNs + element.Name.LocalName;
            foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                attribute.Value = SvgSanitizer.Theme(attribute.Value, palette);
            if (element.Name.LocalName.Equals("style", StringComparison.OrdinalIgnoreCase))
                element.Value = SvgSanitizer.Theme(element.Value, palette);
        }
        if (root.Attribute("color") is null) root.SetAttributeValue("color", palette.Foreground);
        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static bool IsSafeHref(string value, string element)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('#')) return true;
        if (!element.Equals("image", StringComparison.OrdinalIgnoreCase) || !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        var comma = trimmed.IndexOf(',');
        if (comma < 0) return false;
        var type = trimmed[5..comma].Split(';')[0].Trim();
        return InlineRasterTypes.Contains(type);
    }

    private static bool HasExternalCss(string value)
    {
        if (value.Contains("@import", StringComparison.OrdinalIgnoreCase)
            || value.Contains("expression(", StringComparison.OrdinalIgnoreCase)
            || value.Contains("javascript:", StringComparison.OrdinalIgnoreCase))
            return true;
        for (var index = value.IndexOf("url(", StringComparison.OrdinalIgnoreCase); index >= 0; index = value.IndexOf("url(", index + 4, StringComparison.OrdinalIgnoreCase))
            if (!value[(index + 4)..].TrimStart(' ', '\'', '"').StartsWith('#')) return true;
        return false;
    }
}