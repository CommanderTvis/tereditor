using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>One sign-in to an MCP server: the tokens, and the client, the service and the address they belong to. All of it is secret.</summary>
internal sealed record McpTokens
{
    /// <summary>The MCP server's address (<see cref="McpTokenStore.Normalize"/>). The token goes to this address and to no other.</summary>
    public string Url { get; init; } = "";
    public string Resource { get; init; } = "";
    public string Issuer { get; init; } = "";
    public string TokenEndpoint { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string? ClientSecret { get; init; }
    public string AuthMethod { get; init; } = "none";
    public string AccessToken { get; init; } = "";
    public string? RefreshToken { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Never the values: a record's own text would list them.</summary>
    public override string ToString() => nameof(McpTokens);
}

/// <summary>
/// Where the tokens of MCP servers live: <c>&lt;state&gt;/providers/mcp/&lt;hash of the address&gt;</c>, beside the model provider keys and kept the
/// same way: a directory only the owner can enter, one file per server that only the owner can read, replaced whole. They are never in the
/// plugin's state, where the server itself is kept. The address is the key, so a server whose address changes never gets the old token.
/// </summary>
internal sealed class McpTokenStore(string root)
{
    /// <summary>The state directory: <c>TEREDITOR_STATE_DIR</c>, else <c>~/.tereditor</c>.</summary>
    public static string DefaultRoot() => Environment.GetEnvironmentVariable("TEREDITOR_STATE_DIR") is { Length: > 0 } configured ? configured
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor");

    public string TokensDirectory => Path.Combine(root, "providers", "mcp");

    /// <summary>One spelling per address: scheme and host in lower case, no default port.</summary>
    public static string Normalize(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : url;

    private string FileOf(string url) => Path.Combine(TokensDirectory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(url)))));

    public bool Has(string url) => File.Exists(FileOf(url));

    /// <summary>The sign-in for exactly this address; null when there is none or the file cannot be read as one.</summary>
    public McpTokens? Read(string url)
    {
        try
        {
            var tokens = JsonSerializer.Deserialize(File.ReadAllText(FileOf(url)), McpTokenJson.Default.McpTokens);
            return tokens is { AccessToken.Length: > 0 } && tokens.Url == Normalize(url) ? tokens : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(McpTokens tokens)
    {
        var file = FileOf(tokens.Url);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(TokensDirectory);
        else
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(TokensDirectory, owner);
            File.SetUnixFileMode(TokensDirectory, owner);
        }
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Created readable by its owner only, so the secret is never in a file anyone else can open.
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) JsonSerializer.Serialize(stream, tokens, McpTokenJson.Default.McpTokens);
            File.Move(temporary, file, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Remove(string url)
    {
        if (Has(url)) File.Delete(FileOf(url));
    }
}

[JsonSerializable(typeof(McpTokens))]
internal sealed partial class McpTokenJson : JsonSerializerContext;