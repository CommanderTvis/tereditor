using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Pi.Host;

/// <summary>What starts a session: the executable, the directory, and how it continues a conversation.</summary>
internal sealed record PiSpawn(string Command, string Cwd)
{
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    /// <summary>Adds <c>--tools +codemode</c> so Pi's codemode tool is on for the chat (Pi 1.1.0 or later reads the <c>+name</c> form).</summary>
    public bool Codemode { get; init; }
    /// <summary>The host's MCP address keyed to this chat; Pi gets it through a per-run extension (see <c>PiMcpExtension</c>). Null gives the chat no tereditor tools.</summary>
    public string? McpUrl { get; init; }
    /// <summary>Where the per-run extension file lives; null uses <c>~/.tereditor/pi</c>.</summary>
    public string? McpDirectory { get; init; }
    /// <summary>A stored session file (or id) to continue; null starts a new session.</summary>
    public string? Session { get; init; }
    /// <summary>Variables other plugins' launch contributions set for the child (a model source's agent directory); empty leaves Pi's environment as it is.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    /// <summary>Words that start Pi in place of <see cref="Command"/> (another plugin's launch contribution, such as `central run pi --`); empty runs the command itself.</summary>
    public IReadOnlyList<string> Wrapper { get; init; } = [];
    /// <summary>Words other plugins' launch contributions add (JetBrains Central's extension: <c>-e file</c>), placed after <c>--mode rpc</c>; empty adds none.</summary>
    public IReadOnlyList<string> Extra { get; init; } = [];
    /// <summary>Why Pi must not start (a launch contribution is blocked); null when it may.</summary>
    public string? Blocked { get; init; }
    /// <summary>The program that is started: the first wrapper word, else the command.</summary>
    public string Executable => Wrapper.Count > 0 ? Wrapper[0] : Command;
    /// <summary>Words that come before Pi's own arguments when the command is a runtime (the managed Pi runs as <c>bun --bun cli.js</c>); empty for a Pi program.</summary>
    public IReadOnlyList<string> Prefix { get; init; } = [];
    /// <summary>Called with the id of the process once it started.</summary>
    public Action<int>? Started { get; init; }
}

/// <summary>
/// One <c>pi --mode rpc</c> child and the conversation it folds into. Commands go to stdin as LF-delimited JSON, events and
/// responses come back on stdout (https://github.com/earendil-works/pi, docs/rpc.md); everything is asynchronous. Its
/// <see cref="ChatLifecycle"/> holds the child and every task; pushes are posted under the gate and leave outside it, in order.
/// </summary>
internal sealed partial class PiChatSession : IAsyncDisposable, IChatMemory
{
    void IChatMemory.Measure(ref ChatMemoryTally tally)
    {
        lock (gate) folder.Measure(ref tally);
    }

    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DialogsTimeout = TimeSpan.FromSeconds(1);

    private readonly Lock gate = new();
    private readonly PiFolder folder = new();
    private readonly string workspaceId, chatId;
    private readonly Action<ChatPush> publish;
    private readonly Action<string> log;
    private readonly Action<string, string?> remember;
    private readonly ChatLifecycle life;
    private readonly Queue<string> errors = new();
    // The start whose Pi the chat listens to, and that Pi; both null once the chat was closed.
    private ChatRun? run;
    private Pipe? pipe;
    private int requests;
    private bool flushing;
    private string? sessionFile;

    public PiChatSession(string workspaceId, string chatId, Action<ChatPush> publish, Action<string> log, Action<string, string?> remember)
    {
        this.workspaceId = workspaceId;
        this.chatId = chatId;
        this.publish = publish;
        this.log = log;
        this.remember = remember;
        life = new ChatLifecycle(log);
        ChatMemory.Sessions.Add(this, null);
    }

    /// <summary>One running Pi: its link, the writes to it and the commands that wait for its replies.</summary>
    private sealed class Pipe(IPiLink link)
    {
        // A leaf lock over the waiting commands.
        private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = [];
        private bool ended;

