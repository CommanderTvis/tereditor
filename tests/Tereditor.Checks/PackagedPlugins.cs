using System.Diagnostics;
using System.Text.Json;

using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

/// <summary>
/// The packaged gate's run of a person's own plugin. The shipped host starts windowless as on a computer without .NET, Developer
/// Mode goes on, and the Hello sample, which <c>check:packaged</c> built against the package's plugin SDK
/// (<c>TEREDITOR_PACKAGED_PLUGIN</c>), runs in the shipped runner on the runtime beside it: its host half answers and its UI
/// half draws. Windows runs the standalone host of the zip, which shares the client's runner; macOS and Linux run the app.
/// </summary>
internal static class PackagedPlugins
{
    internal const string PluginVariable = "TEREDITOR_PACKAGED_PLUGIN";
    private const string Id = "hello";

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException("Packaged plugins: " + message); }

    internal static void Run(string root)
    {
        if (Environment.GetEnvironmentVariable(PackagedBinaries.ClientVariable) is not { Length: > 0 } client)
        {
            Console.WriteLine("SKIP packaged plugins: no packaged app (scripts/mise run check:packaged names one)");
            return;
        }
        var plugin = Environment.GetEnvironmentVariable(PluginVariable);
        Require(plugin is { Length: > 0 } && File.Exists(Path.Combine(plugin, PluginManifest.FileName)), $"{PluginVariable} names no built plugin: '{plugin}'.");
        // The checks may stand in the app's folder too, but the shipped files are what counts.
        var (program, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.GetEnvironmentVariable(PackagedBinaries.HostVariable)!, PackagedBinaries.HostExecutable + ".exe"), Array.Empty<string>())
            : (Path.Combine(client, PackagedBinaries.AppExecutable), ["--host-only"]);
        var runner = PluginRunnerLocation.Runner(Path.GetDirectoryName(program)!, null);
        var folder = Path.GetDirectoryName(runner)!;
        Files(runner, folder, client);
        var before = Snapshot(folder);

        root = Path.Combine(root, "packaged-plugins");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        var shipped = Task.Run(() => ShippedHost.StartAsync(program, arguments, workspace, Path.Combine(root, "state"), environment => WithoutDotnet(environment, root))).GetAwaiter().GetResult();
        try
        {
            Task.Run(() => HostHalf(shipped, plugin!, folder)).GetAwaiter().GetResult();
            UIHalf(shipped, root, workspace);
        }
        catch (Exception error) { throw new InvalidOperationException($"{error.Message}\nThe shipped host wrote:\n{shipped.Output}", error); }
        finally { Task.Run(async () => await shipped.DisposeAsync()).GetAwaiter().GetResult(); }
        // An AppImage is read-only, and a changed file would break a macOS bundle's signature.
        Require(Snapshot(folder).SequenceEqual(before), "running a plugin changed the runner's folder.");
    }

    private static void Files(string runner, string folder, string client)
    {
        Require(File.Exists(runner), "the package has no plugin runner at " + runner);
        Require(PluginRunnerLocation.HasRuntime(runner), "the runner's folder has no .NET runtime: " + folder);
        Require(folder.StartsWith(OperatingSystem.IsMacOS() ? Path.GetDirectoryName(client)! : client, StringComparison.Ordinal), "the runner is not the package's own: " + folder);
        Require(PluginSandbox.Unavailable(runner) is null, "the package cannot sandbox plugins: " + PluginSandbox.Unavailable(runner));
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
        var unwanted = files.Select(file => Path.GetRelativePath(folder, file)).Where(name => name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || name.StartsWith("runtimes", StringComparison.Ordinal)
            || Path.GetExtension(name) is ".so" or ".dylib" && Path.GetExtension(name) != (OperatingSystem.IsLinux() ? ".so" : OperatingSystem.IsMacOS() ? ".dylib" : "")).ToArray();
        Require(unwanted.Length == 0, "the runner carries symbols or another platform's files: " + string.Join(", ", unwanted.Take(10)));
        Console.WriteLine($"PASS packaged plugin runner: {files.Length} files, {files.Sum(file => new FileInfo(file).Length) / 1_000_000} MB, with its own .NET runtime, no symbols and no other platform's libraries");
    }

    private static string[] Snapshot(string folder) => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(file => $"{file} {new FileInfo(file).Length} {File.GetLastWriteTimeUtc(file):O}")];

    // DOTNET_ROOT names a folder without .NET, and no folder of PATH has a dotnet. The usual install folders stay on a CI
    // machine, so the check also reads which runtime the plugin's process reports.
    private static void WithoutDotnet(IDictionary<string, string?> environment, string root)
    {
        foreach (var name in environment.Keys.Where(name => name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) && name != LiveEnvironment.InvariantGlobalization).ToArray()) environment.Remove(name);
        var none = Path.Combine(root, "no-dotnet");
        Directory.CreateDirectory(none);
        environment["DOTNET_ROOT"] = none;
        environment.Remove(PluginRunnerLocation.RunnerVariable);
        environment["PATH"] = string.Join(Path.PathSeparator, (environment["PATH"] ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(directory => !File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))));
        if (!OperatingSystem.IsWindows()) environment["HOME"] = none;
        // A plugin that does not start then says in its log what its sandbox allows.
        environment[PluginIsolation.TraceVariable] = "1";
    }

    private static async Task HostHalf(ShippedHost shipped, string plugin, string folder)
    {
        using var state = new RemoteStateAdapter(shipped.Address, ShippedHost.Token);
        using var plugins = new RemotePluginAdapter(shipped.Address, ShippedHost.Token);
        await state.GetHandshakeAsync();
        await state.ChangeAsync([HostStateChange.PluginPaths([plugin])]);
        await Reaches(plugins, PluginStatus.Disabled);
        await state.ChangeAsync([HostStateChange.GrantPlugin(Id, [PluginPermissions.Agents]), HostStateChange.PluginEnabled(Id, true)]);
        await Reaches(plugins, PluginStatus.Refused);
        var clock = Stopwatch.StartNew();
        await state.ChangeAsync([E2eWorkspace.DeveloperMode]);
        await Reaches(plugins, PluginStatus.Active);
        var started = clock.ElapsedMilliseconds;
        var greeting = PluginJson.ToElement(await plugins.CallAsync(new(Id, "greet", JsonDocument.Parse("""{"name":"Ada"}""").RootElement.Clone(), "check")));
        Require(greeting.GetProperty("message").GetString() == "Hello, Ada!", "Hello's method answered " + greeting);
        var line = (await plugins.LogAsync(Id)).FirstOrDefault(entry => entry.Contains(".NET " + Environment.Version.Major + ".", StringComparison.Ordinal)) ?? "";
        var from = line.IndexOf(" from ", StringComparison.Ordinal);
        Require(from > 0 && Path.TrimEndingDirectorySeparator(Path.GetFullPath(line[(from + 6)..].Trim())) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            $"the plugin did not run on the runtime in {folder}. Its log: {string.Join(" | ", await plugins.LogAsync(Id))}");
        Console.WriteLine($"PASS packaged plugin: with no .NET to find, turning Developer Mode on in the shipped host ran the Hello sample in {started} ms on the package's own runtime ({line[(line.IndexOf(".NET", StringComparison.Ordinal))..from]}), built against the package's plugin SDK, and its method answered");
    }

    private static async Task Reaches(RemotePluginAdapter plugins, PluginStatus status)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var entry = (await plugins.ListAsync()).FirstOrDefault(entry => entry.Id == Id);
            if (entry?.Status == status) return;
            if (entry?.Status == PluginStatus.Failed || clock.Elapsed >= PluginChannelChecks.Patience)
                Require(false, $"Hello is {entry?.Status.ToString() ?? "not listed"}, not {status}: {entry?.Reason}. Its log:\n{string.Join('\n', await plugins.LogAsync(Id))}{await SandboxEvidence.Denials()}");
            await Task.Delay(20);
        }
    }

    // The plugin's view is drawn in the runner with Skia and HarfBuzz, whose native libraries only drawing text loads.
    private static void UIHalf(ShippedHost shipped, string root, string workspace)
    {
        using var isolated = new RemoteIsolatedUIHost(shipped.Address, ShippedHost.Token);
        using var app = new E2eWorkspace(shipped.Address, ShippedHost.Token, workspace, Path.Combine(root, "profile"), workspace, isolated: isolated);
        E2eWorkspace.Until(() => app.Window.WorkspaceMounted && app.Workbench.PluginLoader.Registry.Active.Contains(Id));
        app.Window.Layout.RestoreTool("plugin:" + Id + ":hello");
        var view = PluginSurfaceChecks.Surface(app.Window, _ => true);
        var opaque = 0;
        E2eWorkspace.Until(() => (opaque = Opaque(view)) > 500);
        Console.WriteLine($"PASS packaged plugin view: the shipped runner drew Hello's side tool ({opaque} pixels)");
    }

    private static int Opaque(RemoteSurface view)
    {
        var (_, _, pixels) = view.Snapshot();
        var count = 0;
        for (var index = 3; index < pixels.Length; index += 4) if (pixels[index] != 0) count++;
        return count;
    }
}