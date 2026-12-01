namespace Tereditor.Plugins.Tailscale;

/// <summary>
/// A self-hosted control server, such as Headscale, for the nodes tereditor runs itself (Android and the browser).
/// None means Tailscale's own server. Only an https origin is accepted: the scheme, host and port, nothing else.
/// </summary>
public static class TailscaleControlServer
{
    /// <summary>Shown with every control server choice and note, as the user asked.</summary>
    public const string Label = "(experimental, untested)";

    /// <summary>The setting's file beside the node's state directory (Android) and its local storage key (browser).</summary>
    public const string FileName = "tailscale-control-server";

    /// <summary>The marker kept with a node's identity: which control server that identity belongs to.</summary>
    public const string MarkerName = "tereditor-control-server";

    private const int MaximumLength = 512;

    /// <summary>
    /// Reads what the user typed. Empty means Tailscale's own server (<paramref name="server"/> null, no problem).
    /// Otherwise the result is the normalized https origin, or <paramref name="problem"/> says what is wrong.
    /// </summary>
    public static bool TryParse(string? text, out Uri? server, out string? problem)
    {
        server = null;
        problem = null;
        var input = text?.Trim() ?? "";
        if (input.Length == 0) return true;
        if (input.Length > MaximumLength) { problem = "This address is too long."; return false; }
        if (input.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) { problem = "Enter an address like https://headscale.example.com."; return false; }
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        { problem = "Enter an address like https://headscale.example.com."; return false; }
        if (uri.Scheme != "https") { problem = "Use an https:// address. tereditor does not sign in over plain http."; return false; }
        if (uri.UserInfo.Length > 0) { problem = "Remove the user name and password from the address."; return false; }
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || input.Contains('?') || input.Contains('#'))
        { problem = "Enter only the server address, like https://headscale.example.com, with no path."; return false; }
        if (uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || uri.IdnHost.Length == 0 || uri.IdnHost.EndsWith('.'))
        { problem = "Enter an address like https://headscale.example.com."; return false; }
        server = new UriBuilder("https", uri.IdnHost.ToLowerInvariant(), uri.Port).Uri;
        return true;
    }

    /// <summary>The value as stored and shown: the origin without a trailing slash, or empty for Tailscale's own server.</summary>
    public static string Text(Uri? server) => server is null ? "" : server.GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// Whether a sign-in page belongs to the control server: https, no user info, and the same host and port. Hosts are
    /// compared in their ASCII (punycode) form, so a look-alike Unicode name never matches.
    /// </summary>
    public static bool Owns(Uri server, Uri page) =>
        page.Scheme == "https" && server.Scheme == "https" && page.UserInfo.Length == 0 &&
        string.Equals(page.IdnHost, server.IdnHost, StringComparison.OrdinalIgnoreCase) && page.Port == server.Port;

    /// <summary>Reads the saved choice; a missing, unreadable or invalid file means Tailscale's own server.</summary>
    public static Uri? Load(string path)
    {
        try { return File.Exists(path) && TryParse(File.ReadAllText(path), out var server, out _) ? server : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Saves the choice atomically; Tailscale's own server deletes the file.</summary>
    public static void Save(string path, Uri? server)
    {
        if (server is null) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, Text(server) + "\n");
        File.Move(temporary, path, true);
    }
}