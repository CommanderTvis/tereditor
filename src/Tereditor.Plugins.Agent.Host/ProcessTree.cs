using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host;

internal sealed record ProcessRow(int Pid, int ParentPid, string Name);

/// <summary>
/// One reading of the process table, for every agent plugin but Claude Code: that one keeps its own reader and watch, which
/// also cover Windows and report changed workspaces.
/// </summary>
internal sealed partial class ProcessSnapshot
{
    public const int MaxDescendantDepth = 4;

    private readonly Dictionary<int, List<int>> children = [];
    private readonly Dictionary<int, int> parents = [];
    private readonly Dictionary<int, string> names = [];

    public ProcessSnapshot(IEnumerable<ProcessRow> rows)
    {
        foreach (var row in rows)
        {
            names[row.Pid] = row.Name;
            parents[row.Pid] = row.ParentPid;
            if (children.TryGetValue(row.ParentPid, out var siblings)) siblings.Add(row.Pid);
            else children[row.ParentPid] = [row.Pid];
        }
    }

    public IReadOnlyList<int> ChildrenOf(int pid) => children.TryGetValue(pid, out var found) ? found : [];
    public int? ParentOf(int pid) => parents.TryGetValue(pid, out var parent) ? parent : null;
    public string? NameOf(int pid) => names.GetValueOrDefault(pid);

