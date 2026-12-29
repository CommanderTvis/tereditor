using System.Text.Json.Nodes;

using Tereditor.Plugins.Agent.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// What tereditor offers a session beyond the conversation: the address of its MCP server (workspace, title, visualize and
/// code-intelligence tools) and the instruction text every tereditor agent gets. What the agent receives follows what it
/// advertised in <c>initialize</c>, so no agent is special-cased: HTTP servers go to an agent with <c>mcpCapabilities.http</c>,
/// the text to one with <c>sessionCapabilities.systemPrompt</c> (append mode), or, for an agent a child plugin serves, to the place its
/// profile names when the agent advertises it there. The child is looked up when the session starts. An agent that takes the text nowhere gets
/// none: a preamble in its first prompt would fake a system prompt in the transcript.
/// </summary>
internal sealed record AcpSessionSetup(string? McpUrl, string? Instructions, AcpBridgeCommand? Bridge = null, Func<AcpAgentInfo, AcpChildProfile?>? ChildOf = null)
{
    public const string ServerName = AcpMcpRules.ReservedName;

    /// <summary>The servers the user added that reach this chat's agent (<see cref="AcpMcpServer.Reaches"/>), enabled or not; see <see cref="McpServers"/>.</summary>
    public IReadOnlyList<AcpMcpServer> UserServers { get; init; } = [];

    /// <summary>The remote servers tereditor can sign in to, by name, with the token this start hands the agent (null for none). The token is already in the server's headers.</summary>
    public IReadOnlyDictionary<string, string?> SignIns { get; init; } = new Dictionary<string, string?>();

    /// <summary>The child that served the agent when its process started: its launch variables (<see cref="AcpChildProfile.McpVariable"/>, <see cref="AcpChildProfile.InstructionsVariable"/>) were set then.</summary>
    public AcpChildProfile? LaunchChild { get; init; }

    /// <summary>The value recorded on the agent's entry: what tereditor itself gave it (the user's servers do not count), or "" before its first chat.</summary>
    public string Support(AcpAgentInfo agent) =>
        (TereditorServers(agent).Count > 0 || ToolsByVariable, TakesInstructions(agent)) switch { (true, true) => "both", (true, false) => "tools", (false, true) => "instructions", _ => "none" };

    /// <summary>Whether the agent got tereditor's address in its launch variable instead of an entry in <c>mcpServers</c>.</summary>
    public bool ToolsByVariable => LaunchChild is { McpVariable.Length: > 0 } && McpUrl is { Length: > 0 };

    /// <summary>Whether the agent takes appended instructions: the standard <c>systemPrompt</c>, the child's place when the agent advertises it, or the child's launch variable.</summary>
    public bool TakesInstructions(AcpAgentInfo agent) => agent.SystemPromptAppend || ChildInstructionsPath(agent) is not null
        || LaunchChild is { InstructionsVariable.Length: > 0 } && Instructions is { Length: > 0 };

    /// <summary>
    /// Where the child's profile puts the instructions, when the agent has no standard <c>systemPrompt</c> and advertises the child's place. An agent that
    /// advertises both gets the standard one only, so the text is never sent twice.
    /// </summary>
    public string? ChildInstructionsPath(AcpAgentInfo agent) =>
        !agent.SystemPromptAppend && ChildOf?.Invoke(agent) is { InstructionsAdvertised.Length: > 0, InstructionsPath.Length: > 0 } child && AcpJsonPath.IsTrue(agent.Raw, child.InstructionsAdvertised)
            ? child.InstructionsPath : null;

    /// <summary>Adds what the child's profile places outside the standard fields to the params of <c>session/new</c>, <c>load</c> or <c>resume</c>.</summary>
    public void Decorate(JsonObject parameters, AcpAgentInfo agent)
    {
        if (Instructions is { Length: > 0 } text && ChildInstructionsPath(agent) is { } path) AcpJsonPath.Set(parameters, path, JsonValue.Create(text));
    }

