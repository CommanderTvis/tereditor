using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using SkiaSharp;

using Tereditor.Checks.E2E;

using static Tereditor.Checks.E2E.ChangesFixture;
using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>Pictures in the Files viewer and in image diffs are drawn: sized, inside their pane, and not blank.</summary>
internal static class ImageChecks
{
    internal static void Run(string root)
    {
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
        Viewer(Path.Combine(root, "image-viewer"));
        CommitDiffs(Path.Combine(root, "image-diffs"));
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

    // A commit that adds, deletes and changes pictures, reviewed stacked and then one file at a time.
    private static void CommitDiffs(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        IsolatedGit.Run(root, "init", "-b", "main");
        File.WriteAllBytes(Path.Combine(root, "changed.png"), Encoded(40, 20, SKEncodedImageFormat.Png));
        File.WriteAllBytes(Path.Combine(root, "gone.jpg"), Encoded(300, 200, SKEncodedImageFormat.Jpeg));
        File.WriteAllText(Path.Combine(root, "notes.txt"), "one\ntwo\n");
        using var app = new E2eWorkspace(root);
        IsolatedGit.Run(root, "add", "-A");
        IsolatedGit.Run(root, "commit", "-m", "seed");
        File.WriteAllBytes(Path.Combine(root, "changed.png"), Encoded(60, 30, SKEncodedImageFormat.Png));
        File.Delete(Path.Combine(root, "gone.jpg"));
        File.WriteAllBytes(Path.Combine(root, "photo.jpg"), Encoded(1142, 1524, SKEncodedImageFormat.Jpeg));
        File.WriteAllBytes(Path.Combine(root, "added.png"), Encoded(50, 50, SKEncodedImageFormat.Png));
        File.WriteAllText(Path.Combine(root, "notes.txt"), "one\ntwo\nthree\n");
        var deep = Path.Combine(root, "src", "very", "long", "directory", "structure", "for", "testing", "how", "headers", "wrap");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "a-rather-long-file-name-for-the-header.cs"), "class A\n{\n    int x = 1;\n}\n");
        IsolatedGit.Run(root, "add", "-A");
        IsolatedGit.Run(root, "commit", "-m", "pictures");
        var sha = Git(root, "rev-parse", "HEAD").Trim();
        Settle(1000);
        app.Window.OpenCommitChanges(app.Window.WorkspaceRoot, sha);
        Until(() => Review(app) is { } pane && new[] { "changed.png", "gone.jpg", "photo.jpg", "added.png", "notes.txt", "src/very/long/directory/structure/for/testing/how/headers/wrap/a-rather-long-file-name-for-the-header.cs" }.All(path => pane.DiffFor(path) is not null));
        var review = Review(app)!;
        if (Environment.GetEnvironmentVariable("TEREDITOR_IMAGE_CAPTURE") is { Length: > 0 } capture)
        {
            Settle(1500);
            using var frame = app.Window.CaptureRenderedFrame()!;
            using (var output = File.Create(capture)) frame.Save(output, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            Review(app)!.Reveal("src/very/long/directory/structure/for/testing/how/headers/wrap/a-rather-long-file-name-for-the-header.cs");
            Settle(1500);
            using var text = app.Window.CaptureRenderedFrame()!;
            using (var output = File.Create(capture + ".text.png")) text.Save(output, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        // Every card loads its own diff, so wait for each picture and the text to be drawn.
        Until(() => new[] { "photo.jpg", "added.png", "gone.jpg", "changed.png" }.All(path => review.DiffFor(path)!.GetLogicalDescendants().OfType<Grid>().Any(grid => grid.Name == "ImageDiff")));
        Settle(500);
        string Heading(string path) => review.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "ReviewFile")
            .Select(button => button.Content as TextBlock).First(text => text!.Text!.StartsWith(path, StringComparison.Ordinal))!.Text!;
        foreach (var (path, kind) in new[] { ("photo.jpg", "Added"), ("added.png", "Added"), ("gone.jpg", "Deleted"), ("changed.png", "Modified") })
            Require(Heading(path).Contains(kind + " · ", StringComparison.Ordinal) && !Heading(path).Contains("+0", StringComparison.Ordinal), $"The {path} card says what happened to it: {Heading(path)}");
        Require(Heading("notes.txt").Contains(" +", StringComparison.Ordinal) && Heading("notes.txt").Contains(" −", StringComparison.Ordinal), "A text file keeps its line counts: " + Heading("notes.txt"));

        foreach (var path in new[] { "photo.jpg", "added.png", "gone.jpg" })
        {
            var view = review.DiffFor(path)!;
            var pictures = view.GetLogicalDescendants().OfType<Image>().ToArray();
            Require(pictures.Length == 1 && pictures[0].Bounds.Width > 0 && pictures[0].Bounds.Height > 0, $"{path} shows one picture: {pictures.Length} {pictures.FirstOrDefault()?.Bounds}");
            Require(pictures[0].Bounds.Height <= 480.5 && pictures[0].Bounds.Width <= view.Bounds.Width, $"{path} fits its card: {pictures[0].Bounds} in {view.Bounds}");
            Require(!Text(view).Contains("no picture", StringComparison.Ordinal) && !view.GetLogicalDescendants().OfType<ToggleButton>().Any(toggle => toggle.IsEffectivelyVisible),
                $"{path} has no placeholder or mode switch: {Text(view)}");
            Require(view.Bounds.Height < 560, $"{path} card is short: {view.Bounds.Height}");
        }
        var changed = review.DiffFor("changed.png")!;
        var both = changed.GetLogicalDescendants().OfType<Image>().ToArray();
        Require(both.Length == 2 && both[0].Bounds.Width > 0 && both[1].Bounds.Width > 0 && both[1].TranslatePoint(default, changed)!.Value.X > both[0].TranslatePoint(default, changed)!.Value.X,
            "A changed picture shows both sides next to each other.");
        Require(new[] { "2up", "swipe", "onion", "difference" }.All(mode => changed.GetLogicalDescendants().OfType<ToggleButton>().Any(toggle => toggle.Name == "ImageDiffMode_" + mode && toggle.IsEffectivelyVisible)),
            "A changed picture offers every comparison mode.");

        // One file at a time draws the same card.
        app.Click(review.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ReviewSingle"));
        review.Reveal("photo.jpg");
        Until(() => review.DiffFor("photo.jpg") is { } shown && shown.GetLogicalDescendants().OfType<Image>().SingleOrDefault() is { Bounds.Width: > 0 } picture && picture.Bounds.Height > 0, "the photo in One file mode");
        var single = review.DiffFor("photo.jpg")!.GetLogicalDescendants().OfType<Image>().Single();
        Require(single.Bounds.Width <= review.DiffFor("photo.jpg")!.Bounds.Width && Heading("photo.jpg").Contains("Added · ", StringComparison.Ordinal), $"One file shows the same picture card: {single.Bounds}");
        Require(Painted(app, single), "The added photo draws visible pixels.");
    }

    private static Tereditor.UI.ChangesReviewPane? Review(E2eWorkspace app) => app.Window.GetLogicalDescendants().OfType<Tereditor.UI.ChangesReviewPane>().FirstOrDefault();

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
        Require(colors.Count > 0, "The picture is inside the window.");
        return colors.Count > 1 || colors.Single() != pane;
    }

    private static T Await<T>(E2eWorkspace app, string name) where T : Control
    {
        Until(() => app.Window.GetLogicalDescendants().OfType<T>().Any(control => control.Name == name && control.IsEffectivelyVisible));
        return app.Window.GetLogicalDescendants().OfType<T>().First(control => control.Name == name && control.IsEffectivelyVisible);
    }
}