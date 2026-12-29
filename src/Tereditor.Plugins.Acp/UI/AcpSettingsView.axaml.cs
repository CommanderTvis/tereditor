using Avalonia;
using Avalonia.Controls;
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
/// follow under a Registry heading, each with an Install action. Any agent served by an active child plugin collapses to at most one row that
/// links to that plugin's own Settings page; turning the plugin off returns it here.
/// </summary>
internal sealed partial class AcpSettingsView : Grid
{
    private const string RegistryPrefix = "registry:";
    private const string ChildPrefix = "child:";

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
    // The child plugin serving each agent, as the host's last list said: its name, its id and every active child's registry agent ids.
    private IReadOnlyDictionary<string, string> children = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> childPlugins = new Dictionary<string, string>();
    private IReadOnlyList<AcpChildRegistration> childRegistrations = [];
    private IReadOnlyList<string> bypass = [];
    private IDisposable? childWatch;
    private IDisposable? settingsWatch;
    // The selected row ("registry:" for an uninstalled registry agent, "child:" for an active child plugin) and the id its pane was built for;
    // the pane is kept across list refreshes so typing is not interrupted.
    private string? selectedId;
    // Whether the user chose a row. Until then the default selection follows the installed agents, see RenderList.
    private bool pickedByUser;
    private string? paneId;
    // What can be done with the pane's agent now, in the menu's order; null in the list is a separator. The pane's buttons and the row's menu share it.
    private Func<IReadOnlyList<AcpPaneAction?>>? paneActions;
    // Agents being updated right now, and why the last update of an agent failed.
    private readonly HashSet<string> updating = [];
    private readonly Dictionary<string, string> updateErrors = [];

    /// <summary>Told every agent list the host returns here (a read, an add, an edit, a removal, an install), so the Agent pane's chips follow at once.</summary>
    internal Action<AcpAgentList>? Listed { get; init; }

    /// <summary>Told the icons this page read, so the Agent pane's chips wear them too.</summary>
    internal Action<IReadOnlyDictionary<string, string>>? IconsRead { get; init; }

