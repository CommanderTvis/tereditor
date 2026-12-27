using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// Reads what <c>antigravity usage --json</c> printed into quota rows: <c>command.data.groups[].buckets[]</c>, each bucket with a <c>window</c>
/// (<c>weekly</c> or <c>5h</c>), a <c>remaining_fraction</c> and, for a group in use, a <c>reset_time</c>. A missing or reshaped field is left
/// out. Output with no quota in it shows as plain text: its <c>response</c> string, else the whole output. The shape is from Antigravity CLI 1.5.32,
/// the Go program the registry now ships. It asks Google with its own login, so tereditor sees no token; whether a check counts against a quota is not
/// known. Signed out it exits 1 with the reason on the error stream, and still writes logs and an id under <c>&lt;home&gt;/antigravity-cli</c>.
/// </summary>
internal static class AntigravityUsage
{
    /// <summary>The longest text fallback or problem kept; the program wrote it, so it is cut, not trusted.</summary>
    internal const int TextLimit = 2000;

    /// <summary>The reading for one run's output.</summary>
    public static AcpChildUsage Read(AcpChildUsageOutput output)
    {
        var stdout = output.Output.Trim();
        if (Parse(stdout) is { } root)
        {
            var windows = Windows(root);
            if (windows.Count > 0) return new() { Windows = windows };
            return new() { Text = Plain(Text(root, "response") is { Length: > 0 } response ? response : stdout) };
        }
        if (output.ExitCode != 0 || stdout.Length == 0)
        {
            var said = Plain(output.Error.Trim().Length > 0 ? output.Error : stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (said.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) said = said[6..].Trim();
            return new() { Problem = said.Length > 0 ? said : $"Antigravity printed no usage (exit code {output.ExitCode})." };
        }
        return new() { Text = Plain(stdout) };
    }

    // The whole output as a JSON object, else the part from its first brace (a line of noise before it); null when neither is one.
    private static JsonObject? Parse(string text)
    {
        foreach (var candidate in new[] { text, text.IndexOf('{') is var at and > 0 ? text[at..] : "" })
        {
            if (candidate.Length == 0) continue;
            try
            {
                if (JsonNode.Parse(candidate) is JsonObject node) return node;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static List<AcpChildUsageWindow> Windows(JsonObject root)
    {
        var windows = new List<AcpChildUsageWindow>();
        if (root["command"] is not JsonObject command || command["data"] is not JsonObject data || data["groups"] is not JsonArray groups) return windows;
        foreach (var group in groups.OfType<JsonObject>())
        {
            if (group["buckets"] is not JsonArray buckets) continue;
            var name = Line(group, "name");
            var models = Line(group, "description");
            foreach (var bucket in buckets.OfType<JsonObject>())
            {
                var label = Text(bucket, "window") switch
                {
                    "weekly" => "Weekly",
                    "5h" => "Five hours",
                    _ => Line(bucket, "name") is { Length: > 0 } own ? own : "Quota"
                };
                double? left = bucket["remaining_fraction"] is JsonValue value && value.TryGetValue<double>(out var fraction) && double.IsFinite(fraction)
                    ? Math.Clamp(fraction, 0, 1) * 100 : null;
                windows.Add(new(label)
                {
                    Group = name,
                    GroupNote = models,
                    Value = left is { } percent ? percent.ToString("0", CultureInfo.InvariantCulture) + "% left" : "No number given",
                    ResetsAt = DateTimeOffset.TryParse(Text(bucket, "reset_time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null
                });
            }
        }
        return windows;
    }

    private static string? Text(JsonObject map, string key) => map[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Line(JsonObject map, string key) => Plain(Text(map, key) ?? "").Replace('\n', ' ');

    /// <summary>Text the program wrote, as plain lines: control and format characters out (tabs become spaces), cut at <see cref="TextLimit"/>.</summary>
    internal static string Plain(string text)
    {
        var plain = new StringBuilder(Math.Min(text.Length, TextLimit));
        foreach (var c in text)
        {
            if (plain.Length >= TextLimit) break;
            if (c == '\n') plain.Append(c);
            else if (c == '\t') plain.Append(' ');
            else if (!char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format) plain.Append(c);
        }
        var result = plain.ToString().Trim();
        return text.Length > TextLimit && result.Length >= TextLimit - 1 ? result[..(TextLimit - 1)] + "…" : result;
    }
}