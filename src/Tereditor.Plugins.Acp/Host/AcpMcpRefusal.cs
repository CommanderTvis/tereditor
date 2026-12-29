using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Agent.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// Finds the MCP server an agent's failure blames: one it did not accept (<see cref="NotAccepted"/>), or one that wants a sign-in. Agents say it in their own words: as an error of <c>session/new</c> or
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
    public static AcpMcpServer? Find(string text, IReadOnlyList<AcpMcpServer> servers, bool reply, IReadOnlyDictionary<string, string>? names = null)
    {
        if (servers.Count == 0 || !Refused().IsMatch(text)) return null;
        var speaksOfMcp = text.Contains("mcp", StringComparison.OrdinalIgnoreCase);
        if (reply && (text.Length > MaxReply || !speaksOfMcp)) return null;
        return servers.FirstOrDefault(server => Names(text, server, names) || text.Contains(server.Url, StringComparison.OrdinalIgnoreCase))
            ?? (!reply && speaksOfMcp && servers.Count == 1 ? servers[0] : null);
    }

    /// <param name="names">The name the agent got each server under, when it is not the user's (<see cref="AcpSessionSetup.McpNames"/>).</param>
    private static bool Names(string text, AcpMcpServer server, IReadOnlyDictionary<string, string>? names)
    {
        bool Has(string name) => Regex.IsMatch(text, @"(?<![\w-])" + Regex.Escape(name) + @"(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Has(server.Name) || names?.GetValueOrDefault(server.Name) is { } sent && sent != server.Name && Has(sent);
    }

    /// <summary>
    /// The servers an "invalid params" answer to a session call names, so the chat can start without them. A sign-in refusal is not one of these.
    /// The <c>loc</c> and <c>type</c> of a validation error say where and what, never which server, so a server called like a field is not blamed.
    /// </summary>
    public static IReadOnlyList<AcpMcpServer> NotAccepted(AcpException error, IEnumerable<AcpMcpServer> servers, IReadOnlyDictionary<string, string> names)
    {
        if (error.Code != AcpException.InvalidParams) return [];
        var words = new List<string> { error.Message };
        void Read(JsonNode? node)
        {
            if (node is JsonObject map)
                foreach (var (key, value) in map) { if (key is not ("loc" or "type")) Read(value); }
            else if (node is JsonArray list)
                foreach (var value in list) Read(value);
            else if (node is JsonValue value && value.TryGetValue<string>(out var text)) words.Add(text);
        }
        Read(error.ErrorData);
        var said = string.Join('\n', words);
        return Refused().IsMatch(said) ? [] : [.. servers.Where(server => Names(said, server, names))];
    }

    /// <summary>What the chat says instead of the agent's words.</summary>
    public static string Line(AcpMcpServer server, bool renewed) => renewed
        ? $"The sign-in to the MCP server '{server.Name}' was too old. tereditor renewed it."
        : $"The MCP server '{server.Name}' needs you to sign in.";
}