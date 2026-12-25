using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>A conversation one of tereditor's terminals had, kept so "Resume a session…" can offer it.</summary>
internal sealed record AntigravityConversation(string WorkspaceId, string Id)
{
    public string Title { get; init; } = "";
}

/// <summary>The program as it was last probed, kept so a tab revived before the first probe gets the right line.</summary>
internal sealed record AntigravityProbe(string Command, string Version);

[JsonSerializable(typeof(List<AntigravityConversation>))]
[JsonSerializable(typeof(AntigravityProbe))]
internal sealed partial class AntigravityHostJson : JsonSerializerContext;

/// <summary>
/// The host's side of Antigravity in a terminal: the folder each terminal's session gets (<see cref="AntigravitySession"/>), the loopback routes
/// its title command and hook call, the process poll that recognizes an <c>agy</c> (a typed one too), the revive line and the list of
/// conversations to resume. None of it reads the Presentation setting, so changing it leaves open tabs alone.
/// </summary>
internal sealed class AntigravityTerminals : IDisposable
{
    private const string ConversationsState = "conversations", ProbeState = "probe";

    /// <summary>The most conversations kept per workspace.</summary>
    public const int Kept = 50;

    private readonly IPluginHostContext context;
    private readonly string userHome, root;
    private readonly AgentIde ide;
    private readonly AgentWatch watch;
    private readonly ConcurrentDictionary<TerminalRef, AntigravityReport> reports = new();
    // The terminals whose folder carries the tools and the hook, so their IDE context works.
    private readonly ConcurrentDictionary<TerminalRef, bool> equipped = new();
    private readonly Lock gate = new();
    private volatile AntigravityStatus? status;

