using System.Reflection;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// A plugin with several agents in the Agent pane (ACP): each agent is its own chip beside the others, appearing, renamed and removed at
/// runtime; no chip twice; a focused chat selects its agent's chip; the chips wrap in a narrow pane; the way to add an agent; and the real
/// ACP registration, whose chips and tabs ask the host for nothing but the tool list and the user's MCP servers on Capabilities and the sign-in check on Account.
/// </summary>
internal static class AgentPaneAgentsChecks
{
    internal static void Run()
    {
        Runtime();
        WithoutAcp();
        Narrow();
        Acp();
        if (Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1") Capture();
    }

    private static string[] Chips(Control pane) =>
        [.. pane.GetLogicalDescendants().OfType<ToggleButton>().Where(control => control.Name?.StartsWith("AgentChip_", StringComparison.Ordinal) == true).Select(control => control.Name!["AgentChip_".Length..])];

    private static string? Checked(Control pane) =>
        pane.GetLogicalDescendants().OfType<ToggleButton>().Where(control => control.Name?.StartsWith("AgentChip_", StringComparison.Ordinal) == true && control.IsChecked == true)
            .Select(control => control.Name!["AgentChip_".Length..]).SingleOrDefault();

    private static T? Named<T>(Control pane, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs();
        return pane.GetLogicalDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
    }

    private static void Press(Control pane, string name)
    {
        var button = Named<Button>(pane, name) ?? throw new InvalidOperationException("No " + name + " in the pane.");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static string Label(ToggleButton chip) => chip.GetLogicalDescendants().OfType<TextBlock>().Single().Text ?? "";

    /// <summary>Agents that appear, are renamed and disappear while the pane is open; content made only for a chip that is shown, once.</summary>
    private static void Runtime()
    {
        var registry = new PluginRegistry();
        var list = new List<AgentPaneAgent>();
        var made = new List<string>();
        var focused = new List<string>();
        var known = new Dictionary<string, string>();
        var opened = new List<string>();
        registry.SetActive("acp", true);
        registry.AddAgentPane("acp", new("acp", "ACP", "robot", _ => new TextBlock { Name = "AcpBody" })
        {
            Agents = _ => [.. list],
            AddLabel = "Add an ACP agent",
            Owns = tab => tab is PluginDocumentTabRef { Scheme: "acp-chat" },
            AgentOf = tab => tab is PluginDocumentTabRef chat ? known.GetValueOrDefault(chat.Id) : null,
            SelectAgent = (content, agent) => { made.Add(agent); content.Tag = agent; },
            Focus = (content, tab) => focused.Add(content.Tag + ":" + ((PluginDocumentTabRef)tab!).Id)
        });
        (string Key, TabRef Tab)? focus = null;
        var preferred = "";
        var pane = new AgentPane(registry, () => "/w", () => focus, (_, create) => new ContentControl { Content = create() }, () => preferred, opened.Add);
        var window = new Window { Content = pane, Width = 400, Height = 600 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Require(Chips(pane).Length == 0 && Named<Control>(pane, "AgentNone") is not null && Named<Button>(pane, "AgentNoneAdd_acp") is not null && !Named<Control>(pane, "AgentChips")!.IsVisible,
                "With the ACP plugin on and no agent, the pane shows no chip, says no agent is set up and offers to add one.");
            Require(!pane.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("Turn one on in Settings, Plugins", StringComparison.Ordinal) == true),
                "The pane does not claim no agent plugin is on while ACP is.");
            Press(pane, "AgentNoneAdd_acp");
            Require(opened.SequenceEqual(["plugin:acp:acp"]), "Adding an agent opens Settings › ACP: " + string.Join(",", opened));

            registry.SetActive("claude-code", true);
            registry.AddAgentPane("claude-code", new("claude", "Claude Code", "robot", _ => new TextBlock()));
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude"]) && Named<Button>(pane, "AgentAdd_acp") is null && LastGear(pane), "Beside another agent, the chip row ends with the gear and has no add button.");
            Press(pane, "AgentPlugins");
            Require(opened.Count == 2 && opened[1] == UiPages.PluginGroup(PluginCategories.Agents), "The gear in the chip row opens Settings › Plugins at the Agents group: " + string.Join(",", opened));

            list.AddRange([new("junie", "Junie"), new("copilot", "GitHub Copilot")]);
            registry.Invalidate("acp");
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude", "acp_junie", "acp_copilot"]), "Agents added at runtime each get a chip beside Claude Code: " + string.Join(",", Chips(pane)));
            Require(made.Count == 0, "A chip appearing makes no content: nothing starts for an agent that is not shown.");

            list.Insert(1, new("junie", "Junie again"));
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude", "acp_junie", "acp_copilot"]), "An agent listed twice has one chip.");
            list.RemoveAt(1);

            Click(pane, "AgentChip_acp_junie");
            Require(Checked(pane) == "acp_junie" && made.SequenceEqual(["junie"]), "Clicking an agent's chip shows content made for that agent.");
            list[0] = new("junie", "Junie Pro");
            registry.Invalidate("acp");
            pane.Sync();
            var junie = Named<ToggleButton>(pane, "AgentChip_acp_junie")!;
            Require(Label(junie) == "Junie Pro" && junie.IsChecked == true && made.Count == 1, "A rename changes the chip's name and keeps it selected and its content.");
            Require(Chips(pane).Distinct().Count() == Chips(pane).Length, "No chip is shown twice after a rename.");

            list.RemoveAt(0);
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude", "acp_copilot"]) && Checked(pane) == "claude", "Removing the shown agent removes its chip; the first chip shows.");
            list.Insert(0, new("junie", "Junie Pro"));
            pane.Sync();
            Require(Checked(pane) == "acp_junie" && made.SequenceEqual(["junie", "junie"]), "The remembered chip shows again when its agent comes back, with new content.");

            Click(pane, "AgentChip_claude");
            // A restored chat whose agent is not known yet: no chip moves until the plugin learns it, then the same focused tab selects it.
            focus = ("w|chat-1", new PluginDocumentTabRef("/w", "acp-chat", "chat-1"));
            pane.Sync();
            Require(Checked(pane) == "claude", "A chat whose agent is unknown moves no chip.");
            known["chat-1"] = "copilot";
            registry.Invalidate("acp");
            pane.Sync();
            Require(Checked(pane) == "acp_copilot" && focused.SequenceEqual(["copilot:chat-1"]), "Once its agent is known, the focused chat selects that agent's chip and tells only its content: " + string.Join(",", focused));
            known["chat-2"] = "junie";
            focus = ("w|chat-2", new PluginDocumentTabRef("/w", "acp-chat", "chat-2"));
            pane.Sync();
            Require(Checked(pane) == "acp_junie" && focused.SequenceEqual(["copilot:chat-1", "junie:chat-2"]), "Another agent's chat selects its own chip; the other agent's content is not told: " + string.Join(",", focused));
            known["chat-3"] = "gone";
            focus = ("w|chat-3", new PluginDocumentTabRef("/w", "acp-chat", "chat-3"));
            pane.Sync();
            Require(Checked(pane) == "acp_junie", "A chat of an agent that has no chip moves nothing.");

            preferred = "acp";
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["acp_junie", "acp_copilot", "claude"]), "With ACP as the default agent, its agents' chips come first: " + string.Join(",", Chips(pane)));
            preferred = "";

            registry.RemovePlugin("acp");
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude"]) && Named<Button>(pane, "AgentAdd_acp") is null && LastGear(pane), "Turning the plugin off removes every one of its chips; the gear stays at the end of the row.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS agent pane agents: chips appear, rename and disappear at runtime, no duplicates, lazy content, focus selects the agent's chip, add opens settings");
    }

