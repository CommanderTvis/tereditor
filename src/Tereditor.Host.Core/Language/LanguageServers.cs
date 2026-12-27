using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core.Language;

/// <summary>The host's view of one provider's server (H21): the spec a plugin registered, with the shapes the host code reads.</summary>
internal sealed record LanguageServer(LanguageServerSpec Spec)
{
    internal string Id => Spec.Id;
    internal string Version => Spec.Version;
    internal string Executable => Spec.Executable;
    internal string[] Arguments { get; } = [.. Spec.Arguments];
    internal IReadOnlyList<string> Extensions => Spec.Extensions;
    internal string Package => Spec.NpmPackages;
    internal string Implementation => Spec.Implementation;
}

/// <summary>
/// One immutable view of the language server catalog (H21): the servers in roster order with lookups by id, extension and
/// file name, each keeping the first server in roster order, as the linear scans they replace did.
/// </summary>
internal sealed class LanguageServerCatalog
{
    private readonly Dictionary<string, LanguageServer> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LanguageServer> byExtension = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LanguageServer> byFileName = new(StringComparer.Ordinal);

    internal LanguageServerCatalog(IReadOnlyList<LanguageServerSpec> specs, LanguageServer[] servers)
    {
        Specs = specs;
        Servers = servers;
        var replacing = new List<LanguageServer>();
        foreach (var server in servers)
        {
            byId.TryAdd(server.Id, server);
            foreach (var extension in server.Extensions) byExtension.TryAdd(extension, server);
            foreach (var name in server.Spec.FileNames) byFileName.TryAdd(name, server);
            if (server.Spec.Replaces.Count > 0) replacing.Add(server);
        }
        Replacing = [.. replacing];
    }

    internal IReadOnlyList<LanguageServerSpec> Specs { get; }
    internal IReadOnlyList<LanguageServer> Servers { get; }
    /// <summary>The servers that can replace others, in roster order.</summary>
    internal IReadOnlyList<LanguageServer> Replacing { get; }

    internal LanguageServer? Find(string id) => byId.GetValueOrDefault(id);

    /// <summary>The first server in roster order listing the path's extension, else its file name; looked up without allocating.</summary>
    internal LanguageServer? Detect(string path) =>
        byExtension.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(Path.GetExtension(path.AsSpan()), out var server) ? server
            : byFileName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(Path.GetFileName(path.AsSpan()), out server) ? server : null;
}

