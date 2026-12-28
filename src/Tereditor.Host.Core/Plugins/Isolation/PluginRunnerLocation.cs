using System.Diagnostics.CodeAnalysis;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>
/// Where a shipping host finds the plugin runner and the .NET runtime it starts on (Developer Mode). A package
/// carries a runner with its own runtime, which starts on that one whatever is installed, so nothing is looked for. A source
/// build's runner needs an installed runtime; the host itself may be NativeAOT, so it is looked for rather than taken from
/// this process.
/// </summary>
public static class PluginRunnerLocation
{
    /// <summary>Names the runner executable instead of the staged one.</summary>
    public const string RunnerVariable = "TEREDITOR_PLUGIN_RUNNER";

    /// <summary>The runner's folder in a build output and in a package (<c>PublishPluginRunner</c> in scripts/lib/Tasks.cs).</summary>
    private const string Folder = "plugin-runner";

    private static string Program => OperatingSystem.IsWindows() ? "Tereditor.PluginRunner.exe" : "Tereditor.PluginRunner";

    /// <summary>
    /// The seam every shipping composition sets: external plugins run when Developer Mode is on, each in a sandbox. It looks at the
    /// disk, so it is not for the UI thread.
    /// </summary>
    public static PluginIsolation Seam() => new()
    {
        Runner = Runner(),
        // A plugin that may start programs finds the tools the user installed: its runner gets the host's PATH, read at each start, so
        // a runner started after the host resolved the login shell's PATH gets that one. Any other plugin gets none.
        RunnerEnvironment = new LiveEnvironment("PATH", LiveEnvironment.InvariantGlobalization),
        DotnetRoot = FindDotnetRoot,
        TraceSandbox = Environment.GetEnvironmentVariable(PluginIsolation.TraceVariable) == "1",
    };

    /// <summary>The runner executable: the one <see cref="RunnerVariable"/> names, else this program's own.</summary>
    public static string Runner() => Runner(AppContext.BaseDirectory, Environment.GetEnvironmentVariable(RunnerVariable));

    /// <summary>
    /// The runner of a program in <paramref name="directory"/>: <paramref name="named"/> when it is set, else the first of its places
    /// that has one, else the first place, where it should have been.
    /// </summary>
    internal static string Runner(string directory, string? named)
    {
        if (named is { Length: > 0 }) return named;
        var places = Places(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Select(place => Path.Combine(place, Folder, Program)).ToArray();
        return places.FirstOrDefault(File.Exists) ?? places[0];
    }

    private static IEnumerable<string> Places(string directory)
    {
        // A macOS bundle keeps it among the resources (SignMacBundle in scripts/lib/Tasks.cs says why).
        var contents = Path.GetDirectoryName(directory);
        if (directory.Replace('\\', '/').EndsWith(".app/Contents/MacOS", StringComparison.Ordinal)) yield return Path.Combine(contents!, "Resources");
        yield return directory;
        // The Windows zip has the app in client and the standalone host in host, and one runner for both.
        if (contents is not null && Path.GetFileName(directory) == "host") yield return Path.Combine(contents, "client");
    }

    /// <summary>Whether <paramref name="runner"/> was published with the .NET runtime beside it, which it then always starts on.</summary>
    internal static bool HasRuntime(string runner) => Path.GetDirectoryName(runner) is { } directory && File.Exists(Path.Combine(directory,
        OperatingSystem.IsWindows() ? "hostfxr.dll" : OperatingSystem.IsMacOS() ? "libhostfxr.dylib" : "libhostfxr.so"));

    /// <summary>
    /// A .NET installation holding this major version's shared runtime: <c>DOTNET_ROOT</c>, the runtime this process runs on
    /// when it is not NativeAOT, then the usual install locations. Null when none has it.
    /// </summary>
    public static string? FindDotnetRoot()
    {
        foreach (var candidate in Candidates())
            if (candidate is { Length: > 0 } && Has(candidate)) return candidate;
        return null;
    }

    private static IEnumerable<string?> Candidates()
    {
        yield return Environment.GetEnvironmentVariable("DOTNET_ROOT");
        yield return CurrentRuntime();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".dotnet");
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            yield break;
        }
        yield return "/usr/local/share/dotnet";
        yield return "/opt/homebrew/opt/dotnet/libexec";
        yield return "/usr/share/dotnet";
        yield return "/usr/lib/dotnet";
        yield return "/usr/lib64/dotnet";
        // The SDK that mise installs for a source checkout (this repository pins it as http-dotnet).
        var mise = Environment.GetEnvironmentVariable("MISE_DATA_DIR") is { Length: > 0 } data ? data : Path.Combine(home, ".local", "share", "mise");
        foreach (var tool in new[] { "http-dotnet", "dotnet" })
        {
            var installs = Path.Combine(mise, "installs", tool);
            if (Directory.Exists(installs))
                foreach (var install in Directory.EnumerateDirectories(installs).Order(StringComparer.Ordinal).Reverse()) yield return install;
        }
    }

    // NativeAOT has no assembly file; a JIT host's runtime directory is shared/Microsoft.NETCore.App/<version> under the root.
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location (NativeAOT, single file) is handled: the other candidates are tried.")]
    private static string? CurrentRuntime()
    {
        var location = typeof(object).Assembly.Location;
        return location.Length == 0 ? null : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(location)!, "..", "..", ".."));
    }

    private static bool Has(string root)
    {
        try
        {
            var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
            return Directory.Exists(shared) && Directory.EnumerateDirectories(shared, Environment.Version.Major + ".*").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>The named variables of the host's environment as they are when read; one that is unset or empty is left out.</summary>
internal sealed class LiveEnvironment(params string[] names) : IReadOnlyDictionary<string, string>
{
    /// <summary>
    /// Set by the AppImage's AppRun on a Linux without ICU, where .NET stops at startup without it. The runner's own .NET needs it as
    /// much as the app does.
    /// </summary>
    public const string InvariantGlobalization = "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT";

    public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
    public IEnumerable<string> Keys => this.Select(entry => entry.Key);
    public IEnumerable<string> Values => this.Select(entry => entry.Value);
    public int Count => this.Count();
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
    {
        value = names.Contains(key) && Environment.GetEnvironmentVariable(key) is { Length: > 0 } set ? set : null;
        return value is not null;
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (var name in names)
            if (TryGetValue(name, out var value)) yield return new(name, value);
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}