using System.Globalization;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Docking;
using Tereditor.UI.Plugins;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

namespace Tereditor.UI.Panels;

public sealed partial class SettingsView : UserControl
{
    private readonly WorkbenchWindow window;
    private readonly ProfileStore profile;
    private readonly SharedState state;
    private readonly LayoutSession layout;
    private readonly Action apply;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ContentControl body;
    private readonly Dictionary<string, Button> navigation = [];
    private readonly StackPanel navigationList;
    private string pluginSectionsSignature = "";
    private string section = "Appearance";
    private readonly List<Action> refreshers = [];
    private readonly TextBlock error = new() { Name = "SettingsError", IsVisible = false, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Danger };

    // Section headings read as uppercase muted labels; Avalonia has no text transform, so the text itself is uppercased
    // (static XAML, plugin pages and headings set later alike) wherever the shared settings-heading class is on.
    static SettingsView() => TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((block, _) => UppercaseHeading(block));

    private static void UppercaseHeading(TextBlock block)
    {
        if (!block.Classes.Contains("settings-heading") || block.Classes.Contains("verbatim") || block.Text is not { Length: > 0 } text) return;
        var upper = text.ToUpperInvariant();
        if (upper != text) block.Text = upper;
    }

    // Compiled XAML never uses the runtime loader; this public constructor only makes Avalonia register the view (AVLN3001).
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Obsolete("Construct SettingsView with its arguments.", true)]
    public SettingsView() => throw new System.NotSupportedException("SettingsView needs its constructor arguments.");

    /// <summary>
    /// Settings for <paramref name="window"/>. Shared settings round-trip through the host and every
    /// open Settings view re-renders when the snapshot arrives; <paramref name="apply"/> follows local changes.
    /// </summary>
    public SettingsView(WorkbenchWindow window, Action apply, string section = "Appearance")
    {
        this.section = section;
        this.window = window; profile = window.Workbench.Profile; state = window.Workbench.State; layout = window.Layout; this.apply = apply;
        Closed += (_, _) =>
        {
            lifetime.Cancel(); Ui.ThemeChanged -= SystemThemeChanged; InterfaceZoom.Changed -= ShowZoom; state.Changed -= SharedChanged; state.HandshakeChanged -= CapabilitiesChanged;
            window.Workbench.PluginRegistry.Changed -= PluginsChanged;
            Tereditor.Plugins.UI.Kit.Editor.CustomHighlighting.Changed -= HighlightingChanged;
#if !ANDROID && !BROWSER
            if (window.Workbench.Listener is { } listener) listener.Changed -= ListenerChanged;
#endif
        };
        Ui.ThemeChanged += SystemThemeChanged;
        InterfaceZoom.Changed += ShowZoom;
        Tereditor.Plugins.UI.Kit.Editor.CustomHighlighting.Changed += HighlightingChanged;
        state.Changed += SharedChanged;
        state.HandshakeChanged += CapabilitiesChanged;
        Name = "SettingsView";
        Focusable = true;
        AvaloniaXamlLoader.Load(this);
        body = this.FindControl<ContentControl>("SettingsBody")!;
        var close = this.FindControl<Button>("SettingsClose")!;
        close.Content = Ui.Icon("close");
        close.Click += (_, _) => Close();
        navigationList = this.FindControl<StackPanel>("SettingsNavigation")!;
        foreach (var item in new[] { ("Appearance", "palette"), ("Highlighting", "sparkling"), ("Editor", "pencil"), ("Layout", "layout"), ("Keymap", "code"), ("Projects", "folderTab"), ("Terminal", "terminal"), ("Notifications", "alertInfo"), ("Host", "server"), ("Plugins", "puzzle"), ("About", "alertInfo") })
            Navigation(this.FindControl<Button>("Settings_" + item.Item1.Replace(' ', '_'))!, item.Item1, NavigationRow(item.Item2.Length == 0 ? null : Ui.Icon(item.Item2), item.Item1, item.Item2.Length == 0 ? PluginsLabelColumn - 12 : 0));
        // Plugins is a page and a group: its label is heavier and leaves room for the chevron that folds the group.
        if (navigation["Plugins"].Content is Grid pluginsRow) { pluginsRow.Margin = new Thickness(pluginsRow.Margin.Left, 0, 24, 0); pluginsRow.Children.OfType<TextBlock>().First().FontWeight = FontWeight.SemiBold; }
        WirePluginsToggle();
        SyncPluginSections();
        window.Workbench.PluginRegistry.Changed += PluginsChanged;
#if !ANDROID && !BROWSER
        if (window.Workbench.Listener is { } listener) listener.Changed += ListenerChanged;
#endif
        var frame = this.FindControl<Border>("SettingsFrame")!;
        // On Android Settings is a page over the whole screen, not a card.
        if (OperatingSystem.IsAndroid())
        {
            frame.CornerRadius = default; frame.BorderThickness = default;
            this.FindControl<Border>("SettingsFrameClip")!.CornerRadius = default;
        }
        WireResize(window.Workbench.Compact || OperatingSystem.IsAndroid());
        KeyDown += (_, e) => { if (e.Key == Key.Escape || AppCommands.IsClose(e)) { Close(); e.Handled = true; } };
        ShowSection(section);
        if (window.Workbench.Compact) WireSectionList();
    }

    public string Section => section;

    private const double CardMaxWidth = 1600, CardMaxHeight = 1200, CardMinWidth = 560, CardMinHeight = 440, CardGap = 16;

    /// <summary>The card's default size in a window of <paramref name="available"/> size: 90% of it up to 1600 by 1200, never under 832 by 440, never past the window.</summary>
    internal static Size FitSize(Size available) => FitSize(available, 0, 0);

    /// <summary>
    /// The card's size in <paramref name="available"/>: the dragged size (0 for none) kept between 560 by 440 and the window less a
    /// margin, else the default. A window too small for the minimum gives the card the whole window.
    /// </summary>
    internal static Size FitSize(Size available, double savedWidth, double savedHeight)
    {
        static double Axis(double room, double saved, double floor, double minimum, double maximum)
        {
            var most = Math.Max(Math.Min(minimum, room), room - 2 * CardGap);
            var size = saved > 0 ? Math.Max(Math.Min(minimum, room), saved) : Math.Max(Math.Min(floor, room), Math.Min(room * .9, maximum));
            return Math.Min(size, Math.Min(room, saved > 0 ? most : room));
        }
        return new(Axis(available.Width, savedWidth, 832, CardMinWidth, CardMaxWidth), Axis(available.Height, savedHeight, 440, CardMinHeight, CardMaxHeight));
    }

    internal Size Fit(Size available) => FitSize(available, profile.Data.Preferences.SettingsWidth, profile.Data.Preferences.SettingsHeight);

    public event EventHandler? Closed;

    /// <summary>Closes Settings; the owner removes it from the overlay on <see cref="Closed"/>. Closing twice is harmless.</summary>
    public void Close()
    {
        if (closing) return;
        closing = true;
        IsVisible = false;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private bool closing;

    /// <summary>The system Back gesture: from a section on a phone it returns to the list, from the list it closes.</summary>
    internal void GoBack()
    {
        if (showSectionList is not null && !this.FindControl<Border>("SettingsNavigationPane")!.IsVisible) showSectionList(true);
        else Close();
    }

    // The icon keeps its size and the label takes the rest of the row, trimmed with an ellipsis; a trimmed label shows in full as a tooltip.
    // Without an icon, `indent` keeps the column the other rows' labels start at.
    private static Grid NavigationRow(Control? icon, string label, double indent = 0)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(indent, 0, 0, 0) };
        if (icon is not null) row.Children.Add(icon);
        var text = Ui.Text(label);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Margin = new Thickness(icon is null ? 0 : 8, 0, 0, 0);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        text.SizeChanged += (_, _) =>
        {
            var full = new TextLayout(label, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, text.Foreground).Width;
            ToolTip.SetTip(text, full > text.Bounds.Width + .5 ? label : null);
        };
        return row;
    }

    private void Navigation(Button button, string key, Panel content)
    {
        button.Content = content;
        // The page already shown stays as it is; on a phone the list is in front, so the same row still opens its page.
        button.Click += (_, _) =>
        {
            if (key == section && body.Content is not null && !(showSectionList is not null && this.FindControl<Border>("SettingsNavigationPane")!.IsVisible)) return;
            ShowSection(key);
        };
        navigation[key] = button;
    }

    private void PluginsChanged(PluginTables tables)
    {
        if (tables.HasFlag(PluginTables.SettingsSections) || tables.HasFlag(PluginTables.Roster)) SyncPluginSections();
        if (tables.HasFlag(PluginTables.KeymapActions) || tables.HasFlag(PluginTables.Active) || tables.HasFlag(PluginTables.Roster)) RefreshKeymapList();
        if (section == "Highlighting" && (tables.HasFlag(PluginTables.Launchers) || tables.HasFlag(PluginTables.Roster))) RefreshHighlightingAgents();
    }

    private void HighlightingChanged()
    {
        if (section == "Highlighting" && body.Content is Control panel) PopulateHighlightingGrammars(panel);
    }

    private static string SectionKey(PluginRow<SettingsSectionRegistration> row) => "plugin:" + row.PluginId + ":" + (row.Value.Id ?? row.PluginId);

    // Navigation buttons pad 12 px; the icon is Ui.Icon's default 16 px and the label follows at the content spacing of 8.
    private const double PluginsIconCentre = 12 + 16 / 2.0;
    private const double PluginsLabelColumn = 12 + 16 + 8;

    // Plugin sections follow core's; a section whose plugin leaves takes its page with it.
    private void SyncPluginSections()
    {
        var registry = window.Workbench.PluginRegistry;
        var sections = registry.SettingsSections;
        var signature = string.Join("\n", sections.Select(row => SectionKey(row) + "\t" + row.Value.Label + "\t" + row.Value.Icon));
        if (signature == pluginSectionsSignature) return;
        pluginSectionsSignature = signature;
        foreach (var key in navigation.Keys.Where(key => key.StartsWith("plugin:", StringComparison.Ordinal)).ToArray())
            navigation.Remove(key);
        // Plugin pages are grouped under Plugins, indented behind a rule, as the fork's settings navigation does.
        var group = navigationList.Children.OfType<Grid>().FirstOrDefault(child => child.Name == "PluginSettingsNavigation");
        if (group is null)
        {
            // The rule drops from the centre of the Plugins icon (button padding plus half the 16 px icon, less half the 1 px line)
            // and stops at the last page's vertical centre (half the 36 px button); the pages' icons sit in the Plugins label column.
            group = new Grid { Name = "PluginSettingsNavigation" };
            group.Children.Add(new Border
            {
                Name = "PluginSettingsGuide",
                Width = 1,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(PluginsIconCentre - .5, 0, 0, 18),
                Background = Ui.BorderBrush
            });
            group.Children.Add(new StackPanel { Name = "PluginSettingsList", Spacing = 2, Margin = new Thickness(PluginsLabelColumn - 12, 0, 0, 0) });
            navigationList.Children.Insert(navigationList.Children.IndexOf(this.FindControl<Grid>("SettingsPluginsRow")!) + 1, group);
        }
        var groupList = (StackPanel)group.Children[1];
        groupList.Children.Clear();
        group.IsVisible = sections.Count > 0 && !pluginsCollapsed;
        this.FindControl<Button>("SettingsPluginsToggle")!.IsVisible = sections.Count > 0;
        foreach (var row in sections)
        {
            var key = SectionKey(row);
            var button = new Button { Name = "Settings_" + key.Replace(':', '_'), Classes = { "settings-navigation" } };
            Navigation(button, key, NavigationRow(PluginIcons.Resolve(row.Value.Icon, registry.Entry(row.PluginId), Ui.Muted), row.Value.Label));
            groupList.Children.Add(button);
        }
        if (section.StartsWith("plugin:", StringComparison.Ordinal) && !navigation.ContainsKey(section)) ShowSection("Plugins");
        else PaintNavigation();
    }

    // Plugins is both a page and a group: its row opens the overview, the chevron beside it folds the pages under it. Choosing one of them unfolds the group.
    private bool pluginsCollapsed;

    private void WirePluginsToggle()
    {
        var toggle = this.FindControl<Button>("SettingsPluginsToggle")!;
        var chevron = Ui.Icon("arrowDown", Ui.Muted, 14);
        toggle.Content = chevron;
        void Paint()
        {
            chevron.RenderTransform = pluginsCollapsed ? new RotateTransform(-90) : null;
            var tip = pluginsCollapsed ? "Show plugin pages" : "Hide plugin pages";
            ToolTip.SetTip(toggle, tip); AutomationProperties.SetName(toggle, tip);
            if (navigationList.Children.OfType<Grid>().FirstOrDefault(child => child.Name == "PluginSettingsNavigation") is { } group)
                group.IsVisible = !pluginsCollapsed && ((StackPanel)group.Children[1]).Children.Count > 0;
        }
        toggle.Click += (_, _) => { pluginsCollapsed = !pluginsCollapsed; Paint(); };
        expandPlugins = () => { if (pluginsCollapsed) { pluginsCollapsed = false; Paint(); } };
        Paint();
    }

    private Action? expandPlugins;

    // The corner grip drags the card's size; the card is centred, so each edge follows the pointer at half the change.
    private void WireResize(bool fixedSize)
    {
        var grip = this.FindControl<Border>("SettingsResize")!;
        grip.IsVisible = !fixedSize;
        if (fixedSize) return;
        (Point Start, Size Size)? drag = null;
        var preferences = profile.Data.Preferences;
        grip.PointerPressed += (_, e) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2) { preferences.SettingsWidth = 0; preferences.SettingsHeight = 0; Refit(); profile.Save(); e.Handled = true; return; }
            drag = (e.GetPosition(top), Bounds.Size); e.Pointer.Capture(grip); e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (drag is not { } start || TopLevel.GetTopLevel(this) is not { } top) return;
            var moved = e.GetPosition(top) - start.Start;
            preferences.SettingsWidth = start.Size.Width + 2 * moved.X; preferences.SettingsHeight = start.Size.Height + 2 * moved.Y;
            Refit();
        };
        grip.PointerReleased += (_, e) =>
        {
            if (drag is null) return;
            drag = null; e.Pointer.Capture(null);
            // Keep what the card now shows, not the unclamped drag.
            preferences.SettingsWidth = Math.Round(Bounds.Width); preferences.SettingsHeight = Math.Round(Bounds.Height);
            profile.Save();
        };
    }

    private void Refit() => this.FindAncestorOfType<OverlayHost>()?.Refit();

    private Control PluginSection(string key)
    {
        var row = window.Workbench.PluginRegistry.SettingsSections.FirstOrDefault(candidate => SectionKey(candidate) == key);
        if (row is null) return new StackPanel();
        var page = new StackPanel { Spacing = 8 };
        // The Code Intelligence page has its own heading and leaves room for what other plugins add to it.
        var own = key == Tereditor.Plugins.CodeIntelligence.UI.CodeIntelligenceUI.SectionKey;
        if (!own) page.Children.Add(new TextBlock { Text = row.Value.Label, Classes = { "settings-heading" } });
        page.Children.Add(WorkbenchWindow.Mount(row.PluginId, row.Value.CreateForWorkspace is { } createFor ? () => createFor(window.WorkspaceRoot) : row.Value.Create));
        if (own) page.Children.Add(new Tereditor.UI.Plugins.PluginSlot(window.Workbench.PluginRegistry, Tereditor.Plugins.Api.UI.UiSlots.CodeIntelligenceSettings, window.WorkspaceRoot));
        return page;
    }

    private Action<bool>? showSectionList;

    private static readonly Dictionary<string, string> SectionSummaries = new()
    {
        ["Appearance"] = "Theme, file icons, interface font size",
        [Tereditor.Plugins.CodeIntelligence.UI.CodeIntelligenceUI.SectionKey] = "Language servers and launchers",
        ["Editor"] = "Font, wrapping, display",
        ["Layout"] = "Panes, file previews",
        ["Keymap"] = "Shortcuts and keymap presets",
        ["Projects"] = "Open projects",
        ["Terminal"] = OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser() ? "Replayed output" : "Renderer, replayed output",
        ["Notifications"] = "When an agent needs you",
        ["Host"] = "The host this app works with",
        ["About"] = "Version, runtime, licenses",
        ["Plugins"] = "Installed plugins and their settings"
    };

    // On a phone-sized screen Settings is a list of sections; choosing one gives it the whole page, and Back
    // or the header's arrow returns to the list.
    private void WireSectionList()
    {
        var columns = this.FindControl<Grid>("SettingsColumns")!;
        var pane = this.FindControl<Border>("SettingsNavigationPane")!;
        var back = this.FindControl<Button>("SettingsBack")!;
        var title = this.FindControl<TextBlock>("SettingsTitle")!;
        pane.BorderThickness = default;
        foreach (var (key, button) in navigation)
        {
            if (!SectionSummaries.TryGetValue(key, out var summary) || button.Content is not StackPanel row) continue;
            var name = row.Children.OfType<TextBlock>().First();
            row.Children.Remove(name);
            Typography.Apply(name, Typography.TitleSection); name.Foreground = Ui.TextBrush;
            row.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { name, Ui.Text(summary, Ui.Muted, 12) } });
            row.Spacing = 16;
            button.Height = 60;
        }
        void Show(bool list)
        {
            columns.ColumnDefinitions[0].Width = list ? new(1, GridUnitType.Star) : new(0);
            columns.ColumnDefinitions[1].Width = list ? new(0) : new(1, GridUnitType.Star);
            pane.IsVisible = list; back.IsVisible = !list;
            title.Text = list ? "Settings" : section.StartsWith("plugin:", StringComparison.Ordinal) ? "Plugin settings" : section;
        }
        showSectionList = Show;
        PaintNavigation();
        back.Content = Ui.Icon("arrowGoBack");
        back.Click += (_, _) => Show(true);
        Show(true);
    }

    private static Func<string?>? FindPluginSdk(ProfileStore profile)
    {
#if ANDROID || BROWSER
        return null;
#else
        var directory = profile.DirectoryPath;
        return () => Tereditor.Host.Core.Plugins.Isolation.PluginSdk.Find(directory);
#endif
    }

    /// <summary>How many times a page was built; choosing the page already open must not add one.</summary>
    public int PageBuilds { get; private set; }

    public void ShowSection(string name)
    {
        PageBuilds++;
        // The page moved under Plugins; its old name still opens it.
        if (name == "Code Intelligence") name = Tereditor.Plugins.CodeIntelligence.UI.CodeIntelligenceUI.SectionKey;
        // A link to one plugin's card: the Plugins page, scrolled to it once it is on screen.
        var card = name.StartsWith(Tereditor.Plugins.Api.UI.UiPages.PluginCard(""), StringComparison.Ordinal) ? name[Tereditor.Plugins.Api.UI.UiPages.PluginCard("").Length..] : null;
        // A link to a category's heading (UiPages.PluginGroup): the Plugins page, scrolled so the heading is at the top.
        var group = name.StartsWith(Tereditor.Plugins.Api.UI.UiPages.PluginGroup(""), StringComparison.Ordinal) ? name[Tereditor.Plugins.Api.UI.UiPages.PluginGroup("").Length..] : null;
        if (card is not null || group is not null || name.StartsWith("plugin:", StringComparison.Ordinal) && !navigation.ContainsKey(name)) name = "Plugins";
        section = name; refreshers.Clear();
        if (name.StartsWith("plugin:", StringComparison.Ordinal)) expandPlugins?.Invoke();
        PaintNavigation();
        var page = name switch
        {
            "Editor" => EditorSettings(),
            "Highlighting" => HighlightingSettings(),
            "Layout" => LayoutSettings(),
            "Keymap" => KeymapSettings(),
            "Projects" => ProjectSettings(),
            "Terminal" => TerminalSettings(),
            "Notifications" => NotificationSettings(),
            "Host" => ServingSettings(),
            "About" => AboutPage(),
            "Plugins" => new PluginsSettings(state, window.Workbench.Plugins, window, FindPluginSdk(window.Workbench.Profile)),
            _ when name.StartsWith("plugin:", StringComparison.Ordinal) => PluginSection(name),
            _ => Appearance()
        };
        (error.Parent as Panel)?.Children.Remove(error);
        if (page is Panel content) content.Children.Add(error);
        body.Content = page;
        foreach (var heading in page.GetLogicalDescendants().OfType<TextBlock>()) UppercaseHeading(heading);
        showSectionList?.Invoke(false);
        if (card is not null && page is PluginsSettings plugins) Avalonia.Threading.Dispatcher.UIThread.Post(() => plugins.Card(card)?.BringIntoView());
        // Posted, so the page is attached to its scroll viewer first: a page built inside the overlay's Show is not in the tree yet.
        if (group is { } categoryHeading && page is PluginsSettings categories)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (ReferenceEquals(body.Content, categories)) categories.ScrollToCategory(categoryHeading); });
    }

    /// <summary>
    /// Redraws the current page for a change the user did not make here (a host broadcast, the system theme, a failed save):
    /// on a phone the section list stays in front when it is showing, since only choosing a section leaves it.
    /// </summary>
    private void RefreshSection()
    {
        var listing = showSectionList is not null && this.FindControl<Border>("SettingsNavigationPane")!.IsVisible;
        ShowSection(section);
        if (listing) showSectionList!(true);
    }

    private void PaintNavigation()
    {
        foreach (var entry in navigation)
        {
            var active = showSectionList is null && entry.Key == section;
            entry.Value.Background = active ? Ui.PrimarySubtle : Ui.Elevated;
            foreach (var text in ((Panel)entry.Value.Content!).Children.OfType<TextBlock>()) text.Foreground = active ? Ui.Accent : Ui.Muted;
            // Only a drawn icon (its glyph is the mask of this border) takes the row colour; a plugin without an icon keeps an empty slot, not a filled square.
            if (((Panel)entry.Value.Content!).Children[0] is Border { OpacityMask: not null } glyph) glyph.Background = active ? Ui.Accent : Ui.Muted;
        }
    }

    /// <summary>The device's appearance can change while Settings is open; keep the current system resolution accurate.</summary>
    private void SystemThemeChanged()
    {
        if (section == "Appearance" && state.Preferences.ThemeMode == "system") RefreshSection();
    }

    private void CapabilitiesChanged(HostHandshake? handshake)
    {
        if (section == "Appearance") foreach (var refresh in refreshers) refresh();
    }

    private void SharedChanged(HostState previous, HostState next)
    {
        // Terminal activity and other clients' workspace updates must not replace the open page.
        if (previous.Settings == next.Settings && previous.KeymapPresets.SequenceEqual(next.KeymapPresets) && previous.Projects.SequenceEqual(next.Projects) &&
#if !ANDROID && !BROWSER
            TailscaleOn(previous) == TailscaleOn(next))
#else
            true) // The Tailscale plugin is desktop-only, so its Settings rows never change here.
