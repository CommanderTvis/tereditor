using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Plugins;

internal sealed partial class CompanionPane : UserControl
{
    public CompanionPane(Control content, Action close)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ContentControl>("CompanionContent")!.Content = content;
        var button = this.FindControl<Button>("CompanionClose")!;
        // A content with its own header draws the one close control there (Mount wraps it, so look through the wrappers).
        var inner = content;
        while (inner is ContentControl { Content: Control next } && !CompanionChrome.GetOwnsClose(inner)) inner = next;
        button.IsVisible = !CompanionChrome.GetOwnsClose(inner);
        // A content can gain or lose that header while it shows, as its items come and go.
        inner.PropertyChanged += (_, change) =>
        {
            if (change.Property == CompanionChrome.OwnsCloseProperty) button.IsVisible = !CompanionChrome.GetOwnsClose(inner);
        };
        button.Content = Ui.Icon("close");
        button.Click += (_, _) => close();
    }
}