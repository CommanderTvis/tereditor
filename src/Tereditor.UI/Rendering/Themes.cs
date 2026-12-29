using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

using Tereditor.UI.State;

namespace Tereditor.UI.Rendering;

/// <summary>The theme a preference resolves to; <paramref name="Fallback"/> marks an unavailable or wrong-appearance request.</summary>
public sealed record ThemeResolution(string RequestedId, ThemeManifest Theme, bool Fallback, string? SystemAppearance);

/// <summary>
/// The fixed catalogue of bundled manifests. Adding a theme means adding one Assets/Themes file. A manifest is whole: it inherits
/// from no other theme and holds colors only, no spacing, fonts or motion.
/// </summary>
public static class Themes
{
    public const string DefaultId = "dark";
    /// <summary>
    /// One key per role that themes may vary on its own, even where every bundled theme gives two keys the same color
    /// (<c>header</c> and <c>content</c>). Controls never name these keys: <c>Ui</c>'s brushes say what each is for.
    /// </summary>
    public static IReadOnlyList<string> ColorKeys { get; } =
    [
        "accent", "accentHover", "accentSolid", "onAccent", "bubbleAccent", "background", "header", "content", "sidebar",
        "input", "elevated", "hover", "border", "borderStrong", "text", "muted", "hint", "selection", "selectionForeground",
        "editorSelection", "editorSelectionForeground", "info", "success", "danger", "warning"
    ];
    public static IReadOnlyList<string> NullableKeys { get; } = ["selectionForeground", "editorSelectionForeground"];
    private static readonly string[] AnsiKeys =
    [
        "black", "red", "green", "yellow", "blue", "magenta", "cyan", "white", "brightBlack", "brightRed", "brightGreen",
        "brightYellow", "brightBlue", "brightMagenta", "brightCyan", "brightWhite"
    ];

    public static IReadOnlyList<string> SyntaxKeys { get; } =
    [
        "foreground", "comment", "commentDoc", "keyword", "string", "number", "regexp", "annotation", "tag", "attributeName",
        "attributeValue", "property", "function", "type", "variable", "constant", "operator", "punctuation", "inserted", "deleted",
        "changed", "markupHeading", "markupBold", "markupItalic", "link"
    ];
    /// <summary>Syntax roles a manifest may leave out, each with the role whose color it then takes.</summary>
    public static IReadOnlyDictionary<string, string> OptionalSyntaxKeys { get; } = new Dictionary<string, string>
    {
        ["markupHeading"] = "keyword",
        ["markupBold"] = "type",
        ["markupItalic"] = "string",
        ["link"] = "string"
    };
    private static readonly (string Key, SyntaxStyle Style)[] FontStyleKeys =
    [
        ("bold", SyntaxStyle.Bold), ("italic", SyntaxStyle.Italic), ("underline", SyntaxStyle.Underline),
        ("strikethrough", SyntaxStyle.Strikethrough)
    ];
    private static readonly string[] RootKeys =
        ["$schema", "schemaVersion", "id", "label", "order", "appearance", "contrast", "colors", "ansi", "syntax"];
    private const string HexPattern = "^#[0-9a-f]{6}(?:[0-9a-f]{2})?$";
    private const string IdPattern = "^[a-z0-9](?:[a-z0-9._-]{0,63})$";

    private static IReadOnlyList<ThemeManifest>? all;

    public static IReadOnlyList<ThemeManifest> All => all ??= Load();

    /// <summary>Whether the bundled catalogue can be read: it lives in Avalonia assets, which only a running platform serves.</summary>
    public static bool CatalogueAvailable
    {
        get
        {
            if (all is not null) return true;
            try { return AssetLoader.Exists(new Uri("avares://Tereditor.UI/Assets/theme.schema.json")); }
            catch (InvalidOperationException) { return false; }
        }
    }

    /// <summary>The operating system's appearance as the application inherits it; an unreported appearance reads as light.</summary>
    public static string SystemAppearance => Application.Current?.ActualThemeVariant == ThemeVariant.Dark ? "dark" : "light";

    public static ThemeManifest? Exact(string id) => All.FirstOrDefault(theme => theme.Id == id);

    public static ThemeManifest Resolve(string id) => Exact(id) ?? Exact(DefaultId)!;

