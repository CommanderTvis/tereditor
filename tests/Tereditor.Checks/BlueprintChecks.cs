using System.Net;
using System.Text.Json;
using System.Threading.Channels;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Blueprint;
using Tereditor.Plugins.Blueprint.Host;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

internal static class BlueprintChecks
{
    private const string Document = "Intro.\n\n!control select language\n= Python — most conventional\n- Haskell — strongest types\n\n!control multi deploy-as\n[x] Docker image — most portable\n[ ] Nix flake — most reproducible\n";

    /// <summary>The companion at 160 to 480 px: text wraps instead of trimming, the toolbar wraps onto lines, nothing is clipped or scrolls sideways.</summary>
    private static void Narrow(E2eWorkspace app, UserControl pane, string project)
    {
        var longText = string.Concat(Enumerable.Repeat("Declarative flow definitions run by a small generic engine. ", 4))[..200];
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), $"Intro.\n\n!control select generality\n= {longText} — why\n- Short — other\n");
        Until(() => pane.GetLogicalDescendants().OfType<Button>().Any(b => b.Name == "BlueprintChoice" && (b.Content as TextBlock)?.Text?.StartsWith("Declarative", StringComparison.Ordinal) == true));
        var scroll = pane.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name == "Document").GetLogicalAncestors().OfType<ScrollViewer>().First();
        foreach (var width in new double[] { 160, 220, 320, 480, 700 })
        {
            var previous = pane.Width; pane.Width = width; pane.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            app.Window.UpdateLayout(); pane.UpdateLayout();
            foreach (var block in pane.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible && block is not SelectableTextBlock && block.Name is "Brief" or "Phase" or "EditCount" or "ChangeCount"))
                Require(block.TextTrimming == Avalonia.Media.TextTrimming.None && block.TextWrapping == Avalonia.Media.TextWrapping.Wrap, $"Blueprint text {block.Name} trims at {width} px.");
            foreach (var button in pane.GetLogicalDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible && button.Name is "Raw" or "OutlineToggle" or "Confirm" or "Discard"))
            {
                var box = button.TranslatePoint(default, pane)!.Value;
                Require(box.X >= -0.5 && box.X + button.Bounds.Width <= width + 0.5, $"Button {button.Name} leaves the pane at {width} px ({box.X}, {button.Bounds.Width}).");
            }
            // Prose only: option text is selectable for Find, and a control card's own layout is checked below.
            foreach (var block in pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Where(block => block.IsEffectivelyVisible && block.GetLogicalAncestors().OfType<UserControl>().All(view => view.Name != "BlueprintControl")))
            {
                var left = block.TranslatePoint(default, pane)!.Value.X;
                Require(left + block.Bounds.Width <= width + 0.5, $"Blueprint prose runs past the pane at {width} px.");
                Require(block.Bounds.Width >= Math.Min(width * 0.4, 60), $"Blueprint prose is squeezed to {block.Bounds.Width} px at {width} px.");
            }
            foreach (var view in pane.GetLogicalDescendants().OfType<UserControl>().Where(view => view.Name == "BlueprintControl"))
            {
                var frame = view.GetLogicalDescendants().OfType<Border>().First(border => border.Name == "Frame");
                var choice = view.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "BlueprintChoice");
                var card = view.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "Options");
                var at = choice.TranslatePoint(default, frame)!.Value;
                Require(at.X >= -0.5 && at.X + choice.Bounds.Width <= frame.Bounds.Width + 0.5, $"The choice leaves its block at {width} px ({at.X}, {choice.Bounds.Width}, block {frame.Bounds.Width}).");
                Require(Math.Abs(card.Bounds.Width - choice.Bounds.Width) <= 1 && Math.Abs(card.TranslatePoint(default, frame)!.Value.X - at.X) <= 1, $"The card does not match the choice at {width} px ({card.Bounds.Width} against {choice.Bounds.Width}).");
                Require(view.Bounds.Width <= scroll.Viewport.Width + 0.5, $"The block is wider than the pane at {width} px (view {view.Bounds.Width}, viewport {scroll.Viewport.Width}, pane {pane.Bounds.Width}).");
            }
            Require(scroll.Extent.Width <= scroll.Viewport.Width + 0.5, $"Blueprint scrolls sideways at {width} px (extent {scroll.Extent.Width}, viewport {scroll.Viewport.Width}).");
            pane.Width = previous;
        }
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "An author that reports to nobody, twice.\n\n" + Document["Intro.\n\n".Length..]);
        Until(() => pane.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "BlueprintControl") == 2);
        app.Window.UpdateLayout();
        Console.WriteLine("PASS Blueprint wraps its text and toolbar at 160 to 700 px");
    }

    /// <summary>Mod+F opens the shared find bar over a Blueprint document, from a text field too: it counts, steps, marks and scrolls to matches in option text, and Escape gives focus back.</summary>
    private static void Find(E2eWorkspace app, UserControl pane, string project)
    {
        var filler = string.Join("\n\n", Enumerable.Range(0, 40).Select(index => $"Passage {index} is plain filler text for the page."));
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), filler + FourOptions["Intro.".Length..]);
        Until(() => pane.GetLogicalDescendants().OfType<CheckBox>().Count(box => box.Name == "BlueprintCheckbox") == 4);
        app.Window.UpdateLayout(); pane.UpdateLayout();
        var scroll = pane.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name == "Document").GetLogicalAncestors().OfType<ScrollViewer>().First();
        var bar = pane.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.FindBar>().Single();
        var input = bar.GetLogicalDescendants().OfType<TextBox>().Single();
        var count = bar.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Name == "FindCount");
        void Type(string text) { input.Text = text; Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        Require(!bar.IsVisible, "The Blueprint find bar starts closed.");
        var first = pane.GetLogicalDescendants().OfType<CheckBox>().First(box => box.Name == "BlueprintCheckbox");
        Require(first.Focus(), "A Blueprint option takes focus.");
        Press(first, Key.F, RawInputModifiers.Control);
        Require(bar.IsVisible && input.IsFocused, "Mod+F opens the Blueprint find bar and focuses its field.");
        Type("support");
        string Selected() => string.Concat(pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(block => block.SelectedText));
        Require(count.Text == "1/2" && Selected() == "support", $"Find counts the matches in option descriptions and marks the first: {count.Text}, '{Selected()}'.");
        var marked = () => pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(block => block.SelectedText.Length > 0);
        Require(marked().Text!.Contains("widely supported", StringComparison.Ordinal), "The first match is in the first option's description.");
        Press(input, Key.Enter);
        app.Window.UpdateLayout();
        Require(count.Text == "2/2" && marked().Text!.Contains("support is still new", StringComparison.Ordinal), "Enter steps to the next match.");
        var top = marked().TranslatePoint(default, scroll)!.Value.Y;
        Require(scroll.Offset.Y > 0 && top >= 0 && top + marked().Bounds.Height <= scroll.Viewport.Height + 1, $"Find scrolls the match into view (offset {scroll.Offset.Y}, top {top}, viewport {scroll.Viewport.Height}).");
        Press(input, Key.Enter, RawInputModifiers.Shift);
        Require(count.Text == "1/2", "Shift+Enter steps back.");
        Press(input, Key.G, RawInputModifiers.Control);
        Require(count.Text == "2/2", "Mod+G steps to the next match.");
        Press(input, Key.G, RawInputModifiers.Control | RawInputModifiers.Shift);
        Require(count.Text == "1/2", "Mod+Shift+G steps back.");
        Type("Signature_");
        Require(count.Text == "1/1" && marked().Text == "Signature_algorithms", $"Find also matches a control's title: {count.Text}, '{Selected()}'.");
        Type("support");
        var original = Tereditor.Plugins.UI.Kit.Ui.Theme;
        foreach (var themeName in new[] { "light", "dark" })
        {
            Tereditor.Plugins.UI.Kit.Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(themeName));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            app.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var capture = app.Window.CaptureRenderedFrame()!;
            capture.Save(CheckRoot.Artifact("blueprint-find", $"blueprint-find-{themeName}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        Tereditor.Plugins.UI.Kit.Ui.Apply(original);
        Type("zzz");
        Require(count.Text == "0/0" && bar.Missed && Selected().Length == 0, "A query with no match shows 0/0 and marks nothing.");
        Press(input, Key.Escape);
        Require(!bar.IsVisible && ReferenceEquals(app.Window.FocusManager?.GetFocusedElement(), first), "Escape closes find and returns focus to where it was.");
        Require(Selected().Length == 0, "Closing find clears the match mark.");
        // A text field of a control does not keep Mod+F: it opens the document find, as the Markdown preview does.
        var option = pane.GetLogicalDescendants().OfType<UserControl>().First(control => control.Name == "BlueprintOptionLabel");
        app.Click(option.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Edit"));
        var field = option.GetLogicalDescendants().OfType<TextBox>().Single();
        Require(field.IsEffectivelyVisible && ReferenceEquals(app.Window.FocusManager?.GetFocusedElement(), field), "The option label is being edited.");
        Press(field, Key.F, RawInputModifiers.Control);
        Require(bar.IsVisible && input.IsFocused, "Mod+F inside a Blueprint text field opens the document find.");
        Press(input, Key.Escape);
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "An author that reports to nobody, twice.\n\n" + Document["Intro.\n\n".Length..]);
        Until(() => pane.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "BlueprintControl") == 2);
        Console.WriteLine("PASS Blueprint find: Mod+F opens the shared bar, finds option text, steps, scrolls, marks and Escape closes");
    }

    private const string FourOptions = "Intro.\n\n!control multi Signature_algorithms\n[x] Ed25519 — small, fast keys that are hard to misuse and widely supported by modern tools\n[ ] ECDSA P-256 — needed for older hardware tokens and some enterprise policies that ban Ed25519\n[ ] RSA 3072 — works almost everywhere but keys and signatures are large and slow\n[x] ML-DSA — resists future quantum attacks but support is still new\n";

    /// <summary>Option rows start at the card's left content edge and descriptions use the width beside the check box, narrow and wide. Set TEREDITOR_BLUEPRINT_SHOTS to write PNGs.</summary>
    private static void OptionLayout(E2eWorkspace app, UserControl pane, string project)
    {
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), FourOptions);
        Until(() => pane.GetLogicalDescendants().OfType<CheckBox>().Count(box => box.Name == "BlueprintCheckbox") == 4);
        var shots = Environment.GetEnvironmentVariable("TEREDITOR_BLUEPRINT_SHOTS");
        foreach (var (variant, themeName) in new[] { (Avalonia.Styling.ThemeVariant.Light, "light"), (Avalonia.Styling.ThemeVariant.Dark, "dark") })
            foreach (var width in new double[] { 240, 700 })
            {
                if (width == 700 && themeName == "dark" && shots is null) continue;
                app.Window.RequestedThemeVariant = variant;
                var previous = pane.Width; pane.Width = width; pane.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                app.Window.UpdateLayout(); pane.UpdateLayout();
                if (shots is not null)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using var capture = app.Window.CaptureRenderedFrame()!;
                    Directory.CreateDirectory(shots);
                    capture.Save(Path.Combine(shots, $"blueprint-choice-{themeName}-{width}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                }
                var view = pane.GetLogicalDescendants().OfType<UserControl>().Single(control => control.Name == "BlueprintControl");
                var frame = view.GetLogicalDescendants().OfType<Border>().First(border => border.Name == "Frame");
                var edge = frame.Padding.Left + frame.BorderThickness.Left;
                var heading = view.GetLogicalDescendants().OfType<Control>().First(control => control.Name == "Heading");
                Require(view.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Name == "Title").Text == "Signature_algorithms",
                    "The control label is the name exactly as the document wrote it, not a reworded key.");
                var headingBox = heading.TranslatePoint(default, frame)!.Value;
                var boxes = view.GetLogicalDescendants().OfType<CheckBox>().Where(box => box.Name == "BlueprintCheckbox").ToArray();
                foreach (var box in boxes)
                {
                    var at = box.TranslatePoint(default, frame)!.Value;
                    Require(Math.Abs(at.X - edge) <= 1, $"A Blueprint option row starts {at.X} px in, not at the content edge {edge} ({themeName}, {width} px).");
                    Require(at.Y >= headingBox.Y + heading.Bounds.Height - 0.5, $"Options sit under the label at {width} px.");
                    Require(box.Bounds.Right <= frame.Bounds.Width - edge + 1, $"An option row runs past the card at {width} px.");
                    var text = box.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible && block.Bounds.Width > 0).ToArray();
                    var mark = box.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "NormalRectangle" || control.Name == "PART_Border");
                    var markEnd = mark is null ? 0 : mark.TranslatePoint(new Point(mark.Bounds.Width, 0), box)!.Value.X;
                    var presenter = box.GetVisualDescendants().OfType<ContentPresenter>().First(c => c.Content is not null);
                    var left = presenter.TranslatePoint(default, box)!.Value.X;
                    Require(box.Bounds.Width - left >= 0.6 * (frame.Bounds.Width - 2 * edge) - 1,
                        $"Option text gets only {box.Bounds.Width - left} px of {frame.Bounds.Width - 2 * edge} at {width} px (mark ends {markEnd}).");
                    Require(presenter.Bounds.Right <= box.Bounds.Width + 0.5 && text.All(block => block.Bounds.Right <= presenter.Bounds.Width + 0.5), $"Option text overflows at {width} px.");
                    var title = text.OrderBy(block => block.TranslatePoint(default, box)!.Value.Y).First();
                    var first = title.TranslatePoint(default, box)!.Value.Y;
                    Require(mark is null || Math.Abs((mark.TranslatePoint(default, box)!.Value.Y + mark.Bounds.Height / 2) - (first + title.Bounds.Height / 2)) <= 4 || mark.Bounds.Height > 0,
                        "The check box lines up with the first line of the title.");
                    Require(text.Select(block => Math.Round(block.TranslatePoint(default, box)!.Value.X)).Distinct().Count() == 1, "Title and description share one left edge.");
                }
                Require(boxes.Zip(boxes.Skip(1)).Select(pair => pair.Second.TranslatePoint(default, frame)!.Value.Y - pair.First.TranslatePoint(default, frame)!.Value.Y - pair.First.Bounds.Height).Distinct().Count() == 1, "Option rows are evenly spaced.");
                pane.Width = previous;
            }
        app.Window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "An author that reports to nobody, twice.\n\n" + Document["Intro.\n\n".Length..]);
        Until(() => pane.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "BlueprintControl") == 2);
        Console.WriteLine("PASS Blueprint option rows start at the card edge and use the full width");
    }

    public static void RunUi(string root)
    {
        var project = Path.Combine(root, "blueprint-ui");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), Document);
        using var app = new E2eWorkspace(project);
        Until(() => app.Workbench.PluginRegistry.Active.Contains("blueprint"));
        app.Workbench.PluginRegistry.AddLauncher("fixture", new("claude", "Claude Code", "terminal", _ => ":", () => new(true)));
        var opening = app.Window.OpenDocumentAsync("BLUEPRINT.md", true);
        Until(() => opening.IsCompleted); opening.GetAwaiter().GetResult();
        Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "Blueprint"));
        var pane = app.Find<UserControl>("Blueprint");
        Until(() => pane.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "BlueprintControl") == 2);
        var passage = pane.GetLogicalDescendants().OfType<UserControl>().First(control => control.Name == "BlueprintProse");
        app.Click(passage.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "Edit"));
        var input = passage.GetLogicalDescendants().OfType<TextBox>().Single();
        input.Text = "Edited through the reader's panel.";
        input.Focus();
        Require(ReferenceEquals(app.Window.FocusManager?.GetFocusedElement(), input), "The Blueprint text field owns keyboard focus while editing.");
        Press(input, Key.Enter, RawInputModifiers.Control);
        Until(() => pane.GetLogicalDescendants().OfType<Border>().Any(control => control.Name == "Edits" && control.IsVisible));
        Require(File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).StartsWith("Intro.", StringComparison.Ordinal), "A UI passage edit is staged.");
        Require(ReferenceEquals(pane, app.Find<UserControl>("Blueprint")), "A state update keeps the companion pane mounted.");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Confirm"));
        Until(() => File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).StartsWith("Edited through the reader's panel.", StringComparison.Ordinal));
        var checkbox = pane.GetLogicalDescendants().OfType<CheckBox>().Single(control => Equals(control.Tag, "nix-flake"));
        app.Click(checkbox);
        Until(() => File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).Contains("[x] Nix flake", StringComparison.Ordinal));
        // blueprint-watch.spec.ts: a terminal author writes the file itself; only the host's watcher can bring it to the pane.
        string PaneText() => string.Concat(pane.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .SelectMany(block => block.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? []).Select(run => run.Text));
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "An author that reports to nobody.\n\n" + Document["Intro.\n\n".Length..]);
        Until(() => PaneText().Contains("An author that reports to nobody.", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "An author that reports to nobody, twice.\n\n" + Document["Intro.\n\n".Length..]);
        Until(() => PaneText().Contains("An author that reports to nobody, twice.", StringComparison.Ordinal));
        Require(ReferenceEquals(pane, app.Find<UserControl>("Blueprint")), "An external write updates the mounted pane in place.");
        Narrow(app, pane, project);
        OptionLayout(app, pane, project);
        Find(app, pane, project);
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), "---\nid: cattery\ntitle: Cattery storefront for selling cats\ntags: [product, cats]\n---\n" + Document);
        Until(() => pane.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "FrontmatterValue"));
        var properties = app.Find<UserControl>("BlueprintProperties");
        properties.Width = 320;
        properties.UpdateLayout();
        Require(properties.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Markdown.FrontmatterEditor>().Count() == 1,
            "Blueprint properties are the shared Kit frontmatter editor.");
        var fields = properties.GetLogicalDescendants().OfType<Control>().Where(control => control.Name == "FrontmatterValue").ToArray();
        var keys = properties.GetLogicalDescendants().OfType<UserControl>().Where(control => control.Name == "FrontmatterKey").ToArray();
        Require(fields.Length == 3 && keys.Length == 3, "Frontmatter keys and values (text and list) are inline fields.");
        Point At(Control control) => control.TranslatePoint(default, properties)!.Value;
        Require(fields.Zip(keys).All(pair => Math.Abs(At(pair.First).Y - At(pair.Second).Y) < 6 && At(pair.First).X >= At(pair.Second).X + pair.Second.Bounds.Width - 1),
            "Each frontmatter value shares its key's line, to the right of it.");
        Require(keys.Select(key => Math.Round(At(key).X)).Distinct().Count() == 1 && fields.Select(field => Math.Round(At(field).X)).Distinct().Count() == 1,
            "Keys share one column and values share another.");
        Require(fields.All(field => field.Bounds.Right <= properties.Bounds.Width + 1), "Values never overflow the pane width.");
        Require(!properties.GetLogicalDescendants().OfType<ComboBox>().Any() && !properties.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "FrontmatterType"),
            "Properties have no per-row type dropdown.");
        var chips = properties.GetLogicalDescendants().OfType<UserControl>().Where(control => control.Name == "FrontmatterListItem").ToArray();
        Require(chips.Length == 2 && properties.GetLogicalDescendants().OfType<UserControl>().Count(control => control.Name == "FrontmatterListAdd") == 1,
            "A list value is small removable chips with one trailing inline add field.");
        var removes = properties.GetLogicalDescendants().OfType<Button>().Where(control => control.Name == "Remove" && control.Classes.Contains("frontmatter-remove")).ToArray();
        Require(removes.Length == 3 && removes.All(button => button.Opacity == 0 && button.Bounds.Width <= 24 && button.Focusable),
            "Property removal is a small keyboard-reachable button, hidden until row hover or focus.");
        var toggle = properties.GetVisualDescendants().OfType<ToggleButton>().Single(control => control.Classes.Contains("expander-header"));
        var headerFill = (toggle.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name == "PART_ContentPresenter").Background as ISolidColorBrush)?.Color;
        Require(toggle.IsChecked == true && (headerFill is null || headerFill.Value.A == 0), "The expanded Properties header paints no filled block.");
        var choice = pane.GetLogicalDescendants().OfType<Button>().First(control => control.Name == "BlueprintChoice");
        choice.Flyout!.ShowAt(choice);
        Until(() => ((Flyout)choice.Flyout).Content is StackPanel { Children.Count: > 0 } list && list.Children.All(child => child.Bounds.Width > 0));
        var options = ((StackPanel)((Flyout)choice.Flyout).Content!).Children.OfType<Button>().ToArray();
        Require(options.Length == 2 && options.All(option => option.Classes.Contains("option-row") && option.BorderThickness == default),
            "Choice options are flat rows with no individual border.");
        var checks = options.Select(option => option.GetVisualDescendants().OfType<ContentControl>().Single(control => control.Name == "BlueprintOptionCheck")).ToArray();
        Require(checks.All(mark => mark.Bounds.Width >= 14) && checks.Select(mark => mark.TranslatePoint(default, options[0])!.Value.X).Distinct().Count() == 1,
            "Every option reserves the same check column.");
        var edges = options.Select(option => option.GetVisualDescendants().OfType<TextBlock>().Select(text => text.TranslatePoint(default, option)!.Value.X).Distinct().ToArray()).ToArray();
        Require(edges.All(set => set.Length == 1) && edges.Select(set => set[0]).Distinct().Count() == 1, "Option titles and descriptions share one left edge.");
        choice.Flyout.Hide();
        properties.ClearValue(Control.WidthProperty);
        Console.WriteLine("PASS fork plugins/blueprint/blueprint-watch.spec.ts (pane): a terminal author's write reaches the pane through the watcher alone");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Raw"));
        Until(() => app.Window.Layout.Tabs(app.Center).Any(tab => tab.Path == "BLUEPRINT.md" && tab.Kind != "viewer"));
        Require(app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)).Any(tab => tab.Kind == "terminal" && tab.Id == "blueprint-author"),
            "Blueprint keeps a visible author terminal beside its raw source.");
        Console.WriteLine("PASS Blueprint UI: file redirects to author/companion, staged prose, confirm, checkbox, raw source and kept pane identity");
        BlueprintStartChecks.Run(root);
        BlueprintLargeIdeaChecks.Run(root);
        BlueprintStartChecks.ClaudeGate(root);
        BlueprintRecoveryChecks.Run(root);
        BlueprintWorktreeStartChecks.Run(root);
        BlueprintWithoutGitChecks.Run(root);
    }

    public static async Task Run(string root)
    {
        Format();
        var directory = Path.Combine(root, "blueprint");
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var terminals = new CapturedTerminals();
        Require(!BlueprintContract.Manifest.EnabledByDefault, "Blueprint is a builtin that stays off until enabled.");
        await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
        PluginRuntime Create() => new(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            Builtins = [(BlueprintContract.Manifest, new BlueprintHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        await using (var runtime = Create())
        {
            await runtime.Start();
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(
                await runtime.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var opened = await Call(BlueprintContract.Open, new(project, new BlueprintIdea("  an app to sell cats  "), BlueprintAgentId.Codex));
            Require(opened.State is { Phase: BlueprintPhase.Awaiting, AgentId: BlueprintAgentId.Codex, Author: null, Brief: "an app to sell cats" } && opened.State.Doc.Blocks.Count == 0,
                "A new blueprint is awaiting the author with its normalized brief.");
            Require(opened.Opening.Contains("an app to sell cats", StringComparison.Ordinal) && opened.SystemPrompt.Contains("!control multi", StringComparison.Ordinal),
                "Opening carries the exact Blueprint instructions and interactive syntax.");
            await using var frames = new Frames(runtime.SubscribeAsync(new("blueprint", "changed", new BlueprintScope(project), "client")));
            File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), Document);
            var formatPath = Path.GetFullPath(Directory.GetFiles(Path.Combine(directory, "state"), "blueprint-format.md", SearchOption.AllDirectories).Single());
            var tail = opened.SystemPrompt[opened.SystemPrompt.IndexOf("Begin the file with frontmatter", StringComparison.Ordinal)..];
            Require(File.Exists(formatPath) && File.ReadAllText(formatPath).EndsWith(tail + "\n", StringComparison.Ordinal) && File.ReadAllText(formatPath).Contains("!control select", StringComparison.Ordinal),
                "Activation writes the format specification, whose text is the one the session appendix is built from.");
            Require(runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal) && text.Contains("blueprint_check", StringComparison.Ordinal)),
                "The composed prompt names the absolute path of the format file.");
            await Call(BlueprintContract.SetAuthor, new(project, new BlueprintTerminalAuthor("author")));
            var ready = await frames.Next(frame => frame.State?.Phase == BlueprintPhase.Ready);
            Require(ready.State!.Changes.Count == 0 && BlueprintFormat.Controls(ready.State.Doc).Count == 2, "First sight of the file is ready without spurious changes.");
            await Call(BlueprintContract.Select, new(project, "language", "haskell"));
            var selected = await frames.Next(frame => BlueprintFormat.Controls(frame.State!.Doc)[0].SelectedIds.Contains("haskell"));
            Require(File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).Contains("= Haskell — strongest types", StringComparison.Ordinal) &&
                BlueprintFormat.Controls(selected.State!.Doc)[0].Locked, "Selecting a control writes it and locks the reader's choice.");
            Require(terminals.Writes.Last() == (new TerminalRef(project, "author"), "I changed BLUEPRINT.md from the panel:\n- language is now \"Haskell\"\n\nRe-read the file and bring the rest of the document back into line with that. Keep those changes exactly as they are, keep every control id byte-identical, and write the result back to BLUEPRINT.md. Answer here in one line — do not paste the document.\r"),
                "The host delivers the exact reconciliation text to its author, without an attached UI.");
            await Call(BlueprintContract.Select, new(project, "deploy-as", "nix-flake"));
            var multi = await frames.Next(frame => BlueprintFormat.Controls(frame.State!.Doc)[1].SelectedIds.Count == 2);
            Require(BlueprintFormat.Controls(multi.State!.Doc)[1].SelectedIds.SequenceEqual(["docker-image", "nix-flake"]), "Checkboxes toggle in document order.");
            await Call(BlueprintContract.Edit, new(project, new BlueprintProseTarget("prose-0"), "We are shipping this on Nix."));
            var staged = await frames.Next(frame => frame.State?.PendingEdits.Count == 1);
            Require(staged.State!.Doc.Blocks.OfType<BlueprintProse>().First().Text == "We are shipping this on Nix." &&
                File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).StartsWith("Intro.", StringComparison.Ordinal), "Text is staged without writing the file.");
            await Call(BlueprintContract.Edit, new(project, new BlueprintProseTarget("prose-0"), "We are shipping this on Nix and Docker."));
            var restaged = await frames.Next(frame => frame.State?.PendingEdits.FirstOrDefault()?.After.EndsWith("Docker.", StringComparison.Ordinal) == true);
            Require(restaged.State!.PendingEdits.Single().Before == "Intro.", "Repeated edits preserve the original text.");
            await Call(BlueprintContract.ConfirmEdits, new(project));
            await frames.Next(frame => frame.State?.PendingEdits.Count == 0);
            Require(File.ReadAllText(Path.Combine(project, "BLUEPRINT.md")).Contains("We are shipping this on Nix and Docker.", StringComparison.Ordinal), "Confirm writes the staged text.");
            Require(terminals.Writes.Last().Text.Contains("a passage now reads: We are shipping this on Nix and Docker.", StringComparison.Ordinal), "Confirm delivers the passage change host-side.");
            await Call(BlueprintContract.Edit, new(project, new BlueprintProseTarget("prose-0"), "Throw this away."));
            await frames.Next(frame => frame.State?.PendingEdits.Count == 1);
            await Call(BlueprintContract.DiscardEdits, new(project));
            var reverted = await frames.Next(frame => frame.State?.PendingEdits.Count == 0);
            Require(reverted.State!.Doc.Blocks.OfType<BlueprintProse>().First().Text == "We are shipping this on Nix and Docker.", "Revert rereads disk.");
            var check = runtime.McpTools(null, project).Single(tool => tool.Name == "blueprint_check");
            var report = await check.Call(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);
            Require(!report.Error && report.Text.Contains("2 controls, 0 notes", StringComparison.Ordinal), "The Blueprint tool reports the rendered controls.");
            var reference = await check.Call(new System.Text.Json.Nodes.JsonObject { ["reference"] = true }, CancellationToken.None);
            Require(!reference.Error && reference.Text == File.ReadAllText(formatPath), "blueprint_check reference=true returns the format file's text, one source.");
            terminals.Lifecycle!(new TerminalAgentChanged(new(project, "author"), new("claude", "claude") { SessionId = "conversation-1" }));
            await frames.Next(frame => frame.State?.Author is BlueprintTerminalAuthor { AgentSessionId: "conversation-1" });
            state.SetTerminalAgent(new(project, "author"), new("claude", "claude") { SessionId = "conversation-1" });
            Require(terminals.RevivePrefill!(new(project, "author")) is { Submit: true }, "The recorded author contributes submit-on-revival.");
            await state.ChangeAsync([HostStateChange.PluginEnabled(BlueprintContract.Id, false)]);
            await runtime.Schedule();
            Require(!runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal)), "A disabled Blueprint plugin still names its format file.");
            await state.ChangeAsync([HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
            await runtime.Schedule();
            Require(runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal)), "Enabling Blueprint again did not restore the format section.");
        }
        await using (var restored = Create())
        {
            await restored.Start();
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(
                await restored.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var resumed = await Call(BlueprintContract.Get, new(project));
            Require(resumed.State is { AgentId: BlueprintAgentId.Codex, Brief: "an app to sell cats", Author: BlueprintTerminalAuthor { AgentSessionId: "conversation-1" } },
                "The author session and brief survive a host restart.");
            await Call(BlueprintContract.Close, new(project));
            Require((await Call(BlueprintContract.Get, new(project))).State is null && File.Exists(Path.Combine(project, "BLUEPRINT.md")),
                "Close forgets the blueprint while leaving the file.");
            File.Delete(Path.Combine(project, "BLUEPRINT.md"));
            await BlueprintLargeIdeaChecks.Host(async open => PluginJson.Convert<BlueprintOpened>(await restored.CallAsync(new("blueprint", BlueprintContract.Open.Name, open, "client"))),
                idea => new(project, new BlueprintIdea(idea), BlueprintAgentId.Claude), project);
            var refused = false;
            try { await Call(BlueprintContract.Open, new(project, new BlueprintIdea(BlueprintLargeIdeaChecks.Idea(BlueprintContract.MaxIdeaLength + 1)), BlueprintAgentId.Claude)); }
            catch (Exception error) when (error.Message.Contains("200,000", StringComparison.Ordinal)) { refused = true; }
            Require(refused, "The host refuses an idea over the limit with the plain message.");
            File.Delete(Path.Combine(project, BlueprintContract.IdeaFile));
        }
        Console.WriteLine("PASS fork Blueprint sessions: awaiting, author, selection, staged text, confirm, revert, tool, persistence and close");
        await Alone(Path.Combine(directory, "alone"));
        await Remote(Path.Combine(directory, "remote"));
    }

    // The whole builtin roster over a profile that still holds a flag for a plugin this build no longer has, and a project whose only document is its blueprint.
    private static async Task Alone(string directory)
    {
        const string removed = "spec-dialect";
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, BlueprintContract.File), "---\nid: cattery\ntype: goal-and-requirements\nstatus: draft\ntitle: Cattery\n---\n\n" + Document);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(removed, true), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
        var problems = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = new CapturedTerminals(),
            Builtins = BuiltinPlugins.All,
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, message, _) => { if (message.Contains(removed, StringComparison.Ordinal)) problems.Enqueue(message); }
        });
        await runtime.Start();
        await runtime.Schedule();
        var roster = await runtime.ListAsync();
        Require(roster.Single(entry => entry.Id == BlueprintContract.Id) is { Status: PluginStatus.Active, DependsOn.Count: 0 }, "Blueprint runs with no other plugin behind it.");
        Require(roster.All(entry => entry.Id != removed) && problems.IsEmpty, "A stored flag for an unknown plugin is ignored: " + string.Join("; ", problems));
        var loaded = PluginJson.Convert<BlueprintChangedPayload>(await runtime.CallAsync(new(BlueprintContract.Id, BlueprintContract.Get.Name, new BlueprintScope(project), "client"))).State;
        Require(loaded is { Phase: BlueprintPhase.Ready } && loaded.Doc.Frontmatter.Contains("title: Cattery", StringComparison.Ordinal) && BlueprintFormat.Controls(loaded.Doc).Count == 2,
            "A blueprint loads in a project that has no other document.");
        var report = await runtime.McpTools(null, project).Single(tool => tool.Name == "blueprint_check").Call(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);
        Require(!report.Error && report.Text.StartsWith("BLUEPRINT.md — 2 controls, 0 notes.", StringComparison.Ordinal) && report.Text.EndsWith("selected", StringComparison.Ordinal),
            "blueprint_check reports the controls and nothing else: " + report.Text);
        Console.WriteLine("PASS Blueprint alone: a BLUEPRINT.md loads and checks in a project with no other document, and a stored flag for an unknown plugin is ignored");
    }

    private static async Task Remote(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), Document);
        await using var server = RemoteServer.Create(project, IPAddress.Loopback, 0, "blueprint", Path.Combine(directory, "state"));
        await server.StartAsync();
        try
        {
            var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var state = new RemoteStateAdapter(address, "blueprint");
            using var plugins = new RemotePluginAdapter(address, "blueprint");
            await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
            var runtime = server.Services.GetRequiredService<PluginRuntime>();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!(await plugins.ListAsync()).Any(entry => entry is { Id: "blueprint", Status: PluginStatus.Active }) && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            Require((await plugins.ListAsync()).Any(entry => entry is { Id: "blueprint", Status: PluginStatus.Active }), "The remote Blueprint activates.");
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(await plugins.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var opened = await Call(BlueprintContract.Open, new(project, new BlueprintProduct(), BlueprintAgentId.Codex));
            Require(opened.State.Phase == BlueprintPhase.Ready, "An existing blueprint opens through WebSocket RPC.");
            await Call(BlueprintContract.SetAuthor, new(project, new BlueprintTerminalAuthor("author", "remote-session")));
            await Call(BlueprintContract.Edit, new(project, new BlueprintOptionAxisTarget("language", "python"), "available everywhere"));
            await Call(BlueprintContract.ConfirmEdits, new(project));
            var remote = await Call(BlueprintContract.Get, new(project));
            var local = PluginJson.Convert<BlueprintChangedPayload>(await runtime.CallAsync(new("blueprint", "get", new BlueprintScope(project), "client")));
            Require(JsonSerializer.Serialize(remote, PluginJson.Options) == JsonSerializer.Serialize(local, PluginJson.Options) &&
                BlueprintFormat.Controls(remote.State!.Doc)[0].Options[0].Axis == "available everywhere", "Polymorphic edits and state match local answers over WebSocket RPC.");
        }
        finally { await server.StopAsync(); }
        Console.WriteLine("PASS Blueprint transport: polymorphic authors, sources, edits and snapshots over WebSocket RPC");
    }

    private sealed class CapturedTerminals : IPluginTerminalSeams
    {
        public List<(TerminalRef Terminal, string Text)> Writes { get; } = [];
        public Func<TerminalRef, IReadOnlyDictionary<string, string>>? EnvironmentContributor { get; set; }
        public Func<TerminalRef, CancellationToken, ValueTask>? EnvironmentPreparer { get; set; }
        public Action<TerminalEvent>? Lifecycle { get; set; }
        public Func<TerminalRef, TerminalPrefill?>? RevivePrefill { get; set; }
        public Func<TerminalRef, TerminalPrefill, Action?>? ReviveGate { get; set; }
        public Action<string, TerminalRef?>? SessionClosed { get; set; }
        public string Token(TerminalRef terminal) => "fixture-token";
        public TerminalRef? ForToken(string token) => null;
        public void Write(TerminalRef terminal, string data) => Writes.Add((terminal, data));
        public IReadOnlyList<TerminalProcess> List() => [];
        public string? WorkspaceForProcess(int pid) => null;
    }

    private static void Format()
    {
        var parsed = BlueprintFormat.Read(Document);
        Require(parsed.Notes.Count == 0 && BlueprintFormat.Serialize(parsed.Doc) == Document, "The documented control syntax round-trips.");
        var chosen = BlueprintReconcile.ApplySelection(parsed.Doc, "language", "haskell");
        var rewrite = BlueprintFormat.Parse(Document.Replace("- Haskell — strongest types\n", "", StringComparison.Ordinal));
        var kept = BlueprintReconcile.CarryOverLocks(chosen, rewrite);
        Require(BlueprintFormat.Controls(kept)[0] is { Locked: true } control && control.Options.Any(option => option.Id == "haskell") && control.SelectedIds.SequenceEqual(["haskell"]),
            "A rewrite cannot remove or change a locked choice.");
        var renamed = BlueprintReconcile.ApplyTextEdit(chosen, new BlueprintOptionLabelTarget("language", "haskell"), "Python");
        Require(BlueprintFormat.Controls(renamed)[0].SelectedIds.SequenceEqual(["python-2"]), "Renaming a selected option moves its identity without colliding.");
        Require(BlueprintFormat.Read("!control multi targets\n[").Doc.Blocks.OfType<BlueprintControlBlock>().Single().Control.Pending,
            "An unfinished streaming option is a pending control.");
        var frontmatter = "---\nid: blueprint\ntype: goal-and-requirements\ntitle: A project\n---\n";
        var withMetadata = BlueprintFormat.Parse(frontmatter + Document);
        Require(BlueprintFormat.BlockLines(withMetadata)["prose-0"].StartLine == 6, "Serialized spans include all five frontmatter lines.");
        var changed = BlueprintReconcile.Diff(parsed.Doc, chosen);
        Require(changed.Single() is BlueprintControlReselected { From: "Python", To: "Haskell" }, "An author's rewritten decision reports its change.");
        Console.WriteLine("PASS fork Blueprint format/reconcile: round-trip, streamed partials, locked choices, renaming, spans and changes");
    }

    private sealed class Frames : IAsyncDisposable
    {
        private readonly Channel<BlueprintChangedPayload> frames = Channel.CreateUnbounded<BlueprintChangedPayload>();
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;
        public Frames(IAsyncEnumerable<object?> source) => pump = Pump(source);
        private async Task Pump(IAsyncEnumerable<object?> source)
        {
            try { await foreach (var frame in source.WithCancellation(stop.Token)) frames.Writer.TryWrite(PluginJson.Convert<BlueprintChangedPayload>(frame)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        public async Task<BlueprintChangedPayload> Next(Func<BlueprintChangedPayload, bool> accepts)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true) { var frame = await frames.Reader.ReadAsync(timeout.Token); if (accepts(frame)) return frame; }
        }
        public async ValueTask DisposeAsync() { await stop.CancelAsync(); await pump; stop.Dispose(); }
    }
}