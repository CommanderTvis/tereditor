using System.Globalization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>A session tereditor started or resumed with an agent: what the picker lists for an agent that cannot list its own sessions, and the title and time it lacks.</summary>
internal sealed record AcpSessionNote(string WorkspaceId, string AgentId, string SessionId)
{
    public string Title { get; init; } = "";
    /// <summary>Round-trip UTC time of the last message sent in the session.</summary>
    public string Modified { get; init; } = "";
}

internal sealed partial class AcpChatHost
{
    private const string NotesState = "history";
    private const int NotesPerAgent = 100;
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(20);
    private const int ListPages = 10;

    private static string NoteKey(string workspaceId, string agentId, string sessionId) => workspaceId + "\0" + agentId + "\0" + sessionId;

    /// <summary>Keeps what the agent can do for earlier conversations so the launcher knows whether to offer them.</summary>
    private void RememberResume(string id, string resume)
    {
        lock (recordsGate)
        {
            var all = context.ReadState<List<AcpAgentEntry>>(AgentsState, []);
            if (all.FirstOrDefault(existing => existing.Id == id) is not { } entry || entry.Resume == resume) return;
            entry.Resume = resume;
            context.WriteState(AgentsState, all);
        }
    }

    /// <summary>A session was opened or a message went to it: its time is now, and its title is the first message when it has none.</summary>
    private void NoteUse(string workspaceId, string? agentId, string? sessionId, string? text)
    {
        if (agentId is not { Length: > 0 } || sessionId is not { Length: > 0 }) return;
        lock (recordsGate)
        {
            var all = context.ReadState<Dictionary<string, AcpSessionNote>>(NotesState, []);
            var key = NoteKey(workspaceId, agentId, sessionId);
            var before = all.GetValueOrDefault(key);
            // Opening a session says nothing about use: only a message dates it and names it.
            if (text is null && before is not null) return;
            var title = before?.Title is { Length: > 0 } known ? known : Title(text);
            all[key] = new AcpSessionNote(workspaceId, agentId, sessionId)
            {
                Title = title,
                Modified = text is null ? before?.Modified ?? "" : DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };
            foreach (var stale in all.Where(pair => pair.Value.WorkspaceId == workspaceId && pair.Value.AgentId == agentId).OrderByDescending(pair => pair.Value.Modified, StringComparer.Ordinal).Skip(NotesPerAgent).Select(pair => pair.Key).ToArray())
                all.Remove(stale);
            context.WriteState(NotesState, all);
        }
    }

    private static string Title(string? text)
    {
        var line = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 80 ? line[..80].TrimEnd() + "…" : line;
    }

    /// <summary>
    /// The earlier conversations of one agent in a workspace, newest first. An agent that lists its sessions is asked (started for that alone,
    /// like a sign-in); one that can open a session but not list shows the sessions tereditor started with it; one that cannot open any shows none.
    /// A session a chat of this workspace runs now carries that chat, so choosing it focuses the tab.
    /// </summary>
    internal async Task<ChatSessionList> SessionsAsync(ChatSessionsParams p, CancellationToken cancellationToken)
    {
        var agentId = p.AgentId is { Length: > 0 } named ? named : p.ChatId is { Length: > 0 } chat ? await Task.Run(() => LoadRecord(p.WorkspaceId, chat)?.AgentId, cancellationToken) : null;
        if (ListAgents().Agents.FirstOrDefault(agent => agent.Id == agentId) is not { } entry || entry.Resume == AcpResume.None) return new([]);
        var cwd = (await context.WorkspaceAsync(p.WorkspaceId, cancellationToken))?.Path ?? p.WorkspaceId;
        var notes = (await Task.Run(() => context.ReadState<Dictionary<string, AcpSessionNote>>(NotesState, []), cancellationToken)).Values
            .Where(note => note.WorkspaceId == p.WorkspaceId && note.AgentId == entry.Id).ToDictionary(note => note.SessionId);
        IReadOnlyList<AcpListedSession>? listed = null;
        if (entry.Resume != AcpResume.Own)
        {
            try { listed = await ListFromAgentAsync(entry, cwd, cancellationToken); }
            catch (Exception error) when (error is AcpException or AcpVersionException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                var failure = AcpFailure.Describe("session/list", error, entry.Id, null, "", entry.Env.Values);
                context.Log.Warn("could not list the sessions of " + entry.Id + ": " + failure.Line + "\n" + failure.Detail);
            }
            // The probe may have learned the agent cannot open a session at all.
            if (ListAgents().Agents.FirstOrDefault(agent => agent.Id == entry.Id)?.Resume == AcpResume.None) return new([]);
        }
        var running = sessions.Where(pair => pair.Key.Item1 == p.WorkspaceId && pair.Value.AgentId == entry.Id && pair.Value.Active && pair.Value.SessionId is not null)
            .GroupBy(pair => pair.Value.SessionId!).ToDictionary(group => group.Key, group => group.First().Key.Item2);
        var rows = new List<ChatSessionInfo>();
        if (listed is not null)
            foreach (var item in listed)
            {
                notes.TryGetValue(item.SessionId, out var note);
                rows.Add(Row(item.SessionId, item.Title.Length > 0 ? item.Title : note?.Title ?? "", item.UpdatedAt.Length > 0 ? item.UpdatedAt : note?.Modified ?? "", note is not null));
            }
        else
            foreach (var note in notes.Values.Where(note => note.Title.Length > 0))
                rows.Add(Row(note.SessionId, note.Title, note.Modified, true));
        return new([.. rows.OrderByDescending(row => ParsedTime(row.LastModified))]);

        ChatSessionInfo Row(string id, string title, string modified, bool ours) => new(id, title.Length > 0 ? title : "Untitled conversation", modified)
        {
            ChatId = running.GetValueOrDefault(id),
            StartedIn = ours ? "chat" : null,
            AgentId = entry.Id
        };
    }

    private static DateTime ParsedTime(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : DateTime.MinValue;

    /// <summary>Starts the agent apart from any chat, asks <c>session/list</c> for the workspace folder (a few pages at most) and ends it. Null when the agent does not list.</summary>
    private async Task<IReadOnlyList<AcpListedSession>?> ListFromAgentAsync(AcpAgentEntry entry, string cwd, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ListLimit);
        await using var owner = await (connect is null ? LaunchAsync(entry, cwd, limit.Token) : connect(entry, cwd));
        await using var client = new AcpClient(owner.FromAgent, owner.ToAgent, new AcpAuthenticate.Refusing());
        var info = await client.InitializeAsync("tereditor", "0.1", limit.Token);
        RememberResume(entry.Id, info.ResumeSupport);
        if (info.ResumeSupport != AcpResume.List) return null;
        var found = new List<AcpListedSession>();
        string? cursor = null;
        for (var page = 0; page < ListPages; page++)
        {
            var (items, next) = await client.ListSessionsAsync(cwd, cursor, limit.Token);
            found.AddRange(items.Where(item => item.Cwd.Length == 0 || SameFolder(item.Cwd, cwd)));
            if (next is null || next == cursor) break;
            cursor = next;
        }
        return found;
    }

    private static bool SameFolder(string a, string b)
    {
        static string Clean(string path) => path.Replace('\\', '/').TrimEnd('/');
        return string.Equals(Clean(a), Clean(b), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}