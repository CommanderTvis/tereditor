using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>What the host remembers of a chat: which agent it talks to and the ACP session to resume.</summary>
internal sealed record AcpChatRecord(string WorkspaceId, string ChatId)
{
    public string? AgentId { get; init; }
    public string? SessionId { get; init; }
    /// <summary>The name the user gave the chat; null when the agent names it.</summary>
    public string? Title { get; init; }
    /// <summary>Whether the chat runs without permission questions; false for one that did and no longer does; null for one the user never picked it for.</summary>
    public bool? Bypass { get; init; }
}

/// <summary>The registry of ACP chats and the handler of every <see cref="ChatContract"/> method.</summary>
internal sealed partial class AcpChatHost(IPluginHostContext context, Func<AcpAgentEntry, string, Task<IAcpTransport>>? connect = null)
{
    private const string RecordsState = "chats";
    private const string AgentsState = "agents";
    // The user's MCP servers for ACP agents: plugin state under ~/.tereditor, never a project file. Values are secrets: never logged.
    private const string McpState = "mcp-servers";

    private readonly ConcurrentDictionary<(string, string), AcpChatSession> sessions = new();
    private readonly ChatActivityBoard activity = new();
    private readonly Lock recordsGate = new();
    private readonly ChatTurns turns = new();
    private readonly AcpBuffers buffers = new(context);

    /// <summary>Where the registry copy and installed binaries live; ~/.tereditor/acp unless a check says otherwise.</summary>
    public string DataDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor", "acp");
    public AcpFetch Fetch { get; init; } = AcpRegistryCache.HttpFetch;
    public Func<string, CancellationToken, Task<byte[]>> Download { get; init; } = AcpInstaller.HttpDownload;

    private AcpRegistryCache Cache => new(Path.Combine(DataDirectory, "registry"), Fetch);

    public AcpFetch FetchIcon { get; init; } = AcpIconCache.HttpFetch;

    /// <summary>Posts one JSON-RPC body to the host's MCP address and returns the reply text; a check replaces it with the real server's handler.</summary>
    public Func<string, string, CancellationToken, Task<string>> PostMcp { get; init; } = AgentToolsReader.HttpPost;

    private AcpAgentIcons? agentIcons;

    private AcpAgentIcons AgentIcons => agentIcons ??= new(Path.Combine(DataDirectory, "registry", "icons"), FetchIcon, Cache.CachedAsync, message => context.Log.Debug(message));

    /// <summary>How sign-in detection reads the launch environment (names only), where it looks for credential files and which agents it knows; a check sets all three.</summary>
    public Func<string, string?> EnvironmentVariable { get; init; } = System.Environment.GetEnvironmentVariable;
    public string Home { get; init; } = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
    public IReadOnlyDictionary<string, AcpCredentialFacts>? SignInTable { get; init; }

    private AcpSignIn? detector;
    private readonly ConcurrentDictionary<string, AcpAnswer> answers = new();

    private AcpSignIn Detector => detector ??= new AcpSignIn(EnvironmentVariable, Home, SignInTable);

