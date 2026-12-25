using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The place of the refresh button in one row of a tab. With a child (a heading or a line of text) it keeps the child's height and takes
/// the button's width off its right end; empty, it is the button's width inside a row that is tall enough already. It takes no room unless
/// the <see cref="RefreshHost"/> above it holds the button.
/// </summary>
public sealed class RefreshSlot : Panel
{
    internal const double Size = 24;
    private const double Gap = 4;
    private RefreshHost? host;

    /// <summary>Creates an empty slot.</summary>
    public RefreshSlot() { }

    /// <summary>Creates a slot in the row of <paramref name="content"/>.</summary>
    public RefreshSlot(Control content) => Children.Add(content);

    /// <summary>A title whose next line sits right under it: the row is as high as the button, so the button covers nothing there.</summary>
    public static RefreshSlot Title(Control title)
    {
        title.VerticalAlignment = VerticalAlignment.Center;
        return new RefreshSlot(title) { MinHeight = Size };
    }

    /// <summary>Puts the slot in the row of the first child of <paramref name="section"/>, its heading.</summary>
    public static void Claim(Panel section)
    {
        var heading = section.Children[0];
        section.Children.RemoveAt(0);
        section.Children.Insert(0, new RefreshSlot(heading));
    }

    /// <summary>Puts an empty slot at the right end of a settings toolbar (<c>ScopedSetting.SettingsToolbar</c>).</summary>
    public static void ClaimToolbar(Control toolbar)
    {
        var slot = new RefreshSlot { Margin = new Thickness(4, 0, 0, 0) };
        DockPanel.SetDock(slot, Dock.Right);
        ((DockPanel)((Border)toolbar).Child!).Children.Insert(0, slot);
    }

    /// <summary>Where the button goes, in <paramref name="relativeTo"/>'s coordinates: at the right end, centered on the first line.</summary>
    internal Rect? Target(Visual relativeTo)
    {
        if (this.TranslatePoint(default, relativeTo) is not { } origin) return null;
        var (start, line) = Children.Count > 0 ? (Children[0].Bounds.Top, Children[0].Bounds.Height) : (0, Bounds.Height);
        if (Children.Count > 0 && Children[0] is TextBlock { TextLayout.TextLines: [var first, ..] }) line = first.Height;
        var top = start + (line - Size) / 2;
        // A heading is lower than the button, which must not reach into the row under it: that row starts the section's spacing below the
        // slot. The slot's height, not the text's line, which can be a fraction under it.
        if (Children.Count > 0 && Bounds.Height < Size) top = Math.Min(top, Bounds.Height + ((Parent as StackPanel)?.Spacing ?? Gap) - Size);
        // A row as high as the button holds all of it.
        else top = Math.Max(0, top);
        return new Rect(origin.X + Bounds.Width - Size, Math.Floor(origin.Y + top), Size, Size);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        host = this.FindAncestorOfType<RefreshHost>();
        host?.Add(this);
        InvalidateMeasure();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        host?.Remove(this);
        host = null;
    }

    private bool Holds => host?.HasButton == true;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return new Size(Holds ? Size : 0, 0);
        var reserve = Holds ? Size + Gap : 0;
        Children[0].Measure(availableSize.WithWidth(Math.Max(0, availableSize.Width - reserve)));
        return Children[0].DesiredSize.WithWidth(Children[0].DesiredSize.Width + reserve);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count > 0) Children[0].Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - (Holds ? Size + Gap : 0)), finalSize.Height));
        return finalSize;
    }
}

/// <summary>
/// Holds a part of an agent pane and, while that part is shown, the pane's <see cref="RefreshButton"/>, laid over the <see cref="RefreshSlot"/>
/// inside it. The rows around the slot are built again on each read; the button stays where it is in the tree, so it keeps its turn, focus
/// and tooltip.
/// </summary>
public sealed class RefreshHost : Panel
{
    private readonly List<RefreshSlot> slots = [];
    private Rect placed;

    /// <summary>Creates an empty host.</summary>
    public RefreshHost() => LayoutUpdated += (_, _) =>
    {
        if (Button is not null && Target() is { } target && target != placed) InvalidateArrange();
    };

    /// <summary>Creates a host of <paramref name="content"/>.</summary>
    public RefreshHost(Control content) : this() => Children.Add(content);

    private RefreshButton? Button => Children.OfType<RefreshButton>().FirstOrDefault();

    internal bool HasButton => Button is not null;

    /// <summary>Moves <paramref name="button"/> here, from another host if it is in one.</summary>
    public void Take(RefreshButton button)
    {
        if (button.Parent == this) return;
        if (button.Parent is RefreshHost other)
        {
            other.Children.Remove(button);
            other.Invalidate();
        }
        // First, so that it comes before the tab's own controls in the keyboard's order.
        button.ZIndex = 1;
        Children.Insert(0, button);
        Invalidate();
    }

    private void Invalidate()
    {
        foreach (var slot in slots) slot.InvalidateMeasure();
        InvalidateArrange();
    }

    internal void Add(RefreshSlot slot) => slots.Add(slot);

    internal void Remove(RefreshSlot slot) => slots.Remove(slot);

    private Rect? Target() => slots.LastOrDefault(slot => slot.IsEffectivelyVisible)?.Target(this);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = default(Size);
        foreach (var child in Children)
        {
            child.Measure(availableSize);
            if (child is not RefreshButton) size = new(Math.Max(size.Width, child.DesiredSize.Width), Math.Max(size.Height, child.DesiredSize.Height));
        }
        return size;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            if (child is not RefreshButton) child.Arrange(new Rect(finalSize));
        if (Button is { } button)
        {
            placed = Target() ?? placed;
            button.Arrange(placed);
        }
        return finalSize;
    }
}