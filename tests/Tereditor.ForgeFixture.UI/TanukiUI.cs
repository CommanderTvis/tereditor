using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Forge;
using Tereditor.Plugins.Forge.UI;

namespace Tereditor.ForgeFixture.UI;

/// <summary>
/// "Tanuki", a made-up forge with its own words, web host and avatar host, and fewer capabilities than GitHub: no New issue, no comment box,
/// no run groups. Its whole UI half is a forge definition handed to the shared Forge screens; its data comes from its host half through
/// <see cref="ForgeMethods"/>, which a check answers with canned records.
/// </summary>
public sealed class TanukiUI : PluginUIModule
{
    public const string Id = "tanuki";
    public const string WebHost = "tanuki.example";

    public static readonly ForgeDefinition Definition = new(Id, WebHost, new ForgeWords
    {
        Forge = "Tanuki",
        Changes = "Merge requests",
        Change = "merge request",
        ChangeShort = "MR",
        Runs = "Pipelines",
        AllRuns = "All pipelines",
        RunNoun = "pipelines",
        Tool = "the Tanuki command-line tool",
    })
    {
        Capabilities = new() { NewIssue = false, Comments = false },
        RunQualifiers = ["status", "ref"],
        Tabs = [new("wiki", "Wiki", ForgeIcons.Discuss) { ItemPrefix = "page", ItemTitle = "Page " }],
        ParseLink = Parse,
        IssueUrl = (repo, number) => $"https://{WebHost}/{repo}/-/issues/{number}",
        PageUrl = (repo, page) => $"https://{WebHost}/{repo}/-/" + page switch
        {
            "changes" => "merge_requests",
            "new-issue" => "issues/new",
            ForgeMethods.Runs => "pipelines",
            _ => page
        },
        AvatarKey = url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "avatars." + WebHost ? new Uri("https://" + uri.Host + uri.AbsolutePath) : null,
    };

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        context.Document(new PluginDocumentRegistration(Id, props => ForgeUI.Document(context, Definition, props)) { Closed = props => ForgeUI.Closed(Definition, props) });
        context.RepoHostUI(new(_ => new Border { IsVisible = false })
        {
            OpenLink = (workspace, url) => ForgeUI.OpenLinkAsync(context, Definition, workspace, url),
            Forge = ForgeUI.Pane(context, Definition),
        });
        return null;
    }

    private static (string Id, string Title)? Parse(string url, string repo)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != WebHost) return null;
        var path = uri.AbsolutePath.Trim('/');
        if (!path.StartsWith(repo + "/-/", StringComparison.Ordinal)) return null;
        var rest = path[(repo.Length + 3)..].Split('/');
        return rest switch
        {
            ["issues", var n] when int.TryParse(n, out _) => ("issue:" + n, "Issue #" + n),
            ["merge_requests", var n] when int.TryParse(n, out _) => ("change:" + n, "MR #" + n),
            ["pipelines", var n] when long.TryParse(n, out _) => ("run:" + n, "Pipeline " + n),
            _ => null
        };
    }
}