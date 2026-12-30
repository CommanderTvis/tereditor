using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.Plugins.ClaudeCode.Host.Chat;

/// <summary>What survives an app restart about a chat: enough to respawn it under its session with the choices it had.</summary>
/// <remarks>An unknown key is dropped, so a record saved by an older build (its <c>advisor</c>) still loads, and so do the others in its file.</remarks>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip)]
internal sealed record ChatRecord(string WorkspaceId, string ChatId)
{
    public string? SessionId { get; init; }
    public string? Cwd { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? PermissionMode { get; init; }
    public bool? Chrome { get; init; }
    /// <summary>Whether the chat's session runs in code mode, which it can be resumed in only when it is on again. Null reads as off.</summary>
    public bool? CodeMode { get; init; }
    public string? Title { get; init; }
    /// <summary>A fork that has not started yet: the session it continues from and the prompt it branches before.</summary>
    public string? ForkOf { get; init; }
    public string? ForkBefore { get; init; }
}

/// <summary>How one spawn continues the conversation.</summary>
internal sealed record ChatSpawn(string? SessionId, string? Resume, bool Fork, string? ResumeAt);

/// <summary>The command line, environment and directory of one spawn, as the host's launch rules compose them.</summary>
internal sealed record ChatLaunch(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string Cwd)
{
    /// <summary>Debug mode: the spawn's raw traffic goes to the chat's debug log.</summary>
    public bool Debug { get; init; }
}

/// <summary>What a session needs from the host that owns it.</summary>
internal sealed record ChatDeps(
    Func<ChatRecord, ChatSpawn, ChatLaunch> Launch,
    Action<ChatPush> Push,
    Action<ClaudeCodeStatusPush> Status,
    Action<ChatRecord> Save,
    Action<string> Warn,
    Func<ChatRecord, CancellationToken, Task<(IReadOnlyDictionary<string, string> Environment, string Cwd)>> Shell,
    Func<string, IReadOnlyList<ClaudeMcpState>> McpStates);

/// <summary>
/// One chat: the headless child, the folder that turns its messages into items, the control requests in flight and the
/// pushes that tell the view what changed. Everything the child says is folded under one lock. Its <see cref="ChatLifecycle"/>
/// holds the child and every task; pushes and status reports are posted under the lock and run outside it, in order. The chat's record is
/// saved under the lock, not with the pushes: a save queued behind them could miss a host that is stopping.
/// </summary>
internal sealed class ClaudeChatSession(ChatRecord initial, ChatDeps deps) : IChatMemory
{
    void IChatMemory.Measure(ref ChatMemoryTally tally)
    {
        lock (gate) folder.Measure(ref tally);
    }

    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(16);

    private readonly Lock gate = new();
    private readonly ChatFolder folder = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> controls = [];
    private readonly ChatLifecycle life = new(deps.Warn);
    private readonly List<ShellEntry> shells = [];
    private readonly List<SideEntry> sides = [];
    private ChatRecord record = initial;
    private ChatProcess? process;
    // The start whose child the chat listens to; null once the chat was closed.
    private ChatRun? run;
    private bool awaitingNewSession;
    private long controlSequence;
    private int flushing;
    private bool closed;

    public string ChatId => record.ChatId;

    public ChatHeader Header
    {
        get { lock (gate) return folder.Header; }
    }

    public ChatRecord Record
    {
        get { lock (gate) return record; }
    }

    /// <summary>The conversation so far as pushes, the same list a late subscriber replays.</summary>
    public IReadOnlyList<ChatPush> Snapshot()
    {
        lock (gate)
            return [.. folder.Items.Select(item => (ChatPush)new ChatItemPush(record.WorkspaceId, record.ChatId, item)), new ChatHeaderPush(record.WorkspaceId, record.ChatId, folder.Header)];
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

    /// <summary>The running child's process id, or null when none runs.</summary>
    public int? Pid
    {
        get { lock (gate) return process is { } running && !closed ? running.Pid : null; }
    }

    public bool Active
    {
        get { lock (gate) return !closed && folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed); }
    }

    /// <summary>Marks the chat as starting at once, so the header an open returns is never the stale one of a chat that exited.</summary>
    public ChatHeader Begin()
    {
        var mine = life.Begin();
        lock (gate)
        {
            Take(mine, "Claude Code is restarting.");
            folder.SetStatus(ChatStatus.Starting);
            FlushNow();
            return folder.Header;
        }
    }

    // Callers hold the gate. What an earlier start made is no longer the chat's: the lifecycle releases it.
    private void Take(ChatRun mine, string reason)
    {
        if (mine.Over) return;
        run = mine;
        process = null;
        FailControls(reason);
    }

    // Callers hold the gate.
    private void FailControls(string reason)
    {
        foreach (var pending in controls.Values) pending.TrySetException(new IOException(reason));
        controls.Clear();
    }

    // Callers hold the gate. Nothing a start that is over, or replaced, says or does reaches the chat.
    private bool Stale(ChatRun mine) => mine != run || mine.Over;

    /// <summary>
    /// Brings up what <see cref="Begin"/> marked as starting: replays the transcript of the session it resumes into the items first,
    /// so the view has the conversation before the child is ready, then spawns. Runs off the caller's thread; a chat closed since
    /// does nothing.
    /// </summary>
    public Task StartAsync(ChatSpawn spawn, string? transcript, string? stopBefore = null)
    {
        ChatRun? mine;
        lock (gate) mine = run;
        return mine is null ? Task.CompletedTask : StartAsync(mine, spawn, transcript, stopBefore);
    }

    private Task StartAsync(ChatRun mine, ChatSpawn spawn, string? transcript, string? stopBefore) => life.Start(mine, async () =>
    {
        try
        {
            lock (gate)
            {
                if (Stale(mine)) return;
                folder.SetHeader(header => header with
                {
                    SessionId = record.SessionId ?? header.SessionId,
                    Cwd = record.Cwd ?? header.Cwd ?? record.WorkspaceId,
                    Model = record.Model ?? header.Model,
                    Effort = record.Effort ?? header.Effort,
                    PermissionMode = record.PermissionMode ?? header.PermissionMode,
                    Title = record.Title ?? header.Title
                });
                if (transcript is not null)
                {
                    folder.Clear();
                    Push(new ChatResetPush(record.WorkspaceId, record.ChatId));
                    var replayed = ChatTranscript.Replay(folder, transcript, stopBefore, mine.Token);
                    // Branching before a prompt continues from the message that preceded it; with none, the branch starts afresh.
                    if (stopBefore is not null)
                        spawn = replayed.LastUuid is { } at ? spawn with { ResumeAt = at } : new ChatSpawn(Guid.NewGuid().ToString(), null, false, null);
                }
                folder.SetStatus(ChatStatus.Starting);
                FlushNow();
            }
            await SpawnAsync(mine, spawn);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Fail(mine, "Could not start Claude Code: " + error.Message);
        }
    });

