using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The one avatar of every Forge screen: a round circle for a person or bot, alone, in a menu entry, or overlapping for an item's
/// assignees (up to three, then a +N count). Each shows the login's initial until its
/// image arrives and keeps it when the image fails; the image replaces the initial in the same circle, so nothing moves. The host fetches and
/// saves the bytes (the UI never reaches the network); the UI decodes each address once, off the UI thread, and keeps up to
/// <see cref="Kept"/> decoded images, so scrolling, refreshing and every row of one person never ask again. A failed address is not asked
/// again for a minute. The login is the tooltip.
/// </summary>
public static class ForgeAvatars
{
    internal const int Shown = 3, Kept = 128;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private static readonly Dictionary<string, Bitmap> Decoded = [];
    private static readonly Queue<string> Order = new();
    private static readonly Dictionary<string, Task<Bitmap?>> Flights = [];
    private static readonly Dictionary<string, long> Failed = [];

    /// <summary>Puts an image in the decoded cache as if it had been fetched, so checks need no host. The cache owns it for the life of the process.</summary>
    internal static void Remember(string url, Bitmap bitmap)
    {
        if (Normalize(url) is not { } uri) return;
        lock (Decoded) { Decoded[uri.AbsoluteUri] = bitmap; Order.Enqueue(uri.AbsoluteUri); }
    }

    private static readonly List<Func<string, Uri?>> Keys = [];

    /// <summary>Adds a forge's avatar rule (<see cref="ForgeDefinition.AvatarKey"/>); an address no forge accepts shows the initial only.</summary>
    internal static void Accept(Func<string, Uri?> key)
    {
        lock (Keys) if (!Keys.Contains(key)) Keys.Add(key);
    }

