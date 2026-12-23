using System.Text.Json;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;

namespace Tereditor.Checks;

/// <summary>Claude Code's MCP servers over its control protocol, against the scripted CLI: the /mcp card, the sign-in, the reconnect, the switch and what is refused.</summary>
internal static partial class ClaudeChatChecks
{
    private static readonly string[] McpSecrets = ["URLSECRET", "HEADERSECRET", "ENVSECRET", "STATESECRET", "auth.example.com"];

    private static void McpPages()
    {
        static string? Refused(string url, bool connector)
        {
            try { ClaudeMcpPage.Check(url, connector); return null; }
            catch (InvalidOperationException error) { return error.Message; }
        }
        Require(Refused("https://auth.example.com/authorize?redirect_uri=http%3A%2F%2F127.0.0.1%3A5%2Fcallback", false) is null && Refused("https://auth.example.com/authorize?request_uri=urn", false) is null &&
            Refused("https://claude.ai/api/organizations/o/mcp/start-auth/s", true) is null && Refused(ClaudeMcpPage.Connectors, true) is null, "An https page of the server's sign-in service, and a claude.ai page of a connector, are opened.");
        foreach (var (url, connector) in new[]
        {
            ("http://auth.example.com/authorize", false), ("file:///etc/passwd", false), ("vscode://x/y", false), ("javascript:alert(1)", false), ("", false), ("/authorize", false), ("https://claude.ai@evil.example/", false),
            ("https://auth.example.com/authorize?redirect_uri=https%3A%2F%2Fevil.example%2Fcallback", false), ("https://auth.example.com/authorize?redirect%5Furi=https://evil.example/", false),
            ("http://claude.ai/x", true), ("https://evil.example/x", true), ("https://claude.ai.evil.example/x", true), ("https://x.claude.ai/x", true), ("https://claude.ai:8443/x", true), ("https://a@claude.ai/x", true)
        })
            Require(Refused(url, connector) is { Length: > 0 } why && (url.Length == 0 || !why.Contains(url, StringComparison.Ordinal)), "Refused, without repeating the address: " + url);
        Require(ClaudeMcpActionParams.Decode("junk") is null && ClaudeMcpActionParams.Decode("claude-mcp:{") is null &&
            ClaudeMcpActionParams.Decode(new ClaudeMcpActionParams("w", "s", ClaudeMcpAction.Reconnect) { ChatId = "c" }.Encode()) is { WorkspaceId: "w", Server: "s", Action: ClaudeMcpAction.Reconnect, ChatId: "c" }, "A card's button carries its action whole, and anything else is not one.");
    }

