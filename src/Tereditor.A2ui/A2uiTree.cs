using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>Why a node shows a placeholder instead of its component.</summary>
public enum A2uiNodeState
{
    Ok,
    /// <summary>Referenced but not defined yet (progressive rendering).</summary>
    Missing,
    /// <summary>Its catalog is not one this renderer supports.</summary>
    UnknownCatalog,
    /// <summary>Its catalog has no such component.</summary>
    UnknownComponent,
    /// <summary>Neither the component nor the surface names a catalog.</summary>
    NoCatalog,
    /// <summary>A reference back to an ancestor.</summary>
    Cycle,
    /// <summary>Past the depth or node bounds.</summary>
    TooMuch
}

/// <summary>
/// One rendered instance of a component: a definition in a scope. <see cref="Key"/> is stable across updates (the
/// component id plus the template path it is instantiated for), so a renderer can patch the control it made last time.
/// </summary>
public sealed class A2uiNode
{
    public required string Key { get; init; }
    public required string ComponentId { get; init; }
    public required A2uiContext Context { get; init; }
    public JsonObject? Definition { get; init; }
    public string Type => Definition?["component"]?.GetValue<string>() ?? "";
    public string? CatalogId { get; init; }
    public A2uiNodeState State { get; init; }

    /// <summary>The children of Row, Column and List, in order.</summary>
    public List<A2uiNode> Children { get; } = [];

    /// <summary>Single-child slots: "child" (Card, Button), "trigger" and "content" (Modal), "tab0", "tab1", ... (Tabs).</summary>
    public Dictionary<string, A2uiNode> Slots { get; } = new(StringComparer.Ordinal);

    public JsonNode? this[string property] => Definition?[property];

    /// <summary>The placeholder text naming what could not be drawn.</summary>
    public string Placeholder => State switch
    {
        A2uiNodeState.Missing => $"Waiting for “{ComponentId}”",
        A2uiNodeState.UnknownCatalog => $"{Type} from catalog {CatalogId} is not supported",
        A2uiNodeState.UnknownComponent => $"Unknown component {Type} ({CatalogId})",
        A2uiNodeState.NoCatalog => $"{Type}: no catalogId on the component or the surface",
        A2uiNodeState.Cycle => $"“{ComponentId}” refers back to itself",
        _ => "Too many components to show"
    };
}

/// <summary>Builds the node tree of a surface and evaluates its checks, accessibility and actions.</summary>
public static class A2uiTree
{
    /// <summary>
    /// The tree under the surface's "root", or under another component (a document shows parts of one surface in its text), or null
    /// until that component is defined.
    /// </summary>
    public static A2uiNode? Build(A2uiSession session, A2uiSurface surface, string rootId = "root")
    {
        if (!surface.Components.ContainsKey(rootId)) return null;
        var context = new A2uiContext(surface.Data, surface.Id, surface.CatalogId);
        var budget = new int[] { A2uiProtocol.MaxRenderedNodes };
        return Expand(session, surface, rootId, context, [], budget);
    }

    private static string KeyOf(string componentId, A2uiContext context) => context.Scope is "/" ? componentId : componentId + "@" + context.Scope;

