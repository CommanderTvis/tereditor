using System.Text.Json.Nodes;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// One chat on one ACP agent: the transport, the client, the conversation it folds into and the permission requests waiting for the user.
/// The agent is untrusted: everything it asks the client for goes through <see cref="IAcpClientMethods"/>. Its <see cref="ChatLifecycle"/>
/// holds the connection and every task; pushes are posted under the gate and leave outside it, in order.
/// </summary>
internal sealed class AcpChatSession : IAsyncDisposable, IAcpClientHandler, IChatMemory
{
    void IChatMemory.Measure(ref ChatMemoryTally tally)
    {
        lock (gate) folder.Measure(ref tally);
    }

    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(16);

    private readonly Lock gate = new();
    private readonly AcpFolder folder = new();
    private readonly string workspaceId, chatId, cwd;
    private readonly Action<ChatPush> publish;
    private readonly Action<string> log;
    private readonly Func<CancellationToken, Task<IAcpTransport>> connect;
    private readonly Dictionary<string, (TaskCompletionSource<string?> Answer, IReadOnlyList<AcpPermissionOption> Options)> permissions = [];
    private readonly Queue<QueuedPrompt> queuedPrompts = [];
    private readonly ChatLifecycle life;
    // The start whose agent the chat listens to, and the client of that agent; both null once the chat was closed.
    private ChatRun? run;
    private AcpClient? client;
    private AcpAgentInfo? agent;
    private string? sessionId;
    // The stored session this chat is to open, kept while the start is refused (a sign-in) so the retry opens it and not a new one.
    private string? target;
    private int requests;
    private bool flushing;

    // Sign-in, under the gate. The chat waits for one when the agent refused its start or a prompt for want of it; a sign-in or a restart
    // after one is under way while resuming is set. The prompt the agent refused waits to be sent once the chat is ready again; shown says
    // whether the conversation still holds it (a reloaded session replays only what the agent kept). Resuming ends in the same hold of the
    // gate that makes the chat ready: when its session opens with nothing waiting, or when the waiting prompt's turn ends. A message sent
    // once the chat shows Ready is then never refused for a sign-in that is over. Each sign-in owns its mark, so one that ended early never
    // ends a later one.
    private bool waitingSignIn, quietRefusal;
    // Set when the user stopped the running turn; the end of that turn consumes it, so the agent's own words about the cancel are not shown twice.
    private bool cancelRequested;
    private object? resuming;
    // What the host asked to hear when a start has ended (it records the session and the agent's last failure); a start after a sign-in reports too.
    private Action? onStarted;
    private WaitingPrompt? waiting;
    private bool waitingShown;
    // The MCP server a refused start or prompt waits for a sign-in to; null while the chat waits for the agent's own sign-in or for nothing.
    private AcpMcpServer? waitingMcp;
    // The refused prompt was the session's first: nothing is lost with that session, and an agent may keep a server it gave up on out of it.
    private bool restartFresh;

    private sealed record WaitingPrompt(string Text, IReadOnlyList<ChatAttachment>? Attachments, JsonArray Content);
    private sealed record QueuedPrompt(string ItemId, string Text, IReadOnlyList<ChatAttachment>? Attachments);

    /// <summary>How long the agent's own sign-in may take: the user finishes it in a browser or the agent's own window.</summary>
    internal static TimeSpan SignInLimit { get; set; } = AcpAuthenticate.Limit;

    /// <summary>After a sign-in the agent said worked, how long the chat waits for the agent to accept its session before it starts the agent again.</summary>
    internal static IReadOnlyList<TimeSpan> SettleDelays { get; set; } = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

    private readonly Action<AcpAnswer>? answered;
    private readonly Func<Task<AcpSignInInfo>>? signIn;
    private readonly string? defaultMode;
    private readonly Action<IReadOnlyList<ChatMode>>? modesSeen;
    private readonly AcpSessionLink? link;

    /// <param name="answered">Told what the agent said at its start (its sign-in methods and, when it offers them, its accounts).</param>
    /// <param name="defaultMode">The mode to switch to after the session opens, when the agent lists it and is not already in it.</param>
    /// <param name="modesSeen">Told which modes the agent listed.</param>
    /// <param name="signIn">Asked, off the lock, for where the agent's sign-in can come from when the agent says it needs one.</param>
    /// <param name="link">What tereditor adds to the session (its MCP server and instructions) and where the agent's support is reported.</param>
    public AcpChatSession(string workspaceId, string chatId, string cwd, Func<Task<IAcpTransport>> connect, Action<ChatPush> publish, Action<string> log, IAcpClientMethods? methods = null, Action<AcpAnswer>? answered = null, Func<Task<AcpSignInInfo>>? signIn = null, string? defaultMode = null, Action<IReadOnlyList<ChatMode>>? modesSeen = null, AcpSessionLink? link = null)
        : this(workspaceId, chatId, cwd, _ => connect(), publish, log, methods, answered, signIn, defaultMode, modesSeen, link)
    {
    }

    /// <param name="connect">Starts the agent. Its token is canceled when the chat is closed; a connection that arrives anyway is disposed.</param>
    public AcpChatSession(string workspaceId, string chatId, string cwd, Func<CancellationToken, Task<IAcpTransport>> connect, Action<ChatPush> publish, Action<string> log, IAcpClientMethods? methods = null, Action<AcpAnswer>? answered = null, Func<Task<AcpSignInInfo>>? signIn = null, string? defaultMode = null, Action<IReadOnlyList<ChatMode>>? modesSeen = null, AcpSessionLink? link = null)
    {
        this.link = link;
        this.defaultMode = defaultMode;
        this.modesSeen = modesSeen;
        this.answered = answered;
        this.signIn = signIn;
        this.workspaceId = workspaceId;
        this.chatId = chatId;
        ChatMemory.Sessions.Add(this, null);
        this.cwd = cwd;
        this.connect = connect;
        this.publish = publish;
        this.log = log;
        Methods = methods;
        life = new ChatLifecycle(log);
    }

    public IAcpClientMethods? Methods { get; }

    /// <summary>The registry id of the agent the chat was opened with.</summary>
    public string? AgentId { get; init; }

    /// <summary>Whether the next start of the agent skips permission questions; null for a chat that never did, which is not offered the mode.</summary>
    public bool? Bypass { get; set; }

    /// <summary>Told when the user turns bypass on or off, to keep it with the chat.</summary>
    public Action<bool>? BypassChanged { get; init; }

    /// <summary>Called as the agent starts: the words of the bypass mode when this start can offer it, else null.</summary>
    internal void OfferBypass(string? description)
    {
        lock (gate) folder.OfferBypass(description, description is not null && Bypass == true);
    }

    /// <summary>Values handed to the agent that failure details must never show (its environment's values); tereditor's MCP address and the user's MCP server env and header values are added per start.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    // What one start has reached: the step a failure names, and the conversation a replay cleared, to put back when the replay fails.
    private sealed class StartState
    {
        public string Step = AcpStep.Starting;
        public (IReadOnlyList<ChatItem> Items, IReadOnlyDictionary<string, string> Full)? Saved;
    }

    private string[] handed = [];
    private AcpSessionSetup? given;
    // The name the agent got each of the user's MCP servers under at its last session call.
    private IReadOnlyDictionary<string, string> sentNames = new Dictionary<string, string>();
    // The transport of the connected agent, for the exit code and error output a failed turn reports.
    private IAcpTransport? transportOf;

