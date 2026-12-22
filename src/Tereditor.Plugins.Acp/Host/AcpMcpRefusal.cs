using System.Text.RegularExpressions;

using Tereditor.Plugins.Agent.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// Finds the MCP server an agent's failure blames for want of a sign-in. Agents say it in their own words: as an error of <c>session/new</c> or
/// <c>session/prompt</c>, or, like Google Antigravity, as the whole reply of a turn that seems to work. The words only raise the question: the
/// host then asks the server itself (<see cref="McpSignIns.RefusedAsync"/>), and only its own 401 counts.
/// </summary>
internal static partial class AcpMcpRefusal
{
    // An agent that gives up on a server says so in a line or two; a longer reply is an answer.
    private const int MaxReply = 1000;

    [GeneratedRegex(@"\bunauthori[sz]ed\b|\b401\b|\binvalid_token\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Refused();

    /// <summary>The server <paramref name="text"/> blames among those tereditor can sign in to; null for none.</summary>
    /// <param name="text">The agent's error or reply.</param>
    /// <param name="servers">The servers of this start that take a sign-in.</param>
    /// <param name="reply">Whether the text is a reply of the agent, which must also read as a failure of an MCP server, and be short.</param>
    public static AcpMcpServer? Find(string text, IReadOnlyList<AcpMcpServer> servers, bool reply)
    {
        if (servers.Count == 0 || !Refused().IsMatch(text)) return null;
        var speaksOfMcp = text.Contains("mcp", StringComparison.OrdinalIgnoreCase);
        if (reply && (text.Length > MaxReply || !speaksOfMcp)) return null;
        return servers.FirstOrDefault(server => Regex.IsMatch(text, @"(?<![\w-])" + Regex.Escape(server.Name) + @"(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || text.Contains(server.Url, StringComparison.OrdinalIgnoreCase))
            ?? (!reply && speaksOfMcp && servers.Count == 1 ? servers[0] : null);
    }

    /// <summary>What the chat says instead of the agent's words.</summary>
    public static string Line(AcpMcpServer server, bool renewed) => renewed
        ? $"The sign-in to the MCP server '{server.Name}' was too old. tereditor renewed it."
        : $"The MCP server '{server.Name}' needs you to sign in.";
}