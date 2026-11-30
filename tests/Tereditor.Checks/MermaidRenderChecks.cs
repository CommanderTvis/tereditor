using System.Text.Json.Nodes;

using Avalonia.Svg.Skia;

using SkiaSharp;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Visualization;
using Tereditor.UI.Rendering;

namespace Tereditor.Checks;

/// <summary>
/// Merman renders on every desktop platform the checks run on: the library loads with the release tereditor pins, its
/// editor theme matches the one the kit embeds, concurrent renders each get an engine, and a sample of every common
/// diagram type renders under the light and dark themes. The drawings go to artifacts/mermaid/ for a person to look at.
/// </summary>
internal static class MermaidRenderChecks
{
    internal static readonly (string Name, string Source)[] Samples =
    [
        ("flowchart", "flowchart TD\n  A[Start] --> B{Pick}\n  B -->|go| C[Run]\n  subgraph S[Group]\n    D[Inner]\n  end\n  C --> D\n  classDef run fill:#0b1220,stroke:#60a5fa,stroke-width:4px,color:#fff\n  class C run"),
        ("sequence", "sequenceDiagram\n  autonumber\n  Alice->>Bob: Hello Bob\n  activate Bob\n  Bob-->>Alice: Hi Alice\n  deactivate Bob\n  Note over Alice,Bob: A note\n  loop Every minute\n    Alice-xBob: ping\n  end"),
        ("class", "classDiagram\n  class Animal{\n    +String name\n    +eat()\n  }\n  Animal <|-- Duck"),
        ("state", "stateDiagram-v2\n  [*] --> Still\n  Still --> Moving: push\n  state Moving {\n    [*] --> Fast\n  }\n  Moving --> [*]"),
        ("er", "erDiagram\n  CUSTOMER ||--o{ ORDER : places\n  ORDER ||--|{ LINE : contains"),
        ("gantt", "gantt\n  title Plan\n  dateFormat YYYY-MM-DD\n  section Build\n  Design :done, a1, 2024-01-01, 5d\n  Code :active, a2, after a1, 7d\n  Test :crit, a3, after a2, 3d"),
        ("pie", "pie title Pets\n  \"Dogs\" : 40\n  \"Cats\" : 30\n  \"Rats\" : 10"),
        ("mindmap", "mindmap\n  root((Root))\n    Branch A\n      Leaf 1\n    Branch B"),
        ("timeline", "timeline\n  title History\n  2002 : LinkedIn\n  2004 : Facebook : Google"),
        ("journey", "journey\n  title My day\n  section Work\n    Code: 5: Me\n    Meet: 2: Me, Cat"),
        ("git", "gitGraph\n  commit\n  branch dev\n  commit\n  checkout main\n  merge dev"),
        ("packet", "packet-beta\n  0-15: \"Source Port\"\n  16-31: \"Destination Port\"\n  32-63: \"Sequence Number\""),
        ("kanban", "kanban\n  Todo\n    a[Write docs]\n  Doing\n    b[Fix bug]"),
        ("treemap", "treemap-beta\n\"Section 1\"\n    \"Leaf 1.1\": 12\n    \"Section 1.2\"\n      \"Leaf 1.2.1\": 12\n\"Section 2\"\n    \"Leaf 2.1\": 20\n    \"Leaf 2.2\": 25"),
        ("treeview", "treeView-beta\n  \"src\"\n    \"app\"\n      \"main.rs\"\n    \"lib.rs\"\n  \"README.md\""),
        ("xychart", "xychart-beta\n  title \"Sales\"\n  x-axis [jan, feb, mar]\n  y-axis \"Revenue\" 0 --> 100\n  bar [30, 60, 90]\n  line [20, 50, 80]"),
    ];

