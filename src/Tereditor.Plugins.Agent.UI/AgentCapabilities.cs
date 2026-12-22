using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// One thing an agent would load (a server, a skill, an omp plugin, a Pi package), as the Capabilities tab lists it: the name, its version,
/// chips, the path and a line of detail, with the row's actions in the menu on the right.
/// </summary>
public sealed record AgentCapabilityItem
{
    /// <summary>The row's tag, for checks: the plugin id, the package source or the file path.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Version { get; init; } = "";
    /// <summary>Where it is set: user, project, or the tool's own word; empty shows no scope chip.</summary>
    public string Scope { get; init; } = "";
    /// <summary>False adds the word OFF at the end of the name's line.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Further chips under the name, each with its control name (shadowed, link).</summary>
    public IReadOnlyList<(string Text, string Name)> Chips { get; init; } = [];
    /// <summary>The file or folder it comes from; empty shows no path line.</summary>
    public string Path { get; init; } = "";
    /// <summary>Opens <see cref="Path"/> in the editor when the path is a file the editor can show; null shows the path as text.</summary>
    public Action<string>? OpenPath { get; init; }
    /// <summary>What it is for, in words.</summary>
    public string Description { get; init; } = "";
    /// <summary>What it runs or connects to, in code type: a command, an address, the names of its variables.</summary>
    public string Detail { get; init; } = "";
    /// <summary>The edit's label (it ends with an ellipsis, since it opens a form) and what it does; no edit when null.</summary>
    public (string Label, Action Run, bool Enabled)? Edit { get; init; }
    /// <summary>The toggle (<see cref="AgentCapabilities.ToggleLabel"/>) and what it does; no toggle when null.</summary>
    public (string Label, Action Run, bool Enabled)? Toggle { get; init; }
    /// <summary>The removal's label (it ends with an ellipsis, since it asks first) and what it does; no removal when null.</summary>
    public (string Label, Action Run, bool Enabled)? Remove { get; init; }
    /// <summary>What the menu offers first for a server's sign-in (Sign in…, Cancel sign-in, Sign out); nothing when null.</summary>
    public (string Label, Action Run, bool Enabled)? SignIn { get; init; }
    /// <summary>A control at the right end of the name's line, for the one action a row is there for (Codex's Install); usually null.</summary>
    public Control? Trailing { get; init; }
}

/// <summary>One entry of the add button's menu.</summary>
/// <param name="Id">The entry's name after the prefix, such as <c>mcp</c>.</param>
/// <param name="Label">The words; they end with an ellipsis, since every add opens a dialog.</param>
/// <param name="Run">What a click does.</param>
/// <param name="Enabled">Asked each time the menu opens; null is always enabled.</param>
public sealed record AgentAddItem(string Id, string Label, Action Run, Func<bool>? Enabled = null);

/// <summary>
/// The layout of an agent's Capabilities tab, the one Claude Code's tab has: the title row with the add button, tereditor's tools row, then one
/// band per kind of thing with its rows, each closed by a line, or one sentence when there is nothing. Control names come from a prefix
/// (<c>OmpExtension</c>, <c>PiPackage</c>) so each tool's checks find its own rows. The parts keep their own margins: the tab adds none.
/// </summary>
public static class AgentCapabilities
{
    /// <summary>The class every shared row carries, so checks can tell the shared rows from a copy.</summary>
    public const string RowClass = "agent-capability-row";
    /// <summary>The class of the title row.</summary>
    public const string HeaderClass = "agent-capability-header";
    /// <summary>The class of a section's band.</summary>
    public const string BandClass = "agent-capability-band";
    /// <summary>What a tab says when the agent has nothing but tereditor's tools.</summary>
    public const string NothingText = "No additional capabilities are configured here.";

    /// <summary>A heading in the small capitals every agent pane uses.</summary>
    public static TextBlock Heading(string title) => Ui.Text(title.ToUpperInvariant(), Ui.Muted, 11);

    /// <summary>The word a row's switch shows. It acts at once, so it has no ellipsis.</summary>
    public static string ToggleLabel(bool enabled) => enabled ? "Turn off" : "Turn on";

