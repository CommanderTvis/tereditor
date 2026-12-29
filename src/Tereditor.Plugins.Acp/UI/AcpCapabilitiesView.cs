using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Capabilities tab of one ACP agent, in the shared layout (<see cref="AgentCapabilities"/>): the title with the add button; tereditor's tools
/// row, whose count button opens a popup (<see cref="TereditorToolsPopup"/>), or its plain note when the agent cannot take them; one band per kind
/// of thing, the MCP servers the user added in tereditor (<see cref="AcpMcpServers"/>) with those of the agent's own files; and at the foot what
/// tereditor gives the agent and what its child plugin remarks. Every list is read off the UI thread when the tab is built.
/// </summary>
internal sealed class AcpCapabilitiesView : AcpTab
{
    private static readonly (string Kind, string Title)[] Kinds = [("mcp", "MCP servers"), ("plugin", "Plugins"), ("skill", "Skills"), ("hook", "Hooks")];

    private readonly ContentControl list = new() { Name = "AcpToolsList" };
    private readonly StackPanel sections = new() { Name = "AcpCapabilitySections" };
    private readonly StackPanel foot = new();
    private readonly TextBlock support, applies = AgentCapabilities.Hint(AcpMcpDialog.AppliesNote, "AcpMcpApplies");
    private readonly AcpMcpServers servers;
    private AcpChildInfo? child;
    private IDisposable? languageWatch;
    private int toolsRead;
    private readonly bool terminal;
    private readonly string? childPlugin;
    private bool takesSkills;
    // Where each skill tereditor added came from, by its SKILL.md.
    private IReadOnlyDictionary<string, string> origins = new Dictionary<string, string>();

    // An agent that gets both gets no line here: the tereditor tools row above already says what it gets. The settings page keeps its line.
    private static string Support(AcpAgentEntry entry) => entry.Origin != "terminal" ? (entry.TereditorSupport == "both" ? "" : AcpEntryText.SupportLine(entry.TereditorSupport))
        : entry.TereditorSupport == "both" ? "Sessions that tereditor starts get its tools and instructions."
        : $"Sessions get neither tereditor's tools nor its instructions. {entry.Name}'s settings say why.";

    public AcpCapabilitiesView(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel, string? childPlugin = null) : base(context, entry, workspaceId, childLabel)
    {
        Name = "AcpCapabilities";
        servers = new AcpMcpServers(context, entry, this, () => Retired, Sections);
        // The servers added here travel in a chat's session/new, so a terminal session gets none of them and nothing can be added.
        terminal = entry.Origin == "terminal";
        this.childPlugin = childPlugin;
        Children.Add(AgentCapabilities.Header(entry.Name, "Acp",
        [
            .. terminal ? Array.Empty<AgentAddItem>() : [new AgentAddItem("mcp", "MCP server…", servers.Add, () => servers.Ready)],
            // Only a child plugin knows where its agent's skills are; one that names no folder leaves the entry off.
            .. childPlugin is null ? Array.Empty<AgentAddItem>() : [AgentSkillDialog.AddItem(() => _ = AddSkillAsync()) with { Enabled = () => takesSkills }]
        ]));
        Children.Add(list);
        Children.Add(sections);
        var supportLine = Support(entry);
        support = AgentCapabilities.Hint(supportLine, "AcpAgentSupport");
        support.IsVisible = supportLine.Length > 0;
        Children.Add(support);
        Children.Add(applies);
        Children.Add(foot);
        Sections();
        // While shown, a change of Enable LSP, or the host's word that a tool was turned on or off, reads the list again.
        // The word is not heard while the tab is away, so coming back reads again.
        IDisposable? changes = null;
        var away = false;
        AttachedToVisualTree += (_, _) =>
        {
            if (!terminal) servers.Watch();
            languageWatch = context.WatchHost(host => host.AppSettings.LspEnabled, (_, _) => ReadTools());
            changes = context.Subscribe(AgentToolsContract.Changed, _ => ReadTools());
            if (away) ReadTools();
        };
        DetachedFromVisualTree += (_, _) => { servers.Unwatch(); languageWatch?.Dispose(); languageWatch = null; changes?.Dispose(); changes = null; away = true; };
        if (!terminal) servers.Read();
        ReadChild();
        ReadSkills();
        // An agent that takes neither server form gets no tools from tereditor: no request, only the plain note.
        if (entry.TereditorSupport is "instructions" or "none")
        {
            list.Content = NoTools();
            return;
        }
        list.Content = TereditorToolsRow.Create(TereditorToolsState.Unconfirmed, [], "Reading the tools…");
        ReadTools();
    }

    private void ReadSkills()
    {
        if (Retired || childPlugin is null) return;
        _ = Task.Run(async () =>
        {
            var takes = false;
            try { takes = (await context.RequestAsync(AgentSkillsContract.Folders, new AgentSkillQuery(workspaceId, childPlugin)))?.Folders.Any(folder => folder.Own) == true; }
            catch (Exception error) when (error is not OperationCanceledException) { }
            var from = (takes ? await AgentSkillsSection.ReadAsync(context, workspaceId, childPlugin) : []).Where(skill => skill.From.Length > 0).DistinctBy(skill => skill.Path).ToDictionary(skill => skill.Path, skill => skill.From);
            Dispatcher.UIThread.Post(() =>
            {
                if (Retired) return;
                (takesSkills, origins) = (takes, from);
                if (from.Count > 0) Sections();
            });
        });
    }

