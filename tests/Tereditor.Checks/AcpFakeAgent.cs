using System.IO.Pipelines;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp.Host;

namespace Tereditor.Checks;

// An in-process ACP agent for the checks: it speaks the real framing over a pipe pair and plays scripted turns chosen by the prompt text.
//   "hello"   thought, two message chunks, a tool call that completes with a diff, a plan; ends the turn.
//   "ask"     asks permission for a tool call and reports the chosen option as a message.
//   "read X"  calls fs/read_text_file for path X and reports the content (or the error).
//   "write X" calls fs/write_text_file for path X.
//   "run"     creates a terminal (echo hi), waits for exit and reports its output.
//   "ask2"    asks permission for a file edit with locations, raw input, a new-file diff and four options (once, always, no, never).
//   "ask-always"  as "ask2", with only the two options that last (always, never).
//   "wait"    streams a chunk and then waits for session/cancel; stops with "cancelled".
//   "wait-say"/"wait-error"/"wait-real"  as "wait", but the agent echoes the cancel as a message ("The request was cancelled by the client."), as a JSON-RPC error, or says a real sentence.
/// <summary>What <c>session/new</c> offers: the modes, only config options (with grouped models, a thought level and a switch), only models, nothing, or exactly what GitHub Copilot CLI 1.0.112 sent (URL-valued modes, a permissions select, no models).</summary>
internal enum AcpOffer { Modes, ConfigOptions, Models, Nothing, Copilot }

