using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Gitea.UI;

/// <summary>
/// The UI half: Gitea and Forgejo as a forge of the Forge pane, in Gitea's words and order (its list filters, its row lines, scoped labels, its
/// merge box and Files changed and Commits tabs, its Releases, Milestones and Labels pages, Notifications), the New pull request form, and the
/// Settings page with the logins of tea. The Review panel shows no Gitea section; pull requests are made and merged in the Forge pane.
/// </summary>
public sealed class GiteaUI : PluginUIModule
{
    /// <summary>Gitea as the shared Forge screens see it. Its pages live under each login's own address, so the link rules take the site.</summary>
    internal static readonly ForgeDefinition Definition = new(GiteaContract.Scheme, "", new ForgeWords
    {
        Forge = "Gitea",
        Changes = "Pull requests",
        Change = "pull request",
        ChangeShort = "PR",
        Runs = "Actions",
        RunGroup = "workflow",
        AllRuns = "All workflows",
        RunNoun = "workflow runs",
        Tool = "the tea command-line tool",
    })
    {
        Capabilities = new() { RunGroups = true },
        SignIn = new("tea", "https://gitea.com/gitea/tea#installation", "Add server…", "Add server…")
        {
            ServerChoice = true,
            TokenPage = root => root + "/user/settings/applications",
            TokenPermissions = "Give the token these permissions: repository and issue (read and write), user and notification (read).",
            BrowserOnHost = true,
            BrowserNote = "You have one minute.",
        },
        RunQualifiers = ["branch", "event", "actor", "status", "head_sha"],
        Tabs =
        [
            new("releases", "Releases", ForgeIcons.PriceTag),
            new("milestones", "Milestones", ForgeIcons.MapPin),
            new("labels", "Labels", ForgeIcons.PriceTag),
            new("notifications", "Notifications", ForgeIcons.Bell),
            new("compare", "New pull request", ForgeIcons.GitPullRequest) { InPane = false, Create = (context, site, workspace, _) => new GiteaNewPull(context, site, workspace) },
        ],
        // Gitea's issue list filter bar: Label, Milestone, Poster, Assignee, then Sort (Project and Type are not offered here).
        ListChips = [new("label", "Label"), new("milestone", "Milestone"), new("author", "Poster"), new("assignee", "Assignee"), new("sort", "Sort")],
        SortOptions = [("Newest", "created-desc"), ("Oldest", "created-asc"), ("Recently updated", "updated-desc"), ("Least recently updated", "updated-asc"), ("Most commented", "comments-desc"), ("Least commented", "comments-asc")],
        RowMeta = RowMeta,
        ParseSiteLink = (site, url, repo) => GiteaLinks.Parse(site.WebRoot, url, repo),
        IssueSiteUrl = (site, repo, number) => site.WebRoot + "/" + repo + "/issues/" + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PageSiteUrl = PageUrl,
        AvatarKey = url => GiteaAvatarUrl.Normalize(url),
        DetailHeader = GiteaDetailBox.For,
        DetailExtras = GiteaDetailBox.Merge,
        ChangeLine = (detail, pull) => $"{detail.Author} wants to merge {Count(pull.Commits, "commit")} from {pull.HeadRef} into {pull.BaseRef} · {Count(pull.ChangedFiles, "file")} changed, +{pull.Additions} -{pull.Deletions}",
        ListAction = (context, kind) => kind == "changes" ? NewPullButton(context) : null,
    };

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        context.Document(new PluginDocumentRegistration(GiteaContract.Scheme, props => ForgeUI.Document(context, Definition, props))
        {
            Icon = "asset:gitea.svg",
            Closed = props => ForgeUI.Closed(Definition, props),
            MenuEntries = [OpenInBrowser]
        });
        context.RepoHostUI(new(_ => new Border { IsVisible = false })
        {
            OpenLink = (workspace, url) => ForgeUI.OpenLinkAsync(context, Definition, workspace, url),
            Forge = ForgeUI.Pane(context, Definition)
        });
        context.SettingsSection(new("Gitea and Forgejo", "asset:gitea.svg", () => new GiteaSettingsPage(context)));
        context.KeymapAction(new("OpenSettings", "Open Gitea settings", "Gitea", () => context.OpenSettings(UiPages.PluginSection(context.Id))));
        return null;
    }

    /// <summary>Every Gitea tab's menu entry: the server's page of the same thing, shown once the tab knows it.</summary>
    internal static readonly PluginDocumentMenuEntry OpenInBrowser = new("OpenInBrowser", "Open in browser", props =>
    {
        ForgeUI.OpenWebPage(Definition, props);
        return Task.CompletedTask;
    })
    {
        Icon = ForgeIcons.ExternalLink,
        Visible = props => ForgeUI.WebPage(Definition, props).Length > 0,
    };

    /// <summary>The line under a row's title in Gitea's own words: "#3 opened 2 hours ago by ann", "#3 by ann was closed …", "… was merged …".</summary>
    internal static string RowMeta(ForgeItem item, bool pull)
    {
        var when = DateTimeOffset.TryParse(item.ClosedAt ?? item.CreatedAt, out var time) ? Ui.RelativeTime(time, DateTimeOffset.UtcNow) : "";
        var text = item.State switch
        {
            "merged" => $"#{item.Number} by {item.Author} was merged {when}",
            "closed" => $"#{item.Number} by {item.Author} was closed {when}",
            _ => $"#{item.Number} opened {when} by {item.Author}"
        };
        if (item.Milestone.Length > 0) text += " · " + item.Milestone;
        return text;
    }

    /// <summary>A page of a repository under the site's root, by the shared page names or Gitea's own tabs.</summary>
    internal static string PageUrl(ForgeSite site, string repo, string page) => site.WebRoot + "/" + repo + (page switch
    {
        "issues" => "/issues",
        "changes" => "/pulls",
        "new-issue" => "/issues/new",
        ForgeMethods.Runs => "/actions",
        "compare" => "/compare",
        _ when page.StartsWith("run:", StringComparison.Ordinal) => "/actions/runs/" + page["run:".Length..],
        _ => "/" + page
    });

    private static Control NewPullButton(ForgeChangeContext context)
    {
        var button = Ui.Button("New pull request", () => _ = OpenNewPullAsync(context));
        button.Name = "GiteaNewPull";
        button.Background = ForgeColors.Open; button.Foreground = Brushes.White; button.BorderBrush = ForgeColors.Open;
        return button;
    }

    private static async Task OpenNewPullAsync(ForgeChangeContext context)
    {
        try { await context.Context.OpenDocumentAsync(context.Workspace, GiteaContract.Scheme, context.Site.DocumentId("compare"), ForgeUI.Title(context.Site, "New pull request")); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Context.Notify(PluginNotificationKind.Error, "Couldn't open Gitea", error.Message); }
    }

    private static string Count(int n, string noun) => n < 0 ? noun + "s" : n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");
}