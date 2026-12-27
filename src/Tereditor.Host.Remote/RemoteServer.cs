using System.Net;
using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.Server.Kestrel.Core;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Protocol;
using Tereditor.Plugins.Tailscale;

namespace Tereditor.Host.Remote;

/// <summary>
/// Composes the host behind its RPC adapters. An adapter only maps messages and translates expected failures to status codes:
/// behavior belongs in Core, or local and remote hosts drift apart.
/// </summary>
public static class RemoteServer
{
    /// <summary>Starts a host; shared state persists in <paramref name="stateDirectory"/>, or only in memory without one.
    /// The host owns its terminals unless the caller supplies and owns them. External plugins install under
    /// <c>&lt;stateDirectory&gt;/plugins</c>; <paramref name="plugins"/> adjusts the runtime's seams, as checks do.</summary>
    public static WebApplication Create(string root, IPAddress address, int port, string token, string? stateDirectory = null, ITerminalService? terminals = null,
        Func<PluginHostSeams, PluginHostSeams>? plugins = null, string? browserRoot = null, bool headlessLanguageMcp = false, LocalBrowserConnections? browsers = null)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A host session token is required.", nameof(token));
        var builder = Builder(address, port);
        builder.Services.AddSingleton<IWorkspaceHost>(new WorkspaceHost(root));
        var state = new HostStateStore(stateDirectory);
        state.StartToolPath();
        builder.Services.AddSingleton<IHostStateService>(state);
        // Sessions belong to the host: they outlive client connections and end when the host stops.
        var pty = terminals as PtyTerminalService ?? (terminals is null ? new PtyTerminalService(recordingsDirectory: stateDirectory is null ? null : Path.Combine(stateDirectory, "terminals"), replayBytes: () => state.Current.Settings.TerminalReplayKb * 1024, keepAfterExit: () => state.Current.Settings.TerminalKeepAfterExit,
            undoCloseSeconds: () => state.Current.Settings.TerminalUndoCloseSeconds,
            shellIntegration: () => state.Current.Settings.ShellIntegrationEnabled) : null);
        state.Terminals = pty;
        if (terminals is null) builder.Services.AddSingleton<ITerminalService>(_ => pty ?? new PtyTerminalService());
        else builder.Services.AddSingleton(terminals);
        var loopback = new LoopbackServer(pty, state);
        var tailscale = new TailscaleServing();
        var seams = new PluginHostSeams { StateDirectory = stateDirectory, State = state, PublicBaseUrl = () => loopback.BaseUrl, Terminals = pty, Builtins = BuiltinPlugins.Create(tailscale), Isolation = Tereditor.Host.Core.Plugins.Isolation.PluginRunnerLocation.Seam() };
        var runtime = new PluginRuntime(plugins?.Invoke(seams) ?? seams);
        loopback.Plugins = runtime;
        builder.Services.AddSingleton(runtime);
        builder.Services.AddSingleton<PluginSurfaceSessions>();
        builder.Services.AddSingleton(new ProjectSessions(root, state, runtime.AllowsExternalFile, runtime.RepoHostFor, runtime.NotifyBranchStatus, runtime.IsReadOnlyExternalFile));
        builder.Services.AddSingleton<RequestReplayCache>();
        builder.Services.AddSingleton(services => services.GetRequiredService<ITerminalService>() as ITerminalCatalogService ?? new MemoryTerminalCatalog());
        var app = builder.Build();
        if (browserRoot is not null) BrowserAssets.Map(app, browserRoot);
        browsers?.Map(app);
        Map(app, token, tailscale, browsers);
        if (headlessLanguageMcp) HeadlessLanguageMcp.Map(app, state, runtime, root, token);
        tailscale.EnsureListening = (tailnetAddress, _) =>
        {
            if (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) && address.ToString() != tailnetAddress)
                throw new TailscaleServingException("Start the host with TEREDITOR_BIND set to its Tailscale address.");
            var endpoint = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();
            return ValueTask.FromResult(new UriBuilder("http", tailnetAddress, new Uri(endpoint).Port).Uri.ToString());
        };
        state.WorkspaceRemoved += path => _ = Task.Run(async () => await app.Services.GetRequiredService<ITerminalCatalogService>().CloseWorkspaceAsync(path));
        runtime.Start();
        // Terminals need the MCP route from their first shell; plugins start it themselves when they ask for its URL.
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (pty is not null) _ = loopback.BaseUrl;
        });
        // Plugins stop first, before the terminals and the loopback server they reach.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
