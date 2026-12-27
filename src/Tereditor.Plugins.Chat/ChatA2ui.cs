using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.Plugins.Chat;

/// <summary>
/// Finds A2UI 1.0 payloads (<c>application/a2ui+json</c>) in what agents send: an ACP or MCP <c>resource</c> content block
/// with that MIME type (its <c>text</c>, or a base64 <c>blob</c>), or a tool's text output that is nothing but A2UI
/// messages. A payload is kept as JSON Lines, one message object per line, so a streamed reply appends to it. The chat
/// view draws it inline; the renderer validates it, so this only recognizes and bounds it. Whether Claude Code's stream-json and Pi's RPC pass an
/// MCP <c>resource</c> block through as one was not checked; flattened to text, it is still found when the text is only A2UI messages.
/// </summary>
public static class ChatA2ui
{
    public const string MimeType = "application/a2ui+json";

    /// <summary>The most a chat item carries; a longer payload is dropped, not cut, so no half message reaches the view.</summary>
    public const int MaxChars = 512 * 1024;

    private static readonly string[] Kinds = ["createSurface", "updateComponents", "updateDataModel", "deleteSurface", "callRendererFunction", "agentFunctionResponse"];

    /// <summary>The payload of a content block (a <c>resource</c> block, or the resource itself), or null.</summary>
    public static string? FromBlock(JsonNode? block)
    {
        if (block is not JsonObject value) return null;
        var resource = value["resource"] as JsonObject ?? value;
        if ((Text(resource, "mimeType") ?? Text(resource, "mime_type")) is not { } mime || !mime.Equals(MimeType, StringComparison.OrdinalIgnoreCase)) return null;
        if (Text(resource, "text") is { } text) return Lines(text, strict: false);
        if (Text(resource, "blob") is { Length: <= MaxChars * 2 } blob)
        {
            try { return Lines(Encoding.UTF8.GetString(Convert.FromBase64String(blob)), strict: false); }
            catch (FormatException) { return null; }
        }
        return null;
    }

    public static string? FromBlock(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        try { return FromBlock(JsonNode.Parse(block.GetRawText())); }
        catch (JsonException) { return null; }
    }

    /// <summary>A tool's text output that holds only A2UI 1.0 messages (each with <c>"version": "1.0"</c> and one known kind), or null.</summary>
    public static string? FromText(string? text) =>
        text is { Length: > 0 and <= MaxChars } && text.AsSpan().TrimStart() is ['[' or '{', ..] && text.Contains("\"version\"", StringComparison.Ordinal)
        && Kinds.Any(kind => text.Contains("\"" + kind + "\"", StringComparison.Ordinal)) ? Lines(text, strict: true) : null;

    /// <summary>Two payloads as one; the first alone when the result would be too large.</summary>
    public static string? Append(string? existing, string? more)
    {
        if (more is null) return existing;
        if (existing is null) return more;
        return existing.Length + 1 + more.Length > MaxChars ? existing : existing + "\n" + more;
    }

    private static string? Text(JsonObject node, string name) => node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The messages as JSON Lines; null when the text is not JSON messages or is too large.</summary>
    private static string? Lines(string text, bool strict)
    {
        if (text.Length > MaxChars) return null;
        var messages = new List<JsonNode>();
        try
        {
            var trimmed = text.Trim();
            if (trimmed.StartsWith('['))
            {
                if (JsonNode.Parse(trimmed, documentOptions: Options) is not JsonArray array) return null;
                messages.AddRange(array.OfType<JsonNode>());
            }
            else
                foreach (var line in trimmed.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0))
                    messages.Add(JsonNode.Parse(line, documentOptions: Options) ?? throw new JsonException("null message"));
        }
        catch (JsonException) { return null; }
        if (messages.Count == 0) return null;
        if (strict && !messages.All(Looks)) return null;
        return string.Join("\n", messages.Select(message => message.ToJsonString()));
    }

    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 128 };

    private static bool Looks(JsonNode message) => message is JsonObject value && Text(value, "version") == "1.0"
        && value.Count(pair => pair.Key != "version") == 1 && Kinds.Any(value.ContainsKey);
}