using System.Collections.Immutable;
using System.Text.Json;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core.Plugins;

internal delegate ValueTask<object?> MethodHandler(object parameters, PluginCall call, CancellationToken cancellationToken);

/// <summary>
/// Everything one activation registered, torn down as a unit. Its in-flight counter is what deactivation
/// drains: entering a call increments it, leaving decrements it, and reaching zero releases every waiter.
/// </summary>
internal sealed class ActivationTables(long id)
{
    private readonly Lock gate = new();
    private int inFlight;
    private TaskCompletionSource? drained;

    public long Id { get; } = id;
    public PluginDisposer? Disposer { get; set; }
    private volatile bool stopping;
    /// <summary>From the moment the activation loses its place until its disposer ended: it may still save its state, nothing else.</summary>
    public bool Stopping { get => stopping; set => stopping = value; }
    public ImmutableDictionary<string, MethodHandler> Methods { get; set; } = ImmutableDictionary<string, MethodHandler>.Empty;
    public Func<PluginHttpRequest, CancellationToken, ValueTask<PluginHttpResponse>>? Route { get; set; }
    public ImmutableList<PluginToolDefinition> Tools { get; set; } = [];
    /// <summary>The parameters' schema of a tool whose types live in an external plugin's process, by tool name.</summary>
    public ImmutableDictionary<string, System.Text.Json.Nodes.JsonObject> ToolSchemas { get; set; } = ImmutableDictionary<string, System.Text.Json.Nodes.JsonObject>.Empty;
    public ImmutableList<Func<TerminalRef, IReadOnlyDictionary<string, string>>> Environment { get; set; } = [];
    public ImmutableList<EnvironmentProvider> EnvironmentProviders { get; set; } = [];
    public IWorkspaceEnvironmentPolicy? EnvironmentPolicy { get; set; }
    public RepoHostProvider? RepoHost { get; set; }
    public ImmutableList<Action<BranchStatusEvent>> BranchStatusObservers { get; set; } = [];
    public ImmutableList<Action<string, IReadOnlyList<WorkspaceEnvironmentFact>>> EnvironmentObservers { get; set; } = [];
    public ImmutableList<Func<string, IReadOnlyList<string>>> ExternalFiles { get; set; } = [];
    public ImmutableList<Func<string, IReadOnlyList<string>>> ReadOnlyExternalFiles { get; set; } = [];
    public ImmutableList<Action<TerminalEvent>> TerminalObservers { get; set; } = [];
    public ImmutableList<Func<IReadOnlyList<AgentSession>>> AgentSessionSources { get; set; } = [];
    public ImmutableList<Func<string, IReadOnlyList<AgentSkillFolder>>> AgentSkillFolderSources { get; set; } = [];
    public ImmutableList<Func<string, AgentLaunchContribution?>> LaunchContributors { get; set; } = [];
    public ImmutableList<Func<ValueTask>> UserDisabled { get; set; } = [];
    public ImmutableList<Func<TerminalRef, TerminalAgentRecord, RevivePrefill?>> ReviveHooks { get; set; } = [];
    public ImmutableList<Action<WorkspaceEvent>> WorkspaceObservers { get; set; } = [];
    public ImmutableList<Action<WorkspaceFilesChanged>> FileObservers { get; set; } = [];
    public ImmutableList<PromptContribution> Prompts { get; set; } = [];
    public ImmutableList<LanguageServerSpec> LanguageServers { get; set; } = [];
    public ImmutableList<Action<JsonElement>> SettingsObservers { get; set; } = [];
    public ImmutableList<Action<bool>> LanguageObservers { get; set; } = [];
    public ImmutableList<Action> ToolObservers { get; set; } = [];
    // Dependency subscriptions and workspace watches, released when the activation ends.
    public ImmutableList<IDisposable> Resources { get; set; } = [];
    /// <summary>An external plugin's runner process, which this activation owns from spawn and ends when it ends.</summary>
    public Isolation.IsolatedPlugin? Runner { get; set; }
    /// <summary>The permissions and folders an external plugin's process was started with, as one text to compare.</summary>
    public string? Access { get; set; }
    /// <summary>Why the runner exited on its own, once it has; the next pass fails the plugin with it.</summary>
    public string? Exit { get; set; }
    public Dictionary<string, (string Project, IDisposable Lease)> WorkspaceWatches { get; } = new(StringComparer.Ordinal);
    public Lock Registration { get; } = new();

