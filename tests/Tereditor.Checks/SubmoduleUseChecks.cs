using System.Reflection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.ClaudeCode.Host.Chat;
using Tereditor.Plugins.Pi.Host;

namespace Tereditor.Checks;

/// <summary>What the rest of the app does around submodules: push, projects, watching, search and hostile repositories.</summary>
internal static partial class SubmoduleChecks
{
    private static async Task Push(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var host = new ProjectServices(fixture.Super);
        BranchAction Action() => new("push", Git(fixture.Super, "branch", "--show-current"), Git(fixture.Super, "rev-parse", "HEAD"), ConfirmBase: true);
        string Remote() => Git(Path.Combine(root, "super.git"), "rev-parse", "main");
        // A user who tells Git to push submodules along does not make tereditor do it.
        Git(fixture.Super, "config", "push.recurseSubmodules", "on-demand");
        var before = Remote();
        fixture.CommitIn("libs/one");
        fixture.CommitIn("libs/tool");
        Git(fixture.Super, "commit", "-qam", "Record both");
        var asked = await host.ApplyBranchActionAsync(Action());
        Require(asked.Outcome == "confirmSubmodules" && asked.Message.Contains("libs/one, libs/tool", StringComparison.Ordinal) && Remote() == before, "A push that records unpushed commits must ask first: " + asked);
        Git(fixture.In("libs/tool"), "push", "-q", "origin", "HEAD:main");
        asked = await host.ApplyBranchActionAsync(Action());
        Require(asked.Outcome == "confirmSubmodules" && !asked.Message.Contains("libs/tool", StringComparison.Ordinal), "A pushed submodule must not be named: " + asked);
        var lib = Git(fixture.Lib, "rev-parse", "main");
        Require((await host.ApplyBranchActionAsync(Action() with { ConfirmSubmodules = true })).Outcome == "done" && Remote() == Git(fixture.Super, "rev-parse", "HEAD"), "A confirmed push must go through.");
        Require(Git(fixture.Lib, "rev-parse", "main") == lib, "The project's push must never push a submodule.");

        // A later commit that records nothing new asks nothing, although the submodule is still unpushed.
        File.AppendAllText(fixture.In("top.txt"), "more\n");
        Git(fixture.Super, "commit", "-qam", "Top only");
        Require((await host.ApplyBranchActionAsync(Action())).Outcome == "done", "Only commits about to be pushed count.");

        // A pull request pushes too.
        Git(fixture.Super, "remote", "set-head", "origin", "main");
        Git(fixture.Super, "checkout", "-qb", "topic");
        fixture.CommitIn("libs/one");
        Git(fixture.Super, "commit", "-qam", "Record more");
        var opened = await host.OpenPrAsync(new("Title", true, "", false));
        Require(opened.Action == "confirmSubmodules" && opened.Problem.Contains("libs/one", StringComparison.Ordinal) && Git(Path.Combine(root, "super.git"), "branch", "--list", "topic").Length == 0, "Opening a pull request must ask before it pushes: " + opened);

        // The question follows the branch's own remote: what origin has already says nothing about a push to another one.
        Git(root, "init", "-q", "--bare", "backup.git");
        Git(fixture.Super, "remote", "add", "backup", Path.Combine(root, "backup.git"));
        Git(fixture.Super, "push", "-q", "--no-recurse-submodules", "backup", "main");
        Git(fixture.Super, "push", "-q", "--no-recurse-submodules", "origin", "topic");
        Require((await host.ApplyBranchActionAsync(Action())).Outcome == "done", "The remote of the branch has every commit, so nothing is asked.");
        Git(fixture.Super, "config", "branch.topic.pushRemote", "backup");
        var other = Action() with { Remote = "backup" };
        asked = await host.ApplyBranchActionAsync(other);
        Require(asked.Outcome == "confirmSubmodules" && asked.Message.Contains("libs/one", StringComparison.Ordinal), "A push to a second remote must ask for what is new there: " + asked);
        Require((await host.OpenPrAsync(new("Title", true, "", false) { Remote = "backup" })).Action == "confirmSubmodules", "So must a pull request there.");
        Require((await host.ApplyBranchActionAsync(other with { ConfirmSubmodules = true })).Outcome == "done" && Git(Path.Combine(root, "backup.git"), "rev-parse", "topic") == Git(fixture.Super, "rev-parse", "HEAD"), "A confirmed push must reach the second remote.");
        Require((await host.ApplyBranchActionAsync(other)).Outcome == "done", "Once the second remote has the commits, nothing is asked.");

        var plain = IsolatedGit.Repository(Path.Combine(root, "plain"));
        var runs = Interlocked.Read(ref GitRepository.Invocations);
        Require(await SubmodulePush.MissingAsync(plain, "origin", default) is null && Interlocked.Read(ref GitRepository.Invocations) == runs, "A project without submodules must not start Git for this.");
    }

