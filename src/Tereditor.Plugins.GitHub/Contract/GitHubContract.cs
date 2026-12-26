using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Forge;

namespace Tereditor.Plugins.GitHub;

public sealed record GitHubContributorsParams(string WorkspaceId, string? Revision = null)
{
    /// <summary>The git remote whose repository is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>One author's weekly numbers, aligned with <see cref="GitHubContributors.Weeks"/>.</summary>
public sealed record GitHubContributor(string Login, string AvatarUrl, string Url, IReadOnlyList<int> Commits, IReadOnlyList<int> Additions, IReadOnlyList<int> Deletions);

/// <summary>GitHub's contributor statistics. Weeks are the Unix times of each week's start. Computing is true while GitHub still builds them (the caller asks again); an empty author list with no problem means GitHub has none to give.</summary>
public sealed record GitHubContributors(bool Unchanged, string Revision, string Branch, bool Computing, IReadOnlyList<long> Weeks, IReadOnlyList<GitHubContributor> Authors, string? Problem = null)
{
    /// <summary>The repository's web address, for the Open in browser link.</summary>
    public string RepoUrl { get; set; } = "";
}

/// <summary>The one form an avatar address is fetched, cached and looked up in: public https on githubusercontent.com, the 80 pixel size, no volatile query parts.</summary>
public static class GitHubAvatarUrl
{
    // Twice the largest circle drawn (40, a contributor's card).
    public const int Size = 80;

    public static Uri? Normalize(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host != "githubusercontent.com" && !host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)) return null;
        return new Uri("https://" + host + uri.AbsolutePath + "?s=" + Size);
    }
}

public sealed record GitHubUseForGit;

public static class GitHubContract
{
    public const string Id = "github";

    public static readonly PluginMethod<GitHubContributorsParams, GitHubContributors> ContributorStats = new("contributors");

    /// <summary>Lets Git push over https with the GitHub login; it changes the user's Git config, so only a button that says so asks for it.</summary>
    public static readonly PluginMethod<GitHubUseForGit, ForgeChangeResult> UseForGit = new("useForGit");

    /// <summary>The shared Forge methods (lists, conversations, runs, logs and the rest) and the sign-in methods plus GitHub's own contributor statistics and Git setup.</summary>
    public static readonly PluginContract Contract = PluginContract.Create<ForgeSettings>(Id, 3, [.. ForgeMethods.All, .. ForgeSignInMethods.All, ContributorStats, UseForGit],
        ForgeMethods.Channels, ForgeMethods.Json, ForgeSignInMethods.Json, GitHubJson.Default);

    public const string Scheme = "github";
    public static readonly PluginManifest Manifest = new(Id, "GitHub", "asset:github.svg", "0.1.0", PluginApi.Generation, 3)
    {
        Category = PluginCategories.VersionControl,
        // Runs the gh command-line tool on the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "GitHub in the Forge pane and pull requests in Review for github.com remotes, through the gh command-line tool.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Assets = "assets",
        Host = "Tereditor.Plugins.GitHub.Host.dll",
        Ui = "Tereditor.Plugins.GitHub.UI.dll"
    };
}

[JsonSerializable(typeof(GitHubContributorsParams))]
[JsonSerializable(typeof(GitHubContributors))]
[JsonSerializable(typeof(GitHubUseForGit))]
[JsonSerializable(typeof(ForgeChangeResult))]
public sealed partial class GitHubJson : JsonSerializerContext;

/// <summary>Where a GitHub link points inside this repository; everything else is not ours to open.</summary>
public static class GitHubLinks
{
    /// <summary>The plugin document id and tab title for a link to this repository's issue, pull request, discussion, run or releases; null for any other link.</summary>
    public static (string Id, string Title)? Parse(string url, string repo)
    {
        if (repo.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length < 3 || !string.Equals(parts[0] + "/" + parts[1], repo, StringComparison.OrdinalIgnoreCase)) return null;
        var number = parts.Length > 3 && int.TryParse(parts[3], out var n) && n > 0 ? n : 0;
        return (parts[2], number, parts.Length > 4 ? parts[4] : "") switch
        {
            ("issues", > 0, _) => ($"issue:{number}", $"Issue #{number}"),
            ("pull", > 0, _) => ($"change:{number}", $"PR #{number}"),
            ("discussions", > 0, _) => ($"discussion:{number}", $"Discussion #{number}"),
            ("actions", _, _) when parts.Length > 4 && parts[3] == "runs" && long.TryParse(parts[4], out var run) => ($"run:{run}", $"Run {run}"),
            ("releases", _, _) => ("releases", "Releases"),
            _ => null
        };
    }
}