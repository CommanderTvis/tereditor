using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The shared chat-agent settings section embedded on an ACP child plugin's own Settings page (for example Settings › Google Antigravity or
/// Settings › Freehand). Shows the same shared controls as Settings › ACP (<see cref="AcpAgentEditor"/>) without duplicating the child plugin's
/// own controls, and offers registry install when the child's agent is not installed yet.
/// </summary>
internal sealed class AcpChildSettingsView : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly AcpAgents agents;
    private readonly string pluginId;
    private readonly AgentChatSettingsOptions options;
    private readonly HashSet<string> updating = [];
    private readonly Dictionary<string, string> updateErrors = [];
    private readonly List<Action<string>> syncDefaults = [];
    private AcpRegistryView? registry;
    private string? registryError;
    private bool loadingRegistry;
    private IDisposable? settingsWatch;
    private IDisposable? childWatch;
    private string renderedKey = "";

    /// <summary>Told the icons this view read, so chips and tabs wear them too.</summary>
    internal Action<IReadOnlyDictionary<string, string>>? IconsRead { get; init; }

    /// <summary>Asks whether to install a plan; null shows the dialog over this window. A check sets it so no window is needed.</summary>
    internal Func<AcpInstallPlan, Task<bool>>? Confirm { get; set; }

    internal AcpChildSettingsView(IPluginUIContext context, AcpAgents agents, string pluginId, AgentChatSettingsOptions? options = null)
    {
        this.context = context;
        this.agents = agents;
        this.pluginId = pluginId;
        this.options = options ?? new();
        Name = "AcpChildSettings_" + pluginId;
        Spacing = 12;
        void OnAgentsChanged() => Render(false);
        AttachedToVisualTree += (_, _) =>
        {
            agents.Changed += OnAgentsChanged;
            settingsWatch ??= context.OnSettings<AcpSettings>(_ => SyncDefaults());
            childWatch ??= context.Subscribe(AcpContract.ChildrenChanged, _ => ReadAgents());
            ReadAgents();
            if (registry is null && !this.options.ManagesLaunch) _ = LoadRegistryAsync(false);
            Render(false);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            agents.Changed -= OnAgentsChanged;
            settingsWatch?.Dispose();
            settingsWatch = null;
            childWatch?.Dispose();
            childWatch = null;
        };
        Render(true);
    }

    private void SyncDefaults()
    {
        var defaultId = context.Settings<AcpSettings>().DefaultAgent;
        foreach (var sync in syncDefaults) sync(defaultId);
    }

    private void ReadAgents() =>
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Agents, new AcpNoParams()).AsTask(),
            list => { agents.Take(context, list); Render(false); }, "Couldn't list the agents");

    private void Save(AcpAgentEntry entry) =>
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.AddAgent, entry).AsTask(),
            list => { agents.Take(context, list); Render(false); }, "Couldn't save the agent");

    private async Task LoadRegistryAsync(bool again)
    {
        if (loadingRegistry) return;
        loadingRegistry = true;
        Render(false);
        try
        {
            await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Registry, new AcpRegistryParams(again)).AsTask(),
                view => { registry = view; registryError = null; Render(true); LoadIcons(again); }, "Couldn't read the registry",
                message => { registryError = message; Render(true); });
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (registry is not null) return;
                registryError = "the read was canceled";
                Render(true);
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => { loadingRegistry = false; Render(false); });
        }
    }

    private void LoadIcons(bool refresh) =>
        _ = Task.Run(async () =>
        {
            AcpIconSet set;
            try { set = await context.RequestAsync(AcpContract.Icons, new AcpIconParams(refresh, false)); }
            catch (Exception error) when (error is not OperationCanceledException) { return; }
            await Dispatcher.UIThread.InvokeAsync(() => IconsRead?.Invoke(set.Svgs));
        });

    private void Update(string agentId)
    {
        if (!updating.Add(agentId)) return;
        updateErrors.Remove(agentId);
        Render(true);
        _ = UpdateAsync(agentId);
    }

    private async Task UpdateAsync(string agentId)
    {
        AcpAgentList? list = null;
        try
        {
            var plan = await Task.Run(() => context.RequestAsync(AcpContract.InstallPlan, new AcpInstallPlanParams(agentId)).AsTask());
            var confirmed = Confirm is { } ask ? await ask(plan) : TopLevel.GetTopLevel(this) is Window owner && await AcpInstallConfirm.ShowAsync(owner, plan);
            if (confirmed) list = await Task.Run(() => context.RequestAsync(AcpContract.Install, new AcpInstallRequest(plan.AgentId, plan.Kind, plan.Version, true)).AsTask());
        }
        catch (Exception error) when (error is not OperationCanceledException) { updateErrors[agentId] = error.Message; }
        updating.Remove(agentId);
        if (list is not null) agents.Take(context, list);
        Render(true);
    }

    private void Install(string agentId) =>
        _ = AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.InstallPlan, new AcpInstallPlanParams(agentId)).AsTask(), ShowPlan, "Couldn't prepare the install");

