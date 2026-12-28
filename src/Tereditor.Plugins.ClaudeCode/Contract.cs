using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.ClaudeCode;

// The Claude Code, IDE-bridge and agent-status domain, as records the wire contract below names.

public enum ClaudeConfigScope { Managed, Local, Project, User, Default }

public enum ClaudeWritableScope { User, Project, Local }

public sealed record ClaudeConfigOrigin(ClaudeConfigScope Scope, string? Path = null)
{
    /// <summary>Where inside the file the value is declared, as JSON object keys; null when the file is the value.</summary>
    public IReadOnlyList<string>? KeyPath { get; init; }
}

public sealed record ClaudeShadowedValue(JsonElement Value, ClaudeConfigOrigin Origin);

public sealed record ClaudeSettingValue(string Key, JsonElement Value, ClaudeConfigOrigin Origin, IReadOnlyList<ClaudeShadowedValue> Shadowed)
{
    /// <summary>The key's entry in Claude Code's settings reference; null for a key that reference does not list.</summary>
    public string? DocsUrl { get; init; }
}

public enum ClaudeContextKind
{
    Instructions,
    [JsonStringEnumMemberName("local-instructions")] LocalInstructions,
    Rules,
    Memory,
    Import,
    [JsonStringEnumMemberName("system-prompt")] SystemPrompt
}

public sealed record ClaudeContextLayer(ClaudeContextKind Kind, string Label, string Path, ClaudeConfigOrigin Origin, long Bytes)
{
    public IReadOnlyList<string>? PathGlobs { get; init; }
    public bool? Lazy { get; init; }
    /// <summary>For a rule file: one sentence saying why it does not load as its <c>paths</c> suggest; null when it does.</summary>
    public string? Note { get; init; }
    /// <summary>For a rule with <c>paths</c>: the folder its patterns start from.</summary>
    public string? PatternBase { get; init; }
    /// <summary>For a rule in a folder below the session's: that folder, relative to the session's, with forward slashes.</summary>
    public string? Folder { get; init; }
    /// <summary>Nesting under the file that <c>@</c>-imported this one; null for a layer loaded in its own right.</summary>
    public int? Depth { get; init; }
}

public enum ClaudeCapabilityKind { Mcp, Plugin, Skill, Agent, Hook, Marketplace }

/// <summary>What a plugin adds to Claude Code, by kind.</summary>
public enum ClaudePluginPartKind { Skill, Command, Agent, Hook, Mcp, Lsp, OutputStyle, Workflow, Theme, Monitor }

/// <summary>
/// One thing an installed plugin adds. The name is the one Claude Code shows (<c>plugin:skill</c>). The description is a
/// one-line summary, never a secret: an MCP or LSP server shows its transport or file types only.
/// </summary>
public sealed record ClaudePluginPart(ClaudePluginPartKind Kind, string Name)
{
    public string? Description { get; init; }
    /// <summary>The file that declares it, which the pane opens; null for a part declared inline with no file of its own.</summary>
    public string? Path { get; init; }
}

/// <summary>What <c>claude mcp list</c> or a session says about a server it checked; <c>Waiting</c> is a sign-in the browser has to finish.</summary>
public enum ClaudeMcpStatus { Connected, NeedsAuth, Pending, Failed, Disabled, Unknown, Waiting }

public sealed record ClaudeCapability(ClaudeCapabilityKind Kind, string Name, ClaudeConfigOrigin Origin, bool Enabled)
{
    public string? Detail { get; init; }
    /// <summary>For a server from <c>claude mcp list</c>: its health; null for a row that was not checked.</summary>
    public ClaudeMcpStatus? Status { get; init; }
    /// <summary>The raw status text Claude printed; the pane shows it when the status is <c>Unknown</c>.</summary>
    public string? StatusText { get; init; }
    /// <summary>For a server: why its last sign-in or reconnect failed; null when nothing did.</summary>
    public string? Message { get; init; }
    /// <summary>For a plugin: what it adds, read from its installed files; null when those files are not found.</summary>
    public IReadOnlyList<ClaudePluginPart>? Parts { get; init; }
    /// <summary>The setting that switched this off, when something did.</summary>
    public ClaudeConfigOrigin? DisabledBy { get; init; }
}

public enum ClaudeUsageSeverity { Normal, Warning, Critical }

public sealed record ClaudeUsageWindow(string Id, string Label, int Percent, ClaudeUsageSeverity Severity)
{
    public string? ResetsAt { get; init; }
}

public sealed record ClaudeAccount(bool LoggedIn, IReadOnlyList<ClaudeUsageWindow> Usage)
{
    public string? Version { get; init; }
    public string? Email { get; init; }
    public string? Organization { get; init; }
    public string? Subscription { get; init; }
    public string? AuthMethod { get; init; }
    /// <summary>When the usage was read from <c>claude /usage</c>; null when it is unavailable.</summary>
    public string? UsageFetchedAt { get; init; }
    /// <summary>Why the latest read of the usage failed; the numbers above are then the last good ones, with their age. Null after a good read.</summary>
    public string? UsageError { get; init; }
    /// <summary>Set when another plugin governs Claude Code launches: the account Claude Code runs under, in place of the Claude account and its usage (which are then not read).</summary>
    public AgentGovernedAccount? Governed { get; init; }
    /// <summary>The model provider Claude Code runs under: the chosen source's name, or the built-in Claude sign-in.</summary>
    public string? Provider { get; init; }
    /// <summary>Whether Claude Code runs on its built-in sign-in (no model source chosen), so its own usage is the one that applies.</summary>
    public bool ProviderInternal { get; init; }
}

