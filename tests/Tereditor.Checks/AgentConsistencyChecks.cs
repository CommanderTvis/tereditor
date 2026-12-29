using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Every agent's Capabilities tab is laid out like Claude Code's: its title row, add button, bands and rows are measured beside the real Claude
/// Code surface (Pi, omp and Codex here, an ACP agent in <see cref="AcpChildrenChecks"/>). Pi and omp add through the shared dialog, and Pi's start button carries the shared launch menu with what Pi supports. Each tab of the three panes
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

    /// <summary>The entry <paramref name="entry"/> of the menu that the one button <paramref name="button"/> under <paramref name="root"/> opens.</summary>
    internal static MenuItem Entry(Control root, string button, string entry)
    {
        var opener = Find<Button>(root, candidate => candidate.Name == button).First();
        opener.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var menu = opener.ContextMenu ?? throw new InvalidOperationException("agent consistency: " + button + " opens no menu");
        menu.Close();
        return menu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Name == entry) ??
            throw new InvalidOperationException($"agent consistency: {button} has no {entry}: {string.Join(", ", menu.Items.OfType<MenuItem>().Select(item => item.Name))}");
    }

    /// <summary>Picks that entry, as a click on it does; it must be enabled.</summary>
    internal static void Choose(Control root, string button, string entry)
    {
        var item = Entry(root, button, entry);
        Require(item.IsEnabled, entry + " can be picked");
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    }

    // What a person sees of the layout, measured in a window: the title row, its add button, the first band and the first row under a band.
    private sealed record Look(string Title, string Add, string Band, string Row);

    private static Look Measure(Control root, string agent, bool adds)
    {
        string Text(TextBlock text) => $"{text.FontSize} {text.FontWeight} {text.Foreground}";
        double Left(Visual part) => Math.Round(part.TranslatePoint(default, root)!.Value.X, 1);
        double Right(Visual part) => Math.Round(root.Bounds.Width - part.TranslatePoint(new Point(part.Bounds.Width, 0), root)!.Value.X, 1);
        Border Ruled(Visual part) => part.GetVisualAncestors().OfType<Border>().First(border => border.BorderThickness.Bottom > 0);

        var shown = root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).ToArray();
        var title = shown.SingleOrDefault(text => text.Text == $"WHAT {agent.ToUpperInvariant()} CAN REACH") ??
            throw new InvalidOperationException($"agent consistency: {agent}'s tab has no title: {string.Join(" | ", shown.Select(text => text.Text))}");
        var head = Ruled(title);
        // Another button, such as a refresh, may share the row: only the add button is compared.
        var add = head.GetVisualDescendants().OfType<Button>().Where(button => button.Name?.EndsWith("Add", StringComparison.Ordinal) == true).ToArray();
        Require(add.Length == (adds ? 1 : 0), $"{agent}: {add.Length} add buttons in the title row");
        var band = root.GetVisualDescendants().OfType<Border>().First(border => border.Padding == new Thickness(8, 2) && border.Child is TextBlock && border.IsEffectivelyVisible);
        Require(ReferenceEquals(band.Background, Ui.Header), $"{agent}: the band has the header color");
        var heading = (TextBlock)band.Child!;
        Require(heading.Text == heading.Text!.ToUpperInvariant(), $"{agent}: the band's title is in capitals: {heading.Text}");
        // The row right under the band: its name is its first 13 px line.
        var row = ((Panel)band.GetVisualParent()!).Children[1];
        var name = row.GetVisualDescendants().OfType<TextBlock>().First(text => text.FontSize == 13);
        var rowTop = row.TranslatePoint(default, root)!.Value.Y;
        return new($"{head.Bounds.Height} high, rule {head.BorderThickness.Bottom} {head.BorderBrush}, text {Text(title)} at {Left(title)}",
            add.Length == 0 ? "" : $"{add[0].Bounds.Width}x{add[0].Bounds.Height}, {Math.Round(add[0].TranslatePoint(default, head)!.Value.Y, 1)} down",
            $"{band.Bounds.Height} high, {Left(band)}..{Right(band)}, text {Text(heading)} at {Left(heading)}",
            $"text {Text(name)} at {Left(name)}, {Math.Round(name.TranslatePoint(default, root)!.Value.Y - rowTop, 1)} down, rule {Ruled(name).BorderThickness.Bottom} {Ruled(name).BorderBrush}");
    }

    /// <summary>Compares an agent's Capabilities tab, shown in a window, with Claude Code's own surface at the same width.</summary>
    internal static void LikeClaude(string agent, Control tab, double width, bool adds)
    {
        // A row with a menu is as high as its button, in Claude Code's tab too, so the row beside it has a menu exactly when this one does. Every
        // server has one; a hook has none.
        var band = tab.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains(AgentCapabilities.BandClass));
        var menu = ((Panel)band.GetVisualParent()!).Children[1].GetVisualDescendants().OfType<Button>().Any(button => button.Name?.EndsWith("Menu", StringComparison.Ordinal) == true);
        var claude = new ClaudeCapabilitiesSurface(new ClaudeContextChecks.FakeCapabilityHost(),
            [new ClaudeCapability(menu ? ClaudeCapabilityKind.Mcp : ClaudeCapabilityKind.Hook, "files", new(ClaudeConfigScope.Project, Work + "/.mcp.json"), true)]).View;
        var window = new Window { Width = width, Height = 700, Content = claude };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            (TopLevel.GetTopLevel(tab) as Window)?.UpdateLayout();
            var expected = Measure(claude, "Claude", adds: true);
            var actual = Measure(tab, agent, adds);
            if (!adds) expected = expected with { Add = "" };
            else
            {
                var add = tab.GetVisualDescendants().OfType<Button>().First(button => button.Name?.EndsWith("Add", StringComparison.Ordinal) == true);
                Require(Math.Abs(tab.Bounds.Width - 8 - add.TranslatePoint(new Point(add.Bounds.Width, 0), tab)!.Value.X) < 0.5, $"{agent}: the add button ends at the pane's inset of 8");
            }
            Require(actual == expected, $"{agent}'s Capabilities tab is laid out like Claude Code's:\n  Claude Code: {expected}\n  {agent}: {actual}");
        }
        finally { window.Close(); }
    }

    internal static readonly Dictionary<string, AgentContextChecks.Fixture> Fixtures = [];

    internal static AgentConfigPane Omp()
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

    internal static AgentConfigPane Pi()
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

    internal static Control Codex()
    {
        var fixture = new AgentContextChecks.Fixture();
        fixture.Answers[typeof(CodexConfigSnapshot)] = new CodexConfigSnapshot(Work, Home + "/.codex", [], [],
            [new("files", CodexScope.User, Home + "/.codex/config.toml", "npx files")], [], true, false, false);
        fixture.Answers[typeof(ListedTools)] = Listed;
        fixture.Answers[typeof(CodexAccount)] = new CodexAccount(true, true, [new("primary", "5h limit", 42), new("secondary", "Weekly limit", 80)])
        { Version = "0.99.0", AuthMethod = "chatgpt", Email = "dev@example.com", Plan = "pro", UsageFetchedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O") };
        Fixtures[nameof(Codex)] = fixture;
        return CodexPanel.Create(fixture.Context(), "ws");
    }

    internal static void Run()
    {
        UiChecks.EnsureHeadlessApp();
        Shared();
        Usage();
        ToolsRow();
        Launcher();
        TerminalAgents();
        Render();
        Console.WriteLine("PASS agent consistency: Capabilities laid out like Claude Code's, shared add dialog, one shared tereditor tools row, shared Account words, usage drawn alike by Claude Code, Codex and ACP agents, Pi launch menu, terminal agents built from the shared parts, side-by-side renders");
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
                Require(rows.Count >= 2 && rows.Count(row => row.Name == prefix + "Row") == 2, $"{name}: the rows are the shared AgentCapabilities rows, found {rows.Count}");
                Require(Find<Control>(pane, control => control.Classes.Contains(TereditorToolsRow.RowClass)).Count == 1, $"{name}: the Capabilities tab has the one shared tereditor tools row");
                var inline = Find<TextBlock>(pane, text => ToolNames.Any(tool => text.Text?.Contains(tool, StringComparison.Ordinal) == true)).Select(text => text.Text).ToArray();
                Require(inline.Length == 0, $"{name}: no tereditor tool name is listed in the tab: {string.Join(" | ", inline)}");
                Pump(() => Find<Button>(pane, button => button.Name == TereditorToolsRow.OpenName).Count == 1);
                var open = Find<Button>(pane, button => button.Name == TereditorToolsRow.OpenName);
                Require(open.Count == 1, $"{name}: the shared row has the one tools button");
                Require(Avalonia.Automation.AutomationProperties.GetName(open[0]) == "5 tools…", $"{name}: the button counts the host's list, not the three defaults: {Avalonia.Automation.AutomationProperties.GetName(open[0])}");
                var asked = Fixtures[name == "omp" ? nameof(Omp) : nameof(Pi)].Asked;
                lock (asked) Require(asked.Count(method => method == AgentToolsContract.Tools.Name) == 1, $"{name}: the tab asked the host once for the tools (shown, not built): {string.Join(",", asked)}");
                LikeClaude(name == "omp" ? "omp" : "Pi", pane, 420, adds: true);
                Require(Entry(pane, prefix + "Add", prefix + (name == "omp" ? "Add_plugin" : "Add_package")).Header is string add && add.EndsWith('…'), $"{name}: the add entry opens a dialog, so it ends with an ellipsis");
                Require(rows.Where(row => row.Name == prefix + "Row").All(row => Find<Button>(row, button => button.Name == prefix + "Menu").Count == 0 || Entry(row, prefix + "Menu", prefix + "Remove").Header is string remove && remove.EndsWith('…')),
                    $"{name}: every removal ends with an ellipsis, since it asks first");
                Require(rows.Where(row => row.Name == prefix + "Row").All(row => Find<Border>(row, chip => chip.Name == prefix + "Scope").Single().Tag is "user" or "project"), $"{name}: scope chips carry the plain scope, colored alike");
                pane.ShowTab(AgentPaneTab.Account);
                var versionRow = name == "omp" ? "OmpVersion" : "PiVersion";
                List<TextBlock> Version() => Find<TextBlock>(pane, text => text.GetLogicalAncestors().OfType<Control>().Any(parent => parent.Name == versionRow));
                Pump(() => Version().Count == 2);
                var version = Version()[1].Text;
                Require(version == Account.Version(name == "omp" ? "19.2.1" : "1.7.0", managed: true), $"{name}: the Account version line is the shared one: {version}");
            }
            finally { window.Close(); }
        }
        // Codex's title row also has its refresh button.
        var codex = Codex();
        CodexPanel.ShowTab(codex, AgentPaneTab.Capabilities);
        var codexWindow = new Window { Width = 420, Height = 900, Content = codex };
        codexWindow.Show();
        try
        {
            Pump(() => Find<Control>(codex, control => control.Name == "CodexCapabilityRow").Count == 2);
            LikeClaude("Codex", codex, 420, adds: true);
            // The refresh button stands beside the add button, which keeps the corner.
            var refresh = Find<Button>(codex, button => button.Name == "CodexConfigRefresh").Single();
            var title = Find<Border>(codex, border => border.Classes.Contains(AgentCapabilities.HeaderClass)).Single();
            var at = refresh.TranslatePoint(default, title)!.Value;
            Require(at == new Point(title.Bounds.Width - 56, 4) && refresh.Bounds.Size == new Size(24, 24), $"Codex: refresh sits beside the add button, not at {at} {refresh.Bounds.Size}");
        }
        finally { codexWindow.Close(); }
    }

    // The same numbers in Claude Code's, Codex's and an ACP agent's Account tab look the same to the pixel, with a good reading and with a failed
    // one after it: words, fonts, colors and places, relative to the section's own corner.
    private static void Usage()
    {
        var read = DateTimeOffset.UtcNow.AddMinutes(-5);
        var resets = DateTimeOffset.UtcNow.AddMinutes(90);
        foreach (var error in new[] { null, "It did not answer in time." })
        {
            var claudeHost = new AgentContextChecks.Fixture();
            claudeHost.Answers[typeof(ClaudeAccount)] = new ClaudeAccount(true, [new("s", "Session (5 hr)", 42, ClaudeUsageSeverity.Normal) { ResetsAt = resets.ToString("O") }, new("w", "Weekly (7 day)", 7, ClaudeUsageSeverity.Normal)])
            { ProviderInternal = true, UsageFetchedAt = read.ToString("O"), UsageError = error };
            var claude = new ClaudeAccountSurface(claudeHost.Context()) { Spacing = 16, Margin = new Thickness(8) };
            claude.Read(refresh: false);
            var codexHost = new AgentContextChecks.Fixture();
            codexHost.Answers[typeof(CodexAccount)] = new CodexAccount(true, true, [new("codex:primary", "codex", 42) { WindowDurationMins = 300, ResetsAt = resets.ToUnixTimeSeconds() }, new("codex:secondary", "codex", 7) { WindowDurationMins = 10080 }])
            { AuthMethod = "chatgpt", UsageFetchedAt = read.ToString("O"), UsageError = error };
            var usage = new AcpChildUsage { Windows = [new("Session (5 hr)") { PercentUsed = 41.6, ResetsAt = resets }, new("Weekly (7 day)") { PercentUsed = 7.2 }], FetchedAt = read, Problem = error ?? "" };
            var acp = AcpChildrenChecks.Pane(AcpChildrenChecks.UiContext([], new Dictionary<string, Func<object>>
            {
                [AcpContract.Child.Name] = () => new AcpChildInfo("Google Antigravity", new("q")) { HasUsage = true, Usage = usage },
                [AcpContract.ChildUsage.Name] = () => new AcpChildUsageInfo(usage),
                [AcpContract.SignIn.Name] = () => new AcpSignInInfo(AcpChildrenChecks.Agy.Id, [], "", [])
            }), AcpChildrenChecks.Listed(), AcpChildrenChecks.Agy.Id, AgentPaneTab.Account);

            string? expected = null;
            foreach (var (agent, tab) in new (string, Control)[] { ("Claude Code", claude), ("Codex", CodexAccountSurface.Create(codexHost.Context())), ("Google Antigravity", acp) })
            {
                var window = new Window { Width = 360, Height = 900, Content = tab };
                window.Show();
                try
                {
                    Pump(() => Find<AccountUsage>(tab, section => section.IsEffectivelyVisible).Count == 1);
                    window.UpdateLayout();
                    var section = Find<AccountUsage>(tab, _ => true).Single();
                    // The heading's row is left out: it makes room for a refresh button only inside a pane.
                    var parts = section.Children.Skip(1).SelectMany(child => child.GetVisualDescendants().Prepend(child)).OfType<Control>().Where(part => part.IsEffectivelyVisible && part is TextBlock or Border)
                        .Select(part => part switch
                        {
                            TextBlock text => $"{text.Text?.Replace(agent, "AGENT", StringComparison.Ordinal)} {text.FontSize} {text.FontWeight} {text.Foreground}",
                            _ => $"fill {((Border)part).Background} {((Border)part).CornerRadius}"
                        } + $" at {part.TranslatePoint(default, section)} {part.Bounds.Size}");
                    var look = $"{section.Bounds.Width}\n" + string.Join('\n', parts);
                    Require(look.Contains("42%", StringComparison.Ordinal) && look.Contains("AGENT read this 5m ago.", StringComparison.Ordinal) && look.Contains("out of date", StringComparison.Ordinal) == error is not null, $"{agent}: the usage is drawn: {look}");
                    expected ??= look;
                    Require(look == expected, $"{agent}'s usage looks like Claude Code's:\n{expected}\n--- {agent}\n{look}");
                }
                finally { window.Close(); }
            }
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
        // No agent draws a usage bar of its own.
        foreach (var plugin in new[] { "ClaudeCode", "Codex", "Acp", "Pi", "Omp", "Antigravity", "Freehand" })
        {
            var folder = Path.Combine(sources, "Tereditor.Plugins." + plugin, "UI");
            var own = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories).Where(file => (file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal)) && !file.Contains("/obj/") && !file.Contains("/bin/"))
                .Where(file => File.ReadAllText(file) is var text && (text.Contains("Account.UsageWindow(", StringComparison.Ordinal) || text.Contains("Heading(\"Usage\")", StringComparison.Ordinal))).ToArray();
            Require(own.Length == 0, $"{plugin}: the usage is the shared AccountUsage, not drawn in {string.Join(", ", own)}");
        }
        // ACP's child plugins use ACP's pane and its shared tools row: none builds a pane, a tools row or a tools call of its own.
        foreach (var child in new[] { "Antigravity", "Freehand" })
        {
            var text = string.Join('\n', Directory.EnumerateFiles(Path.Combine(sources, "Tereditor.Plugins." + child), "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains("/obj/") && !file.Contains("/bin/")).Select(File.ReadAllText));
            Require(text.Contains("AcpContract.ChildRegister", StringComparison.Ordinal), $"{child}: it registers with ACP as a child");
            foreach (var own in new[] { "context.AgentPane(", "TereditorToolsRow.Create(", "new TereditorToolsView(", "AgentToolsReader" })
                Require(!text.Contains(own, StringComparison.Ordinal), $"{child}: no {own} of its own; ACP's pane draws it");
        }
        // The row reads the same for every state: header, status word and provenance, then one count button. No tool name is drawn in it.
        var many = new[] { new AgentToolGroup("Workspaces", [new("workspace_create", "Creates a workspace."), new("set_title", "Titles a terminal.")]), new AgentToolGroup("Blueprint", [new("blueprint_check", "Checks a blueprint.")]) };
        foreach (var state in Enum.GetValues<TereditorToolsState>())
        {
            foreach (var groups in new[] { null, many })
            {
                var row = (Border)TereditorToolsRow.Create(state, groups);
                var parts = row.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Name).Where(part => part is not null).ToArray();
                Require(parts.SequenceEqual(["TereditorToolsName", "TereditorToolsStatus", "TereditorToolsProvenance"]), $"{state}: the row's parts are {string.Join(",", parts)}");
                Require(row.Classes.Contains(TereditorToolsRow.RowClass) && row.Name == TereditorToolsRow.ControlName, $"{state}: the row is named and classed");
                Require(!row.GetLogicalDescendants().OfType<TextBlock>().Any(text => ToolNames.Concat(["blueprint_check"]).Any(tool => text.Text?.Contains(tool, StringComparison.Ordinal) == true)), $"{state}: the row lists no tool name inline");
                var button = row.GetLogicalDescendants().OfType<Button>().Single();
                Require(button.Name == TereditorToolsRow.OpenName && Avalonia.Automation.AutomationProperties.GetName(button) == "3 tools…", $"{state}: the button reads \"{Avalonia.Automation.AutomationProperties.GetName(button)}\"");
            }
        }
        // The block is compact: name, status and the count chip share one line, and the note sits right under it. At a normal pane width it is at
        // most 44 px tall (one line, one note line); at a narrow one it may wrap, but the chip stays on the first line and the cap is 72 px.
        foreach (var (width, cap) in new[] { (420.0, 44.0), (280.0, 72.0) })
        {
            var sized = (Border)TereditorToolsRow.Create(TereditorToolsState.Provided, many);
            sized.Measure(new Size(width, double.PositiveInfinity));
            Require(sized.DesiredSize.Height <= cap, $"the tereditor tools row is {sized.DesiredSize.Height:0} px tall at {width:0} px wide; the cap is {cap:0}");
            sized.Arrange(new Rect(sized.DesiredSize));
            var chip = sized.GetLogicalDescendants().OfType<Button>().Single();
            var name = sized.GetLogicalDescendants().OfType<TextBlock>().First(text => text.Name == "TereditorToolsName");
            Require(chip.Bounds.Right <= width + 0.5 && chip.TranslatePoint(default, sized)!.Value.Y < name.Bounds.Bottom + 4, $"the count chip stays on the first line at {width:0} px");
        }
        var popup = TereditorToolsPopup.Content(many);
        var listed = popup.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Name == "TereditorToolToolName").Select(text => text.Text).ToArray();
        Require(listed.SequenceEqual(["workspace_create", "set_title", "blueprint_check"]), "the popup lists the tools by source: " + string.Join(",", listed));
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

            // The host says the list changed: an open tab reads again, and one that was away reads when it comes back.
            void Changed()
            {
                foreach (var handler in fixture.Subscribed.OfType<Action<AgentToolsChanged>>().TakeLast(1).ToArray()) handler(new());
                Pump();
            }
            Changed();
            Pump(() => Asked() == 2);
            Require(Asked() == 2, "an open tab reads again when the list changes");
            window.Content = null;
            Pump();
            Require(Asked() == 2 && provided.Requested, "a tab that is not shown reads nothing");
            window.Content = provided;
            Pump(() => Asked() == 3);
            Require(Asked() == 3, "a tab shown again reads what it may have missed");

            // Enable LSP changes under an open tab: it reads the list again.
            var projection = context.Host();
            Func<PluginHostProjection, bool>? lspRead = null;
            Action<bool, bool>? lspChanged = null;
            var watched = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)watched).Handle = (method, args) =>
            {
                if (method.Name == nameof(IPluginUIContext.WatchHost))
                {
                    lspRead = (Func<PluginHostProjection, bool>)args![0]!;
                    lspChanged = (Action<bool, bool>)args[1]!;
                    lspRead(projection);
                    return Stream.Null;
                }
                return method.Invoke(context, args);
            };
            var open = new TereditorToolsView(watched, () => shown, TereditorToolsState.Provided);
            window.Content = open;
            Pump(() => HasButton(open));
            var read = Asked();
            projection = projection with { AppSettings = projection.AppSettings with { LspEnabled = false } };
            fixture.Answers[typeof(ListedTools)] = new ListedTools([new("Workspaces", [new("workspace_create", "Creates a workspace.")])]);
            lspRead!(projection);
            lspChanged!(false, true);
            Pump(() => HasButton(open) && Label(open) == "1 tool…");
            Require(Asked() == read + 1 && Label(open) == "1 tool…", "turning Enable LSP off reads the open tab's list again");
            // Changed while the tab was away: showing it again reads again.
            window.Content = null;
            projection = projection with { AppSettings = projection.AppSettings with { LspEnabled = true } };
            fixture.Answers[typeof(ListedTools)] = Listed;
            window.Content = open;
            Pump(() => HasButton(open) && Label(open) == "5 tools…");
            Require(Asked() == read + 2 && Label(open) == "5 tools…", "a tab shown again after Enable LSP changed reads again");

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

    // Every agent that runs in a terminal is built from the same parts: the Presentation cards lead its settings (after Model source, where it has
    // one), one launch menu with the shared presets starts it, and the tab's row, badge and prompt target are the shared ones.
    private static void TerminalAgents()
    {
        var presets = AntigravityUI.LaunchPresets(true, []);
        Require(presets.Take(2).SequenceEqual(PiUI.LaunchPresets) && presets is [_, _, { Label: "Permission mode" }], "Antigravity's menu has the presets Pi's has, then Claude Code's Permission mode submenu");
        Require(new PiSettings().Presentation == PiPresentations.Chat && new AntigravitySettings().Presentation == AntigravityPresentations.Chat, "Antigravity opens the presentation Pi opens on a fresh setup");
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Tereditor.slnx"))) root = Path.GetDirectoryName(root);
        string Sources(string plugin, string pattern) => string.Join('\n', Directory.EnumerateFiles(Path.Combine(root!, "src", "Tereditor.Plugins." + plugin), pattern, SearchOption.AllDirectories)
            .Where(file => !file.Contains("/obj/") && !file.Contains("/bin/")).Order(StringComparer.Ordinal).Select(File.ReadAllText));
        foreach (var (plugin, page, cards) in new[] { ("ClaudeCode", "ClaudeCodeSettingsSection.axaml", "ClaudeMode"), ("Pi", "PiSettingsView.axaml", "PiPresentation"), ("Antigravity", "AntigravitySettingsView.axaml", "AntigravityPresentation") })
        {
            Require(Sources(plugin, "*.cs").Contains("new PresentationChoice(", StringComparison.Ordinal), $"{plugin}: Presentation is the shared choice");
            // Claude Code's launch command stands above its cards.
            if (plugin == "ClaudeCode") continue;
            var text = Sources(plugin, page);
            var at = text.IndexOf($"\"{cards}\"", StringComparison.Ordinal);
            Require(at > 0, $"{plugin}: its page has the {cards} cards");
            var before = text[..at];
            Require(!new[] { "<TextBox", "<CheckBox", "<ComboBox", "EffortPicker" }.Any(control => before.Contains(control, StringComparison.Ordinal)), $"{plugin}: no setting but Model source comes before Presentation");
        }
        foreach (var (shared, plugins) in new (string, string[])[]
        {
            ("AgentLaunchComposition.Apply(", ["ClaudeCode", "Codex", "Pi", "Omp", "Antigravity"]),
            ("new AgentWatch(", ["ClaudeCode", "Codex", "Pi", "Omp", "Antigravity"]),
            ("AgentLaunchMenu.Attach(", ["Pi", "Omp", "Antigravity"]),
            ("AgentConfigPane.StartButton(", ["Pi", "Omp", "Antigravity"]),
            ("TerminalFacts.Kinds(", ["ClaudeCode", "Codex", "Omp", "Antigravity"]),
            ("new TerminalPromptTarget(", ["ClaudeCode", "Codex", "Antigravity"]),
            ("new AgentStatusBadge(", ["Codex", "Antigravity"]),
            ("new AgentIdeUI(", ["Omp", "Antigravity"])
        })
            foreach (var plugin in plugins) Require(Sources(plugin, "*.cs").Contains(shared, StringComparison.Ordinal), $"{plugin}: it uses the shared {shared.TrimEnd('(')}");
    }

    private static readonly (AgentPaneTab Tab, string Name)[] Tabs =
        [(AgentPaneTab.Context, "context"), (AgentPaneTab.Settings, "settings"), (AgentPaneTab.Capabilities, "capabilities"), (AgentPaneTab.Account, "account")];

    // Each tab of omp's pane, Pi's and Codex's from left to right, for a person to compare.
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
        var codex = Codex();
        CodexPanel.ShowTab(codex, tab);
        omp.ShowTab(tab);
        pi.ShowTab(tab);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*,16,*"), Background = Ui.Surface };
        Grid.SetColumn(omp, 0);
        Grid.SetColumn(pi, 2);
        Grid.SetColumn(codex, 4);
        grid.Children.Add(omp);
        grid.Children.Add(pi);
        grid.Children.Add(codex);
        var window = new Window { Width = width * 3 + 32, Height = 760, Content = grid, Background = Ui.Surface };
        window.Show();
        try
        {
            Pump(() => (tab != AgentPaneTab.Capabilities || Find<Control>(codex, control => control.Name == "CodexCapabilityRow").Count > 0) && Find<TextBlock>(pi, text => text.Text == "Reading Pi's configuration…").Count == 0 &&
                (tab != AgentPaneTab.Capabilities || Find<Control>(omp, control => control.Classes.Contains(AgentCapabilities.RowClass)).Count > 0));
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Require(frame is not null, "the panes rendered");
            var path = CheckRoot.Artifact("agent-consistency", "omp-pi-codex-" + file);
            frame!.Save(path, PngBitmapEncoderOptions.Default);
            Console.WriteLine("RENDER " + path);
        }
        finally { window.Close(); }
    }
}