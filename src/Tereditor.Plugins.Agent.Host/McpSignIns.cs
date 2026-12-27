using System.Collections.Concurrent;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>What is known of a server's sign-in, with a plain sentence when the last try went wrong. An address nothing is known of has <see cref="None"/>.</summary>
internal sealed record McpSignInStatus(string State, string Message = "")
{
    public const string None = "", Needed = "needed", Waiting = "waiting", SignedIn = "signed-in";
}

/// <summary>What a 401 behind an agent's failure means: none (the server lets tereditor in), renewed (the token was old and there is a new one), or needed.</summary>
internal enum McpRefusal { None, Renewed, Needed }

/// <summary>
/// The sign-ins of the MCP servers tereditor hands to agents, by address. Nothing here runs by itself: a sign-in starts on the user's click,
/// a refresh when a chat starts, a probe when a chat failed. It opens no browser: <see cref="StartAsync"/> answers the address and the client that
/// asked opens it. Tokens are in the store and in the answers of <see cref="TokenAsync"/> only. Only for agents that take their servers from
/// tereditor (ACP): Claude Code and Codex sign in to theirs themselves.
/// </summary>
/// <param name="store">Where the tokens are.</param>
/// <param name="changed">Told that <see cref="Status"/> of some server changed.</param>
/// <param name="ended">Told that a sign-in the user finished in the browser ended: the address, and why it failed or null when it worked.</param>
/// <param name="log">Lines without addresses, codes or tokens.</param>
internal sealed class McpSignIns(McpTokenStore store, Action changed, Action<string, string?> ended, Action<string> log) : IAsyncDisposable
{
    private sealed class Flow
    {
        public readonly CancellationTokenSource Stop = new();
        public Task Work = Task.CompletedTask;
    }

    // One at a time per address: two chats that start together must not both use one refresh token, which a service may answer by ending the sign-in.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
    private readonly ConcurrentDictionary<string, McpSignInStatus> known = new();
    private readonly Dictionary<string, Flow> flows = [];
    private readonly Lock flowsGate = new();

    /// <summary>How long the user has in the browser.</summary>
    internal TimeSpan BrowserLimit { get; init; } = TimeSpan.FromMinutes(5);

    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public McpSignInStatus Status(string url)
    {
        var key = McpTokenStore.Normalize(url);
        return known.TryGetValue(key, out var status) ? status : new(store.Has(key) ? McpSignInStatus.SignedIn : McpSignInStatus.None);
    }

    private void Note(string key, McpSignInStatus? status)
    {
        if (status is null) known.TryRemove(key, out _);
        else known[key] = status;
        changed();
    }