#endif
        {
            // The host's tool PATH changes only Settings › Host.
            if (section == "Host" && previous.ToolPath != next.ToolPath) foreach (var refresh in refreshers) refresh();
            return;
        }
        if (section is "Editor" or "Host") foreach (var refresh in refreshers) refresh();
        // A project joining the recents list (the window's own open lands after it mounts) leaves the other pages alone.
        else if (section == "Keymap") { EndKeymapRecording(); RefreshSection(); }
        else if (section == "Appearance" && previous.Settings != next.Settings || section == "Layout" && previous.Settings != next.Settings ||
            section == "Projects" || section == "Terminal" && (previous.Settings.TerminalReplayKb != next.Settings.TerminalReplayKb || previous.Settings.TerminalKeepAfterExit != next.Settings.TerminalKeepAfterExit ||
                previous.Settings.TerminalUndoCloseSeconds != next.Settings.TerminalUndoCloseSeconds ||
                previous.Settings.ShellIntegrationEnabled != next.Settings.ShellIntegrationEnabled)) RefreshSection();
        else if (section is "Notifications" or "Terminal") foreach (var refresh in refreshers) refresh();
    }

    /// <summary>Saves this app's own preferences and window-local layout choices.</summary>
    private void Save()
    {
        profile.Save(); apply();
    }

    /// <summary>Sends shared changes to the host; the view updates when the resulting snapshot arrives.</summary>
