using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.AirContext;
using Tereditor.Plugins.AirContext.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Processes;

namespace Tereditor.Host.Core;

/// <summary>
/// The host's shared state: persisted to <c>state.json</c> in its directory (or kept in memory
/// without one) and published as complete snapshots to every watcher. Window layout and view state never belong here.
/// Processes that share a directory are not coordinated: the last writer wins.
/// </summary>
public sealed partial class HostStateStore : IHostStateService
{
    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NonSlug();

    public const string FileName = "state.json";

    internal sealed class Stored
    {
        public HostSettings Settings { get; set; } = new();
        public List<KeymapPreset> KeymapPresets { get; set; } = [];
        public List<string> Projects { get; set; } = [];
        public List<string> RecentProjects { get; set; } = [];
        public List<ProjectRecord> ProjectRecords { get; set; } = [];
        // Air Context's enabled workspaces, as the file kept them before it became a plugin; read once to migrate, never written.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ContextWorkspaces { get; set; }
        public List<string> TereditorExcludeDeclined { get; set; } = [];
        public Dictionary<string, string> WorkspaceLanguages { get; set; } = [];
        public Dictionary<string, string> ProjectLanguageAutostart { get; set; } = [];
        public Dictionary<string, string> ProjectLanguageHidden { get; set; } = [];
        public Dictionary<string, string> WorkspaceLabels { get; set; } = [];
        public Dictionary<string, string> ProjectLabels { get; set; } = [];
        public Dictionary<string, string> ForgeChoices { get; set; } = [];
        public Dictionary<string, string> UnreadWorkspaces { get; set; } = [];
        public Dictionary<string, string> WorkspaceBases { get; set; } = [];
        public Dictionary<string, string> WorkspaceDiffBases { get; set; } = [];
        public List<WorkspaceRecord> Workspaces { get; set; } = [];
        public Dictionary<string, JsonElement> PluginSettings { get; set; } = [];
        public List<string> PluginPaths { get; set; } = [];
        public Dictionary<string, PluginGrant> PluginGrants { get; set; } = [];
        public List<TerminalAgent> TerminalAgents { get; set; } = [];
        public List<TerminalTitle> TerminalTitles { get; set; } = [];
        public List<GlobalChat> GlobalChats { get; set; } = [];
        // The terminal whose workspace_create made each workspace; only that terminal may emigrate into it.
        public Dictionary<string, TerminalRef> WorkspaceCreators { get; set; } = [];
    }

    private static readonly JsonSerializerOptions Json = HostJson.Resolving(new() { WriteIndented = true });
    // Guards the snapshot's swap and the watchers, and nothing else: no callback, no folder probe and no file is touched under it.
    private readonly Lock gate = new();
    // Orders changes and their writes to disk. Only file work happens under it, and gate is the one lock taken inside it.
    private readonly Lock commits = new();
    // The store whose change this thread is computing: a change that changed the state would make itself run for ever.
    [ThreadStatic] private static HostStateStore? computing;
    private readonly string? path;
    internal string? DirectoryPath => path is null ? null : Path.GetDirectoryName(path);
    private readonly List<Channel<HostState>> watchers = [];
    // Settings a newer host wrote that this one does not know; written back untouched.
    private readonly Dictionary<string, JsonNode?> unknownSettings = [];
    /// <summary>
    /// Whether a store that starts without a state file marks the first-run guide done. Only the checks' harness sets it, so the many fresh
    /// profiles it opens show no guide; the guide's own check clears it for its stores.
    /// </summary>
    internal static bool FreshOnboardingDone { get; set; }
    private static readonly HashSet<string> KnownSettings = Json.Info<HostSettings>().Properties.Select(property => property.Name).ToHashSet();
    private HostState state;
    private readonly SemaphoreSlim changesGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> emigrationAnswers = new(StringComparer.Ordinal);

    /// <summary>Which agent sessions this host and every other tereditor process on the machine have open.</summary>
    public Tereditor.Host.Core.Plugins.AgentSessionOwnership AgentSessions { get; init; } = new();

    /// <summary>The host's terminals, ended when their project closes.</summary>
    public PtyTerminalService? Terminals
    {
        get => terminals;
        set
        {
            if (ReferenceEquals(terminals, value)) return;
            if (terminals is not null)
            {
                terminals.TitleChanged -= ProgramTitle;
                terminals.GuardNoticed -= NoteGuard;
                terminals.Owned.Changed -= PublishOwnedProcesses;
                terminals.PrepareRevival = null;
            }
            terminals = value;
            WatchFolders(value is not null);
            if (value is not null)
            {
                value.TitleChanged += ProgramTitle;
                value.GuardNoticed += NoteGuard;
                value.Owned.Changed += PublishOwnedProcesses;
                value.PrepareRevival = async (workspace, token) =>
                {
                    try { await ProjectLanguageAutostartAsync(new(workspace, Operation: "prepareAgent"), token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error) { System.Diagnostics.Trace.WriteLine("Language server startup: " + error.Message); }
                };
            }
        }
    }
    private PtyTerminalService? terminals;

    private ToolPath? toolPath;

    /// <summary>
    /// Starts the process's tool PATH resolution in the background (<see cref="ToolPath"/>) and follows it: the state shows the PATH in use and
    /// the user's added folders reach it. Composition roots call it once; the checks turn <see cref="ToolPath.AutoStart"/> off.
    /// </summary>
    public void StartToolPath()
    {
        if (!ToolPath.AutoStart || OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) return;
        AttachToolPath(ToolPath.StartShared(path is null ? null : Path.GetDirectoryName(path)));
    }

    /// <summary>Follows <paramref name="resolver"/>: its status reaches the state, never persisted, and the added folders reach it.</summary>
    internal void AttachToolPath(ToolPath resolver)
    {
        toolPath = resolver;
        // Publications run outside the resolver's lock, so each reads the latest status rather than trusting its own argument.
        resolver.Changed += _ => Mutate(current => current.ToolPath == resolver.Status ? current : current with { ToolPath = resolver.Status }, persist: false);
        _ = Task.Run(ApplyToolFolders, CancellationToken.None);
        Mutate(current => current.ToolPath == resolver.Status ? current : current with { ToolPath = resolver.Status }, persist: false);
    }

    /// <summary>Hands the resolver the added folders as they are now, not as they were when this was queued: queued runs finish in any order.</summary>
    internal void ApplyToolFolders() => toolPath?.SetExtra(() => ToolPath.SplitExtra(Snapshot.Settings.ExtraPath));

    private void PublishOwnedProcesses()
    {
        Mutate(current =>
        {
            var owned = terminals?.Owned.List() ?? [];
            return current.OwnedProcesses.SequenceEqual(owned) ? current : current with { OwnedProcesses = owned };
        }, persist: false);
    }

    private void ProgramTitle(TerminalRef terminal, string? title) => SetTerminalTitle(terminal, title, TerminalTitleSource.Program);

    private long guardSequence;

    /// <summary>
    /// Adds what the memory guard did in a tab to that tab's banner, collapsing with the notices not dismissed yet; null drops the banner
    /// with its ended terminal. Never persisted.
    /// </summary>
    internal void NoteGuard(TerminalRef terminal, GuardEvent? guard) => Mutate(current =>
    {
        var known = current.GuardNotices.FirstOrDefault(notice => notice.Terminal == terminal);
        var others = current.GuardNotices.Where(notice => notice.Terminal != terminal);
        if (guard is null) return known is null ? current : current with { GuardNotices = others.ToArray() };
        var line = guard.Banner.Length > 0 ? guard.Banner : guard.Text;
        var lines = (known?.Lines ?? []).Append(line).TakeLast(TerminalGuardNotice.MaxLines).ToArray();
        var count = (known?.Count ?? 0) + (guard.Kind is GuardEventKind.Stopped or GuardEventKind.Killed or GuardEventKind.TreeKilled ? 1 : 0);
        var notice = new TerminalGuardNotice(terminal, GuardSummary(line, count), lines, count, Interlocked.Increment(ref guardSequence));
        return current with { GuardNotices = others.Append(notice).ToArray() };
    }, persist: false);

    // Counts only stops and kills; warnings show but do not count. Up to one stop the latest notice shows as it is; more as their number
    // with the latest: "Memory guard stopped 3 processes in this terminal. Latest: stopped dotnet (...)".
    internal static string GuardSummary(string latest, int count)
    {
        const string lead = "Memory guard ";
        if (count <= 1) return latest;
        var rest = latest.StartsWith(lead, StringComparison.Ordinal) ? latest[lead.Length..] : latest;
        return $"Memory guard stopped {count} processes in this terminal. Latest: {rest}";
    }

    public string? LastError { get; private set; }
    /// <summary>Raised with the path of a workspace the host removed, so its other resources can end with it.</summary>
    public event Action<string>? WorkspaceRemoved;

    /// <summary>The state directory's identity; null for a memory-only store or an unwritable directory.</summary>
    public string? InstallationId { get; }

    public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HostHandshake(HostProtocol.Current, HostProtocol.BuildVersion));
    /// <summary>
    /// Normalizes a merged plugin settings namespace before it is persisted, or throws to reject the whole batch.
    /// The plugin runtime registers it; without one, namespaces merge unvalidated. It runs with no lock held, may run more
    /// than once for one change and must not change the state.
    /// </summary>
    public Func<string, JsonElement, JsonElement>? PluginNamespaceValidator { get; set; }

