using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using SkiaSharp;

using Tereditor.Checks.E2E;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>Pictures in the Files viewer and in image diffs are drawn: sized, inside their pane, and not blank.</summary>
internal static class ImageChecks
{
    internal static void Run(string root)
    {
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
        Viewer(Path.Combine(root, "image-viewer"));
        Console.WriteLine("PASS image checks");
    }

    // Noise keeps a JPEG near a megabyte, like a photograph.
    private static byte[] Encoded(int width, int height, SKEncodedImageFormat format, int quality = 90)
    {
        using var bitmap = new SKBitmap(width, height);
        var random = new Random(7);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)(x * 255 / width), (byte)(y * 255 / height), (byte)random.Next(256)));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    private static void Viewer(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        IsolatedGit.Run(root, "init", "-b", "main");
        File.WriteAllBytes(Path.Combine(root, "photo.jpg"), Encoded(1142, 1524, SKEncodedImageFormat.Jpeg));
        File.WriteAllBytes(Path.Combine(root, "small.png"), Encoded(40, 30, SKEncodedImageFormat.Png));
        File.WriteAllBytes(Path.Combine(root, "anim.gif"), Convert.FromBase64String("R0lGODlhAQABAIAAAP///wAAACH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
        File.WriteAllBytes(Path.Combine(root, "pic.webp"), Encoded(300, 200, SKEncodedImageFormat.Webp));
        File.WriteAllBytes(Path.Combine(root, "huge.png"), Encoded(4000, 3000, SKEncodedImageFormat.Png));
        File.WriteAllText(Path.Combine(root, "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"200\" height=\"100\"><rect width=\"200\" height=\"100\" fill=\"#f00\"/></svg>");
        using var app = new E2eWorkspace(root);
        IsolatedGit.Run(root, "add", "-A");
        IsolatedGit.Run(root, "commit", "-m", "seed");
        Settle(1500);
        foreach (var name in new[] { "photo.jpg", "small.png", "anim.gif", "pic.webp", "logo.svg", "huge.png" })
        {
            app.Open(name);
            var details = Await<TextBlock>(app, "ImageDetails");
            Until(() => details.Text?.Contains('×') == true || details.Text?.Contains("cannot", StringComparison.Ordinal) == true);
            Require(details.Text!.Contains('×'), name + " is not drawn: " + details.Text);
            var picture = Await<Image>(app, "ImagePicture");
            var pane = app.Window.GetLogicalDescendants().OfType<Grid>().First(grid => grid.Name == "ImageResource" && grid.IsEffectivelyVisible);
            Until(() => picture.Bounds.Width > 0 && picture.Bounds.Height > 0, name + " picture has a size");
            Require(picture.Bounds.Width <= pane.Bounds.Width + .5 && picture.Bounds.Height <= pane.Bounds.Height + .5, $"{name} fits its pane: {picture.Bounds} in {pane.Bounds}");
            if (picture.Bounds.Width >= 40) Require(Painted(app, picture), name + " draws visible pixels.");

            app.Click(Await<ToggleButton>(app, "ImageNatural"));
            Until(() => details.Text!.Contains("100%", StringComparison.Ordinal));
            Settle(300);
            var scroll = picture.GetLogicalAncestors().OfType<ScrollViewer>().First();
            Require(scroll.Extent.Width >= ((Avalonia.Media.Imaging.Bitmap)picture.Source!).PixelSize.Width - 1 && picture.Bounds.Width > 0, $"{name} at 100% scrolls: {scroll.Extent}");
            app.Click(Await<ToggleButton>(app, "ImageFit"));
            Until(() => !picture.GetLogicalAncestors().OfType<ScrollViewer>().Any() && picture.Bounds.Width > 0);
        }
    }

    // True when the captured frame shows more than one color across the picture, so a blank pane fails.
    private static bool Painted(E2eWorkspace app, Image picture)
    {
        Settle(300);
        using var frame = app.Window.CaptureRenderedFrame();
        Require(frame is not null, "The window renders a frame.");
        var origin = picture.TranslatePoint(default, app.Window)!.Value;
        using var locked = frame!.Lock();
        var colors = new HashSet<uint>();
        {
            for (var step = 1; step <= 6; step++)
                for (var line = 1; line <= 6; line++)
                {
                    var x = (int)(origin.X + picture.Bounds.Width * step / 7); var y = (int)(origin.Y + picture.Bounds.Height * line / 7);
                    if (x >= locked.Size.Width || y >= locked.Size.Height) continue;
                    colors.Add((uint)System.Runtime.InteropServices.Marshal.ReadInt32(locked.Address, y * locked.RowBytes + x * 4));
                }
        }
        // A solid picture is one color, but not the pane's own.
        var pane = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(locked.Address, 40 * locked.RowBytes + (int)origin.X * 4 - 4 < 0 ? 0 : 40 * locked.RowBytes + 4);
        return colors.Count > 1 || colors.Single() != pane;
    }

    private static T Await<T>(E2eWorkspace app, string name) where T : Control
    {
        Until(() => app.Window.GetLogicalDescendants().OfType<T>().Any(control => control.Name == name && control.IsEffectivelyVisible));
        return app.Window.GetLogicalDescendants().OfType<T>().First(control => control.Name == name && control.IsEffectivelyVisible);
    }
}
