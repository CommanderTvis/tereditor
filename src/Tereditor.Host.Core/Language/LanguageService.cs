using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core.Language;

/// <summary>Host-owned language processes, shared by editor windows and agents, with worktree-local document state.</summary>
public sealed partial class LanguageService : IAsyncDisposable
{
    private readonly object startGate = new();
    /// <summary>The host-wide provider choice: <c>standard</c>, or the id of a server that replaces others (H21); absent, each workspace chooses.</summary>
    internal Func<string>? GlobalProvider { get; init; }
    // An entry stays after its server exits, so a crash is shown and neither a request nor a poll of the list starts the server again: that takes
    // a retry, a restart or an agent launch.
    private readonly ConcurrentDictionary<string, Entry> entries = new();
    private readonly ConcurrentDictionary<string, LanguageLog> logs = new();
    private readonly ConcurrentDictionary<string, bool> stopped = new();
    // Files outside the checkout that a result named. Each grants read access to exactly that file for that workspace, nothing around it.
    private readonly ConcurrentDictionary<(string Workspace, string Path), bool> exposed = new();
    private readonly ConcurrentDictionary<string, LanguageRequest[]> drafts = new();
    internal bool AllowsRead(string workspace, string path) => exposed.ContainsKey((workspace, path));
    private readonly LanguageServers servers;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Timer sampler;
    private readonly string processes;
    private readonly Func<bool> enabled;
    private readonly Func<string, string, string> configuration;
    private readonly Action<string, string, string>? saveConfiguration;
    private int disposed;
    /// <summary>Workspaces of closed projects: no server starts in them until the project reopens.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> closedWorkspaces = new();
    private readonly ConcurrentDictionary<Entry, byte> stopping = new();
    private readonly ConcurrentDictionary<Task, byte> closing = new();
    private readonly LanguageExitStore exits;
    private readonly LanguageUsageStore usage;
    /// <summary>Called with workspace, server id and each exit record the host writes, for requested stops as well as deaths.</summary>
    internal Action<string, string, LanguageExit>? ExitObserved { get; set; }
    /// <summary>Called as an exit starts being recorded, before it is announced or saved; checks hold the recording here.</summary>
    internal Action<string, string>? ExitRecording { get; set; }
    /// <summary>Called with workspace, server id, time and reason when a server dies without anyone asking it to; the host publishes it to clients.</summary>
    internal Action<string, string, string, string>? DeathObserved { get; init; }
    private sealed class Entry
    {
        internal Lazy<Task<LanguageSession>> Session = null!;
        /// <summary>Who started this server: human, config, workspace creation or agent. Informational only; no origin changes how long the server runs.</summary>
        internal string StartedBy = LanguageOrigins.Human;
        internal string Configuration = "";
        internal string State = "installing";
        internal string Detail = "Installing or locating the language server…";
        internal readonly CancellationTokenSource Stop;
        internal readonly CancellationToken Token;
        internal int Stopped;
        /// <summary>Completes when the stop that won <see cref="Stopped"/> has finished: the process is gone and its exit record written.</summary>
        internal readonly TaskCompletionSource StopDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Workspace = "";
        internal string ServerId = "";
        /// <summary>When a request last used this server, in <see cref="Ticks"/> milliseconds.</summary>
        internal long LastUsed;
        /// <summary>Requests this server is answering now; a busy server is never stopped by the limits.</summary>
        internal int InFlight;
        /// <summary>Whether the limits admitted this server; a server waiting for a slot holds none.</summary>
        internal bool HoldsSlot;
        internal Entry(CancellationToken token) { Stop = CancellationTokenSource.CreateLinkedTokenSource(token); Token = Stop.Token; }
    }

