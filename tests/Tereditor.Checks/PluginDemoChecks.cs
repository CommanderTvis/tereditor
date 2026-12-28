using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI;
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
            "# Plugin demo\n\nA throwaway workspace. The Stress test panel is open on the right; Hello opens there too. Press the buttons; Settings › Plugins shows each plugin's state, Restart and Log.\n");
        var state = new ProfileStore(profile).OpenState();
        // No plugin runtime runs here to read the manifests, so the user's answer to their permissions is written as they ask.
        state.PluginGrantSource = (id, agreed) => new(Path.Combine(plugins, id), agreed);
        var changed = state.ChangeAsync([HostStateChange.Setting("developer-mode", "true"), HostStateChange.PluginPaths([plugins]),
            HostStateChange.GrantPlugin("hello", [PluginPermissions.Agents]), .. Samples.Select(sample => HostStateChange.PluginEnabled(sample, true))]).AsTask();
        changed.GetAwaiter().GetResult();
        // The Stress test panel is open on the right side from the first start, so its Misbehave buttons show at once. Not on
        // the left: a unified-chrome window (macOS, Windows) keeps Projects alone there and moves any other tool to the end of
        // the right pane, behind Files.
        var profileStore = new ProfileStore(profile);
        var layout = new Tereditor.UI.Docking.LayoutSession();
        layout.SetExtraTools([new(StressTool, "Stress test", PluginIcons.Glyph(StressIcon), "right")]);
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
        // A Mac's window (unified chrome, controls at the left) first, as the user sees it; then the dock's own left column.
        foreach (var unified in new[] { true, false })
        {
            UnifiedChrome.Override = unified;
            UnifiedChrome.ControlsAtLeftOverride = unified ? true : null;
            try { RunIn(Path.Combine(root, unified ? "plugin-demo-unified" : "plugin-demo"), runner, unified ? "a unified-chrome window" : "a window with the dock's left column"); }
            finally { UnifiedChrome.Override = false; UnifiedChrome.ControlsAtLeftOverride = null; }
        }
        Console.WriteLine("PASS plugin demo: a demo profile made in a throwaway folder starts with Developer Mode on and the stress and hello samples running in their own processes; at 1512x949 the Stress test panel shows its Misbehave buttons at once, with unified chrome and without");
    }

    private static void RunIn(string folder, PluginChannelChecks.RunnerLaunch runner, string kind)
    {
        Seed(folder);
        var (profile, _, workspace) = Folders(folder);
        // The checks compare the panels with the plugin's own render, which a runner answers only with diagnostics on.
        var seam = PluginIsolatedUIChecks.Seam(runner);
        seam = seam with { RunnerEnvironment = new Dictionary<string, string>(seam.RunnerEnvironment) { [Tereditor.Plugins.Isolation.SurfaceProtocol.DiagnosticsVariable] = "1" } };
        // The profile as the seed wrote it, and no Files click: the app opens no tool by itself.
        using var app = new E2eWorkspace(workspace, openFiles: false, profileRoot: profile, isolation: seam, sharedFrames: true, defaultLayout: true);
        // The app's first window on a 1512x949 screen, the size the user sees.
        app.Window.Width = 1512; app.Window.Height = 949;
        E2eWorkspace.Settle(50);
        var loader = app.Workbench.PluginLoader;
        E2eWorkspace.Until(() => Samples.All(loader.Registry.Active.Contains));
        Require(app.Workbench.State.Current.Plugins.Where(entry => Samples.Contains(entry.Id)).All(entry => entry.Status == PluginStatus.Active),
            $"Both samples run on the demo profile as it is ({kind}).");
        Require(PluginIcons.Glyph(StressIcon) != PluginIcons.Glyph("puzzle-2-line"), "The Stress test icon differs from Hello's.");
        // The demo opens the Stress test panel by itself, as the selected tab of a shown, unfolded side pane.
        var layout = app.Window.Layout;
        var pane = layout.State.Groups.FirstOrDefault(group => group.Region != "center" && group.Tools.Any(tab => tab.Id == StressTool));
        Require(pane is not null, $"The Stress test panel is docked at the first start ({kind}).");
        Require(layout.Selected(pane!.Id)?.Id == StressTool,
            $"The Stress test panel is the shown tab of its pane at the first start ({kind}), not one of [{string.Join(", ", layout.Tabs(pane.Id).Select(tab => tab.Id))}] behind {layout.Selected(pane.Id)?.Id}.");
        Require(!pane.Folded && (pane.Region == "left" ? layout.State.LeftVisible : layout.State.RightVisible), $"The Stress test panel's {pane.Region} side is shown and unfolded ({kind}).");
        RemoteSurface? stress = null;
        E2eWorkspace.Until(() => (stress = Surface(app, "Stress test")) is not null);
        var drawn = PluginSurfaceChecks.Settle(stress!, $"the Stress test panel of the demo ({kind})");
        RequireInView(app, stress!, drawn, "StressButtons", kind);
        RequireInView(app, stress!, drawn, "StressLag", kind);
        // The host lists Stress as disabled until its process runs; the pane waited for it rather than moving on.
        Require(layout.Selected(pane.Id)?.Id == StressTool, $"The Stress test panel's pane stays on it while the plugin starts ({kind}).");
        // Hello is opened here as a user would from its tab.
        layout.RestoreTool("plugin:hello:hello");
        E2eWorkspace.Until(() => Surface(app, "Hello") is not null);
        PluginSurfaceChecks.Settle(Surface(app, "Hello")!, $"the Hello panel of the demo ({kind})");
    }

    private static RemoteSurface? Surface(E2eWorkspace app, string plugin) =>
        app.Window.GetVisualDescendants().OfType<RemoteSurface>().FirstOrDefault(surface => surface.Plugin == plugin && surface.Frames > 0 && surface.Child is null && surface.IsEffectivelyVisible);

    // A named control of the plugin's render is laid out (non-zero size), inside the surface, inside the window, and the
    // window's hit test at its center lands on the surface: nothing covers or clips it.
    private static void RequireInView(E2eWorkspace app, RemoteSurface surface, PluginSurfaceChecks.Shown drawn, string name, string kind)
    {
        var window = app.Window;
        Require(Math.Abs(window.Bounds.Width - 1512) < 1 && Math.Abs(window.Bounds.Height - 949) < 1, $"The demo window is 1512x949, not {window.Bounds.Width:0}x{window.Bounds.Height:0}.");
        Require(drawn.Bounds.TryGetValue(name, out var box) && box[2] > 0 && box[3] > 0, $"{name} is laid out with a size in the Stress test panel ({kind}).");
        Require(box![0] >= 0 && box[1] >= 0 && box[0] + box[2] <= drawn.Width && box[1] + box[3] <= drawn.Height,
            $"{name} ({box[0]:0},{box[1]:0} {box[2]:0}x{box[3]:0}) lies inside the Stress test panel as first drawn ({drawn.Width}x{drawn.Height}, {kind}).");
        // Plugin pixels to the surface's own units.
        var scale = drawn.Width / Math.Max(1, surface.Bounds.Width);
        var topLeft = surface.TranslatePoint(new Point(box[0] / scale, box[1] / scale), window);
        var bottomRight = surface.TranslatePoint(new Point((box[0] + box[2]) / scale, (box[1] + box[3]) / scale), window);
        Require(topLeft is { } a && bottomRight is { } b && a.X >= 0 && a.Y >= 0 && b.X <= window.Bounds.Width + .5 && b.Y <= window.Bounds.Height + .5,
            $"{name} lies inside the 1512x949 window ({kind}): {topLeft} to {bottomRight}.");
        var center = new Point((topLeft!.Value.X + bottomRight!.Value.X) / 2, (topLeft.Value.Y + bottomRight.Value.Y) / 2);
        var hit = window.InputHitTest(center) as Visual;
        Require(hit is not null && (hit == surface || hit.GetVisualAncestors().Contains(surface)),
            $"Nothing covers {name} in the window ({kind}): the hit test at {center} lands on {hit?.GetType().Name ?? "nothing"}.");
    }
}