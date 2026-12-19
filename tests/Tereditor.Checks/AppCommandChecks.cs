using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Core;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class AppCommandChecks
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

    private static void Wait(int milliseconds)
    {
        var until = Awake.Now.AddMilliseconds(milliseconds);
        while (Awake.Now < until) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
    }

    internal static void Run(string root)
    {
        var mac = OperatingSystem.IsMacOS();
        var command = mac ? RawInputModifiers.Meta : RawInputModifiers.Control;
        var window = new WorkbenchWindow(new ProjectServices(root), root, new ProfileStore(root + "-app-commands"), E2E.E2eTerminals.Plain);
        var quits = 0;
        window.Commands.Shutdown = () => quits++;
        window.Show();
        Pump(() => window.WorkspaceMounted, "App command workspace did not mount.");
        var hint = window.GetLogicalDescendants().OfType<Border>().Single(item => item.Name == "QuitHintOverlay");
        var layout = window.Layout;

        // Every chord in the shared table reaches its own command, and the platform command modifier is the host's.
        Require(CommandKeys.Modifier == (mac ? KeyModifiers.Meta : KeyModifiers.Control), "The command modifier must be Meta on macOS and Control elsewhere.");
        foreach (var shortcut in WindowShortcuts.All)
        {
            var chord = shortcut.Gesture;
            // Go to tab 1 has no chord: Mod+1 is the left panel.
            if (chord.Key == Key.None) continue;
            var reached = window.ShortcutFor(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = chord.Key, KeyModifiers = chord.KeyModifiers });
            // Search and Go to file are disabled at the Welcome screen, where its chord reaches nothing.
            // Preferences has its own chord on macOS only. Undo and redo close act only with a closed tab to reopen. Find in Chat acts only in a focused chat.
            Require(reached == shortcut || (shortcut == WindowShortcuts.SearchWorkspace || shortcut == WindowShortcuts.GoToFile || shortcut == WindowShortcuts.Settings && !mac ||
                shortcut == WindowShortcuts.UndoClose || shortcut == WindowShortcuts.RedoClose || shortcut == WindowShortcuts.FindInChat) && reached is null, $"The {shortcut.Id} chord must reach its own command, reached {reached?.Id ?? "none"}.");
        }
        Require(window.ShortcutFor(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.O, KeyModifiers = KeyModifiers.None }) is null, "A bare letter is not a window chord.");
        void Press(Key key, RawInputModifiers modifiers, PhysicalKey physical) { window.KeyPress(key, modifiers, physical, null); Dispatcher.UIThread.RunJobs(); }
        void Release(Key key, RawInputModifiers modifiers, PhysicalKey physical) { window.KeyRelease(key, modifiers, physical, null); Dispatcher.UIThread.RunJobs(); }

        if (AppCommands.QuitChordAvailable)
        {
            window.Activate();
            Press(Key.Q, command, PhysicalKey.Q); Release(Key.Q, command, PhysicalKey.Q);
            Require(hint.IsVisible && quits == 0, "A quit tap must show the hint and leave the app running.");
            Wait(700);
            Require(!hint.IsVisible && quits == 0, "An unconfirmed quit tap must hide the hint without quitting.");

            Press(Key.Q, command, PhysicalKey.Q); Release(Key.Q, command, PhysicalKey.Q); Wait(80);
            Press(Key.Q, command, PhysicalKey.Q); Press(Key.Q, command, PhysicalKey.Q);
            Require(quits == 0, "Key repeat and an unreleased double press must not quit.");
            Release(Key.Q, command, PhysicalKey.Q);
            Pump(() => quits == 1, "Releasing a double press must quit once.");

            quits = 0; window.Commands.Reset();
            Wait(100);
            Press(Key.Q, command, PhysicalKey.Q);
            Pump(() => hint.IsVisible, "A held quit key must show its hint.");
            Wait(1300);
            Require(quits == 0, "A hold must not quit before release.");
            Release(Key.Q, command, PhysicalKey.Q);
            Pump(() => quits == 1, "Releasing a held quit must quit once.");
        }
        quits = 0; window.Commands.Reset();
        Press(Key.F4, RawInputModifiers.Alt, PhysicalKey.F4);
        Require(quits == 0 && !hint.IsVisible, "Alt+F4 must stay the ordinary close, outside the gesture.");
        window.Commands.QuitNow();
        Require(quits == 1, "Explicit quit must be direct.");

        bool Has(string id) => layout.Tabs(layout.View.FocusedCenter).Any(tab => tab.Id == id);
        var center = layout.View.FocusedCenter;
        layout.Open(new DockTab("close-a", "a.txt", "source", "hello.txt"), true, center);
        layout.Open(new DockTab("close-b", "b.txt", "source", "README.md"), true, center);
        layout.Focus(center);
        Press(Key.W, command, PhysicalKey.W);
        Require(!Has("close-b") && Has("close-a"), "Mod+W must close exactly the selected tab of the focused group.");

        // Opening a file from the tree leaves the keyboard in a tool pane: Mod+W still closes the center's active tab and never the tool.
        var side = layout.State.Groups.First(group => group.Region == "left");
        layout.Focus(side.Id);
        var tools = layout.Tabs(side.Id).Count;
        Press(Key.W, command, PhysicalKey.W);
        Require(layout.Tabs(side.Id).Count == tools && !Has("close-a"), "Mod+W on a tool must close the center's active tab and keep the tool.");
        layout.Open(new DockTab("close-a", "a.txt", "source", "hello.txt"), true, center);
        layout.Fold(side.Id); layout.Focus(side.Id);
        Press(Key.W, command, PhysicalKey.W);
        Require(layout.Tabs(side.Id).Count == tools && !Has("close-a"), "Mod+W on a folded group must close the center's active tab.");
        layout.Open(new DockTab("close-a", "a.txt", "source", "hello.txt"), true, center);
        layout.Fold(side.Id); layout.Visible("left", false); layout.Focus(side.Id);
        Press(Key.W, command, PhysicalKey.W);
        Require(layout.Tabs(side.Id).Count == tools && !Has("close-a"), "Mod+W in a hidden region must close the center's active tab.");
        layout.Open(new DockTab("close-a", "a.txt", "source", "hello.txt"), true, center);
        layout.Visible("left", true);
        layout.Focus(center);

        // Preferences' chord is a macOS convention; elsewhere Settings opens from its button.
        if (OperatingSystem.IsMacOS()) Press(Key.OemComma, command, PhysicalKey.Comma);
        else window.ShowSettings();
        Pump(() => window.OpenSettingsViews.Any(), "Settings did not open.");
        Press(Key.W, command, PhysicalKey.W);
        Pump(() => !window.OpenSettingsViews.Any(), "Mod+W did not dismiss Settings.");
        Require(window.IsVisible && Has("close-a"), "Dismissing Settings with Mod+W must not close the window or a tab.");

        // Mod+F reaches Find in Chat only while a find scope (a chat) holds the focus: with the focus anywhere else the window leaves it alone.
        var finds = 0;
        var probeBox = new TextBox { Name = "FindScopeProbeInput" };
        var probe = new FindScopeProbe(() => finds++) { Child = probeBox };
        var overlay = Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(window)!;
        overlay.Children.Add(probe);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        var outside = window.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Focusable && control.IsEffectivelyVisible && control != probeBox && control.Name != "FindScopeProbeInput");
        outside?.Focus();
        Press(Key.F, command, PhysicalKey.F);
        Require(outside is not null && finds == 0, $"Mod+F with the focus outside a chat ({outside?.GetType().Name}) must not open Find in Chat.");
        probeBox.Focus();
        Press(Key.F, command, PhysicalKey.F);
        Require(finds == 1, "Mod+F with the focus in a chat must open its find bar.");
        // The other platform's spelling: Command-F on macOS, Ctrl+F elsewhere.
        var other = mac ? Tereditor.Host.Abstractions.KeymapPlatform.Other : Tereditor.Host.Abstractions.KeymapPlatform.Mac;
        ActiveKeymap.SetPlatform(other);
        try
        {
            Press(Key.F, mac ? RawInputModifiers.Control : RawInputModifiers.Meta, PhysicalKey.F);
            Require(finds == 2, $"Find in Chat is Mod+F in the {other} keymap too.");
        }
        finally { ActiveKeymap.SetPlatform(null); }
        overlay.Children.Remove(probe);

        KeyEventArgs Event(Key key, PhysicalKey physical, string? symbol, KeyModifiers modifiers) =>
            new() { RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical, KeySymbol = symbol, KeyModifiers = modifiers };
        var modifier = mac ? KeyModifiers.Meta : KeyModifiers.Control;
        Require(AppCommands.Matches(Event(Key.Q, PhysicalKey.Q, "q", modifier), 'Q'), "A typed Latin Q must match.");
        Require(AppCommands.Matches(Event(Key.None, PhysicalKey.Q, "й", modifier), 'Q'), "A non-Latin layout must fall back to the physical Q key.");
        Require(!AppCommands.Matches(Event(Key.X, PhysicalKey.Q, "x", modifier), 'Q'), "A Latin layout that types another letter on the Q position must not match.");
        Require(!AppCommands.Matches(Event(Key.Q, PhysicalKey.Q, "q", modifier | KeyModifiers.Shift), 'Q'), "Extra modifiers must not match the chord.");
        window.Close();
    }

    private sealed class FindScopeProbe(Action open) : Avalonia.Controls.Decorator, IFindScope
    {
        public void OpenFind() => open();
    }
}