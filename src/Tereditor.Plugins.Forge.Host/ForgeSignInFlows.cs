using System.Collections.Concurrent;

namespace Tereditor.Plugins.Forge.Host;

/// <summary>A sign-in that failed for a reason the user can read. The message never holds a token or a command.</summary>
public sealed class ForgeSignInException(string message) : IOException(message);

/// <summary>
/// The running sign-ins of one forge. The forge gives the work (<c>run</c>: it calls its tool and reports the browser page) and what to do after
/// the logins may have changed; this keeps the state the form asks for, one sign-in at a time, and ends one that is canceled, that nobody asks
/// about for a minute, or that takes longer than its limit.
/// </summary>
public sealed class ForgeSignInFlows(Func<ForgeStartSignIn, Action<string, string>, CancellationToken, Task<string>> run, Func<Task> changed, Action<string>? log = null) : IDisposable
{
    /// <summary>How long a sign-in lives without a form that asks about it.</summary>
    public TimeSpan Unasked { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A one-time code of a browser sign-in lives fifteen minutes.</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(16);

    private readonly ConcurrentDictionary<string, Running> flows = new();
    private readonly Lock gate = new();

    private sealed class Running(string id)
    {
        public readonly CancellationTokenSource Cancel = new();
        public volatile ForgeSignInFlow State = new(id, ForgeSignInFlow.Working);
        public long Asked = Environment.TickCount64;
        /// <summary>The work ended: a late line of the tool changes nothing.</summary>
        public volatile bool Returned;
    }

    /// <summary>Starts a sign-in and answers at once. One that still runs is canceled: a forge's tool holds one browser sign-in at a time.</summary>
    public ForgeSignInFlow Start(ForgeStartSignIn request)
    {
        var flow = new Running(Guid.NewGuid().ToString("N"));
        lock (gate)
        {
            foreach (var other in flows.Values)
            {
                if (!other.State.Ended) other.Cancel.Cancel();
                else flows.TryRemove(other.State.Id, out _);
            }
            flows[flow.State.Id] = flow;
        }
        _ = Task.Run(() => RunAsync(flow, request));
        return flow.State;
    }

    /// <summary>How a sign-in is going; with Cancel it is ended first. An id this host does not know reads as canceled.</summary>
    public ForgeSignInFlow Read(ForgeSignInFlowQuery query)
    {
        if (!flows.TryGetValue(query.Id, out var flow)) return new(query.Id, ForgeSignInFlow.Canceled);
        Interlocked.Exchange(ref flow.Asked, Environment.TickCount64);
        if (query.Cancel) flow.Cancel.Cancel();
        return flow.State;
    }

    private async Task RunAsync(Running flow, ForgeStartSignIn request)
    {
        var id = flow.State.Id;
        flow.Cancel.CancelAfter(Limit);
        using var watch = new Timer(_ =>
        {
            if (Environment.TickCount64 - Interlocked.Read(ref flow.Asked) > Unasked.TotalMilliseconds) flow.Cancel.Cancel();
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        ForgeSignInFlow end;
        try
        {
            var note = await run(request, (page, code) => { if (!flow.Returned) flow.State = new(id, ForgeSignInFlow.Waiting) { Page = page, Code = code }; }, flow.Cancel.Token);
            end = new(id, ForgeSignInFlow.Done, note);
        }
        catch (OperationCanceledException) { end = new(id, ForgeSignInFlow.Canceled); }
        catch (ForgeSignInException error) { end = new(id, ForgeSignInFlow.Failed, error.Message); }
        catch (Exception error)
        {
            // The type alone: a message made elsewhere is not known to be free of what the user typed.
            log?.Invoke("sign-in failed: " + error.GetType().Name);
            end = new(id, ForgeSignInFlow.Failed, "The sign-in did not finish. Try again.");
        }
        flow.Returned = true;
        // Also after a cancel: the tool may have saved the login just before it was stopped. The end shows once the logins are read again.
        try { await changed(); }
        catch (Exception error) { log?.Invoke("reading the logins again failed: " + error.GetType().Name); }
        flow.State = end;
    }

    public void Dispose()
    {
        foreach (var flow in flows.Values) flow.Cancel.Cancel();
    }
}
