using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// <c>--developer-mode</c>: the sample plugin (samples/plugins/hello, both halves in one assembly) loads from a folder the
/// user added, in its own process, only while Developer Mode is on (website/docs/content/plugins.xml). Off, nothing of it runs. On, its
/// methods, channel, settings, state file and agent tool round-trip through its process; a broken manifest and a missing
/// assembly are reported; a slow method times out without holding anything else; a crashed process fails the plugin and a
/// restart starts a new one; Reload restarts it only when its files changed; the switch, the folders and the plugin's
/// switch persist; removing the folder unloads it. <see cref="PluginRunnerLocationChecks"/> runs first. In the app, the Settings page offers the switch, Restart and the log,
/// and the plugin's side tool calls its own host half and shows what the channel pushes.
/// </summary>
internal static class DeveloperModeChecks
{
    private const string Id = "hello";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        PluginRunnerLocationChecks.Run(Path.Combine(root, "plugin-runner-location"));
        if (PluginChannelChecks.Runner() is not { } runner)
        {
            Console.WriteLine("SKIP developer mode: these checks run self-contained, and the framework-dependent runner needs a shared .NET runtime");
            return;
        }
        Task.Run(() => Host(Path.Combine(root, "developer-mode-host"), runner)).GetAwaiter().GetResult();
        App(Path.Combine(root, "developer-mode-app"), runner);
    }

    /// <summary>The sample's staged build output: the manifest, its one assembly and its assets.</summary>
    private static string Staged => Path.Combine(AppContext.BaseDirectory, "plugin-fixture", Id);

    /// <summary>Copies the sample into <paramref name="folder"/>, which is then the plugin itself, as a build output is.</summary>
    internal static void Install(string folder, Action<JsonObject>? change = null)
    {
        Require(File.Exists(Path.Combine(Staged, PluginManifest.FileName)), "The checks' build must stage the hello sample at " + Staged);
        foreach (var file in Directory.EnumerateFiles(Staged, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(folder, Path.GetRelativePath(Staged, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, overwrite: true);
        }
        if (change is null) return;
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PluginManifest.FileName)))!.AsObject();
        change(manifest);
        File.WriteAllText(Path.Combine(folder, PluginManifest.FileName), manifest.ToJsonString());
    }

    // The seam every shipping host sets, which finds the runner beside this program and the .NET runtime itself; only the
    // deadlines are the checks' own.
    private static PluginIsolation Seam() => PluginRunnerLocation.Seam() with { MethodTimeout = TimeSpan.FromSeconds(5), StartTimeout = PluginChannelChecks.Patience };

    private static async Task Until(Func<Task<bool>> condition, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Require(clock.Elapsed < PluginChannelChecks.Patience, message);
            await Task.Delay(20);
        }
    }

    private static bool Alive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static PluginCallRequest Call(string method, string parameters) => new(Id, method, JsonDocument.Parse(parameters).RootElement.Clone(), "check");

    private static async Task<JsonElement> Request(PluginRuntime runtime, string method, string parameters) =>
        PluginJson.ToElement(await runtime.CallAsync(Call(method, parameters)));

    private static async Task Host(string root, PluginChannelChecks.RunnerLaunch runner)
    {
        var dev = Path.Combine(root, "dev", "hello-build");
        var more = Path.Combine(root, "more");
        var twin = Path.Combine(root, "dev", "hello-debug");
        Install(dev);
        Install(twin);
        Directory.CreateDirectory(Path.Combine(more, "broken"));
        File.WriteAllText(Path.Combine(more, "broken", PluginManifest.FileName), "{ \"id\": \"broken\", ");
        Install(Path.Combine(more, "no-host"), manifest => { manifest["id"] = "no-host"; manifest["host"] = "Missing.dll"; });
        var stateDirectory = Path.Combine(root, "state");
        var seam = Seam();
        Require(seam.Runner == Path.Combine(AppContext.BaseDirectory, "plugin-runner", OperatingSystem.IsWindows() ? "Tereditor.PluginRunner.exe" : "Tereditor.PluginRunner") &&
            PluginRunnerLocation.FindDotnetRoot() is { } found && Directory.EnumerateDirectories(Path.Combine(found, "shared", "Microsoft.NETCore.App"), Environment.Version.Major + ".*").Any(),
            "A shipping host finds the runner beside it and a .NET runtime of this major version.");
        var state = new HostStateStore(stateDirectory);
        var runtime = new PluginRuntime(new PluginHostSeams { StateDirectory = stateDirectory, State = state, Builtins = [], Isolation = seam, Log = (_, _, _) => { } });
        int pid;
        try
        {
            await runtime.Start();
            async Task<PluginRosterEntry?> Row(string id) => (await runtime.ListAsync()).FirstOrDefault(entry => entry.Id == id);

            // Off: the folders are read and the plugin is listed and switched on, but nothing of it runs.
            await state.ChangeAsync([HostStateChange.PluginPaths([dev, twin, more]), HostStateChange.PluginEnabled(Id, true), HostStateChange.PluginEnabled("no-host", true)]);
            await Until(async () => await Row(Id) is { Status: PluginStatus.Refused }, "A folder added to the plugin folders is read at once, and its plugin is refused while Developer Mode is off.");
            Require((await Row(Id))!.Reason == PluginRuntime.DeveloperModeOff && runtime.RunnerPid(Id) is null, "With Developer Mode off the plugin says how to turn it on, and no process starts.");
            Require(!AssemblyLoadContext.All.Any(context => context.Name?.StartsWith("plugin:", StringComparison.Ordinal) == true) &&
                AppDomain.CurrentDomain.GetAssemblies().All(assembly => assembly.GetName().Name != "Tereditor.Samples.Hello"), "No plugin code loads into the host, on or off.");
            var broken = (await runtime.ListAsync()).Single(entry => entry.Id == "__refused:broken");
            Require(broken is { Status: PluginStatus.Refused } && broken.Reason!.StartsWith("invalid manifest", StringComparison.Ordinal), "A broken manifest is listed with its reason: " + broken.Reason);
            var second = (await runtime.ListAsync()).Single(entry => entry.Id == "__refused:hello-debug");
            Require(second.Reason == $"plugin {Id} is already loaded from {dev}", "A second folder with the same plugin id is refused, naming the first: " + second.Reason);
            // Hello asks to give agents a tool: the user must agree before it runs.
            await state.ChangeAsync([HostStateChange.Setting("developer-mode", "true")]);
            await Until(async () => await Row(Id) is { Status: PluginStatus.Refused, Ungranted: [PluginPermissions.Agents] } row && row.Reason != PluginRuntime.DeveloperModeOff, "A plugin whose permissions the user did not allow stays off and says so.");
            Require(runtime.RunnerPid(Id) is null && (await Row("no-host"))!.Permissions.SequenceEqual([PluginPermissions.Agents]), "Nothing of it runs, and the roster carries what it asks for.");
            await state.ChangeAsync([HostStateChange.Setting("developer-mode", "false"), HostStateChange.GrantPlugin(Id, [PluginPermissions.Agents]), HostStateChange.GrantPlugin("no-host", [PluginPermissions.Agents])]);
            Console.WriteLine("PASS developer mode off: with the shipping seam, which finds the runner and the .NET runtime itself, a plugin in a folder the user added is listed and refused with how to turn Developer Mode on, no process starts and no plugin code loads; a broken manifest is listed with its reason, and a second folder with the same id is refused");

            // On: the plugin's process starts, and the plugin runs its host half there.
            await state.ChangeAsync([HostStateChange.Setting("developer-mode", "true")]);
            await Until(async () => await Row(Id) is { Status: PluginStatus.Active }, "With Developer Mode on the plugin runs: " + (await Row(Id))?.Reason);
            pid = runtime.RunnerPid(Id) ?? throw new InvalidOperationException("The plugin runs in a process of its own.");
            Require(Alive(pid) && pid != Environment.ProcessId, "The plugin's process is its own.");
            Require((await Row(Id))!.Channels.TryGetValue("counter", out var channel) && channel is { Kind: PluginChannelKind.State, Snapshot: "current" },
                "The roster carries the channels the plugin's process described.");
            Require((await Request(runtime, "greet", """{"name":"Ada"}""")).GetProperty("message").GetString() == "Hello, Ada!", "A method answers through the plugin's process.");
            var refused = await Fails(() => runtime.CallAsync(Call("greet", """{"nobody":1}""")).AsTask());
            Require(refused.Error == PluginCallError.InvalidParams, "Params the plugin's types refuse answer InvalidParams: " + refused.Message);
            Require((await Fails(() => runtime.CallAsync(Call("missing", "{}")).AsTask())).Error == PluginCallError.Unknown, "A method the contract does not declare is unknown.");
            await state.ChangeAsync([HostStateChange.PluginSettings(Id, """{"greeting":"Hi"}""")]);
            await Until(async () => (await Request(runtime, "greet", """{"name":"Ada"}""")).GetProperty("message").GetString() == "Hi, Ada!", "A settings change reaches the plugin's process.");

            using var subscribed = new CancellationTokenSource(PluginChannelChecks.Patience);
            var pushes = runtime.SubscribeAsync(new PluginSubscription(Id, "counter", null, "check"), subscribed.Token).GetAsyncEnumerator(subscribed.Token);
            var next = pushes.MoveNextAsync().AsTask();
            Require((await Request(runtime, "increment", "{}")).GetProperty("value").GetInt32() == 1, "The counter counts.");
            Require(await next && PluginJson.ToElement(pushes.Current).GetProperty("value").GetInt32() == 1, "A publish in the plugin's process reaches a subscriber.");
            await subscribed.CancelAsync();
            try { await pushes.DisposeAsync(); } catch (OperationCanceledException) { }

            var tool = runtime.McpTools(null, root).Single(candidate => candidate.Name == "hello_greet");
            Require(tool.InputSchema["properties"]?["name"]?["description"]?.GetValue<string>() == "Who to greet." && tool.InputSchema["additionalProperties"]?.GetValue<bool>() == false,
                "The agent tool's schema is the plugin's own, made in its process: " + tool.InputSchema.ToJsonString());
            var ran = await tool.Call(new JsonObject { ["name"] = "Grace" }, CancellationToken.None);
            Require(ran == ("Hi, Grace!", false), "The agent tool runs in the plugin's process: " + ran);
            Require((await tool.Call(new JsonObject { ["nobody"] = 1 }, CancellationToken.None)).Error, "Arguments the plugin's types refuse are an error.");

            // A method that takes too long fails its caller at the deadline; the plugin and other calls go on.
            var clock = Stopwatch.StartNew();
            var slow = Fails(() => runtime.CallAsync(Call("slow", """{"milliseconds":30000}""")).AsTask());
            Require((await Request(runtime, "greet", """{"name":"Ada"}""")).GetProperty("message").GetString() == "Hi, Ada!", "Another call is answered while a slow one waits.");
            var timedOut = await slow;
            Require(timedOut.Error == PluginCallError.Failed && timedOut.Message.Contains("took longer than", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(25),
                "A slow method fails its caller at the deadline: " + timedOut.Message);
            Require((await Row(Id))!.Status == PluginStatus.Active && Alive(pid), "A slow method leaves the plugin running.");
            Require((await runtime.LogAsync(Id)).Any(line => line.Contains("Hello is on; the counter is at 0.", StringComparison.Ordinal)), "The plugin's log keeps what its process wrote.");
            var noHost = await Row("no-host");
            Require(noHost is { Status: PluginStatus.Failed } && noHost.Reason == "The host assembly Missing.dll does not exist." && runtime.RunnerPid("no-host") is null,
                "A plugin whose host assembly is missing fails with that reason and keeps no process: " + noHost?.Reason);
            Console.WriteLine("PASS developer mode on: the plugin runs in its own process; its methods, refused params, channel push, settings and agent tool round-trip through it; a slow method fails its caller at the deadline while other calls are answered; its log is kept; a missing assembly fails with its reason");

            // A crash fails only the plugin; a restart starts a new process, and the counter it wrote survives.
            Process.GetProcessById(pid).Kill();
            await Until(async () => await Row(Id) is { Status: PluginStatus.Failed }, "A crashed process fails its plugin.");
            Require((await Row(Id))!.Reason!.StartsWith("The plugin's process", StringComparison.Ordinal), "The failure says the process ended: " + (await Row(Id))!.Reason);
            Require((await Fails(() => runtime.CallAsync(Call("greet", """{"name":"Ada"}""")).AsTask())).Error == PluginCallError.Disabled, "A failed plugin answers Disabled.");
            await runtime.RetryAsync(Id);
            await Until(async () => await Row(Id) is { Status: PluginStatus.Active } && runtime.RunnerPid(Id) is { } fresh && fresh != pid, "Retry starts a new process.");
            pid = runtime.RunnerPid(Id)!.Value;
            Require((await Request(runtime, "current", "{}")).GetProperty("value").GetInt32() == 1, "The state file the plugin wrote survives its crash.");
            await runtime.RetryAsync(Id);
            await Until(async () => await Row(Id) is { Status: PluginStatus.Active } && runtime.RunnerPid(Id) is { } fresh && fresh != pid, "Restart on a running plugin starts a new process.");
            Require(!Alive(pid), "Restart ends the old process.");
            pid = runtime.RunnerPid(Id)!.Value;
            Console.WriteLine("PASS developer mode crash: a killed process fails only its plugin, which answers Disabled; Retry starts a new process; Restart replaces a running one; the plugin's state file survives");

            // Reload restarts a running plugin only when its files changed, as after a rebuild.
            await runtime.RescanAsync();
            Require(runtime.RunnerPid(Id) == pid, "Reload leaves a plugin whose files did not change running.");
            var assembly = Path.Combine(dev, "Tereditor.Samples.Hello.dll");
            File.SetLastWriteTimeUtc(assembly, DateTime.UtcNow.AddMinutes(1));
            await runtime.RescanAsync();
            await Until(async () => await Row(Id) is { Status: PluginStatus.Active } && runtime.RunnerPid(Id) is { } fresh && fresh != pid, "Reload restarts a plugin whose files changed.");
            pid = runtime.RunnerPid(Id)!.Value;
            Console.WriteLine("PASS developer mode reload: Reload keeps a plugin whose files did not change and restarts one that was rebuilt");
        }
        finally { await runtime.DisposeAsync(); }
        Require(!Alive(pid), "Shutting the host down ends the plugin's process.");

        // Everything the user set persists: the switch, the folders and the plugin's own switch and settings.
        var reopened = new HostStateStore(stateDirectory);
        Require(reopened.Current.Settings.DeveloperMode && reopened.Current.PluginPaths.SequenceEqual([dev, twin, more]) &&
            reopened.Current.PluginSettings[Id].GetProperty("enabled").GetBoolean() && reopened.Current.PluginSettings[Id].GetProperty("greeting").GetString() == "Hi",
            "Developer Mode, the plugin folders and the plugin's switch and settings persist.");
        await using (var again = new PluginRuntime(new PluginHostSeams { StateDirectory = stateDirectory, State = reopened, Builtins = [], Isolation = seam, Log = (_, _, _) => { } }))
        {
            await again.Start();
            await Until(async () => (await again.ListAsync()).Any(entry => entry is { Id: Id, Status: PluginStatus.Active }), "A restarted host runs the plugin again.");
            Require(PluginJson.ToElement(await again.CallAsync(Call("current", "{}"))).GetProperty("value").GetInt32() == 1, "The plugin's state persists across a host restart.");
            pid = again.RunnerPid(Id)!.Value;

            // Developer Mode off stops it; removing its folder unloads it.
            await reopened.ChangeAsync([HostStateChange.Setting("developer-mode", "false")]);
            await Until(async () => (await again.ListAsync()).Single(entry => entry.Id == Id) is { Status: PluginStatus.Refused, Reason: PluginRuntime.DeveloperModeOff } && !Alive(pid),
                "Turning Developer Mode off stops a running plugin and says why.");
            await reopened.ChangeAsync([HostStateChange.PluginPaths([more])]);
            await Until(async () => (await again.ListAsync()).All(entry => entry.Id != Id), "Removing a folder unloads its plugin.");
        }
        Console.WriteLine("PASS developer mode persistence: Developer Mode, the folders and the plugin's switch, settings and state survive a host restart, which runs the plugin again; turning Developer Mode off stops it, and removing its folder unloads it");
    }

    private static async Task<PluginCallException> Fails(Func<Task> call)
    {
        try { await call(); }
        catch (PluginCallException error) { return error; }
        throw new InvalidOperationException("The call should have failed.");
    }

    // In the app: the switch and the folder in Settings, the card's Restart and Log, and the side tool talking to its own host half.
    private static void App(string root, PluginChannelChecks.RunnerLaunch runner)
    {
        var workspace = Path.Combine(root, "workspace");
        var dev = Path.Combine(root, "dev", "hello");
        Directory.CreateDirectory(workspace);
        Install(dev);
        var seam = PluginIsolatedUIChecks.Seam(runner);
        seam = seam with { RunnerEnvironment = new Dictionary<string, string>(seam.RunnerEnvironment) { [SurfaceProtocol.DiagnosticsVariable] = "1" } };
        using var app = new E2eWorkspace(workspace, profileRoot: Path.Combine(root, "profile"), isolation: seam);
        var window = app.Window;
        var loader = app.Workbench.PluginLoader;

        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
        var settings = window.OpenSettingsViews.Single();
        PluginsSettings Page() => settings.GetLogicalDescendants().OfType<PluginsSettings>().Single();
        E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<PluginsSettings>().Any());
        var toggle = Page().GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Switch>().Single(candidate => candidate.Name == "PluginsDeveloperMode");
        Require(toggle is { IsChecked: false, IsEnabled: true }, "Settings › Plugins offers Developer Mode, off by default.");
        Require(Page().GetLogicalDescendants().OfType<StackPanel>().Single(panel => panel.Name == "PluginSdk") is { IsVisible: false, Children.Count: 0 }, "The plugin SDK is not looked for while Developer Mode is off.");
        var path = Page().GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PluginPathInput");
        path.Text = dev;
        app.Click(Page().GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "PluginPathAdd"), freshGesture: false);
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginPaths.Contains(dev) && loader.Registry.Roster.Any(entry => entry.Id == Id));
        toggle.Request(true);
        E2eWorkspace.Until(() => app.Workbench.State.Current.Settings.DeveloperMode && toggle.IsChecked == true);
        // The plugin SDK's path, which a plugin's project imports, with a Copy button.
        E2eWorkspace.Until(() => Page().GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "PluginSdkPath"));
        var sdk = Page().GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "PluginSdkPath").Text!;
        Require(sdk == Path.Combine(AppContext.BaseDirectory, "plugin-runner", "Tereditor.Plugin.props") && File.Exists(sdk), "Developer Mode shows where the plugin SDK is: " + sdk);
        app.Click(Page().GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "PluginSdkCopy"), freshGesture: false);
        E2eWorkspace.Until(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == sdk);
        // The user turns the plugin on: it asks for one permission, which they read once. Cancel leaves it off.
        Tereditor.Plugins.UI.Kit.Switch Card() => Page().Card(Id)!.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Switch>().Single(candidate => candidate.Name == "PluginToggle");
        string Answer(string button)
        {
            Tereditor.Plugins.UI.Kit.DialogWindow? Shown() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<Tereditor.Plugins.UI.Kit.DialogWindow>().FirstOrDefault();
            E2eWorkspace.Until(() => Shown()?.Surface is Control);
            var surface = (Control)Shown()!.Surface!;
            var text = string.Join('\n', surface.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
            surface.GetVisualDescendants().OfType<Button>().Single(candidate => candidate.Name == button || candidate.Name is null && (candidate.Content as TextBlock)?.Text == button)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => Shown() is null);
            return text;
        }
        E2eWorkspace.Until(() => Page().Card(Id) is not null);
        Card().Request(true);
        var asked = Answer("Cancel");
        Require(asked.Contains("Allow Hello?", StringComparison.Ordinal) && asked.Contains(PluginPermissions.Describe(PluginPermissions.Agents), StringComparison.Ordinal), "Turning the plugin on lists what it asks for: " + asked);
        E2eWorkspace.Settle(5);
        Require(app.Workbench.State.Current is var refused && refused.PluginGrants.Count == 0 && Card().IsChecked != true && !loader.Registry.Active.Contains(Id), "Cancel allows nothing and leaves the plugin off.");
        Card().Request(true);
        Answer("PluginAllow");
        E2eWorkspace.Until(() => loader.Registry.Active.Contains(Id) && loader.Registry.SideTools.Any(row => row is { PluginId: Id, Value.Tool: "hello" }));
        Require(AppDomain.CurrentDomain.GetAssemblies().All(assembly => assembly.GetName().Name != "Tereditor.Samples.Hello"), "No plugin code loads into the app.");

        // The card offers Restart and the log, which shows what the plugin's process wrote.
        E2eWorkspace.Until(() => Page().Card(Id) is { } card && card.GetLogicalDescendants().OfType<Button>().Any(button => button is { Name: "PluginRestart", IsVisible: true }));
        app.Click(Page().Card(Id)!.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "PluginLogToggle"), freshGesture: false);
        E2eWorkspace.Until(() => Page().Card(Id) is { } card && card.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(text => text.Name == "PluginLog").Text?.Contains("Hello is on", StringComparison.Ordinal) == true);
        // A link to one plugin's card (UiPages.PluginCard) opens Settings › Plugins with that card in view.
        settings.ShowSection("Appearance");
        window.ShowSettings(Tereditor.Plugins.Api.UI.UiPages.PluginCard(Id));
        E2eWorkspace.Until(() => settings.Section == "Plugins" && settings.GetLogicalDescendants().OfType<PluginsSettings>().SingleOrDefault() is { } page
            && page.GetVisualDescendants().OfType<PluginCard>().FirstOrDefault(card => card.Model?.Entry.Id == Id) is { } shownCard
            && shownCard.FindAncestorOfType<ScrollViewer>() is { } scroller && shownCard.TranslatePoint(default, scroller) is { } top
            && top.Y < scroller.Viewport.Height && top.Y + shownCard.Bounds.Height > 0);
        settings.Close();
        Console.WriteLine("PASS developer mode settings: Settings › Plugins turns Developer Mode on, shows and copies the plugin SDK's path, and adds the folder, the plugin runs, and its card offers Restart and shows its log");

        // The side tool's button calls the plugin's own host half in its process; the channel's push redraws the counter.
        window.Layout.RestoreTool("plugin:" + Id + ":hello");
        var view = PluginSurfaceChecks.Surface(window, _ => true);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(view, "the hello side tool").Texts.GetValueOrDefault("HelloCounter") == "Counter: 0");
        var shown = PluginSurfaceChecks.Settle(view, "the hello side tool");
        PluginSurfaceChecks.Click(window, view, shown.Bounds["HelloAdd"]);
        E2eWorkspace.Until(() => PluginSurfaceChecks.Settle(view, "the hello side tool after Add one").Texts.GetValueOrDefault("HelloCounter") == "Counter: 1");
        var counted = Task.Run(async () => await app.Workbench.Plugins!.CallAsync(Call("current", "{}")));
        E2eWorkspace.Until(() => counted.IsCompleted);
        Require(PluginJson.ToElement(counted.Result).GetProperty("value").GetInt32() == 1, "The click reached the host half, which counted it.");
        // The sketch draws itself in the plugin's process: a click on it leaves a dot the app then shows.
        shown = PluginSurfaceChecks.Settle(view, "the hello side tool before drawing");
        PluginSurfaceChecks.Click(window, view, shown.Bounds["HelloSketch"]);
        PluginSurfaceChecks.Settle(view, "the hello side tool after drawing", changedFrom: shown.Pixels);
        Console.WriteLine("PASS developer mode side tool: the plugin's side tool shows its counter from the channel's snapshot, and its button calls the plugin's own host half, whose push redraws the counter; a click on its own drawn sketch redraws it");
    }
}