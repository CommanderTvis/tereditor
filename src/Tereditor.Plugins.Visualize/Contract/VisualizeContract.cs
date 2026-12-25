using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Visualize;

/// <summary>
/// A visualization drawn by the agent running in a terminal: the MCP <c>visualize</c> tool's live view.
/// <see cref="Args"/> is the tool call's arguments verbatim, which the UI half renders with the kit's
/// visualization card. <see cref="Revision"/> bumps on every rewrite: the same terminal calling again updates
/// its view in place rather than opening a second one.
/// </summary>
public sealed record TerminalVisualization(string Title, JsonElement Args, int Revision)
{
    /// <summary>
    /// Whether the caller was neither a live terminal nor an open companion-hosting tab (a chat's child whose tab is closed, for one): the UI half shows such a drawing in a document
    /// tab of its own instead of beside its tab. A drawing adopted by a terminal is never detached.
    /// </summary>
    public bool Detached { get; init; }

    /// <summary>
    /// Whether the drawing was brought back for a resumed agent session rather than just drawn. The UI half opens no pane
    /// for it, so a pane the user closed stays closed across a restart; one left open reopens with the saved layout.
    /// </summary>
    public bool Adopted { get; init; }

    /// <summary>
    /// The absolute path, on the host, of a file holding a Markdown drawing's source exactly (null for other kinds, or when it could not be written).
    /// The pane reports a selection in the drawing as a selection in this file.
    /// </summary>
    public string? SourcePath { get; init; }
}

// The snapshot method (get) and the channel it feeds share this exact shape: the app's state-channel hydration
// passes a snapshot result straight through as the channel payload, and the channel's key needs workspaceId at
// the payload's top level to scope on.
public sealed record VisualizationsChanged(string WorkspaceId, IReadOnlyDictionary<string, TerminalVisualization> Visualizations);

public sealed record VisualizationsQuery(string WorkspaceId);

/// <summary>What the client that drew a revision made of it: no error when it rendered.</summary>
public sealed record RenderReport(string WorkspaceId, string TabKey, int Revision)
{
    public string? Error { get; init; }
}

/// <summary>The text the user has selected in a terminal's shown revision: none or empty when nothing is selected.</summary>
public sealed record SelectionReport(string WorkspaceId, string TabKey, int Revision)
{
    public string? Text { get; init; }
}

/// <summary>A chat tab (a document that hosts companions) opened or closed: while one is open its key gets a pane, not a tab.</summary>
public sealed record HostingReport(string WorkspaceId, string TabKey, bool Present);

public sealed record Ack(bool Ok);

public sealed record VisualizeSettings
{
    /// <summary>Whether web images in A2UI surfaces load without a click. Local files and data: images always show.</summary>
    public bool LoadWebMedia { get; set; }
}

/// <summary>One plugin, two kinds of things an agent shows: its live drawing (<c>visualize</c>) and its A2UI surfaces (<c>a2ui</c>), each with its own state channel.</summary>
public static class VisualizeContract
{
    public const string Id = "visualize";

    public static readonly PluginMethod<RenderReport, Ack> Report = new("report");
    public static readonly PluginMethod<VisualizationsQuery, VisualizationsChanged> Get = new("get");
    public static readonly PluginMethod<SelectionReport, Ack> Select = new("select");
    public static readonly PluginMethod<HostingReport, Ack> Hosting = new("hosting");
    public static readonly PluginChannel<VisualizationsChanged> Changed = PluginChannel<VisualizationsChanged>.State("changed", Get, "workspaceId");

    public static readonly PluginMethod<A2uiQuery, A2uiChanged> Surfaces = new("surfaces");
    public static readonly PluginMethod<A2uiSendParams, A2uiSendResult> Send = new("send");
    public static readonly PluginMethod<A2uiEditParams, Ack> Edit = new("edit");
    public static readonly PluginMethod<A2uiMediaParams, A2uiMediaResult> Media = new("media");
    public static readonly PluginMethod<A2uiCloseParams, Ack> Close = new("close");
    public static readonly PluginMethod<A2uiTranscriptParams, A2uiTranscriptResult> Transcript = new("transcript");
    public static readonly PluginChannel<A2uiChanged> SurfacesChanged = PluginChannel<A2uiChanged>.State("surfaces-changed", Surfaces, "workspaceId");

    public static readonly PluginContract Contract = PluginContract.Create<VisualizeSettings>(Id, 1,
        [Report, Get, Select, Hosting, Surfaces, Send, Edit, Media, Close, Transcript], [Changed, SurfacesChanged], VisualizeJson.Default);

    public static readonly PluginManifest Manifest = new(Id, "Visualize", "bar-chart-box-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Documents,
        Description = "Diagrams, option comparisons, forms and cards that agents show beside their tab or chat.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Host = "Tereditor.Plugins.Visualize.Host.dll",
        Ui = "Tereditor.Plugins.Visualize.UI.dll"
    };
}

[JsonSerializable(typeof(RenderReport))]
[JsonSerializable(typeof(Ack))]
[JsonSerializable(typeof(VisualizationsQuery))]
[JsonSerializable(typeof(VisualizationsChanged))]
[JsonSerializable(typeof(SelectionReport))]
[JsonSerializable(typeof(HostingReport))]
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
[JsonSerializable(typeof(VisualizeSettings))]
internal sealed partial class VisualizeJson : JsonSerializerContext;