public enum ClaudeProblemSeverity { Warning, Info }

public sealed record ClaudeConfigProblem(ClaudeProblemSeverity Severity, string Title, string Detail)
{
    public string? Path { get; init; }
}

public sealed record ClaudeInspectedFile(string Path, ClaudeConfigScope Scope, bool Exists);

public sealed record ClaudeConfigSnapshot(
    string WorkspaceId,
    string Root,
    IReadOnlyList<ClaudeContextLayer> Context,
    IReadOnlyList<ClaudeSettingValue> Settings,
    IReadOnlyList<ClaudeCapability> Capabilities,
    IReadOnlyList<ClaudeConfigProblem> Problems,
    IReadOnlyList<ClaudeInspectedFile> Inspected,
    // Every key Claude Code documents, so a key can be added without already appearing in a file.
    IReadOnlyList<string> KnownSettingKeys)
{
    /// <summary>Every settings entry that turns a tool, skill or MCP server off, in each file that holds one.</summary>
    public IReadOnlyList<ClaudeDenial> Denials { get; init; } = [];
    /// <summary>The user's and the project's skill and command files, which <c>/context</c> leaves out once they are off.</summary>
    public IReadOnlyList<ClaudeSkillFile> Skills { get; init; } = [];
}

/// <summary>A <c>permissions.deny</c> rule, a <c>skillOverrides</c> value or an entry of one of the three MCP server lists.</summary>
public enum ClaudeDenialKind { Rule, SkillOverride, DeniedMcpServer, DisabledMcpjsonServer, DisabledMcpServer }

/// <summary>One entry that turns something off: the rule, skill key or server name as written, and the file that holds it.</summary>
public sealed record ClaudeDenial(ClaudeDenialKind Kind, string Rule, ClaudeConfigOrigin Origin)
{
    /// <summary>For a skill override: its value, <c>off</c> or <c>user-invocable-only</c>.</summary>
    public string? Value { get; init; }
    /// <summary>The pane has no edit that removes this entry, so it only says where it is.</summary>
    public bool ReadOnly { get; init; }
}

/// <summary>A skill or command file under the name <c>/context</c> lists it by; <c>Key</c> is the name <c>skillOverrides</c> uses.</summary>
public sealed record ClaudeSkillFile(string Name, string Key, ClaudeConfigScope Scope, string Path)
{
    /// <summary>A skill folder's other files, relative to it, links left out and at most 200; none for a command.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>The rules in folders below <paramref name="Root"/>, and why some may be missing.</summary>
public sealed record ClaudeNestedRules(string Root, IReadOnlyList<ClaudeContextLayer> Rules, IReadOnlyList<ClaudeConfigProblem> Problems);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AddMarketplace), "add")]
[JsonDerivedType(typeof(RemoveMarketplace), "remove")]
[JsonDerivedType(typeof(UpdateMarketplace), "update")]
public abstract record ClaudeMarketplaceAction;
public sealed record AddMarketplace(string Source, ClaudeWritableScope Scope) : ClaudeMarketplaceAction;
public sealed record RemoveMarketplace(string Name, ClaudeWritableScope Scope) : ClaudeMarketplaceAction;
public sealed record UpdateMarketplace(string Name) : ClaudeMarketplaceAction;

public enum ClaudeFileTemplate
{
    [JsonStringEnumMemberName("project-local-instructions")] ProjectLocalInstructions,
    [JsonStringEnumMemberName("project-instructions")] ProjectInstructions,
    [JsonStringEnumMemberName("project-rule")] ProjectRule
}

public enum ClaudeMcpTransport { Stdio, Http, Sse }

public sealed record ClaudeMcpServerDraft(ClaudeMcpTransport Transport)
{
    public string? Command { get; init; }
    public IReadOnlyList<string>? Args { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

public enum ClaudeHookEvent
{
    [JsonStringEnumMemberName("PreToolUse")] PreToolUse,
    [JsonStringEnumMemberName("PostToolUse")] PostToolUse,
    [JsonStringEnumMemberName("UserPromptSubmit")] UserPromptSubmit,
    [JsonStringEnumMemberName("Notification")] Notification,
    [JsonStringEnumMemberName("Stop")] Stop,
    [JsonStringEnumMemberName("SubagentStop")] SubagentStop,
    [JsonStringEnumMemberName("SessionStart")] SessionStart,
    [JsonStringEnumMemberName("SessionEnd")] SessionEnd,
    [JsonStringEnumMemberName("PreCompact")] PreCompact
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GithubMarketplaceSource), "github")]
[JsonDerivedType(typeof(DirectoryMarketplaceSource), "directory")]
public abstract record ClaudeMarketplaceSource;
public sealed record GithubMarketplaceSource(string Repo) : ClaudeMarketplaceSource;
public sealed record DirectoryMarketplaceSource(string Path) : ClaudeMarketplaceSource;

