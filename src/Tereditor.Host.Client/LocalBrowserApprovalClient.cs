using System.Net;
using System.Net.Http.Json;

using Tereditor.Host.Protocol;

namespace Tereditor.Host.Client;

/// <summary>Bootstraps browser access through consent in a local embedded app.</summary>
public static class LocalBrowserApprovalClient
{
    /// <summary>Accepts literal loopback HTTP(S) addresses without resolving arbitrary hostnames.</summary>
    public static bool IsLoopback(Uri? address) => address is { Scheme: "http" or "https" } &&
        (address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>True for the origin the published client is served from, which may ask a local host for approval.</summary>
    public static bool IsPublishedOrigin(string origin) => LocalBrowserOrigins.IsPublished(origin);

    /// <summary>
    /// Requests a temporary credential using the browser's Origin header; HTTP rejection preserves its status code. With a pairing
    /// code from the host's terminal the host answers without a prompt; the code goes in the body, never the URL.
    /// </summary>
    public static async Task<string> RequestAsync(Uri address, CancellationToken cancellationToken = default, string? pairingCode = null)
    {
        if (!IsLoopback(address)) throw new ArgumentException("App approval requires a loopback host.", nameof(address));
        // The caller owns the deadline: the app's prompt may stay open for two minutes, longer than HttpClient's default timeout.
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var body = string.IsNullOrWhiteSpace(pairingCode) ? null : JsonContent.Create(new LocalBrowserPairingRequest(pairingCode.Trim()), LocalBrowserApprovalJson.Default.LocalBrowserPairingRequest);
        using var response = await client.PostAsync(new Uri(address, "/browser/connect"), body, cancellationToken);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync(LocalBrowserApprovalJson.Default.LocalBrowserApprovalReply, cancellationToken);
        if (string.IsNullOrEmpty(reply?.Token)) throw new IOException("The host did not return a browser credential.");
        return reply.Token;
    }
}