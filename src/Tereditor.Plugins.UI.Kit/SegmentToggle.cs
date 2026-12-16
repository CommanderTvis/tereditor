using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// One option of a segmented switch (List | Tree). The selected option stays selected: a click, Space or Enter on it does nothing,
/// and the arrow keys move the selection to the neighboring option of the same parent panel. Set <see cref="Exclusive"/> to false
/// for a standalone on/off toggle that looks like a segment.
/// </summary>
public sealed class SegmentToggle : ToggleButton
{
    /// <summary>True (the default) when this option belongs to a group that always keeps one option selected.</summary>
    public bool Exclusive { get; set; } = true;

    /// <summary>Styled and templated as a plain <see cref="ToggleButton"/>.</summary>
    protected override Type StyleKeyOverride => typeof(ToggleButton);

    /// <summary>Selects this option as a user would: focus it and run its click handlers, unless it is already selected.</summary>
    public void Choose()
    {
        Focus();
        OnClick();
    }

    /// <inheritdoc />
    protected override void OnClick()
    {
        // Already selected: no toggle and no click, so nothing re-runs or gets saved.
        if (Exclusive && IsChecked == true) return;
        base.OnClick();
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Exclusive && e.KeyModifiers == KeyModifiers.None && e.Key is Key.Left or Key.Up or Key.Right or Key.Down && Parent is Panel panel)
        {
            var options = panel.Children.OfType<SegmentToggle>().Where(option => option.Exclusive && option.IsVisible && option.IsEnabled).ToList();
            var at = options.IndexOf(this);
            if (at >= 0 && options.Count > 1)
            {
                // The ends stop: the selection does not wrap, and never ends up empty.
                var next = e.Key is Key.Left or Key.Up ? at - 1 : at + 1;
                if (next >= 0 && next < options.Count) options[next].Choose();
                e.Handled = true;
                return;
            }
        }
        base.OnKeyDown(e);
    }
}

/// <summary>Segment helpers.</summary>
public static class SegmentToggleExtensions
{
    /// <summary>Makes a <see cref="Ui.Segment"/> a standalone on/off toggle: clicking it when checked unchecks it.</summary>
    public static ToggleButton Standalone(this ToggleButton segment)
    {
        if (segment is SegmentToggle option) option.Exclusive = false;
        return segment;
    }
}