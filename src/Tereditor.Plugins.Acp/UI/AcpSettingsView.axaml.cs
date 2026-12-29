using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// Settings › ACP: a dense list of agents on the left and the selected agent's pane on the right (<see cref="MasterDetail"/>). Installed agents
/// (registry installs and custom ones) are pinned to the top by name under an Installed heading, and the registry agents that are not installed
/// follow under a Registry heading, each with an Install action. A search filters both groups.
/// </summary>
internal sealed partial class AcpSettingsView : Grid
{
    private readonly IPluginUIContext context;
    private readonly TextBlock defaultNote;
    private readonly MasterDetail master;
    private readonly TextBlock status;
    private readonly TextBox search;
    private readonly StackPanel notesPanel = new() { Spacing = 4 };
    // Turns while the registry is read. It is also what says a read runs, so only one does.
    private readonly RefreshButton refresh = new() { Name = "AcpRefresh", Tip = "Refresh the agent registry" };
    private readonly Control page;
    private AcpRegistryView? registry;
    private string? registryError;
    private IReadOnlyList<AcpAgentEntry> configured = [];
    private IReadOnlyDictionary<string, string> problems = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> icons = new Dictionary<string, string>();
    // The child plugin serving each agent, as the host's last list said: its name, and its id for the link to it.
    private IReadOnlyDictionary<string, string> children = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> childPlugins = new Dictionary<string, string>();
    private IReadOnlyList<string> bypass = [];
    private IDisposable? childWatch;
    private IDisposable? settingsWatch;
    // The selected row ("registry:" and the id for a registry agent that is not installed) and the id its pane was built for; the pane is kept
    // across list refreshes so typing is not interrupted.
    private string? selectedId;
    // Whether the user chose a row. Until then the default selection follows the installed agents, see RenderList.
    private bool pickedByUser;
    private string? paneId;
    // What can be done with the pane's agent now, in the menu's order; null in the list is a separator. The pane's buttons and the row's menu share it.
    private Func<IReadOnlyList<PaneAction?>>? paneActions;
    // Agents being updated right now, and why the last update of an agent failed.
    private readonly HashSet<string> updating = [];
    private readonly Dictionary<string, string> updateErrors = [];

    /// <summary>Told every agent list the host returns here (a read, an add, an edit, a removal, an install), so the Agent pane's chips follow at once.</summary>
    internal Action<AcpAgentList>? Listed { get; init; }

    /// <summary>Told the icons this page read, so the Agent pane's chips wear them too.</summary>
    internal Action<IReadOnlyDictionary<string, string>>? IconsRead { get; init; }

    /// <summary>Asks whether to install a plan; null shows the dialog over this window. A check sets it so no window is needed.</summary>
    internal Func<AcpInstallPlan, Task<bool>>? Confirm { get; set; }

    /// <param name="Why">Why the action is off, for the menu item's tooltip.</param>
    private sealed record PaneAction(string Key, string Label, Action Run, bool Enabled = true, string? Why = null)
    {
        public Button Button(string name)
        {
            var button = Ui.Button(Label, Run);
            button.Name = name;
            button.IsEnabled = Enabled;
            return button;
        }
    }

    internal AcpSettingsView(IPluginUIContext context)
    {
        AvaloniaXamlLoader.Load(this);
        this.context = context;
        defaultNote = this.FindControl<TextBlock>("AcpDefaultNote")!;
        master = new MasterDetail("AcpAgents") { RowMenu = RowMenu };
        master.Selected += id => { selectedId = id; pickedByUser = true; ShowPane(true); };
        status = new TextBlock { Name = "AcpRegistryStatus", FontSize = 12, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap };
        search = new TextBox { Name = "AcpSearch", PlaceholderText = "Search agents", FontSize = 12 };
        Avalonia.Automation.AutomationProperties.SetName(search, "search agents");
        search.TextChanged += (_, _) => RenderList(false);
        page = BuildPage();
        SettingsBody.FillHeight(this);
        this.FindControl<Border>("AcpListHost")!.Child = page;
        DetachedFromVisualTree += (_, _) => { settingsWatch?.Dispose(); settingsWatch = null; childWatch?.Dispose(); childWatch = null; };
        AttachedToVisualTree += (_, _) =>
        {
            settingsWatch ??= context.OnSettings<AcpSettings>(_ => RenderAll(false));
            // A child plugin turned on or off changes what can be removed, so the list is read again.
            childWatch ??= context.Subscribe(AcpContract.ChildrenChanged, _ => ReadAgents(false));
            ReadAgents(true);
            if (registry is null) _ = LoadRegistryAsync(false);
        };
        RenderAll(true);
    }

