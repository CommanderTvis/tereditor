using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Forge;

// The provider-neutral contract of the Forge pane. A forge plugin declares the methods of ForgeMethods in its own
// plugin contract and answers them in its host half; the shared screens of Tereditor.Plugins.Forge.UI call them. Nothing here names a forge.
// Content from a forge travels as Markdown or plain text: no field carries HTML or a control.

/// <summary>The settings every forge plugin keeps: how often an open tab refreshes, and whether answers are saved locally.</summary>
public sealed record ForgeSettings
{
    /// <summary>Seconds between refreshes of an open forge tab; 15 to 600.</summary>
    public int PollSeconds { get; set; } = 60;

    /// <summary>Keep a local copy of the forge's answers so a tab opens with the last data at once.</summary>
    public bool KeepCache { get; set; } = true;
}

/// <summary>A labeled link to a page of the forge.</summary>
public sealed record ForgeLink(string Label, string Url);

/// <summary>Asks which git remotes of a workspace this forge serves.</summary>
public sealed record ForgeRemotesParams(string WorkspaceId);

/// <summary>
/// One git remote the host routed to this forge (H24 recognition). Repo is the forge's name for the repository (owner/name), WebHost the host
/// its web pages live on, read from the remote's URL by the host half. Shared screens open web pages only on WebHost.
/// </summary>
public sealed record ForgeRemote(string Name, string Repo, string WebHost)
{
    /// <summary>Where the forge's pages start when that is more than https on WebHost (a port or a path prefix), such as
    /// <c>https://git.example.com:8443/code</c>; empty otherwise.</summary>
    public string WebRoot { get; init; } = "";

    /// <summary>The remote only pushes to this forge (a <c>pushurl</c> or a second URL) and fetches from another one.</summary>
    public bool PushOnly { get; init; }

    /// <summary>The submodule the remote belongs to, as its path below the workspace; empty for a remote of the project itself.</summary>
    public string Submodule { get; init; } = "";

    /// <summary>What every request's <c>Remote</c> and a document id carry for this repository (<see cref="RepoHostRemoteId"/>).</summary>
    [JsonIgnore]
    public string Id => RepoHostRemoteId.Format(Submodule, Name);
}

/// <summary>The remotes this forge serves, in git's order: the project's own first, then those of its checked-out submodules.
/// An empty list means none is this forge's, so a host half that cannot know (an unreadable login list) throws a plain reason instead.</summary>
public sealed record ForgeRemotes(IReadOnlyList<ForgeRemote> Remotes);

/// <summary>The forge may serve other remotes than it last said: its sign-ins changed.</summary>
public sealed record ForgeRemotesChanged;

/// <summary>Set on an answer that came from the local copy. Refreshing: the forge is being asked now. Reason: why the forge could not be reached (the copy is all there is).</summary>
public sealed record ForgeCacheNote(bool Refreshing, string FetchedAt, string? Reason = null);

public sealed record ForgeSignInQuery;

/// <summary>Whether the forge's tool is signed in on the host, with the line to show.</summary>
public sealed record ForgeSignIn(bool Connected, string Detail);

/// <summary>One label with the forge's own color as six hex digits (no #).</summary>
public sealed record ForgeLabel(string Name, string Color)
{
    /// <summary>The label is scoped (<c>scope/name</c>, one per scope on an item), which the chip draws as two parts.</summary>
    public bool Exclusive { get; init; }

    /// <summary>The label's description, shown as its tooltip; empty for none.</summary>
    public string Description { get; init; } = "";
}

/// <summary>A person with the address of their avatar image (http or https; may be empty).</summary>
public sealed record ForgePerson(string Login, string AvatarUrl)
{
    /// <summary>The display name, empty when the account has none or the answer does not carry it.</summary>
    public string Name { get; init; } = "";
}

