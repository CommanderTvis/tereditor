using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Processes;

/// <summary>
/// One row of the process tree. <paramref name="Kind"/> is group, workspace, language, agent, parent (a spawn's starter), spawned or owned.
/// Cpu is percent of one core, so several busy cores exceed 100; a group's values are the sum of the rows under it.
/// </summary>
/// <param name="Id">Stable across snapshots; the stop methods take it.</param>
/// <param name="Detail">The tooltip: pid, workspace and command.</param>
/// <param name="Workspace">The id (root path) of the workspace the row belongs to, so a client can scope the tree to one project; null on the three top groups.</param>
/// <param name="Trend">The last CPU samples, oldest first, at most <see cref="ProcessesPlugin.TrendLength"/>.</param>
public sealed record ProcessNode(string Id, string Kind, string Label, string Detail, int? Pid, double Cpu, long MemoryBytes,
    IReadOnlyList<double> Trend, IReadOnlyList<ProcessNode> Children, bool CanStop, string? Workspace = null);

/// <param name="Sequence">Increases with every fresh sample.</param>
public sealed record ProcessSnapshot(long Sequence, IReadOnlyList<ProcessNode> Groups, double TotalCpu, long TotalMemoryBytes);

public sealed record ProcessSnapshotParams;

/// <param name="Id">A node's id: a row, or a group or workspace node to stop everything below it.</param>
public sealed record ProcessStopParams(string Id);

/// <param name="Stopped">How many processes or language servers were asked to stop.</param>
public sealed record ProcessStopResult(int Stopped);

/// <param name="Pid">The process id; for a command that starts children, the leader of its process group.</param>
/// <param name="Description">A few words for the user: what the process is.</param>
public sealed record OwnedProcessReportParams(int Pid, string? Description = null);

/// <param name="Pid">The pid that was reported.</param>
public sealed record OwnedProcessReleaseParams(int Pid);

public sealed record MemoryLimitsParams;

/// <summary>
/// The memory guard's automatic limits on the host that runs the terminals, computed by the code that enforces them. Settings shows these words, so a
/// remote or browser client shows the host's numbers, never its own memory.
/// </summary>
/// <param name="PhysicalBytes">The host's physical memory.</param>
/// <param name="PerTerminal">The automatic per-terminal limit in words: "8 GB (a third of 24 GB)", or with a bound "4 GB, the minimum (…)".</param>
/// <param name="Total">The automatic total limit in words: "14 GB (60% of 24 GB)".</param>
public sealed record AutomaticMemoryLimits(long PhysicalBytes, long PerTerminalBytes, string PerTerminal, long TotalBytes, string Total);

/// <summary>The answer of <see cref="ProcessesContract.Limits"/>; <see cref="Automatic"/> is null while the host does not know its memory or has no terminals.</summary>
public sealed record MemoryLimitsResult(AutomaticMemoryLimits? Automatic);

/// <summary>The status tool takes no arguments.</summary>
public sealed record ProcessesStatusParams;

/// <summary>One terminal's own memory limit. <see cref="Mb"/> is a size in MiB, or <see cref="NoLimit"/>; a terminal with no entry follows the Settings value.</summary>
public sealed record TerminalLimit(string WorkspaceId, string TabKey, int Mb)
{
    public const int NoLimit = -1;
}

/// <summary>The plugin's settings (Settings › Processes).</summary>
public sealed record ProcessesSettings
{
    /// <summary>Whether stopping an agent row also stops every process forked from it; off, only the agent's own process is stopped.</summary>
    public bool StopAgentChildren { get; set; } = true;

    /// <summary>The pane's "All projects" check box as the user left it, kept across restarts; false shows only the pane's own project.</summary>
    public bool ShowAllProjects { get; init; }

    /// <summary>Whether the memory guard watches the terminals' processes and stops the ones that use too much memory. Off until the user turns it on; disabling the plugin turns it off too.</summary>
    public bool MemoryGuard { get; set; }

    /// <summary>The memory guard's limit for one terminal's processes in MiB; 0 derives it from physical memory.</summary>
    public int PerTerminalMb { get; set; }

    /// <summary>The memory guard's limit for all terminals together in MiB; 0 derives it from physical memory, <see cref="TerminalLimit.NoLimit"/> turns it off.</summary>
    public int TotalMb { get; set; }

