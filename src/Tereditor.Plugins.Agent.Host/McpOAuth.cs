using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>A sign-in to an MCP server that did not work. The message is a plain sentence for the user and never holds a token, a code or an address with a query.</summary>
internal sealed class McpSignInException(string message, bool refused = false) : Exception(message)
{
    /// <summary>The authorization server refused the stored refresh token or client, so only a new sign-in helps (a network failure is not that).</summary>
    public bool Refused => refused;
}

/// <summary>The MCP server to sign in to: its address, "http" or "sse", and the user's own headers, which go to that address only.</summary>
internal sealed record McpSignInTarget(string Url, string Transport, IReadOnlyDictionary<string, string> Headers);

/// <summary>What a sign-in holds in memory until the browser comes back: the registered client, the expected issuer, the state and the PKCE verifier.</summary>
internal sealed record McpAuthorization(string AuthorizeUrl, string State, string Verifier, string RedirectUri, bool IssuerInAnswer, McpTokens Client);

/// <summary>What the server's answer to an unauthenticated (or refused) request says: its status, and for a 401 the challenge's metadata address and scope.</summary>
internal sealed record McpProbe(int Status, string? ResourceMetadata, string? Scope)
{
    public bool Unauthorized => Status == 401;
}

/// <summary>
/// The client side of the MCP authorization specification (revision 2026-07-28): protected resource metadata (RFC 9728), authorization server
/// metadata (RFC 8414, OpenID Connect discovery), dynamic client registration (RFC 7591), the authorization code flow with PKCE S256, the
/// issuer check (RFC 9207), resource indicators (RFC 8707) and refresh. It opens no browser and stores nothing. Every address a document names
/// passes <see cref="Endpoint"/>; no redirect is followed; every answer is bounded in size and time.
/// </summary>
internal static partial class McpOAuth
{
    private const int MaxBody = 256 * 1024, MaxToken = 16 * 1024, MaxScope = 2000;

    /// <summary>How long one request, its body included, may take.</summary>
    internal static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(15);

    private static readonly HttpClient Web = Client(proxy: true), Local = Client(proxy: false);

