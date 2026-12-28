using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The Skills band of an agent whose own plugin lists no skills (Codex, omp): the skills in the agent's folders, each with where it came from. It reads
/// them through <see cref="AgentSkillsContract.Installed"/> the first time it is shown and on <see cref="Refresh"/>, off the UI thread, and drops an
/// answer for a workspace that is no longer shown. It takes no room while there are none.
/// </summary>
public sealed class AgentSkillsSection : ContentControl
{
    private readonly IPluginUIContext context;
    private readonly Func<string?> workspaceId;
    private readonly string agentId, prefix;
    private readonly Action<string, string> open;
    private string? shownFor;
    private int version;

    /// <param name="context">The agent plugin's context; its host half serves <see cref="AgentSkillsContract"/>.</param>
    /// <param name="workspaceId">The workspace the tab shows now; null while there is none.</param>
    /// <param name="agentId">The agent's plugin id.</param>
    /// <param name="prefix">The control names' prefix, such as <c>CodexSkill</c>.</param>
    /// <param name="open">Opens a file in the editor, given the workspace and the path.</param>
    public AgentSkillsSection(IPluginUIContext context, Func<string?> workspaceId, string agentId, string prefix, Action<string, string> open)
    {
        (this.context, this.workspaceId, this.agentId, this.prefix, this.open) = (context, workspaceId, agentId, prefix, open);
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
    }

    /// <summary>Whether skills are shown.</summary>
    public bool Any => Content is not null;

    /// <summary>Raised on the UI thread when the list was read.</summary>
    public event Action? ListRead;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    /// <summary>Reads the list again; does nothing while the tab is away or there is no workspace.</summary>
    public void Refresh()
    {
        var mine = ++version;
        if (TopLevel.GetTopLevel(this) is null || workspaceId() is not { Length: > 0 } id) return;
        // The list of the same workspace stays until the new one is here, so nothing jumps.
        if (shownFor != id) Content = null;
        shownFor = id;
        _ = Task.Run(async () =>
        {
            var skills = await ReadAsync(context, id, agentId);
            Dispatcher.UIThread.Post(() =>
            {
                if (mine != version || workspaceId() != id) return;
                Content = AgentCapabilities.Section("Skills", skills.Select(skill => new AgentCapabilityItem
                {
                    Id = skill.Path,
                    Name = skill.Name,
                    Scope = skill.Scope,
                    Path = skill.Path,
                    OpenPath = path => open(id, path),
                    Description = skill.From.Length == 0 ? skill.Description : skill.Description.Length == 0 ? skill.From : skill.Description + "\n" + skill.From
                }), prefix);
                ListRead?.Invoke();
            });
        });
    }

    /// <summary>The skills of an agent; empty when they cannot be read, since the band is only one part of the tab. Call it off the UI thread.</summary>
    public static async Task<IReadOnlyList<AgentSkillInstalled>> ReadAsync(IPluginUIContext context, string workspaceId, string agentId)
    {
        try { return (await context.RequestAsync(AgentSkillsContract.Installed, new AgentSkillQuery(workspaceId, agentId)))?.Skills ?? []; }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
    }
}