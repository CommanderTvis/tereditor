using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>The addresses and texts one terminal's folder carries.</summary>
internal sealed record AntigravitySessionTexts(string McpUrl, string StatusUrl, string PromptUrl, string Instructions)
{
    /// <summary>The user's own <c>title.command</c>, whose output keeps being the window title; null when they have none.</summary>
    public string? OwnTitle { get; init; }
}

/// <summary>
/// The folder of one terminal, in the plugin's own state directory: the only thing tereditor writes for a terminal session. An <c>agy</c> that
/// tereditor starts gets it with <c>--add-dir</c>, which makes it a workspace folder beside the user's, so Antigravity reads its
/// <c>AGENTS.md</c>, <c>.agents/mcp_config.json</c> and <c>.agents/hooks.json</c>; the session settings beside them go in with
/// <c>--settings</c>. Nothing under <c>~/.gemini</c> or in the project is written. All of it was observed with <c>agy</c> 1.6.4.
/// The files hold the terminal's own loopback addresses, so only the user can read them. Antigravity blocks a folder's hooks and servers until the
/// folder is trusted; whether it asks for an added folder was not seen. Tereditor never writes the trust list, and the folder keeps its name for the
/// tab's life so one answer lasts.
/// </summary>
internal static class AntigravitySession
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Folders of closed terminals that a crash left behind go after this time.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromDays(14);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The terminal's folder under <paramref name="root"/>: the same one each time the tab is revived.</summary>
    public static string Folder(string root, TerminalRef terminal) =>
        Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(terminal.WorkspaceId + "\0" + terminal.TabKey)))[..24]);

    /// <summary>Writes the folder's files; each is replaced only when it differs.</summary>
    public static void Write(string folder, AntigravitySessionTexts texts)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        void File(string name, string text) => OwnedFile.Write(Path.Combine(folder, name), text, Private);
        File("AGENTS.md", texts.Instructions);
        // Antigravity expands no variable in a server's url, so the terminal's own address is in the file.
        File(Path.Combine(".agents", "mcp_config.json"), Text(new JsonObject { ["mcpServers"] = new JsonObject { ["tereditor"] = new JsonObject { ["url"] = texts.McpUrl } } }));
        File(Path.Combine(".agents", "hooks.json"), Text(new JsonObject
        {
            ["tereditor"] = new JsonObject
            {
                ["PreInvocation"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = Run(folder, "prompt.sh"), ["timeout"] = 5 })
            }
        }));
        File(AntigravityLaunch.SettingsFile, Text(new JsonObject { ["title"] = new JsonObject { ["type"] = "command", ["command"] = Run(folder, "title.sh") } }));
        File("prompt.sh", PromptScript(texts.PromptUrl));
        File("title.sh", TitleScript(texts.StatusUrl, texts.OwnTitle));
    }

    private static string Text(JsonObject json) => json.ToJsonString(Json) + "\n";

    private static string Quote(string word) => "'" + word.Replace("'", "'\\''") + "'";

    private static string Run(string folder, string script) => "sh " + Quote(Path.Combine(folder, script));

    /// <summary>The hook before each model call: tereditor answers the editor selection for the first call of a prompt, and nothing for the rest.</summary>
    internal static string PromptScript(string url) => $$"""
        # Written by tereditor for one terminal. It adds the editor selection to a prompt while the tab's IDE context switch is on.
        reply=$(curl -fsS -m 3 -H 'content-type: application/json' --data-binary @- {{Quote(url)}} 2>/dev/null)
        [ -n "$reply" ] || reply='{}'
        printf '%s' "$reply"

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The title command, which Antigravity runs with the session's state on every change. It hands the state to tereditor and prints the window
    /// title: the user's own command's, when they have one, else the conversation's.
    /// </summary>
    internal static string TitleScript(string url, string? own) => $$"""
        # Written by tereditor for one terminal. It reports the session's state to tereditor and prints the window title.
        state=$(cat)
        title=$(printf '%s' "$state" | curl -fsS -m 2 -H 'content-type: application/json' --data-binary @- {{Quote(url)}} 2>/dev/null)
        {{(own is { Length: > 0 } ? $"printf '%s' \"$state\" | sh -c {Quote(own)}" : "printf '%s' \"${title:-Antigravity}\"")}}

        """.ReplaceLineEndings("\n");

    /// <summary>The user's own title command in Antigravity's settings, read and never changed; null when there is none or it is off.</summary>
    public static string? OwnTitle(string userHome)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(Path.Combine(userHome, ".gemini", "antigravity-cli", "settings.json"));
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.Object) return null;
            if (title.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False) return null;
            return title.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String && command.GetString() is { Length: > 0 } text ? text : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Deletes a terminal's folder: the terminal closed.</summary>
    public static void Delete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes the folders no open terminal has and nobody wrote for <see cref="Stale"/>.</summary>
    public static void Sweep(string root, IEnumerable<string> open)
    {
        if (!Directory.Exists(root)) return;
        var kept = open.ToHashSet(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(root).Where(folder => !kept.Contains(folder) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > Stale).ToArray())
            Delete(folder);
    }
}