    /// <summary>The address as the first forge that accepts it keys it, when it is public https without user info; null otherwise.</summary>
    internal static Uri? Normalize(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var given) || given.Scheme != Uri.UriSchemeHttps || given.UserInfo.Length > 0) return null;
        Func<string, Uri?>[] keys;
        lock (Keys) keys = [.. Keys];
        foreach (var key in keys)
            if (key(url) is { IsAbsoluteUri: true, IsDefaultPort: true } uri && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0) return uri;
        return null;
    }

    /// <summary>Forgets every decoded image (for checks).</summary>
    internal static void Reset()
    {
        lock (Decoded) { Decoded.Clear(); Order.Clear(); Flights.Clear(); Failed.Clear(); }
    }

    /// <summary>Where a tab's avatar bytes come from: the host, which fetches and saves them; null without a host, so circles keep initials.</summary>
    public static Func<string, Task<byte[]?>>? Source(IPluginUIContext? context) => context is null ? null
        : async url => (await context.RequestAsync(ForgeMethods.Avatar, new ForgeAvatarQuery(url), CancellationToken.None)).Bytes;

    /// <summary>Makes a menu entry show a person as a forge's filter menus do: the picture, the login and the display name when known.</summary>
    public static void Show(MenuItem item, ForgePerson person, Func<string, Task<byte[]?>>? fetch)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Avatar(person, fetch, 20));
        var login = Ui.Text(person.Login, Ui.TextBrush, 13);
        login.FontWeight = FontWeight.SemiBold;
        row.Children.Add(login);
        if (person.Name.Length > 0) row.Children.Add(Ui.Text(person.Name, Ui.Muted, 12));
        item.Header = row;
        AutomationProperties.SetName(item, person.Name.Length > 0 ? person.Login + ", " + person.Name : person.Login);
    }

    public static Control Stack(IReadOnlyList<ForgePerson> people, Func<string, Task<byte[]?>>? fetch)
    {
        var stack = new StackPanel { Name = "ForgeAssignees", Orientation = Orientation.Horizontal, Spacing = -4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var person in people.Take(Shown)) stack.Children.Add(Avatar(person, fetch));
        if (people.Count > Shown)
        {
            var more = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = Ui.Elevated, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), Child = Ui.Text("+" + (people.Count - Shown), Ui.Muted, 12) };
            ((TextBlock)more.Child).HorizontalAlignment = HorizontalAlignment.Center;
            ToolTip.SetTip(more, string.Join(", ", people.Skip(Shown).Select(p => p.Login)));
            stack.Children.Add(more);
        }
        return stack;
    }

    /// <summary>One circle: the initial, then the picture in its place, both at <paramref name="size"/>.</summary>
    public static Border Avatar(ForgePerson person, Func<string, Task<byte[]?>>? fetch, double size = 24)
    {
        var initial = Ui.Text(person.Login.Length > 0 ? person.Login[..1].ToUpperInvariant() : "·", Ui.TextBrush, 12);
        initial.HorizontalAlignment = HorizontalAlignment.Center;
        var face = new Grid { Children = { initial, Ring(size) } };
        var avatar = new Border { Name = "ForgeAvatar" + person.Login, Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), ClipToBounds = true, Background = Ui.Elevated, Child = face };
        ToolTip.SetTip(avatar, person.Login);
        if (Normalize(person.AvatarUrl) is not { } uri) return avatar;
        var key = uri.AbsoluteUri;
        Bitmap? ready;
        lock (Decoded) Decoded.TryGetValue(key, out ready);
        if (ready is not null) Face(avatar, Picture(ready));
        else if (fetch is not null) _ = ShowAsync(avatar, key, person.AvatarUrl, fetch);
        return avatar;
    }

    private static Image Picture(Bitmap bitmap)
    {
        var picture = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(picture, BitmapInterpolationMode.HighQuality);
        return picture;
    }

    /// <summary>The 1 px border, drawn over the picture so the circle's edge is one clean line and not the picture's rim.</summary>
    private static Border Ring(double size) => new() { Name = "ForgeAvatarRing", CornerRadius = new CornerRadius(size / 2), BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), IsHitTestVisible = false };

    /// <summary>What a circle shows under its ring: the initial, then the picture.</summary>
    internal static Control? Face(Border avatar) => (avatar.Child as Grid)?.Children[0];

    private static void Face(Border avatar, Control content) => ((Grid)avatar.Child!).Children[0] = content;

    private static async Task ShowAsync(Border avatar, string key, string url, Func<string, Task<byte[]?>> fetch)
    {
        var bitmap = await Flight(key, url, fetch);
        if (bitmap is not null) await Dispatcher.UIThread.InvokeAsync(() => Face(avatar, Picture(bitmap)));
    }

    private static Task<Bitmap?> Flight(string key, string url, Func<string, Task<byte[]?>> fetch)
    {
        lock (Decoded)
        {
            if (Decoded.TryGetValue(key, out var done)) return Task.FromResult<Bitmap?>(done);
            if (Flights.TryGetValue(key, out var running)) return running;
            if (Failed.TryGetValue(key, out var at) && Environment.TickCount64 - at < RetryAfter.TotalMilliseconds) return Task.FromResult<Bitmap?>(null);
            return Flights[key] = Task.Run(() => LoadAsync(key, url, fetch));
        }
    }

    private static async Task<Bitmap?> LoadAsync(string key, string url, Func<string, Task<byte[]?>> fetch)
    {
        Bitmap? bitmap = null;
        try
        {
            if (await fetch(url) is { } bytes)
            {
                using var memory = new MemoryStream(bytes);
                bitmap = new Bitmap(memory);
            }
        }
        // Whatever goes wrong (host error, undecodable bytes) leaves the initial in the circle.
        catch (Exception error) when (error is not OutOfMemoryException) { }
        lock (Decoded)
        {
            Flights.Remove(key);
            if (bitmap is null) Failed[key] = Environment.TickCount64;
            else
            {
                Decoded[key] = bitmap;
                Order.Enqueue(key);
                while (Order.Count > Kept) Decoded.Remove(Order.Dequeue());
            }
        }
        return bitmap;
    }
}