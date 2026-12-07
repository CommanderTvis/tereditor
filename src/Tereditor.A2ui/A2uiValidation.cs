using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>A rejected part of a message: the protocol error code, a one-sentence reason and the JSON Pointer of the field.</summary>
public sealed record A2uiProblem(string Code, string Message, string Path)
{
    /// <summary>Store the component anyway (it is drawn as a placeholder naming the problem).</summary>
    public bool Keep { get; init; }
}

/// <summary>The schema checks a renderer applies to a component before storing it.</summary>
public static class A2uiValidation
{
    private static readonly HashSet<string> Envelope = ["id", "component", "@catalogId", "@accessibility", "@metadata", "@checks"];

    private static A2uiProblem Fail(string path, string message) => new("VALIDATION_FAILED", message, path);

    /// <summary>Checks one component definition. Null when it may be stored.</summary>
    public static A2uiProblem? Component(A2uiSession session, A2uiSurface surface, JsonObject component, string path)
    {
        if (component["component"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String) return Fail(path + "/component", "A component needs a 'component' type string.");
        var type = typeValue.GetValue<string>();
        if (type == "Surface") return Fail(path + "/component", "'Surface' is reserved for the surface container and cannot be sent.");
        if (!A2uiProtocol.IsIdentifier(type)) return Fail(path + "/component", $"Component type '{type}' is not a valid identifier.");
        if (component["@catalogId"] is { } catalogNode && catalogNode.GetValueKind() != JsonValueKind.String) return Fail(path + "/@catalogId", "@catalogId must be a string.");
        foreach (var (key, _) in component)
            if (A2uiProtocol.IsDirectiveKey(key) && !Envelope.Contains(key)) return Fail($"{path}/{JsonPointer.Escape(key)}", $"'{key}' is not a recognized directive; keys starting with a single '@' are reserved.");
        if (component["@metadata"] is { } metadata && (metadata is not JsonObject meta || meta.Any(pair => pair.Key != "extensions")
            || (meta["extensions"] is { } extensions && (extensions is not JsonObject map || map.Any(pair => !A2uiProtocol.IsIdentifier(pair.Key))))))
            return Fail(path + "/@metadata", "@metadata may hold only an 'extensions' object whose keys are identifiers.");
        if (component["@accessibility"] is { } accessibility && Accessibility(accessibility, path + "/@accessibility") is { } accessibilityProblem) return accessibilityProblem;
        var catalogId = component["@catalogId"]?.GetValue<string>() ?? surface.CatalogId;
        // An unknown catalog or component is stored and drawn as a placeholder that names it.
        if (catalogId is not null && session.Catalogs.TryGetValue(catalogId, out var known) && !known.Components.ContainsKey(type))
            return Fail(path + "/component", $"Unknown component type '{type}': catalog {catalogId} has no such component. It shows as a placeholder.") with { Keep = true };
        if (catalogId is null || !session.Catalogs.TryGetValue(catalogId, out var catalog) || !catalog.Components.TryGetValue(type, out var definition))
            return component.Where(pair => pair.Key is not ("id" or "component")).Select(pair => DirectiveRule(pair.Value, $"{path}/{JsonPointer.Escape(pair.Key)}", 0)).FirstOrDefault(problem => problem is not null);
        foreach (var property in definition.Properties.Where(property => property.Required))
            if (!component.ContainsKey(property.Name)) return Fail($"{path}/{property.Name}", $"{type} needs '{property.Name}'.");
        if (component["@checks"] is { } checks)
        {
            if (!definition.Checkable) return Fail(path + "/@checks", $"{type} does not take @checks.");
            if (Checks(checks, path + "/@checks") is { } checkProblem) return checkProblem;
        }
        foreach (var (key, value) in component)
        {
            if (Envelope.Contains(key)) continue;
            var property = definition.Property(key);
            if (property is null) return Fail($"{path}/{JsonPointer.Escape(key)}", $"{type} has no property '{key}'.");
            if (Value(property, value, $"{path}/{JsonPointer.Escape(key)}") is { } problem) return problem;
        }
        foreach (var (key, value) in component)
            if (key is not ("id" or "component") && Calls(session, catalogId, value, $"{path}/{JsonPointer.Escape(key)}", null, 0) is { } callProblem) return callProblem;
        return null;
    }

    private static A2uiProblem? Accessibility(JsonNode node, string path)
    {
        if (node is not JsonObject obj) return Fail(path, "@accessibility must be an object.");
        foreach (var (key, value) in obj)
        {
            var problem = key switch
            {
                "label" or "description" => Dynamic(value, path + "/" + key, A2uiKind.DynamicString),
                "hidden" => Dynamic(value, path + "/" + key, A2uiKind.DynamicBoolean),
                "live" => value is JsonValue live && live.GetValueKind() == JsonValueKind.String && live.GetValue<string>() is "off" or "polite" or "assertive" ? null : Fail(path + "/live", "live must be off, polite or assertive."),
                _ => Fail($"{path}/{JsonPointer.Escape(key)}", $"@accessibility has no property '{key}'.")
            };
            if (problem is not null) return problem;
        }
        return null;
    }

    private static A2uiProblem? Checks(JsonNode node, string path)
    {
        if (node is not JsonArray rules) return Fail(path, "@checks must be an array.");
        for (var index = 0; index < rules.Count; index++)
        {
            var at = $"{path}/{index}";
            if (rules[index] is not JsonObject rule || rule.Any(pair => pair.Key is not ("condition" or "message"))) return Fail(at, "A check holds a condition and an optional message.");
            if (rule["condition"] is not JsonObject condition || !(condition.ContainsKey("@path") || condition.ContainsKey("@call"))) return Fail(at + "/condition", "A check's condition must be a binding or a function call.");
            if (Dynamic(condition, at + "/condition", A2uiKind.DynamicValue) is { } problem) return problem;
            if (rule["message"] is { } message && message.GetValueKind() != JsonValueKind.String) return Fail(at + "/message", "A check's message must be a string.");
        }
        return null;
    }

    /// <summary>The wire type of a property value.</summary>
    private static A2uiProblem? Value(A2uiProperty property, JsonNode? value, string path)
    {
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        switch (property.Kind)
        {
            case A2uiKind.Enum:
                return kind == JsonValueKind.String && property.Values!.Contains(value!.GetValue<string>()) ? null : Fail(path, $"'{property.Name}' must be one of {string.Join(", ", property.Values!)}.");
            case A2uiKind.Number:
                return kind == JsonValueKind.Number ? null : Fail(path, $"'{property.Name}' must be a number.");
            case A2uiKind.Integer:
                return kind == JsonValueKind.Number && A2uiFormat.Double(value!.AsValue()) is var number && number == Math.Floor(number) && number >= 1 ? null : Fail(path, $"'{property.Name}' must be a positive integer.");
            case A2uiKind.Boolean:
                return kind is JsonValueKind.True or JsonValueKind.False ? null : Fail(path, $"'{property.Name}' must be true or false.");
            case A2uiKind.Child:
                return kind == JsonValueKind.String && A2uiProtocol.IsIdentifier(value!.GetValue<string>()) ? null : Fail(path, $"'{property.Name}' must be a component id.");
            case A2uiKind.ChildList:
                if (value is JsonArray ids) return ids.All(id => id is JsonValue idValue && idValue.GetValueKind() == JsonValueKind.String && A2uiProtocol.IsIdentifier(idValue.GetValue<string>())) ? null : Fail(path, "children must hold component ids.");
                if (value is JsonObject template && template.Count == 2 && template["componentId"] is JsonValue templateId && templateId.GetValueKind() == JsonValueKind.String
                    && A2uiProtocol.IsIdentifier(templateId.GetValue<string>()) && template["path"] is JsonValue templatePath && templatePath.GetValueKind() == JsonValueKind.String) return null;
                return Fail(path, "children must be an array of ids or a template {componentId, path}.");
            case A2uiKind.Action:
                return Action(value, path);
            case A2uiKind.IconName:
                if (kind == JsonValueKind.String) return A2uiCatalog.IconNames.Contains(value!.GetValue<string>()) ? null : Fail(path, $"Unknown icon '{value!.GetValue<string>()}'.");
                if (value is JsonObject icon && icon.Count == 1 && icon.ContainsKey("svgPath")) return Dynamic(icon["svgPath"], path + "/svgPath", A2uiKind.DynamicString);
                return Dynamic(value, path, A2uiKind.DynamicString) is null && value is JsonObject binding && binding.ContainsKey("@path") ? null : Fail(path, "name must be an icon name, {svgPath} or a binding.");
            case A2uiKind.Tabs:
                if (value is not JsonArray { Count: > 0 } tabs) return Fail(path, "tabs must be a non-empty array.");
                for (var index = 0; index < tabs.Count; index++)
                {
                    if (tabs[index] is not JsonObject tab || tab.Count != 2 || !tab.ContainsKey("title") || tab["child"] is not JsonValue child || child.GetValueKind() != JsonValueKind.String)
                        return Fail($"{path}/{index}", "A tab holds a title and a child id.");
                    if (Dynamic(tab["title"], $"{path}/{index}/title", A2uiKind.DynamicString) is { } problem) return problem;
                }
                return null;
            case A2uiKind.Options:
                if (value is not JsonArray options) return Fail(path, "options must be an array.");
                for (var index = 0; index < options.Count; index++)
                {
                    if (options[index] is not JsonObject option || option.Any(pair => pair.Key is not ("label" or "value")) || option["value"] is not JsonValue optionValue || optionValue.GetValueKind() != JsonValueKind.String || !option.ContainsKey("label"))
                        return Fail($"{path}/{index}", "An option holds a label and a string value.");
                    if (Dynamic(option["label"], $"{path}/{index}/label", A2uiKind.DynamicString) is { } problem) return problem;
                }
                return null;
            default:
                return Dynamic(value, path, property.Kind);
        }
    }

    private static A2uiProblem? Action(JsonNode? value, string path)
    {
        if (value is not JsonObject action || action.Count != 1) return Fail(path, "An action holds exactly one of event or functionCall.");
        if (action["functionCall"] is JsonObject call) return call.ContainsKey("@call") ? Dynamic(call, path + "/functionCall", A2uiKind.DynamicValue) : Fail(path + "/functionCall", "functionCall needs @call.");
        if (action["event"] is not JsonObject @event) return Fail(path, "An action holds exactly one of event or functionCall.");
        if (@event.Any(pair => pair.Key is not ("name" or "userMessage" or "context"))) return Fail(path + "/event", "An event holds name, userMessage and context.");
        if (@event["name"] is not JsonValue name || name.GetValueKind() != JsonValueKind.String || name.GetValue<string>().Length == 0) return Fail(path + "/event/name", "An event needs a name.");
        if (@event.ContainsKey("userMessage") && Dynamic(@event["userMessage"], path + "/event/userMessage", A2uiKind.DynamicString) is { } message) return message;
        if (@event["context"] is { } context)
        {
            if (context is not JsonObject entries) return Fail(path + "/event/context", "context must be an object.");
            foreach (var (key, entry) in entries)
                if (Dynamic(entry, $"{path}/event/context/{JsonPointer.Escape(key)}", A2uiKind.DynamicValue) is { } problem) return problem;
        }
        return null;
    }

    /// <summary>A Dynamic* value: a literal of the right type, a binding {"@path"}, or a call {"@call", "args", "catalogId"}.</summary>
    public static A2uiProblem? Dynamic(JsonNode? value, string path, A2uiKind kind)
    {
        if (value is JsonObject obj && (obj.ContainsKey("@path") || obj.ContainsKey("@call"))) return DirectiveRule(obj, path, 0);
        var valueKind = value?.GetValueKind() ?? JsonValueKind.Null;
        var ok = kind switch
        {
            A2uiKind.DynamicString => valueKind == JsonValueKind.String,
            A2uiKind.DynamicNumber => valueKind == JsonValueKind.Number,
            A2uiKind.DynamicBoolean => valueKind is JsonValueKind.True or JsonValueKind.False,
            A2uiKind.DynamicStringList => value is JsonArray list && list.All(item => item?.GetValueKind() == JsonValueKind.String),
            _ => valueKind != JsonValueKind.Null
        };
        if (!ok) return Fail(path, $"'{path[(path.LastIndexOf('/') + 1)..]}': expected a {kind switch { A2uiKind.DynamicString => "string", A2uiKind.DynamicNumber => "number", A2uiKind.DynamicBoolean => "boolean", A2uiKind.DynamicStringList => "string array", _ => "value" }}, a binding or a function call.");
        return DirectiveRule(value, path, 0);
    }

    /// <summary>The single-@ directive rule, recursively: only @path and @call (with args and catalogId) are directives; "@@" escapes a literal key.</summary>
    public static A2uiProblem? DirectiveRule(JsonNode? value, string path, int depth)
    {
        if (depth > A2uiProtocol.MaxDepth) return Fail(path, "The value nests too deeply.");
        switch (value)
        {
            case JsonObject obj when obj.ContainsKey("@path"):
                return obj.Count == 1 && obj["@path"]?.GetValueKind() == JsonValueKind.String ? null : Fail(path, "A binding holds only an \"@path\" string.");
            case JsonObject obj when obj.ContainsKey("@call"):
                if (obj["@call"]?.GetValueKind() != JsonValueKind.String || obj.Any(pair => pair.Key is not ("@call" or "args" or "catalogId"))) return Fail(path, "A function call holds \"@call\", \"args\" and \"catalogId\".");
                if (obj["catalogId"] is { } catalogId && catalogId.GetValueKind() != JsonValueKind.String) return Fail(path + "/catalogId", "catalogId must be a string.");
                if (obj["args"] is { } args && args is not JsonObject) return Fail(path + "/args", "args must be an object.");
                foreach (var (key, arg) in obj["args"] as JsonObject ?? [])
                    if (DirectiveRule(arg, $"{path}/args/{JsonPointer.Escape(key)}", depth + 1) is { } problem) return problem;
                return null;
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (A2uiProtocol.IsDirectiveKey(key)) return Fail($"{path}/{JsonPointer.Escape(key)}", $"'{key}' is not a recognized directive; escape a literal '@' key as '@{key}'.");
                    if (DirectiveRule(child, $"{path}/{JsonPointer.Escape(key)}", depth + 1) is { } problem) return problem;
                }
                return null;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                    if (DirectiveRule(array[index], $"{path}/{index}", depth + 1) is { } problem) return problem;
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Static checks of every function call nested in a value: the function must exist in its catalog (when the
    /// renderer knows that catalog), may not be agentOnly, and literal arguments must have their wire types.
    /// </summary>
    private static A2uiProblem? Calls(A2uiSession session, string? surfaceCatalog, JsonNode? value, string path, string? inherited, int depth)
    {
        if (depth > A2uiProtocol.MaxDepth) return null;
        if (value is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
                if (Calls(session, surfaceCatalog, array[index], $"{path}/{index}", inherited, depth + 1) is { } problem) return problem;
            return null;
        }
        if (value is not JsonObject obj) return null;
        string? catalogForArgs = inherited;
        if (obj["@call"] is JsonValue nameValue && nameValue.GetValueKind() == JsonValueKind.String && nameValue.GetValue<string>() is var name && name != "@index")
        {
            var catalogId = obj["catalogId"]?.GetValue<string>() ?? inherited ?? surfaceCatalog;
            catalogForArgs = name == "formatString" ? catalogId : inherited;
            if (catalogId is not null && session.Catalogs.TryGetValue(catalogId, out var catalog))
            {
                if (!catalog.Functions.TryGetValue(name, out var function)) return Fail(path, $"Unrecognized function '{name}': catalog {catalogId} does not define it.");
                if (function.AllowedCallers == "agentOnly") return Fail(path, $"'{name}' is agentOnly: the renderer cannot call it.");
                if (ReferenceEquals(catalog, A2uiCatalog.Basic) && obj["args"] is JsonObject args && A2uiEvaluator.CheckArguments(function, args) is { } bad)
                    return Fail($"{path}/args/{JsonPointer.Escape(bad.Argument)}", bad.Message);
            }
        }
        foreach (var (key, child) in obj)
            if (key is not ("@call" or "catalogId") && Calls(session, surfaceCatalog, child, $"{path}/{JsonPointer.Escape(key)}", catalogForArgs, depth + 1) is { } problem) return problem;
        return null;
    }

    /// <summary>The names of every static @call nested in a value.</summary>
    public static IEnumerable<string> StaticCalls(JsonNode? value, int depth = 0)
    {
        if (depth > A2uiProtocol.MaxEvaluationDepth) throw A2uiException.Execution("The arguments nest too deeply.");
        if (value is JsonObject obj)
        {
            if (obj["@call"] is JsonValue name && name.GetValueKind() == JsonValueKind.String) yield return name.GetValue<string>();
            foreach (var (_, child) in obj) foreach (var nested in StaticCalls(child, depth + 1)) yield return nested;
        }
        else if (value is JsonArray array)
            foreach (var child in array) foreach (var nested in StaticCalls(child, depth + 1)) yield return nested;
    }
}