using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>One action shown as a button in an agent's settings pane and as a row in its context menu.</summary>
/// <param name="Why">Why the action is off, for the menu item's tooltip.</param>
internal sealed record AcpPaneAction(string Key, string Label, Action Run, bool Enabled = true, string? Why = null)
{
    public Button Button(string name)
    {
        var button = Ui.Button(Label, Run);
        button.Name = name;
        button.IsEnabled = Enabled;
        return button;
    }
}

/// <summary>Controls how <see cref="AcpAgentEditor"/> presents an agent's settings: full in Settings › ACP, or embedded on a child plugin's own page.</summary>
internal sealed record AcpAgentEditorOptions
{
    /// <summary>True when embedded on a child plugin's own settings page rather than inside Settings › ACP.</summary>
    public bool Embedded { get; init; }

    /// <summary>Whether to render the agent's name heading or custom name box at the top of the panel.</summary>
    public bool ShowHeader { get; init; } = true;

    /// <summary>True when the host plugin already owns the agent's launch command and arguments; those inputs are left out to avoid duplicates.</summary>
    public bool ManagesLaunch { get; init; }

    /// <summary>Environment variable names owned by the host plugin: hidden from the Environment box and kept intact on save.</summary>
    public IReadOnlyList<string> ManagedEnvironment { get; init; } = [];
}

/// <summary>The built agent settings panel, its row-menu actions and a callback that refreshes the default-agent checkbox when ACP settings change.</summary>
internal sealed record AcpAgentEditorResult(Control Panel, Func<IReadOnlyList<AcpPaneAction?>> Actions, Action<string> SyncDefault);

