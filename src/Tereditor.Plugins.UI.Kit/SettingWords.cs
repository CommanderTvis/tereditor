using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// Plain words for configuration keys and values, for panes that show settings to people rather than JSON: a key segment
/// becomes a sentence-case title, a closed-set value a word, a value plain text with no quotes or brackets. Display only:
/// edits, copies and searches keep the exact key and value.
/// </summary>
public static partial class SettingWords
{
    // Words that keep their own spelling inside a title.
    private static readonly Dictionary<string, string> Proper = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mcp"] = "MCP",
        ["mcps"] = "MCPs",
        ["ai"] = "AI",
        ["mcpjson"] = ".mcp.json",
        ["url"] = "URL",
        ["urls"] = "URLs",
        ["ide"] = "IDE",
        ["api"] = "API",
        ["aws"] = "AWS",
        ["pr"] = "PR",
        ["id"] = "ID",
        ["ids"] = "IDs",
        ["tui"] = "TUI",
        ["http"] = "HTTP",
        ["https"] = "HTTPS",
        ["json"] = "JSON",
        ["tls"] = "TLS",
        ["ssh"] = "SSH",
        ["oauth"] = "OAuth",
        ["cli"] = "CLI",
        ["ui"] = "UI",
        ["os"] = "OS",
        ["git"] = "Git",
        ["github"] = "GitHub",
        ["gitignore"] = ".gitignore",
        ["iterm2"] = "iTerm2",
        ["otel"] = "OpenTelemetry",
        ["lsp"] = "LSP",
        ["sdk"] = "SDK",
        ["gpt"] = "GPT",
        ["claude"] = "Claude",
        ["codex"] = "Codex",
        ["anthropic"] = "Anthropic",
        ["bedrock"] = "Bedrock",
        ["vertex"] = "Vertex",
        ["chrome"] = "Chrome",
        ["vim"] = "Vim",
        ["md"] = "MD",
        ["sigv4"] = "SigV4",
        ["xpc"] = "XPC",
        ["wsl"] = "WSL",
        ["wsl2"] = "WSL2",
        ["macos"] = "macOS",
        ["jetbrains"] = "JetBrains",
        ["vscode"] = "VS Code",
        ["socks"] = "SOCKS",
        ["unix"] = "Unix",
        ["kitty"] = "kitty"
    };

    // Values whose plain spelling the generic split cannot find.
    private static readonly Dictionary<string, string> Spelled = new(StringComparer.Ordinal)
    {
        ["xhigh"] = "Extra high",
        ["dontAsk"] = "Don't ask",
        ["claudeai"] = "Claude.ai",
        ["60s"] = "60 seconds",
        ["5m"] = "5 minutes",
        ["10m"] = "10 minutes",
        ["opusplan"] = "Opus plan mode",
        ["iterm2_with_bell"] = "iTerm2 with bell",
        ["on"] = "On",
        ["off"] = "Off"
    };

    [GeneratedRegex(@"[A-Z]+(?![a-z])\d*|[A-Z]?[a-z]+\d*|\d+[a-z]*")]
    private static partial Regex Word();

    /// <summary>The words of an identifier written in camelCase, PascalCase, snake_case or kebab-case, in their source case.</summary>
    public static IReadOnlyList<string> Words(string identifier) => [.. Word().Matches(identifier).Select(match => match.Value)];

    /// <summary>
    /// A key segment as a sentence-case title: <c>alwaysThinkingEnabled</c> reads "Always thinking enabled",
    /// <c>model_reasoning_effort</c> "Model reasoning effort", <c>allowedMcpServers</c> "Allowed MCP servers". Text with no
    /// letters, or one that is not an identifier (a path, a file name, a name with spaces or an <c>@</c>), is returned as it is.
    /// </summary>
    public static string Title(string identifier)
    {
        if (identifier.Length == 0 || identifier.Any(char.IsWhiteSpace) || identifier.Contains('/') || identifier.Contains('@') || identifier.Contains('.')) return identifier;
        var words = Words(identifier);
        if (words.Count == 0) return identifier;
        var parts = new List<string>(words.Count);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (Proper.TryGetValue(word, out var proper)) parts.Add(proper);
            else if (word.Length > 1 && word.All(c => char.IsUpper(c) || char.IsDigit(c))) parts.Add(word);
            else parts.Add(i == 0 ? char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant() : word.ToLowerInvariant());
        }
        return string.Join(' ', parts);
    }

    /// <summary>
    /// One value of a closed set as a word: <c>acceptEdits</c> reads "Accept edits", <c>xhigh</c> "Extra high",
    /// <c>workspace-write</c> "Workspace write". Use it only for values of a documented closed set; free text (a command, a
    /// path, a model id, a name) keeps its exact spelling.
    /// </summary>
    public static string Choice(string value) => Spelled.TryGetValue(value, out var spelled) ? spelled : Title(value);

    /// <summary>A number with thousands separators, as people write it: 400000 reads "400,000"; a fraction keeps its digits.</summary>
    public static string Number(JsonElement value) =>
        value.TryGetInt64(out var whole) ? whole.ToString("N0", CultureInfo.InvariantCulture)
        : value.TryGetDouble(out var real) ? real.ToString("#,0.###############", CultureInfo.InvariantCulture) : value.GetRawText();

    /// <summary>
    /// A value as one line of plain text with no JSON punctuation: text as written (through <paramref name="words"/> when
    /// given), true and false as On and Off, numbers with separators, a list as its items joined by commas, a map as
    /// <c>name: value</c> pairs, nothing as "None" and an empty text as "Empty".
    /// </summary>
    public static string Plain(JsonElement value, Func<string, string>? words = null) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() is { Length: > 0 } text ? words?.Invoke(text) ?? text : "Empty",
        JsonValueKind.True => "On",
        JsonValueKind.False => "Off",
        JsonValueKind.Number => Number(value),
        JsonValueKind.Array => value.GetArrayLength() == 0 ? "None" : string.Join(", ", value.EnumerateArray().Select(item => Plain(item, words))),
        JsonValueKind.Object => !value.EnumerateObject().Any() ? "None"
            : string.Join(", ", value.EnumerateObject().Select(member => $"{member.Name}: {Plain(member.Value, words)}")),
        _ => "None"
    };

    /// <summary>
    /// Whether a settings filter <paramref name="query"/> finds any of <paramref name="texts"/>: case-insensitive, an empty
    /// query finds everything. Pass the exact key along with the words shown, so a raw key still finds its row.
    /// </summary>
    public static bool Matches(string query, params IEnumerable<string?> texts) =>
        query.Trim().Length == 0 || texts.Any(text => text?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true);
}