/// <summary>
/// The account behind fixture agents that need a sign-in: one per check, shared by every start of the agent, as a user's stored login is.
/// <see cref="Stored"/> is what a new process can read. <see cref="Usable"/> holds back an early <c>authenticate</c> (see
/// <see cref="AcpFakeAgent.AuthenticateEarly"/>) until the check releases it.
/// </summary>
internal sealed class AcpFakeAccount
{
    public volatile bool Stored;
    public int Authenticates;
    /// <summary>Starts of the agent, each with its own sign-in state.</summary>
    public int Starts;
    public TaskCompletionSource Usable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>While set, <c>session/set_mode</c> answers only once it completes, so a check holds the chat between Ready and its default mode.</summary>
    public volatile TaskCompletionSource? HoldSetMode;
    /// <summary>Completes when a held <c>session/set_mode</c> has arrived.</summary>
    public TaskCompletionSource SetModeHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class AcpFakeAgent : IAsyncDisposable
{
    private readonly Pipe toAgent = new(), fromAgent = new();
    private readonly AcpConnection connection;
    private readonly Dictionary<string, TaskCompletionSource> cancels = [];
    public int ProtocolVersion { get; init; } = 1;
    public bool LoadSession { get; init; } = true;
    /// <summary><c>session/load</c> answers with the modes <c>session/new</c> offers, as Antigravity 1.6.2 does.</summary>
    public bool ModesOnLoad { get; init; }
    public List<string> Methods { get; } = [];
    public JsonObject? ClientCapabilities { get; private set; }
    private int sessions;

    /// <summary>The client's side of the pipes: read what the agent writes, write what the client sends.</summary>
    public Stream ClientInput => fromAgent.Reader.AsStream();
    public Stream ClientOutput => toAgent.Writer.AsStream();

    /// <summary>session/new answers "authentication required" (-32000), as an agent that is not signed in does.</summary>
    public bool AuthRequired { get; init; }
    /// <summary>With <see cref="AuthRequired"/>: refuses with the words Junie uses but another code than -32000.</summary>
    public bool AuthRequiredOtherCode { get; init; }
    /// <summary>
    /// The account this agent signs in to. With one, the agent refuses with Junie 4171.7's code and words (-32000, "Authentication is required before
    /// this operation can be performed.") until it is signed in: at <c>session/new</c>, or with <see cref="RefuseAtPrompt"/> at <c>session/prompt</c>,
    /// where Junie's own gate is. <c>authenticate</c> signs this connection in and stores the login, unless <see cref="PerConnection"/>.
    /// </summary>
    public AcpFakeAccount? Account { get; init; }
    public bool RefuseAtPrompt { get; init; }
    /// <summary>The login lives in the connection only; nothing is stored for the next start.</summary>
    public bool PerConnection { get; init; }
    /// <summary>The process reads the stored login only when it starts, so a login made elsewhere reaches it only after a restart.</summary>
    public bool ReadsAtStart { get; init; }
    /// <summary><c>authenticate</c> answers at once; the login becomes usable (and stored) only when <see cref="AcpFakeAccount.Usable"/> completes.</summary>
    public bool AuthenticateEarly { get; init; }
    /// <summary><c>authenticate</c> fails with an error whose text holds a sign-in address and a token, which must never reach the chat or the log.</summary>
    public bool AuthenticateFails { get; init; }
    public const string SignInAddress = "https://sign-in.example/authorize?code=SENTINEL-CODE-7f3a";
    private bool storedAtStart, ownSignIn;

    private bool SignedIn => Account is not { } account || ownSignIn || (ReadsAtStart ? storedAtStart : account.Stored);

    private static AcpException Refusal() => new(AcpException.AuthRequired, "Authentication is required before this operation can be performed.");

    /// <summary>The method that fails with -32603 "Internal error" and <see cref="FailData"/> as its <c>data</c>, as a Python agent reports an exception; a failing <c>session/load</c> first replays one message.</summary>
    public string? FailMethod { get; init; }
    public JsonNode? FailData { get; init; }
    /// <summary>With <see cref="FailMethod"/>: the agent ends (its output closes) instead of answering.</summary>
    public bool FailByExit { get; init; }
    public const string FailReason = "ValueError: conversation s-gone was not found";

    /// <summary>Advertises <c>agentCapabilities.auth.status</c> and answers auth/status with two accounts.</summary>
    public bool AuthStatus { get; init; }
    /// <summary>Offers a sign-in of <c>type: "terminal"</c> (arguments and a variable) and one of <c>type: "agent"</c>.</summary>
    public bool TerminalType { get; init; }
    /// <summary>What <c>promptCapabilities</c> advertises for images and for embedded resources.</summary>
    public bool Image { get; init; } = true;
    public bool EmbeddedContext { get; init; } = true;
    /// <summary>Advertises <c>mcpCapabilities.http</c> and <c>sessionCapabilities.systemPrompt</c>, as the pinned Claude and Codex adapters do.</summary>
    public bool McpHttp { get; init; }
    /// <summary>Advertises <c>mcpCapabilities.sse</c>.</summary>
    public bool McpSse { get; init; }
    public bool SystemPrompt { get; init; }
    /// <summary>
    /// Connects to the session's MCP servers as a real agent does and answers the words it gives up with, or null when all of them let it in. Asked
    /// at <c>session/new</c> and <c>session/load</c>, whose error the words then are, or with <see cref="McpFailsAs"/> at each prompt.
    /// </summary>
    public Func<JsonArray, Task<string?>>? McpConnect { get; init; }
    /// <summary>"session" (an error of the session call), "prompt" (an error of session/prompt) or "reply" (Google Antigravity: the words are the turn's reply).</summary>
    public string McpFailsAs { get; init; } = "session";
    private JsonArray mcpServers = [];
    /// <summary>
    /// Refuses <c>session/new</c>, <c>load</c> and <c>resume</c> as Google Antigravity 1.5.2 does when an MCP server's name has a character outside
    /// <c>^[a-zA-Z0-9_-]+$</c>: -32602 with one validation error per such name.
    /// </summary>
    public bool PlainNamesOnly { get; init; }
    /// <summary>An MCP server name the agent refuses for a reason of its own, in the same form.</summary>
    public string? RefusedName { get; init; }
    /// <summary>The server names of every session call, refused ones too, by method.</summary>
    public List<(string Method, string[] Names)> SessionCalls { get; } = [];

    private void CheckNames(string method, JsonArray servers)
    {
        var names = servers.Select(server => server!["name"]!.GetValue<string>()).ToArray();
        lock (SessionCalls) SessionCalls.Add((method, names));
        var errors = new JsonArray([.. names
            .Where(name => name == RefusedName || PlainNamesOnly && !System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-zA-Z0-9_-]+$"))
            .Select(name => (JsonNode)new JsonObject { ["type"] = "string_pattern_mismatch", ["loc"] = new JsonArray("name"), ["msg"] = "String should match pattern '^[a-zA-Z0-9_-]+$'", ["input"] = name })]);
        if (errors.Count > 0) throw new AcpException(AcpException.InvalidParams, "Invalid params", new JsonObject { ["errors"] = errors });
    }
    /// <summary>The sessions <c>session/list</c> answers (id, title, updatedAt, cwd), two to a page; null leaves <c>sessionCapabilities.list</c> out, as an agent that cannot list does.</summary>
    public IReadOnlyList<(string Id, string Title, string Updated, string Cwd)>? Listed { get; init; }
    /// <summary>Advertises <c>sessionCapabilities.resume</c> and answers <c>session/resume</c> without replaying anything.</summary>
    public bool CanResume { get; init; }
    /// <summary>The <c>agentCapabilities._meta</c> the agent advertises (a vendor's extensions), and the <c>_meta</c> its session answers carry; null leaves each out.</summary>
    /// <summary>The "ask" request's "always" option carries this as its <c>_meta</c>; none when null.</summary>
    public JsonObject? AlwaysMeta { get; init; }
    public JsonObject? CapabilityMeta { get; init; }
    public JsonObject? SessionMeta { get; init; }
    /// <summary>The <c>agentInfo.name</c> it answers with.</summary>
    public string AgentName { get; init; } = "fake-agent";
    public AcpOffer Offer { get; }
    /// <summary>The params of the last request of each method.</summary>
    public Dictionary<string, JsonNode?> Last { get; } = [];
    private readonly JsonArray configOptions = [];

    public AcpFakeAgent(int protocolVersion = 1, bool loadSession = true, AcpOffer offer = AcpOffer.Modes)
    {
        ProtocolVersion = protocolVersion;
        LoadSession = loadSession;
        Offer = offer;
        configOptions = Options();
        connection = new AcpConnection(toAgent.Reader.AsStream(), fromAgent.Writer.AsStream(), HandleAsync, Notified);
    }

    /// <summary>Ends the agent as a crashed process would: the client's input ends.</summary>
    public async Task KillAsync()
    {
        await fromAgent.Writer.CompleteAsync();
        await toAgent.Reader.CompleteAsync();
    }

    private void Notified(string method, JsonNode? parameters)
    {
        lock (Methods) Methods.Add(method);
        if (method == "session/cancel" && parameters?["sessionId"]?.GetValue<string>() is { } id)
            lock (cancels) { if (cancels.TryGetValue(id, out var waiting)) waiting.TrySetResult(); }
    }

    private static JsonObject Value(string value, string name, string? description = null) => new() { ["value"] = value, ["name"] = name, ["description"] = description };

    private const string CopilotModes = "https://agentclientprotocol.com/protocol/session-modes";

    private static JsonArray CopilotOptions() => new(
        new JsonObject
        {
            ["type"] = "select",
            ["id"] = "mode",
            ["name"] = "Mode",
            ["category"] = "mode",
            ["description"] = "Controls how Copilot responds: a conversational agent, planning multi-step work, or autonomous autopilot.",
            ["currentValue"] = CopilotModes + "#agent",
            ["options"] = new JsonArray(
                Value(CopilotModes + "#agent", "Agent", "Default agent mode for conversational interactions"),
                Value(CopilotModes + "#plan", "Plan", "Plan mode for creating and executing multi-step plans"),
                Value(CopilotModes + "#autopilot", "Autopilot", "Autonomous mode that enables allow-all and runs until task completion without user interaction (experimental)"))
        },
        new JsonObject
        {
            ["type"] = "select",
            ["id"] = "allow_all",
            ["name"] = "Allow All",
            ["category"] = "permissions",
            ["description"] = "Controls whether Copilot prompts for approval before using tools, accessing paths, or fetching URLs.",
            ["currentValue"] = "off",
            ["options"] = new JsonArray(
                Value("on", "On", "Automatically approve all tool, path, and URL requests"),
                Value("off", "Off", "Require approval for tool, path, and URL requests"))
        });

    private JsonArray Options() => Offer == AcpOffer.Copilot ? CopilotOptions() : GenericOptions();

    private static JsonArray GenericOptions() => new(
        new JsonObject { ["id"] = "mode", ["name"] = "Mode", ["category"] = "mode", ["type"] = "select", ["currentValue"] = "auto", ["options"] = new JsonArray(Value("auto", "Auto", "Runs without asking"), Value("review", "Review", "Asks before it edits")) },
        new JsonObject
        {
            ["id"] = "model",
            ["name"] = "Model",
            ["category"] = "model",
            ["type"] = "select",
            ["currentValue"] = "m1",
            ["options"] = new JsonArray(
                new JsonObject { ["group"] = "fast", ["name"] = "Fast", ["options"] = new JsonArray(Value("m1", "Mini")) },
                new JsonObject { ["group"] = "smart", ["name"] = "Smart", ["options"] = new JsonArray(Value("m2", "Max", "The best one")) })
        },
        new JsonObject { ["id"] = "thought", ["name"] = "Thought level", ["category"] = "thought_level", ["type"] = "select", ["currentValue"] = "high", ["options"] = new JsonArray(Value("low", "Low"), Value("high", "High")) },
        new JsonObject { ["id"] = "verbose", ["name"] = "Verbose", ["type"] = "boolean", ["currentValue"] = false });

    private JsonObject NewSession(string id)
    {
        var result = new JsonObject { ["sessionId"] = id, ["_meta"] = SessionMeta?.DeepClone() };
        switch (Offer)
        {
            case AcpOffer.Modes:
                result["modes"] = new JsonObject
                {
                    ["currentModeId"] = "ask",
                    ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "ask", ["name"] = "Ask" }, new JsonObject { ["id"] = "code", ["name"] = "Code" })
                };
                break;
            case AcpOffer.Copilot:
                result["configOptions"] = configOptions.DeepClone();
                result["modes"] = new JsonObject
                {
                    ["currentModeId"] = CopilotModes + "#agent",
                    ["availableModes"] = new JsonArray(
                        new JsonObject { ["id"] = CopilotModes + "#agent", ["name"] = "Agent", ["description"] = "Default agent mode for conversational interactions" },
                        new JsonObject { ["id"] = CopilotModes + "#plan", ["name"] = "Plan", ["description"] = "Plan mode for creating and executing multi-step plans" },
                        new JsonObject { ["id"] = CopilotModes + "#autopilot", ["name"] = "Autopilot", ["description"] = "Autonomous mode that enables allow-all and runs until task completion without user interaction (experimental)" })
                };
                // Like the real CLI: the commands arrive after the answer, three times.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(30);
                    for (var round = 0; round < 3; round++)
                        await Update(id, new JsonObject
                        {
                            ["sessionUpdate"] = "available_commands_update",
                            ["availableCommands"] = new JsonArray(
                                new JsonObject { ["name"] = "plan", ["description"] = "Plan" },
                                new JsonObject { ["name"] = "allow-all", ["description"] = "Allow everything" },
                                new JsonObject { ["name"] = "model", ["description"] = "Choose a model" })
                        });
                });
                break;
            case AcpOffer.ConfigOptions: result["configOptions"] = configOptions.DeepClone(); break;
            case AcpOffer.Models:
                result["models"] = new JsonObject
                {
                    ["currentModelId"] = "m1",
                    ["availableModels"] = new JsonArray(new JsonObject { ["modelId"] = "m1", ["name"] = "Mini" }, new JsonObject { ["modelId"] = "m2", ["name"] = "Max", ["description"] = "The best one" })
                };
                break;
        }
        return result;
    }

    /// <summary>Changes the current value of an option and tells the client, as an agent does on its own.</summary>
    public async Task ChangeOptionAsync(string session, string configId, JsonNode value)
    {
        foreach (var option in configOptions.OfType<JsonObject>().Where(option => option["id"]!.GetValue<string>() == configId)) option["currentValue"] = value.DeepClone();
        await Update(session, new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = configOptions.DeepClone() });
    }

    public Task SetModeUpdateAsync(string session, string mode) => Update(session, new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = mode });

    private Task Update(string session, JsonObject update) =>
        connection.NotifyAsync("session/update", new JsonObject { ["sessionId"] = session, ["update"] = update });

    private JsonObject Capabilities()
    {
        var capabilities = new JsonObject();
        if (SystemPrompt) capabilities["systemPrompt"] = new JsonObject();
        if (Listed is not null) capabilities["list"] = new JsonObject();
        if (CanResume) capabilities["resume"] = new JsonObject();
        return capabilities;
    }

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private async Task<JsonNode?> HandleAsync(string method, JsonNode? parameters, CancellationToken ct)
    {
        lock (Methods) Methods.Add(method);
        if (method == FailMethod)
        {
            lock (Last) Last[method] = parameters;
            if (method == "session/load" && parameters?["sessionId"]?.GetValue<string>() is { } replaying)
                await Update(replaying, new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = Text("partial replay") });
            if (FailByExit)
            {
                await KillAsync();
                await Task.Delay(Timeout.Infinite, ct);
            }
            throw new AcpException(AcpException.Internal, "Internal error", FailData?.DeepClone());
        }
        if (method is "session/new" or "session/load" or "session/resume")
            CheckNames(method, parameters?["mcpServers"] as JsonArray ?? []);
        if (method is "session/new" or "session/load")
        {
            mcpServers = parameters?["mcpServers"]?.DeepClone() as JsonArray ?? [];
            if (McpFailsAs == "session" && McpConnect is { } connect && await connect(mcpServers) is { } words)
            {
                lock (Last) Last[method] = parameters;
                throw new AcpException(AcpException.Internal, "Internal error", new JsonObject { ["details"] = words });
            }
        }
        switch (method)
        {
            case "initialize" when Offer == AcpOffer.Copilot:
                ClientCapabilities = parameters?["clientCapabilities"] as JsonObject;
                return JsonNode.Parse("""
                    {"protocolVersion":1,"agentCapabilities":{"auth":{"logout":{}},"loadSession":true,"mcpCapabilities":{"http":true,"sse":true},"promptCapabilities":{"image":true,"audio":false,"embeddedContext":true},"sessionCapabilities":{"close":{},"list":{}}},
                    "agentInfo":{"name":"Copilot","title":"Copilot","version":"1.0.112"},
                    "authMethods":[{"id":"copilot-login","name":"Log in with Copilot CLI","description":"Run `copilot login` in the terminal","_meta":{"terminal-auth":{"command":"/path/copilot","args":["login"],"label":"Copilot Login"}}}]}
                    """);
            case "initialize":
                ClientCapabilities = parameters?["clientCapabilities"] as JsonObject;
                if (Account is { } starting)
                {
                    storedAtStart = starting.Stored;
                    Interlocked.Increment(ref starting.Starts);
                }
                return new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = LoadSession, ["promptCapabilities"] = new JsonObject { ["image"] = Image, ["embeddedContext"] = EmbeddedContext }, ["mcpCapabilities"] = new JsonObject { ["http"] = McpHttp, ["sse"] = McpSse }, ["sessionCapabilities"] = Capabilities(), ["auth"] = AuthStatus ? new JsonObject { ["status"] = new JsonObject() } : null, ["_meta"] = CapabilityMeta?.DeepClone() },
                    ["authMethods"] = TerminalType
                        ? new JsonArray(
                            new JsonObject { ["id"] = "term", ["name"] = "Sign in in a terminal", ["type"] = "terminal", ["args"] = new JsonArray("login", "--web"), ["env"] = new JsonObject { ["FAKE_LOGIN_MODE"] = "it's web" } },
                            new JsonObject { ["id"] = "agent-login", ["name"] = "Let the agent do it", ["type"] = "agent" })
                        : new JsonArray(new JsonObject { ["id"] = "login", ["name"] = "Log in", ["description"] = "Sign in with the agent's own flow." }),
                    ["agentInfo"] = new JsonObject { ["name"] = AgentName, ["title"] = "Fake agent", ["version"] = "1.0.0" }
                };
            case "authenticate":
                lock (Last) Last[method] = parameters;
                if (Account is { } account)
                {
                    Interlocked.Increment(ref account.Authenticates);
                    if (AuthenticateFails) throw new AcpException(AcpException.Internal, "Open " + SignInAddress + " to finish; token SENTINEL-TOKEN-7f3a was rejected");
                    void Done()
                    {
                        ownSignIn = true;
                        if (!PerConnection) account.Stored = true;
                    }
                    if (AuthenticateEarly) _ = account.Usable.Task.ContinueWith(_ => Done(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    else Done();
                }
                return new JsonObject();
            case "auth/status": return new JsonObject { ["accounts"] = new JsonArray(new JsonObject { ["label"] = "octocat" }, "second-account") };
            case "session/new" when AuthRequired && AuthRequiredOtherCode: throw new AcpException(AcpException.Internal, "Authentication is required before this operation can be performed.");
            case "session/new" when AuthRequired: throw new AcpException(AcpException.AuthRequired, "Authentication required");
            case "session/new" when !RefuseAtPrompt && !SignedIn: throw Refusal();
            case "session/new":
                lock (Last) Last[method] = parameters;
                return NewSession("sess-" + Interlocked.Increment(ref sessions));
            case "session/list" when Listed is not null:
                {
                    lock (Last) Last[method] = parameters;
                    var start = int.TryParse(parameters?["cursor"]?.GetValue<string>(), out var from) ? from : 0;
                    var page = Listed.Skip(start).Take(2).Select(item => new JsonObject { ["sessionId"] = item.Id, ["cwd"] = item.Cwd, ["title"] = item.Title, ["updatedAt"] = item.Updated });
                    var result = new JsonObject { ["sessions"] = new JsonArray(page.ToArray<JsonNode?>()) };
                    if (start + 2 < Listed.Count) result["nextCursor"] = (start + 2).ToString();
                    return result;
                }
            case "session/resume" when CanResume:
                lock (Last) Last[method] = parameters;
                return new JsonObject();
            case "session/load":
                {
                    lock (Last) Last[method] = parameters;
                    var id = parameters!["sessionId"]!.GetValue<string>();
                    await Update(id, new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = Text("earlier question") });
                    await Update(id, new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = Text("earlier answer") });
                    return new JsonObject { ["_meta"] = SessionMeta?.DeepClone(), ["modes"] = ModesOnLoad ? NewSession(id)["modes"]!.DeepClone() : null };
                }
            case "session/set_mode":
                lock (Last) Last[method] = parameters;
                if (Account?.HoldSetMode is { } hold)
                {
                    Account.SetModeHeld.TrySetResult();
                    await hold.Task.WaitAsync(ct);
                }
                if (Offer == AcpOffer.ConfigOptions) throw new AcpException(AcpException.MethodNotFound, "session/set_mode is not supported; use session/set_config_option with configId=\"mode\"");
                return new JsonObject();
            case "session/set_model":
                lock (Last) Last[method] = parameters;
                if (Offer != AcpOffer.Models) throw new AcpException(AcpException.MethodNotFound, "session/set_model is not supported");
                return new JsonObject();
            case "session/set_config_option":
                {
                    lock (Last) Last[method] = parameters;
                    var id = parameters!["configId"]!.GetValue<string>();
                    foreach (var option in configOptions.OfType<JsonObject>().Where(option => option["id"]!.GetValue<string>() == id)) option["currentValue"] = parameters["value"]!.DeepClone();
                    return new JsonObject { ["configOptions"] = configOptions.DeepClone() };
                }
            case "session/prompt" when !SignedIn: throw Refusal();
            case "session/prompt":
                lock (Last) Last[method] = parameters;
                return await PromptAsync(parameters!, ct);
            default: throw new AcpException(AcpException.MethodNotFound, "Unknown method " + method);
        }
    }

    private async Task<JsonNode?> PromptAsync(JsonNode parameters, CancellationToken ct)
    {
        var id = parameters["sessionId"]!.GetValue<string>();
        var text = string.Concat((parameters["prompt"] as JsonArray ?? []).Select(block => block?["text"]?.GetValue<string>()));
        JsonObject Stop(string reason) => new() { ["stopReason"] = reason };
        async Task Say(string message) => await Update(id, new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = Text(message) });
        if (McpFailsAs != "session" && McpConnect is { } connect && await connect(mcpServers) is { } refusal)
        {
            if (McpFailsAs == "prompt") throw new AcpException(AcpException.Internal, refusal);
            await Say(refusal);
            return Stop("end_turn");
        }
        var word = text.Split(' ', 2);
        switch (word[0])
        {
            case "hello":
                await Update(id, new JsonObject { ["sessionUpdate"] = "agent_thought_chunk", ["content"] = Text("Thinking.") });
                await Say("Hi ");
                await Say("there.");
                await Update(id, new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["title"] = "Edit a.txt", ["kind"] = "edit", ["status"] = "in_progress", ["locations"] = new JsonArray(new JsonObject { ["path"] = "a.txt" }) });
                await Update(id, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "t1",
                    ["status"] = "completed",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = "a.txt", ["oldText"] = "old", ["newText"] = "new" })
                });
                await Update(id, new JsonObject
                {
                    ["sessionUpdate"] = "plan",
                    ["entries"] = new JsonArray(new JsonObject { ["content"] = "Step one", ["priority"] = "high", ["status"] = "completed" })
                });
                return Stop("end_turn");
            case "ask":
                {
                    var reply = await connection.RequestAsync("session/request_permission", new JsonObject
                    {
                        ["sessionId"] = id,
                        ["toolCall"] = new JsonObject { ["toolCallId"] = "t2", ["title"] = "Run rm", ["kind"] = "execute", ["status"] = "pending" },
                        ["options"] = new JsonArray(
                            new JsonObject { ["optionId"] = "once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                            new JsonObject { ["optionId"] = "always", ["name"] = "Always allow", ["kind"] = "allow_always", ["_meta"] = AlwaysMeta?.DeepClone() },
                            new JsonObject { ["optionId"] = "no", ["name"] = "Reject", ["kind"] = "reject_once" })
                    }, ct);
                    var outcome = reply?["outcome"];
                    await Say("outcome " + (outcome?["outcome"]?.GetValue<string>() == "selected" ? outcome["optionId"]!.GetValue<string>() : "cancelled"));
                    return Stop("end_turn");
                }
            case "ask2" or "ask-always":
                {
                    var options = new[] { ("once", "Yes, once", "allow_once"), ("always", "Yes, always", "allow_always"), ("no", "No", "reject_once"), ("never", "Never", "reject_always") }
                        .Where(option => text == "ask2" || option.Item3.EndsWith("_always", StringComparison.Ordinal))
                        .Select(option => (JsonNode)new JsonObject { ["optionId"] = option.Item1, ["name"] = option.Item2, ["kind"] = option.Item3 }).ToArray();
                    var reply = await connection.RequestAsync("session/request_permission", new JsonObject
                    {
                        ["sessionId"] = id,
                        ["toolCall"] = new JsonObject
                        {
                            ["toolCallId"] = "t3",
                            ["title"] = "Create file",
                            ["kind"] = "edit",
                            ["status"] = "pending",
                            ["locations"] = new JsonArray(new JsonObject { ["path"] = "/work/a.txt", ["line"] = 3 }),
                            ["rawInput"] = new JsonObject { ["command"] = new JsonArray("echo", "hi"), ["file_path"] = "/work/a.txt" },
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = "/work/a.txt", ["oldText"] = null, ["newText"] = "one\ntwo" })
                        },
                        ["options"] = new JsonArray(options)
                    }, ct);
                    var outcome = reply?["outcome"];
                    await Say("outcome " + (outcome?["outcome"]?.GetValue<string>() == "selected" ? outcome["optionId"]!.GetValue<string>() : "cancelled"));
                    return Stop("end_turn");
                }
            case "read":
                {
                    try
                    {
                        var result = await connection.RequestAsync("fs/read_text_file", new JsonObject { ["sessionId"] = id, ["path"] = word[1] }, ct);
                        await Say("content " + result?["content"]?.GetValue<string>());
                    }
                    catch (AcpException error) { await Say("error " + error.Message); }
                    return Stop("end_turn");
                }
            case "write":
                {
                    try
                    {
                        await connection.RequestAsync("fs/write_text_file", new JsonObject { ["sessionId"] = id, ["path"] = word[1], ["content"] = "written" }, ct);
                        await Say("written");
                    }
                    catch (AcpException error) { await Say("error " + error.Message); }
                    return Stop("end_turn");
                }
            case "run":
                {
                    var created = await connection.RequestAsync("terminal/create", new JsonObject { ["sessionId"] = id, ["command"] = "echo", ["args"] = new JsonArray("hi") }, ct);
                    var terminal = created!["terminalId"]!.GetValue<string>();
                    var exit = await connection.RequestAsync("terminal/wait_for_exit", new JsonObject { ["sessionId"] = id, ["terminalId"] = terminal }, ct);
                    var output = await connection.RequestAsync("terminal/output", new JsonObject { ["sessionId"] = id, ["terminalId"] = terminal }, ct);
                    await connection.RequestAsync("terminal/release", new JsonObject { ["sessionId"] = id, ["terminalId"] = terminal }, ct);
                    await Say($"exit {exit?["exitCode"]} output {output?["output"]?.GetValue<string>()?.Trim()}");
                    return Stop("end_turn");
                }
            case "wait":
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (cancels) cancels[id] = cancelled;
                    await Say("working");
                    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    return Stop("cancelled");
                }
            case "wait-say" or "wait-error" or "wait-real":
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (cancels) cancels[id] = cancelled;
                    await Say("holding");
                    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    if (text == "wait-error") throw new AcpException(AcpException.Internal, "The request was canceled by the client.");
                    await Say(text == "wait-say" ? "\n\nThe request was canceled by the client." : "\n\nStopped before I edited a.txt.");
                    return Stop("cancelled");
                }
            default:
                await Say("echo " + text);
                return Stop("end_turn");
        }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}