using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// What one row of an agent's Context list says. The agent supplies its own data; the list draws every agent's rows the same way.
/// </summary>
public sealed class AgentContextFile
{
    /// <summary>The file's name as the row's title.</summary>
    public required string Label { get; init; }

    /// <summary>The file's path, shown under the title as the link that opens it.</summary>
    public required string Path { get; init; }

    /// <summary>The scope chip's text, such as <c>project</c> or <c>user</c>.</summary>
    public required string Scope { get; init; }

    /// <summary>Opens the file; called with <see cref="Path"/>.</summary>
    public required Action<string> Open { get; init; }

    /// <summary>The size at the row's right edge, or null for an agent that measures none.</summary>
    public Control? Size { get; init; }

    /// <summary>How deep the file hangs under the file that imported it; 0 for a file of its own.</summary>
    public int Depth { get; init; }

    /// <summary>Whether the next row hangs under this one.</summary>
    public bool HasChildren { get; init; }

    /// <summary>Whether the next row is not under this row's parent, so the tree line ends here in an elbow.</summary>
    public bool LastChild { get; init; } = true;

    /// <summary>The path link's tooltip; null keeps the path itself.</summary>
    public string? PathTip { get; init; }

    /// <summary>The name's tooltip, for a title that can be cut short.</summary>
    public string? NameTip { get; init; }

    /// <summary>Extra badges after the scope chip, such as <c>ALWAYS</c>.</summary>
    public IReadOnlyList<Control> Badges { get; init; } = [];

    /// <summary>Lines under the path.</summary>
    public IReadOnlyList<Control> Below { get; init; } = [];

    /// <summary>Whether the file is listed but not used: its title and path are dimmed.</summary>
    public bool Dimmed { get; init; }

    /// <summary>The glyph's icon name.</summary>
    public string Icon { get; init; } = "fileText";

    /// <summary>The row's <see cref="StyledElement.Name"/>.</summary>
    public string? RowName { get; init; }

    /// <summary>The row's <see cref="Control.Tag"/>.</summary>
    public object? RowTag { get; init; }

    /// <summary>The names of the row's parts, so an agent's tests can find them.</summary>
    public AgentContextNames Names { get; init; } = new();
}

/// <summary>The names an agent gives the parts of its Context list.</summary>
public sealed class AgentContextNames
{
    /// <summary>The size column.</summary>
    public string Size { get; init; } = "ContextSize";

    /// <summary>The name's text.</summary>
    public string Name { get; init; } = "ContextName";

    /// <summary>The title line holding the name and the chips.</summary>
    public string Title { get; init; } = "ContextTitle";

    /// <summary>The scope chip.</summary>
    public string Scope { get; init; } = "ContextScope";

    /// <summary>The path link.</summary>
    public string Source { get; init; } = "ContextSource";

    /// <summary>The tree guide to an import.</summary>
    public string Connector { get; init; } = "ContextConnector";

    /// <summary>The tree stem under a file that has imports.</summary>
    public string Stem { get; init; } = "ContextStem";

    /// <summary>The heading row.</summary>
    public string Total { get; init; } = "ContextTotal";

    /// <summary>The heading's label.</summary>
    public string Heading { get; init; } = "ContextHeading";

    /// <summary>The names an agent whose controls begin with <paramref name="prefix"/> uses.</summary>
    public static AgentContextNames For(string prefix) => new()
    {
        Size = prefix + "ContextSize",
        Name = prefix + "ContextName",
        Title = prefix + "ContextTitle",
        Scope = prefix + "ScopeChip",
        Source = prefix + "OpenSource",
        Connector = prefix + "ContextConnector",
        Stem = prefix + "ContextStem",
        Total = prefix + "ContextTotal",
        Heading = prefix + "ContextHeading"
    };
}

/// <summary>
/// The parts of the Context tab every agent draws alike, the way Claude Code draws them: files the agent can create
/// first, as flat rows with a title and a line of words; then the heading row with the label and the total; then a row per
/// file (size docked right, a glyph, the name with its scope chip, the path that opens the file under it).
/// </summary>
public static class AgentContextList
{
    /// <summary>The style class of a file row.</summary>
    public const string RowClass = "agent-context-row";

    /// <summary>The style class of an offer row.</summary>
    public const string OfferClass = "agent-context-offer";

    /// <summary>The style class of the heading row.</summary>
    public const string HeadingClass = "agent-context-heading";

    /// <summary>The words above the list: what the tab shows, then a hint such as how to open a file.</summary>
    public static StackPanel Intro(string title, string hint, string name)
    {
        var intro = new StackPanel { Name = name, Margin = new Thickness(8, 4) };
        intro.Children.Add(Ui.Note(title, Ui.Muted, 13));
        intro.Children.Add(Ui.Note(hint, Ui.Hint, 12));
        return intro;
    }

