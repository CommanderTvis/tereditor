using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Blueprint;

public sealed record BlueprintScope(string WorkspaceId);
public sealed record BlueprintOpen(string WorkspaceId, BlueprintSource Source, BlueprintAgentId AgentId);
public sealed record BlueprintOpened(BlueprintState State, string Opening, string SystemPrompt);
public sealed record BlueprintSetAuthor(string WorkspaceId, BlueprintAuthor Author);
public sealed record BlueprintSelect(string WorkspaceId, string ControlId, string OptionId);
public sealed record BlueprintTextEdit(string WorkspaceId, BlueprintEditTarget Target, string Text);
public sealed record BlueprintAck(bool Ok = true);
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
    public static readonly PluginMethod<BlueprintSelect, BlueprintAck> Select = new("select");
    public static readonly PluginMethod<BlueprintTextEdit, BlueprintAck> Edit = new("edit");
    public static readonly PluginMethod<BlueprintScope, BlueprintAck> ConfirmEdits = new("confirmEdits");
    public static readonly PluginMethod<BlueprintScope, BlueprintAck> DiscardEdits = new("discardEdits");
    public static readonly PluginChannel<BlueprintChangedPayload> Changed = PluginChannel<BlueprintChangedPayload>.State("changed", Get, "workspaceId");
    public static readonly PluginContract Contract = PluginContract.Create<BlueprintSettings>(Id, 1,
        [Open, SetAuthor, Close, Get, Select, Edit, ConfirmEdits, DiscardEdits], [Changed], BlueprintJson.Default);
    public static readonly PluginManifest Manifest = new(Id, "Blueprint", "pencil-ruler-2", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Documents,
        Description = "Turns a plan's decisions into editable controls.",
        EnabledByDefault = false,
        Headless = HeadlessSupport.Yes,
        DependsOn = [new("spec-dialect", 1)],
        Host = "Tereditor.Plugins.Blueprint.Host.dll",
        Ui = "Tereditor.Plugins.Blueprint.UI.dll",
        Contributes = new() { FileViewers = [new() { Names = [File], Read = PluginFileRead.None }] }
    };
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<BlueprintControlKind>), typeof(PluginJson.EnumConverter<BlueprintAgentId>), typeof(PluginJson.EnumConverter<BlueprintPhase>)])]
[JsonSerializable(typeof(BlueprintSettings))]
[JsonSerializable(typeof(BlueprintOpen))]
[JsonSerializable(typeof(BlueprintOpened))]
[JsonSerializable(typeof(BlueprintSetAuthor))]
[JsonSerializable(typeof(BlueprintAck))]
[JsonSerializable(typeof(BlueprintScope))]
[JsonSerializable(typeof(BlueprintChangedPayload))]
[JsonSerializable(typeof(BlueprintSelect))]
[JsonSerializable(typeof(BlueprintTextEdit))]
internal sealed partial class BlueprintJson : JsonSerializerContext;