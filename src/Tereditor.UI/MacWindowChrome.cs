using System.Runtime.InteropServices;

using Avalonia.Controls;

namespace Tereditor.UI;

/// <summary>
/// macOS 26 (Tahoe) rounds a window by its style: a titled window with a toolbar gets the large radius system windows
/// show, a bare titled window the small one. The extended client area leaves ours bare, so the window gets an empty
/// compact unified toolbar and the native window keeps owning the corner clipping; no app-drawn radius is involved.
/// Full screen has no corners, and AppKit draws a window's toolbar there as an opaque strip over the content, so the
/// window drops the toolbar while it is in full screen and gets it back when it leaves.
/// The large radius also needs an executable linked against the macOS 26 SDK. The stock .NET host is not, so packaging
/// restamps the executable, and a run from source keeps the small corner whatever this class does.
/// </summary>
public static class MacWindowChrome
{
    private const string Objc = "/usr/lib/libobjc.A.dylib";
    private const int UnifiedCompact = 4;
    private const int SeparatorNone = 1;

    /// <summary>Whether the OS version rounds toolbar windows more than bare ones (macOS 26 only).</summary>
    public static bool RoundsByToolbar(Version os) => os.Major == 26;

    /// <summary>
    /// Whether a window in <paramref name="state"/> should hold the toolbar: on macOS 26 only, and never in full screen,
    /// where there are no corners to round and the toolbar would be an empty bar over the content.
    /// </summary>
    public static bool WantsToolbar(Version os, WindowState state) => RoundsByToolbar(os) && state != WindowState.FullScreen;

    /// <summary>
    /// On macOS 26 only, gives the opened <paramref name="window"/> an empty compact toolbar and keeps it in step with the
    /// window state: it goes while the window is in full screen (a window restored straight into full screen never gets
    /// it) and comes back on leaving. Other systems, 27 and later included, are left alone.
    /// </summary>
    public static void Apply(Window window)
    {
        if (!OperatingSystem.IsMacOS() || !RoundsByToolbar(Environment.OSVersion.Version)) return;
        Sync(window);
        window.PropertyChanged += (_, e) => { if (e.Property == Window.WindowStateProperty) Sync(window); };
    }

    private static void Sync(Window window)
    {
        if (window.TryGetPlatformHandle() is not { Handle: not 0 } handle) return;
        try
        {
            if (WantsToolbar(Environment.OSVersion.Version, window.WindowState)) AttachToolbar(handle.Handle);
            else DetachToolbar(handle.Handle);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { }
    }

    private static void DetachToolbar(nint nsWindow)
    {
        var pool = PoolPush();
        try { if (Send(nsWindow, Selector("toolbar")) != 0) Send(nsWindow, Selector("setToolbar:"), 0); }
        finally { PoolPop(pool); }
    }

    private static void AttachToolbar(nint nsWindow)
    {
        var pool = PoolPush();
        try
        {
            if (Send(nsWindow, Selector("toolbar")) != 0) return;
            var identifier = SendUtf8(Class("NSString"), Selector("stringWithUTF8String:"), "TereditorWindow");
            var toolbar = Send(Send(Class("NSToolbar"), Selector("alloc")), Selector("initWithIdentifier:"), identifier);
            SendInt(toolbar, Selector("setShowsBaselineSeparator:"), 0);
            SendInt(nsWindow, Selector("setToolbarStyle:"), UnifiedCompact);
            SendInt(nsWindow, Selector("setTitlebarSeparatorStyle:"), SeparatorNone);
            Send(nsWindow, Selector("setToolbar:"), toolbar);
            // The window retains the toolbar; dropping the alloc's own reference lets a detach free it.
            Send(toolbar, Selector("release"));
        }
        finally { PoolPop(pool); }
    }

    [DllImport(Objc, EntryPoint = "objc_getClass")] private static extern nint Class([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "sel_registerName")] private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint argument);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern void SendInt(nint receiver, nint selector, nint value);
    [DllImport(Objc, EntryPoint = "objc_msgSend")]
    private static extern nint SendUtf8(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string argument);
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPush")] private static extern nint PoolPush();
    [DllImport(Objc, EntryPoint = "objc_autoreleasePoolPop")] private static extern void PoolPop(nint pool);
}