    /// <summary>The hint of <see cref="Intro"/> where the rows open their files.</summary>
    public const string OpenHint = "Click a file path to open it";

    /// <summary>A flat row that offers to create a file the agent reads but that does not exist yet: a title and a line saying what it is for.</summary>
    /// <param name="name">The button's name.</param>
    /// <param name="title">The title, such as <c>Add AGENTS.md</c>.</param>
    /// <param name="description">One short line saying what the file is for.</param>
    /// <param name="run">Called when the row is pressed.</param>
    public static Button Offer(string name, string title, string description, Action run)
    {
        var detail = Ui.Text(description, Ui.Muted, 12);
        detail.TextWrapping = TextWrapping.Wrap;
        detail.TextTrimming = TextTrimming.None;
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(Ui.Text(title, Ui.TextBrush, 13));
        content.Children.Add(detail);
        var button = new Button
        {
            Name = name,
            Content = content,
            Background = Brushes.Transparent,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(8, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        button.Classes.Add(OfferClass);
        button.Click += (_, _) => run();
        return button;
    }

    /// <summary>The heading row: the label at the left and the total (or nothing) at the right, over a rule.</summary>
    /// <param name="total">The total's control, or null for an agent that measures nothing.</param>
    /// <param name="names">The names of the parts.</param>
    public static Border Heading(Control? total, AgentContextNames? names = null)
    {
        names ??= new();
        var row = new DockPanel { Name = names.Total, Margin = new Thickness(8, 4) };
        if (total is not null)
        {
            DockPanel.SetDock(total, Dock.Right);
            row.Children.Add(total);
        }
        row.Children.Add(new AgentContextLabel { Name = names.Heading });
        var heading = new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        heading.Classes.Add(HeadingClass);
        return heading;
    }

    /// <summary>The note a list shows when no file reaches the workspace.</summary>
    public static Control Empty(string text, string? name = null)
    {
        var note = Ui.Note(text, Ui.Muted, 13);
        if (name is not null) note.Name = name;
        note.Margin = new Thickness(8);
        return note;
    }

    /// <summary>The size column of a row. It docks right and is measured first, so the name ellipsizes within what is left.</summary>
    public static Border SizeColumn(Control size, string name = "ContextSize")
    {
        var column = new Border { Name = name, Child = size, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(column, Dock.Right);
        return column;
    }

    /// <summary>The title line of a row: the name, then room for chips that wraps below the name when the row is narrow.</summary>
    public static WrapPanel Title(string label, string titleName = "ContextTitle", string nameName = "ContextName", bool denied = false)
    {
        var name = Ui.Text(label, denied ? Ui.Hint : Ui.TextBrush, 13);
        name.Name = nameName;
        if (denied) name.TextDecorations = TextDecorations.Strikethrough;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        return new WrapPanel { Name = titleName, Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 2, Children = { name } };
    }

    /// <summary>A row for one file.</summary>
    public static DockPanel FileRow(AgentContextFile file)
    {
        var names = file.Names;
        var row = new DockPanel { Name = file.RowName, Tag = file.RowTag };
        row.Classes.Add(RowClass);
        foreach (var guide in AgentTree.Guides(file.Depth, file.LastChild, names.Connector)) row.Children.Add(guide);
        var line = new DockPanel { Margin = new Thickness(8, 4) };
        if (file.Size is not null) line.Children.Add(SizeColumn(file.Size, names.Size));
        line.Children.Add(AgentTree.Glyph(Ui.Icon(file.Icon, Ui.Hint, 14), file.HasChildren, names.Stem));
        var column = new StackPanel();
        var title = Title(file.Label, names.Title, names.Name);
        if (file.Dimmed) ((TextBlock)title.Children[0]).Foreground = Ui.Hint;
        if (file.NameTip is { } nameTip) ToolTip.SetTip(title.Children[0], nameTip);
        title.Children.Add(ScopedSetting.ScopeChip(file.Scope, names.Scope));
        foreach (var badge in file.Badges) title.Children.Add(badge);
        column.Children.Add(title);
        var source = ScopedSetting.SourcePath(file.Path, file.Open, names.Source);
        if (file.Dimmed) source.Opacity = 0.6;
        if (file.PathTip is { } pathTip) ToolTip.SetTip(source, pathTip);
        column.Children.Add(source);
        foreach (var below in file.Below) column.Children.Add(below);
        line.Children.Add(column);
        row.Children.Add(line);
        return row;
    }
}