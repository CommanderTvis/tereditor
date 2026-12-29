namespace Tereditor.Host.Protocol;

[ProtoContract]
public sealed class StateRequest { }

[ProtoContract]
public sealed class StateChangeMessage
{
    [ProtoMember(1)] public string Kind { get; set; } = "";
    [ProtoMember(2)] public string Key { get; set; } = "";
    [ProtoMember(3)] public string Value { get; set; } = "";
}

[ProtoContract]
public sealed class StateChangeRequest
{
    [ProtoMember(1)] public List<StateChangeMessage> Changes { get; set; } = [];
}

/// <summary>
/// A member missing from an older host must read as the old behavior. So invert a flag whose default is on, make a member
/// nullable when the client must tell an older host apart, and set <c>IsRequired</c> when zero is a real value.
/// </summary>
[ProtoContract]
public sealed class SettingsMessage
{
    [ProtoMember(1)] public string Theme { get; set; } = "";
    [ProtoMember(2)] public string ThemeMode { get; set; } = "system";
    [ProtoMember(3)] public string SystemLight { get; set; } = "";
    [ProtoMember(4)] public string SystemDark { get; set; } = "";
    [ProtoMember(5)] public int FileLineWidth { get; set; }
    [ProtoMember(6)] public bool FileLineWidthUnbounded { get; set; }
    [ProtoMember(7)] public int MarkdownLineWidth { get; set; }
    [ProtoMember(8)] public bool MarkdownLineWidthUnbounded { get; set; }
    /// <summary>Always written, so zero (no replay) differs from a host that predates the setting.</summary>
    [ProtoMember(9, IsRequired = true)] public int TerminalReplayKb { get; set; } = 64;
    /// <summary>Optional, so a host that predates it reads as closing the tab.</summary>
    [ProtoMember(25)] public bool TerminalKeepAfterExit { get; set; }
    /// <summary>Always written, so zero (undo off) differs from a host that predates the setting.</summary>
    [ProtoMember(26, IsRequired = true)] public int TerminalUndoCloseSeconds { get; set; } = 5;
    /// <summary>Inverted so a host that predates the setting reads as on, its default.</summary>
    [ProtoMember(15)] public bool FileTypeIconsDisabled { get; set; }
    /// <summary>Empty, from a host that predates styles, is plain.</summary>
    [ProtoMember(28)] public string FileTypeIconStyle { get; set; } = "";
    /// <summary>Inverted so a host that predates the setting reads as integrating, its default.</summary>
    [ProtoMember(27)] public bool ShellIntegrationDisabled { get; set; }
    /// <summary>Inverted so a host that predates the setting reads as on, its default.</summary>
    [ProtoMember(10)] public bool NotificationsDisabled { get; set; }
    /// <summary>Inverted so a host that predates the setting reads as on, its default.</summary>
    [ProtoMember(22)] public bool TerminalNotificationsDisabled { get; set; }
    [ProtoMember(29)] public bool TerminalOptionAsAlt { get; set; }
    /// <summary>Empty, from a host that predates bell features, is the default.</summary>
    [ProtoMember(23)] public string BellFeatures { get; set; } = "";
    [ProtoMember(16), System.ComponentModel.DefaultValue(true)] public bool LspEnabled { get; set; } = true;
    // Member 18 carried Air Context's visibility until it became a plugin (protocol 8); the number is retired.
    [ProtoMember(19)] public string JavaKotlinProvider { get; set; } = "";
    /// <summary>Empty is automatic; otherwise client or system. Optional, so a host that predates it reads as automatic.</summary>
    [ProtoMember(20)] public string WindowDecorations { get; set; } = "";
    [ProtoMember(17)] public string LanguageServers { get; set; } = "";
    [ProtoMember(21)] public string LanguageTools { get; set; } = "";
    [ProtoMember(24)] public string LanguageLimits { get; set; } = "";
    [ProtoMember(11)] public string CustomHighlighting { get; set; } = "";
    [ProtoMember(12)] public bool? VerticalCenterTabs { get; set; }
    [ProtoMember(13)] public bool? VerticalTabsInProjects { get; set; }
    // Member 14 carried the idle-day setting of settled workspaces until they were removed; the number is retired.
    /// <summary>The active keymap preset's name; empty, from a host that predates keymaps, is the built-in IntelliJ.</summary>
    [ProtoMember(30)] public string ActiveKeymap { get; set; } = "";
    /// <summary>Zero, from a host that predates the setting, is the default width.</summary>
    [ProtoMember(31)] public int EditorTabWidth { get; set; }
    /// <summary>Inverted so a host that predates the setting reads as showing them, its default.</summary>
    [ProtoMember(32)] public bool EditorLineNumbersHidden { get; set; }
    /// <summary>Empty, from a host that predates the setting, is the theme's own accent.</summary>
    [ProtoMember(33)] public string Accent { get; set; } = "";
    // Member 34 carried the terminals' memory guard limits until they moved to the Processes plugin's settings (protocol 24); the number is retired.
    /// <summary>Optional, so a host that predates it reads as indenting with spaces.</summary>
    [ProtoMember(35)] public bool EditorIndentWithTabs { get; set; }
    /// <summary>Inverted so a host that predates the setting reads as detecting, its default.</summary>
    [ProtoMember(36)] public bool EditorDetectIndentOff { get; set; }
    /// <summary>Empty, from a host that predates the setting, is the bundled font.</summary>
    [ProtoMember(37)] public string EditorFontFamily { get; set; } = "";
    /// <summary>Zero, from a host that predates the setting, is the natural line height.</summary>
    [ProtoMember(38)] public int EditorLineHeight { get; set; }
    /// <summary>Empty, from a host that predates the setting, shows every terminal chip.</summary>
    [ProtoMember(39)] public string TerminalHiddenChips { get; set; } = "";
    /// <summary>Optional: absent, from a host that predates the setting (protocol 25), means the client keeps its own profile value.</summary>
    [ProtoMember(40)] public bool? GroupWorkspacesUnderCreator { get; set; }
    /// <summary>Inverted so a host that predates the setting reads as zooming, its default.</summary>
    [ProtoMember(41)] public bool EditorZoomGesturesOff { get; set; }
    /// <summary>Off, the default, from a host that predates the setting.</summary>
    [ProtoMember(42)] public bool ServeOnStart { get; set; }
    /// <summary>Off, the default, from a host that predates the setting (protocol 26).</summary>
    [ProtoMember(43)] public bool AgentIconsColored { get; set; }
    /// <summary>Off, the default, from a host that predates the setting.</summary>
    [ProtoMember(44)] public bool EditorSoftWrap { get; set; }
    /// <summary>Off, the default, from a host that predates the setting.</summary>
    [ProtoMember(45)] public bool DiffSoftWrap { get; set; }
    /// <summary>Off, from a host that predates the setting (protocol 29); such a host offers no guide, so a client never shows it there.</summary>
    [ProtoMember(46)] public bool OnboardingDone { get; set; }
    /// <summary>Empty, from a host that predates the setting (protocol 29), is no default agent.</summary>
    [ProtoMember(47)] public string DefaultAgent { get; set; } = "";
    /// <summary>Zero, the default, from a host that predates the setting (protocol 30).</summary>
    [ProtoMember(48)] public int ChangesOutlineWidth { get; set; }
    /// <summary>False, the default, from a host that predates the setting (protocol 31).</summary>
    [ProtoMember(49)] public bool DeveloperMode { get; set; }
    /// <summary>Empty, the default, from a host that predates the setting (protocol 32).</summary>
    [ProtoMember(50)] public string ExtraPath { get; set; } = "";
    /// <summary>Empty, the default, from a host that predates the setting (protocol 33).</summary>
    [ProtoMember(51)] public string FileLanguages { get; set; } = "";
    /// <summary>False, the default, from a host that predates the setting (protocol 37).</summary>
    [ProtoMember(52)] public bool GlobalTabs { get; set; }
}