    private static HttpClient Client(bool proxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = proxy,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 64
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Whether an address names this computer: a loopback IP address, or exactly <c>localhost</c>.</summary>
    public static bool IsLoopback(Uri uri) => string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    /// <summary>
    /// An address tereditor may contact or open in the sign-in: absolute, https, with no user info and no fragment. Plain http passes only on
    /// this computer, and only when the MCP server is on this computer too (<paramref name="local"/>), so a server on the web can never point
    /// tereditor at a local service.
    /// </summary>
    public static Uri Endpoint(string? text, bool local, string what)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0) throw new McpSignInException($"The server gave no usable address for {what}.");
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && local && IsLoopback(uri)))
            throw new McpSignInException($"The address for {what} does not use https, so tereditor does not use it.");
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) throw new McpSignInException($"The server gave no usable address for {what}.");
        return uri;
    }

    private static Uri Server(string url) => Endpoint(url, local: true, "the MCP server");

    private static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// Asks the MCP server once, with <paramref name="token"/> when there is one, whether it lets tereditor in. Only the status and the
    /// challenge are read. The token goes in the header and to the server's own address only.
    /// </summary>
    public static async Task<McpProbe> ProbeAsync(McpSignInTarget target, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(target.Transport == "sse" ? HttpMethod.Get : HttpMethod.Post, Server(target.Url));
        if (target.Transport == "sse") request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        else
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            request.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"tereditor","version":"0.1"}}}""", Encoding.UTF8, "application/json");
        }
        foreach (var (name, value) in target.Headers) request.Headers.TryAddWithoutValidation(name, value);
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return await SendAsync(request, (response, _) =>
        {
            var challenge = response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var values) ? string.Join(", ", values) : "";
            var parameters = Parameters().Matches(challenge).Where(match => match.Groups["name"].Value is "resource_metadata" or "scope")
                .GroupBy(match => match.Groups["name"].Value).ToDictionary(group => group.Key, group => Unquote(group.First()));
            return Task.FromResult(new McpProbe((int)response.StatusCode, parameters.GetValueOrDefault("resource_metadata"), parameters.GetValueOrDefault("scope")));
        }, cancellationToken);
    }

    // Matched one after the other, so text inside a quoted value is never read as a parameter of its own.
    [GeneratedRegex("""(?<name>[A-Za-z0-9_]+)\s*=\s*(?:"(?<quoted>(?:[^"\\]|\\.)*)"|(?<plain>[^\s,"]+))""", RegexOptions.CultureInvariant)]
    private static partial Regex Parameters();

    private static string Unquote(Match match) => match.Groups["quoted"].Success ? Regex.Replace(match.Groups["quoted"].Value, @"\\(.)", "$1") : match.Groups["plain"].Value;

    /// <summary>
    /// Everything before the browser: what the server's 401 names, its authorization server, and a client registered with exactly
    /// <paramref name="redirectUri"/>. The answer holds the address to open.
    /// </summary>
    public static async Task<McpAuthorization> PrepareAsync(McpSignInTarget target, McpProbe challenge, string redirectUri, CancellationToken cancellationToken)
    {
        var server = Server(target.Url);
        var local = IsLoopback(server);
        var resource = await ResourceAsync(server, challenge.ResourceMetadata, cancellationToken);
        var identifier = ResourceOf(resource, server);
        // The first server listed is the one used; its tokens and its client are kept together with its issuer.
        var issuer = (resource["authorization_servers"] as JsonArray)?.Select(Text).FirstOrDefault(entry => entry is { Length: > 0 })
            ?? throw new McpSignInException("The server does not say where to sign in.");
        var metadata = await IssuerAsync(issuer, local, cancellationToken);
        if (!Lists(metadata["code_challenge_methods_supported"], "S256")) throw new McpSignInException("The sign-in service does not offer a safe sign-in (PKCE with S256), so tereditor does not use it.");
        if (metadata["response_types_supported"] is JsonArray types && !Lists(types, "code")) throw new McpSignInException("The sign-in service does not offer the kind of sign-in tereditor uses.");
        var authorize = Endpoint(Text(metadata["authorization_endpoint"]), local, "the sign-in page");
        var token = Endpoint(Text(metadata["token_endpoint"]), local, "the token service");
        if (Text(metadata["registration_endpoint"]) is not { Length: > 0 } registration)
            throw new McpSignInException("The sign-in service does not let apps register themselves, so tereditor cannot sign in here. If the server gives you a token, choose Edit… and add it as an Authorization header.");
        var client = await RegisterAsync(Endpoint(registration, local, "app registration"), metadata, redirectUri, cancellationToken) with
        {
            Url = McpTokenStore.Normalize(target.Url),
            Resource = identifier,
            Issuer = issuer,
            TokenEndpoint = token.AbsoluteUri
        };

        var scope = challenge.Scope ?? string.Join(' ', (resource["scopes_supported"] as JsonArray)?.Select(Text).Where(entry => entry is { Length: > 0 }) ?? []);
        if (scope.Length > MaxScope) throw new McpSignInException("The server asks for too many permissions.");
        // A refresh token, where the service gives one only on request. Without other scopes the service's own default stays.
        var offline = scope.Length > 0 && Lists(metadata["scopes_supported"], "offline_access");
        if (offline && !scope.Split(' ').Contains("offline_access")) scope += " offline_access";
        var state = Random();
        var verifier = Random();
        var query = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", client.ClientId),
            new("redirect_uri", redirectUri),
            new("state", state),
            new("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            new("code_challenge_method", "S256"),
            new("resource", identifier)
        };
        if (scope.Length > 0) query.Add(new("scope", scope));
        if (offline) query.Add(new("prompt", "consent"));
        var url = authorize.AbsoluteUri + (authorize.Query.Length > 0 ? "&" : "?") + string.Join('&', query.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
        return new(url, state, verifier, redirectUri, metadata["authorization_response_iss_parameter_supported"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on, client);
    }

    /// <summary>
    /// The code in the browser's answer, or why it is refused: first the state, then the issuer (RFC 9207), and only then what the answer says.
    /// Nothing of a refused answer is repeated.
    /// </summary>
    public static string Code(McpAuthorization authorization, IReadOnlyDictionary<string, string>? answer)
    {
        if (answer?.GetValueOrDefault("state") is not { } state || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(authorization.State)))
            throw new McpSignInException("The browser's answer does not belong to this sign-in, so tereditor refused it. Try again.");
        var issuer = answer.GetValueOrDefault("iss");
        if (issuer is null ? authorization.IssuerInAnswer : issuer != authorization.Client.Issuer)
            throw new McpSignInException("The browser's answer came from another sign-in service, so tereditor refused it.");
        if (answer.GetValueOrDefault("error") is { } error)
            throw new McpSignInException(error == "access_denied" ? "The sign-in was not allowed." : "The sign-in page reported a problem" + Named(error) + ".");
        return answer.GetValueOrDefault("code") is { Length: > 0 } code ? code : throw new McpSignInException("The sign-in page gave no code.");
    }

    /// <summary>Trades the code for tokens at the service the client was registered with.</summary>
    public static Task<McpTokens> ExchangeAsync(McpAuthorization authorization, string code, DateTimeOffset now, CancellationToken cancellationToken) => TokenAsync(authorization.Client, now,
        [new("grant_type", "authorization_code"), new("code", code), new("redirect_uri", authorization.RedirectUri), new("code_verifier", authorization.Verifier)], cancellationToken);

    /// <summary>New tokens for a stored sign-in. A service that sends no new refresh token leaves the old one in use.</summary>
    public static Task<McpTokens> RefreshAsync(McpTokens tokens, DateTimeOffset now, CancellationToken cancellationToken) => TokenAsync(tokens, now,
        [new("grant_type", "refresh_token"), new("refresh_token", tokens.RefreshToken!)], cancellationToken);

    private static async Task<McpTokens> TokenAsync(McpTokens client, DateTimeOffset now, List<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(client.TokenEndpoint, IsLoopback(Server(client.Url)), "the token service"));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        form.Add(new("resource", client.Resource));
        if (client is { AuthMethod: "client_secret_basic", ClientSecret: { } secret })
            request.Headers.TryAddWithoutValidation("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(client.ClientId) + ":" + Uri.EscapeDataString(secret))));
        else
        {
            form.Add(new("client_id", client.ClientId));
            if (client is { AuthMethod: "client_secret_post", ClientSecret: { } posted }) form.Add(new("client_secret", posted));
        }
        request.Content = new FormUrlEncodedContent(form);
        var (status, answer) = await JsonAsync(request, cancellationToken);
        if (status != 200)
            throw new McpSignInException($"The sign-in service refused to give a token (status {status}{Named(Text(answer?["error"]))}).", refused: status is 400 or 401);
        if (Text(answer?["access_token"]) is not { Length: > 0 and <= MaxToken } access || access.Any(c => c is < '!' or > '~')
            || Text(answer!["token_type"]) is { } type && !type.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new McpSignInException("The sign-in service gave no usable token.");
        double? seconds = answer["expires_in"] is JsonValue life ? life.TryGetValue<double>(out var number) ? number
            : life.TryGetValue<string>(out var words) && double.TryParse(words, NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : null : null;
        return client with
        {
            AccessToken = access,
            RefreshToken = Text(answer["refresh_token"]) is { Length: > 0 and <= MaxToken } refresh ? refresh : client.RefreshToken,
            IssuedAt = now,
            ExpiresAt = seconds is >= 0 and < 1e9 ? now.AddSeconds(seconds.Value) : null
        };
    }

    // The metadata the 401 names, from the server's own origin; without one, the well-known place for the server's path and then for its root.
    private static async Task<JsonObject> ResourceAsync(Uri server, string? named, CancellationToken cancellationToken)
    {
        const string wellKnown = "/.well-known/oauth-protected-resource";
        List<Uri> places = [];
        if (named is { Length: > 0 })
        {
            var place = Endpoint(named, IsLoopback(server), "its sign-in details");
            if (Origin(place) != Origin(server)) throw new McpSignInException("The server's sign-in details are on another site, so tereditor does not use them.");
            places.Add(place);
        }
        else
        {
            if (server.AbsolutePath != "/") places.Add(new Uri(Origin(server) + wellKnown + server.AbsolutePath));
            places.Add(new Uri(Origin(server) + wellKnown));
        }
        return await FirstAsync(places, cancellationToken) ?? throw new McpSignInException("The server asks for a sign-in but does not say where to sign in.");
    }

    // The resource the token is asked for must be this server: the same origin, and the server's path or a parent of it.
    private static string ResourceOf(JsonObject document, Uri server)
    {
        if (Text(document["resource"]) is not { Length: > 0 } named) return (server.AbsolutePath == "/" ? Origin(server) : server.GetLeftPart(UriPartial.Path));
        var parent = Uri.TryCreate(named, UriKind.Absolute, out var resource) ? resource.AbsolutePath.TrimEnd('/') + "/" : "";
        if (resource is null || resource.Fragment.Length > 0 || Origin(resource) != Origin(server) || resource.Query.Length > 0 && resource.Query != server.Query
            || !(server.AbsolutePath.TrimEnd('/') + "/").StartsWith(parent, StringComparison.Ordinal))
            throw new McpSignInException("The server's sign-in details are for another server, so tereditor does not use them.");
        return named;
    }

    private static async Task<JsonObject> IssuerAsync(string issuer, bool local, CancellationToken cancellationToken)
    {
        var uri = Endpoint(issuer, local, "the sign-in service");
        if (uri.Query.Length > 0) throw new McpSignInException("The server gave no usable address for the sign-in service.");
        var (origin, path) = (Origin(uri), uri.AbsolutePath.TrimEnd('/'));
        List<Uri> places = [new(origin + "/.well-known/oauth-authorization-server" + path), new(origin + "/.well-known/openid-configuration" + path)];
        if (path.Length > 0) places.Add(new(origin + path + "/.well-known/openid-configuration"));
        var metadata = await FirstAsync(places, cancellationToken) ?? throw new McpSignInException("The sign-in service does not describe itself, so tereditor cannot use it.");
        // Compared as text, with nothing normalized: a document that speaks for another issuer is never used.
        return Text(metadata["issuer"]) == issuer ? metadata : throw new McpSignInException("The sign-in service describes itself under another name, so tereditor does not use it.");
    }

    private static async Task<McpTokens> RegisterAsync(Uri endpoint, JsonObject metadata, string redirectUri, CancellationToken cancellationToken)
    {
        var offered = metadata["token_endpoint_auth_methods_supported"] as JsonArray;
        var method = offered is null || Lists(offered, "none") ? "none"
            : new[] { "client_secret_post", "client_secret_basic" }.FirstOrDefault(name => Lists(offered, name)) ?? throw new McpSignInException("The sign-in service does not offer the kind of sign-in tereditor uses.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Content = new StringContent(new JsonObject
        {
            ["client_name"] = "tereditor",
            ["application_type"] = "native",
            ["redirect_uris"] = new JsonArray(JsonValue.Create(redirectUri)),
            ["grant_types"] = new JsonArray(JsonValue.Create("authorization_code"), JsonValue.Create("refresh_token")),
            ["response_types"] = new JsonArray(JsonValue.Create("code")),
            ["token_endpoint_auth_method"] = method
        }.ToJsonString(), Encoding.UTF8, "application/json");
        var (status, answer) = await JsonAsync(request, cancellationToken);
        if (status is not (200 or 201) || Text(answer?["client_id"]) is not { Length: > 0 } id)
            throw new McpSignInException($"The sign-in service did not accept tereditor as an app (status {status}{Named(Text(answer?["error"]))}).");
        var secret = Text(answer!["client_secret"]);
        var given = Text(answer["token_endpoint_auth_method"]) ?? method;
        return new McpTokens { ClientId = id, ClientSecret = secret, AuthMethod = secret is null ? "none" : given };
    }

    /// <summary>The first of these documents that is there; an answer that is not a JSON object counts as not there.</summary>
    private static async Task<JsonObject?> FirstAsync(IEnumerable<Uri> places, CancellationToken cancellationToken)
    {
        foreach (var place in places)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, place);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (await JsonAsync(request, cancellationToken) is (200, { } document)) return document;
        }
        return null;
    }

    private static Task<(int Status, JsonObject? Answer)> JsonAsync(HttpRequestMessage request, CancellationToken cancellationToken) => SendAsync(request, async (response, token) =>
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBody) throw new McpSignInException(request.RequestUri!.Host + " sent an answer that is too large.");
        }
        try { return ((int)response.StatusCode, JsonNode.Parse(buffer.ToArray(), documentOptions: new() { MaxDepth = 32, AllowDuplicateProperties = false }) as JsonObject); }
        catch (JsonException) { return ((int)response.StatusCode, null); }
    }, cancellationToken);

    // One request: no redirect followed, one time limit over headers and body, and every network failure as a sentence that names the host only.
    private static async Task<T> SendAsync<T>(HttpRequestMessage request, Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", "tereditor/0.1");
        var host = request.RequestUri!.Host;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RequestLimit);
        try
        {
            using var response = await (IsLoopback(request.RequestUri) ? Local : Web).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            return await read(response, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new McpSignInException(host + " did not answer in time."); }
        catch (Exception error) when (error is HttpRequestException or IOException) { throw new McpSignInException("tereditor could not reach " + host + "."); }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Lists(JsonNode? list, string name) => list is JsonArray entries && entries.Any(entry => Text(entry) == name);

    // An OAuth error code is a short word; anything else a service sends is not repeated.
    private static string Named(string? error) => error is { Length: > 0 and <= 40 } && error.All(c => char.IsAsciiLetterLower(c) || c == '_') ? ": " + error : "";

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}