/// <summary>One change the pane can propose; every one is shown as a diff and approved before it is written.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SettingEdit), "setting")]
[JsonDerivedType(typeof(McpEdit), "mcp")]
[JsonDerivedType(typeof(McpAddEdit), "mcp-add")]
[JsonDerivedType(typeof(McpRemoveEdit), "mcp-remove")]
[JsonDerivedType(typeof(PluginEdit), "plugin")]
[JsonDerivedType(typeof(PluginAddEdit), "plugin-add")]
[JsonDerivedType(typeof(HookEdit), "hook")]
[JsonDerivedType(typeof(SkillCreateEdit), "skill-create")]
[JsonDerivedType(typeof(SkillEdit), "skill")]
[JsonDerivedType(typeof(DenyToolEdit), "deny-tool")]
[JsonDerivedType(typeof(FileEdit), "file")]
public abstract record ClaudeEdit;
/// <summary>Sets a dotted key; a null value removes it. A value is a boolean, number, string or list of strings.</summary>
public sealed record SettingEdit(string Key, JsonElement? Value = null) : ClaudeEdit;
public sealed record McpEdit(string Server, bool Allowed) : ClaudeEdit;
public sealed record McpAddEdit(string Server, ClaudeMcpServerDraft Draft) : ClaudeEdit;
/// <summary>Deletes a server the scope's own file declares (<c>.mcp.json</c> or <c>~/.claude.json</c>); a plugin's or a connector's is refused.</summary>
public sealed record McpRemoveEdit(string Server) : ClaudeEdit;
public sealed record PluginEdit(string Name, bool Enabled) : ClaudeEdit;
public sealed record PluginAddEdit(string Marketplace, ClaudeMarketplaceSource Source, string Plugin) : ClaudeEdit;
public sealed record HookEdit(ClaudeHookEvent Event, string Matcher, string Command) : ClaudeEdit;
public sealed record SkillCreateEdit(string Name, string Description) : ClaudeEdit;
public sealed record SkillEdit(string Name, bool Enabled) : ClaudeEdit;
/// <summary>Adds (Denied) or removes one rule of <c>permissions.deny</c>: a bare tool name, <c>mcp__server__*</c> or <c>Skill(name)</c>, which hide that tool or skill from Claude.</summary>
public sealed record DenyToolEdit(string Rule, bool Denied) : ClaudeEdit;
public sealed record FileEdit(ClaudeFileTemplate Template) : ClaudeEdit;

public sealed record ClaudeEditRequest(string WorkspaceId, ClaudeWritableScope Scope, ClaudeEdit Edit)
{
    public string? TabKey { get; init; }
}

public sealed record ClaudeApplyRequest(string WorkspaceId, ClaudeWritableScope Scope, ClaudeEdit Edit, string BaseHash)
{
    public string? TabKey { get; init; }
}

public enum ClaudeDiffKind { Context, Add, Remove, Gap }

/// <summary>A diff line; a gap is elided unchanged text, carrying how many lines it stands for.</summary>
public sealed record ClaudeDiffLine(ClaudeDiffKind Kind, string Text);

public sealed record ClaudeEditPlan(
    string Path,
    bool Exists,
    // One sentence naming both the change and who it affects.
    string Summary,
    IReadOnlyList<ClaudeDiffLine> Diff,
    // Reasons the write may not do what the user expects; never a reason to refuse it.
    IReadOnlyList<string> Warnings,
    // The content this plan was built from, so applying can refuse if the file moved underneath it.
    string BaseHash,
    // False when the edit would leave the file exactly as it is.
    bool Changes);

public sealed record FileContent(string Content, string Hash);

/// <summary>A compare-and-swap write: written with the new hash, or refused with what is on disk now.</summary>
public sealed record FileWriteResult(bool Written)
{
    public string? Hash { get; init; }
    public FileContent? Disk { get; init; }
}

public sealed record IdeSelection(int StartLine, int StartColumn, int EndLine, int EndColumn);

/// <summary>Pushed by the client on every selection or active-file change while the plugin is active.</summary>
public sealed record IdeSelectionChanged(string WorkspaceId, string Path, string Text, IdeSelection Selection);

/// <summary>A file, or one-based lines of it, the user sends to Claude's prompt as a reference.</summary>
public sealed record IdeAtMention(string WorkspaceId, string Path)
{
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
}

/// <summary>How many of the workspace's Claude sessions took the reference.</summary>
public sealed record IdeAtMentionResult(int Sessions);

/// <summary>Pushed by the client when a tab holding one of these paths closes.</summary>
public sealed record IdeDocumentClosed(string WorkspaceId, string Path);

public enum IdeActionKind { OpenFile, OpenDiff, GetOpenEditors, CheckDocumentDirty, SaveDocument, CloseTab, CloseAllDiffTabs }

/// <summary>The union of every IDE action's parameters; each action reads its own.</summary>
public sealed record IdeActionParams
{
    public string? Path { get; init; }
    public bool? Preview { get; init; }
    public string? StartText { get; init; }
    public string? EndText { get; init; }
    public string? OldPath { get; init; }
    public string? NewPath { get; init; }
    public string? NewContent { get; init; }
    public string? TabName { get; init; }
}

/// <summary>A host-initiated action, pushed to the client that owns the terminal; exactly one reply is expected.</summary>
public sealed record IdeActionRequest(string Id, string WorkspaceId, IdeActionKind Kind, IdeActionParams Params);

public sealed record IdeOpenEditorInfo(string Path, bool IsDirty);

public sealed record IdeActionResult(bool Ok)
{
    public JsonElement? Value { get; init; }
    public string? Error { get; init; }
}

public sealed record IdeActionReply(string Id, IdeActionResult Result);

public enum ClaudeCodeStatus { Idle, Running, Blocked, Done, Failed }

public enum AgentTodoStatus { Pending, [JsonStringEnumMemberName("in_progress")] InProgress, Completed }

/// <summary>One item of the agent's own plan: Claude Code's TodoWrite list, relayed as it was written.</summary>
public sealed record AgentTodoItem(string Content, AgentTodoStatus Status)
{
    public string? ActiveForm { get; init; }
}

