using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Chat;

/// <summary>
/// Hides credentials in text a chat host shows or logs: debug-log lines and agent failure details. Values of credential keys go,
/// as do bearer and basic headers, <c>NAME_TOKEN=value</c> assignments and well-known key shapes.
/// </summary>
internal static class ChatSecrets
{
    public const string Hidden = "[hidden]";

    private static readonly Regex Bearer = new(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{6,}", RegexOptions.Compiled);
    private static readonly Regex Known = new(@"\b(?:sk-ant-[A-Za-z0-9_-]{8,}|sk-[A-Za-z0-9]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,})", RegexOptions.Compiled);
    private static readonly Regex Assignment = new(@"(?i)\b([A-Z0-9_]*(?:TOKEN|SECRET|PASSWORD|PASSWD|API_?KEY|AUTHORIZATION)[A-Z0-9_]*)=\S+", RegexOptions.Compiled);
    private static readonly Regex Query = new(@"(https?://[^\s""'?#]+)\?[^\s""']+", RegexOptions.Compiled);

    /// <summary>A key whose value is a credential: token, API key, authorization, password, secret. Counts such as <c>max_tokens</c> are not.</summary>
    public static bool Sensitive(string key)
    {
        var name = key.Replace("_", "").Replace("-", "").ToLowerInvariant();
        return name.EndsWith("token", StringComparison.Ordinal) || name.EndsWith("apikey", StringComparison.Ordinal) || name.EndsWith("authorization", StringComparison.Ordinal)
            || name.EndsWith("password", StringComparison.Ordinal) || name.EndsWith("passwd", StringComparison.Ordinal) || name.EndsWith("secret", StringComparison.Ordinal)
            || name is "credentials" or "credential" or "cookie" or "setcookie";
    }

    /// <summary>Masks credential-looking text.</summary>
    public static string Mask(string text)
    {
        if (text.Length == 0) return text;
        text = Bearer.Replace(text, match => match.Groups[1].Value + " " + Hidden);
        text = Assignment.Replace(text, match => match.Groups[1].Value + "=" + Hidden);
        return Known.Replace(text, Hidden);
    }

    /// <summary>
    /// <see cref="Mask"/>, and also every exact value in <paramref name="known"/> (the secrets the caller handed the agent: its environment values,
    /// the token in tereditor's MCP address) and the query of every web address, where sign-in codes travel.
    /// </summary>
    public static string Mask(string text, IEnumerable<string> known)
    {
        foreach (var value in known.Where(value => value.Length >= 6).Distinct().OrderByDescending(value => value.Length))
            text = text.Replace(value, Hidden, StringComparison.Ordinal);
        return Mask(Query.Replace(text, match => match.Groups[1].Value + "?" + Hidden));
    }

    /// <summary>Hides credential keys' values and masks credential-looking text in every string, in place.</summary>
    public static void Redact(JsonNode? node, Func<string, string>? mask = null)
    {
        mask ??= Mask;
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToArray())
                {
                    if (value is null) continue;
                    if (Sensitive(key) && !(value is JsonValue flag && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False)) obj[key] = Hidden;
                    else if (Text(value) is { } text) obj[key] = mask(text);
                    else Redact(value, mask);
                }
                break;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                    if (Text(array[index]) is { } text) array[index] = mask(text);
                    else Redact(array[index], mask);
                break;
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}