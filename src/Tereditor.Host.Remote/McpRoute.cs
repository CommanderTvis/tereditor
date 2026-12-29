using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Language;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Remote;

// The host's loopback HTTP/1.1 server, which processes on the host machine reach: workspace and active plugin tools
// over MCP at /mcp/{token}, where the per-terminal token is the only identity and an unknown one is 404, the agent edit
// hook's diagnostics at /mcp/{token}/edit-diagnostics, and plugin routes at /plugin/{id}/{subpath}. It starts on first
// use and lives as long as the host. The host's bearer token is not accepted here and never reaches a shell.
public sealed class LoopbackServer(PtyTerminalService? terminals, HostStateStore? state = null) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly WorkspaceMcpTools? workspaceTools = state is null ? null : new(state);
    private WebApplication? server;
    private string? baseUrl;
    private bool disposed;

    /// <summary>The runtime serving plugin routes and adding plugin tools to each terminal's MCP table.</summary>
    public PluginRuntime? Plugins { get; set; }

    /// <summary>The server's base URL without a trailing slash, starting it on first use.</summary>
    public string BaseUrl
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (baseUrl is not null) return baseUrl;
                var started = Create();
                started.StartAsync().GetAwaiter().GetResult();
                server = started;
                baseUrl = started.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
                if (terminals is not null) terminals.McpEndpoint = baseUrl;
                return baseUrl;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        WebApplication? running;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (terminals is not null && baseUrl is not null && terminals.McpEndpoint == baseUrl) terminals.McpEndpoint = null;
            running = server;
        }
        if (running is not null) await running.DisposeAsync();
    }

    private WebApplication Create()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IHostLifetime, EmbeddedLifetime>();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // HTTP/1.1 because agents' MCP clients do not speak HTTP/2 without TLS.
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http1));
        var app = builder.Build();
        // Each route reads its own values: binding them to delegate parameters uses reflection, which NativeAOT cannot run.
        app.MapPost("/mcp/{token}", async context => await (await McpAsync(context, (string)context.Request.RouteValues["token"]!)).ExecuteAsync(context));
        // Every tool is request/response, so there is no SSE stream to open and no session to end.
        app.MapMethods("/mcp/{token}", ["GET", "DELETE"], context => Results.StatusCode(StatusCodes.Status405MethodNotAllowed).ExecuteAsync(context));
        app.MapPost("/mcp/{token}/edit-diagnostics", async context => await (await EditDiagnosticsAsync(context, (string)context.Request.RouteValues["token"]!)).ExecuteAsync(context));
        app.Map("/plugin/{id}", context => ServeAsync(context, (string)context.Request.RouteValues["id"]!, ""));
        app.Map("/plugin/{id}/{**subpath}", context => ServeAsync(context, (string)context.Request.RouteValues["id"]!, context.Request.RouteValues["subpath"] as string ?? ""));
        return app;
    }

    private bool InGlobalTab(string workspace, TerminalRef? terminal) =>
        terminal is not null && GlobalTabs.IsTerminal(terminal.TabKey) || state?.Current.OnlyGlobal(workspace) == true;

    private async Task<IResult> McpAsync(HttpContext context, string token)
    {
        if (terminals?.McpOwner(token) is not { } owner) return Results.NotFound();
        JsonNode? message;
        try { message = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); }
        catch (JsonException) { return Results.Text("""{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}""", "application/json"); }
        var tools = Plugins is null ? [] : await Plugins.McpToolsAsync(owner.Terminal, owner.Workspace, context.RequestAborted);
        // A global tab runs in the home folder, which is no project: the tools that open its folder as one (worktrees, language servers) are left out.
        var global = InGlobalTab(owner.Workspace, owner.Terminal);
        // The host's own tools carry a source name too, so a client can group the listing the way the Agent pane does.
        if (workspaceTools is not null) tools = [.. (global ? new[] { workspaceTools.Title(owner.Terminal) } : new[] { workspaceTools.Create(owner.Workspace, owner.Terminal), workspaceTools.Title(owner.Terminal), workspaceTools.Delete(owner.Workspace, owner.Terminal), workspaceTools.Emigrate(owner.Terminal) }).Select(tool => tool with { Source = "Workspaces" }), .. tools];
        if (state is not null && !global) tools = [.. tools, .. LanguageMcpTools.Create(state, owner.Workspace).Select(tool => tool with { Source = "Code intelligence" })];
        var (status, body) = await McpServer.HandleAsync(message, tools, context.RequestAborted, resources: McpResources.Create(tools));
        return body is null ? Results.StatusCode(status) : Results.Text(body.ToJsonString(), "application/json", statusCode: status);
    }

    // The agent edit hook's question: the hook input of an Edit, Write or NotebookEdit call, answered with the hook output
    // carrying the edited files' diagnostics from servers already running, or 204 when there is nothing to say.
    private async Task<IResult> EditDiagnosticsAsync(HttpContext context, string token)
    {
        if (terminals?.McpOwner(token) is not { } owner) return Results.NotFound();
        if (state is null || InGlobalTab(owner.Workspace, owner.Terminal)) return Results.NoContent();
        JsonNode? input;
        try { input = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); }
        catch (JsonException) { return Results.BadRequest(); }
        if (await EditDiagnostics.ContextAsync(state, owner.Workspace, input, context.RequestAborted) is not { } text) return Results.NoContent();
        var output = new JsonObject { ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PostToolUse", ["additionalContext"] = text } };
        return Results.Text(output.ToJsonString(), "application/json");
    }

    private async Task ServeAsync(HttpContext context, string id, string subpath)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        var request = new PluginHttpRequest(context.Request.Method, subpath, context.Request.QueryString.Value ?? "",
            context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase), body.ToArray());
        PluginHttpResponse? response;
        try { response = Plugins is { } plugins ? await plugins.ServeRouteAsync(id, request, context.RequestAborted) : null; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsync(error.Message, context.RequestAborted);
            return;
        }
        if (response is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.StatusCode = response.Status;
        context.Response.ContentType = response.ContentType;
        foreach (var (name, value) in response.Headers) context.Response.Headers[name] = value;
        // A 204 or 304 carries no body; the server refuses a write, even an empty one.
        if (response.Status is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified))
            await context.Response.Body.WriteAsync(response.Body, context.RequestAborted);
    }
}