/// <summary>What the hook plugin posts for one Claude Code lifecycle event.</summary>
public sealed record AgentStatusReport(string Event)
{
    [JsonPropertyName("session_id")] public string? SessionId { get; init; }
    public string? Cwd { get; init; }
    public string? Project { get; init; }
    /// <summary>Where Claude Code itself says the session's transcript is, honouring its own CLAUDE_CONFIG_DIR.</summary>
    [JsonPropertyName("transcript_path")] public string? TranscriptPath { get; init; }
    public string? Summary { get; init; }
    public string? Query { get; init; }
    public string? Response { get; init; }
    [JsonPropertyName("tool_name")] public string? ToolName { get; init; }
    [JsonPropertyName("error_type")] public string? ErrorType { get; init; }
    /// <summary>What the session is running on right now; both can change mid-chat.</summary>
    public string? Model { get; init; }
    public string? Effort { get; init; }
    /// <summary>False when the event settles status only: a continuation's Stop, which must not notify twice.</summary>
    public bool? Notify { get; init; }
    /// <summary>The agent's whole current plan; present only on a report that rewrote it.</summary>
    public IReadOnlyList<AgentTodoItem>? Todos { get; init; }
}

public sealed record AgentTokenUsage(long Input, long Output, long CacheRead, long CacheWrite)
{
    /// <summary>What the main transcript's latest assistant message sent as context (input plus cache read and write); null before the first reply.</summary>
    public long? Context { get; init; }
}

/// <summary>One row of <c>/context</c>'s "Estimated usage by category" table, in the order Claude Code prints it.</summary>
public sealed record ClaudeContextCategory(string Name, long Tokens, double Percent);

/// <summary>A row of <c>/context</c>'s MCP tools, memory files or skills table: a name, where it comes from, and its token estimate.</summary>
public sealed record ClaudeContextItem(string Name, string Source, long Tokens);

/// <summary>What <c>claude /context</c> reported for a fresh session started the way a tab starts.</summary>
public sealed record ClaudeContextBreakdown(string Model, long Used, long Window, IReadOnlyList<ClaudeContextCategory> Categories)
{
    public IReadOnlyList<ClaudeContextItem> McpTools { get; set; } = [];
    public IReadOnlyList<ClaudeContextItem> MemoryFiles { get; set; } = [];
    public IReadOnlyList<ClaudeContextItem> Skills { get; set; } = [];
    /// <summary>
    /// What the <c>--append-system-prompt-file</c> files cost: the "System prompt" difference against the same run without
    /// them, since <c>/context</c> does not list them; null when the run appends none or the bare run failed.
    /// </summary>
    public long? AppendedPromptTokens { get; init; }
    /// <summary>
    /// Skills an earlier run for the same directory and flags listed and this one does not, with the tokens they took then.
    /// A denied skill drops out of <c>/context</c>; this is how the pane still knows a bundled one. Kept in host memory only.
    /// </summary>
    public IReadOnlyList<ClaudeContextItem> EarlierSkills { get; init; } = [];
    /// <summary>MCP tools an earlier run listed and this one does not, the same way.</summary>
    public IReadOnlyList<ClaudeContextItem> EarlierMcpTools { get; init; } = [];
}

/// <summary>The host's cached baseline for a tab's directory and launch flags, whether a run is under way, and why the last one failed.</summary>
public sealed record ClaudeContextUsage(bool Running)
{
    public ClaudeContextBreakdown? Breakdown { get; init; }
    public string? Error { get; init; }
    /// <summary>When the breakdown was measured (UTC, ISO 8601).</summary>
    public string? MeasuredAt { get; init; }
}

public sealed record ContextUsageParams(string WorkspaceId)
{
    public string? TabKey { get; init; }
    /// <summary>Measure again even when nothing the baseline reads has changed.</summary>
    public bool? Refresh { get; init; }
}

/// <summary>A baseline for this workspace finished measuring; clients showing it ask again.</summary>
public sealed record ContextUsageChanged(string WorkspaceId);

/// <summary>Claude's configuration changed through the host; <c>WorkspaceId</c> is null when every workspace reads it (a user-level file).</summary>
public sealed record ConfigChanged(string? WorkspaceId);

/// <summary>The host read the account usage in the background; open Account tabs read it again. <paramref name="Failed"/> is set when that read failed.</summary>
public sealed record AccountUsageChanged(bool Failed);

public sealed record ClaudeCodeStatusPush(string WorkspaceId, string TabKey, AgentStatusReport Report, ClaudeCodeStatus? Status = null)
{
    /// <summary>Read by the host from the session's own transcript, never sent by the hook.</summary>
    public AgentTokenUsage? Usage { get; init; }
}

