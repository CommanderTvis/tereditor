using System.Threading.Channels;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

using Ghostty.Avalonia;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.UI.Rendering;

namespace Tereditor.UI.Terminal;

// The Skia renderer: libghostty-vt in the app, attached straight to the host session without a relay. It is
// also every renderer's view of a terminal another client holds: the holder's grid at its real size, scrolled
// from the top-left when the pane is smaller, taking no input and answering no terminal query.
internal sealed class SkiaTerminal : Border, ITerminalBackend, ITerminalResumeHint, ITerminalOutput
{
    public event Action? Output;
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource arranged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    // Input keeps its order across the asynchronous writes of a remote session.
    private readonly Channel<ReadOnlyMemory<byte>> input = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new() { SingleReader = true });
    private readonly ITerminalService terminals;
    private readonly TerminalLaunch launch;
    private readonly GhosttySkiaView terminal;
    private ITerminalSession? session;
    private bool disposed;
    private readonly double baseFontSize;
    private double fontSizeOffset;

    internal SkiaTerminal(TerminalLaunch launch, ITerminalService terminals, TerminalResumeHint? resumeHint = null)
    {
        ResumeHint = resumeHint ?? new();
        this.launch = launch; this.terminals = terminals;
        Focusable = true;
        SizeChanged += (_, _) => { if (Watching && OperatingSystem.IsAndroid()) FitWatchedFont(); };
        try
        {
            terminal = new GhosttySkiaView
            {
                Typeface = TerminalTheme.Typeface.Value,
                Colors = TerminalTheme.Colors(),
                // The host stores a pasted image: the program that reads the path runs there, not on this computer.
                SaveClipboardImage = bytes => terminals.SaveClipboardImageAsync(launch.SessionId, bytes, lifetime.Token).AsTask(),
                Name = "TerminalSkiaView",
                ResolveFileLinks = (text, token) => TerminalFileLinks.Resolve(terminals, launch, text, token),
                ResolveHighlightedLinks = (text, token) => TerminalFileLinks.Resolve(terminals, launch, text, token),
                OpenFileLink = launch.OpenFileLink
            };
        }
        catch (DllNotFoundException)
        {
            throw new TerminalStartException("The Skia terminal renderer is not available on this platform.");
        }
        baseFontSize = terminal.FontSize;
        terminal.Input += (_, data) => { if (!Watching) input.Writer.TryWrite(data); };
        terminal.UserInput += (_, _) => ResumeHint.Dismiss();
        terminal.GridResized += (_, size) => { if (session is { Watching: false } attached) _ = Resize(attached, size); };
        terminal.CellSizeChanged += (_, _) => { if (session is { Watching: false } attached) _ = Resize(attached, terminal.Size); };
        terminal.LayoutUpdated += Arranged;
        if (OperatingSystem.IsAndroid())
        {
            var panel = new DockPanel();
            var keys = new TerminalKeyBar(terminal);
            KeyBar = keys;
            DockPanel.SetDock(keys, Dock.Bottom);
            panel.Children.Add(keys);
            panel.Children.Add(terminal);
            Child = panel;
        }
        else Child = terminal;
        Ui.ThemeChanged += UpdateColors;
        Started = StartAsync();
    }

    public Control View => this;
    public TerminalResumeHint ResumeHint { get; }
    public Task Started { get; }
    public Task<int> Exited => exited.Task;
    public Task Detached => detached.Task;
    public bool Yielded { get; private set; }
    public bool Watching { get; private set; }
    internal GhosttySkiaView Terminal => terminal;
    internal TerminalKeyBar? KeyBar { get; }

    // The shell starts at the grid's real size, so its first prompt and the replay fit the view.
    private void Arranged(object? sender, EventArgs e)
    {
        if (terminal.Bounds.Width <= 0) return;
        terminal.LayoutUpdated -= Arranged;
        arranged.TrySetResult();
    }

    private async Task StartAsync()
    {
        await arranged.Task.WaitAsync(lifetime.Token);
        var size = terminal.Size;
        ITerminalSession attached;
        try
        {
            attached = await terminals.AttachAsync(new(launch.SessionId, launch.WorkspaceRoot, launch.ClientId, size.Columns, size.Rows)
            { TabKey = launch.TabKey, Yield = launch.Yield, Watch = launch.Yield, Program = launch.Program, DirectoryFrom = launch.DirectoryFrom }, lifetime.Token);
        }
        catch (Exception error) when (RemoteErrors.IsTransport(error)) { throw new TerminalStartException(error.Message); }
        if (disposed) { await attached.DisposeAsync(); throw new ObjectDisposedException(nameof(SkiaTerminal)); }
        session = attached;
        Yielded = launch.Yield && attached.Detached.IsCompleted;
        if (attached.Watching)
        {
            Watch(attached.Grid);
            // The layout pass that applies the holder's grid runs before the replay, which is positioned on it.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        }
        await Task.Run(() =>
        {
            // In pieces, so that closing the pane stops a long replay.
            for (var offset = 0; offset < attached.Replay.Length; offset += 64 * 1024)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                terminal.Write(attached.Replay.Span.Slice(offset, Math.Min(64 * 1024, attached.Replay.Length - offset)));
            }
        }, lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        // Also when the grid is as asked: the shell does not know the pixel size yet, and nothing is signaled when it already does.
        if (!Watching) _ = Resize(attached, terminal.Size);
        _ = Task.Run(() => Pump(attached));
        _ = Task.Run(() => Send(attached));
    }

    // The surface leaves the keyboard and the pointer alone, so nothing reaches the shell and no soft keyboard
    // opens for it; the scroller around it takes the pan and wheel gestures.
    private void Watch((int Columns, int Rows) grid)
    {
        Watching = true;
        terminal.FixedGrid = new(grid.Columns, grid.Rows);
        terminal.Focusable = false; terminal.IsHitTestVisible = false;
        terminal.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        terminal.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        Focusable = false;
        if (Child is DockPanel panel) panel.Children.Remove(terminal);
        Child = null;
        Child = new ScrollViewer
        {
            Name = "TerminalWatched",
            Content = terminal,
            Background = Ui.Terminal,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        // Replay contains absolute cursor positions from the holder. Apply its grid before parsing any
        // bytes, rather than waiting for the next layout pass on this client's smaller viewport.
        terminal.UpdateLayout();
        if (OperatingSystem.IsAndroid()) FitWatchedFont();
    }

    internal void FitWatchedFont()
    {
        if (!Watching || Bounds.Width <= 0 || terminal.Bounds.Width <= terminal.Padding.Left + terminal.Padding.Right) return;
        var padding = terminal.Padding.Left + terminal.Padding.Right;
        var size = Math.Clamp(terminal.FontSize * Math.Max(0, Bounds.Width - padding) / (terminal.Bounds.Width - padding), 10, 13);
        if (Math.Abs(size - terminal.FontSize) < .05) return;
        terminal.FontSize = size;
        terminal.UpdateLayout();
    }

    private async Task Pump(ITerminalSession attached)
    {
        try
        {
            // A revived agent's command is typed once the shell has printed something, so it never lands before the prompt.
            var prefill = attached.Prefill;
            var grid = attached.Grid;
            // Bytes are parsed here, off the UI thread, as they are read: a slow parser backpressures the host.
            await foreach (var chunk in attached.ReadAsync(lifetime.Token))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                // A holder's resize stays ordered with the bytes it describes, including empty updates.
                if (Watching && attached.Grid != grid)
                {
                    grid = attached.Grid;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        terminal.FixedGrid = new(grid.Columns, grid.Rows);
                        terminal.UpdateLayout();
                        if (OperatingSystem.IsAndroid()) FitWatchedFont();
                    }, DispatcherPriority.Background);
                }
                if (chunk.IsEmpty) continue;
                terminal.Write(chunk.Span);
                AnnounceOutput();
                if (prefill is not null && !Watching)
                {
                    await attached.WriteAsync(System.Text.Encoding.UTF8.GetBytes(prefill.Text + (prefill.Submit ? "\r" : "")), lifetime.Token);
                    ResumeHint.Delivered(prefill);
                    prefill = null;
                }
            }
            if (attached.Detached.IsCompleted) { detached.TrySetResult(); return; }
            exited.TrySetResult(await attached.Exit);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            var message = RemoteErrors.IsTransport(error) ? "The terminal connection was lost: " + error.Message : error.Message;
            exited.TrySetException(new TerminalStartException(message));
        }
    }

    private int outputAnnounced;

    // Listeners live on the UI thread; a flood queues one call, not one for each read.
    private void AnnounceOutput()
    {
        if (Output is null || Interlocked.Exchange(ref outputAnnounced, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref outputAnnounced, 0);
            if (!disposed) Output?.Invoke();
        }, DispatcherPriority.Background);
    }

    private async Task Send(ITerminalSession attached)
    {
        try
        {
            await foreach (var data in input.Reader.ReadAllAsync(lifetime.Token)) await attached.WriteAsync(data, lifetime.Token);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { exited.TrySetException(new TerminalStartException("Terminal input failed: " + error.Message)); }
    }

    private async Task Resize(ITerminalSession attached, TerminalSize size)
    {
        try
        {
            // The pixel size goes with the grid: programs that size images read it from the shell's window size.
            var (width, height) = terminal.PixelSize;
            await attached.ResizeWithPixelsAsync(size.Columns, size.Rows, width, height, lifetime.Token);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { exited.TrySetException(new TerminalStartException("Terminal resize failed: " + error.Message)); }
    }

    private void UpdateColors() => terminal.Colors = TerminalTheme.Colors();

    public ValueTask<TerminalShellStatus?> ShellStatusAsync() =>
        session is null ? ValueTask.FromResult<TerminalShellStatus?>(null) : terminals.ShellStatusAsync(launch.SessionId);

    public ValueTask<bool> IsBusyAsync() =>
        exited.Task.IsCompleted || detached.Task.IsCompleted || session is null ? ValueTask.FromResult(false) : terminals.IsBusyAsync(launch.SessionId);
    public ValueTask<bool> IsPasswordInputAsync() =>
        exited.Task.IsCompleted || detached.Task.IsCompleted || session is null || Watching ? ValueTask.FromResult(false) : terminals.IsPasswordInputAsync(launch.SessionId);

    public ValueTask CloseAsync() => terminals.CloseAsync(launch.SessionId);

    public void FocusTerminal() => terminal.FocusTerminal();

    public void Write(string data) { if (!Watching) { if (data.Length > 0) ResumeHint.Dismiss(); input.Writer.TryWrite(System.Text.Encoding.UTF8.GetBytes(data)); } }

    public void Paste(string text) { if (!Watching && text.Length > 0) { ResumeHint.Dismiss(); terminal.Paste(text); } }

    public string ReadScreen() => terminal.ReadScreen();

    public string ReadScreen(bool omitFaint) => omitFaint ? terminal.ReadViewport(omitFaint: true) : terminal.ReadScreen();

    public void SetAgentNewline(bool enabled) => terminal.AgentNewline = enabled;

    // A watched grid keeps the holder's size: the cells grow or shrink and the scroller takes the rest. On Android the
    // watched font is fitted to the pane instead, so an offset there waits until this view holds the terminal.
    public void SetFontSizeOffset(double points)
    {
        if (fontSizeOffset == points) return;
        fontSizeOffset = points;
        if (Watching && OperatingSystem.IsAndroid()) return;
        terminal.FontSize = Math.Max(1, baseFontSize + points);
    }

    public void SetMenuExtras(Func<IEnumerable<Control>>? items) => terminal.MenuExtras = items;

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (e.Source == this) FocusTerminal();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ResumeHint.Dismiss();
        Ui.ThemeChanged -= UpdateColors;
        lifetime.Cancel();
        input.Writer.TryComplete();
        if (session is not null) _ = session.DisposeAsync().AsTask();
        terminal.Dispose();
    }
}