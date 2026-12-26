namespace Tereditor.Plugins.Api.Host;

/// <summary>
/// A pull request (or merge request) of a branch in the provider-neutral model (H24). A provider maps its forge's values
/// onto these; the host never sees the forge's own strings.
/// </summary>
/// <param name="Number">The request's number on its forge.</param>
/// <param name="Title">The request's title.</param>
/// <param name="Url">A plain https link; a provider drops the request when it has none.</param>
/// <param name="State"><c>open</c>, <c>merged</c> or <c>closed</c>.</param>
/// <param name="Draft">Whether the request is a draft.</param>
/// <param name="Checks"><c>passing</c>, <c>failing</c>, <c>pending</c> or <c>none</c>.</param>
/// <param name="Review"><c>approved</c>, <c>changes-requested</c>, <c>required</c> or <c>none</c>.</param>
/// <param name="Mergeability"><c>clean</c>, <c>blocked</c>, <c>behind</c>, <c>conflicting</c> or <c>unknown</c>: the forge's merge state, never approvals.</param>
/// <param name="MergeMethods">The subset of <c>merge</c>, <c>squash</c> and <c>rebase</c> the repository allows.</param>
/// <param name="SameRepository">False when the head is a fork's branch; the provider refuses actions on it.</param>
/// <param name="Unpushed">Local commits not on the request's head, -1 when unknown. The host fills it after the lookup.</param>
/// <param name="Behind">Commits on the request's head not local, -1 when unknown. The host fills it after the lookup.</param>
public sealed record PullRequest(int Number, string Title, string Url, string State, bool Draft, string Checks, string Review,
    string Mergeability, IReadOnlyList<string> MergeMethods, bool SameRepository, int Unpushed = -1, int Behind = -1);

/// <summary>The branch a provider call concerns; the host has already checked it and pushed it when the call needs that.</summary>
/// <param name="Directory">The workspace's checkout, the working directory for the provider's tools.</param>
/// <param name="RemoteUrl">The URL of the branch's remote that this provider recognized, as git reports it.</param>
/// <param name="Branch">The workspace's branch.</param>
/// <param name="BaseName">The review base branch's name on the remote, empty when unknown.</param>
public sealed record RepoHostBranch(string Directory, string RemoteUrl, string Branch, string BaseName)
{
    /// <summary>The git remote the branch belongs to, such as <c>origin</c>.</summary>
    public string Remote { get; init; } = "origin";

    /// <summary>The remote reaches this provider only when it pushes (<c>pushurl</c> or a second URL); it fetches from somewhere else, so a tool that looks at the fetch address finds another repository.</summary>
    public bool PushOnly { get; init; }
}

/// <summary>The text of a pull request a user composed.</summary>
/// <param name="Title">The title.</param>
/// <param name="TitleEdited">Whether the user changed the title; an update keeps the existing title otherwise.</param>
/// <param name="Body">The description.</param>
/// <param name="Draft">Whether a created request is a draft.</param>
public sealed record RepoHostRequest(string Title, bool TitleEdited, string Body, bool Draft);

/// <summary>
/// What a provider's create or update did: <c>Action</c> is <c>created</c>, <c>updated</c> or <c>failed</c> (the host then
/// shows the compare link), <c>Problem</c> is empty or
/// <c>missing</c> (the tool is not installed) or <c>unauthenticated</c>, which the host turns into the compare-link
/// outcome.
/// </summary>
public sealed record RepoHostOutcome(string Action, string Url, int Number, string Problem = "");

/// <summary>Whether the provider's tool is signed in, with a line to show.</summary>
public sealed record RepoHostSignIn(bool Connected, string Detail);

/// <summary>A tool run through <see cref="IPluginHostContext.RunToolAsync"/>.</summary>
/// <param name="ExitCode">The exit code.</param>
/// <param name="Output">Standard output, decoded as UTF-8.</param>
/// <param name="Error">Standard error.</param>
public sealed record RepoHostToolResult(int ExitCode, string Output, string Error);

/// <summary>
/// What a plugin contributes for the remotes it recognizes (H24). One provider owns a workspace's branch when it is the
/// first active one, by plugin id, whose <see cref="Recognizes"/> accepts the URL of the branch's remote. Methods run on pool
/// threads with the host's budgets (queries 8 seconds, mutations 5 minutes); one that throws or times out reads as no
/// review and is logged against its plugin. They never run git: pushes, fetches and ahead/behind stay in the host.
/// </summary>
public abstract class RepoHostProvider
{
    /// <summary>Whether this provider owns a remote with this URL.</summary>
    public abstract bool Recognizes(string remoteUrl);

    /// <summary>The tool's sign-in state for the Settings page.</summary>
    public abstract ValueTask<RepoHostSignIn> SignInAsync(CancellationToken cancellationToken);