    /// <summary>The limits the user set for single terminals; a terminal not listed follows <see cref="PerTerminalMb"/>. Kept with the settings, so they survive a restart.</summary>
    public TerminalLimit[] TerminalLimits { get; set; } = [];

    /// <summary>These settings with <paramref name="terminal"/>'s own limit: 0 removes it (the terminal follows <see cref="PerTerminalMb"/> again), <see cref="TerminalLimit.NoLimit"/> or MiB sets it.</summary>
    public ProcessesSettings WithTerminalLimit(TerminalRef terminal, int megabytes) =>
        this with { TerminalLimits = [.. TerminalLimits.Where(item => item.WorkspaceId != terminal.WorkspaceId || item.TabKey != terminal.TabKey), .. megabytes == 0 ? [] : new[] { new TerminalLimit(terminal.WorkspaceId, terminal.TabKey, megabytes) }] };

    /// <summary>The own limit of <paramref name="terminal"/> in MiB, <see cref="TerminalLimit.NoLimit"/>, or 0 when it follows the default.</summary>
    public int TerminalLimitOf(TerminalRef terminal) => TerminalLimits.FirstOrDefault(item => item.WorkspaceId == terminal.WorkspaceId && item.TabKey == terminal.TabKey)?.Mb ?? 0;

    /// <summary>Seconds a process gets to end after the guard asked it to stop, before it is killed.</summary>
    public int GraceSeconds { get; set; } = 10;

    /// <summary>Names of programs the guard warns about but never stops, added to the build tools it spares by default.</summary>
    public string[] Protect { get; set; } = [];
}

public static class ProcessesContract
{
    /// <summary>Samples now (at most once a second; a closer call returns the last sample). Only a visible pane calls it, so nothing samples while it is hidden.</summary>
    public static readonly PluginMethod<ProcessSnapshotParams, ProcessSnapshot> Snapshot = new("snapshot");
    public static readonly PluginMethod<ProcessStopParams, ProcessStopResult> Stop = new("stop");

    /// <summary>The memory guard's automatic limits on the host, for Settings.</summary>
    public static readonly PluginMethod<MemoryLimitsParams, MemoryLimitsResult> Limits = new("memoryLimits");

    /// <summary>2 added <see cref="Limits"/>.</summary>
    public const int WireVersion = 2;
    public static readonly PluginContract Contract = PluginContract.Create<ProcessesSettings>(ProcessesPlugin.Id, WireVersion, [Snapshot, Stop, Limits], [], ProcessesJson.Default);
}

public static class ProcessesPlugin
{
    public const string Id = "processes";
    public const string Tool = "processes";
    public const int TrendLength = 30;
    public const string ReportTool = "owned_process_report";
    public const string ReleaseTool = "owned_process_release";
    public const string StatusTool = "processes_status";

    public static readonly PluginManifest Manifest = new(Id, "Processes", "node-tree", "0.1.0", PluginApi.Generation, ProcessesContract.WireVersion)
    {
        Category = PluginCategories.Agents,
        Description = "Shows CPU and memory of tereditor's processes.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Host = "Tereditor.Plugins.Processes.Host.dll",
        Ui = "Tereditor.Plugins.Processes.UI.dll",
        Contributes = new()
        {
            SideTools = [new(Tool, "Processes", "node-tree", PluginToolSide.Right)]
        }
    };
}

[JsonSerializable(typeof(ProcessesSettings))]
[JsonSerializable(typeof(ProcessSnapshotParams))]
[JsonSerializable(typeof(ProcessSnapshot))]
[JsonSerializable(typeof(ProcessStopParams))]
[JsonSerializable(typeof(ProcessStopResult))]
[JsonSerializable(typeof(OwnedProcessReportParams))]
[JsonSerializable(typeof(OwnedProcessReleaseParams))]
[JsonSerializable(typeof(ProcessesStatusParams))]
[JsonSerializable(typeof(MemoryLimitsParams))]
[JsonSerializable(typeof(TerminalLimit[]))]
[JsonSerializable(typeof(MemoryLimitsResult))]
internal sealed partial class ProcessesJson : JsonSerializerContext;