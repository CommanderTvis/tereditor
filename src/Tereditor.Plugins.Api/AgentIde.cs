using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tereditor.Plugins.Api;

/// <summary>The host asks the app what a terminal's workspace shows in its editors, for one prompt of the agent in that terminal.</summary>
/// <param name="RequestId">Names the request; the reply carries it back.</param>
/// <param name="WorkspaceId">The terminal's workspace.</param>
/// <param name="TabKey">The terminal's tab key.</param>
public sealed record AgentIdeRequest(string RequestId, string WorkspaceId, string TabKey);

/// <summary>
/// The active file of a workspace and its selection, as the app shows them. Lines and columns count from one;
/// <paramref name="Mapped"/> is false when only <paramref name="Text"/> is known (text selected in a rendered preview).
/// <paramref name="Text"/> is empty when nothing is selected. It is the editor's text, unsaved edits included.
/// </summary>
/// <param name="Path">The file.</param>
/// <param name="StartLine">The selection's first line.</param>
/// <param name="StartColumn">The selection's first column.</param>
/// <param name="EndLine">The selection's last line.</param>
/// <param name="EndColumn">The column after the selection's last character.</param>
/// <param name="Text">The selected text.</param>
/// <param name="Mapped">Whether the lines and columns are known.</param>
public sealed record AgentIdeSelection(string Path, int StartLine, int StartColumn, int EndLine, int EndColumn, string Text, bool Mapped);

/// <summary>An app's answer to <see cref="AgentIdeRequest"/>. A focused window wins at once; otherwise the last unfocused answer is used.</summary>
/// <param name="RequestId">The request's id.</param>
/// <param name="WorkspaceId">The request's workspace.</param>
/// <param name="Focused">Whether the answering window has the focus.</param>
/// <param name="Context">The active file and its selection; <see langword="null"/> when the workspace has no file editor open.</param>
public sealed record AgentIdeReply(string RequestId, string WorkspaceId, bool Focused, AgentIdeSelection? Context);

/// <summary>Reads (<paramref name="Enabled"/> null) or sets a terminal's IDE context switch.</summary>
/// <param name="WorkspaceId">The terminal's workspace.</param>
/// <param name="TabKey">The terminal's tab key.</param>
/// <param name="Enabled">The new state, or <see langword="null"/> to read it.</param>
public sealed record AgentIdeToggle(string WorkspaceId, string TabKey, bool? Enabled);

/// <summary>A terminal's IDE context: whether its switch is on, and whether the agent in it has connected through what tereditor gave its launch.</summary>
/// <param name="WorkspaceId">The terminal's workspace.</param>
/// <param name="TabKey">The terminal's tab key.</param>
/// <param name="Enabled">Whether the switch is on.</param>
/// <param name="Connected">Whether the agent connected.</param>
public sealed record AgentIdeState(string WorkspaceId, string TabKey, bool Enabled, bool Connected);

/// <summary>
/// The methods and channels behind the IDE context of an agent whose terminals ask the host for the editor selection before each prompt (omp,
/// Antigravity). A contract merges them and <see cref="Json"/> into its own.
/// </summary>
public static class AgentIdeContract
{
    /// <summary>Asks every app for the workspace's editor state; each answers with <see cref="Reply"/>.</summary>
    public static readonly PluginChannel<AgentIdeRequest> Request = PluginChannel<AgentIdeRequest>.Event("ideRequest");

    /// <summary>An app's answer to <see cref="Request"/>.</summary>
    public static readonly PluginMethod<AgentIdeReply, bool> Reply = new("ideReply");

    /// <summary>Reads or sets a terminal's IDE context switch; answers the state after the change.</summary>
    public static readonly PluginMethod<AgentIdeToggle, AgentIdeState> Context = new("ideContext");

    /// <summary>A terminal's IDE context changed: its switch, or its agent connected.</summary>
    public static readonly PluginChannel<AgentIdeState> Changed = PluginChannel<AgentIdeState>.Event("ideChanged");

    /// <summary>The JSON metadata of the types above.</summary>
    public static IJsonTypeInfoResolver Json => AgentIdeJson.Default;
}

[JsonSerializable(typeof(AgentIdeRequest))]
[JsonSerializable(typeof(AgentIdeReply))]
[JsonSerializable(typeof(AgentIdeToggle))]
[JsonSerializable(typeof(AgentIdeState))]
[JsonSerializable(typeof(bool))]
internal sealed partial class AgentIdeJson : JsonSerializerContext;
