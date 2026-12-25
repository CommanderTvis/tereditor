using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.Plugins.Processes;
using Tereditor.Plugins.Processes.UI;
using Tereditor.Plugins.UI.Kit;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// Where menus open. Every menu and flyout made in src states its <c>Placement</c>, so a button menu cannot fall back to opening
/// centered on its button; then one real button of each kind is clicked and its popup measured: below with left edges together,
/// below with right edges together, above at the bottom of the window, and at the pointer on a right click. Near the window's right
/// edge a button's popup slides in instead of flipping, and has the page zoom's scale, not the pressed button's.
/// </summary>
internal static partial class MenuPlacementChecks
{
    private static readonly string[] Popups = ["ContextMenu", "MenuFlyout", "Flyout"];

    internal static void Run()
    {
        Scan();
        Require(new ContextMenu().Placement == PlacementMode.Pointer, "A context menu opens at the pointer by default, which is what Placement = Pointer states.");
        BelowLeft();
        BelowRight();
        Above();
        PointerAndTap();
        PressShrinks();
        foreach (var zoom in new[] { 1, 1.5 }) NearTheEdge(zoom);
        PointerStillFlips();
        Console.WriteLine("PASS menu placement: every menu in src states where it opens; button menus open below with left or right edges together, or above at the window's bottom; "
            + "near the edge they slide in at full size, also zoomed; a right click opens at the pointer and still flips");
    }

    private static void Scan()
    {
        Require(Unplaced("class C { void M(Button b) { b.Flyout = new MenuFlyout(); var m = new ContextMenu { Name = \"x\" }; } Flyout f = new(); void N(Control c) => c.ContextMenu = new() { }; }").Count() == 4,
            "The scan finds menus made without a placement, target-typed ones too.");
        Require(!Unplaced("class C { Flyout f = new() { Placement = PlacementMode.Top }; void M() { var m = new MenuFlyout { Placement = PlacementMode.Pointer }; } }").Any(),
            "The scan accepts a stated placement.");
        Require(UnplacedXaml("<Button.Flyout><MenuFlyout></MenuFlyout></Button.Flyout><ContextMenu Placement=\"Pointer\"><ContextMenu.Resources/></ContextMenu>").Count() == 1,
            "The scan finds a menu written in XAML without a placement.");
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP menu placement scan: no source checkout"); return; }
        var found = Directory.EnumerateFiles(Path.Combine(checkout, "src"), "*.*", SearchOption.AllDirectories)
            .Select(file => (File: file, Path: Path.GetRelativePath(checkout, file).Replace('\\', '/')))
            // SpecDialect is being removed.
            .Where(file => !file.Path.Split('/').Any(part => part is "bin" or "obj") && !file.Path.StartsWith("src/Tereditor.Plugins.SpecDialect/", StringComparison.Ordinal))
            .SelectMany(file => (file.Path.EndsWith(".cs", StringComparison.Ordinal) ? Unplaced(File.ReadAllText(file.File))
                : file.Path.EndsWith(".axaml", StringComparison.Ordinal) ? UnplacedXaml(File.ReadAllText(file.File)) : []).Select(line => $"{file.Path}:{line}"))
            .Order(StringComparer.Ordinal).ToArray();
        Require(found.Length == 0, "A menu or flyout is made without a Placement. A button's menu opens BottomEdgeAlignedLeft (Right at a panel's right edge, "
            + "TopEdgeAligned* at the window's bottom); a right-click menu says Pointer:\n" + string.Join('\n', found));
    }

    private static IEnumerable<int> UnplacedXaml(string text) =>
        XamlMenu().Matches(text).Where(match => !match.Value.Contains(" Placement=", StringComparison.Ordinal))
            .Select(match => text.AsSpan(0, match.Index).Count('\n') + 1);

    [GeneratedRegex(@"<(ContextMenu|MenuFlyout|Flyout)(?=[\s/>])[^>]*>")]
    private static partial Regex XamlMenu();

