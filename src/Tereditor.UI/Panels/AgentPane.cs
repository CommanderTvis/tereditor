using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>
/// What the Agent pane remembers per workspace: which agent's chip is shown, the tab, and whether the user chose the chip by hand. A focus
/// change to a tab an agent owns takes the chip back (clearing the hand choice); any other focus keeps everything.
/// </summary>
internal sealed class AgentPaneState
{
    public string? Chip { get; private set; }
    public AgentPaneTab Tab { get; set; } = AgentPaneTab.Context;
    public bool Manual { get; private set; }

    /// <summary>The focused tab last seen, so a repeated report of the same tab changes nothing.</summary>
    public string? LastKey { get; set; }

    // A newly focused tab whose owner was not known yet (a restored chat before its plugin learns the agent); a chip click forgets it.
    private string? unresolved;

    public void Follow(string chip) { Chip = chip; Manual = false; unresolved = null; }
    public void Choose(string chip) { Chip = chip; Manual = true; unresolved = null; }

    /// <summary>The chip to show: the chosen one while it is still offered, else the first. The choice is kept, so it shows again once offered.</summary>
    public string? Shown(IReadOnlyList<string> chips) => Chip is not null && chips.Contains(Chip) ? Chip : chips.FirstOrDefault();

    /// <summary>
    /// Reads the focus: <paramref name="key"/> names the focused tab, <paramref name="owner"/> the chip that holds it (or null, also while
    /// the agent of the tab is not known yet). Returns whether the chip moved. A tab that gains its owner while it stays focused takes the
    /// chip as if it had just been focused, unless the user clicked a chip since.
    /// </summary>
    public bool Observe(string? key, string? owner)
    {
        if (key is null) return false;
        var changed = key != LastKey || key == unresolved;
        LastKey = key;
        if (owner is null)
        {
            if (key != unresolved && changed) unresolved = key;
            return false;
        }
        if (!changed && Manual) return false;
        var moved = Chip != owner;
        Follow(owner);
        return moved;
    }
}

/// <summary>
/// One chip of the Agent pane: a registration that is one agent, or one of the agents of a registration with
/// <see cref="AgentPaneRegistration.Agents"/>.
/// </summary>
/// <param name="Key">The chip's key: plugin id, registration id and, for one of several agents, the agent id.</param>
/// <param name="Name">The chip control's name: <c>AgentChip_</c> and the registration id, then <c>_</c> and the agent id for one of several.</param>
internal sealed record AgentOffer(string Key, string Name, PluginRow<AgentPaneRegistration> Row, string? AgentId, string Label, string? IconSvg);

/// <summary>
/// The Agent side pane: one chip per usable agent, every agent on a par (a plugin with several agents shows one chip for each), and the
/// four tabs Context, Settings, Capabilities and Account. Agents supply the content; this control only composes it and follows the
/// focused document.
/// </summary>
internal sealed class AgentPane : DockPanel
{
    private readonly PluginRegistry registry;
    private readonly Func<string> workspace;
    private readonly Func<(string Key, TabRef Tab)?> focused;
    private readonly Func<string, Func<Control>, Control> mount;
    private readonly Action<string> openSettings;
    private readonly Dictionary<string, AgentPaneState> states = [];
    private readonly Dictionary<string, (Control Content, Control Host, string Workspace)> contents = [];
    // The tab last handed to each chip's content, so a repeated report is not sent again.
    private readonly Dictionary<string, TabRef> subjects = [];
    private TabRef? focusTab;
    private readonly WrapPanel chips = new() { Name = "AgentChips", Margin = new Thickness(8, 4, 8, 0) };
    private readonly StackPanel tabs = new() { Name = "AgentTabs", Orientation = Orientation.Horizontal, Spacing = 0, Margin = new Thickness(8, 0) };
    private readonly ContentControl body = new() { Name = "AgentBody", HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Border strip;
    private string chipsKey = "";
    private string? shownChip;

    private readonly Func<string> defaultAgent;

    /// <param name="defaultAgent">The plugin id of the user's default agent (host setting <c>default-agent</c>); its chips come first.</param>
    /// <param name="openSettings">Opens a settings page by id: the gear at the end of the chip row (Plugins) and a registration's <see cref="AgentPaneRegistration.AddLabel"/> button.</param>
    public AgentPane(PluginRegistry registry, Func<string> workspace, Func<(string Key, TabRef Tab)?> focused, Func<string, Func<Control>, Control> mount, Func<string>? defaultAgent = null,
        Action<string>? openSettings = null)
    {
        this.registry = registry; this.workspace = workspace; this.focused = focused; this.mount = mount; this.defaultAgent = defaultAgent ?? (() => "");
        this.openSettings = openSettings ?? (_ => { });
        Name = "AgentPane";
        Background = Ui.Sidebar;
        SetDock(chips, Dock.Top); Children.Add(chips);
        var scroller = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        // The divider runs across the whole strip; the selected tab's underline sits on it.
        strip = new Border { Name = "AgentTabStrip", Child = scroller, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 4, 0, 4) };
        SetDock(strip, Dock.Top); Children.Add(strip);
        foreach (var tab in Enum.GetValues<AgentPaneTab>())
        {
            var segment = UnderlineTab("AgentTab_" + tab.ToString().ToLowerInvariant(), tab.ToString());
            segment.Tag = tab;
            segment.Click += (_, _) => { State.Tab = tab; Render(); };
            tabs.Children.Add(segment);
        }
        Children.Add(body);
        Sync();
    }

