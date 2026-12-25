using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// How a companion pane's content and the pane around it share the close control. The pane draws a small × in a slim row of its own above
/// the content, or, stacked below a narrow tab's body, at the right end of the companion selector's row directly above it, so nothing in the content can sit under it, whatever it right-aligns. A content with a header row of its own sets <see cref="OwnsCloseProperty"/> and draws the
/// one × there, so the pane draws none.
/// </summary>
public static class CompanionChrome
{
    /// <summary>True on a companion's content that draws its own close control in its header.</summary>
    public static readonly AttachedProperty<bool> OwnsCloseProperty = AvaloniaProperty.RegisterAttached<Control, bool>("OwnsClose", typeof(CompanionChrome));

    public static bool GetOwnsClose(Control control) => control.GetValue(OwnsCloseProperty);

    public static void SetOwnsClose(Control control, bool value) => control.SetValue(OwnsCloseProperty, value);
}