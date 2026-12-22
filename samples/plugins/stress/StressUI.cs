using System.Diagnostics;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Samples.Stress;

/// <summary>
/// The UI half: one side tool with many kinds of controls (text, lists, scrolling, a dropdown, a check box, a slider,
/// dragging, dropping, the clipboard, an animation) and a row of buttons that make the plugin misbehave on purpose.
/// Each control is named, so the checks can find it.
/// </summary>
public sealed class StressUI : PluginUIModule
{
    // Memory the "Use all memory" button holds on to, so the collector cannot give it back.
    private static readonly List<byte[]> Hoard = [];

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        context.SideTool(new("stress", _ => Panel(context)));
        return null;
    }

    private static Control Panel(IPluginUIContext context)
    {
        var panel = new StackPanel { Name = "StressPanel", Spacing = 6, Margin = new(10) };
        panel.Children.Add(Ui.Text("Stress test", Ui.TextBrush, 15));

        panel.Children.Add(Ui.Text("Misbehave", Ui.TextBrush, 13));
        var buttons = new WrapPanel { Name = "StressButtons", Orientation = Orientation.Horizontal };
        void Add(string name, string label, Action action)
        {
            var button = Ui.Button(label, action);
            button.Name = name;
            button.Margin = new(0, 0, 6, 6);
            buttons.Children.Add(button);
        }
        Add("StressLag", "Lag 2 s", () => Spin(TimeSpan.FromSeconds(2)));
        Add("StressFreeze", "Freeze", () => Spin(Timeout.InfiniteTimeSpan));
        Add("StressHang", "Hang the host half", () => _ = Call(context, StressContract.Hang));
        Add("StressLoop", "Loop forever", () => _ = Call(context, StressContract.Loop));
        Add("StressThrow", "Throw", () => Dispatcher.UIThread.Post(() => throw new InvalidOperationException("The stress test threw on purpose.")));
        Add("StressThrowDrawing", "Throw while drawing", () => DispatcherTimer.RunOnce(ThrowDrawing, TimeSpan.FromMilliseconds(300)));
        Add("StressExit", "Exit", () => Environment.Exit(3));
        Add("StressMemory", "Use all memory", Devour);
        Add("StressHuge", "Huge view", () => panel.Children.Add(new Border { Name = "StressHugeBox", Width = 8000, Height = 30000, Background = Ui.Accent }));
        Add("StressSpam", "Flood", () => _ = Flood(context));
        Add("StressHugePopup", "Huge popup", () => HugePopup(panel));
        Add("StressRepaint", "Repaint all", () => Repaint(panel));
        Add("StressSlow", "Start slowly", () => _ = context.UpdateSettingsAsync(new StressSettings { StartDelayMilliseconds = 10_000 }));
        Add("StressQuick", "Start quickly", () => _ = context.UpdateSettingsAsync(new StressSettings { StartDelayMilliseconds = 0 }));
        panel.Children.Add(buttons);


        var text = new TextBox { Name = "StressText", Text = "Type here", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var paste = new TextBox { Name = "StressPaste", PlaceholderText = "Paste here", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var copy = Ui.Button("Copy", () => _ = Copy(text));
        copy.Name = "StressCopy";
        panel.Children.Add(Row(text, copy));
        panel.Children.Add(paste);
        // Takes composed text from the app's input method (Japanese, Chinese, accents).
        panel.Children.Add(new TextBox { Name = "StressIme", PlaceholderText = "Compose here", Width = 160, HorizontalAlignment = HorizontalAlignment.Left });

        var combo = new ComboBox { Name = "StressCombo", Width = 160, ItemsSource = Enumerable.Range(1, 20).Select(index => $"Choice {index}").ToArray(), SelectedIndex = 0 };
        var check = new CheckBox { Name = "StressCheck", Content = "Checked" };
        panel.Children.Add(Row(combo, check));

        var slider = new Slider { Name = "StressSlider", Minimum = 0, Maximum = 100, Width = 150 };
        var value = Ui.Text("0", Ui.Muted);
        value.Name = "StressSliderValue";
        slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) value.Text = ((int)slider.Value).ToString(System.Globalization.CultureInfo.InvariantCulture); };
        panel.Children.Add(Row(slider, value));

        var menu = new Button { Name = "StressMenu", Content = "Menu", Flyout = Menu() };
        ToolTip.SetTip(menu, "A menu with a submenu");
        var picked = Ui.Text("Nothing picked", Ui.Muted);
        picked.Name = "StressPicked";
        foreach (var item in ((MenuFlyout)menu.Flyout).Items.OfType<MenuItem>().SelectMany(item => item.Items.OfType<MenuItem>().Prepend(item)))
            if (item.Items.Count == 0) item.Click += (_, _) => picked.Text = "Picked " + item.Header;
        panel.Children.Add(Row(menu, picked));

        panel.Children.Add(new ListBox { Name = "StressList", Height = 90, ItemsSource = Enumerable.Range(1, 300).Select(index => $"Row {index}").ToArray() });
        panel.Children.Add(Draggable());
        panel.Children.Add(Dropped());
        panel.Children.Add(DragOut());
        panel.Children.Add(Spinner());

        return new ScrollViewer { Name = "StressScroll", Content = panel };
    }

    // Holds the thread until the next frame is due, so the frame's own pass is what runs the job that throws.
    private static void ThrowDrawing()
    {
        Spin(TimeSpan.FromMilliseconds(400));
        Dispatcher.UIThread.Post(() => throw new InvalidOperationException("The stress test threw while drawing."), DispatcherPriority.SystemIdle);
    }

    private static MenuFlyout Menu()
    {
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuItem { Name = "StressMenuFirst", Header = "First" });
        var more = new MenuItem { Name = "StressMenuMore", Header = "More" };
        more.Items.Add(new MenuItem { Name = "StressMenuDeep", Header = "Deep" });
        flyout.Items.Add(more);
        return flyout;
    }

    // A popup of 3,000 by 3,000 pixels, far larger than any slot: a frame of 9 million pixels each time it changes. A press
    // closes it.
    private static void HugePopup(Control anchor)
    {
        var content = new Border { Name = "StressHugePopupBox", Width = 3000, Height = 3000, Background = Ui.Elevated, Child = Ui.Text("A huge popup", Ui.TextBrush, 40) };
        var popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Pointer, IsLightDismissEnabled = true, Child = content };
        content.PointerPressed += (_, _) => popup.IsOpen = false;
        ((Panel)anchor).Children.Add(popup);
        popup.Closed += (_, _) => ((Panel)anchor).Children.Remove(popup);
        popup.IsOpen = true;
    }

    // Changes every pixel of the panel 60 times a second for 5 seconds: whole frames as fast as the app takes them.
    private static void Repaint(Control panel)
    {
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        var tint = (panel as Panel)?.Background;
        timer.Tick += (_, _) =>
        {
            if (clock.ElapsedMilliseconds > 5000)
            {
                timer.Stop();
                ((Panel)panel).Background = tint;
                return;
            }
            var step = (byte)(clock.ElapsedMilliseconds / 16 % 64);
            ((Panel)panel).Background = new SolidColorBrush(Color.FromRgb(step, (byte)(64 - step), 40));
        };
        timer.Start();
    }

    // Controls side by side, wrapping when the side tool is narrow.
    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6 };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private static async Task Copy(TextBox text)
    {
        if (TopLevel.GetTopLevel(text)?.Clipboard is not { } clipboard)
        {
            Console.Error.WriteLine("[warn] This view has no clipboard.");
            return;
        }
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text.Text ?? "");
    }

    // A square you drag around a strip with the pointer.
    private static Control Draggable()
    {
        var thumb = new Border { Name = "StressDragThumb", Width = 24, Height = 24, Background = Ui.Accent, CornerRadius = new(4) };
        var strip = new Canvas { Name = "StressDrag", Height = 30, Width = 200, Background = Ui.Elevated, Children = { thumb } };
        Point? grabbed = null;
        thumb.PointerPressed += (_, e) => { grabbed = e.GetPosition(thumb); e.Pointer.Capture(thumb); };
        thumb.PointerMoved += (_, e) =>
        {
            if (grabbed is not { } at) return;
            var place = e.GetPosition(strip) - at;
            Canvas.SetLeft(thumb, Math.Clamp(place.X, 0, strip.Width - thumb.Width));
        };
        thumb.PointerReleased += (_, _) => grabbed = null;
        return strip;
    }

    // Text or files dropped from the app.
    private static Control Dropped()
    {
        var label = Ui.Text("Drop text or files here", Ui.Muted);
        label.Name = "StressDropped";
        var target = new Border { Name = "StressDrop", Padding = new(8), BorderBrush = Ui.BorderBrush, BorderThickness = new(1), Child = label };
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        target.AddHandler(DragDrop.DropEvent, (_, e) => label.Text = "Dropped: " + (e.DataTransfer.TryGetText() ?? ""));
        return target;
    }

    // Text you drag out of the plugin into the app, such as into an editor.
    private static Control DragOut()
    {
        var source = new Border { Name = "StressDragOut", Padding = new(8), Background = Ui.Elevated, Child = Ui.Text("Drag this text out", Ui.TextBrush) };
        PointerPressedEventArgs? pressed = null;
        source.PointerPressed += (_, e) => pressed = e;
        source.PointerReleased += (_, _) => pressed = null;
        source.PointerMoved += async (_, e) =>
        {
            if (pressed is not { } press || Vector.Distance(press.GetPosition(source), e.GetPosition(source)) < 4) return;
            pressed = null;
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("Dragged out of the stress test"));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
        };
        return source;
    }

    // A square that turns while "Animate" is checked: frames for as long as it runs.
    private static Control Spinner()
    {
        var square = new Border { Name = "StressSpinner", Width = 20, Height = 20, Background = Ui.Accent, RenderTransform = new RotateTransform() };
        var frames = Ui.Text("0 frames", Ui.Muted);
        frames.Name = "StressFrames";
        var animate = new CheckBox { Name = "StressAnimate", Content = "Animate" };
        var count = 0;
        // Made stopped: the constructor that takes the handler would start it at once.
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            ((RotateTransform)square.RenderTransform!).Angle = (((RotateTransform)square.RenderTransform!).Angle + 6) % 360;
            frames.Text = $"{++count} frames";
        };
        animate.IsCheckedChanged += (_, _) => { if (animate.IsChecked == true) timer.Start(); else timer.Stop(); };
        square.DetachedFromVisualTree += (_, _) => timer.Stop();
        return Row(animate, square, frames);
    }

    // Busy on the UI thread, without sleeping, for the time given or for ever.
    private static void Spin(TimeSpan time)
    {
        var clock = Stopwatch.StartNew();
        while (time == Timeout.InfiniteTimeSpan || clock.Elapsed < time) Thread.SpinWait(1000);
    }

    // Takes 64 MiB more every 20 ms, touching each page, until the process is stopped.
    private static void Devour()
    {
        _ = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) =>
        {
            var block = new byte[64 * 1024 * 1024];
            for (var at = 0; at < block.Length; at += 4096) block[at] = 1;
            Hoard.Add(block);
        });
    }

    private static async Task Call(IPluginUIContext context, PluginMethod<Nothing, Count> method)
    {
        try { await context.RequestAsync(method, new Nothing()); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Log.Warn($"{method.Name} failed: {error.Message}"); }
    }

    // Floods the host with publishes and log lines, and the app with notifications.
    private static async Task Flood(IPluginUIContext context)
    {
        for (var index = 0; index < 2000; index++) context.Notify(PluginNotificationKind.Info, "Flood", $"Notification {index}");
        await Call(context, StressContract.Spam, new Flood(50_000));
    }

    private static async Task Call(IPluginUIContext context, PluginMethod<Flood, Count> method, Flood flood)
    {
        try { await context.RequestAsync(method, flood); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Log.Warn($"{method.Name} failed: {error.Message}"); }
    }
}