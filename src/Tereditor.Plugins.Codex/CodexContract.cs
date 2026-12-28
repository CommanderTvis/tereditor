using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Codex;

public enum CodexInstructionsTarget
{
    Global,
    Project,
    [JsonStringEnumMemberName("project-override")] ProjectOverride
}

public enum CodexStatus
{
    Idle,
    Running,
    Blocked,
    Done
}

public enum CodexPlanStatus
{
    Pending,
    [JsonStringEnumMemberName("in_progress")] InProgress,
    Completed
}

public enum CodexScope
{
    Project,
    User,
    System
}

public enum CodexWritableScope
{
    Project,
    User
}

public enum CodexInstructionsScope
{
    Global,
    Project,
    /// <summary>tereditor's developer instructions, added to a session it launched with <c>developer_instructions</c>.</summary>
    Launch
}

public sealed record CodexTokenUsage(long Input, long Output, long CacheRead, long CacheWrite);

public sealed record CodexPlanItem(string Content, CodexPlanStatus Status);

public sealed record CodexStatusPush(string WorkspaceId, string TabKey, CodexStatus Status, string Event)
{
    public string? Model { get; init; }
    /// <summary>The reasoning effort Codex last reported (hook payload or rollout turn context).</summary>
    public string? Effort { get; init; }
    public string? Cwd { get; init; }
    public string? SessionId { get; init; }
    public CodexTokenUsage? Usage { get; init; }
    public IReadOnlyList<CodexPlanItem>? Plan { get; init; }
}

public sealed record CodexLayer(CodexScope Scope, string Path, bool Exists, bool Ignored)
{
    public string? Error { get; init; }
}

public sealed record CodexShadowedValue(JsonElement Value, CodexScope Scope, string Path);

public sealed record CodexSetting(string Key, IReadOnlyList<string> KeyPath, JsonElement Value, CodexScope Scope, string Path,
    IReadOnlyList<CodexShadowedValue> Shadowed);

public sealed record CodexMcpServer(string Name, CodexScope Scope, string Path, string Target);

public sealed record CodexInstructions(CodexInstructionsScope Scope, string Path, long Bytes)
{
    /// <summary>Worktree-relative, when the file lives in the worktree and can open in an editor tab.</summary>
    public string? RelativePath { get; init; }
}

/// <summary><see cref="Root"/> is the directory the instructions were discovered from: a Codex tab's CWD, else the worktree.</summary>
public sealed record CodexConfigSnapshot(string Root, string Home, IReadOnlyList<CodexLayer> Layers, IReadOnlyList<CodexSetting> Settings,
    IReadOnlyList<CodexMcpServer> McpServers, IReadOnlyList<CodexInstructions> Instructions, bool ProjectTrusted, bool HooksInstalled,
    bool HooksTrusted);

public sealed record CodexUsageWindow(string Id, string Label, double UsedPercent)
{
    public double? WindowDurationMins { get; init; }
    /// <summary>Unix seconds.</summary>
    public long? ResetsAt { get; init; }
}

public sealed record CodexAccount(bool LoggedIn, bool RequiresOpenaiAuth, IReadOnlyList<CodexUsageWindow> Usage)
{
    public string? Version { get; init; }
    public string? AuthMethod { get; init; }
    public string? Email { get; init; }
    public string? Plan { get; init; }
    public string? UsageFetchedAt { get; init; }
    public string? UsageError { get; init; }
    /// <summary>Set when another plugin governs Codex launches: the account Codex runs under, in place of the OpenAI account (which is then not read).</summary>
    public AgentGovernedAccount? Governed { get; init; }
    /// <summary>The model provider Codex runs under: the chosen source's name, or the built-in OpenAI sign-in.</summary>
    public string? Provider { get; init; }
}

public sealed record CodexModel(string Id, string Label);

public sealed record CodexIdePosition(int Line, int Character);

public sealed record CodexIdeRange(CodexIdePosition Start, CodexIdePosition End);

public sealed record CodexIdeFile(string Label, string Path);

public sealed record CodexIdeActiveFile(string Label, string Path, CodexIdeRange Selection, string ActiveSelectionContent);

public sealed record CodexIdeContext(IReadOnlyList<CodexIdeFile> OpenTabs)
{
    public CodexIdeActiveFile? ActiveFile { get; init; }
}

public sealed record CodexNoParams;

/// <summary>The developer instructions file on the host, and where earlier hand edits tereditor no longer uses were kept (null when none).</summary>
public sealed record CodexSystemPromptFile(string Path, string? IgnoredEdits);

