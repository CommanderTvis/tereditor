using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Panels;

/// <summary>
/// The repositories of the project's checked-out submodules in the Forge pane: a part of their own under the project's choices, named by the
/// submodule's path. A few are choices like the project's; more are one button that opens a list with a search field.
/// </summary>
internal sealed partial class ForgePane
{
    /// <summary>The most submodule repositories shown as choices; more go behind one menu.</summary>
    internal const int SubmoduleChoices = 4;
    private const int ListedSubmodules = 100;

    private readonly StackPanel submodules = new() { Name = "ForgeSubmodules", Margin = new Thickness(8, 4, 8, 0), Spacing = 2, IsVisible = false };

    /// <summary>
    /// Files changed in the workspace. Only a folder that is or holds a listed submodule matters: when it went or came back without Git, no
    /// repository change says so.
    /// </summary>
    internal void FilesChanged(IReadOnlyList<string> paths)
    {
        if (found.Any(choice => choice.Remote.Submodule is { Length: > 0 } at && paths.Any(path => at == path || at.StartsWith(path + "/", StringComparison.Ordinal)))) Nudge();
    }

    // A submodule with one repository needs only its path; the forge, or the remote, tells several apart.
    private string SubmoduleLabel(ForgeChoice choice)
    {
        var same = found.Where(other => other.Remote.Submodule == choice.Remote.Submodule).ToArray();
        var path = choice.Submodule;
        return same.Length == 1 ? path : path + " · " + (same.Count(other => other.Forge == choice.Forge) > 1 ? choice.Forge + " · " + choice.Remote.Name : choice.Forge);
    }

    private void ShowSubmodules(ForgeChoice pick)
    {
        var listed = found.Where(choice => choice.Submodule.Length > 0).ToArray();
        // One repository in all needs no choice; the line below names it.
        if (listed.Length == 0 || found.Count == 1) return;
        submodules.IsVisible = true;
        submodules.Children.Add(Ui.Text("Submodules", Ui.Muted, 11));
        if (listed.Length <= SubmoduleChoices)
        {
            var row = new WrapPanel();
            foreach (var choice in listed) row.Children.Add(Chip(choice, SubmoduleLabel(choice), pick));
            submodules.Children.Add(row);
        }
        else submodules.Children.Add(SubmoduleMenu(listed, pick));
    }

    private Button SubmoduleMenu(ForgeChoice[] listed, ForgeChoice pick)
    {
        var chosen = pick.Submodule.Length > 0;
        var label = Ui.Text(chosen ? SubmoduleLabel(pick) : "Choose from " + listed.Length + "…", chosen ? Ui.TextBrush : Ui.Muted, 12);
        label.TextTrimming = TextTrimming.LeadingCharacterEllipsis;
        var arrow = Ui.Icon("arrowDown", null, 12);
        arrow.Margin = new Thickness(4, 0, 0, 0);
        var content = new DockPanel { Children = { arrow, label } };
        DockPanel.SetDock(arrow, Dock.Right);
        var button = new Button
        {
            Name = "ForgeSubmoduleMenu",
            Content = content,
            Height = 24,
            Padding = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Ui.Elevated,
            BorderBrush = chosen ? Ui.Accent : Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(button, chosen ? "Submodule repository: " + SubmoduleLabel(pick) : "Choose a submodule's repository");
        ToolTip.SetTip(button, chosen ? Describe(pick) : listed.Length + " repositories of submodules");

        var search = new TextBox { Name = "ForgeSubmoduleSearch", PlaceholderText = "Search submodules…", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(search, "Search submodules");
        var options = new StackPanel { Name = "ForgeSubmoduleOptions", Spacing = 2 };
        var flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Content = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(4),
                Width = 264,
                Children = { search, new ScrollViewer { Content = options, MaxHeight = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } }
            }
        };
        void Take(ForgeChoice choice) { flyout.Hide(); state.Save(choice.Key); }
        void Render()
        {
            var words = (search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = listed.Where(choice => words.All(word => (SubmoduleLabel(choice) + " " + choice.Forge + " " + choice.Remote.Repo).Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            options.Children.Clear();
            foreach (var choice in matches.Take(ListedSubmodules)) options.Children.Add(Option(choice, choice == pick, () => Take(choice)));
            if (matches.Length == 0) options.Children.Add(Line("No submodule matches."));
            else if (matches.Length > ListedSubmodules) options.Children.Add(Line($"{matches.Length - ListedSubmodules} more. Search to find them."));
        }
        search.TextChanged += (_, _) => Render();
        search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { flyout.Hide(); button.Focus(); e.Handled = true; }
            else if (e.Key is Key.Enter or Key.Down && options.Children.OfType<Button>().FirstOrDefault() is { Tag: ForgeChoice first } option)
            {
                if (e.Key == Key.Enter) Take(first); else option.Focus(NavigationMethod.Directional);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => { search.Text = ""; Render(); search.Focus(); };
        button.Flyout = flyout;
        return button;
    }

    private Button Option(ForgeChoice choice, bool chosen, Action take)
    {
        var path = Ui.Text(SubmoduleLabel(choice), Ui.TextBrush, 13);
        path.TextTrimming = TextTrimming.LeadingCharacterEllipsis;
        var option = new Button
        {
            Name = "ForgeSubmoduleOption",
            Tag = choice,
            Content = new StackPanel { Children = { path, Ui.Text(choice.Forge + " · " + choice.Remote.Repo, Ui.Muted, 11) } },
            Padding = new Thickness(8, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = chosen ? Ui.Selected : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4)
        };
        ToolTip.SetTip(option, Describe(choice));
        AutomationProperties.SetName(option, "Show " + SubmoduleLabel(choice) + ", " + choice.Forge + " " + choice.Remote.Repo + (chosen ? ", shown now" : ""));
        option.Click += (_, _) => take();
        return option;
    }
}
