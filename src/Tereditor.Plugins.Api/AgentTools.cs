using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tereditor.Plugins.Api;

/// <summary>Asks which tools tereditor's MCP server lists for a session in a workspace: the one question every agent's Capabilities tab asks.</summary>
/// <param name="WorkspaceId">The workspace the session would run in.</param>
/// <param name="AgentId">The agent entry, for a plugin that hosts several (ACP); empty otherwise.</param>
public sealed record AgentToolsParams(string WorkspaceId, string AgentId = "");

/// <summary>One tool tereditor offers: its name and the description its server lists.</summary>
/// <param name="Name">The tool's name.</param>
/// <param name="Description">The description the server lists.</param>
public sealed record ListedTool(string Name, string Description);

/// <summary>The tools one source contributes: the host's own group or one enabled plugin, by the name the Plugins page shows.</summary>
/// <param name="Source">The source's name.</param>
/// <param name="Tools">Its tools.</param>
public sealed record ListedToolGroup(string Source, IReadOnlyList<ListedTool> Tools);

/// <summary>
/// What the server lists, grouped by source in listed order. <paramref name="Error"/> is a plain sentence when it could not be read;
/// <paramref name="Support"/> is what an agent that hosts several was last recorded to take (null when it does not say).
/// </summary>
/// <param name="Groups">The tools by source.</param>
/// <param name="Error">Why the list could not be read; empty when it could.</param>
/// <param name="Support">The agent's recorded tereditor support, or null.</param>
public sealed record ListedTools(IReadOnlyList<ListedToolGroup> Groups, string Error = "", string? Support = null);

/// <summary>Says that the list may read differently now; the tab asks again.</summary>
public sealed record AgentToolsChanged;

/// <summary>
/// The one method every agent plugin serves for its Capabilities tab, so the list is read the same way for all of them: from the server's own
/// <c>tools/list</c>, which hides the tools of disabled plugins. A contract merges <see cref="Tools"/> and <see cref="Json"/> into its own.
/// </summary>
public static class AgentToolsContract
{
    /// <summary>The tools tereditor's MCP server lists for a session in a workspace.</summary>
    public static readonly PluginMethod<AgentToolsParams, ListedTools> Tools = new("tools");

    /// <summary>The list may have changed: a tool was turned on or off for a project, or a description changed.</summary>
    public static readonly PluginChannel<AgentToolsChanged> Changed = PluginChannel<AgentToolsChanged>.Event("toolsChanged");

    /// <summary>The JSON metadata of the types above.</summary>
    public static IJsonTypeInfoResolver Json => AgentToolsJson.Default;
}

[JsonSerializable(typeof(AgentToolsParams))]
[JsonSerializable(typeof(ListedTools))]
[JsonSerializable(typeof(AgentToolsChanged))]
internal sealed partial class AgentToolsJson : JsonSerializerContext;