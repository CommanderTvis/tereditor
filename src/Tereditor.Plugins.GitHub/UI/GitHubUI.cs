using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Forge.UI;

namespace Tereditor.Plugins.GitHub.UI;

/// <summary>
/// The UI half: GitHub as a forge of the Forge pane (its words, its own tabs and link rules, through <see cref="ForgeUI"/>), the Review panel
/// section (W28), and the Settings page (W4).
/// </summary>
public sealed class GitHubUI : PluginUIModule
{
    public const string Provider = GitHubContract.Id;

    /// <summary>GitHub as the shared Forge screens see it.</summary>
    internal static readonly ForgeDefinition Definition = new(GitHubContract.Scheme, "github.com", new ForgeWords
    {
        Forge = "GitHub",
        Changes = "Pull requests",
        Change = "pull request",
        ChangeShort = "PR",
        Runs = "Actions",
        RunGroup = "workflow",
        AllRuns = "All workflows",
        RunNoun = "workflow runs",
        Tool = "the GitHub CLI",
    })
    {
        Capabilities = new() { RunGroups = true },
        SignIn = new("gh", "https://cli.github.com", "Sign in", "Add account") { Place = "GitHub" },
        RunQualifiers = ["branch", "event", "actor", "status", "created", "head_sha"],
        Tabs =
        [
            new("discussions", "Discussions", ForgeIcons.Discuss) { ItemPrefix = "discussion", ItemTitle = "Discussion #", ItemComments = true },
            new("releases", "Releases", ForgeIcons.PriceTag),
            new("contributors", "Contributors", ForgeIcons.Group) { Create = (context, site, workspace, _) => new GitHubContributorsTab(context, site, workspace) },
            new("deployments", "Deployments", ForgeIcons.Rocket),
            new("packages", "Packages", ForgeIcons.Box),
        ],
        ParseLink = GitHubLinks.Parse,
        IssueUrl = (repo, number) => $"https://github.com/{repo}/issues/{number}",
        PageUrl = PageUrl,
        AvatarKey = GitHubAvatarUrl.Normalize,
    };

    /// <summary>The origin site, for checks.</summary>
    internal static ForgeSite Site => ForgeSite.Origin(Definition);

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        context.Document(new PluginDocumentRegistration(GitHubContract.Scheme, props => ForgeUI.Document(context, Definition, props))
        {
            Icon = "asset:github.svg",
            Closed = props => ForgeUI.Closed(Definition, props),
            MenuEntries = [OpenInBrowser]
        });
        context.RepoHostUI(new(surface => new GitHubReviewSection(surface, context))
        {
            OpenLink = (workspace, url) => ForgeUI.OpenLinkAsync(context, Definition, workspace, url),
            Forge = ForgeUI.Pane(context, Definition)
        });
        context.SettingsSection(new("GitHub", "asset:github.svg", () => new GitHubSettingsPage(context)));
        context.KeymapAction(new("OpenSettings", "Open GitHub settings", "GitHub", () => context.OpenSettings(UiPages.PluginSection(context.Id))));
        return null;
    }

    /// <summary>Every GitHub tab's menu entry: the github.com page of the same thing, shown once the tab knows it.</summary>
    internal static readonly PluginDocumentMenuEntry OpenInBrowser = new("OpenInBrowser", "Open in browser", props =>
    {
        ForgeUI.OpenWebPage(Definition, props);
        return Task.CompletedTask;
    })
    {
        Icon = ForgeIcons.ExternalLink,
        Visible = props => ForgeUI.WebPage(Definition, props).Length > 0,
    };

    /// <summary>A github.com page of a repository by the shared page names, or one of GitHub's own tabs.</summary>
    private static string PageUrl(string repo, string page) => "https://github.com/" + repo + (page switch
    {
        "issues" => "/issues",
        "changes" => "/pulls",
        "new-issue" => "/issues/new",
        ForgeMethods.Runs => "/actions",
        _ when page.StartsWith("discussion:", StringComparison.Ordinal) => "/discussions/" + page["discussion:".Length..],
        _ when page.StartsWith("run:", StringComparison.Ordinal) => "/actions/runs/" + page["run:".Length..],
        _ => "/" + page
    });
}