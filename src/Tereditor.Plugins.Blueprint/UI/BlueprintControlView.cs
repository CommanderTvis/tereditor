using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Blueprint.UI;

internal sealed partial class BlueprintControlView : UserControl
{
    public void SetChanged(bool changed) => this.FindControl<Border>("Frame")!.BorderBrush = changed ? Ui.Warning : Ui.BorderBrush;

    public BlueprintControlView(BlueprintControl control, bool changed, Action<string> toggle, Action<BlueprintEditTarget, string> edit)
    {
        AvaloniaXamlLoader.Load(this);
        Name = "BlueprintControl"; Tag = control.Id;
        var frame = this.FindControl<Border>("Frame")!;
        frame.Background = Ui.Elevated;
        frame.BorderBrush = changed ? Ui.Warning : Ui.BorderBrush;
        var title = this.FindControl<SelectableTextBlock>("Title")!;
        title.Text = control.Title; title.Foreground = Ui.Hint;
        var locked = this.FindControl<ContentControl>("Lock")!;
        locked.IsVisible = control.Locked;
        locked.Content = Ui.Icon("lock", Ui.Hint, 12);
        ToolTip.SetTip(locked, "You set this. Regeneration keeps it.");
        var choice = this.FindControl<Button>("Choice")!;
        var options = this.FindControl<StackPanel>("Options")!;
        choice.IsVisible = control.Kind == BlueprintControlKind.Select;
        choice.IsEnabled = !control.Pending;
        var selected = control.Options.FirstOrDefault(option => control.SelectedIds.Contains(option.Id));
        choice.Content = new TextBlock { Text = selected?.Label ?? "…", TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        choice.Name = "BlueprintChoice"; choice.Tag = string.Join(' ', control.SelectedIds);
        // Below about 320 px the title stacks above the control and both take the full width.
        frame.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 320;
            var heading = this.FindControl<StackPanel>("Heading")!;
            // Only the single-choice dropdown sits beside its label; option rows always start at the card edge under it.
            var select = control.Kind == BlueprintControlKind.Select;
            var stacked = narrow || !select;
            Grid.SetColumnSpan(heading, stacked ? 2 : 1);
            Grid.SetRow(choice, narrow ? 1 : 0); Grid.SetColumn(choice, narrow ? 0 : 1); Grid.SetColumnSpan(choice, narrow ? 2 : 1);
            Grid.SetRow(options, narrow && select ? 2 : 1); Grid.SetColumn(options, stacked ? 0 : 1); Grid.SetColumnSpan(options, stacked ? 2 : 1);
            frame.Padding = new Avalonia.Thickness(narrow ? 8 : 12, 8);
        };
        var menu = new StackPanel();
        foreach (var option in control.Options)
        {
            // Every option reserves the check column, so titles and descriptions share one left edge.
            var isSelected = control.SelectedIds.Contains(option.Id);
            var mark = new ContentControl { Name = "BlueprintOptionCheck", Width = 14, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new Avalonia.Thickness(0, 2, 0, 0) };
            if (isSelected) mark.Content = ActionIcons.Create(ActionIcon.Check, Ui.TextBrush, 12);
            var label = new StackPanel();
            var name = Ui.Text(option.Label, Ui.TextBrush, 13);
            name.TextWrapping = Avalonia.Media.TextWrapping.Wrap; name.TextTrimming = Avalonia.Media.TextTrimming.None;
            label.Children.Add(name);
            if (option.Axis.Length > 0)
            {
                var axis = Ui.Text(option.Axis, Ui.Muted, 12);
                axis.TextWrapping = Avalonia.Media.TextWrapping.Wrap; axis.TextTrimming = Avalonia.Media.TextTrimming.None;
                label.Children.Add(axis);
            }
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            Ui.Place(row, mark);
            Ui.Place(row, label, 0, 1);
            var button = new Button { Name = "BlueprintOption", Tag = option.Id, Content = row };
            button.Classes.Add("option-row");
            if (isSelected) button.Classes.Add("selected");
            button.Click += (_, _) => { choice.Flyout?.Hide(); toggle(option.Id); };
            menu.Children.Add(button);
        }
        var flyout = new Flyout { Content = menu, Placement = PlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterClasses = { "flat-list" } };
        // The list is at least as wide as its anchor and never wider than the pane.
        flyout.Opening += (_, _) =>
        {
            menu.MinWidth = choice.Bounds.Width;
            menu.MaxWidth = Math.Max(choice.Bounds.Width, Math.Min(420, Bounds.Width - 24));
        };
        choice.Flyout = flyout;
        void AddOption(BlueprintOption option, bool checkbox)
        {
            var text = new StackPanel();
            text.Children.Add(new BlueprintEditable(option.Label, false, "BlueprintOptionLabel",
                next => edit(new BlueprintOptionLabelTarget(control.Id, option.Id), next)));
            text.Children.Add(new BlueprintEditable(option.Axis, false, "BlueprintOptionAxis",
                next => edit(new BlueprintOptionAxisTarget(control.Id, option.Id), next), placeholder: "why you would pick it"));
            if (!checkbox) { options.Children.Add(text); return; }
            var check = new CheckBox { Name = "BlueprintCheckbox", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top, Tag = option.Id, IsChecked = control.SelectedIds.Contains(option.Id), Content = text };
            check.IsCheckedChanged += (_, _) => toggle(option.Id);
            options.Children.Add(check);
        }
        if (control.Kind == BlueprintControlKind.Select)
        { if (selected is not null) AddOption(selected, false); }
        else foreach (var option in control.Options) AddOption(option, true);
    }
}