    /// <summary>
    /// Starts a sign-in and answers the address to open in the browser, or null when the server asks for none. The rest runs by itself until the
    /// browser comes back, the time is up or <see cref="Cancel"/>. A second start replaces the first.
    /// </summary>
    public async Task<string?> StartAsync(McpSignInTarget target, CancellationToken cancellationToken)
    {
        var key = McpTokenStore.Normalize(target.Url);
        var flow = new Flow();
        lock (flowsGate)
        {
            if (flows.Remove(key, out var before)) before.Stop.Cancel();
            flows[key] = flow;
        }
        Note(key, new(McpSignInStatus.Waiting));
        McpCallbackListener? callback = null;
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, flow.Stop.Token);
            var probe = await McpOAuth.ProbeAsync(target, null, either.Token);
            if (!probe.Unauthorized)
            {
                if (probe.Status is < 200 or > 299) throw new McpSignInException($"The server answered with status {probe.Status}, which does not ask for a sign-in.");
                if (End(key, flow)) Note(key, null);
                return null;
            }
            callback = new McpCallbackListener();
            var authorization = await McpOAuth.PrepareAsync(target, probe, callback.RedirectUri, either.Token);
            var listening = callback;
            lock (flowsGate)
            {
                if (flows.GetValueOrDefault(key) != flow) throw new OperationCanceledException();
                flow.Work = Task.Run(() => FinishAsync(key, flow, listening, authorization), CancellationToken.None);
            }
            callback = null;
            return authorization.AuthorizeUrl;
        }
        catch (OperationCanceledException)
        {
            // Canceled by the user, or the client that asked went away.
            if (End(key, flow)) Note(key, null);
            throw new McpSignInException("The sign-in was canceled.");
        }
        catch (Exception error)
        {
            // Whatever a server's documents cause, the row never stays at waiting.
            var problem = error switch
            {
                McpSignInException => error.Message,
                System.Net.Sockets.SocketException => "tereditor could not open a port on this computer for the browser's answer.",
                _ => Unexpected(error)
            };
            if (End(key, flow)) Note(key, new(McpSignInStatus.Needed, problem));
            throw new McpSignInException(problem);
        }
        finally { callback?.Dispose(); }
    }

    private async Task FinishAsync(string key, Flow flow, McpCallbackListener callback, McpAuthorization authorization)
    {
        string? problem = null;
        using (callback)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(flow.Stop.Token);
            limit.CancelAfter(BrowserLimit);
            try
            {
                var code = await callback.WaitAsync(answer => McpOAuth.Code(authorization, answer), limit.Token);
                var tokens = await McpOAuth.ExchangeAsync(authorization, code, Clock(), flow.Stop.Token);
                await GatedAsync(key, () =>
                {
                    // A sign-in canceled, replaced or whose server was removed meanwhile leaves nothing behind.
                    flow.Stop.Token.ThrowIfCancellationRequested();
                    store.Save(tokens);
                    return Task.FromResult(true);
                }, flow.Stop.Token);
            }
            catch (OperationCanceledException) when (!flow.Stop.IsCancellationRequested) { problem = "The sign-in took too long. Try again."; }
            catch (OperationCanceledException) { return; }
            catch (McpSignInException error) { problem = error.Message; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { problem = "tereditor could not store the sign-in on this computer."; }
            catch (Exception error) { problem = Unexpected(error); }
        }
        if (!End(key, flow)) return;
        if (problem is not null) log("the sign-in to an MCP server did not work: " + problem);
        Note(key, problem is null ? null : new(McpSignInStatus.Needed, problem));
        ended(key, problem);
    }

    // The type only: the message may repeat what a server sent.
    private string Unexpected(Exception error)
    {
        log("a sign-in to an MCP server ended with " + error.GetType().Name);
        return "The sign-in did not work. Try again.";
    }

    // True when this flow was still the one in charge.
    private bool End(string key, Flow flow)
    {
        lock (flowsGate) return flows.GetValueOrDefault(key) == flow && flows.Remove(key);
    }

    /// <summary>Stops a sign-in that waits for the browser and closes its port.</summary>
    public void Cancel(string url)
    {
        var key = McpTokenStore.Normalize(url);
        Flow? flow;
        lock (flowsGate) if (!flows.Remove(key, out flow)) return;
        flow.Stop.Cancel();
        Note(key, store.Has(key) ? null : new(McpSignInStatus.Needed));
    }

    /// <summary>
    /// Deletes the tokens of these addresses: a sign-out, or servers that were removed or got another address. Only on this
    /// computer: the service is not told.
    /// </summary>
    public async Task ForgetAsync(IEnumerable<string> urls)
    {
        foreach (var key in urls.Select(McpTokenStore.Normalize).Distinct())
        {
            Cancel(key);
            await GatedAsync(key, () => { store.Remove(key); return Task.FromResult(true); }, CancellationToken.None);
            Note(key, null);
        }
    }

    /// <summary>
    /// The token a chat that starts now hands its agent, or null when there is no sign-in. The agent cannot renew it, so a token past half of its
    /// life is renewed first. When that is not possible right now, the token as it is goes out and the server decides.
    /// </summary>
    public Task<string?> TokenAsync(string url, CancellationToken cancellationToken)
    {
        var key = McpTokenStore.Normalize(url);
        return !store.Has(key) ? Task.FromResult<string?>(null) : GatedAsync(key, async () =>
        {
            if (store.Read(key) is not { } tokens) return null;
            var now = Clock();
            if (tokens.ExpiresAt is not { } end || end - now > (end - tokens.IssuedAt) / 2) return tokens.AccessToken;
            if (tokens.RefreshToken is not null)
            {
                var (renewed, over) = await RenewAsync(key, tokens, cancellationToken);
                return renewed?.AccessToken ?? (over ? null : tokens.AccessToken);
            }
            if (end > now) return tokens.AccessToken;
            Over(key);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Asks the server itself whether it refuses tereditor, after an agent said so. <paramref name="used"/> is the token the agent had. A refused
    /// token is renewed when it can be, and deleted when it cannot.
    /// </summary>
    public async Task<McpRefusal> RefusedAsync(McpSignInTarget target, string? used, CancellationToken cancellationToken)
    {
        var key = McpTokenStore.Normalize(target.Url);
        try
        {
            return await GatedAsync(key, async () =>
            {
                var tokens = store.Read(key);
                // Another chat, or the user, got a new token since this agent started.
                if (tokens is not null && tokens.AccessToken != used) return McpRefusal.Renewed;
                if (!(await McpOAuth.ProbeAsync(target, tokens?.AccessToken, cancellationToken)).Unauthorized) return McpRefusal.None;
                if (tokens?.RefreshToken is not null)
                {
                    var (renewed, over) = await RenewAsync(key, tokens, cancellationToken);
                    if (renewed is not null) return McpRefusal.Renewed;
                    if (!over) Note(key, new(McpSignInStatus.Needed));
                    return McpRefusal.Needed;
                }
                if (tokens is not null) Over(key);
                else Note(key, new(McpSignInStatus.Needed));
                return McpRefusal.Needed;
            }, cancellationToken);
        }
        catch (McpSignInException error)
        {
            log("an MCP server could not be asked whether it needs a sign-in: " + error.Message);
            return McpRefusal.None;
        }
    }

    // Callers hold the address's gate. The new tokens are stored before anyone uses them. Over: the service ended the sign-in.
    private async Task<(McpTokens? Tokens, bool Over)> RenewAsync(string key, McpTokens tokens, CancellationToken cancellationToken)
    {
        try
        {
            var renewed = await McpOAuth.RefreshAsync(tokens, Clock(), cancellationToken);
            store.Save(renewed);
            return (renewed, false);
        }
        catch (McpSignInException error)
        {
            log("the sign-in to an MCP server could not be renewed: " + error.Message);
            if (!error.Refused) return (null, false);
            Over(key);
            return (null, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("the renewed sign-in to an MCP server could not be stored: " + error.GetType().Name);
            return (null, false);
        }
    }

    private void Over(string key)
    {
        store.Remove(key);
        Note(key, new(McpSignInStatus.Needed, "The sign-in ended. Sign in again."));
    }

    private async Task<T> GatedAsync<T>(string key, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try { return await run(); }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Flow[] running;
        lock (flowsGate)
        {
            running = [.. flows.Values];
            flows.Clear();
        }
        foreach (var flow in running) await flow.Stop.CancelAsync();
        await Task.WhenAll(running.Select(flow => flow.Work));
    }
}