    /// <summary>A submodule opened as a project, and a workspace of a project with submodules, behave like any other.</summary>
    private static async Task OwnProject(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var store = new HostStateStore(Path.Combine(root, "state.json"));
        foreach (var at in new[] { "libs/one", "libs/tool/vendor/inner", SubmoduleFixture.Spaces })
        {
            var folder = fixture.In(at);
            var host = new ProjectServices(folder, store);
            var info = await host.OpenProjectAsync(folder);
            Require(info.ProjectRoot == folder && info.RootPath == folder, $"{at} must open as its own project, not {info.ProjectRoot}.");
            File.AppendAllText(Path.Combine(folder, "src", "a.txt"), "edit\n");
            var git = await host.GetGitAsync("HEAD", scope: "uncommitted");
            Require(git.IsRepository && git.Changes is [{ Path: "src/a.txt", Submodule: "" }] && git.Worktrees[0] is { IsMain: true } main && main.Path == folder, $"Status of {at} as a project is wrong.");
            var path = Path.Combine(root, "own-" + Path.GetFileName(at));
            await host.ApplyGitActionAsync(new("create-worktree", path, "feature"));
            Require(File.Exists(Path.Combine(path, "src", "a.txt")) && Git(path, "branch", "--show-current") == "feature", $"A workspace of {at} must be created.");
            var linked = await new ProjectServices(path, store).OpenProjectAsync(path);
            Require(linked.RootPath == path && linked.ProjectRoot == folder, $"The workspace must belong to the submodule's folder, not {linked.ProjectRoot}.");
            Require(await host.GetDiffStatsAsync(path) is { Added: 0 }, "The workspace has its own totals.");
            await host.ApplyGitActionAsync(new("remove-worktree", path));
            Require(!Directory.Exists(path) && Git(folder, "status", "--porcelain") == "M src/a.txt", "Removing it must leave the submodule alone.");
            Git(folder, "checkout", "-q", "--", ".");
        }

        var project = new ProjectServices(fixture.Super, store);
        await project.OpenProjectAsync(fixture.Super);
        var tree = Path.Combine(root, "tree");
        await project.ApplyGitActionAsync(new("create-worktree", tree, "tree"));
        await Submodules_WhenCheckedOut(tree);
        var opened = new ProjectServices(tree, store);
        Require((await opened.OpenProjectAsync(tree)).ProjectRoot == fixture.Super, "A workspace belongs to its project.");
        File.AppendAllText(Path.Combine(tree, "libs", "tool", "src", "a.txt"), "edit\n");
        Require((await opened.GetGitAsync("HEAD", scope: "uncommitted")).Changes is [{ Path: "libs/tool/src/a.txt", Submodule: "libs/tool" }], "A workspace shows changes in its own submodules only.");
        Require((await project.GetGitAsync("HEAD", scope: "uncommitted")).Changes.Count == 0, "The project must not see the workspace's submodules.");
        var inner = await new ProjectServices(Path.Combine(tree, "libs", "one"), store).OpenProjectAsync(Path.Combine(tree, "libs", "one"));
        Require(inner.ProjectRoot == Path.Combine(tree, "libs", "one"), "A workspace's submodule opens as its own project: " + inner.ProjectRoot);
    }

