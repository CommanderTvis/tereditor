using System.Net;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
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
using Tereditor.Plugins.Api;
using Tereditor.Plugins.BranchGraph;
using Tereditor.Plugins.BranchGraph.Host;
using Tereditor.Plugins.BranchGraph.UI;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

internal static class BranchGraphChecks
{
    private const string Tool = "plugin:branch-graph:graph";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Git(string root, params string[] arguments) => IsolatedGit.Run(root, arguments).Trim();

    private static string Repository(string root) => Path.Combine(root, "branch-graph", "repo");

    internal static async Task RunHostAsync(string root)
    {
        Parsing();
        Lanes();
        var source = Environment.GetEnvironmentVariable("TEREDITOR_TEST_GIT_SOURCE");
        if (source is null) { Console.WriteLine("SKIP branch graph Git fixtures: set TEREDITOR_TEST_GIT_SOURCE to an existing clone."); return; }
        var repo = Repository(root);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-b", "main");
        Git(repo, "fetch", "--no-tags", "--depth=600", source, "HEAD");
        Git(repo, "checkout", "-B", "main", "FETCH_HEAD");
        Git(repo, "branch", "feature-one", "main~2");
        Git(repo, "branch", "a-branch-name-long-enough-to-shove-the-row-sideways-and-then-some", "main");
        Git(repo, "worktree", "add", "--detach", Path.Combine(root, "branch-graph", "secondary"), "main~2");
        var sha = Git(repo, "rev-parse", "HEAD");
        await using var server = RemoteServer.Create(repo, IPAddress.Loopback, 0, "graph", Path.Combine(root, "branch-graph", "state"));
        await server.StartAsync();
        try
        {
            var state = server.Services.GetRequiredService<IHostStateService>();
            await state.ChangeAsync([HostStateChange.OpenProject(repo)]);
            var runtime = server.Services.GetRequiredService<Tereditor.Host.Core.Plugins.PluginRuntime>();
            var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var remote = new RemotePluginAdapter(address, "graph");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while ((await remote.ListAsync(timeout.Token)).Single(entry => entry.Id == BranchGraphPlugin.Id).Status != PluginStatus.Active)
                await Task.Delay(25, timeout.Token);
            using var projectRemote = new RemoteProjectAdapter(address, "graph");
            await projectRemote.OpenProjectAsync(repo, timeout.Token);
            foreach (var projects in new IProjectServices[] { new LocalProjectAdapter(new ProjectServices(repo)), projectRemote })
            {
                Require((await projects.ListCommitsAsync("", timeout.Token)).Count == 0 && await projects.GetCommitAsync(sha, timeout.Token) is { Sha: var found } && found == sha,
                    "An explicit commit lookup works without a comparison menu.");
                var old = Git(repo, "rev-parse", "main~450");
                Require(await projects.GetCommitAsync(old, timeout.Token) is { Sha: var older } && older == old && await projects.GetCommitAsync("deadbeef", timeout.Token) is null,
                    "Old history is independently readable and missing commits are absent.");
            }
            var leak = Path.Combine(repo, "patch-leak");
            foreach (var plugins in new IPluginService[] { new LocalPluginAdapter(runtime), remote })
            {
                async Task<T> Call<T>(string method, object parameters) => PluginJson.Convert<T>(await plugins.CallAsync(new(BranchGraphPlugin.Id, method, parameters, "graph-checks"), timeout.Token));
                var first = await Call<GitGraph>("graph", new GitGraphParams(repo));
                Require(first.Commits.Count == GraphBuild.Page && first.HasMore && first.Commits[0].Sha == sha, "The first graph page is bounded and reports older history.");
                Require(first.Commits.Any(commit => commit.Refs.Contains("feature-one")) && first.Worktrees.Count == 2, "Branch decorations and both worktrees reach the graph.");
                var second = await Call<GitGraph>("graph", new GitGraphParams(repo, GraphBuild.Page));
                Require(second.Commits.Count > 0 && !second.Commits.Any(commit => first.Commits.Any(before => before.Sha == commit.Sha)), "The next page starts after the first.");
                var expected = GraphBuild.ParseLog(Git(repo, GraphBuild.LogArgs(0).ToArray()));
                Require(JsonSerializer.Serialize(first.Commits, PluginJson.Options) == JsonSerializer.Serialize(expected.Commits, PluginJson.Options), "The plugin page matches Git's history over each adapter.");
                var patch = await Call<GitPatch>("patch", new GitPatchParams(repo, sha));
                Require(patch.Patch.StartsWith("From " + sha, StringComparison.Ordinal), "The patch method returns format-patch of the commit.");
                Require((await Call<GitGraphChecks>("checks", new GitGraphChecksParams(repo, [sha]))).Commits.Count == 0, "A repository without a repo host answers no checks, not an error.");
                foreach (var (method, parameters, reason) in new (string, object, string)[]
                {
                    ("graph", new GitGraphParams("unknown"), "Unknown project"),
                    ("patch", new GitPatchParams(repo, "deadbeef"), "Could not generate patch"),
                    ("patch", new GitPatchParams(repo, "--output-directory=" + leak), "Not a commit name.")
                })
                {
                    try { await Call<object>(method, parameters); throw new InvalidOperationException("An invalid graph call was accepted."); }
                    catch (PluginCallException error) { Require(error.Message.Contains(reason, StringComparison.Ordinal), "The graph failure retains its reason: " + error.Message); }
                }
                Require(!Directory.Exists(leak), "A commit name must never reach Git as an option.");
            }
            Console.WriteLine("PASS branch graph local/remote host: bounded pages, refs, worktrees, commit patch and failures");
        }
        finally { await server.StopAsync(); }
    }