/// <summary>The plugin's settings namespace. Every member has a default, so a bare enable validates.</summary>
/// <remarks>Unlike other plugin settings, an unknown key is dropped rather than refused: a profile saved by an older build (its <c>advisor</c>) keeps its other settings.</remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record ClaudeCodeSettings
{
    public string Command { get; set; } = "claude";
    // An unset launch default is an empty string, not null: settings updates are merged, and only a value can clear an earlier one.
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public bool DisableAgentView { get; set; } = true;
    public bool AppendSystemPrompt { get; set; } = true;
    /// <summary>The <c>--permission-mode</c> tereditor launches with; empty adds no flag, so Claude's own default applies.</summary>
    public string PermissionMode { get; set; } = "";
    /// <summary>Adds <c>--chrome</c> to every tereditor launch; off leaves the CLI's own Chrome default in charge (a chat applies that default itself).</summary>
    public bool Chrome { get; init; }
    /// <summary>Starts new sessions with Claude Code's experimental code mode (<c>CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=1</c>). Each session keeps the mode it started in.</summary>
    public bool CodeMode { get; init; }
    /// <summary>Debug mode: a chat keeps a log of the raw JSON it exchanges with the Claude process (credentials hidden, memory only) and shows it in a Debug panel. Read when a chat starts.</summary>
    public bool DebugMode { get; init; }
    /// <summary>How a tereditor launch is presented: the CLI's terminal UI, or the chat view driven over stream-json.</summary>
    public ClaudeCodeMode Mode { get; init; }
    /// <summary>
    /// Agent teams for sessions tereditor starts: off (the default; the feature is experimental), teammates inside the lead's
    /// terminal, or each teammate in a terminal of its own. Set through the launch line and its environment, never in Claude's files.
    /// </summary>
    public ClaudeAgentTeams AgentTeams { get; init; }
    /// <summary>The chips under the input that Claude chats hide (the chat view's chip keys); null before the user chose, which hides the view's defaults.</summary>
    [JsonPropertyName("chatHiddenChips")]
    public IReadOnlyList<string>? ChatHiddenChips { get; init; }
}

public sealed record WorkspaceParams(string WorkspaceId)
{
    public string? TabKey { get; init; }
}

/// <summary>Claude Code's own Chrome default (<c>claudeInChromeDefaultEnabled</c>).</summary>
public sealed record ChromeDefaultResult(bool Enabled);

public sealed record SessionModeParams(string WorkspaceId)
{
    /// <summary>The session to look up; null asks for the newest one of the folder.</summary>
    public string? SessionId { get; init; }
}

/// <summary>The session that was looked up and whether its file records code mode; <paramref name="CodeMode"/> is null when the session or the record is not there.</summary>
public sealed record SessionModeResult(string? SessionId, bool? CodeMode);

public sealed record AccountParams
{
    public bool? Refresh { get; init; }
}

public sealed record NoParams;

/// <summary>The appended system prompt file on the host, and where earlier hand edits tereditor no longer uses were kept (null when none).</summary>
public sealed record SystemPromptFile(string Path, string? IgnoredEdits);

public sealed record PluginUninstallPlanParams(string WorkspaceId, string Name, ClaudeWritableScope Scope);

public sealed record PluginUninstallParams(string WorkspaceId, string Name, ClaudeWritableScope Scope)
{
    public string? TabKey { get; init; }
}

public sealed record PluginMovePlanParams(string WorkspaceId, string Name, ClaudeWritableScope From, ClaudeWritableScope To);

public sealed record PluginMoveParams(string WorkspaceId, string Name, ClaudeWritableScope From, ClaudeWritableScope To)
{
    public string? TabKey { get; init; }
}

/// <summary>A skill folder moved between the user's skills directory and the project's.</summary>
public sealed record SkillMoveParams(string WorkspaceId, string Name, ClaudeWritableScope From, ClaudeWritableScope To)
{
    public string? TabKey { get; init; }
}

/// <summary>The full paths a skill move reads and writes on the host, and why it cannot happen (null when it can).</summary>
public sealed record SkillMoveInfo(string From, string To, string? Problem);

/// <summary>What the pane can delete: a skill folder, a command file or a subagent file of the user or the project.</summary>
public enum ClaudeEntryKind { Skill, Command, Agent }

/// <summary>Deletes one skill folder, command file or subagent file; <c>Path</c> is the folder or the file.</summary>
public sealed record EntryDeleteParams(string WorkspaceId, ClaudeEntryKind Kind, string Path)
{
    public string? TabKey { get; init; }
}

/// <summary>
/// What a delete removes: the path, whether it is a link (then only the link goes, never what it points to), how many
/// files go with it, and why it cannot happen (null when it can).
/// </summary>
public sealed record EntryDeleteInfo(string Path, bool Link, int Files, string? Problem)
{
    public string? LinkTarget { get; init; }
}

public sealed record MarketplacePlanParams(string WorkspaceId, ClaudeMarketplaceAction Action);

public sealed record MarketplaceRunParams(string WorkspaceId, ClaudeMarketplaceAction Action)
{
    public string? TabKey { get; init; }
}

public sealed record ReadFileParams(string WorkspaceId, string Path)
{
    public string? TabKey { get; init; }
}

public sealed record WriteFileParams(string WorkspaceId, string Path, string Content, string BaseHash)
{
    public string? TabKey { get; init; }
}

public sealed record StatusSnapshotParams(string WorkspaceId);

/// <summary>One agent-team teammate that runs in a tereditor terminal: its tab key, the name Claude Code gave it and its color (a tmux color name).</summary>
public sealed record Teammate(string TabKey, string Name, string Color)
{
    /// <summary>False while Claude Code holds the pane as a placeholder, before the teammate's command starts.</summary>
    public bool Started { get; init; }
}

/// <summary>Every teammate a lead terminal started, in the order Claude Code made their panes; an empty list ends the lead's team.</summary>
public sealed record TeammateList(string WorkspaceId, string LeadTabKey, IReadOnlyList<Teammate> Teammates);

/// <summary>How tereditor starts Claude Code agent teams: off, teammates inside the lead's terminal, or each teammate in a terminal of its own.</summary>
public enum ClaudeAgentTeams { Off, InLead, Terminals }

/// <summary>Where agent teams are already on outside tereditor: the variable in the host's environment or Claude's settings files (null when off there).</summary>
public sealed record AgentTeamsProbe(string? EnabledBy)
{
    /// <summary>Whether the host can open teammates as terminals (a POSIX host with its tmux shim written and curl on PATH).</summary>
    public bool TeammateTerminals { get; init; }
}

