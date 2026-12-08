using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// How a companion pane's content and the pane around it share the close control. The pane floats a small × in its top-right corner
/// over the content, which costs no row. A content with a header row of its own sets <see cref="OwnsCloseProperty"/> and draws the
/// one × there, so the pane draws none.
/// </summary>
public static class CompanionChrome
{
    /// <summary>True on a companion's content that draws its own close control in its header.</summary>
    public static readonly AttachedProperty<bool> OwnsCloseProperty = AvaloniaProperty.RegisterAttached<Control, bool>("OwnsClose", typeof(CompanionChrome));

    public static bool GetOwnsClose(Control control) => control.GetValue(OwnsCloseProperty);

    public static void SetOwnsClose(Control control, bool value) => control.SetValue(OwnsCloseProperty, value);
}