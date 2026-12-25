using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>
/// The one host call behind every agent's Capabilities tab: one <c>tools/list</c> request to the address a session of the workspace gets, grouped by
/// the source each tool names in <c>_meta</c> (the host's own groups, then each enabled plugin). It is the list the agent receives, not a copy, so
/// a disabled plugin's tools are not in it. Claude Code, Codex, Pi, omp and ACP serve it as <see cref="AgentToolsContract.Tools"/>.
/// </summary>
internal sealed class AgentToolsReader(IPluginHostContext context)
{
    /// <summary>The terminal key that keys the probe address; it names no real tab or chat.</summary>
    public const string ProbeKey = "agent-capabilities";

    /// <summary>The group of a tool whose server named no source.</summary>
    public const string OtherSource = "Other";

    /// <summary>The <c>_meta</c> key the host's server puts the source under (the host's own constant is not visible to a plugin).</summary>
    public const string SourceMeta = "tereditor/source";

    public const string Request = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Sends the request; a check replaces it. The default is one POST, since the server is on loopback and its tools are request/response.</summary>
    public Func<string, string, CancellationToken, Task<string>> Post { get; init; } = HttpPost;

    public static async Task<string> HttpPost(string url, string body, CancellationToken cancellationToken)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var reply = await Http.PostAsync(url, content, cancellationToken);
        reply.EnsureSuccessStatusCode();
        return await reply.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>Serves <see cref="AgentToolsContract.Tools"/> for a plugin: the one registration every agent host makes.</summary>
    public static void Serve(IPluginHostContext context)
    {
        var reader = new AgentToolsReader(context);
        context.Method(AgentToolsContract.Tools, async (p, _, ct) => await Task.Run(() => reader.ReadAsync(p.WorkspaceId, ct), ct));
        Announce(context);
    }

    /// <summary>Publishes <see cref="AgentToolsContract.Changed"/> when a plugin says its tools changed, so open tabs read again.</summary>
    public static void Announce(IPluginHostContext context) => context.OnToolsChanged(() => context.Publish(AgentToolsContract.Changed, new AgentToolsChanged()));

    /// <summary>The address of tereditor's MCP server for a terminal: what the host puts in its <c>THINKRAIL_MCP_URL</c>. Throws <see cref="InvalidOperationException"/> on a host without one.</summary>
    public static string McpUrl(IPluginHostContext context, TerminalRef terminal)
    {
        var root = context.PublicBaseUrl();
        var route = PluginIdentity.Route(context.Id);
        if (root.EndsWith(route, StringComparison.Ordinal)) root = root[..^route.Length];
        return $"{root}/mcp/{context.TerminalToken(terminal)}";
    }

    /// <summary>Reads the list for a workspace. Never throws for a server that is missing or answers badly: the reply carries a plain sentence instead.</summary>
    public async Task<ListedTools> ReadAsync(string workspaceId, CancellationToken cancellationToken)
    {
        string url;
        try
        {
            url = McpUrl(context, new TerminalRef(workspaceId, ProbeKey));
        }
        catch (InvalidOperationException error) { return new([], "This host has no tools address: " + error.Message); }
        try { return Parse(await Post(url, Request, cancellationToken)); }
        catch (Exception error) when ((error is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException or FormatException) && !cancellationToken.IsCancellationRequested)
        {
            context.Log.Warn("could not list tereditor's tools: " + error.Message);
            return new([], "The tools could not be read from tereditor's server.");
        }
    }

    /// <summary>Groups a <c>tools/list</c> reply by source, in the order the sources first appear; a malformed reply throws <see cref="JsonException"/>.</summary>
    public static ListedTools Parse(string reply)
    {
        if (JsonNode.Parse(reply) is not JsonObject { } frame || frame["result"]?["tools"] is not JsonArray tools) throw new JsonException("The reply lists no tools.");
        var groups = new List<(string Source, List<ListedTool> Tools)>();
        foreach (var node in tools.OfType<JsonObject>())
        {
            if (node["name"]?.GetValue<string>() is not { Length: > 0 } name) continue;
            var source = node["_meta"]?[SourceMeta]?.GetValue<string>() is { Length: > 0 } named ? named : OtherSource;
            var index = groups.FindIndex(group => group.Source == source);
            if (index < 0) { groups.Add((source, [])); index = groups.Count - 1; }
            groups[index].Tools.Add(new(name, node["description"]?.GetValue<string>() ?? ""));
        }
        return new([.. groups.Select(group => new ListedToolGroup(group.Source, group.Tools))]);
    }
}