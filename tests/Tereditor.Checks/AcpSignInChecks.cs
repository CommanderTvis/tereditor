using System.Collections.Concurrent;
using System.Diagnostics;

using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Checks;

/// <summary>
/// A chat is ready right after its agent's sign-in, for every way the app offers to sign in and every way an agent may behave, through the real
/// ACP host in the plugin runtime with fixture agents (<see cref="AcpFakeAgent.Account"/>). Junie 4171.7's own code (read from its package, not
/// run) refuses a prompt, not session/new, with -32000 and "Authentication is required before this operation can be performed.", and its sign-ins
/// store the login for the next start. The other behaviors are assumed, so they are covered too: a refusal at session/new, a login kept only in
/// the connection, a login a running process reads only when it starts, and an authenticate that answers before the login is usable.
/// </summary>
internal static class AcpSignInChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private const string Workspace = "/acp-sign-in-work";

    private sealed class Transport(AcpFakeAgent agent) : IAcpTransport
    {
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        // What an agent writes to its error output can hold a sign-in address; the chat must not show it.
        public string ErrorTail => "Open " + AcpFakeAgent.SignInAddress;
        public ValueTask DisposeAsync() => agent.DisposeAsync();
    }

    internal sealed class Terminals : IPluginTerminalSeams
    {
        public Func<TerminalRef, IReadOnlyDictionary<string, string>>? EnvironmentContributor { get; set; }
        public Func<TerminalRef, CancellationToken, ValueTask>? EnvironmentPreparer { get; set; }
        public Action<TerminalEvent>? Lifecycle { get; set; }
        public Func<TerminalRef, TerminalPrefill?>? RevivePrefill { get; set; }
        public Func<TerminalRef, TerminalPrefill, Action?>? ReviveGate { get; set; }
        public Action<string, TerminalRef?>? SessionClosed { get; set; }
        public string Token(TerminalRef owner) => "acp-sign-in-token";
        public TerminalRef? ForToken(string token) => null;
        public void Write(TerminalRef owner, string data) { }
        public IReadOnlyList<TerminalProcess> List() => [];
        public string? WorkspaceForProcess(int pid) => null;
    }

    /// <summary>The ACP host in a plugin runtime, with agents made by the check, and a log that must never hold a sign-in address or token.</summary>
    internal sealed class Fixture : IAsyncDisposable
    {
        public required PluginRuntime Runtime { get; init; }
        public required Terminals Terminals { get; init; }
        public ConcurrentDictionary<string, Func<AcpFakeAgent>> Agents { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();

        public async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters, string caller = "desk") =>
            PluginJson.Convert<T>(await Runtime.CallAsync(new(AcpManifest.Id, method.Name, parameters, caller)));

        public async Task<(ChatItem[] Items, ChatHeader Header)> View(string chatId)
        {
            var pushes = await Call(ChatContract.Snapshot, new ChatKey(Workspace, chatId));
            return ([.. pushes.OfType<ChatItemPush>().Select(push => push.Item)], pushes.OfType<ChatHeaderPush>().Last().Header);
        }

        public async Task<(ChatItem[] Items, ChatHeader Header)> Until(string chatId, Func<ChatItem[], ChatHeader, bool> condition, string what)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var (items, header) = await View(chatId);
                if (condition(items, header)) return (items, header);
                if (clock.Elapsed > TimeSpan.FromSeconds(20))
                    throw new InvalidOperationException($"{what} (chat {chatId}: {header.Status} {header.Error}; {string.Join(" | ", items.Select(Describe))})\nhost log:\n{string.Join('\n', Log)}");
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    internal static async Task<Fixture> StartAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var terminals = new Terminals();
        Fixture? fixture = null;
        var host = new AcpHost
        {
            DataDirectory = Path.Combine(directory, "data"),
            Connect = (entry, _) => Task.FromResult<IAcpTransport>(new Transport(fixture!.Agents[entry.Id]()))
        };
        var runtime = new PluginRuntime(new PluginHostSeams
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Builtins = [(AcpManifest.Manifest, host)],
            Log = (scope, level, message) => fixture!.Log.Enqueue($"[{level}] {scope}: {message}"),
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        fixture = new Fixture { Runtime = runtime, Terminals = terminals };
        await state.ChangeAsync([HostStateChange.PluginEnabled(AcpManifest.Id, true)]);
        await runtime.Start();
        Require((await runtime.ListAsync()).Single(entry => entry.Id == AcpManifest.Id).Status == PluginStatus.Active, "The ACP host activates.");
        return fixture;
    }

    private static string Describe(ChatItem item) => item switch
    {
        ChatUserItem user => "user: " + user.Text,
        ChatAssistantItem assistant => "agent: " + assistant.Text,
        ChatNoticeItem notice => "notice: " + notice.Text.Split('\n')[0],
        _ => item.GetType().Name
    };

    /// <summary>An agent with its own account, a chat chosen for it and opened.</summary>
    private static async Task<(AcpFakeAccount Account, string Chat)> ChatWith(Fixture fixture, string agentId, Func<AcpFakeAccount, AcpFakeAgent> make, string defaultMode = "")
    {
        var account = new AcpFakeAccount();
        fixture.Agents[agentId] = () => make(account);
        await fixture.Call(AcpContract.AddAgent, new AcpAgentEntry(agentId, "Fixture " + agentId, "/bin/" + agentId) { DefaultMode = defaultMode });
        var chat = "chat-" + agentId;
        await fixture.Call(AcpContract.Choose, new AcpChooseParams(Workspace, chat, agentId));
        await fixture.Call(ChatContract.Open, new ChatOpenParams(Workspace, chat));
        return (account, chat);
    }

    private static ChatNoticeItem Card(ChatItem[] items) => items.OfType<ChatNoticeItem>().Last(item => item.Category == ChatNoticeKinds.Failure && item.Requests.Count > 0);

    private static AcpChatSignIn Button(ChatItem[] items, string kind) =>
        Card(items).Requests.Select(request => AcpChatSignIn.Decode(request.Request)).Single(sign => sign?.Kind == kind)!;

    // What the card's button does in the app: the ACP UI's handler, with the terminal tab opened by the check.
    private static Task<string?> Press(Fixture fixture, AcpChatSignIn sign, string terminalId = "sign-in-tab") => AcpSignInSection.ChatRequestAsync(
        request => fixture.Call(AcpContract.ChatSignIn, request),
        (_, _) => Task.FromResult(terminalId),
        watch => fixture.Call(AcpContract.WatchSignIn, watch),
        sign.Encode());

    private static bool Ready(ChatItem[] items, ChatHeader header) =>
        header.Status == ChatStatus.Idle && header.SessionId is { Length: > 0 } && header.PermissionModes.Select(mode => mode.Key).SequenceEqual(["ask", "code"]);

    private static bool Answered(ChatItem[] items, ChatHeader header) =>
        Ready(items, header) && items.OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 1;

    private static void SentOnce(ChatItem[] items, string what)
    {
        Require(items.OfType<ChatUserItem>().Count(item => item.Text == "hello") == 1 && items.OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 1,
            what + ": the prompt that waited for the sign-in shows once and was answered once: " + string.Join(" | ", items.Select(Describe)));
    }

    internal static async Task Run(string root)
    {
        var settle = AcpChatSession.SettleDelays;
        AcpChatSession.SettleDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(50), 20)];
        try
        {
            await using var fixture = await StartAsync(Path.Combine(root, "sign-in"));
            await PromptRefusedThenSettings(fixture);
            await PromptRefusedThenCard(fixture);
            await StartRefusedThenCardOnOwnConnection(fixture);
            await SendRightAfterCardSignIn(fixture);
            await SendRightAfterTryAgain(fixture);
            await WaitingPromptGoesFirstAfterRestart(fixture);
            await StartRefusedThenEarlyAuthenticate(fixture);
            await StartRefusedThenSettings(fixture);
            await TerminalSignIn(fixture);
            await TryAgain(fixture);
            await FailedSignInLeaksNothing(fixture);
            var log = string.Join('\n', fixture.Log);
            Require(!log.Contains("SENTINEL", StringComparison.Ordinal) && !log.Contains("sign-in.example", StringComparison.Ordinal), "The log holds no sign-in address or token: " + log);
        }
        finally { AcpChatSession.SettleDelays = settle; }
    }

    // Junie, as its code reads: session/new works signed out, the prompt is refused, the sign-in in Settings (a start of its own) stores the
    // login, and the running chat reads it only when it starts again. Before the fix the refusal was a failed turn with no way to sign in, and
    // the chat stayed refused while a new chat worked.
    private static async Task PromptRefusedThenSettings(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "junie-like", account => new AcpFakeAgent { Account = account, RefuseAtPrompt = true, ReadsAtStart = true });
        await fixture.Until(chat, Ready, "A chat on an agent that checks the sign-in at the prompt opens its session.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello"));
        var (items, header) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "A prompt refused for want of a sign-in shows the sign-in card.");
        Require(header.Status == ChatStatus.Idle && !items.OfType<ChatNoticeItem>().Any(item => item.Text.StartsWith("The turn failed", StringComparison.Ordinal)), "The refusal is not a failed turn.");
        Require(Card(items).Requests.Select(request => AcpChatSignIn.Decode(request.Request)?.Kind).SequenceEqual([AcpChatSignIn.AuthenticateKind, AcpChatSignIn.RetryKind]), "The card offers the agent's own sign-in and Try again.");
        await fixture.Call(AcpContract.Authenticate, new AcpAuthenticateParams("junie-like", "login"));
        (items, _) = await fixture.Until(chat, Answered, "After the sign-in in Settings the same chat starts its agent again and sends the waiting prompt.");
        SentOnce(items, "Settings sign-in");
        Require(account.Starts == 3 && account.Authenticates == 1, $"The chat, the sign-in and one start after it ({account.Starts} starts).");
        Console.WriteLine("PASS ACP sign-in: a prompt refused for a sign-in waits, and goes once the sign-in in Settings is done");
    }

    // The card's own sign-in runs on the chat's connection, as the protocol has it: the same agent then takes the prompt, with no restart.
    private static async Task PromptRefusedThenCard(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "prompt-card", account => new AcpFakeAgent { Account = account, RefuseAtPrompt = true, ReadsAtStart = true });
        await fixture.Until(chat, Ready, "The chat opens.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello"));
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in is taken.");
        (items, _) = await fixture.Until(chat, Answered, "The chat signs in on its own connection and sends the waiting prompt.");
        SentOnce(items, "card sign-in");
        Require(account.Starts == 1 && account.Authenticates == 1, $"No second start: the agent signed in where the chat runs ({account.Starts} starts).");
        Console.WriteLine("PASS ACP sign-in: the card signs the chat's own agent in and the waiting prompt goes once");
    }

    // An agent that refuses session/new and keeps the login in the connection only: a sign-in in another process could never help it.
    private static async Task StartRefusedThenCardOnOwnConnection(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "per-connection", account => new AcpFakeAgent { Account = account, PerConnection = true });
        var (items, header) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "A start refused for a sign-in shows the card.");
        Require(header.Status == ChatStatus.Failed, "The start failed.");
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in is taken.");
        (_, header) = await fixture.Until(chat, Ready, "After the sign-in the chat opens its session on the same connection, with the agent's modes.");
        Require(account.Starts == 1 && header.Error is null, "The agent was not started again.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello"));
        await fixture.Until(chat, Answered, "The chat takes prompts.");
        Console.WriteLine("PASS ACP sign-in: a refused start opens its session on the signed-in connection");
    }

    // The chat reports Ready when its session opens, then switches to the agent's default mode, a round trip to the agent. A message sent
    // in between was refused with "Wait for the sign-in to finish" although nothing waited: the sign-in flag was cleared only after that.
    // The agent holds session/set_mode here, so the message lands in that window every time.
    private static async Task SendRightAfterCardSignIn(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "ready-card", account => new AcpFakeAgent { Account = account, PerConnection = true }, "code");
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        var hold = account.HoldSetMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in is taken.");
        await fixture.Until(chat, Ready, "After the sign-in the chat opens its session.");
        await account.SetModeHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await SendInWindow(fixture, chat, "after the card's sign-in");
        hold.SetResult();
        await fixture.Until(chat, Answered, "The message sent right after Ready is answered.");
        Require(account.Starts == 1, $"The agent was not started again ({account.Starts} starts).");
        await fixture.Until(chat, (_, header) => header.PermissionMode == "code", "The default mode still applies.");
        Console.WriteLine("PASS ACP sign-in: a message sent as soon as the chat is ready after the card's sign-in goes");
    }

    // The same window after Try again, where the chat starts its agent again and opens a new session.
    private static async Task SendRightAfterTryAgain(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "ready-retry", account => new AcpFakeAgent(loadSession: false) { Account = account, ReadsAtStart = true }, "code");
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        account.Stored = true;
        var hold = account.HoldSetMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(await Press(fixture, Button(items, AcpChatSignIn.RetryKind)) is null, "Try again is taken.");
        await fixture.Until(chat, Ready, "Try again brings the chat back.");
        await account.SetModeHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await SendInWindow(fixture, chat, "after Try again");
        hold.SetResult();
        await fixture.Until(chat, Answered, "The message sent right after Ready is answered.");
        Console.WriteLine("PASS ACP sign-in: a message sent as soon as the chat is ready after Try again goes");
    }

    private static async Task SendInWindow(Fixture fixture, string chat, string when)
    {
        try { await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello")); }
        catch (Exception error) { throw new InvalidOperationException($"A message sent right after the chat reported Ready {when} was refused: {error.Message}"); }
    }

    // A prompt that waited for the sign-in still goes first, once: a message sent in the same window is refused until it has gone.
    private static async Task WaitingPromptGoesFirstAfterRestart(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "ready-waiting", account => new AcpFakeAgent(loadSession: false) { Account = account, RefuseAtPrompt = true, ReadsAtStart = true }, "code");
        await fixture.Until(chat, (_, header) => Ready([], header) && header.PermissionMode == "code", "The chat opens in its default mode.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello"));
        await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        var hold = account.HoldSetMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.Call(AcpContract.Authenticate, new AcpAuthenticateParams("ready-waiting", "login"));
        await account.SetModeHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));
        string? refused = null;
        try { await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "overtaking")); }
        catch (Exception error) { refused = error.Message; }
        Require(refused?.Contains("Wait for the sign-in to finish", StringComparison.Ordinal) == true, "A message sent before the waiting prompt went is refused: " + (refused ?? "it was taken"));
        hold.SetResult();
        var (items, _) = await fixture.Until(chat, Answered, "The waiting prompt goes once the chat is ready.");
        SentOnce(items, "restart with a default mode");
        Require(items.OfType<ChatUserItem>().All(item => item.Text != "overtaking"), "The refused message is not in the conversation.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(Workspace, chat, "hello"));
        await fixture.Until(chat, (items, header) => header.Status == ChatStatus.Idle && items.OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 2, "The chat takes the next message.");
        Console.WriteLine("PASS ACP sign-in: the prompt that waited for the sign-in goes first and once, then the chat takes messages");
    }

    // authenticate answers before the login is usable: the chat asks again until the agent takes the session. Opening the chat again meanwhile
    // (another client, or the Restart button) leaves the sign-in alone.
    private static async Task StartRefusedThenEarlyAuthenticate(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "early", account => new AcpFakeAgent { Account = account, AuthenticateEarly = true });
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in is taken.");
        var clock = Stopwatch.StartNew();
        while (Volatile.Read(ref account.Authenticates) == 0 && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(10);
        Require(account.Authenticates == 1, "authenticate was sent.");
        await fixture.Call(ChatContract.Open, new ChatOpenParams(Workspace, chat), "phone");
        account.Usable.SetResult();
        await fixture.Until(chat, Ready, "Once the login is usable the chat opens its session.");
        Require(account.Starts == 1, $"Neither the second open nor the wait started the agent again ({account.Starts} starts).");
        Console.WriteLine("PASS ACP sign-in: an early authenticate answer is waited out, and opening the chat again does not cut the sign-in");
    }

    // A start refused at session/new, then the sign-in in Settings: the chat starts again by itself.
    private static async Task StartRefusedThenSettings(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "start-settings", account => new AcpFakeAgent { Account = account, ReadsAtStart = true });
        await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        await fixture.Call(AcpContract.Authenticate, new AcpAuthenticateParams("start-settings", "login"));
        await fixture.Until(chat, Ready, "The chat starts again after the sign-in in Settings.");
        Require(account.Starts == 3, $"The chat, the sign-in and one start after it ({account.Starts} starts).");
        Console.WriteLine("PASS ACP sign-in: a refused start continues after the sign-in in Settings");
    }

    // Run in terminal: the host watches the tab, and when the sign-in command ends (the shell it ran under reaches its prompt) the chat starts again.
    private static async Task TerminalSignIn(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "terminal", account => new AcpFakeAgent { Account = account, ReadsAtStart = true, TerminalType = true });
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        var run = Button(items, AcpChatSignIn.TerminalKind);
        Require(run.Value.EndsWith("/bin/terminal login --web", StringComparison.Ordinal) || OperatingSystem.IsWindows(), "The terminal button carries the agent's login command: " + run.Value);
        Require(Card(items).Requests.Select(request => AcpChatSignIn.Decode(request.Request)?.Kind).SequenceEqual([AcpChatSignIn.AuthenticateKind, AcpChatSignIn.TerminalKind, AcpChatSignIn.RetryKind]), "The card offers the agent's sign-in, the terminal and Try again; a terminal method is never sent to authenticate.");
        Require(await Press(fixture, run, "tab-7") is null, "The terminal opens and is watched.");
        account.Stored = true;
        var tab = new TerminalRef(Workspace, "tab-7");
        // The program's own prompt marks, and another tab, are not the end of the sign-in.
        fixture.Terminals.Lifecycle!(new TerminalPromptChanged(tab, true, null, true));
        fixture.Terminals.Lifecycle!(new TerminalPromptChanged(new TerminalRef(Workspace, "other-tab"), true, 0, false));
        Require((await fixture.View(chat)).Header.Status == ChatStatus.Failed && account.Starts == 1, "The chat waits while the sign-in runs.");
        fixture.Terminals.Lifecycle!(new TerminalPromptChanged(tab, true, null, false));
        await fixture.Until(chat, Ready, "When the sign-in command ends the chat starts again.");
        Require(account.Starts == 2 && account.Authenticates == 0, "One start after the terminal sign-in, and no authenticate.");
        Console.WriteLine("PASS ACP sign-in: Run in terminal, and the chat continues when the command ends");
    }

    // Signed in some other way (the agent's own TUI that keeps running): Try again starts the agent again.
    private static async Task TryAgain(Fixture fixture)
    {
        var (account, chat) = await ChatWith(fixture, "elsewhere", account => new AcpFakeAgent { Account = account, ReadsAtStart = true });
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        Require(await Press(fixture, Button(items, AcpChatSignIn.RetryKind)) is null, "Try again is taken.");
        (items, _) = await fixture.Until(chat, (items, header) => header.Status == ChatStatus.Failed && items.Count(item => item is ChatNoticeItem { Requests.Count: > 0 }) == 2, "Still not signed in: the card shows again.");
        account.Stored = true;
        Require(await Press(fixture, Button(items, AcpChatSignIn.RetryKind)) is null, "Try again is taken.");
        await fixture.Until(chat, Ready, "Try again after a sign-in made elsewhere brings the chat back.");
        Console.WriteLine("PASS ACP sign-in: Try again brings the chat back after a sign-in made elsewhere");
    }

    // A sign-in that fails says so plainly; the agent's words (an address with a code, a token) reach no notice, header or log line.
    private static async Task FailedSignInLeaksNothing(Fixture fixture)
    {
        var (_, chat) = await ChatWith(fixture, "failing", account => new AcpFakeAgent { Account = account, AuthenticateFails = true });
        var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Requests.Count > 0), "The card shows.");
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in is taken.");
        (items, var header) = await fixture.Until(chat, (items, _) => items.OfType<ChatNoticeItem>().Any(item => item.Text.StartsWith("The sign-in did not work", StringComparison.Ordinal)), "A failed sign-in says so.");
        var shown = string.Join('\n', items.OfType<ChatNoticeItem>().Select(item => item.Text + "\n" + item.Detail)) + header.Error + header.ErrorDetail;
        Require(!shown.Contains("SENTINEL", StringComparison.Ordinal) && !shown.Contains("sign-in.example", StringComparison.Ordinal), "No sign-in address or token in the chat: " + shown);
        Require(await Press(fixture, Button(items, AcpChatSignIn.AuthenticateKind)) is null, "The card's sign-in can be tried again.");
        Console.WriteLine("PASS ACP sign-in: a failed sign-in is said plainly and leaks nothing");
    }

    /// <summary>A chat view on the ACP host, through the runtime's call and subscribe path, as the app's own client delivers them.</summary>
    private sealed class RuntimeClient(PluginRuntime runtime) : IChatClient
    {
        public IDisposable Subscribe(ChatKey key, Action<ChatPush> handler)
        {
            var stop = new CancellationTokenSource();
            var updates = runtime.SubscribeAsync(new(AcpManifest.Id, ChatContract.Updates.Name, key, "view"), stop.Token);
            _ = Task.Run(async () =>
            {
                try
                {
                    var snapshot = PluginJson.Convert<IReadOnlyList<ChatPush>>((await runtime.CallAsync(new(AcpManifest.Id, ChatContract.Snapshot.Name, key, "view"), stop.Token))!);
                    foreach (var push in snapshot) Dispatcher.UIThread.Post(() => handler(push));
                    await foreach (var payload in updates) { var push = PluginJson.Convert<ChatPush>(payload!); Dispatcher.UIThread.Post(() => handler(push)); }
                }
                catch (OperationCanceledException) { }
            });
            return new Cancel(stop);
        }

        public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default) =>
            PluginJson.Convert<TResult>(await runtime.CallAsync(new(AcpManifest.Id, method.Name, parameters, "view"), cancellationToken));

        private sealed class Cancel(CancellationTokenSource stop) : IDisposable { public void Dispose() => stop.Cancel(); }
    }

    /// <summary>
    /// The chat view itself, rendered headlessly over the real host: a start refused for a sign-in shows the card, its button signs the chat in,
    /// and the same view becomes ready with the agent's modes, its input enabled and the text the user had typed kept. Then Junie's case: the
    /// launcher's first prompt is refused, waits, and is sent once after the sign-in in Settings.
    /// </summary>
    internal static void RunUi(string root)
    {
        var settle = AcpChatSession.SettleDelays;
        AcpChatSession.SettleDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(50), 20)];
        var start = StartAsync(Path.Combine(root, "sign-in-ui"));
        E2eWorkspace.Until(() => start.IsCompleted);
        var fixture = start.GetAwaiter().GetResult();
        var windows = new List<Window>();
        try
        {
            ChatView Show(string agentId, Func<AcpFakeAccount, AcpFakeAgent> make, AcpFakeAccount account, string? prompt = null)
            {
                fixture.Agents[agentId] = () => make(account);
                var chat = "ui-" + agentId;
                Wait(fixture.Call(AcpContract.AddAgent, new AcpAgentEntry(agentId, "Fixture " + agentId, "/bin/" + agentId)));
                Wait(fixture.Call(AcpContract.Choose, new AcpChooseParams(Workspace, chat, agentId)));
                if (prompt is not null) ChatLaunches.Put(new ChatOpenParams(Workspace, chat), prompt);
                var client = new RuntimeClient(fixture.Runtime);
                var env = new ChatEnvironment(client, AcpChat.Agent)
                {
                    RunRequest = request => AcpSignInSection.ChatRequestAsync(
                        sign => client.RequestAsync(AcpContract.ChatSignIn, sign).AsTask(), (_, _) => Task.FromResult("ui-tab"),
                        watch => client.RequestAsync(AcpContract.WatchSignIn, watch).AsTask(), request)
                };
                var view = new ChatView(env, Workspace, chat);
                var window = new Window { Width = 900, Height = 700, Content = view };
                window.Show();
                windows.Add(window);
                return view;
            }

            // A start refused at session/new: the card shows in the view, the user types meanwhile, and the card's button brings the same view back.
            var account = new AcpFakeAccount();
            var view = Show("ui-start", account => new AcpFakeAgent { Account = account }, account);
            E2eWorkspace.Until(() => view.Transcript.Header is { Status: ChatStatus.Failed } && NoticeRequests(view).Count > 0);
            view.Input.Text = "typed while signed out";
            var sign = NoticeRequests(view).Select(AcpChatSignIn.Decode).First(request => request?.Kind == AcpChatSignIn.AuthenticateKind)!;
            // The card's button, as a click on it activates it.
            var card = view.Transcript.AllItems().OfType<ChatNoticeItem>().Last(item => item.Requests.Count > 0);
            view.Activate(view.Transcript.Row(card.Id)!, ChatHitKind.NoticeRequest, sign.Encode());
            E2eWorkspace.Until(() => view.Transcript.Header is { Status: ChatStatus.Idle, SessionId.Length: > 0 });
            E2eWorkspace.Settle(100);
            Require(view.Transcript.Header!.PermissionModes.Select(mode => mode.Key).SequenceEqual(["ask", "code"]), "The view shows the agent's modes after the sign-in.");
            Require(view.Input.Text == "typed while signed out" && view.Input.IsEnabled, "What the user typed is kept and the input is enabled.");
            Require(Shown(view, "ChatSend") is Button { IsEnabled: true }, "Send is enabled.");
            Require(!Shown(view, "ChatBanner")!.IsVisible, "The failure banner is gone.");
            Require(account.Starts == 1, "The same agent process serves the chat.");
            Console.WriteLine("PASS ACP sign-in view: the card's sign-in brings the same chat view back, ready, with the typed text kept");

            // Junie's case: the session opens, the launcher's first prompt is refused and waits; the sign-in in Settings sends it once.
            var junie = new AcpFakeAccount();
            var promptView = Show("ui-junie", account => new AcpFakeAgent { Account = account, RefuseAtPrompt = true, ReadsAtStart = true }, junie, "hello");
            E2eWorkspace.Until(() => NoticeRequests(promptView).Count > 0 && promptView.Transcript.Header is { Status: ChatStatus.Idle });
            Wait(fixture.Call(AcpContract.Authenticate, new AcpAuthenticateParams("ui-junie", "login")));
            E2eWorkspace.Until(() => promptView.Transcript.AllItems().OfType<ChatAssistantItem>().Any(item => item.Text == "Hi there."));
            E2eWorkspace.Settle(200);
            var items = promptView.Transcript.AllItems().ToArray();
            Require(items.OfType<ChatUserItem>().Count(item => item.Text == "hello") == 1 && items.OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 1, "The launcher's prompt shows once and was answered once: " + string.Join(" | ", items.Select(Describe)));
            Require(promptView.Transcript.Header is { Status: ChatStatus.Idle } && promptView.Input.IsEnabled, "The chat is ready for the next prompt.");
            Console.WriteLine("PASS ACP sign-in view: a refused first prompt is sent once after the sign-in in Settings");
        }
        finally
        {
            foreach (var window in windows) window.Close();
            var stop = fixture.DisposeAsync().AsTask();
            E2eWorkspace.Until(() => stop.IsCompleted);
            AcpChatSession.SettleDelays = settle;
        }
    }

    private static void Wait(Task task)
    {
        E2eWorkspace.Until(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static IReadOnlyList<string> NoticeRequests(ChatView view) =>
        [.. view.Transcript.AllItems().OfType<ChatNoticeItem>().SelectMany(item => item.Requests).Select(request => request.Request)];

    private static Control? Shown(ChatView view, string name) => view.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);
}