    /// <summary>
    /// The grant to store when the user agrees to an external plugin's permissions, given its id and the ones they read; null when no
    /// such plugin is known. The plugin runtime registers it, under the same rules as <see cref="PluginNamespaceValidator"/>.
    /// </summary>
    public Func<string, IReadOnlyList<string>, PluginGrant?>? PluginGrantSource { get; set; }

    /// <summary>
    /// Every transitive dependent of a plugin given the namespaces stored now, so turning it off turns them off in the same
    /// batch. A dependent that was on carries the dependency that took it down, which the batch writes as its suspension mark.
    /// It runs as the validator does.
    /// </summary>
    public Func<string, IReadOnlyDictionary<string, JsonElement>, IReadOnlyList<(string Id, string? Cause)>>? PluginDependents { get; set; }

    /// <summary>Opens the store; when the directory has no state file yet, <paramref name="seed"/> supplies migrated state.</summary>
    /// <param name="verticalCenterTabs">The embedded desktop profile's fallback for a previously unset tab mode.</param>
    /// <param name="verticalTabsInProjects">The embedded desktop profile's fallback for a previously unset Projects tab home.</param>
    /// <param name="groupWorkspacesUnderCreator">The embedded desktop profile's value of the grouping under creators, which seeds the host's shared value once, while it is unset.</param>
    public HostStateStore(string? directory, Func<HostState>? seed = null, bool? verticalCenterTabs = null, bool? verticalTabsInProjects = null, bool? groupWorkspacesUnderCreator = null)
    {
        // The app may run with allocator stack logging for memory work; the processes it starts must not inherit it.
        ChildProcess.StripMallocDiagnostics();
        path = directory is null ? null : Path.Combine(directory, FileName);
        HostState initial;
        var creators = new Dictionary<string, TerminalRef>();
        var fileIconsConfigured = false;
        List<string>? legacyContextWorkspaces = null;
        try
        {
            if (path is not null && File.Exists(path))
            {
                var text = File.ReadAllText(path);
                var stored = JsonSerializer.Deserialize(text, Json.Info<Stored>()) ?? new();
                legacyContextWorkspaces = stored.ContextWorkspaces;
                foreach (var (workspace, creator) in stored.WorkspaceCreators ?? [])
                    if (creator?.WorkspaceId is { Length: > 0 } && creator.TabKey is { Length: > 0 } && Directory.Exists(workspace)) creators[workspace] = creator;
                if (JsonNode.Parse(text)?[nameof(Stored.Settings)] is JsonObject settings)
                {
                    fileIconsConfigured = settings.ContainsKey(nameof(HostSettings.FileTypeIconsEnabled));
                    foreach (var (name, value) in settings)
                        if (!KnownSettings.Contains(name)) unknownSettings[name] = value?.DeepClone();
                }
                initial = new()
                {
                    Settings = stored.Settings ?? new(),
                    KeymapPresets = stored.KeymapPresets ?? [],
                    // Directories stored before the one spelling (ThinkRail #775) are healed here and saved with the next write.
                    Projects = [.. (stored.Projects ?? []).Select(ProjectPaths.Heal)],
                    RecentProjects = [.. (stored.RecentProjects ?? []).Select(ProjectPaths.Heal)],
                    ProjectRecords = stored.ProjectRecords ?? [],
                    WorkspaceLanguages = stored.WorkspaceLanguages ?? [],
                    ProjectLanguageAutostart = stored.ProjectLanguageAutostart ?? [],
                    ProjectLanguageHidden = stored.ProjectLanguageHidden ?? [],
                    TereditorExcludeDeclined = stored.TereditorExcludeDeclined ?? [],
                    WorkspaceLabels = stored.WorkspaceLabels ?? [],
                    ProjectLabels = stored.ProjectLabels ?? [],
                    ForgeChoices = stored.ForgeChoices ?? [],
                    UnreadWorkspaces = stored.UnreadWorkspaces ?? [],
                    WorkspaceBases = stored.WorkspaceBases ?? [],
                    WorkspaceDiffBases = stored.WorkspaceDiffBases ?? [],
                    Workspaces = [.. (stored.Workspaces ?? []).Select(record => record is null ? record! : record with { ProjectRoot = ProjectPaths.Heal(record.ProjectRoot), Path = ProjectPaths.Heal(record.Path) })],
                    PluginSettings = stored.PluginSettings ?? [],
                    PluginPaths = stored.PluginPaths ?? [],
                    PluginGrants = stored.PluginGrants ?? [],
                    GlobalChats = stored.GlobalChats ?? [],
                    // Sessions end with the app, so a record whose workspace folder is gone can never resume; plugins
                    // that follow every recorded workspace would otherwise read and watch folders that no longer exist.
                    TerminalAgents = (stored.TerminalAgents ?? []).Where(agent => agent?.Terminal?.WorkspaceId is { } workspace && Directory.Exists(workspace)).ToList(),
                    TerminalTitles = (stored.TerminalTitles ?? []).Where(title => title?.Terminal?.WorkspaceId is { } workspace && Directory.Exists(workspace))
                        // Program titles stored before the scanner dropped status glyphs keep their "✳ " until the program speaks again.
                        .Select(title => title.Source == TerminalTitleSource.Program ? title with { Title = TerminalTitleScanner.Clean(TerminalTitleScanner.StripStatus(title.Title ?? "")) ?? title.Title! } : title).ToList()
                };
            }
            else
            {
                initial = seed?.Invoke() ?? new();
                if (FreshOnboardingDone) initial = initial with { Settings = initial.Settings with { OnboardingDone = true } };
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file starts from the defaults rather than blocking the app; LastError tells why.
            initial = new(); LastError = error.Message;
        }
        var migrated = initial;
        if (initial.PluginSettings.TryGetValue("file-icons", out var legacyIcons))
        {
            var enabled = legacyIcons.ValueKind != JsonValueKind.Object || !legacyIcons.TryGetProperty("enabled", out var legacyEnabled) || legacyEnabled.ValueKind != JsonValueKind.False;
            migrated = initial with
            {
                Settings = fileIconsConfigured ? initial.Settings : initial.Settings with { FileTypeIconsEnabled = enabled },
                PluginSettings = initial.PluginSettings.Where(entry => entry.Key != "file-icons").ToDictionary()
            };
        }
        // Air Governance was renamed Air Gateway (plugin id air-governance -> air-gateway). The old namespace carries over once, unless the new one
        // already exists; it leaves the file in the same save.
        var gatewayRenamed = migrated.PluginSettings.TryGetValue("air-governance", out var legacyGateway);
        if (gatewayRenamed)
        {
            var renamed = migrated.PluginSettings.Where(entry => entry.Key != "air-governance").ToDictionary();
            renamed.TryAdd("air-gateway", legacyGateway);
            migrated = migrated with { PluginSettings = renamed };
        }
        // Air Context became a plugin (protocol 8). Hiding it is now the plugin being disabled; the workspaces the user enabled
        // and the CLI's storage move into the plugin's own state. The old keys leave the file in the same save, so this runs once.
        var hadHiddenKey = unknownSettings.Remove("AirContextHidden", out var hiddenNode);
        var airContextHidden = hiddenNode is JsonValue hiddenValue && hiddenValue.TryGetValue<bool>(out var hidden) && hidden;
        var airContextLegacy = legacyContextWorkspaces is not null || hadHiddenKey;
        // The plugin ships disabled. A profile that used Air Context (an enabled workspace, a receipt or a download) and did not hide it
        // gets it enabled explicitly; a hidden one is disabled explicitly; an explicit value already in the file wins over both.
        var usedAirContext = (legacyContextWorkspaces ?? []).Any(ValidPath) ||
            directory is not null && Directory.Exists(Path.Combine(directory, AirContextMigration.LegacyDirectory)) &&
            Directory.EnumerateFiles(Path.Combine(directory, AirContextMigration.LegacyDirectory), "*", SearchOption.AllDirectories).Any();
        var airExplicit = migrated.PluginSettings.TryGetValue(AirContextContract.Id, out var airSettings) && airSettings.ValueKind == JsonValueKind.Object && airSettings.TryGetProperty("enabled", out _);
        if (!airExplicit && (airContextHidden || usedAirContext))
            migrated = migrated with { PluginSettings = new Dictionary<string, JsonElement>(migrated.PluginSettings) { [AirContextContract.Id] = JsonSerializer.SerializeToElement(new JsonObject { ["enabled"] = !airContextHidden }, HostJson.Default.JsonObject) } };
        migrated = MigrateDisabledLanguageServers(migrated);
        // The terminals' memory guard became the Processes plugin's (protocol 24): the old host setting moves into the plugin's settings, member by
        // member, unless the plugin already has its own value. The old key leaves the file in the same save, so this runs once.
        var hadMemoryKey = unknownSettings.Remove("TerminalMemory", out var memoryNode);
        if (hadMemoryKey) migrated = MigrateTerminalMemory(migrated, memoryNode);
        if (directory is not null && (legacyContextWorkspaces is not null || Directory.Exists(Path.Combine(directory, AirContextMigration.LegacyDirectory))))
        {
            try { AirContextMigration.Migrate(directory, [.. (legacyContextWorkspaces ?? []).Where(ValidPath).Distinct().Order(StringComparer.Ordinal)]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { LastError = error.Message; }
        }
        state = Normalize(migrated) with { WorkspaceCreators = [.. creators.Select(entry => new WorkspaceCreatorEntry(entry.Key, entry.Value))] };
        state = state with
        {
            Settings = state.Settings with
            {
                VerticalCenterTabs = state.Settings.VerticalCenterTabs ?? verticalCenterTabs ?? false,
                VerticalTabsInProjects = state.Settings.VerticalTabsInProjects ?? verticalTabsInProjects ?? false,
                GroupWorkspacesUnderCreator = state.Settings.GroupWorkspacesUnderCreator ?? groupWorkspacesUnderCreator ?? false
            }
        };
        OpenLanguageMetadata();
        MigrateJavaKotlinProvider();
        // Identities minted for a file that predates them are written at once, or they would change on the next launch.
        if (path is not null && LastError is null && (!File.Exists(path) || !state.ProjectRecords.SequenceEqual(initial.ProjectRecords) ||
            state.Settings != initial.Settings || airContextLegacy || gatewayRenamed || hadMemoryKey || state.PluginSettings.Count != initial.PluginSettings.Count || !state.Workspaces.SequenceEqual(initial.Workspaces))) Save(state);
        if (directory is not null)
            try { InstallationId = Installation.EnsureIn(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { LastError ??= error.Message; }
    }

    public HostState Current => Visible(Snapshot);

    // The stored state as of now. Snapshots never change, so reading one needs no lock.
    private HostState Snapshot => Volatile.Read(ref state);

    // Projects, their workspaces and recents are a projection checked against the filesystem on every read: a folder that no
    // longer exists, or became a file, drops out, while other filesystem errors keep it. The stored lists are untouched, so a
    // restored folder (or a remounted volume) returns.
    private static HostState Visible(HostState current)
    {
        var projects = current.Projects.Where(FolderExists).ToArray();
        var recents = current.RecentProjects.Where(FolderExists).ToArray();
        var workspaces = current.Workspaces.Where(workspace => FolderExists(workspace.ProjectRoot) && (workspace.Path == workspace.ProjectRoot || FolderExists(workspace.Path))).ToArray();
        return projects.Length == current.Projects.Count && recents.Length == current.RecentProjects.Count && workspaces.Length == current.Workspaces.Count ? current
            : current with { Projects = projects, RecentProjects = recents, Workspaces = workspaces };
    }

    // A missing folder is a known state, not an error: no exception, and one look per FolderProbe.Remember.
    private static bool FolderExists(string path) => FolderProbe.Exists(path);

    /// <summary>Sends every client a fresh snapshot without changing the state, so a folder found gone leaves their rails.</summary>
    internal void Republish() => Mutate(current => ReferenceEquals(Visible(current), current) ? current : current with { }, persist: false);

    public ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Current);

    public async ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default)
    {
        await changesGate.WaitAsync(cancellationToken);
        try
        {
            var previous = Snapshot;
            // The whole batch is validated here, before anything acts: one invalid change refuses it and ends no terminal. It is
            // applied below, to the state as it is once the terminals have ended.
            var next = Compute(current => Apply(current, changes), previous);
            if (Terminals is { } terminals)
                foreach (var project in previous.Projects.Except(next.Projects))
                {
                    await terminals.CloseProjectAsync(project, previous.WorkspacesOf(project).Select(workspace => workspace.Path).ToArray());
                    var roots = (previous.WorkspacesOf(project).Select(workspace => workspace.Path).ToArray()).Append(project).ToHashSet(StringComparer.Ordinal);
                    // A project opened at the home folder closes alone: the global tabs there belong to no project.
                    bool Global(TerminalRef terminal) => GlobalTabs.IsTerminal(terminal.TabKey) ||
                        terminal.WorkspaceId == previous.HomeDirectory && previous.GlobalChats.Any(chat => chat.Id == terminal.TabKey);
                    var agents = previous.TerminalAgents.Where(agent => !Global(agent.Terminal) && (roots.Contains(agent.Terminal.WorkspaceId) ||
                        ProjectServices.KnownCheckout(agent.Terminal.WorkspaceId)?.ProjectRoot == Path.GetFullPath(project)))
                        .Select(agent => agent.Terminal).ToHashSet();
                    foreach (var terminal in agents) await terminals.CloseAsync(PtyTerminalService.SessionFor(terminal));
                    RemoveTerminalAgents(agents.Contains);
                    RemoveTerminalTitles(terminal => agents.Contains(terminal) || roots.Contains(terminal.WorkspaceId) && !Global(terminal));
                }
            // A closed project's language servers stop now; its settings, drafts and exit records stay for when it reopens.
            if (languages is { } closing)
                foreach (var project in previous.Projects.Except(next.Projects))
                    foreach (var workspace in previous.WorkspacesOf(project).Select(workspace => workspace.Path).Append(project).Distinct())
                        await closing.StopWorkspaceAsync(workspace, "its project was closed");
            // Terminal closure can remove agent records while the shells drain.
            next = Visible(Mutate(current =>
            {
                var changed = Apply(current, changes);
                if (!ReferenceEquals(changed, current)) changed = changed with { ProjectRecords = Records(changed, changed.ProjectRecords) };
                // A client that predates theme modes sends only the theme and means it to take effect.
                if (changed.Settings.ThemeMode != "fixed" && changes.Any(change => change is { Kind: "setting", Key: "theme" }) &&
                    !changes.Any(change => change is { Kind: "setting", Key: "theme-mode" }))
                    changed = changed with { Settings = changed.Settings with { ThemeMode = "fixed" } };
                return changed;
            }));
            foreach (var answer in changes.Where(change => change.Kind == "terminal-resume-answer"))
                if (JsonSerializer.Deserialize(answer.Key ?? "", HostJson.Default.TerminalRef) is { } answered) ResumeAnswered?.Invoke(answered, answer.Value);
            foreach (var answer in changes.Where(change => change.Kind == "terminal-emigration-answer"))
                if (emigrationAnswers.TryRemove(answer.Key ?? "", out var waiting)) waiting.TrySetResult(answer.Value == "approve");
            if (toolPath is { } tools)
            {
                if (previous.Settings.ExtraPath != next.Settings.ExtraPath) _ = Task.Run(ApplyToolFolders, CancellationToken.None);
                if (changes.Any(change => change.Kind == "tool-path-refresh")) _ = Task.Run(() => tools.ResolveAsync(CancellationToken.None), CancellationToken.None);
            }
            if (previous.Settings.LspEnabled && !next.Settings.LspEnabled && languages is { } languageService)
                await languageService.SuspendAsync();
            if (previous.Settings.LanguageLimits != next.Settings.LanguageLimits && languages is { } limited)
                _ = Task.Run(limited.EnforceAsync, CancellationToken.None);
            if (previous.Settings.JavaKotlinProvider != next.Settings.JavaKotlinProvider && languages is { } jvmLanguages)
                await jvmLanguages.SwitchProviderAsync(CancellationToken.None);
            // A project opened for the first time starts the language servers its shared configuration marks autoStart in its Default workspace.
            foreach (var project in next.Projects.Except(previous.Projects))
            {
                if (languages is { } reopened)
                    foreach (var workspace in next.WorkspacesOf(project).Select(workspace => workspace.Path).Append(project)) reopened.ReopenWorkspace(workspace);
                StartWorkspaceLanguages(project);
            }
            return next;
        }
        finally { changesGate.Release(); }
    }

    private HostState Apply(HostState current, IReadOnlyList<HostStateChange> changes)
    {
        foreach (var change in changes) current = Apply(current, change);
        return current;
    }

    private static IReadOnlyDictionary<string, string> Without(IReadOnlyDictionary<string, string> entries, string key) =>
        entries.ContainsKey(key) ? entries.Where(entry => entry.Key != key).ToDictionary() : entries;

    /// <summary>Publishes the plugin roster the runtime reconciled; it rides every later snapshot and is never persisted.</summary>
    public void PublishPlugins(IReadOnlyList<PluginRosterEntry> roster) => Mutate(current =>
        PluginJson.Serialize(roster) == PluginJson.Serialize(current.Plugins) ? current : current with { Plugins = roster.ToArray() }, persist: false);

    /// <summary>Publishes one unexpected language-server death so every client can notify; the value rides later snapshots and is never persisted.</summary>
    internal void PublishLanguageDeath(string workspace, string server, string time, string reason) => Mutate(current =>
    {
        var deaths = current.LanguageDeaths.ToDictionary();
        deaths[workspace + "\0" + server] = time + "|" + reason;
        while (deaths.Count > 64) deaths.Remove(deaths.OrderBy(pair => pair.Value, StringComparer.Ordinal).First().Key);
        return current with { LanguageDeaths = deaths };
    }, persist: false);

    /// <summary>Sets or clears one terminal's agent record.</summary>
    public void SetTerminalAgent(TerminalRef terminal, TerminalAgentRecord? record) => Mutate(current =>
    {
        var agents = current.TerminalAgents.Where(agent => agent.Terminal != terminal).ToList();
        if (record is not null) agents.Add(new(terminal, record));
        return agents.SequenceEqual(current.TerminalAgents) ? current : current with { TerminalAgents = agents };
    });

    /// <summary>Drops the agent records of terminals that closed and returns them.</summary>
    public IReadOnlyList<TerminalRef> RemoveTerminalAgents(Func<TerminalRef, bool> closed)
    {
        TerminalRef[] removed = [];
        Mutate(current =>
        {
            removed = current.TerminalAgents.Where(agent => closed(agent.Terminal)).Select(agent => agent.Terminal).ToArray();
            return removed.Length > 0 ? current with { TerminalAgents = current.TerminalAgents.Where(agent => !closed(agent.Terminal)).ToArray() } : current;
        });
        return removed;
    }

    /// <summary>
    /// Sets or clears the title of one terminal's tab from one source. A title from a stronger source stays: a user
    /// rename outranks an agent's <c>set_title</c>, which outranks the program's OSC title. Program titles are not persisted.
    /// </summary>
    /// <returns>False when a stronger source's title kept the tab.</returns>
    public bool SetTerminalTitle(TerminalRef terminal, string? title, TerminalTitleSource source)
    {
        var taken = true;
        // A tab title is one line, whoever supplied it (a program's escape sequence, an agent, a restored profile).
        title = title is null ? null : System.Text.RegularExpressions.Regex.Replace(title, @"\s+", " ").Trim();
        if (title is { Length: 0 }) title = null;
        Mutate(current =>
        {
            var existing = current.TerminalTitles.FirstOrDefault(known => known.Terminal == terminal);
            taken = existing is null || existing.Source >= source;
            if (!taken) return current;
            var titles = current.TerminalTitles.Where(known => known.Terminal != terminal).ToList();
            if (title is not null) titles.Add(new(terminal, title, source));
            return titles.SequenceEqual(current.TerminalTitles) ? current : current with { TerminalTitles = titles };
        }, persist: source != TerminalTitleSource.Program);
        return taken;
    }

    /// <summary>Records the terminal whose <c>workspace_create</c> made a workspace, so only it may emigrate there or delete it.</summary>
    public void RecordWorkspaceCreator(string workspace, TerminalRef creator) => Mutate(current =>
        current with { WorkspaceCreators = [.. current.WorkspaceCreators.Where(entry => entry.Workspace != workspace), new(workspace, creator)] });

    /// <summary>The terminal that created a workspace through <c>workspace_create</c>, or null for any other workspace.</summary>
    public TerminalRef? WorkspaceCreator(string workspace) => Snapshot.WorkspaceCreators.FirstOrDefault(entry => entry.Workspace == workspace)?.Creator;

    /// <summary>
    /// Publishes an emigration request for every client and waits for the user's answer through
    /// <see cref="HostStateChange.AnswerEmigration"/>. Cancelling withdraws the request; either way it leaves the state.
    /// </summary>
    public async Task<bool> RequestEmigrationAsync(TerminalEmigrationRequest request, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!emigrationAnswers.TryAdd(request.Id, answer)) throw new InvalidOperationException("An emigration request with this id is already pending.");
        Mutate(current => current with { PendingEmigrations = [.. current.PendingEmigrations, request] }, persist: false);
        try { return await answer.Task.WaitAsync(cancellationToken); }
        finally
        {
            emigrationAnswers.TryRemove(request.Id, out _);
            Mutate(current => current.PendingEmigrations.Any(pending => pending.Id == request.Id)
                ? current with { PendingEmigrations = current.PendingEmigrations.Where(pending => pending.Id != request.Id).ToArray() } : current, persist: false);
        }
    }

    /// <summary>A client answered a revived tab's resume offer: "resume", "fresh" or "quit" (end the stray owner, then resume). Raised after the change applied.</summary>
    public event Action<TerminalRef, string>? ResumeAnswered;

    /// <summary>Publishes or replaces a revived tab's resume offer; never persisted.</summary>
    public void OfferResume(TerminalResumeOffer offer) => Mutate(current =>
    {
        var offers = current.ResumeOffers.Where(known => known.Terminal != offer.Terminal).Append(offer).ToArray();
        return offers.SequenceEqual(current.ResumeOffers) ? current : current with { ResumeOffers = offers };
    }, persist: false);

    /// <summary>Withdraws a tab's resume offer, returning it; null when it had none.</summary>
    public TerminalResumeOffer? WithdrawResume(Func<TerminalRef, bool> terminal)
    {
        TerminalResumeOffer? found = null;
        Mutate(current =>
        {
            found = current.ResumeOffers.FirstOrDefault(offer => terminal(offer.Terminal));
            return found is null ? current : current with { ResumeOffers = current.ResumeOffers.Where(offer => !terminal(offer.Terminal)).ToArray() };
        }, persist: false);
        return found;
    }

    /// <summary>Publishes an approved emigration whose relaunch failed so every client can notify; kept for the last 16, never persisted.</summary>
    public void PublishEmigrationFailure(TerminalEmigrationRequest failure) =>
        Mutate(current => current with { FailedEmigrations = [.. current.FailedEmigrations.TakeLast(15), failure] }, persist: false);

    /// <summary>Drops the titles of terminals that closed.</summary>
    public void RemoveTerminalTitles(Func<TerminalRef, bool> closed) => Mutate(current => current.TerminalTitles.Any(title => closed(title.Terminal))
        ? current with { TerminalTitles = current.TerminalTitles.Where(title => !closed(title.Terminal)).ToArray() } : current);

    /// <summary>Replaces one plugin settings namespace as is, for a namespace found invalid once its plugin's contract loads.</summary>
    public void ReplacePluginSettings(string id, JsonElement value) => Mutate(current => WithPluginSettings(current, id, value));

    /// <summary>
    /// Changes one plugin settings namespace from what it holds now, in one step with every other change, so a switch made meanwhile is never overwritten.
    /// </summary>
    /// <param name="id">The plugin.</param>
    /// <param name="update">Receives the stored namespace (undefined when there is none) and returns the new one, or null to leave it. It may be called more than once.</param>
    internal void UpdatePluginSettings(string id, Func<JsonElement, JsonElement?> update) => Mutate(current =>
        update(current.PluginSettings.GetValueOrDefault(id)) is { } value ? WithPluginSettings(current, id, value) : current);

    private static HostState WithPluginSettings(HostState current, string id, JsonElement value)
    {
        var namespaces = current.PluginSettings.ToDictionary();
        namespaces[id] = JsonSerializer.SerializeToElement(value, HostJson.Default.JsonElement);
        return current with { PluginSettings = namespaces };
    }

    public IAsyncEnumerable<HostState> WatchAsync(CancellationToken cancellationToken = default) => WatchAsync(visible: true, everySnapshot: false, cancellationToken);

    /// <summary>
    /// The stored state, folders gone or not: the host's own lifecycle (plugin workspace events) must not take a folder that is
    /// briefly missing, such as an unmounted volume, for a removed workspace and forget what belongs to it.
    /// </summary>
    internal IAsyncEnumerable<HostState> WatchStoredAsync(CancellationToken cancellationToken = default) => WatchAsync(visible: false, everySnapshot: true, cancellationToken);

    private async IAsyncEnumerable<HostState> WatchAsync(bool visible, bool everySnapshot, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<HostState>(new() { SingleReader = true });
        lock (gate) { watchers.Add(channel); channel.Writer.TryWrite(state); }
        try
        {
            // Never resumes on its caller's synchronization context: a plugin runtime cancels and drains its observer while the
            // UI thread is held tearing a window down, so this wait must not need that thread.
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Snapshots are complete; a slow watcher only needs the latest. The plugin runtime reads transitions
                // (who switched what off first), so it gets every snapshot in order.
                if (everySnapshot)
                {
                    while (channel.Reader.TryRead(out var item)) yield return item;
                    continue;
                }
                var latest = default(HostState);
                while (channel.Reader.TryRead(out var item)) latest = item;
                if (latest is not null) yield return visible ? Visible(latest) : latest;
            }
        }
        finally { lock (gate) watchers.Remove(channel); }
    }

    /// <summary>
    /// Applies a change: computes the next state from a snapshot with no lock held, then saves and publishes it only if that
    /// snapshot is still current, and otherwise computes it again. So <paramref name="change"/> may run more than once, the
    /// last run being the one that counts; it must not change the state itself. A change that answers its argument does nothing.
    /// </summary>
    /// <returns>The state the change was applied as.</returns>
    private HostState Mutate(Func<HostState, HostState> change, bool persist = true)
    {
        if (computing == this) throw new InvalidOperationException("A state change must not change the state while it is computed.");
        // Retried until nothing else changed the state meanwhile: changes are short and rare enough that one soon gets through.
        while (true)
        {
            var current = Snapshot;
            var next = Compute(change, current);
            // A change that does nothing is checked too: it must not overtake one that is being written.
            lock (commits)
                if (ReferenceEquals(Snapshot, current)) return ReferenceEquals(next, current) ? current : Commit(next, persist);
        }
    }

    private HostState Compute(Func<HostState, HostState> change, HostState current)
    {
        var outer = computing;
        computing = this;
        try { return change(current); }
        finally { computing = outer; }
    }

    // Called under commits. A persisted change is on disk before anyone sees it, and one whose language settings cannot be
    // written is not applied at all.
    private HostState Commit(HostState next, bool persist)
    {
        var previous = Snapshot;
        var published = next with { Revision = previous.Revision + 1 };
        if (persist)
        {
            PersistLanguageMetadata(previous.WorkspaceLanguages, published.WorkspaceLanguages);
            Save(published);
        }
        lock (gate)
        {
            state = published;
            foreach (var watcher in watchers) watcher.Writer.TryWrite(published);
            PublishLifecycle(previous, published);
        }
        return published;
    }

    private void Save(HostState snapshot)
    {
        if (path is null) return;
        try
        {
            if (!WriteInBackground) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var stored = new Stored
            {
                Settings = snapshot.Settings,
                KeymapPresets = snapshot.KeymapPresets.ToList(),
                Projects = snapshot.Projects.ToList(),
                RecentProjects = snapshot.RecentProjects.ToList(),
                ProjectRecords = snapshot.ProjectRecords.ToList(),
                WorkspaceLanguages = snapshot.WorkspaceLanguages.ToDictionary(),
                ProjectLanguageAutostart = snapshot.ProjectLanguageAutostart.ToDictionary(),
                ProjectLanguageHidden = snapshot.ProjectLanguageHidden.ToDictionary(),
                TereditorExcludeDeclined = snapshot.TereditorExcludeDeclined.ToList(),
                WorkspaceLabels = snapshot.WorkspaceLabels.ToDictionary(),
                ProjectLabels = snapshot.ProjectLabels.ToDictionary(),
                ForgeChoices = snapshot.ForgeChoices.ToDictionary(),
                UnreadWorkspaces = snapshot.UnreadWorkspaces.ToDictionary(),
                WorkspaceBases = snapshot.WorkspaceBases.ToDictionary(),
                WorkspaceDiffBases = snapshot.WorkspaceDiffBases.ToDictionary(),
                Workspaces = snapshot.Workspaces.ToList(),
                PluginSettings = snapshot.PluginSettings.ToDictionary(),
                PluginPaths = snapshot.PluginPaths.ToList(),
                PluginGrants = snapshot.PluginGrants.ToDictionary(),
                TerminalAgents = snapshot.TerminalAgents.ToList(),
                // A program's OSC title lives only as long as its shell.
                TerminalTitles = snapshot.TerminalTitles.Where(title => title.Source != TerminalTitleSource.Program).ToList(),
                GlobalChats = snapshot.GlobalChats.ToList(),
                WorkspaceCreators = snapshot.WorkspaceCreators.Where(entry => snapshot.Workspaces.Any(workspace => workspace.Path == entry.Workspace))
                    .ToDictionary(entry => entry.Workspace, entry => entry.Creator)
            };
            var document = JsonSerializer.SerializeToNode(stored, Json.Info<Stored>())!;
            foreach (var (name, value) in unknownSettings) document[nameof(Stored.Settings)]![name] = value?.DeepClone();
            if (WriteInBackground) { WriteLater(document.ToJsonString(Json)); return; }
            WriteFile(document.ToJsonString(Json));
            LastError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { LastError = error.Message; }
    }

    /// <summary>
    /// Writes the state file after the change's locks are released, newest snapshot only. A host whose file system is
    /// reached through another thread (a browser tab's) must not hold a lock the page's thread also takes while it waits.
    /// </summary>
    public bool WriteInBackground { get; set; }

    private readonly Lock writes = new();
    private string? pendingWrite;
    private bool writing;

    private void WriteLater(string json)
    {
        lock (writes)
        {
            pendingWrite = json;
            if (writing) return;
            writing = true;
        }
        _ = Task.Run(() =>
        {
            while (true)
            {
                string next;
                lock (writes)
                {
                    if (pendingWrite is null) { writing = false; return; }
                    next = pendingWrite;
                    pendingWrite = null;
                }
                try { WriteFile(next); LastError = null; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { LastError = error.Message; }
            }
        });
    }

    private void WriteFile(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path!)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, path!, overwrite: true);
    }

    private static bool ValidPath(string value) => value.Length > 0 && !value.Contains('\0') && Path.IsPathFullyQualified(value);

    /// <summary>An accent is opaque to the host like a theme id: empty, a curated slug or a custom <c>#rrggbb</c>; the UI resolves it.</summary>
    private static bool ValidAccent(string value) => value.Length == 0 || Regex.IsMatch(value, "^(?:[a-z][a-z0-9-]{0,31}|#[0-9a-f]{6})$");

    private static bool ValidText(string value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

    // A plugin id and a git remote, of the project or of a submodule, as the Forge pane names a choice; whether they still exist is the pane's business.
    private static bool ValidForgeChoice(string value) => value.IndexOf('|') is > 0 and var at && PluginIdentity.IsPluginId(value[..at])
        && RepoHostRemoteId.Parse(value[(at + 1)..]) is { } remote && (remote.Submodule.Length > 0 || value.Length <= 200) && remote.Remote.Length <= 200 && GitRemotes.Named(remote.Remote);

    // Empty is the bundled font; otherwise a family name opaque to the host, as a client resolves it.
    private static bool ValidFontFamily(string value) => value.Trim().Length <= HostSettings.MaxEditorFontFamilyLength && !value.Any(char.IsControl);

    // Loading repairs where a change refuses: a malformed value falls back or drops out alone and its valid siblings stay.
    private static HostState Normalize(HostState value)
    {
        var light = Clean(value.Settings.SystemLight); var dark = Clean(value.Settings.SystemDark);
        // Half a system pair is malformed: the client falls back to its own default pair.
        if (light.Length == 0 || dark.Length == 0) light = dark = "";
        var normalized = value with
        {
            Revision = 0,
            TereditorExcludeDeclined = value.TereditorExcludeDeclined.Where(item => item is not null && ValidPath(item)).Distinct().Order(StringComparer.Ordinal).ToArray(),
            Settings = value.Settings with
            {
                ThemeMode = value.Settings.ThemeMode is "fixed" ? "fixed" : "system",
                Theme = Clean(value.Settings.Theme),
                Accent = ValidAccent(Clean(value.Settings.Accent)) ? Clean(value.Settings.Accent) : "",
                TerminalHiddenChips = HostSettings.NormalizeTerminalHiddenChips(value.Settings.TerminalHiddenChips ?? "") ?? "",
                SystemLight = light,
                SystemDark = dark,
                FileLineWidth = Width(value.Settings.FileLineWidth),
                MarkdownLineWidth = Width(value.Settings.MarkdownLineWidth),
                EditorTabWidth = value.Settings.EditorTabWidth is >= HostSettings.MinEditorTabWidth and <= HostSettings.MaxEditorTabWidth ? value.Settings.EditorTabWidth : 0,
                EditorFontFamily = ValidFontFamily(value.Settings.EditorFontFamily ?? "") ? value.Settings.EditorFontFamily!.Trim() : "",
                EditorLineHeight = value.Settings.EditorLineHeight is >= HostSettings.MinEditorLineHeight and <= HostSettings.MaxEditorLineHeight ? value.Settings.EditorLineHeight : 0,
                TerminalReplayKb = Math.Clamp(value.Settings.TerminalReplayKb, 0, HostSettings.MaxTerminalReplayKb),
                BellFeatures = HostSettings.NormalizeBellFeatures(value.Settings.BellFeatures ?? "") is { } bell && value.Settings.BellFeatures is { Length: > 0 } ? bell : HostSettings.DefaultBellFeatures,
                TerminalUndoCloseSeconds = Math.Clamp(value.Settings.TerminalUndoCloseSeconds, 0, HostSettings.MaxTerminalUndoCloseSeconds),
                FileLanguages = ValidFileLanguages(value.Settings.FileLanguages) ? value.Settings.FileLanguages : "",
                CustomHighlighting = ValidHighlighting(value.Settings.CustomHighlighting) ? value.Settings.CustomHighlighting : "",
                WindowDecorations = value.Settings.WindowDecorations is "client" or "system" ? value.Settings.WindowDecorations : "",
                DefaultAgent = HostSettings.ValidDefaultAgent(value.Settings.DefaultAgent ?? "") ? value.Settings.DefaultAgent ?? "" : "",
                ChangesOutlineWidth = HostSettings.ValidChangesOutlineWidth(value.Settings.ChangesOutlineWidth) ? value.Settings.ChangesOutlineWidth : 0,
                ActiveKeymap = value.KeymapPresets.Any(preset => preset is not null && preset.Name == value.Settings.ActiveKeymap) ? value.Settings.ActiveKeymap : ""
            },
            KeymapPresets = value.KeymapPresets.Where(preset => preset is not null && Keymaps.ValidateName(preset.Name, []) is null && KeymapBindings.IsValid(preset.Bindings))
                .DistinctBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            Projects = value.Projects.Where(item => item is not null && ValidPath(item)).Distinct().ToArray(),
            RecentProjects = value.RecentProjects.Where(item => item is not null && ValidPath(item)).Distinct().Take(HostStateChange.RecentLimit).ToArray(),
            WorkspaceLabels = value.WorkspaceLabels.Where(entry => ValidPath(entry.Key) && entry.Value is not null && ValidText(entry.Value)).ToDictionary(),
            UnreadWorkspaces = value.UnreadWorkspaces.Where(entry => ValidPath(entry.Key) && UnreadRank(entry.Value) > 0).ToDictionary(),
            ProjectLabels = value.ProjectLabels.Where(entry => ValidPath(entry.Key) && entry.Value is not null && NormalizeProjectName(entry.Value) == entry.Value).ToDictionary(),
            ForgeChoices = value.ForgeChoices.Where(entry => ValidPath(entry.Key) && entry.Value is not null && ValidForgeChoice(entry.Value)).ToDictionary(),
            WorkspaceBases = value.WorkspaceBases.Where(entry => ValidPath(entry.Key) && entry.Value is not null && GitRefs.IsSafe(entry.Value)).ToDictionary(),
            WorkspaceDiffBases = value.WorkspaceDiffBases.Where(entry => ValidPath(entry.Key) && entry.Value is not null && GitRefs.IsSafe(entry.Value) &&
                value.WorkspaceBases.GetValueOrDefault(entry.Key) != entry.Value).ToDictionary(),
            PluginSettings = value.PluginSettings.Where(entry => PluginIdentity.IsPluginId(entry.Key) && entry.Value.ValueKind == JsonValueKind.Object &&
                (!entry.Value.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is JsonValueKind.True or JsonValueKind.False))
            .ToDictionary(entry => entry.Key, entry => JsonSerializer.SerializeToElement(entry.Value, HostJson.Default.JsonElement)),
            PluginPaths = value.PluginPaths.Where(item => item is not null && ValidPath(item)).Distinct().ToArray(),
            PluginGrants = value.PluginGrants.Where(entry => PluginIdentity.IsPluginId(entry.Key) && entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => new PluginGrant(entry.Value.Folder ?? "", PluginPermissions.Normalize(entry.Value.Permissions ?? []))),
            Plugins = [],
            TerminalAgents = value.TerminalAgents.Where(agent => agent?.Terminal is { WorkspaceId: { } workspace, TabKey: { Length: > 0 } } && ValidPath(workspace) &&
                agent.Record is { Kind: not null, Command: not null }).DistinctBy(agent => agent.Terminal).ToArray(),
            TerminalTitles = value.TerminalTitles.Where(title => title?.Terminal is { WorkspaceId: { } workspace, TabKey: { Length: > 0 } } && ValidPath(workspace) &&
                !string.IsNullOrWhiteSpace(title.Title)).DistinctBy(title => title.Terminal).ToArray(),
            GlobalChats = value.GlobalChats.Where(chat => chat is { Scheme: not null, Id: not null } && ValidGlobalChat(chat.Key) && !string.IsNullOrWhiteSpace(chat.Title))
                .DistinctBy(chat => chat.Key).Take(GlobalChat.Max).ToArray(),
            HomeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? home : null,
            Platform = OperatingSystem.IsMacOS() ? HostPlatform.MacOS : OperatingSystem.IsWindows() ? HostPlatform.Windows : HostPlatform.Linux,
            Workspaces = value.Workspaces.Where(ValidWorkspace).DistinctBy(workspace => workspace.Id).DistinctBy(workspace => workspace.Path).ToArray(),
        };
        var records = (value.ProjectRecords ?? []).Where(record => record is not null && ValidPath(record.Path ?? "") &&
            ValidText(record.Id ?? "") && ValidText(record.Slug ?? "")).DistinctBy(record => record.Path).DistinctBy(record => record.Id).DistinctBy(record => record.Slug);
        return normalized with { ProjectRecords = Records(normalized, records.ToArray()) };
    }

    /// <summary>Keeps one record per open or recent project, minting an identity for a path that has none.</summary>
    private static IReadOnlyList<ProjectRecord> Records(HostState value, IReadOnlyList<ProjectRecord> known)
    {
        var paths = value.Projects.Concat(value.RecentProjects).Distinct().ToArray();
        if (paths.Length == known.Count && paths.All(path => known.Any(record => record.Path == path))) return known;
        var records = known.Where(record => paths.Contains(record.Path)).ToList();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var path in paths.Where(path => records.All(record => record.Path != path)))
            records.Add(new(Guid.NewGuid().ToString(), path, Slug(path, records), now));
        return records;
    }

    private static string Slug(string path, IReadOnlyList<ProjectRecord> taken)
    {
        var name = NonSlug().Replace(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)).ToLowerInvariant(), "-").Trim('-');
        if (name.Length == 0) name = "project";
        if (taken.All(record => record.Slug != name)) return name;
        var suffix = 2;
        while (taken.Any(record => record.Slug == $"{name}-{suffix}")) suffix++;
        return $"{name}-{suffix}";
    }

    // "scheme:id", as a plugin document's tab names it: a short scheme and an id without control characters.
    private static bool ValidGlobalChat(string key) => key.Length <= TerminalTab.MaxKeyLength && key.IndexOf(':') is > 0 and var split && split < key.Length - 1 && !key.Any(char.IsControl);

    private static string Clean(string? value) => value is null || value.Contains('\0') ? "" : value.Trim();

    private static int Width(int value) => value is >= 40 and <= 240 ? value : 0;

    private static bool ValidHighlighting(string value)
    {
        if (value.Length == 0) return true;
        if (value.Length > 2 * 1024 * 1024) return false;
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 64) return false;
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("Scope", out var scope) || scope.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(scope.GetString()) || !scopes.Add(scope.GetString()!) ||
                    !entry.TryGetProperty("Grammar", out var grammar) || grammar.ValueKind != JsonValueKind.String || grammar.GetString()!.Length > 512 * 1024 ||
                    !entry.TryGetProperty("Patterns", out var patterns) || patterns.ValueKind != JsonValueKind.Array || patterns.GetArrayLength() is < 1 or > 32) return false;
                foreach (var pattern in patterns.EnumerateArray())
                    if (pattern.ValueKind != JsonValueKind.String || pattern.GetString() is not { Length: > 0 and <= 200 } text || text.Contains('/') || text.Contains('\\')) return false;
                using var source = JsonDocument.Parse(grammar.GetString()!);
                if (source.RootElement.ValueKind != JsonValueKind.Object || !source.RootElement.TryGetProperty("scopeName", out var declared) ||
                    declared.ValueKind != JsonValueKind.String || declared.GetString() != scope.GetString()) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private HostState Apply(HostState current, HostStateChange change)
    {
        var key = change.Key ?? ""; var value = change.Value ?? "";
        switch (change.Kind)
        {
            case "terminal-resume-answer":
                if (value is not ("resume" or "fresh" or "quit") || JsonSerializer.Deserialize(key, HostJson.Default.TerminalRef) is null)
                    throw new ArgumentException("A resume answer names a terminal and is resume, fresh or quit.");
                return current;
            case "tool-path-refresh":
                return current;
            case "terminal-guard-dismiss":
                var dismissed = JsonSerializer.Deserialize(key, HostJson.Default.TerminalRef) ?? throw new ArgumentException("A terminal is required.");
                if (!long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seen))
                    throw new ArgumentException("A guard dismissal names the notice it saw.");
                // A notice newer than the one the client showed stays, so a dismissal never hides what the user has not seen.
                return current.GuardNotices.Any(notice => notice.Terminal == dismissed && notice.Sequence <= seen)
                    ? current with { GuardNotices = current.GuardNotices.Where(notice => notice.Terminal != dismissed || notice.Sequence > seen).ToArray() } : current;
            case "terminal-emigration-answer":
                if (value is not ("approve" or "deny")) throw new ArgumentException("An emigration answer is approve or deny.");
                return current.PendingEmigrations.Any(pending => pending.Id == key)
                    ? current with { PendingEmigrations = current.PendingEmigrations.Where(pending => pending.Id != key).ToArray() } : current;
            case "terminal-title":
                var terminal = JsonSerializer.Deserialize(key, HostJson.Default.TerminalRef) ?? throw new ArgumentException("A terminal is required.");
                if (string.IsNullOrWhiteSpace(terminal.WorkspaceId) || string.IsNullOrWhiteSpace(terminal.TabKey) ||
                    string.IsNullOrWhiteSpace(value) || value.Length > TerminalTab.MaxTitleLength)
                    throw new ArgumentException("A terminal and a nonempty title of at most 1000 characters are required.");
                var titles = current.TerminalTitles.Where(title => title.Terminal != terminal).Append(new TerminalTitle(terminal, value.Trim())).ToArray();
                return titles.SequenceEqual(current.TerminalTitles) ? current : current with { TerminalTitles = titles };
            case "global-chat-open":
                if (!ValidGlobalChat(key) || string.IsNullOrWhiteSpace(value) || value.Length > TerminalTab.MaxTitleLength)
                    throw new ArgumentException("A global chat needs a scheme, an id and a nonempty title of at most 1000 characters.");
                if (current.GlobalChats.Any(chat => chat.Key == key)) return current;
                if (current.GlobalChats.Count >= GlobalChat.Max) throw new ArgumentException($"Global chats are limited to {GlobalChat.Max}.");
                return current with { GlobalChats = [.. current.GlobalChats, new(key[..key.IndexOf(':')], key[(key.IndexOf(':') + 1)..], value.Trim(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())] };
            case "global-chat-close":
                if (current.GlobalChats.FirstOrDefault(chat => chat.Key == key) is not { } closing) return current;
                return current with
                {
                    GlobalChats = current.GlobalChats.Where(chat => chat.Key != key).ToArray(),
                    TerminalTitles = current.TerminalTitles.Where(title => title.Terminal.WorkspaceId != current.HomeDirectory || title.Terminal.TabKey != closing.Id).ToArray()
                };
            case "setting":
                var settings = current.Settings;
                settings = key switch
                {
                    "theme" when ValidText(value) => settings with { Theme = value.Trim() },
                    "accent" when ValidAccent(value) => settings with { Accent = value },
                    "terminal-hidden-chips" when HostSettings.NormalizeTerminalHiddenChips(value) is { } hidden => settings with { TerminalHiddenChips = hidden },
                    "theme-mode" when value is "fixed" or "system" => settings with { ThemeMode = value },
                    "system-light" when ValidText(value) => settings with { SystemLight = value.Trim() },
                    "system-dark" when ValidText(value) => settings with { SystemDark = value.Trim() },
                    "file-width" when Number(value) is { } width => settings with { FileLineWidth = width },
                    "file-bounded" when bool.TryParse(value, out var bounded) => settings with { FileLineWidthBounded = bounded },
                    "markdown-width" when Number(value) is { } width => settings with { MarkdownLineWidth = width },
                    "markdown-bounded" when bool.TryParse(value, out var bounded) => settings with { MarkdownLineWidthBounded = bounded },
                    "editor-tab-width" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var tab) && tab is >= HostSettings.MinEditorTabWidth and <= HostSettings.MaxEditorTabWidth
                        => settings with { EditorTabWidth = tab },
                    "editor-line-numbers" when bool.TryParse(value, out var numbers) => settings with { EditorLineNumbers = numbers },
                    "editor-indent-tabs" when bool.TryParse(value, out var tabs) => settings with { EditorIndentWithTabs = tabs },
                    "editor-detect-indent" when bool.TryParse(value, out var detect) => settings with { EditorDetectIndent = detect },
                    "editor-zoom-gestures" when bool.TryParse(value, out var zoom) => settings with { EditorZoomGestures = zoom },
                    "editor-soft-wrap" when bool.TryParse(value, out var editorWrap) => settings with { EditorSoftWrap = editorWrap },
                    "diff-soft-wrap" when bool.TryParse(value, out var diffWrap) => settings with { DiffSoftWrap = diffWrap },
                    "editor-font-family" when ValidFontFamily(value) => settings with { EditorFontFamily = value.Trim() },
                    "editor-line-height" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var height) && height is >= HostSettings.MinEditorLineHeight and <= HostSettings.MaxEditorLineHeight
                        => settings with { EditorLineHeight = height },
                    "terminal-replay" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) && kb <= HostSettings.MaxTerminalReplayKb
                        => settings with { TerminalReplayKb = kb },
                    "terminal-keep-after-exit" when bool.TryParse(value, out var keep) => settings with { TerminalKeepAfterExit = keep },
                    "terminal-undo-close" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= HostSettings.MaxTerminalUndoCloseSeconds
                        => settings with { TerminalUndoCloseSeconds = seconds },
                    "file-type-icon-style" when value is "plain" or "" => settings with { FileTypeIconStyle = "" },
                    "file-type-icon-style" when value is "colored" or "material" or "hidden" => settings with { FileTypeIconStyle = value },
                    "file-type-icons" when bool.TryParse(value, out var icons) => settings with { FileTypeIconsEnabled = icons },
                    "shell-integration" when bool.TryParse(value, out var integrate) => settings with { ShellIntegrationEnabled = integrate },
                    "lsp-enabled" when bool.TryParse(value, out var lspEnabled) => settings with { LspEnabled = lspEnabled },
                    "java-kotlin-provider" when IsProviderChoice(value) => settings with { JavaKotlinProvider = value },
                    "notifications" when bool.TryParse(value, out var enabled) => settings with { NotificationsEnabled = enabled },
                    "terminal-notifications" when bool.TryParse(value, out var programs) => settings with { TerminalNotificationsEnabled = programs },
                    "agent-icons-colored" when bool.TryParse(value, out var coloredAgents) => settings with { AgentIconsColored = coloredAgents },
                    "onboarding-done" when bool.TryParse(value, out var onboarded) => settings with { OnboardingDone = onboarded },
                    "changes-outline-width" when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var outlineWidth) && HostSettings.ValidChangesOutlineWidth(outlineWidth) => settings with { ChangesOutlineWidth = outlineWidth },
                    "default-agent" when HostSettings.ValidDefaultAgent(value) => settings with { DefaultAgent = value },
                    "serve-on-start" when bool.TryParse(value, out var serve) => settings with { ServeOnStart = serve },
                    "developer-mode" when bool.TryParse(value, out var developer) => settings with { DeveloperMode = developer },
                    "extra-path" when ToolPath.NormalizeExtra(ToolPath.SplitExtra(value)) is { } folders => settings with { ExtraPath = string.Join('\n', folders) },
                    "global-tabs" when bool.TryParse(value, out var globalTabs) => settings with { GlobalTabs = globalTabs },
                    "terminal-option-as-alt" when bool.TryParse(value, out var optionAsAlt) => settings with { TerminalOptionAsAlt = optionAsAlt },
                    "bell-features" when HostSettings.NormalizeBellFeatures(value) is { } bell => settings with { BellFeatures = bell },
                    _ when key.StartsWith("language-server:", StringComparison.Ordinal) => settings with { LanguageServers = SetLanguageServer(settings.LanguageServers, key[16..], value) },
                    _ when key.StartsWith("language-tool:", StringComparison.Ordinal) => settings with { LanguageTools = SetLanguageTool(settings.LanguageTools, key[14..], value) },
                    "language-limits" => settings with { LanguageLimits = value.Length == 0 ? "" : Language.LanguageServerLimits.Parse(value).Serialize() },
                    _ when key.StartsWith("file-language:", StringComparison.Ordinal) => settings with { FileLanguages = SetFileLanguage(settings.FileLanguages, key[14..], value) },
                    "custom-highlighting" when ValidHighlighting(value) => settings with { CustomHighlighting = value },
                    "vertical-tabs" when bool.TryParse(value, out var vertical) => settings with { VerticalCenterTabs = vertical },
                    "window-decorations" when value is "auto" or "" => settings with { WindowDecorations = "" },
                    "window-decorations" when value is "client" or "system" => settings with { WindowDecorations = value },
                    "keymap" when value.Length == 0 || Keymaps.IsBuiltin(value) => settings with { ActiveKeymap = "" },
                    "keymap" when current.KeymapPresets.Any(preset => preset.Name == value) => settings with { ActiveKeymap = value },
                    "group-workspaces-under-creator" when bool.TryParse(value, out var grouped) => settings with { GroupWorkspacesUnderCreator = grouped },
                    "tabs-in-projects" when bool.TryParse(value, out var inProjects) => settings with { VerticalTabsInProjects = inProjects },
                    // A closed set: an unknown key refuses the whole batch, so a client sends a new key only to a host whose protocol has it.
                    _ => throw new ArgumentException($"Invalid setting {key}.")
                };
                return settings == current.Settings ? current : current with { Settings = settings };
            case "keymap-save":
                {
                    var name = key.Trim();
                    var others = current.KeymapPresets.Where(preset => preset.Name != name).Select(preset => preset.Name);
                    if (Keymaps.ValidateName(name, others) is { } problem) throw new ArgumentException(problem);
                    if (!KeymapBindings.IsValid(value)) throw new ArgumentException("The keymap is not valid.");
                    var presets = current.KeymapPresets.Where(preset => preset.Name != name).ToList();
                    var position = current.KeymapPresets.ToList().FindIndex(preset => preset.Name == name);
                    presets.Insert(position >= 0 ? position : presets.Count, new(name, value));
                    return current with { KeymapPresets = presets };
                }
            case "keymap-rename":
                {
                    var next = value.Trim();
                    if (!current.KeymapPresets.Any(preset => preset.Name == key)) return current;
                    if (Keymaps.ValidateName(next, current.KeymapPresets.Select(preset => preset.Name), except: key) is { } problem) throw new ArgumentException(problem);
                    return current with
                    {
                        KeymapPresets = current.KeymapPresets.Select(preset => preset.Name == key ? preset with { Name = next } : preset).ToArray(),
                        Settings = current.Settings.ActiveKeymap == key ? current.Settings with { ActiveKeymap = next } : current.Settings
                    };
                }
            case "keymap-delete":
                return current.KeymapPresets.Any(preset => preset.Name == key)
                    ? current with
                    {
                        KeymapPresets = current.KeymapPresets.Where(preset => preset.Name != key).ToArray(),
                        Settings = current.Settings.ActiveKeymap == key ? current.Settings with { ActiveKeymap = "" } : current.Settings
                    }
                    : current;
            case "workspace-label":
                if (!ValidPath(key)) throw new ArgumentException("Invalid workspace path.");
                var labels = current.WorkspaceLabels.ToDictionary();
                var label = value.Trim();
                if (label.Length == 0 || label == Path.GetFileName(key.TrimEnd(Path.DirectorySeparatorChar)))
                { if (!labels.Remove(key)) return current; }
                else if (label.Contains('\0')) throw new ArgumentException("Invalid workspace name.");
                else if (labels.GetValueOrDefault(key) == label) return current;
                else labels[key] = label;
                return current with { WorkspaceLabels = labels };
            case "workspace-unread":
                if (!ValidPath(key)) throw new ArgumentException("Invalid workspace path.");
                if (UnreadRank(value) == 0) throw new ArgumentException("Unknown unread reason " + value + ".");
                if (UnreadRank(current.UnreadWorkspaces.GetValueOrDefault(key)) >= UnreadRank(value)) return current;
                return current with { UnreadWorkspaces = new Dictionary<string, string>(current.UnreadWorkspaces) { [key] = value } };
            case "workspace-read":
                if (!current.UnreadWorkspaces.TryGetValue(key, out var unread)) return current;
                // Mark as read by hand never dismisses an agent that still waits for input; seeing the workspace does.
                if (unread == "blocked" && value != "seen") return current;
                return current with { UnreadWorkspaces = Without(current.UnreadWorkspaces, key) };
            case "project-label":
                if (!ValidPath(key)) throw new ArgumentException("Invalid project path.");
                var projectName = NormalizeProjectName(value) ?? throw new ArgumentException("A project name has 1 to 100 characters.");
                var projectLabels = current.ProjectLabels.ToDictionary();
                if (projectName == Path.GetFileName(key.TrimEnd(Path.DirectorySeparatorChar))) { if (!projectLabels.Remove(key)) return current; }
                else if (projectLabels.GetValueOrDefault(key) == projectName) return current;
                else projectLabels[key] = projectName;
                return current with { ProjectLabels = projectLabels };
            case "forge-choice":
                if (!ValidPath(key)) throw new ArgumentException("Invalid project path.");
                if (value.Length > 0 && !ValidForgeChoice(value)) throw new ArgumentException("Invalid forge choice.");
                if (current.ForgeChoices.GetValueOrDefault(key, "") == value) return current;
                return current with { ForgeChoices = value.Length == 0 ? Without(current.ForgeChoices, key) : new Dictionary<string, string>(current.ForgeChoices) { [key] = value } };
            case "workspace-diff-base":
                if (!ValidPath(key)) throw new ArgumentException("Invalid workspace path.");
                var targets = current.WorkspaceDiffBases.ToDictionary();
                // The ref only has to be well formed: one that does not resolve yet is stored and reported when read.
                if (value.Length == 0 || value == current.WorkspaceBases.GetValueOrDefault(key))
                { if (!targets.Remove(key)) return current; }
                else if (targets.GetValueOrDefault(key) == GitRefs.Require(value)) return current;
                else targets[key] = value;
                return current with { WorkspaceDiffBases = targets };
            case "tereditor-exclude-declined":
                if (!ValidPath(key)) throw new ArgumentException("Invalid project path.");
                return current.TereditorExcludeDeclined.Contains(key) ? current : current with { TereditorExcludeDeclined = [.. current.TereditorExcludeDeclined, key] };
            case "project-open":
                if (!ValidPath(key)) throw new ArgumentException("Invalid project path.");
                if (current.Projects.Contains(key) && !current.RecentProjects.Contains(key)) return current;
                // A linked worktree of an open project is that project's workspace, never a second project.
                var owner = current.Workspaces.FirstOrDefault(workspace => workspace.Path == key && workspace.ProjectRoot != key)?.ProjectRoot ?? ProjectPaths.LinkedWorktreeOwner(key);
                if (owner is not null && owner != key && current.Projects.Contains(owner))
                    throw new HostException(HostErrorCode.AlreadyOpen, $"This folder is already open in tereditor as a workspace: {key}");
                var opened = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                return current with
                {
                    Projects = current.Projects.Contains(key) ? current.Projects : [key, .. current.Projects],
                    RecentProjects = current.RecentProjects.Where(item => item != key).ToArray(),
                    ProjectRecords = current.ProjectRecords.Any(record => record.Path == key)
                        ? current.ProjectRecords.Select(record => record.Path == key ? record with { LastOpened = opened } : record).ToArray()
                        : [.. current.ProjectRecords, new(Guid.NewGuid().ToString(), key, Slug(key, current.ProjectRecords), opened)]
                };
            case "project-close":
                if (!current.Projects.Contains(key)) return current;
                return current with
                {
                    Projects = current.Projects.Where(item => item != key).ToArray(),
                    RecentProjects = new[] { key }.Concat(current.RecentProjects.Where(item => item != key)).Take(HostStateChange.RecentLimit).ToArray()
                };
            case "project-forget":
                return current.Projects.Contains(key) ? current with { Projects = current.Projects.Where(item => item != key).ToArray() } : current;
            case "plugin-settings":
                return ApplyPluginSettings(current, key, value);
            case "plugin-paths":
                string[] paths;
                try { paths = JsonSerializer.Deserialize(value, HostJson.Default.StringArray) ?? throw new JsonException(); }
                catch (JsonException) { throw new ArgumentException("Plugin paths must be a JSON array of directories."); }
                if (!paths.All(item => item is not null && ValidPath(item))) throw new ArgumentException("Plugin paths must be absolute directories.");
                paths = paths.Distinct().ToArray();
                return paths.SequenceEqual(current.PluginPaths) ? current : current with { PluginPaths = paths };
            case "plugin-grant":
                string[] permissions;
                try { permissions = JsonSerializer.Deserialize(value, HostJson.Default.StringArray) ?? throw new JsonException(); }
                catch (JsonException) { throw new ArgumentException("Plugin permissions must be a JSON array of names."); }
                var grant = PluginGrantSource?.Invoke(key, permissions) ?? throw new ArgumentException($"Plugin {key} asks for no permissions here.");
                return current with { PluginGrants = new Dictionary<string, PluginGrant>(current.PluginGrants) { [key] = grant } };
            default: throw new ArgumentException($"Unknown state change {change.Kind}.");
        }
    }

    // A namespace merges member by member and an empty value resets it; turning a plugin off turns off every
    // transitive dependent too, touching nothing else.
    private HostState ApplyPluginSettings(HostState current, string id, string value)
    {
        if (!PluginIdentity.IsPluginId(id)) throw new ArgumentException($"Invalid plugin id {id}.");
        JsonObject? patch = null;
        if (value.Length > 0)
        {
            try { patch = JsonNode.Parse(value) as JsonObject; }
            catch (JsonException) { }
            if (patch is null) throw new ArgumentException($"Plugin {id} settings must be a JSON object.");
            if (patch["enabled"] is { } flag && flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException($"Plugin {id} settings: enabled must be true or false.");
        }
        var namespaces = current.PluginSettings.ToDictionary();
        var merged = patch is null ? new JsonObject() : Merge(namespaces.GetValueOrDefault(id), patch);
        // An explicit switch wins over the memory of a suspension, in the same batch, so no watcher can miss it.
        if (patch is not null && patch.ContainsKey("enabled") && !patch.ContainsKey("suspendedBy")) merged.Remove("suspendedBy");
        var element = JsonSerializer.SerializeToElement(merged, HostJson.Default.JsonObject);
        if (patch is not null && PluginNamespaceValidator is { } validate) element = validate(id, element);
        namespaces[id] = element;
        if (patch?["enabled"]?.GetValue<bool>() == false && PluginDependents is { } dependents)
            foreach (var (dependent, cause) in dependents(id, current.PluginSettings))
            {
                var off = new JsonObject { ["enabled"] = false };
                // The memory of what was switched off goes in the same batch; an older mark is kept.
                if (cause is not null && !(namespaces.GetValueOrDefault(dependent) is { ValueKind: JsonValueKind.Object } held && held.TryGetProperty("suspendedBy", out _)))
                    off["suspendedBy"] = cause;
                namespaces[dependent] = JsonSerializer.SerializeToElement(Merge(namespaces.GetValueOrDefault(dependent), off), HostJson.Default.JsonObject);
            }
        var changed = namespaces.Count != current.PluginSettings.Count || namespaces.Any(entry =>
            !current.PluginSettings.TryGetValue(entry.Key, out var previous) || !JsonElement.DeepEquals(previous, entry.Value));
        return changed ? current with { PluginSettings = namespaces } : current;
    }

    // The old setting was a JSON object in a string (enabled, perTerminalMb, totalMb, graceSeconds, protect); a missing or unreadable one means the defaults.
    private static HostState MigrateTerminalMemory(HostState current, JsonNode? stored)
    {
        JsonObject? old = null;
        try { if (stored is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) old = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { }
        if (old is null) return current;
        var patch = new JsonObject();
        foreach (var (from, to) in new[] { ("enabled", "memoryGuard"), ("perTerminalMb", "perTerminalMb"), ("totalMb", "totalMb"), ("graceSeconds", "graceSeconds"), ("protect", "protect") })
            if (old[from] is { } member) patch[to] = member.DeepClone();
        var existing = current.PluginSettings.GetValueOrDefault(ProcessesPlugin.Id);
        var kept = existing.ValueKind == JsonValueKind.Object ? existing : default;
        foreach (var name in patch.Select(entry => entry.Key).ToArray())
            if (kept.ValueKind == JsonValueKind.Object && kept.TryGetProperty(name, out _)) patch.Remove(name);
        if (patch.Count == 0) return current;
        var merged = Merge(existing, patch);
        return current with { PluginSettings = new Dictionary<string, JsonElement>(current.PluginSettings) { [ProcessesPlugin.Id] = JsonSerializer.SerializeToElement(merged, HostJson.Default.JsonObject) } };
    }

    private static JsonObject Merge(JsonElement existing, JsonObject patch)
    {
        var merged = existing.ValueKind == JsonValueKind.Object ? JsonSerializer.SerializeToNode(existing, HostJson.Default.JsonElement)!.AsObject() : new JsonObject();
        foreach (var (name, member) in patch)
        {
            if (member is null) merged.Remove(name);
            else merged[name] = member.DeepClone();
        }
        return merged;
    }

    private static int? Number(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 40 and <= 240 ? number : null;

    /// <summary>Collapses whitespace runs and trims; null unless 1 to 100 characters without control characters remain.</summary>
    internal static string? NormalizeProjectName(string? value)
    {
        if (value is null || value.Any(character => char.IsControl(character) && !char.IsWhiteSpace(character))) return null;
        var name = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name.Length is >= 1 and <= 100 ? name : null;
    }

    /// <summary>How strongly a reason asks for the user: blocked over failed over done over a hand-set mark; 0 for none.</summary>
    internal static int UnreadRank(string? reason) => reason switch { "blocked" => 4, "failed" => 3, "done" => 2, "manual" => 1, _ => 0 };
}