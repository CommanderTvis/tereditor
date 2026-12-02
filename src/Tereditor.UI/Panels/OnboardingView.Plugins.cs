using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>
/// Step 3: every plugin the host can run, under its category in <see cref="PluginCategories.Order"/>, one switch each and one per
/// category. The language categories fold into one Languages section, closed until opened, so they do not fill the card. Switches
/// change plugins through <see cref="PluginSwitches"/>, as Settings › Plugins does, and follow the host's broadcast.
/// </summary>
internal sealed partial class OnboardingView
{
    /// <summary>The section that holds every language category.</summary>
    public const string Languages = "Languages";

    /// <summary>
    /// Plugins that do something outside tereditor as soon as they are on (a listener, a message to another app, a process that talks
    /// to a service, files in another tool's folder). Each keeps its own switch, with a note saying what turning it on does; a category
    /// switch leaves them as they are.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> ActsOnEnable = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["tailscale"] = "Turning it on starts a pairing listener on this computer's Tailscale address. Nothing is shared until you approve a device.",
        ["discord"] = "Turning it on shows your project and file names on your Discord profile, through the Discord app.",
        ["claude-code"] = "Turning it on lets it check your Claude account and usage with the claude command.",
        ["codex"] = "Turning it on adds tereditor's skills to your Codex folder.",
        ["omp"] = "Turning it on writes a tereditor profile for omp."
    };

    private readonly Dictionary<string, Switch> pluginSwitches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Switch Switch, TextBlock Count)> categorySwitches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Control> sections = new(StringComparer.Ordinal);
    private string rosterSignature = "\0";
    private bool languagesOpen;
    private TextBlock? languagesCount;
    private Button? languagesToggle;
    private StackPanel? languagesBody;

    /// <summary>Plugins the host can run here: refused and failed ones are left out.</summary>
    private IReadOnlyList<PluginRosterEntry> Offered() => [.. state.Current.Plugins.Where(entry => entry.Status is not (PluginStatus.Refused or PluginStatus.Failed))];

    internal static string CategoryOf(PluginRosterEntry entry) => entry.Category is { Length: > 0 } category ? category.Trim() : PluginCategories.Other;

    /// <summary>The language categories: every builtin category listed before Environment.</summary>
    internal static bool IsLanguage(string category) =>
        PluginCategories.Order.ToList().IndexOf(category) is var at && at >= 0 && at < PluginCategories.Order.ToList().IndexOf(PluginCategories.Environment);

    private static int Rank(string category) =>
        PluginCategories.Order.ToList().IndexOf(category) is var at and >= 0 ? at : category == PluginCategories.Other ? int.MaxValue : PluginCategories.Order.Count;

    private void RenderPlugins()
    {
        var offered = Offered();
        var signature = string.Join("\n", offered.Select(entry => entry.Id + "\t" + CategoryOf(entry) + "\t" + entry.Label + "\t" + entry.Support)) + "\n" + narrow;
        if (signature != rosterSignature)
        {
            rosterSignature = signature;
            BuildPlugins(offered);
        }
        foreach (var entry in offered)
            if (pluginSwitches.TryGetValue(entry.Id, out var toggle)) toggle.IsChecked = entry.Status != PluginStatus.Disabled;
        foreach (var (category, (toggle, count)) in categorySwitches)
        {
            var members = offered.Where(entry => CategoryOf(entry) == category).ToList();
            var on = members.Count(entry => entry.Status != PluginStatus.Disabled);
            count.Text = $"{on} of {members.Count} on";
            var switchable = members.Where(entry => !ActsOnEnable.ContainsKey(entry.Id)).ToList();
            toggle.IsChecked = switchable.Count > 0 && switchable.All(entry => entry.Status != PluginStatus.Disabled);
        }
        if (languagesCount is not null)
        {
            var languages = offered.Where(entry => IsLanguage(CategoryOf(entry))).ToList();
            languagesCount.Text = $"{languages.Count(entry => entry.Status != PluginStatus.Disabled)} of {languages.Count} on";
        }
    }

    private void BuildPlugins(IReadOnlyList<PluginRosterEntry> offered)
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var refocus = focused?.Name;
        pluginSwitches.Clear(); categorySwitches.Clear(); sections.Clear();
        var groups = this.FindControl<StackPanel>("PluginGroups")!;
        var jumps = this.FindControl<WrapPanel>("PluginJumps")!;
        groups.Children.Clear(); jumps.Children.Clear();
        languagesCount = null; languagesToggle = null; languagesBody = null;
        var categories = offered.GroupBy(CategoryOf).OrderBy(group => Rank(group.Key)).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (categories.Count == 0)
        {
            groups.Children.Add(new TextBlock { Text = "This host offers no plugins.", Classes = { "muted" } });
            return;
        }
        var languageGroups = categories.Where(group => IsLanguage(group.Key)).ToList();
        if (languageGroups.Count > 0)
        {
            var section = LanguagesSection(languageGroups);
            groups.Children.Add(section);
            sections[Languages] = section;
            jumps.Children.Add(Jump(Languages, "code"));
        }
        foreach (var group in categories.Where(group => !IsLanguage(group.Key)))
        {
            var section = Category(group.Key, [.. group], compact: false);
            groups.Children.Add(section);
            sections[group.Key] = section;
            jumps.Children.Add(Jump(group.Key, PluginCategories.IconOf(group.Key)));
        }
        MarkCurrentCategory();
        if (refocus is not null && this.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == refocus && control.Focusable) is { } again)
            Dispatcher.UIThread.Post(() => again.Focus(Avalonia.Input.NavigationMethod.Tab), DispatcherPriority.Input);
    }

    /// <summary>The jump button whose section is at the top of the list now; its name is the category.</summary>
    internal string? CurrentCategory { get; private set; }

    /// <summary>Marks the jump button of the category in view: the last section whose top has reached the top of the list.</summary>
    private void MarkCurrentCategory()
    {
        if (step != 2) return;
        var body = this.FindControl<ScrollViewer>("OnboardingBody")!;
        var jumps = this.FindControl<WrapPanel>("PluginJumps")!.Children.OfType<Button>().ToList();
        string? current = null;
        foreach (var button in jumps)
        {
            var category = button.Name!["PluginJump_".Length..];
            if (!sections.TryGetValue(category, out var section) || !section.IsEffectivelyVisible) continue;
            if (current is null || section.TranslatePoint(default, body) is { Y: <= 24 }) current = category;
            else break;
        }
        CurrentCategory = current;
        foreach (var button in jumps)
        {
            var here = button.Name == "PluginJump_" + current;
            button.Background = here ? Ui.ChipFill : null;
            button.FontWeight = here ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private Button Jump(string category, string icon)
    {
        var button = Ui.Button(category, () => JumpTo(category), icon.Length > 0 ? icon : null);
        button.Name = "PluginJump_" + category;
        button.Margin = new Thickness(0, 0, 8, 8);
        AutomationProperties.SetName(button, "Go to " + category);
        return button;
    }

    /// <summary>Scrolls the card's body so the category's heading sits at the top (opening Languages first when it is a language).</summary>
    internal void JumpTo(string category)
    {
        if (IsLanguage(category) && !languagesOpen) SetLanguagesOpen(true);
        if (!sections.TryGetValue(category, out var section)) return;
        var body = this.FindControl<ScrollViewer>("OnboardingBody")!;
        UpdateLayout();
        if (section.TranslatePoint(default, body) is not { } top) return;
        body.Offset = body.Offset.WithY(Math.Clamp(body.Offset.Y + top.Y - 8, 0, Math.Max(0, body.Extent.Height - body.Viewport.Height)));
    }

    private Control LanguagesSection(IReadOnlyList<IGrouping<string, PluginRosterEntry>> languageGroups)
    {
        var section = new StackPanel { Name = "PluginSection_" + Languages, Spacing = 8 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Ui.Icon("code", Ui.Muted, 16));
        title.Children.Add(new TextBlock { Text = Languages, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        languagesCount = new TextBlock { Classes = { "hint" }, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(languagesCount);
        Ui.Place(header, title);
        languagesToggle = Ui.Button("", () => SetLanguagesOpen(!languagesOpen));
        languagesToggle.Name = "PluginLanguagesToggle";
        Ui.Place(header, languagesToggle, 0, 2);
        section.Children.Add(header);
        section.Children.Add(new TextBlock
        {
            Text = "Each language has a language server and the tools that set up its projects. Language servers start only when you open a file, and any download asks first.",
            Classes = { "hint" },
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        languagesBody = new StackPanel { Name = "PluginLanguages", Spacing = 12, Margin = new Thickness(12, 4, 0, 0) };
        foreach (var group in languageGroups)
        {
            var category = Category(group.Key, [.. group], compact: true);
            sections[group.Key] = category;
            languagesBody.Children.Add(category);
        }
        section.Children.Add(languagesBody);
        SetLanguagesOpen(languagesOpen);
        return Section(section);
    }

    private void SetLanguagesOpen(bool open)
    {
        languagesOpen = open;
        if (languagesBody is not null) languagesBody.IsVisible = open;
        if (languagesToggle is not null)
        {
            var count = languagesBody?.Children.Count ?? 0;
            var label = open ? "Hide languages" : $"Show {count} languages";
            languagesToggle.Content = Ui.Text(label);
            AutomationProperties.SetName(languagesToggle, label);
            AutomationProperties.SetIsOffscreenBehavior(languagesToggle, IsOffscreenBehavior.Default);
        }
    }

    private static Border Section(Control content) => new()
    {
        Child = content,
        Padding = new Thickness(16, 12),
        CornerRadius = new(10),
        BorderThickness = new(1),
        BorderBrush = Ui.BorderBrush,
        Background = Ui.Surface
    };

    /// <summary>One category: its heading with a count and a switch for the whole category, then one row per plugin.</summary>
    private Control Category(string category, IReadOnlyList<PluginRosterEntry> members, bool compact)
    {
        var panel = new StackPanel { Name = "PluginCategory_" + category, Spacing = compact ? 4 : 8 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (PluginCategories.IconOf(category) is { Length: > 0 } icon) title.Children.Add(Ui.Icon(icon, Ui.Muted, 16));
        title.Children.Add(new TextBlock { Text = category, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { Classes = { "hint" }, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(count);
        Ui.Place(header, title);
        var switchable = members.Where(entry => !ActsOnEnable.ContainsKey(entry.Id)).ToList();
        // A category of plugins that each act on their own when turned on has no category switch: each needs its own click.
        if (switchable.Count > 0 && members.Count > 1)
        {
            var all = new Switch($"All {category} plugins", false, on => _ = SwitchCategory(category, on)) { Name = "PluginCategorySwitch_" + category, VerticalAlignment = VerticalAlignment.Center };
            Ui.Place(header, all, 0, 1);
            categorySwitches[category] = (all, count);
        }
        else categorySwitches[category] = (new Switch { IsVisible = false }, count);
        panel.Children.Add(header);
        if (switchable.Count > 0 && switchable.Count < members.Count && members.Count > 1)
            panel.Children.Add(new TextBlock { Text = "The category switch skips plugins that act as soon as they are on. Turn those on one at a time.", FontSize = 12, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap });
        foreach (var entry in members.OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Id, StringComparer.Ordinal))
            panel.Children.Add(PluginRow(entry, compact));
        return compact ? panel : Section(panel);
    }

    private Control PluginRow(PluginRosterEntry entry, bool compact)
    {
        var row = new Grid { Name = "PluginRow_" + entry.Id, ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, compact ? 2 : 4) };
        var icon = PluginIcons.ResolveSettings(entry);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 8, 0);
        Ui.Place(row, icon);
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock { Text = entry.Label, VerticalAlignment = VerticalAlignment.Center });
        if (entry.Support == PluginSupportLevels.Early) title.Children.Add(EarlyBadge());
        text.Children.Add(title);
        if (!compact && entry.Description is { Length: > 0 } description)
            text.Children.Add(new TextBlock { Text = description, FontSize = 12, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        if (ActsOnEnable.TryGetValue(entry.Id, out var note))
            text.Children.Add(new TextBlock { Name = "PluginNote_" + entry.Id, Text = note, FontSize = 12, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap });
        Ui.Place(row, text, 0, 1);
        var toggle = new Switch(entry.Label + " enabled", entry.Status != PluginStatus.Disabled, on => _ = SwitchPlugin(entry.Id, on))
        {
            Name = "PluginSwitch_" + entry.Id,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(entry.Description)) ToolTip.SetTip(row, entry.Description);
        Ui.Place(row, toggle, 0, 2);
        pluginSwitches[entry.Id] = toggle;
        return row;
    }

    private async Task SwitchPlugin(string id, bool on)
    {
        if (state.Current.Plugins.FirstOrDefault(entry => entry.Id == id) is not { } entry) return;
        ShowError(on ? await PluginSwitches.EnableAsync(state, window, [entry]) : await PluginSwitches.DisableAsync(state, [entry]));
    }

    /// <summary>
    /// Turns a whole category on or off. On leaves out the plugins that act on their own when turned on (<see cref="ActsOnEnable"/>);
    /// off turns every plugin of the category off.
    /// </summary>
    internal async Task SwitchCategory(string category, bool on)
    {
        var members = Offered().Where(entry => CategoryOf(entry) == category).ToList();
        ShowError(on ? await PluginSwitches.EnableAsync(state, window, [.. members.Where(entry => !ActsOnEnable.ContainsKey(entry.Id))])
            : await PluginSwitches.DisableAsync(state, members));
    }
}