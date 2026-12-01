using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;

using Tereditor.Host.Client;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Tailscale;

namespace Tereditor.Checks;

/// <summary>
/// The browser client's Tailscale pieces that run headlessly: manifest and cache versioning, the lazy-download state
/// machine over a fake store, peer resolution, and pairing HTTP and WebSocket RPC carried over dialed streams (the
/// browser's tailnet route) against the real bootstrap and RPC listeners.
/// </summary>
internal static class BrowserTailscaleChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private const string ManifestJson = """{"version":"1.104.1","build":"1.104.1-abc","module":"tailscale/1.104.1-abc/tereditor-tailscale.wasm","exec":"tailscale/1.104.1-abc/wasm_exec.js","size":1000,"transferSize":4696811}""";

    internal static async Task Run()
    {
        Manifest();
        await Download();
        Peers();
        ControlServer();
        Console.WriteLine("PASS Browser Tailscale: manifest, cache versioning, lazy download, cancel, failure and retry, peer resolution, control server validation and sign-in filter");
    }

    private static void Manifest()
    {
        var manifest = TailscaleWasmManifest.Parse(ManifestJson);
        Require(manifest.CacheName == "tereditor-tailscale-1.104.1-abc", "Each build has its own Cache Storage name.");
        Require(manifest.TransferLabel == "~4.7 MB", "The download button names the compressed size: " + manifest.TransferLabel);
        var stale = manifest.Stale(["tereditor-tailscale-1.104.1-abc", "tereditor-tailscale-1.102.0-old", "other-app", "tereditor-tailscale-1.104.1-def"]);
        Require(stale.SequenceEqual(["tereditor-tailscale-1.102.0-old", "tereditor-tailscale-1.104.1-def"]), "Only other builds of this cache are stale; foreign caches are kept.");
        foreach (var bad in new[]
        {
            ManifestJson.Replace("tailscale/1.104.1-abc/tereditor", "https://evil.example/tereditor", StringComparison.Ordinal),
            ManifestJson.Replace("tailscale/1.104.1-abc/wasm_exec", "tailscale/../wasm_exec", StringComparison.Ordinal),
            ManifestJson.Replace("\"size\":1000", "\"size\":0", StringComparison.Ordinal),
            ManifestJson.Replace("1.104.1-abc\",\"module", "a/b\",\"module", StringComparison.Ordinal),
        })
        {
            var refused = false;
            try { TailscaleWasmManifest.Parse(bad); }
            catch (Exception error) when (error is FormatException or System.Text.Json.JsonException) { refused = true; }
            Require(refused, "Manifests naming other origins, parent paths, empty modules or unsafe build names are refused.");
        }
    }

    private sealed class FakeStore : ITailscaleWasmStore
    {
        internal readonly HashSet<string> Caches = ["tereditor-tailscale-1.0.0-old", "unrelated"];
        internal string? FailManifest;
        internal string? FailDownload;
        internal TaskCompletionSource? Gate;
        internal int Downloads;

        public Task<string> ManifestAsync(CancellationToken cancellationToken) =>
            FailManifest is { } message ? Task.FromException<string>(new HttpRequestException(message)) : Task.FromResult(ManifestJson);
        public Task<IReadOnlyList<string>> CacheNamesAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Caches.ToArray());
        public Task DeleteCacheAsync(string name, CancellationToken cancellationToken) { Caches.Remove(name); return Task.CompletedTask; }
        public Task<bool> IsCachedAsync(TailscaleWasmManifest manifest, CancellationToken cancellationToken) => Task.FromResult(Caches.Contains(manifest.CacheName));

        public async Task DownloadAsync(TailscaleWasmManifest manifest, IProgress<long> progress, CancellationToken cancellationToken)
        {
            Downloads++;
            progress.Report(250);
            if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            progress.Report(500);
            if (FailDownload is { } message) throw new IOException(message);
            cancellationToken.ThrowIfCancellationRequested();
            Caches.Add(manifest.CacheName);
        }
    }

    private static async Task Download()
    {
        var store = new FakeStore();
        var module = new TailscaleWasmModule(store);
        var states = new List<TailscaleWasmState>();
        module.Changed += () => states.Add(module.State);
        await module.CheckAsync(CancellationToken.None);
        Require(module.State == TailscaleWasmState.NotDownloaded && store.Downloads == 0, "Opening the option checks the cache but never downloads.");
        Require(states.SequenceEqual([TailscaleWasmState.Checking, TailscaleWasmState.NotDownloaded]), "Checking is visible while the manifest loads.");

        store.Gate = new();
        var running = module.DownloadAsync();
        Require(module.State == TailscaleWasmState.Downloading && module.Progress == 0.25, "Progress reports decoded module bytes against the manifest size.");
        module.Cancel();
        await running;
        Require(module.State == TailscaleWasmState.NotDownloaded && module.Downloaded == 0 && !store.Caches.Contains("tereditor-tailscale-1.104.1-abc"),
            "Canceling returns to the offer and caches nothing.");

        store.Gate = null;
        store.FailDownload = "connection reset";
        await module.DownloadAsync();
        Require(module.State == TailscaleWasmState.Failed && module.Error!.Contains("connection reset", StringComparison.Ordinal) && store.Caches.Contains("tereditor-tailscale-1.0.0-old"),
            "A failed download reports why and keeps older caches.");

        store.FailDownload = null;
        await module.DownloadAsync();
        Require(module.State == TailscaleWasmState.Cached && module.Progress == 1, "Retrying after a failure downloads and caches.");
        Require(!store.Caches.Contains("tereditor-tailscale-1.0.0-old") && store.Caches.Contains("unrelated"), "Caching a build deletes older builds' caches only.");

        var revisit = new TailscaleWasmModule(store);
        await revisit.CheckAsync(CancellationToken.None);
        Require(revisit.State == TailscaleWasmState.Cached && store.Downloads == 3, "A later visit finds the cached build and skips the download.");

        var broken = new TailscaleWasmModule(new FakeStore { FailManifest = "404" });
        await broken.CheckAsync(CancellationToken.None);
        Require(broken.State == TailscaleWasmState.Failed && broken.Manifest is null, "A server without the module reports an error with retry instead of an offer.");
        await broken.DownloadAsync();
        Require(broken.State == TailscaleWasmState.Failed, "Nothing downloads without a manifest.");
    }

    private static void Peers()
    {
        TailscalePeer[] peers = [new("studio.tail1234.ts.net", "100.70.1.2"), new("laptop.tail1234.ts.net", "100.70.1.3"), new("laptop.other.ts.net", "100.70.1.4"), new("odd.tail1234.ts.net", "192.168.1.9")];
        Require(TailscalePeers.Resolve(peers, "STUDIO").ToString() == "http://100.70.1.2:54124/", "Short names resolve case-insensitively to the numeric bootstrap address.");
        Require(TailscalePeers.Resolve(peers, "laptop.tail1234.ts.net.").Host == "100.70.1.3", "Full MagicDNS names resolve without system DNS.");
        static bool Refused(Action action) { try { action(); return false; } catch (IOException) { return true; } }
        Require(Refused(() => TailscalePeers.Resolve(peers, "laptop")), "An ambiguous short name is refused.");
        Require(Refused(() => TailscalePeers.Resolve(peers, "missing")), "Unknown devices are refused.");
        Require(Refused(() => TailscalePeers.Resolve(peers, "odd")), "A peer without a tailnet address is refused.");
        Require(TailscalePeers.LoginUrl("https://login.tailscale.com/a/123") is not null && TailscalePeers.LoginUrl("http://login.tailscale.com/a") is null &&
            TailscalePeers.LoginUrl("https://tailscale.com.evil.example/a") is null, "Only HTTPS Tailscale sign-in pages open.");
    }

    /// <summary>The control server choice (experimental, untested): what is accepted, and which sign-in pages open with it.</summary>
    private static void ControlServer()
    {
        static Uri? Accepted(string? text) => TailscaleControlServer.TryParse(text, out var server, out var problem)
            ? server : problem is { Length: > 0 } ? null : throw new InvalidOperationException("A refusal must say why.");
        Require(TailscaleControlServer.TryParse(null, out var none, out _) && none is null && TailscaleControlServer.TryParse("  ", out none, out _) && none is null,
            "Empty means Tailscale's own server.");
        Require(Accepted("https://Headscale.Example.com/")?.ToString() == "https://headscale.example.com/" &&
            TailscaleControlServer.Text(Accepted(" https://headscale.example.com ")) == "https://headscale.example.com" &&
            TailscaleControlServer.Text(Accepted("https://headscale.example.com:8443")) == "https://headscale.example.com:8443" &&
            TailscaleControlServer.Text(Accepted("https://headscale.example.com:443")) == "https://headscale.example.com",
            "An https origin is accepted and normalized to scheme, lowercase host and port.");
        Require(TailscaleControlServer.Text(Accepted("https://bücher.example")) == "https://xn--bcher-kva.example", "Unicode hosts are kept in their punycode form.");
        Require(Accepted("https://[fd7a:115c:a1e0::1]:8080") is not null && Accepted("https://100.64.0.1") is not null, "Numeric hosts are accepted.");
        foreach (var refused in new[]
        {
            "http://headscale.example.com", "ftp://headscale.example.com", "headscale.example.com", "//headscale.example.com", "javascript:alert(1)",
            "https://user:pass@headscale.example.com", "https://user@headscale.example.com", "https://headscale.example.com/path", "https://headscale.example.com/?a=1",
            "https://headscale.example.com/#x", "https://headscale.example.com?", "https://evil.example\\@headscale.example.com", "https://headscale.example.com.",
            "https://head scale.example.com", "https://headscale.example\n.com", "https://headscale.example.com\t/x", "https://" + new string('a', 600) + ".example", "file:///etc/passwd", "https://",
        })
            Require(Accepted(refused) is null, "A control server address must be a plain https origin: " + refused);
        Require(!TailscaleControlServer.TryParse("http://headscale.example.com", out _, out var http) && http!.StartsWith("Use an https:// address.", StringComparison.Ordinal),
            "Plain http is refused with a plain message.");

        // Without a control server: exactly today's filter.
        Require(TailscalePeers.LoginUrl("https://login.tailscale.com/a/1", null) is not null && TailscalePeers.LoginUrl("https://headscale.example.com/register/1", null) is null,
            "Without a control server only Tailscale's pages open.");
        var server = Accepted("https://headscale.example.com")!;
        Require(TailscalePeers.LoginUrl("https://headscale.example.com/register/abc", server) is not null &&
            TailscalePeers.LoginUrl("https://HEADSCALE.example.com/oidc/register/abc", server) is not null &&
            TailscalePeers.LoginUrl("https://headscale.example.com:443/register/abc", server) is not null, "The control server's own sign-in pages open.");
        foreach (var refused in new[]
        {
            "https://login.tailscale.com/a/1", "http://headscale.example.com/register/abc", "https://headscale.example.com:8443/register/abc",
            "https://headscale.example.com.evil.example/register", "https://evilheadscale.example.com/register", "https://sub.headscale.example.com/register",
            "https://example.com/register", "https://headscale.example.com@evil.example/register", "https://user@headscale.example.com/register",
            "https://evil.example\\@headscale.example.com/register", "https://evil.example\\.headscale.example.com/register", "https://headscale.example.com./register",
            "https://xn--headscale-xyz.example.com/register", "https://hеadscale.example.com/register", "javascript://headscale.example.com/%0aalert(1)",
            "data:text/html,https://headscale.example.com", "/register/abc", "", "https://evil.example/https://headscale.example.com/register",
        })
            Require(TailscalePeers.LoginUrl(refused, server) is null, "With a control server only its own https host and port open: " + refused);
        var custom = Accepted("https://headscale.example.com:8443")!;
        Require(TailscalePeers.LoginUrl("https://headscale.example.com:8443/register/1", custom) is not null && TailscalePeers.LoginUrl("https://headscale.example.com/register/1", custom) is null,
            "The port is part of the control server.");

        var path = Path.Combine(Path.GetTempPath(), "tereditor-control-" + Guid.NewGuid().ToString("N"), TailscaleControlServer.FileName);
        try
        {
            Require(TailscaleControlServer.Load(path) is null, "No saved choice means Tailscale's own server.");
            TailscaleControlServer.Save(path, server);
            Require(TailscaleControlServer.Load(path)?.ToString() == server.ToString(), "The saved choice reads back.");
            File.WriteAllText(path, "http://headscale.example.com");
            Require(TailscaleControlServer.Load(path) is null, "An invalid saved choice falls back to Tailscale's own server.");
            TailscaleControlServer.Save(path, null);
            Require(!File.Exists(path), "Choosing Tailscale's own server removes the file.");
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }

        // The blocked or unreachable message (the browser cannot tell them apart) and when the reach check runs at all.
        const string origin = "https://commandertvis.github.io";
        var blockedText = TailscaleControlServer.BlockedText(server, origin);
        Require(blockedText.Contains("could not reach", StringComparison.Ordinal) && blockedText.Contains("may need to allow", StringComparison.Ordinal) &&
            blockedText.Contains(origin, StringComparison.Ordinal) && blockedText.Contains(TailscaleControlServer.Label, StringComparison.Ordinal) &&
            !blockedText.Contains("443", StringComparison.Ordinal), "The message names the page origin and the label, and skips port 443 when the address already uses it.");
        Require(TailscaleControlServer.BlockedText(custom, origin).Contains("port 443", StringComparison.Ordinal), "Another port gets the port 443 note.");
        Require(TailscaleControlServer.BrowserDocsUrl.EndsWith("/docs/tailscale.md#let-the-browser-page-reach-your-headscale-server", StringComparison.Ordinal), "The link points at the documentation section.");
        Require(TailscaleControlServer.ShouldCheckReach(server, false, "", "NeedsLogin") && TailscaleControlServer.ShouldCheckReach(server, false, null, "NoState"), "A Headscale node with no sign-in page gets the check.");
        Require(!TailscaleControlServer.ShouldCheckReach(null, false, "", "NeedsLogin") && !TailscaleControlServer.ShouldCheckReach(server, true, "", "Running") &&
            !TailscaleControlServer.ShouldCheckReach(server, false, "https://headscale.example.com/register/1", "NeedsLogin") && !TailscaleControlServer.ShouldCheckReach(server, false, "", "NeedsMachineAuth"),
            "Tailscale's own server, an online node, a known sign-in page and a pending approval never get the check.");
        Require(TailscaleControlServer.Label == "(experimental, untested)" && Tereditor.Plugins.Tailscale.UI.TailscaleControlServerView.Summary(server).EndsWith(TailscaleControlServer.Label, StringComparison.Ordinal) &&
            Tereditor.Plugins.Tailscale.UI.TailscaleControlServerView.Summary(null).Length == 0, "Every Headscale choice is labeled (experimental, untested).");
    }

    /// <summary>
    /// Pairing HTTP and the RPC WebSocket over dialed streams: the route a browser takes through its own node. Called
    /// from the Tailscale transport check with its real bootstrap listener and approved endpoint.
    /// </summary>
    internal static async Task StreamRoutes(int bootstrapPort, string pairingToken, Uri endpoint, CancellationToken token)
    {
        var dials = new List<int>();
        async ValueTask<Stream> Dial(Uri uri, CancellationToken cancellation)
        {
            lock (dials) dials.Add(uri.Port);
            var client = new TcpClient();
            try { await client.ConnectAsync(IPAddress.Loopback, uri.Port, cancellation); return new OwnedStream(client); }
            catch { client.Dispose(); throw; }
        }
        using (var http = new HttpClient(new StreamHttpHandler(Dial)) { BaseAddress = new Uri($"http://127.0.0.1:{bootstrapPort}/") })
        {
            var discovery = await http.GetStringAsync("tereditor", token);
            Require(discovery.Contains("fixture.tailnet.ts.net", StringComparison.Ordinal), "Discovery answers over a dialed stream.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "tereditor/pair");
            request.Headers.Add("X-tereditor-Pairing", pairingToken);
            using var response = await http.SendAsync(request, token);
            var reply = await response.Content.ReadFromJsonAsync<TailscalePairReply>(PluginJson.Options, token);
            Require(reply is { State: "approved" } && reply.Address == endpoint.ToString(), "Pairing over a dialed stream returns the approved endpoint.");
        }
        using (RpcTransports.RegisterStreamTransport(endpoint, cancellation => Dial(endpoint, cancellation)))
        using (var state = new RemoteStateAdapter(endpoint, pairingToken))
        {
            var handshake = await state.GetHandshakeAsync(token);
            Require(handshake.ProtocolVersion > 0, "WebSocket RPC authenticates over a dialed stream.");
        }
        Require(dials.Contains(bootstrapPort) && dials.Contains(endpoint.Port), "Both pairing and RPC used the registered stream dialer.");
        using (RpcTransports.RegisterStreamTransport(endpoint, (_ => throw new IOException("unreachable"))))
        using (var state = new RemoteStateAdapter(endpoint, pairingToken))
        {
            var failed = false;
            using var brief = CancellationTokenSource.CreateLinkedTokenSource(token);
            brief.CancelAfter(TimeSpan.FromSeconds(2));
            try { await state.GetHandshakeAsync(brief.Token); }
            catch (Exception error) when (RemoteErrors.IsTransport(error) || error is IOException or OperationCanceledException) { failed = !token.IsCancellationRequested; }
            Require(failed, "A registered stream route is used exclusively; a failed dial never falls back to ordinary sockets.");
        }
        Console.WriteLine("PASS Browser Tailscale streams: discovery, pairing and WebSocket RPC over dialed streams");
    }

    private sealed class OwnedStream(TcpClient client) : Stream
    {
        private readonly NetworkStream inner = client.GetStream();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) client.Dispose(); base.Dispose(disposing); }
    }
}