    public void Enter()
    {
        lock (gate) inFlight++;
    }

    public void Leave()
    {
        TaskCompletionSource? release = null;
        lock (gate)
            if (--inFlight == 0) (release, drained) = (drained, null);
        release?.TrySetResult();
    }

    /// <summary>Completes when nothing is in flight, or false when the timeout elapsed first.</summary>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        Task waiter;
        lock (gate)
        {
            if (inFlight == 0) return true;
            waiter = (drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        return await Task.WhenAny(waiter, Task.Delay(timeout)) == waiter;
    }
}

internal sealed class PluginEntry(PluginManifest manifest, PluginOrigin origin)
{
    public PluginManifest Manifest { get; set; } = manifest;
    public PluginOrigin Origin { get; } = origin;
    public string? Directory { get; set; }
    public PluginHostModule? Module { get; set; }
    public PluginStatus State { get; set; } = PluginStatus.Disabled;
    public string? Reason { get; set; }
    // Refused by the last pass, for a dependency or as an external plugin, rather than for its manifest, contract or a
    // cycle: each pass decides again.
    public bool PassRefused { get; set; }
    public ActivationTables? Activation { get; set; }
    /// <summary>An external plugin's files as its running process loaded them, so a reload restarts it only when they changed.</summary>
    public string? Stamp { get; set; }
    public string Id => Manifest.Id;
    public int WireVersion => Module?.Contract.WireVersion ?? Manifest.WireVersion;

    public PluginRosterEntry Roster() => new(Id, Manifest.Label, Manifest.Icon, Manifest.Version, WireVersion, Origin, State)
    {
        Description = Manifest.Description,
        Category = Manifest.Category,
        Support = Manifest.Support,
        ManagedDownload = Manifest.ManagedDownload,
        Reason = Reason,
        DependsOn = Manifest.DependsOn.Select(dependency => dependency.Id).ToArray(),
        AgentRouting = Manifest.AgentRouting,
        Contributes = Manifest.Contributes,
        Channels = Module?.Contract.Channels.ToDictionary(channel => channel.Name, channel => new PluginRosterChannel(channel.Kind, channel.Snapshot, channel.Key.ToArray()))
            ?? new Dictionary<string, PluginRosterChannel>(),
        Assets = Manifest.Assets,
        Permissions = Origin == PluginOrigin.External ? PluginPermissions.Normalize(Manifest.Permissions) : []
    };
}

/// <summary>The known plugins in registration order. Callers hold the runtime's lock.</summary>
internal sealed class PluginRegistry
{
    private readonly List<PluginEntry> entries = [];
    private long activations;

    public long NextActivationId() => Interlocked.Increment(ref activations);

    public IReadOnlyList<PluginEntry> All => entries;

    public PluginEntry? Get(string id) => entries.FirstOrDefault(entry => entry.Id == id);

    public PluginEntry? ByDirectory(string directory) => entries.FirstOrDefault(entry => entry.Directory == directory);

    public void Add(PluginEntry entry)
    {
        entries.RemoveAll(existing => existing.Id == entry.Id);
        entries.Add(entry);
    }

    public void Remove(PluginEntry entry) => entries.Remove(entry);

    public static string RefusedKey(string directory) => "__refused:" + Path.GetFileName(directory);

    public static PluginManifest Placeholder(string key) => new(key, key, "puzzle-2-line", "0.0.0", PluginApi.Generation, 0);

