using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using Tereditor.Plugins.Isolation.Native;

namespace Tereditor.Plugins.Isolation;

/// <summary>
/// The operating system's limits on one runner process and on everything it starts. They are in force before any of the plugin's code
/// is loaded, and nothing in the process can lift them. Whatever is not named here is denied: Linux uses Landlock and seccomp
/// (<c>native/confine.c</c> of the runner), macOS Seatbelt (<see cref="SeatbeltProfile"/>), Windows an AppContainer
/// (<c>AppContainer</c>). Every path is absolute, exists and is resolved (<see cref="Resolve"/>).
/// </summary>
public sealed record PluginSandbox
{
    /// <summary>Exit codes and prefixes by which a sandbox that could not be applied reports itself, before the runner starts.</summary>
    private static readonly string[] Reporters = ["tereditor-confine: ", "sandbox-exec: "];

    /// <summary>Names the plugin to the system. Two plugins never share one (a Windows AppContainer is made from it).</summary>
    public required string Identity { get; init; }

    /// <summary>Folders the process reads: its runner, the .NET runtime, the plugin's own folder and what the user allowed.</summary>
    public required IReadOnlyList<string> Read { get; init; }

    /// <summary>Folders the process reads and writes: the plugin's storage and what the user allowed.</summary>
    public required IReadOnlyList<string> Write { get; init; }

    /// <summary>
    /// Folders the process also reads, for the programs in them, when it may start programs. Unlike <see cref="Read"/> they are a
    /// convenience: one that the system does not open is left out, and the plugin's log says so.
    /// </summary>
    public IReadOnlyList<string> ProgramFolders { get; init; } = [];

    /// <summary>Folders and files denied even inside an allowed folder, where the system can say that (macOS).</summary>
    public IReadOnlyList<string> Denied { get; init; } = [];

    /// <summary>Whether the process may use IP networking.</summary>
    public bool Network { get; init; }

    /// <summary>Whether the process may start programs, which are confined with it.</summary>
    public bool Programs { get; init; }

    /// <summary>Whether the process may watch folders for changes.</summary>
    public bool Watch { get; init; }

    /// <summary>Hears, line by line, what the system is told when the process starts; for finding out why something was denied.</summary>
    public Action<string>? Trace { get; init; }

    /// <summary>The Linux helper that applies the sandbox, beside the runner.</summary>
    public const string LinuxHelper = "tereditor-confine";

    private const string MacHelper = "/usr/bin/sandbox-exec";

    /// <summary>Why this computer cannot confine a runner, in words for the user, or null when it can. It looks at the disk and asks the kernel.</summary>
    /// <param name="runner">The runner executable.</param>
    public static string? Unavailable(string runner)
    {
        if (OperatingSystem.IsWindows()) return OperatingSystem.IsWindowsVersionAtLeast(10) ? null : "External plugins need Windows 10 or later, which can sandbox them.";
        if (OperatingSystem.IsMacOS()) return File.Exists(MacHelper) ? null : $"This Mac has no {MacHelper}, so tereditor cannot sandbox external plugins and does not run them.";
        if (!OperatingSystem.IsLinux()) return "tereditor cannot sandbox external plugins on this system, so it does not run them.";
        if (!File.Exists(Helper(runner))) return $"The plugin runner has no {LinuxHelper} beside it, so tereditor cannot sandbox external plugins. Install tereditor again.";
        return Unix.LandlockVersion() < 1
            ? "This Linux kernel has no Landlock, or it is turned off, so tereditor cannot sandbox external plugins and does not run them. Landlock needs Linux 5.13 or later."
            : Unix.HasSeccomp() ? null : "This Linux kernel has no seccomp filters, so tereditor cannot sandbox external plugins and does not run them.";
    }

    /// <summary>The path with every link in it followed, or null when nothing is there. It looks at the disk.</summary>
    public static string? Resolve(string path) => OperatingSystem.IsWindows() ? Native.Windows.FinalPath(path) : Unix.RealPath(path);

