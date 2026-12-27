using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.A2ui;

namespace Tereditor.Checks;

/// <summary>
/// Runs the official A2UI v1.0 conformance cases (vendored from a2ui-project/a2ui conformance/core, converted to JSON
/// in Fixtures/a2ui/conformance.json) against the engine: function evaluation, formatString parsing, and message
/// processing with resolved surface state, checks and renderer errors. The official suites that drive SDK interfaces are
/// not vendored (<c>catalog</c>, <c>common_types</c>, <c>agent_to_renderer</c>, <c>data_model</c>, <c>data_context</c>,
/// <c>node_resolution</c>, <c>rpc_functions</c>, <c>agent_function_routing</c>, <c>actions</c>, <c>accessibility</c>,
/// <c>adapter_conformance</c>, <c>process_messages</c>, scaling): this engine does not expose those interfaces.
/// </summary>
internal static class A2uiConformanceChecks
{
    /// <summary>Cases the renderer does not run, each with the reason. A reason names a design choice, never a failure.</summary>
    private static readonly Dictionary<string, string> Skips = new(StringComparer.Ordinal)
    {
        ["test_error_response_update_components_unallowed_parent"] = "Composition constraints (allowedParents) belong to custom catalogs; the renderer draws only the basic catalog, which declares none.",
        ["test_error_response_update_components_unallowed_parent_root"] = "Composition constraints (allowedParents) belong to custom catalogs; the renderer draws only the basic catalog, which declares none.",
        ["test_error_response_update_components_unallowed_child"] = "Composition constraints (allowedChildren) belong to custom catalogs; the renderer draws only the basic catalog, which declares none."
    };

    private static string Fixture(params string[] parts) => Path.Combine([AppContext.BaseDirectory, "Fixtures", "a2ui", .. parts]);

