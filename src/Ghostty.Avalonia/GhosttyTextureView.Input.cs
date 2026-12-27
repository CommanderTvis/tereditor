using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Ghostty.Avalonia;

public sealed partial class GhosttyTextureView
{
    private TextureInputClient? inputMethod;
    private TextureInputClient InputMethod => inputMethod ??= new(this);
    private uint? pendingTextKey;
    private KeyModifiers pendingTextModifiers;
    private bool outputClick;
    private bool promptClick;

    /// <summary>Whether a plain click on the shell's input line moves its cursor (Ghostty's cursor-click-to-move, on by default).</summary>
    public bool ClickToMoveCursor { get; set; } = true;
    private Point linkPointer = new(-1, -1);

    private StandardCursorType? pointerShape;
    private string? pointerTip;
    /// <summary>The cursor the view shows now, for checks.</summary>
    internal StandardCursorType? PointerShape => pointerShape;

    // Ghostty's hovered link shows a hand and its target; otherwise the pointer takes the shape Ghostty reports (OSC 22).
    private void UpdatePointer()
    {
        var over = Native.OverLink(terminal.Handle);
        var shape = over ? StandardCursorType.Hand : TerminalPointer.For(Native.MouseShape(terminal.Handle));
        if (shape != pointerShape) { pointerShape = shape; Cursor = SharedCursor(shape); }
        string? tip = null;
        if (over && (int)Native.LinkUrl(terminal.Handle, null, 0) is > 0 and var length)
        {
            var bytes = new byte[length];
            tip = Encoding.UTF8.GetString(bytes, 0, (int)Math.Min((nuint)length, Native.LinkUrl(terminal.Handle, bytes, (nuint)length)));
        }
        if (tip != pointerTip) { pointerTip = tip; ToolTip.SetTip(this, tip); }
    }

