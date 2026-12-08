using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

// What a failed ACP step shows: the step, the JSON-RPC code and message, the error's data, the exit code and the agent's error output,
// in a short line and in details, logged, with every secret tereditor handed the agent hidden. A failed replay keeps or explains the history.
internal static partial class AcpResumeChecks
{
    private const string EnvSecret = "env-secret-value-1234";
    private const string LongToken = "mcp-token-0123456789abcdef";
    private const string Stderr = "starting agy\nTraceback (most recent call last):\nValueError: conversation s-gone was not found\nAuthorization: Bearer bearer-secret-abcdef";

    private static Dictionary<string, object?> WithSecretEnv() => new()
    {
        ["agents"] = new List<AcpAgentEntry> { new("fake", "Fake", "fake") { Env = new Dictionary<string, string> { ["FAKE_KEY"] = EnvSecret } } }
    };

    private static void NoSecrets(string shown, string where)
    {
        foreach (var secret in new[] { EnvSecret, LongToken, "bearer-secret-abcdef", "SENTINEL-CODE" })
            Require(!shown.Contains(secret, StringComparison.Ordinal), where + " shows a secret (" + secret + "): " + shown);
    }

    private static async Task<(IReadOnlyList<ChatItem> Items, ChatHeader Header)> State(Fixture fixture, string chat)
    {
        var pushes = await fixture.Snapshot(chat);
        return ([.. pushes.OfType<ChatItemPush>().Select(push => push.Item)], pushes.OfType<ChatHeaderPush>().Last().Header);
    }

    private static async Task<ChatHeader> Failed(Fixture fixture, string chat, string why)
    {
        ChatHeader? header = null;
        await Until(async () => (header = (await State(fixture, chat)).Header).Status == ChatStatus.Failed, why);
        return header!;
    }

    // session/new fails with -32603 and the reason in data: the line names the step and the reason; the details carry code, data and error output.
    private static async Task FailureDetails(string root)
    {
        var data = new JsonObject
        {
            ["details"] = AcpFakeAgent.FailReason,
            ["request"] = new JsonObject { ["env"] = "FAKE_KEY=" + EnvSecret, ["url"] = "http://localhost:0/mcp/" + LongToken, ["apiKey"] = "x-api-key-value" }
        };
        var fixture = new Fixture(() => new AcpFakeAgent { FailMethod = "session/new", FailData = data }, root, WithSecretEnv(), Stderr);
        fixture.Context.Token = LongToken;
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-fail", "fake"));
        await fixture.Open("chat-fail");
        var header = await Failed(fixture, "chat-fail", "The failed start shows.");
        Require(header.Error is { } line && line.StartsWith("The agent couldn't start a conversation: Internal error: " + AcpFakeAgent.FailReason, StringComparison.Ordinal) && !line.Contains('\n'),
            "The line names the step, the message and the reason from data, on one line: " + header.Error);
        var detail = header.ErrorDetail ?? "";
        foreach (var part in new[] { "Step: session/new", "Agent: ", "Error: Internal error", "Code: -32603 (internal error)", "Data:", AcpFakeAgent.FailReason, "Agent error output (last lines):", "ValueError: conversation s-gone was not found" })
            Require(detail.Contains(part, StringComparison.Ordinal), "The details carry '" + part + "': " + detail);
        Require(!detail.Contains("x-api-key-value", StringComparison.Ordinal), "A credential key's value in data is hidden: " + detail);
        NoSecrets(header.Error + "\n" + detail, "The banner");
        var log = fixture.Context.LogText;
        Require(log.Contains("Step: session/new", StringComparison.Ordinal) && log.Contains(AcpFakeAgent.FailReason, StringComparison.Ordinal), "The failure is logged with its details: " + log);
        NoSecrets(log, "The log");
    }

