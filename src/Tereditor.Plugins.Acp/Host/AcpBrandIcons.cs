namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// The registry's icons are all one color (checked on all 48 of them): every file uses <c>currentColor</c> and no hard-coded fill, so with Agent icons set to Colored they
/// still draw in the text color. For an agent whose brand color is known, the color is put in here, once, where the icons are read, so every
/// place that draws the icon (chips, tabs, menus, settings) gets it. An icon that already carries its own colors is left as it is.
/// </summary>
internal static class AcpBrandIcons
{
    /// <summary>The brand colors by registry agent id. Junie: the green of the JetBrains Junie mark, approximated (no official SVG could be fetched).</summary>
    private static readonly Dictionary<string, string> Colors = new(StringComparer.Ordinal) { ["junie"] = "#21D789" };

    /// <summary>The icon with its brand color, or the icon as given when the agent has none or the icon is not plain <c>currentColor</c>.</summary>
    public static string Apply(string id, string svg) =>
        Colors.TryGetValue(id, out var color) && svg.Contains("currentColor", StringComparison.Ordinal) && !svg.Contains("fill=\"#", StringComparison.OrdinalIgnoreCase)
            ? svg.Replace("currentColor", color, StringComparison.Ordinal)
            : svg;
}