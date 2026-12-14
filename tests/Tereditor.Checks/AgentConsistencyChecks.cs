using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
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

    // What the host's one tool call answers for every agent: five tools from three sources, as a workspace with the host's own tools and two plugins.
    private static readonly ListedTools Listed = new([
        new("Workspaces", [new("workspace_create", "Creates a workspace."), new("set_title", "Titles a terminal.")]),
        new("Processes", [new("processes_status", "Lists processes.")]),
        new("Code intelligence", [new("lsp_navigate", "Jumps."), new("lsp_status", "Shows servers.")])]);

    private static readonly Dictionary<string, AgentContextChecks.Fixture> Fixtures = [];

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
        fixture.Answers[typeof(ListedTools)] = Listed;
        Fixtures[nameof(Omp)] = fixture;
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
        fixture.Answers[typeof(ListedTools)] = Listed;
        Fixtures[nameof(Pi)] = fixture;
        return new PiConfigPanel(fixture.Context(), "ws");
    }

    internal static void Run()
    {
        UiChecks.EnsureHeadlessApp();
        Shared();
        ToolsRow();
        Launcher();
        Render();
        Console.WriteLine("PASS agent consistency: shared Capabilities rows and form, one shared tereditor tools row, shared Account words, Pi launch menu, side-by-side renders");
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
                Require(Find<Control>(pane, control => control.Classes.Contains(TereditorToolsRow.RowClass)).Count == 1, $"{name}: the Capabilities tab has the one shared tereditor tools row");
                var inline = Find<TextBlock>(pane, text => ToolNames.Any(tool => text.Text?.Contains(tool, StringComparison.Ordinal) == true)).Select(text => text.Text).ToArray();
                Require(inline.Length == 0, $"{name}: no tereditor tool name is listed in the tab: {string.Join(" | ", inline)}");
                Pump(() => Find<Button>(pane, button => button.Name == TereditorToolsRow.OpenName).Count == 1);
                var open = Find<Button>(pane, button => button.Name == TereditorToolsRow.OpenName);
                Require(open.Count == 1, $"{name}: the shared row has the one tools button");
                Require(Avalonia.Automation.AutomationProperties.GetName(open[0]) == "5 tools…", $"{name}: the button counts the host's list, not the three defaults: {Avalonia.Automation.AutomationProperties.GetName(open[0])}");
                var asked = Fixtures[name == "omp" ? nameof(Omp) : nameof(Pi)].Asked;
                lock (asked) Require(asked.Count(method => method == AgentToolsContract.Tools.Name) == 1, $"{name}: the tab asked the host once for the tools (shown, not built): {string.Join(",", asked)}");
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

    // Names of tools that must never show inline in a tab; they live in the popup only.
    private static readonly string[] ToolNames = [.. TereditorToolsRow.DefaultGroups.SelectMany(group => group.Tools).Select(tool => tool.Name), "workspace_create", "set_title", "processes_status", "visualize"];

    // Every agent page draws tereditor's tools with TereditorToolsRow and no copy of its own. Claude Code, Codex and ACP (with its child plugins)
    // assert the row on their own pages in their checks; this scan fails on any plugin UI source that words the tools or their provenance itself,
    // and on an agent plugin that does not use the shared row.
    private static void ToolsRow()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Tereditor.slnx"))) root = Path.GetDirectoryName(root);
        Require(root is not null, "the solution folder is found");
        var sources = Path.Combine(root!, "src");
        var copies = new List<string>();
        foreach (var plugin in Directory.GetDirectories(sources, "Tereditor.Plugins.*"))
        {
            var name = Path.GetFileName(plugin);
            if (name is "Tereditor.Plugins.Agent.UI") continue;
            foreach (var file in Directory.EnumerateFiles(plugin, "*.*", SearchOption.AllDirectories)
                .Where(file => (file.EndsWith(".cs") || file.EndsWith(".axaml")) && !file.Contains("/obj/") && !file.Contains("/bin/") && Path.GetFileName(file) != "SPEC.md"))
            {
                var text = File.ReadAllText(file);
                if (text.Contains("Provided by tereditor", StringComparison.Ordinal) || text.Contains("lsp_navigate · ", StringComparison.Ordinal) || text.Contains("LSP: lsp_navigate", StringComparison.Ordinal))
                    copies.Add(Path.GetRelativePath(root!, file));
            }
        }
        Require(copies.Count == 0, "no agent page words tereditor's tools itself: " + string.Join(", ", copies));
        foreach (var plugin in new[] { "ClaudeCode", "Codex", "Pi", "Omp", "Acp" })
        {
            var folder = Path.Combine(sources, "Tereditor.Plugins." + plugin, "UI");
            var uiSources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            Require(uiSources.Any(text => text.Contains("TereditorToolsRow.Create(", StringComparison.Ordinal) || text.Contains("new TereditorToolsView(", StringComparison.Ordinal)),
                $"{plugin}: the Capabilities page uses the shared tereditor tools row");
            // One shared host call: no agent reads the list with a call of its own. ACP reads it itself only to add its recorded support.
            var host = string.Join('\n', Directory.EnumerateFiles(Path.Combine(sources, "Tereditor.Plugins." + plugin, "Host"), "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
            Require(host.Contains("AgentToolsReader.Serve(context)", StringComparison.Ordinal) || plugin == "Acp" && host.Contains("AgentToolsContract.Tools", StringComparison.Ordinal), $"{plugin}: its host serves the shared tools call");
            if (plugin != "Acp") Require(uiSources.All(text => !text.Contains("TereditorToolsRow.Create(TereditorToolsState.Provided", StringComparison.Ordinal)), $"{plugin}: no Provided row built without the shared list");
        }
        // ACP's child plugins (Children.SPEC.md) use ACP's pane and its shared tools row: none builds a pane, a tools row or a tools call of its own.
        foreach (var child in new[] { "Antigravity", "Freehand" })
        {
            var text = string.Join('\n', Directory.EnumerateFiles(Path.Combine(sources, "Tereditor.Plugins." + child), "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains("/obj/") && !file.Contains("/bin/")).Select(File.ReadAllText));
            Require(text.Contains("AcpContract.ChildRegister", StringComparison.Ordinal), $"{child}: it registers with ACP as a child");
            foreach (var own in new[] { "context.AgentPane(", "TereditorToolsRow.Create(", "new TereditorToolsView(", "AgentToolsReader" })
                Require(!text.Contains(own, StringComparison.Ordinal), $"{child}: no {own} of its own; ACP's pane draws it");
        }
        // The row reads the same for every state: header, status word and provenance, then one count button. No tool name is drawn in it.
        var many = new[] { new AgentToolGroup("Workspaces", [new("workspace_create", "Creates a workspace."), new("set_title", "Titles a terminal.")]), new AgentToolGroup("Spec", [new("spec_search", "Searches the specs.")]) };
        foreach (var state in Enum.GetValues<TereditorToolsState>())
        {
            foreach (var groups in new[] { null, many })
            {
                var row = (Border)TereditorToolsRow.Create(state, groups);
                var parts = row.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Name).Where(part => part is not null).ToArray();
                Require(parts.SequenceEqual(["TereditorToolsName", "TereditorToolsStatus", "TereditorToolsProvenance"]), $"{state}: the row's parts are {string.Join(",", parts)}");
                Require(row.Classes.Contains(TereditorToolsRow.RowClass) && row.Name == TereditorToolsRow.ControlName, $"{state}: the row is named and classed");
                Require(!row.GetLogicalDescendants().OfType<TextBlock>().Any(text => ToolNames.Concat(["spec_search"]).Any(tool => text.Text?.Contains(tool, StringComparison.Ordinal) == true)), $"{state}: the row lists no tool name inline");
                var button = row.GetLogicalDescendants().OfType<Button>().Single();
                Require(button.Name == TereditorToolsRow.OpenName && Avalonia.Automation.AutomationProperties.GetName(button) == "3 tools…", $"{state}: the button reads \"{Avalonia.Automation.AutomationProperties.GetName(button)}\"");
            }
        }
        var popup = TereditorToolsPopup.Content(many);
        var listed = popup.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Name == "TereditorToolToolName").Select(text => text.Text).ToArray();
        Require(listed.SequenceEqual(["workspace_create", "set_title", "spec_search"]), "the popup lists the tools by source: " + string.Join(",", listed));
        Require(TereditorToolsRow.Create(TereditorToolsState.Off, []).GetLogicalDescendants().OfType<Button>().Count() == 0, "an empty tool list shows no button");
        ToolsView();
    }

    // The shared view that every agent but ACP builds: nothing is asked while it is built or for an agent that does not get the tools; the list is
    // asked once when it is first shown; an answer for a workspace that is no longer shown is dropped.
    private static void ToolsView()
    {
        string? shown = "w1";
        var fixture = new AgentContextChecks.Fixture();
        fixture.Answers[typeof(ListedTools)] = Listed;
        var context = fixture.Context();
        int Asked() { lock (fixture.Asked) return fixture.Asked.Count(method => method == AgentToolsContract.Tools.Name); }
        string Label(Control view) => Avalonia.Automation.AutomationProperties.GetName(Find<Button>(view, button => button.Name == TereditorToolsRow.OpenName).Single())!;
        bool HasButton(Control view) => Find<Button>(view, button => button.Name == TereditorToolsRow.OpenName).Count == 1;

        var provided = new TereditorToolsView(context, () => shown, TereditorToolsState.Provided, agentName: "Claude Code");
        Pump();
        Require(Asked() == 0 && !provided.Requested && !HasButton(provided), "building the view asks nothing");
        var window = new Window { Width = 420, Height = 300, Content = provided };
        window.Show();
        try
        {
            Pump(() => HasButton(provided));
            Require(Asked() == 1 && Label(provided) == "5 tools…" && provided.Requested, "showing it asks once and counts the host's tools: " + (HasButton(provided) ? Label(provided) : "no button"));
            Require(Find<TextBlock>(provided, text => text.Name == "TereditorToolsStatus").Single().Text == "Provided", "an agent that gets the tools says Provided");

            // Another workspace is shown before the answer lands: the answer is dropped, and the next showing reads for the new workspace.
            // The workspace changes the moment the request is made, so the answer always lands for a workspace that is no longer shown.
            var askedBefore = Asked();
            var stale = new TereditorToolsView(context, () => Asked() > askedBefore ? "w2" : "w1", TereditorToolsState.Provided);
            window.Content = stale;
            Pump();
            Require(Asked() == askedBefore + 1 && !HasButton(stale), "an answer for a workspace that is no longer shown is dropped");
            window.Content = null;
            window.Content = stale;
            Pump(() => HasButton(stale));
            Require(HasButton(stale) && Label(stale) == "5 tools…", "showing it for the new workspace reads again");

            // An agent that does not get the tools lists none and asks nothing.
            var before = Asked();
            foreach (var state in new[] { TereditorToolsState.Off, TereditorToolsState.Unavailable })
            {
                var none = new TereditorToolsView(context, () => shown, state, "Not for this agent.");
                window.Content = none;
                Pump();
                Require(Asked() == before && !HasButton(none), $"{state}: no list and no request");
            }

            // A host that cannot list says why, with no button, and tries again when the tab is shown again.
            fixture.Answers[typeof(ListedTools)] = new ListedTools([], "The tools could not be read from tereditor's server.");
            var failing = new TereditorToolsView(context, () => shown, TereditorToolsState.Provided);
            window.Content = failing;
            Pump(() => Find<TextBlock>(failing, text => text.Name == "TereditorToolsProvenance").Single().Text!.StartsWith("The tools could not", StringComparison.Ordinal));
            Require(!HasButton(failing) && !failing.Requested, "a failed read shows its sentence, no button, and may be asked again");
        }
        finally { window.Close(); }
    }

    // Pi's start button: a click starts, the right-click menu continues and resumes with Pi's own flags; a chat has the same two.
    private static void Launcher()
    {
        Require(PiUI.LaunchPresets.SequenceEqual([AgentLaunchMenu.Continue, AgentLaunchMenu.Resume]) && AgentLaunchMenu.Resume.Label == "Resume a session\u2026",
            "Pi's menu is the shared Continue and Resume presets in a terminal and in a chat, the picker's label ending in an ellipsis");
        AgentLaunchPreset? started = null;
        var starts = 0;
        var button = AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi (early support)", new Border());
        var menu = AgentLaunchMenu.Attach(button, "PiLaunchMenu", "Start Pi", () => PiUI.LaunchPresets, preset => { started = preset; starts++; }, touch: false);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Require(items.Select(item => item.Name).SequenceEqual(["PiLaunchMenu_continue", "PiLaunchMenu_resume"]) && items.All(item => item.Icon is not null),
            "the menu lists Continue and Resume with their icons");
        Require(ToolTip.GetTip(button) as string == "Start Pi (early support) (right-click for options)", "the tooltip points to the menu");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(starts == 1 && started is null, "a click starts a new session");
        items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(started == AgentLaunchMenu.Resume, "Resume starts with the resume preset");
        var touch = AgentLaunchMenu.Attach(AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi", new Border()), "PiLaunchMenu", "Start Pi", () => PiUI.LaunchPresets, _ => { }, touch: true);
        Require(touch.Items.OfType<MenuItem>().First().Name == "PiLaunchMenu_default", "on a touch screen the plain start comes first");

        var continued = PiLaunch.Line("pi", new() { Continue = true, SessionId = "abc", InitialPrompt = "hi" });
        Require(continued == "pi -c", $"continue uses Pi's -c, with no --session-id and no prompt: {continued}");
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