using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>Renders Mermaid source to SVG through Merman's C ABI (version 3).</summary>
public static class MermaidRenderer
{
    public sealed record Result(string? Svg, string? Error);

    /// <summary>A platform renderer with the same Merman options contract, such as the browser WASM runtime.</summary>
    public static Func<string, string, Task<Result>>? PlatformRender { private get; set; }

    internal const string Unavailable = "Mermaid diagrams are not available on this platform.";

    // Merman's "editor" theme preset as Merman 0.11 exports it (export-theme-preset-json): a light and dark pair whose
    // semantic tokens reach every diagram type. Options() keeps its rules and sets the tokens to the app's colors.
    private static readonly Lazy<JsonObject> EditorRecipe = new(() =>
    {
        using var stream = typeof(MermaidRenderer).Assembly.GetManifestResourceStream("Tereditor.Plugins.UI.Kit.Visualization.Merman.editor-theme.json")
            ?? throw new InvalidOperationException("The Merman editor theme is not embedded.");
        return (JsonObject)JsonNode.Parse(stream)!;
    });

    /// <summary>A copy of the embedded editor recipe, which a check compares with the loaded library's own export.</summary>
    internal static JsonObject EditorTheme => (JsonObject)EditorRecipe.Value.DeepClone();

    // Read off the UI thread by Ink(); a reference swap keeps it whole.
    private sealed record Built(string Key, string Json, string Appearance, string Ink);
    private static Built? built;

    /// <summary>
    /// Captures the current appearance as a Merman theme: the editor preset with its tokens set to the design tokens.
    /// Mermaid's base theme derives sequence, state, gantt and the rest from a few primary colors in JavaScript; Merman
    /// does not, and its tree view reads only its own variables, so only the preset's semantic tokens reach every diagram
    /// type. The options are rebuilt only when a color changes.
    /// </summary>
    public static string Options()
    {
        var appearance = Ui.Theme.IsLight ? "light" : "dark";
        (string Token, string Color)[] tokens =
        [
            ("canvas", Hex(Ui.Surface)),
            ("surface", Hex(Ui.Elevated)),
            ("surface-alt", Hex(Ui.Hover)),
            ("text", Hex(Ui.TextBrush)),
            ("subtle-text", Hex(Ui.Muted)),
            ("border", Hex(Ui.BorderBrush)),
            ("line", Hex(Ui.Muted)),
            ("edge-label-background", Hex(Ui.Surface)),
            ("cluster-background", Hex(Ui.Surface)),
            ("cluster-border", Hex(Ui.BorderBrush)),
            ("note-background", Hex(Ui.WarningWash)),
            ("note-border", Hex(Ui.Warning)),
            ("note-text", Hex(Ui.TextBrush)),
            ("actor-background", Hex(Ui.Elevated)),
            ("actor-border", Hex(Ui.BorderBrush)),
            ("actor-text", Hex(Ui.TextBrush)),
            ("gantt-critical", Hex(Ui.Danger))
        ];
        var key = appearance + string.Concat(tokens.Select(token => token.Color));
        if (built is { } cached && cached.Key == key) return cached.Json;
        var recipe = EditorTheme;
        var values = (JsonObject)recipe["design"]!["appearances"]![appearance]!["tokens"]!;
        foreach (var (token, color) in tokens)
            if (values[token] is JsonObject entry) entry["value"] = color;
        var json = new JsonObject
        {
            ["version"] = 3,
            ["theme"] = new JsonObject { ["recipe"] = recipe, ["appearance"] = appearance },
            // Svg.Skia cannot draw <foreignObject> labels; the preview supplies the surface color.
            ["svg"] = new JsonObject { ["pipeline"] = "resvg-safe", ["root_background_color"] = "transparent" }
        }.ToJsonString();
        built = new Built(key, json, appearance, Hex(Ui.TextBrush));
        return json;
    }

    /// <summary>Runs the platform renderer or native parsing and layout off the caller's UI thread.</summary>
    public static async Task<Result> RenderAsync(string source, string options, CancellationToken cancellationToken = default)
        => PlatformRender is { } platform
            ? Finish(await platform(source, options), options)
            : await Task.Run(() => Render(source, options), cancellationToken);

