using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Omp;

/// <summary>The host asks the app what a terminal's workspace shows in its editors, for one prompt of the omp in that terminal.</summary>
public sealed record OmpIdeRequest(string RequestId, string WorkspaceId, string TabKey);

/// <summary>
/// The active file of a workspace and its selection, as the app shows them. Lines and columns count from one;
/// <paramref name="Mapped"/> is false when only <paramref name="Text"/> is known (text selected in a rendered preview).
/// <paramref name="Text"/> is empty when nothing is selected. It is the editor's text, unsaved edits included.
/// </summary>
public sealed record OmpIdeSelection(string Path, int StartLine, int StartColumn, int EndLine, int EndColumn, string Text, bool Mapped);

/// <summary>An app's answer to <see cref="OmpIdeRequest"/>. A focused window wins at once; otherwise the last unfocused answer is used.</summary>
/// <param name="Context">The active file and its selection; <see langword="null"/> when the workspace has no file editor open.</param>
public sealed record OmpIdeReply(string RequestId, string WorkspaceId, bool Focused, OmpIdeSelection? Context);

/// <summary>Reads (<paramref name="Enabled"/> null) or sets a terminal's IDE context switch.</summary>
public sealed record OmpIdeToggle(string WorkspaceId, string TabKey, bool? Enabled);

/// <summary>A terminal's IDE context: whether its switch is on, and whether tereditor's extension in its omp has said hello.</summary>
public sealed record OmpIdeState(string WorkspaceId, string TabKey, bool Enabled, bool Connected);

/// <summary>The methods and channels behind an omp terminal's IDE context (part of <see cref="OmpContract.Contract"/>).</summary>
public static class OmpIdeContract
{
    /// <summary>Asks every app for the workspace's editor state; each answers with <see cref="IdeReply"/>.</summary>
    public static readonly PluginChannel<OmpIdeRequest> IdeRequest = PluginChannel<OmpIdeRequest>.Event("ideRequest");

    /// <summary>An app's answer to <see cref="IdeRequest"/>.</summary>
    public static readonly PluginMethod<OmpIdeReply, bool> IdeReply = new("ideReply");

    /// <summary>Reads or sets a terminal's IDE context switch; answers the state after the change.</summary>
    public static readonly PluginMethod<OmpIdeToggle, OmpIdeState> IdeContext = new("ideContext");

    /// <summary>A terminal's IDE context changed: its switch, or its omp connected.</summary>
    public static readonly PluginChannel<OmpIdeState> IdeChanged = PluginChannel<OmpIdeState>.Event("ideChanged");
}

[JsonSerializable(typeof(OmpIdeRequest))]
[JsonSerializable(typeof(OmpIdeReply))]
[JsonSerializable(typeof(OmpIdeToggle))]
[JsonSerializable(typeof(OmpIdeState))]
internal sealed partial class OmpJson;