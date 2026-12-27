using System.Threading.Channels;

namespace Tereditor.Plugins.Chat;

/// <summary>
/// One start of a chat session's agent. It is over once the chat closed or started again; whatever it still makes after that is
/// released at once.
/// </summary>
internal sealed class ChatRun
{
    private readonly CancellationTokenSource over = new();

    /// <summary>What this start holds. Only the lifecycle's writer reads or changes it.</summary>
    internal List<Func<ValueTask>> Held { get; } = [];

    /// <summary>Canceled when this start is over.</summary>
    public CancellationToken Token => over.Token;

    public bool Over => over.IsCancellationRequested;

    internal void Cancel() => over.Cancel();
}

/// <summary>
/// The lifetime every chat session shares: its starts, the processes and connections they hold, every task it starts and the order
/// of what it sends out. One writer, an async loop and never a thread, decides in turn which resource is kept and when it is released,
/// so an old agent is gone before the next start runs and nothing a closed chat makes survives. Effects (pushes and status
/// reports) leave through a second loop in the order they were posted, so a session posts them under its own lock and no outside
/// code runs under it. <see cref="DisposeAsync"/> cancels and awaits everything.
/// </summary>
internal sealed class ChatLifecycle : IAsyncDisposable
{
    private readonly Action<string> log;
    private readonly CancellationTokenSource lifetime = new();
    // A leaf lock: nothing but these fields is touched while it is held.
    private readonly Lock state = new();
    private readonly HashSet<Task> tasks = [];
    private readonly SerialLoop writer;
    private readonly SerialLoop outbox;
    private ChatRun? current;
    private int closings;
    private Task? disposal;

    public ChatLifecycle(Action<string> log)
    {
        this.log = log;
        writer = new SerialLoop(log);
        outbox = new SerialLoop(log);
    }

    /// <summary>Canceled when the session is disposed.</summary>
    public CancellationToken Lifetime => lifetime.Token;

    /// <summary>For checks: called with how many tasks disposal waits for, each time it starts waiting for some.</summary>
    internal Action<int>? Awaiting { get; set; }

    /// <summary>How often the chat was ended. An operation that may restart the agent reads it first and passes it to <see cref="Restart"/>.</summary>
    public int Closings
    {
        get { lock (state) return closings; }
    }

    /// <summary>A new start. The one before it is over at once. On a disposed session the new start is over from the beginning.</summary>
    public ChatRun Begin() => Replace(null)!;

    /// <summary>A new start in place of the running one, or null when the chat was ended since <paramref name="closingsSeen"/> was read.</summary>
    public ChatRun? Restart(int closingsSeen) => Replace(closingsSeen);

    private ChatRun? Replace(int? closingsSeen)
    {
        var next = new ChatRun();
        ChatRun? previous;
        lock (state)
        {
            if (closingsSeen is { } seen && (seen != closings || disposal is not null)) return null;
            previous = current;
            if (disposal is not null) next.Cancel();
            else current = next;
            if (previous is not null) writer.Post(() => Release(previous));
        }
        previous?.Cancel();
        return next;
    }

    /// <summary>
    /// Runs a start away from the caller, after everything earlier starts held is released. The task ends when the start does; a
    /// start that is already over does not run.
    /// </summary>
    public Task Start(ChatRun run, Func<Task> start)
    {
        var launched = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = writer.Post(() =>
        {
            launched.SetResult(run.Over ? Task.CompletedTask : Run(_ => start()));
            return default;
        });
        return posted ? launched.Task.Unwrap() : Task.CompletedTask;
    }

    /// <summary>
    /// Gives a process or connection to the start that made it, to be released when that start is over. False when it already is:
    /// the resource has then been released, and the start must give up.
    /// </summary>
    public Task<bool> Hold(ChatRun run, Func<ValueTask> release)
    {
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask Decide()
        {
            if (!run.Over)
            {
                run.Held.Add(release);
                held.SetResult(true);
                return;
            }
            await Attempt(release);
            held.SetResult(false);
        }
        // The writer stops only after every start has ended, so a refusal means nobody else can release this.
        if (!writer.Post(Decide)) _ = Decide().AsTask();
        return held.Task;
    }