    private void ReadAgents(bool rebuildDetail) =>
        _ = RunAsync(() => context.RequestAsync(AcpContract.Agents, new AcpNoParams()).AsTask(), agents => Apply(agents, rebuildDetail), "Couldn't list the agents");

    private async Task RunAsync<T>(Func<Task<T>> request, Action<T> apply, string failure, Action<string>? failed = null)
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

    private static TextBlock Text(string text, bool detail = false, bool code = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = detail || code ? 12 : 13, Foreground = detail ? Ui.Muted : Ui.TextBrush };
        if (code) block.FontFamily = Ui.CodeFont;
        return block;
    }

    private static Control Quiet(string name, string label, Action click)
    {
        var button = new Button { Name = name, Content = label, Classes = { "link" }, Padding = new Thickness(0, 2) };
        button.Click += (_, _) => click();
        return button;
    }

    private static Control StatusIcon(string icon, IBrush color, string description)
    {
        var mark = Ui.Icon(icon, color);
        ToolTip.SetTip(mark, description);
        Avalonia.Automation.AutomationProperties.SetName(mark, description);
        return mark;
    }

    private Control AcpIconFor(string id) => AcpGlyph.For(icons.GetValueOrDefault(id), 16);

    /// <summary>A new list from the host. <paramref name="rebuildDetail"/> is false after a field was saved, so the pane being typed in is left alone.</summary>
    private void Apply(AcpAgentList agents, bool rebuildDetail)
    {
        var changed = Take(agents);
        RenderAll(rebuildDetail || changed);
    }

    /// <summary>Keeps a list from the host; true when the plugin serving the shown agent changed, so its pane is out of date.</summary>
    private bool Take(AcpAgentList agents)
    {
        var before = paneId is null ? null : children.GetValueOrDefault(paneId);
        configured = agents.Agents;
        problems = agents.Problems;
        children = agents.Children;
        childPlugins = agents.ChildPlugins;
        bypass = agents.Bypass;
        Listed?.Invoke(agents);
        return paneId is not null && children.GetValueOrDefault(paneId) != before;
    }

    private void RenderAll(bool rebuildDetail)
    {
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        defaultNote.IsVisible = AcpLauncher.DefaultIsMissing(defaultId, configured);
        defaultNote.Text = defaultNote.IsVisible ? "The agent chosen as default is no longer in the list. The New ACP chat button asks until you choose another." : "";
        RenderList(rebuildDetail);
    }

    /// <summary>Shows the selected row's pane: the settings of an installed agent, the facts and Install of a registry agent, or a hint.</summary>
    private void ShowPane(bool rebuild)
    {
        if (!rebuild && paneId == selectedId && master.Detail.Content is not null) return;
        paneId = selectedId;
        paneActions = null;
        Control pane;
        if (selectedId is null) pane = Text("Choose an agent in the list.", detail: true);
        else if (selectedId.StartsWith(RegistryPrefix, StringComparison.Ordinal))
        {
            var id = selectedId[RegistryPrefix.Length..];
            pane = registry?.Agents.FirstOrDefault(agent => agent.Id == id) is { } agent
                ? new Border { Name = "AcpRegistryPane_" + id, Padding = new Thickness(8, 4, 8, 12), Child = BuildRegistryDetail(agent) }
                : Text("Choose an agent in the list.", detail: true);
        }
        else if (configured.FirstOrDefault(entry => entry.Id == selectedId) is { } entry)
            pane = new Border { Name = "AcpAgentSettings_" + entry.Id, Padding = new Thickness(8, 4, 8, 12), Child = BuildDetail(entry) };
        else pane = Text("Choose an agent in the list.", detail: true);
        master.Detail.Content = pane;
    }

    private const string RegistryPrefix = "registry:";

    private ContextMenu? RowMenu(string id)
    {
        if (id != paneId || paneActions?.Invoke() is not { Count: > 0 } actions) return null;
        var menu = new ContextMenu { Name = "AcpAgentRowMenu", Placement = PlacementMode.Pointer };
        foreach (var action in actions)
        {
            if (action is null) { menu.Items.Add(new Separator()); continue; }
            var item = Ui.Menu(action.Label, action.Run, action.Enabled);
            item.Name = "AcpMenu" + action.Key;
            if (action.Why is { } why)
            {
                ToolTip.SetTip(item, why);
                ToolTip.SetShowOnDisabled(item, true);
            }
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>The pane of a registry agent that is not installed: what it is, where it comes from and Install. The trust notice is the one above the list.</summary>
    private Control BuildRegistryDetail(AcpRegistryAgent agent)
    {
        var model = AcpRows.Registry(registry!, configured, null).FirstOrDefault(row => row.Agent.Id == agent.Id);
        var panel = new StackPanel { Name = "AcpRegistryDetail_" + agent.Id, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = agent.Name, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        panel.Children.Add(Text(agent.Description));
        panel.Children.Add(Text("Version " + agent.Version + " · " + string.Join(", ", agent.Kinds), detail: true));
        if (agent.NotRecommended is { } why) panel.Children.Add(Text("Not recommended: " + why, detail: true));
        var links = new WrapPanel { Name = "AcpLinks" };
        var actions = new List<PaneAction?>();
        if (Link(agent.Website, "Website ↗") is { } website) links.Children.Add(website);
        if (Link(agent.Repository, "Source repository ↗") is { } repository) links.Children.Add(repository);
        if (links.Children.Count > 0) panel.Children.Add(links);
        if (agent.License is { } license) panel.Children.Add(Text("License: " + license, detail: true));
        if (model is not null) panel.Children.Add(Text(model.StatusText, detail: true));
        if (model is { CanInstall: true })
        {
            // The plan's confirmation always opens first, hence the ellipsis.
            var install = new PaneAction("Install", model.Status == "update" ? "Update…" : "Install…", () => Install(agent.Id));
            actions.Add(install);
            panel.Children.Add(install.Button("AcpInstallPane"));
        }
        foreach (var link in links.Children.OfType<Button>())
            actions.Add(new PaneAction(link.Name!, (string)link.Content!, () => link.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent))));
        paneActions = () => actions;
        return panel;
    }

    /// <summary>Saves an edited agent; the list refreshes and the pane stays as typed.</summary>
    private void Save(AcpAgentEntry entry) =>
        _ = RunAsync(() => context.RequestAsync(AcpContract.AddAgent, entry).AsTask(), agents => Apply(agents, false), "Couldn't save the agent");

    private Control BuildDetail(AcpAgentEntry entry)
    {
        var detail = new AcpAgentDetail(entry, AcpRows.RegistryAgent(entry, registry), problems.GetValueOrDefault(entry.Id));
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        var panel = new StackPanel { Name = "AcpAgentDetail_" + entry.Id, Spacing = 8 };
        var current = entry;
        var runs = Text(detail.CommandLine, code: true);
        runs.Name = "AcpRuns";
        void Edit(Func<AcpAgentEntry, AcpAgentEntry> change)
        {
            current = change(current);
            runs.Text = AcpEntryText.CommandLine(current);
            Save(current);
        }

        TextBox? nameBox = null;
        if (detail.IsRegistry) panel.Children.Add(new TextBlock { Text = entry.Name, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        else
        {
            var name = new TextBox { Name = "AcpDetailName", Text = entry.Name, FontSize = 14, FontWeight = FontWeight.SemiBold };
            name.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(name.Text) && name.Text.Trim() != current.Name) Edit(item => item with { Name = name.Text.Trim() }); };
            panel.Children.Add(name);
            nameBox = name;
        }
        panel.Children.Add(Text(string.Join(" · ", AcpRows.Agents([entry], registry, problems, defaultId)[0].Tags), detail: true));
        if (detail.Description.Length > 0) panel.Children.Add(Text(detail.Description));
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

        var enabled = new CheckBox { Name = "AcpEnabled", Content = "Offer this agent in the New ACP chat button and the Agent pane", IsChecked = entry.Enabled };
        enabled.IsCheckedChanged += (_, _) => Edit(item => item with { Enabled = enabled.IsChecked == true });
        panel.Children.Add(enabled);
        var isDefault = new CheckBox { Name = "AcpIsDefault", Content = "Start this agent when the New ACP chat button is clicked", IsChecked = defaultId == entry.Id };
        // Only the default agent is written, so the chip choices and another client's newer values stay.
        isDefault.IsCheckedChanged += (_, _) =>
            _ = RunAsync(async () => { await context.UpdateSettingsAsync(Tereditor.Plugins.Chat.UI.ChatChipChoices.Member(context.Settings<AcpSettings>() with { DefaultAgent = isDefault.IsChecked == true ? entry.Id : "" }, "defaultAgent")); return 0; }, _ => { }, "Couldn't save the default agent");
        panel.Children.Add(isDefault);
        if (DefaultModePicker(entry, mode => Edit(item => item with { DefaultMode = mode }), bypass.Contains(entry.Id)) is { } modePicker) panel.Children.Add(modePicker);
        var support = Text(AcpEntryText.SupportLine(entry.TereditorSupport), detail: true);
        support.Name = "AcpTereditorSupport";
        panel.Children.Add(support);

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
        Field(panel, "Environment (one NAME=value per line)", AcpEntryText.FormatEnvironment(entry.Env), "", "AcpEnvironment", true, text => Edit(item => item with { Env = AcpEntryText.ParseEnvironment(text) }));
        Field(panel, "Working directory (blank: the workspace)", entry.Cwd, "", "AcpDirectory", false, text => Edit(item => item with { Cwd = text.Trim() }));
        panel.Children.Add(AcpSignInSection.OnSettings(context, entry.Id, children.ContainsKey(entry.Id)));
        panel.Children.Add(Text("Runs:", detail: true));
        panel.Children.Add(runs);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // Each opens a confirmation first, hence the ellipses.
        var changes = new List<PaneAction>();
        if (detail.CanUpdate)
        {
            var isUpdating = updating.Contains(entry.Id);
            changes.Add(new("Update", isUpdating ? "Updating…" : "Update to " + detail.UpdateTo + "…", () => Update(entry.Id), !isUpdating));
        }
        if (detail.CanReinstall) changes.Add(new("Reinstall", "Reinstall…", () => Install(entry.Id)));
        var child = children.GetValueOrDefault(entry.Id);
        var refusal = child is null ? null : AcpEntryText.RemoveRefusal(child);
        var remove = new PaneAction("Remove", "Remove…", () => _ = RemoveAsync(entry), refusal is null, refusal);
        foreach (var action in changes.Append(remove)) actions.Children.Add(action.Button("Acp" + action.Key + (action.Key == "Update" ? "Pane" : "")));
        paneActions = () =>
        [
            // A custom agent is edited in its pane's fields, which the right click has just shown.
            .. nameBox is { } box ? [new PaneAction("Edit", "Edit", () => Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Background))] : Array.Empty<PaneAction>(),
            .. changes,
            new PaneAction("Offer", enabled.IsChecked == true ? "Stop offering this agent" : "Offer this agent", () => enabled.IsChecked = enabled.IsChecked != true),
            new PaneAction("Copy", "Copy command", () => _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(AcpEntryText.CommandLine(current))),
            null,
            remove,
        ];
        panel.Children.Add(actions);
        if (refusal is not null && childPlugins.GetValueOrDefault(entry.Id) is { } plugin)
        {
            var why = Text(refusal, detail: true);
            why.Name = "AcpRemoveRefusal";
            panel.Children.Add(why);
            var open = Quiet("AcpOpenPlugin", $"Show the {child} plugin", () => context.OpenSettings(UiPages.PluginCard(plugin)));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(open);
        }
        if (updateErrors.GetValueOrDefault(entry.Id) is { } updateFailed)
        {
            var line = Text("Update failed: " + updateFailed, detail: true);
            line.Name = "AcpUpdateError";
            line.Foreground = Ui.Danger;
            panel.Children.Add(line);
        }
        return panel;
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
        var box = new ComboBox { Name = "AcpDefaultMode", ItemsSource = choices, SelectedItem = choices.First(choice => choice.Id == entry.DefaultMode), MinWidth = 220 };
        box.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AcpKnownMode>((choice, _) =>
        {
            var text = new TextBlock { Text = choice?.Name };
            if (choice?.Id == AcpPermissions.Bypass) text.Foreground = Ui.Danger;
            return text;
        });
        Avalonia.Automation.AutomationProperties.SetName(box, "mode for new chats");
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is AcpKnownMode chosen && chosen.Id != entry.DefaultMode) save(chosen.Id); };
        panel.Children.Add(box);
        var dangerous = entry.DefaultMode == AcpPermissions.Bypass;
        var note = Text(dangerous ? "Sessions skip all permission checks. Use this only in a sandbox with no internet access."
            : "A new chat starts in this mode. The agent's default leaves the choice to the agent.", detail: true);
        note.Name = "AcpDefaultModeNote";
        if (dangerous) note.Foreground = Ui.Danger;
        panel.Children.Add(note);
        return panel;
    }

    private static TextBox Field(Panel panel, string label, string value, string placeholder, string name, bool multiline, Action<string> save)
    {
        panel.Children.Add(Text(label, detail: true));
        var box = new TextBox { Name = name, Text = value, PlaceholderText = placeholder, FontFamily = Ui.CodeFont, FontSize = 12, AcceptsReturn = multiline, MinHeight = multiline ? 48 : 0 };
        Avalonia.Automation.AutomationProperties.SetName(box, label);
        box.LostFocus += (_, _) => save(box.Text ?? "");
        panel.Children.Add(box);
        return box;
    }

    /// <summary>The permanent trust notice, shown once above the list: registry agents are third-party programs, and a checksum does not make one safe.</summary>
    private static Control TrustNotice(string name) =>
        new Border { Name = name, Background = Ui.WarningWash, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6), Child = new TextBlock { Text = AcpInstallPlan.TrustNote, FontSize = 12, Foreground = Ui.TextBrush, TextWrapping = TextWrapping.Wrap } };

    private static Control? Link(string? url, string label)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var button = new Button { Name = label.StartsWith('W') ? "Website" : "Repository", Content = label, Classes = { "link" }, Margin = new Thickness(0, 0, 16, 0) };
        ToolTip.SetTip(button, url);
        button.Click += (_, _) => _ = TopLevel.GetTopLevel(button)?.Launcher.LaunchUriAsync(uri);
        return button;
    }

    private async Task RemoveAsync(AcpAgentEntry entry)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !await AcpInstallConfirm.ShowRemoveAsync(owner, entry)) return;
        await RunAsync(() => context.RequestAsync(AcpContract.RemoveAgent, new AcpChooseParams("", "", entry.Id)).AsTask(), agents => Apply(agents, true), "Couldn't remove the agent");
    }

    /// <summary>Updates an installed agent from its row or pane: plan, confirmation, install. The row shows Updating… meanwhile and the reason when it fails.</summary>
    private void Update(string agentId)
    {
        if (!updating.Add(agentId)) return;
        updateErrors.Remove(agentId);
        RenderAll(true);
        _ = UpdateAsync(agentId);
    }

    private async Task UpdateAsync(string agentId)
    {
        AcpAgentList? agents = null;
        try
        {
            var plan = await Task.Run(() => context.RequestAsync(AcpContract.InstallPlan, new AcpInstallPlanParams(agentId)).AsTask());
            var confirmed = Confirm is { } ask ? await ask(plan) : TopLevel.GetTopLevel(this) is Window owner && await AcpInstallConfirm.ShowAsync(owner, plan);
            if (confirmed) agents = await Task.Run(() => context.RequestAsync(AcpContract.Install, new AcpInstallRequest(plan.AgentId, plan.Kind, plan.Version, true)).AsTask());
        }
        catch (Exception error) when (error is not OperationCanceledException) { updateErrors[agentId] = error.Message; }
        updating.Remove(agentId);
        if (agents is { } list) Take(list);
        RenderAll(true);
    }

    private void Install(string agentId) =>
        _ = RunAsync(() => context.RequestAsync(AcpContract.InstallPlan, new AcpInstallPlanParams(agentId)).AsTask(), ShowPlan, "Couldn't prepare the install");

    /// <summary>The Add custom agent popup, in the overlay. The new agent is selected in the list once the host has saved it.</summary>