    private async Task SpawnAsync(ChatRun mine, ChatSpawn spawn)
    {
        ChatRecord current;
        lock (gate)
        {
            if (Stale(mine)) return;
            current = record;
            awaitingNewSession = false;
            stderrTail.Clear();
        }
        var launch = deps.Launch(current, spawn);
        ChatDebugLog? log;
        lock (gate)
        {
            // The chat may have been closed while the command line was composed: then nothing is started for it.
            if (Stale(mine)) return;
            folder.SetHeader(header => header with { Chrome = launch.Arguments.Contains("--chrome"), CanSendQueuedNow = true, CanRunShell = true, DebugLog = launch.Debug });
            log = debugLog = launch.Debug ? debugLog ?? NewDebugLog() : null;
            folder.AllowBypass = current.PermissionMode == "bypassPermissions" || launch.Arguments.Any(argument => argument is "--dangerously-skip-permissions" or "--allow-dangerously-skip-permissions");
        }
        var started = ChatProcess.Start(launch.Executable, launch.Arguments, launch.Environment, launch.Cwd,
            line => OnLineAsync(mine, line), text => OnError(mine, text), log is null ? null : (direction, text) => RecordDebug(log, direction, text));
        if (!await life.Hold(mine, () => new ValueTask(started.StopAsync()))) return;
        lock (gate)
        {
            if (Stale(mine)) return;
            process = started;
        }
        // The wait ends with the session too: something the child left behind can keep its output open for ever.
        _ = life.Run(async cancellationToken => OnExit(mine, await started.Exited.WaitAsync(cancellationToken)));
        // The initialize request returns the models and commands; the chat is ready once it, or the init message, says so.
        _ = life.Run(async _ =>
        {
            try
            {
                var response = await ControlAsync(mine, new JsonObject { ["subtype"] = "initialize" });
                lock (gate)
                {
                    if (Stale(mine)) return;
                    folder.ApplyInitialize(response);
                    if (folder.Header.Status == ChatStatus.Starting) folder.SetStatus(ChatStatus.Idle);
                    ScheduleFlush();
                }
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or OperationCanceledException or IOException)
            {
                lock (gate) if (!Stale(mine) && folder.Header.Status == ChatStatus.Starting && process is not null) { folder.SetStatus(ChatStatus.Idle); ScheduleFlush(); }
            }
        });
    }

    // The log's batches are the session's own tasks and leave in order with its other pushes.
    private ChatDebugLog NewDebugLog() => new(record.WorkspaceId, record.ChatId, Push, later: flush => _ = life.Run(async cancellationToken =>
    {
        await Task.Delay(ChatDebugLog.BatchInterval, cancellationToken);
        flush();
    }));

    private ChatDebugLog? debugLog;

    // The tap never takes the chat down: a line the log cannot describe is simply not listed.
    private static void RecordDebug(ChatDebugLog log, ChatDebugDirection direction, string text)
    {
        try { log.Record(direction, text); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    /// <summary>The debug log so far; empty when Debug mode is off.</summary>
    public IReadOnlyList<ChatDebugEntry> DebugEntries()
    {
        lock (gate) return debugLog?.Entries() ?? [];
    }

    public void ClearDebug()
    {
        lock (gate) debugLog?.Clear();
    }

    private const int StderrTailLines = 20;
    private const int StderrTailChars = 4096;
    private readonly Queue<string> stderrTail = new();

    private void OnError(ChatRun mine, string text)
    {
        lock (gate)
        {
            if (Stale(mine)) return;
            var clean = ChatFolder.Sanitise(text).TrimEnd();
            if (clean.Length > 0)
            {
                stderrTail.Enqueue(clean);
                while (stderrTail.Count > StderrTailLines) stderrTail.Dequeue();
            }
            folder.AddNotice(ChatNoticeLevel.Warning, text);
            ScheduleFlush();
        }
    }

    private void OnExit(ChatRun mine, int code)
    {
        lock (gate)
        {
            if (Stale(mine)) return;
            process = null;
            FailControls("Claude Code exited.");
            folder.Settle(ChatToolState.Failed);
            if (code == 0 || folder.Header.Status == ChatStatus.Exited) folder.SetStatus(ChatStatus.Exited);
            else
            {
                var detail = string.Join('\n', stderrTail);
                if (detail.Length > StderrTailChars) detail = detail[^StderrTailChars..];
                folder.AddNotice(ChatNoticeLevel.Error, $"Claude Code exited with code {code}." + (detail.Length > 0 ? "\n" + detail : ""));
                folder.SetStatus(ChatStatus.Failed, $"Claude Code exited with code {code}.");
                ReportStatus("stop_failure");
            }
            FlushNow();
        }
    }

    private void Fail(ChatRun mine, string text)
    {
        lock (gate)
        {
            if (Stale(mine)) return;
            folder.AddNotice(ChatNoticeLevel.Error, text);
            folder.SetStatus(ChatStatus.Failed, text);
            ReportStatus("stop_failure");
            FlushNow();
        }
    }

    private async Task OnLineAsync(ChatRun mine, string line)
    {
        JsonElement message;
        try { message = JsonElement.Parse(line); }
        catch (JsonException) { return; }
        if (message.ValueKind != JsonValueKind.Object) return;
        string? refusal = null;
        string? refusedId = null;
        lock (gate)
        {
            if (Stale(mine)) return;
            switch (ChatFolder.Str(message, "type"))
            {
                case "control_response":
                    ControlResponse(message);
                    return;
                case "control_request":
                    (refusedId, refusal) = ControlRequest(message);
                    break;
                case "control_cancel_request":
                    if (ChatFolder.Str(message, "request_id") is { } cancelled)
                    {
                        folder.Decide(cancelled, ChatPermissionDecision.Denied);
                        folder.DecideQuestion(cancelled, ChatPermissionDecision.Denied, null);
                        AfterPermission();
                    }
                    break;
                default:
                    Fold(message);
                    break;
            }
        }
        if (refusedId is not null)
            await WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = refusedId, ["error"] = refusal } });
    }

