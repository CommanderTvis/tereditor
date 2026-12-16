using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.ClaudeCode.Host.Chat;

/// <summary>
/// Reads the results of Claude Code's code mode tools (<c>CLAUDE_CODE_EXPERIMENTAL_CODE_MODE</c>) into the chat's script parts. The
/// <c>REPL</c> tool returns <c>&lt;repl-output eval="N"&gt;</c> holding <c>&lt;log&gt;</c> lines and a <c>&lt;result&gt;</c> or
/// <c>&lt;error&gt;</c>, or the receipt <c>(dispatched #N)</c> when the script runs on. <c>Poll</c> returns
/// <c>&lt;event nonce="…" kind="…"&gt;</c> elements: <c>repl-eval</c> (a dispatched script's output, with the same children),
/// <c>repl-status</c>, <c>task-notification</c> and the kinds a host declares (one JSON object, closed by <c>&lt;/event nonce="…"&gt;</c>).
/// Shapes are taken from the Claude Code 2.1.348 bundle's own strings, since code mode does not start in a cloud session; the reader is
/// lenient: attributes in any order, with or without a nonce, escaped or not, and any text it does not know is kept as plain notes.
/// </summary>
internal static partial class CodeModeOutput
{
    /// <summary>How a call of a code mode tool is drawn; every other tool keeps its card.</summary>
    internal static ChatToolDisplay DisplayOf(string name) => name switch { "REPL" => ChatToolDisplay.Script, "Poll" => ChatToolDisplay.Wait, _ => ChatToolDisplay.Card };

    [GeneratedRegex(@"^\s*\(dispatched #(?<n>\d+)\)")]
    private static partial Regex Receipt();

    [GeneratedRegex(@"<repl-output(?<a>(?:\s[^>]*)?)>")]
    private static partial Regex OutputOpen();

    [GeneratedRegex(@"<event\b(?<a>[^>]*)>")]
    private static partial Regex EventOpen();

    [GeneratedRegex(@"(?<k>[A-Za-z_][\w:-]*)=""(?<v>[^""]*)""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"<(?<t>[a-z][a-z0-9-]*)(?<a>(?:\s[^>]*?)?)(?<self>/)?>")]
    private static partial Regex ChildOpen();

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,256}(?:, [A-Za-z0-9_.:-]{1,256})*$")]
    private static partial Regex ToolList();

    [GeneratedRegex(@"^\s*<event\b[^>]*\bkind=""(?:repl-eval|repl-status|task-notification)""")]
    private static partial Regex EventStart();

    [GeneratedRegex(@"</?system>")]
    private static partial Regex SystemTag();

    /// <summary>Whether a text the CLI delivered as a message is one or more of its script events (a result that landed between turns).</summary>
    internal static bool IsEventText(string text) => EventStart().IsMatch(text);

    /// <summary>The escapes Claude Code may write into a script's output, undone for reading: <c>&amp;amp;</c> last, so an escaped escape stays one.</summary>
    internal static string Decode(string text) => text.Contains('&')
        ? text.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal).Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&#39;", "'", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal)
        : text;

    /// <summary>A REPL call's result read into parts. Text with none of the known shapes is the value, or the error of a failed call.</summary>
    internal static ChatScriptOutput Script(string text, bool failed)
    {
        if (Receipt().Match(text) is { Success: true } receipt)
        {
            var rest = text[receipt.Length..].Trim();
            return new ChatScriptOutput { Eval = Number(receipt.Groups["n"].Value), Dispatched = true, Notes = rest.Length > 0 ? Decode(rest) : null };
        }
        if (OutputOpen().Match(text) is { Success: true } open)
        {
            var bodyStart = open.Index + open.Length;
            var close = text.IndexOf("</repl-output>", bodyStart, StringComparison.Ordinal);
            var body = close < 0 ? text[bodyStart..] : text[bodyStart..close];
            var outside = (text[..open.Index] + (close < 0 ? "" : "\n" + text[(close + "</repl-output>".Length)..])).Trim();
            var output = Parts(body, Attributes(open.Groups["a"].Value));
            return outside.Length > 0 ? output with { Notes = Join(output.Notes, Decode(outside)) } : output;
        }
        var plain = text.Trim();
        if (plain.Length == 0) return new ChatScriptOutput();
        if (failed) return Failure(Decode(plain), null, new ChatScriptOutput());
        return WithValue(new ChatScriptOutput(), Decode(plain));
    }

