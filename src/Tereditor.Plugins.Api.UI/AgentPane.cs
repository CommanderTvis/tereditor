using Avalonia.Controls;

namespace Tereditor.Plugins.Api.UI;

/// <summary>The four tabs the Agent pane always shows, the same for every agent.</summary>
public enum AgentPaneTab
{
    /// <summary>What the agent loads: instructions, memory, context usage.</summary>
    Context,

    /// <summary>The agent's settings for this workspace.</summary>
    Settings,

    /// <summary>What the agent can use: tools, skills, commands, servers, packages.</summary>
    Capabilities,

    /// <summary>The account, plan and usage the agent runs under.</summary>
    Account
}

/// <summary>One of the agents a registration with <see cref="AgentPaneRegistration.Agents"/> stands for, such as one ACP agent. Each is its own chip.</summary>
/// <param name="Id">The agent's id within the registration; it stays the same when the agent is renamed.</param>
/// <param name="Label">The name the agent's chip shows.</param>
/// <param name="IconSvg">The agent's own icon as SVG, or null to use the registration's icon.</param>
public sealed record AgentPaneAgent(string Id, string Label, string? IconSvg = null);

/// <summary>
/// Registers an agent's content for the Agent pane: one chip in the pane's chip row and the four tabs under it. The host draws the chips
/// and the tabs and follows the focused document; the plugin supplies one control per chip that shows the tab it is told to show. A plugin
/// that runs agents the user configures (such as ACP) sets <see cref="Agents"/>: each agent is then its own chip, beside every other agent.
/// </summary>
/// <param name="Id">The agent's id within the plugin; with the plugin id it names the chip.</param>
/// <param name="Label">The chip's text.</param>
/// <param name="Icon">A Remix Icon name or <c>asset:&lt;path&gt;</c> for the chip.</param>
/// <param name="Create">Creates the agent's content for a workspace id, shown in the pane's body.</param>
public sealed record AgentPaneRegistration(string Id, string Label, string Icon, Func<string, Control> Create)
{
    /// <summary>Whether the agent is usable now: installed and not blocked. Null means always. Re-read when the plugin calls <see cref="IPluginUIContext.Invalidate"/>.</summary>
    [PluginCrossing(PluginCrossing.Live)]
    public Func<bool>? Usable { get; init; }

    /// <summary>Whether a tab holds this agent: a terminal running it, or a chat document of it. Null means never. Reads in-memory state only.</summary>
    [PluginCrossing(PluginCrossing.Resolver)]
    public Func<TabRef, bool>? Owns { get; init; }

    /// <summary>For a registration with <see cref="Agents"/>: the id of the agent a tab it <see cref="Owns"/> holds, or null while that is unknown.</summary>
    [PluginCrossing(PluginCrossing.Resolver)]
    public Func<TabRef, string?>? AgentOf { get; init; }

    /// <summary>Makes the control show a tab. Called on the UI thread when the user or the focus changes the tab.</summary>
    [PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the control the factory returned; the plugin process passes its own control")]
    public Action<Control, AgentPaneTab>? ShowTab { get; init; }

    /// <summary>
    /// Tells the control which of this agent's tabs (a terminal session or a chat it <see cref="Owns"/>) the user is looking at; the control then
    /// shows that session's state in the four tabs. The pane calls it when focus moves to such a tab and keeps the last one while focus is on
    /// anything else (the control may fall back to its default once that session is no longer shown); null returns the control to its default session. Called on the UI thread, again after the control is created or
    /// retargeted, and does nothing when the tab is the one already shown.
    /// </summary>
    [PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the control the factory returned; the plugin process passes its own control")]
    public Action<Control, TabRef?>? Focus { get; init; }

    /// <summary>Points the control at another workspace, with the meaning of <see cref="SideToolRegistration.Retarget"/>; false asks for a new control.</summary>
    [PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the control the factory returned; the plugin process passes its own control")]
    public Func<Control, string, bool>? Retarget { get; init; }

    /// <summary>
    /// The agents this registration stands for in a workspace, each shown as its own chip in this order; null for a registration that is one
    /// agent. An empty list shows no chip. Re-read when the plugin calls <see cref="IPluginUIContext.Invalidate"/>, so agents can appear, be
    /// renamed and disappear at runtime. Reads in-memory state only: a chip appearing starts, downloads or asks nothing.
    /// </summary>
    [PluginCrossing(PluginCrossing.Live)]
    public Func<string, IReadOnlyList<AgentPaneAgent>>? Agents { get; init; }

    /// <summary>For a registration with <see cref="Agents"/>: tells a control <see cref="Create"/> just made which agent it describes. Called once per control, on the UI thread.</summary>
    [PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the control the factory returned; the plugin process passes its own control")]
    public Action<Control, string>? SelectAgent { get; init; }

    /// <summary>
    /// For a registration with <see cref="Agents"/>: the text of the button the pane shows in place of the chips while no agent is set up yet
    /// (such as "Add an ACP agent"), which opens the plugin's settings section, where the user adds agents. Null shows no button.
    /// </summary>
    public string? AddLabel { get; init; }
}