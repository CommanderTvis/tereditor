using System.Diagnostics;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Processes;
using Tereditor.Plugins.Processes.Host;
using Tereditor.Plugins.Processes.UI;

namespace Tereditor.Checks;

// The Processes plugin (Plugins.Processes/SPEC.md): the tree and its sums, the capped trend, sampling only when asked, the stop paths, and the
// plugin switch: disabled, the agent-facing owned-process management is gone; enabled, it is the #52 behaviour.
internal static class ProcessesChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeSource : IProcessSource
    {
        internal ProcessInputs Inputs = new([], [], [], []);
        internal Dictionary<int, TimeSpan> Cpu = [];
        internal readonly List<string> Stopped = [];
        public ProcessInputs Read() => Inputs;
        public (TimeSpan Cpu, long MemoryBytes)? Usage(int pid) => Cpu.TryGetValue(pid, out var cpu) ? (cpu, pid * 1_000_000L) : null;
        public string WorkspaceLabel(string workspace) => Path.GetFileName(workspace);
        public ValueTask StopLanguageServerAsync(string workspace, string serverId, CancellationToken cancellationToken) { lock (Stopped) Stopped.Add($"lang:{Path.GetFileName(workspace)}/{serverId}"); return ValueTask.CompletedTask; }
        public ValueTask StopProcessAsync(int pid, string command, CancellationToken cancellationToken) { lock (Stopped) Stopped.Add("pid:" + pid); return ValueTask.CompletedTask; }
    }

    private static readonly TerminalRef Tab1 = new("/w/alpha", "t1"), Tab2 = new("/w/alpha", "t2"), Tab3 = new("/w/beta", "t3");

    // Claude Code in alpha tab 1 (pid 11) with a spawned claude -p (12) that spawned codex exec (13) and a reported sleep (14);
    // a plain terminal in alpha tab 2 that reported vite (21); two alpha language servers. Optionally a Codex tab and a Python server in beta.
    private static FakeSource Fixture(bool secondWorkspace)
    {
        var terminals = new List<TerminalInfo> { new(Tab1, 10, "claude-code", "tab 1"), new(Tab2, 20, null, "tab 2") };
        if (secondWorkspace) terminals.Add(new(Tab3, 40, "codex", "tab 1"));
        List<(int, int, string, TimeSpan?)> table =
        [
            (10, 1, "-zsh", null), (11, 10, "node /opt/bin/claude --resume", null), (12, 11, "claude -p fix chat", null), (13, 12, "codex exec lint", null), (14, 11, "sleep 600", null), (15, 13, "make build", null),
            (20, 1, "-zsh", null), (21, 20, "vite --port 5173", null), (30, 1, "csharp-ls", null), (31, 1, "typescript-language-server --stdio", null),
            // A plain terminal's long-running dev server with its child, and a command that has only just started.
            (22, 20, "npm run dev", TimeSpan.FromMinutes(2)), (23, 22, "node vite", TimeSpan.FromMinutes(2)), (24, 20, "grep x", TimeSpan.FromSeconds(1))
        ];
        if (secondWorkspace) table.AddRange([(40, 1, "-zsh", null), (41, 40, "codex --model x", null), (32, 1, "pyright-langserver", null)]);
        List<(string, string, int)> servers = [("/w/alpha", "csharp", 30), ("/w/alpha", "typescript", 31)];
        if (secondWorkspace) servers.Add(("/w/beta", "python", 32));
        return new FakeSource
        {
            Inputs = new(terminals, table, servers, [(Tab1, 14, "dev watcher"), (Tab2, 21, "")], id => id == "csharp" ? "C# (Roslyn)" : id),
            Cpu = table.ToDictionary(row => row.Item1, _ => TimeSpan.Zero)
        };
    }

    internal static async Task Run(string root)
    {
        Tree();
        ExpansionRules();
        Workers();
        Sampling();
        await Stopping();
        StopAnyAgent();
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP processes plugin switch: the checks start sleep and a POSIX shell"); return; }
        await PluginSwitch(Path.Combine(root, "processes-switch"));
        Console.WriteLine("PASS processes: the tree groups language servers, agents and spawned agents with nesting and sums, the trend is capped, sampling happens only when asked, stops take the right path, and disabling the plugin removes owned-process management and the memory guard while enabling keeps them");
    }

    // A browser tab has no process table: its language servers are Web Workers, the only group, shown with the usage the page read.
    private static void Workers()
    {
        var snapshot = Snapshot(new FakeSource { Inputs = new([], [], [("/workspace/project", "css", 3)], [], id => id == "css" ? "CSS" : id) { Workers = true } });
        Require(snapshot.Groups is [{ Id: ProcessModel.LanguageGroup, Label: "Language servers · Web Workers" }], "A tab lists only its Web Workers group.");
        var worker = Find(snapshot.Groups, "lang:/workspace/project\0css");
        Require(worker is { Label: "CSS", Cpu: 3, MemoryBytes: 3_000_000, CanStop: true } && worker.Detail.StartsWith("worker 3", StringComparison.Ordinal),
            "A worker row carries its label, its usage and a stop, and is called a worker, not a pid.");
        Console.WriteLine("PASS processes tab: a browser tab shows its language-server Web Workers with their usage and no agent groups");
    }

    // Each pid's CPU percent is its own number, so sums are checkable by addition.
    private static ProcessSnapshot Snapshot(FakeSource source) =>
        ProcessModel.Build(source.Inputs, pid => (pid, pid * 1_000_000L), source.WorkspaceLabel, new ProcessHistory(), 1).Snapshot;

    private static ProcessNode? TryFind(IEnumerable<ProcessNode> nodes, string id) =>
        nodes.Select(node => node.Id == id ? node : TryFind(node.Children, id)).FirstOrDefault(found => found is not null);

    private static ProcessNode Find(IEnumerable<ProcessNode> nodes, string id) => TryFind(nodes, id) ?? throw new InvalidOperationException("No node " + id);

    private static void Tree()
    {
        Require(Tereditor.Host.Core.ProcessTable.Elapsed("1-02:03:04") == new TimeSpan(1, 2, 3, 4) && Tereditor.Host.Core.ProcessTable.Elapsed("12:34") == new TimeSpan(0, 12, 34) &&
            Tereditor.Host.Core.ProcessTable.Elapsed("2147483647:59:59") is null && Tereditor.Host.Core.ProcessTable.Elapsed("99999999-00:00:00") is null && Tereditor.Host.Core.ProcessTable.Elapsed("junk") is null,
            "ps's elapsed time parses, and a garbled field is unknown instead of throwing out of the whole process table.");
        var snapshot = Snapshot(Fixture(false));
        Require(snapshot.Groups.Select(group => group.Id).SequenceEqual([ProcessModel.LanguageGroup, ProcessModel.AgentGroup, ProcessModel.SpawnedGroup]), "The top groups must be Language servers, AI agents and daemons, Spawned agents.");
        Require(snapshot.Groups.Select(group => group.Label).SequenceEqual(["Language servers", "AI agents and daemons", "Spawned processes"]), "The group labels changed.");
        var languages = snapshot.Groups[0];
        Require(languages.Children.Select(node => node.Label).SequenceEqual(["C# (Roslyn)", "typescript"]), "Language servers must list one row per running server under the name Code Intelligence shows, or the id when unnamed.");
        Require(languages.Cpu == 61 && languages.MemoryBytes == 61_000_000, "A group's values must be the sum of its rows.");
        var longLine = Snapshot(new FakeSource { Inputs = new([], [(40, 1, "codex -c " + new string('x', 5000), null)], [("/w/alpha", "csharp", 40)], []) });
        Require(longLine.Groups[0].Children.Single().Detail.Length < ProcessModel.DetailCommandLimit + 60, "A tooltip must not carry a whole launch line.");
        var agent = Find(snapshot.Groups, "agent:/w/alpha\0t1");
        Require(agent.Label == "Claude Code" && agent.Pid == 11 && agent.Detail.Contains("pid 11") && agent.Detail.Contains("tab 1"), "The agent row is the agent process below the shell, with pid and tab in its tooltip.");
        var titled = Fixture(false);
        titled.Inputs = titled.Inputs with { Terminals = [new(Tab1, 10, "claude-code", "tab 1", "Fix the build"), titled.Inputs.Terminals[1]] };
        Require(Find(Snapshot(titled).Groups, "agent:/w/alpha\0t1").Label == "Fix the build", "An agent row shows its tab's title, and only an untitled tab falls back to the agent's name.");
        // A chat's headless child is listed the way ProcessesHost lists it: no shell, the agent process itself, under the chat's title.
        var chats = Fixture(false);
        chats.Inputs = chats.Inputs with
        {
            Terminals = [.. chats.Inputs.Terminals, new(new("/w/alpha", "chat:c1"), 50, "claude-code", "chat", "Review plan"), new(new("/w/alpha", "chat:c2"), 60, "claude-code", "chat", null)],
            Table = [.. chats.Inputs.Table, (50, 1, "claude --print", null), (60, 1, "claude --print", null)]
        };
        var chatRows = Snapshot(chats).Groups[1].Children;
        Require(Find(chatRows, "agent:/w/alpha\0chat:c1") is { Label: "Review plan", Pid: 50 } && Find(chatRows, "agent:/w/alpha\0chat:c2").Label == "Claude Code", "A chat session is an agent row under its chat title, and an untitled one under the agent's name.");
        Require(snapshot.Groups[1].Children.Count == 1 && snapshot.Groups[1].Children[0].Id == agent.Id, "Only terminals with an agent are in AI agents and daemons.");
        Require(TryFind(snapshot.Groups, "parent:/w/alpha\0t1") is null && agent.CanStop, "Everything forked from an agent hangs under its own row, with no separate parent row.");
        var child = Find(agent.Children, "spawn:12");
        Require(child.Label == "claude -p fix chat" && child.Children.Single().Id == "spawn:13", "A process nests under the process that forked it, whatever its depth.");
        Require(Find(child.Children, "spawn:13").Children.Single() is { Id: "spawn:15", Label: "make build" }, "Every forked process is listed under the agent, not only agents.");
        Require(agent.Children.Select(node => node.Id).SequenceEqual(["spawn:12", "owned:14"]) && Find(agent.Children, "owned:14").Label == "dev watcher", "A reported process hangs under its agent, named by its description.");
        var plain = Find(snapshot.Groups, "parent:/w/alpha\0t2");
        Require(plain.Label == "of Terminal · tab 2", "A terminal without an agent still names the starter of what it owns.");
        var server = Find(plain.Children, "spawn:22");
        Require(server.Label == "npm run dev" && server.Detail.Contains("up 2m") && server.Children.Single().Id == "spawn:23" && TryFind(snapshot.Groups, "spawn:24") is null,
            "A plain terminal lists what has been running a while, nested under its parent, and not a command that has only just started.");
        Require(ProcessModel.ExecutableOf("/opt/bin/pi --continue") == "pi" && ProcessModel.ExecutableOf("node /x/node_modules/.bin/pi") == "pi" && ProcessModel.ExecutableOf("goose session") == "goose"
            && ProcessModel.ExecutableOf("pip install x") is null, "Pi and the ACP registry's goose are agents a plain terminal lists, also through an interpreter.");
        Require(snapshot.Groups[1].Cpu == 11 + 12 + 13 + 14 + 15 && snapshot.Groups[2].Cpu == 21 + 22 + 23 && snapshot.TotalCpu == snapshot.Groups.Sum(group => group.Cpu) && snapshot.TotalMemoryBytes == snapshot.Groups.Sum(group => group.MemoryBytes), "The total is the sum of the groups and no process is counted twice.");
        Require(Find(snapshot.Groups, "spawn:12").Cpu == 12 + 13 + 15, "A row includes the spawned agents nested under it.");

        var two = Snapshot(Fixture(true));
        Require(two.Groups[0].Children.Select(node => node.Kind).SequenceEqual(["workspace", "workspace"]) && two.Groups[0].Children.Select(node => node.Label).SequenceEqual(["alpha", "beta"]), "With rows from two workspaces, each group nests its rows under workspace labels.");
        Require(Find(two.Groups, "workspace:" + ProcessModel.AgentGroup + ":/w/beta").Children.Single().Label == "Codex", "A workspace node holds that workspace's rows.");
        Require(snapshot.Groups[0].Children.All(node => node.Kind == "language"), "With one workspace there are no workspace nodes.");
    }

    private static void Sampling()
    {
        var source = Fixture(false);
        long now = 0;
        var sampler = new ProcessSampler(source) { Clock = () => now, Frequency = 1, MinimumInterval = TimeSpan.FromSeconds(1) };
        Require(sampler.Samples == 0, "Nothing may sample before it is asked.");
        var first = sampler.Sample();
        Require(sampler.Samples == 1 && first.Sequence == 1, "A request samples.");
        Require(ReferenceEquals(sampler.Sample(), first) && sampler.Samples == 1, "Calls closer than the minimum interval share one sample.");
        for (var step = 1; step <= 40; step++)
        {
            now += 2;
            foreach (var pid in source.Cpu.Keys.ToArray()) source.Cpu[pid] += TimeSpan.FromSeconds(1);
            sampler.Sample();
        }
        var last = sampler.Sample();
        Require(sampler.Samples == 41, "Every spaced request samples once: " + sampler.Samples);
        var trend = Find(last.Groups, "spawn:12").Trend;
        Require(trend.Count == ProcessesPlugin.TrendLength, "A trend keeps at most " + ProcessesPlugin.TrendLength + " samples, got " + trend.Count);
        Require(Math.Abs(Find(last.Groups, "owned:14").Cpu - 50) < 0.5, "One CPU second per two wall seconds is 50 percent, got " + Find(last.Groups, "owned:14").Cpu);
        Require(Math.Abs(Find(last.Groups, "spawn:12").Cpu - 150) < 0.5, "A row sums itself and what is nested under it.");
        source.Inputs = source.Inputs with { Owned = [] };
        now += 2;
        Require(TryFind(sampler.Sample().Groups, "owned:14") is null && sampler.Samples == 42, "A process that left the registry leaves the tree on the next sample.");
    }

    // The stop-the-tree setting follows the agent kind of a row, whatever it is: every kind a plugin registers, as a terminal tab and as a chat session,
    // gets its own process only with the setting off and everything forked from it with it on; a plain terminal's process is unaffected either way.
    private static void StopAnyAgent()
    {
        string[] kinds = [ClaudeCodeContract.Id, CodexManifest.Id, OmpManifest.Id, PiManifest.Id, AcpManifest.Id, "future-agent"];
        var terminals = new List<TerminalInfo>();
        List<(int, int, string, TimeSpan?)> table = [];
        for (var index = 0; index < kinds.Length; index++)
        {
            var (tab, chat, plain) = (100 * (index + 1), 100 * (index + 1) + 50, 1000 + index * 10);
            terminals.Add(new(new("/w/a", "tab" + index), tab, kinds[index], "tab"));
            table.AddRange([(tab, 1, "-zsh", null), (tab + 1, tab, kinds[index].Split('-')[0] + " run", null), (tab + 2, tab + 1, "sleep 600", null), (tab + 3, tab + 2, "make", null)]);
            terminals.Add(new(new("/w/a", "chat:" + index), chat + 1, kinds[index], "chat"));
            table.AddRange([(chat + 1, 1, kinds[index].Split('-')[0] + " serve", null), (chat + 2, chat + 1, "sleep 600", null), (chat + 3, chat + 2, "make", null)]);
            terminals.Add(new(new("/w/a", "plain" + index), plain, null, "tab"));
            table.AddRange([(plain, 1, "-zsh", null), (plain + 1, plain, "npm run dev", TimeSpan.FromMinutes(2)), (plain + 2, plain + 1, "node vite", TimeSpan.FromMinutes(2))]);
        }
        var (built, stops) = ProcessModel.Build(new(terminals, table, [], []), _ => null, Path.GetFileName, new ProcessHistory(), 1);
        int[] Pids(string id, bool agentChildren) => [.. ProcessModel.StopsUnder(built, stops, id, agentChildren).Select(item => item.Target.Pid!.Value).Order()];
        for (var index = 0; index < kinds.Length; index++)
        {
            var (tab, chat, plain) = (100 * (index + 1), 100 * (index + 1) + 50, 1000 + index * 10);
            // An agent whose executable is known roots at its own process, others at the terminal's shell.
            var rooted = ProcessModel.ExecutableOf(kinds[index].Split('-')[0] + " run") is not null;
            foreach (var (id, own, all) in new[] { ($"agent:/w/a\0tab{index}", rooted ? tab + 1 : tab, new[] { rooted ? tab + 1 : tab, tab + 2, tab + 3 }.Concat(rooted ? [] : [tab + 1]).Order().ToArray()), ($"agent:/w/a\0chat:{index}", chat + 1, new[] { chat + 1, chat + 2, chat + 3 }) })
            {
                Require(Find(built.Groups, id).Kind == "agent", $"A {kinds[index]} row is an agent row ({id}).");
                Require(Pids(id, true).SequenceEqual(all), $"Stopping a {kinds[index]} row with the setting on stops everything it started ({id}).");
                Require(Pids(id, false).SequenceEqual([own]), $"Stopping a {kinds[index]} row with the setting off stops only its own process ({id}).");
            }
            var spawn = $"spawn:{plain + 1}";
            Require(Pids(spawn, true).SequenceEqual([plain + 1, plain + 2]) && Pids(spawn, false).SequenceEqual([plain + 1, plain + 2]), "A non-agent row stops itself and what it forked whatever the setting.");
        }
        Console.WriteLine("PASS processes stop any agent: every agent kind, in a terminal or a chat, stops its tree with the setting on and only itself off; plain rows are unaffected");
    }

    private static async Task Stopping()
    {
        var source = Fixture(false);
        var sampler = new ProcessSampler(source);
        Require(await sampler.StopAsync(ProcessModel.LanguageGroup, default) == 0, "Nothing is stoppable before a snapshot.");
        sampler.Sample();
        Require(await sampler.StopAsync("lang:/w/alpha\0csharp", default) == 1 && source.Stopped.Single() == "lang:alpha/csharp", "A language server stops through the language service, never a signal.");
        source.Stopped.Clear();
        Require(await sampler.StopAsync(ProcessModel.LanguageGroup, default) == 2 && source.Stopped.All(item => item.StartsWith("lang:", StringComparison.Ordinal)), "Stop group stops each language server through the service.");
        source.Stopped.Clear();
        sampler.Sample();
        Require(await sampler.StopAsync("agent:/w/alpha\0t1", default) == 5 && source.Stopped.Count == 5 && source.Stopped.Contains("pid:11") && source.Stopped.Contains("pid:15"), "An agent row stops its process and everything forked from it on the graceful path.");
        source.Stopped.Clear();
        var ownOnly = new ProcessSampler(source) { StopAgentChildren = () => false };
        ownOnly.Sample();
        Require(await ownOnly.StopAsync("agent:/w/alpha\0t1", default) == 1 && source.Stopped.Single() == "pid:11", "With the setting off an agent row stops only its own process.");
        source.Stopped.Clear();
        Require(await ownOnly.StopAsync("spawn:12", default) == 3 && source.Stopped.Order().SequenceEqual(["pid:12", "pid:13", "pid:15"]), "A child row named directly still stops itself and what it forked.");
        source.Stopped.Clear();
        sampler.Sample();
        Require(await sampler.StopAsync(ProcessModel.SpawnedGroup, default) == 3 && source.Stopped.Order().SequenceEqual(["pid:21", "pid:22", "pid:23"]), "Stop group on spawned processes stops every row under it.");
        source.Stopped.Clear();
        Require(await sampler.StopAsync("pid:1", default) == 0 && await sampler.StopAsync("spawn:999", default) == 0 && source.Stopped.Count == 0, "An id the snapshot does not hold stops nothing.");
    }

    private static ProcessNode Chain(int depth) =>
        depth == 0 ? Leaf("n0", 1) : new($"n{depth}", "spawned", $"n{depth}", "", 1, 1, 1, [1], [Chain(depth - 1)], true);

    /// <summary>The pane's default expansion: subtrees that do not fit start collapsed, a user's choice wins, defaults persist, a re-decision spares touched nodes.</summary>
    private static void ExpansionRules()
    {
        // A chain n10 -> n9 -> ... -> n0 under one root row; capacity 5 fits the root plus four levels of children.
        var roots = new[] { Chain(10) };
        var none = new Dictionary<string, bool>();
        var fresh = ProcessesPanel.Expansion(roots, 5, none, none, false);
        string[] fits = ["n10", "n9", "n8", "n7"];
        foreach (var id in fits) Require(fresh.GetValueOrDefault(id), $"{id} fits and must start open.");
        Require(fresh.TryGetValue("n6", out var overflow) && !overflow, "The first subtree that overflows must start collapsed.");
        Require(!fresh.ContainsKey("n5"), "Nodes below a collapsed one are not decided.");
        Require(ProcessesPanel.Expansion(roots, int.MaxValue, none, none, false).Values.All(open => open), "With room for everything every node opens.");

        var opened = ProcessesPanel.Expansion(roots, 5, new Dictionary<string, bool> { ["n6"] = true }, fresh, false);
        Require(opened["n6"] && opened.ContainsKey("n5"), "A user's choice to open an overflowing node wins over the default.");
        var closed = ProcessesPanel.Expansion(roots, 5, new Dictionary<string, bool> { ["n9"] = false }, fresh, false);
        Require(!closed["n9"] && !closed.ContainsKey("n8"), "A user's choice to collapse a fitting node wins, and nothing below it is decided.");

        var wide = ProcessesPanel.Expansion(roots, 20, none, fresh, false);
        Require(wide["n6"] == false && wide.Keys.SequenceEqual(fresh.Keys), "Defaults persist across a refresh even when more room appeared.");

        var redecided = ProcessesPanel.Expansion(roots, 20, new Dictionary<string, bool> { ["n9"] = false }, fresh, true);
        Require(!redecided["n9"], "A re-decision keeps what the user toggled.");
        var touched = ProcessesPanel.Expansion(roots, 20, new Dictionary<string, bool> { ["n10"] = true }, fresh, true);
        Require(touched["n10"] && touched["n6"] && touched["n5"], "A re-decision opens untouched nodes that now fit.");
        Console.WriteLine("PASS processes expansion: overflowing subtrees start collapsed, a user's choice wins, defaults persist across a refresh, a re-decision spares toggled nodes");
    }

    private static ProcessNode Leaf(string id, double cpu, int trend = 3) =>
        new(id, "spawned", id, "pid " + id, 1, cpu, 1_000_000, [.. Enumerable.Range(0, trend).Select(item => cpu + item)], [], true);

    private static ProcessSnapshot Pane(int round, params string[] without)
    {
        var spawned = Enumerable.Range(0, 30).Select(index => $"spawn:{index}").Where(id => !without.Contains(id)).Select(id => Leaf(id, round)).ToArray();
        ProcessNode[] groups =
        [
            new(ProcessModel.LanguageGroup, "group", "Language servers", "", null, round, 5, [round], [Leaf("lang:a", round), Leaf("lang:b", round)], true),
            new(ProcessModel.AgentGroup, "group", "AI agents and daemons", "", null, round, 5, [round], [], false),
            new(ProcessModel.SpawnedGroup, "group", "Spawned processes", "", null, round, 5, [round], spawned, true)
        ];
        return new(round, groups, round, 15);
    }

    /// <summary>
    /// Polling must not rebuild the pane: snapshots with the same structure and new numbers keep the row controls, the scroll offset, the
    /// selection and a collapsed group; rows of vanished processes go; an equal snapshot touches nothing; a hidden pane asks for nothing.
    /// </summary>
    // Needs the headless platform: the gate runs it inside UiChecks.Run, the focused modes set the platform up first. A host-section case must not create
    // the platform itself, or later host cases run beside a live Avalonia platform and one of them hangs.
    internal static void RunUi()
    {
        var shown = false;
        var next = Pane(0);
        var panel = new ProcessesPanel(() => Task.FromResult(next), _ => Task.CompletedTask, message => throw new InvalidOperationException(message), () => shown);
        var window = new Window { Width = 400, Height = 150, Content = panel };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            panel.Poll(); panel.Poll(); panel.Poll();
            Require(panel.Requests == 0, "A hidden pane must not ask the host for a snapshot.");
            shown = true;
            panel.Poll();
            // The 150 px window cannot hold the groups' children, so under the default rule every group starts collapsed; the user opens them here.
            Require(panel.Requests == 1 && panel.RowCount == 3, $"The first visible poll asks once and collapses the groups that do not fit, got {panel.Requests} requests and {panel.RowCount} rows.");
            panel.Choose(ProcessModel.LanguageGroup, true); panel.Choose(ProcessModel.SpawnedGroup, true);
            Require(panel.RowCount == 3 + 2 + 30, $"Opening the groups shows the whole tree, got {panel.RowCount} rows.");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var ids = Enumerable.Range(0, 30).Select(index => $"spawn:{index}").Concat([ProcessModel.LanguageGroup, ProcessModel.SpawnedGroup, "lang:a"]).ToArray();
            var first = ids.ToDictionary(id => id, id => panel.RowOf(id) ?? throw new InvalidOperationException("No row " + id));

            panel.Scroll.Offset = new Vector(0, 60);
            window.UpdateLayout();
            var offset = panel.Scroll.Offset.Y;
            Require(offset > 0, "The pane must be taller than its window for this check.");
            panel.Choose("spawn:12", false);
            panel.Choose(ProcessModel.LanguageGroup, true);
            Require(panel.RowOf("lang:a") is null && panel.Selected == ProcessModel.LanguageGroup, "Collapsing a group removes its rows and selects it.");
            panel.Choose("spawn:12", false);
            for (var round = 1; round <= 6; round++)
            {
                panel.Apply(Pane(round));
                window.UpdateLayout();
            }
            foreach (var id in ids.Where(id => id != "lang:a"))
                Require(ReferenceEquals(first[id], panel.RowOf(id)), $"Row {id} was replaced by a poll.");
            Require(panel.Scroll.Offset.Y == offset, "A poll moved the scroll offset.");
            Require(panel.Selected == "spawn:12", "A poll lost the selection.");
            Require(panel.RowOf("lang:a") is null && panel.RowOf("lang:b") is null, "A collapsed group re-expanded on a poll.");

            panel.Apply(Pane(7, "spawn:7"));
            Require(panel.RowOf("spawn:7") is null && panel.RowCount == 3 + 29, "The row of a vanished process must go and no other.");
            foreach (var id in ids.Where(id => id is not ("lang:a" or "spawn:7")))
                Require(ReferenceEquals(first[id], panel.RowOf(id)), $"Row {id} was replaced when a sibling vanished.");
            // An equal snapshot is skipped entirely: a mark made on a row survives it.
            var marked = panel.RowOf("spawn:3")!;
            marked.Margin = new Thickness(1);
            panel.Apply(Pane(7, "spawn:7"));
            Require(marked.Margin == new Thickness(1), "An unchanged snapshot rewrote rows.");
            panel.Choose(ProcessModel.LanguageGroup, true);
            Require(panel.RowOf("lang:a") is not null, "Toggling the group again expands it.");
            panel.Apply(Pane(8, "spawn:7"));
            Require(panel.RowOf("lang:a") is not null && ReferenceEquals(first["spawn:3"], panel.RowOf("spawn:3")), "A returning node keeps its place.");
            ScopeChecks(window);
            LimitChecks(window);
            Console.WriteLine("PASS processes pane: polls reconcile rows in place, keeping controls, scroll, selection and collapse, dropping vanished rows, skipping equal snapshots; a hidden pane asks for nothing");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static ProcessNode Owned(string id, string workspace, double cpu) =>
        Leaf(id, cpu) with { Workspace = workspace };

    /// <summary>The project scope: a pane shows only its project's rows and sums, the toggle reveals the rest in place, stops stay on visible rows.</summary>
    private static void ScopeChecks(Window window)
    {
        ProcessNode[] mine = [Owned("spawn:1", "/p/a", 10), Owned("spawn:2", "/p/a2", 20)];
        ProcessNode[] other = [Owned("spawn:3", "/q/b", 40)];
        ProcessSnapshot Mixed() => new(1,
        [
            new(ProcessModel.LanguageGroup, "group", "Language servers", "", null, 0, 0, [], [], false),
            new(ProcessModel.SpawnedGroup, "group", "Spawned processes", "", null, 70, 3_000_000, [70], [.. mine, .. other], true)
        ], 70, 3_000_000);
        var filtered = ProcessesPanel.Filter(Mixed(), new HashSet<string> { "/p/a", "/p/a2" });
        Require(filtered.TotalCpu == 30 && filtered.TotalMemoryBytes == 2_000_000 && filtered.Groups[1].Children.Count == 2 && filtered.Groups[1].Cpu == 30 && filtered.Groups[1].Trend.Count == 3,
            "The filter keeps the project's rows and recomputes group sums and the total.");

        var stopped = new List<string>();
        var saved = new List<bool>();
        var view = new ProcessesView { Persist = saved.Add };
        var panel = new ProcessesPanel(() => Task.FromResult(Mixed()), id => { stopped.Add(id); return Task.CompletedTask; }, message => throw new InvalidOperationException(message), () => true,
            () => new HashSet<string> { "/p/a", "/p/a2" }, view);
        // Tall enough for every row, so the fit rule leaves the Spawned group open when the layout decides expansion; the fit rule has its own checks.
        window.Height = 600;
        window.Content = panel;
        panel.Apply(Mixed());
        Require(panel.RowCount == 2 + 2 && panel.RowOf("spawn:3") is null, "By default only the pane's own project is shown.");
        // Numbers stay on their columns at every depth and width: a narrow pane drops the trend column from every row at once.
        foreach (var width in new[] { 600.0, 300.0 })
        {
            window.Width = width;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var rights = panel.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Text is { } label && label.EndsWith('%') && text.IsEffectivelyVisible)
                .Select(text => Math.Round(text.TranslatePoint(new Point(text.Bounds.Width, 0), window)!.Value.X)).Distinct().ToArray();
            Require(rights.Length == 1, $"CPU numbers must share one right edge at width {width} (rows at different depths are not narrower than the pane): {string.Join(", ", rights)}");
        }
        window.Width = 400;
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        // The trend never touches the memory figure: a gap of at least 8 px separates them.
        var memory = panel.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text is { } label && (label.EndsWith(Units.NoBreak + "KB") || label.EndsWith(Units.NoBreak + "MB")) && text.IsEffectivelyVisible);
        var spark = panel.GetVisualDescendants().OfType<Tereditor.Plugins.Processes.UI.Sparkline>().First(control => control.IsEffectivelyVisible);
        var gap = spark.TranslatePoint(default, window)!.Value.X - memory.TranslatePoint(new Point(memory.Bounds.Width, 0), window)!.Value.X;
        Require(gap >= 8, $"The trend must keep a gap from the memory figure, got {gap}px.");
        var box = panel.GetLogicalDescendants().OfType<CheckBox>().Single();
        box.IsChecked = true; box.IsChecked = false;
        Require(saved.SequenceEqual([true, false]) && !view.AllProjects, "Changing the All projects box tells the plugin so it can keep the choice for the next run.");
        var row = panel.RowOf("spawn:1")!;
        panel.Choose(ProcessModel.SpawnedGroup, false);
        Require(panel.StopTargets(panel.Snapshot!.Groups[1]).SequenceEqual(["spawn:1", "spawn:2"]), "Stop group in a scoped pane names only visible rows.");
        view.AllProjects = true;
        panel.Apply(Mixed());
        Require(panel.RowCount == 2 + 3 && panel.RowOf("spawn:3") is not null && ReferenceEquals(row, panel.RowOf("spawn:1")) && panel.Selected == ProcessModel.SpawnedGroup,
            "Showing all projects adds rows in place and keeps controls and selection.");
        Require(panel.StopTargets(panel.Snapshot!.Groups[1]).SequenceEqual([ProcessModel.SpawnedGroup]), "Unscoped, Stop group stops the whole group.");
        view.AllProjects = false;
        panel.Apply(new ProcessSnapshot(2, [.. Mixed().Groups.Select(group => group with { Children = [.. group.Children.Where(child => child.Workspace != "/p/a" && child.Workspace != "/p/a2")] })], 40, 1_000_000));
        Require(panel.RowCount == 0 && panel.Snapshot!.TotalCpu == 0, "A project with nothing running shows no rows (and the message).");
    }

    /// <summary>"Memory limit for this terminal…": the pane finds the terminal of a row (a terminal's row or one below it, never a chat) and saves its own limit in the plugin's settings; Automatic removes it.</summary>
    private static void LimitChecks(Window window)
    {
        var terminal = new TerminalRef("/p/a", "tab1");
        var agent = Owned("agent:/p/a\0tab1", "/p/a", 5) with { Kind = "agent", Children = [Owned("spawn:9", "/p/a", 1)] };
        var chat = Owned("agent:/p/a\0chat:7", "/p/a", 1) with { Kind = "agent" };
        var snapshot = new ProcessSnapshot(1, [new(ProcessModel.AgentGroup, "group", "AI agents and daemons", "", null, 6, 3_000_000, [6], [agent, chat], true)], 6, 3_000_000);
        var current = new ProcessesSettings();
        var panel = new ProcessesPanel(() => Task.FromResult(snapshot), _ => Task.CompletedTask, message => throw new InvalidOperationException(message), () => true, null, null,
            () => current, edit => { current = edit(current); return Task.CompletedTask; });
        window.Content = panel;
        panel.Apply(snapshot);
        Require(panel.TerminalOf(agent.Id) == terminal && panel.TerminalOf("spawn:9") == terminal, "A terminal's row and the rows below it belong to that terminal.");
        Require(panel.TerminalOf(chat.Id) is null && panel.TerminalOf(ProcessModel.AgentGroup) is null && panel.TerminalOf("nothing") is null, "A chat, a group and an unknown row have no terminal limit.");
        Require(current.TerminalLimitOf(terminal) == 0, "A terminal follows the Settings value until the user sets its own.");
        panel.SetLimitAsync(terminal, TerminalLimit.NoLimit).GetAwaiter().GetResult();
        Require(current.TerminalLimitOf(terminal) == TerminalLimit.NoLimit && current.TerminalLimits.Length == 1, "No limit is saved for this terminal only.");
        panel.SetLimitAsync(terminal, 4096).GetAwaiter().GetResult();
        Require(current.TerminalLimitOf(terminal) == 4096 && current.TerminalLimits.Length == 1, "A new value replaces the old one.");
        Require(current.TerminalLimitOf(new TerminalRef("/p/a", "tab2")) == 0, "Another terminal is untouched.");
        panel.SetLimitAsync(terminal, 0).GetAwaiter().GetResult();
        Require(current.TerminalLimits.Length == 0, "Automatic removes the terminal's own limit.");
    }

    private static async Task PluginSwitch(string directory)
    {
        Directory.CreateDirectory(directory);
        var state = new HostStateStore(directory);
        await using var service = new PtyTerminalService("/bin/sh", recordingsDirectory: Path.Combine(directory, "terminals"));
        state.Terminals = service;
        await using var runtime = new PluginRuntime(new PluginHostSeams { StateDirectory = directory, State = state, Builtins = BuiltinPlugins.All });
        await runtime.Start();
        async Task Set(bool on)
        {
            await state.ChangeAsync([HostStateChange.PluginEnabled(ProcessesPlugin.Id, on)]);
            await runtime.Schedule();
        }
        var tab = new TerminalRef(directory, "tab");
        bool HasTools() => runtime.McpTools(tab, directory).Select(tool => tool.Name).Intersect([ProcessesPlugin.ReportTool, ProcessesPlugin.ReleaseTool, ProcessesPlugin.StatusTool]).Count() == 3;
        bool HasPrompt() => runtime.PromptTexts(ClaudeCodeContract.Id, PromptPlacement.Section).Any(text => text.Contains("owned_process_report", StringComparison.Ordinal));

        Require(ProcessesPlugin.Manifest.EnabledByDefault, "The Processes plugin must be on by default.");
        Require(ProcessesPlugin.Manifest.WireVersion == ProcessesContract.Contract.WireVersion && ProcessesContract.Contract.Methods.Any(method => method.Name == ProcessesContract.Limits.Name),
            "The UI half and the host half agree on the contract that carries the automatic limits.");

        // Settings asks the host for its automatic limits: the host's memory and its wording, through the plugin's own method and wire types.
        service.PhysicalBytes = () => 20L << 30;
        var answer = await runtime.CallAsync(new(ProcessesPlugin.Id, ProcessesContract.Limits.Name, new MemoryLimitsParams(), "check"));
        Require(answer is MemoryLimitsResult { Automatic: { PhysicalBytes: 20L << 30, PerTerminalBytes: var perTerminalBytes, PerTerminal: "6.7 GB (a third of 20 GB)", Total: "12 GB (60% of 20 GB)" } }
            && perTerminalBytes == (20L << 30) / 3, "The host answers with its own memory and the limits it enforces: " + answer);
        var wire = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine([.. ProcessesContract.Contract.Json]) };
        Require(System.Text.Json.JsonSerializer.Deserialize<MemoryLimitsResult>(System.Text.Json.JsonSerializer.Serialize((MemoryLimitsResult)answer!, wire), wire) is { Automatic.PerTerminal: "6.7 GB (a third of 20 GB)" },
            "The answer crosses the wire to a remote or browser client unchanged.");
        service.PhysicalBytes = () => 0;
        Require(await runtime.CallAsync(new(ProcessesPlugin.Id, ProcessesContract.Limits.Name, new MemoryLimitsParams(), "check")) is MemoryLimitsResult { Automatic: null },
            "A host that does not know its memory gives no numbers rather than a guess.");
        Require(!service.GuardOn && new ProcessHostSeam(state).MemoryGuardEvents().Count == 0, "Enabled, the plugin still leaves the memory guard off until the user switches it on.");
        await state.ChangeAsync([HostStateChange.PluginSettings(ProcessesPlugin.Id, """{"memoryGuard":true}""")]);
        Require(service.GuardOn, "Switched on, the plugin gives the memory guard its limits.");
        Require(service.Owned.Enabled && HasTools() && HasPrompt(), "Enabled (the default), the plugin owns the report and release tools, the prompt section and the registry switch.");
        using var survivor = Process.Start(new ProcessStartInfo("sleep", "600") { UseShellExecute = false }) ?? throw new InvalidOperationException("sleep did not start.");
        try
        {
            service.Owned.Report(tab, survivor.Id, "kept alive", []);
            Require(service.Owned.List().Count == 1, "An enabled plugin keeps the registry working.");

            // The guard's switch and limits are the plugin's settings and apply at the next sample.
            await state.ChangeAsync([HostStateChange.PluginSettings(ProcessesPlugin.Id, """{"memoryGuard":false}""")]);
            Require(!service.GuardOn && service.Owned.Enabled, "The plugin's memory guard switch turns the guard off and leaves the rest of the plugin on.");
            await state.ChangeAsync([HostStateChange.PluginSettings(ProcessesPlugin.Id, """{"memoryGuard":true,"perTerminalMb":4096,"protect":["postgres"]}""")]);
            Require(service.GuardOn, "Switching it on again turns the guard on.");

            await Set(false);
            Require(!service.GuardOn, "Disabled, the plugin withdraws the memory guard: nothing is sampled, stopped or shown.");
            Require(!service.Owned.Enabled && !HasTools() && !HasPrompt(), "Disabled, there is no owned-process registration tool, no prompt section and no management.");
            Require(service.Owned.List().Count == 0 && !survivor.HasExited, "Disabling forgets the records and leaves the processes running.");
            try { service.Owned.Report(tab, survivor.Id, null, []); throw new InvalidOperationException("A disabled plugin must refuse to register a process."); }
            catch (ArgumentException) { }
            await service.Owned.StopAllAsync();
            Require(!survivor.HasExited, "Disabled, the quit sweep stops no agent-owned process.");

            await Set(true);
            Require(service.GuardOn && service.Owned.Enabled && HasTools() && HasPrompt(), "Enabling again restores the tools, the prompt section, the registry and the guard without a restart.");
            service.Owned.Report(tab, survivor.Id, "again", []);
            Require(service.Owned.List().Count == 1, "Management works again after re-enabling.");
        }
        finally
        {
            if (!survivor.HasExited) { survivor.Kill(); survivor.WaitForExit(); }
        }
    }
}