    public static void Run()
    {
        var document = JsonNode.Parse(File.ReadAllText(Fixture("conformance.json")), documentOptions: new JsonDocumentOptions { MaxDepth = 1024 })!;
        var failures = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (suite, cases) in document["suites"]!.AsObject())
            foreach (var item in cases!.AsArray())
            {
                var test = item!.AsObject();
                var name = test["name"]!.GetValue<string>();
                if (Skips.ContainsKey(name)) continue;
                total++;
                string? problem;
                try
                {
                    problem = test["action"]!.GetValue<string>() switch
                    {
                        "evaluate_function" => EvaluateFunction(test),
                        "parse_expression_template" => ParseTemplate(test),
                        "validate" => Validate(suite, test),
                        var other => $"unknown action {other}"
                    };
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    problem = "threw " + error.GetType().Name + ": " + error.Message;
                }
                if (problem is not null) failures.Add($"{suite}/{name}: {problem}");
                else counts[suite] = counts.GetValueOrDefault(suite) + 1;
            }
        foreach (var name in Skips.Keys)
            if (!document["suites"]!.AsObject().Any(suite => suite.Value!.AsArray().Any(test => test!["name"]!.GetValue<string>() == name)))
                failures.Add($"skip list names a case the suites do not have: {name}");
        var examples = Examples(failures);
        Console.WriteLine($"A2UI examples: {examples} official examples process with no errors and resolve every component");
        Console.WriteLine($"A2UI conformance: {total - failures.Count}/{total} passed ({string.Join(", ", counts.Select(pair => pair.Key + " " + pair.Value))}), {Skips.Count} skipped");
        if (failures.Count > 0) throw new InvalidOperationException($"{failures.Count} A2UI conformance cases failed:\n" + string.Join('\n', failures));
    }

    /// <summary>The basic catalog's official examples: every message is accepted, the finished surfaces are whole, and every component resolves.</summary>
    internal static int Examples(List<string> failures)
    {
        var files = Directory.GetFiles(Fixture("examples"), "*.json").Order(StringComparer.Ordinal).ToArray();
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var session = new A2uiSession();
            var messages = JsonNode.Parse(File.ReadAllText(file))!["messages"]!.AsArray().Select(message => message?.DeepClone()).ToArray();
            var errors = session.Process(messages).Where(message => message["error"] is not null).Select(message => A2uiProtocol.Json(message["error"])).ToList();
            foreach (var surface in session.Surfaces)
            {
                // An example may leave replaced loading placeholders unreachable (incremental-dashboard); they are never drawn.
                errors.AddRange(A2uiTree.Integrity(session, surface).Where(problem => !problem.Contains("is not reachable", StringComparison.Ordinal)));
                var root = A2uiTree.Build(session, surface);
                if (root is null) errors.Add($"{surface.Id} has no root");
                foreach (var node in Nodes(root))
                {
                    if (node.State != A2uiNodeState.Ok) errors.Add($"{node.ComponentId}: {node.Placeholder}");
                    else
                        try { A2uiTree.Resolve(session, node); }
                        catch (A2uiException error) { errors.Add($"{node.ComponentId}: {error.Message}"); }
                }
            }
            if (errors.Count > 0) failures.Add($"example {name}: {string.Join("; ", errors)}");
        }
        return files.Length;
    }

    // Catalogs

    private static readonly Dictionary<string, A2uiCatalog> Loaded = new(StringComparer.Ordinal);

    private static Dictionary<string, A2uiCatalog> Catalogs(JsonObject test)
    {
        // The suites name the basic catalog by its alias "basic" and, in places, by an earlier id.
        var catalogs = new Dictionary<string, A2uiCatalog>(StringComparer.Ordinal)
        {
            [A2uiCatalog.Basic.CatalogId] = A2uiCatalog.Basic,
            ["basic"] = A2uiCatalog.Basic,
            ["https://a2ui.org/catalogs/basic/v1/catalog.json"] = A2uiCatalog.Basic
        };
        if (test["catalog"] is JsonObject inline && inline["catalogId"] is not null) { var catalog = FromJson(inline); catalogs[catalog.CatalogId] = catalog; }
        foreach (var entry in test["catalogs"] as JsonArray ?? [])
            if (entry is JsonObject document && document["catalogId"] is not null) { var catalog = FromJson(document); catalogs[catalog.CatalogId] = catalog; }
        var paths = (test["catalogPaths"] as JsonArray)?.Select(path => path!.GetValue<string>()).ToList() ?? [];
        if (test["catalogPath"] is JsonValue single) paths.Add(single.GetValue<string>());
        foreach (var path in paths)
        {
            if (path == "catalogs/basic/v1/catalog.json") continue;
            var file = Fixture("catalogs", Path.GetFileName(path));
            if (!File.Exists(file)) continue; // An older catalog the renderer does not load: naming it fails as an unknown catalog.
            if (!Loaded.TryGetValue(file, out var catalog)) Loaded[file] = catalog = FromJson(JsonNode.Parse(File.ReadAllText(file))!.AsObject());
            catalogs[catalog.CatalogId] = catalog;
        }
        return catalogs;
    }

    /// <summary>A custom catalog from its definition document: property names only (the renderer draws none of its components).</summary>
    internal static A2uiCatalog FromJson(JsonObject document)
    {
        var components = new Dictionary<string, A2uiComponentDef>(StringComparer.Ordinal);
        foreach (var (name, schema) in document["components"] as JsonObject ?? [])
        {
            var properties = new List<A2uiProperty>();
            foreach (var part in (schema?["allOf"] as JsonArray)?.Append(schema) ?? [schema])
                foreach (var (property, _) in part?["properties"] as JsonObject ?? [])
                    if (property is not "component" and not "id" && properties.All(existing => existing.Name != property))
                    {
                        var propertySchema = part!["properties"]![property];
                        properties.Add(new A2uiProperty(property, Kind(propertySchema), part["required"] is JsonArray required && required.Any(name => name?.GetValue<string>() == property),
                            (propertySchema?["enum"] as JsonArray)?.Select(value => value!.GetValue<string>()).ToArray()));
                    }
            components[name] = new A2uiComponentDef(name, properties);
        }
        var functions = new Dictionary<string, A2uiFunctionDef>(StringComparer.Ordinal);
        foreach (var (name, schema) in document["functions"] as JsonObject ?? [])
        {
            var arguments = ((schema?["properties"]?["args"]?["properties"] as JsonObject) ?? []).Select(pair => new A2uiProperty(pair.Key, A2uiKind.Any)).ToArray();
            functions[name] = new A2uiFunctionDef(name, schema?["returnType"]?.GetValue<string>() ?? "any", arguments, schema?["allowedCallers"]?.GetValue<string>() ?? "rendererOnly",
                schema?["requiresUserActivation"]?.GetValue<bool>() ?? false);
        }
        return new A2uiCatalog(document["catalogId"]!.GetValue<string>(), document["protocolVersion"]?.GetValue<string>() ?? "1.0", components, functions);
    }

    private static A2uiKind Kind(JsonNode? schema)
    {
        static bool Refers(JsonNode? node, string name) => node?["$ref"]?.GetValue<string>()?.EndsWith("/" + name, StringComparison.Ordinal) == true;
        if (Refers(schema, "ComponentId")) return A2uiKind.Child;
        if (Refers(schema, "ChildList") || (schema?["type"]?.GetValue<string>() == "array" && Refers(schema["items"], "ComponentId"))) return A2uiKind.ChildList;
        if (Refers(schema, "Action")) return A2uiKind.Action;
        if (schema?["enum"] is JsonArray) return A2uiKind.Enum;
        return A2uiKind.Any;
    }

    // evaluate_function

    private static string? EvaluateFunction(JsonObject test)
    {
        var catalogs = Catalogs(test);
        var session = new A2uiSession(catalogs);
        var surface = test["surface"] as JsonObject;
        var defaultCatalog = surface is null ? A2uiCatalog.Basic.CatalogId : surface["catalogId"]?.GetValue<string>();
        var context = new A2uiContext(test["dataModel"]?.DeepClone() ?? new JsonObject(), "main", defaultCatalog);
        if (surface is null) context = context.WithActivation(); // A direct call runs the function itself, as the reference harnesses do.
        var call = new JsonObject { ["@call"] = test["function"]!.GetValue<string>(), ["args"] = test["args"]?.DeepClone() ?? new JsonObject() };
        if (test["catalogId"] is JsonValue catalogId) call["catalogId"] = catalogId.GetValue<string>();
        JsonNode? result;
        try { result = session.Evaluator.Call(call, context, null); }
        catch (A2uiException error)
        {
            if (test["expectError"] is not JsonObject expected) return $"unexpected {error.Category}: {error.Message}";
            var category = expected["category"]?.GetValue<string>();
            return category is null || category == error.Category ? null : $"expected {category}, got {error.Category}: {error.Message}";
        }
        if (test["expectError"] is JsonObject wanted) return $"expected {wanted["category"]}, got {A2uiProtocol.Json(result)}";
        var expect = test["expect"];
        if (expect is JsonValue boolean && boolean.GetValueKind() is JsonValueKind.True or JsonValueKind.False && result is JsonObject validation && validation["valid"] is { } valid)
            result = valid;
        return Same(expect, result) ? null : $"expected {A2uiProtocol.Json(expect)}, got {A2uiProtocol.Json(result)}";
    }

    // parse_expression_template

    private static string? ParseTemplate(JsonObject test)
    {
        IReadOnlyList<JsonNode?> parts;
        try { parts = A2uiTemplate.Parse(test["input"]!.GetValue<string>()); }
        catch (A2uiTemplate.ParseException error)
        {
            if (test["expect_error"] is not JsonObject expected) return "unexpected parse error: " + error.Message;
            var message = expected["message"]?.GetValue<string>();
            return message is null || error.Message.Contains(message, StringComparison.OrdinalIgnoreCase) ? null : $"expected message containing '{message}', got '{error.Message}'";
        }
        if (test["expect_error"] is JsonObject) return "expected a parse error, got " + A2uiProtocol.Json(new JsonArray([.. parts.Select(part => part?.DeepClone())]));
        var actual = new JsonArray([.. parts.Select(part => part?.DeepClone())]);
        return Same(test["expect"], actual) ? null : $"expected {A2uiProtocol.Json(test["expect"])}, got {A2uiProtocol.Json(actual)}";
    }

    // validate

    private static readonly Dictionary<string, string[]> Codes = new(StringComparer.Ordinal)
    {
        // The validator suites call every structural problem a ValidationError; the renderer reports the protocol code.
        ["ValidationError"] = ["VALIDATION_FAILED", "INVALID_FUNCTION_CALL", "INTEGRITY_ERROR", "RECURSION_LIMIT_EXCEEDED"],
        ["IntegrityError"] = ["INTEGRITY_ERROR", "RECURSION_LIMIT_EXCEEDED"],
        ["CatalogError"] = ["CATALOG_NOT_FOUND"],
        ["DataError"] = ["DATA_ERROR"],
        ["RecursionError"] = ["RECURSION_LIMIT_EXCEEDED"],
        ["ExpressionError"] = ["EXPRESSION_ERROR", "EXECUTION_ERROR"]
    };

    private sealed record Reported(string Code, string Message, JsonObject Body);

    private static string? Validate(string suite, JsonObject test)
    {
        var session = new A2uiSession(Catalogs(test));
        var strict = test["strictMode"]?.GetValue<bool>() ?? suite is "validator_v1_0" or "error_responses";
        var steps = test["steps"] as JsonArray ?? [new JsonObject { ["payload"] = test["payload"]?.DeepClone() }];
        var all = new List<Reported>();
        foreach (var step in steps.OfType<JsonObject>())
        {
            var messages = (step["payload"] ?? step["messages"]) switch
            {
                JsonArray array => array.Select(message => message?.DeepClone()).ToArray(),
                JsonNode one => [one.DeepClone()],
                null => []
            };
            var reported = session.Process(messages).Where(message => message["error"] is not null)
                .Select(message => message["error"]!.AsObject()).Select(error => new Reported(error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>(), error)).ToList();
            if (strict && messages.Any(message => message?["createSurface"]?["components"] is not null || message?["updateComponents"] is not null))
                foreach (var surface in session.Surfaces)
                    foreach (var problem in A2uiTree.Integrity(session, surface))
                        reported.Add(new Reported(problem.StartsWith("Global recursion", StringComparison.Ordinal) ? "RECURSION_LIMIT_EXCEEDED" : "INTEGRITY_ERROR", problem, new JsonObject { ["surfaceId"] = surface.Id, ["message"] = problem }));
            reported.AddRange(Render(session));
            all.AddRange(reported);
            if (step["expectError"] is JsonNode expected)
            {
                if (Match(expected, reported) is { } problem) return problem;
                continue;
            }
            if (test["expectError"] is null && reported.Count > 0) return "unexpected errors: " + string.Join("; ", reported.Select(error => error.Code + " " + error.Message));
            if (step["expect"] is JsonObject stepExpect && Surfaces(session, stepExpect) is { } stepProblem) return stepProblem;
        }
        if (test["expectError"] is JsonNode caseError) return Match(caseError, all);
        return test["expect"] is JsonObject expect ? Surfaces(session, expect) : null;
    }

    /// <summary>Resolves every node of every surface; an evaluation failure is a renderer error for that surface.</summary>
    private static List<Reported> Render(A2uiSession session)
    {
        var errors = new List<Reported>();
        foreach (var surface in session.Surfaces)
            foreach (var node in Nodes(A2uiTree.Build(session, surface)))
            {
                if (node.State != A2uiNodeState.Ok) continue;
                try { A2uiTree.Resolve(session, node); }
                catch (A2uiException error) { errors.Add(new Reported("VALIDATION_FAILED", error.Message, new JsonObject { ["surfaceId"] = surface.Id, ["message"] = error.Message })); }
            }
        return errors;
    }

    private static IEnumerable<A2uiNode> Nodes(A2uiNode? node)
    {
        if (node is null) yield break;
        yield return node;
        foreach (var child in node.Children.Concat(node.Slots.Values))
            foreach (var descendant in Nodes(child)) yield return descendant;
    }

    private static string? Match(JsonNode expected, List<Reported> reported)
    {
        if (expected is JsonValue text) expected = new JsonObject { ["message"] = text.GetValue<string>() };
        var category = expected["category"]?.GetValue<string>();
        var rendererError = expected["rendererError"]?["error"] as JsonObject;
        var codes = rendererError?["code"]?.GetValue<string>() is { } code ? [code] : category is null ? null : Codes.GetValueOrDefault(category, []);
        var message = expected["message"]?.GetValue<string>();
        var rendererMessage = rendererError?["message"]?.GetValue<string>();
        foreach (var error in reported)
        {
            if (codes is not null && !codes.Contains(error.Code)) continue;
            if (message is not null && !error.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) continue;
            if (rendererMessage is not null && !error.Message.Contains(rendererMessage, StringComparison.OrdinalIgnoreCase)) continue;
            if (rendererError?["surfaceId"]?.GetValue<string>() is { } surfaceId && error.Body["surfaceId"]?.GetValue<string>() != surfaceId) continue;
            if (rendererError?["functionCallId"]?.GetValue<string>() is { } callId && error.Body["functionCallId"]?.GetValue<string>() != callId) continue;
            // A schema validator may point at the object that holds a bad field; the renderer points at the field itself.
            if (rendererError?["path"]?.GetValue<string>() is { } path && error.Body["path"]?.GetValue<string>() is var reportedPath && reportedPath != path && reportedPath?.StartsWith(path + "/", StringComparison.Ordinal) != true) continue;
            return null;
        }
        return $"expected error {A2uiProtocol.Json(expected)}, got " + (reported.Count == 0 ? "none" : string.Join("; ", reported.Select(error => A2uiProtocol.Json(error.Body) + " " + error.Code)));
    }

    private static string? Surfaces(A2uiSession session, JsonObject expect)
    {
        foreach (var (surfaceId, wanted) in expect["surfaces"] as JsonObject ?? [])
        {
            var surface = session.Surface(surfaceId);
            if (surface is null) return $"surface {surfaceId} does not exist";
            if (wanted?["dataModel"] is { } data && !Same(data, surface.Data)) return $"{surfaceId} data model: expected {A2uiProtocol.Json(data)}, got {A2uiProtocol.Json(surface.Data)}";
            var nodes = new Dictionary<string, A2uiNode>(StringComparer.Ordinal);
            foreach (var node in Nodes(A2uiTree.Build(session, surface)))
                nodes.TryAdd(node.Context.Indices.Count == 0 ? node.ComponentId : node.ComponentId + "_" + string.Join('_', node.Context.Indices.Select(index => index.ToString(CultureInfo.InvariantCulture))), node);
            switch (wanted?["components"])
            {
                case JsonObject map:
                    foreach (var (id, properties) in map)
                        if (Component(session, nodes, id, properties as JsonObject) is { } problem) return problem;
                    break;
                case JsonArray list:
                    if (list.Count != surface.Components.Count) return $"{surfaceId}: expected {list.Count} components, got {surface.Components.Count}";
                    foreach (var entry in list.OfType<JsonObject>())
                        if (Component(session, nodes, entry["id"]!.GetValue<string>(), entry) is { } problem) return problem;
                    break;
            }
            foreach (var (key, kind) in new[] { ("isValid", 0), ("validationErrors", 1), ("validationResults", 2), ("validationResult", 3) })
                foreach (var (id, value) in wanted?[key] as JsonObject ?? [])
                {
                    if (!nodes.TryGetValue(id, out var node)) return $"{surfaceId}: no rendered component {id}";
                    var results = A2uiTree.Checks(session, node);
                    var failing = results.Where(result => result["valid"]?.GetValue<bool>() == false).ToArray();
                    JsonNode? actual = kind switch
                    {
                        0 => A2uiTree.IsValid(results),
                        1 => new JsonArray([.. failing.Where(result => (result["severity"]?.GetValue<string>() ?? "error") == "error").Select(result => (JsonNode?)result["message"]?.DeepClone())]),
                        2 => new JsonArray([.. failing.Select(result => (JsonNode?)result.DeepClone())]),
                        _ => failing.FirstOrDefault()?.DeepClone() ?? new JsonObject { ["valid"] = true }
                    };
                    if (!(kind == 3 ? Subset(value, actual) : Same(value, actual))) return $"{surfaceId}/{id} {key}: expected {A2uiProtocol.Json(value)}, got {A2uiProtocol.Json(actual)}";
                }
        }
        return null;
    }

    private static string? Component(A2uiSession session, Dictionary<string, A2uiNode> nodes, string id, JsonObject? wanted)
    {
        if (!nodes.TryGetValue(id, out var node)) return $"no rendered component {id} (have {string.Join(", ", nodes.Keys)})";
        var resolved = A2uiTree.Resolve(session, node);
        foreach (var (property, value) in wanted ?? [])
        {
            if (property == "id") continue;
            var actual = resolved[property] ?? node.Definition?[property];
            if (!Same(value, actual)) return $"{id}.{property}: expected {A2uiProtocol.Json(value)}, got {A2uiProtocol.Json(actual)}";
        }
        return null;
    }

    private static bool Subset(JsonNode? expected, JsonNode? actual) => expected is JsonObject wanted && actual is JsonObject have
        ? wanted.All(pair => have.ContainsKey(pair.Key) && Same(pair.Value, have[pair.Key]))
        : Same(expected, actual);

    /// <summary>Deep JSON equality that compares numbers by value.</summary>
    internal static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is JsonObject left && b is JsonObject right) return left.Count == right.Count && left.All(pair => right.ContainsKey(pair.Key) && Same(pair.Value, right[pair.Key]));
        if (a is JsonArray first && b is JsonArray second) return first.Count == second.Count && first.Zip(second).All(pair => Same(pair.First, pair.Second));
        if (a is JsonValue x && b is JsonValue y)
        {
            if (x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number)
                return double.Parse(x.ToJsonString(), CultureInfo.InvariantCulture) == double.Parse(y.ToJsonString(), CultureInfo.InvariantCulture);
            return JsonNode.DeepEquals(x, y);
        }
        return false;
    }
}