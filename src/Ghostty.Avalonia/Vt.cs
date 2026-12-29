using System.Runtime.InteropServices;
using System.Text;

using Avalonia.Input;

namespace Ghostty.Avalonia;

[Flags]
internal enum CellFlags : ushort
{
    Bold = 1 << 0, Italic = 1 << 1, Faint = 1 << 2, Blink = 1 << 3, Inverse = 1 << 4,
    Invisible = 1 << 5, Strikethrough = 1 << 6, Overline = 1 << 7, Selected = 1 << 8,
    LinkHover = 1 << 9, Hyperlink = 1 << 10
}

// Mirrors GAV_SELECT_* in Native/GhosttyVt.c.
[Flags]
internal enum SelectFlags { Extend = 1, Rectangle = 2 }

// Mirrors gav_vt_cell and gav_vt_frame in Native/GhosttyVt.c.
[StructLayout(LayoutKind.Sequential)]
internal struct Cell
{
    public uint Text;
    public ushort Length;
    public byte Wide;
    public byte Underline;
    public uint Foreground, Background, UnderlineColor;
    public CellFlags Flags;
    public ushort RowWrapped;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Frame
{
    public ushort Columns, Rows;
    public uint Background, Foreground, CursorColor;
    public ushort CursorX, CursorY;
    public byte CursorVisible, CursorBlinking, CursorStyle, CursorWideTail;
    public byte Dirty, AlternateScreen, MouseTracking, Reserved;
    public ulong ScrollTotal, ScrollOffset, ScrollLength;
    public Cell* Cells;
    public uint* Text;
}

/// <summary>One libghostty-vt terminal. Not thread-safe: use it from the thread that created it.</summary>
internal sealed unsafe class Vt : IDisposable
{
    private const string Library = "GhosttyAvaloniaVt";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] scratch = new byte[4096];
    private GCHandle self;
    private nint handle;

    /// <param name="copy">Receives text a program copies with OSC 52; null leaves it to the native clipboard bridge.</param>
    internal Vt(int columns, int rows, int scrollbackBytes, Action<ReadOnlySpan<byte>> reply, Action<string>? copy = null)
    {
        Reply = reply;
        Copy = copy;
        self = GCHandle.Alloc(this);
        try
        {
            handle = gav_vt_new((ushort)columns, (ushort)rows, (nuint)scrollbackBytes, (nint)(delegate* unmanaged<nint, byte*, nuint, void>)&OnWrite, GCHandle.ToIntPtr(self));
            if (handle == 0) throw new InvalidOperationException("libghostty-vt could not create a terminal.");
            if (copy is not null) gav_vt_set_clipboard_write(handle, (nint)(delegate* unmanaged<nint, byte*, nuint, void>)&OnCopy);
        }
        catch
        {
            self.Free();
            throw;
        }
    }

    // Query responses (device attributes, cursor reports) and encoded paste chunks for the PTY.
    private Action<ReadOnlySpan<byte>> Reply { get; }
    private Action<string>? Copy { get; }

    [UnmanagedCallersOnly]
    private static void OnWrite(nint context, byte* data, nuint length)
    {
        if (GCHandle.FromIntPtr(context).Target is Vt vt) vt.Reply(new ReadOnlySpan<byte>(data, (int)length));
    }

    [UnmanagedCallersOnly]
    private static void OnCopy(nint context, byte* data, nuint length)
    {
        if (GCHandle.FromIntPtr(context).Target is not Vt vt) return;
        // Invalid UTF-8 is ignored, as the native bridge does.
        try { vt.Copy?.Invoke(StrictUtf8.GetString(data, (int)length)); }
        catch (DecoderFallbackException) { }
    }

    internal void Write(ReadOnlySpan<byte> data) { fixed (byte* bytes = data) gav_vt_write(handle, bytes, (nuint)data.Length); }
    internal void Resize(int columns, int rows, int cellWidth, int cellHeight) =>
        gav_vt_resize(handle, (ushort)columns, (ushort)rows, (uint)cellWidth, (uint)cellHeight);
    internal void SetColors(TerminalColors colors) { fixed (uint* values = colors.Vt()) gav_vt_set_colors(handle, values); }
    internal bool OptionAsAlt { set => gav_vt_set_option_as_alt(handle, value); }
    internal bool Snapshot(out Frame frame) { fixed (Frame* pointer = &frame) return gav_vt_snapshot(handle, pointer); }
    internal void Scroll(long rows) => gav_vt_scroll(handle, rows);
    /// <summary>A selection press, drag or release. True when a press extended the selection instead of starting one.</summary>
    internal bool Select(int kind, double x, double y, ulong nanoseconds, SelectFlags flags = 0) => gav_vt_select(handle, kind, x, y, nanoseconds, (int)flags);
    internal void SelectAll() => gav_vt_select_all(handle);
    internal bool JumpToPrompt(int delta) => gav_vt_jump_to_prompt(handle, delta);
    // The arrow keys that move the shell's cursor to a clicked input cell, or nothing when the click is not at a prompt.
    internal ReadOnlySpan<byte> PromptClick(double x, double y)
    {
        fixed (byte* output = scratch) return scratch.AsSpan(0, (int)gav_vt_prompt_click(handle, x, y, output, (nuint)scratch.Length));
    }

