using System.Globalization;
using System.Net;

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;

namespace Tereditor.UI.Panels;

public sealed partial class SettingsView
{
    private void ListenerChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!lifetime.IsCancellationRequested && section == "Host")
            foreach (var refresh in refreshers) refresh();
    });

    /// <summary>
    /// Opens the Tailscale client in a separate app instance, keeping this one's local host; a failure to start it is
    /// reported on the dispatcher. Settings › Host's button and the macOS Window menu both call it.
    /// </summary>
    internal static Action<Action<string>> ConnectTailscale { get; set; } = failed => _ = Task.Run(() =>
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, typeof(App).Assembly.GetName().Name + ".dll"));
            start.ArgumentList.Add("--tailscale");
            System.Diagnostics.Process.Start(start)?.Dispose();
        }
        catch (Exception failure) when (failure is IOException or System.ComponentModel.Win32Exception)
        {
            Dispatcher.UIThread.Post(() => failed(failure.Message));
        }
    });

    /// <summary>Whether the Tailscale plugin is on: its Settings rows and menu item show only then.</summary>
    internal static bool TailscaleOn(HostState current) =>
        current.Plugins.Any(entry => entry.Id == TailscaleDependence.PluginId && entry.Status == PluginStatus.Active);

    private Control ServingSettings()
    {
        var page = Page("HostPage");
        ToolPathSettings(page);
        var connect = PageControl<Button>(page, "HostTailscaleConnect");
        var connectOff = PageControl<TextBlock>(page, "HostTailscaleOffNote");
        var openPlugins = PageControl<Button>(page, "HostTailscaleOpenPlugins");
        connect.Click += (_, _) =>
            ConnectTailscale(message => { error.Text = message; error.IsVisible = true; });
        openPlugins.Click += (_, _) => ShowSection("Plugins");
        void RefreshTailscale()
        {
            var on = TailscaleOn(state.Current);
            connect.IsVisible = on;
            connectOff.IsVisible = openPlugins.IsVisible = !on;
        }
        refreshers.Add(RefreshTailscale);
        RefreshTailscale();
        if (window.Workbench.Listener is not { } listener)
        {
            PageControl<StackPanel>(page, "HostControls").IsVisible = false;
            PageControl<TextBlock>(page, "HostDescription").Text = window.Workbench.Remote
                ? "This app is connected to a remote host. Start serving from the app running the embedded host."
                : "This workbench has no embedded host to serve.";
            return page;
        }
        var address = PageControl<TextBox>(page, "HostAddress");
        var port = PageControl<TextBox>(page, "HostPort");
        var token = PageControl<TextBox>(page, "HostToken");
        var status = PageControl<TextBlock>(page, "HostStatus");
        var toggle = PageControl<Button>(page, "HostToggle");
        var copyEndpoint = PageControl<Button>(page, "HostCopyEndpoint");
        var copyToken = PageControl<Button>(page, "HostCopyToken");
        // The code carries the session token, so it is drawn only on request and never outlives the listener.
        var showCode = PageControl<Button>(page, "HostShowCode");
        var code = PageControl<StackPanel>(page, "HostCode");
        var codeImage = PageControl<QrCodeView>(page, "HostCodeImage");
        var codeDetail = PageControl<TextBlock>(page, "HostCodeDetail");
        showCode.Content = Ui.Icon("qrCode", Ui.TextBrush);
        // Only the switch below is saved. Address, port and token live in memory: each run starts from the defaults and a new token.
        address.Text = listener.Address.ToString();
        port.Text = listener.Port.ToString(CultureInfo.InvariantCulture);
        token.Text = listener.Token;
        var serveOnStart = PageControl<Switch>(page, "HostServeOnStart");
        serveOnStart.IsChecked = state.Current.Settings.ServeOnStart;
        serveOnStart.CheckedChange += on => Share(HostStateChange.Setting("serve-on-start", on ? "true" : "false"));
        var browsers = PageControl<StackPanel>(page, "HostBrowsers");
        string[] browserOrigins = [];
        var busy = false;
        void Refresh()
        {
            var origins = listener.BrowserConnections?.Origins.ToArray() ?? [];
            PageControl<TextBlock>(page, "HostBrowsersEmpty").IsVisible = origins.Length == 0;
            if (!browserOrigins.SequenceEqual(origins))
            {
                browserOrigins = origins;
                browsers.Children.Clear();
                foreach (var origin in origins)
                {
                    var row = Page("LocalBrowserConnectionRow");
                    PageControl<TextBlock>(row, "LocalBrowserConnectionOrigin").Text = origin;
                    PageControl<Button>(row, "LocalBrowserRevoke").Click += (_, _) => listener.BrowserConnections?.Revoke(origin);
                    browsers.Children.Add(row);
                }
            }
            var running = listener.Endpoint is not null;
            var pairing = listener.TailnetEndpoint;
            var listening = running || pairing is not null;
            address.IsEnabled = port.IsEnabled = token.IsEnabled = !running && !busy;
            toggle.IsEnabled = !busy;
            toggle.Content = busy ? listening ? "Stopping…" : "Starting…" : listening ? "Stop listening" : "Start listening";
            serveOnStart.IsChecked = state.Current.Settings.ServeOnStart;
            var shared = running ? "Listening at " + listener.Endpoint
                : listener.StartFailure is { } failure ? "Not listening. The host could not start when the app started: " + failure
                : pairing is null ? "Not listening" : null;
            var own = pairing is null ? null
                : $"Tailscale pairing has its own listener at {pairing}. Only devices you approved can connect to it. Stop listening stops it.";
            status.Text = string.Join('\n', new[] { shared, own }.OfType<string>());
            copyEndpoint.IsEnabled = copyToken.IsEnabled = showCode.IsEnabled = running && !busy;
            if (!running) code.IsVisible = false;
            if (running)
            {
                address.Text = listener.Address.ToString();
                port.Text = listener.Port.ToString(CultureInfo.InvariantCulture);
                token.Text = listener.Token;
            }
        }
        refreshers.Add(Refresh);
        Refresh();
        toggle.Click += async (_, _) =>
        {
            error.IsVisible = false;
            var stopping = listener.Endpoint is not null || listener.TailnetEndpoint is not null;
            if (!stopping && (!IPAddress.TryParse(address.Text, out _) ||
                !int.TryParse(port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 0 or > 65535 ||
                string.IsNullOrWhiteSpace(token.Text)))
            {
                error.Text = "Enter an IP address, a port from 0 to 65535, and a session token.";
                error.IsVisible = true;
                return;
            }
            busy = true; Refresh();
            try
            {
                if (stopping) await listener.StopAsync(lifetime.Token);
                else await listener.StartAsync(IPAddress.Parse(address.Text!), int.Parse(port.Text!, CultureInfo.InvariantCulture), token.Text!, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception failure)
            {
                error.Text = "The host could not " + (stopping ? "stop" : "start") + " listening: " + failure.Message;
                error.IsVisible = true;
            }
            finally { busy = false; Refresh(); }
        };
        showCode.Click += (_, _) =>
        {
            if (code.IsVisible || listener.Endpoint is not { } endpoint) { code.IsVisible = false; return; }
            var reachable = State.HostLink.Reachable(endpoint);
            codeImage.Text = State.HostLink.Format(reachable, listener.Token);
            codeDetail.Text = IPAddress.TryParse(endpoint.Host, out var bound) && IPAddress.IsLoopback(bound)
                ? "This host listens on this computer only, so another device cannot reach it. Listen on a network address to connect a phone."
                : $"Scan this in tereditor on a phone to connect to {reachable}. It contains the session token: show it only to devices you trust.";
            code.IsVisible = true;
        };
        copyEndpoint.Click += async (_, _) =>
        {
            if (listener.Endpoint is { } endpoint && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(new UriBuilder("http://" + State.HostLink.Reachable(endpoint)).Uri.ToString());
        };
        copyToken.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(listener.Token);
        };
        return page;
    }
}