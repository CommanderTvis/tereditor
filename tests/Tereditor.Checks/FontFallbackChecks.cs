using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;

namespace Tereditor.Checks;

/// <summary>
/// The workaround for AvaloniaUI/Avalonia#22972 (<see cref="ReadableSystemFonts"/>): a system font that throws while it is
/// read is no match, and every other answer of the platform's font manager passes through. A fake manager stands in for
/// fontconfig, since only Linux hands out such a font.
/// </summary>
internal static class FontFallbackChecks
{
    internal static void Run()
    {
        var unreadable = new ReadableSystemFonts(new Fonts(() => throw new Exception("Unable to read the tables for the file.")));
        Require(!unreadable.TryMatchCharacter(0x767B, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var matched) && matched is null,
            "An unreadable fallback font was not reported as no match.");
        Require(!unreadable.TryCreateGlyphTypeface("Bitmap", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var family) && family is null,
            "An unreadable family match was not reported as no match.");
        var answers = 0;
        var readable = new ReadableSystemFonts(new Fonts(() => { answers++; return false; }));
        readable.TryMatchCharacter(0x767B, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out _);
        readable.TryCreateGlyphTypeface("Any", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _);
        Require(answers == 2 && readable.GetDefaultFontFamilyName() == "Default", "The platform's own answers did not pass through.");
        Console.WriteLine("PASS font fallback: an unreadable system font is no match");
    }

    /// <summary>Under the real Skia font manager, wrapped as the app wraps it on Linux, text that needs a system fallback still lays out.</summary>
    internal static void RunInstalled()
    {
        using var layout = new TextLayout("Sign in 登录", new Typeface(FontFamily.Default), 14, Brushes.Black);
        var runs = layout.TextLines[0].TextRuns.OfType<ShapedTextRun>().ToArray();
        Require(runs.Length > 0 && runs.SelectMany(run => run.ShapedBuffer).All(glyph => glyph.GlyphIndex != 0), "The system fallback found no font for Chinese text.");
        Console.WriteLine("PASS font fallback: the wrapped system font manager still finds a fallback");
    }

    private sealed class Fonts(Func<bool> answer) : IFontManagerImpl
    {
        public string GetDefaultFontFamilyName() => "Default";
        public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) => [];
        public bool TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch, string? familyName,
            CultureInfo? culture, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
        { platformTypeface = null; return answer(); }
        public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
        { platformTypeface = null; return answer(); }
        public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
        { platformTypeface = null; return false; }
        public bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces) { familyTypefaces = null; return false; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}