    private readonly ushort[] failedRows = new ushort[256];

    // Viewport rows whose command exited non-zero.
    internal ReadOnlySpan<ushort> FailedRows()
    {
        fixed (ushort* rows = failedRows) return failedRows.AsSpan(0, (int)gav_vt_failed_rows(handle, rows, (nuint)failedRows.Length));
    }

    internal bool TripleClickSelectsOutput { set => gav_vt_set_triple_output(handle, value); }

    internal void ClearSelection() => gav_vt_clear_selection(handle);

    internal ReadOnlySpan<byte> Key(int action, int key, ushort mods, ushort consumed, string? text, uint unshifted)
    {
        fixed (byte* output = scratch)
            return scratch.AsSpan(0, (int)gav_vt_key(handle, action, key, mods, consumed, text, unshifted, output, (nuint)scratch.Length));
    }

    // Null when the terminal does not track the mouse.
    internal ReadOnlySpan<byte> Mouse(int action, int button, ushort mods, float x, float y, out bool tracked)
    {
        fixed (byte* output = scratch)
        {
            tracked = gav_vt_mouse(handle, action, button, mods, x, y, output, (nuint)scratch.Length, out var written);
            return scratch.AsSpan(0, (int)written);
        }
    }

    internal byte[] Paste(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        // Bracketing adds 12 bytes; unsafe control characters are replaced one for one.
        var output = new byte[bytes.Length + 16];
        fixed (byte* input = bytes)
        fixed (byte* encoded = output)
            return output.AsSpan(0, (int)gav_vt_paste(handle, input, (nuint)bytes.Length, encoded, (nuint)output.Length)).ToArray();
    }

    internal ReadOnlySpan<byte> Focus(bool gained)
    {
        fixed (byte* output = scratch) return scratch.AsSpan(0, (int)gav_vt_focus(handle, gained, output, (nuint)scratch.Length));
    }

