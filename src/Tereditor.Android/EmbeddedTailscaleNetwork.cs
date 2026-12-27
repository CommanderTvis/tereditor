using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Tailscale;

namespace Tereditor.UI.Android;

/// <summary>The app-private userspace node. Neither the system VPN nor another application's state is used.</summary>
internal sealed class EmbeddedTailscaleNetwork : ITailscaleClientNetwork, IAsyncDisposable
{
    private static readonly SemaphoreSlim NativeGate = new(1, 1);
    private static EmbeddedTailscaleNetwork? nativeOwner;
    private readonly Func<string, string, string> native;
    private readonly Func<string>? networkSnapshot;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string stateDirectory;
    private readonly string controlServerPath;
    private volatile EmbeddedTailscaleStatus? status;
    private long statusUpdated;
    private bool started;
    private bool disposed;

    internal EmbeddedTailscaleNetwork(string stateDirectory, Func<string, string, string>? native = null, Func<string>? networkSnapshot = null)
    {
        this.stateDirectory = stateDirectory;
        controlServerPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateDirectory))!, TailscaleControlServer.FileName);
        this.native = native ?? NativeCall;
        this.networkSnapshot = networkSnapshot;
    }

    internal async Task<EmbeddedTailscaleStatus> StartAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!started)
            {
                var server = await Task.Run(PrepareState, cancellationToken);
                var options = new JsonObject { ["stateDirectory"] = stateDirectory, ["hostname"] = "tereditor-android" };
                // Tailscale's own server is the native default: the start options stay exactly as they were without a choice.
                if (server is not null) options["controlUrl"] = TailscaleControlServer.Text(server);
                status = await CallAsync("start", options.ToJsonString(), cancellationToken);
                ControlServer = server;
                started = true;
            }
            return status!;
        }
        finally { gate.Release(); }
    }

    /// <summary>The control server the running node was started with; null is Tailscale's own. Sign-in pages are checked against it.</summary>
    internal Uri? ControlServer { get; private set; }

    /// <summary>The saved control server choice, read off the caller's thread.</summary>
    internal Task<Uri?> SavedControlServerAsync() => Task.Run(() => TailscaleControlServer.Load(controlServerPath));

    /// <summary>
    /// Reads the saved control server and makes sure the stored identity belongs to it. An identity is never reused with
    /// another server: when the marker kept with it names a different one, the node state is deleted first. No marker
    /// means Tailscale's own server, so that path only reads.
    /// </summary>
    private Uri? PrepareState()
    {
        var server = TailscaleControlServer.Load(controlServerPath);
        var marker = Path.Combine(stateDirectory, TailscaleControlServer.MarkerName);
        var stored = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
        if (stored != TailscaleControlServer.Text(server)) DeleteState();
        Directory.CreateDirectory(stateDirectory);
        if (server is not null && stored != TailscaleControlServer.Text(server)) File.WriteAllText(marker, TailscaleControlServer.Text(server) + "\n");
        return server;
    }

    private void DeleteState()
    {
        if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, recursive: true);
    }

    /// <summary>
    /// Switches to another control server: signs the running node out of the old one where it can, stops it, deletes its
    /// identity and saves the choice. The next start joins the new server as a new device. Returns false when nothing changed.
    /// </summary>
    internal async Task<bool> ChangeControlServerAsync(Uri? server, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (TailscaleControlServer.Text(await SavedControlServerAsync()) == TailscaleControlServer.Text(server)) return false;
            if (started)
            {
                // Best effort: an unreachable old server must not keep its identity in use. The identity is deleted below either way.
                try { await CallAsync("logout", "{}", cancellationToken); }
                catch (IOException) { }
                await NativeGate.WaitAsync(CancellationToken.None);
                try
                {
                    if (nativeOwner == this)
                    {
                        try { await Task.Run(() => native("stop", "{}")); }
                        finally { nativeOwner = null; }
                    }
                }
                finally { NativeGate.Release(); }
                started = false;
                status = null;
                ControlServer = null;
            }
            await Task.Run(() =>
            {
                DeleteState();
                TailscaleControlServer.Save(controlServerPath, server);
            }, CancellationToken.None);
            return true;
        }
        finally { gate.Release(); }
    }

    internal async Task<EmbeddedTailscaleStatus> RefreshAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
        return await ExecuteAsync("status", cancellationToken);
    }

    internal async Task<EmbeddedTailscaleStatus> LoginAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
        return await ExecuteAsync("login", cancellationToken);
    }

    internal async Task LogoutAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync("logout", cancellationToken);
    }

    internal async Task UpdateNetworkAsync(CancellationToken cancellationToken)
    {
        if (networkSnapshot is null) return;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (disposed || !started) return;
            status = await CallAsync("network", await Task.Run(networkSnapshot, cancellationToken), cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<EmbeddedTailscaleStatus> ExecuteAsync(string operation, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return status = await CallAsync(operation, "{}", cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<EmbeddedTailscaleStatus> CallAsync(string operation, string input, CancellationToken cancellationToken)
    {
        // Native operations have their own finite timeout. Do not abandon an in-flight call: the next
        // operation, especially stop/logout, must run after it rather than racing the native singleton.
        cancellationToken.ThrowIfCancellationRequested();
        await NativeGate.WaitAsync(cancellationToken);
        try
        {
            if (operation == "start")
            {
                // Activity recreation can overlap asynchronous disposal. A replacement owns the singleton
                // before an old disposer runs; the old disposer then cannot stop the replacement node.
                if (nativeOwner is { } previous && previous != this)
                    await Task.Run(() => previous.native("stop", "{}"));
                nativeOwner = this;
                if (networkSnapshot is not null)
                {
                    var network = await Task.Run(() => native("network", networkSnapshot()));
                    var result = JsonSerializer.Deserialize(network, AndroidJson.CaseInsensitive.EmbeddedTailscaleStatus);
                    if (!string.IsNullOrEmpty(result?.Error)) throw new IOException(result.Error);
                }
            }
            else if (nativeOwner != this) throw new IOException("This Tailscale session has been replaced. Reopen the connection screen.");
            var json = await Task.Run(() => native(operation, input));
            var reply = JsonSerializer.Deserialize(json, AndroidJson.CaseInsensitive.EmbeddedTailscaleStatus) ?? throw new IOException("Tailscale sent no status.");
            if (!string.IsNullOrEmpty(reply.Error)) throw new IOException(reply.Error);
            statusUpdated = Environment.TickCount64;
            return reply;
        }
        finally { NativeGate.Release(); }
    }

    /// <summary>A handler over the node's proxy. Pairing and RPC must use it: ordinary sockets do not route through the embedded node.</summary>
    public HttpMessageHandler CreateHandler()
    {
        var current = status ?? throw new IOException("Sign in to Tailscale before connecting.");
        if (!Uri.TryCreate(current.ProxyAddress, UriKind.Absolute, out var proxy) || proxy.Scheme != "socks5" ||
            proxy.Host != "127.0.0.1" || proxy.UserInfo.Length != 0 || proxy.AbsolutePath != "/" ||
            proxy.Query.Length != 0 || proxy.Fragment.Length != 0 || current.ProxyUsername.Length == 0 || current.ProxyPassword.Length == 0)
            throw new IOException("The embedded Tailscale proxy is unavailable. Reopen Tailscale and retry.");
        return new SocketsHttpHandler
        {
            Proxy = new WebProxy(proxy) { Credentials = new NetworkCredential(current.ProxyUsername, current.ProxyPassword) },
            UseProxy = true,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
    }

    public async Task<IReadOnlyList<TailscalePeer>> PeersAsync(CancellationToken cancellationToken)
    {
        var current = await StartAsync(cancellationToken);
        if (Environment.TickCount64 - Interlocked.Read(ref statusUpdated) >= 1000) current = await RefreshAsync(cancellationToken);
        if (!current.Online) throw new IOException("Tailscale is not connected. Finish signing in or ask your tailnet administrator to approve this device.");
        return current.Peers.Where(peer => peer.Name.Length > 0 && IPAddress.TryParse(peer.Address, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && TailscaleCli.IsTailnetAddress(ip)).Take(256).ToArray();
    }

    public async Task<Uri> BootstrapAsync(string host, CancellationToken cancellationToken)
    {
        var peers = await PeersAsync(cancellationToken);
        var input = host.Trim().TrimEnd('.');
        var matches = peers.Where(peer => peer.Address == input || peer.Name.Equals(input, StringComparison.OrdinalIgnoreCase) ||
            peer.Name.Split('.')[0].Equals(input, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1) throw new IOException("More than one Tailscale device has that short name. Choose a discovered host or use its full name.");
        var peer = matches.SingleOrDefault();
        if (peer is null) throw new IOException("This host is not an online device in tereditor's tailnet. Refresh hosts or check its Tailscale connection.");
        // Use an address from the embedded netmap, never system DNS or an arbitrary user-supplied socket.
        return new UriBuilder("http", peer.Address, TailscaleContract.DiscoveryPort).Uri;
    }

    /// <summary>The sign-in page this node may open: the shared filter, checked against the server the node was started with.</summary>
    internal Uri? LoginUrl(string? value) => TailscalePeers.LoginUrl(value, ControlServer);

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            await NativeGate.WaitAsync();
            try
            {
                if (nativeOwner == this)
                {
                    try { await Task.Run(() => native("stop", "{}")); }
                    catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException) { }
                    finally { nativeOwner = null; }
                }
            }
            finally { NativeGate.Release(); }
            status = null;
        }
        finally { gate.Release(); }
    }

    private static string NativeCall(string operation, string input)
    {
        IntPtr reply;
        try { reply = Native.Call(operation, input); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("Embedded Tailscale is missing from this package. Install a complete tereditor Android build.", error); }
        if (reply == IntPtr.Zero) throw new IOException("Embedded Tailscale could not return its status.");
        try { return Marshal.PtrToStringUTF8(reply) ?? throw new IOException("Embedded Tailscale sent no status."); }
        finally { Native.Free(reply); }
    }

    private static class Native
    {
        [DllImport("TereditorTailscale", EntryPoint = "sr_ts_call", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Call([MarshalAs(UnmanagedType.LPUTF8Str)] string operation, [MarshalAs(UnmanagedType.LPUTF8Str)] string input);
        [DllImport("TereditorTailscale", EntryPoint = "sr_ts_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Free(IntPtr value);
    }
}

// Keep credentials out of synthesized record ToString() output and UI messages.
internal sealed class EmbeddedTailscaleStatus
{
    public string State { get; set; } = "Starting";
    public string AuthUrl { get; set; } = "";
    public bool Online { get; set; }
    public TailscalePeer[] Peers { get; set; } = [];
    public string ProxyAddress { get; set; } = "";
    public string ProxyUsername { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public string? Error { get; set; }
}