    private static string BaseName(string command)
    {
        var cut = command.LastIndexOf('/');
        var name = cut == -1 ? command : command[(cut + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    public static IReadOnlyList<ProcessRow> ParseRows(string output)
    {
        var rows = new List<ProcessRow>();
        foreach (var line in output.Split('\n'))
        {
            var match = Row().Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var pid) && int.TryParse(match.Groups[2].Value, out var parent))
                rows.Add(new(pid, parent, BaseName(match.Groups[3].Value)));
        }
        return rows;
    }

    public static ProcessSnapshot? Capture()
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ps", ["-Ao", "pid=,ppid=,stat=,comm="]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { process.Kill(); return null; }
#pragma warning disable RS0030 // Synchronous probe: the child exited within the wait above, and this drains its output.
            return process.ExitCode == 0 ? new(ParseRows(Living(output.GetAwaiter().GetResult()))) : null;
#pragma warning restore RS0030
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    /// <summary>A process's working directory: <c>/proc</c> on Linux, <c>lsof</c> elsewhere; null on Windows or failure.</summary>
    public static string? CaptureCwd(int pid)
    {
        if (pid <= 0 || OperatingSystem.IsWindows()) return null;
        if (OperatingSystem.IsLinux())
        {
            try { return new DirectoryInfo($"/proc/{pid}/cwd").ResolveLinkTarget(false)?.FullName; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        return Run("lsof", ["-a", "-d", "cwd", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-Fn"])?
            .Split('\n').FirstOrDefault(line => line.StartsWith('n'))?[1..];
    }

    /// <summary>A process's full command line, as <c>ps</c> prints it; null on Windows or failure.</summary>
    public static string? CaptureCommand(int pid) =>
        pid <= 0 || OperatingSystem.IsWindows() ? null
            : Run("ps", ["-o", "args=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)])?.Trim() is { Length: > 0 } line ? line : null;

    /// <summary>Whether the process's environment holds <paramref name="marker"/>, the assignment a plugin's UI launch line makes; null when unreadable.</summary>
    public static bool? CaptureUiLaunch(int pid, string marker)
    {
        if (pid <= 0 || OperatingSystem.IsWindows()) return null;
        try
        {
            if (OperatingSystem.IsLinux())
                return File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(marker);
            var environment = Run("ps", ["-Eww", "-o", "args=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            return string.IsNullOrWhiteSpace(environment) ? null : environment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Run(string file, string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { process.Kill(); return null; }
#pragma warning disable RS0030 // Synchronous probe: the child exited within the wait above, and this drains its output.
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
#pragma warning restore RS0030
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    /// <summary>Another tereditor app (the bundle and apphost are <c>Tereditor.UI</c>): its terminals' agents belong to its own tabs, so the search never descends through it.</summary>
    public static bool IsTereditorHost(string name) =>
        name.Equals("Tereditor.UI", StringComparison.OrdinalIgnoreCase) || name.Equals("tereditor", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest descendant of <paramref name="rootPid"/> named one of <paramref name="wanted"/>, breadth first.</summary>
    public (int Pid, string Name)? FindDescendant(int rootPid, IReadOnlyCollection<string> wanted, int maxDepth = MaxDescendantDepth, Func<int, string, bool>? accepts = null)
    {
        var seen = new HashSet<int> { rootPid };
        var frontier = new List<int> { rootPid };
        for (var depth = 0; depth < maxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<int>();
            foreach (var pid in frontier)
                foreach (var child in ChildrenOf(pid))
                {
                    if (!seen.Add(child)) continue;
                    var name = NameOf(child);
                    if (name is not null && wanted.Contains(name) && (accepts is null || accepts(child, name))) return (child, name);
                    if (name is null || !IsTereditorHost(name)) next.Add(child);
                }
            frontier = next;
        }
        return null;
    }

    /// <summary>Whether this tab's <paramref name="self"/> agent was started by its <paramref name="outer"/> one, the tab's own agent.</summary>
    public bool RunsInsideAgent(int rootPid, string self, string outer)
    {
        var found = FindDescendant(rootPid, [self]);
        var pid = found is { } agent ? ParentOf(agent.Pid) : null;
        for (var depth = 0; pid is { } current && current != rootPid && depth < MaxDescendantDepth; depth++)
        {
            if (NameOf(current) == outer) return true;
            pid = ParentOf(current);
        }
        return false;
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
}

internal sealed record AgentWatchTarget(string WorkspaceId, string TabKey, int Pid);

/// <summary>
/// Polls the process table while any terminal exists and reports when a tab's shell gains or loses a descendant named
/// <paramref name="agent"/>. With <paramref name="isManaged"/>, a <c>bun</c> descendant it accepts counts too: that is how
/// a copy tereditor downloaded runs. Arming never sweeps inline, which would block an attach.
/// </summary>
internal sealed class AgentWatch(string agent, Func<IReadOnlyList<AgentWatchTarget>> listTargets, Action<string, string, int> detected, Action<string, string> cleared,
    Func<ProcessSnapshot?>? capture = null, Func<int, bool>? isManaged = null) : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(2500);
    private readonly string[] detectedAgents = isManaged is null ? [agent] : [agent, "bun"];

    private readonly Lock gate = new();
    private readonly Dictionary<(string, string), (int Pid, string Name)> agents = [];
    private readonly Func<ProcessSnapshot?> capture = capture ?? ProcessSnapshot.Capture;
    private Timer? timer;
    private bool stopped;
    private int sweeping;

    public string? AgentFor(string workspaceId, string tabKey)
    {
        lock (gate) return agents.GetValueOrDefault((workspaceId, tabKey)).Name;
    }

    public void Poke()
    {
        lock (gate)
        {
            if (stopped || timer is not null || listTargets().Count == 0) return;
            timer = new Timer(_ => Sweep(), null, PollInterval, PollInterval);
        }
    }

    public void Forget(string workspaceId, string tabKey)
    {
        lock (gate) agents.Remove((workspaceId, tabKey));
    }

    // A slow process listing must not let timer ticks overlap.
    public void Sweep()
    {
        if (Interlocked.Exchange(ref sweeping, 1) == 1) return;
        try { SweepOnce(); }
        finally { Volatile.Write(ref sweeping, 0); }
    }

    private void SweepOnce()
    {
        var targets = listTargets();
        var detections = new List<(string, string, int)>();
        var clears = new List<(string, string)>();
        if (targets.Count == 0)
        {
            lock (gate)
            {
                timer?.Dispose();
                timer = null;
                agents.Clear();
            }
            return;
        }
        if (capture() is not { } snapshot) return;
        lock (gate)
        {
            if (stopped) return;
            var live = new HashSet<(string, string)>();
            foreach (var target in targets)
            {
                var index = (target.WorkspaceId, target.TabKey);
                live.Add(index);
                var previous = agents.GetValueOrDefault(index);
                var found = snapshot.FindDescendant(target.Pid, detectedAgents, accepts: isManaged is null ? null : (pid, name) => name == agent || isManaged(pid));
                var next = found ?? default;
                if (previous == next) continue;
                if (found is null)
                {
                    agents.Remove(index);
                    if (previous.Name is not null) clears.Add(index);
                }
                else
                {
                    agents[index] = next;
                    detections.Add((target.WorkspaceId, target.TabKey, found!.Value.Pid));
                }
            }
            foreach (var index in agents.Keys.Where(index => !live.Contains(index)).ToArray()) agents.Remove(index);
        }
        foreach (var (workspace, tab, pid) in detections) detected(workspace, tab, pid);
        foreach (var (workspace, tab) in clears) cleared(workspace, tab);
    }

    public void Dispose()
    {
        lock (gate)
        {
            stopped = true;
            timer?.Dispose();
            timer = null;
            agents.Clear();
        }
    }
}