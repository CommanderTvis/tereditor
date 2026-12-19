using System.Diagnostics;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Isolation;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

/// <summary>
/// <c>--plugin-shared-frames</c>: an external plugin's views reach a client in the host's own process through shared
/// memory (Plugin API spec, UI halves), as the app's own host has them. The rules a shared frame is held to come first;
/// then the outsider fixture in its runner process: its side tool's frames arrive through a buffer the host made and
/// equal the plugin's own render, a click round-trips, a resize makes a buffer of the new size and lets the old go, a
/// scroll arrives as damage, a killed process shows the placeholder and releases the buffers, and Restart draws again.
/// </summary>
internal static class PluginSharedFramesChecks
{
    private const string Id = "outsider-ui";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        Rules();
        Console.WriteLine("PASS plugin shared frames rules: a shared frame names a slot, has damage tiles without bytes and no moves; tile bytes, moves or shared tiles without a slot are refused, raw tiles are 4 bytes a pixel, and a buffer's kind falls back to CPU pixels");
        Buffers();
        Console.WriteLine("PASS plugin shared frames buffer: a buffer the host makes holds its slots of one frame each, and the other side's mapping of its descriptor sees what one side wrote");
        Sharp();
        Console.WriteLine("PASS plugin shared frames sharp: a slot drawn where the canvas puts it between device pixels lands on whole device pixels unfiltered, and a frame of another scale is scaled smoothly to its size");
        if (PluginChannelChecks.Runner() is not { } runner)
        {
            Console.WriteLine("SKIP plugin shared frames: these checks run self-contained, and the framework-dependent runner needs a shared .NET runtime");
            return;
        }
        App(Path.Combine(root, "shared-frames"), runner);
    }

    private static void Rules()
    {
        var state = new SurfaceFrameState { Sequence = 0 };
        static SurfaceFrameHeader Header(int slot, List<SurfaceTile> tiles, List<SurfaceMove>? moves = null) =>
            new(1, 1, 128, 64, 1, 128, 64, true, moves ?? [], tiles, false, 0, slot);
        var damage = new SurfaceTile(0, 0, 64, 64, TileCodecKind.Shared, 0);
        Require(SurfaceFrames.Violation(Header(0, [damage]), 0, state) is null, "A shared frame with damage tiles passes.");
        Require(SurfaceFrames.Violation(Header(-1, [damage]), 0, state) is not null, "A shared tile without a slot is refused.");
        Require(SurfaceFrames.Violation(Header(0, [damage with { Length = 4 }]), 4, state) is not null, "A shared tile with bytes is refused.");
        Require(SurfaceFrames.Violation(Header(0, [new SurfaceTile(0, 0, 64, 64, TileCodecKind.Solid, 4)]), 4, state) is not null, "A shared frame with tile bytes is refused.");
        Require(SurfaceFrames.Violation(Header(0, [damage], [new SurfaceMove(0, 0, 64, 64, 0, 8)]), 0, state) is not null, "A shared frame with moves is refused.");
        Require(SurfaceFrames.Violation(Header(-1, [new SurfaceTile(0, 0, 64, 64, TileCodecKind.Raw, 64 * 64 * 4)]), 64 * 64 * 4, state) is null &&
            SurfaceFrames.Violation(Header(-1, [new SurfaceTile(0, 0, 64, 64, TileCodecKind.Raw, 100)]), 100, state) is not null, "A raw tile is exactly 4 bytes a pixel.");
        Require(SharedFrameBuffer.Choose(null) == SharedFrameBuffer.CpuBgra && SharedFrameBuffer.Choose([]) == SharedFrameBuffer.CpuBgra &&
            SharedFrameBuffer.Choose([SharedFrameBuffer.IoSurface, SharedFrameBuffer.CpuBgra]) == SharedFrameBuffer.CpuBgra &&
            SharedFrameBuffer.Choose([SharedFrameBuffer.D3D11Shared]) is null, "A host makes the first kind of buffer it can, the CPU kind, and none when the runner takes none it can make.");
        var pixels = new byte[8 * 2 * 4];
        TileCodec.Decode(TileCodecKind.Raw, Enumerable.Range(0, 4 * 2 * 4).Select(value => (byte)value).ToArray(), pixels, 8 * 4, 4, 0, 4, 2);
        Require(pixels[16] == 0 && pixels[17] == 1 && pixels[48] == 16, "A raw tile lands row by row at its place.");
    }

    private static void Buffers()
    {
        using var made = SharedFrameBuffer.Create(16, 8);
        Require(made is { Slots: SharedFrameBuffer.DefaultSlots, SlotBytes: 16 * 8 * 4 }, "A buffer holds its slots of one frame each.");
        made.Slot(2)[5] = 42;
        // The other side maps the same file through a descriptor of its own, as the runner does with the one lent to it.
        var path = $"/proc/self/fd/{made.Handle.DangerousGetHandle()}";
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return;
        using var opened = SharedFrameBuffer.Open(File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete), 16, 8, made.Description);
        Require(opened.Slot(2)[5] == 42, "The other side's mapping sees what one side wrote.");
        opened.Slot(0)[0] = 7;
        Require(made.Slot(0)[0] == 7, "And the other way round.");
        var tile = new byte[2 * 2 * 4];
        made.CopyTile(2, 1, 0, 2, 2, tile);
        Require(tile[1] == 42, "A tile copied out of a slot is its rows.");
    }

    // The app's draw of a shared slot: at a canvas scale equal to the frame's, each frame pixel is one device pixel, even when
    // the surface sits between device pixels (scale 1.5 at a fractional offset), so text stays sharp; at another scale (a
    // frame of the scale before a change) the frame fills its size in the app.
    private static void Sharp()
    {
        using var buffer = SharedFrameBuffer.Create(8, 4);
        var slot = buffer.Slot(1);
        for (var index = 0; index < 8 * 4; index++)
        {
            slot[index * 4] = (byte)(index * 7);
            slot[index * 4 + 1] = (byte)(255 - index * 5);
            slot[index * 4 + 2] = (byte)(index % 2 == 0 ? 255 : 0);
            slot[index * 4 + 3] = 255;
        }
        var shared = RemoteSurface.SharedSlot.Take(buffer, 1) ?? throw new InvalidOperationException("The slot is held.");
        shared.Scale = 1.5;
        var info = new SkiaSharp.SKImageInfo(40, 20, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        using (var surface = SkiaSharp.SKSurface.Create(info))
        {
            surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
            surface.Canvas.SetMatrix(SkiaSharp.SKMatrix.CreateScaleTranslation(1.5f, 1.5f, 3.3f, 2.6f));
            shared.Draw(surface.Canvas);
            using var pixels = surface.PeekPixels();
            var drawn = pixels.GetPixelSpan();
            for (var y = 0; y < 4; y++)
                for (var x = 0; x < 8; x++)
                {
                    var at = ((3 + y) * 40 + 3 + x) * 4;
                    var source = (y * 8 + x) * 4;
                    Require(drawn.Slice(at, 4).SequenceEqual(slot.Slice(source, 4)), $"Frame pixel ({x},{y}) is device pixel ({3 + x},{3 + y}) unchanged.");
                }
            Require(drawn[(2 * 40 + 3) * 4 + 3] == 0 && drawn[(3 * 40 + 11) * 4 + 3] == 0, "Nothing is drawn outside the frame's pixels.");
        }
        using (var surface = SkiaSharp.SKSurface.Create(info))
        {
            // A frame of scale 1.5 on a canvas of scale 3: twice its pixels in each direction.
            surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
            surface.Canvas.SetMatrix(SkiaSharp.SKMatrix.CreateScale(3, 3));
            shared.Draw(surface.Canvas);
            using var pixels = surface.PeekPixels();
            var drawn = pixels.GetPixelSpan();
            Require(drawn[(7 * 40 + 15) * 4 + 3] == 255 && drawn[(8 * 40 + 16) * 4 + 3] == 0, "A frame of another scale fills its size in the app.");
        }
        Require(shared.Drawn.IsCompleted, "A drawn slot says so.");
        shared.Release();
    }

    private static void App(string root, PluginChannelChecks.RunnerLaunch runner)
    {
        var workspace = Path.Combine(root, "workspace");
        var profile = Path.Combine(root, "profile");
        PluginIsolatedUIChecks.Install(Path.Combine(profile, "plugins"));
        Directory.CreateDirectory(workspace);
        var seam = PluginIsolatedUIChecks.Seam(runner);
        seam = seam with { RunnerEnvironment = new Dictionary<string, string>(seam.RunnerEnvironment) { [SurfaceProtocol.DiagnosticsVariable] = "1" } };
        using var app = new E2eWorkspace(workspace, profileRoot: profile, isolation: seam, sharedFrames: true);
        var window = app.Window;
        var loader = app.Workbench.PluginLoader;
        var runtime = app.PluginRuntime!;
        E2eWorkspace.Until(() => loader.Registry.Roster.Any(entry => entry.Id == Id));
        var enabled = app.Workbench.State.ChangeAsync(E2eWorkspace.DeveloperMode, HostStateChange.PluginEnabled(Id, true));
        E2eWorkspace.Until(() => enabled.IsCompleted && loader.Registry.Active.Contains(Id) && PluginSurfaceChecks.Clicks(app) is not null);

        window.Layout.RestoreTool("plugin:" + Id + ":board");
        var board = PluginSurfaceChecks.Surface(window, _ => true);
        UiSessionRelay.RelaySurface Held() => board.Surface as UiSessionRelay.RelaySurface ?? throw new InvalidOperationException("The app's own host hands its client the relay's surface.");
        var held = Held();
        // The first frame may go as tiles while the host makes the buffer; every one after it comes through the buffer.
        E2eWorkspace.Until(() => held.BuffersMade >= 1);
        var shown = PluginSurfaceChecks.Settle(board, "the side tool");
        var before = shown.Pixels;
        PluginSurfaceChecks.Click(window, board, shown.Bounds["OutsiderClick"]);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Clicks(app) == 1);
        shown = PluginSurfaceChecks.Settle(board, "the side tool after a click", changedFrom: before);
        Require(held.SharedFrames > 0 && PluginSurfaceChecks.Opaque(shown) > 500 && held.BuffersHeld is >= 1 and <= 2,
            "The redraw after the click arrives through a buffer the host made, and equals the plugin's own render.");
        Console.WriteLine($"PASS plugin shared frames: a click reaches the plugin, which counts it and redraws; {shown.Width}x{shown.Height} device pixels arrive through {held.BuffersMade} shared buffer(s) in {held.SharedFrames} shared frame(s), equal to the plugin's render");

        before = shown.Pixels;
        var frames = held.SharedFrames;
        window.MouseWheel(PluginSurfaceChecks.Point(window, board, shown.Bounds["OutsiderList"]), new Vector(0, -1));
        shown = PluginSurfaceChecks.Settle(board, "the side tool after scrolling", changedFrom: before);
        Require(held.SharedFrames > frames, "The scrolled frame came through shared memory.");
        Console.WriteLine("PASS plugin shared frames scroll: a scrolled list arrives as damage in a shared frame and equals the plugin's render");

        // Drawn straight from the slot: nothing is copied into a bitmap, the window shows the plugin's pixels exactly at every
        // scale (a blurred or misplaced draw would differ), and each frame is acknowledged once the renderer drew it.
        PluginSurfaceChecks.Drawn(window, board, shown);
        Require(board.SharedShown && board.PresentedPixels == 0, "A shared frame is drawn from its slot without a copy into a bitmap.");
        foreach (var scale in new[] { 1.25, 1.5, 1.75, 2, 1 })
        {
            window.SetRenderScaling(scale);
            E2eWorkspace.Until(() => board.FrameScale == scale);
            var scaled = PluginSurfaceChecks.Settle(board, $"the side tool at scale {scale}");
            Require(Math.Abs(scaled.Width - board.Bounds.Width * scale) <= 1, $"At scale {scale} the frame has the surface's device pixels: {scaled.Width} for {board.Bounds.Width * scale:0.0}.");
            PluginSurfaceChecks.Drawn(window, board, scaled);
        }
        shown = PluginSurfaceChecks.Settle(board, "the side tool back at scale 1");
        long[] waits;
        lock (board.DrawWaits) waits = [.. board.DrawWaits.Order()];
        Require(board.DrawnAcks > 0 && board.DrawnAcks >= board.UndrawnAcks, $"Frames are acknowledged once the renderer drew the frame before: {board.DrawnAcks} drawn, {board.UndrawnAcks} not.");
        Console.WriteLine($"METRIC shared frames pacing: {board.DrawnAcks} frames acknowledged once the frame before was drawn, {board.UndrawnAcks} after {RemoteSurface.DrawnPatience.TotalMilliseconds:0} ms without; ack wait median {(waits.Length == 0 ? 0 : waits[waits.Length / 2])} ms, max {waits.LastOrDefault()} ms");
        Console.WriteLine("PASS plugin shared frames zero copy: frames are drawn straight from the shared slot, equal in the window to the plugin's render at scales 1.25, 1.5, 1.75, 2 and 1, and acknowledged once the frame before was drawn");

        var made = held.BuffersMade;
        var (width, height) = (shown.Width, shown.Height);
        window.Width += 120;
        window.Height += 80;
        E2eWorkspace.Until(() => board.Snapshot().Width != width || board.Snapshot().Height != height);
        E2eWorkspace.Until(() => held.BuffersMade > made);
        shown = PluginSurfaceChecks.Settle(board, "the side tool after a resize");
        Require(held.BuffersHeld <= 2 && shown.Width != width | shown.Height != height, "A resize makes a buffer of the new size and keeps at most the one before.");
        Console.WriteLine($"PASS plugin shared frames resize: {width}x{height} to {shown.Width}x{shown.Height} makes buffer {held.BuffersMade}, at most two held, and the frames equal the plugin's render");

        var pid = runtime.RunnerPid(Id)!.Value;
        Process.GetProcessById(pid).Kill();
        E2eWorkspace.Until(() => board.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "PluginSurfaceFailure") || TopLevel.GetTopLevel(board) is null);
        E2eWorkspace.Until(() => held.BuffersHeld == 0);
        // The view ends when the channel closes; the plugin fails when the host sees the process exit and its next pass runs.
        // The two are independent, so the roster is waited for rather than read at once.
        E2eWorkspace.Until(() => app.Workbench.State.Current.Plugins.Single(entry => entry.Id == Id).Status == Tereditor.Plugins.Api.PluginStatus.Failed);
        Require(app.Workbench.State.Current.Plugins.Single(entry => entry.Id == Id).Reason?.StartsWith("The plugin", StringComparison.Ordinal) == true,
            "A killed process fails only its plugin, with the reason.");
        var retried = Task.Run(async () => await runtime.RetryAsync(Id));
        E2eWorkspace.Until(() => retried.IsCompleted && loader.Registry.Active.Contains(Id) && runtime.RunnerPid(Id) is { } fresh && fresh != pid);
        app.ShowTool("plugin:" + Id + ":board");
        RemoteSurface? again = null;
        E2eWorkspace.Until(() => (again = window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Surface is UiSessionRelay.RelaySurface { BuffersMade: > 0 } relay && !ReferenceEquals(relay, held))) is not null);
        shown = PluginSurfaceChecks.Settle(again!, "the side tool after a restart");
        Require(PluginSurfaceChecks.Opaque(shown) > 500, "After Restart the side tool draws again through shared memory.");
        Console.WriteLine("PASS plugin shared frames crash: a killed process shows the placeholder, fails only its plugin and releases its buffers; Restart draws the side tool again through a new buffer");
    }
}