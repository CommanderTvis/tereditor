using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Settings tab of an ACP agent: how tereditor starts it, then the agent's own settings its child plugin reads, in the shared settings list.
/// Both are only shown here: the first are edited in Settings › ACP, which the button opens, the others in the agent's files.
/// </summary>
internal sealed class AcpSettingsTab : AcpTab
{
    private readonly AgentSettingsList list;
    private readonly StackPanel foot = new();
    private readonly IReadOnlyList<SettingEntry> launch;

    public AcpSettingsTab(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel, string? childPlugin = null) : base(context, entry, workspaceId, childLabel)
    {
        Name = "AcpSettingsTab";
        var owner = childLabel ?? entry.Name;
        var intro = childPlugin is not null
            ? entry.Origin == "terminal" ? $"Change how {owner} starts in Settings › {owner}." : $"Change the mode, the launch command and the folder in Settings › {owner}."
            : "Change the mode, the launch command and the folder in Settings › ACP. Adding agents and the registry are there too.";
        list = new AgentSettingsList("AcpAgent", intro, text => context.CopyText(text, "Copied"));
        var mode = entry.DefaultMode == AcpPermissions.Bypass ? AcpPermissions.Label + " (dangerous)" : entry.DefaultMode.Length > 0 ? entry.KnownModes.FirstOrDefault(known => known.Id == entry.DefaultMode)?.Name ?? entry.DefaultMode : "The agent's default";
        // The line the launcher runs (AcpEntryText.CommandLine: a registry npx agent shows bunx). A terminal agent runs its own command.
        var runs = entry.Origin == "terminal" ? entry.Command : AcpEntryText.CommandLine(entry);
        launch =
        [
            .. entry.Origin == "terminal" ? Array.Empty<SettingEntry>() : [AgentSettingsList.Entry("mode", "New chats start in", mode)],
            // A path or a command prints on one line, cut in the middle to the pane's width; the tooltip has the whole text.
            AgentSettingsList.Entry("command", "Runs", runs) with { Value = new PathText { Name = "AcpAgentRuns", Path = runs, FontFamily = Ui.CodeFont, Foreground = Ui.Muted }, ValueBelow = true },
            AgentSettingsList.Entry("folder", "Folder", entry.Cwd.Length > 0 ? entry.Cwd : workspaceId) with
            {
                Value = new PathText { Name = "AcpAgentFolder", Path = ScopedSetting.AbbreviateHomePath(entry.Cwd.Length > 0 ? entry.Cwd : workspaceId), FontFamily = Ui.CodeFont, Foreground = Ui.Muted },
                ValueBelow = true
            }
        ];
        list.Show(launch);
        Children.Add(list);
        Children.Add(foot);
        if (childLabel is not null) foot.Children.Add(AgentCapabilities.Hint("Reading what " + childLabel + " finds…", Prefix + "Reading"));
        var link = AcpAgentPane.SettingsLink(context, entry, childPlugin, childLabel);
        link.Margin = new Thickness(8);
        Children.Add(link);
        ReadChild();
    }

    protected override void Show(AcpChildInfo info)
    {
        foot.Children.Clear();
        if (info.Answer is not { } answer) { foot.Children.Add(Problem(info)); return; }
        list.Show([.. launch, .. answer.Values.Where(value => value.Tab == "settings").Select(value => AgentSettingsList.Entry(value.Label, value.Label, value.Value, path: value.Path.Length > 0 ? value.Path : null) with
        {
            Description = value.Note.Length > 0 ? value.Note : null,
            OnOpen = value.Open ? Open : null
        })]);
        foot.Children.AddRange(Gaps(answer, "settings"));
    }
}