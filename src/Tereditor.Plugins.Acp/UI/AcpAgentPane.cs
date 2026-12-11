using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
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

    public IReadOnlyList<AcpAgentEntry> Enabled => list is null ? [] : AcpLauncher.Enabled(list.Agents);

    /// <summary>The plugin's default agent (<see cref="AcpSettings.DefaultAgent"/>), kept here from the settings broadcast so the chips never parse settings.</summary>
    public string DefaultId { get; set; } = "";

    /// <summary>The agents that get a chip: the enabled ones, the plugin's default agent first, then in the host's order.</summary>
    public IReadOnlyList<AcpAgentEntry> Chips() => [.. Enabled.OrderBy(agent => agent.Id == DefaultId ? 0 : 1)];

    public AcpAgentEntry? Find(string? id) => list?.Agents.FirstOrDefault(agent => agent.Id == id);

    /// <summary>The label of the child plugin serving the agent, or null: only then does a tab ask the host about the agent's own files.</summary>
    public string? ChildOf(string? id) => id is not null && list?.Children.TryGetValue(id, out var label) == true ? label : null;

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
        var next = string.Join('\n', read.Agents.Select(agent => $"{agent.Id}|{agent.Name}|{agent.Enabled}|{agent.DefaultMode}|{agent.Command}|{agent.CommandOverride}|{agent.Cwd}|{agent.Version}|{agent.Description}|{agent.TereditorSupport}|{string.Join(',', agent.McpTransports)}|{(read.Children.TryGetValue(agent.Id, out var child) ? child : "")}"));
        if (list is not null && next == key) return;
        list = read; key = next;
        context.Invalidate();
        Changed?.Invoke();
    }
}

/// <summary>
/// One ACP agent's content in the Agent pane, under its own chip: what its entry says, under the four tabs, and the sign-in the settings
/// page runs. Adding agents, the registry and each entry's editing stay in Settings › ACP, which every tab links to.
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
    private AcpCapabilitiesView? capabilities;
    private AcpChildView? child;

    public AcpAgentPane(IPluginUIContext context, AcpAgents agents, string workspaceId)
    {
        this.context = context; this.agents = agents; this.workspaceId = workspaceId;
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
        rendered = "";
        Render();
        return true;
    }

    /// <summary>The agent this content describes, for its whole life: the pane makes one content per agent chip.</summary>
    internal void Select(string id) { if (agentId == id) return; agentId = id; Render(); }

    internal void ShowTab(AgentPaneTab next) { if (tab == next) return; tab = next; Render(); }

    private static TextBlock Line(string text, bool hint = false, string? name = null) =>
        new() { Text = text, Name = name, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = hint ? Ui.Hint : Ui.Muted };

    // A path or command prints on one line, cut in the middle to the pane's width; the tooltip has the whole text.
    private static PathText PathLine(string prefix, string path, string name) =>
        new() { Name = name, Prefix = prefix, Path = path, Foreground = Ui.Hint };

    private void Render()
    {
        var entry = agents.Find(agentId);
        var childLabel = agents.ChildOf(entry?.Id);
        var key = tab + "|" + entry?.Id + "|" + entry?.Name + "|" + entry?.Version + "|" + entry?.DefaultMode + "|" + entry?.Command + "|" + entry?.TereditorSupport + "|" + (entry is null ? "" : string.Join(',', entry.McpTransports)) + "|" + workspaceId + "|" + agents.Loaded + "|" + childLabel;
        if (key == rendered) return;
        rendered = key;
        capabilities?.Retire();
        capabilities = null;
        child?.Retire();
        child = null;
        var panel = new StackPanel { Margin = new Thickness(8, 4), Spacing = 6 };
        if (entry is null)
        {
            panel.Children.Add(Line(agents.Loaded ? "This agent is no longer set up. Add one in Settings › ACP." : "Reading the ACP agents…", name: "AcpAgentNone"));
            panel.Children.Add(SettingsLink());
            body.Content = panel;
            return;
        }
        switch (tab)
        {
            case AgentPaneTab.Context:
                panel.Children.Add(Ui.Text(entry.Name, Ui.TextBrush, 13));
                if (entry.Description is { Length: > 0 } description) panel.Children.Add(Line(description));
                // The Runs line names the package (npx pkg@1.2.3, for example); the version line is left out where it already does.
                var runs = string.Join(' ', new[] { entry.CommandOverride.Length > 0 ? entry.CommandOverride : entry.Command }.Concat(entry.Args));
                if (entry.Version is { Length: > 0 } version && !AcpRows.NamesVersion(runs, version)) panel.Children.Add(Line("Version " + version, hint: true));
                panel.Children.Add(PathLine("Runs: ", runs, "AcpAgentRuns"));
                panel.Children.Add(PathLine("Folder: ", entry.Cwd.Length > 0 ? entry.Cwd : ScopedSetting.AbbreviateHomePath(workspaceId), "AcpAgentFolder"));
                // A child plugin reads the agent's own instruction files; without one the agent reports its context only in the chat.
                if (childLabel is not null) panel.Children.Add(Child(entry, childLabel, "context"));
                else panel.Children.Add(Line("The agent reports its own context in the chat."));
                panel.Children.Add(SettingsLink());
                break;
            case AgentPaneTab.Settings:
                var mode = entry.DefaultMode.Length > 0 ? entry.KnownModes.FirstOrDefault(known => known.Id == entry.DefaultMode)?.Name ?? entry.DefaultMode : "the agent's default";
                panel.Children.Add(Line("A new chat with " + entry.Name + " starts in " + mode + ".", name: "AcpAgentMode"));
                panel.Children.Add(Line("Change the mode, the launch command and the folder in Settings › ACP. Adding agents and the registry are there too.", hint: true));
                if (childLabel is not null) panel.Children.Add(Child(entry, childLabel, "settings"));
                panel.Children.Add(SettingsLink());
                break;
            case AgentPaneTab.Capabilities:
                var view = new AcpCapabilitiesView(context, entry, workspaceId);
                capabilities = view;
                panel.Children.Add(view);
                if (childLabel is not null) panel.Children.Add(Child(entry, childLabel, "capabilities"));
                panel.Children.Add(SettingsLink());
                break;
            default:
                panel.Children.Add(new AcpSignInSection(context, entry.Id));
                if (childLabel is not null) panel.Children.Add(Child(entry, childLabel, "account"));
                panel.Children.Add(SettingsLink());
                break;
        }
        body.Content = panel;
    }

    private AcpChildView Child(AcpAgentEntry entry, string label, string part) => child = new AcpChildView(context, entry, workspaceId, label, part);

    private Control SettingsLink()
    {
        var link = Ui.Button("Open ACP settings", () => context.OpenSettings(UiPages.PluginSection(AcpManifest.Id)));
        link.Name = "AcpAgentSettings";
        link.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        return link;
    }
}