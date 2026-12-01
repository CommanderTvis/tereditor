using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The confirmation an agent pane shows before it installs, removes or deletes something: a title, a plain explanation, the exact facts
/// (source, command, path) in code type, and Cancel beside the action. Cancel has the focus, so Enter never confirms by accident.
/// </summary>
public static class AgentConfirm
{
    /// <summary>The name of the confirming button, for checks.</summary>
    public const string AcceptName = "AgentConfirmAccept";
    /// <summary>The name of the Cancel button, for checks.</summary>
    public const string CancelName = "AgentConfirmCancel";

    /// <summary>True when the user pressed <paramref name="action"/>. Escape, Cancel and closing the dialog answer no.</summary>
    /// <param name="tag">The dialog's tag, so checks can find it.</param>
    public static async Task<bool> ShowAsync(Window owner, string title, string explanation, IReadOnlyList<(string Label, string Value)> facts, string action, string tag)
    {
        var dialog = DialogWindow.Create(title, 520);
        dialog.Tag = tag;
        dialog.FindControl<TextBlock>("DialogExplanation")!.Text = explanation;
        var fields = dialog.FindControl<StackPanel>("DialogFields")!;
        foreach (var (label, value) in facts)
            fields.Children.Add(new SelectableTextBlock { Text = $"{label}: {value}", FontFamily = Ui.CodeFont, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.TextBrush });
        var confirmed = false;
        var actions = dialog.FindControl<StackPanel>("DialogActions")!;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.Name = CancelName;
        actions.Children.Add(cancel);
        var accept = Ui.Button(action, () => { confirmed = true; dialog.Close(); });
        accept.Name = AcceptName;
        actions.Children.Add(accept);
        dialog.Opened += (_, _) => cancel.Focus();
        await dialog.ShowDialog(owner);
        return confirmed;
    }
}