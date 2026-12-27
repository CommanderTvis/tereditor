using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>One surface: its catalog, component definitions (an adjacency list), data model and routed agent calls.</summary>
public sealed class A2uiSurface(string id, string? catalogId, bool sendDataModel)
{
    public string Id { get; } = id;

    /// <summary>The default catalog; fixed once the surface exists.</summary>
    public string? CatalogId { get; } = catalogId;

    public bool SendDataModel { get; } = sendDataModel;

    public JsonObject? Metadata { get; internal set; }

    /// <summary>The component definitions by id, as last sent (each replaced whole by a later definition).</summary>
    public Dictionary<string, JsonObject> Components { get; } = new(StringComparer.Ordinal);

    /// <summary>The data model's root object.</summary>
    public JsonObject Data { get; internal set; } = [];

    /// <summary>Routed agent calls by their canonical key (catalog, name, arguments) for reactive sharing.</summary>
    public Dictionary<string, A2uiAgentCall> AgentCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>Bumps on every change of this surface.</summary>
    public long Revision { get; internal set; }
}

/// <summary>
/// The renderer's protocol state for one owner (a terminal's agent, a chat reply): surfaces in creation order, the
/// processing of agent-to-renderer messages with validation, two-way data writes, and the renderer-to-agent messages
/// that result (errors, function responses, routed calls, actions). Not thread-safe: one caller at a time.
/// </summary>
public sealed class A2uiSession : IA2uiEffects
{
    private readonly List<A2uiSurface> surfaces = [];
    private readonly List<JsonObject> outbox = [];
    private readonly Dictionary<string, (string SurfaceId, string Key)> callIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> deleted = new(StringComparer.Ordinal);
    private long calls;

    public A2uiSession(IReadOnlyDictionary<string, A2uiCatalog>? catalogs = null, Action<string>? openUrl = null, string? callPrefix = null)
    {
        Catalogs = catalogs ?? new Dictionary<string, A2uiCatalog> { [A2uiCatalog.Basic.CatalogId] = A2uiCatalog.Basic };
        Evaluator = new A2uiEvaluator(Catalogs, this);
        OpenUrlHandler = openUrl;
        CallPrefix = callPrefix ?? "call";
    }

    public IReadOnlyDictionary<string, A2uiCatalog> Catalogs { get; }

    public A2uiEvaluator Evaluator { get; }

    /// <summary>Opens a checked http(s) URL; null leaves openUrl a no-op.</summary>
    public Action<string>? OpenUrlHandler { get; set; }

    /// <summary>The prefix of function call ids this session mints, so two renderers of one owner never collide.</summary>
    public string CallPrefix { get; set; }

    /// <summary>The surfaces in creation order.</summary>
    public IReadOnlyList<A2uiSurface> Surfaces => surfaces;

    /// <summary>Raised after any change: a processed message, a write, an agent answer, a restored snapshot.</summary>
    public event Action? Changed;

    public A2uiSurface? Surface(string id) => surfaces.FirstOrDefault(surface => surface.Id == id);

    /// <summary>Takes the renderer-to-agent messages produced since the last call (errors, responses, routed calls, actions).</summary>
    public IReadOnlyList<JsonObject> TakeOutbox()
    {
        var taken = outbox.ToArray();
        outbox.Clear();
        return taken;
    }

    private void Send(string key, JsonObject body) => outbox.Add(new JsonObject { ["version"] = A2uiProtocol.Version, [key] = body });

    private void Error(string code, string message, string? surfaceId = null, string? path = null, string? functionCallId = null)
    {
        // Paths point into the message's body, the way the protocol reports them ("/components/0/text").
        if (path is not null && MessageKeys.FirstOrDefault(key => path.StartsWith("/" + key + "/", StringComparison.Ordinal)) is { } kind) path = path[(kind.Length + 1)..];
        var body = new JsonObject { ["code"] = code, ["message"] = message };
        if (functionCallId is not null) body["functionCallId"] = functionCallId;
        else body["surfaceId"] = surfaceId ?? "";
        if (path is not null) body["path"] = path;
        Send("error", body);
    }

