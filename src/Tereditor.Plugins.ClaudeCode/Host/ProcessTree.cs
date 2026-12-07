using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.ClaudeCode.Host;

internal interface IProcessSnapshot
{
    IReadOnlyList<int> ChildrenOf(int pid);
    int? ParentOf(int pid);
    string? NameOf(int pid);
}

internal sealed record ProcessRow(int Pid, int Ppid, string Name);

/// <summary>The machine's process table, read with <c>ps</c> (PowerShell on Windows), and the walks the agent detection needs.</summary>
internal static partial class ProcessTree
{
    public const int MaxDescendantDepth = 4;

    public static string WindowsCommandQuery(int pid) =>
        $"$ErrorActionPreference = 'Stop'; (Get-CimInstance Win32_Process -Filter \"ProcessId = {pid}\").CommandLine";

    public const string WindowsProcessList =
        "$ErrorActionPreference = 'Stop'; Get-CimInstance Win32_Process | ForEach-Object { \"$($_.ProcessId) $($_.ParentProcessId) $($_.Name)\" }";

    private static string BaseName(string command)
    {
        var cut = command.LastIndexOf('/');
        var name = cut == -1 ? command : command[(cut + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    [GeneratedRegex(@"^\s*(\d+)\s+(\d+)\s+(.*\S)\s*$")]
    private static partial Regex Row();

    // ps rows with their state: a zombie (Z) has exited and keeps its name only until its parent reaps it.
    [GeneratedRegex(@"^\s*(\d+)\s+(\d+)\s+(\S+)\s+(.*\S)\s*$")]
    private static partial Regex StatedRow();

    /// <summary>The <c>pid ppid stat comm</c> rows of live processes, as <c>pid ppid comm</c> rows.</summary>
    internal static string Living(string output) =>
        string.Join('\n', output.Split('\n').Select(line => StatedRow().Match(line))
            .Where(match => match.Success && !match.Groups[3].Value.StartsWith('Z'))
            .Select(match => match.Groups[1].Value + " " + match.Groups[2].Value + " " + match.Groups[4].Value));

    public static IReadOnlyList<ProcessRow> ParseRows(string output)
    {
        var rows = new List<ProcessRow>();
        foreach (var line in output.Split('\n'))
            if (Row().Match(line) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var pid) && int.TryParse(match.Groups[2].Value, out var ppid))
                rows.Add(new(pid, ppid, BaseName(match.Groups[3].Value)));
        return rows;
    }

    public static IProcessSnapshot FromRows(IReadOnlyList<ProcessRow> rows) => new Snapshot(rows);

    private sealed class Snapshot : IProcessSnapshot
    {
        private readonly Dictionary<int, List<int>> children = [];
        private readonly Dictionary<int, int> parents = [];
        private readonly Dictionary<int, string> names = [];

        public Snapshot(IReadOnlyList<ProcessRow> rows)
        {
            foreach (var row in rows)
            {
                names[row.Pid] = row.Name;
                parents[row.Pid] = row.Ppid;
                if (children.TryGetValue(row.Ppid, out var siblings)) siblings.Add(row.Pid);
                else children[row.Ppid] = [row.Pid];
            }
        }

        public IReadOnlyList<int> ChildrenOf(int pid) => children.GetValueOrDefault(pid) ?? [];
        public int? ParentOf(int pid) => parents.TryGetValue(pid, out var parent) ? parent : null;
        public string? NameOf(int pid) => names.GetValueOrDefault(pid);
    }

    private static string? Run(string program, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000)) { process.Kill(true); return null; }
#pragma warning disable RS0030 // Synchronous probe: the child exited within the wait above, and this drains its output.
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
#pragma warning restore RS0030
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    public static IProcessSnapshot? Capture()
    {
        var output = OperatingSystem.IsWindows()
            ? Run("powershell.exe", "-NoProfile", "-Command", WindowsProcessList)
            : Run("ps", "-Ao", "pid=,ppid=,stat=,comm=") is { } stated ? Living(stated) : null;
        return output is null ? null : FromRows(ParseRows(output));
    }

    /// <summary>Another tereditor app (the bundle and apphost are <c>Tereditor.UI</c>): its terminals' agents belong to its own tabs, so the search never descends through it.</summary>
    public static bool IsTereditorHost(string name) =>
        name.Equals("Tereditor.UI", StringComparison.OrdinalIgnoreCase) || name.Equals("tereditor", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first process named in <paramref name="wanted"/> below <paramref name="rootPid"/>, breadth first.</summary>
    public static (int Pid, string Name)? FindDescendant(IProcessSnapshot snapshot, int rootPid, IReadOnlyCollection<string> wanted, int maxDepth = MaxDescendantDepth)
    {
        var seen = new HashSet<int> { rootPid };
        var frontier = new List<int> { rootPid };
        for (var depth = 0; depth < maxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<int>();
            foreach (var pid in frontier)
                foreach (var child in snapshot.ChildrenOf(pid))
                {
                    if (!seen.Add(child)) continue;
                    var name = snapshot.NameOf(child);
                    if (name is not null && wanted.Contains(name)) return (child, name);
                    if (name is null || !IsTereditorHost(name)) next.Add(child);
                }
            frontier = next;
        }
        return null;
    }

    /// <summary>Whether this tab's <paramref name="self"/> agent was started by its <paramref name="outer"/> one, the tab's own agent.</summary>
    public static bool RunsInsideAgent(IProcessSnapshot snapshot, int rootPid, string self, string outer)
    {
        var found = FindDescendant(snapshot, rootPid, [self]);
        var pid = found is { } process ? snapshot.ParentOf(process.Pid) : null;
        for (var depth = 0; pid is { } current && current != rootPid && depth < MaxDescendantDepth; depth++)
        {
            if (snapshot.NameOf(current) == outer) return true;
            pid = snapshot.ParentOf(current);
        }
        return false;
    }

    /// <summary>
    /// The full command line of one process, read on demand for a process already decided to matter rather than widening
    /// the poll: <c>args=</c> is unbounded and would be carried for every process on the machine, every tick.
    /// </summary>
    public static string? CaptureCommand(int pid)
    {
        if (pid <= 0) return null;
        var output = OperatingSystem.IsWindows()
            ? Run("powershell.exe", "-NoProfile", "-Command", WindowsCommandQuery(pid))
            : Run("ps", "-o", "args=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var line = output?.Split('\n')[0].Trim() ?? "";
        return line.Length == 0 ? null : line;
    }

    /// <summary>
    /// A live process's start time in UTC ticks, null when it is gone or unknown: with the pid it tells that process from a
    /// later one reusing the pid, the way the host's session-ownership guard compares them.
    /// </summary>
    internal static long? CaptureStarted(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// What a live process's environment holds for <paramref name="name"/>: whether it could be read at all (not on Windows, nor for
    /// a process of another user), and the value, null when it is not set. Linux reads <c>/proc</c>; macOS asks <c>ps</c>.
    /// </summary>
    internal static (bool Readable, string? Value) CaptureEnvironmentValue(int pid, string name)
    {
        if (pid <= 0 || OperatingSystem.IsWindows()) return (false, null);
        var prefix = name + "=";
        try
        {
            if (OperatingSystem.IsLinux())
                return (true, File.ReadAllText($"/proc/{pid}/environ").Split('\0').LastOrDefault(entry => entry.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]);
            var environment = Run("ps", "-Eww", "-o", "args=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return string.IsNullOrWhiteSpace(environment) ? (false, null)
                : (true, environment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).LastOrDefault(entry => entry.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (false, null); }
    }

    internal static bool? CaptureUiLaunch(int pid)
    {
        if (pid <= 0 || OperatingSystem.IsWindows()) return null;
        const string marker = "TEREDITOR_UI_LAUNCH=claude";
        try
        {
            if (OperatingSystem.IsLinux()) return File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(marker);
            var environment = Run("ps", "-Eww", "-o", "args=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return string.IsNullOrWhiteSpace(environment) ? null : environment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Where a process is now: <c>/proc/&lt;pid&gt;/cwd</c> on Linux, <c>lsof</c> elsewhere; nothing on Windows.</summary>
    public static string? CaptureCwd(int pid)
    {
        if (pid <= 0 || OperatingSystem.IsWindows()) return null;
        try
        {
            if (OperatingSystem.IsLinux()) return new FileInfo($"/proc/{pid}/cwd").LinkTarget;
            var output = Run("lsof", "-a", "-d", "cwd", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-Fn");
            return output?.Split('\n').FirstOrDefault(entry => entry.StartsWith('n'))?[1..];
        }
        catch (IOException) { return null; }
    }
}