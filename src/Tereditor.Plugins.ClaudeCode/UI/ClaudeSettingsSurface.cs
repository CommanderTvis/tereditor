using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>What the settings surface asks of the pane: its filter state, opening a file at a key, composing a value and reviewing an edit.</summary>
internal interface IClaudeSettingsHost
{
    string Query { get; set; }
    bool ShowDocumented { get; set; }
    void Open(string path, IReadOnlyList<string>? keyPath);
    void Compose(string key, JsonElement? value, IReadOnlyList<string> knownKeys);
    void Review(PendingEdit pending);
}

/// <summary>The Settings tab: the set keys with their source and shadowed values, then the documented keys no file sets.</summary>
internal static class ClaudeSettingsSurface
{
    public static Control Create(IClaudeSettingsHost host, ClaudeConfigSnapshot current)
    {
        var view = new DockPanel();
        var rows = new StackPanel();
        void Fill()
        {
            rows.Children.Clear();
            var shown = current.Settings.Where(entry => entry.Key.Contains(host.Query, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var entry in shown) rows.Children.Add(SettingRow(host, entry, current.KnownSettingKeys));
            // After the set keys, the documented ones no file sets: listed while filtering, or on request.
            var unset = ClaudeSettingsReference.Unset(current.Settings.Select(entry => entry.Key), host.Query);
            if (shown.Length == 0 && unset.Count == 0) { var none = Ui.Note("No keys match.", Ui.Muted, 13); none.Margin = new Thickness(8); rows.Children.Add(none); }
            if (unset.Count == 0) return;
            if (host.Query.Length == 0 && !host.ShowDocumented)
            {
                var more = Ui.Button($"Show {unset.Count} documented settings that are not set", () => { host.ShowDocumented = true; Fill(); });
                more.Name = "ClaudeSettingShowDocumented";
                more.Margin = new Thickness(8);
                rows.Children.Add(more);
                return;
            }
            var heading = Ui.Text("NOT SET · DOCUMENTED BY CLAUDE CODE", Ui.Hint, 10);
            heading.Name = "ClaudeUnsetHeading";
            heading.Margin = new Thickness(8, 12, 8, 4);
            rows.Children.Add(heading);
            foreach (var entry in unset) rows.Children.Add(UnsetRow(host, entry, current.KnownSettingKeys));
        }
        var toolbar = ScopedSetting.SettingsToolbar("Claude", host.Query, query => { host.Query = query; Fill(); },
            () => host.Compose("", null, current.KnownSettingKeys));
        DockPanel.SetDock(toolbar, Dock.Top);
        view.Children.Add(toolbar);
        view.Children.Add(rows);
        Fill();
        return view;
    }

    /// <summary>
    /// A documented key no file sets: its name (linked to its reference entry), type, one-line summary and default,
    /// and Set, which composes a value with the editor its type implies and reviews it like any other change. Keys
    /// only managed settings or <c>~/.claude.json</c> read say so instead of offering Set.
    /// </summary>
    private static Control UnsetRow(IClaudeSettingsHost host, ClaudeDocumentedSetting entry, IReadOnlyList<string> knownKeys)
    {
        var row = new StackPanel { Name = "ClaudeUnsetSetting", Tag = entry.Key, Spacing = 2, Margin = new Thickness(8, 4) };
        var head = new DockPanel();
        var scopes = ClaudeSettingsReference.WritableScopes(entry);
        Control action;
        if (scopes.Count > 0 && ClaudeSettingSuggestions.ShapeFor(entry.Key) is not null)
            action = ScopedSetting.RowAction("ClaudeSettingSet", "Set", () => host.Compose(entry.Key, null, knownKeys));
        else
        {
            var note = Ui.Text(entry.Scope == "Global config" ? "IN ~/.claude.json" : scopes.Count == 0 ? "MANAGED ONLY" : "EDIT AS A FILE", Ui.Hint, 10);
            note.Name = "ClaudeSettingUnsettable";
            ToolTip.SetTip(note, entry.Scope == "Global config" ? "Claude Code reads this key from ~/.claude.json, not from a settings file"
                : scopes.Count == 0 ? "Only managed settings, which your organization deploys, read this key"
                : "Only text, numbers, on/off and lists of text are editable here");
            note.VerticalAlignment = VerticalAlignment.Center;
            action = note;
        }
        DockPanel.SetDock(action, Dock.Right);
        head.Children.Add(action);
        var key = new WrapPanel { Orientation = Orientation.Horizontal };
        var docs = $"{ClaudeSettingsReference.DocsUrl}#{entry.Anchor}";
        var keyText = ClaudeParts.Code(entry.Key, Ui.TextBrush);
        var link = new Button
        {
            Name = "ClaudeSettingDocs",
            Tag = docs,
            Content = keyText,
            Padding = new Thickness(0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        link.Classes.Add("quiet");
        link.Classes.Add("doc-link");
        keyText.ClearValue(TextBlock.ForegroundProperty);
        ToolTip.SetTip(link, "What this key does, in Claude Code's reference");
        link.Click += (_, _) => TopLevel.GetTopLevel(link)?.Launcher.LaunchUriAsync(new Uri(docs));
        key.Children.Add(link);
        var type = Ui.Text("  " + (entry.Values is { } values && entry.Type.EndsWith("one of", StringComparison.Ordinal) ? $"{entry.Type} {string.Join(", ", values)}" : entry.Type), Ui.Hint, 11);
        type.Name = "ClaudeUnsetType";
        type.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(type, entry.Type);
        key.Children.Add(type);
        head.Children.Add(key);
        row.Children.Add(head);
        var summary = ClaudeParts.Wrapped(entry.Summary, Ui.Muted);
        summary.Name = "ClaudeUnsetSummary";
        row.Children.Add(summary);
        if (entry.Default is { } fallback)
        {
            var preset = ClaudeParts.Wrapped("Default: " + fallback, Ui.Hint, 11);
            preset.Name = "ClaudeUnsetDefault";
            row.Children.Add(preset);
        }
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
    }

    private static Control SettingRow(IClaudeSettingsHost host, ClaudeSettingValue entry, IReadOnlyList<string> knownKeys)
    {
        var text = Json(entry.Value);
        var editable = SettingValueDialog.ShapeOf(entry.Value) is not null;
        var valueText = ClaudeParts.Code(text, Ui.Accent);
        valueText.TextWrapping = TextWrapping.Wrap;
        valueText.TextTrimming = TextTrimming.CharacterEllipsis;
        valueText.MaxLines = 4;
        Control value;
        if (editable)
        {
            valueText.TextDecorations = TextDecorations.Underline;
            valueText.Name = "ClaudeSettingValueLink";
            var change = new Button
            {
                Name = "ClaudeSettingChange",
                Content = valueText,
                Padding = new Thickness(0),
                MinHeight = 0,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            change.Classes.Add("quiet");
            change.Classes.Add("value-link");
            ToolTip.SetTip(change, "Edit");
            change.Click += (_, _) => host.Compose(entry.Key, entry.Value, knownKeys);
            value = change;
        }
        else
        {
            ToolTip.SetTip(valueText, text);
            value = valueText;
        }
        var actions = new List<Control>();
        if (!editable)
        {
            var note = Ui.Text("EDIT AS A FILE", Ui.Hint, 10);
            note.Name = "ClaudeSettingUneditable";
            ToolTip.SetTip(note, "Only text, numbers, on/off and lists of text are editable here");
            actions.Add(note);
        }
        actions.Add(ScopedSetting.RowAction("ClaudeSettingRemove", "Remove", () => host.Review(new(new SettingEdit(entry.Key), $"Remove \"{entry.Key}\"")), danger: true));
        var reference = ClaudeSettingsReference.NoteFor(entry.Key);
        return ScopedSetting.SettingRow("Claude", entry.Key, value, new(entry.Origin.Scope.Name(), entry.Origin.Path),
            [.. entry.Shadowed.Select(shadow => new ScopedSettingShadow(shadow.Origin.Scope.Name(), shadow.Origin.Path, Json(shadow.Value)))],
            path => host.Open(path, entry.Origin.KeyPath), actions, entry.DocsUrl, "What this key does, in Claude Code's reference",
            reference?.Summary, reference?.Hint, ClaudeLaunchOverrides.For(entry.Key) is null ? null : ClaudeLaunchOverrides.Tooltip, reference?.Default);
    }

    private static string Json(JsonElement value) => JsonSerializer.Serialize(value, ClaudeUIJson.Relaxed.JsonElement);
}