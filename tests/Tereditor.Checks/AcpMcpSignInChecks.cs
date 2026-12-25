using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The OAuth sign-in of a remote MCP server, through the real chat host, a fixture agent that connects to the servers it is given, and an OAuth
/// server on loopback (<see cref="FakeOAuthServer"/>). An HTTP GET of the authorize address stands in for the browser.
/// </summary>
internal static class AcpMcpSignInChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("acp-mcp-sign-in: " + message);
    }

    private static readonly HttpClient Browser = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

    internal static async Task Run(string root)
    {
        Directory.CreateDirectory(root);
        async Task Case(string name, Func<string, Task> run)
        {
            try { await run(Path.Combine(root, name.Replace(' ', '-'))).WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TimeoutException) { throw new InvalidOperationException("acp-mcp-sign-in: the case '" + name + "' did not finish in a minute."); }
            Console.WriteLine("PASS ACP MCP sign-in: " + name);
        }
        Addresses();
        Words();
        await Case("a refused reply signs in and continues", RefusedReply);
        await Case("a refused session signs in and continues", RefusedSession);
        await Case("a refused prompt goes on without the server", RefusedPrompt);
        await Case("a false alarm keeps the reply", FalseAlarm);
        await Case("the callback takes one exact answer", Callback);
        await Case("refused answers", RefusedAnswers);
        await Case("refresh", Refresh);
        await Case("an ended token", EndedToken);
        await Case("sign out and changed servers", SignOut);
        await Case("refused documents", RefusedDocuments);
        await Case("cancel and time limit", CancelAndLimit);
        await Case("servers without a sign-in", NoSignIn);
    }

    private static AcpResumeChecks.Fixture Fixture(string root, FakeOAuthServer server, string failsAs = "session", Func<DateTimeOffset>? clock = null, TimeSpan? limit = null, AcpMcpServer? pauli = null, Func<JsonArray, Task<string?>>? connect = null) =>
        new(() => new AcpFakeAgent { McpHttp = true, McpFailsAs = failsAs, McpConnect = connect ?? ConnectAsync }, root, new()
        {
            ["agents"] = new List<AcpAgentEntry> { new("fake", "Fake", "fake"), new("other", "Other", "other") },
            ["mcp-servers"] = new List<AcpMcpServer> { pauli ?? new("pauli") { Transport = "http", Url = server.Mcp, AgentId = "fake" } }
        }, clock: clock, browserLimit: limit);

    // What an agent does with the servers it is given, in the words of the user's report.
    private static async Task<string?> ConnectAsync(JsonArray servers)
    {
        foreach (var server in servers.OfType<JsonObject>().Where(server => server["name"]!.GetValue<string>() != "tereditor"))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server["url"]!.GetValue<string>()) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            foreach (var header in server["headers"]!.AsArray()) request.Headers.TryAddWithoutValidation(header!["name"]!.GetValue<string>(), header["value"]!.GetValue<string>());
            using var response = await Browser.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return $"The MCP server '{server["name"]}' failed to initialize: calling \"initialize\": sending \"initialize\": Unauthorized. Fix the MCP server, or remove it from your configuration and start a new session, to continue.";
        }
        return null;
    }

    private static async Task<AcpMcpSignIn?> SignIn(AcpResumeChecks.Fixture fixture, string name = "pauli") =>
        (await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("fake"))).SignIns.GetValueOrDefault(name);

    private static Task Reaches(AcpResumeChecks.Fixture fixture, string? state, string why) =>
        AcpResumeChecks.Until(async () => (await SignIn(fixture))?.State == state, "acp-mcp-sign-in: " + why);

    private static async Task<string> Start(AcpResumeChecks.Fixture fixture) => (await fixture.Context.Call<AcpMcpSignInStart>("startMcpSignIn", new AcpMcpSignInParams("pauli"))).Url;

    // The browser: the sign-in page, then the address it sends the user back to.
    private static async Task<Uri> Allow(string authorize)
    {
        using var page = await Browser.GetAsync(authorize);
        Require(page.StatusCode == HttpStatusCode.Redirect, "The authorize address is one the service accepts: " + (int)page.StatusCode + " " + await page.Content.ReadAsStringAsync());
        return page.Headers.Location!;
    }

    private static async Task<HttpStatusCode> Return(Uri callback)
    {
        using var page = await Browser.GetAsync(callback);
        return page.StatusCode;
    }

    private static async Task SignInFully(AcpResumeChecks.Fixture fixture)
    {
        Require(await Return(await Allow(await Start(fixture))) == HttpStatusCode.OK, "The browser is told that it worked.");
        await Reaches(fixture, AcpMcpSignIn.SignedIn, "the sign-in did not finish");
    }

    private static async Task<IReadOnlyList<ChatItem>> Items(AcpResumeChecks.Fixture fixture, string chat) =>
        [.. (await fixture.Snapshot(chat)).OfType<ChatItemPush>().Select(push => push.Item)];

    private static async Task<ChatNoticeItem> Card(AcpResumeChecks.Fixture fixture, string chat, string text)
    {
        ChatNoticeItem? card = null;
        await AcpResumeChecks.Until(async () => (card = (await Items(fixture, chat)).OfType<ChatNoticeItem>().LastOrDefault(item => item.Text.StartsWith(text, StringComparison.Ordinal))) is not null, "acp-mcp-sign-in: no card says: " + text);
        return card!;
    }

    private static string? Bearer(JsonNode? servers)
    {
        var headers = servers!.AsArray().Single(server => server!["name"]!.GetValue<string>() == "pauli")!["headers"]!.AsArray();
        return headers.SingleOrDefault()?["value"]!.GetValue<string>();
    }

    private static JsonNode? Given(AcpResumeChecks.Fixture fixture)
    {
        var last = fixture.Last.Last;
        lock (last) return (last.GetValueOrDefault("session/new") ?? last.GetValueOrDefault("session/load"))!["mcpServers"];
    }

    private static string[] TokenFiles(string root) => Directory.Exists(Path.Combine(root, "state", "providers", "mcp")) ? Directory.GetFiles(Path.Combine(root, "state", "providers", "mcp")) : [];

    // No token, code or verifier anywhere but the one secret file: not in the plugin's state, the log, the chat, or any other file.
    private static async Task NothingLeaks(AcpResumeChecks.Fixture fixture, FakeOAuthServer server, string root, params string[] chats)
    {
        var places = new Dictionary<string, string> { ["the log"] = fixture.Context.LogText, ["the list"] = JsonSerializer.Serialize(await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("fake"))) };
        foreach (var (name, value) in fixture.Context.State) places["the state " + name] = JsonSerializer.Serialize(value, value!.GetType());
        foreach (var chat in chats) places["the chat " + chat] = JsonSerializer.Serialize((await fixture.Snapshot(chat)).Select(push => JsonSerializer.Serialize(push, push.GetType())));
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Except(TokenFiles(root))) places[file] = File.ReadAllText(file);
        string[] secrets = [.. server.Secrets];
        Require(secrets.Length > 3, "The check has secrets to look for.");
        foreach (var (place, text) in places) Require(!secrets.Any(secret => text.Contains(secret, StringComparison.Ordinal)), "A token, code or verifier is in " + place + ".");
        Require(!server.Requests.Any(request => secrets.Where(secret => !secret.StartsWith("code", StringComparison.Ordinal)).Any(secret => request.Query.Values.Contains(secret))), "No token is in an address.");
    }

    private static async Task RefusedReply(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server, "reply");
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat did not start");
        Require(server.Requests.Count == 0 && await SignIn(fixture) is null, "Opening a chat asks the server nothing.");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat", "hello"));
        var card = await Card(fixture, "chat", "The MCP server 'pauli' needs you to sign in.");
        Require(card.Requests.Select(request => request.Label).SequenceEqual(["Sign in…", "Try again"]) && AcpChatSignIn.Decode(card.Requests[0].Request) is { Kind: AcpChatSignIn.McpKind, Value: "pauli", ChatId: "chat" },
            "The card has Sign in… for that server, and Try again.");
        Require(!await fixture.Said("chat", "failed to initialize"), "The agent's own error is not shown.");
        Require((await SignIn(fixture))?.State == AcpMcpSignIn.Needed, "The server's row says it needs a sign-in.");
        Require(server.Count("/register") == 0 && server.Count("/authorize") == 0 && server.Count("/meta/mcp") == 0, "Nothing of a sign-in runs before the user's click.");

        var url = await Start(fixture);
        var query = FakeOAuthServer.Form(new Uri(url).Query.TrimStart('?'));
        Require(url.StartsWith(server.Origin + "/authorize?", StringComparison.Ordinal) && query["redirect_uri"].StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && query["state"].Length >= 43 && query["code_challenge"].Length == 43,
            "The address holds the loopback redirect, a random state and the PKCE challenge: " + url);
        Require((await SignIn(fixture))?.State == AcpMcpSignIn.Waiting && server.Count("/authorize") == 0, "The host waits for the browser and opens nothing itself.");
        Require(await Return(await Allow(url)) == HttpStatusCode.OK, "The browser is told that it worked.");

        await AcpResumeChecks.Until(() => fixture.Said("chat", "Hi there."), "acp-mcp-sign-in: the chat did not continue by itself after the sign-in");
        Require((await SignIn(fixture))?.State == AcpMcpSignIn.SignedIn && fixture.Started == 2, "The server is signed in and the agent started again.");
        Require(fixture.Last.Last.ContainsKey("session/new") && !fixture.Last.Last.ContainsKey("session/load"), "A session whose first prompt was refused is not opened again: the prompt starts a new one.");
        Require(Bearer(Given(fixture)) == "Bearer " + server.Fresh(), "The agent gets the token as an Authorization header.");
        Require((await Items(fixture, "chat")).OfType<ChatUserItem>().Count() == 1, "The refused message is sent again, not shown again.");
        Require(fixture.Entry.TereditorSupport == "tools", "The support line is unchanged.");
        await NothingLeaks(fixture, server, root, "chat");
        Require(TokenFiles(root) is [var file] && (OperatingSystem.IsWindows() || File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite)
            && File.GetUnixFileMode(Path.GetDirectoryName(file)!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)), "One file, in the secret storage, that only the owner can read.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task RefusedSession(string root)
    {
        // No resource_metadata in the challenge: the well-known place for the server's path is asked. The scopes then come from the document.
        using var server = new FakeOAuthServer { NamesMetadata = false, Edit = (kind, document) => { if (kind == "resource") document["scopes_supported"] = new JsonArray("files:read"); } };
        var fixture = Fixture(root, server);
        await fixture.Open("chat", agent: "fake");
        var header = await fixture.Ready("chat", "the chat did not end its start");
        Require(header is { Status: ChatStatus.Failed, Error: "The MCP server 'pauli' needs you to sign in.", ErrorDetail: null }, "The failed start names the server in plain words: " + header.Error + " " + header.ErrorDetail);
        await Card(fixture, "chat", "The MCP server 'pauli' needs you to sign in.");
        Require((await fixture.Context.Call<AcpAgentList>("agents", new AcpNoParams())).Problems["fake"].EndsWith("needs you to sign in.", StringComparison.Ordinal), "The agent's own list says the same.");
        await SignInFully(fixture);
        await AcpResumeChecks.Until(async () => (await fixture.Snapshot("chat")).OfType<ChatHeaderPush>().Last().Header.Status == ChatStatus.Idle, "acp-mcp-sign-in: the chat did not start after the sign-in");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat", "hello"));
        await AcpResumeChecks.Until(() => fixture.Said("chat", "Hi there."), "acp-mcp-sign-in: the chat does not work after the sign-in");
        await NothingLeaks(fixture, server, root, "chat");
        await fixture.Host.DisposeAsync();
    }

    private static async Task RefusedPrompt(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server, "prompt");
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat did not start");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat", "hello"));
        var card = await Card(fixture, "chat", "The MCP server 'pauli' needs you to sign in.");
        Require(!await fixture.Said("chat", "Unauthorized") && !(await Items(fixture, "chat")).OfType<ChatNoticeItem>().Any(item => item.Detail?.Contains("Unauthorized", StringComparison.Ordinal) == true), "The agent's own error is not shown.");
        var stored = (await fixture.Context.Call<AcpMcpServerList>("mcpServers", new AcpMcpListParams("fake"))).Servers[0];
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(stored with { Enabled = false }, "pauli"));
        var again = AcpChatSignIn.Decode(card.Requests[1].Request)!;
        Require(again.Kind == AcpChatSignIn.RetryKind, "The second button is Try again.");
        await fixture.Context.Call<Ack>("chatSignIn", new AcpChatSignInParams(again.WorkspaceId, again.ChatId, again.Value));
        await AcpResumeChecks.Until(() => fixture.Said("chat", "Hi there."), "acp-mcp-sign-in: Try again does not go on without the server");
        await fixture.Host.DisposeAsync();
    }

    private static async Task FalseAlarm(string root)
    {
        using var server = new FakeOAuthServer { Open = true };
        const string Words = "The MCP server 'pauli' said Unauthorized once, but that is over.";
        var fixture = Fixture(root, server, "reply", connect: _ => Task.FromResult<string?>(Words));
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat did not start");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat", "hello"));
        await AcpResumeChecks.Until(async () => server.Count("/mcp") == 1 && (await fixture.Snapshot("chat")).OfType<ChatHeaderPush>().Last().Header.Status == ChatStatus.Idle, "acp-mcp-sign-in: the turn did not end");
        Require(await fixture.Said("chat", Words) && !(await Items(fixture, "chat")).OfType<ChatNoticeItem>().Any() && await SignIn(fixture) is null, "A server that lets tereditor in leaves the agent's reply alone.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task Callback(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server);
        var callback = await Allow(await Start(fixture));
        // A browser's spare connection, its icon, another path, method and host name: none of them is the answer.
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, callback.Port);
        Require(await Return(new Uri(callback, "/favicon.ico")) == HttpStatusCode.NotFound && await Return(new Uri(callback, "/callback/" + callback.Query)) == HttpStatusCode.NotFound, "Another path is not the callback.");
        using (var post = await Browser.PostAsync(callback, new StringContent(""))) Require(post.StatusCode == HttpStatusCode.NotFound, "Another method is not the callback.");
        using (var renamed = new HttpRequestMessage(HttpMethod.Get, callback))
        {
            renamed.Headers.Host = "rebound.example:" + callback.Port;
            using var refused = await Browser.SendAsync(renamed);
            Require(refused.StatusCode == HttpStatusCode.NotFound, "Another host name is not the callback.");
        }
        Require((await SignIn(fixture))?.State == AcpMcpSignIn.Waiting && server.Count("/token") == 0, "The sign-in still waits.");
        using (var page = await Browser.GetAsync(callback))
        {
            var text = await page.Content.ReadAsStringAsync();
            Require(page.StatusCode == HttpStatusCode.OK && page.Headers.CacheControl is { NoStore: true } && !server.Secrets.Any(text.Contains), "The page is fixed text and is not kept.");
        }
        await Reaches(fixture, AcpMcpSignIn.SignedIn, "the sign-in did not finish");
        await Closed(callback, "The port is closed after the answer.");
        // Only loopback listens: the port is not open on any other address of this computer.
        using var listener = new McpCallbackListener();
        Require(new Uri(listener.RedirectUri) is { Host: "127.0.0.1", AbsolutePath: "/callback" }, "The redirect address is 127.0.0.1.");
        var port = new Uri(listener.RedirectUri).Port;
        Require(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(end => end.Port == port).All(end => IPAddress.IsLoopback(end.Address)), "The port listens on loopback only.");
        Require(McpCallbackListener.Query("state=a&state=b") is null && McpCallbackListener.Query("state=a%20b&code=c")!["state"] == "a b", "A repeated parameter makes the answer unusable.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task Closed(Uri callback, string why)
    {
        using var client = new TcpClient();
        try { await client.ConnectAsync(IPAddress.Loopback, callback.Port); }
        catch (SocketException) { return; }
        throw new InvalidOperationException("acp-mcp-sign-in: " + why);
    }

    private static async Task RefusedAnswers(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server);
        async Task Refused(Func<string, string> change, string expected, string why)
        {
            var callback = await Allow(await Start(fixture));
            Require(await Return(new Uri(change(callback.AbsoluteUri))) == HttpStatusCode.BadRequest, why + " The browser is told so.");
            await AcpResumeChecks.Until(async () => (await SignIn(fixture)) is { State: AcpMcpSignIn.Needed } state && state.Message.Contains(expected, StringComparison.Ordinal), "acp-mcp-sign-in: " + why + " " + (await SignIn(fixture))?.Message);
            await Closed(callback, "The port is closed after a refused answer.");
        }
        await Refused(url => url.Replace("state=", "state=x"), "does not belong to this sign-in", "A wrong state is refused.");
        await Refused(url => url.Replace("state=", "other="), "does not belong to this sign-in", "A missing state is refused.");
        await Refused(url => url + "&state=again", "does not belong to this sign-in", "A repeated state is refused.");
        await Refused(url => url.Replace("tenant", "tenant2"), "another sign-in service", "Another issuer is refused.");
        await Refused(url => url.Replace("iss=", "was="), "another sign-in service", "A missing issuer is refused when the service says it sends one.");
        await Refused(url => url.Replace("code=", "error=access_denied&was="), "was not allowed", "A user who says no is told so.");
        await Refused(url => url.Replace("code=", "error=%3Cscript%3E&was="), "reported a problem.", "Text from the address is not repeated.");
        Require(server.Count("/token") == 0 && TokenFiles(root).Length == 0, "No refused answer reaches the token service or the storage.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task Refresh(string root)
    {
        using var server = new FakeOAuthServer();
        var now = DateTimeOffset.UtcNow;
        var fixture = Fixture(root, server, clock: () => now);
        await SignInFully(fixture);
        var first = server.Fresh();
        await fixture.Open("one", agent: "fake");
        await fixture.Ready("one", "the first chat did not start");
        Require(server.Count("/token") == 1 && Bearer(Given(fixture)) == "Bearer " + first, "A new token is used as it is.");

        // Past half of its life: two chats that start together renew it once, and both get the new one.
        now += TimeSpan.FromMinutes(31);
        server.DropAccess();
        await Task.WhenAll(fixture.Open("two", agent: "fake"), fixture.Open("three", agent: "fake"));
        Require((await fixture.Ready("two", "the second chat did not start")).Status == ChatStatus.Idle && (await fixture.Ready("three", "the third chat did not start")).Status == ChatStatus.Idle, "Chats start with the renewed token.");
        Require(server.Count("/token") == 2 && server.Fresh() != first && fixture.Agents.Skip(1).All(agent => Bearer(agent.Last["session/new"]!["mcpServers"]) == "Bearer " + server.Fresh()), "One refresh serves both chats.");
        Require(TokenFiles(root).Length == 1 && File.ReadAllText(TokenFiles(root)[0]).Contains(server.Fresh(), StringComparison.Ordinal), "The renewed token is stored.");
        await NothingLeaks(fixture, server, root, "one", "two", "three");

        // The service ended the sign-in: the tokens go, the row and the chat say so.
        now += TimeSpan.FromMinutes(31);
        server.DropAccess();
        server.RefuseRefresh = true;
        await fixture.Open("four", agent: "fake");
        Require((await fixture.Ready("four", "the fourth chat did not end its start")).Error == "The MCP server 'pauli' needs you to sign in.", "A sign-in that ended is asked for again.");
        Require(await SignIn(fixture) is { State: AcpMcpSignIn.Needed } && TokenFiles(root).Length == 0 && Bearer(Given(fixture)) is null, "The refused tokens are deleted and not sent.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task EndedToken(string root)
    {
        // The token should still be good, but the server refuses it, as it does in a chat that outlived its token.
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server, "reply");
        await SignInFully(fixture);
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat did not start");
        server.DropAccess();
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat", "hello"));
        var card = await Card(fixture, "chat", "The sign-in to the MCP server 'pauli' was too old. tereditor renewed it.");
        Require(card.Requests.Select(request => request.Label).SequenceEqual(["Try again"]), "A renewed sign-in needs no browser.");
        await fixture.Context.Call<Ack>("chatSignIn", new AcpChatSignInParams("ws", "chat", ""));
        await AcpResumeChecks.Until(() => fixture.Said("chat", "Hi there."), "acp-mcp-sign-in: the chat did not go on with the renewed token");
        await NothingLeaks(fixture, server, root, "chat");
        await fixture.Host.DisposeAsync();
    }

    private static async Task SignOut(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(root, server, connect: _ => Task.FromResult<string?>(null));
        await SignInFully(fixture);
        var after = await fixture.Context.Call<AcpMcpServerList>("signOutMcp", new AcpMcpSignInParams("pauli"));
        Require(after.SignIns.Count == 0 && TokenFiles(root).Length == 0, "Sign out deletes the tokens.");
        await fixture.Open("chat", agent: "fake");
        await fixture.Ready("chat", "the chat did not start");
        Require(Bearer(Given(fixture)) is null, "A chat after the sign-out gets no token.");

        async Task Dropped(Func<Task> change, string why)
        {
            await SignInFully(fixture);
            Require(TokenFiles(root).Length == 1, "The sign-in is stored.");
            await change();
            Require(TokenFiles(root).Length == 0, why);
        }
        var stored = fixture.Host.ListMcpServers().Servers[0];
        async Task Save(AcpMcpServer server, string previous) => await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(server, previous));
        await Dropped(async () =>
        {
            await Save(stored with { Url = server.Origin + "/other" }, "pauli");
            await fixture.Open("moved", agent: "fake");
            await fixture.Ready("moved", "the chat did not start");
            Require(Bearer(Given(fixture)) is null, "A server at another address never gets the old token.");
        }, "Another address deletes the tokens of the old one.");
        await Save(stored, "pauli");
        await Dropped(() => Save(stored with { Headers = new Dictionary<string, string> { ["authorization"] = "Basic mine" } }, "pauli"), "The user's own Authorization header ends the sign-in.");
        await fixture.Open("own", agent: "fake");
        await fixture.Ready("own", "the chat did not start");
        Require(Bearer(Given(fixture)) == "Basic mine", "The user's own header goes out, and only that.");
        await Save(stored, "pauli");
        await SignInFully(fixture);
        await Save(stored with { Name = "renamed", Enabled = false }, "pauli");
        Require(TokenFiles(root).Length == 1 && (await SignIn(fixture, "renamed"))?.State == AcpMcpSignIn.SignedIn, "Another name, or turning the server off, keeps the sign-in.");
        await fixture.Context.Call<AcpMcpServerList>("removeMcpServer", new AcpMcpRemoveParams("renamed"));
        Require(TokenFiles(root).Length == 0, "Removing the server deletes its tokens.");
        await Save(stored, "");
        await Dropped(async () => await fixture.Context.Call<AcpAgentList>("removeAgent", new AcpChooseParams("ws", "", "fake")), "Removing the agent deletes the tokens of its servers.");
        await fixture.Host.DisposeAsync();
    }

    private static async Task RefusedDocuments(string root)
    {
        var at = 0;
        async Task Refused(FakeOAuthServer server, string expected, string why, string? untouched = null)
        {
            using var _ = server;
            var fixture = Fixture(Path.Combine(root, (at++).ToString()), server);
            var message = "";
            try { await Start(fixture); }
            catch (McpSignInException error) { message = error.Message; }
            Require(message.Contains(expected, StringComparison.Ordinal), why + " Said: " + message);
            Require(await SignIn(fixture) is { State: AcpMcpSignIn.Needed } state && state.Message == message, "The row keeps the reason. " + why);
            Require(untouched is null || server.Count(untouched) == 0, why + " Yet " + untouched + " was asked.");
            await fixture.Host.DisposeAsync();
        }
        FakeOAuthServer Edited(string kind, string key, JsonNode? value) => new() { Edit = (which, document) => { if (which == kind) document[key] = value?.DeepClone(); } };
        FakeOAuthServer Answered(string path, FakeOAuthServer.Reply reply) => new() { Override = request => request.Path == path ? reply : null };

        await Refused(Answered("/mcp", new(401, Challenge: "Bearer resource_metadata=\"http://localhost:1/meta\"")), "on another site", "Metadata of another origin is not read.");
        await Refused(Answered("/mcp", new(401, Challenge: "Bearer resource_metadata=\"file:///etc/passwd\"")), "no usable address", "A file address is not read.");
        await Refused(Edited("resource", "resource", "https://mcp.example.com/mcp"), "for another server", "A document for another server is not used.");
        await Refused(Edited("resource", "authorization_servers", new JsonArray("http://auth.example.com")), "does not use https", "A sign-in service without https is not used.");
        await Refused(Edited("issuer", "issuer", "https://honest.example"), "under another name", "A document that speaks for another issuer is not used.", "/register");
        await Refused(Edited("issuer", "code_challenge_methods_supported", null), "PKCE", "A service that does not say it takes PKCE is not used.", "/register");
        await Refused(Edited("issuer", "code_challenge_methods_supported", new JsonArray("plain")), "PKCE", "Plain PKCE is not used.", "/register");
        await Refused(Edited("issuer", "authorization_endpoint", "http://auth.example.com/authorize"), "does not use https", "A sign-in page without https is not opened.", "/register");
        await Refused(Edited("issuer", "authorization_endpoint", "javascript:alert(1)"), "no usable address", "A script is not opened.", "/register");
        await Refused(Edited("issuer", "authorization_endpoint", "vscode://open/x"), "does not use https", "Another app is not opened.", "/register");
        await Refused(Edited("issuer", "token_endpoint", "http://auth.example.com/token"), "does not use https", "A token service without https is not used.", "/register");
        await Refused(Edited("issuer", "registration_endpoint", null), "register themselves", "A service without registration is named as the reason.");
        await Refused(Answered("/meta/mcp", new(200, new string(' ', 300_000))), "too large", "An answer that is too large is dropped.");
        await Refused(Answered("/meta/mcp", new(200, """{"resource":"a","resource":"b"}""")), "does not say where", "A document that names a field twice is not used.");
        await Refused(Answered("/meta/mcp", new(302, Location: "/.well-known/oauth-protected-resource/mcp")), "does not say where", "A redirect is not followed.", "/.well-known/oauth-protected-resource/mcp");
        await Refused(Answered("/register", new(400, """{"error":"invalid_redirect_uri","error_description":"SENTINEL"}""")), "invalid_redirect_uri)", "A refused registration gives its short reason.");
        await Refused(Answered("/mcp", new(500)), "status 500", "A server that fails is not taken for one that asks for a sign-in.");
    }

    // The one rule every address passes. Nothing here opens a connection.
    private static void Addresses()
    {
        static bool Passes(string address, bool local)
        {
            try { McpOAuth.Endpoint(address, local, "x"); return true; }
            catch (McpSignInException) { return false; }
        }
        Require(Passes("https://auth.example.com/a?b=c", false) && Passes("http://127.0.0.1:5/a", true) && Passes("http://[::1]:5/a", true) && Passes("http://localhost/a", true), "https passes, and http on this computer for a server on this computer.");
        Require(!Passes("http://127.0.0.1:5/a", false) && !Passes("http://localhost/a", false), "A server on the web cannot name a local service.");
        foreach (var address in new[] { "http://127.0.0.1.example.com/a", "http://localhost.example.com/", "http://10.0.0.1/", "http://auth.example.com/", "ftp://127.0.0.1/", "file:///etc/passwd", "javascript:alert(1)", "tereditor://x", "/relative", "", "https://user:pass@auth.example.com/", "https://auth.example.com/#x" })
            Require(!Passes(address, true), "Not an address for a sign-in: " + address);
        Console.WriteLine("PASS ACP MCP sign-in: only https addresses pass, and plain http only between loopback addresses");
    }

    private static void Words()
    {
        IReadOnlyList<AcpMcpServer> servers = [new("pauli") { Transport = "http", Url = "https://app.pauli.example/mcp" }, new("git") { Transport = "http", Url = "https://git.example/mcp" }];
        string? Found(string text, bool reply) => AcpMcpRefusal.Find(text, servers, reply)?.Name;
        Require(Found("The MCP server 'pauli' failed to initialize: calling \"initialize\": sending \"initialize\": Unauthorized. Fix the MCP server.", true) == "pauli", "Antigravity's words name the server.");
        Require(Found("mcp https://git.example/mcp: HTTP 401", false) == "git", "A server is known by its address too.");
        Require(Found("The MCP server 'pauli-two' failed: Unauthorized", true) is null && Found("The MCP server 'pauli' failed: connection refused", true) is null && Found("Unauthorized", false) is null, "Another server, another failure or no server is not a sign-in.");
        Require(Found("The MCP server 'pauli' is Unauthorized. " + new string('x', 1000), true) is null && Found("pauli: Unauthorized", true) is null, "A long reply, or one that is not about MCP, is an answer.");
        Require(AcpMcpRefusal.Find("MCP startup failed: 401", [servers[0]], false)?.Name == "pauli", "An error about MCP blames the only server there is.");
        Console.WriteLine("PASS ACP MCP sign-in: an agent's words name the server that refused it");
    }

    private static async Task CancelAndLimit(string root)
    {
        using var server = new FakeOAuthServer();
        var fixture = Fixture(Path.Combine(root, "cancel"), server);
        var callback = await Allow(await Start(fixture));
        // A second start replaces the first, whose port closes.
        var second = await Allow(await Start(fixture));
        await AcpResumeChecks.Until(async () =>
        {
            using var client = new TcpClient();
            try { await client.ConnectAsync(IPAddress.Loopback, callback.Port); return false; }
            catch (SocketException) { return true; }
        }, "acp-mcp-sign-in: the port of a replaced sign-in stays open");
        var canceled = await fixture.Context.Call<AcpMcpServerList>("cancelMcpSignIn", new AcpMcpSignInParams("pauli"));
        Require(canceled.SignIns["pauli"] is { State: AcpMcpSignIn.Needed, Message: "" }, "Cancel ends the wait.");
        await AcpResumeChecks.Until(async () =>
        {
            using var client = new TcpClient();
            try { await client.ConnectAsync(IPAddress.Loopback, second.Port); return false; }
            catch (SocketException) { return true; }
        }, "acp-mcp-sign-in: the port of a canceled sign-in stays open");
        Require(server.Count("/token") == 0, "Nothing is asked for after Cancel.");
        await fixture.Host.DisposeAsync();

        var hurried = Fixture(Path.Combine(root, "limit"), server, limit: TimeSpan.FromMilliseconds(50));
        await Start(hurried);
        await AcpResumeChecks.Until(async () => (await SignIn(hurried))?.Message.Contains("took too long", StringComparison.Ordinal) == true, "acp-mcp-sign-in: a sign-in nobody finishes does not end");
        await hurried.Host.DisposeAsync();
    }

    private static async Task NoSignIn(string root)
    {
        using var server = new FakeOAuthServer { Open = true };
        var fixture = Fixture(Path.Combine(root, "open"), server);
        Require(await Start(fixture) == "" && await SignIn(fixture) is null, "A server that lets everyone in needs no browser.");
        await fixture.Host.DisposeAsync();
        foreach (var other in new AcpMcpServer[] { new("pauli") { Command = "x" }, new("pauli") { Transport = "http", Url = server.Mcp, Headers = new Dictionary<string, string> { ["AUTHORIZATION"] = "Bearer mine" } } })
        {
            var plain = Fixture(Path.Combine(root, other.Transport), server, pauli: other);
            var refused = "";
            try { await Start(plain); }
            catch (InvalidOperationException error) { refused = error.Message; }
            Require(refused == "tereditor cannot sign in to that MCP server." && !AcpMcpRules.TakesSignIn(other), "A command, or a server with the user's own Authorization header, has no sign-in.");
            await plain.Host.DisposeAsync();
        }
        Require(new McpTokens { AccessToken = "SENTINEL" }.ToString() == "McpTokens", "The tokens' text form shows no value.");
    }

    /// <summary>The row in the Capabilities tab, over a stand-in host: what it says and offers in each state, that only a click opens the browser, and what a page that is not a web page does.</summary>
    internal static void RunUi()
    {
        var gate = new Lock();
        var (state, message, url, reveal) = ("", "", "https://auth.example.com/authorize?state=s", (string?)"Reveal");
        var requests = new List<string>();
        var opened = new List<Uri>();
        Action<AcpNoParams>? changed = null;
        var servers = new List<AcpMcpServer>
        {
            new("pauli") { Transport = "http", Url = "https://app.example/mcp" }, new("files") { Command = "files-mcp" },
            new("own") { Transport = "http", Url = "https://own.example/mcp", Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer x" } }
        };
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.RevealLabel): return reveal;
                case nameof(IPluginUIContext.Subscribe):
                    if (args![1] is Action<AcpNoParams> watch) changed = watch;
                    return Stream.Null;
                case nameof(IPluginUIContext.RequestAsync):
                    var name = ((PluginMethodSpec)args![0]!).Name;
                    object reply;
                    lock (gate)
                    {
                        requests.Add(name);
                        if (name == "startMcpSignIn") (state, message) = ("waiting", "");
                        if (name == "cancelMcpSignIn") state = "needed";
                        if (name == "signOutMcp") state = "";
                        reply = name == "startMcpSignIn" ? new AcpMcpSignInStart(url)
                            : new AcpMcpServerList(servers) { SignIns = state.Length == 0 ? new Dictionary<string, AcpMcpSignIn>() : new() { ["pauli"] = new(state, message) } };
                    }
                    return Activator.CreateInstance(method.ReturnType, reply);
            }
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        var before = AcpMcpSignInFlow.OpenBrowser;
        AcpMcpSignInFlow.OpenBrowser = uri => { lock (gate) opened.Add(uri); };
        var section = new AcpCapabilitiesView(context, new AcpAgentEntry("fake", "Fake", "fake") { TereditorSupport = "none" }, "ws", null);
        var window = new Window { Width = 320, Height = 500, Content = section };
        window.Show();
        try
        {
            Border? Row(string name) => section.GetLogicalDescendants().OfType<Border>().FirstOrDefault(row => row.Name == AcpMcpServers.RowPrefix + "Row" && (string)row.Tag! == name);
            // The entries of the row's menu, as they are at this moment; the menu is made when it opens.
            MenuItem[] Menu(string name)
            {
                if (Row(name)?.GetLogicalDescendants().OfType<Button>().FirstOrDefault(button => button.Name == AcpMcpServers.RowPrefix + "Menu") is not { } opener) return [];
                opener.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                opener.ContextMenu!.Close();
                return [.. opener.ContextMenu.Items.OfType<MenuItem>()];
            }
            MenuItem? Action(string name) => Menu(name).FirstOrDefault(entry => entry.Name == AcpMcpServers.RowPrefix + "SignIn" && entry.IsEnabled);
            void Pick() => AgentConsistencyChecks.Choose(Row("pauli")!, AcpMcpServers.RowPrefix + "Menu", AcpMcpServers.RowPrefix + "SignIn");
            string? Chip() => Row("pauli")?.GetLogicalDescendants().OfType<Border>().FirstOrDefault(chip => chip.Name == AcpMcpServers.RowPrefix + "SignInState")?.Tag as string;
            bool Says(string text) => section.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.IsVisible && block.Text?.Contains(text, StringComparison.Ordinal) == true);
            void Shows(string? chip, string label) => Until(() => Chip() == chip && Action("pauli")?.Header as string == label);
            void Now(string next, string why = "")
            {
                lock (gate) (state, message) = (next, why);
                changed!(new AcpNoParams());
            }
            Shows(null, "Sign in…");
            Require(Action("files") is null && Action("own") is null, "A command, and a server with the user's own Authorization header, offer no sign-in.");
            Require(Menu("pauli").Select(entry => entry.Header as string).SequenceEqual(["Sign in…", "Edit…", "Turn off", "Remove…"]) && Menu("own").Length == 3, "The sign-in comes first in the row's menu.");
            lock (gate) Require(requests.All(name => name == "mcpServers") && opened.Count == 0, "Showing the tab signs in to nothing: " + string.Join(",", requests));

            Now("needed", "The sign-in ended. Sign in again.");
            Shows("Needs sign-in", "Sign in…");
            Require(Says("The sign-in ended. Sign in again."), "The row says what went wrong.");
            Pick();
            Until(() => { lock (gate) return opened.Count == 1; });
            lock (gate) Require(opened[0].AbsoluteUri == url, "The click opens the page the host answered.");
            Now("waiting");
            Shows("Waiting for your browser", "Cancel sign-in");
            Pick();
            Shows("Needs sign-in", "Sign in…");
            Now("signed-in");
            Shows("Signed in", "Sign out");
            Pick();
            Shows(null, "Sign in…");

            // An address that is not a web page is never handed to the system, and the sign-in ends.
            foreach (var bad in new[] { "file:///etc/passwd", "vscode://x", "http://auth.example.com/authorize" })
            {
                lock (gate) { url = bad; requests.Clear(); }
                Until(() => Action("pauli") is not null);
                Pick();
                Until(() => Says("could not open your browser"));
                lock (gate) Require(opened.Count == 1 && requests.Contains("cancelMcpSignIn"), "Not opened: " + bad);
                Now("");
                Shows(null, "Sign in…");
            }
            lock (gate) url = "";
            Until(() => Action("pauli") is not null);
            Pick();
            Until(() => Says("pauli asks for no sign-in."));

            // A host on another computer: the browser could not come back to it.
            reveal = null;
            Now("needed");
            Until(() => Chip() == "Needs sign-in" && Action("pauli") is null && Says(AcpMcpSignInFlow.ElsewhereNote));
            var card = AcpSignInSection.ChatRequestAsync(context, new AcpChatSignIn(AcpChatSignIn.McpKind, "ws", "chat", "fake", "pauli").Encode());
            Until(() => card.IsCompleted);
            Require(card.Result == AcpMcpSignInFlow.ElsewhereNote, "The chat's card says so too.");
            reveal = "Reveal";
            lock (gate) url = "https://auth.example.com/authorize?state=t";
            card = AcpSignInSection.ChatRequestAsync(context, new AcpChatSignIn(AcpChatSignIn.McpKind, "ws", "chat", "fake", "pauli").Encode());
            Until(() => card.IsCompleted);
            lock (gate) Require(card.Result is null && opened.Count == 2, "Sign in… on the chat's card opens the page.");
        }
        finally
        {
            window.Close();
            AcpMcpSignInFlow.OpenBrowser = before;
        }
        Console.WriteLine("PASS ACP MCP sign-in: the row says where the sign-in stands, only a click opens the browser, and only a web page is opened");
    }
}