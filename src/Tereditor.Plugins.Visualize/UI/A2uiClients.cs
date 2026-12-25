using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.A2ui;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Visualize.UI;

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

        public IReadOnlyList<A2uiSurface> Surfaces => Session.Surfaces;
    }

    /// <summary>What a publish did to a tab.</summary>
    /// <param name="Opened">Whether the tab gained its first surface.</param>
    /// <param name="Surface">The surface the agent created or updated last; null when it touched none (a wait, a close).</param>
    internal sealed record Change(string TabKey, bool Opened, string? Surface);

    private readonly Dictionary<(string Workspace, string Tab), Client> clients = [];
    private readonly HashSet<string> known = [];

    public bool Knows(string workspaceId) => known.Contains(workspaceId);

    public Client? Get(CompanionHost host) => clients.GetValueOrDefault((host.WorkspaceId, host.TabKey)) is { Surfaces.Count: > 0 } client ? client : null;

    /// <summary>Applies a workspace's publish; returns what it did to each tab that has news.</summary>
    public IReadOnlyList<Change> Apply(A2uiChanged payload)
    {
        known.Add(payload.WorkspaceId);
        var changes = new List<Change>();
        foreach (var (tabKey, tab) in payload.Tabs)
        {
            if (!clients.TryGetValue((payload.WorkspaceId, tabKey), out var client)) clients[(payload.WorkspaceId, tabKey)] = client = new Client();
            if (client.Seq == tab.Seq) continue;
            var had = client.Surfaces.Count > 0;
            var before = client.Surfaces.Select(surface => surface.Id).ToHashSet(StringComparer.Ordinal);
            var touched = new List<string>();
            if (client.Seq == tab.Seq - 1 && tab.Batch is { ValueKind: JsonValueKind.Array } batch)
            {
                var messages = JsonNode.Parse(batch.GetRawText())!.AsArray();
                touched.AddRange(messages.Select(Touches).OfType<string>());
                client.Session.Process(messages.Select(message => message?.DeepClone()));
            }
            else client.Session.Restore(JsonNode.Parse(tab.Snapshot.GetRawText()));
            client.Session.TakeOutbox();
            client.Seq = tab.Seq;
            // A restored snapshot does not say what changed; a surface that was not there before did.
            touched.AddRange(client.Surfaces.Where(surface => touched.Count == 0 && !before.Contains(surface.Id)).Select(surface => surface.Id));
            changes.Add(new Change(tabKey, !had && client.Surfaces.Count > 0, touched.LastOrDefault(id => client.Session.Surface(id) is not null)));
        }
        foreach (var key in clients.Keys.Where(key => key.Workspace == payload.WorkspaceId && !payload.Tabs.ContainsKey(key.Tab)).ToArray())
        {
            // The session stays: surfaces created again patch the views that still hold their picture.
            if (clients[key].Surfaces.Count > 0) clients[key].Session.Restore(null);
            clients[key].Seq = -1;
        }
        return changes;
    }

    /// <summary>Forgets a tab that has nothing to show.</summary>
    public void Drop(CompanionHost host)
    {
        if (Get(host) is null) clients.Remove((host.WorkspaceId, host.TabKey));
    }

    // The surface a message creates or updates; a deletion or a function call shows nothing new.
    private static string? Touches(JsonNode? message)
    {
        if (message is not JsonObject body) return null;
        foreach (var kind in new[] { "createSurface", "updateComponents", "updateDataModel" })
            if (body[kind] is JsonObject update && update["surfaceId"] is JsonValue id && id.TryGetValue<string>(out var surfaceId)) return surfaceId;
        return null;
    }

    public static string Title(A2uiSurface surface) =>
        surface.Metadata?["title"] is JsonValue title && title.GetValueKind() == JsonValueKind.String && title.GetValue<string>() is { Length: > 0 } text ? text : surface.Id;
}