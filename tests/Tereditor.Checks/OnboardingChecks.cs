using System.Text.Json;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Plugins.Api;
using Tereditor.UI;
using Tereditor.UI.Notifications;
using Tereditor.UI.Panels;
using Tereditor.UI.State;

using Switch = Tereditor.Plugins.UI.Kit.Switch;

namespace Tereditor.Checks;

/// <summary>
/// The first-run guide in a real headless workbench over a fake plugin roster (no agent or plugin process runs): a fresh host shows it
/// once the window is idle; step 1's choice reaches Claude Code's and Pi's own settings; Back keeps it; step 2's card turns its plugin on
/// and sets the default agent only on Continue; step 3 lists only runnable plugins by category, folds the languages, switches a whole
/// category, leaves Discord and Tailscale to their own switches and asks before turning on a dependency, as Settings does; step 4 asks the
/// system for permission only on a click; Finish and Set up later set the host's flag and a new window does not offer it again; Mod+Enter
/// continues; a narrow window stacks the cards with nothing past the card's edge. Renders every step in a light and a dark theme, and step 3
/// narrow, printed as RENDER paths.
/// </summary>
internal static class OnboardingChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RecordingNotifier : IDesktopNotifier
    {
        public int Requests;
        public List<DesktopNotification> Shown { get; } = [];
        public event Action<string>? Activated { add { } remove { } }
        public void RequestPermission() => Requests++;
        public void Show(DesktopNotification notification) => Shown.Add(notification);
    }

    private static PluginRosterEntry Entry(string id, string label, string category, PluginStatus status = PluginStatus.Disabled, string? support = null, IReadOnlyList<string>? dependsOn = null) =>
        new(id, label, "puzzle", "1", 1, PluginOrigin.Builtin, status)
        {
            Category = category,
            Support = support,
            ManagedDownload = id is "pi" or "omp",
            Description = label + " for the checks.",
            DependsOn = dependsOn ?? []
        };

    /// <summary>Plugins whose name already says what they do; their rows keep the manifest's own text, whatever its length.</summary>
    private static readonly string[] SelfExplanatory = ["claude-code", "github", "discord", "tailscale", "codex", "pi", "omp"];

    /// <summary>The builtin plugins as a roster, as the host lists them (all off).</summary>
    private static PluginRosterEntry[] BuiltinRoster() =>
    [
        .. Tereditor.Host.Core.Plugins.BuiltinPlugins.All.Select(item => item.Manifest).Select(manifest =>
            new PluginRosterEntry(manifest.Id, manifest.Label, manifest.Icon, manifest.Version, manifest.WireVersion, PluginOrigin.Builtin, PluginStatus.Disabled)
            {
                Description = manifest.Description,
                Category = manifest.Category,
                Support = manifest.Support,
                ManagedDownload = manifest.ManagedDownload,
                DependsOn = [.. manifest.DependsOn.Select(dependency => dependency.Id)]
            })
    ];

    /// <summary>
    /// Step 3 shows each plugin's manifest description under its name. Every row outside the folded languages (which show none) is
    /// either self-explanatory by name or has a short, non-empty description that no other row repeats.
    /// </summary>
    private static void DescriptionRows()
    {
        var rows = BuiltinRoster().Where(entry => !OnboardingView.IsLanguage(OnboardingView.CategoryOf(entry))).ToList();
        Require(rows.Count > 20, "The builtin roster has the non-language plugins.");
        foreach (var entry in rows)
        {
            var description = entry.Description ?? "";
            if (SelfExplanatory.Contains(entry.Id)) continue;
            Require(description.Length is > 0 and <= 60, $"{entry.Id}: the guide row needs a description of 1 to 60 characters, not {description.Length}.");
        }
        Require(rows.Where(entry => (entry.Description ?? "").Length > 0).GroupBy(entry => entry.Description).All(group => group.Count() == 1), "Two plugin rows share a description.");
        Require(rows.All(entry => !string.IsNullOrWhiteSpace(entry.Description)), "A plugin row has an empty description.");
    }

    /// <summary>
    /// Scrolls step 3's list to its end: every category jump button must stay inside the guide's frame (outside the scrolling list),
    /// the one for the section in view is marked, and a jump button still scrolls back to its category.
    /// </summary>
    private static void PinnedChips(OnboardingView view, string label)
    {
        var body = Find<ScrollViewer>(view, "OnboardingBody");
        var chips = Find<WrapPanel>(view, "PluginJumps").Children.OfType<Button>().ToList();
        Require(chips.Count >= 3, $"{label}: step 3 has jump buttons.");
        body.Offset = new Vector(0, body.Extent.Height);
        view.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Require(body.Offset.Y > 0, $"{label}: the list scrolled.");
        foreach (var chip in chips)
        {
            Require(chip.IsEffectivelyVisible && !body.IsVisualAncestorOf(chip), $"{label}: {chip.Name} sits outside the scrolling list.");
            var at = chip.TranslatePoint(default, view);
            Require(at is { } point && point.X >= 0 && point.Y >= 0 && point.X + chip.Bounds.Width <= view.Bounds.Width + 0.5 && point.Y + chip.Bounds.Height <= view.Bounds.Height + 0.5,
                $"{label}: {chip.Name} stays inside the viewport after scrolling.");
            Require(AutomationProperties.GetName(chip) == "Go to " + chip.Name!["PluginJump_".Length..], $"{label}: {chip.Name} keeps its screen reader name.");
        }
        Require(view.CurrentCategory is { } current && chips.Any(chip => chip.Name == "PluginJump_" + current && chip.Background is not null), $"{label}: the chip of the category in view is marked.");
        var first = chips[0];
        var before = body.Offset.Y;
        Press(first);
        Require(body.Offset.Y < before && view.CurrentCategory == first.Name!["PluginJump_".Length..], $"{label}: a jump button still jumps after scrolling, and marks its category.");
        body.Offset = new Vector(0, body.Extent.Height);
        view.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Step 2's status line: found; not found with a pinned copy tereditor can download (the plugin's manifest says so: Pi and omp);
    /// not found for an agent it cannot download (Claude Code, Codex); ACP agents have no single command. The guide has no download button.
    /// </summary>
    private static void AgentStatuses(OnboardingView view)
    {
        var manifests = Tereditor.Host.Core.Plugins.BuiltinPlugins.All.Select(item => item.Manifest).ToDictionary(manifest => manifest.Id);
        var downloadable = OnboardingView.AgentKinds.Where(kind => manifests[kind.PluginId].ManagedDownload).Select(kind => kind.PluginId).Order().ToArray();
        Require(downloadable.SequenceEqual(["omp", "pi"]), $"Only Pi and omp can be downloaded by tereditor, not {string.Join(", ", downloadable)}.");
        foreach (var kind in OnboardingView.AgentKinds)
        {
            var entry = BuiltinRoster().First(candidate => candidate.Id == kind.PluginId);
            var can = kind.PluginId is "pi" or "omp";
            Require(OnboardingView.StatusOf(kind, entry, true, false) == (kind.Command.Length == 0 ? "Agents from the ACP registry" : "Found on this computer"), $"{kind.PluginId}: found.");
            Require(OnboardingView.StatusOf(kind, entry, false, false) == (kind.Command.Length == 0 ? "Agents from the ACP registry" : can ? "Not on PATH, but we can download it for you" : "Not found on PATH"),
                $"{kind.PluginId}: not found says it can be downloaded only for an agent tereditor can download.");
            Require(OnboardingView.StatusOf(kind, entry, null, true) is "Not checked on this host" or "Agents from the ACP registry" &&
                OnboardingView.StatusOf(kind, entry, null, false) is "Checking…" or "Agents from the ACP registry", $"{kind.PluginId}: unknown.");
        }
        Require(!view.GetVisualDescendants().OfType<Button>().Any(button => (button.Name ?? "").Contains("Download", StringComparison.OrdinalIgnoreCase)),
            "The guide has no download button.");
        // The rendered cards use the same line, and a card for an agent that cannot be downloaded never offers it.
        var texts = (string name) => Find<Button>(view, name).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
        Require(!texts("AgentCard_claude-code").Contains(OnboardingView.NotOnPathButDownloadable) && !texts("AgentCard_codex").Contains(OnboardingView.NotOnPathButDownloadable),
            "Claude Code and Codex never say they can be downloaded.");
        Require(!texts("AgentCard_pi").Contains("Not found on PATH") && !texts("AgentCard_omp").Contains("Not found on PATH"),
            "Pi and omp say they can be downloaded instead of plain not found.");
    }

    /// <summary>The picked card's check, in the theme now in effect, reads against its fill: at least 3:1 (the primary fill holds 4.5:1).</summary>
    private static void MarkContrast(OnboardingView view, string label)
    {
        foreach (var picked in new[] { OnboardingView.Mark(true) })
        {
            var mark = (Border)picked;
            Require(mark.Background is ISolidColorBrush fill && ((Border)mark.Child!).Background is ISolidColorBrush check, $"{label}: the mark has a fill and a check.");
            var ratio = Tereditor.Checks.Design.ThemeGates.Contrast(((ISolidColorBrush)((Border)mark.Child!).Background!).Color, ((ISolidColorBrush)mark.Background!).Color);
            Require(ratio >= 3, $"{label}: the check reads at {ratio:0.0}:1 on its fill, under 3:1.");
        }
        var terminal = Find<ContentControl>(view, "ModeTerminalMark");
        Require(terminal.Content is Border { Background: ISolidColorBrush shown, Child: Border { Background: ISolidColorBrush tick } } &&
            Tereditor.Checks.Design.ThemeGates.Contrast(tick.Color, shown.Color) >= 3, $"{label}: the picked mode card's check reads at 3:1 or more.");
    }

    private static PluginRosterEntry[] Roster() =>
    [
        Entry("claude-code", "Claude Code", PluginCategories.Agents),
        Entry("pi", "Pi", PluginCategories.Agents, support: PluginSupportLevels.Early),
        Entry("codex", "Codex", PluginCategories.Agents),
        Entry("omp", "omp", PluginCategories.Agents, support: PluginSupportLevels.Early),
        Entry("lsp-python", "Python language server", PluginCategories.Python),
        Entry("env-python", "Python environments", PluginCategories.Python),
        Entry("lsp-rust", "Rust language server", PluginCategories.Rust),
        Entry("spec-dialect", "Specs", PluginCategories.Documents),
        Entry("visualize", "Visualize", PluginCategories.Documents, dependsOn: ["spec-dialect"]),
        Entry("tailscale", "Tailscale", PluginCategories.Integrations),
        Entry("discord", "Discord", PluginCategories.Integrations),
        Entry("windows-only", "Windows only", PluginCategories.Integrations, PluginStatus.Refused)
    ];

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        var fresh = HostStateStore.FreshOnboardingDone;
        // This check is about a fresh profile: its stores start with the guide not done, unlike the rest of the harness.
        HostStateStore.FreshOnboardingDone = false;
        var original = Ui.Theme;
        try
        {
            Flow(Path.Combine(root, "flow"));
            Stored(Path.Combine(root, "stored"));
            Later(Path.Combine(root, "later"));
            DescriptionRows();
            Renders(Path.Combine(root, "renders"));
        }
        finally
        {
            HostStateStore.FreshOnboardingDone = fresh;
            Ui.Apply(original);
        }
        Console.WriteLine("PASS onboarding: shown once on a fresh host after the window is idle; each step's choice reaches host state; plugins as Settings turns them; no permission request or download without a click; Back, Mod+Enter, narrow width");
    }

    private sealed record Rig(Workbench Workbench, WorkbenchWindow Window, FakePluginHost Host, RecordingNotifier Notifier, HostStateStore Store) : IDisposable
    {
        public void Dispose() { Window.Close(); Workbench.Dispose(); }
    }

    private static Rig Open(string directory, ProfileStore? reuse = null, HostStateStore? store = null, PluginRosterEntry[]? roster = null)
    {
        Directory.CreateDirectory(directory);
        var profile = reuse ?? new ProfileStore(Path.Combine(directory, "profile"));
        store ??= profile.OpenState();
        var host = new FakePluginHost(new LocalStateAdapter(store), store.Current, roster ?? Roster());
        var notifier = new RecordingNotifier();
        var workbench = new Workbench(profile, new SharedState(host, profile.Data.Preferences), E2eTerminals.Plain, false, () => new LocalProjectAdapter(new ProjectServices(directory, store)), host)
        { Notifier = notifier };
        var window = workbench.Open(profile.Data.Windows[0], "");
        window.Width = 1280; window.Height = 860;
        window.Show();
        return new(workbench, window, host, notifier, store);
    }

    private static T Find<T>(Control scope, string name) where T : Control =>
        scope.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name) ??
        scope.GetLogicalDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(Button button)
    {
        Require(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{button.Name} can be pressed.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Toggle(Switch control)
    {
        Require(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, $"{control.Name} can be switched.");
        // The switch asks for the next state; the owner applies it when the host answers.
        control.Request(control.IsChecked != true);
        Dispatcher.UIThread.RunJobs();
    }

    private static void ModEnter(Window window)
    {
        var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPress(Key.Enter, modifier, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, modifier, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static HostState WithModes(HostState current, string? claudeMode, string? piPresentation, string defaultAgent = "")
    {
        var settings = new Dictionary<string, JsonElement>();
        if (claudeMode is not null) settings["claude-code"] = JsonDocument.Parse($"{{\"mode\":\"{claudeMode}\"}}").RootElement.Clone();
        if (piPresentation is not null) settings["pi"] = JsonDocument.Parse($"{{\"presentation\":\"{piPresentation}\"}}").RootElement.Clone();
        return current with { PluginSettings = settings, Settings = current.Settings with { DefaultAgent = defaultAgent } };
    }

    private static bool On(HostState state, string id) => state.Plugins.First(entry => entry.Id == id).Status != PluginStatus.Disabled;

    private static string? Member(HostState state, string plugin, string member) =>
        state.PluginSettings.TryGetValue(plugin, out var space) && space.ValueKind == JsonValueKind.Object && space.TryGetProperty(member, out var value) ? value.GetString() : null;

    private static void Flow(string directory)
    {
        using var rig = Open(directory);
        var (workbench, window, host, notifier, _) = rig;
        var state = workbench.State;
        E2eWorkspace.Until(() => window.OpenOnboarding is not null);
        var view = window.OpenOnboarding!;
        Require(!state.Current.Settings.OnboardingDone && view.Step == 0, "A fresh host shows the guide on its first step once the window is idle.");
        Require(view.Mode == OnboardingView.Terminal && Find<Button>(view, "ModeTerminal").Classes.Contains("selected") && !Find<Button>(view, "ModeChat").Classes.Contains("selected"),
            "Terminal, Claude Code's own default, starts selected on a fresh profile.");
        Require(Avalonia.Automation.AutomationProperties.GetName(Find<Button>(view, "ModeTerminal"))?.EndsWith("Selected.", StringComparison.Ordinal) == true &&
            Avalonia.Automation.AutomationProperties.GetName(Find<Button>(view, "ModeChat"))?.Contains("Selected", StringComparison.Ordinal) == false,
            "A screen reader hears which card is selected.");
        Require(!view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible && (text.Text ?? "").Contains("recommend", StringComparison.OrdinalIgnoreCase)) &&
            !Avalonia.Automation.AutomationProperties.GetName(Find<Button>(view, "ModeChat"))!.Contains("recommend", StringComparison.OrdinalIgnoreCase),
            "Step 1 does not call either card recommended.");
        Require(OnboardingView.CurrentMode(WithModes(state.Current, null, null)) == OnboardingView.Terminal &&
            OnboardingView.CurrentMode(WithModes(state.Current, "terminal", null)) == OnboardingView.Terminal &&
            OnboardingView.CurrentMode(WithModes(state.Current, "chat", null)) == OnboardingView.Chat &&
            OnboardingView.CurrentMode(WithModes(state.Current, "chat", "terminal")) == OnboardingView.Chat &&
            OnboardingView.CurrentMode(WithModes(state.Current, null, "chat", "pi")) == OnboardingView.Chat &&
            OnboardingView.CurrentMode(WithModes(state.Current, null, null, "pi")) == OnboardingView.Chat &&
            OnboardingView.CurrentMode(WithModes(state.Current, null, "terminal", "pi")) == OnboardingView.Terminal &&
            OnboardingView.CurrentMode(WithModes(state.Current, "chat", "terminal", "pi")) == OnboardingView.Terminal,
            "The selected card is Claude Code's stored mode or its default, terminal; Pi's presentation counts only when Pi is the default agent.");
        E2eWorkspace.Until(() => TopLevel.GetTopLevel(view)?.FocusManager?.GetFocusedElement() == Find<Button>(view, "ModeTerminal"));
        Require(notifier.Requests == 0 && host.Calls.Count == 0 && !Find<Button>(view, "OnboardingBack").IsVisible,
            "Opening the guide asks the system for nothing and calls no plugin; the first step has no Back.");

        // Step 1: Continue with Terminal unchanged, by Mod+Enter, writes nothing.
        ModEnter(window);
        E2eWorkspace.Until(() => view.Step == 1);
        Require(Member(state.Current, "claude-code", "mode") is null && Member(state.Current, "pi", "presentation") is null,
            "Continue with the card unchanged writes nothing: a fresh profile keeps Claude Code's own default and Pi's unset presentation.");
        Require(Find<TextBlock>(view, "OpenInLabel").Text == "Terminal" &&
            view.GetVisualDescendants().OfType<StackPanel>().Any(group => group.Name == "AgentGroup_Terminal_agents") &&
            view.GetVisualDescendants().OfType<StackPanel>().Any(group => group.Name == "AgentGroup_Chat-only_agents") == false,
            "Step 2 groups the agents by terminal when agents open in a terminal; without ACP in the roster there is no chat-only group.");

        // Back keeps the choice; forward again by click.
        Press(Find<Button>(view, "OnboardingBack"));
        Require(view.Step == 0 && Find<Button>(view, "ModeTerminal").Classes.Contains("selected"), "Back returns to step 1 with the choice kept.");
        Press(Find<Button>(view, "ModeChat"));
        Require(Member(state.Current, "claude-code", "mode") is null, "Picking a card saves nothing before Continue.");
        Press(Find<Button>(view, "OnboardingContinue"));
        E2eWorkspace.Until(() => view.Step == 1 && Member(state.Current, "claude-code", "mode") == "chat" && Member(state.Current, "pi", "presentation") == "chat");
        E2eWorkspace.Until(() => view.GetVisualDescendants().OfType<StackPanel>().Any(group => group.Name == "AgentGroup_Chat_agents"));
        var terminalOnly = view.GetVisualDescendants().OfType<StackPanel>().Single(group => group.Name == "AgentGroup_Terminal_agents");
        Require(terminalOnly.GetVisualDescendants().OfType<Button>().Select(card => card.Name).Order().SequenceEqual(["AgentCard_codex", "AgentCard_omp"]) &&
            terminalOnly.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "No chat, so these open in a terminal."),
            "In chat mode Codex and omp sit under terminal agents, with the reason.");

        AgentStatuses(view);

        // Step 2: Codex. Nothing turns on until Continue.
        var codex = Find<Button>(view, "AgentCard_codex");
        Require(codex.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Picking it turns on its plugin when you continue."),
            "An agent whose plugin is off says picking it turns the plugin on.");
        Press(codex);
        Require(view.PickedAgent == "codex" && !On(state.Current, "codex") && state.Current.Settings.DefaultAgent == "", "Picking a card changes nothing on the host yet.");
        Press(Find<Button>(view, "OnboardingContinue"));
        E2eWorkspace.Until(() => view.Step == 2 && On(state.Current, "codex") && state.Current.Settings.DefaultAgent == "codex");
        Require(!On(state.Current, "claude-code") && !On(state.Current, "pi") && !On(state.Current, "omp"), "Only the picked agent's plugin turns on.");

        // Step 3: plugins.
        E2eWorkspace.Until(() => view.GetVisualDescendants().OfType<Switch>().Any(control => control.Name == "PluginSwitch_discord"));
        Require(!view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "PluginRow_windows-only"), "A plugin the host cannot run is left out.");
        var languages = Find<StackPanel>(view, "PluginLanguages");
        Require(!languages.IsVisible && Find<Button>(view, "PluginLanguagesToggle").IsVisible, "The languages start folded into one section.");
        var integrations = Find<StackPanel>(view, "PluginCategory_" + PluginCategories.Integrations);
        Require(!integrations.GetVisualDescendants().OfType<Switch>().Any(control => control.Name?.StartsWith("PluginCategorySwitch_", StringComparison.Ordinal) == true && control.IsVisible) &&
            Find<TextBlock>(view, "PluginNote_tailscale").IsEffectivelyVisible && Find<TextBlock>(view, "PluginNote_discord").IsEffectivelyVisible,
            "Integrations has no category switch, and Tailscale and Discord each say what turning them on does.");
        Require(Find<Button>(view, "PluginJump_" + PluginCategories.Integrations).IsVisible, "Integrations has its own jump button at the top.");
        Press(Find<Button>(view, "PluginJump_" + PluginCategories.Integrations));
        Require(Find<ScrollViewer>(view, "OnboardingBody").Offset.Y > 0, "The jump scrolls the card's list to Integrations.");
        var badges = view.GetVisualDescendants().OfType<TextBlock>().Count(text => text.Text == "Early support" && text.IsEffectivelyVisible);
        Require(badges >= 2, "Early plugins carry the early-support badge.");
        Require(Find<Switch>(view, "PluginSwitch_codex").IsChecked == true, "The switches start from the host's enabled state.");
        Toggle(Find<Switch>(view, "PluginSwitch_discord"));
        E2eWorkspace.Until(() => On(state.Current, "discord"));
        Require(!On(state.Current, "tailscale"), "Discord's own switch turns on Discord alone.");
        E2eWorkspace.Until(() => Find<Switch>(view, "PluginSwitch_discord").IsChecked == true);
        Press(Find<Button>(view, "PluginLanguagesToggle"));
        Require(languages.IsVisible, "The languages section opens.");
        Toggle(Find<Switch>(view, "PluginCategorySwitch_" + PluginCategories.Python));
        E2eWorkspace.Until(() => On(state.Current, "lsp-python") && On(state.Current, "env-python"));
        Require(!On(state.Current, "lsp-rust"), "A category switch turns on its own category only.");
        Toggle(Find<Switch>(view, "PluginCategorySwitch_" + PluginCategories.Python));
        E2eWorkspace.Until(() => !On(state.Current, "lsp-python") && !On(state.Current, "env-python"));
        // A dependency asks first, as Settings › Plugins does.
        Toggle(Find<Switch>(view, "PluginSwitch_visualize"));
        E2eWorkspace.Until(() => window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "PluginEnableDependencies" && button.IsEffectivelyVisible));
        Require(!On(state.Current, "visualize"), "Nothing turns on while the dependency question is open.");
        Press(window.GetVisualDescendants().OfType<Button>().First(button => button.Name == "PluginEnableDependencies"));
        E2eWorkspace.Until(() => On(state.Current, "visualize") && On(state.Current, "spec-dialect"));
        Require(window.OpenOnboarding == view, "The guide stays open under the dependency question.");

        PinnedChips(view, "step 3 wide");

        // Narrow: the cards stack and nothing passes the card's edge.
        window.Width = 560;
        E2eWorkspace.Until(() => view.Classes.Contains("narrow"));
        window.UpdateLayout();
        Fits(view, "step 3 narrow");
        PinnedChips(view, "step 3 narrow");

        // Step 4: no permission request until a click.
        window.Width = 1280;
        Press(Find<Button>(view, "OnboardingContinue"));
        E2eWorkspace.Until(() => view.Step == 3);
        Require(notifier.Requests == 0 && view.PermissionRequests == 0, "Reaching the notification step asks the system for nothing.");
        Require(Find<Switch>(view, "OnboardingNotifications").IsChecked == state.Current.Settings.NotificationsEnabled, "The switches show the host's notification settings.");
        Press(Find<Button>(view, "NotificationsAllow"));
        Require(notifier.Requests == 1, "Allow asks the system once.");
        Press(Find<Button>(view, "NotificationsTest"));
        Require(notifier.Shown.Count == 1, "Send test notification sends one through the notifier.");
        Toggle(Find<Switch>(view, "OnboardingTerminalNotifications"));
        E2eWorkspace.Until(() => !state.Current.Settings.TerminalNotificationsEnabled);
        Require(notifier.Requests == 1, "Turning a switch off asks nothing.");
        Require(!host.Calls.Any(call => call.Method.Contains("download", StringComparison.OrdinalIgnoreCase) || call.Method.Contains("install", StringComparison.OrdinalIgnoreCase)),
            "No plugin was asked to download or install anything: " + string.Join(", ", host.Calls.Select(call => call.Method)));
        ModEnter(window);
        E2eWorkspace.Until(() => window.OpenOnboarding is null && state.Current.Settings.OnboardingDone);
    }

    // Every visible control inside the card lies within its bounds.
    private static void Fits(OnboardingView view, string where)
    {
        var card = Find<Border>(view, "OnboardingCard");
        var body = Find<ScrollViewer>(view, "OnboardingBody");
        foreach (var control in card.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible && control.Bounds.Width > 0))
        {
            if (control.TranslatePoint(default, card) is not { } origin) continue;
            var right = origin.X + control.Bounds.Width;
            Require(origin.X >= -0.5 && right <= card.Bounds.Width + 0.5,
                $"{where}: {control.GetType().Name} {control.Name} spans {origin.X:0.#}..{right:0.#} past the card's width {card.Bounds.Width:0.#}.");
        }
        Require(body.Extent.Width <= body.Viewport.Width + 0.5, $"{where}: the card scrolls sideways ({body.Extent.Width:0.#} > {body.Viewport.Width:0.#}).");
        var next = Find<Button>(view, "OnboardingContinue");
        Require(next.TranslatePoint(new Point(next.Bounds.Width, next.Bounds.Height), card) is { } corner && corner.X <= card.Bounds.Width && corner.Y <= card.Bounds.Height,
            $"{where}: Continue lies inside the card.");
    }

    /// <summary>A profile whose Claude Code mode is already stored: the guide starts on it, and Continue unchanged writes nothing.</summary>
    private static void Stored(string directory)
    {
        foreach (var (claudeMode, expected) in new[] { ("chat", OnboardingView.Chat), ("terminal", OnboardingView.Terminal) })
        {
            var dir = Path.Combine(directory, claudeMode);
            using var rig = Open(dir);
            var state = rig.Workbench.State;
            E2eWorkspace.Until(() => rig.Window.OpenOnboarding is not null);
            // The guide reads the host's mode when it opens, so the stored choice is made first, then the guide is closed and opened by hand.
            _ = state.ChangeAsync(HostStateChange.PluginSettings("claude-code", $$"""{"mode":"{{claudeMode}}"}"""));
            E2eWorkspace.Until(() => Member(state.Current, "claude-code", "mode") == claudeMode);
            rig.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            rig.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            E2eWorkspace.Until(() => rig.Window.OpenOnboarding is null);
            rig.Window.ShowOnboarding();
            var view = rig.Window.OpenOnboarding!;
            Require(view.Mode == expected && Find<Button>(view, expected == OnboardingView.Chat ? "ModeChat" : "ModeTerminal").Classes.Contains("selected"),
                $"A stored Claude Code mode of {claudeMode} starts the guide on {expected}.");
            Press(Find<Button>(view, "OnboardingContinue"));
            E2eWorkspace.Until(() => view.Step == 1);
            Require(Member(state.Current, "claude-code", "mode") == claudeMode && Member(state.Current, "pi", "presentation") is null,
                $"Continue with the stored {claudeMode} unchanged keeps Claude Code's mode and writes no Pi presentation.");
        }
    }

    private static void Later(string directory)
    {
        Directory.CreateDirectory(directory);
        var profile = new ProfileStore(Path.Combine(directory, "profile"));
        var store = profile.OpenState();
        using (var rig = Open(directory, profile, store))
        {
            E2eWorkspace.Until(() => rig.Window.OpenOnboarding is not null);
            Press(Find<Button>(rig.Window.OpenOnboarding!, "OnboardingLater"));
            E2eWorkspace.Until(() => rig.Window.OpenOnboarding is null && rig.Workbench.State.Current.Settings.OnboardingDone);
            Require(rig.Notifier.Requests == 0 && rig.Host.Calls.Count == 0, "Set up later asks nothing and calls no plugin.");
        }
        Require(new HostStateStore(Path.Combine(directory, "profile")).Current.Settings.OnboardingDone, "Set up later persists in the host's state file.");
        using (var again = Open(directory, profile, store))
        {
            E2eWorkspace.Until(() => again.Window.IsVisible && again.Workbench.State.Connected && again.Workbench.State.Supports(HostProtocol.Onboarding));
            E2eWorkspace.Settle(400);
            Require(again.Window.OpenOnboarding is null, "After Set up later a new window does not offer the guide again.");
            // Escape on a guide opened by hand puts it off the same way.
            again.Window.ShowOnboarding();
            var view = again.Window.OpenOnboarding!;
            Dispatcher.UIThread.RunJobs();
            again.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            again.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            E2eWorkspace.Until(() => again.Window.OpenOnboarding is null);
            Require(view.Step == 0, "Escape closes the guide.");
        }
    }

    private static void Renders(string directory)
    {
        foreach (var theme in new[] { "light", "dark" })
        {
            using var rig = Open(Path.Combine(directory, theme), roster: BuiltinRoster());
            // The window applies the host's theme, so a render's theme is a host setting.
            _ = rig.Workbench.State.ChangeAsync(HostStateChange.Setting("theme-mode", "fixed"), HostStateChange.Setting("theme", theme));
            E2eWorkspace.Until(() => rig.Workbench.State.Current.Settings.Theme == theme && Ui.Theme.IsLight == (theme == "light"));
            E2eWorkspace.Until(() => rig.Window.OpenOnboarding is not null);
            var view = rig.Window.OpenOnboarding!;
            E2eWorkspace.Settle(200);
            for (var step = 0; step < OnboardingView.StepCount; step++)
            {
                E2eWorkspace.Until(() => view.Step == step);
                if (step == 1) E2eWorkspace.Settle(300);
                rig.Window.UpdateLayout();
                Fits(view, $"step {step + 1} {theme}");
                if (step == 0) MarkContrast(view, theme);
                Save(rig.Window, $"step{step + 1}-{theme}");
                if (step == 2)
                {
                    PinnedChips(view, $"step 3 {theme}");
                    Fits(view, $"step 3 scrolled {theme}");
                    Save(rig.Window, $"step3-scrolled-{theme}");
                    view.FindControl<ScrollViewer>("OnboardingBody")!.Offset = default;
                    rig.Window.Width = 560;
                    E2eWorkspace.Until(() => view.Classes.Contains("narrow"));
                    rig.Window.UpdateLayout();
                    Fits(view, $"step 3 narrow {theme}");
                    Save(rig.Window, $"step3-narrow-{theme}");
                    Press(Find<Button>(view, "PluginLanguagesToggle"));
                    rig.Window.UpdateLayout();
                    Fits(view, $"step 3 narrow languages {theme}");
                    Save(rig.Window, $"step3-narrow-languages-{theme}");
                    PinnedChips(view, $"step 3 narrow {theme}");
                    Fits(view, $"step 3 narrow scrolled {theme}");
                    Save(rig.Window, $"step3-narrow-scrolled-{theme}");
                    rig.Window.Width = 1280;
                    E2eWorkspace.Until(() => !view.Classes.Contains("narrow"));
                }
                if (step < OnboardingView.StepCount - 1) Press(Find<Button>(view, "OnboardingContinue"));
            }
        }
    }

    private static void Save(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        var path = CheckRoot.Artifact("onboarding", name + ".png");
        frame?.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }
}