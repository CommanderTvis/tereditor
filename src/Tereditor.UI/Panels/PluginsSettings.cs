using System.Collections.ObjectModel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI.Panels;

/// <summary>
/// Settings › Plugins: one card per roster entry, grouped under a heading per category, with its switch, Retry on a failed
/// card, Rescan, and the extra plugin roots. The card list is virtualized; cards are keyed by plugin id and updated in place when the roster changes;
/// nothing changes locally until the host's snapshot arrives.
/// </summary>
public sealed class PluginsSettings : StackPanel
{
    private readonly SharedState state;
    private readonly IPluginService? service;
    private readonly Window owner;
    private readonly ObservableCollection<PluginCardModel> cards = [];
    private readonly Dictionary<string, PluginCardModel> models = new(StringComparer.Ordinal);
    private readonly PluginCardList rows;
    private readonly Control none = new Border { Child = Ui.Text("No plugins are installed.", Ui.Hint, 12), IsVisible = false };
    private readonly StackPanel paths = new() { Name = "PluginPaths", Spacing = 4 };
    private readonly TextBlock error = new() { Name = "PluginsError", IsVisible = false, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Danger, FontSize = 12 };
    private readonly WrapPanel outline = new() { Name = "PluginOutline", Orientation = Orientation.Horizontal, IsVisible = false };
    private string pathsSignature = "\0";
    private readonly Switch developerMode;
    private readonly Func<string?>? findSdk;
    private readonly StackPanel sdk = new() { Name = "PluginSdk", Spacing = 8, IsVisible = false };
    private bool sdkAsked;

    /// <param name="findSdk">Answers the plugin SDK file of this computer's tereditor, off the UI thread; null where plugins cannot be built.</param>
    public PluginsSettings(SharedState state, IPluginService? service, Window owner, Func<string?>? findSdk = null)
    {
        this.findSdk = findSdk;
        this.state = state; this.service = service; this.owner = owner;
        Name = "PluginsSettings";
        Spacing = 16;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var intro = new StackPanel { Spacing = 4 };
        intro.Children.Add(new TextBlock { Text = "Plugins", Classes = { "settings-heading" } });
        intro.Children.Add(new TextBlock
        {
            Text = state.Current.Plugins.Count == 0 && service is null ? "This host has no plugin runtime." :
                "Turn plugins on or off, add directories for external ones, and retry a failed load. Plugins run on the host this window is connected to.",
            Classes = { "settings-description" }
        });
        Ui.Place(header, intro);
        // Reload reads the plugin folders again and restarts each running external plugin whose files changed.
        var rescan = Ui.Button("Reload", () => _ = Run("Couldn't reload the plugin folders", async () => { if (service is not null) await service.RescanAsync(); }), "refresh");
        rescan.Name = "PluginsRescan";
        rescan.VerticalAlignment = VerticalAlignment.Top;
        rescan.IsEnabled = service is not null;
        Ui.Place(header, rescan, 0, 1);
        Children.Add(header);
        developerMode = new Switch("Developer Mode", state.Current.Settings.DeveloperMode,
            on => _ = Run("Couldn't change Developer Mode", () => state.ChangeAsync(HostStateChange.Setting("developer-mode", on ? "true" : "false"))))
        { Name = "PluginsDeveloperMode", IsEnabled = service is not null && state.Supports(HostProtocol.DeveloperMode) };
        Children.Add(DeveloperModeEditor());
        Children.Add(sdk);
        RefreshSdk();
        Children.Add(outline);
        // A long roster (one plugin per language server) realizes only the cards near the viewport and recycles them.
        rows = new PluginCardList(() => new PluginCard(
            entry => _ = Run($"Couldn't retry {entry.Label}", async () => { if (this.service is not null) await this.service.RetryAsync(entry.Id); }),
            entry => _ = Toggle(entry),
            entry => _ = Review(entry),
            async entry => this.service is null ? [] : await this.service.LogAsync(entry.Id)))
        {
            Name = "PluginRows",
            ItemsSource = cards,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
        };
        Children.Add(rows);
        Children.Add(none);
        Children.Add(PathsEditor());
        Children.Add(error);
        Refresh();
        state.Changed += Changed;
        // A single-colour language logo is tinted when it is built, so the chips are rebuilt for a new theme.
        Ui.ThemeChanged += RefreshOutline;
        DetachedFromVisualTree += (_, _) => { state.Changed -= Changed; Ui.ThemeChanged -= RefreshOutline; };
    }