public sealed record CommandPlan(IReadOnlyList<string> Command);

public sealed record CommandsPlan(IReadOnlyList<IReadOnlyList<string>> Commands);

public sealed record CommandOutput(string Output);

public sealed record McpListResult(IReadOnlyList<ClaudeCapability> Capabilities)
{
    /// <summary>The state of the servers a file does declare, whose rows come from the configuration snapshot.</summary>
    public IReadOnlyList<ClaudeMcpState> Declared { get; init; } = [];
}

/// <summary>How a tereditor launch of Claude Code is presented: the CLI's terminal UI, or the chat view over stream-json.</summary>
public enum ClaudeCodeMode { Terminal, Chat }

/// <summary>The plugin's wire contract: its methods under <c>plugin.claude-code.*</c> and its two channels.</summary>
public static class ClaudeCodeContract
{
    public const string Id = "claude-code";

    /// <summary>Names the host's system prompt file in every terminal; the launch line refers to it.</summary>
    public const string PromptFileVariable = "TEREDITOR_CLAUDE_PROMPT_FILE";

    /// <summary>The bundled Claude plugin directory on the terminal host.</summary>
    public const string PluginDirectoryVariable = "TEREDITOR_CLAUDE_PLUGIN_DIR";

    /// <summary>Names the folder tereditor creates this project's worktrees in, in every terminal.</summary>
    public const string WorktreesVariable = "TEREDITOR_WORKTREES_DIR";
    /// <summary>The workspace's host-owned scratch directory, outside the project, set in every terminal and granted to the session with <c>--add-dir</c>.</summary>
    public const string ScratchVariable = "TEREDITOR_SCRATCH_DIR";

    /// <summary>Where the hook plugin posts its reports: this plugin's status route, with the terminal's token.</summary>
    public const string StatusUrlVariable = "TEREDITOR_AGENT_STATUS_URL";

    /// <summary>The directory of tereditor's tmux shim for agent teams, in every terminal; only a launch with teammates as terminals puts it on PATH.</summary>
    public const string TmuxShimDirectoryVariable = "TEREDITOR_CLAUDE_TMUX_DIR";

    public static readonly PluginMethod<WorkspaceParams, ClaudeConfigSnapshot> ConfigGet = new("configGet");
    public static readonly PluginMethod<AccountParams, ClaudeAccount> Account = new("account");
    public static readonly PluginMethod<NoParams, SystemPromptFile> SystemPromptGet = new("systemPromptGet");
    /// <summary>Whether the configured command is found on the host's <c>PATH</c>; undecided for a command line the probe cannot read.</summary>
    public static readonly PluginMethod<NoParams, AgentInstall> Installed = new("installed");
    /// <summary>The instruction sections this agent's sessions in a workspace get, with the project's on/off choice for each.</summary>
    public static readonly PluginMethod<InstructionSectionQuery, InstructionSectionList> InstructionsList = new("instructionsList");
    /// <summary>Turns one section on or off in the project's <c>.tereditor/instructions.toml</c>.</summary>
    public static readonly PluginMethod<InstructionSectionToggle, InstructionSectionList> InstructionsSet = new("instructionsSet");
    public static readonly PluginMethod<PluginUninstallPlanParams, CommandPlan> PluginUninstallPlan = new("pluginUninstallPlan");
    public static readonly PluginMethod<PluginUninstallParams, CommandOutput> PluginUninstall = new("pluginUninstall");
    public static readonly PluginMethod<PluginMovePlanParams, CommandsPlan> PluginMovePlan = new("pluginMovePlan");
    public static readonly PluginMethod<PluginMoveParams, CommandOutput> PluginMove = new("pluginMove");
    public static readonly PluginMethod<SkillMoveParams, SkillMoveInfo> SkillMovePlan = new("skillMovePlan");
    public static readonly PluginMethod<SkillMoveParams, SkillMoveInfo> SkillMove = new("skillMove");
    public static readonly PluginMethod<EntryDeleteParams, EntryDeleteInfo> EntryDeletePlan = new("entryDeletePlan");
    public static readonly PluginMethod<EntryDeleteParams, EntryDeleteInfo> EntryDelete = new("entryDelete");
    public static readonly PluginMethod<MarketplacePlanParams, CommandPlan> MarketplacePlan = new("marketplacePlan");
    public static readonly PluginMethod<MarketplaceRunParams, CommandOutput> MarketplaceRun = new("marketplaceRun");
    /// <summary>The servers Claude itself reaches (claude.ai connectors, plugin servers) that no file declares.</summary>
    public static readonly PluginMethod<WorkspaceParams, McpListResult> McpList = new("mcpList");
    /// <summary>Signs in to, reconnects or switches one server through Claude Code's control protocol. Only a click asks for it.</summary>
    public static readonly PluginMethod<ClaudeMcpActionParams, ClaudeMcpActionResult> McpAct = new("mcpAct");
    public static readonly PluginMethod<StatusSnapshotParams, IReadOnlyList<ClaudeMcpStates>> McpStatesSnapshot = new("mcpStatesSnapshot");
    public static readonly PluginMethod<WorkspaceParams, ClaudeNestedRules> NestedRules = new("nestedRules");
    public static readonly PluginMethod<ReadFileParams, FileContent> ReadFile = new("readFile");
    public static readonly PluginMethod<WriteFileParams, FileWriteResult> WriteFile = new("writeFile");
    public static readonly PluginMethod<ClaudeEditRequest, ClaudeEditPlan> PlanEdit = new("planEdit");
    public static readonly PluginMethod<ClaudeApplyRequest, ClaudeEditPlan> ApplyEdit = new("applyEdit");
    /// <summary>The permission modes the host's CLI accepts, read once from its help, and the user's configured default.</summary>
    public static readonly PluginMethod<NoParams, PermissionModesResult> PermissionModesGet = new("permissionModesGet");
    /// <summary>Whether the host's Claude Code turns Chrome on by itself, so the pane and the launcher say what a start really does.</summary>
    public static readonly PluginMethod<NoParams, ChromeDefaultResult> ChromeDefault = new("chromeDefault");
    /// <summary>Whether a session of the workspace's folder ran in code mode, from its own session file; with no id, the newest session, which <c>--continue</c> picks up.</summary>
    public static readonly PluginMethod<SessionModeParams, SessionModeResult> SessionMode = new("sessionMode");
    public static readonly PluginMethod<IdeSelectionChanged, Ack> SelectionChanged = new("selectionChanged");
    public static readonly PluginMethod<IdeDocumentClosed, Ack> DocumentClosed = new("documentClosed");
    public static readonly PluginMethod<IdeAtMention, IdeAtMentionResult> AtMention = new("atMention");
    public static readonly PluginMethod<IdeActionReply, Ack> ActionReply = new("actionReply");
    public static readonly PluginMethod<StatusSnapshotParams, IReadOnlyList<ClaudeCodeStatusPush>> StatusSnapshot = new("statusSnapshot");
    /// <summary>The agent-team teammates of a workspace's lead terminals.</summary>
    public static readonly PluginMethod<StatusSnapshotParams, IReadOnlyList<TeammateList>> TeammatesSnapshot = new("teammatesSnapshot");
    /// <summary>Whether the user's own environment or Claude settings already turn agent teams on, so Settings can say so.</summary>
    public static readonly PluginMethod<NoParams, AgentTeamsProbe> AgentTeamsGet = new("agentTeamsGet");
    /// <summary>The tab's context baseline from <c>claude /context</c>, measured in the background when missing or stale.</summary>
    public static readonly PluginMethod<ContextUsageParams, ClaudeContextUsage> ContextUsageGet = new("contextUsageGet");

