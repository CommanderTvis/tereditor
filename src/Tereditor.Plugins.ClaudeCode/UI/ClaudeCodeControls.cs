using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>Settings › Claude Code: the launch command, the agent-view switch and the system prompt switch.</summary>
internal sealed partial class ClaudeCodeSettingsSection : UserControl
{
    private readonly IPluginUIContext context;
    private readonly TextBox command;
    private readonly AutoCompleteBox model;
    private readonly EffortPicker effort;
    private readonly PresentationChoice mode;
    private readonly ComboBox permissionMode;
    private readonly TextBlock permissionNote;
    private readonly ComboBox advisor;
    private readonly ComboBox agentTeams;
    private readonly TextBlock agentTeamsNote;
    private readonly CheckBox chrome;
    private readonly CheckBox codeMode;
    private readonly TextBlock codeModeNote;
    private readonly CheckBox debugMode;
    private readonly CheckBox agentView;
    private readonly CheckBox systemPrompt;
    private bool applying;

    public ClaudeCodeSettingsSection(IPluginUIContext context)
    {
        AvaloniaXamlLoader.Load(this);
        this.context = context;
        this.FindControl<StackPanel>("ModelSourceHost")!.Children.Add(UiSlots.ModelSourceView(context, ClaudeCodeContract.Id));
        command = this.FindControl<TextBox>("ClaudeCommandInput")!;
        model = this.FindControl<AutoCompleteBox>("ClaudeDefaultModel")!;
        model.ItemsSource = ClaudeLaunch.BasicModels;
        model.GotFocus += (_, _) => model.IsDropDownOpen = true;
        model.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, _) => model.IsDropDownOpen = true, handledEventsToo: true);
        model.ItemTemplate = new FuncDataTemplate<string>((id, _) => id is null ? null : new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = id, FontFamily = Ui.CodeFont },
                new TextBlock { Text = ClaudeLaunch.ModelSuggestions.FirstOrDefault(suggestion => suggestion.Id == id)?.Description, Foreground = Ui.Muted }
            }
        });
        mode = new PresentationChoice(this.FindControl<OptionCards>("ClaudeMode")!, "Use the chat view with history, attachments and review.");
        mode.Chosen += chat => Update(settings => settings with { Mode = chat ? ClaudeCodeMode.Chat : ClaudeCodeMode.Terminal }, "Couldn't change how Claude Code is presented");
        effort = this.FindControl<EffortPicker>("ClaudeEffort")!;
        effort.SetLevels([new("", "Default", "Use Claude Code's own setting."), .. ClaudeValues.EffortLevels.Select(level => new EffortLevel(level, level))], null);
        void SaveModel()
        {
            var value = model.Text?.Trim() ?? "";
            model.Text = value;
            if (value != context.Settings<ClaudeCodeSettings>().Model)
                Update(settings => settings with { Model = value }, "Couldn't change the default model");
        }
        model.LostFocus += (_, _) => SaveModel();
        model.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { SaveModel(); e.Handled = true; } };
        model.DropDownClosed += (_, _) => SaveModel();
        effort.Chosen += value =>
        {
            if (value != context.Settings<ClaudeCodeSettings>().Effort)
                Update(settings => settings with { Effort = value }, "Couldn't change the default effort");
        };
        permissionMode = this.FindControl<ComboBox>("ClaudePermissionMode")!;
        permissionNote = this.FindControl<TextBlock>("ClaudePermissionModeNote")!;
        FillPermissionModes(PermissionModeSource.Current, context.Settings<ClaudeCodeSettings>().PermissionMode);
        permissionMode.SelectionChanged += (_, _) =>
        {
            if (permissionMode.SelectedItem is ComboBoxItem { Tag: string value } && value != context.Settings<ClaudeCodeSettings>().PermissionMode)
                Update(settings => settings with { PermissionMode = value }, "Couldn't change the default permission mode");
        };
        advisor = this.FindControl<ComboBox>("ClaudeDefaultAdvisor")!;
        FillAdvisors(PermissionModeSource.Current);
        advisor.SelectionChanged += (_, _) =>
        {
            if (advisor.SelectedItem is ComboBoxItem { Tag: string value } && value != context.Settings<ClaudeCodeSettings>().Advisor)
                Update(settings => settings with { Advisor = value }, "Couldn't change the default advisor");
        };
        agentTeams = this.FindControl<ComboBox>("ClaudeAgentTeams")!;
        agentTeamsNote = this.FindControl<TextBlock>("ClaudeAgentTeamsNote")!;
        agentTeams.SelectionChanged += (_, _) =>
        {
            if (agentTeams.SelectedItem is ComboBoxItem { Tag: string value } && Enum.TryParse<ClaudeAgentTeams>(value, out var chosen) &&
                chosen != context.Settings<ClaudeCodeSettings>().AgentTeams)
                Update(settings => settings with { AgentTeams = chosen }, "Couldn't change the agent teams setting");
        };
        AttachedToVisualTree += async (_, _) => ShowAgentTeamsNote(await ClaudeAgentTeamsState.RefreshAsync(context));
        chrome = this.FindControl<CheckBox>("ClaudeChrome")!;
        chrome.IsCheckedChanged += (_, _) => Update(settings => settings with { Chrome = chrome.IsChecked == true }, "Couldn't change the Claude in Chrome setting");
        codeMode = this.FindControl<CheckBox>("ClaudeCodeMode")!;
        codeModeNote = this.FindControl<TextBlock>("ClaudeCodeModeNote")!;
        codeMode.IsCheckedChanged += (_, _) => Update(settings => settings with { CodeMode = codeMode.IsChecked == true }, "Couldn't change the code mode setting");
        debugMode = this.FindControl<CheckBox>("ClaudeDebugMode")!;
        debugMode.IsCheckedChanged += (_, _) => Update(settings => settings with { DebugMode = debugMode.IsChecked == true }, "Couldn't change the Debug mode setting");
        agentView = this.FindControl<CheckBox>("ClaudeDisableAgentView")!;
        systemPrompt = this.FindControl<CheckBox>("ClaudeAppendSystemPrompt")!;
        this.FindControl<Button>("ClaudeCommandBrowse")!.Click += (_, _) => _ = Browse();
        command.LostFocus += (_, _) => SaveCommand(command.Text ?? "");
        command.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { SaveCommand(command.Text ?? ""); e.Handled = true; } };
        agentView.IsCheckedChanged += (_, _) => Update(settings => settings with { DisableAgentView = agentView.IsChecked == true }, "Couldn't change the agent-view setting");
        systemPrompt.IsCheckedChanged += (_, _) => Update(settings => settings with { AppendSystemPrompt = systemPrompt.IsChecked == true }, "Couldn't change the system prompt setting");
        Show(context.Settings<ClaudeCodeSettings>());
        IDisposable? watch = null;
        AttachedToVisualTree += async (_, _) =>
        {
            var modes = await PermissionModeSource.RefreshAsync(context);
            applying = true;
            FillPermissionModes(modes, context.Settings<ClaudeCodeSettings>().PermissionMode);
            FillAdvisors(modes);
            ShowCodeMode(context.Settings<ClaudeCodeSettings>());
            advisor.SelectedItem = advisor.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, context.Settings<ClaudeCodeSettings>().Advisor));
            applying = false;
        };
        AttachedToVisualTree += (_, _) => watch ??= context.OnSettings<ClaudeCodeSettings>(Show);
        DetachedFromVisualTree += (_, _) => { watch?.Dispose(); watch = null; };
    }

    private void Show(ClaudeCodeSettings settings)
    {
        applying = true;
        command.Text = settings.Command;
        if (!model.IsKeyboardFocusWithin) model.Text = settings.Model;
        mode.Show(settings.Mode == ClaudeCodeMode.Chat);
        effort.Show(settings.Effort);
        if (!permissionMode.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, settings.PermissionMode)))
            FillPermissionModes(PermissionModeSource.Current, settings.PermissionMode);
        permissionMode.SelectedItem = permissionMode.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, settings.PermissionMode));
        ShowPermissionNote(settings.PermissionMode);
        advisor.SelectedItem = advisor.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, settings.Advisor ?? "")) ?? advisor.Items.OfType<ComboBoxItem>().First();
        agentTeams.SelectedItem = agentTeams.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, settings.AgentTeams.ToString()));
        chrome.IsChecked = settings.Chrome;
        ShowCodeMode(settings);
        debugMode.IsChecked = settings.DebugMode;
        agentView.IsChecked = settings.DisableAgentView;
        systemPrompt.IsChecked = settings.AppendSystemPrompt;
        applying = false;
    }

    private const string AgentTeamsText = "Agent teams are experimental in Claude Code. When on, tereditor turns them on for the sessions it starts. As terminals, each teammate opens beside the lead. The launcher's right-click menu can start one session with agent teams. Teams run only in terminals: Claude Code does not start teammates in a chat, so With agent teams opens a terminal even in Chat mode.";

    // What the user already set outside tereditor is named, and a host that cannot open teammates as terminals says so.
    private void ShowAgentTeamsNote(AgentTeamsProbe? probe)
    {
        var text = AgentTeamsText;
        if (probe?.EnabledBy is { } enabledBy) text += " Agent teams are already on in your setup (" + enabledBy + "); tereditor keeps that value.";
        if (probe is { TeammateTerminals: false }) text += " This host cannot open teammates as terminals, so they stay in the lead terminal.";
        agentTeamsNote.Text = text;
    }

    // Rebuilt in place from the modes the host's CLI lists; the caller holds `applying` so the rebuild saves nothing.
    private void FillPermissionModes(PermissionModesResult modes, string saved)
    {
        permissionMode.Items.Clear();
        permissionMode.Items.Add(new ComboBoxItem { Name = "ClaudePermissionMode_default", Content = PermissionModeSource.DefaultLabel(modes), Tag = "" });
        foreach (var mode in PermissionModeSource.Modes(modes, saved))
        {
            var item = new ComboBoxItem { Name = "ClaudePermissionMode_" + mode.Id, Content = PermissionModeSource.Label(mode), Tag = mode.Id };
            PermissionModeSource.Mark(item, mode);
            permissionMode.Items.Add(item);
        }
        permissionMode.SelectedItem = permissionMode.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, saved));
    }

    // A value the user's own launch command, environment or Claude settings already give is theirs: the switch shows it and cannot change it.
    private void ShowCodeMode(ClaudeCodeSettings settings)
    {
        var wasApplying = applying;
        applying = true;
        if (ClaudeLaunch.UserCodeMode(settings.Command, PermissionModeSource.Current) is { } own)
        {
            codeMode.IsChecked = own.On;
            codeMode.IsEnabled = false;
            codeModeNote.Text = $"Set to {(own.On ? "on" : "off")} by {own.Source}. Tereditor leaves it as it is.";
            codeModeNote.IsVisible = true;
        }
        else
        {
            codeMode.IsChecked = settings.CodeMode;
            codeMode.IsEnabled = true;
            codeModeNote.IsVisible = false;
        }
        applying = wasApplying;
    }

    // "None" names the advisor the user's own Claude settings choose, since it leaves the flag off and that one applies.
    private void FillAdvisors(PermissionModesResult modes)
    {
        advisor.Items.Clear();
        advisor.Items.Add(new ComboBoxItem
        {
            Name = "ClaudeAdvisor_none",
            Content = modes.ConfiguredAdvisor is { } configured ? $"None (Claude Code's default: {configured}, from ~/.claude/settings.json)" : "None",
            Tag = ""
        });
        foreach (var model in ClaudeLaunch.Advisors) advisor.Items.Add(new ComboBoxItem { Name = "ClaudeAdvisor_" + model.Id, Content = model.Label, Tag = model.Id });
    }

    private void ShowPermissionNote(string saved)
    {
        var dangerous = ClaudePermissionModes.IsDangerous(saved);
        permissionNote.Text = dangerous
            ? "Sessions skip all permission checks. Use this only in a sandbox with no internet access."
            : "Launch sessions with --permission-mode. The launcher's right-click menu overrides it for one run.";
        permissionNote.Foreground = dangerous ? Ui.Danger : Ui.Muted;
    }

    private void Update(Func<ClaudeCodeSettings, ClaudeCodeSettings> change, string failure)
    {
        if (applying) return;
        _ = Save(change(context.Settings<ClaudeCodeSettings>()), failure);
    }

    private async Task Save(ClaudeCodeSettings settings, string failure)
    {
        try { await context.UpdateSettingsAsync(settings); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Notify(PluginNotificationKind.Error, failure, ClaudeParts.ErrorText(error)); }
    }

    // Never persists blank: a value nobody can launch is worse than the one it replaces.
    private void SaveCommand(string next)
    {
        var normalized = next.Trim() is { Length: > 0 } text ? text : "claude";
        command.Text = normalized;
        if (applying || normalized == context.Settings<ClaudeCodeSettings>().Command) return;
        _ = Save(context.Settings<ClaudeCodeSettings>() with { Command = normalized }, "Couldn't change the Claude Code launch command");
    }

    private async Task Browse()
    {
        try
        {
            if (await context.PickFileAsync() is { Length: > 0 } path) SaveCommand(ClaudeLaunch.ShellQuotePath(path));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't open the file picker on the host", ClaudeParts.ErrorText(error));
        }
    }
}