    private void Fold(JsonElement message)
    {
        var type = ChatFolder.Str(message, "type");
        var folded = folder.Apply(message);
        if (folder.TakeCleared())
        {
            // /clear: the CLI starts a new conversation, so the rows go, the counters restart and the next message names the new session.
            folder.ResetConversation();
            Push(new ChatResetPush(record.WorkspaceId, record.ChatId));
            folder.AddNotice(ChatNoticeLevel.Info, "Conversation cleared");
            awaitingNewSession = true;
            if (folder.ResetConversationId is { } named)
            {
                awaitingNewSession = false;
                record = record with { SessionId = named };
                deps.Save(record);
                folder.SetHeader(current => current with { SessionId = named });
            }
        }
        if (awaitingNewSession && ChatFolder.Str(message, "parent_tool_use_id") is null && ChatFolder.Str(message, "session_id") is { } fresh && fresh != record.SessionId)
        {
            awaitingNewSession = false;
            record = record with { SessionId = fresh };
            deps.Save(record);
            folder.SetHeader(current => current with { SessionId = fresh });
            ReportStatus("session_start");
        }
        if (folded.Signal == ChatFolder.Signal.Init)
        {
            var header = folder.Header;
            record = record with { SessionId = header.SessionId ?? record.SessionId, Cwd = header.Cwd ?? record.Cwd, Model = header.Model ?? record.Model, PermissionMode = header.PermissionMode ?? record.PermissionMode, ForkOf = null, ForkBefore = null };
            deps.Save(record);
            folder.SetHeader(current => current with { Pending = null });
            awaitingNewSession = false;
            if (header.Status == ChatStatus.Starting) folder.SetStatus(ChatStatus.Idle);
            ReportStatus("session_start");
        }
        else if (folded.Signal == ChatFolder.Signal.Result)
        {
            var failed = folded.Failed;
            folder.Settle(ChatToolState.Failed);
            folder.SetStatus(ChatStatus.Idle);
            ReportStatus(failed ? "stop_failure" : "stop");
        }
        else if (type is "stream_event" or "assistant" && folder.Header.Status == ChatStatus.Idle)
        {
            // A turn the CLI started on its own, such as one a background task's notification woke.
            folder.SetStatus(ChatStatus.Running);
            ReportStatus("prompt_submit");
        }
        ScheduleFlush();
    }

    private void ControlResponse(JsonElement message)
    {
        if (!message.TryGetProperty("response", out var body) || ChatFolder.Str(body, "request_id") is not { } id || !controls.Remove(id, out var pending)) return;
        if (ChatFolder.Str(body, "subtype") == "error") pending.TrySetException(ClaudeControlException.From(body));
        else pending.TrySetResult(body.TryGetProperty("response", out var result) ? result.Clone() : ClaudeJson.EmptyObject());
    }

    // A request from the CLI. Only can_use_tool is ours to answer; anything else is refused so the CLI does not wait.
    private (string? RefusedId, string? Reason) ControlRequest(JsonElement message)
    {
        var id = ChatFolder.Str(message, "request_id");
        if (id is null || !message.TryGetProperty("request", out var request)) return (null, null);
        if (ChatFolder.Str(request, "subtype") != "can_use_tool") return (id, "Not supported by tereditor's chat.");
        var tool = ChatFolder.Str(request, "tool_name") ?? "tool";
        var input = request.TryGetProperty("input", out var raw) ? raw.Clone() : ClaudeJson.EmptyObject();
        if (tool == "AskUserQuestion")
        {
            folder.AddQuestion(id, input, ChatFolder.Str(request, "tool_use_id") is { } askUse ? folder.Item(askUse)?.ParentId : null, ChatFolder.Str(request, "tool_use_id"));
            folder.SetStatus(ChatStatus.AwaitingPermission);
            ReportStatus("permission_request");
            ScheduleFlush();
            return (null, null);
        }
        JsonElement? suggestions = request.TryGetProperty("permission_suggestions", out var found) && found.ValueKind == JsonValueKind.Array ? found.Clone() : null;
        var toolUse = ChatFolder.Str(request, "tool_use_id");
        var parent = toolUse is not null && folder.Item(toolUse)?.ParentId is { } nested ? nested : null;
        folder.AddPermission(id, tool, input, toolUse, ChatFolder.Str(request, "title") ?? ChatFolder.Str(request, "display_name"), ChatFolder.Str(request, "description"), suggestions, parent);
        folder.SetStatus(ChatStatus.AwaitingPermission);
        ReportStatus("permission_request");
        ScheduleFlush();
        return (null, null);
    }

    private void AfterPermission()
    {
        if (folder.Header.Status == ChatStatus.AwaitingPermission && !folder.HasPendingPermission())
        {
            folder.SetStatus(ChatStatus.Running);
            ReportStatus("prompt_submit");
        }
        ScheduleFlush();
    }

    // Callers hold the gate.
    private void ReportStatus(string @event)
    {
        var header = folder.Header;
        var report = new ClaudeCodeStatusPush(record.WorkspaceId, record.ChatId,
            new AgentStatusReport(@event) { SessionId = header.SessionId ?? record.SessionId, Cwd = header.Cwd ?? record.Cwd, Model = header.Model, Effort = record.Effort, ToolName = null },
            ClaudeValues.StatusForAgentEvent(@event));
        life.Post(() => deps.Status(report));
    }

    private void Push(ChatPush push) => life.Post(() => deps.Push(push));