[ProtoContract]
public sealed class PresetMessage
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public string Layout { get; set; } = "";
}

[ProtoContract]
public sealed class LabelMessage
{
    [ProtoMember(1)] public string Path { get; set; } = "";
    [ProtoMember(2)] public string Label { get; set; } = "";
}

[ProtoContract]
public sealed class WorkspaceRefMessage
{
    [ProtoMember(1)] public string Path { get; set; } = "";
    [ProtoMember(2)] public string Reference { get; set; } = "";
}

[ProtoContract]
public sealed class ProjectRecordMessage
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public string Path { get; set; } = "";
    [ProtoMember(3)] public string Slug { get; set; } = "";
    [ProtoMember(4)] public long LastOpened { get; set; }
}

[ProtoContract]
public sealed class StateReply
{
    [ProtoMember(1)] public long Revision { get; set; }
    [ProtoMember(2)] public SettingsMessage Settings { get; set; } = new();
    // Field 3 is retired and never reused.
    [ProtoMember(4)] public List<string> Projects { get; set; } = [];
    [ProtoMember(5)] public List<string> RecentProjects { get; set; } = [];
    [ProtoMember(6)] public List<LabelMessage> Labels { get; set; } = [];
    // 7 carried the unpersisted per-project worktree paths that the registry replaced.
    [ProtoMember(8)] public List<WorkspaceRefMessage> Bases { get; set; } = [];
    [ProtoMember(9)] public List<WorkspaceRefMessage> DiffBases { get; set; } = [];
    [ProtoMember(10)] public List<WorkspaceRecordMessage> Workspaces { get; set; } = [];
    [ProtoMember(11)] public List<ProjectRecordMessage> ProjectRecords { get; set; } = [];
    [ProtoMember(13)] public List<PluginSettingsMessage> PluginSettings { get; set; } = [];
    [ProtoMember(14)] public List<string> PluginPaths { get; set; } = [];
    [ProtoMember(15)] public List<PluginRosterMessage> Plugins { get; set; } = [];
    [ProtoMember(16)] public List<TerminalAgentMessage> TerminalAgents { get; set; } = [];
    // Member 19 carried Air Context's enabled workspaces until it became a plugin (protocol 8); the number is retired.
    [ProtoMember(24)] public List<LabelMessage> ProjectLabels { get; set; } = [];
    [ProtoMember(25)] public List<WorkspaceRefMessage> UnreadWorkspaces { get; set; } = [];
    [ProtoMember(22)] public List<string> TereditorExcludeDeclined { get; set; } = [];
    [ProtoMember(20)] public List<WorkspaceRefMessage> ProjectLanguageAutostart { get; set; } = [];
    [ProtoMember(18)] public List<WorkspaceRefMessage> WorkspaceLanguages { get; set; } = [];
    [ProtoMember(23)] public List<WorkspaceRefMessage> LanguageDeaths { get; set; } = [];
    [ProtoMember(21)] public List<WorkspaceRefMessage> ProjectLanguageFiles { get; set; } = [];
    [ProtoMember(17)] public List<TerminalTitleMessage> TerminalTitles { get; set; } = [];
    // Empty when the host does not report its platform.
    [ProtoMember(12)] public string Platform { get; set; } = "";
    // Per connection, not shared state: whether the receiving client reached the host over Tailscale.
    [ProtoMember(26)] public bool ConnectedThroughTailscale { get; set; }
    [ProtoMember(27)] public List<TerminalEmigrationMessage> PendingEmigrations { get; set; } = [];
    [ProtoMember(28)] public List<TerminalEmigrationMessage> FailedEmigrations { get; set; } = [];
    [ProtoMember(29)] public List<TerminalResumeOfferMessage> ResumeOffers { get; set; } = [];
    [ProtoMember(30)] public List<WorkspaceRefMessage> ProjectLanguageHidden { get; set; } = [];
    [ProtoMember(31)] public List<OwnedProcessMessage> OwnedProcesses { get; set; } = [];
    /// <summary>Custom keymap presets, <see cref="PresetMessage.Layout"/> carrying the bindings document.</summary>
    [ProtoMember(32)] public List<PresetMessage> KeymapPresets { get; set; } = [];
    [ProtoMember(33)] public List<WorkspaceCreatorMessage> WorkspaceCreators { get; set; } = [];
    // Empty when the host does not report its home folder.
    [ProtoMember(34)] public string HomeDirectory { get; set; } = "";
    [ProtoMember(35)] public List<TerminalGuardNoticeMessage> GuardNotices { get; set; } = [];
    // Null from a host that predates it (protocol 32).
    [ProtoMember(36)] public ToolPathMessage? ToolPath { get; set; }
    /// <summary>The Forge pane's remote per project, <see cref="LabelMessage.Label"/> carrying the choice.</summary>
    [ProtoMember(37)] public List<LabelMessage> ForgeChoices { get; set; } = [];
    /// <summary>Empty from a host that predates them (protocol 37).</summary>
    [ProtoMember(38)] public List<GlobalChatMessage> GlobalChats { get; set; } = [];
}

