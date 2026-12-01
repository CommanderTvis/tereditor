using Avalonia.Controls;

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
}

/// <summary>
/// One forge as the shared screens see it: its plugin's document scheme, its words, what it offers, its own tabs, and the few rules only the
/// forge knows (which links are its own pages, how a bare #N reads, how an avatar address is keyed). The forge's UI half builds one and hands it
/// to <see cref="ForgeUI.Register"/>.
/// </summary>
/// <param name="Scheme">The plugin's document scheme; every Forge tab of this forge is a document of it.</param>
/// <param name="DefaultWebHost">The host of the forge's web pages when a remote does not say.</param>
public sealed record ForgeDefinition(string Scheme, string DefaultWebHost, ForgeWords Words)
{
    private readonly Func<string, Uri?> avatarKey = _ => null;

    public ForgeCapabilities Capabilities { get; init; } = new();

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

    /// <summary>The one form an avatar address is looked up in, or null for an address of a host the forge does not serve avatars from.</summary>
    public Func<string, Uri?> AvatarKey
    {
        get => avatarKey;
        init { avatarKey = value; ForgeAvatars.Accept(value); }
    }
}

/// <summary>One forge serving one remote of a workspace: the definition, the remote's name and the web host its pages may open on.</summary>
public sealed record ForgeSite(ForgeDefinition Forge, string Remote, string WebHost)
{
    /// <summary>The site of the origin remote on the forge's default host.</summary>
    public static ForgeSite Origin(ForgeDefinition forge) => new(forge, "", forge.DefaultWebHost);

    /// <summary>A key for state kept per forge, remote and workspace (drafts, open forms).</summary>
    public string Key(string workspace) => Forge.Scheme + "|" + Remote + "|" + workspace;

    /// <summary>Whether an address may open in the browser from this site: https, the default port, no user info, on the site's web host.</summary>
    public bool Allows(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && string.Equals(uri.Host, WebHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens an address in the system browser, off the UI thread, when <see cref="Allows"/> says so; any other address is ignored.</summary>
    public void Open(string url)
    {
        if (!Allows(url)) return;
        _ = Task.Run(() =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
        });
    }

    /// <summary>The document id of a shared or own tab on this site: the id itself for origin, else <c>id@remote</c>.</summary>
    public string DocumentId(string id) => Remote.Length == 0 || Remote == "origin" ? id : id + "@" + Remote;

    /// <summary>Splits a document id into the tab id and the remote (empty for origin).</summary>
    public static (string Id, string Remote) Parse(string documentId)
    {
        var at = documentId.LastIndexOf('@');
        return at > 0 ? (documentId[..at], documentId[(at + 1)..]) : (documentId, "");
    }
}