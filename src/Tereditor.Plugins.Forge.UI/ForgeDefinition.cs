using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The forge's own words, so the shared screens speak as the forge does ("pull request" on one, "merge request" on another). Sentences are
/// built from these; a forge only names its things.
/// </summary>
public sealed record ForgeWords
{
    /// <summary>The forge's name, as in "Couldn't open …" or "The rest is on …".</summary>
    public required string Forge { get; init; }

    /// <summary>The change request list's title, such as "Pull requests".</summary>
    public required string Changes { get; init; }

    /// <summary>One change request in a sentence, lower case, such as "pull request".</summary>
    public required string Change { get; init; }

    /// <summary>The short form before a number in a tab title, such as "PR" in "PR #12".</summary>
    public required string ChangeShort { get; init; }

    /// <summary>The CI runs tab's name, such as "Actions" or "Pipelines".</summary>
    public required string Runs { get; init; }

    /// <summary>A group of runs, such as "workflow"; used only when the forge sends groups.</summary>
    public string RunGroup { get; init; } = "group";

    /// <summary>The runs list's title with no group chosen, such as "All workflows".</summary>
    public string AllRuns { get; init; } = "All runs";

    /// <summary>What a count of runs counts, such as "workflow runs".</summary>
    public string RunNoun { get; init; } = "runs";

    /// <summary>The tool the host runs for this forge, in a sentence, such as "the forge's command-line tool".</summary>
    public required string Tool { get; init; }
}

/// <summary>What the shared screens offer for this forge. A screen or button for a capability the forge does not declare is not shown.</summary>
public sealed record ForgeCapabilities
{
    /// <summary>The issue list and conversations.</summary>
    public bool Issues { get; init; } = true;

    /// <summary>The New issue form (the list's answer can still block it for one repository).</summary>
    public bool NewIssue { get; init; } = true;

    /// <summary>The change request list and conversations.</summary>
    public bool Changes { get; init; } = true;

    /// <summary>The CI runs list, run pages and job logs.</summary>
    public bool Runs { get; init; } = true;

    /// <summary>The comment box, and close and reopen, under a conversation.</summary>
    public bool Comments { get; init; } = true;

    /// <summary>Named groups of runs (workflows): the runs tab's sidebar and its New button.</summary>
    public bool RunGroups { get; init; }
}

/// <summary>A tab a forge adds for something other forges do not have (discussions or contributor statistics).</summary>
/// <param name="Id">The document id of the tab; also the prefix of its item ids (<c>discussion:N</c> for <c>discussions</c>).</param>
/// <param name="Label">The button's text in the Forge pane and the tab's title.</param>
/// <param name="Icon">A Kit icon name.</param>
public sealed record ForgeTab(string Id, string Label, string Icon)
{
    /// <summary>
    /// Builds the tab for a site, workspace and document id. Null shows the shared generic view (rows and Markdown cards from the forge's
    /// <c>view</c> method, kind = <see cref="Id"/>).
    /// </summary>
    public Func<IPluginUIContext, ForgeSite, string, string, Control>? Create { get; init; }

    /// <summary>The prefix of one item's id, such as <c>discussion</c>; empty when the tab has no item pages.</summary>
    public string ItemPrefix { get; init; } = "";

    /// <summary>What an item's tab title starts with before its id, such as "Discussion #".</summary>
    public string ItemTitle { get; init; } = "";

    /// <summary>Whether an item's page ends with the comment box (the forge's <c>post</c> takes <see cref="Id"/> as the kind).</summary>
    public bool ItemComments { get; init; }

    /// <summary>Whether the Forge pane shows a button for it; false for a tab another screen opens (such as a form).</summary>
    public bool InPane { get; init; } = true;
}

/// <summary>
/// One forge as the shared screens see it: its plugin's document scheme, its words, what it offers, its own tabs, and the few rules only the
/// forge knows (which links are its own pages, how a bare #N reads, how an avatar address is keyed). The forge's UI half builds one and hands it
/// to <see cref="ForgeUI.Register"/>.
/// </summary>
/// <param name="Scheme">The plugin's document scheme; every Forge tab of this forge is a document of it.</param>
/// <param name="DefaultWebHost">The host of the forge's web pages when a remote does not say; empty for a self-hosted forge, whose pages then open nowhere until its host half names the remote's host.</param>
public sealed record ForgeDefinition(string Scheme, string DefaultWebHost, ForgeWords Words)
{
    private readonly Func<string, Uri?> avatarKey = _ => null;

    public ForgeCapabilities Capabilities { get; init; } = new();

    /// <summary>How the forge signs in, for its accounts section and the Sign in buttons; null for a forge without it.</summary>
    public ForgeSignInOptions? SignIn { get; init; }

