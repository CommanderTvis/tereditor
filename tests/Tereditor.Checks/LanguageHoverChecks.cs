using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Editor;

namespace Tereditor.Checks;

/// <summary>The hover tooltip: code in the editor's monospace font with its colors, prose in the interface font.</summary>
internal static class LanguageHoverChecks
{
    // The shape Roslyn answers with: a fenced signature, then escaped prose, an entity and inline code.
    private const string Roslyn = "```csharp\r\ninterface System.Collections.Generic.IReadOnlyList<out T>\r\n```\r\n  \r\n" +
        "Represents a read\\-only&nbsp;collection of `List<T>` elements\\.  \r\nT is string";

    public static void Run()
    {
        var view = View([(Roslyn, false)], "Example.cs");
        var blocks = view.Children.OfType<TextBlock>().ToArray();
        Require(blocks.Length == 2, "A signature and its documentation must be two blocks, not " + blocks.Length);
        var (code, prose) = (blocks[0], blocks[1]);
        Require(Text(code) == "interface System.Collections.Generic.IReadOnlyList<out T>", "The signature must show without its fence: " + Text(code));
        Require(Equals(code.FontFamily, Ui.CodeFont), "A fenced signature must be drawn in the monospace font.");
        Require(Colors(code).Count > 1, "A fenced signature must be colored like code.");
        Require(Text(prose) == "Represents a read-only\u00a0collection of List<T> elements.\nT is string", "Documentation must read as Markdown: " + Text(prose));
        Require(Equals(prose.FontFamily, Ui.InterfaceFont), "Documentation must stay in the interface font.");
        var inline = prose.Inlines!.OfType<Run>().Single(run => run.Text == "List<T>");
        Require(Equals(inline.FontFamily, Ui.CodeFont) && prose.Inlines!.OfType<Run>().Where(run => run != inline).All(run => !Equals(run.FontFamily, Ui.CodeFont)),
            "Only inline code may be monospace inside documentation.");
        Console.WriteLine("PASS a hover draws its signature and inline code in monospace and its documentation in the interface font");

        // Every language a server may name in a fence is colored, and so is a fence that names none, as the file's language.
        foreach (var (language, path, source) in new[]
        {
            ("typescript", "a.ts", "const alpha: number"), ("python", "a.py", "def alpha() -> int"), ("cpp", "a.cpp", "int alpha()"),
            ("c", "a.c", "static int alpha"), ("go", "a.go", "func Alpha() int"), ("rust", "a.rs", "pub fn alpha() -> u8"),
            ("java", "a.java", "public int alpha()"), ("kotlin", "a.kt", "fun alpha(): Int"), ("scala", "a.scala", "def alpha: Int"),
            ("swift", "a.swift", "func alpha() -> Int"), ("dart", "a.dart", "int alpha()"), ("ruby", "a.rb", "def alpha; end"),
            ("r", "a.r", "alpha <- function(x) 1"), ("css", "a.css", "a { color: red }"), ("shellscript", "a.sh", "echo \"$HOME\""),
            ("powershell", "a.ps1", "function Get-Alpha { \"x\" }"), ("php", "a.php", "<?php\nfunction alpha(): int"), ("", "a.ts", "const alpha = \"x\"")
        })
        {
            var fence = (TextBlock)View([($"```{language}\n{source}\n```", false)], path).Children.Single();
            Require(Text(fence) == source && Equals(fence.FontFamily, Ui.CodeFont) && Colors(fence).Count > 1,
                $"A '{language}' fence must be monospace and colored: {Colors(fence).Count} color(s), {Text(fence)}");
        }
        foreach (var language in new[] { "text", "no-such-language" })
        {
            var fence = (TextBlock)View([($"```{language}\nconst alpha = \"x\"\n```", false)], "a.ts").Children.Single();
            Require(Equals(fence.FontFamily, Ui.CodeFont) && Colors(fence).Count == 1, $"A '{language}' fence must be monospace and one color.");
        }
        Console.WriteLine("PASS fences are colored by their language, or by the file's when they name none");

        // Headings, rules, lists and quotes keep their structure, as clangd and Java send them.
        var structured = View([("### function `alpha`\n\n---\nReturns:\n\n- one\n- `two`\n\n> quoted", false)], "a.cpp");
        Require(structured.Children.OfType<Border>().Count() == 1 && structured.Children.OfType<TextBlock>().Select(Text).SequenceEqual(["function alpha", "Returns:", "• one", "• two", "quoted"]),
            "Markdown structure was lost: " + string.Join(" / ", structured.Children.OfType<TextBlock>().Select(Text)));

        var plain = (TextBlock)View([("**not** a `fence` <T> &amp;", true)], "a.ts").Children.Single();
        Require(Text(plain) == "**not** a `fence` <T> &amp;" && Equals(plain.FontFamily, Ui.InterfaceFont), "Plain text must show as it was sent: " + Text(plain));
        var tags = (TextBlock)View([("A <b>List<T></b> value", false)], "a.ts").Children.Single();
        Require(Text(tags) == "A <b>List<T></b> value", "Tags outside code must not vanish: " + Text(tags));
        var longer = View([(new string('a', HoverDocument.MaximumCharacters + 100), false), ("never shown", false)], "a.ts");
        Require(longer.Children.Count == 1 && Text((TextBlock)longer.Children[0]).Length == HoverDocument.MaximumCharacters + 1, "A long hover must be cut.");
        Require(HoverDocument.Parse([("```ts\n```", false), ("  ", true)], "a.ts", default) is null, "An empty answer must show nothing.");
        Console.WriteLine("PASS a hover keeps Markdown structure, shows plain text as sent, is cut when long and shows nothing when empty");

        var family = EditorFonts.Family;
        var installed = EditorFonts.Monospace().FirstOrDefault(name => name != EditorFonts.Bundled && EditorFonts.Resolve(name) is not null);
        try
        {
            if (installed is not null)
            {
                EditorFonts.Family = installed;
                var chosen = (TextBlock)View([("```ts\nconst a = 1\n```", false)], "a.ts").Children.Single();
                Require(chosen.FontFamily.Name == installed, $"A hover's code must use the editors' chosen font {installed}, not {chosen.FontFamily.Name}.");
                Console.WriteLine("PASS a hover's code uses the editors' chosen font");
            }
            else Console.WriteLine("SKIP the chosen editor font: this machine has no other monospace family");
        }
        finally { EditorFonts.Family = family; }

        Tooltip();
    }

