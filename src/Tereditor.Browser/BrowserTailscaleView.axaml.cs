using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.Plugins.Tailscale;
using Tereditor.Plugins.Tailscale.UI;

namespace Tereditor.UI.Browser;

/// <summary>
/// The browser's Tailscale option: an explicit download of the node (progress, cancel, cached per build), then sign-in in
/// a new tab and the shared host-approval picker over the tab's own node.
/// </summary>
internal sealed partial class BrowserTailscaleView : UserControl
{
    // The pairing secret lives in the page's in-memory file system for the shared picker, mirrored to localStorage.
    internal const string PairingPath = "/tereditor/tailscale-client.json";
    private const string PairingKey = "tailscale-client";
    private readonly BrowserTailscaleNetwork network = BrowserTailscaleNetwork.Instance;
    private readonly TailscaleWasmModule module = BrowserTailscaleNetwork.Module;
    private readonly bool autoConnect;
    private readonly StackPanel downloadPanel;
    private readonly Button download;
    private readonly ProgressBar progress;
    private readonly Button cancelDownload;
    private readonly TextBlock status;
    private readonly Button login;
    private readonly Button logout;
    private readonly Button retry;
    private readonly Button blockedDocs;
    private readonly ContentControl picker;
    private readonly ContentControl controlServer;
    private CancellationTokenSource? lifetime;
    private bool signingIn;
    private bool mountedPicker;
    private CancellationToken? nodeToken;
    private string? openedUrl;
    private string? authUrl;
    private bool busy;
    // The control server check (experimental, untested): unreachable is shown only after a failed check, so a slow sign-in never flashes it.
    private bool controlUnreachable;
    private Task<bool>? controlProbe;
    private DateTime lastProbe;
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(15);
    internal event Action<TailscaleConnection>? Connected;
    internal event Action? SignedOut;

    internal BrowserTailscaleView(bool autoConnect)
    {
        this.autoConnect = autoConnect;
        AvaloniaXamlLoader.Load(this);
        downloadPanel = this.FindControl<StackPanel>("TailscaleDownloadPanel")!;
        download = this.FindControl<Button>("TailscaleDownload")!;
        progress = this.FindControl<ProgressBar>("TailscaleDownloadProgress")!;
        cancelDownload = this.FindControl<Button>("TailscaleDownloadCancel")!;
        status = this.FindControl<TextBlock>("TailscaleStatus")!;
        login = this.FindControl<Button>("TailscaleLogin")!;
        logout = this.FindControl<Button>("TailscaleLogout")!;
        retry = this.FindControl<Button>("TailscaleRetry")!;
        blockedDocs = this.FindControl<Button>("TailscaleBlockedDocs")!;
        blockedDocs.Click += (_, _) => BrowserInterop.OpenLink(TailscaleControlServer.BrowserDocsUrl);
        picker = this.FindControl<ContentControl>("TailscalePicker")!;
        controlServer = this.FindControl<ContentControl>("TailscaleControlServerHost")!;
        controlServer.Content = new TailscaleControlServerView(BrowserTailscaleNetwork.SavedControlServer(), ApplyControlServerAsync);
        download.Click += (_, _) => _ = module.DownloadAsync();
        cancelDownload.Click += (_, _) => module.Cancel();
        login.Click += (_, _) => _ = LoginAsync();
        logout.Click += (_, _) => _ = LogoutAsync();
        retry.Click += (_, _) => Restart();
        AttachedToVisualTree += (_, _) => { module.Changed += OnModuleChanged; Restart(); };
        DetachedFromVisualTree += (_, _) =>
        {
            module.Changed -= OnModuleChanged;
            lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null;
        };
    }

    private void OnModuleChanged() => Dispatcher.UIThread.Post(Render);

