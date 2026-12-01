using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Tereditor.Plugins.Tailscale;
using Tereditor.UI.Android;

namespace Tereditor.Checks;

internal static class EmbeddedTailscaleChecks
{
    internal static async Task Run(string root)
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var operations = new List<string>();
        var running = false;
        var online = true;
        string Native(string operation, string input)
        {
            operations.Add(operation);
            if (operation == "start")
            {
                using var request = JsonDocument.Parse(input);
                Require(request.RootElement.GetProperty("stateDirectory").GetString() == Path.Combine(root, "tailscale-node"), "The native node must use private persistent state.");
                Require(request.RootElement.EnumerateObject().Select(property => property.Name).SequenceEqual(["stateDirectory", "hostname"]),
                    "Without a control server the node starts with exactly today's options: " + input);
                running = true;
            }
            if (operation == "logout") online = false;
            if (operation == "stop") running = false;
            return JsonSerializer.Serialize(new
            {
                state = online ? "Running" : "NeedsLogin",
                online = running && online,
                proxyAddress = $"socks5://127.0.0.1:{proxyPort}",
                proxyUsername = "fixture-user",
                proxyPassword = "fixture-secret",
                authUrl = "https://login.tailscale.com/a/fixture",
                peers = new[] { new { name = "fixture.tailnet.ts.net", address = "100.70.1.2" }, new { name = "bad", address = "192.168.0.1" } }
            });
        }
        var network = new EmbeddedTailscaleNetwork(Path.Combine(root, "tailscale-node"), Native,
            () => "{\"interfaces\":[],\"defaultInterface\":\"\",\"gateway\":\"\"}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await network.StartAsync(timeout.Token);
        await network.StartAsync(timeout.Token);
        Require(operations.Take(2).SequenceEqual(["network", "start"]), "Android connectivity must be supplied before starting tsnet; it cannot enumerate restricted netlink interfaces.");
        await network.UpdateNetworkAsync(timeout.Token);
        Require(operations.Count(operation => operation == "network") == 2, "Connectivity changes must update the native monitor without restarting identity.");
        Require(operations.Count(operation => operation == "start") == 1, "Repeated discovery must reuse one native node.");
        Require((await network.BootstrapAsync("fixture", timeout.Token)).Host == "100.70.1.2", "Embedded name lookup must use its own peer map.");
        try { await network.BootstrapAsync("192.168.0.1", timeout.Token); throw new InvalidOperationException("A LAN address escaped netmap validation."); }
        catch (IOException) { }
        var probe = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = socket.GetStream();
            var greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, timeout.Token);
            Require(greeting[0] == 5, "Embedded HTTP must use SOCKS5.");
            var methods = new byte[greeting[1]];
            await stream.ReadExactlyAsync(methods, timeout.Token);
            Require(methods.Contains((byte)2), "The local proxy must support credential authentication.");
            await stream.WriteAsync(new byte[] { 5, 2 }, timeout.Token);
            var auth = new byte[2];
            await stream.ReadExactlyAsync(auth, timeout.Token);
            var username = new byte[auth[1]];
            await stream.ReadExactlyAsync(username, timeout.Token);
            var length = new byte[1];
            await stream.ReadExactlyAsync(length, timeout.Token);
            var password = new byte[length[0]];
            await stream.ReadExactlyAsync(password, timeout.Token);
            Require(Encoding.UTF8.GetString(username) == "fixture-user" && Encoding.UTF8.GetString(password) == "fixture-secret", "The private proxy credentials must reach SOCKS authentication.");
            await stream.WriteAsync(new byte[] { 1, 0 }, timeout.Token);
            var command = new byte[4];
            await stream.ReadExactlyAsync(command, timeout.Token);
            Require(command[0] == 5 && command[1] == 1 && command[3] == 1, "The bootstrap destination must be a numeric IPv4 SOCKS connection.");
            var destination = new byte[6];
            await stream.ReadExactlyAsync(destination, timeout.Token);
            Require(new IPAddress(destination[..4]).ToString() == "100.70.1.2" && destination[4] * 256 + destination[5] == TailscaleContract.DiscoveryPort,
                "Bootstrap HTTP must target the peer through the proxy, never an OS socket or local DNS.");
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, timeout.Token);
            var request = new StringBuilder();
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var one = new byte[1];
                await stream.ReadExactlyAsync(one, timeout.Token);
                request.Append((char)one[0]);
                Require(request.Length < 8192, "The discovery request must be bounded.");
            }
            Require(request.ToString().StartsWith("GET /tereditor ", StringComparison.Ordinal) && !request.ToString().Contains("fixture-secret", StringComparison.Ordinal),
                "Proxy credentials must not leak into the host HTTP request.");
            const string body = "{\"name\":\"tereditor fixture\"}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), timeout.Token);
        }, timeout.Token);
        using (var client = new TailscaleClient(network))
        {
            var discovered = await client.DiscoverAsync(timeout.Token);
            Require(discovered.Count == 1 && discovered[0] == new TailscalePeer("tereditor fixture", "100.70.1.2"), "Discovery must probe only eligible peers and keep their numeric embedded route.");
        }
        await probe;
        await network.LoginAsync(timeout.Token);
        await network.LogoutAsync(timeout.Token);
        Require(!(await network.RefreshAsync(timeout.Token)).Online, "Logout must clear connected state.");
        await network.DisposeAsync();
        await network.DisposeAsync();
        Require(operations.Count(operation => operation == "stop") == 1, "Disposal must stop the node once.");
        online = true;
        await using var firstActivity = new EmbeddedTailscaleNetwork(Path.Combine(root, "tailscale-node"), Native);
        await firstActivity.StartAsync(timeout.Token);
        await using var replacementActivity = new EmbeddedTailscaleNetwork(Path.Combine(root, "tailscale-node"), Native);
        await replacementActivity.StartAsync(timeout.Token);
        await firstActivity.DisposeAsync();
        Require((await replacementActivity.RefreshAsync(timeout.Token)).Online,
            "Disposing a previous activity must not stop the replacement activity's native singleton.");
        Require(replacementActivity.LoginUrl("https://login.tailscale.com/a/test") is not null &&
            replacementActivity.LoginUrl("http://login.tailscale.com/a/test") is null &&
            replacementActivity.LoginUrl("https://tailscale.com.attacker.test/") is null,
            "Only HTTPS Tailscale authentication pages may launch in the browser.");
        Require(!File.Exists(Path.Combine(root, TailscaleControlServer.FileName)) && !File.Exists(Path.Combine(root, "tailscale-node", TailscaleControlServer.MarkerName)),
            "Tailscale's own server writes no control server file or marker.");
        await ControlServer(Path.Combine(root, "control-server"), timeout.Token);
        Console.WriteLine("PASS embedded Tailscale: persistent node lifecycle, private netmap discovery, authenticated SOCKS HTTP routing without system VPN/DNS, one identity per control server");
    }

    /// <summary>
    /// The control server choice (experimental, untested): the chosen server reaches the node, sign-in pages are checked
    /// against the server the node runs with, and an identity is never reused with another server.
    /// </summary>
    private static async Task ControlServer(string root, CancellationToken token)
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var state = Path.Combine(root, "tailscale-node");
        var identity = Path.Combine(state, "tailscaled.state");
        var setting = Path.Combine(root, TailscaleControlServer.FileName);
        var operations = new List<string>();
        var starts = new List<string?>();
        var running = false;
        string Native(string operation, string input)
        {
            operations.Add(operation);
            if (operation == "start")
            {
                using var request = JsonDocument.Parse(input);
                starts.Add(request.RootElement.TryGetProperty("controlUrl", out var control) ? control.GetString() : null);
                Require(!request.RootElement.TryGetProperty("authKey", out _), "The app never sends an auth key.");
                // A real node keeps its identity in its state directory; a fresh one is created only when none is there.
                if (!File.Exists(identity)) File.WriteAllText(identity, "node-" + starts.Count);
                running = true;
            }
            if (operation == "stop") running = false;
            return JsonSerializer.Serialize(new { state = running ? "NeedsLogin" : "Stopped", online = false, authUrl = "", peers = Array.Empty<object>() });
        }
        await using var network = new EmbeddedTailscaleNetwork(state, Native);
        await network.StartAsync(token);
        Require(starts.SequenceEqual([null]) && network.ControlServer is null && File.ReadAllText(identity) == "node-1", "The default node starts on Tailscale's server.");
        Require(!await network.ChangeControlServerAsync(null, token), "Choosing the same server changes nothing.");

        TailscaleControlServer.TryParse("https://headscale.example.com", out var headscale, out _);
        operations.Clear();
        Require(await network.ChangeControlServerAsync(headscale, token), "A new control server is a change.");
        Require(operations.SequenceEqual(["logout", "stop"]), "Changing the server signs the old node out, then stops it: " + string.Join(",", operations));
        Require(!Directory.Exists(state) && TailscaleControlServer.Load(setting)?.ToString() == headscale!.ToString(), "The old identity is deleted and the choice saved.");
        await network.StartAsync(token);
        Require(starts.SequenceEqual([null, "https://headscale.example.com"]) && File.ReadAllText(identity) == "node-2", "The node joins the new server as a new device.");
        Require(File.ReadAllText(Path.Combine(state, TailscaleControlServer.MarkerName)).Trim() == "https://headscale.example.com", "The identity records its server.");
        Require(network.ControlServer?.ToString() == headscale!.ToString() &&
            network.LoginUrl("https://headscale.example.com/register/abc") is not null && network.LoginUrl("https://login.tailscale.com/a/1") is null &&
            network.LoginUrl("https://headscale.example.com.evil.example/register/abc") is null, "Sign-in pages are checked against the server the node runs with.");

        // A choice changed behind the node's back (or a crash between steps) still never reuses an identity.
        await network.DisposeAsync();
        TailscaleControlServer.Save(setting, null);
        await using var restarted = new EmbeddedTailscaleNetwork(state, Native);
        await restarted.StartAsync(token);
        Require(starts[^1] is null && File.ReadAllText(identity) == "node-3" && !File.Exists(Path.Combine(state, TailscaleControlServer.MarkerName)),
            "An identity whose marker names another server is deleted before the node starts.");
        await using var again = new EmbeddedTailscaleNetwork(state, Native);
        await again.StartAsync(token);
        Require(File.ReadAllText(identity) == "node-3", "The same server keeps its identity across restarts.");
    }
}