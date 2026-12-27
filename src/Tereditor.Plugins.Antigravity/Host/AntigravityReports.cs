using System.Text.Json;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The state Antigravity gives its title command (docs: CLI, Status line, Available JSON fields; the shape seen with 1.6.4), as a report. The
/// payload also names the signed-in account; nothing but the fields below is read, kept or logged. The state of a real signed-in turn was not
/// seen, so a state tereditor does not know says nothing.
/// </summary>
internal static class AntigravityReports
{
    private static string? Text(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static JsonElement Object(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var value) ? value : default;

    private static long Number(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    private static string? Line(string? text)
    {
        if (text is null) return null;
        var line = string.Join(' ', new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length == 0 ? null : line.Length > 120 ? line[..120] : line;
    }

    /// <summary>
    /// The report in <paramref name="body"/> after <paramref name="previous"/>, or null for something that is not a state. A turn that ended reads
    /// Done until the next one starts, so the tab can say that the agent finished; a session that never worked is Idle.
    /// </summary>
    public static AntigravityReport? Read(ReadOnlyMemory<byte> body, TerminalRef terminal, AntigravityReport? previous)
    {
        JsonElement fields;
        try { fields = JsonElement.Parse(body.Span); }
        catch (JsonException) { return null; }
        if (Text(fields, "agent_state") is not { } state) return null;
        var pending = Object(fields, "tool_confirmation_pending").ValueKind == JsonValueKind.True;
        var activity = pending ? AntigravityActivity.Blocked : state switch
        {
            "working" or "thinking" or "tool_use" => AntigravityActivity.Running,
            "idle" => previous?.Activity is AntigravityActivity.Running or AntigravityActivity.Blocked or AntigravityActivity.Done ? AntigravityActivity.Done : AntigravityActivity.Idle,
            "error" => AntigravityActivity.Failed,
            _ => AntigravityActivity.Unknown
        };
        var id = Text(fields, "conversation_id");
        var model = Object(fields, "model");
        var usage = Object(Object(fields, "context_window"), "current_usage");
        var tokens = new AntigravityTokens(Number(usage, "input_tokens"), Number(usage, "output_tokens"), Number(usage, "cache_read_input_tokens"), Number(usage, "cache_creation_input_tokens"));
        return new(terminal.WorkspaceId, terminal.TabKey, activity)
        {
            ConversationId = AntigravityLaunch.IsConversationId(id) ? id : null,
            Title = Line(Text(fields, "conversation_title")),
            Model = Line(Text(model, "display_name") ?? Text(model, "id")),
            Effort = Line(Text(model, "effort")),
            Cwd = Text(fields, "cwd"),
            Tokens = tokens is { Input: 0, Output: 0, CacheRead: 0, CacheWrite: 0 } ? null : tokens
        };
    }
}