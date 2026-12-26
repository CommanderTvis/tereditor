using System.Security.Cryptography;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;

namespace Tereditor.Checks;

/// <summary>Projects with submodules, on real repositories: what the host reads, never loses, checks out and pushes.</summary>
internal static partial class SubmoduleChecks
{
    private static string Git(string directory, params string[] arguments) => SubmoduleFixture.Git(directory, arguments);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<string> Refused(Func<Task> call, string allowed)
    {
        try { await call(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException) { return error.Message; }
        throw new InvalidOperationException(allowed);
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    internal static async Task Run(string root)
    {
        var area = Path.Combine(root, "submodules");
        await Step("index", () => Index(Path.Combine(area, "index")));
        await Step("removal", () => Removal(Path.Combine(area, "removal")));
        await Step("new workspaces", () => NewWorkspaces(Path.Combine(area, "workspaces")));
        await Step("clones and files", () => ClonesAndFiles(Path.Combine(area, "clones")));
        await Step("reverts and moves", () => RevertsAndMoves(Path.Combine(area, "moves")));
        Console.WriteLine("Submodule checks passed.");
    }

    private static async Task Step(string name, Func<Task> check)
    {
        try { await check(); }
        catch (Exception error) { throw new InvalidOperationException($"Submodules, {name}: {error.Message}", error); }
        Console.WriteLine("Submodules: " + name);
    }

    /// <summary>The index is read without Git, in every version, and agrees with Git.</summary>
    private static async Task Index(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        string Listed() => string.Join("\n", Git(fixture.Super, "-c", "core.quotepath=false", "ls-files", "--stage").Split('\n').Where(row => row.StartsWith("160000", StringComparison.Ordinal))
            .Select(row => row.Split(' ', '\t') is var fields ? fields[1] + " " + string.Join(' ', fields[3..]) : ""));
        foreach (var version in new[] { "2", "3", "4" })
        {
            Git(fixture.Super, "update-index", "--index-version", version);
            if (version == "3") { File.WriteAllText(fixture.In("later.txt"), ""); Git(fixture.Super, "add", "-N", "later.txt"); }
            var read = GitIndex.Gitlinks(fixture.Super) ?? throw new InvalidOperationException("Index version " + version + " was not understood.");
            Require(read.Count == 4 && string.Join("\n", read.Select(link => link.Commit + " " + link.Path)) == Listed(), $"Index version {version} read other submodules than Git lists.");
        }
        Git(fixture.Super, "update-index", "--split-index");
        Require(GitIndex.Gitlinks(fixture.Super) is null && (await Submodules.LinksAsync(fixture.Super, default)).Count == 4, "A split index must be left to Git, not misread.");
        var data = File.ReadAllBytes(Path.Combine(fixture.Super, ".git", "index"));
        for (var length = 0; length < data.Length; length += 7) Require(GitIndex.Parse(data.AsSpan(0, length)) is null, "A cut index must not parse.");
        var plain = Path.Combine(root, "sha256");
        Directory.CreateDirectory(plain);
        Git(plain, "init", "-q", "--object-format=sha256");
        File.WriteAllText(Path.Combine(plain, "a"), "a");
        Git(plain, "add", "a");
        var runs = Interlocked.Read(ref GitRepository.Invocations);
        Require(GitIndex.Gitlinks(plain) is { Count: 0 } && (await Submodules.ReadAsync(plain, default)).Count == 0 && !(await Submodules.OwnerAsync(plain, "a", default)).IsInner,
            "A SHA-256 repository without submodules has none.");
        Require(Interlocked.Read(ref GitRepository.Invocations) == runs, "A project without submodules must not start Git to learn that.");
        foreach (var (name, safe) in new[] { ("libs/one", true), ("..", false), ("a/../b", false), ("-x", false), ("", false), ("/abs", false), (@"a\..\b", false), ("spä ce", true) })
            Require(Submodules.SafeName(name) == safe, $"Submodule name '{name}' judged wrongly.");
        Require(Submodules.ShownUrl("https://user:token@host/x@y") == "https://host/x@y" && Submodules.ShownUrl("git@host:x.git") == "git@host:x.git", "A shown URL must lose its user info only.");
    }

    /// <summary>A workspace goes only when nothing in its submodules would be lost, and then it does go.</summary>
    private static async Task Removal(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var store = new HostStateStore(Path.Combine(root, "state.json"));
        var host = new ProjectServices(fixture.Super, store);
        await host.OpenProjectAsync(fixture.Super);
        var number = 0;
        async Task Case(string expected, Action<string, string> arrange, bool safe = false)
        {
            var name = "w" + ++number;
            var path = Path.Combine(root, name);
            await host.ApplyGitActionAsync(new("create-worktree", path, name));
            await Submodules_WhenCheckedOut(path);
            Git(path, "submodule", "--quiet", "update", "--init", "--recursive");
            arrange(path, Path.Combine(path, "libs", "tool"));
            var id = store.Current.Workspaces.First(workspace => workspace.Path == path).Id;
            if (!safe)
            {
                var before = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Count();
                var refused = await Refused(() => host.ApplyWorkspaceActionAsync(WorkspaceAction.Remove(id)).AsTask(), $"A workspace with {expected} in a submodule was removed.");
                Require(refused.Contains(expected, StringComparison.Ordinal) && refused.Contains("use --force to delete it", StringComparison.Ordinal), $"The refusal must name '{expected}': {refused}");
                Require(Tereditor.UI.WorkbenchWindow.SubmoduleLosses(refused)?.Contains(expected, StringComparison.Ordinal) == true, "The window must find the submodules in the refusal: " + refused);
                await Refused(() => host.ApplyGitActionAsync(new("remove-worktree", path)).AsTask(), $"remove-worktree dropped {expected}.");
                Require(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Count() == before, "A refused removal must change nothing.");
                await host.ApplyWorkspaceActionAsync(WorkspaceAction.ForceRemove(id));
            }
            else await host.ApplyWorkspaceActionAsync(WorkspaceAction.Remove(id));
            Require(!Directory.Exists(path) && !Git(fixture.Super, "worktree", "list").Contains(path, StringComparison.Ordinal), "A removed workspace must be gone for Git too.");
        }
        await Case("", (_, _) => { }, safe: true);
        await Case("libs/tool (uncommitted changes)", (_, tool) => File.AppendAllText(Path.Combine(tool, "src", "a.txt"), "x\n"));
        await Case("libs/tool (uncommitted changes)", (_, tool) => File.WriteAllText(Path.Combine(tool, "new.txt"), "x\n"));
        await Case("libs/tool/vendor/inner (uncommitted changes)", (_, tool) => File.WriteAllText(Path.Combine(tool, "vendor", "inner", "new.txt"), "x\n"));
        await Case("libs/tool (1 commit that is not pushed)", (path, tool) =>
        {
            Git(tool, "commit", "-q", "--allow-empty", "-m", "Only here");
            Git(path, "commit", "-qam", "Record it");
        });
        await Case("libs/tool (1 commit that is not pushed)", (_, tool) =>
        {
            Git(tool, "checkout", "-q", "-b", "side");
            Git(tool, "commit", "-q", "--allow-empty", "-m", "On a branch");
            Git(tool, "checkout", "-q", "--detach", "HEAD~1");
        });
        await Case("libs/tool (1 stash)", (_, tool) => { File.AppendAllText(Path.Combine(tool, "src", "a.txt"), "x\n"); Git(tool, "stash", "-q"); });
        await Case("libs/tool (1 stash)", (path, tool) =>
        {
            File.AppendAllText(Path.Combine(tool, "src", "a.txt"), "x\n");
            Git(tool, "stash", "-q");
            Git(path, "submodule", "--quiet", "deinit", "libs/tool");
        });
        // A commit the project's own checkout of the submodule also has is not lost with the workspace.
        fixture.CommitIn("libs/one");
        await Case("", (path, _) =>
        {
            Git(Path.Combine(path, "libs", "one"), "fetch", "-q", fixture.In("libs/one"), "main");
            Git(Path.Combine(path, "libs", "one"), "checkout", "-q", "--detach", "FETCH_HEAD");
            Git(path, "commit", "-qam", "Record it");
        }, safe: true);
        // A file in the folder of a submodule that is not checked out belongs to no repository, and Git's status is silent about it.
        var bare = Path.Combine(root, "bare");
        Git(fixture.Super, "worktree", "add", "-q", bare, "-b", "bare");
        File.WriteAllText(Path.Combine(bare, "libs", "tool", "note.txt"), "x");
        Require((await Refused(() => WorktreeRemoval.RemoveAsync(fixture.Super, bare, false, default), "Files in an empty submodule folder were deleted.")).Contains("libs/tool", StringComparison.Ordinal), "The refusal must name the folder.");
    }

    private static async Task Submodules_WhenCheckedOut(string path) =>
        Require(await SubmoduleCheckouts.WhenDoneAsync(path, TimeSpan.FromSeconds(60), default), "The check-out in a new workspace must end.");

    /// <summary>A clone brings its submodules, and the file list says what is a submodule and what is not checked out.</summary>
    private static async Task ClonesAndFiles(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var host = new ProjectServices(fixture.Super, new HostStateStore(Path.Combine(root, "state.json")));
        await host.OpenProjectAsync(fixture.Super);
        // One remote is out of reach: the clone opens and names it.
        Directory.Move(fixture.Tool, fixture.Tool + ".away");
        var clone = await host.CloneProjectAsync(fixture.Super, root, "clone");
        Require(File.Exists(Path.Combine(clone, ".gitmodules")), "The clone must be ready before its submodules.");
        await Submodules_WhenCheckedOut(clone);
        var status = SubmoduleCheckouts.Status(clone)!;
        Require(status.Failures is [{ Path: "libs/tool", NeedsFetch: true }] && File.Exists(Path.Combine(clone, "libs", "one", "src", "a.txt")), "Only the failing submodule may be missing: " + string.Join(", ", status.Failures));
        Directory.Move(fixture.Tool + ".away", fixture.Tool);

        var opened = new ProjectServices(clone, new HostStateStore(Path.Combine(root, "clone.json")));
        await opened.OpenProjectAsync(clone);
        var files = await opened.ListFilesAsync("libs");
        Require(files.Single(file => file.Name == "tool") is { IsSubmodule: true, NotCheckedOut: true } && files.Single(file => file.Name == "one") is { IsSubmodule: true, NotCheckedOut: false },
            "The list must tell a submodule, and one that is not checked out: " + string.Join(", ", files));
        await opened.ApplySubmoduleActionAsync(new("check-out", ["libs/tool"]));
        await Submodules_WhenCheckedOut(clone);
        Require(File.Exists(Path.Combine(clone, "libs", "tool", "vendor", "inner", "src", "a.txt")), "Checking one out must bring the ones it holds.");
        // Ignore rules are the submodule's own, and a chain of folders does not run into a submodule.
        File.WriteAllText(Path.Combine(clone, "libs", "one", ".gitignore"), "out/\n");
        Directory.CreateDirectory(Path.Combine(clone, "libs", "one", "out"));
        File.WriteAllText(Path.Combine(clone, "libs", "one", "out", "x"), "x");
        Require((await opened.ListFilesAsync("libs/one")).Single(file => file.Path == "libs/one/out").GitIgnored, "A submodule's own rules must decide what is ignored in it.");
        var tool = await opened.ListFilesAsync("libs/tool");
        Require(tool.Single(file => file.Path == "libs/tool/vendor/inner").IsSubmodule, "The nested submodule must end the row that leads to it: " + string.Join(", ", tool));
        var none = new SubmoduleAction("check-out", ["README.md"]);
        try { await opened.ApplySubmoduleActionAsync(none); throw new InvalidOperationException("A file is no submodule."); } catch (ArgumentException) { }

        var plain = IsolatedGit.Repository(Path.Combine(root, "plain"), ("b.txt", "b"));
        var simple = new ProjectServices(plain, new HostStateStore(Path.Combine(root, "plain.json")));
        await simple.OpenProjectAsync(plain);
        var runs = Interlocked.Read(ref GitRepository.Invocations);
        await simple.ListFilesAsync("");
        Require(Interlocked.Read(ref GitRepository.Invocations) == runs + 1, "A list in a project without submodules must cost the one ignore check it did.");
    }

    /// <summary>A new workspace has the submodules of the one it comes from, from local copies, whole on their own.</summary>
    private static async Task NewWorkspaces(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var store = new HostStateStore(Path.Combine(root, "state.json"));
        var host = new ProjectServices(fixture.Super, store);
        await host.OpenProjectAsync(fixture.Super);
        // One is not checked out, one records a commit no remote has.
        Git(fixture.Super, "submodule", "--quiet", "deinit", "-f", "libs/relative");
        var ahead = fixture.CommitIn("libs/one");
        Git(fixture.Super, "commit", "-qm", "Record it", "libs/one");
        // The remotes are out of reach: anything that asked them would fail.
        Directory.Move(fixture.Lib, fixture.Lib + ".away");
        Directory.Move(fixture.Tool, fixture.Tool + ".away");

        var path = Path.Combine(root, "new");
        await host.ApplyGitActionAsync(new("create-worktree", path, "new"));
        await Submodules_WhenCheckedOut(path);
        var status = SubmoduleCheckouts.Status(path)!;
        Require(status is { Running: false, Network: false, Done: 4, Total: 4, Failures.Count: 0 }, "Four submodules must be checked out from local copies: " + status + string.Join(", ", status.Failures));
        foreach (var (at, remote) in new[] { ("libs/one", fixture.Lib), ("libs/tool", fixture.Tool), ("libs/tool/vendor/inner", Path.Combine(root, "inner.git")), (SubmoduleFixture.Spaces, Path.Combine(root, "spä ce.git")) })
        {
            var folder = Path.Combine(path, at);
            Require(Git(folder, "rev-parse", "HEAD") == Git(fixture.In(at), "rev-parse", "HEAD") && File.Exists(Path.Combine(folder, "src", "a.txt")), $"{at} must be at the recorded commit.");
            Require(Git(folder, "remote", "get-url", "origin") == remote, $"{at} must keep its remote, not point at the copy: {Git(folder, "remote", "get-url", "origin")}");
            Require(Git(folder, "for-each-ref", "refs/heads").Length == 0 && Git(folder, "for-each-ref", "--format=%(refname) %(objectname) %(symref)", "refs/remotes") == Git(fixture.In(at), "for-each-ref", "--format=%(refname) %(objectname) %(symref)", "refs/remotes"),
                $"{at} must have the source's remote refs and none of its branches.");
            Require(!File.Exists(Path.Combine(Git(folder, "rev-parse", "--absolute-git-dir"), "objects", "info", "alternates")), $"{at} must not borrow objects.");
        }
        Require(!Directory.EnumerateFileSystemEntries(Path.Combine(path, "libs", "relative")).Any(), "A submodule that is not checked out in the source stays so.");
        Require(Git(path, "status", "--porcelain").Length == 0, "The new workspace must be clean.");
        Require(!Git(path, "submodule", "status", "--recursive").Split('\n').Any(row => row.StartsWith('-') && !row.Contains("libs/relative", StringComparison.Ordinal)), "Git must take the submodules as its own.");
        Require(Git(Path.Combine(path, "libs", "one"), "rev-list", "HEAD", "--not", "--remotes") == ahead, "A commit that is on no remote must still show as not pushed.");

        // From a workspace, not only from the project; and whole when the source is gone.
        var second = new ProjectServices(path, store);
        await second.OpenProjectAsync(path);
        var other = Path.Combine(root, "second");
        await second.ApplyGitActionAsync(new("create-worktree", other, "second"));
        await Submodules_WhenCheckedOut(other);
        Require(SubmoduleCheckouts.Status(other) is { Done: 4, Failures.Count: 0 }, "A workspace made from a workspace gets its submodules.");
        await host.ApplyGitActionAsync(new("force-remove-worktree", path));
        IsolatedGit.DeleteFixture(Path.Combine(fixture.Super, ".git", "modules"));
        Git(Path.Combine(other, "libs", "tool"), "fsck", "--full");
        Require(Git(Path.Combine(other, "libs", "tool"), "log", "--oneline").Length > 0, "A workspace's submodules must live on their own.");
        fixture.Rebuild();

        // A commit that is not here yet: the workspace is made, the rest is checked out, and one is named.
        Directory.Move(fixture.Lib + ".away", fixture.Lib);
        Directory.Move(fixture.Tool + ".away", fixture.Tool);
        var missing = fixture.RemoteCommit("lib");
        Git(fixture.Super, "update-index", "--cacheinfo", "160000," + missing + ",libs/one");
        Git(fixture.Super, "commit", "-qm", "Record a commit that is not here");
        var third = Path.Combine(root, "third");
        await host.ApplyGitActionAsync(new("create-worktree", third, "third"));
        await Submodules_WhenCheckedOut(third);
        var needs = SubmoduleCheckouts.Status(third)!;
        Require(needs.Failures is [{ Path: "libs/one", NeedsFetch: true }] && Directory.Exists(third) && File.Exists(Path.Combine(third, "libs", "tool", "vendor", "inner", "src", "a.txt")),
            "A missing commit must name its submodule and stop nothing else: " + string.Join(", ", needs.Failures));
        Require(!Directory.EnumerateFileSystemEntries(Path.Combine(third, "libs", "one")).Any(), "A submodule that failed must leave its folder empty.");
        // The one button.
        var opened = new ProjectServices(third, store);
        await opened.OpenProjectAsync(third);
        await opened.ApplySubmoduleActionAsync(new("check-out", [.. needs.Failures.Select(failure => failure.Path)]));
        await Submodules_WhenCheckedOut(third);
        Require(SubmoduleCheckouts.Status(third) is { Network: true, Failures.Count: 0 } && Git(Path.Combine(third, "libs", "one"), "rev-parse", "HEAD") == missing, "Fetching must bring the missing commit: " + SubmoduleCheckouts.Status(third));

        // Progress reaches a window through its file stream; canceling leaves nothing half made.
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var stream = opened.WatchFilesAsync(end.Token).GetAsyncEnumerator(end.Token);
        Require(await stream.MoveNextAsync() && stream.Current.Submodules is { Running: false, Network: true }, "The first batch must carry the last check-out.");
        Git(third, "submodule", "--quiet", "deinit", "-f", "--all");
        await opened.ApplySubmoduleActionAsync(new("check-out", []));
        SubmoduleCheckout? last = null;
        while (last is not { Running: false }) { Require(await stream.MoveNextAsync(), "The stream ended."); last = stream.Current.Submodules ?? last; }
        Require(last is { Done: 5, Total: 5, Failures.Count: 0 }, "Progress must end with every submodule: " + last);
        Git(third, "submodule", "--quiet", "deinit", "-f", "--all");
        await opened.ApplySubmoduleActionAsync(new("check-out", []));
        await opened.ApplySubmoduleActionAsync(new("cancel", []));
        Require(SubmoduleCheckouts.Status(third) is { Running: false }, "Cancel must stop it.");
        foreach (var folder in Directory.EnumerateDirectories(Path.Combine(third, "libs")))
            Require(!Directory.EnumerateFileSystemEntries(folder).Any() || Git(folder, "status", "--porcelain").Length == 0, $"A canceled check-out left {folder} half done.");

        // No submodules: no job and no Git run for it.
        var plain = IsolatedGit.Repository(Path.Combine(root, "plain"));
        var runs = Interlocked.Read(ref GitRepository.Invocations);
        SubmoduleCheckouts.StartLocal(plain, plain, plain);
        Require(SubmoduleCheckouts.Status(plain) is null && Interlocked.Read(ref GitRepository.Invocations) == runs, "A project without submodules must start nothing.");
    }

    private static async Task RevertsAndMoves(string root)
    {
        using var fixture = new SubmoduleFixture(root);
        var host = new ProjectServices(fixture.Super);
        const string tracked = "libs/tool/src/a.txt", deep = "libs/tool/vendor/inner/src/a.txt";
        foreach (var (path, scope) in new[] { (tracked, "uncommitted"), (deep, "all"), (SubmoduleFixture.Spaces + "/src/a.txt", "uncommitted") })
        {
            var full = fixture.In(path);
            var original = File.ReadAllText(full);
            var hash = Hash(full);
            File.AppendAllText(full, "edited\n");
            var receipt = await host.RevertChangeAsync(path, scope, "", new(), new(hash, Hash(full)));
            Require(File.Exists(full) && File.ReadAllText(full) == original, $"Reverting {path} must bring back the committed file.");
            await host.UndoChangeAsync(receipt.Id, hash);
            Require(File.ReadAllText(full) == original + "edited\n", "Undo must bring the edit back.");
            File.WriteAllText(full, original);
        }
        Require((await Refused(() => host.RevertChangeAsync("libs/tool", "uncommitted", "", new(), new(null, null)).AsTask(), "A pointer was reverted as a file.")).Contains("is a submodule", StringComparison.Ordinal), "The refusal must say it is a submodule.");

        File.AppendAllText(fixture.In(tracked), "dirty\n");
        File.WriteAllText(fixture.In("libs/tool/new.txt"), "new\n");
        await host.ApplyFileActionAsync(new("rename", "libs/tool", "moved/tool"));
        await host.ApplyFileActionAsync(new("rename", "libs", "deps"));
        foreach (var (at, status) in new[] { ("moved/tool", " M src/a.txt\n?? new.txt"), ("moved/tool/vendor/inner", ""), ("deps/one", ""), ("deps/spä ce", "") })
            Require(SubmoduleFixture.Raw(fixture.In(at), "status", "--porcelain").TrimEnd() == status, $"The submodule at {at} must work and keep its changes after the move.");
        Require(File.ReadAllText(fixture.In(".gitmodules")).Contains("path = moved/tool", StringComparison.Ordinal), "A moved submodule must be moved in .gitmodules too.");
        Require((await Refused(() => host.ApplyFileActionAsync(new("rename", "moved/tool", "deps/one/tool")).AsTask(), "A submodule moved into another one.")).Contains("holds a submodule", StringComparison.Ordinal), "The refusal must say why.");
        await host.ApplyFileActionAsync(new("rename", "moved/tool/src", "moved/tool/code"));
        Require(File.Exists(fixture.In("moved/tool/code/a.txt")), "An ordinary folder inside a submodule moves as before.");
    }
}