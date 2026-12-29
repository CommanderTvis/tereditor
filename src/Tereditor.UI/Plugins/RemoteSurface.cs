using System.Text;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Isolation;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The client's control for one surface of an external plugin: the plugin's control
/// renders in its process on the host, and this shows its pixels. Frames are decoded off the UI thread and drawn 1:1 at
/// device pixels; the surface's size, scale and the kit theme go to the plugin, and pointer, wheel, key, text and
/// focus come back in. The plugin's popups (menus, flyouts, tooltips) show in a layer of their own over the cell of the
/// child that holds this control, so they reach past its slot but not past that cell, and stay under the app's dialogs
/// and Settings above it. A popup shows only when it opens shortly after input to the surface or its popups; a press
/// elsewhere in the app, focus leaving or the window deactivating hides every popup, and Escape the newest that takes
/// input, whether or not the plugin closes them. A window the plugin opens shows in the same layer as a dialog in a
/// frame that names the plugin, centered and never larger than the layer, with a close button that removes it at once whether or
/// not the plugin closes it; it takes keys while focused, and only the plugin's own views wait for it. The cursor the plugin shows over a view shows here too, and while a text field of the plugin has
/// focus the app's input method composes for it. Detached for longer than a moment, the surface closes; attached
/// again, it opens a new one, for which the plugin makes its control again.
/// </summary>
internal sealed class RemoteSurface : Decorator
{
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);
    private const long InputWindowMs = 2000;

    private readonly Func<IPluginSurface> open;
    private readonly string plugin;
    private readonly RemoteInputClient input;
    // On the UI thread: what each top-level of the surface (0) and its popups reported about a focused text field.
    private readonly Dictionary<int, SurfaceIme> carets = [];
    private readonly Lock gate = new();
    private readonly DispatcherTimer closing;
    private IPluginSurface surface = null!;
    private readonly FrameImage main = new();
    // Under the gate: the pixels of each open popup, by its number.
    private readonly Dictionary<int, FrameImage> images = [];
    // On the UI thread: each open popup's control.
    private readonly Dictionary<int, RemotePopup> popups = [];
    // Under the gate: the highest popup number seen open; a number at or below it that is not shown never shows.
    private int seenPopup;
    // The tick count until which a popup that opens may show: input to the surface or its popups extends it.
    private long popupsUntil;
    private Canvas? layer;
    private TopLevel? top;
    private Size wanted, sent;
    private double sentScale;
    private bool closed;

    /// <param name="open">Opens the surface.</param>
    /// <param name="plugin">The plugin's name, which frames its dialogs.</param>
    /// <param name="pluginId">The plugin's id, the surface's tag: a rebuilt panel gives keyboard focus back to a control of the
    /// same name and tag, so focus on one plugin's view never moves to another plugin's.</param>
    public RemoteSurface(Func<IPluginSurface> open, string plugin = "", string pluginId = "")
    {
        Tag = pluginId;
        this.open = open;
        this.plugin = plugin;
        input = new RemoteInputClient(this, this, 0);
        Tree = new RemoteTree(this, (kind, node, text) => Send(kind, text: text, node: node));
        // The app's input method composes for the plugin while one of its text fields has focus.
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => { if (Composing() is not null) e.Client = input; });
        Name = "PluginSurface";
        Focusable = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, Dragged);
        AddHandler(DragDrop.DragOverEvent, Dragged);
        AddHandler(DragDrop.DragLeaveEvent, Dragged);
        AddHandler(DragDrop.DropEvent, Dragged);
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, Avalonia.Media.Imaging.BitmapInterpolationMode.None);
        closing = new DispatcherTimer(CloseGrace, DispatcherPriority.Background, (_, _) => Close());
        Open();
    }

    /// <summary>Makes the views of <paramref name="entry"/>'s plugin, named and tagged by it.</summary>
    internal static Func<Func<IPluginSurface>, Control> For(Tereditor.Plugins.Api.PluginRosterEntry entry) => open => new RemoteSurface(open, entry.Label, entry.Id);

    /// <summary>The surface shown now; a new one after the last closed while detached.</summary>
    internal IPluginSurface Surface => surface;
    /// <summary>Frames applied, moves applied and the tile bytes of the last frame that moved pixels, for the checks.</summary>
    internal int Frames { get; private set; }
    internal int Moves { get; private set; }
    internal int MovedFrameBytes { get; private set; }
    internal int MovedFrameTiles { get; private set; }
    /// <summary>The size and scale last sent to the plugin's process, for the checks.</summary>
    internal (Size Size, double Scale) Sent => (sent, sentScale);
    /// <summary>Keyframes applied, for the checks.</summary>
    internal int Keyframes { get; private set; }
    /// <summary>The scale of the last frame applied, for the checks.</summary>
    internal double FrameScale { get; private set; }

    /// <summary>The decoded pixels (premultiplied BGRA) and their size, for the checks.</summary>
    internal (int Width, int Height, byte[] Pixels) Snapshot()
    {
        lock (gate) return main.Snapshot();
    }

    /// <summary>The popups shown now, dialogs among them, for the checks.</summary>
    internal IReadOnlyCollection<RemotePopup> Popups => popups.Values;

    /// <summary>The accessibility tree the plugin described for the surface, which this control's peer shows.</summary>
    internal RemoteTree Tree { get; }

    protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new RemoteTree.HostPeer(this, Tree, () => plugin.Length == 0 ? "Plugin view" : plugin);

    /// <summary>The input method client the app's input method composes into, for the checks.</summary>
    internal TextInputMethodClient InputClient => input;

    /// <summary>A popup's decoded pixels and their size, for the checks; empty once it closed.</summary>
    internal (int Width, int Height, byte[] Pixels) Snapshot(int popup)
    {
        lock (gate) return images.TryGetValue(popup, out var image) ? image.Snapshot() : (0, 0, []);
    }

    /// <summary>The kit theme a plugin's surfaces render under, as JSON with colours as <c>#aarrggbb</c>.</summary>
    internal static string ThemeJson()
    {
        var theme = Tereditor.Plugins.UI.Kit.Ui.Theme;
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("id", theme.Id);
            json.WriteString("label", theme.Label);
            json.WriteNumber("order", theme.Order);
            json.WriteString("appearance", theme.Appearance);
            json.WriteString("contrast", theme.Contrast);
            json.WriteStartObject("colors");
            foreach (var (key, color) in theme.Colors.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                if (color is { } value) json.WriteString(key, value.ToString());
                else json.WriteNull(key);
            json.WriteEndObject();
            json.WriteStartArray("ansi");
            foreach (var color in theme.Ansi) json.WriteStringValue(color.ToString());
            json.WriteEndArray();
            json.WriteStartObject("syntax");
            foreach (var (key, color) in theme.Syntax.OrderBy(pair => pair.Key, StringComparer.Ordinal)) json.WriteString(key, color.ToString());
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // A new surface from the plugin's factory, starting from no pixels; its own pump reads it.
    private void Open()
    {
        var opened = open();
        lock (gate)
        {
            surface = opened;
            main.Reset();
            DropImages();
            seenPopup = 0;
        }
        ClearPopups();
        Tree.Clear();
        carets.Clear();
        Cursor = null;
        _ = Task.Run(() => PumpAsync(opened));
    }

    private async Task PumpAsync(IPluginSurface mine)
    {
        string? failure;
        try
        {
            var bytes = 0;
            var moves = 0;
            var tiles = 0;
            // By top-level: when the renderer drew its last frame presented.
            var earlier = new Dictionary<int, Task>();
            await foreach (var message in mine.Events.ReadAllAsync().ConfigureAwait(false))
            {
                if (message is SurfaceLeft left)
                {
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface)) Leave(left.Backward); });
                    continue;
                }
                if (message is SurfaceClipboardChanged { Text: var copied })
                {
                    // Only a copy the user just asked for reaches the app's clipboard, as with popups.
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(mine, surface) && !closed && Environment.TickCount64 <= Volatile.Read(ref popupsUntil))
                            _ = CopyAsync(copied);
                    });
                    continue;
                }
                if (message is SurfaceDragStarted { Text: var dragged })
                {
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface) && !closed) _ = DragOutAsync(dragged); });
                    continue;
                }
                if (message is SurfaceCursorChanged { Cursor: var cursor })
                {
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface) && !closed) Point(cursor); });
                    continue;
                }
                if (message is SurfaceImeChanged { Ime: var ime })
                {
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface) && !closed) Caret(ime); });
                    continue;
                }
                if (message is SurfaceAutomationChanged { Automation: var tree })
                {
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface) && !closed) Described(tree); });
                    continue;
                }
                if (message is SurfacePopupChanged { Placement: var placement })
                {
                    lock (gate)
                    {
                        if (!ReferenceEquals(mine, surface)) break;
                        // The UI thread draws a popup's image, so only it lets go of the image's bitmap and slots.
                        if (!placement.Open && images.Remove(placement.Popup, out var closedImage))
                            Dispatcher.UIThread.Post(() => { lock (gate) closedImage.Reset(); });
                        else if (!images.ContainsKey(placement.Popup) && placement.Popup > seenPopup)
                        {
                            // A popup hidden or refused before stays so; a new one shows only shortly after input, a dialog at any time.
                            seenPopup = placement.Popup;
                            if (placement.Dialog || Environment.TickCount64 <= Volatile.Read(ref popupsUntil)) images[placement.Popup] = new FrameImage();
                        }
                    }
                    Dispatcher.UIThread.Post(() => { if (ReferenceEquals(mine, surface) && !closed) Place(placement); });
                    continue;
                }
                SurfaceFrameHeader header;
                byte[] data;
                if (message is SurfaceSharedFrame shared)
                {
                    // Straight out of the shared slot into the frame's pixels; the buffer goes back to the host at once.
                    header = shared.Header;
                    data = [];
                    bool kept;
                    try { kept = ApplyShared(mine, shared); }
                    finally { shared.Buffer.Release(); }
                    if (!kept) break;
                }
                else
                {
                    (header, data) = (SurfaceFrame)message;
                    if (!Apply(mine, header, data)) break;
                }
                bytes += data.Length;
                moves += header.Moves.Count;
                tiles += header.Tiles.Count;
                if (!header.Last) continue;
                var (frameBytes, frameMoves, frameTiles) = (bytes, moves, tiles);
                (bytes, moves, tiles) = (0, 0, 0);
                if ((await Dispatcher.UIThread.InvokeAsync(() => new Presented(Present(mine, header, frameBytes, frameMoves, frameTiles)))).Drawn is not { } drawn) break;
                // A frame is acknowledged once the renderer drew the one before it, so the plugin draws the next frame while
                // this one waits for the display: frames follow the display's pace without waiting a whole frame each, and a
                // shared slot, written again only after two later frames, is no longer drawn by then.
                await Paced(earlier.GetValueOrDefault(header.Popup) ?? Task.CompletedTask).ConfigureAwait(false);
                earlier[header.Popup] = drawn;
                mine.Acknowledge(header.Sequence, header.Popup);
            }
            failure = null;
        }
        catch (InvalidDataException error)
        {
            failure = "The plugin sent a view the app cannot read.";
            Console.Error.WriteLine("Plugin surface: " + error.Message);
            await mine.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            failure = error.Message;
        }
        finally { Drain(mine); }
        Dispatcher.UIThread.Post(() =>
        {
            // A surface that closed while detached, or one a newer surface replaced, ends without a message.
            if (!ReferenceEquals(mine, surface) || closed) return;
            Fail(failure ?? "This view closed.");
        });
    }

    // Shared frames left unread when the pump stops still hold their buffers; letting go of them lets the mappings go.
    private static void Drain(IPluginSurface mine)
    {
        while (mine.Events.TryRead(out var left))
            if (left is SurfaceSharedFrame shared) shared.Buffer.Release();
    }

    private bool ApplyShared(IPluginSurface mine, SurfaceSharedFrame shared)
    {
        lock (gate)
        {
            if (!ReferenceEquals(mine, surface)) return false;
            var image = shared.Header.Popup == 0 ? main : images.GetValueOrDefault(shared.Header.Popup);
            if (image?.ApplyShared(shared.Header, shared.Buffer) == true && shared.Header.Popup == 0) Keyframes++;
        }
        return true;
    }

    // Moves first, then tiles, on the pump's thread; the UI thread copies the result once the frame's last message is in.
    // False once a newer surface replaced this one. A frame of a popup that closed meanwhile is dropped.
    private bool Apply(IPluginSurface mine, SurfaceFrameHeader header, byte[] data)
    {
        lock (gate)
        {
            if (!ReferenceEquals(mine, surface)) return false;
            var image = header.Popup == 0 ? main : images.GetValueOrDefault(header.Popup);
            if (image?.Apply(header, data) == true && header.Popup == 0) Keyframes++;
        }
        return true;
    }

    // Under the gate: a popup's pixels go, and with them its hold on a shared buffer.
    private void DropImage(int popup)
    {
        if (images.Remove(popup, out var image)) image.Reset();
    }

    private void DropImages()
    {
        foreach (var image in images.Values) image.Reset();
        images.Clear();
    }

    /// <summary>Pixels the last frame of the surface copied into its bitmap.</summary>
    internal long PresentedPixels { get; private set; }

    /// <summary>Milliseconds between the surface's last presented frames, for the checks' timing numbers.</summary>
    internal Queue<long> PresentGaps { get; } = new();

    private long lastPresent;

    /// <summary>How long an ack waits for the renderer to draw the frame before anyway: a view the renderer skips (covered or off screen) still takes frames, slowly.
    /// An ack without a draw can let a slow renderer draw a slot that is being rewritten: a torn frame, never unmapped memory.</summary>
    internal static readonly TimeSpan DrawnPatience = TimeSpan.FromMilliseconds(100);

    /// <summary>Frames acknowledged once the frame before was drawn, and those acknowledged after <see cref="DrawnPatience"/> without that draw, for the checks.</summary>
    internal int DrawnAcks { get; private set; }
    internal int UndrawnAcks { get; private set; }
    /// <summary>Milliseconds a frame's ack waited for the renderer to draw the frame before it, the last 240, for the checks' numbers.</summary>
    internal Queue<long> DrawWaits { get; } = new();

    private async Task Paced(Task drawn)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = drawn.IsCompleted ? drawn : await Task.WhenAny(drawn, Task.Delay(DrawnPatience)).ConfigureAwait(false);
        lock (DrawWaits)
        {
            if (first == drawn) DrawnAcks++;
            else UndrawnAcks++;
            if (DrawWaits.Count == 240) DrawWaits.Dequeue();
            DrawWaits.Enqueue(clock.ElapsedMilliseconds);
        }
    }

    private readonly record struct Presented(Task? Drawn);

    // Shows the frame whose last message came; null once a newer surface replaced this one, else when the renderer drew it.
    private Task? Present(IPluginSurface mine, SurfaceFrameHeader header, int bytes, int moves, int tiles)
    {
        if (closed || !ReferenceEquals(mine, surface)) return null;
        if (inputAt != 0)
        {
            if (InputToFrame.Count == 240) InputToFrame.Dequeue();
            InputToFrame.Enqueue((long)System.Diagnostics.Stopwatch.GetElapsedTime(inputAt).TotalMilliseconds);
            inputAt = 0;
        }
        Task drawn;
        if (header.Popup != 0)
        {
            lock (gate)
                drawn = images.TryGetValue(header.Popup, out var image) ? image.Present(header.Scale) : Task.CompletedTask;
            if (popups.TryGetValue(header.Popup, out var popup)) popup.InvalidateVisual();
            // A popup the app does not show is never drawn.
            else drawn = Task.CompletedTask;
            return drawn;
        }
        lock (gate)
        {
            drawn = main.Present(header.Scale);
            PresentedPixels = main.PresentedPixels;
            SharedShown = main.Shared;
        }
        var now = Environment.TickCount64;
        if (lastPresent > 0)
        {
            if (PresentGaps.Count == 240) PresentGaps.Dequeue();
            PresentGaps.Enqueue(now - lastPresent);
        }
        lastPresent = now;
        FrameScale = header.Scale;
        Frames++;
        Moves += moves;
        if (moves > 0) (MovedFrameBytes, MovedFrameTiles) = (bytes, tiles);
        var desired = new Size(header.DesiredWidth, header.DesiredHeight);
        if (desired != wanted)
        {
            wanted = desired;
            InvalidateMeasure();
        }
        InvalidateVisual();
        return drawn;
    }

    // On the UI thread: when the oldest input not yet followed by a frame was sent, as a stopwatch timestamp; 0 for none.
    private long inputAt;

    /// <summary>Milliseconds from a press, key or text sent to the plugin to the next frame shown, the last 240, for the checks.</summary>
    internal Queue<long> InputToFrame { get; } = new();

    /// <summary>Whether the surface's last frame is drawn straight from shared memory, for the checks.</summary>
    internal bool SharedShown { get; private set; }

    private void Fail(string text)
    {
        if (Child is not null) return;
        Child = new TextBlock { Name = "PluginSurfaceFailure", Text = text, Margin = new(12), TextWrapping = TextWrapping.Wrap, Foreground = Tereditor.Plugins.UI.Kit.Ui.Muted };
        lock (gate)
        {
            main.Reset();
            DropImages();
        }
        ClearPopups();
        Tree.Clear();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not null) return base.MeasureOverride(availableSize);
        return new Size(Math.Min(wanted.Width, availableSize.Width), Math.Min(wanted.Height, availableSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (!closed && Child is null && (finalSize != sent || scale != sentScale))
        {
            (sent, sentScale) = (finalSize, scale);
            surface.Resize(finalSize.Width, finalSize.Height, scale);
        }
        return arranged;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        main.Draw(context);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        closing.Stop();
        if (closed && Child is null) Reopen();
        Tereditor.Plugins.UI.Kit.Ui.ThemeChanged += PushTheme;
        PushTheme();
        top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        // A window moved to a monitor of another scale re-renders the surface at it.
        top.ScalingChanged += Rescaled;
        top.AddHandler(PointerPressedEvent, PressedAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
        if (top is WindowBase window) window.Deactivated += Deactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Tereditor.Plugins.UI.Kit.Ui.ThemeChanged -= PushTheme;
        if (top is not null)
        {
            top.ScalingChanged -= Rescaled;
            top.RemoveHandler(PointerPressedEvent, PressedAnywhere);
            if (top is WindowBase window) window.Deactivated -= Deactivated;
            top = null;
        }
        // Popups do not outlive the surface's place in the app. The layer leaves its panel after the tree is detached,
        // whose children are being walked now.
        Dismiss(later: true);
        RemoveLayer(later: true);
        if (!closed) closing.Start();
        base.OnDetachedFromVisualTree(e);
    }

    private void Rescaled(object? sender, EventArgs e) => InvalidateArrange();

    private void Deactivated(object? sender, EventArgs e) { held = null; Dismiss(); }

    // A press anywhere in the app outside this surface and its popups dismisses them, and still reaches what it pressed.
    private void PressedAnywhere(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual pressed) return;
        if (pressed == this || this.IsVisualAncestorOf(pressed) || popups.Values.Any(popup => popup == pressed || popup.IsVisualAncestorOf(pressed))) return;
        Dismiss();
    }

    // Every popup leaves the app at once, and the plugin hears it; one it keeps open never shows again. Dialogs stay.
    private void Dismiss(bool later = false)
    {
        if (closed || Child is not null) return;
        int[] hidden;
        lock (gate)
        {
            hidden = [.. images.Keys.Where(number => !popups.TryGetValue(number, out var shown) || !shown.Dialog)];
            if (hidden.Length == 0) return;
            foreach (var number in hidden) DropImage(number);
        }
        foreach (var number in hidden) Hide(number, later);
        surface.Dismiss();
    }

    // One popup leaves the app; it never shows again under its number.
    private void Hide(int number, bool later = false)
    {
        lock (gate) DropImage(number);
        carets.Remove(number);
        if (popups.Remove(number, out var gone))
        {
            layer?.Children.Remove(gone.Shown);
            // Focus in a dialog that closed comes back to the surface.
            if (gone.Dialog && gone.IsFocused && !later) Focus(NavigationMethod.Pointer);
        }
        if (popups.Count == 0) RemoveLayer(later);
        Requery();
    }

    // A popup opened, moved or closed: its control shows in the popup layer at its place from this surface's corner.
    private void Place(SurfacePopup placement)
    {
        if (!placement.Open)
        {
            Hide(placement.Popup);
            return;
        }
        if (!popups.TryGetValue(placement.Popup, out var popup))
        {
            FrameImage? image;
            lock (gate) image = images.GetValueOrDefault(placement.Popup);
            if (image is null) return;
            popups[placement.Popup] = popup = new RemotePopup(this, placement.Popup, image, placement.Dialog);
            if (placement.Dialog) popup.Frame(plugin, placement.Title);
        }
        popup.Placement = placement;
        (popup.Width, popup.Height, popup.IsHitTestVisible) = (placement.Width, placement.Height, placement.Input);
        var added = false;
        if (Layer() is { } shown && popup.Shown.Parent is null)
        {
            shown.Children.Add(popup.Shown);
            added = true;
        }
        Reposition();
        // A dialog takes focus as it opens, so its keys reach it.
        if (added && popup.Dialog) popup.Focus(NavigationMethod.Pointer);
    }

    private void ClearPopups(bool later = false)
    {
        popups.Clear();
        RemoveLayer(later);
        Requery();
    }

    /// <summary>
    /// The layer the popups show in, made on demand: a canvas in the panel that holds the app's overlays (the outermost
    /// panel when there is none), over the grid cell of the child that holds this surface and clipped to it, at that
    /// child's z-order and after it, so the popups draw over that child and under anything the app raises above it.
    /// </summary>
    private Canvas? Layer()
    {
        if (layer is not null) return layer;
        if (TopLevel.GetTopLevel(this) is not { } shown) return null;
        (Panel Panel, Control Child)? overlays = null, outermost = null;
        Visual child = this;
        for (var parent = this.GetVisualParent(); parent is not null && parent != shown; child = parent, parent = parent.GetVisualParent())
        {
            if (parent is not Panel { IsItemsHost: false } panel || child is not Control holder) continue;
            outermost = (panel, holder);
            if (overlays is null && panel.Children.OfType<OverlayHost>().Any()) overlays = (panel, holder);
        }
        if ((overlays ?? outermost) is not { } found) return null;
        var (host, holding) = found;
        layer = new Canvas { Name = "PluginPopups", ZIndex = holding.ZIndex, ClipToBounds = true };
        if (host is Grid)
        {
            Grid.SetRow(layer, Grid.GetRow(holding));
            Grid.SetRowSpan(layer, Grid.GetRowSpan(holding));
            Grid.SetColumn(layer, Grid.GetColumn(holding));
            Grid.SetColumnSpan(layer, Grid.GetColumnSpan(holding));
        }
        host.Children.Add(layer);
        LayoutUpdated += Repositioned;
        return layer;
    }

    private void RemoveLayer(bool later = false)
    {
        if (layer is not { } gone) return;
        LayoutUpdated -= Repositioned;
        layer = null;
        gone.Children.Clear();
        if (later) Dispatcher.UIThread.Post(() => (gone.Parent as Panel)?.Children.Remove(gone));
        else (gone.Parent as Panel)?.Children.Remove(gone);
    }

    private void Repositioned(object? sender, EventArgs e) => Reposition();

    // Each popup at its place from this surface's corner, kept inside the layer when it would reach past it.
    private void Reposition()
    {
        if (layer is null || this.TranslatePoint(default, layer) is not { } origin) return;
        foreach (var popup in popups.Values)
        {
            if (popup.Placement is not { } placement) continue;
            var shown = popup.Shown;
            double x, y;
            if (popup.Dialog)
            {
                // Never larger than the layer, so its title row and close button stay in view.
                (shown.MaxWidth, shown.MaxHeight) = (Math.Max(1, layer.Bounds.Width), Math.Max(1, layer.Bounds.Height));
                // A dialog is centered in the layer, its frame around it.
                var size = shown.DesiredSize;
                (x, y) = (Math.Max(0, (layer.Bounds.Width - size.Width) / 2), Math.Max(0, (layer.Bounds.Height - size.Height) / 2));
            }
            else
            {
                (x, y) = (origin.X + placement.X, origin.Y + placement.Y);
                if (layer.Bounds.Width > 0) x = Math.Max(0, Math.Min(x, layer.Bounds.Width - placement.Width));
                if (layer.Bounds.Height > 0) y = Math.Max(0, Math.Min(y, layer.Bounds.Height - placement.Height));
            }
            if (Canvas.GetLeft(shown) != x) Canvas.SetLeft(shown, x);
            if (Canvas.GetTop(shown) != y) Canvas.SetTop(shown, y);
        }
    }

    private void PushTheme()
    {
        if (!closed) surface.Theme(ThemeJson());
    }

    // Shown again after its surface closed: the plugin makes its control anew, at the size this control has.
    private void Reopen()
    {
        closed = false;
        (sent, sentScale) = (default, 0);
        Open();
        InvalidateMeasure();
        InvalidateArrange();
    }

    private void Close()
    {
        closing.Stop();
        if (closed) return;
        closed = true;
        _ = surface.DisposeAsync().AsTask();
        lock (gate)
        {
            main.Reset();
            DropImages();
        }
        ClearPopups();
        Tree.Clear();
    }

    // The plugin's process has Avalonia's default shortcuts, whose command key is Control, wherever the plugin runs. Where the command
    // key here is Command (macOS), it goes over as Control, so Command+V, +C, +A and +Z reach the plugin's text fields as they do here.
    private static int Wire(int modifiers) =>
        (modifiers & (int)KeyModifiers.Meta) != 0 && Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers == KeyModifiers.Meta
            ? modifiers & ~(int)KeyModifiers.Meta | (int)KeyModifiers.Control
            : modifiers;

    private void Send(SurfaceInputKind kind, Point at = default, int button = 0, int modifiers = 0, Vector delta = default, KeyEventArgs? key = null, string text = "", int popup = 0, int caret = 0, int node = 0)
    {
        if (closed || Child is not null) return;
        // Escape answers a popup rather than asking for one.
        if (kind is not (SurfaceInputKind.PointerLeave or SurfaceInputKind.Clipboard) && key?.Key != Key.Escape) Volatile.Write(ref popupsUntil, Environment.TickCount64 + InputWindowMs);
        if (kind is SurfaceInputKind.PointerDown or SurfaceInputKind.PointerUp or SurfaceInputKind.KeyDown or SurfaceInputKind.Text && inputAt == 0)
            inputAt = System.Diagnostics.Stopwatch.GetTimestamp();
        surface.Input(new SurfaceInput(0, kind, at.X, at.Y, button, Wire(modifiers), delta.X, delta.Y, key is null ? 0 : (int)key.Key,
            key is null ? 0 : (int)key.PhysicalKey, key?.KeySymbol ?? text, popup, caret, node));
    }

    // The accessibility tree of the surface or one of its popups changed; one for a popup that is not shown is dropped.
    private void Described(SurfaceAutomation tree)
    {
        if (tree.Popup == 0) Tree.Apply(tree);
        else if (popups.TryGetValue(tree.Popup, out var popup)) popup.Tree.Apply(tree);
    }

    // The cursor the plugin shows over the surface or one of its popups.
    private void Point(SurfaceCursor cursor)
    {
        var shape = Enum.IsDefined((StandardCursorType)cursor.Shape) ? (StandardCursorType)cursor.Shape : StandardCursorType.Arrow;
        if (cursor.Popup == 0)
        {
            CursorShape = shape;
            Cursor = shape == StandardCursorType.Arrow ? null : new Cursor(shape);
        }
        else if (popups.TryGetValue(cursor.Popup, out var popup))
        {
            popup.CursorShape = shape;
            popup.Cursor = shape == StandardCursorType.Arrow ? null : new Cursor(shape);
        }
    }

    /// <summary>The cursor the plugin shows over the surface now, for the checks.</summary>
    internal StandardCursorType CursorShape { get; private set; } = StandardCursorType.Arrow;

    // A text field of the surface or a popup gained or lost focus, or its caret moved.
    private void Caret(SurfaceIme ime)
    {
        if (ime.Active) carets[ime.Popup] = ime;
        else carets.Remove(ime.Popup);
        if (ime.Popup != 0 && popups.TryGetValue(ime.Popup, out var popup) && popup.Dialog) popup.Input.Moved(ime.Active);
        else input.Moved(Composing() is not null);
        Requery();
    }

    // The text field the surface's keys reach that composes: the surface's own, else the newest popup's (not a dialog's).
    private SurfaceIme? Composing() => carets.TryGetValue(0, out var own) ? own :
        carets.Values.Where(ime => popups.TryGetValue(ime.Popup, out var popup) && !popup.Dialog).MaxBy(ime => ime.Popup);

    // The app's input method asks again whether the focused control composes.
    private void Requery()
    {
        var asked = new TextInputMethodClientRequeryRequestedEventArgs { RoutedEvent = InputMethod.TextInputMethodClientRequeryRequestedEvent };
        if (TopLevel.GetTopLevel(this) is { } shown) shown.RaiseEvent(asked);
    }

    // The caret of the composing text field, from this control's corner (a popup's from its own place).
    private Rect CaretRectangle()
    {
        if (Composing() is not { } ime) return default;
        var caret = new Rect(ime.X, ime.Y, ime.Width, ime.Height);
        if (ime.Popup == 0 || !popups.TryGetValue(ime.Popup, out var popup) || popup.TranslatePoint(default, this) is not { } corner) return caret;
        return caret.Translate(new Vector(corner.X, corner.Y));
    }

    /// <summary>
    /// What the app's input method composes into for the plugin: the caret the plugin reported, and the composition sent
    /// to the plugin's text field as it changes. The committed text arrives as text input.
    /// </summary>
    internal sealed class RemoteInputClient(RemoteSurface owner, Visual view, int dialog) : TextInputMethodClient
    {
        private bool composing;

        public override Visual TextViewVisual => view;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override TextSelection Selection { get => new(0, 0); set { } }

        public override Rect CursorRectangle => dialog == 0 ? owner.CaretRectangle() :
            owner.carets.TryGetValue(dialog, out var ime) ? new Rect(ime.X, ime.Y, ime.Width, ime.Height) : default;

        public override void SetPreeditText(string? preeditText) => SetPreeditText(preeditText, null);

        public override void SetPreeditText(string? preeditText, int? cursorPos)
        {
            var text = preeditText ?? "";
            if (text.Length == 0 && !composing) return;
            composing = text.Length > 0;
            var popup = dialog != 0 ? dialog : owner.Composing()?.Popup ?? 0;
            owner.Send(SurfaceInputKind.Preedit, text: text, popup: popup, caret: Math.Clamp(cursorPos ?? text.Length, 0, text.Length));
        }

        /// <summary>Text was committed: the composition it ends is over, in the plugin's field too.</summary>
        internal void Committed()
        {
            if (composing) SetPreeditText(null, null);
        }

        internal void Moved(bool active)
        {
            if (!active) composing = false;
            RaiseCursorRectangleChanged();
        }
    }

    private static int Modifiers(PointerEventArgs e, Visual relativeTo)
    {
        var point = e.GetCurrentPoint(relativeTo).Properties;
        return (int)e.KeyModifiers | (point.IsLeftButtonPressed ? 16 : 0) | (point.IsRightButtonPressed ? 32 : 0) | (point.IsMiddleButtonPressed ? 64 : 0);
    }

    private static MouseButton Pressed(PointerPressedEventArgs e, Visual relativeTo) => e.GetCurrentPoint(relativeTo).Properties.PointerUpdateKind switch
    {
        PointerUpdateKind.LeftButtonPressed => MouseButton.Left,
        PointerUpdateKind.RightButtonPressed => MouseButton.Right,
        PointerUpdateKind.MiddleButtonPressed => MouseButton.Middle,
        _ => MouseButton.None,
    };

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Send(SurfaceInputKind.PointerMove, e.GetPosition(this), modifiers: Modifiers(e, this));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Send(SurfaceInputKind.PointerLeave, modifiers: (int)e.KeyModifiers);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus(NavigationMethod.Pointer);
        e.Pointer.Capture(this);
        held = e;
        Send(SurfaceInputKind.PointerDown, e.GetPosition(this), (int)Pressed(e, this), Modifiers(e, this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        held = null;
        Send(SurfaceInputKind.PointerUp, e.GetPosition(this), (int)e.InitialPressMouseButton, Modifiers(e, this));
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        Send(SurfaceInputKind.Wheel, e.GetPosition(this), modifiers: Modifiers(e, this), delta: e.Delta);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        held = null;
    }

    // On the UI thread: the press on the surface still held, which a drag the plugin starts continues from.
    private PointerPressedEventArgs? held;

    /// <summary>Drags the plugin started that the app carried on, and the text of the last, for the checks.</summary>
    internal int Drags { get; private set; }
    internal string? DraggedOut { get; private set; }

    // The plugin started dragging text out of the surface. Only while a press on the surface is still held does the app carry
    // it on as its own drag, a copy, so a plugin cannot start one by itself; the plugin then hears its press end.
    private async Task DragOutAsync(string text)
    {
        if (held is not { } press || closed) return;
        held = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(text));
        (Drags, DraggedOut) = (Drags + 1, text);
        var at = press.GetPosition(this);
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException) { Console.Error.WriteLine("Plugin surface: the drag did not start: " + error.Message); }
        if (!closed) Send(SurfaceInputKind.PointerUp, at, (int)MouseButton.Left);
    }

    // Escape stays with the plugin while one of its popups that takes input shows; otherwise the app hears it too.
    private bool Keeps(KeyEventArgs e) => (e.Key != Key.Escape || Newest() is not null) && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;

    private RemotePopup? Newest() => popups.Values.Where(popup => popup.IsHitTestVisible && !popup.Dialog).MaxBy(popup => popup.Number);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var newest = e.Key == Key.Escape ? Newest() : null;
        if (Pastes(e))
        {
            // The paste shortcut reads the app's clipboard first, then hands the plugin the text and the keys, in that order.
            pasting = true;
            e.Handled = true;
            _ = PasteAsync(new KeyEventArgs { Key = e.Key, KeyModifiers = e.KeyModifiers, PhysicalKey = e.PhysicalKey, KeySymbol = e.KeySymbol });
            return;
        }
        Send(SurfaceInputKind.KeyDown, modifiers: (int)e.KeyModifiers, key: e);
        e.Handled = Keeps(e);
        // The plugin closes the newest popup that takes input on Escape; the app hides it whether or not it does.
        if (e.Handled && newest is not null) Hide(newest.Number);
    }

    private bool pasting;

    private bool Pastes(KeyEventArgs e) =>
        e.Key == Key.V && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)
        || e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift && !OperatingSystem.IsMacOS();

    private async Task PasteAsync(KeyEventArgs key)
    {
        await PushClipboardAsync();
        Send(SurfaceInputKind.KeyDown, modifiers: (int)key.KeyModifiers, key: key);
        Send(SurfaceInputKind.KeyUp, modifiers: (int)key.KeyModifiers, key: key);
        pasting = false;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        // The paste shortcut's own key up went with it.
        if (pasting && Pastes(e))
        {
            e.Handled = true;
            return;
        }
        Send(SurfaceInputKind.KeyUp, modifiers: (int)e.KeyModifiers, key: e);
        e.Handled = Keeps(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        input.Committed();
        if (e.Text is { Length: > 0 } text) Send(SurfaceInputKind.Text, text: text);
        e.Handled = true;
    }

    /// <summary>The plugin's label, as the app names it in a dialog's frame.</summary>
    internal string Plugin => plugin;

    /// <summary>Text the plugin copied that reached the app's clipboard, for the checks.</summary>
    internal string? Copied { get; private set; }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(text);
            Copied = text;
        }
        catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine("Plugin surface: the clipboard refused the copy: " + error.Message); }
    }

    // The app's clipboard text goes to the plugin only with the paste shortcut, just before the keys; the plugin never reads
    // the app's clipboard on its own, so a paste from the plugin's own menu pastes what the plugin itself copied last.
    private string clipboardText = "";

    private async Task PushClipboardAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        string? text;
        try { text = await clipboard.TryGetTextAsync(); }
        catch (Exception error) when (error is not OperationCanceledException) { return; }
        if (text is null || text.Length > SurfaceProtocol.MostClipboardText) return;
        clipboardText = text;
        Send(SurfaceInputKind.Clipboard, text: text);
    }

    // A drag from the app (text, or files as their local paths) goes to the plugin at the pointer; a drop is a copy.
    private void Dragged(object? sender, DragEventArgs e)
    {
        var kind = e.RoutedEvent == DragDrop.DragEnterEvent ? SurfaceInputKind.DragEnter
            : e.RoutedEvent == DragDrop.DragOverEvent ? SurfaceInputKind.DragOver
            : e.RoutedEvent == DragDrop.DragLeaveEvent ? SurfaceInputKind.DragLeave : SurfaceInputKind.Drop;
        var text = e.DataTransfer.TryGetText() ?? string.Join('\n', (e.DataTransfer.TryGetFiles() ?? []).Select(item => Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(item)).OfType<string>());
        if (text.Length > SurfaceProtocol.MostClipboardText) text = "";
        Send(kind, e.GetPosition(this), modifiers: (int)e.KeyModifiers, text: kind == SurfaceInputKind.DragLeave ? "" : text);
        e.DragEffects = text.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!closed) surface.Focus(true, e.NavigationMethod == NavigationMethod.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.NavigationMethod == NavigationMethod.Pointer);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        // Focus moving elsewhere in the app (Tab, a dialog opening) dismisses the popups, as a press there would.
        Dismiss();
        if (!closed) surface.Focus(false, false, false);
    }

    // Tab left the plugin's last focusable element: focus moves on from this surface as it would from the plugin's own.
    private void Leave(bool backward)
    {
        if (!IsFocused) return;
        TopLevel.GetTopLevel(this)?.FocusManager?.TryMoveFocus(backward ? NavigationDirection.Previous : NavigationDirection.Next);
    }

    /// <summary>
    /// The pixels of one top-level the plugin shows (the surface or a popup) as the client holds them. A frame that came
    /// through shared memory is drawn straight from its slot: the renderer wraps the slot as an image without copying it,
    /// and the slot stays mapped while anything may draw it. A frame of tiles (a remote client's) is decoded into this
    /// client's own pixels and copied into a bitmap. Its owner's gate guards it; the bitmap is the UI thread's.
    /// </summary>
    internal sealed class FrameImage
    {
        private long keyframe = -1;
        private WriteableBitmap? bitmap;
        // A shared frame waiting for its present, and the one shown; each holds its buffer's mapping. The pump's thread sets
        // pending; only the UI thread, which draws, swaps or lets go of shown.
        private SharedSlot? pending, shown;
        // Whether the newest frame came as tiles into the pixels, rather than through a shared slot.
        private bool tiled;

        /// <summary>The pixels of frames that came as tiles; empty while a shared frame is shown.</summary>
        public byte[] Pixels { get; private set; } = [];
        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>Pixels the last present copied into the bitmap, for the checks: none for a shared frame.</summary>
        public long PresentedPixels { get; private set; }

        /// <summary>Whether the frame shown is drawn straight from shared memory, for the checks.</summary>
        public bool Shared => shown is not null;

        public void Reset()
        {
            (Width, Height, Pixels, tiled) = (0, 0, [], false);
            bitmap?.Dispose();
            bitmap = null;
            pending?.Release();
            shown?.Release();
            (pending, shown) = (null, null);
        }

        /// <summary>The pixels shown and their size, as a copy, for the checks.</summary>
        public (int Width, int Height, byte[] Pixels) Snapshot()
        {
            if (shown is not { } slot) return (Width, Height, [.. Pixels]);
            var copy = new byte[slot.Width * slot.Height * 4];
            slot.CopyTo(copy);
            return (slot.Width, slot.Height, copy);
        }

        // A new size or a keyframe starts from transparent; true when a keyframe started here. On the pump's thread: it never
        // lets go of the slot shown or touches the bitmap, which the UI thread draws until the frame's present.
        private bool Begin(SurfaceFrameHeader header)
        {
            // Frames as tiles after shared ones build on the newest shared picture, copied once.
            if (!tiled && (pending ?? shown) is { } latest)
            {
                (Width, Height, Pixels) = (latest.Width, latest.Height, Copy(latest));
                pending?.Release();
                pending = null;
            }
            tiled = true;
            if (header.Width != Width || header.Height != Height || Pixels.Length != header.Width * header.Height * 4)
            {
                (Width, Height) = (header.Width, header.Height);
                Pixels = new byte[Width * Height * 4];
            }
            // A keyframe repaints from transparent, once, at its first message.
            var started = header.Keyframe && header.Sequence != keyframe;
            if (started)
            {
                keyframe = header.Sequence;
                Array.Clear(Pixels);
            }
            return started;
        }

        private static byte[] Copy(SharedSlot slot)
        {
            var copy = new byte[slot.Width * slot.Height * 4];
            slot.CopyTo(copy);
            return copy;
        }

        /// <summary>Applies a frame message's moves and tiles; true when it started a keyframe.</summary>
        public bool Apply(SurfaceFrameHeader header, byte[] data)
        {
            var started = Begin(header);
            var stride = Width * 4;
            foreach (var move in header.Moves) SurfacePixels.Move(Pixels, stride, move);
            var offset = 0;
            foreach (var tile in header.Tiles)
            {
                TileCodec.Decode(tile.Codec, data.AsSpan(offset, tile.Length), Pixels, stride, tile.X, tile.Y, tile.Width, tile.Height);
                offset += tile.Length;
            }
            return started;
        }

        /// <summary>
        /// Takes a shared frame, whose size the host checked against the buffer: its slot holds the whole picture, so it is
        /// held, not copied, until its present shows it; true when it started a keyframe.
        /// </summary>
        public bool ApplyShared(SurfaceFrameHeader header, SharedFrameBuffer buffer)
        {
            if (header.Width != buffer.Width || header.Height != buffer.Height) throw new InvalidDataException("A shared frame is not the size of its buffer.");
            var started = header.Keyframe && header.Sequence != keyframe;
            if (started) keyframe = header.Sequence;
            // A frame of many tiles comes in several messages naming the same slot.
            if (pending is { } waiting && waiting.Holds(buffer, header.Slot)) return started;
            pending?.Release();
            pending = SharedSlot.Take(buffer, header.Slot);
            (Width, Height, Pixels, tiled) = (header.Width, header.Height, [], false);
            return started;
        }

        /// <summary>
        /// Shows the frame taken last at <paramref name="scale"/>. Answers when the app's renderer drew it: at once for a
        /// frame of tiles, which was copied into the bitmap, and once the renderer drew the slot of a shared frame, after
        /// which the slot it replaced is never drawn again.
        /// </summary>
        public Task Present(double scale)
        {
            if (pending is { } next)
            {
                shown?.Release();
                (shown, pending) = (next, null);
                next.Scale = scale;
                bitmap?.Dispose();
                bitmap = null;
                PresentedPixels = 0;
                return next.Drawn;
            }
            if (shown is not null)
            {
                if (!tiled) return Task.CompletedTask;
                // A frame of tiles replaces the shared one: the slot goes now, on the thread that draws it.
                shown.Release();
                shown = null;
            }
            if (Width == 0 || Height == 0)
            {
                bitmap?.Dispose();
                bitmap = null;
                return Task.CompletedTask;
            }
            if (bitmap is null || bitmap.PixelSize != new PixelSize(Width, Height) || bitmap.Dpi.X != 96 * scale)
            {
                bitmap?.Dispose();
                bitmap = new WriteableBitmap(new PixelSize(Width, Height), new Vector(96 * scale, 96 * scale), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            // The whole frame each time: a bitmap's lock is not promised to hold what the last present wrote, and copying only
            // the damage into it left stale pixels in popups (--plugin-surface). The damage still decides what the plugin sends.
            using var target = bitmap.Lock();
            for (var row = 0; row < Height; row++)
                System.Runtime.InteropServices.Marshal.Copy(Pixels, row * Width * 4, target.Address + row * target.RowBytes, Width * 4);
            PresentedPixels = (long)Width * Height;
            return Task.CompletedTask;
        }

        /// <summary>Draws the frame 1:1 at device pixels from the corner.</summary>
        public void Draw(DrawingContext context)
        {
            if (shown is { } slot)
            {
                context.Custom(new SlotOperation(slot));
                return;
            }
            if (bitmap is not { } image) return;
            context.DrawImage(image, new Rect(0, 0, image.PixelSize.Width, image.PixelSize.Height), new Rect(image.Size));
        }
    }

    /// <summary>
    /// One slot of a shared frame buffer that the app shows. It holds the buffer's mapping until its last user lets go:
    /// the frame image, and each draw operation the renderer may still run. The renderer draws the slot's memory as an
    /// image without copying it. The plugin writes a slot again only after two later frames were acknowledged, and a frame
    /// is acknowledged once the renderer drew it, so the slot does not change while it is drawn.
    /// </summary>
    internal sealed class SharedSlot
    {
        private readonly SharedFrameBuffer buffer;
        private readonly int index;
        private readonly Lock gate = new();
        private readonly TaskCompletionSource drawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SkiaSharp.SKImage? image;
        private int users = 1;

        private SharedSlot(SharedFrameBuffer buffer, int index) => (this.buffer, this.index) = (buffer, index);

        public int Width => buffer.Width;
        public int Height => buffer.Height;
        /// <summary>The scale the frame was rendered at; set before it shows.</summary>
        public double Scale { get; set; } = 1;
        /// <summary>Done once the renderer drew this slot, or once nothing can draw it any more.</summary>
        public Task Drawn => drawn.Task;

        /// <summary>Holds a slot of <paramref name="buffer"/>; null once the buffer's mapping is gone.</summary>
        public static SharedSlot? Take(SharedFrameBuffer buffer, int index) => buffer.Acquire() ? new SharedSlot(buffer, index) : null;

        public bool Holds(SharedFrameBuffer other, int slot) => ReferenceEquals(buffer, other) && index == slot;

        /// <summary>Holds the slot for one more user; false once its last user let go.</summary>
        public bool Retain()
        {
            while (true)
            {
                var now = Volatile.Read(ref users);
                if (now == 0) return false;
                if (Interlocked.CompareExchange(ref users, now + 1, now) == now) return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref users) != 0) return;
            lock (gate)
            {
                image?.Dispose();
                image = null;
            }
            buffer.Release();
            drawn.TrySetResult();
        }

        public void CopyTo(Span<byte> destination) => buffer.Slot(index).CopyTo(destination);

        /// <summary>
        /// Draws the slot on the renderer's thread. When the canvas maps one of the frame's pixels to one device pixel, it
        /// draws at a whole device pixel without filtering, so text stays sharp at any scale; otherwise (a frame of the
        /// scale before a change, until the new one comes) it scales it smoothly.
        /// </summary>
        public void Draw(SkiaSharp.SKCanvas canvas)
        {
            lock (gate)
            {
                if (Volatile.Read(ref users) == 0) return;
                image ??= SkiaSharp.SKImage.FromPixels(new SkiaSharp.SKImageInfo(Width, Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul), buffer.SlotAddress(index), Width * 4);
                if (image is null) return;
                var matrix = canvas.TotalMatrix;
                var pixel = matrix.ScaleX / Scale;
                if (matrix.SkewX == 0 && matrix.SkewY == 0 && matrix.Persp0 == 0 && matrix.Persp1 == 0 && Math.Abs(pixel - 1) < 0.001 && Math.Abs(matrix.ScaleY / Scale - 1) < 0.001)
                {
                    canvas.Save();
                    canvas.SetMatrix(SkiaSharp.SKMatrix.CreateTranslation(MathF.Round(matrix.TransX), MathF.Round(matrix.TransY)));
                    canvas.DrawImage(image, 0, 0, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Nearest), null);
                    canvas.Restore();
                }
                else
                {
                    canvas.DrawImage(image, new SkiaSharp.SKRect(0, 0, (float)(Width / Scale), (float)(Height / Scale)),
                        new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.None), null);
                }
            }
            drawn.TrySetResult();
        }
    }

    // One draw of a shared slot, recorded on the UI thread and run on the renderer's; it holds the slot until the renderer
    // lets go of it.
    private sealed class SlotOperation : ICustomDrawOperation
    {
        private readonly SharedSlot slot;
        private int disposed;

        public SlotOperation(SharedSlot slot)
        {
            this.slot = slot;
            // A slot let go meanwhile is not drawn, and this operation holds nothing to let go.
            if (!slot.Retain()) disposed = 1;
            Bounds = new Rect(0, 0, slot.Width / slot.Scale, slot.Height / slot.Scale);
        }

        public Rect Bounds { get; }
        public bool HitTest(Point point) => Bounds.Contains(point);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Render(ImmediateDrawingContext context)
        {
            if (Volatile.Read(ref disposed) != 0 || context.TryGetFeature<Avalonia.Skia.ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            slot.Draw(lease.SkCanvas);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) slot.Release();
        }
    }

    /// <summary>
    /// One popup of the surface, shown in the popup layer: it draws the popup's pixels and sends the pointer to it. A
    /// popup never takes focus, so keys keep going to the surface, which hands them to the element focused in the
    /// plugin. A dialog (a window the plugin opened) shows inside a frame that names the plugin, takes focus and its own
    /// keys, and its own input method composition.
    /// </summary>
    internal sealed class RemotePopup : Control
    {
        private readonly RemoteSurface owner;
        private readonly FrameImage image;

        internal RemotePopup(RemoteSurface owner, int number, FrameImage image, bool dialog = false)
        {
            (this.owner, this.image, Number, Dialog) = (owner, image, number, dialog);
            Name = dialog ? "PluginDialog" : "PluginPopup";
            Focusable = dialog;
            ClipToBounds = true;
            Shown = this;
            Input = new RemoteInputClient(owner, this, number);
            Tree = new RemoteTree(this, (kind, node, text) => owner.Send(kind, text: text, popup: number, node: node));
            RenderOptions.SetBitmapInterpolationMode(this, Avalonia.Media.Imaging.BitmapInterpolationMode.None);
            if (dialog) AddHandler(TextInputMethodClientRequestedEvent, (_, e) => { if (owner.carets.ContainsKey(Number)) e.Client = Input; });
        }

        /// <summary>The accessibility tree the plugin described for this popup, which its peer shows.</summary>
        internal RemoteTree Tree { get; }

        protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
            new RemoteTree.HostPeer(this, Tree, () => Dialog ? Title : "Plugin popup");

        /// <summary>The number the plugin gave the popup within its surface.</summary>
        internal int Number { get; }
        internal SurfacePopup? Placement { get; set; }
        /// <summary>Whether this is a window the plugin opened, which shows framed and centered.</summary>
        internal bool Dialog { get; }
        /// <summary>What the layer holds: this popup, or a dialog's frame around it.</summary>
        internal Control Shown { get; private set; }
        /// <summary>The frame's title: the plugin's name and the dialog's own title, for the checks.</summary>
        internal string Title { get; private set; } = "";
        internal RemoteInputClient Input { get; }
        /// <summary>The cursor the plugin shows over this popup, for the checks.</summary>
        internal StandardCursorType CursorShape { get; set; } = StandardCursorType.Arrow;

        /// <summary>
        /// Puts the dialog in a frame drawn by the app: a title row naming the plugin and the dialog, and a close button
        /// that asks the plugin to close it.
        /// </summary>
        internal void Frame(string plugin, string title)
        {
            Title = plugin.Length == 0 ? title : title.Length == 0 ? plugin : plugin + ": " + title;
            var close = new Button { Name = "PluginDialogClose", Content = "Close", Padding = new(8, 2), Focusable = false };
            // The app does not trust the plugin to close it: the dialog leaves at once, the plugin hears it, and its
            // number never shows again even if the plugin keeps the window open.
            close.Click += (_, _) =>
            {
                owner.Send(SurfaceInputKind.CloseDialog, popup: Number);
                owner.Hide(Number);
            };
            var heading = new TextBlock
            {
                Name = "PluginDialogTitle",
                Text = Title,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Tereditor.Plugins.UI.Kit.Ui.Muted,
            };
            var row = new DockPanel { Margin = new(8, 4), Children = { close, heading } };
            DockPanel.SetDock(close, Dock.Right);
            // The dialog's pixels start below the title row and are cut at the frame, never drawn over the row.
            (HorizontalAlignment, VerticalAlignment) = (Avalonia.Layout.HorizontalAlignment.Left, Avalonia.Layout.VerticalAlignment.Top);
            var body = new DockPanel { Children = { row, new Border { ClipToBounds = true, Child = this } } };
            DockPanel.SetDock(row, Dock.Top);
            Shown = new Border
            {
                Name = "PluginDialogFrame",
                Child = body,
                Background = Tereditor.Plugins.UI.Kit.Ui.Elevated,
                BorderBrush = Tereditor.Plugins.UI.Kit.Ui.BorderBrush,
                BorderThickness = new(1),
                CornerRadius = new(8),
                ClipToBounds = true,
            };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Dialog) return;
            owner.Send(SurfaceInputKind.KeyDown, modifiers: (int)e.KeyModifiers, key: e, popup: Number);
            e.Handled = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (!Dialog) return;
            owner.Send(SurfaceInputKind.KeyUp, modifiers: (int)e.KeyModifiers, key: e, popup: Number);
            e.Handled = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            base.OnTextInput(e);
            if (!Dialog) return;
            Input.Committed();
            if (e.Text is { Length: > 0 } text) owner.Send(SurfaceInputKind.Text, text: text, popup: Number);
            e.Handled = true;
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            image.Draw(context);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            owner.Send(SurfaceInputKind.PointerMove, e.GetPosition(this), modifiers: Modifiers(e, this), popup: Number);
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            owner.Send(SurfaceInputKind.PointerLeave, modifiers: (int)e.KeyModifiers, popup: Number);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (Dialog) Focus(NavigationMethod.Pointer);
            e.Pointer.Capture(this);
            owner.Send(SurfaceInputKind.PointerDown, e.GetPosition(this), (int)Pressed(e, this), Modifiers(e, this), popup: Number);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            owner.Send(SurfaceInputKind.PointerUp, e.GetPosition(this), (int)e.InitialPressMouseButton, Modifiers(e, this), popup: Number);
            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            owner.Send(SurfaceInputKind.Wheel, e.GetPosition(this), modifiers: Modifiers(e, this), delta: e.Delta, popup: Number);
            e.Handled = true;
        }
    }
}