using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Plugins;

internal sealed partial class CompanionPane : UserControl
{
    private readonly Button button;
    private readonly Control inner;
    private readonly Action close;
    private bool closeIsOutside;

    public CompanionPane(Control content, Action close)
    {
        AvaloniaXamlLoader.Load(this);
        this.close = close;
        this.FindControl<ContentControl>("CompanionContent")!.Content = content;
        button = this.FindControl<Button>("CompanionClose")!;
        // A content with its own header draws the one close control there (Mount wraps it, so look through the wrappers).
        inner = content;
        while (inner is ContentControl { Content: Control next } && !CompanionChrome.GetOwnsClose(inner)) inner = next;
        // A content can gain or lose that header while it shows, as its items come and go.
        inner.PropertyChanged += (_, change) =>
        {
            if (change.Property != CompanionChrome.OwnsCloseProperty) return;
            ShowClose();
            CloseOfferChanged?.Invoke();
        };
        button.Content = Ui.Icon("close");
        button.Click += (_, _) => close();
        ShowClose();
    }

    /// <summary>Whether the frame owes the user a ×: the content draws none of its own.</summary>
    public bool OffersClose => !CompanionChrome.GetOwnsClose(inner);

    /// <summary>Raised when <see cref="OffersClose"/> changes.</summary>
    public event Action? CloseOfferChanged;

    /// <summary>True while the row directly above the pane draws the ×: the pane then has no row of its own for it.</summary>
    public bool CloseIsOutside
    {
        get => closeIsOutside;
        set { closeIsOutside = value; ShowClose(); }
    }

    /// <summary>Closes the pane, as its × does.</summary>
    public void Close() => close();

    private void ShowClose() => button.IsVisible = OffersClose && !closeIsOutside;
}
