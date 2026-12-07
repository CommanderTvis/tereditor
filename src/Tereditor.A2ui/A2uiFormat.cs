using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.A2ui;

/// <summary>
/// The basic catalog's formatting functions. Output is en-US: the same surface reads the same on every client and
/// in every build (the browser and Android builds may run without full culture data).
/// </summary>
public static partial class A2uiFormat
{
    /// <summary>A JSON number as a double, whatever CLR type the node was created from.</summary>
    public static double Double(JsonValue value) =>
        value.TryGetValue<double>(out var number) ? number
        : value.TryGetValue<long>(out var whole) ? whole
        : value.TryGetValue<int>(out var small) ? small
        : value.TryGetValue<decimal>(out var exact) ? (double)exact
        : double.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string[] Months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>A strict decimal number in a string: an optional sign, digits with an optional fraction, an optional exponent.</summary>
    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StrictNumber();

    /// <summary>A number from a JSON number or a strictly numeric string; null for anything else (including Infinity and NaN).</summary>
    public static double? Number(JsonNode? value)
    {
        if (value is not JsonValue scalar) return null;
        switch (scalar.GetValueKind())
        {
            case JsonValueKind.Number:
                var number = A2uiFormat.Double(scalar);
                return double.IsFinite(number) ? number : null;
            case JsonValueKind.String:
                var text = scalar.GetValue<string>().Trim();
                if (text.Length == 0 || text.Length > 400 || !StrictNumber().IsMatch(text)) return null;
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
            default: return null;
        }
    }

    /// <summary>formatNumber: grouping unless turned off; decimals fixes the fraction digits, else up to three.</summary>
    public static string FormatNumber(double? value, int? decimals, bool grouping)
    {
        if (value is not { } number) return "";
        var digits = Math.Clamp(decimals ?? 3, 0, 20);
        var format = (grouping ? "#,0" : "0") + (digits == 0 ? "" : "." + new string(decimals is null ? '#' : '0', digits));
        return Math.Round(number, digits, MidpointRounding.AwayFromZero).ToString(format, CultureInfo.InvariantCulture);
    }

