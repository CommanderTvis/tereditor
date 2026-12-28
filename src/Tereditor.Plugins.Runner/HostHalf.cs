using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Plugins.Runner;

/// <summary>
/// An external plugin's host half in its own process (Developer Mode). The plugin gets the generated
/// <see cref="IsolatedPluginHostContext"/>; what it implements is local to the process
/// (<see cref="IPluginHostContextLocal"/>): its id, log, directories, state files and settings, and its own methods,
/// channels and tools, kept here with their typed handlers. The host learns only names, JSON and schemas
/// (<see cref="RunnerPlugin"/>). The UI half in the same process reaches these methods and channels directly.
/// </summary>
internal sealed class HostHalf(IsolationPeer peer, IIsolatedRuntime runtime, RunnerInit init, PluginHostModule module) : IPluginHostContextLocal
{
    private delegate ValueTask<JsonElement> Handler(JsonElement parameters, PluginCall call, CancellationToken cancellationToken);

    private readonly ConcurrentDictionary<string, Handler> methods = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginToolDefinition> tools = new(StringComparer.Ordinal);
    private readonly List<Action<string>> settingsObservers = [];
    private readonly List<LocalSubscriber> subscribers = [];
    private string settings = "{}";
    private int activated, answered;
    private PluginDisposer? disposer;

    /// <summary>A subscription of the UI half in this process: its channel, key and client, and how its payloads reach it.</summary>
    internal sealed record LocalSubscriber(string Channel, JsonElement? Key, string ClientKey, Action<JsonElement> Deliver);

    public PluginContract Contract { get; } = module.Contract;

    public string Id => init.PluginId;

    public IPluginLogger Log { get; } = new Logger();

    public string? AssetsDirectory => init.Assets.Length == 0 ? null : Path.GetFullPath(Path.Combine(init.Directory, init.Assets));

    public string? StateDirectory => init.StateDirectory.Length == 0 ? null : init.StateDirectory;

    /// <summary>The contract as names, for the host to route by.</summary>
    public HostDescription Describe() => new(Contract.WireVersion, [.. Contract.Methods.Select(method => method.Name)],
        [.. Contract.Channels.Select(channel => new HostChannel(channel.Name, channel.Kind == PluginChannelKind.State ? "state" : "event", channel.Snapshot, [.. channel.Key]))]);

    /// <summary>Activates the module once, and answers what it registered.</summary>
    public async Task<HostRegistrations> ActivateAsync(HostActivation request)
    {
        if (Interlocked.Exchange(ref activated, 1) != 0) throw new IsoCallException(IsoError.InvalidParams, "The host half is already active.");
        Volatile.Write(ref settings, request.Settings);
        if (module.Json is { } json) PluginJson.Register(json);
        IPluginHostContext context = new IsolatedPluginHostContext(runtime, 0, this);
        disposer = await module.ActivateAsync(context);
        var registered = new HostRegistrations([.. methods.Keys.Order(StringComparer.Ordinal)], [.. tools.Values.Select(Describe)]);
        // From here a registration goes to the host on its own; one made during activation is in this answer.
        Volatile.Write(ref answered, 1);
        return registered;
    }

    public async Task DisposeAsync()
    {
        lock (settingsObservers) settingsObservers.Clear();
        if (Interlocked.Exchange(ref disposer, null) is { } dispose)
        {
            try { await dispose(); }
            catch (Exception error) { Log.Error("The host half's disposer threw: " + error.Message); }
        }
    }

    /// <summary>Calls one of the plugin's methods for a client: from the host, or from the UI half in this process.</summary>
    public async ValueTask<JsonElement> CallAsync(string method, JsonElement parameters, string clientKey, CancellationToken cancellationToken)
    {
        if (!methods.TryGetValue(method, out var handler))
            throw new PluginCallException(PluginCallError.Unknown, $"Plugin {Id} registered no handler for {PluginIdentity.MethodName(Id, method)}");
        return await handler(parameters, new PluginCall(clientKey), cancellationToken);
    }

    public async ValueTask<HostToolReply> RunToolAsync(HostToolCall call, CancellationToken cancellationToken)
    {
        if (!tools.TryGetValue(call.Tool, out var tool)) return new($"{call.Tool} is not a tool of {Id}.", true);
        JsonElement arguments;
        try { arguments = JsonDocument.Parse(call.Arguments).RootElement.Clone(); }
        catch (JsonException error) { return new($"Invalid arguments for {call.Tool}: {error.Message}", true); }
        var terminal = call.Terminal is { Length: > 0 } json ? PluginJson.Deserialize<TerminalRef>(json) : null;
        try
        {
            var result = await tool.RunAsync(arguments, new PluginToolContext(call.Cwd, call.WorkspaceId, terminal), cancellationToken);
            return new(result.Text, result.IsError);
        }
        catch (JsonException error) { return new($"Invalid arguments for {call.Tool}: {error.Message}", true); }
    }

    /// <summary>Takes the settings namespace the host stored and tells the plugin's observers.</summary>
    public void SettingsChanged(string json)
    {
        Volatile.Write(ref settings, json);
        Action<string>[] observers;
        lock (settingsObservers) observers = [.. settingsObservers];
        foreach (var observer in observers)
        {
            try { observer(json); }
            catch (Exception error) { Log.Error("A settings observer threw: " + error.Message); }
        }
    }

    /// <summary>Subscribes the UI half in this process to one of the plugin's channels.</summary>
    public IDisposable Subscribe(LocalSubscriber subscriber)
    {
        lock (subscribers) subscribers.Add(subscriber);
        return new Subscription(() => { lock (subscribers) subscribers.Remove(subscriber); });
    }