    /// <summary>The words of the runs search the tab turns into filters (<c>status:failure</c>); the rest is sent as free text.</summary>
    public IReadOnlyList<string> RunQualifiers { get; init; } = ["status"];

    /// <summary>The forge's own tabs, after the shared ones in the pane.</summary>
    public IReadOnlyList<ForgeTab> Tabs { get; init; } = [];

    /// <summary>
    /// Turns a link into a tab of this forge: given the link and the repository (owner/name), the document id (<c>issue:N</c>, <c>change:N</c>,
    /// <c>run:ID</c>, <c>runs</c> or one of the forge's own) and the tab title; null for a link that is not one of its pages.
    /// </summary>
    public Func<string, string, (string Id, string Title)?> ParseLink { get; init; } = (_, _) => null;

    /// <summary>The web page of issue <c>N</c> of a repository, which a bare #N in Markdown links to; empty leaves #N as text.</summary>
    public Func<string, int, string> IssueUrl { get; init; } = (_, _) => "";

    /// <summary>A web page of a repository: <c>issues</c>, <c>changes</c>, <c>new-issue</c> or <c>runs</c>; empty for none.</summary>
    public Func<string, string, string> PageUrl { get; init; } = (_, _) => "";

    /// <summary>
    /// Like <see cref="ParseLink"/>, for a forge whose pages live under a root that differs per server (a port or a path prefix): given the site
    /// as well. When set it is asked instead of <see cref="ParseLink"/>.
    /// </summary>
    public Func<ForgeSite, string, string, (string Id, string Title)?>? ParseSiteLink { get; init; }

    /// <summary>Like <see cref="IssueUrl"/>, given the site; asked instead of it when set.</summary>
    public Func<ForgeSite, string, int, string>? IssueSiteUrl { get; init; }

    /// <summary>Like <see cref="PageUrl"/>, given the site; asked instead of it when set.</summary>
    public Func<ForgeSite, string, string, string>? PageSiteUrl { get; init; }

    /// <summary>The chips of the issue and change request list headers, in order: a query qualifier and its label. <c>author</c>, <c>label</c> and
    /// <c>sort</c> take their options from the list and <see cref="SortOptions"/>; any other qualifier takes them from <see cref="ForgeList.Choices"/>.</summary>
    public IReadOnlyList<ForgeListChip> ListChips { get; init; } = [new("author", "Author"), new("label", "Label"), new("sort", "Sort")];

    /// <summary>The Sort chip's options: the label and the value of <c>sort:</c>.</summary>
    public IReadOnlyList<(string Label, string Value)> SortOptions { get; init; } =
        [("Newest", "created-desc"), ("Oldest", "created-asc"), ("Most commented", "comments-desc"), ("Least commented", "comments-asc"), ("Recently updated", "updated-desc"), ("Least recently updated", "updated-asc")];

    /// <summary>
    /// What an issue's or change request's page shows of the forge's own between the conversation and the comment box (such as editing, a merge
    /// box and the changed files); null for nothing. Called on the UI thread with the shown detail; it reads only what it is given and loads
    /// anything else itself, off the UI thread.
    /// </summary>
    public Func<ForgeChangeContext, Control?>? DetailExtras { get; init; }

    /// <summary>Like <see cref="DetailExtras"/>, but under the title and facts, above the conversation (such as a forge's own tabs of a change request).</summary>
    public Func<ForgeChangeContext, Control?>? DetailHeader { get; init; }

    /// <summary>The summary line of a change request (who wants to merge what into where), in the forge's own words and order; null keeps the shared one.</summary>
    public Func<ForgeDetail, ForgeChangeFacts, string>? ChangeLine { get; init; }

    /// <summary>The line under a list row's title (number, author, age), in the forge's own order; null keeps the shared one. The flag is true on the change request list.</summary>
    public Func<ForgeItem, bool, string>? RowMeta { get; init; }

    /// <summary>A button or other control at the right end of a list's search row (such as a New pull request button), by list kind; null for none.</summary>
    public Func<ForgeChangeContext, string, Control?>? ListAction { get; init; }

    /// <summary>The one form an avatar address is looked up in, or null for an address of a host the forge does not serve avatars from.</summary>
    public Func<string, Uri?> AvatarKey
    {
        get => avatarKey;
        init { avatarKey = value; ForgeAvatars.Accept(value); }
    }
}

/// <summary>One chip of a list header: the query qualifier it edits and its label.</summary>
public sealed record ForgeListChip(string Qualifier, string Label);

/// <summary>What a forge's own part of a shared screen gets: the plugin context, the site, the workspace, the shown change request (null on a list)
/// and a way to make the screen ask again.</summary>
public sealed record ForgeChangeContext(IPluginUIContext Context, ForgeSite Site, string Workspace, ForgeDetail? Detail, Action Refresh);