    private static readonly Dictionary<string, (string Symbol, int Decimals)> Currencies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USD"] = ("$", 2),
        ["EUR"] = ("€", 2),
        ["GBP"] = ("£", 2),
        ["JPY"] = ("¥", 0),
        ["CNY"] = ("CN¥", 2),
        ["INR"] = ("₹", 2),
        ["CAD"] = ("CA$", 2),
        ["AUD"] = ("A$", 2),
        ["KRW"] = ("₩", 0),
        ["BRL"] = ("R$", 2),
        ["MXN"] = ("MX$", 2),
        ["ILS"] = ("₪", 2),
        ["NZD"] = ("NZ$", 2),
        ["HKD"] = ("HK$", 2),
        ["TWD"] = ("NT$", 2),
        ["VND"] = ("₫", 0),
        ["PHP"] = ("₱", 2),
        ["XAF"] = ("FCFA", 0)
    };

    /// <summary>formatCurrency: the en-US currency style (symbol first, the currency's own fraction digits).</summary>
    public static string FormatCurrency(double? value, string currency, int? decimals, bool grouping)
    {
        if (value is not { } number) return "";
        var code = currency.Trim().ToUpperInvariant();
        var (symbol, standard) = Currencies.TryGetValue(code, out var known) ? known : (code.Length == 0 ? "¤" : code + " ", 2);
        var digits = Math.Clamp(decimals ?? standard, 0, 20);
        var format = (grouping ? "#,0" : "0") + (digits == 0 ? "" : "." + new string('0', digits));
        var text = Math.Round(Math.Abs(number), digits, MidpointRounding.AwayFromZero).ToString(format, CultureInfo.InvariantCulture);
        return (number < 0 && text.Any(c => c is >= '1' and <= '9') ? "-" : "") + symbol + text;
    }

    /// <summary>pluralize: an exact 0, 1 or 2 takes zero, one or two when given; else the en plural rule (one for 1), else other.</summary>
    public static string Pluralize(double? value, Func<string, string?> form)
    {
        var other = form("other") ?? "";
        if (value is not { } count) return other;
        if (count == 0 && form("zero") is { } zero) return zero;
        if (count == 1 && form("one") is { } one) return one;
        if (count == 2 && form("two") is { } two) return two;
        return other;
    }

    /// <summary>
    /// formatDate: a value is an ISO 8601 date or date-time string (shown in the wall-clock time it was written in) or
    /// epoch milliseconds (shown in UTC). "ISO" gives the ISO form; anything else is a Unicode TR35 pattern. An invalid
    /// date gives "".
    /// </summary>
    public static string FormatDate(JsonNode? value, string format)
    {
        if (ParseDate(value) is not { } date) return "";
        if (format == "ISO") return date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        for (var at = 0; at < format.Length;)
        {
            var c = format[at];
            if (c == '\'')
            {
                if (at + 1 < format.Length && format[at + 1] == '\'') { text.Append('\''); at += 2; continue; }
                var end = format.IndexOf('\'', at + 1);
                if (end < 0) end = format.Length;
                text.Append(format, at + 1, end - at - 1);
                at = end + 1;
                continue;
            }
            if (!char.IsAsciiLetter(c)) { text.Append(c); at++; continue; }
            var run = 1;
            while (at + run < format.Length && format[at + run] == c) run++;
            at += run;
            var local = date.DateTime;
            text.Append(c switch
            {
                'y' => run == 2 ? (local.Year % 100).ToString("00", CultureInfo.InvariantCulture) : local.Year.ToString(new string('0', Math.Max(run, 1)), CultureInfo.InvariantCulture),
                'M' or 'L' => run switch { 1 => local.Month.ToString(CultureInfo.InvariantCulture), 2 => local.Month.ToString("00", CultureInfo.InvariantCulture), 3 => Months[local.Month - 1][..3], _ => Months[local.Month - 1] },
                'd' => run == 1 ? local.Day.ToString(CultureInfo.InvariantCulture) : local.Day.ToString("00", CultureInfo.InvariantCulture),
                'E' => run >= 4 ? Days[(int)local.DayOfWeek] : Days[(int)local.DayOfWeek][..3],
                'h' => Pad((local.Hour + 11) % 12 + 1, run),
                'H' => Pad(local.Hour, run),
                'k' => Pad(local.Hour == 0 ? 24 : local.Hour, run),
                'K' => Pad(local.Hour % 12, run),
                'm' => Pad(local.Minute, run),
                's' => Pad(local.Second, run),
                'S' => local.Millisecond.ToString("000", CultureInfo.InvariantCulture)[..Math.Min(run, 3)].PadRight(run, '0'),
                'a' => local.Hour < 12 ? "AM" : "PM",
                'D' => Pad(local.DayOfYear, run),
                'Z' or 'X' or 'x' => date.Offset == TimeSpan.Zero && c != 'Z' ? "Z" : (date.Offset < TimeSpan.Zero ? "-" : "+") + date.Offset.Duration().ToString(run >= 4 || c == 'X' ? @"hh\:mm" : "hhmm", CultureInfo.InvariantCulture),
                _ => new string(c, run)
            });
        }
        return text.ToString();
    }

    private static string Pad(int value, int run) => value.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture);

    /// <summary>A date from an ISO 8601 string (calendar-checked) or epoch milliseconds.</summary>
    public static DateTimeOffset? ParseDate(JsonNode? value)
    {
        if (value is not JsonValue scalar) return null;
        if (scalar.GetValueKind() == JsonValueKind.Number)
        {
            var ms = A2uiFormat.Double(scalar);
            if (!double.IsFinite(ms) || Math.Abs(ms) > 8.64e15) return null;
            return DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
        }
        if (scalar.GetValueKind() != JsonValueKind.String) return null;
        var text = scalar.GetValue<string>().Trim();
        if (text.Length is 0 or > 64) return null;
        string[] offsets = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mm:ssK", "yyyy-MM-dd HH:mmK"];
        if (DateTimeOffset.TryParseExact(text, offsets, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var withOffset))
        {
            // Keep the wall-clock time as written: the offset only labels it.
            var written = text.EndsWith('Z') || HasOffset(text) ? withOffset : new DateTimeOffset(DateTime.SpecifyKind(withOffset.UtcDateTime, DateTimeKind.Unspecified), TimeSpan.Zero);
            return written;
        }
        string[] plain = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd", "yyyy-MM", "HH:mm:ss", "HH:mm"];
        if (DateTime.TryParseExact(text, plain, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero);
        return null;
    }

    private static bool HasOffset(string text)
    {
        var t = text.IndexOf('T') is var tIndex and >= 0 ? tIndex : text.IndexOf(' ');
        return t >= 0 && (text.IndexOf('+', t) >= 0 || text.IndexOf('-', t) >= 0);
    }

    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@.]{2,}$", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    /// <summary>email: something@domain.tld with a top-level part of at least two characters, no spaces.</summary>
    public static bool IsEmail(string value) => value.Length <= 320 && Email().IsMatch(value);

    /// <summary>The string form of an interpolated value: numbers and booleans as written, null as "", objects and arrays as JSON.</summary>
    public static string Stringify(JsonNode? value)
    {
        switch (value)
        {
            case null: return "";
            case JsonValue scalar:
                switch (scalar.GetValueKind())
                {
                    case JsonValueKind.String: return scalar.GetValue<string>();
                    case JsonValueKind.True: return "true";
                    case JsonValueKind.False: return "false";
                    case JsonValueKind.Null: return "";
                    case JsonValueKind.Number:
                        var number = A2uiFormat.Double(scalar);
                        return number == Math.Floor(number) && Math.Abs(number) < 1e15 ? ((long)number).ToString(CultureInfo.InvariantCulture) : number.ToString("R", CultureInfo.InvariantCulture);
                }
                return scalar.ToJsonString();
            default: return value.ToJsonString();
        }
    }
}