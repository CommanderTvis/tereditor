using System.Text.Json.Nodes;

using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// One chat on one ACP agent: the transport, the client, the conversation it folds into and the permission requests waiting for the user.
/// The agent is untrusted: everything it asks the client for goes through <see cref="IAcpClientMethods"/>. Its <see cref="ChatLifecycle"/>
/// holds the connection and every task; pushes are posted under the gate and leave outside it, in order.
/// </summary>
internal sealed class AcpChatSession : IAsyncDisposable, IAcpClientHandler
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(16);

    private readonly Lock gate = new();
    private readonly AcpFolder folder = new();
    private readonly string workspaceId, chatId, cwd;
    private readonly Action<ChatPush> publish;
    private readonly Action<string> log;
    private readonly Func<CancellationToken, Task<IAcpTransport>> connect;
    private readonly Dictionary<string, (TaskCompletionSource<string?> Answer, IReadOnlyList<AcpPermissionOption> Options)> permissions = [];
    private readonly ChatLifecycle life;
    // The start whose agent the chat listens to, and the client of that agent; both null once the chat was closed.
    private ChatRun? run;
    private AcpClient? client;
    private AcpAgentInfo? agent;
    private string? sessionId;
    private int requests;
    private bool flushing;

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
        lock (gate) mine = run;
        if (mine is null) return Task.CompletedTask;
        return life.Start(mine, async () =>
        {
            await ConnectAsync(mine, resume);
            started?.Invoke();
        });
    }

    private async Task ConnectAsync(ChatRun mine, string? resume)
    {
        try
        {
            var transport = await connect(mine.Token);
            if (!await life.Hold(mine, () => transport.DisposeAsync())) return;
            var connected = new AcpClient(transport.FromAgent, transport.ToAgent, this);
            if (!await life.Hold(mine, () => connected.DisposeAsync())) return;
            lock (gate)
            {
                if (Stale(mine)) return;
                client = connected;
            }
            _ = life.Run(cancellationToken => WatchAsync(mine, connected, transport, cancellationToken));
            var info = await connected.InitializeAsync("tereditor", "0.1", mine.Token);
            lock (gate)
            {
                if (Stale(mine)) return;
                agent = info;
            }
            answered?.Invoke(new AcpAnswer(info.AuthMethods, await AccountsAsync(connected, info, mine.Token)));
            var setup = link?.Setup() ?? new AcpSessionSetup(null, null);
            link?.Seen(setup.Support(info));
            JsonObject session;
            if (resume is { Length: > 0 } && info.LoadSession)
            {
                lock (gate)
                {
                    if (Stale(mine)) return;
                    folder.Clear();
                    FlushNow();
                }
                session = await connected.LoadSessionAsync(resume, cwd, mine.Token, setup.McpServers(info), setup.SystemPrompt(info));
                lock (gate)
                {
                    if (Stale(mine)) return;
                    sessionId = resume;
                }
            }
            else
            {
                session = await connected.NewSessionAsync(cwd, mine.Token, setup.McpServers(info), setup.SystemPrompt(info));
                lock (gate)
                {
                    if (Stale(mine)) return;
                    sessionId = AcpFolder.Str(session, "sessionId");
                }
            }
            lock (gate)
            {
                if (Stale(mine)) return;
                folder.ApplyModes(session["modes"] as JsonObject);
                folder.ApplyModels(session["models"] as JsonObject);
                folder.ApplyConfig(session["configOptions"] as JsonArray);
                folder.Update(header => header with { SessionId = sessionId, Version = info.Version, Title = header.Title ?? info.Name });
                if (folder.Header.Status == ChatStatus.Starting) folder.SetStatus(ChatStatus.Idle);
                FlushNow();
            }
            await ApplyDefaultModeAsync();
        }
        catch (OperationCanceledException) when (mine.Over) { }
        catch (Exception error) when (error is AcpException or AcpVersionException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            if (mine.Over) return;
            var needsSignIn = error is AcpException { NeedsSignIn: true };
            AcpSignInInfo? found = null;
            if (needsSignIn && signIn is not null)
            {
                // Detection runs processes and reads files, so it happens before the lock is taken.
                try { found = await signIn(); }
                catch (Exception failure) when (failure is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException) { log("could not work out where the sign-in comes from: " + failure.Message); }
            }
            lock (gate)
            {
                if (Stale(mine)) return;
                if (needsSignIn) AddSignInNotice(found);
                folder.SetStatus(ChatStatus.Failed, error is System.ComponentModel.Win32Exception ? "The agent program was not found." : error.Message);
                if (error is AcpRuntimeOffException off) folder.Update(header => header with { RuntimeOffer = new(off.Kind, off.Runtime) });
                FlushNow();
            }
        }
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

    // The failed-start card says where the sign-in can come from and offers the agent's own terminal login; it is only text and one action.
    private void AddSignInNotice(AcpSignInInfo? found)
    {
        var text = new System.Text.StringBuilder("The agent needs you to sign in.");
        ChatNoticeAction? action = null;
        var requests = new List<ChatNoticeRequest>();
        if (found is not null)
        {
            text.Append("\nSigns in with:");
            foreach (var line in found.Display()) text.Append("\n- ").Append(line);
            text.Append("\nWhy: ").Append(found.Why);
            if (found.Terminal is { } terminal) action = new ChatNoticeAction(terminal.Label is { Length: > 0 } label ? "Run in terminal: " + label : "Run in terminal", terminal.CommandLine!);
            foreach (var method in found.Authenticable) requests.Add(new ChatNoticeRequest("Sign in with " + method.Name, new AcpAuthenticateParams(found.AgentId, method.Id).Encode()));
        }
        else if (agent is not null)
            text.Append(' ').Append(string.Join("; ", agent.AuthMethods.Select(method => method.Name + (method.Description is { Length: > 0 } d ? " (" + d + ")" : ""))));
        text.Append(requests.Count > 0 ? "\nChoose a sign-in below; the chat starts again when it works." : action is null ? "\nSign in with the agent's own tool, then reopen this chat." : "\nSign in in the terminal, then reopen this chat.");
        folder.Notice(ChatNoticeLevel.Warning, text.ToString(), ChatNoticeKinds.Failure, action: action, requests: requests);
    }

    private async Task WatchAsync(ChatRun mine, AcpClient watched, IAcpTransport owner, CancellationToken cancellationToken)
    {
        await watched.Closed.WaitAsync(cancellationToken);
        if (mine.Over) return;
        SettlePermissions(null);
        (Methods as IDisposable)?.Dispose();
        lock (gate)
        {
            if (Stale(mine) || folder.Header.Status is ChatStatus.Failed) return;
            var detail = owner.ErrorTail;
            folder.SetStatus(ChatStatus.Exited, detail.Length > 0 ? detail : "The agent exited.");
            folder.Notice(ChatNoticeLevel.Error, "The agent exited" + (detail.Length > 0 ? ": " + detail : "."), ChatNoticeKinds.Failure, true);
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

    private async Task<JsonNode?> PermissionAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var options = (parameters["options"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(option => new AcpPermissionOption(AcpFolder.Str(option, "optionId"), AcpFolder.Str(option, "name"), AcpFolder.Str(option, "kind"))).ToArray();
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

    /// <summary>Answers a permission card: an allow picks allow_always when the user asked to remember and the agent offered it, else allow_once; a deny picks reject_once.</summary>
    public void Answer(string requestId, bool allow, bool remember)
    {
        (TaskCompletionSource<string?> Answer, IReadOnlyList<AcpPermissionOption> Options) entry;
        lock (gate)
        {
            if (!permissions.TryGetValue(requestId, out entry)) throw new InvalidOperationException("That permission request is no longer waiting.");
        }
        string[] preference = allow ? (remember ? ["allow_always", "allow_once"] : ["allow_once", "allow_always"]) : ["reject_once", "reject_always"];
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

    public async Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments)
    {
        var active = Connected();
        var id = sessionId ?? throw new InvalidOperationException("The agent has no session yet.");
        // Reading files and asking Git happen here, off the lock.
        var prompt = await AcpPromptBuilder.BuildAsync(text, attachments, agent, cwd, life.Lifetime);
        lock (gate)
        {
            if (folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission) throw new InvalidOperationException("Wait for the agent to finish its turn, or interrupt it.");
            folder.AddUser(text, attachments);
            foreach (var (level, note) in prompt.Notices) folder.Notice(level, note);
            folder.SetStatus(ChatStatus.Running);
            FlushNow();
        }
        _ = life.Run(cancellationToken => TurnAsync(active, id, prompt.Content, cancellationToken));
    }

    private AcpClient Connected()
    {
        lock (gate) return client ?? throw new InvalidOperationException("The agent is not running.");
    }

    private async Task TurnAsync(AcpClient active, string id, JsonArray content, CancellationToken cancellationToken)
    {
        string? stop = null;
        string? failure = null;
        try { stop = await active.PromptAsync(id, content, cancellationToken); }
        catch (AcpClosedException) { return; }
        catch (AcpException error) { failure = error.Message; }
        catch (Exception error) when (error is IOException or OperationCanceledException) { failure = error.Message; }
        lock (gate)
        {
            // The turn of an agent the chat no longer listens to ends nothing here.
            if (active != client) return;
            folder.CloseStreaming();
            if (failure is not null || stop is "cancelled" or "refusal") folder.SettleOpenTools();
            if (failure is not null) folder.Notice(ChatNoticeLevel.Error, "The turn failed: " + failure, ChatNoticeKinds.Failure, true);
            else if (stop == "refusal") folder.Notice(ChatNoticeLevel.Error, "The agent refused to continue.", ChatNoticeKinds.Failure, false);
            else if (stop == "cancelled") folder.Notice(ChatNoticeLevel.Info, "Interrupted", ChatNoticeKinds.Interrupt);
            else if (stop == "max_tokens") folder.Notice(ChatNoticeLevel.Warning, "The turn stopped at the token limit.");
            else if (stop == "max_turn_requests") folder.Notice(ChatNoticeLevel.Warning, "The turn stopped at the agent's request limit.");
            if (folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed)) folder.SetStatus(ChatStatus.Idle);
            FlushNow();
        }
    }

    /// <summary>session/cancel; waiting permission requests are answered as cancelled, as the protocol requires.</summary>
    public async Task InterruptAsync()
    {
        AcpClient? active;
        string? id;
        lock (gate) (active, id) = (client, sessionId);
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
        if (modes.Count == 0) return;
        modesSeen?.Invoke(modes);
        if (defaultMode is not { Length: > 0 } wanted || wanted == current || modes.All(mode => mode.Key != wanted)) return;
        try { await SetModeAsync(wanted); }
        catch (Exception error) when (error is InvalidOperationException or IOException or AcpException) { log("could not switch to the default mode: " + error.Message); }
    }

    /// <summary>The mode goes through the config option that sets it when the agent offers one, else through <c>session/set_mode</c>.</summary>
    public async Task<ChatHeader> SetModeAsync(string value)
    {
        var active = Connected();
        string? configId;
        lock (gate) configId = folder.ModeConfigId;
        if (configId is not null) return await SetOptionAsync(configId, value, "mode");
        try { await active.SetModeAsync(sessionId!, value, life.Lifetime); }
        catch (AcpException error) { throw new InvalidOperationException("The agent did not change mode: " + error.Message); }
        lock (gate) { folder.Update(header => header with { PermissionMode = value }); FlushNow(); return folder.Header; }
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
        var (items, reset, header) = folder.Drain();
        if (reset) Push(new ChatResetPush(workspaceId, chatId));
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