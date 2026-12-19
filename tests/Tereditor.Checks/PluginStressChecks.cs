using System.Diagnostics;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

/// <summary>
/// <c>--plugin-stress</c>: a headless workbench on a throwaway profile, as the app's own host composes it (shared frames,
/// Developer Mode on), runs the hello sample and the stress sample (samples/plugins/stress) side by side. The stress
/// panel's controls work through the plugin's process (text, dropdown, check box, slider, dragging, dropping, the
/// clipboard both ways, animation), and its timing and memory numbers are printed. Then each misbehave button: a lag,
/// a freeze, a hung host half, an endless loop, a throw, an exit, a memory blowup, a huge view, a flood and a slow
/// start. For each the app's UI thread keeps answering, the other plugin keeps working, the stress plugin either
/// recovers or fails with its reason on its card, and Restart brings it back. With TEREDITOR_STRESS_SHOTS set to a
/// folder, the window is saved there as a PNG after each step.
/// </summary>
internal static class PluginStressChecks
{
    private const string Stress = "stress", Hello = "hello";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static readonly string? Shots = Environment.GetEnvironmentVariable("TEREDITOR_STRESS_SHOTS") is { Length: > 0 } folder ? folder : null;
    private static int shot;

    private static void Install(string from, string folder)
    {
        var staged = Path.Combine(AppContext.BaseDirectory, "plugin-fixture", from);
        Require(File.Exists(Path.Combine(staged, PluginManifest.FileName)), "The checks' build must stage the sample at " + staged);
        foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(folder, Path.GetRelativePath(staged, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, overwrite: true);
        }
    }

