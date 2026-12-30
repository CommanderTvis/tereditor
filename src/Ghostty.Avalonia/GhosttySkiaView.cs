using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

using SkiaSharp;

namespace Ghostty.Avalonia;

/// <summary>A terminal grid size in cells.</summary>
public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>
/// A terminal drawn by Avalonia's Skia renderer over libghostty-vt. Ghostty parses output and keeps the
/// screen, scrollback, modes and selection; this control draws cells, shapes text with the system fonts and
/// encodes keyboard, mouse, focus and paste input. It runs no process: feed output with <see cref="Write"/>
/// and send <see cref="Input"/> to the program, telling it about <see cref="GridResized"/>.
/// Use it from the UI thread, except <see cref="Write"/>, which parses on whatever thread calls it.
/// </summary>
public sealed partial class GhosttySkiaView : Control, IDisposable
{
    private readonly Vt vt;
    private readonly DispatcherTimer blink = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private CellFonts? fonts;
    private (SKTypeface? Typeface, string Family, double Size, double Scale) fontKey;
    private TerminalColors colors = TerminalColors.Default;
    private readonly TerminalFramebuffer framebuffer = new();
    private TerminalRowPicture[] rows = [];
    private (CellFonts? Fonts, TerminalColors Colors, Size Size, Thickness Padding) rowLayout;
    internal int RowsRecorded { get; private set; }
    /// <summary>Renders that kept the previous rows while new lines' underlines resolved, for checks.</summary>
    internal int HeldFrames { get; private set; }
    /// <summary>Failed-command badges the latest render drew, for checks.</summary>
    internal int BadgesDrawn { get; private set; }
    internal bool IsGpuBacked => framebuffer.IsGpuBacked;

    // A terminal nobody sees owns no pixels: once it has been hidden (or detached, or its window minimised) for this long its
    // framebuffer surface goes back, and the next draw repaints every row from the retained row pictures. The terminal state
    // stays in libghostty-vt and keeps parsing output meanwhile.
    internal static readonly TimeSpan DefaultReleaseDelay = TimeSpan.FromSeconds(5);
    private readonly Timer releaseTimer;
    private TimeSpan releaseDelay = DefaultReleaseDelay;
    private bool releaseRunning;
    internal TimeSpan ReleaseDelay { get => releaseDelay; set { releaseDelay = value; if (releaseRunning) StartRelease(); } }
    private void StartRelease() { releaseRunning = true; releaseTimer.Change(releaseDelay, releaseDelay); }
    private void StopRelease() { releaseRunning = false; releaseTimer.Change(Timeout.Infinite, Timeout.Infinite); }
    /// <summary>Whether this view holds a framebuffer surface now.</summary>
    internal bool HoldsSurface => framebuffer.HoldsSurface;
    /// <summary>Framebuffer surfaces alive in the process, and their pixel bytes.</summary>
    public static int LiveSurfaceCount => TerminalFramebuffer.LiveSurfaces;
    public static long LiveSurfaceBytes => TerminalFramebuffer.LiveBytes;
    /// <summary>10 MB of screen and history for each terminal.</summary>
    public const int DefaultScrollbackBytes = 10_000_000;
    private bool stale = true, snapshotNeeded = true, cursorOn = true;
    private volatile bool disposed;
    private Frame last;
    private readonly bool batchAscii = OperatingSystem.IsBrowser();

