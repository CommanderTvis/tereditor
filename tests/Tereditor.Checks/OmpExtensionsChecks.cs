using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.Host;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

// The omp Capabilities tab: the extensions omp would load (plugins, marketplace plugins, loose files, settings paths) read from a fixture
// profile without starting omp, the profile every change acts on, and the changes against a fake omp that logs its argv: install with
// confirmation, refused option-like sources, cancel, the time bound, uninstall, enable and disable, deletion of a loose file or link only,
// and errors shown. Nothing reaches the network.
internal static class OmpExtensionsChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("omp extensions: " + message);
    }

    private const string CallSeparator = "--call--";
    // The host and UI fakes hang with different sleeps, so a check of leftover processes never sees the other case's.
    private const int HostHang = 61;

    // A fake omp: every plugin call appends its argv (one word per line) to $HOME/plugin-calls.txt. "fail-source" fails, "hang-source" hangs,
    // uninstall removes the package folder (or link) from the profile's node_modules as omp does.
    private static string FakeOmp(string directory, int hangSeconds)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "omp");
        File.WriteAllText(path, "#!/bin/sh\n" +
            "if [ \"$1\" = \"--version\" ]; then echo \"omp 19.2.1\"; exit 0; fi\n" +
            "plugins=\"$HOME/.omp/plugins\"; if [ \"$1\" = --profile ]; then plugins=\"$HOME/.omp/profiles/$2/plugins\"; shift 2; fi\n" +
            "if [ \"$1\" != plugin ]; then exit 0; fi\n" +
            "{ echo " + CallSeparator + "; printf '%s\\n' \"$PWD\" \"$NO_COLOR\"; } >> \"$HOME/plugin-calls.txt\"\n" +
            "printf '%s\\n' \"$@\" >> \"$HOME/plugin-calls.txt\"\n" +
            "case \"$3\" in fail-source) printf '\\033[31mx Failed to install fail-source: 404 Not Found\\033[0m\\n' >&2; exit 1;; hang-source) sleep " + hangSeconds + "; exit 0;; esac\n" +
            "if [ \"$2\" = uninstall ]; then rm -rf \"$plugins/node_modules/$3\"; echo \"Uninstalled $3\"; exit 0; fi\n" +
            "echo \"Done $2 $3\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string Calls(string home) => File.Exists(Path.Combine(home, "plugin-calls.txt")) ? File.ReadAllText(Path.Combine(home, "plugin-calls.txt")) : "";

    // The last call's words, after the working directory and NO_COLOR lines.
    private static (string Cwd, string NoColor, string[] Words) LastCall(string home)
    {
        var calls = Calls(home).Split(CallSeparator + "\n", StringSplitOptions.RemoveEmptyEntries);
        var lines = calls[^1].TrimEnd('\n').Split('\n');
        return (lines[0], lines[1], lines[2..]);
    }

    /// <summary>A profile with plugins (one off, one not an omp plugin, one linked), a marketplace plugin, loose files and a settings path.</summary>
    internal static void Fixture(string home, string workspace, string profile = OmpLaunch.Profile)
    {
        var configRoot = profile.Length > 0 ? Path.Combine(home, ".omp", "profiles", profile) : Path.Combine(home, ".omp");
        var plugins = Path.Combine(configRoot, "plugins");
        var modules = Path.Combine(plugins, "node_modules");
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(plugins, "package.json"), "{\"name\":\"omp-plugins\",\"private\":true,\"dependencies\":{\"alpha\":\"^1.0.0\",\"@scope/beta\":\"2.0.0\",\"plain-lib\":\"1.0.0\"}}");
        File.WriteAllText(Path.Combine(plugins, "omp-plugins.lock.json"), "{\"plugins\":{\"alpha\":{\"version\":\"1.0.0\",\"enabledFeatures\":null,\"enabled\":false},\"@scope/beta\":{\"version\":\"2.0.0\",\"enabledFeatures\":null,\"enabled\":true},\"linked-tool\":{\"version\":\"0.1.0\",\"enabledFeatures\":null,\"enabled\":true},\"../escape\":{\"enabled\":true}}}");
        Package(Path.Combine(modules, "alpha"), "alpha", "1.0.0", "{\"description\":\"Alpha tools\"}");
        Package(Path.Combine(modules, "@scope", "beta"), "@scope/beta", "2.0.0", "{}");
        Package(Path.Combine(modules, "plain-lib"), "plain-lib", "1.0.0", null);
        var linkedSource = Path.Combine(home, "src", "linked-tool");
        Package(linkedSource, "linked-tool", "0.1.0", "{\"extensions\":[\"index.ts\"]}");
        Directory.CreateSymbolicLink(Path.Combine(modules, "linked-tool"), linkedSource);
        var marketplaceInstall = Path.Combine(plugins, "cache", "plugins", "market", "reviewer");
        Directory.CreateDirectory(marketplaceInstall);
        File.WriteAllText(Path.Combine(plugins, "installed_plugins.json"),
            JsonSerializer.Serialize(new { version = 2, plugins = new Dictionary<string, object[]> { ["reviewer@market"] = [new { scope = "user", installPath = marketplaceInstall, version = "3.1.0" }] } }));
        var agentExtensions = Path.Combine(configRoot, "agent", "extensions");
        Directory.CreateDirectory(Path.Combine(agentExtensions, "folder-ext"));
        File.WriteAllText(Path.Combine(agentExtensions, "hello.ts"), "export default function () {}\n");
        File.WriteAllText(Path.Combine(agentExtensions, "folder-ext", "index.js"), "export default function () {}\n");
        File.WriteAllText(Path.Combine(agentExtensions, ".hidden.ts"), "");
        File.WriteAllText(Path.Combine(agentExtensions, "notes.md"), "not an extension\n");
        var linkTarget = Path.Combine(home, "src", "shared.ts");
        File.WriteAllText(linkTarget, "export default function () {}\n");
        File.CreateSymbolicLink(Path.Combine(agentExtensions, "shared.ts"), linkTarget);
        File.WriteAllText(Path.Combine(configRoot, "agent", "settings.json"), "{\"extensions\":[\"~/src/extra.ts\"]}");
        Directory.CreateDirectory(Path.Combine(workspace, ".omp", "extensions"));
        File.WriteAllText(Path.Combine(workspace, ".omp", "extensions", "project-ext.js"), "export default function () {}\n");
        File.WriteAllText(Path.Combine(workspace, ".omp", "plugin-overrides.json"), "{\"disabled\":[\"@scope/beta\"]}");

        static void Package(string directory, string name, string version, string? omp)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "package.json"), "{\"name\":\"" + name + "\",\"version\":\"" + version + "\"" + (omp is null ? "" : ",\"omp\":" + omp) + "}");
            File.WriteAllText(Path.Combine(directory, "index.ts"), "export default function () {}\n");
        }
    }

    internal static async Task RunHost(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        Profiles(root);
        var home = Path.Combine(root, "home");
        var workspace = Path.Combine(home, "workspace"); // under the fake home: omp stops there, so folders above the fixture never count
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Fixture(home, workspace);
        var fake = FakeOmp(Path.Combine(root, "fixture"), HostHang);
        var environment = new Hashtable();

        // Listing reads files only: omp is never started.
        var snapshot = OmpExtensions.Read(workspace, home, OmpLaunch.Profile, environment);
        Require(Calls(home).Length == 0, "listing starts no omp");
        Require(snapshot.Profile == OmpLaunch.Profile && snapshot.PluginsDirectory == Path.Combine(home, ".omp", "profiles", "tereditor", "plugins"), "the snapshot names the profile and its plugins folder");
        OmpExtensionItem Row(string id) => snapshot.Items.SingleOrDefault(item => item.Id == id) ?? throw new InvalidOperationException("omp extensions: no row " + id + " in " + string.Join(", ", snapshot.Items.Select(item => item.Id)));
        Require(Row("alpha") is { Kind: OmpExtensionKinds.Plugin, Scope: "user", Enabled: false, CanToggle: true, CanRemove: true, Version: "1.0.0", Description: "Alpha tools" }, "a plugin the lock file turned off is listed as off");
        Require(Row("@scope/beta") is { Enabled: false }, "a plugin the project's overrides turn off is off");
        Require(Row("linked-tool") is { Linked: true, Enabled: true, CanRemove: true }, "a linked local plugin is listed as a link");
        Require(!snapshot.Items.Any(item => item.Id is "plain-lib" or "../escape"), "packages without an omp manifest and names that are not package names are left out");
        Require(Row("reviewer@market") is { Kind: OmpExtensionKinds.Marketplace, Version: "3.1.0", CanToggle: true }, "a marketplace plugin is listed by its id");
        var userExtensions = Path.Combine(home, ".omp", "profiles", "tereditor", "agent", "extensions");
        Require(Row(Path.Combine(userExtensions, "hello.ts")) is { Kind: OmpExtensionKinds.File, Scope: "user", Name: "hello", CanRemove: true }, "a loose file is listed and can be deleted");
        Require(Row(Path.Combine(userExtensions, "folder-ext")) is { CanRemove: false } folder && folder.Path.EndsWith("index.js", StringComparison.Ordinal), "a folder extension is listed but never offered for deletion");
        Require(Row(Path.Combine(userExtensions, "shared.ts")) is { Linked: true, CanRemove: true }, "a linked file is listed as a link");
        Require(!snapshot.Items.Any(item => item.Name is ".hidden" or "notes"), "hidden and non-script files are left out");
        Require(Row(Path.Combine(workspace, ".omp", "extensions", "project-ext.js")) is { Scope: "project" }, "the project's extensions folder is read");
        Require(Row(Path.Combine(home, "src", "extra.ts")) is { Kind: OmpExtensionKinds.Setting, CanRemove: false }, "a settings.json path is listed, not changed");
        // Without the tereditor profile the default profile's (empty) folders are read.
        Require(OmpExtensions.Read(workspace, home, "", environment).Items.All(item => item.Scope == "project"), "the default profile has none of the tereditor profile's extensions");

        var changes = new OmpExtensionChanges();
        OmpExtensionsSnapshot Current() => OmpExtensions.Read(workspace, home, OmpLaunch.Profile, environment);
        Task<OmpExtensionChangeResult> Run(string action, string target, string profile = OmpLaunch.Profile) =>
            changes.RunAsync(new(workspace, action, target, profile), OmpLaunch.Profile, fake, workspace, home, Current, CancellationToken.None);

        // A source is one argument, verbatim; a shell would have run the substitution.
        var tricky = "a;$(touch pwned) b";
        var installed = await Run(OmpExtensionActions.Install, tricky);
        Require(installed.Ok && installed.Snapshot is not null, "an install succeeds and sends the list back: " + installed.Output);
        var call = LastCall(home);
        Require(call.Words.SequenceEqual(["plugin", "install", tricky]) && call.Cwd == workspace && call.NoColor == "1", "install argv, working directory and NO_COLOR: " + string.Join(" | ", call.Words));
        Require(!File.Exists(Path.Combine(workspace, "pwned")) && !File.Exists(Path.Combine(root, "pwned")), "no shell ran the source");
        Require(OmpExtensionChanges.Arguments(OmpLaunch.Profile, "install", "x").SequenceEqual(["--profile", "tereditor", "plugin", "install", "x"]) &&
            OmpExtensionChanges.Arguments("", "install", "x").SequenceEqual(["plugin", "install", "x"]), "the profile flag is passed only for a named profile");

        // Option-like and blank sources never reach omp.
        var before = Calls(home);
        foreach (var refused in new[] { "--force", "-l", " leading", "", "line\nbreak", "tab\tbed" })
        {
            var result = await Run(OmpExtensionActions.Install, refused);
            Require(!result.Ok, "refused source: " + refused);
        }
        Require(Calls(home) == before, "a refused source starts no omp");
        // A profile the tab showed but launches no longer use is refused.
        Require(await Run(OmpExtensionActions.Install, "ok-source", "") is { Ok: false } stale && stale.Output.Contains("default profile", StringComparison.Ordinal) && Calls(home) == before, "a stale profile is refused");

        // Errors are shown with omp's own words, without color codes.
        var failed = await Run(OmpExtensionActions.Install, "fail-source");
        Require(!failed.Ok && failed.Output.Contains("404 Not Found", StringComparison.Ordinal) && !failed.Output.Contains('\u001b'), "omp's error is shown: " + failed.Output);

        // Cancel kills the run; a second change waits for none.
        var watch = Stopwatch.StartNew();
        var hanging = Run(OmpExtensionActions.Install, "hang-source");
        await Until(() => Calls(home).Contains("hang-source", StringComparison.Ordinal));
        Require(changes.Busy && await Run(OmpExtensionActions.Install, "other") is { Ok: false, Output: "Another change is still running." }, "one change runs at a time");
        changes.Cancel();
        var canceled = await hanging;
        Require(!canceled.Ok && canceled.Output == "Canceled." && watch.Elapsed < TimeSpan.FromSeconds(20) && !changes.Busy, "cancel stops the install: " + canceled.Output);
        Require(!SleepRuns(), "the canceled omp's process tree is gone");
        // The time bound stops a run that hangs.
        var limit = OmpExtensionChanges.InstallLimit;
        OmpExtensionChanges.InstallLimit = TimeSpan.FromSeconds(2);
        try
        {
            var timedOut = await Run(OmpExtensionActions.Install, "hang-source");
            Require(!timedOut.Ok && timedOut.Output.Contains("was stopped", StringComparison.Ordinal), "the time bound stops a hanging install: " + timedOut.Output);
        }
        finally { OmpExtensionChanges.InstallLimit = limit; }

        // Uninstall, enable and disable take only ids the list shows.
        before = Calls(home);
        Require(await Run(OmpExtensionActions.Uninstall, "not-listed") is { Ok: false } && await Run(OmpExtensionActions.Enable, "plain-lib") is { Ok: false } && Calls(home) == before, "an id that is not listed is refused");
        var enabled = await Run(OmpExtensionActions.Enable, "alpha");
        Require(enabled.Ok && LastCall(home).Words.SequenceEqual(["plugin", "enable", "alpha"]), "enable argv");
        Require((await Run(OmpExtensionActions.Disable, "reviewer@market")).Ok && LastCall(home).Words.SequenceEqual(["plugin", "disable", "reviewer@market"]), "disable takes the marketplace id");
        var uninstalled = await Run(OmpExtensionActions.Uninstall, "linked-tool");
        Require(uninstalled.Ok && LastCall(home).Words.SequenceEqual(["plugin", "uninstall", "linked-tool"]) && uninstalled.Snapshot!.Items.All(item => item.Id != "linked-tool"), "uninstall argv and the new list");
        Require(File.Exists(Path.Combine(home, "src", "linked-tool", "package.json")), "uninstalling a linked plugin keeps the user's folder");

        // Deletion: a listed loose file, or only the link; never a folder or a path outside the extensions folders.
        Require(await Run(OmpExtensionActions.Delete, Path.Combine(userExtensions, "hello.ts")) is { Ok: true } && !File.Exists(Path.Combine(userExtensions, "hello.ts")), "a loose file is deleted");
        Require(await Run(OmpExtensionActions.Delete, Path.Combine(userExtensions, "shared.ts")) is { Ok: true } && !Path.Exists(Path.Combine(userExtensions, "shared.ts")) && File.Exists(Path.Combine(home, "src", "shared.ts")),
            "a linked file loses its link only");
        Require(await Run(OmpExtensionActions.Delete, Path.Combine(userExtensions, "folder-ext")) is { Ok: false } && Directory.Exists(Path.Combine(userExtensions, "folder-ext")), "a folder is never deleted");
        var outside = Path.Combine(home, "src", "extra.ts");
        File.WriteAllText(outside, "");
        Require(await Run(OmpExtensionActions.Delete, outside) is { Ok: false } && File.Exists(outside), "a path outside the extensions folders is refused");
        Require(await Run(OmpExtensionActions.Delete, Path.Combine(userExtensions, "notes.md")) is { Ok: false } && File.Exists(Path.Combine(userExtensions, "notes.md")), "a file the list does not show is refused");
        Console.WriteLine("PASS omp extensions host: listing without omp, profile choice, install argv as one word, refused options, stale profile, errors, cancel, time bound, uninstall, enable, disable, delete");
    }

    private static bool SleepRuns()
    {
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("ps", ["-eo", "args"]) { RedirectStandardOutput = true })!;
            var text = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit(5000);
            return text.Split('\n').Any(line => line.Trim() == "sleep " + HostHang);
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new InvalidOperationException("omp extensions: timed out");
            await Task.Delay(50);
        }
    }

    private static void Profiles(string root)
    {
        // The fake home sits in a folder that holds a real .omp, the way a runner's home can sit under a folder with one. omp stops
        // at the home, so that folder must never count, and the repo lives below the home so the walk reaches the home first.
        var above = Path.Combine(root, "above");
        Directory.CreateDirectory(Path.Combine(above, ".omp", "plugins"));
        var home = Path.Combine(above, "profiles-home");
        Directory.CreateDirectory(home);
        Require(OmpExtensions.Profile(true, new Hashtable { ["OMP_PROFILE"] = "work" }) == "tereditor", "--profile tereditor wins over the environment");
        Require(OmpExtensions.Profile(false, new Hashtable()) == "", "no profile is the default profile");
        Require(OmpExtensions.Profile(false, new Hashtable { ["OMP_PROFILE"] = "work", ["PI_PROFILE"] = "old" }) == "work", "OMP_PROFILE is read first");
        Require(OmpExtensions.Profile(false, new Hashtable { ["OMP_PROFILE"] = "", ["PI_PROFILE"] = "old" }) == "", "an empty OMP_PROFILE selects the default, not PI_PROFILE");
        Require(OmpExtensions.Profile(false, new Hashtable { ["PI_PROFILE"] = "old" }) == "old", "PI_PROFILE is the fallback");
        Require(OmpExtensions.Profile(false, new Hashtable { ["OMP_PROFILE"] = "../x" }) == "", "an invalid name falls back to the default");
        Require(OmpExtensions.Paths(home, "work", new Hashtable()) == new OmpExtensions.ProfilePaths(Path.Combine(home, ".omp", "profiles", "work", "agent"), Path.Combine(home, ".omp", "profiles", "work", "plugins")),
            "a named profile lives under profiles/<name>");
        var xdg = Path.Combine(root, "xdg");
        Require(OmpExtensions.Paths(home, "", new Hashtable { ["XDG_DATA_HOME"] = xdg }).PluginsDirectory == Path.Combine(home, ".omp", "plugins"), "XDG is used only once its omp folder exists");
        Directory.CreateDirectory(Path.Combine(xdg, "omp"));
        Require(OmpExtensions.Paths(home, "", new Hashtable { ["XDG_DATA_HOME"] = xdg }).PluginsDirectory == Path.Combine(xdg, "omp", "plugins") &&
            OmpExtensions.Paths(home, "work", new Hashtable { ["XDG_DATA_HOME"] = xdg }).PluginsDirectory == Path.Combine(home, ".omp", "profiles", "work", "plugins"),
            "the default profile follows XDG; a named profile only once its own XDG folder exists");
        var repo = Path.Combine(home, "repo");
        var nested = Path.Combine(repo, "sub");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(nested);
        Require(OmpExtensions.ProjectPluginsDirectory(nested, home) == Path.Combine(repo, ".omp", "plugins"), "the project plugins folder sits at the Git root");
        Directory.CreateDirectory(Path.Combine(nested, ".omp"));
        Require(OmpExtensions.ProjectPluginsDirectory(nested, home) == Path.Combine(nested, ".omp", "plugins"), "a nearer .omp folder wins");
        // The home is the ceiling: the real .omp above it is never seen, even with no Git root in the way.
        var loose = Path.Combine(home, "loose");
        Directory.CreateDirectory(loose);
        Require(OmpExtensions.ProjectPluginsDirectory(loose, home) is null, "a folder with no Git root under the home has no project plugins folder; the real .omp above the home is never read");
        Require(OmpExtensions.ProjectPluginsDirectory(home, home) is null, "the home itself is not searched for a project folder");
    }

    internal static void RunUi(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(home);
        var previousHome = Environment.GetEnvironmentVariable(OmpHost.HomeVariable);
        Environment.SetEnvironmentVariable(OmpHost.HomeVariable, home);
        // The product reads these from the process, so the default-profile rows are checked with none of them set, on any machine.
        var pinned = new[] { "OMP_PROFILE", "PI_PROFILE", "PI_CONFIG_DIR", "PI_CODING_AGENT_DIR", "XDG_DATA_HOME" };
        var savedVariables = pinned.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var name in pinned) Environment.SetEnvironmentVariable(name, null);
        var workspace = Path.Combine(home, "workspace"); // under the fake home: omp stops there, so folders above the fixture never count
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        var fake = FakeOmp(Path.Combine(root, "fixture"), 67);
        const string token = "omp-extensions-fixture";
        var server = RemoteServer.Create(workspace, IPAddress.Loopback, 0, token, workspace + "-host");
        Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
        var endpoint = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var terminals = new RemoteTerminalAdapter(endpoint, token);
        var app = new E2eWorkspace(endpoint, token, workspace, workspace + "-profile", workspace, terminals: new E2eTerminals(terminals));
        try
        {
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
            void Settings(object settings)
            {
                var json = JsonSerializer.Serialize(settings);
                _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginSettings(OmpManifest.Id, json));
                E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings.GetValueOrDefault(OmpManifest.Id) is { ValueKind: JsonValueKind.Object } stored &&
                    JsonSerializer.SerializeToElement(settings).EnumerateObject().All(member => stored.TryGetProperty(member.Name, out var value) && value.GetRawText() == member.Value.GetRawText()));
            }
            Settings(new { command = fake, source = "system" });
            _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(OmpManifest.Id, true));
            E2eWorkspace.Until(() => app.Workbench.PluginLoader.Registry.Active.Contains(OmpManifest.Id));
            AgentPaneChecks.Show(app, "omp");
            E2eWorkspace.Until(() => Find<Control>(app.Window, "OmpPanel").Any());
            var panel = Find<Control>(app.Window, "OmpPanel").Single();
            AgentPaneChecks.Tab(app, "capabilities");
            var profileLine = Find<TextBlock>(panel, "OmpExtensionsProfile").Single();
            E2eWorkspace.Until(() => profileLine.Text == Tereditor.Plugins.Omp.UI.OmpUI.ExtensionsProfileLine(OmpLaunch.Profile));
            E2eWorkspace.Until(() => Find<TextBlock>(panel, "OmpExtensionNothing").SingleOrDefault()?.Text == AgentCapabilities.NothingText);
            Render(panel, "omp-capabilities-empty.png");

            // With MCP off and no model source, the default profile is named and changes pass no --profile.
            Settings(new { command = fake, source = "system", mcp = false });
            E2eWorkspace.Until(() => profileLine.Text == Tereditor.Plugins.Omp.UI.OmpUI.ExtensionsProfileLine(""));
            Settings(new { command = fake, source = "system", mcp = true });
            E2eWorkspace.Until(() => profileLine.Text == Tereditor.Plugins.Omp.UI.OmpUI.ExtensionsProfileLine(OmpLaunch.Profile));

            Fixture(home, workspace);
            Find<Button>(panel, "OmpRefresh").Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => Find<Control>(panel, "OmpExtensionRow").Count >= 8);
            Require(Calls(home).Length == 0, "showing the tab starts no omp");
            Control RowOf(string id) => Find<Control>(panel, "OmpExtensionRow").Single(row => Equals(row.Tag, id));
            string? Offers(string id, string entry) => AgentConsistencyChecks.Entry(RowOf(id), "OmpExtensionMenu", entry).Header as string;
            Require(Find<TextBlock>(RowOf("alpha"), "OmpExtensionOff").Single().Text == "OFF" && Offers("alpha", "OmpExtensionToggle") == "Turn on", "an off plugin shows OFF and offers Turn on");
            Require(Offers("alpha", "OmpExtensionRemove") == "Uninstall…", "removing a plugin is Uninstall…, since it asks first");
            var userExtensions = Path.Combine(home, ".omp", "profiles", "tereditor", "agent", "extensions");
            Require(Offers(Path.Combine(userExtensions, "hello.ts"), "OmpExtensionRemove") == "Delete…", "a loose file offers Delete…");
            Require(Find<Button>(RowOf(Path.Combine(userExtensions, "folder-ext")), "OmpExtensionMenu").Count == 0, "a folder extension offers no deletion");
            Render(panel, "omp-capabilities-items.png");

            var cancel = Find<Button>(panel, "OmpExtensionCancel").Single();
            bool Idle() => !cancel.IsVisible && AgentConsistencyChecks.Entry(panel, "OmpExtensionAdd", "OmpExtensionAdd_plugin").IsEnabled;
            T InDialog<T>(string name) where T : Control => ((Control?)Dialog(app, "OmpExtensionDialog")!.Surface ?? Dialog(app, "OmpExtensionDialog")!).GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            // Opens the add dialog from the title row's menu, types a source when given one, and presses Install….
            void Install(string? typed)
            {
                if (Dialog(app, "OmpExtensionDialog") is null) AgentConsistencyChecks.Choose(panel, "OmpExtensionAdd", "OmpExtensionAdd_plugin");
                E2eWorkspace.Until(() => Dialog(app, "OmpExtensionDialog") is not null);
                if (typed is not null) InDialog<TextBox>("OmpExtensionSource").Text = typed;
                Click(InDialog<Button>("OmpExtensionInstall"));
            }
            var result = Find<SelectableTextBlock>(panel, "OmpExtensionResult").Single();
            // An option-like source is refused before any dialog.
            Install("--force");
            E2eWorkspace.Until(() => InDialog<TextBlock>("OmpExtensionProblem") is { IsVisible: true } problem && problem.Text!.Contains("option", StringComparison.Ordinal));
            Require(Dialog(app, "OmpInstallDialog") is null && Calls(home).Length == 0, "an option-like source opens no dialog and runs nothing");

            // Cancel in the confirmation installs nothing; the dialog names the exact source and that code runs on this computer.
            Install("./my-plugin");
            E2eWorkspace.Until(() => Dialog(app, "OmpInstallDialog") is not null);
            var words = DialogText(Dialog(app, "OmpInstallDialog")!);
            Require(words.Contains("Source: ./my-plugin", StringComparison.Ordinal) && words.Contains("runs its code on this computer", StringComparison.Ordinal) &&
                words.Contains("Runs: omp --profile tereditor plugin install ./my-plugin", StringComparison.Ordinal), "the confirmation names the source, the command and the risk: " + words);
            Press(app, "OmpInstallDialog", AgentConfirm.CancelName);
            E2eWorkspace.Until(() => Dialog(app, "OmpInstallDialog") is null);
            Require(Calls(home).Length == 0, "Cancel installs nothing");
            Install(null); // The add dialog kept the source.
            E2eWorkspace.Until(() => Dialog(app, "OmpInstallDialog") is not null);
            Press(app, "OmpInstallDialog", AgentConfirm.AcceptName);
            E2eWorkspace.Until(() => result.Text?.Contains("Done install ./my-plugin", StringComparison.Ordinal) == true && Idle());
            Require(LastCall(home).Words.SequenceEqual(["plugin", "install", "./my-plugin"]) && LastCall(home).Cwd == workspace, "the confirmed install ran on the host in the workspace");

            // An error from omp is shown.
            Install("fail-source");
            E2eWorkspace.Until(() => Dialog(app, "OmpInstallDialog") is not null);
            Press(app, "OmpInstallDialog", AgentConfirm.AcceptName);
            E2eWorkspace.Until(() => result.Text?.Contains("404 Not Found", StringComparison.Ordinal) == true && Idle());
            Require(result.Foreground == Ui.Danger, "a failure reads as an error");

            // Cancel stops a running install from the pane.
            Install("hang-source");
            E2eWorkspace.Until(() => Dialog(app, "OmpInstallDialog") is not null);
            Press(app, "OmpInstallDialog", AgentConfirm.AcceptName);
            E2eWorkspace.Until(() => cancel.IsVisible && !Idle() && Calls(home).Contains("hang-source", StringComparison.Ordinal));
            Click(cancel);
            E2eWorkspace.Until(() => result.Text == "Canceled." && Idle() && !cancel.IsVisible);

            // Removing asks first; the delete dialog names the path.
            var hello = Path.Combine(userExtensions, "hello.ts");
            AgentConsistencyChecks.Choose(RowOf(hello), "OmpExtensionMenu", "OmpExtensionRemove");
            E2eWorkspace.Until(() => Dialog(app, "OmpDeleteDialog") is not null);
            Require(DialogText(Dialog(app, "OmpDeleteDialog")!).Contains("Path: " + hello, StringComparison.Ordinal), "the delete confirmation names the path");
            Press(app, "OmpDeleteDialog", AgentConfirm.CancelName);
            E2eWorkspace.Until(() => Dialog(app, "OmpDeleteDialog") is null);
            Require(File.Exists(hello), "Cancel deletes nothing");
            AgentConsistencyChecks.Choose(RowOf(hello), "OmpExtensionMenu", "OmpExtensionRemove");
            E2eWorkspace.Until(() => Dialog(app, "OmpDeleteDialog") is not null);
            Press(app, "OmpDeleteDialog", AgentConfirm.AcceptName);
            E2eWorkspace.Until(() => !File.Exists(hello) && !Find<Control>(panel, "OmpExtensionRow").Any(row => Equals(row.Tag, hello)));

            AgentConsistencyChecks.Choose(RowOf("linked-tool"), "OmpExtensionMenu", "OmpExtensionRemove");
            E2eWorkspace.Until(() => Dialog(app, "OmpUninstallDialog") is not null);
            Press(app, "OmpUninstallDialog", AgentConfirm.AcceptName);
            E2eWorkspace.Until(() => !Find<Control>(panel, "OmpExtensionRow").Any(row => Equals(row.Tag, "linked-tool")) && Idle());
            Require(LastCall(home).Words.SequenceEqual(["plugin", "uninstall", "linked-tool"]), "the confirmed uninstall ran");

            // Turn on needs no confirmation: it only edits omp's records.
            AgentConsistencyChecks.Choose(RowOf("alpha"), "OmpExtensionMenu", "OmpExtensionToggle");
            E2eWorkspace.Until(() => LastCall(home).Words.SequenceEqual(["plugin", "enable", "alpha"]) && Idle());
            Console.WriteLine("PASS omp extensions UI: profile line, rows, refused option, install with confirmation and cancel, error shown, running install canceled, delete and uninstall confirmed, turn on");
        }
        finally
        {
            app.Dispose();
            terminals.Dispose();
            Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable(OmpHost.HomeVariable, previousHome);
            foreach (var (name, value) in savedVariables) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static string? AutomationName(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static DialogWindow? Dialog(E2eWorkspace app, string tag)
    {
        Dispatcher.UIThread.RunJobs();
        return DialogWindow.On(app.Window).OfType<DialogWindow>().FirstOrDefault(dialog => Equals(dialog.Tag, tag));
    }

    private static Control Surface(DialogWindow dialog) => dialog.Surface ?? (Control)dialog;

    private static string DialogText(DialogWindow dialog) => string.Join("\n", Surface(dialog).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));

    private static void Press(E2eWorkspace app, string tag, string name) =>
        Click(Surface(Dialog(app, tag)!).GetVisualDescendants().OfType<Button>().Single(button => button.Name == name));

    // The pane as drawn, cut from the window's frame; uploaded with the job as the tab's picture.
    private static void Render(Control panel, string name)
    {
        // Tall enough that the whole list is in the picture.
        var window = TopLevel.GetTopLevel(panel) as Window;
        if (window is { Height: < 1400 }) window.Height = 1400;
        Dispatcher.UIThread.RunJobs();
        window?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var top = TopLevel.GetTopLevel(panel)!;
        using var frame = top.CaptureRenderedFrame();
        Require(frame is not null, "the window rendered");
        var origin = panel.TranslatePoint(default, top)!.Value;
        var scale = frame!.PixelSize.Width / top.ClientSize.Width;
        var rect = new PixelRect((int)(origin.X * scale), (int)(origin.Y * scale), (int)(panel.Bounds.Width * scale), (int)(panel.Bounds.Height * scale))
            .Intersect(new PixelRect(frame.PixelSize));
        var path = CheckRoot.Artifact("omp-extensions", name);
        using (var cropped = new RenderTargetBitmap(rect.Size, frame.Dpi))
        {
            using (var drawing = cropped.CreateDrawingContext())
                drawing.DrawImage(frame, new Rect(rect.X, rect.Y, rect.Width, rect.Height), new Rect(0, 0, rect.Width, rect.Height));
            cropped.Save(path, PngBitmapEncoderOptions.Default);
        }
        Console.WriteLine("RENDER " + path);
    }

    private static List<T> Find<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs();
        (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return [.. new[] { scope }.Concat(scope.GetLogicalDescendants()).OfType<T>().Where(item => item.Name == name)];
    }
}