    internal static void Run(string root)
    {
        if (PluginChannelChecks.Runner() is not { } runner)
        {
            Console.WriteLine("SKIP plugin stress: these checks run self-contained, and the framework-dependent runner needs a shared .NET runtime");
            return;
        }
        var workspace = Path.Combine(root, "stress-workspace");
        var profile = Path.Combine(root, "stress-profile");
        var dev = Path.Combine(root, "stress-plugins");
        Directory.CreateDirectory(workspace);
        Install(Stress, Path.Combine(dev, Stress));
        Install(Hello, Path.Combine(dev, Hello));
        if (Shots is not null) Directory.CreateDirectory(Shots);
        var seam = PluginIsolatedUIChecks.Seam(runner) with
        {
            RunnerEnvironment = new Dictionary<string, string>(PluginIsolatedUIChecks.Seam(runner).RunnerEnvironment) { [SurfaceProtocol.DiagnosticsVariable] = "1" },
            MethodTimeout = TimeSpan.FromSeconds(2),
            ActivateTimeout = TimeSpan.FromSeconds(4),
            MemoryLimit = 768L * 1024 * 1024,
            UnresponsiveLimit = TimeSpan.FromSeconds(4),
            WatchInterval = TimeSpan.FromMilliseconds(500),
        };
        using var app = new E2eWorkspace(workspace, profileRoot: profile, isolation: seam, sharedFrames: true);
        var window = app.Window;
        window.Height = 1100;
        var runtime = app.PluginRuntime!;
        var loader = app.Workbench.PluginLoader;
        Change(app, HostStateChange.PluginPaths([dev]));
        E2eWorkspace.Until(() => loader.Registry.Roster.Any(entry => entry.Id == Stress) && loader.Registry.Roster.Any(entry => entry.Id == Hello));
        Change(app, E2eWorkspace.DeveloperMode, HostStateChange.PluginEnabled(Stress, true), HostStateChange.PluginEnabled(Hello, true));
        E2eWorkspace.Until(() => loader.Registry.Active.Contains(Stress) && loader.Registry.Active.Contains(Hello));
        window.Layout.RestoreTool("plugin:" + Hello + ":hello");
        window.Layout.RestoreTool("plugin:" + Stress + ":stress");
        var hello = Find(window, "Hello");
        var stress = Find(window, "Stress test");
        var shown = PluginSurfaceChecks.Settle(stress, "the stress panel at start");
        PluginSurfaceChecks.Settle(hello, "the hello panel");
        Shot(window, "start");
        Console.WriteLine("PASS plugin stress start: on a throwaway profile with Developer Mode on, the hello and stress samples run side by side in their own processes");

        // Controls, through the plugin's process.
        var before = shown.Pixels;
        var framesBefore = stress.Frames;
        var clock = Stopwatch.StartNew();
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressCheck"]);
        // From the click to the first frame the app presents after it.
        E2eWorkspace.Until(() => stress.Frames > framesBefore);
        var clickToFrame = clock.ElapsedMilliseconds;
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after its check box", changedFrom: before);
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressText"]);
        window.KeyTextInput(" and more");
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after typing").Texts.GetValueOrDefault("StressText") == "Type here and more");
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after typing settled");
        var slider = shown.Bounds["StressSlider"];
        PluginSurfaceChecks.Click(window, stress, [slider[0] + slider[2] * 0.75 - 2, slider[1], 4, slider[3]]);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after the slider").Texts.GetValueOrDefault("StressSliderValue") is { Length: > 0 } value && value != "0");
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after the slider settled");
        var thumb = shown.Bounds["StressDragThumb"];
        var from = PluginSurfaceChecks.Point(window, stress, thumb);
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        for (var step = 1; step <= 10; step++) window.MouseMove(from + new Vector(step * 12, 0));
        window.MouseUp(from + new Vector(120, 0), MouseButton.Left);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after dragging").Bounds["StressDragThumb"][0] > thumb[0] + 60);
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after dragging settled");
        before = shown.Pixels;
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressCombo"]);
        E2eWorkspace.Until(() => stress.Popups.Count == 1 && stress.Popups.Single() is { Bounds.Height: > 40 });
        // Picking a choice in the dropdown's own popup closes it in the plugin.
        var list = stress.Popups.Single();
        var choice = list.TranslatePoint(new Point(20, 50), window)!.Value;
        window.MouseMove(choice);
        window.MouseDown(choice, MouseButton.Left);
        window.MouseUp(choice, MouseButton.Left);
        E2eWorkspace.Until(() => stress.Popups.Count == 0);
        Shot(window, "controls");
        Console.WriteLine($"PASS plugin stress controls: a check box, typing, a slider, dragging and a dropdown work through the plugin's process; a click shows its frame {clickToFrame} ms later");

        // The clipboard both ways, and a drop from the app.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before the clipboard");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressCopy"]);
        E2eWorkspace.Until(() => stress.Copied == "Type here and more");
        var clipboard = window.Clipboard!;
        Wait(clipboard.SetTextAsync("from the app"));
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressPaste"]);
        E2eWorkspace.Settle(200);
        window.KeyPress(Key.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.V, "v");
        window.KeyRelease(Key.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.V, "v");
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after pasting").Texts.GetValueOrDefault("StressPaste") == "from the app");
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after the clipboard");
        var drop = PluginSurfaceChecks.Point(window, stress, shown.Bounds["StressDrop"]);
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText("dragged in"));
        foreach (var kind in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
            window.DragDrop(drop, kind, data, DragDropEffects.Copy, RawInputModifiers.None);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after a drop").Texts.GetValueOrDefault("StressDropped") == "Dropped: dragged in");
        Shot(window, "clipboard-and-drop");
        Console.WriteLine("PASS plugin stress clipboard and drop: the plugin's copy reaches the app's clipboard, the app's clipboard pastes into the plugin, and text dropped from the app reaches it");

        // Frame timing while it animates, and memory.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after the drop");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressAnimate"]);
        stress.PresentGaps.Clear();
        var frames = stress.Frames;
        var timing = Stopwatch.StartNew();
        E2eWorkspace.Until(() => timing.Elapsed > TimeSpan.FromSeconds(3));
        var gaps = stress.PresentGaps.Order().ToArray();
        var rate = (stress.Frames - frames) / timing.Elapsed.TotalSeconds;
        Require(rate > 10 && gaps.Length > 20, $"An animation reaches the app as a stream of frames: {rate:0.0} a second.");
        Shot(window, "animating");
        // A running animation draws a new frame every 16 ms, so its presented frame and a fresh render need not ever agree:
        // stop it where the check box was (the layout does not move), and only then compare pixels.
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressAnimate"]);
        PluginSurfaceChecks.Settle(stress, "the stress panel after its animation stopped");
        var memory = runtime.RunnerMemory(Stress) ?? 0;
        Console.WriteLine($"METRIC plugin frames: {rate:0.0} per second while animating; gap median {Percentile(gaps, 0.5)} ms, p95 {Percentile(gaps, 0.95)} ms, max {gaps.LastOrDefault()} ms; " +
            $"surface {stress.Bounds.Width * window.RenderScaling:0}x{stress.Bounds.Height * window.RenderScaling:0} device pixels; click to frame {clickToFrame} ms");
        Console.WriteLine($"METRIC memory: stress plugin process {memory / (1024 * 1024)} MiB, hello {(runtime.RunnerMemory(Hello) ?? 0) / (1024 * 1024)} MiB, app process {Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)} MiB");
        Console.WriteLine("PASS plugin stress timing: an animation in the plugin streams frames to the app");

        // A live resize: each step shows a frame of the new size that equals the plugin's render, never one of a size between.
        var resizes = new List<long>();
        for (var step = 0; step < 6; step++)
        {
            var size = stress.Bounds.Size;
            window.Height += step % 2 == 0 ? -60 : 30;
            var resized = Stopwatch.StartNew();
            E2eWorkspace.Until(() => stress.Bounds.Size != size);
            var settled = PluginSurfaceChecks.Settle(stress, "the stress panel while resizing");
            Require(Math.Abs(settled.Height - stress.Bounds.Height * window.RenderScaling) <= 1, "After a resize step the frame shown is the new size.");
            resizes.Add(resized.ElapsedMilliseconds);
        }
        Console.WriteLine($"METRIC resize: a frame of the new size settled {string.Join(", ", resizes)} ms after each of 6 resize steps");
        Console.WriteLine("PASS plugin stress resize: every step of a live resize settles on a frame of the new size that equals the plugin's render");

        // Misbehaving.
        Misbehave(app, ref stress, "StressLag", "a 2 s lag", recovers: true);
        Misbehave(app, ref stress, "StressHuge", "a huge view", recovers: true);
        Misbehave(app, ref stress, "StressHang", "a hung host half", recovers: true, after: () =>
            Require(Fails(runtime, Stress, "hang").Contains("took longer than", StringComparison.Ordinal), "A hung method fails its caller at the deadline."));
        Misbehave(app, ref stress, "StressLoop", "an endless loop", recovers: true, after: () =>
            Require(Fails(runtime, Stress, "loop").Contains("took longer than", StringComparison.Ordinal), "A looping method fails its caller at the deadline."));
        Misbehave(app, ref stress, "StressSpam", "a flood", recovers: null);
        Misbehave(app, ref stress, "StressFreeze", "a frozen UI thread", recovers: false, reason: "did not respond");
        Misbehave(app, ref stress, "StressThrow", "a throw", recovers: false, reason: "The plugin crashed: System.InvalidOperationException: The stress test threw on purpose.");
        Misbehave(app, ref stress, "StressExit", "an exit", recovers: false, reason: "exited with code 3");
        Misbehave(app, ref stress, "StressMemory", "a memory blowup", recovers: false, reason: "more than 768 MiB");

        // A slow start: the host half takes longer than it may to activate.
        Change(app, HostStateChange.PluginSettings(Stress, """{"startDelayMilliseconds":10000}"""));
        Retry(runtime);
        E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Failed, Reason: { } why } && why.Contains("in time", StringComparison.Ordinal));
        Responsive(app, runtime, "a slow start");
        Change(app, HostStateChange.PluginSettings(Stress, """{"startDelayMilliseconds":0}"""));
        stress = Recover(app, runtime);
        Shot(window, "after-all");
        Console.WriteLine("PASS plugin stress slow start: a host half slower than the activation timeout fails with the reason, the app stays responsive, and it starts again once it is quick");
    }

    private static RemoteSurface Find(TopLevel window, string plugin, RemoteSurface? not = null)
    {
        RemoteSurface? found = null;
        E2eWorkspace.Until(() => (found = window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == plugin && surface != not && surface.Frames > 0 && surface.Child is null)) is not null);
        return found!;
    }

    private static PluginRosterEntry? Row(E2eWorkspace app, string id) => app.Workbench.State.Current.Plugins.FirstOrDefault(entry => entry.Id == id);

    private static void Change(E2eWorkspace app, params HostStateChange[] changes)
    {
        var changed = app.Workbench.State.ChangeAsync(changes);
        E2eWorkspace.Until(() => changed.IsCompleted);
        changed.GetAwaiter().GetResult();
    }

    private static void Wait(Task task)
    {
        E2eWorkspace.Until(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Retry(PluginRuntime runtime) => Wait(Task.Run(async () => await runtime.RetryAsync(Stress)));

    private static string Fails(PluginRuntime runtime, string id, string method)
    {
        var call = Task.Run(async () =>
        {
            try { await runtime.CallAsync(new(id, method, JsonDocument.Parse("{}").RootElement.Clone(), "check")); return ""; }
            catch (PluginCallException error) { return error.Message; }
        });
        E2eWorkspace.Until(() => call.IsCompleted);
        return call.Result;
    }

    private static long Percentile(long[] sorted, double at) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * at))];

    // The app's own work goes on: its UI thread answers a job posted from another thread quickly, its window renders, and
    // the hello plugin answers. Returns the slowest answer of the UI thread seen.
    private static long Responsive(E2eWorkspace app, PluginRuntime runtime, string what)
    {
        long slowest = 0;
        for (var probe = 0; probe < 5; probe++)
        {
            var posted = Stopwatch.StartNew();
            long answered = -1;
            var job = Task.Run(async () => await Dispatcher.UIThread.InvokeAsync(() => answered = posted.ElapsedMilliseconds));
            E2eWorkspace.Until(() => job.IsCompleted);
            slowest = Math.Max(slowest, answered);
        }
        Require(slowest < 1000, $"During {what} the app's UI thread answers within a second: it took {slowest} ms.");
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using (var frame = app.Window.CaptureRenderedFrame()) Require(frame is not null, $"During {what} the app's window still renders.");
        var greeted = Task.Run(async () => await runtime.CallAsync(new(Hello, "greet", JsonDocument.Parse("""{"name":"Ada"}""").RootElement.Clone(), "check")));
        var clock = Stopwatch.StartNew();
        E2eWorkspace.Until(() => greeted.IsCompleted);
        Require(greeted.IsCompletedSuccessfully && clock.ElapsedMilliseconds < 3000, $"During {what} the hello plugin answers.");
        return slowest;
    }

    // Presses a misbehave button. A plugin that recovers (true) answers again; one that fails (false) shows the reason on
    // its card and Restart brings it back; null accepts either. The app is responsive throughout.
    private static void Misbehave(E2eWorkspace app, ref RemoteSurface stress, string button, string what, bool? recovers, string? reason = null, Action? after = null)
    {
        var runtime = app.PluginRuntime!;
        var window = app.Window;
        var shown = PluginSurfaceChecks.Settle(stress, "the stress panel before " + what);
        var pid = runtime.RunnerPid(Stress);
        var clock = Stopwatch.StartNew();
        PluginSurfaceChecks.Click(window, stress, shown.Bounds[button]);
        var slowest = Responsive(app, runtime, what);
        after?.Invoke();
        string outcome;
        // A flood is stopped by one of two caps, whichever it reaches first: the host stops the process (its one-ways came
        // faster than they could run), or the app's session ends (it left too many calls unread) and the view says why.
        if (recovers is null && Row(app, Stress) is { Status: PluginStatus.Active } && Closed(stress) is { } closedWith)
        {
            Require(closedWith.Length > 0, $"After {what} the view says why it closed.");
            Shot(window, button + "-closed");
            stress = Restart(app, runtime, stress);
            outcome = $"its view closed with \"{closedWith}\" while the plugin kept running, and Restart brings it back";
        }
        else if (recovers == true || recovers is null && Row(app, Stress) is { Status: PluginStatus.Active })
        {
            E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Active } && runtime.RunnerPid(Stress) == pid && Ping(runtime));
            // The view comes back: its pixels equal the plugin's render again (after the lag the plugin catches up).
            PluginSurfaceChecks.Settle(stress, "the stress panel after " + what);
            outcome = "the plugin keeps running and answers";
            if (button is "StressHang" or "StressLoop" or "StressSpam") stress = Restart(app, runtime, stress);
        }
        else
        {
            E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Failed });
            var why = Row(app, Stress)!.Reason ?? "";
            Require(reason is null || why.Contains(reason, StringComparison.Ordinal), $"After {what} the plugin fails with its reason: {why}");
            Responsive(app, runtime, what + " (failed)");
            Require(Card(app, why), $"After {what} the plugin's card says why: {why}");
            Shot(window, button + "-failed");
            stress = Recover(app, runtime);
            outcome = $"it fails with \"{why}\" on its card after {clock.ElapsedMilliseconds} ms, and Retry brings it back";
        }
        Shot(window, button);
        Console.WriteLine($"PASS plugin stress {what}: the app's UI thread answered within {slowest} ms and the hello plugin kept answering; {outcome}");
    }

    private static bool Ping(PluginRuntime runtime) => Fails(runtime, Stress, "ping") == "";

    // The reason a view shows once its session ended, after waiting a moment for it; null while it still shows the plugin.
    private static string? Closed(RemoteSurface surface)
    {
        var clock = Stopwatch.StartNew();
        E2eWorkspace.Until(() => clock.ElapsedMilliseconds > 1500);
        return surface.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Name == "PluginSurfaceFailure")?.Text;
    }

    private static RemoteSurface Restart(E2eWorkspace app, PluginRuntime runtime, RemoteSurface old)
    {
        var pid = runtime.RunnerPid(Stress);
        Retry(runtime);
        E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Active } && runtime.RunnerPid(Stress) is { } fresh && fresh != pid);
        return Showing(app, old);
    }

    private static RemoteSurface Recover(E2eWorkspace app, PluginRuntime runtime)
    {
        var old = app.Window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == "Stress test");
        Retry(runtime);
        E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Active } && runtime.RunnerPid(Stress) is not null);
        return Showing(app, old);
    }

    private static RemoteSurface Showing(E2eWorkspace app, RemoteSurface? old)
    {
        app.Window.Layout.RestoreTool("plugin:" + Stress + ":stress");
        var fresh = Find(app.Window, "Stress test", old);
        PluginSurfaceChecks.Settle(fresh, "the stress panel after Restart");
        return fresh;
    }

    // The card on Settings › Plugins says why the plugin failed.
    private static bool Card(E2eWorkspace app, string why)
    {
        var window = app.Window;
        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any() && window.OpenSettingsViews.Single().GetLogicalDescendants().OfType<PluginsSettings>().Any());
        var settings = window.OpenSettingsViews.Single();
        var page = settings.GetLogicalDescendants().OfType<PluginsSettings>().Single();
        var shows = false;
        E2eWorkspace.Until(() => page.Card(Stress) is { } card && (shows = card.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(why, StringComparison.Ordinal) == true)));
        Shot(window, "card");
        settings.Close();
        return shows;
    }

    private static void Shot(TopLevel window, string name)
    {
        if (Shots is null) return;
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(Shots, $"{++shot:00}-{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}