    /// <summary>The lowest-order theme of an appearance, preferring the given contrast, then normal contrast.</summary>
    public static ThemeManifest Fallback(string appearance, string? contrast = null)
    {
        var themes = All.Where(theme => theme.Appearance == appearance).ToArray();
        return themes.FirstOrDefault(theme => theme.Contrast == contrast) ??
            themes.FirstOrDefault(theme => theme.Contrast == "normal") ?? themes[0];
    }

    /// <summary>The pair first shown by system mode: the fixed theme fills its own slot, the other matches its contrast.</summary>
    public static SystemThemePair DerivePair(string id)
    {
        var fixedTheme = Resolve(id);
        var pair = new SystemThemePair
        {
            Light = Fallback("light", fixedTheme.Contrast).Id,
            Dark = Fallback("dark", fixedTheme.Contrast).Id
        };
        if (fixedTheme.IsLight) pair.Light = fixedTheme.Id; else pair.Dark = fixedTheme.Id;
        return pair;
    }

    /// <summary>The theme to show for the preferences. A fallback is reported, never written back, so the user's choice returns when its theme does.</summary>
    public static ThemeResolution Resolve(Preferences preferences, string systemAppearance)
    {
        if (preferences.ThemeMode != "system" || preferences.SystemThemePair is not { } pair)
        {
            var exact = Exact(preferences.Theme);
            return new(preferences.Theme, exact ?? Resolve(preferences.Theme), exact is null, null);
        }
        var requested = systemAppearance == "light" ? pair.Light : pair.Dark;
        var match = Exact(requested);
        return match?.Appearance == systemAppearance
            ? new(requested, match, false, systemAppearance)
            : new(requested, Fallback(systemAppearance), true, systemAppearance);
    }

