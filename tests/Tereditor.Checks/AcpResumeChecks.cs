using System.Reflection;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

// Earlier conversations of ACP agents: an agent that lists and opens sessions, one that opens but cannot list, one that opens none, one that only
// resumes without a replay, and a restart that opens the stored session again. The host runs over a stand-in context and in-process fixture agents.
internal static partial class AcpResumeChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("acp-resume: " + message);
    }

    internal static async Task Until(Func<Task<bool>> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("acp-resume: " + message);
            await Task.Delay(10);
        }
    }

    /// <summary>An agent's streams with what its process would leave: error output and, once it has ended, an exit code.</summary>
    private sealed class Transport(AcpFakeAgent agent, string stderr = "", int? exitCode = null) : IAcpTransport
    {
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        public string ErrorTail => stderr;
        public Task<int?> ExitCodeAsync(TimeSpan wait) => Task.FromResult(exitCode);
        public ValueTask DisposeAsync() => agent.DisposeAsync();
    }

    /// <summary>Keeps every line the host logs, so a check can look for what must never be there.</summary>
    private sealed class Recorder(List<string> lines) : IPluginLogger
    {
        private void Add(string message, IReadOnlyDictionary<string, string>? fields)
        {
            lock (lines) lines.Add(message + (fields is null ? "" : " " + string.Join(" ", fields.Select(pair => pair.Key + "=" + pair.Value))));
        }
        public void Debug(string message, IReadOnlyDictionary<string, string>? fields = null) => Add(message, fields);
        public void Info(string message, IReadOnlyDictionary<string, string>? fields = null) => Add(message, fields);
        public void Warn(string message, IReadOnlyDictionary<string, string>? fields = null) => Add(message, fields);
        public void Error(string message, IReadOnlyDictionary<string, string>? fields = null) => Add(message, fields);
    }

    /// <summary>The parts of the host's context the chat host uses; everything else answers with a default.</summary>
    public class Context : DispatchProxy
    {
        public readonly Dictionary<string, Delegate> Handlers = [];
        public Dictionary<string, object?> State = [];
        /// <summary>Every line the host logged.</summary>
        public readonly List<string> Logged = [];
        private IPluginLogger? log;
        public string Token = "token";
        /// <summary>The log as one text, for a check that searches all of it.</summary>
        public string LogText { get { lock (Logged) return string.Join("\n", Logged); } }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Id": return AcpManifest.Id;
                case "get_Log": return log ??= new Recorder(Logged);
                case "Method": Handlers[((PluginMethodSpec)args![0]!).Name] = (Delegate)args[1]!; return null;
                case "ReadState": return State.TryGetValue((string)args![0]!, out var value) ? value : args[1];
                case "WriteState": State[(string)args![0]!] = args[1]; return null;
                case "WorkspaceAsync": return ValueTask.FromResult<HostWorkspace?>(new("ws", "project", "ws", "main", "/work", true));
                case "PublicBaseUrl": return "http://localhost:0/plugin/acp";
                case "TerminalToken": return Token;
                case "PromptTexts" or "ToolGuidanceSections": return Array.Empty<string>();
            }
            var type = method.ReturnType;
            if (type == typeof(void)) return null;
            if (type == typeof(Task)) return Task.CompletedTask;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)) return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [type.GetGenericArguments()[0].IsValueType ? Activator.CreateInstance(type.GetGenericArguments()[0]) : null]);
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        public async Task<TResult> Call<TResult>(string method, object parameters)
        {
            var started = Handlers[method].DynamicInvoke(parameters, new PluginCall("client"), CancellationToken.None)!;
            var task = (Task)started.GetType().GetMethod("AsTask")!.Invoke(started, null)!;
            await task;
            return (TResult)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
    }

    internal sealed class Fixture
    {
        public readonly Context Context = DispatchProxy.Create<IPluginHostContext, Context>() is IPluginHostContext made ? (Context)(object)made : throw new InvalidOperationException();
        public readonly List<AcpFakeAgent> Agents = [];
        public AcpChatHost Host { get; private set; } = null!;
        public IPluginHostContext Plugin => (IPluginHostContext)(object)Context;

        public Fixture(Func<AcpFakeAgent> make, string root, Dictionary<string, object?>? state = null, string stderr = "", int? exitCode = null, Func<DateTimeOffset>? clock = null, TimeSpan? browserLimit = null)
        {
            if (state is not null) Context.State = state;
            else Context.State["agents"] = new List<AcpAgentEntry> { new("fake", "Fake", "fake") };
            Host = new AcpChatHost(Plugin, (_, _) =>
            {
                var agent = make();
                lock (Agents) Agents.Add(agent);
                return Task.FromResult<IAcpTransport>(new Transport(agent, stderr, exitCode));
            })
            { DataDirectory = root, StateRoot = Path.Combine(root, "state"), Clock = clock ?? (() => DateTimeOffset.UtcNow), McpBrowserLimit = browserLimit ?? TimeSpan.FromMinutes(5) };
            Host.Register();
        }

        public AcpAgentEntry Entry => ((List<AcpAgentEntry>)Context.State["agents"]!)[0];
        public AcpFakeAgent Last { get { lock (Agents) return Agents[^1]; } }
        public int Started { get { lock (Agents) return Agents.Count; } }

        public Task<ChatSessionList> Sessions(string? agent = "fake", string? chat = null) =>
            Context.Call<ChatSessionList>("chatSessions", new ChatSessionsParams("ws") { AgentId = agent, ChatId = chat });

        public Task<ChatHeader> Open(string chat, string? resume = null, string? agent = null) =>
            Context.Call<ChatHeader>("chatOpen", new ChatOpenParams("ws", chat) { ResumeSessionId = resume, AgentId = agent });

        public async Task<IReadOnlyList<ChatPush>> Snapshot(string chat) =>
            await Context.Call<IReadOnlyList<ChatPush>>("chatSnapshot", new ChatKey("ws", chat));

        public async Task<ChatHeader> Ready(string chat, string why)
        {
            ChatHeader? header = null;
            await Until(async () =>
            {
                header = (await Snapshot(chat)).OfType<ChatHeaderPush>().LastOrDefault()?.Header;
                return header is { Status: ChatStatus.Idle or ChatStatus.Failed };
            }, why);
            return header!;
        }

        public async Task<bool> Said(string chat, string text) =>
            (await Snapshot(chat)).OfType<ChatItemPush>().Select(push => push.Item).Any(item => item is ChatAssistantItem assistant && assistant.Text.Contains(text) || item is ChatNoticeItem notice && notice.Text.Contains(text));
    }

    private static readonly (string Id, string Title, string Updated, string Cwd)[] Listed =
    [
        ("s-new", "Newer chat", "2026-12-05T10:00:00Z", "/work"),
        ("s-old", "Older chat", "2026-12-01T10:00:00Z", "/work"),
        ("s-other", "Another folder", "2026-12-06T10:00:00Z", "/other")
    ];

    internal static async Task Run(string root)
    {
        Directory.CreateDirectory(root);
        // Every case is bounded: a wait that never ends is a failure that names the case, not a hung run.
        async Task Case(string name, Func<string, Task> run)
        {
            try { await run(Path.Combine(root, name)).WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TimeoutException) { throw new InvalidOperationException("acp-resume: the case '" + name + "' did not finish in a minute."); }
            Console.WriteLine("PASS ACP resume: " + name);
        }
        await Case("list and load", ListAndLoad);
        await Case("load only", LoadOnly);
        await Case("neither", Neither);
        await Case("resume only", ResumeOnly);
        await Case("restart restore", RestartRestore);
        await Case("failure details", FailureDetails);
        await Case("MCP server secrets hidden", McpSecretsHidden);
        await Case("failed load keeps history", FailedLoadKeepsHistory);
        await Case("failed load after a restart", FailedLoadAfterRestart);
        await Case("exit during load", ExitDuringLoad);
        await Case("failed turn", FailedTurn);
        Formatting();
        Console.WriteLine("PASS ACP resume: failure formatting");
        Launcher();
        Console.WriteLine("PASS ACP resume: launcher");
    }

    // An agent that lists and loads (GitHub Copilot's shape): the picker shows the agent's own list for this folder, newest first, and a chosen session replays.
    private static async Task ListAndLoad(string root)
    {
        var fixture = new Fixture(() => new AcpFakeAgent { Listed = Listed }, root);
        Require(fixture.Entry.Resume == "", "An agent that never started has no known resume support.");
        var found = (await fixture.Sessions()).Sessions;
        Require(found.Select(session => session.SessionId).SequenceEqual(["s-new", "s-old"]), "The list is the agent's sessions of this folder, newest first, across its pages: " + string.Join(",", found.Select(session => session.SessionId)));
        Require(found[0] is { Title: "Newer chat", AgentId: "fake", ChatId: null } && found[1].Title == "Older chat", "A listed session has its title, its agent and no chat yet.");
        Require(fixture.Entry.Resume == "list" && fixture.Last.Methods.Contains("session/list") && fixture.Last.Last["session/list"]?["cwd"]?.GetValue<string>() == "/work", "The agent was asked for the workspace folder and its support was kept.");
        var header = await fixture.Open("chat-resumed", "s-old", "fake");
        Require(header.Status is ChatStatus.Starting or ChatStatus.Idle, "The chat opens.");
        header = await fixture.Ready("chat-resumed", "The resumed chat becomes ready.");
        Require(header.Status == ChatStatus.Idle && header.SessionId == "s-old" && !header.NoResume, "The chat runs the session it was opened for.");
        Require(fixture.Last.Last["session/load"]?["sessionId"]?.GetValue<string>() == "s-old" && !fixture.Last.Methods.Contains("session/new"), "The agent loaded the session and did not start a new one.");
        Require(await fixture.Said("chat-resumed", "earlier answer"), "The replayed conversation is in the chat.");
        var again = (await fixture.Sessions(chat: "chat-resumed")).Sessions;
        Require(again.Single(session => session.SessionId == "s-old").ChatId == "chat-resumed" && again.Single(session => session.SessionId == "s-new").ChatId is null, "A session a chat runs names that chat, so choosing it focuses the tab.");
        var records = (Dictionary<string, AcpChatRecord>)fixture.Context.State["chats"]!;
        Require(records.Values.Single(record => record.ChatId == "chat-resumed") is { AgentId: "fake", SessionId: "s-old" }, "The chat's record keeps its agent and session.");
    }

    // An agent that loads but cannot list: only the sessions tereditor started are offered, with the first message as title.
    private static async Task LoadOnly(string root)
    {
        var fixture = new Fixture(() => new AcpFakeAgent(), root);
        Require((await fixture.Sessions()).Sessions.Count == 0 && fixture.Entry.Resume == "own", "An agent that cannot list offers nothing before a session exists, and is known to resume.");
        Require(!fixture.Last.Methods.Contains("session/list"), "An agent that does not advertise session/list is not asked to list.");
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-own", "fake"));
        await fixture.Open("chat-own");
        var header = await fixture.Ready("chat-own", "The chat starts.");
        await fixture.Context.Call<Ack>("chatSend", new ChatSendParams("ws", "chat-own", "first question\nmore text"));
        var listed = (await fixture.Sessions(chat: "chat-own")).Sessions;
        Require(listed.Count == 1 && listed[0] is { Title: "first question", StartedIn: "chat", ChatId: "chat-own", AgentId: "fake" } && listed[0].SessionId == header.SessionId, "A session tereditor started is offered with its first message as title.");
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat-own"));
        Require((await fixture.Sessions()).Sessions.Single().ChatId is null, "A closed chat no longer runs its session.");
        await fixture.Open("chat-back", header.SessionId, "fake");
        await fixture.Ready("chat-back", "The session opens again in a new chat.");
        Require(fixture.Last.Last["session/load"]?["sessionId"]?.GetValue<string>() == header.SessionId && await fixture.Said("chat-back", "earlier answer"), "The session is loaded and replayed in the new chat.");
    }

    // An agent that opens no session: nothing is offered, the chat says so, and the host stops asking.
    private static async Task Neither(string root)
    {
        var fixture = new Fixture(() => new AcpFakeAgent(loadSession: false), root);
        Require((await fixture.Sessions()).Sessions.Count == 0 && fixture.Entry.Resume == "none", "An agent that cannot open a session offers none.");
        var started = fixture.Started;
        Require((await fixture.Sessions()).Sessions.Count == 0 && fixture.Started == started, "Once known, the host does not start the agent to list.");
        await fixture.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-none", "fake"));
        await fixture.Open("chat-none");
        var header = await fixture.Ready("chat-none", "The chat starts.");
        Require(header.NoResume, "The chat of an agent that cannot resume offers no past conversations.");
    }

    // An agent that only resumes (no replay): the session opens with session/resume and the chat says the earlier messages are not shown.
    private static async Task ResumeOnly(string root)
    {
        var fixture = new Fixture(() => new AcpFakeAgent(loadSession: false) { CanResume = true }, root);
        Require((await fixture.Sessions()).Sessions.Count == 0 && fixture.Entry.Resume == "own", "An agent that resumes but cannot list is known to resume.");
        await fixture.Open("chat-resume", "x1", "fake");
        var header = await fixture.Ready("chat-resume", "The chat starts.");
        Require(header is { Status: ChatStatus.Idle, SessionId: "x1", NoResume: false }, "The chat runs the resumed session.");
        Require(fixture.Last.Last["session/resume"]?["sessionId"]?.GetValue<string>() == "x1" && !fixture.Last.Methods.Contains("session/load") && !fixture.Last.Methods.Contains("session/new"), "The agent resumed the session; nothing was loaded or started.");
        Require(await fixture.Said("chat-resume", "does not show the earlier messages"), "The chat says the earlier messages are not shown.");
    }

    // A restart: a second host over the same stored state opens the chat again and the agent loads the session it had.
    private static async Task RestartRestore(string root)
    {
        var first = new Fixture(() => new AcpFakeAgent(), root);
        await first.Context.Call<Ack>("chooseAgent", new AcpChooseParams("ws", "chat-keep", "fake"));
        await first.Open("chat-keep");
        var header = await first.Ready("chat-keep", "The chat starts.");
        await first.Host.DisposeAsync();
        var second = new Fixture(() => new AcpFakeAgent(), root, first.Context.State);
        await second.Open("chat-keep");
        var again = await second.Ready("chat-keep", "The chat starts again after the restart.");
        Require(again.SessionId == header.SessionId && second.Last.Last["session/load"]?["sessionId"]?.GetValue<string>() == header.SessionId, "After a restart the chat opens its stored session again.");
        Require(await second.Said("chat-keep", "earlier answer"), "The history is replayed in the restored chat.");
    }

    private static void Launcher()
    {
        static AcpAgentEntry Entry(string id, string resume, bool enabled = true) => new(id, id, id) { Resume = resume, Enabled = enabled };
        var all = new[] { Entry("a", "list"), Entry("b", "own"), Entry("c", "none"), Entry("d", ""), Entry("e", "list", enabled: false) };
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resumable(all).Select(agent => agent.Id).SequenceEqual(["a", "b"]), "Only enabled agents known to open sessions offer resume; unknown and none show nothing.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.ResumeLabels(all[0], false) == ("Continue the last conversation", "Resume a session…") && Tereditor.Plugins.Acp.UI.AcpLauncher.ResumeLabels(all[0], true) == ("Continue with a", "Resume with a…"), "The labels name the agent only when several offer resume, and the picker's ends in an ellipsis.");
    }
}