    // Lines of the C# file that make a menu or flyout with no Placement in its initializer. Both sides of the platform conditions are read.
    private static IEnumerable<int> Unplaced(string source)
    {
        var found = new SortedDictionary<int, int>(); // position -> line
        foreach (var symbols in new string[][] { [], ["ANDROID", "BROWSER"] })
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(preprocessorSymbols: symbols));
            foreach (var creation in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                var type = creation is ObjectCreationExpressionSyntax named ? Simple(named.Type) : Target(creation);
                if (type is null || !Popups.Contains(type)) continue;
                if (creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().Any(set => set.Left.ToString() == "Placement") == true) continue;
                found[creation.SpanStart] = tree.GetLineSpan(creation.Span).StartLinePosition.Line + 1;
            }
        }
        return found.Values;
    }

    private static string Simple(TypeSyntax type) => type.ToString().TrimEnd('?').Split('.')[^1];

    // The type a target-typed new() gets: from the variable or property it initializes, or the menu property it is assigned to.
    private static string? Target(BaseObjectCreationExpressionSyntax creation) => creation.Parent switch
    {
        EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } } => Simple(declaration.Type),
        EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => Simple(property.Type),
        AssignmentExpressionSyntax set => set.Left.ToString().Split('.')[^1] switch { "ContextMenu" => "ContextMenu", "Flyout" or "ContextFlyout" => "Flyout", _ => null },
        _ => null
    };

    // A picker chip such as the new issue form's Labels: below the button, left edges together.
    private static void BelowLeft()
    {
        var form = new ForgeNewIssue("w-menu-placement", null, (_, _) => Task.FromResult(new ForgeCreateIssueResult(false, "")), _ => { }, () => { });
        // The pickers show once the form has choices to offer.
        form.SetChoices([new("bug", "d73a4a")], true);
        Show(form, window =>
        {
            var button = Find<Button>(window, "ForgeIssueLabels");
            var under = Corner(window, button, 0, button.Bounds.Height);
            var popup = Open(window, button, MouseButton.Left);
            Require(Near(popup.X, under.X) && Below(popup, under), $"Labels opens below its button, left edges together: popup {popup}, button bottom left {under}.");
        });
    }

    // A contributor card's buttons sit at its right edge: right edges together.
    private static void BelowRight()
    {
        var author = new GitHubContributor("user", "", "https://github.com/user", [1], [1], [0]);
        var card = new GitHubContributorCard(new ContributorsModel(), new(author, 1, 1, 1, 0),
            ContributorsModel.Periods.Select(period => (period.Name, (Action)(() => { }))), _ => { }, null)
        { VerticalAlignment = VerticalAlignment.Top };
        Show(card, window =>
        {
            var button = card.GetVisualDescendants().OfType<Button>().Last();
            var under = Corner(window, button, button.Bounds.Width, button.Bounds.Height);
            var popup = Open(window, button, MouseButton.Left);
            Require(Near(popup.Right, under.X) && Below(popup.TopLeft, under), $"Period opens below its button, right edges together: popup {popup}, button bottom right {under}.");
        });
    }

    // The Processes pane's footer button: the menu opens above it.
    private static void Above()
    {
        // The button acts on a terminal's row, so the pane needs one and the check selects it.
        var agent = new ProcessNode("agent:/p/a\0tab1", "agent", "Terminal agent", "", 1, 1, 1, [1], [], true);
        var snapshot = new ProcessSnapshot(1, [new(Tereditor.Plugins.Processes.Host.ProcessModel.AgentGroup, "group", "AI agents and daemons", "", null, 1, 1, [1], [agent], true)], 1, 1);
        var panel = new ProcessesPanel(() => Task.FromResult(snapshot), _ => Task.CompletedTask, message => throw new InvalidOperationException(message), () => true,
            settings: () => new ProcessesSettings(), change: _ => Task.CompletedTask);
        Show(panel, window =>
        {
            panel.Apply(snapshot);
            Settle();
            var row = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == agent.Label);
            Click(window, row, MouseButton.Left);
            Settle();
            var button = Find<Button>(window, "ProcessesMemoryLimit");
            var menu = (MenuFlyout)button.Flyout!;
            // Twice, with a new read in between: the rows are drawn both times.
            for (var round = 0; round < 2; round++)
            {
                var over = Corner(window, button, 0, 0);
                var popup = Open(window, button, MouseButton.Left);
                Require(menu.Items.Count > 0 && menu.Items.OfType<MenuItem>().All(item => item.GetVisualParent() is not null && item.Bounds.Height > 0), "The memory limit menu draws its rows.");
                Require(Near(popup.X, over.X) && popup.Bottom <= over.Y + 1 && over.Y - popup.Bottom < 8, $"Memory limit opens above its button, left edges together: popup {popup}, button top left {over}.");
                menu.Hide();
                Settle();
                panel.Apply(snapshot);
                Settle();
            }
        });
    }

    // An agent's launch button: a right click opens its menu at the pointer; on a touch screen a tap opens it below the button.
    private static void PointerAndTap()
    {
        foreach (var touch in new[] { false, true })
        {
            var button = new Button { Name = "Launch", Content = "Launch", Width = 80, Height = 28, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(60) };
            AgentLaunchMenu.Attach(button, "CheckLaunch", "Start", () => [new("check", "With a check")], _ => { }, touch);
            Show(button, window =>
            {
                var expected = touch ? Corner(window, button, 0, button.Bounds.Height) : Corner(window, button, button.Bounds.Width / 2, button.Bounds.Height / 2);
                var popup = Open(window, button, touch ? MouseButton.Left : MouseButton.Right);
                Require(Near(popup.X, expected.X) && Below(popup.TopLeft, expected),
                    $"{(touch ? "A tap opens the launch menu below its button" : "A right click opens the launch menu at the pointer")}: popup {popup}, expected {expected}.");
            });
        }
    }

    // A held button still looks pressed: its frame shrinks. The button itself, whose transform a popup copies, does not.
    private static void PressShrinks()
    {
        foreach (var button in new Button[] { new() { Content = "Press" }, new ToggleButton { Content = "Press" }, new RepeatButton { Content = "Press" } })
        {
            Show(button, window =>
            {
                var frame = button.GetVisualDescendants().OfType<ContentPresenter>().Single(part => part.Name == "PART_ContentPresenter");
                var at = Corner(window, button, button.Bounds.Width / 2, button.Bounds.Height / 2);
                window.MouseMove(at);
                window.MouseDown(at, MouseButton.Left);
                Until(() => frame.RenderTransform is { } shrink && Math.Abs(shrink.Value.M11 - 0.98) < 1e-6);
                Require(button.RenderTransform is null or { Value.IsIdentity: true }, $"A held {button.GetType().Name} shrinks its frame only: {button.RenderTransform}.");
                window.MouseUp(at, MouseButton.Left);
            });
        }
    }

    // A button near the window's right edge, with room on its left for a flipped popup: every kind of button popup slides in to the
    // edge instead, at the page zoom's scale.
    private static void NearTheEdge(double zoom)
    {
        const string Long = "A row long enough to pass the edge";
        static MenuItem Row() => new() { Header = Long };
        var kinds = new (string Name, Func<Control> Make)[]
        {
            ("menu flyout", () => new Button { Content = "Menu", Flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft, Items = { Row() } } }),
            ("flyout", () => new Button { Content = "Card", Flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, Content = new Border { Width = 220, Height = 40 } } }),
            ("context menu", () =>
            {
                var button = new Button { Content = "Menu" };
                var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft, Items = { Row() } };
                button.ContextMenu = menu;
                button.Click += (_, _) => menu.Open(button);
                return button;
            }),
            ("drop-down", () => new ComboBox { ItemsSource = new[] { Long }, PlaceholderText = "Pick" })
        };
        foreach (var (name, make) in kinds)
        {
            var button = make();
            button.Width = 50;
            button.HorizontalAlignment = HorizontalAlignment.Right;
            button.VerticalAlignment = VerticalAlignment.Top;
            button.Margin = new Thickness(0, 20, 30, 0);
            Show(new LayoutTransformControl { Child = new Panel { Children = { button } }, LayoutTransform = new ScaleTransform(zoom, zoom) }, window =>
            {
                Click(window, button, MouseButton.Left);
                OverlayPopupHost? Host() => window.GetVisualDescendants().OfType<OverlayPopupHost>().FirstOrDefault(host => host.Bounds.Width > 0);
                Until(() => Host() is not null);
                Settle();
                var host = Host()!;
                var frame = new Rect(host.TranslatePoint(default, window)!.Value, host.Bounds.Size);
                var under = Corner(window, button, 0, button.Bounds.Height);
                Require(under.X + frame.Width > window.Bounds.Width && Corner(window, button, button.Bounds.Width, 0).X - frame.Width >= 0,
                    $"The {name} at zoom {zoom} passes the edge from its button's left edge and would fit flipped: popup {frame}, button bottom left {under}.");
                Require(Math.Abs(frame.Right - window.Bounds.Width) < 1 && Below(frame.TopLeft, under),
                    $"The {name} at zoom {zoom} slides in to the window's edge below its button: popup {frame}, button bottom left {under}.");
                var content = host.GetVisualDescendants().OfType<Control>().First(part => part is MenuFlyoutPresenter or FlyoutPresenter or ContextMenu or ScrollViewer);
                var scale = content.TransformToVisual(window)!.Value;
                Require(Math.Abs(scale.M11 - zoom) < 1e-6 && Math.Abs(scale.M22 - zoom) < 1e-6, $"The {name} has the page's scale {zoom}, not the pressed button's: {scale.M11}, {scale.M22}.");
            });
        }
    }

    // A right-click menu keeps the default: with no room to the right of the pointer it flips to its left.
    private static void PointerStillFlips()
    {
        var target = new Border
        {
            Width = 50,
            Height = 30,
            Background = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 20, 30, 0),
            ContextMenu = new ContextMenu { Placement = PlacementMode.Pointer, Items = { new MenuItem { Header = "A row long enough to pass the edge" } } }
        };
        Show(target, window =>
        {
            var at = Corner(window, target, target.Bounds.Width / 2, target.Bounds.Height / 2);
            var popup = Open(window, target, MouseButton.Right);
            Require(Near(popup.Right, at.X), $"A right-click menu flips to the left of the pointer: popup {popup}, pointer {at}.");
        });
    }

    private static void Show(Control content, Action<Window> check)
    {
        var window = new Window { Width = 700, Height = 500, Content = content, FontFamily = Ui.InterfaceFont };
        window.Show();
        try { Settle(); check(window); }
        finally { window.Close(); }
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static Point Corner(Window window, Control control, double x, double y) => control.TranslatePoint(new Point(x, y), window)!.Value;

    private static void Click(Window window, Control control, MouseButton mouse)
    {
        var at = Corner(window, control, control.Bounds.Width / 2, control.Bounds.Height / 2);
        window.MouseMove(at);
        window.MouseDown(at, mouse);
        window.MouseUp(at, mouse);
    }

    // Clicks the middle of the button with real input and returns the frame of the popup that opens, in the window.
    private static Rect Open(Window window, Control button, MouseButton mouse)
    {
        Click(window, button, mouse);
        OverlayPopupHost? Host() => window.GetVisualDescendants().OfType<OverlayPopupHost>()
            .FirstOrDefault(host => host.GetVisualDescendants().Any(part => part is MenuFlyoutPresenter or FlyoutPresenter or ContextMenu) && host.Bounds.Width > 0);
        Until(() => Host() is not null);
        Settle();
        var host = Host()!;
        return new Rect(host.TranslatePoint(default, window)!.Value, host.Bounds.Size);
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) < 1.5;

    private static bool Below(Point popup, Point anchor) => popup.Y >= anchor.Y - 1 && popup.Y - anchor.Y < 8;

    private static bool Below(Rect popup, Point anchor) => Below(popup.TopLeft, anchor);

    private static void Settle()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}