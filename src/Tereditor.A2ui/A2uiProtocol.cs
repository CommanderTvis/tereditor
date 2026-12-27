using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>Constants of the A2UI v1.0 protocol and the bounds this client puts on what an agent may send.</summary>
/// <remarks>
/// The engine handles JSON as nodes only: the NativeAOT, browser and Android builds cannot serialize by reflection.
/// </remarks>
public static class A2uiProtocol
{
    /// <summary>
    /// The only protocol version accepted. 0.9.x differs on the wire (<c>call</c> and <c>path</c> keys, a theme, checks that
    /// return a bool), so it is refused with a clear error and never reinterpreted.
    /// </summary>
    public const string Version = "1.0";

    /// <summary>The media type of A2UI content (a JSON array of messages, one message, or JSON Lines).</summary>
    public const string MimeType = "application/a2ui+json";

    /// <summary>The id of the v1.0 basic catalog, the only catalog this renderer implements.</summary>
    public const string BasicCatalogId = "https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json";

    /// <summary>The largest A2UI payload accepted in one delivery (all its messages together), in UTF-8 bytes.</summary>
    public const int MaxPayloadBytes = 2 * 1024 * 1024;

    /// <summary>The most messages one delivery may carry.</summary>
    public const int MaxMessages = 1000;

    /// <summary>The most surfaces one owner (a terminal, a chat reply) may hold at once.</summary>
    public const int MaxSurfaces = 16;

    /// <summary>The most component definitions one surface may hold.</summary>
    public const int MaxComponents = 2000;

    /// <summary>The deepest JSON nesting accepted in a message, and the deepest component tree rendered.</summary>
    public const int MaxDepth = 50;

    /// <summary>The most items a template list instantiates; the rest are not shown.</summary>
    public const int MaxTemplateItems = 500;

    /// <summary>The most controls one surface renders, counting template instances.</summary>
    public const int MaxRenderedNodes = 5000;

    /// <summary>The deepest nesting of function calls evaluated in one expression.</summary>
    public const int MaxEvaluationDepth = 32;

    /// <summary>The largest serialized data model a surface may hold, in UTF-8 bytes.</summary>
    public const int MaxDataModelBytes = 2 * 1024 * 1024;

    /// <summary>The longest string a formatted value may grow to.</summary>
    public const int MaxStringLength = 100_000;

    /// <summary>The longest JSON Pointer accepted.</summary>
    public const int MaxPointerLength = 1024;

    /// <summary>Whether a string is a valid catalog identifier (UAX #31: XID_Start or '_' then XID_Continue).</summary>
    /// <remarks>.NET exposes no XID property; the general categories that make up ID_Start and ID_Continue are used instead.</remarks>
    public static bool IsIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256) return false;
        var index = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var start = rune.Value == '_' || category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;
            var next = start || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;
            if (index == 0 ? !start : !next) return false;
            index++;
        }
        return true;
    }

    /// <summary>Whether an object key is a reserved single-@ directive key (a leading '@' that is not doubled).</summary>
    public static bool IsDirectiveKey(string key) => key.Length > 0 && key[0] == '@' && (key.Length == 1 || key[1] != '@');

    /// <summary>How deep a JSON value nests (a scalar is 0).</summary>
    public static int Depth(JsonNode? node, int limit = MaxDepth + 1)
    {
        if (node is null || limit <= 0) return 0;
        var deepest = 0;
        if (node is JsonObject obj) foreach (var (_, child) in obj) deepest = Math.Max(deepest, Depth(child, limit - 1));
        else if (node is JsonArray array) foreach (var child in array) deepest = Math.Max(deepest, Depth(child, limit - 1));
        else return 0;
        return deepest + 1;
    }

    /// <summary>Compact JSON of a value; null for JSON null or absent.</summary>
    public static string Json(JsonNode? node) => node is null ? "null" : node.ToJsonString();

    /// <summary>Parses a payload that is a JSON array of messages, one message object, or JSON Lines, within the delivery bounds.</summary>
    /// <returns>The messages in order, or an error naming why the payload was refused.</returns>
    public static (IReadOnlyList<JsonNode?> Messages, string? Error) ParsePayload(string text)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxPayloadBytes) return ([], $"The A2UI payload is larger than {MaxPayloadBytes / (1024 * 1024)} MB.");
        var options = new JsonDocumentOptions { MaxDepth = MaxDepth + 16, CommentHandling = JsonCommentHandling.Disallow };
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return ([], "The A2UI payload is empty.");
        try
        {
            if (trimmed[0] == '[')
            {
                var array = JsonNode.Parse(trimmed, documentOptions: options) as JsonArray;
                if (array is null) return ([], "The A2UI payload is not a JSON array of messages.");
                if (array.Count > MaxMessages) return ([], $"The A2UI payload has more than {MaxMessages} messages.");
                return ([.. array.Select(item => item?.DeepClone())], null);
            }
            try { return ([JsonNode.Parse(trimmed, documentOptions: options)], null); }
            catch (JsonException) when (trimmed.Contains('\n')) { }
            var lines = new List<JsonNode?>();
            foreach (var line in trimmed.Split('\n'))
            {
                if (line.Trim().Length == 0) continue;
                if (lines.Count >= MaxMessages) return ([], $"The A2UI payload has more than {MaxMessages} messages.");
                lines.Add(JsonNode.Parse(line, documentOptions: options));
            }
            return (lines, null);
        }
        catch (JsonException error) { return ([], "The A2UI payload is not valid JSON: " + error.Message); }
    }
}

/// <summary>An evaluation failure, in the categories the conformance suites name.</summary>
public sealed class A2uiException(string category, string code, string message) : Exception(message)
{
    /// <summary>ExpressionError, CatalogError or ValidationError.</summary>
    public string Category { get; } = category;

    /// <summary>The protocol error code: EXPRESSION_ERROR, EXECUTION_ERROR, INVALID_FUNCTION_CALL, VALIDATION_FAILED and so on.</summary>
    public string Code { get; } = code;

    public static A2uiException Expression(string message) => new("ExpressionError", "EXPRESSION_ERROR", message);
    public static A2uiException Execution(string message) => new("ExpressionError", "EXECUTION_ERROR", message);
    public static A2uiException DataProblem(string message) => new("DataError", "DATA_ERROR", message);
    public static A2uiException Catalog(string message) => new("CatalogError", "EXPRESSION_ERROR", message);
}