using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

/// <summary>
/// The MCP servers a user adds for ACP agents, through the real chat host over a stand-in context and in-process fixture agents: the host
/// keeps them in plugin state and refuses invalid ones with the form's own sentences; a chat's <c>session/new</c> and <c>session/load</c>
/// carry tereditor's server, then each enabled server for that agent or for every agent whose form the agent declared (stdio always, HTTP
/// and SSE only when declared); a disabled, removed or other agent's server is not passed; the agent's support line ignores the user's
/// servers; the forms the agent took are recorded; and no env or header value reaches the log.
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