    /// <summary>Blocks on native parsing and layout; call it off the UI thread.</summary>
    public static Result Render(string source, string options)
    {
        if (MermanNative.Execute(MermanNative.OperationSvg, source, options) is not var (code, text)) return new Result(null, Unavailable);
        if (code == 0) return Finish(new Result(text, null), options);
        try { return new Result(null, JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return new Result(null, "The diagram renderer returned an unreadable error."); }
    }

    /// <summary>Whether rendered SVG is a tree view, whose text reads as an indented outline.</summary>
    internal static bool IsTreeView(string svg) => svg.Contains("aria-roledescription=\"treeView\"", StringComparison.Ordinal);

    private static Result Finish(Result result, string options)
        => result.Svg is not { } svg ? result
            : result with { Svg = WithReadableInk(WithoutLabelStroke(WithUnclippedLabels(WithTreemapLabelInk(IsTreeView(svg) ? WithoutTreeRoot(svg) : svg))), options) };

    private static readonly System.Text.RegularExpressions.Regex TreemapLabelRule = new("(\\.treemapLabel\\s*\\{[^}]*?)fill\\s*:[^;}]*;?");

    /// <summary>
    /// A treemap label carries its theme color inline (dark on the editor theme's tiles), and its class rule sets the
    /// diagram's text color. Browsers let the inline color win; Svg.Skia applies the class rule over it, which drew
    /// light labels on the dark theme's bright tiles. Without the rule's fill the inline color wins here too.
    /// </summary>
    internal static string WithTreemapLabelInk(string svg)
        => svg.Contains("aria-roledescription=\"treemap\"", StringComparison.Ordinal) ? TreemapLabelRule.Replace(svg, "$1") : svg;

    private static readonly System.Text.RegularExpressions.Regex LabelViewport = new("(<svg\\b[^>]*?\\bstyle=\"overflow:)hidden(?=[;\"])");

    /// <summary>
    /// Merman 0.11 draws each HTML label as text in a nested SVG viewport sized by its own text estimate, which clips
    /// the label when the drawing font is wider than the estimate (the first and last letters go). The nested viewports
    /// let their text overflow, as Merman 0.7's plain text did; the root keeps its own bounds.
    /// </summary>
    internal static string WithUnclippedLabels(string svg)
    {
        var root = svg.IndexOf("<svg", StringComparison.Ordinal);
        return LabelViewport.Replace(svg, match => match.Index == root ? match.Value : match.Groups[1].Value + "visible");
    }

    // Mermaid's own default ink: near-black text and strokes that Merman still writes as literals in some diagrams.
    private static readonly System.Text.RegularExpressions.Regex InkAttribute =
        new(@"(?<![-\w])(fill|stroke|color)=""(?:#000|#000000|#333|#333333|black)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex InkDeclaration =
        new(@"(?<![-\w])(fill|stroke|color)\s*:\s*(?:#000|#000000|#333|#333333|black|rgb\(\s*0\s*,\s*0\s*,\s*0\s*\))(?=\s*[;}!""])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex InkedOnPurpose = new("<svg\\b[^>]*\\baria-roledescription=\"(?:treemap|kanban)\"");

    private static readonly System.Text.RegularExpressions.Regex FallbackText =
        new("<text\\b[^>]*\\bmerman-foreignobject-fallback-text[^>]*>");
    private static readonly System.Text.RegularExpressions.Regex FillAttribute = new("\\sfill=\"([^\"]*)\"");
    private static readonly System.Text.RegularExpressions.Regex StyleAttribute = new("\\sstyle=\"");

    /// <summary>
    /// Merman draws HTML labels as <c>&lt;text&gt;</c> in a group that carries the node's classes, so a class rule such as
    /// <c>.run&gt;*{fill;stroke;stroke-width}</c> (from <c>classDef</c>) lands on the text as well as on the shape. In
    /// Mermaid the stroke and fill belong to the shape only; the label keeps its own <c>color</c>. Each such text gets an
    /// inline style that pins its stroke off and its fill to the color Merman gave it.
    /// </summary>
    internal static string WithoutLabelStroke(string svg)
        => FallbackText.Replace(svg, match =>
        {
            var tag = match.Value;
            var fill = FillAttribute.Match(tag) is { Success: true } found ? $"fill:{found.Groups[1].Value};" : "";
            var pin = fill + "stroke:none;stroke-width:0;";
            return StyleAttribute.Match(tag) is { Success: true } style
                ? tag.Insert(style.Index + style.Length, pin)
                : tag.Insert(tag.Length - 1, " style=\"" + pin.TrimEnd(';') + "\"");
        });

    /// <summary>
    /// Merman ignores the theme in places and keeps Mermaid's default near-black ink: gantt axis ticks, packet text,
    /// sequence markers, timeline and journey lines, state end markers. On a dark theme that ink is unreadable, so it
    /// becomes the theme's text color; light themes keep it, as it reads on their surfaces. Treemap and kanban labels
    /// keep theirs: the dark editor theme sets them dark on purpose, on its bright tiles and cards.
    /// </summary>
    internal static string WithReadableInk(string svg, string options)
    {
        if (Ink(options) is not { } ink || InkedOnPurpose.IsMatch(svg)) return svg;
        svg = InkAttribute.Replace(svg, match => $"{match.Groups[1].Value}=\"{ink}\"");
        return InkDeclaration.Replace(svg, match => $"{match.Groups[1].Value}:{ink}");
    }

    /// <summary>
    /// Mermaid's tree view (and Merman, which matches it) hangs every top-level node under an implicit root it draws as
    /// a "/" row. The source's first node is the root a reader means, so the implicit row, its connectors and its indent
    /// come out: the drawing shifts up one row and left one level, and the view box shrinks to match.
    /// </summary>
    internal static string WithoutTreeRoot(string svg)
    {
        XDocument document;
        try { document = XDocument.Parse(svg, LoadOptions.PreserveWhitespace); }
        catch (XmlException) { return svg; }
        var root = document.Root!;
        var tree = root.Descendants().FirstOrDefault(element => element.Name.LocalName == "g" && (string?)element.Attribute("class") == "tree-view");
        // Merman 0.11 wraps each label in its own group; 0.7 wrote the labels directly into the tree.
        var labels = tree?.Descendants().Where(element => element.Name.LocalName == "text").ToList() ?? [];
        if (tree is null || labels.Count < 2 || labels[0].Value != "/") return svg;
        if (Number(labels[0], "x") is not { } rootX || Number(labels[0], "y") is not { } rootY || Number(labels[1], "x") is not { } childX) return svg;
        // The implicit root's row starts at the top, so its label sits half a row down; children indent one level.
        var row = rootY * 2;
        var indent = childX - rootX;
        if (labels[0].Parent is { } wrapper && wrapper != tree && wrapper.Elements().Count() == 1) wrapper.Remove();
        else labels[0].Remove();
        foreach (var line in tree.Elements().Where(element => element.Name.LocalName == "line").ToList())
        {
            var (x1, y1, x2, y2) = (Number(line, "x1"), Number(line, "y1"), Number(line, "x2"), Number(line, "y2"));
            // Its own connector stub on its row, the spine that runs from it down to its last child, and the spine's
            // connectors to the top-level rows, which would otherwise poke in at the left edge.
            if (y1 == rootY && y2 == rootY || x1 == rootX && x2 == rootX && y1 == row || x1 == rootX && y1 == y2) line.Remove();
        }
        var existing = (string?)tree.Attribute("transform");
        tree.SetAttributeValue("transform", $"translate({Format(-indent)},{Format(-row)})" + (existing is null ? "" : " " + existing));
        if (((string?)root.Attribute("viewBox"))?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries) is [var minX, var minY, var width, var height]
            && double.TryParse(width, System.Globalization.CultureInfo.InvariantCulture, out var boxWidth)
            && double.TryParse(height, System.Globalization.CultureInfo.InvariantCulture, out var boxHeight))
        {
            var (newWidth, newHeight) = (Math.Max(1, boxWidth - indent), Math.Max(1, boxHeight - row));
            root.SetAttributeValue("viewBox", $"{minX} {minY} {Format(newWidth)} {Format(newHeight)}");
            if ((string?)root.Attribute("style") is { } style)
                root.SetAttributeValue("style", System.Text.RegularExpressions.Regex.Replace(style, @"max-width:\s*[0-9.]+px", $"max-width:{Format(newWidth)}px"));
            if (Number(root, "width") is not null) root.SetAttributeValue("width", Format(newWidth));
            if (Number(root, "height") is not null) root.SetAttributeValue("height", Format(newHeight));
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static double? Number(XElement element, string name)
        => double.TryParse((string?)element.Attribute(name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Format(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    // A translucent token (a wash) is drawn over the diagram's surface, so Merman gets the color that results.
    private static string Hex(ISolidColorBrush brush)
    {
        var color = brush.Color.A < 255 ? Ui.Over(brush.Color, Ui.Surface.Color) : brush.Color;
        return $"#{color.R:x2}{color.G:x2}{color.B:x2}";
    }

    /// <summary>The text color of a dark appearance's options, or null for a light one.</summary>
    private static string? Ink(string options)
    {
        if (built is { } cached && ReferenceEquals(cached.Json, options)) return cached.Appearance == "dark" ? cached.Ink : null;
        try
        {
            var selection = JsonNode.Parse(options)?["theme"];
            if ((string?)selection?["appearance"] is not "dark"
                || selection["recipe"]?["design"]?["appearances"]?["dark"]?["tokens"]?["text"]?["value"] is not JsonValue ink) return null;
            return ink.TryGetValue<string>(out var color) ? color : null;
        }
        catch (JsonException) { return null; }
    }
}