    private static List<ThemeManifest> Load()
    {
        using (var schema = AssetLoader.Open(new Uri("avares://Tereditor.UI/Assets/theme.schema.json")))
        using (var json = JsonDocument.Parse(schema))
            RequireSchemaAgreement(json.RootElement);
        var folder = new Uri("avares://Tereditor.UI/Assets/Themes/");
        var themes = new List<ThemeManifest>();
        foreach (var uri in AssetLoader.GetAssets(folder, null).Where(uri => uri.AbsolutePath.EndsWith(".theme.json", StringComparison.Ordinal)))
        {
            using var stream = AssetLoader.Open(uri);
            using var json = JsonDocument.Parse(stream);
            themes.Add(Parse(json.RootElement, uri.AbsolutePath));
        }
        if (themes.Select(theme => theme.Id).Distinct().Count() != themes.Count) throw new InvalidDataException("Bundled theme ids must be unique.");
        if (themes.All(theme => theme.Id != DefaultId)) throw new InvalidDataException($"The bundled default theme is missing: {DefaultId}");
        if (!themes.Any(theme => theme.IsLight) || themes.All(theme => theme.IsLight))
            throw new InvalidDataException("The bundled theme catalog needs at least one light and one dark theme.");
        return [.. themes.OrderBy(theme => theme.Order).ThenBy(theme => theme.Label, StringComparer.Ordinal).ThenBy(theme => theme.Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The authoring schema editors validate against must describe exactly what <see cref="Parse"/> accepts:
    /// the same keys in the same order, the same patterns, and no additional properties anywhere.
    /// </summary>
    public static void RequireSchemaAgreement(JsonElement schema)
    {
        static void Same(JsonElement section, IEnumerable<string> keys, string name, IEnumerable<string>? optional = null)
        {
            var required = section.GetProperty("required").EnumerateArray().Select(key => key.GetString()!).ToArray();
            var properties = section.GetProperty("properties").EnumerateObject().Select(property => property.Name)
                .Where(property => property != "$schema").ToArray();
            if (!required.SequenceEqual(keys.Except(optional ?? [])) || !properties.SequenceEqual(keys) || section.GetProperty("additionalProperties").GetBoolean())
                throw new InvalidDataException($"theme.schema.json disagrees with the manifest parser on {name}.");
        }
        var definitions = schema.GetProperty("$defs");
        Same(schema, RootKeys.Skip(1), "the manifest's properties");
        Same(definitions.GetProperty("colors"), ColorKeys, "colors");
        Same(definitions.GetProperty("ansi"), AnsiKeys, "ansi");
        Same(definitions.GetProperty("syntax"), SyntaxKeys, "syntax", OptionalSyntaxKeys.Keys);
        var textStyle = definitions.GetProperty("textStyle");
        Same(textStyle, ["color", .. FontStyleKeys.Select(style => style.Key)], "text styles", FontStyleKeys.Select(style => style.Key));
        var nullable = definitions.GetProperty("colors").GetProperty("properties").EnumerateObject()
            .Where(property => property.Value.TryGetProperty("oneOf", out _)).Select(property => property.Name);
        if (!nullable.SequenceEqual(NullableKeys) || definitions.GetProperty("hexColor").GetProperty("pattern").GetString() != HexPattern ||
            schema.GetProperty("properties").GetProperty("id").GetProperty("pattern").GetString() != IdPattern ||
            schema.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetInt32() != 2)
            throw new InvalidDataException("theme.schema.json disagrees with the manifest parser on nullable keys, patterns or version.");
    }

    /// <summary>Strict and all-or-nothing: an unknown, missing or non-canonical entry rejects the whole manifest.</summary>
    public static ThemeManifest Parse(JsonElement root, string source)
    {
        void Known(JsonElement section, IEnumerable<string> keys, string name)
        {
            foreach (var property in section.EnumerateObject())
                if (!keys.Contains(property.Name)) throw new InvalidDataException($"{source}: {name}{property.Name} is not allowed.");
        }
        string Text(string name) => root.GetProperty(name).GetString() is { Length: > 0 } value ? value
            : throw new InvalidDataException($"{source}: {name} must be a non-empty string.");
        Known(root, RootKeys, "");
        if (root.GetProperty("schemaVersion").GetInt32() != 2) throw new InvalidDataException($"{source}: unsupported schema version.");
        var id = Text("id");
        if (!Regex.IsMatch(id, IdPattern)) throw new InvalidDataException($"{source}: id must be a lowercase slug.");
        var appearance = Text("appearance");
        var contrast = Text("contrast");
        if (appearance is not ("light" or "dark") || contrast is not ("normal" or "high"))
            throw new InvalidDataException($"{source}: invalid appearance or contrast.");
        var colors = root.GetProperty("colors");
        Known(colors, ColorKeys, "colors.");
        var palette = ColorKeys.ToDictionary(key => key, key =>
        {
            var value = colors.GetProperty(key);
            if (value.ValueKind == JsonValueKind.Null && NullableKeys.Contains(key)) return (Color?)null;
            return Hex(value.GetString(), $"{source}: colors.{key}");
        });
        var ansi = root.GetProperty("ansi");
        Known(ansi, AnsiKeys, "ansi.");
        var syntax = root.GetProperty("syntax");
        Known(syntax, SyntaxKeys, "syntax.");
        var colorsByRole = new Dictionary<string, Color>();
        var stylesByRole = new Dictionary<string, SyntaxStyle>();
        // A role is a color string, or an object with a color and the font styles to add to it.
        void Role(string key, JsonElement value)
        {
            var field = $"{source}: syntax.{key}";
            if (value.ValueKind != JsonValueKind.Object) { colorsByRole[key] = Hex(value.GetString(), field); return; }
            Known(value, ["color", .. FontStyleKeys.Select(style => style.Key)], $"syntax.{key}.");
            colorsByRole[key] = Hex(value.GetProperty("color").GetString(), field + ".color");
            var font = SyntaxStyle.None;
            foreach (var (name, flag) in FontStyleKeys)
                if (value.TryGetProperty(name, out var on) && on.GetBoolean()) font |= flag;
            if (font != SyntaxStyle.None) stylesByRole[key] = font;
        }
        foreach (var key in SyntaxKeys.Where(key => !OptionalSyntaxKeys.ContainsKey(key))) Role(key, syntax.GetProperty(key));
        foreach (var (key, fallback) in OptionalSyntaxKeys)
            if (syntax.TryGetProperty(key, out var value)) Role(key, value);
            else colorsByRole[key] = colorsByRole[fallback];
        return new(id, Text("label"), root.GetProperty("order").GetInt32(), appearance, contrast, palette,
            [.. AnsiKeys.Select(key => Hex(ansi.GetProperty(key).GetString(), $"{source}: ansi.{key}"))],
            colorsByRole)
        { SyntaxStyles = stylesByRole };
    }

    /// <summary>Canonical lowercase #rrggbb or #rrggbbaa; Avalonia's own parser reads eight digits as #aarrggbb.</summary>
    private static Color Hex(string? value, string field)
    {
        if (value is null || !Regex.IsMatch(value, HexPattern))
            throw new InvalidDataException($"{field} must be a lowercase six- or eight-digit hex color.");
        var number = uint.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (value.Length == 7) number = number << 8 | 0xff;
        return Color.FromArgb((byte)number, (byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8));
    }
}