    private void RefreshLinkModifiers(KeyModifiers modifiers)
    {
        linkModifiers = modifiers;
        if (!disposed) Native.Mouse(terminal.Handle, linkPointer.X, linkPointer.Y, Vt.Mods(modifiers), -1, 0);
        if (!disposed) UpdatePointer();
        RefreshFileLink();
        InvalidateVisual();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!disposed) Native.Focus(terminal.Handle, true);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        pendingTextKey = null;
        if (!disposed) Native.Focus(terminal.Handle, false);
    }

    /// <summary>
    /// When set, stores a pasted image's PNG bytes where the terminal's program runs and returns the path to paste.
    /// Without it Ghostty saves the image in <see cref="GhosttyLaunch.ClipboardImageDirectory"/>.
    /// </summary>
    public Func<ReadOnlyMemory<byte>, Task<string>>? SaveClipboardImage { get; set; }

    private async Task PasteAsync(Func<ReadOnlyMemory<byte>, Task<string>> save)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && await clipboard.TryGetBitmapAsync() is { } image)
            {
                using var bytes = new MemoryStream();
                using (image) image.Save(bytes, PngBitmapEncoderOptions.Default);
                var path = await save(bytes.ToArray());
                if (!disposed) terminal.Paste("'" + path.Replace("'", "'\\''") + "'");
            }
            else if (!disposed) Native.Action(terminal.Handle, "paste_from_clipboard");
        }
        // Not OperationFailed: its owner replaces the renderer, and a refused image is no reason for that.
        catch (Exception error) { Console.Error.WriteLine("The image could not be pasted: " + error.Message); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (disposed || e.Handled) return;
        if (e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
            UserInput?.Invoke(this, EventArgs.Empty);
        RefreshLinkModifiers(e.KeyModifiers);
        pendingTextKey = null;
        if (PromptNavigation.Delta(e, OperatingSystem.IsMacOS()) is not 0 and var jump)
        {
            JumpToPrompt(jump);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Meta && e.Key is Key.C or Key.V)
        {
            if (e.Key == Key.V && SaveClipboardImage is { } save) _ = PasteAsync(save);
            else Native.Action(terminal.Handle, e.Key == Key.C ? "copy_to_clipboard" : "paste_from_clipboard");
            e.Handled = true;
            return;
        }
        if (AgentNewline && e.PhysicalKey == PhysicalKey.Enter && e.KeyModifiers == KeyModifiers.Shift && terminal.SendAgentNewline())
        {
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta) || !KeyCodes.TryGetValue(e.PhysicalKey, out var code)) return;
        var text = e.KeySymbol;
        var printable = !string.IsNullOrEmpty(text) && !char.IsControl(text[0]);
        var unshifted = Unshifted(e.PhysicalKey);
        var optionComposes = OperatingSystem.IsMacOS() && !TerminalKeyboard.OptionAsAlt && e.KeyModifiers.HasFlag(KeyModifiers.Alt) && !e.KeyModifiers.HasFlag(KeyModifiers.Control);
        // Option composes characters (Option+Shift+- is an em dash, Option+E a dead key): the text arrives through TextInput.
        if (optionComposes && unshifted != 0)
        {
            pendingTextKey = null;
            return;
        }
        if (printable && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            pendingTextKey = code;
            pendingTextModifiers = e.KeyModifiers;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && unshifted != 0)
            text = char.ConvertFromUtf32((int)(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? char.ToUpperInvariant((char)unshifted) : unshifted));
        e.Handled = Native.Key(terminal.Handle, 1, code, Vt.Mods(e.KeyModifiers), 0, printable ? text : null, unshifted);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        RefreshLinkModifiers(e.KeyModifiers);
        pendingTextKey = null;
        if (disposed || e.KeyModifiers.HasFlag(KeyModifiers.Meta) || !KeyCodes.TryGetValue(e.PhysicalKey, out var code)) return;
        Native.Key(terminal.Handle, 0, code, Vt.Mods(e.KeyModifiers), 0, null, Unshifted(e.PhysicalKey));
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (disposed || string.IsNullOrEmpty(e.Text)) return;
        UserInput?.Invoke(this, EventArgs.Empty);
        Native.Preedit(terminal.Handle, null);
        if (pendingTextKey is { } code)
            Native.Key(terminal.Handle, 1, code, Vt.Mods(pendingTextModifiers),
                pendingTextModifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0, e.Text, 0);
        else Native.Text(terminal.Handle, e.Text);
        pendingTextKey = null;
        e.Handled = true;
    }

    private DispatcherTimer? autoscroll;
    private Point dragPoint;
    private int dragMods;
    private bool dragging;
    // Whether the drag selects: a program tracking the mouse gets the drag instead, and must not get wheel clicks.
    private bool? dragSelects;

    // A drag held outside the view keeps scrolling the history with no pointer events to drive it, so a timer does.
    private void UpdateAutoscroll()
    {
        if (!dragging || SelectionAutoscroll.Lines(dragPoint.Y, Bounds.Height, 16) == 0) { dragSelects = null; autoscroll?.Stop(); return; }
        dragSelects ??= Native.Selection(terminal.Handle, null, 0) > 0;
        if (dragSelects != true) return;
        if (autoscroll is null)
        {
            autoscroll = new DispatcherTimer { Interval = SelectionAutoscroll.Interval };
            autoscroll.Tick += (_, _) => AutoscrollTick();
        }
        autoscroll.Start();
    }

    private void AutoscrollTick()
    {
        var lines = disposed || !dragging ? 0 : SelectionAutoscroll.Lines(dragPoint.Y, Bounds.Height, 16);
        if (lines == 0) { autoscroll?.Stop(); return; }
        // Ghostty scrolls three rows per wheel notch; scrolling then re-reporting the pointer extends the selection.
        Native.Scroll(terminal.Handle, 0, -Math.Ceiling(lines / 3.0));
        Native.Mouse(terminal.Handle, dragPoint.X, dragPoint.Y, dragMods, -1, 0);
        InvalidateVisual();
    }

    private void StopAutoscroll()
    {
        dragging = false;
        dragSelects = null;
        autoscroll?.Stop();
    }

    private void Mouse(PointerEventArgs e, int action, int button)
    {
        if (disposed) return;
        var point = e.GetPosition(this);
        linkPointer = point;
        linkModifiers = e.KeyModifiers;
        Native.Mouse(terminal.Handle, point.X, point.Y, Vt.Mods(e.KeyModifiers), action, button);
        UpdatePointer();
        RefreshFileLink();
        InvalidateVisual();
    }

    private static int Button(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 1,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 2,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 3,
        _ => 0
    };

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (disposed) return;
        Focus();
        e.Pointer.Capture(this);
        Mouse(e, -1, 0);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && FileHover.Link is { } file)
        {
            pressedFile = file; filePressPoint = e.GetPosition(this);
        }
        else
        {
            // A plain click on an underlined file opens it on release; the press still starts a selection or reaches the program.
            pressedHighlight = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.KeyModifiers == KeyModifiers.None ? HighlightAt(e.GetPosition(this)) : null;
            promptClick = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.KeyModifiers == KeyModifiers.None && pressedHighlight is null;
            filePressPoint = e.GetPosition(this);
            // Ghostty's Cmd/Ctrl+triple-click selects the command output under the pointer.
            if (e.ClickCount == 3 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
                e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) &&
                Native.CommandOutput(terminal.Handle, filePressPoint.X, filePressPoint.Y, true, null, 0) >= 0)
            {
                outputClick = true;
                e.Handled = true;
                return;
            }
            Mouse(e, 1, Button(e.GetCurrentPoint(this).Properties.PointerUpdateKind));
            dragging = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Mouse(e, -1, 0);
        if (!dragging || disposed) return;
        dragPoint = e.GetPosition(this);
        dragMods = Vt.Mods(e.KeyModifiers);
        UpdateAutoscroll();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        linkPointer = new(-1, -1);
        RefreshLinkModifiers(KeyModifiers.None);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        StopAutoscroll();
        if (outputClick) { outputClick = false; e.Pointer.Capture(null); e.Handled = true; return; }
        var file = pressedFile;
        pressedFile = null;
        var highlight = pressedHighlight;
        pressedHighlight = null;
        if (file is not null)
        {
            Mouse(e, -1, 0);
            var delta = e.GetPosition(this) - filePressPoint;
            if (FileHover.Link == file && delta.X * delta.X + delta.Y * delta.Y <= 16) _ = OpenFileAsync(file);
        }
        else
        {
            Mouse(e, 0, Button(e.GetCurrentPoint(this).Properties.PointerUpdateKind));
            var delta = e.GetPosition(this) - filePressPoint;
            if (highlight is not null && delta.X * delta.X + delta.Y * delta.Y <= 16 && HighlightAt(e.GetPosition(this)) == highlight)
                _ = OpenHighlightAsync(highlight);
            // A plain click on the shell's input line moves its cursor there (Ghostty's cursor-click-to-move).
            else if (promptClick && ClickToMoveCursor && delta.X * delta.X + delta.Y * delta.Y <= 16 && !disposed &&
                Native.PromptClick(terminal.Handle, e.GetPosition(this).X, e.GetPosition(this).Y))
                UserInput?.Invoke(this, EventArgs.Empty);
        }
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        StopAutoscroll();
        pressedFile = null;
        pressedHighlight = null;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (disposed) return;
        Mouse(e, -1, 0);
        e.Handled = true;
        // A trackpad gesture arrives as dozens of fractional events, and Ghostty reports each one to a program tracking
        // the mouse as a whole wheel click; only whole steps go through, as the Skia view's accumulator does.
        wheel += e.Delta;
        var step = new Vector(Math.Truncate(wheel.X), Math.Truncate(wheel.Y));
        if (step == default) return;
        wheel -= step;
        Native.Scroll(terminal.Handle, step.X, step.Y);
    }

    private Vector wheel;

    private sealed class TextureInputClient(GhosttyTextureView owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override TextSelection Selection { get => new(0, 0); set { } }
        public override Rect CursorRectangle
        {
            get
            {
                if (owner.disposed) return default;
                Native.ImePoint(owner.terminal.Handle, out var x, out var y, out var width, out var height);
                return new Rect(x, y, width, height);
            }
        }
        public override void SetPreeditText(string? text)
        {
            if (owner.disposed) return;
            owner.pendingTextKey = null;
            Native.Preedit(owner.terminal.Handle, text);
        }
        internal void NotifyCursor() => RaiseCursorRectangleChanged();
    }

    private static uint Unshifted(PhysicalKey key) => key switch
    {
        >= PhysicalKey.A and <= PhysicalKey.Z => (uint)('a' + (key - PhysicalKey.A)),
        >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 => (uint)('0' + (key - PhysicalKey.Digit0)),
        PhysicalKey.Space => ' ',
        PhysicalKey.Minus => '-',
        PhysicalKey.Equal => '=',
        PhysicalKey.BracketLeft => '[',
        PhysicalKey.BracketRight => ']',
        PhysicalKey.Backslash => '\\',
        PhysicalKey.Semicolon => ';',
        PhysicalKey.Quote => '\'',
        PhysicalKey.Backquote => '`',
        PhysicalKey.Comma => ',',
        PhysicalKey.Period => '.',
        PhysicalKey.Slash => '/',
        _ => 0
    };

    // macOS virtual key codes consumed by libghostty's macOS input backend.
    private static readonly Dictionary<PhysicalKey, uint> KeyCodes = new()
    {
        [PhysicalKey.A] = 0,
        [PhysicalKey.S] = 1,
        [PhysicalKey.D] = 2,
        [PhysicalKey.F] = 3,
        [PhysicalKey.H] = 4,
        [PhysicalKey.G] = 5,
        [PhysicalKey.Z] = 6,
        [PhysicalKey.X] = 7,
        [PhysicalKey.C] = 8,
        [PhysicalKey.V] = 9,
        [PhysicalKey.B] = 11,
        [PhysicalKey.Q] = 12,
        [PhysicalKey.W] = 13,
        [PhysicalKey.E] = 14,
        [PhysicalKey.R] = 15,
        [PhysicalKey.Y] = 16,
        [PhysicalKey.T] = 17,
        [PhysicalKey.Digit1] = 18,
        [PhysicalKey.Digit2] = 19,
        [PhysicalKey.Digit3] = 20,
        [PhysicalKey.Digit4] = 21,
        [PhysicalKey.Digit6] = 22,
        [PhysicalKey.Digit5] = 23,
        [PhysicalKey.Equal] = 24,
        [PhysicalKey.Digit9] = 25,
        [PhysicalKey.Digit7] = 26,
        [PhysicalKey.Minus] = 27,
        [PhysicalKey.Digit8] = 28,
        [PhysicalKey.Digit0] = 29,
        [PhysicalKey.BracketRight] = 30,
        [PhysicalKey.O] = 31,
        [PhysicalKey.U] = 32,
        [PhysicalKey.BracketLeft] = 33,
        [PhysicalKey.I] = 34,
        [PhysicalKey.P] = 35,
        [PhysicalKey.Enter] = 36,
        [PhysicalKey.L] = 37,
        [PhysicalKey.J] = 38,
        [PhysicalKey.Quote] = 39,
        [PhysicalKey.K] = 40,
        [PhysicalKey.Semicolon] = 41,
        [PhysicalKey.Backslash] = 42,
        [PhysicalKey.Comma] = 43,
        [PhysicalKey.Slash] = 44,
        [PhysicalKey.N] = 45,
        [PhysicalKey.M] = 46,
        [PhysicalKey.Period] = 47,
        [PhysicalKey.Tab] = 48,
        [PhysicalKey.Space] = 49,
        [PhysicalKey.Backquote] = 50,
        [PhysicalKey.Backspace] = 51,
        [PhysicalKey.Escape] = 53,
        [PhysicalKey.IntlBackslash] = 10,
        [PhysicalKey.IntlRo] = 94,
        [PhysicalKey.IntlYen] = 93,
        [PhysicalKey.NumPadDecimal] = 65,
        [PhysicalKey.NumPadMultiply] = 67,
        [PhysicalKey.NumPadAdd] = 69,
        [PhysicalKey.NumLock] = 71,
        [PhysicalKey.NumPadDivide] = 75,
        [PhysicalKey.NumPadEnter] = 76,
        [PhysicalKey.NumPadSubtract] = 78,
        [PhysicalKey.NumPadEqual] = 81,
        [PhysicalKey.NumPad0] = 82,
        [PhysicalKey.NumPad1] = 83,
        [PhysicalKey.NumPad2] = 84,
        [PhysicalKey.NumPad3] = 85,
        [PhysicalKey.NumPad4] = 86,
        [PhysicalKey.NumPad5] = 87,
        [PhysicalKey.NumPad6] = 88,
        [PhysicalKey.NumPad7] = 89,
        [PhysicalKey.NumPad8] = 91,
        [PhysicalKey.NumPad9] = 92,
        [PhysicalKey.NumPadComma] = 95,
        [PhysicalKey.F1] = 122,
        [PhysicalKey.F2] = 120,
        [PhysicalKey.F3] = 99,
        [PhysicalKey.F4] = 118,
        [PhysicalKey.F5] = 96,
        [PhysicalKey.F6] = 97,
        [PhysicalKey.F7] = 98,
        [PhysicalKey.F8] = 100,
        [PhysicalKey.F9] = 101,
        [PhysicalKey.F10] = 109,
        [PhysicalKey.F11] = 103,
        [PhysicalKey.F12] = 111,
        [PhysicalKey.F13] = 105,
        [PhysicalKey.F14] = 107,
        [PhysicalKey.F15] = 113,
        [PhysicalKey.F16] = 106,
        [PhysicalKey.F17] = 64,
        [PhysicalKey.F18] = 79,
        [PhysicalKey.F19] = 80,
        [PhysicalKey.F20] = 90,
        [PhysicalKey.Insert] = 114,
        [PhysicalKey.Home] = 115,
        [PhysicalKey.PageUp] = 116,
        [PhysicalKey.Delete] = 117,
        [PhysicalKey.End] = 119,
        [PhysicalKey.PageDown] = 121,
        [PhysicalKey.ArrowLeft] = 123,
        [PhysicalKey.ArrowRight] = 124,
        [PhysicalKey.ArrowDown] = 125,
        [PhysicalKey.ArrowUp] = 126
    };
}