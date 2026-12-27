using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Tailscale.Host;

public sealed class TailscaleHost(TailscaleServing? serving = null) : PluginHostModule
{
    public override PluginContract Contract => TailscaleContract.Contract;
    public override IJsonTypeInfoResolver Json => TailscaleHostJson.Default;
    internal TailscaleNetwork Network { get; init; } = new();
    internal int PairingPort { get; init; } = TailscaleContract.DiscoveryPort;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var registry = new PairingRegistry(context.ReadState("devices", Array.Empty<ApprovedDevice>()), devices => context.WriteState("devices", devices));
        var lifetime = new CancellationTokenSource();
        var hostName = (string?)null;
        var detail = "Checking Tailscale…";
        const string Ready = "Ready to pair. Approve new devices below.";
        // An approved device the host cannot serve is shown here until one connects.
        void Served(string? problem)
        {
            if (problem is not null) context.Log.Warn(problem);
            Volatile.Write(ref detail, problem ?? Ready);
        }
        TailscaleStatus Status() => registry.Status(Volatile.Read(ref detail), Volatile.Read(ref hostName));
        void Publish() => context.Publish(TailscaleContract.Changed, Status());
        context.Method(TailscaleContract.Status, (_, _, _) => ValueTask.FromResult(Status()));
        context.Method(TailscaleContract.Decide, (request, _, _) => { registry.Decide(request.Id, request.Allow); Publish(); return ValueTask.FromResult(Status()); });
        context.Method(TailscaleContract.Revoke, (request, _, _) => { registry.Revoke(request.Id); Publish(); return ValueTask.FromResult(Status()); });
        var refresh = System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(1) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
        context.Method(TailscaleContract.Refresh, (_, _, _) => { refresh.Writer.TryWrite(true); return ValueTask.FromResult(Status()); });
        if (serving is not null)
        {
            serving.ApprovedNode = registry.ApprovedNode;
            serving.NodeAt = NodeAtAsync;
        }
        var run = Task.Run(async () =>
        {
            if (serving?.EnsureListening is null) { detail = "This host does not expose Tailscale pairing."; Publish(); return; }
            // Detection runs again on every refresh request while unavailable, so connecting Tailscale later is seen without a restart.
            while (!lifetime.IsCancellationRequested)
            {
                refresh.Reader.TryRead(out _);
                if (await ServeAsync()) return;
                try { await refresh.Reader.WaitToReadAsync(lifetime.Token); }
                catch (OperationCanceledException) { return; }
                Volatile.Write(ref detail, "Checking Tailscale…");
                Publish();
            }
        });
        // Requests expire without a call, so a sweep republishes and every client's prompt for an expired request comes down.
        var sweep = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try { while (await timer.WaitForNextTickAsync(lifetime.Token)) if (registry.Sweep()) Publish(); }
            catch (OperationCanceledException) { }
        });
        async Task<string?> NodeAtAsync(IPAddress address, CancellationToken token)
        {
            try { return (await Network.PeerAsync(address, token))?.Id; }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                context.Log.Warn("Tailscale did not say which device is connecting: " + error.Message);
                throw new IOException("Tailscale did not answer.", error);
            }
        }
        async Task<bool> ServeAsync()
        {
            try
            {
                var self = await Network.SelfAsync(lifetime.Token);
                var ip = self.Address;
                Volatile.Write(ref hostName, self.Name);
                using var listener = new HttpListener();
                // The Tailscale address only: never a LAN, wildcard or public one.
                listener.Prefixes.Add($"http://{ip}:{PairingPort}/");
                listener.Start();
                using var stop = lifetime.Token.Register(listener.Close);
                Volatile.Write(ref detail, Ready);
                Publish();
                using var slots = new SemaphoreSlim(8);
                var requests = new List<Task>();
                try
                {
                    while (!lifetime.IsCancellationRequested)
                    {
                        var http = await listener.GetContextAsync().WaitAsync(lifetime.Token);
                        if (!slots.Wait(0)) { http.Response.StatusCode = 503; http.Response.Close(); continue; }
                        requests.RemoveAll(task => task.IsCompleted);
                        requests.Add(Task.Run(async () =>
                        {
                            var pairing = http.Request.HttpMethod == "POST";
                            try { await HandleAsync(http, ip, hostName ?? ip.ToString(), registry, serving, Network, Served, lifetime.Token); Publish(); }
                            catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException or ObjectDisposedException)
                            {
                                // The device is told to look at this host's settings, so a failed pairing shows its cause there
                                // before the device hears of the failure.
                                try
                                {
                                    if (!lifetime.IsCancellationRequested)
                                    {
                                        if (pairing) { Served("Pairing request failed: " + error.Message); Publish(); }
                                        else context.Log.Debug("Tailscale request failed: " + error.Message);
                                    }
                                }
                                finally
                                {
                                    try { http.Response.StatusCode = 503; http.Response.Close(); } catch (Exception closeError) when (closeError is ObjectDisposedException or HttpListenerException or InvalidOperationException) { }
                                }
                            }
                            finally { slots.Release(); }
                        }, CancellationToken.None));
                    }
                }
                finally { listener.Close(); await Task.WhenAll(requests); }
                return true;
            }
            catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException or ObjectDisposedException)
            {
                if (!lifetime.IsCancellationRequested) { Volatile.Write(ref detail, "Pairing unavailable: " + error.Message); Publish(); }
                return lifetime.IsCancellationRequested;
            }
        }
        return ValueTask.FromResult<PluginDisposer?>(async () =>
        {
            if (serving is not null) serving.ApprovedNode = null;
            if (serving is not null) serving.NodeAt = null;
            await lifetime.CancelAsync();
            await run;
            await sweep;
            if (serving?.StopListening is { } stop) await stop();
            lifetime.Dispose();
        });
    }

    private static async Task HandleAsync(HttpListenerContext http, IPAddress hostAddress, string hostName, PairingRegistry registry, TailscaleServing serving, TailscaleNetwork network, Action<string?> served, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        // Identity comes from the connection's real source address; forwarded headers are ignored.
        var remote = http.Request.RemoteEndPoint?.Address;
        var identity = remote is null ? null : await network.PeerAsync(remote, timeout.Token);
        if (identity is null) { http.Response.StatusCode = 403; http.Response.Close(); return; }
        byte[] bytes;
        if (http.Request.HttpMethod == "GET" && http.Request.Url?.AbsolutePath == "/tereditor") bytes = PluginJson.SerializeToUtf8Bytes(new TailscaleHostInfo(hostName));
        else if (http.Request.HttpMethod == "POST" && http.Request.Url?.AbsolutePath == "/tereditor/pair")
        {
            var token = http.Request.Headers["X-tereditor-Pairing"] ?? "";
            var state = registry.Request(token, identity.Id, identity.Name, identity.User);
            var reply = new TailscalePairReply(state);
            if (state == "approved")
                try
                {
                    reply = reply with { Address = await serving.EnsureListening!(hostAddress.ToString(), timeout.Token) };
                    served(null);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception && !cancellationToken.IsCancellationRequested)
                {
                    served("Could not connect " + identity.Name + ": " + error.Message);
                    // The device gets only reasons worded for it; other exception text stays on this machine.
                    reply = new("unavailable", Problem: error is TailscaleServingException ? error.Message : "The host could not start listening on its Tailscale address.");
                    http.Response.StatusCode = 503;
                }
            bytes = PluginJson.SerializeToUtf8Bytes(reply);
        }
        else { http.Response.StatusCode = 404; http.Response.Close(); return; }
        http.Response.ContentType = "application/json";
        http.Response.ContentLength64 = bytes.Length;
        // A failure that used up the time limit is still answered.
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        writing.CancelAfter(TimeSpan.FromSeconds(10));
        await http.Response.OutputStream.WriteAsync(bytes, writing.Token);
        http.Response.Close();
    }
}