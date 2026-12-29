using System.Runtime.CompilerServices;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Protocol;
using Tereditor.Plugins.Api;

namespace Tereditor.Host.Client;

/// <summary>Interactive clients retry a dropped host with bounded exponential backoff.</summary>
internal static class StateAdapterDefaults
{
    internal static readonly TimeSpan InitialReconnect = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MaxReconnect = TimeSpan.FromSeconds(3);
}

/// <summary>Feature gates: a feature is served only when a handshake arrived and its version reaches the feature's.</summary>
public static class HostCapabilities
{
    /// <summary>Null means no handshake yet, which is unsupported.</summary>
    public static bool Supports(int? hostVersion, int introducedAt) => hostVersion is { } version && version >= introducedAt;
}

public sealed class LocalStateAdapter(IHostStateService host) : IHostStateService
{
    public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => host.GetHandshakeAsync(cancellationToken);
    public ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default) => host.GetStateAsync(cancellationToken);
    // A change persists state.json and closes terminals of a closed project, so it runs on the thread pool, never the caller's dispatcher.
    public ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default) => OffDispatcher.Run(() => host.ChangeAsync(changes, cancellationToken));
    public IAsyncEnumerable<HostState> WatchAsync(CancellationToken cancellationToken = default) => host.WatchAsync(cancellationToken);
    public IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default) => host.WatchLifecycleAsync(cancellationToken);
}

public sealed class RemoteStateAdapter : IHostStateService, IDisposable
{
    private readonly RpcChannel channel;
    private readonly IStateRpc service;
    private readonly string token;
    private readonly HostConnection connection;

