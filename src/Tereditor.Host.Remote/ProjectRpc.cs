using Tereditor.Host.Abstractions;
using Tereditor.Host.Protocol;

namespace Tereditor.Host.Remote;

public sealed partial class ProjectRpc(ProjectSessions sessions, IHostApplicationLifetime lifetime, RequestReplayCache replay) : IProjectRpc
{
    public async IAsyncEnumerable<WorkspaceFileChangesReply> WatchFilesAsync(ProjectRequest request, CallContext context = default)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        await using var changes = Host(context).WatchFilesAsync(watch.Token).GetAsyncEnumerator();
        while (true)
        {
            var next = false;
            try { next = await changes.MoveNextAsync(); }
            catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
            if (!next) yield break;
            yield return new() { Paths = changes.Current.Paths.ToList(), GitChanged = changes.Current.GitChanged, Rescan = changes.Current.Rescan, Submodules = SubmoduleMessages.Map(changes.Current.Submodules) };
        }
    }

    public ValueTask<WorkspaceReply> OpenProjectAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        var result = await sessions.Detached().OpenProjectAsync(request.Path, context.CancellationToken);
        return new WorkspaceReply { Name = result.Name, ProjectName = result.ProjectName, RootPath = result.RootPath, ProjectRoot = result.ProjectRoot };
    });

    public ValueTask<ProjectFilesReply> ListFilesAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        IReadOnlyList<ProjectFile> result;
        var started = DateTime.UtcNow;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { result = await Host(context).ListFilesAsync(request.Path, context.CancellationToken); }
        // A vanished folder is how a client learns to drop it from a cached tree.
        catch (DirectoryNotFoundException error) { throw new RpcException(new Status(StatusCode.NotFound, error.Message)); }
        finally
        {
            if (clock.Elapsed >= TimeSpan.FromSeconds(5))
                Console.Error.WriteLine($"Trace slow listing: start={started:O} total={clock.ElapsedMilliseconds}ms path='{request.Path}'");
        }
        return new ProjectFilesReply { Files = result.Select(file => new ProjectFileReply { Path = file.Path, Name = file.Name, IsDirectory = file.IsDirectory, GitIgnored = file.GitIgnored, IsSubmodule = file.IsSubmodule, NotCheckedOut = file.NotCheckedOut }).ToList() };
    });

    public ValueTask<DocumentReply> ReadFileAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        FileDocument result;
        try { result = await Host(context).ReadFileAsync(request.Path, context.CancellationToken); }
        // A missing file is the one read failure a client acts on: an open tab marks its file deleted on disk.
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new RpcException(new Status(StatusCode.NotFound, error.Message));
        }
        return new DocumentReply { Path = result.Path, Text = result.Text, ImageData = result.ImageData, Info = Info(result.Info), ReadOnly = result.ReadOnly, ReadOnlyNotice = result.ReadOnlyNotice };
    });

    public ValueTask<GitReply> GetGitAsync(ProjectRequest request, CallContext context = default)
        => Execute(async () => Map(await Host(context).GetGitAsync(request.Branch, context.CancellationToken, request.Scope.Length == 0 ? "all" : request.Scope)));

    public ValueTask<CommitsReply> ListCommitsAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new CommitsReply { Commits = (await Host(context).ListCommitsAsync(request.Branch, context.CancellationToken)).Select(Map).ToList() });

    public ValueTask<DocumentReply> CreateProjectAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new DocumentReply { Text = await Host(context).CreateProjectAsync(request.Path, request.Branch, context.CancellationToken) });

    public ValueTask<DocumentReply> CloneProjectAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new DocumentReply { Text = await Host(context).CloneProjectAsync(request.Url, request.Path, request.Branch, request.Depth > 0 ? request.Depth : null, context.CancellationToken) });

    public ValueTask<CommitLookupReply> GetCommitAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new CommitLookupReply { Commit = await Host(context).GetCommitAsync(request.Branch, context.CancellationToken) is { } commit ? Map(commit) : null });

    public ValueTask<SearchReply> SearchAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        var result = await Host(context).SearchAsync(request.Path, request.Scope, context.CancellationToken);
        return new SearchReply { Hits = result.Hits.Select(hit => new SearchHitReply { Path = hit.Path, Line = hit.Line, Text = hit.Text }).ToList(), Truncated = result.Truncated };
    });

    public ValueTask<SearchReply> FindFilesAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        var result = await Host(context).FindFilesAsync(request.Path, context.CancellationToken);
        return new SearchReply { Hits = result.Hits.Select(hit => new SearchHitReply { Path = hit.Path }).ToList(), Truncated = result.Truncated };
    });

    public ValueTask<DocumentReply> GetDiffAsync(ProjectRequest request, CallContext context = default)
        => Execute(async () => new DocumentReply { Path = request.Path, Text = await Host(context).GetDiffAsync(request.Path, request.Scope, request.Branch, context.CancellationToken) });

    public ValueTask<DiffSidesReply> GetDiffSidesAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        var sides = await Host(context).GetDiffSidesAsync(request.Path, request.Scope, request.Branch, context.CancellationToken);
        return new DiffSidesReply
        {
            Original = sides.Original,
            Modified = sides.Modified,
            OriginalHash = sides.OriginalHash,
            ModifiedHash = sides.ModifiedHash,
            OriginalCommit = sides.OriginalCommit,
            OriginalInfo = Info(sides.OriginalInfo),
            ModifiedInfo = Info(sides.ModifiedInfo),
            OriginalRevision = sides.OriginalRevision,
            ModifiedRevision = sides.ModifiedRevision,
            Submodule = SubmoduleMessages.Map(sides.Submodule, Map)
        };
    });

    private static ContentMetadataDto? Info(ContentMetadata? info) =>
        info is null ? null : new() { Sha256 = info.Sha256, ByteLength = info.ByteLength, IsText = info.IsText, MediaType = info.MediaType };

    public ValueTask<ContentReply> ReadContentBytesAsync(ContentRequest request, CallContext context = default) => Execute(async () =>
    {
        var content = await Host(context).ReadContentBytesAsync(request.Path, request.WorkingTree ? null : request.Revision, context.CancellationToken);
        return new ContentReply { Data = content.Data, Info = Info(content.Info)! };
    });

    public ValueTask<ChangeReceiptReply> RevertChangeAsync(RevertChangeRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        var target = request.IsRange
            ? new RevertTarget(new(request.OriginalStart, request.OriginalCount), new(request.ModifiedStart, request.ModifiedCount))
            : new RevertTarget();
        return Map(await host.RevertChangeAsync(request.Path, request.Scope, request.Branch, target,
            new(request.OriginalHash, request.ModifiedHash), token));
    });

    public ValueTask<ChangeReceiptReply> UndoChangeAsync(UndoChangeRequest request, CallContext context = default)
        => Replayed(context, request, async (host, token) => Map(await host.UndoChangeAsync(request.ReceiptId, request.ModifiedHash, token)));

    public ValueTask<GitReply> ApplyGitActionAsync(ProjectRequest request, CallContext context = default)
        => Replayed(context, request, async (host, token) => Map(await host.ApplyGitActionAsync(new(request.Action, request.Path, request.Branch, request.BaseBranch), token)));

    public ValueTask<SaveFileReply> ApplyFileActionAsync(FileActionRequest request, CallContext context = default) => Execute(async () =>
    {
        await Host(context).ApplyFileActionAsync(new(request.Kind, request.Path, request.To) { WorkspaceRoot = request.WorkspaceRoot }, context.CancellationToken);
        return new SaveFileReply();
    });

    public ValueTask<BranchesReply> ListBranchesAsync(BranchesRequest request, CallContext context = default) => Execute(async () =>
    {
        var result = await Host(context).ListBranchesAsync(request.FetchDefault, context.CancellationToken);
        return new BranchesReply
        {
            Local = result.Local.ToList(),
            Remote = result.Remote.Select(branch => new RemoteBranchReply { Remote = branch.Remote, Name = branch.Name }).ToList(),
            DefaultBase = result.DefaultBase,
            SuggestedPath = result.SuggestedPath,
            SuggestedBranch = result.SuggestedBranch,
            Current = result.Current,
            Tips = result.Tips.Select(tip => new BranchTipReply { Name = tip.Key, Sha = tip.Value.Sha, Unmerged = tip.Value.Unmerged }).ToList()
        };
    });

    public ValueTask<DiffStatsReply> GetDiffStatsAsync(DiffStatsRequest request, CallContext context = default) => Execute(async () =>
    {
        var stats = await Host(context).GetDiffStatsAsync(request.WorkspacePath, context.CancellationToken) ?? new(0, 0);
        return new DiffStatsReply { Added = stats.Added, Removed = stats.Removed };
    });

    public ValueTask<TereditorDirectoryReply> GetTereditorDirectoryAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        Map(await Host(context).GetTereditorDirectoryAsync(context.CancellationToken)));

    public ValueTask<TereditorDirectoryReply> ExcludeTereditorDirectoryAsync(ProjectRequest request, CallContext context = default)
        => Replayed(context, request, async (host, token) => Map(await host.ExcludeTereditorDirectoryAsync(token)));

    private static TereditorDirectoryReply Map(TereditorDirectoryStatus status) =>
        new() { Exists = status.Exists, Tracked = status.Tracked, Ignored = status.Ignored, Written = status.Written, Detail = status.Detail };

    public ValueTask<BranchStatusReply> GetBranchStatusAsync(BranchStatusRequest request, CallContext context = default) => Execute(async () =>
        await Host(context).GetBranchStatusAsync(request.Fresh, context.CancellationToken) is not { } status ? new BranchStatusReply() : new BranchStatusReply
        {
            Found = true,
            Branch = status.Branch,
            HasOrigin = status.HasOrigin,
            Provider = status.Provider,
            Published = status.Published,
            Ahead = status.Ahead,
            Behind = status.Behind,
            AheadOfBase = status.AheadOfBase,
            OnBase = status.OnBase,
            BaseName = status.BaseName,
            Head = status.Head,
            Remote = status.Remote,
            Review = status.Review is { } review ? new PullRequestMessage
            {
                Number = review.Number,
                Title = review.Title,
                Url = review.Url,
                State = review.State,
                Draft = review.Draft,
                Checks = review.Checks,
                Review = review.Review,
                Mergeability = review.Mergeability,
                MergeMethods = [.. review.MergeMethods],
                SameRepository = review.SameRepository,
                Unpushed = review.Unpushed,
                Behind = review.Behind
            } : null
        });

    public ValueTask<BranchActionReply> ApplyBranchActionAsync(BranchActionRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        var result = await host.ApplyBranchActionAsync(new(request.Kind, request.Branch, request.Head, request.ConfirmBase, request.Method, request.DeleteBranch) { Remote = request.Remote, ConfirmSubmodules = request.ConfirmSubmodules }, token);
        return new BranchActionReply { Outcome = result.Outcome, Message = result.Message };
    });

    public ValueTask<PrDraftReply> PreviewPrAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
    {
        var draft = await Host(context).PreviewPrAsync(context.CancellationToken);
        return new PrDraftReply { Title = draft.Title, Body = draft.Body };
    });

    public ValueTask<PrReply> OpenPrAsync(OpenPrRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        var result = await host.OpenPrAsync(new(request.Title, request.TitleEdited, request.Body, request.Draft) { Remote = request.Remote, ConfirmSubmodules = request.ConfirmSubmodules }, token);
        return new PrReply { Action = result.Action, Url = result.Url, Number = result.Number, DirtyFiles = result.DirtyFiles, Problem = result.Problem };
    });

    public ValueTask<EditorsReply> ListEditorsAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new EditorsReply { Editors = (await Host(context).ListEditorsAsync(context.CancellationToken)).Select(editor => new EditorReply { Id = editor.Id, Label = editor.Label }).ToList() });

    public ValueTask<SaveFileReply> OpenInEditorAsync(OpenInEditorRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        await host.OpenInEditorAsync(request.EditorId, request.WorktreePath, token);
        return new SaveFileReply();
    });


    public ValueTask<WorkspaceCatalogReply> ListWorkspacesAsync(WorkspaceCatalogRequest request, CallContext context = default) => Execute(async () =>
    {
        var result = await Host(context).ListWorkspacesAsync(request.ProjectRoot, context.CancellationToken);
        return new WorkspaceCatalogReply
        {
            Workspaces = result.Workspaces.Select(WorkspaceMessages.Map).ToList(),
            Existing = result.Existing.Select(tree => new ExistingWorktreeMessage { Path = tree.Path, Branch = tree.Branch }).ToList()
        };
    });

    public ValueTask<WorkspaceActionReply> ApplyWorkspaceActionAsync(WorkspaceActionRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        var result = await host.ApplyWorkspaceActionAsync(new(request.Kind, request.ProjectRoot, request.Id, request.Path, request.Name, request.BaseBranch), token);
        return new WorkspaceActionReply { Workspace = result is null ? null : WorkspaceMessages.Map(result) };
    });

    public ValueTask<SubmodulesReply> ListSubmodulesAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        new SubmodulesReply { Submodules = (await Host(context).ListSubmodulesAsync(context.CancellationToken)).Select(SubmoduleMessages.Map).ToList() });

    public ValueTask<SaveFileReply> ApplySubmoduleActionAsync(SubmoduleActionRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        await host.ApplySubmoduleActionAsync(new(request.Kind, request.Paths), token);
        return new SaveFileReply();
    });

    public ValueTask<WorkspaceSizeReply> GetWorkspaceSizeAsync(ProjectRequest request, CallContext context = default) => Execute(async () =>
        await Host(context).GetWorkspaceSizeAsync(request.Path, context.CancellationToken) is { } bytes ? new WorkspaceSizeReply { Known = true, Bytes = bytes } : new WorkspaceSizeReply());

    public ValueTask<FileTransferReply> ImportFilesAsync(FileTransferUpload request, CallContext context = default) => Replayed(context, request, async (host, token) =>
        new FileTransferReply
        {
            Paths = (await host.ImportFilesAsync(new(request.WorkspaceRoot, request.Folder,
            request.Entries.Select(entry => new FileTransferEntry(entry.Path, entry.IsDirectory, entry.Data)).ToArray()), token)).ToList()
        });

    public ValueTask<DocumentReply> SavePromptImageAsync(PromptImageRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
        new DocumentReply { Path = await host.SavePromptImageAsync(request.Data, token) });

    public ValueTask<SaveFileReply> SaveFileAsync(SaveFileRequest request, CallContext context = default) => Replayed(context, request, async (host, token) =>
    {
        await host.SaveFileAsync(new(request.WorkspaceRoot, request.Path, request.OriginalText, request.Text, request.Overwrite), token);
        return new SaveFileReply();
    });

    private static GitReply Map(GitSnapshot result) => new()
    {
        IsRepository = result.IsRepository,
        Branch = result.Branch,
        Branches = result.Branches.ToList(),
        Commits = result.Commits.Select(Map).ToList(),
        Changes = result.Changes.Select(change => new ChangeReply { Path = change.Path, IndexStatus = change.IndexStatus, WorktreeStatus = change.WorktreeStatus, OriginalPath = change.OriginalPath, Added = change.Added, Removed = change.Removed, Submodule = change.Submodule, Pointer = SubmoduleMessages.Map(change.Pointer) }).ToList(),
        Submodules = result.Submodules.Select(SubmoduleMessages.Map).ToList(),
        Worktrees = result.Worktrees.Select(tree => new WorktreeReply { Path = tree.Path, Branch = tree.Branch, IsMain = tree.IsMain, IsLocked = tree.IsLocked }).ToList()
    };

    private static ChangeReceiptReply Map(ChangeReceipt receipt) => new()
    {
        Id = receipt.Id,
        Path = receipt.Path,
        Kind = receipt.Kind,
        At = receipt.At,
        Trashed = receipt.Trashed,
        BeforeHash = receipt.Before.Hash,
        BeforeLength = receipt.Before.ByteLength,
        BeforeMode = receipt.Before.Mode,
        AfterHash = receipt.After.Hash,
        AfterLength = receipt.After.ByteLength,
        AfterMode = receipt.After.Mode
    };

    private static CommitReply Map(GitCommit commit) => new()
    { Sha = commit.Sha, ShortSha = commit.ShortSha, Subject = commit.Subject, Author = commit.Author, CommittedAt = commit.CommittedAt };

    private IProjectServices Host(CallContext context) =>
        sessions.For(context.RequestHeaders?.GetValueBytes(ProjectHeaders.Root) is { } root ? System.Text.Encoding.UTF8.GetString(root) : null);

    /// <summary>A mutation: its workspace is resolved from the call, then it runs once per request id however often the client replays it.</summary>
    private ValueTask<T> Replayed<TRequest, T>(CallContext context, TRequest request, Func<IProjectServices, CancellationToken, Task<T>> action) where T : class
    {
        var host = Host(context);
        return replay.RunAsync(context, request, token => Execute(() => action(host, token)));
    }

    private static async ValueTask<T> Execute<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (ChangeException error)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, error.Message), new Metadata { { ProjectHeaders.ChangeCode, error.Code.ToString() } });
        }
        catch (HostException error) { throw HostErrors.ToRpc(error); }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, error.Message));
        }
    }
}