using System.Runtime.InteropServices;

using Tereditor.UI;

namespace Tereditor.Checks;

/// <summary>
/// macOS only (`--mac-app-menu`): builds a native application menu shaped like the one Avalonia exports (About, Settings… with ⌘,,
/// Services, Hide, Quit) through the Objective-C runtime and proves from AppKit state what <see cref="MacAppMenu.Apply"/> leaves on it.
/// It does not open a window or read the real exported menu bar.
/// </summary>
internal static class MacAppMenuChecks
{
    private const string Objc = "/usr/lib/libobjc.A.dylib";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--mac-app-menu reads AppKit and runs on macOS only.");
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        var os = Environment.OSVersion.Version;
        Console.WriteLine($"macOS reported as {os}; this process {(MacAppMenu.ShowsSymbols(os) ? "shows" : "does not show")} the Settings gear.");
        var pool = PoolPush();
        try
        {
            var reference = MacAppMenu.Reference(MacAppMenu.SettingsSymbol) ?? throw new InvalidOperationException("AppKit has no gearshape symbol.");
            Require(reference.Template && !reference.HasBitmap && reference.Width > 0 && reference.Height > 0,
                $"AppKit's own gearshape is a template symbol image without a bitmap: {reference.Description}");
            Console.WriteLine($"Reference gearshape: {reference.Width}x{reference.Height} pt, template, {reference.Description}");

            string[] titles = ["About tereditor…", MacAppMenu.SettingsHeader, "Services", "Hide tereditor", "Quit tereditor"];
            var menu = Menu(titles);

            Require(!MacAppMenu.Apply(menu, new Version(15, 7)), "macOS 15 gets no gear.");
            Require(MacAppMenu.Inspect(menu).All(item => !item.HasImage), "On macOS 15 no application menu item has an image, Settings included.");

            Require(MacAppMenu.Apply(menu, new Version(26, 0)), "macOS 26 puts the gear on Settings….");
            var items = MacAppMenu.Inspect(menu);
            Require(items.Select(item => item.Title).SequenceEqual(titles), "The menu keeps its items.");
            var settings = items.Single(item => item.Title == MacAppMenu.SettingsHeader);
            Console.WriteLine($"Settings… image: {settings.Width}x{settings.Height} pt, template {settings.Template}, bitmap {settings.HasBitmap}, {settings.Description}");
            Require(settings.HasImage, "Settings… has an image on macOS 26.");
            Require(settings.Template, "The Settings… image is a template image, so the menu tints it like its text and the selection highlight.");
            Require(!settings.HasBitmap, "The Settings… image is a symbol, not a bitmap drawn or decoded by the app.");
            Require(settings.Width == reference.Width && settings.Height == reference.Height,
                $"The Settings… image has AppKit's own gearshape size ({reference.Width}x{reference.Height}), not a size the app chose: {settings.Width}x{settings.Height}.");
            Require(settings.Tiff.Length > 0 && settings.Tiff.AsSpan().SequenceEqual(reference.Tiff),
                "The Settings… image renders exactly as AppKit's gearshape symbol.");
            Require(items.Where(item => item.Title != MacAppMenu.SettingsHeader).All(item => !item.HasImage), "No other application menu item gets an image from the app.");
            Require(KeyEquivalent(menu, 1) == ",", "Settings… keeps ⌘,.");

            Require(!MacAppMenu.Apply(menu, new Version(26, 0)), "A second pass leaves the gear as it is.");
            Require(MacAppMenu.Inspect(menu).Single(item => item.Title == MacAppMenu.SettingsHeader).Tiff.AsSpan().SequenceEqual(reference.Tiff), "The gear stays after a second pass.");
        }
        finally { PoolPop(pool); }
        Console.WriteLine("PASS macOS application menu: Settings… carries AppKit's template gearshape symbol on macOS 26 and later, nothing before");
    }

    private static nint Menu(string[] titles)
    {
        var menu = Send(Send(Class("NSMenu"), Selector("alloc")), Selector("init"));
        foreach (var title in titles)
        {
            var key = title == MacAppMenu.SettingsHeader ? "," : "";
            var item = Send(Send(Class("NSMenuItem"), Selector("alloc")), Selector("initWithTitle:action:keyEquivalent:"), Text(title), 0, Text(key));
            Send(menu, Selector("addItem:"), item);
        }
        return menu;
    }

    private static string KeyEquivalent(nint menu, long index) =>
        Marshal.PtrToStringUTF8(Send(Send(SendIndex(menu, Selector("itemAtIndex:"), index), Selector("keyEquivalent")), Selector("UTF8String"))) ?? "";

    private static nint Text(string value) => SendUtf8(Class("NSString"), Selector("stringWithUTF8String:"), value);

    [DllImport(Objc, EntryPoint = "objc_getClass")] private static extern nint Class([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "sel_registerName")] private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint argument);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendIndex(nint receiver, nint selector, long index);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendUtf8(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string argument);
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPush")] private static extern nint PoolPush();
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPop")] private static extern void PoolPop(nint pool);
}