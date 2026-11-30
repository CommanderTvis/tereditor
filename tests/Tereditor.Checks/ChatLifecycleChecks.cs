using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

/// <summary>
/// <c>--case chat-lifecycle</c>: the session lifecycle every chat plugin shares (<see cref="ChatLifecycle"/>, <see cref="ChatTurns"/>),
/// driven directly. Each order is forced through tasks the check completes itself; a bound only turns a hang into a failure.
/// </summary>
internal static class ChatLifecycleChecks
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    internal static void Run()
    {
        // The cases block this thread, so no context may be left on it that nobody pumps.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            ReleaseBeforeNextStart().GetAwaiter().GetResult();
            HoldOnOverRun().GetAwaiter().GetResult();
            RestartAfterEnd().GetAwaiter().GetResult();
            OutboxOrder().GetAwaiter().GetResult();
            DisposalAwaitsTasks().GetAwaiter().GetResult();
            DisposalAwaitsStart().GetAwaiter().GetResult();
            DisposedStartsNothing().GetAwaiter().GetResult();
            TurnsRunInOrder().GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        Console.WriteLine("PASS chat lifecycle");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ChatLifecycle New(List<string> failures) => new(message => { lock (failures) failures.Add(message); });

    // A restart's start runs only once what the start before it held is released, last taken first.
    private static async Task ReleaseBeforeNextStart()
    {
        var failures = new List<string>();
        await using var life = New(failures);
        var order = new List<string>();
        var releasing = Signal();
        var finishRelease = Signal();
        var first = life.Begin();
        await life.Start(first, async () =>
        {
            Require(await life.Hold(first, () => { lock (order) order.Add("connection"); return default; }), "A running start keeps what it holds.");
            Require(await life.Hold(first, async () =>
            {
                lock (order) order.Add("client");
                releasing.SetResult();
                await finishRelease.Task;
            }), "A running start keeps a second resource.");
        }).WaitAsync(Bound);
        var second = life.Begin();
        Require(first.Over && !second.Over, "Beginning again ends the earlier start at once.");
        var started = life.Start(second, () =>
        {
            lock (order) order.Add("second start");
            return Task.CompletedTask;
        });
        await releasing.Task.WaitAsync(Bound);
        lock (order) Require(!order.Contains("second start"), "The next start waits while the earlier one's release is under way.");
        finishRelease.SetResult();
        await started.WaitAsync(Bound);
        lock (order) Require(order.SequenceEqual(["client", "connection", "second start"]), "Release runs last taken first, then the next start: " + string.Join(", ", order));
        Require(failures.Count == 0, string.Join("; ", failures));
    }

    // What a start that is over makes is released at once, and the start is told to give up.
    private static async Task HoldOnOverRun()
    {
        await using var life = New([]);
        var run = life.Begin();
        _ = life.End();
        var released = 0;
        Require(!await life.Hold(run, () => { released++; return default; }).WaitAsync(Bound), "A start that is over keeps nothing.");
        Require(released == 1, "What it made is released once, at once.");
        var ran = false;
        await life.Start(run, () => { ran = true; return Task.CompletedTask; }).WaitAsync(Bound);
        Require(!ran, "A start that is already over does not run.");
    }

    // A restart decided before a close does not bring the closed chat back.
    private static async Task RestartAfterEnd()
    {
        await using var life = New([]);
        life.Begin();
        var seen = life.Closings;
        Require(life.Restart(seen) is { Over: false }, "A restart with nothing in between replaces the start.");
        seen = life.Closings;
        await life.End().WaitAsync(Bound);
        Require(life.Restart(seen) is null, "A restart decided before a close starts nothing.");
        Require(life.Restart(life.Closings) is { Over: false }, "A restart decided after the close starts.");
    }

    // Effects posted from many threads leave one at a time, each thread's in the order it posted them.
    private static async Task OutboxOrder()
    {
        await using var life = New([]);
        var seen = new List<(int Thread, int Index)>();
        var inside = 0;
        var overlapped = false;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(thread => Task.Run(() =>
        {
            for (var index = 0; index < 500; index++)
            {
                var item = (thread, index);
                life.Post(() =>
                {
                    if (Interlocked.Increment(ref inside) > 1) overlapped = true;
                    seen.Add(item);
                    Interlocked.Decrement(ref inside);
                });
            }
        }))).WaitAsync(Bound);
        await life.Flushed().WaitAsync(Bound);
        Require(!overlapped, "Effects never run at the same time.");
        Require(seen.Count == 2000, $"Every posted effect ran before Flushed completed ({seen.Count} of 2000).");
        foreach (var thread in seen.GroupBy(item => item.Thread))
            Require(thread.Select(item => item.Index).SequenceEqual(Enumerable.Range(0, 500)), $"Thread {thread.Key}'s effects left in order.");
    }

    // Disposal cancels the session's tasks and returns only after the last of them ended, however long it takes to end.
    private static async Task DisposalAwaitsTasks()
    {
        var life = New([]);
        var waiting = Signal();
        life.Awaiting = _ => waiting.TrySetResult();
        var canceled = Signal();
        var finish = Signal();
        var ended = false;
        _ = life.Run(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { canceled.SetResult(); }
            // This task ignores the cancellation for a while: disposal must still wait for it.
            await finish.Task;
            ended = true;
        });
        var disposing = life.DisposeAsync().AsTask();
        await canceled.Task.WaitAsync(Bound);
        await waiting.Task.WaitAsync(Bound);
        Require(!disposing.IsCompleted, "Disposal does not return while a task it canceled still runs.");
        finish.SetResult();
        await disposing.WaitAsync(Bound);
        Require(ended, "Disposal returned after the task ended.");
    }

    // A start still under way when the session is disposed is awaited, and what it makes afterwards is released.
    private static async Task DisposalAwaitsStart()
    {
        var life = New([]);
        var waiting = Signal();
        life.Awaiting = _ => waiting.TrySetResult();
        var run = life.Begin();
        var inside = Signal();
        var arrive = Signal();
        var kept = true;
        var released = false;
        var starting = life.Start(run, async () =>
        {
            inside.SetResult();
            // The agent arrives late and ignores the cancellation, as a slow process start does.
            await arrive.Task;
            kept = await life.Hold(run, () => { released = true; return default; });
        });
        await inside.Task.WaitAsync(Bound);
        var disposing = life.DisposeAsync().AsTask();
        // Disposal waits for the running tasks, of which the suspended start is one: only the start's end can complete it.
        await waiting.Task.WaitAsync(Bound);
        Require(run.Over, "Disposal ended the running start before it waited for it.");
        Require(!disposing.IsCompleted, "Disposal does not return while a start is under way.");
        arrive.SetResult();
        await disposing.WaitAsync(Bound);
        Require(starting.IsCompleted, "The start ended before disposal returned.");
        Require(!kept && released, "What the late start made was released, and the start was told to give up.");
    }

    // A disposed session starts nothing and runs nothing.
    private static async Task DisposedStartsNothing()
    {
        var life = New([]);
        await life.DisposeAsync().AsTask().WaitAsync(Bound);
        var run = life.Begin();
        Require(run.Over, "A start on a disposed session is over from the beginning.");
        Require(life.Restart(life.Closings) is null, "A disposed session does not restart.");
        var ran = false;
        await life.Run(_ => { ran = true; return Task.CompletedTask; }).WaitAsync(Bound);
        await life.Start(run, () => { ran = true; return Task.CompletedTask; }).WaitAsync(Bound);
        Require(!ran, "Nothing runs on a disposed session.");
        var released = false;
        Require(!await life.Hold(run, () => { released = true; return default; }).WaitAsync(Bound) && released, "What a disposed session is given is released.");
        await life.End().WaitAsync(Bound);
        await life.Flushed().WaitAsync(Bound);
    }

    // Opens and closes of one chat run one at a time, in arrival order; another chat does not wait for them.
    private static async Task TurnsRunInOrder()
    {
        var turns = new ChatTurns();
        var order = new List<string>();
        var openInside = Signal();
        var finishOpen = Signal();
        var open = turns.Run(("w", "a"), async () =>
        {
            openInside.SetResult();
            await finishOpen.Task;
            lock (order) order.Add("open");
            return 1;
        });
        await openInside.Task.WaitAsync(Bound);
        var close = turns.Run(("w", "a"), () =>
        {
            lock (order) order.Add("close");
            return Task.FromResult(2);
        });
        var other = await turns.Run(("w", "b"), () => Task.FromResult(3)).WaitAsync(Bound);
        Require(other == 3 && !close.IsCompleted, "Another chat's turn runs while this chat's close waits for its open.");
        finishOpen.SetResult();
        Require(await open.WaitAsync(Bound) == 1 && await close.WaitAsync(Bound) == 2, "Both turns answered.");
        lock (order) Require(order.SequenceEqual(["open", "close"]), "The close ran after the open: " + string.Join(", ", order));
        // A failed turn does not block the next one.
        var failed = turns.Run<int>(("w", "a"), () => Task.FromException<int>(new InvalidOperationException("refused")));
        Require(await Task.WhenAny(failed, Task.Delay(Bound)) == failed && failed.IsFaulted, "A failing turn fails its caller.");
        Require(await turns.Run(("w", "a"), () => Task.FromResult(4)).WaitAsync(Bound) == 4, "The turn after a failed one runs.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}