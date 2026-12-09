using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Forge;

namespace Tereditor.Plugins.Gitea;

/// <summary>One login of the tea command-line tool, as <c>tea login list</c> reports it (never its token), with whether it answers now.</summary>
/// <param name="Name">tea's name for the login.</param>
/// <param name="Url">The server's address.</param>
/// <param name="User">The account, as tea last saw it.</param>
/// <param name="Default">Whether tea uses it when nothing else says which.</param>
/// <param name="SignedIn">Whether the server accepted the login just now.</param>
/// <param name="Detail">The account the server named, or why it did not answer.</param>
public sealed record GiteaLogin(string Name, string Url, string User, bool Default, bool SignedIn, string Detail)
{
    /// <summary>The server's software and version (<c>Gitea 1.25.1</c>, <c>Forgejo 11.0.0</c>), empty when unknown.</summary>
    public string Server { get; init; } = "";
}

public sealed record GiteaLoginsQuery;

/// <summary>Every tea login; Problem says why there are none to show (tea missing, no login).</summary>
public sealed record GiteaLogins(IReadOnlyList<GiteaLogin> Logins, string? Problem = null);

/// <summary>Names one pull request of a workspace's remote.</summary>
public sealed record GiteaPullParams(string WorkspaceId, int Number)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>One changed file. Status: added, deleted, changed, renamed (Gitea's words); Patch is its part of the diff, empty when it is binary or too large.</summary>
public sealed record GiteaFile(string Name, string Status, int Additions, int Deletions, string Patch)
{
    /// <summary>The name before a rename.</summary>
    public string Previous { get; init; } = "";
}

/// <summary>A pull request's changed files; Cut counts files left out to keep the answer bounded.</summary>
public sealed record GiteaFiles(IReadOnlyList<GiteaFile> Files, int Cut, string? Problem = null);

/// <summary>One commit of a pull request.</summary>
public sealed record GiteaCommit(string Sha, string Subject, string Author, string AvatarUrl, string At, string Url);

/// <summary>A pull request's commits, oldest first.</summary>
public sealed record GiteaCommits(IReadOnlyList<GiteaCommit> Commits, string? Problem = null);

/// <summary>
/// What the merge box needs: the merge styles the repository allows (Gitea's values: merge, rebase, rebase-merge, squash, fast-forward-only,
/// manually-merged), its default, the commit the box was shown for, and why merging is not possible now.
/// </summary>
public sealed record GiteaMergeInfo(bool CanMerge, IReadOnlyList<string> Styles, string DefaultStyle, string Head, bool DeleteBranchDefault, string? Blocked, string? Problem = null)
{
    /// <summary>Whether the server reports conflicts with the base branch.</summary>
    public bool Conflicts { get; init; }

    /// <summary>The head branch, which the box offers to delete.</summary>
    public string HeadBranch { get; init; } = "";

    /// <summary>Whether the head branch lives in this repository (only then can it be deleted from here).</summary>
    public bool SameRepository { get; init; } = true;
}

/// <summary>Merges a pull request with one of its allowed styles, only if its head is still <c>Head</c>. Sent only by a click on the merge button.</summary>
public sealed record GiteaMergeParams(string WorkspaceId, int Number, string Style, string Head, bool DeleteBranch, string Title = "", string Message = "")
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Ok is false when nothing changed; Problem is the server's own text.</summary>
public sealed record GiteaWriteResult(bool Ok, string? Problem = null);

/// <summary>Changes an issue's or a pull request's title and description. Kind is issues or changes. Sent only by a click on Save.</summary>
public sealed record GiteaEditParams(string WorkspaceId, string Kind, int Number, string Title, string Body)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Submits a review. Event is approve, request-changes or comment. Sent only by a click.</summary>
public sealed record GiteaReviewParams(string WorkspaceId, int Number, string Event, string Body)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Asks for a repository's branches, for the New pull request form.</summary>
public sealed record GiteaBranchesParams(string WorkspaceId)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>The first 100 branches, the default branch first, and the branch this workspace has checked out (empty when unknown).</summary>
public sealed record GiteaBranches(IReadOnlyList<string> Names, string Default, string Current, string? Problem = null);

/// <summary>A new pull request from Head into Base. Sent only by a click on Create.</summary>
public sealed record GiteaCreatePullParams(string WorkspaceId, string Base, string Head, string Title, string Body)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>Ok is false when no pull request was made; Number and Url name the new one.</summary>
public sealed record GiteaCreatePullResult(bool Ok, string? Problem, int Number = 0, string Url = "");

/// <summary>
/// The one form an avatar address is fetched in: https, a picture path of a Gitea server (<c>/avatars/…</c>, <c>/avatar/…</c>,
/// <c>/user/avatar/…</c>) or Gravatar and Libravatar, at 80 pixels. The host half also requires the host to be one of tea's logins
/// (or a Gravatar host); the UI half only keys its images by this form.
/// </summary>
public static class GiteaAvatarUrl
{
    public const int Size = 80;

    private static readonly string[] Gravatars = ["secure.gravatar.com", "www.gravatar.com", "gravatar.com", "seccdn.libravatar.org"];

    public static Uri? Normalize(string? url, Func<string, bool>? knownHost = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0) return null;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        var gravatar = Gravatars.Contains(host) && path.StartsWith("/avatar/", StringComparison.Ordinal);
        var own = path.Contains("/avatars/", StringComparison.Ordinal) || path.Contains("/avatar/", StringComparison.Ordinal);
        if (!gravatar && !(own && (knownHost?.Invoke(host) ?? true))) return null;
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new Uri("https://" + host + port + path + (gravatar ? "?s=" : "?size=") + Size);
    }
}

