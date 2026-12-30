using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Antigravity.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Checks;

/// <summary>
/// Antigravity in a terminal: the launch line, the files of a terminal's own folder, the state its title
/// command reports, the prompt box, the pane's entry for terminal sessions, and the whole way through a real terminal with a fixture <c>agy</c>:
/// status, record, resume, editor selection, a typed <c>agy</c>, a missing one and the presentation switch. Nothing under the home's
/// <c>.gemini</c> or in the project may change.
/// </summary>
internal static class AntigravityChecks
{
    private const string First = "11111111-2222-4333-8444-555555555555", Second = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("antigravity: " + message);
    }

    /// <summary>A fixture <c>agy</c>: it answers <c>--version</c> and <c>usage</c>, and otherwise records its arguments, folder and variables, and stays.</summary>
    private static string Fake(string directory, string version = "1.6.4")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "agy");
        File.WriteAllText(path, "#!/bin/sh\nif [ \"$1\" = --version ]; then echo " + version + "; exit 0; fi\n" +
            "if [ \"$1\" = usage ]; then printf 'Gemini Models\\tWeekly Limit Remaining\\t92%%\\t\\n'; exit 0; fi\n" +
            $"cd_=$(pwd); cd '{directory}'\nprintf '%s' \"$TEREDITOR_ANTIGRAVITY_DIR\" > dir.txt\nprintf '%s' \"$TEREDITOR_UI_LAUNCH\" > marker.txt\nprintf '%s' \"$cd_\" > cwd.txt\n" +
            "printf '%s\\n' \"$@\" > argv.tmp; mv argv.tmp argv.txt\n" + FixtureProcess.Hold(directory, "agy"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string Snapshot(string directory) => string.Join('\n', Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(path => $"{path}|{(File.Exists(path) ? File.ReadAllText(path) + File.GetLastWriteTimeUtc(path).Ticks : "")}"));

    internal static async Task RunHost(string root)
    {
        Directory.CreateDirectory(root);
        Launch();
        Reports();
        Prompt();
        Folder(Path.Combine(root, "folder"));
        if (!OperatingSystem.IsWindows()) await Pane(Path.Combine(root, "pane"));
        Console.WriteLine("PASS antigravity host: launch line, session folder, reported state, prompt box, the pane's terminal entry");
    }

    private static void Launch()
    {
        Require(new AntigravitySettings() is { InTerminal: false, Mcp: true, Command: "agy", Mode: "" }, "a fresh setup opens the chat, as Pi's, and asks for no mode");
        var full = AntigravityLaunch.Line("agy", new()
        {
            Report = true,
            Tools = true,
            Model = "gemini-3.6-flash",
            Effort = "high",
            Mode = "plan",
            SystemPrompt = "Be brief.",
            InitialPrompt = "It's broken",
            Images = ["/tmp/a b.png"]
        });
        Require(full == "TEREDITOR_UI_LAUNCH=antigravity agy --settings \"$TEREDITOR_ANTIGRAVITY_DIR/settings.json\" --no-server --add-dir \"$TEREDITOR_ANTIGRAVITY_DIR\" --model gemini-3.6-flash --effort high --mode plan"
            + " --prompt-interactive 'Be brief.\n\n@/tmp/a b.png It'\\''s broken'", "a full line: " + full);
        Require(AntigravityLaunch.Line(" ", new()) == "TEREDITOR_UI_LAUNCH=antigravity agy", "blank settings add no flag");
        Require(AntigravityLaunch.Line("agy", new() { Conversation = First, Continue = true, InitialPrompt = "x" }) == $"TEREDITOR_UI_LAUNCH=antigravity agy --conversation {First}", "a resume names the conversation and sends nothing");
        Require(AntigravityLaunch.Line("agy", new() { Continue = true }).EndsWith("agy --continue", StringComparison.Ordinal), "continue is agy's own --continue");
        Require(AntigravityLaunch.Line("agy", new() { Windows = true, Report = true, Tools = true }) == "agy", "a Windows line carries nothing a POSIX shell would expand");
        // Whatever a settings file holds, only agy's own mode names reach the line; only bypass, picked by name, skips the permission questions.
        Require(AntigravityLaunch.Modes.SequenceEqual(["accept-edits", "auto", "plan"]), "the modes are the ones agy --help lists");
        foreach (var mode in (string[])["", "yolo", "--dangerously-skip-permissions", .. AntigravityLaunch.Modes])
        {
            var line = AntigravityLaunch.Line("agy", new() { Report = true, Tools = true, Mode = mode });
            Require(!line.Contains("dangerously", StringComparison.Ordinal) && line.Contains("--mode", StringComparison.Ordinal) == AntigravityLaunch.Modes.Contains(mode), $"mode {mode}: {line}");
        }
        var bypass = AntigravityLaunch.Line("agy", new() { Mode = AcpPermissions.Bypass });
        Require(bypass == "TEREDITOR_UI_LAUNCH=antigravity agy --dangerously-skip-permissions", "bypass is agy's own flag and no --mode: " + bypass);
        Require(AntigravityLaunch.Line("agy", new() { Windows = true, Mode = AcpPermissions.Bypass }) == "agy --dangerously-skip-permissions", "on Windows too");
        var menu = AntigravityUI.LaunchPresets(true, [])[^1].Items;
        Require(menu.Select(item => item.Label).SequenceEqual(["Antigravity's default", "Accept edits", "Auto", "Plan", "Bypass permissions (dangerous)"]) && menu.Where(item => item.Dangerous).Single() == menu[^1],
            "a terminal's permission menu: " + string.Join(", ", menu.Select(item => item.Label)));
        var chat = AntigravityUI.LaunchPresets(false, [new("default", "Default"), new(AcpPermissions.Bypass, "Bypass permissions") { Dangerous = true }])[^1].Items;
        Require(chat.Select(item => item.Label).SequenceEqual(["Antigravity's default", "Default", "Bypass permissions (dangerous)"]) && chat.Select(item => item.Id).Distinct().Count() == 3,
            "a chat's menu has the agent's own modes: " + string.Join(", ", chat.Select(item => item.Label)));
        Require(AntigravityLaunch.TakesExtras("1.6.0") && AntigravityLaunch.TakesExtras("1.10.2") && !AntigravityLaunch.TakesExtras("1.5.32") && !AntigravityLaunch.TakesExtras("dev") && !AntigravityLaunch.TakesExtras(null),
            "only a version known to have the flags gets them");
        foreach (var text in new[] { "agy --conversation " + First, "/x/agy --model m -r " + First, "agy --resume=" + First + " -c", "/bin/sh /x/agy -conversation '" + First + "'" })
            Require(AntigravityLaunch.ConversationOf(text) == First, "the running command names its conversation: " + text);
        Require(AntigravityLaunch.ConversationOf("agy -c") is null && AntigravityLaunch.ConversationOf("agy --conversation last") is null && AntigravityLaunch.ConversationOf("agy --prompt " + First) is null, "nothing else does");
        Require(!AntigravityLaunch.IsConversationId("../" + First) && !AntigravityLaunch.IsConversationId(First + "\n; rm"), "an id has one shape only");
        Require(AntigravityManifest.Manifest.Description!.Length <= 60 && AntigravityManifest.Manifest.Ui is not null, "the manifest's description fits and names the UI half");
    }

    private static string State(string state, string? conversation = null, string title = "", bool pending = false, long input = 0) => new JsonObject
    {
        ["agent_state"] = state,
        ["conversation_id"] = conversation ?? "",
        ["conversation_title"] = title,
        ["tool_confirmation_pending"] = pending,
        ["cwd"] = "/work/app",
        ["email"] = "someone@example.com",
        ["model"] = new JsonObject { ["id"] = "gemini-3.6-flash", ["display_name"] = "Gemini 3.6 Flash", ["effort"] = "high" },
        ["context_window"] = new JsonObject { ["current_usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = 7, ["cache_read_input_tokens"] = 3, ["cache_creation_input_tokens"] = 0 } }
    }.ToJsonString();

    private static void Reports()
    {
        var terminal = new TerminalRef("w", "t");
        AntigravityReport? Read(string text, AntigravityReport? previous = null) => AntigravityReports.Read(Encoding.UTF8.GetBytes(text), terminal, previous);
        var idle = Read(State("idle"))!;
        Require(idle is { Activity: AntigravityActivity.Idle, ConversationId: null, Model: "Gemini 3.6 Flash", Effort: "high", Cwd: "/work/app" }, "a session that never worked is idle: " + idle);
        var running = Read(State("tool_use", First, "Fix\u001b[31m the\nbuild", input: 1200), idle)!;
        Require(running is { Activity: AntigravityActivity.Running, ConversationId: First, Tokens: { Input: 1200, Output: 7, CacheRead: 3 } } && !running.Title!.Any(char.IsControl), "a working session: " + running);
        Require(!running.ToString().Contains("example.com", StringComparison.Ordinal), "the account in the payload is not kept");
        Require(Read(State("working", First, pending: true), running)!.Activity == AntigravityActivity.Blocked, "a pending confirmation waits for the user");
        var done = Read(State("idle", First), running)!;
        Require(done.Activity == AntigravityActivity.Done && Read(State("idle", First), done)!.Activity == AntigravityActivity.Done, "a turn that ended reads done until the next one");
        Require(Read(State("error"))!.Activity == AntigravityActivity.Failed && Read(State("authenticating"))!.Activity == AntigravityActivity.Unknown && Read(State("something new"))!.Activity == AntigravityActivity.Unknown,
            "a state tereditor does not know says nothing");
        Require(Read(State("idle", "../../etc"))!.ConversationId is null, "only an id-shaped id is taken");
        foreach (var other in new[] { "", "[]", "3", "{}", "{\"agent_state\":4}", "{\"agent_state\":" }) Require(Read(other) is null, "not a state: " + other);
        Require(Read("{\"agent_state\":\"idle\",\"model\":null,\"context_window\":null}") is { Model: null, Tokens: null }, "missing parts stay unknown");
    }

    private static void Prompt()
    {
        const string rule = "────────────────────";
        static PromptState Read(params string[] lines) => AntigravityPrompt.Read(lines);
        Require(Read("answer", rule, "> ", rule, "? for shortcuts") == PromptState.Empty, "an empty box");
        Require(Read("answer", rule, "> half a thought", rule, "? for shortcuts") == PromptState.Draft, "a draft");
        Require(Read(rule, "> one", "  two", rule) == PromptState.Draft && Read(rule, ">", "  two", rule) == PromptState.Draft, "a draft of several lines");
        Require(Read(rule, "> /re", rule, "> /resume", "  /rename") == PromptState.NotAtPrompt, "a suggestion list under the box");
        Require(Read("Allow this command?", "> 1. Yes", "  2. No") == PromptState.NotAtPrompt && Read(rule, "> 1. Yes", "  2. No", rule) == PromptState.NotAtPrompt, "a question");
        Require(Read("> quoted text in an answer", "", "more") == PromptState.NotAtPrompt && Read() == PromptState.NotAtPrompt, "text without the box");
        Require(AntigravityPrompt.Status(AntigravityActivity.Blocked) == AgentInputStatus.Dialog && AntigravityPrompt.Status(null) == AgentInputStatus.Unknown && AntigravityPrompt.Status(AntigravityActivity.Done) == AgentInputStatus.Idle
            && AntigravityPrompt.Status(AntigravityActivity.Failed) == AgentInputStatus.Unknown, "only a session at rest takes a prompt with Enter");
    }

    // The folder holds everything a session gets, readable by the user alone, and a stale one of a closed terminal goes.
    private static void Folder(string root)
    {
        var home = Path.Combine(root, "home");
        var settings = Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        Require(AntigravitySession.OwnTitle(home) is null, "no settings, no title command");
        File.WriteAllText(settings, "{ // mine\n \"title\": { \"command\": \"cat >/dev/null; echo 'my title'\", }, }");
        Require(AntigravitySession.OwnTitle(home) == "cat >/dev/null; echo 'my title'", "the user's own title command is found");
        File.WriteAllText(settings, "{\"title\":{\"command\":\"x\",\"enabled\":false}}");
        Require(AntigravitySession.OwnTitle(home) is null, "a title command that is off stays off");
        var sessions = Path.Combine(root, "it's here");
        var folder = AntigravitySession.Folder(sessions, new("w", "t"));
        Require(folder == AntigravitySession.Folder(sessions, new("w", "t")) && folder != AntigravitySession.Folder(sessions, new("wt", "")) && Path.GetDirectoryName(folder) == sessions, "one stable folder per terminal");
        AntigravitySession.Write(folder, new("http://127.0.0.1:9/mcp/tok", "http://127.0.0.1:9/s/tok", "http://127.0.0.1:9/p/tok", "TEXT\n") { OwnTitle = "cat >/dev/null; echo 'my title'" });
        Require(File.ReadAllText(Path.Combine(folder, "AGENTS.md")) == "TEXT\n", "the instructions are the folder's AGENTS.md");
        JsonNode Json(params string[] path) => JsonNode.Parse(File.ReadAllText(Path.Combine([folder, .. path])))!;
        Require(Json(".agents", "mcp_config.json")["mcpServers"]!["tereditor"]!["url"]!.GetValue<string>() == "http://127.0.0.1:9/mcp/tok", "the MCP server is the terminal's own address");
        Require(Json(".agents", "hooks.json")["tereditor"]!["PreInvocation"]![0]!["command"]!.GetValue<string>().Contains("prompt.sh", StringComparison.Ordinal), "the hook runs before a model call");
        Require(Json("settings.json").AsObject().Select(pair => pair.Key).SequenceEqual(["title"]), "the session settings hold only the title command, so nothing else of the user's is replaced");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                Require(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "only the user reads " + file);
            // With tereditor gone the scripts still answer: the user's title, and nothing to add to the prompt.
            var title = Json("settings.json")["title"]!["command"]!.GetValue<string>();
            Require(Script(title, "{}", folder).GetAwaiter().GetResult() == "my title\n", "the user's own title command keeps the window title");
            Require(Script(Json(".agents", "hooks.json")["tereditor"]!["PreInvocation"]![0]!["command"]!.GetValue<string>(), "{}", folder).GetAwaiter().GetResult() == "{}", "a hook tereditor does not answer adds nothing");
        }
        var stale = AntigravitySession.Folder(sessions, new("w", "old"));
        var open = AntigravitySession.Folder(sessions, new("w", "open"));
        foreach (var path in new[] { stale, open })
        {
            Directory.CreateDirectory(path);
            Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow - AntigravitySession.Stale - TimeSpan.FromDays(1));
        }
        AntigravitySession.Sweep(sessions, [open]);
        Require(!Directory.Exists(stale) && Directory.Exists(open) && Directory.Exists(folder), "only an old folder without a terminal is removed");
    }

    /// <summary>Runs a command as Antigravity does, with <c>sh -c</c> and the JSON on stdin.</summary>
    private static async Task<string> Script(string command, string input, string directory)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { WorkingDirectory = directory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Require(process.ExitCode == 0, $"the command ends well: {process.ExitCode} {await errors}");
        return output;
    }

    // ACP's pane entry for terminal sessions: there only while agy is, never an agent of ACP's list, and a configured agent takes its place.
    private static async Task Pane(string directory)
    {
        await using var fixture = await AcpChildrenChecks.StartAsync(directory);
        var fake = Fake(Path.Combine(directory, "bin"));
        async Task<AcpAgentList> Agents(Func<AcpAgentList, bool> ready, string what)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var list = await fixture.Call(AcpContract.Agents, new AcpNoParams());
                if (ready(list)) return list;
                Require(clock.Elapsed < TimeSpan.FromSeconds(10), what + ": " + string.Join(", ", (await fixture.Runtime.ListAsync()).Select(plugin => plugin.Id + " " + plugin.Status + " " + plugin)) + "\n" + string.Join('\n', fixture.Log));
                await Task.Delay(20);
            }
        }
        async Task Command(string command)
        {
            await fixture.State.ChangeAsync([HostStateChange.PluginSettings(AntigravityManifest.Id, JsonSerializer.Serialize(new { command }))]);
            await fixture.Runtime.Schedule();
        }
        await Command(Path.Combine(directory, "nowhere", "agy"));
        await Agents(list => list.Terminals.Count == 0, "without agy there is no terminal entry");
        await Command(fake);
        var found = await Agents(list => list.Terminals.Count == 1, "an installed agy gets an entry");
        var entry = found.Terminals[AntigravityManifest.Id];
        Require(entry is { Origin: "terminal", Version: "1.6.4", TereditorSupport: "both" } && entry.Command == fake && found.Agents.All(agent => agent.Id != entry.Id), "the entry is the program, and no agent of ACP's list: " + entry);
        Require(found.Children[entry.Id] == AntigravityManifest.Name && found.ChildPlugins[entry.Id] == AntigravityManifest.Id, "the child serves it");
        var info = await fixture.Call(AcpContract.Child, new AcpChildParams(fixture.Workspace, entry.Id));
        Require(info.Label == AntigravityManifest.Name && info.Answer is not null, "the pane reads the child's files for a terminal session");

        // A revived tab opens its own conversation again. Without an id it starts fresh: the folder's newest conversation could be another tab's.
        var tab = new TerminalRef(fixture.Workspace, "revived");
        string Revived(string? conversation)
        {
            fixture.State.SetTerminalAgent(tab, new(AntigravityManifest.Id, fake) { SessionId = conversation });
            var prefill = fixture.Terminals.RevivePrefill!(tab)!;
            Require(prefill.Program, "a revived tab runs agy as its program");
            return prefill.Text;
        }
        var marked = $"{AntigravityLaunch.UiLaunchPrefix} {fake} --settings ";
        var line = Revived(First);
        Require(line.StartsWith(marked, StringComparison.Ordinal) && line.EndsWith("--conversation " + First, StringComparison.Ordinal), "a tab with an id resumes it: " + line);
        foreach (var unknown in new[] { null, "last" })
            Require(Revived(unknown) is var other && other.StartsWith(marked, StringComparison.Ordinal) && !other.Contains("--conversation", StringComparison.Ordinal) && !other.Contains("--continue", StringComparison.Ordinal),
                "a tab without an id never guesses one");
        await fixture.Call(AcpContract.AddAgent, new AcpAgentEntry(AntigravityProfile.AgentId, "Antigravity", "agy") { Args = ["acp"] });
        var configured = await Agents(list => list.Terminals[AntigravityManifest.Id].Id == AntigravityProfile.AgentId, "a configured agent takes the entry's place");
        Require(configured.Terminals[AntigravityManifest.Id].Origin != "terminal", "and its chip serves both");
        await fixture.Enable(AntigravityManifest.Id, false);
        await Agents(list => list.Terminals.Count == 0, "the entry goes with the plugin");
    }

    private static List<T> Find<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs();
        (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return [.. scope.GetLogicalDescendants().OfType<T>().Where(item => item.Name == name)];
    }

    // The host asks the app, whose dispatcher only this thread pumps: the work runs off it and the wait pumps.
    private static T Off<T>(Func<Task<T>> work)
    {
        var call = Task.Run(work);
        E2eWorkspace.Until(() => call.IsCompleted);
        return call.GetAwaiter().GetResult();
    }

    internal static void RunUi(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(root);
        var home = Path.Combine(root, "home");
        var conversations = Path.Combine(home, ".gemini", "antigravity-cli", "conversations");
        Directory.CreateDirectory(conversations);
        File.WriteAllText(Path.Combine(home, ".gemini", "antigravity-cli", "settings.json"), "{\"model\":\"mine\"}\n");
        foreach (var id in new[] { First, Second }) File.WriteAllText(Path.Combine(conversations, id + ".db"), "");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), "# Rules\n");
        var fixture = Path.Combine(root, "fixture");
        var fake = Fake(fixture);
        var (gemini, project) = (Snapshot(Path.Combine(home, ".gemini")), Snapshot(workspace));
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        Environment.SetEnvironmentVariable("HOME", home);
        const string token = "antigravity-fixture";
        var server = RemoteServer.Create(workspace, IPAddress.Loopback, 0, token, workspace + "-host");
        Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
        var endpoint = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var terminals = new RemoteTerminalAdapter(endpoint, token);
        var app = new E2eWorkspace(endpoint, token, workspace, workspace + "-profile", workspace, terminals: new E2eTerminals(terminals));
        try
        {
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
            void Settings(string command, string presentation, bool mcp = true, string mode = "plan")
            {
                _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginSettings(AntigravityManifest.Id, JsonSerializer.Serialize(new { command, presentation, mode, mcp })));
                E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings.GetValueOrDefault(AntigravityManifest.Id) is { ValueKind: JsonValueKind.Object } stored &&
                    stored.GetProperty("command").GetString() == command && stored.GetProperty("presentation").GetString() == presentation && stored.GetProperty("mcp").GetBoolean() == mcp && stored.GetProperty("mode").GetString() == mode);
            }
            LauncherAvailability Launcher() => app.Workbench.PluginLoader!.Registry.LauncherList.Single(launcher => launcher.Id == AntigravityManifest.Id).Availability();
            Settings(Path.Combine(root, "nowhere", "agy"), "chat");
            _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(AcpManifest.Id, true));
            E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.Active.Contains(AntigravityManifest.Id));
            Button Live(string name)
            {
                Button? live = null;
                E2eWorkspace.Until(() => (live = Find<Button>(app.Window, name).FirstOrDefault(candidate => candidate.IsEffectivelyVisible && candidate.IsHitTestVisible && candidate.Bounds.Width > 0)) is not null);
                E2eWorkspace.Settle(100);
                return live!;
            }

            // A chat without an agent, and no agy: the button stays away and the launcher says what to do.
            E2eWorkspace.Until(() => Launcher() is { Available: false, Installed: false });
            Require(Launcher().Reason == AntigravityUI.NoChatAgent && !Find<Button>(app.Window, "NewAntigravity").Any(button => button.IsEffectivelyVisible), "with neither a chat agent nor agy nothing is offered: " + Launcher().Reason);
            // Terminal with no agy: the same guidance as the other agents, and a click opens no terminal.
            Settings(Path.Combine(root, "nowhere", "agy"), "terminal");
            E2eWorkspace.Until(() => Launcher() is { Available: false, Reason: { } reason } && reason.Contains(AntigravityLaunch.InstallUrl, StringComparison.Ordinal));
            var before = app.Workbench.State.Current.TerminalAgents.Count;
            app.Click(Live("NewAntigravity"));
            E2eWorkspace.Settle(400);
            Require(app.Workbench.State.Current.TerminalAgents.Count == before && !File.Exists(Path.Combine(fixture, "argv.txt")), "a missing agy starts nothing");

            // A start: the settings, the terminal's own folder, and the workspace as the folder agy runs in.
            Settings(fake, "terminal");
            E2eWorkspace.Until(() => Launcher() is { Available: true, Installed: true });
            var argv = Path.Combine(fixture, "argv.txt");
            // What a start that never came leaves behind: which one it was, whether it opened a terminal, and what the terminals and toasts say.
            string Starts() => $"launcher {Launcher()}; {app.Terminals.Views.Count} terminals, {app.Workbench.State.Current.TerminalAgents.Count} agents\n" +
                string.Join('\n', app.Terminals.Attaches.Select(attach => $"terminal {attach.TabKey} runs {attach.Program ?? "a shell"}")
                    .Concat(app.Terminals.Views.Select(view => $"screen {view.SessionId}: {view.Text.Trim()}")).Concat(app.Window.Toasts.Items.Select(toast => $"toast {toast.Title}: {toast.Message}")));
            string[] Started(string start)
            {
                try { E2eWorkspace.Until(() => File.Exists(argv)); }
                catch (InvalidOperationException error) { throw new InvalidOperationException($"antigravity: agy did not start after {start}\n{Starts()}\n{error.Message}"); }
                var words = File.ReadAllLines(argv);
                File.Delete(argv);
                return words;
            }
            app.Click(Live("NewAntigravity"));
            var words = Started("the first click on the start button");
            var folder = File.ReadAllText(Path.Combine(fixture, "dir.txt"));
            Require(words.SequenceEqual(["--settings", folder + "/settings.json", "--no-server", "--add-dir", folder, "--mode", "plan"]), "the arguments: " + string.Join(" ", words));
            Require(File.ReadAllText(Path.Combine(fixture, "cwd.txt")) == workspace && File.ReadAllText(Path.Combine(fixture, "marker.txt")) == "antigravity", "agy runs in the workspace, marked as tereditor's start");
            Require(!folder.StartsWith(workspace + "/", StringComparison.Ordinal) && !folder.StartsWith(home, StringComparison.Ordinal) && File.ReadAllText(Path.Combine(folder, "AGENTS.md")).Contains("You are running inside tereditor", StringComparison.Ordinal),
                "the folder is tereditor's own: " + folder);
            Require(!words.Any(word => word.Contains("http", StringComparison.Ordinal)), "no address is on the command line");
            TerminalAgent? Agent() => app.Workbench.State.Current.TerminalAgents.FirstOrDefault(item => item.Record.Kind == AntigravityManifest.Id);
            E2eWorkspace.Until(() => Agent() is { Record.LaunchedByUi: true });
            var tab = Agent()!.Terminal;

            // What agy does on each change: its title command gets the state.
            var title = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "settings.json")))!["title"]!["command"]!.GetValue<string>();
            string Report(string state) => Off(() => Script(title, state, workspace));
            Control? Badge() => Find<Control>(app.Window, "TerminalAntigravityStatus").FirstOrDefault(item => item.IsEffectivelyVisible);
            Require(Report(State("idle")) == "Antigravity", "before a conversation has a title the tab reads Antigravity");
            Require(Report(State("working", First, "Fix the build", input: 1200)) == "Fix the build", "the window title is the conversation's");
            E2eWorkspace.Until(() => Badge()?.Tag as string == "running");
            E2eWorkspace.Until(() => Agent()?.Record is { SessionId: First, Model: "Gemini 3.6 Flash" });
            Report(State("tool_use", First, "Fix the build", pending: true));
            E2eWorkspace.Until(() => Badge()?.Tag as string == "blocked");
            Require(AutomationProperties.GetName(Badge()!) == "Antigravity: Action required", "the tab says it waits for the user");
            var target = AgentPrompts.Find(tab.WorkspaceId, tab.TabKey);
            Require(target is { AgentName: "Antigravity", Status: AgentInputStatus.Dialog }, "tereditor sends no prompt into a question");
            Report(State("idle", First, "Fix the build"));
            E2eWorkspace.Until(() => Badge()?.Tag as string == "done" && target!.Status == AgentInputStatus.Idle);

            // The hook before a model call: the editor selection for the first call of a turn, nothing for the later ones or with the switch off.
            var hook = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".agents", "hooks.json")))!["tereditor"]!["PreInvocation"]![0]!["command"]!.GetValue<string>();
            string Hook(string input) => Off(() => Script(hook, input, folder));
            app.Workbench.PluginLoader!.Editors.Emit(new EditorSelectionEvent(new EditorRef("antigravity-ide", app.Window.WorkspaceRoot, Path.Combine(workspace, "src", "a.cs"), EditorKind.File, false), new(2, 1, 3, 1, "chosen line\n")));
            var added = JsonNode.Parse(Hook("{\"invocationNum\":0}"))!["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>();
            Require(added.Contains("selected line 2 from src/a.cs", StringComparison.Ordinal) && added.Contains("chosen line", StringComparison.Ordinal), "the selection is added to the prompt: " + added);
            Require(Hook("{\"invocationNum\":1}") == "{}" && Hook("not json") == "{}", "a later call of the turn adds nothing");
            Button Chip() => Find<Button>(app.Window, "TerminalIdeContextToggle").Single(chip => chip.IsEffectivelyVisible);
            E2eWorkspace.Until(() => Chip() is { IsEnabled: true, Tag: true });
            app.Click(Chip());
            E2eWorkspace.Until(() => Chip() is { Tag: false });
            Require(Hook("{\"invocationNum\":0}") == "{}", "a switched-off tab adds nothing");

            // The row has no model chip: Antigravity's own screen shows the model. Its gear lists the chips that stay.
            var row = Chip().GetLogicalAncestors().OfType<Tereditor.UI.Terminal.TerminalView>().First();
            var kinds = row.ChipKinds().Select(kind => kind.Id).ToList();
            Require(new[] { "usage", "ide", "attach" }.All(kinds.Contains) && !kinds.Contains("model"), "the Antigravity row lists usage, IDE context and attach, and no model: " + string.Join(", ", kinds));
            Require(!row.GetLogicalDescendants().OfType<Control>().Any(control => control.GetValue(Tereditor.Plugins.UI.Kit.TerminalChips.IdProperty) == "model"), "no model chip is in the row");

            // The pane serves the terminal as it serves the chat, and Settings leads to this plugin's page.
            app.Window.RevealToolFor(app.Window.WorkspaceRoot, "agent");
            AgentPaneChecks.Tab(app, "capabilities");
            E2eWorkspace.Until(() => Find<TextBlock>(app.Window, "AcpAgentSupport").Any(text => text.IsEffectivelyVisible && text.Text!.Contains("get its tools and instructions", StringComparison.Ordinal)));
            AgentPaneChecks.Tab(app, "account");
            // The usage loads by itself.
            E2eWorkspace.Until(() => Find<TextBlock>(app.Window, "AcpChildUsagePercent").Any(text => text.IsEffectivelyVisible && text.Text == "8%"));

            // Resume lists what this workspace's terminals had, focuses the one that runs, and starts another by its id.
            Report(State("idle", Second, "Second talk"));
            E2eWorkspace.Until(() => Agent()?.Record.SessionId == Second);
            void Menu(string item, Action? meanwhile = null)
            {
                var button = Live("NewAntigravity");
                app.Click(button, mouseButton: Avalonia.Input.MouseButton.Right);
                E2eWorkspace.Until(() => button.ContextMenu!.IsOpen);
                meanwhile?.Invoke();
                Require(button.ContextMenu!.IsOpen, "the start menu stays open");
                Require(button.ContextMenu!.Items.OfType<MenuItem>().Select(entry => entry.Name).SequenceEqual(["AntigravityLaunchMenu_continue", "AntigravityLaunchMenu_resume", "AntigravityLaunchMenu_permission"]), "the shared launch menu and the permission modes");
                app.Click(button.ContextMenu.Items.OfType<MenuItem>().Single(entry => entry.Name == "AntigravityLaunchMenu_" + item), freshGesture: false);
            }
            Menu("resume");
            ListBox? list = null;
            TextBlock? Row(string text) => list?.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(row => row.Text == text);
            E2eWorkspace.Until(() => (list = ChatPopup.Shown.Where(flyout => flyout.IsOpen).Select(flyout => flyout.Content).OfType<Border>()
                .SelectMany(panel => panel.GetLogicalDescendants().OfType<ListBox>()).FirstOrDefault(found => found.Name == "ChatSessionMenu")) is not null && Row("Fix the build") is not null && Row("Second talk") is not null);
            Require(!File.Exists(argv), "the list opens before anything starts");
            HashSet<string> Recorded() => [.. app.Workbench.State.Current.TerminalAgents.Where(item => item.Record.Kind == AntigravityManifest.Id).Select(item => item.Terminal.TabKey)];
            var earlier = Recorded();
            app.Click(Row("Fix the build")!, freshGesture: false);
            words = Started("picking a conversation to resume");
            Require(words.Skip(5).Take(2).SequenceEqual(["--conversation", First]), "a picked conversation resumes by its id: " + string.Join(" ", words));
            // The terminal's agent record rebuilds the tab strip, which closes a menu open at the start button. The program runs before the record arrives.
            E2eWorkspace.Until(() => !Recorded().IsSubsetOf(earlier));
            Menu("continue");
            words = Started("Continue in the menu");
            Require(words.Contains("--continue") && !words.Contains("--conversation"), "continue leaves the choice to agy: " + string.Join(" ", words));

            // Bypass for one run from the menu, then as the setting; a plain start before that had none.
            void Pick(string mode)
            {
                var button = Live("NewAntigravity");
                app.Click(button, mouseButton: Avalonia.Input.MouseButton.Right);
                E2eWorkspace.Until(() => button.ContextMenu!.IsOpen);
                var permission = button.ContextMenu!.Items.OfType<MenuItem>().Single(entry => entry.Name == "AntigravityLaunchMenu_permission");
                permission.Items.OfType<MenuItem>().Single(entry => entry.Name == "AntigravityLaunchMenu_permission-" + mode).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                button.ContextMenu.Close();
            }
            Pick("bypassPermissions");
            words = Started("Bypass in the menu");
            Require(words.Contains("--dangerously-skip-permissions") && !words.Contains("--mode"), "bypass picked for one run: " + string.Join(" ", words));
            app.Click(Live("NewAntigravity"));
            words = Started("a click after the run with bypass");
            Require(!words.Contains("--dangerously-skip-permissions") && words.Contains("--mode"), "the next start follows the setting again: " + string.Join(" ", words));
            Settings(fake, "terminal", mode: "bypassPermissions");
            app.Click(Live("NewAntigravity"));
            words = Started("a click with bypass as the setting");
            Require(words.Contains("--dangerously-skip-permissions") && !words.Contains("--mode"), "bypass as the default: " + string.Join(" ", words));
            Pick("own");
            words = Started("Antigravity's default in the menu");
            Require(!words.Contains("--dangerously-skip-permissions") && !words.Contains("--mode"), "Antigravity's default for one run: " + string.Join(" ", words));
            Settings(fake, "terminal");

            // A typed agy is recognized too, but gets nothing from tereditor and no id it did not name.
            var typed = "typed-agy";
            app.Window.Layout.NewTerminal(app.Center, typed);
            var typedTerminal = new TerminalRef(app.Window.WorkspaceRoot, typed);
            E2eWorkspace.Until(() => app.Terminals.Views.Count > 0 && app.Terminals.Views[^1].Started.IsCompletedSuccessfully);
            app.Terminals.Views[^1].Write($"{fake} --model typed\r");
            words = Started("typing agy");
            Require(words.SequenceEqual(["--model", "typed"]) && File.ReadAllText(Path.Combine(fixture, "marker.txt")).Length == 0, "a typed agy runs as typed");
            E2eWorkspace.Until(() => app.Workbench.State.Current.TerminalAgents.Any(item => item.Record.Kind == AntigravityManifest.Id && item.Terminal.TabKey == typed && item.Record is { LaunchedByUi: false, SessionId: null }));
            E2eWorkspace.Until(() => Find<Control>(app.Window, "TerminalManualLaunchNotice").Any(notice => notice.IsEffectivelyVisible));

            // The host recognizes an agy on its own time and the tab gets its icon, which draws the strip again. A click on the start button, a
            // right click on it and its open menu all go on when that happens in the middle of them.
            void Recognize(string key)
            {
                app.Terminals.Views[^1].Write($"{fake} --model typed\r");
                Started("typing agy in " + key);
                E2eWorkspace.Until(() => app.Workbench.State.Current.TerminalAgents.Any(item => item.Terminal.TabKey == key));
                E2eWorkspace.Settle(100);
            }
            void Shell(string key)
            {
                app.Window.Layout.NewTerminal(app.Center, key);
                E2eWorkspace.Until(() => app.Terminals.Attaches.Any(attach => attach.TabKey == key) && app.Terminals.Views[^1].Started.IsCompletedSuccessfully);
            }
            Button Held(string key, Avalonia.Input.MouseButton mouse)
            {
                Shell(key);
                var held = Live("NewAntigravity");
                var at = held.TranslatePoint(new Point(held.Bounds.Width / 2, held.Bounds.Height / 2), app.Window)!.Value;
                app.Window.MouseMove(at);
                app.Window.MouseDown(at, mouse);
                Recognize(key);
                app.Window.MouseUp(at, mouse);
                return held;
            }
            Held("typed-in-click", Avalonia.Input.MouseButton.Left);
            words = Started("a click during which another terminal's agy was recognized");
            Require(words.Contains("--settings"), "the held click starts agy: " + string.Join(" ", words));
            var opened = Held("typed-in-right-click", Avalonia.Input.MouseButton.Right).ContextMenu!;
            E2eWorkspace.Until(() => opened.IsOpen);
            opened.Close();
            Shell("typed-in-menu");
            Menu("continue", () => Recognize("typed-in-menu"));
            words = Started("Continue in a menu that was open while another terminal's agy was recognized");
            Require(words.Contains("--continue"), "the open menu still starts agy: " + string.Join(" ", words));

            // Tools off: the session still reports its state, and gets no folder.
            Settings(fake, "terminal", mcp: false);
            app.Click(Live("NewAntigravity"));
            words = Started("a click with tools off");
            Require(!words.Contains("--add-dir") && words.Contains("--settings"), "with tools off no folder is added: " + string.Join(" ", words));

            // Back to chat: the same button now asks ACP, which has no Antigravity agent here, and no terminal starts.
            Settings(fake, "chat");
            E2eWorkspace.Until(() => Launcher() is { Available: false, Installed: true });
            app.Click(Live("NewAntigravity"));
            E2eWorkspace.Settle(400);
            Require(!File.Exists(argv), "the chat presentation starts no terminal");
            Require(Snapshot(Path.Combine(home, ".gemini")) == gemini, "nothing under ~/.gemini changed");
            Require(Snapshot(workspace) == project, "nothing in the project changed");
            Console.WriteLine("PASS antigravity UI: missing CLI, start arguments and folder, status badge, record, prompt target, editor selection and its switch, pane, resume by id, continue, typed agy, tools off, presentation switch, untouched ~/.gemini");
        }
        finally
        {
            app.Dispose();
            terminals.Dispose();
            Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }
    }
}