/// <summary>One forge serving one remote of a workspace: the definition, the remote (<see cref="ForgeRemote.Id"/>) and the web host its pages may open on.</summary>
public sealed record ForgeSite(ForgeDefinition Forge, string Remote, string WebHost)
{
    /// <summary>
    /// Where the forge's pages of this site start when that is more than https on <see cref="WebHost"/>: a scheme, host, port and path prefix such
    /// as <c>https://git.example.com:8443/code</c>. Empty means <c>https://</c> and the web host.
    /// </summary>
    public string Root { get; init; } = "";

    /// <summary>The remote only pushes to this repository and fetches from another forge, which then has tabs for the same remote.</summary>
    public bool PushOnly { get; init; }

    /// <summary>Which repository <see cref="Remote"/> means: the project's or a submodule's; null for a text that names none (a damaged document id).</summary>
    public RepoHostRemoteId? Repository => RepoHostRemoteId.Parse(Remote);

    /// <summary>The start of every page of this site, without a final slash.</summary>
    public string WebRoot => Root.Length > 0 ? Root.TrimEnd('/') : "https://" + WebHost;

    /// <summary>The repository part (owner/name) of a page address of this site, or the address's path when it is not under the root.</summary>
    public string RepoOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var path = uri.AbsolutePath.Trim('/');
        var prefix = Uri.TryCreate(WebRoot, UriKind.Absolute, out var root) ? root.AbsolutePath.Trim('/') : "";
        if (prefix.Length > 0 && path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) path = path[(prefix.Length + 1)..];
        var parts = path.Split('/');
        return parts.Length >= 2 ? parts[0] + "/" + parts[1] : path;
    }

    /// <summary>The forge's page of a repository by the shared page names (<see cref="ForgeDefinition.PageUrl"/>).</summary>
    public string PageUrl(string repo, string page) => Forge.PageSiteUrl is { } site ? site(this, repo, page) : Forge.PageUrl(repo, page);

    /// <summary>The page of issue N, which a bare #N links to (<see cref="ForgeDefinition.IssueUrl"/>).</summary>
    public string IssueUrl(string repo, int number) => Forge.IssueSiteUrl is { } site ? site(this, repo, number) : Forge.IssueUrl(repo, number);

    /// <summary>The tab a link of this site opens (<see cref="ForgeDefinition.ParseLink"/>), or null.</summary>
    public (string Id, string Title)? LinkTarget(string url, string repo) => Forge.ParseSiteLink is { } site ? site(this, url, repo) : Forge.ParseLink(url, repo);

    /// <summary>The site of the origin remote on the forge's default host.</summary>
    public static ForgeSite Origin(ForgeDefinition forge) => new(forge, "", forge.DefaultWebHost);

    /// <summary>A key for state kept per forge, remote and workspace (drafts, open forms).</summary>
    public string Key(string workspace) => Forge.Scheme + "|" + Remote + "|" + workspace;

    /// <summary>
    /// Whether an address may open in the browser from this site: on the site's web host, without user info. Without a <see cref="Root"/> it
    /// must be https on the default port. With one it must have the root's scheme (https, or http for a server used that way), its port and
    /// its path, so an https site never opens a plain http page. This rule is for the browser only: nothing here sends a request or a token.
    /// </summary>
    public bool Allows(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0
            || !string.Equals(uri.Host, WebHost, StringComparison.OrdinalIgnoreCase)) return false;
        if (Root.Length == 0) return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort;
        if (!Uri.TryCreate(WebRoot, UriKind.Absolute, out var root) || (root.Scheme != Uri.UriSchemeHttps && root.Scheme != Uri.UriSchemeHttp)
            || uri.Scheme != root.Scheme || root.Port != uri.Port
            || !string.Equals(root.Host, uri.Host, StringComparison.OrdinalIgnoreCase)) return false;
        var prefix = root.AbsolutePath.TrimEnd('/');
        return prefix.Length == 0 || uri.AbsolutePath.Equals(prefix, StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The system browser, replaceable by checks.</summary>
    internal static Action<string> Launch { get; set; } = url =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    };

    /// <summary>Opens an address in the system browser, off the UI thread, when <see cref="Allows"/> says so; any other address is ignored.</summary>
    public void Open(string url)
    {
        if (!Allows(url)) return;
        _ = Task.Run(() => Launch(url));
    }

    /// <summary>The document id of a shared or own tab on this site: the id itself for the project's origin, else <c>id@remote</c>, for a submodule <c>id@path:remote</c>.</summary>
    public string DocumentId(string id) => Remote.Length == 0 || Remote == "origin" ? id : id + "@" + Remote;

    /// <summary>Splits a document id into the tab id and the remote (empty for origin).</summary>
    public static (string Id, string Remote) Parse(string documentId)
    {
        var at = documentId.LastIndexOf('@');
        return at > 0 ? (documentId[..at], documentId[(at + 1)..]) : (documentId, "");
    }
}