    private AgentPaneState State
    {
        get
        {
            var key = workspace();
            if (!states.TryGetValue(key, out var state)) states[key] = state = new();
            return state;
        }
    }

    /// <summary>The registrations of active plugins whose agent is usable: the user's default agent first, then Claude Code, Codex, Pi, omp, ACP, then any other.</summary>
    private IEnumerable<PluginRow<AgentPaneRegistration>> Registrations()
    {
        string[] order = ["claude-code", "codex", "pi", "omp", "acp"];
        var preferred = defaultAgent();
        return registry.AgentPanes
            .Where(row => registry.Active.Contains(row.PluginId) && Safely(() => row.Value.Usable?.Invoke() ?? true))
            .OrderBy(row => row.PluginId == preferred ? 0 : 1)
            .ThenBy(row => Array.IndexOf(order, row.PluginId) is var at and >= 0 ? at : order.Length);
    }

    /// <summary>
    /// The chips offered now, in the order of <see cref="Registrations"/>; a registration with several agents gives one chip per agent in its
    /// own order, and a key offered twice keeps its first chip. With no chip chosen, the first is shown, so the default agent's pane opens first.
    /// </summary>
    internal IReadOnlyList<AgentOffer> Offered()
    {
        var current = workspace();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offers = new List<AgentOffer>();
        foreach (var row in Registrations())
        {
            if (row.Value.Agents is not { } agents)
            {
                var key = row.PluginId + ":" + row.Value.Id;
                if (seen.Add(key)) offers.Add(new(key, "AgentChip_" + row.Value.Id, row, null, row.Value.Label, null));
                continue;
            }
            IReadOnlyList<AgentPaneAgent> list = [];
            try { list = agents(current) ?? []; }
            catch (Exception error) { Console.Error.WriteLine("Agent pane agents failed: " + error.Message); }
            foreach (var agent in list)
            {
                if (agent is null || string.IsNullOrEmpty(agent.Id)) continue;
                var key = row.PluginId + ":" + row.Value.Id + ":" + agent.Id;
                if (seen.Add(key)) offers.Add(new(key, "AgentChip_" + row.Value.Id + "_" + agent.Id, row, agent.Id, agent.Label, agent.IconSvg));
            }
        }
        return offers;
    }

    private static bool Safely(Func<bool> read)
    {
        try { return read(); }
        catch (Exception error) { Console.Error.WriteLine("Agent pane callback failed: " + error.Message); return false; }
    }

    /// <summary>The chip that holds a tab: the first registration that owns it, and for one with several agents the agent the tab names. Null when no offered chip does.</summary>
    private static string? Owner(IReadOnlyList<AgentOffer> offered, TabRef tab)
    {
        foreach (var row in offered.Select(offer => offer.Row).Distinct())
        {
            if (row.Value.Owns is not { } owns || !Safely(() => owns(tab))) continue;
            if (row.Value.Agents is null) return row.PluginId + ":" + row.Value.Id;
            var agent = row.Value.AgentOf is { } of ? Try(() => of(tab)) : null;
            if (agent is null) return null;
            var key = row.PluginId + ":" + row.Value.Id + ":" + agent;
            return offered.Any(offer => offer.Key == key) ? key : null;
        }
        return null;
    }