    /// <summary>What a line of a runner's output says about a sandbox that was not applied, or null when it says nothing.</summary>
    public static string? Failure(string line) =>
        Reporters.FirstOrDefault(prefix => line.StartsWith(prefix, StringComparison.Ordinal)) is { } found ? line[found.Length..].Trim() : null;

    /// <summary>The command that confines itself and then becomes <paramref name="start"/>'s program.</summary>
    [UnsupportedOSPlatform("windows")]
    internal (string Program, IReadOnlyList<string> Arguments) Command(ChildProcessStart start)
    {
        if (OperatingSystem.IsMacOS())
        {
            var profile = SeatbeltProfile.Write(this, start.Program);
            foreach (var line in profile.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Trace?.Invoke(line);
            return (MacHelper, ["-p", profile, start.Program, .. start.Arguments]);
        }
        var arguments = new List<string>();
        if (Network) arguments.Add("--network");
        if (Programs) arguments.Add("--programs");
        if (Watch) arguments.Add("--watch");
        foreach (var path in Read.Concat(ProgramFolders)) arguments.AddRange(["--read", path]);
        foreach (var path in Write) arguments.AddRange(["--write", path]);
        Trace?.Invoke(LinuxHelper + " " + string.Join(' ', arguments));
        return (Helper(start.Program), [.. arguments, "--", start.Program, .. start.Arguments]);
    }

    private static string Helper(string runner) => Path.Combine(Path.GetDirectoryName(runner)!, LinuxHelper);

    /// <summary>
    /// Takes away, for good, this process's right to start programs. The runner calls it before it loads a plugin that may not start any.
    /// Linux needs it: the sandbox started this program after it was applied, so it could not deny that itself, and a system's
    /// dynamic loader can run any program file the process can read. macOS and Windows deny it from the start.
    /// </summary>
    public static void DenyPrograms()
    {
        if (OperatingSystem.IsLinux()) Unix.DenyPrograms();
    }
}

/// <summary>
/// The Seatbelt profile of a runner on macOS: everything is denied but what is written here. Apple calls <c>sandbox-exec</c>
/// deprecated and documents no replacement for a program that is not in an app bundle; the system and other applications use the same
/// profiles.
/// </summary>
public static class SeatbeltProfile
{
    /// <summary>The profile of <paramref name="sandbox"/> for the runner <paramref name="program"/>.</summary>
    /// <remarks>
    /// <see cref="PluginSandbox.Watch"/> is not read here, so a plugin with project access probably cannot watch folders on macOS
    /// (not tried on a Mac). That is deliberate: leave it so unless a core plugin comes to require watching.
    /// </remarks>
    public static string Write(PluginSandbox sandbox, string program)
    {
        var text = new StringBuilder();
        string[] read = [.. sandbox.Read, .. sandbox.ProgramFolders];
        text.AppendLine("(version 1)");
        text.AppendLine("(deny default)");
        // Apple's own base for confined system programs: the dynamic loader, system libraries, time zones, /dev/null and random numbers.
        text.AppendLine("(import \"system.sb\")");
        // Names, sizes and times can be read everywhere: .NET resolves each folder on the way to a file. Contents and listings cannot.
        text.AppendLine("(allow file-read-metadata)");
        text.AppendLine("(allow file-read-data (literal \"/\"))");
        text.AppendLine("(allow file-read* (subpath \"/usr/lib\") (subpath \"/usr/share\") (subpath \"/System/Library\") (subpath \"/Library/Fonts\") (subpath \"/Library/Apple\") (subpath \"/private/var/db/timezone\") (literal \"/private/etc/localtime\") (literal \"/dev/urandom\") (literal \"/dev/random\"))");
        text.AppendLine("(allow file-read* file-write-data (literal \"/dev/null\") (literal \"/dev/zero\"))");
        text.AppendLine("(allow file-ioctl (literal \"/dev/null\"))");
        text.AppendLine("(allow sysctl-read)");
        text.AppendLine("(allow signal (target self))");
        text.AppendLine("(allow process-info* (target self))");
        // Fonts: CoreText asks the font service.
        text.AppendLine("(allow mach-lookup (global-name \"com.apple.fonts\") (global-name \"com.apple.FontObjectsServer\") (global-name \"com.apple.system.logger\") (global-name \"com.apple.system.notification_center\"))");
        // .NET compiles code at run time, and on x64 maps it twice through a memory object of this name.
        text.AppendLine("(when (defined? 'dynamic-code-generation) (allow dynamic-code-generation))");
        text.AppendLine("(allow ipc-posix-shm* (ipc-posix-name-regex #\"^/doublemapper_\"))");
        foreach (var path in read) text.AppendLine($"(allow file-read* file-map-executable (subpath {Quote(path)}))");
        foreach (var path in sandbox.Write) text.AppendLine($"(allow file-read* file-write* file-map-executable (subpath {Quote(path)}))");
        text.AppendLine($"(allow process-exec (literal {Quote(program)}))");
        if (sandbox.Programs)
        {
            text.AppendLine("(allow process-fork)");
            text.AppendLine("(allow process-exec (subpath \"/bin\") (subpath \"/sbin\") (subpath \"/usr\") (subpath \"/opt\") (subpath \"/Library/Developer\") (subpath \"/Applications/Xcode.app\") (subpath \"/System/Library\"))");
            text.AppendLine("(allow file-read* file-map-executable (subpath \"/bin\") (subpath \"/sbin\") (subpath \"/usr\") (subpath \"/opt\") (subpath \"/Library/Developer\") (subpath \"/Applications/Xcode.app\") (literal \"/private/var/select/sh\") (literal \"/private/var/select/developer_dir\") (literal \"/private/etc/shells\") (literal \"/private/etc/paths\"))");
            foreach (var path in read.Concat(sandbox.Write)) text.AppendLine($"(allow process-exec (subpath {Quote(path)}))");
            text.AppendLine("(allow signal (target same-sandbox))");
            text.AppendLine("(allow process-info* (target same-sandbox))");
        }
        if (sandbox.Network)
        {
            // IP only: no Unix socket, so no SSH agent, no Docker and none of tereditor's own.
            text.AppendLine("(allow network-outbound (remote ip))");
            text.AppendLine("(allow network-inbound (local ip))");
            text.AppendLine("(allow network-bind (local ip))");
            text.AppendLine("(allow system-socket)");
            // Names are looked up through one system socket, and certificates checked by two services.
            text.AppendLine("(allow network-outbound (literal \"/private/var/run/mDNSResponder\"))");
            text.AppendLine("(allow mach-lookup (global-name \"com.apple.trustd\") (global-name \"com.apple.trustd.agent\") (global-name \"com.apple.SystemConfiguration.configd\") (global-name \"com.apple.SystemConfiguration.DNSConfiguration\"))");
            text.AppendLine("(allow file-read* (literal \"/private/etc/hosts\") (literal \"/private/etc/resolv.conf\") (literal \"/private/etc/services\") (literal \"/private/etc/protocols\") (subpath \"/private/etc/ssl\") (subpath \"/Library/Keychains\"))");
        }
        // The last rule that matches wins, so these hold inside an allowed folder too. A folder the plugin was given may lie inside one of
        // them (its storage is in tereditor's state directory), so the rule itself leaves that folder out. Allowing it again afterwards does
        // not work: a rule for one operation (file-read-data) beats every rule for a group (file-read*), whichever comes last, so the
        // plugin could write its storage and not read it.
        foreach (var path in sandbox.Denied)
        {
            var given = read.Concat(sandbox.Write).Where(folder => Inside(folder, path)).Distinct().Select(folder => $" (require-not (subpath {Quote(folder)}))").ToArray();
            text.AppendLine(given.Length == 0
                ? $"(deny file-read-data file-write* (subpath {Quote(path)}))"
                : $"(deny file-read-data file-write* (require-all (subpath {Quote(path)}){string.Concat(given)}))");
        }
        return text.ToString();
    }

    private static bool Inside(string path, string folder) => path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    private static string Quote(string path)
    {
        if (path.Any(char.IsControl)) throw new InvalidOperationException("A folder whose name has control characters cannot be given to a plugin.");
        return "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}