using System.Collections.Concurrent;

using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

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
            ? new(forge, remote == "origin" ? "" : remote, known.WebHost) { Root = known.WebRoot, PushOnly = known.PushOnly }
            : new(forge, remote == "origin" ? "" : remote, forge.DefaultWebHost);

    /// <summary>The remotes of a workspace the forge's host half last reported, so a link can be matched to its repository.</summary>
    public static IReadOnlyList<ForgeRemote> Remotes(ForgeDefinition forge, string workspace) =>
        [.. Known.Where(entry => entry.Key.StartsWith(forge.Scheme + "\n" + workspace + "\n", StringComparison.Ordinal)).Select(entry => entry.Value)];

    /// <summary>
    /// A tab title on a site: the label, plus the submodule's path, plus the remote's name when it is not origin, plus the forge's name when the remote only pushes there,
    /// since another forge then has tabs for the same remote.
    /// </summary>
    public static string Title(ForgeSite site, string label)
    {
        var parts = new List<string>();
        if (site.Repository is { } at)
        {
            if (at.Submodule.Length > 0) parts.Add(at.ShownSubmodule);
            if (at.Remote.Length > 0 && at.Remote != "origin") parts.Add(at.Remote);
        }
        if (site.PushOnly) parts.Add(site.Forge.Words.Forge);
        return parts.Count == 0 ? label : label + " (" + string.Join(", ", parts) + ")";
    }

    // Asks a forge's host half for the remotes it serves and remembers exactly those: one that was renamed or removed is forgotten.
    private static async Task<IReadOnlyList<ForgeRemote>> AskAsync(IPluginUIContext context, ForgeDefinition forge, string workspace, CancellationToken cancellationToken)
    {
        var answer = await context.RequestAsync(ForgeMethods.Remotes, new ForgeRemotesParams(workspace), cancellationToken);
        var keys = answer.Remotes.Select(remote => KnownKey(forge.Scheme, workspace, remote.Id)).ToHashSet();
        foreach (var remote in answer.Remotes) Known[KnownKey(forge.Scheme, workspace, remote.Id)] = remote;
        foreach (var key in Known.Keys.Where(key => key.StartsWith(forge.Scheme + "\n" + workspace + "\n", StringComparison.Ordinal) && !keys.Contains(key))) Known.TryRemove(key, out _);
        return answer.Remotes;
    }

    /// <summary>The forge's part of the Forge pane, for <see cref="RepoHostUIRegistration.Forge"/>.</summary>
    public static RepoHostForge Pane(IPluginUIContext context, ForgeDefinition forge)
    {
        var pane = new RepoHostForge(async (workspace, cancellationToken) => [.. (await AskAsync(context, forge, workspace, cancellationToken))
            .Select(remote => new RepoHostForgeRemote(remote.Name, remote.Repo) { Forge = forge.Words.Forge, Host = remote.WebRoot.Length > 0 ? remote.WebRoot : remote.WebHost, PushOnly = remote.PushOnly, Submodule = remote.Submodule })],
        (workspace, remote) => new ForgePaneContent(context, Site(forge, workspace, remote), workspace))
        {
            Retarget = (control, workspace, remote) => control is ForgePaneContent content && content.Retarget(workspace, Site(forge, workspace, remote)),
            SignIn = forge.SignIn is null ? null : new(
                async (workspace, cancellationToken) => (await context.RequestAsync(ForgeSignInMethods.Offers, new ForgeRemotesParams(workspace), cancellationToken)).Addresses,
                address => ForgeAccounts.Open(context, forge, new(address)),
                (workspace, problem) => new ForgeFixButton(context, Site(forge, workspace, ""), workspace, null) { Compact = true, Problem = problem })
        };
        context.Subscribe(ForgeMethods.RemotesChanged, _ => pane.NotifyChanged());
        return pane;
    }

    /// <summary>
    /// Builds the tab of a document of the forge's scheme: the shared list, conversation, runs, run and settings screens, the forge's own tabs,
    /// or the generic view. The document id may end with <c>@remote</c> for a remote other than origin, or <c>@path:remote</c> for a submodule's.
    /// </summary>
    public static Control Document(IPluginUIContext context, ForgeDefinition forge, PluginDocumentProps props)
    {
        var (id, remote) = ForgeSite.Parse(props.Id);
        // A forge without a host of its own learns the server from the remote. A tab restored before anything asked waits for that, or its links would lead nowhere.
        if (forge.DefaultWebHost.Length == 0 && !Known.ContainsKey(KnownKey(forge.Scheme, props.WorkspaceId, remote))) return Later(context, forge, props, id, remote);
        return Build(context, forge, props, id, remote);
    }

    private static ContentControl Later(IPluginUIContext context, ForgeDefinition forge, PluginDocumentProps props, string id, string remote)
    {
        var line = Ui.Text("Loading…", Ui.Muted, 13);
        line.Margin = new Avalonia.Thickness(24);
        var host = new ContentControl
        {
            Name = "ForgeDocument",
            Content = line,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        _ = FillAsync();
        return host;

        async Task FillAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // The tab tells what is wrong itself when the forge does not answer.
            try { await Task.Run(() => AskAsync(context, forge, props.WorkspaceId, deadline.Token), deadline.Token); }
            catch (Exception error) when (error is not OutOfMemoryException) { }
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => host.Content = Build(context, forge, props, id, remote));
        }
    }

    private static Control Build(IPluginUIContext context, ForgeDefinition forge, PluginDocumentProps props, string id, string remote)
    {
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
        // Only a link into a repository of this workspace is ours: the same number in another repository, or on another server, is another page.
        if (await TryAsync()) return true;
        // The remotes may be unknown yet, or have changed since the pane asked. A link on a host that is not this forge's asks nothing.
        if (forge.DefaultWebHost.Length > 0 && !uri.Host.Equals(forge.DefaultWebHost, StringComparison.OrdinalIgnoreCase)
            && !Remotes(forge, workspace).Any(remote => uri.Host.Equals(remote.WebHost, StringComparison.OrdinalIgnoreCase))) return false;
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            try { await AskAsync(context, forge, workspace, deadline.Token); }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        }
        return await TryAsync();

        async ValueTask<bool> TryAsync()
        {
            // A remote the host half reported knows its repository and web root, which a server under a path prefix needs.
            foreach (var remote in Remotes(forge, workspace).OrderBy(r => r.Submodule.Length).ThenBy(r => r.Name == "origin" ? 0 : 1))
            {
                var site = Site(forge, workspace, remote.Id);
                if (site.LinkTarget(url, remote.Repo) is not { } known) continue;
                await context.OpenDocumentAsync(workspace, forge.Scheme, site.DocumentId(known.Id), Title(site, known.Title));
                return true;
            }
            return false;
        }
    }

    /// <summary>The cache switch and Clear cache button, for a forge's settings page.</summary>
    public static Control CacheSettings(IPluginUIContext context, ForgeDefinition forge) => new ForgeCacheSettings(context, forge.Words.Forge);
}