/// <summary>One row of an issue or change request list. State is open, closed or merged; Checks is passing, failing, pending or none.</summary>
public sealed record ForgeItem(int Number, string Title, string State, bool Draft, string Author, IReadOnlyList<ForgeLabel> Labels, int Comments,
    string CreatedAt, string UpdatedAt, string? ClosedAt, string Url, string Checks, string Review)
{
    /// <summary>Who the item is assigned to.</summary>
    public IReadOnlyList<ForgePerson> Assignees { get; set; } = [];

    /// <summary>The author with their picture and name; null when the account is gone.</summary>
    public ForgePerson? AuthorPerson { get; set; }

    /// <summary>The milestone's title, empty for none (forges that show it in the row send it).</summary>
    public string Milestone { get; init; } = "";
}

/// <summary>Kind is issues or changes. Remote names the git remote (origin when empty). Query is the shared query text (<see cref="ForgeQuery"/>) without the repository and kind qualifiers. Revision is what the caller holds; the host answers Unchanged when it still matches.</summary>
public sealed record ForgeListParams(string WorkspaceId, string Kind, string Query, int Limit = 25, string? Revision = null)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

public sealed record ForgeList(bool Unchanged, string Revision, string Repo, IReadOnlyList<ForgeItem> Items, int Open, int Closed, bool HasMore, string? Problem = null)
{
    /// <summary>The repository's labels, for the Label filter.</summary>
    public IReadOnlyList<ForgeLabel> RepoLabels { get; set; } = [];

    /// <summary>Why this repository cannot take a new issue (issues turned off, archived), in plain words; null when it can. Only the issue list asks.</summary>
    public string? NewIssueBlocked { get; init; }

    /// <summary>Whether the signed-in account has push access, so Forge applies labels and assignees on a new issue (it drops them silently otherwise). The form offers them only then.</summary>
    public bool NewIssueExtras { get; init; }

    /// <summary>Not null when this answer is the saved copy.</summary>
    public ForgeCacheNote? Cached { get; init; }

    /// <summary>Options of the forge's own list chips (such as milestones or assignees), by qualifier in <see cref="ForgeFilter.Key"/>.</summary>
    public IReadOnlyList<ForgeFilter> Choices { get; init; } = [];
}

/// <summary>One filter chip a view offers; Value is what is chosen now ("" for none).</summary>
public sealed record ForgeFilter(string Key, string Label, IReadOnlyList<string> Options, string Value = "")
{
    /// <summary>The options that are people, matched to them by login (the Actor filter).</summary>
    public IReadOnlyList<ForgePerson> People { get; set; } = [];
}

public sealed record ForgeFilterValue(string Key, string Value);

/// <summary>One row of a generic view. State: open, closed, merged, success, failure, cancelled, skipped, running, queued, answered, none.</summary>
public sealed record ForgeRow(string Id, string Title, string State, string Meta, IReadOnlyList<ForgeLabel> Chips, string Right, string Url, string At = "", int Indent = 0)
{
    /// <summary>Who the row is by (a discussion's author, who deployed).</summary>
    public ForgePerson? Person { get; set; }
}

/// <summary>A Markdown card: a release, a discussion post or a reply.</summary>
public sealed record ForgeCard(string Title, string Author, string At, string Note, string Body, string Badge = "", string Url = "")
{
    /// <summary>The comment's numeric id, when it is one; lets a comment posted from here be told apart from the one a refresh brings back.</summary>
    public string Id { get; set; } = "";
    /// <summary>The author's avatar address.</summary>
    public string AvatarUrl { get; set; } = "";
}

