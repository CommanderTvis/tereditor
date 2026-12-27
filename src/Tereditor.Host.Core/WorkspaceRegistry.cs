using System.Text.RegularExpressions;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core.Language;
using Tereditor.Plugins.Api;

namespace Tereditor.Host.Core;

/// <summary>
/// The workspace registry: which worktrees of a project are workspaces, and who owns them. The Default workspace and external
/// worktrees belong to the user: tereditor never moves, renames or removes them. Only a managed one may be removed.
/// </summary>
public sealed partial class ProjectServices
{
    private const int NameLimit = 60;
    private const string Detached = "detached HEAD";

    // A session without a host store still answers from a registry of its own.
    private readonly HostStateStore registry = state ?? new HostStateStore(null);

    /// <summary>The project's workspaces and attachable worktrees. It also writes what it finds, so any caller heals a registry older than the project.</summary>
    public async ValueTask<WorkspaceCatalog> ListWorkspacesAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        var project = Path.TrimEndingDirectorySeparator(ProjectPath(projectRoot));
        // A rail re-syncs its projects on focus; one whose folder went away takes the snapshot that no longer shows it.
        // A missing folder is a known state: an empty answer, one broadcast when first seen, and no Git.
        var seen = FolderProbe.KnownMissing(project);
        if (!FolderProbe.Exists(project))
        {
            if (!seen) state?.Republish();
            return new([], []);
        }
        var current = state?.Current;
        if (current is not null && !current.Projects.Concat(current.RecentProjects).Concat(current.Workspaces.Select(workspace => workspace.ProjectRoot))
            .Any(known => Path.TrimEndingDirectorySeparator(known) == project))
            throw new UnauthorizedAccessException("That folder is not a project of this host.");
        // Behind this session's own Git actions too, so folder truth read before an init is not written after it.
        using var ordered = await GitActionTurnAsync(cancellationToken);
        return await ListAsync(project, cancellationToken);
    }

    private async Task<WorkspaceCatalog> ListAsync(string project, CancellationToken cancellationToken)
    {
        using var gate = await registry.LockWorkspacesAsync(cancellationToken);
        var truth = await FolderTruthAsync(project, cancellationToken);
        var linked = await LinkedWorktreesAsync(project, cancellationToken);
        var workspaces = registry.ChangeWorkspaces(current =>
        {
            var next = current.ToList();
            var defaults = next.Where(workspace => workspace.ProjectRoot == project && workspace.Kind == WorkspaceKinds.Default).ToArray();
            if (defaults.Length == 0)
            {
                next.Add(new(NewId(), project, WorkspaceKinds.Default, project, truth.Branch, truth.Base) { InitialTerminalPending = true });
                // A project met for the first time keeps the worktrees it already shows: those under the
                // location tereditor creates in are its own, any other stays the user's. They count as having had their first
                // terminal, so an upgrade does not bring back one the user closed.
                var represented = Represented(next);
                foreach (var tree in linked ?? [])
                    if (tree.Branch != Detached && !represented.Contains(tree.Path))
                        next.Add(new(NewId(), project, tree.Path.StartsWith(WorktreesDirectory(project) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                            ? WorkspaceKinds.Managed : WorkspaceKinds.External, tree.Path, tree.Branch, truth.Base));
            }
            foreach (var extra in defaults.Skip(1)) next.Remove(extra);
            // Folder truth: a branch follows its checkout, and a worktree Git no longer lists is gone. When Git lists none at all
            // (linked is null), no record is dropped.
            return next.Select(workspace => workspace.ProjectRoot != project ? workspace
                : workspace.Kind == WorkspaceKinds.Default ? workspace with { Branch = truth.Branch, BaseBranch = truth.Base }
                : linked is null ? workspace
                : linked.FirstOrDefault(entry => entry.Path == workspace.Path) is { } found ? workspace with { Branch = found.Branch } : null).OfType<WorkspaceRecord>();
        });
        var known = Represented(workspaces);
        return new(workspaces.Where(workspace => workspace.ProjectRoot == project).ToArray(),
            (linked ?? []).Where(tree => !known.Contains(tree.Path)).Select(tree => new ExistingWorktree(tree.Path, tree.Branch == Detached ? "" : tree.Branch)).ToArray());
    }

    public async ValueTask<WorkspaceRecord?> ApplyWorkspaceActionAsync(WorkspaceAction action, CancellationToken cancellationToken = default) => action.Kind switch
    {
        "create" => await CreateWorkspaceAsync(ProjectPath(action.ProjectRoot), action.Name, action.BaseBranch, null, null, null, cancellationToken),
        "attach" => await AttachWorktreeAsync(ProjectPath(action.ProjectRoot), action.Path, cancellationToken),
        "forget" => ForgetWorkspace(action.Id),
        "remove" => await RemoveWorkspaceAsync(action.Id, false, cancellationToken),
        "force-remove" => await RemoveWorkspaceAsync(action.Id, false, cancellationToken, force: true),
        "reclaim" => await RemoveWorkspaceAsync(action.Id, true, cancellationToken),
        "reserve-terminal" => ReserveTerminal(action.Id),
        "reveal" => Reveal(action.Path),
        _ => throw new ArgumentException("Unknown workspace action.")
    };

    /// <summary>
    /// The create-worktree action without its closing Git snapshot, for the agent tool: when this returns the workspace is
    /// registered, and nothing after it can fail the call or leave a half-made one.
    /// </summary>
    internal async Task CreateAgentWorkspaceAsync(string path, string branch, string baseBranch, CancellationToken cancellationToken)
    {
        using var ordered = await GitActionTurnAsync(cancellationToken);
        await mutations.WaitAsync(cancellationToken);
        try { await CreateWorkspaceAsync(await MainWorktreeAsync(root, cancellationToken), "", baseBranch, path, branch, root, cancellationToken); }
        finally { mutations.Release(); }
    }

    private async Task<WorkspaceRecord> CreateWorkspaceAsync(string project, string name, string baseBranch, string? path, string? branch, string? from,
        CancellationToken cancellationToken)
    {
        var label = DisplayName(name);
        if (branch is not null && string.IsNullOrWhiteSpace(branch)) throw new ArgumentException("Enter a new branch name.");
        if (await GitRepository.TryRunAsync(project, cancellationToken, "rev-parse", "--verify", "--quiet", "HEAD") is null)
            throw new InvalidOperationException("This repository has no commits yet, so there is nothing to branch a workspace from. Make the first commit, then try again.");
        var chosen = string.IsNullOrWhiteSpace(baseBranch) ? "HEAD" : baseBranch.Trim();
        // HEAD is that of the checkout the user or agent stands in, which can be another commit than the main worktree's. It is
        // cut from the commit but recorded as the branch, so Changes shows all work since then and follows the branch.
        string? head = null;
        if (chosen == "HEAD")
            using (WorkspaceCreateStages.Step("resolve-head"))
            {
                var standing = from ?? project;
                head = (await GitRepository.RunAsync(standing, cancellationToken, "rev-parse", "--verify", "HEAD^{commit}")).Trim();
                if (await CheckoutBranchAsync(standing, cancellationToken) is { } current && current != Detached && GitRefs.IsSafe(current)) chosen = current;
            }
        GitRefs.Require(chosen);
        if (branch is not null) GitRefs.Require(branch);
        // The remote-tracking ref is named in full: the shorthand could also resolve a local branch called origin/main.
        string start;
        using (WorkspaceCreateStages.Step("fetch-base")) start = head ?? await FetchBaseAsync(project, chosen, cancellationToken) ?? chosen;
        using var gate = await WaitForGateAsync(cancellationToken);
        if (branch is null)
        {
            var slug = label is null ? "" : BranchSlug(label) is { Length: > 0 } derived ? derived : "workspace";
            branch = slug;
            for (var number = label is null ? 1 : 2; branch.Length == 0 || await NameTakenAsync(project, branch, cancellationToken); number++)
                branch = label is null ? "workspace-" + number : slug + "-" + number;
            path = Path.Combine(WorktreesDirectory(project), branch);
        }
        path = Path.GetFullPath(path!);
        await GitRepository.RunAsync(project, cancellationToken, "check-ref-format", "--branch", branch);
        await GitRepository.RunAsync(project, cancellationToken, "rev-parse", "--verify", "--end-of-options", start + "^{commit}");
        var branchExisted = await GitRepository.TryRunAsync(project, cancellationToken, "show-ref", "--verify", "--quiet", "refs/heads/" + branch) is not null;
        var pathExisted = Directory.Exists(path) || File.Exists(path);
        var workspace = new WorkspaceRecord(NewId(), project, WorkspaceKinds.Managed, path, branch, chosen) { InitialTerminalPending = true };
        try
        {
            using (WorkspaceCreateStages.Step("worktree-add"))
                // Without --no-track a remote base would become the branch's upstream, aiming its pushes at the base.
                await GitRepository.RunAsync(project, cancellationToken, "worktree", "add", "--no-track", "-b", branch, "--", path, start);
            using (WorkspaceCreateStages.Step("registry-write"))
            {
                if (label is not null) await registry.ChangeAsync([HostStateChange.Label(path, label)], cancellationToken);
                // A detached HEAD has no branch to compare with: a later reader would resolve it to the workspace's own HEAD.
                if (chosen != "HEAD") registry.RecordWorkspaceBase(path, chosen);
                registry.ChangeWorkspaces(current => current.Where(known => known.Path != path).Append(workspace));
            }
        }
        catch
        {
            // A killed or failed add leaves its checkout and branch behind; the caller was told it failed, so nothing may stay.
            await RollBackWorkspaceAsync(project, path, branch, branchExisted, pathExisted);
            throw;
        }
        // Off the create's critical path: the workspace is usable now, and the clone only ever adds paths that are still absent.
        // A created workspace starts no language server by itself: the first language request or workspace_create's languageServers does, after the clone (bounded wait).
        if (path != project) _ = WorkspaceClone.StartConfigured(project, path, message => System.Diagnostics.Trace.TraceWarning(message),
            [.. registry.LanguageCatalog.Where(server => server.Spec.PrimeWorkspaceAsync is not null).Select(server => LanguagePrime.For(server, registry.LanguageDirectory))]);
        // The workspace the user stands in names the submodules, if it is one of this project.
        if (path != project) SubmoduleCheckouts.StartLocal(from is not null && ResolveGitDirectories(from).CommonDirectory is { } shared && shared == ResolveGitDirectories(project).CommonDirectory ? from : project, project, path);
        return workspace;
    }

    private async Task<IDisposable> WaitForGateAsync(CancellationToken cancellationToken)
    {
        using (WorkspaceCreateStages.Step("registry-gate")) return await registry.LockWorkspacesAsync(cancellationToken);
    }

    /// <summary>Best effort and bounded on its own: the failure being handled may be a spent deadline.</summary>
    private async Task RollBackWorkspaceAsync(string project, string path, string branch, bool branchExisted, bool pathExisted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            registry.ChangeWorkspaces(current => current.Where(known => known.Path != path));
            if (!pathExisted && (Directory.Exists(path) || await GitRepository.TryRunAsync(project, limit.Token, "worktree", "list", "--porcelain") is { } listing && listing.Contains(path, StringComparison.Ordinal)))
                await WorktreeRemoval.ReclaimAsync(project, path, limit.Token);
            if (!branchExisted) await GitRepository.TryRunAsync(project, limit.Token, "branch", "-D", "--", branch);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not roll back the workspace at {path}: {error.Message}");
        }
    }

    /// <summary>
    /// Fetches a remote base and returns its fully qualified tracking ref, or null for a local one. The guard is the
    /// ref rather than the fetch: a failed fetch does not matter once the ref is there, and a successful one that
    /// never mapped the branch does.
    /// </summary>
    private static async Task<string?> FetchBaseAsync(string project, string reference, CancellationToken cancellationToken)
    {
        var remote = (await RemotesAsync(project, cancellationToken))
            .Where(candidate => reference.StartsWith(candidate + "/", StringComparison.Ordinal)).MaxBy(candidate => candidate.Length);
        if (remote is null) return null;
        var tracking = "refs/remotes/" + reference;
        string? failure = null;
        try { await FetchRemoteAsync(project, reference, cancellationToken, WorkspaceCreateStages.FetchBudget); }
        catch (IOException error) { failure = error.Message; }
        // Checked after the fetch whatever its outcome, so a concurrent prefetch that landed the ref wins.
        if (await GitRepository.TryRunAsync(project, cancellationToken, "rev-parse", "--verify", "--quiet", "--end-of-options", tracking) is null)
            throw new IOException(failure ?? $"Could not fetch {reference}: {remote} does not map it into refs/remotes. Check remote.{remote}.fetch");
        if (failure is not null) Console.Error.WriteLine(failure);
        return tracking;
    }

    private async Task<WorkspaceRecord> AttachWorktreeAsync(string project, string requested, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requested)) throw new ArgumentException("An existing worktree path is required.");
        var wanted = Path.GetFullPath(requested);
        try { wanted = Path.GetFullPath((await GitRepository.RunAsync(wanted, cancellationToken, "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n')); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { }
        if (wanted == project) return (await ListWorkspacesAsync(project, cancellationToken)).Workspaces.First(workspace => workspace.Kind == WorkspaceKinds.Default);
        using var gate = await registry.LockWorkspacesAsync(cancellationToken);
        var entry = (await LinkedWorktreesAsync(project, cancellationToken))?.FirstOrDefault(tree => tree.Path == wanted)
            ?? throw new InvalidOperationException("The selected path is not a registered worktree of this project.");
        if (entry.Branch == Detached) throw new InvalidOperationException("Detached HEAD worktrees cannot be opened; create a branch first.");
        var baseBranch = await DefaultBaseAsync(project, cancellationToken);
        if (registry.Current.Projects.Contains(wanted)) throw new InvalidOperationException("This worktree is already open as a tereditor project.");
        WorkspaceRecord? attached = null;
        registry.ChangeWorkspaces(current =>
        {
            attached = current.FirstOrDefault(workspace => workspace.Path == wanted);
            if (attached is not null)
                return attached.ProjectRoot == project ? current : throw new InvalidOperationException("This worktree is already open under another tereditor project.");
            attached = new(NewId(), project, WorkspaceKinds.External, wanted, entry.Branch, baseBranch) { InitialTerminalPending = true };
            return current.Append(attached);
        });
        return attached!;
    }

    private WorkspaceRecord? ForgetWorkspace(string id)
    {
        WorkspaceRecord? forgotten = null;
        registry.ChangeWorkspaces(current =>
        {
            forgotten = current.FirstOrDefault(workspace => workspace.Id == id);
            if (forgotten?.Kind == WorkspaceKinds.Default) throw new InvalidOperationException("The Default workspace cannot be removed.");
            return current.Where(workspace => workspace.Id != id);
        });
        return forgotten;
    }

    private async Task<WorkspaceRecord> RemoveWorkspaceAsync(string id, bool reclaim, CancellationToken cancellationToken, bool force = false)
    {
        var workspace = registry.Current.Workspaces.FirstOrDefault(known => known.Id == id) ?? throw new InvalidOperationException($"Unknown workspace: {id}");
        // The fallback below deletes a directory, so it must never see the user's repository or an attached checkout.
        if (workspace.Kind != WorkspaceKinds.Managed || workspace.Path == workspace.ProjectRoot)
            throw new InvalidOperationException(workspace.Kind == WorkspaceKinds.External
                ? "An existing worktree stays on disk; remove it from tereditor instead." : "The Default workspace cannot be removed.");
        // Deleting a large checkout takes seconds, so Git does it outside the registry gate: every session's worktree sync,
        // and behind it that session's next open, would otherwise wait for the whole deletion. Only the record change is serialised.
        await SubmoduleCheckouts.StopAsync(workspace.Path);
        if (!reclaim)
        {
            await WorktreeRemoval.RemoveAsync(workspace.ProjectRoot, workspace.Path, force, cancellationToken);
            using (await registry.LockWorkspacesAsync(CancellationToken.None)) ForgetWorkspace(id);
            DropIndexes(workspace.Path);
            return workspace;
        }
        using (await registry.LockWorkspacesAsync(cancellationToken)) ForgetWorkspace(id);
        DropIndexes(workspace.Path);
        await WorktreeRemoval.ReclaimAsync(workspace.ProjectRoot, workspace.Path, cancellationToken);
        return workspace;
    }

    /// <summary>
    /// Removes a workspace for an agent working in <paramref name="calling"/>: a managed workspace of the same project
    /// that <paramref name="creator"/> made with <c>workspace_create</c> and does not run in, and only when Git removes it without
    /// force. The branch stays.
    /// </summary>
    public async Task<string> DeleteWorkspaceAsync(string calling, string path, TerminalRef? creator, CancellationToken cancellationToken = default)
    {
        calling = Path.TrimEndingDirectorySeparator(Path.GetFullPath(calling));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var known = registry.Current.Workspaces;
        var workspace = known.FirstOrDefault(candidate => candidate.Path == path) ?? throw new ArgumentException("No tereditor workspace is at that path.");
        if (workspace.ProjectRoot != (known.FirstOrDefault(candidate => candidate.Path == calling)?.ProjectRoot ?? calling))
            throw new ArgumentException("That workspace belongs to another project.");
        if (path == calling) throw new InvalidOperationException("This terminal runs in that workspace; it can only be deleted from another one.");
        // By tab alone: a tab that emigrated keeps its key in its new workspace, and so its right to clean up.
        if (creator is null || registry.WorkspaceCreator(path)?.TabKey != creator.TabKey)
            throw new InvalidOperationException("This terminal did not create that workspace. Ask the user to delete it in Projects.");
        await RemoveWorkspaceAsync(workspace.Id, false, cancellationToken);
        return $"Workspace deleted: {path}. Branch {workspace.Branch} kept.";
    }

    /// <summary>A removed worktree takes its measured size and its pre-warmed watcher with it.</summary>
    private static void DropIndexes(string path)
    {
        lock (WorkspaceSizes) WorkspaceSizes.Remove(path, out _);
        WorkspaceWatches.Forget(path);
    }

    private WorkspaceRecord ReserveTerminal(string id)
    {
        var workspaces = registry.ChangeWorkspaces(current => current.Select(workspace => workspace.Id == id ? workspace with { InitialTerminalPending = false } : workspace));
        return workspaces.FirstOrDefault(workspace => workspace.Id == id) ?? throw new InvalidOperationException($"Unknown workspace: {id}");
    }

    /// <summary>One measurement per path, shared by every caller (a hover and a menu asking together); it outlives a caller that stops waiting, so the next ask finds it done.</summary>
    private sealed class SizeMeasurement
    {
        public Task<long>? Task;
        public long FinishedAt;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SizeMeasurement> WorkspaceSizes = new();
    private const long WorkspaceSizeLifetime = 30_000;

    public async ValueTask<long?> GetWorkspaceSizeAsync(string path, CancellationToken cancellationToken = default)
    {
        if (registry.Current.Workspaces.FirstOrDefault(known => known.Path == path) is not { Kind: not WorkspaceKinds.Default }) return null;
        SizeMeasurement measurement;
        lock (WorkspaceSizes)
        {
            if (!WorkspaceSizes.TryGetValue(path, out measurement!) || measurement.Task is { IsFaulted: true } or { IsCanceled: true } ||
                measurement.Task is { IsCompleted: true } && Environment.TickCount64 - measurement.FinishedAt >= WorkspaceSizeLifetime)
            {
                var fresh = measurement = new SizeMeasurement();
                fresh.Task = Task.Run(() =>
                {
                    var bytes = WorkspaceDiskUsage.Measure(path, CancellationToken.None);
                    fresh.FinishedAt = Environment.TickCount64;
                    return bytes;
                });
                WorkspaceSizes[path] = fresh;
            }
        }
        return await measurement.Task!.WaitAsync(cancellationToken);
    }

    private WorkspaceRecord Reveal(string path)
    {
        var workspace = registry.Current.Workspaces.FirstOrDefault(known => known.Path == path)
            ?? throw new UnauthorizedAccessException("Only a workspace can be revealed.");
        var opener = Which(OperatingSystem.IsMacOS() ? "open" : OperatingSystem.IsWindows() ? "explorer.exe" : "xdg-open")
            ?? throw new InvalidOperationException("No file manager is available on this host.");
        FileManagerReveal.OpenFolder(workspace.Path, opener);
        return workspace;
    }

    /// <summary>Re-syncs the record of a checkout whose branch moved under it, so every client's rail follows a terminal checkout.</summary>
    private async Task SyncBranchAsync(string path, string branch, CancellationToken cancellationToken)
    {
        var workspace = registry.Current.Workspaces.FirstOrDefault(known => known.Path == path);
        if (workspace is null || workspace.Branch == branch) return;
        var baseBranch = workspace.Kind == WorkspaceKinds.Default ? await DefaultBaseAsync(path, cancellationToken) : workspace.BaseBranch;
        registry.ChangeWorkspaces(current => current.Select(known => known.Path == path ? known with { Branch = branch, BaseBranch = baseBranch } : known));
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string ProjectPath(string projectRoot) => !string.IsNullOrEmpty(projectRoot) && !projectRoot.Contains('\0') && Path.IsPathFullyQualified(projectRoot)
        ? Path.GetFullPath(projectRoot) : throw new ArgumentException("Invalid project path.");

    private static string WorktreesDirectory(string project) => project + "-worktrees";

    private HashSet<string> Represented(IEnumerable<WorkspaceRecord> workspaces) => workspaces.Select(workspace => workspace.Path).Concat(registry.Current.Projects).ToHashSet();

    internal static string? DisplayName(string? raw)
    {
        var name = Regex.Replace((raw ?? "").Trim(), @"\s+", " ");
        if (name.Length > NameLimit) name = name[..NameLimit].TrimEnd();
        return name.Length > 0 ? name : null;
    }

    private static string BranchSlug(string name)
    {
        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").TrimStart('-');
        return (slug.Length > NameLimit ? slug[..NameLimit] : slug).TrimEnd('-');
    }

    // Removal keeps the branch and a renamed label keeps the directory, so a free name needs both free.
    private static async Task<bool> NameTakenAsync(string project, string branch, CancellationToken cancellationToken)
    {
        var path = Path.Combine(WorktreesDirectory(project), branch);
        if (Directory.Exists(path) || File.Exists(path)) return true;
        return await GitRepository.TryRunAsync(project, cancellationToken, "show-ref", "--verify", "--quiet", "refs/heads/" + branch) is not null;
    }

    /// <summary>The linked worktrees still on disk, or null when the folder is not a repository's main worktree.</summary>
    private static async Task<IReadOnlyList<WorktreeInfo>?> LinkedWorktreesAsync(string project, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(project)) return null;
        if (await GitRepository.TryRunAsync(project, cancellationToken, "worktree", "list", "--porcelain", "-z") is not { } listing) return null;
        var worktrees = GitRepository.ParseWorktrees(listing);
        if (worktrees.Count > 0 && worktrees[0].Path != project) throw new ArgumentException("Workspaces belong to a project's main folder.");
        return worktrees.Where(tree => !tree.IsMain && Directory.Exists(tree.Path)).ToArray();
    }

    private static async Task<(string Branch, string Base)> FolderTruthAsync(string path, CancellationToken cancellationToken) =>
        await CheckoutBranchAsync(path, cancellationToken) is { } branch ? (branch, await DefaultBaseAsync(path, cancellationToken)) : ("", "");

    /// <summary>The checked-out branch, the detached marker, or null when the folder is no readable checkout.</summary>
    private static async Task<string?> CheckoutBranchAsync(string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path)) return null;
        // Exit 1 is a detached HEAD; any other failure sends the folder to the repository test below.
        var head = await GitRepository.ProbeAsync(path, cancellationToken, "symbolic-ref", "--short", "-q", "HEAD");
        if (head.Succeeded && head.Output.Trim() is { Length: > 0 } branch) return branch;
        if (head.ExitCode == 1) return Detached;
        return await GitRepository.TryRunAsync(path, cancellationToken, "rev-parse", "--git-dir") is null ? null : Detached;
    }
}