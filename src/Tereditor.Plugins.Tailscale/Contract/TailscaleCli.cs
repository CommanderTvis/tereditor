using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Tereditor.Plugins.Tailscale;

public static class TailscaleCli
{
    /// <summary>
    /// Tailscale's own ranges, which are also Headscale's defaults; other Headscale prefixes are not supported. Pairing trusts no other address.
    /// </summary>
    public static bool IsTailnetAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ||
            address.AddressFamily == AddressFamily.InterNetworkV6 && bytes.AsSpan(0, 6).SequenceEqual(new byte[] { 0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0 });
    }

    /// <summary>Set by checks to run a fake CLI.</summary>
    internal static string? ExecutableOverride { get; set; }

    public static async Task<JsonDocument> RunAsync(string command, string? argument, CancellationToken cancellationToken)
    {
        var executable = ExecutableOverride ?? (OperatingSystem.IsMacOS() && File.Exists("/Applications/Tailscale.app/Contents/MacOS/Tailscale")
            ? "/Applications/Tailscale.app/Contents/MacOS/Tailscale" : "tailscale");
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(command);
        start.ArgumentList.Add("--json");
        if (argument is not null) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Tailscale could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var json = await output;
            var errorText = await error;
            var trimmed = json.TrimStart();
            if (process.ExitCode != 0 || !trimmed.StartsWith('{')) throw new IOException(Problem(json, errorText));
            return JsonDocument.Parse(trimmed);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>The CLI's own text when it is one short plain line; otherwise a generic message. Never a parser error.</summary>
    internal static string Problem(string output, string errorOutput)
    {
        foreach (var text in new[] { output, errorOutput })
        {
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (line is null || line.Length > 100 || line[0] is '{' or '[' or '<') continue;
            if (!line.EndsWith('.')) line += ".";
            return line.Contains("stopped", StringComparison.OrdinalIgnoreCase) ? line + " Open the Tailscale app and sign in." : line;
        }
        return "Tailscale is unavailable. Check that it is installed and connected.";
    }

    internal static IReadOnlyList<TailscalePeer> Peers(JsonElement status)
    {
        if (!status.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object) return [];
        return peers.EnumerateObject().Select(peer => peer.Value)
            .Where(peer => peer.TryGetProperty("Online", out var online) && online.ValueKind == JsonValueKind.True)
            .Select(peer => new TailscalePeer(Name(peer),
                peer.GetProperty("TailscaleIPs").EnumerateArray().Select(ip => ip.GetString()!).FirstOrDefault(ip => IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork && IsTailnetAddress(address)) ?? ""))
            .Where(peer => peer.Name.Length > 0 && peer.Address.Length > 0).OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).Take(256).ToArray();
    }

    /// <summary>The peer's MagicDNS name, or its host name when the control server sent none.</summary>
    private static string Name(JsonElement peer)
    {
        var name = peer.TryGetProperty("DNSName", out var dns) ? dns.GetString()?.TrimEnd('.') : null;
        return string.IsNullOrEmpty(name) ? peer.TryGetProperty("HostName", out var host) ? host.GetString() ?? "" : "" : name;
    }

    public static async Task<IReadOnlyList<TailscalePeer>> PeersAsync(CancellationToken cancellationToken)
    {
        using var status = await RunAsync("status", null, cancellationToken);
        return Peers(status.RootElement);
    }
}