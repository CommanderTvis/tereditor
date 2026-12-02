using System.Text.Json;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Notifications;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI.Panels;

/// <summary>
/// The first-run guide: four steps in one card over the workbench. 1 chooses where new agents open (each agent plugin's own chat or
/// terminal setting), 2 the default agent (host setting <c>default-agent</c>), 3 the plugins, by category, 4 notifications. Set up later,
/// Escape and Finish all set the host's <c>onboarding-done</c> flag. Steps 1 and 2 save on Continue; plugin and notification switches
/// save as they are turned, through the same host changes as Settings. Every change goes to the host off the UI thread and the card
/// follows the host's broadcasts; nothing is downloaded, installed or started by the guide itself.
/// </summary>
internal sealed partial class OnboardingView : UserControl
{
    public const double PreferredWidth = 960, PreferredHeight = 760;
    /// <summary>Below this width the choice cards stack and the margins shrink.</summary>
    public const double NarrowWidth = 680;
    public const int StepCount = 4;
    public const string Chat = "chat", Terminal = "terminal";

    private readonly WorkbenchWindow window;
    private readonly SharedState state;
    private readonly PluginRegistry registry;
    private readonly IDesktopNotifier? notifier;
    private readonly bool remote;
    private readonly CancellationTokenSource lifetime = new();
    private int step;
    private string mode;
    /// <summary>The card that started selected; Continue with it unchanged writes nothing.</summary>
    private readonly string initialMode;
    private string? agent;
    private bool agentPicked;
    private bool narrow;
    private bool closed;

    /// <summary>Raised once when the guide closes, finished or put off.</summary>
    public event Action? Closed;

    /// <summary>The step shown, from 0.</summary>
    public int Step => step;

    /// <summary>Where new agents open as chosen on step 1: <see cref="Chat"/> or <see cref="Terminal"/>.</summary>
    public string Mode => mode;

    /// <summary>The agent picked on step 2 (a plugin id), or null.</summary>
    public string? PickedAgent => agent;

    internal OnboardingView(WorkbenchWindow window, SharedState state, PluginRegistry registry, IDesktopNotifier? notifier, bool remote)
    {
        this.window = window; this.state = state; this.registry = registry; this.notifier = notifier; this.remote = remote;
        AvaloniaXamlLoader.Load(this);
        Name = "Onboarding";
        mode = initialMode = CurrentMode(state.Current);
        agent = state.Current.Settings.DefaultAgent is { Length: > 0 } chosen ? chosen : null;
        this.FindControl<ContentControl>("OnboardingFrog")!.Content = Ui.Icon("brand", Ui.Accent, 28);
        this.FindControl<ContentControl>("ModeChatIcon")!.Content = Ui.Icon("chat", Ui.TextBrush, 18);
        this.FindControl<ContentControl>("ModeTerminalIcon")!.Content = Ui.Icon("terminal", Ui.TextBrush, 18);
        this.FindControl<ContentControl>("ChatPreviewFileIcon")!.Content = Ui.Icon("fileDiff", Ui.Muted, 12);
        this.FindControl<ContentControl>("ModeLaterIcon")!.Content = Ui.Icon("refresh", Ui.Muted, 14);
        this.FindControl<ContentControl>("OnboardingBackIcon")!.Content = Ui.Icon("arrowLeft", Ui.TextBrush, 14);
        this.FindControl<ContentControl>("AllowIcon")!.Content = Ui.Icon("bell", Ui.TextBrush, 18);
        this.FindControl<TextBlock>("OnboardingContinueChord")!.Text = OperatingSystem.IsMacOS() ? "⌘ ↵" : "Ctrl ↵";
        this.FindControl<TextBlock>("ModeChatNote")!.Text = "Claude Code, Pi and ACP agents open in a chat. Agents without one, such as Codex and omp, open in a terminal.";
        this.FindControl<TextBlock>("ModeTerminalNote")!.Text = "Claude Code, Pi, Codex and omp open in a terminal. ACP agents have no terminal, so they still open in a chat.";
        this.FindControl<TextBlock>("ModeLater")!.Text = "Not a permanent choice. Change it any time in Settings › Claude Code and Settings › Pi.";

        Button("ModeChat").Click += (_, _) => PickMode(Chat);
        Button("ModeTerminal").Click += (_, _) => PickMode(Terminal);
        Button("OnboardingLater").Click += (_, _) => SetUpLater();
        Button("OnboardingBack").Click += (_, _) => GoBack();
        Button("OnboardingContinue").Click += (_, _) => _ = ContinueAsync();
        AddHandler(KeyDownEvent, ChordDown, RoutingStrategies.Tunnel);
        WireNotifications();
        state.Changed += HostChanged;
        DetachedFromVisualTree += (_, _) => { state.Changed -= HostChanged; lifetime.Cancel(); };
        SizeChanged += (_, args) => ApplyWidth(args.NewSize.Width);
        this.FindControl<ScrollViewer>("OnboardingBody")!.ScrollChanged += (_, _) => MarkCurrentCategory();
        _ = DetectAgentsAsync();
        ShowStep(0);
    }

