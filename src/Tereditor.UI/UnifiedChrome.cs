namespace Tereditor.UI;

/// <summary>
/// Whether the window has no top bar: its left column is the fixed Projects rail with the project and branch
/// controls on top, and Settings sits behind the gear (or the application menu on a Mac) and About in Settings and the header's context menu. On by default on macOS, on Windows, on Android and in the browser (a phone-sized
/// Android workbench keeps its pages, which have no rail);
/// Linux keeps the top bar and the dock's left column. Checks override it to run either layout on any OS.
/// </summary>
public static class UnifiedChrome
{
    public static bool? Override { get; set; }

    /// <summary>Checks set it to run either header layout on any OS.</summary>
    public static bool? ControlsAtLeftOverride { get; set; }

    /// <summary>
    /// Whether the window's own controls (a Mac's traffic lights) sit at the left of the rail header's first row. Then the add button is at
    /// the row's right end and there is no gear. Otherwise the add button and the gear sit together at the left, after any room the system reserves.
    /// </summary>
    public static bool ControlsAtLeft => ControlsAtLeftOverride ?? OperatingSystem.IsMacOS();

    /// <summary>Checks set it to run the Windows caption buttons on any OS.</summary>
    public static bool? CaptionButtonsOverride { get; set; }

    /// <summary>
    /// Whether the window draws its own minimize, maximize and close buttons at its top right (Windows, which draws no title bar over the
    /// extended client area). They sit where the system puts them, share the row with the rail header's first row, and the window
    /// moves the window itself on a press in that row's blank space.
    /// </summary>
    public static bool CaptionButtons => CaptionButtonsOverride ?? OperatingSystem.IsWindows();

    public static bool Enabled => Override ?? (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid());
}