    private static A2uiNode Expand(A2uiSession session, A2uiSurface surface, string id, A2uiContext context, List<string> ancestors, int[] budget)
    {
        var key = KeyOf(id, context);
        if (ancestors.Contains(id)) return new A2uiNode { Key = key + "#cycle", ComponentId = id, Context = context, State = A2uiNodeState.Cycle };
        if (--budget[0] < 0 || ancestors.Count > A2uiProtocol.MaxDepth) return new A2uiNode { Key = key + "#bound", ComponentId = id, Context = context, State = A2uiNodeState.TooMuch };
        if (!surface.Components.TryGetValue(id, out var definition)) return new A2uiNode { Key = key, ComponentId = id, Context = context, State = A2uiNodeState.Missing };
        var catalogId = definition["@catalogId"]?.GetValue<string>() ?? surface.CatalogId;
        var type = definition["component"]?.GetValue<string>() ?? "";
        var state = catalogId is null ? A2uiNodeState.NoCatalog
            : !session.Catalogs.TryGetValue(catalogId, out var catalog) ? A2uiNodeState.UnknownCatalog
            : !catalog.Components.ContainsKey(type) ? A2uiNodeState.UnknownComponent : A2uiNodeState.Ok;
        var node = new A2uiNode { Key = key, ComponentId = id, Context = context, Definition = definition, CatalogId = catalogId, State = state };
        if (state != A2uiNodeState.Ok) return node;
        var definitionOf = session.Catalogs[catalogId!].Components[type];
        ancestors.Add(id);
        foreach (var property in definitionOf.Properties)
        {
            var value = definition[property.Name];
            if (value is null) continue;
            switch (property.Kind)
            {
                case A2uiKind.Child when value.GetValueKind() == JsonValueKind.String:
                    node.Slots[property.Name] = Expand(session, surface, value.GetValue<string>(), context, ancestors, budget);
                    break;
                case A2uiKind.ChildList when value is JsonArray ids:
                    foreach (var child in ids.OfType<JsonValue>()) node.Children.Add(Expand(session, surface, child.GetValue<string>(), context, ancestors, budget));
                    break;
                case A2uiKind.ChildList when value is JsonObject template && template["componentId"]?.GetValue<string>() is { } templateId && template["path"]?.GetValue<string>() is { } path:
                    string absolute;
                    try { absolute = JsonPointer.Resolve(path, context.Scope); }
                    catch (A2uiException) { break; }
                    JsonNode? items;
                    try { items = JsonPointer.Get(surface.Data, absolute); }
                    catch (A2uiException) { break; }
                    if (items is JsonArray array)
                        for (var index = 0; index < Math.Min(array.Count, A2uiProtocol.MaxTemplateItems); index++)
                            node.Children.Add(Expand(session, surface, templateId, context.Item(absolute.TrimEnd('/') + "/" + index.ToString(CultureInfo.InvariantCulture), index), ancestors, budget));
                    else if (items is JsonObject map)
                    {
                        var index = 0;
                        foreach (var (entry, _) in map.Take(A2uiProtocol.MaxTemplateItems))
                            node.Children.Add(Expand(session, surface, templateId, context.Item(absolute.TrimEnd('/') + "/" + JsonPointer.Escape(entry), index++), ancestors, budget));
                    }
                    break;
                case A2uiKind.Tabs when value is JsonArray tabs:
                    for (var index = 0; index < tabs.Count; index++)
                        if (tabs[index]?["child"]?.GetValue<string>() is { } tabChild) node.Slots["tab" + index.ToString(CultureInfo.InvariantCulture)] = Expand(session, surface, tabChild, context, ancestors, budget);
                    break;
            }
        }
        ancestors.RemoveAt(ancestors.Count - 1);
        return node;
    }

    private static readonly HashSet<string> Structural = new(StringComparer.Ordinal) { "id", "component", "@checks", "@accessibility", "@catalogId", "@metadata", "action", "child", "children", "trigger", "content" };

    /// <summary>
    /// The node's properties with every dynamic value resolved in its scope (structure, action and checks left out).
    /// Throws the first evaluation failure; a value that waits for an agent function resolves to null.
    /// </summary>
    public static JsonObject Resolve(A2uiSession session, A2uiNode node)
    {
        var resolved = new JsonObject { ["component"] = node.Type };
        if (node.Definition is null) return resolved;
        foreach (var (name, value) in node.Definition)
        {
            if (Structural.Contains(name)) continue;
            if (name == "tabs" && value is JsonArray tabs)
            {
                var list = new JsonArray();
                foreach (var tab in tabs) list.Add((JsonNode)new JsonObject { ["title"] = session.Evaluator.Resolve(tab?["title"], node.Context), ["child"] = tab?["child"]?.DeepClone() });
                resolved[name] = list;
                continue;
            }
            if (name == "options" && value is JsonArray options)
            {
                var list = new JsonArray();
                foreach (var option in options) list.Add((JsonNode)new JsonObject { ["label"] = session.Evaluator.Resolve(option?["label"], node.Context), ["value"] = option?["value"]?.DeepClone() });
                resolved[name] = list;
                continue;
            }
            var value2 = session.Evaluator.Resolve(value, node.Context)?.DeepClone();
            var kind = node.CatalogId is { } catalogId && session.Catalogs.TryGetValue(catalogId, out var catalog) && catalog.Components.TryGetValue(node.Type, out var component)
                ? component.Property(name)?.Kind : null;
            // A number shown as text is a string (an @index in a Text); other values stay as they resolved.
            resolved[name] = kind == A2uiKind.DynamicString && value2?.GetValueKind() == JsonValueKind.Number ? A2uiFormat.Stringify(value2) : value2;
        }
        return resolved;
    }

