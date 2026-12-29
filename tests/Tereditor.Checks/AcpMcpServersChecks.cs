using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

/// <summary>
/// The MCP servers a user adds for ACP agents, through the real chat host over a stand-in context and in-process fixture agents: the host
/// keeps them in plugin state and refuses invalid ones with the form's own sentences; a chat's <c>session/new</c> and <c>session/load</c>
/// carry tereditor's server, then each enabled server for that agent or for every agent whose form the agent declared (stdio always, HTTP
/// and SSE only when declared); a disabled, removed or other agent's server is not passed; the agent's support line ignores the user's
/// servers; the forms the agent took are recorded; and no env or header value reaches the log. An agent whose child says it takes plain names
/// only (Antigravity) gets every other name rewritten and kept unique, at <c>session/new</c>, <c>load</c> and <c>resume</c>; a server any agent
/// still refuses is left out, and the chat names it.
/// </summary>
internal static class AcpMcpServersChecks
{
    private const string Secret = "sk-secret-env-123", HeaderSecret = "sk-secret-header-456";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("acp-mcp-servers: " + message);
    }

    private static Dictionary<string, object?> State() => new()
    {
        ["agents"] = new List<AcpAgentEntry> { new("fake", "Fake", "fake"), new("other", "Other", "other") }
    };

    private static string[] Names(JsonNode? servers) => [.. servers!.AsArray().Select(server => server!["name"]!.GetValue<string>())];

    private static JsonObject Server(JsonNode? servers, string name) => (JsonObject)servers!.AsArray().Single(server => server!["name"]!.GetValue<string>() == name)!;

    private static string Refusal(AcpChatHost host, AcpMcpServer server, string previous = "")
    {
        try { host.SaveMcpServer(new(server, previous)); }
        catch (ArgumentException error) { return error.Message; }
        return "";
    }

    internal static async Task Run(string root)
    {
        Directory.CreateDirectory(root);
        await HttpAgent(Path.Combine(root, "http")).WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine("PASS ACP MCP servers: stored in plugin state, passed in session/new and session/load by agent and form, disabled and removed ones left out, no value logged");
        await StdioOnlyAgent(Path.Combine(root, "stdio")).WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine("PASS ACP MCP servers: an agent that declares SSE but not HTTP gets the command and SSE servers, and its support line is unchanged");
        await PlainNamesAgent(Path.Combine(root, "plain-load"), load: true).WaitAsync(TimeSpan.FromSeconds(60));
        await PlainNamesAgent(Path.Combine(root, "plain-resume"), load: false).WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine("PASS ACP MCP servers: an agent that takes plain names only gets unique plain ones at session/new, load and resume; the user's names stay");
        await RefusedServer(Path.Combine(root, "refused")).WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine("PASS ACP MCP servers: a server the agent refuses is left out at session/new and load, the chat starts and names it");
        Blame();
        Rules();
        Console.WriteLine("PASS ACP MCP servers: names, forms and URLs are checked the same way by the form and the host");
    }

    private static async Task HttpAgent(string root)
    {
        var fixture = new AcpResumeChecks.Fixture(() => new AcpFakeAgent { McpHttp = true }, root, State());
        var host = fixture.Host;
        // Through the registered methods, as the Capabilities tab sends them.
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("files") { Command = "files-mcp", Args = ["--root", "."], Env = new Dictionary<string, string> { ["FILES_TOKEN"] = Secret } }));
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp", Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + HeaderSecret }, AgentId = "fake" }));
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("stream") { Transport = "sse", Url = "https://mcp.example.com/sse" }));
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("off") { Command = "off-mcp", Enabled = false, AgentId = "fake" }));
        var listed = await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("elsewhere") { Command = "other-mcp", AgentId = "other" }));
        Require(listed.Servers.Select(server => server.Name).SequenceEqual(["files", "remote", "stream", "off", "elsewhere"]), "The host keeps every server in the order added: " + string.Join(",", listed.Servers.Select(server => server.Name)));
        Require(fixture.Context.State["mcp-servers"] is List<AcpMcpServer> { Count: 5 }, "The servers live in the plugin's own state under the user's tereditor directory, not in the project.");
        var read = await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("fake"));
        Require(read.Servers.Count == 5 && read.Transports is { Count: 0 }, "The list method returns them, with what the agent took: nothing known before its first start.");

        await fixture.Open("chat", agent: "fake");
        var header = await fixture.Ready("chat", "the chat with user servers did not start");
        Require(header.Status == ChatStatus.Idle, "A chat with user servers starts.");
        var created = fixture.Last.Last["session/new"]!["mcpServers"];
        Require(Names(created).SequenceEqual(["tereditor", "files", "remote"]), "session/new carries tereditor's server, then the enabled servers for this agent or all agents whose form it takes: " + string.Join(",", Names(created)));
        var files = Server(created, "files");
        Require(files["type"] is null && files["command"]!.GetValue<string>() == "files-mcp" && files["args"]!.AsArray().Select(arg => arg!.GetValue<string>()).SequenceEqual(["--root", "."])
            && files["env"]!.AsArray().Single() is JsonObject { } variable && variable["name"]!.GetValue<string>() == "FILES_TOKEN" && variable["value"]!.GetValue<string>() == Secret,
            "A command server is ACP's stdio form with its arguments and its environment as name and value.");
        var remote = Server(created, "remote");
        Require(remote["type"]!.GetValue<string>() == "http" && remote["url"]!.GetValue<string>() == "https://mcp.example.com/mcp"
            && remote["headers"]!.AsArray().Single() is JsonObject { } headerPair && headerPair["name"]!.GetValue<string>() == "Authorization" && headerPair["value"]!.GetValue<string>() == "Bearer " + HeaderSecret,
            "An HTTP server goes to an agent that declared HTTP, with its headers as name and value.");
        Require(fixture.Entry.McpTransports.SequenceEqual(["stdio", "http"]) && fixture.Entry.TereditorSupport == "tools", "The host records the forms the agent takes; the support line counts only tereditor's own server.");
        Require((await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("fake"))).Transports!.SequenceEqual(["stdio", "http"])
            && (await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("nobody"))).Transports is null, "The list carries the forms the asked agent took, so a tab read before the chat is corrected.");
        lock (fixture.Context.Logged)
        {
            Require(fixture.Context.Logged.Any(line => line.Contains("stream", StringComparison.Ordinal)), "An SSE server the agent does not take is named in the log: " + string.Join(" | ", fixture.Context.Logged));
            Require(!fixture.Context.Logged.Any(line => line.Contains(Secret, StringComparison.Ordinal) || line.Contains(HeaderSecret, StringComparison.Ordinal)), "No env or header value reaches the log.");
        }

        // An edit (disable one, rename another) and a removal reach the next start of the same chat, which loads its stored session.
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(listed.Servers[0] with { Enabled = false }, "files"));
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(listed.Servers[3] with { Name = "on", Enabled = true }, "off"));
        var after = await fixture.Context.Call<AcpMcpServerList>("removeMcpServer", new AcpMcpRemoveParams("remote"));
        Require(after.Servers.Select(server => server.Name).SequenceEqual(["files", "stream", "on", "elsewhere"]) && !after.Servers[0].Enabled, "An edit replaces the server in place, a rename keeps its place, a removal takes it out.");
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the reopened chat did not start");
        Require(fixture.Last.Last.ContainsKey("session/load") && !fixture.Last.Last.ContainsKey("session/new"), "The reopened chat loads its stored session.");
        var loaded = fixture.Last.Last["session/load"]!["mcpServers"];
        Require(Names(loaded).SequenceEqual(["tereditor", "on"]), "session/load carries the servers as they are now: " + string.Join(",", Names(loaded)));
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));

        // The host refuses what the form refuses, and an agent that is not set up.
        Require(Refusal(host, new("tereditor") { Command = "x" }).Contains("tereditor's own server", StringComparison.Ordinal), "The name tereditor is refused.");
        Require(Refusal(host, new("STREAM") { Command = "x" }).StartsWith("Another MCP server", StringComparison.Ordinal), "A name already used, in any case, is refused.");
        Require(Refusal(host, new("ghost") { Command = "x", AgentId = "nobody" }).StartsWith("No such agent", StringComparison.Ordinal), "A server for an agent that is not set up is refused.");
        Require(Refusal(host, new("stream") { Transport = "sse", Url = "https://mcp.example.com/v2" }, "stream") == "", "Saving a server under its own name is an edit, not a clash.");

        // Removing an agent removes its own servers, so none is left that no tab shows; every agent's servers stay, and the name is free again.
        Require(Refusal(host, new("ELSEWHERE") { Command = "x" }).StartsWith("Another MCP server", StringComparison.Ordinal), "Another agent's server holds its name.");
        host.RemoveAgent("other");
        Require(host.ListMcpServers().Servers.Select(server => server.Name).SequenceEqual(["files", "stream", "on"]), "The removed agent's server is gone and the others stay: " + string.Join(",", host.ListMcpServers().Servers.Select(server => server.Name)));
        Require(Refusal(host, new("elsewhere") { Command = "x" }) == "", "Its name is free again.");
    }

    private static async Task StdioOnlyAgent(string root)
    {
        var state = State();
        state["mcp-servers"] = new List<AcpMcpServer>
        {
            new("files") { Command = "files-mcp" },
            new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp" },
            new("stream") { Transport = "sse", Url = "https://mcp.example.com/sse", AgentId = "fake" }
        };
        var fixture = new AcpResumeChecks.Fixture(() => new AcpFakeAgent { McpSse = true }, root, state);
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat of a stdio agent did not start");
        var names = Names(fixture.Last.Last["session/new"]!["mcpServers"]);
        Require(names.Where(name => name != "tereditor").SequenceEqual(["files", "stream"]), "An agent that declared SSE but not HTTP gets the command and SSE servers only: " + string.Join(",", names));
        Require(Server(fixture.Last.Last["session/new"]!["mcpServers"], "stream")["type"]!.GetValue<string>() == "sse", "An SSE server carries its type.");
        Require(fixture.Entry.McpTransports.SequenceEqual(["stdio", "sse"]), "The forms recorded are stdio and sse.");
        Require(fixture.Entry.TereditorSupport is "tools" or "none", "The support line still describes only tereditor's server: " + fixture.Entry.TereditorSupport);
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
    }

    private static Dictionary<string, object?> Dotted(params string[] names)
    {
        var state = State();
        state["mcp-servers"] = names.Select(name => new AcpMcpServer(name) { Command = "mcp" }).ToList();
        return state;
    }

    private static string[] Stored(AcpResumeChecks.Fixture fixture) => [.. fixture.Host.ListMcpServers().Servers.Select(server => server.Name)];

    private static async Task<string[]> Notices(AcpResumeChecks.Fixture fixture, string chat) =>
        [.. (await fixture.Snapshot(chat)).OfType<ChatItemPush>().Select(push => push.Item).OfType<ChatNoticeItem>().Select(notice => notice.Text)];

    private static async Task PlainNamesAgent(string root, bool load)
    {
        string[] configured = ["food.iaroslav.casa", "food_iaroslav:casa", "food_iaroslav_casa", "tereditor.", "Tereditor!", "файл", "ok-1"];
        var fixture = new AcpResumeChecks.Fixture(() => new AcpFakeAgent(loadSession: load) { AgentName = AntigravityProfile.AgentId, CanResume = !load, McpHttp = true, PlainNamesOnly = true }, root, Dotted(configured));
        fixture.Host.Children.Register(AntigravityProfile.Profile);

        await fixture.Open("chat", agent: "fake");
        var header = await fixture.Ready("chat", "the chat with dotted server names did not start");
        Require(header.Status == ChatStatus.Idle, "A chat with dotted server names starts: " + header.Error);
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
        var first = fixture.Last.SessionCalls.Single();
        Require(first.Method == "session/new", "One session/new, accepted at once: " + first.Method);
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the reopened chat did not start");
        var second = fixture.Last.SessionCalls.Single();
        Require(second.Method == (load ? "session/load" : "session/resume") && second.Names.SequenceEqual(first.Names), "The same names go to " + second.Method + ": " + string.Join(",", second.Names));
        Require(first.Names.Length == configured.Length + 1 && first.Names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == first.Names.Length
            && first.Names.All(name => name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-')), "Every name is plain and unique: " + string.Join(",", first.Names));
        Require(first.Names.SequenceEqual(["tereditor", "food_iaroslav_casa_2", "food_iaroslav_casa_3", "food_iaroslav_casa", "tereditor_", "Tereditor__2", "____", "ok-1"]),
            "A plain name keeps itself, the others get a number when taken: " + string.Join(",", first.Names));
        Require(Stored(fixture).SequenceEqual(configured), "The user's names are stored as they were.");
        Require(!(await Notices(fixture, "chat")).Any(text => text.Contains("did not accept", StringComparison.Ordinal)), "Nothing was left out.");
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
    }

    private static async Task RefusedServer(string root)
    {
        // No child says anything about this agent, so the names go as they are.
        var fixture = new AcpResumeChecks.Fixture(() => new AcpFakeAgent { PlainNamesOnly = true, RefusedName = "picky" }, root, Dotted("food.iaroslav.casa", "good", "picky"));
        await fixture.Open("chat", agent: "fake");
        var header = await fixture.Ready("chat", "the chat with a refused server did not start");
        Require(header.Status == ChatStatus.Idle, "A refused server does not stop the chat: " + header.Error);
        var calls = fixture.Last.SessionCalls;
        Require(calls.Count == 2 && calls[1].Names.Where(name => name != "tereditor").SequenceEqual(["good"]), "The second session/new leaves the refused servers out: " + string.Join(" / ", calls.Select(call => string.Join(",", call.Names))));
        Require((await Notices(fixture, "chat")).Contains("The agent did not accept the MCP servers 'food.iaroslav.casa', 'picky'. The chat started without them."), "The chat names them: " + string.Join(" | ", await Notices(fixture, "chat")));
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the reopened chat did not start");
        Require(fixture.Last.SessionCalls.Select(call => call.Method).SequenceEqual(["session/load", "session/load"]), "session/load is asked again the same way.");
        var replayed = (await fixture.Snapshot("chat")).OfType<ChatItemPush>().Count(push => push.Item is ChatUserItem);
        Require(replayed == 1, "The accepted load shows the conversation once: " + replayed);
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat"));
    }

    private static void Blame()
    {
        AcpMcpServer dotted = new("a.b") { Transport = "http", Url = "https://one.example/mcp" }, plain = new("a_b") { Transport = "http", Url = "https://two.example/mcp" }, field = new("loc") { Command = "x" };
        var names = new Dictionary<string, string> { ["a.b"] = "a_b_2", ["a_b"] = "a_b", ["loc"] = "loc" };
        Require(AcpMcpRefusal.Find("MCP server a_b_2 answered 401 Unauthorized", [dotted, plain], reply: false, names) == dotted
            && AcpMcpRefusal.Find("MCP server a_b answered 401 Unauthorized", [dotted, plain], reply: false, names) == plain, "A sign-in refusal that uses the sent name finds the right server.");
        static AcpException Invalid(string input) => new(AcpException.InvalidParams, "Invalid params", new JsonObject { ["errors"] = new JsonArray(new JsonObject { ["type"] = "string_pattern_mismatch", ["loc"] = new JsonArray("loc"), ["input"] = input }) });
        Require(AcpMcpRefusal.NotAccepted(Invalid("a_b_2"), [dotted, plain, field], names).SequenceEqual([dotted]), "Only the named server is blamed, never one called like a field of the error.");
        Require(AcpMcpRefusal.NotAccepted(Invalid("something else"), [dotted, plain, field], names).Count == 0, "A refusal that names no server blames none.");
        Require(AcpMcpRefusal.NotAccepted(new(AcpException.Internal, "a_b failed"), [plain], names).Count == 0, "Only invalid params blames a server.");
        Require(AcpMcpRefusal.NotAccepted(new(AcpException.InvalidParams, "a_b: 401 Unauthorized"), [plain], names).Count == 0, "A sign-in refusal is left to the sign-in card.");
    }

    private static void Rules()
    {
        IReadOnlyList<AcpMcpServer> all = [new("git") { Command = "uvx" }];
        Require(AcpMcpRules.Problem(new("") { Command = "x" }, "", all) == "A name is needed.", "A name is needed.");
        Require(AcpMcpRules.Problem(new("my server") { Command = "x" }, "", all)!.Contains("spaces", StringComparison.Ordinal), "A name has no spaces.");
        Require(AcpMcpRules.Problem(new("Git") { Command = "x" }, "", all)!.StartsWith("Another", StringComparison.Ordinal) && AcpMcpRules.Problem(new("Git") { Command = "x" }, "git", all) is null, "Names are unique ignoring case, except the server being edited.");
        Require(AcpMcpRules.Problem(new("a"), "", all) == "A command is needed.", "A command server needs a command.");
        Require(AcpMcpRules.Problem(new("a") { Transport = "http", Url = "mcp.example.com" }, "", all)!.StartsWith("A full URL", StringComparison.Ordinal)
            && AcpMcpRules.Problem(new("a") { Transport = "sse", Url = "ftp://example.com" }, "", all) is not null
            && AcpMcpRules.Problem(new("a") { Transport = "http", Url = "http://127.0.0.1:8080/mcp" }, "", all) is null, "A remote server needs a full http or https URL.");
        Require(AcpMcpRules.Problem(new("a") { Transport = "ws", Url = "https://x" }, "", all) is not null, "An unknown form is refused.");
        Require(AcpMcpRules.Takes([], "http") && AcpMcpRules.Takes(["stdio"], "stdio") && !AcpMcpRules.Takes(["stdio"], "sse") && AcpMcpRules.Takes(["stdio", "sse"], "sse"),
            "Before the first start every form may be taken; afterward HTTP and SSE only when the agent declared them.");
    }
}