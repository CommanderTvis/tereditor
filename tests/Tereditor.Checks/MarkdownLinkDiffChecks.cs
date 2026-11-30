using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using Markdig.Syntax;
using Markdig.Syntax.Inlines;

using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.UI.Rendering;

namespace Tereditor.Checks;

/// <summary>
/// Links in a rendered Markdown diff: a changed label is marked inside the link, a changed address shows the old link removed
/// and the new one added, and links added or removed whole, inside emphasis, around images, by reference and as autolinks keep
/// their syntax. Each case renders in the full and the focused diff under every theme.
/// </summary>
internal static class MarkdownLinkDiffChecks
{
    private sealed record Shown(string Label, string? Mark, string Tip, string[] Removed, string[] Added);

    internal static void Run()
    {
        // The reported case: a project renamed inside a bold link, its address unchanged.
        const string Before = "- **[ANUS](docs/anus.md)** – Free terminal coding agent\n";
        const string After = "- **[Janus](docs/anus.md)** (formerly ANUS) – Free terminal coding agent\n";
        Expect(Before, After, links =>
        {
            Require(links is [{ Label: "ANUSJanus", Mark: null, Tip: "docs/anus.md", Removed: ["ANUS"], Added: ["Janus"] }],
                $"A renamed link marks the old words removed and the new ones added inside one link, got {Describe(links)}.");
        });
        Expect("See [the guide](a.md) now.\n", "See [the guide](b.md) now.\n", links =>
            Require(links is [{ Label: "the guide", Mark: "del", Tip: "a.md" }, { Label: "the guide", Mark: "ins", Tip: "b.md" }],
                $"A changed address shows the old link removed and the new one added, got {Describe(links)}."));
        Expect("Plain text.\n", "Plain text and [a new link](n.md).\n", links =>
            Require(links is [{ Label: "a new link", Mark: "ins", Tip: "n.md" }], $"A link added whole is marked added, got {Describe(links)}."));
        Expect("Plain text and [an old link](o.md).\n", "Plain text.\n", links =>
            Require(links is [{ Label: "an old link", Mark: "del", Tip: "o.md" }], $"A link removed whole is marked removed, got {Describe(links)}."));
        Expect("An *[italic old](i.md)* link.\n", "An *[italic new](i.md)* link.\n", links =>
            Require(links is [{ Label: "italic oldnew", Mark: null, Removed: ["old"], Added: ["new"] }], $"A link inside emphasis is marked inside, got {Describe(links)}."));
        Expect("Use [Guide][g] here.\n\n[g]: https://example.com/g\n", "Use [Manual][g] here.\n\n[g]: https://example.com/g\n", links =>
            Require(links is [{ Label: "GuideManual", Mark: null, Tip: "https://example.com/g", Removed: ["Guide"], Added: ["Manual"] }],
                $"A reference-style link is marked inside, got {Describe(links)}."));
        Expect("Mail <https://example.com/a> now.\n", "Mail <https://example.com/b> now.\n", links =>
            Require(links is [{ Label: "https://example.com/a", Mark: "del" }, { Label: "https://example.com/b", Mark: "ins" }],
                $"A changed autolink shows the old address removed and the new one added, got {Describe(links)}."));
        Expect("Visit https://example.com/a today.\n", "Visit https://example.com/b today.\n", links =>
            Require(links is [{ Tip: "https://example.com/a", Mark: "del" }, { Tip: "https://example.com/b", Mark: "ins" }],
                $"A changed bare address shows the old link removed and the new one added, got {Describe(links)}."));

        // An image that is a link keeps one link around the old and the new picture.
        var picture = MarkdownDiff.Merge("[![logo](old.png)](https://example.com)\n", "[![logo](new.png)](https://example.com)\n");
        var outer = MarkdownPreview.Parse(picture).Descendants<LinkInline>().Where(link => !link.IsImage).ToArray();
        Require(outer is [{ Url: "https://example.com" } link] && link.Descendants<LinkInline>().Count(image => image.IsImage) == 2 &&
            link.Descendants<HtmlInline>().Select(html => html.Tag).SequenceEqual(["<del>", "</del>", "<ins>", "</ins>"]),
            "A linked image whose picture changed stays one link around the removed and the added picture: " + picture);
        Require(MarkdownDiff.Merge("A [b](c.md) d\n", "A [b](c.md) d\n") == "A [b](c.md) d\n", "An unchanged link keeps its source exactly.");
        // Prose and footnotes that look like definitions are marked; only a real definition stands unmarked.
        Require(MarkdownDiff.Merge("[Note]: several old words\n", "[Note]: several new words\n").Contains("<del>old</del><ins>new</ins>", StringComparison.Ordinal),
            "Prose shaped like a definition is still marked.");
        Require(MarkdownDiff.Merge("[^1]: old note\n", "[^1]: new note\n").Contains("<del>old</del>", StringComparison.Ordinal), "A footnote is still marked.");
        Require(MarkdownDiff.Merge("[g]: https://a.example \"Old\"\n", "[g]: https://b.example \"New\"\n") == "[g]: https://b.example \"New\"\n",
            "A link reference definition stands unmarked.");
        // A spec's [[id]] link: a changed target keeps link syntax intact.
        var spec = MarkdownDiff.Merge("See [[alpha]] now.\n", "See [[beta]] now.\n");
        Require(MarkdownPreview.Parse("---\nid: s\ntype: task-spec\n---\n" + spec).Descendants<LinkInline>().Count() == 2,
            "A changed spec link shows the old and the new link: " + spec);
        // Nested brackets cannot make the merge slow.
        var many = string.Concat(Enumerable.Repeat("[x](y) ", 40));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        MarkdownDiff.Merge("[ " + many + "old\n", "[ " + many + "new\n");
        MarkdownDiff.Merge("[" + string.Concat(Enumerable.Repeat("[x](y)", 40)) + " old\n", "[" + string.Concat(Enumerable.Repeat("[x](y)", 40)) + " new\n");
        Require(watch.ElapsedMilliseconds < 2000, $"A line with many links and an unclosed bracket merges quickly, took {watch.ElapsedMilliseconds} ms.");
        Console.WriteLine("PASS Markdown link diffs: labels marked inside links, changed addresses, whole links, emphasis, images, references, autolinks");
    }