/// <summary>Kind: runs or a kind of the forge's own (discussions, releases). Id is empty for the list, else the run id or the item's number. Remote names the git remote (origin when empty).</summary>
public sealed record ForgeViewParams(string WorkspaceId, string Kind, string Id, IReadOnlyList<ForgeFilterValue> Filters, int Limit = 30, string? Revision = null)
{
    /// <summary>The 1-based page of Limit rows to read; a list view answers only that page.</summary>
    public int Page { get; set; } = 1;

    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>One named group of runs a forge has (a workflow); forges without groups send none. State is active or a disabled kind; Path is its file in the repository, empty when it has none.</summary>
public sealed record ForgeRunGroup(string Id, string Name, string Path, string State);

/// <summary>One run of the CI runs list; light strings and numbers only. State as in <see cref="ForgeRow"/>. Started is ISO, Duration is ready text.</summary>
public sealed record ForgeRun(string Id, string Title, string State, string Group, string GroupId, string GroupPath, int Number, string Event, string Actor, string Sha,
    string Branch, string Started, string Duration, string Url)
{
    /// <summary>What started the run in shared words: <c>push</c>, <c>manual</c>, <c>schedule</c>, <c>change</c> (a change request), or empty for anything else (then <see cref="Event"/> is shown).</summary>
    public string Trigger { get; init; } = "";

    /// <summary>The actor's profile page, empty for none.</summary>
    public string ActorUrl { get; init; } = "";

    /// <summary>The page of the commit the run built, empty for none.</summary>
    public string CommitUrl { get; init; } = "";

    /// <summary>The page of the file that defines the run, empty for none.</summary>
    public string FileUrl { get; init; } = "";
}

public sealed record ForgeView(bool Unchanged, string Revision, string Title, string Subtitle, string State, IReadOnlyList<ForgeRow> Rows, IReadOnlyList<ForgeCard> Cards,
    IReadOnlyList<ForgeFilter> Filters, bool HasMore, string Summary = "", string? Problem = null)
{
    /// <summary>Not null when this answer is the saved copy.</summary>
    public ForgeCacheNote? Cached { get; init; }

    /// <summary>The runs of the asked page (Actions list only; Rows stays empty there).</summary>
    public IReadOnlyList<ForgeRun> Runs { get; set; } = [];

    /// <summary>The repository's run groups (runs list, first page only); empty for a forge without them.</summary>
    public IReadOnlyList<ForgeRunGroup> Groups { get; set; } = [];

    /// <summary>Pages of the forge about its runs (such as a page of caches or runners), shown under Management; empty for none.</summary>
    public IReadOnlyList<ForgeLink> Links { get; set; } = [];

    /// <summary>The forge's page to add a run group (such as a page to add a workflow); empty for none.</summary>
    public string NewGroupUrl { get; set; } = "";

    /// <summary>The repository's web address.</summary>
    public string RepoUrl { get; set; } = "";

    /// <summary>All runs that match, as Forge counts them.</summary>
    public int Total { get; init; }

    /// <summary>When the run was triggered (one run's page only), ISO; the page words it for the reader's time zone.</summary>
    public string Triggered { get; set; } = "";

    /// <summary>Who triggered the run (one run's page only).</summary>
    public ForgePerson? Actor { get; set; }

    /// <summary>The signed-in account, shown by the comment box (one discussion's page only).</summary>
    public ForgePerson? Viewer { get; set; }
}

public sealed record ForgeReviewComment(string Path, string Body);

/// <summary>One timeline entry. Kind: comment, review, commit, commit-ref (a commit that references this item: Detail is its headline, Body the rest of its message, Ref its short id, Url its page), labeled, unlabeled, closed, reopened, merged, assigned, unassigned, renamed, milestoned, demilestoned, referenced, connected, disconnected, duplicate, locked, unlocked, pinned, unpinned, transferred, review-requested, ready, draft, force-pushed, branch-deleted, or note (an event of the forge's own, Detail is its plain sentence without the actor).</summary>
public sealed record ForgeEvent(string Kind, string Author, string At, string Body, string Detail, string Color = "", IReadOnlyList<ForgeReviewComment>? Comments = null)
{
    /// <summary>The comment's numeric id (comments only).</summary>
    public string Id { get; set; } = "";
    /// <summary>The forge's page of the commit (commit-ref only).</summary>
    public string Url { get; set; } = "";
    /// <summary>The short commit id, with the repository when it is another one (commit-ref only).</summary>
    public string Ref { get; set; } = "";
    /// <summary>The full commit id (commit-ref only).</summary>
    public string Sha { get; set; } = "";
    /// <summary>"verified" or "unverified" by Forge's check of the commit's signature, empty when it is unsigned or unknown (commit-ref only).</summary>
    public string Signature { get; set; } = "";
    /// <summary>The avatar address of the actor or author.</summary>
    public string AvatarUrl { get; set; } = "";
}

/// <summary>Action: comment, close or reopen (the last two take an optional comment first). Kind is issues, changes or a kind of the forge's own (a discussion).</summary>
public sealed record ForgePostParams(string WorkspaceId, string Kind, int Number, string Action, string Body)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Ok is false when nothing was posted; Problem is the forge's own text plus the fix for a missing permission. Event is the new comment, when one was made.</summary>
public sealed record ForgePostResult(bool Ok, string? Problem, ForgeEvent? Event = null, string? State = null);

/// <summary>A new issue: a title and a description (Markdown, may be empty). Sent only by a click on Create.</summary>
public sealed record ForgeCreateIssueParams(string WorkspaceId, string Title, string Body, IReadOnlyList<string>? Labels = null, IReadOnlyList<string>? Assignees = null)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Ok is false when no issue was made; Problem is Forge's own text. Item is the new issue, as a list row.</summary>
public sealed record ForgeCreateIssueResult(bool Ok, string? Problem, ForgeItem? Item = null)
{
    /// <summary>What was asked for and not applied (labels or assignees Forge dropped, or that the host did not send); null when everything was.</summary>
    public string? Note { get; init; }
}

/// <summary>Asks who can be assigned to an issue of this workspace's repository.</summary>
public sealed record ForgeAssigneesParams(string WorkspaceId)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>The first 100 people the forge lists as assignable; Problem is set when it could not say.</summary>
public sealed record ForgeAssignees(IReadOnlyList<ForgePerson> People, string? Problem = null);

public sealed record ForgeLogParams(string WorkspaceId, string JobId)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>One log line. Text keeps its color codes (the view parses them per visible line). Header: it opens a collapsible group; Grouped: it sits inside one; Error: the forge marked it as an error.</summary>
public sealed record ForgeLogLine(string Time, string Text)
{
    public bool Header { get; init; }