    private void Restart()
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = new();
        retry.IsVisible = false;
        controlUnreachable = false;
        controlProbe = null;
        lastProbe = default;
        blockedDocs.IsVisible = false;
        Show("");
        if (module.State is TailscaleWasmState.Cached) _ = RunNodeAsync(lifetime.Token);
        else if (module.State is not TailscaleWasmState.Downloading) _ = module.CheckAsync(lifetime.Token);
        Render();
    }

    private void Show(string text)
    {
        status.Text = text;
        status.IsVisible = text.Length > 0;
    }

    private void Render()
    {
        if (lifetime is not { } current) return;
        var state = module.State;
        downloadPanel.IsVisible = state is TailscaleWasmState.NotDownloaded or TailscaleWasmState.Downloading or TailscaleWasmState.Failed && module.Manifest is not null;
        var downloading = state == TailscaleWasmState.Downloading;
        download.IsVisible = !downloading;
        download.Content = state == TailscaleWasmState.Failed ? "Retry download" : "Download Tailscale (" + module.Manifest?.TransferLabel + ")";
        progress.IsVisible = cancelDownload.IsVisible = downloading;
        progress.Value = module.Progress;
        switch (state)
        {
            case TailscaleWasmState.Checking: Show("Checking for Tailscale…"); break;
            case TailscaleWasmState.Downloading: Show("Downloading Tailscale… " + (int)(module.Progress * 100) + "%"); break;
            case TailscaleWasmState.NotDownloaded: Show(""); break;
            case TailscaleWasmState.Failed:
                Show(module.Error ?? "The Tailscale download failed.");
                retry.IsVisible = module.Manifest is null;
                break;
            case TailscaleWasmState.Cached when nodeToken != current.Token: _ = RunNodeAsync(current.Token); break;
        }
    }

    private async Task RunNodeAsync(CancellationToken token)
    {
        if (nodeToken == token) return;
        nodeToken = token;
        Show("Starting Tailscale…");
        try
        {
            await RestorePairingAsync();
            await network.StartAsync(BrowserTailscaleNetwork.SavedControlServer(), token);
            await WatchAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error))
        {
            if (token.IsCancellationRequested) return;
            Show(error.Message);
            retry.IsVisible = true;
        }
        finally { if (nodeToken == token) nodeToken = null; }
    }

    private async Task WatchAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var current = await network.StatusAsync(token);
            token.ThrowIfCancellationRequested();
            authUrl = current.AuthUrl;
            await CheckControlServerAsync(current, token);
            if (!busy)
            {
                login.IsVisible = !current.Online && current.State is "NeedsLogin" or "NoState" or "Stopped";
                if (!signingIn) login.Content = SignInText();
                logout.IsVisible = current.State is not ("NeedsLogin" or "NoState");
                var blocked = controlUnreachable && TailscaleControlServer.ShouldCheckReach(network.ControlServer, current.Online, current.AuthUrl, current.State);
                blockedDocs.IsVisible = blocked;
                Show(current.Online ? "" : current.Error is { Length: > 0 } failure ? "Tailscale could not start: " + failure : blocked ? TailscaleControlServer.BlockedText(network.ControlServer!, BrowserInterop.Origin()) : current.State switch
                {
                    "NeedsMachineAuth" => "Your tailnet administrator must approve this device before it can connect.",
                    "NeedsLogin" => !signingIn ? "" : Refused(current.AuthUrl) ? RefusedText() : network.ControlServer is null
                        ? "Finish signing in in the Tailscale tab, then return here."
                        : "Finish signing in in the new tab, then return here. Your server's administrator may need to approve this device.",
                    _ => "Connecting to Tailscale…"
                });
                if (current.Online && !mountedPicker)
                {
                    mountedPicker = true;
                    signingIn = false;
                    var view = new TailscaleConnectView(PairingPath, network, restorePairing: autoConnect);
                    view.Connected += connection => _ = ConnectAsync(connection);
                    picker.Content = view;
                }
                else if (!current.Online && mountedPicker)
                {
                    picker.Content = null;
                    mountedPicker = false;
                }
                if (signingIn && !current.Online && network.LoginUrl(current.AuthUrl) is { } url && openedUrl != url.AbsoluteUri) Open(url);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
    }

    /// <summary>
    /// With a control server, a node that is not online and has no sign-in page yet gets one check of the server's
    /// <c>GET /key</c>, repeated every 15 seconds only while it keeps failing. A good answer ends the checks for this node.
    /// Tailscale's own server is never checked.
    /// </summary>
    private async Task CheckControlServerAsync(BrowserTailscaleStatus current, CancellationToken token)
    {
        if (network.ControlServer is null) return;
        if (!TailscaleControlServer.ShouldCheckReach(network.ControlServer, current.Online, current.AuthUrl, current.State))
        {
            controlUnreachable = false;
            return;
        }
        if (controlProbe is { IsCompleted: false }) return;
        if (controlProbe is { } done)
        {
            controlProbe = null;
            try { controlUnreachable = !await done; }
            catch (Exception error) when (Expected(error)) { if (token.IsCancellationRequested) return; controlUnreachable = true; }
            return;
        }
        if (controlUnreachable ? DateTime.UtcNow - lastProbe < ProbeEvery : lastProbe != default) return;
        lastProbe = DateTime.UtcNow;
        controlProbe = network.ControlReachableAsync(token);
    }

    private async Task ConnectAsync(TailscaleConnection connection)
    {
        await SavePairingAsync();
        Connected?.Invoke(connection);
    }

    private async Task LoginAsync()
    {
        if (busy || lifetime is not { } current) return;
        // A sign-in page already known opens straight from the click, so pop-up blockers see the gesture.
        if (network.LoginUrl(authUrl) is { } known) { Open(known); return; }
        busy = true;
        login.IsEnabled = false;
        try
        {
            signingIn = true;
            await network.LoginAsync(current.Token);
            Show(network.ControlServer is null ? "Preparing sign-in. Tailscale opens in a new tab when it is ready." : "Preparing sign-in. Your control server opens in a new tab when it is ready.");
        }
        catch (Exception error) when (Expected(error)) { if (!current.IsCancellationRequested) Show(error.Message); }
        finally { busy = false; login.IsEnabled = true; }
    }

    private void Open(Uri url)
    {
        openedUrl = url.AbsoluteUri;
        try { BrowserInterop.OpenLink(url.AbsoluteUri); }
        catch (Exception error) when (error is System.Runtime.InteropServices.JavaScript.JSException) { Show("The browser blocked the sign-in tab. Select “Open sign-in page again”."); }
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
            authUrl = null;
            login.Content = SignInText();
            Show("");
        }
        catch (Exception error) when (Expected(error)) { if (!current.IsCancellationRequested) Show(error.Message); }
        finally { busy = false; logout.IsEnabled = true; }
    }

    /// <summary>
    /// A new control server means a new device. A node that already runs in this tab signs out (which wipes its identity)
    /// and the page must reload, since a tab runs one node for its life; otherwise the node starts against the new server.
    /// The pairing is forgotten either way, and the identity marker makes sure nothing is reused.
    /// </summary>
    private async Task<string?> ApplyControlServerAsync(Uri? server)
    {
        if (busy) return "Wait for the current step to finish, then try again.";
        if (TailscaleControlServer.Text(BrowserTailscaleNetwork.SavedControlServer()) == TailscaleControlServer.Text(server)) return null;
        busy = true;
        try
        {
            lifetime?.Cancel();
            picker.Content = null;
            mountedPicker = false;
            if (network.Started)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                // Best effort: an unreachable old server must not block the change; the identity is wiped on the next start anyway.
                try { await network.LogoutAsync(timeout.Token); }
                catch (Exception error) when (Expected(error)) { }
            }
            await ForgetPairingAsync();
            BrowserInterop.Save(BrowserTailscaleNetwork.ControlServerKey, TailscaleControlServer.Text(server));
            SignedOut?.Invoke();
            signingIn = false;
            openedUrl = null;
            authUrl = null;
            return null;
        }
        catch (Exception error) when (Expected(error)) { return "Could not change the control server: " + error.Message; }
        finally
        {
            busy = false;
            if (network.Started) { login.IsVisible = logout.IsVisible = false; Show("Reload this page to use the new control server."); }
            else Restart();
        }
    }

    private string SignInText() => network.ControlServer is null ? "Sign in to Tailscale" : "Sign in to your control server";

    /// <summary>A sign-in page was offered but is not one this node may open.</summary>
    private bool Refused(string? url) => !string.IsNullOrEmpty(url) && network.LoginUrl(url) is null;

    private string RefusedText() => network.ControlServer is null
        ? "Tailscale offered a sign-in page outside tailscale.com, so tereditor did not open it."
        : "Your control server offered a sign-in page on another address, so tereditor did not open it. Enter the address the server itself uses.";

    /// <summary>Forgets this browser's tereditor pairing secret (memory file system and localStorage).</summary>
    internal static async Task ForgetPairingAsync()
    {
        BrowserInterop.Save(PairingKey, "");
        await Task.Run(() => { if (File.Exists(PairingPath)) File.Delete(PairingPath); });
    }

    private static async Task RestorePairingAsync()
    {
        var saved = BrowserInterop.Load(PairingKey);
        if (string.IsNullOrEmpty(saved)) return;
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PairingPath)!);
            File.WriteAllText(PairingPath, saved);
        });
    }

    private static async Task SavePairingAsync()
    {
        var text = await Task.Run(() => File.Exists(PairingPath) ? File.ReadAllText(PairingPath) : "");
        BrowserInterop.Save(PairingKey, text);
    }

    private static bool Expected(Exception error) => error is IOException or HttpRequestException or OperationCanceledException or
        UnauthorizedAccessException or System.Text.Json.JsonException or ObjectDisposedException or System.Runtime.InteropServices.JavaScript.JSException;
}