using Tereditor.Plugins.Api;

namespace Tereditor.Host.Core;

/// <summary>
/// The memory guard's limits (the Processes plugin's settings, see <see cref="TerminalMemoryGuard"/>): <see cref="PerTerminalMb"/> caps
/// one terminal's process tree (0 derives it from physical memory), <see cref="TotalMb"/> caps all terminals together (0 derives it), a
/// process gets <see cref="GraceSeconds"/> to end after its stop request, and <see cref="Protect"/> names programs that are warned about, never ended.
/// <see cref="Terminals"/> holds the limits the user set for single terminals (MiB, or <see cref="NoLimit"/>); a terminal not listed follows
/// <see cref="PerTerminalMb"/>. A <see cref="TotalMb"/> of <see cref="NoLimit"/> turns the all-terminals limit off.
/// </summary>
internal sealed record TerminalMemoryLimits(bool Enabled, int PerTerminalMb, int TotalMb, int GraceSeconds, IReadOnlyList<string> Protect, IReadOnlyDictionary<TerminalRef, int>? Terminals = null)
{
    internal const int DefaultGraceSeconds = 10, MaxMb = 1_048_576, MinMb = 64, NoLimit = -1;

    /// <summary>The limit in bytes of a terminal (or total) that has none.</summary>
    internal const long NoLimitBytes = long.MaxValue;

    /// <summary>The limit of one terminal in bytes: its own, else the per-terminal setting; <see cref="NoLimitBytes"/> when it has none.</summary>
    internal long LimitFor(TerminalRef? terminal, long physical)
    {
        if (terminal is not null && Terminals is not null && Terminals.TryGetValue(terminal, out var own))
        {
            if (own == NoLimit) return NoLimitBytes;
            if (own is >= MinMb and <= MaxMb) return own * 1024L * 1024;
        }
        return PerTerminalBytes(physical);
    }
    internal static readonly TerminalMemoryLimits Default = new(true, 0, 0, DefaultGraceSeconds, []);

    /// <summary>The bounds of the automatic per-terminal limit; the lower one because csc and the NativeAOT compiler rightly use several GB.</summary>
    internal const long AutomaticPerTerminalMin = 4L << 30, AutomaticPerTerminalMax = 32L << 30;

    /// <summary>A terminal's limit in bytes: the setting, or a third of physical memory clamped to 4–32 GiB.</summary>
    internal long PerTerminalBytes(long physical) => PerTerminalMb > 0 ? PerTerminalMb * 1024L * 1024 : AutomaticPerTerminal(physical);

    /// <summary>All terminals' limit in bytes: the setting, 60% of physical memory, or <see cref="NoLimitBytes"/> when the user turned it off.</summary>
    internal long TotalBytes(long physical) => TotalMb == NoLimit ? NoLimitBytes : TotalMb > 0 ? TotalMb * 1024L * 1024 : AutomaticTotal(physical);

    internal static long AutomaticPerTerminal(long physical) => Math.Clamp(physical / 3, AutomaticPerTerminalMin, AutomaticPerTerminalMax);

    /// <summary>
    /// The automatic per-terminal limit as Settings shows it: "8 GB (a third of 24 GB)", and when a bound applies, "4 GB, the minimum (a third of
    /// 8 GB is only 2.7 GB)" or "32 GB, the maximum (a third of 128 GB would be 43 GB)". Null while physical memory is unknown (0), never a guess.
    /// </summary>
    internal static string? DescribeAutomaticPerTerminal(long physical)
    {
        if (physical <= 0) return null;
        var (limit, third, machine) = (TerminalMemoryGuard.Size(AutomaticPerTerminal(physical)), physical / 3, Machine(physical));
        return third < AutomaticPerTerminalMin ? $"{limit}, the minimum (a third of {machine} is only {TerminalMemoryGuard.Size(third)})"
            : third > AutomaticPerTerminalMax ? $"{limit}, the maximum (a third of {machine} would be {TerminalMemoryGuard.Size(third)})"
            : $"{limit} (a third of {machine})";
    }

    /// <summary>The automatic total limit as Settings shows it: "14 GB (60% of 24 GB)"; null while physical memory is unknown.</summary>
    internal static string? DescribeAutomaticTotal(long physical) =>
        physical <= 0 ? null : $"{TerminalMemoryGuard.Size(AutomaticTotal(physical))} (60% of {Machine(physical)})";

    // The machine's memory keeps its decimal at any size ("15.5 GB", not "16 GB"), so the share named beside it adds up.
    private static string Machine(long physical) => (physical / (double)(1L << 30)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";

    /// <summary>
    /// Build tools by executable name. The per-terminal limit and system pressure only warn about them until
    /// one runs away; the user's <see cref="Protect"/> list adds to these and is never ended at all. A java below gradle counts too.
    /// node and bun are left out: their name does not tell a build from a server that leaks.
    /// </summary>
    internal static readonly IReadOnlyList<string> BuildTools =
        ["dotnet", "csc", "VBCSCompiler", "MSBuild", "cl", "link", "ld", "clang", "clang++", "rustc", "cargo", "go", "javac", "kotlinc", "gradle"];

    internal static bool IsBuildTool(string name)
    {
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return BuildTools.Any(tool => string.Equals(tool, bare, StringComparison.OrdinalIgnoreCase));
    }

    internal static long AutomaticTotal(long physical) => physical * 6 / 10;

    internal bool Protects(string name) => Protect.Any(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The limits the Processes plugin's settings give. A value out of range falls back to its default (automatic limit, 10 s grace) and an
    /// unusable program name is dropped, so a hand-edited setting never stops the guard.
    /// </summary>
    internal static TerminalMemoryLimits From(int perTerminalMb, int totalMb, int graceSeconds, IReadOnlyList<string> protect, IReadOnlyDictionary<TerminalRef, int>? terminals = null)
    {
        static int Limit(int megabytes) => megabytes is >= MinMb and <= MaxMb ? megabytes : 0;
        var names = new List<string>();
        foreach (var entry in protect)
        {
            var name = entry?.Trim() ?? "";
            if (name.Length is 0 or > 64 || name.Contains('\0') || name.Contains('/') || name.Contains('\\')) continue;
            if (names.Count < 64 && !names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }
        return new(true, Limit(perTerminalMb), totalMb == NoLimit ? NoLimit : Limit(totalMb), graceSeconds is >= 1 and <= 600 ? graceSeconds : DefaultGraceSeconds, names, terminals);
    }
}