    /// <summary>
    /// The title row, WHAT <paramref name="agent"/> CAN REACH, with the add button <c>{prefix}Add</c> at its right end. The button opens the menu
    /// <c>{prefix}AddMenu</c> with <paramref name="add"/>, each entry named <c>{prefix}Add_{id}</c>; an agent that cannot add has no button.
    /// </summary>
    public static Control Header(string agent, string prefix, params IReadOnlyList<AgentAddItem> add)
    {
        var row = new DockPanel { Margin = new Thickness(8, 4) };
        // As tall as with the button, so every agent's title sits on the same line.
        row.MinHeight = 24;
        if (add.Count > 0)
        {
            var button = MenuButton("add", "Add to " + agent, prefix + "AddMenu", () => add.Select(item =>
            {
                var entry = Ui.Menu(item.Label, item.Run);
                entry.Name = prefix + "Add_" + item.Id;
                entry.IsEnabled = item.Enabled?.Invoke() ?? true;
                return entry;
            }));
            button.Name = prefix + "Add";
            button.Width = button.Height = 24;
            row.Children.Add(button);
        }
        row.Children.Add(Heading($"What {agent} can reach"));
        var header = new Border { Name = prefix + "Header", BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        header.Classes.Add(HeaderClass);
        return header;
    }

    /// <summary>The band above a section's rows.</summary>
    public static Border Band(string title)
    {
        var band = new Border { Background = Ui.Header, Padding = new Thickness(8, 2), Child = Heading(title) };
        band.Classes.Add(BandClass);
        return band;
    }

    /// <summary>A band with a row for each item; null when there are none, since a kind the agent has nothing of is not named.</summary>
    public static StackPanel? Section(string title, IEnumerable<AgentCapabilityItem> items, string prefix) => Section(title, items.Select(item => Row(item, prefix)), prefix);

    /// <summary>A band, named <c>{prefix}Section</c>, with rows already made by <see cref="Row"/>; null when there are none.</summary>
    public static StackPanel? Section(string title, IEnumerable<Control> content, string prefix)
    {
        var rows = content.ToArray();
        if (rows.Length == 0) return null;
        var section = new StackPanel { Name = prefix + "Section", Tag = title };
        section.Children.Add(Band(title));
        section.Children.AddRange(rows);
        return section;
    }

    /// <summary>
    /// Shows <paramref name="sections"/> in <paramref name="host"/>, leaving out the empty ones, or the one sentence that nothing is configured
    /// (named <c>{prefix}Nothing</c>).
    /// </summary>
    public static void Fill(Panel host, string prefix, params IEnumerable<Control?> sections)
    {
        host.Children.Clear();
        host.Children.AddRange(sections.OfType<Control>());
        if (host.Children.Count == 0) host.Children.Add(Line(NothingText, prefix + "Nothing"));
    }

    /// <summary>A sentence that stands alone in the tab: a state, or that nothing is configured.</summary>
    public static TextBlock Line(string text, string name, bool error = false)
    {
        var line = Ui.Note(text, error ? Ui.Danger : Ui.Muted, 13);
        line.Name = name;
        line.Margin = new Thickness(8);
        return line;
    }

    /// <summary>A small remark at the foot of the tab: where changes go, what the agent does differently.</summary>
    public static TextBlock Hint(string text, string name)
    {
        var hint = Ui.Note(text, Ui.Hint, 12);
        hint.Name = name;
        hint.Margin = new Thickness(8, 4);
        return hint;
    }

    /// <summary>
    /// One row, named <c>{prefix}Row</c> and tagged with the item's id; its parts are <c>{prefix}Name</c>, <c>{prefix}Scope</c>, <c>{prefix}Off</c>,
    /// <c>{prefix}Path</c> and the menu button <c>{prefix}Menu</c>, whose entries are <c>{prefix}SignIn</c>, <c>{prefix}Edit</c>,
    /// <c>{prefix}Toggle</c> and <c>{prefix}Remove</c>.
    /// </summary>
    public static Control Row(AgentCapabilityItem item, string prefix)
    {
        var column = new StackPanel { Margin = new Thickness(8, 4) };
        var head = new DockPanel();
        var actions = new[] { ("SignIn", item.SignIn), ("Edit", item.Edit), ("Toggle", item.Toggle), ("Remove", item.Remove) }.Where(action => action.Item2 is not null).ToArray();
        if (actions.Length > 0)
        {
            var button = MenuButton("more", $"Actions for {item.Name}", prefix + "Actions", () => actions.Select(action =>
            {
                var (label, run, enabled) = action.Item2!.Value;
                var entry = Ui.Menu(label, run);
                entry.Name = prefix + action.Item1;
                entry.IsEnabled = enabled;
                return entry;
            }));
            button.Name = prefix + "Menu";
            button.Width = button.Height = 22;
            button.Padding = new Thickness(4);
            head.Children.Add(button);
        }
        if (item.Trailing is { } trailing)
        {
            DockPanel.SetDock(trailing, Dock.Right);
            head.Children.Add(trailing);
        }
        if (!item.Enabled)
        {
            var off = Ui.Text("OFF", Ui.Hint, 10);
            off.Name = prefix + "Off";
            off.Margin = new Thickness(4, 0);
            DockPanel.SetDock(off, Dock.Right);
            head.Children.Add(off);
        }
        var name = Ui.Text(item.Name, Ui.TextBrush, 13);
        name.Name = prefix + "Name";
        ToolTip.SetTip(name, item.Name);
        head.Children.Add(name);
        column.Children.Add(head);

        // The version and the chips sit under the name, so the name keeps the row's full width; the scope goes beside the path when there is one.
        var tags = new WrapPanel { ItemSpacing = 4 };
        if (item.Version.Length > 0)
        {
            var version = Ui.Text(item.Version, Ui.Hint, 12);
            version.Name = prefix + "Version";
            tags.Children.Add(version);
        }
        foreach (var (text, chipName) in item.Chips) tags.Children.Add(ScopedSetting.ScopeChip(text, chipName));
        var scope = item.Scope.Length > 0 ? ScopedSetting.ScopeChip(item.Scope, prefix + "Scope") : null;
        if (item.Path.Length == 0 && scope is not null) tags.Children.Insert(0, scope);
        if (tags.Children.Count > 0) column.Children.Add(tags);
        if (item.Path.Length > 0)
        {
            var source = new WrapPanel { ItemSpacing = 4 };
            source.Children.Add(PathLine(item, prefix));
            if (scope is not null) source.Children.Add(scope);
            column.Children.Add(source);
        }
        if (item.Detail.Length > 0)
        {
            var detail = Ui.Note(item.Detail, Ui.Hint, 12);
            detail.Name = prefix + "Detail";
            detail.FontFamily = Ui.CodeFont;
            column.Children.Add(detail);
        }
        if (item.Description.Length > 0)
        {
            var description = Ui.Note(item.Description, Ui.Hint, 12);
            description.Name = prefix + "Description";
            column.Children.Add(description);
        }
        var row = new Border { Name = prefix + "Row", Tag = item.Id, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = column };
        row.Classes.Add(RowClass);
        return row;
    }

    private static Control PathLine(AgentCapabilityItem item, string prefix)
    {
        if (item.OpenPath is { } open) return ScopedSetting.SourcePath(item.Path, open, prefix + "Path");
        var path = new PathText { Name = prefix + "Path", Path = ScopedSetting.AbbreviateHomePath(item.Path), FontFamily = Ui.CodeFont, Foreground = Ui.Muted };
        ToolTip.SetTip(path, item.Path);
        return path;
    }

    // An icon button docked right whose menu is made when it opens, so its entries say what is possible then.
    private static Button MenuButton(string icon, string words, string menuName, Func<IEnumerable<MenuItem>> entries)
    {
        Button button = null!;
        button = Ui.IconButton(icon, words, () =>
        {
            var menu = new ContextMenu { Name = menuName, Placement = PlacementMode.BottomEdgeAlignedRight, PlacementTarget = button };
            foreach (var entry in entries()) menu.Items.Add(entry);
            button.ContextMenu = menu;
            menu.Open(button);
        });
        DockPanel.SetDock(button, Dock.Right);
        return button;
    }
}

/// <summary>What the dialog that adds from a typed source says.</summary>
/// <param name="Prefix">The control names' prefix.</param>
/// <param name="Title">The dialog's title, such as Add a plugin.</param>
/// <param name="Placeholder">The source forms the tool takes.</param>
/// <param name="AccessibleName">What a screen reader calls the source box.</param>
/// <param name="Hint">The command it runs and when the change loads.</param>
public sealed record AgentInstallWords(string Prefix, string Title, string Placeholder, string AccessibleName, string Hint);

/// <summary>
/// The dialog behind the add button of an agent that installs from a typed source: the source box, an option of the tool, the hint and
/// Install…, which closes it so the owner can ask with <see cref="AgentConfirm"/>. A source the tool cannot take keeps it open and says why. It is
/// tagged <c>{prefix}Dialog</c>; its parts are <c>{prefix}Source</c>, <c>{prefix}Problem</c>, <c>{prefix}Hint</c> and <c>{prefix}Install</c>.
/// </summary>
public static class AgentInstallDialog
{
    /// <summary>The name of the Cancel button, for checks.</summary>
    public const string CancelName = "AgentInstallDialogCancel";