    private static async Task Watching(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var tree = Path.Combine(root, "tree");
        var host = new ProjectServices(fixture.Super);
        await host.ApplyGitActionAsync(new("create-worktree", tree, "tree"));
        await Submodules_WhenCheckedOut(tree);
        foreach (var workspace in new[] { fixture.Super, tree })
        {
            var events = 0;
            var baseline = WorkspaceWatches.Accounting().Created;
            using var subscription = WorkspaceWatches.Subscribe(workspace, _ => { }, git: () => Interlocked.Increment(ref events));
            Require(WorkspaceWatches.Accounting().Created - baseline <= 7, "Submodules must share one watcher.");
            async Task Seen(string what, Action act)
            {
                await Quiet();
                act();
                var deadline = Environment.TickCount64 + 10_000;
                while (Volatile.Read(ref events) == 0 && Environment.TickCount64 < deadline) await Task.Delay(20);
                Require(Volatile.Read(ref events) > 0, $"{what} was not seen in {Path.GetFileName(workspace)}.");
            }
            async Task Quiet()
            {
                for (int last = -1; last != Volatile.Read(ref events); await Task.Delay(200)) last = Volatile.Read(ref events);
                Volatile.Write(ref events, 0);
            }
            var one = Path.Combine(workspace, "libs", "one");
            var inner = Path.Combine(workspace, "libs", "tool", "vendor", "inner");
            await Seen("A commit in a submodule", () => Git(one, "commit", "-q", "--allow-empty", "-m", "Empty"));
            await Seen("A branch in a nested submodule", () => Git(inner, "branch", "seen"));
            await Seen("A checkout in a nested submodule", () => Git(inner, "checkout", "-q", "seen"));
            File.AppendAllText(Path.Combine(one, "src", "a.txt"), "x\n");
            await Seen("Staging in a submodule", () => Git(one, "add", "."));

            // Objects are written by the hundred; reading the status writes nothing. Neither may wake a window.
            await Quiet();
            for (var index = 0; index < 100; index++) File.WriteAllText(Path.Combine(root, "object"), "object " + index + workspace);
            var objects = Path.Combine(root, "objects.d");
            Directory.CreateDirectory(objects);
            for (var index = 0; index < 100; index++) File.WriteAllText(Path.Combine(objects, index.ToString()), workspace + index);
            Git(one, ["hash-object", "-w", "--", .. Directory.EnumerateFiles(objects)]);
            await new ProjectServices(workspace).GetGitAsync("HEAD", scope: "uncommitted");
            await Task.Delay(500);
            Require(Volatile.Read(ref events) == 0, $"Objects and status reads must raise nothing, got {events}.");

            var verified = Submodules.StoredGitDirectories(ProjectServices.ResolveGitDirectories(workspace).GitDirectory!);
            var (git, common) = GitMetadata.Find(workspace);
            var digest = GitMetadata.Fingerprint(git, common);
            Git(inner, "commit", "-q", "--allow-empty", "-m", "Digest");
            Require(verified.Count >= 4 && GitMetadata.Fingerprint(git, common) != digest, "The safety net must cover submodules.");
        }

        // An old-style submodule keeps its Git directory in its folder.
        var embedded = fixture.In("libs/one");
        var stored = Git(embedded, "rev-parse", "--absolute-git-dir");
        Git(embedded, "config", "--unset", "core.worktree");
        File.Delete(Path.Combine(embedded, ".git"));
        Directory.Move(stored, Path.Combine(embedded, ".git"));
        var seen = 0;
        using (WorkspaceWatches.Subscribe(fixture.Super, _ => { }, git: () => Interlocked.Increment(ref seen)))
        {
            Git(embedded, "commit", "-q", "--allow-empty", "-m", "Embedded");
            var deadline = Environment.TickCount64 + 10_000;
            while (Volatile.Read(ref seen) == 0 && Environment.TickCount64 < deadline) await Task.Delay(20);
            Require(Volatile.Read(ref seen) > 0, "A commit in a submodule with its own Git directory was not seen.");
        }
        foreach (var (path, relevant) in new[] { ("one/HEAD", true), ("libs/tool/modules/inner/index", true), ("one/refs/heads/main", true), ("one/packed-refs", true), ("one/config", true), ("one/config.lock", false), ("one/logs/HEAD", false), ("one/logs/refs/heads/main", false), ("one/objects/ab/cdef", false), ("one/index.lock", false), ("one/FETCH_HEAD", false), ("one", false) })
            Require(GitMetadata.InRepositoryState(path) == relevant, $"{path} judged wrongly.");
    }

