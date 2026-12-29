using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Env;
using Tereditor.Plugins.Env.Host;
using Tereditor.Plugins.Isolation;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Docking;


using PluginDisposer = Tereditor.Plugins.Api.Host.PluginDisposer;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The global tabs (<c>--global-tabs</c>): terminals and agent chats above all projects, started in the home folder. The host half
/// proves that the home folder never becomes a project or workspace through them; the UI half drives the strip.
/// </summary>
internal static partial class GlobalTabsChecks
{
    private const string Terminal = GlobalTabs.TerminalPrefix + "1-check";

    /// <summary>A home folder of the check's own, so nothing starts in or reads the developer's. Windows names the folder itself, so there it stays.</summary>
    private sealed class Home : IDisposable
    {
        private readonly string? previous = Environment.GetEnvironmentVariable("HOME");
        internal string Path { get; }

        internal Home(string directory)
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("HOME", directory);
            Path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        public void Dispose() { if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("HOME", previous); }
    }

    private sealed record ProbeSettings;

    [JsonSerializable(typeof(ProbeSettings))]
    private sealed partial class ProbeJson : JsonSerializerContext;

    /// <summary>Records what a plugin with every host member hears of projects, workspaces and environments.</summary>
    private sealed class Probe : PluginHostModule
    {
        internal static readonly PluginManifest Manifest = new("probe-global-tabs", "Probe", "stack-line", "0.1.0", PluginApi.Generation, 1) { EnabledByDefault = true, Host = "Tereditor.Checks.dll" };
        private static readonly PluginContract ProbeContract = PluginContract.Create<ProbeSettings>("probe-global-tabs", 1, [], [], ProbeJson.Default);
        internal IPluginHostContext? Context;
        internal List<string> Heard { get; } = [];
        public override PluginContract Contract => ProbeContract;

        public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
        {
            Context = context;
            context.OnWorkspace(change => { lock (Heard) Heard.Add("event " + change); });
            context.WorkspaceEnvironmentStep("probe-global", (edit, _) =>
            {
                lock (Heard) Heard.Add("environment " + edit.Directory);
                edit.Set("PROBE_ENVIRONMENT", "contributed");
                return ValueTask.CompletedTask;
            });
            return ValueTask.FromResult<PluginDisposer?>(null);
        }

        internal string[] About(string folder) { lock (Heard) return [.. Heard.Where(line => line.Contains(folder, StringComparison.Ordinal))]; }
    }

    internal static async Task RunHost(string root)
    {
        using var home = new Home(Path.Combine(root, "home"));
        await State(Path.Combine(root, "state"), home.Path);
        await Boundary(Path.Combine(root, "boundary"), home.Path);
    }