    /// <summary>
    /// The <c>mcpServers</c> of <c>session/new</c> and <c>session/load</c>: tereditor's own server (<see cref="TereditorServers"/>), then each
    /// enabled server the user added whose form the agent takes: stdio always, HTTP and SSE only when the agent declared them.
    /// </summary>
    /// <param name="agent">The agent's answer to <c>initialize</c>.</param>
    /// <param name="names">The name each server goes under (<see cref="McpNames"/>); null computes them.</param>
    /// <param name="without">Servers the agent refused, which are left out.</param>
    public JsonArray McpServers(AcpAgentInfo agent, IReadOnlyDictionary<string, string>? names = null, IReadOnlyCollection<AcpMcpServer>? without = null)
    {
        names ??= McpNames(agent);
        var servers = TereditorServers(agent);
        foreach (var server in Passed(agent).Where(server => without?.Contains(server) != true)) servers.Add((JsonNode)Wire(server, names[server.Name]));
        return servers;
    }

    /// <summary>The user's servers a session of this agent gets.</summary>
    public IEnumerable<AcpMcpServer> Passed(AcpAgentInfo agent) => UserServers.Where(server => server.Enabled && Takes(agent, server.Transport));

    /// <summary>
    /// The name the agent knows each of <see cref="UserServers"/> by. It is the user's own, unless the agent's child says the agent takes plain
    /// names only (<see cref="AcpChildProfile.PlainMcpNames"/>): then every other character becomes <c>_</c>, and a number follows when that name
    /// is taken. A plain name always keeps itself, and every server counts, enabled or not, so turning one off renames no other.
    /// </summary>
    public IReadOnlyDictionary<string, string> McpNames(AcpAgentInfo agent)
    {
        var plain = ChildOf?.Invoke(agent)?.PlainMcpNames == true;
        static bool Allowed(char letter) => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-';
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ServerName };
        foreach (var server in UserServers.Where(server => !plain || server.Name.All(Allowed)))
        {
            names[server.Name] = server.Name;
            taken.Add(server.Name);
        }
        foreach (var server in UserServers.Where(server => !names.ContainsKey(server.Name)))
        {
            var stem = string.Concat(server.Name.Select(letter => Allowed(letter) ? letter : '_'));
            var name = stem;
            for (var number = 2; !taken.Add(name); number++) name = stem + "_" + number;
            names[server.Name] = name;
        }
        return names;
    }

    /// <summary>The user's enabled servers this agent does not take (HTTP or SSE it did not declare), by name, for the log.</summary>
    public IReadOnlyList<string> Skipped(AcpAgentInfo agent) => [.. UserServers.Where(server => server.Enabled && !Takes(agent, server.Transport)).Select(server => server.Name)];

    private static bool Takes(AcpAgentInfo agent, string transport) => agent.McpTransports.Contains(transport);

    // ACP's McpServer forms: stdio has no type field; http and sse carry theirs. Env and headers are name/value lists.
    private static JsonObject Wire(AcpMcpServer server, string name)
    {
        static JsonArray Pairs(IReadOnlyDictionary<string, string> pairs) =>
            new([.. pairs.Select(pair => (JsonNode)new JsonObject { ["name"] = pair.Key, ["value"] = pair.Value })]);
        if (server.Transport == "stdio")
            return new JsonObject
            {
                ["name"] = name,
                ["command"] = server.Command,
                ["args"] = new JsonArray([.. server.Args.Select(arg => (JsonNode)JsonValue.Create(arg)!)]),
                ["env"] = Pairs(server.Env)
            };
        return new JsonObject { ["type"] = server.Transport, ["name"] = name, ["url"] = server.Url, ["headers"] = Pairs(server.Headers) };
    }

    /// <summary>
    /// Tereditor's own entry: its server over HTTP for an agent that takes HTTP; else, through the bridge, over stdio, which every agent must
    /// take; none when there is no address or no bridge.
    /// </summary>
    public JsonArray TereditorServers(AcpAgentInfo agent)
    {
        if (McpUrl is not { Length: > 0 } url || ToolsByVariable) return new JsonArray();
        if (agent.McpHttp) return new JsonArray(new JsonObject { ["type"] = "http", ["name"] = ServerName, ["url"] = url, ["headers"] = new JsonArray() });
        if (Bridge is null) return new JsonArray();
        return new JsonArray(new JsonObject
        {
            ["name"] = ServerName,
            ["command"] = Bridge.Command,
            ["args"] = new JsonArray(Bridge.Args.Select(arg => (JsonNode)JsonValue.Create(arg)!).ToArray()),
            ["env"] = new JsonArray(new JsonObject { ["name"] = AcpMcpBridge.UrlVariable, ["value"] = url })
        });
    }

    /// <summary>The <c>systemPrompt</c> in append mode, or null when there is no text or the agent takes none.</summary>
    public JsonObject? SystemPrompt(AcpAgentInfo agent) =>
        Instructions is { Length: > 0 } text && agent.SystemPromptAppend
            ? new JsonObject { ["mode"] = "append", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
            : null;
}

