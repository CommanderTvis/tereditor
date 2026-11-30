using Avalonia.Threading;

namespace Tereditor.UI;

/// <summary>
/// "Newest request wins", for something a window shows. Starting a request cancels the one before it; the load runs
/// without changing what is shown; its result is applied in one synchronous step, and only while it is still the newest
/// request and its scope still lives. A superseded request ends quietly, whatever its load returned or threw, so a load
/// that ignores cancellation is harmless too. A superseded token is canceled at once, but what the load registered on it
/// (a process kill, a message on the wire) runs on the pool, never inside the newer request. UI thread only; it holds no
/// lock and starts no thread.
/// </summary>
internal sealed class LatestRequest
{
    private sealed class Request(CancellationTokenSource source)
    {
        public CancellationTokenSource Source { get; } = source;
        // The callbacks of a superseded token, which must end before the source is disposed.
        public Task Canceling { get; set; } = Task.CompletedTask;
    }

    private Request? newest;

    /// <summary>Checks only: told on the UI thread when a request ends, with its token and whether it applied its result.</summary>
    internal static Action<CancellationToken, bool>? Ended { get; set; }

    /// <summary>Whether the newest request has not ended yet.</summary>
    public bool Pending => newest is not null;

    /// <summary>
    /// True when the result was applied. <paramref name="load"/> gets a token that cancels when a newer request starts, on
    /// <see cref="Cancel"/> and with <paramref name="scope"/>; pass it only to work that is safe to cancel. A failure of a
    /// request that is still current reaches the caller.
    /// </summary>
    public async Task<bool> RunAsync<T>(Func<CancellationToken, Task<T>> load, Action<T> apply, CancellationToken scope)
    {
        Cancel();
        var request = new Request(CancellationTokenSource.CreateLinkedTokenSource(scope));
        newest = request;
        var applied = false;
        try
        {
            T loaded;
            try { loaded = await load(request.Source.Token); }
            catch (Exception) when (Superseded()) { return false; }
            if (Superseded()) return false;
            Dispatcher.UIThread.VerifyAccess();
            apply(loaded);
            return applied = true;
        }
        finally
        {
            if (newest == request) newest = null;
            Ended?.Invoke(request.Source.Token, applied);
            await request.Canceling;
            request.Source.Dispose();
        }

        bool Superseded() => newest != request || request.Source.IsCancellationRequested;
    }

    /// <summary>Cancels the newest request, so that nothing of it is applied.</summary>
    public void Cancel()
    {
        Dispatcher.UIThread.VerifyAccess();
        var superseded = newest;
        newest = null;
        if (superseded is not null) superseded.Canceling = superseded.Source.CancelAsync();
    }
}