    /// <summary>A Poll's (or a between-turns delivery's) events in order; text between them is a note.</summary>
    internal static IReadOnlyList<ChatScriptEvent> Events(string text)
    {
        var events = new List<ChatScriptEvent>();
        var at = 0;
        while (at < text.Length)
        {
            var open = EventOpen().Match(text, at);
            if (!open.Success) { Note(events, text[at..]); break; }
            Note(events, text[at..open.Index]);
            var attributes = Attributes(open.Groups["a"].Value);
            var bodyStart = open.Index + open.Length;
            var (bodyEnd, next) = Close(text, bodyStart, attributes.GetValueOrDefault("nonce"));
            events.Add(Event(attributes, text[bodyStart..bodyEnd]));
            at = next;
        }
        return events;
    }

    // The end of an event's body and where the text after it starts: its own nonce's closing tag, else the next plain one, else the next event.
    private static (int End, int Next) Close(string text, int from, string? nonce)
    {
        if (nonce is { Length: > 0 })
        {
            var tag = $"</event nonce=\"{nonce}\">";
            var own = text.IndexOf(tag, from, StringComparison.Ordinal);
            if (own >= 0) return (own, own + tag.Length);
        }
        var plain = text.IndexOf("</event", from, StringComparison.Ordinal);
        if (plain >= 0)
        {
            var end = text.IndexOf('>', plain);
            return (plain, end < 0 ? text.Length : end + 1);
        }
        var following = EventOpen().Match(text, from);
        return following.Success ? (following.Index, following.Index) : (text.Length, text.Length);
    }

    private static ChatScriptEvent Event(Dictionary<string, string> attributes, string body)
    {
        var kind = attributes.GetValueOrDefault("kind") ?? "event";
        switch (kind)
        {
            case "repl-eval":
                {
                    var output = Parts(body, attributes);
                    var label = $"script{(output.Eval is { } n ? " #" + n : "")} {(output.Error is not null ? "failed" : "finished")}";
                    return new ChatScriptEvent(kind, label) { Eval = output.Eval, Output = output };
                }
            case "repl-status":
                {
                    var status = Decode(body).Trim();
                    return new ChatScriptEvent(kind, "status") { Text = status.Length > 0 ? status : null };
                }
            case "task-notification":
                {
                    var state = Tag(body, "status");
                    var summary = Tag(body, "summary");
                    var label = state switch { "completed" => "task finished", "failed" => "task failed", "killed" or "stopped" => "task stopped", _ => "task update" };
                    var shown = Decode(summary.Length > 0 ? summary : body).Trim();
                    return new ChatScriptEvent(kind, label) { Text = shown.Length > 0 ? shown : null };
                }
        }
        var text = Decode(JsonText(body) ?? body).Trim();
        var fromUser = kind.Contains("user", StringComparison.Ordinal);
        var name = kind.Replace('-', ' ').Replace('_', ' ');
        var message = kind.Contains("message", StringComparison.Ordinal);
        return new ChatScriptEvent(kind, fromUser && message ? "user message" : name) { Text = text.Length > 0 ? text : null, FromUser = fromUser };
    }

