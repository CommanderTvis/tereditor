using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The one popup family of the chat's hand-built popups (the model search, past conversations, skills, send options, usage): one container with a muted
/// header, list rows with the same insets and the same hover and selected wash, and a fixed check column that marks the current value without resizing
/// the row. The plain pickers (model, effort, permission mode, attach, "+") are menus, see <see cref="Menu"/>.
/// </summary>
internal static class ChatPopup
{
    /// <summary>The height of a one-line picker row, and the width of the column that holds the check mark.</summary>
    internal const double RowHeight = 26, CheckWidth = 16;

    /// <summary>The tallest a block of code, a command or a tool's input or output grows in a panel or a tooltip before it scrolls or is cut.</summary>
    internal const double CodeMaxHeight = 160;

    /// <summary>The longest text a tooltip shows; a longer command or script is cut with an ellipsis.</summary>
    internal const int TipMaxChars = 600;

    /// <summary>A tooltip for a command, path or other code: monospaced at normal weight, a bounded width and height, a truncated preview of a long text.</summary>
    internal static ToolTip CodeTip(string text)
    {
        var shown = text.Length <= TipMaxChars ? text : text[..TipMaxChars].TrimEnd() + "\u2026";
        var block = new TextBlock { Name = "ChatCodeTip", Text = shown, FontFamily = Ui.CodeFont, FontWeight = FontWeight.Normal, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.TextBrush };
        return new ToolTip { Content = block, MaxWidth = 520, MaxHeight = CodeMaxHeight + 40, Padding = new Thickness(8, 6) };
    }

    /// <summary>The horizontal inset of a row's content, and of every label that lines up with it.</summary>
    internal const double RowInset = 8;

    /// <summary>The same space on all four sides between a popup's border and what it holds.</summary>
    internal static readonly Thickness ContainerPadding = new(6);

    internal static readonly Thickness RowPadding = new(RowInset, 2);

    /// <summary>The space between the composer and a popup above it.</summary>
    internal const double AnchorGap = 4;

    /// <summary>The one surface every popup of the chat is drawn on; lists and rows inside it have none of their own.</summary>
    internal static IBrush Surface => Ui.Surface;

    private static readonly SolidColorBrush raised = new();

    /// <summary>The composer's surface: a step lighter than the page in every theme (the page tone mixed toward the lightest of the hover and elevated tones), the page tone itself when no tone is lighter.</summary>
    internal static IBrush Raised => raised;

    static ChatPopup()
    {
        Ui.ThemeChanged += RefreshRaised;
        RefreshRaised();
    }

    private static void RefreshRaised()
    {
        static double Lum(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        var page = ((ISolidColorBrush)Ui.Surface).Color;
        var lighter = new[] { ((ISolidColorBrush)Ui.Hover).Color, ((ISolidColorBrush)Ui.Elevated).Color }.MaxBy(Lum);
        if (Lum(lighter) <= Lum(page)) { raised.Color = page; return; }
        static byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * 0.6);
        raised.Color = Color.FromRgb(Mix(page.R, lighter.R), Mix(page.G, lighter.G), Mix(page.B, lighter.B));
    }

