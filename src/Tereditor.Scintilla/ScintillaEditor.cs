using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

using SkiaSharp;

namespace Tereditor.Scintilla;

/// <summary>Base paragraph direction for bidirectional text; automatic uses each line's first strong character.</summary>
public enum ScintillaTextDirection { LeftToRight, RightToLeft, Auto }

/// <summary>
/// Editor colours; the selection foreground keeps each style's colour when null, the caret takes the
/// foreground when null, and the caret's line is highlighted only when <see cref="CurrentLine"/> is set.
/// </summary>
public sealed record ScintillaColors(Color Foreground, Color Background, Color LineNumbers, Color Selection, Color? SelectionForeground = null)
{
    public Color? Caret { get; init; }
    public Color? CurrentLine { get; init; }
    public static ScintillaColors Light { get; } = new(Colors.Black, Colors.White, Colors.Gray, Color.FromRgb(0xb4, 0xd5, 0xfe));
}

public sealed partial class ScintillaEditor : Control, IDisposable
{
    // System fonts are shared process-wide and never disposed.
    private static readonly SKTypeface DefaultTypeface = SKTypeface.FromFamilyName(OperatingSystem.IsAndroid() ? "monospace" : OperatingSystem.IsWindows() ? "Cascadia Mono" : "Menlo");
    /// <summary>Whether the editor runs on this platform; it is fully managed, so always true.</summary>
    public static bool IsSupported => true;
    private readonly ScintillaDocument document;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer idle;
    private readonly DispatcherTimer magnifyEnd;
    private double magnifyStart, magnifyScale;
    private readonly InputClient inputClient;
    private bool disposed;
    private ScintillaColors colors = ScintillaColors.Light;
    private ScintillaColors? appliedColors;
    private double appliedSize = DefaultTextSize, appliedSpacing = DefaultLineSpacing;
    private static nint NumberMargin(double size) => (nint)Math.Round(48 * size / DefaultTextSize);
    private void TextSized() => InvalidateVisual();
    private ScintillaTextDirection direction;
    private nint revision;
    private readonly nint defaultRightMargin;
    // Replaced recordings are left to the finalizer: the compositor may still be replaying them.
    private SKPicture? picture;
    private Size pictureSize;
    internal int Recordings { get; private set; }
    private double wrapWidth = double.PositiveInfinity;
    private double? ownTextSize;
    private bool wrapToPane;
    public event EventHandler? TextChanged;
    /// <summary>Raised when the selection or caret moves, by input or by an edit; read <see cref="Selection"/> for the range.</summary>
    public event EventHandler? SelectionChanged;
    private (nint Start, nint End) reportedSelection;
    public event EventHandler<Exception>? OperationFailed;
    /// <summary>Raised once before the native document is released, so integrations can cancel pending work.</summary>
    public event EventHandler? Disposed;

    /// <summary>Reports a failure from an editor integration without changing the document.</summary>
    public void ReportOperationFailure(Exception error) => OperationFailed?.Invoke(this, error);

