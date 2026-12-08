using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// One thing an agent would load (an omp plugin or extension file, a Pi package), as the Capabilities tab lists it: the name, its version,
/// chips, the path and a line of detail, with the row's actions on the right.
/// </summary>
public sealed record AgentCapabilityItem
{
    /// <summary>The row's tag, for checks: the plugin id, the package source or the file path.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Version { get; init; } = "";
    /// <summary>Where it is set: user, project, or the tool's own word.</summary>
    public required string Scope { get; init; }
    /// <summary>False draws the name muted and adds an OFF chip.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Further chips after the scope and OFF, each with its control name (shadowed, link).</summary>
    public IReadOnlyList<(string Text, string Name)> Chips { get; init; } = [];
    /// <summary>The file or folder it comes from; empty shows no path line.</summary>
    public string Path { get; init; } = "";
    /// <summary>Opens <see cref="Path"/> in the editor when the path is a file the editor can show; null shows the path as text.</summary>
    public Action<string>? OpenPath { get; init; }
    public string Description { get; init; } = "";
    /// <summary>The edit's label (it ends with an ellipsis, since it opens a form) and what it does; no edit when null.</summary>
    public (string Label, Action Run, bool Enabled)? Edit { get; init; }
    /// <summary>The toggle's label (Enable or Disable) and what it does; no toggle when null.</summary>
    public (string Label, Action Run, bool Enabled)? Toggle { get; init; }
    /// <summary>The removal's label (it ends with an ellipsis, since it asks first) and what it does; no removal when null.</summary>
    public (string Label, Action Run, bool Enabled)? Remove { get; init; }
    /// <summary>True puts the actions on their own line under the text, so a narrow pane with several actions keeps the text readable.</summary>
    public bool ActionsBelow { get; init; }
}

/// <summary>
/// The pieces of an agent pane's Capabilities tab that omp and Pi share: the section heading, the rows with their chips and actions, and the
/// empty note. Control names come from a prefix (<c>OmpExtension</c>, <c>PiPackage</c>) so each tool's checks find its own rows.
/// </summary>
public static class AgentCapabilities
{
    /// <summary>The class every shared row carries, so checks can tell the shared rows from a copy.</summary>
    public const string RowClass = "agent-capability-row";

    /// <summary>A section heading in the small capitals every agent pane uses.</summary>
    public static TextBlock Heading(string title) => Ui.Text(title, Ui.Hint, 10);

    /// <summary>Replaces the rows in <paramref name="host"/>, or shows <paramref name="empty"/> (named <c>{prefix}sEmpty</c>) when there are none.</summary>
    public static void Fill(Panel host, IEnumerable<AgentCapabilityItem> items, string prefix, string empty)
    {
        host.Children.Clear();
        foreach (var item in items) host.Children.Add(Row(item, prefix));
        if (host.Children.Count > 0) return;
        var note = Ui.Note(empty, Ui.Muted, 13);
        note.Name = prefix + "sEmpty";
        host.Children.Add(note);
    }

    /// <summary>
    /// One row, named <c>{prefix}Row</c> and tagged with the item's id; its parts are <c>{prefix}Name</c>, <c>{prefix}Scope</c>, <c>{prefix}Off</c>,
    /// <c>{prefix}Path</c>, <c>{prefix}Edit</c>, <c>{prefix}Toggle</c> and <c>{prefix}Remove</c>.
    /// </summary>
    public static Control Row(AgentCapabilityItem item, string prefix)
    {
        var row = new DockPanel { Name = prefix + "Row", Tag = item.Id, Margin = new Thickness(0, 2) };
        row.Classes.Add(RowClass);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
        if (item.Edit is { } edit)
        {
            var button = ScopedSetting.RowAction(prefix + "Edit", edit.Label, edit.Run);
            button.IsEnabled = edit.Enabled;
            actions.Children.Add(button);
        }
        if (item.Toggle is { } toggle)
        {
            var button = ScopedSetting.RowAction(prefix + "Toggle", toggle.Label, toggle.Run);
            button.IsEnabled = toggle.Enabled;
            actions.Children.Add(button);
        }
        if (item.Remove is { } remove)
        {
            var button = ScopedSetting.RowAction(prefix + "Remove", remove.Label, remove.Run, danger: true);
            button.IsEnabled = remove.Enabled;
            actions.Children.Add(button);
        }
        var column = new StackPanel { Spacing = 2 };
        if (!item.ActionsBelow)
        {
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
        }
        var title = new WrapPanel { ItemSpacing = 6 };
        var name = Ui.Text(item.Name, item.Enabled ? Ui.TextBrush : Ui.Muted, 13);
        name.Name = prefix + "Name";
        title.Children.Add(name);
        if (item.Version.Length > 0) title.Children.Add(Ui.Text(item.Version, Ui.Hint, 12));
        title.Children.Add(ScopedSetting.ScopeChip(item.Scope, prefix + "Scope"));
        if (!item.Enabled) title.Children.Add(ScopedSetting.ScopeChip("off", prefix + "Off"));
        foreach (var (text, chipName) in item.Chips) title.Children.Add(ScopedSetting.ScopeChip(text, chipName));
        column.Children.Add(title);
        if (item.Path.Length > 0)
        {
            if (item.OpenPath is { } open) column.Children.Add(ScopedSetting.SourcePath(item.Path, open, prefix + "Path"));
            else
            {
                var path = Ui.Text(ScopedSetting.AbbreviateHomePath(item.Path), Ui.Hint, 12);
                path.FontFamily = Ui.CodeFont;
                path.TextWrapping = TextWrapping.NoWrap;
                path.TextTrimming = TextTrimming.CharacterEllipsis;
                path.Name = prefix + "Path";
                ToolTip.SetTip(path, item.Path);
                column.Children.Add(path);
            }
        }
        if (item.Description.Length > 0) column.Children.Add(Ui.Note(item.Description, Ui.Hint, 12));
        if (item.ActionsBelow && actions.Children.Count > 0)
        {
            actions.Margin = new Thickness(0, 2, 0, 0);
            column.Children.Add(actions);
        }
        row.Children.Add(column);
        return row;
    }
}