    private void Notify() => Changed?.Invoke();

    /// <summary>Processes messages in arrival order. Returns the renderer-to-agent messages they produced.</summary>
    public IReadOnlyList<JsonObject> Process(IEnumerable<JsonNode?> messages)
    {
        var start = outbox.Count;
        var any = false;
        var index = 0;
        foreach (var message in messages)
        {
            if (index++ >= A2uiProtocol.MaxMessages) { Error("VALIDATION_FAILED", $"More than {A2uiProtocol.MaxMessages} messages in one delivery.", path: "/"); break; }
            try { any |= ProcessOne(message); }
            catch (A2uiException error) { Error(error.Code == "EXPRESSION_ERROR" ? "VALIDATION_FAILED" : error.Code, error.Message, path: "/"); }
        }
        if (any) Notify();
        return outbox.Skip(start).ToArray();
    }

    /// <summary>Parses and processes a payload (JSON array, one object, or JSON Lines).</summary>
    public IReadOnlyList<JsonObject> ProcessPayload(string payload)
    {
        var (messages, error) = A2uiProtocol.ParsePayload(payload);
        if (error is null) return Process(messages);
        Error("VALIDATION_FAILED", error, path: "/");
        return [outbox[^1]];
    }

    private static readonly string[] MessageKeys = ["createSurface", "updateComponents", "updateDataModel", "deleteSurface", "callRendererFunction", "agentFunctionResponse"];

    private bool ProcessOne(JsonNode? node)
    {
        if (node is not JsonObject message) { Error("VALIDATION_FAILED", "A message must be a JSON object.", path: "/"); return false; }
        if (A2uiProtocol.Depth(message) > A2uiProtocol.MaxDepth) { Error("RECURSION_LIMIT_EXCEEDED", $"Global recursion limit exceeded: the message nests deeper than {A2uiProtocol.MaxDepth} levels.", path: "/"); return false; }
        var kinds = message.Select(pair => pair.Key).Where(key => key != "version").ToArray();
        var surfaceHint = kinds.Length == 1 && message[kinds[0]] is JsonObject inner && inner["surfaceId"] is JsonValue hint && hint.GetValueKind() == JsonValueKind.String ? hint.GetValue<string>() : null;
        var version = message["version"] is JsonValue versionValue && versionValue.GetValueKind() == JsonValueKind.String ? versionValue.GetValue<string>() : null;
        if (version != A2uiProtocol.Version)
        {
            Error("VALIDATION_FAILED", version is null ? "The message has no \"version\": \"1.0\"." : $"A2UI version \"{version}\" is not supported: this renderer accepts 1.0 only (0.9.x is not accepted).", surfaceHint, "/version");
            return false;
        }
        if (kinds.Length != 1 || !MessageKeys.Contains(kinds[0]))
        {
            Error("VALIDATION_FAILED", $"A message must hold exactly one of {string.Join(", ", MessageKeys)}; found {(kinds.Length == 0 ? "none" : string.Join(", ", kinds))}.", surfaceHint, "/");
            return false;
        }
        if (message[kinds[0]] is not JsonObject body) { Error("VALIDATION_FAILED", $"{kinds[0]} must be an object.", surfaceHint, "/" + kinds[0]); return false; }
        return kinds[0] switch
        {
            "createSurface" => CreateSurface(body),
            "updateComponents" => UpdateComponents(body),
            "updateDataModel" => UpdateDataModel(body),
            "deleteSurface" => DeleteSurface(body),
            "callRendererFunction" => CallRendererFunction(body),
            _ => AgentFunctionResponse(body)
        };
    }

