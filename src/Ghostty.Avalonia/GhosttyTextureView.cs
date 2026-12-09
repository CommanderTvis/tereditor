using System.Runtime.Versioning;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;

using SkiaSharp;

namespace Ghostty.Avalonia;

/// <summary>
/// Ghostty's Metal renderer sampled directly by Avalonia's Skia compositor. Its
/// platform view stays unparented; clipping, overlays and input belong to Avalonia.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class GhosttyTextureView : Control, IDisposable
{
    private readonly GhosttyView terminal;
    private readonly Native.Callback frameReady;
    private readonly Action frameNotified;
    private readonly Action firstFrameDrawn;
    private readonly object frameLock = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private nint source;
    private TopLevel? topLevel;
    // Set while a frame notification is posted and its composition has not yet sampled the texture: further
    // Ghostty frames in that window are covered by the draw that follows, so one post serves a display frame.
    private int notificationPending;
    private int unavailableFrames;
    private int uiNotifications;
    private int frames;
    private int textureWidth, textureHeight;
    // Whether frame notifications may post: cleared while this view is hidden (nothing would draw); the next
    // composition of the view, or showing it, sets it again.
    private volatile bool shown = true;
    private bool active;
    private bool disposed;
    // Ghostty gives back a hidden or detached surface's GPU targets once it has stayed so this long; a quick tab flip
    // finds them untouched. Reclaiming keeps the grid, the PTY and the last presented frame.
    internal static readonly TimeSpan DefaultReclaimDelay = TimeSpan.FromSeconds(5);
    // A surface hidden this long also lets go of its last presented frame, the one pane-sized texture it still held, so a
    // terminal nobody looks at owns no GPU memory. Showing it again draws a fresh frame; until that completes (a few
    // milliseconds) the view paints nothing, so only a terminal left alone this long can show a blank frame, never a quick flip.
    internal static readonly TimeSpan DefaultDropDelay = TimeSpan.FromSeconds(30);
    private readonly DispatcherTimer reclaimTimer = new() { Interval = DefaultReclaimDelay };
    private readonly DispatcherTimer dropTimer = new() { Interval = DefaultDropDelay };
    /// <summary>Times the last presented frame was let go (a hide shorter than the delay never counts).</summary>
    internal int Drops { get; private set; }
    internal TimeSpan DropDelay { get => dropTimer.Interval; set => dropTimer.Interval = value; }
    // Starts true: a view occludes its surface until it is first attached (OnAttachedToVisualTree decides then), so a terminal
    // built for a tab that is never shown draws nothing and holds no swap chain. Read by the memory counters' thread.
    private volatile bool occluded = true;
    /// <summary>Times the native reclaim was requested (a hide shorter than the delay never counts).</summary>
    internal int Reclaims { get; private set; }
    internal TimeSpan ReclaimDelay { get => reclaimTimer.Interval; set => reclaimTimer.Interval = value; }

    /// <summary>Scrolls the previous (negative) or next prompt to the top of the view through Ghostty's jump_to_prompt.</summary>
    private static readonly HashSet<GhosttyTextureView> live = [];

    /// <summary>The live views (shown or not, attached or not), how many are shown, and the last presented frames hidden ones
    /// still keep, in bytes. Any thread.</summary>
    internal static (int Live, int Shown, long KeptFrameBytes) Census()
    {
        GhosttyTextureView[] views;
        lock (live) views = [.. live];
        int shown = 0;
        long kept = 0;
        foreach (var view in views)
        {
            if (!view.occluded) { shown++; continue; }
            var size = view.TextureSize;
            kept += (long)view.RetainedTextureCount * size.Width * size.Height * 4;
        }
        return (views.Length, shown, kept);
    }

    /// <summary>Totals over every Ghostty swap chain in the process; null when the native library predates the export.</summary>
    internal static unsafe (long Atlas, long Buffers, long Targets, int SwapChains)? GpuBytes()
    {
        var totals = stackalloc ulong[4];
        try { Native.GpuBytes(totals); }
        catch (EntryPointNotFoundException) { return null; }
        catch (DllNotFoundException) { return null; }
        return ((long)totals[0], (long)totals[1], (long)totals[2], (int)totals[3]);
    }

    public void JumpToPrompt(int delta)
    {
        if (!disposed) Native.Action(terminal.Handle, "jump_to_prompt:" + delta.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public GhosttyTextureView(GhosttyLaunch launch)
    {
        Focusable = true;
        ClipToBounds = true;
        settle = new(Resize);
        terminal = new GhosttyView(launch);
        source = Native.Enable(terminal.Handle);
        Native.Visible(terminal.Handle, false);
        lock (live) live.Add(this);
        terminal.Exited += (_, code) => Exited?.Invoke(this, code);
        terminal.OpenUrl += (_, url) => _ = OpenUrlAsync(url);
        reclaimTimer.Tick += (_, _) =>
        {
            reclaimTimer.Stop();
            if (disposed || !occluded) return;
            Reclaims++;
            Native.Reclaim(terminal.Handle);
        };
        dropTimer.Tick += (_, _) =>
        {
            dropTimer.Stop();
            if (disposed || !occluded) return;
            Drops++;
            Native.Drop(source);
        };
        frameReady = NotifyFrame;
        frameNotified = FrameNotified;
        firstFrameDrawn = FirstFrameDrawn;
        highlightTimer.Tick += (_, _) =>
        {
            // A hidden view keeps its highlights dirty until it is shown.
            if (!highlightDirty || !IsEffectivelyVisible) return;
            highlightDirty = false;
            RefreshHighlights();
        };
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = InputMethod);
    }

    /// <summary>
    /// Points added to Ghostty's configured font size for this surface alone, applied with its
    /// <c>increase_font_size</c>, <c>decrease_font_size</c> and <c>reset_font_size</c> actions; Ghostty resizes the grid.
    /// </summary>
    public double FontSizeOffset
    {
        get;
        set
        {
            if (disposed || value == field) return;
            var change = value - field;
            field = value;
            Native.Action(terminal.Handle, value == 0 ? "reset_font_size"
                : FormattableString.Invariant($"{(change > 0 ? "increase" : "decrease")}_font_size:{Math.Abs(change):0.###}"));
        }
    }


    /// <summary>Completes after Skia's first GPU read of a completed Ghostty frame.</summary>
    public Task Ready => ready.Task;
    public event EventHandler<int>? Exited;
    public event EventHandler<Exception>? OperationFailed;
    /// <summary>GPU draws of a Ghostty frame so far.</summary>
    public int Frames => Volatile.Read(ref frames);
    internal int UnavailableFrames => Volatile.Read(ref unavailableFrames);
    /// <summary>Dispatcher posts made for frame notifications and frame bookkeeping.</summary>
    internal int UiNotifications => Volatile.Read(ref uiNotifications);
    internal int RetainedTextureCount
    {
        get { lock (frameLock) return source == 0 ? 0 : Native.RetainedCount(source); }
    }
    public PixelSize TextureSize => new(Volatile.Read(ref textureWidth), Volatile.Read(ref textureHeight));
    public bool IsBusy => terminal.IsBusy;
    public TerminalSize Size => terminal.Size;
    public void WriteOutput(ReadOnlySpan<byte> data) => terminal.WriteOutput(data);
    public TerminalColors Colors { get => terminal.Colors; set => terminal.Colors = value; }
    public string ReadScreen() => terminal.ReadScreen();
    public string ReadViewport() => terminal.ReadViewport();
    /// <summary>User input, excluding automatic terminal-query replies.</summary>
    public event EventHandler? UserInput;
    public void Type(string text) { if (text.Length > 0) UserInput?.Invoke(this, EventArgs.Empty); terminal.Type(text); }
    /// <inheritdoc cref="GhosttyView.AgentNewline"/>
    public bool AgentNewline { get; set; }
    public void FocusTerminal() => Focus();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (disposed) return;
        topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null) topLevel.ScalingChanged += ScalingChanged;
        if (topLevel is Window window) window.PropertyChanged += WindowChanged;
        settle.ApplyNext();
        Resize();
        lock (frameLock) active = true;
        WatchAncestors();
        shown = true;
        Volatile.Write(ref notificationPending, 0);
        highlightDirty = true;
        if (highlights?.Resolve is not null) highlightTimer.Start();
        Native.Notify(source, frameReady);
        SetOccluded(!IsEffectivelyVisible);
        InvalidateVisual();
    }

    // A view hidden through an ancestor (another workspace's tabs, a collapsed drawer) stays attached, so its own flag never
    // changes: the ancestors' flags are watched while attached, and the view is occluded when any of them hides it.
    private readonly List<Visual> watchedAncestors = [];

    private void WatchAncestors()
    {
        UnwatchAncestors();
        foreach (var ancestor in this.GetVisualAncestors()) { ancestor.PropertyChanged += AncestorChanged; watchedAncestors.Add(ancestor); }
    }

    private void UnwatchAncestors()
    {
        foreach (var ancestor in watchedAncestors) ancestor.PropertyChanged -= AncestorChanged;
        watchedAncestors.Clear();
    }

    private void AncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || !active || disposed) return;
        var hidden = !IsVisible || watchedAncestors.Any(ancestor => !ancestor.IsVisible);
        if (hidden != occluded) SetOccluded(hidden);
    }

    // Occlusion pauses Ghostty's drawing; staying occluded past the delay frees its GPU targets, and showing the view
    // again cancels that or redraws at the unchanged size (the last frame stays presentable meanwhile).
    private void SetOccluded(bool hidden)
    {
        if (disposed) return;
        occluded = hidden;
        if (hidden) { reclaimTimer.Start(); dropTimer.Start(); }
        else { reclaimTimer.Stop(); dropTimer.Stop(); }
        Native.Visible(terminal.Handle, !hidden);
    }

    // Ghostty's renderer thread, once per completed frame and under its frame lock: no allocation, and at most one
    // pending post. A hidden view does not post at all; it samples the latest frame when it is next composed.
    private void NotifyFrame()
    {
        if (!shown || Interlocked.Exchange(ref notificationPending, 1) != 0) return;
        Interlocked.Increment(ref uiNotifications);
        Dispatcher.UIThread.Post(frameNotified);
    }

    private void FrameNotified()
    {
        if (!active || disposed || !IsEffectivelyVisible || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            // Nothing will compose this view, so the next frame must be able to post once it is shown again.
            if (active && !disposed && !IsEffectivelyVisible) shown = false;
            Volatile.Write(ref notificationPending, 0);
            return;
        }
        // The flag stays set until the composition below samples the texture (DrawFrame clears it first).
        highlightDirty = true;
        RefreshFileLink();
        RefreshFailedCommands();
        inputMethod?.NotifyCursor();
        InvalidateVisual();
    }

    private void FirstFrameDrawn()
    {
        if (disposed) return;
        ready.TrySetResult();
        inputMethod?.NotifyCursor();
    }

    private void DrawFrame(ImmediateDrawingContext context, Rect bounds)
    {
        nint texture, lease;
        int width, height;
        // Being composed means being shown. Clear the pending notification before sampling, so a frame completing
        // after this acquire posts again and the last frame of a burst is never left undrawn.
        shown = true;
        Volatile.Write(ref notificationPending, 0);
        lock (frameLock)
        {
            if (!active || disposed) return;
            texture = Native.Acquire(source, out width, out height, out lease);
        }
        if (texture == 0) { Interlocked.Increment(ref unavailableFrames); return; }
        try
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
                throw new NotSupportedException("Ghostty textures require Avalonia's Metal Skia backend.");
            using var drawing = feature.Lease();
            if (drawing.GrContext is not { Backend: GRBackend.Metal } gpu)
                throw new NotSupportedException("Ghostty textures require Avalonia's Metal Skia backend.");
            using var backend = new GRBackendTexture(width, height, false, new GRMtlTextureInfo(texture));
            using var image = SKImage.FromTexture(gpu, backend, GRSurfaceOrigin.TopLeft, SKColorType.Bgra8888, SKAlphaType.Premul)
                ?? throw new InvalidOperationException("Skia could not wrap Ghostty's Metal texture.");
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Clamp(drawing.CurrentOpacity * 255, 0, 255)) };
            try
            {
                drawing.SkCanvas.DrawImage(image, new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height), new SKSamplingOptions(SKFilterMode.Linear), paint);
            }
            finally
            {
                // The renderer can reuse the source as soon as this lease is returned.
                gpu.Flush(submit: true, synchronous: true);
            }
            // Frame bookkeeping stays on the render thread; only the first draw posts, to complete Ready.
            Volatile.Write(ref textureWidth, width);
            Volatile.Write(ref textureHeight, height);
            if (Interlocked.Increment(ref frames) == 1)
            {
                Interlocked.Increment(ref uiNotifications);
                Dispatcher.UIThread.Post(firstFrameDrawn);
            }
        }
        catch (Exception error)
        {
            Dispatcher.UIThread.Post(() => Fail(error));
        }
        finally { Native.Return(lease); }
    }

    private void Fail(Exception error)
    {
        if (disposed || !active) return;
        highlightTimer.Stop();
        highlights?.Clear();
        ClearHighlights();
        lock (frameLock) active = false;
        Native.Notify(source, null);
        ready.TrySetException(error);
        OperationFailed?.Invoke(this, error);
    }

    private void Resize()
    {
        if (disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        // A drag resizes the control many times: the native grid, and so the program's terminal, waits for it to settle.
        var target = (Bounds.Width, Bounds.Height, Scale: PixelScale.Of(this));
        // Re-attaching at the size already applied (a tab switch) changes nothing: no hold, no native resize or redraw.
        if (appliedScale == target.Scale && applied == new Size(target.Width, target.Height)) { settle.Cancel(); settle.Applied(); return; }
        if (settle.Hold(target)) return;
        settle.Applied();
        applied = new Size(target.Width, target.Height);
        appliedScale = target.Scale;
        Native.Resize(terminal.Handle, target.Width, target.Height, target.Scale);
    }

    private readonly ResizeSettle<(double Width, double Height, double Scale)> settle;
    private Size applied;
    private double appliedScale;

    /// <summary>How long the control size must hold still before the grid follows it; null restores the default.</summary>
    internal TimeSpan? ResizeQuiet { set => settle.Quiet = value ?? ResizeSettle<(double, double, double)>.DefaultQuiet; }

    // Maximize and full screen are single jumps, not a gesture.
    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.WindowStateProperty) return;
        settle.ApplyNext();
        // A minimised window shows no terminal: occlude it like a hidden one, and show it again when the window returns.
        if (active && !disposed && sender is Window window && (window.WindowState == WindowState.Minimized || !IsEffectivelyVisible) != occluded)
            SetOccluded(!occluded);
    }

    private void ScalingChanged(object? sender, EventArgs e) { settle.ApplyNext(); Resize(); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) Resize();
        else if (change.Property == IsVisibleProperty)
        {
            var visible = change.GetNewValue<bool>();
            if (visible) { shown = true; InvalidateVisual(); }
            // Only this view's own flag is observed: an ancestor hidden while this view stays attached does not occlude it.
            if (active) SetOccluded(!visible);
        }
    }

    public override void Render(DrawingContext context)
    {
        // Link underlines are part of Ghostty's frame (see PushUnderlines), never an overlay that could lag the text.
        context.Custom(new TextureOperation(this, new Rect(applied.Width > 0 ? applied : Bounds.Size)));
        // Failed-command badges sit in the left gutter, outside the text, so a frame of lag after a scroll moves no glyph.
        if (failedRows.Length == 0 || Size.Rows <= 0) return;
        var height = Bounds.Height / Size.Rows;
        var brush = new SolidColorBrush(Colors.Ansi.Count > 1 ? Colors.Ansi[1] : global::Avalonia.Media.Colors.IndianRed);
        foreach (var row in failedRows) context.FillRectangle(brush, new Rect(0, row * height + height * 0.15, FailedBadgeWidth, height * 0.7), 1);
    }

    internal const double FailedBadgeWidth = 3;
    private int[] failedRows = [];
    private readonly ushort[] failedBuffer = new ushort[1024];

    /// <summary>Viewport rows whose command exited non-zero (OSC 133 D), badged in the gutter.</summary>
    public IReadOnlyList<int> FailedCommandRows => failedRows;

    private void RefreshFailedCommands()
    {
        var count = (int)Native.FailedRows(terminal.Handle, failedBuffer, (nuint)failedBuffer.Length);
        if (failedBuffer.AsSpan(0, count).ToArray().Select(row => (int)row).SequenceEqual(failedRows)) return;
        failedRows = [.. failedBuffer.AsSpan(0, count).ToArray().Select(row => (int)row)];
    }

    private sealed class TextureOperation(GhosttyTextureView owner, Rect bounds) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => bounds.Contains(point);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context) => owner.DrawFrame(context, bounds);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        highlightTimer.Stop();
        highlights?.Clear();
        ClearHighlights();
        lock (frameLock) active = false;
        autoscroll?.Stop();
        UnwatchAncestors();
        if (!disposed) Native.Notify(source, null);
        if (topLevel is not null) topLevel.ScalingChanged -= ScalingChanged;
        if (topLevel is Window window) window.PropertyChanged -= WindowChanged;
        settle.Cancel();
        topLevel = null;
        SetOccluded(true);
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        lock (live) live.Remove(this);
        lock (frameLock)
        {
            if (disposed) return;
            disposed = true;
            fileHover?.Dispose();
            highlights?.Dispose();
            highlightTimer.Stop();
            autoscroll?.Stop();
            reclaimTimer.Stop();
            dropTimer.Stop();
            active = false;
            Native.Stop(source);
            Native.Release(source);
            source = 0;
        }
        if (topLevel is not null) topLevel.ScalingChanged -= ScalingChanged;
        if (topLevel is Window window) window.PropertyChanged -= WindowChanged;
        settle.Cancel();
        topLevel = null;
        settle.Dispose();
        terminal.Dispose();
        ready.TrySetCanceled();
        GC.KeepAlive(frameReady);
    }
}