using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>How a syntax role's text is drawn besides its color.</summary>
[Flags]
public enum SyntaxStyle { None = 0, Bold = 1, Italic = 2, Underline = 4, Strikethrough = 8 }

/// <summary>One bundled <c>*.theme.json</c> manifest: the reference's schema-version-2 palette.</summary>
public sealed record ThemeManifest(string Id, string Label, int Order, string Appearance, string Contrast,
    IReadOnlyDictionary<string, Color?> Colors, IReadOnlyList<Color> Ansi, IReadOnlyDictionary<string, Color> Syntax)
{
    /// <summary>The font styles of the <see cref="Syntax"/> roles that have any; a role not listed is plain.</summary>
    public IReadOnlyDictionary<string, SyntaxStyle> SyntaxStyles { get; init; } = new Dictionary<string, SyntaxStyle>();
    public bool IsLight => Appearance == "light";
    public bool IsHighContrast => Contrast == "high";
    public Color this[string key] => Colors[key] ?? throw new KeyNotFoundException(key);
}