    private static async Task State(string root, string home)
    {
        Require(!new HostSettings().GlobalTabs, "Global tabs are off on a fresh host.");
        var state = new HostStateStore(root);
        await state.ChangeAsync([HostStateChange.Setting("global-tabs", "true"), HostStateChange.OpenGlobalChat("claude", "one", "First"), HostStateChange.OpenGlobalChat("codex", "two", "Second"), HostStateChange.OpenGlobalChat("claude", "one", "Again")]);
        Require(state.Current.GlobalChats.Select(chat => chat.Key + "=" + chat.Title).SequenceEqual(["claude:one=First", "codex:two=Second"]), "A chat opens once, in order.");
        Require(state.Current.HomeDirectory == home && state.Current.OnlyGlobal(home) && !state.Current.OnlyGlobal(root), "Only the home folder is the global tabs' folder.");
        foreach (var bad in new[] { HostStateChange.OpenGlobalChat("", "id", "Title"), HostStateChange.OpenGlobalChat("claude", "", "Title"), HostStateChange.OpenGlobalChat("claude", "a\nb", "Title"), HostStateChange.OpenGlobalChat("claude", "three", " "), HostStateChange.Setting("global-tabs", "maybe") })
            try { await state.ChangeAsync([bad]); throw new InvalidOperationException($"The host accepted {bad}."); }
            catch (ArgumentException) { }
        try
        {
            await state.ChangeAsync([.. Enumerable.Range(0, GlobalChat.Max).Select(index => HostStateChange.OpenGlobalChat("claude", "many-" + index, "Many"))]);
            throw new InvalidOperationException("The host accepts chats without end.");
        }
        catch (ArgumentException) { }
        Require(state.Current.GlobalChats.Count == 2, "A refused change leaves the chats as they were.");
        var again = new HostStateStore(root).Current;
        Require(again.Settings.GlobalTabs && again.GlobalChats.SequenceEqual(state.Current.GlobalChats), "The setting and the chats survive a restart of the host.");
        Require(again.Projects.Count == 0 && again.RecentProjects.Count == 0 && again.Workspaces.Count == 0, "Global chats make the home folder no project, recent project or workspace.");
        // ~ opened by the user as a real project: closing it ends its own things and leaves the global ones.
        await using var terminals = new PtyTerminalService();
        state.Terminals = terminals;
        await state.ChangeAsync([HostStateChange.OpenProject(home), HostStateChange.TitleTerminal(new(home, "own"), "Own"), HostStateChange.TitleTerminal(new(home, "one"), "Chat"), HostStateChange.TitleTerminal(new(home, Terminal), "Shell")]);
        Require(!state.Current.OnlyGlobal(home), "A home folder the user opened as a project is that project's too.");
        await state.ChangeAsync([HostStateChange.CloseProject(home)]);
        Require(state.Current.TerminalTitles.Select(title => title.Terminal.TabKey).Order().SequenceEqual(new[] { "one", Terminal }.Order()) && state.Current.GlobalChats.Count == 2, "Closing a project at ~ keeps the global tabs and their names.");
        await state.ChangeAsync([HostStateChange.CloseGlobalChat("claude", "one"), HostStateChange.CloseGlobalChat("claude", "unknown")]);
        Require(state.Current.GlobalChats.Single().Key == "codex:two" && state.Current.TerminalTitles.All(title => title.Terminal.TabKey != "one"), "A closed chat goes with its name.");
        Console.WriteLine("PASS global tabs state: off by default, chats are ordered, bounded, checked and restored, the home folder stays no project, and closing a project at ~ spares them");
    }

