using System.Runtime.InteropServices;

using Avalonia.Controls;

namespace Tereditor.UI;

/// <summary>
/// Gives the application menu's Settings… item the image AppKit's own apps show there on macOS 26 (Tahoe) and later: the SF Symbol
/// <c>gearshape</c> as AppKit makes it, a template symbol image that the menu sizes and tints itself. It is set on the native item through the
/// Objective-C runtime, because Avalonia's menu icon path turns any bitmap into a fixed-height, non-template PNG image. Older systems
/// get no image, as native apps there show none. The other application menu items are left as the platform made them.
/// </summary>
public static class MacAppMenu
{
    private const string Objc = "/usr/lib/libobjc.A.dylib";
    private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

    /// <summary>The application menu item that gets the system gear.</summary>
    public const string SettingsHeader = "Settings…";

    /// <summary>The SF Symbol native macOS 26 apps show beside Settings….</summary>
    public const string SettingsSymbol = "gearshape";

    /// <summary>
    /// Whether the system shows symbol images in the application menu: macOS 26 and later. 16 also counts, on the assumption (not verified
    /// here) that Tahoe reports 16.0 to a process linked against an older SDK, as Big Sur reported 10.16; no released macOS is numbered 16 to 25.
    /// </summary>
    public static bool ShowsSymbols(Version os) => os.Major >= 16;

    /// <summary>
    /// Keeps the gear on Settings… whenever AppKit is about to show or search the application menu (its <c>menuNeedsUpdate:</c> and <c>menuWillOpen:</c>), on macOS 26
    /// and later only. Avalonia exports the menu later and keeps its native items for good, so the image set once stays; the check is cheap.
    /// </summary>
    public static void Attach(NativeMenu appMenu)
    {
        if (!OperatingSystem.IsMacOS() || !ShowsSymbols(Environment.OSVersion.Version)) return;
        appMenu.NeedsUpdate += (_, _) => ApplyToMainMenu();
        appMenu.Opening += (_, _) => ApplyToMainMenu();
    }

    private static void ApplyToMainMenu()
    {
        try
        {
            var pool = PoolPush();
            try
            {
                var app = Send(Class("NSApplication"), Selector("sharedApplication"));
                var main = app == 0 ? 0 : Send(app, Selector("mainMenu"));
                if (main == 0 || SendLong(main, Selector("numberOfItems")) == 0) return;
                var appItem = SendIndex(main, Selector("itemAtIndex:"), 0);
                var submenu = appItem == 0 ? 0 : Send(appItem, Selector("submenu"));
                if (submenu != 0) Apply(submenu, Environment.OSVersion.Version);
            }
            finally { PoolPop(pool); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { }
    }

    /// <summary>
    /// Sets the system gear on the item titled <see cref="SettingsHeader"/> in the native <paramref name="nsMenu"/> when <paramref name="os"/>
    /// shows symbols and the item has no image yet. Returns whether it set one.
    /// </summary>
    public static bool Apply(nint nsMenu, Version os)
    {
        if (!OperatingSystem.IsMacOS() || nsMenu == 0 || !ShowsSymbols(os)) return false;
        NativeLibrary.Load(AppKit);
        var pool = PoolPush();
        try { return ApplyCore(nsMenu); }
        finally { PoolPop(pool); }
    }

    private static bool ApplyCore(nint nsMenu)
    {
        var count = SendLong(nsMenu, Selector("numberOfItems"));
        for (long index = 0; index < count; index++)
        {
            var item = SendIndex(nsMenu, Selector("itemAtIndex:"), index);
            if (item == 0 || Title(item) != SettingsHeader) continue;
            if (Send(item, Selector("image")) != 0) return false;
            var image = SystemSymbolImage(SettingsSymbol);
            if (image == 0) return false;
            Send(item, Selector("setImage:"), image);
            return true;
        }
        return false;
    }

    /// <summary>What AppKit holds for one native menu item's image; the macOS checks read it.</summary>
    public sealed record ItemImage(string Title, bool HasImage, bool Template, double Width, double Height, bool HasBitmap, byte[] Tiff, string Description);

    /// <summary>Each item of the native <paramref name="nsMenu"/> and its image as AppKit holds it.</summary>
    public static IReadOnlyList<ItemImage> Inspect(nint nsMenu)
    {
        var items = new List<ItemImage>();
        if (!OperatingSystem.IsMacOS() || nsMenu == 0) return items;
        NativeLibrary.Load(AppKit);
        var pool = PoolPush();
        try
        {
            var count = SendLong(nsMenu, Selector("numberOfItems"));
            for (long index = 0; index < count; index++)
            {
                var item = SendIndex(nsMenu, Selector("itemAtIndex:"), index);
                var image = Send(item, Selector("image"));
                items.Add(image == 0 ? new ItemImage(Title(item), false, false, 0, 0, false, [], "") : Describe(Title(item), image));
            }
        }
        finally { PoolPop(pool); }
        return items;
    }

    /// <summary>A fresh <c>imageWithSystemSymbolName:</c> image, described the same way, to compare an item's image with.</summary>
    public static ItemImage? Reference(string symbol)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        NativeLibrary.Load(AppKit);
        var pool = PoolPush();
        try { return SystemSymbolImage(symbol) is var image && image != 0 ? Describe(symbol, image) : null; }
        finally { PoolPop(pool); }
    }

    private static ItemImage Describe(string title, nint image)
    {
        var size = SendSize(image, Selector("size"));
        var bitmapClass = Class("NSBitmapImageRep");
        var representations = Send(image, Selector("representations"));
        var hasBitmap = false;
        for (long index = 0, count = representations == 0 ? 0 : SendLong(representations, Selector("count")); index < count; index++)
            hasBitmap |= SendBool(SendIndex(representations, Selector("objectAtIndex:"), index), Selector("isKindOfClass:"), bitmapClass) != 0;
        var tiff = Send(image, Selector("TIFFRepresentation"));
        var bytes = tiff == 0 ? [] : new byte[SendLong(tiff, Selector("length"))];
        if (bytes.Length > 0) Marshal.Copy(Send(tiff, Selector("bytes")), bytes, 0, bytes.Length);
        return new ItemImage(title, true, SendBool(image, Selector("isTemplate")) != 0, size.Width, size.Height, hasBitmap, bytes,
            Utf8(Send(image, Selector("description"))));
    }

    private static nint SystemSymbolImage(string symbol) =>
        SendUtf8Arg(Class("NSImage"), Selector("imageWithSystemSymbolName:accessibilityDescription:"),
            SendUtf8(Class("NSString"), Selector("stringWithUTF8String:"), symbol), 0);

    private static string Title(nint item) => Utf8(Send(item, Selector("title")));

    private static string Utf8(nint text) => text == 0 ? "" : Marshal.PtrToStringUTF8(Send(text, Selector("UTF8String"))) ?? "";

    [StructLayout(LayoutKind.Sequential)] private struct Size2 { public double Width, Height; }

    [DllImport(Objc, EntryPoint = "objc_getClass")] private static extern nint Class([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "sel_registerName")] private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint argument);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendUtf8Arg(nint receiver, nint selector, nint first, nint second);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendUtf8(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string argument);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendIndex(nint receiver, nint selector, long index);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern long SendLong(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern byte SendBool(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern byte SendBool(nint receiver, nint selector, nint argument);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern Size2 SendSize(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPush")] private static extern nint PoolPush();
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPop")] private static extern void PoolPop(nint pool);
}