    // The user's own MCP servers carry keys in env and headers; an agent that echoes them in its error shows neither, in the banner or the log.
    private static async Task McpSecretsHidden(string root)
    {
        const string envValue = "mcp-env-value-7788", headerKey = "hdr-value-99887";
        var data = new JsonObject { ["details"] = "spawn failed with " + envValue, ["sent"] = "X-Custom: Token " + headerKey };
        var fixture = new Fixture(() => new AcpFakeAgent { McpHttp = true, FailMethod = "session/new", FailData = data }, root, null, "env had " + envValue + "\nheader Token " + headerKey);
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("files") { Command = "files-mcp", Env = new Dictionary<string, string> { ["FILES_PATH"] = envValue } }));
        await fixture.Context.Call<AcpMcpServerList>("saveMcpServer", new AcpMcpSaveParams(new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp", Headers = new Dictionary<string, string> { ["X-Custom"] = "Token " + headerKey } }));
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-mcp", "fake"));
        await fixture.Open("chat-mcp");
        var header = await Failed(fixture, "chat-mcp", "The failed start shows.");
        var shown = header.Error + "\n" + header.ErrorDetail + "\n" + fixture.Context.LogText;
        Require(shown.Contains("Step: session/new", StringComparison.Ordinal), "The failure is shown and logged: " + shown);
        foreach (var secret in new[] { envValue, headerKey })
            Require(!shown.Contains(secret, StringComparison.Ordinal), "An MCP server's env or header value is hidden (" + secret + "): " + shown);
    }

    // A chat whose agent went away is started again; its replay fails half way: the conversation is put back as it was and the chat says what happened.
    private static async Task FailedLoadKeepsHistory(string root)
    {
        var starts = 0;
        var fixture = new Fixture(() => Interlocked.Increment(ref starts) == 1 ? new AcpFakeAgent() : new AcpFakeAgent { FailMethod = "session/load", FailData = AcpFakeAgent.FailReason }, root);
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-keep", "fake"));
        await fixture.Open("chat-keep");
        var header = await fixture.Ready("chat-keep", "The chat starts.");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat-keep", "hello"));
        await Until(async () => (await State(fixture, "chat-keep")).Header.Status == ChatStatus.Idle && (await State(fixture, "chat-keep")).Items.OfType<ChatAssistantItem>().Any(), "The turn ends.");
        var before = (await State(fixture, "chat-keep")).Items;
        await fixture.Last.KillAsync();
        await Until(async () => (await State(fixture, "chat-keep")).Header.Status == ChatStatus.Exited, "The chat says the agent exited.");
        await fixture.Open("chat-keep", header.SessionId);
        var failed = await Failed(fixture, "chat-keep", "The failed replay shows.");
        var (items, _) = await State(fixture, "chat-keep");
        Require(before.All(item => items.Any(kept => kept.Id == item.Id && kept.Seq == item.Seq)), "Every earlier item is back, with its id and order.");
        Require(!items.OfType<ChatAssistantItem>().Any(item => item.Text.Contains("partial replay", StringComparison.Ordinal)), "What the failed replay streamed is gone.");
        var notice = items.OfType<ChatNoticeItem>().LastOrDefault(item => item.Text.Contains("couldn't open the earlier conversation", StringComparison.Ordinal));
        Require(notice is { Category: ChatNoticeKinds.Failure, Detail: { } said } && said.Contains("Step: session/load", StringComparison.Ordinal) && notice.Text.Contains("The messages above", StringComparison.Ordinal),
            "The chat says the earlier conversation did not open and the messages above are from before: " + notice?.Text);
        Require(items.Max(item => item.Seq) == notice!.Seq, "The notice comes after the kept conversation.");
        Require(failed.Error!.StartsWith("The agent couldn't open the earlier conversation: Internal error: " + AcpFakeAgent.FailReason, StringComparison.Ordinal), "The line names the load: " + failed.Error);
    }

    // After an app restart nothing is shown yet; a replay that fails says the messages are not shown.
    private static async Task FailedLoadAfterRestart(string root)
    {
        var first = new Fixture(() => new AcpFakeAgent(), root);
        await first.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-gone", "fake"));
        await first.Open("chat-gone");
        await first.Ready("chat-gone", "The chat starts.");
        await first.Host.DisposeAsync();
        var second = new Fixture(() => new AcpFakeAgent { FailMethod = "session/load" }, root, first.Context.State);
        await second.Open("chat-gone");
        var header = await Failed(second, "chat-gone", "The failed replay shows.");
        var (items, _) = await State(second, "chat-gone");
        Require(items.OfType<ChatNoticeItem>().Any(item => item.Text.Contains("its messages are not shown", StringComparison.Ordinal)) && !items.OfType<ChatAssistantItem>().Any(),
            "The chat says the earlier messages are not shown and keeps nothing of the failed replay.");
        Require(header.Error == "The agent couldn't open the earlier conversation: Internal error", "With no data the line is the step and the message: " + header.Error);
    }

    // The agent ends during the replay: the line has the exit code and the last error line; the details have both.
    private static async Task ExitDuringLoad(string root)
    {
        var first = new Fixture(() => new AcpFakeAgent(), root);
        await first.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-exit", "fake"));
        await first.Open("chat-exit");
        await first.Ready("chat-exit", "The chat starts.");
        await first.Host.DisposeAsync();
        var second = new Fixture(() => new AcpFakeAgent { FailMethod = "session/load", FailByExit = true }, root, first.Context.State, "boom\nFatal: no module named grpc", 3);
        await second.Open("chat-exit");
        var header = await Failed(second, "chat-exit", "The exit shows.");
        Require(header.Error == "The agent couldn't open the earlier conversation: exit code 3. Fatal: no module named grpc", "The line has the exit code and the last error line: " + header.Error);
        Require(header.ErrorDetail!.Contains("Exit code: 3", StringComparison.Ordinal) && header.ErrorDetail.Contains("boom\nFatal: no module named grpc", StringComparison.Ordinal), "The details have the exit code and the error output: " + header.ErrorDetail);
        var (items, _) = await State(second, "chat-exit");
        Require(items.OfType<ChatNoticeItem>().Count(item => item.Category == ChatNoticeKinds.Failure) == 1, "One failure notice: the exit during the start is not reported twice.");
    }

    // A failed prompt: the turn's notice has the reason from data and the details.
    private static async Task FailedTurn(string root)
    {
        var fixture = new Fixture(() => new AcpFakeAgent { FailMethod = "session/prompt", FailData = new JsonObject { ["error"] = new JsonObject { ["message"] = "quota exceeded for project p-1" } } }, root);
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-turn", "fake"));
        await fixture.Open("chat-turn");
        await fixture.Ready("chat-turn", "The chat starts.");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat-turn", "hello"));
        ChatNoticeItem? notice = null;
        await Until(async () => (notice = (await State(fixture, "chat-turn")).Items.OfType<ChatNoticeItem>().FirstOrDefault(item => item.Category == ChatNoticeKinds.Failure)) is not null, "The failed turn shows.");
        Require(notice!.Text == "The turn failed: Internal error: quota exceeded for project p-1" && notice.Detail!.Contains("Step: session/prompt", StringComparison.Ordinal) && notice.Retryable == true,
            "The turn's notice has the nested reason, the details and Try again: " + notice.Text);
        Require((await State(fixture, "chat-turn")).Header.Status == ChatStatus.Idle, "The chat stays usable.");
    }

    private static void Formatting()
    {
        var plain = AcpFailure.Describe(AcpStep.Initialize, new AcpException(-32602, "Invalid params", "Traceback (most recent call last):\n  File \"x.py\"\npydantic.ValidationError: mcpServers.0.headers: field required"), null, null, "", []);
        Require(plain.Line == "The agent failed to initialize: Invalid params: pydantic.ValidationError: mcpServers.0.headers: field required", "A traceback in data gives its last line: " + plain.Line);
        Require(plain.Detail.Contains("Code: -32602 (invalid params)", StringComparison.Ordinal), "The code is named: " + plain.Detail);
        var missing = AcpFailure.Describe(AcpStep.Starting, new System.ComponentModel.Win32Exception(2), "Fake", null, "", []);
        Require(missing.Line == "Couldn't start the agent: the agent program was not found.", "A missing program says so: " + missing.Line);
        var signIn = AcpFailure.Describe(AcpStep.New, new AcpException(-32000, "Open https://sign-in.example/authorize?code=SENTINEL-CODE-1 to finish"), null, null, "", []);
        NoSecrets(signIn.Line + signIn.Detail, "A sign-in address");
        var huge = AcpFailure.Describe(AcpStep.Prompt, new AcpException(-32603, "Internal error", new string('x', 9000)), null, null, "", []);
        Require(huge.Line.Length <= 301 && huge.Detail.Length < 6000, "Long data is cut in both parts.");
        // A reply whose fields are of the wrong JSON type is read as far as it goes and does not end the connection.
        var odd = AcpFailure.Describe(AcpStep.New, new AcpException(-32603, "Internal error", new JsonArray(1, 2)), null, null, "", []);
        Require(odd.Detail.Contains("Data:", StringComparison.Ordinal), "Data of any shape is shown.");
    }
}