/// <summary>
/// Starts Claude Code in a terminal of this group. A click runs the configured command; a right click offers the flags
/// that choose what this run is (continue, resume, teleport, a model) rather than how the CLI is invoked.
/// </summary>
internal static class ClaudeLauncherAction
{
    public static Control Create(IPluginUIContext context, ClaudeGlyph glyph, string workspaceId, string groupId, IChatClient? chat = null)
    {
        Control? anchor = null;
        // A null mode is the saved default; an empty one is Claude Code's own, so the flag is left off for this run.
        // Advisor: null is the saved one, empty none. Chrome: null follows the setting, a value overrides it for this run.
        // Code mode: null follows the setting, true starts this one session in code mode. A session picked up again keeps the mode it ran in.
        // Agent teams: null follows the setting, a value overrides it for this run (always in a terminal: a chat has no teammates).
        void Launch(string args = "", string? mode = null, string? advisor = null, bool? chrome = null, bool? codeMode = null, ClaudeAgentTeams? teams = null) =>
            _ = LaunchAsync(args, mode, advisor, chrome, codeMode, teams);
        async Task LaunchAsync(string args, string? mode, string? advisor, bool? chrome, bool? codeMode, ClaudeAgentTeams? teams)
        {
            var settings = context.Settings<ClaudeCodeSettings>();
            // Chat mode opens a conversation tab; presets a chat cannot honour (teleport, free-form flags) still start the terminal.
            if (settings.Mode == ClaudeCodeMode.Chat && chat is not null && teams is null && ChatLauncher.Handles(args))
            {
                _ = ChatLauncher.StartAsync(context, chat, workspaceId, args, mode ?? settings.PermissionMode, anchor!, advisor, chrome, codeMode);
                return;
            }
            // The newest session of the folder or a named one is looked up on the host (its file says how it ran); the picker's choice
            // is not known before it is made, so it takes the setting like a new session.
            var userSets = ClaudeLaunch.UserCodeMode(settings.Command, PermissionModeSource.Current) is not null;
            var launchMode = ClaudeLaunch.NewSessionCodeMode(codeMode, settings.CodeMode, userSets);
            if (ClaudeLaunch.ResumeTarget(args) is { } target)
            {
                try
                {
                    var found = await Task.Run(async () => await context.RequestAsync(ClaudeCodeContract.SessionMode, new SessionModeParams(workspaceId) { SessionId = target.Id }));
                    if (found.SessionId is not null) launchMode = found.CodeMode ?? false;
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
            var started = ClaudeLaunch.SessionCommand(settings.Command, args, settings.DisableAgentView, settings.AppendSystemPrompt,
                context.Host().HostPlatform, model: settings.Model, effort: settings.Effort, contributions: context.AgentLaunchContributions("claude"),
                sessionId: ClaudeLaunch.NewSessionId(args), permissionMode: mode ?? settings.PermissionMode, advisor: advisor ?? settings.Advisor, chrome: chrome ?? (settings.Chrome ? true : null), codeMode: launchMode,
                agentTeams: teams ?? settings.AgentTeams, teammateTerminals: ClaudeAgentTeamsState.TeammateTerminals);
            if (started.Length == 0) return;
            await context.OpenTerminalAsync(workspaceId, new TerminalOpenOptions { Command = started, GroupId = groupId });
        }
        var button = new Button
        {
            Name = "NewClaude",
            Content = glyph.Create(16),
            Width = 32,
            Height = 32,
            Padding = new Thickness(8),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        Ui.AsIconButton(button);
        anchor = button;
        Avalonia.Automation.AutomationProperties.SetName(button, "Start Claude Code");
        var menu = new ContextMenu { Name = "ClaudeLaunchMenu", Placement = PlacementMode.BottomEdgeAlignedLeft };
        // A touch screen has no right click: a tap opens the options, and the plain start is the first of them.
        if (OperatingSystem.IsAndroid())
        {
            button.Click += (_, _) => menu.Open(button);
            var plain = new MenuItem { Name = "ClaudeLaunch_default", Header = "Start Claude Code", Icon = glyph.Create(14) };
            plain.Click += (_, _) => Launch();
            menu.Items.Add(plain);
            menu.Items.Add(new Separator());
        }
        else
        {
            ToolTip.SetTip(button, "Start Claude Code (right-click for options)");
            button.Click += (_, _) => Launch();
        }
        for (var index = 0; index < ClaudeLaunch.Menu.Count; index++)
        {
            if (index > 0) menu.Items.Add(new Separator());
            foreach (var preset in ClaudeLaunch.Menu[index])
            {
                var item = new MenuItem { Name = "ClaudeLaunch_" + preset.Id, Header = preset.Label, Icon = preset.Model is not null ? glyph.Create(14) : preset.Icon is { } action ? ActionIcons.Create(action) : null };
                item.Click += (_, _) => Launch(preset.Args);
                menu.Items.Add(item);
            }
        }
        // This run's permission mode, from the modes the host's CLI lists; the default leaves Claude's own settings in charge.
        menu.Items.Add(new Separator());
        var permissions = new MenuItem { Name = "ClaudeLaunch_permission", Header = "Permission mode" };
        void FillPermissions(PermissionModesResult modes)
        {
            permissions.Items.Clear();
            var plain = new MenuItem { Name = "ClaudeLaunch_permission-default", Header = PermissionModeSource.DefaultLabel(modes) };
            plain.Click += (_, _) => Launch(mode: "");
            permissions.Items.Add(plain);
            foreach (var mode in PermissionModeSource.Modes(modes))
            {
                var item = new MenuItem { Name = "ClaudeLaunch_permission-" + mode.Id, Header = PermissionModeSource.Label(mode), Tag = mode.Id };
                PermissionModeSource.Mark(item, mode);
                item.Click += (_, _) => Launch(mode: mode.Id);
                permissions.Items.Add(item);
            }
        }
        FillPermissions(PermissionModeSource.Current);
        menu.Opening += async (_, _) => FillPermissions(await PermissionModeSource.RefreshAsync(context));
        menu.Items.Add(permissions);
        var advisors = new MenuItem { Name = "ClaudeLaunch_advisor", Header = "Advisor" };
        var noAdvisor = new MenuItem { Name = "ClaudeLaunch_advisor-none", Header = "None" };
        noAdvisor.Click += (_, _) => Launch(advisor: "");
        advisors.Items.Add(noAdvisor);
        foreach (var model in ClaudeLaunch.Advisors)
        {
            var item = new MenuItem { Name = "ClaudeLaunch_advisor-" + model.Id, Header = model.Label };
            item.Click += (_, _) => Launch(advisor: model.Id);
            advisors.Items.Add(item);
        }
        menu.Items.Add(advisors);
        // One toggle: it turns Chrome on for this run, or off for this run when Settings always enables it.
        var chromeRun = new MenuItem { Name = "ClaudeLaunch_chrome" };
        void ShowChrome() => chromeRun.Header = context.Settings<ClaudeCodeSettings>().Chrome ? "Without Claude in Chrome" : "With Claude in Chrome";
        ShowChrome();
        menu.Opening += (_, _) => ShowChrome();
        chromeRun.Click += (_, _) => Launch(chrome: !context.Settings<ClaudeCodeSettings>().Chrome);
        menu.Items.Add(chromeRun);
        // One session in code mode (experimental), whatever the Settings switch says.
        var codeRun = new MenuItem { Name = "ClaudeLaunch_codemode", Header = "In code mode (experimental)" };
        codeRun.Click += (_, _) => Launch(codeMode: true);
        menu.Items.Add(codeRun);
        // Agent teams for this run, whatever the setting: teammates as terminals where the host can, else in the lead.
        var teamsRun = new MenuItem { Name = "ClaudeLaunch_" + AgentLaunchMenu.AgentTeams.Id, Header = AgentLaunchMenu.AgentTeams.Label };
        teamsRun.Click += (_, _) => Launch(teams: ClaudeAgentTeamsState.TeammateTerminals ? ClaudeAgentTeams.Terminals : ClaudeAgentTeams.InLead);
        menu.Opening += (_, _) => _ = ClaudeAgentTeamsState.RefreshAsync(context);
        menu.Items.Add(teamsRun);
        // Any flags the presets do not cover, typed per run; the last ones typed come back prefilled.
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Name = "ClaudeLaunch_custom", Header = "With custom arguments…" };
        custom.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button) is not Window owner) return;
            if (await AskArgumentsAsync(owner) is { } args) { lastArguments = args; Launch(args); }
        };
        menu.Items.Add(custom);
        button.ContextMenu = menu;
        return button;
    }

    private static string lastArguments = "";

    private static async Task<string?> AskArgumentsAsync(Window owner)
    {
        var dialog = DialogWindow.Create("Start Claude Code with arguments", 520);
        dialog.Tag = "ClaudeCustomLaunch";
        dialog.FindControl<TextBlock>("DialogExplanation")!.Text =
            "Flags added to this run's command line, after tereditor's own, for example --permission-mode plan or --add-dir ../other.";
        var input = new TextBox { Name = "ClaudeCustomArguments", Text = lastArguments, PlaceholderText = "--flag value …", FontFamily = Ui.CodeFont };
        dialog.FindControl<StackPanel>("DialogFields")!.Children.Add(input);
        string? chosen = null;
        void Start() { chosen = input.Text?.Trim() ?? ""; dialog.Close(); }
        var actions = dialog.FindControl<StackPanel>("DialogActions")!;
        actions.Children.Add(Ui.Button("Cancel", () => dialog.Close()));
        var start = new Button
        {
            Name = "ClaudeCustomStart",
            Content = Ui.Text("Start", Ui.TextBrush),
            Padding = new Thickness(10, 5),
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            IsDefault = true
        };
        start.Click += (_, _) => Start();
        actions.Children.Add(start);
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        await dialog.ShowDialog(owner);
        return chosen;
    }
}