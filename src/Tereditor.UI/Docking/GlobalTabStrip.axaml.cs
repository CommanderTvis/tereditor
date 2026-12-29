using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace Tereditor.UI.Docking;

/// <summary>
/// The tabs above all projects, on top of the main column. It only draws and reports gestures; the window owns the tabs, their
/// content and what is shown.
/// </summary>
internal sealed partial class GlobalTabStrip : UserControl
{
    private readonly Dictionary<string, GlobalTabItem> items = [];
    private readonly StackPanel itemsPanel, actions;

    public GlobalTabStrip()
    {
        AvaloniaXamlLoader.Load(this);
        Name = "GlobalTabStrip";
        var frame = this.FindControl<Border>("Frame")!;
        frame.Background = Ui.Elevated; frame.BorderBrush = Ui.BorderBrush;
        this.FindControl<TextBlock>("GlobalLabel")!.Foreground = Ui.Muted;
        itemsPanel = this.FindControl<StackPanel>("GlobalItems")!;
        actions = this.FindControl<StackPanel>("GlobalActions")!;
        var scroll = this.FindControl<ScrollViewer>("GlobalScroll")!;
        scroll.PointerWheelChanged += (_, e) =>
        {
            if (Math.Abs(e.Delta.Y) <= Math.Abs(e.Delta.X)) return;
            scroll.Offset = new(scroll.Offset.X - e.Delta.Y * 45, 0); e.Handled = true;
        };
    }

    public Action<string>? Selected { get; init; }
    public Action<string>? CloseRequested { get; init; }
    public Func<DockTab, ContextMenu>? Menu { get; init; }
    public Func<DockTab, IBrush, Control?>? Icon { get; init; }
    public Func<DockTab, Control?>? Mark { get; init; }

    /// <summary>Shows the tabs in this order. A tab whose <paramref name="look"/> (its icon and marks) did not change keeps its control, so focus and an open menu survive.</summary>
    public void Show(IReadOnlyList<DockTab> tabs, string? active, Func<DockTab, string> look)
    {
        foreach (var id in items.Keys.Where(id => tabs.All(tab => tab.Id != id)).ToArray())
        {
            itemsPanel.Children.Remove(items[id]);
            items.Remove(id);
        }
        for (var index = 0; index < tabs.Count; index++)
        {
            var tab = tabs[index];
            if (!items.TryGetValue(tab.Id, out var item))
            {
                items[tab.Id] = item = new GlobalTabItem(tab.Id) { ContextMenu = Menu?.Invoke(tab) };
                item.Pressed += () => Selected?.Invoke(tab.Id);
                item.CloseRequested += () => CloseRequested?.Invoke(tab.Id);
                item.Moved += key => Move(tab.Id, key);
            }
            var current = itemsPanel.Children.IndexOf(item);
            if (current < 0) itemsPanel.Children.Insert(index, item);
            else if (current != index) itemsPanel.Children.Move(current, index);
            item.Update(tab, tab.Id == active, active is null && index == 0, look(tab), Icon, Mark);
        }
        if (active is not null && items.TryGetValue(active, out var shown)) Dispatcher.UIThread.Post(() => shown.BringIntoView(), DispatcherPriority.Loaded);
    }

    /// <summary>The buttons after the tabs: New terminal, then the agents' own.</summary>
    public void SetActions(IReadOnlyList<Control> controls)
    {
        if (actions.Children.SequenceEqual(controls)) return;
        actions.Children.Clear();
        foreach (var control in controls) actions.Children.Add(DockSurface.Adopt(control));
    }

    public void FocusTab(string id) => items.GetValueOrDefault(id)?.FocusTab();

    private void Move(string id, Key key)
    {
        var order = itemsPanel.Children.OfType<GlobalTabItem>().ToArray();
        var index = Array.FindIndex(order, item => item.TabId == id);
        if (index < 0) return;
        var target = order[key switch { Key.Home => 0, Key.End => order.Length - 1, Key.Left => (index + order.Length - 1) % order.Length, _ => (index + 1) % order.Length }];
        Selected?.Invoke(target.TabId);
        // Arrows walk the strip, as in a project's tabs: the keyboard stays on the tabs until Enter or a click.
        Dispatcher.UIThread.Post(target.FocusTab, DispatcherPriority.Loaded);
    }
}