internal sealed partial class LanguageServers(string directory, Func<string>? configuration = null, HttpClient? managedDownloads = null,
    Func<IReadOnlyList<LanguageServerSpec>>? catalog = null)
{
    internal string DirectoryPath => directory;

    internal string Storage => directory;
    internal LanguageServerOptions? Options(string id)
    {
        var settings = configuration?.Invoke();
        return string.IsNullOrWhiteSpace(settings) ? null :
            JsonSerializer.Deserialize(settings, HostJson.Web.Info<Dictionary<string, LanguageServerOptions>>())?.GetValueOrDefault(id);
    }

    private static readonly ConditionalWeakTable<LanguageServerSpec, LanguageServer> Views = new();
    private static readonly Lazy<LanguageServerCatalog> Builtin = new(() => Snapshot(Plugins.BuiltinPlugins.LanguageServers.Select(plugin => plugin.Spec).ToArray()));

    /// <summary>The servers the builtin plugins provide, whether or not they are enabled; a host without a plugin runtime serves these.</summary>
    internal static IReadOnlyList<LanguageServer> Catalog => Builtin.Value.Servers;

    /// <summary>The builtin servers' specs, built once.</summary>
    internal static IReadOnlyList<LanguageServerSpec> BuiltinSpecs => Builtin.Value.Specs;

    private static readonly ConcurrentDictionary<string, LanguageServer> Seen = new(StringComparer.Ordinal);

    // The last snapshot built, keyed by the spec list it was built from: the plugin runtime hands out the same list until its roster changes.
    private static LanguageServerCatalog? last;
    private static long rebuilds;

    /// <summary>How many catalog snapshots this process has built, for checks.</summary>
    internal static long Rebuilds => Interlocked.Read(ref rebuilds);

    /// <summary>The immutable catalog of these specs: reused while the same list is passed, rebuilt when it changes.</summary>
    internal static LanguageServerCatalog Snapshot(IReadOnlyList<LanguageServerSpec> specs)
    {
        var current = Volatile.Read(ref last);
        if (current is not null && ReferenceEquals(current.Specs, specs)) return current;
        if (Builtin.IsValueCreated && ReferenceEquals(Builtin.Value.Specs, specs)) return Builtin.Value;
        var wrapped = new LanguageServer[specs.Count];
        for (var i = 0; i < wrapped.Length; i++)
        {
            var spec = specs[i];
            wrapped[i] = Seen[spec.Id] = Views.GetValue(spec, item => new LanguageServer(item));
        }
        var built = new LanguageServerCatalog(specs, wrapped);
        Interlocked.Increment(ref rebuilds);
        Volatile.Write(ref last, built);
        return built;
    }

    internal static IReadOnlyList<LanguageServer> Wrap(IReadOnlyList<LanguageServerSpec> specs) => Snapshot(specs).Servers;

    /// <summary>
    /// A server this process knows: a builtin one, or one any plugin has provided. Saved settings and project files name
    /// servers this way, so they stay valid while the providing plugin is disabled.
    /// </summary>
    internal static LanguageServer? Known(string id) => Builtin.Value.Find(id) ?? Seen.GetValueOrDefault(id);

    /// <summary>The catalog enabled plugins provide now, in roster order.</summary>
    internal LanguageServerCatalog Current => catalog is null ? Builtin.Value : Snapshot(catalog());

    /// <summary>The servers enabled plugins provide now, in roster order.</summary>
    internal IReadOnlyList<LanguageServer> Servers => Current.Servers;

    internal LanguageServer? Find(string id) => Current.Find(id);

    internal LanguageServer? Detect(string path) => Current.Detect(path);

    /// <summary>Reads a server's terms text from its installation, downloading the pinned archive first when <paramref name="prepare"/> is set. Executes nothing.</summary>
    internal Task<LanguageServerTerms> ReadTermsAsync(LanguageServer server, string workspace, bool prepare, CancellationToken token) =>
        (server.Spec.TermsAsync ?? throw new InvalidOperationException("This server has no terms."))(new Installation(this, server, workspace, ""), prepare, token);

    /// <summary>The grant a host with no window holds for a server's pinned terms, or null; the desktop never sets it.</summary>
    internal Func<LanguageServer, LanguageConsent.Grant?>? Consent { get; set; }

    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly ConcurrentDictionary<string, SemaphoreSlim> installations = new();
    private readonly HttpClient managedHttp = managedDownloads ?? ArtifactInstaller.CreateClient();

    internal static string LanguageId(string path, LanguageServer server) => server.Spec.LanguageId(path) ?? server.Id;

    /// <param name="sessionDirectory">The launch's own directory, or <see langword="null"/> for a fresh one.</param>
    internal async Task<ProcessStartInfo> ProvisionAsync(LanguageServer server, string workspace, CancellationToken token, WorkspaceLanguageOptions? options = null, string? sessionDirectory = null)
    {
        var installation = new Installation(this, server, workspace, options?.InstallationPath ?? "", sessionDirectory);
        if (server.Spec.TermsAsync is { } terms)
        {
            // A server with terms is the provider's to install and launch, and starts only once these exact terms were accepted.
            LanguageServerTerms? reviewed = null;
            try { reviewed = await terms(installation, false, token); }
            catch (IOException) { }
            if (reviewed is null || !LanguageTerms.Accepted(directory, server.Id, reviewed))
            {
                // A host with no window may hold a grant for the pinned terms text (LanguageConsent), given before the download: the provider installs the pinned
                // archive, and the terms inside must be exactly the ones the grant names before the installation counts as accepted.
                if (Consent?.Invoke(server) is not { } grant) throw new LanguageTermsRequiredException(server);
                reviewed = await terms(installation, true, token);
                if (!string.Equals(reviewed.TextSha256, grant.TextSha256, StringComparison.Ordinal)) throw new LanguageTermsRequiredException(server);
                await LanguageTerms.WriteAsync(directory, server.Id, reviewed, grant.Answers, token);
            }
            installation.AcceptedTerms = reviewed with { Answers = LanguageTerms.AnswersFor(directory, server.Id, reviewed) };
            // Overrides cannot replace the acknowledged launcher or its mandatory protocol arguments.
            if (!server.Spec.AllowsOverride && Options(server.Id) is { Command.Length: > 0 })
                throw new IOException(NoOverride(server));
        }
        var start = await ProvisionCoreAsync(server, installation, token);
        ConfigureCaches(start, server, workspace);
        return start;
    }

    private static string NoOverride(LanguageServer server) => $"Use the {server.Id} workspace installation directory instead of an executable override.";

    /// <summary>Lets the provider adjust any launch, managed, PATH or override: cache variables, a state directory argument.</summary>
    internal void ConfigureCaches(ProcessStartInfo start, LanguageServer server, string workspace)
    {
        var installation = new Installation(this, server, workspace);
        Directory.CreateDirectory(installation.ServerCache);
        server.Spec.ConfigureLaunch(installation, new() { Arguments = start.ArgumentList, Environment = start.Environment });
        ProvideJdk(start, server, workspace);
    }

    /// <summary>
    /// A server that needs a JDK and found none of the user's (no path set, no suitable JAVA_HOME or PATH program) runs on the Temurin JDK the Runtimes for tooling plugin downloaded:
    /// <c>JAVA_HOME</c> names it and its <c>bin</c> leads PATH, so a launcher script finds it too. A JDK the user chose is never replaced, and this is never the project's JDK.
    /// </summary>
    private void ProvideJdk(ProcessStartInfo start, LanguageServer server, string workspace)
    {
        if (server.Spec.Dependencies.FirstOrDefault(item => item.Executable == "java") is not { } dependency) return;
        if (ProbeTool("java", workspace, dependency.HomeVariable, fresh: true, minimumMajor: dependency.MinimumMajor) is not { State: "found", Source: "managed" } probe) return;
        var bin = Path.GetDirectoryName(probe.Path)!;
        start.Environment["JAVA_HOME"] = Path.GetDirectoryName(bin);
        start.Environment["PATH"] = bin + Path.PathSeparator + (start.Environment.TryGetValue("PATH", out var path) ? path : "");
    }

    private async Task<ProcessStartInfo> ProvisionCoreAsync(LanguageServer server, Installation installation, CancellationToken token)
    {
        var spec = server.Spec;
        var workspace = installation.Workspace;
        var root = installation.Root;
        Directory.CreateDirectory(installation.WorkspaceState);
        LogFiles.RotateAll(installation.WorkspaceState);
        Directory.CreateDirectory(installation.SharedCache);
        var custom = CustomOptions(server.Id);
        if (spec.TermsAsync is not null && spec.LaunchAsync is { } own) return Start(await own(installation, token));
        if (!string.IsNullOrWhiteSpace(custom?.Command) && spec.AllowsOverride)
        {
            var explicitPath = ExplicitExecutable(custom.Command, workspace);
            return Start(explicitPath, custom.Arguments ?? server.Arguments);
        }
        if (spec.Pinning == LanguageServerPinning.None || custom?.AllowPath == true && spec.PathCapable)
        {
            if (custom?.AllowPath != true)
                throw new IOException($"{server.Id} needs an installation: tereditor has no managed installation for it. Install the {server.Id} SDK and allow PATH for this server in Settings > Code Intelligence, then Retry.");
            var rejected = new List<string>();
            var installed = await FindAllowedAsync(server, installation, rejected, token);
            return Start(installed ?? throw new IOException($"PATH is allowed for {server.Id} but no usable {server.Executable} was found on it." + (rejected.Count > 0 ? " " + rejected[0] : "")), server.Arguments);
        }
        await EnsureRuntimesAsync(server, workspace, token);
        RequireDependencies(server, workspace);
        var gate = installations.GetOrAdd(root, _ => new(1));
        await gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(root)!);
            // File sharing also serializes provisioning by separate host processes.
            await using var lease = await InstallationLock(root + ".lock", token);
            if (spec.Pinning == LanguageServerPinning.Archive)
            {
                var artifact = ManagedArtifacts.Find(server, installation.Platform)
                    ?? throw new IOException($"{server.Id} needs an installation: there is no verified managed artifact for {installation.Platform}. Allow PATH for this server in Settings > Code Intelligence, or configure an executable.");
                await ArtifactInstaller.InstallAsync(artifact, root, managedHttp, token);
            }
            else
            {
                Directory.CreateDirectory(root);
                if (!File.Exists(Path.Combine(root, ".ready")) || !spec.Installed(root))
                {
                    if (spec.Pinning == LanguageServerPinning.Lockfile)
                    {
                        // The embedded lockfile pins every package by version and integrity hash; npm ci refuses anything else.
                        var lockfile = ManagedArtifacts.Lock(server) ?? throw new IOException($"{server.Id} has no embedded package-lock.json; it will not be installed.");
                        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), ManagedArtifacts.Lock(server, "package.json") ?? throw new IOException($"{server.Id} has no embedded package.json; it will not be installed."), token);
                        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), lockfile, token);
                        // Bun checks every tarball against the integrity hash of the same lockfile and refuses a mismatch.
                        await RunAsync(spec.Runtime == "bun"
                            ? BunStart(server, workspace, ["install", "--frozen-lockfile", "--ignore-scripts", "--no-progress", "--registry", "https://registry.npmjs.org/"])
                            : Start(RequireTool(server, "npm", workspace), ["ci", "--prefix", root, "--no-audit", "--no-fund", "--ignore-scripts", "--registry", "https://registry.npmjs.org/"]), root, token);
                    }
                    else if (spec.InstallAsync is { } install)
                    {
                        var installLog = CodeIntelligenceLog.Begin("host.server-install", ("server", server.Id), ("version", server.Version), ("root", root));
                        try { await install(installation, token); installLog.Succeed(); }
                        catch (Exception error) { installLog.Fail(error); throw; }
                    }
                    await File.WriteAllTextAsync(Path.Combine(root, ".ready"), server.Version, token);
                }
            }
        }
        finally { gate.Release(); }

        if (spec.LaunchAsync is { } launch) return Start(await launch(installation, token));
        if (server.Package.Length > 0)
        {
            var packageRoot = Path.Combine(root, "node_modules");
            var package = server.Package.Split(' ')[0].Split('@')[0];
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(packageRoot, package, "package.json"), token));
            var bin = manifest.RootElement.GetProperty("bin");
            var file = bin.ValueKind == JsonValueKind.String ? bin.GetString()! : bin.GetProperty(server.Executable).GetString()!;
            var entry = Path.Combine(packageRoot, package, file);
            return spec.Runtime == "bun" ? BunStart(server, workspace, ["--no-install", entry, .. server.Arguments]) : Start(RequireTool(server, "node", workspace), [entry, .. server.Arguments]);
        }
        return Start(installation.FindInstalled(InstalledName(server)), server.Arguments);
    }

    /// <summary>The program a server with PATH allowed runs: one on PATH that its provider accepts, else the provider's fallback. A start and Settings both ask here, so they name the same one.</summary>
    private static async Task<string?> FindAllowedAsync(LanguageServer server, Installation installation, List<string> rejected, CancellationToken token)
    {
        var workspace = installation.Workspace;
        if (LanguageExecutables.FindOnPath(server.Executable, workspace, rejected) is { } installed && server.Spec.AcceptsPathExecutable(installed, workspace)) return installed;
        return server.Spec.FindFallbackAsync is { } fallback && await fallback(installation, token) is { Length: > 0 } found && LanguageExecutables.Reject(found, workspace) is null ? found : null;
    }

    /// <summary>
    /// Bun with the server's arguments. Bun reads <c>bunfig.toml</c> (it can preload scripts) and <c>.env</c> from the working directory, and so does every Bun it
    /// starts: <c>BUN_OPTIONS</c> points all of them at an empty config and turns off .env, so a workspace cannot run code through them.
    /// Its home and package cache stay in the managed cache.
    /// </summary>
    private ProcessStartInfo BunStart(LanguageServer server, string workspace, string[] arguments)
    {
        var start = Start(RequireTool(server, "bun", workspace), arguments);
        var cache = ManagedRuntimes.CacheRoot(directory);
        var config = Path.Combine(cache, "bun-home", "empty-bunfig.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        if (!File.Exists(config)) File.WriteAllText(config, "");
        start.Environment["BUN_INSTALL"] = Path.Combine(cache, "bun-home");
        start.Environment["BUN_OPTIONS"] = ManagedRuntimes.BunOptions(config);
        start.Environment["DO_NOT_TRACK"] = "1";
        return start;
    }

    /// <summary>A fresh per-launch directory inside the server's workspace state.</summary>
    internal string SessionDirectory(LanguageServer server, string workspace) =>
        Path.Combine(directory, "workspaces", Key(workspace), server.Id, Key(Guid.NewGuid().ToString("N")));

    /// <summary>The installation a provider's terms review reads for a workspace.</summary>
    internal ILanguageServerInstallation InstallationFor(LanguageServer server, string workspace, string installationPath) => new Installation(this, server, workspace, installationPath);

    /// <summary>The executable's file name inside a managed installation.</summary>
    internal static string InstalledName(LanguageServer server) => server.Spec.InstalledExecutable.Length > 0 ? server.Spec.InstalledExecutable : server.Executable;

    /// <summary>What the host lends a provider for one server and workspace (H21).</summary>
    private sealed class Installation(LanguageServers owner, LanguageServer server, string workspace, string installationPath = "", string? sessionDirectory = null) : ILanguageServerInstallation
    {
        public string InstallationPath => installationPath;
        public string SessionDirectory => sessionDirectory ??= owner.SessionDirectory(server, workspace);
        public LanguageServerTerms? AcceptedTerms { get; set; }
        public HttpClient Http => LanguageServers.Http;
        public string Root { get; } = Path.Combine(owner.DirectoryPath, "servers", server.Id, ManagedArtifacts.Directory(server, ManagedArtifacts.Platform()));
        public string Workspace => workspace;
        public string WorkspaceState { get; } = Path.Combine(owner.DirectoryPath, "workspaces", Key(workspace), server.Id);
        public string SharedCache { get; } = Path.Combine(owner.DirectoryPath, "cache");
        public string ServerCache { get; } = Path.Combine(owner.DirectoryPath, "cache", server.Id, server.Version);
        public string Platform { get; } = ManagedArtifacts.Platform();
        public string? FindTool(string executable) => owner.FindTool(server, executable, workspace);
        public string RequireTool(string executable) => owner.RequireTool(server, executable, workspace);
        public string? FindDotnet() => owner.FindTool(server, "dotnet", workspace);
        public IReadOnlyDictionary<string, string>? ManagedEnvironment => owner.ManagedEnvironment(workspace);

        public string FindInstalled(string name)
        {
            var executable = Directory.GetFiles(Root, name + (OperatingSystem.IsWindows() ? ".exe" : ""), SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new IOException($"{server.Id} installation has no {name}. Remove {Root} and Retry.");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute);
            return executable;
        }

        public Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellationToken = default)
        {
            var start = Start(executable, [.. arguments]);
            Apply(start, owner.ManagedEnvironment(workspace)?.ToDictionary(item => item.Key, item => (string?)item.Value));
            Apply(start, environment);
            return LanguageServers.RunAsync(start, workingDirectory, cancellationToken);
        }

        public Task FetchNuGetAsync(LanguageServerNuGetPackage package, string feed, CancellationToken cancellationToken = default) =>
            ArtifactInstaller.FetchNuGetAsync(owner.managedHttp, package, feed, cancellationToken);
    }

    private static ProcessStartInfo Start(LanguageServerLaunch launch)
    {
        var start = Start(launch.Executable, [.. launch.Arguments]);
        Apply(start, launch.Environment);
        return start;
    }

    private static void Apply(ProcessStartInfo start, IReadOnlyDictionary<string, string?>? environment)
    {
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
    }

    /// <summary>Whether the process is a general runtime whose first arguments choose the program, so configured arguments must never replace them.</summary>
    internal static bool HostsRuntime(LanguageServer server) => server.Spec.HostsRuntime;

    internal static string Key(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
    internal static ProcessStartInfo Start(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>The user's own executable override from host state: a bare name is searched on the hardened PATH, a path is used as given; both are refused inside the workspace.</summary>
    internal static string ExplicitExecutable(string command, string workspace)
    {
        var resolved = command.IndexOfAny(['/', '\\']) < 0 ? LanguageExecutables.FindOnPath(command, workspace) : command;
        if (resolved is null) throw new IOException($"The executable override '{command}' was not found on PATH (empty, relative and workspace entries are ignored).");
        return LanguageExecutables.Reject(resolved, workspace) is { } problem ? throw new IOException("Executable override refused: " + problem) : resolved;
    }

    /// <summary>The host's choices for one server: host state, or the legacy <c>servers.json</c> file beside the installations.</summary>
    internal LanguageServerOptions? CustomOptions(string id)
    {
        if (Options(id) is { } stored) return stored;
        var config = Path.Combine(directory, "servers.json");
        if (!File.Exists(config)) return null;
        using var json = JsonDocument.Parse(File.ReadAllText(config));
        return json.RootElement.TryGetProperty(id, out var entry) ? entry.Deserialize(HostJson.Web.Info<LanguageServerOptions>()) : null;
    }

    internal static async Task<FileStream> InstallationLock(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(100, token); }
        }
    }

    internal static async Task<string> RunAsync(ProcessStartInfo start, string root, CancellationToken token)
    {
        start.WorkingDirectory = root; start.UseShellExecute = false;
        start.RedirectStandardOutput = start.RedirectStandardError = true; start.CreateNoWindow = true;
        var command = Path.GetFileName(start.FileName) + " " + string.Join(' ', start.ArgumentList);
        var began = Stopwatch.GetTimestamp();
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {start.FileName}.");
        using var stop = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var result = await output; var problem = await error;
        CodeIntelligenceLog.Info("host.install-command", ("command", command), ("exitCode", process.ExitCode), ("durationMs", (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds),
            ("lastOutput", Tail(process.ExitCode == 0 ? result : problem)));
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(start.FileName)} failed: {problem[..Math.Min(problem.Length, 3000)]}");
        return result;
    }

    private static string Tail(string text) => text.Trim() is { Length: > 400 } trimmed ? trimmed[^400..] : text.Trim();
}