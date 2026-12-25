using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>The UI half: one companion pane per agent tab with its drawing and surfaces, live A2UI in chats, and the settings section.</summary>
public sealed class VisualizeUI : PluginUIModule
{
    private const string Kind = "visualization";

    /// <summary>The document scheme of a drawing whose caller runs no terminal (a chat): one tab per workspace and tab key.</summary>
    private const string DocumentScheme = "visualization";

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        var items = new VisualizeItems();
        // Also when a deleted item is no longer waited for: the pane may go with it.
        items.Changed += context.Invalidate;
        var drawings = items.Drawings;
        var delivery = new A2uiDelivery();
        var subscriptions = new Dictionary<string, IDisposable>();
        // The detached drawings that have a document tab: a new revision updates that tab in place and never refocuses it.
        // Opening a tab only works in the active window's workspace, so a drawing made elsewhere waits for it to become active.
        var tabs = new HashSet<(string Workspace, string Key)>();
        var waiting = new HashSet<(string Workspace, string Key)>();

        // Availability subscribes to the workspace it is asked about, as the fork's useAvailable did per host.
        // Predicates have no unmount, so the activation owns each subscription and releases it on deactivation.
        void Watch(string workspaceId)
        {
            if (subscriptions.ContainsKey(workspaceId)) return;
            // Taken before subscribing: an embedded host may publish its snapshot at once, and applying it asks here again.
            var both = new CompositeDisposable();
            subscriptions[workspaceId] = both;
            both.Add(context.Subscribe(VisualizeContract.Changed, Apply, new VisualizationsQuery(workspaceId)));
            both.Add(context.Subscribe(VisualizeContract.SurfacesChanged, ApplySurfaces, new A2uiQuery(workspaceId)));
        }

        bool Available(CompanionHost host)
        {
            Watch(host.WorkspaceId);
            return items.Keys(host).Count > 0;
        }

        // Opens the pane for a tab's first drawing or surface. One the agent only deleted and made again is not the first, and an
        // item the user chose in the pane is not covered: whatever they opened beside the tab since then stays.
        void Open(CompanionHost host, bool drawing) { if (items.MayOpen(host, drawing)) context.FocusCompanion(host, Kind); }

        // The first drawing of a tab opens its pane; a later revision updates the drawing and leaves the pane as the user
        // left it (closed stays closed, the strip counts the drawings). A workspace's first snapshot is what the
        // host already held, so it only opens companions (never one for an adopted drawing: the layout remembers whether the user closed it); a detached drawing's tab is opened by a call made while this UI
        // watches, and restores with the layout otherwise.
        void Apply(VisualizationsChanged payload)
        {
            var snapshot = !drawings.Knows(payload.WorkspaceId);
            var had = payload.Visualizations.Keys.Where(tabKey => drawings.Get(new CompanionHost(payload.WorkspaceId, tabKey)) is not null).ToHashSet();
            var drawn = items.Apply(payload);
            foreach (var tabKey in drawn)
            {
                var drawing = payload.Visualizations[tabKey];
                if (!drawing.Detached) { if (!had.Contains(tabKey) && !drawing.Adopted) Open(new CompanionHost(payload.WorkspaceId, tabKey), drawing: true); }
                else if (!snapshot) Show(payload.WorkspaceId, tabKey, drawing.Title);
            }
        }

        // Surfaces open the pane by the same rule: a tab's first one does, what the host already held and later patches do not.
        void ApplySurfaces(A2uiChanged payload)
        {
            var snapshot = !items.Surfaces.Knows(payload.WorkspaceId);
            var opened = items.Apply(payload);
            delivery.Keep(payload.WorkspaceId, payload.Tabs.Keys);
            if (!snapshot)
                foreach (var tabKey in opened) Open(new CompanionHost(payload.WorkspaceId, tabKey), drawing: false);
        }

        async Task ReportHosting(CompanionHost host, bool present)
        {
            try { await context.RequestAsync(VisualizeContract.Hosting, new HostingReport(host.WorkspaceId, host.TabKey, present)); }
            catch (Exception failure) when (failure is PluginCallException or OperationCanceledException) { }
        }

