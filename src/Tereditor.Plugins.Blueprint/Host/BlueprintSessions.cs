using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.A2ui;

namespace Tereditor.Plugins.Blueprint.Host;

internal sealed record PersistedBlueprint(BlueprintSource Source, BlueprintAgentId AgentId,
    BlueprintAuthor? Author = null, bool Closed = false);

internal sealed class BlueprintSessions(
    Func<Dictionary<string, PersistedBlueprint>> read,
    Action<Dictionary<string, PersistedBlueprint>> write,
    Action<BlueprintChangedPayload> publish)
{
    private readonly Dictionary<string, Session> sessions = [];

    /// <summary>Runs right before a changed file is compared and written, for checks that write in between.</summary>
    internal Action? Writing { get; init; }

    private sealed class Session(string workspaceId, string path, BlueprintSource source, BlueprintAgentId agentId,
        BlueprintAuthor? author = null)
    {
        public string WorkspaceId { get; } = workspaceId;
        public string Path { get; } = path;
        public BlueprintSource Source { get; } = source;
        public BlueprintAgentId AgentId { get; } = agentId;
        public BlueprintAuthor? Author { get; set; } = author;

        /// <summary>The file as it was last read or written; null while there is none.</summary>
        public BlueprintFile? File { get; set; }

        /// <summary>The last file whose tree could be read: an agent's half-written tree is not what the next one is compared with.</summary>
        public BlueprintFile? Whole { get; set; }

        /// <summary>What the agent's last rewrite changed.</summary>
        public IReadOnlyList<BlueprintChange> Changes { get; set; } = [];
        public List<BlueprintEdit> PendingEdits { get; } = [];

        /// <summary>The values the user set and the agent has kept, by path.</summary>
        public Dictionary<string, JsonNode> Mine { get; } = new(StringComparer.Ordinal);
    }

    private void Remember(Session session)
    {
        var records = read();
        records[session.WorkspaceId] = new(session.Source, session.AgentId, session.Author);
        write(records);
    }

    // --- The file -------------------------------------------------------------------------------------------------------------------

    private static string FileIn(string workspace) => Path.Combine(workspace, BlueprintContract.File);

    /// <summary>The file's bytes, at most one more than the format takes; null when there is no readable file.</summary>
    private static byte[]? Bytes(string workspace)
    {
        try
        {
            using var stream = new FileStream(FileIn(workspace), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Bytes(stream);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static byte[] Bytes(FileStream stream)
    {
        var buffer = new byte[Math.Min(stream.Length, BlueprintFormat.MaxBytes + 1)];
        return buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)).ToArray();
    }

    internal static BlueprintFile? ReadFile(string workspace) => Bytes(workspace) is { } bytes ? BlueprintFormat.Read(bytes) : null;

    /// <summary>
    /// Changes the file as it stands on disk now, so nothing another writer saved is lost: the change is applied to the bytes just read
    /// and written only while the file still holds them, otherwise it is applied again to the newer text. The file is written in place,
    /// so its mode and a link to it stay. Where the system does not enforce file sharing, a save between the comparison and the write can
    /// still be lost.
    /// </summary>
    private BlueprintFile Save(Session session, Func<BlueprintFile, BlueprintFile> change)
    {
        for (var turn = 0; turn < 10; turn++)
        {
            var bytes = Bytes(session.Path) ?? throw new InvalidOperationException($"{BlueprintContract.File} cannot be read.");
            var current = BlueprintFormat.Read(bytes);
            Adopt(session, current);
            if (!current.Writable) throw new InvalidOperationException(current.Problem ?? $"{BlueprintContract.File} is not valid UTF-8, so it was not changed.");
            var changed = BlueprintFormat.Describe(change(session.File!));
            if (changed.Text == current.Text) return changed;
            var next = new UTF8Encoding(false).GetBytes(changed.Text);
            if (next.Length > BlueprintFormat.MaxBytes) throw new InvalidOperationException($"{BlueprintContract.File} would be larger than {BlueprintFormat.MaxBytes / 1024 / 1024} MB, so it was not changed.");
            Writing?.Invoke();
            using var stream = new FileStream(FileIn(session.Path), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (!Bytes(stream).AsSpan().SequenceEqual(bytes)) continue;
            stream.Position = 0;
            stream.Write(next);
            stream.SetLength(next.Length);
            stream.Flush();
            session.File = changed;
            if (changed.Surface is not null) session.Whole = changed;
            return changed;
        }
        throw new InvalidOperationException($"Something else keeps writing {BlueprintContract.File}. Try again.");
    }

    /// <summary>Takes over a file another writer may have changed. True when it did.</summary>
    private static bool Adopt(Session session, BlueprintFile? next)
    {
        if (session.File?.Text == next?.Text && session.File?.Problem == next?.Problem && session.File is null == next is null) return false;
        if (next is null) (session.Changes, session.Whole) = ([], null);
        else if (session.File is { } before)
        {
            // A write that changes nothing the user sees (a description brought up to date) keeps the last notice.
            if (Diff(before, session.Whole ?? before, next, session.Mine) is { Count: > 0 } changes) session.Changes = changes;
            if (next.Surface is { } surface)
                foreach (var (path, value) in session.Mine.ToArray())
                    if (!JsonNode.DeepEquals(ValueAt(surface, path), value)) session.Mine.Remove(path);
        }
        session.File = next;
        if (next?.Surface is not null) session.Whole = next;
        return true;
    }

    private static JsonNode? ValueAt(A2uiSurface surface, string path)
    {
        try { return JsonPointer.Get(surface.Data, path); }
        catch (A2uiException) { return null; }
    }

    private static bool Refresh(Session session) => Adopt(session, ReadFile(session.Path));

    // --- The state ------------------------------------------------------------------------------------------------------------------

    private static BlueprintState StateOf(Session session)
    {
        var file = session.File;
        var parts = file?.Parts ?? [];
        // A staged rewrite follows its passage by the text it started from; without that text it has no place.
        var placed = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < session.PendingEdits.Count; index++)
        {
            var edit = session.PendingEdits[index];
            var place = file is null ? null : Place(file, edit);
            if (place is not null && !placed.Add(place.Id)) place = null;
            session.PendingEdits[index] = edit with { BlockId = place?.Id ?? edit.BlockId, Conflict = place is null };
        }
        var staged = session.PendingEdits.Where(edit => !edit.Conflict).ToDictionary(edit => edit.BlockId, edit => edit.After);
        BlueprintBlock Block(BlueprintPart part) => part.ComponentId is { } component
            ? new BlueprintReference(part.Id, component, part.Problem)
            : new BlueprintProse(part.Id, staged.GetValueOrDefault(part.Id) ?? file!.Passage(part));
        return new(session.WorkspaceId, session.Source, file?.Title() ?? BlueprintPrompts.DescribeSource(session.Source),
            session.AgentId, session.Author, file is null ? BlueprintPhase.Awaiting : BlueprintPhase.Ready,
            new([.. parts.Select(Block)], file?.Surface is null ? null : file.Session!.Snapshot().ToJsonString(), file?.Problem),
            session.Changes, [.. session.PendingEdits], parts.ToDictionary(part => part.Id, part => new BlueprintBlockLines(part.Line, part.EndLine)));
    }

    private static BlueprintPart? Place(BlueprintFile file, BlueprintEdit edit)
    {
        var same = file.Parts.Where(part => part.ComponentId is null && file.Passage(part) == edit.Before).ToArray();
        return same.FirstOrDefault(part => part.Id == edit.BlockId) ?? same.FirstOrDefault();
    }

    private BlueprintState Publish(Session session)
    {
        var state = StateOf(session);
        publish(new(session.WorkspaceId, state));
        return state;
    }

    private Session Require(string workspaceId) => sessions.GetValueOrDefault(workspaceId)
        ?? throw new InvalidOperationException($"No blueprint in workspace {workspaceId}");

    public BlueprintState Open(string workspaceId, string path, BlueprintSource source, BlueprintAgentId agentId)
    {
        var session = new Session(workspaceId, path, source, agentId);
        sessions[workspaceId] = session;
        Remember(session);
        Refresh(session);
        return StateOf(session);
    }

    public BlueprintState? Get(string workspaceId, string? path)
    {
        if (!sessions.TryGetValue(workspaceId, out var session) && path is not null)
        {
            var record = read().GetValueOrDefault(workspaceId);
            if (record?.Closed == true || record is null && !File.Exists(FileIn(path))) return null;
            session = new(workspaceId, path, record?.Source ?? new BlueprintProduct(),
                record?.AgentId ?? BlueprintAgentId.Claude, record?.Author);
            sessions[workspaceId] = session;
            if (record is null) Remember(session);
            Refresh(session);
            return StateOf(session);
        }
        // Another client may still show the older text.
        return session is null ? null : Refresh(session) ? Publish(session) : StateOf(session);
    }

    public BlueprintAuthor? Author(string workspaceId) => sessions.GetValueOrDefault(workspaceId)?.Author;

    public string? Folder(string workspaceId) => sessions.GetValueOrDefault(workspaceId)?.Path;

    public void SetAuthor(string workspaceId, BlueprintAuthor author)
    {
        var session = Require(workspaceId);
        session.Author = author;
        Remember(session);
        Refresh(session);
        Publish(session);
    }

    public void NoteAuthorSession(string workspaceId, string tabKey, string agentSessionId)
    {
        if (sessions.GetValueOrDefault(workspaceId) is not { Author: BlueprintTerminalAuthor author } session ||
            author.TabKey != tabKey || author.AgentSessionId == agentSessionId) return;
        session.Author = author with { AgentSessionId = agentSessionId };
        Remember(session);
        Refresh(session);
        Publish(session);
    }

    public void NoteFileChanged(string workspaceId)
    {
        if (sessions.GetValueOrDefault(workspaceId) is { } session && Refresh(session)) Publish(session);
    }

    // --- What the user does ---------------------------------------------------------------------------------------------------------

    /// <summary>Writes values the user changed into the tree and the words that describe them. Returns what to tell the agent.</summary>
    public string? Set(string workspaceId, IReadOnlyList<BlueprintValue> values)
    {
        var session = Require(workspaceId);
        var wanted = values.Select(value => (value.Path, Value: Clean(JsonNode.Parse(value.Value.GetRawText())))).ToArray();
        var before = session.File?.Text;
        var told = new List<string>();
        try
        {
            var saved = Save(session, file =>
            {
                told.Clear();
                foreach (var (path, value) in wanted)
                {
                    // Only a value an input of the text shows may change, and only to what that input can hold.
                    var input = file.Inputs().FirstOrDefault(input => input.Path == path)
                        ?? throw new InvalidOperationException(file.Problem ?? $"The file no longer has an input for {path}.");
                    if (value is null || !BlueprintFormat.Fits(input.Node.Type, value)) throw new InvalidOperationException($"The value for {input.Node.ComponentId} has the wrong type.");
                    if (JsonNode.DeepEquals(ValueAt(file.Surface!, path), value)) continue;
                    file = BlueprintFormat.Set(file, path, value);
                    var now = file.Inputs().First(input => input.Path == path).Node;
                    told.Add($"{now.ComponentId} is now \"{A2uiDescription.Value(file.Session!, now)}\"");
                }
                return file;
            });
            foreach (var (path, value) in wanted) session.Mine[path] = value!;
            if (told.Count > 0) return BlueprintPrompts.Reconcile(told);
            return null;
        }
        finally { if (session.File?.Text != before) Publish(session); }
    }

    /// <summary>The value with every text in it as <see cref="BlueprintPrompts.Plain"/> leaves it.</summary>
    private static JsonNode? Clean(JsonNode? value) => value switch
    {
        JsonArray list => new JsonArray([.. list.Select(item => Clean(item?.DeepClone()))]),
        JsonValue text when text.GetValueKind() == JsonValueKind.String => JsonValue.Create(BlueprintPrompts.Plain(text.GetValue<string>())),
        _ => value
    };

    public void Edit(string workspaceId, string blockId, string before, string after)
    {
        var session = Require(workspaceId);
        Refresh(session);
        // The pane shows a staged rewrite as the passage, so a second edit starts from the first one's text.
        var at = session.PendingEdits.FindIndex(edit => edit.BlockId == blockId && edit.After == before);
        var original = at >= 0 ? session.PendingEdits[at].Before : before;
        if (at >= 0) session.PendingEdits.RemoveAt(at);
        if (original != after) session.PendingEdits.Add(new(blockId, original, after));
        Publish(session);
    }

    public string? ConfirmEdits(string workspaceId)
    {
        var session = Require(workspaceId);
        var written = new List<BlueprintEdit>();
        try
        {
            Save(session, file =>
            {
                written.Clear();
                foreach (var edit in session.PendingEdits)
                {
                    if (Place(file, edit) is not { } place) continue;
                    file = BlueprintFormat.Replace(file, place, edit.After);
                    written.Add(edit);
                }
                return file;
            });
            session.PendingEdits.RemoveAll(written.Contains);
        }
        finally { Publish(session); }
        return written.Count == 0 ? null : BlueprintPrompts.Reconcile(written.Select(edit => edit.After.Length == 0 ? "I removed the passage: " + edit.Before : "a passage now reads: " + edit.After));
    }

    public void DiscardEdits(string workspaceId)
    {
        var session = Require(workspaceId);
        if (session.PendingEdits.Count == 0) return;
        session.PendingEdits.Clear();
        Refresh(session);
        Publish(session);
    }

    /// <summary>What to tell the agent about a button the user pressed.</summary>
    public string Act(string workspaceId, string componentId, JsonElement action)
    {
        var session = Require(workspaceId);
        Refresh(session);
        if (session.File?.Surface is not { } surface || !surface.Components.TryGetValue(componentId, out var button) || button["component"]?.GetValue<string>() != "Button")
            throw new InvalidOperationException($"The file no longer has the button {componentId}.");
        return BlueprintPrompts.Pressed(componentId, action);
    }

    public void Close(string workspaceId)
    {
        sessions.Remove(workspaceId);
        var records = read();
        records[workspaceId] = new(new BlueprintProduct(), BlueprintAgentId.Claude, Closed: true);
        write(records);
    }

    // --- Changes --------------------------------------------------------------------------------------------------------------------

    private static string Title(BlueprintFile file, A2uiNode node) => A2uiDescription.IsInput(node.Type) ? A2uiDescription.Title(file.Session!, node) : node.ComponentId;

    /// <summary>What a rewrite changed, in the words of the pane.</summary>
    /// <param name="text">The file before, for the passages.</param>
    /// <param name="before">The last file before whose tree could be read, for the components.</param>
    /// <param name="next">The file now.</param>
    /// <param name="mine">The values the user had set.</param>
    internal static IReadOnlyList<BlueprintChange> Diff(BlueprintFile text, BlueprintFile before, BlueprintFile next, IReadOnlyDictionary<string, JsonNode> mine)
    {
        var changes = new List<BlueprintChange>();
        // A tree that cannot be read right now (an agent is still writing it) says nothing about its components.
        if (before.Surface is not null && next.Surface is not null)
        {
            static Dictionary<string, BlueprintPart> Shown(BlueprintFile file) => file.Parts.Where(part => part.Node is not null).ToDictionary(part => part.ComponentId!);
            var (old, now) = (Shown(before), Shown(next));
            foreach (var (id, part) in now)
            {
                if (!old.TryGetValue(id, out var prior)) { changes.Add(new BlueprintComponentAdded(id, Title(next, part.Node!))); continue; }
                var values = before.Inputs().Where(input => input.ReferenceId == prior.Id).ToLookup(input => input.Node.Key);
                var changed = false;
                foreach (var input in next.Inputs().Where(input => input.ReferenceId == part.Id))
                {
                    if (values[input.Node.Key].FirstOrDefault() is not { } was) continue;
                    var (from, to) = (A2uiDescription.Value(before.Session!, was.Node), A2uiDescription.Value(next.Session!, input.Node));
                    if (from == to) continue;
                    changed = true;
                    changes.Add(new BlueprintValueChanged(id, Title(next, input.Node), Short(from), Short(to),
                        input.Path is { } path && mine.TryGetValue(path, out var set) && !JsonNode.DeepEquals(ValueAt(next.Surface, path), set)));
                }
                if (!changed && BlueprintFormat.Comment(before.Session!, prior.Node!) != BlueprintFormat.Comment(next.Session!, part.Node!)) changes.Add(new BlueprintComponentChanged(id, Title(next, part.Node!)));
            }
            foreach (var (id, part) in old)
                if (!now.ContainsKey(id)) changes.Add(new BlueprintComponentRemoved(id, Title(before, part.Node!)));
        }
        static string[] Passages(BlueprintFile file) => [.. file.Parts.Where(part => part.ComponentId is null).Select(part => Regex.Replace(file.Passage(part), @"\s+", " "))];
        var rewritten = Passages(next).Except(Passages(text)).Count();
        if (rewritten > 0) changes.Add(new BlueprintProseChanged(rewritten));
        return changes;
    }

    private static string Short(string value)
    {
        var line = Regex.Replace(value, @"\s+", " ");
        return line.Length <= 80 ? line : line[..80] + "…";
    }
}