    /// <summary>The typed source without surrounding blanks, or null when the user canceled.</summary>
    /// <param name="initial">What the box starts with, such as the source of an install that failed.</param>
    /// <param name="problem">Why a source cannot be taken, or null when it can.</param>
    /// <param name="option">A choice of the tool under the source box (Pi's Project settings).</param>
    public static async Task<string?> ShowAsync(Window owner, AgentInstallWords words, string initial, Func<string, string?> problem, Control? option = null)
    {
        var dialog = DialogWindow.Create(words.Title, 520);
        dialog.Tag = words.Prefix + "Dialog";
        var fields = dialog.FindControl<StackPanel>("DialogFields")!;
        var source = new TextBox { Name = words.Prefix + "Source", FontSize = 13, PlaceholderText = words.Placeholder, Text = initial };
        AutomationProperties.SetName(source, words.AccessibleName);
        fields.Children.Add(source);
        if (option is not null) fields.Children.Add(option);
        var why = Ui.Note("", Ui.Danger, 12);
        why.Name = words.Prefix + "Problem";
        why.IsVisible = false;
        fields.Children.Add(why);
        // The change is reported a moment after it happens, so a refusal of this very text must outlive it.
        var refusedText = "";
        source.TextChanged += (_, _) => why.IsVisible = why.IsVisible && (source.Text ?? "").Trim() == refusedText;
        var hint = Ui.Note(words.Hint, Ui.Hint, 12);
        hint.Name = words.Prefix + "Hint";
        fields.Children.Add(hint);
        string? typed = null;
        var actions = dialog.FindControl<StackPanel>("DialogActions")!;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.Name = CancelName;
        actions.Children.Add(cancel);
        void Accept()
        {
            var text = (source.Text ?? "").Trim();
            if (problem(text) is { } refused)
            {
                refusedText = text;
                why.Text = refused;
                why.IsVisible = true;
                return;
            }
            typed = text;
            dialog.Close();
        }
        var install = Ui.Button("Install…", Accept);
        install.Name = words.Prefix + "Install";
        actions.Children.Add(install);
        source.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Accept(); } };
        dialog.Opened += (_, _) => source.Focus();
        await dialog.ShowDialog(owner);
        return typed;
    }
}