    // A host-declared event's body is one JSON object: its text fields read in order, the rest left out.
    private static string? JsonText(string body)
    {
        var trimmed = body.Trim();
        if (!trimmed.StartsWith('{')) return null;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var lines = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value)
                    lines.Add(property.Name is "text" or "message" or "content" or "body" ? value : property.Name + ": " + value);
            return string.Join("\n", lines);
        }
        catch (JsonException) { return null; }
    }

    private static void Note(List<ChatScriptEvent> events, string text)
    {
        var plain = Decode(SystemTag().Replace(text, "")).Trim();
        if (plain.Length > 0) events.Add(new ChatScriptEvent("note", "") { Text = plain });
    }

    // The children of a repl-output or repl-eval element: <log> lines, a <result> or <error>, a first child naming the tools used, and anything else as notes.
    private static ChatScriptOutput Parts(string body, Dictionary<string, string> attributes)
    {
        var logs = new List<string>();
        var notes = new StringBuilder();
        string? result = null, error = null;
        IReadOnlyList<string>? tools = null;
        var at = 0;
        while (at < body.Length)
        {
            var open = ChildOpen().Match(body, at);
            if (!open.Success) { notes.Append(body[at..]); break; }
            notes.Append(body[at..open.Index]);
            var tag = open.Groups["t"].Value;
            string content;
            if (open.Groups["self"].Success) { content = ""; at = open.Index + open.Length; }
            else
            {
                var start = open.Index + open.Length;
                var close = body.IndexOf($"</{tag}>", start, StringComparison.Ordinal);
                content = close < 0 ? body[start..] : body[start..close];
                at = close < 0 ? body.Length : close + tag.Length + 3;
            }
            switch (tag)
            {
                case "log": logs.Add(Decode(content.Trim('\n'))); break;
                case "result": result = Decode(content.Trim('\n')); break;
                case "error": error = Decode(content.Trim('\n')); break;
                case var named when named.StartsWith("tools", StringComparison.Ordinal) && ToolList().IsMatch(content.Trim()):
                    tools = content.Trim().Split(", "); break;
                default: notes.Append(body[open.Index..at]); break;
            }
        }
        var output = new ChatScriptOutput
        {
            Eval = attributes.TryGetValue("eval", out var eval) ? Number(eval) : null,
            Logs = logs.Count > 0 ? string.Join("\n", logs) : null,
            Tools = tools,
            Notes = Decode(notes.ToString()).Trim() is { Length: > 0 } note ? note : null
        };
        if (error is not null) output = Failure(error, null, output);
        if (result is not null) output = WithValue(output, result);
        return output;
    }

    private static ChatScriptOutput Failure(string error, string? stack, ChatScriptOutput output)
    {
        const string marker = "REPL error stack trace:";
        var text = error.Trim('\n');
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0) { stack = text[(at + marker.Length)..].Trim('\n'); text = text[..at].TrimEnd(); }
        else
        {
            var lines = text.Split('\n');
            var first = Array.FindIndex(lines, 1, line => line.TrimStart().StartsWith("at ", StringComparison.Ordinal));
            if (lines.Length > 1 && first > 0) { stack = string.Join("\n", lines[first..]); text = string.Join("\n", lines[..first]).TrimEnd(); }
        }
        return output with { Error = text, Stack = stack is { Length: > 0 } ? stack : null };
    }

    private static ChatScriptOutput WithValue(ChatScriptOutput output, string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length is > 1 and < 200_000 && trimmed[0] is '{' or '[' && Indented(trimmed) is { } json) return output with { Value = json, ValueIsJson = true };
        return output with { Value = value };
    }

    // JSON indented as the chat shows it, characters kept as written (no \u escapes of quotes, angle brackets or non-ASCII).
    private static string? Indented(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                document.WriteTo(writer);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, string> Attributes(string text) =>
        Attribute().Matches(text).GroupBy(match => match.Groups["k"].Value).ToDictionary(group => group.Key, group => group.First().Groups["v"].Value);

    private static int? Number(string text) => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string Tag(string text, string tag)
    {
        var open = text.IndexOf($"<{tag}>", StringComparison.Ordinal);
        if (open < 0) return "";
        var start = open + tag.Length + 2;
        var close = text.IndexOf($"</{tag}>", start, StringComparison.Ordinal);
        return close < 0 ? "" : text[start..close].Trim();
    }

    private static string? Join(string? first, string second) => first is { Length: > 0 } ? first + "\n" + second : second;
}