#pragma warning disable TDT001 // A settings control saves to the host; nothing awaits it, and it handles its own failures.
    private async void Share(params HostStateChange[] changes)
#pragma warning restore TDT001
    {
        try { await Task.Run(() => state.ChangeAsync(changes)); error.IsVisible = false; }
        catch (OperationCanceledException) { }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            error.Text = "The host could not save this change: " + failure.Message; error.IsVisible = true;
            RefreshSection();
        }
    }

    // One theme mutation at a time: a second complete-pair write built from a stale sibling slot would
    // overwrite the first, so the theme controls are really disabled until the request settles.
    private bool themeChanging;

#pragma warning disable TDT001 // A theme control saves to the host; nothing awaits it, and it handles its own failures.
    private async void ShareTheme(params HostStateChange[] changes)
#pragma warning restore TDT001
    {
        if (themeChanging) return;
        themeChanging = true; GateThemeControls();
        try { await state.ChangeAsync(changes); error.IsVisible = false; }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            error.Text = "The host could not save this change: " + failure.Message; error.IsVisible = true;
            RefreshSection();
        }
        finally { themeChanging = false; GateThemeControls(); SyncThemeControls(); }
    }

    private string shownTheme = "";

    private string ThemeSignature()
    {
        var preferences = state.Preferences;
        var pair = preferences.SystemThemePair ?? Themes.DerivePair(preferences.Theme);
        return $"{preferences.ThemeMode}|{preferences.Theme}|{pair.Light}|{pair.Dark}";
    }

    /// <summary>The theme controls show the host's state: once a change settles, a page still drawn from older state is redrawn.</summary>
    private void SyncThemeControls()
    {
        if (section == "Appearance" && shownTheme != ThemeSignature()) RefreshSection();
    }

    private void GateThemeControls()
    {
        if (section != "Appearance" || body.Content is not Control page) return;
        foreach (var name in new[] { "ThemeModeChoices", "ThemeChoices", "SystemThemes" })
            PageControl<StackPanel>(page, name).IsEnabled = !themeChanging;
    }

    private static string Setting(bool value) => value ? "true" : "false";

    private Control Page(string key)
    {
        var page = ((IDataTemplate)Resources[key]!).Build(null)!;
        foreach (var label in page.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("settings-label")))
            label.FontSize = Ui.FontSize;
        // A row whose only content is hidden (the fixed theme list under Match system) hides too, so its hairline does not double the one above.
        foreach (var row in page.GetLogicalDescendants().OfType<Border>().Where(border => border.Classes.Contains("settings-row") && border.Child is Control))
            row.Bind(Visual.IsVisibleProperty, row.Child!.GetObservable(Visual.IsVisibleProperty));
        return page;
    }

    private static T PageControl<T>(Control page, string name) where T : Control =>
        page.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    private Control Appearance()
    {
        var panel = Page("AppearancePage");
        var preferences = state.Preferences;
        var system = preferences.ThemeMode == "system";
        var pair = preferences.SystemThemePair ?? Themes.DerivePair(preferences.Theme);
        shownTheme = ThemeSignature();
        var modes = PageControl<StackPanel>(panel, "ThemeModeChoices");
        foreach (var (mode, label, description) in new[]
        {
            ("fixed", "Fixed", "Use one theme everywhere."),
            ("system", "Match system", "Follow this device’s light or dark setting.")
        })
            modes.Children.Add(Choice("ThemeMode_" + mode, label, description, preferences.ThemeMode == mode, () =>
            {
                if (preferences.ThemeMode == mode) return;
                // Fixed sends only the mode, so the light and dark pair is still there when Match system comes back.
                ShareTheme(mode == "system"
                    ? [HostStateChange.Setting("theme-mode", mode), HostStateChange.Setting("system-light", pair.Light), HostStateChange.Setting("system-dark", pair.Dark)]
                    : [HostStateChange.Setting("theme-mode", mode)]);
            }));
        var themes = PageControl<StackPanel>(panel, "ThemeChoices");
        themes.IsVisible = !system;
        var fixedTheme = Themes.Resolve(preferences.Theme);
        foreach (var theme in Themes.All)
        {
            var choice = Choice("Theme_" + theme.Id, theme.Label, null, theme == fixedTheme, () =>
                ShareTheme(HostStateChange.Setting("theme", theme.Id), HostStateChange.Setting("theme-mode", "fixed")));
            choice.Tag = theme;
            themes.Children.Add(choice);
        }
        PageControl<StackPanel>(panel, "SystemThemes").IsVisible = system;
        if (system)
        {
            var systemPreferences = new Preferences { Theme = preferences.Theme, ThemeMode = "system", SystemThemePair = pair };
            var current = PageControl<StackPanel>(panel, "SystemThemeCurrentValue");
            var appearance = Themes.SystemAppearance;
            current.Children.Add(Ui.Text(appearance == "light" ? "Light" : "Dark", Ui.TextBrush));
            current.Children.Add(Ui.Icon("arrowRight", Ui.Muted, 14));
            current.Children.Add(Ui.Icon("palette", Ui.Muted, 14));
            current.Children.Add(Ui.Text(Themes.Resolve(systemPreferences, appearance).Theme.Label, Ui.TextBrush));
            foreach (var slot in new[] { "light", "dark" })
            {
                var resolution = Themes.Resolve(systemPreferences, slot);
                SystemThemeSelector(panel, slot, resolution, id =>
                {
                    // Built from the configured ids, not the resolved ones: a theme this device lacks shows a fallback, which must not replace it.
                    var next = new SystemThemePair { Light = slot == "light" ? id : pair.Light, Dark = slot == "dark" ? id : pair.Dark };
                    if (next.Light == pair.Light && next.Dark == pair.Dark) return;
                    ShareTheme(HostStateChange.Setting("system-light", next.Light), HostStateChange.Setting("system-dark", next.Dark));
                });
            }
        }
        AccentSettings(panel);
        // Host state: the selection follows the host's broadcast, never the pick.
        var fileIcons = PageControl<OptionCards>(panel, "FileTypeIconChoices");
        var fileIconStyles = new[]
        {
            ("plain", "Plain", "Single-color icons that follow the text color"),
            ("colored", "Colored", "The same icons tinted by file kind with the theme’s colors"),
            ("material", "Material", "Material Icon Theme in its own colors"),
            ("none", "None", "Generic file glyphs only"),
            ("hidden", "Hidden", "No icons beside file names")
        };
        // Hidden is the toggle off with the hidden style, so an older client shows it as None.
        string CurrentFileIcons() => state.Current.Settings switch
        {
            { FileTypeIconsEnabled: true } settings => settings.FileTypeIconStyle is "" ? "plain" : settings.FileTypeIconStyle,
            { FileTypeIconStyle: "hidden" } => "hidden",
            _ => "none"
        };
        void FileIconChoices()
        {
            // A host below protocol 20 rejects the hidden style, so Hidden is offered only by one that keeps it.
            var offered = state.Supports(HostProtocol.FileTypeIconsHidden) ? fileIconStyles.Length : fileIconStyles.Length - 1;
            if (fileIcons.Options.Count != offered) fileIcons.SetOptions(fileIconStyles.Take(offered).Select(style => new OptionCard(style.Item1, style.Item2, style.Item3) { Preview = () => WorkbenchWindow.FileIconSamples(style.Item1) }), CurrentFileIcons());
            else fileIcons.Show(CurrentFileIcons());
            fileIcons.IsEnabled = state.Supports(HostProtocol.FileTypeIconStyle);
        }
        FileIconChoices();
        fileIcons.Chosen += value =>
        {
            if (value != CurrentFileIcons())
            {
                if (value == "hidden") Share(HostStateChange.Setting("file-type-icons", "false"), HostStateChange.Setting("file-type-icon-style", "hidden"));
                else if (value == "none" && state.Current.Settings.FileTypeIconStyle == "hidden")
                    Share(HostStateChange.Setting("file-type-icons", "false"), HostStateChange.Setting("file-type-icon-style", "plain"));
                else if (value == "none") Share(HostStateChange.Setting("file-type-icons", "false"));
                else Share(HostStateChange.Setting("file-type-icons", "true"), HostStateChange.Setting("file-type-icon-style", value));
            }
            // The selection follows the host, not the pick: put it back until the broadcast moves it.
            FileIconChoices();
        };
        refreshers.Add(FileIconChoices);
        // Host state too: the choice follows the broadcast, and open agent icons redraw from it.
        var agentIcons = PageControl<OptionCards>(panel, "AgentIconChoices");
        agentIcons.SetOptions(
        [
            new("plain", "Plain", "Single-color icons that follow the text color"),
            new("colored", "Colored", "Claude Code, Pi, omp, ACP and registry agents in their own colors; the others stay plain")
        ], null);
        void AgentIconChoices()
        {
            agentIcons.Show(state.Current.Settings.AgentIconsColored ? "colored" : "plain");
            agentIcons.IsEnabled = state.Supports(HostProtocol.AgentIconColors);
        }
        AgentIconChoices();
        agentIcons.Chosen += id =>
        {
            var colored = id == "colored";
            if (colored != state.Current.Settings.AgentIconsColored) Share(HostStateChange.Setting("agent-icons-colored", Setting(colored)));
            AgentIconChoices();
        };
        refreshers.Add(AgentIconChoices);
        WindowDecorationSettings(panel);
        var size = PageControl<NumericUpDown>(panel, "InterfaceSize");
        CompactSteppers(size, 24); FitDigits(size, 24);
        size.Value = (decimal)state.Preferences.FontSize;
        size.ValueChanged += (_, _) => { if (size.Value is not null) { state.Preferences.FontSize = (double)size.Value; Save(); } };
        // The window's own zoom command, so a phone without a keyboard can undo a zoom; the value follows chords and pinches too.
        zoomValue = PageControl<TextBlock>(panel, "InterfaceZoomValue");
        ShowZoom();
        PageControl<Button>(panel, "InterfaceZoomOut").Click += (_, _) => window.Zoom(-1);
        PageControl<Button>(panel, "InterfaceZoomIn").Click += (_, _) => window.Zoom(1);
        PageControl<Button>(panel, "InterfaceZoomReset").Click += (_, _) => window.Zoom(0);
        foreach (var name in new[] { "ThemeModeChoices", "ThemeChoices", "SystemThemes" })
            PageControl<StackPanel>(panel, name).IsEnabled = !themeChanging;
        return panel;
    }

    private TextBlock? zoomValue;

    private void ShowZoom()
    {
        if (zoomValue is not null) zoomValue.Text = Math.Round(InterfaceZoom.Current * 100).ToString(CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>The accent palette and the custom colour, a host setting: the app itself is the preview, so a choice applies to open windows at once.</summary>
    private void AccentSettings(Control panel)
    {
        var choices = PageControl<WrapPanel>(panel, "AccentChoices");
        var custom = PageControl<TextBox>(panel, "AccentCustom");
        var apply = PageControl<Button>(panel, "AccentCustomApply");
        var message = PageControl<TextBlock>(panel, "AccentCustomMessage");
        var current = Accents.Canonical(state.Preferences.Accent);
        var isCustom = Accents.ParseCustom(current) is not null && current.StartsWith('#');
        var theme = Themes.Resolve(state.Preferences, Themes.SystemAppearance).Theme;
        void Choose(string id) { if (id != current && !(Accents.IsDefault(current) && id == Accents.DefaultId)) Share(HostStateChange.Setting("accent", id)); }
        foreach (var choice in Accents.Curated)
        {
            var id = choice.Id;
            choices.Children.Add(AccentSwatch("Accent_" + id, choice.Label, Accents.SwatchBrush(theme, id),
                Accents.IsDefault(current) ? id == Accents.DefaultId : id == current, () => Choose(id)));
        }
        if (isCustom) choices.Children.Add(AccentSwatch("Accent_custom", "Custom " + current, Accents.SwatchBrush(theme, current), true, () => { }));
        custom.Text = isCustom ? current : "";
        void UseCustom()
        {
            if (Accents.ParseCustom(custom.Text) is not { } hex)
            {
                message.Text = "Enter a color as six hex digits, such as #3b82f6.";
                message.IsVisible = true;
                return;
            }
            message.IsVisible = false;
            Choose(hex);
        }
        apply.Click += (_, _) => UseCustom();
        custom.KeyDown += (_, e) => { if (e.Key == Key.Enter) { UseCustom(); e.Handled = true; } };
        if (isCustom)
        {
            message.Text = "Each theme adjusts a custom color’s lightness so it stays legible.";
            message.IsVisible = true;
        }
    }

    private static Button AccentSwatch(string name, string label, IBrush swatch, bool active, Action select)
    {
        var button = Ui.Button(label, select);
        button.Name = name;
        button.Padding = new(12, 8); button.MinHeight = 36;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = swatch, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Ui.Text(label, active ? Ui.TextBrush : Ui.Muted));
        if (active) row.Children.Add(Ui.Icon("check", Ui.Accent));
        button.Content = row;
        button.Background = active ? Ui.PrimarySubtle : Ui.Elevated;
        button.BorderBrush = active ? Ui.PrimaryMuted : Ui.BorderBrush;
        AutomationProperties.SetName(button, active ? label + ", selected" : label);
        return button;
    }

    /// <summary>The Linux window frame choice, a host setting: the environment override, when set, wins and the page says so.</summary>
    private void WindowDecorationSettings(Control panel)
    {
        var section = PageControl<StackPanel>(panel, "WindowDecorationsSection");
        section.IsVisible = LinuxWindowChrome.Available;
        if (!section.IsVisible) return;
        var current = state.Current.Settings.WindowDecorations;
        var choices = PageControl<StackPanel>(panel, "WindowDecorationChoices");
        foreach (var (value, name, label, description) in new[]
        {
            ("", "Automatic", "Automatic (recommended)", "Integrated header on desktops known to support it, the system title bar elsewhere"),
            ("client", "Integrated", "Integrated header", "The header is the title bar, with the window controls on its right"),
            ("system", "System", "System title bar", "The window manager’s own title bar above the header")
        })
            choices.Children.Add(Choice("WindowDecorations_" + name, label, description, current == value, () =>
            {
                if (state.Current.Settings.WindowDecorations != value) Share(HostStateChange.Setting("window-decorations", value.Length == 0 ? "auto" : value));
            }));
        var note = PageControl<TextBlock>(panel, "WindowDecorationsOverride");
        note.Text = LinuxWindowChrome.OverrideNote(LinuxSession.FromEnvironment());
        note.IsVisible = note.Text.Length > 0;
    }

    private static Button Choice(string name, string label, string? description, bool active, Action select) => OptionCards.Card(name, label, description, active, select);

    private static void SystemThemeSelector(Control panel, string appearance, ThemeResolution resolution, Action<string> select)
    {
        var label = appearance == "light" ? "Light theme" : "Dark theme";
        var trigger = PageControl<Button>(panel, $"SystemTheme_{appearance}_trigger");
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Ui.Place(content, Ui.Text(resolution.Theme.Label, Ui.TextBrush));
        Ui.Place(content, Ui.Icon("arrowDown", Ui.Muted), 0, 1);
        trigger.Content = content;
        Ui.FollowEnabled(trigger);
        AutomationProperties.SetName(trigger, $"{label}: {resolution.Theme.Label}");
        var menu = new ContextMenu
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Foreground = Ui.TextBrush,
            FontFamily = Ui.InterfaceFont,
            FontWeight = Ui.InterfaceWeight
        };
        menu.Resources["MenuFlyoutItemBackgroundPointerOver"] = Ui.Hover;
        menu.Resources["MenuFlyoutItemBackgroundPressed"] = Ui.Hover;
        menu.Resources["MenuFlyoutItemForegroundPointerOver"] = Ui.TextBrush;
        foreach (var theme in Themes.All.Where(theme => theme.Appearance == appearance))
        {
            var item = Ui.Menu(theme.Label, () => select(theme.Id));
            item.Name = $"SystemTheme_{appearance}_option_{theme.Id}";
            item.Foreground = Ui.TextBrush;
            item.Icon = theme == resolution.Theme ? ActionIcons.Create(ActionIcon.Check, Ui.Accent) : null;
            menu.Items.Add(item);
        }
        trigger.ContextMenu = menu;
        trigger.Click += (_, _) => { menu.MinWidth = trigger.Bounds.Width; menu.Open(trigger); };
        var fallback = PageControl<TextBlock>(panel, $"SystemTheme_{appearance}_fallback");
        fallback.IsVisible = resolution.Fallback;
        fallback.Text = $"Configured theme unavailable in this app version. Using {resolution.Theme.Label}.";
    }

    private Control EditorSettings()
    {
        var panel = Page("EditorPage");
        var preferences = state.Preferences;
        var size = PageControl<NumericUpDown>(panel, "EditorSize");
        CompactSteppers(size, 24); FitDigits(size, 24);
        size.Value = (decimal)Tereditor.Scintilla.ScintillaEditor.TextSize;
        size.ValueChanged += (_, _) =>
        {
            if (size.Value is null) return;
            Tereditor.Scintilla.ScintillaEditor.TextSize = (double)size.Value;
            preferences.CodeFontSize = Tereditor.Scintilla.ScintillaEditor.TextSize; Save();
        };
        var tab = PageControl<NumericUpDown>(panel, "EditorTabWidth");
        CompactSteppers(tab, 24); FitDigits(tab, 24);
        tab.Value = preferences.EditorTabWidth;
        tab.ValueChanged += (_, _) =>
        {
            if (tab.Value is { } width && (int)width != preferences.EditorTabWidth) Share(HostStateChange.Setting("editor-tab-width", ((int)width).ToString(CultureInfo.InvariantCulture)));
        };
        var numbers = PageControl<Switch>(panel, "EditorLineNumbers");
        numbers.IsChecked = preferences.EditorLineNumbers;
        AutomationProperties.SetName(numbers, "Show line numbers");
        numbers.CheckedChange += requested =>
        {
            if (requested == preferences.EditorLineNumbers) return;
            Share(HostStateChange.Setting("editor-line-numbers", Setting(requested)));
            numbers.IsChecked = preferences.EditorLineNumbers;
        };
        refreshers.Add(() => { tab.Value = preferences.EditorTabWidth; numbers.IsChecked = preferences.EditorLineNumbers; });
        EditorFontSettings(panel);
        var height = PageControl<NumericUpDown>(panel, "EditorLineHeight");
        CompactSteppers(height, 24); FitDigits(height, 24); height.Width += Math.Ceiling(height.FontSize * 0.62);
        decimal CurrentHeight() => (state.Current.Settings.EditorLineHeight is >= HostSettings.MinEditorLineHeight and <= HostSettings.MaxEditorLineHeight
            ? state.Current.Settings.EditorLineHeight : HostSettings.DefaultEditorLineHeight) / 10m;
        height.Value = CurrentHeight();
        AutomationProperties.SetName(height, "Line height");
        height.ValueChanged += (_, _) =>
        {
            if (height.Value is not { } value || value == CurrentHeight()) return;
            var tenths = (int)Math.Clamp(Math.Round(value * 10), HostSettings.MinEditorLineHeight, HostSettings.MaxEditorLineHeight);
            Share(HostStateChange.Setting("editor-line-height", tenths.ToString(CultureInfo.InvariantCulture)));
        };
        var indentWith = PageControl<ComboBox>(panel, "EditorIndentWith");
        indentWith.ItemsSource = new[] { "Spaces", "Tabs" };
        var syncingIndent = false;
        void IndentChoice()
        {
            syncingIndent = true;
            try { indentWith.SelectedIndex = state.Current.Settings.EditorIndentWithTabs ? 1 : 0; }
            finally { syncingIndent = false; }
        }
        IndentChoice();
        indentWith.SelectionChanged += (_, _) =>
        {
            if (syncingIndent || indentWith.SelectedIndex < 0 || (indentWith.SelectedIndex == 1) == state.Current.Settings.EditorIndentWithTabs) return;
            Share(HostStateChange.Setting("editor-indent-tabs", Setting(indentWith.SelectedIndex == 1)));
            // The selection follows the host, not the pick: put it back until the broadcast moves it.
            IndentChoice();
        };
        var detect = PageControl<Switch>(panel, "EditorDetectIndent");
        detect.IsChecked = state.Current.Settings.EditorDetectIndent;
        AutomationProperties.SetName(detect, "Detect indentation from the file");
        detect.CheckedChange += requested =>
        {
            if (requested == state.Current.Settings.EditorDetectIndent) return;
            Share(HostStateChange.Setting("editor-detect-indent", Setting(requested)));
            detect.IsChecked = state.Current.Settings.EditorDetectIndent;
        };
        var zoom = PageControl<CheckBox>(panel, "EditorZoomGestures");
        zoom.IsChecked = state.Current.Settings.EditorZoomGestures;
        zoom.IsCheckedChanged += (_, _) =>
        {
            var requested = zoom.IsChecked == true;
            if (requested == state.Current.Settings.EditorZoomGestures) return;
            Share(HostStateChange.Setting("editor-zoom-gestures", Setting(requested)));
            zoom.IsChecked = state.Current.Settings.EditorZoomGestures;
        };
        var editorWrap = PageControl<CheckBox>(panel, "EditorSoftWrap");
        var diffWrap = PageControl<CheckBox>(panel, "DiffSoftWrap");
        void WrapChoice(CheckBox box, string key, Func<HostSettings, bool> current)
        {
            box.IsEnabled = state.Supports(HostProtocol.SoftWrapSettings);
            box.IsChecked = current(state.Current.Settings);
            box.IsCheckedChanged += (_, _) =>
            {
                var requested = box.IsChecked == true;
                if (requested == current(state.Current.Settings)) return;
                Share(HostStateChange.Setting(key, Setting(requested)));
                box.IsChecked = current(state.Current.Settings);
            };
            refreshers.Add(() => { box.IsEnabled = state.Supports(HostProtocol.SoftWrapSettings); box.IsChecked = current(state.Current.Settings); });
        }
        WrapChoice(editorWrap, "editor-soft-wrap", settings => settings.EditorSoftWrap);
        WrapChoice(diffWrap, "diff-soft-wrap", settings => settings.DiffSoftWrap);
        refreshers.Add(() => { height.Value = CurrentHeight(); IndentChoice(); detect.IsChecked = state.Current.Settings.EditorDetectIndent; zoom.IsChecked = state.Current.Settings.EditorZoomGestures; });
        PageControl<ContentControl>(panel, "FileLineWidthHost").Content = LineWidthControl("File",
            "Wraps source files and diffs in the editor font.",
            () => preferences.FileLineWidth, () => preferences.FileLineWidthBounded);
        PageControl<ContentControl>(panel, "MarkdownLineWidthHost").Content = LineWidthControl("Markdown",
            "Wraps rendered Markdown and rendered diffs, measured in the reading font.",
            () => preferences.MarkdownLineWidth, () => preferences.MarkdownLineWidthBounded);
        return panel;
    }

    // An editable list of this device's monospace fonts: picking one, or typing a family and pressing Enter or leaving the
    // field, sends it; the bundled font is sent as empty. The field shows the host's family until its broadcast arrives.
    private void EditorFontSettings(Control panel)
    {
        var fonts = PageControl<ComboBox>(panel, "EditorFontFamily");
        var fallback = PageControl<TextBlock>(panel, "EditorFontFallback");
        string Current() => state.Current.Settings.EditorFontFamily is { Length: > 0 } family ? family : Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Bundled;
        string[] families = [Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Bundled];
        var syncing = false;
        void Show()
        {
            syncing = true;
            try
            {
                var current = Current();
                var listed = families.Contains(current, StringComparer.OrdinalIgnoreCase) ? families : [.. families, current];
                if (!ReferenceEquals(fonts.ItemsSource, listed) && !(fonts.ItemsSource is string[] shown && shown.SequenceEqual(listed))) fonts.ItemsSource = listed;
                fonts.SelectedItem = ((string[])fonts.ItemsSource!).First(item => item.Equals(current, StringComparison.OrdinalIgnoreCase));
                fonts.Text = current;
            }
            finally { syncing = false; }
            fallback.IsVisible = Tereditor.Plugins.UI.Kit.Editor.EditorFonts.FellBack;
            fallback.Text = $"“{state.Current.Settings.EditorFontFamily}” is not installed on this device; editors use {Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Bundled}.";
        }
        void Commit(string? family)
        {
            family = (family ?? "").Trim();
            if (family.Equals(Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Bundled, StringComparison.OrdinalIgnoreCase)) family = "";
            if (family.Length > HostSettings.MaxEditorFontFamilyLength || family == state.Current.Settings.EditorFontFamily) { Show(); return; }
            Share(HostStateChange.Setting("editor-font-family", family));
            Show();
        }
        Show();
        fonts.SelectionChanged += (_, _) => { if (!syncing && fonts.SelectedItem is string picked) Commit(picked); };
        // Tunnelling, so Enter and Escape reach the field before the combo box acts on them.
        fonts.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (fonts.IsDropDownOpen) return;
            if (e.Key == Key.Enter) { Commit(fonts.Text); e.Handled = true; }
            else if (e.Key == Key.Escape) { Show(); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        fonts.LostFocus += (_, _) => { if (!syncing && fonts.Text != Current()) Commit(fonts.Text); };
        refreshers.Add(Show);
        // Listing the installed fonts loads each face, so it runs off the UI thread; the list fills in when ready.
        ListFonts();
#pragma warning disable TDT001 // The page lists fonts; nothing awaits it, and it handles its own failures.
        async void ListFonts()
#pragma warning restore TDT001
        {
            try { families = [.. await Task.Run(Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Monospace)]; Show(); }
            catch (Exception failure) when (failure is not OutOfMemoryException) { Console.Error.WriteLine("Font list failed: " + failure.Message); }
        }
    }

    // A draft input committed by Enter or when it loses focus (an invalid draft then reverts); Escape reverts it.
    // Both the width and the toggle show the host's value until its broadcast confirms a change.
    private Control LineWidthControl(string kind, string description, Func<int> value, Func<bool> bounded)
    {
        var key = kind.ToLowerInvariant();
        void setValue(int width) => Share(HostStateChange.Setting(key + "-width", width.ToString(CultureInfo.InvariantCulture)));
        var control = Page("LineWidthControl");
        control.Name = kind + "LineWidthControl";
        PageControl<TextBlock>(control, "LineWidthTitle").Text = kind;
        PageControl<TextBlock>(control, "LineWidthDescription").Text = description;
        var input = PageControl<TextBox>(control, "LineWidthInput");
        var limit = PageControl<Switch>(control, "LineWidthBounded");
        input.Name = kind + "LineWidthInput"; limit.Name = kind + "LineWidthBounded";
        ToolTip.SetTip(input, "Enter a whole number from 40 to 240.");
        AutomationProperties.SetName(input, kind + " line width");
        AutomationProperties.SetName(limit, "Limit " + kind.ToLowerInvariant() + " lines to this width");
        string Current() => value().ToString(CultureInfo.InvariantCulture);
        int? Parsed() => input.Text is { Length: > 0 and <= 3 } text && text.All(char.IsAsciiDigit) &&
            int.Parse(text, CultureInfo.InvariantCulture) is var number && LineWidths.IsValid(number) ? number : null;
        void Validate()
        {
            var parsed = Parsed();
            input.Classes.Set("invalid", parsed is null);
        }
        void Commit()
        {
            if (Parsed() is not { } parsed || parsed == value()) return;
            setValue(parsed); Validate();
        }
        input.Text = Current();
        input.TextChanged += (_, _) => Validate();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { input.Text = Current(); e.Handled = true; }
            else if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
        };
        input.LostFocus += (_, _) => { Commit(); if (Parsed() is null) input.Text = Current(); Validate(); };
        limit.IsChecked = bounded();
        input.IsEnabled = bounded();
        limit.CheckedChange += requested =>
        {
            if (requested == bounded()) return;
            Share(HostStateChange.Setting(key + "-bounded", Setting(requested)));
            limit.IsChecked = bounded(); input.IsEnabled = bounded();
        };
        // A broadcast updates the controls in place: an untouched input follows the host, an edited draft is kept.
        var shown = Current();
        refreshers.Add(() =>
        {
            if (input.Text == shown) input.Text = Current();
            shown = Current();
            limit.IsChecked = bounded(); input.IsEnabled = bounded();
            Validate();
        });
        Validate();
        return control;
    }

    private Control LayoutSettings()
    {
        var panel = Page("LayoutPage");
        var limits = PageControl<StackPanel>(panel, "GroupLimits");
        limits.Children.Add(Limit("side", layout.State.SideLimit, value => layout.Geometry(state => state.SideLimit = value)));
        var directions = PageControl<StackPanel>(panel, "PaneDirections");
        var directionDetail = PageControl<TextBlock>(panel, "PaneDirectionDetail");
        directionDetail.Text = "What a new pair looks like when two tabs are first shown together, from a tab's menu. A tab joining an existing group follows that group.";
        void RenderTabs()
        {
            directions.Children.Clear();
            foreach (var (direction, label) in new[] { ("horizontal", "Columns"), ("vertical", "Rows") })
            {
                var active = state.Preferences.DefaultPaneDirection == direction;
                var choice = new Button
                {
                    Name = "DefaultPane_" + direction,
                    Content = label,
                    Padding = new Thickness(12, 4),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    BorderBrush = active ? Ui.PrimaryMuted : Ui.BorderBrush,
                    Background = active ? Ui.PrimarySubtle : Avalonia.Media.Brushes.Transparent,
                    Foreground = active ? Ui.TextBrush : Ui.Muted
                };
                choice.Click += (_, _) => { state.Preferences.DefaultPaneDirection = direction; Save(); RenderTabs(); };
                directions.Children.Add(choice);
            }
        }
        RenderTabs();
        // The phone layout has no strip, so it does not offer the switch either.
        foreach (var name in new[] { "GlobalTabsHeading", "GlobalTabsDetail", "GlobalTabsRow" }) PageControl<Control>(panel, name).IsVisible = !window.Workbench.Compact;
        var global = PageControl<Switch>(panel, "GlobalTabsEnabled");
        global.IsChecked = state.Current.Settings.GlobalTabs;
        global.IsEnabled = state.Supports(HostProtocol.GlobalTabs);
        // The window asks before it closes open tabs; the switch follows the setting when the user keeps them.
        async Task SetGlobalTabs(bool on) { if (!await window.SetGlobalTabsAsync(on)) global.IsChecked = state.Current.Settings.GlobalTabs; }
        global.CheckedChange += on => _ = SetGlobalTabs(on);
        var preview = PageControl<CheckBox>(panel, "PreviewTabs");
        preview.IsChecked = state.Preferences.PreviewTabs;
        preview.IsCheckedChanged += (_, _) => { state.Preferences.PreviewTabs = preview.IsChecked == true; Save(); };
        return panel;
    }

    // Small-number fields are as wide as the digits of their maximum (at least two) plus the two steppers, the
    // content padding and the border, and sit on the row's right edge; big-value fields do not call this.
    internal static double DigitFieldWidth(NumericUpDown input, double stepper)
    {
        var digits = Math.Max(2, Math.Abs(input.Maximum).ToString("0", CultureInfo.InvariantCulture).Length);
        return Math.Ceiling(digits * input.FontSize * 0.62 + 10 + input.Padding.Left + input.Padding.Right + 2 * stepper + 2);
    }

    // The digits keep a text box's side padding, set here because the width is computed before the page is styled;
    // the kit styles centre them vertically, so no vertical padding squeezes a fixed-height box.
    internal static void FitDigits(NumericUpDown input, double stepper)
    {
        if (Application.Current?.TryFindResource("TextControlThemePadding", out var padding) == true && padding is Thickness text) input.Padding = new Thickness(text.Left, 0, text.Right, 0);
        input.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        input.Width = DigitFieldWidth(input, stepper);
    }

    // The spinner's template draws its own large chevrons; small muted ones of the app's icon set replace them.
    internal static void CompactSteppers(NumericUpDown input, double width)
    {
        input.TemplateApplied += (_, outer) =>
        {
            if (outer.NameScope.Find<ButtonSpinner>("PART_Spinner") is not { } spinner) return;
            spinner.TemplateApplied += (_, inner) =>
            {
                foreach (var (name, up) in new[] { ("PART_IncreaseButton", true), ("PART_DecreaseButton", false) })
                    if (inner.NameScope.Find<RepeatButton>(name) is { } step)
                    {
                        step.Width = width; step.MinWidth = 0; step.Padding = new Thickness(0);
                        var icon = Ui.Icon("arrowDown", Ui.Muted, 10);
                        if (up) icon.RenderTransform = new RotateTransform(180);
                        step.Content = icon;
                    }
            };
        };
    }

    private Control Limit(string region, int value, Action<int> change)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(Ui.Text(window.HasUnifiedChrome ? "Right side groups" : "Side groups", size: 12));
        var input = new NumericUpDown
        {
            Name = "GroupLimit_" + region,
            Minimum = 1,
            Maximum = 32,
            Value = value,
            Height = 28,
            MinHeight = 28,
            FontSize = 13,
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4)
        };
        // A setting that rarely changes: the steppers stay small and muted, lighting only on hover. The spinner's
        // template sizes its buttons itself, so they are narrowed once it exists, leaving room for the digits.
        CompactSteppers(input, 22); FitDigits(input, 22);
        AutomationProperties.SetName(input, "Maximum " + region + " groups");
        var save = Ui.Button("Save", () =>
        {
            if (input.Value is not decimal next || next != decimal.Truncate(next) || next is < 1 or > 32) return;
            change((int)next); value = (int)next; Save(); ShowSection(section);
        });
        save.Name = "SaveGroupLimit_" + region;
        AutomationProperties.SetName(save, "Save " + region + " group limit");
        save.IsEnabled = false;
        input.ValueChanged += (_, _) => save.IsEnabled = input.Value is decimal next && next == decimal.Truncate(next) && next is >= 1 and <= 32 && next != value;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(input); row.Children.Add(save); panel.Children.Add(row); return panel;
    }

    private Control ProjectSettings()
    {
        var panel = Page("ProjectsPage");
        var group = PageControl<CheckBox>(panel, "GroupWorkspacesUnderCreator");
        group.IsChecked = state.Preferences.GroupsUnderCreator;
        group.IsCheckedChanged += (_, _) =>
        {
            var requested = group.IsChecked == true;
            if (requested == state.Preferences.GroupsUnderCreator) return;
            if (state.Preferences.HostGroupWorkspacesUnderCreator is not null)
            {
                // The host holds the value: every client takes it from the broadcast, and the box shows the host's answer meanwhile.
                Share(HostStateChange.Setting("group-workspaces-under-creator", Setting(requested)));
                group.IsChecked = state.Preferences.GroupsUnderCreator;
                return;
            }
            // A host below protocol 25 keeps none, so the choice stays this app's own.
            state.Preferences.GroupWorkspacesUnderCreator = requested;
            Save();
            foreach (var open in window.Workbench.Windows) open.ApplyTabLayout();
        };
        var recent = PageControl<StackPanel>(panel, "RecentProjects");
        foreach (var path in state.Current.Projects)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Ui.Place(row, Ui.Text(path, size: 12));
            Ui.Place(row, Ui.IconButton("close", "Remove from open projects", () => Share(HostStateChange.ForgetProject(path))), 0, 1);
            recent.Children.Add(row);
        }
        return panel;
    }

    private Control TerminalSettings()
    {
        var panel = Page("TerminalPage");
        // Metal is available only on macOS.
        PageControl<StackPanel>(panel, "TerminalRendererSection").IsVisible = OperatingSystem.IsMacOS();
        var choices = PageControl<StackPanel>(panel, "TerminalRendererChoices");
        foreach (var (renderer, label, description) in new[]
        {
            (Terminal.TerminalRenderers.Texture, "Metal", "Ghostty’s Metal output composed with the workbench, supporting its overlays and clipping. May use more RAM."),
            (Terminal.TerminalRenderers.Skia, "Skia", "Draw terminal text with the workbench. Use when Metal is unavailable.")
        })
            choices.Children.Add(Choice("TerminalRenderer_" + renderer, label, description, state.Preferences.TerminalRenderer == renderer, () =>
            {
                if (state.Preferences.TerminalRenderer == renderer) return;
                state.Preferences.TerminalRenderer = renderer;
                Save();
                foreach (var open in window.Workbench.Windows) open.RestartTerminals();
                ShowSection(section);
            }));
        // Host state: the selection follows the host's broadcast, never the click.
        var replay = PageControl<ComboBox>(panel, "TerminalReplaySize");
        var replayDescription = PageControl<TextBlock>(panel, "TerminalReplayDescription");
        (int Kb, string Label, string Description)[] replaySizes =
        [
            (0, "Off", "A terminal you come back to starts with an empty screen. Its shell keeps running."),
            (16, "16 KB", "About one screen of output."),
            (HostSettings.DefaultTerminalReplayKb, "64 KB", "One screen and some scrollback (default)."),
            (256, "256 KB", "Long scrollback. Each terminal uses more memory."),
            (HostSettings.MaxTerminalReplayKb, "1 MB", "The most that can be kept.")
        ];
        // The host takes any size in its range: one outside this list gets an item of its own, so the box is never blank.
        // A changed size rebuilds the page.
        var stored = state.Current.Settings.TerminalReplayKb;
        if (replaySizes.All(size => size.Kb != stored))
            replaySizes = [.. replaySizes.Append((Kb: stored, Label: stored.ToString(CultureInfo.InvariantCulture) + " KB", Description: "A custom size.")).OrderBy(size => size.Kb)];
        replay.ItemsSource = replaySizes.Select(size => size.Label).ToArray();
        void ShowReplay()
        {
            var index = Array.FindIndex(replaySizes, size => size.Kb == state.Current.Settings.TerminalReplayKb);
            if (index < 0) return;
            replay.SelectedIndex = index;
            replayDescription.Text = replaySizes[index].Description;
        }
        ShowReplay();
        replay.SelectionChanged += (_, _) =>
        {
            if (replay.SelectedIndex < 0 || replaySizes[replay.SelectedIndex].Kb == state.Current.Settings.TerminalReplayKb) return;
            Share(HostStateChange.Setting("terminal-replay", replaySizes[replay.SelectedIndex].Kb.ToString(CultureInfo.InvariantCulture)));
            // The selection follows the host, not the pick: put it back until the broadcast moves it.
            ShowReplay();
        };
        refreshers.Add(ShowReplay);
        // Host state: the switch and boxes follow the host's broadcast, never the click.
        var programs = PageControl<Switch>(panel, "TerminalNotificationsEnabled");
        programs.IsChecked = state.Current.Settings.TerminalNotificationsEnabled;
        programs.CheckedChange += on =>
        {
            Share(HostStateChange.Setting("terminal-notifications", on ? "true" : "false"));
            if (on) window.Workbench.Notifier?.RequestPermission();
        };
        refreshers.Add(() => programs.IsChecked = state.Current.Settings.TerminalNotificationsEnabled);
        PageControl<Border>(panel, "TerminalOptionAsAltRow").IsVisible = OperatingSystem.IsMacOS();
        var optionAsAlt = PageControl<Switch>(panel, "TerminalOptionAsAlt");
        optionAsAlt.IsChecked = state.Current.Settings.TerminalOptionAsAlt;
        optionAsAlt.CheckedChange += on => Share(HostStateChange.Setting("terminal-option-as-alt", on ? "true" : "false"));
        refreshers.Add(() => optionAsAlt.IsChecked = state.Current.Settings.TerminalOptionAsAlt);
        foreach (var (feature, name) in new[] { ("title", "BellTitle"), ("attention", "BellAttention"), ("system", "BellSystem") })
        {
            var box = PageControl<CheckBox>(panel, name);
            box.IsChecked = state.Current.Settings.Bell(feature);
            box.IsCheckedChanged += (_, _) =>
            {
                var features = HostSettings.BellFeatureNames.Where(other => other == feature ? box.IsChecked == true : state.Current.Settings.Bell(other)).ToArray();
                var value = features.Length == 0 ? "none" : string.Join(",", features);
                if (value != state.Current.Settings.BellFeatures) Share(HostStateChange.Setting("bell-features", value));
            };
            refreshers.Add(() => box.IsChecked = state.Current.Settings.Bell(feature));
        }
        var exit = PageControl<StackPanel>(panel, "TerminalExitChoices");
        var keep = state.Current.Settings.TerminalKeepAfterExit;
        foreach (var (value, name, label, description) in new[]
        {
            (false, "Close", "Close the tab (like Ghostty)", "The tab closes as soon as its shell exits (default)"),
            (true, "Keep", "Keep the tab with an exit notice", "The tab stays with its final output and exit code until you close it")
        })
            exit.Children.Add(Choice("TerminalExit_" + name, label, description, keep == value, () =>
            {
                if (state.Current.Settings.TerminalKeepAfterExit != value) Share(HostStateChange.Setting("terminal-keep-after-exit", value ? "true" : "false"));
            }));
        var undo = PageControl<StackPanel>(panel, "TerminalUndoCloseChoices");
        var undoSeconds = state.Current.Settings.TerminalUndoCloseSeconds;
        foreach (var (seconds, label, description) in new[]
        {
            (0, "Off", "Closing a tab is final and ends its process at once"),
            (HostSettings.DefaultTerminalUndoCloseSeconds, "5 seconds", "As Ghostty does (default)"),
            (15, "15 seconds", "More time to change your mind"),
            (60, "1 minute", "A closed terminal keeps running for a minute")
        })
            undo.Children.Add(Choice("TerminalUndoClose_" + seconds, label, description, undoSeconds == seconds, () =>
            {
                if (state.Current.Settings.TerminalUndoCloseSeconds != seconds)
                    Share(HostStateChange.Setting("terminal-undo-close", seconds.ToString(CultureInfo.InvariantCulture)));
            }));
        var integration = PageControl<Switch>(panel, "ShellIntegrationEnabled");
        integration.IsChecked = state.Current.Settings.ShellIntegrationEnabled;
        integration.IsEnabled = state.Supports(HostProtocol.ShellIntegration);
        integration.CheckedChange += on => Share(HostStateChange.Setting("shell-integration", on ? "true" : "false"));
        // Secure Event Input exists only on macOS; elsewhere the section is hidden.
        PageControl<StackPanel>(panel, "TerminalSecureInputSection").IsVisible = Terminal.SecureInput.Shared.Supported;
        var secure = PageControl<Switch>(panel, "TerminalSecureInput");
        secure.IsChecked = state.Preferences.SecureInputForPasswords;
        secure.CheckedChange += on =>
        {
            if (state.Preferences.SecureInputForPasswords == on) return;
            state.Preferences.SecureInputForPasswords = on;
            Save();
            Terminal.SecureInput.Shared.Automatic = on;
            foreach (var open in window.Workbench.Windows) open.UpdateSecureInput();
        };
        return panel;
    }

    /// <summary>About, with the way back into the first-run guide on every platform, including those without a Help menu.</summary>
    private Control AboutPage()
    {
        var page = new StackPanel { Margin = new(24), Spacing = 24 };
        page.Children.Add(new AboutFields());
        var guide = Ui.Button("Open the setup guide", window.ShowOnboarding, "rocket");
        guide.Name = "AboutSetupGuide";
        guide.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        page.Children.Add(guide);
        return page;
    }

    private Control NotificationSettings()
    {
        var panel = Page("NotificationsPage");
        var notifier = window.Workbench.Notifier;
        // Host state: the switch follows the host's broadcast, never the click.
        var enabled = PageControl<Switch>(panel, "NotificationsEnabled");
        enabled.IsChecked = state.Current.Settings.NotificationsEnabled;
        enabled.CheckedChange += on =>
        {
            Share(HostStateChange.Setting("notifications", on ? "true" : "false"));
            // Turning it on is the user's gesture: the system asks for permission now, not at the first notification.
            if (on) notifier?.RequestPermission();
        };
        refreshers.Add(() => enabled.IsChecked = state.Current.Settings.NotificationsEnabled);
        PageControl<TextBlock>(panel, "NotificationsChannel").Text = notifier is null
            ? "Desktop notifications are not available on this platform."
            : "Your operating system delivers these notifications; allow or silence tereditor in its notification settings.";
        return panel;
    }
}