/// <summary>
/// How a change of an agent's capabilities goes, under tereditor's tools row: the progress line, then the tool's output in code type (red for a
/// failure), with Cancel while it runs. It takes no room until there is something to say. Its parts are <c>{prefix}Result</c> and <c>{prefix}Cancel</c>.
/// </summary>
public sealed class AgentChangeStatus : StackPanel
{
    private readonly SelectableTextBlock result;
    private readonly Button cancel;

    /// <param name="prefix">The control names' prefix.</param>
    /// <param name="onCancel">Stops the running change.</param>
    public AgentChangeStatus(string prefix, Action onCancel)
    {
        Name = prefix + "Status";
        Margin = new Thickness(8, 4);
        Spacing = 4;
        IsVisible = false;
        result = new SelectableTextBlock { Name = prefix + "Result", FontSize = 12, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.CodeFont, Foreground = Ui.Muted };
        Children.Add(result);
        cancel = Ui.Button("Cancel", onCancel);
        cancel.Name = prefix + "Cancel";
        cancel.HorizontalAlignment = HorizontalAlignment.Left;
        cancel.IsVisible = false;
        Children.Add(cancel);
    }

    /// <summary>Cancel shows while a change runs.</summary>
    public void SetChanging(bool changing) => cancel.IsVisible = changing;

    /// <summary>Shows a progress line, the tool's output or why a change was refused; empty hides it.</summary>
    public void Show(string text, bool ok)
    {
        result.Text = text;
        result.Foreground = ok ? Ui.Muted : Ui.Danger;
        IsVisible = text.Length > 0;
    }
}