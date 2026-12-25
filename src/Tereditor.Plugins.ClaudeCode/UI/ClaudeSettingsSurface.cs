using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>What the settings surface asks of the pane: its filter state, opening a file at a key, composing a value, reviewing an edit and copying text.</summary>
internal interface IClaudeSettingsHost
{
    string Query { get; set; }
    bool ShowDocumented { get; set; }
    void Open(string path, IReadOnlyList<string>? keyPath);
    void Compose(string key, JsonElement? value, IReadOnlyList<string> knownKeys);
    void Review(PendingEdit pending);
    void Copy(string text);
}

/// <summary>
/// The Settings tab, read as words: each set key alone under its plain title, families of keys (per-model settings,
/// environment variables, permissions, hooks, plugins and the rest, see <see cref="ClaudeSettingWords"/>) as one block
/// with the explanation and file once and a compact line per key; then the documented keys no file sets.
/// </summary>
internal static class ClaudeSettingsSurface
{
    private const string DocsTitle = "What this setting does, in Claude Code's reference";

    private sealed record Block(string? Title, string Key, string? Group, IReadOnlyList<(ClaudeSettingValue Entry, ClaudeSettingPlace Place)> Lines);

    public static Control Create(IClaudeSettingsHost host, ClaudeConfigSnapshot current)
    {
        var view = new DockPanel();
        var rows = new StackPanel();
        var placed = current.Settings.Select(entry => (Entry: entry, Place: ClaudeSettingWords.Place(entry))).ToArray();
        var blocks = placed.Where(item => item.Place.Group is null).Select(item => new Block(item.Place.Title, item.Entry.Key, null, [item]))
            .Concat(placed.Where(item => item.Place.Group is not null).GroupBy(item => item.Place.Group!, StringComparer.Ordinal)
                .Select(group => new Block(ClaudeSettingWords.GroupTitle(group.Key), group.Key, group.Key, [.. group])))
            .OrderBy(block => block.Title ?? block.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        void Fill()
        {
            rows.Children.Clear();
            var query = host.Query;
            var shown = 0;
            foreach (var block in blocks)
            {
                // A family's own name finds all of it; otherwise each line answers for itself, by its words or its exact key.
                var whole = block.Group is not null && SettingWords.Matches(query, block.Title, block.Group);
                var lines = block.Lines.Where(line => whole || SettingWords.Matches(query, line.Entry.Key, line.Place.Title, line.Place.Detail,
                    SettingWords.Plain(line.Entry.Value, ClaudeSettingWords.Words(line.Entry)), line.Entry.Value.ToString())).ToArray();
                if (lines.Length == 0) continue;
                shown += lines.Length;
                rows.Children.Add(block.Group is null ? Row(host, lines[0].Entry, lines[0].Place, current.KnownSettingKeys) : Group(host, block.Group, lines, current.KnownSettingKeys));
            }
            // After the set keys, the documented ones no file sets: listed while filtering, or on request.
            var unset = ClaudeSettingsReference.Unset(current.Settings.Select(entry => entry.Key), "")
                .Where(entry => SettingWords.Matches(query, entry.Key, UnsetTitle(entry.Key), entry.Summary)).ToArray();
            if (shown == 0 && unset.Length == 0) { var none = Ui.Note("No settings match.", Ui.Muted, 13); none.Margin = new Thickness(8); rows.Children.Add(none); }
            if (unset.Length == 0) return;
            if (query.Length == 0 && !host.ShowDocumented)
            {
                var more = Ui.Button($"Show {unset.Length} documented settings that are not set", () => { host.ShowDocumented = true; Fill(); });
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
        RefreshSlot.ClaimToolbar(toolbar);
        DockPanel.SetDock(toolbar, Dock.Top);
        view.Children.Add(toolbar);
        view.Children.Add(rows);
        Fill();
        return view;
    }

    /// <summary>A documented key's title in the unset list: its own title, under its family's for a key of a family ("Permissions › Deny").</summary>
    internal static string? UnsetTitle(string key)
    {
        var place = ClaudeSettingWords.Place(new(key, default, new(ClaudeConfigScope.User) { KeyPath = key.Split('.') }, []));
        if (place.Title is null) return null;
        return place.Group is { } group && ClaudeSettingWords.GroupTitle(group) is { } family ? family + " › " + place.Title : place.Title;
    }

    private static Control Row(IClaudeSettingsHost host, ClaudeSettingValue entry, ClaudeSettingPlace place, IReadOnlyList<string> knownKeys)
    {
        var reference = ClaudeSettingsReference.NoteFor(entry.Key);
        return ScopedSetting.SettingRow("Claude", Entry(host, entry, place, knownKeys) with
        {
            DocsUrl = entry.DocsUrl,
            DocsTitle = DocsTitle,
            Description = reference?.Summary,
            Fallback = reference?.Default
        }, host.Copy);
    }

    private static Control Group(IClaudeSettingsHost host, string group, IReadOnlyList<(ClaudeSettingValue Entry, ClaudeSettingPlace Place)> lines, IReadOnlyList<string> knownKeys)
    {
        var docs = ClaudeSettingWords.GroupDocs(group, lines.Select(line => line.Entry));
        var info = new SettingGroupInfo(group, ClaudeSettingWords.GroupTitle(group))
        {
            Description = ClaudeSettingWords.GroupDescription(group),
            DocsUrl = docs,
            DocsTitle = DocsTitle,
            // The header's file opens at the family's own key when the family is one object in it, else at its first key there.
            OnOpen = path =>
            {
                var first = lines.FirstOrDefault(line => line.Entry.Origin.Path == path).Entry ?? lines[0].Entry;
                host.Open(path, ClaudeSettingWords.PathOf(first) is { Count: > 1 } keyPath && keyPath[0] == group ? [group] : first.Origin.KeyPath);
            }
        };
        return ScopedSetting.SettingGroup("Claude", info, [.. lines.Select(line => Entry(host, line.Entry, line.Place, knownKeys) with
        {
            // A line links to the reference only where its entry is not the family's own.
            DocsUrl = line.Entry.DocsUrl == docs ? null : line.Entry.DocsUrl,
            DocsTitle = DocsTitle,
            Description = ClaudeSettingsReference.NoteFor(line.Entry.Key)?.Summary
        })], host.Copy);
    }

    /// <summary>The parts a row and a line share: title, value in words, actions, overridden values, exact key and value.</summary>
    private static SettingEntry Entry(IClaudeSettingsHost host, ClaudeSettingValue entry, ClaudeSettingPlace place, IReadOnlyList<string> knownKeys)
    {
        var words = ClaudeSettingWords.Words(entry);
        var shape = SettingValueDialog.ShapeOf(entry.Value);
        var actions = new List<Control>();
        Control value;
        if (shape is not null && shape != ValueShape.List) value = ValueLink(entry, words, () => host.Compose(entry.Key, entry.Value, knownKeys));
        else
        {
            value = ClaudeSettingWords.HookPairs(entry.Value) is { } hooks && ClaudeSettingWords.PathOf(entry)[0] == "hooks"
                ? ScopedSetting.Pairs(hooks, code: true) : ScopedSetting.ValueView(entry.Value, words, ClaudeSettingWords.IsCode(entry));
            value.Name = "ClaudeSettingValue";
            if (shape == ValueShape.List)
                actions.Add(ScopedSetting.RowAction("ClaudeSettingEditList", "Edit", () => host.Compose(entry.Key, entry.Value, knownKeys)));
            else if (entry.Origin.Path is { } file)
            {
                var open = ScopedSetting.RowAction("ClaudeSettingOpenAt", "Edit in file", () => host.Open(file, entry.Origin.KeyPath));
                Avalonia.Controls.ToolTip.SetTip(open, "Open the file at this setting; this kind of value is edited there");
                actions.Add(open);
            }
        }
        actions.Add(ScopedSetting.RowAction("ClaudeSettingRemove", "Remove", () => host.Review(new(new SettingEdit(entry.Key), $"Remove \"{entry.Key}\"")), danger: true));
        return new SettingEntry(entry.Key, value, new(entry.Origin.Scope.Name(), entry.Origin.Path))
        {
            Title = place.Title,
            Detail = place.Detail,
            CodeTitle = place.CodeTitle,
            ValueBelow = entry.Value.ValueKind switch
            {
                JsonValueKind.Array => entry.Value.GetArrayLength() > 1 || entry.Value.EnumerateArray().Any(item => item.ValueKind is JsonValueKind.Object or JsonValueKind.Array),
                JsonValueKind.Object => entry.Value.EnumerateObject().Any(),
                _ => false
            },
            Shadowed = [.. entry.Shadowed.Select(shadow => new ScopedSettingShadow(shadow.Origin.Scope.Name(), shadow.Origin.Path, SettingWords.Plain(shadow.Value, words)))],
            Actions = actions,
            OverrideTip = ClaudeLaunchOverrides.For(entry.Key) is null ? null : ClaudeLaunchOverrides.Tooltip,
            RawValue = Json(entry.Value),
            Words = SettingWords.Plain(entry.Value, words),
            OnOpen = path => host.Open(path, entry.Origin.KeyPath)
        };
    }

    /// <summary>A value that opens the editor: its words, underlined in the link color with a hand cursor; the exact value is the tip.</summary>
    private static Control ValueLink(ClaudeSettingValue entry, Func<string, string>? words, Action onClick)
    {
        var code = ClaudeSettingWords.IsCode(entry);
        var text = Ui.Text(SettingWords.Plain(entry.Value, words), Ui.Accent, 12);
        if (code) text.FontFamily = Ui.CodeFont;
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.MaxLines = 4;
        text.TextDecorations = TextDecorations.Underline;
        text.Name = "ClaudeSettingValueLink";
        if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString()!.Length == 0) text.FontStyle = FontStyle.Italic;
        var change = new Button
        {
            Name = "ClaudeSettingChange",
            Content = text,
            Padding = new Thickness(0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        change.Classes.Add("quiet");
        change.Classes.Add("value-link");
        Avalonia.Controls.ToolTip.SetTip(change, "Change · " + Json(entry.Value));
        Avalonia.Automation.AutomationProperties.SetName(change, "Change " + SettingWords.Plain(entry.Value, words));
        change.Click += (_, _) => onClick();
        return change;
    }

    /// <summary>
    /// A documented key no file sets: its plain title (linked to its reference entry, the exact key under it), type,
    /// one-line summary and default, and Set, which composes a value with the editor its type implies and reviews it
    /// like any other change. Keys only managed settings or <c>~/.claude.json</c> read say so instead of offering Set.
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
            Avalonia.Controls.ToolTip.SetTip(note, entry.Scope == "Global config" ? "Claude Code reads this key from ~/.claude.json, not from a settings file"
                : scopes.Count == 0 ? "Only managed settings, which your organization deploys, read this key"
                : "Only text, numbers, on/off and lists of text are editable here");
            note.VerticalAlignment = VerticalAlignment.Center;
            action = note;
        }
        DockPanel.SetDock(action, Dock.Right);
        head.Children.Add(action);
        var docs = $"{ClaudeSettingsReference.DocsUrl}#{entry.Anchor}";
        var written = UnsetTitle(entry.Key);
        var title = Ui.Text(written ?? entry.Key, Ui.TextBrush, 13);
        if (written is null) { title.FontFamily = Ui.CodeFont; title.FontSize = 12; }
        title.TextWrapping = TextWrapping.Wrap;
        title.TextTrimming = TextTrimming.None;
        var link = new Button
        {
            Name = "ClaudeSettingDocs",
            Tag = docs,
            Content = title,
            Padding = new Thickness(0),
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        link.Classes.Add("quiet");
        link.Classes.Add("doc-link");
        title.ClearValue(TextBlock.ForegroundProperty);
        Avalonia.Controls.ToolTip.SetTip(link, entry.Key + "\n" + DocsTitle);
        link.Click += (_, _) => TopLevel.GetTopLevel(link)?.Launcher.LaunchUriAsync(new Uri(docs));
        head.Children.Add(link);
        row.Children.Add(head);
        // A heading that is the key already says it; a written title keeps the key under it.
        if (written is not null)
        {
            var key = ClaudeParts.Code(entry.Key, Ui.Hint, 11);
            key.Name = "ClaudeUnsetKey";
            key.TextWrapping = TextWrapping.Wrap;
            row.Children.Add(key);
        }
        var summary = ClaudeParts.Wrapped(entry.Summary, Ui.Muted);
        summary.Name = "ClaudeUnsetSummary";
        row.Children.Add(summary);
        var type = ClaudeParts.Wrapped(entry.Values is { } values && entry.Type.EndsWith("one of", StringComparison.Ordinal)
            ? $"{entry.Type} {string.Join(", ", values.Select(SettingWords.Choice))}" : entry.Type, Ui.Hint, 11);
        type.Name = "ClaudeUnsetType";
        row.Children.Add(type);
        if (entry.Default is { } fallback)
        {
            var preset = ClaudeParts.Wrapped("Default: " + fallback, Ui.Hint, 11);
            preset.Name = "ClaudeUnsetDefault";
            row.Children.Add(preset);
        }
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
    }

    private static string Json(JsonElement value) => JsonSerializer.Serialize(value, ClaudeUIJson.Relaxed.JsonElement);
}