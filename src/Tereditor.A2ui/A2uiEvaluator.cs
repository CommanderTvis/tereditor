using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>What a surface lets the evaluator do outside itself.</summary>
public interface IA2uiEffects
{
    /// <summary>
    /// A function the renderer has no implementation of: route it to the agent (callAgentFunction). A reactive call
    /// (a binding or a check) may share an earlier identical call and its answer; an action call is always sent anew.
    /// </summary>
    A2uiAgentCall CallAgent(string surfaceId, string catalogId, string name, JsonObject args, bool reactive);

    /// <summary>Opens a URL that already passed the scheme check, on a user gesture.</summary>
    void OpenUrl(string url);
}

/// <summary>The state of a call routed to the agent: pending, answered with a value, or failed.</summary>
public sealed record A2uiAgentCall(bool Pending, JsonNode? Value = null, string? ErrorCode = null, string? ErrorMessage = null, string? FunctionCallId = null);

/// <summary>Where an expression is evaluated: a data model, a scope path, the template indices, and whether a user gesture started it.</summary>
public sealed class A2uiContext
{
    public A2uiContext(JsonNode? data, string? surfaceId, string? defaultCatalogId)
    {
        Data = data; SurfaceId = surfaceId; DefaultCatalogId = defaultCatalogId; State = new();
    }

    private A2uiContext(A2uiContext parent)
    {
        Data = parent.Data; SurfaceId = parent.SurfaceId; DefaultCatalogId = parent.DefaultCatalogId; Scope = parent.Scope;
        Indices = parent.Indices; Activated = parent.Activated; State = parent.State; Depth = parent.Depth;
    }

    public JsonNode? Data { get; }
    public string? SurfaceId { get; }
    public string? DefaultCatalogId { get; }

    /// <summary>The absolute path relative bindings resolve against ("/" at the root).</summary>
    public string Scope { get; private init; } = "/";

    /// <summary>The template indices from the outermost to the innermost; empty at the root.</summary>
    public IReadOnlyList<int> Indices { get; private init; } = [];

    /// <summary>Whether a user gesture (an action) started the evaluation.</summary>
    public bool Activated { get; private init; }

    internal int Depth { get; init; }

    /// <summary>Shared by every context derived from one evaluation.</summary>
    public EvaluationState State { get; }

    public sealed class EvaluationState
    {
        /// <summary>A routed agent call has not answered yet: the value shown is provisional.</summary>
        public bool Pending { get; set; }

        /// <summary>Evaluation errors met while resolving, already turned into null values.</summary>
        public List<A2uiException> Errors { get; } = [];
    }

    /// <summary>The scope of one template item.</summary>
    public A2uiContext Item(string scope, int index) => new(this) { Scope = scope, Indices = [.. Indices, index] };

    /// <summary>The same scope with a user gesture behind it.</summary>
    public A2uiContext WithActivation() => new(this) { Activated = true };

    internal A2uiContext Deeper()
    {
        if (Depth >= A2uiProtocol.MaxEvaluationDepth) throw A2uiException.Execution("The expression nests too deeply.");
        return new(this) { Depth = Depth + 1 };
    }
}

/// <summary>Evaluates A2UI dynamic values: literals, <c>{"@path"}</c> bindings and <c>{"@call"}</c> function calls.</summary>
public sealed class A2uiEvaluator(IReadOnlyDictionary<string, A2uiCatalog> catalogs, IA2uiEffects? effects = null)
{
    /// <summary>An evaluator over the basic catalog only.</summary>
    public static A2uiEvaluator Basic(IA2uiEffects? effects = null) => new(new Dictionary<string, A2uiCatalog> { [A2uiCatalog.Basic.CatalogId] = A2uiCatalog.Basic }, effects);

    public IReadOnlyDictionary<string, A2uiCatalog> Catalogs => catalogs;