    /// <summary>Where an agent's sign-in can come from: detection on this machine plus what the agent itself said when it last started. The agent is not started for this.</summary>
    public async Task<AcpSignInInfo> SignInAsync(string agentId, CancellationToken cancellationToken)
    {
        var entry = ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) ?? throw new InvalidOperationException("No such agent: " + agentId);
        return await Detector.ResolveAsync(entry, answers.GetValueOrDefault(agentId), failures.ContainsKey(agentId), cancellationToken) with { Plan = PlanOf(entry) };
    }

    /// <summary>Runs the agent's own protocol sign-in for one method it offered (see <see cref="AcpAuthenticate"/>), on a start of the agent made for that alone.</summary>
    public async Task AuthenticateAsync(string agentId, string methodId, CancellationToken cancellationToken)
    {
        var entry = ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) ?? throw new InvalidOperationException("No such agent: " + agentId);
        var cwd = entry.Cwd.Length > 0 ? entry.Cwd : Home;
        await using var owner = await (connect is null ? LaunchAsync(entry, cwd) : connect(entry, cwd));
        await AcpAuthenticate.RunAsync(owner, methodId, cancellationToken);
    }

    /// <summary>The icons of the registry's agents. The urls come from the registry copy here, never from the UI.</summary>
    public async Task<AcpIconSet> IconsAsync(AcpIconParams p, CancellationToken cancellationToken)
    {
        var root = p.CacheOnly ? await Cache.CachedAsync(cancellationToken) : (await Cache.LoadAsync(false, cancellationToken)).Root;
        if (root is null) return new(new Dictionary<string, string>());
        var wanted = AcpRegistry.View(root, "cache", null, null, AcpRegistry.Platform()).Agents.Where(agent => agent.Icon is not null).Select(agent => (agent.Id, agent.Icon!));
        return new(await new AcpIconCache(Path.Combine(DataDirectory, "registry", "icons"), FetchIcon).LoadAsync(wanted, p.Refresh, p.CacheOnly, cancellationToken));
    }

    public async Task<AcpInstallPlan> PlanAsync(AcpInstallPlanParams p, CancellationToken cancellationToken)
    {
        var (root, _) = await Cache.LoadAsync(false, cancellationToken);
        return AcpRegistry.Plan(root, p.AgentId, p.Kind, AcpRegistry.Platform()) ?? throw new InvalidOperationException("The registry has no such agent for this machine.");
    }

    public async Task<AcpAgentList> InstallAsync(AcpInstallRequest request, CancellationToken cancellationToken)
    {
        var (root, _) = await Cache.LoadAsync(false, cancellationToken);
        var entry = await new AcpInstaller(Path.Combine(DataDirectory, "agents"), Download).InstallAsync(root, request, AcpRegistry.Platform(), cancellationToken);
        // An update or reinstall keeps what the user set on the agent.
        if (ListAgents().Agents.FirstOrDefault(existing => existing.Id == entry.Id) is { } before)
            entry = entry with { Enabled = before.Enabled, CommandOverride = before.CommandOverride, UseDefaultArgs = before.UseDefaultArgs, ArgsOverride = before.ArgsOverride, Cwd = before.Cwd, DefaultMode = before.DefaultMode, KnownModes = before.KnownModes, TereditorSupport = before.TereditorSupport, Resume = before.Resume, McpTransports = before.McpTransports, AgentName = before.AgentName, Env = new Dictionary<string, string>(entry.Env).Concat(before.Env).GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Last().Value) };
        failures.TryRemove(entry.Id, out _);
        return AddAgent(entry);
    }

    private async Task<IAcpTransport> LaunchAsync(AcpAgentEntry entry, string cwd, CancellationToken cancellationToken = default)
    {
        var directory = entry.Cwd.Length > 0 ? entry.Cwd : cwd;
        var env = entry.Env;
        var command = entry.LaunchCommand();
        var args = entry.LaunchArgs();
        RuntimeResolution? runtime = null;
        // A registry npx agent runs with Bun and a uvx agent with uv, so no Node or npx is needed. The host finds them: the user's own path, one on PATH, or its own download
        // (Runtimes for tooling). A command the user chose runs as it is.
        if (entry.CommandOverride.Length == 0 && entry.Origin == "registry" && command is "npx" or "uvx")
        {
            runtime = await context.ResolveRuntimeAsync(command == "npx" ? RuntimeKind.Bun : RuntimeKind.Uv, directory, cancellationToken);
            if (runtime.Available)
            {
                (command, args) = command == "npx" ? AcpEntryText.Bun(runtime.Command, args) : (runtime.Command, ["tool", "run", .. args]);
                env = new Dictionary<string, string>(runtime.Env).Concat(env).GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Last().Value);
            }
            // npx from the user's own Node still starts the agent; uvx has no other way to run.
            else if (command == "uvx" || !OnPath("npx"))
                throw runtime.OfferEnable ? new AcpRuntimeOffException(command == "npx" ? "bun" : "uv", command == "npx" ? "Bun" : "uv", runtime.Message) : new InvalidOperationException(runtime.Message);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var transport = await ProcessAcpTransport.StartAsync(new AcpLaunch(command, args, env, directory));
        if (runtime is { Available: true }) context.TrackRuntimeProcess(runtime, transport.ProcessId);
        return transport;
    }

    private static bool OnPath(string program) => ExecutableSearch.Find(program) is not null;

    /// <summary>What the plugin downloaded: installed agent programs, the registry copy with its icons and Bun's cache. The agent list and the user's sign-ins are not here.</summary>
    internal IEnumerable<string> Downloads => [Path.Combine(DataDirectory, "agents"), Path.Combine(DataDirectory, "registry"), Path.Combine(DataDirectory, "bun")];

    private static string RecordKey(string workspaceId, string chatId) => workspaceId + "\0" + chatId;

    /// <summary>The agent each chat of the workspace chose, by chat id.</summary>
    internal AcpChatAgents ChatAgents(string workspaceId) => new(context.ReadState<Dictionary<string, AcpChatRecord>>(RecordsState, []).Values
        .Where(record => record.WorkspaceId == workspaceId && !string.IsNullOrEmpty(record.AgentId)).ToDictionary(record => record.ChatId, record => record.AgentId!));

    private AcpChatRecord? LoadRecord(string workspaceId, string chatId) =>
        context.ReadState<Dictionary<string, AcpChatRecord>>(RecordsState, []).GetValueOrDefault(RecordKey(workspaceId, chatId));

    private void SaveRecord(string workspaceId, string chatId, Func<AcpChatRecord, AcpChatRecord> edit)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<Dictionary<string, AcpChatRecord>>(RecordsState, []);
            var key = RecordKey(workspaceId, chatId);
            all[key] = edit(all.GetValueOrDefault(key) ?? new AcpChatRecord(workspaceId, chatId));
            context.WriteState(RecordsState, all);
        }
    }

    private readonly ConcurrentDictionary<string, string> failures = new();

    public AcpAgentList ListAgents() => new(context.ReadState<List<AcpAgentEntry>>(AgentsState, []));

    /// <summary>The list with what is known to be wrong: a program that is not there, or a start that failed last time.</summary>
    public AcpAgentList WithProblems(AcpAgentList list)
    {
        var problems = new Dictionary<string, string>();
        foreach (var agent in list.Agents.Where(agent => agent.Enabled))
        {
            var program = agent.LaunchCommand();
            if (Path.IsPathRooted(program) && !File.Exists(program)) problems[agent.Id] = "The program is missing: " + program;
            else if (failures.TryGetValue(agent.Id, out var failure)) problems[agent.Id] = "The last start failed: " + failure;
        }
        return WithChildren(list) with { Problems = problems };
    }

    /// <summary>
    /// Whether the agent's program is there, so a chat of it may open. Only a certain miss says no: a registry <c>npx</c> or <c>uvx</c> agent is
    /// <see cref="LaunchAsync"/>'s to resolve (it offers to turn a runtime on), and a relative path or the entry's own <c>PATH</c> is left to the start.
    /// </summary>
    public async Task<AcpStartCheck> StartCheckAsync(string agentId, CancellationToken cancellationToken)
    {
        if (ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) is not { } entry) return new(agentId, null, null);
        if (Children.Of(entry) is { Missing.Length: > 0 } child && child.AgentIds.Contains(entry.Id)) return new(entry.Name, child.Missing, child.PluginId);
        var program = entry.LaunchCommand();
        if (Path.IsPathRooted(program)) return new(entry.Name, await Task.Run(() => File.Exists(program), cancellationToken) ? null : "The program is missing: " + program, null);
        var undecided = entry.Origin == "registry" && entry.CommandOverride.Length == 0 && program is "npx" or "uvx"
            || program.Contains('/') || program.Contains('\\') || entry.Env.Keys.Any(name => name.Equals("PATH", StringComparison.OrdinalIgnoreCase));
        var found = undecided || await Task.Run(() => ExecutableSearch.FindAsync(program, cancellationToken), cancellationToken) is not null;
        return new(entry.Name, found ? null : program + " was not found on PATH.", null);
    }

    public AcpAgentList AddAgent(AcpAgentEntry entry)
    {
        if (entry.Id.Length == 0 || entry.Command.Trim().Length == 0) throw new ArgumentException("An agent needs an id and a command.");
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            // The modes are the host's own record, so an edit made from an older copy of the entry cannot wipe them.
            if (all.FirstOrDefault(existing => existing.Id == entry.Id) is { } before) (entry.KnownModes, entry.TereditorSupport, entry.Resume, entry.McpTransports, entry.AgentName) = (before.KnownModes, before.TereditorSupport, before.Resume, before.McpTransports, before.AgentName);
            all.RemoveAll(existing => existing.Id == entry.Id);
            all.Add(entry);
            context.WriteState(AgentsState, all);
            return new(all);
        }
    }

    /// <summary>Keeps the modes the agent listed so the settings page can offer them as its default.</summary>
    private void RememberModes(string id, IReadOnlyList<ChatMode> modes)
    {
        var known = modes.Select(mode => new AcpKnownMode(mode.Key, mode.Label)).ToList();
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            if (all.FirstOrDefault(existing => existing.Id == id) is not { } entry || entry.KnownModes.SequenceEqual(known)) return;
            entry.KnownModes = known;
            context.WriteState(AgentsState, all);
        }
    }

    /// <summary>Keeps what the agent can take from tereditor so the settings page can say so.</summary>
    private void RememberSupport(string id, string support)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            if (all.FirstOrDefault(existing => existing.Id == id) is not { } entry || entry.TereditorSupport == support) return;
            entry.TereditorSupport = support;
            context.WriteState(AgentsState, all);
        }
    }

    /// <summary>Keeps the MCP server forms the agent takes, so its Capabilities tab can say which of the user's servers it will not get.</summary>
    private void RememberTransports(string id, IReadOnlyList<string> transports)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            if (all.FirstOrDefault(existing => existing.Id == id) is not { } entry || entry.McpTransports.SequenceEqual(transports)) return;
            entry.McpTransports = transports;
            context.WriteState(AgentsState, all);
        }
    }

    public AcpMcpServerList ListMcpServers() => new(context.ReadState<List<AcpMcpServer>>(McpState, []));

    /// <summary>Adds a server, or replaces the one named <see cref="AcpMcpSaveParams.Previous"/> in place; refused with the form's own sentence when it is not valid.</summary>
    public AcpMcpServerList SaveMcpServer(AcpMcpSaveParams p)
    {
        var server = p.Server with { Name = p.Server.Name.Trim(), Command = p.Server.Command.Trim(), Url = p.Server.Url.Trim() };
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpMcpServer>>(McpState, []);
            if (AcpMcpRules.Problem(server, p.Previous, all) is { } problem) throw new ArgumentException(problem);
            if (server.AgentId.Length > 0 && ListAgents().Agents.All(agent => agent.Id != server.AgentId)) throw new ArgumentException("No such agent: " + server.AgentId);
            var at = p.Previous.Length > 0 ? all.FindIndex(existing => string.Equals(existing.Name, p.Previous, StringComparison.OrdinalIgnoreCase)) : -1;
            if (at >= 0) all[at] = server;
            else all.Add(server);
            context.WriteState(McpState, all);
            return new(all);
        }
    }

    public AcpMcpServerList RemoveMcpServer(string name)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpMcpServer>>(McpState, []);
            all.RemoveAll(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase));
            context.WriteState(McpState, all);
            return new(all);
        }
    }

    /// <summary>The state directory whose secret storage holds the MCP servers' tokens; a check sets its own.</summary>
    public string StateRoot { get; init; } = McpTokenStore.DefaultRoot();

    /// <summary>How long the user has in the browser; a check shortens it.</summary>
    public TimeSpan McpBrowserLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The time the tokens' life is measured by; a check moves it.</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    // Made by Register. The tokens are in the secret storage only, never in the plugin's state beside the servers.
    private McpSignIns signIns = null!;

    /// <summary>The list with where each remote server's sign-in stands.</summary>
    private AcpMcpServerList WithSignIns(AcpMcpServerList list) => list with
    {
        SignIns = list.Servers.Where(AcpMcpRules.TakesSignIn).Select(server => (server.Name, Status: signIns.Status(server.Url))).Where(entry => entry.Status.State.Length > 0)
            .ToDictionary(entry => entry.Name, entry => new AcpMcpSignIn(entry.Status.State, entry.Status.Message))
    };

    /// <summary>Makes a change that can drop servers, then deletes the tokens of the addresses no server has any more.</summary>
    private async Task<T> DroppingSignInsAsync<T>(Func<T> change)
    {
        HashSet<string> Addresses() => [.. ListMcpServers().Servers.Where(AcpMcpRules.TakesSignIn).Select(server => McpTokenStore.Normalize(server.Url))];
        var before = Addresses();
        var result = change();
        before.ExceptWith(Addresses());
        if (before.Count > 0) await signIns.ForgetAsync(before);
        return result;
    }

    private AcpMcpServer SignInServer(string name) =>
        ListMcpServers().Servers.FirstOrDefault(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found && AcpMcpRules.TakesSignIn(found)
            ? found : throw new InvalidOperationException("tereditor cannot sign in to that MCP server.");

    // A chat's copy of a server carries the token as a header; the sign-in code adds the one it means to send itself.
    private static McpSignInTarget Target(AcpMcpServer server) => new(server.Url, server.Transport,
        server.Headers.Where(header => !header.Key.Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase)).ToDictionary(header => header.Key, header => header.Value));

    private void McpSignInEnded(string address, string? problem)
    {
        foreach (var session in sessions.Values) session.McpSignInEnded(url => McpTokenStore.Normalize(url) == address, problem);
    }

    // The loopback server's root: the plugin's base URL names its own route under it.
    private string LoopbackRoot()
    {
        var url = context.PublicBaseUrl();
        var route = PluginIdentity.Route(context.Id);
        return url.EndsWith(route, StringComparison.Ordinal) ? url[..^route.Length] : url;
    }

    /// <summary>
    /// What tereditor gives this chat's session: its MCP address keyed to the chat, as a Claude Code chat gets, and the instruction
    /// text for the workspace. It reads the project's instruction file, so the session start calls it off the UI thread. A part that
    /// cannot be made is left out and the chat still starts. A remote server the user signed in to gets its token here, in this start's copy only.
    /// </summary>
    private async Task<AcpSessionSetup> SetupForAsync(string workspaceId, string chatId, AcpAgentEntry entry, AcpChildProfile? launched, CancellationToken cancellationToken)
    {
        var servers = ListMcpServers().Servers.Where(server => server.Reaches(entry.Id)).ToArray();
        var tokens = new Dictionary<string, string?>();
        foreach (var (name, token) in await Task.WhenAll(servers.Where(server => server.Enabled && AcpMcpRules.TakesSignIn(server)).Select(async server => (server.Name, await signIns.TokenAsync(server.Url, cancellationToken)))))
            tokens[name] = token;
        return new(McpUrlFor(workspaceId, chatId), InstructionsFor(workspaceId), AcpBridgeCommand.Current(), info => Children.Of(entry.Id, AcpChildren.AgentName(info)))
        {
            UserServers = [.. servers.Select(server => tokens.GetValueOrDefault(server.Name) is { } token
                ? server with { Headers = new Dictionary<string, string>(server.Headers) { ["Authorization"] = "Bearer " + token } } : server)],
            SignIns = tokens,
            LaunchChild = launched
        };
    }

    private string? McpUrlFor(string workspaceId, string chatId)
    {
        try { return $"{LoopbackRoot()}/mcp/{context.TerminalToken(new TerminalRef(workspaceId, chatId))}"; }
        catch (InvalidOperationException error) { context.Log.Warn("the chat gets no tereditor tools: " + error.Message); }
        return null;
    }

    private string? InstructionsFor(string workspaceId)
    {
        try
        {
            return AcpSystemPrompt.Compose(context.PromptTexts(AcpManifest.Id, PromptPlacement.ToolList, workspaceId), context.PromptTexts(AcpManifest.Id, PromptPlacement.Section, workspaceId));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { context.Log.Warn("the chat gets no tereditor instructions: " + error.Message); }
        return null;
    }

    /// <summary>
    /// The entry a chat starts with: for an agent whose child names launch variables, the chat's MCP address and the instruction text are added to its
    /// environment. The values never reach a log; the address is one of the chat's known secrets already.
    /// </summary>
    private AcpAgentEntry WithChildVariables(AcpAgentEntry entry, AcpChildProfile? child, string workspaceId, string chatId)
    {
        if (child is null || child.McpVariable.Length == 0 && child.InstructionsVariable.Length == 0) return entry;
        var env = new Dictionary<string, string>(entry.Env);
        if (child.McpVariable.Length > 0 && McpUrlFor(workspaceId, chatId) is { } url) env[child.McpVariable] = url;
        if (child.InstructionsVariable.Length > 0 && InstructionsFor(workspaceId) is { Length: > 0 } text) env[child.InstructionsVariable] = text;
        return entry with { Env = env };
    }

    /// <summary>The tools tereditor's server lists for a session in this workspace, read through a probe address like the one Claude Code's MCP list uses.</summary>
    internal async Task<ListedTools> ToolsAsync(string workspaceId, string agentId, CancellationToken cancellationToken)
    {
        var support = PaneEntry(agentId)?.TereditorSupport;
        var read = await new AgentToolsReader(context) { Post = PostMcp }.ReadAsync(workspaceId, cancellationToken);
        return read with { Support = support };
    }

    public AcpAgentList RemoveAgent(string id)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            var removed = all.FirstOrDefault(existing => existing.Id == id);
            // An agent a child plugin serves stays while that plugin is on, whoever asks and however it was set up.
            if (removed is not null && Children.Of(removed) is { } child) throw new InvalidOperationException(AcpEntryText.RemoveRefusal(child.Label));
            if (removed is { Origin: "registry" }) DeleteManaged(removed);
            failures.TryRemove(id, out _);
            all.RemoveAll(existing => existing.Id == id);
            context.WriteState(AgentsState, all);
            // The agent's own MCP servers go with it: no tab could show them again, and their values would stay on disk.
            var servers = context.ReadState<List<AcpMcpServer>>(McpState, []);
            if (servers.RemoveAll(server => server.AgentId == id) > 0) context.WriteState(McpState, servers);
            return new(all);
        }
    }

    /// <summary>Removing a registry install also deletes its unpacked files, but only inside this plugin's agents directory.</summary>
    private void DeleteManaged(AcpAgentEntry entry)
    {
        try
        {
            if (!AcpIconRules.IsSafeId(entry.Id)) return;
            var root = Path.GetFullPath(Path.Combine(DataDirectory, "agents")) + Path.DirectorySeparatorChar;
            var directory = Path.GetFullPath(Path.Combine(DataDirectory, "agents", entry.Id));
            if (directory.StartsWith(root, StringComparison.Ordinal) && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { context.Log.Warn("could not delete the files of " + entry.Id + ": " + error.Message); }
    }

    private AcpChatSession Session(string workspaceId, string chatId) =>
        sessions.TryGetValue((workspaceId, chatId), out var session) ? session : throw new InvalidOperationException("Unknown chat: " + chatId);

    private void Publish(ChatPush push)
    {
        try
        {
            context.Publish(ChatContract.Updates, push);
            if (activity.Observe(push) is { } changed) context.Publish(ChatContract.Activity, changed);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            context.Log.Warn($"could not publish a chat {push.GetType().Name}: {error.Message}");
        }
    }

    public void Register()
    {
        RegisterChildren();
        signIns = new McpSignIns(new McpTokenStore(StateRoot), () => context.Publish(AcpContract.McpSignInsChanged, new AcpNoParams()), McpSignInEnded, message => context.Log.Warn(message)) { BrowserLimit = McpBrowserLimit, Clock = Clock };
        context.Method(AcpContract.Agents, (_, _, _) => ValueTask.FromResult(WithProblems(ListAgents())));
        context.Method(AcpContract.StartCheck, async (p, _, ct) => await StartCheckAsync(p.AgentId, ct));
        context.Method(AcpContract.AddAgent, (p, _, _) => ValueTask.FromResult(WithProblems(AddAgent(p))));
        context.Method(AcpContract.McpServers, (p, _, _) => ValueTask.FromResult(WithSignIns(ListMcpServers()) with { Transports = ListAgents().Agents.FirstOrDefault(agent => agent.Id == p.AgentId)?.McpTransports }));
        context.Method(AcpContract.SaveMcpServer, async (p, _, _) => WithSignIns(await DroppingSignInsAsync(() => SaveMcpServer(p))));
        context.Method(AcpContract.RemoveMcpServer, async (p, _, _) => WithSignIns(await DroppingSignInsAsync(() => RemoveMcpServer(p.Name))));
        context.Method(AcpContract.StartMcpSignIn, async (p, _, ct) => new AcpMcpSignInStart(await signIns.StartAsync(Target(SignInServer(p.Name)), ct) ?? ""));
        context.Method(AcpContract.CancelMcpSignIn, (p, _, _) =>
        {
            signIns.Cancel(SignInServer(p.Name).Url);
            return ValueTask.FromResult(WithSignIns(ListMcpServers()));
        });
        context.Method(AcpContract.SignOutMcp, async (p, _, _) =>
        {
            await signIns.ForgetAsync([SignInServer(p.Name).Url]);
            return WithSignIns(ListMcpServers());
        });
        context.Method(AgentToolsContract.Tools, async (p, _, ct) => await ToolsAsync(p.WorkspaceId, p.AgentId, ct));
        AgentToolsReader.Announce(context);
        context.Method(AcpContract.Registry, async (p, _, ct) => (await Cache.LoadAsync(p.Refresh, ct)).View);
        context.Method(AcpContract.Icons, async (p, _, ct) => await IconsAsync(p, ct));
        context.Method(AcpContract.SignIn, async (p, _, ct) => await SignInAsync(p.AgentId, ct));
        context.Method(AcpContract.Authenticate, async (p, call, ct) =>
        {
            await AuthenticateAsync(p.AgentId, p.MethodId, ct);
            failures.TryRemove(p.AgentId, out _);
            RetryWaiting(p.AgentId);
            return new Ack();
        });
        context.Method(AcpContract.ChatSignIn, (p, _, _) =>
        {
            var session = Session(p.WorkspaceId, p.ChatId);
            if (p.MethodId.Length > 0) session.SignIn(p.MethodId);
            else if (!session.Retry() && !session.Resuming) throw new InvalidOperationException("This chat is not waiting for a sign-in.");
            return ValueTask.FromResult(new Ack());
        });
        context.Method(AcpContract.WatchSignIn, (p, _, _) =>
        {
            if (ListAgents().Agents.All(agent => agent.Id != p.AgentId)) throw new InvalidOperationException("No such agent: " + p.AgentId);
            signInTerminals[new TerminalRef(p.WorkspaceId, p.TerminalId)] = p.AgentId;
            return ValueTask.FromResult(new Ack());
        });
        context.OnTerminal(OnTerminal);
        context.Method(AcpContract.InstallPlan, async (p, _, ct) => await PlanAsync(p, ct));
        context.Method(AcpContract.Install, async (p, _, ct) => WithProblems(await InstallAsync(p, ct)));
        context.Method(AcpContract.RemoveAgent, async (p, _, _) => WithProblems(await DroppingSignInsAsync(() => RemoveAgent(p.AgentId))));
        context.Method(AcpContract.ChatAgents, (p, _, _) => ValueTask.FromResult(ChatAgents(p.WorkspaceId)));
        context.Method(AcpContract.AgentIcon, async (p, _, _) =>
            ListAgents().Agents.FirstOrDefault(agent => agent.Id == p.AgentId) is { } entry && await AgentIcons.EnsureAsync(entry) is { } svg
                ? new AcpIconSet(new Dictionary<string, string> { [entry.Id] = svg }) : new AcpIconSet(new Dictionary<string, string>()));
        context.Method(AcpContract.Choose, (p, _, _) =>
        {
            SaveRecord(p.WorkspaceId, p.ChatId, record => record with { AgentId = p.AgentId });
            // The agent's logo for its tab: fetched in the background when the disk has none; the chat never waits for it.
            if (ListAgents().Agents.FirstOrDefault(agent => agent.Id == p.AgentId) is { } chosen) _ = AgentIcons.EnsureAsync(chosen);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.Open, (p, call, _) => new ValueTask<ChatHeader>(turns.Run((p.WorkspaceId, p.ChatId), () => OpenAsync(p, call).AsTask())));
        context.Method(AcpContract.BufferReply, (p, _, _) =>
        {
            buffers.Settle(p);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.ActivitySnapshot, (p, _, _) => ValueTask.FromResult(activity.Snapshot(p.WorkspaceId)));
        context.Method(ChatContract.Snapshot, async (p, _, _) => sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session) ? await session.SnapshotAsync() : []);
        context.Method(ChatContract.Send, async (p, _, _) =>
        {
            var chat = Session(p.WorkspaceId, p.ChatId);
            await chat.SendAsync(p.Text, p.Attachments, p.Now);
            NoteUse(p.WorkspaceId, chat.AgentId, chat.SessionId, p.Text);
            return new Ack();
        });
        context.Method(ChatContract.Interrupt, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).InterruptAsync();
            return new Ack();
        });
        context.Method(ChatContract.Close, async (p, _, _) => await turns.Run((p.WorkspaceId, p.ChatId), async () =>
        {
            if (sessions.TryRemove((p.WorkspaceId, p.ChatId), out var session)) await session.DisposeAsync();
            if (activity.Set(p.WorkspaceId, p.ChatId, ChatActivity.Idle) is { } closed) context.Publish(ChatContract.Activity, closed);
            return new Ack();
        }));
        context.Method(ChatContract.SetModel, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetModelAsync(p.Value));
        context.Method(ChatContract.SetPermissionMode, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetModeAsync(p.Value));
        context.Method(ChatContract.SetOption, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetOptionAsync(p.OptionId, p.Value));
        context.Method(ChatContract.SetTitle, (p, _, _) =>
        {
            var title = p.Value.Trim();
            SaveRecord(p.WorkspaceId, p.ChatId, record => record with { Title = title.Length > 0 ? title : null });
            if (sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session)) session.SetTitle(title);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.SetEffort, (_, _, _) => throw Unsupported("This agent exposes no effort levels."));
        context.Method(ChatContract.Answer, (p, _, _) =>
        {
            if (p.OptionId is { Length: > 0 } optionId) Session(p.WorkspaceId, p.ChatId).AnswerOption(p.RequestId, optionId);
            else if (p.Allow) Session(p.WorkspaceId, p.ChatId).Answer(p.RequestId, true, p.Remember == true);
            else Session(p.WorkspaceId, p.ChatId).Answer(p.RequestId, false, false);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.AnswerQuestion, (_, _, _) => throw Unsupported("ACP agents ask through permission requests."));
        context.Method(ChatContract.Dequeue, (p, _, _) =>
        {
            Session(p.WorkspaceId, p.ChatId).Dequeue(p.ItemId);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.EditQueued, (p, _, _) =>
        {
            Session(p.WorkspaceId, p.ChatId).EditQueued(p.ItemId, p.Text);
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.SendQueuedNow, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).SendQueuedNowAsync(p.ItemId);
            return new Ack();
        });
        context.Method(ChatContract.Rewind, (_, _, _) => throw Unsupported("ACP cannot rewind."));
        context.Method(ChatContract.RewindPreview, (_, _, _) => throw Unsupported("ACP cannot rewind."));
        context.Method(ChatContract.Fork, (_, _, _) => throw Unsupported("ACP cannot fork yet."));
        context.Method(ChatContract.StopTask, (_, _, _) => throw Unsupported("ACP has no background tasks."));
        context.Method(ChatContract.ItemDetail, (p, _, ct) => new ValueTask<ChatDetail>(Task.Run(() => new ChatDetail(Session(p.WorkspaceId, p.ChatId).ItemDetail(p.ItemId) ?? ""), ct)));
        context.Method(ChatContract.Sessions, async (p, _, ct) => await SessionsAsync(p, ct));
        context.Method(ChatContract.Files, async (p, _, ct) => await FindFilesAsync(p, ct));
        context.Method(ChatContract.CompletePath, async (p, _, ct) => await CompletePathAsync(p, ct));
    }

    private static NotSupportedException Unsupported(string message) => new(message);

    // Terminal tabs running an agent's sign-in, with the agent they sign in.
    private readonly ConcurrentDictionary<TerminalRef, string> signInTerminals = new();

    /// <summary>
    /// A watched sign-in tab whose command ended: the shell it runs as reaches its own prompt, the shell exits, or the tab is closed. The
    /// command's exit status is not reported to plugins, so a sign-in that failed is found out by the start that follows: the card shows again.
    /// </summary>
    internal void OnTerminal(TerminalEvent change)
    {
        var ended = change is TerminalExited or TerminalClosed or TerminalPromptChanged { AtPrompt: true, Foreground: false };
        if (ended && signInTerminals.TryRemove(change.Terminal, out var agentId)) RetryWaiting(agentId);
    }

    /// <summary>After a sign-in made outside a chat, every chat of that agent that waits for one starts its agent again and goes on.</summary>
    internal void RetryWaiting(string agentId)
    {
        foreach (var session in sessions.Values.Where(session => session.AgentId == agentId)) session.Retry();
    }

    public async Task DisposeAsync()
    {
        await usageStop.CancelAsync();
        var all = sessions.Values.ToArray();
        sessions.Clear();
        await Task.WhenAll(all.Select(session => session.DisposeAsync().AsTask()));
        if (signIns is not null) await signIns.DisposeAsync();
    }

    private async ValueTask<ChatHeader> OpenAsync(ChatOpenParams p, PluginCall call)
    {
        if (sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var existing) && existing.Active) return existing.Header;
        var cwd = (await context.WorkspaceAsync(p.WorkspaceId, CancellationToken.None))?.Path ?? p.WorkspaceId;
        if (p.AgentId is { Length: > 0 } chosen && (await Task.Run(() => LoadRecord(p.WorkspaceId, p.ChatId)))?.AgentId is not { Length: > 0 })
            SaveRecord(p.WorkspaceId, p.ChatId, current => current with { AgentId = chosen });
        var record = await Task.Run(() => LoadRecord(p.WorkspaceId, p.ChatId));
        var entry = ListAgents().Agents.FirstOrDefault(agent => agent.Id == record?.AgentId) ?? throw new InvalidOperationException("Choose an ACP agent for this chat first.");
        buffers.Client(p.WorkspaceId, call);
        // A chat opened to resume a session of a given agent (the picker's) is that agent's from now on, and keeps the session it was asked
        // for even when the start fails (a sign-in), so the next start opens it and not a new one.
        if (p.ResumeSessionId is { Length: > 0 } resumed) SaveRecord(p.WorkspaceId, p.ChatId, current => current with { SessionId = resumed });
        // A chat still connecting to the same agent is left to it: a second connection would only replace the first. So is one that is
        // signing in or starting again after a sign-in: replacing it would end the sign-in and lose the prompt waiting for it.
        if (existing is { IsOpen: true } && existing.AgentId == entry.Id || existing is { Resuming: true }) return existing.Header;
        // What the user picked for this start, else the entry's default for a chat that is new. A chat restored from before keeps asking:
        // the default is for new chats.
        var picked = p.PermissionMode ?? (p.ResumeSessionId is null && record?.SessionId is not null ? "" : entry.DefaultMode);
        var bypass = record?.Bypass;
        if (bypass is null && picked == AcpPermissions.Bypass && ChildOf(entry.Id)?.SkipsPermissions(entry) == true)
        {
            bypass = true;
            SaveRecord(p.WorkspaceId, p.ChatId, current => current with { Bypass = true });
        }
        var defaultMode = (p.PermissionMode ?? entry.DefaultMode) is var mode && mode != AcpPermissions.Bypass ? mode : null;
        AcpChatSession? created = null;
        // The child serving the agent when its process starts: its launch variables are set then, and the session's setup follows what was set.
        AcpChildProfile? launched = null;
        Task<IAcpTransport> Launch(CancellationToken cancellationToken)
        {
            launched = ChildOf(entry.Id);
            var started = WithChildVariables(entry, launched, p.WorkspaceId, p.ChatId);
            var skips = created?.Bypass is not null && launched?.SkipsPermissions(entry) == true;
            created?.OfferBypass(skips ? launched!.Label + " will not ask for approval before running potentially dangerous commands" : null);
            if (skips && created!.Bypass == true)
            {
                IReadOnlyList<string> args = [.. started.LaunchArgs(), .. launched!.SkipPermissionsArgs];
                started = started with { Args = args, ArgsOverride = args };
            }
            return connect is null ? LaunchAsync(started, cwd, cancellationToken) : connect(started, cwd);
        }
        var methods = new AcpClientMethods(cwd,
            async (path, token) => await buffers.UnsavedAsync(p.WorkspaceId, Path.GetRelativePath(cwd, path).Replace('\\', '/'), token),
            (path, why, before, after, token) => created is null ? Task.FromResult(false) : created.AskAsync(path, why, before, after, token),
            id => created?.SessionId is { } own && own != id ? null : [cwd],
            relative => AcpChildren.ProtectedReason(ChildOf(entry.Id), relative));
        var session = created = new AcpChatSession(p.WorkspaceId, p.ChatId, cwd, Launch, Publish, message => context.Log.Warn(message), methods,
            answer => answers[entry.Id] = answer, () => SignInAsync(entry.Id, CancellationToken.None), defaultMode, modes => RememberModes(entry.Id, modes),
            new AcpSessionLink(token => SetupForAsync(p.WorkspaceId, p.ChatId, entry, launched, token), support => RememberSupport(entry.Id, support), resume => RememberResume(entry.Id, resume), transports => RememberTransports(entry.Id, transports))
            {
                Initialized = info => RememberAgentName(entry.Id, AcpChildren.AgentName(info)),
                Opened = answer => NotePlan(entry.Id, answer),
                McpRefused = (server, used, token) => signIns.RefusedAsync(Target(server), used, token),
                OptionWarningKey = () => ChildOf(entry.Id)?.OptionWarningKey ?? ""
            })
        {
            AgentId = entry.Id,
            Secrets = [.. entry.Env.Values],
            Bypass = bypass,
            BypassChanged = on => SaveRecord(p.WorkspaceId, p.ChatId, current => current with { Bypass = on })
        };
        // A restart keeps what the chat showed; a replay that works replaces it, one that fails leaves it.
        if (existing is not null) session.Seed(existing.History());
        sessions[(p.WorkspaceId, p.ChatId)] = session;
        if (existing is not null) await existing.DisposeAsync();
        if (record?.Title is { Length: > 0 } named) session.SetTitle(named);
        var header = session.Begin();
        _ = session.StartAsync(p.ResumeSessionId ?? record?.SessionId, () =>
        {
            if (session.Header.Status == ChatStatus.Failed) failures[entry.Id] = session.Header.Error ?? "the agent did not start";
            else failures.TryRemove(entry.Id, out _);
            if (session.SessionId is { } id)
            {
                SaveRecord(p.WorkspaceId, p.ChatId, current => current with { SessionId = id });
                NoteUse(p.WorkspaceId, entry.Id, id, null);
            }
        });
        return header;
    }

    private async ValueTask<ChatFileList> FindFilesAsync(ChatFilesParams p, CancellationToken cancellationToken)
    {
        var root = (await context.WorkspaceAsync(p.WorkspaceId, cancellationToken))?.Path ?? p.WorkspaceId;
        return await ChatFileSearch.FindAsync(context.ListFilesAsync, root, p.Query, cancellationToken);
    }

    private async ValueTask<ChatPathList> CompletePathAsync(ChatPathParams p, CancellationToken cancellationToken)
    {
        var cwd = (await context.WorkspaceAsync(p.WorkspaceId, cancellationToken))?.Path ?? p.WorkspaceId;
        return await Task.Run(() => ChatFileSearch.ListPath(p.Prefix, cwd, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 50, cancellationToken), cancellationToken);
    }
}

[JsonSerializable(typeof(Dictionary<string, AcpChatRecord>))]
[JsonSerializable(typeof(Dictionary<string, AcpSessionNote>))]
[JsonSerializable(typeof(List<AcpAgentEntry>))]
[JsonSerializable(typeof(List<AcpMcpServer>))]
internal sealed partial class AcpHostJson : JsonSerializerContext;