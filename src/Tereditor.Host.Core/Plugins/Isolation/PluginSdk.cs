namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>
/// Where a person's plugin project finds the plugin SDK on this computer: <c>Tereditor.Plugin.props</c>, which references the
/// assemblies beside it. The runner's folder is the SDK, so nothing is packaged twice.
/// </summary>
public static class PluginSdk
{
    internal const string Props = "Tereditor.Plugin.props";

    /// <summary>What the props reference, with the API's documentation for an editor, and no more of the runner's folder.</summary>
    internal static readonly string[] References = ["Tereditor.Plugins.*.dll", "Tereditor.Plugins.*.xml", "Avalonia*.dll", "SkiaSharp.dll"];

    /// <summary>
    /// The path a project imports, or null when this program has none. An AppImage is mounted at another path on each start and
    /// only while it runs, so its SDK is first copied to <paramref name="stateDirectory"/>/plugin-sdk, or updated there. It reads and
    /// writes files: call it off the UI thread.
    /// </summary>
    public static string? Find(string stateDirectory) =>
        Find(PluginRunnerLocation.Runner(), stateDirectory, Environment.GetEnvironmentVariable("APPDIR"));

    internal static string? Find(string runner, string stateDirectory, string? appDirectory)
    {
        var folder = Path.GetDirectoryName(runner)!;
        var props = Path.Combine(folder, Props);
        if (!File.Exists(props)) return null;
        if (!Mounted(folder, appDirectory)) return props;
        var copy = Path.Combine(stateDirectory, "plugin-sdk");
        Mirror(folder, copy);
        return Path.Combine(copy, Props);
    }

    // The AppImage runtime sets APPDIR to its mount, and programs started from the app inherit it, so the runner must be in there.
    // The mount's own name is unique; the path to it may go through a symbolic link that AppRun resolved, so only the name is compared.
    private static bool Mounted(string folder, string? appDirectory) => appDirectory is { Length: > 0 } &&
        Path.GetFileName(Path.TrimEndingDirectorySeparator(appDirectory)) is { Length: > 0 } mount && folder.Split('/').Contains(mount);

    // Each file is replaced whole, so a build that reads the folder meanwhile, or a second tereditor, sees no half-written one.
    private static void Mirror(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in References.Append(Props).SelectMany(pattern => Directory.EnumerateFiles(source, pattern)))
        {
            var name = Path.GetFileName(file);
            wanted.Add(name);
            var target = Path.Combine(destination, name);
            var bytes = File.ReadAllBytes(file);
            // Every file in an image can carry the same date, so the content decides.
            if (File.Exists(target) && new FileInfo(target).Length == bytes.Length && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
            var partial = Path.Combine(destination, "." + name + "." + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllBytes(partial, bytes);
                File.Move(partial, target, overwrite: true);
            }
            finally { File.Delete(partial); }
        }
        foreach (var old in References.SelectMany(pattern => Directory.EnumerateFiles(destination, pattern)).Where(file => !wanted.Contains(Path.GetFileName(file)))) File.Delete(old);
    }
}