    /// <summary>Whether the chat has a connected agent.</summary>
    public bool Active
    {
        get { lock (gate) return client is not null && folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed); }
    }

    /// <summary>Whether the chat is connecting or connected, so that opening it again for the same agent changes nothing.</summary>
    public bool IsOpen
    {
        get { lock (gate) return run is { Over: false } && folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed); }
    }

    public string? SessionId => sessionId;

    /// <summary>Whether the agent refused the chat's start or a prompt for want of a sign-in, and nothing has worked since.</summary>
    public bool WaitsForSignIn
    {
        get { lock (gate) return waitingSignIn; }
    }

    /// <summary>Whether a sign-in, or a start after one, is under way: opening the chat again must not replace it.</summary>
    public bool Resuming
    {
        get { lock (gate) return resuming is not null; }
    }

    public AcpAgentInfo? Agent => agent;

    public ChatHeader Header
    {
        get { lock (gate) return folder.Header; }
    }

    public IReadOnlyList<ChatPush> Snapshot()
    {
        lock (gate)
        {
            var pushes = new List<ChatPush>(folder.Items.Count + 1);
            pushes.AddRange(folder.Items.Select(item => new ChatItemPush(workspaceId, chatId, item)));
            pushes.Add(new ChatHeaderPush(workspaceId, chatId, folder.Header));
            return pushes;
        }
    }

    /// <summary>The <see cref="Snapshot"/>, answered once every push posted before it was taken has gone out.</summary>
    public async Task<IReadOnlyList<ChatPush>> SnapshotAsync()
    {
        IReadOnlyList<ChatPush> snapshot;
        Task sent;
        lock (gate)
        {
            snapshot = Snapshot();
            sent = life.Flushed();
        }
        await sent;
        return snapshot;
    }

    /// <summary>The conversation this chat shows, for a chat that replaces it (a restart) to keep.</summary>
    internal (IReadOnlyList<ChatItem> Items, IReadOnlyDictionary<string, string> Full) History()
    {
        lock (gate) return folder.Save();
    }

    /// <summary>Starts from the conversation an earlier chat of the same tab showed, so a restart whose replay fails still shows it.</summary>
    internal void Seed((IReadOnlyList<ChatItem> Items, IReadOnlyDictionary<string, string> Full) history)
    {
        if (history.Items.Count == 0) return;
        lock (gate)
        {
            folder.Restore(history);
            folder.SettleOpenTools();
        }
    }

    /// <summary>Marks the chat as starting at once. An earlier start is over and its agent is released.</summary>
    public ChatHeader Begin()
    {
        var mine = life.Begin();
        lock (gate)
        {
            if (!mine.Over) (run, client, sessionId) = (mine, null, null);
            folder.Update(header => header with { Status = ChatStatus.Starting, Cwd = cwd, Error = null });
            FlushNow();
            return folder.Header;
        }
    }

    /// <summary>The user's name for the chat; the agent's own title no longer replaces it.</summary>
    public void SetTitle(string title)
    {
        lock (gate)
        {
            folder.TitleLocked = title.Length > 0;
            if (title.Length > 0) folder.Update(header => header with { Title = title });
            ScheduleFlush();
        }
    }

    // Callers hold the gate. Nothing a start that is over, or replaced, says or does reaches the chat.
    private bool Stale(ChatRun mine) => mine != run || mine.Over;

    /// <summary>
    /// Starts the agent, negotiates the protocol and opens (or, with an id the agent can load, resumes) a session, for what
    /// <see cref="Begin"/> marked as starting; a chat closed since does nothing. <paramref name="started"/> runs when the start
    /// has ended, as part of it, so disposal awaits it too.
    /// </summary>
    public Task StartAsync(string? resume, Action? started = null)
    {
        ChatRun? mine;
        lock (gate)
        {
            mine = run;
            if (started is not null) onStarted = started;
            if (resume is { Length: > 0 }) target = resume;
        }
        if (mine is null) return Task.CompletedTask;
        return life.Start(mine, async () =>
        {
            await ConnectAsync(mine, resume);
            started?.Invoke();
        });
    }

    private async Task ConnectAsync(ChatRun mine, string? resume)
    {
        var state = new StartState();
        IAcpTransport? transport = null;
        try
        {
            transport = await connect(mine.Token);
            if (!await life.Hold(mine, () => transport.DisposeAsync())) return;
            var connected = new AcpClient(transport.FromAgent, transport.ToAgent, this);
            if (!await life.Hold(mine, () => connected.DisposeAsync())) return;
            lock (gate)
            {
                if (Stale(mine)) return;
                (client, transportOf) = (connected, transport);
            }
            var owner = transport;
            _ = life.Run(cancellationToken => WatchAsync(mine, connected, owner, cancellationToken));
            state.Step = AcpStep.Initialize;
            var info = await connected.InitializeAsync("tereditor", "0.1", mine.Token);
            lock (gate)
            {
                if (Stale(mine)) return;
                agent = info;
            }
            answered?.Invoke(new AcpAnswer(info.AuthMethods, await AccountsAsync(connected, info, mine.Token)));
            link?.Initialized?.Invoke(info);
            var setup = Handed(link is null ? new AcpSessionSetup(null, null) : await link.Setup(mine.Token));
            link?.Seen(setup.Support(info));
            link?.Resumable?.Invoke(info.ResumeSupport);
            link?.Transports?.Invoke(info.McpTransports);
            if (setup.Skipped(info) is { Count: > 0 } skipped) log("the agent takes no HTTP or SSE MCP servers, so it does not get: " + string.Join(", ", skipped));
            if (await OpenSessionAsync(connected, info, setup, resume, mine, state) is not { } session) return;
            lock (gate)
            {
                if (Stale(mine)) return;
                folder.ApplyModes(session["modes"] as JsonObject);
                folder.ApplyModels(session["models"] as JsonObject);
                folder.ApplyConfig(session["configOptions"] as JsonArray);
                folder.Update(header => header with { SessionId = sessionId, Version = info.Version, Title = header.Title ?? info.Name, NoResume = info.ResumeSupport == AcpResume.None });
                if (folder.Header.Status == ChatStatus.Starting) folder.SetStatus(ChatStatus.Idle);
                // An agent that checks the sign-in at the prompt opens a session anyway; only a prompt that works ends the wait for it. Junie 4171.7
                // does so (read from its package, never run): it refuses the prompt with "Authentication is required before this operation can be performed."
                if (waiting is null) (waitingSignIn, waitingMcp, resuming) = (false, null, null);
                FlushNow();
            }
            await ApplyDefaultModeAsync();
            bool drain;
            lock (gate) drain = !Stale(mine) && queuedPrompts.Count > 0;
            if (drain) _ = life.Run(_ => DrainQueuedPromptsAsync(mine));
        }
        catch (OperationCanceledException) when (mine.Over) { }
        catch (Exception error) when (error is AcpException or AcpVersionException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            if (mine.Over) return;
            var mcp = state.Step is AcpStep.New or AcpStep.Load or AcpStep.Resume ? await McpProblemAsync(Words(error, transport), reply: false, mine.Token) : null;
            if (mine.Over) return;
            var needsSignIn = mcp is null && error is AcpException { NeedsSignIn: true };
            var found = needsSignIn ? await FindSignInAsync() : null;
            // A sign-in refusal shows the sign-in card, not raw details: the agent's words there may carry a sign-in address.
            var failure = mcp is not null || needsSignIn || error is AcpRuntimeOffException ? null : await DescribeAsync(state.Step, error, transport);
            lock (gate)
            {
                if (Stale(mine)) return;
                Restored(state, failure);
                if (needsSignIn)
                {
                    waitingSignIn = true;
                    if (!quietRefusal) AddSignInNotice(found);
                }
                if (mcp is not null) AddMcpNotice(mcp);
                if (mcp is not null) folder.SetStatus(ChatStatus.Failed, AcpMcpRefusal.Line(mcp.Server, mcp.Renewed));
                else if (failure is null) folder.SetStatus(ChatStatus.Failed, error.Message);
                else folder.SetStatus(ChatStatus.Failed, failure.Line, failure.Detail);
                if (error is AcpRuntimeOffException off) folder.Update(header => header with { RuntimeOffer = new(off.Kind, off.Runtime) });
                FlushNow();
            }
        }
    }

    // Remembers what tereditor hands this start's agent, so failure details hide it: the MCP address and the token in it.
    // A header value such as "Token abc…" is hidden whole and by its last word, which an agent may echo alone.
    private static IEnumerable<string> Parts(string value) =>
        value.LastIndexOf(' ') is var space and > 0 ? [value, value[(space + 1)..]] : [value];

    private AcpSessionSetup Handed(AcpSessionSetup setup)
    {
        // The user's MCP servers carry their own keys in env and headers; an agent that fails may echo them back.
        IEnumerable<string> own = setup.McpUrl is { Length: > 0 } url ? [url, url.TrimEnd('/').Split('/')[^1]] : [];
        given = setup;
        handed = [.. own, .. setup.UserServers.SelectMany(server => server.Env.Values.Concat(server.Headers.Values)).SelectMany(Parts)];
        return setup;
    }

    private sealed record McpProblem(AcpMcpServer Server, bool Renewed);

    private static string Words(Exception error, IAcpTransport? transport) =>
        error.Message + (error is AcpException { ErrorData: { } data } ? "\n" + data.ToJsonString(AcpFailure.Plain) : "") + (error is AcpClosedException ? "\n" + transport?.ErrorTail : "");

    /// <summary>The MCP server that failed an agent for want of a sign-in, when the agent's words blame one and the server itself confirms it.</summary>
    private async Task<McpProblem?> McpProblemAsync(string text, bool reply, CancellationToken cancellationToken)
    {
        if (link?.McpRefused is not { } ask || given is not { } setup) return null;
        if (AcpMcpRefusal.Find(text, [.. setup.UserServers.Where(server => server.Enabled && setup.SignIns.ContainsKey(server.Name))], reply, sentNames) is not { } server) return null;
        try { return await ask(server, setup.SignIns[server.Name], cancellationToken) is var answer and not McpRefusal.None ? new(server, answer == McpRefusal.Renewed) : null; }
        catch (OperationCanceledException) { return null; }
    }

    // The card for a server that needs a sign-in, in place of the agent's own error. Sign in… opens the browser through the client, and the chat
    // continues when that works; Try again starts the agent again, for a sign-in made in the Capabilities tab or a server turned off there.
    // Callers hold the gate.
    private void AddMcpNotice(McpProblem problem)
    {
        (waitingSignIn, waitingMcp) = (true, problem.Server);
        AddMcpNotice(ChatNoticeLevel.Error, AcpMcpRefusal.Line(problem.Server, problem.Renewed) + (problem.Renewed ? " Choose Try again to go on."
            : " Choose Sign in… to do it in your browser. The chat continues by itself after that.\nTo go on without this server, turn it off under MCP SERVERS in the Capabilities tab, then choose Try again."), problem);
    }

    private void AddMcpNotice(ChatNoticeLevel level, string text, McpProblem problem)
    {
        ChatNoticeRequest Request(string label, string kind, string value) => new(label, new AcpChatSignIn(kind, workspaceId, chatId, AgentId ?? "agent", value).Encode());
        folder.Notice(level, text, ChatNoticeKinds.Failure, requests: [.. problem.Renewed ? Array.Empty<ChatNoticeRequest>() : [Request("Sign in…", AcpChatSignIn.McpKind, problem.Server.Name)], Request("Try again", AcpChatSignIn.RetryKind, "")]);
    }

    /// <summary>A sign-in to an MCP server at this address ended. A chat that waits for it goes on, or says why it did not work.</summary>
    public void McpSignInEnded(Func<string, bool> isAddress, string? problem)
    {
        lock (gate)
        {
            if (waitingMcp is not { } server || !isAddress(server.Url)) return;
            if (problem is not null)
            {
                AddMcpNotice(ChatNoticeLevel.Warning, $"The sign-in to the MCP server '{server.Name}' did not work. {problem}", new(server, false));
                FlushNow();
                return;
            }
        }
        Retry();
    }

    /// <summary>What is known about a failed step, logged once. The exit code is waited for briefly when the agent went away.</summary>
    private async Task<AcpFailure> DescribeAsync(string step, Exception error, IAcpTransport? transport)
    {
        var gone = error is IOException or System.ComponentModel.Win32Exception;
        int? exitCode = transport is null ? null : await transport.ExitCodeAsync(gone ? TimeSpan.FromSeconds(1.5) : TimeSpan.Zero);
        var name = agent is { } info ? string.Join(' ', new[] { info.Name ?? AgentId, info.Version }.Where(part => part is { Length: > 0 })) : AgentId;
        var failure = AcpFailure.Describe(step, error, name, exitCode, transport?.ErrorTail ?? "", [.. Secrets, .. handed]);
        log(failure.Line + "\n" + failure.Detail);
        return failure;
    }

    // Callers hold the gate. A replay that failed puts the conversation back as it was, and the chat says the earlier conversation did not open.
    // It never falls back to a new session by itself: the record keeps the session id, so Restart opens the same conversation again.
    private void Restored(StartState state, AcpFailure? failure)
    {
        if (state.Saved is { } saved) folder.Restore(saved);
        state.Saved = null;
        if (failure is null || state.Step is not (AcpStep.Load or AcpStep.Resume)) return;
        var text = (folder.Items.Count > 0
            ? "The agent couldn't open the earlier conversation. The messages above are what this chat showed before; the agent did not load them."
            : "The agent couldn't open the earlier conversation, so its messages are not shown.")
            + " Restart tries to open it again. To start fresh, open a new chat.";
        folder.Notice(ChatNoticeLevel.Error, text, ChatNoticeKinds.Failure, detail: failure.Detail);
    }

    /// <summary>
    /// Opens the chat's session on a connected agent: the stored one when there is an id and the agent can open it (<c>session/load</c>, which replays
    /// the conversation, else <c>session/resume</c>, which does not and says so in the chat), otherwise a new one. Null when this start is over.
    /// </summary>
    private async Task<JsonObject?> OpenSessionAsync(AcpClient connected, AcpAgentInfo info, AcpSessionSetup setup, string? resume, ChatRun mine, StartState state)
    {
        if (resume is not { Length: > 0 } || !info.LoadSession && !info.CanResume)
        {
            state.Step = AcpStep.New;
            var (created, leftOut) = await WithAcceptedServersAsync(info, setup, servers =>
                connected.NewSessionAsync(cwd, mine.Token, servers, setup.SystemPrompt(info), parameters => setup.Decorate(parameters, info)));
            lock (gate)
            {
                if (Stale(mine)) return null;
                sessionId = target = AcpFolder.Str(created, "sessionId");
                SayLeftOut(leftOut);
            }
            link?.Opened?.Invoke(created);
            return created;
        }
        var replay = info.LoadSession;
        state.Step = replay ? AcpStep.Load : AcpStep.Resume;
        lock (gate)
        {
            if (Stale(mine)) return null;
            if (replay)
            {
                state.Saved = folder.Save();
                folder.Clear();
                waitingShown = false;
                FlushNow();
            }
        }
        var (session, refused) = await WithAcceptedServersAsync(info, setup, servers =>
        {
            if (!replay) return connected.ResumeSessionAsync(resume, cwd, mine.Token, servers, setup.SystemPrompt(info), parameters => setup.Decorate(parameters, info));
            // A refused load may have replayed a part already; the next try replays from the start.
            lock (gate) if (!Stale(mine)) folder.Clear();
            return connected.LoadSessionAsync(resume, cwd, mine.Token, servers, setup.SystemPrompt(info), parameters => setup.Decorate(parameters, info));
        });
        lock (gate)
        {
            if (Stale(mine)) return null;
            state.Saved = null;
            sessionId = target = resume;
            if (!replay && folder.Items.Count == 0) folder.Notice(ChatNoticeLevel.Info, "This agent continues the conversation but does not show the earlier messages.");
            SayLeftOut(refused);
        }
        link?.Opened?.Invoke(session);
        return session;
    }

    // Runs a session call with the user's MCP servers. An agent that refuses the call and names some of them is asked again without those, so one
    // server it does not accept does not cost the chat. Each new try has fewer servers, so this ends.
    private async Task<(JsonObject Session, IReadOnlyList<AcpMcpServer> LeftOut)> WithAcceptedServersAsync(AcpAgentInfo info, AcpSessionSetup setup, Func<JsonArray, Task<JsonObject>> open)
    {
        var names = setup.McpNames(info);
        sentNames = names;
        foreach (var server in setup.Passed(info).Where(server => names[server.Name] != server.Name))
            log($"the agent takes plain MCP server names only, so '{server.Name}' goes to it as '{names[server.Name]}'");
        var leftOut = new List<AcpMcpServer>();
        while (true)
        {
            try { return (await open(setup.McpServers(info, names, leftOut)), leftOut); }
            catch (AcpException error) when (AcpMcpRefusal.NotAccepted(error, setup.Passed(info).Except(leftOut), names) is { Count: > 0 } found)
            {
                log("the agent did not accept these MCP servers, so it is asked again without them: " + string.Join(", ", found.Select(server => server.Name)));
                leftOut.AddRange(found);
            }
        }
    }

    // Callers hold the gate.
    private void SayLeftOut(IReadOnlyList<AcpMcpServer> servers)
    {
        if (servers.Count == 0) return;
        var named = string.Join(", ", servers.Select(server => "'" + server.Name + "'"));
        folder.Notice(ChatNoticeLevel.Warning, servers.Count == 1
            ? $"The agent did not accept the MCP server {named}. The chat started without it."
            : $"The agent did not accept the MCP servers {named}. The chat started without them.");
        FlushNow();
    }

    /// <summary>The accounts the agent reports through auth/status, only when it says it answers that. A failure or an odd reply shows none.</summary>
    private static async Task<IReadOnlyList<string>> AccountsAsync(AcpClient asked, AcpAgentInfo info, CancellationToken cancellationToken)
    {
        if (!info.AdvertisesAuthStatus) return [];
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            var reply = await asked.AuthStatusAsync(limit.Token);
            var found = new List<string>();
            foreach (var account in reply?["accounts"] as JsonArray ?? [])
            {
                var name = account is JsonValue value && value.TryGetValue<string>(out var plain) ? plain
                    : new[] { "label", "name", "login", "account", "id" }.Select(key => AcpFolder.Str(account, key)).FirstOrDefault(candidate => candidate.Length > 0) ?? "";
                if (name.Length > 0) found.Add(name);
            }
            return found;
        }
        catch (Exception error) when (error is AcpException or OperationCanceledException or InvalidOperationException or FormatException) { return []; }
    }

    // Detection runs processes and reads files, so it happens before the lock is taken.
    private async Task<AcpSignInInfo?> FindSignInAsync()
    {
        if (signIn is null) return null;
        try { return await signIn(); }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            log("could not work out where the sign-in comes from: " + failure.Message);
            return null;
        }
    }

    // The sign-in card says where the sign-in can come from and has one button per way to sign in: the agent's own sign-ins (on this chat's
    // connection), its terminal login, and Try again for a sign-in made elsewhere. The chat continues by itself when one works. Callers hold the gate.
    private void AddSignInNotice(AcpSignInInfo? found)
    {
        var text = new System.Text.StringBuilder("The agent needs you to sign in.");
        var requests = new List<ChatNoticeRequest>();
        var agentId = AgentId ?? found?.AgentId;
        ChatNoticeRequest Request(string label, string kind, string value) => new(label, new AcpChatSignIn(kind, workspaceId, chatId, agentId!, value).Encode());
        if (found is not null)
        {
            text.Append("\nSigns in with:");
            foreach (var line in found.Display()) text.Append("\n- ").Append(line);
            text.Append("\nWhy: ").Append(found.Why);
        }
        else if (agent is not null)
            text.Append(' ').Append(string.Join("; ", agent.AuthMethods.Select(method => method.Name + (method.Description is { Length: > 0 } d ? " (" + d + ")" : ""))));
        var terminal = found?.Terminal;
        if (agentId is not null)
        {
            var own = found?.Authenticable.Select(method => (method.Id, method.Name)) ?? agent?.AuthMethods.Where(method => !method.Terminal).Select(method => (method.Id, method.Name)) ?? [];
            foreach (var (id, name) in own) requests.Add(Request(name, AcpChatSignIn.AuthenticateKind, id));
            if (terminal is not null) requests.Add(Request(terminal.Label is { Length: > 0 } label ? "Run in terminal: " + label : "Run in terminal", AcpChatSignIn.TerminalKind, terminal.CommandLine!));
            requests.Add(Request("Try again", AcpChatSignIn.RetryKind, ""));
        }
        text.Append(requests.Count > 1 ? "\nChoose a sign-in below. The chat continues by itself when it works."
            : requests.Count == 1 ? "\nSign in with the agent's own tool, then choose Try again."
            : "\nSign in with the agent's own tool, then reopen this chat.");
        if (terminal is not null && agentId is not null)
            text.Append("\nRun in terminal opens a terminal tab with: ").Append(terminal.CommandLine).Append("\nThe chat continues when that command ends. If it keeps running after you signed in, choose Try again.");
        folder.Notice(ChatNoticeLevel.Warning, text.ToString(), ChatNoticeKinds.Failure, requests: requests);
    }

    private async Task WatchAsync(ChatRun mine, AcpClient watched, IAcpTransport owner, CancellationToken cancellationToken)
    {
        await watched.Closed.WaitAsync(cancellationToken);
        if (mine.Over) return;
        SettlePermissions(null);
        (Methods as IDisposable)?.Dispose();
        // An agent that goes away during its start fails that start, which says so with the step it reached.
        lock (gate) if (Stale(mine) || folder.Header.Status is ChatStatus.Failed or ChatStatus.Starting) return;
        var failure = await DescribeAsync(AcpStep.Running, new AcpClosedException(), owner);
        lock (gate)
        {
            if (Stale(mine) || folder.Header.Status is ChatStatus.Failed or ChatStatus.Starting) return;
            folder.SetStatus(ChatStatus.Exited, failure.Line, failure.Detail);
            folder.Notice(ChatNoticeLevel.Error, failure.Line, ChatNoticeKinds.Failure, true, detail: failure.Detail);
            FlushNow();
        }
    }

    public void Update(string session, JsonObject update)
    {
        lock (gate)
        {
            // One chat is one session; an update for another (a child session only a version 2 agent announces) is not this conversation.
            if (sessionId is not null && session.Length > 0 && session != sessionId) { Warn("An update for another session was left out: " + session); return; }
            // A payload that is not shaped as the protocol says must not cost the chat the updates after it.
            try
            {
                if (!folder.Apply(update)) Warn("The agent sent an update this host does not fold: " + AcpFolder.Str(update, "sessionUpdate"));
            }
            catch (Exception error) when (error is InvalidOperationException or FormatException or System.Text.Json.JsonException)
            {
                Warn("The agent sent an update this host could not read (" + AcpFolder.Str(update, "sessionUpdate") + "): " + error.Message);
            }
            ScheduleFlush();
        }
    }

    // For what is logged under the gate: it leaves with the pushes.
    private void Warn(string message) => life.Post(() => log(message));

    public Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        // What the agent asks is served by a task of this chat's, so disposal waits for it to end.
        var serving = ServeAsync(method, parameters, cancellationToken);
        life.Track(serving);
        return serving;
    }

    private async Task<JsonNode?> ServeAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        if (method == "session/request_permission") return await PermissionAsync(parameters, cancellationToken);
        if (Methods is { } served) return await served.HandleAsync(method, parameters, cancellationToken);
        throw new AcpException(AcpException.MethodNotFound, method);
    }

    // Nothing is approved without the user, and the answer is an option id only: ACP has no field for a reason.
    private async Task<JsonNode?> PermissionAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var warningKey = link?.OptionWarningKey?.Invoke() ?? "";
        var options = (parameters["options"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(option => new AcpPermissionOption(AcpFolder.Str(option, "optionId"), AcpFolder.Str(option, "name"), AcpFolder.Str(option, "kind"))
            {
                Warning = AcpChildren.OptionWarning(option["_meta"] as JsonObject, warningKey)
            }).ToArray();
        var requestId = "perm" + Interlocked.Increment(ref requests);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            permissions[requestId] = (answer, options);
            folder.AddPermission(requestId, parameters["toolCall"] as JsonObject ?? new JsonObject(), options);
            folder.SetStatus(ChatStatus.AwaitingPermission);
            FlushNow();
        }
        string? chosen;
        try { chosen = await answer.Task.WaitAsync(cancellationToken); }
        finally { lock (gate) permissions.Remove(requestId); }
        lock (gate)
        {
            folder.Settle(requestId, chosen is not null && options.FirstOrDefault(o => o.Id == chosen)?.Kind.StartsWith("allow", StringComparison.Ordinal) == true ? ChatPermissionDecision.Allowed : ChatPermissionDecision.Denied);
            if (folder.Header.Status == ChatStatus.AwaitingPermission && permissions.Count == 0) folder.SetStatus(ChatStatus.Running);
            FlushNow();
        }
        return new JsonObject { ["outcome"] = chosen is null ? new JsonObject { ["outcome"] = "cancelled" } : new JsonObject { ["outcome"] = "selected", ["optionId"] = chosen } };
    }

    /// <summary>Asks the user, on the chat's permission card with the change as a diff, before the client itself does something the agent did not ask permission for. True only when the user allowed it.</summary>
    public async Task<bool> AskAsync(string path, string why, string? oldText, string newText, CancellationToken cancellationToken)
    {
        var toolCall = new JsonObject
        {
            ["title"] = "Allow a write to " + path + "? " + why,
            ["kind"] = "edit",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = path, ["oldText"] = oldText, ["newText"] = newText })
        };
        var options = new JsonArray(
            new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
            new JsonObject { ["optionId"] = "reject", ["name"] = "Deny", ["kind"] = "reject_once" });
        var answer = await PermissionAsync(new JsonObject { ["toolCall"] = toolCall, ["options"] = options }, cancellationToken);
        return answer?["outcome"]?["optionId"]?.GetValue<string>() == "allow";
    }

    /// <summary>Resolves every waiting permission request as cancelled (the turn was cancelled or the agent ended).</summary>
    private void SettlePermissions(string? optionId)
    {
        List<TaskCompletionSource<string?>> waiting;
        lock (gate) waiting = [.. permissions.Values.Select(p => p.Answer)];
        foreach (var answer in waiting) answer.TrySetResult(optionId);
    }

    /// <summary>Answers a permission card: an allow picks allow_always when the user asked to remember and the agent offered it, else allow_once; a deny picks reject_once. An answer for this one time never becomes a lasting one.</summary>
    public void Answer(string requestId, bool allow, bool remember)
    {
        (TaskCompletionSource<string?> Answer, IReadOnlyList<AcpPermissionOption> Options) entry;
        lock (gate)
        {
            if (!permissions.TryGetValue(requestId, out entry)) throw new InvalidOperationException("That permission request is no longer waiting.");
        }
        string[] preference = allow ? (remember ? ["allow_always", "allow_once"] : ["allow_once"]) : ["reject_once"];
        var option = preference.Select(kind => entry.Options.FirstOrDefault(o => o.Kind == kind)).FirstOrDefault(o => o is not null);
        // An agent that offers no option of the wanted kind is answered as cancelled rather than guessed at.
        entry.Answer.TrySetResult(option?.Id);
    }

    /// <summary>Answers a permission card with the agent's own option, by id.</summary>
    public void AnswerOption(string requestId, string optionId)
    {
        (TaskCompletionSource<string?> Answer, IReadOnlyList<AcpPermissionOption> Options) entry;
        lock (gate)
        {
            if (!permissions.TryGetValue(requestId, out entry)) throw new InvalidOperationException("That permission request is no longer waiting.");
        }
        if (entry.Options.All(option => option.Id != optionId)) throw new InvalidOperationException("The agent did not offer that answer.");
        entry.Answer.TrySetResult(optionId);
    }

    /// <param name="now">While a turn runs: stop it and run this message first, as Send now on a queued message does; the other queued messages stay behind it, in order.</param>
    public async Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments, bool now = false)
    {
        string? queuedNow = null;
        lock (gate)
        {
            if (ShouldQueue())
            {
                var item = Enqueue(text, attachments);
                if (!now) return;
                queuedNow = item.Id;
            }
        }
        if (queuedNow is not null)
        {
            await SendQueuedNowAsync(queuedNow);
            return;
        }
        var active = Connected();
        var id = sessionId ?? throw new InvalidOperationException("The agent has no session yet.");
        // Reading files and asking Git happen here, off the lock.
        var prompt = await AcpPromptBuilder.BuildAsync(text, attachments, agent, cwd, life.Lifetime);
        lock (gate)
        {
            if (ShouldQueue())
            {
                Enqueue(text, attachments);
                return;
            }
            if (resuming is not null) throw new InvalidOperationException("Wait for the sign-in to finish. The message waiting for it is sent then.");
            folder.AddUser(text, attachments);
            foreach (var (level, note) in prompt.Notices) folder.Notice(level, note);
            folder.SetStatus(ChatStatus.Running);
            FlushNow();
        }
        var turn = new WaitingPrompt(text, attachments, prompt.Content);
        _ = life.Run(cancellationToken => TurnAsync(active, id, turn, cancellationToken));
    }

    private bool ShouldQueue()
    {
        var status = folder.Header.Status;
        return resuming is null && status is not (ChatStatus.Failed or ChatStatus.Exited) &&
            (status is ChatStatus.Starting or ChatStatus.Running or ChatStatus.AwaitingPermission || queuedPrompts.Count > 0);
    }

    // Callers hold the gate.
    private ChatUserItem Enqueue(string text, IReadOnlyList<ChatAttachment>? attachments)
    {
        var item = folder.AddUser(text, attachments, queued: true);
        queuedPrompts.Enqueue(new(item.Id, text, attachments));
        FlushNow();
        return item;
    }

    public void Dequeue(string itemId)
    {
        lock (gate)
        {
            if (!RemoveQueued(itemId)) throw new InvalidOperationException("That message is not queued.");
            folder.Remove(itemId);
            FlushNow();
        }
    }

    public void EditQueued(string itemId, string text)
    {
        lock (gate)
        {
            var old = queuedPrompts.FirstOrDefault(prompt => prompt.ItemId == itemId)
                ?? throw new InvalidOperationException("That message is not queued.");
            ReplaceQueued(old with { Text = text });
            folder.UpdateQueuedUser(itemId, text, old.Attachments, queued: true);
            FlushNow();
        }
    }

    public async Task SendQueuedNowAsync(string itemId)
    {
        bool interrupt;
        lock (gate)
        {
            var prompt = queuedPrompts.FirstOrDefault(candidate => candidate.ItemId == itemId)
                ?? throw new InvalidOperationException("That message is not queued.");
            RemoveQueued(itemId);
            var rest = queuedPrompts.ToArray();
            queuedPrompts.Clear();
            queuedPrompts.Enqueue(prompt);
            foreach (var queued in rest) queuedPrompts.Enqueue(queued);
            interrupt = folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission;
        }

        if (interrupt) await InterruptAsync();
        else
        {
            ChatRun? current;
            lock (gate) current = run;
            if (current is not null) _ = life.Run(_ => DrainQueuedPromptsAsync(current));
        }
    }

    // Callers hold the gate.
    private bool RemoveQueued(string itemId)
    {
        var prompts = queuedPrompts.ToArray();
        if (!prompts.Any(prompt => prompt.ItemId == itemId)) return false;
        queuedPrompts.Clear();
        foreach (var prompt in prompts.Where(prompt => prompt.ItemId != itemId)) queuedPrompts.Enqueue(prompt);
        return true;
    }

    // Callers hold the gate.
    private void ReplaceQueued(QueuedPrompt replacement)
    {
        var prompts = queuedPrompts.ToArray();
        queuedPrompts.Clear();
        foreach (var prompt in prompts) queuedPrompts.Enqueue(prompt.ItemId == replacement.ItemId ? replacement : prompt);
    }

    private async Task DrainQueuedPromptsAsync(ChatRun mine)
    {
        while (true)
        {
            QueuedPrompt queued;
            AcpClient active;
            string id;
            lock (gate)
            {
                if (Stale(mine) || waitingSignIn || resuming is not null || queuedPrompts.Count == 0 || folder.Header.Status != ChatStatus.Idle ||
                    client is not { } connected || sessionId is not { } session) return;
                queued = queuedPrompts.Dequeue();
                active = connected;
                id = session;
                folder.UpdateQueuedUser(queued.ItemId, queued.Text, queued.Attachments, queued: false);
                folder.SetStatus(ChatStatus.Running);
                FlushNow();
            }

            AcpPrompt prompt;
            try
            {
                prompt = await AcpPromptBuilder.BuildAsync(queued.Text, queued.Attachments, agent, cwd, mine.Token);
            }
            catch (OperationCanceledException) when (mine.Over) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                lock (gate)
                {
                    if (Stale(mine)) return;
                    folder.Notice(ChatNoticeLevel.Error, "The message could not be prepared: " + error.Message, ChatNoticeKinds.Failure, true);
                    folder.SetStatus(ChatStatus.Idle);
                    FlushNow();
                }
                continue;
            }

            lock (gate)
            {
                if (Stale(mine) || client != active) return;
                foreach (var (level, note) in prompt.Notices) folder.Notice(level, note);
                FlushNow();
            }
            await RunTurnAsync(active, id, new WaitingPrompt(queued.Text, queued.Attachments, prompt.Content), mine.Token);
        }
    }

    private AcpClient Connected()
    {
        lock (gate) return client ?? throw new InvalidOperationException("The agent is not running.");
    }

    private async Task TurnAsync(AcpClient active, string id, WaitingPrompt turn, CancellationToken cancellationToken)
    {
        await RunTurnAsync(active, id, turn, cancellationToken);
        ChatRun? current;
        lock (gate) current = run;
        if (current is not null) await DrainQueuedPromptsAsync(current);
    }

    /// <summary>
    /// One prompt turn. A refusal for want of a sign-in is not a failed turn: the prompt waits, the sign-in card shows, and the prompt is
    /// sent once the chat is ready again. True when the agent refused it so. The turn of the prompt a sign-in let through
    /// (<paramref name="resumedBy"/>) ends that sign-in as the chat is ready again, unless the agent refused it and
    /// <paramref name="restartFollows"/>.
    /// </summary>
    private async Task<bool> RunTurnAsync(AcpClient active, string id, WaitingPrompt turn, CancellationToken cancellationToken, object? resumedBy = null, bool restartFollows = false)
    {
        string? stop = null;
        string? failure = null;
        Exception? failed = null;
        var refused = false;
        // A prompt that waited for a sign-in is sent a second time: each request gets its own copy of the content.
        try { stop = await active.PromptAsync(id, turn.Content.DeepClone().AsArray(), cancellationToken); }
        catch (AcpClosedException) { return false; }
        catch (AcpException error) when (error.NeedsSignIn) { refused = true; }
        catch (AcpException error) { (failure, failed) = (error.Message, error); }
        catch (Exception error) when (error is IOException or OperationCanceledException) { (failure, failed) = (error.Message, error); }
        ChatAssistantItem? reply;
        lock (gate) reply = failed is null && !refused && stop == "end_turn" && !cancelRequested && active == client ? folder.OnlyReply() : null;
        // A failure that names an MCP server may be a missing sign-in, whether the agent reports it as an error or as its reply.
        IAcpTransport? spoke;
        lock (gate) spoke = transportOf;
        var mcp = failed is not null ? await McpProblemAsync(Words(failed, spoke), reply: false, cancellationToken)
            : reply is not null ? await McpProblemAsync(reply.Text, reply: true, cancellationToken) : null;
        if (mcp is not null) (refused, failed, failure) = (true, null, null);
        var found = refused && mcp is null ? await FindSignInAsync() : null;
        bool echo;
        lock (gate) echo = cancelRequested && failure is not null && AcpFolder.IsCancelEcho(failure);
        IAcpTransport? owner;
        lock (gate) owner = transportOf;
        var described = failed is not null && !echo ? await DescribeAsync(AcpStep.Prompt, failed, owner) : null;
        lock (gate)
        {
            var cancelled = cancelRequested;
            cancelRequested = false;
            // An agent that answers the user's own stop with an error or a line of text saying "cancelled" is echoing it: "Interrupted" says it once.
            if (cancelled && failure is not null && AcpFolder.IsCancelEcho(failure)) (failure, stop) = (null, "cancelled");
            if (cancelled && stop == "cancelled") folder.DropCancelEcho();
            // The turn of an agent the chat no longer listens to ends nothing here.
            if (active != client) return refused;
            folder.CloseStreaming();
            if (refused)
            {
                folder.SettleOpenTools();
                (waiting, waitingShown, waitingSignIn) = (turn, true, true);
                waitingMcp = null;
                if (mcp is not null)
                {
                    if (reply is not null) folder.Remove(reply.Id);
                    restartFresh = folder.Items.OfType<ChatUserItem>().Count() == 1;
                    AddMcpNotice(mcp);
                }
                else if (!quietRefusal) AddSignInNotice(found);
                if (folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed)) folder.SetStatus(ChatStatus.Idle);
                if (resumedBy is not null && resuming == resumedBy && !restartFollows) resuming = null;
                FlushNow();
                return true;
            }
            if (resumedBy is not null && resuming == resumedBy) resuming = null;
            if (failure is null) (waitingSignIn, waitingMcp, restartFresh) = (false, null, false);
            if (failure is not null || stop is "cancelled" or "refusal") folder.SettleOpenTools();
            if (failure is not null) folder.Notice(ChatNoticeLevel.Error, described?.Line ?? "The turn failed: " + failure, ChatNoticeKinds.Failure, true, detail: described?.Detail);
            else if (stop == "refusal") folder.Notice(ChatNoticeLevel.Error, "The agent refused to continue.", ChatNoticeKinds.Failure, false);
            else if (stop == "cancelled") folder.Notice(ChatNoticeLevel.Info, "Interrupted", ChatNoticeKinds.Interrupt);
            else if (stop == "max_tokens") folder.Notice(ChatNoticeLevel.Warning, "The turn stopped at the token limit.");
            else if (stop == "max_turn_requests") folder.Notice(ChatNoticeLevel.Warning, "The turn stopped at the agent's request limit.");
            if (folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed)) folder.SetStatus(ChatStatus.Idle);
            FlushNow();
        }
        return false;
    }

    /// <summary>
    /// The card's Sign in with button: the agent signs in on this chat's own connection, as the protocol has it (a chat whose agent is gone
    /// starts it again first). It answers at once; the chat reports the rest, so no call waits for the user to finish in the browser
    /// (a remote client's calls have a deadline).
    /// </summary>
    public void SignIn(string methodId)
    {
        var mine = new object();
        lock (gate)
        {
            if (!waitingSignIn) throw new InvalidOperationException("This chat is not waiting for a sign-in.");
            if (resuming is not null) throw new InvalidOperationException("A sign-in is already under way.");
            if (agent is { } known && known.AuthMethods.FirstOrDefault(method => method.Id == methodId) is not { Terminal: false })
                throw new InvalidOperationException("The agent does not offer that sign-in here.");
            resuming = mine;
            folder.Notice(ChatNoticeLevel.Info, "Finish the sign-in in the agent's own window, for example your browser. The chat continues when it works.");
            FlushNow();
        }
        _ = life.Run(cancellationToken => ResumeAsync(mine, methodId, cancellationToken));
    }

    /// <summary>
    /// After a sign-in made outside this chat (the settings, a terminal, or the user's Try again): a chat that waits for one starts its agent
    /// again and goes on. The protocol asks a client to reconnect after a terminal login, and an agent may read a stored login only when it
    /// starts. False when the chat was not waiting or is already resuming.
    /// </summary>
    public bool Retry()
    {
        var mine = new object();
        lock (gate)
        {
            if (!waitingSignIn || resuming is not null || run is null) return false;
            resuming = mine;
        }
        _ = life.Run(cancellationToken => ResumeAsync(mine, "", cancellationToken));
        return true;
    }

    private bool Alive => client is not null && folder.Header.Status is not ChatStatus.Exited;

    private async Task ResumeAsync(object mine, string methodId, CancellationToken cancellationToken)
    {
        try
        {
            if (methodId.Length == 0)
            {
                await RestartAgentAsync();
                await SendWaitingAsync(mine, allowRestart: false);
                return;
            }
            AcpClient? active;
            lock (gate) active = Alive ? client : null;
            if (active is null)
            {
                await RestartAgentAsync(quiet: true);
                lock (gate) active = Alive ? client : null;
                if (active is null) return;
            }
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(SignInLimit);
                try { await active.AuthenticateAsync(methodId, limit.Token); }
                catch (Exception error) when (error is AcpException or IOException or OperationCanceledException or InvalidOperationException)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    // The agent's words can hold a sign-in address or a code: only the kind of failure is logged, and the card says it plainly.
                    log("the sign-in did not finish: " + (error is AcpException { Code: var code } ? "the agent answered error " + code : error is OperationCanceledException ? "it took too long" : error.GetType().Name));
                    lock (gate)
                    {
                        folder.Notice(ChatNoticeLevel.Warning, error is OperationCanceledException ? "The sign-in took too long. Choose a sign-in to try again." : "The sign-in did not work. Choose a sign-in to try again.");
                        FlushNow();
                    }
                    return;
                }
            }
            if (!await OpenSessionAfterSignInAsync(active, cancellationToken)) return;
            await SendWaitingAsync(mine, allowRestart: true);
        }
        finally
        {
            lock (gate)
            {
                if (resuming == mine) resuming = null;
                // A later sign-in keeps its own quiet refusal.
                if (resuming is null) quietRefusal = false;
            }
            await DrainAfterSignInAsync();
        }
    }

    private async Task DrainAfterSignInAsync()
    {
        ChatRun? current;
        lock (gate) current = run;
        if (current is not null) await DrainQueuedPromptsAsync(current);
    }

    /// <summary>
    /// After the agent said the sign-in worked: a chat whose start was refused opens its session on the same connection. An agent may answer
    /// before the login is usable, so a refusal is asked again a few times; then the agent is started again, which reads a stored login.
    /// False when the chat is still not ready (the card says so).
    /// </summary>
    private async Task<bool> OpenSessionAfterSignInAsync(AcpClient active, CancellationToken cancellationToken)
    {
        ChatRun? mine;
        lock (gate)
        {
            if (active != client || sessionId is not null) return true;
            mine = run;
        }
        if (mine is null) return false;
        var state = new StartState();
        foreach (var delay in SettleDelays.Prepend(TimeSpan.Zero))
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
            lock (gate) if (Stale(mine)) return false;
            try
            {
                var info = agent!;
                var setup = Handed(link is null ? new AcpSessionSetup(null, null) : await link.Setup(mine.Token));
                string? stored;
                lock (gate) stored = target;
                if (await OpenSessionAsync(active, info, setup, stored, mine, state) is not { } session) return false;
                lock (gate)
                {
                    if (Stale(mine)) return false;
                    folder.ApplyModes(session["modes"] as JsonObject);
                    folder.ApplyModels(session["models"] as JsonObject);
                    folder.ApplyConfig(session["configOptions"] as JsonArray);
                    folder.Update(header => header with { SessionId = sessionId, Version = info.Version, Title = header.Title ?? info.Name, NoResume = info.ResumeSupport == AcpResume.None });
                    folder.SetStatus(ChatStatus.Idle);
                    if (waiting is null) (waitingSignIn, waitingMcp, resuming) = (false, null, null);
                    FlushNow();
                }
                Action? report;
                lock (gate) report = onStarted;
                report?.Invoke();
                await ApplyDefaultModeAsync();
                return true;
            }
            catch (AcpException error) when (error.NeedsSignIn)
            {
                lock (gate) if (!Stale(mine)) Restored(state, null);
            }
            catch (Exception error) when (error is AcpException or IOException or InvalidOperationException)
            {
                IAcpTransport? owner;
                lock (gate) owner = transportOf;
                var failure = await DescribeAsync(state.Step, error, owner);
                lock (gate)
                {
                    if (Stale(mine)) return false;
                    Restored(state, failure);
                    folder.SetStatus(ChatStatus.Failed, failure.Line, failure.Detail);
                    FlushNow();
                }
                return false;
            }
        }
        await RestartAgentAsync();
        lock (gate) return sessionId is not null && Alive;
    }

    /// <summary>Starts the agent again for this chat, resuming its session when there is one, and waits until that start has ended.</summary>
    private async Task RestartAgentAsync(bool quiet = false)
    {
        string? resume;
        lock (gate)
        {
            if (restartFresh) sessionId = target = null;
            restartFresh = false;
            resume = sessionId ?? target;
            quietRefusal = quiet;
        }
        Begin();
        Action? report;
        lock (gate) report = onStarted;
        await StartAsync(resume, report);
        lock (gate)
        {
            quietRefusal = false;
            if (resume is not null && sessionId is not null && sessionId != resume)
            {
                folder.Notice(ChatNoticeLevel.Info, "The agent started a new conversation. It does not know the earlier messages.");
                FlushNow();
            }
        }
    }

    /// <summary>Sends the prompt the agent refused, once. When the agent refuses it again after a sign-in on this connection, it is started again first.</summary>
    private async Task SendWaitingAsync(object mine, bool allowRestart)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            WaitingPrompt? turn;
            AcpClient? active;
            string? id;
            lock (gate)
            {
                (turn, active, id) = (waiting, Alive ? client : null, sessionId);
                // A chat whose session opened with nothing waiting is no longer resuming: a prompt refused since is the user's own turn.
                if (resuming != mine || turn is null || active is null || id is null || folder.Header.Status is not ChatStatus.Idle) return;
                waiting = null;
                if (!waitingShown) folder.AddUser(turn.Text, turn.Attachments);
                waitingShown = true;
                quietRefusal = allowRestart && attempt == 0;
                folder.SetStatus(ChatStatus.Running);
                FlushNow();
            }
            var last = !allowRestart || attempt > 0;
            if (!await RunTurnAsync(active, id, turn, life.Lifetime, mine, restartFollows: !last) || last) return;
            await RestartAgentAsync();
        }
    }

    /// <summary>session/cancel; waiting permission requests are answered as cancelled, as the protocol requires.</summary>
    public async Task InterruptAsync()
    {
        AcpClient? active;
        string? id;
        lock (gate)
        {
            (active, id) = (client, sessionId);
            if (folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission) cancelRequested = true;
        }
        if (active is null || id is null) return;
        SettlePermissions(null);
        try { await active.CancelAsync(id); } catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    /// <summary>Remembers the modes the agent listed and, for a default the agent offers, switches to it. A refusal is logged and the agent's own mode stays.</summary>
    private async Task ApplyDefaultModeAsync()
    {
        IReadOnlyList<ChatMode> modes;
        string? current;
        lock (gate) { modes = folder.Header.PermissionModes; current = folder.Header.PermissionMode; }
        // The mode tereditor adds is not one of the agent's, and under it the agent's own mode asks nothing.
        var bypassed = current == AcpPermissions.Bypass;
        modes = [.. modes.Where(mode => mode.Key != AcpPermissions.Bypass)];
        if (modes.Count == 0) return;
        modesSeen?.Invoke(modes);
        if (bypassed) return;
        if (defaultMode is not { Length: > 0 } wanted || wanted == current || modes.All(mode => mode.Key != wanted)) return;
        try { await SetModeAsync(wanted); }
        catch (Exception error) when (error is InvalidOperationException or IOException or AcpException) { log("could not switch to the default mode: " + error.Message); }
    }

    /// <summary>The mode goes through the config option that sets it when the agent offers one, else through <c>session/set_mode</c>.</summary>
    public async Task<ChatHeader> SetModeAsync(string value)
    {
        if (await SwitchBypassAsync(value) is { } switched) return switched;
        var active = Connected();
        string? configId;
        lock (gate) configId = folder.ModeConfigId;
        if (configId is not null) return await SetOptionAsync(configId, value, "mode");
        try { await active.SetModeAsync(sessionId!, value, life.Lifetime); }
        catch (AcpException error) { throw new InvalidOperationException("The agent did not change mode: " + error.Message); }
        lock (gate) { folder.Update(header => header with { PermissionMode = value }); FlushNow(); return folder.Header; }
    }

    // Bypass is a launch argument: turning it on or off starts the agent again on the same session, then picks the mode. Null when the change is
    // one between the agent's own modes.
    private async Task<ChatHeader?> SwitchBypassAsync(string value)
    {
        var on = value == AcpPermissions.Bypass;
        lock (gate)
        {
            if (!folder.OffersBypass) return on ? throw new InvalidOperationException("This chat cannot bypass permissions.") : null;
            if (on == (Bypass == true)) return on ? folder.Header : null;
            if (folder.Header.Status is ChatStatus.Starting or ChatStatus.Running or ChatStatus.AwaitingPermission)
                throw new InvalidOperationException("Wait for the agent to finish, or stop it, before you turn Bypass permissions on or off.");
            Bypass = on;
        }
        BypassChanged?.Invoke(on);
        await RestartAgentAsync();
        string? current;
        bool listed;
        lock (gate) (current, listed) = (folder.Header.PermissionMode, folder.Header.PermissionModes.Any(mode => mode.Key == value));
        return !on && listed && current != value ? await SetModeAsync(value) : Header;
    }

    /// <summary>The model goes through the config option that sets it when the agent offers one, else through <c>session/set_model</c>.</summary>
    public async Task<ChatHeader> SetModelAsync(string value)
    {
        var active = Connected();
        string? configId;
        lock (gate) configId = folder.ModelConfigId;
        if (configId is not null) return await SetOptionAsync(configId, value, "model");
        try { await active.SetModelAsync(sessionId!, value, life.Lifetime); }
        catch (AcpException error) { throw new InvalidOperationException("The agent did not change model: " + error.Message); }
        lock (gate) { folder.Update(header => header with { Model = value }); FlushNow(); return folder.Header; }
    }

    /// <summary>session/set_config_option. The answer is the full set of options as they now stand; an agent that answers with none is taken at its word for this one value.</summary>
    public async Task<ChatHeader> SetOptionAsync(string configId, string value, string what = "option")
    {
        var active = Connected();
        bool boolean;
        lock (gate) boolean = folder.IsBoolean(configId);
        JsonNode? answer;
        try { answer = await active.SetConfigOptionAsync(sessionId!, configId, value, life.Lifetime, boolean); }
        catch (AcpException error) { throw new InvalidOperationException($"The agent did not change the {what}: " + error.Message); }
        lock (gate)
        {
            if (answer?["configOptions"] is JsonArray options) folder.ApplyConfig(options);
            else folder.SetCurrent(configId, value);
            FlushNow();
            return folder.Header;
        }
    }

    public string? ItemDetail(string id)
    {
        lock (gate) return folder.Detail(id);
    }

    private void ScheduleFlush()
    {
        if (flushing) return;
        flushing = true;
        _ = life.Run(async cancellationToken =>
        {
            await Task.Delay(FlushInterval, cancellationToken);
            lock (gate) FlushNow();
        });
    }

    private void Push(ChatPush push) => life.Post(() => publish(push));

    // Callers hold the gate.
    private void FlushNow()
    {
        flushing = false;
        var (items, removed, reset, header) = folder.Drain();
        if (reset) Push(new ChatResetPush(workspaceId, chatId));
        foreach (var id in removed) Push(new ChatRemovePush(workspaceId, chatId, id));
        foreach (var item in items) Push(new ChatItemPush(workspaceId, chatId, item));
        if (header || reset) Push(new ChatHeaderPush(workspaceId, chatId, folder.Header));
    }

    /// <summary>
    /// Ends the agent and cancels what waits. A start still under way is over at once; whatever it still connects is disposed, and
    /// disposal awaits it.
    /// </summary>
    public async Task CloseAsync()
    {
        SettlePermissions(null);
        var ended = life.End();
        lock (gate)
        {
            (run, client) = (null, null);
            folder.SetStatus(ChatStatus.Exited);
            FlushNow();
        }
        await ended;
        // What the agent was lent (its terminals) goes after the connection that used it.
        (Methods as IDisposable)?.Dispose();
        await life.Flushed();
    }

    /// <summary>Closes the chat and returns once every task it started has ended; nothing is pushed afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        await life.DisposeAsync();
        // Again for a request that was still being served: it has ended now.
        (Methods as IDisposable)?.Dispose();
    }
}

/// <summary>The client methods an agent may call (fs/*, terminal/*), served by the host from the workspace.</summary>
internal interface IAcpClientMethods
{
    Task<JsonNode?> HandleAsync(string method, JsonObject parameters, CancellationToken cancellationToken);
}