    /// <summary>Asks whether to install a plan; null shows the dialog over this window. A check sets it so no window is needed.</summary>
    internal Func<AcpInstallPlan, Task<bool>>? Confirm { get; set; }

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
            // A child plugin turned on or off moves its agents between Settings › ACP and its own page, so the list is read again.
            childWatch ??= context.Subscribe(AcpContract.ChildrenChanged, _ => ReadAgents(false));
            ReadAgents(true);
            if (registry is null) _ = LoadRegistryAsync(false);
        };
        RenderAll(true);
    }

    private void ReadAgents(bool rebuildDetail) =>
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Agents, new AcpNoParams()).AsTask(), agents => Apply(agents, rebuildDetail), "Couldn't list the agents");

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

    private static string ChildSignature(IReadOnlyDictionary<string, string> plugins, IReadOnlyDictionary<string, string> labels, IReadOnlyList<AcpChildRegistration> registrations) =>
        string.Join('|', plugins.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value + ":" + labels.GetValueOrDefault(pair.Key)))
        + "\n" + string.Join('|', registrations.OrderBy(item => item.PluginId, StringComparer.Ordinal).Select(item => item.PluginId + ":" + item.Label + ":" + string.Join(',', item.AgentIds)));

    /// <summary>Keeps a list from the host; true when the active child plugins changed, so the list and pane are rebuilt.</summary>
    private bool Take(AcpAgentList agents)
    {
        var before = ChildSignature(childPlugins, children, childRegistrations);
        configured = agents.Agents;
        problems = agents.Problems;
        children = agents.Children;
        childPlugins = agents.ChildPlugins;
        childRegistrations = agents.ChildRegistrations;
        bypass = agents.Bypass;
        Listed?.Invoke(agents);
        return ChildSignature(childPlugins, children, childRegistrations) != before;
    }

    private (string PluginId, string Label)? ChildOfConfigured(AcpAgentEntry entry)
    {
        if (!childPlugins.TryGetValue(entry.Id, out var pluginId)) return null;
        var label = children.GetValueOrDefault(entry.Id) ?? childRegistrations.FirstOrDefault(item => item.PluginId == pluginId)?.Label ?? entry.Name;
        return (pluginId, label);
    }

    private (string PluginId, string Label)? ChildOfRegistry(AcpRegistryAgent agent) =>
        childRegistrations.FirstOrDefault(item => item.AgentIds.Contains(agent.Id, StringComparer.Ordinal)) is { } child ? (child.PluginId, child.Label) : null;

    private string ChildLabel(string pluginId)
    {
        if (childRegistrations.FirstOrDefault(item => item.PluginId == pluginId)?.Label is { } registered) return registered;
        var agentId = childPlugins.FirstOrDefault(pair => pair.Value == pluginId).Key;
        return agentId is not null && children.TryGetValue(agentId, out var label) ? label : pluginId;
    }

    private void RenderAll(bool rebuildDetail)
    {
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        defaultNote.IsVisible = AcpLauncher.DefaultIsMissing(defaultId, configured);
        defaultNote.Text = defaultNote.IsVisible ? "The agent chosen as default is no longer in the list. The New ACP chat button asks until you choose another." : "";
        RenderList(rebuildDetail);
    }

    /// <summary>Shows the selected row's pane: a child plugin handoff, the settings of a generic installed agent, the facts and Install of a registry agent, or a hint.</summary>
    private void ShowPane(bool rebuild)
    {
        if (!rebuild && paneId == selectedId && master.Detail.Content is not null) return;
        paneId = selectedId;
        paneActions = null;
        Control pane;
        if (selectedId is null) pane = AcpAgentEditor.Text("Choose an agent in the list.", detail: true);
        else if (selectedId.StartsWith(ChildPrefix, StringComparison.Ordinal))
        {
            var pluginId = selectedId[ChildPrefix.Length..];
            pane = new Border { Name = "AcpChildPane_" + pluginId, Padding = new Thickness(8, 4, 8, 12), Child = BuildChildDetail(pluginId) };
        }
        else if (selectedId.StartsWith(RegistryPrefix, StringComparison.Ordinal))
        {
            var id = selectedId[RegistryPrefix.Length..];
            pane = registry?.Agents.FirstOrDefault(agent => agent.Id == id) is { } agent
                ? new Border { Name = "AcpRegistryPane_" + id, Padding = new Thickness(8, 4, 8, 12), Child = BuildRegistryDetail(agent) }
                : AcpAgentEditor.Text("Choose an agent in the list.", detail: true);
        }
        else if (configured.FirstOrDefault(entry => entry.Id == selectedId) is { } entry)
            pane = new Border { Name = "AcpAgentSettings_" + entry.Id, Padding = new Thickness(8, 4, 8, 12), Child = BuildDetail(entry) };
        else pane = AcpAgentEditor.Text("Choose an agent in the list.", detail: true);
        master.Detail.Content = pane;
    }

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

    /// <summary>The handoff pane for an agent served by an active child plugin: says where to configure it and links there.</summary>
    private Control BuildChildDetail(string pluginId)
    {
        var label = ChildLabel(pluginId);
        var panel = new StackPanel { Name = "AcpChildSettingsPane_" + pluginId, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        panel.Children.Add(AcpAgentEditor.Text($"Everything for {label} is configured in Settings › {label}."));
        panel.Children.Add(AcpAgentEditor.Text($"Turn off the {label} plugin in Settings › Plugins to configure or remove its ACP agent here.", detail: true));
        var open = new AcpPaneAction("OpenSettings", $"Open {label} settings", () => context.OpenSettings(UiPages.PluginSection(pluginId)));
        var plugin = new AcpPaneAction("OpenPlugin", $"Show the {label} plugin", () => context.OpenSettings(UiPages.PluginCard(pluginId)));
        var button = open.Button("AcpOpenChildSettings");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(button);
        var showPlugin = AcpAgentEditor.Quiet("AcpOpenPlugin", plugin.Label, plugin.Run);
        showPlugin.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(showPlugin);
        paneActions = () => [open, plugin];
        return panel;
    }

    /// <summary>The pane of a registry agent that is not installed: what it is, where it comes from and Install. The trust notice is the one above the list.</summary>
    private Control BuildRegistryDetail(AcpRegistryAgent agent)
    {
        var model = AcpRows.Registry(registry!, configured, null).FirstOrDefault(row => row.Agent.Id == agent.Id);
        var (panel, actions) = AcpAgentEditor.BuildRegistryInstall(agent, model, Install, showTitle: true, showTrustNotice: false);
        paneActions = () => actions;
        return panel;
    }

    /// <summary>Saves an edited agent; the list refreshes and the pane stays as typed.</summary>
    private void Save(AcpAgentEntry entry) =>
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.AddAgent, entry).AsTask(), agents => Apply(agents, false), "Couldn't save the agent");

    private Control BuildDetail(AcpAgentEntry entry)
    {
        var built = AcpAgentEditor.Build(
            context,
            entry,
            registry,
            problems.GetValueOrDefault(entry.Id),
            hasChild: children.ContainsKey(entry.Id),
            bypass: bypass.Contains(entry.Id),
            isUpdating: updating.Contains(entry.Id),
            updateError: updateErrors.GetValueOrDefault(entry.Id),
            save: Save,
            update: Update,
            reinstall: Install,
            remove: item => _ = RemoveAsync(item));
        paneActions = built.Actions;
        return built.Panel;
    }

    /// <summary>The mode a new chat starts in; forwarded to the shared <see cref="AcpAgentEditor.DefaultModePicker"/>.</summary>
    internal static Control? DefaultModePicker(AcpAgentEntry entry, Action<string> save, bool bypass = false) =>
        AcpAgentEditor.DefaultModePicker(entry, save, bypass);

    private async Task RemoveAsync(AcpAgentEntry entry)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !await AcpInstallConfirm.ShowRemoveAsync(owner, entry)) return;
        await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.RemoveAgent, new AcpChooseParams("", "", entry.Id)).AsTask(), agents => Apply(agents, true), "Couldn't remove the agent");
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
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.InstallPlan, new AcpInstallPlanParams(agentId)).AsTask(), ShowPlan, "Couldn't prepare the install");

    /// <summary>The Add custom agent popup, in the overlay. The new agent is selected in the list once the host has saved it.</summary>
