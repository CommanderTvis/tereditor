using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Host.Core.Plugins;

// External plugins in the isolated runtime: one runner process per activation, owned by its
// activation tables from spawn, failed by the next pass when it exits on its own.
public sealed partial class PluginRuntime : IIsolatedUIHost
{
    // Why an enabled external plugin does not run here, or null when the isolation seam runs it.
    private string? ExternalRefusal(PluginEntry entry)
    {
        if (Seams.Isolation is not { } isolation) return ExternalUnsupported;
        if (!Seams.State.Current.Settings.DeveloperMode) return DeveloperModeOff;
        if (isolation.Refusal(entry.Manifest) is { } refusal) return refusal;
        if (Seams.StateDirectory is null || entry.Directory is null) return "This host keeps no plugin files.";
        return Ungranted(entry) is { Count: > 0 } missing ? $"This plugin needs permissions that you have not allowed yet: {string.Join(", ", missing)}." : null;
    }

    private IReadOnlyList<string> Ungranted(PluginEntry entry) => entry.Origin == PluginOrigin.External
        ? PluginAccess.Ungranted(entry.Manifest, entry.Directory, Seams.State.Current.PluginGrants.GetValueOrDefault(entry.Id)) : [];

    // The user's answer names the permissions they read. A manifest read again meanwhile may ask for others: those stay to be asked.
    private PluginGrant? GrantFor(string id, IReadOnlyList<string> agreed)
    {
        lock (gate)
            return registry.Get(id) is { Origin: PluginOrigin.External, Directory: { } directory } entry
                ? new(directory, [.. PluginPermissions.Normalize(entry.Manifest.Permissions).Where(permission => PluginPermissions.Allows([.. agreed], permission))]) : null;
    }

    // What an external plugin's process was, or would be, started with. When it changes, the process starts again: a sandbox cannot be
    // changed from outside.
    private (IReadOnlyList<string> Granted, IReadOnlyList<string> Projects) Access(PluginEntry entry, HostState state)
    {
        var granted = PluginAccess.Granted(entry.Manifest, entry.Directory, state.PluginGrants.GetValueOrDefault(entry.Id));
        return (granted, PluginPermissions.Allows(granted, PluginPermissions.ProjectsRead) ? PluginAccess.ProjectRoots(state, Seams.StateDirectory!) : []);
    }

    private static string Key((IReadOnlyList<string> Granted, IReadOnlyList<string> Projects) access) => string.Join('\n', [.. access.Granted, "", .. access.Projects]);

    /// <summary>Whether a running external plugin was started with access it would not get now.</summary>
    private bool AccessChanged(PluginEntry entry, HostState state)
    {
        lock (gate) return entry is { Origin: PluginOrigin.External, State: PluginStatus.Active, Activation.Access: { } started } && started != Key(Access(entry, state));
    }

    private async Task RestartForAccessAsync()
    {
        List<PluginEntry> external;
        lock (gate) external = [.. registry.All.Where(entry => entry.Origin == PluginOrigin.External)];
        foreach (var entry in external.Where(entry => AccessChanged(entry, Seams.State.Current)))
        {
            Log(entry.Id, "info", "the folders or permissions it has changed; restarting it", null);
            await DeactivateAsync(entry);
        }
    }

