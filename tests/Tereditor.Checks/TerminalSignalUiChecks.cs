using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Notifications;
using Tereditor.UI.Panels;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// Programs' signals in the workbench: OSC 9;4 progress on terminal tabs and in Projects, OSC 9/777 notifications
/// only while their terminal is out of view, bells marking tabs until viewed, the Terminal settings, and no second
/// notification for an agent's tab, and the memory guard's banner.
/// </summary>
internal static class TerminalSignalUiChecks
{
    private sealed class Recording : IDesktopNotifier
    {
        public List<DesktopNotification> Shown { get; } = [];
        public int Attention { get; private set; }
        public int Beeps { get; private set; }
        public event Action<string>? Activated;
        public void Click(string id) => Activated?.Invoke(id);
        public void RequestPermission() { }
        public void Show(DesktopNotification notification) => Shown.Add(notification);
        public void RequestAttention() => Attention++;
        public void Beep() => Beeps++;
    }

    internal static void Run(string root)
    {
        const string a = "signal-a", b = "signal-b";
        var notifier = new Recording();
        using var app = new E2eWorkspace(Path.Combine(root, "terminal-signals", "project"), openFiles: false, notifier: notifier);
        var workspace = app.Window.WorkspaceRoot;
        HostTerminal View(string tab) => app.Terminals.Views.Last(view => view.SessionId == TerminalLaunch.SessionFor(workspace, tab));
        bool Shown(string tab) => app.Terminals.Views.Any(view => view.SessionId == TerminalLaunch.SessionFor(workspace, tab));
        app.Window.Layout.NewTerminal(app.Center, a);
        app.Window.Layout.NewTerminal(app.Center, b);
        // A new tab's body is made once the host has reserved it, and only while it is selected: leaving b earlier never makes it.
        Until(() => Shown(b));
        app.Window.Layout.Select(app.Center, a);
        Until(() => Shown(a) && View(a).Text.Length > 0);
        Settle();

        Control Tab(string tab) => app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "DockTab_" + tab.Replace(':', '_'));
        TerminalProgressStrip Strip(string tab) => Tab(tab).GetLogicalDescendants().OfType<TerminalProgressStrip>().Single();
        bool Bell(string tab) => Tab(tab).GetLogicalDescendants().OfType<TerminalBellMark>().Single().IsVisible;
        void Progress(string tab, string sequence, TerminalProgressState state, int percent, string what)
        {
            View(tab).Run($"printf '{sequence}'");
            Until(() => Strip(tab) is var strip && strip.IsVisible == (state != TerminalProgressState.None) && strip.State == state && strip.Percent == percent, what);
        }