    /// <summary>Names the asked workspace, so each new subscription to <see cref="ContextUsage"/> reads the baseline again: a run that
    /// ended before the subscription was live is not missed.</summary>
    public static readonly PluginMethod<StatusSnapshotParams, IReadOnlyList<ContextUsageChanged>> ContextUsageSnapshot = new("contextUsageSnapshot");

    public static readonly PluginChannel<ClaudeCodeStatusPush> Status = PluginChannel<ClaudeCodeStatusPush>.State("status", StatusSnapshot, "workspaceId");
    /// <summary>A lead terminal's teammates changed (one opened, got its name, started or closed).</summary>
    public static readonly PluginChannel<TeammateList> Teammates = PluginChannel<TeammateList>.State("teammates", TeammatesSnapshot, "workspaceId");
    /// <summary>Claude Code's own browser sign-in.</summary>
    public static readonly PluginMethod<AgentSignInParams, AgentSignIn> SignIn = AgentSignInContract.SignIn;
    /// <summary>A server's sign-in, reconnect or switch moved on.</summary>
    public static readonly PluginChannel<ClaudeMcpStates> McpStates = PluginChannel<ClaudeMcpStates>.State("mcpStates", McpStatesSnapshot, "workspaceId");
    public static readonly PluginChannel<IdeActionRequest> IdeAction = PluginChannel<IdeActionRequest>.Event("ideAction");
    public static readonly PluginChannel<ContextUsageChanged> ContextUsage = PluginChannel<ContextUsageChanged>.State("contextUsage", ContextUsageSnapshot, "workspaceId");
    /// <summary>Every write the host makes to Claude's configuration; each open pane reads its snapshot again.</summary>
    public static readonly PluginChannel<ConfigChanged> ConfigChange = PluginChannel<ConfigChanged>.Event("configChanged");
    public static readonly PluginChannel<AccountUsageChanged> AccountUsage = PluginChannel<AccountUsageChanged>.Event("accountUsage");
    /// <summary>A project's <c>.tereditor/instructions.toml</c> changed; open instruction views re-read their sections.</summary>
    public static readonly PluginChannel<InstructionSectionsChanged> InstructionsChanged = PluginChannel<InstructionSectionsChanged>.Event("instructionsChanged");

