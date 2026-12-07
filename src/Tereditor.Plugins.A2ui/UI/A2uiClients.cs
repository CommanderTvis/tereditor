using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.A2ui;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.A2ui.UI;

/// <summary>
/// This client's copy of each tab's surfaces: one engine session per workspace and tab key, kept in step with the host.
/// A publish one step ahead applies its batch as a patch (the views keep focus and caret); anything else restores the
/// snapshot. Messages the client engine would answer are dropped: the host already answered them. UI thread only.
/// </summary>
internal sealed class A2uiClients
{
    internal sealed class Client
    {
        public A2uiSession Session { get; } = new();
        public long Seq { get; set; } = -1;

        /// <summary>The surface the pane shows, by id; null shows the newest.</summary>
        public string? Selected { get; set; }

        public IReadOnlyList<A2uiSurface> Surfaces => Session.Surfaces;

        public A2uiSurface? Shown => Session.Surfaces.FirstOrDefault(surface => surface.Id == Selected) ?? Session.Surfaces.LastOrDefault();
    }

    private readonly Dictionary<(string Workspace, string Tab), Client> clients = [];
    private readonly HashSet<string> known = [];

    /// <summary>Raised after a publish was applied or the selection moved.</summary>
    public event Action? Changed;

    public bool Knows(string workspaceId) => known.Contains(workspaceId);

    public Client? Get(CompanionHost host) => clients.GetValueOrDefault((host.WorkspaceId, host.TabKey)) is { Surfaces.Count: > 0 } client ? client : null;

    /// <summary>Applies a workspace's publish; returns the tabs that gained their first surface.</summary>
    public IReadOnlyList<string> Apply(A2uiChanged payload)
    {
        known.Add(payload.WorkspaceId);
        var opened = new List<string>();
        foreach (var (tabKey, tab) in payload.Tabs)
        {
            if (!clients.TryGetValue((payload.WorkspaceId, tabKey), out var client)) clients[(payload.WorkspaceId, tabKey)] = client = new Client();
            if (client.Seq == tab.Seq) continue;
            var had = client.Surfaces.Count > 0;
            var before = client.Surfaces.Select(surface => surface.Id).ToHashSet(StringComparer.Ordinal);
            if (client.Seq == tab.Seq - 1 && tab.Batch is { ValueKind: JsonValueKind.Array } batch)
                client.Session.Process(JsonNode.Parse(batch.GetRawText())!.AsArray().Select(message => message?.DeepClone()));
            else client.Session.Restore(JsonNode.Parse(tab.Snapshot.GetRawText()));
            client.Session.TakeOutbox();
            client.Seq = tab.Seq;
            // A new surface comes to the front.
            if (client.Surfaces.LastOrDefault(surface => !before.Contains(surface.Id)) is { } added) client.Selected = added.Id;
            if (!had && client.Surfaces.Count > 0) opened.Add(tabKey);
        }
        foreach (var key in clients.Keys.Where(key => key.Workspace == payload.WorkspaceId && !payload.Tabs.ContainsKey(key.Tab)).ToArray())
        {
            clients[key].Session.Restore(null);
            clients.Remove(key);
        }
        Changed?.Invoke();
        return opened;
    }

    public void Select(CompanionHost host, int index)
    {
        if (Get(host) is not { } client || index < 0 || index >= client.Surfaces.Count) return;
        client.Selected = client.Surfaces[index].Id;
        Changed?.Invoke();
    }

    public static string Title(A2uiSurface surface) =>
        surface.Metadata?["title"] is JsonValue title && title.GetValueKind() == JsonValueKind.String && title.GetValue<string>() is { Length: > 0 } text ? text : surface.Id;
}