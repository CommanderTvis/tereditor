using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace Tereditor.UI.Docking;

/// <summary>One tab of the global strip, drawn like a project's tab.</summary>
internal sealed partial class GlobalTabItem : UserControl
{
    private readonly Button button, close;
    private readonly Border frame, underline;
    private readonly TextBlock title;
    private readonly ContentControl icon, mark;
    private bool active;
    private string? look;

    public GlobalTabItem() : this("") { }

    public GlobalTabItem(string id)
    {
        AvaloniaXamlLoader.Load(this);
        TabId = id;
        Name = "GlobalTab_" + id.Replace(':', '_');
        button = this.FindControl<Button>("GlobalTab")!;
        frame = this.FindControl<Border>("Frame")!;
        underline = this.FindControl<Border>("ActiveGlobalTab")!;
        title = this.FindControl<TextBlock>("TabTitle")!;
        icon = this.FindControl<ContentControl>("TabIcon")!;
        mark = this.FindControl<ContentControl>("TabMark")!;
        frame.BorderBrush = Ui.BorderBrush; underline.Background = Ui.Accent;
        close = Ui.IconButton("close", "Close", () => CloseRequested?.Invoke());
        close.Name = "CloseGlobalTab";
        close.Width = 18; close.Height = 18; close.MinWidth = close.MinHeight = 0; close.Padding = new Thickness(2);
        ((Border)close.Content!).Width = ((Border)close.Content).Height = 14;
        close.IsTabStop = false;
        this.FindControl<ContentControl>("CloseHost")!.Content = close;
        void Paint() { close.Opacity = IsPointerOver || button.IsKeyboardFocusWithin ? 1 : 0; frame.Background = active || IsPointerOver ? Ui.Hover : Ui.Elevated; }
        repaint = Paint;
        PointerEntered += (_, _) => Paint();
        PointerExited += (_, _) => Paint();
        button.GotFocus += (_, _) => Paint();
        button.LostFocus += (_, _) => Paint();
        button.Click += (_, _) => Pressed?.Invoke();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed) { CloseRequested?.Invoke(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        button.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End) { Moved?.Invoke(e.Key); e.Handled = true; }
            else if (e.Key is Key.Delete) { CloseRequested?.Invoke(); e.Handled = true; }
        };
    }

    private readonly Action repaint;

    public string TabId { get; }
    public event Action? Pressed;
    public event Action? CloseRequested;
    public event Action<Key>? Moved;

    public void FocusTab() => button.Focus();

    public void Update(DockTab tab, bool shown, bool first, string drawn, Func<DockTab, IBrush, Control?>? drawIcon, Func<DockTab, Control?>? drawMark)
    {
        active = shown;
        title.Text = tab.Title;
        title.Foreground = shown ? Ui.TextBrush : Ui.Muted;
        underline.IsVisible = shown;
        button.IsTabStop = shown || first;
        AutomationProperties.SetName(button, tab.Title);
        ToolTip.SetTip(button, tab.Title + "\nGlobal tab: starts in your home folder");
        if (look != drawn)
        {
            look = drawn;
            icon.Content = drawIcon?.Invoke(tab, title.Foreground) ?? Ui.Icon(tab.Kind == "terminal" ? "terminal" : "chat", title.Foreground, 14);
            mark.Content = drawMark?.Invoke(tab);
        }
        if (icon.Content is Border { OpacityMask: not null } glyph) glyph.Background = title.Foreground;
        repaint();
    }
}
