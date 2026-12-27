namespace Tereditor.Plugins.Tailscale;

/// <summary>
/// A self-hosted control server, such as Headscale, for the nodes tereditor runs itself (Android and the browser).
/// None means Tailscale's own server. Only an https origin is accepted: the scheme, host and port, nothing else.
/// No auth key is offered or stored: sign-in always goes through the browser.
/// </summary>
public static class TailscaleControlServer
{
    /// <summary>Shown with every control server choice and note, as the user asked.</summary>
    public const string Label = "(experimental, untested)";

    /// <summary>The setting's file beside the node's state directory (Android) and its local storage key (browser).</summary>
    public const string FileName = "tailscale-control-server";

    /// <summary>The marker kept with a node's identity: which control server that identity belongs to.
    /// An identity is never reused with another server: it is deleted before the node starts when the two differ.</summary>
    public const string MarkerName = "tereditor-control-server";

    /// <summary>The documentation section that tells a Headscale owner how to let the browser page connect.</summary>
    public const string BrowserDocsUrl = "https://github.com/CommanderTvis/tereditor/blob/main/docs/tailscale.md#let-the-browser-page-reach-your-headscale-server";

    private const int MaximumLength = 512;

    /// <summary>
    /// Whether the browser screen should test that the page can reach the control server. Only a Headscale server is
    /// tested, and only while the node is offline with no sign-in page and no pending approval: Tailscale's own server
    /// and a node that already has an address or a sign-in page keep today's behavior.
    /// The node itself gives no signal: when <c>/key</c> sends no <c>Access-Control-Allow-Origin</c> (Headscale 0.29.5 sends none and has no
    /// setting for it) it stays in <c>NeedsLogin</c> with no sign-in page and no error.
    /// </summary>
    public static bool ShouldCheckReach(Uri? server, bool online, string? authUrl, string state) =>
        server is not null && !online && string.IsNullOrEmpty(authUrl) && state != "NeedsMachineAuth";

    /// <summary>
    /// What the browser screen says when the page could not reach or read the control server. A browser reports a blocked
    /// origin and an unreachable server the same way, so the text is true for both.
    /// </summary>
    public static string BlockedText(Uri server, string pageOrigin)
    {
        var text = $"This page could not reach your Headscale server {Label}. The server may need to allow this page to connect: allow the origin {pageOrigin}.";
        if (server.Port != 443) text += " The browser always connects on port 443, whatever port the address names, so the server must also answer on port 443.";
        return text;
    }

    /// <summary>
    /// Reads what the user typed. Empty means Tailscale's own server (<paramref name="server"/> null, no problem).
    /// Otherwise the result is the normalized https origin, or <paramref name="problem"/> says what is wrong.
    /// Plain http is refused because sign-in must not travel in clear, and the https browser page could not reach such a server.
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