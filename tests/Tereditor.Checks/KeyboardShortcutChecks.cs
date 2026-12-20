using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.State;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

/// <summary>
/// The tab and file shortcuts a user expects from any editor, pressed in a headless window on the macOS key map (Command) and on the
/// Windows and Linux key map (Control): new untitled file, close tab, reopen closed tab, switch tabs by number and by Ctrl+Tab, and the
/// glyphs and words that menus, tooltips and the Keyboard shortcuts page show for them.
/// </summary>
internal static class KeyboardShortcutChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Pump(Func<bool> done, string message, int milliseconds = 5000)
    {
        var deadline = Awake.Now.AddMilliseconds(milliseconds);
        while (!done() && Awake.Now < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Require(done(), message);
    }

    private static Control Content(Window dialog) => (dialog as DialogWindow)?.Surface ?? dialog;

    private static void Click(Window dialog, string label) =>
        Content(dialog).GetLogicalDescendants().OfType<Button>().First(button => button.Content as string == label ||
                button.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == label) || Avalonia.Automation.AutomationProperties.GetName(button) == label)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static PhysicalKey Physical(Key key) => key switch
    {
        >= Key.A and <= Key.Z => PhysicalKey.A + (key - Key.A),
        >= Key.D0 and <= Key.D9 => key == Key.D0 ? PhysicalKey.Digit0 : PhysicalKey.Digit1 + (key - Key.D1),
        Key.Tab => PhysicalKey.Tab,
        Key.PageDown => PhysicalKey.PageDown,
        Key.PageUp => PhysicalKey.PageUp,
        Key.OemOpenBrackets => PhysicalKey.BracketLeft,
        Key.OemCloseBrackets => PhysicalKey.BracketRight,
        _ => PhysicalKey.None
    };

    internal static void Run(string root)
    {
        // The default keymap is unchanged by earlier checks; each platform gets its own window and profile.
        foreach (var platform in new[] { KeymapPlatform.Mac, KeymapPlatform.Other })
        {
            ActiveKeymap.SetPlatform(platform);
            try { Platform(root, platform); }
            finally { ActiveKeymap.SetPlatform(null); }
        }
        TerminalChord(root);
        Console.WriteLine("PASS keyboard shortcut checks: new file, close tab, reopen, tab switching and their labels on the macOS and Windows key maps");
    }

    // A terminal that consumes every key, as a renderer with the kitty protocol on may: Cmd chords bound to an app command still reach the window first, Ctrl chords stay the terminal's.
    private static void TerminalChord(string root)
    {
        ActiveKeymap.SetPlatform(KeymapPlatform.Mac);
        try
        {
            var window = new WorkbenchWindow(new ProjectServices(root), root, new ProfileStore(root + "-shortcuts-terminal"), E2E.E2eTerminals.Plain);
            window.Show();
            Pump(() => window.WorkspaceMounted, "Terminal chords: the workspace did not mount.");
            window.Activate();
            window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
            TerminalView? view = null;
            Pump(() => (view = window.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault(found => found.IsEffectivelyVisible)) is not null, "Terminal chords: no terminal tab appeared.");
            var consumed = 0;
            view!.AddHandler(InputElement.KeyDownEvent, (_, e) => { consumed++; e.Handled = true; }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            view.FocusTerminal();
            Dispatcher.UIThread.RunJobs();
            void Press(RawInputModifiers modifiers)
            {
                window.KeyPress(Key.OemComma, modifiers, PhysicalKey.Comma, ",");
                Dispatcher.UIThread.RunJobs();
            }
            Press(RawInputModifiers.Control);
            Require(consumed == 1 && !window.OpenSettingsViews.Any(), "Ctrl+, must reach the terminal and open nothing.");
            Press(RawInputModifiers.Meta);
            Pump(() => window.OpenSettingsViews.Any(), "Cmd+, with a terminal focused must open Settings.");
            Require(consumed == 1, "Cmd+, must not reach the terminal.");
            window.Close();
        }
        finally { ActiveKeymap.SetPlatform(null); }
        Console.WriteLine("PASS keyboard shortcut checks: Cmd+, opens Settings with a terminal focused; Ctrl chords stay the terminal's");
    }

    private static void Platform(string root, KeymapPlatform platform)
    {
        var mac = platform == KeymapPlatform.Mac;
        var name = mac ? "macOS" : "Windows";
        var command = mac ? RawInputModifiers.Meta : RawInputModifiers.Control;
        var window = new WorkbenchWindow(new ProjectServices(root), root, new ProfileStore(root + "-shortcuts-" + platform), E2E.E2eTerminals.Plain);
        window.Show();
        Pump(() => window.WorkspaceMounted, $"{name}: the workspace did not mount.");
        window.Activate();
        var layout = window.Layout;
        void Press(Key key, RawInputModifiers modifiers) { window.KeyPress(key, modifiers, Physical(key), null); Dispatcher.UIThread.RunJobs(); }
        var center = layout.View.FocusedCenter;
        layout.Focus(center);

        // Labels: glyphs on macOS, words elsewhere.
        Require(ActiveKeymap.Label(KeymapActions.NewFile) == (mac ? "⌘N" : "Ctrl+N"), $"{name}: New file reads {ActiveKeymap.Label(KeymapActions.NewFile)}.");
        Require(ActiveKeymap.Label(KeymapActions.CloseTab) == (mac ? "⌘W" : "Ctrl+W"), $"{name}: Close tab reads {ActiveKeymap.Label(KeymapActions.CloseTab)}.");
        Require(ActiveKeymap.Label(KeymapActions.NextTab) == (mac ? "⌃Tab" : "Ctrl+Tab"), $"{name}: Next tab reads {ActiveKeymap.Label(KeymapActions.NextTab)}.");
        Require(ActiveKeymap.Label(KeymapActions.PreviousTab) == (mac ? "⌃⇧Tab" : "Ctrl+Shift+Tab"), $"{name}: Previous tab reads {ActiveKeymap.Label(KeymapActions.PreviousTab)}.");
        Require(ActiveKeymap.Label(KeymapActions.NewWorkspace) == (mac ? "⌥⌘N" : "Ctrl+Alt+N"), $"{name}: New workspace moved to {ActiveKeymap.Label(KeymapActions.NewWorkspace)}.");
        Require(ActiveKeymap.Label(KeymapActions.UndoClose) == (mac ? "⇧⌘T" : "Ctrl+Shift+T"), $"{name}: Reopen closed tab reads {ActiveKeymap.Label(KeymapActions.UndoClose)}.");
        Require(ActiveKeymap.Label(KeymapActions.GoToTab(1)).Length == 0, $"{name}: tab 1 has no chord, Mod+1 is the left panel.");
        for (var number = 2; number <= 9; number++)
            Require(ActiveKeymap.Label(KeymapActions.GoToTab(number)) == (mac ? "⌘" : "Ctrl+") + number, $"{name}: Go to tab {number} reads {ActiveKeymap.Label(KeymapActions.GoToTab(number))}.");
        Require(ActiveKeymap.Hint("Close", KeymapActions.CloseTab) == (mac ? "Close (⌘W)" : "Close (Ctrl+W)"), $"{name}: the close tooltip names its chord.");

        // Mod+N is a new untitled file; the workspace dialog moved to Mod+Alt+N.
        Require(window.ShortcutFor(Event(Key.N, command)) == WindowShortcuts.NewFile, $"{name}: Mod+N must be New file.");
        Require(window.ShortcutFor(Event(Key.N, command | RawInputModifiers.Alt)) == WindowShortcuts.NewWorkspace, $"{name}: Mod+Alt+N must be New workspace.");
        Require(window.ShortcutFor(Event(Key.N, command | RawInputModifiers.Shift)) == WindowShortcuts.NewWindow, $"{name}: Mod+Shift+N stays New window.");
        var before = layout.Tabs(center).Count;
        Press(Key.N, command);
        Pump(() => layout.Tabs(center).Any(tab => tab.Kind == WorkbenchWindow.UntitledKind), $"{name}: Mod+N must open an untitled tab in the focused pane.");
        var untitled = layout.Selected(center)!;
        Require(untitled.Id == "untitled:1" && untitled.Title == "Untitled" && layout.Tabs(center).Count == before + 1, $"{name}: the first untitled tab is Untitled, selected, one tab added ({untitled.Id}, {untitled.Title}).");
        Pump(() => window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitled.Id) is not null, $"{name}: the untitled tab must show an editor.");
        var editor = window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitled.Id)!;
        Require(editor.IsUntitled && editor.Editor.Text.Length == 0 && !editor.HasPendingChanges && !window.CanSave, $"{name}: a new untitled tab is empty and clean.");
        Press(Key.N, command);
        Pump(() => layout.Tabs(center).Any(tab => tab.Id == "untitled:2"), $"{name}: a second Mod+N must open Untitled 2.");
        Require(layout.Selected(center)!.Title == "Untitled 2", $"{name}: the second tab is Untitled 2.");

        // Mod+W closes the active tab; a clean untitled tab closes at once.
        Press(Key.W, command);
        Require(layout.Tabs(center).All(tab => tab.Id != "untitled:2") && layout.Tabs(center).Any(tab => tab.Id == "untitled:1"), $"{name}: Mod+W must close exactly the active tab.");
        Require(!window.CanUndoClose(), $"{name}: an untitled tab has nothing to reopen.");

        // Mod+W with the keyboard in a side tool (the file tree) still closes the center's active tab.
        var side = layout.State.Groups.First(group => group.Region == "left");
        layout.Focus(side.Id);
        var tools = layout.Tabs(side.Id).Count;
        Press(Key.W, command);
        Require(layout.Tabs(side.Id).Count == tools && layout.Tabs(center).All(tab => tab.Id != "untitled:1"), $"{name}: Mod+W in a tool pane must close the center's active tab and keep the tool.");
        layout.Focus(center);

        // Reopen closed tab (Mod+Shift+T) brings back a closed file tab.
        layout.Open(new DockTab("shortcut-a", "a.txt", "source", "hello.txt"), true, center);
        layout.Open(new DockTab("shortcut-b", "b.txt", "source", "README.md"), true, center);
        layout.Focus(center);
        Press(Key.W, command);
        Require(layout.Tabs(center).All(tab => tab.Id != "shortcut-b"), $"{name}: Mod+W closed b.txt.");
        Press(Key.T, command | RawInputModifiers.Shift);
        Pump(() => layout.Tabs(center).Any(tab => tab.Id == "shortcut-b"), $"{name}: Mod+Shift+T must reopen the closed tab.");
        layout.Close(center, "shortcut-b");
        Require(window.CanUndoClose(), $"{name}: a closed file tab can be reopened.");

        // Tab chords: number, Ctrl+Tab and the platform's second spelling, with the keyboard inside an editor too.
        Press(Key.N, command); Press(Key.N, command);
        Pump(() => layout.Tabs(center).Count(tab => tab.Kind == WorkbenchWindow.UntitledKind) == 2, $"{name}: two untitled tabs for the switching checks.");
        var tabs = layout.NavigableTabs();
        Require(tabs.Count >= 3, $"{name}: {tabs.Count} tabs to switch between.");
        string Selected() => layout.Selected(layout.View.FocusedCenter)!.Id;
        for (var number = 2; number <= Math.Min(9, tabs.Count); number++)
        {
            Press(Key.D0 + number, command);
            Require(Selected() == tabs[number - 1].Id, $"{name}: Mod+{number} must select tab {number}, selected {Selected()}.");
        }
        var left = layout.State.LeftVisible;
        Press(Key.D1, command);
        Dispatcher.UIThread.RunJobs();
        Require(layout.State.LeftVisible != left, $"{name}: Mod+1 stays the left panel toggle.");
        Press(Key.D1, command);
        Press(Key.D2, command);
        Press(Key.D9, command);
        Require(Selected() == tabs[1].Id || tabs.Count < 9, $"{name}: Mod+9 past the last tab selects nothing.");
        Press(Key.D2, command);
        Press(Key.Tab, RawInputModifiers.Control);
        Require(Selected() == tabs[2].Id, $"{name}: Ctrl+Tab must select the next tab.");
        Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Require(Selected() == tabs[1].Id, $"{name}: Ctrl+Shift+Tab must select the previous tab.");
        Press(Key.D1, command);
        Press(Key.D2, command);
        Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Require(Selected() == tabs[^1].Id, $"{name}: Ctrl+Shift+Tab from the first tab must wrap to the last.");
        Press(Key.Tab, RawInputModifiers.Control);
        Require(Selected() == tabs[0].Id, $"{name}: Ctrl+Tab from the last tab must wrap to the first.");
        // The second spelling: Cmd+Shift+] and [ on macOS, Ctrl+PageDown and PageUp elsewhere.
        if (mac) { Press(Key.OemCloseBrackets, command | RawInputModifiers.Shift); Press(Key.OemOpenBrackets, command | RawInputModifiers.Shift); Press(Key.OemCloseBrackets, command | RawInputModifiers.Shift); }
        else { Press(Key.PageDown, RawInputModifiers.Control); Press(Key.PageUp, RawInputModifiers.Control); Press(Key.PageDown, RawInputModifiers.Control); }
        Require(Selected() == tabs[1].Id, $"{name}: the second spelling of next and previous tab must move one tab.");
        // A code editor takes Tab for itself; the chord still switches tabs while it holds the keyboard.
        var untitledTab = layout.Tabs(center).First(tab => tab.Kind == WorkbenchWindow.UntitledKind);
        layout.Select(center, untitledTab.Id);
        Pump(() => window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitledTab.Id) is not null, $"{name}: the untitled editor did not build.");
        var typed = window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitledTab.Id)!;
        typed.Editor.Focus();
        Dispatcher.UIThread.RunJobs();
        var at = Selected();
        Press(Key.Tab, RawInputModifiers.Control);
        Require(Selected() != at, $"{name}: Ctrl+Tab must switch tabs with the keyboard inside an editor.");

        // The keyboard sits in an editor right after a file tab closes: Mod+Shift+T still reopens it, and Mod+Z leaves the editor its own undo.
        layout.Select(center, untitledTab.Id);
        Pump(() => typed.IsEffectivelyVisible, $"{name}: the untitled editor is not shown.");
        typed.Editor.Focus();
        Dispatcher.UIThread.RunJobs();
        Require(window.FocusManager?.GetFocusedElement() is Avalonia.Visual inEditor && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<CodeDocumentView>(inEditor, true) is not null, $"{name}: the keyboard must be in the editor for this check.");
        layout.Close(center, "shortcut-a");
        layout.Select(center, untitledTab.Id);
        typed.Editor.Focus();
        Press(Key.Z, command);
        Require(layout.Tabs(center).All(tab => tab.Id != "shortcut-a"), $"{name}: Mod+Z with an editor focused must not reopen a tab.");
        Press(Key.T, command | RawInputModifiers.Shift);
        Pump(() => layout.Tabs(center).Any(tab => tab.Id == "shortcut-a"), $"{name}: Mod+Shift+T must reopen the tab with the keyboard in an editor.");
        layout.Select(center, untitledTab.Id);

        // Text typed into an untitled tab survives a rebuilt view and still counts as unsaved.
        typed.Editor.ReplaceRange(0, 0, "keep me");
        window.DropDocumentContent(window.WorkspaceRoot + ":" + untitledTab.Id);
        layout.Select(center, tabs[0].Id);
        layout.Select(center, untitledTab.Id);
        Pump(() => window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitledTab.Id) is { } rebuilt && rebuilt != typed, $"{name}: the untitled editor did not rebuild.");
        typed = window.Body<CodeDocumentView>(window.WorkspaceRoot + ":" + untitledTab.Id)!;
        Require(typed.Editor.Text == "keep me" && typed.HasPendingChanges, $"{name}: a rebuilt untitled tab keeps its text and stays unsaved ({typed.Editor.Text}).");
        typed.Editor.Focus();
        typed.Discard();

        // A dirty untitled tab asks before Mod+W closes it, and stays open while the question is open.
        layout.Select(center, untitledTab.Id);
        typed.Editor.ReplaceRange(0, 0, "draft");
        Pump(() => typed.HasPendingChanges && window.CanSave, $"{name}: typing in an untitled tab must make it dirty.");
        Press(Key.W, command);
        Pump(() => DialogWindow.On(window).Count > 0, $"{name}: Mod+W on a dirty untitled tab must ask to save.");
        Require(layout.Tabs(center).Any(tab => tab.Id == untitledTab.Id), $"{name}: the dirty tab stays open while the question is asked.");
        Click(DialogWindow.On(window).Single(), "Cancel");
        Pump(() => DialogWindow.On(window).Count == 0, $"{name}: the save question did not close.");
        Require(layout.Tabs(center).Any(tab => tab.Id == untitledTab.Id) && typed.Editor.Text == "draft", $"{name}: canceling the question keeps the tab and its text.");

        // Save from the question asks for a file name, writes the file through the host and swaps the tab for the file's own.
        Press(Key.W, command);
        Pump(() => DialogWindow.On(window).Count > 0, $"{name}: Mod+W on a dirty untitled tab must ask again.");
        Click(DialogWindow.On(window).Single(), "Save");
        Pump(() => DialogWindow.On(window).Any(dialog => Content(dialog).GetLogicalDescendants().OfType<TextBox>().Any(box => box.Name == "PathNameInput")), $"{name}: Save must ask for a file name.");
        var naming = DialogWindow.On(window).Single();
        var input = Content(naming).GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PathNameInput");
        var fileName = $"untitled-saved-{platform}.txt";
        input.Text = fileName;
        Dispatcher.UIThread.RunJobs();
        var confirm = Content(naming).GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "PathNameConfirm");
        Require(confirm.IsEnabled, $"{name}: a free file name can be confirmed.");
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(() => layout.Tabs(center).Any(tab => tab.Path == fileName) && layout.Tabs(center).All(tab => tab.Id != untitledTab.Id), $"{name}: Save As must open the file's tab and close the untitled one.");
        Require(!window.CanUndoClose(), $"{name}: Save As swaps the untitled tab for the file without offering to bring the untitled one back.");
        Require(File.ReadAllText(Path.Combine(window.WorkspaceRoot, fileName)) == "draft", $"{name}: Save As must write the typed text.");
        File.Delete(Path.Combine(window.WorkspaceRoot, fileName));

        // Keyboard shortcuts: the command opens Settings on the Keymap page, which lists the fixed shortcuts too.
        window.Run(WindowShortcuts.KeyboardShortcuts);
        Pump(() => window.OpenSettingsViews.Any(), $"{name}: Keyboard shortcuts must open Settings.");
        var fixedSave = Tereditor.UI.Panels.SettingsView.FixedShortcuts(platform).Single(item => item.Id == "Save");
        Require(fixedSave.Chord.Display(platform) == (mac ? "⌘S" : "Ctrl+S"), $"{name}: Save is a fixed shortcut shown as {fixedSave.Chord.Display(platform)}.");
        Require(Tereditor.UI.Panels.SettingsView.FixedShortcuts(platform).Any(item => item.Id == "Minimize") == mac, $"{name}: Minimize is a macOS shortcut only.");
        window.Close();
        Dispatcher.UIThread.RunJobs();

        // With no tab open Mod+W closes the window only on macOS.
        var bare = new WorkbenchWindow(new ProjectServices(root), root, new ProfileStore(root + "-shortcuts-bare-" + platform), E2E.E2eTerminals.Plain);
        bare.Show();
        Pump(() => bare.WorkspaceMounted, $"{name}: the second workspace did not mount.");
        bare.Activate();
        foreach (var group in bare.Layout.State.Groups.Where(group => group.Region == "center").ToArray())
            foreach (var tab in bare.Layout.Tabs(group.Id).Where(tab => !tab.IsTool).ToArray()) bare.Layout.Close(group.Id, tab.Id);
        bare.Layout.Focus(bare.Layout.View.FocusedCenter);
        Dispatcher.UIThread.RunJobs();
        Require(bare.Layout.NavigableTabs().Count == 0, $"{name}: the bare window has no document tab.");
        // Settings holds the window: Close Tab from a menu must neither close the window nor reach what is behind.
        bare.ShowSettings();
        Pump(() => bare.OpenSettingsViews.Any(), $"{name}: Settings did not open on the bare window.");
        bare.Commands.Close(bare); Dispatcher.UIThread.RunJobs();
        Require(bare.IsVisible, $"{name}: Close Tab with Settings open must leave the window alone.");
        bare.OpenSettingsViews.First().Close();
        Pump(() => !bare.OpenSettingsViews.Any(), $"{name}: Settings did not close.");
        bare.KeyPress(Key.W, command, PhysicalKey.W, null); Dispatcher.UIThread.RunJobs();
        if (mac) Pump(() => !bare.IsVisible, $"{name}: Cmd+W with no tab must close the window on macOS.");
        else
        {
            Require(bare.IsVisible, $"{name}: Ctrl+W with no tab must leave the window open on Windows and Linux.");
            bare.Close();
        }
        Dispatcher.UIThread.RunJobs();

        KeyEventArgs Event(Key key, RawInputModifiers modifiers) => new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            PhysicalKey = Physical(key),
            KeyModifiers = (modifiers.HasFlag(RawInputModifiers.Meta) ? KeyModifiers.Meta : 0) | (modifiers.HasFlag(RawInputModifiers.Control) ? KeyModifiers.Control : 0) |
                (modifiers.HasFlag(RawInputModifiers.Alt) ? KeyModifiers.Alt : 0) | (modifiers.HasFlag(RawInputModifiers.Shift) ? KeyModifiers.Shift : 0)
        };
    }
}