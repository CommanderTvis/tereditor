using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;

namespace Tereditor.Host.Remote;

/// <summary>
/// Explicit host-authenticated language and enabled-plugin MCP access without a terminal or agent process. It takes the host's
/// bearer token, so it grants access to the whole host, not to one terminal.
/// </summary>
public static class HeadlessLanguageMcp
{
    /// <summary>Maps the production language tools and the enabled plugins' tools to POST /mcp for the host's fixed workspace.</summary>
    public static void Map(WebApplication app, HostStateStore state, PluginRuntime plugins, string workspace, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A host token is required.", nameof(token));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));
        var languageTools = LanguageMcpTools.Create(state, Path.GetFullPath(workspace));
        app.MapPost("/mcp", async context => await (await HandleAsync(context)).ExecuteAsync(context));

        async Task<IResult> HandleAsync(HttpContext context)
        {
            var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()));
            if (!CryptographicOperations.FixedTimeEquals(expected, supplied)) return Results.Unauthorized();
            JsonNode? message;
            try { message = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); }
            catch (JsonException) { return Results.Text("""{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}""", "application/json"); }
            // Read per request, so a plugin turned off stops serving its tools at once.
            IReadOnlyList<McpServer.McpTool> table = [.. await plugins.McpToolsAsync(null, Path.GetFullPath(workspace), context.RequestAborted), .. languageTools];
            var (status, response) = await McpServer.HandleAsync(message, table, context.RequestAborted, resources: McpResources.Create(table));
            return response is null ? Results.StatusCode(status) : Results.Text(response.ToJsonString(), "application/json", statusCode: status);
        }
    }
}