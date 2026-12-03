using System.Diagnostics;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

/// <summary>
/// Re-pointing Changes from a target with no changes to one with thousands: a probe thread posts to the dispatcher
/// every few milliseconds and the longest wait must stay under the budget while the list fills; a second pick made
/// before the first lands wins.
/// </summary>
internal static class ChangesBranchSwitchChecks
{
    private const int Files = 4000;

    internal static void Run(string root)
    {
        var budget = double.TryParse(Environment.GetEnvironmentVariable("TEREDITOR_BRANCH_SWITCH_STALL_BUDGET_MS"), out var value) ? value : 250;
        using var git = new IsolatedGit(Path.Combine(root, "changes-branch-switch-git"));
        DiffBaseGate? gate = null;
        using var app = OpenFixtureProject(Path.Combine(root, "changes-branch-switch"), service => gate = new(service));
        Git(app.Root, "checkout", "-b", "wide");
        var bulk = Directory.CreateDirectory(Path.Combine(app.Root, "bulk")).FullName;
        for (var folder = 0; folder < 40; folder++) Directory.CreateDirectory(Path.Combine(bulk, $"d{folder}"));
        for (var file = 0; file < Files; file++) File.WriteAllText(Path.Combine(bulk, $"d{file % 40}", $"f{file}.txt"), $"line {file}\n");
        Git(app.Root, "add", "-A");
        Git(app.Root, "commit", "-m", "wide");
        Git(app.Root, "branch", "near");
        LocationBarChecks.Switch(app, app.Root);
        app.ShowTool("changes");
        Until(() => Picker(app) is not null);
        Pick(app, "near");
        Until(() => Rows(app) == 0 && Label(app) == "vs near");
        Settle(1000);
        ToolbarWraps(app);

        var stalls = new List<double>();
        using var stop = new CancellationTokenSource();
        var probe = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var clock = Stopwatch.StartNew();
                var job = Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
                while (!job.GetTask().IsCompleted && !stop.IsCancellationRequested) Thread.Sleep(1);
                lock (stalls) stalls.Add(clock.Elapsed.TotalMilliseconds);
                Thread.Sleep(4);
            }
        })
        { IsBackground = true };
        probe.Start();
        var started = Stopwatch.StartNew();
        Pick(app, "main");
        var returned = started.Elapsed.TotalMilliseconds;
        Until(() => Rows(app) == Files);
        Settle(500);
        stop.Cancel();
        probe.Join();
        double[] samples;
        lock (stalls) samples = [.. stalls.Order()];
        var max = samples[^1];
        Console.WriteLine($"TEREDITOR_BRANCH_SWITCH_STALL_MS max={max:F1} pick={returned:F1} budget={budget:F0} samples={samples.Length} total={started.Elapsed.TotalMilliseconds:F0}");
        Require(returned < budget, $"Picking a comparison target must return at once (took {returned:F1} ms).");
        Require(max < budget, $"Listing {Files} changes after a target switch must not stall the dispatcher beyond {budget:F0} ms (max {max:F1}).");

        // A second pick made before the first lands supersedes it: the list ends on the second target's changes.
        Pick(app, "near");
        Pick(app, "main");
        Pick(app, "near");
        Until(() => Rows(app) == 0 && Label(app) == "vs near", $"the last pick to win: {Describe(app)}");
        Settle(1500);
        Require(Rows(app) == 0 && Label(app) == "vs near", $"A superseded target's changes must not land: {Describe(app)}.");
        LateSupersededWrite(app, gate!);
        EchoOfSupersededPick(app, gate!);
        Console.WriteLine($"PASS a Changes target switch to {Files} files keeps the dispatcher under {budget:F0} ms (max {max:F1}) and the last pick wins");
    }

    // The host applies the window's writes in the order they reach it. A pick that a newer one superseded must not reach it
    // after that one: the write to main is held at the host until every write to near has landed, or until the window shows
    // it keeps the last pick back while main is unanswered (then main is applied first and near after it).
    private static void LateSupersededWrite(E2eWorkspace app, DiffBaseGate gate)
    {
        gate.Hold(target => target == "main");
        Pick(app, "near");
        Pick(app, "main");
        Pick(app, "near");
        Until(() => gate.Applied("near") == 2 || gate.Holding("main") && app.Window.ReviewTargetQueued,
            $"both picks of near to reach the host, or the last to wait for main: {Describe(app)}");
        gate.Open();
        // The window's last write must have passed the gate too: until then the host may still show main.
        Until(() => gate.Applied("near") == 2 && !app.Window.ReviewTargetQueued && gate.Idle && app.Workbench.State.Current.Revision == app.State!.Current.Revision,
            $"the host's writes to settle: {Describe(app)}");
        Require(HostTarget(app) == "near" && app.Window.ReviewTarget == "near",
            $"The host and the window must end on the last pick, near: {Describe(app)}.");
        Until(() => Rows(app) == 0 && Label(app) == "vs near", $"the list to show near: {Describe(app)}");
        Console.WriteLine("PASS a superseded pick held at the host does not land after the last one");
    }

    // The window's own earlier pick reaches the host after it picked again: its broadcast is an echo, not another client's choice.
    private static void EchoOfSupersededPick(E2eWorkspace app, DiffBaseGate gate)
    {
        gate.Hold(_ => true);
        Pick(app, "main");
        Until(() => gate.Holding("main"), $"the pick of main to reach the host: {Describe(app)}");
        Pick(app, "near");
        var echo = gate.Release("main");
        Until(() => app.Workbench.State.Current.Revision >= echo, $"the window to see the host apply main: {Describe(app)}");
        Require(app.Window.ReviewTarget == "near", $"The echo of a superseded pick must not re-point the window: {Describe(app)}.");
        Until(() => gate.Holding("near"), $"the pick of near to reach the host: {Describe(app)}");
        gate.Open();
        Until(() => gate.Idle && app.Workbench.State.Current.Revision == app.State!.Current.Revision, $"the host's writes to settle: {Describe(app)}");
        Require(HostTarget(app) == "near" && app.Window.ReviewTarget == "near", $"The host and the window must end on near: {Describe(app)}.");
        Until(() => Rows(app) == 0 && Label(app) == "vs near", $"the list to show near: {Describe(app)}");
        Console.WriteLine("PASS the host's echo of a superseded pick does not re-point Changes");
    }

    private static string HostTarget(E2eWorkspace app) => app.State!.Current.DiffBase(app.Root);

    private static string Describe(E2eWorkspace app) =>
        $"{Rows(app)} rows under \"{Label(app)}\", window target {app.Window.ReviewTarget}, host target {HostTarget(app)} (revision {app.State!.Current.Revision}, window saw {app.Workbench.State.Current.Revision})";

    /// <summary>
    /// The window's state service with a gate on review-target writes: a held write waits before reaching the host until the check
    /// releases it, so the order the host applies writes in is the check's, not the thread pool's.
    /// </summary>
    internal sealed class DiffBaseGate(IHostStateService inner) : IHostStateService
    {
        private readonly Lock gate = new();
        private readonly List<(string Target, TaskCompletionSource Release)> held = [];
        private readonly Dictionary<string, int> applied = [];
        private readonly Dictionary<string, long> revisions = [];
        private Func<string, bool> holds = _ => false;
        private int running;

        /// <summary>Holds the writes to targets <paramref name="which"/> accepts from now on and counts applied writes afresh.</summary>
        internal void Hold(Func<string, bool> which) { lock (gate) { holds = which; applied.Clear(); } }

        /// <summary>Stops holding and lets every held write through.</summary>
        internal void Open()
        {
            List<TaskCompletionSource> released;
            lock (gate) { holds = _ => false; released = [.. held.Select(write => write.Release)]; held.Clear(); }
            foreach (var release in released) release.TrySetResult();
        }

        internal bool Holding(string target) { lock (gate) return held.Any(write => write.Target == target); }
        internal int Applied(string target) { lock (gate) return applied.GetValueOrDefault(target); }
        internal bool Idle { get { lock (gate) return running == 0 && held.Count == 0; } }

        /// <summary>Lets the first held write to <paramref name="target"/> through and waits, pumping, for the host's revision that applied it.</summary>
        internal long Release(string target)
        {
            TaskCompletionSource release;
            lock (gate)
            {
                var index = held.FindIndex(write => write.Target == target);
                release = held[index].Release;
                held.RemoveAt(index);
                revisions.Remove(target);
            }
            release.TrySetResult();
            Until(() => { lock (gate) return revisions.ContainsKey(target); }, $"the host to apply {target}");
            lock (gate) return revisions[target];
        }

        public async ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default)
        {
            var target = changes.Count == 1 && changes[0].Kind == "workspace-diff-base" ? changes[0].Value : null;
            if (target is null) return await inner.ChangeAsync(changes, cancellationToken);
            TaskCompletionSource? release = null;
            lock (gate)
            {
                running++;
                if (holds(target)) held.Add((target, release = new(TaskCreationOptions.RunContinuationsAsynchronously)));
            }
            try
            {
                if (release is not null) await release.Task.WaitAsync(cancellationToken);
                var state = await inner.ChangeAsync(changes, cancellationToken);
                lock (gate) { applied[target] = applied.GetValueOrDefault(target) + 1; revisions[target] = state.Revision; }
                return state;
            }
            finally { lock (gate) running--; }
        }

        public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => inner.GetHandshakeAsync(cancellationToken);
        public ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default) => inner.GetStateAsync(cancellationToken);
        public IAsyncEnumerable<HostState> WatchAsync(CancellationToken cancellationToken = default) => inner.WatchAsync(cancellationToken);
        public IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default) => inner.WatchLifecycleAsync(cancellationToken);
    }

    // A narrow pane moves the comparison target to its own row instead of clipping it; a wide one keeps one row.
    private static void ToolbarWraps(E2eWorkspace app)
    {
        var toolbar = app.Window.GetLogicalDescendants().OfType<ChangesToolbarLayout>().Single();
        var compare = Picker(app)!;
        var scope = toolbar.Children[0];
        var natural = toolbar.Children.Sum(child => child.DesiredSize.Width) + 4 * (toolbar.Children.Count - 1);
        foreach (var width in new[] { Math.Min(300, natural - 1), 700 })
        {
            toolbar.Width = width;
            app.Window.UpdateLayout();
            var wrapped = width < natural;
            Require(toolbar.Wrapped == wrapped && toolbar.Bounds.Height == (wrapped ? 64 : 32) && (compare.Bounds.Top >= scope.Bounds.Bottom) == wrapped,
                $"The Changes toolbar at {width} px must use {(wrapped ? "two rows" : "one row")}: height {toolbar.Bounds.Height}, scope {scope.Bounds}, compare {compare.Bounds}.");
            Require(compare.Bounds.Width >= compare.DesiredSize.Width - 0.5,
                $"The comparison target must not be clipped at {width} px: {compare.Bounds.Width} of {compare.DesiredSize.Width}.");
        }
        toolbar.Width = double.NaN;
        app.Window.UpdateLayout();
        Console.WriteLine($"PASS the Changes toolbar wraps the comparison target to a second row below {natural:F0} px and keeps one row at 700 px");
    }

    private static Button? Picker(E2eWorkspace app) =>
        app.Window.GetLogicalDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "ChangesBranch");

    private static string Label(E2eWorkspace app) => string.Join(" ", Picker(app)!.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));

    // The list realizes only the rows near its viewport; its items are every listed change.
    private static int Rows(E2eWorkspace app) => app.Window.GetLogicalDescendants().OfType<ItemsControl>().SingleOrDefault(list => list.Name == "ChangesRows")?
        .Items.Count(item => item is not string) ?? -1;

    private static void Pick(E2eWorkspace app, string branch)
    {
        Until(() => Items(Picker(app)!.ContextMenu!.Items).Any(item => Equals(item.Tag, branch)));
        Items(Picker(app)!.ContextMenu!.Items).First(item => Equals(item.Tag, branch)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static IEnumerable<MenuItem> Items(IEnumerable<object?> items) => items.OfType<MenuItem>().SelectMany(item => new[] { item }.Concat(Items(item.Items)));
}