/// <summary>
/// The shared settings controls for one ACP agent entry, used by both Settings › ACP (for generic agents and for child agents when their plugin
/// is off) and <see cref="AcpChildSettingsView"/> (on a child plugin's own Settings page).
/// </summary>
internal static class AcpAgentEditor
{
    public static TextBlock Text(string text, bool detail = false, bool code = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = detail || code ? 12 : 13, Foreground = detail ? Ui.Muted : Ui.TextBrush };
        if (code) block.FontFamily = Ui.CodeFont;
        return block;
    }

    public static Control Quiet(string name, string label, Action click)
    {
        var button = new Button { Name = name, Content = label, Classes = { "link" }, Padding = new Thickness(0, 2) };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The permanent trust notice: registry agents are third-party programs, and a checksum does not make one safe.</summary>
    public static Control TrustNotice(string name) =>
        new Border { Name = name, Background = Ui.WarningWash, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6), Child = new TextBlock { Text = AcpInstallPlan.TrustNote, FontSize = 12, Foreground = Ui.TextBrush, TextWrapping = TextWrapping.Wrap } };

    public static Control? Link(string? url, string label)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var button = new Button { Name = label.StartsWith('W') ? "Website" : "Repository", Content = label, Classes = { "link" }, Margin = new Thickness(0, 0, 16, 0) };
        ToolTip.SetTip(button, url);
        button.Click += (_, _) => _ = TopLevel.GetTopLevel(button)?.Launcher.LaunchUriAsync(uri);
        return button;
    }

    public static TextBox Field(Panel panel, string label, string value, string placeholder, string name, bool multiline, Action<string> save)
    {
        panel.Children.Add(Text(label, detail: true));
        var box = new TextBox { Name = name, Text = value, PlaceholderText = placeholder, FontFamily = Ui.CodeFont, FontSize = 12, AcceptsReturn = multiline, MinHeight = multiline ? 48 : 0 };
        Avalonia.Automation.AutomationProperties.SetName(box, label);
        box.LostFocus += (_, _) => save(box.Text ?? "");
        panel.Children.Add(box);
        return box;
    }

    public static async Task RunAsync<T>(IPluginUIContext context, Func<Task<T>> request, Action<T> apply, string failure, Action<string>? failed = null)
    {
        try
        {
            var result = await Task.Run(request);
            await Dispatcher.UIThread.InvokeAsync(() => apply(result));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (failed is null) context.Notify(PluginNotificationKind.Error, failure, error.Message);
            else await Dispatcher.UIThread.InvokeAsync(() => failed(error.Message));
        }
    }

    /// <summary>Builds the shared settings controls for one configured ACP agent entry.</summary>
    public static AcpAgentEditorResult Build(
        IPluginUIContext context,
        AcpAgentEntry entry,
        AcpRegistryView? registry,
        string? problem,
        bool hasChild,
        bool bypass,
        bool isUpdating,
        string? updateError,
        Action<AcpAgentEntry> save,
        Action<string> update,
        Action<string> reinstall,
        Action<AcpAgentEntry>? remove = null,
        AcpAgentEditorOptions? options = null)
    {
        options ??= new();
        var detail = new AcpAgentDetail(entry, AcpRows.RegistryAgent(entry, registry), problem);
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        var panel = new StackPanel { Name = "AcpAgentDetail_" + entry.Id, Spacing = 8 };
        var current = entry;
        var runs = Text(detail.CommandLine, code: true);
        runs.Name = "AcpRuns";
        void Edit(Func<AcpAgentEntry, AcpAgentEntry> change)
        {
            current = change(current);
            runs.Text = AcpEntryText.CommandLine(current);
            save(current);
        }

        TextBox? nameBox = null;
        if (options.ShowHeader)
        {
            if (detail.IsRegistry || options.ManagesLaunch)
                panel.Children.Add(new TextBlock { Text = entry.Name, FontSize = options.Embedded ? 14 : 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
            else
            {
                var name = new TextBox { Name = "AcpDetailName", Text = entry.Name, FontSize = 14, FontWeight = FontWeight.SemiBold };
                name.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(name.Text) && name.Text.Trim() != current.Name) Edit(item => item with { Name = name.Text.Trim() }); };
                panel.Children.Add(name);
                nameBox = name;
            }
        }
        if (!options.Embedded)
        {
            var problems = problem is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [entry.Id] = problem };
            panel.Children.Add(Text(string.Join(" · ", AcpRows.Agents([entry], registry, problems, defaultId)[0].Tags), detail: true));
            if (detail.Description.Length > 0) panel.Children.Add(Text(detail.Description));
        }
        if (!options.ManagesLaunch)
        {
            if (detail.VersionLine is { } versionLine) panel.Children.Add(Text(versionLine, detail: true));
            panel.Children.Add(Text(detail.SourceLine, detail: true));
            var links = new WrapPanel { Name = "AcpLinks" };
            if (Link(detail.Website, "Website ↗") is { } website) links.Children.Add(website);
            if (Link(detail.Repository, "Source repository ↗") is { } repository) links.Children.Add(repository);
            if (links.Children.Count > 0) panel.Children.Add(links);
            if (detail.License is { } license) panel.Children.Add(Text("License: " + license, detail: true));
            var state = Text(detail.InstallStatus, detail: detail.Problem is null);
            if (detail.Problem is not null) state.Foreground = Ui.Danger;
            state.Name = "AcpInstallStatus";
            panel.Children.Add(state);
            if (detail.IsRegistry)
            {
                panel.Children.Add(new PathText { Name = "AcpLocation", Prefix = "Location: ", Path = detail.Location, Foreground = Ui.Hint });
                var checks = Text("Checked: " + detail.Verification, detail: true);
                checks.Name = "AcpVerification";
                panel.Children.Add(checks);
            }
        }
        else if (detail.Problem is not null)
        {
            var state = Text(detail.Problem);
            state.Foreground = Ui.Danger;
            state.Name = "AcpInstallStatus";
            panel.Children.Add(state);
        }

        var enabled = new CheckBox { Name = "AcpEnabled", Content = "Offer this agent in the New ACP chat button and the Agent pane", IsChecked = entry.Enabled };
        enabled.IsCheckedChanged += (_, _) => Edit(item => item with { Enabled = enabled.IsChecked == true });
        panel.Children.Add(enabled);
        var syncingDefault = false;
        var isDefault = new CheckBox { Name = "AcpIsDefault", Content = "Start this agent when the New ACP chat button is clicked", IsChecked = defaultId == entry.Id };
        // Only the default agent is written, so the chip choices and another client's newer values stay.
        isDefault.IsCheckedChanged += (_, _) =>
        {
            if (syncingDefault) return;
            _ = RunAsync(context, async () => { await context.UpdateSettingsAsync(Tereditor.Plugins.Chat.UI.ChatChipChoices.Member(context.Settings<AcpSettings>() with { DefaultAgent = isDefault.IsChecked == true ? entry.Id : "" }, "defaultAgent")); return 0; }, _ => { }, "Couldn't save the default agent");
        };
        panel.Children.Add(isDefault);
        if (DefaultModePicker(entry, mode => Edit(item => item with { DefaultMode = mode }), bypass) is { } modePicker) panel.Children.Add(modePicker);
        var support = Text(AcpEntryText.SupportLine(entry.TereditorSupport), detail: true);
        support.Name = "AcpTereditorSupport";
        panel.Children.Add(support);

        if (!options.ManagesLaunch)
        {
            if (detail.IsRegistry)
            {
                var useDefaults = new CheckBox { Name = "AcpUseDefaultArgs", Content = "Use default arguments", IsChecked = entry.UseDefaultArgs };
                var program = Field(panel, "Executable override", entry.CommandOverride, "Automatic", "AcpCommandOverride", false, text => Edit(item => item with { CommandOverride = text.Trim() }));
                panel.Children.Add(useDefaults);
                var arguments = Field(panel, "Arguments (one per line)", string.Join('\n', entry.ArgsOverride), "", "AcpArguments", true, text => Edit(item => item with { ArgsOverride = AcpEntryText.ParseLines(text) }));
                arguments.IsEnabled = !entry.UseDefaultArgs;
                useDefaults.IsCheckedChanged += (_, _) =>
                {
                    arguments.IsEnabled = useDefaults.IsChecked != true;
                    Edit(item => item with { UseDefaultArgs = useDefaults.IsChecked == true });
                };
                _ = program;
            }
            else
            {
                Field(panel, "Command", entry.Command, "Command, such as /usr/local/bin/my-agent", "AcpCommand", false, text => { if (text.Trim().Length > 0) Edit(item => item with { Command = text.Trim() }); });
                Field(panel, "Arguments (one per line)", string.Join('\n', entry.Args), "", "AcpArguments", true, text => Edit(item => item with { Args = AcpEntryText.ParseLines(text) }));
            }
        }
        var hidden = options.ManagedEnvironment;
        var visibleEnv = hidden.Count == 0 ? entry.Env : entry.Env.Where(pair => !hidden.Contains(pair.Key, StringComparer.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value);
        Field(panel, "Environment (one NAME=value per line)", AcpEntryText.FormatEnvironment(visibleEnv), "", "AcpEnvironment", true, text =>
        {
            var parsed = new Dictionary<string, string>(AcpEntryText.ParseEnvironment(text), StringComparer.Ordinal);
            foreach (var key in hidden)
                if (current.Env.TryGetValue(key, out var kept)) parsed[key] = kept;
            Edit(item => item with { Env = parsed });
        });
        Field(panel, "Working directory (blank: the workspace)", entry.Cwd, "", "AcpDirectory", false, text => Edit(item => item with { Cwd = text.Trim() }));
        panel.Children.Add(AcpSignInSection.OnSettings(context, entry.Id, hasChild));
        panel.Children.Add(Text("Runs:", detail: true));
        panel.Children.Add(runs);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // Each opens a confirmation first, hence the ellipses.
        var changes = new List<AcpPaneAction>();
        if (detail.CanUpdate)
            changes.Add(new("Update", isUpdating ? "Updating…" : "Update to " + detail.UpdateTo + "…", () => update(entry.Id), !isUpdating));
        if (detail.CanReinstall) changes.Add(new("Reinstall", "Reinstall…", () => reinstall(entry.Id)));
        var removeAction = remove is null ? null : new AcpPaneAction("Remove", "Remove…", () => remove(entry));
        var buttons = removeAction is null ? changes : [.. changes, removeAction];
        foreach (var action in buttons) actions.Children.Add(action.Button("Acp" + action.Key + (action.Key == "Update" ? "Pane" : "")));
        if (actions.Children.Count > 0) panel.Children.Add(actions);
        if (updateError is { } updateFailed)
        {
            var line = Text("Update failed: " + updateFailed, detail: true);
            line.Name = "AcpUpdateError";
            line.Foreground = Ui.Danger;
            panel.Children.Add(line);
        }

        IReadOnlyList<AcpPaneAction?> MenuActions() =>
        [
            // A custom agent is edited in its pane's fields, which the right click has just shown.
            .. nameBox is { } box ? [new AcpPaneAction("Edit", "Edit", () => Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Background))] : Array.Empty<AcpPaneAction>(),
            .. changes,
            new AcpPaneAction("Offer", enabled.IsChecked == true ? "Stop offering this agent" : "Offer this agent", () => enabled.IsChecked = enabled.IsChecked != true),
            new AcpPaneAction("Copy", "Copy command", () => _ = TopLevel.GetTopLevel(panel)?.Clipboard?.SetTextAsync(AcpEntryText.CommandLine(current))),
            .. removeAction is null ? Array.Empty<AcpPaneAction?>() : [null, removeAction],
        ];
        void SyncDefault(string nextDefault)
        {
            syncingDefault = true;
            isDefault.IsChecked = nextDefault == entry.Id;
            syncingDefault = false;
        }
        return new(panel, MenuActions, SyncDefault);
    }

    /// <summary>Builds the shared registry info and Install/Update button for an agent that is not installed yet.</summary>
    public static (Control Panel, IReadOnlyList<AcpPaneAction?> Actions) BuildRegistryInstall(
        AcpRegistryAgent agent,
        AcpRegistryRowModel? model,
        Action<string> install,
        bool showTitle = true,
        bool showTrustNotice = false)
    {
        var panel = new StackPanel { Name = "AcpRegistryDetail_" + agent.Id, Spacing = 8 };
        if (showTrustNotice) panel.Children.Add(TrustNotice("AcpChildTrust"));
        if (showTitle) panel.Children.Add(new TextBlock { Text = agent.Name, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        if (agent.Description.Length > 0) panel.Children.Add(Text(agent.Description));
        panel.Children.Add(Text("Version " + agent.Version + " · " + string.Join(", ", agent.Kinds), detail: true));
        if (agent.NotRecommended is { } why) panel.Children.Add(Text("Not recommended: " + why, detail: true));
        var links = new WrapPanel { Name = "AcpLinks" };
        var actions = new List<AcpPaneAction?>();
        if (Link(agent.Website, "Website ↗") is { } website) links.Children.Add(website);
        if (Link(agent.Repository, "Source repository ↗") is { } repository) links.Children.Add(repository);
        if (links.Children.Count > 0) panel.Children.Add(links);
        if (agent.License is { } license) panel.Children.Add(Text("License: " + license, detail: true));
        if (model is not null) panel.Children.Add(Text(model.StatusText, detail: true));
        if (model is { CanInstall: true })
        {
            // The plan's confirmation always opens first, hence the ellipsis.
            var action = new AcpPaneAction("Install", model.Status == "update" ? "Update…" : "Install…", () => install(agent.Id));
            actions.Add(action);
            var button = action.Button("AcpInstallPane");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(button);
        }
        foreach (var link in links.Children.OfType<Button>())
            actions.Add(new AcpPaneAction(link.Name!, (string)link.Content!, () => link.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent))));
        return (panel, actions);
    }

    /// <summary>
    /// The mode a new chat starts in. The choices are the modes the agent listed in its last chat, and Bypass permissions for an agent whose chats
    /// can skip the questions; with fewer than two of the agent's own and no bypass there is nothing to choose, so there is no control.
    /// </summary>
    internal static Control? DefaultModePicker(AcpAgentEntry entry, Action<string> save, bool bypass = false)
    {
        if (entry.KnownModes.Count < 2 && !bypass) return null;
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(Text("Mode for new chats", detail: true));
        var choices = new List<AcpKnownMode> { new("", "Agent's default") };
        choices.AddRange(entry.KnownModes);
        if (bypass) choices.Add(new(AcpPermissions.Bypass, AcpPermissions.Label + " (dangerous)"));
        if (entry.DefaultMode.Length > 0 && choices.All(choice => choice.Id != entry.DefaultMode)) choices.Add(new(entry.DefaultMode, entry.DefaultMode));
        var selected = entry.DefaultMode;
        var box = new ComboBox { Name = "AcpDefaultMode", ItemsSource = choices, SelectedItem = choices.First(choice => choice.Id == selected), MinWidth = 220 };
        box.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AcpKnownMode>((choice, _) =>
        {
            var text = new TextBlock { Text = choice?.Name };
            if (choice?.Id == AcpPermissions.Bypass) text.Foreground = Ui.Danger;
            return text;
        });
        Avalonia.Automation.AutomationProperties.SetName(box, "mode for new chats");
        var note = Text("", detail: true);
        note.Name = "AcpDefaultModeNote";
        void ApplyNote(string mode)
        {
            var dangerous = mode == AcpPermissions.Bypass;
            note.Text = dangerous ? "Sessions skip all permission checks. Use this only in a sandbox with no internet access."
                : "A new chat starts in this mode. The agent's default leaves the choice to the agent.";
            note.Foreground = dangerous ? Ui.Danger : Ui.Muted;
        }
        ApplyNote(selected);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not AcpKnownMode chosen || chosen.Id == selected) return;
            selected = chosen.Id;
            ApplyNote(selected);
            save(selected);
        };
        panel.Children.Add(box);
        panel.Children.Add(note);
        return panel;
    }
}