    public AntigravityTerminals(IPluginHostContext context, string userHome)
    {
        this.context = context;
        this.userHome = userHome;
        root = Path.Combine(context.StateDirectory ?? Path.Combine(Path.GetTempPath(), "tereditor-antigravity"), "sessions");
        ide = new AgentIde(context);
        if (context.ReadState<AntigravityProbe?>(ProbeState, null) is { } probed && probed.Command == Command)
            status = new(true, probed.Command) { Version = probed.Version, Extras = Extras(probed.Version) };
        context.Method(AntigravityContract.Status, async (_, _, _) => await Task.Run(ProbeAsync));
        context.Method(AntigravityContract.Reports, (p, _, _) =>
            ValueTask.FromResult<IReadOnlyList<AntigravityReport>>([.. reports.Values.Where(report => report.WorkspaceId == p.WorkspaceId)]));
        context.Method(ChatContract.Sessions, (p, _, ct) => new ValueTask<ChatSessionList>(Task.Run(() => new ChatSessionList(Conversations(p.WorkspaceId)), ct)));
        context.Route(ServeAsync);
        context.TerminalEnvironment(Equip);
        watch = new AgentWatch(AntigravityLaunch.Program,
            () => [.. context.Terminals().Where(item => item.Pid is not null).Select(item => new AgentWatchTarget(item.Terminal.WorkspaceId, item.Terminal.TabKey, item.Pid!.Value))],
            Detected, (workspaceId, tabKey) => Left(new(workspaceId, tabKey)));
        context.OnTerminal(change =>
        {
            switch (change)
            {
                case TerminalSpawned: watch.Poke(); break;
                case TerminalClosed closed:
                    watch.Forget(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
                    reports.TryRemove(closed.Terminal, out _);
                    equipped.TryRemove(closed.Terminal, out _);
                    _ = Task.Run(() => AntigravitySession.Delete(AntigravitySession.Folder(root, closed.Terminal)));
                    break;
            }
        });
        context.RevivePrefill((_, record) => record.Kind != AntigravityManifest.Id ? null : new RevivePrefill(ReviveLine(record.SessionId)) { Program = true, Fresh = ReviveLine(null) });
        _ = Task.Run(() =>
        {
            try { AntigravitySession.Sweep(root, context.Terminals().Select(item => AntigravitySession.Folder(root, item.Terminal))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { context.Log.Debug("old Antigravity session folders were not removed: " + error.Message); }
        });
    }

    /// <summary>Raised after a probe, off the UI thread: the pane's entry for terminal sessions follows it.</summary>
    public event Action<AntigravityStatus>? Probed;

    private AntigravitySettings Settings => context.Settings<AntigravitySettings>();

    private string Command => AntigravityLaunch.Executable(Settings.Command);

    private static bool Extras(string? version) => !OperatingSystem.IsWindows() && AntigravityLaunch.TakesExtras(version);

    /// <summary>Runs <c>agy --version</c> and keeps the answer.</summary>
    public async Task<AntigravityStatus> ProbeAsync()
    {
        var command = Command;
        var probe = await AgentVersion.ProbeAsync(command, AntigravityLaunch.Program);
        var read = new AntigravityStatus(probe.Installed, command) { Version = probe.Version, Detail = probe.Detail, Extras = probe.Installed && Extras(probe.Version) };
        // A setting changed meanwhile: its own probe answers.
        if (command != Command) return read;
        var changed = status != read;
        status = read;
        if (read is { Installed: true, Version: { } version } && context.ReadState<AntigravityProbe?>(ProbeState, null) != new AntigravityProbe(command, version))
            context.WriteState(ProbeState, new AntigravityProbe(command, version));
        if (changed) Probed?.Invoke(read);
        return read;
    }

    /// <summary>The tab's own conversation again, or a new session. Without a known id the session starts fresh: the newest conversation of the folder could be another tab's.</summary>
    internal string ReviveLine(string? conversation)
    {
        var settings = Settings;
        var extras = status is { Extras: true };
        return AntigravityLaunch.Line(settings.Command, new()
        {
            Windows = OperatingSystem.IsWindows(),
            Report = extras,
            Tools = extras && settings.Mcp,
            Model = settings.Model,
            Effort = settings.Effort,
            Mode = settings.Mode,
            Conversation = AntigravityLaunch.IsConversationId(conversation) ? conversation : null
        });
    }

    // Every terminal gets its folder, since nobody knows which one an agy is started in; the variable alone changes nothing for a typed agy.
    private IReadOnlyDictionary<string, string> Equip(TerminalRef terminal)
    {
        if (OperatingSystem.IsWindows()) return new Dictionary<string, string>();
        var folder = AntigravitySession.Folder(root, terminal);
        try
        {
            var token = context.TerminalToken(terminal);
            var own = context.PublicBaseUrl();
            AntigravitySession.Write(folder, new(AgentToolsReader.McpUrl(context, terminal), $"{own}/status/{token}", $"{own}/prompt/{token}",
                AgentInstructions.Compose("terminal", context.PromptTexts(AntigravityManifest.Id, PromptPlacement.ToolList, terminal.WorkspaceId), context.PromptTexts(AntigravityManifest.Id, PromptPlacement.Section, terminal.WorkspaceId)))
            {
                OwnTitle = AntigravitySession.OwnTitle(userHome)
            });
            equipped[terminal] = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            context.Log.Warn("the Antigravity session folder was not written: " + error.Message);
        }
        return new Dictionary<string, string> { [AntigravityLaunch.DirectoryVariable] = folder };
    }

    private void Detected(string workspaceId, string tabKey, int pid)
    {
        var terminal = new TerminalRef(workspaceId, tabKey);
        var existing = context.AgentRecord(terminal);
        if (existing is not null && existing.Kind != AntigravityManifest.Id) return;
        var byUi = ProcessSnapshot.CaptureUiLaunch(pid, AntigravityLaunch.UiLaunchPrefix);
        // A typed agy without an id starts a new conversation, so the id of the one before it no longer names this session.
        var id = AntigravityLaunch.ConversationOf(ProcessSnapshot.CaptureCommand(pid) ?? "") ?? reports.GetValueOrDefault(terminal)?.ConversationId ?? (byUi == false ? null : existing?.SessionId);
        context.SetAgentRecord(terminal, (existing ?? new(AntigravityManifest.Id, Command)) with { SessionId = id, LaunchedByUi = byUi });
    }

    private void Left(TerminalRef terminal)
    {
        if (context.AgentRecord(terminal)?.Kind == AntigravityManifest.Id) context.SetAgentRecord(terminal, null);
        reports.TryRemove(terminal, out _);
        ide.Forget(terminal);
    }

    private static ValueTask<PluginHttpResponse> Reply(int code, string text) => ValueTask.FromResult(new PluginHttpResponse(code) { Body = Encoding.UTF8.GetBytes(text) });

    private async ValueTask<PluginHttpResponse> ServeAsync(PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var cut = request.Subpath.IndexOf('/');
        var (kind, token) = cut < 0 ? ("", "") : (request.Subpath[..cut], request.Subpath[(cut + 1)..]);
        if (kind is not ("status" or "prompt")) return await Reply(404, "not found");
        if (request.Method != "POST") return await Reply(405, "method not allowed");
        if (context.TerminalForToken(token) is not { } terminal) return await Reply(404, "unknown terminal");
        return kind == "status" ? await Reply(200, Report(terminal, request.Body)) : await Reply(200, await PromptAsync(terminal, request.Body, cancellationToken));
    }

    /// <summary>Takes a state from the title command and answers the window title.</summary>
    private string Report(TerminalRef terminal, ReadOnlyMemory<byte> body)
    {
        AntigravityReport? next;
        lock (gate)
        {
            var previous = reports.GetValueOrDefault(terminal);
            next = AntigravityReports.Read(body, terminal, previous);
            if (next is null) return AntigravityManifest.ShortName;
            // The id is missing until the first message, and again while a resumed session loads: what the tab last had stays.
            next = next with { ConversationId = next.ConversationId ?? previous?.ConversationId };
            if (next != previous)
            {
                reports[terminal] = next;
                Record(terminal, next);
                context.Publish(AntigravityContract.Reported, next);
            }
        }
        if (Settings.Mcp && equipped.ContainsKey(terminal)) ide.Connect(terminal);
        return next.Title ?? AntigravityManifest.ShortName;
    }

    // The agent record carries what a revived tab needs; another agent's record is never taken over.
    private void Record(TerminalRef terminal, AntigravityReport report)
    {
        var existing = context.AgentRecord(terminal);
        if (existing is not null && existing.Kind != AntigravityManifest.Id) return;
        var record = (existing ?? new(AntigravityManifest.Id, Command) { LaunchedByUi = true }) with
        {
            SessionId = report.ConversationId ?? existing?.SessionId,
            Model = report.Model ?? existing?.Model,
            Effort = report.Effort ?? existing?.Effort,
            Cwd = report.Cwd ?? existing?.Cwd
        };
        if (record != existing) context.SetAgentRecord(terminal, record);
        if (report.ConversationId is not { } id) return;
        var all = context.ReadState<List<AntigravityConversation>>(ConversationsState, []);
        var known = all.FirstOrDefault(item => item.WorkspaceId == terminal.WorkspaceId && item.Id == id);
        var entry = new AntigravityConversation(terminal.WorkspaceId, id) { Title = report.Title ?? known?.Title ?? "" };
        if (entry == known) return;
        if (known is not null) all.Remove(known);
        all.Add(entry);
        // The oldest of this workspace go first; the list is in the order the conversations were last named.
        foreach (var old in all.Where(item => item.WorkspaceId == terminal.WorkspaceId).SkipLast(Kept).ToArray()) all.Remove(old);
        context.WriteState(ConversationsState, all);
    }

    /// <summary>What the hook gives a prompt: the editor selection before the first model call of a turn, nothing before the later ones.</summary>
    private async Task<string> PromptAsync(TerminalRef terminal, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        const string nothing = "{}";
        if (!Settings.Mcp) return nothing;
        try
        {
            var fields = JsonElement.Parse(body.Span);
            // Antigravity leaves a zero out or writes it; any other number is a later call of the same turn.
            if (fields.ValueKind != JsonValueKind.Object || fields.TryGetProperty("invocationNum", out var number) && !(number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var call) && call == 0)) return nothing;
        }
        catch (JsonException) { return nothing; }
        ide.Connect(terminal);
        return await ide.PromptTextAsync(terminal, cancellationToken) is not { } text ? nothing
            : new JsonObject { ["injectSteps"] = new JsonArray(new JsonObject { ["systemMessage"] = new JsonObject { ["systemMessage"] = text } }) }.ToJsonString();
    }

    /// <summary>
    /// The workspace's conversations tereditor's terminals had, newest first. Antigravity's own list names no folder, so only these are known to
    /// belong here; one whose file Antigravity deleted is left out. Reads file times: call it off the UI thread.
    /// </summary>
    private IReadOnlyList<ChatSessionInfo> Conversations(string workspaceId)
    {
        var folder = Path.Combine(userHome, ".gemini", "antigravity-cli", "conversations");
        return [.. context.ReadState<List<AntigravityConversation>>(ConversationsState, []).Where(item => item.WorkspaceId == workspaceId)
            .Select(item => (item, File: new FileInfo(Path.Combine(folder, item.Id + ".db")))).Where(pair => pair.File.Exists)
            .OrderByDescending(pair => pair.File.LastWriteTimeUtc)
            .Select(pair => new ChatSessionInfo(pair.item.Id, pair.item.Title.Length > 0 ? pair.item.Title : "Conversation " + pair.item.Id[..8], pair.File.LastWriteTimeUtc.ToString("O")))];
    }

    public void Dispose() => watch.Dispose();
}