/// <summary>Where a Gitea link points inside this repository; everything else is not ours to open.</summary>
public static class GiteaLinks
{
    /// <summary>
    /// The document id and tab title for a link under the site's web root to this repository's issue, pull request, run or one of the
    /// repository tabs the plugin has; null for any other link. Gitea serves an issue link for a pull request too, and redirects it.
    /// </summary>
    public static (string Id, string Title)? Parse(string root, string url, string repo)
    {
        if (repo.Length == 0 || root.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Uri.TryCreate(root, UriKind.Absolute, out var site)) return null;
        if (uri.Scheme != site.Scheme || !uri.Host.Equals(site.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != site.Port) return null;
        var prefix = (site.AbsolutePath.TrimEnd('/') + "/" + repo + "/").ToLowerInvariant();
        var path = uri.AbsolutePath;
        if (!path.ToLowerInvariant().StartsWith(prefix, StringComparison.Ordinal) && !path.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return null;
        var rest = path.Length > prefix.Length ? path[prefix.Length..].Trim('/').Split('/') : [];
        return rest switch
        {
            ["issues", var n] when int.TryParse(n, out var number) && number > 0 => ("issue:" + number, "Issue #" + number),
            ["pulls", var n, ..] when int.TryParse(n, out var number) && number > 0 => ("change:" + number, "PR #" + number),
            ["actions", "runs", var n, ..] when long.TryParse(n, out var run) && run > 0 => ("run:" + run, "Run " + run),
            ["actions"] => (ForgeMethods.Runs, "Actions"),
            ["issues"] => ("issues", "Issues"),
            ["pulls"] => ("changes", "Pull requests"),
            ["releases", ..] => ("releases", "Releases"),
            ["milestones"] or ["milestone", _] => ("milestones", "Milestones"),
            ["labels"] => ("labels", "Labels"),
            _ => null
        };
    }
}

public static class GiteaContract
{
    public const string Id = "gitea";
    public const string Scheme = "gitea";

    public static readonly PluginMethod<GiteaLoginsQuery, GiteaLogins> Logins = new("logins");
    public static readonly PluginMethod<GiteaPullParams, GiteaFiles> Files = new("files");
    public static readonly PluginMethod<GiteaPullParams, GiteaCommits> Commits = new("commits");
    public static readonly PluginMethod<GiteaPullParams, GiteaMergeInfo> MergeInfo = new("mergeInfo");
    public static readonly PluginMethod<GiteaMergeParams, GiteaWriteResult> Merge = new("merge");
    public static readonly PluginMethod<GiteaEditParams, GiteaWriteResult> Edit = new("edit");
    public static readonly PluginMethod<GiteaReviewParams, GiteaWriteResult> Review = new("review");
    public static readonly PluginMethod<GiteaBranchesParams, GiteaBranches> Branches = new("branches");
    public static readonly PluginMethod<GiteaCreatePullParams, GiteaCreatePullResult> CreatePull = new("createPull");

    /// <summary>The shared Forge methods plus Gitea's own: logins, a pull request's files and commits, merging, editing, reviews and new pull requests.</summary>
    public static readonly PluginContract Contract = PluginContract.Create<ForgeSettings>(Id, 1,
        [.. ForgeMethods.All, Logins, Files, Commits, MergeInfo, Merge, Edit, Review, Branches, CreatePull], [], ForgeMethods.Json, GiteaJson.Default);

    public static readonly PluginManifest Manifest = new(Id, "Gitea and Forgejo", "asset:gitea.svg", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.VersionControl,
        // Runs the tea command-line tool on the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "Gitea and Forgejo in the Forge pane for remotes on a server you signed in to with the tea command-line tool.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Assets = "assets",
        Host = "Tereditor.Plugins.Gitea.Host.dll",
        Ui = "Tereditor.Plugins.Gitea.UI.dll"
    };
}

[JsonSerializable(typeof(GiteaLoginsQuery))]
[JsonSerializable(typeof(GiteaLogins))]
[JsonSerializable(typeof(GiteaPullParams))]
[JsonSerializable(typeof(GiteaFiles))]
[JsonSerializable(typeof(GiteaCommits))]
[JsonSerializable(typeof(GiteaMergeInfo))]
[JsonSerializable(typeof(GiteaMergeParams))]
[JsonSerializable(typeof(GiteaWriteResult))]
[JsonSerializable(typeof(GiteaEditParams))]
[JsonSerializable(typeof(GiteaReviewParams))]
[JsonSerializable(typeof(GiteaBranchesParams))]
[JsonSerializable(typeof(GiteaBranches))]
[JsonSerializable(typeof(GiteaCreatePullParams))]
[JsonSerializable(typeof(GiteaCreatePullResult))]
public sealed partial class GiteaJson : JsonSerializerContext;