using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using Tereditor.Scintilla;
using Tereditor.UI.Editor;
using Tereditor.UI.Rendering;

namespace Tereditor.UI;

/// <summary>
/// The native menu bar on macOS: File, Edit, View, Window and Help in a workbench window, Edit and Window in any
/// other, beside the application menu, whose Hide and Quit items the platform supplies. Every item is a second way
/// into a command the window already has: it calls what that command's chord, button or menu calls, so a menu pick
/// and the primary path are one; a menu Quit is the direct quit, outside the keyboard confirmation gesture.
/// </summary>
public static class ApplicationMenu
{
    private const KeyModifiers Command = KeyModifiers.Meta;

    /// <summary>Gives every window that opens the menu bar: a dialog needs Edit as much as the workbench does.</summary>
    public static IDisposable Install(Application app, AppCommands commands)
    {
        return Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (NativeMenu.GetMenu(window) is null) NativeMenu.SetMenu(window, Build(window, commands));
        });
    }

    /// <summary>
    /// Sets the application menu. Avalonia fills it with its own "About Avalonia" when none is set by the time the platform
    /// builds the menu bar, so this runs from <c>Initialize</c>, before that; the menu holds About tereditor and the platform items follow.
    /// </summary>
    public static void SetApplicationMenu(Application app)
    {
        var menu = AppMenu(() => Panels.Dialogs.About(ActiveWindow()),
            () => { if (ActiveWindow() is WorkbenchWindow { IsActive: true } window) window.Run(WindowShortcuts.Settings); });
        MacAppMenu.Attach(menu);
        NativeMenu.SetMenu(app, menu);
    }

    /// <summary>
    /// The application menu's own items; the platform adds Services, Hide, Hide Others, Show All and Quit around them.
    /// Settings is the key workbench window's Command-comma; like the chord it does nothing while another window is key. No item carries an
    /// Avalonia icon: on macOS 26 and later <see cref="MacAppMenu"/> gives Settings the system gear on the native item.
    /// </summary>
    public static NativeMenu AppMenu(Action about, Action settings) =>
    [
        Item("About " + AboutInfo.Name + "…", Key.None, KeyModifiers.None, about),
        new NativeMenuItemSeparator(),
        Follow(Item(MacAppMenu.SettingsHeader, WindowShortcuts.Settings.Gesture, settings), WindowShortcuts.Settings, null),
    ];

    private static Window? ActiveWindow() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.FirstOrDefault(window => window.IsActive) ?? desktop.MainWindow : null;

    public static NativeMenu Build(Window window, AppCommands commands)
    {
        if (window is WorkbenchWindow workbench) return WorkbenchMenus(workbench, commands);
        NativeMenu edit = Editing(window);
        NativeMenu windows =
        [
            Item("Minimize", Key.M, Command, () => window.WindowState = WindowState.Minimized),
            Zoom(window),
            Item("Close", WindowShortcuts.Close.Key, WindowShortcuts.Close.KeyModifiers, window.Close),
            new NativeMenuItemSeparator(),
            Item("Bring All to Front", Key.None, KeyModifiers.None, () => BringAllToFront(window)),
        ];
        return [new NativeMenuItem("Edit") { Menu = edit }, new NativeMenuItem("Window") { Menu = windows }];
    }

    /// <summary>The menu item that opens the first-run guide again.</summary>
    internal const string OnboardingMenuHeader = "Set Up tereditor…";

    private static NativeMenu WorkbenchMenus(WorkbenchWindow window, AppCommands commands)
    {
        NativeMenuItem Shortcut(string header, WindowShortcut shortcut) => Follow(Item(header, shortcut.Gesture, () => { if (window.CanRun(shortcut)) window.Run(shortcut); }), shortcut, window);
        var recent = new NativeMenu();
        void FillRecent()
        {
            var paths = window.RecentProjects();
            if (recent.Items.OfType<NativeMenuItem>().Select(item => item.Header).SequenceEqual(paths)) return;
            recent.Items.Clear();
            foreach (var path in paths) recent.Items.Add(Item(path, Key.None, KeyModifiers.None, () => window.OpenRecentProject(path)));
        }
        FillRecent();
        window.ProjectsChanged += FillRecent;
        var recentItem = new NativeMenuItem("Open Recent") { Menu = recent };
        NativeMenu file =
        [
            Shortcut("New File", WindowShortcuts.NewFile),
            Shortcut("New Workspace", WindowShortcuts.NewWorkspace),
            Shortcut("New Window", WindowShortcuts.NewWindow),
            new NativeMenuItemSeparator(),
            Shortcut("Open Project…", WindowShortcuts.OpenProject),
            Item("Clone Repository…", Key.None, KeyModifiers.None, window.CloneProject),
            Item("Create Project…", Key.None, KeyModifiers.None, window.CreateProject),
            recentItem,
            new NativeMenuItemSeparator(),
            Item("Close Tab", WindowShortcuts.Close, () => commands.Close(window)),
            Item("Close Window", new KeyGesture(Key.W, Command | KeyModifiers.Shift), window.Close),
            new NativeMenuItemSeparator(),
            Save(window),
            SaveAs(window),
        ];
        NativeMenu edit = Editing(window);
        edit.Items.Add(new NativeMenuItemSeparator());
        // Mod+Z stays Undo's key equivalent; this item shows Ghostty's other undo chord and acts whatever has focus.
        edit.Items.Add(Follow(Item("Undo Close Tab", WindowShortcuts.UndoClose.Gesture, () => window.UndoClose()), WindowShortcuts.UndoClose, window));
        edit.Items.Add(new NativeMenuItemSeparator());
        edit.Items.Add(Item("Find", Key.F, Command, () => Edit(window, Key.F, Command, box => Press(box, Key.F, Command))));
        edit.Items.Add(FindInChat(window));
        edit.Items.Add(Shortcut("Go to File…", WindowShortcuts.GoToFile));
        edit.Items.Add(new NativeMenuItemSeparator());
        var language = Language(window);
        foreach (var item in language) edit.Items.Add(item);
        if (Terminal.SecureInput.Shared.Supported)
        {
            edit.Items.Add(new NativeMenuItemSeparator());
            edit.Items.Add(SecureKeyboardEntry(Terminal.SecureInput.Shared, window));
        }
        NativeMenu view =
        [
            Shortcut("Zoom In", WindowShortcuts.ZoomIn),
            Shortcut("Zoom Out", WindowShortcuts.ZoomOut),
            Shortcut("Actual Size", WindowShortcuts.ZoomReset),
        ];
        NativeMenu windows =
        [
            Item("Minimize", Key.M, Command, () => window.WindowState = WindowState.Minimized),
            Zoom(window),
            new NativeMenuItemSeparator(),
            Item("Host Settings…", Key.None, KeyModifiers.None, () => window.ShowSettings("Host")),
#if !ANDROID && !BROWSER
            Item("Connect to a Tailscale Host…", Key.None, KeyModifiers.None, () =>
            {
                // With the plugin off the item leads to where it is turned on, as Settings › Host does.
                if (Panels.SettingsView.TailscaleOn(window.Workbench.State.Current)) Panels.SettingsView.ConnectTailscale(window.ShowNotification);
                else window.ShowSettings("Plugins");
            }),
#endif
            new NativeMenuItemSeparator(),
            Item("Bring All to Front", Key.None, KeyModifiers.None, () => BringAllToFront(window)),
        ];
        // The secondary way into About's Report an issue link.
        NativeMenu help =
        [
            Item(OnboardingMenuHeader, Key.None, KeyModifiers.None, window.ShowOnboarding),
            Shortcut("Keyboard Shortcuts", WindowShortcuts.KeyboardShortcuts),
            Item("Report an Issue…", Key.None, KeyModifiers.None, () => Panels.AboutFields.ReportIssue(window))
        ];
        return
        [
            new NativeMenuItem("File") { Menu = file }, new NativeMenuItem("Edit") { Menu = edit }, new NativeMenuItem("View") { Menu = view },
            new NativeMenuItem("Window") { Menu = windows }, new NativeMenuItem("Help") { Menu = help }
        ];
    }

    /// <summary>
    /// The editor context menu's language actions, enabled while the focused editor's file has a running server. They
    /// follow focus and the editor's own last answer, held in memory, so the menu never asks the host. A focused source
    /// diff enables its navigation actions while a server owns its file type, as its own context menu does.
    /// </summary>
    private static NativeMenuItem[] Language(WorkbenchWindow window)
    {
        CodeDocumentView? editor = null;
        (DiffView View, ScintillaEditor Editor)? diff = null;
        var items = CodeDocumentView.LanguageOperations.Select(entry =>
        {
            var item = new NativeMenuItem(entry.Label) { IsEnabled = false };
            // The key equivalent is the action's active first chord and follows keymap changes in place.
            void Gesture() => item.Gesture = !ActiveKeymap.Recording && ActiveKeymap.Gesture(entry.ActionId) is { Key: not Key.None } gesture ? gesture : null;
            Gesture();
            ActiveKeymap.Changed += Gesture;
            window.Closed += (_, _) => ActiveKeymap.Changed -= Gesture;
            item.Click += (_, _) =>
            {
                if (editor is { LanguageAvailable: true } target) target.RunLanguageOperation(entry.Operation);
                else if (diff is { } focused && Navigates(entry.Operation)) focused.View.RunLanguageOperation(focused.Editor, entry.Operation);
            };
            return item;
        }).ToArray();
        static bool Navigates(string operation) => CodeDocumentView.NavigationOperations.Any(entry => entry.Operation == operation);
        void Refresh()
        {
            foreach (var (item, entry) in items.Zip(CodeDocumentView.LanguageOperations))
                item.IsEnabled = editor?.LanguageAvailable == true || diff is { View.LanguageAvailable: true } && Navigates(entry.Operation);
        }
        window.AddHandler(InputElement.GotFocusEvent, (_, e) =>
        {
            var next = e.Source is Visual source && source.FindAncestorOfType<CodeDocumentView>(true) is { } view &&
                (source == view.Editor || view.Editor.IsVisualAncestorOf(source)) ? view : null;
            if (next != editor)
            {
                if (editor is not null) editor.LanguageAvailabilityChanged -= Refresh;
                editor = next;
                if (editor is not null) editor.LanguageAvailabilityChanged += Refresh;
            }
            diff = next is null && e.Source is Visual focused && focused.FindAncestorOfType<ScintillaEditor>(true) is { } code &&
                code.FindAncestorOfType<DiffView>() is { } pane ? (pane, code) : null;
            Refresh();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        return items;
    }

    /// <summary>
    /// Ghostty's toggle_secure_input, the only menu entry for it. Checked while on. It follows the app-wide toggle until
    /// <paramref name="window"/> closes, so a closed window's menu does not keep the window alive.
    /// </summary>
    internal static NativeMenuItem SecureKeyboardEntry(Terminal.SecureInput secure, Window window)
    {
        var item = Item(Terminal.TerminalView.SecureInputMenuHeader, Key.None, KeyModifiers.None, secure.Toggle);
        item.ToggleType = MenuItemToggleType.CheckBox;
        void Refresh() => item.IsChecked = secure.Manual;
        void Changed() => Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
        Refresh();
        secure.Changed += Changed;
        window.Closed += (_, _) => secure.Changed -= Changed;
        return item;
    }

    /// <summary>
    /// Find in Chat opens the find bar of the AI chat that has focus, and is enabled while one has. Find already carries Command-F and
    /// forwards it to the focused control, which in a chat reaches this command; so this item shows the command's chord only when the
    /// keymap gives it another one, and the system never sees two items with the same key equivalent.
    /// </summary>
    private static NativeMenuItem FindInChat(WorkbenchWindow window)
    {
        var item = Item("Find in Chat", Key.None, KeyModifiers.None, () => FindScopes.Focused(window)?.OpenFind());
        void Gesture() => item.Gesture = !ActiveKeymap.Recording && WindowShortcuts.FindInChat.Gesture is { Key: not Key.None } gesture &&
            !(gesture.Key == Key.F && gesture.KeyModifiers == Command) ? gesture : null;
        Gesture();
        ActiveKeymap.Changed += Gesture;
        window.Closed += (_, _) => ActiveKeymap.Changed -= Gesture;
        void Refresh() => item.IsEnabled = FindScopes.Focused(window) is not null;
        Refresh();
        window.AddHandler(InputElement.GotFocusEvent, (_, _) => Refresh(), RoutingStrategies.Bubble, handledEventsToo: true);
        return item;
    }

    /// <summary>Command-S's own save, enabled while the editor it saves has unsaved changes.</summary>
    private static NativeMenuItem Save(WorkbenchWindow window)
    {
        var item = Item("Save", Key.S, Command, () => { if (window.CanSave) _ = window.SaveSelectedAsync(); });
        void Refresh() => item.IsEnabled = window.CanSave;
        Refresh();
        window.SaveStateChanged += Refresh;
        return item;
    }

    /// <summary>Save As… names the file of an untitled tab; any other tab already has one, so the item stays off.</summary>
    private static NativeMenuItem SaveAs(WorkbenchWindow window)
    {
        var item = Item("Save As…", Key.None, KeyModifiers.None, () => { if (window.CanSaveAs) _ = window.SaveAsSelectedAsync(); });
        void Refresh() => item.IsEnabled = window.CanSaveAs;
        Refresh();
        window.SaveStateChanged += Refresh;
        return item;
    }

    private static NativeMenuItem Zoom(Window window) =>
        Item("Zoom", Key.None, KeyModifiers.None, () => window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);

    // Avalonia's menu model has no AppKit role selectors, so these are app commands and do not reach text fields of native panels
    // (the path field of the folder picker).
    private static NativeMenu Editing(Window window)
    {
        return
        [
            Item("Undo", Key.Z, Command, () => Edit(window, Key.Z, Command, box => box.Undo())),
            Item("Redo", Key.Z, Command | KeyModifiers.Shift, () => Edit(window, Key.Z, Command | KeyModifiers.Shift, box => box.Redo())),
            new NativeMenuItemSeparator(),
            Item("Cut", Key.X, Command, () => Edit(window, Key.X, Command, box => box.Cut())),
            Item("Copy", Key.C, Command, () => Edit(window, Key.C, Command, box => box.Copy())),
            Item("Paste", Key.V, Command, () => Edit(window, Key.V, Command, box => box.Paste())),
            // Delete has no chord to forward: outside a text box the Delete key means something else.
            Item("Delete", Key.None, KeyModifiers.None, () => Edit(window, Key.None, KeyModifiers.None, box => box.SelectedText = "")),
            Item("Select All", Key.A, Command, () => Edit(window, Key.A, Command, box => box.SelectAll())),
        ];
    }

    /// <summary>
    /// Keeps a menu item's key equivalent on its command's active chord: the keymap can change while the menu bar is up, and the system
    /// fires key equivalents itself. The item is edited in place; the owner window's close ends the subscription.
    /// </summary>
    private static NativeMenuItem Follow(NativeMenuItem item, WindowShortcut shortcut, Window? owner)
    {
        void Update() => item.Gesture = !ActiveKeymap.Recording && shortcut.Gesture is { Key: not Key.None } gesture ? gesture : null;
        ActiveKeymap.Changed += Update;
        if (owner is not null) owner.Closed += (_, _) => ActiveKeymap.Changed -= Update;
        return item;
    }

    private static NativeMenuItem Item(string header, KeyGesture gesture, Action action) => Item(header, gesture.Key, gesture.KeyModifiers, action);

    private static NativeMenuItem Item(string header, Key key, KeyModifiers modifiers, Action action)
    {
        var item = new NativeMenuItem(header);
        if (key != Key.None) item.Gesture = new KeyGesture(key, modifiers);
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// A text box takes the command directly. Editors, terminals and selectable text implement these chords
    /// themselves, so a menu pick reaches them as the chord and stays on their one editing path.
    /// </summary>
    private static void Edit(Window window, Key key, KeyModifiers modifiers, Action<TextBox> text)
    {
        var focused = window.FocusManager?.GetFocusedElement();
        if (focused is TextBox box) { text(box); return; }
        if (key == Key.None || focused is not Interactive target) return;
        Press(target, key, modifiers);
    }

    private static void Press(Interactive target, Key key, KeyModifiers modifiers)
    {
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            KeySymbol = ((char)(key - Key.A + (modifiers.HasFlag(KeyModifiers.Shift) ? 'A' : 'a'))).ToString(),
            PhysicalKey = PhysicalKey.A + (key - Key.A)
        });
    }

    private static void BringAllToFront(Window window)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var other in desktop.Windows) if (other != window) other.Activate();
        window.Activate();
    }
}