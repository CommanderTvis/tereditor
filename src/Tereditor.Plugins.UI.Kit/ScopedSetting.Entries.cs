using System.Text.Json;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// One set key as a pane shows it: the exact key (the row's tag, its tooltip and what Copy key copies), the plain title or
/// line label people read, the value control and where the value comes from (an empty scope shows no chip). Everything but the key and the value is optional.
/// </summary>
public sealed record SettingEntry(string Key, Control Value, ScopedSettingSource Source)
{
    /// <summary>The title a standalone row shows, or the label a line in a group shows, written by hand from the setting's description; null shows the exact key as the heading, in the code font, with no key line under it.</summary>
    public string? Title { get; init; }
    /// <summary>A muted word after the label naming which field of the label's thing is set ("Effort" for a model).</summary>
    public string? Detail { get; init; }
    /// <summary>Draws the label in the code font: a name people type exactly, such as an environment variable.</summary>
    public bool CodeTitle { get; init; }
    /// <summary>Shows the exact key under a written title. Never with a null title: the heading is then the key.</summary>
    public bool ShowKey { get; init; }
    /// <summary>The value is several lines (a list, a map): it goes under the title at the row's full width, not beside it.</summary>
    public bool ValueBelow { get; init; }
    public IReadOnlyList<ScopedSettingShadow> Shadowed { get; init; } = [];
    public IReadOnlyList<Control> Actions { get; init; } = [];
    public string? DocsUrl { get; init; }
    public string? DocsTitle { get; init; }
    public string? Description { get; init; }
    public string? Hint { get; init; }
    public string? Fallback { get; init; }
    public string? OverrideTip { get; init; }
    /// <summary>The value exactly as the file holds it, what Copy value copies.</summary>
    public string? RawValue { get; init; }
    /// <summary>The value in plain words, for the row's accessible name and the filter.</summary>
    public string? Words { get; init; }
    /// <summary>Opens the value's file at this key; the source path and the row's Open in file use it.</summary>
    public Action<string>? OnOpen { get; init; }
}

/// <summary>A family of keys shown as one block: its title and explanation once, then a compact line per key.</summary>
/// <param name="Key">The family's exact key prefix (<c>modelSettings</c>), the block's tag and tooltip.</param>
public sealed record SettingGroupInfo(string Key, string? Title)
{
    public string? Description { get; init; }
    public string? DocsUrl { get; init; }
    public string? DocsTitle { get; init; }
    /// <summary>Shows the exact prefix under a written title, for a family whose title does not carry it.</summary>
    public bool ShowKey { get; init; }
    /// <summary>Opens the shared file at the family's key, when every line comes from one file.</summary>
    public Action<string>? OnOpen { get; init; }
}

public static partial class ScopedSetting
{
    /// <summary>Maximum number of items a list or object shows before folding the rest behind "Show N more".</summary>
    public const int MaxCollapsedItems = 5;

    /// <summary>Maximum number of lines a single setting value shows before trimming with an ellipsis.</summary>
    public const int MaxCollapsedLines = TrimmedText.DefaultMaxLines;

    /// <summary>Whether a JSON value reads on several lines (a multi-item list, a list containing maps/lists, or a non-empty map) and so belongs under its title at full width.</summary>
    public static bool IsMultiline(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.GetArrayLength() > 1 || value.EnumerateArray().Any(item => item.ValueKind is JsonValueKind.Object or JsonValueKind.Array),
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => false
    };

    /// <summary>
    /// A value as people read it: text as written, On and Off, numbers with separators, a list as one item per line, a
    /// map as name and value pairs (nested maps indented), nothing as "None". No quotes, brackets or braces.
    /// Long strings show at most <see cref="MaxCollapsedLines"/> lines with an ellipsis and expand on click; lists and
    /// maps show at most <see cref="MaxCollapsedItems"/> entries with "Show N more", building hidden entries only on expand.
    /// <paramref name="words"/> turns a text value into its word (a closed-set choice, a model's name); <paramref name="code"/>
    /// draws text in the code font, for commands, paths and rules people type exactly.
    /// </summary>
    public static Control ValueView(JsonElement value, Func<string, string>? words = null, bool code = false, IBrush? color = null, string name = "SettingValue")
    {
        var brush = color ?? Ui.TextBrush;
        Control view = value.ValueKind switch
        {
            JsonValueKind.Array when value.GetArrayLength() > 0 => List(value, words, code, brush),
            JsonValueKind.Object when value.EnumerateObject().Any() => Pairs(value.EnumerateObject().Select(member => (member.Name, member.Value)), words, code, brush),
            _ => Scalar(value, words, code, brush)
        };
        view.Name = name;
        return view;
    }