    private async Task AddSkillAsync()
    {
        if (childPlugin is null || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await AgentSkillDialog.ShowAsync(context, owner, workspaceId, childPlugin) || Retired) return;
        ReadChild();
        ReadSkills();
    }

    private void ReadTools()
    {
        if (Retired || Entry.TereditorSupport is "instructions" or "none") return;
        var mine = ++toolsRead;
        var entry = Entry;
        _ = Task.Run(async () =>
        {
            ListedTools read;
            try { read = await context.RequestAsync(AgentToolsContract.Tools, new AgentToolsParams(workspaceId, Entry.Id)) ?? new([], "tereditor sent no tool list."); }
            catch (Exception error) when (error is not OperationCanceledException) { read = new([], "The tools could not be read: " + error.Message); }
            Dispatcher.UIThread.Post(() => { if (mine == toolsRead) ShowTools(read); });
        });
    }

    private Control NoTools() =>
        TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], terminal
            ? $"tereditor gives {Entry.Name} no tools now. Its settings turn them on, and an old version cannot take them."
            : $"tereditor gives {Entry.Name} no tools of its own. The agent takes no tereditor server, or this host has none to give it.");

    private void ShowTools(ListedTools read)
    {
        if (Retired) return;
        // A chat may have started since the pane read its agents: the host's answer says what the agent last took.
        if (read.Support is { } current && current != Entry.TereditorSupport)
        {
            Entry = Entry with { TereditorSupport = current };
            support.Text = Support(Entry);
            support.IsVisible = support.Text.Length > 0;
        }
        if (Entry.TereditorSupport is "instructions" or "none") { list.Content = NoTools(); return; }
        if (read.Error.Length > 0) { list.Content = TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], read.Error); return; }
        if (read.Groups.Count == 0) { list.Content = TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], "tereditor lists no tools for this project."); return; }
        IReadOnlyList<AgentToolGroup> groups = [.. read.Groups.Select(group => new AgentToolGroup(group.Source, [.. group.Tools.Select(tool => new AgentTool(tool.Name, tool.Description))]))];
        // The shared row shows the count button; the list with descriptions is in its popup, so the tab stays short. Before the first chat
        // nobody knows whether the agent takes the tools, and the row says so.
        var state = Entry.TereditorSupport.Length == 0 ? TereditorToolsState.Unconfirmed : TereditorToolsState.Provided;
        list.Content = TereditorToolsRow.Create(state, groups, agentName: Entry.Name);
    }

    protected override void Show(AcpChildInfo info)
    {
        child = info;
        foot.Children.Clear();
        if (info.Answer is { } answer) foot.Children.AddRange(Gaps(answer, "capabilities"));
        Sections();
    }

    // The bands, from whatever has been read: "nothing is configured" is said only once every list has answered.
    private void Sections()
    {
        if (Retired) return;
        var shown = new List<Control?>();
        var added = servers.Rows().ToArray();
        applies.IsVisible = added.Length > 0;
        if (servers.Problem.Length > 0) shown.Add(AgentCapabilities.Line(servers.Problem, "AcpMcpStatus", error: true));
        if (servers.Note.Length > 0) shown.Add(AgentCapabilities.Line(servers.Note, "AcpMcpNote"));
        if (child is { Answer: null } failed) shown.Add(Problem(failed));
        foreach (var (kind, title) in Kinds)
            shown.Add(AgentCapabilities.Section(title, [.. kind == "mcp" ? added : [], .. Own(kind)], Prefix));
        if (shown.All(part => part is null) && (!servers.Loaded && !terminal || childLabel is not null && child is null))
            shown.Add(AgentCapabilities.Line("Reading the capabilities…", "AcpCapabilitiesReading"));
        AgentCapabilities.Fill(sections, "AcpCapabilities", shown);
    }

    // What the agent's own files hold, each row opening the file it comes from. Marks other than "off" are chips.
    private IEnumerable<Control> Own(string kind) => (child?.Answer?.Items ?? []).Where(item => item.Kind == kind).Select(item =>
    {
        var words = string.Join("\n", kind == "skill" && origins.TryGetValue(item.Path, out var from) ? [.. item.Detail, from] : item.Detail);
        var prose = kind is "skill" or "plugin";
        return AgentCapabilities.Row(new AgentCapabilityItem
        {
            Id = item.Kind + ":" + item.Path + "#" + item.Name,
            Name = item.Name,
            Scope = item.Scope,
            Enabled = item.Mark != "off",
            Chips = item.Mark is { Length: > 0 } mark && mark != "off" ? [(mark, Prefix + "Mark")] : [],
            Path = item.Path,
            OpenPath = Open,
            Description = prose ? words : "",
            Detail = prose ? "" : words
        }, Prefix + "Item");
    });
}