    public static readonly PluginContract Contract = PluginContract.Create<ClaudeCodeSettings>(Id, 11,
        [.. ChatContract.Methods, ChatContract.DebugLog, ChatContract.DebugClear, ConfigGet, Account, SystemPromptGet, Installed, InstructionsList, InstructionsSet, PluginUninstallPlan, PluginUninstall, PluginMovePlan, PluginMove,
            SkillMovePlan, SkillMove, EntryDeletePlan, EntryDelete, MarketplacePlan, MarketplaceRun, McpList, McpAct, McpStatesSnapshot, ContextUsageSnapshot, NestedRules, ReadFile, WriteFile, PlanEdit, ApplyEdit, PermissionModesGet, SessionMode, SelectionChanged, DocumentClosed,
            AtMention, ActionReply, StatusSnapshot, ContextUsageGet, TeammatesSnapshot, AgentTeamsGet, ChromeDefault, AgentToolsContract.Tools, .. AgentSkillsContract.Methods, AgentSignInContract.SignIn],
        [Status, Teammates, McpStates, IdeAction, ContextUsage, ConfigChange, AccountUsage, InstructionsChanged, ChatContract.Updates, AgentToolsContract.Changed, AgentSkillsContract.Progress], ClaudeCodeJson.Default, ChatContract.Json, AgentToolsContract.Json, AgentSkillsContract.Json, AgentSignInContract.Json);
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<ClaudeConfigScope>), typeof(PluginJson.EnumConverter<ClaudeWritableScope>), typeof(PluginJson.EnumConverter<ClaudeContextKind>), typeof(PluginJson.EnumConverter<ClaudeCapabilityKind>), typeof(PluginJson.EnumConverter<ClaudeMcpStatus>), typeof(PluginJson.EnumConverter<ClaudeMcpAction>), typeof(PluginJson.EnumConverter<ClaudePluginPartKind>), typeof(PluginJson.EnumConverter<ClaudeDenialKind>), typeof(PluginJson.EnumConverter<ClaudeEntryKind>), typeof(PluginJson.EnumConverter<ClaudeUsageSeverity>), typeof(PluginJson.EnumConverter<ClaudeProblemSeverity>), typeof(PluginJson.EnumConverter<ClaudeFileTemplate>), typeof(PluginJson.EnumConverter<ClaudeMcpTransport>), typeof(PluginJson.EnumConverter<ClaudeHookEvent>), typeof(PluginJson.EnumConverter<ClaudeDiffKind>), typeof(PluginJson.EnumConverter<IdeActionKind>), typeof(PluginJson.EnumConverter<ClaudeCodeStatus>), typeof(PluginJson.EnumConverter<AgentTodoStatus>), typeof(PluginJson.EnumConverter<ClaudeCodeMode>), typeof(PluginJson.EnumConverter<ClaudeAgentTeams>)])]
[JsonSerializable(typeof(TeammateList))]
[JsonSerializable(typeof(IReadOnlyList<TeammateList>))]
[JsonSerializable(typeof(AgentTeamsProbe))]
[JsonSerializable(typeof(ClaudeCodeSettings))]
[JsonSerializable(typeof(AccountParams))]
[JsonSerializable(typeof(ClaudeAccount))]
[JsonSerializable(typeof(ClaudeApplyRequest))]
[JsonSerializable(typeof(ClaudeEditPlan))]
[JsonSerializable(typeof(ClaudeEditRequest))]
[JsonSerializable(typeof(ContextUsageParams))]
[JsonSerializable(typeof(ClaudeContextUsage))]
[JsonSerializable(typeof(IdeActionReply))]
[JsonSerializable(typeof(Ack))]
[JsonSerializable(typeof(IdeAtMention))]
[JsonSerializable(typeof(IdeAtMentionResult))]
[JsonSerializable(typeof(IdeDocumentClosed))]
[JsonSerializable(typeof(IdeSelectionChanged))]
[JsonSerializable(typeof(InstructionSectionQuery))]
[JsonSerializable(typeof(InstructionSectionList))]
[JsonSerializable(typeof(InstructionSectionToggle))]
[JsonSerializable(typeof(MarketplacePlanParams))]
[JsonSerializable(typeof(CommandPlan))]
[JsonSerializable(typeof(MarketplaceRunParams))]
[JsonSerializable(typeof(CommandOutput))]
[JsonSerializable(typeof(NoParams))]
[JsonSerializable(typeof(PermissionModesResult))]
[JsonSerializable(typeof(ChromeDefaultResult))]
[JsonSerializable(typeof(SessionModeParams))]
[JsonSerializable(typeof(SessionModeResult))]
[JsonSerializable(typeof(SystemPromptFile))]
[JsonSerializable(typeof(AgentInstall))]
[JsonSerializable(typeof(PluginMoveParams))]
[JsonSerializable(typeof(SkillMoveParams))]
[JsonSerializable(typeof(SkillMoveInfo))]
[JsonSerializable(typeof(EntryDeleteParams))]
[JsonSerializable(typeof(EntryDeleteInfo))]
[JsonSerializable(typeof(PluginMovePlanParams))]
[JsonSerializable(typeof(CommandsPlan))]
[JsonSerializable(typeof(PluginUninstallParams))]
[JsonSerializable(typeof(PluginUninstallPlanParams))]
[JsonSerializable(typeof(ReadFileParams))]
[JsonSerializable(typeof(FileContent))]
[JsonSerializable(typeof(StatusSnapshotParams))]
[JsonSerializable(typeof(IReadOnlyList<ClaudeCodeStatusPush>))]
[JsonSerializable(typeof(ClaudeCodeStatusPush))]
[JsonSerializable(typeof(WorkspaceParams))]
[JsonSerializable(typeof(ClaudeConfigSnapshot))]
[JsonSerializable(typeof(McpListResult))]
[JsonSerializable(typeof(ClaudeMcpActionParams))]
[JsonSerializable(typeof(ClaudeMcpActionResult))]
[JsonSerializable(typeof(ClaudeMcpStates))]
[JsonSerializable(typeof(IReadOnlyList<ClaudeMcpStates>))]
[JsonSerializable(typeof(ClaudeNestedRules))]
[JsonSerializable(typeof(WriteFileParams))]
[JsonSerializable(typeof(FileWriteResult))]
[JsonSerializable(typeof(IdeActionRequest))]
[JsonSerializable(typeof(ContextUsageChanged))]
[JsonSerializable(typeof(IReadOnlyList<ContextUsageChanged>))]
[JsonSerializable(typeof(ConfigChanged))]
[JsonSerializable(typeof(AccountUsageChanged))]
[JsonSerializable(typeof(InstructionSectionsChanged))]
internal sealed partial class ClaudeCodeJson : JsonSerializerContext;