    public bool Grouped { get; init; }

    public bool Error { get; init; }
}

/// <summary>The log lines of one step of a job (Number 0 and an empty name when the steps are unknown); Cut counts the lines left out of its start.</summary>
public sealed record ForgeLogStep(int Number, string Name, IReadOnlyList<ForgeLogLine> Lines, bool HasError, int Cut);

/// <summary>One job's log split into its steps; Cut counts the lines left out to keep it bounded; Url is the job's page.</summary>
public sealed record ForgeLog(IReadOnlyList<ForgeLogStep> Steps, int Cut, string Url, string? Problem = null, bool InProgress = false);

/// <summary>Draft comment text per tab, kept in memory so a refresh or a rebuilt view never loses what was typed.</summary>
public static class ForgeDrafts
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Texts = new();

    public static string Get(string key) => Texts.GetValueOrDefault(key, "");

    public static void Set(string key, string text)
    {
        if (text.Length == 0) Texts.TryRemove(key, out _); else Texts[key] = text;
    }
}

/// <summary>Comments posted from the app and not yet seen in a refresh: shown at once, dropped when the refresh returns them.</summary>
public static class ForgePending
{
    public static IReadOnlyList<ForgeEvent> Remaining(IReadOnlyList<ForgeEvent> pending, IReadOnlyList<ForgeEvent> timeline) =>
        [.. pending.Where(item => item.Id.Length == 0 || !timeline.Any(seen => seen.Kind == "comment" && seen.Id == item.Id))];

    public static IReadOnlyList<ForgeCard> Remaining(IReadOnlyList<ForgeCard> pending, IReadOnlyList<ForgeCard> cards) =>
        [.. pending.Where(item => item.Id.Length == 0 || !cards.Any(seen => seen.Id == item.Id))];
}

public sealed record ForgeCheck(string Name, string State);

/// <summary>Change request facts that an issue lacks.</summary>
public sealed record ForgeChangeFacts(string BaseRef, string HeadRef, int Additions, int Deletions, int ChangedFiles, string Review, string Mergeability,
    string Checks, IReadOnlyList<ForgeCheck> CheckRuns)
{
    /// <summary>The number of commits when the forge counts them; -1 means count the timeline's commit events.</summary>
    public int Commits { get; init; } = -1;
}