    /// <summary>Creates an editor; the caller keeps ownership of <paramref name="typeface"/>, which defaults to Menlo (the system monospace font on Android).</summary>
    public ScintillaEditor(string text = "", SKTypeface? typeface = null)
    {
        diagnosticHoverTimer.Tick += ShowDiagnosticHover;
        languageHoverTimer.Tick += ShowLanguageHover;
        ScrollChanged += (_, _) => { HideDiagnosticHover(); HideLanguageHover(); };

        Focusable = true; ClipToBounds = true; Cursor = new Cursor(StandardCursorType.Ibeam);
        document = new(text, typeface ?? DefaultTypeface);
        HideDiagnosticHover(); HideLanguageHover(); diagnosticMessages = [];
        revision = document.Revision;
        defaultRightMargin = document.Send(ScintillaMessage.GetMarginRight);
        inputClient = new(this);
        // A soft keyboard appears with the input client, so a read-only editor offers none where there is one.
        SoftKeyboard(false);
        TextInputMethodClientRequested += (_, e) => { if (!OperatingSystem.IsAndroid() || !IsReadOnly) { e.Client = inputClient; e.Handled = true; } };
        TextInputOptions.SetMultiline(this, true);
        TextInputOptions.SetShowSuggestions(this, false);
        GestureRecognizers.Add(new TouchScroll());
        ScrollGesture += OnTouchScroll;
        // Two fingers size the text of every editor, as they size a page elsewhere on a touch screen.
        GestureRecognizers.Add(new PinchGestureRecognizer());
        var pinched = 0d;
        AddHandler(PinchEvent, (_, e) => { if (!ZoomsItself) return; if (!ZoomGestures) { e.Handled = true; return; } if (pinched == 0) pinched = TextSize; tapping = false; TextSize = pinched * e.Scale; e.Handled = true; });
        AddHandler(PinchEndedEvent, (_, _) => { if (pinched == 0) return; pinched = 0; TextSizeChosen?.Invoke(); });
        // A trackpad pinch (macOS magnify) sizes them too, and claims the gesture so the window's page zoom stays put.
        magnifyEnd = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        magnifyEnd.Tick += (_, _) => EndMagnify();
        AddHandler(PointerTouchPadGestureMagnifyEvent, (_, e) => { if (!ZoomsItself) return; if (ZoomGestures) Magnify(e.Delta.X); e.Handled = true; });
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        { if (IsFocused && !disposed) { document.Tick(); InvalidateVisual(); } });
        timer.Stop();
        idle = new DispatcherTimer(TimeSpan.FromMilliseconds(1), DispatcherPriority.Background, (_, _) =>
        {
            if (disposed || !document.Idle()) idle!.Stop();
            UpdateScroll(); InvalidateVisual();
        });
    }

    public string Text
    {
        get => document.Text();
        set { document.SetText(value); Changed(); }
    }
    /// <summary>The document size in UTF-8 bytes, without copying the text.</summary>
    public int ByteLength => checked((int)document.Send(ScintillaMessage.GetLength));
    public bool IsModified => document.Send(ScintillaMessage.GetModify) != 0;
    public int FirstVisibleLine => checked((int)document.Send(ScintillaMessage.GetFirstVisibleLine));
    public bool IsReadOnly
    {
        get => document.Send(ScintillaMessage.GetReadOnly) != 0;
        set { document.Send(ScintillaMessage.SetReadOnly, value ? 1 : 0); InvalidateVisual(); }
    }
    public const double DefaultTextSize = 13, MinimumTextSize = 6, MaximumTextSize = 40;

    /// <summary>The size every editor draws its text at.</summary>
    public static double TextSize
    {
        get;
        set
        {
            value = double.IsFinite(value) ? Math.Clamp(Math.Round(value * 4) / 4, MinimumTextSize, MaximumTextSize) : DefaultTextSize;
            if (field == value) return;
            field = value;
            TextSizeChanged?.Invoke();
        }
    } = DefaultTextSize;

    /// <summary>The size this editor draws at: its own when set, else the shared <see cref="TextSize"/>.</summary>
    private double Size => ownTextSize ?? TextSize;

    /// <summary>
    /// A text size of this editor alone, which leaves the shared <see cref="TextSize"/> and every other editor untouched; null follows the
    /// shared size. A view that scales its own text (a diff) sets it and takes the zoom gestures itself.
    /// </summary>
    public double? OwnTextSize
    {
        get => ownTextSize;
        set
        {
            var next = value is { } size && double.IsFinite(size) ? Math.Clamp(Math.Round(size * 4) / 4, MinimumTextSize, MaximumTextSize) : (double?)null;
            if (ownTextSize == next) return;
            ownTextSize = next; ApplyWrap(Bounds.Width); InvalidateVisual();
        }
    }

    /// <summary>Whether a pinch or Ctrl/Cmd + wheel over this editor sizes the shared text. False leaves them to the view that holds the editor.</summary>
    public bool ZoomsItself { get; set; } = true;

    public const double DefaultLineSpacing = 1, MinimumLineSpacing = 1, MaximumLineSpacing = 2;

    /// <summary>Every editor's row height as a multiple of its font's natural line height, in tenths from 1 to 2.</summary>
    public static double LineSpacing
    {
        get;
        set
        {
            value = double.IsFinite(value) ? Math.Clamp(Math.Round(value * 10) / 10, MinimumLineSpacing, MaximumLineSpacing) : DefaultLineSpacing;
            if (field == value) return;
            field = value;
            TextSizeChanged?.Invoke();
        }
    } = DefaultLineSpacing;

    /// <summary>The typeface this editor draws with; the caller keeps ownership. Changing it keeps text, selection and history.</summary>
    public SKTypeface Typeface
    {
        get => document.Typeface;
        set { ArgumentNullException.ThrowIfNull(value); document.SetTypeface(value); ApplyWrap(Bounds.Width); InvalidateVisual(); }
    }

    /// <summary>Raised when <see cref="TextSize"/> or <see cref="LineSpacing"/> changes, a pinch in progress included.</summary>
    public static event Action? TextSizeChanged;

    /// <summary>
    /// One step of a trackpad pinch. Magnification arrives as deltas with no phases, so a gesture starts at the first
    /// delta after 250ms of quiet: the size is captured there and the accumulated scale applies against it, so steps
    /// never compound, and the scale is bounded so pinching back from a limit responds at once.
    /// </summary>
    public void Magnify(double delta)
    {
        if (!double.IsFinite(delta) || disposed) return;
        if (magnifyStart == 0) { magnifyStart = TextSize; magnifyScale = 1; }
        magnifyScale = Math.Clamp(magnifyScale + delta, MinimumTextSize / magnifyStart, MaximumTextSize / magnifyStart);
        tapping = false;
        TextSize = magnifyStart * magnifyScale;
        magnifyEnd.Stop(); magnifyEnd.Start();
    }

    private void EndMagnify()
    {
        magnifyEnd.Stop();
        if (magnifyStart == 0) return;
        magnifyStart = 0;
        TextSizeChosen?.Invoke();
    }

    /// <summary>Raised when a pinch settles on a size, for whoever remembers it.</summary>
    public static event Action? TextSizeChosen;

    /// <summary>Wraps lines at the pane's edge even without a wrap width, where sideways scrolling is a chore.</summary>
    public static bool WrapAlways { get; set; }

    /// <summary>Whether a pinch or Ctrl/Cmd with the wheel sizes the text. Off, the editor claims those gestures and ignores them, so the page does not zoom either; plain scrolling is unaffected.</summary>
    public static bool ZoomGestures { get; set; } = true;

    /// <summary>
    /// Text column width before lines wrap, at <see cref="DefaultTextSize"/>, like the reference's bounded file
    /// width; infinity disables wrapping. The column keeps its count of characters as the text size changes.
    /// </summary>
    public double WrapWidth
    {
        get => wrapWidth;
        set { wrapWidth = value; ApplyWrap(Bounds.Width); InvalidateVisual(); }
    }

    /// <summary>Wraps this editor's lines at its pane edge when it is narrower than the column <see cref="WrapWidth"/> sets, or none is set, so nothing scrolls sideways.</summary>
    public bool WrapToPane
    {
        get => wrapToPane;
        set { if (wrapToPane == value) return; wrapToPane = value; ApplyWrap(Bounds.Width); InvalidateVisual(); }
    }

    public ScintillaColors Colors
    {
        get => colors;
        set { colors = value; InvalidateVisual(); }
    }
    public ScintillaTextDirection Direction
    {
        get => direction;
        set { direction = value; document.SetDirection(value); InvalidateVisual(); inputClient.NotifyScrolled(); }
    }
    internal ScintillaDocument Document => document;

    /// <summary>Estimated bytes this editor's document keeps: text with styles, and undo history. For memory diagnostics, on the UI thread.</summary>
    public (long Text, long Undo) RetainedBytes => document.RetainedBytes;

    /// <summary>Display lines that one document line occupies after wrapping.</summary>
    public int WrapCount(int line) => checked((int)document.Send(ScintillaMessage.WrapCount, line));
    public void MarkSaved() { document.Send(ScintillaMessage.SetSavePoint); InvalidateVisual(); }
    /// <summary>Replaces a UTF-16 range as one undoable edit without resetting the save point.</summary>
    public void ReplaceRange(int start, int length, string text)
    {
        if (IsReadOnly) return;
        SelectRange(start, length);
        document.Replace(text);
        Changed();
    }

    /// <summary>
    /// Replaces several non-overlapping UTF-16 ranges of the current text as one undoable group, so one Undo reverts them all.
    /// Ranges refer to the text before any of them applies.
    /// </summary>
    public void ReplaceRanges(IReadOnlyList<(int Start, int Length, string Text)> edits)
    {
        if (IsReadOnly || edits.Count == 0) return;
        document.Send(ScintillaMessage.BeginUndoAction);
        try
        {
            foreach (var edit in edits.OrderByDescending(edit => edit.Start)) { SelectRange(edit.Start, edit.Length); document.Replace(edit.Text); }
        }
        finally { document.Send(ScintillaMessage.EndUndoAction); }
        Changed();
    }

    public void Undo() { document.Send(ScintillaMessage.Undo); Changed(); }
    public void Redo() { document.Send(ScintillaMessage.Redo); Changed(); }
    public void SelectAll() { document.Send(ScintillaMessage.SelectAll); InvalidateVisual(); inputClient.Notify(); }

    /// <summary>Selects a range counted in UTF-16 units and scrolls its caret into view, without changing focus or text.</summary>
    public void SelectRange(int start, int length)
    {
        var text = Text;
        var selected = text.AsSpan(start, length);
        var first = Encoding.UTF8.GetByteCount(text.AsSpan(0, start));
        document.Send(ScintillaMessage.SetSel, first, first + Encoding.UTF8.GetByteCount(selected));
        document.Send(ScintillaMessage.ScrollCaret);
        InvalidateVisual(); inputClient.Notify();
    }

    /// <summary>The caret’s one-based source line, including the active end of a backwards selection.</summary>
    public int CaretLine => checked((int)document.Send(ScintillaMessage.LineFromPosition, document.Send(ScintillaMessage.GetCurrentPos))) + 1;

    /// <summary>The selection as one-based lines and columns counted in UTF-16 units, with its text; empty when collapsed.</summary>
    public ScintillaSelection Selection
    {
        get
        {
            var start = document.Send(ScintillaMessage.GetSelectionStart);
            var end = document.Send(ScintillaMessage.GetSelectionEnd);
            (int Line, int Column) At(nint position)
            {
                var line = document.Send(ScintillaMessage.LineFromPosition, position);
                return (checked((int)line) + 1, document.Text(document.Send(ScintillaMessage.PositionFromLine, line), position).Length + 1);
            }
            var (startLine, startColumn) = At(start);
            var (endLine, endColumn) = At(end);
            return new(startLine, startColumn, endLine, endColumn, start == end ? "" : document.Text(start, end));
        }
    }

    // Every input and edit path ends in the input client's notification, so the selection is compared there.
    private void SyncSelection()
    {
        if (disposed) return;
        var current = (document.Send(ScintillaMessage.GetAnchor), document.Send(ScintillaMessage.GetCurrentPos));
        if (current == reportedSelection) return;
        reportedSelection = current;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Changed()
    {
        InvalidateVisual(); inputClient.Notify();
        if (revision == document.Revision) return;
        HideDiagnosticHover(); HideLanguageHover(); diagnosticMessages = [];
        revision = document.Revision;
        document.Send(ScintillaMessage.SetScrollWidth, 1);
        TextChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!disposed) { ApplyWrap(finalSize.Width); document.Resize(finalSize.Width, finalSize.Height); }
        return finalSize;
    }

    // Scintilla wraps at its text area, so a right margin narrows that area to the wrap width
    // while the editor still fills its pane. A pane narrower than the column scrolls sideways unless it wraps at its own edge.
    private void ApplyWrap(double width)
    {
        if (disposed) return;
        var bounded = double.IsFinite(wrapWidth);
        var wrap = bounded || WrapAlways || wrapToPane;
        document.Send(ScintillaMessage.SetWrapMode, wrap ? 1 : 0);
        double gutter = document.Send(ScintillaMessage.GetMarginLeft);
        for (var margin = 0; margin < document.Send(ScintillaMessage.GetMargins); margin++)
            gutter += document.Send(ScintillaMessage.GetMarginWidthN, margin);
        var column = bounded ? wrapWidth * Size / DefaultTextSize : 0;
        document.Send(ScintillaMessage.SetMarginRight, 0, bounded ? (nint)Math.Max(defaultRightMargin, width - gutter - column) : defaultRightMargin);
        document.WrapColumn = WrapAlways || wrapToPane ? 0 : (float)column;
        if (wrap && document.WrapColumn == 0) document.Send(ScintillaMessage.SetXOffset, 0);
    }

    public override void Render(DrawingContext context)
    {
        if (disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        ApplyColors();
        // A partial line scrolled past the top needs one more row painted below the viewport.
        var offset = SubLine;
        var extra = offset > 0 ? LineHeight : 0;
        var size = new Size(Bounds.Width, Bounds.Height + extra);
        // Scrolling within the first line only moves the transform, so the last recording stays valid until
        // Scintilla invalidates; the temporary resize for the partial row is not a change.
        if (picture is null || document.Dirty || pictureSize != size)
        {
            if (extra > 0) document.Resize(Bounds.Width, Bounds.Height + extra);
            document.Dirty = false;
            picture = document.Record((float)size.Width, (float)size.Height);
            Recordings++;
            pictureSize = size;
            var dirty = document.Dirty;
            if (extra > 0) document.Resize(Bounds.Width, Bounds.Height);
            document.Dirty = dirty;
        }
        using (context.PushTransform(Matrix.CreateTranslation(0, -offset)))
            context.Custom(new PictureOperation(new Rect(0, 0, Bounds.Width, Bounds.Height + extra), picture));
        // Scintilla settles scroll extents while painting; publish them after the render pass.
        Dispatcher.UIThread.Post(UpdateScroll, DispatcherPriority.Render);
        if (!idle.IsEnabled) idle.Start();
    }

    private void ApplyColors()
    {
        if (appliedColors == colors && appliedSize == Size && appliedSpacing == LineSpacing) return;
        appliedColors = colors;
        if (appliedSpacing != LineSpacing) { appliedSpacing = LineSpacing; document.SetLineSpacing(LineSpacing); }
        if (appliedSize != Size)
        {
            // The number margin was sized for the text it held.
            if (document.Send(ScintillaMessage.GetMarginWidthN, 0) == NumberMargin(appliedSize)) document.Send(ScintillaMessage.SetMarginWidthN, 0, NumberMargin(Size));
            appliedSize = Size;
            ApplyWrap(Bounds.Width);
        }
        var foreground = Rgb(colors.Foreground); var background = Rgb(colors.Background);
        document.Send(ScintillaMessage.StyleSetFore, 32, (nint)foreground);
        document.Send(ScintillaMessage.StyleSetBack, 32, (nint)background);
        document.Send(ScintillaMessage.StyleSetSizeFractional, 32, (nint)Math.Round(Size * 100));
        document.Send(ScintillaMessage.StyleClearAll);
        ApplyLineStyles(Rgb);
        ApplyTextStyles(Rgb);
        document.Send(ScintillaMessage.StyleSetFore, 33, (nint)Rgb(colors.LineNumbers));
        document.Send(ScintillaMessage.StyleSetBack, 33, (nint)background);
        document.Send(ScintillaMessage.SetCaretFore, (nint)(colors.Caret is { } caret ? Rgb(caret) : foreground));
        if (colors.CurrentLine is { } line) document.Send(ScintillaMessage.SetElementColour, CaretLineBack, (nint)(Rgb(line) | 0xff000000));
        else document.Send(ScintillaMessage.ResetElementColour, CaretLineBack);
        var selection = Rgb(colors.Selection) | 0xff000000;
        document.Send(ScintillaMessage.SetElementColour, SelectionBack, (nint)selection);
        document.Send(ScintillaMessage.SetElementColour, SelectionInactiveBack, (nint)selection);
        if (colors.SelectionForeground is { } text)
        {
            document.Send(ScintillaMessage.SetElementColour, SelectionText, (nint)(Rgb(text) | 0xff000000));
            document.Send(ScintillaMessage.SetElementColour, SelectionInactiveText, (nint)(Rgb(text) | 0xff000000));
        }
        else
        {
            document.Send(ScintillaMessage.ResetElementColour, SelectionText);
            document.Send(ScintillaMessage.ResetElementColour, SelectionInactiveText);
        }
        return;
        static uint Rgb(Color c) => (uint)(c.R | c.G << 8 | c.B << 16);
    }

    // Scintilla's SC_ELEMENT_SELECTION_* ids; element colours are 0xAABBGGRR.
    private const int SelectionText = 10, SelectionBack = 11, SelectionInactiveText = 16, SelectionInactiveBack = 17, CaretLineBack = 50;

    protected override void OnGotFocus(FocusChangedEventArgs e)
    { base.OnGotFocus(e); document.Focus(true); timer.Start(); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e)
    { base.OnLostFocus(e); SoftKeyboard(false); if (!disposed) document.Focus(false); timer.Stop(); InvalidateVisual(); }

    // Android raises the keyboard for whichever focused control takes text. Opening a file focuses its editor,
    // which is not a request to type, so the editor takes text only once tapped.
    private void SoftKeyboard(bool wanted)
    {
        if (OperatingSystem.IsAndroid()) InputMethod.SetIsInputMethodEnabled(this, wanted);
    }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    { base.OnAttachedToVisualTree(e); TextSizeChanged += TextSized; InvalidateVisual(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    { HideDiagnosticHover(); TextSizeChanged -= TextSized; timer.Stop(); EndMagnify(); base.OnDetachedFromVisualTree(e); }

    public void Dispose()
    {
        if (disposed) return;
        HideDiagnosticHover(); diagnosticHoverTimer.Tick -= ShowDiagnosticHover; EndMagnify();
        HideLanguageHover(); languageHoverTimer.Tick -= ShowLanguageHover;
        disposed = true; Disposed?.Invoke(this, EventArgs.Empty); timer.Stop(); idle.Stop(); document.Dispose();
    }

    private sealed class PictureOperation(Rect bounds, SKPicture picture) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => bounds.Contains(point);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            lease.SkCanvas.DrawPicture(picture);
        }
    }
}