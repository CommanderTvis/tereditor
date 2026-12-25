using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>Where a session of a terminal reaches tereditor's MCP server.</summary>
internal static class AgentMcpAddress
{
    /// <summary>The address of tereditor's MCP server for a terminal: what the host puts in its <c>THINKRAIL_MCP_URL</c>. Throws <see cref="InvalidOperationException"/> on a host without one.</summary>
    public static string Of(IPluginHostContext context, TerminalRef terminal)
    {
        var root = context.PublicBaseUrl();
        var route = PluginIdentity.Route(context.Id);
        if (root.EndsWith(route, StringComparison.Ordinal)) root = root[..^route.Length];
        return $"{root}/mcp/{context.TerminalToken(terminal)}";
    }
}
