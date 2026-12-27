using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.LogicalTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

internal static class WorkspaceToolChecks
{
    internal static async Task Run(string root)
    {
        await Scenario(Path.Combine(root, "workspace-tool-local"), false);
        await Scenario(Path.Combine(root, "workspace-tool-remote"), true);
        if (!OperatingSystem.IsWindows()) await Bounded(Path.Combine(root, "workspace-tool-bounded"));
    }

    // An agent's workspace_create must answer within its deadline whatever it waits on: a held registry gate, or a remote
    // that never answers. The deadlines are shortened through their variables; the assertions on time are loose margins.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Bounded(string root)
    {
        Directory.CreateDirectory(root);
        await GitRepository.RunAsync(root, default, "init", "-b", "main");
        File.WriteAllText(Path.Combine(root, "task.txt"), "initial\n");
        await GitRepository.RunAsync(root, default, "add", ".");
        await GitRepository.RunAsync(root, default, "commit", "-m", "Initial");
        var initial = (await GitRepository.RunAsync(root, default, "rev-parse", "HEAD")).Trim();
        var stateDirectory = root + "-state";
        await using var pty = new PtyTerminalService();
        var state = new HostStateStore(stateDirectory);
        await using var loopback = new LoopbackServer(pty, state);
        using var http = new HttpClient();
        var url = loopback.BaseUrl + "/mcp/" + pty.Token(new TerminalRef(root, "codex"));
        async Task<(string Text, bool Error)> Create(object arguments)
        {
            using var reply = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "workspace_create", arguments } }), Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            var result = JsonNode.Parse(await reply.Content.ReadAsStringAsync())!["result"]!;
            return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]?.GetValue<bool>() == true);
        }
        var budget = Environment.GetEnvironmentVariable("TEREDITOR_WORKSPACE_CREATE_BUDGET_MS");
        var fetch = Environment.GetEnvironmentVariable("TEREDITOR_WORKSPACE_FETCH_BUDGET_MS");
        try
        {
            Environment.SetEnvironmentVariable("TEREDITOR_WORKSPACE_CREATE_BUDGET_MS", "2000");
            var before = (await GitRepository.ListWorktreesAsync(root, default)).Count;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            (string Text, bool Error) stalled;
            using (await state.LockWorkspacesAsync(default))
                stalled = await Create(new { description = "Blocked by the registry", branch = "blocked-by-registry" });
            Require(stalled.Error && stalled.Text.Contains("registry-gate", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(30),
                "A creation behind a held registry gate must fail within its deadline and name the step: " + stalled.Text);
            Require((await GitRepository.ListWorktreesAsync(root, default)).Count == before
                && (await GitRepository.RunAsync(root, default, "branch", "--list", "blocked-by-registry")).Trim().Length == 0,
                "A creation that hit its deadline must leave no worktree and no branch.");
            Require(!(await Create(new { description = "After the gate", branch = "after-the-gate" })).Error, "A creation after the gate is released must succeed.");

            // A remote that never answers: the fetch gives up at its own short budget and the tracking ref that exists is used.
            Environment.SetEnvironmentVariable("TEREDITOR_WORKSPACE_CREATE_BUDGET_MS", "60000");
            Environment.SetEnvironmentVariable("TEREDITOR_WORKSPACE_FETCH_BUDGET_MS", "1500");
            var silent = Path.Combine(root + "-bin", "silent-ssh");
            Directory.CreateDirectory(Path.GetDirectoryName(silent)!);
            File.WriteAllText(silent, "#!/bin/sh\nexec sleep 300\n");
            File.SetUnixFileMode(silent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await GitRepository.RunAsync(root, default, "remote", "add", "origin", "ssh://silent.invalid/project.git");
            await GitRepository.RunAsync(root, default, "config", "core.sshCommand", silent);
            await GitRepository.RunAsync(root, default, "update-ref", "refs/remotes/origin/main", initial);
            clock.Restart();
            var fetched = await Create(new { description = "Remote never answers", branch = "remote-never-answers", baseBranch = "origin/main" });
            Require(!fetched.Error && clock.Elapsed < TimeSpan.FromSeconds(50)
                && (await GitRepository.RunAsync(JsonNode.Parse(fetched.Text)!["path"]!.GetValue<string>(), default, "rev-parse", "HEAD")).Trim() == initial,
                "A fetch that never answers must give up at its budget and use the tracking ref that exists: " + fetched.Text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEREDITOR_WORKSPACE_CREATE_BUDGET_MS", budget);
            Environment.SetEnvironmentVariable("TEREDITOR_WORKSPACE_FETCH_BUDGET_MS", fetch);
        }
        Console.WriteLine("PASS workspace MCP tool (bounded): a held registry gate and a silent remote end in an error or the existing base within the deadlines, leaving nothing behind");
    }

    private static async Task Scenario(string root, bool remote)
    {
        Directory.CreateDirectory(root);
        await GitRepository.RunAsync(root, default, "init", "-b", "main");
        File.WriteAllText(Path.Combine(root, "task.txt"), "initial\n");
        await GitRepository.RunAsync(root, default, "add", ".");
        await GitRepository.RunAsync(root, default, "commit", "-m", "Initial");
        var initial = (await GitRepository.RunAsync(root, default, "rev-parse", "HEAD")).Trim();
        var stateDirectory = root + "-state";
        await using var pty = new PtyTerminalService();
        await using var server = remote ? RemoteServer.Create(root, IPAddress.Loopback, 0, "workspace-tools", stateDirectory,
            terminals: pty, plugins: seams => seams with { Builtins = Tereditor.Host.Core.Plugins.BuiltinPlugins.LanguageServerEntries }) : null;
        if (server is not null) await server.StartAsync();
        var state = server is null ? new HostStateStore(stateDirectory) : (HostStateStore)server.Services.GetRequiredService<IHostStateService>();
        await using var loopback = server is null ? new LoopbackServer(pty, state) : null;
        var endpoint = loopback?.BaseUrl ?? pty.McpEndpoint!;
        using var http = new HttpClient();
        var url = endpoint + "/mcp/" + pty.Token(new TerminalRef(root, "codex"));
        async Task<JsonNode> Request(string method, object? parameters = null)
        {
            using var reply = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            return JsonNode.Parse(await reply.Content.ReadAsStringAsync())!;
        }
        var listed = (await Request("tools/list"))["result"]!["tools"]!.AsArray();
        Require(listed.Any(tool => tool!["name"]!.GetValue<string>() == "workspace_create"), "Workspace creation must be available without enabled plugins.");
        // Every listed tool names its source, which the ACP Capabilities tab groups by; the tab reads the list through the same POST.
        string Source(JsonNode? tool) => tool!["_meta"]?["tereditor/source"]?.GetValue<string>() ?? "";
        Require(listed.All(tool => Source(tool).Length > 0), "Every listed tool names its source: " + string.Join(",", listed.Where(tool => Source(tool).Length == 0).Select(tool => tool!["name"]!.GetValue<string>())));
        Require(listed.Where(tool => tool!["name"]!.GetValue<string>() is "workspace_create" or "set_title" or "workspace_delete").All(tool => Source(tool) == "Workspaces")
            && listed.Where(tool => tool!["name"]!.GetValue<string>().StartsWith("lsp_", StringComparison.Ordinal)).Any(), "The workspace tools say Workspaces and the language tools are listed.");
        Require(listed.Where(tool => tool!["name"]!.GetValue<string>().StartsWith("lsp_", StringComparison.Ordinal)).All(tool => Source(tool) == "Code intelligence"), "The lsp_* tools say Code intelligence.");
        var tab = Tereditor.Plugins.Agent.Host.AgentToolsReader.Parse(await Tereditor.Plugins.Agent.Host.AgentToolsReader.HttpPost(url, Tereditor.Plugins.Agent.Host.AgentToolsReader.Request, default));
        Require(tab.Groups.SelectMany(group => group.Tools.Select(tool => tool.Name)).Order().SequenceEqual(listed.Select(tool => tool!["name"]!.GetValue<string>()).Order())
            && tab.Groups.All(group => group.Source != Tereditor.Plugins.Agent.Host.AgentToolsReader.OtherSource), "The tab's list over the real route has every tool and none under Other: " + string.Join(",", tab.Groups.Select(group => group.Source)));
        Console.WriteLine("INFO ACP tab groups over the real route: " + string.Join("; ", tab.Groups.Select(group => group.Source + "=" + group.Tools.Count)));
        foreach (var arguments in new object[] { new { description = "  " }, new { description = "Invalid branch", branch = "../bad" }, new { description = "Invalid base", baseBranch = "missing-base" } })
        {
            var rejected = await Request("tools/call", new { name = "workspace_create", arguments });
            Require(rejected["result"]!["isError"]?.GetValue<bool>() == true, "Invalid workspace arguments must be tool errors.");
            Require((await GitRepository.ListWorktreesAsync(root, default)).Count == 1, "Rejected calls must not create a worktree.");
        }
        var created = await Request("tools/call", new { name = "workspace_create", arguments = new { description = "Fix live diffs", branch = "fix-live-diffs", baseBranch = initial } });
        var result = JsonNode.Parse(created["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        var path = result["path"]!.GetValue<string>();
        Require(Path.GetDirectoryName(path) == Tereditor.Host.Core.WorktreePaths.ProjectDirectory(root, stateDirectory), "The tool must use this host's managed directory.");
        Require((await GitRepository.RunAsync(path, default, "rev-parse", "HEAD")).Trim() == initial, "The requested base must determine the new HEAD.");
        // The agent edit hook's route: the terminal's token only and silence outside the project (language services are off
        // here, so it is silent inside too); a file in another checkout of the project resolves to that checkout.
        async Task<HttpResponseMessage> Edited(string hookUrl, string file)
            => await http.PostAsync(hookUrl, new StringContent(JsonSerializer.Serialize(new { tool_name = "Edit", tool_input = new { file_path = file } }), Encoding.UTF8, "application/json"));
        using (var stranger = await Edited(endpoint + "/mcp/0000/edit-diagnostics", Path.Combine(path, "edited.ts")))
            Require(stranger.StatusCode == HttpStatusCode.NotFound, "The edit hook route must refuse an unminted token.");
        using (var outside = await Edited(url + "/edit-diagnostics", Path.Combine(root + "-elsewhere", "edited.ts")))
            Require(outside.StatusCode == HttpStatusCode.NoContent, "An edit outside the project must be silent.");
        Require(Tereditor.Host.Core.Language.EditDiagnostics.CheckoutOf(Path.Combine(path, "src", "edited.ts"), root) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            && Tereditor.Host.Core.Language.EditDiagnostics.CheckoutOf(Path.Combine(root, "edited.ts"), path) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            && Tereditor.Host.Core.Language.EditDiagnostics.CheckoutOf(Path.Combine(root + "-elsewhere", "edited.ts"), root) is null,
            "An edit in another checkout of the project must resolve to that checkout, and one outside it to none.");
        IHostStateService client = server is null ? new LocalStateAdapter(state) : new RemoteStateAdapter(
            new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "workspace-tools");
        var snapshot = await client.GetStateAsync();
        Require(snapshot.WorkspaceLabels.GetValueOrDefault(path) == "Fix live diffs" && snapshot.WorkspacesOf(root).Any(workspace => workspace.Path == path), "Every client must receive the workspace and its task description.");
        Require(new HostStateStore(stateDirectory).Current.WorkspaceLabels.GetValueOrDefault(path) == "Fix live diffs", "The task description must survive a host restart.");
        File.WriteAllText(Path.Combine(path, "task.txt"), "workspace-only commit\n");
        await GitRepository.RunAsync(path, default, "add", ".");
        await GitRepository.RunAsync(path, default, "commit", "-m", "Advance calling workspace");
        var workspaceHead = (await GitRepository.RunAsync(path, default, "rev-parse", "HEAD")).Trim();
        Require(workspaceHead != initial, "The calling workspace must differ from Default for this regression.");
        url = endpoint + "/mcp/" + pty.Token(new TerminalRef(path, "claude"));
        var second = await Request("tools/call", new { name = "workspace_create", arguments = new { description = "Check the fix" } });
        Require(second["result"]!["isError"] is null, "A linked-worktree terminal must create another workspace with default branch and base.");
        var secondPath = JsonNode.Parse(second["result"]!["content"]![0]!["text"]!.GetValue<string>())!["path"]!.GetValue<string>();
        Require((await GitRepository.RunAsync(secondPath, default, "rev-parse", "HEAD")).Trim() == workspaceHead,
            "An omitted base must use the calling workspace's HEAD, rather than Default's HEAD.");
        var explicitHead = await Request("tools/call", new { name = "workspace_create", arguments = new { description = "Explicit workspace HEAD", baseBranch = "HEAD" } });
        var explicitPath = JsonNode.Parse(explicitHead["result"]!["content"]![0]!["text"]!.GetValue<string>())!["path"]!.GetValue<string>();
        Require((await GitRepository.RunAsync(explicitPath, default, "rev-parse", "HEAD")).Trim() == workspaceHead,
            "An explicit HEAD must also resolve in the calling workspace.");
        // The base is the branch the caller stands on, from the tool and from the dialog's action alike, so Changes shows what the workspace commits.
        var dialog = new ProjectServices(path, state);
        var dialogCatalog = await dialog.ListBranchesAsync(false);
        await dialog.ApplyGitActionAsync(new("create-worktree", dialogCatalog.SuggestedPath, dialogCatalog.SuggestedBranch, "HEAD"));
        snapshot = await client.GetStateAsync();
        foreach (var cut in new[] { secondPath, explicitPath, dialogCatalog.SuggestedPath })
            Require(snapshot.Workspaces.Single(workspace => workspace.Path == cut).BaseBranch == "fix-live-diffs" && snapshot.DiffBase(cut) == "fix-live-diffs" &&
                (await GitRepository.RunAsync(cut, default, "rev-parse", "HEAD")).Trim() == workspaceHead,
                $"A workspace cut from HEAD must have the caller's branch as its base and review target: {snapshot.Workspaces.Single(workspace => workspace.Path == cut).BaseBranch} / {snapshot.DiffBase(cut)}");
        await dialog.ApplyGitActionAsync(new("force-remove-worktree", dialogCatalog.SuggestedPath));
        // A detached checkout has no branch: nothing is pinned.
        await GitRepository.RunAsync(explicitPath, default, "checkout", "--detach");
        var callerUrl = url;
        url = endpoint + "/mcp/" + pty.Token(new TerminalRef(explicitPath, "claude"));
        var loose = await Request("tools/call", new { name = "workspace_create", arguments = new { description = "From a detached checkout" } });
        url = callerUrl;
        var loosePath = JsonNode.Parse(loose["result"]!["content"]![0]!["text"]!.GetValue<string>())!["path"]!.GetValue<string>();
        Require((await client.GetStateAsync()).DiffBase(loosePath) == "" && (await GitRepository.RunAsync(loosePath, default, "rev-parse", "HEAD")).Trim() == workspaceHead,
            "A workspace cut from a detached HEAD starts at its commit and pins no review target.");
        await dialog.ApplyGitActionAsync(new("force-remove-worktree", loosePath));
        await GitRepository.RunAsync(explicitPath, default, "checkout", "-");
        Require((await GitRepository.ListWorktreesAsync(root, default)).Count == 4, "Both terminal owners must create workspaces in the same project.");
        var parallel = await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Request("tools/call",
            new { name = "workspace_create", arguments = new { description = "Parallel task " + index } })));
        Require(parallel.All(reply => reply["result"]!["isError"] is null) && (await GitRepository.ListWorktreesAsync(root, default)).Count == 6,
            "Concurrent agent calls must allocate distinct workspaces.");
        var namingProject = new ProjectServices(root, state);
        var namingCatalog = await namingProject.ListBranchesAsync(false);
        await namingProject.ApplyGitActionAsync(new("create-worktree", namingCatalog.SuggestedPath, namingCatalog.SuggestedBranch, "main"));
        url = endpoint + "/mcp/" + pty.Token(new TerminalRef(namingCatalog.SuggestedPath, "name-check"));
        var named = await Request("tools/call", new { name = "set_title", arguments = new { title = "Fix screenshot paste" } });
        Require(named["result"]!["isError"] is null && (await client.GetStateAsync()).WorkspaceLabels.GetValueOrDefault(namingCatalog.SuggestedPath) == "Fix screenshot paste" &&
            (await GitRepository.RunAsync(namingCatalog.SuggestedPath, default, "branch", "--show-current")).Trim() == "fix-screenshot-paste",
            "An agent's inferred terminal title names an untouched generated workspace and branch.");
        await Request("tools/call", new { name = "set_title", arguments = new { title = "Another task later" } });
        Require((await client.GetStateAsync()).WorkspaceLabels.GetValueOrDefault(namingCatalog.SuggestedPath) == "Fix screenshot paste",
            "Subsequent titles preserve the workspace name.");
        using (var imageClient = remote ? new RemoteProjectAdapter(new Uri(server!.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "workspace-tools") : null)
        {
            IProjectServices imageHost = imageClient is null ? new LocalProjectAdapter(namingProject) : imageClient;
            await imageHost.OpenProjectAsync(root);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
            var imagePath = await imageHost.SavePromptImageAsync(png);
            Require(Path.GetDirectoryName(imagePath) == Path.Combine(stateDirectory, "clipboard") && File.ReadAllBytes(imagePath).SequenceEqual(png),
                "Prompt images must be stored on the host and survive local and remote transport unchanged.");
            try { await imageHost.SavePromptImageAsync([1, 2, 3]); throw new InvalidOperationException("Invalid images were accepted."); }
            catch (Exception error) when (error is ArgumentException or Tereditor.Host.Protocol.RpcException) { }
        }
        await Titling(root, stateDirectory, state, client, server is null ? new LocalStateAdapter(state) : new RemoteStateAdapter(
            new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "workspace-tools"),
            async (workspace, arguments) =>
            {
                url = endpoint + "/mcp/" + pty.Token(new TerminalRef(workspace, "claude"));
                var reply = (await Request("tools/call", new { name = "set_title", arguments }))["result"]!;
                return (reply["content"]![0]!["text"]!.GetValue<string>(), reply["isError"]?.GetValue<bool>() == true);
            });
        Require((await Request("tools/list"))["result"]!["tools"]!.AsArray().Any(tool => tool!["name"]!.GetValue<string>() == "set_title"),
            "Terminal titling must be available without enabled plugins.");
        await Deleting(root, client, async (workspace, tab, arguments) =>
        {
            url = endpoint + "/mcp/" + pty.Token(new TerminalRef(workspace, tab));
            var reply = (await Request("tools/call", new { name = "workspace_delete", arguments }))["result"]!;
            return (reply["content"]![0]!["text"]!.GetValue<string>(), reply["isError"]?.GetValue<bool>() == true);
        }, async (workspace, description) =>
        {
            if (workspace is null)
            {
                var manual = await dialog.ListBranchesAsync(false);
                await dialog.ApplyGitActionAsync(new("create-worktree", manual.SuggestedPath, manual.SuggestedBranch, "main"));
                return manual.SuggestedPath;
            }
            url = endpoint + "/mcp/" + pty.Token(new TerminalRef(workspace, "claude"));
            var reply = await Request("tools/call", new { name = "workspace_create", arguments = new { description } });
            return JsonNode.Parse(reply["result"]!["content"]![0]!["text"]!.GetValue<string>())!["path"]!.GetValue<string>();
        });
        Require((await Request("tools/list"))["result"]!["tools"]!.AsArray().Any(tool => tool!["name"]!.GetValue<string>() == "workspace_delete"),
            "Workspace deletion must be available without enabled plugins.");
        using var unknown = await http.PostAsync(endpoint + "/mcp/unknown", new StringContent("{}", Encoding.UTF8, "application/json"));
        Require(unknown.StatusCode == HttpStatusCode.NotFound, "Workspace tools must require a terminal token.");
        Console.WriteLine($"PASS workspace MCP tool ({(remote ? "remote" : "local")}): validation, managed paths, base, descriptions, linked terminals, terminal titles, deletion and authentication");
    }

    private static async Task Deleting(string root, IHostStateService client, Func<string, string, object, Task<(string Text, bool Error)>> delete,
        Func<string?, string, Task<string>> create)
    {
        var finished = await create(root, "Finished task");
        var dirty = await create(root, "Unfinished task");
        var branch = (await GitRepository.RunAsync(finished, default, "branch", "--show-current")).Trim();
        File.WriteAllText(Path.Combine(dirty, "unsaved.txt"), "work in progress\n");
        async Task<bool> Listed(string path) => (await client.GetStateAsync()).WorkspacesOf(root).Any(workspace => workspace.Path == path);
        var manual = await create(null, "");
        foreach (var (caller, tab, arguments, why) in new (string, string, object, string)[]
        {
            (root, "claude", new { }, "a missing path"),
            (root, "claude", new { path = finished, force = true }, "an unknown argument"),
            (root, "claude", new { path = Path.Combine(root, "not-a-workspace") }, "a path that is no workspace"),
            (root, "claude", new { path = root }, "the Default workspace"),
            (finished, "claude", new { path = finished }, "the calling terminal's own workspace"),
            (root, "claude", new { path = dirty }, "a checkout with uncommitted work"),
            (root, "other", new { path = finished }, "a workspace another terminal created"),
            (root, "claude", new { path = manual }, "a workspace the user created")
        })
        {
            var refused = await delete(caller, tab, arguments);
            Require(refused.Error && Directory.Exists(finished) && Directory.Exists(dirty) && Directory.Exists(manual) && await Listed(finished) && await Listed(dirty),
                $"Deleting must refuse {why} and change nothing: {refused.Text}");
        }
        Require(File.Exists(Path.Combine(dirty, "unsaved.txt")), "A refused deletion must leave uncommitted work in place.");
        var deleted = await delete(dirty, "claude", new { path = finished });
        Require(!deleted.Error && deleted.Text.Contains(finished, StringComparison.Ordinal) && deleted.Text.Contains(branch, StringComparison.Ordinal),
            "The creating tab, moved to another workspace, must delete a clean workspace and be told what was kept: " + deleted.Text);
        // The record is gone when the call returns: no filesystem watcher or later refresh is involved.
        Require(!Directory.Exists(finished) && !await Listed(finished) && await Listed(dirty), "The checkout and its record must be gone as soon as the tool answers.");
        Require((await GitRepository.ListWorktreesAsync(root, default)).All(tree => tree.Path != finished)
            && (await GitRepository.RunAsync(root, default, "branch", "--list", branch)).Contains(branch, StringComparison.Ordinal),
            "Git must no longer list the worktree, and its branch must be kept.");
        Require((await delete(root, "claude", new { path = finished })).Error, "Deleting a workspace twice must be a tool error.");
    }

    private static async Task Titling(string root, string stateDirectory, HostStateStore state, IHostStateService client, IHostStateService second,
        Func<string, object, Task<(string Text, bool Error)>> title)
    {
        var workspace = (await client.GetStateAsync()).WorkspacesOf(root).First(known => known.Path != root);
        async Task<string?> Tab(string path, IHostStateService? from = null) =>
            (await (from ?? client).GetStateAsync()).TerminalTitles.FirstOrDefault(known => known.Terminal == new TerminalRef(path, "claude"))?.Title;
        foreach (var arguments in new object[] { new { }, new { title = " - " }, new { title = "Fix auth", workspace_name = "Fix auth" }, new { title = "Fix auth", branch = "fix-auth" } })
            Require((await title(root, arguments)).Error && await Tab(root) is null,
                "A missing title, a title without letters and the arguments that once named a workspace must be rejected before any write.");

        var titled = await title(root, new { title = "  Fix   auth redirect " });
        Require(!titled.Error && titled.Text == "Terminal titled \"Fix auth redirect\"." && await Tab(root) == "Fix auth redirect" && await Tab(root, second) == "Fix auth redirect",
            "A terminal in the Default workspace takes a title, for every client: " + titled.Text);
        Require(new HostStateStore(stateDirectory).Current.TerminalTitles.Any(known => known.Terminal == new TerminalRef(root, "claude") && known.Title == "Fix auth redirect"),
            "A terminal's title must survive a host restart.");
        var again = await title(root, new { title = "Review #12 Zoom" });
        Require(!again.Error && await Tab(root) == "Review #12 Zoom", "A later call retitles the terminal for its next task.");

        var renameBefore = await client.GetStateAsync();
        await client.ChangeAsync([HostStateChange.TitleTerminal(new(root, "claude"), "  User name  ")]);
        Require(await Tab(root) == "User name" && await Tab(root, second) == "User name" &&
            new HostStateStore(stateDirectory).Current.TerminalTitles.Any(known => known.Terminal == new TerminalRef(root, "claude") && known.Title == "User name"),
            "Client renaming shares and persists the trimmed title through local and remote state adapters.");
        Require((await client.GetStateAsync()).TerminalAgents.SequenceEqual(renameBefore.TerminalAgents), "Renaming leaves terminal agent metadata alone.");
        var kept = await title(root, new { title = "Agent retitle" });
        Require(!kept.Error && await Tab(root) == "User name" && await Tab(root, second) == "User name", "set_title must not replace the user's rename: " + kept.Text);
        var before = await client.GetStateAsync();
        var branch = (await GitRepository.RunAsync(workspace.Path, default, "symbolic-ref", "--short", "HEAD")).Trim();
        var other = await title(workspace.Path, new { title = "Виправити вхід" });
        var after = await client.GetStateAsync();
        Require(!other.Error && await Tab(workspace.Path) == "Виправити вхід" && await Tab(root) == "User name", "Each terminal keeps its own title, in any script.");
        Require(after.WorkspaceLabels.GetValueOrDefault(workspace.Path) == before.WorkspaceLabels.GetValueOrDefault(workspace.Path) &&
            after.Workspaces.SequenceEqual(before.Workspaces) && (await GitRepository.RunAsync(workspace.Path, default, "symbolic-ref", "--short", "HEAD")).Trim() == branch,
            "Titling a terminal never renames the workspace it runs in or moves its branch.");
        state.RemoveTerminalTitles(known => known.WorkspaceId == root);
        Require(await Tab(root) is null && await Tab(workspace.Path) == "Виправити вхід", "A closed terminal's title is dropped, and only its own.");
    }

    internal static void RunUi(string root)
    {
        using var app = new Tereditor.Checks.E2E.E2eWorkspace(Path.Combine(root, "workspace-tool-ui"));
        Git(app.Root, "init", "-b", "main");
        Git(app.Root, "add", ".");
        Git(app.Root, "commit", "-m", "Initial");
        Until(() => app.Window.WorkspaceMounted);
        var created = Task.Run(async () => await new WorkspaceMcpTools(app.State!).Create(app.Root, new TerminalRef(app.Root, "creator")).Call(
            new JsonObject { ["description"] = "Investigate terminal marks" }, default));
        Until(() => created.IsCompleted);
        Require(!created.GetAwaiter().GetResult().Error, "The workspace tool must create the UI fixture.");
        Until(() => app.Window.GetLogicalDescendants().OfType<TextBlock>().Any(label => label.Name == "WorkspaceName" && label.Text == "Investigate terminal marks"));
        Require(app.Window.WorkspaceRoot == app.Root, "Creating an agent workspace must not switch the user's workspace.");
        app.Window.Layout.NewTerminal(app.Center);
        var terminalTab = app.Window.Layout.Tabs(app.Center).Last(tab => tab.Kind == "terminal");
        var defaultTitle = terminalTab.Title;
        var titled = Task.Run(async () => await new WorkspaceMcpTools(app.State!).Title(new TerminalRef(app.Root, terminalTab.Id)).Call(
            new JsonObject { ["title"] = "Watch the build" }, default));
        Until(() => titled.IsCompleted);
        Require(!titled.GetAwaiter().GetResult().Error && defaultTitle.StartsWith("Terminal ", StringComparison.Ordinal), "The tool must title a terminal in the Default workspace: " + titled.GetAwaiter().GetResult().Text);
        Until(() => app.Window.Layout.Tabs(app.Center).Single(tab => tab.Id == terminalTab.Id).Title == "Watch the build");
        Until(() => app.Find<Button>("Tab_" + terminalTab.Id.Replace(':', '_')).GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Watch the build"));
        Require(app.Window.Layout.Selected(app.Center)?.Id == terminalTab.Id && app.Window.WorkspaceRoot == app.Root, "Titling a terminal keeps the selection and the workspace.");
        app.Window.Layout.NewTerminal(app.Center);
        var added = app.Window.Layout.Tabs(app.Center).Last(tab => tab.Kind == "terminal");
        Until(() => app.Workbench.TerminalCatalog?.Workspaces.GetValueOrDefault(app.Root)?.Any(tab => tab.Key == added.Id) == true);
        Settle(300);
        Require(app.Window.Layout.Tabs(app.Center).Single(tab => tab.Id == terminalTab.Id).Title == "Watch the build",
            "Opening another terminal must not replace the saved agent title with the catalog's numbered title.");
        var createdPath = app.State!.Current.WorkspaceLabels.Single(label => label.Value == "Investigate terminal marks").Key;
        var reserved = Task.Run(async () => await app.Workbench.TerminalTabs.ReserveAsync(createdPath, new("unopened", "Terminal 42"), default));
        Until(() => reserved.IsCompleted);
        reserved.GetAwaiter().GetResult();
        Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(button => (string?)Avalonia.Automation.AutomationProperties.GetName(button) == "Terminal 42"));
        var unopenedTitle = Task.Run(async () => await new WorkspaceMcpTools(app.State!).Title(new TerminalRef(createdPath, "unopened")).Call(
            new JsonObject { ["title"] = "Review unopened workspace" }, default));
        Until(() => unopenedTitle.IsCompleted);
        Require(!unopenedTitle.GetAwaiter().GetResult().Error, "An unopened workspace terminal must accept an agent title.");
        Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(button => (string?)Avalonia.Automation.AutomationProperties.GetName(button) == "Review unopened workspace"));
        var deleted = Task.Run(async () => await new WorkspaceMcpTools(app.State!).Delete(app.Root, new TerminalRef(app.Root, "creator")).Call(new JsonObject { ["path"] = createdPath }, default));
        Until(() => deleted.IsCompleted);
        Require(!deleted.GetAwaiter().GetResult().Error, "The deletion tool must remove the UI fixture: " + deleted.GetAwaiter().GetResult().Text);
        Until(() => !app.Window.GetLogicalDescendants().OfType<TextBlock>().Any(label => label.Name == "WorkspaceName" && label.Text == "Investigate terminal marks"));
        Require(app.Window.WorkspaceRoot == app.Root, "Deleting an agent's workspace must not switch the user's workspace.");
        Console.WriteLine("PASS agent-created workspace displays its task description, a titled terminal its title, and a deleted workspace leaves Projects, without switching the user");
    }
}