using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>Agent-owned attachment behavior on a terminal accessory. The workbench resolves drops to host paths.</summary>
public sealed class FileDrop : AvaloniaObject
{
    private FileDrop() { }

    /// <summary>Whether this accessory currently represents an agent that accepts attachments.</summary>
    public static readonly AttachedProperty<Func<bool>?> AcceptsProperty =
        AvaloniaProperty.RegisterAttached<FileDrop, Control, Func<bool>?>("Accepts");

    /// <summary>Inserts the resolved paths into the agent's prompt, without submitting it.</summary>
    public static readonly AttachedProperty<Action<IReadOnlyList<string>>?> AttachProperty =
        AvaloniaProperty.RegisterAttached<FileDrop, Control, Action<IReadOnlyList<string>>?>("Attach");

    /// <summary>
    /// Inserts one absolute host path into the agent's prompt as text at the caret, quoted for that prompt, without submitting it.
    /// Set by an agent terminal or chat composer that takes dragged workspace paths; the path stays absolute where
    /// <see cref="AttachProperty"/> would shorten it against the agent's directory or make an attachment of it.
    /// </summary>
    public static readonly AttachedProperty<Action<string>?> InsertPathProperty =
        AvaloniaProperty.RegisterAttached<FileDrop, Control, Action<string>?>("InsertPath");

    /// <summary>Set by the workbench while a valid drag is over the control; the control paints its own highlight.</summary>
    public static readonly AttachedProperty<bool> ActiveProperty =
        AvaloniaProperty.RegisterAttached<FileDrop, Control, bool>("Active");
}