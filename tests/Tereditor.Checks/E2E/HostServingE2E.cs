using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Plugins.Tailscale;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

internal static class HostServingE2E
{
    internal static void Run(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "host-serving-ui"), serving: true);
        IProjectServices Session() => app.Window.Host;
        var host = Session();
        var document = app.Find<Control>("FilesTree");
        using var peer = app.NewWindow();
        var settings = new SettingsView(app.Window, () => { }, section: "Host");
        var other = new SettingsView(peer.Window, () => { }, section: "Host");
        app.Window.ShowInOverlay(settings); peer.Window.ShowInOverlay(other); Settle();
        T Field<T>(SettingsView view, string name) where T : Control => view.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
        void Sections(SettingsView view)
        {
            var connect = Field<Border>(view, "HostConnectSection");
            var share = Field<Border>(view, "HostShareSection");
            Require(connect.GetLogicalDescendants().Contains(Field<Button>(view, "HostTailscaleConnect")) &&
                share.GetLogicalDescendants().Contains(Field<StackPanel>(view, "HostControls")) &&
                !connect.GetLogicalDescendants().Contains(Field<StackPanel>(view, "HostControls")),
                "Connect and listener actions must belong to separate Host cards.");
            Require(string.Equals(Field<TextBlock>(view, "HostShareHeading").Text, "Share this app as a host", StringComparison.OrdinalIgnoreCase) &&
                connect.GetLogicalDescendants().OfType<TextBlock>().Any(text => string.Equals(text.Text, "Connect to another host", StringComparison.OrdinalIgnoreCase)),
                "Host cards must distinguish using another computer from sharing this app.");
            var connectPoint = connect.TranslatePoint(default, view)!.Value;
            var sharePoint = share.TranslatePoint(default, view)!.Value;
            Require(sharePoint.Y >= connectPoint.Y + connect.Bounds.Height + 16 && connect.BorderThickness.Top > 0 && share.BorderThickness.Top > 0,
                "Host cards must remain visibly separated by borders and spacing.");
        }
        Sections(settings);
        using (var unavailable = new E2eWorkspace(Path.Combine(root, "host-unavailable-ui")))
        {
            var unavailableSettings = new SettingsView(unavailable.Window, () => { }, section: "Host");
            unavailable.Window.ShowInOverlay(unavailableSettings); Settle();
            Sections(unavailableSettings);
            Require(!Field<StackPanel>(unavailableSettings, "HostControls").IsVisible &&
                Field<TextBlock>(unavailableSettings, "HostDescription").Text == "This workbench has no embedded host to serve.",
                "A workbench without a listener must explain sharing availability without hiding the connect card.");
            unavailableSettings.Close();
        }
        var start = Field<Button>(settings, "HostToggle");
        var otherStart = Field<Button>(other, "HostToggle");
        Require(app.Workbench.Listener!.Endpoint is null && Field<TextBox>(settings, "HostAddress").Text == "127.0.0.1" &&
            Field<TextBox>(settings, "HostToken").PasswordChar != default, "Serving must begin off, on loopback, with a masked token.");
        Field<TextBox>(settings, "HostAddress").Text = "invalid";
        app.Click(start);
        Require(Field<TextBlock>(settings, "SettingsError").IsVisible && app.Workbench.Listener.Endpoint is null,
            "Invalid listener settings must remain editable and start nothing.");
        Field<TextBox>(settings, "HostAddress").Text = "127.0.0.1";
        Field<TextBox>(settings, "HostPort").Text = "0";
        app.Click(start);
        Until(() => start.IsEnabled && Equals(start.Content, "Stop listening") && Equals(otherStart.Content, "Stop listening"));
        Require(ReferenceEquals(host, Session()) && ReferenceEquals(document, app.Find<Control>("FilesTree")) && !app.Workbench.Remote,
            "Starting serving must retain the direct session and mounted local controls.");
        using (var client = new E2eWorkspace(app.Workbench.Listener.Endpoint!, app.Workbench.Listener.Token,
            app.Root, Path.Combine(root, "host-remote-profile"), app.Root))
        {
            var remoteSettings = new SettingsView(client.Window, () => { }, section: "Host");
            client.Window.ShowInOverlay(remoteSettings); Settle();
            Sections(remoteSettings);
            Require(client.Workbench.Remote && !Field<StackPanel>(remoteSettings, "HostControls").IsVisible &&
                Field<TextBlock>(remoteSettings, "HostDescription").Text == "This app is connected to a remote host. Start serving from the app running the embedded host.",
                "A remote desktop client must explain where sharing starts without presenting listener controls.");
            remoteSettings.Close();
        }
        using var remote = new RemoteStateAdapter(app.Workbench.Listener.Endpoint!, app.Workbench.Listener.Token);
        var changed = Task.Run(async () => await remote.ChangeAsync([HostStateChange.Setting("file-width", "97")]));
        Until(() => changed.IsCompleted && app.Workbench.State.Preferences.FileLineWidth == 97);
        Require(changed.IsCompletedSuccessfully && peer.Workbench.State.Preferences.FileLineWidth == 97,
            "Remote changes must reach both local windows through the existing shared-state subscription.");
        Settle(500);
        document = app.Find<Control>("FilesTree");
        app.Click(otherStart);
        Until(() => app.Workbench.Listener.Endpoint is null && start.IsEnabled && Equals(start.Content, "Start listening"));
        Require(ReferenceEquals(host, Session()) && ReferenceEquals(document, app.Find<Control>("FilesTree")),
            "Stopping serving from another window must preserve the embedded UI and session.");
        app.Click(start);
        Until(() => start.IsEnabled && app.Workbench.Listener.Endpoint is not null);
        app.Click(start);
        Until(() => start.IsEnabled && app.Workbench.Listener.Endpoint is null);
        // With Serve on start on and nothing listening, Tailscale pairing opens its own listener.
        var tailscale = new TailscaleServing();
        app.Workbench.Listener.ConfigureTailscale(tailscale);
        var saved = Task.Run(async () => await app.Workbench.State.ChangeAsync(HostStateChange.Setting("serve-on-start", "true")));
        Until(() => saved.IsCompleted && app.Workbench.State.Current.Settings.ServeOnStart);
        var pairing = Task.Run(async () => await tailscale.EnsureListening!("127.0.0.1", CancellationToken.None));
        var status = Field<TextBlock>(settings, "HostStatus");
        Until(() => pairing.IsCompleted && Equals(start.Content, "Stop listening"));
        var address = pairing.GetAwaiter().GetResult();
        Require(app.Workbench.Listener.Endpoint is null && status.Text!.Contains("Tailscale pairing has its own listener at " + address, StringComparison.Ordinal) &&
            !status.Text.Contains("Not listening", StringComparison.Ordinal) && !Field<Button>(settings, "HostCopyToken").IsEnabled,
            "The page must show pairing's own listener and where it listens, without offering the shared listener's token.");
        // The header mark follows every listener, in each window, and its tooltip says where each one listens.
        bool Marked(params string[] lines) => new[] { app.Window, peer.Window }.All(window =>
            window.FindControl<StackPanel>("HostListeningMark")! is var mark && mark.IsVisible == lines.Length > 0 &&
            ToolTip.GetTip(mark) as string == (lines.Length > 0 ? string.Join('\n', lines) : null));
        var own = "Tailscale pairing has its own listener at " + address;
        Until(() => Marked(own));
        var launched = app.Workbench.Listener.StartOnLaunchAsync(0);
        Until(() => launched.IsCompleted && app.Workbench.Listener.Endpoint is not null);
        Until(() => Marked("Host listening at " + app.Workbench.Listener.Endpoint, own));
        app.Click(start);
        Until(() => start.IsEnabled && Equals(start.Content, "Start listening"));
        Until(() => Marked());
        Require(app.Workbench.Listener.TailnetEndpoint is null && status.Text == "Not listening", "Stop listening must stop pairing's own listener.");
        using (var freed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(address).Port)) freed.Start();
        app.Click(start);
        Until(() => start.IsEnabled && app.Workbench.Listener.Endpoint is not null);
        settings.Close();
        Require(app.Workbench.Listener.Endpoint is not null, "Closing Settings must not stop an active listener.");
        other.Close();
        Console.WriteLine("PASS Host Settings: separate connect/share cards, geometry, unavailable and remote states, validation, runtime start/stop across windows, remote state updates, pairing's own listener on the page and the header mark, retained local session and controls, serving outlives Settings");
    }
}