using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.ClaudeCode.Host.Chat;

namespace Tereditor.Plugins.ClaudeCode.Host;

/// <summary>A request Claude Code answered with an error, and the code newer versions add to it.</summary>
internal sealed class ClaudeControlException(string message, string? code) : InvalidOperationException(message)
{
    public string? Code { get; } = code;

    public static ClaudeControlException From(JsonElement response) =>
        new(ChatFolder.Str(response, "error") ?? "Claude Code refused the request.", ChatFolder.Str(response, "error_code"));
}

/// <summary>A running Claude Code that answers control requests about its MCP servers: a chat's own, or one started for a click.</summary>
internal interface IClaudeMcpChannel : IAsyncDisposable
{
    Task<JsonElement> AskAsync(JsonObject request, TimeSpan timeout);
}

/// <summary>One server as <c>mcp_status</c> reports it. Its configuration (headers, environment) is never kept.</summary>
internal sealed record ClaudeMcpRow(string Name, ClaudeMcpStatus Status, string Raw, string? Error, bool Connector)
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task<IReadOnlyList<ClaudeMcpRow>> ReadAsync(IClaudeMcpChannel channel)
    {
        var answer = await channel.AskAsync(new JsonObject { ["subtype"] = "mcp_status" }, Timeout);
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("mcpServers", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        return [.. list.EnumerateArray().Where(entry => ChatFolder.Str(entry, "name") is not null).Select(Of)];
    }

    private static ClaudeMcpRow Of(JsonElement entry)
    {
        var raw = ChatFolder.Str(entry, "status") ?? "unknown";
        var type = entry.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object ? ChatFolder.Str(config, "type") : null;
        return new(ChatFolder.Str(entry, "name")!, raw switch
        {
            "connected" => ClaudeMcpStatus.Connected,
            "needs-auth" => ClaudeMcpStatus.NeedsAuth,
            "pending" => ClaudeMcpStatus.Pending,
            "failed" => ClaudeMcpStatus.Failed,
            "disabled" => ClaudeMcpStatus.Disabled,
            _ => ClaudeMcpStatus.Unknown
        }, raw, ChatFolder.Str(entry, "error") is { Length: > 0 } error ? Clean(error) : null,
            // A server's name proves nothing: where Claude Code got it from does.
            ChatFolder.Str(entry, "source") == "claudeai" || type == "claudeai-proxy");
    }

    /// <summary>A CLI error as one line with nothing secret in it.</summary>
    public static string Clean(string text)
    {
        var line = ChatSecrets.Mask(ChatFolder.Sanitise(text).ReplaceLineEndings(" ").Trim(), []);
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    public static string Explain(Exception error) => error switch
    {
        ClaudeControlException { Code: "mcp_client_registration_unavailable" } => "The sign-in service does not let apps register themselves, so Claude Code cannot sign in. If the service gives you an access token, edit the server and add it as an Authorization header.",
        ClaudeControlException { Code: "mcp_policy_blocked" } => "Your organization's policy blocks this server.",
        ClaudeControlException control when control.Code == "unsupported_request" || control.Message.StartsWith("Unsupported control request", StringComparison.Ordinal) =>
            "This version of Claude Code cannot do that from tereditor. Update Claude Code.",
        TimeoutException => "Claude Code did not answer in time.",
        IOException or OperationCanceledException => "Claude Code stopped before it finished. Try again.",
        _ => Clean(error.Message)
    };
}

/// <summary>What <see cref="ClaudeMcpControl"/> needs from the plugin.</summary>
/// <param name="Chats">Every chat of the app with a running Claude Code.</param>
/// <param name="Open">Starts a short-lived Claude Code in a folder.</param>
/// <param name="Publish">Tells the clients where a workspace's servers stand.</param>
/// <param name="Switched">A server was turned on or off for a project.</param>
internal sealed record ClaudeMcpDeps(Func<IReadOnlyList<ClaudeChatSession>> Chats, Func<string, string, CancellationToken, Task<IClaudeMcpChannel>> Open,
    Action<ClaudeMcpStates> Publish, Action<string> Switched, Action<string> Warn);

/// <summary>
/// Signs in to, reconnects and switches Claude Code's MCP servers with its own control requests. Claude Code runs the sign-in and keeps what comes
/// of it: it names the page, listens on this computer for the browser and connects the server. tereditor only hands the page to the client that
/// clicked and asks until the server is connected. It uses the chat that asked, else a chat of the project, else a Claude Code started for the click.
/// </summary>
/// <remarks>
/// The requests are those of 2.1.356. The public Agent SDK types <c>mcp_status</c>, <c>mcp_reconnect</c> and <c>mcp_toggle</c>, but not
/// <c>mcp_authenticate</c>, so a CLI may refuse that one (<see cref="ClaudeMcpRow.Explain"/>).
/// </remarks>
internal sealed class ClaudeMcpControl(ClaudeMcpDeps deps) : IAsyncDisposable
{
    internal static TimeSpan SignInLimit { get; set; } = TimeSpan.FromMinutes(10);
    internal static TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(45);
    // Finding the sign-in service takes a few requests of Claude Code's own; a reconnect dials the server.
    private static readonly TimeSpan ActLimit = TimeSpan.FromSeconds(60);

    private sealed class Flow
    {
        public CancellationTokenSource Stop { get; } = new();
    }

    private readonly Lock gate = new();
    private readonly Dictionary<(string Workspace, string Server), (ClaudeMcpState State, long At)> known = [];
    private readonly Dictionary<(string Workspace, string Server), Flow> flows = [];
    private readonly HashSet<Task> running = [];
    private readonly CancellationTokenSource disposed = new();
    private long clock;

    public IReadOnlyList<ClaudeMcpState> States(string workspaceId)
    {
        lock (gate) return [.. known.Where(pair => pair.Key.Workspace == workspaceId).Select(pair => pair.Value.State)];
    }

    /// <summary>A point in time for <see cref="Forget"/>, taken before a health check starts.</summary>
    public long Mark()
    {
        lock (gate) return clock;
    }

    /// <summary>Drops what was known before <paramref name="mark"/>, since a newer health check says it; a sign-in under way stays.</summary>
    public void Forget(string workspaceId, long mark)
    {
        lock (gate)
        {
            var old = known.Where(pair => pair.Key.Workspace == workspaceId && pair.Value.At <= mark && !flows.ContainsKey(pair.Key)).Select(pair => pair.Key).ToArray();
            if (old.Length == 0) return;
            foreach (var key in old) known.Remove(key);
        }
        deps.Publish(new(workspaceId, States(workspaceId)));
    }

    private void Note(string workspaceId, string server, ClaudeMcpStatus status, string? message = null)
    {
        lock (gate) known[(workspaceId, server)] = (new(server, status) { Message = message }, ++clock);
        deps.Publish(new(workspaceId, States(workspaceId)));
        // The cards of this workspace's chats show the same state.
        foreach (var chat in deps.Chats().Where(chat => chat.Record.WorkspaceId == workspaceId)) Track(chat.RefreshMcpAsync());
    }

    private void Track(Task work)
    {
        lock (gate) running.Add(work);
        _ = work.ContinueWith(done =>
        {
            lock (gate) running.Remove(done);
            if (done.Exception is { } error) deps.Warn("an MCP server request failed: " + ClaudeMcpRow.Clean(error.GetBaseException().Message));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Does one action. What goes wrong with the server is its state, not an exception, so every client sees it on the server's row.</summary>
    public async Task<ClaudeMcpActionResult> RunAsync(ClaudeMcpActionParams p, string root)
    {
        if (p.Server.Length == 0) throw new InvalidOperationException("Name a server.");
        switch (p.Action)
        {
            case ClaudeMcpAction.SignIn: return await SignInAsync(p, root);
            case ClaudeMcpAction.CancelSignIn:
                if (End((p.WorkspaceId, p.Server), null)) Note(p.WorkspaceId, p.Server, ClaudeMcpStatus.NeedsAuth);
                break;
            default: await ActAsync(p, root); break;
        }
        return new("");
    }

    // The chats whose Claude Code can speak for this project, the one that asked first.
    private List<ClaudeChatSession> Speakers(ClaudeMcpActionParams p, string root)
    {
        var chats = deps.Chats().Where(chat => chat.Record.WorkspaceId == p.WorkspaceId).ToList();
        return [.. chats.Where(chat => chat.ChatId == p.ChatId), .. chats.Where(chat => chat.ChatId != p.ChatId && (chat.Record.Cwd ?? p.WorkspaceId) == root)];
    }

    // The server once it no longer starts, or as it is when that takes too long; null when Claude Code does not list it.
    private static async Task<ClaudeMcpRow?> SettledAsync(IClaudeMcpChannel channel, string server, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + StartLimit;
        while (true)
        {
            var row = (await ClaudeMcpRow.ReadAsync(channel)).FirstOrDefault(row => row.Name == server);
            // Connectors and plugins' servers are added shortly after the start.
            if (row is { Status: not ClaudeMcpStatus.Pending } || DateTime.UtcNow > until) return row;
            if (row is null && DateTime.UtcNow > until - StartLimit + TimeSpan.FromSeconds(15)) return null;
            await Task.Delay(Poll < TimeSpan.FromMilliseconds(500) ? Poll : TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    private bool End((string, string) key, Flow? only)
    {
        Flow? flow;
        lock (gate)
        {
            if (!flows.TryGetValue(key, out flow) || only is not null && flow != only) return false;
            flows.Remove(key);
        }
        flow.Stop.Cancel();
        return true;
    }

    private async Task<ClaudeMcpActionResult> SignInAsync(ClaudeMcpActionParams p, string root)
    {
        var key = (p.WorkspaceId, p.Server);
        var flow = new Flow();
        // A new click replaces a sign-in the user gave up on.
        End(key, null);
        lock (gate) flows[key] = flow;
        Note(p.WorkspaceId, p.Server, ClaudeMcpStatus.Waiting);
        IClaudeMcpChannel? channel = null;
        var stands = ClaudeMcpStatus.NeedsAuth;
        var handed = false;
        try
        {
            channel = Speakers(p, root).Select(chat => chat.McpChannel()).FirstOrDefault(found => found is not null) ?? await deps.Open(p.WorkspaceId, root, flow.Stop.Token);
            var row = await SettledAsync(channel, p.Server, flow.Stop.Token) ?? throw new InvalidOperationException("Claude Code does not list this server here.");
            stands = row.Status;
            if (row.Status == ClaudeMcpStatus.Disabled) throw new InvalidOperationException("This server is turned off. Turn it on first.");
            if (row.Status == ClaudeMcpStatus.Connected)
            {
                if (End(key, flow)) Note(p.WorkspaceId, p.Server, ClaudeMcpStatus.Connected);
                return new("");
            }
            var url = "";
            try
            {
                var answer = await channel.AskAsync(new JsonObject { ["subtype"] = "mcp_authenticate", ["serverName"] = p.Server }, ActLimit).WaitAsync(flow.Stop.Token);
                url = answer.ValueKind == JsonValueKind.Object ? ChatFolder.Str(answer, "authUrl") ?? "" : "";
            }
            // Claude Code cannot always name a connector's own page (an account without an organization): the list of connectors leads there too.
            catch (ClaudeControlException error) when (row.Connector && error.Code != "mcp_policy_blocked") { url = ClaudeMcpPage.Connectors; }
            // No page: Claude Code still had a sign-in it could use, and connects the server with it.
            if (url.Length > 0) url = ClaudeMcpPage.Check(url, row.Connector).AbsoluteUri;
            flow.Stop.Token.ThrowIfCancellationRequested();
            handed = true;
            Track(WaitAsync(key, flow, channel, row.Connector));
            return new(url) { Connector = row.Connector };
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            // Canceled or replaced by a newer click: that one says where the server stands.
            if (End(key, flow)) Note(p.WorkspaceId, p.Server, stands, ClaudeMcpRow.Explain(error));
            return new("");
        }
        finally { if (!handed && channel is not null) await channel.DisposeAsync(); }
    }

    // Asks until the server is connected. Claude Code sees the browser come back for a server of the user's own; a connector is signed in on
    // claude.ai, which tells Claude Code nothing, so it is asked to dial again. A sign-in the user denied is not reported either: only a
    // cancel or the limit ends that wait.
    private async Task WaitAsync((string Workspace, string Server) key, Flow flow, IClaudeMcpChannel channel, bool connector)
    {
        var (status, message) = (ClaudeMcpStatus.NeedsAuth, (string?)"The sign-in was not finished. Try again.");
        try
        {
            var until = DateTime.UtcNow + SignInLimit;
            for (var turn = 1; DateTime.UtcNow < until; turn++)
            {
                await Task.Delay(Poll, flow.Stop.Token);
                if (connector && turn % 3 == 0)
                    try { await channel.AskAsync(new JsonObject { ["subtype"] = "mcp_reconnect", ["serverName"] = key.Server }, ActLimit).WaitAsync(flow.Stop.Token); }
                    catch (Exception error) when (error is ClaudeControlException or TimeoutException) { }
                var row = (await ClaudeMcpRow.ReadAsync(channel).WaitAsync(flow.Stop.Token)).FirstOrDefault(row => row.Name == key.Server);
                if (row?.Status == ClaudeMcpStatus.Connected) { (status, message) = (ClaudeMcpStatus.Connected, null); break; }
                if (row?.Status == ClaudeMcpStatus.Disabled) { (status, message) = (ClaudeMcpStatus.Disabled, null); break; }
                // Signed in, but the server does not take it.
                if (!connector && row?.Status == ClaudeMcpStatus.Failed) { (status, message) = (ClaudeMcpStatus.Failed, row.Error); break; }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException) { message = ClaudeMcpRow.Explain(error); }
        finally { await channel.DisposeAsync(); }
        if (!End(key, flow)) return;
        if (status == ClaudeMcpStatus.Connected) await ReconnectWaitingAsync(key.Server);
        Note(key.Workspace, key.Server, status, message);
    }

    // The sign-in is the computer's, but each running chat keeps the connection it has: those the server refused dial again.
    private async Task ReconnectWaitingAsync(string server) => await Task.WhenAll(deps.Chats().Select(async chat =>
    {
        try
        {
            if (chat.McpChannel() is not { } channel || (await ClaudeMcpRow.ReadAsync(channel)).FirstOrDefault(row => row.Name == server) is not { Status: ClaudeMcpStatus.NeedsAuth }) return;
            await channel.AskAsync(new JsonObject { ["subtype"] = "mcp_reconnect", ["serverName"] = server }, ActLimit);
            await chat.RefreshMcpAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException) { }
    }));

    private async Task ActAsync(ClaudeMcpActionParams p, string root)
    {
        // A turn-off ends a sign-in under way; a reconnect has nothing to do while one runs.
        End((p.WorkspaceId, p.Server), null);
        Note(p.WorkspaceId, p.Server, ClaudeMcpStatus.Pending);
        ClaudeMcpRow? row = null;
        string? problem = null;
        IClaudeMcpChannel? own = null;
        try
        {
            var channels = Speakers(p, root).Select(chat => chat.McpChannel()).OfType<IClaudeMcpChannel>().ToList();
            // One started for the click has just dialed every server: it only says how that went.
            if (channels.Count == 0) channels.Add(own = await deps.Open(p.WorkspaceId, root, disposed.Token));
            var failures = await Task.WhenAll(channels.Select(channel => AskAsync(channel, p, fresh: channel == own)));
            problem = failures[0];
            row = await SettledAsync(channels[0], p.Server, disposed.Token);
            if (row is null) problem ??= "Claude Code does not list this server here.";
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException or System.ComponentModel.Win32Exception) { problem = ClaudeMcpRow.Explain(error); }
        // Claude Code writes the switch to its own file as it leaves.
        finally { if (own is not null) await own.DisposeAsync(); }
        var status = row?.Status ?? ClaudeMcpStatus.Failed;
        // A server that connected, asks for a sign-in or was turned off as asked says so by its state alone.
        var settled = status is ClaudeMcpStatus.Connected or ClaudeMcpStatus.NeedsAuth || status == ClaudeMcpStatus.Disabled && p.Action == ClaudeMcpAction.TurnOff;
        Note(p.WorkspaceId, p.Server, status, settled ? null : problem ?? row?.Error);
        if (p.Action is ClaudeMcpAction.TurnOn or ClaudeMcpAction.TurnOff) deps.Switched(p.WorkspaceId);
    }

    private static async Task<string?> AskAsync(IClaudeMcpChannel channel, ClaudeMcpActionParams p, bool fresh)
    {
        if (fresh)
        {
            var row = await SettledAsync(channel, p.Server, CancellationToken.None);
            if (row is null || p.Action == ClaudeMcpAction.Reconnect && row.Status != ClaudeMcpStatus.Disabled) return null;
        }
        var request = p.Action == ClaudeMcpAction.Reconnect ? new JsonObject { ["subtype"] = "mcp_reconnect", ["serverName"] = p.Server }
            : new JsonObject { ["subtype"] = "mcp_toggle", ["serverName"] = p.Server, ["enabled"] = p.Action == ClaudeMcpAction.TurnOn };
        try { await channel.AskAsync(request, ActLimit); }
        // It dialed, and the server's own state says the rest.
        catch (ClaudeControlException error) when (error.Code is "mcp_server_needs_auth" or "mcp_server_pending" || error.Message.StartsWith("Server status: ", StringComparison.Ordinal)) { return null; }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or OperationCanceledException) { return ClaudeMcpRow.Explain(error); }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        disposed.Cancel();
        Flow[] open;
        Task[] left;
        lock (gate)
        {
            open = [.. flows.Values];
            flows.Clear();
        }
        foreach (var flow in open) flow.Stop.Cancel();
        lock (gate) left = [.. running];
        try { await Task.WhenAll(left).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException or IOException or OperationCanceledException) { }
    }
}

/// <summary>
/// A Claude Code started for one click, spoken to over stream-json and never given a prompt, so no model is asked and no conversation is kept.
/// Its traffic is not logged.
/// </summary>
internal sealed class ClaudeMcpProcess : IClaudeMcpChannel
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> asked = [];
    private ChatProcess process = null!;
    private string lastError = "";
    private bool ended;
    private long sequence;

    private ClaudeMcpProcess() { }

    public static async Task<IClaudeMcpChannel> StartAsync(ChatLaunch launch, CancellationToken cancellationToken)
    {
        var channel = new ClaudeMcpProcess();
        channel.process = await Task.Run(() => ChatProcess.Start(launch.Executable, launch.Arguments, launch.Environment, launch.Cwd, channel.OnLine, channel.OnError), cancellationToken);
        _ = channel.EndedAsync();
        try
        {
            await channel.AskAsync(new JsonObject { ["subtype"] = "initialize" }, TimeSpan.FromSeconds(30)).WaitAsync(cancellationToken);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    private void OnError(string text)
    {
        lock (gate) lastError = text;
    }

    private Task OnLine(string line)
    {
        JsonElement message;
        try { message = JsonElement.Parse(line); }
        catch (JsonException) { return Task.CompletedTask; }
        if (message.ValueKind != JsonValueKind.Object || ChatFolder.Str(message, "type") != "control_response" || !message.TryGetProperty("response", out var body)) return Task.CompletedTask;
        TaskCompletionSource<JsonElement>? pending;
        lock (gate) if (ChatFolder.Str(body, "request_id") is not { } id || !asked.Remove(id, out pending)) return Task.CompletedTask;
        if (ChatFolder.Str(body, "subtype") == "error") pending.TrySetException(ClaudeControlException.From(body));
        else pending.TrySetResult(body.TryGetProperty("response", out var result) ? result.Clone() : ClaudeJson.EmptyObject());
        return Task.CompletedTask;
    }

    private async Task EndedAsync()
    {
        await process.Exited;
        lock (gate)
        {
            ended = true;
            foreach (var pending in asked.Values) pending.TrySetException(Stopped());
            asked.Clear();
        }
    }

    // Callers hold the gate.
    private Exception Stopped() => lastError.Length > 0 ? new InvalidOperationException("Claude Code stopped: " + lastError) : new IOException("Claude Code stopped.");

    public async Task<JsonElement> AskAsync(JsonObject request, TimeSpan timeout)
    {
        var id = "mcp-" + Interlocked.Increment(ref sequence);
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (ended) throw Stopped();
            asked[id] = pending;
        }
        try
        {
            await process.WriteAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request }.ToJsonString());
            return await pending.Task.WaitAsync(timeout);
        }
        finally { lock (gate) asked.Remove(id); }
    }

    public async ValueTask DisposeAsync() => await process.StopAsync(TimeSpan.FromSeconds(10));
}