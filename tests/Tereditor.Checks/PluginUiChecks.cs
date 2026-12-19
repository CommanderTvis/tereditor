using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.Checks;

// The app's plugin runtime: the registry's rules on constructed rosters, the dependency walks Settings › Plugins
// uses, the loader and context against builtin modules on a stand-in host, and the fixture plugin composed as a
// check-only builtin and driven end to end through the real host, in process and remote, beside external plugins
// that are listed and refused. Translates the fork's registry, loader, context and PluginsSettings tests and its
// external-plugin end-to-end spec.
internal static partial class PluginUiChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        Require(PluginApi.Generation == 3, "PluginApi.Generation changed; bump it deliberately and update this pin.");
        RegistryRules();
        DependencyWalks();
        Icons();
        SwitchChecks.Run();
        Loader(Path.Combine(root, "plugin-loader"));
        Fixture(Path.Combine(root, "plugin-fixture-local"), remote: false);
        Fixture(Path.Combine(root, "plugin-fixture-remote"), remote: true);
        Console.WriteLine("PASS plugin UI runtime, Settings › Plugins and the fixture plugin through the in-process and a remote host");
    }

    private static PluginRosterEntry Entry(string id, PluginStatus status, params string[] dependsOn) =>
        new(id, id, "puzzle", "0.0.0", 1, PluginOrigin.Builtin, status) { DependsOn = dependsOn };

    private static PluginRosterEntry WithTools(PluginRosterEntry entry, params string[] tools) => entry with
    {
        Contributes = new() { SideTools = [.. tools.Select(tool => new PluginSideToolContribution(tool, tool.ToUpperInvariant(), "puzzle-2-line", PluginToolSide.Right))] }
    };

    private static PluginRosterEntry WithViewer(PluginRosterEntry entry, params string[] extensions) => entry with
    {
        Contributes = new() { FileViewers = [new() { Extensions = extensions }] }
    };

    private static void RegistryRules()
    {
        // selectToolCatalog: roster order, dormant unless the plugin is active and its row says so.
        var registry = new PluginRegistry();
        registry.SetRoster([WithTools(Entry("b", PluginStatus.Active), "two"), WithTools(Entry("a", PluginStatus.Disabled), "one")]);
        Require(registry.ToolCatalog.Select(tool => tool.Id).SequenceEqual(["plugin:b:two", "plugin:a:one"]), "The tool catalog must follow roster order.");
        Require(registry.ToolCatalog.All(tool => tool.Dormant), "A tool is dormant until its plugin activates.");
        registry.SetActive("b", true);
        Require(!registry.Tool("plugin:b:two")!.Dormant && registry.Tool("plugin:a:one")!.Dormant, "Only an active plugin's tool is live.");
        registry.RegisterManifest(new PluginManifest("c", "C", "puzzle", "1", PluginApi.Generation, 1)
        { Contributes = new() { SideTools = [new("three", "Three", "puzzle", PluginToolSide.Left)] } });
        Require(registry.Tool("plugin:c:three") is { Dormant: true, DefaultSide: PluginToolSide.Left, Label: "Three" },
            "A builtin manifest's tool is known before any roster lists it, so a persisted tab renders its placeholder.");

        // selectSideTool finds the registered control for a tool id.
        var board = new SideToolRegistration("two", _ => new Border());
        registry.AddSideTool("b", board);
        Require(ReferenceEquals(registry.SideTool("plugin:b:two"), board) && registry.SideTool("plugin:a:one") is null, "SideTool must find the registered control.");

        // selectFileViewer: registration order, the manifest's declared extensions when no predicate is given.
        var viewers = new PluginRegistry();
        viewers.SetRoster([WithViewer(Entry("first", PluginStatus.Active), "csv"), WithViewer(Entry("second", PluginStatus.Active), "csv", "tsv")]);
        var first = new FileViewerRegistration(_ => new Border());
        var second = new FileViewerRegistration(_ => new Border());
        viewers.AddFileViewer("first", first, PluginFileRead.Text);
        viewers.AddFileViewer("second", second, PluginFileRead.None);
        Require(ReferenceEquals(viewers.FileViewer("data/table.csv")?.Registration, first), "The first eligible viewer in registration order wins.");
        Require(viewers.FileViewer("data/table.tsv") is { PluginId: "second", Read: PluginFileRead.None }, "A declared extension makes a viewer eligible.");
        Require(viewers.FileViewer("notes.txt") is null, "An undeclared extension has no viewer.");
        // An explicit predicate is preferred over the declaration.
        var picky = new FileViewerRegistration(_ => new Border()) { Matches = path => path.EndsWith("special.csv", StringComparison.Ordinal) };
        var ordered = new PluginRegistry();
        ordered.SetRoster(viewers.Roster);
        ordered.AddFileViewer("second", picky, PluginFileRead.Text);
        ordered.AddFileViewer("first", first, PluginFileRead.Text);
        Require(ReferenceEquals(ordered.FileViewer("special.csv")?.Registration, picky) && ReferenceEquals(ordered.FileViewer("plain.csv")?.Registration, first),
            "A predicate decides its own eligibility; the next eligible registration takes what it declines.");

        // Referential stability: a write replaces only the tables it touches, and names them once.
        var tables = new List<PluginTables>();
        registry.Changed += tables.Add;
        var sideTools = registry.SideTools;
        var launchers = registry.LauncherList;
        registry.AddLauncher("b", new AgentLauncher("agent", "Agent", "terminal-line", _ => "agent", () => new(true)));
        Require(ReferenceEquals(registry.SideTools, sideTools) && !ReferenceEquals(registry.LauncherList, launchers) && registry.LauncherList.Count == 1,
            "Only the written table's list may change.");
        Require(tables.SequenceEqual([PluginTables.Launchers]), "A write raises one change naming its tables.");

        // removePlugin drops every row tagged with that id, across every table, in one write.
        registry.AddSettingsSection("b", new("B", "puzzle", () => new Border()));
        registry.AddCompanion("b", new("note", "Note", "puzzle", _ => true, _ => new Border()));
        registry.AddTabDecorator("b", _ => null);
        registry.AddWorkspaceAction("b", new WorkspaceScopedActionRegistration("go", (_, _) => new Border()));
        registry.AddProjectAction("b", new ProjectScopedActionRegistration("go", _ => new Border()));
        registry.AddTerminalAccessory("b", new(_ => new Border()));
        registry.AddFileIconSlot("b", (_, _) => "file-line");
        registry.AddDocumentLinkSlot("b", (_, _) => null);
        registry.AddFileViewer("b", first, PluginFileRead.Text);
        registry.AddHeaderItem("b", new(() => new Border()));
        Require(registry.ActiveHeaderItems().Single().PluginId == "b", "An active plugin's header item is shown.");
        registry.AddHeaderItem("c", new(() => new Border()));
        Require(registry.ActiveHeaderItems().Count == 1, "An inactive plugin's header item is not.");
        registry.AddSettingsSection("a", new("A", "puzzle", () => new Border()));
        tables.Clear();
        registry.RemovePlugin("b");
        Require(tables.Count == 1, "RemovePlugin must be one write.");
        Require(registry.SideTools.Count == 0 && registry.Companions.Count == 0 && registry.FileViewers.Count == 0 && registry.TabDecorators.Count == 0 &&
            registry.Launchers.Count == 0 && registry.LauncherList.Count == 0 && registry.WorkspaceActions.Count == 0 && registry.ProjectActions.Count == 0 &&
            registry.TerminalAccessories.Count == 0 && registry.FileIconSlots.Count == 0 && registry.DocumentLinkSlots.Count == 0 && registry.HeaderItems.All(row => row.PluginId != "b") && !registry.Active.Contains("b"),
            "RemovePlugin must drop every row of the plugin.");
        Require(registry.SettingsSections.Count == 1 && registry.SettingsSections[0].PluginId == "a", "RemovePlugin must keep other plugins' rows.");
        Require(registry.Tool("plugin:b:two")!.Dormant, "A removed plugin's tool stays in the catalog, dormant.");

        // A throwing predicate answers nothing instead of breaking the reader.
        registry.AddFileIconSlot("a", (_, _) => throw new InvalidOperationException("broken"));
        registry.AddFileIconSlot("c", (path, _) => path.EndsWith(".x", StringComparison.Ordinal) ? "file-line" : null);
        Require(registry.FileIcon("y.x", FileIconKind.File) is ("c", "file-line"), "A throwing slot must fall through to the next resolver.");
        Console.WriteLine("PASS plugin registry tables, catalog, viewer order, stability and removal");
    }

    private static void DependencyWalks()
    {
        Require(PluginRegistry.ToEnable("blueprint", [Entry("blueprint", PluginStatus.Disabled, "spec-dialect"), Entry("spec-dialect", PluginStatus.Active)]).Count == 0,
            "Nothing to enable alongside when every dependency is on.");
        Require(PluginRegistry.ToEnable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Disabled, "a"), Entry("a", PluginStatus.Disabled)])
            .Order().SequenceEqual(["a", "b"]), "Disabled dependencies are listed transitively.");
        Require(PluginRegistry.ActiveDependents("spec-dialect", [Entry("spec-dialect", PluginStatus.Active), Entry("blueprint", PluginStatus.Active, "spec-dialect"),
            Entry("claude-code", PluginStatus.Disabled)]).SequenceEqual(["blueprint"]), "Enabled dependents are listed transitively.");
        Require(PluginRegistry.ActiveDependents("spec-dialect", [Entry("spec-dialect", PluginStatus.Active), Entry("blueprint", PluginStatus.Disabled, "spec-dialect")]).Count == 0,
            "A dependent that is itself disabled is not listed.");
        Require(PluginRegistry.ToEnable("blueprint", [Entry("blueprint", PluginStatus.Disabled, "spec-dialect"), Entry("spec-dialect", PluginStatus.Disabled)]).SequenceEqual(["spec-dialect"]),
            "Enabling Blueprint on a fresh profile, where Specs is off by default, brings Specs along.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Disabled, "a")]) == ("a", "is not installed"),
            "A missing dependency deep in the chain blocks the enable.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Failed)]) == ("b", "failed to load"),
            "A failed dependency blocks the enable.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Refused) with { Reason = "not available here" }]) == ("b", "is unavailable (not available here)"),
            "A refused dependency blocks the enable with its reason.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Refused, "a") with { Reason = "depends on a, which is off" },
            Entry("a", PluginStatus.Disabled)]) is null, "A dependency refused only because its own dependency is off does not block: the chain's enable fixes it.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Refused, "a") with { Reason = "depends on a, which is failed" },
            Entry("a", PluginStatus.Failed)]) == ("a", "failed to load"), "A refusal caused deeper names the deeper cause.");
        Require(PluginRegistry.Unavailable("c", [Entry("c", PluginStatus.Disabled, "b"), Entry("b", PluginStatus.Disabled, "a"), Entry("a", PluginStatus.Active)]) is null,
            "Dependencies that are off or on do not block.");
        Console.WriteLine("PASS Settings › Plugins dependency enable and disable walks");
    }

    private static void Icons()
    {
        Require(PluginIcons.Glyph("puzzle-2-line") == "puzzle" && PluginIcons.Glyph("terminal-box-line") == "terminal" && PluginIcons.Glyph("no-such-icon") == PluginIcons.Fallback,
            "Remix names map to bundled glyphs and anything else to the puzzle glyph.");
        Require(PluginIcons.Resolve("asset:logo.svg", Entry("bare", PluginStatus.Active)) is Border,
            "An asset icon on a plugin that declares no assets falls back to a glyph.");
        Console.WriteLine("PASS plugin icon resolution and fallbacks");
    }

    private sealed class Probe : PluginUIModule
    {
        internal IPluginUIContext? Context;
        internal int Disposed;
        internal Action<IPluginUIContext>? During;
        public override PluginDisposer? Activate(IPluginUIContext context)
        {
            Context = context;
            context.SideTool(new("panel", _ => new Border { Name = "ProbePanel" }));
            During?.Invoke(context);
            return () => Disposed++;
        }
    }

    private sealed record Scope(string Workspace);
    private sealed record Count(string Workspace, int Value);

    [JsonSerializable(typeof(Scope))]
    [JsonSerializable(typeof(Count[]))]
    [JsonSerializable(typeof(IReadOnlyList<Count>))]
    private sealed partial class PluginUiJson : JsonSerializerContext;

    /// <summary>
    /// What a state channel's handler sees when a newer push (2) arrives while the older snapshot (1) is still being read; the
    /// <c>--threading-races</c> case <c>stale-channel-snapshot</c>.
    /// </summary>
    internal static int[] PushDuringSnapshot(string root)
    {
        PluginJson.Register(PluginUiJson.Default);
        Directory.CreateDirectory(root);
        var profile = new ProfileStore(root + "-profile");
        var store = profile.OpenState();
        var probe = new Probe();
        var manifest = new PluginManifest("probe", "probe", "puzzle", "1", PluginApi.Generation, 1)
        { Contributes = new() { SideTools = [new("panel", "Panel", "puzzle", PluginToolSide.Right)] } };
        var entry = new PluginRosterEntry("probe", "Probe", "puzzle", "1", 1, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Contributes = manifest.Contributes,
            Channels = new Dictionary<string, PluginRosterChannel> { ["count"] = new(PluginChannelKind.State, "count", ["workspace"]) }
        };
        var host = new FakePluginHost(new LocalStateAdapter(store), store.Current, entry);
        var state = new SharedState(host, profile.Data.Preferences);
        using var workbench = new Workbench(profile, state, E2eTerminals.Plain, false, null, host);
        var loader = new PluginLoader(workbench, [(manifest, () => probe)]);
        loader.Start();
        _ = state.ChangeAsync(HostStateChange.PluginEnabled("probe", true));
        E2eWorkspace.Until(() => probe.Context is not null && loader.Idle.IsCompleted);

        var snapshot = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Replies["count"] = snapshot.Task;
        var seen = new List<int>();
        using (probe.Context!.Subscribe(PluginChannel<Count>.State("count", new PluginMethod<Scope, Count>("count"), "workspace"),
            count => seen.Add(count.Value), new Scope("/w1")))
        {
            E2eWorkspace.Until(() => host.Calls.Any(call => call.Method == "count") && host.Subscriptions == 1);
            var taken = host.Taken;
            host.Push("probe", "count", new Count("/w1", 2));
            E2eWorkspace.Until(() => host.Taken > taken);
            snapshot.SetResult(new Count("/w1", 1));
            E2eWorkspace.Until(() => seen.Count == 2);
        }
        loader.Stop();
        return [.. seen];
    }

    private static void Loader(string root)
    {
        PluginJson.Register(PluginUiJson.Default);
        Directory.CreateDirectory(root);
        var profile = new ProfileStore(root + "-profile");
        var store = profile.OpenState();
        var probe = new Probe();
        var mismatched = new Probe();
        var broken = new Probe { During = _ => throw new InvalidOperationException("boom") };
        PluginManifest Manifest(string id, int wire) => new(id, id, "puzzle", "1", PluginApi.Generation, wire)
        { Contributes = new() { SideTools = [new("panel", "Panel", "puzzle", PluginToolSide.Right)] } };
        var probeEntry = new PluginRosterEntry("probe", "Probe", "puzzle", "1", 1, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Contributes = Manifest("probe", 1).Contributes,
            Channels = new Dictionary<string, PluginRosterChannel>
            {
                ["count"] = new(PluginChannelKind.State, "count", ["workspace"]),
                ["rows"] = new(PluginChannelKind.State, "rows", ["workspace"])
            }
        };
        var host = new FakePluginHost(new LocalStateAdapter(store), store.Current, probeEntry,
            new("mismatched", "Mismatched", "puzzle", "1", 2, PluginOrigin.Builtin, PluginStatus.Disabled),
            new("broken", "Broken", "puzzle", "1", 1, PluginOrigin.Builtin, PluginStatus.Disabled));
        var state = new SharedState(host, profile.Data.Preferences);
        using var workbench = new Workbench(profile, state, E2eTerminals.Plain, false, null, host);
        var loader = new PluginLoader(workbench, [(Manifest("probe", 1), () => probe), (Manifest("mismatched", 1), () => mismatched), (Manifest("broken", 1), () => broken)]);
        loader.Start();
        void Settle() { E2eWorkspace.Until(() => loader.Idle.IsCompleted); E2eWorkspace.Settle(50); E2eWorkspace.Until(() => loader.Idle.IsCompleted); }
        Settle();
        Require(loader.Registry.Tool("plugin:probe:panel") is { Dormant: true } && probe.Context is null, "A disabled builtin stays unloaded, its tool dormant.");

        _ = state.ChangeAsync(HostStateChange.PluginEnabled("probe", true), HostStateChange.PluginEnabled("mismatched", true), HostStateChange.PluginEnabled("broken", true));
        E2eWorkspace.Until(() => loader.Registry.Active.Contains("probe"));
        Settle();
        Require(loader.Registry.Tool("plugin:probe:panel") is { Dormant: false } && loader.Registry.SideTool("plugin:probe:panel") is not null,
            "Mounting an active roster entry registers its contributions and marks it active.");
        Require(mismatched.Context is null && !loader.Registry.Active.Contains("mismatched"),
            "A builtin whose wire version differs from the host's stays dormant without loading.");
        Require(!loader.Registry.Active.Contains("broken") && loader.Registry.SideTools.All(row => row.PluginId != "broken"),
            "A throwing activation stays dormant and leaves no rows behind.");

        var context = probe.Context!;
        var refused = false;
        try { context.SideTool(new("late", _ => new Border())); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "Registering a contribution outside Activate must be refused.");

        // watchHost fires on a real change to the selection, never for the initial value or an unrelated write.
        var seen = new List<(int, int)>();
        var watch = context.WatchHost(projection => projection.AppSettings.PluginPaths.Count, (next, previous) => seen.Add((next, previous)));
        _ = state.ChangeAsync(HostStateChange.Setting("theme", "light"));
        E2eWorkspace.Settle(100);
        Require(seen.Count == 0, "WatchHost must not fire for an unrelated write.");
        _ = state.ChangeAsync(HostStateChange.PluginPaths(["/plugins/extra"]));
        E2eWorkspace.Until(() => seen.Count == 1);
        Require(seen[0] == (1, 0), "WatchHost reports the new and previous selection.");
        watch.Dispose();
        _ = state.ChangeAsync(HostStateChange.PluginPaths([]));
        E2eWorkspace.Settle(100);
        Require(seen.Count == 1, "A disposed WatchHost stops.");

        // A state channel reads its snapshot with the scope as params, then streams; a push for another key is dropped.
        var counts = new List<int>();
        var subscription = context.Subscribe(PluginChannel<Count>.State("count", new PluginMethod<Scope, Count>("count"), "workspace"),
            count => counts.Add(count.Value), new Scope("/w1"));
        E2eWorkspace.Until(() => host.Calls.Any(call => call.PluginId == "probe" && call.Method == "count") && host.Subscriptions > 0);
        var snapshot = host.Calls.Last(call => call.Method == "count");
        Require(JsonSerializer.SerializeToElement(snapshot.Params, PluginJson.Options).GetProperty("workspace").GetString() == "/w1" && snapshot.ClientKey == loader.ClientKey,
            "The snapshot is requested with the scope as params and this app's client key.");
        host.Push("probe", "count", new Count("/w2", 7));
        host.Push("probe", "count", new Count("/w1", 3));
        E2eWorkspace.Until(() => counts.Contains(3));
        Require(!counts.Contains(7), "A push whose key fields differ from the scope must be dropped.");
        subscription.Dispose();
        E2eWorkspace.Until(() => host.Subscriptions == 0);

        foreach (var remoteShape in new[] { false, true })
        {
            Count[] rows = [new("/w1", 11), new("/w1", 12), new("/w2", 99)];
            host.Replies["rows"] = remoteShape ? JsonSerializer.SerializeToElement(rows, PluginJson.Options) : rows;
            var hydrated = new List<int>();
            var channel = PluginChannel<Count>.State("rows", new PluginMethod<Scope, IReadOnlyList<Count>>("rows"), "workspace");
            using (context.Subscribe(channel, row => hydrated.Add(row.Value), new Scope("/w1")))
            {
                E2eWorkspace.Until(() => hydrated.Count == 2);
                Require(hydrated.SequenceEqual([11, 12]), "Local and serialized list snapshots hydrate matching rows in order.");
            }
            E2eWorkspace.Until(() => host.Subscriptions == 0);
            var calls = host.Calls.Count;
            using (context.Subscribe(channel, _ => { }))
            {
                E2eWorkspace.Until(() => host.Subscriptions == 1);
                E2eWorkspace.Settle(50);
                Require(host.Calls.Count == calls, "An unscoped keyed subscriber streams without requesting an invalid snapshot.");
            }
            E2eWorkspace.Until(() => host.Subscriptions == 0);
        }

        // Disabling unmounts: the disposer runs and every row goes; leaving the roster does the same.
        _ = state.ChangeAsync(HostStateChange.PluginEnabled("probe", false));
        E2eWorkspace.Until(() => !loader.Registry.Active.Contains("probe"));
        Settle();
        Require(probe.Disposed == 1 && loader.Registry.SideTools.Count == 0 && loader.Registry.Tool("plugin:probe:panel")!.Dormant,
            "A plugin the roster marks disabled is unmounted, its disposer run and its rows cleared.");
        loader.Stop();
        Console.WriteLine("PASS plugin loader mount, guard, wire mismatch, failure, WatchHost, channel scope and unmount");
    }

    private static T Find<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs(); (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return scope.GetLogicalDescendants().OfType<T>().Single(item => item.Name == name);
    }

    private static bool Has(Control window, string name)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        return window.GetLogicalDescendants().OfType<Control>().Any(item => item.Name == name && item.IsEffectivelyVisible);
    }

    // The fork's external-plugin.spec.ts against a real host: the fixture plugin composed as a builtin on both sides,
    // beside external plugins in the host's state directory, one built for another generation and one that is refused
    // when enabled and later deleted. Run once with the app's own in-process runtime and once against a remote host
    // over WebSocket RPC.
    private static void Fixture(string root, bool remote)
    {
        var mode = remote ? "remote" : "local";
        var workspace = Path.Combine(root, "workspace");
        var profileRoot = Path.Combine(root, "profile");
        var stateDirectory = remote ? Path.Combine(root, "host") : profileRoot;
        var plugins = Path.Combine(stateDirectory, "plugins");
        PluginHostChecks.InstallExternal(plugins, "broken", manifest => manifest with { ApiGeneration = 999 });
        PluginHostChecks.InstallExternal(plugins, "removable");
        IReadOnlyList<(PluginManifest, Func<PluginUIModule>)> uiPlugins =
            [.. BuiltinPlugins.All, (Tereditor.PluginFixture.FixtureContract.Manifest, () => new Tereditor.PluginFixture.UI.FixtureUI())];
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "sample.fixture"), "fixture-viewer-text");
        File.WriteAllText(Path.Combine(workspace, "notes.txt"), "plain-text-fixture\n");

        const string token = "plugin-fixture";
        var server = remote ? RemoteServer.Create(workspace, IPAddress.Loopback, 0, token, stateDirectory,
            plugins: seams => seams with { Builtins = [.. seams.Builtins, PluginHostChecks.Fixture()] }) : null;
        if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
        try
        {
            using var app = server is null
                ? new E2eWorkspace(workspace, profileRoot: profileRoot, hostPlugins: [.. Tereditor.Host.Core.Plugins.BuiltinPlugins.All, PluginHostChecks.Fixture()], uiPlugins: uiPlugins)
                : new E2eWorkspace(new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
                    token, workspace, profileRoot, workspace, plugins: true, uiPlugins: uiPlugins);
            if (remote)
            {
                E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
                app.ShowTool("files");
            }
            FixtureScenario(app, plugins);
        }
        finally
        {
            if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
        Console.WriteLine($"PASS {mode} fixture plugin end to end: enable, settings update, contributions, call and channel, disable, external refusal and rescan");
    }

    private static void FixtureScenario(E2eWorkspace app, string plugins)
    {
        var window = app.Window;
        var loader = app.Workbench.PluginLoader;
        var disableIcons = app.Workbench.State.ChangeAsync(HostStateChange.Setting("file-type-icons", "false"));
        E2eWorkspace.Until(() => disableIcons.IsCompleted && !app.Workbench.State.Current.Settings.FileTypeIconsEnabled);
        disableIcons.GetAwaiter().GetResult();
        // The external plugins, refused or removable, join the builtin plugins and the fixture.
        E2eWorkspace.Until(() => loader.Registry.Roster.Count(entry => entry.Origin == PluginOrigin.External) == 2 && loader.Registry.Roster.Any(entry => entry.Id == "fixture"));

        // The roster lists a discovered external plugin as disabled, with its version and origin; a refused one names both generations.
        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
        var settings = window.OpenSettingsViews.Single();
        Tereditor.UI.Panels.PluginsSettings Page() => settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single();
        var row = Page().Card("removable")!;
        static string Texts(Control control) => string.Join(" ", control.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));
        Require(Texts(row).Contains("external", StringComparison.Ordinal) && Texts(row).Contains("v1.0.0", StringComparison.Ordinal) &&
            Texts(row).Contains("disabled", StringComparison.Ordinal), "An external plugin's row must show external, its version and disabled: " + Texts(row));
        Require(Texts(Page().Card("fixture")!).Contains("builtin", StringComparison.Ordinal), "The composed fixture is listed as builtin: " + Texts(Page().Card("fixture")!));
        // An early plugin wears its support badge on the card; a fully supported one does not.
        var ompRow = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("omp")!;
        Require(ompRow.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "PluginSupport").IsVisible && Texts(ompRow).Contains("Early support", StringComparison.Ordinal),
            "The omp card shows its Early support badge: " + Texts(ompRow));
        var codexRow = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("codex")!;
        Require(!codexRow.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "PluginSupport").IsVisible, "A fully supported plugin wears no support badge.");
        var refusedRow = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("__refused:broken")!;
        Require(Texts(refusedRow).Contains("999", StringComparison.Ordinal) && Texts(refusedRow).Contains("expects " + PluginApi.Generation, StringComparison.Ordinal),
            "A refused row names the plugin's generation and the host's: " + Texts(refusedRow));

        // Plugins are grouped under category headings: builtin categories in their fixed order, plugins without one under Other last,
        // and a language server beside the plugin that activates the same language's environments.
        var names = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Listing().ToList();
        var headings = names.Where(name => name.StartsWith("PluginCategory_", StringComparison.Ordinal)).Select(name => name["PluginCategory_".Length..]).ToArray();
        Require(headings.SequenceEqual(["C & C++", "C#", "CSS", "Dart", "Go", "JavaScript & TypeScript", "JVM", "PHP", "PowerShell", "Python", "R", "Ruby", "Rust", "Shell", "Swift", "Environment", "Code Intelligence", "Agents", "Model providers", "Version Control", "Specs & Documents", "Integrations", "Other", "Unavailable"]),
            "Plugins are grouped by category, languages first, then tool groups, with Other, then Unavailable, last: " + string.Join(", ", headings));
        int At(string name) => names.IndexOf(name);
        foreach (var category in PluginCategories.Order.Where(PluginCategories.Icons.ContainsKey))
            Require(PluginCategories.Icons.TryGetValue(category, out var iconName) && iconName.Length > 0
                && (iconName.StartsWith("file-type:", StringComparison.Ordinal)
                    ? Tereditor.Plugins.UI.Kit.FileTypeIcons.Resolve(iconName["file-type:".Length..]).Bytes is { Length: > 0 }
                    : Avalonia.Platform.AssetLoader.Exists(new Uri($"avares://Tereditor.Plugins.UI.Kit/Assets/Icons/{iconName}.svg"))),
                "Every plugin category that declares an icon declares one that exists: " + category);
        var languages = PluginCategories.Order.Take(15).ToList();
        var letters = new[] { PluginCategories.Cpp, PluginCategories.CSharp, PluginCategories.Css, PluginCategories.Go, PluginCategories.JavaScript, PluginCategories.Php, PluginCategories.R };
        var logoLanguages = languages.Except(letters).ToList();
        Require(logoLanguages.All(language => PluginCategories.Icons[language].StartsWith("file-type:", StringComparison.Ordinal)) && logoLanguages.Select(language => PluginCategories.Icons[language]).Distinct().Count() == logoLanguages.Count,
            "Every language category with a logo has its own Material Icon Theme logo, none falls back to a generic glyph.");
        Require(letters.All(language => !PluginCategories.Icons.ContainsKey(language) && PluginCategories.IconOf(language).Length == 0),
            "A letter language chip has no icon, and no puzzle glyph.");
        var chips = settings.GetLogicalDescendants().OfType<WrapPanel>().Single(panel => panel.Name == "PluginOutline").Children.OfType<Button>().ToList();
        Require(chips.Count == headings.Length && chips.All(chip => chip.Name == "PluginOutline_Unavailable" || letters.Contains(chip.Name!["PluginOutline_".Length..]) != (chip.GetLogicalDescendants().OfType<Border>().Any(border => border.OpacityMask is not null) || chip.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.SvgAsset>().Any())),
            "Every category chip shows an icon before its label, and only the letter languages' chips have none.");
        var logos = chips.Where(chip => logoLanguages.Contains(chip.Name!["PluginOutline_".Length..])).Select(chip => chip.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.SvgAsset>().SingleOrDefault()).ToList();
        Require(logos.Count == logoLanguages.Count && logos.All(logo => logo is { Source: not null, Bounds.Width: 16, Bounds.Height: 16 }), $"The {logoLanguages.Count} language chips with a logo draw a 16 by 16 logo.");
        Require(At("PluginCategory_Model providers") < At("PluginRow_providers") && At("PluginRow_air-gateway") > At("PluginCategory_Model providers") && At("PluginRow_air-gateway") < At("PluginCategory_Version Control"), "Model Providers and Air Gateway sit in the Model providers group.");
        Require(At("PluginCategory_Python") < At("PluginRow_lsp-python") && At("PluginRow_lsp-python") < At("PluginRow_env-python") && At("PluginRow_env-python") < At("PluginCategory_R"),
            "The Python language server and the Python environment plugin share the Python group: " + string.Join(", ", names.Take(40)));
        Require(At("PluginCategory_Other") < At("PluginRow_fixture") && At("PluginRow_fixture") > 0, "A plugin with no category is listed under Other.");
        Require(loader.Registry.Roster.Where(entry => entry.Origin == PluginOrigin.Builtin && entry.Id != "fixture").All(entry => entry.Category is { Length: > 0 }),
            "Every shipped builtin plugin declares a category.");

        // Enabling an external plugin refuses it with a plain reason and loads nothing; its switch stays on so it can be turned off.
        Find<Switch>(Page().Card("removable")!, "PluginToggle").Request(true);
        // The in-process host has no runner seam; a remote host has one and refuses while Developer Mode is off.
        static bool Refused(string text) => text.Contains(PluginHostChecks.ExternalRefusal, StringComparison.Ordinal) || text.Contains(Tereditor.Host.Core.Plugins.PluginRuntime.DeveloperModeOff, StringComparison.Ordinal);
        E2eWorkspace.Until(() => Page().Card("removable") is { } refused && Refused(Texts(refused)));
        var refusedToggle = Find<Switch>(Page().Card("removable")!, "PluginToggle");
        Require(refusedToggle is { IsChecked: true, IsEnabled: true } && !loader.Registry.Active.Contains("removable"),
            "A refused external plugin that is switched on keeps a usable switch, and nothing mounts.");
        refusedToggle.Request(false);
        E2eWorkspace.Until(() => app.Workbench.State.Current.Plugins.Single(entry => entry.Id == "removable").Status == PluginStatus.Disabled &&
            app.Workbench.State.Current.PluginSettings["removable"].GetProperty("enabled").ValueKind == JsonValueKind.False);
        E2eWorkspace.Until(() => Find<Switch>(Page().Card("removable")!, "PluginToggle") is { IsChecked: false, IsEnabled: true } &&
            !Refused(Texts(Page().Card("removable")!)));
        settings.Close();

        // A tool of a disabled plugin has no tab, strip entry or placeholder until the plugin is on.
        window.Layout.RestoreTool("plugin:fixture:board");
        Require(!window.Layout.IsToolAvailable("plugin:fixture:board") && window.Layout.Tool("plugin:fixture:board") is null &&
            window.Layout.State.Groups.All(group => window.Layout.Tabs(group.Id).All(item => item.Id != "plugin:fixture:board")),
            "A disabled plugin's tool is unavailable and listed in no group.");
        Require(!Has(window, "Tab_plugin_fixture_board") && !Has(window, "PluginToolDormant") && !Has(window, "PluginToolOpenSettings"), "A disabled plugin's tool draws nothing.");

        // Enabling from Settings › Plugins mounts the UI half.
        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
        settings = window.OpenSettingsViews.Single();
        var toggle = Find<Switch>(settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("fixture")!, "PluginToggle");
        toggle.Request(true);
        E2eWorkspace.Until(() => loader.Registry.Active.Contains("fixture"));
        E2eWorkspace.Until(() => Has(settings, "Settings_plugin_fixture_fixture"));
        var nested = Find<Grid>(settings, "PluginSettingsNavigation");
        var navigationList = (Panel)nested.Parent!;
        Require(nested.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "Settings_plugin_fixture_fixture") &&
            navigationList.Children.IndexOf(nested) == navigationList.Children.IndexOf(Find<Grid>(settings, "SettingsPluginsRow")) + 1,
            "A plugin's settings page is listed under the Plugins row, as the fork groups them.");
        settings.UpdateLayout();
        var guide = Find<Border>(settings, "PluginSettingsGuide");
        var parentIcon = ((Panel)Find<Button>(settings, "Settings_Plugins").Content!).Children[0];
        var childButton = Find<Button>(settings, "Settings_plugin_fixture_fixture");
        Require(Math.Abs(guide.TranslatePoint(new Point(guide.Bounds.Width / 2, 0), navigationList)!.Value.X -
            parentIcon.TranslatePoint(new Point(parentIcon.Bounds.Width / 2, 0), navigationList)!.Value.X) <= .5,
            $"The plugin pages' guide line runs straight down from the center of the Plugins icon ({guide.TranslatePoint(new Point(guide.Bounds.Width / 2, 0), navigationList)} against {parentIcon.TranslatePoint(new Point(parentIcon.Bounds.Width / 2, 0), navigationList)}).");
        Require(Math.Abs(guide.TranslatePoint(new Point(0, guide.Bounds.Height), navigationList)!.Value.Y -
            childButton.TranslatePoint(new Point(0, childButton.Bounds.Height / 2), navigationList)!.Value.Y) < .01,
            $"The guide ends at the last plugin page's vertical center (guide {guide.Bounds}, group {nested.Bounds}, page {childButton.Bounds}, pages {nested.GetLogicalDescendants().OfType<Button>().Count()}).");
        settings.ShowSection("plugin:fixture:fixture");
        Require(Find<TextBlock>(settings, "FixtureGreeting").Text == "hello", "The fixture's Settings section reads its settings namespace.");
        // UpdateSettingsAsync completes once the host's snapshot carries the value; the host half then answers with it.
        app.Click(Find<Button>(settings, "FixtureGreet"), freshGesture: false);
        E2eWorkspace.Until(() => Find<TextBlock>(settings, "FixtureGreeting").Text == "hey");
        settings.Close();
        window.Layout.RestoreTool("plugin:fixture:board");
        E2eWorkspace.Until(() => Has(window, "FixtureBoard"));
        Require(Has(window, "Tab_plugin_fixture_board"), "Enabling the plugin brings its tool tab back in its saved place.");

        // A state subscription round-trips through the host half: snapshot, then the push a bump publishes.
        E2eWorkspace.Until(() => Find<TextBlock>(window, "FixtureCounter").Text == "0");
        app.Click(Find<Button>(window, "FixtureBump"));
        E2eWorkspace.Until(() => Find<TextBlock>(window, "FixtureCounter").Text == "1");

        // A method call round-trips from a workspace-scoped start action, answered with the host half's settings.
        E2eWorkspace.Until(() => Has(window, "FixtureAction"));
        app.Click(Find<Button>(window, "FixtureAction"));
        E2eWorkspace.Until(() => Find<TextBlock>(window, "FixtureActionResult").Text == "hey " + window.WorkspaceRoot);

        // The file viewer claims its declared extension, with the file's text, and the icon slot answers for it.
        _ = window.OpenDocumentAsync("sample.fixture", keep: true);
        E2eWorkspace.Until(() => Has(window, "FixtureViewer"));
        Require(Find<TextBlock>(window, "FixtureViewerText").Text == "fixture-viewer-text", "The viewer receives the file's text.");
        Require(window.Layout.Tabs(window.Layout.View.FocusedCenter).Any(item => item.Kind == "viewer" && item.Path == "sample.fixture"), "The open uses a viewer tab.");

        window.Layout.Select(window.Layout.State.Groups.First(group => group.Tools.Any(item => item.Id == "files")).Id, "files");
        E2eWorkspace.Until(() => ((DrawnTreeLabel)app.FileRow("sample.fixture")).Child?.Tag as string == "asset:icon.svg");
        Require(((DrawnTreeLabel)app.FileRow("notes.txt")).Child is Border, "The file-icon slot answers only for the paths it claims; core's glyph stays for the rest.");

        // A terminal shows the accessory row.
        window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
        E2eWorkspace.Until(() => Has(window, "FixtureAccessory"));

        // Disabling from Settings › Plugins unmounts every contribution: placeholders return and calls report disabled.
        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
        settings = window.OpenSettingsViews.Single();
        Find<Switch>(settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("fixture")!, "PluginToggle").Request(false);
        E2eWorkspace.Until(() => !loader.Registry.Active.Contains("fixture"));
        E2eWorkspace.Until(() => !Has(settings, "Settings_plugin_fixture_fixture"));
        static bool Gone<T>(IReadOnlyList<PluginRow<T>> rows) => rows.All(row => row.PluginId != "fixture");
        Require(Gone(loader.Registry.SideTools) && Gone(loader.Registry.SettingsSections) && loader.Registry.FileViewers.All(viewer => viewer.PluginId != "fixture") &&
            Gone(loader.Registry.WorkspaceActions) && Gone(loader.Registry.TerminalAccessories) && Gone(loader.Registry.FileIconSlots),
            "Disabling must drop every registration of the plugin.");
        E2eWorkspace.Until(() => !Has(window, "FixtureAccessory") && !Has(window, "FixtureViewer"));
        E2eWorkspace.Until(() => !Has(window, "Tab_plugin_fixture_board") && !Has(window, "FixtureBoard"));
        Require(!Has(window, "PluginToolDormant") && window.Layout.State.Groups.Any(group => group.Tools.Any(item => item.Id == "plugin:fixture:board")),
            "Disabling hides the tool without a placeholder and keeps its slot.");
        var disabled = false;
        try { Task.Run(() => app.Workbench.Plugins!.CallAsync(new("fixture", "echo", JsonSerializer.SerializeToElement(new { text = "hi" }), loader.ClientKey)).AsTask()).GetAwaiter().GetResult(); }
        catch (PluginCallException error) when (error.Error == PluginCallError.Disabled) { disabled = true; }
        Require(disabled, "A disabled plugin's method reports disabled.");

        // Rescan re-reads the plugin roots; a plugin deleted from disk leaves the roster.
        Directory.Delete(Path.Combine(plugins, "removable"), recursive: true);
        app.Click(Find<Button>(settings, "PluginsRescan"), freshGesture: false);
        E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("removable") is null && settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("fixture") is not null);
        settings.Close();
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Any());

        // A tab whose viewer has gone offers to open the file as text.
        window.Layout.Select(window.Layout.View.FocusedCenter, "viewer:sample.fixture");
        E2eWorkspace.Until(() => Has(window, "FileViewerGone"));
        app.Click(Find<Button>(window, "FileViewerOpenAsText"));
        E2eWorkspace.Until(() => window.Layout.Tabs(window.Layout.View.FocusedCenter).Any(item => item.Kind == "file" && item.Path == "sample.fixture"));
    }
}