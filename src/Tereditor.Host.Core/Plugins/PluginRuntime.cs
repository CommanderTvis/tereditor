using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core.Plugins;

/// <summary>
/// The host's plugin runtime: builtin and discovered plugins in one registry, converged on their settings by a
/// serialized reconciler, and served to clients (methods, channels, the file read), to terminals (environment,
/// prefill, MCP tools, routes) and to each other (dependencies). It runs where the host runs.
/// Nothing here loads an external assembly, which keeps the host publishable as NativeAOT: an external plugin runs in a process of its own.
/// </summary>
public sealed partial class PluginRuntime : IPluginService, IAsyncDisposable
{
    /// <summary>Why an external plugin is refused when enabled: no external plugin code runs in the host.</summary>
    internal const string ExternalUnsupported = "External plugins are not supported in this version.";

    /// <summary>Why an enabled external plugin does not run while Developer Mode is off.</summary>
    internal const string DeveloperModeOff = "Turn on Developer Mode in Settings › Plugins to run external plugins.";

    private sealed record Subscriber(string PluginId, string Channel, JsonElement? Key, string ClientKey, Channel<object?> Queue);

    private readonly Lock gate = new();
    private readonly PluginRegistry registry = new();
    private readonly List<Subscriber> subscribers = [];
    private readonly Dictionary<(string Id, string Channel), List<Action<object?>>> local = [];
    private readonly HashSet<string> validatedNamespaces = [];
    private readonly SemaphoreSlim passes = new(1, 1);
    private readonly Lock scheduling = new();
    private readonly CancellationTokenSource lifetime = new();
    private Task? running;
    private bool pending;
    private Task started = Task.CompletedTask;
    private Task watching = Task.CompletedTask;
    private int disposed;

    public PluginRuntime(PluginHostSeams seams)
    {
        Seams = seams;
        foreach (var (manifest, host) in seams.Builtins)
            registry.Add(new PluginEntry(manifest, PluginOrigin.Builtin) { Module = host });
    }

    internal PluginHostSeams Seams { get; }