    /// <summary>Runs after the headless Avalonia setup: the samples apply the bundled themes.</summary>
    internal static void Run()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser()) return;
        var version = MermanNative.Version;
        Require(version == "0.11.0", $"Merman 0.11.0 must load on {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}, found {version ?? "no library"}.");
        Console.WriteLine($"PASS Merman {version} loads through its C ABI");

        // The kit embeds the editor preset so that Options() stays in memory; it must be the library's own.
        var exported = MermanNative.Execute(MermanNative.OperationExportThemePreset, "editor", "{\"version\":3}");
        Require(exported is (0, var recipe) && JsonNode.DeepEquals(JsonNode.Parse(recipe), MermaidRenderer.EditorTheme),
            "The embedded Merman editor theme must equal the library's export of its editor preset; update Visualization/Merman/editor-theme.json.");
        Console.WriteLine("PASS the embedded editor theme is the library's editor preset");

        var original = Ui.Theme;
        try
        {
            foreach (var id in new[] { "light", "dark" })
            {
                Ui.Apply(Themes.Resolve(id));
                var options = MermaidRenderer.Options();
                // An engine runs one operation at a time; parallel renders must each find one.
                var parallel = Enumerable.Range(0, 8).AsParallel().WithDegreeOfParallelism(8)
                    .Select(_ => MermaidRenderer.Render(Samples[0].Source, options)).ToArray();
                Require(parallel.All(result => result.Svg is not null), "Concurrent renders must all succeed: " + parallel.FirstOrDefault(result => result.Error is not null)?.Error);
                foreach (var (name, source) in Samples)
                {
                    var result = MermaidRenderer.Render(source, options);
                    Require(result.Svg is { } svg && result.Error is null, $"The {name} sample must render under {id}: {result.Error}");
                    File.WriteAllText(CheckRoot.Artifact("mermaid", $"{name}-{id}.svg"), result.Svg);
                    Workarounds(name, id, result.Svg!);
                    using var drawing = SvgSource.LoadFromSvg(result.Svg!);
                    Require(drawing.Picture is { CullRect: { Width: > 0, Height: > 0 } }, $"The {name} sample must draw under {id}.");
                    Save(drawing.Picture!, Ui.Surface.Color, CheckRoot.Artifact("mermaid", $"{name}-{id}.png"));
                }
            }
        }
        finally { Ui.Apply(original); }
        Require(MermaidRenderer.Render("flowchart TD; Start --> --> broken", MermaidRenderer.Options()).Error is { Length: > 0 },
            "Invalid Mermaid source must return Merman's error.");
        Console.WriteLine($"PASS {Samples.Length} diagram types render under the light and dark themes (drawings in {CheckRoot.Artifact("mermaid")})");
    }

    /// <summary>MermaidRenderer's fixes of Merman's output still find what they fix.</summary>
    private static void Workarounds(string name, string theme, string svg)
    {
        var nested = svg[(svg.IndexOf("<svg", StringComparison.Ordinal) + 4)..];
        Require(!System.Text.RegularExpressions.Regex.IsMatch(nested, "<svg\\b[^>]*style=\"overflow:hidden"), $"The {name} sample's label viewports must let their text overflow.");
        if (name == "treeview")
            Require(!svg.Contains(">/</text>", StringComparison.Ordinal) && svg.Contains(">src</text>", StringComparison.Ordinal),
                "The tree view must drop its implicit \"/\" root and keep the source's first node.");
        if (theme != "dark") return;
        var ink = $"#{Ui.TextBrush.Color.R:x2}{Ui.TextBrush.Color.G:x2}{Ui.TextBrush.Color.B:x2}";
        if (name == "gantt")
            Require(!svg.Contains("fill=\"#000\"", StringComparison.Ordinal) && svg.Contains($"fill=\"{ink}\"", StringComparison.Ordinal),
                "Gantt axis labels must take the dark theme's ink.");
        if (name == "treemap")
            Require(svg.Contains("class=\"treemapLabel\"", StringComparison.Ordinal) && svg.Contains("fill:rgb(0, 0, 0)\" clip-path", StringComparison.Ordinal)
                && !System.Text.RegularExpressions.Regex.IsMatch(svg, "\\.treemapLabel\\s*\\{[^}]*fill"),
                "Treemap labels must keep the dark ink the theme sets on its bright tiles, with no class rule over it.");
    }

    // The preview draws a diagram on the surface color; the PNG does the same at twice the size.
    private static void Save(SKPicture picture, Avalonia.Media.Color background, string path)
    {
        var bounds = picture.CullRect;
        var info = new SKImageInfo((int)Math.Ceiling(bounds.Width * 2), (int)Math.Ceiling(bounds.Height * 2));
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(new SKColor(background.R, background.G, background.B, background.A));
        surface.Canvas.Scale(2);
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}