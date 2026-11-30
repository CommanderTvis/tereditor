using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Omp;
using Tereditor.UI.Docking;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.TerminalsE2E;

namespace Tereditor.Checks.E2E;

// The user types into an agent's terminal while its turn runs (to queue or steer). The agent keeps updating the
// workbench meanwhile. omp 19.2.1 writes an OSC 0 title "π <spinner> <session>" every 250 ms while it works ('>' when
// the turn is over, '!' when it waits on the user), OSC 9;4 progress, and a new session name when it titles the
// session. Around that come host title broadcasts, a tab that takes another tab's name, tab icons and pane refreshes.
// None of these may take keyboard focus from the terminal or detach it, and typed text must reach its program.
internal static class TerminalFocusE2E
{
    internal static void Run(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP terminal focus during an agent turn: the fixture shell is POSIX sh.");
            return;
        }
        using var git = new IsolatedGit(Path.Combine(root, "terminal-focus-git"));
        using var app = new E2eWorkspace(IsolatedGit.Repository(Path.Combine(root, "terminal-focus"), ("notes.txt", "notes\n")), openFiles: false);
        var workspace = CreateTerminalWorkspace(app, "workspace-1");
        var agentTab = TerminalTabs(app).Single();
        var agent = Ready(app, agentTab);
        // A second terminal and a file beside it: either may come to share the agent's name.
        app.Click(app.Find<Button>("NewTerminal_" + app.Center));
        Until(() => TerminalTabs(app).Length == 2);
        var otherTab = TerminalTabs(app).Single(tab => tab.Id != agentTab.Id);
        var other = Ready(app, otherTab);
        app.ShowTool("files");
        app.Open("notes.txt", keep: true);

