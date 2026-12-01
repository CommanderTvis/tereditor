namespace Tereditor.Checks;

/// <summary>
/// The one way a check waits for a host state write it started: the write runs on the thread pool, where it captures no
/// synchronization context, and the wait is bounded. Awaiting the store's change on the UI thread and blocking there
/// instead hangs for good whenever another change holds the store's gate, as the window's own project record does right
/// after a workspace mounts: the change resumes on the dispatcher that the blocked caller is holding
/// (<see cref="StateWaitChecks"/>).
/// </summary>
internal static class StateWrites
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    internal static T Wait<T>(Func<ValueTask<T>> write) => Wait(() => write().AsTask());

    internal static T Wait<T>(Func<Task<T>> write)
    {
        var running = Task.Run(write);
        if (!((IAsyncResult)running).AsyncWaitHandle.WaitOne(Limit))
            throw new TimeoutException($"A host state write did not finish within {Limit.TotalSeconds:0} seconds.");
        // Rethrows the write's own exception, not an AggregateException, so a check can expect a refusal.
        return running.GetAwaiter().GetResult();
    }
}