    /// <summary>
    /// Wires the runtime into the host's seams, discovers external plugins and runs the first reconcile in the
    /// background. Calls made before it finishes wait for it.
    /// </summary>
    public Task Start()
    {
        Seams.State.PluginNamespaceValidator = ValidateNamespace;
        Seams.State.PluginDependents = Cascade;
        Seams.State.PluginGrantSource = GrantFor;
        Seams.State.LanguageServerSource = LanguageServerSpecs;
        Seams.State.RuntimesEnabled = () => RuntimesAllowed();
        Seams.State.RuntimeConsentRequired = RuntimeConsentRequiredAsync;
        Seams.State.RuntimePin = RuntimePin;
        if (Seams.Terminals is { } terminals)
        {
            terminals.EnvironmentContributor = Environment;
            terminals.EnvironmentPreparer = PrepareEnvironment;
            terminals.Lifecycle = OnTerminal;
            terminals.RevivePrefill = Prefill;
            terminals.ReviveGate = OfferResume;
            terminals.SessionClosed = OnSessionClosed;
        }
        Seams.State.ResumeAnswered += OnResumeAnswered;
        // The runner's .NET runtime is looked for once, here, so the first pass waits less for it.
        if (Seams.Isolation is { } isolation) _ = Task.Run(isolation.Runtime);
        // Nothing is ended at start-up: strays an earlier instance left are only logged, and offered when their session is resumed.
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var (file, pid) in Seams.State.AgentSessions.StrayCandidates())
                    Seams.Log("plugins", "warning", $"Process {pid} still has the agent session of the stale lock {Path.GetFileName(file)} open; resuming that session offers to end it.");
            }
            catch (Exception error) { Seams.Log("plugins", "warning", "Agent session sweep: " + error.Message); }
        });
        // Register and consume the initial state synchronously before activation can admit watches.
        // Starting this on the pool can miss a close/disable that becomes its first snapshot.
        Seams.State.WorkspaceRemoved += ReleaseWorkspaceWatch;
        watching = WatchStateAsync();
        started = Task.Run(async () =>
        {
            await passes.WaitAsync();
            try { Discover(); }
            finally { passes.Release(); }
            await Schedule();
        });
        return started;
    }

    public Task Started => started;

    private void Publish()
    {
        Seams.State.PublishPlugins(Roster());
        Seams.State.LanguageServersChanged();
        NotifyLanguage(catalog: true);
    }

    private void NotifyLanguage(bool catalog)
    {
        foreach (var (entry, tables) in Active())
            foreach (var observer in tables.LanguageObservers) Guard(entry.Id, () => observer(catalog));
    }

    internal void NotifyTools()
    {
        foreach (var (entry, tables) in Active())
            foreach (var observer in tables.ToolObservers) Guard(entry.Id, observer);
    }

    private IReadOnlyList<PluginRosterEntry> Roster()
    {
        var settings = Seams.State.Current.PluginSettings;
        lock (gate)
            return registry.All.Select(entry =>
            {
                var row = entry.Roster();
                if (row.Permissions.Count > 0) row = row with { Ungranted = Ungranted(entry) };
                return row is { Status: PluginStatus.Disabled, Reason: null } && settings.TryGetValue(entry.Id, out var space) && PluginSuspension.Mark(space) is { } cause
                    ? row with { Reason = "requires " + (registry.Get(cause)?.Manifest.Label is { Length: > 0 } label ? label : cause) }
                    : row;
            }).ToArray();
    }

    // The dependents a switch-off takes down, nearest first, each with the dependency that was on and is now going off
    // (null when the dependent was not on, so there is nothing to remember).
    private IReadOnlyList<(string Id, string? Cause)> Cascade(string id, IReadOnlyDictionary<string, JsonElement> settings)
    {
        lock (gate)
        {
            var down = new HashSet<string>();
            if (registry.Get(id) is { } root && Enabled(root, settings, Seams.Kind)) down.Add(id);
            var result = new List<(string, string?)>();
            foreach (var dependent in registry.Dependents(id))
            {
                var entry = registry.Get(dependent);
                string? cause = null;
                if (entry is not null && Enabled(entry, settings, Seams.Kind) &&
                    entry.Manifest.DependsOn.Select(dependency => dependency.Id).FirstOrDefault(down.Contains) is { } found)
                {
                    cause = found;
                    down.Add(dependent);
                }
                result.Add((dependent, cause));
            }
            return result;
        }
    }

    // Suspension: a dependent switched off by its dependency's switch-off comes back with it.
    private void Suspend(HostState? previous, HostState state)
    {
        IReadOnlyList<string> order;
        Dictionary<string, string[]> dependencies;
        Dictionary<string, bool> before = [], now = [];
        Dictionary<string, string?> marks = [];
        lock (gate)
        {
            order = registry.TopologicalOrder().Order.Select(entry => entry.Id).ToArray();
            dependencies = registry.All.ToDictionary(entry => entry.Id, entry => entry.Manifest.DependsOn.Select(dependency => dependency.Id).ToArray());
            foreach (var entry in registry.All)
            {
                before[entry.Id] = Enabled(entry, (previous ?? state).PluginSettings, Seams.Kind);
                now[entry.Id] = Enabled(entry, state.PluginSettings, Seams.Kind);
                marks[entry.Id] = state.PluginSettings.TryGetValue(entry.Id, out var space) ? PluginSuspension.Mark(space) : null;
            }
        }
        foreach (var change in PluginSuspension.Plan(order, dependencies, before, now, marks))
            Rewrite(change);
    }

    private void Rewrite(SuspensionChange change)
    {
        // Planned from a snapshot, so applied only while the stored mark is still what the plan saw: a switch made since wins.
        Seams.State.UpdatePluginSettings(change.Id, space => (PluginSuspension.Mark(space) is not null) == (change.SuspendedBy is null) ? PluginSuspension.Apply(space, change) : null);
    }

    internal void Log(string scope, string level, string message, IReadOnlyDictionary<string, string>? fields)
    {
        if (fields is not null) message += " " + PluginJson.Serialize(fields);
        Seams.Log(scope, level, message);
        if (scope != "plugins") Remember(scope, $"{DateTime.Now:HH:mm:ss} [{level}] {message}");
    }

    // The latest lines of each plugin's log, which Settings › Plugins shows; the full log goes where Seams.Log writes.
    private const int LogLines = 200;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Queue<string>> logs = new(StringComparer.Ordinal);

    private void Remember(string id, string line)
    {
        var lines = logs.GetOrAdd(id, _ => new Queue<string>());
        lock (lines)
        {
            lines.Enqueue(line.Length > 2000 ? line[..2000] + "…" : line);
            while (lines.Count > LogLines) lines.Dequeue();
        }
    }

    public ValueTask<IReadOnlyList<string>> LogAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!logs.TryGetValue(id, out var lines)) return ValueTask.FromResult<IReadOnlyList<string>>([]);
        lock (lines) return ValueTask.FromResult<IReadOnlyList<string>>([.. lines]);
    }

    // A plugin's callback never takes the host down with it; a throw is logged against the plugin.
    internal void Guard(string id, Action callback)
    {
        try { callback(); }
        catch (Exception error) { Log(id, "error", "a callback threw: " + error.Message, null); }
    }

    internal bool IsLive(PluginEntry entry, ActivationTables tables)
    {
        lock (gate) return ReferenceEquals(entry.Activation, tables);
    }

    private IReadOnlyList<(PluginEntry Entry, ActivationTables Tables)> Active()
    {
        lock (gate)
            return registry.All.Where(entry => entry is { State: PluginStatus.Active, Activation: not null })
                .Select(entry => (entry, entry.Activation!)).ToArray();
    }

    /// <summary>The first active provider, by plugin id, that recognizes the remote URL (H24); null for a plain remote. An empty URL names the first provider.</summary>
    public RepoHostRoute? RepoHostFor(string remoteUrl)
    {
        foreach (var (entry, tables) in Active().OrderBy(active => active.Entry.Id, StringComparer.Ordinal))
        {
            if (tables.RepoHost is not { } provider) continue;
            // An empty URL asks for the first provider, for sign-in status on a remote nobody recognizes.
            if (remoteUrl.Length == 0) return new(entry.Id, provider);
            try { if (provider.Recognizes(remoteUrl)) return new(entry.Id, provider); }
            catch (Exception error) when (error is not OperationCanceledException) { Log(entry.Id, "warn", $"its repo host failed to recognize a remote: {error.Message}", null); }
        }
        return null;
    }

    /// <summary>Hands a finished branch status to the plugins that observe them (H24).</summary>
    public void NotifyBranchStatus(BranchStatusEvent status)
    {
        foreach (var (entry, tables) in Active())
            foreach (var observer in tables.BranchStatusObservers) Guard(entry.Id, () => observer(status));
    }

    // Discovery

    private IEnumerable<string> Roots()
    {
        if (Seams.StateDirectory is { } directory) yield return Path.Combine(directory, "plugins");
        foreach (var root in Seams.State.Current.PluginPaths) yield return root;
    }

    // Startup discovery: every directory found becomes an entry, refused or not.
    private void Discover()
    {
        foreach (var found in PluginDiscovery.Discover(Roots()))
            lock (gate)
            {
                if (found.Manifest is { } manifest)
                {
                    if (registry.Get(manifest.Id) is { Origin: PluginOrigin.Builtin })
                        registry.Add(new PluginEntry(PluginRegistry.Placeholder(PluginRegistry.RefusedKey(found.Directory)), PluginOrigin.External)
                        { Directory = found.Directory, State = PluginStatus.Refused, Reason = $"plugin {manifest.Id} is already a builtin plugin" });
                    else registry.Add(new PluginEntry(manifest, PluginOrigin.External) { Directory = found.Directory });
                }
                else registry.Add(new PluginEntry(PluginRegistry.Placeholder(PluginRegistry.RefusedKey(found.Directory)), PluginOrigin.External)
                { Directory = found.Directory, State = PluginStatus.Refused, Reason = found.Refused });
            }
    }

    public async ValueTask<IReadOnlyList<PluginRosterEntry>> RescanAsync(CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        await passes.WaitAsync(cancellationToken);
        try
        {
            var discovered = PluginDiscovery.Discover(Roots());
            var directories = discovered.Select(found => found.Directory).ToHashSet();
            List<PluginEntry> gone;
            lock (gate) gone = registry.All.Where(entry => entry.Origin == PluginOrigin.External && entry.Directory is { } directory && !directories.Contains(directory)).ToList();
            foreach (var entry in gone)
            {
                await DeactivateAsync(entry);
                lock (gate) registry.Remove(entry);
                if (Seams.State.Current.PluginSettings.TryGetValue(entry.Id, out var space) && PluginSuspension.Mark(space) is not null) Rewrite(new(entry.Id, false, null));
            }
            foreach (var found in discovered)
            {
                PluginEntry? existing;
                lock (gate) existing = registry.ByDirectory(found.Directory);
                if (found.Manifest is { } manifest)
                {
                    if (existing is { State: PluginStatus.Refused, Module: null } && existing.Id != manifest.Id)
                        lock (gate) registry.Remove(existing);
                    await UpsertAsync(manifest, found.Directory);
                }
                else if (existing is null || existing.Id != PluginRegistry.RefusedKey(found.Directory))
                {
                    if (existing is not null)
                    {
                        await DeactivateAsync(existing);
                        lock (gate) registry.Remove(existing);
                    }
                    lock (gate)
                        registry.Add(new PluginEntry(PluginRegistry.Placeholder(PluginRegistry.RefusedKey(found.Directory)), PluginOrigin.External)
                        { Directory = found.Directory, State = PluginStatus.Refused, Reason = found.Refused });
                }
                else lock (gate) existing.Reason = found.Refused;
            }
            // Reload: a running external plugin whose files changed (it was rebuilt) restarts with them.
            List<PluginEntry> running;
            lock (gate) running = [.. registry.All.Where(entry => entry is { Origin: PluginOrigin.External, State: PluginStatus.Active, Directory: not null, Stamp: not null })];
            foreach (var entry in running.Where(entry => Isolation.PluginFiles.Stamp(entry.Directory!) != entry.Stamp))
            {
                Log(entry.Id, "info", "its files changed; restarting it", null);
                await DeactivateAsync(entry);
            }
        }
        finally { passes.Release(); }
        await Schedule();
        Publish();
        return Roster();
    }

    // An unchanged manifest keeps its state; a changed one returns to disabled, so the next pass decides again.
    private async Task UpsertAsync(PluginManifest manifest, string directory)
    {
        PluginEntry? existing;
        lock (gate) existing = registry.Get(manifest.Id);
        if (existing is { Origin: PluginOrigin.Builtin })
        {
            lock (gate)
                registry.Add(new PluginEntry(PluginRegistry.Placeholder(PluginRegistry.RefusedKey(directory)), PluginOrigin.External)
                { Directory = directory, State = PluginStatus.Refused, Reason = $"plugin {manifest.Id} is already a builtin plugin" });
            return;
        }
        if (existing is null)
        {
            lock (gate) registry.Add(new PluginEntry(manifest, PluginOrigin.External) { Directory = directory });
            return;
        }
        var same = existing.Directory == directory && Same(existing.Manifest, manifest) && existing.State != PluginStatus.Refused;
        existing.Directory = directory;
        if (same) return;
        await DeactivateAsync(existing);
        lock (gate)
        {
            existing.Manifest = manifest;
            existing.State = PluginStatus.Disabled;
            existing.Reason = null;
            existing.PassRefused = false;
            validatedNamespaces.Remove(existing.Id);
        }
    }

    private static bool Same(PluginManifest left, PluginManifest right) =>
        PluginJson.Serialize(left) == PluginJson.Serialize(right);

    public async ValueTask<IReadOnlyList<PluginRosterEntry>> RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        PluginEntry? restart;
        lock (gate)
        {
            if (registry.Get(id) is { State: PluginStatus.Failed } entry) (entry.State, entry.Reason) = (PluginStatus.Disabled, null);
            restart = registry.Get(id) is { Origin: PluginOrigin.External, State: PluginStatus.Active } running ? running : null;
        }
        // A running external plugin restarts: its process ends and a new one starts with its files as they are now.
        if (restart is not null)
        {
            await passes.WaitAsync(cancellationToken);
            try
            {
                Log(id, "info", "restarting it", null);
                await DeactivateAsync(restart);
            }
            finally { passes.Release(); }
        }
        await Schedule();
        Publish();
        return Roster();
    }

    public async ValueTask<IReadOnlyList<PluginRosterEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        return Roster();
    }

    // Reconciler

    /// <summary>
    /// Runs one reconcile pass, coalescing overlapping callers: a caller mid-pass gets the running task, and the
    /// pending flag guarantees one more full pass before it completes.
    /// </summary>
    public Task Schedule()
    {
        lock (scheduling)
        {
            if (running is not null) { pending = true; return running; }
            return running = Task.Run(LoopAsync);
        }
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            try { await PassAsync(); }
            catch (Exception error) { Log("plugins", "error", "reconcile failed: " + error, null); }
            lock (scheduling)
            {
                if (!pending) { running = null; return; }
                pending = false;
            }
        }
    }

    private async Task PassAsync()
    {
        await passes.WaitAsync();
        try
        {
            if (Volatile.Read(ref disposed) == 0) await ReconcileAsync();
        }
        finally { passes.Release(); }
    }

    private async Task ReconcileAsync()
    {
        await FailExitedAsync();
        await RestartForAccessAsync();
        IReadOnlyList<PluginEntry> order, cycle;
        Dictionary<string, bool> desired = [];
        var settings = Seams.State.Current.PluginSettings;
        PluginEntry[] external;
        lock (gate) external = [.. registry.All.Where(entry => entry.Origin == PluginOrigin.External && Enabled(entry, settings, Seams.Kind))];
        // Looks for the runner on disk, so it runs outside the gate that UI reads take. An entry added meanwhile is asked by its activation.
        var refusals = external.ToDictionary(entry => entry, ExternalRefusal);
        lock (gate)
        {
            (order, cycle) = registry.TopologicalOrder();
            foreach (var entry in cycle.Where(entry => entry.State != PluginStatus.Refused))
                (entry.State, entry.Reason) = (PluginStatus.Refused, "part of a dependency cycle");
            foreach (var entry in order.Where(entry => entry.PassRefused))
                (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Disabled, null, false);
            foreach (var entry in order)
            {
                var wanted = Enabled(entry, settings, Seams.Kind);
                // A failed plugin waits for the user's retry or switch-off, so a crash never becomes a retry storm.
                if (entry is { State: PluginStatus.Failed } && !wanted) (entry.State, entry.Reason) = (PluginStatus.Disabled, null);
                if (entry.State is not (PluginStatus.Active or PluginStatus.Refused) &&
                    (entry.Manifest.UnavailableOn.Contains(Seams.Kind) || Seams.Kind == HostKind.Headless && entry.Manifest.Headless != HeadlessSupport.Yes))
                    (entry.State, entry.Reason) = (PluginStatus.Refused, $"plugin {entry.Id} is not available {KindName(Seams.Kind)}");
                if (entry.State == PluginStatus.Refused) { desired[entry.Id] = false; continue; }
                var blocker = entry.Manifest.DependsOn.Select(dependency => Blocker(dependency, desired)).FirstOrDefault(reason => reason is not null);
                desired[entry.Id] = wanted && blocker is null;
                if (wanted && blocker is not null && entry.State is not (PluginStatus.Active or PluginStatus.Failed))
                    (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Refused, blocker, true);
                else if (wanted && refusals.GetValueOrDefault(entry) is { } refusal)
                {
                    desired[entry.Id] = false;
                    (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Refused, refusal, true);
                }
            }
        }
        Publish();
        foreach (var entry in order)
        {
            if (Volatile.Read(ref disposed) != 0) break;
            if (!desired[entry.Id] || entry.State is PluginStatus.Active or PluginStatus.Failed or PluginStatus.Refused) continue;
            // Checked again against the live registry: a dependency can have failed earlier in this same pass.
            string? broken;
            lock (gate)
                broken = entry.Manifest.DependsOn.Select(dependency => registry.Get(dependency.Id))
                    .FirstOrDefault(dependency => dependency is not { State: PluginStatus.Active })?.Id;
            if (broken is not null)
            {
                lock (gate) (entry.State, entry.Reason) = (PluginStatus.Failed, $"dependency {broken} failed during this reconcile pass");
                Publish();
                continue;
            }
            await ActivateAsync(entry);
            Publish();
        }
        foreach (var entry in order.Reverse().Concat(cycle))
        {
            if (desired.GetValueOrDefault(entry.Id) || entry.State != PluginStatus.Active && entry.Activation is null) continue;
            await DeactivateAsync(entry, userDisabled: !Enabled(entry, settings, Seams.Kind));
            var refused = entry.Origin == PluginOrigin.External && Enabled(entry, settings, Seams.Kind) ? ExternalRefusal(entry) : null;
            lock (gate)
                if (entry.State == PluginStatus.Disabled && Enabled(entry, settings, Seams.Kind) &&
                    entry.Manifest.DependsOn.Select(dependency => Blocker(dependency, desired)).FirstOrDefault(reason => reason is not null) is { } blocker)
                    (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Refused, blocker, true);
                else if (entry.State == PluginStatus.Disabled && refused is { } refusal)
                    (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Refused, refusal, true);
            Publish();
        }
        Publish();
    }

    // Whether the Runtimes for tooling plugin may download. A host that does not run the plugin has no switch to turn it off.
    private bool RuntimesAllowed()
    {
        PluginEntry? entry;
        lock (gate) entry = registry.Get(Tereditor.Plugins.Runtimes.RuntimesPlugin.Id);
        return entry is null || Enabled(entry, Seams.State.Current.PluginSettings, Seams.Kind);
    }

    // A host with a screen asks before every runtime download. The plugin that asks starts with the others, so a request made at launch waits for them.
    private async Task<bool> RuntimeConsentRequiredAsync(CancellationToken token)
    {
        lock (gate)
            if (Seams.Kind == HostKind.Headless || registry.Get(Tereditor.Plugins.Runtimes.RuntimesPlugin.Id) is null) return false;
        await started.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        token.ThrowIfCancellationRequested();
        return true;
    }

    // The program the user pinned for bun or uv in Settings > Runtimes for tooling.
    private string RuntimePin(string executable)
    {
        // Reading the settings needs the plugin's JSON context; a host that does not load the plugin has not registered it, and creating its contract does.
        _ = Tereditor.Plugins.Runtimes.RuntimesContract.Contract;
        var settings = Settings<Tereditor.Plugins.Runtimes.RuntimesSettings>(Tereditor.Plugins.Runtimes.RuntimesPlugin.Id);
        return executable switch { "bun" => settings.BunPath, "uv" => settings.UvPath, "java" => settings.JdkPath, _ => "" };
    }

    // An explicit stored switch wins, so a builtin's changed default needs no migration.
    private static bool Enabled(PluginEntry entry, IReadOnlyDictionary<string, JsonElement> settings, HostKind kind) =>
        settings.TryGetValue(entry.Id, out var space) && space.ValueKind == JsonValueKind.Object && space.TryGetProperty("enabled", out var flag)
            ? flag.ValueKind == JsonValueKind.True
            : entry.Origin == PluginOrigin.Builtin && (kind == HostKind.Headless && entry.Manifest.HeadlessEnabledByDefault is { } headless ? headless : entry.Manifest.EnabledByDefault);

    private static string KindName(HostKind kind) => kind switch { HostKind.PureWeb => "in the Playground", HostKind.Headless => "in headless tereditor", _ => "on this host" };

    // Why a dependency keeps its dependent off, or null when it is usable: known, not failed or refused, at the
    // declared wire version, and itself desired this pass.
    private string? Blocker(PluginDependency dependency, IReadOnlyDictionary<string, bool> desired)
    {
        var found = registry.Get(dependency.Id);
        if (found is null) return $"depends on {dependency.Id}, which is not installed";
        if (found.State is PluginStatus.Failed or PluginStatus.Refused)
            return $"depends on {dependency.Id}, which is {found.State.ToString().ToLowerInvariant()}";
        if (found.WireVersion != dependency.WireVersion)
            return $"depends on {dependency.Id} at wire version {dependency.WireVersion}, but it is at {found.WireVersion}";
        return desired.GetValueOrDefault(dependency.Id) ? null : $"depends on {dependency.Id}, which is off";
    }

    private async Task ActivateAsync(PluginEntry entry)
    {
        if (entry.Origin == PluginOrigin.External)
        {
            await ActivateIsolatedAsync(entry);
            return;
        }
        var module = entry.Module;
        if (module is null)
        {
            lock (gate) (entry.State, entry.Reason) = entry.Manifest.Host is null
                ? (PluginStatus.Active, null)
                : (PluginStatus.Failed, $"plugin {entry.Id} has no host module registered");
            return;
        }
        var contract = module.Contract;
        if (module.Json is { } json) PluginJson.Register(json);
        if (PluginRegistry.ContractIntake(contract, entry.Id) is { } refused)
        {
            lock (gate) (entry.State, entry.Reason) = (PluginStatus.Refused, refused);
            return;
        }
        RecheckNamespace(entry.Id);
        var tables = new ActivationTables(registry.NextActivationId());
        if (!Admit(entry, tables)) return;
        try
        {
            var disposer = await module.ActivateAsync(new PluginHostContext(this, entry, contract, tables));
            bool stopped;
            lock (gate)
            {
                stopped = !ReferenceEquals(entry.Activation, tables);
                if (!stopped)
                {
                    tables.Disposer = disposer;
                    (entry.State, entry.Reason) = (PluginStatus.Active, null);
                }
            }
            // Stopped while it activated (shutdown gave up waiting): nothing else holds what it just made.
            if (stopped && disposer is not null) await RunDisposerAsync(entry.Id, disposer);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (ReferenceEquals(entry.Activation, tables)) entry.Activation = null;
                (entry.State, entry.Reason) = (PluginStatus.Failed, error.Message);
            }
            await ReleaseAsync(entry.Id, tables, dispose: false);
        }
    }

    // Stops routing synchronously: the state flips and the activation leaves the registry, so dispatch answers
    // disabled and a late registration or publish finds nothing live, before anything async happens.
    private ActivationTables? Stop(PluginEntry entry)
    {
        lock (gate)
        {
            var tables = entry.Activation;
            entry.Activation = null;
            if (tables is not null) tables.Stopping = true;
            if (entry.State == PluginStatus.Active) (entry.State, entry.Reason) = (PluginStatus.Disabled, null);
            return tables;
        }
    }

    // userDisabled: the user turned the plugin off (not tereditor quitting, a plugin that stopped or a dependency that went away), so its OnUserDisabled handlers run.
    private async Task DeactivateAsync(PluginEntry entry, bool userDisabled = false)
    {
        if (Stop(entry) is { } tables) await ReleaseAsync(entry.Id, tables, dispose: true, userDisabled);
    }

    // How long the handlers of a plugin the user turned off get to delete its downloads.
    private static readonly TimeSpan UserDisabledTimeout = TimeSpan.FromMinutes(2);

    // Drains the activation's in-flight work, then runs its disposer, each bounded.
    private async Task ReleaseAsync(string id, ActivationTables tables, bool dispose, bool userDisabled = false)
    {
        if (!await tables.DrainAsync(Seams.DrainTimeout))
            Log(id, "warn", $"plugin {id} still had calls in flight after {Seams.DrainTimeout.TotalMilliseconds} ms", null);
        lock (tables.Registration)
        {
            foreach (var watch in tables.WorkspaceWatches.Values) Guard(id, watch.Lease.Dispose);
            tables.WorkspaceWatches.Clear();
        }
        foreach (var resource in tables.Resources) Guard(id, resource.Dispose);
        if (tables.Runner is { } runner)
        {
            // The host half's disposer runs in its process, bounded, before the process ends; a crashed process has none to run.
            if (dispose && runner.HostActive && runner.Exited is { IsCompleted: false })
            {
                try { await runner.DisposeHostAsync(Seams.DisposeTimeout); }
                catch (Exception error) when (error is Tereditor.Plugins.Isolation.IsoCallException or IOException or ObjectDisposedException or TimeoutException)
                {
                    Log(id, "warn", "its host half's disposer did not finish: " + error.Message, null);
                }
            }
            await runner.DisposeAsync();
        }
        if (dispose && tables.Disposer is { } disposer) await RunDisposerAsync(id, disposer);
        tables.Stopping = false;
        if (!dispose || !userDisabled) return;
        foreach (var handler in tables.UserDisabled)
        {
            try
            {
                var running = Task.Run(() => handler().AsTask());
                if (await Task.WhenAny(running, Task.Delay(UserDisabledTimeout)) != running) Log(id, "warn", $"plugin {id} was still deleting its downloads after {UserDisabledTimeout.TotalSeconds} s", null);
                else await running;
            }
            catch (Exception error) { Log(id, "error", "deleting the downloads failed: " + error.Message, null); }
        }
    }

    private async Task RunDisposerAsync(string id, PluginDisposer disposer)
    {
        try
        {
            // Started inline, so disposers started in order begin in order.
            Task disposal;
            try { disposal = disposer().AsTask(); }
            catch (Exception error) { disposal = Task.FromException(error); }
            if (await Task.WhenAny(disposal, Task.Delay(Seams.DisposeTimeout)) != disposal)
                Log(id, "warn", $"plugin {id} disposer did not settle within {Seams.DisposeTimeout.TotalMilliseconds} ms", null);
            else await disposal;
        }
        catch (Exception error) { Log(id, "error", "the disposer threw: " + error.Message, null); }
    }

    // Takes the activation's place unless shutdown began: under the same lock as Stop, so shutdown either stops this activation or keeps it from starting.
    private bool Admit(PluginEntry entry, ActivationTables tables)
    {
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0) return false;
            entry.Activation = tables;
            return true;
        }
    }

    // Settings namespaces

    /// <summary>
    /// Validates a merged namespace against its plugin's loaded settings type, with defaults filled and
    /// <c>enabled</c> kept; a namespace whose contract is not loaded yet passes unvalidated.
    /// </summary>
    public JsonElement ValidateNamespace(string id, JsonElement merged)
    {
        PluginContract? contract;
        lock (gate) contract = registry.Get(id)?.Module?.Contract;
        if (contract is null) return merged;
        var rest = JsonObject.Create(merged.Clone()) ?? throw new ArgumentException($"plugin {id} settings must be an object");
        var enabled = rest["enabled"]?.DeepClone();
        rest.Remove("enabled");
        var suspended = rest[PluginSuspension.Key]?.DeepClone();
        rest.Remove(PluginSuspension.Key);
        JsonObject normalized;
        if (contract.SettingsType is not { } type)
        {
            if (rest.Count > 0) throw new ArgumentException($"plugin {id} has no settings, but they name {rest.First().Key}");
            normalized = [];
        }
        else
        {
            try
            {
                var info = PluginJson.TypeInfo(type);
                var value = rest.Deserialize(info) ?? throw new JsonException("expected an object", "$", null, null);
                normalized = JsonSerializer.SerializeToNode(value, info)!.AsObject();
            }
            catch (JsonException error) { throw new ArgumentException($"plugin {id} settings {PluginErrors.Describe(error)}"); }
        }
        if (enabled is not null) normalized["enabled"] = enabled;
        if (suspended is not null) normalized[PluginSuspension.Key] = suspended;
        return PluginJson.SerializeToElement(normalized);
    }

    // A namespace written before its contract loaded is checked once it does; an invalid one falls back to
    // defaults, keeping its enabled flag, with one warning.
    private void RecheckNamespace(string id)
    {
        lock (gate)
            if (!validatedNamespaces.Add(id)) return;
        if (!Seams.State.Current.PluginSettings.TryGetValue(id, out var stored)) return;
        try
        {
            var normalized = ValidateNamespace(id, stored);
            if (!JsonElement.DeepEquals(normalized, stored)) Seams.State.ReplacePluginSettings(id, normalized);
        }
        catch (ArgumentException error)
        {
            Log(id, "warn", $"{error.Message}; using the defaults", null);
            var reset = new JsonObject();
            if (stored.TryGetProperty("enabled", out var enabled)) reset["enabled"] = JsonNode.Parse(enabled.GetRawText());
            if (stored.TryGetProperty(PluginSuspension.Key, out var suspended)) reset[PluginSuspension.Key] = JsonNode.Parse(suspended.GetRawText());
            Seams.State.ReplacePluginSettings(id, ValidateNamespace(id, PluginJson.SerializeToElement(reset)));
        }
    }

    internal T Settings<T>(string id) where T : class =>
        SettingsOf<T>(Seams.State.Current.PluginSettings.TryGetValue(id, out var space) ? space : default);

    internal static T SettingsOf<T>(JsonElement space) where T : class
    {
        var rest = space.ValueKind == JsonValueKind.Object ? JsonObject.Create(space.Clone())! : [];
        rest.Remove("enabled");
        rest.Remove(PluginSuspension.Key);
        var type = PluginJson.TypeInfo<T>();
        try { return rest.Deserialize(type) ?? new JsonObject().Deserialize(type)!; }
        catch (JsonException) { return new JsonObject().Deserialize(type)!; }
    }

    // Shared state: settings observers, workspace lifecycle and the reconcile a settings change asks for.
    private async Task WatchStateAsync()
    {
        HostState? previous = null;
        try
        {
            // Must not resume on the starting context: a window closing synchronously on the UI thread waits for this loop to end.
            await foreach (var state in Seams.State.WatchStoredAsync(lifetime.Token).ConfigureAwait(false))
            {
                Suspend(previous, state);
                if (previous is not null)
                {
                    var changed = state.PluginSettings.Keys.Union(previous.PluginSettings.Keys).Where(id =>
                        !(state.PluginSettings.TryGetValue(id, out var now) && previous.PluginSettings.TryGetValue(id, out var before) && JsonElement.DeepEquals(now, before)))
                        .ToHashSet();
                    if (changed.Count > 0)
                    {
                        foreach (var (entry, tables) in Active().Where(active => changed.Contains(active.Entry.Id)))
                        {
                            var space = state.PluginSettings.GetValueOrDefault(entry.Id);
                            foreach (var observer in tables.SettingsObservers) Guard(entry.Id, () => observer(space));
                        }
                        _ = Schedule();
                    }
                    // A folder added or removed in Settings is read at once: its plugins join the roster, or leave it and stop.
                    if (!previous.PluginPaths.SequenceEqual(state.PluginPaths)) _ = Task.Run(async () =>
                    {
                        try { await RescanAsync(lifetime.Token); }
                        catch (OperationCanceledException) { }
                        catch (Exception error) { Log("plugins", "error", "reading the plugin folders failed: " + error.Message, null); }
                    });
                    // Developer Mode decides whether external plugins run at all, so turning it on or off is a pass of its own.
                    if (previous.Settings.DeveloperMode != state.Settings.DeveloperMode) _ = Schedule();
                    // So is the user's answer to a plugin's permissions, and a change of the projects that a permission covers.
                    else if (!ReferenceEquals(previous.PluginGrants, state.PluginGrants) || Active().Any(active => AccessChanged(active.Entry, Seams.State.Current))) _ = Schedule();
                    if (PluginHostContext.LanguageSettingsOf(previous.Settings) != PluginHostContext.LanguageSettingsOf(state.Settings)) NotifyLanguage(catalog: false);
                    await WorkspaceEventsAsync(previous, state);
                }
                previous = state;
            }
        }
        catch (OperationCanceledException) { }
    }

    // Dispatch

    public async ValueTask<object?> CallAsync(PluginCallRequest request, CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        return await DispatchAsync(request, cancellationToken);
    }

    // A dependent's in-process call skips the wait for startup: it may run inside the first reconcile.
    internal async ValueTask<object?> DispatchAsync(PluginCallRequest request, CancellationToken cancellationToken)
    {
        var wire = PluginIdentity.MethodName(request.PluginId, request.Method);
        PluginMethodSpec method;
        ActivationTables tables;
        MethodHandler handler;
        lock (gate)
        {
            var entry = registry.Get(request.PluginId) ?? throw new PluginCallException(PluginCallError.Unknown, $"Unknown plugin {request.PluginId}");
            var contract = entry.Module?.Contract;
            if (contract is null)
                throw entry.State == PluginStatus.Active
                    ? new PluginCallException(PluginCallError.Unknown, $"Unknown method {wire}")
                    : new PluginCallException(PluginCallError.Disabled, $"Plugin {request.PluginId} is disabled");
            method = contract.Methods.FirstOrDefault(declared => declared.Name == request.Method)
                ?? throw new PluginCallException(PluginCallError.Unknown, $"Unknown method {wire}");
            if (entry is not { State: PluginStatus.Active, Activation: { } live })
                throw new PluginCallException(PluginCallError.Disabled, $"Plugin {request.PluginId} is disabled");
            tables = live;
            handler = tables.Methods.GetValueOrDefault(request.Method)
                ?? throw new PluginCallException(PluginCallError.Unknown, $"Plugin {request.PluginId} registered no handler for {wire}");
            tables.Enter();
        }
        try
        {
            var parameters = Convert(method.ParamsType, request.Params, error =>
                new PluginCallException(PluginCallError.InvalidParams, $"Invalid params for {wire}: {error}"));
            return await handler(parameters, new PluginCall(request.ClientKey), cancellationToken);
        }
        catch (Exception error) when (error is not PluginCallException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            throw new PluginCallException(PluginCallError.Failed, error.Message);
        }
        finally { tables.Leave(); }
    }

    // Params are the declared type in process; anything else (a JSON element from the wire, or a type another
    // context names) deserializes strictly into it, and a failure names the offending path. A type with no
    // generated metadata is a programming error, not invalid params.
    private static object Convert(Type type, object? value, Func<string, Exception> invalid)
    {
        if (value is not null && type.IsInstanceOfType(value)) return value;
        var info = PluginJson.TypeInfo(type);
        JsonElement element;
        try { element = PluginJson.ToElement(value); }
        catch (JsonException error) { throw invalid("$: " + error.Message); }
        try { return element.Deserialize(info) ?? throw invalid("$: expected an object, not null"); }
        catch (JsonException error) { throw invalid(PluginErrors.Describe(error)); }
    }

    /// <summary>
    /// The JSON metadata a method's result is written with on the wire: its declared result type, since a
    /// handler's runtime value may be a collection or a derived type no context names. Null for an unknown method.
    /// </summary>
    public JsonTypeInfo? ResultTypeInfo(string pluginId, string method)
    {
        lock (gate) return registry.Get(pluginId)?.Module?.Contract.Methods.FirstOrDefault(declared => declared.Name == method)?.ResultType is { } type ? PluginJson.TypeInfo(type) : null;
    }

    /// <summary>The JSON metadata a channel's payloads are written with on the wire: its declared payload type. Null for an unknown channel.</summary>
    public JsonTypeInfo? PayloadTypeInfo(string pluginId, string channel)
    {
        lock (gate) return registry.Get(pluginId)?.Module?.Contract.Channels.FirstOrDefault(declared => declared.Name == channel)?.PayloadType is { } type ? PluginJson.TypeInfo(type) : null;
    }

    // Registers at once, before the first item is read, and never replays. Works for a disabled plugin too, so a subscription survives a
    // disable and enable.
    public IAsyncEnumerable<object?> SubscribeAsync(PluginSubscription subscription, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var entry = registry.Get(subscription.PluginId) ?? throw new PluginCallException(PluginCallError.Unknown, $"Unknown plugin {subscription.PluginId}");
            if (entry.Module?.Contract is { } contract && contract.Channels.All(channel => channel.Name != subscription.Channel))
                throw new PluginCallException(PluginCallError.Unknown, $"Unknown channel {PluginIdentity.ChannelName(subscription.PluginId, subscription.Channel)}");
            JsonElement? key = subscription.Key switch
            {
                null => null,
                JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
                JsonElement element => element.Clone(),
                var value => PluginJson.ToElement(value)
            };
            var subscriber = new Subscriber(subscription.PluginId, subscription.Channel, key, subscription.ClientKey, System.Threading.Channels.Channel.CreateUnbounded<object?>());
            subscribers.Add(subscriber);
            return Read(subscriber, cancellationToken);
        }
    }

    private async IAsyncEnumerable<object?> Read(Subscriber subscriber, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            while (true)
            {
                object? payload;
                try
                {
                    if (!await subscriber.Queue.Reader.WaitToReadAsync(stop.Token)) yield break;
                    if (!subscriber.Queue.Reader.TryRead(out payload)) continue;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { yield break; }
                yield return payload;
            }
        }
        finally { lock (gate) subscribers.Remove(subscriber); }
    }

    // Delivers a publish to every subscription it reaches (broadcast or addressed to the subscriber, and for a
    // keyed state channel, matching the subscription's key fields) and to dependents' in-process listeners.
    internal void Publish(string id, string channelName, object? payload, PluginCall? target)
    {
        Subscriber[] reached;
        Action<object?>[] listeners;
        lock (gate)
        {
            var channel = registry.Get(id)?.Module?.Contract.Channels.FirstOrDefault(declared => declared.Name == channelName);
            var keyed = channel is { Kind: PluginChannelKind.State, Key.Count: > 0 } ? channel.Key : null;
            JsonElement? payloadJson = null;
            reached = subscribers.Where(subscriber =>
            {
                if (subscriber.PluginId != id || subscriber.Channel != channelName) return false;
                if (target is not null && subscriber.ClientKey != target.ClientKey) return false;
                if (keyed is null || subscriber.Key is not { ValueKind: JsonValueKind.Object } key) return true;
                payloadJson ??= payload is null || channel is null ? PluginJson.ToElement(payload) : JsonSerializer.SerializeToElement(payload, PluginJson.TypeInfo(channel.PayloadType));
                return keyed.All(field => !key.TryGetProperty(field, out var wanted) ||
                    payloadJson.Value.ValueKind == JsonValueKind.Object && payloadJson.Value.TryGetProperty(field, out var actual) && JsonElement.DeepEquals(wanted, actual));
            }).ToArray();
            listeners = local.TryGetValue((id, channelName), out var found) ? found.ToArray() : [];
        }
        foreach (var subscriber in reached) subscriber.Queue.Writer.TryWrite(payload);
        foreach (var listener in listeners) Guard(id, () => listener(payload));
    }

    internal IDisposable SubscribeLocal(string id, string channel, Action<object?> handler)
    {
        lock (gate)
        {
            if (!local.TryGetValue((id, channel), out var list)) local[(id, channel)] = list = [];
            list.Add(handler);
        }
        return new Unsubscribe(() => { lock (gate) local.GetValueOrDefault((id, channel))?.Remove(handler); });
    }

    private sealed class Unsubscribe(Action release) : IDisposable
    {
        private int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0) release(); }
    }

    /// <summary>
    /// Serves a request under <c>/plugin/&lt;id&gt;/</c> through the active activation's route, counted toward its
    /// drain; null (a 404) when the plugin is unknown, disabled or mounted no route.
    /// </summary>
    public async ValueTask<PluginHttpResponse?> ServeRouteAsync(string id, PluginHttpRequest request, CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        ActivationTables tables;
        Func<PluginHttpRequest, CancellationToken, ValueTask<PluginHttpResponse>> route;
        lock (gate)
        {
            if (registry.Get(id) is not { State: PluginStatus.Active, Activation: { Route: { } handler } live }) return null;
            (tables, route) = (live, handler);
            tables.Enter();
        }
        try { return await route(request, cancellationToken); }
        finally { tables.Leave(); }
    }

    public async ValueTask<byte[]?> ReadFileAsync(string id, string path, CancellationToken cancellationToken = default)
    {
        await started.WaitAsync(cancellationToken);
        string? root;
        lock (gate)
            root = registry.Get(id) switch
            {
                // An external plugin's code is never served, only its assets.
                { Origin: PluginOrigin.External, Directory: { } directory } external when InAssets(directory, external.Manifest.Assets, path) => directory,
                { Origin: PluginOrigin.Builtin } => Path.Combine(Seams.BuiltinDirectory, id),
                _ => null
            };
        if (root is null || Contained(root, path) is not { } file) return null;
        try { return await File.ReadAllBytesAsync(file, cancellationToken); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool InAssets(string directory, string? assets, string path) =>
        assets is not null && Contained(directory, assets) is { } root && Contained(directory, path) is { } file &&
        file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // A path under the plugin's directory, refusing anything that escapes it, a symbolic link included.
    private static string? Contained(string root, string path)
    {
        if (path.Length == 0 || path.Contains('\0') || Path.IsPathRooted(path)) return null;
        root = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(root, path));
        var relative = Path.GetRelativePath(root, full);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;
        var check = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            check = Path.Combine(check, segment);
            if (new FileInfo(check).LinkTarget is not null) return null;
        }
        return full;
    }

    internal string? AssetsDirectory(PluginEntry entry)
    {
        if (entry.Manifest.Assets is not { } assets) return null;
        var root = entry.Origin == PluginOrigin.External ? entry.Directory : Path.Combine(Seams.BuiltinDirectory, entry.Id);
        return root is null ? null : Contained(root, assets);
    }

    /// <summary>Whether an active plugin exposes this exact absolute file for a workspace.</summary>
    public bool AllowsExternalFile(string workspaceRoot, string path) =>
        Exposes(workspaceRoot, path, tables => tables.ExternalFiles) || IsReadOnlyExternalFile(workspaceRoot, path);

    /// <summary>Whether an active plugin exposes this exact absolute file for reading only.</summary>
    public bool IsReadOnlyExternalFile(string workspaceRoot, string path) =>
        Exposes(workspaceRoot, path, tables => tables.ReadOnlyExternalFiles) && !Exposes(workspaceRoot, path, tables => tables.ExternalFiles);

    private bool Exposes(string workspaceRoot, string path, Func<ActivationTables, ImmutableList<Func<string, IReadOnlyList<string>>>> providers)
    {
        foreach (var (entry, tables) in Active())
            foreach (var provider in providers(tables))
            {
                IReadOnlyList<string> files = [];
                Guard(entry.Id, () => files = provider(workspaceRoot));
                if (files.Contains(path)) return true;
            }
        return false;
    }

    // Tools

    // Prompt contributions

    /// <summary>The list items contributed for every agent.</summary>
    internal IReadOnlyList<string> ToolGuidanceSections() => PromptTexts("", PromptPlacement.ToolList);

    /// <summary>Checks a contribution's identifier and text against the bounds the API documents.</summary>
    internal static void CheckPrompt(PromptContribution contribution)
    {
        var id = contribution.Id;
        if (string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_'))
            throw new ArgumentException("a prompt contribution's id is 1 to 64 lower-case letters, digits, '.', '-' or '_'", nameof(contribution));
        CheckPromptText(contribution.Text);
    }

    internal static string CheckPromptText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("prompt text is empty", nameof(text));
        if (text.Length > PromptContribution.MaxTextLength) throw new ArgumentException($"prompt text is longer than {PromptContribution.MaxTextLength} characters", nameof(text));
        if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) throw new ArgumentException("prompt text has control characters", nameof(text));
        return text;
    }

    /// <summary>The language servers active plugins provide (H21), in roster order.</summary>
    internal IReadOnlyList<LanguageServerSpec> LanguageServerSpecs()
    {
        // Until the first reconcile settles, serve the builtin servers that are about to activate, so a request made at
        // startup is not refused as naming an unknown server.
        return started.IsCompleted ? ActiveLanguageServerSpecs() : StartupLanguageServerSpecs();
    }

    // Its own method so the closures this builds are not allocated by the calls that find the roster settled: the catalog is queried constantly and allocates nothing.
    private IReadOnlyList<LanguageServerSpec> StartupLanguageServerSpecs()
    {
        // The state is read before this runtime's lock is taken: reading it probes folders, which no lock should hold.
        var settings = Seams.State.Current.PluginSettings;
        lock (gate)
            return [.. registry.All.Where(entry => entry.Origin == PluginOrigin.Builtin && Enabled(entry, settings, Seams.Kind)
                    && entry.Manifest.DependsOn.All(dependency => registry.Get(dependency.Id) is { } required && Enabled(required, settings, Seams.Kind)))
                .Select(entry => entry.Module).OfType<LanguageServerPlugin>().Select(plugin => plugin.Spec)];
    }

    // The active plugins' language server tables the last list was built from, compared by reference so an unchanged roster
    // returns the same list without allocating, and the host's catalog snapshot keyed on that list is reused.
    private readonly List<ImmutableList<LanguageServerSpec>> languageInputs = [];
    private IReadOnlyList<LanguageServerSpec> languageSpecs = [];
    private bool languageBuilt;

    internal IReadOnlyList<LanguageServerSpec> ActiveLanguageServerSpecs()
    {
        lock (gate)
        {
            if (languageBuilt && LanguageInputsUnchanged()) return languageSpecs;
            languageInputs.Clear();
            var specs = new List<LanguageServerSpec>();
            foreach (var entry in registry.All)
                if (entry is { State: PluginStatus.Active, Activation: { } tables })
                {
                    languageInputs.Add(tables.LanguageServers);
                    specs.AddRange(tables.LanguageServers);
                }
            languageSpecs = [.. specs];
            languageBuilt = true;
            return languageSpecs;
        }
    }

    private bool LanguageInputsUnchanged()
    {
        var entries = registry.All;
        var index = 0;
        for (var i = 0; i < entries.Count; i++)
            if (entries[i] is { State: PluginStatus.Active, Activation: { } tables })
                if (index >= languageInputs.Count || !ReferenceEquals(languageInputs[index++], tables.LanguageServers)) return false;
        return index == languageInputs.Count;
    }

    /// <param name="workspace">The absolute workspace a session starts in, whose languages the Code Intelligence text names
    /// and whose project's <c>.tereditor/instructions.toml</c> turns sections off; empty for the workspace-independent text.</param>
    internal IReadOnlyList<string> PromptTexts(string agent, PromptPlacement placement, string workspace = "")
    {
        var disabled = workspace.Length > 0 ? Seams.State.ProjectInstructions(workspace).Disabled.ToHashSet(StringComparer.Ordinal) : [];
        return [.. PromptSections(agent, placement, workspace).Where(item => !disabled.Contains(item.Id)).Select(item => WithWorkspaceText(item.Contribution, item.Plugin ?? "host", workspace))];
    }

    /// <summary>The contribution's text with what it adds for <paramref name="workspace"/>, if anything (H20).</summary>
    private string WithWorkspaceText(PromptContribution contribution, string owner, string workspace)
    {
        var current = contribution.Text;
        if (contribution.CurrentText is { } now) Guard(owner, () => current = CheckPromptText(now()));
        if (workspace.Length == 0 || contribution.WorkspaceText is not { } compute) return current;
        string? added = null;
        Guard(owner, () => added = compute(workspace));
        if (string.IsNullOrWhiteSpace(added)) return current;
        var text = current + " " + added.Trim();
        try { return CheckPromptText(text); }
        catch (ArgumentException) { return current; }
    }

    /// <summary>The full identifier a project's disable-list names: <c>core.&lt;id&gt;</c> or <c>plugin.&lt;plugin&gt;.&lt;id&gt;</c>.</summary>
    internal static string SectionId(string? plugin, string id) => plugin is null ? "core." + id : "plugin." + plugin + "." + id;

    /// <summary>
    /// The contributions for one agent and placement, in composition order: the host's own first, then every active
    /// plugin's by order hint and activation order, without those whose condition is false. An empty
    /// <paramref name="agent"/> matches every agent contribution but none addressed to one agent.
    /// </summary>
    private IEnumerable<(string Id, string? Plugin, string SourceName, PromptContribution Contribution)> PromptSections(string agent, PromptPlacement placement, string workspace)
    {
        bool Applies(PromptContribution item, string owner)
        {
            if (item.Placement != placement || item.Agent is { } target && target != agent) return false;
            if (item.When is null) return true;
            var holds = false;
            Guard(owner, () => holds = item.When());
            return holds;
        }
        // Only the section placement carries the Code Intelligence text, so a tool-list read starts no census.
        var profile = workspace.Length > 0 && placement == PromptPlacement.Section ? Seams.State.ProjectLanguages(workspace) : null;
        var core = CorePrompt.Contributions(() => Seams.State.Current.Settings.LspEnabled && Seams.State.LanguageCatalog.Count > 0, () => Seams.State.LanguageCatalog, profile, workspace,
            Projects().Select(project => project.Path).ToArray(), path => Projects().FirstOrDefault(project => project.Path == path)?.WorktreesDirectory).Where(item => Applies(item, "host"))
            .Select(item => (SectionId(null, item.Id), (string?)null, "tereditor", item));
        var plugins = Active().SelectMany(active => active.Tables.Prompts.Select(item => (active.Entry, item)))
            .Where(pair => Applies(pair.item, pair.Entry.Id)).OrderBy(pair => pair.item.Order)
            .Select(pair => (SectionId(pair.Entry.Id, pair.item.Id), (string?)pair.Entry.Id, pair.Entry.Manifest.Label, pair.item));
        return [.. core, .. plugins];
    }

    /// <summary>Every section one agent's sessions in <paramref name="workspace"/> would get, tool list then sections, with the project's choice for each.</summary>
    internal InstructionSectionList InstructionSections(string agent, string workspace)
    {
        var file = Seams.State.ProjectInstructions(workspace);
        var disabled = file.Disabled.ToHashSet(StringComparer.Ordinal);
        var sections = PromptSections(agent, PromptPlacement.ToolList, workspace).Concat(PromptSections(agent, PromptPlacement.Section, workspace))
            .Select(item => new InstructionSection
            {
                Id = item.Id,
                Source = item.Plugin ?? "core",
                SourceName = item.SourceName,
                Title = item.Contribution.Title ?? DefaultTitle(item.Contribution),
                Description = item.Contribution.Description ?? "",
                Text = WithWorkspaceText(item.Contribution, item.Plugin ?? "host", workspace),
                Enabled = !disabled.Contains(item.Id),
            }).ToArray();
        var known = sections.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        return new InstructionSectionList
        {
            Path = file.Path,
            Sections = sections,
            UnknownDisabled = [.. file.Disabled.Where(id => !known.Contains(id))],
            Diagnostics = file.Diagnostics,
        };
    }

    // A contribution without a title: "tool-guidance-0" reads "Tool guidance", "spec-tools" reads "Spec tools".
    private static string DefaultTitle(PromptContribution contribution)
    {
        var words = contribution.Id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').Trim('-', '_', '.').Replace('-', ' ').Replace('_', ' ').Replace('.', ' ');
        return words.Length == 0 ? contribution.Id : char.ToUpperInvariant(words[0]) + words[1..];
    }

    internal string? ToolClash(string name, ActivationTables self)
    {
        if (self.Tools.Any(tool => tool.Name == name)) return "this plugin";
        return Active().FirstOrDefault(active => !ReferenceEquals(active.Tables, self) && active.Tables.Tools.Any(tool => tool.Name == name)).Entry?.Id;
    }

    /// <summary>The active plugins' tools for one terminal's MCP table, bound to its owner and workspace, each with whether it is off there.</summary>
    public async ValueTask<IReadOnlyList<McpServer.McpTool>> McpToolsAsync(TerminalRef? owner, string cwd, CancellationToken cancellationToken = default)
    {
        var off = new Dictionary<PluginToolDefinition, string>(ReferenceEqualityComparer.Instance);
        var call = new PluginToolContext(cwd, owner?.WorkspaceId ?? cwd, owner);
        foreach (var (entry, tables) in Active())
            foreach (var tool in tables.Tools)
            {
                if (tool.Off is not { } ask) continue;
                try
                {
                    if (await ask(call, cancellationToken) is { } sentence) off[tool] = sentence;
                }
                // A plugin that cannot tell keeps its tool listed; the call then reports what is wrong.
                catch (Exception error) when (error is not OperationCanceledException) { Log(entry.Id, "warn", $"tool {tool.Name} could not tell whether it is off: {error.Message}", null); }
            }
        return McpTools(owner, cwd, off);
    }

    /// <summary><see cref="McpToolsAsync"/> without asking whether a tool is off: every tool of an active plugin is offered.</summary>
    public IReadOnlyList<McpServer.McpTool> McpTools(TerminalRef? owner, string cwd) => McpTools(owner, cwd, []);

    private McpServer.McpTool[] McpTools(TerminalRef? owner, string cwd, Dictionary<PluginToolDefinition, string> off) =>
        Active().SelectMany(active => active.Tables.Tools.Select(tool => new McpServer.McpTool(tool.Name, tool.Label, CurrentDescription(active.Entry.Id, tool),
            active.Tables.ToolSchemas.TryGetValue(tool.Name, out var described) ? (JsonObject)described.DeepClone() : Schema(tool.ParametersType),
            async (arguments, cancellationToken) =>
            {
                object parameters;
                try { parameters = Convert(tool.ParametersType, PluginJson.SerializeToElement(arguments), error => new ArgumentException(error)); }
                catch (ArgumentException error) { return ($"Invalid arguments for {tool.Name} — {error.Message}", true); }
                // A tool listed before its plugin was turned off (or restarted) answers nothing from the old activation.
                if (!IsLive(active.Entry, active.Tables)) return ($"{tool.Name} is not available: the {active.Entry.Manifest.Label} plugin is off.", true);
                active.Tables.Enter();
                try
                {
                    var result = await tool.RunAsync(parameters, new PluginToolContext(cwd, owner?.WorkspaceId ?? cwd, owner), cancellationToken);
                    return (result.Text, result.IsError);
                }
                finally { active.Tables.Leave(); }
            }, active.Entry.Manifest.Label)
        { Off = off.TryGetValue(tool, out var sentence) ? () => sentence : null })).ToArray();

    private string CurrentDescription(string owner, PluginToolDefinition tool)
    {
        var description = tool.Description;
        if (tool.CurrentDescription is { } now) Guard(owner, () => description = now());
        return description;
    }

    private static JsonObject Schema(Type type)
    {
        // A parameter's [Description] is what the agent reads about it, taken from the generated metadata's attribute provider, which the trimmer keeps.
        var schema = PluginJson.TypeInfo(type).GetJsonSchemaAsNode(new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                if (node is JsonObject property && context.PropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(DescriptionAttribute), true)
                    .OfType<DescriptionAttribute>().FirstOrDefault() is { } description) property["description"] = description.Description;
                return node;
            }
        });
        if (schema is not JsonObject json) return new JsonObject { ["type"] = "object" };
        json["additionalProperties"] = false;
        return json;
    }

    // Terminals

    private IReadOnlyDictionary<string, string> Environment(TerminalRef terminal)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!InGlobalTab(terminal))
            foreach (var (name, value) in Resolutions.Contribution(terminal.WorkspaceId)) variables[name] = value;
        foreach (var (entry, tables) in Active())
            foreach (var contributor in tables.Environment)
                Guard(entry.Id, () =>
                {
                    foreach (var (name, value) in contributor(terminal)) variables[name] = value;
                });
        return variables;
    }

    internal IReadOnlyList<AgentLaunchContribution> LaunchContributions(string agentId)
    {
        var result = new List<AgentLaunchContribution>();
        foreach (var (entry, tables) in Active())
            foreach (var contributor in tables.LaunchContributors)
                Guard(entry.Id, () => { if (contributor(agentId) is { } contribution) result.Add(contribution); });
        return result;
    }

    internal IReadOnlyList<AgentSession> AgentSessions()
    {
        var result = new List<AgentSession>();
        foreach (var (entry, tables) in Active())
            foreach (var source in tables.AgentSessionSources) Guard(entry.Id, () => result.AddRange(source()));
        return result;
    }

    internal IReadOnlyList<AgentSkillFolder> AgentSkillFolders(string workspaceRoot)
    {
        var result = new List<AgentSkillFolder>();
        foreach (var (entry, tables) in Active())
            foreach (var source in tables.AgentSkillFolderSources) Guard(entry.Id, () => result.AddRange(source(workspaceRoot)));
        return result;
    }

    private void OnTerminal(TerminalEvent change)
    {
        foreach (var (entry, tables) in Active())
            foreach (var observer in tables.TerminalObservers) Guard(entry.Id, () => observer(change));
    }

    private TerminalPrefill? Prefill(TerminalRef terminal)
    {
        if (AgentRecord(terminal) is not { } record) return null;
        string? text = null;
        var submit = false;
        var program = false;
        foreach (var (entry, tables) in Active())
            foreach (var hook in tables.ReviveHooks)
            {
                RevivePrefill? offered = null;
                Guard(entry.Id, () => offered = hook(terminal, record));
                if (offered is null) continue;
                // The hook whose text wins decides whether it is typed or run as the program.
                if (text is null && offered.Text is not null) program = offered.Program;
                text ??= offered.Text;
                submit |= offered.Submit;
            }
        return text is null && !submit ? null : new TerminalPrefill(text ?? "", submit) { Program = program && text is { Length: > 0 } };
    }

    // A closed tab forgets its agent record and its title, including ones persisted for a tab no client attached this run.
    private void OnSessionClosed(string session, TerminalRef? terminal)
    {
        var dropped = Seams.State.RemoveTerminalAgents(known => known == terminal || PtyTerminalService.SessionFor(known) == session);
        Seams.State.WithdrawResume(known => known == terminal || PtyTerminalService.SessionFor(known) == session);
        foreach (var released in dropped.Append(terminal).OfType<TerminalRef>().Distinct()) _ = Ownership(() => Seams.State.AgentSessions.Release(released));
        Seams.State.RemoveTerminalTitles(known => known == terminal || PtyTerminalService.SessionFor(known) == session);
        foreach (var closed in dropped.Append(terminal).OfType<TerminalRef>().Distinct()) OnTerminal(new TerminalClosed(closed));
    }

    internal TerminalAgentRecord? AgentRecord(TerminalRef terminal) =>
        Seams.State.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == terminal)?.Record;

    internal void SetAgentRecord(TerminalRef terminal, TerminalAgentRecord? record)
    {
        Seams.State.SetTerminalAgent(terminal, record);
        // A running agent's reported session is this host's: its lock tells every other tereditor not to resume it. It stays
        // after the agent exits, as long as the tab keeps its record.
        var agents = Seams.State.AgentSessions;
        _ = Ownership(() =>
        {
            if (record is not { SessionId: { Length: > 0 } id }) agents.Release(terminal);
            else if (!agents.Hold(terminal, record.Kind, id))
                Seams.Log("plugins", "warning", $"The {record.Kind} session {id} in {terminal.TabKey} is also open in another tereditor process.");
        });
        OnTerminal(new TerminalAgentChanged(terminal, record));
    }

    // Lock files change in order, off the caller's thread.
    private Task ownership = Task.CompletedTask;
    private readonly Lock ownershipGate = new();
    private Task Ownership(Action work)
    {
        lock (ownershipGate)
            return ownership = ownership.ContinueWith(_ =>
            {
                try { work(); }
                catch (Exception error) { Seams.Log("plugins", "warning", "Agent session lock: " + error.Message); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    // A revived tab never resumes its agent on its own: another tereditor process may have the same session open. The
    // tab's shell starts alone and every client shows the offer until the user answers it.
    private Action? OfferResume(TerminalRef terminal, TerminalPrefill prefill)
    {
        if (AgentRecord(terminal) is not { } record) return null;
        return () => Seams.State.OfferResume(new(terminal, record.Kind, record.SessionId ?? ""));
    }

    private void OnResumeAnswered(TerminalRef terminal, string answer) => _ = Task.Run(() => AnswerResume(terminal, answer));

    /// <summary>
    /// Settles a resume offer. Resuming checks machine-wide that nobody has the session open and takes its lock before the
    /// resume command is typed; one open elsewhere stays offered as such, naming the owner. "quit" first ends an owner that is
    /// a stray left by a tereditor instance that no longer runs (never a live instance's, never an ancestor of this tab's
    /// shell), then resumes. A fresh start forgets the record and types the agent's fresh launch. Runs off the UI thread.
    /// </summary>
    internal async Task AnswerResume(TerminalRef terminal, string answer)
    {
        if (Seams.State.Current.ResumeOffers.FirstOrDefault(offer => offer.Terminal == terminal) is not { } offer || Seams.Terminals is not { } terminals) return;
        var record = AgentRecord(terminal);
        if (answer is "resume" or "quit")
        {
            if (record is null || answer == "resume" && offer.OpenElsewhere || answer == "quit" && offer.QuitConfirmation.Length == 0) return;
            if (record.SessionId is { Length: > 0 } id)
            {
                var own = terminals.List().Where(process => process.Terminal == terminal && process.Pid is not null).Select(process => process.Pid!.Value).ToArray();
                var agents = Seams.State.AgentSessions;
                // The agent this tab ran before the restart, if the plugin recorded it: still running, it is this tab's own.
                (int, long)? recorded = record is { AgentPid: { } agentPid, AgentStarted: { } agentStarted } ? (agentPid, agentStarted) : null;
                if (answer == "quit")
                {
                    var stray = await Task.Run(() => agents.Inspect(record.Kind, id, own, recorded));
                    if (stray is { Kind: SessionOwnerKind.Stray, CanQuit: true } && offer.QuitConfirmation.StartsWith($"End pid {stray.Pid} ", StringComparison.Ordinal))
                    {
                        Seams.State.OfferResume(offer with { Progress = $"Ending pid {stray.Pid}..." });
                        Seams.Log("plugins", "info", $"Ending pid {stray.Pid}, a stray owner of the {record.Kind} session {id}, on the user's confirmation.");
                        if (await agents.QuitAsync(record.Kind, id, stray.Pid, own, recorded) is { } failure)
                        {
                            Seams.State.OfferResume(offer with { Progress = $"Could not end pid {stray.Pid}: {failure}" });
                            return;
                        }
                    }
                }
                var (owner, held) = await Task.Run(() => { var found = agents.Inspect(record.Kind, id, own, recorded); return (found, found is null && agents.Hold(terminal, record.Kind, id)); });
                if (!held)
                {
                    Seams.Log("plugins", "info", $"Not resuming the {record.Kind} session {id} in {terminal.TabKey}: {owner?.Describe() ?? "another process took its lock"}");
                    Seams.State.OfferResume(offer with
                    {
                        OpenElsewhere = true,
                        OwnerText = owner?.Describe() ?? "",
                        QuitConfirmation = owner is { CanQuit: true } ? owner.QuitConfirmation() : "",
                        Progress = answer == "quit" ? "The session is still open elsewhere." : ""
                    });
                    return;
                }
            }
            var prefill = Prefill(terminal);
            if (Seams.State.WithdrawResume(known => known == terminal) is null) return;
            if (prefill is { Text.Length: > 0 }) terminals.Write(terminal, prefill.Text + "\r");
            return;
        }
        var fresh = record is null ? null : FreshLaunch(terminal, record);
        if (Seams.State.WithdrawResume(known => known == terminal) is null) return;
        if (record is not null) SetAgentRecord(terminal, null);
        if (fresh is { Length: > 0 }) terminals.Write(terminal, fresh + "\r");
    }

    private string? FreshLaunch(TerminalRef terminal, TerminalAgentRecord record)
    {
        string? fresh = null;
        foreach (var (entry, tables) in Active())
            foreach (var hook in tables.ReviveHooks)
            {
                RevivePrefill? offered = null;
                Guard(entry.Id, () => offered = hook(terminal, record));
                fresh ??= offered?.Fresh;
            }
        return fresh;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Seams.State.WorkspaceRemoved -= ReleaseWorkspaceWatch;
        // A pass wedged in a plugin's activation must not hold shutdown hostage.
        var held = await passes.WaitAsync(Seams.DrainTimeout + Seams.DisposeTimeout);
        try
        {
            IReadOnlyList<PluginEntry> order, cycle;
            lock (gate) (order, cycle) = registry.TopologicalOrder();
            // Every plugin stops before any disposer starts, dependents first, so a dependent's disposer calling
            // into its dependency gets the disabled answer. The disposers are started, not awaited.
            var stopped = order.Reverse().Concat(cycle).Select(entry => (entry.Id, Tables: Stop(entry))).ToArray();
            foreach (var (id, tables) in stopped)
                if (tables is not null) _ = ReleaseAsync(id, tables, dispose: true);
            // No runner outlives the host: each process is ended here, not left to the release still draining.
            await Task.WhenAll(stopped.Select(stop => stop.Tables?.Runner).OfType<Isolation.IsolatedPlugin>().Select(runner => runner.DisposeAsync().AsTask()));
        }
        finally { if (held) passes.Release(); }
        await lifetime.CancelAsync();
        try { await watching; } catch (Exception) { }
        if (Seams.Terminals is { } terminals)
        {
            terminals.EnvironmentContributor = null;
            terminals.EnvironmentPreparer = null;
            terminals.Lifecycle = null;
            terminals.RevivePrefill = null;
            terminals.ReviveGate = null;
            terminals.SessionClosed = null;
        }
        Seams.State.ResumeAnswered -= OnResumeAnswered;
        await Ownership(() => Seams.State.AgentSessions.ReleaseAll());
        Seams.State.PluginNamespaceValidator = null;
        Seams.State.PluginDependents = null;
        Publish();
    }
}