    /// <summary>The branch's open request, else its newest in any state, else <see langword="null"/>.</summary>
    public abstract ValueTask<PullRequest?> FindAsync(RepoHostBranch branch, CancellationToken cancellationToken);

    /// <summary>Creates the branch's request, or updates the open one's description (and title when edited).</summary>
    public abstract ValueTask<RepoHostOutcome> CreateOrUpdateAsync(RepoHostBranch branch, RepoHostRequest request, CancellationToken cancellationToken);

    /// <summary>Marks the request ready for review.</summary>
    public abstract ValueTask ReadyAsync(RepoHostBranch branch, PullRequest request, CancellationToken cancellationToken);

    /// <summary>Reopens a closed request.</summary>
    public abstract ValueTask ReopenAsync(RepoHostBranch branch, PullRequest request, CancellationToken cancellationToken);

    /// <summary>Merges an open request with a method from <see cref="PullRequest.MergeMethods"/>, bound to the commit the caller saw.</summary>
    public abstract ValueTask MergeAsync(RepoHostBranch branch, PullRequest request, string method, string head, CancellationToken cancellationToken);

    /// <summary>A link that opens the forge's compose page for the branch, for when the tool cannot be used.</summary>
    public abstract string CompareUrl(RepoHostBranch branch, RepoHostRequest request);

    /// <summary>
    /// The checks of these commits (at most 50 per call), for the Git Graph. A commit with no checks is left out; a provider that
    /// cannot tell, or is rate limited, answers an empty list. The default knows nothing.
    /// </summary>
    public virtual ValueTask<IReadOnlyList<CommitChecks>> CommitChecksAsync(RepoHostBranch repository, IReadOnlyList<string> shas, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<CommitChecks>>([]);
}

/// <summary>One git remote of a checkout and the provider that owns it (H24).</summary>
/// <param name="Name">The remote's name, such as <c>origin</c>.</param>
/// <param name="Url">The remote's URL as git reports it.</param>
/// <param name="Provider">The owning provider's plugin id, empty when no active provider recognizes the URL.</param>
public sealed record RepoHostRemote(string Name, string Url, string Provider)
{
    /// <summary>The remote only pushes to this URL (<c>pushurl</c> or a second URL) and fetches from another one.</summary>
    public bool PushOnly { get; init; }

    /// <summary>The submodule the remote belongs to, as its path below the asked directory; empty for a remote of the directory's own repository.</summary>
    public string Submodule { get; init; } = "";

    /// <summary>The submodule's folder on disk; empty for a remote of the directory's own repository.</summary>
    public string Directory { get; init; } = "";
}

/// <summary>Where a remote named by a <see cref="RepoHostRemoteId"/> lives (H24): the checkout to run in and git's own name of the remote.</summary>
/// <param name="Directory">The project's folder, or the checked-out submodule's.</param>
/// <param name="Remote">The remote's name in that repository, as given.</param>
/// <param name="Submodule">The submodule's path below the project, empty for the project itself.</param>
public sealed record RepoHostFolder(string Directory, string Remote, string Submodule);

/// <summary>One commit's checks in the provider-neutral model, for the Git Graph.</summary>
/// <param name="Sha">The full commit id the checks belong to.</param>
/// <param name="State"><c>success</c>, <c>failure</c>, <c>pending</c> or <c>neutral</c> (cancelled, skipped or unknown); a commit without checks is left out.</param>
/// <param name="Passed">How many checks passed.</param>
/// <param name="Total">How many checks the commit has.</param>
/// <param name="Attention">Names of failing or running checks, as many as the provider read.</param>
/// <param name="Url">A plain https link to the commit's checks, empty for none.</param>
public sealed record CommitChecks(string Sha, string State, int Passed, int Total, IReadOnlyList<string> Attention, string Url = "");

/// <summary>One finished branch status, handed to <see cref="IPluginHostContext.OnBranchStatus"/> observers.</summary>
/// <param name="WorkspaceId">The workspace's id, empty when the host cannot name it.</param>
/// <param name="Directory">The workspace's checkout.</param>
/// <param name="Provider">The owning provider's plugin id, empty for a plain remote.</param>
/// <param name="Branch">The branch.</param>
/// <param name="Published">Whether the branch's remote has the branch.</param>
/// <param name="Ahead">Commits ahead of the remote's branch, -1 when unknown.</param>
/// <param name="Behind">Commits behind the remote's branch, -1 when unknown.</param>
/// <param name="Head">The commit HEAD names.</param>
/// <param name="Review">The owner's request, <see langword="null"/> for none.</param>
public sealed record BranchStatusEvent(string WorkspaceId, string Directory, string Provider, string Branch, bool Published, int Ahead, int Behind,
    string Head, PullRequest? Review)
{
    /// <summary>The git remote the branch belongs to, empty without one.</summary>
    public string Remote { get; init; } = "";
}