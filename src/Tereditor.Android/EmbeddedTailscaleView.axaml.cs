using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Tailscale;
using Tereditor.Plugins.Tailscale.UI;

namespace Tereditor.UI.Android;

/// <summary>Browser sign-in followed by the existing host-approval picker over the app's private node.</summary>
internal sealed partial class EmbeddedTailscaleView : UserControl
{
    private readonly EmbeddedTailscaleNetwork network;
    private readonly string pairingPath;
    private readonly bool autoConnect;
    private readonly TextBlock status;
    private readonly Button login;
    private readonly Button logout;
    private readonly Button retry;
    private readonly ContentControl picker;
    private readonly ContentControl controlServer;
    private CancellationTokenSource? lifetime;
    private bool signingIn;
    private bool mountedPicker;
    private string? openedUrl;
    private bool busy;
    internal event Action<TailscaleConnection>? Connected;
    internal event Action? SignedOut;

    internal EmbeddedTailscaleView(EmbeddedTailscaleNetwork network, string pairingPath, bool autoConnect)
    {
        this.network = network;
        this.pairingPath = pairingPath;
        this.autoConnect = autoConnect;
        AvaloniaXamlLoader.Load(this);
        status = this.FindControl<TextBlock>("EmbeddedStatus")!;
        login = this.FindControl<Button>("EmbeddedLogin")!;
        logout = this.FindControl<Button>("EmbeddedLogout")!;
        retry = this.FindControl<Button>("EmbeddedRetry")!;
        picker = this.FindControl<ContentControl>("EmbeddedPicker")!;
        controlServer = this.FindControl<ContentControl>("EmbeddedControlServer")!;
        login.Click += (_, _) => _ = LoginAsync();
        logout.Click += (_, _) => _ = LogoutAsync();
        retry.Click += (_, _) => Restart();
        AttachedToVisualTree += (_, _) => { _ = MountControlServerAsync(); Restart(); };
        DetachedFromVisualTree += (_, _) => { lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; };
    }

