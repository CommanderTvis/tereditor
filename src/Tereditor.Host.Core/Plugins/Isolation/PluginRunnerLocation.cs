using System.Diagnostics.CodeAnalysis;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>
/// Where a shipping host finds the plugin runner and the .NET runtime it starts on (Developer Mode, website/docs/content/plugins.xml). The
/// runner is a framework-dependent JIT program, staged as <c>plugin-runner/</c> beside the host's own files; the host
/// itself may be NativeAOT, so the runtime is looked for rather than taken from this process.
/// </summary>
public static class PluginRunnerLocation
{
    /// <summary>Names the runner executable instead of the staged one.</summary>
    public const string RunnerVariable = "TEREDITOR_PLUGIN_RUNNER";

    /// <summary>The seam every shipping composition sets: external plugins run when Developer Mode is on, with no sandbox.</summary>
    public static PluginIsolation Seam() => new()
    {
        Runner = Runner(),
        // A plugin the user trusts finds the tools they installed: the runner keeps the host's PATH, read at each start, so a
        // runner started after the host resolved the login shell's PATH gets that one.
        RunnerEnvironment = new LivePath(),
        RequireSandbox = false,
        DotnetRoot = FindDotnetRoot,
    };

    /// <summary>
    /// The runner executable: <see cref="RunnerVariable"/>, else <c>plugin-runner/</c> under this program's directory, or
    /// beside the app bundle when this program runs from one (a macOS bundle keeps the runner out of its signature).
    /// Only the path is worked out here; whether it exists is asked off the UI thread.
    /// </summary>
    public static string Runner()
    {
        if (Environment.GetEnvironmentVariable(RunnerVariable) is { Length: > 0 } named) return named;
        var directory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var program = OperatingSystem.IsWindows() ? "Tereditor.PluginRunner.exe" : "Tereditor.PluginRunner";
        if (OperatingSystem.IsMacOS() && directory.EndsWith(".app/Contents/MacOS", StringComparison.Ordinal))
            return Path.GetFullPath(Path.Combine(directory, "..", "..", "..", "plugin-runner", program));
        return Path.Combine(directory, "plugin-runner", program);
    }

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

/// <summary>The host's <c>PATH</c> as it is when read, as a one-entry environment; empty while there is none.</summary>
internal sealed class LivePath : IReadOnlyDictionary<string, string>
{
    private static string? Current => Environment.GetEnvironmentVariable("PATH") is { Length: > 0 } path ? path : null;

    public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
    public IEnumerable<string> Keys => this.Select(entry => entry.Key);
    public IEnumerable<string> Values => this.Select(entry => entry.Value);
    public int Count => Current is null ? 0 : 1;
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
    {
        value = key == "PATH" ? Current : null;
        return value is not null;
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        if (Current is { } path) yield return new("PATH", path);
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}