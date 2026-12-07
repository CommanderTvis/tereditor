using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Tereditor.A2ui.Avalonia;

public sealed partial class A2uiSurfaceView
{
    /// <summary>The largest image the renderer decodes, in bytes, and the widest it keeps in memory, in pixels.</summary>
    internal const int MaxImageBytes = 10 * 1024 * 1024, MaxImageWidth = 2048;

    /// <summary>
    /// An image or a video poster: data: URLs decode at once, local paths load through the host at once, web addresses
    /// wait for a click on "Load image" (which shows the address) unless the user chose to always load them.
    /// </summary>
    private sealed class MediaState
    {
        private readonly A2uiSurfaceView view;
        private readonly Image image = new() { Stretch = Stretch.Uniform };
        private readonly Button gate = new() { Classes = { "a2ui-button" }, IsVisible = false };
        private readonly TextBlock note = new() { Classes = { "a2ui-address" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        private CancellationTokenSource? load;
        private string? url;
        private string? what;

        public MediaState(A2uiSurfaceView view)
        {
            this.view = view;
            gate.Click += (_, _) => Start(clicked: true);
            Root = new Border { Classes = { "a2ui-image", "a2ui-leaf" }, ClipToBounds = true, Child = new Panel { Children = { image, new StackPanel { Children = { gate, note }, Margin = new Thickness(8), VerticalAlignment = VerticalAlignment.Center } } } };
        }

        public Border Root { get; }

        /// <summary>Whether the image shows decoded pixels (for checks).</summary>
        internal bool Loaded => image.Source is not null;

        /// <summary>Whether a web address waits for the user's click (for checks).</summary>
        internal bool Gated => gate.IsVisible;

        internal void Click() => Start(clicked: true);

        public void Show(string address, string fit, string variant, string kind)
        {
            image.Stretch = fit switch { "contain" => Stretch.Uniform, "cover" => Stretch.UniformToFill, "none" => Stretch.None, "scaleDown" => Stretch.Uniform, _ => Stretch.Fill };
            var (width, height, round) = variant switch
            {
                "icon" => (24d, 24d, false),
                "avatar" => (40d, 40d, true),
                "smallFeature" => (100d, 100d, false),
                "largeFeature" => (double.NaN, double.NaN, false),
                "header" => (double.NaN, 200d, false),
                _ => (double.NaN, double.NaN, false)
            };
            Root.Width = width;
            Root.Height = height;
            Root.MaxWidth = variant == "mediumFeature" ? 300 : double.PositiveInfinity;
            Root.MaxHeight = variant switch { "largeFeature" => 400, "mediumFeature" => 300, _ => double.PositiveInfinity };
            Root.MinHeight = double.IsNaN(height) && !Loaded ? 48 : 0;
            Root.CornerRadius = round ? new CornerRadius(20) : new CornerRadius(6);
            Root.HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            if (address == url && kind == what) return;
            url = address;
            what = kind;
            Start(clicked: false);
        }

        public void Cancel()
        {
            load?.Cancel();
            load = null;
        }

        private void Notice(string? text, bool showGate = false, string? host = null)
        {
            note.Text = text;
            note.IsVisible = text is not null;
            gate.IsVisible = showGate;
            if (showGate)
            {
                gate.Content = what == "poster" ? "Load poster" : "Load image";
                AutomationProperties.SetName(gate, $"Load image from {host}");
                ToolTip.SetTip(gate, url);
            }
        }

        private void Start(bool clicked)
        {
            Cancel();
            image.Source = null;
            var media = A2uiUrls.Media(url);
            if (media is null)
            {
                Notice(string.IsNullOrWhiteSpace(url) ? null : "This image address is not allowed.");
                return;
            }
            if (media.Kind == A2uiMediaKind.Web && !clicked && !view.host.LoadWebMediaAutomatically)
            {
                Notice(media.Url, showGate: true, host: Uri.TryCreate(media.Url, UriKind.Absolute, out var parsed) ? parsed.Host : media.Url);
                return;
            }
            Notice("Loading…");
            load = new CancellationTokenSource();
            _ = Load(media, url, load.Token);
        }

        private async Task Load(A2uiMedia media, string? requested, CancellationToken token)
        {
            Bitmap? bitmap = null;
            try
            {
                byte[]? bytes;
                if (media.Kind == A2uiMediaKind.Data) bytes = await Task.Run(() => DecodeData(media.Url), token);
                else bytes = (await view.host.LoadMediaAsync(view.SurfaceId, media.Url, token))?.Bytes;
                if (bytes is { Length: > 0 and <= MaxImageBytes })
                    bitmap = await Task.Run(() =>
                    {
                        using var stream = new MemoryStream(bytes);
                        return Bitmap.DecodeToWidth(stream, MaxImageWidth, BitmapInterpolationMode.MediumQuality);
                    }, token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
            {
                bitmap = null;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || requested != url)
                {
                    bitmap?.Dispose();
                    return;
                }
                image.Source = bitmap;
                Root.MinHeight = 0;
                Notice(bitmap is null ? "The image could not be loaded." : null);
            });
        }

        /// <summary>The bytes of a base64 data: URL, or null (a non-base64 or oversized one is not decoded).</summary>
        internal static byte[]? DecodeData(string url)
        {
            var comma = url.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
            if ((url.Length - comma) / 4 * 3 > MaxImageBytes) return null;
            try { return Convert.FromBase64String(url[(comma + 1)..]); }
            catch (FormatException) { return null; }
        }
    }

    /// <summary>The media state of a node key (for checks).</summary>
    internal (bool Loaded, bool Gated)? MediaFor(string key) => entries.TryGetValue(key, out var entry) && entry.Media is { } media ? (media.Loaded, media.Gated) : null;

    /// <summary>Clicks the "Load image" button of a node key (for checks).</summary>
    internal void ClickMedia(string key)
    {
        if (entries.TryGetValue(key, out var entry)) entry.Media?.Click();
    }
}