    // The gear is the one button at the end of the chip row, and it is the only button there.
    private static bool LastGear(Control pane)
    {
        var row = Named<WrapPanel>(pane, "AgentChips")!;
        // A chip is a ToggleButton, which is a Button too: only the plain buttons of the row count here.
        var plain = row.Children.Where(child => child is Button and not ToggleButton).ToArray();
        return plain.Length == 1 && ReferenceEquals(row.Children[^1], plain[0]) && plain[0] is Button gear && gear.Name == "AgentPlugins"
            && gear.Width == 24 && gear.Height == 24 && AutomationProperties.GetName(gear) == "Open Plugins settings"
            && ToolTip.GetTip(gear) as string == "Open Plugins settings";
    }

    // With no agent plugin on, the chip row still ends with the gear, and the gear opens Settings › Plugins.
    private static void WithoutAcp()
    {
        var registry = new PluginRegistry();
        var opened = new List<string>();
        registry.SetActive("claude-code", true);
        registry.AddAgentPane("claude-code", new("claude", "Claude Code", "robot", _ => new TextBlock()));
        var pane = new AgentPane(registry, () => "/w", () => null, (_, create) => new ContentControl { Content = create() }, null, opened.Add);
        var window = new Window { Content = pane, Width = 400, Height = 300 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Require(Chips(pane).SequenceEqual(["claude"]) && Named<Button>(pane, "AgentAdd_acp") is null && LastGear(pane), "With the ACP plugin off the chip row still ends with the gear.");
            Press(pane, "AgentPlugins");
            Require(opened.SequenceEqual([UiPages.PluginGroup(PluginCategories.Agents)]), "With the ACP plugin off the gear opens Settings › Plugins at the Agents group: " + string.Join(",", opened));
            registry.RemovePlugin("claude-code");
            pane.Sync();
            Require(Chips(pane).Length == 0 && Named<Button>(pane, "AgentPlugins") is null, "With no chip there is no gear.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS agent pane gear: one gear last in the chip row opens Settings › Plugins at the Agents group, with ACP on or off");
    }

    private static void Click(Control pane, string name)
    {
        var button = pane.GetLogicalDescendants().OfType<ToggleButton>().Single(control => control.Name == name);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static PluginRegistry Many(out List<AgentPaneAgent> acp)
    {
        var registry = new PluginRegistry();
        foreach (var (plugin, id, label) in new[] { ("claude-code", "claude", "Claude Code"), ("pi", "pi", "Pi"), ("omp", "omp", "omp") })
        {
            registry.SetActive(plugin, true);
            registry.AddAgentPane(plugin, new(id, label, "robot", _ => new TextBlock { Text = label + " content", Margin = new Thickness(8) }));
        }
        var agents = acp = [new("junie", "Junie"), new("copilot", "GitHub Copilot"), new("custom", "My own agent with a very long name for a narrow pane")];
        registry.SetActive("acp", true);
        registry.AddAgentPane("acp", new("acp", "ACP", "robot", _ => new TextBlock()) { Agents = _ => [.. agents], AddLabel = "Add an ACP agent" });
        return registry;
    }

    /// <summary>In a narrow pane the chips wrap onto several rows, none runs past the edge, and a long name is cut, not clipped.</summary>
    private static void Narrow()
    {
        var registry = Many(out _);
        var pane = new AgentPane(registry, () => "/w", () => null, (_, create) => new ContentControl { Content = create() });
        foreach (var width in new double[] { 180, 260 })
        {
            var window = new Window { Content = pane, Width = width, Height = 400 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var row = Named<WrapPanel>(pane, "AgentChips")!;
                var chips = row.Children.OfType<ToggleButton>().ToArray();
                var tops = chips.Select(chip => chip.TranslatePoint(default, pane)!.Value.Y).Distinct().Count();
                Require(chips.Length == 6, "Every agent has a chip: " + chips.Length);
                Require(tops > 1, $"At {width}px the chips wrap onto several rows ({tops}).");
                foreach (Control chip in row.Children)
                {
                    var left = chip.TranslatePoint(default, pane)!.Value.X;
                    Require(left >= 0 && left + chip.Bounds.Width <= width + 0.5, $"At {width}px {chip.Name} stays inside the pane ({left}+{chip.Bounds.Width}).");
                }
                var longChip = chips.Single(chip => chip.Name == "AgentChip_acp_custom");
                var text = longChip.GetLogicalDescendants().OfType<TextBlock>().Single();
                Require(text.TextTrimming == Avalonia.Media.TextTrimming.CharacterEllipsis && ToolTip.GetTip(longChip) as string == text.Text, "A long name is cut with an ellipsis and whole in the tooltip.");
            }
            finally { window.Content = null; window.Close(); }
        }
        Console.WriteLine("PASS agent pane narrow: the chips wrap inside the pane, a long name is cut");
    }

    /// <summary>A plugin context that answers from memory and records each host request by method name.</summary>
    private static IPluginUIContext Context(Func<AcpSettings> settings, List<string> requests, List<string> opened)
    {
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.Settings): return settings();
                case nameof(IPluginUIContext.OpenSettings): lock (opened) opened.Add((string)args![0]!); return null;
                case nameof(IPluginUIContext.RequestAsync): lock (requests) requests.Add(((Tereditor.Plugins.Api.PluginMethodSpec)args![0]!).Name); break;
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        return context;
    }

    // A plain test drawing, not any agent's mark.
    private const string AgentIcon = """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><circle cx="8" cy="8" r="6" fill="currentColor"/><rect x="5" y="5" width="6" height="6" fill="#4a90d9"/></svg>""";

    private static AcpAgentEntry Entry(string id, string name, bool enabled = true) => new(id, name, "/opt/" + id) { Enabled = enabled };

    /// <summary>The ACP plugin's own registration: its agents as chips, the default first, their tabs, and nothing sent to the host by a chip.</summary>
    private static void Acp()
    {
        var requests = new List<string>();
        var opened = new List<string>();
        var settings = new AcpSettings();
        var context = Context(() => settings, requests, opened);
        var agents = new AcpAgents { DefaultId = "copilot" };
        var icons = new AcpTabIcons();
        var registry = new PluginRegistry();
        registry.SetActive("claude-code", true);
        registry.AddAgentPane("claude-code", new("claude", "Claude Code", "robot", _ => new TextBlock()));
        registry.SetActive("acp", true);
        registry.AddAgentPane("acp", AcpUI.PaneRegistration(context, agents, icons));
        (string Key, TabRef Tab)? focus = null;
        var pane = new AgentPane(registry, () => "/w", () => focus, (_, create) => new ContentControl { Content = create() }, null, page => context.OpenSettings(page));
        var window = new Window { Content = pane, Width = 320, Height = 600 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Require(Chips(pane).SequenceEqual(["claude"]) && Named<Button>(pane, "AgentAdd_acp") is null && LastGear(pane), "Before the list is read, ACP shows no chip; the gear still ends the chip row.");
            agents.Take(context, new AcpAgentList([Entry("junie", "Junie"), Entry("copilot", "GitHub Copilot"), Entry("off", "Turned off", enabled: false)]));
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude", "acp_copilot", "acp_junie"]), "Each enabled ACP agent is a chip, the ACP default first: " + string.Join(",", Chips(pane)));
            Require(!Chips(pane).Contains("acp"), "There is no ACP chip.");
            static Control Icon(ToggleButton chip) => ((DockPanel)chip.Content!).Children[0];
            Require(Icon(Named<ToggleButton>(pane, "AgentChip_acp_junie")!) is not Tereditor.UI.Rendering.AssetIcon, "An agent with no icon on disk wears the generic one.");
            icons.SetIcons(new Dictionary<string, string> { ["junie"] = AgentIcon });
            pane.Sync();
            Require(Icon(Named<ToggleButton>(pane, "AgentChip_acp_junie")!) is Tereditor.UI.Rendering.AssetIcon && Icon(Named<ToggleButton>(pane, "AgentChip_acp_copilot")!) is not Tereditor.UI.Rendering.AssetIcon,
                "An icon that arrives later redraws that agent's chip with its own icon; the other keeps the generic one.");
            Click(pane, "AgentChip_acp_junie");
            foreach (var tab in new[] { "context", "settings", "capabilities" })
            {
                Click(pane, "AgentTab_" + tab);
                Require(Named<Button>(pane, "AcpAgentSettings") is not null == (tab == "settings"), $"Only the Settings tab links to Settings › ACP, not {tab}.");
            }
            Click(pane, "AgentTab_context");
            Require(pane.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Showing what a new Junie chat here would load"), "Junie's chip shows Junie's own content.");
            Until(() => { lock (requests) return requests.Count > 1; });
            lock (requests) Require(requests.Order().SequenceEqual(["mcpServers", "tools"]), "Chips appearing and the Context and Settings tabs ask the host nothing; the Capabilities tab asks only for the tool list and the user's MCP servers: " + string.Join(",", requests));
            lock (requests) requests.Clear();
            Click(pane, "AgentTab_account");
            Until(() => { lock (requests) return requests.Count > 0; });
            lock (requests) Require(requests.SequenceEqual(["signIn"]), "The Account tab only reads how the agent signs in, on this computer: " + string.Join(",", requests));
            Click(pane, "AgentTab_settings");
            Press(pane, "AcpAgentSettings");
            Require(opened.SequenceEqual(["plugin:acp:acp"]), "The tab's link opens Settings › ACP.");
            Click(pane, "AgentTab_context");

            agents.Take(context, new AcpAgentList([Entry("junie", "Junie Pro"), Entry("copilot", "GitHub Copilot")]));
            pane.Sync();
            Require(Label(Named<ToggleButton>(pane, "AgentChip_acp_junie")!) == "Junie Pro" && pane.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Showing what a new Junie Pro chat here would load"),
                "A rename in settings renames the chip and the shown content at once.");
            agents.Take(context, new AcpAgentList([Entry("junie", "Junie Pro")]));
            pane.Sync();
            Require(Chips(pane).SequenceEqual(["claude", "acp_junie"]), "A removed agent's chip goes away.");

            Click(pane, "AgentChip_claude");
            icons.SetAgent("/w", "chat-7", "junie");
            focus = ("w|chat-7", new PluginDocumentTabRef("/w", AcpContract.DocumentScheme, "chat-7"));
            pane.Sync();
            Require(Checked(pane) == "acp_junie", "A focused ACP chat selects its agent's chip.");
            lock (requests) Require(requests.SequenceEqual(["signIn"]), "Nothing else was asked of the host: " + string.Join(",", requests));
        }
        finally { window.Close(); }
        Console.WriteLine("PASS agent pane ACP: each agent its own chip, default first, the Settings tab links to Settings › ACP, nothing asked of the host but the tool list and MCP servers on Capabilities and the Account sign-in check");
    }

    // Narrow, light and dark, into the checks root's artifacts, for a person to look at.
    private static void Capture()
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
                var registry = Many(out _);
                // The ACP chips from the plugin's own registration, one with an icon on disk.
                registry.RemovePlugin("acp");
                var context = Context(() => new AcpSettings(), [], []);
                var agents = new AcpAgents();
                var icons = new AcpTabIcons();
                icons.SetIcons(new Dictionary<string, string> { ["junie"] = AgentIcon });
                agents.Take(context, new AcpAgentList([Entry("junie", "Junie"), Entry("copilot", "GitHub Copilot"), Entry("custom", "My own agent with a very long name")]));
                registry.SetActive("acp", true);
                registry.AddAgentPane("acp", AcpUI.PaneRegistration(context, agents, icons));
                var pane = new AgentPane(registry, () => "/w", () => null, (_, create) => new ContentControl { Content = create() });
                var window = new Window { Content = pane, Width = 240, Height = 260, Background = Ui.Surface };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                using (var frame = window.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("agent-pane", "agent-pane-narrow-" + theme + ".png"), PngBitmapEncoderOptions.Default);
                window.Close();
                var wide = new Window { Content = new AgentPane(registry, () => "/w", () => null, (_, create) => new ContentControl { Content = create() }), Width = 420, Height = 200, Background = Ui.Surface };
                wide.Show();
                Dispatcher.UIThread.RunJobs();
                using (var frame = wide.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("agent-pane", "agent-pane-wide-" + theme + ".png"), PngBitmapEncoderOptions.Default);
                wide.Close();
                var empty = new PluginRegistry();
                empty.SetActive("acp", true);
                empty.AddAgentPane("acp", new("acp", "ACP", "robot", _ => new TextBlock()) { Agents = _ => [], AddLabel = "Add an ACP agent" });
                var none = new Window { Content = new AgentPane(empty, () => "/w", () => null, (_, create) => new ContentControl { Content = create() }), Width = 240, Height = 160, Background = Ui.Surface };
                none.Show();
                Dispatcher.UIThread.RunJobs();
                using (var frame = none.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("agent-pane", "agent-pane-no-agent-" + theme + ".png"), PngBitmapEncoderOptions.Default);
                none.Close();
            }
        }
        finally
        {
            Ui.Apply(original);
            application.RequestedThemeVariant = variant;
        }
    }
}