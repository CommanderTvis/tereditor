using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Panels;

/// <summary>The connect screen's commands for starting a host, with the visitor's own system first and a Copy button on each.</summary>
public sealed partial class HostLaunchView : UserControl
{
    private readonly Func<string, Task<bool>> copy;

    // Compiled XAML never uses the runtime loader; this public constructor only makes Avalonia register the view (AVLN3001).
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Obsolete("Construct HostLaunchView with its arguments.", true)]
    public HostLaunchView() => throw new System.NotSupportedException("HostLaunchView needs its constructor arguments.");

    /// <param name="os">The visitor's system, from <see cref="HostLaunch.Detect"/>.</param>
    /// <param name="copy">Puts text on the clipboard; true when it worked. The browser passes its own, with a fallback.</param>
    public HostLaunchView(HostOs os, Func<string, Task<bool>> copy)
    {
        this.copy = copy;
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("LaunchPairing")!.Text = HostLaunch.PairingNotice;
        this.FindControl<TextBlock>("LaunchNotice")!.Text = HostLaunch.LocalNetworkNotice;
        var (first, other) = HostLaunch.Order(os);
        var firstPanel = this.FindControl<StackPanel>("LaunchFirst")!;
        foreach (var option in first) firstPanel.Children.Add(Card(option, option.Title));
        var otherPanel = this.FindControl<StackPanel>("LaunchOther")!;
        foreach (var option in other) otherPanel.Children.Add(Card(option, option.Os + ": " + option.Title));
        var others = this.FindControl<Expander>("LaunchOtherExpander")!;
        others.IsVisible = otherPanel.Children.Count > 0;
        // A visitor whose system is unknown has nothing above, so the choices start open.
        others.IsExpanded = first.Count == 0;
        // Uninstall commands: the visitor's own first and unlabeled, the rest named by system.
        var uninstallPanel = this.FindControl<StackPanel>("LaunchUninstall")!;
        foreach (var option in HostLaunch.Uninstall.OrderBy(option => option.Os != os))
            uninstallPanel.Children.Add(Card(option, option.Os == os ? null : option.Os.ToString()));
    }

    private Control Card(LaunchOption option, string? title)
    {
        var card = new StackPanel { Name = "Launch_" + option.Id, Spacing = 8 };
        if (title is not null) card.Children.Add(new TextBlock { Text = title, FontSize = 16, TextWrapping = TextWrapping.Wrap });
        card.Children.Add(new TextBlock { Text = option.Steps, Classes = { "prose" } });
        // Wrapped, never cut off or scrolled sideways; Copy and selection give the text without the visual breaks.
        var box = new TextBox { Text = option.Command, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.CodeFont, FontSize = 12, MaxHeight = 440, Name = "LaunchCommand_" + option.Id };
        var copied = new TextBlock { Name = "LaunchCopied_" + option.Id, Text = "Copied", IsVisible = false, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var button = Ui.Button("Copy", () => _ = CopyAsync(option.Command, box, copied), "copy");
        button.Name = "LaunchCopy_" + option.Id;
        Grid.SetColumn(button, 1);
        card.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), Children = { copied, button } });
        card.Children.Add(box);
        return card;
    }

    private async Task CopyAsync(string command, TextBox box, TextBlock copied)
    {
        var ok = await copy(command);
        copied.Text = ok ? "Copied" : "Copy failed. Select the text and copy it by hand.";
        copied.IsVisible = true;
        if (!ok) box.Focus();
        await Task.Delay(2500);
        copied.IsVisible = false;
    }
}