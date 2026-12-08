using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Tereditor.Scintilla;

namespace Tereditor.UI.Editor;

/// <summary>The language actions' chords and menu items, shared by the file editor and the diff view.</summary>
internal static class LanguageKeys
{
    /// <summary>Runs an operation when its keymap action's chord is pressed in <paramref name="editor"/> while <paramref name="serves"/> holds.</summary>
    internal static void Attach(ScintillaEditor editor, IEnumerable<(string Label, string Operation, string ActionId)> operations, Func<bool> serves, Action<string> run)
    {
        var listed = operations.ToArray();
        editor.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // The chords are the active keymap's.
            if (ActiveKeymap.Recording || !serves()) return;
            foreach (var (_, operation, actionId) in listed)
            {
                if (!ActiveKeymap.Matches(actionId, e)) continue;
                e.Handled = true;
                run(operation);
                return;
            }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>One language menu item, built as its menu opens so it shows its action's active chord.</summary>
    internal static MenuItem Item(string label, string operation, string actionId, Action<string> run)
    {
        var item = Ui.Menu(label, () => run(operation));
        if (ActiveKeymap.Gesture(actionId) is { Key: not Key.None } gesture) item.InputGesture = gesture;
        item.Name = "Language_" + operation; item.Tag = "lsp";
        return item;
    }

    /// <summary>Removes the items <see cref="Item"/> and their separator added to <paramref name="menu"/>.</summary>
    internal static void Remove(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<Control>().Where(item => Equals(item.Tag, "lsp")).ToArray()) menu.Items.Remove(item);
    }
}