        public IPiLink Link { get; } = link;
        public SemaphoreSlim Writer { get; } = new(1, 1);
        /// <summary>Canceled to stop reading before the link is disposed.</summary>
        public CancellationTokenSource Stop { get; } = new();

        /// <summary>The reply a command about to be written waits for. A Pi that ended answers nothing, so it is refused at once.</summary>
        public TaskCompletionSource<JsonElement> Expect(string id)
        {
            var waiting = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending)
            {
                if (ended) throw new InvalidOperationException("Pi exited.");
                pending[id] = waiting;
            }
            return waiting;
        }

        public TaskCompletionSource<JsonElement>? Take(string id)
        {
            lock (pending) return pending.Remove(id, out var waiting) ? waiting : null;
        }

        /// <summary>Fails every waiting command, and every later one.</summary>
        public void End()
        {
            TaskCompletionSource<JsonElement>[] waiting;
            lock (pending)
            {
                ended = true;
                waiting = [.. pending.Values];
                pending.Clear();
            }
            foreach (var one in waiting) one.TrySetException(new InvalidOperationException("Pi exited."));
        }
    }

    /// <summary>Whether a Pi runs for this chat.</summary>
    public bool Active
    {
        get { lock (gate) return pipe is { Link.Alive: true }; }
    }

    /// <summary>Whether the chat is starting or running, so that opening it again changes nothing.</summary>
    public bool IsOpen
    {
        get { lock (gate) return run is { Over: false } && folder.Header.Status is not (ChatStatus.Exited or ChatStatus.Failed); }
    }

    public ChatHeader Header
    {
        get { lock (gate) return folder.Header; }
    }

    public string? SessionFile => sessionFile;

    public IReadOnlyList<ChatPush> Snapshot()
    {
        lock (gate)
        {
            var pushes = new List<ChatPush>(folder.Items.Count + 1);
            pushes.AddRange(folder.Items.Select(item => new ChatItemPush(workspaceId, chatId, item)));
            pushes.Add(new ChatHeaderPush(workspaceId, chatId, folder.Header));
            pushes.Insert(0, new ChatDraftPush(workspaceId, chatId, DraftNow()));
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

    /// <summary>Marks the chat as starting at once. An earlier start is over and its Pi is released.</summary>
    public ChatHeader Begin(PiSpawn spawn)
    {
        var mine = life.Begin();
        lock (gate)
        {
            if (!mine.Over) (run, pipe) = (mine, null);
            folder.Update(header => header with
            {
                Status = ChatStatus.Starting,
                Cwd = spawn.Cwd,
                Model = spawn.Model,
                Effort = spawn.Thinking,
                Error = null,
                PermissionMode = "default",
                PermissionModes = [new ChatMode("default", "Runs tools freely", "Pi runs tools without asking, unless an extension asks first.")]
            });
            FlushNow();
            return folder.Header;
        }
    }

    // Callers hold the gate. Nothing a start that is over, or replaced, says or does reaches the chat.
    private bool Stale(ChatRun mine) => mine != run || mine.Over;

    /// <summary>
    /// Starts Pi for what <see cref="Begin"/> marked as starting; a chat closed since does nothing. <paramref name="prepare"/> makes
    /// the spawn ready first (the pinned Pi downloads itself there); its token is canceled when this start is over.
    /// </summary>
    public Task StartAsync(PiSpawn spawn, Func<PiSpawn, CancellationToken, Task<PiSpawn>>? prepare = null)
    {
        ChatRun? mine;
        lock (gate) mine = run;
        if (mine is null) return Task.CompletedTask;
        return life.Start(mine, async () =>
        {
            try
            {
                if (prepare is not null) spawn = await prepare(spawn, mine.Token);
                mine.Token.ThrowIfCancellationRequested();
                var link = PiLinks.InTab is { } inTab
                    ? await inTab(spawn.Cwd, spawn.Session, spawn.Model, spawn.Thinking, spawn.Environment, mine.Token)
                    : await ProcessPiLink.StartAsync(spawn, text =>
                    {
                        lock (errors)
                        {
                            errors.Enqueue(text);
                            while (errors.Count > 8) errors.Dequeue();
                        }
                    });
                var started = new Pipe(link);
                if (!await life.Hold(mine, () => EndAsync(started))) return;
                lock (gate)
                {
                    if (Stale(mine)) return;
                    pipe = started;
                }
                _ = life.Run(cancellationToken => ReadAsync(mine, started, cancellationToken));
                await InitializeAsync(mine, started, spawn);
            }
            catch (OperationCanceledException) when (mine.Over) { }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                lock (gate)
                {
                    if (Stale(mine)) return;
                    folder.SetStatus(ChatStatus.Failed, error is System.ComponentModel.Win32Exception
                        ? spawn.Wrapper.Count > 0 ? $"{spawn.Executable} was not found. Install it, or choose another Model source for Pi." : $"{spawn.Command} was not found. Install Pi, or set its command in Settings."
                        : error.Message);
                    FlushNow();
                }
            }
        });
    }

    // How a Pi is released: its open dialogs are canceled, it is asked to end and forced after a moment. A Pi that reads
    // nothing, or a write stuck on it, gets only a moment for the dialogs, so it cannot hold up its own end.
    private async ValueTask EndAsync(Pipe ending)
    {
        try
        {
            using (var bound = new CancellationTokenSource(DialogsTimeout)) await CancelDialogsAsync(ending, bound.Token);
            await ending.Link.CloseAsync();
        }
        finally
        {
            // Reading stops before the link goes; disposal awaits the reader.
            await ending.Stop.CancelAsync();
            ending.End();
            ending.Link.Dispose();
        }
    }

    private async Task InitializeAsync(ChatRun mine, Pipe to, PiSpawn spawn)
    {
        var state = await RequestAsync(new JsonObject { ["type"] = "get_state" }, to);
        ApplyState(mine, state);
        if (spawn.Thinking is { Length: > 0 } thinking)
        {
            try
            {
                await RequestAsync(new JsonObject { ["type"] = "set_thinking_level", ["level"] = thinking }, to);
                lock (gate) if (!Stale(mine)) folder.Update(header => header with { Effort = thinking });
            }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException) { log("Pi did not take the thinking level: " + error.Message); }
        }
        try
        {
            var models = await RequestAsync(new JsonObject { ["type"] = "get_available_models" }, to);
            lock (gate) if (!Stale(mine)) { folder.Update(header => header with { Models = ModelsOf(models) }); ScheduleFlush(); }
        }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException) { log("Pi models were not listed: " + error.Message); }
        try
        {
            var commands = await RequestAsync(new JsonObject { ["type"] = "get_commands" }, to);
            lock (gate) if (!Stale(mine)) { folder.Update(header => header with { Commands = CommandsOf(commands) }); ScheduleFlush(); }
        }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException) { log("Pi commands were not listed: " + error.Message); }
        if (spawn.Session is { Length: > 0 })
        {
            var messages = await RequestAsync(new JsonObject { ["type"] = "get_messages" }, to);
            lock (gate)
            {
                if (Stale(mine)) return;
                if (messages.TryGetProperty("messages", out var stored) && stored.ValueKind == JsonValueKind.Array) folder.Replay(stored.EnumerateArray().Select(message => message.Clone()));
                ScheduleFlush();
            }
        }
        lock (gate)
        {
            if (Stale(mine)) return;
            if (folder.Header.Status == ChatStatus.Starting) folder.SetStatus(ChatStatus.Idle);
            FlushNow();
        }
    }

    private void ApplyState(ChatRun mine, JsonElement state)
    {
        lock (gate)
        {
            if (Stale(mine)) return;
            var model = state.TryGetProperty("model", out var current) && current.ValueKind == JsonValueKind.Object ? $"{PiFolder.Str(current, "provider")}/{PiFolder.Str(current, "id")}" : null;
            var window = state.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("contextWindow", out var w) && w.TryGetInt64(out var tokens) ? tokens : (long?)null;
            sessionFile = PiFolder.Str(state, "sessionFile") is { Length: > 0 } file ? file : sessionFile;
            folder.Update(header => header with
            {
                Model = model,
                Effort = PiFolder.Str(state, "thinkingLevel") is { Length: > 0 } level ? level : header.Effort,
                SessionId = PiFolder.Str(state, "sessionId") is { Length: > 0 } id ? id : header.SessionId,
                Title = PiFolder.Str(state, "sessionName") is { Length: > 0 } name ? name : header.Title,
                Usage = header.Usage with { ContextWindow = window ?? header.Usage.ContextWindow }
            });
        }
        remember(chatId, sessionFile);
    }

    private static IReadOnlyList<ChatModel> ModelsOf(JsonElement response)
    {
        if (!response.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return [];
        var all = models.EnumerateArray().Select(model => new ChatModel($"{PiFolder.Str(model, "provider")}/{PiFolder.Str(model, "id")}", PiFolder.Str(model, "name") is { Length: > 0 } name ? name : PiFolder.Str(model, "id"))
        {
            Provider = PiFolder.Str(model, "provider"),
            // The picker leads with the first model of each family, so a Claude model needs its family named.
            Family = new[] { "opus", "sonnet", "haiku" }.FirstOrDefault(family => PiFolder.Str(model, "id").Contains(family, StringComparison.OrdinalIgnoreCase)),
            // A model that lists its own levels (the provider's say) wins over the one list every reasoning model gets.
            Efforts = model.TryGetProperty("efforts", out var efforts) && efforts.ValueKind == JsonValueKind.Array ? [.. efforts.EnumerateArray().Select(level => level.GetString() ?? "")]
                : PiFolder.Bool(model, "reasoning") ? PiThinking.Levels : []
        }).ToList();
        return LeadingByFamily(all);
    }

    /// <summary>
    /// The picker leads with the first model it finds for each family, and Pi lists its catalog oldest first (with "(latest)" aliases of 4.5 ahead of 5.5).
    /// Only the newest model of each provider and family keeps its family, so that one leads; the others are still in the searchable list.
    /// </summary>
    internal static IReadOnlyList<ChatModel> LeadingByFamily(IReadOnlyList<ChatModel> models)
    {
        var leaders = models.Where(model => model.Family is not null).GroupBy(model => (model.Provider, model.Family))
            .Select(group => group.OrderByDescending(model => VersionOf(model.Id, model.Family!)).First()).ToHashSet();
        return [.. models.Select(model => model.Family is not null && !leaders.Contains(model) ? model with { Family = null } : model)];
    }

    // The two numbers after the family in an id (claude-opus-5-5, claude-opus-4.5, claude-opus-4-5-20251101): major * 100 + minor; a date or a missing number counts as 0.
    private static int VersionOf(string id, string family)
    {
        var at = id.IndexOf(family, StringComparison.OrdinalIgnoreCase);
        var match = System.Text.RegularExpressions.Regex.Match(at < 0 ? id : id[(at + family.Length)..], @"(?<![0-9])(\d{1,2})(?:[-.](\d{1,2}))?(?![0-9])");
        return match.Success ? int.Parse(match.Groups[1].Value) * 100 + (match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0) : 0;
    }

    private static IReadOnlyList<ChatCommand> CommandsOf(JsonElement response)
    {
        if (!response.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array) return [];
        return [.. commands.EnumerateArray().Select(command => new ChatCommand(PiFolder.Str(command, "name"), PiFolder.Str(command, "description") is { Length: > 0 } text ? text : null) { Source = PiFolder.Str(command, "source") })];
    }

    private async Task ReadAsync(ChatRun mine, Pipe from, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, from.Stop.Token);
        try
        {
            while (await from.Link.ReadLineAsync(stop.Token) is { } line)
            {
                if (line.Length == 0) continue;
                JsonElement element;
                try { element = JsonDocument.Parse(line).RootElement.Clone(); }
                catch (JsonException) { continue; }
                Handle(mine, from, element);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
        string detail;
        lock (errors) detail = string.Join(" ", errors);
        lock (gate)
        {
            if (!Stale(mine))
            {
                folder.SetStatus(ChatStatus.Exited, detail.Length > 0 ? detail : null);
                FlushNow();
                SettleDialogs(null, "session-ended");
            }
        }
        from.End();
    }

    private void Handle(ChatRun mine, Pipe from, JsonElement line)
    {
        var type = PiFolder.Str(line, "type");
        if (type == "response")
        {
            if (PiFolder.Str(line, "id") is { Length: > 0 } id)
            {
                if (from.Take(id) is not { } waiting) return;
                if (PiFolder.Bool(line, "success")) waiting.TrySetResult(line.TryGetProperty("data", out var data) ? data.Clone() : default);
                else waiting.TrySetException(new InvalidOperationException(PiFolder.Str(line, "error") is { Length: > 0 } text ? text : "Pi refused the command."));
            }
            return;
        }
        lock (gate)
        {
            if (Stale(mine)) return;
            if (type == "extension_ui_request")
            {
                ExtensionRequest(line);
                return;
            }
            if (!folder.Apply(line)) Warn("Pi sent an event this host does not fold: " + type);
            ScheduleFlush();
        }
    }

    // For what is logged under the gate: it leaves with the pushes.
    private void Warn(string message) => life.Post(() => log(message));

    private Pipe Running()
    {
        lock (gate) return pipe ?? throw new InvalidOperationException("Pi is not running.");
    }

    private async Task<JsonElement> RequestAsync(JsonObject command, Pipe? to = null)
    {
        var target = to ?? Running();
        var id = "r" + Interlocked.Increment(ref requests);
        command["id"] = id;
        var waiting = target.Expect(id);
        try
        {
            await WriteAsync(target, command.ToJsonString());
            return await waiting.Task.WaitAsync(ResponseTimeout, life.Lifetime);
        }
        catch
        {
            target.Take(id);
            throw;
        }
    }

    private async Task TrySendAsync(JsonObject command, Pipe? to = null, CancellationToken cancellationToken = default)
    {
        try { await WriteAsync(to ?? Running(), command.ToJsonString(), cancellationToken); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    // Every write ends with the session; <paramref name="cancellationToken"/> can end it sooner.
    private async Task WriteAsync(Pipe to, string line, CancellationToken cancellationToken = default)
    {
        using var linked = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(life.Lifetime, cancellationToken) : null;
        var token = linked?.Token ?? life.Lifetime;
        await to.Writer.WaitAsync(token);
        try { await to.Link.WriteLineAsync(line, token); }
        finally { to.Writer.Release(); }
    }

    /// <summary>
    /// Pi's RPC prompt has no file field (its own "@file" is a command-line form), so each finished @path that exists goes out as an absolute host
    /// path Pi's read tool opens: "~" and relative forms are resolved here, on the machine Pi runs on. A path outside the folder is fine for Pi.
    /// </summary>
    internal static void AppendMentions(StringBuilder message, string text, string cwd)
    {
        if (cwd.Length == 0) return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, _, _, _) in ChatMentions.Parse(text + " "))
        {
            string? full = null;
            try { full = ChatFileSearch.Resolve(path, cwd, home); } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
            if (full is not null && (File.Exists(full) || Directory.Exists(full)) && seen.Add(full)) message.Append("\n\nAttached: ").Append(full);
        }
    }

    public async Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments, string? clientId = null)
    {
        ClearDraft(clientId);
        var message = new StringBuilder(text);
        var images = new JsonArray();
        foreach (var attachment in attachments ?? [])
        {
            if (attachment.Data is { Length: > 0 } data && attachment.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true)
                images.Add((JsonNode)new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = attachment.MediaType });
            else if (attachment.Path.Length > 0 && (File.Exists(attachment.Path) || Directory.Exists(attachment.Path))) message.Append("\n\nAttached: ").Append(attachment.Path);
            else if (attachment.Path.Length > 0) lock (gate) { folder.Notice(ChatNoticeLevel.Warning, $"{attachment.Name} was not sent: the machine that runs Pi has no file at that path."); ScheduleFlush(); }
        }
        AppendMentions(message, text, Header.Cwd ?? "");
        var command = new JsonObject { ["type"] = "prompt", ["message"] = message.ToString() };
        if (images.Count > 0) command["images"] = images;
        bool busy;
        lock (gate)
        {
            busy = folder.Header.Status == ChatStatus.Running;
            if (busy)
            {
                folder.AddQueued(text, attachments);
                ScheduleFlush();
            }
        }
        if (busy) command["streamingBehavior"] = "steer";
        try { await RequestAsync(command); }
        catch (InvalidOperationException error)
        {
            lock (gate)
            {
                folder.Notice(ChatNoticeLevel.Error, "Pi did not take the message: " + error.Message);
                ScheduleFlush();
            }
            throw;
        }
    }

    /// <summary>Settles a queued row the user removes. Pi cannot take a message back, so a row Pi already took is dropped (its removal is pushed again) and one it still holds fails.</summary>
    public void Dequeue(string itemId)
    {
        lock (gate)
        {
            if (folder.IsQueued(itemId)) throw new NotSupportedException("Pi does not take back a queued message.");
            if (!folder.Drop(itemId)) Push(new ChatRemovePush(workspaceId, chatId, itemId));
            FlushNow();
        }
    }

    public async Task InterruptAsync() => await TrySendAsync(new JsonObject { ["type"] = "abort" });

    public async Task<ChatHeader> SetModelAsync(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0) throw new InvalidOperationException("A Pi model is named provider/id.");
        await RequestAsync(new JsonObject { ["type"] = "set_model", ["provider"] = value[..slash], ["modelId"] = value[(slash + 1)..] });
        lock (gate) { folder.Update(header => header with { Model = value, Pending = null }); FlushNow(); return folder.Header; }
    }

    public async Task<ChatHeader> SetEffortAsync(string value)
    {
        await RequestAsync(new JsonObject { ["type"] = "set_thinking_level", ["level"] = value });
        lock (gate) { folder.Update(header => header with { Effort = value, Pending = null }); FlushNow(); return folder.Header; }
    }

    /// <summary>Names the Pi session; Pi keeps the name in its session file, so a reopened chat shows it.</summary>
    public async Task SetTitleAsync(string title)
    {
        await RequestAsync(new JsonObject { ["type"] = "set_session_name", ["name"] = title });
        lock (gate) { folder.Update(header => header with { Title = title }); ScheduleFlush(); }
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
    /// Ends Pi and settles what was open. A start still under way is over at once; whatever it still makes is released, and
    /// disposal awaits it.
    /// </summary>
    public async Task CloseAsync()
    {
        var ended = life.End();
        lock (gate)
        {
            (run, pipe) = (null, null);
            folder.SetStatus(ChatStatus.Exited);
            FlushNow();
        }
        await ended;
        // Releasing Pi settled its open dialogs.
        lock (gate) FlushNow();
        await life.Flushed();
    }

    /// <summary>Closes the chat and returns once every task it started has ended; nothing is pushed afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        await life.DisposeAsync();
    }
}