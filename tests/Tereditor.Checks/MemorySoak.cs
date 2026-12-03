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
/// Measurement, not a gate: a long day in one headless workbench, repeated in rounds. Each round switches between two
/// workspaces and two projects, streams output through Claude Code, Codex, omp and Pi terminals (fakes), runs a Claude chat
/// with many tool calls and closes it, opens and closes documents and a diff, opens and closes Settings, shows and refreshes
/// the Agent and Forge panes; the first round also opens the setup guide once. After every round the managed heap after full
/// GCs is printed; at the end, an idle minute with two agent terminals and a chat open prints the process CPU, the thread
/// pool's work and the dispatcher timers left running. With <c>TEREDITOR_SOAK_DUMPS=&lt;dir&gt;</c> it writes a gcdump after
/// round 1 and after the last round (and a heap dump with <c>TEREDITOR_SOAK_HEAPDUMP=1</c>), taken with the tools named by
/// <c>TEREDITOR_SOAK_GCDUMP</c> and <c>TEREDITOR_SOAK_DOTNET_DUMP</c> (default: on PATH).
/// </summary>
internal static class MemorySoak
{
    private const int Mb = 1024 * 1024;
    private static readonly string[] Agents = ["claude", "codex", "omp", "pi"];
    // Output per agent terminal per round: one chunk is about 256 KB of colored lines, a title and progress reports.
    private const int ChunksPerRound = 16;

