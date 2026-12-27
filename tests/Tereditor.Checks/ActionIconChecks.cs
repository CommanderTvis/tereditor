using System.Text.RegularExpressions;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Menu icon consistency: the registry maps each meaning to one distinct,
/// shipped icon, and no menu source assigns a menu item's icon from a raw name instead of the registry.
/// </summary>
internal static partial class ActionIconChecks
{
    [GeneratedRegex(@"(?<![A-Za-z])Icon\s*=(?!>)\s*(?<rhs>[^;,}\n]*)")]
    private static partial Regex Assignment();

    internal static void Run()
    {
        var members = Enum.GetValues<ActionIcon>();
        var assets = ActionIcons.All.Select(entry => entry.Asset).ToArray();
        Require(ActionIcons.All.Select(entry => entry.Icon).Order().SequenceEqual(members), "Every action icon semantic needs exactly one registry entry.");
        Require(assets.Distinct().Count() == assets.Length, "Two action icon semantics share an asset: " + string.Join(", ", assets.GroupBy(asset => asset).Where(group => group.Count() > 1).Select(group => group.Key)));
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP action icon source scan: no source checkout"); return; }
        foreach (var asset in assets)
            Require(File.Exists(Path.Combine(checkout, "src/Tereditor.Plugins.UI.Kit/Assets/Icons", asset + ".svg")), $"Action icon asset '{asset}' is not shipped.");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(checkout, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(checkout, file).Replace('\\', '/');
            if (relative.Contains("/obj/") || relative.Contains("/bin/") || relative.Contains("/Generated/")) continue;
            var text = BoundaryChecks.Code(File.ReadAllText(file));
            if (!text.Contains("MenuItem", StringComparison.Ordinal) && !text.Contains("Ui.Menu(", StringComparison.Ordinal)) continue;
            foreach (Match match in Assignment().Matches(text))
            {
                var rhs = match.Groups["rhs"].Value.Trim();
                if (rhs.Contains("Ui.Icon(", StringComparison.Ordinal) || rhs.StartsWith('"'))
                    violations.Add($"{relative}: Icon = {rhs} (use an ActionIcon)");
            }
        }
        Require(violations.Count == 0, "Menu icons bypass the registry:\n" + string.Join('\n', violations));
        Console.WriteLine("PASS action icons: one distinct shipped icon per semantic, and no menu source assigns a raw icon name");
    }

    /// <summary>A glyph whose ink leaves the 24x24 view box would be trimmed by the icon mask, so every registry glyph stays inside it. Needs the rendering platform.</summary>
    internal static void InkInsideViewBox()
    {
        if (BoundaryChecks.Checkout() is not { } checkout) return;
        var assets = ActionIcons.All.Select(entry => entry.Asset).ToArray();
        foreach (var asset in assets)
            foreach (var path in System.Xml.Linq.XDocument.Load(Path.Combine(checkout, "src/Tereditor.Plugins.UI.Kit/Assets/Icons", asset + ".svg")).Root!.Elements().Where(element => element.Name.LocalName == "path"))
            {
                var ink = Avalonia.Media.Geometry.Parse("F1 " + path.Attribute("d")!.Value).Bounds;
                Require(ink.X >= 0 && ink.Y >= 0 && ink.Right <= 24 && ink.Bottom <= 24, $"Action icon asset '{asset}' draws outside its 24x24 view box ({ink}), so the menu would trim it.");
            }
        Console.WriteLine("PASS action icons: every registry glyph lies inside its 24x24 view box");
    }

    /// <summary>
    /// An agent launcher menu: Continue and Resume carry the registry icons, the named other entries carry none, and the labels
    /// of every visible entry start on one edge whether or not the row has an icon or a model mark.
    /// </summary>
    internal static void RequireLauncherMenu(Avalonia.Controls.ContextMenu menu, string agent, string continueName, string resumeName, params string[] bare)
    {
        var items = menu.Items.OfType<Avalonia.Controls.MenuItem>().ToDictionary(item => item.Name!);
        void Carries(string name, ActionIcon expected) =>
            Require(items[name].Icon is Avalonia.Controls.Border { OpacityMask: { } mask } && ReferenceEquals(mask, ((Avalonia.Controls.Border)Ui.Icon(ActionIcons.Asset(expected))).OpacityMask),
                $"{agent} launcher entry {name} must show the {expected} registry icon.");
        Carries(continueName, ActionIcon.Continue);
        Carries(resumeName, ActionIcon.Resume);
        foreach (var name in bare) Require(items[name].Icon is null, $"{agent} launcher entry {name} must have no icon.");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var edges = items.Values.Where(item => item.IsVisible).Select(item =>
        {
            var label = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(item).OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(part => part.Name == "PART_HeaderPresenter");
            return (item.Header, Left: Avalonia.VisualExtensions.TranslatePoint(label, default, item)!.Value.X);
        }).ToArray();
        Require(edges.All(edge => Math.Abs(edge.Left - edges[0].Left) < 0.5), $"{agent} launcher menu labels are not aligned: " + string.Join(", ", edges.Select(edge => $"{edge.Header}={edge.Left}")));
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}