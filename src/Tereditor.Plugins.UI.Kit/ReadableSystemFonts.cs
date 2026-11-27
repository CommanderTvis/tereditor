using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Avalonia;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// Workaround for AvaloniaUI/Avalonia#22972 in 12.2.0: on Linux, fontconfig can answer a family or a missing character
/// with a system font that is not an OpenType or TrueType file (Type 1, bitmap). Reading it throws out of text layout and
/// ends the app. Such a match becomes no match, as in the upstream fix (#22973). Remove it with the first Avalonia
/// release that carries that fix.
/// </summary>
internal sealed class ReadableSystemFonts(IFontManagerImpl inner) : IFontManagerImpl, IDisposable
{
    /// <summary>Wraps the font manager Skia registered; call after the platform services are set up.</summary>
    internal static void Install() => AvaloniaLocator.CurrentMutable.Bind<IFontManagerImpl>()
        .ToConstant(new ReadableSystemFonts(AvaloniaLocator.Current.GetRequiredService<IFontManagerImpl>()));

    public bool TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch, string? familyName,
        CultureInfo? culture, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        try { return inner.TryMatchCharacter(codepoint, fontStyle, fontWeight, fontStretch, familyName, culture, out platformTypeface); }
        catch (Exception error) { return NoMatch("U+" + codepoint.ToString("X4", CultureInfo.InvariantCulture), error, out platformTypeface); }
    }

    public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        try { return inner.TryCreateGlyphTypeface(familyName, style, weight, stretch, out platformTypeface); }
        catch (Exception error) { return NoMatch(familyName, error, out platformTypeface); }
    }

    private bool NoMatch(string asked, Exception error, out IPlatformTypeface? platformTypeface)
    {
        Logger.TryGet(LogEventLevel.Error, LogArea.Fonts)?.Log(this, "Skipped an unreadable system font for {Asked}: {Error}", asked, error.Message);
        platformTypeface = null;
        return false;
    }

    public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface) =>
        inner.TryCreateGlyphTypeface(stream, fontSimulations, out platformTypeface);

    public string GetDefaultFontFamilyName() => inner.GetDefaultFontFamilyName();

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) => inner.GetInstalledFontFamilyNames(checkForUpdates);

    public bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces) =>
        inner.TryGetFamilyTypefaces(familyName, out familyTypefaces);

    public void Dispose() => (inner as IDisposable)?.Dispose();
}