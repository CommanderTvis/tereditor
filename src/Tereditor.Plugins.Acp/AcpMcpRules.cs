namespace Tereditor.Plugins.Acp;

/// <summary>What makes a user's ACP MCP server valid, checked the same way by the edit form and by the host that stores it.</summary>
public static class AcpMcpRules
{
    /// <summary>The name of tereditor's own server in every session; a user's server cannot take it.</summary>
    public const string ReservedName = "tereditor";

    public static readonly IReadOnlyList<string> Transports = ["stdio", "http", "sse"];

    /// <summary>
    /// Why <paramref name="server"/> cannot be saved, or null. <paramref name="previous"/> is the name it had before an edit (blank when added);
    /// names are unique among <paramref name="all"/>, ignoring case, so one agent never gets two servers of the same name.
    /// </summary>
    public static string? Problem(AcpMcpServer server, string previous, IReadOnlyList<AcpMcpServer> all)
    {
        var name = server.Name.Trim();
        if (name.Length == 0) return "A name is needed.";
        if (name.Any(char.IsWhiteSpace)) return "A server name cannot contain spaces.";
        if (string.Equals(name, ReservedName, StringComparison.OrdinalIgnoreCase)) return "The name tereditor is taken by tereditor's own server.";
        if (all.Any(other => string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase) && !string.Equals(other.Name, previous, StringComparison.OrdinalIgnoreCase)))
            return "Another MCP server has this name. It may be one for another agent. Choose another name.";
        if (!Transports.Contains(server.Transport)) return "Choose how the server runs.";
        if (server.Transport == "stdio" && server.Command.Trim().Length == 0) return "A command is needed.";
        if (server.Transport != "stdio" && !(Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"))
            return "A full URL is needed, such as https://example.com/mcp.";
        return null;
    }

    /// <summary>
    /// Whether tereditor can sign in to this server: a remote one the user gave no Authorization header of its own. The user's header always wins,
    /// so no token is added beside it.
    /// </summary>
    public static bool TakesSignIn(AcpMcpServer server) =>
        server.Transport is "http" or "sse" && !server.Headers.Keys.Any(name => name.Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an agent that took <paramref name="transports"/> at its last start takes this server's form; true before its first start, when nobody knows.</summary>
    public static bool Takes(IReadOnlyList<string> transports, string transport) => transport == "stdio" || transports.Count == 0 || transports.Contains(transport);
}