    /// <summary>Resolves a dynamic value. A literal object has its doubled "@@" keys unescaped.</summary>
    public JsonNode? Resolve(JsonNode? value, A2uiContext context)
    {
        switch (value)
        {
            case JsonObject obj when obj.ContainsKey("@path"):
                return Read(obj["@path"], context);
            case JsonObject obj when obj.ContainsKey("@call"):
                return Call(obj, context.Deeper(), null);
            case JsonObject obj:
                return Unescape(obj);
            case JsonArray array:
                return array.DeepClone();
            case JsonValue scalar:
                return scalar.GetValueKind() == JsonValueKind.Null ? null : scalar.DeepClone();
            default:
                return null;
        }
    }

    /// <summary>Resolves a value, turning an evaluation error into null and recording it (a binding failure leaves the component mounted).</summary>
    public JsonNode? ResolveSafe(JsonNode? value, A2uiContext context)
    {
        try { return Resolve(value, context); }
        catch (A2uiException error) { context.State.Errors.Add(error); return null; }
    }

    /// <summary>A resolved value as a string (null as "").</summary>
    public string String(JsonNode? value, A2uiContext context) => A2uiFormat.Stringify(ResolveSafe(value, context));

    /// <summary>A resolved value coerced to a boolean by the DynamicBoolean table.</summary>
    public bool Boolean(JsonNode? value, A2uiContext context) => ToBoolean(ResolveSafe(value, context));

    /// <summary>A resolved value as a number, or null.</summary>
    public double? Number(JsonNode? value, A2uiContext context) => A2uiFormat.Number(ResolveSafe(value, context));

    private static JsonObject Unescape(JsonObject obj)
    {
        var result = new JsonObject();
        foreach (var (key, child) in obj)
            result[key.StartsWith("@@", StringComparison.Ordinal) ? key[1..] : key] = child is JsonObject nested && !nested.ContainsKey("@path") && !nested.ContainsKey("@call") ? Unescape(nested) : child?.DeepClone();
        return result;
    }

    private static JsonNode? Read(JsonNode? path, A2uiContext context)
    {
        if (path is not JsonValue pathValue || pathValue.GetValueKind() != JsonValueKind.String) throw A2uiException.Expression("@path must be a string.");
        var absolute = JsonPointer.Resolve(pathValue.GetValue<string>(), context.Scope);
        return JsonPointer.Get(context.Data, absolute)?.DeepClone();
    }

