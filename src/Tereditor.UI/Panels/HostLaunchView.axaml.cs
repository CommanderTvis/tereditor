using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Panels;

/// <summary>The connect screen's commands for starting a host, with the visitor's own system first and a Copy button in each box.</summary>
public sealed partial class HostLaunchView : UserControl
{
    private const string CopyTip = "Copy";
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
        this.FindControl<TextBlock>("LaunchUninstallNotice")!.Text = HostLaunch.UninstallNotice;
        this.FindControl<StackPanel>("LaunchStart")!.Children.AddRange(HostLaunch.Start(os).Select(Card));
        this.FindControl<StackPanel>("LaunchUninstall")!.Children.AddRange(HostLaunch.Uninstall(os).Select(Card));
    }

    private Control Card(LaunchOption option)
    {
        var card = new StackPanel { Name = "Launch_" + option.Id, Spacing = 8 };
        card.Children.Add(new TextBlock { Text = option.Title, FontSize = 16, TextWrapping = TextWrapping.Wrap });
        // The button is part of the box and has its own column there, so the text wraps before it and never runs under it.
        var box = new TextBox { Name = "LaunchCommand_" + option.Id, Classes = { "command" }, Text = option.Command };
        AutomationProperties.SetName(box, option.Title);
        // A role styles a TextBox's face, size and weight only; its line height is set here.
        Typography.Apply(box, Typography.CodeText);
        box.LineHeight = Typography.CodeText.LineHeight;
        var failed = new TextBlock { Name = "LaunchCopyFailed_" + option.Id, Text = "Copy failed. The command is selected: copy it by hand.", IsVisible = false, Classes = { "prose" } };
        var copies = 0;
        Button button = null!;
        button = Ui.IconButton("copy", CopyTip, () => _ = CopyAsync());
        button.Name = "LaunchCopy_" + option.Id;
        button.Margin = new Thickness(0, 2, 2, 2);
        button.VerticalAlignment = VerticalAlignment.Top;
        box.InnerRightContent = button;
        card.Children.Add(box);
        card.Children.Add(failed);
        if (option.Note is { } note) card.Children.Add(new TextBlock { Text = note, Classes = { "note" } });
        return card;

        async Task CopyAsync()
        {
            var copying = ++copies;
            var ok = await copy(option.Command);
            if (copying != copies) return;
            failed.IsVisible = !ok;
            if (!ok) { box.Focus(); box.SelectAll(); return; }
            Show("check", "Copied");
            await Task.Delay(2500);
            if (copying == copies) Show("copy", CopyTip);
        }

        void Show(string icon, string tip)
        {
            var glyph = (Border)Ui.Icon(icon);
            glyph.Bind(Border.BackgroundProperty, button.GetObservable(TemplatedControl.ForegroundProperty));
            button.Content = glyph;
            ToolTip.SetTip(button, tip);
            AutomationProperties.SetName(button, tip);
        }
    }
}