public sealed record ForgeDetailParams(string WorkspaceId, string Kind, int Number, string? Revision = null)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

public sealed record ForgeDetail(bool Unchanged, string Revision, string Repo, string Kind, int Number, string Title, string State, bool Draft, string Author,
    string CreatedAt, string Url, string Body, IReadOnlyList<ForgeLabel> Labels, IReadOnlyList<string> Assignees, string? Milestone,
    IReadOnlyList<ForgeEvent> Timeline, bool Truncated, ForgeChangeFacts? Change, string? Problem = null)
{
    /// <summary>Set when the header and body loaded but the timeline did not.</summary>
    public string? TimelineProblem { get; init; }
    /// <summary>The author's avatar address.</summary>
    public string AuthorAvatarUrl { get; set; } = "";

    /// <summary>The signed-in account, shown by the comment box.</summary>
    public ForgePerson? Viewer { get; set; }

    /// <summary>The assignees with their avatars (the same people as Assignees).</summary>
    public IReadOnlyList<ForgePerson> People { get; set; } = [];

    /// <summary>Not null when this answer is the saved copy.</summary>
    public ForgeCacheNote? Cached { get; init; }
}

public sealed record ForgeInfoParams(string WorkspaceId)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>What the Settings tab shows: the forge account, the repository, and how much the host remembers (revisions only, never content).</summary>
public sealed record ForgeInfo(bool SignedIn, string Account, string Repo, string Url, bool DiscussionsEnabled, int PollSeconds, int CachedRevisions, string? Problem = null);

/// <summary>Asks whether the workspace's clone holds a commit, named by its full id.</summary>
public sealed record ForgeCommitQuery(string WorkspaceId, string Sha)
{
    /// <summary>The git remote whose repository is meant (<see cref="ForgeRemote.Id"/>); empty means the project's <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

public sealed record ForgeCommitFound(bool Found);

/// <summary>Asks for the size of the local copy of Forge answers; Clear deletes it first.</summary>
public sealed record ForgeCacheQuery(bool Clear);

/// <summary>Bytes the local copy takes on disk, or the bytes freed when it was cleared.</summary>
public sealed record ForgeCacheSize(long Bytes);

/// <summary>Asks for one avatar image by the address the forge gave; the host half fetches only addresses its forge allows.</summary>
public sealed record ForgeAvatarQuery(string Url);

/// <summary>The image bytes (a small PNG, JPEG, GIF or WebP), or null when the address is not allowed or the image could not be fetched.</summary>
public sealed record ForgeAvatarData(byte[]? Bytes);


/// <summary>
/// The shared query text of issue and change request lists: <c>is:open</c> or <c>is:closed</c>, <c>author:LOGIN</c>, <c>label:"NAME"</c>,
/// <c>sort:FIELD-DIRECTION</c> and plain words. The list header edits these tokens; a forge's host half maps them onto its own search and
/// may accept more of its own syntax.
/// </summary>
public static class ForgeQuery
{
    public const string Open = "is:open";
    public const string Closed = "is:closed";
}

/// <summary>The methods a forge plugin answers for the shared screens. Each forge declares them in its own contract; the names are fixed.
/// A host half turns each request's workspace and Remote into a folder with <c>RepoHostFolderAsync</c> and runs its tool only in the folder and
/// with the remote name it returns, so a document id can never name another folder.</summary>
public static class ForgeMethods
{
    /// <summary>The issue list kind.</summary>
    public const string Issues = "issues";

    /// <summary>The change request list kind (pull requests or merge requests, in the forge's words).</summary>
    public const string Changes = "changes";

    /// <summary>The CI runs view kind.</summary>
    public const string Runs = "runs";

    /// <summary>The runs view's filter key for a run group (<see cref="ForgeRunGroup"/>).</summary>
    public const string GroupFilter = "group";

    /// <summary>The runs view's filter key for free text the forge matches itself.</summary>
    public const string SearchFilter = "q";