    private static string? Text(JsonObject body, string key) => body[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private bool Unknown(JsonObject body, string message, string? surfaceId, params string[] allowed)
    {
        var extra = body.Select(pair => pair.Key).FirstOrDefault(key => !allowed.Contains(key));
        if (extra is null) return false;
        Error("VALIDATION_FAILED", $"{message} has an unknown property '{extra}'.", surfaceId, $"/{message}/{JsonPointer.Escape(extra)}");
        return true;
    }

    private string? SurfaceIdOf(JsonObject body, string message)
    {
        var id = Text(body, "surfaceId");
        if (string.IsNullOrEmpty(id) || id.Length > 256) { Error("VALIDATION_FAILED", $"{message} needs a surfaceId string.", id, $"/{message}/surfaceId"); return null; }
        return id;
    }

    private A2uiSurface? Existing(string id, string message)
    {
        var surface = Surface(id);
        if (surface is null) Error("INTEGRITY_ERROR", $"{message}: surface '{id}' does not exist{(deleted.Contains(id) ? " (it was deleted)" : "")}; send createSurface first.", id);
        return surface;
    }

    private bool CreateSurface(JsonObject body)
    {
        if (SurfaceIdOf(body, "createSurface") is not { } id) return false;
        if (body.ContainsKey("theme")) { Error("VALIDATION_FAILED", "A2UI 1.0 has no theme: createSurface must not carry 'theme'. The app's own theme styles every surface.", id, "/createSurface/theme"); return false; }
        if (Unknown(body, "createSurface", id, "surfaceId", "catalogId", "sendDataModel", "components", "dataModel", "metadata")) return false;
        if (Surface(id) is not null) { Error("INTEGRITY_ERROR", $"Surface '{id}' already exists; delete it before creating it again.", id); return false; }
        if (surfaces.Count >= A2uiProtocol.MaxSurfaces) { Error("VALIDATION_FAILED", $"At most {A2uiProtocol.MaxSurfaces} surfaces may be open at once; delete one first.", id, "/createSurface"); return false; }
        if (body["catalogId"] is { } catalogNode && catalogNode.GetValueKind() != JsonValueKind.String) { Error("VALIDATION_FAILED", "catalogId must be a string.", id, "/createSurface/catalogId"); return false; }
        if (body["sendDataModel"] is { } flag && flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) { Error("VALIDATION_FAILED", "sendDataModel must be a boolean.", id, "/createSurface/sendDataModel"); return false; }
        if (body["dataModel"] is { } dataNode && dataNode is not JsonObject) { Error("VALIDATION_FAILED", "dataModel must be an object.", id, "/createSurface/dataModel"); return false; }
        if (body["metadata"] is { } metadata && !ValidMetadata(metadata, id, "/createSurface/metadata")) return false;
        var catalogId = Text(body, "catalogId");
        if (catalogId is not null && !Catalogs.ContainsKey(catalogId))
            Error("CATALOG_NOT_FOUND", $"Catalog not found: {catalogId}. This renderer supports {string.Join(", ", Catalogs.Keys)}.", id);
        var surface = new A2uiSurface(id, catalogId, body["sendDataModel"]?.GetValue<bool>() ?? false) { Metadata = body["metadata"]?.DeepClone() as JsonObject };
        if (body["dataModel"] is JsonObject data)
        {
            if (Encoding.UTF8.GetByteCount(data.ToJsonString()) > A2uiProtocol.MaxDataModelBytes) { Error("VALIDATION_FAILED", "The data model is too large.", id, "/createSurface/dataModel"); return false; }
            surface.Data = (JsonObject)data.DeepClone();
        }
        surfaces.Add(surface);
        deleted.Remove(id);
        if (body["components"] is { } components) ApplyComponents(surface, components, "/createSurface/components");
        surface.Revision++;
        return true;
    }

    private bool ValidMetadata(JsonNode metadata, string? surfaceId, string path)
    {
        if (metadata is not JsonObject obj || obj.Any(pair => pair.Key != "extensions") || (obj["extensions"] is { } extensions && (extensions is not JsonObject map || map.Any(pair => !A2uiProtocol.IsIdentifier(pair.Key)))))
        {
            Error("VALIDATION_FAILED", "metadata may hold only an 'extensions' object whose keys are identifiers.", surfaceId, path);
            return false;
        }
        return true;
    }

    private bool UpdateComponents(JsonObject body)
    {
        if (SurfaceIdOf(body, "updateComponents") is not { } id) return false;
        if (Unknown(body, "updateComponents", id, "surfaceId", "components")) return false;
        if (Existing(id, "updateComponents") is not { } surface) return false;
        if (!body.ContainsKey("components")) { Error("VALIDATION_FAILED", "updateComponents needs a components array.", id, "/updateComponents/components"); return false; }
        var changed = ApplyComponents(surface, body["components"], "/updateComponents/components");
        if (changed) surface.Revision++;
        return changed;
    }

    private bool ApplyComponents(A2uiSurface surface, JsonNode? list, string path)
    {
        if (list is not JsonArray components || components.Count == 0) { Error("VALIDATION_FAILED", "components must be a non-empty array.", surface.Id, path); return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;
        for (var index = 0; index < components.Count; index++)
        {
            var at = $"{path}/{index}";
            if (components[index] is not JsonObject component) { Error("VALIDATION_FAILED", "A component must be an object.", surface.Id, at); continue; }
            var id = Text(component, "id");
            if (!A2uiProtocol.IsIdentifier(id)) { Error("VALIDATION_FAILED", $"Component id '{id}' must be a valid UAX #31 identifier (a letter or '_', then letters, digits or '_').", surface.Id, at + "/id"); continue; }
            if (!seen.Add(id!)) { Error("INTEGRITY_ERROR", $"Duplicate component ID '{id}' in one message.", surface.Id, at + "/id"); continue; }
            if (A2uiValidation.Component(this, surface, component, at) is { } problem)
            {
                Error(problem.Code, problem.Message, surface.Id, problem.Path);
                if (!problem.Keep) continue;
            }
            if (!surface.Components.ContainsKey(id!) && surface.Components.Count >= A2uiProtocol.MaxComponents)
            {
                Error("VALIDATION_FAILED", $"A surface may hold at most {A2uiProtocol.MaxComponents} components.", surface.Id, at);
                break;
            }
            surface.Components[id!] = (JsonObject)component.DeepClone();
            changed = true;
        }
        if (changed && A2uiTree.FindCycle(this, surface) is { } cycle)
            Error("RECURSION_LIMIT_EXCEEDED", A2uiTree.References(this, surface, surface.Components[cycle]).Contains(cycle)
                ? $"Self-reference detected: '{cycle}' refers to itself; that reference is not rendered."
                : $"Circular reference detected: a circular component reference runs through '{cycle}'; that reference is not rendered.", surface.Id);
        return changed;
    }

    private bool UpdateDataModel(JsonObject body)
    {
        if (SurfaceIdOf(body, "updateDataModel") is not { } id) return false;
        if (Unknown(body, "updateDataModel", id, "surfaceId", "path", "value")) return false;
        if (Text(body, "path") is { } syntax)
            try { JsonPointer.Parse(syntax); }
            catch (A2uiException error) { Error("VALIDATION_FAILED", error.Message, id, "/updateDataModel/path"); return false; }
        if (Existing(id, "updateDataModel") is not { } surface) return false;
        if (!body.ContainsKey("value")) { Error("VALIDATION_FAILED", "updateDataModel needs a value (null deletes).", id, "/updateDataModel/value"); return false; }
        if (body["path"] is { } pathNode && pathNode.GetValueKind() != JsonValueKind.String) { Error("VALIDATION_FAILED", "path must be a string.", id, "/updateDataModel/path"); return false; }
        var path = Text(body, "path") ?? "/";
        try { return Write(surface, path, body["value"], notify: false); }
        catch (A2uiException error) { Error(error.Code == "DATA_ERROR" ? "DATA_ERROR" : "VALIDATION_FAILED", error.Message, id, "/updateDataModel/path"); return false; }
    }

    /// <summary>
    /// Writes a value into a surface's data model (an agent update or the user's two-way binding). A null value deletes.
    /// Writes past the size bound or with a reserved key are refused.
    /// </summary>
    public bool Write(string surfaceId, string path, JsonNode? value) => Surface(surfaceId) is { } surface && Write(surface, path, value, notify: true);

    private bool Write(A2uiSurface surface, string path, JsonNode? value, bool notify)
    {
        var tokens = JsonPointer.Parse(path);
        // The protocol refuses these keys in a path: they reach the prototype in renderers written in JavaScript.
        if (tokens.Any(token => token is "__proto__" or "constructor" or "prototype"))
            throw new A2uiException("ValidationError", "DATA_ERROR", $"The path '{path}' uses a reserved key (__proto__).");
        if (value is not null && A2uiProtocol.Depth(value) > A2uiProtocol.MaxDepth) throw A2uiException.Expression("The value nests too deeply.");
        JsonObject updated;
        if (tokens.Count == 0)
        {
            if (value is not (null or JsonObject)) throw A2uiException.Expression("The data model root must be an object.");
            updated = value is null ? [] : (JsonObject)value.DeepClone();
        }
        else
        {
            updated = (JsonObject)surface.Data.DeepClone();
            JsonPointer.Set(updated, path, value?.DeepClone());
        }
        if (Encoding.UTF8.GetByteCount(updated.ToJsonString()) > A2uiProtocol.MaxDataModelBytes) throw A2uiException.Expression("The data model would be too large.");
        surface.Data = updated;
        surface.Revision++;
        if (notify) Notify();
        return true;
    }

    private bool DeleteSurface(JsonObject body)
    {
        if (SurfaceIdOf(body, "deleteSurface") is not { } id) return false;
        if (Unknown(body, "deleteSurface", id, "surfaceId")) return false;
        if (Existing(id, "deleteSurface") is not { } surface) return false;
        surfaces.Remove(surface);
        deleted.Add(id);
        foreach (var call in callIds.Where(pair => pair.Value.SurfaceId == id).Select(pair => pair.Key).ToArray()) callIds.Remove(call);
        return true;
    }

    private bool CallRendererFunction(JsonObject body)
    {
        var callId = Text(body, "functionCallId");
        void Respond(JsonNode? value = null, string? code = null, string? message = null)
        {
            var response = new JsonObject { ["functionCallId"] = callId };
            if (code is null) response["value"] = value;
            else response["error"] = new JsonObject { ["code"] = code, ["message"] = message };
            Send("rendererFunctionResponse", response);
        }
        if (string.IsNullOrEmpty(callId)) { Error("INVALID_FUNCTION_CALL", "Malformed callRendererFunction: functionCallId is missing.", surfaceId: Text(body, "surfaceId") ?? ""); return false; }
        if (body.Any(pair => pair.Key is not ("surfaceId" or "functionCallId" or "callFunction")) || body["callFunction"] is not JsonObject call
            || Text(call, "@call") is not { } name || Text(call, "catalogId") is not { } catalogId || (call["args"] is { } rawArgs && rawArgs is not JsonObject))
        {
            Error("INVALID_FUNCTION_CALL", "Malformed callRendererFunction payload: callFunction needs @call, catalogId and an args object.", functionCallId: callId);
            return false;
        }
        A2uiSurface? surface = null;
        if (Text(body, "surfaceId") is { } surfaceId && (surface = Surface(surfaceId)) is null)
        {
            Respond(code: "INVALID_FUNCTION_CALL", message: $"Surface '{surfaceId}' does not exist.");
            return false;
        }
        if (!Catalogs.TryGetValue(catalogId, out var catalog)) { Respond(code: "INVALID_FUNCTION_CALL", message: $"Catalog not found: {catalogId}."); return false; }
        if (!catalog.Functions.TryGetValue(name, out var definition)) { Respond(code: "INVALID_FUNCTION_CALL", message: $"Function '{name}' is not registered in {catalogId}."); return false; }
        if (definition.AllowedCallers == "rendererOnly") { Respond(code: "INVALID_FUNCTION_CALL", message: $"Function '{name}' cannot be called by agent (allowedCallers is rendererOnly)."); return false; }
        if (definition.RequiresUserActivation) { Respond(code: "INVALID_FUNCTION_CALL", message: $"Function '{name}' needs a user gesture."); return false; }
        if (A2uiValidation.StaticCalls(call["args"]).FirstOrDefault(nested => catalog.Functions.TryGetValue(nested, out var inner) && (inner.AllowedCallers == "rendererOnly" || inner.RequiresUserActivation)) is { } blocked)
        {
            Respond(code: "INVALID_FUNCTION_CALL", message: $"Function '{blocked}' inside the arguments cannot be called by agent.");
            return false;
        }
        try { Respond(Evaluator.Call(call, new A2uiContext(surface?.Data ?? [], surface?.Id, surface?.CatalogId), null)); }
        catch (A2uiException error) { Respond(code: "EXECUTION_ERROR", message: error.Message); }
        return false;
    }

    private bool AgentFunctionResponse(JsonObject body)
    {
        var callId = Text(body, "functionCallId");
        if (callId is null || !callIds.TryGetValue(callId, out var target)) return false;
        if (Surface(target.SurfaceId) is not { } surface) return false;
        callIds.Remove(callId);
        A2uiAgentCall answer;
        if (body["error"] is JsonObject error) answer = new A2uiAgentCall(false, null, Text(error, "code") ?? "ERROR", Text(error, "message") ?? "", callId);
        else if (body.ContainsKey("value")) answer = new A2uiAgentCall(false, body["value"]?.DeepClone(), null, null, callId);
        else { Error("VALIDATION_FAILED", "agentFunctionResponse needs value or error.", surface.Id, "/agentFunctionResponse"); return false; }
        if (target.Key.Length > 0) surface.AgentCalls[target.Key] = answer;
        surface.Revision++;
        return true;
    }

    /// <summary>The canonical key of a reactive agent call: catalog, name and arguments with sorted keys.</summary>
    public static string CallKey(string catalogId, string name, JsonNode? args) => catalogId + "\n" + name + "\n" + Canonical(args);

    private static string Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => JsonValue.Create(pair.Key)!.ToJsonString() + ":" + Canonical(pair.Value))) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString()
    };

    /// <inheritdoc />
    public A2uiAgentCall CallAgent(string surfaceId, string catalogId, string name, JsonObject args, bool reactive)
    {
        var surface = Surface(surfaceId) ?? throw A2uiException.Expression($"Surface '{surfaceId}' does not exist.");
        var key = reactive ? CallKey(catalogId, name, args) : "";
        if (reactive && surface.AgentCalls.TryGetValue(key, out var known)) return known;
        var callId = $"{CallPrefix}-{surfaceId}-{++calls}";
        var pending = new A2uiAgentCall(true, FunctionCallId: callId);
        if (reactive) surface.AgentCalls[key] = pending;
        callIds[callId] = (surfaceId, key);
        Send("callAgentFunction", new JsonObject
        {
            ["surfaceId"] = surfaceId,
            ["functionCallId"] = callId,
            ["callFunction"] = new JsonObject { ["@call"] = name, ["catalogId"] = catalogId, ["args"] = args.DeepClone() }
        });
        return pending;
    }

    /// <summary>Records a call another renderer of this owner sent, so its answer lands here too.</summary>
    public void TrackCall(string surfaceId, string functionCallId, string catalogId, string name, JsonNode? args, bool reactive)
    {
        if (Surface(surfaceId) is not { } surface) return;
        var key = reactive ? CallKey(catalogId, name, args) : "";
        if (reactive && !surface.AgentCalls.ContainsKey(key)) surface.AgentCalls[key] = new A2uiAgentCall(true, FunctionCallId: functionCallId);
        callIds[functionCallId] = (surfaceId, key);
    }

    /// <inheritdoc />
    public void OpenUrl(string url) => OpenUrlHandler?.Invoke(url);

    /// <summary>Records a renderer-side error (an expression failure while rendering) for the agent.</summary>
    public void ReportError(string code, string message, string? surfaceId, string? functionCallId = null)
    {
        if (outbox.Count(item => item.ContainsKey("error")) > 64) return;
        Error(code, message, surfaceId, functionCallId: functionCallId);
    }

    /// <summary>Queues an action message built by <see cref="A2uiTree.Act"/>.</summary>
    internal void Queue(string key, JsonObject body) => Send(key, body);

    /// <summary>The a2uiRendererDataModel metadata for the surfaces that asked for it (sendDataModel), or null.</summary>
    public JsonObject? DataModelMetadata(string? onlySurfaceId = null)
    {
        var shared = surfaces.Where(surface => surface.SendDataModel && (onlySurfaceId is null || surface.Id == onlySurfaceId)).ToArray();
        if (shared.Length == 0) return null;
        var map = new JsonObject();
        foreach (var surface in shared) map[surface.Id] = surface.Data.DeepClone();
        return new JsonObject { ["version"] = A2uiProtocol.Version, ["surfaces"] = map };
    }

    /// <summary>
    /// The source of one surface as indented JSON: its component list and its data model as they stand now. Null when there is no such
    /// surface. This is what a view-source toggle shows; it is not the wire format.
    /// </summary>
    public string? SourceText(string surfaceId)
    {
        if (Surface(surfaceId) is not { } surface) return null;
        var source = new JsonObject { ["surfaceId"] = surface.Id };
        if (surface.CatalogId is not null) source["catalogId"] = surface.CatalogId;
        source["components"] = new JsonArray([.. surface.Components.Values.Select(component => (JsonNode)component.DeepClone())]);
        source["dataModel"] = surface.Data.DeepClone();
        return source.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>The whole state as JSON, for the wire and for persistence.</summary>
    public JsonObject Snapshot()
    {
        var list = new JsonArray();
        foreach (var surface in surfaces)
        {
            var item = new JsonObject
            {
                ["surfaceId"] = surface.Id,
                ["revision"] = surface.Revision,
                ["sendDataModel"] = surface.SendDataModel,
                ["components"] = new JsonArray([.. surface.Components.Values.Select(component => (JsonNode)component.DeepClone())]),
                ["dataModel"] = surface.Data.DeepClone()
            };
            if (surface.CatalogId is not null) item["catalogId"] = surface.CatalogId;
            if (surface.Metadata is not null) item["metadata"] = surface.Metadata.DeepClone();
            var agentCalls = new JsonObject();
            foreach (var (key, call) in surface.AgentCalls)
            {
                var entry = new JsonObject { ["pending"] = call.Pending, ["functionCallId"] = call.FunctionCallId };
                if (call.Value is not null) entry["value"] = call.Value.DeepClone();
                if (call.ErrorCode is not null) { entry["errorCode"] = call.ErrorCode; entry["errorMessage"] = call.ErrorMessage; }
                agentCalls[key] = entry;
            }
            if (agentCalls.Count > 0) item["agentCalls"] = agentCalls;
            list.Add((JsonNode)item);
        }
        return new JsonObject { ["surfaces"] = list };
    }

    /// <summary>Replaces the state with a snapshot (trusted: it came from this client's host, which validated it).</summary>
    public void Restore(JsonNode? snapshot)
    {
        surfaces.Clear();
        foreach (var item in (snapshot?["surfaces"] as JsonArray ?? []).OfType<JsonObject>().Take(A2uiProtocol.MaxSurfaces))
        {
            if (Text(item, "surfaceId") is not { } id) continue;
            var surface = new A2uiSurface(id, Text(item, "catalogId"), item["sendDataModel"]?.GetValueKind() == JsonValueKind.True)
            {
                Metadata = item["metadata"]?.DeepClone() as JsonObject,
                Data = item["dataModel"]?.DeepClone() as JsonObject ?? [],
                Revision = item["revision"] is JsonValue revision && revision.GetValueKind() == JsonValueKind.Number ? revision.GetValue<long>() : 0
            };
            foreach (var component in (item["components"] as JsonArray ?? []).OfType<JsonObject>().Take(A2uiProtocol.MaxComponents))
                if (Text(component, "id") is { } componentId) surface.Components[componentId] = (JsonObject)component.DeepClone();
            foreach (var (key, entry) in item["agentCalls"] as JsonObject ?? [])
            {
                if (entry is not JsonObject call) continue;
                var callId = Text(call, "functionCallId");
                var state = new A2uiAgentCall(call["pending"]?.GetValueKind() == JsonValueKind.True, call["value"]?.DeepClone(), Text(call, "errorCode"), Text(call, "errorMessage"), callId);
                surface.AgentCalls[key] = state;
                if (state.Pending && callId is not null) callIds[callId] = (id, key);
            }
            surfaces.Add(surface);
        }
        Notify();
    }
}