#pragma warning disable TDT001 // The Add custom agent button; nothing awaits it, so a failure reaches the UI error guard.
    private async void AddCustom()
#pragma warning restore TDT001
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (await AcpCustomForm.ShowAsync(owner, configured) is not { } entry) return;
        await RunAsync(() => context.RequestAsync(AcpContract.AddAgent, entry).AsTask(), agents => Apply(agents, true), "Couldn't add the agent");
    }

    private Control BuildPage()
    {
        var panel = new Grid { Name = "AcpBrowser", RowSpacing = 8, RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        panel.Children.Add(TrustNotice("AcpBrowserTrust"));
        // The search is pinned at the top of the agents rail and the list scrolls under it; Add custom agent sits under the list.
        master.Header.Children.Add(search);
        master.Header.Children.Add(notesPanel);
        var controls = master.Footer;
        controls.Orientation = Orientation.Horizontal;
        controls.Spacing = 8;
        refresh.Click += (_, _) => _ = LoadRegistryAsync(true);
        var add = new Button { Name = "AcpAddCustom", Content = "Add custom agent…" };
        Avalonia.Automation.AutomationProperties.SetName(add, "add custom agent");
        add.Click += (_, _) => AddCustom();
        controls.Children.Add(add);
        var statusRow = new DockPanel { Name = "AcpRegistryRow" };
        DockPanel.SetDock(refresh, Dock.Right);
        statusRow.Children.Add(refresh);
        status.VerticalAlignment = VerticalAlignment.Center;
        statusRow.Children.Add(status);
        Grid.SetRow(statusRow, 1);
        panel.Children.Add(statusRow);
        Grid.SetRow(master, 2);
        panel.Children.Add(master);
        return panel;
    }

    /// <summary>When the registry was read, in plain words: "2 minutes ago", else the local date. An unreadable stamp is shown as it is.</summary>
    internal static string Ago(string? stamp, DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)) return stamp ?? "";
        var age = now - at;
        static string Count(double n, string unit) => (int)n == 1 ? "1 " + unit + " ago" : (int)n + " " + unit + "s ago";
        if (age < TimeSpan.Zero || age < TimeSpan.FromMinutes(1)) return "just now";
        if (age < TimeSpan.FromHours(1)) return Count(age.TotalMinutes, "minute");
        if (age < TimeSpan.FromDays(1)) return Count(age.TotalHours, "hour");
        if (age < TimeSpan.FromDays(7)) return Count(age.TotalDays, "day");
        return at.ToLocalTime().ToString("MMM d, yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
    }

    /// <summary>
    /// Reads the registry, from the network again when <paramref name="again"/>. The refresh button turns meanwhile and what is on screen
    /// stays as it is, so nothing moves; a failure is said in text when the read ends.
    /// </summary>
    private async Task LoadRegistryAsync(bool again)
    {
        if (refresh.Work is not null) return;
        refresh.Work = "Refreshing the agent registry";
        // Only a first read has nothing to show.
        if (registry is null && registryError is null) status.Text = "Loading the registry…";
        try
        {
            await RunAsync(() => context.RequestAsync(AcpContract.Registry, new AcpRegistryParams(again)).AsTask(), view => { registry = view; registryError = null; RenderAll(true); LoadIcons(again); }, "Couldn't read the registry",
                message => { registryError = message; RenderList(false); });
        }
        catch (OperationCanceledException)
        {
            // A canceled read leaves what is shown. With nothing to show, the page must not keep saying that it loads.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (registry is not null) return;
                registryError = "the read was canceled";
                RenderList(false);
            });
        }
        finally { await Dispatcher.UIThread.InvokeAsync(() => refresh.Work = null); }
    }

    /// <summary>Asks the host for the icons after the list is on screen. Rows show the generic glyph meanwhile, and keep it when no icon comes.</summary>
    private void LoadIcons(bool refresh) =>
        _ = Task.Run(async () =>
        {
            AcpIconSet set;
            try { set = await context.RequestAsync(AcpContract.Icons, new AcpIconParams(refresh, false)); }
            catch (Exception error) when (error is not OperationCanceledException) { return; }
            await Dispatcher.UIThread.InvokeAsync(() => { icons = set.Svgs; IconsRead?.Invoke(set.Svgs); RenderAll(false); });
        });

    private void RenderList(bool rebuildDetail)
    {
        if (registry is not null)
            status.Text = registry.Source switch
            {
                "network" => "Fetched " + Ago(registry.FetchedAt, DateTimeOffset.Now),
                "cache" => "Saved copy from " + Ago(registry.FetchedAt, DateTimeOffset.Now),
                _ => "Built-in list"
            } + (registry.Note is { } note ? ". " + note : "") + (registryError is null ? "" : ". Couldn't refresh: " + registryError);
        else if (registryError is not null) status.Text = "";
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        var combined = AcpRows.Combined(configured, registry, problems, defaultId, search.Text);
        var rows = new List<Control>();
        if (combined.Installed.Count > 0) rows.Add(MasterDetail.Group("Installed", "Installed"));
        rows.AddRange(combined.Installed.Select(InstalledRow));
        if (registry is not null)
        {
            rows.Add(MasterDetail.Group("Registry", "Registry"));
            rows.AddRange(combined.Available.Select(RegistryAgentRow));
        }
        var notes = new List<string>();
        if (registryError is not null && registry is null) notes.Add("The registry could not be read (" + registryError + "). Installed agents are listed; press the refresh button to try again.");
        else if (registry is null) notes.Add("Loading the registry…");
        if (combined.Installed.Count == 0 && string.IsNullOrWhiteSpace(search.Text)) notes.Add("No agents installed. Install one from the registry, or add a custom agent.");
        if (registry is not null && combined.Available.Count == 0) notes.Add(string.IsNullOrWhiteSpace(search.Text) ? "Every registry agent is installed." : "No agent matches the search.");
        notesPanel.Children.Clear();
        foreach (var note in notes) notesPanel.Children.Add(Text(note, detail: true));
        // The registry and the installed list arrive in either order. A registry row that was selected by default, before the installed agents
        // were listed, gives way to the first installed agent; the user's own choice stays.
        if (!pickedByUser && selectedId?.StartsWith(RegistryPrefix, StringComparison.Ordinal) == true && combined.Installed.Count > 0) selectedId = combined.Installed[0].Entry.Id;
        master.SetRows(rows, selectedId);
        var previous = selectedId;
        selectedId = master.SelectedId;
        ShowPane(rebuildDetail || previous != selectedId);
    }

    /// <summary>A pinned row: icon, name, version, one line of description, and a mark for the state (installed, update available, problem).</summary>
    private Control InstalledRow(AcpAgentRowModel row)
    {
        var entry = row.Entry;
        var detail = new AcpAgentDetail(entry, AcpRows.RegistryAgent(entry, registry), row.Problem);
        var failed = updateErrors.GetValueOrDefault(entry.Id);
        Control mark;
        if (updating.Contains(entry.Id)) mark = new TextBlock { Name = "AcpUpdating_" + entry.Id, Text = "Updating…", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center };
        else if (detail.CanUpdate)
        {
            var tip = "Update to " + detail.UpdateTo;
            var update = new Button { Name = "AcpUpdate_" + entry.Id, Content = Ui.Icon("refresh", Ui.Muted), Classes = { "link" }, Padding = new Thickness(4, 2) };
            ToolTip.SetTip(update, tip);
            Avalonia.Automation.AutomationProperties.SetName(update, tip);
            update.Click += (_, _) => Update(entry.Id);
            mark = update;
        }
        else mark = row.Problem is { } problem ? StatusIcon("alertWarning", Ui.Danger, problem) : StatusIcon("check", Ui.Success, "Installed, no update available");
        var note = entry.Origin == "registry" ? entry.Version is { } version ? "v" + version : null : "Custom";
        return MasterDetail.Row(entry.Id, AcpIconFor(entry.Id), entry.Name, note, failed is null ? detail.Description.Length > 0 ? detail.Description : row.Subtitle : "Update failed: " + failed, failed, mark, detail.Registry?.NotRecommended is null ? null : "Not recommended", detail.Registry?.NotRecommended);
    }

    private Control RegistryAgentRow(AcpRegistryRowModel model)
    {
        var agent = model.Agent;
        Control action = model.CanInstall
            ? Quiet("AcpInstall_" + agent.Id, model.ActionLabel, () => Install(agent.Id))
            : new TextBlock { Name = "AcpInstalled_" + agent.Id, Text = model.ActionLabel, FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center };
        return MasterDetail.Row(RegistryPrefix + agent.Id, AcpIconFor(agent.Id), model.Title, "v" + agent.Version, agent.Description, null, action, agent.NotRecommended is null ? null : "Not recommended", agent.NotRecommended);
    }

    /// <summary>Asks in the overlay over this window; the install is requested for exactly the version and distribution the dialog showed.</summary>
#pragma warning disable TDT001 // The install confirmation; nothing awaits it, so a failure reaches the UI error guard.
    private async void ShowPlan(AcpInstallPlan plan)
#pragma warning restore TDT001
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await AcpInstallConfirm.ShowAsync(owner, plan)) return;
        // The host refuses the request if the registry moved on since the plan was made.
        await RunAsync(() => context.RequestAsync(AcpContract.Install, new AcpInstallRequest(plan.AgentId, plan.Kind, plan.Version, true)).AsTask(), agents => { selectedId = plan.AgentId; Apply(agents, true); }, "Couldn't install the agent");
    }
}