[ProtoContract]
public sealed class GlobalChatMessage
{
    [ProtoMember(1)] public string Scheme { get; set; } = "";
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public string Title { get; set; } = "";
    [ProtoMember(4)] public long Opened { get; set; }
}

[ProtoContract]
public sealed class ToolPathMessage
{
    [ProtoMember(1)] public string Path { get; set; } = "";
    [ProtoMember(2)] public string Source { get; set; } = "";
    [ProtoMember(3)] public string Shell { get; set; } = "";
    [ProtoMember(4)] public string Problem { get; set; } = "";
}

[ProtoContract]
public sealed class TerminalGuardNoticeMessage
{
    [ProtoMember(1)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(2)] public string TabKey { get; set; } = "";
    [ProtoMember(3)] public string Text { get; set; } = "";
    [ProtoMember(4)] public List<string> Lines { get; set; } = [];
    [ProtoMember(5)] public int Count { get; set; }
    [ProtoMember(6)] public long Sequence { get; set; }
}

[ProtoContract]
public sealed class WorkspaceCreatorMessage
{
    [ProtoMember(1)] public string Path { get; set; } = "";
    [ProtoMember(2)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(3)] public string TabKey { get; set; } = "";
}

[ProtoContract]
public sealed class TerminalResumeOfferMessage
{
    [ProtoMember(1)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(2)] public string TabKey { get; set; } = "";
    [ProtoMember(3)] public string Agent { get; set; } = "";
    [ProtoMember(4)] public string SessionId { get; set; } = "";
    [ProtoMember(5)] public bool OpenElsewhere { get; set; }
    [ProtoMember(6)] public string OwnerText { get; set; } = "";
    [ProtoMember(7)] public string QuitConfirmation { get; set; } = "";
    [ProtoMember(8)] public string Progress { get; set; } = "";
}

