using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// The few questions a sign-in asks a server itself, before tea is handed anything: is it a Gitea or Forgejo server, which version, does it take
/// browser sign-in, and whose token this is. Only a click on a sign-in button leads here. It asks only the address the user typed, never follows
/// a redirect (so a token goes nowhere else), keeps no cookies and reads at most 256 KB.
/// </summary>
internal sealed class GiteaServer
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 256 * 1024
    };

    internal sealed record Facts(string Version)
    {
        public bool Forgejo => Version.Contains("+gitea-", StringComparison.Ordinal);

        /// <summary>tea is a known browser sign-in app of Gitea from 1.22 on. A server that does not say, and Forgejo, gets the benefit of the doubt.</summary>
        public bool KnowsTea => Forgejo || !System.Version.TryParse(Version.Split('+', '-')[0], out var version) || version >= new Version(1, 22);
    }

    /// <summary>Reads the server's version without any sign-in; throws the reason when there is no Gitea or Forgejo server at the address.</summary>
    public static async Task<Facts> ProbeAsync(string root, CancellationToken ct)
    {
        var (status, body) = await GetAsync(root, "/api/v1/version", null, ct);
        // A server that shows nothing without a sign-in refuses in the same JSON form.
        if (Json(body, status == HttpStatusCode.OK ? "version" : "message") is { } text)
        {
            if (status == HttpStatusCode.OK) return new(text);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new("");
        }
        throw new ForgeSignInException((int)status >= 500 ? "The server at " + Host(root) + " has a problem (status " + (int)status + "). Try again later."
            : "There is no Gitea or Forgejo server at " + root + ".");
    }

    /// <summary>Whether the server offers browser sign-in to apps at all.</summary>
    public static async Task<bool> TakesBrowserSignInAsync(string root, CancellationToken ct) =>
        (await GetAsync(root, "/.well-known/openid-configuration", null, ct)).Status != HttpStatusCode.NotFound;

    /// <summary>The account a token belongs to; throws the reason when the server does not take the token.</summary>
    public static async Task<string> UserAsync(string root, string token, CancellationToken ct)
    {
        var (status, body) = await GetAsync(root, "/api/v1/user", token, ct);
        if (status == HttpStatusCode.OK && Json(body, "login") is { Length: > 0 } login) return login;
        var message = Json(body, "message") ?? "";
        if (message.Contains("two-factor", StringComparison.OrdinalIgnoreCase) || message.Contains("2fa", StringComparison.OrdinalIgnoreCase) || message.Contains("otp", StringComparison.OrdinalIgnoreCase))
            throw new ForgeSignInException("The server wants two-factor authentication for this account. Set it up on the server's website, then try again.");
        throw new ForgeSignInException(status switch
        {
            HttpStatusCode.Unauthorized => "The server did not accept the token. Check that you copied all of it and that it has not expired.",
            HttpStatusCode.Forbidden => "The server refused the token. It needs the user permission (read), and the account must be active.",
            _ => "The server did not say whose token this is."
        });
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(string root, string path, string? token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, root + path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "token " + token);
            using var response = await Client.SendAsync(request, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new ForgeSignInException(response.Headers.Location is { IsAbsoluteUri: true } moved && !moved.Host.Equals(request.RequestUri!.Host, StringComparison.OrdinalIgnoreCase)
                    ? "The server sends visitors on to " + moved.Host + ". Enter that address if you trust it."
                    : "The server sends visitors on to another address. Enter the address your browser shows.");
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ForgeSignInException(Host(root) + " did not answer in time."); }
        catch (HttpRequestException error)
        {
            throw new ForgeSignInException(error.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "There is no server named " + Host(root) + ". Check the address.",
                HttpRequestError.SecureConnectionError => "The secure connection to " + Host(root) + " failed. Its certificate may not be trusted on this computer.",
                _ => "tereditor could not reach " + Host(root) + ". Check the address and your network."
            });
        }
    }

    private static string Host(string root) => Uri.TryCreate(root, UriKind.Absolute, out var uri) ? uri.Authority : "the server";

    private static string? Json(string body, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