    public void Method<TParams, TResult>(PluginMethod<TParams, TResult> method, Func<TParams, PluginCall, CancellationToken, ValueTask<TResult>> handler)
    {
        if (Contract.Methods.All(declared => declared.Name != method.Name))
            throw new InvalidOperationException($"plugin {Id} registers method \"{method.Name}\", which its contract does not declare");
        methods[method.Name] = async (parameters, call, cancellationToken) =>
        {
            TParams typed;
            try { typed = PluginJson.Convert<TParams>(parameters); }
            catch (JsonException error)
            {
                throw new PluginCallException(PluginCallError.InvalidParams, $"Invalid params for {PluginIdentity.MethodName(Id, method.Name)}: {error.Message}");
            }
            return PluginJson.SerializeToElement(await handler(typed, call, cancellationToken));
        };
        if (Volatile.Read(ref answered) != 0) peer.OneWay(RunnerPlugin.Register, RunnerPlugin.Encode(new HostRegistrations([method.Name], [])));
    }

    public void Publish<TPayload>(PluginChannel<TPayload> channel, TPayload payload, PluginCall? target = null)
    {
        var json = PluginJson.SerializeToElement(payload);
        peer.OneWay(RunnerPlugin.Publish, RunnerPlugin.Encode(new HostPublish(channel.Name, json.GetRawText(), target?.ClientKey)));
        LocalSubscriber[] reached;
        lock (subscribers)
            reached = [.. subscribers.Where(subscriber => subscriber.Channel == channel.Name && (target is null || target.ClientKey == subscriber.ClientKey) && Matches(subscriber.Key, json))];
        foreach (var subscriber in reached)
        {
            try { subscriber.Deliver(json); }
            catch (Exception error) { Log.Error("A subscriber threw: " + error.Message); }
        }
    }

    // A keyed subscription takes a payload whose key fields equal its own.
    private static bool Matches(JsonElement? key, JsonElement payload)
    {
        if (key is not { ValueKind: JsonValueKind.Object } scope) return true;
        if (payload.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in scope.EnumerateObject())
            if (!payload.TryGetProperty(field.Name, out var value) || !JsonElement.DeepEquals(value, field.Value)) return false;
        return true;
    }

    public void Tool(PluginToolDefinition definition)
    {
        if (init.Granted?.Contains(PluginPermissions.Agents) != true)
            throw new InvalidOperationException($"The tool {definition.Name} needs the permission \"{PluginPermissions.Agents}\". Add it to \"permissions\" in {PluginManifest.FileName}.");
        PluginJson.TypeInfo(definition.ParametersType);
        tools[definition.Name] = definition;
        if (Volatile.Read(ref answered) != 0) peer.OneWay(RunnerPlugin.Register, RunnerPlugin.Encode(new HostRegistrations([], [Describe(definition)])));
    }

    private static HostTool Describe(PluginToolDefinition tool) => new(tool.Name, tool.Label, tool.Description, Schema(tool.ParametersType).ToJsonString());

    // The same schema the host derives for a builtin's tool, from the plugin's own types, which only this process has.
    private static JsonObject Schema(Type type)
    {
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

    public T Settings<T>() where T : class => Read<T>(Volatile.Read(ref settings));

    // The host keeps an external plugin's settings unchecked, so stored ones the plugin's type no longer reads (a field
    // renamed or retyped) fall back to its defaults, with a warning, rather than throwing at every read.
    private T Read<T>(string json) where T : class
    {
        try { return PluginJson.Deserialize<T>(json) ?? PluginJson.Deserialize<T>("{}")!; }
        catch (JsonException error)
        {
            Log.Warn($"The stored settings do not fit {typeof(T).Name}, so the defaults are used: {error.Message}");
            return PluginJson.Deserialize<T>("{}")!;
        }
    }

    public void OnSettings<T>(Action<T> handler) where T : class
    {
        Action<string> observer = json => handler(Read<T>(json));
        lock (settingsObservers) settingsObservers.Add(observer);
    }

    public T ReadState<T>(string name, T fallback)
    {
        var type = PluginJson.TypeInfo<T>();
        if (StatePath(name) is not { } path) return fallback;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? fallback; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return fallback; }
    }

    public void WriteState<T>(string name, T value)
    {
        var path = StatePath(name) ?? throw new InvalidOperationException("This host keeps no plugin state.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, PluginJson.Serialize(value));
        File.Move(temporary, path, overwrite: true);
    }

    // <stateDir>/plugin-state/<id>/<name>.json, the host's PluginIdentity.StateFile.
    private string? StatePath(string name)
    {
        if (init.PluginStateDirectory.Length == 0) return null;
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"\"{name}\" is not a state file name.", nameof(name));
        return Path.Combine(init.PluginStateDirectory, name + ".json");
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }

    /// <summary>Writes to standard error, which the host reads into the plugin's log.</summary>
    private sealed class Logger : IPluginLogger
    {
        private static void Write(string level, string message, IReadOnlyDictionary<string, string>? fields) =>
            Console.Error.WriteLine($"[{level}] {message}" + (fields is null ? "" : " " + string.Join(" ", fields.Select(field => field.Key + "=" + field.Value))));

        public void Debug(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("debug", message, fields);
        public void Info(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("info", message, fields);
        public void Warn(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("warn", message, fields);
        public void Error(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("error", message, fields);
    }
}