    // Everything a plugin or an agent's tools could learn or do about a folder through a tab in it, for a global tab and, as proof that
    // the probes work, for a project's.
    private static async Task Boundary(string root, string home)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "project.txt"), "project\n");
        if (!OperatingSystem.IsWindows()) await File.WriteAllTextAsync(Path.Combine(home, "private.txt"), "private\n");
        await GitRepository.RunAsync(project, default, "init", "-b", "main");
        var state = new HostStateStore(Path.Combine(root, "profile"));
        var probe = new Probe();
        await using var terminals = OperatingSystem.IsWindows() ? new PtyTerminalService() : new PtyTerminalService("/bin/sh");
        state.Terminals = terminals;
        await using var loopback = new LoopbackServer(terminals, state);
        await using var runtime = new PluginRuntime(new() { StateDirectory = Path.Combine(root, "profile"), State = state, Terminals = terminals, Builtins = [(EnvContract.Manifest, new EnvHost()), (Probe.Manifest, probe)], PublicBaseUrl = () => loopback.BaseUrl });
        loopback.Plugins = runtime;
        await runtime.Start();
        await state.ChangeAsync([HostStateChange.Setting("global-tabs", "true"), HostStateChange.OpenProject(project), HostStateChange.OpenGlobalChat("claude", "chat-one", "Chat")]);
        var before = Shape(state.Current);

        async Task<ITerminalSession> Start(string folder, string key)
        {
            await terminals.ReserveAsync(folder, new(key, "Terminal"));
            return await terminals.AttachAsync(new(TerminalTab.SessionFor(folder, key), folder, "client", 100, 30) { TabKey = key });
        }
        await using var own = await Start(project, "own");
        await using var global = await Start(home, Terminal);
        Require(global.Created && terminals.Catalog.Workspaces[home].Single().Key == Terminal, "A global terminal starts in the home folder.");
        Require(probe.About(project).Contains("environment " + project), "A project's terminal runs the environment steps, so the probe hears them.");
        Require(probe.About(home).Length == 0, "No plugin hears of the home folder through a global terminal: " + string.Join(" | ", probe.About(home)));
        Require(Shape(state.Current) == before && !probe.Context!.Projects().Any(entry => entry.ToString().Contains(home + "\"", StringComparison.Ordinal) || entry.ToString().Contains(home + " ", StringComparison.Ordinal)),
            "A global terminal opens no project and no workspace.");
        Require(await probe.Context!.ListFilesAsync(project) is { } listed && listed.Contains("project.txt"), "A plugin lists a project's files.");
        Require(await probe.Context.ListFilesAsync(home) is { Count: 0 }, "A plugin lists nothing of the home folder.");
        try { await probe.Context.WatchWorkspaceAsync(home); throw new InvalidOperationException("A plugin can watch the home folder."); }
        catch (Exception error) when (error is not InvalidOperationException { Message: "A plugin can watch the home folder." }) { }
        Console.WriteLine("PASS global tabs and plugins: with a terminal and a chat in the home folder, a plugin sees no project, workspace, event or environment step there, lists none of its files and cannot watch it");

        using var http = new HttpClient();
        async Task<string[]> Tools(TerminalRef terminal)
        {
            using var reply = await http.PostAsync(loopback.BaseUrl + "/mcp/" + terminals.Token(terminal), new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            return [.. JsonNode.Parse(await reply.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>())];
        }
        Require((await Tools(new(project, "own"))).Contains("workspace_create"), "An agent in a project gets the workspace tools.");
        foreach (var key in new[] { Terminal, "chat-one" })
            Require((await Tools(new(home, key))).SequenceEqual(["set_title"]), $"An agent in a global tab gets no workspace or language tool ({key}): " + string.Join(", ", await Tools(new(home, key))));
        using (var edited = await http.PostAsync(loopback.BaseUrl + "/mcp/" + terminals.Token(new(home, Terminal)) + "/edit-diagnostics",
            new StringContent(JsonSerializer.Serialize(new { tool_name = "Edit", tool_input = new { file_path = Path.Combine(project, "project.txt") } }), Encoding.UTF8, "application/json")))
            Require(edited.StatusCode == System.Net.HttpStatusCode.NoContent, "An edit made from a global tab starts no language server.");
        Console.WriteLine("PASS global tabs and agents' tools: a global tab's agent may set its title and gets no workspace, worktree or language tool");

        // The folders a sandboxed plugin gets are the open projects, and the home folder is refused even when it is one.
        var log = new List<string>();
        var storage = Directory.CreateDirectory(Path.Combine(root, "profile", "plugin-state", "a")).FullName;
        var sandbox = PluginAccess.Sandbox(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "runner")).FullName, "runner"), null, null, Directory.CreateDirectory(Path.Combine(root, "plugin")).FullName,
            Path.Combine(root, "profile"), storage, [PluginPermissions.ProjectsWrite], [.. state.Current.Projects, home], log.Add);
        Require(state.Current.Projects.SequenceEqual([project]) && log.Count == 1 && sandbox.Write.Concat(sandbox.Read).All(folder => folder != PluginSandbox.Resolve(home)) && sandbox.Write.Contains(PluginSandbox.Resolve(project)!),
            "No sandboxed plugin gets the home folder: " + string.Join(" | ", log));

        // ~ as a real project beside the global terminal: closing it ends its own shell and not the global one.
        await state.ChangeAsync([HostStateChange.OpenProject(home)]);
        await using var homes = await Start(home, "homes");
        await state.ChangeAsync([HostStateChange.CloseProject(home)]);
        await homes.Exit.WaitAsync(TimeSpan.FromSeconds(15));
        Require(!global.Exit.IsCompleted, "Closing a project at ~ must not end a global terminal.");
        await state.ChangeAsync([HostStateChange.CloseProject(project)]);
        await own.Exit.WaitAsync(TimeSpan.FromSeconds(15));
        Require(!global.Exit.IsCompleted, "Closing a project must not end a global terminal.");
        await terminals.CloseTabAsync(home, Terminal);
        await global.Exit.WaitAsync(TimeSpan.FromSeconds(15));
        Console.WriteLine("PASS global tabs outlive projects: the sandbox never gets the home folder, and closing any project, one at ~ included, leaves a global terminal running");
    }

    private static string Shape(HostState state) => string.Join("|", state.Projects) + ";" + string.Join("|", state.RecentProjects) + ";" + string.Join("|", state.Workspaces.Select(workspace => workspace.Path));

    internal static void RunUi(string root)
    {
        using var home = new Home(Path.Combine(root, "ui-home"));
        using var git = new IsolatedGit(Path.Combine(root, "ui-git"));
        Strip(Path.Combine(root, "strip"), home.Path);
        Remote(Path.Combine(root, "remote"), home.Path);
    }

    private static void Set(E2eWorkspace app, params HostStateChange[] changes) => StateWrites.Wait(() => app.State!.ChangeAsync(changes));
    private static GlobalTabStrip? FindStrip(E2eWorkspace app) => app.Window.GetLogicalDescendants().OfType<GlobalTabStrip>().SingleOrDefault();
    private static Button TabButton(E2eWorkspace app, string id) => app.Window.GetLogicalDescendants().OfType<GlobalTabItem>().Single(item => item.TabId == id).GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "GlobalTab");
    // How a project's tab looks when it is the one that shows: its marker, or the box around it.
    private static bool ProjectMarked(E2eWorkspace app) => app.Window.GetLogicalDescendants().OfType<Border>().Any(border => border.Name == "ActiveWorkspaceTab" && border.IsVisible ||
        border.Classes.Contains("project-tab-current") || border.BorderBrush == Ui.BorderBrush && border.BorderThickness == new Avalonia.Thickness(1) && border.CornerRadius == new Avalonia.CornerRadius(6) && border.GetLogicalDescendants().OfType<DockTabButton>().Any());

    private static string NewTerminal(E2eWorkspace app)
    {
        var known = app.Window.OpenGlobalTabs.Select(tab => tab.Id).ToHashSet();
        app.Click(app.Find<Button>("NewGlobalTerminal"));
        Until(() => app.Window.OpenGlobalTabs.Count == known.Count + 1);
        var id = app.Window.OpenGlobalTabs.Single(tab => !known.Contains(tab.Id)).Id;
        Until(() => app.Window.ActiveGlobalTab == id && app.Terminals.Attaches.Any(attach => attach.TabKey == id));
        return id;
    }

    private static void Chord(E2eWorkspace app, Key key, PhysicalKey physical, RawInputModifiers modifiers)
    {
        app.Window.KeyPress(key, modifiers, physical, null); app.Window.KeyRelease(key, modifiers, physical, null);
        Settle();
    }

    private static void Strip(string root, string home)
    {
        var second = IsolatedGit.Repository(Path.Combine(root, "second"));
        File.WriteAllText(Path.Combine(second, "OTHER.md"), "other\n");
        IsolatedGit.Repository(Path.Combine(root, "first"));
        var profile = Path.Combine(root, "profile");
        string kept;
        using (var app = new E2eWorkspace(Path.Combine(root, "first"), profileRoot: profile))
        {
            Require(FindStrip(app) is null && !app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "NewGlobalTerminal"), "No strip shows while the setting is off.");
            app.Open("README.md", true);
            app.Window.Layout.NewTerminal(app.Center);
            Until(() => app.Terminals.Attaches.Count == 1);
            app.Workbench.PluginRegistry.AddDocument("claude-code", new("fixture-chat", props => new TextBox { Name = "FixtureChat", Text = props.WorkspaceId }) { HostsCompanions = true, Closed = props => closed.Add(props.Id) });
            app.Workbench.PluginRegistry.AddDocument("claude-code", new("fixture-page", _ => new TextBlock { Text = "page" }));
            Set(app, HostStateChange.Setting("global-tabs", "true"));
            Until(() => FindStrip(app) is not null);
            Require(app.Window.ActiveGlobalTab is null && app.Window.OpenGlobalTabs.Count == 0 && app.Tabs.Count == 2, "Turning the setting on shows an empty strip and changes nothing in the project.");
            var projects = app.State!.Current.Projects.ToArray();
            var files = app.Find<Control>("FilesTree");

            Require(ProjectMarked(app), "The project's active tab is marked while it shows.");

            var one = NewTerminal(app);
            Require(app.Terminals.Attaches[^1].WorkspaceRoot == home, "A global terminal starts in the home folder.");
            Require(app.Window.WorkspaceRoot == app.Root && ReferenceEquals(app.Find<Control>("FilesTree"), files) && files.IsEffectivelyVisible, "The side panels keep showing the project.");
            Require(!app.Find<Button>("Tab_markdown_README.md").IsKeyboardFocusWithin && !ProjectMarked(app), "The project's own tabs carry no active marker while a global tab is active.");
            Require(app.Tabs.Count == 2 && !app.Window.Layout.State.Workspaces.ContainsKey(home), "A global tab is in no project's layout.");
            Console.WriteLine("PASS global strip: absent when off; a new global terminal starts in the home folder, covers only the center and leaves the project's tabs and panels alone");

            var view = app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Single(terminal => terminal.Launch.WorkspaceRoot == home);
            var two = NewTerminal(app);
            var attaches = app.Terminals.Attaches.Count;
            app.Click(TabButton(app, one));
            Until(() => app.Window.ActiveGlobalTab == one);
            _ = app.Window.OpenProjectAsync(second);
            Until(() => app.Window.WorkspaceMounted && app.Window.WorkspaceRoot == second);
            Require(app.Window.ActiveGlobalTab is null && app.Window.OpenGlobalTabs.Select(tab => tab.Id).SequenceEqual([one, two]), "Switching projects shows the project and keeps the global tabs.");
            app.Click(TabButton(app, one));
            Until(() => app.Window.ActiveGlobalTab == one);
            Require(app.Window.WorkspaceRoot == second && ReferenceEquals(view, app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Single(terminal => terminal.Launch.TabKey == one)) && app.Terminals.Attaches.Count == attaches,
                "The global terminal keeps its view and its session across the switch.");
            app.Open("OTHER.md", true);
            Until(() => app.Window.ActiveGlobalTab is null);
            // Its own tab, already the selected one, brings the project back too.
            app.Click(TabButton(app, one));
            Until(() => app.Window.ActiveGlobalTab == one && !ProjectMarked(app));
            app.Click(app.Find<Button>("Tab_markdown_OTHER.md"));
            Until(() => app.Window.ActiveGlobalTab is null && ProjectMarked(app));
            Console.WriteLine("PASS global tabs across projects: switching keeps the tabs, their content and sessions, and opening a file shows the project again");

            app.Click(TabButton(app, one));
            Until(() => app.Window.ActiveGlobalTab == one);
            Require(app.Window.SelectTab(step: 1) && app.Window.ActiveGlobalTab == two && app.Window.SelectTab(number: 1) && app.Window.ActiveGlobalTab == one && !app.Window.SelectTab(number: 9), "The tab chords walk the global tabs while one is active.");
            Settle();
            TabButton(app, one).Focus();
            Chord(app, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.None);
            Require(app.Window.ActiveGlobalTab == two && TabButton(app, two).IsFocused, "The arrow keys walk the strip and keep the keyboard there.");
            var tabs = app.Tabs.Count;
            Require(app.Window.RequestClose(), "The close command answers for a global tab.");
            Until(() => app.Window.OpenGlobalTabs.Count == 1);
            Require(app.Tabs.Count == tabs && app.Window.ActiveGlobalTab == one, "The close command closes the active global tab, not the project's, and its neighbor shows.");
            Until(() => app.Window.CanUndoClose());
            app.Window.UndoClose();
            Until(() => app.Window.OpenGlobalTabs.Any(tab => tab.Id == two) && app.Window.ActiveGlobalTab == two);
            Console.WriteLine("PASS global tabs keyboard: chords and arrows walk them, close and undo close act on them");

            var chat = app.Window.OpenPluginDocumentAsync(home, "fixture-chat", "chat-one", "Chat one");
            Until(() => chat.IsCompleted && app.Window.ActiveGlobalTab == AttentionNotification.DocumentTabKey("fixture-chat", "chat-one"));
            Require(app.Find<TextBox>("FixtureChat").Text == home && app.State.Current.GlobalChats.Single().Key == "fixture-chat:chat-one", "A chat for the home folder opens as a global tab and runs there.");
            var page = app.Window.OpenPluginDocumentAsync(home, "fixture-page", "page", "Page");
            Until(() => page.IsCompleted);
            Settle();
            Require(app.Window.OpenGlobalTabs.Count == 3 && app.State.Current.GlobalChats.Count == 1, "The global tabs take no other document.");
            Require(app.Window.WorkspaceRoot == second && app.State.Current.Projects.Concat([]).Except(projects).SequenceEqual([second]) && !app.State.Current.Workspaces.Any(workspace => workspace.Path == home), "Nothing opened the home folder as a project or workspace.");
            Require(closed.Count == 0, "A chat that is open hears no close.");

            // Off asks first, and keeping the tabs keeps the setting.
            var off = app.Window.SetGlobalTabsAsync(false);
            Until(() => DialogWindow.On(app.Window).Any());
            DialogWindow.On(app.Window).OfType<DialogWindow>().Single().Close();
            Until(() => off.IsCompleted);
            Require(!off.Result && app.State.Current.Settings.GlobalTabs && app.Window.OpenGlobalTabs.Count == 3, "Canceling the question keeps the setting on and the tabs open.");
            kept = one;
            Console.WriteLine("PASS global chats: a chat opens as a global tab in the home folder, other documents are refused, and turning the setting off asks before it closes anything");
        }
        using (var app = new E2eWorkspace(Path.Combine(root, "first"), profileRoot: profile))
        {
            Until(() => app.Window.OpenGlobalTabs.Count == 3);
            Require(app.Window.OpenGlobalTabs.Any(tab => tab.Id == kept) && app.Window.ActiveGlobalTab is null && !app.Terminals.Attaches.Any(attach => attach.WorkspaceRoot == home), "After a restart the tabs are back, and none starts anything until it is picked.");
            app.Click(TabButton(app, kept));
            Until(() => app.Terminals.Attaches.Any(attach => attach.TabKey == kept && attach.WorkspaceRoot == home));
            closed.Clear();
            app.OpenSettings();
            app.Click(app.Find<Button>("Settings_Layout"));
            var toggle = app.Find<Switch>("GlobalTabsEnabled");
            Require(toggle.IsChecked == true && toggle.IsEnabled, "Settings, Layout shows the setting on.");
            app.Click(toggle);
            app.ConfirmDialog("GlobalTabsOffConfirm");
            Until(() => FindStrip(app) is null && !app.State!.Current.Settings.GlobalTabs);
            Require(app.State!.Current.GlobalChats.Count == 0 && app.Workbench.TerminalCatalog?.Workspaces.GetValueOrDefault(home) is not { Count: > 0 } && app.Window.ActiveGlobalTab is null, "Off closes the tabs on the host too.");
            Console.WriteLine("PASS global tabs restore: tabs return after a restart without starting anything, and turning the setting off closes them for good");
        }
    }

    private static readonly List<string> closed = [];

    // A remote host's home folder, two clients: both show the same tabs, and one client's change to the setting ends nothing.
    private static void Remote(string root, string home)
    {
        var project = IsolatedGit.Repository(root);
        using var host = new TerminalSessionsE2E.RemoteHost(project);
        using var first = new E2eWorkspace(host.Address, TerminalSessionsE2E.Token, project, project + "-first-profile", project, terminals: host.Client());
        using var second = new E2eWorkspace(host.Address, TerminalSessionsE2E.Token, project, project + "-second-profile", project, terminals: host.Client());
        Until(() => first.Window.WorkspaceMounted && second.Window.WorkspaceMounted);
        StateWrites.Wait(() => host.State.ChangeAsync([HostStateChange.Setting("global-tabs", "true"), HostStateChange.OpenGlobalChat("fixture-chat", "remote", "Remote chat")]));
        Until(() => FindStrip(first) is not null && FindStrip(second) is not null && first.Window.OpenGlobalTabs.Count == 1 && second.Window.OpenGlobalTabs.Count == 1);
        var id = NewTerminal(first);
        Until(() => second.Window.OpenGlobalTabs.Any(tab => tab.Id == id));
        Require(second.Window.ActiveGlobalTab is null && first.Terminals.Attaches[^1].WorkspaceRoot == home && host.State.Current.HomeDirectory == home, "Another client lists the tab without showing it, and it runs in the host's home folder.");
        StateWrites.Wait(() => host.State.ChangeAsync([HostStateChange.Setting("global-tabs", "false")]));
        Until(() => FindStrip(first) is null && FindStrip(second) is null);
        Require(host.Pty.Catalog.Workspaces[home].Any(tab => tab.Key == id) && host.State.Current.GlobalChats.Count == 1, "The setting alone never ends a running tab.");
        StateWrites.Wait(() => host.State.ChangeAsync([HostStateChange.Setting("global-tabs", "true")]));
        Until(() => first.Window.OpenGlobalTabs.Count == 2 && second.Window.OpenGlobalTabs.Count == 2);
        var closing = second.Window.CloseGlobalTabAsync(id);
        Until(() => closing.IsCompleted && first.Window.OpenGlobalTabs.Count == 1 && host.Pty.Catalog.Workspaces.GetValueOrDefault(home)?.Any(tab => tab.Key == id) != true);
        Console.WriteLine("PASS global tabs on a remote host: two clients share the tabs in the host's home folder, the setting alone ends nothing, and a close reaches both");
    }
}