#pragma warning disable TDT001 // The Add custom agent button; nothing awaits it, so a failure reaches the UI error guard.
    private async void AddCustom()
#pragma warning restore TDT001
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (await AcpCustomForm.ShowAsync(owner, configured) is not { } entry) return;
        await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.AddAgent, entry).AsTask(), agents => Apply(agents, true), "Couldn't add the agent");
    }

    private Control BuildPage()
    {
        var panel = new Grid { Name = "AcpBrowser", RowSpacing = 8, RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        panel.Children.Add(AcpAgentEditor.TrustNotice("AcpBrowserTrust"));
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
            await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Registry, new AcpRegistryParams(again)).AsTask(), view => { registry = view; registryError = null; RenderAll(true); LoadIcons(again); }, "Couldn't read the registry",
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
        var query = search.Text?.Trim() ?? "";
        bool Match(params string?[] fields) => query.Length == 0 || fields.Any(field => field?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);

        var shownChildren = new HashSet<string>(StringComparer.Ordinal);
        var installedItems = new List<(string Sort, string Id, Control Row)>();
        foreach (var row in AcpRows.Agents(configured, registry, problems, defaultId))
        {
            if (ChildOfConfigured(row.Entry) is not null) continue;
            if (!Match(row.Entry.Name, row.Entry.Id, row.Entry.Description, AcpRows.RegistryAgent(row.Entry, registry)?.Description)) continue;
            installedItems.Add((row.Entry.Name, row.Entry.Id, InstalledRow(row)));
        }
        foreach (var group in configured.Select(entry => (Entry: entry, Child: ChildOfConfigured(entry))).Where(item => item.Child is not null).GroupBy(item => item.Child!.Value.PluginId, StringComparer.Ordinal))
        {
            var (pluginId, label) = group.First().Child!.Value;
            var entries = group.Select(item => item.Entry).ToArray();
            if (!Match(label, pluginId) && !entries.Any(entry => Match(entry.Name, entry.Id, entry.Description, AcpRows.RegistryAgent(entry, registry)?.Description))) continue;
            shownChildren.Add(pluginId);
            var iconId = entries.FirstOrDefault(entry => icons.ContainsKey(entry.Id))?.Id ?? entries[0].Id;
            installedItems.Add((label, ChildPrefix + pluginId, ChildRow(pluginId, label, iconId)));
        }
        installedItems.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Sort, b.Sort));

        var availableRows = new List<Control>();
        if (registry is not null)
        {
            foreach (var model in AcpRows.Registry(registry, configured, null).Where(row => configured.All(entry => entry.Origin != "registry" || entry.Id != row.Agent.Id)))
            {
                if (ChildOfRegistry(model.Agent) is { } child)
                {
                    if (shownChildren.Contains(child.PluginId)) continue;
                    if (!Match(child.Label, child.PluginId, model.Agent.Name, model.Agent.Description, model.Agent.Id)) continue;
                    shownChildren.Add(child.PluginId);
                    availableRows.Add(ChildRow(child.PluginId, child.Label, model.Agent.Id));
                    continue;
                }
                if (!Match(model.Agent.Name, model.Agent.Description, model.Agent.Id)) continue;
                availableRows.Add(RegistryAgentRow(model));
            }
        }

        var rows = new List<Control>();
        if (installedItems.Count > 0) rows.Add(MasterDetail.Group("Installed", "Installed"));
        rows.AddRange(installedItems.Select(item => item.Row));
        if (registry is not null)
        {
            rows.Add(MasterDetail.Group("Registry", "Registry"));
            rows.AddRange(availableRows);
        }
        var notes = new List<string>();
        if (registryError is not null && registry is null) notes.Add("The registry could not be read (" + registryError + "). Installed agents are listed; press the refresh button to try again.");
        else if (registry is null) notes.Add("Loading the registry…");
        if (installedItems.Count == 0 && query.Length == 0) notes.Add("No agents installed. Install one from the registry, or add a custom agent.");
        if (registry is not null && availableRows.Count == 0) notes.Add(query.Length == 0 ? "Every registry agent is installed." : "No agent matches the search.");
        notesPanel.Children.Clear();
        foreach (var note in notes) notesPanel.Children.Add(AcpAgentEditor.Text(note, detail: true));
        // The registry and the installed list arrive in either order. A registry row that was selected by default, before the installed agents
        // were listed, gives way to the first installed agent; the user's own choice stays.
        if (!pickedByUser && selectedId?.StartsWith(RegistryPrefix, StringComparison.Ordinal) == true && installedItems.Count > 0) selectedId = installedItems[0].Id;
        master.SetRows(rows, selectedId);
        var previous = selectedId;
        selectedId = master.SelectedId;
        ShowPane(rebuildDetail || previous != selectedId);
    }

    /// <summary>One row for a child plugin whose agent is configured on its own Settings page: icon, label, where to configure it and a link there.</summary>
    private Control ChildRow(string pluginId, string label, string iconAgentId)
    {
        var open = AcpAgentEditor.Quiet("AcpOpenChildSettings_" + pluginId, "Open settings", () => context.OpenSettings(UiPages.PluginSection(pluginId)));
        return MasterDetail.Row(ChildPrefix + pluginId, AcpIconFor(iconAgentId), label, null, $"Configured in Settings › {label}", null, open);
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
            ? AcpAgentEditor.Quiet("AcpInstall_" + agent.Id, model.ActionLabel, () => Install(agent.Id))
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
        await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Install, new AcpInstallRequest(plan.AgentId, plan.Kind, plan.Version, true)).AsTask(), agents => { selectedId = plan.AgentId; Apply(agents, true); }, "Couldn't install the agent");
    }
}