    private static async Task McpServers(string directory)
    {
        McpPages();
        var (poll, limit) = (ClaudeMcpControl.Poll, ClaudeMcpControl.SignInLimit);
        ClaudeMcpControl.Poll = TimeSpan.FromMilliseconds(40);
        try
        {
            await using var fixture = await Start(directory, new StateHolder(), debug: true);
            var project = fixture.Project;
            var fake = Path.Combine(directory, "fake");
            string[] Lines(string name) => File.Exists(Path.Combine(fake, name)) ? File.ReadAllLines(Path.Combine(fake, name)) : [];
            string[] Spawns() => [.. Lines("args.log").Where(line => line.Contains("stream-json", StringComparison.Ordinal))];
            int Asked(string subtype) => Lines("mcp.log").Count(line => line.Contains("\"" + subtype + "\"", StringComparison.Ordinal));
            void Set(string file, string? text)
            {
                var path = Path.Combine(fake, file);
                if (text is null) File.Delete(path);
                // Whole at once: a claude that reads meanwhile sees the old state or the new one.
                else { File.WriteAllText(path + ".new", text); File.Move(path + ".new", path, true); }
            }
            Task<ClaudeMcpActionResult> Act(string server, ClaudeMcpAction action, string? chatId = null) => fixture.Call(ClaudeCodeContract.McpAct, new ClaudeMcpActionParams(project, server, action) { ChatId = chatId });
            async Task<ClaudeMcpState?> StateOf(string server) =>
                (await fixture.Call(ClaudeCodeContract.McpStatesSnapshot, new StatusSnapshotParams(project))).Single(states => states.WorkspaceId == project).Servers.FirstOrDefault(state => state.Name == server);
            async Task UntilState(string server, Func<ClaudeMcpState?, bool> condition, string what)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (!condition(await StateOf(server)))
                {
                    if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new InvalidOperationException($"Timed out waiting for: {what}. {server} is {await StateOf(server)}.");
                    await Task.Delay(20);
                }
            }

            // With no chat open, a click starts a Claude Code of its own that gets no prompt, saves no session, runs no hooks and leaves at the end.
            var opened = await Act("sentry", ClaudeMcpAction.SignIn);
            Require(opened is { Connector: false } && opened.Url.StartsWith("https://auth.example.com/authorize?", StringComparison.Ordinal), "The sign-in answers the page Claude Code named: " + opened.Url.Split('?')[0]);
            Require(await StateOf("sentry") is { Status: ClaudeMcpStatus.Waiting, Message: null }, "The server waits for the browser.");
            Require(Spawns() is [var alone] && alone.Contains("--no-session-persistence", StringComparison.Ordinal) && alone.Contains("disableAllHooks", StringComparison.Ordinal) && Lines("users.log").Length == 0,
                "A Claude Code started for the click keeps no session, runs no hooks and gets no prompt.");
            var helper = int.Parse(Lines("grandchild.pid").Single(), System.Globalization.CultureInfo.InvariantCulture);
            Set("mcp.sentry", "connected");
            await UntilState("sentry", state => state?.Status == ClaudeMcpStatus.Connected, "the sign-in to finish");
            for (var wait = 0; wait < 200 && Directory.Exists("/proc/" + helper); wait++) await Task.Delay(25);
            Require(!OperatingSystem.IsLinux() || !Directory.Exists("/proc/" + helper), "What the click started is gone once the server is connected.");
            Require(Asked("mcp_authenticate") == 1 && Spawns().Length == 1, "One request signs in, and nothing is started twice.");

            // /mcp in a chat: a card of the host's, never a prompt.
            Set("mcp.sentry", null);
            var chat = Guid.NewGuid().ToString();
            fixture.Watch(chat);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Header.Commands.Count > 0, "the chat to be ready");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "/mcp"));
            static ChatNoticeItem? Card(ChatSnapshot view) => view.Items.OfType<ChatNoticeItem>().SingleOrDefault(item => item.Category == ChatNoticeKinds.Servers);
            static ChatServerRow Row(ChatSnapshot view, string name) => Card(view)!.Servers.Single(row => row.Name == name);
            var shown = await fixture.Until(chat, view => Card(view) is { Servers.Count: 4 }, "the servers card");
            string[] Labels(ChatServerRow row) => [.. row.Requests.Select(request => request.Label)];
            Require(Card(shown) is { Label: "MCP servers", Text: "" } && Row(shown, "sentry") is { State: "Needs sign-in", Tone: ChatServerTone.Warning } sentry && Labels(sentry).SequenceEqual(["Sign in…", "Reconnect", "Turn off"]) &&
                Row(shown, "files") is { State: "Connected", Tone: ChatServerTone.Good } files && Labels(files).SequenceEqual(["Reconnect", "Turn off"]) &&
                Row(shown, "broken") is { State: "Failed", Tone: ChatServerTone.Bad, Message: "Connection refused" } && Row(shown, "claude.ai Linear").State == "Needs sign-in", "The card lists every server with its state and what it offers.");
            Require(Lines("users.log").Length == 0 && !shown.Items.OfType<ChatUserItem>().Any() && Spawns().Length == 2, "/mcp is not sent to Claude Code as a prompt and starts nothing.");
            Require(shown.Header.McpServers.Any(server => server is { Name: "sentry", Status: "needs-auth" }), "The header's servers are the ones just read.");

            // The card's button signs in through the chat's own Claude Code.
            var button = ClaudeMcpActionParams.Decode(Row(shown, "sentry").Requests[0].Request)!;
            Require(button.ChatId == chat && (await fixture.Call(ClaudeCodeContract.McpAct, button)).Url.Length > 0 && Spawns().Length == 2, "The card's sign-in uses the chat's Claude Code.");
            var waiting = await fixture.Until(chat, view => Row(view, "sentry").State == "Waiting for your browser", "the card to wait for the browser");
            Require(Labels(Row(waiting, "sentry")).SequenceEqual(["Cancel sign-in"]), "A sign-in under way can be canceled.");
            await Act("sentry", ClaudeMcpAction.CancelSignIn, chat);
            await fixture.Until(chat, view => Row(view, "sentry") is { State: "Needs sign-in", Message: null }, "the canceled sign-in");
            await fixture.Call(ClaudeCodeContract.McpAct, button);
            Set("mcp.sentry", "connected");
            await fixture.Until(chat, view => Row(view, "sentry").State == "Connected", "the card to show the connected server");
            await UntilState("sentry", state => state?.Status == ClaudeMcpStatus.Connected, "the state to be connected");
            Require((await Act("sentry", ClaudeMcpAction.SignIn, chat)).Url == "", "A server that is connected opens no page.");

            // Pages that are not opened: the host keeps the address to itself and says why.
            Set("mcp.sentry", null);
            foreach (var (server, url, why) in new[]
            {
                ("sentry", "http://auth.example.com/authorize", "does not use https"), ("sentry", "file:///etc/passwd", "sign-in address"), ("sentry", "https://auth.example.com/a?redirect_uri=https%3A%2F%2Fevil.example%2Fcb", "another site"),
                ("claude.ai Linear", "https://evil.example/start", "not on claude.ai"), ("claude.ai Linear", "http://claude.ai/start", "does not use https")
            })
            {
                Set("auth-url", url);
                Require((await Act(server, ClaudeMcpAction.SignIn, chat)).Url == "" && await StateOf(server) is { Status: ClaudeMcpStatus.NeedsAuth, Message: { } said } && said.Contains(why, StringComparison.Ordinal) && !said.Contains("://", StringComparison.Ordinal),
                    $"Refused: {url}: {await StateOf(server)}");
            }
            Set("auth-url", null);
            await fixture.Until(chat, view => Row(view, "claude.ai Linear").Message?.Contains("https", StringComparison.Ordinal) == true, "the card to say why no page opened");

            // What Claude Code refuses is said on the row, in words a user can act on.
            foreach (var (error, code, said) in new[]
            {
                ("Dynamic registration is not supported", "mcp_client_registration_unavailable", "does not let apps register"), ("Unsupported control request subtype: mcp_authenticate", "unsupported_request", "Update Claude Code"),
                ("Unsupported control request subtype: mcp_authenticate", "", "Update Claude Code"), ("The server is on fire", "", "The server is on fire")
            })
            {
                Set("auth-error", error);
                Set("auth-code", code);
                Require((await Act("sentry", ClaudeMcpAction.SignIn, chat)).Url == "" && (await StateOf("sentry"))?.Message?.Contains(said, StringComparison.Ordinal) == true, $"{error}: {await StateOf("sentry")}");
            }
            // A connector whose own page Claude Code cannot name still leads to the user's connectors.
            Require(await Act("claude.ai Linear", ClaudeMcpAction.SignIn, chat) is { Connector: true, Url: ClaudeMcpPage.Connectors }, "A connector without a page of its own opens the list of connectors.");
            await Act("claude.ai Linear", ClaudeMcpAction.CancelSignIn, chat);
            Set("auth-error", null);
            Set("auth-code", null);
            var linear = await Act("claude.ai Linear", ClaudeMcpAction.SignIn, chat);
            Require(linear is { Connector: true } && linear.Url.StartsWith("https://claude.ai/api/organizations/org/mcp/start-auth/srv", StringComparison.Ordinal), "A connector signs in on claude.ai.");
            // claude.ai tells the CLI nothing, so the host asks it to dial again until it connects.
            Set("reconnect.claude_ai_Linear", "connected");
            await fixture.Until(chat, view => Row(view, "claude.ai Linear").State == "Connected", "the connector to connect");
            await Act("nowhere", ClaudeMcpAction.Reconnect, chat).WaitAsync(TimeSpan.FromSeconds(60));
            Require(await StateOf("nowhere") is { Status: ClaudeMcpStatus.Failed, Message: "Claude Code does not list this server here." }, "A server Claude Code does not have says so.");

            // A sign-in nobody finishes ends, and says so.
            ClaudeMcpControl.SignInLimit = TimeSpan.FromMilliseconds(100);
            await Act("sentry", ClaudeMcpAction.SignIn, chat);
            await UntilState("sentry", state => state is { Status: ClaudeMcpStatus.NeedsAuth, Message: "The sign-in was not finished. Try again." }, "the sign-in to end by itself");
            ClaudeMcpControl.SignInLimit = limit;

            // Reconnect, off and on.
            await Act("broken", ClaudeMcpAction.Reconnect, chat);
            Require(await StateOf("broken") is { Status: ClaudeMcpStatus.Failed, Message: "Connection refused" }, "A reconnect that fails says why.");
            Set("reconnect.broken", "connected");
            await Act("broken", ClaudeMcpAction.Reconnect, chat);
            Require(await StateOf("broken") is { Status: ClaudeMcpStatus.Connected, Message: null }, "A reconnect that works clears it.");
            await Act("files", ClaudeMcpAction.TurnOff, chat);
            var off = await fixture.Until(chat, view => Row(view, "files").State == "Disabled", "the server to be off");
            Require(Labels(Row(off, "files")).SequenceEqual(["Turn on"]) && (await Act("files", ClaudeMcpAction.SignIn, chat)).Url == "" && await StateOf("files") is { Status: ClaudeMcpStatus.Disabled, Message: "This server is turned off. Turn it on first." }, "A server that is off offers only Turn on.");
            await Act("files", ClaudeMcpAction.TurnOn, chat);
            await fixture.Until(chat, view => Row(view, "files").State == "Connected", "the server to be on again");
            Require(Spawns().Length == 2 && Asked("mcp_toggle") == 2, "The chat's Claude Code did it all.");

            // A second /mcp replaces the first card.
            var first = Card(await fixture.View(chat))!.Id;
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, " /mcp "));
            await fixture.Until(chat, view => Card(view) is { Servers.Count: 4 } card && card.Id != first, "the second card");

            // Nothing a page's address, a header or a variable holds reaches the chat or its debug log.
            var log = (await fixture.Call(ChatContract.DebugLog, new ChatKey(project, chat))).Entries;
            Require(log.Any(entry => entry.Text.Contains("mcp_authenticate", StringComparison.Ordinal)) && log.Any(entry => entry.Text.Contains("needs-auth", StringComparison.Ordinal)), "The debug log lists the requests.");
            foreach (var secret in McpSecrets)
                Require(!log.Any(entry => entry.Text.Contains(secret, StringComparison.Ordinal) || entry.Summary.Contains(secret, StringComparison.Ordinal)) &&
                    !fixture.Pushes.OfType<ChatItemPush>().Any(push => PluginJson.Serialize<ChatPush>(push).Contains(secret, StringComparison.Ordinal)), "Not in the chat or its debug log: " + secret);
            await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
            Require(!Directory.EnumerateFiles(Path.Combine(directory, "state"), "*", SearchOption.AllDirectories).Any(file => McpSecrets.Any(secret => File.ReadAllText(file).Contains(secret, StringComparison.Ordinal))), "Nor in any file of tereditor's.");
            Console.WriteLine("PASS Claude chat host: /mcp shows the servers, and a click signs in, reconnects and switches them through Claude Code");
        }
        finally { (ClaudeMcpControl.Poll, ClaudeMcpControl.SignInLimit) = (poll, limit); }
    }
}