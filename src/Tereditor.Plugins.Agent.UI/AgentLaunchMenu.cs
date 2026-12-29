using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>One entry of an agent start button's right-click menu: an id the caller acts on, its label and an optional icon.</summary>
public sealed record AgentLaunchPreset(string Id, string Label)
{
    public ActionIcon? Icon { get; init; }

    /// <summary>The entries of a submenu; an entry that has them starts nothing itself.</summary>
    public IReadOnlyList<AgentLaunchPreset> Items { get; init; } = [];

    /// <summary>The entry skips permission questions: it shows in the danger color.</summary>
    public bool Dangerous { get; init; }
}

/// <summary>
/// The right-click menu of an agent's start button, shared by the agents whose launchers have no menu of their own (Pi and omp):
/// a click starts a new session, the menu continues or resumes one with what the agent supports. A touch screen has no right click, so a tap
/// opens the menu and a plain start is its first entry, as on Codex's button.
/// </summary>
public static class AgentLaunchMenu
{
    /// <summary>Continue the newest session of the workspace (Pi's and omp's <c>-c</c>).</summary>
    public static AgentLaunchPreset Continue { get; } = new("continue", "Continue the last session") { Icon = ActionIcon.Continue };

    /// <summary>
    /// Pick one of this workspace's earlier sessions from tereditor's list (the chat's Past conversations list). The label ends in an ellipsis because
    /// the item opens that list before anything starts.
    /// </summary>
    public static AgentLaunchPreset Resume { get; } = new("resume", "Resume a session\u2026") { Icon = ActionIcon.Resume };

    /// <summary>Start one session with the agent's agent teams on, whatever its setting (Claude Code's experimental teams).</summary>
    public static AgentLaunchPreset AgentTeams { get; } = new("agent-teams", "With agent teams");

    /// <summary>
    /// Gives <paramref name="button"/> its menu, named <paramref name="menuName"/>, with items named <c>{menuName}_{id}</c>. The presets are read each
    /// time the menu opens, so they follow the settings; <paramref name="start"/> gets null for a plain start.
    /// </summary>
    /// <param name="startLabel">The plain start's label on a touch screen, such as "Start Pi".</param>
    public static ContextMenu Attach(Button button, string menuName, string startLabel, Func<IReadOnlyList<AgentLaunchPreset>> presets, Action<AgentLaunchPreset?> start, bool? touch = null)
    {
        var tapOpens = touch ?? OperatingSystem.IsAndroid();
        // A tap opens it under the button; a right click keeps it at the pointer.
        var menu = new ContextMenu { Name = menuName, Placement = tapOpens ? PlacementMode.BottomEdgeAlignedLeft : PlacementMode.Pointer };
        if (tapOpens) button.Click += (_, _) => menu.Open(button);
        else
        {
            if (ToolTip.GetTip(button) is string tip && !tip.Contains("right-click", StringComparison.Ordinal)) ToolTip.SetTip(button, tip + " (right-click for options)");
            button.Click += (_, _) => start(null);
        }
        void Fill()
        {
            menu.Items.Clear();
            if (tapOpens)
            {
                var plain = new MenuItem { Name = menuName + "_default", Header = startLabel };
                plain.Click += (_, _) => start(null);
                menu.Items.Add(plain);
                menu.Items.Add(new Separator());
            }
            foreach (var preset in presets()) menu.Items.Add(ItemOf(preset));
        }
        MenuItem ItemOf(AgentLaunchPreset preset)
        {
            var item = new MenuItem { Name = menuName + "_" + preset.Id, Header = preset.Label };
            if (preset.Icon is { } icon) item.Icon = ActionIcons.Create(icon);
            if (preset.Dangerous) item.Foreground = Ui.Danger;
            if (preset.Items.Count == 0) item.Click += (_, _) => start(preset);
            else foreach (var child in preset.Items) item.Items.Add(ItemOf(child));
            return item;
        }
        Fill();
        menu.Opening += (_, _) => Fill();
        button.ContextMenu = menu;
        return menu;
    }
}