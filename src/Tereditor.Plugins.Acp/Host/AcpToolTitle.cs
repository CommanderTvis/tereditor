using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// An agent's tool title as a person reads it. Some agents (Antigravity's web search) put an argument into the title as a JSON
/// string literal: <c>"\"a b\" OR c" on Web</c>. ACP says nothing about how a title is written, and a title is often a command or
/// holds a path or a pattern, whose quotes and backslashes are its own, so only a part that shows it is JSON is decoded.
/// </summary>
internal static partial class AcpToolTitle
{
    [GeneratedRegex("""
        "(?:[^"\\\r\n]|\\.)*"
        """)]
    private static partial Regex Literal();

    // What an encoder writes for a text with quotes. Anything else (\t, \n, \b) is more likely a path or a pattern nobody encoded.
    [GeneratedRegex("""
        \A"(?:[^"\\\r\n]|\\["\\]|\\u[0-9a-fA-F]{4})*"(?= |\z)
        """)]
    private static partial Regex Leading();

    /// <summary>
    /// <paramref name="title"/> with each JSON literal that holds escapes and decodes to a text of <paramref name="rawInput"/> shown
    /// as that text. With no such proof, only a literal that starts the title and has escaped quotes is decoded. A command
    /// (<paramref name="kind"/> execute) is shell text: it changes only when the whole title is its own input, encoded.
    /// </summary>
    internal static string Plain(string title, string kind, JsonNode? rawInput)
    {
        if (!title.Contains('\\')) return title;
        var command = kind == "execute";
        var values = new HashSet<string>(StringComparer.Ordinal);
        Collect(rawInput, values);
        var proven = false;
        var plain = Literal().Replace(title, match =>
        {
            if (command && match.Length != title.Length || !match.Value.Contains('\\') || Decode(match.Value) is not { } text || !values.Contains(text)) return match.Value;
            proven = true;
            return text;
        });
        if (proven || command) return plain;
        var leading = Leading().Match(title);
        return leading.Success && Decode(leading.Value) is { } decoded && decoded.Contains('"') && !decoded.Any(char.IsControl)
            ? decoded + title[leading.Length..]
            : title;
    }

    private static void Collect(JsonNode? node, HashSet<string> values)
    {
        switch (node)
        {
            case JsonObject members: foreach (var member in members) Collect(member.Value, values); break;
            case JsonArray items: foreach (var item in items) Collect(item, values); break;
            case JsonValue value when value.TryGetValue<string>(out var text): values.Add(text); break;
        }
    }

    private static string? Decode(string literal)
    {
        try { return JsonElement.Parse(literal).GetString(); }
        // Not JSON after all (C:\Users), or an escape that is half a character.
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }
}