    private void Changed(HostState previous, HostState next)
    {
        // Terminal activity and other unrelated broadcasts leave the roster and the roots as they were.
        developerMode.IsChecked = next.Settings.DeveloperMode;
        // A remote host's handshake can arrive after the page was built.
        developerMode.IsEnabled = service is not null && state.Supports(HostProtocol.DeveloperMode);
        RefreshSdk();
        if (previous.Plugins.SequenceEqual(next.Plugins) && previous.PluginPaths.SequenceEqual(next.PluginPaths)
            && previous.ConnectedThroughTailscale == next.ConnectedThroughTailscale
            && previous.Plugins.Select(entry => SwitchedOn(previous, entry)).SequenceEqual(next.Plugins.Select(entry => SwitchedOn(next, entry)))) return;
        Refresh();
    }

    /// <summary>
    /// Updates cards in place: each plugin keeps one model for the page's life and the list moves, adds or removes only
    /// what changed, so a realized card keeps its control, focus, pointer and the scroll position. Cards sit under one
    /// heading per manifest category: <see cref="PluginCategories.Order"/> first, other names alphabetically, "Other" last,
    /// and plugins by label inside each.
    /// </summary>
    public void Refresh()
    {
        var roster = state.Current.Plugins;
        var desired = new List<PluginCardModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        // The host refuses these too; the card only says so up front.
        var pinned = state.Current.ConnectedThroughTailscale ? TailscaleDependence.Protected(roster) : new HashSet<string>();
        foreach (var group in roster.GroupBy(Section).OrderBy(group => CategoryRank(group.Key)).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            var first = true;
            foreach (var entry in group.OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Id, StringComparer.Ordinal))
            {
                ids.Add(entry.Id);
                var heading = first ? group.Key : null;
                first = false;
                var dependents = entry.Status != PluginStatus.Disabled ? PluginRegistry.ActiveDependents(entry.Id, roster).Select(id => Label(id, roster)).ToArray() : [];
                var locked = entry.Status != PluginStatus.Disabled && pinned.Contains(entry.Id) ? TailscaleDependence.Refusal : null;
                var switchedOn = SwitchedOn(state.Current, entry);
                var signature = PluginJson.Serialize(entry) + "\n" + string.Join(",", dependents) + "\n" + heading + "\n" + locked + "\n" + switchedOn;
                if (models.TryGetValue(entry.Id, out var model)) model.Update(entry, dependents, signature, heading, locked, switchedOn);
                else models[entry.Id] = model = new PluginCardModel(entry, dependents, signature, heading, locked, switchedOn);
                desired.Add(model);
            }
        }
        foreach (var id in models.Keys.Where(id => !ids.Contains(id)).ToArray()) models.Remove(id);
        for (var index = cards.Count - 1; index >= 0; index--)
            if (!ids.Contains(cards[index].Entry.Id)) cards.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < cards.Count && ReferenceEquals(cards[index], desired[index])) continue;
            var at = cards.IndexOf(desired[index]);
            if (at < 0) cards.Insert(index, desired[index]);
            else cards.Move(at, index);
        }
        none.IsVisible = roster.Count == 0;
        RefreshOutline();
        RefreshPaths();
    }

    /// <summary>Whether <paramref name="entry"/> is refused while its stored <c>enabled</c> flag is on.</summary>
    private static bool SwitchedOn(HostState current, PluginRosterEntry entry) =>
        entry.Status == PluginStatus.Refused && current.PluginSettings.TryGetValue(entry.Id, out var space) &&
        space.ValueKind == System.Text.Json.JsonValueKind.Object && space.TryGetProperty("enabled", out var flag) &&
        flag.ValueKind == System.Text.Json.JsonValueKind.True;

    /// <summary>Plugins that cannot run here (refused or failed) gather under their own heading below every working category.</summary>
    internal const string Unavailable = "Unavailable";

    private static string Section(PluginRosterEntry entry) => entry.Status is PluginStatus.Refused or PluginStatus.Failed ? Unavailable : Category(entry);

    // One link per category heading; it scrolls the list to that heading's first card.
    private void RefreshOutline()
    {
        outline.Children.Clear();
        foreach (var model in cards.Where(model => model.Heading is not null))
        {
            var heading = model.Heading!;
            var icon = heading == Unavailable ? "alertWarning" : PluginCategories.IconOf(heading);
            var link = Ui.Button(heading, () => ScrollToCategory(heading), icon.Length > 0 ? icon : null);
            link.Name = "PluginOutline_" + heading;
            link.Margin = new Thickness(0, 0, 8, 8);
            outline.Children.Add(link);
        }
        outline.IsVisible = outline.Children.Count > 1;
    }

    /// <summary>Brings the category's first card to the top of the enclosing scroll viewer, or as far as the content allows; BringIntoView alone would leave it at the bottom edge.</summary>
    internal void ScrollToCategory(string heading)
    {
        var index = cards.ToList().FindIndex(model => model.Heading == heading);
        if (index < 0) return;
        // A heading far down the list realizes over several passes, as Card does: each pass moves the estimated extent closer.
        PluginCard? card = null;
        for (var pass = 0; pass < 40 && card is null; pass++)
        {
            rows.ScrollIntoView(index);
            (TopLevel.GetTopLevel(this) as Layoutable ?? this).UpdateLayout();
            card = rows.GetRealizedContainers().OfType<PluginCard>().FirstOrDefault(candidate => candidate.Model?.Heading == heading);
        }
        if (card is null) return;
        if (this.FindAncestorOfType<ScrollViewer>() is not { } scroller || card.TranslatePoint(default, scroller) is not { } top)
        {
            card.BringIntoView();
            return;
        }
        var margin = 8;
        scroller.Offset = scroller.Offset.WithY(Math.Clamp(scroller.Offset.Y + top.Y - margin, 0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height)));
    }

    private static string Category(PluginRosterEntry entry) => entry.Category is { Length: > 0 } category ? category.Trim() : PluginCategories.Other;

    private static int CategoryRank(string category)
    {
        var index = PluginCategories.Order.ToList().IndexOf(category);
        return index >= 0 ? index : category == Unavailable ? int.MaxValue : category == PluginCategories.Other ? int.MaxValue - 1 : PluginCategories.Order.Count;
    }

    /// <summary>The list as shown, top to bottom: <c>PluginCategory_&lt;name&gt;</c> for a heading and <c>PluginRow_&lt;id&gt;</c> for a card.</summary>
    internal IReadOnlyList<string> Listing() => [.. cards.SelectMany(model => model.Heading is { } heading ? new[] { "PluginCategory_" + heading, "PluginRow_" + model.Entry.Id } : ["PluginRow_" + model.Entry.Id])];

    /// <summary>The card showing <paramref name="id"/>, scrolled into view so the virtualized list realizes it; null when the roster has no such plugin.</summary>
    public Border? Card(string id)
    {
        var index = cards.ToList().FindIndex(model => model.Entry.Id == id);
        if (index < 0) return null;
        // A virtualized list realizes a far target over several layout passes, each moving its estimated extent closer (about 20 for the builtin roster).
        PluginCard? card = null;
        for (var pass = 0; pass < 40 && card is null; pass++)
        {
            rows.ScrollIntoView(index);
            (TopLevel.GetTopLevel(this) as Layoutable ?? this).UpdateLayout();
            card = rows.GetRealizedContainers().OfType<PluginCard>().FirstOrDefault(candidate => candidate.Model?.Entry.Id == id);
        }
        return card;
    }

    private static string Label(string id, IReadOnlyList<PluginRosterEntry> roster) => roster.FirstOrDefault(entry => entry.Id == id)?.Label ?? id;

    /// <summary>
    /// Disabling is immediate (the host cascades dependents off); enabling is refused with a notice when a dependency in the
    /// chain is missing, refused or failed, and otherwise asks first when disabled dependencies must come along (<see cref="PluginSwitches"/>).
    /// </summary>
    public async Task Toggle(PluginRosterEntry entry)
    {
        var problem = entry.Status != PluginStatus.Disabled ? await PluginSwitches.DisableAsync(state, [entry]) : await PluginSwitches.EnableAsync(state, owner, [entry]);
        error.Text = problem;
        error.IsVisible = problem is not null;
    }

    /// <summary>Asks the user about the permissions a plugin added since they turned it on.</summary>
    internal async Task Review(PluginRosterEntry entry)
    {
        var problem = await PluginSwitches.ReviewAsync(state, owner, entry);
        error.Text = problem;
        error.IsVisible = problem is not null;
    }

    // The switch and what it means: external plugins run in a sandbox, on a host that has one.
    private Control DeveloperModeEditor()
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 4 };
        text.Children.Add(new TextBlock { Text = "Developer Mode", Classes = { "settings-label" } });
        text.Children.Add(new TextBlock
        {
            Name = "PluginsDeveloperModeHint",
            Text = !state.Supports(HostProtocol.DeveloperMode)
                ? "This host is too old to run external plugins."
                : "Run plugins from folders on this host, such as plugins you are writing. Each runs in its own process, which you can restart. " +
                  (state.Supports(HostProtocol.PluginPermissions)
                      ? "A plugin can use only its own folder. If it needs more, tereditor asks you when you turn it on."
                      : "This host is older and does not limit them: they can read your files and run programs. Only add folders with code you trust."),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        Ui.Place(line, text);
        developerMode.VerticalAlignment = VerticalAlignment.Center;
        Ui.Place(line, developerMode, 0, 1);
        return line;
    }

    // Where a plugin's project finds the plugin SDK, shown while Developer Mode is on. It is looked for once per page.
    private void RefreshSdk()
    {
        sdk.IsVisible = state.Current.Settings.DeveloperMode && sdk.Children.Count > 0;
        if (sdkAsked || findSdk is null || !state.Current.Settings.DeveloperMode) return;
        sdkAsked = true;
        _ = Run("Couldn't prepare the plugin SDK", async () =>
        {
            if (await Task.Run(findSdk) is not { } path) return;
            sdk.Children.Add(new TextBlock { Text = "Plugin SDK", Classes = { "settings-label" } });
            sdk.Children.Add(new TextBlock
            {
                Text = "To write a plugin, import this file in its project. It is on this computer. Building a plugin needs the .NET SDK. Running one does not.",
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var label = Ui.Text(path, Ui.TextBrush, 12);
            label.Name = "PluginSdkPath";
            label.FontFamily = Ui.CodeFont;
            Ui.Place(line, label);
            var copy = Ui.IconButton("copy", "Copy", () => _ = Run("Couldn't copy the path", async () =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(path);
            }));
            copy.Name = "PluginSdkCopy";
            Ui.Place(line, copy, 0, 1);
            sdk.Children.Add(PathRow("PluginSdkRow", line));
            sdk.IsVisible = state.Current.Settings.DeveloperMode;
        });
    }

    private static Border PathRow(string name, Control line) =>
        new() { Name = name, Child = line, Padding = new Thickness(8, 0), BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };

    private Control PathsEditor()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "Plugin folders", Classes = { "settings-label" } });
        panel.Children.Add(new TextBlock
        {
            Text = "Each folder holds plugins, one per subfolder with a tereditor-plugin.json, or is one plugin itself. Reload picks up changes.",
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(paths);
        var draft = new TextBox { Name = "PluginPathInput", PlaceholderText = "/absolute/path/to/plugins", Width = 360, FontFamily = Ui.CodeFont };
        var add = Ui.Button("Add", () => { }, "add");
        add.Name = "PluginPathAdd";
        void Add()
        {
            var path = draft.Text?.Trim() ?? "";
            if (path.Length == 0 || state.Current.PluginPaths.Contains(path)) return;
            _ = SavePaths([.. state.Current.PluginPaths, path]);
            draft.Text = "";
        }
        add.Click += (_, _) => Add();
        draft.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { Add(); e.Handled = true; } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(draft); row.Children.Add(add);
        panel.Children.Add(row);
        return panel;
    }

    private void RefreshPaths()
    {
        var current = state.Current.PluginPaths;
        var signature = string.Join("\n", current);
        if (signature == pathsSignature) return;
        pathsSignature = signature;
        paths.Children.Clear();
        foreach (var path in current)
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var label = Ui.Text(path, Ui.TextBrush, 12);
            label.FontFamily = Ui.CodeFont;
            Ui.Place(line, label);
            var remove = Ui.IconButton("trash", "Remove " + path, () => _ = SavePaths([.. state.Current.PluginPaths.Where(candidate => candidate != path)]));
            remove.Name = "PluginPathRemove";
            Ui.Place(line, remove, 0, 1);
            paths.Children.Add(PathRow("PluginPath", line));
        }
    }

    private Task SavePaths(IReadOnlyList<string> next) => Run("Couldn't update the plugin paths", () => state.ChangeAsync(HostStateChange.PluginPaths(next)));

    private async Task Run(string failure, Func<Task> action)
    {
        try { await action(); error.IsVisible = false; }
        catch (Exception problem) when (problem is not OperationCanceledException)
        {
            error.Text = failure + ": " + problem.Message;
            error.IsVisible = true;
        }
    }
}

/// <summary>The cards are the list's own containers, so the virtualizing panel recycles a whole card rather than rebuilding its template.</summary>
internal sealed class PluginCardList(Func<PluginCard> create) : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) => NeedsContainer<PluginCard>(item, out recycleKey);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => create();
}