    // At most one push per changed item per interval: the first change arms a short timer and everything that lands before
    // it fires goes out together.
    private void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref flushing, 1) == 1) return;
        _ = life.Run(async cancellationToken =>
        {
            await Task.Delay(FlushInterval, cancellationToken);
            Interlocked.Exchange(ref flushing, 0);
            lock (gate) FlushNow();
        });
    }

    // Callers hold the gate.
    private void FlushNow()
    {
        var (items, header, removed) = folder.Drain();
        foreach (var id in removed) Push(new ChatRemovePush(record.WorkspaceId, record.ChatId, id));
        foreach (var item in items) Push(new ChatItemPush(record.WorkspaceId, record.ChatId, item));
        if (header is not null) Push(new ChatHeaderPush(record.WorkspaceId, record.ChatId, header));
    }

    private Task WriteAsync(JsonObject message)
    {
        ChatProcess? target;
        lock (gate) target = process;
        return target is null ? Task.FromException(new InvalidOperationException("Claude Code is not running.")) : target.WriteAsync(message.ToJsonString(), life.Lifetime);
    }

    private static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    private async Task<JsonElement> ControlAsync(ChatRun? mine, JsonObject request, TimeSpan? timeout = null, string? requestId = null)
    {
        var id = requestId ?? "sr-" + Interlocked.Increment(ref controlSequence);
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (mine is null || Stale(mine) || process is null) throw new InvalidOperationException("Claude Code is not running.");
            controls[id] = pending;
        }
        try
        {
            await WriteAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request });
            return await pending.Task.WaitAsync(timeout ?? ControlTimeout, life.Lifetime);
        }
        finally { lock (gate) controls.Remove(id); }
    }

    private Task<JsonElement> ControlAsync(JsonObject request)
    {
        ChatRun? mine;
        lock (gate) mine = run;
        return ControlAsync(mine, request);
    }

    /// <summary>The running child's control protocol, for one or more requests about its MCP servers; null when none runs. It ends with that child.</summary>
    public IClaudeMcpChannel? McpChannel()
    {
        lock (gate) return !closed && process is not null && run is { } mine && !Stale(mine) ? new Channel(this, mine) : null;
    }

    private sealed class Channel(ClaudeChatSession session, ChatRun mine) : IClaudeMcpChannel
    {
        public Task<JsonElement> AskAsync(JsonObject request, TimeSpan timeout) => session.ControlAsync(mine, request, timeout);
        // The child is the chat's: it stays.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private string? mcpCard;
    private long mcpReads;

    // /mcp: the CLI's own reply in this mode only counts the servers and names the terminal, so the host answers with a card it keeps current.
    private void ShowMcp()
    {
        lock (gate)
        {
            if (closed || process is null) throw new InvalidOperationException("The chat is not running.");
            // One card is live at a time: an earlier one goes, so no old state stays on screen.
            if (mcpCard is { } old) folder.Remove(old);
            mcpCard = "mcp:" + Guid.NewGuid();
            folder.PutServers(mcpCard, "Reading the servers…", []);
            ScheduleFlush();
        }
        _ = life.Run(_ => RefreshMcpAsync());
    }

    /// <summary>Reads the servers of the running child again into the header and the <c>/mcp</c> card, when the chat shows one.</summary>
    public async Task RefreshMcpAsync()
    {
        string? card;
        long mine;
        lock (gate)
        {
            card = mcpCard;
            mine = ++mcpReads;
        }
        if (card is null || McpChannel() is not { } channel) return;
        IReadOnlyList<ClaudeMcpRow> rows;
        try { rows = await ClaudeMcpRow.ReadAsync(channel); }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException)
        {
            lock (gate)
            {
                if (closed || mine != mcpReads || folder.Item(card) is not ChatNoticeItem { Servers.Count: 0 }) return;
                folder.PutServers(card, "The servers could not be read. " + ClaudeMcpRow.Explain(error), []);
                ScheduleFlush();
            }
            return;
        }
        var states = deps.McpStates(record.WorkspaceId).ToDictionary(state => state.Name);
        lock (gate)
        {
            // A card a rewind or /clear took away does not come back, and an older read never replaces a newer one.
            if (closed || mine != mcpReads || folder.Item(card) is null) return;
            folder.SetHeader(header => header with { McpServers = [.. rows.Select(row => new ChatMcpServer(row.Name, row.Raw))] });
            folder.PutServers(card, rows.Count == 0 ? "No MCP servers are configured." : "", [.. rows.Select(row => ServerRow(row, states.GetValueOrDefault(row.Name)))]);
            ScheduleFlush();
        }
        // A server that still starts is read again until it settles.
        if (rows.Any(row => row.Status == ClaudeMcpStatus.Pending && !states.ContainsKey(row.Name)))
            _ = life.Run(async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                bool latest;
                lock (gate) latest = mine == mcpReads;
                if (latest) await RefreshMcpAsync();
            });
    }

    private ChatServerRow ServerRow(ClaudeMcpRow row, ClaudeMcpState? state)
    {
        // A sign-in under way is known only here; everything else is what this child says now.
        var status = state?.Status == ClaudeMcpStatus.Waiting ? ClaudeMcpStatus.Waiting : row.Status;
        return new(row.Name, ClaudeMcpActions.Word(status, row.Raw), status switch
        {
            ClaudeMcpStatus.Connected => ChatServerTone.Good,
            ClaudeMcpStatus.NeedsAuth or ClaudeMcpStatus.Waiting or ClaudeMcpStatus.Pending => ChatServerTone.Warning,
            ClaudeMcpStatus.Failed => ChatServerTone.Bad,
            _ => ChatServerTone.Quiet
        })
        {
            Message = status is ClaudeMcpStatus.Connected or ClaudeMcpStatus.Waiting ? null : state?.Message ?? row.Error,
            Requests = [.. ClaudeMcpActions.For(status).Select(action => new ChatNoticeRequest(ClaudeMcpActions.Label(action),
                new ClaudeMcpActionParams(record.WorkspaceId, row.Name, action) { ChatId = record.ChatId }.Encode()))]
        };
    }

    private void ShowChrome()
    {
        lock (gate)
        {
            folder.AddNotice(ChatNoticeLevel.Info, folder.Header.Chrome
                ? "This chat runs with Claude in Chrome. /chrome opens its settings only in a terminal."
                : "This chat runs without Claude in Chrome, and /chrome works only in a terminal. To turn Chrome on, check \u201cClaude in Chrome: always enable\u201d in Settings, Claude Code. Then close this chat and open it again.");
            ScheduleFlush();
        }
    }

    public async Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments)
    {
        if (text.Trim() == "/mcp" && attachments is not { Count: > 0 })
        {
            ShowMcp();
            return;
        }
        // /chrome is the terminal's own screen: a headless run has none, so the chat says how Chrome is turned on for it.
        if (text.Trim() == "/chrome" && attachments is not { Count: > 0 })
        {
            ShowChrome();
            return;
        }
        // /btw never reaches the conversation: the CLI answers it apart, as a side_question control request.
        if (ChatContract.SideQuestion(text) is { } side)
        {
            AskSide(side, attachments);
            return;
        }
        var uuid = Guid.NewGuid().ToString();
        if (attachments?.FirstOrDefault(attachment => attachment.Data is { Length: > ChatAttachment.MaxDataBytes }) is { } tooBig)
            throw new InvalidOperationException($"{tooBig.Name} is larger than {ChatAttachment.MaxDataBytes / (1024 * 1024)} MB, which is the most one attachment may be.");
        // Images and PDFs the UI sent as bytes go out as content blocks; anything else is a path the CLI reads, mentioned as @path.
        var blocks = new List<JsonNode>();
        var mentions = new List<string>();
        foreach (var attachment in attachments ?? [])
        {
            if (attachment.Data is { Length: > 0 } data)
            {
                var type = attachment.MediaType is { Length: > 0 } declared ? declared : "application/octet-stream";
                blocks.Add(new JsonObject
                {
                    ["type"] = type.StartsWith("image/", StringComparison.Ordinal) ? "image" : "document",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = type, ["data"] = Convert.ToBase64String(data) }
                });
            }
            else if (attachment.Path.Length > 0) mentions.Add("@" + attachment.Path);
        }
        var prompt = mentions.Count > 0 ? text + "\n\n" + string.Join("\n", mentions) : text;
        List<ShellEntry> attached;
        // The transcript keeps the names, not the bytes.
        var shown = attachments?.Select(attachment => attachment with { Data = null }).ToList();
        lock (gate)
        {
            if (process is null) throw new InvalidOperationException("The chat is not running.");
            attached = TakeShells();
            var running = folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission;
            // The finished bash-mode cards take the ids their echo will have, so the echo replaces them in place.
            for (var at = 0; at < attached.Count; at++) folder.RekeyShell(attached[at].Id, $"m:{uuid}:{at * 2}");
            folder.AddUser(text, shown, running, "u:" + uuid, uuid);
            if (!running)
            {
                folder.SetStatus(ChatStatus.Running);
                ReportStatus("prompt_submit");
            }
            ScheduleFlush();
        }
        var content = new List<JsonNode>(blocks);
        if (prompt.Length > 0 || content.Count == 0) content.Insert(0, TextBlock(prompt));
        // Each command is its input and its output as blocks of their own, ahead of the prompt, as the CLI writes them.
        content.InsertRange(0, attached.SelectMany(entry => new[] { TextBlock($"<bash-input>{entry.Command}</bash-input>"), TextBlock(entry.Block()) }));
        try { await WriteAsync(new JsonObject { ["type"] = "user", ["uuid"] = uuid, ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray([.. content]) }, ["parent_tool_use_id"] = null }); }
        catch
        {
            // The model never got them: they ride the next send instead.
            lock (gate) shells.InsertRange(0, attached);
            throw;
        }
    }

    /// <summary>One bash-mode command: its card, and once finished what the next send carries.</summary>
    private sealed class ShellEntry(string id, string command)
    {
        public string Id { get; } = id;
        public string Command { get; } = command;
        public CancellationTokenSource Stop { get; } = new();
        public bool Done { get; set; }
        public string Stdout { get; set; } = "";
        public string Stderr { get; set; } = "";
        public string Exit { get; set; } = "";

        /// <summary>The output as the CLI writes it, and the exit code after it when the command did not succeed.</summary>
        public string Block() => $"<bash-stdout>{Stdout}</bash-stdout><bash-stderr>{Stderr}</bash-stderr>" + (Exit.Length > 0 ? $"<bash-exit-code>{Exit}</bash-exit-code>" : "");
    }

    // Callers hold the gate.
    private List<ShellEntry> TakeShells()
    {
        var finished = shells.Where(entry => entry.Done).ToList();
        shells.RemoveAll(entry => entry.Done);
        return finished;
    }

    /// <summary>Starts a bash-mode command and returns; the card streams and the finished one rides the next send.</summary>
    public Task RunShellAsync(string command)
    {
        command = command.Trim();
        if (command.Length == 0) throw new InvalidOperationException("Type a command to run.");
        if (command.Length > 20_000) throw new InvalidOperationException("That command is too long.");
        ShellEntry entry;
        lock (gate)
        {
            if (closed || process is null) throw new InvalidOperationException("The chat is not running.");
            if (shells.Any(other => !other.Done)) throw new InvalidOperationException("A shell command is already running.");
            entry = new ShellEntry("b:" + Guid.NewGuid(), command);
            shells.Add(entry);
            folder.PutShell(entry.Id, command, "", "", "", running: true);
            ScheduleFlush();
        }
        _ = life.Run(async _ =>
        {
            ChatShellResult result;
            try
            {
                var (environment, cwd) = await deps.Shell(Record, entry.Stop.Token);
                result = await ChatShell.RunAsync(command, environment, cwd, (stdout, stderr) =>
                {
                    lock (gate)
                    {
                        if (entry.Done) return;
                        folder.PutShell(entry.Id, command, stdout, stderr, "", running: true);
                        ScheduleFlush();
                    }
                }, entry.Stop.Token);
            }
            catch (OperationCanceledException) { result = new ChatShellResult("", "", null, true); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result = new ChatShellResult("", error.Message, 127, false);
            }
            lock (gate)
            {
                entry.Stdout = ChatFolder.Sanitise(result.Stdout).Trim();
                entry.Stderr = ChatFolder.Sanitise(result.Stderr).Trim();
                entry.Exit = result.Stopped ? "stopped" : result.ExitCode is { } code and not 0 ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
                entry.Done = true;
                folder.PutShell(entry.Id, command, entry.Stdout, entry.Stderr, entry.Exit, running: false);
                ScheduleFlush();
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>Ends the running bash-mode command; its card settles with what it printed.</summary>
    public Task StopShellAsync()
    {
        ShellEntry[] running;
        lock (gate) running = RunningShells();
        // Canceling runs the command's kill at once, so it happens outside the gate.
        foreach (var entry in running) entry.Stop.Cancel();
        return Task.CompletedTask;
    }

    // Callers hold the gate.
    private ShellEntry[] RunningShells() => [.. shells.Where(entry => !entry.Done)];

    /// <summary>One <c>/btw</c> side question: its bubble, the control request that asks it, and the answer once it came.</summary>
    private sealed class SideEntry(string id, string requestId, string question)
    {
        public string Id { get; } = id;
        public string RequestId { get; } = requestId;
        public string Question { get; } = question;
        public string? Answer { get; set; }
        public bool Done { get; set; }
        public bool Dismissed { get; set; }
    }

    /// <summary>How long a side question may take before its bubble gives up; the CLI has its own, shorter deadline.</summary>
    private static readonly TimeSpan SideTimeout = TimeSpan.FromMinutes(5);
    /// <summary>The earlier exchanges each side question carries, as the terminal replays them.</summary>
    private const int SideHistory = 20;

    /// <summary>
    /// Asks a <c>/btw</c> side question with the CLI's own <c>side_question</c> control request: it answers from the conversation so far,
    /// with no tools, without adding to the conversation or interrupting the turn. The bubble shows the answer; the status does not change.
    /// The request is not in the public Agent SDK reference (seen in 2.1.325).
    /// </summary>
    private void AskSide(string question, IReadOnlyList<ChatAttachment>? attachments)
    {
        if (question.Length == 0) throw new InvalidOperationException("Type a question after /btw.");
        if (attachments is { Count: > 0 }) throw new InvalidOperationException("A side question cannot carry attachments.");
        SideEntry entry;
        JsonArray history;
        ChatRun? mine;
        lock (gate)
        {
            if (closed || process is null) throw new InvalidOperationException("The chat is not running.");
            history = new JsonArray([.. sides.Where(earlier => earlier.Answer is not null).TakeLast(SideHistory).Select(earlier => (JsonNode)new JsonObject { ["question"] = earlier.Question, ["response"] = earlier.Answer })]);
            entry = new SideEntry("s:" + Guid.NewGuid(), "sr-" + Interlocked.Increment(ref controlSequence), question);
            sides.Add(entry);
            mine = run;
            folder.PutSide(entry.Id, question, "", running: true, failed: false);
            ScheduleFlush();
        }
        _ = life.Run(async _ =>
        {
            string text;
            var failed = true;
            var synthetic = false;
            try
            {
                var answer = await ControlAsync(mine, new JsonObject { ["subtype"] = "side_question", ["question"] = question, ["history"] = history }, SideTimeout, entry.RequestId);
                var said = answer.ValueKind == JsonValueKind.Object ? ChatFolder.Str(answer, "response") : null;
                failed = string.IsNullOrWhiteSpace(said);
                // A canned reply the CLI made up when it had no answer is shown, but not replayed to later questions.
                synthetic = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("synthetic", out var made) && made.ValueKind == JsonValueKind.True;
                text = failed ? "No answer came back. Try again, or ask in the main conversation." : said!;
            }
            catch (InvalidOperationException error)
            {
                text = error.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                    ? "This version of Claude Code cannot answer side questions. Update Claude Code to use /btw."
                    : "Claude Code could not answer: " + error.Message;
            }
            catch (TimeoutException)
            {
                text = "The answer took too long. Try again.";
                try { await WriteAsync(new JsonObject { ["type"] = "control_cancel_request", ["request_id"] = entry.RequestId }); }
                catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException) { }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                text = "The chat stopped before the answer came.";
            }
            lock (gate)
            {
                entry.Done = true;
                if (!failed && !synthetic) entry.Answer = text;
                while (sides.Count(other => other.Done) > SideHistory) sides.Remove(sides.First(other => other.Done));
                // A dismissed bubble, or one a rewind or /clear took away, does not come back.
                if (closed || entry.Dismissed || folder.Item(entry.Id) is null) return;
                folder.PutSide(entry.Id, question, text, running: false, failed);
                ScheduleFlush();
            }
        });
    }

    /// <summary>Drops a side question's bubble; one still being answered is cancelled in the CLI. The answer stays in the history later side questions carry.</summary>
    public async Task DismissSideAsync(string itemId)
    {
        SideEntry? entry;
        lock (gate)
        {
            if (folder.Item(itemId) is not ChatNoticeItem { Category: ChatNoticeKinds.SideAnswer }) return;
            folder.Remove(itemId);
            ScheduleFlush();
            entry = sides.FirstOrDefault(side => side.Id == itemId);
            if (entry is null) return;
            entry.Dismissed = true;
            if (entry.Done || process is null) return;
        }
        try { await WriteAsync(new JsonObject { ["type"] = "control_cancel_request", ["request_id"] = entry.RequestId }); }
        catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException) { }
    }

    public async Task InterruptAsync()
    {
        ChatRun? mine;
        lock (gate)
        {
            mine = run;
            if (folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission) folder.MarkInterrupted();
            foreach (var permission in folder.Items.OfType<ChatPermissionItem>().Where(item => item.Decision == ChatPermissionDecision.Pending))
                folder.Decide(permission.RequestId, ChatPermissionDecision.Denied);
            foreach (var question in folder.Items.OfType<ChatQuestionItem>().Where(item => item.Decision == ChatPermissionDecision.Pending))
                folder.DecideQuestion(question.RequestId, ChatPermissionDecision.Denied, null);
        }
        // The turn settles whether or not the CLI answers.
        try { await ControlAsync(mine, new JsonObject { ["subtype"] = "interrupt" }); }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException) { }
        lock (gate)
        {
            // A child started since has its own turn, which this interrupt was not for.
            if (mine is null || Stale(mine)) return;
            if (folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission)
            {
                folder.Settle(ChatToolState.Failed);
                folder.SetStatus(ChatStatus.Idle);
                ReportStatus("interrupted");
            }
            ScheduleFlush();
        }
    }

    /// <summary>Switches the model; the header changes only when the CLI's answer arrives.</summary>
    public async Task<ChatHeader> SetModelAsync(string model)
    {
        await ControlAsync(new JsonObject { ["subtype"] = "set_model", ["model"] = model });
        lock (gate)
        {
            record = record with { Model = model };
            deps.Save(record);
            folder.SetHeader(header => header with { Model = model });
            FlushNow();
            return folder.Header;
        }
    }

    public async Task<ChatHeader> SetPermissionModeAsync(string mode)
    {
        await ControlAsync(new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = mode });
        lock (gate)
        {
            record = record with { PermissionMode = mode };
            deps.Save(record);
            folder.SetHeader(header => header with { PermissionMode = mode });
            FlushNow();
            return folder.Header;
        }
    }

    /// <summary>
    /// The effort level changes live, as the extension does it: <c>apply_flag_settings</c> with <c>effortLevel</c>, confirmed by the
    /// <c>applied.effort</c> that <c>get_settings</c> reports (probed on 2.1.310); the header changes only then. A CLI that rejects the request gets the
    /// older way instead: the child is restarted on the same session with the new flag, and the header says so.
    /// </summary>
    public async Task<ChatHeader> SetEffortAsync(string effort)
    {
        var opened = life.Closings;
        try
        {
            await ControlAsync(new JsonObject { ["subtype"] = "apply_flag_settings", ["settings"] = new JsonObject { ["effortLevel"] = effort } });
            string? applied = effort;
            try
            {
                var settings = await ControlAsync(new JsonObject { ["subtype"] = "get_settings" });
                applied = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("applied", out var found) ? ChatFolder.Str(found, "effort") : effort;
            }
            catch (InvalidOperationException) { }
            lock (gate)
            {
                if (applied == effort)
                {
                    record = record with { Effort = effort };
                    deps.Save(record);
                    folder.SetHeader(header => header with { Effort = effort });
                    FlushNow();
                }
                return folder.Header;
            }
        }
        catch (InvalidOperationException) when (process is not null) { }
        ChatSpawn spawn;
        lock (gate)
        {
            record = record with { Effort = effort };
            deps.Save(record);
            folder.AddNotice(ChatNoticeLevel.Info, $"Restarting Claude Code to apply effort {effort}.", ChatNoticeKinds.Restart);
            folder.SetHeader(header => header with { Pending = "effort " + effort });
            spawn = ResumeSpawn();
            FlushNow();
        }
        await RestartAsync(opened, spawn, null, null);
        lock (gate)
        {
            folder.SetHeader(header => header with { Effort = effort });
            FlushNow();
            return folder.Header;
        }
    }

    // Callers hold the gate. A session that never saved a transcript cannot be resumed, so it starts again under its id.
    private ChatSpawn ResumeSpawn()
    {
        var id = record.SessionId ?? record.ChatId;
        return AgentResume.SessionExists(record.Cwd ?? record.WorkspaceId, id) ? new(null, id, false, null) : new(id, null, false, null);
    }

    // Starts the child anew, unless the chat was closed since the change that asks for it began.
    private async Task RestartAsync(int opened, ChatSpawn spawn, string? transcript, string? stopBefore)
    {
        if (life.Restart(opened) is not { } mine) return;
        lock (gate)
        {
            Take(mine, "Claude Code is restarting.");
            folder.Settle(ChatToolState.Failed);
        }
        await StartAsync(mine, spawn, transcript, stopBefore);
    }

    /// <summary>A dry run of rewinding the code to a prompt: whether it can, and what would change.</summary>
    public async Task<ChatRewindPreview> RewindPreviewAsync(string uuid)
    {
        JsonElement answer;
        try { answer = await ControlAsync(new JsonObject { ["subtype"] = "rewind_files", ["user_message_id"] = uuid, ["dry_run"] = true }); }
        catch (InvalidOperationException error) { return new ChatRewindPreview(false) { Error = error.Message }; }
        var can = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("canRewind", out var found) && found.ValueKind == JsonValueKind.True;
        var files = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("filesChanged", out var changed) && changed.ValueKind == JsonValueKind.Array
            ? changed.EnumerateArray().Select(entry => entry.GetString()).OfType<string>().ToList() : [];
        return new ChatRewindPreview(can)
        {
            Error = can ? null : ChatFolder.Str(answer, "error") ?? "No file checkpoint found",
            FilesChanged = files,
            Insertions = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("insertions", out var ins) && ins.TryGetInt32(out var added) ? added : null,
            Deletions = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("deletions", out var del) && del.TryGetInt32(out var removed) ? removed : null
        };
    }

    /// <summary>The text of the prompt with this uuid, which a fork seeds the new composer with.</summary>
    public string? PromptTextOf(string uuid)
    {
        lock (gate) return folder.Items.OfType<ChatUserItem>().FirstOrDefault(item => item.Uuid == uuid)?.Text;
    }

    public async Task RewindAsync(string uuid, bool files)
    {
        var opened = life.Closings;
        if (files)
        {
            JsonElement rewound;
            try { rewound = await ControlAsync(new JsonObject { ["subtype"] = "rewind_files", ["user_message_id"] = uuid }); }
            catch (InvalidOperationException error) { throw new InvalidOperationException("Failed to rewind code: " + error.Message); }
            if (rewound.ValueKind == JsonValueKind.Object && rewound.TryGetProperty("canRewind", out var can) && can.ValueKind == JsonValueKind.False)
                throw new InvalidOperationException("Failed to rewind code: " + (ChatFolder.Str(rewound, "error") ?? "No file checkpoint found"));
            var links = rewound.ValueKind == JsonValueKind.Object && rewound.TryGetProperty("skippedLinks", out var found) && found.ValueKind == JsonValueKind.Array ? found.EnumerateArray().ToList() : [];
            // What the checkpoint reports for each skipped file is shown as it came: the extension's own explanation was not recovered.
            if (links.Count > 0)
                lock (gate) folder.AddNotice(ChatNoticeLevel.Warning, $"Code rewind completed, but {links.Count} {(links.Count == 1 ? "file was" : "files were")} skipped: {string.Join(", ", links.Select(link => link.ValueKind == JsonValueKind.String ? link.GetString() : link.ToString()))}", ChatNoticeKinds.Meta);
        }
        string? transcript;
        lock (gate) transcript = AgentResume.TranscriptPath(record.Cwd ?? record.WorkspaceId, record.SessionId ?? record.ChatId);
        if (transcript is null) throw new InvalidOperationException("The conversation has no saved transcript to rewind.");
        // The conversation up to the message before the prompt stays; the CLI continues from there under a new session.
        var spawn = new ChatSpawn(null, record.SessionId ?? record.ChatId, true, null);
        await RestartAsync(opened, spawn, transcript, uuid);
    }

    public Task StopTaskAsync(string taskId) => ControlAsync(new JsonObject { ["subtype"] = "stop_task", ["task_id"] = taskId });

    public async Task AnswerAsync(ChatAnswerParams answer)
    {
        JsonObject body;
        lock (gate)
        {
            if (folder.Item("p:" + answer.RequestId) is not ChatPermissionItem { Decision: ChatPermissionDecision.Pending } permission) return;
            if (answer.Allow)
            {
                var updated = answer.UpdatedInput ?? permission.Input;
                if (answer.Remember == true && permission.Suggestions is { } suggestions)
                    body = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = ClaudeJson.Node(updated), ["updatedPermissions"] = ClaudeJson.Node(ChatPermissions.WithDestination(suggestions, answer.Destination)) };
                else if (permission.ToolName == "ExitPlanMode" && answer.PlanMode is { Length: > 0 } planMode)
                    body = new JsonObject
                    {
                        ["behavior"] = "allow",
                        ["updatedInput"] = ClaudeJson.Node(updated),
                        ["updatedPermissions"] = new JsonArray(new JsonObject { ["type"] = "setMode", ["mode"] = planMode, ["destination"] = "session" })
                    };
                else body = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = ClaudeJson.Node(updated) };
            }
            else body = new JsonObject { ["behavior"] = "deny", ["message"] = ChatPermissions.DenyMessage(answer, permission.ToolName) };
            folder.Decide(answer.RequestId, answer.Allow ? ChatPermissionDecision.Allowed : ChatPermissionDecision.Denied);
            AfterPermission();
        }
        await WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = answer.RequestId, ["response"] = body } });
    }

    public async Task AnswerQuestionAsync(ChatAnswerQuestionParams answer)
    {
        JsonObject body;
        lock (gate)
        {
            if (folder.Item("q:" + answer.RequestId) is not ChatQuestionItem { Decision: ChatPermissionDecision.Pending } || folder.QuestionInput(answer.RequestId) is not { } input) return;
            if (answer.Cancelled == true || answer.Answers is null)
            {
                body = new JsonObject { ["behavior"] = "deny", ["message"] = ChatPermissions.Rejected };
                folder.DecideQuestion(answer.RequestId, ChatPermissionDecision.Denied, null);
            }
            else
            {
                // The CLI hands the tool its own questions back with the answers keyed by question text; the labels of a multi-select
                // answer are joined by ", ". Read from the official extension, not probed.
                var questions = input.TryGetProperty("questions", out var original) ? original : ClaudeJson.EmptyArray();
                var answers = new JsonObject();
                foreach (var (question, chosen) in answer.Answers) answers[question] = chosen;
                body = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = new JsonObject { ["questions"] = ClaudeJson.Node(questions), ["answers"] = answers } };
                folder.DecideQuestion(answer.RequestId, ChatPermissionDecision.Allowed, answer.Answers);
            }
            AfterPermission();
        }
        await WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = answer.RequestId, ["response"] = body } });
    }

    /// <summary>Cancels a queued message in the CLI and drops its item; refuses when the CLI has already taken it up.</summary>
    public async Task DequeueAsync(string itemId) => _ = await TakeQueuedAsync(itemId);

    private async Task<ChatUserItem> TakeQueuedAsync(string itemId)
    {
        ChatUserItem item;
        lock (gate)
            item = folder.Item(itemId) as ChatUserItem is { Queued: true, Uuid: not null } queued ? queued : throw new InvalidOperationException("That message is not queued.");
        var response = await ControlAsync(new JsonObject { ["subtype"] = "cancel_async_message", ["message_uuid"] = item.Uuid });
        if (!(response.ValueKind == JsonValueKind.Object && response.TryGetProperty("cancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True))
            throw new InvalidOperationException("Claude Code has already taken that message up.");
        lock (gate)
        {
            folder.Remove(itemId);
            ScheduleFlush();
        }
        return item;
    }

    /// <summary>Replaces a queued message: cancels the old prompt, then queues the new text, so it never runs twice.</summary>
    public async Task EditQueuedAsync(string itemId, string text)
    {
        var old = await TakeQueuedAsync(itemId);
        await SendAsync(text, old.Attachments);
    }

    /// <summary>
    /// Sends a queued message at once: every queued prompt is cancelled (in order), the turn is interrupted when one runs, then the chosen
    /// prompt goes first and the others are queued again behind it in their old order. A prompt the CLI took up meanwhile stays where it is.
    /// </summary>
    public async Task SendQueuedNowAsync(string itemId)
    {
        List<string> order;
        lock (gate) order = [.. folder.Items.OfType<ChatUserItem>().Where(item => item.Queued && item.Uuid is not null).Select(item => item.Id)];
        if (!order.Contains(itemId)) throw new InvalidOperationException("That message is not queued.");
        var chosen = await TakeQueuedAsync(itemId);
        var others = new List<ChatUserItem>();
        foreach (var id in order.Where(id => id != itemId))
        {
            try { others.Add(await TakeQueuedAsync(id)); }
            catch (InvalidOperationException) { }
        }
        bool running;
        lock (gate) running = folder.Header.Status is ChatStatus.Running or ChatStatus.AwaitingPermission;
        if (running) await InterruptAsync();
        await SendAsync(chosen.Text, chosen.Attachments);
        foreach (var other in others) await SendAsync(other.Text, other.Attachments);
    }

    public string? ItemDetail(string itemId, string? part = null, int? eval = null)
    {
        if (part is not null)
            lock (gate) return folder.ScriptPart(itemId, part, eval);
        lock (gate) return folder.FullText(itemId) ?? (folder.Item(itemId) switch
        {
            ChatToolItem tool => tool.Output,
            ChatNoticeItem notice => notice.Text,
            ChatResultItem result => result.Text,
            _ => null
        });
    }

    public void SetTitle(string title)
    {
        lock (gate)
        {
            record = record with { Title = title };
            deps.Save(record);
            folder.SetHeader(header => header with { Title = title });
            ScheduleFlush();
        }
    }

    /// <summary>
    /// Ends the child; the transcript stays on disk and a later open resumes it. A start still under way is over at once and starts
    /// nothing; disposal awaits it.
    /// </summary>
    public async Task CloseAsync()
    {
        var ended = life.End();
        ShellEntry[] running;
        lock (gate)
        {
            running = RunningShells();
            run = null;
            process = null;
            folder.SetStatus(ChatStatus.Exited);
            folder.Settle(ChatToolState.Failed);
            FailControls("The chat was closed.");
            ReportStatus("interrupted");
            FlushNow();
        }
        foreach (var entry in running) entry.Stop.Cancel();
        await ended;
        await life.Flushed();
    }

    /// <summary>Final teardown: the child and every task the chat started are gone when this returns, and nothing is pushed afterwards.</summary>
    public async Task DisposeAsync()
    {
        ShellEntry[] running;
        lock (gate)
        {
            closed = true;
            running = RunningShells();
            run = null;
            process = null;
        }
        foreach (var entry in running) entry.Stop.Cancel();
        await life.DisposeAsync();
    }
}