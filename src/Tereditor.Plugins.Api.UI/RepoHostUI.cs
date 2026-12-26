using Avalonia.Controls;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Api.UI;

/// <summary>
/// The branch's pull request in the provider-neutral model (W28): the open one first, else the newest in any state. <c>State</c> is
/// <c>open</c>, <c>merged</c> or <c>closed</c>; <c>Checks</c> is <c>passing</c>, <c>failing</c>, <c>pending</c> or <c>none</c>;
/// <c>Review</c> is <c>approved</c>, <c>changes-requested</c>, <c>required</c> or <c>none</c>; <c>Mergeability</c> is <c>clean</c>,
/// <c>blocked</c>, <c>behind</c>, <c>conflicting</c> or <c>unknown</c>; <c>MergeMethods</c> are <c>merge</c>, <c>squash</c> and
/// <c>rebase</c>. <c>Unpushed</c> and <c>Behind</c> are commits against the request's head, -1 when unknown.
/// </summary>
public sealed record RepoPullRequest(int Number, string Title, string Url, string State, bool Draft, string Checks, string Review, string Mergeability,
    IReadOnlyList<string> MergeMethods, bool SameRepository, int Unpushed, int Behind);

/// <summary>The branch's remote state as the host reported it (W28); <c>Provider</c> is the owning plugin's id, empty for a plain remote.</summary>
public sealed record RepoBranchStatus(string Branch, string Head, string Provider, bool Published, bool OnBase, int Ahead, int Behind, RepoPullRequest? Review)
{
    /// <summary>The git remote the branch belongs to, which every push, pull request and deletion uses, such as <c>origin</c>.</summary>
    public string Remote { get; init; } = "origin";
}

/// <summary>A mutation bound to the branch and commit the caller saw: <c>ready</c>, <c>merge</c>, <c>reopen</c> or <c>delete-remote</c>.</summary>
public sealed record RepoAction(string Kind, string Branch, string Head, string Method = "", bool DeleteBranch = false);

/// <summary>The outcome of a <see cref="RepoAction"/>: <c>done</c>, or null from the surface when it failed (the surface already told the user).</summary>
public sealed record RepoActionResult(string Outcome, string Message);

/// <summary>The title and description proposed for a new request.</summary>
public sealed record RepoPrDraft(string Title, string Body);

/// <summary>The request a user composed.</summary>
public sealed record RepoPrRequest(string Title, bool TitleEdited, string Body, bool Draft);

/// <summary>Action is created, updated, pushed, compare, authFailed or canceled (the user stopped before anything was pushed); Problem is missing or unauthenticated when the tool could not be used.</summary>
public sealed record RepoPrResult(string Action, string Url, int Number, int DirtyFiles, string Problem);

/// <summary>
/// What the workbench window gives a repo hosting contribution (W28): the branch status the window already follows, and
/// the host calls and window services its pull request UI needs. Everything runs on the UI thread; calls to the host
/// leave it. Git stays in the host: a mutation here is bound to the commit its status named.
/// </summary>
public interface IRepoHostSurface
{
    /// <summary>The window's latest branch status, <see langword="null"/> until the first one arrives or without a repository.</summary>
    RepoBranchStatus? Status { get; }

    /// <summary>Whether a branch mutation runs, so buttons disable.</summary>
    bool IsBusy { get; }

    /// <summary>Raised when <see cref="Status"/> or <see cref="IsBusy"/> changed.</summary>
    event Action? Changed;

    /// <summary>Whether the host is another computer (setup guidance then cannot name its operating system).</summary>
    bool IsRemote { get; }

    /// <summary>The window, the owner of dialogs.</summary>
    Window Owner { get; }

    /// <summary>Applies a mutation; tells the user on success or failure and refreshes the status. Null when it failed or was refused while busy.</summary>
    Task<RepoActionResult?> ApplyAsync(RepoAction action, string? failureTitle = null);

    /// <summary>The proposed title and description for a new request.</summary>
    Task<RepoPrDraft> PreviewAsync(CancellationToken cancellationToken);

    /// <summary>Pushes the branch and opens or updates its request.</summary>
    Task<RepoPrResult> OpenPrAsync(RepoPrRequest request, CancellationToken cancellationToken);

    /// <summary>Asks for a branch status; <paramref name="fresh"/> fetches the branch from its remote first.</summary>
    void RefreshStatus(bool fresh = true);

    /// <summary>Shows a toast; <paramref name="kind"/> is <c>info</c>, <c>success</c> or <c>error</c>.</summary>
    void Toast(string kind, string title, string message);

    /// <summary>Asks the user to confirm.</summary>
    Task<bool> ConfirmAsync(string title, string explanation, string confirmLabel, string automationName);

    /// <summary>Shows a notice.</summary>
    Task NoticeAsync(string title, string description);

    /// <summary>Copies text and tells the user to run it in a terminal.</summary>
    Task CopyCommandAsync(string command);

    /// <summary>Opens an https link outside the app.</summary>
    void OpenLink(string url);