    /// <summary>Reads the focus, the roster and the registrations again and redraws what changed. Cheap; called on every layout or plugin change.</summary>
    internal void Sync()
    {
        var offered = Offered();
        var state = State;
        focusTab = null;
        if (focused() is { } focus)
        {
            focusTab = focus.Tab;
            state.Observe(focus.Key, Owner(offered, focus.Tab));
        }
        Render(offered);
    }

    private static string? Try(Func<string?> read)
    {
        try { return read(); }
        catch (Exception error) { Console.Error.WriteLine("Agent pane callback failed: " + error.Message); return null; }
    }

    private void Render() => Render(Offered());

    private void Render(IReadOnlyList<AgentOffer> offered)
    {
        var state = State;
        var keys = offered.Select(item => item.Key).ToArray();
        shownChip = state.Shown(keys);
        // Content of a chip that is gone (an agent removed, a plugin turned off) is let go; it is made again if the chip comes back.
        foreach (var gone in contents.Keys.Where(key => !keys.Contains(key)).ToArray()) { contents.Remove(gone); subjects.Remove(gone); }
        var adders = Registrations().Where(row => row.Value.Agents is not null && row.Value.AddLabel is { Length: > 0 })
            .DistinctBy(row => row.PluginId).ToArray();
        var signature = string.Join('|', offered.Select(item => item.Key + "=" + item.Label + "=" + item.IconSvg?.GetHashCode()));
        if (signature != chipsKey)
        {
            chipsKey = signature;
            chips.Children.Clear();
            foreach (var offer in offered)
            {
                var icon = offer.IconSvg is { Length: > 0 } svg ? PluginIcons.ResolveSvg(svg, Ui.Muted, 14) : PluginIcons.Resolve(offer.Row.Value.Icon, registry.Entry(offer.Row.PluginId), Ui.Muted, 14);
                var chip = Chip(offer.Name, offer.Label, icon, 24);
                chip.Tag = offer.Key;
                var key = offer.Key;
                chip.Click += (_, _) => { State.Choose(key); Render(); };
                chips.Children.Add(chip);
            }
            // The gear ends the row whenever there are chips, whichever plugins are on: it opens Settings, Plugins.
            if (offered.Count > 0) chips.Children.Add(PluginsButton());
        }
        // A click toggles the button before this runs; the shown chip stays checked, so clicking it again changes nothing.
        foreach (var chip in chips.Children.OfType<ToggleButton>()) chip.IsChecked = Equals(chip.Tag, shownChip);
        chips.IsVisible = offered.Count > 0;
        strip.IsVisible = offered.Count > 0;
        foreach (var segment in tabs.Children.OfType<ToggleButton>()) segment.IsChecked = Equals(segment.Tag, state.Tab);
        if (shownChip is null)
        {
            body.Content = Empty(adders);
            return;
        }
        var shown = offered.First(item => item.Key == shownChip);
        var row = shown.Row;
        var current = workspace();
        if (contents.TryGetValue(shownChip, out var held) && held.Workspace != current)
        {
            var kept = row.Value.Retarget is { } retarget && Safe(() => retarget(held.Content, current));
            if (kept) contents[shownChip] = held with { Workspace = current };
            else contents.Remove(shownChip);
            subjects.Remove(shownChip);
        }
        if (!contents.TryGetValue(shownChip, out held))
        {
            // Made only when its chip is shown, so a chip appearing creates, starts and asks nothing.
            var host = mount(row.PluginId, () => row.Value.Create(current));
            var content = host is ContentControl { Content: Control inner } ? inner : host;
            contents[shownChip] = held = (content, host, current);
            subjects.Remove(shownChip);
            if (shown.AgentId is { } agent && row.Value.SelectAgent is { } select)
            {
                try { select(content, agent); } catch (Exception error) { Console.Error.WriteLine("Agent pane agent failed: " + error.Message); }
            }
        }
        Follow(shown, held.Content);
        if (row.Value.ShowTab is { } show) { try { show(held.Content, state.Tab); } catch (Exception error) { Console.Error.WriteLine("Agent pane tab failed: " + error.Message); } }
        if (!ReferenceEquals(body.Content, held.Host)) body.Content = held.Host;
    }