    /// <summary>A list on the popup surface: no fill of its own, rows as tall as their text with a horizontal inset, and the hover and selected washes (rounded like the rows) as the only fills.</summary>
    internal static ListBox Rows(ListBox list)
    {
        list.Background = Brushes.Transparent;
        list.BorderThickness = new Thickness(0);
        list.Padding = new Thickness(0);
        list.Styles.Add(new Style(x => x.OfType<ListBox>().Template().OfType<ScrollViewer>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent) }
        });
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, RowPadding),
                new Setter(Layoutable.MinHeightProperty, 0d),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4))
            }
        });
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.CornerRadiusProperty, new CornerRadius(4)) }
        });
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Ui.Hover) }
        });
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Ui.Selected) }
        });
        return list;
    }

    /// <summary>The popup's frame: the surface, the border and the corner radius from the tokens, the same padding on every side. A popup inherits no font, so the frame sets it.</summary>
    internal static Border Frame(string name, Control child)
    {
        var frame = new Border
        {
            Name = name,
            Background = Surface,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = ContainerPadding,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = child
        };
        Avalonia.Controls.Documents.TextElement.SetFontFamily(frame, Ui.InterfaceFont);
        return frame;
    }

    /// <summary>A small muted label on the popup surface, its text lined up with the rows' text.</summary>
    internal static TextBlock Header(string name, string text) => new()
    {
        Name = name,
        Text = text,
        FontSize = 11,
        Foreground = Ui.Muted,
        Margin = new Thickness(RowInset, 0, 0, 0)
    };

    /// <summary>The popup's container: the frame with a small muted header label over the body.</summary>
    internal static Border Container(string name, string header, params Control[] body)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(Header(name + "Header", header));
        foreach (var control in body) stack.Children.Add(control);
        return Frame(name, stack);
    }

    /// <summary>A search box of a popup: its placeholder in the muted tone, whatever the control theme says.</summary>
    internal static TextBox Search(TextBox box)
    {
        box.PlaceholderForeground = Ui.Muted;
        return box;
    }

    /// <summary>Shows a flyout whose content is a <see cref="Frame"/>: the presenter's own chrome is taken away once it opens.</summary>
    internal static void Show(Flyout flyout, Control target)
    {
        Track(flyout);
        flyout.ShowAt(target);
    }

    /// <summary>The same, for a popup that opens by <paramref name="button"/> and stays put when the button moves (<see cref="PinnedFlyout"/>).</summary>
    internal static void ShowPinned(Flyout flyout, Control button, Control holder)
    {
        Track(flyout);
        PinnedFlyout.Show(flyout, button, holder);
    }

    private static void Track(Flyout flyout)
    {
        flyout.Opened += (_, _) => Bare(flyout);
        shown.Add(flyout);
        flyout.Closed += (_, _) => shown.Remove(flyout);
    }

    private static readonly List<Flyout> shown = [];
    private static readonly List<ContextMenu> menus = [];

    /// <summary>The flyouts this chat opened that are still showing; the checks look here, as a flyout lives outside the view's tree.</summary>
    internal static IReadOnlyList<Flyout> Shown => shown;

    /// <summary>Closes every popup and menu this chat opened that is still showing.</summary>
    internal static void CloseAll()
    {
        foreach (var flyout in shown.ToArray()) flyout.Hide();
        foreach (var menu in menus.ToArray()) menu.Close();
    }

    /// <summary>
    /// A picker menu of the chat (model, effort, permission mode, attach, "+"): the app's own <see cref="ContextMenu"/> on the elevated surface, as the
    /// Settings theme menu draws it, so rows, submenus, check and radio marks, keyboard navigation and accessibility are the platform's.
    /// </summary>
    internal static ContextMenu Menu(string name)
    {
        var menu = new ContextMenu
        {
            Name = name,
            Placement = PlacementMode.TopEdgeAlignedLeft,
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Foreground = Ui.TextBrush,
            FontFamily = Ui.InterfaceFont,
            FontWeight = Ui.InterfaceWeight
        };
        menu.Resources["MenuFlyoutItemBackgroundPointerOver"] = Ui.Hover;
        menu.Resources["MenuFlyoutItemBackgroundPressed"] = Ui.Hover;
        menu.Resources["MenuFlyoutItemForegroundPointerOver"] = Ui.TextBrush;
        return menu;
    }

    /// <summary>Opens a picker menu from the control it belongs to; the control holds it only while it is open, so a right click never finds a stale one.</summary>
    internal static void ShowMenu(ContextMenu menu, Control target)
    {
        target.ContextMenu = menu;
        menus.Add(menu);
        menu.Closed += (_, _) =>
        {
            menus.Remove(menu);
            if (ReferenceEquals(target.ContextMenu, menu)) target.ContextMenu = null;
        };
        menu.Open(target);
    }

    /// <summary>A menu row: its label, an optional muted detail after it, an optional icon, the label as its accessible name.</summary>
    internal static MenuItem Item(string name, string label, Action run, string? detail = null, string? tip = null, Control? icon = null, bool submenu = false, bool chevronSlot = false)
    {
        var item = Ui.Menu(label, run);
        item.Name = name;
        object header = detail is { Length: > 0 } ? Labelled(label, detail) : label;
        // A row that opens a further list draws a chevron at its right edge like Effort's, which the theme draws only for a row that holds items; a menu whose
        // other rows show a hint reserves the slot on them too, so every hint ends at one edge.
        item.Header = submenu || chevronSlot ? WithChevron(header, submenu) : header;
        item.MinHeight = RowHeight;
        if (icon is not null) item.Icon = Slot(icon);
        // A row's tip opens beside the menu, not below the row where it would cover the composer under the menu.
        if ((tip ?? detail) is { Length: > 0 } text)
        {
            ToolTip.SetPlacement(item, PlacementMode.RightEdgeAlignedTop);
            ToolTip.SetHorizontalOffset(item, Ui.TooltipGap);
            ToolTip.SetTip(item, text);
        }
        Avalonia.Automation.AutomationProperties.SetName(item, label);
        return item;
    }

    /// <summary>
    /// A row that opens a real submenu: it draws the same chevron as <see cref="Item"/> with <c>submenu: true</c> (which only opens a popup), so both kinds of
    /// row look alike. The theme's own chevron is hidden, since its glyph and edge differ.
    /// </summary>
    internal static MenuItem SubmenuItem(string name, string label, string? detail, IEnumerable<MenuItem> items)
    {
        var item = new MenuItem { Name = name, Header = WithChevron(detail is { Length: > 0 } ? Labelled(label, detail) : label, true), MinHeight = RowHeight };
        Avalonia.Automation.AutomationProperties.SetName(item, label);
        foreach (var child in items) item.Items.Add(child);
        item.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Avalonia.Controls.Shapes.Path>("PART_ChevronPath") is { } theme) theme.IsVisible = false;
        };
        return item;
    }

    private static Control WithChevron(object? header, bool shown)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        row.Children.Add(header as Control ?? new TextBlock { Text = header as string, VerticalAlignment = VerticalAlignment.Center });
        var slot = new Border { Name = shown ? "ChatMenuChevron" : "ChatMenuChevronSlot", Width = 10, VerticalAlignment = VerticalAlignment.Center, Child = shown ? Ui.Icon("arrowRight", Ui.Muted, 10) : null };
        Grid.SetColumn(slot, 1);
        row.Children.Add(slot);
        return row;
    }

    /// <summary>The icon slot every icon row shares: the width of the check column, the icon centered in it.</summary>
    internal static Border Slot(Control? icon) => new()
    {
        Name = "ChatMenuIconSlot",
        Width = CheckWidth,
        Height = CheckWidth,
        Child = icon,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    /// <summary>A switch row: the mark sits in the same icon slot and at the same size as the icons of the other rows, so labels and details line up.</summary>
    internal static MenuItem CheckItem(string name, string label, bool on, Action run, string? detail = null, string? tip = null)
    {
        var item = Item(name, label, run, detail, tip, on ? Ui.Icon("check", Ui.Accent, 12) : null);
        if (!on) item.Icon = Slot(null);
        item.IsChecked = on;
        return item;
    }

    /// <summary>One value of a picker: a radio row, checked when it is the value in force.</summary>
    internal static MenuItem Choice(string name, string label, bool current, Action run, string? detail = null)
    {
        var item = Item(name, label, run, detail);
        item.ToggleType = MenuItemToggleType.Radio;
        item.IsChecked = current;
        return item;
    }

    /// <summary>A row header of a label and a muted detail after it, cut to one line.</summary>
    internal static Control Labelled(string label, string detail)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var muted = Ui.Text(detail.ReplaceLineEndings(" "), Ui.Muted, 11);
        muted.Name = "ChatMenuDetail";
        muted.MaxWidth = 240;
        muted.MaxLines = 1;
        muted.TextWrapping = TextWrapping.NoWrap;
        muted.TextTrimming = TextTrimming.CharacterEllipsis;
        muted.VerticalAlignment = VerticalAlignment.Center;
        muted.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(muted, 1);
        row.Children.Add(muted);
        return row;
    }

    /// <summary>The fixed-width check column of a row: a mark on the current value, blank space on the others. The mark is drawn, not a "✓" character: the browser build has no font that carries the glyph.</summary>
    internal static Border Check(bool current) => new()
    {
        Name = "ChatPopupCheck",
        Width = CheckWidth,
        Child = current ? Ui.Icon("check", Ui.Accent, 12) : null,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    /// <summary>Places a popup one gap above the composer, centered on it: given the composer's width (<see cref="Frame"/>'s width) it has the composer's edges.</summary>
    internal static void Above(Popup popup, Control composer)
    {
        popup.PlacementTarget = composer;
        popup.Placement = PlacementMode.Top;
        popup.VerticalOffset = -AnchorGap;
    }

    /// <summary><see cref="Above(Popup, Control)"/> for a flyout, shown at the composer.</summary>
    internal static void ShowAbove(Flyout flyout, Control composer)
    {
        flyout.Placement = PlacementMode.Top;
        flyout.VerticalOffset = -AnchorGap;
        // The theme caps a flyout narrower than the composer can be.
        flyout.Opened += (_, _) => { if (flyout.Content is Control { Parent: FlyoutPresenter presenter }) presenter.MaxWidth = double.PositiveInfinity; };
        Show(flyout, composer);
    }

    /// <summary>Takes the flyout presenter's own frame away once it opens, so the container above is the only surface, border and padding.</summary>
    internal static void Bare(Flyout flyout)
    {
        if (flyout.Content is not Control { Parent: FlyoutPresenter presenter }) return;
        presenter.Padding = new Thickness(0);
        presenter.Background = Brushes.Transparent;
        presenter.BorderThickness = new Thickness(0);
        presenter.MinWidth = 0;
    }
}