    /// <summary>Adapters of one client share <paramref name="connection"/>, which learns the host's version from each handshake.</summary>
    public RemoteStateAdapter(Uri address, string token, HostConnection? connection = null)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A host session token is required.", nameof(token));
        this.token = token; this.connection = connection ?? new();
        channel = new RpcChannel(address, this.connection);
        service = channel.CreateService<IStateRpc>();
    }

    private CallContext Context(CancellationToken ct, bool stream = false) => new(new CallOptions(
        headers: new Metadata { { "authorization", $"Bearer {token}" } },
        deadline: stream ? null : DateTime.UtcNow.AddSeconds(60), cancellationToken: ct));

    /// <summary>A host that does not implement the handshake predates it and reports version 0.</summary>
    public async ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await service.HandshakeAsync(new() { ClientProtocolVersion = HostProtocol.Current }, Context(cancellationToken));
            connection.HostVersion = reply.ProtocolVersion;
            return new(reply.ProtocolVersion, reply.HostVersion);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented) { connection.HostVersion = 0; return new(0, ""); }
    }

    public async ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default)
        => Map(await service.GetStateAsync(new(), Context(cancellationToken)));

    public async ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default)
        => Map(await service.ChangeAsync(new()
        {
            Changes = changes.Select(change => new StateChangeMessage { Kind = change.Kind, Key = change.Key, Value = change.Value }).ToList()
        }, Context(cancellationToken)));

    /// <summary>
    /// Ends with an exception when the transport drops; the caller resubscribes and receives a fresh snapshot. An
    /// <see cref="ObjectDisposedException"/> means the channel is gone for good, so the caller must stop instead.
    /// </summary>
    public async IAsyncEnumerable<HostState> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var reply in service.WatchAsync(new(), Context(cancellationToken, stream: true)).WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return Map(reply);
    }

    public async IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var message in service.WatchLifecycleAsync(new(), Context(cancellationToken, stream: true)).WithCancellation(cancellationToken))
            yield return new(message.Channel, message.Kind, message.ProjectRoot, message.WorkspaceId,
                message.Workspace is { } workspace ? WorkspaceMessages.Map(workspace) : null);
    }

    private static HostState Map(StateReply reply) => new()
    {
        Revision = reply.Revision,
        Settings = new()
        {
            Theme = reply.Settings.Theme,
            ThemeMode = reply.Settings.ThemeMode,
            SystemLight = reply.Settings.SystemLight,
            SystemDark = reply.Settings.SystemDark,
            FileLineWidth = reply.Settings.FileLineWidth,
            FileLineWidthBounded = !reply.Settings.FileLineWidthUnbounded,
            MarkdownLineWidth = reply.Settings.MarkdownLineWidth,
            MarkdownLineWidthBounded = !reply.Settings.MarkdownLineWidthUnbounded,
            TerminalReplayKb = reply.Settings.TerminalReplayKb,
            TerminalKeepAfterExit = reply.Settings.TerminalKeepAfterExit,
            TerminalUndoCloseSeconds = reply.Settings.TerminalUndoCloseSeconds,
            FileTypeIconsEnabled = !reply.Settings.FileTypeIconsDisabled,
            FileTypeIconStyle = reply.Settings.FileTypeIconStyle is "colored" or "material" or "hidden" ? reply.Settings.FileTypeIconStyle : "",
            ShellIntegrationEnabled = !reply.Settings.ShellIntegrationDisabled,
            NotificationsEnabled = !reply.Settings.NotificationsDisabled,
            TerminalNotificationsEnabled = !reply.Settings.TerminalNotificationsDisabled,
            TerminalOptionAsAlt = reply.Settings.TerminalOptionAsAlt,
            ServeOnStart = reply.Settings.ServeOnStart,
            AgentIconsColored = reply.Settings.AgentIconsColored,
            OnboardingDone = reply.Settings.OnboardingDone,
            ChangesOutlineWidth = HostSettings.ValidChangesOutlineWidth(reply.Settings.ChangesOutlineWidth) ? reply.Settings.ChangesOutlineWidth : 0,
            DeveloperMode = reply.Settings.DeveloperMode,
            ExtraPath = reply.Settings.ExtraPath,
            GlobalTabs = reply.Settings.GlobalTabs,
            FileLanguages = reply.Settings.FileLanguages ?? "",
            DefaultAgent = HostSettings.ValidDefaultAgent(reply.Settings.DefaultAgent ?? "") ? reply.Settings.DefaultAgent ?? "" : "",
            BellFeatures = HostSettings.NormalizeBellFeatures(reply.Settings.BellFeatures) is { } bell && reply.Settings.BellFeatures.Length > 0 ? bell : HostSettings.DefaultBellFeatures,
            CustomHighlighting = reply.Settings.CustomHighlighting,
            VerticalCenterTabs = reply.Settings.VerticalCenterTabs,
            VerticalTabsInProjects = reply.Settings.VerticalTabsInProjects,
            WindowDecorations = reply.Settings.WindowDecorations,
            ActiveKeymap = reply.Settings.ActiveKeymap,
            EditorTabWidth = reply.Settings.EditorTabWidth,
            Accent = reply.Settings.Accent ?? "",
            TerminalHiddenChips = HostSettings.NormalizeTerminalHiddenChips(reply.Settings.TerminalHiddenChips ?? "") ?? "",
            GroupWorkspacesUnderCreator = reply.Settings.GroupWorkspacesUnderCreator,
            EditorLineNumbers = !reply.Settings.EditorLineNumbersHidden,
            EditorIndentWithTabs = reply.Settings.EditorIndentWithTabs,
            EditorDetectIndent = !reply.Settings.EditorDetectIndentOff,
            EditorZoomGestures = !reply.Settings.EditorZoomGesturesOff,
            EditorSoftWrap = reply.Settings.EditorSoftWrap,
            DiffSoftWrap = reply.Settings.DiffSoftWrap,
            EditorFontFamily = reply.Settings.EditorFontFamily ?? "",
            EditorLineHeight = reply.Settings.EditorLineHeight,
            LanguageServers = reply.Settings.LanguageServers,
            LanguageTools = reply.Settings.LanguageTools,
            LanguageLimits = reply.Settings.LanguageLimits,
            JavaKotlinProvider = reply.Settings.JavaKotlinProvider,
            LspEnabled = reply.Settings.LspEnabled
        },
        KeymapPresets = reply.KeymapPresets.Select(preset => new KeymapPreset(preset.Name, preset.Layout)).ToArray(),
        Projects = reply.Projects.ToArray(),
        RecentProjects = reply.RecentProjects.ToArray(),
        ProjectRecords = reply.ProjectRecords.Select(record => new ProjectRecord(record.Id, record.Path, record.Slug, record.LastOpened)).ToArray(),
        WorkspaceLabels = reply.Labels.ToDictionary(label => label.Path, label => label.Label),
        UnreadWorkspaces = reply.UnreadWorkspaces.ToDictionary(entry => entry.Path, entry => entry.Reference),
        ProjectLabels = reply.ProjectLabels.ToDictionary(label => label.Path, label => label.Label),
        ForgeChoices = reply.ForgeChoices.ToDictionary(label => label.Path, label => label.Label),
        TereditorExcludeDeclined = reply.TereditorExcludeDeclined.ToArray(),
        WorkspaceLanguages = reply.WorkspaceLanguages.ToDictionary(entry => entry.Path, entry => entry.Reference),
        ProjectLanguageAutostart = reply.ProjectLanguageAutostart.ToDictionary(entry => entry.Path, entry => entry.Reference),
        ProjectLanguageHidden = reply.ProjectLanguageHidden.ToDictionary(entry => entry.Path, entry => entry.Reference),
        LanguageDeaths = reply.LanguageDeaths.ToDictionary(entry => entry.Path, entry => entry.Reference),
        ProjectLanguageFiles = reply.ProjectLanguageFiles.ToDictionary(entry => entry.Path, entry => entry.Reference),
        WorkspaceBases = reply.Bases.ToDictionary(entry => entry.Path, entry => entry.Reference),
        WorkspaceDiffBases = reply.DiffBases.ToDictionary(entry => entry.Path, entry => entry.Reference),
        Workspaces = reply.Workspaces.Select(WorkspaceMessages.Map).ToArray(),
        PluginSettings = reply.PluginSettings.ToDictionary(space => space.Id, space => JsonSerializer.Deserialize(space.Json, PluginJson.TypeInfo<JsonElement>())),
        PluginPaths = reply.PluginPaths.ToArray(),
        Plugins = PluginWire.Map(reply.Plugins),
        TerminalAgents = reply.TerminalAgents.Select(agent => new TerminalAgent(new(agent.WorkspaceId, agent.TabKey), new(agent.Kind, agent.Command)
        {
            SessionId = agent.SessionId.Length == 0 ? null : agent.SessionId,
            Cwd = agent.Cwd.Length == 0 ? null : agent.Cwd,
            Model = agent.Model.Length == 0 ? null : agent.Model,
            Effort = agent.Effort.Length == 0 ? null : agent.Effort,
            LaunchedByUi = agent.LaunchedByUi,
            CodeMode = agent.CodeMode
        })).ToArray(),
        TerminalTitles = reply.TerminalTitles.Select(title => new TerminalTitle(new(title.WorkspaceId, title.TabKey), title.Title,
            Enum.IsDefined((TerminalTitleSource)title.Source) ? (TerminalTitleSource)title.Source : TerminalTitleSource.User)).ToArray(),
        GlobalChats = reply.GlobalChats.Select(chat => new GlobalChat(chat.Scheme, chat.Id, chat.Title, chat.Opened)).ToArray(),
        WorkspaceCreators = reply.WorkspaceCreators.Select(entry => new WorkspaceCreatorEntry(entry.Path, new(entry.WorkspaceId, entry.TabKey))).ToArray(),
        Platform = Enum.TryParse<HostPlatform>(reply.Platform, ignoreCase: true, out var platform) ? platform : null,
        HomeDirectory = reply.HomeDirectory.Length == 0 ? null : reply.HomeDirectory,
        ConnectedThroughTailscale = reply.ConnectedThroughTailscale,
        PendingEmigrations = reply.PendingEmigrations.Select(request => new TerminalEmigrationRequest(request.Id, new(request.WorkspaceId, request.TabKey), request.Target, request.Reason)).ToArray(),
        OwnedProcesses = reply.OwnedProcesses.Select(owned => new OwnedProcessInfo(new(owned.WorkspaceId, owned.TabKey), owned.Pid, owned.Description)).ToArray(),
        FailedEmigrations = reply.FailedEmigrations.Select(request => new TerminalEmigrationRequest(request.Id, new(request.WorkspaceId, request.TabKey), request.Target, request.Reason)).ToArray(),
        ResumeOffers = reply.ResumeOffers.Select(offer => new TerminalResumeOffer(new(offer.WorkspaceId, offer.TabKey), offer.Agent, offer.SessionId, offer.OpenElsewhere, offer.OwnerText, offer.QuitConfirmation, offer.Progress)).ToArray(),
        GuardNotices = reply.GuardNotices.Select(notice => new TerminalGuardNotice(new(notice.WorkspaceId, notice.TabKey), notice.Text, notice.Lines.ToArray(), notice.Count, notice.Sequence)).ToArray(),
        ToolPath = reply.ToolPath is { } tools ? new HostToolPath(tools.Path, tools.Source, tools.Shell, tools.Problem) : null
    };

    public void Dispose() => channel.Dispose();
}