        // Progress, as a real shell's output reports it through the host.
        Progress(a, "\\033]9;4;1;42\\007", TerminalProgressState.Normal, 42, "normal progress with its percent");
        Require(!Strip(a).Animating, "A determinate bar does not animate.");
        Require(Strip(b) is { IsVisible: false }, "Another terminal's tab shows no progress.");
        var listed = app.Window.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "WorkspaceTabPreview" && Equals(button.Tag, a))
            .SelectMany(button => button.GetLogicalDescendants().OfType<TerminalProgressStrip>()).ToArray();
        Require(listed.All(strip => strip.IsVisible && strip.Percent == 42), "Projects' tab list shows the same progress where it lists the tab.");
        Progress(a, "\\033]9;4;2;70\\033\\\\", TerminalProgressState.Error, 70, "error progress");
        Progress(a, "\\033]9;4;3\\007", TerminalProgressState.Indeterminate, -1, "indeterminate progress");
        Require(Strip(a).Animating, "An indeterminate bar animates.");
        var bounceFor = TerminalProgressStrip.BounceFor;
        try
        {
            TerminalProgressStrip.BounceFor = TimeSpan.FromMilliseconds(300);
            View(a).Run("printf '\\033]9;4;1;5\\007\\033]9;4;3\\007'");
            Until(() => Strip(a) is { State: TerminalProgressState.Indeterminate, Animating: false, IsVisible: true }, "a standing indeterminate report to stop bouncing");
            Require(Strip(a).GetLogicalChildren().OfType<Border>().Count(border => border.IsVisible) == 2, "A resting bar still shows its segment over the track.");
        }
        finally { TerminalProgressStrip.BounceFor = bounceFor; }
        Progress(a, "\\033]9;4;4\\007", TerminalProgressState.Paused, -1, "paused progress");
        Require(!Strip(a).Animating, "A paused bar without a percent is full, not animated.");
        Progress(a, "\\033]9;4;0\\007", TerminalProgressState.None, 0, "progress removed by state 0");

        // An agent's terminal wears its agent's status, not the agent CLI's OSC 9;4 working bar, on every surface;
        // a plain shell beside it keeps its bar, and an error still shows.
        TerminalProgressStrip[] Strips() => [.. app.Window.GetLogicalDescendants().OfType<TerminalProgressStrip>()];
        var agentRef = new Tereditor.Plugins.Api.TerminalRef(workspace, a);
        app.State!.SetTerminalAgent(agentRef, new("claude", "/usr/bin/false"));
        Until(() => app.Workbench.State.Current.TerminalAgents.Any(agent => agent.Terminal == agentRef));
        View(a).Run("printf '\\033]9;4;3\\007'");
        Progress(b, "\\033]9;4;1;30\\007", TerminalProgressState.Normal, 30, "a plain shell's progress beside an agent");
        Settle(300);
        Require(Strip(a) is { IsVisible: false, Animating: false }, "An agent tab shows no OSC 9;4 working bar.");
        Require(Strips().Where(strip => strip.IsVisible).All(strip => strip.Percent == 30),
            "No tab, chip or Projects row shows the agent terminal's working bar; only the plain shell's.");
        Progress(a, "\\033]9;4;2;70\\007", TerminalProgressState.Error, 70, "an agent terminal's OSC 9;4 error still shows");
        Progress(a, "\\033]9;4;0\\007", TerminalProgressState.None, 0, "agent error removed");
        Progress(b, "\\033]9;4;0\\007", TerminalProgressState.None, 0, "plain progress removed");
        app.State.SetTerminalAgent(agentRef, null);
        Until(() => app.Workbench.State.Current.TerminalAgents.All(agent => agent.Terminal != agentRef));

        // Notifications: only while their terminal is out of view.
        Require(app.Workbench.Focused, "The fixture's window is focused.");
        View(a).Run("printf '\\033]9;Visible\\007'");
        Quiet(notifier, "A program's notification from the terminal in view raises nothing.");
        var hidden = Next(notifier, () => View(b).Run("printf '\\033]777;notify;Tests;All passed\\007'"));
        Require(hidden is { Title: "Tests", Body: "All passed" }, "A terminal out of view notifies even in a focused app: " + hidden);
        View(b).Run("printf '\\033]777;notify;Tests;All passed\\007'");
        Quiet(notifier, "An identical notification within five seconds is dropped.");
        Unfocus(app);
        var titled = Next(notifier, () => View(a).Run("printf '\\033]9;Deploy done\\007'"));
        Require(titled.Body == "Deploy done" && titled.Title.Length > 0, "OSC 9 notifies under its tab's title once the app is away: " + titled);

        var kitty = Next(notifier, () => View(a).Run("printf '\\033]99;i=1:d=0;Kitty\\033\\\\\\033]99;i=1:p=body;Done\\033\\\\'"));
        Require(kitty is { Title: "Kitty", Body: "Done" }, "An OSC 99 notification in two chunks notifies once: " + kitty);
        // An agent's own attention for the same terminal wins: one notification, the agent's.
        var agent = Next(notifier, () =>
        {
            app.Workbench.RequestAttention(new(workspace, a, "Claude finished — demo", "") { Reason = "done" });
            app.Workbench.OfferSignal(new(TerminalLaunch.SessionFor(workspace, a), TerminalSignalKind.Notification) { Body = "From the program" });
        });
        Require(agent.Title == "Claude finished — demo", "A program's notification never adds to an agent's: " + agent);
        // An agent tab whose CLI notifies by OSC 9 itself (Codex's notification_method = osc9) notifies from the background,
        // naming its terminal; within five seconds of the agent's own attention for that terminal it is a duplicate.
        app.Workbench.PluginRegistry.AddTabDecorator("signal-agent", tab => tab is TerminalTabRef { TabKey: b } ? new TabDecoration { Icon = "terminal" } : null);
        var tabB = app.Workbench.TerminalCatalog!.Workspaces[workspace].Single(tab => tab.Key == b).Title;
        var codex = Next(notifier, () => View(b).Run("printf '\\033]9;Codex wants input\\007'"));
        Require(codex is { Body: "Codex wants input" } && codex.Subtitle == tabB + " — " + app.Workbench.State.Label(workspace),
            "A program's notification names its tab and workspace: " + codex);
        Next(notifier, () => app.Workbench.RequestAttention(new(workspace, b, "Codex needs you — demo", "") { Reason = "blocked" }));
        View(b).Run("printf '\\033]9;Codex wants input again\\007'");
        Quiet(notifier, "A program's notification just after its agent's attention for the same terminal is a duplicate.");

        // A plugin's document (an agent's chat) asks the same way: it notifies while its tab is open, a click selects its tab, and a closed tab asks nothing.
        app.Workbench.PluginRegistry.AddDocument("signal-chat", new PluginDocumentRegistration("signal-doc", _ => new TextBlock { Text = "chat" }));
        _ = app.Window.OpenPluginDocumentAsync(workspace, "signal-doc", "c1", "Chat");
        var chatKey = AttentionNotification.DocumentTabKey("signal-doc", "c1");
        Until(() => app.Window.Layout.Selected(app.Center)?.Id == chatKey, "the chat document opens");
        app.Window.Layout.Select(app.Center, a);
        var chat = Next(notifier, () => app.Workbench.RequestAttention(new(workspace, chatKey, "Agent needs you", "It is waiting.") { Reason = "blocked" }));
        Require(chat is { Title: "Agent needs you", Body: "It is waiting." }, "A plugin document's attention notifies while the app is away: " + chat);
        notifier.Click(chat.Id);
        Until(() => app.Window.Layout.Selected(app.Center)?.Id == chatKey, "a click on the notification selects the chat's tab");
        app.Window.Layout.Close(app.Center, chatKey);
        app.Workbench.RequestAttention(new(workspace, chatKey, "Agent finished", "") { Reason = "done" });
        Quiet(notifier, "A closed document's attention raises nothing.");
        app.Window.Layout.Select(app.Center, a);

        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.Setting("terminal-notifications", "false")]));
        Until(() => !app.Workbench.State.Current.Settings.TerminalNotificationsEnabled);
        View(a).Run("printf '\\033]9;Silenced\\007'");
        Quiet(notifier, "Turning program notifications off silences them.");
        StateWrites.Wait(() => app.State.ChangeAsync([HostStateChange.Setting("terminal-notifications", "true")]));

        // A bell marks a terminal out of view and asks for attention while the app is away; viewing it clears the mark.
        // Past the agent duplicate window, so the bell's own attention request is not taken for the agent's.
        Settle(5200);
        app.Window.Activate();
        Until(() => app.Workbench.Focused);
        var attention = notifier.Attention;
        View(b).Run("printf '\\a'");
        Until(() => Bell(b), "a bell marks its tab");
        Require(notifier.Attention == attention, "A focused app asks for no attention.");
        Unfocus(app);
        View(a).Run("printf '\\a'");
        Until(() => Bell(a), "an agent-free terminal's bell while away marks its tab");
        Settle(300);
        Require(notifier.Attention == attention + 1, "A bell while the app is away requests attention once.");
        Require(notifier.Beeps == 0, "The system sound is off by default, as in Ghostty.");
        app.Window.Activate();
        app.Window.Layout.Select(app.Center, b);
        Until(() => app.Workbench.ShowsTerminal(workspace, b));
        app.Window.GetLogicalDescendants().OfType<TerminalView>().Single(view => view.Launch.SessionId == TerminalLaunch.SessionFor(workspace, b)).Focus();
        Until(() => !Bell(b), "viewing the terminal clears its bell");

        StateWrites.Wait(() => app.State.ChangeAsync([HostStateChange.Setting("bell-features", "system")]));
        Until(() => app.Workbench.State.Current.Settings.BellFeatures == "system");
        View(a).Run("printf '\\a'");
        Until(() => notifier.Beeps == 1, "the system feature plays the alert sound");
        Settle(300);
        Require(Bell(a), "The mark set earlier stays until the terminal is viewed.");

        // Settings › Terminal follows the host's state and changes it.
        app.Window.ShowSettings("Terminal");
        Until(() => app.Window.OpenSettingsViews.Any());
        var settings = app.Window.OpenSettingsViews.Single();
        T Named<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
        Require(Named<Tereditor.Plugins.UI.Kit.Switch>("TerminalNotificationsEnabled").IsChecked == true && Named<CheckBox>("BellSystem").IsChecked == true &&
            Named<CheckBox>("BellTitle").IsChecked == false, "Settings show the host's terminal notification and bell choices.");
        Named<CheckBox>("BellTitle").IsChecked = true;
        Until(() => app.State.Current.Settings.BellFeatures == "system,title", "a bell box changes the host's bell features");
        app.Click(Named<Tereditor.Plugins.UI.Kit.Switch>("TerminalNotificationsEnabled"), freshGesture: false);
        Until(() => !app.State.Current.Settings.TerminalNotificationsEnabled, "the switch turns program notifications off");
        settings.Close();

        // The memory guard speaks in the tab's banner, never in its output: one notice as it is, several collapsed into a count with the
        // full list behind a button; the cross dismisses it for every client and a new notice brings it back.
        app.Window.Layout.Select(app.Center, a);
        Until(() => app.Workbench.ShowsTerminal(workspace, a));
        var guarded = new Tereditor.Plugins.Api.TerminalRef(workspace, a);
        TerminalView Surface() => app.Window.GetLogicalDescendants().OfType<TerminalView>().Single(view => view.Launch.SessionId == TerminalLaunch.SessionFor(workspace, a));
        Tereditor.Host.Core.GuardEvent Stopped(int pid) => new(TerminalLaunch.SessionFor(workspace, a), Tereditor.Host.Core.GuardEventKind.Stopped,
            $"tereditor memory guard: stopped dotnet (pid {pid}, 0.4 GB) because the system is under memory pressure", DateTimeOffset.UtcNow,
            $"Memory guard stopped dotnet (pid {pid}, 0.4 GB): the system was under memory pressure");
        Require(!Surface().GuardNotice.Visible, "No banner before the guard acts.");
        app.State!.NoteGuard(guarded, Stopped(72826));
        Until(() => Surface().GuardNotice is { Visible: true, Text: "Memory guard stopped dotnet (pid 72826, 0.4 GB): the system was under memory pressure", Listed: 1 },
            "the guard's banner names what it stopped and why");
        Require(!View(a).Text.Contains("emory guard", StringComparison.Ordinal), "The guard's notice stays out of the terminal's output: " + View(a).Text);
        app.State.NoteGuard(guarded, Stopped(72827));
        app.State.NoteGuard(guarded, Stopped(72828));
        Until(() => Surface().GuardNotice is { Visible: true, Listed: 3 } notice &&
            notice.Text == "Memory guard stopped 3 processes in this terminal. Latest: stopped dotnet (pid 72828, 0.4 GB): the system was under memory pressure",
            "repeated actions collapse into one banner with a count");
        Require(!Surface().GuardNotice.Expanded, "The full list starts closed.");
        Surface().ExpandGuardNotice();
        Require(Surface().GuardNotice.Expanded, "The banner's button opens the list of every notice.");
        Surface().DismissGuardNotice();
        Until(() => app.State.Current.GuardNotices.Count == 0 && !Surface().GuardNotice.Visible, "the cross dismisses the banner in the host's state");
        app.State.NoteGuard(guarded, Stopped(72829));
        Until(() => Surface().GuardNotice is { Visible: true, Text: "Memory guard stopped dotnet (pid 72829, 0.4 GB): the system was under memory pressure", Expanded: false },
            "a new action after a dismissal shows the banner again, counting from one");

        // A shell's exit removes the progress it showed.
        Progress(b, "\\033]9;4;1;5\\007", TerminalProgressState.Normal, 5, "progress before exit");
        View(b).Run("exit");
        Until(() => Strip(b) is { IsVisible: false, State: TerminalProgressState.None }, "the shell's exit clears its progress");
        Console.WriteLine("PASS terminal signals UI: tab progress, program notifications, bells, settings, agent dedupe and a chat document's attention");
    }

    private static void Unfocus(E2eWorkspace app)
    {
        var platform = app.Window.PlatformImpl!;
        ((Action)platform.GetType().GetProperty("Deactivated")!.GetValue(platform)!)();
        Require(!app.Workbench.Focused, "The fixture's window lost focus.");
    }

    private static void Quiet(Recording notifier, string message)
    {
        var count = notifier.Shown.Count;
        Settle(600);
        Require(notifier.Shown.Count == count, message + " Shown: " + notifier.Shown.LastOrDefault());
    }

    private static DesktopNotification Next(Recording notifier, Action raise)
    {
        var count = notifier.Shown.Count;
        raise();
        Until(() => notifier.Shown.Count > count);
        Settle(400);
        Require(notifier.Shown.Count == count + 1, "One collection window shows one notification.");
        return notifier.Shown[^1];
    }
}