    private static async Task SearchAndOutput(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var host = new ProjectServices(fixture.Super);
        File.WriteAllText(fixture.In("libs/tool/vendor/inner/needle.txt"), "needle\n");
        File.WriteAllText(fixture.In("libs/tool/needle.log"), "needle\n");
        File.WriteAllText(fixture.In("needle.log"), "needle\n");
        fixture.PlainNested();
        File.WriteAllText(fixture.In("plain/needle.txt"), "needle\n");
        var hits = (await host.SearchAsync("needle")).Hits.Select(hit => hit.Path).ToArray();
        // *.log is ignored by the submodule's own rules, not by the project's.
        Require(hits.SequenceEqual(["libs/tool/vendor/inner/needle.txt", "needle.log"]), "Search must find a submodule's files once, under its own ignore rules: " + string.Join(", ", hits));
        Require((await host.FindFilesAsync("inner/src/a.txt")).Hits.Count(hit => hit.Path == "libs/tool/vendor/inner/src/a.txt") == 1, "Go to file must find a submodule's file once.");
        var paths = (await ProjectServices.SearchablePathsAsync(fixture.Super, default)).ToArray();
        Require(paths.Length == paths.Distinct().Count(), "No path may be listed twice.");

        // workspace.toml: ignored paths inside a submodule follow the project's rules.
        Directory.CreateDirectory(fixture.In(".tereditor"));
        File.WriteAllText(fixture.In(".tereditor/workspace.toml"), "version = 1\n[clone]\ninclude = [\"*.log\"]\nexclude = [\"libs/one/**\"]\n");
        File.WriteAllText(fixture.In("libs/one/other.log"), "x");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(Path.Combine(target, "libs", "tool"));
        Directory.CreateDirectory(Path.Combine(target, "libs", "one"));
        var copied = new List<string>();
        foreach (var inside in new[] { "libs/tool", "libs/one" })
            copied.AddRange(await WorkspaceClone.CloneConfiguredAsync(fixture.Super, target, default, (_, _) => true, inside: inside));
        Require(copied is ["libs/tool/needle.log"], "The project's rules must apply inside its submodules: " + string.Join(", ", copied));
    }