    public static readonly PluginMethod<ForgeRemotesParams, ForgeRemotes> Remotes = new("remotes");
    public static readonly PluginMethod<ForgeSignInQuery, ForgeSignIn> SignIn = new("signIn");
    public static readonly PluginMethod<ForgeListParams, ForgeList> List = new("list");
    public static readonly PluginMethod<ForgeDetailParams, ForgeDetail> Detail = new("detail");
    public static readonly PluginMethod<ForgeInfoParams, ForgeInfo> Info = new("info");
    public static readonly PluginMethod<ForgeViewParams, ForgeView> View = new("view");
    public static readonly PluginMethod<ForgePostParams, ForgePostResult> Post = new("post");
    public static readonly PluginMethod<ForgeCreateIssueParams, ForgeCreateIssueResult> CreateIssue = new("createIssue");
    public static readonly PluginMethod<ForgeAssigneesParams, ForgeAssignees> Assignees = new("assignees");
    public static readonly PluginMethod<ForgeLogParams, ForgeLog> Log = new("log");
    public static readonly PluginMethod<ForgeCacheQuery, ForgeCacheSize> Cache = new("cache");
    public static readonly PluginMethod<ForgeAvatarQuery, ForgeAvatarData> Avatar = new("avatar");
    public static readonly PluginMethod<ForgeCommitQuery, ForgeCommitFound> HasCommit = new("hasCommit");

    /// <summary>Every shared method, for a forge's <see cref="PluginContract"/>.</summary>
    public static IReadOnlyList<PluginMethodSpec> All { get; } = [Remotes, SignIn, List, Detail, Info, View, Post, CreateIssue, Assignees, Log, Cache, Avatar, HasCommit];

    /// <summary>Published by a forge's host half when it may serve other remotes than before, so the Forge pane asks again.</summary>
    public static readonly PluginChannel<ForgeRemotesChanged> RemotesChanged = PluginChannel<ForgeRemotesChanged>.Event("remotesChanged");

    /// <summary>Every shared channel, for a forge's <see cref="PluginContract"/>.</summary>
    public static IReadOnlyList<PluginChannelSpec> Channels { get; } = [RemotesChanged];

    /// <summary>The serializer of every shared type, for a forge's <see cref="PluginContract"/>.</summary>
    public static IJsonTypeInfoResolver Json => ForgeJson.Default;
}

[JsonSerializable(typeof(ForgeSettings))]
[JsonSerializable(typeof(ForgeRemotesParams))]
[JsonSerializable(typeof(ForgeRemotes))]
[JsonSerializable(typeof(ForgeRemotesChanged))]
[JsonSerializable(typeof(ForgeSignInQuery))]
[JsonSerializable(typeof(ForgeSignIn))]
[JsonSerializable(typeof(ForgeListParams))]
[JsonSerializable(typeof(ForgeList))]
[JsonSerializable(typeof(ForgePerson))]
[JsonSerializable(typeof(ForgeDetailParams))]
[JsonSerializable(typeof(ForgeDetail))]
[JsonSerializable(typeof(ForgeInfoParams))]
[JsonSerializable(typeof(ForgeInfo))]
[JsonSerializable(typeof(ForgeViewParams))]
[JsonSerializable(typeof(ForgeView))]
[JsonSerializable(typeof(ForgePostParams))]
[JsonSerializable(typeof(ForgePostResult))]
[JsonSerializable(typeof(ForgeCreateIssueParams))]
[JsonSerializable(typeof(ForgeCreateIssueResult))]
[JsonSerializable(typeof(ForgeAssigneesParams))]
[JsonSerializable(typeof(ForgeAssignees))]
[JsonSerializable(typeof(ForgeLogParams))]
[JsonSerializable(typeof(ForgeLog))]
[JsonSerializable(typeof(ForgeCacheQuery))]
[JsonSerializable(typeof(ForgeCacheSize))]
[JsonSerializable(typeof(ForgeAvatarQuery))]
[JsonSerializable(typeof(ForgeAvatarData))]
[JsonSerializable(typeof(ForgeCommitQuery))]
[JsonSerializable(typeof(ForgeCommitFound))]
public sealed partial class ForgeJson : JsonSerializerContext;