using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// What the Agent pane knows of the configured ACP agents: a copy read from the host, so the chips and their content answer from memory.
/// Every list the host returns (a read, an add, an edit, a removal, an install) is taken here, so the chips follow the user's changes at once.
/// </summary>
internal sealed class AcpAgents
{
    private AcpAgentList? list;
    private string key = "";

    /// <summary>Raised on the UI thread after the list changed.</summary>
    public event Action? Changed;

    /// <summary>False until the host has answered once.</summary>
    public bool Loaded => list is not null;

    /// <summary>The last agent list the host returned, or null before the first read.</summary>
    public AcpAgentList? List => list;

    public IReadOnlyList<AcpAgentEntry> Enabled => list is null ? [] : AcpLauncher.Enabled(list.Agents);

    /// <summary>The plugin's default agent (<see cref="AcpSettings.DefaultAgent"/>), kept here from the settings broadcast so the chips never parse settings.</summary>
    public string DefaultId { get; set; } = "";

    /// <summary>
    /// The agents that get a chip: the enabled ones, the plugin's default agent first, then in the host's order, then a child's terminal agent that
    /// has no configured one.
    /// </summary>
    public IReadOnlyList<AcpAgentEntry> Chips() => [.. Enabled.OrderBy(agent => agent.Id == DefaultId ? 0 : 1), .. TerminalOnly];

    private IEnumerable<AcpAgentEntry> TerminalOnly => (list?.Terminals.Values ?? []).Where(entry => entry.Origin == "terminal");

    public AcpAgentEntry? Find(string? id) => list?.Agents.FirstOrDefault(agent => agent.Id == id) ?? TerminalOnly.FirstOrDefault(entry => entry.Id == id);

    /// <summary>The entry the pane shows for a terminal whose agent record has this kind, or null when no child plugin runs it.</summary>
    public AcpAgentEntry? OfTerminal(string? kind) => kind is not null && list?.Terminals.TryGetValue(kind, out var entry) == true ? entry : null;

    /// <summary>The label of the child plugin serving the agent, or null: only then does a tab ask the host about the agent's own files.</summary>
    public string? ChildOf(string? id) => id is not null && list?.Children.TryGetValue(id, out var label) == true ? label : null;

    /// <summary>Whether the agent's chats can skip permission questions.</summary>
    public bool SkipsPermissions(string id) => list?.Bypass.Contains(id) == true;

    /// <summary>The id of the child plugin serving the agent, or null.</summary>
    public string? PluginOf(string? id) => id is null ? null : list?.ChildPlugins.GetValueOrDefault(id);

    /// <summary>The enabled agent a child plugin serves, the plugin's default agent first; null when none is set up.</summary>
    public AcpAgentEntry? OfPlugin(string pluginId) => Enabled.OrderBy(agent => agent.Id == DefaultId ? 0 : 1).FirstOrDefault(agent => list?.ChildPlugins.GetValueOrDefault(agent.Id) == pluginId);

    /// <summary>Every configured agent (enabled or disabled) served by <paramref name="pluginId"/>.</summary>
    public IReadOnlyList<AcpAgentEntry> EntriesOfPlugin(string pluginId) =>
        list is null ? [] : [.. list.Agents.Where(agent => list.ChildPlugins.GetValueOrDefault(agent.Id) == pluginId)];

    /// <summary>The active child registration of <paramref name="pluginId"/>, or null.</summary>
    public AcpChildRegistration? RegistrationOf(string pluginId) =>
        list?.ChildRegistrations.FirstOrDefault(child => child.PluginId == pluginId);