    internal static void RunUi(string root)
    {
        CommitReviews(root, remote: false);
        CommitReviews(root, remote: true);
        Fixtures(root);
        LayoutChecks(root);
        HoverChecks(root);
        var repo = Repository(root);
        if (!Directory.Exists(Path.Combine(repo, ".git"))) return;
        RunUi(root, remote: false);
        RunUi(root, remote: true);
        using var plain = new E2eWorkspace(Path.Combine(root, "branch-graph", "plain"), profileRoot: Path.Combine(root, "branch-graph", "plain-profile"));
        E2eWorkspace.Until(() => plain.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
        Require(!plain.Window.Layout.Tools.Any(tool => tool.Id == Tool), "A Gitless workspace withholds the manifest's RequiresGit tool.");
    }

    private static void CommitReviews(string root, bool remote)
    {
        var mode = remote ? "remote" : "local";
        var directory = Path.Combine(root, "graph-reviews-" + mode);
        var repo = IsolatedGit.Repository(Path.Combine(directory, "repo"), ("a.txt", "before\n"), ("b.txt", "before\n"));
        var seed = Git(repo, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "committed a\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "committed b\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-m", "change two files");
        var changed = Git(repo, "rev-parse", "HEAD");
        Git(repo, "commit", "--allow-empty", "-m", "empty commit");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "uncommitted content\n");
        var server = remote ? RemoteServer.Create(repo, IPAddress.Loopback, 0, "graph-review", Path.Combine(directory, "state")) : null;
        try
        {
            if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            using var app = server is null ? new E2eWorkspace(repo, profileRoot: Path.Combine(directory, "profile"))
                : new E2eWorkspace(new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
                    "graph-review", repo, Path.Combine(directory, "profile"), repo);
            Open(app, repo);
            app.Window.Activate();
            E2eWorkspace.Until(() => ReferenceEquals(app.Workbench.ActiveWindow, app.Window) && Panel(app).Rows == 3);
            Tereditor.UI.ChangesReviewPane? Review() => app.Window.GetLogicalDescendants().OfType<Tereditor.UI.ChangesReviewPane>().SingleOrDefault(pane => pane.IsEffectivelyVisible);
            string[] Paths() => Review()?.GetLogicalDescendants().OfType<Border>().Where(control => control.Name == "ReviewSection")
                .Select(control => (string)control.Tag!).Order().ToArray() ?? [];
            void View(string subject)
            {
                app.Window.Layout.RestoreTool(Tool);
                app.ContextAction(Row(Panel(app), subject), "View changes");
            }
            app.Click(Row(Panel(app), "change two files"));
            E2eWorkspace.Until(() => Paths().SequenceEqual(["a.txt", "b.txt"]) &&
                Review()!.GetLogicalDescendants().OfType<Tereditor.UI.Rendering.DiffView>().Count() == 2);
            Require(app.Tabs.Single(tab => tab.Kind == "changes") is { Scope: "commit", Preview: false } tab && tab.Comparison == changed,
                "View changes opens a kept review pinned to the clicked commit.");
            var text = string.Join("\n", Review()!.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>().Select(editor => editor.Text));
            if (Tereditor.Scintilla.ScintillaEditor.IsSupported)
                Require(text.Contains("committed a", StringComparison.Ordinal) && text.Contains("committed b", StringComparison.Ordinal) &&
                    !text.Contains("uncommitted content", StringComparison.Ordinal), "The review shows the commit's contents, excluding working-tree edits.");
            Require(!Review()!.GetLogicalDescendants().OfType<Button>().Any(button => button.Name is "DiffKeepBlock" or "DiffRevertBlock" or "DiffRevertFile"),
                "Historical review offers no Keep or revert actions.");
            View("change two files");
            Require(app.Tabs.Count(tab => tab.Kind == "changes") == 1, "Reopening a commit reuses its review tab.");
            View("seed");
            E2eWorkspace.Until(() => Paths().SequenceEqual(new[] { "README.md", "a.txt", "b.txt" }.Order()));
            Require(app.Tabs.Any(tab => tab.Kind == "changes" && tab.Comparison == seed), "A root commit opens its added files.");
            View("empty commit");
            E2eWorkspace.Until(() => Review()?.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "No changes in this scope.") == true);
            Require(app.Tabs.Count(tab => tab.Kind == "changes") == 3, "Different commits keep independent review tabs, including empty commits.");
            Console.WriteLine($"PASS branch graph {mode} commit reviews: contents, root, empty, tab reuse and historical actions");
        }
        finally
        {
            if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }

    private static void RunUi(string root, bool remote)
    {
        var repo = Repository(root);
        var mode = remote ? "remote" : "local";
        var profile = Path.Combine(root, "branch-graph", "profile-" + mode);
        var server = remote ? RemoteServer.Create(repo, IPAddress.Loopback, 0, "graph-ui", Path.Combine(root, "branch-graph", "ui-state")) : null;
        try
        {
            if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            using var app = server is null ? new E2eWorkspace(repo, profileRoot: profile)
                : new E2eWorkspace(new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "graph-ui", repo, profile, repo);
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
            Scenario(app);
            Console.WriteLine($"PASS branch graph {mode} UI lifecycle");
        }
        finally
        {
            if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }

    private static void Scenario(E2eWorkspace app)
    {
        var repo = app.Root;
        var window = app.Window;
        E2eWorkspace.Until(() => app.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
        E2eWorkspace.Until(() => window.Layout.Tools.Any(tool => tool.Id == Tool));
        window.Layout.RestoreTool(Tool);
        E2eWorkspace.Until(() => window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.Rows > 0));
        var panel = window.GetLogicalDescendants().OfType<GraphPanel>().Single();
        Require(panel.Rows == 400 && panel.Built < panel.Rows, "History is windowed, with older rows retained as data.");
        var rows = window.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "GraphCommit").ToArray();
        Require(rows.All(row => row.Bounds.Height == 40) && rows.SelectMany(row => row.GetLogicalDescendants().OfType<LaneArt>()).Select(art => art.Bounds.Width).Distinct().Count() == 1,
            "Each row shares a gutter and is exactly as tall as its lane art.");
        var sha = Git(repo, "rev-parse", "HEAD");
        var firstRow = rows[0];
        app.Click(firstRow, mouseButton: Avalonia.Input.MouseButton.Right);
        E2eWorkspace.Until(() => firstRow.ContextMenu!.IsOpen);
        var reads = panel.Reads;
        // A repository change the graph does not draw (a ref outside branches) reads history again and finds it unchanged.
        Git(repo, "update-ref", "refs/graph-nudge/" + Guid.NewGuid().ToString("N"), "HEAD");
        E2eWorkspace.Until(() => panel.Reads > reads);
        Require(firstRow.ContextMenu!.IsOpen && firstRow.GetLogicalAncestors().Contains(panel) &&
            ReferenceEquals(firstRow, window.GetLogicalDescendants().OfType<Button>().First(button => button.Name == "GraphCommit")),
            "An unchanged Git refresh preserves the mounted row and its open context menu.");
        firstRow.Focus();
        var focused = window.FocusManager?.GetFocusedElement();
        Require(ReferenceEquals(focused, firstRow), "The commit row owns focus before its refs change.");
        var refName = "graph-live-" + Guid.NewGuid().ToString("N");
        reads = panel.Reads;
        Git(repo, "branch", refName, "main");
        E2eWorkspace.Until(() => panel.Reads > reads && Avalonia.Automation.AutomationProperties.GetHelpText(firstRow)?.Contains(refName, StringComparison.Ordinal) == true);
        Require(firstRow.ContextMenu.IsOpen && ReferenceEquals(window.FocusManager?.GetFocusedElement(), focused) &&
            ReferenceEquals(firstRow, window.GetLogicalDescendants().OfType<Button>().First(button => button.Name == "GraphCommit")),
            "A Git-only ref update preserves the row, focus and open menu while replacing its labels.");
        firstRow.ContextMenu.Close();
        app.ContextAction(rows[0], "Copy commit hash");
        E2eWorkspace.Until(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == sha);
        rows = window.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "GraphCommit").ToArray();
        app.ContextAction(rows[0], "Copy patch to clipboard");
        E2eWorkspace.Until(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult()?.StartsWith("From " + sha, StringComparison.Ordinal) == true);
        SameProjectSwitch(app, panel, sha);
        rows = window.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "GraphCommit").ToArray();
        app.Click(rows[0]);
        window.RevealToolFor(window.WorkspaceRoot, "changes");
        E2eWorkspace.Until(() => window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ChangesScope" && button.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(sha[..7], StringComparison.Ordinal) == true)));
        window.RevealToolFor(window.WorkspaceRoot, Tool);
        var scroll = panel.GetLogicalDescendants().OfType<ScrollViewer>().Single();
        scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
        E2eWorkspace.Until(() => panel.Rows > 400);
        Require(panel.Built < 60, "Paging retains a bounded control window.");
        void SetEnabled(bool enabled)
        {
            window.ShowSettings("Plugins");
            E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
            var settings = window.OpenSettingsViews.Single();
            var row = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("branch-graph")!;
            row.GetLogicalDescendants().OfType<Switch>().Single(control => control.Name == "PluginToggle").Request(enabled);
            E2eWorkspace.Until(() => app.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id) == enabled);
            settings.Close();
        }
        SetEnabled(false);
        E2eWorkspace.Until(() => !panel.GetLogicalAncestors().Contains(window));
        SetEnabled(true);
        window.Layout.RestoreTool(Tool);
        E2eWorkspace.Until(() => window.GetLogicalDescendants().OfType<GraphPanel>().Any(next => !ReferenceEquals(next, panel) && next.Rows > 0));
        Console.WriteLine("PASS branch graph UI: windowing, shared gutter, copy hash and patch, Changes scope and paging");
    }

    private static void SameProjectSwitch(E2eWorkspace app, GraphPanel panel, string sha)
    {
        var first = app.Window.WorkspaceRoot;
        var second = Path.Combine(Path.GetDirectoryName(app.Root)!, "secondary");
        var scroll = panel.GetLogicalDescendants().OfType<ScrollViewer>().Single();
        scroll.Offset = new Vector(0, 200);
        var offset = scroll.Offset;
        var reads = panel.Reads;
        var detached = 0;
        panel.DetachedFromVisualTree += (_, _) => detached++;
        var routing = app.Host.HoldOpen();
        var git = app.Host.HoldGit();
        var switching = app.Window.OpenProjectAsync(second);
        E2eWorkspace.Settle(100);
        Require(!switching.IsCompleted && ReferenceEquals(panel, Panel(app)), "Held routing must retain the repository graph.");
        routing.SetResult();
        E2eWorkspace.Until(() => switching.IsCompleted);
        switching.GetAwaiter().GetResult();
        Require(ReferenceEquals(panel, Panel(app)) && detached == 0 && panel.Reads == reads && scroll.Offset == offset,
            "A same-repository switch must retain the graph, history, scroll and attachment while Git is held.");
        git.SetResult();
        scroll.Offset = default;
        var row = panel.GetLogicalDescendants().OfType<GraphCommitRow>().First();
        var workspace = app.Window.WorkspaceRoot;
        app.Click(row);
        app.Window.RevealToolFor(app.Window.WorkspaceRoot, "changes");
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ChangesScope" &&
            button.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(sha[..7], StringComparison.Ordinal) == true)));
        Require(app.Window.WorkspaceRoot == workspace, "The retained commit row must apply its scope to the newly selected worktree.");
        // Changes shares the graph's pane: RestoreTool only brings back a removed tool, it does not select a covered one.
        app.Window.RevealToolFor(app.Window.WorkspaceRoot, Tool);
        var returning = app.Window.OpenProjectAsync(first);
        E2eWorkspace.Until(() => returning.IsCompleted);
        returning.GetAwaiter().GetResult();
        Require(ReferenceEquals(panel, Panel(app)), "Switching back must use the same repository graph.");
        Console.WriteLine("PASS repository graph retention across held worktree switches, with commit actions routed to the active worktree");
    }

    private static GraphPanel Panel(E2eWorkspace app)
    {
        var panels = app.Window.GetLogicalDescendants().OfType<GraphPanel>().ToArray();
        return panels.SingleOrDefault(panel => panel.IsEffectivelyVisible)
            ?? throw new InvalidOperationException($"No visible graph panel: {panels.Length} in the window, visible {string.Join('/', panels.Select(panel => panel.IsVisible))}, attached {string.Join('/', panels.Select(panel => panel.GetLogicalAncestors().Contains(app.Window)))}.");
    }

    private static GraphCommitRow Row(GraphPanel panel, string subject) =>
        panel.GetLogicalDescendants().OfType<GraphCommitRow>().Single(row => row.Model.Commit.Subject == subject);

    private static void Open(E2eWorkspace app, string project)
    {
        var opening = app.Window.OpenProjectAsync(project);
        E2eWorkspace.Until(() => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        E2eWorkspace.Until(() => app.Window.Layout.Tools.Any(tool => tool.Id == Tool));
        app.Window.Layout.RestoreTool(Tool);
        app.ShowTool(Tool);
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.ProjectId == project));
    }

    // Detaching cancels the panel's reads and attaching reads again, as a tool hidden and shown does.
    private static void Remount(GraphPanel panel)
    {
        var parent = panel.Parent as ContentControl ?? throw new InvalidOperationException($"The graph panel sits in a {panel.Parent?.GetType().Name}.");
        parent.Content = null;
        E2eWorkspace.Until(() => panel.Parent is null);
        parent.Content = panel;
    }

    // Fresh repositories with commits of their own, translating the fork's merge/orphan, gutter and empty scenarios,
    // and two windows on different projects.
    private static void Fixtures(string root)
    {
        var directory = Path.Combine(root, "branch-graph", "fixtures");
        using var isolated = new IsolatedGit(Path.Combine(directory, "git"));
        var merges = IsolatedGit.Repository(Path.Combine(directory, "merges"));
        Git(merges, "checkout", "-q", "-b", "feature-one", "main");
        Git(merges, "commit", "--allow-empty", "-q", "-m", "work on feature-one");
        Git(merges, "checkout", "-q", "main");
        Git(merges, "merge", "-q", "--no-ff", "-m", "Merge feature-one", "feature-one");
        // An orphan branch shares no ancestry with anything: its own root, its own lane.
        Git(merges, "checkout", "-q", "--orphan", "docs-site");
        Git(merges, "commit", "--allow-empty", "-q", "-m", "orphan start");
        Git(merges, "checkout", "-q", "main");
        // A tag and a remote-tracking ref beside the local branch: only the branch label offers deletion.
        Git(merges, "tag", "tip-tag", "main");
        Git(merges, "update-ref", "refs/remotes/origin/main", "main");
        var orphanSha = Git(merges, "rev-parse", "docs-site");

        var gutter = IsolatedGit.Repository(Path.Combine(directory, "gutter"));
        // A burst of branching, dated into the past so it sorts below the tip rather than beside it.
        foreach (var name in new[] { "old-a", "old-b", "old-c" })
        {
            Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", "2001-01-01T00:00:00");
            Environment.SetEnvironmentVariable("GIT_AUTHOR_DATE", "2001-01-01T00:00:00");
            try { Git(gutter, "branch", name, Git(gutter, "commit-tree", Git(gutter, "rev-parse", "HEAD^{tree}"), "-p", Git(gutter, "rev-parse", "HEAD"), "-m", name)); }
            finally
            {
                Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", null);
                Environment.SetEnvironmentVariable("GIT_AUTHOR_DATE", null);
            }
        }
        for (var index = 0; index < 40; index++) Git(gutter, "commit", "--allow-empty", "-q", "-m", $"c{index}");

        var empty = Path.Combine(directory, "empty");
        Directory.CreateDirectory(empty);
        Git(empty, "init", "-q", "-b", "main");

        using var first = new E2eWorkspace(merges, profileRoot: Path.Combine(directory, "profile"));
        E2eWorkspace.Until(() => first.Window.WorkspaceMounted && first.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
        E2eWorkspace.Until(() => first.Window.Layout.Tool(Tool) is not null);
        first.Window.Layout.RestoreTool(Tool);
        E2eWorkspace.Until(() => first.Window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.Rows == 4));
        var graph = Panel(first);
        // The orphan is in the history like any other branch, under its own ref; a merge draws the lane it opens
        // leaving its own dot, and an ordinary commit opens nothing.
        var orphan = Row(graph, "orphan start");
        Require(Avalonia.Automation.AutomationProperties.GetHelpText(orphan)?.Contains("docs-site", StringComparison.Ordinal) == true, "The orphan row carries its docs-site ref.");
        Require(Row(graph, "Merge feature-one").Lanes.BranchCount == 1 && Row(graph, "work on feature-one").Lanes.BranchCount == 0 &&
            orphan.Lanes.BranchCount == 0, "Only the merge row draws the lane it opens.");
        Console.WriteLine("PASS branch graph UI: a merge branches out visibly, and an orphan draws as its own history");

        // Deleting a branch is offered on a local branch label only, never on a tag, a remote-tracking label or the rest of the row.
        var featureRow = Row(graph, "Merge feature-one");
        Require(featureRow.Model.Commit.Refs.Contains("origin/main") &&
            featureRow.Model.Commit.Refs.Contains("tag: tip-tag") && featureRow.Model.Commit.Branches!.SequenceEqual(["main"]),
            "The graph must tell the local branch from the tag and the remote-tracking ref at the same commit.");
        using (var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(Math.Max(1, (int)featureRow.Bounds.Width), Math.Max(1, (int)featureRow.Bounds.Height))))
            bitmap.Render(featureRow);
        var hits = new HashSet<string?>();
        var labelsBounds = featureRow.GetLogicalDescendants().OfType<ContentControl>().Single(host => host.Name == "GraphLabelsHost").Content as Control;
        for (var x = 0.0; x < labelsBounds!.Bounds.Width; x += 2)
            for (var y = 0.0; y < labelsBounds.Bounds.Height; y += 2)
                hits.Add(featureRow.LocalBranchAt(new Avalonia.Point(x, y)));
        Require(hits.Contains("main") && hits.All(hit => hit is null or "main"),
            $"Only the local branch label may offer deleting a branch, not the tag, the remote-tracking label or the rest of the row (hit {string.Join("|", hits)} in {labelsBounds.Bounds} of {featureRow.Bounds}).");
        Console.WriteLine("PASS branch graph UI: the label context menu offers Delete branch only on local branch labels");

        // A second window on another project leaves the first window's graph on its own project.
        using var second = first.NewWindow();
        Open(second, gutter);
        second.Window.Activate();
        E2eWorkspace.Until(() => ReferenceEquals(second.Workbench.ActiveWindow, second.Window) && Panel(second).Rows > 40);
        var reads = graph.Reads;
        Dispatcher.UIThread.RunJobs();
        Require(graph.ProjectId == merges && graph.Reads == reads && graph.Rows == 4 && Row(graph, "Merge feature-one").IsEffectivelyVisible,
            "The graph in a background window keeps its own project when another window takes focus.");
        first.ContextAction(Row(graph, "orphan start"), "Copy patch to clipboard");
        E2eWorkspace.Until(() => first.Window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult()?.StartsWith("From " + orphanSha, StringComparison.Ordinal) == true);
        Console.WriteLine("PASS branch graph UI: each window's graph follows its own project, Copy patch included");

        // The tip is one line of history, so the gutter is one lane wide however wide the graph gets below; scrolling
        // into the branching widens it, sliding rather than jumping.
        var lanes = Panel(second);
        Require(lanes.ShownLanes == 1, "The tip window needs one lane.");
        var narrow = lanes.GetLogicalDescendants().OfType<GraphCommitRow>().First().Lanes.Bounds.Width;
        var scroll = lanes.GetLogicalDescendants().OfType<ScrollViewer>().Single();
        for (var turn = 0; turn < 30 && lanes.ShownLanes == 1; turn++)
        {
            scroll.Offset = new Vector(0, Math.Min(scroll.Offset.Y + 200, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
            Dispatcher.UIThread.RunJobs();
        }
        Require(lanes.ShownLanes > 1, "Scrolling into the branching widens the gutter.");
        E2eWorkspace.Until(() => lanes.GetLogicalDescendants().OfType<GraphCommitRow>().Select(row => row.Lanes.Bounds.Width).Distinct().Count() == 1 &&
            lanes.GetLogicalDescendants().OfType<GraphCommitRow>().First().Lanes.Bounds.Width > narrow);
        Require(lanes.GetLogicalDescendants().OfType<GraphCommitRow>().First().Lanes.Bounds.Width == lanes.ShownLanes * LaneArt.LaneWidth,
            "Every row on screen widens together to the lanes they need.");
        Console.WriteLine("PASS branch graph UI: the lane gutter is only as wide as the rows on screen need");

        // Switching the window's project resets the graph to the new project's history, here none at all.
        Open(second, empty);
        E2eWorkspace.Until(() => Panel(second).MessageText == "No commits on any branch yet.");
        var blank = Panel(second);
        Require(blank.Rows == 0 && blank.ProjectId == empty, "A project switch drops the previous history.");
        // A read Git cannot even start reports a failure, and the next read recovers. Root enters a folder without
        // permissions, so there Git is taken off PATH instead.
        if (OperatingSystem.IsWindows()) return;
        var asRoot = Environment.UserName == "root";
        var path = Environment.GetEnvironmentVariable("PATH");
        var noGit = Path.Combine(Path.GetDirectoryName(empty)!, "no-git");
        Directory.CreateDirectory(noGit);
        if (asRoot) Environment.SetEnvironmentVariable("PATH", noGit);
        else File.SetUnixFileMode(empty, UnixFileMode.None);
        try
        {
            Remount(blank);
            E2eWorkspace.Until(() => blank.MessageText == "Could not read the history.");
        }
        finally
        {
            if (asRoot) Environment.SetEnvironmentVariable("PATH", path);
            else File.SetUnixFileMode(empty, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Require(blank.MessageText == "Could not read the history.", "A failed read says so.");
        Remount(blank);
        E2eWorkspace.Until(() => blank.MessageText == "No commits on any branch yet.");
        Require(blank.MessageText == "No commits on any branch yet.", "The next read after a failure recovers.");
        Console.WriteLine("PASS branch graph UI: project switch reset, empty history and failed read");
    }


    // A repository of this many empty commits, written in one fast-import so 5000 of them cost one process.
    private static string History(string directory, int count)
    {
        var repo = IsolatedGit.Repository(directory);
        if (count <= 1) return repo;
        var seed = Git(repo, "rev-parse", "HEAD");
        var stream = new System.Text.StringBuilder();
        for (var index = 1; index < count; index++)
        {
            var message = $"commit {index}";
            stream.Append("commit refs/heads/main\ncommitter c <c@x.invalid> ").Append(1_700_000_000 + index).Append(" +0000\ndata ").Append(message.Length).Append('\n').Append(message).Append('\n');
            if (index == 1) stream.Append("from ").Append(seed).Append('\n');
            stream.Append('\n');
        }
        var start = new System.Diagnostics.ProcessStartInfo("git", "fast-import --quiet") { WorkingDirectory = repo, RedirectStandardInput = true, RedirectStandardError = true };
        using (var process = System.Diagnostics.Process.Start(start)!)
        {
            var error = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(stream.ToString());
            process.StandardInput.Close();
            process.WaitForExit();
            Require(process.ExitCode == 0, error.GetAwaiter().GetResult());
        }
        Git(repo, "reset", "-q", "--hard", "main");
        return repo;
    }

    // The list starts at the top of the pane however few commits there are, and every dot and line is centered on its row.
    private static void LayoutChecks(string root)
    {
        var directory = Path.Combine(root, "branch-graph", "layout");
        using var isolated = new IsolatedGit(Path.Combine(directory, "git"));
        foreach (var count in new[] { 1, 5, 5000 })
        {
            var repo = History(Path.Combine(directory, "commits-" + count), count);
            using var app = new E2eWorkspace(repo, profileRoot: Path.Combine(directory, "profile-" + count));
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted && app.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
            E2eWorkspace.Until(() => app.Window.Layout.Tool(Tool) is not null);
            app.Window.Layout.RestoreTool(Tool);
            E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.Rows > 0));
            var panel = Panel(app);
            Dispatcher.UIThread.RunJobs();
            var scroll = panel.GetLogicalDescendants().OfType<ScrollViewer>().Single();
            var rows = panel.GetLogicalDescendants().OfType<GraphCommitRow>().OrderBy(row => row.TranslatePoint(default, scroll)!.Value.Y).ToArray();
            Require(rows.Length == Math.Min(count, rows.Length) && rows.Length > 0, $"{count} commits: rows are built.");
            var top = rows[0].TranslatePoint(default, scroll)!.Value.Y;
            Require(Math.Abs(top) < 0.5 && scroll.Offset.Y == 0, $"{count} commits: the list starts at the top of the pane (first row at {top}, viewport {scroll.Viewport.Height}).");
            foreach (var row in rows.Take(8))
            {
                var at = row.TranslatePoint(default, scroll)!.Value.Y;
                var dot = row.Lanes.TranslatePoint(new Point(0, row.Lanes.DotY), scroll)!.Value.Y;
                Require(Math.Abs(dot - (at + row.Bounds.Height / 2)) < 0.5, $"{count} commits: the dot is centered on its row ({dot} against {at + row.Bounds.Height / 2}).");
                Require(Math.Abs(row.Lanes.Bounds.Height - row.Bounds.Height) < 0.5, $"{count} commits: the lanes span the whole row.");
            }
            if (count == 5000)
            {
                Require(scroll.Extent.Height >= panel.Rows * LaneArt.RowHeight, "5000 commits: the scroller is as tall as the rows read.");
                scroll.Offset = new Vector(0, 1234.5);
                Dispatcher.UIThread.RunJobs();
                foreach (var row in panel.GetLogicalDescendants().OfType<GraphCommitRow>())
                {
                    var content = row.TranslatePoint(default, scroll)!.Value.Y + scroll.Offset.Y;
                    Require(Math.Abs(content / LaneArt.RowHeight - Math.Round(content / LaneArt.RowHeight)) < 0.01, $"5000 commits: a scrolled row sits on its slot ({content}).");
                }
            }
            Console.WriteLine($"PASS branch graph UI: {count} commit(s) start at the top with each dot centered on its row");
        }
        RowHeights();
    }


    // Hovering a commit for a moment, or asking from the keyboard, opens a card with what the row cannot hold; leaving or scrolling closes it.
    private static void HoverChecks(string root)
    {
        var directory = Path.Combine(root, "branch-graph", "hover");
        using var isolated = new IsolatedGit(Path.Combine(directory, "git"));
        var repo = History(Path.Combine(directory, "repo"), 60);
        var before = Git(repo, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\nthree\n");
        File.AppendAllText(Path.Combine(repo, "README.md"), "more\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "Add a.txt", "-m", "The body explains why.");
        var sha = Git(repo, "rev-parse", "HEAD");
        using var app = new E2eWorkspace(repo, profileRoot: Path.Combine(directory, "profile"));
        E2eWorkspace.Until(() => app.Window.WorkspaceMounted && app.Workbench.PluginLoader.Registry.Active.Contains(BranchGraphPlugin.Id));
        E2eWorkspace.Until(() => app.Window.Layout.Tool(Tool) is not null);
        app.Window.Layout.RestoreTool(Tool);
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<GraphPanel>().Any(panel => panel.IsEffectivelyVisible && panel.Rows == 61));
        var panel = Panel(app);
        var hover = panel.Hover;
        var window = app.Window;
        var scroll = panel.GetLogicalDescendants().OfType<ScrollViewer>().Single();
        Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        var top = Row(panel, "Add a.txt");

        hover.Delay = TimeSpan.FromMilliseconds(400);
        window.MouseMove(new Point(1, 1));
        window.MouseMove(Middle(top));
        Dispatcher.UIThread.RunJobs();
        Require(!hover.IsOpen && hover.Reads == 0, "The card waits for the pointer to rest before it opens or asks the host anything.");
        E2eWorkspace.Until(() => hover.IsOpen);
        var card = hover.Card;
        Require(card.Hash == sha && card.Parents.Contains(before, StringComparison.Ordinal), "The card names the full hash and each parent.");
        E2eWorkspace.Until(() => card.Body == "The body explains why." && card.Changes == "2 files changed, +4 −0");
        Require(card.Subject == "Add a.txt" && card.Author.Contains("tereditor Checks <checks@tereditor.invalid>", StringComparison.Ordinal) &&
            card.Author.Contains(DateTimeOffset.Now.Year.ToString(), StringComparison.Ordinal) && (card.Committer.Contains("ago", StringComparison.Ordinal) || card.Committer.Contains("just now", StringComparison.Ordinal)),
            $"The card shows the subject, body, author with email, both dates and the file summary ({card.Author} / {card.Committer}).");
        Require(hover.Reads == 1, "One open reads the commit once.");
        window.MouseMove(new Point(1, 1));
        E2eWorkspace.Until(() => !hover.IsOpen);
        Require(hover.Sha is null, "Leaving the row closes the card and drops what was loading for it.");
        Console.WriteLine("PASS branch graph UI: hovering a commit shows its full details, loaded in the background");

        // Scrolling closes it.
        window.MouseMove(Middle(top));
        E2eWorkspace.Until(() => hover.IsOpen);
        scroll.Offset = new Vector(0, 200);
        Dispatcher.UIThread.RunJobs();
        Require(!hover.IsOpen, "Scrolling the list closes the card.");
        scroll.Offset = default;
        Dispatcher.UIThread.RunJobs();
        window.MouseMove(new Point(1, 1));

        // The keyboard shows the same card at once, and the same key or Escape closes it.
        top = Row(panel, "Add a.txt");
        top.Focus();
        window.KeyPress(Avalonia.Input.Key.I, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.I, null);
        Require(hover.IsOpen && hover.Card.Hash == sha, "Ctrl+I on a focused commit opens the card at once.");
        E2eWorkspace.Until(() => hover.Card.Changes == "2 files changed, +4 −0");
        window.KeyPress(Avalonia.Input.Key.I, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.I, null);
        Require(!hover.IsOpen, "The shortcut again closes it.");
        window.KeyPress(Avalonia.Input.Key.I, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.I, null);
        window.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, null);
        Require(!hover.IsOpen, "Escape closes it.");
        Console.WriteLine("PASS branch graph UI: the keyboard opens and closes the same card");
    }

    // One row at several heights: the dot and the two lines of text stay centered on it.
    private static void RowHeights()
    {
        foreach (var height in new[] { 36d, 40d, 56d, 72d })
        {
            var row = new GraphCommitRow(null!, () => "w", GraphLanes.Layout([Commit("a")]).Rows[0], 1, 1, [], _ => { }, _ => { }, _ => { }) { Height = height, Width = 400 };
            var host = new Window { Width = 400, Height = 200, Content = row };
            host.Show();
            Dispatcher.UIThread.RunJobs();
            var lanes = row.Lanes;
            Require(Math.Abs(lanes.Bounds.Height - height) < 0.5 && Math.Abs(lanes.DotY - height / 2) < 0.5, $"Row height {height}: the lanes span the row and the dot sits at its middle.");
            var (textTop, textBottom) = row.TextSpan;
            Require(Math.Abs((textTop + textBottom) / 2 - height / 2) < 1, $"Row height {height}: the two lines of text are centered on the row ({textTop}..{textBottom}).");
            host.Close();
        }
        Console.WriteLine("PASS branch graph UI: dot and text stay centered at several row heights");
    }

    private static void Parsing()
    {
        static string Line(params string[] fields) => string.Join('\0', fields);
        var (commits, hasMore) = GraphBuild.ParseLog(Line("abc123", "abc1234", "parent1 parent2", "2024-01-01T00:00:00Z", "Ada", "HEAD -> refs/heads/main, refs/remotes/origin/main, tag: refs/tags/v1", "fix: ‮hidden‬ bug"));
        var commit = commits.Single();
        Require(commit is { Sha: "abc123", ShortSha: "abc1234", Subject: "fix: hidden bug", Author: "Ada", CommittedAt: "2024-01-01T00:00:00Z" } &&
            commit.Parents.SequenceEqual(["parent1", "parent2"]) && commit.Refs.SequenceEqual(["main", "origin/main", "tag: v1"]) && commit.Branches!.SequenceEqual(["main"]) && !hasMore,
            "The log reads sha, parents, refs and subject, and strips deceptive control text.");
        var page = GraphBuild.ParseLog(string.Join('\n', Enumerable.Range(0, GraphBuild.Page + 1).Select(i => Line($"sha{i}", $"s{i}", "", "2024-01-01T00:00:00Z", "Ada", "", $"c{i}"))));
        Require(page.Commits.Count == GraphBuild.Page && page.HasMore, "A page one past its size reports more and is cropped.");
        Require(GraphBuild.ParseLog(Line("a", "a1", "", "2024-01-01T00:00:00Z", "Ada", "", "c") + "\n\n").Commits.Count == 1, "Blank lines emit no commit.");
        var worktrees = GraphBuild.ParseWorktrees("worktree /repo/main\nHEAD deadbeef\n\nworktree /repo/scratch\nHEAD c0ffee",
            [new HostWorkspace("w1", "p1", "main", "main", "/repo/main", true)]);
        Require(worktrees.SequenceEqual([new GitGraphWorktree("deadbeef", "main", "w1"), new GitGraphWorktree("c0ffee", "scratch")]),
            "Each worktree pairs with the workspace at its path, and the rest stay anonymous.");
        var detail = GraphBuild.ParseDetails(string.Join('\0', "abc123", "p1 p2", "Ada", "ada@x.invalid", "2024-01-01T10:00:00+01:00", "Bob", "bob@x.invalid", "2024-01-02T10:00:00+01:00",
            "Fix ‮the‬ thing\n\nFirst line.\n\tIndented.\r\nLast.\n"));
        Require(detail is { Sha: "abc123", Subject: "Fix the thing", AuthorName: "Ada", AuthorEmail: "ada@x.invalid", CommitterName: "Bob", CommittedAt: "2024-01-02T10:00:00+01:00" } &&
            detail.Parents.SequenceEqual(["p1", "p2"]) && detail.Body == "First line.\n\tIndented.\nLast." && GraphBuild.ParseDetails("") is null,
            "The card's details read the whole message, both people and every parent, and strip deceptive text but keep line breaks.");
        Require(GraphBuild.ParseDetails(string.Join('\0', "a", "", "n", "e", "d", "n", "e", "d", "s\n\n" + new string('x', GraphBuild.MostBody + 50)))!.Body.Length == GraphBuild.MostBody + 1,
            "A very long message is cut with an ellipsis.");
        Require(GraphBuild.ParseStats("a", "3\t1\tsrc/a.cs\n-\t-\timg.png\n2\t0\tb.txt\n") is { Files: 3, Insertions: 5, Deletions: 1 } && GraphBuild.ParseStats("a", "") is { Files: 0 },
            "File counts add lines and count a binary file as a file only.");
        Require(GraphBuild.IsObjectName("deadbeef") && !GraphBuild.IsObjectName("--output=x") && !GraphBuild.IsObjectName("HEAD~1") && !GraphBuild.IsObjectName("ab"),
            "Only a hexadecimal commit name reaches Git from the card.");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        Require(GraphTime.Relative(now.AddSeconds(-5), now) == "just now" && GraphTime.Relative(now.AddMinutes(-1), now) == "1 minute ago" && GraphTime.Relative(now.AddHours(-5), now) == "5 hours ago" &&
            GraphTime.Relative(now.AddDays(-3), now) == "3 days ago" && GraphTime.Relative(now.AddDays(-65), now) == "2 months ago" && GraphTime.Relative(now.AddDays(-800), now) == "2 years ago" &&
            GraphTime.Both("2026-12-15T09:30:00+01:00", now) == "3 days ago, 2026-12-15 09:30 +01:00" && GraphTime.Both("nonsense", now) == "nonsense",
            "Dates read as how long ago, then the exact time.");
        Require(GraphHoverCard.Summary(new("a", 1, 2, 0)) == "1 file changed, +2 −0" && GraphHoverCard.Summary(new("a", 0, 0, 0)) == "No files changed", "The change summary names files, additions and removals.");
        Console.WriteLine("PASS branch graph log and worktree parsing");
    }

    private static GitGraphCommit Commit(string sha, params string[] parents) => new(sha, sha, parents, [], sha, "t", "2026-01-01T00:00:00Z");

    private static void Lanes()
    {
        var straight = GraphLanes.Layout([Commit("c", "b"), Commit("b", "a"), Commit("a")]).Rows;
        Require(straight.All(row => row is { Lane: 0, Width: 0 }), "A straight history stays in one lane.");
        var forked = GraphLanes.Layout([Commit("c", "a"), Commit("b", "a"), Commit("a")]).Rows;
        Require(forked.Select(row => row.Lane).SequenceEqual([0, 1, 0]) && forked[2].Edges.Any(edge => edge.Joins == 0),
            "A branch takes its own lane and gives it back where it forked.");
        var merged = GraphLanes.Layout([Commit("m", "a", "b"), Commit("b", "a"), Commit("a")]).Rows;
        Require(merged.Select(row => row.Lane).SequenceEqual([0, 1, 0]), "A merge opens a lane for its second parent.");
        var spanning = GraphLanes.Layout([Commit("d", "c"), Commit("c", "a"), Commit("b", "a"), Commit("a")]).Rows;
        Require(spanning[1].FromAbove && spanning[1].Edges.All(edge => edge.Lane != 0) && spanning[2].Lane == 1 && spanning[2].Edges.Any(edge => edge.Lane == 0),
            "A lane keeps drawing through the rows it spans.");
        var ends = GraphLanes.Layout([Commit("b", "a"), Commit("a")]).Rows;
        Require(ends[0] is { FromAbove: false, ToBelow: true } && ends[1] is { FromAbove: true, ToBelow: false }, "A tip has no line above it, and a root none below.");
        var wide = GraphLanes.Layout([.. Enumerable.Range(0, 12).Select(index => Commit($"t{index}", "root")), Commit("root")]).Rows;
        Require(wide.Max(row => row.Lane) <= GraphLanes.MaxLanes - 1, "History wider than the rail shares the last lane.");
        // Twelve two-commit branches off one root, every tip before any parent: more lines than the rail has lanes.
        var crowded = GraphLanes.Layout([.. Enumerable.Range(0, 12).Select(index => Commit($"t{index}", $"p{index}")),
            .. Enumerable.Range(0, 12).Select(index => Commit($"p{index}", "root")), Commit("root")]).Rows;
        static bool Enters(GraphRow row, int lane) => row.Lane == lane && row.FromAbove || row.Edges.Any(edge => edge.Lane == lane);
        static bool Leaves(GraphRow row, int lane) => row.Lane == lane && row.ToBelow || row.Branches.Contains(lane) || row.Edges.Any(edge => edge.Lane == lane && edge.Joins is null);
        Require(crowded.Max(row => Math.Max(row.Width, row.Edges.Select(edge => edge.Lane).DefaultIfEmpty().Max())) <= GraphLanes.MaxLanes - 1 &&
            Enumerable.Range(0, crowded.Count - 1).All(index => Enumerable.Range(0, GraphLanes.MaxLanes).All(lane => Leaves(crowded[index], lane) == Enters(crowded[index + 1], lane))),
            "Lines sharing the last lane stay unbroken: whatever leaves a row enters the next, and nothing enters from nowhere.");
        Require(crowded.Where(row => row.Commit.Sha.StartsWith('p')).All(row => row.FromAbove) && crowded[^1].Edges.Count(edge => edge.Joins == 0) == GraphLanes.MaxLanes - 1,
            "A commit in the shared lane still hangs from its child, and every lane comes home to the root.");
        GitGraphCommit[] all = [Commit("d", "c"), Commit("c", "a"), Commit("b", "a"), Commit("a")];
        var whole = GraphLanes.Layout(all).Rows;
        var first = GraphLanes.Layout(all[..2]);
        var second = GraphLanes.Layout(all[2..], first.Carry);
        Require(first.Rows.Concat(second.Rows).Select(row => row.Lane).SequenceEqual(whole.Select(row => row.Lane)) && !second.Rows[0].FromAbove,
            "A page picks up the lanes the page before it left open.");
        var merge = GraphLanes.Layout([Commit("m", "a", "b"), Commit("b", "base"), Commit("a", "base"), Commit("base")]).Rows;
        Require(merge[0].Branches.Count == 1 && merge[0].Branches[0] != merge[0].Lane && merge[1].Lane == merge[0].Branches[0] && merge[2].Branches.Count == 0,
            "A merge says where the lane it opens came from; an ordinary commit opens nothing.");
        var orphan = GraphLanes.Layout([Commit("x2", "x1"), Commit("o2", "o1"), Commit("x1"), Commit("o1")]).Rows;
        int Lane(string sha) => orphan.Single(row => row.Commit.Sha == sha).Lane;
        Require(Lane("x2") != Lane("o2") && Lane("x1") == Lane("x2") && Lane("o1") == Lane("o2") &&
            orphan.Where(row => row.Commit.Sha is "x2" or "o2").All(row => !row.FromAbove) &&
            orphan.Where(row => row.Commit.Sha is "x1" or "o1").All(row => !row.ToBelow && row.Branches.Count == 0) &&
            !orphan[^1].Edges.Any(edge => edge.Joins is null), "An orphan branch keeps a lane of its own, ending where its root does.");
        Console.WriteLine("PASS branch graph lane layout");
    }
}