    // The pointer resting over an editor's text shows the built view as its tooltip.
    private static void Tooltip()
    {
        var document = HoverDocument.Parse([(Roslyn, false)], "Example.cs", default)!;
        var frame = new EditorFrame("IReadOnlyList<string> names = [];", "HoverEditor");
        frame.Editor.HoverContent = (_, _) => Task.FromResult<Func<Control>?>(document.CreateToolTip);
        var window = new Window { Width = 800, Height = 400, Content = frame };
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => frame.Editor.Bounds.Width > 0);
            var at = new Point(60, frame.Editor.LineTop(0) + 6);
            window.MouseMove(frame.Editor.TranslatePoint(at, window)!.Value);
            E2E.E2eWorkspace.Until(() => ToolTip.GetIsOpen(frame.Editor));
            var tip = ToolTip.GetTip(frame.Editor) as ToolTip;
            var shown = tip?.Content as StackPanel;
            Require(shown is { Name: "LanguageHover" }, "The tooltip must show the hover view.");
            E2E.E2eWorkspace.Until(() => shown!.Bounds.Width > 0);
            var signature = shown!.Children.OfType<TextBlock>().First();
            // Wider than the theme's 320 pixel tooltip, so a signature of this length stays on one line.
            Require(shown.Bounds.Width > 320 && shown.Bounds.Width <= tip!.Bounds.Width && signature.Bounds.Height < 24,
                $"The signature must fit on one line inside its tooltip: {signature.Bounds} in {shown.Bounds} in {tip!.Bounds}");
            if (Environment.GetEnvironmentVariable("TEREDITOR_HOVER_RENDER") is { Length: > 0 } picture)
            {
                using var bitmap = (TopLevel.GetTopLevel(shown) as TopLevel)!.CaptureRenderedFrame()!;
                bitmap.Save(picture, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            window.MouseMove(new Point(790, 390));
            E2E.E2eWorkspace.Until(() => !ToolTip.GetIsOpen(frame.Editor));
            Console.WriteLine("PASS resting on an editor's text shows the formatted hover as its tooltip");
        }
        finally { window.Close(); }
    }

    private static StackPanel View(IEnumerable<(string, bool)> parts, string path) => (StackPanel)HoverDocument.Parse(parts, path, default)!.CreateView();

    private static string Text(TextBlock block) => string.Concat(block.Inlines!.OfType<Run>().Select(run => run.Text));

    private static HashSet<Color> Colors(TextBlock block) => [.. block.Inlines!.OfType<Run>().Where(run => !string.IsNullOrWhiteSpace(run.Text)).Select(run => ((ISolidColorBrush)run.Foreground!).Color)];

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}