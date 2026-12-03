using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;

using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

/// <summary>
/// Files › Changed in a folder that is not a Git repository: the message sits inside the pane's 12 px inset on both
/// sides, wraps instead of cutting off when the pane is narrow, and the Git-only toolbar (scope, List | Tree,
/// comparison) is not shown. Renders the pane in light and dark, wide and narrow, to PNG for the review.
/// </summary>
internal static class PlainFolderPanesE2E
{
    private const string Message = "This folder is not a Git repository.";
    private const double Inset = 12;

    /// <summary>What one theme's pane showed, read before any assertion so every picture is taken first.</summary>
    private sealed record Facts(string Theme, string Text, bool Wraps, bool Trims, double Left, double Right, double PaneWidth,
        double NarrowAvailable, double NarrowTextWidth, double NarrowHeight, double FontSize, bool ToolbarVisible, IReadOnlyDictionary<string, bool> GitControls);

    internal static void Run(string root)
    {
        var folder = Path.Combine(root, "plain-folder-panes");
        Directory.CreateDirectory(Path.Combine(folder, "src"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "plain\n");
        File.WriteAllText(Path.Combine(folder, "src", "app.txt"), "app\n");
        var profile = folder + "-profile";
        var original = Ui.Theme;
        var facts = new List<Facts>();
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Themes.Resolve(theme));
                using var app = new E2eWorkspace(folder, profileRoot: profile);
                Until(() => app.Window.WorkspaceMounted);
                app.ShowTool("files");
                app.Click(app.Find<ToggleButton>("FilesModeChanged"));
                var changed = app.Find<Grid>("ChangesPanel");
                // The message is the body row's text, whatever wraps it.
                TextBlock? Notice() => changed.Children[1] is TextBlock direct ? direct : changed.Children[1].GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault();
                Until(() => Notice() is { IsEffectivelyVisible: true });
                var notice = Notice()!;

                // Pictures first: the wide pane, then a narrow one. A failed assertion below still leaves them.
                Render(app, theme, "wide");
                // Narrow: the Changed pane itself is held at 150 px, so the rest of the workbench keeps its layout.
                changed.Width = 150; Settle(400);
                Render(app, theme, "narrow");
                var narrowAvailable = notice.Bounds.Width;
                var narrowHeight = notice.Bounds.Height;
                var probe = new TextBlock { Text = Message, FontSize = notice.FontSize, FontWeight = notice.FontWeight, FontFamily = notice.FontFamily };
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                changed.Width = double.NaN; Settle(400);

                var origin = notice.TranslatePoint(default, changed);
                var left = origin?.X ?? double.NaN;
                var paneWidth = changed.Bounds.Width;
                var right = paneWidth - (left + notice.Bounds.Width);
                var toolbar = app.Window.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "ChangesToolbar");
                var gitControls = new Dictionary<string, bool>();
                foreach (var name in new[] { "ChangesScope", "ChangesList", "ChangesTree" })
                {
                    var control = app.Window.GetLogicalDescendants().OfType<Control>().FirstOrDefault(item => item.Name == name);
                    gitControls[name] = control is not null && control.IsEffectivelyVisible;
                }
                facts.Add(new Facts(theme, notice.Text ?? "", notice.TextWrapping == TextWrapping.Wrap, notice.TextTrimming != TextTrimming.None,
                    left, right, paneWidth, narrowAvailable, probe.DesiredSize.Width, narrowHeight, notice.FontSize,
                    toolbar?.IsEffectivelyVisible ?? false, gitControls));
            }
        }
        finally { Ui.Apply(original); }

        foreach (var fact in facts)
        {
            Require(fact.Text == Message, $"{fact.Theme}: the message must read \"{Message}\", not \"{fact.Text}\".");
            Require(fact.Wraps && !fact.Trims, $"{fact.Theme}: the message must wrap, not cut off with an ellipsis.");
            Require(fact.Left >= Inset - 0.5 && fact.Right >= Inset - 0.5,
                $"{fact.Theme}: the message must keep a {Inset:0} px inset on both sides: left {fact.Left:0.#}, right {fact.Right:0.#} px in a {fact.PaneWidth:0}px pane.");
            Console.WriteLine($"PASS {fact.Theme}: the message sits {fact.Left:0}px from the left and {fact.Right:0}px from the right of the pane");
            Require(fact.NarrowTextWidth > fact.NarrowAvailable, $"{fact.Theme}: the narrow check needs a pane narrower than the message: {fact.NarrowAvailable:0} px for {fact.NarrowTextWidth:0} px of text.");
            Require(fact.NarrowHeight > fact.FontSize * 1.5, $"{fact.Theme}: a narrow pane must wrap the message onto two lines: height {fact.NarrowHeight:0.#} px.");
            Console.WriteLine($"PASS {fact.Theme}: in a narrow pane the message wraps to {fact.NarrowHeight:0} px tall");
            Require(!fact.ToolbarVisible, $"{fact.Theme}: the Changed toolbar must not be shown in a folder that is not a Git repository.");
            foreach (var (name, visible) in fact.GitControls)
                Require(!visible, $"{fact.Theme}: {name} needs Git and must not be shown in a folder that is not a Git repository.");
            Console.WriteLine($"PASS {fact.Theme}: the scope picker and List | Tree toggle are not shown");
        }
    }

    private static void Render(E2eWorkspace app, string theme, string label)
    {
        Settle(300);
        using var frame = app.Window.CaptureRenderedFrame();
        Require(frame is not null, $"The Changed pane did not render ({theme}, {label}).");
        var path = CheckRoot.Artifact("plain-folder-panes", $"changed-{theme}-{label}.png");
        frame!.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }
}