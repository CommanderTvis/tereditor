using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.ClaudeCode.Host.Teams;
using Tereditor.Plugins.ClaudeCode.UI;

namespace Tereditor.Checks;

/// <summary>
/// Claude Code agent teams with teammates as terminals (<c>--agent-teams</c>): the traced tmux sequence replayed against the
/// emulator byte for byte (and against a real tmux where one is installed), the same sequence end to end from a fake lead in a
/// host terminal through the shim, the HTTP route and real PTYs, the launch line, and the version-drift check against the
/// installed CLI.
/// </summary>
internal static partial class AgentTeamsChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    /// <summary>One traced call: the arguments after <c>tmux</c>, and the reply tmux 3.4 gives (exit, stdout, stderr when compared).</summary>
    internal sealed record Step(string[] Args, int Exit, string Out, string? Err = null, bool SameAsTmux = true);

    private const string Server = "claude-swarm-4242";

    private static string[] L(params string[] args) => ["-L", Server, .. args];

    /// <summary>
    /// The calls Claude Code 2.1.335 makes for two teammates in external mode (no TMUX in the lead's environment), recorded with a
    /// logging shim in front of tmux 3.4 (the calls are listed at <c>TmuxEmulator</c>), then a kill, a second kill and an unknown command. The
    /// respawn commands stand in for the teammate's claude line; the end-to-end check replaces them with probes.
    /// </summary>
    internal static IReadOnlyList<Step> Traced(string first, string second) =>
    [
        new(["-V"], 0, "tmux 3.4\n", SameAsTmux: false),
        new(L("has-session", "-t", "claude-swarm"), 1, "", SameAsTmux: true),
        new(L("new-session", "-d", "-s", "claude-swarm", "-n", "swarm-view", "-P", "-F", "#{pane_id}", "--", "cat"), 0, "%0\n"),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"), 0, "%0\n"),
        new(L("set-option", "-w", "-t", "claude-swarm:swarm-view", "pane-border-status", "top"), 0, ""),
        new(L("set-option", "-p", "-t", "%0", "window-style", "bg=default,fg=blue"), 0, ""),
        new(L("set-option", "-p", "-t", "%0", "pane-border-style", "fg=blue"), 0, ""),
        new(L("set-option", "-p", "-t", "%0", "pane-active-border-style", "fg=blue"), 0, ""),
        new(L("select-pane", "-t", "%0", "-T", "scout"), 0, ""),
        new(L("set-option", "-p", "-t", "%0", "pane-border-format", "#[fg=blue,bold] #{pane_title} #[default]"), 0, ""),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"), 0, "%0\n"),
        new(L("set-option", "-p", "-t", "%0", "remain-on-exit", "failed"), 0, ""),
        new(L("show-options", "-Av", "-t", "%0", "default-shell"), 0, TmuxEmulator.DefaultShell + "\n", SameAsTmux: false),
        new(L("respawn-pane", "-k", "-t", "%0", "--", first), 0, "", SameAsTmux: false),
        new(L("has-session", "-t", "claude-swarm"), 0, ""),
        new(L("list-windows", "-t", "claude-swarm", "-F", "#{window_name}"), 0, "swarm-view\n"),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"), 0, "%0\n"),
        new(L("split-window", "-d", "-t", "%0", "-v", "-P", "-F", "#{pane_id}", "--", "cat"), 0, "%1\n"),
        new(L("set-option", "-p", "-t", "%1", "window-style", "bg=default,fg=green"), 0, ""),
        new(L("set-option", "-p", "-t", "%1", "pane-border-style", "fg=green"), 0, ""),
        new(L("set-option", "-p", "-t", "%1", "pane-active-border-style", "fg=green"), 0, ""),
        new(L("select-pane", "-t", "%1", "-T", "critic"), 0, ""),
        new(L("set-option", "-p", "-t", "%1", "pane-border-format", "#[fg=green,bold] #{pane_title} #[default]"), 0, ""),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"), 0, "%0\n%1\n"),
        new(L("select-layout", "-t", "claude-swarm:swarm-view", "tiled"), 0, ""),
        new(L("set-option", "-p", "-t", "%1", "remain-on-exit", "failed"), 0, ""),
        new(L("respawn-pane", "-k", "-t", "%1", "--", second), 0, "", SameAsTmux: false),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}\t#{pane_title}"), 0, "%0\tscout\n%1\tcritic\n"),
        new(L("kill-pane", "-t", "%1"), 0, ""),
        new(L("kill-pane", "-t", "%1"), 1, "", "can't find pane: %1\n"),
        new(L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"), 0, "%0\n"),
        new(L("frobnicate"), 1, "", "unknown command: frobnicate\n")
    ];

    private sealed class FakeTerminals : ITeammateTerminals
    {
        public readonly List<string> Events = [];
        public ValueTask StartAsync(TmuxTeam team, TmuxPane pane, string program, CancellationToken cancellationToken) { Events.Add($"start {pane.Id} {pane.Title} {program}"); return ValueTask.CompletedTask; }
        public ValueTask CloseAsync(TmuxTeam team, TmuxPane pane, CancellationToken cancellationToken) { if (pane.Started) Events.Add($"close {pane.Id}"); return ValueTask.CompletedTask; }
        public void Write(TmuxTeam team, TmuxPane pane, string text) => Events.Add($"write {pane.Id} {text}");
        public void Changed(TmuxTeam team) { }
    }

    public static async Task Run(string root)
    {
        Launch();
        await Protocol();
        DriftCheck();
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP agent teams end to end: Windows hosts keep teammates in the lead terminal (no PTY shim).");
            return;
        }
        await RealTmuxOracle();
        await EndToEnd(root);
    }

    // The emulator answers the traced sequence exactly, starts each teammate on respawn and closes it on kill.
    private static async Task Protocol()
    {
        var fake = new FakeTerminals();
        var emulator = new TmuxEmulator(fake);
        var lead = new TerminalRef("/work", "terminal:lead");
        foreach (var step in Traced("cd /work && env A=1 claude --agent-id scout@t --agent-name scout", "sh -c 'echo second'"))
        {
            var reply = await emulator.RunAsync(lead, step.Args);
            Require(reply.Exit == step.Exit && reply.Out == step.Out && (step.Err is null || reply.Err == step.Err),
                $"tmux {string.Join(' ', step.Args)} answers exit {step.Exit} {JsonSerializer.Serialize(step.Out)}; got exit {reply.Exit} {JsonSerializer.Serialize(reply.Out)} {JsonSerializer.Serialize(reply.Err)}.");
        }
        Require(fake.Events.SequenceEqual([
            "start %0 scout cd /work && env A=1 claude --agent-id scout@t --agent-name scout",
            "start %1 critic sh -c 'echo second'",
            "close %1"]), "Each respawn starts the pane's terminal with its command and title, and kill-pane closes it: " + string.Join(" | ", fake.Events));
        var team = emulator.TeamsOf(lead).Single();
        Require(team.Panes.Single() is { Id: "%0", Title: "scout", Color: "blue", Started: true } pane &&
            pane.Terminal.TabKey == TmuxEmulator.TeammateKey(team, 0) && pane.Terminal.WorkspaceId == "/work",
            "The remaining pane keeps its title, color and a terminal key of the lead's workspace.");
        // A second lead in the same workspace has a server of its own, even under the same -L name.
        var other = await emulator.RunAsync(new TerminalRef("/work", "terminal:other"), L("list-panes", "-t", "claude-swarm:swarm-view", "-F", "#{pane_id}"));
        Require(other is { Exit: 1, Err: "no server running on tereditor/" + Server + "\n" }, "Another lead's server is separate: " + other);
        // Keys, a respawn without -k on a running pane, and the global options before the command.
        var keys = await emulator.RunAsync(lead, L("send-keys", "-t", "%0", "hi", "Enter", "C-c"));
        Require(keys.Exit == 0 && fake.Events[^1] == "write %0 hi\r\u0003", "send-keys turns tmux key names into bytes.");
        var busy = await emulator.RunAsync(lead, L("respawn-pane", "-t", "%0", "--", "true"));
        Require(busy is { Exit: 1, Err: "respawn pane failed: pane %0 still active\n" }, "respawn-pane without -k refuses a running pane, as tmux does.");
        Require((await emulator.RunAsync(lead, ["-2", "-u", "-V"])).Out == "tmux 3.4\n" && (await emulator.RunAsync(lead, ["-L"])).Exit == 1,
            "Global flags before -V are skipped; a missing option value is a usage error.");
        Require(TmuxEmulator.ShellCommand(["/bin/sh", "-c", "a && b"]) == "a && b" && TmuxEmulator.ShellCommand(["echo", "it's"]) == "echo 'it'\\''s'",
            "A shell -c command is unwrapped; several words are quoted.");
        Require(AgentTeams.WithSessionFlags("cd /w && env X=1 /bin/claude --agent-id a@t --agent-name a") ==
            "cd /w && env X=1 /bin/claude --agent-id a@t --agent-name a --plugin-dir \"$TEREDITOR_CLAUDE_PLUGIN_DIR\" --append-system-prompt-file \"$TEREDITOR_CLAUDE_PROMPT_FILE\"" &&
            AgentTeams.WithSessionFlags("sleep 1") == "sleep 1",
            "A teammate's claude line gets tereditor's hook plugin and prompt file, which Claude Code does not pass on; other commands are left alone.");
        // The lead's terminal closing ends every teammate it started.
        await emulator.ForgetLeadAsync(lead);
        Require(fake.Events[^1] == "close %0" && emulator.TeamsOf(lead).Count == 0, "Closing the lead closes its teammates.");
        Require(TmuxShim.Words(Encoding.UTF8.GetBytes("-L\0x y\0\0")).SequenceEqual(["-L", "x y", ""]), "The shim's NUL-terminated words survive spaces and empty words.");
    }

    // The same calls against a real tmux on a private server: every reply marked as tmux's own is tmux's own.
    private static async Task RealTmuxOracle()
    {
        var tmux = new[] { "/usr/bin/tmux", "/usr/local/bin/tmux", "/opt/homebrew/bin/tmux" }.FirstOrDefault(File.Exists);
        if (tmux is null)
        {
            Console.WriteLine("SKIP real tmux oracle: no tmux installed on this machine.");
            return;
        }
        // A Unix socket path holds at most about 104 bytes, which a checks root can exceed: the sockets go in a short directory of their own.
        var socketDirectory = Directory.CreateTempSubdirectory("tt").FullName;
        var server = "claude-swarm-" + Environment.ProcessId;
        try
        {
            foreach (var step in Traced("cat", "cat").Where(step => step.SameAsTmux))
            {
                var args = step.Args.Select(arg => arg == Server ? server : arg).ToArray();
                var start = new ProcessStartInfo(tmux) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                start.Environment["TMUX_TMPDIR"] = socketDirectory;
                start.Environment.Remove("TMUX");
                // A tereditor terminal always has a UTF-8 locale; without one tmux prints a tab or a non-ASCII letter as "_".
                start.Environment["LANG"] = "C.UTF-8";
                start.Environment.Remove("LC_ALL");
                start.Environment.Remove("LC_CTYPE");
                using var process = Process.Start(start)!;
                process.StandardInput.Close();
                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Require(process.ExitCode == step.Exit && output == step.Out && (step.Err is null || error == step.Err),
                    $"Real tmux answers tmux {string.Join(' ', step.Args)} as the emulator does: exit {process.ExitCode} {JsonSerializer.Serialize(output)} {JsonSerializer.Serialize(error)}.");
            }
        }
        finally
        {
            var kill = new ProcessStartInfo(tmux) { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "-L", server, "kill-server" }) kill.ArgumentList.Add(arg);
            kill.Environment["TMUX_TMPDIR"] = socketDirectory;
            using (var killer = Process.Start(kill)!) await killer.WaitForExitAsync();
            Directory.Delete(socketDirectory, true);
        }
        Console.WriteLine("PASS real tmux 3.x answers the traced calls as the emulator does");
    }

    // A fake lead in a host terminal runs the traced calls through the shim, curl and the plugin route; teammates open as real PTYs.
    private static async Task EndToEnd(string root)
    {
        if (Environment.GetEnvironmentVariable("PATH")?.Split(':').Any(directory => File.Exists(Path.Combine(directory, "curl"))) != true)
        {
            Console.WriteLine("SKIP agent teams end to end: curl is not on PATH.");
            return;
        }
        var directory = Path.Combine(root, "agent-teams");
        var project = Path.Combine(directory, "project");
        var teammateDirectory = Path.Combine(project, "sub dir");
        Directory.CreateDirectory(teammateDirectory);
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        Directory.CreateDirectory(Path.Combine(directory, "claude-home"));
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(directory, "claude-home"));
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project)]);
        await using var pty = new PtyTerminalService("/bin/sh");
        using var listener = new HttpListener();
        var port = FreePort();
        var baseUrl = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(baseUrl);
        listener.Start();
        PluginRuntime? runtime = null;
        using var serving = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!serving.IsCancellationRequested)
            {
                HttpListenerContext request;
                try { request = await listener.GetContextAsync(); }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { return; }
                using var body = new MemoryStream();
                await request.Request.InputStream.CopyToAsync(body);
                var path = request.Request.Url!.AbsolutePath;
                const string prefix = "/plugin/claude-code/";
                var reply = path.StartsWith(prefix, StringComparison.Ordinal) && runtime is not null
                    ? await runtime.ServeRouteAsync("claude-code", new(request.Request.HttpMethod, path[prefix.Length..], "", new Dictionary<string, string>(), body.ToArray()))
                    : null;
                request.Response.StatusCode = reply?.Status ?? 404;
                if (reply is not null) await request.Response.OutputStream.WriteAsync(reply.Body);
                request.Response.Close();
            }
        });
        runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = pty,
            PublicBaseUrl = () => baseUrl.TrimEnd('/'),
            Builtins = [(ClaudeCodeManifest.Manifest, new ClaudeCodeHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        try
        {
            await runtime.Start();
            await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = "/usr/bin/false" }))]);
            await runtime.Schedule();
            var lead = new TerminalRef(project, "terminal:lead");
            var variables = pty.EnvironmentContributor!(lead);
            Require(variables.TryGetValue(ClaudeCodeContract.TmuxShimDirectoryVariable, out var shimFound) && File.Exists(Path.Combine(shimFound, "tmux")),
                "Every terminal names the shim directory; the shim is written there.");
            var shimDirectory = shimFound!;
            // Teammates write what they see: their name, directory, the status address tereditor stamped, and whether stdin is a TTY.
            string Probe(string name) =>
                $"cd {TmuxEmulator.Quote(teammateDirectory)} && env TEAMMATE_NAME={name} sh -c 'printf \"%s|%s|%s|%s\\n\" \"$TEAMMATE_NAME\" \"$(pwd)\" \"${{TEREDITOR_AGENT_STATUS_URL:+status}}\" \"$([ -t 0 ] && echo tty)\" > {TmuxEmulator.Quote(Path.Combine(directory, name + ".seen"))}; exec sleep 300'";
            var steps = Traced(Probe("scout"), Probe("critic")).ToArray();
            // The lead: one tmux call per step through the shim on PATH, each reply recorded as exit, stdout and stderr files.
            var script = new StringBuilder("PATH=\"$" + ClaudeCodeContract.TmuxShimDirectoryVariable + ":$PATH\"\n");
            for (var index = 0; index < steps.Length; index++)
            {
                var call = string.Join(' ', steps[index].Args.Select(TmuxEmulator.Quote));
                script.Append($"tmux {call} > {TmuxEmulator.Quote(Path.Combine(directory, $"{index}.out"))} 2> {TmuxEmulator.Quote(Path.Combine(directory, $"{index}.err"))}; echo $? > {TmuxEmulator.Quote(Path.Combine(directory, $"{index}.rc"))}\n");
                // The traced lead waits for its respawned teammate before the next one; so does this one, by the teammate's own file.
                if (steps[index].Args.Contains("respawn-pane"))
                {
                    var name = index < 20 ? "scout" : "critic";
                    script.Append($"n=0; while [ ! -s {TmuxEmulator.Quote(Path.Combine(directory, name + ".seen"))} ] && [ $n -lt 300 ]; do sleep 0.1; n=$((n+1)); done\n");
                }
                if (steps[index].Args.Contains("kill-pane") && steps[index].Exit == 0) script.Append($"touch {TmuxEmulator.Quote(Path.Combine(directory, "killed"))}; n=0; while [ ! -e {TmuxEmulator.Quote(Path.Combine(directory, "checked"))} ] && [ $n -lt 600 ]; do sleep 0.1; n=$((n+1)); done\n");
            }
            script.Append($"touch {TmuxEmulator.Quote(Path.Combine(directory, "lead.done"))}\n");
            var scriptPath = Path.Combine(directory, "lead.sh");
            File.WriteAllText(scriptPath, script.ToString());
            await pty.StartProgramAsync(lead, "sh " + TmuxEmulator.Quote(scriptPath), CancellationToken.None);
            await WaitFor(() => File.Exists(Path.Combine(directory, "killed")), "the lead to reach kill-pane");
            var scoutSeen = File.ReadAllText(Path.Combine(directory, "scout.seen")).Trim();
            var criticSeen = File.ReadAllText(Path.Combine(directory, "critic.seen")).Trim();
            Require(scoutSeen == $"scout|{teammateDirectory}|status|tty" && criticSeen == $"critic|{teammateDirectory}|status|tty",
                $"Each teammate runs in a PTY in the directory Claude Code named, with tereditor's own terminal environment: {scoutSeen} / {criticSeen}.");
            var teams = PluginJson.Convert<IReadOnlyList<TeammateList>>(await runtime.CallAsync(new("claude-code", ClaudeCodeContract.TeammatesSnapshot.Name, new StatusSnapshotParams(project), "client")));
            await WaitFor(() => pty.List().Count(terminal => terminal.Terminal.TabKey.StartsWith("terminal:teammate-", StringComparison.Ordinal)) == 1, "kill-pane to close the second teammate's terminal");
            Require(teams.Single() is { LeadTabKey: "terminal:lead" } list && list.Teammates.Select(teammate => teammate.Name).SequenceEqual(["scout"]) &&
                list.Teammates[0] is { Color: "blue", Started: true },
                "After kill-pane the lead's companions are its one remaining teammate, by name and color: " + JsonSerializer.Serialize(teams));
            File.WriteAllText(Path.Combine(directory, "checked"), "");
            await WaitFor(() => File.Exists(Path.Combine(directory, "lead.done")), "the lead to finish its calls");
            for (var index = 0; index < steps.Length; index++)
            {
                var step = steps[index];
                var output = File.ReadAllText(Path.Combine(directory, $"{index}.out"));
                var error = File.ReadAllText(Path.Combine(directory, $"{index}.err"));
                var code = int.Parse(File.ReadAllText(Path.Combine(directory, $"{index}.rc")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                // -V goes to the real tmux when one is installed, whose version may differ.
                var sameOutput = step.Args[0] == "-V" ? output.StartsWith("tmux ", StringComparison.Ordinal) : output == step.Out;
                Require(code == step.Exit && sameOutput && (step.Err is null || error == step.Err),
                    $"Through the shim, tmux {string.Join(' ', step.Args.Take(4))}… replies exit {code} {JsonSerializer.Serialize(output)} {JsonSerializer.Serialize(error)}.");
            }
            // The shim leaves every other tmux call to the user's own tmux (or says there is none), and a wrong token is refused.
            var passthrough = await Shell(shimDirectory, "tmux -L user-server list-sessions; echo rc=$?", variables);
            Require((passthrough.Contains("rc=1", StringComparison.Ordinal) || passthrough.Contains("rc=127", StringComparison.Ordinal)) && !passthrough.Contains("unknown command", StringComparison.Ordinal),
                "A tmux call that is not Claude Code's teammate server goes to the real tmux: " + passthrough.Trim());
            var refused = await runtime.ServeRouteAsync("claude-code", new("POST", "tmux/not-a-token", "", new Dictionary<string, string>(), Encoding.UTF8.GetBytes("-V\0")));
            Require(refused?.Status == 404, "The tmux route refuses an unknown terminal token.");
            // Closing the lead closes its last teammate.
            await pty.CloseTerminalAsync(lead, CancellationToken.None);
            await WaitFor(() => !pty.List().Any(terminal => terminal.Terminal.TabKey.StartsWith("terminal:teammate-", StringComparison.Ordinal)), "the lead's close to close its teammates");
        }
        finally
        {
            serving.Cancel();
            listener.Stop();
            await runtime.DisposeAsync();
            await server;
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
        }
        Console.WriteLine("PASS agent teams end to end: fake lead → shim → host → teammate PTYs, closed on kill-pane and with the lead");
    }

    private static async Task<string> Shell(string shimDirectory, string command, IReadOnlyDictionary<string, string> variables)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        foreach (var (name, value) in variables) start.Environment[name] = value;
        start.Environment["PATH"] = shimDirectory + ":" + Environment.GetEnvironmentVariable("PATH");
        start.Environment["TMUX_TMPDIR"] = Path.GetTempPath();
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(50);
        }
    }

    private static int FreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    // The launch line: the switch (kept when the user set it), the teammate mode and the shim first on PATH for this command only.
    private static void Launch()
    {
        var off = ClaudeLaunch.SessionCommand("claude", "", false, false, platform: HostPlatform.MacOS);
        Require(!off.Contains("teammate-mode", StringComparison.Ordinal) && !off.Contains(ClaudeLaunch.AgentTeamsVariable, StringComparison.Ordinal),
            "With agent teams off the launch line is unchanged.");
        var inLead = ClaudeLaunch.SessionCommand("claude", "", false, false, platform: HostPlatform.MacOS, agentTeams: ClaudeAgentTeams.InLead);
        Require(inLead.Contains("CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=\"${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}\" ", StringComparison.Ordinal) &&
            inLead.Contains(" --teammate-mode in-process", StringComparison.Ordinal) && !inLead.Contains("PATH=", StringComparison.Ordinal),
            "Teammates in the lead set the switch (the user's own value wins) and in-process mode: " + inLead);
        var terminals = ClaudeLaunch.SessionCommand("claude", "", false, false, platform: HostPlatform.Linux, agentTeams: ClaudeAgentTeams.Terminals, teammateTerminals: true);
        Require(terminals.StartsWith("TEREDITOR_UI_LAUNCH=claude CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=\"${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}\" PATH=\"${TEREDITOR_CLAUDE_TMUX_DIR:+$TEREDITOR_CLAUDE_TMUX_DIR:}$PATH\" claude ", StringComparison.Ordinal) &&
            terminals.Contains(" --teammate-mode tmux", StringComparison.Ordinal) && !terminals.Contains("TMUX=", StringComparison.Ordinal),
            "Teammates as terminals put the shim first on PATH for this command and pick tmux mode, with no TMUX set: " + terminals);
        var noShim = ClaudeLaunch.SessionCommand("claude", "", false, false, platform: HostPlatform.Linux, agentTeams: ClaudeAgentTeams.Terminals, teammateTerminals: false);
        Require(noShim.Contains(" --teammate-mode in-process", StringComparison.Ordinal) && !noShim.Contains("PATH=", StringComparison.Ordinal),
            "A host whose shim cannot run keeps teammates in the lead.");
        var windows = ClaudeLaunch.SessionCommand("claude", "", false, false, platform: HostPlatform.Windows, agentTeams: ClaudeAgentTeams.Terminals, teammateTerminals: true);
        Require(windows.StartsWith("if (-not $env:CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS) { $env:CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS='1' }; ", StringComparison.Ordinal) &&
            windows.Contains(" --teammate-mode in-process", StringComparison.Ordinal) && !windows.Contains("PATH", StringComparison.Ordinal),
            "A Windows host keeps teammates in the lead, in PowerShell's syntax: " + windows);
        var own = ClaudeLaunch.SessionCommand("claude", "--teammate-mode auto", false, false, platform: HostPlatform.Linux, agentTeams: ClaudeAgentTeams.Terminals, teammateTerminals: true);
        Require(Regex.Matches(own, "--teammate-mode").Count == 1, "A teammate mode in the arguments is not doubled.");
        Require(AgentTeamsLaunchProbe("claude --teammate-mode tmux --resume x") == "CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=\"${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}\" PATH=\"${TEREDITOR_CLAUDE_TMUX_DIR:+$TEREDITOR_CLAUDE_TMUX_DIR:}$PATH\" " &&
            AgentTeamsLaunchProbe("claude --teammate-mode=in-process") == "CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=\"${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}\" " &&
            AgentTeamsLaunchProbe("claude --resume x") == "",
            "A revived session started with agent teams gets the switch and, for tmux mode, the shim on PATH again.");
        Console.WriteLine("PASS agent teams launch line");
    }

    private static string AgentTeamsLaunchProbe(string command) => AgentTeamsLaunch.RevivePrefix(command);

    [GeneratedRegex("\"([a-z]+(?:-[a-z]+)+)\"")]
    private static partial Regex CommandLiteral();

    /// <summary>Every tmux 3.4 command (<c>tmux list-commands</c>), so a literal elsewhere in the code is not mistaken for one.</summary>
    private static readonly HashSet<string> TmuxVocabulary = new(StringComparer.Ordinal)
    {
        "attach-session", "bind-key", "break-pane", "capture-pane", "choose-buffer", "choose-client", "choose-tree", "clear-history",
        "clear-prompt-history", "clock-mode", "command-prompt", "confirm-before", "copy-mode", "customize-mode", "delete-buffer",
        "detach-client", "display-menu", "display-message", "display-popup", "display-panes", "find-window", "has-session",
        "if-shell", "join-pane", "kill-pane", "kill-server", "kill-session", "kill-window", "last-pane", "last-window", "link-window",
        "list-buffers", "list-clients", "list-commands", "list-keys", "list-panes", "list-sessions", "list-windows", "load-buffer",
        "lock-client", "lock-server", "lock-session", "move-pane", "move-window", "new-session", "new-window", "next-layout",
        "next-window", "paste-buffer", "pipe-pane", "previous-layout", "previous-window", "refresh-client", "rename-session",
        "rename-window", "resize-pane", "resize-window", "respawn-pane", "respawn-window", "rotate-window", "run-shell", "save-buffer",
        "select-layout", "select-pane", "select-window", "send-keys", "send-prefix", "server-access", "set-buffer", "set-environment",
        "set-hook", "set-option", "set-window-option", "show-buffer", "show-environment", "show-hooks", "show-messages", "show-options",
        "show-prompt-history", "show-window-options", "source-file", "split-window", "start-server", "suspend-client", "swap-pane",
        "swap-window", "switch-client", "unbind-key", "unlink-window", "wait-for"
    };

    /// <summary>
    /// Commands a bytecode CLI names for work that is not teams. Only the whole-binary scan needs them: its strings are
    /// not grouped by module, so a use of these cannot be told apart from the backend's. So the check cannot see the
    /// backend start to send one of these: only a new trace can.
    /// </summary>
    private static readonly HashSet<string> NamedElsewhereInCli = new(StringComparer.Ordinal) { "list-clients", "load-buffer", "rename-session" };

    /// <summary>
    /// Fails when the installed CLI names a tmux command the emulator does not answer. A CLI with JavaScript source is read
    /// at its tmux backend (the module that exports <c>TmuxBackend</c>, plus the backend registry's <c>tmux -V</c> probe). A
    /// bytecode CLI (2.1.353) has no modules to read, only one table that holds each string once, so all of it is scanned.
    /// </summary>
    private static void DriftCheck()
    {
        var path = FindClaude();
        if (path is null)
        {
            Console.WriteLine("SKIP agent teams version drift: no claude CLI on PATH.");
            return;
        }
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.Latin1.GetString(bytes);
        var backend = Regex.Match(text, @"export\{\w+ as TmuxBackend\}");
        HashSet<string> used;
        string source;
        if (backend.Success)
        {
            var start = text.LastIndexOf("// @bun", backend.Index, StringComparison.Ordinal);
            var module = text[Math.Max(0, start)..(backend.Index + backend.Length)];
            used = CommandLiteral().Matches(module).Select(match => match.Groups[1].Value).Where(TmuxVocabulary.Contains).ToHashSet();
            source = "the CLI's tmux backend uses";
        }
        else
        {
            used = TmuxVocabulary.Where(command => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(command)) >= 0).ToHashSet();
            if (!text.Contains("TmuxBackend not registered", StringComparison.Ordinal))
            {
                if (!used.Contains("split-window") && !used.Contains("respawn-pane"))
                {
                    Console.WriteLine($"SKIP agent teams version drift: the claude CLI at {path} has no tmux backend and names no command that starts a teammate pane.");
                    return;
                }
                throw new InvalidOperationException($"The claude CLI at {path} starts tmux panes, but its TmuxBackend is not found in either known form: trace it again and update the remarks of TmuxEmulator.");
            }
            used.ExceptWith(NamedElsewhereInCli);
            source = "the CLI's binary names";
        }
        var unknown = used.Where(command => !TmuxEmulator.Commands.Contains(command) && !TmuxEmulator.KnownNotEmulated.Contains(command)).Order().ToArray();
        Require(unknown.Length == 0, $"The installed claude CLI ({path}) names tmux commands the shim does not know: {string.Join(", ", unknown)}. Trace what it sends, then add them to TmuxEmulator and its remarks.");
        Require(used.Contains("respawn-pane") && used.Contains("split-window") && used.Contains("kill-pane"),
            "The CLI's tmux backend still launches teammates by split-window, respawn-pane and kill-pane: " + string.Join(", ", used.Order()));
        Console.WriteLine($"PASS agent teams version drift: {source} {used.Count} commands, none unknown to the shim ({string.Join(", ", used.Order())})");
    }

    private static string? FindClaude()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathRooted(directory)) continue;
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
            if (!File.Exists(candidate)) continue;
            var resolved = new FileInfo(candidate).ResolveLinkTarget(true)?.FullName ?? candidate;
            // An npm install's launcher is a script next to the bundle.
            if (new FileInfo(resolved).Length < 100_000 && Path.Combine(Path.GetDirectoryName(resolved)!, "cli.js") is var bundle && File.Exists(bundle)) return bundle;
            return resolved;
        }
        return null;
    }
}