    private void Restart()
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = new();
        retry.IsVisible = false;
        _ = WatchAsync(lifetime.Token);
    }

    private async Task WatchAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var current = await network.RefreshAsync(token);
                token.ThrowIfCancellationRequested();
                if (!busy)
                {
                    login.IsVisible = !current.Online;
                    if (!signingIn) login.Content = SignInText();
                    logout.IsVisible = current.State != "NeedsLogin";
                    status.Text = current.Online ? "" : current.State switch
                    {
                        "Running" => "No network connection. Turn on Wi-Fi or mobile data to reconnect.",
                        "NeedsMachineAuth" => "Your tailnet administrator must approve this device before it can connect.",
                        "NeedsLogin" => !signingIn ? "" : Refused(current.AuthUrl) ? RefusedText() : network.ControlServer is null
                            ? "Finish signing in in your browser, then return here."
                            : "Finish signing in in your browser, then return here. Your server's administrator may need to approve this device.",
                        _ => "Connecting to Tailscale…"
                    };
                    status.IsVisible = status.Text.Length > 0;
                    if (current.Online && !mountedPicker)
                    {
                        mountedPicker = true;
                        var view = new TailscaleConnectView(pairingPath, network, restorePairing: autoConnect);
                        view.Connected += connection => Connected?.Invoke(connection);
                        picker.Content = view;
                    }
                    else if (!current.Online && mountedPicker)
                    {
                        picker.Content = null;
                        mountedPicker = false;
                    }
                    if (signingIn && !current.Online && network.LoginUrl(current.AuthUrl) is { } url && openedUrl != url.AbsoluteUri)
                        await OpenLoginAsync(url);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error))
        {
            if (!token.IsCancellationRequested) { status.Text = error.Message; retry.IsVisible = true; }
        }
    }

    private async Task LoginAsync()
    {
        if (busy || lifetime is not { } current) return;
        busy = true;
        login.IsEnabled = false;
        try
        {
            signingIn = true;
            var next = await network.LoginAsync(current.Token);
            if (current.IsCancellationRequested) return;
            if (network.LoginUrl(next.AuthUrl) is { } url) await OpenLoginAsync(url);
            else status.Text = Refused(next.AuthUrl) ? RefusedText() : "Preparing sign-in. Your browser will open when Tailscale is ready.";
            status.IsVisible = true;
        }
        catch (Exception error) when (Expected(error)) { if (!current.IsCancellationRequested) status.Text = error.Message; }
        finally { busy = false; login.IsEnabled = true; }
    }

    private async Task OpenLoginAsync(Uri url)
    {
        openedUrl = url.AbsoluteUri;
        if (TopLevel.GetTopLevel(this) is not { } top || !await top.Launcher.LaunchUriAsync(url))
        {
            openedUrl = null;
            status.Text = "No browser could open Tailscale sign-in. Install or enable a browser and retry.";
        }
        login.Content = "Open sign-in page again";
    }

    private async Task LogoutAsync()
    {
        if (busy || lifetime is not { } current) return;
        busy = true;
        logout.IsEnabled = false;
        picker.Content = null;
        mountedPicker = false;
        try
        {
            await network.LogoutAsync(current.Token);
            await ForgetPairingAsync();
            SignedOut?.Invoke();
            signingIn = false;
            openedUrl = null;
            login.Content = SignInText();
            status.Text = "";
        }
        catch (Exception error) when (Expected(error)) { if (!current.IsCancellationRequested) status.Text = error.Message; }
        finally { busy = false; logout.IsEnabled = true; }
    }

    /// <summary>Forgets the tereditor pairing secret and the remembered endpoint token that came from it.</summary>
    private async Task ForgetPairingAsync() => await Task.Run(() =>
    {
        var saved = TailscaleClient.Load(pairingPath);
        var directory = Path.GetDirectoryName(pairingPath)!;
        if (HostEndpoint.Load(directory) is { } endpoint && saved?.Token == endpoint.Token)
            (endpoint with { Token = "" }).Save(directory);
        if (saved is not null) TailscaleClient.Forget(pairingPath, saved.Token);
    });

    private async Task MountControlServerAsync()
    {
        if (controlServer.Content is not null) return;
        var saved = await network.SavedControlServerAsync();
        if (controlServer.Content is null) controlServer.Content = new TailscaleControlServerView(saved, ApplyControlServerAsync);
    }

    /// <summary>
    /// A new control server means a new device: the node signs out where it can, its identity and this pairing are
    /// forgotten, and the screen starts again against the new server.
    /// </summary>
    private async Task<string?> ApplyControlServerAsync(Uri? server)
    {
        if (busy) return "Wait for the current step to finish, then try again.";
        busy = true;
        lifetime?.Cancel();
        picker.Content = null;
        mountedPicker = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (!await network.ChangeControlServerAsync(server, timeout.Token)) return null;
            await ForgetPairingAsync();
            SignedOut?.Invoke();
            signingIn = false;
            openedUrl = null;
            login.Content = SignInText();
            return null;
        }
        catch (Exception error) when (Expected(error)) { return "Could not change the control server: " + error.Message; }
        finally
        {
            busy = false;
            Restart();
        }
    }

    private string SignInText() => network.ControlServer is null ? "Sign in to Tailscale" : "Sign in to your control server";

    /// <summary>A sign-in page was offered but is not one this node may open.</summary>
    private bool Refused(string? authUrl) => !string.IsNullOrEmpty(authUrl) && network.LoginUrl(authUrl) is null;

    private string RefusedText() => network.ControlServer is null
        ? "Tailscale offered a sign-in page outside tailscale.com, so tereditor did not open it."
        : "Your control server offered a sign-in page on another address, so tereditor did not open it. Enter the address the server itself uses.";

    private static bool Expected(Exception error) => error is IOException or HttpRequestException or OperationCanceledException or
        UnauthorizedAccessException or System.Text.Json.JsonException or ObjectDisposedException;
}