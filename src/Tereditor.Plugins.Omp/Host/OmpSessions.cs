using System.Text;
using System.Text.Json;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// The sessions omp saved for a workspace folder, for the launcher's "Resume a session…" list. omp keeps them in two kinds of place: its own store
/// (<c>agent/sessions/&lt;one folder per project&gt;</c>, for the default profile and for tereditor's profile) and the per-launch folders tereditor
/// gives its own starts (<see cref="OmpLaunch.SessionsVariable"/>). Folder names are not decoded: each file's first line is the session header, whose
/// <c>cwd</c> says which folder it belongs to, so the list does not depend on how omp encodes the name. Nothing is written.
/// </summary>
internal static class OmpSessions
{
    /// <summary>The most sessions one list returns.</summary>
    public const int Limit = 50;

    /// <summary>The stores to read, for a home directory and the per-launch folder.</summary>
    public static IReadOnlyList<string> Roots(string home, string launchRoot) =>
    [
        Path.Combine(OmpContext.UserDirectory(home, false), "sessions"),
        Path.Combine(OmpContext.UserDirectory(home, true), "sessions"),
        launchRoot
    ];

    public static ChatSessionList List(string cwd, IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var directories = roots.SelectMany(root => AgentSessionScan.WithChildren(root, cancellationToken)).ToArray();
        var found = new List<ChatSessionInfo>();
        // Newest files first, so the scan limit drops the oldest ones of a very large store.
        foreach (var file in AgentSessionScan.Newest(directories, AgentSessionScan.ScanLimit, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Read(file.FullName, cwd, cancellationToken) is not { } title) continue;
            found.Add(new ChatSessionInfo(file.FullName, title, file.LastWriteTimeUtc.ToString("o")));
            if (found.Count == Limit) break;
        }
        return new(found);
    }

    /// <summary>The session's title when its header names this folder and the session is one a terminal lists; null otherwise.</summary>
    private static string? Read(string path, string cwd, CancellationToken cancellationToken)
    {
        string? title = null;
        var first = true;
        try
        {
            foreach (var line in AgentSessionScan.Lines(path, AgentSessionScan.TitleLines, cancellationToken))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (first)
                {
                    first = false;
                    // A session another client started (header origin) is listed by that client only, as omp's own picker does.
                    if (Str(root, "type") != "session" || !SameFolder(Str(root, "cwd"), cwd) || Str(root, "origin").Length > 0) return null;
                    if (Clean(Str(root, "title")) is { Length: > 0 } named) return named;
                    continue;
                }
                if (Str(root, "type") != "message" || !root.TryGetProperty("message", out var message) || Str(message, "role") != "user") continue;
                if (Clean(UserText(message)) is { Length: > 0 } text) { title = text.Length > 80 ? text[..80] : text; break; }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return first ? null : title ?? Path.GetFileNameWithoutExtension(path); }
        return first ? null : title ?? Path.GetFileNameWithoutExtension(path);
    }

    private static bool SameFolder(string recorded, string cwd) =>
        recorded.Length > 0 && string.Equals(Normalize(recorded), Normalize(cwd), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

    private static string Clean(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string UserText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";
        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
            if (Str(part, "type") == "text") text.Append(Str(part, "text"));
        return text.ToString();
    }
}