    public LanguageService(string directory, Func<bool>? enabled = null, Func<string>? configuration = null, Func<string, string, string>? workspaceConfiguration = null, Action<string, string, string>? saveConfiguration = null,
        Func<IReadOnlyList<LanguageServerSpec>>? catalog = null)
    {
        servers = new(directory, configuration, catalog: catalog);
        exits = new(directory);
        usage = new(directory);
        this.configuration = workspaceConfiguration ?? ((_, _) => "{}");
        this.saveConfiguration = saveConfiguration;
        this.enabled = enabled ?? (() => Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE") != "1");
        processes = Path.Combine(directory, "processes");
        // Servers a crashed or killed host left behind are found by their recorded id, name and start time, off the caller's thread.
        _ = Task.Run(() => LanguageProcesses.Sweep(processes));
        sampler = new Timer(_ => _ = EnforceAsync(skipWhenBusy: true), null, EnforcementPeriod, EnforcementPeriod);
    }

    /// <summary>Installs a server and the runtimes it needs into the cache without starting it. Returns false for an unknown server id.</summary>
    internal async Task<bool> WarmAsync(string serverId, string workspace, CancellationToken token)
    {
        if (servers.Find(serverId) is not { } server) return false;
        await servers.ProvisionAsync(server, workspace, token);
        return true;
    }

    /// <summary>A host tool by the toolchain rules, downloading a pinned runtime when that is the answer; null when unavailable.</summary>
    internal Task<string?> ProvideToolAsync(string executable, string workspace, CancellationToken token) => servers.ProvideToolAsync(executable, workspace, token);

    /// <summary>The user's host-wide tool paths from host state (JSON of executable name to path), honoured by probes and launches.</summary>
    internal Func<string> ToolPaths { set => servers.ToolPaths = value; }

    internal Task<LanguageServerTerms> ReadTermsAsync(LanguageServer server, string workspace, bool prepare, CancellationToken token) => servers.ReadTermsAsync(server, workspace, prepare, token);

    /// <summary>The grant a host with no window holds for a server's pinned terms (LanguageConsent).</summary>
    internal Func<LanguageServer, LanguageConsent.Grant?>? Consent { set => servers.Consent = value; }

    /// <summary>Whether <c>standard</c> is offered as the Java and Kotlin provider while only some of the servers it stands for are present (a host that serves no Java server).</summary>
    internal Func<bool>? StandardWithAnyReplaced { get; init; }

    /// <summary>A sentence naming the servers that found no symbols while another server found some, so one server's silence is not read as "nothing exists".</summary>
    internal static string SilentServers(IReadOnlyList<LanguageResult> results)
    {
        var byServer = results.Where(result => result.Server.Length > 0).GroupBy(result => result.Server).ToArray();
        var silent = byServer.Where(group => group.All(result => result.Locations.Count == 0)).Select(group => group.Key).ToArray();
        return silent.Length == 0 || silent.Length == byServer.Length ? "" : $"{string.Join(", ", silent)} returned no symbols while {string.Join(", ", byServer.Select(group => group.Key).Except(silent))} did; the silent server may still be importing its project or its import may have failed (lsp_status). ";
    }

    // Operations the Code Intelligence pane and the lifecycle make; per-keystroke editor operations are not logged.
    private static bool Lifecycle(string operation) => operation is "servers" or "retry" or "restart" or "stop" or "release" or "configure" or "configuration" or "configurationSchema" or "projects" or "catalog" or "logs" or "status" or "capabilities" or "setProjectHidden" or "javaKotlinProvider" or "provision";

    public async ValueTask<LanguageResult> ExecuteAsync(LanguageRequest request, CancellationToken token = default)
    {
        if (!Lifecycle(request.Operation)) return await ExecuteCoreAsync(request, token);
        var call = CodeIntelligenceLog.Begin("host.language", ("operation", request.Operation), ("workspace", request.Workspace), ("server", request.Server), ("origin", request.Origin));
        try
        {
            var result = await ExecuteCoreAsync(request, token);
            call.Succeed("ok", ("state", result.State));
            return result;
        }
        catch (Exception error) { call.Fail(error); throw; }
    }

    private async ValueTask<LanguageResult> ExecuteCoreAsync(LanguageRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0) return new("stopped", "The host is shutting down.");
        // A browser tab starts no processes, and every other operation that looks for or runs a server ends in PlatformNotSupported.
        // It serves only the servers its page runs itself, so with none in the catalog nothing reaches a file, a probe or a launch.
        if (OperatingSystem.IsBrowser() && (LanguageLinks.InTab is null || servers.Servers.Count == 0) && request.Operation is not ("configurationSchema" or "configuration" or "configure" or "logs" or "release" or "close" or "catalog"))
            return new("unavailable", "Language servers are not available in the Playground.", Version: request.Version) { Freshness = "unavailable" };
        // A file no server of this host owns is answered before anything else looks at the workspace.
        if (OperatingSystem.IsBrowser() && request.Path.Length > 0 && request.Server.Length == 0 && !LanguageSession.IsVirtual(request.Path) && servers.Detect(request.Path) is null)
            return new("unsupported", "No language server is configured for this file type.", Version: request.Version) { Freshness = "unavailable" };
        // Until the host has the login shell's PATH (at once with a cached PATH, at most two 5 s shell runs on a first start), a tool there would look missing.
        if (!OperatingSystem.IsBrowser()) await ExecutableSearch.WhenResolvedAsync(token);
        if (request.Operation == "catalog")
        {
            // Settings shows each server's host tools before anything starts; probing reads files and PATH only, never runs a tool.
            var probe = !OperatingSystem.IsBrowser() && Path.IsPathFullyQualified(request.Workspace) && Directory.Exists(request.Workspace);
            return new("ready", servers.Storage)
            {
                Servers = servers.Servers.Select(server => new LanguageServerState(server.Id, "", "available", server.Implementation, server.Version)
                { Presentation = Present(server), Dependencies = probe ? servers.ProbeDependencies(server, request.Workspace) : null }).ToArray()
            };
        }
        if (request.Operation == "running") return Running();
        if (request.Operation == "provision")
        {
            // Settings installs a pinned server ahead of its first start; a server with terms still needs their acceptance, and nothing is started.
            if (!Path.IsPathFullyQualified(request.Workspace) || !Directory.Exists(request.Workspace)) throw new ArgumentException("Language requests require an existing absolute workspace directory.");
            try
            {
                if (!await WarmAsync(request.Server, Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace)), token)) throw new ArgumentException("Unknown language server.");
                return new("ready", "Installed.", request.Server);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException) { return new("error", error.Message, request.Server); }
        }
        if (request.Operation == "resolution")
        {
            var chosen = servers.Find(request.Server) ?? throw new ArgumentException("Unknown language server.");
            if (!Path.IsPathFullyQualified(request.Workspace) || !Directory.Exists(request.Workspace)) throw new ArgumentException("Language requests require an existing absolute workspace directory.");
            var resolution = await servers.ResolveAsync(chosen, Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace)), token);
            return new(resolution.State, resolution.Message, chosen.Id) { Configuration = resolution.ToJson() };
        }
        if (!enabled() && request.Operation is not ("configurationSchema" or "configuration" or "configure" or "servers" or "logs" or "release"))
        {
            if (request.Operation == "close")
                foreach (var draftKey in drafts.Keys.Where(key => key.StartsWith(Path.TrimEndingDirectorySeparator(request.Workspace) + "\0", StringComparison.Ordinal)))
                    drafts.AddOrUpdate(draftKey, [], (_, saved) => saved.Where(item => item.DocumentId != request.DocumentId || item.Path != request.Path).ToArray());
            return new("disabled", "Language services are disabled in Settings > Code Intelligence or by this host's configuration.", Version: request.Version) { Freshness = "unavailable" };
        }
        if (request.Text is { Length: > 1_048_576 }) return new("unavailable", "Language analysis is limited to 1 Mi characters per document.", Version: request.Version);
        if (!Path.IsPathFullyQualified(request.Workspace) || !Directory.Exists(request.Workspace))
            throw new ArgumentException("Language requests require an existing absolute workspace directory.");
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace));
        request = request with { Workspace = workspace };
        if (request.Operation == "release") return await ReleaseAsync(workspace, request.Server);
        if (request.Operation is not ("servers" or "action" or "inspect" or "diagnostics" or "hover" or "definition" or "typeDefinition" or "implementation" or "references" or "source" or "symbolBody" or "symbols" or "workspaceSymbols" or "incomingCalls" or "outgoingCalls" or "capabilities" or "rawRequest" or "codeActions" or "applyCodeAction" or "agentCodeActions" or "agentPrepare" or "agentCommit" or "agentRename" or "agentFormat" or "close" or "status" or "retry" or "restart" or "stop" or "configurationSchema" or "configuration" or "configure" or "logs" or "projects"))
            throw new ArgumentException("Unknown language operation.");
        if (request.Operation.StartsWith("agent", StringComparison.Ordinal) && request.Origin != LanguageLimits.AgentOrigin) throw new ArgumentException("Unknown language operation.");
        if (request.Offset < 0 || request.Limit is < 1 or > 200) throw new ArgumentException("Offset must be nonnegative and limit must be between 1 and 200.");
        if (request.Line < 0 || request.Column < 0) throw new ArgumentException("Positions must be zero-based and nonnegative.");
        if (request.Text is not null && string.IsNullOrWhiteSpace(request.DocumentId)) throw new ArgumentException("An editor buffer requires a document identity.");
        if (request.Paths is { Count: > 0 } || request.Operation == "diagnostics" && request.Scope.Length > 0)
        {
            if (request.Operation != "diagnostics" || request.Path.Length > 0 || request.Server.Length > 0 || request.Text is not null)
                throw new ArgumentException("Diagnostic scopes cannot be combined with a path, server, buffer or other operation.");
            return await DiagnoseFilesAsync(request, token);
        }
        if (request.Scope.Length > 0 && (request.Operation is not ("references" or "implementation" or "definition" or "typeDefinition" or "workspaceSymbols") ||
            request.Scope is not ("file" or "module" or "workspace" or "all" or "dependencies") || request.Path.Length == 0 && request.Scope is "file" or "module"))
            throw new ArgumentException("Navigation scopes are file, module (when supported), workspace or dependencies (all server results); file/module need a path.");
        if (request.Configuration is not null && request.Operation is not ("configure" or "restart" or "action")) throw new ArgumentException("Configuration is accepted only by configure or restart.");
        if (request.Operation == "projects") return await ProjectRootsAsync(request, token);
        if (request.Operation == "rawRequest" && LanguageSession.RawRefusal(request.Method) is { } refusal) return new("refused", refusal, Version: request.Version) { Freshness = "current" };
        if (request.Operation is "capabilities" or "rawRequest" && request.Path.Length == 0) return await ServerScopedAsync(workspace, request, token);
        // An explicit retry or restart gives a replacing server that fell back another chance.
        if (request.Operation is "retry" or "restart") ForgetNotInUse(workspace);
        var provider = Replacing(workspace);
        if (Competing(provider).Any(id => entries.ContainsKey(workspace + "\0" + id) || drafts.ContainsKey(workspace + "\0" + id)))
            await SwitchProviderAsync(workspace, provider, CancellationToken.None);
        // The inventory is polled every few seconds; an explicit lifecycle or configuration action forgets the cached file census and tool probes so its effect shows at once.
        if (request.Operation is "retry" or "restart" or "stop" or "configure") { censuses.Clear(); servers.ForgetProbes(); }
        if (request.Operation == "servers") return ListServers(workspace, token);
        if (LanguageSession.IsVirtual(request.Path))
        {
            if (request.Text is not null || request.Dirty || request.Operation is not ("source" or "hover" or "definition" or "typeDefinition" or "implementation" or "references" or "symbols" or "symbolBody"))
                throw new ArgumentException("Dependency URIs support read-only navigation and source retrieval.");
            if (!entries.TryGetValue(workspace + "\0" + request.Server, out var owner) ||
                !owner.Session.IsValueCreated || !owner.Session.Value.IsCompletedSuccessfully || !owner.Session.Value.CompletedResult().OwnsVirtual(request.Path))
                return new("unavailable", "Use the exact URI and source server returned by navigation in this workspace's current session.") { Freshness = "unavailable" };
            try { return await owner.Session.Value.CompletedResult().ExecuteAsync(request, token); }
            catch (IOException error) { return new("unavailable", error.Message, request.Server) { Freshness = "unavailable" }; }
        }
        LanguageServer? selectedServer = null;
        if (request.Server.Length > 0)
        {
            if (request.Operation is not ("retry" or "restart" or "stop" or "status" or "configurationSchema" or "configuration" or "configure" or "logs" or "action") || request.Path.Length > 0 || request.Text is not null)
                throw new ArgumentException("Select a server only for path-free lifecycle operations.");
            selectedServer = servers.Find(request.Server)
                ?? throw new ArgumentException("Unknown language server.");
        }
        if (request.Operation == "action") return await RunActionAsync(workspace, selectedServer, request, token);
        if (request.Operation == "configurationSchema")
            return selectedServer is null ? throw new ArgumentException("Select a server for its configuration schema.") : LanguageConfigurationCatalog.Read(selectedServer);
        if (request.Operation == "logs")
        {
            if (selectedServer is null) throw new ArgumentException("Select a server to view its logs.");
            return logs.TryGetValue(workspace + "\0" + selectedServer.Id, out var log) ? log.Read(selectedServer.Id)
                : new("ready", "No logs yet. Viewing logs does not start the server.", selectedServer.Id);
        }
        if (request.Operation is "configuration" or "configure" or "restart")
        {
            if (selectedServer is null) throw new ArgumentException("Select a server for workspace configuration or restart.");
            if (request.Operation == "configure" && request.Configuration is null) throw new ArgumentException("Supply the complete configuration object to save.");
            if (request.Configuration is { } supplied)
            {
                var parsed = WorkspaceLanguageConfiguration.Parse(supplied, selectedServer.Id);
                if (saveConfiguration is null) throw new InvalidOperationException("Workspace configuration storage is unavailable.");
                var priorOptions = WorkspaceLanguageConfiguration.Parse(configuration(workspace, selectedServer.Id), selectedServer.Id);
                saveConfiguration(workspace, selectedServer.Id, WorkspaceLanguageConfiguration.Serialize(parsed));
                if (GlobalProvider is null && selectedServer.Spec.Replaces.Count > 0 && priorOptions.UseForJavaAndKotlin != parsed.UseForJavaAndKotlin)
                    await SwitchProviderAsync(workspace, Replacing(workspace), CancellationToken.None);
            }
            if (request.Operation != "restart")
                return new("ready", "Workspace settings; configure saves without starting. Restart applies saved settings.", selectedServer.Id)
                {
                    Configuration = configuration(workspace, selectedServer.Id),
                    ActiveConfiguration = entries.GetValueOrDefault(workspace + "\0" + selectedServer.Id)?.Configuration ?? ""
                };
            request = request with { Operation = "retry" };
        }
        var mapped = "";
        if (request.Path.Length == 0 && selectedServer is null)
        {
            // A positional operation named by a symbol runs at that symbol's declaration; other symbol queries search the workspace.
            if (LanguageUsage.ResolvesByName(request)) return await ByNameAsync(request, token);
            if (LanguageUsage.MapsToWorkspaceSearch(request))
            {
                mapped = $"No path was given, so this searched workspace symbols for \"{request.Query}\" across the servers for this workspace's languages. ";
                request = request with { Operation = "workspaceSymbols" };
            }
            if (request.Operation is not ("diagnostics" or "status" or "workspaceSymbols")) throw new ArgumentException(LanguageUsage.PathRequired(request.Operation, workspace));
            var results = new List<LanguageResult>();
            if (request.Operation == "diagnostics")
            {
                foreach (var (sessionKey, running) in entries.ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (!sessionKey.StartsWith(workspace + "\0", StringComparison.Ordinal)) continue;
                    if (!running.Session.IsValueCreated || !running.Session.Value.IsCompletedSuccessfully) continue;
                    try
                    {
                        var inspection = await running.Session.Value.CompletedResult().WorkspaceDiagnosticsAsync(token);
                        results.Add(inspection);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error) { results.Add(new("error", error.Message) { Freshness = "unavailable" }); }
                }
            }
            else foreach (var path in Discover(workspace))
            {
                token.ThrowIfCancellationRequested();
                results.Add(await ExecuteAsync(request with { Path = path }, token));
            }
            var state = LanguageUsage.CombinedState(request.Operation, results.Select(result => result.State).ToArray());
            if (request.Operation == "workspaceSymbols") mapped += SilentServers(results);
            return new(state,
                mapped + (results.Count == 0 ? "No language server is configured for any file in this workspace." : string.Join("\n", results.Select(result => result.Server + ": " + result.Detail).Distinct())), Version: request.Version)
            {
                Diagnostics = results.SelectMany(result => result.Diagnostics).Distinct().ToArray(),
                Total = results.Sum(result => result.Total),
                Truncated = results.Any(result => result.Truncated),
                Locations = results.SelectMany(result => result.Locations).Distinct().ToArray(),
                Freshness = results.Count == 0 ? "unavailable" : results.All(result => result.Freshness == "current") ? "current" : "partial",
                Coverage = request.Operation == "diagnostics" ? "server-reported workspace diagnostics; servers may inspect only open files" : "Server-reported loaded project graphs; no full-index completeness guarantee."
            };
        }
        var external = AllowsRead(workspace, request.Path);
        var full = external ? request.Path : ProjectServices.Contain(workspace, request.Path);
        if (external && (request.Dirty || request.Text is not null)) throw new UnauthorizedAccessException("Language-server dependency files are read-only.");
        request = request with { Path = external ? full : Path.GetRelativePath(workspace, full) };
        var server = selectedServer ?? Detect(workspace, full);
        if (server is null) return new("unsupported", "No language server is configured for this file type.", Version: request.Version);
        if (request.Operation != "stop" && request.Operation != "close")
        {
            if (server.Spec.Replaces.Count > 0 && Replacing(workspace)?.Id != server.Id && NotInUse(workspace, server) is { } unused)
                return new("unavailable", $"{Name(server)} is not in use: {unused} No other server here serves {string.Join(", ", server.Extensions.Take(4))}. Use retry for {server.Id} to try it again.", server.Id, request.Version) { Freshness = "unavailable" };
            if (server.Spec.Replaces.Count > 0 && Replacing(workspace)?.Id != server.Id)
                return new("disabled", $"Select {Name(server)} for {Languages(server)} in the host settings before starting it.", server.Id, request.Version) { Freshness = "unavailable" };
            if (Replacing(workspace) is { } replacing && replacing.Spec.Replaces.Contains(server.Id))
                return new("disabled", $"{Name(replacing)} is selected for {Languages(replacing)} on this host. Change the host provider choice to use existing providers.", server.Id, request.Version) { Freshness = "unavailable" };
        }
        var key = workspace + "\0" + server.Id;
        if (saveConfiguration is not null && (request.Operation == "stop" || request.Operation == "retry" && request.Configuration is null))
        {
            var saved = WorkspaceLanguageConfiguration.Parse(configuration(workspace, server.Id), server.Id);
            saveConfiguration(workspace, server.Id, WorkspaceLanguageConfiguration.Serialize(saved with { AutoStart = request.Operation == "retry" }));
        }
        if (request.Operation == "stop")
        {
            stopped[key] = true;
            if (logs.TryGetValue(key, out var stoppingLog)) stoppingLog.Add("lifecycle", "Stopped by request.");
            if (entries.TryRemove(key, out var stopping))
            {
                try { await PreserveDraftsAsync(key, stopping, token); }
                finally { await StopAsync(stopping, "a stop was requested"); }
            }
            return new("stopped", "Language server stopped. Use Retry to restart.", server.Id, request.Version);
        }
        if (request.Operation == "close")
            drafts.AddOrUpdate(key, [], (_, saved) => saved.Where(item => item.DocumentId != request.DocumentId || item.Path != request.Path).ToArray());
        if (request.Operation == "retry") stopped.TryRemove(key, out _);
        else if (stopped.ContainsKey(key)) return new("stopped", "Language server stopped. Use Retry to restart.", server.Id, request.Version);
        if (request.Operation == "close" && !entries.ContainsKey(key)) return new("closed", Version: request.Version);
        if (request.Operation == "retry" && entries.TryRemove(key, out var previous))
        {
            try { await PreserveDraftsAsync(key, previous, token); }
            finally { await StopAsync(previous, "a start or restart was requested"); }
        }
        // Only the dictionary winner starts a process.
        var options = WorkspaceLanguageConfiguration.Parse(configuration(workspace, server.Id), server.Id);
        var candidate = new Entry(lifetime.Token) { Configuration = WorkspaceLanguageConfiguration.Serialize(options), StartedBy = LanguageOrigins.Normalize(request.Origin), Workspace = workspace, ServerId = server.Id, LastUsed = Ticks() };
        candidate.Session = new(() => Task.Run(async () =>
        {
            var log = logs.GetOrAdd(key, _ => new());
            log.Add("lifecycle", "Starting " + server.Id + ".");
            var startLog = CodeIntelligenceLog.Begin("host.server-start", ("workspace", workspace), ("server", server.Id), ("requestedBy", candidate.StartedBy), ("operation", request.Operation));
            try
            {
                // Waiting for a slot does not count against the startup deadline.
                await AcquireSlotAsync(candidate, candidate.Token);
                CodeIntelligenceLog.Info("host.server-slot", ("workspace", workspace), ("server", server.Id));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(candidate.Token);
                deadline.CancelAfter(TimeSpan.FromMinutes(15));
                // A workspace just created is still receiving its cloned restore and build outputs; starting without them costs a full restore.
                candidate.Detail = "Waiting for the workspace's cloned build outputs…";
                try
                {
                    await WorkspaceClone.WhenClonedAsync(workspace, LanguageLimits.CloneWait, deadline.Token);
                    // Its submodules too: a project whose sources are missing loads broken and is loaded again.
                    await SubmoduleCheckouts.WhenDoneAsync(workspace, LanguageLimits.CloneWait, deadline.Token);
                }
                finally { candidate.Detail = "Installing or locating the language server…"; }
                // A host with no processes runs the servers it has in its own page, and has no others to start.
                ILanguageProcess? link = null;
                if (OperatingSystem.IsBrowser())
                    link = (LanguageLinks.InTab is { } inTab ? await inTab(server.Id, workspace, deadline.Token) : null)
                        ?? throw new IOException($"{server.Id} cannot run in the Playground; only servers that run in a browser page can.");
                var sessionDirectory = link is null ? servers.SessionDirectory(server, workspace) : null;
                // The wait itself is bounded: a provider that ignores its token must not leave the row installing for ever.
                ProcessStartInfo start;
                try { start = link is null ? await servers.ProvisionAsync(server, workspace, deadline.Token, options, sessionDirectory!).WaitAsync(deadline.Token) : new ProcessStartInfo(); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !candidate.Token.IsCancellationRequested)
                {
                    throw new IOException($"Installing or locating {server.Id} took longer than 15 minutes. Check the network and that the tools it needs (for example go or pwsh) are on PATH, then use Retry.");
                }
                start.Environment[LanguageProcesses.Variable] = processes;
                if (link is null && options.Arguments is not null)
                {
                    foreach (var argument in options.Arguments)
                        if (server.Spec.ReservedArguments.Any(reserved => argument == reserved || argument.StartsWith(reserved + "=", StringComparison.Ordinal)))
                            throw new IOException($"{argument} is managed by the {server.Id} provider; remove it from the configured arguments.");
                    // A runtime-hosted server (node, java, pwsh, Rscript) keeps the launcher arguments that name its program; configured ones are appended.
                    if (!LanguageServers.HostsRuntime(server)) start.ArgumentList.Clear();
                    foreach (var argument in options.Arguments) start.ArgumentList.Add(WorkspaceLanguageConfiguration.Expand(argument, workspace));
                    servers.ConfigureCaches(start, server, workspace);
                }
                candidate.State = "initializing"; candidate.Detail = "Starting and indexing the workspace…";
                LanguageSession session;
                try { session = await LanguageSession.StartAsync(start, workspace, server, deadline.Token, options, log, servers.DirectoryPath, exit => RecordExit(workspace, server.Id, exit, candidate.StartedBy), sessionDirectory, link); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !candidate.Token.IsCancellationRequested)
                {
                    throw new IOException($"{server.Id} did not finish starting within 15 minutes. Use Retry, or open its log in Settings > Code Intelligence.");
                }
                try { if (drafts.TryGetValue(key, out var saved)) await session.RestoreDraftsAsync(saved, deadline.Token); }
                catch
                {
                    session.Terminate("restoring unsaved editor buffers failed", failure: true);
                    await session.DisposeAsync();
                    throw;
                }
                log.Add("lifecycle", "Initialized; serving this workspace.");
                startLog.Succeed("ready", ("workspace", workspace), ("server", server.Id));
                return session;
            }
            catch (Exception error)
            {
                if (error is LanguageTermsRequiredException) { candidate.State = "requiresAcceptance"; candidate.Detail = error.Message; }
                log.Add("startup", error.Message);
                startLog.Fail(error, ("state", candidate.State));
                throw;
            }
        }, candidate.Token));
        Entry entry;
        lock (startGate)
        {
            if (!enabled())
            {
                candidate.Stop.Dispose();
                return new("disabled", "Language services are disabled on this host.", Version: request.Version);
            }
            if (closedWorkspaces.ContainsKey(workspace))
            {
                candidate.Stop.Dispose();
                return new("stopped", "The workspace's project is closed; reopen it to start language servers.", server.Id, request.Version) { Freshness = "unavailable" };
            }
            entry = entries.GetOrAdd(key, candidate);
        }
        if (!ReferenceEquals(candidate, entry)) candidate.Stop.Dispose();
        Touch(entry);
        var sessionTask = entry.Session.Value;
        if (!sessionTask.IsCompleted && request.Operation != "close")
        {
            var state = entry.State;
            return new(state, entry.Detail, server.Id, request.Version)
            {
                Freshness = state is "requiresAcceptance" ? "unavailable" : "pending"
            };
        }
        try
        {
            var session = await sessionTask.WaitAsync(token);
            LanguageResult result;
            Interlocked.Increment(ref entry.InFlight);
            try { result = await session.ExecuteAsync(request, token); }
            finally
            {
                Touch(entry);
                if (Interlocked.Decrement(ref entry.InFlight) == 0) Pulse();
            }
            foreach (var location in result.Locations)
                if (Path.IsPathFullyQualified(location.Path)) exposed[(workspace, location.Path)] = true;
            return result.Hint.Length == 0 && FallbackHint(workspace, server) is { } fallback ? result with { Hint = fallback } : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return new(error is LanguageTermsRequiredException ? "requiresAcceptance" : "error", error.Message + " Use Retry after resolving the problem.", server.Id, request.Version) { Freshness = "unavailable" }; }
    }

    // The saved record is what the servers list shows, so it is written last: a list that shows an exit means its death
    // was announced, and the connection shows its own record only after this returns, so a restart cannot lose a shown exit.
    private void RecordExit(string workspace, string server, LanguageExit exit, string startedBy)
    {
        ExitRecording?.Invoke(workspace, server);
        var use = usage.Get(workspace, server);
        exit = exit with { StartedBy = startedBy, Details = $"Started by: {startedBy}\n" + (use is null ? "Agent calls: none\n" : $"Agent calls: {use.Calls} ({use.Successes} ok, {use.Failures} failed), last {use.LastUsed}\n") + exit.Details };
        if (exit.Unexpected && Volatile.Read(ref disposed) == 0) DeathObserved?.Invoke(workspace, server, exit.Time, exit.Reason);
        exits.Set(workspace, server, exit);
        CodeIntelligenceLog.Info("host.server-exit", ("workspace", workspace), ("server", server), ("startedBy", startedBy), ("unexpected", exit.Unexpected), ("reason", exit.Reason));
        ExitObserved?.Invoke(workspace, server, exit);
    }


    private LanguageResult ListServers(string workspace, CancellationToken token)
    {
        var paths = new Dictionary<string, string>();
        foreach (var path in CachedDiscovery(workspace))
        {
            token.ThrowIfCancellationRequested();
            paths[Detect(workspace, path)!.Id] = path;
        }

        var rows = new List<LanguageServerState>();
        foreach (var catalogServer in servers.Servers.OrderByDescending(server => paths.ContainsKey(server.Id)).ThenBy(server => server.Id, StringComparer.Ordinal))
        {
            var id = catalogServer.Id;
            var path = paths.GetValueOrDefault(id) ?? "";
            var key = workspace + "\0" + id;
            var state = stopped.ContainsKey(key) ? "stopped" : "idle";
            var detail = state == "stopped" ? "Stopped. Start to resume analysis." : "Starts on first use; Start provisions it now.";
            if (entries.TryGetValue(key, out var entry))
            {
                state = entry.State; detail = entry.Detail;
                if (entry.Session.IsValueCreated)
                {
                    var task = entry.Session.Value;
                    if (task.IsCompletedSuccessfully)
                    {
                        state = task.CompletedResult().Exited ? "error" : task.CompletedResult().NeedsConfiguration ? "actionRequired" : task.CompletedResult().IsIndexing ? "initializing" : "ready";
                        detail = task.CompletedResult().Exited ? (task.CompletedResult().ExitRecord is { } died ? (died.Unexpected ? "Stopped unexpectedly: " : "Stopped: ") + died.Reason : "The server exited; its exit status is still being read.") + " Use Start / Retry to restart." : task.CompletedResult().Status;
                        if (!task.CompletedResult().Exited)
                        {
                            // The row is built from memory; the log file is read on a pool thread and shows on the next listing.
                            task.CompletedResult().RefreshImportSoon();
                            if (task.CompletedResult().ImportFailureText.Length > 0) detail = LanguageSession.ImportNote("failed", task.CompletedResult().ImportFailureText) + " " + detail;
                        }
                    }
                    else if (task.IsFaulted) { state = task.Exception!.GetBaseException() is LanguageTermsRequiredException ? "requiresAcceptance" : "error"; detail = task.Exception!.GetBaseException().Message; }
                    else if (task.IsCanceled) { state = "stopped"; detail = "Startup was canceled."; }
                }
            }
            if (NotInUse(workspace, catalogServer) is { } unused) { state = "error"; detail = $"Not in use: {unused} The servers it replaces answer instead. Use Retry to try it again."; }
            if (Replacing(workspace) is { } replacing && replacing.Spec.Replaces.Contains(id)) { state = "disabled"; detail = $"{Name(replacing)} is selected for {Languages(replacing)}. Existing provider settings are preserved."; }
            if (!enabled()) { state = "disabled"; detail = "Language services are disabled on this host. Workspace settings are preserved."; }
            var exit = exits.Get(workspace, id);
            // An exited session whose own record is not set yet is still recording it: the row says so and shows no exit until then.
            if (entries.TryGetValue(key, out var running) && running.Session.IsValueCreated && running.Session.Value is { IsCompletedSuccessfully: true } finished)
                exit = finished.CompletedResult().ExitRecord is { } live ? exit is not null && exit.Time == live.Time ? exit : live : finished.CompletedResult().Exited ? null : exit;
            if (exit is not null && state is "idle" or "stopped")
                detail = (exit.Unexpected ? "Stopped unexpectedly: " : "Last run: ") + exit.Reason + " " + detail;
            rows.Add(new(id, path, state, detail, catalogServer.Version,
                WorkspaceLanguageConfiguration.Serialize(WorkspaceLanguageConfiguration.Parse(configuration(workspace, id), id)),
                entries.GetValueOrDefault(key)?.Configuration ?? "", configuration(workspace, id) != "{}")
            {
                Exit = exit,
                Usage = usage.Get(workspace, id),
                StartedBy = entries.TryGetValue(key, out var started) ? started.StartedBy : exit?.StartedBy ?? "",
                Presentation = Present(catalogServer),
                PluginState = entries.TryGetValue(key, out var stateEntry) && stateEntry.Session.IsValueCreated && stateEntry.Session.Value is { IsCompletedSuccessfully: true } live2 && !live2.CompletedResult().Exited ? live2.CompletedResult().PluginState : "",
                Dependencies = servers.ProbeDependencies(catalogServer, workspace)
            });
        }
        return new(enabled() ? "ready" : "disabled", enabled() ? "Available language servers; detected languages are listed first." : "Language services are disabled. Workspace settings remain available.") { Servers = rows };
    }

    /// <summary>What the providing plugin asks the user interface to show (H21).</summary>
    internal static LanguageServerPresentation Present(LanguageServer server) => new(Name(server), server.Spec.Icon?.Data, server.Spec.Icon?.Format ?? "",
        [.. Enum.GetValues<LanguageServerOptionGroups>().Where(group => group != LanguageServerOptionGroups.None && server.Spec.OptionGroups.HasFlag(group))
            .Select(group => JsonNamingPolicy.CamelCase.ConvertName(group.ToString()))],
        server.Spec.Replaces, server.Spec.TermsAsync is not null, server.Spec.TermsNote, server.Spec.ReplacesLabel);

    private static string Name(LanguageServer server) => server.Spec.Name.Length > 0 ? server.Spec.Name : server.Id;

    private string Languages(LanguageServer replacing) => replacing.Spec.ReplacesLabel.Length > 0 ? replacing.Spec.ReplacesLabel
        : string.Join(" and ", replacing.Spec.Replaces.Select(id => servers.Find(id) is { } replaced ? Name(replaced) : id));

    /// <summary>The server chosen to replace others in this workspace: the host-wide choice when there is one, else the workspace's (H21).</summary>
    private LanguageServer? Replacing(string workspace)
    {
        var current = servers.Current;
        var replacing = current.Replacing;
        if (GlobalProvider?.Invoke() is { } global)
        {
            // The saved choice applies only while the plugins it needs are enabled; otherwise the first available option does.
            var effective = JavaKotlinProviderOptions.Effective(global, JavaKotlinProviderOptions.Available(current.Servers.Select(server => server.Id), replacing.Select(server => (server.Id, server.Spec.Replaces)), StandardWithAnyReplaced?.Invoke() == true));
            foreach (var server in replacing)
                if (server.Id == effective) return NotInUse(workspace, server) is null ? server : null;
            return null;
        }
        foreach (var server in replacing)
            if (WorkspaceLanguageConfiguration.Parse(configuration(workspace, server.Id), server.Id).UseForJavaAndKotlin) return NotInUse(workspace, server) is null ? server : null;
        return null;
    }

    /// <summary>Why a server that replaces others is not serving now although it is chosen: its start failed or it reports it is unavailable (no license). The servers it replaces serve meanwhile.</summary>
    private readonly ConcurrentDictionary<string, (string Reason, DateTime At)> notInUse = new();

    /// <summary>Records that a chosen replacing server is not serving, as a failed start or a missing license does; for checks.</summary>
    internal void MarkNotInUse(string workspace, string server, string reason) => notInUse[workspace + "\0" + server] = (reason, DateTime.UtcNow);

    private void ForgetNotInUse(string workspace)
    {
        foreach (var key in notInUse.Keys.Where(key => key.StartsWith(workspace + "\0", StringComparison.Ordinal)).ToArray()) notInUse.TryRemove(key, out _);
    }

    /// <summary>
    /// Only on a host with no window (the one that sets <see cref="StandardWithAnyReplaced"/>): the desktop keeps the chosen server running so its license and terms windows work.
    /// The reason a chosen replacing server does not serve, or null when it does (or nothing is known against it). A failed start, or a session that holds its answers
    /// because the server is not licensed, counts; a start that waits for the user's acceptance in the terms window does not, because that is the user's to answer.
    /// The reason is kept for a while so the replaced servers do not flap with the replacement.
    /// </summary>
    private string? NotInUse(string workspace, LanguageServer server)
    {
        if (server.Spec.Replaces.Count == 0 || StandardWithAnyReplaced?.Invoke() != true) return null;
        var key = workspace + "\0" + server.Id;
        if (notInUse.TryGetValue(key, out var known))
        {
            if (DateTime.UtcNow - known.At < NotInUseFor) return known.Reason;
            notInUse.TryRemove(key, out _);
        }
        if (!entries.TryGetValue(key, out var entry) || !entry.Session.IsValueCreated) return null;
        var task = entry.Session.Value;
        string? reason = null;
        if (task.IsFaulted && task.Exception!.GetBaseException() is { } error and not LanguageTermsRequiredException) reason = "it did not start: " + error.Message;
        else if (task.IsCompletedSuccessfully && task.CompletedResult().UnavailableReason is { Length: > 0 } held) reason = "it is not licensed or not ready: " + held;
        if (reason is null) return null;
        notInUse[key] = (reason, DateTime.UtcNow);
        return reason;
    }

    private static readonly TimeSpan NotInUseFor = TimeSpan.FromMinutes(5);

    /// <summary>What to tell the user when a replaced server answers because the replacement chosen for this workspace is not in use.</summary>
    private string? FallbackHint(string workspace, LanguageServer served)
    {
        foreach (var replacing in servers.Current.Replacing)
            if (replacing.Spec.Replaces.Contains(served.Id) && NotInUse(workspace, replacing) is { } why) return $"{Name(replacing)} is not in use: {why} {Name(served)} answers instead. Use retry for {replacing.Id} to try it again.";
        return null;
    }

    /// <summary>The servers that must not run beside the chosen replacement, or every replacing server when none is chosen.</summary>
    private IEnumerable<string> Competing(LanguageServer? chosen) => chosen is not null
        ? chosen.Spec.Replaces.Concat(servers.Current.Replacing.Where(server => server != chosen).Select(server => server.Id))
        : servers.Current.Replacing.Select(server => server.Id);

    private LanguageServer? Detect(string workspace, string path)
    {
        var server = servers.Detect(path);
        return server is not null && Replacing(workspace) is { } replacing && replacing.Spec.Replaces.Contains(server.Id) ? replacing : server;
    }

    /// <summary>Applies a host-wide provider choice to every workspace with sessions or drafts.</summary>
    internal async Task SwitchProviderAsync(CancellationToken token)
    {
        var workspaces = entries.Keys.Concat(drafts.Keys).Select(key => key.Split('\0')[0]).Distinct().ToArray();
        foreach (var workspace in workspaces) await SwitchProviderAsync(workspace, Replacing(workspace), token);
    }

    private async Task SwitchProviderAsync(string workspace, LanguageServer? chosen, CancellationToken token)
    {
        foreach (var id in Competing(chosen).ToArray())
        {
            var key = workspace + "\0" + id;
            if (entries.TryRemove(key, out var entry))
            {
                try { await PreserveDraftsAsync(key, entry, token); }
                finally { await StopAsync(entry, "the language provider choice changed"); }
            }
            if (!drafts.TryRemove(key, out var saved)) continue;
            foreach (var draft in saved)
            {
                var target = workspace + "\0" + (chosen?.Id ?? servers.Detect(draft.Path)!.Id);
                drafts.AddOrUpdate(target, [draft], (_, existing) => existing.Where(item => item.DocumentId != draft.DocumentId || item.Path != draft.Path).Append(draft).ToArray());
            }
        }
    }

    /// <summary>Stops the sessions of servers no enabled plugin provides any more (H21); their drafts and settings are kept.</summary>
    internal async Task CatalogChangedAsync()
    {
        var provided = servers.Servers.Select(server => server.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in entries.Keys.Where(key => !provided.Contains(key[(key.IndexOf('\0') + 1)..])).ToArray())
            if (entries.TryRemove(key, out var entry))
            {
                try { await PreserveDraftsAsync(key, entry, lifetime.Token); }
                catch (OperationCanceledException) { }
                finally { await StopAsync(entry, "its plugin was disabled"); }
            }
    }

    /// <summary>The ids of the servers that own at least one file in the workspace; scans the tree, so call it off the UI thread.</summary>
    internal IReadOnlyList<string> DetectedServers(string workspace)
        => [.. Discover(workspace).Select(path => Detect(workspace, path)).OfType<LanguageServer>().Select(server => server.Id).Distinct()];

    private static readonly TimeSpan CensusLifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (DateTime Time, string[] Files)> censuses = new();

    /// <summary>How many times the inventory walked the workspace tree (the cached census was missing or older than 30 s).</summary>
    internal int CensusWalks;

    /// <summary>How many tool probes searched the machine for this service's listings.</summary>
    internal int ServerProbeRuns => servers.ProbeRuns;

    /// <summary>The inventory's discovery, reused for 30 s so the pane's poll does no filesystem walk in steady state.</summary>
    private string[] CachedDiscovery(string workspace)
    {
        if (censuses.TryGetValue(workspace, out var cached) && DateTime.UtcNow - cached.Time < CensusLifetime) return cached.Files;
        Interlocked.Increment(ref CensusWalks);
        var files = Discover(workspace).ToArray();
        censuses[workspace] = (DateTime.UtcNow, files);
        return files;
    }

    private IEnumerable<string> Discover(string workspace)
    {
        var seen = new HashSet<string>();
        foreach (var (file, server) in Census(workspace))
            if (seen.Add(server.Id)) yield return file;
    }

    /// <summary>
    /// The agent instructions' view of the workspace's languages (H20): the same bounded census as detection, counting every
    /// file per server (with a chosen replacement standing in for the servers it replaces). Scans the tree, so call it off the UI thread.
    /// </summary>
    internal ProjectLanguageProfile LanguageProfile(string workspace, CancellationToken token = default)
        => ProjectLanguages.Profile(workspace, Census(workspace).Select(item => (item.Path, (Detect(workspace, item.Path) ?? item.Server).Id)), token);

    /// <summary>Every file of the bounded tree walk with the server that owns it, as workspace-relative paths.</summary>
    private IEnumerable<(string Path, LanguageServer Server)> Census(string workspace)
    {
        var queue = new Queue<string>(); queue.Enqueue(workspace);
        var visited = 0;
        var scan = CodeIntelligenceLog.Begin("host.inventory-scan", ("workspace", workspace));
        try
        {
            while (queue.Count > 0 && visited++ < 5000)
            {
                var directory = queue.Dequeue();
                foreach (var file in Directory.EnumerateFiles(directory))
                    if (servers.Detect(file) is { } server) yield return (Path.GetRelativePath(workspace, file), server);
                foreach (var child in Directory.EnumerateDirectories(directory))
                    if (Path.GetFileName(child) is not (".git" or ".tools" or ".bench" or "node_modules" or "bin" or "obj" or "target" or ".venv" or "vendor" or ".gradle" or ".dart_tool")
                        && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) queue.Enqueue(child);
            }
        }
        finally { scan.Succeed("ok", ("directories", visited)); }
    }

    internal async Task SuspendAsync()
    {
        KeyValuePair<string, Entry>[] sessions;
        lock (startGate)
        {
            sessions = entries.ToArray();
            foreach (var pair in sessions) entries.TryRemove(pair);
        }
        await Task.WhenAll(sessions.Select(async pair =>
        {
            try { await PreserveDraftsAsync(pair.Key, pair.Value, CancellationToken.None); }
            finally { await StopAsync(pair.Value, "the workspace's language services were suspended"); }
        }));
    }

    /// <summary>Samples each running server's memory for the limits and its exit record.</summary>
    internal void SampleMemory()
    {
        foreach (var entry in entries.Values)
            if (entry.Session.IsValueCreated && entry.Session.Value is { IsCompletedSuccessfully: true } running) running.CompletedResult().SampleMemory();
    }

    public async ValueTask CloseWorkspaceAsync(string workspace)
    {
        // Disposal waits for this removal, tail included: it rewrites the exit and usage files after the servers stop.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        closing[done.Task] = 0;
        try { await CloseCoreAsync(workspace); }
        finally { done.SetResult(); closing.TryRemove(done.Task, out _); }
    }

    private async ValueTask CloseCoreAsync(string workspace)
    {
        projectRoots.TryRemove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)), out _);
        foreach (var key in logs.Keys) if (key.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)) + "\0", StringComparison.Ordinal)) logs.TryRemove(key, out _);
        foreach (var key in exposed.Keys) if (key.Workspace == workspace) exposed.TryRemove(key, out _);
        foreach (var key in drafts.Keys) if (key.StartsWith(workspace + "\0", StringComparison.Ordinal)) drafts.TryRemove(key, out _);
        foreach (var (key, entry) in entries)
            if (key.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)) + "\0", StringComparison.Ordinal) && entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
                await StopAsync(entry, "workspace removed");
        exits.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)));
        usage.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)));
    }

    private async Task PreserveDraftsAsync(string key, Entry entry, CancellationToken token)
    {
        if (entry.Session.IsValueCreated && entry.Session.Value is { IsCompletedSuccessfully: true } task)
            drafts[key] = await (await task).DraftsAsync(token);
    }

    private async Task StopAsync(Entry entry, string reason)
    {
        // A second stop waits for the first: an entry already removed from the map is still stopping, and callers must not return before its exit record is written.
        stopping[entry] = 0;
        CodeIntelligenceLog.Info("host.server-stop", ("workspace", entry.Workspace), ("server", entry.ServerId), ("startedBy", entry.StartedBy), ("reason", reason));
        if (Interlocked.Exchange(ref entry.Stopped, 1) != 0) { await entry.StopDone.Task; stopping.TryRemove(entry, out _); return; }
        try
        {
            Volatile.Write(ref entry.HoldsSlot, false);
            Pulse();
            entry.Stop.Cancel();
            try
            {
                if (entry.Session.IsValueCreated)
                {
                    var session = await entry.Session.Value;
                    session.Terminate(reason);
                    await session.DisposeAsync();
                }
            }
            catch (Exception) { }
            entry.Stop.Dispose();
        }
        finally { stopping.TryRemove(entry, out _); entry.StopDone.TrySetResult(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); await sampler.DisposeAsync();
        foreach (var entry in entries.Values) await StopAsync(entry, "the host is shutting down");
        // Stops started earlier (workspace removal, restarts, catalog changes) removed their entries first and may still be writing exit records.
        while (!stopping.IsEmpty || !closing.IsEmpty) await Task.WhenAll(stopping.Keys.Select(entry => entry.StopDone.Task).Concat(closing.Keys));
        entries.Clear(); logs.Clear(); lifetime.Dispose();
    }
}