/// <summary>
/// The form at the foot of an agent's Capabilities tab that installs from a typed source: the heading, the source box, any tool-specific
/// options, Install… (it asks first) with Cancel beside it while a change runs, the hint, and the last result in code type (red for a failure).
/// Its parts are named <c>{prefix}Source</c>, <c>{prefix}Install</c>, <c>{prefix}Cancel</c>, <c>{prefix}Hint</c> and <c>{prefix}Result</c>.
/// </summary>
public sealed class AgentInstallForm : StackPanel
{
    private readonly TextBox source;
    private readonly Button install, cancel;
    private readonly SelectableTextBlock result;
    private readonly StackPanel options;

    /// <param name="prefix">The control names' prefix.</param>
    /// <param name="title">The heading, such as ADD A PLUGIN.</param>
    /// <param name="placeholder">The source forms the tool takes.</param>
    /// <param name="accessibleName">What a screen reader calls the source box.</param>
    /// <param name="hint">The line under the buttons: the command it runs and when the change loads.</param>
    public AgentInstallForm(string prefix, string title, string placeholder, string accessibleName, string hint)
    {
        Name = prefix + "Form";
        Spacing = 6;
        Children.Add(AgentCapabilities.Heading(title));
        source = new TextBox { Name = prefix + "Source", FontSize = 13, PlaceholderText = placeholder };
        AutomationProperties.SetName(source, accessibleName);
        Children.Add(source);
        options = new StackPanel { Name = prefix + "Options", Spacing = 4, IsVisible = false };
        Children.Add(options);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        install = new Button { Name = prefix + "Install", Content = "Install…" };
        AutomationProperties.SetName(install, "Install…");
        install.Click += (_, _) => InstallClicked?.Invoke();
        cancel = new Button { Name = prefix + "Cancel", Content = "Cancel", IsVisible = false };
        AutomationProperties.SetName(cancel, "Cancel");
        cancel.Click += (_, _) => CancelClicked?.Invoke();
        buttons.Children.Add(install);
        buttons.Children.Add(cancel);
        Children.Add(buttons);
        var hintLine = Ui.Note(hint, Ui.Hint, 12);
        hintLine.Name = prefix + "Hint";
        Children.Add(hintLine);
        result = new SelectableTextBlock
        {
            Name = prefix + "Result",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = Ui.CodeFont,
            Foreground = Ui.Muted,
            IsVisible = false
        };
        Children.Add(result);
    }

    /// <summary>Raised by Install…; the owner checks the source, asks with <see cref="AgentConfirm"/>, then runs the change.</summary>
    public event Action? InstallClicked;
    /// <summary>Raised by Cancel while a change runs.</summary>
    public event Action? CancelClicked;

    /// <summary>The typed source, without surrounding blanks.</summary>
    public string Source
    {
        get => (source.Text ?? "").Trim();
        set => source.Text = value;
    }

    /// <summary>Adds a tool-specific option under the source box (Pi's Project settings).</summary>
    public void AddOption(Control option)
    {
        options.Children.Add(option);
        options.IsVisible = true;
    }

    /// <summary>Install… works while nothing runs and nothing blocks changes; Cancel shows while a change runs.</summary>
    public void SetState(bool changing, bool blocked)
    {
        install.IsEnabled = !changing && !blocked;
        cancel.IsVisible = changing;
        source.IsEnabled = !changing;
        options.IsEnabled = !changing;
    }

    /// <summary>Shows a progress line, the tool's output or why a change was refused; empty hides it.</summary>
    public void ShowResult(string text, bool ok)
    {
        result.Text = text;
        result.Foreground = ok ? Ui.Muted : Ui.Danger;
        result.IsVisible = text.Length > 0;
    }
}