[ProtoContract]
public sealed class OwnedProcessMessage
{
    [ProtoMember(1)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(2)] public string TabKey { get; set; } = "";
    [ProtoMember(3)] public int Pid { get; set; }
    [ProtoMember(4)] public string Description { get; set; } = "";
}

[ProtoContract]
public sealed class TerminalEmigrationMessage
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(3)] public string TabKey { get; set; } = "";
    [ProtoMember(4)] public string Target { get; set; } = "";
    [ProtoMember(5)] public string Reason { get; set; } = "";
}

[ProtoContract]
public sealed class PluginSettingsMessage
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    // The namespace as a JSON object.
    [ProtoMember(2)] public string Json { get; set; } = "";
}

[ProtoContract]
public sealed class TerminalTitleMessage
{
    [ProtoMember(1)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(2)] public string TabKey { get; set; } = "";
    [ProtoMember(3)] public string Title { get; set; } = "";
    // TerminalTitleSource; 0, a user rename, from a host that predates sources.
    [ProtoMember(4)] public int Source { get; set; }
}

[ProtoContract]
public sealed class TerminalAgentMessage
{
    [ProtoMember(1)] public string WorkspaceId { get; set; } = "";
    [ProtoMember(2)] public string TabKey { get; set; } = "";
    [ProtoMember(3)] public string Kind { get; set; } = "";
    [ProtoMember(4)] public string Command { get; set; } = "";
    [ProtoMember(5)] public string SessionId { get; set; } = "";
    [ProtoMember(6)] public string Cwd { get; set; } = "";
    [ProtoMember(7)] public string Model { get; set; } = "";
    [ProtoMember(8)] public bool? LaunchedByUi { get; set; }
    [ProtoMember(9)] public string Effort { get; set; } = "";
    [ProtoMember(10)] public bool? CodeMode { get; set; }
}

[ProtoContract]
public sealed class HandshakeRequest
{
    /// <summary>The caller's own protocol version; 0 when unknown.</summary>
    [ProtoMember(1)] public int ClientProtocolVersion { get; set; }
}

[ProtoContract]
public sealed class HandshakeReply
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; }
    [ProtoMember(2)] public string HostVersion { get; set; } = "";
}

public interface IStateRpc
{
    ValueTask<HandshakeReply> HandshakeAsync(HandshakeRequest request, CallContext context = default);
    ValueTask<StateReply> GetStateAsync(StateRequest request, CallContext context = default);
    ValueTask<StateReply> ChangeAsync(StateChangeRequest request, CallContext context = default);
    /// <summary>Server streaming: the current snapshot first, then one per change.</summary>
    IAsyncEnumerable<StateReply> WatchAsync(StateRequest request, CallContext context = default);
    /// <summary>Server streaming: project and workspace lifecycle changes from now on, each tagged with its channel.</summary>
    IAsyncEnumerable<LifecycleMessage> WatchLifecycleAsync(StateRequest request, CallContext context = default);
}