    /// <summary>Reads the agents again off the UI thread (the host's own list, no agent runs); see <see cref="Take"/>.</summary>
    public void Refresh(IPluginUIContext context) => _ = Task.Run(async () =>
    {
        try
        {
            var read = await context.RequestAsync(AcpContract.Agents, new AcpNoParams());
            Dispatcher.UIThread.Post(() => Take(context, read));
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    });

    /// <summary>Takes a list the host returned, on the UI thread; when it differs, invalidates the plugin's contributions and raises <see cref="Changed"/>.</summary>
    public void Take(IPluginUIContext context, AcpAgentList read)
    {
        var next = string.Join('\n', read.Terminals.Select(pair => $"{pair.Key}={pair.Value.Id}"))
            + "\n" + string.Join('\n', read.ChildRegistrations.Select(child => $"{child.PluginId}:{child.Label}:{string.Join(',', child.AgentIds)}"))
            + "\n" + string.Join(',', read.Bypass)
            + "\n" + string.Join('\n', read.Agents.Concat(read.Terminals.Values).Select(agent =>
                $"{agent.Id}|{agent.Name}|{agent.Enabled}|{agent.DefaultMode}|{agent.Command}|{agent.CommandOverride}|{agent.Origin}|{string.Join('\u001f', agent.Args)}|{agent.UseDefaultArgs}|{string.Join('\u001f', agent.ArgsOverride)}|{string.Join('\u001f', agent.Env.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))}|{agent.Cwd}|{agent.Version}|{agent.Description}|{agent.TereditorSupport}|{string.Join(',', agent.McpTransports)}|{string.Join(',', agent.KnownModes.Select(mode => mode.Id + "=" + mode.Name))}|{read.Problems.GetValueOrDefault(agent.Id)}|{(read.Children.TryGetValue(agent.Id, out var child) ? child : "")}|{read.ChildPlugins.GetValueOrDefault(agent.Id)}"));
        if (list is not null && next == key) return;
        list = read; key = next;
        context.Invalidate();
        Changed?.Invoke();
    }
}

/// <summary>
/// One ACP agent's content in the Agent pane, under its own chip: what its entry says, under the four tabs, and the sign-in the settings
/// page runs. Adding agents, the registry and each entry's editing stay in Settings › ACP, which the Settings tab links to.
/// </summary>
internal sealed class AcpAgentPane : DockPanel
{
    private readonly IPluginUIContext context;
    private readonly AcpAgents agents;
    private readonly ContentControl body = new() { HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
    private string workspaceId;
    private string? agentId;
    private AgentPaneTab tab = AgentPaneTab.Context;
    private string rendered = "";
    private AcpTab? shown;
    private readonly AcpTabIcons? tabIcons;
    // The Context tab's words about the session, kept across renders so it remembers the focus.
    private (AgentSessionHeading View, string Key)? heading;
    private TabRef? focus;

    public AcpAgentPane(IPluginUIContext context, AcpAgents agents, string workspaceId, AcpTabIcons? tabIcons = null)
    {
        this.context = context; this.agents = agents; this.tabIcons = tabIcons; this.workspaceId = workspaceId;
        Name = "AcpAgentPane";
        Background = Ui.Sidebar;
        Children.Add(new ScrollViewer { Name = "AcpAgentBody", Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        void Changed() => Render();
        AttachedToVisualTree += (_, _) => { agents.Changed += Changed; Render(); };
        DetachedFromVisualTree += (_, _) => agents.Changed -= Changed;
    }

    internal bool Retarget(string next)
    {
        if (next == workspaceId) return true;
        workspaceId = next;
        focus = null;
        heading?.View.Retarget(next);
        rendered = "";
        Render();
        return true;
    }

    /// <summary>The agent this content describes, for its whole life: the pane makes one content per agent chip.</summary>
    internal void Select(string id) { if (agentId == id) return; agentId = id; Render(); }

    internal void ShowTab(AgentPaneTab next) { if (tab == next) return; tab = next; Render(); }

    internal void Focus(TabRef? tab)
    {
        focus = tab;
        heading?.View.Focus(tab);
    }

    // Without a child plugin the agent reports its context only in the chat.
    private AgentSessionHeading Heading(AcpAgentEntry entry, string? childLabel)
    {
        var key = entry.Id + "|" + entry.Name + "|" + entry.Origin + "|" + childLabel;
        if (heading is { } held && held.Key == key) return held.View;
        var view = new AgentSessionHeading(context, workspaceId, "AcpContextIntro", entry.Name,
            $"Showing what a new {entry.Name} {(entry.Origin == "terminal" ? "session" : "chat")} here would load",
            childLabel is null ? "The agent reports its own context in the chat." : AgentContextList.OpenHint,
            tab => agents.OfTerminal(tab.Agent?.Kind)?.Id == entry.Id, new PluginChatClient(context), AcpContract.DocumentScheme,
            (workspace, chat) => tabIcons?.AgentOf(workspace, chat) == entry.Id);
        view.Focus(focus);
        heading = (view, key);
        return view;
    }

    private void Render()
    {
        var entry = agents.Find(agentId);
        var childLabel = agents.ChildOf(entry?.Id);
        var childPlugin = agents.PluginOf(entry?.Id);
        var key = tab + "|" + entry?.Id + "|" + entry?.Name + "|" + entry?.Version + "|" + entry?.DefaultMode + "|" + entry?.Command + "|" + (entry is null ? "" : string.Join('\u001f', entry.Args)) + "|" + (entry is null ? "" : AcpEntryText.CommandLine(entry)) + "|" + entry?.Cwd + "|" + entry?.Description + "|" + entry?.TereditorSupport + "|" + (entry is null ? "" : string.Join(',', entry.McpTransports)) + "|" + workspaceId + "|" + agents.Loaded + "|" + childLabel + "|" + childPlugin;
        if (key == rendered) return;
        rendered = key;
        shown?.Retire();
        shown = null;
        if (entry is null)
        {
            var missing = new StackPanel();
            missing.Children.Add(AgentCapabilities.Line(agents.Loaded ? "This agent is no longer set up. Add one in Settings › ACP." : "Reading the ACP agents…", "AcpAgentNone"));
            var link = SettingsLink(context);
            link.Margin = new Thickness(8, 0);
            missing.Children.Add(link);
            body.Content = missing;
            return;
        }
        body.Content = shown = tab switch
        {
            AgentPaneTab.Context => new AcpContextTab(context, entry, workspaceId, childLabel, Heading(entry, childLabel)),
            AgentPaneTab.Settings => new AcpSettingsTab(context, entry, workspaceId, childLabel, childPlugin),
            AgentPaneTab.Capabilities => new AcpCapabilitiesView(context, entry, workspaceId, childLabel, childPlugin),
            _ => new AcpAccountTab(context, entry, workspaceId, childLabel)
        };
    }

    /// <summary>The button that opens the child plugin's own Settings page while one serves the agent, else Settings › ACP.</summary>
    internal static Button SettingsLink(IPluginUIContext context, AcpAgentEntry? entry = null, string? childPlugin = null, string? childLabel = null)
    {
        var own = childPlugin is not null;
        var name = childLabel ?? entry?.Name ?? "agent";
        var link = Ui.Button(own ? $"Open {name} settings" : "Open ACP settings", () => context.OpenSettings(UiPages.PluginSection(own ? childPlugin! : AcpManifest.Id)));
        link.Name = "AcpAgentSettings";
        link.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        return link;
    }
}