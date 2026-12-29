using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;

namespace Tereditor.Checks;

/// <summary>Host state parity: the same changes through direct and WebSocket RPC adapters yield the same snapshots, broadcasts and files.</summary>
internal static class StateChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Folders added to the host's tool PATH: absolute on the host's platform, one per line.
    private static readonly string ExtraPath = OperatingSystem.IsWindows() ? "C:\\Tools\\bin\nD:\\Sdk\\bin" : "/opt/tools/bin\n/srv/sdk/bin";

    private static string Describe(HostState state) => string.Join("|",
        state.Settings.ToString(),
        string.Join(",", state.Projects), string.Join(",", state.RecentProjects),
        string.Join(",", state.WorkspaceLabels.OrderBy(entry => entry.Key).Select(entry => entry.Key + "=" + entry.Value)),
        string.Join(",", state.WorkspaceBases.OrderBy(entry => entry.Key).Select(entry => entry.Key + "=" + entry.Value)),
        string.Join(",", state.WorkspaceDiffBases.OrderBy(entry => entry.Key).Select(entry => entry.Key + "=" + entry.Value)),
        string.Join(",", state.PluginSettings.OrderBy(entry => entry.Key).Select(entry => entry.Key + "=" + entry.Value.GetRawText())),
        string.Join(",", state.PluginPaths), state.Platform.ToString(), state.HomeDirectory,
        string.Join(",", state.GlobalChats.Select(chat => chat.Key + "=" + chat.Title)));

    internal static async Task Run(string root)
    {
        var legacyFrame = new Tereditor.UI.Docking.LayoutSession();
        legacyFrame.SwitchWorkspace(root);
        legacyFrame.Open(new("kept", "Kept", "file", "kept.txt"), true);
        var legacyBottom = new Tereditor.UI.Docking.DockGroup { Region = "bottom" };
        legacyFrame.State.Groups.Add(legacyBottom);
        legacyFrame.View.Documents[legacyBottom.Id] =
        [
            new("terminal:initial", "Terminal 1", "terminal"),
            new("bottom-file", "Bottom file", "file", "bottom.txt"),
            new("bottom-diff", "Bottom diff", "diff", "bottom.txt", Scope: "all", Comparison: "main"),
            new("kept", "Duplicate", "file", "kept.txt")
        ];
        legacyFrame.View.Selected[legacyBottom.Id] = "bottom-diff";
        legacyFrame.View.Panes[legacyBottom.Id] = [new() { Id = "old-pane", TabIds = ["bottom-file", "bottom-diff"], Weights = [.3, .7] }];
        legacyFrame.State.ToolRestore["review"] = legacyBottom.Id;
        legacyFrame.State.ToolRestorePositions["review"] = 0;
        var profilePath = Path.Combine(root, "retired-bottom-profile");
        Directory.CreateDirectory(profilePath);
        File.WriteAllText(Path.Combine(profilePath, "profile.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Windows = new[] { new { Layout = legacyFrame.State, LastProject = root } },
            Preferences = new { ThemeMode = "fixed" }
        }));
        var restored = new Tereditor.UI.State.ProfileStore(profilePath).Data;
        {
            var frame = restored.Windows[0].Layout;
            var center = frame.Center.Leaves().First();
            var view = frame.Workspaces[root];
            Require(frame.Groups.All(group => group.Region != "bottom") && view.Documents.Values.SelectMany(tabs => tabs).Select(tab => tab.Id).SequenceEqual(["kept", "bottom-file", "bottom-diff"]),
                "Loading an old window must migrate bottom files and diffs without duplicate tabs or terminal placements.");
            Require(view.Selected[center] == "kept" && view.Panes[center].Single().Weights.SequenceEqual([.3, .7]) && !frame.ToolRestore.ContainsKey("review"),
                "Bottom migration must preserve center selection and document panes without obsolete tool restore entries.");
            var before = System.Text.Json.JsonSerializer.Serialize(frame);
            frame.RemoveBottomZone();
            Require(System.Text.Json.JsonSerializer.Serialize(frame) == before, "Bottom migration must be idempotent.");
        }
        var emptyCenter = legacyFrame.State.Copy();
        var emptyView = emptyCenter.Workspaces[root];
        var emptyCenterId = emptyCenter.Center.Leaves().First();
        emptyView.Documents[emptyCenterId].Clear();
        emptyView.Selected.Remove(emptyCenterId);
        emptyCenter.RemoveBottomZone();
        Require(emptyView.Selected[emptyCenterId] == "bottom-diff", "A migrated bottom document selection must survive when the center has no selection.");

        var splitProfile = Path.Combine(root, "center-split-profile");
        Directory.CreateDirectory(splitProfile);
        var splitLayout = LayoutChecks.LegacyCenterSplit();
        File.WriteAllText(Path.Combine(splitProfile, "profile.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Windows = new[] { new { Layout = splitLayout, LastProject = root } },
            Preferences = new { ThemeMode = "fixed" }
        }));
        var reloaded = new Tereditor.UI.State.ProfileStore(splitProfile).Data;
        {
            var frame = reloaded.Windows[0].Layout;
            var center = frame.Center.GroupId;
            Require(frame.Center.IsLeaf && center == splitLayout.Center.Leaves().First() &&
                frame.Workspaces["one"].Documents[center].Select(tab => tab.Id).SequenceEqual(["a", "p", "b", "c", "q", "t"]) &&
                frame.Workspaces["one"].Panes[center].Single().TabIds.SequenceEqual(["b", "c"]) &&
                frame.Workspaces["two"].Documents[center].Single().Id == "z",
                "Loading a window with a split main column must keep every tab in one group with its tab groups.");
        }

        // Fixed theme mode keeps these stores off the bundled theme catalogue, which needs a running Avalonia platform.
        Directory.CreateDirectory(Path.Combine(root, "tab-mode-migration"));
        File.WriteAllText(Path.Combine(root, "tab-mode-migration", "profile.json"), """{ "Preferences": { "ThemeMode": "fixed" } }""");
        var migratedProfile = new Tereditor.UI.State.ProfileStore(Path.Combine(root, "tab-mode-migration"));
        migratedProfile.Data.StateMigrated = true;
        migratedProfile.Data.Preferences.VerticalCenterTabs = true;
        migratedProfile.Data.Preferences.VerticalTabsInProjects = true;
        // The state file already exists: the old all-fields migration must not need to run again.
        Directory.CreateDirectory(migratedProfile.DirectoryPath);
        File.WriteAllText(Path.Combine(migratedProfile.DirectoryPath, HostStateStore.FileName), "{\"Settings\":{\"ThemeMode\":\"fixed\"}}\n");
        var migratedStore = migratedProfile.OpenState();
        Require(migratedStore.Current.Settings.VerticalCenterTabs == true && migratedStore.Current.Settings.VerticalTabsInProjects == true,
            "An already migrated desktop profile must seed the host's previously unset tab mode.");
        await migratedStore.ChangeAsync([HostStateChange.Setting("vertical-tabs", "false")]);
        Require(migratedProfile.OpenState().Current.Settings.VerticalCenterTabs == false,
            "Local fallback preferences must never overwrite a host's saved tab mode.");
        var fallback = new Tereditor.UI.State.Preferences { VerticalCenterTabs = true, VerticalTabsInProjects = true };
        using var olderSubscription = new Tereditor.UI.State.SharedState(new LocalStateAdapter(new HostStateStore(null)), fallback, new HostState { Settings = new() { ThemeMode = "fixed" } });
        Require(fallback.VerticalCenterTabs && fallback.VerticalTabsInProjects, "Older hosts must retain local tab-mode preferences.");
        var browserPreferences = new Tereditor.UI.State.Preferences();
        using var browserSubscription = new Tereditor.UI.State.SharedState(new LocalStateAdapter(migratedStore), browserPreferences, migratedStore.Current);
        Require(!browserPreferences.VerticalCenterTabs && browserPreferences.VerticalTabsInProjects,
            "A browser's fresh preferences must inherit both saved host tab-mode fields, including false.");
        // Grouping workspaces under their creator is one host value: the host's first load takes the profile's, and after that the profile is only the older-host fallback.
        Directory.CreateDirectory(Path.Combine(root, "grouping-migration"));
        File.WriteAllText(Path.Combine(root, "grouping-migration", "profile.json"), """{ "Preferences": { "ThemeMode": "fixed", "GroupWorkspacesUnderCreator": true } }""");
        var groupingProfile = new Tereditor.UI.State.ProfileStore(Path.Combine(root, "grouping-migration"));
        var groupingStore = groupingProfile.OpenState();
        Require(groupingStore.Current.Settings.GroupWorkspacesUnderCreator == true, "A new host takes the grouping from the profile of the machine that runs it.");
        await groupingStore.ChangeAsync([HostStateChange.Setting("group-workspaces-under-creator", "false")]);
        Require(groupingProfile.OpenState().Current.Settings.GroupWorkspacesUnderCreator == false && groupingProfile.Data.Preferences.GroupWorkspacesUnderCreator,
            "The profile seeds the host once: a later host value is not overwritten, and the profile keeps its own for older hosts.");
        var hostFollowing = new Tereditor.UI.State.Preferences { GroupWorkspacesUnderCreator = true };
        using (var followed = new Tereditor.UI.State.SharedState(new LocalStateAdapter(groupingStore), hostFollowing, groupingStore.Current))
        {
            Require(!hostFollowing.GroupsUnderCreator && hostFollowing.GroupWorkspacesUnderCreator, "Against a host that serves it, the rail follows the host's value, not the profile's.");
            followed.Start();
            await groupingStore.ChangeAsync([HostStateChange.Setting("group-workspaces-under-creator", "true")]);
            for (var attempt = 0; attempt < 200 && !hostFollowing.GroupsUnderCreator; attempt++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); await Task.Delay(25); }
            Require(hostFollowing.GroupsUnderCreator, "A change of the host's value reaches the preferences on the broadcast.");
        }
        var oldHostGrouping = new Tereditor.UI.State.Preferences { GroupWorkspacesUnderCreator = true };
        using (new Tereditor.UI.State.SharedState(new LocalStateAdapter(new HostStateStore(null)), oldHostGrouping, new HostState { Settings = new() { ThemeMode = "fixed" } }))
            Require(oldHostGrouping.HostGroupWorkspacesUnderCreator is null && oldHostGrouping.GroupsUnderCreator, "A host below protocol 25 serves none: the rail falls back to the profile's value.");
        var accentPreferences = new Tereditor.UI.State.Preferences();
        using var accentSubscription = new Tereditor.UI.State.SharedState(new LocalStateAdapter(new HostStateStore(null)), accentPreferences, new HostState { Settings = new() { Accent = "purple" } });
        Require(accentPreferences.Accent == "purple" && new Tereditor.UI.State.Preferences().Accent.Length == 0,
            "The shared accent reaches the preferences, and the default is empty (Frog, the bundled manifests' accent).");
        using (new Tereditor.UI.State.SharedState(new LocalStateAdapter(new HostStateStore(null)), new Tereditor.UI.State.Preferences(),
            new HostState { Settings = new() { EditorFontFamily = "Fira Code", EditorLineHeight = 13 } }))
            Require(Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Family == "Fira Code" && Tereditor.Scintilla.ScintillaEditor.LineSpacing == 1.3,
                "The shared editor font family and line height reach every editor of the client.");
        using (new Tereditor.UI.State.SharedState(new LocalStateAdapter(new HostStateStore(null)), new Tereditor.UI.State.Preferences(), new HostState()))
            Require(Tereditor.Plugins.UI.Kit.Editor.EditorFonts.Family.Length == 0 && Tereditor.Scintilla.ScintillaEditor.LineSpacing == 1,
                "Unset, editors use the bundled font at its natural line height.");
        var project = Path.Combine(root, "state-project");
        var other = Path.Combine(root, "state-other");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(other);
        HostStateChange[] changes =
        [
            HostStateChange.Setting("theme", "light"), HostStateChange.Setting("theme-mode", "system"),
            HostStateChange.Setting("system-light", "light"), HostStateChange.Setting("system-dark", "high-contrast-dark"),
            HostStateChange.Setting("accent", "#3b82f6"), HostStateChange.Setting("markdown-width", "80"), HostStateChange.Setting("file-bounded", "false"),
            HostStateChange.Setting("notifications", "false"), HostStateChange.Setting("window-decorations", "client"), HostStateChange.Setting("file-type-icons", "false"), HostStateChange.Setting("file-type-icon-style", "material"), HostStateChange.Setting("terminal-notifications", "false"), HostStateChange.Setting("bell-features", "title, system"),
            HostStateChange.Setting("terminal-hidden-chips", "model, env/env-mise,model"), HostStateChange.Setting("group-workspaces-under-creator", "true"), HostStateChange.Setting("agent-icons-colored", "true"), HostStateChange.Setting("global-tabs", "true"), HostStateChange.OpenGlobalChat("claude", "chat", "Global chat"),
            HostStateChange.Setting("vertical-tabs", "true"), HostStateChange.Setting("tabs-in-projects", "false"),
            HostStateChange.Setting("editor-indent-tabs", "true"), HostStateChange.Setting("editor-detect-indent", "false"), HostStateChange.Setting("editor-zoom-gestures", "false"),
            HostStateChange.Setting("editor-soft-wrap", "true"), HostStateChange.Setting("diff-soft-wrap", "true"),
            HostStateChange.Setting("onboarding-done", "true"), HostStateChange.Setting("default-agent", "codex"), HostStateChange.Setting("changes-outline-width", "340"), HostStateChange.Setting("extra-path", ExtraPath),
            HostStateChange.Setting("editor-font-family", " Fira Code "), HostStateChange.Setting("editor-line-height", "15"),
            HostStateChange.Setting("custom-highlighting", """[{"Name":"Example","Scope":"source.example","Patterns":["*.example"],"Grammar":"{\"scopeName\":\"source.example\",\"patterns\":[]}"}]"""),
            HostStateChange.OpenProject(project), HostStateChange.OpenProject(other), HostStateChange.CloseProject(other),
            HostStateChange.Label(Path.Combine(project + "-worktrees", "workspace-1"), "Shared name"),
            HostStateChange.DiffBase(Path.Combine(project + "-worktrees", "workspace-1"), "origin/release"),
            HostStateChange.PluginSettings("probe", """{"size":1}"""), HostStateChange.PluginSettings("other", """{"kept":true}"""),
            HostStateChange.PluginSettings("probe", """{"enabled":false}"""), HostStateChange.PluginPaths([Path.Combine(root, "state-plugins")])
        ];

        var localDirectory = Path.Combine(root, "state-local");
        var local = new LocalStateAdapter(new HostStateStore(localDirectory));
        var remoteDirectory = Path.Combine(root, "state-remote");
        await using var server = RemoteServer.Create(root, IPAddress.Loopback, 0, "state-test", remoteDirectory);
        await server.StartAsync();
        var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var remote = new RemoteStateAdapter(new Uri(address), "state-test");

        foreach (var (name, service) in new (string, IHostStateService)[] { ("local", local), ("remote", remote) })
        {
            using var watch = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var stream = service.WatchAsync(watch.Token).GetAsyncEnumerator(watch.Token);
            Require(await stream.MoveNextAsync() && stream.Current.Projects.Count == 0, $"A {name} watcher first receives the current snapshot.");
            var changed = await service.ChangeAsync(changes);
            // Other host publishers (the plugin runtime's roster) are atomic changes of their own and may land on either side of this one;
            // a slow watcher gets only the latest snapshot, which then still carries this whole change.
            HostState? seen = null;
            while (seen is null || seen.Revision < changed.Revision)
            {
                Require(await stream.MoveNextAsync(), $"A {name} watcher stopped before the change arrived.");
                seen = stream.Current;
            }
            Require(seen.Revision == changed.Revision ? Describe(seen) == Describe(changed) : seen.Settings.Theme == changed.Settings.Theme && seen.PluginPaths.SequenceEqual(changed.PluginPaths) && seen.Projects.SequenceEqual(changed.Projects),
                $"A {name} watcher receives one snapshot per atomic change.");
            try
            {
                await service.ChangeAsync([HostStateChange.Setting("file-width", "39")]);
                throw new InvalidOperationException($"The {name} host accepted an invalid width.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            foreach (var bad in new[] { "#3B82F6", "#3b82f", "blue!", "rgb(0,0,0)", "Blue" })
                try
                {
                    await service.ChangeAsync([HostStateChange.Setting("accent", bad)]);
                    throw new InvalidOperationException($"The {name} host accepted the accent {bad}.");
                }
                catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            foreach (var (key, bad) in new[] { ("editor-line-height", "9"), ("editor-line-height", "21"), ("editor-line-height", "1.5"), ("editor-font-family", "Mono\nFont"), ("editor-indent-tabs", "yes"), ("editor-zoom-gestures", "yes"), ("group-workspaces-under-creator", "yes"), ("agent-icons-colored", "yes"), ("changes-outline-width", "159"), ("changes-outline-width", "1201"), ("changes-outline-width", "-5"), ("changes-outline-width", "wide"), ("changes-outline-width", "1.5"), ("extra-path", "relative/bin") })
                try
                {
                    await service.ChangeAsync([HostStateChange.Setting(key, bad)]);
                    throw new InvalidOperationException($"The {name} host accepted {key} = {bad}.");
                }
                catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            try
            {
                await service.ChangeAsync([HostStateChange.Setting("terminal-hidden-chips", "model,bad\u0001id")]);
                throw new InvalidOperationException($"The {name} host accepted a hidden chip id with a control character.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            try
            {
                await service.ChangeAsync([HostStateChange.Setting("window-decorations", "wayland")]);
                throw new InvalidOperationException($"The {name} host accepted an unknown window decorations value.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            foreach (var (key, bad) in new[] { ("default-agent", "Not An Id"), ("default-agent", "../codex"), ("onboarding-done", "yes") })
                try
                {
                    await service.ChangeAsync([HostStateChange.Setting(key, bad)]);
                    throw new InvalidOperationException($"The {name} host accepted {key} = {bad}.");
                }
                catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            try
            {
                await service.ChangeAsync([HostStateChange.DiffBase(project, "--output=x")]);
                throw new InvalidOperationException($"The {name} host stored an option-shaped review target.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            watch.Cancel();
            try
            {
                await service.ChangeAsync([HostStateChange.Setting("custom-highlighting", """[{"Scope":"broken"}]""")]);
                throw new InvalidOperationException($"The {name} host accepted malformed custom highlighting.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            // The syntax a user picked for one file: kept per absolute path, forgotten by an empty value, bounded.
            var picked = Path.Combine(root, "picked.canvas");
            var forgotten = Path.Combine(root, "forgotten.base");
            await service.ChangeAsync([HostStateChange.Setting("file-language:" + picked, "source.yaml"), HostStateChange.Setting("file-language:" + forgotten, "plain")]);
            await service.ChangeAsync([HostStateChange.Setting("file-language:" + forgotten, "")]);
            var languages = (await service.GetStateAsync()).Settings.FileLanguages;
            Require(languages.Contains("picked.canvas", StringComparison.Ordinal) && languages.Contains("source.yaml", StringComparison.Ordinal) && !languages.Contains("forgotten.base", StringComparison.Ordinal),
                $"The {name} host did not keep one file's syntax and forget the other.");
            foreach (var bad in new[] { "file-language:relative.txt", "file-language:" + picked + "\u0000" })
            {
                try
                {
                    await service.ChangeAsync([HostStateChange.Setting(bad, "source.json")]);
                    throw new InvalidOperationException($"The {name} host accepted the file syntax key {bad}.");
                }
                catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            }
            try
            {
                await service.ChangeAsync([HostStateChange.Setting("file-language:" + picked, new string('x', 201))]);
                throw new InvalidOperationException($"The {name} host accepted an oversized syntax name.");
            }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
            await service.ChangeAsync(Enumerable.Range(0, 520).Select(index => HostStateChange.Setting("file-language:" + Path.Combine(root, $"many{index:D3}.txt"), "source.json")).ToArray());
            var capped = (await service.GetStateAsync()).Settings.FileLanguages;
            Require(System.Text.Json.JsonDocument.Parse(capped).RootElement.EnumerateObject().Count() == 500 && capped.Contains("many519.txt", StringComparison.Ordinal), $"The {name} host did not cap the per-file syntax list at 500.");
            await service.ChangeAsync(System.Text.Json.JsonDocument.Parse(capped).RootElement.EnumerateObject().Select(entry => HostStateChange.Setting("file-language:" + entry.Name, "")).ToArray());
            Require((await service.GetStateAsync()).Settings.FileLanguages.Length == 0, $"The {name} host kept per-file syntax after every entry was forgotten.");
        }
        var expected = Describe(await local.GetStateAsync());
        Require(expected == Describe(await remote.GetStateAsync()), "Local and remote hosts must apply the same changes identically.");
        var state = await local.GetStateAsync();
        Require(state.Settings.CustomHighlighting.Contains("source.example", StringComparison.Ordinal), "Custom highlighting did not persist through the host.");
        Require(state.Settings is
        {
            Theme: "light", ThemeMode: "system", SystemDark: "high-contrast-dark", Accent: "#3b82f6", MarkdownLineWidth: 80, FileLineWidthBounded: false, NotificationsEnabled: false, FileTypeIconsEnabled: false, FileTypeIconStyle: "material", WindowDecorations: "client", TerminalNotificationsEnabled: false, BellFeatures: "system,title",
            EditorIndentWithTabs: true, EditorDetectIndent: false, EditorZoomGestures: false, EditorSoftWrap: true, DiffSoftWrap: true, EditorFontFamily: "Fira Code", EditorLineHeight: 15, TerminalHiddenChips: "env/env-mise,model", GroupWorkspacesUnderCreator: true, AgentIconsColored: true, GlobalTabs: true, OnboardingDone: true, DefaultAgent: "codex", ChangesOutlineWidth: 340
        } && state.Settings.ExtraPath == ExtraPath &&
            state.Projects.SequenceEqual([project]) && state.RecentProjects.SequenceEqual([other]),
            "Changes apply in order: closing moves a project to the recents.");
        Require(new HostStateStore(localDirectory).Current.Settings.TerminalHiddenChips == "env/env-mise,model" && new HostSettings().TerminalHiddenChips.Length == 0,
            "The hidden terminal chips persist as distinct ids in order, and a fresh host hides none.");
        Require(new HostStateStore(localDirectory).Current.Settings.AgentIconsColored && (await remote.GetStateAsync()).Settings.AgentIconsColored && !new HostSettings().AgentIconsColored,
            "Colored agent icons persist and reach a remote client; a fresh host draws them plain.");
        Require(new HostStateStore(localDirectory).Current.Settings.ChangesOutlineWidth == 340 && (await remote.GetStateAsync()).Settings.ChangesOutlineWidth == 340 && new HostSettings().ChangesOutlineWidth == 0,
            "The Changes file tree's width persists and reaches a remote client; a fresh host serves 0, the default.");
        Require(new HostStateStore(localDirectory).Current.Settings is { OnboardingDone: true, DefaultAgent: "codex" } && (await remote.GetStateAsync()).Settings is { OnboardingDone: true, DefaultAgent: "codex" } &&
            new HostSettings() is { OnboardingDone: false, DefaultAgent: "" },
            "The first-run guide's flag and the default agent persist and reach a remote client; a fresh host has neither.");
        Require(new HostStateStore(localDirectory).Current.Settings.GroupWorkspacesUnderCreator == true && (await remote.GetStateAsync()).Settings.GroupWorkspacesUnderCreator == true &&
            new HostStateStore(Path.Combine(root, "state-grouping-default")).Current.Settings.GroupWorkspacesUnderCreator == false && new HostSettings().GroupWorkspacesUnderCreator is null,
            "The shared grouping under creators persists and reaches a remote client; a fresh host starts it off.");
        Require(state.PluginSettings["probe"].GetRawText() == """{"size":1,"enabled":false}""" && state.PluginSettings["other"].GetRawText() == """{"kept":true}""" &&
            state.PluginPaths.Single().EndsWith("state-plugins", StringComparison.Ordinal) && state.Platform is not null,
            "Plugin namespaces merge member by member, roots replace, and the host names its platform.");
        var homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Require(state.HomeDirectory == homeFolder && (await remote.GetStateAsync()).HomeDirectory == homeFolder,
            "The host names its own home folder and a remote client receives it over the wire.");
        Require(Describe(new HostStateStore(localDirectory).Current) == expected && Describe(new HostStateStore(remoteDirectory).Current) == expected,
            "Both hosts persist their state beside themselves.");
        var remoteRecords = (await remote.GetStateAsync()).ProjectRecords;
        Require(state.ProjectRecords.Select(record => (record.Path, record.Slug)).Order().SequenceEqual(remoteRecords.Select(record => (record.Path, record.Slug)).Order()) &&
            state.ProjectRecords.Count == 2 && remoteRecords.All(record => record.Id.Length > 0 && record.LastOpened > 0),
            "Project records must reach remote clients with their identity.");
        var localShake = await local.GetHandshakeAsync();
        var remoteShake = await remote.GetHandshakeAsync();
        Require(localShake == remoteShake && localShake.ProtocolVersion == HostProtocol.Current, "Local and remote handshakes must match.");
        // Every feature version is one this host speaks, so a client never waits for a feature the host announces it lacks.
        var ahead = typeof(HostProtocol).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(int) && (int)field.GetRawConstantValue()! > HostProtocol.Current).Select(field => field.Name).ToArray();
        Require(ahead.Length == 0, "The protocol version is below these features: " + string.Join(", ", ahead));
        // Layout presets left the shared state (protocol 28): an older client's preset changes are refused.
        foreach (var retired in new[] { "preset-save", "preset-rename", "preset-delete" })
        {
            try { await local.ChangeAsync([new HostStateChange(retired, "Wide", "{}")]); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException($"The host accepted the retired {retired} change.");
        }
        var hosted = (HostStateStore)server.Services.GetRequiredService<IHostStateService>();
        var asking = hosted.RequestEmigrationAsync(new("emigrate-check", new(project, "terminal:agent"), other, "Asked for a new workspace"), CancellationToken.None);
        Require((await remote.GetStateAsync()).PendingEmigrations.SingleOrDefault() == new TerminalEmigrationRequest("emigrate-check", new(project, "terminal:agent"), other, "Asked for a new workspace"),
            "A pending emigration reaches a remote client whole.");
        await remote.ChangeAsync([HostStateChange.AnswerEmigration("emigrate-check", false)]);
        Require(!await asking && (await remote.GetStateAsync()).PendingEmigrations.Count == 0, "A remote client's denial settles the request and clears it.");
        using var wrong = new RemoteStateAdapter(new Uri(address), "wrong-token");
        try { await wrong.GetHandshakeAsync(); throw new InvalidOperationException("A wrong token must not learn the protocol version."); }
        catch (Tereditor.Host.Protocol.RpcException error) when (error.StatusCode is Tereditor.Host.Protocol.StatusCode.Unauthenticated or Tereditor.Host.Protocol.StatusCode.PermissionDenied) { }
        Require(new HostHandshake(0, "").Supports(0) && !new HostHandshake(0, "").Supports(1) && new HostHandshake(2, "").Supports(2) && new HostHandshake(3, "").Supports(2),
            "A handshake supports features introduced at or below its version.");
        Require(!HostCapabilities.Supports(null, 0) && !HostCapabilities.Supports(0, 1) && HostCapabilities.Supports(1, 1) && HostCapabilities.Supports(2, 1),
            "No handshake or a lower version is unsupported; equal or greater is supported.");
        await using (var oldHost = await OldHost.StartAsync())
        {
            using var legacy = new RemoteStateAdapter(new Uri(oldHost.Address), "state-test");
            var shake = await legacy.GetHandshakeAsync();
            Require(shake.ProtocolVersion == 0 && !HostCapabilities.Supports(shake.ProtocolVersion, 1), "A host without the handshake reports version 0.");
            using var olderProject = new RemoteProjectAdapter(new Uri(oldHost.Address), "state-test");
            Require(await olderProject.GetWorkspaceSizeAsync(root) is null && await olderProject.GetBranchStatusAsync(false) is null, "An older host offers no workspace size and no branch status.");
        }
        Console.WriteLine("PASS host handshake matches locally and remotely, rejects bad tokens and maps an older host to version 0");

        await WorkspaceListing(root);

        // Recents hide folders that no longer exist or became files, without forgetting them.
        var recents = new HostStateStore(Path.Combine(root, "state-recents"));
        var gone = Path.Combine(root, "state-gone");
        var replaced = Path.Combine(root, "state-replaced");
        Directory.CreateDirectory(gone);
        Directory.CreateDirectory(replaced);
        await recents.ChangeAsync([.. new[] { gone, replaced, other }.SelectMany(path => new[] { HostStateChange.OpenProject(path), HostStateChange.CloseProject(path) })]);
        Require(recents.Current.RecentProjects.SequenceEqual([other, replaced, gone]), "Closed projects are recent, newest first.");
        Directory.Delete(gone);
        Directory.Delete(replaced);
        File.WriteAllText(replaced, "");
        Require(recents.Current.RecentProjects.SequenceEqual([other]), "Recents stop listing a folder that is gone or became a file.");
        Directory.CreateDirectory(gone);
        // A folder seen missing is remembered for FolderProbe.Remember; the watcher or opening the folder looks again at once.
        FolderProbe.Forget(gone);
        Require(recents.Current.RecentProjects.SequenceEqual([other, gone]), "A restored folder returns to recents in its place.");

        // Open projects and their workspaces hide the same way: a deleted folder leaves the rail, a restored one returns.
        var rail = new HostStateStore(Path.Combine(root, "state-rail"));
        var staying = Directory.CreateDirectory(Path.Combine(root, "state-staying")).FullName;
        var vanishing = Directory.CreateDirectory(Path.Combine(root, "state-vanishing")).FullName;
        var vanishingTree = Directory.CreateDirectory(Path.Combine(root, "state-vanishing-tree")).FullName;
        await rail.ChangeAsync([HostStateChange.OpenProject(staying), HostStateChange.OpenProject(vanishing)]);
        rail.ChangeWorkspaces(_ => [new("s", staying, WorkspaceKinds.Default, staying, "main", "main"), new("v", vanishing, WorkspaceKinds.Default, vanishing, "main", "main"),
            new("t", staying, WorkspaceKinds.Managed, vanishingTree, "tree", "main")]);
        Directory.Delete(vanishingTree);
        Require(rail.Current.Workspaces.Select(workspace => workspace.Id).SequenceEqual(["s", "v"]), "A workspace whose folder is gone leaves the rail.");
        Directory.Delete(vanishing);
        Require(rail.Current.Projects.SequenceEqual([staying]) && rail.Current.Workspaces.Select(workspace => workspace.Id).SequenceEqual(["s"]),
            "A project whose folder is gone leaves the rail with its workspaces.");
        Directory.CreateDirectory(vanishing);
        FolderProbe.Forget(vanishing);
        Require(rail.Current.Projects.SequenceEqual([vanishing, staying]), "A restored project folder returns to the rail.");

        // Sessions end with the app; a persisted agent record whose workspace folder is gone can never resume, so a load drops it.
        var agentsDirectory = Path.Combine(root, "state-agents");
        var living = Directory.CreateDirectory(Path.Combine(root, "state-agents-living")).FullName;
        var vanished = Directory.CreateDirectory(Path.Combine(root, "state-agents-vanished")).FullName;
        var agents = new HostStateStore(agentsDirectory);
        agents.SetTerminalAgent(new(living, "tab"), new("claude", "claude"));
        agents.SetTerminalAgent(new(vanished, "tab"), new("claude", "claude"));
        Directory.Delete(vanished);
        Require(new HostStateStore(agentsDirectory).Current.TerminalAgents.Select(agent => agent.Terminal.WorkspaceId).SequenceEqual([living]),
            "Loading state forgets agent records of workspaces whose folder is gone.");
        Console.WriteLine("PASS host state changes, broadcasts, validation and persistence match locally and over WebSocket RPC");
    }

    /// <summary>A WebSocket RPC host that serves no state methods, like a build that predates the handshake.</summary>
    private sealed class OldHost : IAsyncDisposable
    {
        private readonly Microsoft.AspNetCore.Builder.WebApplication app;
        private OldHost(Microsoft.AspNetCore.Builder.WebApplication app, string address) { this.app = app; Address = address; }
        internal string Address { get; }

        internal static async Task<OldHost> StartAsync()
        {
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
            builder.Logging.ClearProviders();
            var app = builder.Build();
            app.UseWebSockets();
            app.Run(async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync(RpcWire.Subprotocol);
                await using var peer = new RpcPeer(socket, (stream, _) => stream.Finish(new RpcException(new(StatusCode.Unimplemented, "Unknown operation."))).AsTask());
                await peer.Completion;
            });
            await app.StartAsync();
            return new(app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    // Any known project's workspaces, from any session, identically over WebSocket RPC; never an arbitrary folder.
    private static async Task WorkspaceListing(string root)
    {
        var repository = E2E.IsolatedGit.Repository(Path.Combine(root, "listing-repo"));
        var linked = Path.Combine(root, "listing-repo-worktrees", "feature");
        E2E.IsolatedGit.Run(repository, "worktree", "add", "-b", "feature", linked);
        var plain = Path.Combine(root, "listing-plain") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(plain);
        var stranger = Path.Combine(root, "listing-stranger");
        Directory.CreateDirectory(stranger);
        var directory = Path.Combine(root, "listing-state");
        await using var server = RemoteServer.Create(plain, IPAddress.Loopback, 0, "listing-test", directory);
        await server.StartAsync();
        var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var state = new RemoteStateAdapter(new Uri(address), "listing-test");
        await state.ChangeAsync([HostStateChange.OpenProject(repository), HostStateChange.OpenProject(plain)]);
        var store = new HostStateStore(directory);
        IProjectServices local = new LocalProjectAdapter(new ProjectServices(plain, store));
        using var remote = new RemoteProjectAdapter(new Uri(address), "listing-test");
        await remote.OpenProjectAsync(plain);
        foreach (var (service, label) in new[] { (local, "local"), ((IProjectServices)remote, "remote") })
        {
            var trees = (await service.ListWorkspacesAsync(repository)).Workspaces;
            Require(trees.Count == 2 && trees[0] is { Kind: WorkspaceKinds.Default, Branch: "main" } && trees[0].Path == repository && trees[1].Path == linked && trees[1].Branch == "feature",
                $"A {label} session lists another project's worktrees, main first.");
            var workspace = await service.OpenProjectAsync(plain);
            Require((await service.ListWorkspacesAsync(plain)).Workspaces is [{ Kind: WorkspaceKinds.Default, Branch: "" } plainWorkspace] && plainWorkspace.Path == workspace.RootPath,
                $"A {label} plain folder with a trailing separator lists its mounted workspace identity.");
            var withoutSeparator = Path.TrimEndingDirectorySeparator(plain);
            Require((await service.ListWorkspacesAsync(withoutSeparator)).Workspaces.Single().Path == withoutSeparator,
                $"A {label} known folder also authorizes the same path without its trailing separator.");
            try { await service.ListWorkspacesAsync(stranger); throw new InvalidOperationException($"A {label} host listed a folder that is not its project."); }
            catch (Exception error) when (error is UnauthorizedAccessException or Tereditor.Host.Protocol.RpcException) { }
        }
        Directory.Delete(linked, recursive: true);
        foreach (var service in new[] { local, remote })
        {
            Require((await service.ListWorkspacesAsync(repository)).Workspaces.All(tree => tree.Path != linked), "A deleted checkout must not remain in the host workspace catalog.");
            await service.OpenProjectAsync(repository);
            Require((await service.GetGitAsync()).Worktrees.All(tree => tree.Path != linked), "Git snapshots must omit deleted checkout directories too.");
        }
    }
}