    /// <summary>The <c>@</c> list of each agent's chat, asked through its chat host over the real host call: files in submodules are in it, ignored ones are not. No agent plugin is activated, so no agent starts.</summary>
    private static async Task Chats(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        File.WriteAllText(fixture.In("libs/tool/vendor/inner/needle.txt"), "x");
        File.WriteAllText(fixture.In("libs/tool/needle.log"), "ignored by the submodule");
        File.WriteAllText(fixture.In("needle \u00e9.md"), "x");
        var plain = Path.Combine(root, "plain folder");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "needle.txt"), "x");
        var state = new HostStateStore(Path.Combine(root, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(fixture.Super)]);
        IPluginHostContext? real = null;
        var probe = new PluginManifest("probe", "Probe", "puzzle", "1", PluginApi.Generation, 1) { EnabledByDefault = true };
        await using var runtime = new PluginRuntime(new() { StateDirectory = Path.Combine(root, "state"), State = state, Builtins = [(probe, new Probe(context => real = context))] });
        await runtime.Start();
        await runtime.Schedule();
        Require(real is not null, "The probe plugin must be active.");
        foreach (var (agent, register) in new (string, Action<IPluginHostContext>)[]
        {
            ("Claude Code", context => new ClaudeChatHost(context, _ => new Dictionary<string, string>(), () => "", _ => { }, "", _ => []).Register()),
            ("ACP", context => new AcpChatHost(context).Register()),
            ("Pi", context => new PiChatHost(context).Register())
        })
        {
            var proxy = DispatchProxy.Create<IPluginHostContext, ChatContext>();
            var chat = (ChatContext)(object)proxy;
            chat.Real = real;
            register(proxy);
            async Task<string> Find(string workspace, string query) =>
                string.Join(", ", (await chat.Call<ChatFileList>(ChatContract.Files.Name, new ChatFilesParams(workspace, query))).Paths.Order(StringComparer.Ordinal));
            var found = await Find(fixture.Super, "needle");
            Require(found == "libs/tool/vendor/inner/needle.txt, needle \u00e9.md", $"{agent}: the @ list must hold the files of submodules, under their own ignore rules: {found}");
            // The submodule is a folder to open, never also a file of that name.
            found = await Find(fixture.Super, "tool");
            Require(found.Split(", ").Contains("libs/tool/") && !found.Split(", ").Contains("libs/tool"), $"{agent}: a submodule must be listed as a folder: {found}");
            found = await Find(plain, "needle");
            Require(found == "needle.txt", $"{agent}: a folder without Git is still walked: {found}");
        }
    }

    private sealed class Probe(Action<IPluginHostContext> activated) : PluginHostModule
    {
        public override PluginContract Contract { get; } = PluginContract.Create("probe", 1, [], []);
        public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
        {
            activated(context);
            return ValueTask.FromResult<PluginDisposer?>(null);
        }
    }

    /// <summary>A chat host's context that answers nothing but the file list, which it takes from a real one; a workspace's id is its path.</summary>
    public class ChatContext : AcpResumeChecks.Context
    {
        internal IPluginHostContext? Real { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IPluginHostContext.ListFilesAsync) => Real!.ListFilesAsync((string)args![0]!, (CancellationToken)args[1]!),
            nameof(IPluginHostContext.WorkspaceAsync) => ValueTask.FromResult<HostWorkspace?>(null),
            _ => base.Invoke(method, args)
        };
    }

    /// <summary>A repository that tries to run something, to leave the project or to pass options through its .gitmodules.</summary>
    private static async Task Untrusted(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var evil = Path.Combine(fixture.Root, "evil");
        var marker = Path.Combine(fixture.Root, "ran");
        var outside = Path.Combine(fixture.Root, "outside");
        Directory.CreateDirectory(outside);
        IsolatedGit.Repository(evil);
        var commit = Git(fixture.Lib, "rev-parse", "main");
        var text = "";
        void Add(string name, string path, string url, string more = "")
        {
            text += $"[submodule \"{name}\"]\n\tpath = \"{path}\"\n\turl = \"{url}\"\n{more}";
            Git(evil, "update-index", "--add", "--cacheinfo", $"160000,{commit},{path}");
        }
        Add("command", "command", fixture.Lib, $"\tupdate = !touch {marker}\n");
        Add("ext", "ext", $"ext::sh -c touch% {marker}");
        Add("option", "option", $"--upload-pack=touch {marker}");
        Add("../../escape", "named", fixture.Lib);
        Add("linked", "link/inside", fixture.Lib);
        Add("--dash", "-dash", fixture.Lib);
        Add("good", "good", fixture.Lib, "\tbranch = --output=x\n\tignore = all\n");
        File.WriteAllText(Path.Combine(evil, ".gitmodules"), text);
        Git(evil, "add", ".gitmodules");
        Git(evil, "commit", "-qm", "Submodules");
        Directory.CreateSymbolicLink(Path.Combine(evil, "link"), outside);

        var host = new ProjectServices(evil);
        await host.GetGitAsync("HEAD", scope: "uncommitted");
        await host.ListSubmodulesAsync();
        await host.ApplySubmoduleActionAsync(new("check-out", []));
        await Submodules_WhenCheckedOut(evil);
        // Git takes a .gitmodules with a command for hostile as a whole.
        Require(!File.Exists(marker) && !Directory.Exists(Path.Combine(evil, "good")) && SubmoduleCheckouts.Status(evil)!.Failures.Count == 7, "An update command must stop every check-out.");
        File.WriteAllText(Path.Combine(evil, ".gitmodules"), text.Replace($"\tupdate = !touch {marker}\n", "", StringComparison.Ordinal));
        Git(evil, "add", ".gitmodules");
        Git(evil, "commit", "-qm", "No command");
        await host.ApplySubmoduleActionAsync(new("check-out", []));
        await Submodules_WhenCheckedOut(evil);
        var status = SubmoduleCheckouts.Status(evil)!;
        string Failed() => string.Join(", ", status.Failures.Select(failure => failure.Path).Order(StringComparer.Ordinal));
        Require(!File.Exists(marker), "Nothing a repository names may run.");
        Require(!Directory.EnumerateFileSystemEntries(outside).Any() && !Directory.Exists(Path.Combine(evil, ".git", "escape")) && !Directory.Exists(Path.Combine(fixture.Root, "escape")), "No submodule may leave the project.");
        Require(File.Exists(Path.Combine(evil, "good", "src", "a.txt")) && Failed().Contains("ext", StringComparison.Ordinal) && Failed().Contains("link/inside", StringComparison.Ordinal) && Failed().Contains("named", StringComparison.Ordinal) && Failed().Contains("option", StringComparison.Ordinal),
            "The bad ones must fail by name and the good one work: " + Failed());

        // The same through a new workspace.
        var tree = Path.Combine(fixture.Root, "evil-tree");
        await host.ApplyGitActionAsync(new("create-worktree", tree, "tree"));
        await Submodules_WhenCheckedOut(tree);
        Require(!File.Exists(marker) && File.Exists(Path.Combine(tree, "good", "src", "a.txt")), "A new workspace must take the good one and run nothing.");

        // Without the fixture's own permission the file transport stays off, as Git has it.
        var config = Path.Combine(fixture.Root, "gitconfig");
        File.WriteAllText(config, File.ReadAllText(config).Replace("[protocol \"file\"]\n\tallow = always\n", "", StringComparison.Ordinal));
        Git(evil, "submodule", "--quiet", "deinit", "-f", "good");
        IsolatedGit.DeleteFixture(Path.Combine(evil, ".git", "modules", "good"));
        await host.ApplySubmoduleActionAsync(new("check-out", ["good"]));
        await Submodules_WhenCheckedOut(evil);
        Require(SubmoduleCheckouts.Status(evil)!.Failures is [{ Path: "good" }] && !File.Exists(Path.Combine(evil, "good", "src", "a.txt")), "Git's own protocol limits must hold.");
    }
}