using System.Runtime.InteropServices;
using System.Text;

using Avalonia.Input;

using SkiaSharp;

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

// Mirrors gav_vt_image.
[StructLayout(LayoutKind.Sequential)]
internal record struct ImagePlacement
{
    public ulong Generation;
    public uint Id;
    public ImageLayer Layer;
    public int Column, Row;
    public uint OffsetX, OffsetY, Width, Height;
    public uint SourceX, SourceY, SourceWidth, SourceHeight;
}

/// <summary>Where an image goes in a row's drawing order, as GhosttyImageLayer.</summary>
internal enum ImageLayer { BelowBackground, BelowText, AboveText }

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
    public ImagePlacement* Images;
    public nuint ImageCount;
}

/// <summary>
/// One libghostty-vt terminal. <see cref="Write"/> may run on any thread, so program output is parsed off the UI thread;
/// everything else belongs to the UI thread. Every native call holds one lock, which a writer takes for a short slice at a
/// time and no callback runs under: replies and copied text are delivered once it is released.
/// </summary>
internal sealed unsafe class Vt : IDisposable
{
    private const string Library = "GhosttyAvaloniaVt";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] scratch = new byte[4096];
    /// <summary>What one screen's images may take: the Ghostty app's image-storage-limit. Nothing is used until a program sends one.</summary>
    internal const ulong ImageStorageLimit = 320_000_000;
    // The largest side of a PNG decoded here; Kitty graphics itself refuses larger images.
    private const int MaxImageSide = 10_000;
    static Vt() => gav_vt_set_png_decoder((nint)(delegate* unmanaged<byte*, nuint, uint*, uint*, byte*, byte>)&DecodePng);

    [UnmanagedCallersOnly]
    private static byte DecodePng(byte* data, nuint length, uint* width, uint* height, byte* rgba)
    {
        try
        {
            using var bytes = SKData.Create((nint)data, (int)length);
            using var codec = SKCodec.Create(bytes);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png) return 0;
            var size = codec.Info.Size;
            if (size.Width is <= 0 or > MaxImageSide || size.Height is <= 0 or > MaxImageSide) return 0;
            *width = (uint)size.Width;
            *height = (uint)size.Height;
            if (rgba is null) return 1;
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            return codec.GetPixels(info, (nint)rgba) is SKCodecResult.Success or SKCodecResult.IncompleteInput ? (byte)1 : (byte)0;
        }
        // Nothing may unwind into native code; a PNG that cannot be decoded is refused.
        catch (Exception) { return 0; }
    }

    private GCHandle self;
    private nint handle;
    // Parsed in one hold of the lock, so the UI thread never waits longer than one slice.
    private const int Slice = 4096;
    private readonly Lock gate = new();
    private int waiting;
    private bool abandoned;
    // A macOS clipboard prompt runs on the UI thread while the writer holds the lock, so the UI must not wait for it.
    private volatile bool prompting;
    private List<(bool Clipboard, byte[] Data)>? pending;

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
            gav_vt_set_prompt(handle, (nint)(delegate* unmanaged<nint, byte, void>)&OnPrompt);
            var temporary = Encoding.UTF8.GetBytes(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
            fixed (byte* directory = temporary) gav_vt_set_images(handle, ImageStorageLimit, directory, (nuint)temporary.Length);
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
        if (GCHandle.FromIntPtr(context).Target is Vt vt) (vt.pending ??= []).Add((false, new ReadOnlySpan<byte>(data, (int)length).ToArray()));
    }

    [UnmanagedCallersOnly]
    private static void OnCopy(nint context, byte* data, nuint length)
    {
        if (GCHandle.FromIntPtr(context).Target is Vt vt) (vt.pending ??= []).Add((true, new ReadOnlySpan<byte>(data, (int)length).ToArray()));
    }

    [UnmanagedCallersOnly]
    private static void OnPrompt(nint context, byte active)
    {
        if (GCHandle.FromIntPtr(context).Target is Vt vt) vt.prompting = active != 0;
    }

    private readonly ref struct Held(Vt? vt)
    {
        internal bool Ok => vt is not null;
        public void Dispose() => vt?.gate.Exit();
    }

    // The UI thread's way in. It gets nothing while a clipboard prompt holds the terminal, and after disposal.
    private Held Enter()
    {
        Interlocked.Increment(ref waiting);
        try
        {
            while (!gate.TryEnter(5))
                if (prompting) return new(null);
        }
        finally { Interlocked.Decrement(ref waiting); }
        if (handle != 0 && !abandoned) return new(this);
        gate.Exit();
        return new(null);
    }

    private void Deliver(List<(bool Clipboard, byte[] Data)>? produced)
    {
        foreach (var (clipboard, data) in produced ?? [])
        {
            if (!clipboard) Reply(data);
            // Invalid UTF-8 is ignored, as the native bridge does.
            else try { Copy?.Invoke(StrictUtf8.GetString(data)); }
                catch (DecoderFallbackException) { }
        }
    }

    // Under the lock: what the call that just ran produced.
    private List<(bool, byte[])>? Take()
    {
        var produced = pending;
        pending = null;
        return produced;
    }

    internal void Write(ReadOnlySpan<byte> data)
    {
        for (var offset = 0; offset < data.Length; offset += Slice)
        {
            var slice = data.Slice(offset, Math.Min(Slice, data.Length - offset));
            // The UI thread goes first: a flood must not keep it off the lock.
            while (Volatile.Read(ref waiting) != 0) Thread.Yield();
            List<(bool, byte[])>? produced;
            lock (gate)
            {
                if (handle == 0) return;
                fixed (byte* bytes = slice) gav_vt_write(handle, bytes, (nuint)slice.Length);
                produced = Take();
                if (abandoned) { Free(); return; }
            }
            Deliver(produced);
        }
    }

    internal void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        List<(bool, byte[])>? produced;
        using (var held = Enter())
        {
            if (!held.Ok) return;
            gav_vt_resize(handle, (ushort)columns, (ushort)rows, (uint)cellWidth, (uint)cellHeight);
            produced = Take();
        }
        Deliver(produced);
    }

    internal void SetColors(TerminalColors colors)
    {
        List<(bool, byte[])>? produced;
        using (var held = Enter())
        {
            if (!held.Ok) return;
            fixed (uint* values = colors.Vt()) gav_vt_set_colors(handle, values);
            produced = Take();
        }
        Deliver(produced);
    }

    internal bool OptionAsAlt { set { using var held = Enter(); if (held.Ok) gav_vt_set_option_as_alt(handle, value); } }

    /// <param name="images">Gains the pixels of the frame's images it lacks, and drops those no longer shown.</param>
    internal bool Snapshot(out Frame frame, TerminalImages? images = null)
    {
        frame = default;
        using var held = Enter();
        // The frame's arrays are the render state's own, which parsing leaves alone until the next snapshot.
        fixed (Frame* pointer = &frame)
            if (!held.Ok || !gav_vt_snapshot(handle, pointer)) return false;
        if (images is null) return true;
        images.Begin(new ReadOnlySpan<ImagePlacement>(frame.Images, (int)frame.ImageCount));
        foreach (var placement in images.Placements)
        {
            if (images.Keep(placement.Id, placement.Generation)) continue;
            uint width, height;
            int format;
            byte* data;
            nuint length;
            // Under the same hold as the snapshot, so the placement's image cannot have been replaced.
            if (gav_vt_image_pixels(handle, placement.Id, placement.Generation, &width, &height, &format, &data, &length))
                images.Add(placement.Id, placement.Generation, (int)width, (int)height, format, new ReadOnlySpan<byte>(data, (int)length));
        }
        images.End();
        return true;
    }

    /// <summary>Advances Kitty animations; the delay until the next frame, or null when none plays.</summary>
    internal TimeSpan? Animate(long milliseconds)
    {
        using var held = Enter();
        var delay = held.Ok ? gav_vt_animate(handle, (ulong)milliseconds) : -1;
        return delay < 0 ? null : TimeSpan.FromMilliseconds(delay);
    }

    internal void Scroll(long rows) { using var held = Enter(); if (held.Ok) gav_vt_scroll(handle, rows); }

    /// <summary>A selection press, drag or release. True when a press extended the selection instead of starting one.</summary>
    internal bool Select(int kind, double x, double y, ulong nanoseconds, SelectFlags flags = 0)
    {
        using var held = Enter();
        return held.Ok && gav_vt_select(handle, kind, x, y, nanoseconds, (int)flags);
    }

    internal void SelectAll() { using var held = Enter(); if (held.Ok) gav_vt_select_all(handle); }
    internal bool JumpToPrompt(int delta) { using var held = Enter(); return held.Ok && gav_vt_jump_to_prompt(handle, delta); }

    // The arrow keys that move the shell's cursor to a clicked input cell, or nothing when the click is not at a prompt.
    internal ReadOnlySpan<byte> PromptClick(double x, double y)
    {
        using var held = Enter();
        if (!held.Ok) return default;
        fixed (byte* output = scratch) return scratch.AsSpan(0, (int)gav_vt_prompt_click(handle, x, y, output, (nuint)scratch.Length));
    }

    private readonly ushort[] failedRows = new ushort[256];

    // Viewport rows whose command exited non-zero.
    internal ReadOnlySpan<ushort> FailedRows()
    {
        using var held = Enter();
        if (!held.Ok) return default;
        fixed (ushort* rows = failedRows) return failedRows.AsSpan(0, (int)gav_vt_failed_rows(handle, rows, (nuint)failedRows.Length));
    }

    internal bool TripleClickSelectsOutput { set { using var held = Enter(); if (held.Ok) gav_vt_set_triple_output(handle, value); } }

    internal void ClearSelection() { using var held = Enter(); if (held.Ok) gav_vt_clear_selection(handle); }

    internal ReadOnlySpan<byte> Key(int action, int key, ushort mods, ushort consumed, string? text, uint unshifted)
    {
        using var held = Enter();
        if (!held.Ok) return default;
        fixed (byte* output = scratch)
            return scratch.AsSpan(0, (int)gav_vt_key(handle, action, key, mods, consumed, text, unshifted, output, (nuint)scratch.Length));
    }

    // Null when the terminal does not track the mouse.
    internal ReadOnlySpan<byte> Mouse(int action, int button, ushort mods, float x, float y, out bool tracked)
    {
        tracked = false;
        using var held = Enter();
        if (!held.Ok) return default;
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
        using var held = Enter();
        if (!held.Ok) return [];
        fixed (byte* input = bytes)
        fixed (byte* encoded = output)
            return output.AsSpan(0, (int)gav_vt_paste(handle, input, (nuint)bytes.Length, encoded, (nuint)output.Length)).ToArray();
    }

    internal ReadOnlySpan<byte> Focus(bool gained)
    {
        using var held = Enter();
        if (!held.Ok) return default;
        fixed (byte* output = scratch) return scratch.AsSpan(0, (int)gav_vt_focus(handle, gained, output, (nuint)scratch.Length));
    }

    /// <summary>The OSC 8 URI of a viewport cell from the last snapshot; null without one or for invalid UTF-8.</summary>
    internal string? Hyperlink(int column, int row)
    {
        using var held = Enter();
        if (!held.Ok) return null;
        var length = (int)gav_vt_hyperlink(handle, (ushort)column, (ushort)row, null, 0);
        if (length == 0) return null;
        var buffer = new byte[length];
        fixed (byte* output = buffer) length = (int)gav_vt_hyperlink(handle, (ushort)column, (ushort)row, output, (nuint)buffer.Length);
        try { return length == buffer.Length ? StrictUtf8.GetString(buffer) : null; }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>The pointer shape the program asked for with OSC 22, as Ghostty's mouse shape number.</summary>
    internal int MouseShape
    {
        get
        {
            using var held = Enter();
            // GHOSTTY_MOUSE_SHAPE_TEXT, the terminal's own default.
            return held.Ok ? gav_vt_mouse_shape(handle) : 8;
        }
    }

    internal string SelectionText() => Text(true);
    internal string ScreenText() => Text(false);

    private string Text(bool selection)
    {
        using var held = Enter();
        if (!held.Ok) return "";
        var length = (int)Read(null, 0);
        if (length == 0) return "";
        var buffer = new byte[length];
        fixed (byte* output = buffer) length = (int)Read(output, (nuint)buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, Math.Min(length, buffer.Length));
        nuint Read(byte* output, nuint capacity) => selection ? gav_vt_selection_text(handle, output, capacity) : gav_vt_screen_text(handle, output, capacity);
    }

    public void Dispose()
    {
        using var held = Enter();
        // A writer holding the lock for a clipboard prompt frees the terminal when it comes back.
        if (held.Ok) Free();
        else if (handle != 0) abandoned = true;
    }

    private void Free()
    {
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
    [DllImport(Library)] private static extern void gav_vt_set_prompt(nint vt, nint prompt);
    [DllImport(Library)] private static extern void gav_vt_set_png_decoder(nint decoder);
    [DllImport(Library)] private static extern void gav_vt_set_images(nint vt, ulong limit, byte* temporary, nuint length);
    [DllImport(Library)][return: MarshalAs(UnmanagedType.I1)] private static extern bool gav_vt_image_pixels(nint vt, uint id, ulong generation, uint* width, uint* height, int* format, byte** data, nuint* length);
    [DllImport(Library)] private static extern long gav_vt_animate(nint vt, ulong milliseconds);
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