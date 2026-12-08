using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.A2ui;

/// <summary>
/// The A2UI surfaces one agent tab (a terminal or a chat) drew with the <c>a2ui</c> tool. <see cref="Snapshot"/> is the
/// host engine's whole state (surfaces, components, data models). <see cref="Batch"/> holds the messages that took the
/// state from <see cref="Seq"/> - 1 to <see cref="Seq"/>, so a client that already shows <see cref="Seq"/> - 1 applies
/// them as a patch and keeps focus and caret; any other client restores the snapshot.
/// </summary>
public sealed record A2uiTab(string Title, long Seq, JsonElement Snapshot)
{
    public JsonElement? Batch { get; init; }
}

// The snapshot method (get) and the channel it feeds share this shape, scoped by workspaceId.
public sealed record A2uiChanged(string WorkspaceId, IReadOnlyDictionary<string, A2uiTab> Tabs);

public sealed record A2uiQuery(string WorkspaceId);

/// <summary>Renderer-to-agent messages a client produced (actions, errors, agent function calls), as a JSON array.</summary>
public sealed record A2uiSendParams(string WorkspaceId, string TabKey, JsonElement Messages)
{
    /// <summary>
    /// The client delivers an action no call waits for itself: it pressed the button in this client and can see the
    /// agent's prompt here, so the host hands the text back instead of typing it into the terminal.
    /// </summary>
    public bool ClientDelivers { get; init; }
}

/// <summary>
/// What became of the messages. Delivered: a waiting <c>a2ui</c> call took the action, or the host typed it into the
/// agent's terminal, unsent. Otherwise <see cref="Prompt"/> is the text the client delivers to the agent's tab.
/// </summary>
public sealed record A2uiSendResult(bool Delivered)
{
    public string? Prompt { get; init; }

    /// <summary>The host typed the action into the agent's terminal, unsent, because no client delivers it.</summary>
    public bool Typed { get; init; }
}

/// <summary>A two-way bound value the user changed, so the host's data model (and a2ui_read) follows the UI.</summary>
public sealed record A2uiEditParams(string WorkspaceId, string TabKey, string SurfaceId, string Path, JsonElement? Value);

/// <summary>A media file a surface shows: a path inside the workspace or the agent's folder, or a clicked web address.</summary>
public sealed record A2uiMediaParams(string WorkspaceId, string TabKey, string Url);

public sealed record A2uiMediaResult(string? Base64, string? MimeType)
{
    public string? Error { get; init; }
}

/// <summary>The user closed a surface in the pane: it is deleted on the host and the agent learns it on its next call.</summary>
public sealed record A2uiCloseParams(string WorkspaceId, string TabKey, string SurfaceId);

/// <summary>
/// The text a surface shows, one text block after another, so a selection in it can be reported as a selection in a file the agent
/// can read. The host keeps one file per surface and answers with its path.
/// </summary>
public sealed record A2uiTranscriptParams(string WorkspaceId, string TabKey, string SurfaceId, string Text);

/// <summary>The absolute path of the transcript file; null when the host could not write it.</summary>
public sealed record A2uiTranscriptResult(string? Path);

public sealed record A2uiAck(bool Ok);

public sealed record A2uiSettings
{
    /// <summary>Whether web images in agent surfaces load without a click. Local files and data: images always show.</summary>
    public bool LoadWebMedia { get; set; }
}

public static class A2uiContract
{
    public const string Id = "a2ui";

    /// <summary>The MIME type of an A2UI payload in chat content blocks and tool results.</summary>
    public const string MimeType = "application/a2ui+json";

    public static readonly PluginMethod<A2uiQuery, A2uiChanged> Get = new("get");
    public static readonly PluginMethod<A2uiSendParams, A2uiSendResult> Send = new("send");
    public static readonly PluginMethod<A2uiEditParams, A2uiAck> Edit = new("edit");
    public static readonly PluginMethod<A2uiMediaParams, A2uiMediaResult> Media = new("media");
    public static readonly PluginMethod<A2uiCloseParams, A2uiAck> Close = new("close");
    public static readonly PluginMethod<A2uiTranscriptParams, A2uiTranscriptResult> Transcript = new("transcript");
    public static readonly PluginChannel<A2uiChanged> Changed = PluginChannel<A2uiChanged>.State("changed", Get, "workspaceId");

    public static readonly PluginContract Contract = PluginContract.Create<A2uiSettings>(Id, 1, [Get, Send, Edit, Media, Close, Transcript], [Changed], A2uiJson.Default);

    public static readonly PluginManifest Manifest = new(Id, "Agent UI", "layout-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Documents,
        Description = "Forms and cards that agents show beside their tab or chat.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Host = "Tereditor.Plugins.A2ui.Host.dll",
        Ui = "Tereditor.Plugins.A2ui.UI.dll"
    };
}

[JsonSerializable(typeof(A2uiQuery))]
[JsonSerializable(typeof(A2uiChanged))]
[JsonSerializable(typeof(A2uiSendParams))]
[JsonSerializable(typeof(A2uiSendResult))]
[JsonSerializable(typeof(A2uiEditParams))]
[JsonSerializable(typeof(A2uiMediaParams))]
[JsonSerializable(typeof(A2uiMediaResult))]
[JsonSerializable(typeof(A2uiCloseParams))]
[JsonSerializable(typeof(A2uiTranscriptParams))]
[JsonSerializable(typeof(A2uiTranscriptResult))]
[JsonSerializable(typeof(A2uiAck))]
[JsonSerializable(typeof(A2uiSettings))]
internal sealed partial class A2uiJson : JsonSerializerContext;