    /// <summary>A component reachable from <paramref name="rootId"/> that refers back to an ancestor, or null.</summary>
    public static string? FindCycle(A2uiSession session, A2uiSurface surface, string rootId = "root")
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        string? Visit(string id, int depth)
        {
            if (depth > A2uiProtocol.MaxDepth * 4) return null;
            if (state.TryGetValue(id, out var mark)) return mark == 1 ? id : null;
            if (!surface.Components.TryGetValue(id, out var definition)) return null;
            state[id] = 1;
            foreach (var next in References(session, surface, definition))
                if (Visit(next, depth + 1) is { } found) return found;
            state[id] = 2;
            return null;
        }
        return Visit(rootId, 0);
    }

    /// <summary>
    /// The component ids a definition refers to. For a component of a known catalog its ComponentId properties decide;
    /// otherwise the basic catalog's names do (child, trigger, content, children, tabs).
    /// </summary>
    public static IEnumerable<string> References(A2uiSession session, A2uiSurface surface, JsonObject definition) =>
        Fields(session, surface, definition).Select(reference => reference.Id);

    /// <summary>Each reference with the field that holds it ("child", "children[2]", "tabs[0].child").</summary>
    public static IEnumerable<(string Field, string Id)> Fields(A2uiSession session, A2uiSurface surface, JsonObject definition)
    {
        var catalogId = definition["@catalogId"]?.GetValue<string>() ?? surface.CatalogId;
        var type = definition["component"]?.GetValue<string>();
        if (catalogId is not null && type is not null && session.Catalogs.TryGetValue(catalogId, out var catalog) && catalog.Components.TryGetValue(type, out var component))
        {
            foreach (var property in component.Properties)
                foreach (var reference in Ids(property.Name, property.Kind, definition[property.Name])) yield return reference;
            yield break;
        }
        foreach (var name in new[] { "child", "trigger", "content" })
            foreach (var reference in Ids(name, A2uiKind.Child, definition[name])) yield return reference;
        foreach (var reference in Ids("children", A2uiKind.ChildList, definition["children"])) yield return reference;
        foreach (var reference in Ids("tabs", A2uiKind.Tabs, definition["tabs"])) yield return reference;
    }

    private static IEnumerable<(string Field, string Id)> Ids(string field, A2uiKind kind, JsonNode? value)
    {
        static string? Id(JsonNode? node) => node is JsonValue text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : null;
        switch (kind)
        {
            case A2uiKind.Child when Id(value) is { } id:
                yield return (field, id);
                break;
            case A2uiKind.ChildList when value is JsonArray ids:
                for (var index = 0; index < ids.Count; index++) if (Id(ids[index]) is { } id) yield return ($"{field}[{index}]", id);
                break;
            case A2uiKind.ChildList when value is JsonObject template && Id(template["componentId"]) is { } templateId:
                yield return (field + ".componentId", templateId);
                break;
            case A2uiKind.Tabs when value is JsonArray tabs:
                for (var index = 0; index < tabs.Count; index++) if (Id(tabs[index]?["child"]) is { } id) yield return ($"{field}[{index}].child", id);
                break;
        }
    }

    /// <summary>
    /// Problems a finished surface should not have: no root, references to components that do not exist, components
    /// nothing reaches from root, and nesting past the global limit. During streaming the first three are normal; the
    /// tool reports them as warnings.
    /// </summary>
    public static IReadOnlyList<string> Integrity(A2uiSession session, A2uiSurface surface)
    {
        var problems = new List<string>();
        if (surface.Components.Count == 0) return problems;
        if (!surface.Components.ContainsKey("root")) { problems.Add("Missing root component: no component has the id \"root\"."); return problems; }
        foreach (var (id, definition) in surface.Components)
            foreach (var (field, reference) in Fields(session, surface, definition))
                if (!surface.Components.ContainsKey(reference)) problems.Add($"Dangling reference: '{id}' references non-existent component '{reference}' in field '{field}'.");
        var depths = new Dictionary<string, int>(StringComparer.Ordinal) { ["root"] = 0 };
        var queue = new Queue<string>(["root"]);
        var deepest = 0;
        while (queue.TryDequeue(out var id))
        {
            if (!surface.Components.TryGetValue(id, out var definition)) continue;
            foreach (var next in References(session, surface, definition))
                if (!depths.ContainsKey(next))
                {
                    depths[next] = depths[id] + 1;
                    deepest = Math.Max(deepest, depths[next]);
                    queue.Enqueue(next);
                }
        }
        foreach (var id in surface.Components.Keys)
            if (!depths.ContainsKey(id)) problems.Add($"Component '{id}' is not reachable from 'root'.");
        if (deepest > A2uiProtocol.MaxDepth) problems.Add($"Global recursion limit exceeded: components nest {deepest} levels deep; the limit is {A2uiProtocol.MaxDepth}.");
        return problems;
    }

    /// <summary>The ValidationResult of each @checks rule, in order (a failed evaluation counts as invalid with its message).</summary>
    public static IReadOnlyList<JsonObject> Checks(A2uiSession session, A2uiNode node)
    {
        if (node.Definition?["@checks"] is not JsonArray rules) return [];
        var results = new List<JsonObject>();
        foreach (var rule in rules.OfType<JsonObject>())
        {
            var message = rule["message"]?.GetValue<string>();
            JsonNode? value;
            try { value = session.Evaluator.Resolve(rule["condition"], node.Context); }
            catch (A2uiException error)
            {
                results.Add(new JsonObject { ["valid"] = false, ["message"] = message ?? error.Message, ["severity"] = "error" });
                continue;
            }
            if (value is JsonObject result && result["valid"] is JsonValue valid && valid.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                var copy = (JsonObject)result.DeepClone();
                if (!valid.GetValue<bool>())
                {
                    // An explicit rule message overrides a function's default message; a bound ValidationResult keeps its own.
                    if (message is not null && (copy["message"] is null || rule["condition"]?["@call"] is not null)) copy["message"] = message;
                    if (copy["severity"] is null) copy["severity"] = "error";
                }
                results.Add(copy);
            }
            else if (A2uiEvaluator.ToBoolean(value)) results.Add(new JsonObject { ["valid"] = true });
            else
            {
                var failed = new JsonObject { ["valid"] = false };
                if (message is not null) failed["message"] = message;
                failed["severity"] = "error";
                results.Add(failed);
            }
        }
        return results;
    }

    /// <summary>Whether no check fails with error severity (warnings and info do not block).</summary>
    public static bool IsValid(IReadOnlyList<JsonObject> results) =>
        results.All(result => result["valid"]?.GetValue<bool>() != false || (result["severity"]?.GetValue<string>() ?? "error") != "error");

    /// <summary>The resolved @accessibility of a node: label, description, live and hidden.</summary>
    public static (string? Label, string? Description, string Live, bool Hidden) Accessibility(A2uiSession session, A2uiNode node)
    {
        if (node.Definition?["@accessibility"] is not JsonObject attributes) return (null, null, "off", false);
        var evaluator = session.Evaluator;
        return (attributes.ContainsKey("label") ? evaluator.String(attributes["label"], node.Context) : null,
            attributes.ContainsKey("description") ? evaluator.String(attributes["description"], node.Context) : null,
            attributes["live"]?.GetValue<string>() ?? "off",
            attributes.ContainsKey("hidden") && evaluator.Boolean(attributes["hidden"], node.Context));
    }

    /// <summary>
    /// Runs a node's action on a user gesture: an event becomes an <c>action</c> message (its context and userMessage
    /// resolved now) in the session's outbox; a functionCall runs locally or routes to the agent. Returns the action
    /// message, or null when there was none (a local function, a failure reported as an error, or failed checks).
    /// </summary>
    public static JsonObject? Act(A2uiSession session, A2uiNode node, DateTimeOffset? now = null)
    {
        if (node.Definition?["action"] is not JsonObject action) return null;
        if (node.Definition["@checks"] is JsonArray && !IsValid(Checks(session, node))) return null;
        var context = node.Context.WithActivation();
        if (action["functionCall"] is JsonObject call)
        {
            try { session.Evaluator.Call(call, context, null); }
            catch (A2uiException error) { session.ReportError(error.Code == "EXPRESSION_ERROR" ? "EXPRESSION_ERROR" : "EXECUTION_ERROR", error.Message, node.Context.SurfaceId); }
            return null;
        }
        if (action["event"] is not JsonObject @event) return null;
        var body = new JsonObject
        {
            ["name"] = @event["name"]?.GetValue<string>() ?? "",
            ["surfaceId"] = node.Context.SurfaceId,
            ["sourceComponentId"] = node.ComponentId,
            ["timestamp"] = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
        };
        try
        {
            if (@event.ContainsKey("userMessage")) body["userMessage"] = A2uiFormat.Stringify(session.Evaluator.Resolve(@event["userMessage"], context));
            var resolved = new JsonObject();
            foreach (var (key, value) in @event["context"] as JsonObject ?? [])
            {
                resolved[key] = session.Evaluator.Resolve(value, context);
                if (context.State.Pending) throw A2uiException.Expression($"The context value '{key}' waits for an agent function.");
            }
            body["context"] = resolved;
        }
        catch (A2uiException error)
        {
            session.ReportError("EXPRESSION_ERROR", $"The action '{body["name"]}' was not sent: {error.Message}", node.Context.SurfaceId);
            return null;
        }
        session.Queue("action", body);
        return body;
    }
}