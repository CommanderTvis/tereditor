using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.A2ui.UI;

/// <summary>The UI half: a companion pane per agent tab with surfaces, live A2UI in chats, and the settings section.</summary>
public sealed class A2uiUI : PluginUIModule
{
    internal const string Kind = "a2ui";

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        var clients = new A2uiClients();
        var delivery = new A2uiDelivery();
        var subscriptions = new Dictionary<string, IDisposable>();

        void Watch(string workspaceId)
        {
            if (!subscriptions.ContainsKey(workspaceId))
                subscriptions[workspaceId] = context.Subscribe(A2uiContract.Changed, Apply, new A2uiQuery(workspaceId));
        }

        // A workspace's first publish is what the host already held: it fills the strip without opening panes. Later, a
        // tab's first surface opens its pane; a later patch leaves the pane as the user left it.
        void Apply(A2uiChanged payload)
        {
            var snapshot = !clients.Knows(payload.WorkspaceId);
            var opened = clients.Apply(payload);
            delivery.Keep(payload.WorkspaceId, payload.Tabs.Keys);
            context.Invalidate();
            if (!snapshot)
                foreach (var tabKey in opened) context.FocusCompanion(new CompanionHost(payload.WorkspaceId, tabKey), Kind);
        }

        void WatchAll(PluginHostProjection host)
        {
            foreach (var workspace in host.Workspaces.Values.SelectMany(workspaces => workspaces)) Watch(workspace.Id);
        }

        WatchAll(context.Host());
        var watching = context.WatchHost(host => host.Workspaces, (_, _) => WatchAll(context.Host()));

        // While the plugin is on, chats draw A2UI in replies and tool results; off, they show it as plain text.
        var renderer = ChatInlineRenderers.RegisterA2ui(new A2uiChatRenderer(() => context.Settings<A2uiSettings>().LoadWebMedia, delivery,
            note => context.Notify(PluginNotificationKind.Info, note)));
        context.SettingsSection(new("Agent UI", A2uiContract.Manifest.Icon, () => new A2uiSettingsView(context)));
        context.Companion(new CompanionRegistration(Kind, "Agent UI", A2uiContract.Manifest.Icon, host =>
        {
            Watch(host.WorkspaceId);
            return clients.Get(host) is not null;
        }, host => new A2uiPane(context, clients, delivery, host))
        {
            InstanceTitle = host => clients.Get(host)?.Shown is { } surface ? A2uiClients.Title(surface) : null,
            Items = host => clients.Get(host) is { } client ? [.. client.Surfaces.Select(A2uiClients.Title)] : [],
            ItemDetails = host => clients.Get(host) is { } client
                ? [.. client.Surfaces.Select(surface => new CompanionItem(A2uiClients.Title(surface)) { Current = surface == client.Shown })] : [],
            SelectItem = clients.Select
        });
        return () =>
        {
            renderer.Dispose();
            watching.Dispose();
            foreach (var workspace in subscriptions.Keys) delivery.Keep(workspace, []);
            foreach (var subscription in subscriptions.Values) subscription.Dispose();
            subscriptions.Clear();
        };
    }
}