        void Show(string workspaceId, string tabKey, string title)
        {
            if (tabs.Contains((workspaceId, tabKey))) return;
            if (context.Host().ActiveWorkspaceId != workspaceId) { waiting.Add((workspaceId, tabKey)); return; }
            waiting.Remove((workspaceId, tabKey));
            tabs.Add((workspaceId, tabKey));
            _ = OpenAsync(workspaceId, tabKey, title);
        }

        async Task OpenAsync(string workspaceId, string tabKey, string title)
        {
            try { await context.OpenDocumentAsync(workspaceId, DocumentScheme, tabKey, title); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                context.Notify(PluginNotificationKind.Error, "Couldn't open the visualization", error.Message);
            }
        }

        // A chat whose tab is closed has no pane, and a workspace may hold chats alone: watch every workspace.
        void WatchAll(PluginHostProjection host)
        {
            foreach (var workspace in host.Workspaces.Values.SelectMany(workspaces => workspaces)) Watch(workspace.Id);
        }

        WatchAll(context.Host());
        var watching = new CompositeDisposable(
            context.WatchHost(host => host.Workspaces, (_, _) => WatchAll(context.Host())),
            context.WatchHost(host => host.ActiveWorkspaceId, (active, _) =>
            {
                foreach (var (workspaceId, tabKey) in waiting.Where(entry => entry.Workspace == active).ToArray())
                    if (drawings.Get(new CompanionHost(workspaceId, tabKey)) is { } drawing) Show(workspaceId, tabKey, drawing.Title);
                    else waiting.Remove((workspaceId, tabKey));
            }));

        context.Document(new PluginDocumentRegistration(DocumentScheme, props =>
        {
            // A restored tab brings its workspace's snapshot with it.
            tabs.Add((props.WorkspaceId, props.Id));
            Watch(props.WorkspaceId);
            return new VisualizationPane(context, items, delivery, new CompanionHost(props.WorkspaceId, props.Id), "No visualization");
        })
        {
            Icon = "bar-chart-box-line",
            // The drawing stays in the store (visualize_read still answers it); the next revision opens a tab again.
            Closed = props => tabs.Remove((props.WorkspaceId, props.Id))
        });

        context.Companion(new CompanionRegistration(Kind, "Visualization", "bar-chart-box-line", Available, host => new VisualizationPane(context, items, delivery, host))
        {
            InstanceTitle = host => items.Latest(host).Key is { } key ? items.Title(host, key) : null,
            Items = host => [.. items.Keys(host).Select(key => items.Title(host, key) ?? "")],
            ShowsAllItems = true,
            // A chat tab that hosts companions tells the host half, so its calls draw a pane there instead of a tab.
            HostChanged = (host, present) => _ = ReportHosting(host, present)
        });
        // While the plugin is on, chats draw A2UI in replies and tool results; off, they show it as plain text.
        var renderer = ChatInlineRenderers.RegisterA2ui(new A2uiChatRenderer(() => context.Settings<VisualizeSettings>().LoadWebMedia, delivery,
            note => context.Notify(PluginNotificationKind.Info, note)));
        context.SettingsSection(new("Visualize", VisualizeContract.Manifest.Icon, () => new VisualizeSettingsView(context)));
        return () =>
        {
            renderer.Dispose();
            foreach (var workspace in subscriptions.Keys) delivery.Keep(workspace, []);
            watching.Dispose();
            items.Dispose();
            tabs.Clear(); waiting.Clear();
            foreach (var subscription in subscriptions.Values) subscription.Dispose();
            subscriptions.Clear();
        };
    }

    private sealed class CompositeDisposable(params IDisposable[] items) : IDisposable
    {
        private readonly List<IDisposable> all = [.. items];
        public void Add(IDisposable item) => all.Add(item);
        public void Dispose() { foreach (var item in all) item.Dispose(); }
    }
}