    private Button Button(string name) => this.FindControl<Button>(name)!;

    /// <summary>Puts the guide off: the host remembers it, and it is not offered again.</summary>
    public void SetUpLater()
    {
        if (closed) return;
        _ = MarkDoneAsync();
        Close();
    }

    private void Close()
    {
        if (closed) return;
        closed = true;
        Closed?.Invoke();
    }

    // Set up later closes the card at once; the flag's write must outlive the card, so it does not take the card's lifetime.
    private async Task MarkDoneAsync()
    {
        if (!state.Supports(HostProtocol.Onboarding) || state.Current.Settings.OnboardingDone) return;
        try { await Task.Run(() => state.ChangeAsync(HostStateChange.Setting("onboarding-done", "true"))); }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            if (!closed) ShowError("The host could not save this change: " + failure.Message);
            else Console.Error.WriteLine("Could not save that the setup guide was done: " + failure.Message);
        }
    }

    /// <summary>Mod+Enter continues from anywhere in the card, before a focused button takes Enter for itself.</summary>
    private void ChordDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
        e.Handled = true;
        _ = ContinueAsync();
    }

    private void GoBack()
    {
        if (step > 0) ShowStep(step - 1);
    }

    private bool continuing;

    /// <summary>Saves the shown step's choice, then moves on; on the last step it finishes.</summary>
    public async Task ContinueAsync()
    {
        if (continuing || closed) return;
        continuing = true;
        try
        {
            switch (step)
            {
                case 0 when !await SaveModeAsync(): return;
                case 1 when !await SaveAgentAsync(): return;
            }
            if (step < StepCount - 1) { ShowStep(step + 1); return; }
            await MarkDoneAsync();
            Close();
        }
        finally { continuing = false; }
    }

    private void ShowStep(int next)
    {
        step = next;
        string[] names = ["StepAgentsOpen", "StepDefaultAgent", "StepPlugins", "StepNotifications"];
        for (var index = 0; index < names.Length; index++) this.FindControl<Control>(names[index])!.IsVisible = index == step;
        this.FindControl<Control>("PluginJumpBar")!.IsVisible = step == 2;
        var bars = this.FindControl<StackPanel>("OnboardingProgress")!.Children;
        for (var index = 0; index < bars.Count; index++)
        {
            bars[index].Classes.Set("done", index < step);
            bars[index].Classes.Set("current", index == step);
        }
        var count = this.FindControl<TextBlock>("OnboardingStepCount")!;
        count.Text = $"{step + 1} of {StepCount}";
        AutomationProperties.SetName(count, $"Step {step + 1} of {StepCount}");
        var (eyebrow, heading, explainer) = step switch
        {
            0 => ("Welcome to tereditor", "How do you want to work with agents?", "Pick where new agents open."),
            1 => ("Agents", "Pick your default agent", mode == Chat
                ? "Pick a chat agent. Agents without a chat open in a terminal instead."
                : "Pick the agent you start most. Each one opens in its own terminal."),
            2 => ("Plugins", "Choose your plugins", "Turn on what you use. Switches save at once, and you can change them later in Settings › Plugins."),
            _ => ("Notifications", "Set up notifications", "tereditor tells you when an agent is done or needs you.")
        };
        this.FindControl<TextBlock>("OnboardingEyebrow")!.Text = eyebrow.ToUpperInvariant();
        this.FindControl<TextBlock>("OnboardingHeading")!.Text = heading;
        this.FindControl<TextBlock>("OnboardingExplainer")!.Text = explainer;
        Button("OnboardingBack").IsVisible = step > 0;
        this.FindControl<TextBlock>("OnboardingContinueLabel")!.Text = step == StepCount - 1 ? "Finish" : "Continue";
        AutomationProperties.SetName(Button("OnboardingContinue"), (step == StepCount - 1 ? "Finish" : "Continue") + (OperatingSystem.IsMacOS() ? " (Command Enter)" : " (Control Enter)"));
        ShowError(null);
        switch (step)
        {
            case 0: RenderModes(); break;
            case 1: RenderAgents(); break;
            case 2: RenderPlugins(); break;
            default: RefreshNotifications(); break;
        }
        this.FindControl<ScrollViewer>("OnboardingBody")!.Offset = default;
        // Focus lands on the step's choice once it is laid out, so the keyboard starts there.
        // It runs after the overlay focuses its surface (Input priority), so the step keeps the focus.
        Dispatcher.UIThread.Post(FocusStep, DispatcherPriority.Background);
    }

    private void FocusStep()
    {
        if (closed) return;
        Control? target = step switch
        {
            0 => Button(mode == Chat ? "ModeChat" : "ModeTerminal"),
            1 => this.FindControl<StackPanel>("AgentGroups")!.GetVisualDescendants().OfType<Button>().FirstOrDefault(card => card.Classes.Contains("selected"))
                 ?? this.FindControl<StackPanel>("AgentGroups")!.GetVisualDescendants().OfType<Button>().FirstOrDefault(card => card.IsEffectivelyEnabled),
            2 => this.FindControl<WrapPanel>("PluginJumps")!.Children.OfType<Button>().FirstOrDefault(),
            _ => Button("NotificationsAllow") is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } allow ? allow : null
        };
        (target ?? Button("OnboardingContinue")).Focus(NavigationMethod.Tab);
    }

    private void ShowError(string? text)
    {
        var error = this.FindControl<TextBlock>("OnboardingError")!;
        error.Text = text;
        error.IsVisible = text is { Length: > 0 };
    }

    /// <summary>Sends changes to the host off the UI thread; the card follows the broadcast. Returns whether the host took them.</summary>
    private async Task<bool> Share(params HostStateChange[] changes)
    {
        try
        {
            await Task.Run(() => state.ChangeAsync(changes), lifetime.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception failure)
        {
            if (!closed) ShowError("The host could not save this change: " + failure.Message);
            return false;
        }
    }

    private void HostChanged(HostState previous, HostState next)
    {
        if (closed) return;
        if (step == 1 && (!previous.Plugins.SequenceEqual(next.Plugins) || previous.Settings.DefaultAgent != next.Settings.DefaultAgent)) RenderAgents();
        if (step == 2 && !previous.Plugins.SequenceEqual(next.Plugins)) RenderPlugins();
        if (previous.Settings.NotificationsEnabled != next.Settings.NotificationsEnabled || previous.Settings.TerminalNotificationsEnabled != next.Settings.TerminalNotificationsEnabled)
            RefreshNotifications();
    }

    private void ApplyWidth(double width)
    {
        var next = width > 0 && width < NarrowWidth;
        if (next == narrow && IsInitializedLayout) return;
        narrow = next;
        IsInitializedLayout = true;
        Classes.Set("narrow", narrow);
        var side = narrow ? 24 : 40;
        this.FindControl<StackPanel>("OnboardingTop")!.Margin = new Thickness(side, 24, side, 0);
        this.FindControl<Panel>("OnboardingSteps")!.Margin = new Thickness(side, 0, side, 24);
        this.FindControl<Border>("OnboardingFooter")!.Margin = new Thickness(side, 0);
        // Side by side when there is room; stacked in a narrow window.
        var cards = this.FindControl<Grid>("ModeCards")!;
        cards.ColumnDefinitions = narrow ? new ColumnDefinitions("*") : new ColumnDefinitions("*,16,*");
        Grid.SetColumn(Button("ModeChat"), 0); Grid.SetRow(Button("ModeChat"), 0);
        Grid.SetColumn(Button("ModeTerminal"), narrow ? 0 : 2); Grid.SetRow(Button("ModeTerminal"), narrow ? 2 : 0);
        cards.RowDefinitions = narrow ? new RowDefinitions("Auto,16,Auto") : new RowDefinitions("Auto");
        var allow = this.FindControl<StackPanel>("AllowActions")!;
        Grid.SetColumn(allow, narrow ? 1 : 2); Grid.SetRow(allow, narrow ? 1 : 0);
        allow.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
        if (step == 1) RenderAgents();
        if (step == 2) RenderPlugins();
    }

    private bool IsInitializedLayout { get; set; }

    // Step 1 ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The card that starts selected: what new agents do now. Claude Code's stored <c>mode</c>, else Claude Code's own default,
    /// terminal. Pi's <c>presentation</c> (default chat) decides only when Pi is the default agent (<c>default-agent</c>).
    /// Both cards are equal; this only picks which one starts selected.
    /// </summary>
    internal static string CurrentMode(HostState current)
    {
        if (current.Settings.DefaultAgent == "pi") return Member(current, "pi", "presentation") is "terminal" ? Terminal : Chat;
        return Member(current, "claude-code", "mode") is "chat" ? Chat : Terminal;
    }

    private static string? Member(HostState current, string plugin, string member) =>
        current.PluginSettings.TryGetValue(plugin, out var space) && space.ValueKind == JsonValueKind.Object &&
        space.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void PickMode(string next)
    {
        mode = next;
        RenderModes();
    }

    private void RenderModes()
    {
        foreach (var (name, value, label) in new[]
        {
            ("ModeChat", Chat, "Chat. Agents reply in a chat, with rendered messages and diffs."),
            ("ModeTerminal", Terminal, "Terminal. Each agent's own command line, exactly as it ships.")
        })
        {
            var picked = mode == value;
            Button(name).Classes.Set("selected", picked);
            this.FindControl<ContentControl>(name + "Mark")!.Content = Mark(picked);
            AutomationProperties.SetName(Button(name), label + (picked ? " Selected." : ""));
        }
    }

    /// <summary>
    /// A filled check for the picked card, an empty ring for the others. The fill is the primary button's solid fill, the one the
    /// on-accent check color is held to 4.5:1 against; the plain accent can sit too close to that check color to read.
    /// </summary>
    internal static Control Mark(bool picked) => new Border
    {
        Width = 20,
        Height = 20,
        CornerRadius = new(10),
        Background = picked ? Ui.PrimaryFill : Avalonia.Media.Brushes.Transparent,
        BorderBrush = picked ? Ui.PrimaryFill : Ui.ControlBorderActive,
        BorderThickness = new(picked ? 0 : 1.5),
        Child = picked ? Ui.Icon("check", Ui.OnPrimary, 14) : null
    };

    /// <summary>
    /// Writes the choice into each agent plugin that has one: Claude Code's <c>mode</c> and Pi's <c>presentation</c>. Codex and omp
    /// always open in a terminal and ACP always in a chat, so they have nothing to write.
    /// </summary>
    private async Task<bool> SaveModeAsync()
    {
        // Continue with the card the guide started on writes nothing, so settings the user did not change stay as they are.
        if (mode == initialMode) return true;
        var changes = new List<HostStateChange>();
        if (Member(state.Current, "claude-code", "mode") != mode) changes.Add(HostStateChange.PluginSettings("claude-code", $$"""{"mode":"{{mode}}"}"""));
        if (Member(state.Current, "pi", "presentation") != mode) changes.Add(HostStateChange.PluginSettings("pi", $$"""{"presentation":"{{mode}}"}"""));
        return changes.Count == 0 || await Share([.. changes]);
    }
}