    /// <summary>The remembered merge choice of this project, <c>method|delete</c> or <c>method|keep</c>; null for none.</summary>
    string? MergePreference { get; set; }
}

/// <summary>
/// A repo hosting provider's UI (W28): its pull request section in the Review panel. It exists only while the plugin is enabled,
/// hides itself while it has nothing to show and follows <see cref="IRepoHostSurface.Changed"/>, never doing I/O on the UI thread.
/// The branch's pull request is shown only there, never in the header's status area.
/// </summary>
/// <param name="ReviewSection">Creates the Review panel section for a window; a new control each time.</param>
public sealed record RepoHostUIRegistration(Func<IRepoHostSurface, Control> ReviewSection)
{
    /// <summary>
    /// Opens a link this provider's own host half gave out inside the app, for example a workflow run in its Actions tab: called with the
    /// workspace id and the link, it answers whether it opened it. A link it does not know answers false, and the caller opens the browser.
    /// </summary>
    public Func<string, string, ValueTask<bool>>? OpenLink { get; init; }

    /// <summary>
    /// The provider's part of the Forge pane (the workbench's one tool pane for every forge), or null for a provider that shows none. The pane
    /// asks every provider for the remotes it serves and shows the chosen one's content.
    /// </summary>
    public RepoHostForge? Forge { get; init; }
}

/// <summary>One remote a forge serves in the Forge pane: the git remote's name and the forge's name for the repository (owner/name).</summary>
public sealed record RepoHostForgeRemote(string Name, string Repo)
{
    /// <summary>The forge's short name for the pane, such as <c>GitHub</c>; the plugin's label when empty.</summary>
    public string Forge { get; init; } = "";

    /// <summary>The server the repository is on, as a host or the address its pages start with. Two remotes with one repository name on one server are one repository; empty when the forge has a single server.</summary>
    public string Host { get; init; } = "";

    /// <summary>The remote only pushes to this repository and fetches from another one.</summary>
    public bool PushOnly { get; init; }

    /// <summary>The submodule the remote belongs to, as its path below the workspace; empty for a remote of the project itself.</summary>
    public string Submodule { get; init; } = "";

    /// <summary>What names this remote in one text (<see cref="RepoHostRemoteId"/>): the pane hands it to <see cref="RepoHostForge.Create"/> and <see cref="RepoHostForge.Retarget"/>.</summary>
    public string Id => RepoHostRemoteId.Format(Submodule, Name);
}

/// <summary>
/// A provider's part of the Forge pane (W28). The workbench owns the pane: it routes the workspace's remotes through every provider's
/// <see cref="Remotes"/> (the host's H24 recognition decides which provider owns which remote), offers a choice when several remotes are served,
/// says so plainly when none is, and shows the chosen provider's <see cref="Create"/> content.
/// </summary>
/// <param name="Remotes">The remotes of a workspace and of its checked-out submodules this provider serves; called off the UI thread and canceled when the workspace changes.</param>
/// <param name="Create">Makes the pane content for a workspace id and a remote (<see cref="RepoHostForgeRemote.Id"/>); called on the UI thread, reads in-memory state only.</param>
public sealed record RepoHostForge(
    [property: PluginCrossing(PluginCrossing.Live)] Func<string, CancellationToken, ValueTask<IReadOnlyList<RepoHostForgeRemote>>> Remotes,
    Func<string, string, Control> Create)
{
    /// <summary>Points the content at another workspace or remote; false asks for a new control.</summary>
    [PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the control the factory returned; the plugin process passes its own control")]
    public Func<Control, string, string, bool>? Retarget { get; init; }

    /// <summary>Raised when the provider may serve other remotes than it last said (a sign-in changed), so the workbench asks again.</summary>
    public event Action? Changed;

    /// <summary>Raises <see cref="Changed"/>; call it on the UI thread.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Signing in from the pane, for a provider that serves a remote only once the user has a login for its server; null for none.</summary>
    public RepoHostForgeSignIn? SignIn { get; init; }
}

/// <summary>What a provider offers the Forge pane for servers without a login (W28).</summary>
/// <param name="Offers">The addresses of servers behind a workspace's remotes that no provider serves and that this one could sign in to; called off the UI thread, asks no server.</param>
/// <param name="Open">Opens the provider's sign-in form for an address; called on the UI thread by a click.</param>
/// <param name="Help">Makes the control that stands beside a problem <see cref="RepoHostForge.Remotes"/> gave for a workspace: a button that helps against it, or nothing visible; called on the UI thread.</param>
public sealed record RepoHostForgeSignIn(
    [property: PluginCrossing(PluginCrossing.Live)] Func<string, CancellationToken, ValueTask<IReadOnlyList<string>>> Offers,
    [property: PluginCrossing(PluginCrossing.Live)] Action<string> Open,
    [property: PluginCrossing(PluginCrossing.Live, IsolatedShape = "called with the workspace and the problem; the plugin process returns its own control")] Func<string, string, Control> Help);