    /// <summary>
    /// Ends the chat's running start: it is over when this method returns, and the task completes once what it held is released. A
    /// start that is still under way is not awaited here; disposal awaits it.
    /// </summary>
    public Task End()
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatRun? previous;
        bool posted;
        lock (state)
        {
            closings++;
            previous = current;
            current = null;
            posted = writer.Post(async () =>
            {
                if (previous is not null) await Release(previous);
                released.SetResult();
            });
        }
        previous?.Cancel();
        return posted ? released.Task : Task.CompletedTask;
    }

    /// <summary>Starts a task the session owns; disposal awaits it. A disposed session starts nothing.</summary>
    public Task Run(Func<CancellationToken, Task> work)
    {
        lock (state)
        {
            if (disposal is not null) return Task.CompletedTask;
            var task = Task.Run(async () =>
            {
                try { await work(lifetime.Token); }
                catch (OperationCanceledException) { }
                catch (Exception error) when (error is not OutOfMemoryException) { log("a chat task failed: " + error.Message); }
            });
            Track(task);
            return task;
        }
    }

    /// <summary>Makes disposal await a task somebody else started on the session's behalf, who also observes its failure.</summary>
    public void Track(Task task)
    {
        lock (state)
        {
            tasks.Add(task);
            _ = task.ContinueWith(done => { lock (state) tasks.Remove(done); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Queues an effect; effects run one at a time, in the order they were posted. A disposed session drops it.</summary>
    public void Post(Action effect) => outbox.Post(() =>
    {
        effect();
        return default;
    });

    /// <summary>Completes once every effect posted before this call has run. A snapshot is answered after it, so no older push can follow the snapshot.</summary>
    public Task Flushed()
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return outbox.Post(() =>
        {
            flushed.SetResult();
            return default;
        }) ? flushed.Task : outbox.Stopped;
    }

    /// <summary>Ends the chat, cancels the session and returns once every start, task and release has finished and every effect has run. A start that ignores its token delays it until that start ends.</summary>
    public ValueTask DisposeAsync()
    {
        lock (state) return new(disposal ??= Task.Run(DisposeCore));
    }

    private async Task DisposeCore()
    {
        await End();
        await lifetime.CancelAsync();
        while (true)
        {
            Task[] running;
            lock (state) running = [.. tasks.Where(task => !task.IsCompleted)];
            if (running.Length == 0) break;
            Awaiting?.Invoke(running.Length);
            // Whoever started a task observes its failure; here only its end matters.
            await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        await writer.Complete();
        await outbox.Complete();
    }

    private async ValueTask Release(ChatRun run)
    {
        run.Cancel();
        // The last thing taken is released first: a client before the connection it speaks over.
        for (var at = run.Held.Count - 1; at >= 0; at--) await Attempt(run.Held[at]);
        run.Held.Clear();
    }

    private async ValueTask Attempt(Func<ValueTask> release)
    {
        try { await release(); }
        catch (Exception error) when (error is not OutOfMemoryException) { log("a chat could not release its agent: " + error.Message); }
    }

    // Steps run one at a time, in the order they were posted.
    private sealed class SerialLoop
    {
        private readonly Channel<Func<ValueTask>> steps = Channel.CreateUnbounded<Func<ValueTask>>(new UnboundedChannelOptions { SingleReader = true });

        public SerialLoop(Action<string> log) => Stopped = Task.Run(async () =>
        {
            await foreach (var step in steps.Reader.ReadAllAsync())
                try { await step(); }
                catch (Exception error) when (error is not OutOfMemoryException) { log("a chat step failed: " + error.Message); }
        });

        /// <summary>Completes when the loop was told to stop and has run every step.</summary>
        public Task Stopped { get; }

        public bool Post(Func<ValueTask> step) => steps.Writer.TryWrite(step);

        public Task Complete()
        {
            steps.Writer.TryComplete();
            return Stopped;
        }
    }
}

/// <summary>A host's opens and closes of one chat run one at a time, in the order they arrived, so two quick opens start one agent.</summary>
internal sealed class ChatTurns
{
    private readonly Dictionary<(string WorkspaceId, string ChatId), Task> last = [];

    public async Task<T> Run<T>((string WorkspaceId, string ChatId) chat, Func<Task<T>> turn)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (last)
        {
            previous = last.GetValueOrDefault(chat) ?? Task.CompletedTask;
            last[chat] = done.Task;
        }
        try
        {
            await previous;
            return await turn();
        }
        finally
        {
            lock (last)
                if (last.GetValueOrDefault(chat) == done.Task) last.Remove(chat);
            done.SetResult();
        }
    }
}