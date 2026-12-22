using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Tereditor.Checks;

/// <summary>
/// An MCP server behind OAuth and its authorization server, in this process on 127.0.0.1: the 401 with WWW-Authenticate, protected resource
/// metadata, authorization server metadata, dynamic client registration, the authorize page (it redirects at once, as a user who allows it would)
/// and the token endpoint with PKCE and rotating refresh tokens. It checks what it is sent as strictly as the specifications say, and counts it.
/// </summary>
internal sealed class FakeOAuthServer : IDisposable
{
    internal sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, string Body);
    internal sealed record Reply(int Status, string Body = "", string? Location = null, string? Challenge = null, string Type = "application/json");

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, (string Client, string Redirect, string Challenge, string Resource)> codes = [];
    private readonly Dictionary<string, string> clients = [];
    private readonly HashSet<string> access = [], refresh = [];
    private readonly List<Request> requests = [];

    public FakeOAuthServer()
    {
        listener.Start();
        Origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public string Origin { get; }
    public string Issuer => Origin + "/tenant";
    public string Mcp => Origin + "/mcp";
    public int ExpiresIn { get; init; } = 3600;
    /// <summary>The server lets everyone in.</summary>
    public bool Open { get; init; }
    /// <summary>The refresh token is refused from now on.</summary>
    public bool RefuseRefresh { get; set; }
    /// <summary>Changes a document before it is sent: "resource" or "issuer".</summary>
    public Action<string, JsonObject>? Edit { get; init; }
    /// <summary>Answers a path in place of the server; null leaves it to the server.</summary>
    public Func<Request, Reply?>? Override { get; init; }
    /// <summary>The 401 names its metadata; without it a client must look in the well-known places.</summary>
    public bool NamesMetadata { get; init; } = true;
    /// <summary>Every secret the server gave out or got: tokens, codes and PKCE verifiers.</summary>
    public HashSet<string> Secrets { get; } = [];

    public IReadOnlyList<Request> Requests { get { lock (gate) return [.. requests]; } }
    public int Count(string path) => Requests.Count(request => request.Path == path);

    /// <summary>Forgets the access tokens given so far, as a server does when they are over.</summary>
    public void DropAccess() { lock (gate) access.Clear(); }

    public string Fresh() { lock (gate) return access.Single(); }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await listener.AcceptTcpClientAsync(stop.Token)); }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var bytes = new List<byte>();
            var buffer = new byte[4096];
            int head;
            while ((head = Encoding.Latin1.GetString([.. bytes]).IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
            {
                var read = await stream.ReadAsync(buffer, stop.Token);
                if (read == 0) return;
                bytes.AddRange(buffer.AsSpan(0, read));
            }
            var lines = Encoding.Latin1.GetString([.. bytes[..head]]).Split("\r\n");
            var headers = lines.Skip(1).Select(line => line.Split(':', 2)).ToDictionary(pair => pair[0].Trim(), pair => pair[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var length = headers.TryGetValue("Content-Length", out var stated) ? int.Parse(stated) : 0;
            while (bytes.Count < head + 4 + length)
            {
                var read = await stream.ReadAsync(buffer, stop.Token);
                if (read == 0) return;
                bytes.AddRange(buffer.AsSpan(0, read));
            }
            var words = lines[0].Split(' ');
            var url = new Uri(Origin + words[1]);
            var request = new Request(words[0], url.AbsolutePath, Form(url.Query.TrimStart('?')), headers, Encoding.UTF8.GetString([.. bytes[(head + 4)..]]));
            lock (gate) requests.Add(request);
            var reply = Override?.Invoke(request) ?? Answer(request);
            var body = Encoding.UTF8.GetBytes(reply.Body);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.Type}\r\nContent-Length: {body.Length}\r\n"
                + (reply.Location is null ? "" : $"Location: {reply.Location}\r\n") + (reply.Challenge is null ? "" : $"WWW-Authenticate: {reply.Challenge}\r\n") + "Connection: close\r\n\r\n"), stop.Token);
            await stream.WriteAsync(body, stop.Token);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    internal static Dictionary<string, string> Form(string text) => text.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair.ElementAtOrDefault(1) ?? ""));

    private static Reply Error(string code) => new(400, new JsonObject { ["error"] = code }.ToJsonString());

    private string Secret(string kind)
    {
        var value = kind + "-SENTINEL-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        Secrets.Add(value);
        return value;
    }

    private Reply Document(string kind, JsonObject document)
    {
        Edit?.Invoke(kind, document);
        return new(200, document.ToJsonString());
    }

    private Reply Answer(Request request)
    {
        lock (gate)
            switch (request.Path)
            {
                case "/mcp" or "/other":
                    if (Open || request.Headers.GetValueOrDefault("Authorization") is { } sent && sent.StartsWith("Bearer ", StringComparison.Ordinal) && access.Contains(sent[7..]))
                        return new(200, """{"jsonrpc":"2.0","id":1,"result":{}}""");
                    return new(401, Challenge: NamesMetadata ? $"Bearer realm=\"x, scope=wrong\", resource_metadata=\"{Origin}/meta{request.Path}\", scope=\"files:read\"" : "Bearer");
                case "/meta/mcp" or "/.well-known/oauth-protected-resource/mcp":
                    return Document("resource", new JsonObject { ["resource"] = Mcp, ["authorization_servers"] = new JsonArray(Issuer), ["scopes_supported"] = new JsonArray("files:read", "files:write") });
                case "/.well-known/oauth-authorization-server/tenant":
                    return Document("issuer", new JsonObject
                    {
                        ["issuer"] = Issuer,
                        ["authorization_endpoint"] = Origin + "/authorize",
                        ["token_endpoint"] = Origin + "/token",
                        ["registration_endpoint"] = Origin + "/register",
                        ["response_types_supported"] = new JsonArray("code"),
                        ["code_challenge_methods_supported"] = new JsonArray("S256"),
                        ["scopes_supported"] = new JsonArray("files:read", "offline_access"),
                        ["authorization_response_iss_parameter_supported"] = true
                    });
                case "/register" when request.Method == "POST":
                    {
                        var asked = JsonNode.Parse(request.Body)!;
                        if (asked["application_type"]?.GetValue<string>() != "native" || asked["token_endpoint_auth_method"]?.GetValue<string>() != "none") return Error("invalid_client_metadata");
                        var id = "client-" + (clients.Count + 1);
                        clients[id] = asked["redirect_uris"]!.AsArray().Single()!.GetValue<string>();
                        return new(201, new JsonObject { ["client_id"] = id }.ToJsonString());
                    }
                case "/authorize" when request.Method == "GET":
                    {
                        var query = request.Query;
                        if (query.GetValueOrDefault("client_id") is not { } client || clients.GetValueOrDefault(client) != query.GetValueOrDefault("redirect_uri") || query.GetValueOrDefault("response_type") != "code"
                            || query.GetValueOrDefault("code_challenge_method") != "S256" || query.GetValueOrDefault("resource") != Mcp || query.GetValueOrDefault("scope") != "files:read offline_access") return Error("invalid_request");
                        var code = Secret("code");
                        codes[code] = (client, query["redirect_uri"], query["code_challenge"], query["resource"]);
                        return new(302, Location: $"{query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(query["state"])}&iss={Uri.EscapeDataString(Issuer)}");
                    }
                case "/token" when request.Method == "POST":
                    {
                        var form = Form(request.Body);
                        if (form.GetValueOrDefault("resource") != Mcp) return Error("invalid_target");
                        if (form["grant_type"] == "authorization_code")
                        {
                            Secrets.Add(form["code_verifier"]);
                            if (!codes.Remove(form["code"], out var issued) || issued.Client != form["client_id"] || issued.Redirect != form["redirect_uri"]
                                || issued.Challenge != Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_')) return Error("invalid_grant");
                        }
                        // A refresh token works once; the second use ends the sign-in, as OAuth 2.1 asks.
                        else if (RefuseRefresh || !refresh.Remove(form["refresh_token"])) return Error("invalid_grant");
                        var (token, next) = (Secret("access"), Secret("refresh"));
                        access.Add(token);
                        refresh.Add(next);
                        return new(200, new JsonObject { ["access_token"] = token, ["token_type"] = "bearer", ["expires_in"] = ExpiresIn, ["refresh_token"] = next }.ToJsonString());
                    }
                default: return new(404);
            }
    }
}