using System.Text;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.A2ui.Avalonia;

public sealed partial class A2uiSurfaceView
{
    /// <summary>The largest image the renderer decodes, in bytes, and the widest it keeps in memory, in pixels.</summary>
    internal const int MaxImageBytes = 10 * 1024 * 1024, MaxImageWidth = 2048;

    /// <summary>
    /// An image or a video poster: data: URLs decode at once, local paths load through the host at once, web addresses
    /// wait for a click on "Load image" (which shows the address) unless the user chose to always load them.
    /// Feature and header images use the available width (never upscaling rasters beyond natural size; vector SVGs fill
    /// the width and stay sharp) inside the shared <see cref="PanZoomView"/>; small chrome variants and clickable-control
    /// images stay plain.
    /// </summary>
    private sealed class MediaState
    {
        private readonly A2uiSurfaceView view;
        private readonly Image plain = new() { Stretch = Stretch.Uniform };
        private readonly ContentControl zoomedHost = new() { IsVisible = false };
        private readonly Button gate = new() { Classes = { "a2ui-button" }, IsVisible = false };
        private readonly TextBlock note = new() { Classes = { "a2ui-address" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        private readonly Dictionary<PictureContent, int> pinned = [];
        private PanZoomView? panZoom;
        private PictureContent? picture;
        private CancellationTokenSource? load;
        private string? url;
        private string? what;
        private string label = "Image";
        private bool zoomable;
        private double heightCap = MermaidDialog.InlineCap;
        private bool watchingTheme;

        public MediaState(A2uiSurfaceView view)
        {
            this.view = view;
            gate.Click += (_, _) => Start(clicked: true);
            Root = new Border
            {
                Classes = { "a2ui-image", "a2ui-leaf" },
                ClipToBounds = true,
                Child = new Panel
                {
                    Children =
                    {
                        plain,
                        zoomedHost,
                        new StackPanel { Children = { gate, note }, Margin = new Thickness(8), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
        }

        public Border Root { get; }

        /// <summary>Whether the image shows decoded content (for checks).</summary>
        internal bool Loaded => picture is not null;

        /// <summary>Whether the loaded image is vector content (for checks).</summary>
        internal bool IsVector => picture?.IsVector == true;

        /// <summary>Whether a web address waits for the user's click (for checks).</summary>
        internal bool Gated => gate.IsVisible;

        internal void Click() => Start(clicked: true);

        public void Show(string address, string fit, string variant, string kind, string? description = null, bool interactive = true)
        {
            var (width, height, round, fixedSize) = variant switch
            {
                "icon" => (24d, 24d, false, true),
                "avatar" => (40d, 40d, true, true),
                "smallFeature" => (100d, 100d, false, true),
                "largeFeature" => (double.NaN, double.NaN, false, false),
                "header" => (double.NaN, double.NaN, false, false),
                _ => (double.NaN, double.NaN, false, false)
            };
            var nextZoomable = kind == "image" && !fixedSize && interactive;
            var nextCap = variant == "header" ? 200d : MermaidDialog.InlineCap;
            plain.Stretch = fit switch { "contain" => Stretch.Uniform, "cover" => Stretch.UniformToFill, "none" => Stretch.None, "scaleDown" => Stretch.Uniform, _ => Stretch.Fill };
            plain.StretchDirection = fit == "scaleDown" ? StretchDirection.DownOnly : StretchDirection.Both;
            Root.Width = width;
            Root.Height = height;
            Root.MaxWidth = double.PositiveInfinity;
            Root.MaxHeight = kind == "poster" ? 300 : double.PositiveInfinity;
            Root.MinHeight = double.IsNaN(height) && !Loaded ? 48 : 0;
            Root.CornerRadius = round ? new CornerRadius(20) : new CornerRadius(6);
            Root.HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            label = string.IsNullOrWhiteSpace(description) ? "Image" : description;
            heightCap = nextCap;
            if (panZoom is not null) panZoom.HeightCap = heightCap;
            if (zoomable != nextZoomable)
            {
                zoomable = nextZoomable;
                if (picture is not null) Present(picture);
            }
            if (address == url && kind == what) return;
            url = address;
            what = kind;
            Start(clicked: false);
        }

        public void Cancel()
        {
            load?.Cancel();
            load?.Dispose();
            load = null;
            WatchTheme(false);
        }

        public void Dispose()
        {
            Cancel();
            ClearVisual();
        }

        public void Attach()
        {
            if (picture?.RawSvg is not null) WatchTheme(true);
        }

        private void WatchTheme(bool on)
        {
            if (watchingTheme == on) return;
            watchingTheme = on;
            if (on) Ui.ThemeChanged += RethemeSvg;
            else Ui.ThemeChanged -= RethemeSvg;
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

        private void ClearVisual()
        {
            plain.Source = null;
            plain.IsVisible = false;
            panZoom?.Clear();
            zoomedHost.IsVisible = false;
            var previous = picture;
            picture = null;
            WatchTheme(false);
            Release(previous);
        }

        private void Release(PictureContent? content)
        {
            if (content is null || ReferenceEquals(content, picture)) return;
            if (!pinned.ContainsKey(content)) content.Dispose();
        }

        private void Present(PictureContent content)
        {
            if (zoomable)
            {
                plain.Source = null;
                plain.IsVisible = false;
                if (panZoom is null)
                {
                    panZoom = new PanZoomView(content, capped: true, heightCap: heightCap, title: label, openFullscreen: OpenLarge);
                    zoomedHost.Content = panZoom;
                }
                else
                {
                    panZoom.HeightCap = heightCap;
                    panZoom.Update(content);
                }
                zoomedHost.IsVisible = true;
            }
            else
            {
                panZoom?.Clear();
                zoomedHost.IsVisible = false;
                plain.Source = content.CreateImage();
                plain.IsVisible = true;
            }
        }

        private void OpenLarge(Window owner)
        {
            if (picture is not { } current) return;
            pinned[current] = pinned.GetValueOrDefault(current) + 1;
            MermaidDialog.Show(owner, current, label, () =>
            {
                if (pinned.TryGetValue(current, out var count) && count > 1) pinned[current] = count - 1;
                else
                {
                    pinned.Remove(current);
                    if (!ReferenceEquals(current, picture)) current.Dispose();
                }
            });
        }

        private void Start(bool clicked)
        {
            Cancel();
            ClearVisual();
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
            _ = LoadAsync(media, url, load.Token);
        }

        private async Task LoadAsync(A2uiMedia media, string? requested, CancellationToken token)
        {
            PictureContent? decoded = null;
            try
            {
                byte[]? bytes;
                string? mimeType;
                if (media.Kind == A2uiMediaKind.Data)
                {
                    var data = await Task.Run(() => DecodeDataWithMime(media.Url), token);
                    bytes = data?.Bytes;
                    mimeType = data?.MimeType;
                }
                else
                {
                    var file = await view.host.LoadMediaAsync(view.SurfaceId, media.Url, token);
                    bytes = file?.Bytes;
                    mimeType = file?.MimeType;
                }
                if (bytes is { Length: > 0 and <= MaxImageBytes })
                    decoded = await PictureDecode.DecodeAsync(bytes, mimeType, media.Kind == A2uiMediaKind.Data ? null : media.Url, MaxImageWidth, token);
            }
            catch (OperationCanceledException) { decoded?.Dispose(); return; }
            catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
            {
                decoded?.Dispose();
                decoded = null;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || requested != url)
                {
                    decoded?.Dispose();
                    return;
                }
                var previous = picture;
                picture = decoded;
                if (decoded is not null) Present(decoded);
                else ClearVisual();
                Release(previous);
                WatchTheme(decoded?.RawSvg is not null && view.attached);
                Root.MinHeight = 0;
                Notice(decoded is null ? "The image could not be loaded." : null);
            });
        }

        private void RethemeSvg()
        {
            if (picture?.RawSvg is not { } rawSvg) return;
            var requested = url;
            load?.Cancel();
            load?.Dispose();
            load = new CancellationTokenSource();
            var token = load.Token;
            _ = RethemeAsync(rawSvg, requested, token);
        }

        private async Task RethemeAsync(string rawSvg, string? requested, CancellationToken token)
        {
            PictureContent? decoded = null;
            try { decoded = await PictureDecode.DecodeSvgAsync(rawSvg, token); }
            catch (OperationCanceledException) { decoded?.Dispose(); return; }
            if (decoded is null) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || requested != url || picture is null)
                {
                    decoded.Dispose();
                    return;
                }
                var previous = picture;
                picture = decoded;
                Present(decoded);
                Release(previous);
            });
        }

        /// <summary>The bytes of a data: URL (base64, or UTF-8/percent-encoded SVG), or null when unsupported or oversized.</summary>
        internal static byte[]? DecodeData(string url) => DecodeDataWithMime(url)?.Bytes;

        internal static (byte[] Bytes, string? MimeType)? DecodeDataWithMime(string url)
        {
            var comma = url.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
            var header = url[5..comma];
            var semi = header.IndexOf(';');
            var mime = (semi >= 0 ? header[..semi] : header).Trim();
            var payload = url[(comma + 1)..];
            if (header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            {
                if (payload.Length / 4 * 3 > MaxImageBytes) return null;
                try { return (Convert.FromBase64String(payload), mime.Length > 0 ? mime : null); }
                catch (FormatException) { return null; }
            }
            if (!mime.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)) return null;
            if (payload.Length > MaxImageBytes) return null;
            try
            {
                var text = payload.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(payload) : payload;
                var bytes = Encoding.UTF8.GetBytes(text);
                return bytes.Length <= MaxImageBytes ? (bytes, mime) : null;
            }
            catch (UriFormatException) { return null; }
        }
    }

    /// <summary>The media state of a node key (for checks).</summary>
    internal (bool Loaded, bool Gated)? MediaFor(string key) => entries.TryGetValue(key, out var entry) && entry.Media is { } media ? (media.Loaded, media.Gated) : null;

    /// <summary>Whether a loaded image node holds vector content (for checks).</summary>
    internal bool IsVectorMedia(string key) => entries.TryGetValue(key, out var entry) && entry.Media?.IsVector == true;

    /// <summary>Clicks the "Load image" button of a node key (for checks).</summary>
    internal void ClickMedia(string key)
    {
        if (entries.TryGetValue(key, out var entry)) entry.Media?.Click();
    }
}