    /// <summary>Dependencies before dependents; whatever a cycle keeps out of the order is returned separately.</summary>
    public (IReadOnlyList<PluginEntry> Order, IReadOnlyList<PluginEntry> Cycle) TopologicalOrder()
    {
        var known = entries.ToDictionary(entry => entry.Id);
        var remaining = entries.ToDictionary(entry => entry.Id, entry => entry.Manifest.DependsOn.Count(dependency => known.ContainsKey(dependency.Id)));
        var order = new List<PluginEntry>();
        var queue = new Queue<PluginEntry>(entries.Where(entry => remaining[entry.Id] == 0));
        while (queue.TryDequeue(out var next))
        {
            order.Add(next);
            foreach (var dependent in entries.Where(entry => entry.Manifest.DependsOn.Any(dependency => dependency.Id == next.Id)))
                if (--remaining[dependent.Id] == 0) queue.Enqueue(dependent);
        }
        return (order, entries.Where(entry => !order.Contains(entry)).ToArray());
    }

    /// <summary>Every plugin that depends on <paramref name="id"/>, directly or through another.</summary>
    public IReadOnlyList<string> Dependents(string id)
    {
        var found = new List<string>();
        var queue = new Queue<string>([id]);
        while (queue.TryDequeue(out var current))
            foreach (var entry in entries.Where(entry => entry.Manifest.DependsOn.Any(dependency => dependency.Id == current)))
                if (entry.Id != id && !found.Contains(entry.Id)) { found.Add(entry.Id); queue.Enqueue(entry.Id); }
        return found;
    }

    /// <summary>
    /// What <see cref="PluginContract"/>'s shape cannot rule out: duplicate names, a snapshot method the
    /// contract does not declare, a declared type its JSON context does not cover, a settings type claiming
    /// <c>enabled</c>, and a contract for another id.
    /// </summary>
    public static string? ContractIntake(PluginContract contract, string manifestId)
    {
        if (contract.Id != manifestId) return $"plugin {manifestId} loaded a contract for \"{contract.Id}\"";
        if (contract.Methods.GroupBy(method => method.Name).FirstOrDefault(group => group.Count() > 1) is { } method)
            return $"plugin {contract.Id} declares method \"{method.Key}\" twice";
        if (contract.Channels.GroupBy(channel => channel.Name).FirstOrDefault(group => group.Count() > 1) is { } channel)
            return $"plugin {contract.Id} declares channel \"{channel.Key}\" twice";
        foreach (var state in contract.Channels.Where(channel => channel.Kind == PluginChannelKind.State))
            if (contract.Methods.All(method => method.Name != state.Snapshot))
                return $"plugin {contract.Id} channel \"{state.Name}\" names unknown snapshot method \"{state.Snapshot}\"";
        foreach (var type in DeclaredTypes(contract))
            if (Uncovered(type) is { } missing) return $"plugin {contract.Id} declares {type.Name}, which has no JSON metadata: {missing}";
        if (contract.SettingsType is { } settings &&
            PluginJson.Options.GetTypeInfo(settings).Properties.Any(property => property.Name is "enabled" or PluginSuspension.Key))
            return $"plugin {contract.Id} settings type may not declare \"enabled\" or \"{PluginSuspension.Key}\"";
        return null;
    }

    /// <summary>Every type a contract exchanges: method params and results, channel payloads and the settings type.</summary>
    public static IEnumerable<Type> DeclaredTypes(PluginContract contract) =>
        contract.Methods.SelectMany(method => new[] { method.ParamsType, method.ResultType })
            .Concat(contract.Channels.Select(channel => channel.PayloadType))
            .Concat(contract.SettingsType is { } settings ? [settings] : [])
            .Distinct();

    /// <summary>Why <see cref="PluginJson.Options"/> cannot serialize <paramref name="type"/>, or null when it can.</summary>
    public static string? Uncovered(Type type)
    {
        try
        {
            PluginJson.TypeInfo(type);
            return null;
        }
        catch (NotSupportedException error) { return error.Message; }
    }
}