        // omp runs in the agent's tab: its plugin is on, the host records the agent, the tab wears omp's icon and the Agent pane shows omp.
        _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginSettings(OmpManifest.Id, """{"command":"git","source":"system"}"""));
        _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(OmpManifest.Id, true));
        Until(() => app.Workbench.PluginRegistry.Active.Contains(OmpManifest.Id));
        app.State!.SetTerminalAgent(new TerminalRef(workspace, agentTab.Id), new(OmpManifest.Id, "omp"));
        AgentPaneChecks.Show(app, "omp");

        app.Click(app.Find<Grid>("DockTab_" + agentTab.Id.Replace(':', '_')));
        var view = View(app, agentTab);
        Until(() => Presented(app, view));
        DockTab Shown(string id) => app.Window.Layout.Tabs(app.Center).Single(tab => tab.Id == id);

        // The headless terminal shows text only; here it also sends what is typed into it to its shell, as a real one does.
        agent.View.AddHandler(InputElement.TextInputEvent, (_, e) => { if (e.Text is { Length: > 0 } text) { agent.Send(text); e.Handled = true; } }, RoutingStrategies.Bubble);
        // A process in the agent's terminal writes omp's working titles (its braille set, one frame every 250 ms) and
        // progress while cat there reads what is typed. The host passes a program's title on at most once a second.
        agent.Run("(while :; do for f in ⠋ ⠙ ⠹ ⠸ ⠼ ⠴ ⠦ ⠧ ⠇ ⠏; do printf '\\033]0;π %s task\\007\\033]9;4;3\\007' $f; sleep 0.25; done; done) & stty -echo; cat");
        Until(() => Shown(agentTab.Id).Title.StartsWith("π ", StringComparison.Ordinal));
        agent.FocusTerminal();
        Until(() => view.IsKeyboardFocusWithin);

        var surface = app.Window.GetLogicalDescendants().OfType<DockSurface>().Single();
        var detached = 0;
        var failures = new List<string>();
        string? lostAt = null;
        view.DetachedFromVisualTree += (_, _) => detached++;
        view.AddHandler(InputElement.LostFocusEvent, (_, _) => lostAt ??= Environment.StackTrace, RoutingStrategies.Bubble, handledEventsToo: true);
        var full = surface.FullRebuilds;
        var typed = 0;
        var titles = new HashSet<string>();
        // Types one line through the window, as the keyboard does, and requires the program in the terminal to read it.
        // Every kind of update is tried before the check fails, so one run names all that misbehave.
        void Type(string during)
        {
            // Focus that leaves and comes back counts too: keys typed in between would go elsewhere.
            if (!view.IsKeyboardFocusWithin || lostAt is not null) failures.Add($"The terminal lost keyboard focus after {during}" + (lostAt is null ? "." : $", at {lostAt}"));
            if (detached > 0) failures.Add($"The terminal was detached {detached} times after {during}.");
            if (surface.FullRebuilds != full) failures.Add($"The dock redrew everything after {during}.");
            (detached, lostAt, full) = (0, null, surface.FullRebuilds);
            if (!view.IsKeyboardFocusWithin) agent.FocusTerminal();
            Until(() => view.IsKeyboardFocusWithin);
            titles.Add(Shown(agentTab.Id).Title);
            var line = $"TYPED{++typed}";
            app.Window.KeyTextInput(line + "\r");
            Expect(agent, line);
        }
        // Requires that a step redrew a group's strip, so the step cannot pass by changing nothing.
        void Redraws(string step, Action change)
        {
            var before = surface.GroupRebuilds;
            change();
            if (surface.GroupRebuilds == before) failures.Add($"{step} redrew no tab strip.");
            Type(step);
        }
        void NextFrame()
        {
            var title = Shown(agentTab.Id).Title;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Shown(agentTab.Id).Title == title)
            {
                Require(DateTime.UtcNow < deadline, $"The agent's title moves on from '{title}' (typed {typed}, host titles: {string.Join(", ", app.State.Current.TerminalTitles.Select(held => held.Terminal.TabKey + "=" + held.Title + "/" + held.Source))}).");
                Settle(20);
            }
        }

        var icon = false;
        app.Workbench.PluginRegistry.AddTabDecorator("check-icons", tab => icon && tab is TerminalTabRef { TabKey: var key } && key == otherTab.Id ? new TabDecoration { Icon = "sparkle" } : null);
        Type("a plugin adding a tab decorator");
        for (var round = 0; round < 3; round++)
        {
            NextFrame();
            Type($"a spinner title (round {round})");
            // The host's titles reach every window in a broadcast; omp's own session title arrives the same way.
            app.State.SetTerminalTitle(new TerminalRef(workspace, otherTab.Id), Shown(agentTab.Id).Title, TerminalTitleSource.Program);
            Until(() => Shown(otherTab.Id).Title.StartsWith("π ", StringComparison.Ordinal));
            Type("a second terminal taking the agent's name");
            NextFrame();
            Type("the names parting again");
            FolderLine();
            surface.RefreshContents();
            surface.RefreshEmptyContents();
            Type("a pane refresh");
            app.Window.Layout.Focus(app.Center);
            Require(app.Window.AgentPaneControl is Tereditor.UI.Panels.AgentPane, "The Agent pane is shown.");
            ((Tereditor.UI.Panels.AgentPane)app.Window.AgentPaneControl!).Sync();
            Type("the Agent pane following the focused session");
            IconFlip();
        }
        // The same with both terminals side by side in one pane: the pane stays as it is around them.
        app.Window.Layout.GroupTabs(app.Center, agentTab.Id, otherTab.Id, "horizontal");
        Until(() => Presented(app, view) && Presented(app, View(app, otherTab)));
        agent.FocusTerminal();
        Until(() => view.IsKeyboardFocusWithin);
        (detached, lostAt, full) = (0, null, surface.FullRebuilds);
        Type("the two terminals joining one pane");
        NextFrame();
        Type("a spinner title beside another terminal");
        FolderLine();
        IconFlip();
        void FolderLine()
        {
            Redraws("a terminal taking a file tab's name, which gives the file its folder line", () =>
            {
                other.Run("printf '\\033]0;notes.txt\\007'");
                Until(() => Shown(otherTab.Id).Title == "notes.txt");
            });
            Redraws("the file's folder line going away", () =>
            {
                other.Run("printf '\\033]0;shell\\007'");
                Until(() => Shown(otherTab.Id).Title == "shell");
            });
        }
        // A tab icon that comes and goes: a plugin's decorator answering differently for a tab beside the agent's.
        void IconFlip() => Redraws("a tab icon changing", () =>
        {
            icon = !icon;
            app.Workbench.PluginRegistry.Invalidate("check-icons");
        });
        // omp's turn ends ('>'), then it waits on the user ('!'), then the session gets a new name.
        foreach (var title in new[] { "π > task", "π ! task", "π > renamed session" })
        {
            app.State.SetTerminalTitle(new TerminalRef(workspace, agentTab.Id), title, TerminalTitleSource.Agent);
            Until(() => Shown(agentTab.Id).Title == title);
            Type($"the title '{title}'");
            app.State.SetTerminalTitle(new TerminalRef(workspace, agentTab.Id), null, TerminalTitleSource.Agent);
        }
        agent.Send("\u0004");
        Require(failures.Count == 0, string.Join(" ", failures.Distinct()));
        Require(titles.Count > 2, $"The agent's spinner title changes during the turn ({string.Join(", ", titles)}).");
        Console.WriteLine("PASS terminal focus: typing into an agent's terminal keeps working through spinner titles, same-named tabs, tab icons and pane refreshes");
    }
}