    private async Task ActivateIsolatedAsync(PluginEntry entry)
    {
        if (ExternalRefusal(entry) is { } refusal)
        {
            lock (gate) (entry.State, entry.Reason, entry.PassRefused) = (PluginStatus.Refused, refusal, true);
            return;
        }
        var tables = new ActivationTables(registry.NextActivationId());
        if (!Admit(entry, tables)) return;
        var stamp = PluginFiles.Stamp(entry.Directory!);
        var access = Access(entry, Seams.State.Current);
        tables.Access = Key(access);
        IsolatedPlugin runner;
        try
        {
            runner = await IsolatedPlugin.StartAsync(Seams.Isolation!, entry.Manifest, entry.Directory!, Seams.StateDirectory!, access.Granted, access.Projects,
                line => Log(entry.Id, "info", line, null), lifetime.Token);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (ReferenceEquals(entry.Activation, tables)) entry.Activation = null;
                (entry.State, entry.Reason) = (PluginStatus.Failed, error.Message);
            }
            Log(entry.Id, "error", "its process did not start: " + error.Message, null);
            return;
        }
        bool current;
        lock (gate)
        {
            current = ReferenceEquals(entry.Activation, tables);
            if (current) tables.Runner = runner;
        }
        if (!current)
        {
            await runner.DisposeAsync();
            return;
        }
        if (entry.Manifest.Host is not null)
        {
            try { await ActivateHostHalfAsync(entry, tables, runner); }
            catch (Exception error)
            {
                lock (gate)
                {
                    if (ReferenceEquals(entry.Activation, tables)) entry.Activation = null;
                    (entry.State, entry.Reason) = (PluginStatus.Failed, error is TimeoutException or IsoCallException { Error: IsoError.DeadlineExceeded }
                        ? "The plugin's host half did not finish activating in time." : error.Message);
                }
                Log(entry.Id, "error", "its host half did not activate: " + entry.Reason, null);
                await runner.DisposeAsync();
                return;
            }
        }
        lock (gate)
        {
            current = ReferenceEquals(entry.Activation, tables);
            if (current) (entry.State, entry.Reason, entry.Stamp) = (PluginStatus.Active, null, stamp);
        }
        if (!current)
        {
            await runner.DisposeAsync();
            return;
        }
        _ = Task.Run(async () =>
        {
            var reason = await runner.ExitReasonAsync();
            lock (gate)
            {
                if (!ReferenceEquals(entry.Activation, tables) || runner.Requested) return;
                tables.Exit = reason;
            }
            _ = Schedule();
        });
    }

    // The host half in its process: its contract arrives as names, so the host routes its methods, channels and tools as JSON
    // through an ordinary host context, while the typed handlers stay in the process.
    private async Task ActivateHostHalfAsync(PluginEntry entry, ActivationTables tables, IsolatedPlugin runner)
    {
        var description = await runner.DescribeHostAsync(lifetime.Token).WaitAsync(Seams.Isolation!.ActivateTimeout, lifetime.Token);
        var contract = IsolatedHostModule.Describe(entry.Id, description);
        if (PluginRegistry.ContractIntake(contract, entry.Id) is { } refused) throw new InvalidOperationException(refused);
        lock (gate) entry.Module = new IsolatedHostModule(contract);
        RecheckNamespace(entry.Id);
        var context = new PluginHostContext(this, entry, contract, tables);
        var channels = contract.Channels.ToDictionary(channel => channel.Name, channel => (PluginChannel<JsonElement>)channel, StringComparer.Ordinal);
        void Register(HostRegistrations registered)
        {
            foreach (var name in registered.Methods)
                context.Method(new PluginMethod<JsonElement, JsonElement>(name), async (parameters, call, cancellationToken) =>
                    await runner.CallMethodAsync(name, parameters, call.ClientKey, cancellationToken));
            foreach (var tool in registered.Tools)
            {
                var name = tool.Name;
                // The runner refuses this first, with an error in the plugin's own code; the host does not rely on it.
                if (!PluginPermissions.Allows(runner.Granted, PluginPermissions.Agents))
                {
                    Log(entry.Id, "warn", $"tool {name} was refused: it needs the permission \"{PluginPermissions.Agents}\", which the plugin does not have", null);
                    continue;
                }
                JsonObject schema;
                try { schema = JsonNode.Parse(tool.Schema) as JsonObject ?? throw new JsonException("not an object"); }
                catch (JsonException error)
                {
                    Log(entry.Id, "warn", $"tool {name} was refused: its schema is not a JSON object ({error.Message})", null);
                    continue;
                }
                lock (tables.Registration) tables.ToolSchemas = tables.ToolSchemas.SetItem(name, schema);
                context.Tool(new PluginTool<JsonElement>(name, tool.Label, tool.Description, async (arguments, call, cancellationToken) =>
                {
                    var reply = await runner.RunToolAsync(new HostToolCall(name, arguments.GetRawText(), call.Cwd, call.WorkspaceId,
                        call.Terminal is { } terminal ? PluginJson.Serialize(terminal) : null), cancellationToken);
                    return new PluginToolResult(reply.Text) { IsError = reply.IsError };
                }));
            }
        }
        runner.Published = publish =>
        {
            if (!channels.TryGetValue(publish.Channel, out var channel))
            {
                Log(entry.Id, "warn", $"a publish on {publish.Channel} was dropped: its contract declares no such channel", null);
                return;
            }
            JsonElement payload;
            try { payload = JsonDocument.Parse(publish.Payload).RootElement.Clone(); }
            catch (JsonException) { return; }
            context.Publish(channel, payload, publish.ClientKey is { } client ? new PluginCall(client) : null);
        };
        runner.Registered = registered => Guard(entry.Id, () => Register(registered));
        context.OnSettings<JsonObject>(settings => _ = Task.Run(async () =>
        {
            try { await runner.HostSettingsAsync(IsolatedPlugin.Settings(PluginJson.SerializeToElement(settings))); }
            catch (Exception error) when (error is IsoCallException or IOException or ObjectDisposedException) { Log(entry.Id, "warn", "its settings did not reach its process: " + error.Message, null); }
        }));
        var stored = Seams.State.Current.PluginSettings.TryGetValue(entry.Id, out var space) ? space : (JsonElement?)null;
        Register(await runner.ActivateHostAsync(IsolatedPlugin.Settings(stored), Seams.Isolation!.ActivateTimeout, lifetime.Token));
        runner.HostActive = true;
    }

    // A runner that exited on its own fails its plugin: the activation stops routing and is released, and the state
    // stays failed with the reason until the user retries, which starts a new process.
    private async Task FailExitedAsync()
    {
        List<(PluginEntry Entry, ActivationTables Tables)> exited = [];
        lock (gate)
            foreach (var entry in registry.All)
                if (entry.Activation is { Exit: { } reason } tables)
                {
                    entry.Activation = null;
                    (entry.State, entry.Reason) = (PluginStatus.Failed, reason);
                    exited.Add((entry, tables));
                }
        foreach (var (entry, tables) in exited)
        {
            Log(entry.Id, "error", tables.Exit!, null);
            await ReleaseAsync(entry.Id, tables, dispose: false);
        }
        if (exited.Count > 0) Publish();
    }

    public ValueTask<IIsolatedUISession> OpenAsync(string pluginId, string clientKey, CancellationToken cancellationToken = default) =>
        OpenAsync(pluginId, clientKey, sharedFrames: false, cancellationToken);

    /// <summary>
    /// The UI host for a client in this process (the app's own host): its surfaces' frames come through shared memory
    /// rather than as tiles on the plugin's channel.
    /// </summary>
    public IIsolatedUIHost Local => localUI ??= new LocalUIHost(this);

    private IIsolatedUIHost? localUI;

    private sealed class LocalUIHost(PluginRuntime runtime) : IIsolatedUIHost
    {
        public ValueTask<IIsolatedUISession> OpenAsync(string pluginId, string clientKey, CancellationToken cancellationToken = default) =>
            runtime.OpenAsync(pluginId, clientKey, sharedFrames: true, cancellationToken);
    }

    private async ValueTask<IIsolatedUISession> OpenAsync(string pluginId, string clientKey, bool sharedFrames, CancellationToken cancellationToken)
    {
        await started.WaitAsync(cancellationToken);
        IsolatedPlugin? runner;
        lock (gate) runner = registry.Get(pluginId) is { State: PluginStatus.Active, Activation.Runner: { } running } ? running : null;
        if (runner is null) throw new InvalidOperationException($"Plugin {pluginId} is not running in its own process.");
        var stored = Seams.State.Current.PluginSettings.TryGetValue(pluginId, out var space) ? space : (System.Text.Json.JsonElement?)null;
        return await runner.OpenAsync(IsolatedPlugin.Settings(stored), clientKey, cancellationToken, sharedFrames);
    }

    /// <summary>A surface the host's relay holds for an external plugin, by the number it gave it, for the checks.</summary>
    internal UiSessionRelay.RelaySurface? Surface(string pluginId, int number)
    {
        IsolatedPlugin? runner;
        lock (gate) runner = registry.Get(pluginId)?.Activation?.Runner;
        return runner?.Surface(number);
    }

    /// <summary>The working set of an external plugin's runner as the host's watch last saw it, while it has one.</summary>
    internal long? RunnerMemory(string pluginId)
    {
        lock (gate) return registry.Get(pluginId)?.Activation?.Runner?.WorkingSet;
    }

    /// <summary>The process id of an external plugin's runner, while it has one.</summary>
    internal int? RunnerPid(string pluginId)
    {
        lock (gate) return registry.Get(pluginId)?.Activation?.Runner?.Pid;
    }
}