#pragma warning disable TDT001 // The install confirmation; nothing awaits it, so a failure reaches the UI error guard.
    private async void ShowPlan(AcpInstallPlan plan)
#pragma warning restore TDT001
    {
        var confirmed = Confirm is { } ask ? await ask(plan) : TopLevel.GetTopLevel(this) is Window owner && await AcpInstallConfirm.ShowAsync(owner, plan);
        if (!confirmed) return;
        await AcpAgentEditor.RunAsync(context, () => context.RequestAsync(AcpContract.Install, new AcpInstallRequest(plan.AgentId, plan.Kind, plan.Version, true)).AsTask(),
            list => { agents.Take(context, list); Render(true); LoadIcons(false); }, "Couldn't install the agent");
    }

    private void Render(bool force)
    {
        var list = agents.List;
        var entries = agents.EntriesOfPlugin(pluginId);
        var registration = agents.RegistrationOf(pluginId);
        var problems = list?.Problems ?? new Dictionary<string, string>();
        var bypass = list?.Bypass ?? [];
        var key = list is null ? "unloaded" : string.Join('\n', entries.Select(entry =>
            $"{entry.Id}|{entry.Origin}|{entry.Version}|{entry.TereditorSupport}|{string.Join(',', entry.KnownModes.Select(mode => mode.Id + "=" + mode.Name))}|{bypass.Contains(entry.Id)}|{problems.GetValueOrDefault(entry.Id)}|{updating.Contains(entry.Id)}|{updateErrors.GetValueOrDefault(entry.Id)}|{AcpRows.RegistryAgent(entry, registry)?.Version}"))
            + "|" + (registration is null ? "" : string.Join(',', registration.AgentIds))
            + "|" + (registry is null ? "noreg" : registry.FetchedAt + ":" + registry.Agents.Count)
            + "|" + (registryError ?? "")
            + "|" + loadingRegistry;
        if (!force && key == renderedKey) return;
        renderedKey = key;
        syncDefaults.Clear();
        Children.Clear();

        if (entries.Count > 0)
        {
            IsVisible = true;
            var editorOptions = new AcpAgentEditorOptions
            {
                Embedded = true,
                ShowHeader = entries.Count > 1,
                ManagesLaunch = options.ManagesLaunch,
                ManagedEnvironment = options.ManagedEnvironment
            };
            for (var index = 0; index < entries.Count; index++)
            {
                if (index > 0) Children.Add(new Border { Height = 1, Background = Ui.BorderBrush });
                var entry = entries[index];
                var built = AcpAgentEditor.Build(
                    context,
                    entry,
                    registry,
                    problems.GetValueOrDefault(entry.Id),
                    hasChild: true,
                    bypass: bypass.Contains(entry.Id),
                    isUpdating: updating.Contains(entry.Id),
                    updateError: updateErrors.GetValueOrDefault(entry.Id),
                    save: Save,
                    update: Update,
                    reinstall: Install,
                    remove: null,
                    options: editorOptions);
                syncDefaults.Add(built.SyncDefault);
                Children.Add(built.Panel);
            }
            return;
        }

        if (options.ManagesLaunch)
        {
            IsVisible = false;
            return;
        }

        IsVisible = true;
        var expected = registration?.AgentIds ?? [];
        var match = registry?.Agents.FirstOrDefault(agent => expected.Contains(agent.Id, StringComparer.Ordinal));
        if (match is not null)
        {
            var model = AcpRows.Registry(registry!, list?.Agents ?? [], null).FirstOrDefault(row => row.Agent.Id == match.Id);
            var (panel, _) = AcpAgentEditor.BuildRegistryInstall(match, model, Install, showTitle: false, showTrustNotice: true);
            Children.Add(panel);
            return;
        }
        if (list is null || registry is null && registryError is null)
        {
            Children.Add(AcpAgentEditor.Text("Checking available chat agent…", detail: true));
            return;
        }
        if (registryError is not null)
        {
            Children.Add(AcpAgentEditor.Text("The agent registry could not be read (" + registryError + ").", detail: true));
            var retry = Ui.Button("Try again", () => _ = LoadRegistryAsync(true));
            retry.Name = "AcpChildRegistryRetry";
            retry.HorizontalAlignment = HorizontalAlignment.Left;
            Children.Add(retry);
            return;
        }
        Children.Add(AcpAgentEditor.Text("No chat agent is set up yet. You can add a custom one in Settings › ACP.", detail: true));
        var openAcp = AcpAgentEditor.Quiet("AcpChildOpenAcp", "Open ACP settings", () => context.OpenSettings(UiPages.PluginSection(AcpManifest.Id)));
        openAcp.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(openAcp);
    }
}