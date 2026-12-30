using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.ClaudeCode.Host.Chat;

/// <summary>
/// The host half of chat mode: the registry of chats, the launch rules for their headless child (the same environment,
/// prompt file and launch contributions a terminal launch gets), the persisted records that revive a chat after a restart,
/// and the handler of every <see cref="ChatContract"/> method.
/// </summary>
internal sealed class ClaudeChatHost
{
    private const string RecordsState = "chats";
    private const string DraftsState = "drafts";

    private readonly IPluginHostContext context;
    private readonly Func<TerminalRef, IReadOnlyDictionary<string, string>> pluginEnvironment;
    private readonly Func<string> loopbackRoot;
    private readonly Action<ClaudeCodeStatusPush> status;
    private readonly string hookPluginDirectory;
    private readonly Func<string, IReadOnlyList<ClaudeMcpState>> mcpStates;
    private readonly ConcurrentDictionary<(string, string), ClaudeChatSession> sessions = new();
    private readonly ConcurrentDictionary<ClaudeChatSession, Task> retiring = new();
    private readonly Lock recordsGate = new();
    private readonly ChatTurns turns = new();
    private readonly ChatDrafts drafts;

    public ClaudeChatHost(IPluginHostContext context, Func<TerminalRef, IReadOnlyDictionary<string, string>> pluginEnvironment, Func<string> loopbackRoot,
        Action<ClaudeCodeStatusPush> status, string hookPluginDirectory, Func<string, IReadOnlyList<ClaudeMcpState>> mcpStates)
    {
        this.mcpStates = mcpStates;
        this.context = context;
        this.pluginEnvironment = pluginEnvironment;
        this.loopbackRoot = loopbackRoot;
        this.status = status;
        this.hookPluginDirectory = hookPluginDirectory;
        drafts = new ChatDrafts(() => context.ReadState<Dictionary<string, StoredDraft>>(DraftsState, []), all => context.WriteState(DraftsState, all), Publish, message => context.Log.Warn(message));
    }

    /// <summary>A removed workspace takes its chats' drafts with it.</summary>
    public void ForgetWorkspace(string workspaceId) => drafts.ForgetWorkspace(workspaceId);

    private static string RecordKey(string workspaceId, string chatId) => workspaceId + "\0" + chatId;

    private ChatRecord? LoadRecord(string workspaceId, string chatId) =>
        context.ReadState<Dictionary<string, ChatRecord>>(RecordsState, []).GetValueOrDefault(RecordKey(workspaceId, chatId));