    private static void Expect(string before, string after, Action<Shown[]> check)
    {
        var merged = MarkdownDiff.Merge(before, after);
        var document = MarkdownPreview.Parse(merged);
        var original = Ui.Theme;
        try
        {
            foreach (var theme in Themes.All)
            {
                Ui.Apply(theme);
                foreach (var focused in new[] { false, true })
                {
                    var followed = new List<string>();
                    var context = new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), _ => null, (path, _) => followed.Add(path), 14, 100, true);
                    var focus = focused ? DiffFocus.Create(before, merged, document, new HashSet<string>(), () => { }, CancellationToken.None) : null;
                    using var preview = new MarkdownPreview(MarkdownPreview.Parse(merged), "README.md", context, renderDiagrams: false, focus);
                    var window = new Window { Width = 900, Height = 300, Content = preview, Background = Ui.Surface };
                    window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    try
                    {
                        if (Environment.GetEnvironmentVariable("TEREDITOR_LINK_DIFF_CAPTURE") is { Length: > 0 } folder && !focused)
                        {
                            using var frame = window.CaptureRenderedFrame();
                            frame?.Save(Path.Combine(folder, $"{Name(after)}-{theme.Id}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                        }
                        var buttons = preview.GetLogicalDescendants().OfType<Button>().Where(button => button.Content is TextBlock).ToArray();
                        var links = buttons.Select(Read).ToArray();
                        try { check(links); }
                        catch (InvalidOperationException error) { throw new InvalidOperationException($"{error.Message} ({theme.Id}, {(focused ? "focused" : "full")} diff of: {merged.TrimEnd()})"); }
                        foreach (var button in buttons)
                        {
                            var label = (TextBlock)button.Content!;
                            foreach (var run in label.Inlines?.OfType<Run>() ?? [])
                                Require(run.Classes.Contains("del") ? run.TextDecorations == TextDecorations.Strikethrough && Equals(run.Foreground, Ui.Danger)
                                    : run.Classes.Contains("ins") ? Equals(run.Foreground, Ui.Success) : Equals(run.Foreground, label.Foreground) && Equals(label.Foreground, Ui.Accent),
                                    $"In {theme.Id} a removed word inside a link is struck in the removed color, an added one has the added color, the rest has the link's: '{run.Text}' [{string.Join(",", run.Classes)}] {run.Foreground} in {merged.TrimEnd()}.");
                        }
                        // The link still works: a relative link opens its file.
                        if (buttons.FirstOrDefault(button => ToolTip.GetTip(button) is string tip && !tip.Contains("://", StringComparison.Ordinal)) is { } relative)
                        {
                            relative.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Require(followed.Count == 1, "A link with diff marks still opens its target.");
                        }
                    }
                    finally { window.Close(); }
                }
            }
        }
        finally { Ui.Apply(original); }
    }

    private static string Name(string source) => new([.. source.Where(char.IsLetterOrDigit).Take(24)]);

    private static Shown Read(Button button)
    {
        var label = (TextBlock)button.Content!;
        var runs = label.Inlines?.OfType<Run>().ToArray() ?? [];
        string[] Marked(string mark) => [.. runs.Where(run => run.Classes.Contains(mark)).Select(run => run.Text ?? "")];
        var mark = label.Classes.Contains("del") ? "del" : label.Classes.Contains("ins") ? "ins" : null;
        return new(label.Text ?? label.Inlines?.Text ?? "", mark, ToolTip.GetTip(button) as string ?? "", Marked("del"), Marked("ins"));
    }

    private static string Describe(Shown[] links) =>
        "[" + string.Join("; ", links.Select(link => $"'{link.Label}' {link.Mark ?? "plain"} -> {link.Tip} -[{string.Join(",", link.Removed)}] +[{string.Join(",", link.Added)}]")) + "]";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}