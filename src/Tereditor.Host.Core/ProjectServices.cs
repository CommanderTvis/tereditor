using System.Text;
using System.Text.RegularExpressions;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core;

/// <summary>
/// One client's project session; <paramref name="state"/> receives workspace lifecycle changes, and
/// <paramref name="allowsExternalFile"/> admits exact absolute files outside the workspace for reading and saving.
/// </summary>
public sealed partial class ProjectServices(string initialRoot, HostStateStore? state = null, Func<string, string, bool>? allowsExternalFile = null,
    Func<string, RepoHostRoute?>? repoHosts = null, Action<BranchStatusEvent>? branchStatusObserved = null,
    Func<string, string, bool>? isReadOnlyExternalFile = null) : IProjectServices
{
    // Mutations take one gate. A read copies `root` once, at its start, so a concurrent project switch never redirects it.
    private string root = Path.GetFullPath(initialRoot);
    private readonly SemaphoreSlim mutations = new(1, 1);
    // Orders workspace listings behind this session's Git actions. Taken before `mutations` and the workspace gate, never after
    // either; opening a folder does not need it, so a listing that waits for a slow workspace creation holds nobody else up.
    private readonly SemaphoreSlim gitActions = new(1, 1);

    // An absolute path some active plugin exposes for this workspace, or null for an ordinary workspace path.
    private string? External(string currentRoot, string path) =>
        Path.IsPathFullyQualified(path) && (allowsExternalFile?.Invoke(currentRoot, path) == true || state?.Terminals?.AllowsFileLink(currentRoot, path) == true) ? path : null;

    // A plugin exposes some outside files for reading only; saving one is refused here, whatever the client sends.
    private bool ReadOnlyExternal(string currentRoot, string path) => Path.IsPathFullyQualified(path) && isReadOnlyExternalFile?.Invoke(currentRoot, path) == true;

    public async ValueTask<WorkspaceInfo> OpenProjectAsync(string path, CancellationToken cancellationToken = default)
    {
        await mutations.WaitAsync(cancellationToken);
        try
        {
            var candidate = Path.TrimEndingDirectorySeparator(ProjectPaths.Resolve(path));
            FolderProbe.Forget(candidate);
            if (!Directory.Exists(candidate)) throw new DirectoryNotFoundException($"Directory does not exist: {candidate}");
            // Switching to a repository or worktree root resolves from its .git files, without starting Git.
            if (KnownCheckout(candidate) is { } known)
            {
                root = known.Root;
                return new("Default workspace", new DirectoryInfo(root).Name, root) { ProjectRoot = known.ProjectRoot };
            }
            // A plain folder opens as a project on purpose, and a Git failure never blocks opening files.
            try { candidate = Path.GetFullPath((await GitRepository.RunAsync(candidate, cancellationToken, "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n')); }
            catch (IOException) { }
            var projectRoot = candidate;
            if (File.Exists(Path.Combine(candidate, ".git")))
            {
                try
                {
                    var worktrees = await GitRepository.RunAsync(candidate, cancellationToken, "worktree", "list", "--porcelain", "-z");
                    var main = worktrees.Split('\0').FirstOrDefault(field => field.StartsWith("worktree ", StringComparison.Ordinal));
                    if (main is not null) projectRoot = Submodules.WorkingTree(main[9..]) ?? Path.GetFullPath(main[9..]);
                }
                catch (IOException) { }
            }
            if (candidate != root) receipts.Clear();
            root = candidate;
            return new("Default workspace", new DirectoryInfo(root).Name, root) { ProjectRoot = projectRoot };
        }
        finally { mutations.Release(); }
    }

    // A non-bare checkout's main worktree is the parent of the shared .git directory, as `git worktree list` reports it first.
    internal static (string Root, string ProjectRoot)? KnownCheckout(string directory)
    {
        if (Posix.RealPath(directory) is not { } physical) return null;
        var (git, common) = ResolveGitDirectories(physical);
        if (git is null || common is null) return null;
        // The shared Git directory of a submodule lies in its project's and names the submodule's folder.
        if (Path.GetFileName(common) != ".git") return Submodules.WorkingTree(common) is { } submodule ? (physical, submodule) : null;
        return Path.GetDirectoryName(common) is { } main && Directory.Exists(main) ? (physical, main) : null;
    }

    public async ValueTask<IReadOnlyList<ProjectFile>> ListFilesAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var currentRoot = root;
        var directory = Resolve(currentRoot, relativePath);
        var files = new List<ProjectFile>();
        // The repository that owns what the folder holds: Git answers for a submodule's files only when asked there.
        var owner = await Submodules.InsideAsync(currentRoot, relativePath, cancellationToken);
        var submodules = (await Submodules.LinksAsync(owner.Root, cancellationToken)).Select(link => Path.Combine(owner.Root, link.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(entry);
            if (info.LinkTarget is not null) continue;
            var name = Path.GetFileName(entry);
            if (Hidden(name)) continue;
            var path = entry;
            var isDirectory = Directory.Exists(entry);
            while (isDirectory && !submodules.Contains(path) && SingleChildDirectory(path) is { } child)
            {
                path = child; name += "/" + Path.GetFileName(child);
            }
            // Workspace-relative paths travel with '/' on every host.
            files.Add(new(Path.GetRelativePath(currentRoot, path).Replace(Path.DirectorySeparatorChar, '/'), name, isDirectory)
            {
                IsSubmodule = isDirectory && submodules.Contains(path),
                NotCheckedOut = isDirectory && submodules.Contains(path) && Submodules.GitDirectory(path) is null
            });
        }
        if (files.Count > 0)
        {
            // Listing is interactive: a stalled Git costs the ignore marks, never the listing.
            var result = await GitRepository.RunBoundedAsync(owner.Root, ["check-ignore", "-z", "--stdin"], new(ListingGitTimeout),
                cancellationToken, string.Join('\0', files.Select(file => owner.Inner(file.Path))) + "\0");
            if (result.Ok)
            {
                var ignored = result.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                files = files.Select(file => file with { GitIgnored = ignored.Contains(owner.Inner(file.Path)) }).ToList();
            }
        }
        return files.OrderByDescending(file => file.IsDirectory)
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The bound on a listing's ignore check; past it the entries are listed without ignore marks.</summary>
    internal static TimeSpan ListingGitTimeout { get; set; } = TimeSpan.FromSeconds(5);

    // `.tools` is a toolchain folder older checkouts kept. `.tereditor` is listed on purpose: its config is edited in Files.
    private static bool Hidden(string name) => name is ".git" or ".tools" || name.StartsWith(FileTransferPrefix, StringComparison.Ordinal);

    private static string? SingleChildDirectory(string directory)
    {
        try
        {
            var children = Directory.EnumerateFileSystemEntries(directory).Where(child => !Hidden(Path.GetFileName(child))).Take(2).ToArray();
            return children.Length == 1 && Directory.Exists(children[0]) && new FileInfo(children[0]).LinkTarget is null ? children[0] : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly HashSet<string> RasterMedia = ["image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp"];

    public async ValueTask<FileDocument> ReadFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        // A file language navigation led to outside the workspace: this workspace alone may read it, and nothing may save it.
        var dependency = state?.AllowsLanguageFile(currentRoot, relativePath) == true;
        var path = dependency ? relativePath : External(currentRoot, relativePath) ?? Resolve(currentRoot, relativePath);
        // Throws FileNotFoundException for a file that is gone: the one read failure clients act on, by marking the tab deleted.
        var length = new FileInfo(path).Length;
        if (Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" && length > FileLimits.PreviewBytes)
            throw new IOException($"Previews are limited to files under {FileLimits.PreviewBytes >> 20} MiB.");
        if (length > FileLimits.EditableBytes) throw new IOException($"Files over {FileLimits.EditableBytes >> 20} MiB cannot be opened.");
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        // The bytes decide what a file is, never its name. A byte-only file answers empty text plus metadata,
        // for the client to describe rather than fail on; a raster picture small enough to preview also carries its bytes.
        var info = ContentClassifier.Classify(bytes, relativePath);
        if (!info.IsText)
            return new(relativePath, "", RasterMedia.Contains(info.MediaType ?? "") && bytes.Length <= FileLimits.PreviewBytes ? bytes : null) { Info = info };
        // tereditor's generated agent instructions are shaped by section toggles only, never by editing the file.
        var generated = GeneratedInstructions.Owns(path);
        return new(relativePath, ContentInfo.Decode(bytes)) { Info = info, ReadOnly = dependency || generated, ReadOnlyNotice = generated ? GeneratedInstructions.Notice : null };
    }

    public async ValueTask<GitSnapshot> GetGitAsync(string comparisonBranch = "", CancellationToken cancellationToken = default, string scope = "all")
    {
        var currentRoot = root;
        var snapshot = await GitRepository.SnapshotAsync(currentRoot, comparisonBranch, cancellationToken, scope);
        if (snapshot.IsRepository) await SyncBranchAsync(currentRoot, snapshot.Branch, cancellationToken);
        return snapshot;
    }

    public async ValueTask<IReadOnlyList<GitCommit>> ListCommitsAsync(string comparisonBranch, CancellationToken cancellationToken = default)
        => await GitRepository.ListCommitsAsync(root, comparisonBranch, cancellationToken);

    public async ValueTask<GitCommit?> GetCommitAsync(string sha, CancellationToken cancellationToken = default)
        => await GitRepository.GetCommitAsync(root, sha, cancellationToken);

    public ValueTask<string> CreateProjectAsync(string parentPath, string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = NewFolderTarget(parentPath, name);
        Directory.CreateDirectory(target);
        return ValueTask.FromResult(target);
    }

    private static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(10);

    public async ValueTask<string> CloneProjectAsync(string url, string parentPath, string name, int? depth = null, CancellationToken cancellationToken = default)
    {
        var source = url.Trim();
        if (source.Length == 0 || source.StartsWith('-')) throw new ArgumentException($"Not a repository URL: {url}");
        if (depth is < 1) throw new ArgumentException($"Clone depth must be a whole number of commits, at least 1: {depth}");
        var target = NewFolderTarget(parentPath, name);
        string[] shallow = depth is { } commits ? ["--depth", commits.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [];
        var clone = await GitRepository.RunBoundedAsync(parentPath, ["clone", .. shallow, "--", source, target],
            new(CloneTimeout, Network: true), cancellationToken).ConfigureAwait(false);
        if (clone.Ok)
        {
            // The project opens now; its submodules follow, and one that fails is named by a notice there.
            SubmoduleCheckouts.StartNetwork(target, [], automatic: true);
            return target;
        }
        try { if (Directory.Exists(target)) Directory.Delete(target, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        throw new IOException(clone.Failure == GitRunFailure.Timeout ? "git clone did not finish within ten minutes."
            : clone.Err.Trim() is { Length: > 0 } reason ? reason : $"git clone failed: {source}");
    }

    // A new project folder: one plain name inside an existing parent, not already taken.
    private static string NewFolderTarget(string parentPath, string name)
    {
        var parent = Path.GetFullPath(parentPath);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException($"The parent folder does not exist: {parentPath}");
        var folder = name.Trim();
        if (folder.Length == 0 || folder is "." or ".." || folder.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ArgumentException($"Not a folder name: {name}");
        var target = Path.Combine(parent, folder);
        if (Path.Exists(target)) throw new IOException($"{target} already exists.");
        return target;
    }

    public async ValueTask<string> GetDiffAsync(string path, string scope, string comparisonBranch = "", CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        Resolve(currentRoot, path);
        if (scope is not ("untracked" or "staged" or "working" or "all" or "uncommitted" or "branch" or "commit" or "pinned")) throw new ArgumentException("Unknown diff scope.");
        var shown = path;
        var owner = await DiffOwnerAsync(currentRoot, path, scope, cancellationToken);
        if (scope != "commit" && (owner.Pointer is not null || IsRepository(currentRoot, path)) &&
            await SubmoduleChanges.DiffAsync(owner.Root, owner.Path, owner.IsInner ? Submodules.InnerScope(scope) : scope, comparisonBranch, cancellationToken) is { } moved)
            return SubmoduleChanges.Text(path, moved);
        if (owner.IsInner) scope = Submodules.InnerScope(scope);
        var project = currentRoot;
        (currentRoot, path) = (owner.Root, owner.Path);
        if (scope == "untracked") return await AddedDiffAsync(project, shown, cancellationToken);
        if (scope is "uncommitted" or "pinned" &&
            (await GitRepository.RunAsync(currentRoot, cancellationToken, "ls-files", "--others", "--exclude-standard", "-z", "--", path)).Length > 0)
            return await AddedDiffAsync(project, shown, cancellationToken);
        if (scope == "commit")
        {
            var commit = await GitRepository.CommitDiffArgumentsAsync(currentRoot, comparisonBranch, cancellationToken);
            commit.AddRange(["--no-ext-diff", "--no-color", "--unified=5", "--", path]);
            return await GitRepository.RunAsync(currentRoot, cancellationToken, commit.ToArray());
        }
        var args = new List<string> { "diff", "--no-ext-diff", "--no-color", "--unified=5" };
        // The names in the diff stay those of the project.
        if (owner.IsInner) args.AddRange([$"--src-prefix=a/{owner.Prefix}/", $"--dst-prefix=b/{owner.Prefix}/"]);
        if (scope == "staged") args.Add("--cached");
        else if (scope == "uncommitted") args.Add("HEAD");
        else if (scope == "pinned") args.Add(await GitRepository.PinnedCommitAsync(currentRoot, comparisonBranch, cancellationToken));
        else if (scope == "all")
        {
            args.Add(await GitRepository.TryRunAsync(currentRoot, cancellationToken, "rev-parse", "--verify", "--quiet", "HEAD") is null ? "--cached" : "HEAD");
        }
        else if (scope == "branch")
        {
            var baseline = await GitRepository.ComparisonBaseAsync(currentRoot, comparisonBranch, cancellationToken);
            if ((await GitRepository.RunAsync(currentRoot, cancellationToken, "ls-files", "--others", "--exclude-standard", "-z", "--", path)).Length > 0)
                return await AddedDiffAsync(project, shown, cancellationToken);
            args.Add(baseline);
        }
        args.Add("--"); args.Add(path);
        return await GitRepository.RunAsync(currentRoot, cancellationToken, args.ToArray());
    }

    /// <summary>The repository whose Git answers for a changed path. A commit's files are the project's own, whatever is a submodule today.</summary>
    private static ValueTask<Submodules.Owned> DiffOwnerAsync(string currentRoot, string path, string scope, CancellationToken cancellationToken) =>
        scope == "commit" ? ValueTask.FromResult(new Submodules.Owned(currentRoot, path, "", null)) : Submodules.OwnerAsync(currentRoot, path, cancellationToken);

    private static bool IsRepository(string currentRoot, string path) => path.Length > 0 && Submodules.Folder(currentRoot, path) is { } folder && Directory.Exists(folder) && Submodules.GitDirectory(folder) is not null;

    private static async Task<string> AddedDiffAsync(string currentRoot, string path, CancellationToken cancellationToken)
    {
        var bytes = await ReadWorkingBytesAsync(currentRoot, path, cancellationToken);
        return ContentClassifier.Classify(bytes, path).IsText
            ? AddedDiff(path, ContentInfo.Decode(bytes))
            : $"diff --git a/{path} b/{path}\nnew file mode 100644\nBinary files /dev/null and b/{path} differ\n";
    }

    private static async Task<byte[]> ReadWorkingBytesAsync(string currentRoot, string path, CancellationToken cancellationToken)
    {
        var full = Resolve(currentRoot, path);
        if (new FileInfo(full).Length > FileLimits.EditableBytes) throw new IOException($"Files over {FileLimits.EditableBytes >> 20} MiB cannot be opened.");
        return await File.ReadAllBytesAsync(full, cancellationToken);
    }

    /// <summary>Git's unified diff for a new file, which <c>git diff</c> cannot produce for untracked paths.</summary>
    private static string AddedDiff(string path, string text)
    {
        var diff = new StringBuilder($"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n");
        if (text.Length == 0) return diff.ToString();
        var lines = text.Split('\n');
        var count = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        diff.Append(count == 1 ? "@@ -0,0 +1 @@\n" : $"@@ -0,0 +1,{count} @@\n");
        for (var index = 0; index < count; index++) diff.Append('+').Append(lines[index]).Append('\n');
        if (!text.EndsWith('\n')) diff.Append("\\ No newline at end of file\n");
        return diff.ToString();
    }

    public async ValueTask<DiffSides> GetDiffSidesAsync(string path, string scope, string comparisonBranch = "", CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        Resolve(currentRoot, path);
        if (scope is not ("untracked" or "staged" or "working" or "all" or "uncommitted" or "branch" or "commit" or "pinned")) throw new ArgumentException("Unknown diff scope.");
        var (project, shown) = (currentRoot, path);
        var owner = await DiffOwnerAsync(currentRoot, path, scope, cancellationToken);
        if (owner.IsInner) scope = Submodules.InnerScope(scope);
        (currentRoot, path) = (owner.Root, owner.Path);
        async Task<DiffSides?> Pointer() => await SubmoduleChanges.DiffAsync(currentRoot, path, scope, comparisonBranch, cancellationToken) is { } moved
            ? new("", "") { Submodule = moved, OriginalInfo = ContentClassifier.Absent, ModifiedInfo = ContentClassifier.Absent } : null;
        if (scope != "commit" && (owner.Pointer is not null || IsRepository(project, shown)) && await Pointer() is { } pointer) return pointer;
        var range = await GitRepository.ResolveDiffRangeAsync(currentRoot, path, scope, comparisonBranch, cancellationToken);
        static (string Text, ContentMetadata Info) Side(byte[]? bytes, string path)
        {
            if (bytes is null) return ("", ContentClassifier.Absent);
            var info = ContentClassifier.Classify(bytes, path);
            return (info.IsText ? ContentInfo.Decode(bytes) : "", info);
        }
        async Task<(string Text, ContentMetadata Info)> Blob(string? revision) =>
            revision is null ? Side(null, path) : Side(await ReadBlobAsync(currentRoot, revision, path, cancellationToken), path);
        async Task<(string Text, ContentMetadata Info)> Working()
        {
            try { return Side(await ReadWorkingBytesAsync(project, shown, cancellationToken), path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return Side(null, path); }
        }
        (string Text, ContentMetadata Info) original, modified;
        try
        {
            original = await Blob(range.Original);
            modified = range.Modified is null ? await Working() : await Blob(range.Modified);
        }
        // One side is a submodule that is none today, which Git cannot read as a file.
        catch (IOException) when (!cancellationToken.IsCancellationRequested) { if (await Pointer() is { } former) return former; throw; }
        return new(original.Text, modified.Text)
        {
            OriginalHash = original.Info.Sha256,
            ModifiedHash = modified.Info.Sha256,
            OriginalCommit = range.Original is { Length: > 0 } commit ? commit : null,
            OriginalInfo = original.Info,
            ModifiedInfo = modified.Info,
            OriginalRevision = original.Info.Sha256 is null ? null : range.Original,
            ModifiedRevision = modified.Info.Sha256 is null ? null : range.Modified
        };
    }

    [GeneratedRegex("^[0-9a-f]{40}(?:[0-9a-f]{24})?$")]
    private static partial Regex ObjectId();

    public async ValueTask<ContentBytes> ReadContentBytesAsync(string path, string? revision, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        Resolve(currentRoot, path);
        // Only a full commit id never moves, so reading the same side again later returns the same bytes.
        if (revision is { Length: > 0 } && !ObjectId().IsMatch(revision)) throw new ArgumentException("A revision must be a full commit id.");
        byte[]? bytes;
        if (revision is null) bytes = await ReadWorkingBytesAsync(currentRoot, path, cancellationToken);
        else
        {
            // A diff's revision belongs to the repository that owns the file; a commit's diff names one of the project itself.
            var owner = await Submodules.OwnerAsync(currentRoot, path, cancellationToken);
            if (owner.IsInner && (revision.Length == 0 || (await GitRepository.ProbeAsync(owner.Root, cancellationToken, "cat-file", "-e", revision + "^{commit}")).Succeeded))
                (currentRoot, path) = (owner.Root, owner.Path);
            if (revision.Length > 0)
                try { await GitRepository.RunAsync(currentRoot, cancellationToken, "rev-parse", "--verify", "--quiet", "--end-of-options", revision + "^{commit}"); }
                catch (IOException) when (!cancellationToken.IsCancellationRequested) { throw new HostException(HostErrorCode.UnknownCommit, $"Unknown commit: {revision}"); }
            var size = long.Parse((await GitRepository.RunAsync(currentRoot, cancellationToken, "cat-file", "-s", revision + ":./" + path)).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            if (size > FileLimits.EditableBytes) throw new IOException($"Files over {FileLimits.EditableBytes >> 20} MiB cannot be opened.");
            bytes = await ReadBlobAsync(currentRoot, revision, path, cancellationToken) ?? throw new FileNotFoundException("The path is not in that revision.");
        }
        return new(bytes, ContentClassifier.Classify(bytes, path));
    }

    /// <summary>
    /// A blob's bytes at a revision (empty for the index), or null when the path is not in it. Only Git's two messages for an
    /// absent path mean null, so a broken read never looks like an added or deleted file; a tree, commit or submodule is an error.
    /// </summary>
    internal static async Task<byte[]?> ReadBlobAsync(string currentRoot, string revision, string path, CancellationToken cancellationToken)
    {
        try { return await GitRepository.RunBytesAsync(currentRoot, cancellationToken, "cat-file", "blob", revision + ":./" + path); }
        catch (IOException error) when (error.Message.Contains("does not exist", StringComparison.Ordinal) ||
            error.Message.Contains("exists on disk, but not in", StringComparison.Ordinal))
        { return null; }
    }

    public async ValueTask<GitSnapshot> ApplyGitActionAsync(GitAction action, CancellationToken cancellationToken = default)
    {
        using var ordered = await GitActionTurnAsync(cancellationToken);
        await mutations.WaitAsync(cancellationToken);
        try
        {
            var currentRoot = root;
            switch (action.Kind)
            {
                case "stage":
                    Resolve(currentRoot, action.Path);
                    var stage = await Submodules.OwnerAsync(currentRoot, action.Path, cancellationToken);
                    await GitRepository.RunAsync(stage.Root, cancellationToken, "add", "--", stage.Path);
                    break;
                case "unstage":
                    Resolve(currentRoot, action.Path);
                    var unstage = await Submodules.OwnerAsync(currentRoot, action.Path, cancellationToken);
                    try { await GitRepository.RunAsync(unstage.Root, cancellationToken, "rev-parse", "--verify", "HEAD"); }
                    catch (IOException)
                    {
                        await GitRepository.RunAsync(unstage.Root, cancellationToken, "rm", "--cached", "--", unstage.Path);
                        break;
                    }
                    await GitRepository.RunAsync(unstage.Root, cancellationToken, "restore", "--staged", "--", unstage.Path);
                    break;
                case "restore-submodule":
                    Resolve(currentRoot, action.Path);
                    await SubmoduleChanges.RestoreAsync(currentRoot, action.Path, cancellationToken);
                    break;
                case "create-worktree":
                    await CreateWorkspaceAsync(await MainWorktreeAsync(currentRoot, cancellationToken), "", action.BaseBranch, action.Path, action.Branch, currentRoot, cancellationToken);
                    break;
                case "remove-worktree" or "force-remove-worktree":
                    var snapshot = await GitRepository.SnapshotAsync(currentRoot, "", cancellationToken);
                    var target = snapshot.Worktrees.SingleOrDefault(tree => tree.Path == Path.GetFullPath(action.Path));
                    if (target is null || target.IsMain || target.IsLocked || target.Path == currentRoot)
                        throw new InvalidOperationException("The main, active, or locked worktree cannot be removed.");
                    if (registry.Current.Workspaces.Any(workspace => workspace.Path == target.Path && workspace.Kind == WorkspaceKinds.External))
                        throw new InvalidOperationException("An existing worktree stays on disk; remove it from tereditor instead.");
                    // Git deletes the checkout outside the registry gate, as a workspace removal does; only the record change is serialised.
                    await SubmoduleCheckouts.StopAsync(target.Path);
                    await WorktreeRemoval.RemoveAsync(currentRoot, target.Path, action.Kind == "force-remove-worktree", cancellationToken);
                    using (await registry.LockWorkspacesAsync(CancellationToken.None))
                        registry.ChangeWorkspaces(current => current.Where(workspace => workspace.Path != target.Path));
                    DropIndexes(target.Path);
                    break;
                case "delete-branch":
                    var local = (await GitRepository.RunAsync(currentRoot, cancellationToken, "for-each-ref", "--format=%(refname:short)", "refs/heads"))
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (!local.Contains(action.Branch)) throw new InvalidOperationException($"There is no local branch {action.Branch}.");
                    // The host refuses whatever any client offers: a checked-out branch is a live workspace or the project's own checkout.
                    var holders = GitRepository.ParseWorktrees(await GitRepository.RunAsync(currentRoot, cancellationToken, "worktree", "list", "--porcelain", "-z"));
                    if (holders.FirstOrDefault(tree => tree.Branch == action.Branch) is { } holder)
                        throw new InvalidOperationException(holder.IsMain
                            ? $"{action.Branch} is the branch currently checked out."
                            : $"{action.Branch} is checked out by the workspace at {holder.Path}.");
                    if ((await ListBranchesAsync(false, cancellationToken)).DefaultBranch == action.Branch)
                        throw new InvalidOperationException($"{action.Branch} is the project's default branch.");
                    await GitRepository.RunAsync(currentRoot, cancellationToken, "branch", "-D", action.Branch);
                    break;
                case "create-branch":
                    // Recreates a deleted branch at the commit it pointed at; an existing branch is never moved.
                    await GitRepository.RunAsync(currentRoot, cancellationToken, "branch", "--no-track", "--", action.Branch, action.BaseBranch);
                    break;
                case "fetch":
                    await GitRepository.RunAsync(currentRoot, cancellationToken, "fetch", "--all", "--quiet", "--no-prune");
                    break;
                default: throw new ArgumentException("Unknown git action.");
            }
            return await GitRepository.SnapshotAsync(currentRoot, "", cancellationToken);
        }
        finally { mutations.Release(); }
    }

    private static async Task<bool> HasConfigAsync(string currentRoot, string key, CancellationToken cancellationToken)
    {
        return (await GitRepository.TryRunAsync(currentRoot, cancellationToken, "config", key))?.Trim().Length > 0;
    }

    private static string Resolve(string currentRoot, string path) => Contain(currentRoot, path);

    // A session bound to a workspace whose folder is gone writes nothing: creating parents would bring the removed checkout back.
    private static string Existing(string currentRoot) => Directory.Exists(currentRoot) ? currentRoot
        : throw new DirectoryNotFoundException($"This workspace's folder no longer exists: {currentRoot}");

    private async ValueTask<IDisposable> GitActionTurnAsync(CancellationToken cancellationToken)
    {
        await gitActions.WaitAsync(cancellationToken);
        return new Turn(gitActions);
    }

    private sealed class Turn(SemaphoreSlim held) : IDisposable
    {
        public void Dispose() => held.Release();
    }
}