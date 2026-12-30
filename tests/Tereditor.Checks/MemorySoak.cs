using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.UI.Docking;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// Measurement, not a gate: a long day in one headless workbench, in rounds of phases. A Claude Code and a Codex terminal and
/// a Claude chat stay open the whole day and get more output and turns every round (<c>long</c>); each round also switches
/// between two workspaces and two projects (<c>switch</c>), streams output through Claude Code, Codex, omp and Pi terminals
/// that it then closes (<c>terminals</c>), runs a chat of many tool calls and closes it (<c>chat</c>), opens and closes
/// documents and a diff (<c>documents</c>), opens and closes Settings (<c>settings</c>), and shows and refreshes the Agent and
/// Forge panes (<c>panes</c>); the first round also opens the setup guide once. The Claude fakes post the hook reports and
/// write the transcript a real CLI would, so the agent record, usage and interrupt paths run. The managed heap after full GCs
/// is printed after every phase, with each phase's growth summed over the rounds after the second at the end; then an idle
/// minute prints the process CPU, the thread pool's work and the dispatcher timers left running. <c>--memory-soak [rounds]
/// [phase]</c> runs only the named phase (and <c>long</c>'s setup). With <c>TEREDITOR_SOAK_DUMPS=&lt;dir&gt;</c> it writes a
/// gcdump after round 2 and after the last round (and a heap dump with <c>TEREDITOR_SOAK_HEAPDUMP=1</c>), taken with the
/// tools named by <c>TEREDITOR_SOAK_GCDUMP</c> and <c>TEREDITOR_SOAK_DOTNET_DUMP</c> (default: on PATH).
/// </summary>
internal static class MemorySoak
{
    private const int Mb = 1024 * 1024;
    private static readonly string[] Agents = ["claude", "codex", "omp", "pi"];
    internal static readonly string[] Phases = ["long", "switch", "terminals", "chat", "documents", "settings", "panes"];
    // Output per agent terminal per batch: one chunk is about 256 KB of colored lines, titles and progress reports.
    private const int ChunksPerBatch = 16;