    // With no chip: a plugin that adds agents (on, but with none yet) offers its button here; otherwise no agent plugin is on.
    private Control Empty(IReadOnlyList<PluginRow<AgentPaneRegistration>> adders)
    {
        var panel = new StackPanel { Name = "AgentNone", Margin = new Thickness(8), Spacing = 8 };
        var text = Ui.Text(adders.Count > 0 ? "No agent is set up yet." : "No agent is enabled. Turn one on in Settings, Plugins.", Ui.Muted, 13);
        text.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(text);
        foreach (var row in adders) panel.Children.Add(AddButton(row));
        return panel;
    }

    // Opens the plugin's own settings section, where its agents are added and its shared options live. Nothing else happens on the click.
    private Button AddButton(PluginRow<AgentPaneRegistration> row)
    {
        var label = row.Value.AddLabel!;
        void Open() => openSettings(UiPages.PluginSection(row.PluginId));
        var button = Ui.Button(label, Open, "add");
        button.Name = "AgentNoneAdd_" + row.Value.Id;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        Avalonia.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    // The gear at the end of the chip row: Settings, Plugins at the Agents group, where agents are turned on. One button, the same size as a chip's height.
    private Button PluginsButton()
    {
        void Open() => openSettings(UiPages.PluginGroup(PluginCategories.Agents));
        var button = Ui.IconButton("settings", "Open Plugins settings", Open);
        button.Name = "AgentPlugins";
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Width = 24; button.Height = 24;
        return button;
    }

    // The content describes the focused tab's session while that tab is this chip's own; any other focus leaves it on the last one.
    private void Follow(AgentOffer offer, Control content)
    {
        var row = offer.Row;
        if (focusTab is not { } tab || row.Value.Focus is not { } focus || row.Value.Owns is not { } owns || !Safely(() => owns(tab))) return;
        if (offer.AgentId is { } agent && (row.Value.AgentOf is not { } of || Try(() => of(tab)) != agent)) return;
        if (subjects.TryGetValue(offer.Key, out var applied) && applied == tab) return;
        subjects[offer.Key] = tab;
        try { focus(content, tab); } catch (Exception error) { Console.Error.WriteLine("Agent pane focus failed: " + error.Message); }
    }

    private static bool Safe(Func<bool> read)
    {
        try { return read(); }
        catch (Exception error) { Console.Error.WriteLine("Agent pane retarget failed: " + error.Message); return false; }
    }

    /// <summary>
    /// A view tab: plain text, no fill and no box. The selected one is in the text color with an accent underline; the underline's row is
    /// always there, so selecting a tab moves nothing. Chips (<see cref="Chip"/>) keep the filled segment look.
    /// </summary>
    private static ToggleButton UnderlineTab(string name, string label)
    {
        var button = Ui.Segment(name, label);
        button.Height = 28;
        button.Padding = new Thickness(8, 0);
        button.CornerRadius = new CornerRadius(0);
        button.BorderBrush = Brushes.Transparent;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        // The theme fills a checked or hovered toggle button; this class takes the fill and border away in every state.
        button.Classes.Add("underline-tab");
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var underline = new Border { Name = "AgentTabUnderline", Height = 2, Background = Ui.Accent };
        var content = new Grid { RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) } };
        Grid.SetRow(underline, 1);
        content.Children.Add(text);
        content.Children.Add(underline);
        button.Content = content;
        void Refresh()
        {
            underline.IsVisible = button.IsChecked == true;
            text.Foreground = button.IsChecked == true || button.IsPointerOver ? Ui.TextBrush : Ui.Muted;
        }
        button.PropertyChanged += (_, change) =>
        {
            if (change.Property == ToggleButton.IsCheckedProperty || change.Property == InputElement.IsPointerOverProperty) Refresh();
        };
        Refresh();
        return button;
    }

    internal static ToggleButton Chip(string name, string label, Control icon, double height)
    {
        var chip = Ui.Segment(name, label);
        // A name wider than a narrow pane is cut with an ellipsis instead of running past the edge; the tooltip has it whole.
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 0, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        icon.VerticalAlignment = VerticalAlignment.Center;
        chip.Content = new DockPanel { Children = { icon, text } };
        chip.Height = height;
        ToolTip.SetTip(chip, label);
        Avalonia.Automation.AutomationProperties.SetName(chip, label);
        return chip;
    }
}