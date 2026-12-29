using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp;

public sealed record AcpSettings
{
    /// <summary>The agent a new chat starts, by entry id; blank asks the user.</summary>
    [JsonPropertyName("defaultAgent")]
    public string DefaultAgent { get; set; } = "";
    /// <summary>The chips under the input that each agent's chats hide, by agent entry id (the chat view's chip keys); an agent missing here hides the view's defaults.</summary>
    [JsonPropertyName("chatHiddenChips")]
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ChatHiddenChips { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

/// <summary>An agent the user can chat with: how to start it. Registry installs fill <see cref="Version"/> and <see cref="Source"/>; custom agents leave them blank.</summary>
public sealed record AcpAgentEntry(string Id, string Name, string Command)
{
    public IReadOnlyList<string> Args { get; set; } = [];
    public IReadOnlyDictionary<string, string> Env { get; set; } = new Dictionary<string, string>();
    /// <summary>The directory the agent runs in; blank is the workspace.</summary>
    public string Cwd { get; set; } = "";
    /// <summary>"custom" or "registry"; "terminal" marks the entry made for a child's terminal sessions (<see cref="AcpChildTerminal"/>), which is never stored and starts no chat.</summary>
    public string Origin { get; set; } = "custom";
    public string? Version { get; init; }
    public string? Description { get; init; }
    /// <summary>Whether the agent is offered by the launcher. A turned-off agent stays configured.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>The program to run instead of <see cref="Command"/> (a registry install keeps its own); blank uses <see cref="Command"/>.</summary>
    public string CommandOverride { get; set; } = "";
    /// <summary>For a registry agent: true runs the registry's <see cref="Args"/>, false runs <see cref="ArgsOverride"/>. A custom agent's own <see cref="Args"/> are always used.</summary>
    public bool UseDefaultArgs { get; set; } = true;
    public IReadOnlyList<string> ArgsOverride { get; set; } = [];
    /// <summary>What the registry said about the agent when it was installed.</summary>
    public string? Website { get; init; }
    public string? Repository { get; init; }
    public string? License { get; init; }
    /// <summary>Where the code comes from: the package spec or the archive url.</summary>
    public string? Source { get; init; }
    /// <summary>What was checked when it was installed (see <see cref="AcpInstallPlan.Verification"/>); null for an install made before this was recorded.</summary>
    public string? Verification { get; init; }
    /// <summary>The mode a new chat with this agent switches to once the agent lists its modes; blank keeps the agent's own.</summary>
    public string DefaultMode { get; set; } = "";
    /// <summary>The modes the agent listed the last time a chat started. The host fills it; the settings page offers these for <see cref="DefaultMode"/>. An id can be a URL (GitHub Copilot CLI).</summary>
    public IReadOnlyList<AcpKnownMode> KnownModes { get; set; } = [];
    /// <summary>What tereditor can give the agent, from its last start: "both", "tools" (MCP only), "instructions" (system prompt only) or "none"; blank before its first chat. The host fills it.</summary>
    public string TereditorSupport { get; set; } = "";
    /// <summary>What the agent can do for earlier conversations, from its last start: "list" (it lists its sessions and opens one), "own" (it opens one but cannot list) or "none"; blank before its first start, when no resume control is shown. The host fills it.</summary>
    public string Resume { get; set; } = "";
    /// <summary>The MCP server forms the agent took at its last start: "stdio" always, then "http" and "sse" when it declared them; empty before its first start. The host fills it.</summary>
    public IReadOnlyList<string> McpTransports { get; set; } = [];
    /// <summary>The <c>agentInfo.name</c> the agent gave at its last start (not its title); a child plugin may match on it. The host fills it.</summary>
    public string AgentName { get; set; } = "";

    /// <summary>The program that starts: the override when there is one.</summary>
    public string LaunchCommand() => CommandOverride.Length > 0 ? CommandOverride : Command;

    /// <summary>The arguments that start it: a registry agent's override unless it uses the defaults.</summary>
    public IReadOnlyList<string> LaunchArgs() => Origin == "registry" && !UseDefaultArgs ? ArgsOverride : Args;
}

public sealed record AcpKnownMode(string Id, string Name);

public sealed record AcpNoParams;

public sealed record AcpAgentList(IReadOnlyList<AcpAgentEntry> Agents)
{
    /// <summary>What is wrong with an agent, by id: its program is missing, or its last start failed. Absent when nothing is known to be wrong.</summary>
    public IReadOnlyDictionary<string, string> Problems { get; set; } = new Dictionary<string, string>();
    /// <summary>The child plugin serving an agent, by agent id: its label. An agent without one is absent; the pane asks only for agents listed here.</summary>
    public IReadOnlyDictionary<string, string> Children { get; set; } = new Dictionary<string, string>();
    /// <summary>The id of the child plugin serving an agent, by agent id.</summary>
    public IReadOnlyDictionary<string, string> ChildPlugins { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// What the Agent pane shows for a terminal that runs a child's agent, by the kind of its agent record: a configured agent, or an entry with
    /// <see cref="AcpAgentEntry.Origin"/> "terminal" when none is set up.
    /// </summary>
    public IReadOnlyDictionary<string, AcpAgentEntry> Terminals { get; init; } = new Dictionary<string, AcpAgentEntry>();
    /// <summary>The ids of the agents whose chats can skip permission questions (<see cref="AcpChildProfile.SkipsPermissions"/>).</summary>
    public IReadOnlyList<string> Bypass { get; init; } = [];
    /// <summary>Every active child plugin and the registry agent ids it serves, so Settings › ACP and each child's own page know which agents belong to a child even before install.</summary>
    public IReadOnlyList<AcpChildRegistration> ChildRegistrations { get; init; } = [];
}

/// <summary>Asks whether an agent's program is there, before a chat of it opens.</summary>
public sealed record AcpStartCheckParams(string AgentId);

/// <summary>Why a chat of <paramref name="Name"/> cannot start, or a null <paramref name="Reason"/> when it may.</summary>
/// <param name="Name">The agent's name.</param>
/// <param name="Reason">The program is neither downloaded nor on PATH; one plain sentence.</param>
/// <param name="PluginId">The child plugin whose settings page gets the program; null for ACP's own page.</param>
public sealed record AcpStartCheck(string Name, string? Reason, string? PluginId);

/// <summary>Chooses which agent a chat talks to; sent before the chat is opened.</summary>
public sealed record AcpChooseParams(string WorkspaceId, string ChatId, string AgentId);

/// <summary>Asks for the registry agents' icons. <paramref name="CacheOnly"/> reads only what is already on disk (for a menu that must open at once).</summary>
public sealed record AcpIconParams(bool Refresh, bool CacheOnly);

/// <summary>The icons that can be shown, by registry agent id: SVG text that passed the host's checks. An agent without an entry keeps the generic glyph.</summary>
public sealed record AcpIconSet(IReadOnlyDictionary<string, string> Svgs);

/// <summary>Asks which agent each chat of a workspace talks to, so a restored tab can show that agent's logo.</summary>
public sealed record AcpChatAgentsParams(string WorkspaceId);

/// <summary>The agent entry id of each chat of the workspace that has chosen one, by chat id.</summary>
public sealed record AcpChatAgents(IReadOnlyDictionary<string, string> Agents);

/// <summary>
/// An MCP server the user added for ACP agents, passed in <c>mcpServers</c> of every <c>session/new</c> and <c>session/load</c>. It is kept in
/// the plugin's state under the user's tereditor directory, never in a project; its environment and header values are secrets and are never logged.
/// </summary>
/// <param name="Name">The server's name, unique among the user's ACP servers; never <c>tereditor</c>.</param>
public sealed record AcpMcpServer(string Name)
{
    /// <summary>"stdio", "http" or "sse". HTTP and SSE reach only an agent that declared them in <c>mcpCapabilities</c>.</summary>
    public string Transport { get; init; } = "stdio";
    public string Command { get; init; } = "";
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public string Url { get; init; } = "";
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    /// <summary>A disabled server stays configured and is not passed.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>The agent entry id it is for; blank is every ACP agent.</summary>
    public string AgentId { get; init; } = "";

    /// <summary>Whether a session of <paramref name="agentId"/> gets this server (when enabled and the agent takes its form).</summary>
    public bool Reaches(string agentId) => AgentId.Length == 0 || AgentId == agentId;
}

/// <summary>
/// Every MCP server the user added for ACP agents, in the order added. <paramref name="Transports"/> is the asked agent's recorded
/// <see cref="AcpAgentEntry.McpTransports"/> (null when the request named no known agent), so a chat that started after the pane read its
/// agents still marks the servers it did not take.
/// </summary>
public sealed record AcpMcpServerList(IReadOnlyList<AcpMcpServer> Servers, IReadOnlyList<string>? Transports = null)
{
    /// <summary>The sign-in of each remote server something is known of, by server name. It says where the sign-in stands and never holds a token.</summary>
    public IReadOnlyDictionary<string, AcpMcpSignIn> SignIns { get; init; } = new Dictionary<string, AcpMcpSignIn>();
}

/// <summary>Where a server's sign-in stands: <c>needed</c> (the server asked for one), <c>waiting</c> (the browser is open) or <c>signed-in</c>. The message says what went wrong last.</summary>
public sealed record AcpMcpSignIn(string State, string Message = "")
{
    public const string Needed = "needed", Waiting = "waiting", SignedIn = "signed-in";
}

/// <summary>Names the server to sign in to or out of; the host uses the address it keeps.</summary>
public sealed record AcpMcpSignInParams(string Name);

/// <summary>The address to open in the user's browser; empty when the server asks for no sign-in.</summary>
public sealed record AcpMcpSignInStart(string Url);

/// <summary>Asks for the user's servers, and for what <paramref name="AgentId"/> last took (blank: no agent).</summary>
public sealed record AcpMcpListParams(string AgentId = "");

/// <summary>Adds a server, or replaces the one named <paramref name="Previous"/> (an edit, which may rename it).</summary>
public sealed record AcpMcpSaveParams(AcpMcpServer Server, string Previous = "");

/// <summary>Removes the server with this name.</summary>
public sealed record AcpMcpRemoveParams(string Name);

/// <summary>Asks for the icon of one registry agent whose chat just started; the host fetches it when the disk has none.</summary>
public sealed record AcpAgentIconParams(string AgentId);

/// <summary>Asks the editor for the unsaved text of a workspace file, so an agent's read sees what the user sees. Pushed to the client that opened the chat.</summary>
public sealed record AcpBufferRequest(string Id, string WorkspaceId, string Path);

/// <summary>The answer: the buffer text, or nothing when the file has no unsaved changes in an editor.</summary>
public sealed record AcpBufferReply(string Id, string? Text);

public static class AcpContract
{
    public const int WireVersion = 13;

    public const string DocumentScheme = "acp-chat";

    public static readonly PluginMethod<AcpNoParams, AcpAgentList> Agents = new("agents");
    public static readonly PluginMethod<AcpAgentEntry, AcpAgentList> AddAgent = new("addAgent");
    public static readonly PluginMethod<AcpChooseParams, Ack> Choose = new("chooseAgent");
    public static readonly PluginMethod<AcpRegistryParams, AcpRegistryView> Registry = new("registry");
    /// <summary>What installing would download and run: shown to the user before <see cref="Install"/>.</summary>
    public static readonly PluginMethod<AcpInstallPlanParams, AcpInstallPlan> InstallPlan = new("installPlan");
    public static readonly PluginMethod<AcpInstallRequest, AcpAgentList> Install = new("install");
    public static readonly PluginMethod<AcpChooseParams, AcpAgentList> RemoveAgent = new("removeAgent");
    /// <summary>The registry agents' icons, fetched by the host from the registry's own origin and checked there.</summary>
    public static readonly PluginMethod<AcpIconParams, AcpIconSet> Icons = new("icons");
    /// <summary>The icon of one registry agent: from disk, or fetched once per run when a chat of it started. Empty for a custom agent or on failure.</summary>
    public static readonly PluginMethod<AcpAgentIconParams, AcpIconSet> AgentIcon = new("agentIcon");
    /// <summary>The MCP servers the user added for ACP agents, with their values: the Capabilities tab's list and edit form.</summary>
    public static readonly PluginMethod<AcpMcpListParams, AcpMcpServerList> McpServers = new("mcpServers");
    /// <summary>Adds or replaces one server; a new chat or a reopened one gets it, a running one keeps what it started with.</summary>
    public static readonly PluginMethod<AcpMcpSaveParams, AcpMcpServerList> SaveMcpServer = new("saveMcpServer");
    public static readonly PluginMethod<AcpMcpRemoveParams, AcpMcpServerList> RemoveMcpServer = new("removeMcpServer");
    /// <summary>
    /// Starts the OAuth sign-in of a remote server and answers the page the client opens in the browser on this computer. The host waits for the
    /// browser itself; <see cref="McpSignInsChanged"/> and the list say how it ends.
    /// </summary>
    public static readonly PluginMethod<AcpMcpSignInParams, AcpMcpSignInStart> StartMcpSignIn = new("startMcpSignIn");
    public static readonly PluginMethod<AcpMcpSignInParams, AcpMcpServerList> CancelMcpSignIn = new("cancelMcpSignIn");
    /// <summary>Deletes the server's stored tokens.</summary>
    public static readonly PluginMethod<AcpMcpSignInParams, AcpMcpServerList> SignOutMcp = new("signOutMcp");
    /// <summary>The sign-in of some server changed: a shown list is read again.</summary>
    public static readonly PluginChannel<AcpNoParams> McpSignInsChanged = PluginChannel<AcpNoParams>.Event("mcpSignInsChanged");
    /// <summary>Which agent each chat of a workspace talks to.</summary>
    public static readonly PluginMethod<AcpChatAgentsParams, AcpChatAgents> ChatAgents = new("chatAgents");
    /// <summary>Looks for an agent's program without starting it (<see cref="AcpStartCheck"/>).</summary>
    public static readonly PluginMethod<AcpStartCheckParams, AcpStartCheck> StartCheck = new("startCheck");
    /// <summary>Where an agent's sign-in comes from: names and accounts the host detected, never a secret.</summary>
    public static readonly PluginMethod<AcpSignInParams, AcpSignInInfo> SignIn = new("signIn");
    /// <summary>Runs the agent's own protocol sign-in (<c>authenticate</c>) for one method it offered. The user finishes it in the agent's own tool; no secret passes here.</summary>
    public static readonly PluginMethod<AcpAuthenticateParams, Ack> Authenticate = new("authenticate");
    /// <summary>Signs a waiting chat in on its own connection, or starts its agent again; it answers at once and the chat reports the rest.</summary>
    public static readonly PluginMethod<AcpChatSignInParams, Ack> ChatSignIn = new("chatSignIn");
    /// <summary>Watches a terminal tab that runs an agent's sign-in, so the agent's waiting chats continue when it ends.</summary>
    public static readonly PluginMethod<AcpWatchSignInParams, Ack> WatchSignIn = new("watchSignIn");
    /// <summary>The editor's answer to a <see cref="Buffer"/> request.</summary>
    public static readonly PluginMethod<AcpBufferReply, Ack> BufferReply = new("bufferReply");
    /// <summary>A child plugin's profile for the agents it serves; called by the child's host half when it activates.</summary>
    public static readonly PluginMethod<AcpChildProfile, Ack> ChildRegister = new("childRegister");
    /// <summary>Removes a child plugin's profile; called by the child when it stops.</summary>
    public static readonly PluginMethod<AcpChildWithdraw, Ack> ChildWithdraw = new("childWithdraw");
    /// <summary>A child's answer to a <see cref="ChildAsk"/>.</summary>
    public static readonly PluginMethod<AcpChildAnswer, Ack> ChildAnswer = new("childAnswer");
    /// <summary>What an agent's child says about it in a workspace: the pane's read. It asks the child and waits a few seconds.</summary>
    public static readonly PluginMethod<AcpChildParams, AcpChildInfo> Child = new("child");
    /// <summary>Creates a file the agent's child offered and answers its path.</summary>
    public static readonly PluginMethod<AcpChildCreateParams, AcpChildInfo> ChildCreate = new("childCreate");
    /// <summary>
    /// The usage an Account tab shows: starts a read of the agent's program when one is due (never two at once), has the child read the output and
    /// answers the last reading. Only a pane that shows the usage calls it.
    /// </summary>
    public static readonly PluginMethod<AcpChildUsageParams, AcpChildUsageInfo> ChildUsage = new("childUsage");
    /// <summary>ACP asks a child about an agent's files; only the child it names answers.</summary>
    public static readonly PluginChannel<AcpChildAsk> ChildAsk = PluginChannel<AcpChildAsk>.Event("childAsk");
    /// <summary>A child plugin came or went: the agent list's <see cref="AcpAgentList.Children"/> changed.</summary>
    public static readonly PluginChannel<AcpNoParams> ChildrenChanged = PluginChannel<AcpNoParams>.Event("childrenChanged");
    /// <summary>The host asks the editor for the unsaved text of a file (workspace-relative path).</summary>
    public static readonly PluginChannel<AcpBufferRequest> Buffer = PluginChannel<AcpBufferRequest>.Event("buffer");

    /// <summary>The chat contract is shared with the other chat plugins: ACP serves its methods and its updates channel.</summary>
    public static readonly PluginContract Contract = PluginContract.Create<AcpSettings>(AcpManifest.Id, WireVersion,
        [.. ChatContract.Methods, ChatContract.SetOption, ChatContract.ActivitySnapshot, Agents, AddAgent, Choose, Registry, InstallPlan, Install, RemoveAgent, Icons, AgentIcon, ChatAgents, StartCheck, AgentToolsContract.Tools, .. AgentSkillsContract.Methods, McpServers, SaveMcpServer, RemoveMcpServer, StartMcpSignIn, CancelMcpSignIn, SignOutMcp, SignIn, Authenticate, ChatSignIn, WatchSignIn, BufferReply, ChildRegister, ChildWithdraw, ChildAnswer, Child, ChildCreate, ChildUsage], [ChatContract.Updates, ChatContract.Activity, Buffer, ChildAsk, ChildrenChanged, McpSignInsChanged, AgentToolsContract.Changed, AgentSkillsContract.Progress],
        AcpJson.Default, ChatContract.Json, AgentToolsContract.Json, AgentSkillsContract.Json);
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<AcpUsageAsk>), typeof(PluginJson.EnumConverter<AcpSignInState>)])]
[JsonSerializable(typeof(AcpSettings))]
[JsonSerializable(typeof(AcpNoParams))]
[JsonSerializable(typeof(AcpAgentList))]
[JsonSerializable(typeof(AcpAgentEntry))]
[JsonSerializable(typeof(AcpChooseParams))]
[JsonSerializable(typeof(Ack))]
[JsonSerializable(typeof(AcpRegistryParams))]
[JsonSerializable(typeof(AcpRegistryView))]
[JsonSerializable(typeof(AcpInstallPlanParams))]
[JsonSerializable(typeof(AcpInstallPlan))]
[JsonSerializable(typeof(AcpInstallRequest))]
[JsonSerializable(typeof(AcpIconParams))]
[JsonSerializable(typeof(AcpIconSet))]
[JsonSerializable(typeof(AcpAgentIconParams))]
[JsonSerializable(typeof(AcpChatAgentsParams))]
[JsonSerializable(typeof(AcpChatAgents))]
[JsonSerializable(typeof(AcpMcpServerList))]
[JsonSerializable(typeof(AcpMcpSaveParams))]
[JsonSerializable(typeof(AcpMcpListParams))]
[JsonSerializable(typeof(AcpMcpRemoveParams))]
[JsonSerializable(typeof(AcpMcpSignInParams))]
[JsonSerializable(typeof(AcpMcpSignInStart))]
[JsonSerializable(typeof(AcpStartCheckParams))]
[JsonSerializable(typeof(AcpStartCheck))]
[JsonSerializable(typeof(AcpSignInParams))]
[JsonSerializable(typeof(AcpSignInInfo))]
[JsonSerializable(typeof(AcpAuthenticateParams))]
[JsonSerializable(typeof(AcpChatSignInParams))]
[JsonSerializable(typeof(AcpWatchSignInParams))]
[JsonSerializable(typeof(AcpBufferRequest))]
[JsonSerializable(typeof(AcpBufferReply))]
[JsonSerializable(typeof(AcpChildProfile))]
[JsonSerializable(typeof(AcpChildRegistration))]
[JsonSerializable(typeof(AcpChildWithdraw))]
[JsonSerializable(typeof(AcpChildAsk))]
[JsonSerializable(typeof(AcpChildAnswer))]
[JsonSerializable(typeof(AcpChildParams))]
[JsonSerializable(typeof(AcpChildInfo))]
[JsonSerializable(typeof(AcpChildCreateParams))]
[JsonSerializable(typeof(AcpChildUsageOutput))]
[JsonSerializable(typeof(AcpChildUsage))]
[JsonSerializable(typeof(AcpChildUsageParams))]
[JsonSerializable(typeof(AcpChildUsageInfo))]
internal sealed partial class AcpJson : JsonSerializerContext;