public sealed record CodexWorkspaceParams(string WorkspaceId);

public sealed record CodexIdeReply(string RequestId, string WorkspaceId, bool Focused, CodexIdeContext Context);

public sealed record CodexIdeRequest(string RequestId, string WorkspaceId);

/// <summary>Sets one key of a config.toml, or removes it when <see cref="Value"/> is absent.</summary>
public sealed record CodexSetValueParams(string WorkspaceId, CodexWritableScope Scope, IReadOnlyList<string> KeyPath)
{
    /// <summary>A string, number, boolean or list of strings.</summary>
    public JsonElement? Value { get; init; }
}

/// <summary>A workspace, scoped to one terminal tab's Codex session when <see cref="TabKey"/> names one.</summary>
public sealed record CodexConfigParams(string WorkspaceId)
{
    public string? TabKey { get; init; }
}

public sealed record CodexCreateInstructionsParams(string WorkspaceId, CodexInstructionsTarget Target);

public sealed record CodexCreatedInstructions(string Path)
{
    public string? RelativePath { get; init; }
}

public sealed record CodexSettings
{
    public string Command { get; set; } = "codex";
    // Unset is an empty string, not null: a null is left out of the settings update, so the merge would keep the earlier choice.
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    /// <summary>Tells sessions tereditor launches that they run in tereditor; POSIX shells only.</summary>
    public bool AppendSystemPrompt { get; set; } = true;
    /// <summary>One of <see cref="CodexLaunch.PermissionModes"/>' ids; anything else adds no flags.</summary>
    public string PermissionMode { get; set; } = "default";
    /// <summary>Starts launcher-created Codex sessions by issuing <c>/ide on</c>.</summary>
    public bool IdeContext { get; init; }
    /// <summary>Hands every launched session tereditor's MCP server.</summary>
    public bool Mcp { get; set; } = true;
    /// <summary>Attaches launched sessions to the already-running Codex daemon; off launches <c>--no-daemon</c>. tereditor never starts the daemon.</summary>
    public bool SharedDaemon { get; set; } = true;
}

/// <summary>Whether a launch can attach to the running daemon now; <see cref="Reason"/> says why not, for the fallback notice.</summary>
public sealed record CodexDaemonState(bool Attach, string? Reason = null);

/// <summary>Which of the user's own Codex config an answer about writable roots reads: the workspace (for its scratch folder) and the launch's <c>--profile</c>.</summary>
public sealed record CodexRootsParams(string? WorkspaceId = null, string? Profile = null);

/// <summary>
/// The writable roots of the user's own Codex config, in their order, which a launch keeps. <see cref="Add"/> false means the
/// launch passes no roots override at all: the config cannot be read, a profile sets its own roots, or the scratch folder is already listed.
/// </summary>
public sealed record CodexWritableRoots(IReadOnlyList<string> Roots, bool Add = true);

public static class CodexContract
{
    /// <summary>
    /// Raise it for any change to the methods, channels or settings: halves that differ then stay dormant, while an older half would
    /// reject a new settings field and fall back to the defaults without saying so.
    /// </summary>
    public const int WireVersion = 10;

    public static readonly PluginMethod<CodexIdeReply, bool> IdeReply = new("ideReply");
    public static readonly PluginMethod<CodexNoParams, CodexAccount> Account = new("account");
    public static readonly PluginMethod<CodexNoParams, IReadOnlyList<CodexModel>> Models = new("models");
    /// <summary>A bounded, briefly cached <c>codex app-server daemon version</c> probe; never starts the daemon.</summary>
    public static readonly PluginMethod<CodexNoParams, CodexDaemonState> Daemon = new("daemon");
    /// <summary>The user's own <c>sandbox_workspace_write.writable_roots</c>, read for a launch that adds the scratch folder to them.</summary>
    public static readonly PluginMethod<CodexRootsParams, CodexWritableRoots> WritableRoots = new("writableRoots");
    public static readonly PluginMethod<CodexConfigParams, CodexConfigSnapshot> ConfigGet = new("configGet");
    public static readonly PluginMethod<CodexSetValueParams, CodexConfigSnapshot> SetValue = new("setValue");
    public static readonly PluginMethod<CodexCreateInstructionsParams, CodexCreatedInstructions> CreateInstructions = new("createInstructions");
    public static readonly PluginMethod<CodexConfigParams, CodexConfigSnapshot> InstallHooks = new("installHooks");
    public static readonly PluginMethod<CodexWorkspaceParams, IReadOnlyList<CodexStatusPush>> StatusSnapshot = new("statusSnapshot");
    public static readonly PluginMethod<CodexNoParams, CodexSystemPromptFile> SystemPromptGet = new("systemPromptGet");
    /// <summary>Whether the configured command is found on the host's <c>PATH</c>; undecided for a command line the probe cannot read.</summary>
    public static readonly PluginMethod<CodexNoParams, AgentInstall> Installed = new("installed");
    /// <summary>The instruction sections this agent's sessions in a workspace get, with the project's on/off choice for each.</summary>
    public static readonly PluginMethod<InstructionSectionQuery, InstructionSectionList> InstructionsList = new("instructionsList");
    /// <summary>Turns one section on or off in the project's <c>.tereditor/instructions.toml</c>.</summary>
    public static readonly PluginMethod<InstructionSectionToggle, InstructionSectionList> InstructionsSet = new("instructionsSet");

