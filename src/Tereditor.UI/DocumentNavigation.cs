using Tereditor.UI.Docking;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private sealed record Navigation(string Workspace, string Group, long Stamp, long Project);
    // One clock per center group, read when a navigation is requested: a slow read whose group has navigated since is stale.
    private readonly Dictionary<string, long> navigationClocks = [];
    // The one open in progress for a file: the second click of a double click joins it, so preview and keep become one placement.
    private sealed class BrowseFlight(Navigation navigation, bool keep)
    {
        internal Navigation Navigation = navigation;
        internal bool Keep = keep;
        internal bool ClaimPreview = !keep;
    }
    private readonly Dictionary<(string Workspace, string Path), BrowseFlight> browseFlights = [];

    private async Task BrowseDocumentAsync(string path, bool keep)
    {
        if (!WorkspaceMounted) return;
        if (atHome) await OpenWorkspaceAsync(projectRoot, false);
        if (!WorkspaceMounted || atHome) return;
        if (Plugins.FileViewer(path)?.Registration.Open is { } takeOver && takeOver(workspaceRoot, path)) return;
        keep |= !Preferences.PreviewTabs;
        var navigation = BeginNavigation();
        var identity = (workspaceRoot, path);
        if (browseFlights.TryGetValue(identity, out var pending))
        {
            pending.Keep |= keep; pending.ClaimPreview |= !keep; pending.Navigation = navigation;
            return;
        }
        var flight = new BrowseFlight(navigation, keep);
        browseFlights.Add(identity, flight);
        // The double-click window: a preview is placed only after it, so a second click can still turn it into a kept tab.
        var settle = Task.Delay(250, lifetime.Token);
        try
        {
            var kind = DocumentKind(path, false);
            var tab = new DockTab(DocumentTabId(kind, path), Path.GetFileName(path), kind, path);
            var key = identity.workspaceRoot + ":" + tab.Id;
            if (!documents.TryGetValue(key, out var document)) document = await ReadForKindAsync(path, kind, lifetime.Token);
            if (!flight.Keep) await settle;
            if (flight.Navigation.Project != projectRequest || flight.Navigation.Workspace != workspaceRoot) return;
            var destination = AcceptNavigation(flight.Navigation);
            // A superseded preview is dropped. A superseded keep was asked for on purpose, so its tab still opens, in the background.
            if (destination is null && !flight.Keep) return;
            documents[key] = document;
            Layout.Open(tab, flight.Keep, destination ?? flight.Navigation.Group,
                claimPreview: flight.Keep && flight.ClaimPreview && destination is not null,
                activate: destination is not null && destination == Layout.View.FocusedCenter);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
        finally { browseFlights.Remove(identity); }
    }

    /// <summary>
    /// The id of the tab that shows <paramref name="path"/> in the current workspace. A tab keeps its id when it
    /// follows a rename, so an open tab is found by its path, and a new file at a renamed tab's old path gets a fresh id.
    /// </summary>
    private string DocumentTabId(string kind, string path)
    {
        var tabs = Layout.State.Workspaces.GetValueOrDefault(workspaceRoot)?.Documents.Values.SelectMany(items => items).ToArray() ?? [];
        if (tabs.FirstOrDefault(tab => tab.Kind == kind && tab.Path == path) is { } open) return open.Id;
        var id = kind + ":" + path;
        return tabs.Any(tab => tab.Id == id) ? id + "#" + Guid.NewGuid().ToString("N")[..8] : id;
    }

    /// <summary>Mod+Shift+F or a folder's menu: one query over the active worktree or that folder; a hit opens its file at that line.</summary>
    private async Task SearchWorkspaceAsync(string folder = "")
    {
        if (OwnedWindows.Any(window => Equals(window.Tag, "SearchDialog"))) return;
        var request = projectRequest; var at = Target();
        var dialog = new Panels.SearchDialog(async (query, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            return await Task.Run(async () => await at.Host.SearchAsync(query, folder, linked.Token), linked.Token);
        }, !FileIconsHidden, folder);
        var undim = Dim();
        Host.Abstractions.SearchHit? hit;
        using var dismissal = at.Removed.Register(dialog.Window.Close);
        try { hit = await dialog.ShowAsync(this); }
        finally { undim(); }
        if (hit is null || request != projectRequest || at.Workspace != workspaceRoot) return;
        await OpenDocumentAsync(hit.Path, true, line: hit.Line);
    }

    private long AdvanceNavigation(string group)
    {
        surface?.InvalidatePreviewKeep();
        var stamp = navigationClocks.GetValueOrDefault(group) + 1;
        navigationClocks[group] = stamp;
        return stamp;
    }

    private Navigation BeginNavigation()
    {
        var leaves = Layout.State.Center.Leaves().ToArray();
        var group = leaves.Contains(Layout.View.FocusedCenter) ? Layout.View.FocusedCenter : leaves[0];
        return new(workspaceRoot, group, AdvanceNavigation(group), projectRequest);
    }

    private string? AcceptNavigation(Navigation request)
    {
        if (request.Project != projectRequest || request.Workspace != workspaceRoot) return null;
        var leaves = Layout.State.Center.Leaves().ToArray();
        if (leaves.Contains(request.Group))
            return navigationClocks.GetValueOrDefault(request.Group) == request.Stamp ? request.Group : null;
        // The group was closed meanwhile: the document opens in the focused one.
        var destination = leaves.Contains(Layout.View.FocusedCenter) ? Layout.View.FocusedCenter : leaves[0];
        AdvanceNavigation(destination);
        return destination;
    }
}