/// <summary>The program that runs <see cref="AcpMcpBridge"/>: the tereditor executable and the arguments that select the mode.</summary>
internal sealed record AcpBridgeCommand(string Command, IReadOnlyList<string> Args)
{
    /// <summary>This process's own executable (under dotnet, the entry assembly), or null when it cannot be told.</summary>
    public static AcpBridgeCommand? Current() => AcpMcpBridge.CurrentCommand() is { } run ? new(run.Command, run.Args) : null;
}

/// <summary>How a chat gets its <see cref="AcpSessionSetup"/> and reports what the agent can take.</summary>
/// <param name="Setup">Computed once per start, off the UI thread; it reads the project's instruction file and renews an old sign-in of an MCP server.</param>
/// <param name="Seen">Told the agent's support (<see cref="AcpSessionSetup.Support"/>) after <c>initialize</c>.</param>
/// <param name="Resumable">Told what the agent can do for earlier conversations (<see cref="AcpAgentInfo.ResumeSupport"/>) after <c>initialize</c>.</param>
/// <param name="Transports">Told the MCP server forms the agent takes (<see cref="AcpAgentInfo.McpTransports"/>) after <c>initialize</c>.</param>
internal sealed record AcpSessionLink(Func<CancellationToken, Task<AcpSessionSetup>> Setup, Action<string> Seen, Action<string>? Resumable = null, Action<IReadOnlyList<string>>? Transports = null)
{
    /// <summary>Told the agent's answer to <c>initialize</c>, before <see cref="Setup"/> is asked.</summary>
    public Action<AcpAgentInfo>? Initialized { get; init; }
    /// <summary>Told each answer to <c>session/new</c>, <c>load</c> or <c>resume</c> (a child's profile may read the plan name from it).</summary>
    public Action<JsonObject>? Opened { get; init; }
    /// <summary>Asked when an agent's failure names an MCP server as unauthorized: the server and the token this agent has for it. The host asks the server itself.</summary>
    public Func<AcpMcpServer, string?, CancellationToken, Task<McpRefusal>>? McpRefused { get; init; }
    /// <summary>The <c>_meta</c> key of a permission option's warning, asked at each request so it goes away when the child stops; empty for none.</summary>
    public Func<string>? OptionWarningKey { get; init; }
}

/// <summary>The text appended to an agent's own instructions: that it runs in tereditor, then the sections the host and enabled plugins contribute.</summary>
internal static class AcpSystemPrompt
{
    public static string Compose(IReadOnlyList<string> tools, IReadOnlyList<string> sections) => AgentInstructions.Compose("chat", tools, sections);
}