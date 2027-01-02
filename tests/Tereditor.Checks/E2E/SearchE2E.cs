using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks.E2E;

internal static class SearchE2E
{
    internal static void Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "search-git"));
        OpensHitAtLine(Path.Combine(root, "search"));
        NoMatches(Path.Combine(root, "search-empty"));
        InFolder(Path.Combine(root, "search-folder"));
        MarkdownHit(Path.Combine(root, "search-markdown"));
    }

    private static void MarkdownHit(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var workspace = CreateWorkspaceViaDialog(app);
        // Long paragraphs wrap to many rows, so a source line sits far below the same row number.
        var long_ = string.Concat(Enumerable.Repeat("filler words that wrap ", 30));
        var lines = Enumerable.Range(1, 200).Select(index => (index == 150 ? "needle " : "") + long_);
        File.WriteAllText(Path.Combine(workspace, "story.md"), string.Join("\n\n", lines) + "\n");
        var dialog = Open(app);
        Named<TextBox>(dialog, "SearchQuery").Text = "needle";
        Until(() => Hits(dialog).Length == 1);
        app.Click(Hits(dialog)[0]);
        Until(() => !dialog.IsShown() && app.Window.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Markdown.MarkdownPreview>().Any());
        bool Shown()
        {
            app.Window.UpdateLayout();
            foreach (var preview in app.Window.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Markdown.MarkdownPreview>())
                foreach (var block in preview.TextBlocks())
                    if ((block.Inlines?.Text ?? block.Text)?.StartsWith("needle", StringComparison.Ordinal) == true && block.TranslatePoint(default, preview) is { } at)
                        return at.Y >= -1 && at.Y < preview.Bounds.Height / 2;
            return false;
        }
        Until(Shown);
        Console.WriteLine("PASS tereditor: a search hit in Markdown opens its preview at that line");
    }

    private static void InFolder(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var workspace = CreateWorkspaceViaDialog(app);
        foreach (var folder in new[] { "inside", "ignored" }) Directory.CreateDirectory(Path.Combine(workspace, folder));
        File.WriteAllText(Path.Combine(workspace, "inside", "a.txt"), "needle\n");
        File.WriteAllText(Path.Combine(workspace, "outside.txt"), "needle\n");
        File.WriteAllText(Path.Combine(workspace, "ignored", "b.txt"), "needle\n");
        File.AppendAllText(Path.Combine(workspace, ".gitignore"), "\nignored/\n");
        app.ShowTool("files");
        foreach (var (folder, expected) in new[] { ("inside", "inside/a.txt"), ("ignored", "ignored/b.txt") })
        {
            app.Click(app.FileRow(folder), mouseButton: MouseButton.Right);
            var menu = app.FileRow(folder).ContextMenu!;
            Until(() => menu.IsOpen);
            app.Click(menu.Items.OfType<MenuItem>().Single(item => item.Name == "FileNodeSearch"), freshGesture: false);
            var dialog = Dialog(app, "SearchDialog");
            Named<TextBox>(dialog, "SearchQuery").Text = "needle";
            Until(() => Hits(dialog).Length > 0);
            Require(Hits(dialog).Select(button => ((SearchHit)button.Tag!).Path).SequenceEqual([expected]), "A folder's search must hit only the files under it.");
            Press(dialog, Key.Escape);
            Until(() => !dialog.IsShown());
        }
        Console.WriteLine("PASS tereditor: a folder's menu searches only that folder, an ignored one included");
    }

    private static Window Open(E2eWorkspace app)
    {
        app.Window.Focus();
        var modifiers = (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | RawInputModifiers.Shift;
        app.Window.KeyPress(Key.F, modifiers, PhysicalKey.F, "f");
        app.Window.KeyRelease(Key.F, modifiers, PhysicalKey.F, "f");
        return Dialog(app, "SearchDialog");
    }

    private static Button[] Hits(Window dialog) => dialog.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "SearchHit").ToArray();

    private static void OpensHitAtLine(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var workspace = CreateWorkspaceViaDialog(app);
        var lines = Enumerable.Range(1, 120).Select(index => "filler line " + index).ToArray();
        lines[79] = "beta needle beta";
        File.WriteAllText(Path.Combine(workspace, "haystack.txt"), string.Join("\n", lines) + "\n");
        File.WriteAllText(Path.Combine(workspace, "ignored.log"), "needle in an ignored file\n");
        File.AppendAllText(Path.Combine(workspace, ".gitignore"), "\n*.log\n");

        var dialog = Open(app);
        Named<TextBox>(dialog, "SearchQuery").Text = "NEEDLE";
        Until(() => Hits(dialog).Length == 1);
        var hit = (SearchHit)Hits(dialog)[0].Tag!;
        Require(hit is { Path: "haystack.txt", Line: 80 }, "The hit must name its file and line.");
        Require(dialog.GetLogicalDescendants().OfType<StackPanel>().Single(panel => panel.Name == "SearchFile").Tag as string == "haystack.txt",
            "Results must be grouped under their file.");
        app.Click(Hits(dialog)[0]);
        Until(() => !dialog.IsShown() && app.Tabs.Any(tab => tab.Path == "haystack.txt" && !tab.Preview));
        if (OperatingSystem.IsMacOS())
        {
            ScintillaEditor? Editor() => app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().SingleOrDefault(editor => editor.IsEffectivelyVisible);
            Until(() => Editor()?.Text.Contains("beta needle beta", StringComparison.Ordinal) == true);
            Until(() => Editor()!.FirstVisibleLine > 60);
        }
        Console.WriteLine("PASS upstream search.spec.ts: Mod+Shift+F searches the worktree and a hit opens its file at that line");
    }

    private static void NoMatches(string directory)
    {
        using var app = OpenFixtureProject(directory);
        CreateWorkspaceViaDialog(app);
        var dialog = Open(app);
        Named<TextBox>(dialog, "SearchQuery").Text = "zzz-nothing-matches-this-zzz";
        var status = Named<TextBlock>(dialog, "SearchStatus");
        Until(() => status.IsVisible && status.Text == "No matches");
        Press(dialog, Key.Escape);
        Until(() => !dialog.IsShown());
        Console.WriteLine("PASS upstream search.spec.ts: a query with no matches says so, and Escape closes the popup");
    }
}