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
        Change(app, E2eWorkspace.DeveloperMode, HostStateChange.GrantPlugin(Hello, [PluginPermissions.Agents]), HostStateChange.PluginEnabled(Stress, true), HostStateChange.PluginEnabled(Hello, true));
        E2eWorkspace.Until(() => loader.Registry.Active.Contains(Stress) && loader.Registry.Active.Contains(Hello));
        window.Layout.RestoreTool("plugin:" + Hello + ":hello");
        window.Layout.RestoreTool("plugin:" + Stress + ":stress");
        var hello = Find(window, "Hello");
        var stress = Find(window, "Stress test");
        var shown = PluginSurfaceChecks.Settle(stress, "the stress panel at start");
        PluginSurfaceChecks.Settle(hello, "the hello panel");
        Shot(window, "start");
        Probe(window);
        Typed(app);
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

        // The app's input method composes into the plugin's text field; a menu and its submenu open as popups.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before composing");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressIme"]);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Offered(stress) is { CursorRectangle.Height: > 0 });
        var composer = PluginSurfaceChecks.Offered(stress)!;
        composer.SetPreeditText("にほ", 2);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel composing").Texts.GetValueOrDefault("StressIme.preedit") == "にほ");
        composer.SetPreeditText(null);
        window.KeyTextInput("日本");
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(stress, "the stress panel after composing").Texts.GetValueOrDefault("StressIme") == "日本");
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before its menu");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressMenu"]);
        var menu = Popup(stress, 1);
        var menuShown = PluginSurfaceChecks.Settle(stress, "the stress menu", popup: menu.Number);
        PluginSurfaceChecks.Click(window, menu, menuShown.Bounds["StressMenuMore"]);
        var submenu = Popup(stress, 2, not: menu);
        var submenuShown = PluginSurfaceChecks.Settle(stress, "the stress submenu", popup: submenu.Number);
        PluginSurfaceChecks.Drawn(window, submenu, submenuShown);
        PluginSurfaceChecks.Click(window, submenu, submenuShown.Bounds["StressMenuDeep"]);
        E2eWorkspace.Until(() => stress.Popups.Count == 0 && PluginSurfaceChecks.Settle(stress, "the stress panel after its menu").Texts.GetValueOrDefault("StressPicked") == "Picked Deep");
        Shot(window, "menu");
        Console.WriteLine("PASS plugin stress input method and menus: the app's input method composes into the plugin's field, and a menu's submenu item reaches the plugin through two popups drawn in the window");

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
        // A drag out of the plugin: the app carries it on as its own drag of the plugin's text.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before dragging out");
        var grip = PluginSurfaceChecks.Point(window, stress, shown.Bounds["StressDragOut"]);
        window.MouseMove(grip);
        window.MouseDown(grip, MouseButton.Left);
        for (var step = 1; step <= 6; step++)
        {
            window.MouseMove(grip + new Vector(step * 3, 0));
            E2eWorkspace.Settle(30);
        }
        E2eWorkspace.Until(() => stress.Drags == 1);
        window.MouseUp(grip + new Vector(18, 0), MouseButton.Left);
        Require(stress.DraggedOut == "Dragged out of the stress test", $"The app carries on the plugin's drag with its text: {stress.DraggedOut}.");
        E2eWorkspace.Settle(200);
        Shot(window, "clipboard-and-drop");
        Console.WriteLine("PASS plugin stress clipboard and drag and drop: the plugin's copy reaches the app's clipboard, the app's clipboard pastes into the plugin, text dropped from the app reaches it, and a drag the plugin starts becomes the app's drag of its text");

        // Frame timing while it animates, and memory.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel after the drop");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressAnimate"]);
        stress.PresentGaps.Clear();
        var frames = stress.Frames;
        var timing = Stopwatch.StartNew();
        // The app's own display pace: the frames its renderer runs, counted by animation frame callbacks.
        var displayFrames = 0;
        var counting = true;
        void Count(TimeSpan _)
        {
            displayFrames++;
            if (counting) window.RequestAnimationFrame(Count);
        }
        window.RequestAnimationFrame(Count);
        E2eWorkspace.Until(() => timing.Elapsed > TimeSpan.FromSeconds(3));
        var gaps = stress.PresentGaps.Order().ToArray();
        var rate = (stress.Frames - frames) / timing.Elapsed.TotalSeconds;
        counting = false;
        var displayRate = displayFrames / timing.Elapsed.TotalSeconds;
        // Held to the app's own pace, not to a rate the machine may not reach.
        Require(rate > 5 && rate >= displayRate * 0.6 && gaps.Length > 10, $"An animation reaches the app as a stream of frames: {rate:0.0} a second, with the app's renderer at {displayRate:0.0}.");
        Shot(window, "animating");
        // A running animation draws a new frame every 16 ms, so its presented frame and a fresh render need not ever agree:
        // stop it where the check box was (the layout does not move), and only then compare pixels.
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressAnimate"]);
        PluginSurfaceChecks.Settle(stress, "the stress panel after its animation stopped");
        var memory = runtime.RunnerMemory(Stress) ?? 0;
        Console.WriteLine($"METRIC plugin frames: {rate:0.0} per second while animating, with the app's renderer at {displayRate:0.0}; gap median {Percentile(gaps, 0.5)} ms, p95 {Percentile(gaps, 0.95)} ms, max {gaps.LastOrDefault()} ms; " +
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

        long[] latency;
        latency = [.. stress.InputToFrame.Order()];
        Console.WriteLine($"METRIC input to frame: median {Percentile(latency, 0.5)} ms, p95 {Percentile(latency, 0.95)} ms over {latency.Length} presses and keys");

        // Every pixel of the panel changes 60 times a second: whole frames as fast as the app takes them, and the app stays responsive.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before repainting");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressRepaint"]);
        stress.PresentGaps.Clear();
        frames = stress.Frames;
        timing = Stopwatch.StartNew();
        var allocated = GC.GetTotalAllocatedBytes();
        var fullCollections = GC.CollectionCount(2);
        // The last count's callback has run by now, so this starts the only one.
        (displayFrames, counting) = (0, true);
        window.RequestAnimationFrame(Count);
        E2eWorkspace.Until(() => timing.Elapsed > TimeSpan.FromSeconds(2.5));
        var repaintRate = (stress.Frames - frames) / timing.Elapsed.TotalSeconds;
        var perFrame = (GC.GetTotalAllocatedBytes() - allocated) / Math.Max(1, stress.Frames - frames);
        fullCollections = GC.CollectionCount(2) - fullCollections;
        counting = false;
        displayRate = displayFrames / timing.Elapsed.TotalSeconds;
        gaps = [.. stress.PresentGaps.Order()];
        long[] drawWaits;
        lock (stress.DrawWaits) drawWaits = [.. stress.DrawWaits.Order()];
        // What one headless input costs while whole frames stream, beside the harness's own work at the same moment: a render
        // tick and a run of the queued jobs, which every headless input also does before it returns.
        var (typedTook, typedGcs) = Timed(() => Typed(app));
        var (tickTook, tickGcs) = Timed(() => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        var (jobsTook, jobsGcs) = Timed(() => Dispatcher.UIThread.RunJobs());
        Console.WriteLine($"METRIC app input during whole frames: a click and a letter took {typedTook} ms ({typedGcs} full collections), a bare render tick {tickTook} ms ({tickGcs}), a run of queued jobs {jobsTook} ms ({jobsGcs})");
        var repaintSlowest = Responsive(app, runtime, "whole-panel repaints");
        // The app's frames come as fast as this harness pumps them (105 a second on an Apple silicon Mac), while the plugin's process paints on
        // its own 60 Hz clock (RemotePlatform.Initialize): it can keep up with the renderer only up to that clock.
        Require(repaintRate > 5 && repaintRate >= Math.Min(displayRate, 60) * 0.6, $"Whole-panel repaints keep up with the app's renderer: {repaintRate:0.0} frames a second for its {displayRate:0.0}.");
        Console.WriteLine($"METRIC whole frames: {repaintRate:0.0} per second, with the app's renderer at {displayRate:0.0} frames a second, of {stress.Bounds.Width * window.RenderScaling:0}x{stress.Bounds.Height * window.RenderScaling:0}; gap median {Percentile(gaps, 0.5)} ms, p95 {Percentile(gaps, 0.95)} ms; " +
            $"ack wait for the draw before median {Percentile(drawWaits, 0.5)} ms; {stress.DrawnAcks} acks after that draw, {stress.UndrawnAcks} without; app UI thread answered within {repaintSlowest} ms; copied into bitmaps {stress.PresentedPixels} pixels; the app allocated {perFrame / 1024} KiB a frame and made {fullCollections} full collections");
        Require(stress.SharedShown && stress.PresentedPixels == 0, "Whole frames are drawn straight from shared memory, not copied.");
        E2eWorkspace.Until(() => timing.Elapsed > TimeSpan.FromSeconds(5.5));
        PluginSurfaceChecks.Settle(stress, "the stress panel after repainting");
        Console.WriteLine("PASS plugin stress whole frames: a panel that changes every pixel streams whole frames from shared memory without a copy while the app stays responsive");

        // A popup of 3,000 by 3,000 pixels, which the plugin's screen bounds: a frame far larger than the panel.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before its huge popup");
        clock = Stopwatch.StartNew();
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressHugePopup"]);
        var huge = Popup(stress, 1);
        // Too large for the checks' own capture of the plugin's render, so the frame is held to the popup's size instead.
        E2eWorkspace.Until(() => stress.Snapshot(huge.Number) is { Width: > 0 } frame && Math.Abs(frame.Width - huge.Bounds.Width * window.RenderScaling) <= 1 &&
            Math.Abs(frame.Height - huge.Bounds.Height * window.RenderScaling) <= 1);
        var hugeFrame = clock.ElapsedMilliseconds;
        var hugeShown = stress.Snapshot(huge.Number);
        var panelPixels = stress.Bounds.Width * stress.Bounds.Height * window.RenderScaling * window.RenderScaling;
        Require((double)hugeShown.Width * hugeShown.Height > 4 * panelPixels, $"The huge popup's frame is far larger than the panel: {hugeShown.Width}x{hugeShown.Height}.");
        var hugeSlowest = Responsive(app, runtime, "a huge popup", covered: true);
        Console.WriteLine($"METRIC huge popup: {hugeShown.Width}x{hugeShown.Height} pixels, the plugin's screen, shown {hugeFrame} ms after the click; stress plugin process {(runtime.RunnerMemory(Stress) ?? 0) / (1024 * 1024)} MiB, app process {Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)} MiB; app UI thread answered within {hugeSlowest} ms");
        window.MouseDown(new Point(3, 3), MouseButton.Left);
        window.MouseUp(new Point(3, 3), MouseButton.Left);
        E2eWorkspace.Until(() => stress.Popups.Count == 0);
        Shot(window, "huge-popup");
        PluginSurfaceChecks.Settle(stress, "the stress panel after its huge popup");
        Console.WriteLine("PASS plugin stress huge popup: a popup far larger than the panel shows in the app, the app stays responsive, and a press elsewhere closes it");

        // Input spam: thousands of pointer moves and keys while the plugin lags. The app takes each at once and typing in its
        // window works; the plugin works through them afterwards and still answers.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before input spam");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressLag"]);
        var spamClock = Stopwatch.StartNew();
        long slowestInput = 0;
        var middle = PluginSurfaceChecks.Point(window, stress, shown.Bounds["StressList"]);
        for (var index = 0; index < 3000; index++)
        {
            var one = Stopwatch.StartNew();
            window.MouseMove(middle + new Vector(index % 40, index % 7));
            if (index % 10 == 0) PluginSurfaceChecks.Press(window, Key.Down, PhysicalKey.ArrowDown);
            slowestInput = Math.Max(slowestInput, one.ElapsedMilliseconds);
        }
        var spamTook = spamClock.ElapsedMilliseconds;
        Require(slowestInput < 250, $"The app takes each input at once while the plugin lags: the slowest took {slowestInput} ms.");
        Typed(app);
        var spamSlowest = Responsive(app, runtime, "input spam during a lag");
        E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Failed } || Ping(runtime));
        Require(Row(app, Stress) is { Status: PluginStatus.Active }, "The plugin keeps running through input spam: " + Row(app, Stress)?.Reason);
        PluginSurfaceChecks.Settle(stress, "the stress panel after input spam");
        Console.WriteLine($"METRIC input spam: 3,000 pointer moves and 300 keys delivered in {spamTook} ms (each also runs the app's queued jobs; slowest {slowestInput} ms); the app's UI thread answered within {spamSlowest} ms during the plugin's lag");
        Console.WriteLine("PASS plugin stress input spam: thousands of inputs while the plugin lags never hold up the app, typing in its window works, and the plugin catches up and answers");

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
        Misbehave(app, ref stress, "StressThrowDrawing", "a throw while drawing", recovers: false, reason: "The plugin crashed: System.InvalidOperationException: The stress test threw while drawing.");
        Misbehave(app, ref stress, "StressExit", "an exit", recovers: false, reason: "exited with code 3");
        Misbehave(app, ref stress, "StressMemory", "a memory blowup", recovers: false, reason: "more than 768 MiB");

        // A slow start: the host half takes longer than it may to activate.
        shown = PluginSurfaceChecks.Settle(stress, "the stress panel before a slow start");
        PluginSurfaceChecks.Click(window, stress, shown.Bounds["StressSlow"]);
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings.TryGetValue(Stress, out var space) && space.ToString().Contains("10000", StringComparison.Ordinal));
        Retry(runtime);
        E2eWorkspace.Until(() => Row(app, Stress) is { Status: PluginStatus.Failed, Reason: { } why } && why.Contains("in time", StringComparison.Ordinal));
        Responsive(app, runtime, "a slow start");
        Change(app, HostStateChange.PluginSettings(Stress, """{"startDelayMilliseconds":0}"""));
        stress = Recover(app, runtime);
        Shot(window, "after-all");
        Console.WriteLine("PASS plugin stress slow start: a host half slower than the activation timeout fails with the reason, the app stays responsive, and it starts again once it is quick");
    }

    // Waits for the surface to show <paramref name="count"/> popups with pixels, and answers the newest (not <paramref name="not"/>).
    private static RemoteSurface.RemotePopup Popup(RemoteSurface surface, int count, RemoteSurface.RemotePopup? not = null)
    {
        RemoteSurface.RemotePopup? found = null;
        E2eWorkspace.Until(() => surface.Popups.Count == count && (found = surface.Popups.Where(popup => popup != not).MaxBy(popup => popup.Number)) is { Parent: not null, Bounds.Width: > 0 } &&
            surface.Snapshot(found.Number).Width > 0);
        return found!;
    }

    // A text field in the app's own window, over its bottom corner: real input to the app's window goes through the same
    // pipeline and UI thread as its editors and buttons.
    private static TextBox? probe;

    private static void Probe(TopLevel window)
    {
        var root = window.GetVisualDescendants().OfType<Panel>().First();
        probe = new TextBox { Name = "StressProbe", Width = 120, Height = 28, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, ZIndex = 100_000 };
        root.Children.Add(probe);
        E2eWorkspace.Until(() => probe.Bounds.Width > 0);
    }

    // Real input to the app's own window: a click in its text field and a typed letter, which must be in the field as soon as
    // the key was delivered, without waiting on anything the plugin does. (Headless input also runs every queued job of the
    // app before it returns, so its duration is not the input's latency; the dispatcher probe in Responsive measures that.)
    private static void Typed(E2eWorkspace app)
    {
        var window = app.Window;
        var field = probe!;
        var at = field.TranslatePoint(new Point(20, 14), window) ?? throw new InvalidOperationException("The probe is not in the window.");
        // Clicks close together count as a double click, which selects the word typed before; starting empty reads the same.
        field.Text = "";
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        window.KeyTextInput("x");
        Require(field.IsFocused && field.Text == "x", $"A click and a letter in the app's window reach its text field at once: it reads '{field.Text}', focus on {window.FocusManager?.GetFocusedElement()}.");
    }

    private static (long Milliseconds, int FullCollections) Timed(Action action)
    {
        var collections = GC.CollectionCount(2);
        var clock = Stopwatch.StartNew();
        action();
        return (clock.ElapsedMilliseconds, GC.CollectionCount(2) - collections);
    }

    private static RemoteSurface Find(TopLevel window, string plugin, RemoteSurface? not = null)
    {
        RemoteSurface? found = null;
        E2eWorkspace.Until(() => (found = window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == plugin && surface != not && surface.Frames > 0 && surface.Child is null)) is not null);
        return found!;
    }

    private static RemoteSurface? FindHello(TopLevel window) =>
        window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == "Hello" && surface.Frames > 0 && surface.Child is null);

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
    private static long Responsive(E2eWorkspace app, PluginRuntime runtime, string what, bool covered = false)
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
        // The other plugin's view still shows its pixels in the window, and a click and a letter reach the app's window at once.
        // A popup of the other plugin that the user opened may cover it, as one of the app's own menus would.
        if (!covered && FindHello(app.Window) is { } hello)
        {
            // The app's own toasts sit over the right edge, where the hello panel is: a flood of notifications shows at most
            // five, which are cleared before comparing.
            var toasts = app.Window.Toasts.Items;
            Require(toasts.Count <= Tereditor.UI.State.ToastQueue.Capacity, $"During {what} the app shows at most {Tereditor.UI.State.ToastQueue.Capacity} toasts: {toasts.Count}.");
            foreach (var toast in toasts.ToArray()) app.Window.Toasts.Dismiss(toast.Id);
            E2eWorkspace.Settle(50);
            var helloShown = PluginSurfaceChecks.Settle(hello, $"the hello panel during {what}");
            // The stress panel rebuilt (its view closed or restarted) keeps keyboard focus off the other plugin's view, which
            // would take the keys and draw a focus ring on its first button.
            Require(!hello.IsKeyboardFocusWithin, $"During {what} keyboard focus stays out of the hello plugin's view: it holds {app.Window.FocusManager?.GetFocusedElement()}.");
            PluginSurfaceChecks.Drawn(app.Window, hello, helloShown);
        }
        Typed(app);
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
        Console.WriteLine($"PASS plugin stress {what}: the app's UI thread answered within {slowest} ms, typing in its window worked, and the hello plugin kept answering and drawing; {outcome}");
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