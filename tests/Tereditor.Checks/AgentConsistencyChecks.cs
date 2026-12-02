using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Pi and omp keep one pane: both Capabilities tabs draw their rows and add form with the shared Agent.UI parts, both Account tabs use the
/// shared version and missing-state words, and Pi's start button carries the shared launch menu with what Pi supports. Each tab of the two panes
/// is rendered side by side, light and dark, wide and narrow, under the checks' artifacts (<c>agent-consistency/</c>).
/// </summary>
internal static class AgentConsistencyChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent consistency: " + message);
    }

    private const string Work = "/work/app";
    private const string Home = "/home/dev";

    private static void Pump(Func<bool>? ready = null)
    {
        for (var pass = 0; pass < 300 && !(ready?.Invoke() ?? false); pass++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Dispatcher.UIThread.RunJobs();
    }

    private static List<T> Find<T>(Control root, Func<T, bool> where) where T : Control => [.. root.GetLogicalDescendants().OfType<T>().Where(where)];

    private static AgentConfigPane Omp()
    {
        var fixture = new AgentContextChecks.Fixture();
        fixture.Answers[typeof(OmpStatus)] = new OmpStatus(true, "omp") { Version = "19.2.1", Source = OmpSources.Managed, Usable = true };
        fixture.Answers[typeof(OmpContextSnapshot)] = new OmpContextSnapshot(Work, Home + "/.omp",
            [new("AGENTS.md", Work + "/AGENTS.md", OmpContextScope.Project, "native", 4200, 0), new("AGENTS.md", Home + "/.omp/AGENTS.md", OmpContextScope.User, "native", 900, 0)], []);
        fixture.Answers[typeof(OmpExtensionsSnapshot)] = new OmpExtensionsSnapshot("tereditor", Home + "/.omp/profiles/tereditor/plugins",
            Home + "/.omp/profiles/tereditor/agent/extensions", Work + "/.omp/extensions",
            [
                new("reviewer", OmpExtensionKinds.Plugin, "user", "reviewer", Home + "/.omp/profiles/tereditor/plugins/node_modules/reviewer") { Version = "1.2.0", Description = "Reviews each change.", CanToggle = true, CanRemove = true },
                new(Home + "/.omp/profiles/tereditor/agent/extensions/hello.ts", OmpExtensionKinds.File, "user", "hello.ts", Home + "/.omp/profiles/tereditor/agent/extensions/hello.ts") { CanRemove = true }
            ]);
        return new OmpPanel(fixture.Context(), "ws");
    }

    private static AgentConfigPane Pi()
    {
        var fixture = new AgentContextChecks.Fixture();
        fixture.Answers[typeof(PiStatus)] = new PiStatus(true, "managed") { Version = "1.7.0", Source = PiSources.Managed };
        fixture.Answers[typeof(PiConfigSnapshot)] = new PiConfigSnapshot(Work, Home + "/.pi/agent", "trusted", Home + "/.pi/agent/trust.json",
            [
                new PiConfigItem(PiConfigKinds.Context, PiScopes.Project, "AGENTS.md", Work + "/AGENTS.md", true, ""),
                new PiConfigItem(PiConfigKinds.Context, PiScopes.User, "AGENTS.md", Home + "/.pi/agent/AGENTS.md", true, ""),
                new PiConfigItem(PiConfigKinds.Package, PiScopes.User, "npm:@user/pi-tools", Home + "/.pi/agent/settings.json", true, ""),
                new PiConfigItem(PiConfigKinds.Package, PiScopes.Project, "git:github.com/team/pi-pack", Work + "/.pi/settings.json", true, "")
            ],
            [new PiConfigSetting("theme", PiScopes.User, "\"dark\"", true)], [new PiConfigCommand("skill:review", "skill", "Review the diff")], true)
        { Provider = "Pi's own provider (built in)" };
        return new PiConfigPanel(fixture.Context(), "ws");
    }

    internal static void Run()
    {
        UiChecks.EnsureHeadlessApp();
        Shared();
        Launcher();
        Render();
        Console.WriteLine("PASS agent consistency: shared Capabilities rows and form, shared Account words, Pi launch menu, side-by-side renders");
    }

    // Both Capabilities tabs are built from the same parts, and so are both Account version lines.
    private static void Shared()
    {
        foreach (var (name, build, prefix) in new (string, Func<AgentConfigPane>, string)[] { ("omp", Omp, "OmpExtension"), ("pi", Pi, "PiPackage") })
        {
            var pane = build();
            pane.ShowTab(AgentPaneTab.Capabilities);
            var window = new Window { Width = 420, Height = 900, Content = pane };
            window.Show();
            try
            {
                Pump(() => Find<Control>(pane, control => control.Classes.Contains(AgentCapabilities.RowClass)).Count >= 2);
                var rows = Find<Control>(pane, control => control.Classes.Contains(AgentCapabilities.RowClass));
                Require(rows.Count >= 2 && rows.All(row => row.Name == prefix + "Row"), $"{name}: the rows are the shared AgentCapabilities rows, found {rows.Count}");
                var forms = Find<AgentInstallForm>(pane, _ => true);
                Require(forms.Count == 1 && forms[0].Name == prefix + "Form", $"{name}: one shared add form");
                Require(Find<Button>(forms[0], button => button.Name == prefix + "Install").Single().Content as string == "Install…", $"{name}: Install… asks first");
                Require(rows.All(row => Find<Button>(row, button => button.Name == prefix + "Remove").All(button => Avalonia.Automation.AutomationProperties.GetName(button)!.EndsWith('…'))),
                    $"{name}: every removal ends with an ellipsis, since it asks first");
                Require(rows.All(row => Find<Border>(row, chip => chip.Name == prefix + "Scope").Single().Tag is "user" or "project"), $"{name}: scope chips carry the plain scope, colored alike");
                pane.ShowTab(AgentPaneTab.Account);
                Pump(() => Find<TextBlock>(pane, text => text.Text?.StartsWith('v') == true).Count > 0);
                var version = Find<TextBlock>(pane, text => text.Text?.StartsWith('v') == true && text.IsEffectivelyVisible).Single().Text;
                Require(version == Account.Version(name == "omp" ? "19.2.1" : "1.7.0", managed: true), $"{name}: the Account version line is the shared one: {version}");
            }
            finally { window.Close(); }
        }
    }

    // Pi's start button: a click starts, the right-click menu continues and resumes with Pi's own flags; a chat has only Continue.
    private static void Launcher()
    {
        Require(PiUI.LaunchPresets(true).SequenceEqual([AgentLaunchMenu.Continue, AgentLaunchMenu.Resume]) && PiUI.LaunchPresets(false).SequenceEqual([AgentLaunchMenu.Continue]),
            "Pi's menu is the shared Continue and Resume presets in a terminal, and Continue alone in a chat");
        AgentLaunchPreset? started = null;
        var starts = 0;
        var button = AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi (early support)", new Border());
        var menu = AgentLaunchMenu.Attach(button, "PiLaunchMenu", "Start Pi", () => PiUI.LaunchPresets(true), preset => { started = preset; starts++; }, touch: false);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Require(items.Select(item => item.Name).SequenceEqual(["PiLaunchMenu_continue", "PiLaunchMenu_resume"]) && items.All(item => item.Icon is not null),
            "the menu lists Continue and Resume with their icons");
        Require(ToolTip.GetTip(button) as string == "Start Pi (early support) (right-click for options)", "the tooltip points to the menu");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(starts == 1 && started is null, "a click starts a new session");
        items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(started == AgentLaunchMenu.Resume, "Resume starts with the resume preset");
        var touch = AgentLaunchMenu.Attach(AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi", new Border()), "PiLaunchMenu", "Start Pi", () => PiUI.LaunchPresets(true), _ => { }, touch: true);
        Require(touch.Items.OfType<MenuItem>().First().Name == "PiLaunchMenu_default", "on a touch screen the plain start comes first");

        var continued = PiLaunch.Line("pi", new() { Continue = true, SessionId = "abc", InitialPrompt = "hi" });
        var picked = PiLaunch.Line("pi", new() { Pick = true, Model = "opus" });
        Require(continued == "pi -c" && picked == "pi -r --model opus", $"continue and resume use Pi's -c and -r, with no --session-id and no prompt: {continued} | {picked}");
    }

    private static readonly (AgentPaneTab Tab, string Name)[] Tabs =
        [(AgentPaneTab.Context, "context"), (AgentPaneTab.Settings, "settings"), (AgentPaneTab.Capabilities, "capabilities"), (AgentPaneTab.Account, "account")];

    // Each tab of omp's pane (left) and Pi's (right), for a person to compare.
    private static void Render()
    {
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var (width, size) in new[] { (420.0, "wide"), (280.0, "narrow") })
                    foreach (var (tab, name) in Tabs)
                        Beside(tab, $"{name}-{theme}-{size}.png", width);
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }

    private static void Beside(AgentPaneTab tab, string file, double width)
    {
        var omp = Omp();
        var pi = Pi();
        omp.ShowTab(tab);
        pi.ShowTab(tab);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*"), Background = Ui.Surface };
        Grid.SetColumn(omp, 0);
        Grid.SetColumn(pi, 2);
        grid.Children.Add(omp);
        grid.Children.Add(pi);
        var window = new Window { Width = width * 2 + 16, Height = 760, Content = grid, Background = Ui.Surface };
        window.Show();
        try
        {
            Pump(() => Find<TextBlock>(pi, text => text.Text == "Reading Pi's configuration…").Count == 0 &&
                (tab != AgentPaneTab.Capabilities || Find<Control>(omp, control => control.Classes.Contains(AgentCapabilities.RowClass)).Count > 0));
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Require(frame is not null, "the panes rendered");
            var path = CheckRoot.Artifact("agent-consistency", "omp-beside-pi-" + file);
            frame!.Save(path, PngBitmapEncoderOptions.Default);
            Console.WriteLine("RENDER " + path);
        }
        finally { window.Close(); }
    }
}