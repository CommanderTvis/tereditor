using System.Text;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>RFC 6901 JSON Pointers over a data model, with A2UI's relative paths and write rules.</summary>
public static class JsonPointer
{
    /// <summary>Splits an absolute pointer into unescaped tokens; "/" and "" are the root.</summary>
    public static IReadOnlyList<string> Parse(string pointer)
    {
        if (pointer.Length > A2uiProtocol.MaxPointerLength) throw A2uiException.Expression("Invalid path syntax: the path is too long.");
        if (pointer is "" or "/") return [];
        if (pointer[0] != '/') throw A2uiException.Expression($"Invalid path syntax: '{pointer}' is not an absolute path.");
        var tokens = pointer[1..].Split('/');
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (!token.Contains('~')) continue;
            var text = new StringBuilder(token.Length);
            for (var at = 0; at < token.Length; at++)
            {
                if (token[at] != '~') { text.Append(token[at]); continue; }
                if (at + 1 >= token.Length || token[at + 1] is not ('0' or '1')) throw A2uiException.Expression($"Invalid path syntax: '{pointer}' has an invalid escape.");
                text.Append(token[++at] == '0' ? '~' : '/');
            }
            tokens[index] = text.ToString();
        }
        return tokens;
    }

    /// <summary>Escapes one token for a pointer.</summary>
    public static string Escape(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>Joins tokens into an absolute pointer.</summary>
    public static string Join(IEnumerable<string> tokens)
    {
        var text = new StringBuilder();
        foreach (var token in tokens) text.Append('/').Append(Escape(token));
        return text.Length == 0 ? "/" : text.ToString();
    }

    /// <summary>
    /// Resolves a binding path against a scope: an absolute path stands, a relative one ("name", "./name", "a/b")
    /// is appended to the scope's absolute path.
    /// </summary>
    public static string Resolve(string path, string scope)
    {
        if (path.StartsWith('/')) return path;
        var relative = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path == "." ? "" : path;
        var basePath = scope is "" or "/" ? "" : scope.TrimEnd('/');
        return relative.Length == 0 ? (basePath.Length == 0 ? "/" : basePath) : basePath + "/" + relative;
    }

    /// <summary>The value at a pointer, or null when any step is missing.</summary>
    public static JsonNode? Get(JsonNode? root, string pointer)
    {
        var node = root;
        foreach (var token in Parse(pointer))
        {
            switch (node)
            {
                case JsonObject obj: node = obj.TryGetPropertyValue(token, out var child) ? child : null; break;
                case JsonArray array: node = Index(token) is { } index && index < array.Count ? array[index] : null; break;
                default: return null;
            }
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>Whether a pointer names a value that exists (as opposed to resolving to nothing).</summary>
    public static bool Exists(JsonNode? root, string pointer)
    {
        var node = root;
        foreach (var token in Parse(pointer))
        {
            switch (node)
            {
                case JsonObject obj when obj.TryGetPropertyValue(token, out var child): node = child; break;
                case JsonArray array when Index(token) is { } index && index < array.Count: node = array[index]; break;
                default: return false;
            }
        }
        return true;
    }

    /// <summary>An array index token: digits without a leading zero.</summary>
    private static int? Index(string token)
    {
        if (token.Length == 0 || token.Length > 9 || (token.Length > 1 && token[0] == '0')) return null;
        foreach (var c in token) if (c is < '0' or > '9') return null;
        return int.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Upserts a value. Missing objects along the way are created ("auto-vivification"); a null value deletes the key
    /// (an array element becomes null so later indices keep their place). Writing through a scalar, a non-numeric or
    /// leading-zero array token, or past the end of an array by more than one is refused. Returns the new root.
    /// </summary>
    public static JsonNode? Set(JsonNode? root, string pointer, JsonNode? value)
    {
        var tokens = Parse(pointer);
        if (value?.Parent is not null) value = value.DeepClone();
        if (tokens.Count == 0) return value;
        root ??= new JsonObject();
        var node = root;
        for (var at = 0; at < tokens.Count - 1; at++)
        {
            var token = tokens[at];
            JsonNode? child;
            switch (node)
            {
                case JsonObject obj:
                    if (!obj.TryGetPropertyValue(token, out child) || child is null) { child = new JsonObject(); obj[token] = child; }
                    break;
                case JsonArray array:
                    var index = Index(token) ?? throw A2uiException.DataProblem($"Cannot set path '{pointer}': non-numeric segment '{token}' for an array.");
                    if (index > array.Count) throw A2uiException.DataProblem($"Cannot set path '{pointer}': index {index} is past the end of the array.");
                    if (index == array.Count) { child = new JsonObject(); array.Add(child); }
                    else if ((child = array[index]) is null) { child = new JsonObject(); array[index] = child; }
                    break;
                default:
                    throw A2uiException.DataProblem($"Cannot set path '{pointer}': it writes through a value that is not an object or array.");
            }
            if (child is not (JsonObject or JsonArray)) throw A2uiException.DataProblem($"Cannot set path '{pointer}': it writes through a value that is not an object or array.");
            node = child;
        }
        var last = tokens[^1];
        switch (node)
        {
            case JsonObject obj:
                if (value is null) obj.Remove(last);
                else { obj.Remove(last); obj[last] = value; }
                break;
            case JsonArray array:
                if (last == "-" && value is not null) { array.Add(value); break; }
                var index = Index(last) ?? throw A2uiException.DataProblem($"Cannot set path '{pointer}': non-numeric segment '{last}' for an array.");
                if (index > array.Count) throw A2uiException.DataProblem($"Cannot set path '{pointer}': index {index} is past the end of the array.");
                if (index == array.Count) { if (value is not null) array.Add(value); }
                else array[index] = value;
                break;
        }
        return root;
    }
}