    private static TrimmedText Scalar(JsonElement value, Func<string, string>? words, bool code, IBrush brush)
    {
        var plain = SettingWords.Plain(value, words);
        var empty = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined || value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0
            || value.ValueKind is JsonValueKind.Array or JsonValueKind.Object;
        return new TrimmedText(plain, empty ? Ui.Hint : brush, 12, code: !empty && code && value.ValueKind == JsonValueKind.String, italic: empty);
    }

    private static StackPanel List(JsonElement value, Func<string, string>? words, bool code, IBrush brush)
    {
        var count = value.GetArrayLength();
        // Maps in a list sit apart, so their pairs do not run together.
        var hasObjects = false;
        var head = new JsonElement[Math.Min(count, MaxCollapsedItems)];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object) hasObjects = true;
            if (index < head.Length) head[index] = item.Clone();
            index++;
        }
        // Hidden items are never turned into controls until expanded; clone once so expanding stays valid after a caller disposes its JsonDocument.
        JsonElement? remainingSource = count > MaxCollapsedItems ? value.Clone() : null;
        JsonElement[]? tail = null;
        Control BuildItem(int i)
        {
            JsonElement item;
            if (i < head.Length) item = head[i];
            else
            {
                tail ??= [.. remainingSource!.Value.EnumerateArray().Skip(head.Length)];
                item = tail[i - head.Length];
            }
            return item.ValueKind switch
            {
                JsonValueKind.Object => Pairs(item.EnumerateObject().Select(member => (member.Name, member.Value)), words, code, brush),
                JsonValueKind.Array when item.GetArrayLength() > 0 => ValueView(item, words, code, brush, "SettingValuePart"),
                _ => Scalar(item, words, code, brush)
            };
        }
        return CollapsibleList(count, hasObjects ? 8 : 2, BuildItem);
    }

    /// <summary>Name and value pairs, the name muted and the value after it; a nested map or list sits indented under its name.</summary>
    public static Control Pairs(IEnumerable<(string Name, JsonElement Value)> pairs, Func<string, string>? words = null, bool code = false, IBrush? color = null)
    {
        var brush = color ?? Ui.TextBrush;
        var all = pairs.Select(pair => (pair.Name, Value: pair.Value.Clone())).ToArray();
        Control BuildPair(int i)
        {
            var (name, value) = all[i];
            var label = Ui.Text(name, Ui.Muted, 12);
            label.Margin = new Thickness(0, 0, 8, 0);
            label.VerticalAlignment = VerticalAlignment.Top;
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                (value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().Any() : value.GetArrayLength() > 0))
            {
                var block = new StackPanel { Spacing = 2 };
                block.Children.Add(label);
                var nested = ValueView(value, words, code, brush, "SettingValuePart");
                nested.Margin = new Thickness(12, 0, 0, 0);
                block.Children.Add(nested);
                return block;
            }
            var line = new WrapPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(label);
            line.Children.Add(Scalar(value, words, code, brush));
            return line;
        }
        return CollapsibleList(all.Length, 2, BuildPair);
    }

    /// <summary>
    /// Trims an editable setting value's <paramref name="text"/> to <paramref name="maxLines"/> lines with an ellipsis and
    /// attaches a quiet "Show more" / "Show less" button to <paramref name="host"/> only while the text overflows at the
    /// current width (or is expanded), so clicking the link still opens the editor while short values allocate no extra button.
    /// </summary>
    public static void AttachTrimToggle(Panel host, TextBlock text, string fullText, int maxLines = MaxCollapsedLines)
    {
        var limit = Math.Max(1, maxLines);
        var collapsed = TrimmedText.CollapseLines(fullText, limit, out var hasExtraLines);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.MaxLines = limit;
        text.Text = collapsed;
        var expanded = false;
        Button? toggle = null;
        TextBlock? label = null;
        void ShowToggle(bool visible)
        {
            if (visible)
            {
                if (toggle is null)
                {
                    (toggle, label) = MoreButton("SettingValueToggle", "Show more", () =>
                    {
                        expanded = !expanded;
                        text.MaxLines = expanded ? 0 : limit;
                        text.TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
                        text.Text = expanded ? fullText : collapsed;
                        label!.Text = expanded ? "Show less" : "Show more";
                        AutomationProperties.SetName(toggle!, label.Text);
                        Refresh();
                    });
                }
                if (!host.Children.Contains(toggle)) host.Children.Add(toggle);
            }
            else if (toggle is not null)
            {
                host.Children.Remove(toggle);
            }
        }
        var lastWidth = double.NaN;
        void Refresh()
        {
            if (expanded) { ShowToggle(true); return; }
            var width = text.Bounds.Width;
            if (width > 0)
            {
                if (!double.IsNaN(lastWidth) && Math.Abs(width - lastWidth) > 0.5 && text.Text != collapsed)
                    text.Text = collapsed;
                lastWidth = width;
                if (TrimmedText.ClipAtNewlineWithEllipsis(text, text.Text ?? "") is { } clipped)
                    text.Text = clipped;
            }
            var overflow = hasExtraLines || (width > 0 && (TrimmedText.IsTruncated(text) || text.Text != fullText));
            ShowToggle(overflow);
        }
        if (hasExtraLines) ShowToggle(true);
        text.PropertyChanged += (_, e) => { if (e.Property == Visual.BoundsProperty) Refresh(); };
    }

    private static StackPanel CollapsibleList(int count, double spacing, Func<int, Control> buildItem, int limit = MaxCollapsedItems)
    {
        var panel = new StackPanel { Spacing = spacing };
        var initial = Math.Min(count, limit);
        for (var i = 0; i < initial; i++) panel.Children.Add(buildItem(i));
        if (count <= limit) return panel;
        var hidden = count - limit;
        var expanded = false;
        StackPanel? rest = null;
        Button toggle = null!;
        TextBlock label = null!;
        (toggle, label) = MoreButton("SettingListToggle", $"Show {hidden} more", () =>
        {
            expanded = !expanded;
            if (expanded)
            {
                if (rest is null)
                {
                    rest = new StackPanel { Name = "SettingListRest", Spacing = spacing };
                    for (var i = limit; i < count; i++) rest.Children.Add(buildItem(i));
                }
                panel.Children.Insert(panel.Children.Count - 1, rest);
                label.Text = "Show less";
            }
            else
            {
                if (rest is not null) panel.Children.Remove(rest);
                label.Text = $"Show {hidden} more";
            }
            AutomationProperties.SetName(toggle, label.Text);
        });
        panel.Children.Add(toggle);
        return panel;
    }

    private static (Button Button, TextBlock Label) MoreButton(string name, string text, Action onClick)
    {
        var label = Ui.Text(text, Ui.Accent, 11);
        label.TextTrimming = TextTrimming.None;
        var button = new Button
        {
            Name = name,
            Content = label,
            Padding = new Thickness(0, 2),
            MinHeight = 0,
            MinWidth = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Classes.Add("quiet");
        button.Classes.Add("setting-more");
        label.ClearValue(TextBlock.ForegroundProperty);
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return (button, label);
    }

    /// <summary>
    /// The right-click menu every setting row and line carries: copy the exact key, copy the exact value, open the file at
    /// the key. <paramref name="onCopy"/> null leaves the copy items out.
    /// </summary>
    internal static ContextMenu? EntryMenu(SettingEntry entry, Action<string>? onCopy)
    {
        var items = new List<MenuItem>();
        if (onCopy is not null)
        {
            items.Add(MenuItem("SettingCopyKey", "Copy setting key", () => onCopy(entry.Key)));
            if (entry.RawValue is { } raw) items.Add(MenuItem("SettingCopyValue", "Copy value", () => onCopy(raw)));
        }
        if (entry.OnOpen is { } open && entry.Source.Path is { } path) items.Add(MenuItem("SettingOpenAtKey", "Open in file at this key", () => open(path)));
        if (items.Count == 0) return null;
        var menu = new ContextMenu { Name = "SettingMenu", Placement = PlacementMode.Pointer };
        foreach (var item in items) menu.Items.Add(item);
        return menu;
    }

    private static MenuItem MenuItem(string name, string header, Action onClick)
    {
        var item = Ui.Menu(header, onClick);
        item.Name = name;
        return item;
    }

    // The title or label: plain words, or the exact key in the code font when there are none; linked to the reference when documented.
    private static Control Heading(string namePrefix, SettingEntry entry, double size, bool line)
    {
        var words = entry.Title ?? entry.Key;
        var text = Ui.Text(words, Ui.TextBrush, size);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        if (entry.Title is null || entry.CodeTitle) { text.FontFamily = Ui.CodeFont; text.FontSize = 12; }
        if (!line) text.FontWeight = FontWeight.SemiBold;
        var tip = entry.DocsUrl is not null && entry.DocsTitle is not null ? entry.Key + "\n" + entry.DocsTitle : entry.Key;
        if (entry.DocsUrl is not { } docs)
        {
            text.Name = namePrefix + "SettingTitle";
            ToolTip.SetTip(text, tip);
            return text;
        }
        var link = new Button
        {
            Name = namePrefix + "SettingDocs",
            Tag = docs,
            Content = text,
            Padding = new Thickness(0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        link.Classes.Add("quiet");
        link.Classes.Add("doc-link");
        text.Name = namePrefix + "SettingTitle";
        text.ClearValue(TextBlock.ForegroundProperty);
        ToolTip.SetTip(link, tip);
        AutomationProperties.SetName(link, words);
        link.Click += (_, _) => TopLevel.GetTopLevel(link)?.Launcher.LaunchUriAsync(new Uri(docs));
        return link;
    }

    // The value with the override mark after it; a dock rather than a horizontal stack, so a long value wraps at the row's width.
    private static Control ValueCell(string namePrefix, SettingEntry entry)
    {
        var cell = new DockPanel { VerticalAlignment = VerticalAlignment.Top };
        if (entry.OverrideTip is not null)
        {
            var mark = OverrideMark(entry.OverrideTip, namePrefix + "OverrideMark");
            mark.VerticalAlignment = VerticalAlignment.Top;
            mark.Margin = new Thickness(4, 2, 0, 0);
            DockPanel.SetDock(mark, Dock.Right);
            cell.Children.Add(mark);
        }
        entry.Value.VerticalAlignment = VerticalAlignment.Top;
        cell.Children.Add(entry.Value);
        return cell;
    }

    // A several-line value under its title, indented, with the override mark already after the title.
    private static Control Below(Control value)
    {
        value.Margin = new Thickness(12, 2, 0, 2);
        value.VerticalAlignment = VerticalAlignment.Top;
        return value;
    }

    private static TextBlock KeyLine(string namePrefix, string key)
    {
        var text = Ui.Text(key, Ui.Hint, 11);
        text.Name = namePrefix + "SettingKey";
        text.FontFamily = Ui.CodeFont;
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        return text;
    }

    private static TextBlock Muted(string name, string text, IBrush brush, double size)
    {
        var block = Ui.Text(text, brush, size);
        block.Name = name;
        block.TextWrapping = TextWrapping.Wrap;
        block.TextTrimming = TextTrimming.None;
        return block;
    }

    private static Control Shadow(string namePrefix, ScopedSettingShadow shadow)
    {
        var line = new DockPanel { Name = namePrefix + "SettingShadowed", Margin = new Thickness(8, 2, 0, 0) };
        var chip = ScopeChip(shadow.Scope, namePrefix + "ScopeChip");
        chip.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(chip, Dock.Right);
        line.Children.Add(chip);
        var text = new TrimmedText(shadow.ValueText, Ui.Hint, 12, tooltip: shadow.Path ?? shadow.ValueText, decorations: TextDecorations.Strikethrough);
        AutomationProperties.SetName(text, "Overridden: " + shadow.ValueText);
        line.Children.Add(text);
        return line;
    }

    // Path, chip and actions on one line: the actions and the chip keep the right edge, the path takes the rest and trims.
    private static DockPanel Footer(string namePrefix, ScopedSettingSource source, IReadOnlyList<Control> actions, Action<string>? onOpen, bool chip = true, bool path = true)
    {
        var meta = new DockPanel { LastChildFill = path && source.Path is not null };
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
        foreach (var action in actions) end.Children.Add(action);
        DockPanel.SetDock(end, Dock.Right);
        meta.Children.Add(end);
        if (chip && source.Scope.Length > 0)
        {
            var pill = ScopeChip(source.Scope, namePrefix + "ScopeChip");
            pill.Margin = new Thickness(4, 0, 4, 0);
            pill.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(pill, Dock.Right);
            meta.Children.Add(pill);
        }
        if (path && source.Path is { } file) meta.Children.Add(onOpen is not null
            ? SourcePath(file, onOpen, namePrefix + "OpenSource")
            // Nothing opens this file from here, so its path is text to read and copy, not a link.
            : new PathText { Name = namePrefix + "Source", Path = AbbreviateHomePath(file), FontFamily = Ui.CodeFont, Foreground = Ui.Muted });
        return meta;
    }

    /// <summary>
    /// One setting as a standalone row: its plain title (linked to its reference entry) with the value beside it when it
    /// fits and under it otherwise, what it does, its default, then its file, scope and actions, then every value it
    /// shadows. The exact key is the row's tag and its title's tooltip, and the right-click menu copies it.
    /// </summary>
    public static Control SettingRow(string namePrefix, SettingEntry entry, Action<string>? onCopy)
    {
        var row = new StackPanel { Name = namePrefix + "Setting", Tag = entry.Key, Spacing = 2, Margin = new Thickness(8, 4) };
        var head = new WrapPanel { Orientation = Orientation.Horizontal };
        var heading = Heading(namePrefix, entry, 13, false);
        heading.Margin = new Thickness(0, 0, 8, 0);
        head.Children.Add(heading);
        if (!entry.ValueBelow) head.Children.Add(ValueCell(namePrefix, entry));
        else if (entry.OverrideTip is not null) head.Children.Add(OverrideMark(entry.OverrideTip, namePrefix + "OverrideMark"));
        row.Children.Add(head);
        if (entry.ValueBelow) row.Children.Add(Below(entry.Value));
        if (entry.ShowKey) row.Children.Add(KeyLine(namePrefix, entry.Key));
        // What the key does, then its type and default: muted lines that wrap, and the row's accessible description.
        if (entry.Description is { Length: > 0 } description)
        {
            row.Children.Add(Muted(namePrefix + "SettingSummary", description, Ui.Muted, 12));
            AutomationProperties.SetHelpText(row, string.Join(". ", new[] { description, entry.Hint, entry.Fallback is { Length: > 0 } ? "Default: " + entry.Fallback : null }.Where(part => part is { Length: > 0 })));
            if (entry.Hint is { Length: > 0 } hint) row.Children.Add(Muted(namePrefix + "SettingHint", hint, Ui.Hint, 11));
            if (entry.Fallback is { Length: > 0 } fallback) row.Children.Add(Muted(namePrefix + "SettingDefault", "Default: " + fallback, Ui.Hint, 11));
        }
        if (entry.Source.Path is not null || entry.Source.Scope.Length > 0 || entry.Actions.Count > 0) row.Children.Add(Footer(namePrefix, entry.Source, entry.Actions, entry.OnOpen));
        foreach (var shadow in entry.Shadowed) row.Children.Add(Shadow(namePrefix, shadow));
        AutomationProperties.SetName(row, (entry.Title ?? entry.Key) + (entry.Words is { } words ? ": " + words : ""));
        var border = new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row, Background = Brushes.Transparent };
        border.ContextMenu = EntryMenu(entry, onCopy);
        return border;
    }

    /// <summary>
    /// A family of keys as one block: the family's title (linked to its reference entry) and explanation once, the file and
    /// scope once (those of most lines), then one compact line per key: its label, the field in muted words, the
    /// value, and the line's actions at the right. A line keeps its own explanation, file and scope only where they differ
    /// from the block's. Each line is named <c>{prefix}Setting</c> and tagged with its exact key, like a standalone row.
    /// </summary>
    public static Control SettingGroup(string namePrefix, SettingGroupInfo group, IReadOnlyList<SettingEntry> lines, Action<string>? onCopy = null)
    {
        var block = new StackPanel { Name = namePrefix + "SettingGroup", Tag = group.Key, Spacing = 2, Margin = new Thickness(8, 4) };
        var heading = Heading(namePrefix + "Group", new SettingEntry(group.Key, new Panel(), new("", null))
        {
            Title = group.Title,
            DocsUrl = group.DocsUrl,
            DocsTitle = group.DocsTitle
        }, 13, false);
        block.Children.Add(heading);
        if (group.ShowKey) block.Children.Add(KeyLine(namePrefix + "Group", group.Key));
        if (group.Description is { Length: > 0 } description)
        {
            block.Children.Add(Muted(namePrefix + "SettingGroupSummary", description, Ui.Muted, 12));
            AutomationProperties.SetHelpText(block, description);
        }
        AutomationProperties.SetName(block, group.Title);
        // The file most lines come from is named once in the header; a line from another file names its own.
        var common = lines.GroupBy(line => line.Source).OrderByDescending(group => group.Count()).First();
        var shared = common.Count() > 1 || lines.Count == 1 ? common.Key : null;
        if (shared is not null)
        {
            var first = lines.First(line => line.Source == shared);
            var source = Footer(namePrefix + "Group", shared, [], group.OnOpen ?? first.OnOpen);
            source.Name = namePrefix + "SettingGroupSource";
            block.Children.Add(source);
        }
        var body = new StackPanel { Spacing = 0, Margin = new Thickness(0, 2, 0, 0) };
        foreach (var line in lines) body.Children.Add(Line(namePrefix, line, group.Description, line.Source != shared, onCopy));
        block.Children.Add(body);
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = block };
    }

    private static Control Line(string namePrefix, SettingEntry entry, string? groupDescription, bool ownSource, Action<string>? onCopy)
    {
        var line = new StackPanel { Name = namePrefix + "Setting", Tag = entry.Key, Spacing = 2, Margin = new Thickness(0, 2), Background = Brushes.Transparent };
        var row = new DockPanel();
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
        if (ownSource)
        {
            var chip = ScopeChip(entry.Source.Scope, namePrefix + "ScopeChip");
            chip.VerticalAlignment = VerticalAlignment.Top;
            end.Children.Add(chip);
        }
        foreach (var action in entry.Actions) end.Children.Add(action);
        DockPanel.SetDock(end, Dock.Right);
        row.Children.Add(end);
        var words = new WrapPanel { Orientation = Orientation.Horizontal };
        var label = Heading(namePrefix, entry, 12, true);
        label.Margin = new Thickness(0, 0, 8, 0);
        words.Children.Add(label);
        if (entry.Detail is { Length: > 0 } detail)
        {
            var field = Ui.Text(detail, Ui.Muted, 12);
            field.Name = namePrefix + "SettingField";
            field.Margin = new Thickness(0, 0, 8, 0);
            field.VerticalAlignment = VerticalAlignment.Top;
            words.Children.Add(field);
        }
        if (!entry.ValueBelow) words.Children.Add(ValueCell(namePrefix, entry));
        else if (entry.OverrideTip is not null) words.Children.Add(OverrideMark(entry.OverrideTip, namePrefix + "OverrideMark"));
        row.Children.Add(words);
        line.Children.Add(row);
        if (entry.ValueBelow) line.Children.Add(Below(entry.Value));
        if (entry.ShowKey) line.Children.Add(KeyLine(namePrefix, entry.Key));
        if (entry.Description is { Length: > 0 } description && description != groupDescription)
        {
            line.Children.Add(Muted(namePrefix + "SettingSummary", description, Ui.Hint, 11));
            AutomationProperties.SetHelpText(line, description);
        }
        if (ownSource && entry.Source.Path is not null) line.Children.Add(Footer(namePrefix, entry.Source, [], entry.OnOpen, chip: false));
        foreach (var shadow in entry.Shadowed) line.Children.Add(Shadow(namePrefix, shadow));
        AutomationProperties.SetName(line, string.Join(" ", new[] { entry.Title ?? entry.Key, entry.Detail, entry.Words }.Where(part => part is { Length: > 0 })));
        line.ContextMenu = EntryMenu(entry, onCopy);
        return line;
    }
}