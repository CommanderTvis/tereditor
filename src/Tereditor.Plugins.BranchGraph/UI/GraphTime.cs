using System.Globalization;

namespace Tereditor.Plugins.BranchGraph.UI;

/// <summary>Dates as the hover card writes them: how long ago, then the exact time.</summary>
internal static class GraphTime
{
    internal static string Relative(DateTimeOffset when, DateTimeOffset now)
    {
        var span = now - when;
        if (span < TimeSpan.Zero) return "in the future";
        static string Unit(double count, string name) => $"{(int)count} {name}{((int)count == 1 ? "" : "s")} ago";
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return Unit(span.TotalMinutes, "minute");
        if (span < TimeSpan.FromDays(1)) return Unit(span.TotalHours, "hour");
        if (span < TimeSpan.FromDays(30)) return Unit(span.TotalDays, "day");
        if (span < TimeSpan.FromDays(365)) return Unit(span.TotalDays / 30, "month");
        return Unit(span.TotalDays / 365, "year");
    }

    /// <summary>"3 days ago, 2026-12-15 09:30 +01:00" from an ISO 8601 stamp; the stamp itself when it does not parse.</summary>
    internal static string Both(string iso, DateTimeOffset now) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when)
            ? Relative(when, now) + ", " + when.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) : iso;
}