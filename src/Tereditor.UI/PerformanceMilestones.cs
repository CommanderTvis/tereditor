using System.Diagnostics;
using System.Text.Json.Nodes;

using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace Tereditor.UI;

/// <summary>
/// Startup marks for the performance toolkit, on only with <c>TEREDITOR_PERFORMANCE=1</c>. A mark is only timestamped; printing it
/// would add to the startup being measured, so the first workspace marker flushes them. Moving a mark changes what the toolkit
/// compares: give its measurement contract (<c>Data.Contract</c> in performance) a new version then.
/// </summary>
internal static class StartupPhases
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("TEREDITOR_PERFORMANCE") == "1";
    private static readonly (string Name, long Timestamp)[] Pending = Enabled ? new (string, long)[32] : [];
    private static int count;
    private static int flushed;

    internal static void Instrument(Avalonia.AppBuilder builder)
    {
        if (!Enabled) return;
        if (builder.WindowingSubsystemInitializer is { } windowing)
            builder.UseWindowingSubsystem(Observe(windowing, "windowing-init"), builder.WindowingSubsystemName ?? "");
        if (builder.RenderingSubsystemInitializer is { } rendering)
            builder.UseRenderingSubsystem(Observe(rendering, "skia-init"), builder.RenderingSubsystemName ?? "");
        if (builder.RuntimePlatformServicesInitializer is { } runtime)
            builder.UseRuntimePlatformSubsystem(Observe(runtime, "platform-services-init"), builder.RuntimePlatformServicesName ?? "");
        if (builder.TextShapingSubsystemInitializer is { } shaping)
            builder.UseTextShapingSubsystem(Observe(shaping, "text-shaping-init"), builder.TextShapingSubsystemName ?? "");
    }

    private static Action Observe(Action initialize, string phase) => () =>
    {
        Mark(phase + "-start");
        initialize();
        Mark(phase + "-end");
    };

    internal static void Mark(string name)
    {
        if (!Enabled) return;
        var timestamp = Stopwatch.GetTimestamp();
        lock (Pending)
        {
            for (var index = 0; index < count; index++) if (Pending[index].Name == name) return;
            if (count == Pending.Length) throw new InvalidOperationException("Startup phase buffer is full.");
            Pending[count++] = (name, timestamp);
        }
    }

    internal static void Flush()
    {
        if (!Enabled) return;
        lock (Pending)
        {
            while (flushed < count)
            {
                var (name, timestamp) = Pending[flushed++];
                Console.WriteLine("TEREDITOR_PERF " + new JsonObject { ["milestone"] = name, ["timestamp"] = timestamp, ["frequency"] = Stopwatch.Frequency, ["status"] = "ok" }.ToJsonString());
            }
        }
    }
}

public sealed partial class WorkbenchWindow
{
    private readonly StartupMilestones? startupMilestones = StartupMilestones.Create();

    // first-content-rendered means the render thread finished the composition batch. It does not prove the frame reached the screen.
    private async Task RecordFirstContentAsync(long request)
    {
        if (startupMilestones?.Matches(request) != true) return;
        try
        {
            var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
            if (compositor is null)
            {
                startupMilestones.Emit("first-content-rendered", "unavailable", "No composition visual.");
                return;
            }
            var batch = compositor.RequestCompositionBatchCommitAsync();
            await batch.Rendered.WaitAsync(lifetime.Token).ConfigureAwait(false);
            var timestamp = Stopwatch.GetTimestamp();
            Dispatcher.UIThread.Post(() =>
            {
                if (request == projectRequest && !lifetime.IsCancellationRequested)
                    startupMilestones.Emit("first-content-rendered", timestamp: timestamp);
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (request == projectRequest && !lifetime.IsCancellationRequested)
                    startupMilestones.Emit("first-content-rendered", "error", error.Message);
            });
        }
    }

    // Observes startup and is never awaited by it. workspace-ready means the first file list and Git refresh both ended, and reports
    // an error if either failed; statistics that load in the background are not part of it.
    private sealed class StartupMilestones
    {
        private long? initialRequest;
        private bool files;
        private bool git;
        private bool failed;
        private readonly HashSet<string> emitted = [];

        internal static StartupMilestones? Create() => Environment.GetEnvironmentVariable("TEREDITOR_PERFORMANCE") == "1" ? new() : null;
        internal void Begin(long request) => initialRequest ??= request;
        internal bool Matches(long request) => initialRequest == request;

        internal void Complete(long request, string stage, string? error = null)
        {
            if (!Matches(request)) return;
            if (stage == "files" ? files : git) return;
            if (stage == "files") files = true;
            else git = true;
            failed |= error is not null;
            Emit(stage + "-ready", error is null ? "ok" : "error", error);
            if (files && git) Emit("workspace-ready", failed ? "error" : "ok");
        }

        internal void Emit(string milestone, string status = "ok", string? detail = null, long? timestamp = null)
        {
            if (!emitted.Add(milestone)) return;
            var at = timestamp ?? Stopwatch.GetTimestamp();
            StartupPhases.Flush();
            Console.WriteLine("TEREDITOR_PERF " + new JsonObject
            {
                ["milestone"] = milestone,
                ["timestamp"] = at,
                ["frequency"] = Stopwatch.Frequency,
                ["status"] = status,
                ["detail"] = detail
            }.ToJsonString());
        }
    }
}
/// <summary>
/// With <c>TEREDITOR_PERFORMANCE=1</c>, one line per workspace switch naming each step from the request to its layout pass, in
/// milliseconds since the request: the steps awaited before the workspace mounts are its critical path. Checks observe the
/// steps as they happen through <see cref="Observer"/>.
/// </summary>
internal sealed class SwitchTimeline
{
    internal static Action<string>? Observer { get; set; }
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly List<string> steps = [];

    internal static SwitchTimeline? Begin() => StartupPhases.Enabled || Observer is not null ? new() : null;

    internal void Mark(string step)
    {
        if (StartupPhases.Enabled) steps.Add($"{step}={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}");
        Observer?.Invoke(step);
    }

    internal void Flush(string target)
    {
        if (StartupPhases.Enabled) Console.WriteLine($"TEREDITOR_SWITCH {string.Join(' ', steps)} target={target}");
    }
}