using System.Diagnostics;
using System.Security;

using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;

using SkiaSharp;

namespace Tereditor.Checks;

/// <summary>
/// A system font that cannot be read is no match instead of ending text layout (AvaloniaUI/Avalonia#22972, fixed by #22973).
/// Only FreeType loads such a font, so this runs on Linux: a child process whose fontconfig knows one Type 1 font
/// (Fixtures/UnreadableFont, Avalonia's own test font, MIT), which Skia then hands out by name and as a fallback.
/// </summary>
internal static class FontFallbackChecks
{
    internal const string ChildArgument = "--font-fallback-child";
    private const string Family = "Avalonia Type1 Test";

    internal static void Run()
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("SKIP font fallback: only Linux loads a font that cannot be read."); return; }
        var root = CheckRoot.Create("font-fallback");
        var config = Path.Combine(root, "fonts.conf");
        var fonts = Path.Combine(AppContext.BaseDirectory, "Fixtures", "UnreadableFont");
        File.WriteAllText(config, $"<fontconfig><dir>{SecurityElement.Escape(fonts)}</dir><cachedir>{SecurityElement.Escape(root)}</cachedir></fontconfig>");
        // fontconfig reads its configuration from the process environment once, so the font gets a process of its own.
        var executable = Environment.ProcessPath!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet") start.ArgumentList.Add(typeof(FontFallbackChecks).Assembly.Location);
        start.ArgumentList.Add(ChildArgument);
        start.Environment["FONTCONFIG_FILE"] = config;
        using var child = Process.Start(start)!;
        if (!child.WaitForExit(TimeSpan.FromMinutes(1)))
        {
            child.Kill(entireProcessTree: true);
            throw new InvalidOperationException("The unreadable font check did not end.");
        }
        Require(child.ExitCode == 0, "An unreadable system font was not skipped.");
    }

    internal static void Child()
    {
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
        using (var face = SKFontManager.Default.MatchCharacter('A'))
            Require(face is { FamilyName: Family, TableCount: 0 }, "fontconfig did not hand out the unreadable font, so nothing was checked.");
        Require(!FontManager.Current.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out _),
            "An unreadable fallback font was matched.");
        Require(!FontManager.Current.TryGetGlyphTypeface(new Typeface(Family), out _), "An unreadable family was matched.");
        Console.WriteLine("PASS font fallback: an unreadable system font is no match");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}