    private void SaveRecord(ChatRecord record)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<Dictionary<string, ChatRecord>>(RecordsState, []);
            all[RecordKey(record.WorkspaceId, record.ChatId)] = record;
            context.WriteState(RecordsState, all);
        }
    }

    private ClaudeChatSession Session(string workspaceId, string chatId) =>
        sessions.TryGetValue((workspaceId, chatId), out var session) ? session : throw new InvalidOperationException("Unknown chat: " + chatId);

    private ClaudeChatSession Create(ChatRecord record) =>
        sessions.AddOrUpdate((record.WorkspaceId, record.ChatId), _ => Build(record), (_, existing) => existing);

    private ClaudeChatSession Build(ChatRecord record)
    {
        var session = new ClaudeChatSession(record, new ChatDeps(Launch, Publish, status, SaveRecord, message => context.Log.Warn(message), ShellOf, mcpStates));
        ChatMemory.Sessions.Add(session, null);
        return session;
    }

    // A push the wire refuses is logged, never allowed to take the session's flush down with it.
    private void Publish(ChatPush push)
    {
        try { context.Publish(ChatContract.Updates, push); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            context.Log.Warn($"could not publish a chat {push.GetType().Name}: {error.Message}");
        }
    }

    // What a bash-mode command runs with: the environment a terminal of this workspace gets, in the chat's directory.
    private async Task<(IReadOnlyDictionary<string, string> Environment, string Cwd)> ShellOf(ChatRecord record, CancellationToken cancellationToken)
    {
        var environment = await context.ShellEnvironmentAsync(new TerminalRef(record.WorkspaceId, record.ChatId), cancellationToken);
        var cwd = record.Cwd is { } known && Directory.Exists(known) ? known : record.WorkspaceId;
        return (environment, cwd);
    }

    public void Register()
    {
        context.AgentSessions(() => [.. sessions.Values.Where(session => session.Pid is not null).Select(session => new AgentSession(session.Record.WorkspaceId, session.Record.ChatId, session.Pid!.Value, "claude-code", session.Record.Title))]);
        context.Method(ChatContract.Open, (p, _, _) => new ValueTask<ChatHeader>(turns.Run((p.WorkspaceId, p.ChatId), () => OpenAsync(p).AsTask())));
        context.Method(ChatContract.Snapshot, async (p, _, _) =>
        {
            var draft = new ChatDraftPush(p.WorkspaceId, p.ChatId, drafts.Get(p.WorkspaceId, p.ChatId));
            return (IReadOnlyList<ChatPush>)[draft, .. sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session) ? await session.SnapshotAsync() : []];
        });
        context.Method(ChatContract.DebugLog, (p, _, _) => ValueTask.FromResult(new ChatDebugLogResult(sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session) ? session.DebugEntries() : [])));
        context.Method(ChatContract.DebugClear, (p, _, _) =>
        {
            if (sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session)) session.ClearDebug();
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.SetDraft, (p, _, _) => ValueTask.FromResult(drafts.Set(p.WorkspaceId, p.ChatId, p.Text, p.ClientId)));
        context.Method(ChatContract.Send, async (p, _, _) =>
        {
            var session = Session(p.WorkspaceId, p.ChatId);
            // A send from a draft claims its revision first, so two clients sending one draft at the same moment send it once.
            long? claimed = p.DraftRevision is > 0 and var revision ? revision : null;
            var previous = claimed is { } mine ? drafts.Claim(p.WorkspaceId, p.ChatId, mine) : 0;
            try { await session.SendAsync(p.Text, p.Attachments); }
            catch
            {
                if (claimed is { } held) drafts.Release(p.WorkspaceId, p.ChatId, held, previous);
                throw;
            }
            if (claimed is not null) drafts.Clear(p.WorkspaceId, p.ChatId, p.ClientId);
            return new Ack();
        });
        context.Method(ChatContract.Interrupt, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).InterruptAsync();
            return new Ack();
        });
        context.Method(ChatContract.Close, async (p, _, _) => await turns.Run((p.WorkspaceId, p.ChatId), async () =>
        {
            if (!sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var session)) return new Ack();
            await session.CloseAsync();
            // The transcript stays on disk and reopening replays it into a new session, so a closed chat keeps none of its
            // items in memory (each kept them all, for the app's life). Opening is serialized with this, so none started since.
            if (sessions.TryRemove(new((p.WorkspaceId, p.ChatId), session))) Retire(session);
            return new Ack();
        }));
        context.Method(ChatContract.SetModel, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetModelAsync(p.Value));
        context.Method(ChatContract.SetPermissionMode, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetPermissionModeAsync(p.Value));
        context.Method(ChatContract.SetEffort, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).SetEffortAsync(p.Value));
        context.Method(ChatContract.SetTitle, (p, _, _) =>
        {
            Session(p.WorkspaceId, p.ChatId).SetTitle(p.Value.Trim());
            return ValueTask.FromResult(new Ack());
        });
        context.Method(ChatContract.Answer, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).AnswerAsync(p);
            return new Ack();
        });
        context.Method(ChatContract.AnswerQuestion, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).AnswerQuestionAsync(p);
            return new Ack();
        });
        context.Method(ChatContract.Dequeue, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).DequeueAsync(p.ItemId);
            return new Ack();
        });
        context.Method(ChatContract.EditQueued, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).EditQueuedAsync(p.ItemId, p.Text);
            return new Ack();
        });
        context.Method(ChatContract.SendQueuedNow, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).SendQueuedNowAsync(p.ItemId);
            return new Ack();
        });
        context.Method(ChatContract.RunShell, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).RunShellAsync(p.Command);
            return new Ack();
        });
        context.Method(ChatContract.StopShell, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).StopShellAsync();
            return new Ack();
        });
        context.Method(ChatContract.DismissSide, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).DismissSideAsync(p.ItemId);
            return new Ack();
        });
        context.Method(ChatContract.Rewind, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).RewindAsync(p.Uuid, p.Files == true);
            return new Ack();
        });
        context.Method(ChatContract.RewindPreview, async (p, _, _) => await Session(p.WorkspaceId, p.ChatId).RewindPreviewAsync(p.Uuid));
        context.Method(ChatContract.Fork, (p, _, _) => Task.Run(() => Fork(p)).ToValueTask());
        context.Method(ChatContract.StopTask, async (p, _, _) =>
        {
            await Session(p.WorkspaceId, p.ChatId).StopTaskAsync(p.TaskId);
            return new Ack();
        });
        // A whole output is unpacked and a script's part is read out of it: work for a pool thread, not the caller's.
        context.Method(ChatContract.ItemDetail, (p, _, ct) =>
            Task.Run(() => new ChatDetail(Session(p.WorkspaceId, p.ChatId).ItemDetail(p.ItemId, p.Part, p.Eval) ?? ""), ct).ToValueTask());
        context.Method(ChatContract.Sessions, (p, _, ct) => Task.Run(() => ListSessions(p.WorkspaceId, ct), ct).ToValueTask());
        context.Method(ChatContract.Files, async (p, _, ct) => await FindFilesAsync(p, ct));
        context.Method(ChatContract.CompletePath, (p, _, ct) => Task.Run(() => CompletePath(p, ct), ct).ToValueTask());
    }

    // Disposing waits for every task the chat started, a start still in progress included; Close does not wait for that,
    // but the host's own disposal does.
    private void Retire(ClaudeChatSession session)
    {
        var disposed = session.DisposeAsync();
        retiring[session] = disposed;
        _ = disposed.ContinueWith(_ => retiring.TryRemove(session, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Writes a draft change that still waits for its delay.</summary>
    public void SaveDrafts() => drafts.Save();

    public async Task DisposeAsync()
    {
        var all = sessions.Values.ToArray();
        sessions.Clear();
        await Task.WhenAll(all.Select(session => session.DisposeAsync()).Concat(retiring.Values));
        drafts.Dispose();
    }

    private async ValueTask<ChatHeader> OpenAsync(ChatOpenParams p)
    {
        if (sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var existing) && existing.Active) return existing.Header;
        // Two children writing one transcript would mix two conversations: a session another tab of this workspace runs is refused here, whatever the caller asked.
        if (p.ResumeSessionId is { } resume && p.Fork != true &&
            sessions.Values.FirstOrDefault(other => other.Active && other.Record.WorkspaceId == p.WorkspaceId && other.Record.ChatId != p.ChatId && other.Record.SessionId == resume) is { } running)
            throw new InvalidOperationException($"That conversation is already open in another tab (chat {running.Record.ChatId}).");
        var settings = context.Settings<ClaudeCodeSettings>();
        var record = existing?.Record ?? await Task.Run(() => LoadRecord(p.WorkspaceId, p.ChatId));
        var cwd = p.WorkspaceId;
        if (record is null)
        {
            var fresh = new ChatRecord(p.WorkspaceId, p.ChatId)
            {
                SessionId = p.ResumeSessionId ?? (AgentResume.IsSessionId(p.ChatId) ? p.ChatId : Guid.NewGuid().ToString()),
                Cwd = cwd,
                Model = p.Model ?? Empty(settings.Model),
                Effort = p.Effort ?? Empty(settings.Effort),
                PermissionMode = p.PermissionMode ?? Empty(settings.PermissionMode),
                Chrome = p.Chrome,
                CodeMode = NewChatCodeMode(p, settings, cwd)
            };
            record = p.Fork == true && p.ResumeSessionId is { } source ? fresh with { ForkOf = source, SessionId = null } : fresh;
            SaveRecord(record);
        }
        var session = existing ?? Create(record);
        var header = session.Begin();
        var (spawn, transcript) = await Task.Run(() => Plan(record));
        _ = session.StartAsync(spawn, transcript, record.ForkOf is null ? null : record.ForkBefore);
        return header;
    }

    // The mode a new chat record keeps. A chat that resumes or forks a session takes that session's own mode (its file says it; a saved
    // file without the line is an ordinary session). A new chat takes the menu's one-shot choice, else a value the user's own command,
    // environment or Claude settings give, else the setting.
    private static bool NewChatCodeMode(ChatOpenParams p, ClaudeCodeSettings settings, string cwd)
    {
        if (p.ResumeSessionId is { } resumed && AgentResume.IsSessionId(resumed))
        {
            if (AgentResume.SessionCodeMode(cwd, resumed) is { } recorded) return recorded;
            if (AgentResume.SessionExists(cwd, resumed)) return false;
        }
        return p.CodeMode ?? Configured(settings) ?? settings.CodeMode;
    }

    private static bool? Configured(ClaudeCodeSettings settings) => CodeModeEnvironment.Configured(ClaudeCommandLine.Parse(settings.Command).Environment,
        Environment.GetEnvironmentVariable(CodeModeEnvironment.Variable), PermissionModeProbe.UserSetting("env", CodeModeEnvironment.Variable))?.On;

    private static string? Empty(string value) => value.Length == 0 ? null : value;

    // How this open continues the conversation: a fork branches from its source, a recorded session resumes when its
    // transcript is on disk and otherwise starts afresh under the same id. The transcript is what the view shows first.
    private static (ChatSpawn Spawn, string? Transcript) Plan(ChatRecord record)
    {
        var cwd = record.Cwd ?? record.WorkspaceId;
        if (record.ForkOf is { } source)
            return (new ChatSpawn(null, source, true, null), AgentResume.TranscriptPath(cwd, source));
        var id = record.SessionId ?? record.ChatId;
        return AgentResume.TranscriptPath(cwd, id) is { } path
            ? (new ChatSpawn(null, id, false, null), path)
            : (new ChatSpawn(id, null, false, null), null);
    }

    private ChatForked Fork(ChatRewindParams p)
    {
        if (!sessions.TryGetValue((p.WorkspaceId, p.ChatId), out var live)) throw new InvalidOperationException("Failed to fork conversation: Unknown session id");
        var source = live.Record;
        var copy = new ChatRecord(p.WorkspaceId, Guid.NewGuid().ToString())
        {
            Cwd = source.Cwd,
            Model = source.Model,
            Effort = source.Effort,
            PermissionMode = source.PermissionMode,
            Chrome = source.Chrome,
            CodeMode = source.CodeMode,
            Title = source.Title is { } title ? title + " (fork)" : null,
            ForkOf = source.SessionId ?? source.ChatId,
            ForkBefore = p.Uuid
        };
        SaveRecord(copy);
        return new ChatForked(copy.ChatId) { PromptText = live.PromptTextOf(p.Uuid) };
    }

    private ChatSessionList ListSessions(string workspaceId, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(AgentResume.ExpectedTranscriptPath(workspaceId, Guid.Empty.ToString()));
        if (directory is null || !Directory.Exists(directory)) return new([]);
        var found = new List<ChatSessionInfo>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.jsonl").OrderByDescending(file => file.LastWriteTimeUtc).Take(50))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (!AgentResume.IsSessionId(id)) continue;
            found.Add(new ChatSessionInfo(id, FirstPrompt(file.FullName) ?? id, file.LastWriteTimeUtc.ToString("o")));
        }
        // Which of them a chat runs now, and which a chat started (its record names the session).
        var running = sessions.Values.Where(session => session.Active && session.Record.WorkspaceId == workspaceId && session.Record.SessionId is not null)
            .GroupBy(session => session.Record.SessionId!).ToDictionary(group => group.Key, group => group.First().Record.ChatId);
        var started = context.ReadState<Dictionary<string, ChatRecord>>(RecordsState, []).Values
            .Where(record => record.WorkspaceId == workspaceId && record.SessionId is not null).Select(record => record.SessionId!).ToHashSet();
        return new([.. found.Select(info => info with { ChatId = running.GetValueOrDefault(info.SessionId), StartedIn = started.Contains(info.SessionId) ? "chat" : null })]);
    }

    /// <summary>A session's title from its first prompt: command wrappers (<c>&lt;command-name&gt;/clear&lt;/command-name&gt;</c>) read as the command, local-command output and caveats are noise, whitespace collapses to one line; null when nothing readable is left.</summary>
    internal static string? SessionTitle(string? text)
    {
        if (text is null) return null;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<(local-command-[a-z]+|system-reminder)>.*?</\1>", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
        var command = System.Text.RegularExpressions.Regex.Match(text, @"<command-name>\s*(.*?)\s*</command-name>", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (command.Success)
        {
            var args = System.Text.RegularExpressions.Regex.Match(text, @"<command-args>(.*?)</command-args>", System.Text.RegularExpressions.RegexOptions.Singleline);
            text = command.Groups[1].Value + " " + args.Groups[1].Value;
        }
        if (text.TrimStart().StartsWith('<')) text = System.Text.RegularExpressions.Regex.Replace(text, @"</?[a-z][a-z-]*>", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length == 0 || text.StartsWith("Caveat: The messages below were generated by the user while running local commands", StringComparison.Ordinal)) return null;
        return text.Length > 120 ? text[..120] : text;
    }

    private static string? FirstPrompt(string path)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            for (var lines = 0; lines < 200 && reader.ReadLine() is { } line; lines++)
            {
                if (!line.Contains("\"type\":\"user\"", StringComparison.Ordinal)) continue;
                var message = JsonElement.Parse(line);
                if (ChatFolder.Str(message, "type") != "user" || message.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True) continue;
                if (!message.TryGetProperty("message", out var body) || !body.TryGetProperty("content", out var content)) continue;
                var text = content.ValueKind == JsonValueKind.String ? content.GetString()
                    : content.ValueKind == JsonValueKind.Array ? string.Concat(content.EnumerateArray().Select(block => ChatFolder.Str(block, "text")).Where(piece => piece?.StartsWith("<bash-", StringComparison.Ordinal) != true)) : null;
                // A bash-mode command's input and output are not what the conversation is about.
                if (text is not null && !text.StartsWith("<bash-", StringComparison.Ordinal) && SessionTitle(text) is { } title) return title;
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    // One level of the directory the typed prefix names, listed on this host with its own home (see ChatFileSearch.ListPath).
    private ChatPathList CompletePath(ChatPathParams p, CancellationToken cancellationToken)
    {
        var cwd = LoadRecord(p.WorkspaceId, p.ChatId)?.Cwd ?? p.WorkspaceId;
        return ChatFileSearch.ListPath(p.Prefix, cwd, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 50, cancellationToken);
    }

    private async ValueTask<ChatFileList> FindFilesAsync(ChatFilesParams p, CancellationToken cancellationToken) =>
        await ChatFileSearch.FindAsync(context.ListFilesAsync, p.WorkspaceId, p.Query, cancellationToken);

    /// <summary>The chats whose Claude Code runs now.</summary>
    public IReadOnlyList<ClaudeChatSession> Running() => [.. sessions.Values.Where(session => session.Pid is not null)];

    /// <summary>
    /// The command line of a Claude Code that only answers control requests: what a chat in this folder gets, so it signs in with the same
    /// account and sees the same servers, but with no saved session and without the user's hooks, which are for real sessions.
    /// </summary>
    public ChatLaunch ControlLaunch(string workspaceId, string root, string tabKey)
    {
        var launch = Launch(new ChatRecord(workspaceId, tabKey) { Cwd = root, Chrome = false }, new ChatSpawn(null, null, false, null));
        var arguments = launch.Arguments.ToList();
        arguments.AddRange(["-p", "--no-session-persistence"]);
        // Two --settings may not merge, so a launch that brings its own keeps it.
        if (!arguments.Any(word => word == "--settings" || word.StartsWith("--settings=", StringComparison.Ordinal))) arguments.AddRange(["--settings", "{\"disableAllHooks\":true}"]);
        return launch with { Arguments = arguments, Debug = false };
    }

    /// <summary>The directory a chat works in, or null when there is no chat of this id. Reads memory and the plugin's state.</summary>
    public string? CwdOf(string workspaceId, string chatId) =>
        (sessions.TryGetValue((workspaceId, chatId), out var live) ? live.Record : LoadRecord(workspaceId, chatId)) is { } record
            ? record.Cwd is { } known && Directory.Exists(known) ? known : workspaceId : null;

    /// <summary>The command line the chat's next start would get, for measuring what it loads; null when there is no such chat or its launch is blocked.</summary>
    public IReadOnlyList<string>? ArgumentsOf(string workspaceId, string chatId)
    {
        if ((sessions.TryGetValue((workspaceId, chatId), out var live) ? live.Record : LoadRecord(workspaceId, chatId)) is not { } record) return null;
        try { return Launch(record, new ChatSpawn(null, null, false, null)).Arguments; }
        catch (InvalidOperationException) { return null; }
    }

    // The child gets what a terminal launch gets: the plugin's environment (prompt file, IDE bridge port, scratch and
    // worktree directories), the host's MCP address keyed to this chat, and every other plugin's launch contribution.
    private ChatLaunch Launch(ChatRecord record, ChatSpawn spawn)
    {
        var settings = context.Settings<ClaudeCodeSettings>();
        var terminal = new TerminalRef(record.WorkspaceId, record.ChatId);
        var cwd = record.Cwd is { } known && Directory.Exists(known) ? known : record.WorkspaceId;
        // The setting's own variables come first, then other plugins' contributions, then tereditor's: the last one wins.
        var own = new Dictionary<string, string>(pluginEnvironment(terminal))
        {
            ["TEREDITOR_MCP_URL"] = $"{loopbackRoot()}/mcp/{context.TerminalToken(terminal)}",
            ["TEREDITOR_UI_LAUNCH"] = "claude",
            // The chat reports its own status from the stream; the hook plugin must not report it a second time.
            [ClaudeCodeContract.StatusUrlVariable] = ""
        };
        if (settings.DisableAgentView) own["CLAUDE_CODE_DISABLE_AGENT_VIEW"] = "true";
        // The chat's own session decides code mode, set or cleared outright; a record without the field reads as off.
        var codeMode = record.CodeMode ?? false;
        own[CodeModeEnvironment.Variable] = CodeModeEnvironment.Value(codeMode);

        var line = ClaudeCommandLine.Parse(settings.Command);
        var contributions = context.AgentLaunchContributions("claude");
        var executable = line.Executable;
        var prefix = new List<string>();
        foreach (var contribution in contributions.Where(contribution => !contribution.ReplacesExecutable)) prefix.AddRange(contribution.Wrapper);
        if (contributions.FirstOrDefault(contribution => contribution.ReplacesExecutable && contribution.Wrapper.Count > 0) is { } replacer)
            prefix.AddRange(replacer.Wrapper);
        else prefix.Add(executable);
        if ((AgentLaunchComposition.Blocked(contributions) ?? AgentLaunchComposition.Conflict(contributions, line.Arguments)) is { } blocked) throw new InvalidOperationException(blocked);
        var arguments = new List<string>();
        foreach (var contribution in contributions) arguments.AddRange(contribution.Arguments);
        var environment = new Dictionary<string, string>(line.Environment);
        var contributed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in contributions.SelectMany(contribution => contribution.Environment))
            if (contributed.Add(name)) environment[name] = value;
        foreach (var (name, value) in own) environment[name] = value;
        arguments.AddRange(line.Arguments);
        // A headless run reads the variable only from the env block of --settings (Claude Code says so itself), and two --settings may not merge.
        if (codeMode)
        {
            if (arguments.Any(word => word.Trim('\'', '"') is var bare && (bare == "--settings" || bare.StartsWith("--settings=", StringComparison.Ordinal))))
                throw new InvalidOperationException("This chat runs in code mode, which needs a --settings argument of its own. The launch already has one, from the launch command or the model source. Start a new chat without code mode, or remove the other --settings.");
            arguments.AddRange(["--settings", CodeModeEnvironment.SettingsArgument(true)]);
        }
        if (ClaudeToolPolicy.FlagFor([.. contributions.SelectMany(contribution => contribution.Arguments), .. line.Arguments]) is { } denial) arguments.Add(denial);
        // No -p: the Agent SDK starts the CLI the same way, and piped stdin keeps it out of the TUI (ChatProcess redirects stdin). The
        // CLI documents neither: its help says these flags need --print. A child with a terminal as stdin would start the TUI.
        // No agent teams either: Claude Code starts teammates only in an interactive session. In a chat a named Agent call runs as
        // an ordinary subagent (its docs, and seen with 2.1.348).
        arguments.AddRange(["--output-format", "stream-json", "--verbose", "--input-format", "stream-json", "--include-partial-messages", "--replay-user-messages", "--permission-prompt-tool=stdio"]);
        if (spawn.Resume is { } resume) arguments.AddRange(["--resume", resume]);
        if (spawn.Fork) arguments.Add("--fork-session");
        if (spawn.ResumeAt is { } at) arguments.AddRange(["--resume-session-at", at]);
        if (spawn.SessionId is { } sessionId) arguments.AddRange(["--session-id", sessionId]);
        if (record.Model is { Length: > 0 } model) arguments.AddRange(["--model", model]);
        if (record.Effort is { Length: > 0 } effort) arguments.AddRange(["--effort", effort]);
        if (record.PermissionMode is { Length: > 0 } mode) arguments.AddRange(["--permission-mode", mode]);
        // A chat behaves like a terminal session: a run without its own choice gets Chrome when tereditor's setting or the CLI's own default
        // is on. A flag in the launch command is the user's word and stays.
        if (!arguments.Any(word => word is "--chrome" or "--no-chrome"))
        {
            if (record.Chrome == false) arguments.Add("--no-chrome");
            else if (record.Chrome == true || settings.Chrome || ClaudeEnvironment.ChromeByDefault(environment.GetValueOrDefault("CLAUDE_CONFIG_DIR"))) arguments.Add("--chrome");
        }
        if (settings.AppendSystemPrompt && environment.TryGetValue(ClaudeCodeContract.PromptFileVariable, out var promptFile)) arguments.AddRange(["--append-system-prompt-file", promptFile]);
        arguments.AddRange(["--plugin-dir", hookPluginDirectory]);
        return new ChatLaunch(prefix[0], [.. prefix.Skip(1), .. arguments], environment, cwd) { Debug = settings.DebugMode };
    }
}

internal static class ChatTasks
{
    public static ValueTask<T> ToValueTask<T>(this Task<T> task) => new(task);
}