    public static readonly PluginChannel<CodexIdeRequest> IdeRequest = PluginChannel<CodexIdeRequest>.Event("ideRequest");
    // The fork declares this a state channel whose snapshot is a list; here a state channel's snapshot must be its
    // payload type, so it is an event channel and the UI half hydrates each workspace through StatusSnapshot itself.
    public static readonly PluginChannel<CodexStatusPush> Status = PluginChannel<CodexStatusPush>.Event("status");
    /// <summary>A project's <c>.tereditor/instructions.toml</c> changed; open instruction views re-read their sections.</summary>
    public static readonly PluginChannel<InstructionSectionsChanged> InstructionsChanged = PluginChannel<InstructionSectionsChanged>.Event("instructionsChanged");

    public static readonly PluginContract Contract = PluginContract.Create<CodexSettings>(CodexManifest.Id, WireVersion,
        [IdeReply, Account, Models, Daemon, WritableRoots, ConfigGet, SetValue, CreateInstructions, InstallHooks, StatusSnapshot, SystemPromptGet, Installed, InstructionsList, InstructionsSet, AgentToolsContract.Tools, .. AgentSkillsContract.Methods, AgentSignInContract.SignIn], [IdeRequest, Status, InstructionsChanged, AgentToolsContract.Changed, AgentSkillsContract.Progress],
        CodexJson.Default, AgentToolsContract.Json, AgentSkillsContract.Json, AgentSignInContract.Json);
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<CodexDaemonMode>), typeof(PluginJson.EnumConverter<CodexValueShape>), typeof(PluginJson.EnumConverter<CodexInstructionsTarget>), typeof(PluginJson.EnumConverter<CodexStatus>), typeof(PluginJson.EnumConverter<CodexPlanStatus>), typeof(PluginJson.EnumConverter<CodexScope>), typeof(PluginJson.EnumConverter<CodexWritableScope>), typeof(PluginJson.EnumConverter<CodexInstructionsScope>)])]
[JsonSerializable(typeof(CodexSettings))]
[JsonSerializable(typeof(CodexIdeReply))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(CodexNoParams))]
[JsonSerializable(typeof(AgentInstall))]
[JsonSerializable(typeof(CodexAccount))]
[JsonSerializable(typeof(IReadOnlyList<CodexModel>))]
[JsonSerializable(typeof(CodexDaemonState))]
[JsonSerializable(typeof(CodexRootsParams))]
[JsonSerializable(typeof(CodexWritableRoots))]
[JsonSerializable(typeof(CodexConfigParams))]
[JsonSerializable(typeof(CodexConfigSnapshot))]
[JsonSerializable(typeof(CodexSetValueParams))]
[JsonSerializable(typeof(CodexCreateInstructionsParams))]
[JsonSerializable(typeof(CodexCreatedInstructions))]
[JsonSerializable(typeof(CodexWorkspaceParams))]
[JsonSerializable(typeof(IReadOnlyList<CodexStatusPush>))]
[JsonSerializable(typeof(CodexStatusPush))]
[JsonSerializable(typeof(CodexSystemPromptFile))]
[JsonSerializable(typeof(InstructionSectionQuery))]
[JsonSerializable(typeof(InstructionSectionList))]
[JsonSerializable(typeof(InstructionSectionToggle))]
[JsonSerializable(typeof(CodexIdeRequest))]
[JsonSerializable(typeof(InstructionSectionsChanged))]
internal sealed partial class CodexJson : JsonSerializerContext;