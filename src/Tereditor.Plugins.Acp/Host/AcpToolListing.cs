using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// Reads the tool list tereditor's MCP server gives a session: one <c>tools/list</c> request to the address a chat gets, grouped by the
/// source each tool names in <c>_meta</c> (the host's own groups, then each enabled plugin). It is the list the agent receives, not a copy.
/// </summary>
internal static class AcpToolListing
{
    /// <summary>The chat id that keys the probe address; it names no real chat.</summary>
    public const string ProbeChatId = "acp-capabilities";

    /// <summary>The group of a tool whose server named no source.</summary>
    public const string OtherSource = "Other";

    /// <summary>The <c>_meta</c> key the host's server puts the source under (the host's own constant is not visible to a plugin).</summary>
    public const string SourceMeta = "tereditor/source";

    public const string Request = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The server's address is loopback and its tools are request/response, so one POST answers.</summary>
    public static async Task<string> HttpPost(string url, string body, CancellationToken cancellationToken)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var reply = await Http.PostAsync(url, content, cancellationToken);
        reply.EnsureSuccessStatusCode();
        return await reply.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>Groups a <c>tools/list</c> reply by source, in the order the sources first appear; a malformed reply throws <see cref="JsonException"/>.</summary>
    public static AcpToolList Parse(string reply)
    {
        if (JsonNode.Parse(reply) is not JsonObject { } frame || frame["result"]?["tools"] is not JsonArray tools) throw new JsonException("The reply lists no tools.");
        var groups = new List<(string Source, List<AcpToolInfo> Tools)>();
        foreach (var node in tools.OfType<JsonObject>())
        {
            if (node["name"]?.GetValue<string>() is not { Length: > 0 } name) continue;
            var source = node["_meta"]?[SourceMeta]?.GetValue<string>() is { Length: > 0 } named ? named : OtherSource;
            var index = groups.FindIndex(group => group.Source == source);
            if (index < 0) { groups.Add((source, [])); index = groups.Count - 1; }
            groups[index].Tools.Add(new(name, node["description"]?.GetValue<string>() ?? ""));
        }
        return new([.. groups.Select(group => new AcpToolGroup(group.Source, group.Tools))]);
    }
}