    internal static void Run(string root, int rounds, string? only)
    {
        if (OperatingSystem.IsWindows()) return;
        if (only is not null && !Phases.Contains(only)) throw new ArgumentException("Unknown soak phase " + only + "; one of " + string.Join(", ", Phases));
        var directory = Path.Combine(root, "memory-soak");
        var previous = new Dictionary<string, string?>();
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home"),
            ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state"),
            ["CODEX_HOME"] = Path.Combine(directory, "codex-home"),
            ["TEREDITOR_OMP_HOME"] = Path.Combine(directory, "omp-home"),
            [Tereditor.Host.Core.Plugins.AgentSessionOwnership.DirectoryVariable] = Path.Combine(directory, "agent-sessions"),
            [ClaudeCodeContract.PluginDirectoryVariable] = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin")
        })
        {
            previous[name] = Environment.GetEnvironmentVariable(name);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(name, path);
        }
        try { RunIn(directory, Math.Max(3, rounds), only); }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void RunIn(string directory, int rounds, string? only)
    {
        using var git = new IsolatedGit(Path.Combine(directory, "git"));
        var fakesDirectory = Path.Combine(directory, "fakes");
        var fakes = WriteFakes(fakesDirectory);
        var project = Path.Combine(directory, "sample-project");
        IsolatedGit.Repository(project);
        var other = IsolatedGit.Repository(Path.Combine(directory, "other-project"));
        File.WriteAllText(Path.Combine(other, "README.md"), "# other\n");
        IsolatedGit.Run(other, "add", "-A");
        IsolatedGit.Run(other, "commit", "-m", "fixture");
        var clock = Stopwatch.StartNew();
        using var app = new E2eWorkspace(project, openFiles: false, pluginTerminals: true);
        app.Terminals.Discard = true;
        IsolatedGit.Run(project, "add", "-A");
        IsolatedGit.Run(project, "commit", "-m", "fixture");
        Until(() => app.Find<TextBlock>("BranchLabel").Text == "main");
        Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        void Settings(string plugin, object settings) => StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings(plugin, JsonSerializer.Serialize(settings))]));
        StateWrites.Wait(() => app.State!.ChangeAsync([.. Agents.Select(agent => HostStateChange.PluginEnabled(Plugin(agent), true))]));
        Settings("claude-code", new { enabled = true, command = fakes["claude"], mode = "Terminal" });
        Settings("codex", new { enabled = true, command = fakes["codex"] });
        Settings("omp", new { command = fakes["omp"], source = "system" });
        Settings("pi", new { enabled = true, command = fakes["pi"], source = "system", presentation = "terminal" });
        var registry = app.Workbench.PluginLoader!.Registry;
        foreach (var agent in Agents)
            Until(() => registry.LauncherList.FirstOrDefault(launcher => launcher.Id == agent)?.TerminalCommand(new()).Contains(fakes[agent], StringComparison.Ordinal) == true,
                "launcher " + agent);
        // A changed file for the diff tab.
        File.AppendAllText(Path.Combine(project, "notes.txt"), "changed\n");
        WorkspaceFixture.GoProjectHome(app);
        var workspace = WorkspaceFixture.CreateWorkspaceViaDialog(app);
        var growth = Phases.ToDictionary(phase => phase, _ => 0L);
        var last = Heap().Heap;
        Report("start (two workspaces, nothing open)");

        void Report(string phase, long? heap = null)
        {
            var (measured, committed, fragmented) = heap is null ? Heap() : (heap.Value, 0, 0);
            last = measured;
            var agents = app.State!.Current.TerminalAgents.Count;
            Console.WriteLine($"SOAK {phase,-40} heap {Megabytes(measured),9} committed {Megabytes(committed),9} fragmented {Megabytes(fragmented),8} rss {Megabytes(Environment.WorkingSet),9} " +
                $"replay {Megabytes(app.Terminals.HostService?.RetainedReplayBytes() ?? 0),8} agents {agents} fakes {LiveFakes(fakesDirectory)} at {clock.Elapsed.TotalSeconds:0} s");
        }

        void Phase(int round, string phase, Action body)
        {
            if (only is not null && phase != only && phase != "long") return;
            body();
            var before = last;
            Report($"round {round} {phase}");
            if (round > 2) growth[phase] += last - before;
        }

        void Switch(string path)
        {
            if (WorkspaceFixture.Active(app, path)) return;
            app.Click(WorkspaceFixture.Select(app, path));
            Until(() => WorkspaceFixture.Active(app, path));
        }

        void SwitchProjects()
        {
            for (var pass = 0; pass < 3; pass++)
            {
                Switch(workspace);
                Switch(app.Root);
                var open = app.Window.OpenProjectAsync(other);
                Until(() => open.IsCompletedSuccessfully && app.Window.WorkspaceMounted && app.Window.ProjectRoot == other);
                open = app.Window.OpenProjectAsync(app.Root);
                Until(() => open.IsCompletedSuccessfully && app.Window.WorkspaceMounted && app.Window.ProjectRoot == app.Root);
            }
        }

        // Every terminal's batch of output arrived: a chunk count of bytes beyond what it had.
        void Streamed(IReadOnlyList<(HostTerminal Body, long From)> bodies)
        {
            var expected = ChunksPerBatch * (long)Encoding.UTF8.GetByteCount(Chunk);
            var deadline = Awake.Now.AddMinutes(5);
            while (bodies.Any(item => Interlocked.Read(ref item.Body.Received) - item.From < expected))
            {
                if (Awake.Now > deadline) throw new InvalidOperationException("Agent output did not arrive: " + string.Join(", ", bodies.Select(item => item.Body.Received - item.From)));
                Settle(100);
            }
            Settle(500);
        }

        (string Key, HostTerminal Body) Terminal(string where, string agent)
        {
            var count = app.Terminals.Views.Count;
            var opened = app.Window.OpenPluginTerminalAsync(where, new() { Command = registry.LauncherList.Single(launcher => launcher.Id == agent).TerminalCommand(new()) });
            Until(() => opened.IsCompleted && app.Terminals.Views.Count > count);
            var key = opened.GetAwaiter().GetResult();
            // A record that arrives late rebuilds the tab strip, which can take a start button away in the middle of a click.
            if (agent is "claude" or "codex")
                Until(() => app.State!.Current.TerminalAgents.Any(item => item.Terminal.TabKey == key && item.Record.Kind == agent), "the fake's hook reports give its terminal an agent record");
            return (key, app.Terminals.Views[^1]);
        }

        void AgentTerminals(string where)
        {
            Switch(where);
            var started = Agents.Select(agent => Terminal(where, agent)).ToList();
            Streamed([.. started.Select(item => (item.Body, 0L))]);
            foreach (var (key, _) in started) CloseTab(key);
        }

        void CloseTab(string id)
        {
            foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
                if (app.Window.Layout.Tabs(group).Any(tab => tab.Id == id)) app.Window.Layout.Close(group, id);
            Until(() =>
            {
                app.ConfirmDialog("TerminalCloseBusyConfirm");
                return !app.Window.Layout.State.Groups.Any(group => app.Window.Layout.Tabs(group.Id).Any(tab => tab.Id == id));
            });
            app.UntilDialogsGone("TerminalCloseBusyConfirm");
        }

        DockTab[] ChatTabs() => [.. app.Window.Layout.State.Workspaces.Values.SelectMany(item => item.Documents.Values.SelectMany(tabs => tabs)).Where(tab => tab.Kind == "plugin")];

        void Show(DockTab tab)
        {
            var group = app.Window.Layout.State.Groups.First(item => app.Window.Layout.Tabs(item.Id).Any(candidate => candidate.Id == tab.Id)).Id;
            app.Window.Layout.Select(group, tab.Id);
            Until(() => View(app) is { Transcript.Header.Status: ChatStatus.Idle });
        }

        void Turns(int count, string prefix)
        {
            for (var turn = 0; turn < count; turn++)
            {
                var view = View(app)!;
                view.Input.Text = turn % 4 == 3 ? "agent " + prefix + turn : prefix + turn;
                var sent = view.Submit();
                Until(() => sent.IsCompleted);
                Until(() => View(app) is { Transcript.Header.Status: ChatStatus.Idle });
            }
        }

        DockTab OpenChat()
        {
            Switch(app.Root);
            Settings("claude-code", new { enabled = true, command = fakes["claude"], mode = "Chat" });
            // The host takes the write before the window hears of it. A start button clicked before that opens a terminal, not a chat.
            Until(() => app.Workbench.State.Current.PluginSettings.GetValueOrDefault("claude-code") is { ValueKind: JsonValueKind.Object } heard &&
                heard.TryGetProperty("mode", out var mode) && string.Equals(mode.GetString(), "chat", StringComparison.OrdinalIgnoreCase));
            Until(() => app.Window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "NewClaude" && button.IsEffectivelyVisible));
            Settle(300);
            app.UntilDialogsGone();
            var before = ChatTabs().Select(tab => tab.Id).ToHashSet();
            app.Click(app.Window.GetVisualDescendants().OfType<Button>().First(button => button.Name == "NewClaude" && button.IsEffectivelyVisible), freshGesture: false);
            Until(() => ChatTabs().Any(tab => !before.Contains(tab.Id)));
            var tab = ChatTabs().Single(tab => !before.Contains(tab.Id));
            Until(() => View(app) is { Transcript.Header.Status: ChatStatus.Idle });
            Settings("claude-code", new { enabled = true, command = fakes["claude"], mode = "Terminal" });
            return tab;
        }

        void Chat()
        {
            var tab = OpenChat();
            Turns(12, "soak ");
            foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
                if (app.Window.Layout.Tabs(group).Any(item => item.Id == tab.Id)) app.Window.Layout.Close(group, tab.Id);
            Until(() => !ChatTabs().Any(item => item.Id == tab.Id));
            Settle(300);
        }

        void Documents()
        {
            Switch(app.Root);
            app.ShowTool("files");
            foreach (var path in new[] { "README.md", "notes.txt", "LARGE.md", "DIAGRAM.md", "LINKS.md", "SPEC.md" })
            {
                app.Open(path, keep: true);
                Settle(150);
            }
            var diff = new DockTab("diff:working::notes.txt", "notes.txt · Diff", "diff", "notes.txt", Scope: "working");
            app.Window.Layout.Open(diff, keep: true);
            Settle(500);
            foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
                foreach (var tab in app.Window.Layout.Tabs(group).Where(tab => tab.Kind is "markdown" or "file" or "diff").ToArray()) app.Window.Layout.Close(group, tab.Id);
            Settle(300);
        }

        void SettingsOnce()
        {
            app.OpenSettings();
            Until(() => app.Window.OpenSettingsViews.Any());
            Settle(500);
            app.Window.OpenSettingsViews.Single().Close();
            Until(() => !app.Window.OpenSettingsViews.Any());
        }

        void Panes()
        {
            Switch(app.Root);
            app.Window.RevealToolFor(app.Window.WorkspaceRoot, "agent");
            Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "AgentPane"));
            Settle(300);
            foreach (var chip in app.Window.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Where(button => button.Name?.StartsWith("AgentChip_", StringComparison.Ordinal) == true && button.IsEffectivelyVisible).ToArray())
            {
                app.Click(chip, freshGesture: false);
                Settle(200);
            }
            app.Window.RevealToolFor(app.Window.WorkspaceRoot, "forge");
            Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ForgePane"));
            app.Window.ForgePaneControl?.Sync();
            var refresh = app.Window.RefreshAsync();
            Until(() => refresh.IsCompleted);
            Settle(300);
            app.ShowTool("files");
        }

        // The day's long-lived tabs: a Claude Code and a Codex terminal and a chat, open from the first round to the end.
        Switch(app.Root);
        var kept = new[] { Terminal(app.Root, "claude"), Terminal(app.Root, "codex") };
        Streamed([.. kept.Select(item => (item.Body, 0L))]);
        var keptChat = OpenChat();
        Turns(4, "soak kept ");
        Report("long-lived tabs open");

        void Long()
        {
            Switch(app.Root);
            var from = kept.Select(item => (item.Body, Interlocked.Read(ref item.Body.Received))).ToList();
            foreach (var (_, body) in kept) body.Send("go\r");
            Streamed(from);
            Show(keptChat);
            Turns(4, "soak kept ");
        }

        for (var round = 1; round <= rounds; round++)
        {
            Phase(round, "long", Long);
            Phase(round, "switch", SwitchProjects);
            Phase(round, "terminals", () => AgentTerminals(round % 2 == 0 ? workspace : app.Root));
            Phase(round, "chat", Chat);
            Phase(round, "documents", Documents);
            Phase(round, "settings", SettingsOnce);
            Phase(round, "panes", Panes);
            if (round == 1)
            {
                app.Window.ShowOnboarding();
                Until(() => app.Window.OpenOnboarding is not null);
                Settle(500);
                app.Window.OpenOnboarding!.SetUpLater();
                Until(() => app.Window.OpenOnboarding is null);
            }
            Switch(app.Root);
            // Test-side records of every terminal body; the app does not keep them. The kept bodies stay listed.
            app.Terminals.Views.RemoveAll(body => !kept.Any(item => ReferenceEquals(item.Body, body)));
            app.Terminals.Attaches.Clear(); app.Terminals.Started.Clear();
            if (round == 2 || round == rounds) Dump(round == 2 ? "round-2" : "end");
        }

        Console.WriteLine($"SOAK heap growth per phase, summed over rounds 3 to {rounds} ({rounds - 2} rounds):");
        foreach (var phase in Phases.Where(phase => only is null || phase == only || phase == "long"))
            Console.WriteLine($"SOAK   {phase,-12} {Megabytes(growth[phase]),9} ({Megabytes(growth[phase] / (rounds - 2))} a round)");

        // The idle minute: the kept terminals stopped streaming and the chat is shown; nobody types.
        Show(keptChat);
        Settle(5000);
        Report("idle start");
        Idle(TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("TEREDITOR_SOAK_IDLE_SECONDS"), out var seconds) ? seconds : 60));
        Report("idle end");

        // A plain terminal left in indeterminate progress (OSC 9;4;3), as a build tool can leave one: what keeps running for it.
        var count = app.Terminals.Views.Count;
        var spinning = app.Window.OpenPluginTerminalAsync(app.Root, new() { Command = Environment.GetEnvironmentVariable("TEREDITOR_SOAK_SPIN_COMMAND") ?? "printf '\\033]9;4;3\\007'; exec sleep 100000" });
        Until(() => spinning.IsCompleted && app.Terminals.Views.Count > count);
        Show(keptChat);
        Settle(3000);
        Idle(TimeSpan.FromSeconds(20), "with a terminal in indeterminate progress, ");
        Settle((int)(Tereditor.UI.Terminal.TerminalProgressStrip.BounceFor.TotalMilliseconds - 20_000 + 2000));
        Idle(TimeSpan.FromSeconds(20), "after its progress bar rests, ");
        Console.WriteLine("PASS memory soak");
    }

    // Processes of the fakes still running: a closed tab must end its agent.
    private static int LiveFakes(string fakes)
    {
        var count = 0;
        foreach (var process in Directory.EnumerateDirectories("/proc").Where(path => int.TryParse(Path.GetFileName(path), out _)))
            try { if (File.ReadAllText(Path.Combine(process, "cmdline")).Contains(fakes, StringComparison.Ordinal)) count++; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        return count;
    }

    private static ChatView? View(E2eWorkspace app) =>
        app.Window.GetLogicalDescendants().OfType<ChatView>().LastOrDefault() ?? app.Window.GetVisualDescendants().OfType<ChatView>().LastOrDefault();

    private static string Plugin(string agent) => agent == "claude" ? "claude-code" : agent;

    private static string Megabytes(long bytes) => (bytes / (double)Mb).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    internal static (long Heap, long Committed, long Fragmented) Heap()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Dispatcher.UIThread.RunJobs();
        }
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return (GC.GetTotalMemory(forceFullCollection: true), info.TotalCommittedBytes, info.FragmentedBytes);
    }

    // About 256 KB of what an agent TUI writes: colored lines, cursor moves and erases, a window title, a progress report.
    private static readonly string Chunk = BuildChunk();

    private static string BuildChunk()
    {
        var text = new StringBuilder();
        var line = 0;
        while (text.Length < 256 * 1024)
        {
            text.Append("\x1b[2K\x1b[1G\x1b[38;5;").Append(line % 200).Append("m● Working on step ").Append(line).Append("\x1b[0m ")
                .Append("Read src/Tereditor.UI/WorkbenchWindow.cs (").Append(line * 7 % 1000).Append(" lines) ").Append('·', 40).Append("\r\n");
            if (line % 64 == 0) text.Append("\x1b]0;✳ Soak ").Append(line).Append('\a');
            line++;
        }
        return text.ToString();
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static Dictionary<string, string> WriteFakes(string directory)
    {
        var fakes = new Dictionary<string, string>();
        foreach (var agent in Agents)
        {
            var folder = Path.Combine(directory, agent);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "chunk.txt"), Chunk);
            File.WriteAllText(Path.Combine(folder, "chat.sh"), ChatFake);
            var path = Path.Combine(folder, agent);
            File.WriteAllText(path, """
                #!/bin/bash
                D=$(cd "$(dirname "$0")" && pwd)
                case "$*" in *stream-json*) exec /bin/bash "$D/chat.sh" "$@" ;; esac
                # The plugins' own queries (version, auth, models) run without a terminal: answer and leave.
                if [ ! -t 0 ] || [ ! -t 1 ]; then case "$*" in *--version*) echo "AGENT_NAME 1.0.0" ;; esac; exit 0; fi
                # Claude Code's hook plugin posts lifecycle reports to the address in its terminal; the transcript grows as a real one does.
                URL="${TEREDITOR_AGENT_STATUS_URL:-}"
                SID="soak-$$-$RANDOM"
                mkdir -p "$D/transcripts"; T="$D/transcripts/$SID.jsonl"
                post() { [ "AGENT_NAME" = claude ] && [ -n "$URL" ] && curl -s --noproxy '*' -m 5 -X POST -H 'Content-Type: application/json' --data "$1" "$URL" >/dev/null 2>&1; return 0; }
                report() { post "{\"event\":\"$1\",\"session_id\":\"$SID\",\"cwd\":\"$PWD\",\"transcript_path\":\"$T\",\"model\":\"fake-model\",\"tool_name\":\"Read\"}"; }
                BIG=$(head -c 20000 /dev/zero | tr '\0' z)
                batch() {
                  report prompt_submit
                  for i in $(seq 1 CHUNK_COUNT); do
                    printf '\033]9;4;3\a'; cat "$D/chunk.txt"; printf '\033]9;4;0\a'
                    if [ "AGENT_NAME" = claude ]; then
                      N=$RANDOM$RANDOM
                      printf '%s\n' "{\"type\":\"assistant\",\"message\":{\"id\":\"m$N\",\"content\":[{\"type\":\"tool_use\",\"id\":\"t$N\",\"name\":\"Read\",\"input\":{}}],\"usage\":{\"input_tokens\":10,\"output_tokens\":$i,\"cache_read_input_tokens\":1000}}}" >> "$T"
                      printf '%s\n' "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t$N\",\"content\":\"$BIG\"}]}}" >> "$T"
                      report tool_complete
                    fi
                  done
                  report stop
                  printf '\033]0;soak done\a'
                }
                report session_start
                batch
                # The agent waits for the next prompt: every line typed starts another batch.
                while IFS= read -r line; do batch; done
                while :; do sleep 3600; done
                """.Replace("\r\n", "\n").Replace("AGENT_NAME", agent).Replace("CHUNK_COUNT", ChunksPerBatch.ToString(CultureInfo.InvariantCulture)));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            fakes[agent] = path;
        }
        return fakes;
    }

    // The chat fake of the Claude chat checks, with a turn of many tool calls with unique ids and real-sized payloads.
    private static string ChatFake => ClaudeChatChecks.FakeClaude.Replace("\r\n", "\n").Replace("*hello*)", """
        *soak*)
          emit '{"type":"stream_event","event":{"type":"message_start","message":{"id":"s'$UUID'"}},"parent_tool_use_id":null}'
          for w in $(seq 1 40); do emit '{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Looking at the code. "}},"parent_tool_use_id":null}'; done
          for c in $(seq 1 8); do
            T="toolu_${UUID}_$c"
            BIG=$(head -c $(( (c * 3779) % 30000 + 2000 )) /dev/zero | tr '\0' y)
            emit "{\"type\":\"assistant\",\"message\":{\"id\":\"m$T\",\"content\":[{\"type\":\"text\",\"text\":\"Step $c of the soak turn.\"},{\"type\":\"tool_use\",\"id\":\"$T\",\"name\":\"Read\",\"input\":{\"file_path\":\"/repo/src/File$c.cs\"}}]},\"parent_tool_use_id\":null,\"uuid\":\"a$T\"}"
            emit "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"$T\",\"content\":\"$BIG\"}]},\"parent_tool_use_id\":null}"
          done
          emit "{\"type\":\"assistant\",\"message\":{\"id\":\"f$UUID\",\"content\":[{\"type\":\"text\",\"text\":\"Done with this turn.\"}],\"usage\":{\"input_tokens\":2,\"cache_read_input_tokens\":10}},\"parent_tool_use_id\":null,\"uuid\":\"f$UUID\"}"
          result ;;
        *hello*)
        """.Replace("\r\n", "\n").Trim());

    // The idle minute: process CPU, thread pool work items and the dispatcher's running timers, by their tick targets.
    private static void Idle(TimeSpan length, string label = "")
    {
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        var items = ThreadPool.CompletedWorkItemCount;
        var contention = Monitor.LockContentionCount;
        var allocated = GC.GetTotalAllocatedBytes();
        var collections = GC.CollectionCount(0);
        var threads = ThreadTicks();
        using var ticks = new AllocationTicks();
        var clock = Stopwatch.StartNew();
        // One loop for the whole window: a token per short slice would add a timer callback on the pool every slice.
        using (var stop = new CancellationTokenSource(length)) Dispatcher.UIThread.MainLoop(stop.Token);
        process.Refresh();
        var used = process.TotalProcessorTime - cpu;
        Console.WriteLine($"SOAK idle {label}{length.TotalSeconds:0} s: process CPU {used.TotalSeconds:0.00} s ({used / clock.Elapsed * 100:0.0} % of a core), " +
            $"thread pool items {ThreadPool.CompletedWorkItemCount - items}, lock contentions {Monitor.LockContentionCount - contention}, " +
            $"allocated {Megabytes(GC.GetTotalAllocatedBytes() - allocated)}, gen0 GCs {GC.CollectionCount(0) - collections}, threads {process.Threads.Count}, timers {Timer.ActiveCount}");
        foreach (var line in DispatcherTimers()) Console.WriteLine("SOAK idle dispatcher timer: " + line);
        // CPU by thread name (Linux: clock ticks of 10 ms from /proc), so the pump's polling on the main thread stands apart.
        var after = ThreadTicks();
        foreach (var group in after.Where(item => threads.ContainsKey(item.Key)).GroupBy(item => item.Key.Name, item => item.Value - threads[item.Key])
            .Select(group => (Name: group.Key, Count: group.Count(), Ticks: group.Sum())).Where(item => item.Ticks > 0).OrderByDescending(item => item.Ticks))
            Console.WriteLine($"SOAK idle thread CPU: {group.Ticks * 10} ms on {group.Count} x {group.Name}");
        // Sampled allocations (one sample about every 100 KB) by type.
        foreach (var (type, bytes) in ticks.Bytes.OrderByDescending(item => item.Value).Take(12))
            Console.WriteLine($"SOAK idle allocated: {Megabytes(bytes)} {type}");
    }

    private static Dictionary<(int Id, string Name), long> ThreadTicks()
    {
        var result = new Dictionary<(int, string), long>();
        if (!OperatingSystem.IsLinux()) return result;
        foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
        {
            try
            {
                var stat = File.ReadAllText(Path.Combine(task, "stat"));
                // Fields after the parenthesized name: state is the first, utime the 12th and stime the 13th.
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                result[(int.Parse(Path.GetFileName(task), CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(task, "comm")).Trim())] =
                    long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture);
            }
            catch (IOException) { }
        }
        return result;
    }

    private sealed class AllocationTicks : System.Diagnostics.Tracing.EventListener
    {
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Bytes = new();

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            if (data.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) != true || data.PayloadNames is null || data.Payload is null) return;
            var type = data.PayloadNames.IndexOf("TypeName");
            var amount = data.PayloadNames.IndexOf("AllocationAmount64");
            if (type < 0 || amount < 0) return;
            var bytes = Convert.ToInt64(data.Payload[amount], CultureInfo.InvariantCulture);
            Bytes.AddOrUpdate(data.Payload[type] as string ?? "?", bytes, (_, total) => total + bytes);
        }
    }

    // Avalonia keeps its running DispatcherTimers in a private list; their ticks name who keeps the UI thread busy.
    private static IEnumerable<string> DispatcherTimers()
    {
        var field = typeof(Dispatcher).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(item => item.FieldType == typeof(List<DispatcherTimer>));
        if (field?.GetValue(Dispatcher.UIThread) is not List<DispatcherTimer> timers) { yield return "(the dispatcher's timer list was not found)"; yield break; }
        var tick = typeof(DispatcherTimer).GetField("Tick", BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (var group in timers.ToArray().GroupBy(timer =>
        {
            var handler = tick?.GetValue(timer) as Delegate;
            var target = handler?.GetInvocationList().FirstOrDefault();
            return $"{timer.Interval.TotalMilliseconds:0} ms {target?.Method.DeclaringType?.FullName}.{target?.Method.Name}";
        }))
            yield return $"{group.Count()} x {group.Key}";
    }

    // gcdump (types and sizes) and optionally a heap dump (retention paths with dotnet-dump's gcroot) of this process.
    internal static void Dump(string name)
    {
        if (Environment.GetEnvironmentVariable("TEREDITOR_SOAK_DUMPS") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        var pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        Tool(Environment.GetEnvironmentVariable("TEREDITOR_SOAK_GCDUMP") ?? "dotnet-gcdump", "collect", "-p", pid, "-o", Path.Combine(directory, name + ".gcdump"));
        if (Environment.GetEnvironmentVariable("TEREDITOR_SOAK_HEAPDUMP") == "1")
            Tool(Environment.GetEnvironmentVariable("TEREDITOR_SOAK_DOTNET_DUMP") ?? "dotnet-dump", "collect", "-p", pid, "--type", "Heap", "-o", Path.Combine(directory, name + ".dmp"));
    }

    private static void Tool(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // The diagnostics tools target an older runtime: they roll forward onto the one running these checks.
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5))) { process.Kill(); throw new TimeoutException(tool + " did not finish."); }
        Console.WriteLine($"SOAK dump: {Path.GetFileName(tool)} {string.Join(' ', arguments)}: {output.Result.Trim()} {error.Result.Trim()}");
        if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} exited {process.ExitCode}.");
    }
}