    internal static void Run(string root, int rounds)
    {
        if (OperatingSystem.IsWindows()) return;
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
        try { RunIn(directory, rounds); }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    private sealed record Row(string Phase, long Heap, long Committed, long Fragmented, long Rss, TimeSpan Took);

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void RunIn(string directory, int rounds)
    {
        using var git = new IsolatedGit(Path.Combine(directory, "git"));
        var fakes = WriteFakes(Path.Combine(directory, "fakes"));
        var project = Path.Combine(directory, "sample-project");
        IsolatedGit.Repository(project);
        var other = IsolatedGit.Repository(Path.Combine(directory, "other-project"));
        File.WriteAllText(Path.Combine(other, "README.md"), "# other\n");
        IsolatedGit.Run(other, "add", "-A");
        IsolatedGit.Run(other, "commit", "-m", "fixture");
        var rows = new List<Row>();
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
        Measure("start (both workspaces, nothing open)");

        void Measure(string phase)
        {
            var (heap, committed, fragmented) = Heap();
            rows.Add(new(phase, heap, committed, fragmented, Environment.WorkingSet, clock.Elapsed));
            Console.WriteLine($"SOAK {phase,-44} heap {Megabytes(heap),9} committed {Megabytes(committed),9} fragmented {Megabytes(fragmented),9} rss {Megabytes(Environment.WorkingSet),9} at {clock.Elapsed.TotalSeconds,6:0} s");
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

        List<(string Workspace, string Key)> AgentTerminals(string where, bool keep)
        {
            Switch(where);
            var started = new List<(string, string, HostTerminal)>();
            foreach (var agent in Agents)
            {
                var count = app.Terminals.Views.Count;
                var opened = app.Window.OpenPluginTerminalAsync(where, new() { Command = registry.LauncherList.Single(launcher => launcher.Id == agent).TerminalCommand(new()) });
                Until(() => opened.IsCompleted && app.Terminals.Views.Count > count);
                started.Add((where, opened.GetAwaiter().GetResult(), app.Terminals.Views[^1]));
            }
            // A long stretch of agent output: every terminal receives its rounds of chunks.
            var expected = ChunksPerRound * (long)Chunk.Length;
            var deadline = Awake.Now.AddMinutes(5);
            while (started.Any(item => Interlocked.Read(ref item.Item3.Received) < expected))
            {
                if (Awake.Now > deadline) throw new InvalidOperationException("Agent output did not arrive: " + string.Join(", ", started.Select(item => item.Item3.Received)));
                Settle(100);
            }
            Settle(500);
            if (keep) return [.. started.Select(item => (item.Item1, item.Item2))];
            foreach (var (_, key, _) in started) CloseTab(key);
            return [];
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

        DockTab? Chat(bool keep)
        {
            Switch(app.Root);
            Settings("claude-code", new { enabled = true, command = fakes["claude"], mode = "Chat" });
            Until(() => app.Window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "NewClaude" && button.IsEffectivelyVisible));
            Settle(300);
            app.UntilDialogsGone();
            DockTab[] ChatTabs() => [.. app.Window.Layout.State.Workspaces.Values.SelectMany(item => item.Documents.Values.SelectMany(tabs => tabs)).Where(tab => tab.Kind == "plugin")];
            var before = ChatTabs().Select(tab => tab.Id).ToHashSet();
            app.Click(app.Window.GetVisualDescendants().OfType<Button>().First(button => button.Name == "NewClaude" && button.IsEffectivelyVisible), freshGesture: false);
            Until(() => ChatTabs().Any(tab => !before.Contains(tab.Id)));
            var tab = ChatTabs().Single(tab => !before.Contains(tab.Id));
            Until(() => View(app) is { Transcript.Header.Status: ChatStatus.Idle });
            for (var turn = 0; turn < 12; turn++)
            {
                var view = View(app)!;
                view.Input.Text = turn % 4 == 3 ? "agent soak " + turn : "soak " + turn;
                var sent = view.Submit();
                Until(() => sent.IsCompleted);
                Until(() => View(app) is { Transcript.Header.Status: ChatStatus.Idle });
            }
            Settings("claude-code", new { enabled = true, command = fakes["claude"], mode = "Terminal" });
            if (keep) return tab;
            foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
                if (app.Window.Layout.Tabs(group).Any(item => item.Id == tab.Id)) app.Window.Layout.Close(group, tab.Id);
            Until(() => !ChatTabs().Any(item => item.Id == tab.Id));
            Settle(300);
            return null;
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

        for (var round = 1; round <= rounds; round++)
        {
            SwitchProjects();
            AgentTerminals(round % 2 == 0 ? workspace : app.Root, keep: false);
            Chat(keep: false);
            Documents();
            SettingsOnce();
            Panes();
            if (round == 1)
            {
                app.Window.ShowOnboarding();
                Until(() => app.Window.OpenOnboarding is not null);
                Settle(500);
                app.Window.OpenOnboarding!.SetUpLater();
                Until(() => app.Window.OpenOnboarding is null);
            }
            Switch(app.Root);
            // Test-side records of every terminal body; the app does not keep them.
            app.Terminals.Views.Clear(); app.Terminals.Attaches.Clear(); app.Terminals.Started.Clear();
            Settle(1000);
            Measure($"round {round}");
            if (round == 1 || round == rounds) Dump(round == 1 ? "round-1" : "end");
        }

        // The idle minute: two agent terminals that stopped streaming and a chat stay open, nobody types.
        AgentTerminals(app.Root, keep: true);
        Chat(keep: true);
        Switch(app.Root);
        Settle(5000);
        Measure("idle start (2+2 terminals, chat open)");
        Idle(TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("TEREDITOR_SOAK_IDLE_SECONDS"), out var seconds) ? seconds : 60));
        Measure("idle end");

        var first = rows[1];
        var last = rows[rounds];
        Console.WriteLine($"SOAK growth from round 1 to round {rounds}: heap {Megabytes(last.Heap - first.Heap)}, {Megabytes((last.Heap - first.Heap) / Math.Max(1, rounds - 1))} per round");
        Console.WriteLine("PASS memory soak");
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
            File.WriteAllText(path, $$"""
                #!/bin/bash
                D=$(cd "$(dirname "$0")" && pwd)
                case "$*" in *stream-json*) exec /bin/bash "$D/chat.sh" "$@" ;; esac
                # The plugins' own queries (version, auth, models) run without a terminal: answer and leave.
                if [ ! -t 0 ] || [ ! -t 1 ]; then case "$*" in *--version*) echo "{{agent}} 1.0.0" ;; esac; exit 0; fi
                for i in $(seq 1 {{ChunksPerRound}}); do printf '\033]9;4;3\a'; cat "$D/chunk.txt"; printf '\033]9;4;0\a'; done
                printf '\033]0;soak done\a'
                # The agent stays, as a CLI waiting for the next prompt does.
                while :; do sleep 3600; done
                """.Replace("\r\n", "\n"));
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
    private static void Idle(TimeSpan length)
    {
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        var items = ThreadPool.CompletedWorkItemCount;
        var contention = Monitor.LockContentionCount;
        var allocated = GC.GetTotalAllocatedBytes();
        var collections = GC.CollectionCount(0);
        var clock = Stopwatch.StartNew();
        var jobs = 0L;
        var busy = TimeSpan.Zero;
        while (clock.Elapsed < length)
        {
            var started = Stopwatch.GetTimestamp();
            using (var stop = new CancellationTokenSource(10)) Dispatcher.UIThread.MainLoop(stop.Token);
            busy += Stopwatch.GetElapsedTime(started);
            jobs++;
        }
        process.Refresh();
        var used = process.TotalProcessorTime - cpu;
        Console.WriteLine($"SOAK idle {length.TotalSeconds:0} s: process CPU {used.TotalSeconds:0.00} s ({used / clock.Elapsed * 100:0.0} % of a core, the pump's own polling included), " +
            $"thread pool items {ThreadPool.CompletedWorkItemCount - items}, lock contentions {Monitor.LockContentionCount - contention}, " +
            $"allocated {Megabytes(GC.GetTotalAllocatedBytes() - allocated)}, gen0 GCs {GC.CollectionCount(0) - collections}, threads {process.Threads.Count}, timers {Timer.ActiveCount}");
        foreach (var line in DispatcherTimers()) Console.WriteLine("SOAK idle dispatcher timer: " + line);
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
    private static void Dump(string name)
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
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5))) { process.Kill(); throw new TimeoutException(tool + " did not finish."); }
        Console.WriteLine($"SOAK dump: {tool} {string.Join(' ', arguments)} exited {process.ExitCode}: {output.Result.Trim()} {error.Result.Trim()}");
    }
}
