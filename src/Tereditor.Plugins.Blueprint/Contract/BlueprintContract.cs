using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Blueprint;

public sealed record BlueprintScope(string WorkspaceId);
public sealed record BlueprintOpen(string WorkspaceId, BlueprintSource Source, BlueprintAgentId AgentId);
public sealed record BlueprintOpened(BlueprintState State, string Opening, string SystemPrompt);
public sealed record BlueprintSetAuthor(string WorkspaceId, BlueprintAuthor Author);

/// <summary>A value of the tree's data model the user changed: its JSON Pointer and the new value.</summary>
public sealed record BlueprintValue(string Path, JsonElement Value);
public sealed record BlueprintSet(string WorkspaceId, IReadOnlyList<BlueprintValue> Values);

/// <summary>A passage the user rewrote. <paramref name="Before"/> is the text they started from.</summary>
public sealed record BlueprintTextEdit(string WorkspaceId, string BlockId, string Before, string Text);

/// <summary>A button the user pressed: its component and the A2UI action body (name, context, userMessage).</summary>
public sealed record BlueprintAct(string WorkspaceId, string ComponentId, JsonElement Action);

/// <summary>An image a component shows: a path in the workspace, or a web address the user clicked to load.</summary>
public sealed record BlueprintMediaQuery(string WorkspaceId, string Url);
public sealed record BlueprintMedia(string? Base64 = null, string? MimeType = null, string? Error = null);

/// <summary>Whether it was done. An action is not when no agent is there to take it.</summary>
/// <param name="Ok">Whether it was done.</param>
/// <param name="Message">What to tell the author's agent about it. The client that asked sends it, because only a client sees when the agent waits at its prompt.</param>
public sealed record BlueprintAck(bool Ok = true, string? Message = null);
public sealed record BlueprintSettings;

public static class BlueprintContract
{
    public const string Id = "blueprint";
    public const string File = "BLUEPRINT.md";

    /// <summary>
    /// Where an idea longer than <see cref="IdeaInlineLimit"/> is written, at the workspace root beside <see cref="File"/> (the
    /// Blueprint working area), so the agent reads it from disk instead of getting it in a command line or typed into its terminal.
    /// A different file already there is never replaced: the idea takes a numbered name, <c>BLUEPRINT-IDEA-2.md</c> and so on.
    /// </summary>
    public const string IdeaFile = "BLUEPRINT-IDEA.md";

    /// <summary>The longest idea, in characters, that goes into the agent's opening prompt itself.</summary>
    public const int IdeaInlineLimit = 1_500;

    /// <summary>
    /// The longest idea, in characters (about 100 pages of prose). The text box lays out every character on the UI thread, so a
    /// bigger paste would make typing lag; a larger source belongs in a document, which the start form also takes.
    /// </summary>
    public const int MaxIdeaLength = 200_000;

    /// <summary>The plain message for an idea over <see cref="MaxIdeaLength"/>.</summary>
    public static string IdeaTooLong(int length) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"This idea is {length:N0} characters. The limit is {MaxIdeaLength:N0}. Shorten it, or save it as a document and choose A document.");
    public static readonly PluginMethod<BlueprintOpen, BlueprintOpened> Open = new("open");
    public static readonly PluginMethod<BlueprintSetAuthor, BlueprintAck> SetAuthor = new("setAuthor");
    public static readonly PluginMethod<BlueprintScope, BlueprintAck> Close = new("close");
    public static readonly PluginMethod<BlueprintScope, BlueprintChangedPayload> Get = new("get");
    public static readonly PluginMethod<BlueprintSet, BlueprintAck> Set = new("set");
    public static readonly PluginMethod<BlueprintTextEdit, BlueprintAck> Edit = new("edit");
    public static readonly PluginMethod<BlueprintAct, BlueprintAck> Act = new("act");
    public static readonly PluginMethod<BlueprintMediaQuery, BlueprintMedia> Media = new("media");
    public static readonly PluginMethod<BlueprintScope, BlueprintAck> ConfirmEdits = new("confirmEdits");
    public static readonly PluginMethod<BlueprintScope, BlueprintAck> DiscardEdits = new("discardEdits");
    public static readonly PluginChannel<BlueprintChangedPayload> Changed = PluginChannel<BlueprintChangedPayload>.State("changed", Get, "workspaceId");
    public static readonly PluginContract Contract = PluginContract.Create<BlueprintSettings>(Id, 1,
        [Open, SetAuthor, Close, Get, Set, Edit, Act, Media, ConfirmEdits, DiscardEdits], [Changed], BlueprintJson.Default);
    public static readonly PluginManifest Manifest = new(Id, "Blueprint", "pencil-ruler-2", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Documents,
        Description = "A plan you can read as Markdown, with live controls.",
        EnabledByDefault = false,
        Headless = HeadlessSupport.Yes,
        Host = "Tereditor.Plugins.Blueprint.Host.dll",
        Ui = "Tereditor.Plugins.Blueprint.UI.dll",
        Contributes = new() { FileViewers = [new() { Names = [File], Read = PluginFileRead.None }] }
    };
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<BlueprintAgentId>), typeof(PluginJson.EnumConverter<BlueprintPhase>)])]
[JsonSerializable(typeof(BlueprintSettings))]
[JsonSerializable(typeof(BlueprintOpen))]
[JsonSerializable(typeof(BlueprintOpened))]
[JsonSerializable(typeof(BlueprintSetAuthor))]
[JsonSerializable(typeof(BlueprintAck))]
[JsonSerializable(typeof(BlueprintScope))]
[JsonSerializable(typeof(BlueprintChangedPayload))]
[JsonSerializable(typeof(BlueprintSet))]
[JsonSerializable(typeof(BlueprintAct))]
[JsonSerializable(typeof(BlueprintMediaQuery))]
[JsonSerializable(typeof(BlueprintMedia))]
[JsonSerializable(typeof(BlueprintTextEdit))]
internal sealed partial class BlueprintJson : JsonSerializerContext;