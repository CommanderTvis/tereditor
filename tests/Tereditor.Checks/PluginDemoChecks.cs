using Avalonia.Controls;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>
/// The demo of external plugins that <c>scripts/mise run plugins:demo</c> starts: a throwaway folder holds a profile with
/// Developer Mode on, the stress and hello samples copied in, their folder added and both turned on, and an empty
/// workspace. <c>--plugin-demo-seed &lt;folder&gt;</c> makes it (the task then starts the app on it); <c>--plugin-demo</c>
/// makes one in the checks' folder and opens a headless workbench on that profile as it is, which must run both samples
/// in their own processes and show their panels without any other change.
/// </summary>
internal static class PluginDemoChecks
{
    private static readonly string[] Samples = ["stress", "hello"];

    internal const string StressTool = "plugin:stress:stress";
    internal const string StressIcon = "error-warning-line";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    /// <summary>The profile, plugin and workspace folders of a demo under <paramref name="folder"/>.</summary>
    internal static (string Profile, string Plugins, string Workspace) Folders(string folder) =>
        (Path.Combine(folder, "profile"), Path.Combine(folder, "plugins"), Path.Combine(folder, "workspace"));

    /// <summary>Makes the demo under <paramref name="folder"/>, which must not hold one yet; the samples come from the checks' build.</summary>
    internal static void Seed(string folder)
    {
        var (profile, plugins, workspace) = Folders(folder);
        Require(!Directory.Exists(profile), $"{profile} already exists; a demo starts from an empty folder.");
        foreach (var sample in Samples)
        {
            var staged = Path.Combine(AppContext.BaseDirectory, "plugin-fixture", sample);
            Require(File.Exists(Path.Combine(staged, PluginManifest.FileName)), "The checks' build stages the sample at " + staged);
            foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(plugins, sample, Path.GetRelativePath(staged, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
        }
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "README.md"),
            "# Plugin demo\n\nA throwaway workspace. The Stress test panel is open on the left; open Hello on the right. Press the buttons; Settings › Plugins shows each plugin's state, Restart and Log.\n");
        var state = new ProfileStore(profile).OpenState();
        var changed = state.ChangeAsync([HostStateChange.Setting("developer-mode", "true"), HostStateChange.PluginPaths([plugins]),
            .. Samples.Select(sample => HostStateChange.PluginEnabled(sample, true))]).AsTask();
        changed.GetAwaiter().GetResult();
        // The Stress test panel is open in the left rail from the first start, so its Misbehave buttons show at once.
        var profileStore = new ProfileStore(profile);
        var layout = new Tereditor.UI.Docking.LayoutSession();
        layout.SetExtraTools([new(StressTool, "Stress test", PluginIcons.Glyph(StressIcon), "left")]);
        layout.RestoreTool(StressTool);
        // A workspace opens on the first tab of a rail pane, so the tool goes first.
        var rail = layout.State.Groups.First(group => group.Tools.Any(tab => tab.Id == StressTool));
        rail.Tools = [.. rail.Tools.Where(tab => tab.Id == StressTool), .. rail.Tools.Where(tab => tab.Id != StressTool)];
        profileStore.Data.Windows[0].Layout = layout.State;
        profileStore.Save();
        profileStore.Flush();
        // The store writes state.json as it changes; reading it back proves the next process sees the demo.
        var reread = new ProfileStore(profile).OpenState().Current;
        Require(reread.Settings.DeveloperMode && reread.PluginPaths.SequenceEqual([plugins]), "The demo profile keeps Developer Mode and the samples' folder.");
    }

    internal static void Run(string root)
    {
        if (PluginChannelChecks.Runner() is not { } runner)
        {
            Console.WriteLine("SKIP plugin demo: these checks run self-contained, and the framework-dependent runner needs a shared .NET runtime");
            return;
        }
        var folder = Path.Combine(root, "plugin-demo");
        Seed(folder);
        var (profile, _, workspace) = Folders(folder);
        // The checks compare the panels with the plugin's own render, which a runner answers only with diagnostics on.
        var seam = PluginIsolatedUIChecks.Seam(runner);
        seam = seam with { RunnerEnvironment = new Dictionary<string, string>(seam.RunnerEnvironment) { [Tereditor.Plugins.Isolation.SurfaceProtocol.DiagnosticsVariable] = "1" } };
        using var app = new E2eWorkspace(workspace, profileRoot: profile, isolation: seam, sharedFrames: true);
        var loader = app.Workbench.PluginLoader;
        E2eWorkspace.Until(() => Samples.All(loader.Registry.Active.Contains));
        Require(app.Workbench.State.Current.Plugins.Where(entry => Samples.Contains(entry.Id)).All(entry => entry.Status == PluginStatus.Active),
            "Both samples run on the demo profile as it is.");
        // The demo opens the Stress test panel by itself; Hello is opened here as a user would from the rail.
        Require(app.Window.Layout.State.Groups.Any(group => group.Region == "left" && group.Tools.Any(tab => tab.Id == StressTool)), "The Stress test panel is open in the left rail at the first start.");
        Require(PluginIcons.Glyph(StressIcon) != PluginIcons.Glyph("puzzle-2-line"), "The Stress test icon differs from Hello's.");
        app.Window.Layout.RestoreTool("plugin:hello:hello");
        foreach (var name in new[] { "Hello", "Stress test" })
        {
            RemoteSurface? shown = null;
            E2eWorkspace.Until(() => (shown = app.Window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == name && surface.Frames > 0 && surface.Child is null)) is not null);
            var drawn = PluginSurfaceChecks.Settle(shown!, $"the {name} panel of the demo");
            if (name == "Stress test")
                Require(drawn.Bounds.TryGetValue("StressLag", out var lag) && lag[1] >= 0 && lag[1] + lag[3] <= drawn.Height && lag[0] + lag[2] <= drawn.Width,
                    "The Misbehave buttons are inside the Stress test panel as first drawn.");
        }
        // The host lists Stress as disabled until its process runs; the rail waits for it rather than moving on to Projects.
        var left = app.Window.Layout.State.Groups.First(group => group.Region == "left" && group.Tools.Any(tab => tab.Id == StressTool));
        Require(app.Window.Layout.Selected(left.Id)?.Id == StressTool, "The left rail stays on the Stress test panel while the plugin starts.");
        Console.WriteLine("PASS plugin demo: a demo profile made in a throwaway folder starts with Developer Mode on and the stress and hello samples running in their own processes, their panels drawn");
    }
}