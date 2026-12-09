using System.Collections.Concurrent;

using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// What a forge plugin's UI half calls to join the Forge pane: the document factory of its scheme (the shared screens and its own tabs), its
/// part of the pane (<see cref="Pane"/>, set on its <see cref="RepoHostUIRegistration.Forge"/>), and the link opener for
/// <see cref="RepoHostUIRegistration.OpenLink"/>. Everything here calls only the forge's own host half through <see cref="ForgeMethods"/>.
/// </summary>
public static class ForgeUI
{
    // The remotes each forge's host half reported per workspace, so a document opened later knows the web host of its remote.
    private static readonly ConcurrentDictionary<string, ForgeRemote> Known = new();

    private static string KnownKey(string scheme, string workspace, string remote) => scheme + "\n" + workspace + "\n" + (remote.Length == 0 ? "origin" : remote);

    /// <summary>The site of a remote of a workspace: the web host the forge's host half reported, else the forge's default host.</summary>
    public static ForgeSite Site(ForgeDefinition forge, string workspace, string remote) =>
        Known.TryGetValue(KnownKey(forge.Scheme, workspace, remote), out var known) && known.WebHost.Length > 0
            ? new(forge, remote == "origin" ? "" : remote, known.WebHost) { Root = known.WebRoot }
            : new(forge, remote == "origin" ? "" : remote, forge.DefaultWebHost);

    /// <summary>The remotes of a workspace the forge's host half last reported, so a link can be matched to its repository.</summary>
    public static IReadOnlyList<ForgeRemote> Remotes(ForgeDefinition forge, string workspace) =>
        [.. Known.Where(entry => entry.Key.StartsWith(forge.Scheme + "\n" + workspace + "\n", StringComparison.Ordinal)).Select(entry => entry.Value)];

    /// <summary>A tab title on a site: the label, plus the remote's name when it is not origin.</summary>
    public static string Title(ForgeSite site, string label) => site.Remote.Length == 0 || site.Remote == "origin" ? label : label + " (" + site.Remote + ")";

    /// <summary>The forge's part of the Forge pane, for <see cref="RepoHostUIRegistration.Forge"/>.</summary>
    public static RepoHostForge Pane(IPluginUIContext context, ForgeDefinition forge) =>
        new(async (workspace, cancellationToken) =>
        {
            var answer = await context.RequestAsync(ForgeMethods.Remotes, new ForgeRemotesParams(workspace), cancellationToken);
            foreach (var remote in answer.Remotes) Known[KnownKey(forge.Scheme, workspace, remote.Name)] = remote;
            return [.. answer.Remotes.Select(remote => new RepoHostForgeRemote(remote.Name, remote.Repo))];
        },
        (workspace, remote) => new ForgePaneContent(context, Site(forge, workspace, remote), workspace))
        {
            Retarget = (control, workspace, remote) => control is ForgePaneContent content && content.Retarget(workspace, Site(forge, workspace, remote))
        };

    /// <summary>
    /// Builds the tab of a document of the forge's scheme: the shared list, conversation, runs, run and settings screens, the forge's own tabs,
    /// or the generic view. The document id may end with <c>@remote</c> for a remote other than origin.
    /// </summary>
    public static Control Document(IPluginUIContext context, ForgeDefinition forge, PluginDocumentProps props)
    {
        var (id, remote) = ForgeSite.Parse(props.Id);
        var site = Site(forge, props.WorkspaceId, remote);
        var head = id.Split(':', 2)[0];
        if (forge.Tabs.FirstOrDefault(tab => tab.Id == head || tab.ItemPrefix.Length > 0 && tab.ItemPrefix == head) is { Create: { } create }) return create(context, site, props.WorkspaceId, id);
        if (ForgeListTab.Handles(id)) return new ForgeListTab(context, site, props.WorkspaceId, id);
        if (id == ForgeMethods.Runs) return new ForgeRunsTab(context, site, props.WorkspaceId);
        if (id.StartsWith("run:", StringComparison.Ordinal)) return new ForgeRunTab(context, site, props.WorkspaceId, id);
        return new ForgeViewTab(context, site, props.WorkspaceId, id);
    }

    /// <summary>The page a document shows now, for its tab menu's Open in browser; empty until the tab knows it.</summary>
    public static string WebPage(ForgeDefinition forge, PluginDocumentProps props) => ForgeWebLink.Known(forge.Scheme, props.WorkspaceId, props.Id);

    /// <summary>Forgets a closed document's page.</summary>
    public static void Closed(ForgeDefinition forge, PluginDocumentProps props) => ForgeWebLink.Forget(forge.Scheme, props.WorkspaceId, props.Id);

    /// <summary>Opens a page of a document in the browser when its site allows it.</summary>
    public static void OpenWebPage(ForgeDefinition forge, PluginDocumentProps props)
    {
        var (_, remote) = ForgeSite.Parse(props.Id);
        Site(forge, props.WorkspaceId, remote).Open(WebPage(forge, props));
    }

    /// <summary>
    /// Opens a link the forge gave out (a run, an issue, a change request, one of its own pages) in the forge's own tab, for
    /// <see cref="RepoHostUIRegistration.OpenLink"/>; false for any link the forge does not take, so the caller opens the browser.
    /// </summary>
    public static async ValueTask<bool> OpenLinkAsync(IPluginUIContext context, ForgeDefinition forge, string workspace, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        // A remote the host half reported knows its repository and web root, which a server under a path prefix needs.
        foreach (var remote in Remotes(forge, workspace).OrderBy(r => r.Name == "origin" ? 0 : 1))
        {
            var site = Site(forge, workspace, remote.Name);
            if (site.LinkTarget(url, remote.Repo) is not { } known) continue;
            await context.OpenDocumentAsync(workspace, forge.Scheme, site.DocumentId(known.Id), Title(site, known.Title));
            return true;
        }
        if (uri.Segments.Length < 3) return false;
        if (ForgeSite.Origin(forge).LinkTarget(url, uri.Segments[1].Trim('/') + "/" + uri.Segments[2].Trim('/')) is not { } target) return false;
        await context.OpenDocumentAsync(workspace, forge.Scheme, target.Id, target.Title);
        return true;
    }

    /// <summary>The cache switch and Clear cache button, for a forge's settings page.</summary>
    public static Control CacheSettings(IPluginUIContext context, ForgeDefinition forge) => new ForgeCacheSettings(context, forge.Words.Forge);
}