    /// <summary>The OSC 8 URI of a viewport cell from the last snapshot; null without one or for invalid UTF-8.</summary>
    internal string? Hyperlink(int column, int row)
    {
        var length = (int)gav_vt_hyperlink(handle, (ushort)column, (ushort)row, null, 0);
        if (length == 0) return null;
        var buffer = new byte[length];
        fixed (byte* output = buffer) length = (int)gav_vt_hyperlink(handle, (ushort)column, (ushort)row, output, (nuint)buffer.Length);
        try { return length == buffer.Length ? StrictUtf8.GetString(buffer) : null; }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>The pointer shape the program asked for with OSC 22, as Ghostty's mouse shape number.</summary>
    internal int MouseShape => gav_vt_mouse_shape(handle);

    internal string SelectionText() => Text(true);
    internal string ScreenText() => Text(false);

    private string Text(bool selection)
    {
        var length = (int)Read(null, 0);
        if (length == 0) return "";
        var buffer = new byte[length];
        fixed (byte* output = buffer) length = (int)Read(output, (nuint)buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, Math.Min(length, buffer.Length));
        nuint Read(byte* output, nuint capacity) => selection ? gav_vt_selection_text(handle, output, capacity) : gav_vt_screen_text(handle, output, capacity);
    }

    public void Dispose()
    {
        if (handle == 0) return;
        gav_vt_free(handle);
        handle = 0;
        self.Free();
    }

    // Ghostty's key codes follow the W3C UI Events code values in this order, as do Avalonia's physical keys.
    private static readonly Dictionary<string, int> KeyCodes = """
        unidentified backquote backslash bracketleft bracketright comma digit0 digit1 digit2 digit3 digit4 digit5 digit6
        digit7 digit8 digit9 equal intlbackslash intlro intlyen a b c d e f g h i j k l m n o p q r s t u v w x y z minus
        period quote semicolon slash altleft altright backspace capslock contextmenu controlleft controlright enter
        metaleft metaright shiftleft shiftright space tab convert kanamode nonconvert delete end help home insert pagedown
        pageup arrowdown arrowleft arrowright arrowup numlock numpad0 numpad1 numpad2 numpad3 numpad4 numpad5 numpad6
        numpad7 numpad8 numpad9 numpadadd numpadbackspace numpadclear numpadclearentry numpadcomma numpaddecimal
        numpaddivide numpadenter numpadequal numpadmemoryadd numpadmemoryclear numpadmemoryrecall numpadmemorystore
        numpadmemorysubtract numpadmultiply numpadparenleft numpadparenright numpadsubtract numpadseparator numpadup
        numpaddown numpadright numpadleft numpadbegin numpadhome numpadend numpadinsert numpaddelete numpadpageup
        numpadpagedown escape f1 f2 f3 f4 f5 f6 f7 f8 f9 f10 f11 f12 f13 f14 f15 f16 f17 f18 f19 f20 f21 f22 f23 f24 f25
        fn fnlock printscreen scrolllock pause browserback browserfavorites browserforward browserhome browserrefresh
        browsersearch browserstop eject launchapp1 launchapp2 launchmail mediaplaypause mediaselect mediastop
        mediatracknext mediatrackprevious power sleep audiovolumedown audiovolumemute audiovolumeup wakeup copy cut paste
        """.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select((name, index) => (name, index))
        .ToDictionary(entry => entry.name, entry => entry.index);

    internal static int KeyCode(PhysicalKey key) =>
        KeyCodes.GetValueOrDefault(Enum.GetName(key)?.ToLowerInvariant() ?? "", 0);

    internal static ushort Mods(KeyModifiers modifiers) => (ushort)(
        (modifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0) | (modifiers.HasFlag(KeyModifiers.Control) ? 2 : 0) |
        (modifiers.HasFlag(KeyModifiers.Alt) ? 4 : 0) | (modifiers.HasFlag(KeyModifiers.Meta) ? 8 : 0));

    [DllImport(Library)] private static extern nint gav_vt_new(ushort columns, ushort rows, nuint scrollbackBytes, nint write, nint context);
    [DllImport(Library)] private static extern void gav_vt_free(nint vt);
    [DllImport(Library)] private static extern void gav_vt_set_clipboard_write(nint vt, nint copy);
    [DllImport(Library)] private static extern void gav_vt_write(nint vt, byte* data, nuint length);
    [DllImport(Library)] private static extern void gav_vt_resize(nint vt, ushort columns, ushort rows, uint cellWidth, uint cellHeight);
    [DllImport(Library)] private static extern void gav_vt_set_colors(nint vt, uint* colors);
    [DllImport(Library)] private static extern void gav_vt_set_option_as_alt(nint vt, [MarshalAs(UnmanagedType.I1)] bool value);
    [DllImport(Library)][return: MarshalAs(UnmanagedType.I1)] private static extern bool gav_vt_snapshot(nint vt, Frame* frame);
    [DllImport(Library)] private static extern nuint gav_vt_key(nint vt, int action, int key, ushort mods, ushort consumed, [MarshalAs(UnmanagedType.LPUTF8Str)] string? text, uint unshifted, byte* output, nuint capacity);
    [DllImport(Library)][return: MarshalAs(UnmanagedType.I1)] private static extern bool gav_vt_mouse(nint vt, int action, int button, ushort mods, float x, float y, byte* output, nuint capacity, out nuint written);
    [DllImport(Library)] private static extern nuint gav_vt_paste(nint vt, byte* text, nuint length, byte* output, nuint capacity);
    [DllImport(Library)] private static extern nuint gav_vt_focus(nint vt, [MarshalAs(UnmanagedType.I1)] bool gained, byte* output, nuint capacity);
    [DllImport(Library)] private static extern void gav_vt_scroll(nint vt, long delta);
    [DllImport(Library)][return: MarshalAs(UnmanagedType.I1)] private static extern bool gav_vt_select(nint vt, int kind, double x, double y, ulong nanoseconds, int flags);
    [DllImport(Library)] private static extern void gav_vt_select_all(nint vt);
    [DllImport(Library)][return: MarshalAs(UnmanagedType.I1)] private static extern bool gav_vt_jump_to_prompt(nint vt, int delta);
    [DllImport(Library)] private static extern nuint gav_vt_failed_rows(nint vt, ushort* rows, nuint capacity);
    [DllImport(Library)] private static extern nuint gav_vt_prompt_click(nint vt, double x, double y, byte* output, nuint capacity);
    [DllImport(Library)] private static extern void gav_vt_set_triple_output(nint vt, [MarshalAs(UnmanagedType.I1)] bool value);
    [DllImport(Library)] private static extern void gav_vt_clear_selection(nint vt);
    [DllImport(Library)] private static extern nuint gav_vt_selection_text(nint vt, byte* output, nuint capacity);
    [DllImport(Library)] private static extern nuint gav_vt_hyperlink(nint vt, ushort x, ushort y, byte* output, nuint capacity);
    [DllImport(Library)] private static extern int gav_vt_mouse_shape(nint vt);
    [DllImport(Library)] private static extern nuint gav_vt_screen_text(nint vt, byte* output, nuint capacity);
}