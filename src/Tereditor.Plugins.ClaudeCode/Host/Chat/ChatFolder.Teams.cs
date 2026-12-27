using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.ClaudeCode.Host.Chat;

// Agent-team mail as a team lead receives it. A chat never leads a team, but it can show a terminal lead's session. Claude Code
// delivers a teammate's message as a user frame: the peer lead-in, one <teammate-message teammate_id="…" color="…" [summary="…"] [verified="false"]> block
// and the peer trailer. The body is the teammate's text, or a JSON protocol message such as an idle notification. Recorded from
// Claude Code 2.1.348 (an in-process teammate's idle notification); a frame holding several blocks is accepted but was not seen.
internal sealed partial class ChatFolder
{
    [GeneratedRegex(@"<teammate-message(?<attrs>(?:\s+[\w-]+=""[^""]*"")*)\s*>\n?(?<body>.*?)\n?</teammate-message>", RegexOptions.Singleline)]
    private static partial Regex TeammateBlock();

    internal sealed record TeammateMessage(string From, string? Color, string? Summary, bool Verified, string Body);

    /// <summary>
    /// The teammate messages a user text holds, or null when it is not agent-team mail: optionally the peer lead-in, one or
    /// more blocks with nothing but whitespace between them, then a trailer that is the peer trailer when the lead-in was there.
    /// </summary>
    internal static IReadOnlyList<TeammateMessage>? ParseTeammates(string text)
    {
        var rest = text.TrimStart();
        var lead = PeerLeads.FirstOrDefault(candidate => rest.StartsWith(candidate, StringComparison.Ordinal));
        if (lead is not null) rest = rest[lead.Length..];
        if (!rest.StartsWith("<teammate-message", StringComparison.Ordinal)) return null;
        var found = new List<TeammateMessage>();
        var at = 0;
        foreach (Match match in TeammateBlock().Matches(rest))
        {
            if (rest[at..match.Index].Trim().Length > 0) break;
            var attrs = Attribute().Matches(match.Groups["attrs"].Value).ToDictionary(pair => pair.Groups["k"].Value, pair => pair.Groups["v"].Value);
            if (!attrs.TryGetValue("teammate_id", out var from) || SanitiseName(from) is not { Length: > 0 } name) return null;
            found.Add(new TeammateMessage(name, attrs.GetValueOrDefault("color"), attrs.GetValueOrDefault("summary") is { Length: > 0 } summary ? summary : null,
                attrs.GetValueOrDefault("verified") != "false", match.Groups["body"].Value.Trim()));
            at = match.Index + match.Length;
        }
        if (found.Count == 0) return null;
        var trailer = rest[at..].Trim();
        if (lead is not null ? !PeerTrailers.Any(marker => trailer.Contains(marker, StringComparison.Ordinal)) : trailer.Length > 0) return null;
        return found;
    }

    private void PutTeammates(string id, IReadOnlyList<TeammateMessage> messages)
    {
        for (var index = 0; index < messages.Count; index++)
        {
            var (label, text, detail) = DescribeTeammate(messages[index]);
            var sections = new List<ChatSection> { new("From", messages[index].From) };
            if (messages[index].Color is { Length: > 0 } color) sections.Add(new("Color", color));
            if (!messages[index].Verified) sections.Add(new("Verified", "No. Claude Code could not confirm who sent it."));
            sections.Add(new("Message", messages[index].Body));
            PutNotice(index == 0 ? id : $"{id}:t{index}", ChatNoticeLevel.Info, text, ChatNoticeKinds.Peer, label, detail, sections);
        }
    }

    /// <summary>
    /// The row's label, one-line text and detail for a teammate message. A JSON protocol message is worded by its type; only the
    /// idle notification's fields (from, idleReason, result; failureReason) were seen, so other types show their type and the raw JSON.
    /// </summary>
    internal static (string Label, string Text, string Detail) DescribeTeammate(TeammateMessage message)
    {
        var who = "@" + message.From;
        var unverified = message.Verified ? "" : " (unverified)";
        if (message.Body.StartsWith('{') && TryJson(message.Body) is { } json && Str(json, "type") is { Length: > 0 } type)
        {
            var result = Str(json, "result");
            var failure = Str(json, "failureReason");
            return type switch
            {
                "idle_notification" when failure is { Length: > 0 } => ($"{who} stopped after an error{unverified}", Preview(failure), failure),
                "idle_notification" => ($"{who} is idle{unverified}", result is { Length: > 0 } ? Preview(result) : "Waiting for work", result ?? message.Body),
                "shutdown_request" => ($"Shutdown request from {who}{unverified}", "Asked to shut down", message.Body),
                "shutdown_approved" => ($"{who} shut down{unverified}", "Agreed to shut down", message.Body),
                "shutdown_rejected" => ($"{who} declined to shut down{unverified}", "Keeps working", message.Body),
                "plan_approval_request" => ($"{who} asks to approve a plan{unverified}", "Plan approval request", message.Body),
                "permission_request" or "sandbox_permission_request" => ($"{who} asks for permission{unverified}", "Permission request", message.Body),
                "teammate_terminated" => ($"{who} stopped{unverified}", "Teammate stopped", message.Body),
                _ => ($"Message from {who}{unverified}", type.Replace('_', ' '), message.Body)
            };
        }
        return ($"Message from {who}{unverified}", message.Summary ?? Preview(message.Body), message.Body);
    }

    private static JsonElement? TryJson(string text)
    {
        try { return JsonElement.Parse(text) is { ValueKind: JsonValueKind.Object } parsed ? parsed : null; }
        catch (JsonException) { return null; }
    }
}