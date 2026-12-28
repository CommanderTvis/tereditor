using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;

namespace Tereditor.Checks;

/// <summary>
/// Where a host finds the plugin runner (part of <c>--developer-mode</c>): beside a source build, in each package's layout, the
/// one <c>TEREDITOR_PLUGIN_RUNNER</c> names, and none. A runner with its own runtime never asks for an installed one. The plugin
/// SDK is the runner's folder, or a copy of it for an AppImage. Folders with empty files stand in for the packages.
/// </summary>
internal static class PluginRunnerLocationChecks
{
    private static readonly string Program = OperatingSystem.IsWindows() ? "Tereditor.PluginRunner.exe" : "Tereditor.PluginRunner";
    private static readonly string Host = OperatingSystem.IsWindows() ? "hostfxr.dll" : OperatingSystem.IsMacOS() ? "libhostfxr.dylib" : "libhostfxr.so";

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException("Plugin runner location: " + message); }

    internal static void Run(string root)
    {
        string Stage(bool runtime, params string[] parts)
        {
            var folder = Path.Combine([root, .. parts, "plugin-runner"]);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, Program), "");
            // Without its sandbox helper a Linux runner is refused, whatever its runtime is.
            if (OperatingSystem.IsLinux()) File.WriteAllText(Path.Combine(folder, Tereditor.Plugins.Isolation.PluginSandbox.LinuxHelper), "");
            if (runtime) File.WriteAllText(Path.Combine(folder, Host), "");
            return Path.Combine(folder, Program);
        }
        string In(params string[] parts) => Path.Combine([root, .. parts]) + Path.DirectorySeparatorChar;

        var built = Stage(false, "build");
        Require(PluginRunnerLocation.Runner(In("build"), null) == built && !PluginRunnerLocation.HasRuntime(built), "a source build uses the runner beside it, which has no runtime.");
        var flat = Stage(true, "linux");
        Require(PluginRunnerLocation.Runner(In("linux"), "") == flat && PluginRunnerLocation.HasRuntime(flat), "a Linux or Windows app uses the runner beside it, with its runtime.");
        var bundled = Stage(true, "tereditor.app", "Contents", "Resources");
        Stage(false, "tereditor.app", "Contents", "MacOS");
        Require(PluginRunnerLocation.Runner(In("tereditor.app", "Contents", "MacOS"), null) == bundled, "a macOS app uses the runner in its Resources before any other.");
        var client = Stage(true, "windows", "client");
        Directory.CreateDirectory(In("windows", "host"));
        Require(PluginRunnerLocation.Runner(In("windows", "host"), null) == client, "the standalone host in the Windows zip uses the client's runner.");
        var own = Stage(false, "windows", "host");
        Require(PluginRunnerLocation.Runner(In("windows", "host"), null) == own, "a host with a runner beside it uses that one.");
        Require(PluginRunnerLocation.Runner(In("linux"), built) == built, "TEREDITOR_PLUGIN_RUNNER wins over the app's own runner.");
        var missing = PluginRunnerLocation.Runner(In("empty"), null);
        Require(missing == Path.Combine(root, "empty", "plugin-runner", Program), "without a runner the answer is where it should have been: " + missing);

        var manifest = new PluginManifest("location", "Location", "puzzle-2-line", "1.0.0", 3, 1) { Host = "Location.dll" };
        var asked = 0;
        PluginIsolation Seam(string runner, string? dotnet) => new() { Runner = runner, DotnetRoot = () => { asked++; return dotnet; } };
        Require(Seam(flat, null).Refusal(manifest) is null && Seam(flat, "/somewhere").Runtime() is null && asked == 0, "a runner with its own runtime runs without an installed .NET, and none is looked for.");
        Require(Seam(built, "/somewhere") is var source && source.Refusal(manifest) is null && source.Runtime() == "/somewhere", "a source build's runner gets the installed .NET that was found.");
        Require(Seam(built, null).Refusal(manifest)!.Contains($".NET {Environment.Version.Major} runtime, which was not found", StringComparison.Ordinal), "a source build's runner without an installed .NET says so.");
        Require(Seam(missing, null).Refusal(manifest) is { } none && none.Contains("Install tereditor again", StringComparison.Ordinal), "a missing runner says what to do: " + Seam(missing, null).Refusal(manifest));
        var saved = Environment.GetEnvironmentVariable(PluginRunnerLocation.RunnerVariable);
        Environment.SetEnvironmentVariable(PluginRunnerLocation.RunnerVariable, missing);
        try
        {
            Require(PluginRunnerLocation.Seam().Refusal(manifest) is { } wrong && wrong.StartsWith($"TEREDITOR_PLUGIN_RUNNER names {missing}, which does not exist.", StringComparison.Ordinal),
                "a TEREDITOR_PLUGIN_RUNNER that names nothing says which variable to correct.");
        }
        finally { Environment.SetEnvironmentVariable(PluginRunnerLocation.RunnerVariable, saved); }
        var environment = new LiveEnvironment("PATH", LiveEnvironment.InvariantGlobalization);
        var invariant = Environment.GetEnvironmentVariable(LiveEnvironment.InvariantGlobalization);
        try
        {
            Environment.SetEnvironmentVariable(LiveEnvironment.InvariantGlobalization, null);
            Require(environment.Select(entry => entry.Key).SequenceEqual(["PATH"]), "the runner gets the host's PATH.");
            Environment.SetEnvironmentVariable(LiveEnvironment.InvariantGlobalization, "1");
            Require(environment.Count == 2 && PluginRunnerLocation.Seam().RunnerEnvironment[LiveEnvironment.InvariantGlobalization] == "1",
                "on a Linux without ICU the runner starts in invariant mode, as the app does.");
        }
        finally { Environment.SetEnvironmentVariable(LiveEnvironment.InvariantGlobalization, invariant); }
        Console.WriteLine("PASS plugin runner location: beside a source build, in the macOS, Linux and Windows package layouts and by TEREDITOR_PLUGIN_RUNNER; a runner with its own runtime never looks for an installed .NET; a missing runner, runtime or named file says what to do");

        Sdk(root, missing);
    }

    private static void Sdk(string root, string missing)
    {
        var staged = PluginRunnerLocation.Runner(AppContext.BaseDirectory, null);
        var folder = Path.GetDirectoryName(staged)!;
        var state = Path.Combine(root, "state");
        Require(PluginSdk.Find(missing, state, null) is null, "without a runner there is no plugin SDK.");
        Require(PluginSdk.Find(staged, state, null) == Path.Combine(folder, "Tereditor.Plugin.props") && File.Exists(Path.Combine(folder, "Tereditor.Plugin.props")), "the plugin SDK is the props in the runner's folder.");
        Require(PluginSdk.Find(staged, state, Path.Combine(root, "another-image")) == Path.Combine(folder, "Tereditor.Plugin.props") && !Directory.Exists(state),
            "a tereditor started from an AppImage's terminal keeps its own SDK path.");

        // An image's mount goes away with the app, so the SDK is copied out, updated when the image changes, and holds what the props reference.
        var mount = Path.Combine(root, ".mount_tereABC");
        var image = Path.Combine(mount, "usr", "lib", "tereditor", "plugin-runner");
        Directory.CreateDirectory(image);
        var references = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(folder, "Tereditor.Plugin.props")), "<Reference Include=\"([^\"]+)\"").Groups[1].Value
            .Split(';').Select(reference => reference.Replace("$(TereditorRunnerDirectory)", "", StringComparison.Ordinal)).ToArray();
        Require(references.Length > 5, "the props reference the runner's assemblies: " + string.Join(", ", references));
        foreach (var file in references.SelectMany(pattern => Directory.EnumerateFiles(folder, pattern)).Append(Path.Combine(folder, "Tereditor.Plugin.props")).Append(staged)) File.Copy(file, Path.Combine(image, Path.GetFileName(file)));
        var copied = PluginSdk.Find(Path.Combine(image, Program), state, mount)!;
        var copy = Path.GetDirectoryName(copied)!;
        Require(copied == Path.Combine(state, "plugin-sdk", "Tereditor.Plugin.props") && references.All(pattern => Directory.EnumerateFiles(copy, pattern).Any()), "an AppImage's SDK is copied to a path that stays, with every assembly its props reference.");
        Require(!File.Exists(Path.Combine(copy, Program)), "the copy holds the SDK, not the runner.");
        File.WriteAllText(Path.Combine(image, "Tereditor.Plugins.Api.dll"), "newer");
        File.Move(Path.Combine(image, "Avalonia.Skia.dll"), Path.Combine(image, "Avalonia.Renamed.dll"));
        PluginSdk.Find(Path.Combine(image, Program), state, mount);
        Require(File.ReadAllText(Path.Combine(copy, "Tereditor.Plugins.Api.dll")) == "newer" && File.Exists(Path.Combine(copy, "Avalonia.Renamed.dll")) && !File.Exists(Path.Combine(copy, "Avalonia.Skia.dll")) &&
            Directory.GetFiles(copy).Length == Directory.GetFiles(image).Length - 1, "an updated AppImage updates the copy and leaves nothing old or unfinished in it.");
        Console.WriteLine("PASS plugin SDK location: the props in the runner's folder, or a copy in the state directory for an AppImage, updated with it");
    }
}