using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// Reads what <c>antigravity usage --json</c> printed into quota rows. The field names come from Antigravity CLI 1.5.32 (its changelog names
/// <c>remaining_fraction</c> and <c>remaining_amount</c>, left out when the server has no number; its quota summary has groups of buckets with a
/// display name and a reset time). No signed-in output has been seen, so the reader matches by field name, never by a value's size, takes a
/// percent field only inside a bucket, and shows the output as plain text when it finds no quota in it.
/// </summary>
internal static class AntigravityUsage
{
    /// <summary>The longest text fallback or problem kept; the program wrote it, so it is cut, not trusted.</summary>
    internal const int TextLimit = 2000;

    private static readonly string[] NameKeys = ["display_name", "displayName", "name", "label", "title", "model", "bucket_id", "bucketId", "id"];
    private static readonly string[] FractionKeys = ["remaining_fraction", "remainingFraction"];
    private static readonly string[] RemainingPercentKeys = ["remaining_percentage", "remainingPercentage", "remaining_percent", "remainingPercent"];
    private static readonly string[] UsedPercentKeys = ["used_percentage", "usedPercentage", "used_percent", "usedPercent"];
    private static readonly string[] AmountKeys = ["remaining_amount", "remainingAmount", "remaining_count", "remainingCount"];
    private static readonly string[] ResetKeys = ["reset_time", "resetTime", "resets_at", "resetsAt", "reset_at", "resetAt", "quota_reset_time", "quotaResetTime"];
    private static readonly string[] ResetInKeys = ["reset_in_seconds", "resetInSeconds"];
    private static readonly string[] BucketLists = ["buckets", "quota_buckets", "quotaBuckets"];

    /// <summary>The reading for one run's output. <paramref name="now"/> turns a "resets in N seconds" into a time.</summary>
    public static AcpChildUsage Read(AcpChildUsageOutput output, DateTimeOffset now)
    {
        var stdout = output.Output.Trim();
        if (Parse(stdout) is { } root)
        {
            var windows = new List<(string Group, AcpChildUsageWindow Window)>();
            Walk(root, "", false, windows, now);
            if (windows.Count > 0) return new() { Windows = Label(windows) };
            return new() { Text = Plain(stdout) };
        }
        if (output.ExitCode != 0 || stdout.Length == 0)
        {
            var said = Plain(output.Error.Trim().Length > 0 ? output.Error : stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (said.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) said = said[6..].Trim();
            return new() { Problem = said.Length > 0 ? said : $"Antigravity printed no usage (exit code {output.ExitCode})." };
        }
        return new() { Text = Plain(stdout) };
    }

    // The whole output as JSON, else the part from its first brace (a line of noise before it); null when neither is an object or array.
    private static JsonNode? Parse(string text)
    {
        foreach (var candidate in new[] { text, text.IndexOf('{') is var at and > 0 ? text[at..] : "" })
        {
            if (candidate.Length == 0) continue;
            try
            {
                if (JsonNode.Parse(candidate) is { } node && node is JsonObject or JsonArray) return node;
            }
            catch (JsonException) { }
        }
        return null;
    }

    // A bucket is an object with one of the two fields the changelog ties to `agy usage` (remaining_fraction, remaining_amount), or any object in a
    // list named like buckets; the nearest named parent is its group. A percent field elsewhere (the status line's context_window) is not a quota.
    private static void Walk(JsonNode? node, string group, bool inBucketList, List<(string, AcpChildUsageWindow)> found, DateTimeOffset now)
    {
        switch (node)
        {
            case JsonArray list:
                foreach (var item in list) Walk(item, group, inBucketList, found, now);
                break;
            case JsonObject map:
                if (inBucketList || Has(map, FractionKeys) || Has(map, AmountKeys))
                {
                    if (Window(map, now) is { } window) found.Add((group, window));
                    return;
                }
                var name = Text(map, NameKeys) ?? group;
                foreach (var (key, child) in map)
                    Walk(child, name, BucketLists.Contains(key, StringComparer.Ordinal) && child is JsonArray, found, now);
                break;
        }
    }

    private static AcpChildUsageWindow? Window(JsonObject bucket, DateTimeOffset now)
    {
        if (Value(bucket, ["disabled"]) is JsonValue off && off.TryGetValue<bool>(out var disabled) && disabled) return null;
        var label = Text(bucket, NameKeys) ?? "";
        if (Text(bucket, ["window"]) is { } span) label = label.Length > 0 ? $"{label} ({span})" : span;
        double? used = Number(bucket, FractionKeys) is { } fraction ? (1 - fraction) * 100
            : Number(bucket, RemainingPercentKeys) is { } left ? 100 - left
            : Number(bucket, UsedPercentKeys);
        var amount = Number(bucket, AmountKeys);
        return new(label)
        {
            PercentUsed = used is { } percent ? Math.Clamp(percent, 0, 100) : null,
            Value = used is not null ? "" : amount is { } count ? count.ToString("0.##", CultureInfo.InvariantCulture) + " left" : "No number given",
            ResetsAt = Reset(bucket, now)
        };
    }

    // A bucket without a name takes its group's; a name two buckets share gets its group's name in front.
    private static List<AcpChildUsageWindow> Label(List<(string Group, AcpChildUsageWindow Window)> found)
    {
        var named = found.Select(pair => (pair.Group, Window: pair.Window.Label.Length > 0 ? pair.Window : pair.Window with { Label = pair.Group.Length > 0 ? pair.Group : "Quota" })).ToList();
        var shared = named.GroupBy(pair => pair.Window.Label, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return [.. named.Select(pair => shared.Contains(pair.Window.Label) && pair.Group.Length > 0 && pair.Group != pair.Window.Label
            ? pair.Window with { Label = pair.Group + ": " + pair.Window.Label } : pair.Window)];
    }

    private static DateTimeOffset? Reset(JsonObject bucket, DateTimeOffset now)
    {
        switch (Value(bucket, ResetKeys))
        {
            case JsonValue value when value.TryGetValue<string>(out var text):
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return at;
                break;
            case JsonValue value when value.TryGetValue<double>(out var unix) && unix > 0:
                return unix > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)unix) : DateTimeOffset.FromUnixTimeSeconds((long)unix);
            case JsonObject stamp when stamp["seconds"] is JsonValue seconds:
                if (seconds.TryGetValue<long>(out var s) || (seconds.TryGetValue<string>(out var t) && long.TryParse(t, CultureInfo.InvariantCulture, out s)))
                    return s > 0 ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
                break;
        }
        return Number(bucket, ResetInKeys) is { } after and > 0 ? now.AddSeconds(after) : null;
    }

    private static bool Has(JsonObject map, string[] keys) => keys.Any(map.ContainsKey);

    private static JsonNode? Value(JsonObject map, string[] keys) => keys.Select(key => map[key]).FirstOrDefault(node => node is not null);

    private static string? Text(JsonObject map, string[] keys) =>
        keys.Select(key => map[key] is JsonValue value && value.TryGetValue<string>(out var text) ? Plain(text).Replace('\n', ' ').Trim() : null).FirstOrDefault(text => text is { Length: > 0 });

    // A number, or a string holding one (protobuf JSON writes 64-bit counts as strings).
    private static double? Number(JsonObject map, string[] keys)
    {
        foreach (var key in keys)
        {
            if (map[key] is not JsonValue value) continue;
            if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return number;
            if (value.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number)) return number;
        }
        return null;
    }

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