#pragma warning disable RS0030 // ApplicationStopping is synchronous: stopping has to wait for plugins and terminals to end.
            // Task.Run leaves the caller's synchronization context: a stop from a UI thread would otherwise deadlock on this wait.
            Task.Run(async () =>
#pragma warning restore RS0030
            {
                await runtime.DisposeAsync();
                await loopback.DisposeAsync();
                await state.StopLanguagesAsync();
            }).GetAwaiter().GetResult();
        });
        return app;
    }

    /// <summary>Exposes an existing host. Stopping or disposing this listener never disposes the supplied
    /// state, terminals or plugins; their owner continues to serve direct local calls.</summary>
    public static WebApplication CreateListener(string root, IPAddress address, int port, string token,
        HostStateStore state, ITerminalService? terminals, PluginRuntime plugins, TailscaleServing? tailscale = null, LocalBrowserConnections? browsers = null)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A host session token is required.", nameof(token));
        var builder = Builder(address, port, embedded: true);
        builder.Services.AddSingleton<IHostLifetime, ListenerLifetime>();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<IWorkspaceHost>(new WorkspaceHost(root));
        builder.Services.AddSingleton<IHostStateService>(state);
        builder.Services.AddSingleton<ITerminalService>(terminals ?? new UnavailableTerminals());
        builder.Services.AddSingleton(services => services.GetRequiredService<ITerminalService>() as ITerminalCatalogService ?? new MemoryTerminalCatalog());
        builder.Services.AddSingleton<RequestReplayCache>();
        builder.Services.AddSingleton(plugins);
        builder.Services.AddSingleton<PluginSurfaceSessions>();
        builder.Services.AddSingleton(new ProjectSessions(root, state, plugins.AllowsExternalFile, plugins.RepoHostFor, plugins.NotifyBranchStatus, plugins.IsReadOnlyExternalFile));
        var app = builder.Build();
        browsers?.Map(app);
        Map(app, token, tailscale, browsers);
        return app;
    }

    private static WebApplicationBuilder Builder(IPAddress address, int port, bool embedded = false)
    {
        // The app may run in any workspace: its appsettings files must not configure this listener, and a watch on them must not delay it.
        var builder = embedded ? WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        }) : WebApplication.CreateSlimBuilder();
        // ASPNETCORE_FORWARDEDHEADERS_ENABLED would replace a connection's address with a header any client can send; paired devices are known by that address.
        builder.Configuration["ForwardedHeaders_Enabled"] = "false";
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = FileLimits.SaveMessageBytes;
            options.Listen(address, port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            options.Limits.MaxConcurrentUpgradedConnections = 128;
        });
        return builder;
    }

    private static void Map(WebApplication app, string token, TailscaleServing? tailscale, LocalBrowserConnections? browsers = null)
    {
        WebSocketRpc.Map(app, token, tailscale, browsers: browsers);
    }

    // Does nothing on purpose: process signals and shutdown belong to the app that embeds the listener.
    private sealed class ListenerLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UnavailableTerminals : ITerminalService
    {
        public ValueTask<ITerminalSession> AttachAsync(TerminalAttachRequest request, CancellationToken cancellationToken = default) =>
            throw new PlatformNotSupportedException("This host does not support terminals.");
        public ValueTask<bool> IsBusyAsync(string sessionId, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask CloseAsync(string sessionId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

}