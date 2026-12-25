using System.Text;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

/// <summary>
/// Agent-team teammates in the workbench: a lead terminal whose tmux calls (posted to the plugin's route, as the shim does) start two
/// teammates shows them as companions beside a visualization, under one header with a chip for each of the three items, with their icons and live
/// status. A click and the arrow keys switch items, the pane shows the chosen teammate's own terminal, a teammate opens as a tab of its own, and a
/// killed pane leaves the list. The header renders with one item and with three, and the lead with its teammates, light and dark.
/// </summary>
internal static class AgentTeamsE2E
{
    private const string Strip = "TerminalCompanion_visualize_visualization";
    private const string Selector = "TerminalCompanion_Selector";

    internal static void Run(string root)
    {
        var workspace = Path.Combine(root, "agent-teams-ui");
        Directory.CreateDirectory(workspace);
        using var app = new E2eWorkspace(workspace, pluginTerminals: true);
        var window = app.Window;
        window.Width = 1600;
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = "/usr/bin/false" }))]));
        Until(() => app.Workbench.PluginLoader.Registry.Active.Contains("claude-code") && app.Workbench.PluginLoader.Registry.Active.Contains("visualize"));
        var runtime = app.PluginRuntime!;
        var before = TerminalsE2E.TerminalTabs(app).Select(tab => tab.Id).ToHashSet();
        window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
        Until(() => TerminalsE2E.TerminalTabs(app).Any(tab => !before.Contains(tab.Id)));
        var tab = TerminalsE2E.TerminalTabs(app).Single(tab => !before.Contains(tab.Id));
        var lead = TerminalsE2E.View(app, tab);
        var owner = new TerminalRef(lead.Launch.WorkspaceRoot, lead.Launch.TabKey);
        var shell = app.Terminals.Views.Last(view => view.SessionId == lead.Launch.SessionId);
        Until(() => shell.Started.IsCompletedSuccessfully);
        // The launcher's own line, run in the lead's real shell: the variable is set and our tmux comes first on PATH.
        var line = Tereditor.Plugins.ClaudeCode.UI.ClaudeLaunch.WithAgentTeams("sh -c 'echo TEAMS_PROBE:$CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS:$(command -v tmux):'",
            ClaudeAgentTeams.Terminals, "", HostPlatform.Linux, null, teammateTerminals: true);
        lead.Write(line + "\r");
        Until(() => System.Text.RegularExpressions.Regex.IsMatch(shell.Text, "TEAMS_PROBE:1:/[^:\\s]*/tmux-shim/tmux:"));
        T Wait<T>(Func<Task<T>> work) { var task = Task.Run(work); Until(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }

        // One companion item: the visualization row as it always was.
        var drawn = Wait(async () => await runtime.McpTools(owner, owner.WorkspaceId).Single(tool => tool.Name == "visualize")
            .Call(System.Text.Json.Nodes.JsonNode.Parse("""{"type":"diagram","title":"Task board","mermaid":"graph TD;Plan-->Build;"}""")!.AsObject(), CancellationToken.None));
        Require(!drawn.Error, "The lead draws a visualization: " + drawn.Text);
        Until(() => Named(lead, Strip) is not null && lead.Companion is not null);
        Require(Named(lead, Selector) is null && !Named(lead, Strip)!.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Any(), "One item keeps the plain row, with no chips.");
        Capture(app, lead, "header-one-item");

        // Two teammates, through the route the shim posts to with the lead's token.
        var token = app.Terminals.HostService!.Token(owner);
        string Tmux(params string[] args)
        {
            var body = Encoding.UTF8.GetBytes(string.Concat(new[] { "-L", "claude-swarm-4242" }.Concat(args).Select(word => word + "\0")));
            var reply = Wait(async () => await runtime.ServeRouteAsync("claude-code", new("POST", "tmux/" + token, "", new Dictionary<string, string>(), body)));
            Require(reply?.Status == 200, $"tmux {string.Join(' ', args)} answered {reply?.Status}: {(reply is null ? "" : Encoding.UTF8.GetString(reply.Body.Span))}");
            return Encoding.UTF8.GetString(reply!.Body.Span).Trim();
        }
        static string Program(string name) => $"printf '%s\\n' '{name} is reviewing the plan'; exec sleep 300";
        var first = Tmux("new-session", "-d", "-s", "claude-swarm", "-n", "swarm-view", "-P", "-F", "#{pane_id}", "--", "cat");
        Tmux("select-pane", "-t", first, "-T", "researcher");
        Tmux("set-option", "-p", "-t", first, "pane-border-style", "fg=blue");
        Tmux("respawn-pane", "-k", "-t", first, "--", Program("researcher"));
        var second = Tmux("split-window", "-d", "-t", first, "-v", "-P", "-F", "#{pane_id}", "--", "cat");
        Tmux("select-pane", "-t", second, "-T", "tester");
        Tmux("respawn-pane", "-k", "-t", second, "--", Program("tester"));
        Until(() => Named(lead, Selector) is not null);
        var teammateKeys = TeammateKeys();
        Require(teammateKeys.Length == 2, "The lead has two teammate terminals: " + string.Join(", ", teammateKeys));
        // In pane order: the emulator numbers teammate keys as it makes panes.
        string[] TeammateKeys() => [.. app.Terminals.HostService!.List().Select(item => item.Terminal)
            .Where(terminal => terminal.WorkspaceId == owner.WorkspaceId && terminal.TabKey.StartsWith("terminal:teammate-", StringComparison.Ordinal))
            .Select(terminal => terminal.TabKey).Order(StringComparer.Ordinal)];

        // Live status from each teammate's own hooks: the researcher works, the tester waits for a permission answer.
        void Report(string tabKey, string @event)
        {
            var teammateToken = app.Terminals.HostService!.Token(new TerminalRef(owner.WorkspaceId, tabKey));
            var reply = Wait(async () => await runtime.ServeRouteAsync("claude-code", new("POST", "status/" + teammateToken, "", new Dictionary<string, string>(),
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, string> { ["event"] = @event })))));
            Require(reply?.Status == 200, "A teammate's status report is taken.");
        }
        Report(teammateKeys[0], "prompt_submit");
        Report(teammateKeys[1], "permission_request");
        Until(() => Entries(lead) is { Count: 3 } entries && entries[1].Status == "Running" && entries[2].Status == "Waiting for input");
        var listed = Entries(lead);
        Require(listed[0].Title == "Task board" && listed[1].Title == "researcher" && listed[2].Title == "tester" && listed.All(entry => entry.HasIcon),
            "The header lists the visualization and both teammates, each with an icon: " + string.Join(", ", listed.Select(entry => entry.Title)));
        Require(Current(lead) == "Task board", "The shown companion's chip is selected.");

        // Clicking a teammate's chip shows its own terminal in the pane.
        app.Click(ChipsOf(lead)[1]);
        Until(() => Current(lead) == "researcher" && lead.Companion is not null &&
            lead.Companion.GetLogicalDescendants().OfType<EmbeddedTerminal>().Any(view => view.TabKey == teammateKeys[0]));
        var researcherSession = TerminalLaunch.SessionFor(owner.WorkspaceId, teammateKeys[0]);
        Until(() => app.Terminals.Views.Any(view => view.SessionId == researcherSession && view.Text.Contains("researcher is reviewing the plan", StringComparison.Ordinal)));
        // Typing in the pane reaches the teammate's own terminal: the view holds the session, it does not just watch.
        var embedded = lead.Companion!.GetLogicalDescendants().OfType<EmbeddedTerminal>().Single().View!;
        Until(() => embedded.Backend is { Started.IsCompletedSuccessfully: true } && !embedded.IsWatching);
        embedded.Write("typed-into-researcher");
        Until(() => app.Terminals.Views.Any(view => view.SessionId == researcherSession && view.Text.Contains("typed-into-researcher", StringComparison.Ordinal)));
        Require(!TerminalsE2E.TerminalTabs(app).Any(item => teammateKeys.Contains(item.Id)), "Teammates open no tab of their own until asked.");
        Settle();
        Capture(app, lead, "lead-two-teammates");

        // Keyboard: focused once, Right moves to the tester and stops there, Left twice returns to the task board, Right to the researcher.
        var chip = ChipsOf(lead)[1];
        chip.Focus(NavigationMethod.Tab);
        Until(() => chip.IsFocused);
        Press(app, Avalonia.Input.Key.Right);
        Until(() => Current(lead) == "tester" && lead.Companion!.GetLogicalDescendants().OfType<EmbeddedTerminal>().Any(view => view.TabKey == teammateKeys[1]));
        Require(ChipsOf(lead)[2].IsFocused, "The rebuilt header keeps the keyboard.");
        Press(app, Avalonia.Input.Key.Right);
        Require(Current(lead) == "tester", "The arrows stop at the end.");
        Press(app, Avalonia.Input.Key.Left);
        Until(() => Current(lead) == "researcher");
        Press(app, Avalonia.Input.Key.Left);
        Until(() => Current(lead) == "Task board" && !lead.Companion!.GetLogicalDescendants().OfType<EmbeddedTerminal>().Any());
        Press(app, Avalonia.Input.Key.Right);
        Until(() => Current(lead) == "researcher" &&
            lead.Companion!.GetLogicalDescendants().OfType<EmbeddedTerminal>().Any(view => view.TabKey == teammateKeys[0]));

        // Promote the researcher to a tab of its own: the tab joins the same session, and the pane points to it.
        app.Click(lead.Companion!.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ClaudeTeammateOpenTab"));
        Until(() => TerminalsE2E.TerminalTabs(app).Any(item => item.Id == teammateKeys[0]) &&
            lead.Companion?.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeTeammateInTab") == true);
        var promotedTab = TerminalsE2E.TerminalTabs(app).Single(item => item.Id == teammateKeys[0]);
        Until(() => TerminalsE2E.TerminalTabs(app).Single(item => item.Id == teammateKeys[0]).Title == "researcher");
        var promoted = TerminalsE2E.View(app, promotedTab);
        Until(() => promoted.Backend is HostTerminal { Started.IsCompletedSuccessfully: true } host && host.Text.Contains("researcher is reviewing the plan", StringComparison.Ordinal));
        window.Layout.Select(window.Layout.State.Groups.Single(group => window.Layout.Tabs(group.Id).Any(item => item.Id == tab.Id)).Id, tab.Id);

        // Claude Code kills the tester's pane: its terminal closes and it leaves the list.
        Tmux("kill-pane", "-t", second);
        Until(() => TeammateKeys().Length == 1 && Entries(lead).Count == 2);
        Require(Named(lead, Selector)!.ContextMenu is { Items.Count: 1 }, "Close Pane is on the header's right click.");
        Console.WriteLine("PASS agent teams companions: header chips with icons and status, click and keyboard switching, embedded teammate terminal, tab promotion, killed pane");
    }

    private static Control? Named(Control root, string name) => root.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);

    private static string Texts(Control root) => string.Join(" ", root.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));

    private sealed record Listed(string Title, string Status, bool HasIcon);

    private static IReadOnlyList<Avalonia.Controls.Primitives.ToggleButton> ChipsOf(Control lead) =>
        Named(lead, Selector) is { } header ? [.. header.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()] : [];

    private static string? Current(Control lead) => ChipsOf(lead).SingleOrDefault(chip => chip.IsChecked == true) is { } chip ? Texts(chip) : null;

    // The header's chips: title, status words (in the accessible name) and icon per item.
    private static IReadOnlyList<Listed> Entries(Control lead) =>
        [.. ChipsOf(lead).Select(chip =>
        {
            var title = Texts(chip);
            var name = Avalonia.Automation.AutomationProperties.GetName(chip) ?? "";
            return new Listed(title, name.Length > title.Length ? name[(title.Length + 2)..^1] : "", chip.GetLogicalDescendants().OfType<DockPanel>().Single().Children.Count >= 2);
        })];

    private static void Press(E2eWorkspace app, Key key)
    {
        app.Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        app.Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
    }

    // The lead terminal with its header and pane, light and dark, into the checks root's artifacts.
    private static void Capture(E2eWorkspace app, Control lead, string name)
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
                Settle();
                using var frame = app.Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
                var origin = lead.TranslatePoint(default, app.Window) ?? default;
                var scale = frame.PixelSize.Width / app.Window.Bounds.Width;
                var area = new PixelRect((int)(origin.X * scale), (int)(origin.Y * scale), (int)(lead.Bounds.Width * scale), (int)(lead.Bounds.Height * scale))
                    .Intersect(new PixelRect(frame.PixelSize));
                using var cropped = new RenderTargetBitmap(area.Size, frame.Dpi);
                using (var context = cropped.CreateDrawingContext())
                    context.DrawImage(frame, new Rect(area.X, area.Y, area.Width, area.Height), new Rect(0, 0, area.Width, area.Height));
                cropped.Save(CheckRoot.Artifact("agent-teams", name + "-" + theme + ".png"), PngBitmapEncoderOptions.Default);
            }
        }
        finally
        {
            Ui.Apply(original);
            application.RequestedThemeVariant = variant;
            Settle();
        }
    }
}