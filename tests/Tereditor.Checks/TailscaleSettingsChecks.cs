using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// <c>--tailscale-settings</c>: Settings follows the Tailscale plugin. Off, Settings › Host shows one line and a button to
/// Settings › Plugins in place of the connect action, the plugin's own page is not in the navigation, and nothing listens.
/// On, the connect action and the plugin's page are back.
/// </summary>
internal static class TailscaleSettingsChecks
{
    internal static void Run(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "tailscale-settings"), serving: true);
        var settings = new SettingsView(app.Window, () => { }, section: "Host");
        app.Window.ShowInOverlay(settings); Settle();
        T Field<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
        bool PageButton() => settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "Settings_plugin_tailscale_tailscale");
        bool On() => app.Workbench.State.Current.Plugins.Any(entry => entry.Id == "tailscale" && entry.Status == PluginStatus.Active);
        void Turn(bool on)
        {
            _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled("tailscale", on));
            Until(() => On() == on);
            Until(() => Field<Button>("HostTailscaleConnect").IsVisible == on);
        }
        if (On()) Turn(false);
        var launches = 0;
        var launcher = SettingsView.ConnectTailscale;
        SettingsView.ConnectTailscale = _ => launches++;
        try
        {
            Require(!Field<Button>("HostTailscaleConnect").IsVisible && Field<TextBlock>("HostTailscaleOffNote").IsVisible &&
                Field<TextBlock>("HostTailscaleOffNote").Text == "Turn on the Tailscale plugin to use this." && Field<Button>("HostTailscaleOpenPlugins").IsVisible,
                "With the Tailscale plugin off, Settings › Host hides the connect action and says to turn the plugin on.");
            Require(!PageButton(), "With the Tailscale plugin off, its own Settings page is not in the navigation.");
            Require(app.Workbench.Listener!.TailnetEndpoint is null && app.Workbench.Listener.Endpoint is null, "With the Tailscale plugin off, nothing listens.");
            Field<Button>("HostTailscaleOpenPlugins").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle();
            Require(settings.Section == "Plugins", "The button opens Settings › Plugins, opened " + settings.Section);
            settings.ShowSection("Host"); Settle();

            Turn(true);
            Require(Field<Button>("HostTailscaleConnect").IsVisible && !Field<TextBlock>("HostTailscaleOffNote").IsVisible && !Field<Button>("HostTailscaleOpenPlugins").IsVisible,
                "With the Tailscale plugin on, Settings › Host shows the connect action.");
            Until(PageButton);
            Field<Button>("HostTailscaleConnect").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(launches == 1, "The connect action works with the plugin on.");

            Turn(false);
            Until(() => !PageButton());
        }
        finally { SettingsView.ConnectTailscale = launcher; settings.Close(); }
        Console.WriteLine("PASS tailscale settings: plugin off hides the rows and the page, plugin on shows them");
    }
}