    /// <param name="scrollbackBytes">The most the screen and history may take, as Ghostty's scrollback-limit counts it.</param>
    public GhosttySkiaView(int scrollbackBytes = DefaultScrollbackBytes)
    {
        Focusable = true;
        ClipToBounds = true;
        releaseTimer = new(_ => Dispatcher.UIThread.Post(ReleaseIfHidden), null, Timeout.Infinite, Timeout.Infinite);
        Cursor = new Cursor(StandardCursorType.Ibeam);
        vt = new Vt(Size.Columns, Size.Rows, scrollbackBytes, Reply, OperatingSystem.IsMacOS() ? null : text => OnUi(() => _ = CopyAsync(text)));
        vt.SetColors(colors);
        if (OperatingSystem.IsBrowser()) OptionAsAlt = MacKeyboard;
        settle = new(InvalidateArrange);
        blink.Tick += (_, _) => { cursorOn = !cursorOn; Redraw(snapshot: false); };
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = InputMethod, RoutingStrategies.Bubble);
        SoftKeyboard(false);
        // A soft keyboard types what its keys say: no sentence capitals, and no suggestions rewriting the command line.
        TextInputOptions.SetMultiline(this, true);
        TextInputOptions.SetAutoCapitalization(this, false);
        TextInputOptions.SetShowSuggestions(this, false);
    }

    /// <summary>Bytes for the program: typed keys, encoded mouse and paste input, and replies to terminal queries.</summary>
    public event EventHandler<ReadOnlyMemory<byte>>? Input;
    /// <summary>The grid changed size to fit the control; resize the program's terminal to match.</summary>
    public event EventHandler<TerminalSize>? GridResized;

    public TerminalSize Size { get; private set; } = new(80, 24);

    /// <summary>
    /// A grid decided elsewhere, such as by the program's other viewer: the control then measures to exactly
    /// that many cells instead of fitting its grid to the space it is given. Null fits, the default.
    /// </summary>
    public TerminalSize? FixedGrid { get; set { field = value; Relayout(); } }

    /// <summary>A caller-owned grid face used for every style; null uses <see cref="FontFamily"/>. Characters it lacks fall back to system fonts.</summary>
    public SKTypeface? Typeface
    {
        get;
        set { field = value; fonts?.Dispose(); fonts = null; Relayout(); }
    }

    /// <summary>The system font family of the grid, and the family fallback matching prefers.</summary>
    public string FontFamily
    {
        get;
        set { field = value; fonts?.Dispose(); fonts = null; Relayout(); }
    } = OperatingSystem.IsMacOS() ? "Menlo" : OperatingSystem.IsWindows() ? "Cascadia Mono" : "DejaVu Sans Mono";

    public double FontSize
    {
        get;
        set { field = value; fonts?.Dispose(); fonts = null; Relayout(); }
    } = 13;

    /// <summary>Space between the control's edge and the grid.</summary>
    public Thickness Padding { get; set { field = value; Relayout(); } } = new(4);

    public TerminalColors Colors
    {
        get => colors;
        set { colors = value; vt.SetColors(value); Redraw(); }
    }

    /// <summary>Whether Option sends Alt-modified keys here even when <see cref="TerminalKeyboard.OptionAsAlt"/> is off (the browser has no composition).</summary>
    public bool OptionAsAlt { get; set; }

    /// <summary>When set, pasting an image saves it there as PNG and pastes its shell-quoted path.</summary>
    public string? ClipboardImageDirectory { get; set; }

    /// <summary>Stores pasted PNG bytes on a remote host and returns their shell-visible path.</summary>
    public Func<ReadOnlyMemory<byte>, Task<string>>? SaveClipboardImage { get; set; }

    /// <summary>Raised when clipboard access fails, for example while saving a pasted image.</summary>
    public event EventHandler<Exception>? OperationFailed;

    /// <summary>The number of frames recorded since creation.</summary>
    public int Frames { get; private set; }

    /// <summary>Whether the viewport shows the newest output rather than scrollback.</summary>
    public bool IsAtBottom => last.ScrollOffset + last.ScrollLength >= last.ScrollTotal;

    /// <summary>
    /// Feeds program output to the terminal. It may be called from any one thread at a time, so output is parsed off the
    /// UI thread; <see cref="Input"/> then raises its replies on that thread.
    /// </summary>
    public void Write(ReadOnlySpan<byte> output)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (output.IsEmpty) return;
        vt.Write(output);
        if (Dispatcher.UIThread.CheckAccess()) Redraw();
        // One redraw is queued at a time, however fast the output comes.
        else if (Interlocked.Exchange(ref redrawQueued, 1) == 0)
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref redrawQueued, 0);
                if (!disposed) Redraw();
            }, DispatcherPriority.Background);
    }

    private int redrawQueued;

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    /// <summary>The screen and scrollback as plain text.</summary>
    public string ReadScreen() => vt.ScreenText();

    /// <summary>
    /// The visible rows as text, one line per row, without scrollback; with <paramref name="omitFaint"/> the cells drawn
    /// faint are blanked, which is how agents draw placeholders and suggestions in their input line. An inverse cell directly before a faint one is
    /// the agent's own cursor on the placeholder's first glyph and is blanked with it.
    /// </summary>
    public unsafe string ReadViewport(bool omitFaint)
    {
        if (!vt.Snapshot(out var frame)) return "";
        var builder = new System.Text.StringBuilder();
        for (var y = 0; y < frame.Rows; y++)
        {
            var line = new System.Text.StringBuilder();
            for (var x = 0; x < frame.Columns; x++)
            {
                var cell = frame.Cells[y * frame.Columns + x];
                if (cell.Wide is 2 or 3) continue;
                // Agents draw their own cursor as an inverse cell on the placeholder's first glyph, the rest of it faint.
                var cursorOverHint = omitFaint && (cell.Flags & CellFlags.Inverse) != 0 && x + 1 < frame.Columns &&
                    (frame.Cells[y * frame.Columns + x + 1].Flags & CellFlags.Faint) != 0 && frame.Cells[y * frame.Columns + x + 1].Length > 0;
                if (cell.Length == 0 || (omitFaint && ((cell.Flags & CellFlags.Faint) != 0 || cursorOverHint)) || (cell.Flags & CellFlags.Invisible) != 0) { line.Append(' '); continue; }
                line.Append(CellFonts.Grapheme(new ReadOnlySpan<uint>(frame.Text + cell.Text, cell.Length)));
            }
            builder.Append(line.ToString().TrimEnd()).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>Shift+Enter sends ESC CR, the newline agents read, unless the program negotiated a keyboard protocol.</summary>
    public bool AgentNewline { get; set; }
    public string SelectedText => vt.SelectionText();
    public void SelectAll() { vt.SelectAll(); Redraw(); }

    private readonly TerminalImages images = new();
    private DispatcherTimer? animation;
    /// <summary>Images with a Skia copy now, and their pixel bytes, for checks.</summary>
    internal (int Count, long Bytes) ImageCopies => (images.Count, images.Bytes);

    private int[] failedRows = [];
    // The failed rows of the rows last presented: a held frame shows the old rows, so it shows their badges.
    private int[] presentedFailed = [];

    /// <summary>Viewport rows whose command exited non-zero (OSC 133 D), badged in the left padding.</summary>
    public IReadOnlyList<int> FailedCommandRows => failedRows;

    /// <summary>Scrolls the previous (negative) or next prompt to the top of the view, as Ghostty's jump_to_prompt does.</summary>
    public bool JumpToPrompt(int delta)
    {
        if (disposed || !vt.JumpToPrompt(delta)) return false;
        Redraw();
        return true;
    }

    public void FocusTerminal() => Focus();

    private void Reply(ReadOnlySpan<byte> data) => Input?.Invoke(this, data.ToArray());
    /// <summary>User input, excluding automatic terminal-query replies.</summary>
    public event EventHandler? UserInput;
    private void Send(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        UserInput?.Invoke(this, EventArgs.Empty);
        Input?.Invoke(this, data.ToArray());
    }

    private void Redraw(bool snapshot = true)
    {
        stale = true;
        snapshotNeeded |= snapshot;
        InvalidateVisual();
    }

    private void Relayout()
    {
        stale = true;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private CellFonts Fonts()
    {
        var scale = PixelScale.Of(this);
        if (fonts is not null && fontKey == (Typeface, FontFamily, FontSize, scale)) return fonts;
        fonts?.Dispose();
        fontKey = (Typeface, FontFamily, FontSize, scale);
        return fonts = new CellFonts(Typeface, FontFamily, FontSize, scale);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var cells = Fonts();
        if (FixedGrid is { } grid)
            return new Size(grid.Columns * cells.CellWidth + Padding.Left + Padding.Right, grid.Rows * cells.CellHeight + Padding.Top + Padding.Bottom);
        double width = double.IsInfinity(availableSize.Width) ? 80 * cells.CellWidth + Padding.Left + Padding.Right : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 24 * cells.CellHeight + Padding.Top + Padding.Bottom : availableSize.Height;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cells = Fonts();
        var scale = fontKey.Scale;
        var size = FixedGrid ?? new TerminalSize(
            Math.Max(1, (int)((finalSize.Width - Padding.Left - Padding.Right) / cells.CellWidth)),
            Math.Max(1, (int)((finalSize.Height - Padding.Top - Padding.Bottom) / cells.CellHeight)));
        var pixels = (Width: (int)Math.Round(cells.CellWidth * scale), Height: (int)Math.Round(cells.CellHeight * scale));
        // A drag resizes the control many times: keep the grid (and the program's terminal) until the size settles.
        if (FixedGrid is null && pixels == cellPixels && size != Size && settle.Hold(size)) return finalSize;
        if (FixedGrid is not null || size == Size) settle.Cancel();
        settle.Applied();
        if (size != Size || pixels != cellPixels)
        {
            var resized = size != Size;
            Size = size; cellPixels = pixels;
            vt.Resize(size.Columns, size.Rows, pixels.Width, pixels.Height);
            Redraw();
            if (resized) GridResized?.Invoke(this, size);
            else CellSizeChanged?.Invoke(this, EventArgs.Empty);
        }
        return finalSize;
    }

    private (int Width, int Height) cellPixels;

    /// <summary>The grid's size in pixels, which the program learns with the grid: the window size it reads to size images.</summary>
    public (int Width, int Height) PixelSize => (Size.Columns * cellPixels.Width, Size.Rows * cellPixels.Height);

    /// <summary>Raised when a font size or scale change moves the pixel size and the grid stays.</summary>
    public event EventHandler? CellSizeChanged;
    private readonly ResizeSettle<TerminalSize> settle;
    private TopLevel? stateWatched;

    /// <summary>How long the control size must hold still before the grid follows it; null restores the default.</summary>
    internal TimeSpan? ResizeQuiet { set => settle.Quiet = value ?? ResizeSettle<TerminalSize>.DefaultQuiet; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window window) { stateWatched = window; window.PropertyChanged += WindowChanged; }
        StartRelease();
    }

    // Ticks while attached (an ancestor hidden or a minimised window raises no event on this view) and, once detached, until
    // the surface is given back.
    private void ReleaseIfHidden()
    {
        if (disposed) return;
        var attached = TopLevel.GetTopLevel(this) is not null;
        var hidden = !attached || !IsEffectivelyVisible || stateWatched is Window { WindowState: WindowState.Minimized };
        if (!hidden) return;
        if (framebuffer.HoldsSurface && framebuffer.IdleFor >= ReleaseDelay) framebuffer.Release();
        if (!attached && !framebuffer.HoldsSurface) StopRelease();
    }

    // Maximize and full screen are single jumps, not a gesture.
    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty) settle.ApplyNext();
    }

    public override void Render(DrawingContext context)
    {
        BadgesDrawn = 0;
        if (disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var cells = Fonts();
        if (stale || rowLayout != (cells, colors, Bounds.Size, Padding))
        {
            var frame = last;
            // A playing animation moves to its frame for now before the snapshot reads it.
            var next = snapshotNeeded && images.Placements.Length > 0 ? vt.Animate(Environment.TickCount64) : null;
            if (snapshotNeeded && !vt.Snapshot(out frame, images))
            {
                // A clipboard prompt holds the terminal: keep showing the rows there are.
                if (rows.Length > 0 && rows.All(row => row is not null)) context.Custom(new RowOperation(new Rect(Bounds.Size), rows, framebuffer, fontKey.Scale));
                return;
            }
            // The first snapshot that shows an image starts its clock.
            if (snapshotNeeded && next is null && images.Placements.Length > 0) next = vt.Animate(Environment.TickCount64);
            Schedule(next);
            if (snapshotNeeded) failedRows = [.. vt.FailedRows().ToArray().Select(row => (int)row)];
            UpdateBlink(frame);
            var invalidate = rowLayout != (cells, colors, Bounds.Size, Padding);
            // Keep presenting the previous rows while new lines' underlines resolve; the next render snapshots again.
            if (UpdateLinks(frame) && !invalidate && rows.Length == frame.Rows && rows.All(row => row is not null))
            {
                last = frame;
                HeldFrames++;
                context.Custom(new RowOperation(new Rect(Bounds.Size), rows, framebuffer, fontKey.Scale));
                DrawFailedBadges(context, cells);
                return;
            }
            rowLayout = (cells, colors, Bounds.Size, Padding);
            if (rows.Length != frame.Rows)
            {
                foreach (var row in rows) row.Release();
                rows = new TerminalRowPicture[frame.Rows];
                invalidate = true;
            }
            for (var y = 0; y < rows.Length; y++)
            {
                var cursor = frame.CursorVisible != 0 && frame.CursorY == y;
                var appearance = new RowAppearance(frame.Background, frame.Foreground,
                    cursor ? frame.CursorX : -1, cursor ? frame.CursorColor : 0,
                    cursor ? frame.CursorStyle : (byte)0, cursor && cursorOn, cursor && IsKeyboardFocusWithin,
                    cursor ? preedit : "", ImageSignature(y, cells));
                if (!invalidate && rows[y].Matches(frame, y, appearance)) continue;
                var recorded = new TerminalRowPicture(frame, y, appearance, Record(frame, cells,
                    (float)Bounds.Width, (float)Bounds.Height, y));
                rows[y]?.Release();
                rows[y] = recorded;
                RowsRecorded++;
            }
            last = frame;
            presentedFailed = failedRows;
            snapshotNeeded = false;
            stale = false;
            Frames++;
        }
        context.Custom(new RowOperation(new Rect(Bounds.Size), rows, framebuffer, fontKey.Scale));
        DrawFailedBadges(context, cells);
    }

    // Failed-command badges in the left padding, beside the command line of each command that exited non-zero.
    // Every presented frame draws them, held ones included, or they would vanish while underlines resolve.
    private void DrawFailedBadges(DrawingContext context, CellFonts cells)
    {
        BadgesDrawn = presentedFailed.Length;
        if (presentedFailed.Length == 0) return;
        var brush = new SolidColorBrush(colors.Ansi.Count > 1 ? colors.Ansi[1] : global::Avalonia.Media.Colors.IndianRed);
        foreach (var row in presentedFailed)
            context.FillRectangle(brush, new Rect(0, Padding.Top + (row + 0.15) * cells.CellHeight, Math.Min(3, Math.Max(1, Padding.Left - 1)), cells.CellHeight * 0.7), 1);
    }

    private void Schedule(TimeSpan? delay)
    {
        if (delay is not { } wait) { animation?.Stop(); return; }
        if (animation is null)
        {
            animation = new DispatcherTimer();
            // A tick that draws nothing (the terminal is hidden) does not rearm it.
            animation.Tick += (_, _) => { animation.Stop(); Redraw(); };
        }
        // No faster than a 120 Hz display shows.
        animation.Interval = TimeSpan.FromMilliseconds(Math.Max(8, wait.TotalMilliseconds));
        animation.Start();
    }

    // Where an image lands, in view coordinates.
    private SKRect ImageBounds(ImagePlacement image, CellFonts cells)
    {
        var scale = (float)fontKey.Scale;
        var left = (float)Padding.Left + image.Column * cells.CellWidth + image.OffsetX / scale;
        var top = (float)Padding.Top + image.Row * cells.CellHeight + image.OffsetY / scale;
        return SKRect.Create(left, top, image.Width / scale, image.Height / scale);
    }

    // What a row shows of the images, so that it is recorded again when that changes.
    private int ImageSignature(int row, CellFonts cells)
    {
        var top = (float)Padding.Top + row * cells.CellHeight;
        var hash = new HashCode();
        foreach (var image in images.Placements)
        {
            var bounds = ImageBounds(image, cells);
            if (bounds.Top < top + cells.CellHeight && bounds.Bottom > top) hash.Add(image);
        }
        return images.Placements.Length == 0 ? 0 : hash.ToHashCode();
    }

    // The row's clip cuts each image to the part that falls on it.
    private void DrawImages(SKCanvas canvas, CellFonts cells, ImageLayer layer)
    {
        foreach (var placement in images.Placements)
        {
            if (placement.Layer != layer || images[placement.Id, placement.Generation] is not { } image) continue;
            var source = SKRect.Create(placement.SourceX, placement.SourceY, placement.SourceWidth, placement.SourceHeight);
            canvas.DrawImage(image, source, ImageBounds(placement, cells), new SKSamplingOptions(SKFilterMode.Linear), null);
        }
    }

    private void UpdateBlink(Frame frame)
    {
        var blinking = IsKeyboardFocusWithin && frame.CursorVisible != 0 && frame.CursorBlinking != 0;
        if (blinking == blink.IsEnabled) return;
        if (blinking) blink.Start(); else { blink.Stop(); cursorOn = true; }
    }

    private unsafe SKPicture Record(Frame frame, CellFonts cells, float width, float height, int row)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, width, height));
        var background = Background(frame);

        float left = (float)Padding.Left, top = (float)Padding.Top, cw = cells.CellWidth, ch = cells.CellHeight;
        using var fill = new SKPaint { Style = SKPaintStyle.Fill };
        using var text = new SKPaint { IsAntialias = true };
        var cursorCell = frame.CursorVisible != 0 && (cursorOn || !IsKeyboardFocusWithin)
            ? frame.CursorY * frame.Columns + frame.CursorX - (frame.CursorWideTail != 0 ? 1 : 0) : -1;
        var focused = IsKeyboardFocusWithin;
        var blockCursor = cursorCell >= 0 && focused && frame.CursorStyle == 1;
        var cursorColor = frame.CursorColor >> 24 != 0 ? new SKColor(frame.CursorColor) : colors.Cursor is { } c ? c.ToSKColor() : new SKColor(frame.Foreground);
        var clip = new SKRect(0, row == 0 ? 0 : top + row * ch, width,
            row == frame.Rows - 1 ? height : top + (row + 1) * ch);
        canvas.ClipRect(clip);
        fill.Color = background;
        fill.BlendMode = SKBlendMode.Src;
        canvas.DrawRect(clip, fill);
        fill.BlendMode = SKBlendMode.SrcOver;
        var y = row;
        var rowTop = top + y * ch;
        DrawImages(canvas, cells, ImageLayer.BelowBackground);
        if (batchAscii && images.Placements.Length == 0 && DrawAsciiRow(canvas, fill, text, frame, cells, width, height, row, cursorCell)) return recorder.EndRecording();
        // Backgrounds first, merged into runs, so wide glyphs and overhangs are not clipped by later cells.
        for (var x = 0; x < frame.Columns;)
        {
            var (_, bg) = Resolve(frame, frame.Cells[y * frame.Columns + x]);
            var end = x + 1;
            while (end < frame.Columns && Resolve(frame, frame.Cells[y * frame.Columns + end]).Background == bg) end++;
            if (bg != background)
            {
                fill.Color = bg;
                // Cells on the grid's edges extend their background into the padding, as Ghostty does.
                canvas.DrawRect(new SKRect(x == 0 ? 0 : left + x * cw, y == 0 ? 0 : rowTop,
                    end == frame.Columns ? width : left + end * cw, y == frame.Rows - 1 ? height : rowTop + ch), fill);
            }
            x = end;
        }
        DrawImages(canvas, cells, ImageLayer.BelowText);
        var drawnThrough = -1;
        // A ligature breaks at the cursor, as in Ghostty, and stays broken while the cursor blinks off.
        var shapingBreak = frame.CursorVisible != 0 ? frame.CursorY * frame.Columns + frame.CursorX : -1;
        for (var x = 0; x < frame.Columns; x++)
        {
            var index = y * frame.Columns + x;
            var cell = frame.Cells[index];
            if (cell.Wide == 2 || cell.Wide == 3) continue;
            var span = cell.Wide == 1 ? 2 : 1;
            var (fg, bg) = Resolve(frame, cell);
            var bounds = new SKRect(left + x * cw, rowTop, left + (x + span) * cw, rowTop + ch);
            if (index == cursorCell && blockCursor)
            {
                fill.Color = cursorColor;
                canvas.DrawRect(bounds, fill);
                fg = colors.Cursor is null && frame.CursorColor >> 24 == 0 ? bg : Contrast(background, cursorColor);
            }
            // U+10EEEE marks a cell a Kitty image shows through; it has no glyph of its own.
            if (x > drawnThrough && cell.Length > 0 && (cell.Flags & CellFlags.Invisible) == 0 && frame.Text[cell.Text] != 0x10EEEE)
            {
                var grapheme = new ReadOnlySpan<uint>(frame.Text + cell.Text, cell.Length);
                if (cell.Length != 1 || !BoxDrawing.Draw(canvas, (int)grapheme[0], bounds, fg, cells.LineThickness))
                {
                    var bold = (cell.Flags & CellFlags.Bold) != 0;
                    var italic = (cell.Flags & CellFlags.Italic) != 0;
                    SKTextBlob? blob;
                    // A word of ASCII is shaped as one run; spaces end it, which also lets words share cached blobs.
                    if (span == 1 && cell.Length == 1 && grapheme[0] is > 32 and <= 126 && index != shapingBreak)
                    {
                        var end = x + 1;
                        while (end < frame.Columns)
                        {
                            var next = frame.Cells[y * frame.Columns + end];
                            if (next.Length != 1 || next.Wide != 0 || next.Flags != cell.Flags ||
                                frame.Text[next.Text] is <= 32 or > 126 || Resolve(frame, next).Foreground != fg ||
                                y * frame.Columns + end == shapingBreak) break;
                            end++;
                        }
                        if (end == x + 1) blob = cells.AsciiBlob((char)grapheme[0], bold, italic);
                        else
                        {
                            var chars = new char[end - x];
                            for (var i = x; i < end; i++) chars[i - x] = (char)frame.Text[frame.Cells[y * frame.Columns + i].Text];
                            blob = cells.Blob(new string(chars), bold, italic, 1, asciiRun: true);
                        }
                        drawnThrough = end - 1;
                    }
                    else blob = cells.Blob(CellFonts.Grapheme(grapheme), bold, italic, span);
                    text.Color = fg;
                    if (blob is not null) canvas.DrawText(blob, bounds.Left, rowTop + cells.Baseline, text);
                }
            }
            if (linkCells.Contains(index) && cell.Underline == 0) cell.Underline = 1;
            Decorate(canvas, cell, fg, bounds, cells);
            if (index == cursorCell && !blockCursor) DrawCursor(canvas, frame.CursorStyle, focused, bounds, cursorColor, cells);
        }
        DrawImages(canvas, cells, ImageLayer.AboveText);
        if (preedit.Length > 0 && frame.CursorVisible != 0 && frame.CursorY == row) DrawPreedit(canvas, frame, cells, background);
        return recorder.EndRecording();
    }

    private unsafe bool DrawAsciiRow(SKCanvas canvas, SKPaint fill, SKPaint paint, Frame frame, CellFonts fonts,
        float width, float height, int row, int cursorCell)
    {
        if (colors.MinimumContrast > 1 || cursorCell >= 0 && cursorCell / frame.Columns == row ||
            preedit.Length > 0 && frame.CursorY == row) return false;
        var metrics = new RowMetrics
        {
            Left = (float)Padding.Left,
            Top = (float)Padding.Top,
            CellWidth = fonts.CellWidth,
            CellHeight = fonts.CellHeight,
            Baseline = fonts.Baseline,
            Width = width,
            Height = height,
            Row = row
        };
        int drawn;
        fixed (nint* blobs = fonts.AsciiHandles)
            drawn = NativeTextBatch.Draw(canvas.Handle, fill.Handle, paint.Handle, &frame, blobs, &metrics);
        GC.KeepAlive(fonts);
        GC.KeepAlive(canvas);
        GC.KeepAlive(fill);
        GC.KeepAlive(paint);
        return drawn != 0;
    }

    // Composition text from an input method, underlined at the cursor until it is committed.
    private void DrawPreedit(SKCanvas canvas, Frame frame, CellFonts cells, SKColor background)
    {
        var font = cells.Regular;
        var width = Math.Max(cells.CellWidth, font.MeasureText(preedit));
        var x = (float)Padding.Left + frame.CursorX * cells.CellWidth;
        var y = (float)Padding.Top + frame.CursorY * cells.CellHeight;
        using var paint = new SKPaint { Color = background, IsAntialias = true };
        canvas.DrawRect(x, y, width, cells.CellHeight, paint);
        paint.Color = new SKColor(frame.Foreground);
        canvas.DrawText(preedit, x, y + cells.Baseline, SKTextAlign.Left, font, paint);
        canvas.DrawRect(x, y + cells.UnderlinePosition, width, cells.LineThickness, paint);
    }

    private static void Decorate(SKCanvas canvas, Cell cell, SKColor foreground, SKRect bounds, CellFonts cells)
    {
        if (cell.Underline == 0 && (cell.Flags & (CellFlags.Strikethrough | CellFlags.Overline)) == 0) return;
        var thickness = cells.LineThickness;
        using var paint = new SKPaint { Color = cell.UnderlineColor >> 24 != 0 ? new SKColor(cell.UnderlineColor) : foreground, StrokeWidth = thickness, IsAntialias = true, Style = SKPaintStyle.Stroke };
        var y = bounds.Top + cells.UnderlinePosition;
        switch (cell.Underline)
        {
            case 1: canvas.DrawLine(bounds.Left, y, bounds.Right, y, paint); break;
            case 2:
                canvas.DrawLine(bounds.Left, y - thickness, bounds.Right, y - thickness, paint);
                canvas.DrawLine(bounds.Left, y + thickness, bounds.Right, y + thickness, paint);
                break;
            case 3:
                using (var builder = new SKPathBuilder())
                {
                    var amplitude = thickness * 1.5f; var step = bounds.Width / 2;
                    builder.MoveTo(bounds.Left, y);
                    for (var i = 0; i < 2; i++)
                        builder.QuadTo(bounds.Left + step * (i + 0.5f), y + (i == 0 ? -amplitude : amplitude), bounds.Left + step * (i + 1), y);
                    using var wave = builder.Detach();
                    canvas.DrawPath(wave, paint);
                }
                break;
            case 4 or 5:
                using (var effect = SKPathEffect.CreateDash(cell.Underline == 4 ? [thickness, thickness * 2] : [thickness * 3, thickness * 2], 0))
                {
                    paint.PathEffect = effect;
                    canvas.DrawLine(bounds.Left, y, bounds.Right, y, paint);
                }
                break;
        }
        paint.Color = foreground; paint.PathEffect = null;
        if ((cell.Flags & CellFlags.Strikethrough) != 0) canvas.DrawLine(bounds.Left, bounds.Top + cells.StrikePosition, bounds.Right, bounds.Top + cells.StrikePosition, paint);
        if ((cell.Flags & CellFlags.Overline) != 0) canvas.DrawLine(bounds.Left, bounds.Top + thickness / 2, bounds.Right, bounds.Top + thickness / 2, paint);
    }

    private static void DrawCursor(SKCanvas canvas, byte style, bool focused, SKRect bounds, SKColor color, CellFonts cells)
    {
        var thickness = Math.Max(cells.LineThickness, 1);
        using var paint = new SKPaint { Color = color, IsAntialias = false };
        // Without focus every cursor shows as a hollow block, as in Ghostty.
        if (!focused || style == 3)
        {
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = thickness;
            canvas.DrawRect(SKRect.Inflate(bounds, -thickness / 2, -thickness / 2), paint);
        }
        else if (style == 0) canvas.DrawRect(bounds.Left, bounds.Top, thickness * 2, bounds.Height, paint);
        else if (style == 2) canvas.DrawRect(bounds.Left, bounds.Bottom - thickness * 2, bounds.Width, thickness * 2, paint);
    }

    private SKColor Background(Frame frame) => new(frame.Background);

    // A cell's drawn colours after defaults, inverse video, selection, faint and the contrast floor.
    private (SKColor Foreground, SKColor Background) Resolve(Frame frame, Cell cell)
    {
        var fg = cell.Foreground >> 24 != 0 ? cell.Foreground : frame.Foreground;
        var bg = cell.Background >> 24 != 0 ? cell.Background : frame.Background;
        if ((cell.Flags & CellFlags.Inverse) != 0) (fg, bg) = (bg, fg);
        if ((cell.Flags & CellFlags.Selected) != 0)
        {
            var selection = colors.SelectionBackground?.ToUInt32() ?? fg;
            fg = colors.SelectionForeground?.ToUInt32() ?? (colors.SelectionBackground is null ? bg : fg);
            bg = selection;
        }
        var foreground = new SKColor(fg);
        var background = new SKColor(bg);
        if (colors.MinimumContrast > 1 && Ratio(foreground, background) < colors.MinimumContrast) foreground = Contrast(background, foreground);
        if ((cell.Flags & CellFlags.Faint) != 0) foreground = foreground.WithAlpha(0x80);
        return (foreground, background);
    }

    // The better of black and white against the background, keeping the colour when it already reads.
    private static SKColor Contrast(SKColor background, SKColor preferred) =>
        Ratio(preferred, background) >= 3 ? preferred : Ratio(SKColors.White, background) >= Ratio(SKColors.Black, background) ? SKColors.White : SKColors.Black;

    private static double Ratio(SKColor a, SKColor b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        static double Luminance(SKColor c) => 0.2126 * Channel(c.Red) + 0.7152 * Channel(c.Green) + 0.0722 * Channel(c.Blue);
        static double Channel(byte value) => value / 255.0 is var v && v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsKeyboardFocusWithinProperty) Redraw(snapshot: false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (stateWatched is Window window) window.PropertyChanged -= WindowChanged;
        stateWatched = null;
        StartRelease();
        blink.Stop();
        autoscroll?.Stop();
        highlights?.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        fileHover?.Dispose();
        highlights?.Dispose();
        blink.Stop();
        autoscroll?.Stop();
        StopRelease();
        settle.Dispose();
        vt.Dispose();
        animation?.Stop();
        images.Dispose();
        fonts?.Dispose();
        foreach (var row in rows) row.Release();
        rows = [];
        framebuffer.Dispose();
        releaseTimer.Dispose();
    }

    private sealed class RowOperation : ICustomDrawOperation
    {
        private TerminalRowPicture[] rows;
        private readonly TerminalFramebuffer framebuffer;
        private readonly double scale;
        internal RowOperation(Rect bounds, TerminalRowPicture[] rows, TerminalFramebuffer framebuffer, double scale)
        {
            Bounds = bounds; this.rows = [.. rows]; this.framebuffer = framebuffer; this.scale = scale;
            foreach (var row in this.rows) row.Retain();
        }
        public Rect Bounds { get; }
        public bool HitTest(Point point) => Bounds.Contains(point);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose()
        {
            foreach (var row in rows) row.Release();
            rows = [];
        }
        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            framebuffer.Draw(lease.SkCanvas, lease.GrContext, Bounds, scale, rows);
        }
    }
}