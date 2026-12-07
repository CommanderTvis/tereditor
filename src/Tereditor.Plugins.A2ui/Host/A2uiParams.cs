using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tereditor.Plugins.A2ui.Host;

/// <summary>The a2ui tool's arguments.</summary>
public sealed record A2uiToolParams(
    [property: Description("A2UI 1.0 messages, in order: createSurface, updateComponents, updateDataModel, deleteSurface, callRendererFunction or agentFunctionResponse objects. Every message carries \"version\": \"1.0\".")] IReadOnlyList<JsonObject> Messages)
{
    [Description("Seconds to wait for the user's next action on this tab's surfaces before returning (0 to 600). The action comes back in this call's result. Without it, an action is typed into your prompt instead.")]
    public int? WaitSeconds { get; init; }
}

/// <summary>a2ui_read takes nothing: the runtime binds it to the calling tab.</summary>
public sealed record A2uiReadParams;

[JsonSerializable(typeof(A2uiToolParams))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(A2uiReadParams))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, A2uiStoredTab>>))]
internal sealed partial class A2uiHostJson : JsonSerializerContext;

/// <summary>What a tab's surfaces persist as: the engine snapshot and the folder the agent called from.</summary>
public sealed record A2uiStoredTab(string Title, JsonElement Snapshot)
{
    public string? Cwd { get; init; }
}