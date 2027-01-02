using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.UI.Docking;
using Tereditor.UI.Panels;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow : Window, IDialogOwner
{
    private readonly WorkspaceSessions sessions;
    // The shown workspace's own session. It changes with workspaceRoot, in the same synchronous step, so it is read on the UI
    // thread only: work that goes to the pool takes it first. What a user prepares for a workspace and confirms later keeps its
    // ActionTarget instead of reading this again.
    private IProjectServices host
    {
        get
        {
            VerifyAccess();
            return sessions.Current;
        }
    }
    private readonly Workbench workbench;
    private readonly ProfileStore profile;
    private readonly WindowProfile slot;
    private readonly SharedState state;
    private readonly string initialRoot;
    private readonly bool remote;
    private readonly Terminal.TerminalFactory terminals;
    // Each window is one terminal client: a session is held by one of them, and taken over only when asked.
    private readonly string terminalClient = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource lifetime = new();
    // The window's switch: a newer one cancels it, so an abandoned target neither delays the next nor replaces it.
    private readonly LatestRequest switching = new();
    private readonly Dictionary<string, Control> toolContent = [];
    private readonly Dictionary<string, Control> documentContent = [];
    private readonly Dictionary<string, FileDocument> documents = [];
    private readonly TextBlock projectLabel;
    private readonly TextBlock branchLabel;
    private readonly Control branchIcon;
    private readonly TextBlock status;
    private readonly ContentControl statusIcon;
    private readonly TextBlock errorText;
    private readonly DockSurface surface;
    private readonly bool unified;
    /// <summary>Whether this window has no top bar (see <see cref="Tereditor.UI.UnifiedChrome"/>); a phone-sized workbench keeps its own pages.</summary>
    internal bool HasUnifiedChrome => unified;
    private ContextMenu viewMenu = new() { Placement = PlacementMode.Pointer };
    /// <summary>The View menu as the header's context menu opens it.</summary>
    internal ContextMenu ViewMenu => viewMenu;
    internal bool RequestClose()
    {
        if (!ClosesGlobalTab()) return surface.RequestClose();
        _ = CloseGlobalTabAsync(activeGlobal!);
        return true;
    }

    /// <summary>Whether Settings or a dialog holds the window: the commands behind it (Close Tab, the menus' key equivalents) stay out of reach.</summary>
    internal bool ModalOpen => openSettings is not null || dialogsOpen > 0;

    /// <summary>Selects the nth document tab (1 to 9), or the next or previous one by <paramref name="step"/>, of the center group, or of the global tabs while one shows.</summary>
    internal bool SelectTab(int number = 0, int step = 0) => activeGlobal is null ? surface.SelectTab(number, step) : SelectGlobalTab(number, step);
    private readonly Grid root;
    private long projectRequest;
    private bool switchingWorkspace;
    private string projectRoot = "";
    private string workspaceRoot = "";
    private GitSnapshot git = new(false, "", [], [], []);
    public LayoutSession Layout { get; }
    public AppCommands Commands => workbench.Commands;
    public bool WorkspaceMounted { get; private set; }
    public string WorkspaceRoot => workspaceRoot;
    public Preferences Preferences => state.Preferences;
    public Workbench Workbench => workbench;
    public WindowProfile Slot => slot;
    internal IProjectServices Host => host;
    internal void DisposeSessions() => sessions.Dispose();

    // Where an action goes, fixed when the user starts it: the workspace, that workspace's session and its removal.
    private readonly record struct ActionTarget(string Workspace, IProjectServices Host, CancellationToken Removed);
    private ActionTarget Target() => new(workspaceRoot, host, sessions.Removal(workspaceRoot));

    /// <summary>
    /// A standalone window with its own workbench over the profile's local host state; it restores the profile's first
    /// window. A host that registers workspaces passes the store it writes to, or the rail never hears of them.
    /// </summary>
    public WorkbenchWindow(IProjectServices host, string rootPath, ProfileStore profile, Terminal.TerminalFactory terminals, bool remote = false,
        Host.Core.HostStateStore? state = null, ITerminalCatalogService? terminalTabs = null, bool compact = false)
        : this(Standalone(profile, terminals, remote, state, terminalTabs, compact), host, profile.Data.Windows[0], rootPath) => workbench.Attach(this);

    // As the app's own host does, a standalone window's host runs the builtin plugins in process.
    private static Workbench Standalone(ProfileStore profile, Terminal.TerminalFactory terminals, bool remote, Host.Core.HostStateStore? state,
        ITerminalCatalogService? terminalTabs, bool compact)
    {
        var store = state ?? profile.OpenState();
        var plugins = new Host.Core.Plugins.PluginRuntime(new() { StateDirectory = null, State = store });
        plugins.Start();
        return new(profile, new SharedState(new Host.Client.LocalStateAdapter(store), profile.Data.Preferences, store.Current), terminals, remote, null,
            new Host.Client.LocalPluginAdapter(plugins), terminalTabs)
        { OwnedHost = plugins, Compact = compact, Touch = compact };
    }

    // Compiled XAML never uses the runtime loader; this public constructor only makes Avalonia register the view (AVLN3001).
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Obsolete("Construct WorkbenchWindow with its arguments.", true)]
    public WorkbenchWindow() => throw new System.NotSupportedException("WorkbenchWindow needs its constructor arguments.");

    internal WorkbenchWindow(Workbench workbench, IProjectServices host, WindowProfile slot, string rootPath)
    {
        StartupPhases.Mark("window-constructor-entered");
        unified = UnifiedChrome.Enabled && !workbench.Compact;
        this.workbench = workbench; sessions = new(host, workbench.WindowSessions); this.slot = slot; profile = workbench.Profile; state = workbench.State;
        initialRoot = rootPath; remote = workbench.Remote; terminals = workbench.Terminals;
        FontSize = Ui.FontSize;
        AvaloniaXamlLoader.Load(this);
        StartupPhases.Mark("window-xaml-loaded");
        root = this.FindControl<Grid>("WorkbenchRoot")!;
        projectLabel = this.FindControl<TextBlock>("ProjectLabel")!;
        branchLabel = this.FindControl<TextBlock>("BranchLabel")!;
        status = this.FindControl<TextBlock>("ConnectionStatus")!;
        statusIcon = this.FindControl<ContentControl>("ConnectionIcon")!;
        errorText = this.FindControl<TextBlock>("WorkspaceError")!;
        branchIcon = Ui.Icon("gitBranch", Ui.Muted, 14);
        this.FindControl<ContentControl>("BranchIcon")!.Content = branchIcon;
        // The Host block's marks wear muted glyphs like the other fields, one per state; the Tag names the glyph for checks.
        var listeningIcon = this.FindControl<ContentControl>("HostListeningIcon")!;
        listeningIcon.Content = Ui.Icon("radioTower", Ui.Muted, 14);
        listeningIcon.Tag = "radioTower";
        status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty || e.Property == IsVisibleProperty) ShowConnectionIcon(); };
        ShowConnectionIcon();
        WireBranchList();
        WireHeader();
        Layout = new(slot.Layout, unified);
        Layout.SetGitAvailable(false);
        Layout.Navigating += group => AdvanceNavigation(group);
        Layout.Focused += () => { slot.Layout = Layout.State; SaveProfile(); };
        Layout.Changed += () => { slot.Layout = Layout.State; SaveProfile(); TrackTerminalTabs(); PruneDocuments(); };
        Layout.Changed += UpdateActiveChangeRows;
        Layout.SelectionChanged += _ => UpdateActiveChangeRows();
        Layout.Focused += UpdateActiveChangeRows;
        surface = new DockSurface(Layout, RenderContent, build: false) { NewTerminals = workbench.HasTerminals, CloseAlwaysShown = workbench.Touch, ExplicitProjectTabOpen = workbench.Touch, NestedHoverEnabled = !OperatingSystem.IsAndroid(), NestedTrailingInset = RailDotInset };
        surface.DragOut = (tab, trigger, claim) => _ = DragTabOutAsync(tab, trigger, claim);
        if (workbench.Compact) WireDrawers();
        if (unified) WireUnifiedChrome();
        AttachButtons = OperatingSystem.IsAndroid() || workbench.Compact;
        WireSharedAttachments();
        WireCenterTabs();
        StartupPhases.Mark("window-dock-built");
        Ui.Place(root, surface, 1);
        WireGestureNotification();
        WireNavigation();
        WireEditorLifetime();
        WireHostSync();
        WireProjectReveal();
        WireTerminalCatalog();
        WireUndoClose();
        WirePlugins();
        WireGlobalTabs();
        ApplyAppearance(); appearanceFontSize = Preferences.FontSize;
        ActualThemeVariantChanged += (_, _) => ApplyTheme();
        Opened += async (_, _) => { StartupPhases.Mark("window-opened"); KeepOnScreen(); MacWindowChrome.Apply(this); MacDockIcon.Apply(); await StartAsync(); };
        Activated += (_, _) => { if (WorkspaceMounted) { RefreshProjectWorkspaces(); MarkShownWorkspaceRead(); VerifyRepository(); ForgePaneControl?.Nudge(); } };
        Closed += (_, _) =>
        {
            RememberGitSelection(); RememberFilesTree(); lifetime.Cancel(); StopWatching(); profile.Save();
            ClearDocumentContent(); ClearRetainedTools();
            // Nothing app-wide may still point at a closed window: one that stays reachable stays subscribed to the application's
            // resources, and every theme change then walks its whole tree.
            // Settings left open unsubscribes from app-wide events only when it closes; open, it would keep this window alive.
            openSettings?.Close();
        };
        // App zoom chords win over whatever has focus, a terminal included: on the way down, before a renderer encodes them.
        AddHandler(KeyDownEvent, (_, e) => { if (RunZoomShortcut(e)) e.Handled = true; }, RoutingStrategies.Tunnel);
        // Settings in the overlay is modal: the workbench commands behind it stay out of reach.
        AddHandler(KeyDownEvent, (_, e) => { if (openSettings is null && dialogsOpen == 0 && (workbench.Commands.KeyDown(this, e) || RunTabShortcut(e))) e.Handled = true; }, RoutingStrategies.Tunnel);
        // A Command chord bound to an app command wins over a terminal: on the way down, before a renderer encodes it. Ctrl chords stay the
        // shell's, but Ctrl+Shift ones are the app's off macOS, as in other terminal apps. Copy and paste stay the terminal's own.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            var command = e.KeyModifiers.HasFlag(KeyModifiers.Meta) || ActiveKeymap.Platform != KeymapPlatform.Mac && !ActiveKeymap.Recording &&
                e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key is not (Key.C or Key.V);
            if (command && e.Source is Visual source && source.FindAncestorOfType<Terminal.TerminalView>(true) is not null &&
                dialogsOpen == 0 && (openSettings is null || WindowShortcuts.Settings.Matches(e)) && RunShortcut(e)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => workbench.Commands.KeyUp(e), RoutingStrategies.Tunnel);
        Deactivated += (_, _) => workbench.Commands.Deactivated();
        Activated += (_, _) => { if (toolContent.ContainsKey(DockState.ReviewTool)) RequestBranchStatus(true, force: true); };
        // A bell is seen once its terminal is on screen in an active window.
        Activated += (_, _) =>
        {
            foreach (var content in documentContent.Values)
                if (content is Terminal.TerminalView { IsEffectivelyVisible: true } view && TopLevel.GetTopLevel(view) == this) workbench.Signals.ClearBell(view.Launch.SessionId);
        };
        AddHandler(KeyDownEvent, (_, e) => { if (dialogsOpen == 0 && (openSettings is null || WindowShortcuts.Settings.Matches(e)) && RunShortcut(e)) e.Handled = true; }, RoutingStrategies.Bubble);
    }

    /// <summary>The command behind each window chord; <see cref="WindowShortcuts"/> owns the chords.</summary>
    private (WindowShortcut Shortcut, Func<bool> Enabled, Action Run)[] ShortcutCommands() =>
    [
        (WindowShortcuts.OpenProject, () => true, () => _ = PickProjectAsync()),
        (WindowShortcuts.NewFile, () => WorkspaceMounted, () => _ = NewUntitledAsync()),
        (WindowShortcuts.NewWindow, () => true, () => NewWindow()),
        (WindowShortcuts.SearchWorkspace, () => WorkspaceMounted && !atHome, () => _ = SearchWorkspaceAsync()),
        (WindowShortcuts.GoToFile, () => WorkspaceMounted && !atHome && state.Supports(HostProtocol.FileNameSearch), GoToFile),
        (WindowShortcuts.NewWorkspace, () => true, () => _ = CreateWorkspaceDialogAsync()),
        (WindowShortcuts.Settings, () => true, ShowSettings),
        (WindowShortcuts.ToggleLeft, () => true, surface.ToggleLeft),
        (WindowShortcuts.ToggleRight, () => true, () => Layout.Visible("right", !Layout.State.RightVisible)),
        (WindowShortcuts.ZoomIn, () => true, () => Zoom(1)),
        (WindowShortcuts.ZoomOut, () => true, () => Zoom(-1)),
        (WindowShortcuts.ZoomReset, () => true, () => Zoom(0)),
        (WindowShortcuts.Refresh, () => true, () => _ = RefreshAsync()),
        (WindowShortcuts.Back, () => true, () => _ = GoBackAsync()),
        (WindowShortcuts.Forward, () => true, () => _ = GoForwardAsync()),
        // A text box or editor keeps its own undo; off macOS a terminal keeps Ctrl+Z for its shell.
        (WindowShortcuts.UndoClose, () => CanUndoClose() && UndoCloseAllowed(), () => UndoClose()),
        (WindowShortcuts.RedoClose, () => CanRedoClose() && UndoCloseAllowed(), RedoClose),
        // Only a focused chat takes it: an editor handles its own Mod+F before the chord reaches the window, and elsewhere it goes unused.
        (WindowShortcuts.FindInChat, () => FindScopes.Focused(this) is not null, () => FindScopes.Focused(this)?.OpenFind()),
        // Tab chords also run on the way down (see RunTabShortcut), so an editor or terminal that has focus never sees them.
        (WindowShortcuts.NextTab, () => true, () => SelectTab(step: 1)),
        (WindowShortcuts.PreviousTab, () => true, () => SelectTab(step: -1)),
        .. WindowShortcuts.GoToTab.Select((shortcut, index) => (shortcut, (Func<bool>)(() => true), (Action)(() => SelectTab(number: index + 1)))),
        (WindowShortcuts.KeyboardShortcuts, () => true, () => ShowSettings("Keymap")),
    ];

    /// <summary>The first chord in <see cref="WindowShortcuts.All"/> order that matches and is enabled.</summary>
    internal WindowShortcut? ShortcutFor(KeyEventArgs e)
    {
        pressedKey = e;
        try { return ShortcutCommands().FirstOrDefault(entry => entry.Shortcut.Matches(e) && entry.Enabled()).Shortcut; }
        finally { pressedKey = null; }
    }

    // The key being matched, for a command whose enabled test depends on which of its chords was pressed.
    private KeyEventArgs? pressedKey;

    /// <summary>Whether a window chord's command applies now, for a menu item that mirrors it.</summary>
    internal bool CanRun(WindowShortcut shortcut) => ShortcutCommands().Any(entry => entry.Shortcut == shortcut && entry.Enabled());

    /// <summary>Runs a window chord's command as its key press would, for a menu item that mirrors it.</summary>
    internal void Run(WindowShortcut shortcut)
    {
        foreach (var entry in ShortcutCommands())
            if (entry.Shortcut == shortcut && entry.Enabled()) { entry.Run(); return; }
    }

    /// <summary>
    /// Ctrl+Tab, Cmd+number and their kin, on the way down: a code editor takes Tab for itself and a terminal sends the keys to its shell,
    /// so these chords must be seen before either. They go to the center group's tabs whichever pane has focus.
    /// </summary>
    private bool RunTabShortcut(KeyEventArgs e)
    {
        if (ActiveKeymap.Recording) return false;
        // A chord with no tab to go to (one tab only, a number past the last) is left alone, so a shell or an editor still gets the key.
        if (WindowShortcuts.NextTab.Matches(e)) return SelectTab(step: 1);
        if (WindowShortcuts.PreviousTab.Matches(e)) return SelectTab(step: -1);
        for (var number = 1; number <= WindowShortcuts.GoToTab.Count; number++)
            if (WindowShortcuts.GoToTab[number - 1].Matches(e)) return SelectTab(number: number);
        return false;
    }

    private bool RunZoomShortcut(KeyEventArgs e)
    {
        // A chat zooms itself: while one has focus the page-zoom chords are its own.
        if (ZoomChords.FocusOwned(this) || ActiveKeymap.Recording) return false;
        foreach (var entry in ShortcutCommands())
            if (entry.Shortcut == WindowShortcuts.ZoomIn || entry.Shortcut == WindowShortcuts.ZoomOut || entry.Shortcut == WindowShortcuts.ZoomReset)
                if (entry.Shortcut.Matches(e) && entry.Enabled()) { entry.Run(); return true; }
        return false;
    }

    private bool RunShortcut(KeyEventArgs e)
    {
        pressedKey = e;
        try
        {
            foreach (var entry in ShortcutCommands())
                if (entry.Shortcut.Matches(e) && entry.Enabled()) { pressedKey = null; entry.Run(); return true; }
        }
        finally { pressedKey = null; }
        return RunPluginShortcut(e);
    }

    /// <summary>A chord a plugin's keymap action owns, after the built-in commands: the first enabled match runs; a throwing action is logged, not fatal.</summary>
    private bool RunPluginShortcut(KeyEventArgs e)
    {
        if (ActiveKeymap.Recording) return false;
        var registry = workbench.PluginRegistry;
        foreach (var row in registry.KeymapActions)
        {
            if (!registry.Active.Contains(row.PluginId) || !ActiveKeymap.Matches(Tereditor.Host.Abstractions.KeymapActions.PluginActionId(row.PluginId, row.Value.Id), e)) continue;
            if (row.Value.Enabled is { } enabled && !enabled()) continue;
            try { row.Value.Run(); }
            catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine($"Plugin {row.PluginId} keymap action {row.Value.Id} failed: {error.Message}"); }
            return true;
        }
        return false;
    }

    internal void ShowQuitHint(QuitHint hint)
    {
        var overlay = this.FindControl<Border>("QuitHintOverlay")!;
        overlay.IsVisible = hint != QuitHint.Hidden;
        var key = OperatingSystem.IsMacOS() ? "Command-Q" : "Ctrl+Q";
        var message = hint switch
        {
            QuitHint.Armed => $"Press {key} again or hold to quit",
            QuitHint.Release => "Release to quit",
            QuitHint.Quitting => "Quitting",
            _ => ""
        };
        this.FindControl<TextBlock>("QuitHintMessage")!.Text = message;
        AutomationProperties.SetName(overlay, hint == QuitHint.Armed ? $"Hold {key} to quit" : message);
    }

    // The caller's token is a switch's, which ends with the window too; without one the window's lifetime bounds the wait.
    private async Task RenderSwitchAsync(CancellationToken abandoned = default)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestAnimationFrame(_ => Dispatcher.UIThread.Post(() => rendered.TrySetResult(), DispatcherPriority.Background));
        try { await rendered.Task.WaitAsync(abandoned.CanBeCanceled ? abandoned : lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }


    private void WireHeader()
    {
        var header = this.FindControl<Grid>("MainHeader")!;
        header.LayoutUpdated += (_, _) => { ApplyHeaderScale(); ReportCaption(); };
        ApplyChromeZoom();
        InterfaceZoom.Changed += ApplyChromeZoom;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) ApplyChromeZoom(); };
        WirePinchZoom();
        Closed += (_, _) => InterfaceZoom.Changed -= ApplyChromeZoom;
        Closed += (_, _) => Ui.ThemeChanged -= ReportCaptionTheme;
        // The View menu belongs to the header's own space: a right-click on a button inside it (pickers, plugin items, Settings)
        // opens nothing, unless that control carries a menu of its own. Registered before the menu so it runs first.
        SuppressButtonMenus(header);
        header.ContextMenu = NewViewMenu();
        if (!unified) viewMenu = header.ContextMenu;
        WireLocationBar();
        var connection = this.FindControl<Button>("ConnectionButton")!;
        connection.Click += (_, _) =>
        {
            var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
            if (status.Text == "Error" && errorText.Text is { } problem)
            {
                menu.Items.Add(Ui.Menu("Error details…", () => _ = Dialogs.Notice(this, "Host operation failed", problem)));
                menu.Items.Add(Ui.Menu("Retry", () => { if (restorePending) _ = StartAsync(); else _ = RefreshAsync(); }));
            }
            if (workbench.ChangeHost is { } changeHost)
            {
                menu.Items.Add(Ui.Menu(workbench.Endpoint, () => { }, enabled: false));
                menu.Items.Add(Ui.Menu("Change host…", changeHost));
            }
            connection.ContextMenu = menu;
            menu.Open(connection);
        };
        connection.IsHitTestVisible = workbench.ChangeHost is not null;
        // The Host block holds a place only while it has something to say: the connection state or the listener's mark.
        var hostSegment = this.FindControl<Grid>("HostSegment")!;
        var listening = this.FindControl<StackPanel>("HostListeningMark")!;
        void SyncHostSegment()
        {
            connection.IsVisible = status.IsVisible;
            hostSegment.IsVisible = status.IsVisible || listening.IsVisible;
        }
        status.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) SyncHostSegment(); };
        listening.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) SyncHostSegment(); };
        SyncHostSegment();
        var settings = this.FindControl<Button>("SettingsButton")!;
        // Plugins' header items (W24) lead the trailing group, before the host and connection status. A phone-sized
        // workbench has no room for them beside the location; their details stay in Settings.
        var headerItems = new Plugins.PluginHeaderItems(workbench.PluginRegistry) { IsVisible = !workbench.Compact };
        settings.Content = Ui.Icon("settings");
        settings.Click += (_, _) => ShowSettings();
        if (settings.Parent is Panel trailing) trailing.Children.Insert(0, headerItems);
        void SyncSettingsTip()
        {
            var chord = ActiveKeymap.Chords(Tereditor.Host.Abstractions.KeymapActions.Settings) is [var first, ..] ? $"Settings ({first.Display(ActiveKeymap.Platform)})" : "Settings";
            ToolTip.SetTip(settings, chord); AutomationProperties.SetName(settings, chord);
        }
        SyncSettingsTip();
        ActiveKeymap.Changed += SyncSettingsTip;
        Closed += (_, _) => ActiveKeymap.Changed -= SyncSettingsTip;
        if (!unified && OperatingSystem.IsWindows() && settings.Parent is Panel captionHost)
        {
            captionHost.Children.Add(new Border { Width = 8 });
            captionHost.Children.Add(NewCaptionButtons());
        }
        // Linux window managers differ on client-side decorations: the header is the title bar only where LinuxWindowChrome trusts the
        // desktop or the host setting asks for it; elsewhere the system title bar stays and the header sits below it.
        if (!unified && LinuxWindowChrome.Available)
        {
            ExtendClientAreaToDecorationsHint = false;
            if (settings.Parent is Panel linuxHost) WireLinuxChrome(linuxHost);
        }
        WireOverlayTitleDrag();
        var frame = this.FindControl<Border>("WindowTitleBar")!;
        frame.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(frame).Properties.IsLeftButtonPressed || e.Source is not Control source || !LinuxWindowChrome.StartsMove(source)) return;
            e.Handled = true;
            if (e.ClickCount == 2) TitleBarDoubleClicked();
            else BeginMoveDrag(e);
        };
    }

    /// <summary>The width of the window's own caption buttons (minimize, maximize, close), in layout units.</summary>
    internal const double CaptionButtonsWidth = 3 * CaptionButtonWidth;

    private const double CaptionButtonWidth = 46;

    /// <summary>
    /// Windows draws no system title bar over the extended client area (<see cref="WindowDecorations.BorderOnly"/>
    /// keeps the resize border), so the window carries its own minimize, maximize and close buttons. Each names its role
    /// for the system's hit test, so the maximize button is the system's maximize button: hovering it opens Snap Layouts.
    /// </summary>
    private StackPanel NewCaptionButtons()
    {
        WindowDecorations = WindowDecorations.BorderOnly;
        Button Caption(string glyph, string name, Action action, WindowDecorationsElementRole role, bool close = false)
        {
            var button = new Button
            {
                Name = "Caption" + name,
                Width = CaptionButtonWidth,
                Height = LayoutRoles.TopbarRow,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10 }
            };
            ToolTip.SetTip(button, name);
            AutomationProperties.SetName(button, name);
            WindowDecorationProperties.SetElementRole(button, role);
            button.Click += (_, _) => action();
            if (close)
            {
                button.PointerEntered += (_, _) => button.Background = Ui.Danger;
                button.PointerExited += (_, _) => button.Background = Brushes.Transparent;
            }
            return button;
        }
        var maximize = Caption("\uE922", "Maximize", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized,
            WindowDecorationsElementRole.MaximizeButton);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            var maximized = WindowState == WindowState.Maximized;
            ((TextBlock)maximize.Content!).Text = maximized ? "\uE923" : "\uE922";
            ToolTip.SetTip(maximize, maximized ? "Restore" : "Maximize");
        };
        return new StackPanel
        {
            Name = "CaptionButtons",
            Orientation = Orientation.Horizontal,
            Children =
            {
                Caption("\uE921", "Minimize", () => WindowState = WindowState.Minimized, WindowDecorationsElementRole.MinimizeButton),
                maximize,
                Caption("\uE8BB", "Close", Close, WindowDecorationsElementRole.CloseButton, close: true)
            }
        };
    }

    /// <summary>A right-click on a button inside <paramref name="header"/> opens nothing, unless that control carries a menu of its own.</summary>
    private static void SuppressButtonMenus(Control header) => header.ContextRequested += (_, e) =>
    {
        for (var node = e.Source as Visual; node is not null && node != header; node = node.GetVisualParent())
            if (node is Button) { e.Handled = true; return; }
    };

    /// <summary>
    /// A View menu, filled as it opens so it names the tools plugins have contributed since. A context menu shows only on the control it is
    /// attached to, so every control that opens the View menu carries its own.
    /// </summary>
    private ContextMenu NewViewMenu()
    {
        var view = new ContextMenu { Placement = PlacementMode.Pointer };
        view.Opening += (_, _) => FillViewMenu(view);
        return view;
    }

    private void FillViewMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        foreach (var tool in Layout.Tools.Select(tool => tool.Id))
            menu.Items.Add(Ui.Menu("Show " + Layout.Tool(tool)!.Title, () =>
            {
                var group = Layout.State.Groups.FirstOrDefault(item => item.Tools.Any(tab => tab.Id == tool));
                if (group is null) Layout.RestoreTool(tool);
                else { Layout.Visible(group.Region, true); if (group.Folded) Layout.Fold(group.Id); Layout.Select(group.Id, tool); }
            }));
        foreach (var region in new[] { "left", "right" })
            menu.Items.Add(Ui.Menu("Toggle " + region, () => Layout.Visible(region, region switch
            { "left" => !Layout.State.LeftVisible, _ => !Layout.State.RightVisible })));
        menu.Items.Add(new Separator());
        var window = Ui.Menu("New window", () => NewWindow(), workbench.CanOpenWindows);
        window.Name = "NewWindow";
        window.InputGesture = WindowShortcuts.NewWindow.Gesture is { Key: not Key.None } newWindowChord ? newWindowChord : null;
        menu.Items.Add(window);
        // Without the top bar the app menu is the only other way to About on platforms that have none, and to Settings where
        // the native menu is absent (the browser).
        if (unified)
        {
            var settings = Ui.Menu("Settings…", ShowSettings);
            settings.Name = "SettingsMenu";
            settings.Icon = ActionIcons.Create(ActionIcon.Settings);
            settings.InputGesture = WindowShortcuts.Settings.Gesture is { Key: not Key.None } settingsChord ? settingsChord : null;
            menu.Items.Add(settings);
            var about = Ui.Menu("About " + AboutInfo.Name + "…", () => Dialogs.About(this));
            about.Name = "AboutMenu";
            menu.Items.Add(about);
            var setup = Ui.Menu("Set up tereditor…", ShowOnboarding);
            setup.Name = "OnboardingMenu";
            menu.Items.Add(setup);
        }
    }

    public WorkbenchWindow? NewWindow() => workbench.NewWindow(this);

    public async Task OpenProjectAsync(string path) => await OpenWorkspaceAsync(path, true);

    private async Task OpenWorkspaceAsync(string path, bool project, bool home = false, Action<Exception>? failed = null)
    {
        // Whoever opens a project or workspace wants to see it: a global tab makes way and keeps running.
        ShowProject();
        // The workspace already shown and settled is not remounted; a pending or failed mount still opens again.
        if (WorkspaceMounted && !switchingWorkspace && atHome == home && path == (home ? projectRoot : workspaceRoot)) return;
        RememberGitSelection(); RememberFilesTree();
        var previous = WorkspaceMounted ? (atHome ? "" : workspaceRoot) : null;
        var request = ++projectRequest; WorkspaceMounted = false;
        startupMilestones?.Begin(request);
        var timeline = switchTimeline = SwitchTimeline.Begin();
        gitRefresh?.Cancel(); StopWatching(); CancelDocumentRequests();
        switchingWorkspace = true; placeholderShown = false;
        if (toolContent.GetValueOrDefault("files") is Grid filesPanel) filesPanel.FindControl<DrawnTree>("FilesTree")?.CancelDrag();
        foreach (var (id, control) in toolContent)
            if (id != "projects") control.IsHitTestVisible = false;
        SyncStatusBusy();
        var target = home ? HomeKey(path) : path;
        UpdateRailSelection();
        // Leaving a mounted workspace keeps its inert view until the target resolves, which a local host does within a frame, so a
        // fast switch never flashes the loading bodies; a slow one shows them after a short delay. A first open shows them at once.
        if (previous is null) ShowSwitchPlaceholder(target);
        else _ = ShowSwitchPlaceholderLaterAsync(request, target);
        timeline?.Mark("requested");
        // The target opens on a session of its own: the shown workspace's session is never pointed elsewhere.
        IProjectServices? prepared = null;
        try
        {
            // The load changes nothing the window shows, so a newer switch cancels it, waiting for a frame or inside the host,
            // and never waits for it.
            var mounted = await switching.RunAsync(async abandoned =>
            {
                // One presented frame before routing, as before the deferred placeholder: late events of the switch being left land
                // while nothing is mounted. The outgoing view stays on screen through it.
                if (previous is not null)
                {
                    await RenderSwitchAsync(abandoned);
                    abandoned.ThrowIfCancellationRequested();
                    timeline?.Mark("frame");
                }
                prepared = sessions.Prepare();
                // The only host call a switch waits for before it mounts (Project Home may route once more). Files, Git and watching start
                // after the first frame, so a slow one of them never holds a switch.
                var workspace = await prepared.OpenProjectAsync(path, abandoned);
                timeline?.Mark("host-open");
                // A workspace removed while this open was in flight is not entered again.
                if (!home && workspace.RootPath != workspace.ProjectRoot && removedWorkspaces.Contains(workspace.RootPath)) home = true;
                return home && workspace.RootPath != workspace.ProjectRoot
                    ? await prepared.OpenProjectAsync(workspace.ProjectRoot, abandoned) : workspace;
            }, Mount, lifetime.Token);
            if (!mounted) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                UpdateLayout();
                timeline?.Mark("layout");
                timeline?.Flush(workspaceRoot);
                if (startupMilestones?.Matches(request) == true)
                {
                    startupMilestones.Emit("workspace-layout");
                    _ = RecordFirstContentAsync(request);
                }
                Console.WriteLine($"TEREDITOR_WORKSPACE_LAYOUT {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                Console.WriteLine($"TEREDITOR_TREE logical={this.GetLogicalDescendants().Distinct().Count()}");
            }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (request == projectRequest && !placeholderShown) ShowSwitchPlaceholder(target);
            (failed ?? Report)(error);
        }
        finally
        {
            if (request == projectRequest)
            {
                switchingWorkspace = false; SyncStatusBusy();
                // A switch that failed or was refused after making the panes inert must not leave the Code Intelligence pane unclickable and unscrollable.
                if (toolContent.GetValueOrDefault("lsp") is { IsHitTestVisible: false } inert) inert.IsHitTestVisible = true;
            }
            if (prepared is not null) sessions.Discard(prepared);
        }
        if (request == projectRequest && WorkspaceMounted)
        {
            await RenderSwitchAsync();
            if (request != projectRequest || lifetime.IsCancellationRequested) return;
            _ = LoadWorkspaceFilesAsync(request);
            _ = RefreshGitAsync(request);
            StartWatching(request);
            if (syncedProject != projectRoot)
            {
                syncedProject = projectRoot;
                _ = SyncWorkspacesAsync(projectRoot);
            }
        }

        // The switch's one synchronous step: everything the window shows moves to the workspace the host opened.
        void Mount(WorkspaceInfo workspace)
        {
            // A workspace of another project opens that project, whichever row or tab asked for it.
            project |= workspace.ProjectRoot != projectRoot;
            // Workspaces of one project share its worktrees, so the rail and its list survive the switch.
            var sameProject = previous is not null && workspace.ProjectRoot == projectRoot;
            sessions.Enter(workspace.RootPath, prepared!);
            prepared = null;
            workspaceRoot = workspace.RootPath;
            if (project && projectRoot != workspace.ProjectRoot) selectionHistory.Clear();
            else if (previous is not null) { selectionHistory.Remove(previous); selectionHistory.Add(previous); }
            if (project) projectRoot = workspace.ProjectRoot;
            if (!documentWorkspaces.TryGetValue(projectRoot, out var mountedWorkspaces))
                documentWorkspaces[projectRoot] = mountedWorkspaces = [];
            mountedWorkspaces.Add(workspaceRoot);
            atHome = home; cleanWelcome = false;
            UpdateScopeLabels();
            git = sameProject ? new(git.IsRepository, "", [], git.Worktrees, git.Branches) : new(false, "", [], [], []);
            gitLoading = true;
            // The branch last seen here stays on the header meanwhile, and the block keeps its place when there is none.
            SetBranch(sameProject && !home ? lastBranches.GetValueOrDefault(workspaceRoot, "") : "");
            Layout.SetGitAvailable(git.IsRepository);
            gitStale = false; gitError = null;
            RestoreGitSelection();
            if (!sameProject) folderCache.Clear();
            RestoreFilesTree(sameProject);
            // The rail survives any switch whose projects and workspaces it already lists; only its styling follows.
            var rail = toolContent.GetValueOrDefault("projects");
            // Files keeps its frame across projects and swaps its roots; Changes carries one project's rows, so another project gets a new one.
            var filesPanel = toolContent.GetValueOrDefault("files");
            var changesPanel = sameProject ? toolContent.GetValueOrDefault("changes") : null;
            if (!sameProject && toolContent.GetValueOrDefault("changes") is { } leaving) (leaving.Parent as Panel)?.Children.Remove(leaving);
            // The Language panel is workspace-keyed only inside itself, so one instance serves every workspace and project.
            var languagePanel = toolContent.GetValueOrDefault("lsp") as Panels.LanguagePanel;
            var agentPane = toolContent.GetValueOrDefault("agent") as Panels.AgentPane;
            var forgePane = ForgePaneControl;
            toolContent.Clear();
            // The switch made every retained pane inert (see OpenWorkspaceAsync); Files, Changes and plugin panes restore themselves, this one only here.
            if (languagePanel is not null) { languagePanel.Retarget(workspaceRoot); languagePanel.IsHitTestVisible = true; toolContent["lsp"] = languagePanel; }
            if (agentPane is not null) { agentPane.IsHitTestVisible = true; toolContent["agent"] = agentPane; agentPane.Sync(); }
            if (forgePane is not null) { forgePane.IsHitTestVisible = true; toolContent["forge"] = forgePane; forgePane.Sync(); }
            if (filesPanel is not null) toolContent["files"] = filesPanel;
            if (changesPanel is not null) toolContent["changes"] = changesPanel;
            if (rail is not null) { toolContent["projects"] = rail; UpdateRailSelection(); }
            if (!state.Current.Projects.Contains(projectRoot) || state.Current.RecentProjects.Contains(projectRoot))
                projectRecord = (projectRoot, ShareAsync(HostStateChange.OpenProject(projectRoot)));
            slot.LastProject = workspaceRoot;
            slot.LastProjectRoot = projectRoot;
            slot.LastAtHome = home;
            switchingWorkspace = false;
            WorkspaceMounted = true; restorePending = false;
            // The header's branch status starts with the switch, from the last facts seen here, not after the git read.
            RequestBranchStatus(false);
            // Go to file's matches belong to the workspace they were found in.
            if (filesPanel is FilesPaneFrame findFrame && FilesFindOpen) CloseFilesFind(findFrame);
            if (!sameProject && filesPanel is FilesPaneFrame frame)
            {
                var filesTree = frame.Children.OfType<DrawnTree>().Single();
                filesTree.SetRoots([]);
                filesTree.SetRoots(FileEntries([], [], filesTree));
                ApplyFilesMode(frame);
            }
            timeline?.Mark("state");
            var resolvedTarget = home ? HomeKey(projectRoot) : workspaceRoot;
            if (Layout.State.ActiveWorkspace != resolvedTarget || Layout.State.ActiveProject != projectRoot)
                Layout.SwitchWorkspace(resolvedTarget, projectRoot);
            else
            {
                surface.RefreshContents();
                surface.RefreshEmptyContents();
            }
            timeline?.Mark("bodies");
            surface.RefreshCenterActions();
            ResolveRailDefaults();
            PlaceWorkspaceTabs();
            ApplyTerminalTitles(state.Current);
            if (!atHome) ShareTerminals(workspaceRoot);
            foreach (var removed in removedWorkspaces) Layout.DropWorkspace(removed);
            Layout.PruneWorkspaces(state.Current.Workspaces.Select(workspace => workspace.Path).ToHashSet());
            ShowReady();
            // Leaving a workspace releases a hand-set unread hold; arriving at one in a focused window reads it.
            if (heldUnread != workspaceRoot) heldUnread = "";
            MarkShownWorkspaceRead();
            errorText.IsVisible = false;
            ReportProfileError();
            LocationChanged?.Invoke();
            timeline?.Mark("mounted");
        }
    }

    private static readonly TimeSpan SwitchPlaceholderDelay = TimeSpan.FromMilliseconds(100);
    private bool placeholderShown;
    private SwitchTimeline? switchTimeline;

    // The target's tab strips with loading bodies, while the host resolves it.
    private void ShowSwitchPlaceholder(string target)
    {
        placeholderShown = true;
        switchTimeline?.Mark("placeholder");
        if (Layout.State.Workspaces.ContainsKey(target)) Layout.SwitchWorkspace(target);
        PlaceWorkspaceTabs();
        surface.RefreshContents();
        surface.RefreshEmptyContents();
    }

    private async Task ShowSwitchPlaceholderLaterAsync(long request, string target)
    {
        try { await Task.Delay(SwitchPlaceholderDelay, lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (request == projectRequest && switchingWorkspace && !WorkspaceMounted) ShowSwitchPlaceholder(target);
    }

    private async Task LoadWorkspaceFilesAsync(long request)
    {
        try
        {
            await RefreshFilesAsync(request);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (request == projectRequest) ReportRead(error);
        }
    }

    // Centered, muted, and the same size in both loading branches so the swap to real content does not shift.
    internal static Control LoadingPlaceholder() => Placeholder("WorkspaceLoading", "Loading workspace…");

    // The Welcome page has no project, so nothing loads and the pane would wait forever.
    private static Control NoProjectPlaceholder() => Placeholder("NoProject", "No project is open.");

    private static Control Placeholder(string name, string message)
    {
        var text = Ui.Text(message, Ui.Muted, 12);
        text.Name = name;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        return text;
    }

    /// <summary>Whether this window shows a terminal tab on screen, and with <paramref name="focused"/> also focuses it.</summary>
    internal bool ShowsTerminal(string workspace, string tabId, bool focused = false) =>
        (IsGlobalTab(workspace, tabId) || workspace == workspaceRoot && WorkspaceMounted && !atHome) &&
        documentContent.GetValueOrDefault(workspace + ":" + tabId) is Terminal.TerminalView { IsEffectivelyVisible: true } view &&
        TopLevel.GetTopLevel(view) == this && (!focused || view.IsKeyboardFocusWithin);

    /// <summary>Something new happened in a tab: a phone marks it on a tab group's chip while another member shows.</summary>
    internal void NoteTabActivity(string workspace, string tabId)
    {
        if (workspace == workspaceRoot && WorkspaceMounted && !atHome) surface.NoteActivity(tabId);
    }

    private Control RenderContent(DockTab? tab)
    {
        if (switchingWorkspace && tab is { IsTool: true } && toolContent.TryGetValue(tab.Id, out var retained)) return retained;
        if (switchingWorkspace) return LoadingPlaceholder();
        if (tab is null)
        {
            if (atHome || cleanWelcome) return Welcome();
            var empty = new StackPanel
            {
                Name = "WorkspacePlaceholder",
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var isDefault = workspaceRoot == projectRoot;
            empty.Children.Add(Ui.Text(isDefault ? "DEFAULT WORKSPACE" : "WORKSPACE READY", size: 12));
            empty.Children.Add(Ui.Text(isDefault ? projectLabel.Text ?? "" : WorkspaceName(workspaceRoot), Ui.TextBrush));
            readyBranch = Ui.Text("");
            readyBranch.Name = "WorkspaceReadyBranch";
            empty.Children.Add(readyBranch);
            readyNote = Ui.Text("");
            readyNote.Name = "WorkspaceReadyNote";
            empty.Children.Add(readyNote);
            foreach (var label in empty.Children.OfType<TextBlock>())
                label.HorizontalAlignment = HorizontalAlignment.Center;
            var open = Ui.Button("Open file", () => RevealFiles(), "fileText"); open.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Children.Add(open);
            readyActions = new WrapPanel { Name = "WorkspaceReadyActions", Orientation = Orientation.Horizontal, ItemSpacing = 12, LineSpacing = 12, HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
            readyActionsWithoutGit = false;
            empty.Children.Add(readyActions);
            UpdateReadyBranch();
            if (isDefault && workbench.PlaygroundGuide)
                empty.Children.Add(Panels.PlaygroundGuide.Create(CloneProject, () => ShowSettings(Tereditor.Plugins.Api.UI.UiPages.PluginSection("providers")), url => OpenLink(url)));
            return empty;
        }
        if (tab.IsTool)
        {
            if (cleanWelcome && tab.Id != "projects") return NoProjectPlaceholder();
            // Projects is useful while routing; other panes would be discarded as soon as the workspace mounts.
            if (!WorkspaceMounted && tab.Id != "projects") return LoadingPlaceholder();
            if (!toolContent.TryGetValue(tab.Id, out var content))
            {
                content = tab.Id switch
                {
                    "projects" => ProjectsPanel(),
                    "files" => FilesPanel(),
                    "lsp" => LanguagePanel(),
                    "agent" => AgentPanel(),
                    "forge" => ForgePanel(),
                    _ => PluginTool(tab.Id)
                };
                toolContent[tab.Id] = content;
            }
            if (!switchingWorkspace && tab.Id.StartsWith("plugin:", StringComparison.Ordinal)) content.IsHitTestVisible = true;
            return content;
        }
        if (tab.Kind == "terminal" && !WorkspaceMounted) return Ui.Text("Loading terminal…");
        var key = workspaceRoot + ":" + tab.Id;
        if (documentContent.TryGetValue(key, out var existing)) return existing;
        if (tab.Kind == "changes" && WorkspaceMounted)
        {
            var review = ReviewDocument(tab, key);
            documentContent[key] = review;
            return review;
        }
        if (tab.Kind == "changes") return Ui.Text("Loading changes…");
        if (tab.Kind == "terminal")
        {
            if (!TerminalMayAttach(workspaceRoot, tab.Id)) return Ui.Text("Loading terminal…");
            return TerminalContent(workspaceRoot, tab, key);
        }
        if (tab.Kind == "plugin") return PluginDocumentContent(tab, key);
        if (tab.Kind == ProposedDiffKind) return ProposedDiffContent(tab, key);
        if (documents.TryGetValue(key, out var document))
        {
            var content = tab.Kind == "viewer" ? ViewerContent(tab, key, document) : tab.Kind == "diff" ? DiffDocument(document, tab, key) : FileBody(document, tab, key);
            documentContent[key] = content;
            if (pendingReveals.Remove(key, out var reveal)) RevealLine(workspaceRoot, key, reveal.Line, reveal.Column);
            return content;
        }
        var loading = Ui.Text("Loading document…");
        if (WorkspaceMounted && restoringDocuments.Add(key)) _ = RestoreDocumentAsync(tab, key);
        return loading;
    }

    private Terminal.TerminalView TerminalContent(string workspace, DockTab tab, string key)
    {
        var terminal = new Terminal.TerminalView(terminals, LaunchTerminal(workspace, tab.Id)) { Name = "TerminalSurface_" + tab.Id.Replace(':', '_') };
        documentContent[key] = terminal;
        terminal.Output += () => NoteTabActivity(workspace, tab.Id);
        // Ghostty clears a surface's bell when it gains focus.
        terminal.GotFocus += (_, _) => workbench.Signals.ClearBell(terminal.Launch.SessionId);
        AttachPluginTerminal(terminal);
        ApplyResumeOffer(terminal, state.Current);
        ApplyGuardNotice(terminal, state.Current);
        return terminal;
    }

    private async Task RestoreDocumentAsync(DockTab tab, string key)
    {
        var superseded = false;
        var request = projectRequest;
        try
        {
            // The caller is rendering this tab's body: a read that finishes at once must not land before that render returns its
            // loading text, which would then replace the document.
            await Task.Yield();
            // An untitled tab that outlived a restart has no file behind it: it comes back empty.
            var file = IsUntitled(tab) ? new FileDocument(tab.Path, "") : tab.Kind == "diff"
                ? new FileDocument(tab.Path, await host.GetDiffAsync(tab.Path, tab.Scope, tab.Comparison, lifetime.Token))
                : await ReadForKindAsync(tab.Path, tab.Kind, lifetime.Token);
            if (request != projectRequest || !LiveDocuments().Contains(key)) { superseded = request != projectRequest; return; }
            documents[key] = file; surface.RefreshContents();
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
        finally
        {
            restoringDocuments.Remove(key);
            // A switch that mounted while this read ran skipped its own restore (this one was in flight) and then discarded the
            // answer: render again so the tab is read for the workspace that is shown now.
            if (superseded && WorkspaceMounted && !lifetime.IsCancellationRequested) surface.RefreshContents();
        }
    }

    public async Task OpenDocumentAsync(string path, bool keep = false, string? anchor = null, int line = 0, bool raw = false, int column = 0, Action<Exception>? failed = null)
    {
        if (!WorkspaceMounted) return;
        if (atHome) await OpenWorkspaceAsync(projectRoot, false);
        if (!WorkspaceMounted || atHome) return;
        if (!raw && Plugins.FileViewer(path)?.Registration.Open is { } takeOver && takeOver(workspaceRoot, path)) return;
        keep |= !Preferences.PreviewTabs;
        var request = BeginNavigation(); var workspace = workspaceRoot;
        try
        {
            var kind = DocumentKind(path, raw);
            var document = await ReadForKindAsync(path, kind, lifetime.Token);
            var destination = AcceptNavigation(request);
            if (destination is null) return;
            var tab = new DockTab(DocumentTabId(kind, path), Path.GetFileName(path), kind, path);
            var key = workspace + ":" + tab.Id;
            if (Body<Editor.CodeDocumentView>(key) is null)
            { documents[key] = document; DropDocumentContent(key); }
            Layout.Open(tab, keep, destination, activate: destination == Layout.View.FocusedCenter);
            if (anchor is not null) ScrollToAnchor(key, anchor);
            if (line > 0) RevealLine(workspace, key, line, column);
        }
        catch (Exception error) when (error is not OperationCanceledException) { if (failed is not null) failed(error); else Report(error); }
    }

    // Lines to reveal in a tab whose content is not built yet (a document still loading); applied once it exists.
    private readonly Dictionary<string, (int Line, int Column)> pendingReveals = [];

    /// <summary>
    /// Moves the caret of a tab's code editor to a one-based line (and column). A tab that shows another view of the file (the JSON tree)
    /// switches to its code view first; a tab whose content is still loading keeps the request until the content exists.
    /// </summary>
    private void RevealLine(string workspace, string key, int line, int column)
    {
        if (documentContent.GetValueOrDefault(key) is null) { pendingReveals[key] = (line, column); return; }
        Dispatcher.UIThread.Post(() =>
        {
            if (workspaceRoot != workspace) return;
            var content = documentContent.GetValueOrDefault(key);
            if (content is null) { pendingReveals[key] = (line, column); return; }
            // A search hit names a line and no column: rendered Markdown shows it where it is, without turning into source.
            if (column == 0 && (content as Tereditor.UI.Resources.ResourcePane)?.Find<Tereditor.UI.Resources.MarkdownPreviewBody>() is { } markdown &&
                markdown.RevealLine(line)) return;
            if (EditableDocument(content) is null && content is Tereditor.UI.Resources.ResourcePane pane &&
                pane.Candidates.Contains(Tereditor.UI.Resources.ResourceRegistry.Code)) pane.Select(Tereditor.UI.Resources.ResourceRegistry.Code);
            if (EditableDocument(content) is not { } code) return;
            if (column > 0)
            {
                var text = code.Editor.Text;
                var offset = 0;
                for (var row = 1; row < line && offset < text.Length; row++)
                {
                    var next = text.IndexOf('\n', offset);
                    offset = next < 0 ? text.Length : next + 1;
                }
                var end = text.IndexOf('\n', offset);
                if (end < 0) end = text.Length;
                if (end > offset && text[end - 1] == '\r') end--;
                code.Editor.SelectRange(offset + Math.Min(column - 1, end - offset), 0);
                code.Editor.CenterLine(Math.Max(0, line - 1));
            }
            else
            {
                code.Editor.SelectRange(LineOffset(code.Editor.Text, line), 0);
                // By document line: a wrapped line above takes several rows.
                code.Editor.ScrollToDocumentPosition(Math.Max(0, line - 4), 0);
            }
        }, DispatcherPriority.Loaded);
    }

    private static int LineOffset(string text, int line)
    {
        var offset = 0;
        for (var row = 1; row < line && offset < text.Length; row++)
        {
            var next = text.IndexOf('\n', offset);
            if (next < 0) return text.Length;
            offset = next + 1;
        }
        return offset;
    }

    /// <summary>An embedded host cannot disconnect, so its healthy state shows no indicator.</summary>
    private void ShowReady()
    {
        if (remote) SetStatus(workbench.HostLabel);
        else
        {
            statusIcon.IsVisible = status.IsVisible = false;
            this.FindControl<Button>("ConnectionButton")!.IsHitTestVisible = workbench.ChangeHost is not null;
        }
    }

    /// <summary>A status with a <paramref name="problem"/> turns its text to the danger colour and says what went wrong on hover.</summary>
    private void SetStatus(string text, string? problem = null)
    {
        status.Text = text;
        this.FindControl<Button>("ConnectionButton")!.IsHitTestVisible = problem is not null || workbench.ChangeHost is not null;
        if (problem is null) status.ClearValue(TextBlock.ForegroundProperty); else status.Foreground = Ui.Danger;
        ToolTip.SetTip(status, problem);
        ToolTip.SetTip(statusIcon, problem);
        statusIcon.IsVisible = status.IsVisible = true;
    }

    /// <summary>
    /// The connection state's glyph follows its text: unplug for Error, a turning loader while Connecting or Reconnecting, and
    /// plug once connected (a remote host's name). The loader turns only while it shows.
    /// </summary>
    private void ShowConnectionIcon()
    {
        var icon = status.Text switch { "Error" => "unplug", "Connecting" or "Reconnecting" => "loader", _ => "plug" };
        if (!Equals(statusIcon.Tag, icon))
        {
            statusIcon.Content = Ui.Icon(icon, Ui.Muted, 14);
            statusIcon.Tag = icon;
        }
        statusIcon.Classes.Set("turning", icon == "loader" && status.IsVisible);
    }

    /// <summary>The header's Error never outlives the message it stands for.</summary>
    private void ClearError()
    {
        errorText.IsVisible = false;
        if (status.Text == "Error") ShowReady();
    }

    public async Task RefreshAsync()
    {
        if (!WorkspaceMounted) return;
        var request = projectRequest;
        try
        {
            ShowReady(); errorText.IsVisible = false;
            await RefreshFilesAsync(request);
            if (request != projectRequest) return;
            _ = SyncWorkspacesAsync(projectRoot);
            await RefreshGitAsync(request);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException)
        { if (request == projectRequest) ReportRead(error); }
    }

    /// <summary>
    /// A one-off action failed (a save, an open, a git or file action). While a remote host is away its transport failure is part
    /// of the drop the subscription is retrying, not an Error of its own, but nothing runs the action again, so it is told once
    /// in a toast. A host that refused this client is final.
    /// </summary>
    internal void Report(Exception error) => ShowFailure(error, "Couldn't finish that: the host is not connected.");

    /// <summary>A save failed; while the host is away the toast names the file, so a lost save is never silent.</summary>
    private void ReportSave(Exception error, string file) => ShowFailure(error, $"Couldn't save {file}: the host is not connected.");

    /// <summary>A read that the window repeats by itself once the host returns (the file tree, a refresh): no toast.</summary>
    private void ReportRead(Exception error) => ShowFailure(error, null);

    /// <summary>The host subscription dropped and is retried by itself, unless the host refused this client.</summary>
    private void ConnectionLost(Exception error) => ShowFailure(error, null, retrying: remote && !RemoteErrors.IsUnauthenticated(error));

    private bool finalError;
    // Set while the startup restore runs: it is retried when the host reconnects, so its failures are not toasted.
    private bool restoring;

    /// <summary>
    /// A failure that is retrying turns the header's loader (Connecting until the host first answered, then Reconnecting) with the
    /// cause on hover; any other shows Error in the danger colour with the unplugged glyph. A transport failure of a one-off action
    /// also raises its <paramref name="notice"/> once, whichever the header shows, since nothing retries the action.
    /// </summary>
    private void ShowFailure(Exception error, string? notice, bool? retrying = null)
    {
        var problem = workbench.RedactError(error.Message);
        Console.Error.WriteLine(error);
        var transport = remote && RemoteErrors.IsTransport(error) && !RemoteErrors.IsUnauthenticated(error);
        if (notice is not null && transport && !restoring) Toasts.Push(ToastVariant.Error, problem, notice);
        if (!(retrying ?? (transport && !state.Connected)))
        {
            errorText.Text = problem; errorText.IsVisible = true; SetStatus("Error", problem);
            finalError = !RemoteErrors.IsTransport(error) || RemoteErrors.IsUnauthenticated(error);
            return;
        }
        // An Error that a reconnect cannot fix stays; a transport one is superseded by the lost host, and is read again once it returns.
        if (finalError && status.Text == "Error") return;
        errorText.IsVisible = false;
        SetStatus(state.Generation > 0 ? "Reconnecting" : "Connecting");
        ToolTip.SetTip(status, problem);
        ToolTip.SetTip(statusIcon, problem);
    }

    private void SaveProfile()
    {
        profile.Save();
        ReportProfileError();
    }

    private void ReportProfileError()
    {
        if (profile.LastError is { } message)
            Report(new IOException("Workspace settings could not be saved: " + message));
    }

    private void RevealFiles()
    {
        var group = Layout.State.Groups.FirstOrDefault(item => item.Tools.Any(tab => tab.Id == "files"));
        if (group is null) Layout.RestoreTool("files");
        else { Layout.Visible(group.Region, true); if (group.Folded) Layout.Fold(group.Id); Layout.Select(group.Id, "files"); }
    }

    /// <summary>System mode inherits the application's variant, which follows the operating system; fixed mode pins the theme's own.
    /// A change of the system's appearance is never written to the host: two clients of one host may show different themes.</summary>
    private void ApplyTheme()
    {
        var system = Preferences.ThemeMode == "system";
        if (system) RequestedThemeVariant = ThemeVariant.Default;
        var theme = Themes.Resolve(Preferences, ActualThemeVariant == ThemeVariant.Light ? "light" : "dark").Theme;
        if (!system) RequestedThemeVariant = theme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        foreach (var owned in OwnedWindows) owned.RequestedThemeVariant = RequestedThemeVariant;
        Ui.Apply(Accents.Apply(theme, Preferences.Accent));
    }

    private void ApplyAppearance()
    {
        if (Application.Current is { } app) InterfaceZoom.Apply(app, ShellZoom);
        ApplyTheme();
        var previous = Ui.FontSize; Ui.FontSize = Preferences.FontSize;
        foreach (var label in root.GetLogicalDescendants().OfType<TextBlock>().Where(label => label.FontSize == previous && !label.Classes.Contains("dock-tab-title")))
            label.FontSize = Preferences.FontSize;
        FontSize = Preferences.FontSize;
    }

    private static readonly string[] ThemeSurvivors = ["projects", "files", "changes"];
    private double appearanceFontSize = double.NaN;

    /// <summary>
    /// Theme colours reach these panes through the kit's shared brushes (rewritten in place by <c>Ui.Apply</c>) and
    /// <c>Ui.ThemeChanged</c>, so the rail, Files and Changes keep their instances across a theme switch. A change of
    /// font size bakes into row metrics, so it still rebuilds them. Everything else (review, plugin tools) is rebuilt as before.
    /// </summary>
    internal int AppearanceRefreshes { get; private set; }

    internal void RefreshAppearance()
    {
        AppearanceRefreshes++;
        ApplyAppearance(); ClearDocumentContent(preserveDocuments: true); ClearRetainedTools();
        var keep = appearanceFontSize == Preferences.FontSize
            ? ThemeSurvivors.Where(toolContent.ContainsKey).ToDictionary(id => id, id => toolContent[id]) : [];
        appearanceFontSize = Preferences.FontSize;
        toolContent.Clear();
        foreach (var (id, control) in keep) toolContent[id] = control;
        surface.RefreshContents();
        RenderGlobal();
    }

    /// <summary>
    /// Steps the app's page zoom like a browser: Mod+= and Mod+- to the adjacent factor, Mod+0 back to 100%.
    /// The phone pages' Settings steps it with the same command.
    /// </summary>
    internal void Zoom(int step)
    {
        var factor = InterfaceZoom.Next(ShellZoom, step);
        if (factor == ShellZoom) return;
        ShellZoom = factor;
        if (Application.Current is { } app) InterfaceZoom.Apply(app, factor);
        SaveProfile();
    }

    /// <summary>
    /// The native title bar and traffic lights do not zoom: the strip grows with the header while its inset stays
    /// physical. Full screen hides the traffic lights, so the inset goes with them. On macOS the strip never renders
    /// shorter than the native 40 px title bar, so below 100% the row grows to compensate for the zoom. An Android
    /// desktop window's caption bar (<see cref="Caption"/>) is the same: the row is never shorter than it, and the
    /// header keeps clear of the system's controls at both sides.
    /// </summary>
    private void ApplyChromeZoom()
    {
        var zoom = InterfaceZoom.Current;
        if (unified) { ApplyUnifiedChromeZoom(zoom); return; }
        var row = this.FindControl<Grid>("WorkbenchRoot")!.RowDefinitions[0];
        var height = OperatingSystem.IsMacOS() ? Math.Max(LayoutRoles.TopbarRow, LayoutRoles.TopbarRow / zoom) : LayoutRoles.TopbarRow;
        row.Height = new GridLength(captionBar is { } caption ? caption.RowHeight(zoom, height) : height);
        ExtendClientAreaTitleBarHeightHint = row.Height.Value * zoom;
        var lights = OperatingSystem.IsMacOS() && WindowState != WindowState.FullScreen;
        this.FindControl<LayoutTransformControl>("HeaderZoom")!.Margin = captionBar is { } bar ? bar.HeaderMargin(zoom)
            : new Thickness(lights ? 80 / zoom : 12, 0, OperatingSystem.IsWindows() ? 0 : 12, 0);
        ApplyHeaderScale();
    }

    /// <summary>
    /// The scale the header's content renders at. Zooming out exists to save room in the rails and the main column,
    /// but on macOS the header's height is pinned by the traffic lights, so shrinking its content saves nothing: it
    /// stays at 100% while it all fits in <paramref name="available"/> (physical px) and otherwise takes the largest
    /// scale from the zoom up to 100% at which it does. Zooming in, and platforms with a free height, follow the zoom.
    /// </summary>
    internal static double HeaderScale(double zoom, double natural, double available) =>
        zoom >= 1 || natural <= 0 || available <= 0 ? zoom : Math.Clamp(available / natural, zoom, 1);

    /// <summary>
    /// Counter-scales the header's content to <see cref="HeaderScale"/>. The strip reports its natural width from its own
    /// measure, so nothing is measured twice; the scale changes only when it differs, which ends the layout pass chain.
    /// </summary>
    private void ApplyHeaderScale()
    {
        if (!OperatingSystem.IsMacOS() || unified) return;
        var zoom = InterfaceZoom.Current;
        var zoomRoot = this.FindControl<LayoutTransformControl>("HeaderZoom")!;
        var bar = this.FindControl<Border>("WindowTitleBar")!;
        var natural = 36 + this.FindControl<LocationStrip>("LocationBar")!.NaturalWidth + this.FindControl<StackPanel>("HeaderTools")!.DesiredSize.Width;
        var room = (bar.Bounds.Width - bar.BorderThickness.Right - zoomRoot.Margin.Left - zoomRoot.Margin.Right) * zoom - 1;
        var counter = HeaderScale(zoom, natural, room) / zoom;
        if (zoomRoot.LayoutTransform is ScaleTransform current && Math.Abs(current.ScaleX - counter) < 1e-6) return;
        if (zoomRoot.LayoutTransform is null && Math.Abs(counter - 1) < 1e-6) return;
        zoomRoot.LayoutTransform = new ScaleTransform(counter, counter);
    }

    /// <summary>Dims the workbench behind a modal, like the reference's overlay; the returned action removes it.</summary>
    public Action Dim() => Dim(0);

    private Action Dim(int zIndex)
    {
        var scrim = new Border { Background = Ui.Overlay, ZIndex = zIndex };
        Grid.SetRowSpan(scrim, 4);
        root.Children.Add(scrim);
#if BROWSER
        var undimNative = Browser.BrowserWindows.Instance.Dim(this, Ui.Overlay.Color);
        return () => { root.Children.Remove(scrim); undimNative(); };
#else
        return () => root.Children.Remove(scrim);
#endif
    }

    private int dialogsOpen;

    /// <summary>
    /// Hosts a dialog card in a layer of its own above the workbench and Settings, so dialogs stack. The card is clamped to
    /// the window (its height shrinks first, and its body scrolls), and while it is open the window's commands stay out of reach.
    /// </summary>
    public Action? Present(Control card, Action dismiss, double width, double height, bool sheet)
    {
        var level = 50 + 2 * dialogsOpen;
        var host = new OverlayHost { ZIndex = level, Dimmer = () => Dim(level - 1) };
        Grid.SetRowSpan(host, 4);
        root.Children.Add(host);
        dialogsOpen++;
        host.Show(card, dismiss, size =>
        {
#if !ANDROID && !BROWSER
            card.MaxHeight = Math.Max(0, size.Height - DialogClearance);
#else
            card.MaxHeight = Math.Max(0, size.Height - 16);
#endif
            return new(sheet ? size.Width : Math.Min(width, Math.Max(0, size.Width - 16)), height);
        }, vertical: sheet ? Avalonia.Layout.VerticalAlignment.Bottom : null);
        return () => { host.Hide(); root.Children.Remove(host); dialogsOpen--; };
    }

    private string settingsSection = "Appearance";

    /// <summary>Opens Settings on the section it was last left on, as a Preferences window returns.</summary>
    public void ShowSettings(string section)
    {
        settingsSection = section;
        if (openSettings is { } open) open.ShowSection(section);
        else ShowSettings();
    }

    /// <summary>Opens Settings in the workbench's overlay; already open, it only takes focus.</summary>
    public void ShowSettings()
    {
        if (openSettings is { } open) { open.Focus(); return; }
        ShowInOverlay(new SettingsView(this, () =>
        {
            RefreshAppearance(); ReportProfileError();
            foreach (var window in workbench.Windows) window.ApplyTabLayout();
        }, settingsSection));
    }

    /// <summary>Shows <paramref name="settings"/> in the overlay and tracks it until it closes.</summary>
    internal void ShowInOverlay(SettingsView settings)
    {
        var overlay = this.FindControl<OverlayHost>("Overlay")!;
        overlay.Dimmer = Dim;
        // A compact workbench shows Settings as a page above its page bar, which must stay clear and in reach.
        var compact = workbench.Compact;
        settings.Closed += (_, _) => { settingsSection = settings.Section; overlay.Hide(); SettingsShown(null); };
        Grid.SetRowSpan(overlay, compact ? 3 : 4);
        SettingsShown(settings);
        overlay.Show(settings, settings.Close, compact ? null : settings.Fit, dimmed: !compact);
    }
}