    /// <summary>The DynamicBoolean coercion table: a ValidationResult gives its valid flag, "true"/"false" strings parse, 0 is false.</summary>
    public static bool ToBoolean(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject obj when obj["valid"] is JsonValue valid && valid.GetValueKind() is JsonValueKind.True or JsonValueKind.False:
                return valid.GetValue<bool>();
            case JsonValue scalar:
                return scalar.GetValueKind() switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.String => scalar.GetValue<string>().Equals("true", StringComparison.OrdinalIgnoreCase),
                    JsonValueKind.Number => A2uiFormat.Double(scalar) != 0,
                    _ => false
                };
            default:
                return false;
        }
    }

    /// <summary>A function call's catalog: its own catalogId, the one inherited from an enclosing formatString template, else the surface default.</summary>
    public A2uiCatalog ResolveCatalog(string? explicitId, string? inherited, A2uiContext context, string what)
    {
        var id = explicitId ?? inherited ?? context.DefaultCatalogId
            ?? throw A2uiException.Catalog($"{what} names no catalogId and the surface has no default catalogId.");
        return catalogs.TryGetValue(id, out var catalog) ? catalog : throw A2uiException.Catalog($"Catalog not found: {id}");
    }

    /// <summary>Evaluates a FunctionCall object.</summary>
    /// <param name="inheritedCatalog">The catalog of an enclosing formatString, for calls inside its template.</param>
    public JsonNode? Call(JsonObject call, A2uiContext context, string? inheritedCatalog)
    {
        if (call["@call"] is not JsonValue nameValue || nameValue.GetValueKind() != JsonValueKind.String) throw A2uiException.Expression("@call must be a string.");
        var name = nameValue.GetValue<string>();
        var args = call["args"] as JsonObject ?? [];
        if (call["args"] is { } rawArgs && rawArgs is not JsonObject) throw A2uiException.Expression($"The arguments of '{name}' must be an object.");
        if (name == "@index")
        {
            if (context.Indices.Count == 0) throw A2uiException.Execution("The @index function can only be evaluated inside a collection template iteration scope.");
            var offset = args["offset"] is { } offsetValue ? A2uiFormat.Number(Resolve(offsetValue, context)) ?? 0 : 0;
            return JsonValue.Create(context.Indices[^1] + offset);
        }
        var explicitCatalog = call["catalogId"] is JsonValue catalogValue && catalogValue.GetValueKind() == JsonValueKind.String ? catalogValue.GetValue<string>() : null;
        var catalog = ResolveCatalog(explicitCatalog, inheritedCatalog, context, $"The call to '{name}'");
        if (!catalog.Functions.TryGetValue(name, out var definition) || !Implemented(catalog, name))
            return Route(catalog, definition, name, args, context);
        if (definition.AllowedCallers == "agentOnly") throw A2uiException.Expression($"'{name}' cannot be called by renderer: it is agentOnly.");
        if (definition.RequiresUserActivation && !context.Activated) throw A2uiException.Expression($"'{name}' needs a user gesture and cannot run in a binding or check.");
        foreach (var argument in definition.Arguments.Where(argument => argument.Required))
            if (!args.ContainsKey(argument.Name)) throw A2uiException.Expression($"'{name}' needs the argument '{argument.Name}'.");
        return Execute(catalog, definition, args, context);
    }

    /// <summary>Whether this renderer can run a catalog's function itself.</summary>
    private static bool Implemented(A2uiCatalog catalog, string name) => ReferenceEquals(catalog, A2uiCatalog.Basic) || catalog.CatalogId == A2uiCatalog.Basic.CatalogId
        ? A2uiCatalog.Basic.Functions.ContainsKey(name) : false;

    private JsonNode? Route(A2uiCatalog catalog, A2uiFunctionDef? definition, string name, JsonObject args, A2uiContext context)
    {
        if (definition is { AllowedCallers: "agentOnly" }) throw A2uiException.Expression($"'{name}' cannot be called by renderer: it is agentOnly.");
        if (definition is { RequiresUserActivation: true } && !context.Activated) throw A2uiException.Expression($"'{name}' needs a user gesture and cannot run in a binding or check.");
        if (effects is null || context.SurfaceId is null) throw A2uiException.Expression($"Unknown function '{name}' in catalog {catalog.CatalogId}.");
        var resolved = new JsonObject();
        foreach (var (key, value) in args) resolved[key] = Resolve(value, context.Deeper());
        var state = effects.CallAgent(context.SurfaceId, catalog.CatalogId, name, resolved, reactive: !context.Activated);
        if (state.Pending) { context.State.Pending = true; return null; }
        if (state.ErrorCode is not null) throw new A2uiException("ExpressionError", "EXPRESSION_ERROR", $"The agent function '{name}' failed: {state.ErrorCode}: {state.ErrorMessage}");
        return state.Value?.DeepClone();
    }

    /// <summary>
    /// The wire checks on a call's literal arguments, applied when a component arrives: (argument, reason) or null. They do
    /// not run at evaluation, where the protocol coerces values instead of refusing them.
    /// </summary>
    public static (string Argument, string Message)? CheckArguments(A2uiFunctionDef definition, JsonObject args)
    {
        foreach (var (key, value) in args)
        {
            if (definition.Argument(key) is not { } argument) return (key, $"'{definition.Name}' has no argument '{key}'.");
            if (value is JsonObject dynamic && (dynamic.ContainsKey("@path") || dynamic.ContainsKey("@call")))
            {
                if (argument.Kind is A2uiKind.Number or A2uiKind.Integer or A2uiKind.Boolean or A2uiKind.String or A2uiKind.Enum)
                    return (key, $"'{definition.Name}.{key}' takes a literal value, not a binding.");
                continue;
            }
            var kind = value?.GetValueKind() ?? JsonValueKind.Null;
            var ok = argument.Kind switch
            {
                A2uiKind.DynamicString or A2uiKind.String => kind is JsonValueKind.String,
                A2uiKind.DynamicNumber or A2uiKind.Number => kind is JsonValueKind.Number,
                A2uiKind.Integer => kind is JsonValueKind.Number && A2uiFormat.Double(value!.AsValue()) is var number && number == Math.Floor(number) && number >= 0,
                A2uiKind.DynamicBoolean or A2uiKind.Boolean => kind is JsonValueKind.True or JsonValueKind.False,
                A2uiKind.BooleanList => value is JsonArray { Count: >= 2 },
                A2uiKind.Url => kind is JsonValueKind.String,
                A2uiKind.DynamicStringList => value is JsonArray list && list.All(item => item?.GetValueKind() == JsonValueKind.String),
                _ => true
            };
            if (!ok) return (key, $"'{definition.Name}.{key}' (value) has the wrong type: expected {argument.Kind}.");
        }
        foreach (var argument in definition.Arguments.Where(argument => argument.Required))
            if (!args.ContainsKey(argument.Name)) return (argument.Name, $"'{definition.Name}' needs the argument '{argument.Name}'.");
        if (definition.Name is "length" or "numeric" && !args.ContainsKey("min") && !args.ContainsKey("max"))
            return ("min", $"'{definition.Name}' needs 'min' or 'max'.");
        return null;
    }

    private static JsonObject Valid(bool valid) => new() { ["valid"] = valid };

    private JsonNode? Execute(A2uiCatalog catalog, A2uiFunctionDef definition, JsonObject args, A2uiContext context)
    {
        JsonNode? Arg(string name) => args.TryGetPropertyValue(name, out var value) ? Resolve(value, context) : null;
        string? Text(string name) => args.ContainsKey(name) ? A2uiFormat.Stringify(Arg(name)) : null;
        double? Number(string name) => A2uiFormat.Number(Arg(name));
        bool? Flag(string name) => args.ContainsKey(name) ? ToBoolean(Arg(name)) : null;
        int? Digits(string name)
        {
            if (!args.ContainsKey(name)) return null;
            var value = Arg(name);
            if (value is not null && value.GetValueKind() != JsonValueKind.Number) throw A2uiException.Expression($"'{definition.Name}.{name}' must be a number.");
            return A2uiFormat.Number(value) is { } digits ? (int)Math.Clamp(Math.Floor(digits), 0, 20) : null;
        }

        switch (definition.Name)
        {
            case "required":
                var required = Arg("value");
                return Valid(required switch
                {
                    null => false,
                    JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String => scalar.GetValue<string>().Length > 0,
                    JsonValue scalar when scalar.GetValueKind() == JsonValueKind.Null => false,
                    JsonArray array => array.Count > 0,
                    _ => true
                });
            case "regex":
                return Valid(A2uiRegex.Test(Text("pattern") ?? "", Text("value") ?? ""));
            case "length":
                var measured = Arg("value");
                double length = measured is JsonArray items ? items.Count : A2uiFormat.Stringify(measured).EnumerateRunes().Count();
                return Valid((Number("min") is not { } min || length >= min) && (Number("max") is not { } max || length <= max));
            case "numeric":
                if (Number("value") is not { } numeric) return Valid(false);
                return Valid((Number("min") is not { } low || numeric >= low) && (Number("max") is not { } high || numeric <= high));
            case "email":
                return A2uiFormat.IsEmail(Text("value") ?? "") ? Valid(true)
                    : new JsonObject { ["valid"] = false, ["code"] = "INVALID_EMAIL", ["message"] = "Please enter a valid email address (e.g. user@example.com).", ["severity"] = "error" };
            case "formatString":
                return JsonValue.Create(FormatString(Text("value") ?? "", catalog.CatalogId, context));
            case "formatNumber":
                return JsonValue.Create(A2uiFormat.FormatNumber(Number("value"), Digits("decimals"), Flag("grouping") ?? true));
            case "formatCurrency":
                return JsonValue.Create(A2uiFormat.FormatCurrency(Number("value"), Text("currency") ?? "", Digits("decimals"), Flag("grouping") ?? true));
            case "formatDate":
                return JsonValue.Create(A2uiFormat.FormatDate(Arg("value"), Text("format") ?? "ISO"));
            case "pluralize":
                return JsonValue.Create(A2uiFormat.Pluralize(Number("value"), form => args.ContainsKey(form) ? Text(form) : null));
            case "openUrl":
                var url = Text("url") ?? "";
                if (A2uiUrls.Link(url) is not { } link) throw A2uiException.Expression($"openUrl refuses '{(url.Length > 80 ? url[..80] + "…" : url)}': only http and https addresses open.");
                effects?.OpenUrl(link);
                return null;
            case "and":
            case "or":
                if (args["values"] is not JsonArray { Count: >= 2 } values) throw A2uiException.Expression($"'{definition.Name}' needs at least two values.");
                var all = definition.Name == "and";
                foreach (var item in values)
                {
                    var flag = ToBoolean(Resolve(item, context));
                    if (all && !flag) return JsonValue.Create(false);
                    if (!all && flag) return JsonValue.Create(true);
                }
                return JsonValue.Create(all);
            case "not":
                return JsonValue.Create(!ToBoolean(Arg("value")));
            default:
                throw A2uiException.Expression($"Unknown function '{definition.Name}'.");
        }
    }

    /// <summary>Interpolates a template: paths resolve against the scope, calls run in the template's catalog.</summary>
    public string FormatString(string template, string catalogId, A2uiContext context)
    {
        IReadOnlyList<JsonNode?> parts;
        try { parts = A2uiTemplate.Parse(template); }
        catch (A2uiTemplate.ParseException error) { throw A2uiException.Expression(error.Message); }
        var text = new System.Text.StringBuilder();
        foreach (var part in parts)
        {
            text.Append(A2uiFormat.Stringify(TemplateValue(part, catalogId, context)));
            if (text.Length > A2uiProtocol.MaxStringLength) throw A2uiException.Execution("The formatted string is too long.");
        }
        return text.ToString();
    }

    private JsonNode? TemplateValue(JsonNode? part, string catalogId, A2uiContext context)
    {
        if (part is not JsonObject obj) return part?.DeepClone();
        if (obj["path"] is JsonValue path) return Read(path, context);
        return Call(TemplateCall(obj, catalogId), context.Deeper(), null);
    }

    /// <summary>A parsed template call as a FunctionCall: paths become bindings, nested calls run in the template's catalog too.</summary>
    private static JsonObject TemplateCall(JsonObject parsed, string catalogId)
    {
        var name = parsed["call"]!.GetValue<string>();
        var args = new JsonObject();
        foreach (var (key, value) in parsed["args"] as JsonObject ?? [])
            args[key] = value switch
            {
                JsonObject nested when nested["path"] is { } nestedPath => new JsonObject { ["@path"] = nestedPath.DeepClone() },
                JsonObject nested => TemplateCall(nested, catalogId),
                _ => value?.DeepClone()
            };
        var call = new JsonObject { ["@call"] = name, ["args"] = args };
        if (!name.StartsWith('@')) call["catalogId"] = catalogId;
        return call;
    }
}