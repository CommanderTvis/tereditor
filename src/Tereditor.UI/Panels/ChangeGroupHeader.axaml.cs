using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Tereditor.UI.Panels;

/// <summary>The heading over one submodule's changed files in the Changes list.</summary>
internal sealed partial class ChangeGroupHeader : UserControl
{
    internal ChangeGroupHeader(string submodule, int added, int removed)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ContentControl>("GroupIcon")!.Content = Ui.Icon("box", Ui.Muted, 14);
        this.FindControl<TextBlock>("GroupName")!.Text = submodule;
        this.FindControl<TextBlock>("GroupAdded")!.Text = "+" + added;
        this.FindControl<TextBlock>("GroupRemoved")!.Text = "−" + removed;
        ToolTip.SetTip(this, "Submodule " + submodule);
    }
}