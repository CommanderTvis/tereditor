using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>Where a setting's value is declared: its scope and the file, or no file for a value nothing on disk holds.</summary>
public sealed record ScopedSettingSource(string Scope, string? Path);

/// <summary>A value a higher-precedence scope overrides, shown struck through under the winner.</summary>
public sealed record ScopedSettingShadow(string Scope, string? Path, string ValueText);

/// <summary>
/// The rows a configuration pane is built from: a scope chip, a source path that opens its file, row actions, a setting
/// row that reads as a title and its value in words, a block for a family of keys, and the filter-and-add bar above them.
/// </summary>
public static partial class ScopedSetting
{
    /// <summary>The connected host's own home folder, set by the app from the host state; null while unknown, and then no path is abbreviated.</summary>
    public static string? HostHome { get; set; }

    /// <summary>
    /// The one switch for Windows paths: off, a Windows path (drive letter or backslashes) is shown as it is, because cmd and
    /// PowerShell users do not read <c>C:\Users\name</c> as <c>~</c>. On, it becomes <c>~</c> with the host's separators kept,
    /// so <c>C:\Users\name\Projects\x</c> reads <c>~\Projects\x</c>. Flip it here to enable.
    /// </summary>
    internal const bool AbbreviateWindowsHome = false;

    /// <summary>
    /// A path with the host's home folder written as <c>~</c>, for display only (tooltips and copies keep the full path). Only
    /// the host's home (<see cref="HostHome"/>, or <paramref name="home"/> when given), as a whole-segment prefix, becomes <c>~</c>;
    /// with no home known, another user's home or a path outside it the path is shown in full.
    /// </summary>
    public static string AbbreviateHomePath(string path, string? home = null) => Abbreviate(path, home ?? HostHome, AbbreviateWindowsHome);

    internal static string Abbreviate(string path, string? home, bool windows)
    {
        var isWindows = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' || path.Contains('\\');
        if (isWindows && !windows || string.IsNullOrEmpty(home)) return path;
        var folder = home.TrimEnd('/', '\\');
        if (folder.Length == 0) return path;
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (path.Equals(folder, comparison)) return "~";
        return path.StartsWith(folder, comparison) && path.Length > folder.Length && path[folder.Length] is '/' or '\\' ? "~" + path[folder.Length..] : path;
    }

    private static (IBrush Background, IBrush Foreground) ScopeColours(string scope) => scope switch
    {
        "managed" or "system" => (Ui.Elevated, Ui.Muted),
        "local" => (Ui.DangerWash, Ui.Danger),
        "project" => (Ui.WarningWash, Ui.Warning),
        "user" or "global" => (Ui.InfoWash, Ui.Info),
        _ => (Ui.Elevated, Ui.Hint)
    };

    /// <summary>The upper-case pill naming a scope, coloured by how widely it applies; a <paramref name="meaning"/> joins it inside the same pill.</summary>
    public static Border ScopeChip(string scope, string name = "ScopeChip", string? meaning = null)
    {
        var text = Ui.Text(meaning is null ? scope.ToUpperInvariant() : scope.ToUpperInvariant() + " \u00B7 " + meaning, ScopeColours(scope).Foreground, 10);
        text.TextWrapping = TextWrapping.Wrap;
        var (background, foreground) = ScopeColours(scope);
        return new Border
        {
            Name = name,
            Tag = scope,
            Background = background,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = text
        };
    }

    /// <summary>The small info icon after a value for a key the product sets itself; the tip says why the file value is not used.</summary>
    public static Control OverrideMark(string tip, string name = "OverrideMark")
    {
        var mark = new Border { Name = name, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = Ui.Icon("alertInfo", Ui.Accent, 12) };
        ToolTip.SetTip(mark, tip);
        AutomationProperties.SetName(mark, tip);
        return mark;
    }

    /// <summary>A home-abbreviated path that opens its file when clicked, with the whole path on hover.</summary>
    public static Button SourcePath(string path, Action<string> onOpen, string name = "SourcePath")
    {
        var text = Ui.Text(AbbreviateHomePath(path), Ui.Muted, 12);
        text.FontFamily = Ui.CodeFont;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.TextWrapping = TextWrapping.NoWrap;
        var button = new Button
        {
            Name = name,
            Tag = path,
            Content = text,
            Padding = new Thickness(0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Classes.Add("quiet");
        button.Classes.Add("source-path");
        text.ClearValue(TextBlock.ForegroundProperty);
        ToolTip.SetTip(button, path);
        AutomationProperties.SetName(button, path);
        button.Click += (_, _) => onOpen(path);
        return button;
    }

    /// <summary>A small upper-case outline action at the end of a row; <paramref name="danger"/> turns its hover red.</summary>
    public static Button RowAction(string name, string label, Action onClick, bool danger = false)
    {
        var text = Ui.Text(label.ToUpperInvariant(), danger ? Ui.Hint : Ui.Muted, 10);
        var button = new Button
        {
            Name = name,
            Content = text,
            Padding = new Thickness(8, 0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("row-action");
        button.Classes.Set("danger", danger);
        text.ClearValue(TextBlock.ForegroundProperty);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>
    /// One setting from loose parts: the same row as <see cref="SettingRow(string, SettingEntry, Action{string}?)"/> with the
    /// exact key as its title. Prefer the entry form, which takes a plain title, the value's words and the copy menu.
    /// </summary>
    public static Control SettingRow(string namePrefix, string settingKey, Control value, ScopedSettingSource source,
        IReadOnlyList<ScopedSettingShadow> shadowed, Action<string> onOpen, IEnumerable<Control>? actions = null,
        string? docsUrl = null, string? docsTitle = null, string? description = null, string? hint = null, string? overrideTip = null, string? fallback = null) =>
        SettingRow(namePrefix, new SettingEntry(settingKey, value, source)
        {
            Shadowed = shadowed,
            Actions = [.. actions ?? []],
            DocsUrl = docsUrl,
            DocsTitle = docsTitle,
            Description = description,
            Hint = hint,
            OverrideTip = overrideTip,
            Fallback = fallback,
            OnOpen = onOpen
        }, null);

    /// <summary>The filter-and-add bar above a settings list; <paramref name="onAdd"/> null leaves the add button out.</summary>
    public static Control SettingsToolbar(string namePrefix, string query, Action<string> onQuery, Action? onAdd)
    {
        var bar = new DockPanel { Margin = new Thickness(8) };
        if (onAdd is not null)
        {
            var add = Ui.Button("Add a setting", onAdd, "add");
            add.Name = namePrefix + "SettingAdd";
            add.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(add, Dock.Right);
            bar.Children.Add(add);
        }
        var filter = new TextBox { Name = namePrefix + "SettingFilter", Text = query, PlaceholderText = "Filter settings…" };
        AutomationProperties.SetName(filter, "Filter settings by name, key or value");
        filter.TextChanged += (_, _) => onQuery(filter.Text ?? "");
        bar.Children.Add(filter);
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
    }
}