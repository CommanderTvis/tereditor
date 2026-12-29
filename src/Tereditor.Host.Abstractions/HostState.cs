using System.Text.Json;

using Tereditor.Plugins.Api;

namespace Tereditor.Host.Abstractions;

/// <summary>Settings every client of one host shares. Empty or zero values mean the client's default.</summary>
public sealed record HostSettings
{
    /// <summary>Whether clients use the bundled file-type icons instead of generic file glyphs.</summary>
    public bool FileTypeIconsEnabled { get; set; } = true;
    /// <summary>The bundled icon set's look when <see cref="FileTypeIconsEnabled"/>: empty is plain (decoloured), <c>colored</c> tints it per file kind, <c>material</c> uses Material Icon Theme's own colours. With the toggle off, <c>hidden</c> means no icon at all rather than generic glyphs (protocol 20). Store <c>hidden</c> only with the toggle off: an older client reads the unknown style as plain, and would show icons.</summary>
    public string FileTypeIconStyle { get; set; } = "";
    public string Theme { get; set; } = "";
    public string ThemeMode { get; set; } = "system";
    public string SystemLight { get; set; } = "";
    public string SystemDark { get; set; } = "";
    public int FileLineWidth { get; init; }
    public bool FileLineWidthBounded { get; set; } = true;
    public int MarkdownLineWidth { get; init; }
    public bool MarkdownLineWidthBounded { get; set; } = true;
    /// <summary>How much recent output a terminal opened from now on keeps for replay, in KiB; zero keeps none.</summary>
    public int TerminalReplayKb { get; set; } = DefaultTerminalReplayKb;
    /// <summary>Whether a terminal whose shell exits keeps its tab with an exit notice; off closes the tab like Ghostty.</summary>
    public bool TerminalKeepAfterExit { get; init; }
    /// <summary>How long a terminal tab the user closed keeps its session for undo, in seconds; zero disables undo.</summary>
    public int TerminalUndoCloseSeconds { get; set; } = DefaultTerminalUndoCloseSeconds;
    /// <summary>Whether shells the host starts from now on load Ghostty's shell integration (prompt marks and working directory).</summary>
    public bool ShellIntegrationEnabled { get; set; } = true;
    /// <summary>Whether clients raise desktop notifications when a terminal's agent needs the user while they are away.</summary>
    public bool NotificationsEnabled { get; set; } = true;
    /// <summary>Whether programs in terminals may raise desktop notifications (OSC 9, OSC 777), like Ghostty's desktop-notifications.</summary>
    public bool TerminalNotificationsEnabled { get; set; } = true;
    /// <summary>Whether the macOS Option key acts as Alt (an ESC prefix) in terminals, like Ghostty's macos-option-as-alt; off, Option composes characters.</summary>
    public bool TerminalOptionAsAlt { get; init; }
    /// <summary>Whether an app with an embedded host starts serving it, on the default loopback address, when it launches. Off by default.</summary>
    public bool ServeOnStart { get; init; }
    /// <summary>Whether agent icons with a brand colour of their own (Claude) are drawn in it instead of the text colour; off is plain. Protocol 26.</summary>
    public bool AgentIconsColored { get; init; }
    /// <summary>Whether the user finished or skipped the first-run setup guide; while off, a desktop client offers it once the workbench is ready. Protocol 29.</summary>
    public bool OnboardingDone { get; set; }
    /// <summary>The plugin id of the agent the user picked as their default (<c>claude-code</c>, <c>codex</c>...); empty is none. Clients list it first and start it where they would otherwise guess. Protocol 29.</summary>
    public string DefaultAgent { get; set; } = "";
    /// <summary>The width in pixels the user gave the Changes review's file tree; 0 is the default. Shared by every window of the user. Protocol 30.</summary>
    public int ChangesOutlineWidth { get; set; }
    /// <summary>
    /// What a terminal bell does, like Ghostty's bell-features: a comma-separated subset of <c>system</c> (the system alert
    /// sound), <c>attention</c> (request attention while the app is unfocused) and <c>title</c> (a bell on the tab until it is
    /// viewed), or <c>none</c>.
    /// </summary>
    public string BellFeatures { get; set; } = DefaultBellFeatures;
    /// <summary>Whether editor and agent language services are enabled on this host.</summary>
    public bool LspEnabled { get; set; } = true;
    /// <summary>Host-wide Java/Kotlin provider: standard or intellij; empty migrates legacy workspace choices.</summary>
    public string JavaKotlinProvider { get; set; } = "";
    /// <summary>Host-wide launcher overrides keyed by language-server id, stored as JSON.</summary>
    public string LanguageServers { get; set; } = "";
    /// <summary>Host-wide paths of the tools language servers need (go, node, java...), keyed by executable name, stored as JSON; absent tools are found on PATH.</summary>
    public string LanguageTools { get; set; } = "";
    /// <summary>Limits on running language servers (idle timeout, memory budget, per-server caps) as JSON; empty uses the defaults.</summary>
    public string LanguageLimits { get; set; } = "";
    /// <summary>Custom TextMate grammars and filename patterns, as a JSON array shared with clients.</summary>
    public string CustomHighlighting { get; set; } = "";
    /// <summary>The syntax the user picked for single files, as a JSON object of absolute path to grammar scope (or <c>plain</c>); empty means none. At most 500 files. Protocol 33.</summary>
    public string FileLanguages { get; set; } = "";
    /// <summary>Legacy: stored for older clients, and selects no layout any more. Null keeps an older client's preference.</summary>
    public bool? VerticalCenterTabs { get; init; }
    /// <summary>Legacy, like <see cref="VerticalCenterTabs"/>. Null keeps an older client's preference.</summary>
    public bool? VerticalTabsInProjects { get; init; }
    /// <summary>
    /// How Linux clients frame their window: empty is automatic, <c>client</c> merges the header into the title bar, <c>system</c> keeps the
    /// window manager's. Other platforms ignore it.
    /// </summary>
    public string WindowDecorations { get; set; } = "";
    /// <summary>The active keymap preset's name; empty is the built-in <see cref="Keymaps.BuiltinName"/>, and so is a name that no longer exists.</summary>
    public string ActiveKeymap { get; set; } = "";

    /// <summary>The editors' tab width in columns; zero is the default of <see cref="DefaultEditorTabWidth"/>.</summary>
    public int EditorTabWidth { get; init; }
    /// <summary>Whether code editors show the line-number column.</summary>
    public bool EditorLineNumbers { get; set; } = true;
    /// <summary>Whether Tab indents with a tab character rather than spaces, unless the file or its .editorconfig says otherwise.</summary>
    public bool EditorIndentWithTabs { get; init; }
    /// <summary>Whether editors follow a file's own clear indentation (tabs or spaces, and their size) over the settings.</summary>
    public bool EditorDetectIndent { get; set; } = true;
    /// <summary>Whether a trackpad pinch, a touch pinch or Ctrl/Cmd with the wheel changes the editors' text size; off, those gestures do nothing there.</summary>
    public bool EditorZoomGestures { get; set; } = true;
    /// <summary>Whether file editors wrap long lines at the pane edge instead of scrolling sideways; a bounded file line width still wraps at its column.</summary>
    public bool EditorSoftWrap { get; set; }
    /// <summary>Whether diffs (Changes, diff tabs) wrap long lines at the pane edge instead of scrolling sideways or cutting them off.</summary>
    public bool DiffSoftWrap { get; set; }
    /// <summary>The code editors' font family; empty is the bundled JetBrains Mono, and so is a family a client does not have.</summary>
    public string EditorFontFamily { get; set; } = "";
    /// <summary>The code editors' row height in tenths of the font's natural line height (10–20); zero is the default of 10.</summary>
    public int EditorLineHeight { get; init; }
    /// <summary>The accent colour: a curated id or a custom <c>#rrggbb</c>, opaque to the host; empty is the theme's own accent.</summary>
    public string Accent { get; set; } = "";
    /// <summary>
    /// The terminal chips the user hid, as comma-separated chip ids (<c>model</c>, <c>env/env-mise</c>), opaque to the host;
    /// empty shows every chip, and a chip whose id is not listed, a new kind included, shows.
    /// </summary>
    public string TerminalHiddenChips { get; set; } = "";
    /// <summary>
    /// Whether Projects lists a workspace under the terminal or chat that created it, one value for every client. Null only before the host's
    /// first load, which seeds it from the profile of the machine running the host; a host below protocol 25 serves none.
    /// </summary>
    public bool? GroupWorkspacesUnderCreator { get; init; }
    /// <summary>
    /// Whether this host runs the external plugins the user turned on, each in a plugin process of its own. Off by default; while off,
    /// external plugins are listed but nothing of theirs runs. Each runs in a sandbox, with the permissions the user agreed to. There is no signature. Protocol 31.
    /// </summary>
    public bool DeveloperMode { get; init; }
    /// <summary>
    /// Folders the host searches for tools after the login shell's PATH, one absolute path per line; empty adds none. For tools the
    /// shell's PATH does not reach, such as a folder set up only in a terminal profile. Protocol 32.
    /// </summary>
    public string ExtraPath { get; set; } = "";
    /// <summary>
    /// Whether clients show the global tabs: a strip above all projects with terminals and agent chats that start in the home folder.
    /// Off by default. Turning it off here ends nothing: a client asks the user and closes the tabs first. Protocol 37.
    /// </summary>
    public bool GlobalTabs { get; init; }

    /// <summary>Whether <paramref name="value"/> can be a default agent: empty, or a well-formed plugin id.</summary>
    public const int MinChangesOutlineWidth = 160, MaxChangesOutlineWidth = 1200;

    /// <summary>Whether <paramref name="value"/> can be a file tree width: 0 (the default) or a whole number of pixels in range.</summary>
    public static bool ValidChangesOutlineWidth(int value) => value == 0 || value is >= MinChangesOutlineWidth and <= MaxChangesOutlineWidth;

    public static bool ValidDefaultAgent(string value) => value.Length == 0 || PluginIdentity.IsPluginId(value);

    public const int DefaultEditorTabWidth = 4, MinEditorTabWidth = 1, MaxEditorTabWidth = 8;
    public const int DefaultEditorLineHeight = 10, MinEditorLineHeight = 10, MaxEditorLineHeight = 20, MaxEditorFontFamilyLength = 200;
    public const string DefaultBellFeatures = "attention,title";
    public static readonly IReadOnlyList<string> BellFeatureNames = ["system", "attention", "title"];

    /// <summary>A bell feature list in canonical order, or null when it names something else; empty and <c>none</c> enable nothing.</summary>
    public static string? NormalizeBellFeatures(string value)
    {
        var named = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (named is ["none"] || named.Length == 0) return "none";
        if (named.Any(name => !BellFeatureNames.Contains(name))) return null;
        return string.Join(",", BellFeatureNames.Where(named.Contains));
    }

    /// <summary>A hidden-chips list in canonical form (distinct ids in ordinal order), or null when an id is empty, too long or holds a comma or control character.</summary>
    public static string? NormalizeTerminalHiddenChips(string value)
    {
        var ids = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Any(id => id.Length > 128 || id.Any(char.IsControl))) return null;
        return string.Join(",", ids.Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>Whether this bell feature is on.</summary>
    public bool Bell(string feature) => BellFeatures.Split(',').Contains(feature);
    public const int DefaultTerminalReplayKb = 64;
    public const int MaxTerminalReplayKb = 1024;
    public const int DefaultTerminalUndoCloseSeconds = 5;
    public const int MaxTerminalUndoCloseSeconds = 600;
}

/// <summary>
/// A project's identity, kept while it is open or recent so closing and reopening it changes nothing but
/// <paramref name="LastOpened"/> (Unix milliseconds). The slug is a readable name unique among the host's projects.
/// </summary>
public sealed record ProjectRecord(string Id, string Path, string Slug, long LastOpened);

/// <summary>
/// One host's shared state. Every snapshot is complete, so a client that missed
/// events rehydrates from the next one it receives.
/// </summary>
public sealed record HostState
{
    public long Revision { get; init; }
    public HostSettings Settings { get; init; } = new();
    /// <summary>The custom keymap presets; the built-in IntelliJ preset is code, not state. An older profile has none.</summary>
    public IReadOnlyList<KeymapPreset> KeymapPresets { get; init; } = [];
    public IReadOnlyList<string> Projects { get; init; } = [];
    public IReadOnlyList<string> RecentProjects { get; init; } = [];
    /// <summary>One record per open or recent project, in no particular order.</summary>
    public IReadOnlyList<ProjectRecord> ProjectRecords { get; init; } = [];
    /// <summary>Workspace path to JSON server configuration map; independent after creation.</summary>
    public IReadOnlyDictionary<string, string> WorkspaceLanguages { get; init; } = new Dictionary<string, string>();
    /// <summary>Project root to JSON server-id array started before managed agent launches.</summary>
    public IReadOnlyDictionary<string, string> ProjectLanguageAutostart { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// Project root to the JSON server-id array the user hid from the Code Intelligence pane: a personal choice, never written to the
    /// shared <c>language.toml</c>. Hidden servers are not suggested and not started before agent launches.
    /// </summary>
    public IReadOnlyDictionary<string, string> ProjectLanguageHidden { get; init; } = new Dictionary<string, string>();
    /// <summary>Unexpected language-server deaths this host saw, keyed by workspace, NUL and server id, valued "time|reason". Never persisted; clients toast each new value.</summary>
    public IReadOnlyDictionary<string, string> LanguageDeaths { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// Project root to the JSON status of its <c>.tereditor/language.toml</c> as the host last read it: path, whether it
    /// exists, a stamp that changes with every edit, the server ids it configures and diagnostics for what was ignored.
    /// Derived by the host, never persisted; absent until the project's language configuration was first used.
    /// </summary>
    public IReadOnlyDictionary<string, string> ProjectLanguageFiles { get; init; } = new Dictionary<string, string>();
    /// <summary>Project roots whose user chose to keep an untracked <c>.tereditor</c> directory in the repository; they are not asked again.</summary>
    public IReadOnlyList<string> TereditorExcludeDeclined { get; init; } = [];
    public IReadOnlyDictionary<string, string> WorkspaceLabels { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// Workspaces with a result the user has not seen yet (ThinkRail #770), by path: <c>blocked</c> (an agent waits for
    /// input), <c>failed</c>, <c>done</c>, or <c>manual</c> (marked unread by hand). Persisted and shared by every client.
    /// </summary>
    public IReadOnlyDictionary<string, string> UnreadWorkspaces { get; init; } = new Dictionary<string, string>();
    /// <summary>A project's display name by root, when renamed; persisted, kept across close and reopen (ThinkRail #764).</summary>
    public IReadOnlyDictionary<string, string> ProjectLabels { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// The remote the Forge pane shows for a project the user chose one for, by project root: <c>plugin id|remote name</c>, or
    /// <c>plugin id|submodule path:remote name</c> for a submodule's repository (its path percent-encoded). Absent while the pane
    /// chooses itself. Persisted and shared by every client; a remote that is gone is ignored by the pane, not forgotten here.
    /// </summary>
    public IReadOnlyDictionary<string, string> ForgeChoices { get; init; } = new Dictionary<string, string>();
    /// <summary>A project's display name: its renamed label, else its folder name.</summary>
    public string ProjectName(string projectRoot) => ProjectLabels.GetValueOrDefault(projectRoot) ??
        (Path.GetFileName(projectRoot.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : projectRoot);
    /// <summary>The ref each workspace was created from, recorded by the host and never changed by a client.</summary>
    public IReadOnlyDictionary<string, string> WorkspaceBases { get; init; } = new Dictionary<string, string>();
    /// <summary>A review target re-pointed away from the creation base; absent while they agree.</summary>
    public IReadOnlyDictionary<string, string> WorkspaceDiffBases { get; init; } = new Dictionary<string, string>();
    /// <summary>The ref a workspace's changes are measured against: its re-pointed target, else its creation base, else none.</summary>
    public string DiffBase(string workspace) =>
        WorkspaceDiffBases.GetValueOrDefault(workspace) ?? WorkspaceBases.GetValueOrDefault(workspace) ?? "";

    /// <summary>The persisted workspace registry of every project, each project's Default workspace first.</summary>
    public IReadOnlyList<WorkspaceRecord> Workspaces { get; init; } = [];

    public IEnumerable<WorkspaceRecord> WorkspacesOf(string projectRoot) => Workspaces.Where(workspace => workspace.ProjectRoot == projectRoot);
    /// <summary>Plugin settings namespaces by plugin id, each a JSON object; its <c>enabled</c> member belongs to core.</summary>
    public IReadOnlyDictionary<string, JsonElement> PluginSettings { get; init; } = new Dictionary<string, JsonElement>();
    /// <summary>Extra directories scanned for external plugins, besides the state directory's <c>plugins</c>.</summary>
    public IReadOnlyList<string> PluginPaths { get; init; } = [];
    /// <summary>What the user allowed each external plugin, by plugin id. Host-local: it is persisted and never sent to a client, which reads the roster's <see cref="PluginRosterEntry.Ungranted"/>.</summary>
    public IReadOnlyDictionary<string, PluginGrant> PluginGrants { get; init; } = new Dictionary<string, PluginGrant>();
    /// <summary>The plugin roster as the host's runtime last reconciled it. Not persisted.</summary>
    public IReadOnlyList<PluginRosterEntry> Plugins { get; init; } = [];
    /// <summary>The agent record of each terminal that has one; persisted, and dropped when its terminal closes. A plugin writes it: the host only stores and broadcasts it, and holds no agent behavior.</summary>
    public IReadOnlyList<TerminalAgent> TerminalAgents { get; init; } = [];
    /// <summary>
    /// The title of each terminal's tab, at most one per terminal: the strongest of a user rename, an agent's <c>set_title</c>
    /// and the program's OSC 0/2 title (see <see cref="TerminalTitleSource"/>). User and agent titles persist; program
    /// titles are live only. All are dropped when the terminal closes.
    /// </summary>
    public IReadOnlyList<TerminalTitle> TerminalTitles { get; init; } = [];
    /// <summary>
    /// The open agent chats of the global tabs, oldest first; persisted. The global terminals are in the terminal catalog instead, under
    /// <see cref="HomeDirectory"/> with <see cref="GlobalTabs.TerminalPrefix"/> keys.
    /// </summary>
    public IReadOnlyList<GlobalChat> GlobalChats { get; init; } = [];
    /// <summary>The terminal or chat whose <c>workspace_create</c> made each workspace, in creation order; persisted, and dropped with the workspace. Clients group a workspace under its creator.</summary>
    public IReadOnlyList<WorkspaceCreatorEntry> WorkspaceCreators { get; init; } = [];
    /// <summary>
    /// The long-running processes agents reported with <c>owned_process_report</c>, which tereditor stops when their terminal
    /// closes or it quits. Never persisted here: the host's registry keeps its own file.
    /// </summary>
    public IReadOnlyList<OwnedProcessInfo> OwnedProcesses { get; init; } = [];
    /// <summary>
    /// Agents asking to move their terminal tab into a workspace they created (<c>workspace_emigrate</c>), each waiting for
    /// the user's answer from any client. Never persisted: an unanswered request ends with its tool call.
    /// </summary>
    public IReadOnlyList<TerminalEmigrationRequest> PendingEmigrations { get; init; } = [];
    /// <summary>
    /// Approved emigrations whose relaunch failed, newest last, with the error as <see cref="TerminalEmigrationRequest.Reason"/>;
    /// the tab went back to its workspace. Never persisted; clients notify once per id.
    /// </summary>
    public IReadOnlyList<TerminalEmigrationRequest> FailedEmigrations { get; init; } = [];
    /// <summary>
    /// Revived agent tabs whose session tereditor did not resume on its own: each waits for the user to resume it or start
    /// fresh, from any client, through <see cref="HostStateChange.AnswerResume"/>. Never persisted: the next revival offers again.
    /// </summary>
    public IReadOnlyList<TerminalResumeOffer> ResumeOffers { get; init; } = [];
    /// <summary>
    /// What the terminals' memory guard did in each tab since its banner was last dismissed, shown in the tab's banner row by every client
    /// and dismissed for all of them through <see cref="HostStateChange.DismissGuardNotice"/>. Never persisted.
    /// </summary>
    public IReadOnlyList<TerminalGuardNotice> GuardNotices { get; init; } = [];
    /// <summary>The host's operating system; null from a host that does not report it.</summary>
    public HostPlatform? Platform { get; init; }
    /// <summary>The host's own user home folder, so a client shows exactly that folder as <c>~</c>; null from a host that does not report it, and then no path is abbreviated.</summary>
    public string? HomeDirectory { get; init; }
    /// <summary>
    /// Whether a folder is the home folder and no open project or workspace: only global tabs run there, so nothing may list, watch or
    /// index it. A user who opens the home folder as a project has asked for exactly that.
    /// </summary>
    public bool OnlyGlobal(string folder) => HomeDirectory is { Length: > 0 } home && folder.TrimEnd('/', '\\') == home.TrimEnd('/', '\\') &&
        !Projects.Contains(home) && !Workspaces.Any(workspace => workspace.Path == home);
    /// <summary>Whether this client's own connection to the host runs over Tailscale, as the host saw it; false for embedded and other transports.</summary>
    public bool ConnectedThroughTailscale { get; init; }
    /// <summary>The PATH the host finds and runs tools with, and where it came from; null from a host that does not report it (below protocol 32). Never persisted.</summary>
    public HostToolPath? ToolPath { get; init; }
}

/// <summary>
/// The PATH the host finds and runs tools with. <paramref name="Source"/> says where its first part came from: <c>shell</c> (the user's
/// login shell; entries the app inherited that it lacks, such as an activated environment, still come first), <c>cache</c> (the login shell's PATH from the last start, while the shell is asked again), <c>registry</c> (Windows'
/// machine and user PATH) or <c>process</c> (only the PATH the app started with, plus the usual tool folders). <paramref name="Shell"/>
/// is the shell asked, empty on Windows; <paramref name="Problem"/> is why the shell gave nothing, empty when it did.
/// </summary>
public sealed record HostToolPath(string Path, string Source, string Shell, string Problem);

public sealed record TerminalAgent(TerminalRef Terminal, TerminalAgentRecord Record);

/// <summary>An agent's request to move its tab from <paramref name="Terminal"/>'s workspace into <paramref name="Target"/>, awaiting the user.</summary>
/// <param name="Reason">The agent's own explanation, shown in the prompt; may be empty.</param>
/// <summary>A process an agent reported as its own, shown to the user.</summary>
public sealed record OwnedProcessInfo(TerminalRef Terminal, int Pid, string Description);

public sealed record TerminalEmigrationRequest(string Id, TerminalRef Terminal, string Target, string Reason = "");

/// <summary>A revived agent tab's session, offered for resuming instead of resumed automatically.</summary>
/// <param name="Agent">The agent record's kind (<c>claude</c>, <c>codex</c>, <c>omp</c>, ...).</param>
/// <param name="SessionId">The recorded session id; empty for a legacy record that has none.</param>
/// <param name="OpenElsewhere">The session is already open in another process (another tab, window or tereditor instance), so only a fresh start is offered.</param>
/// <param name="OwnerText">Who has the session open (pid, age, tty, whether a live tereditor owns it), shown instead of a generic refusal; empty when unknown.</param>
/// <param name="QuitConfirmation">Set only when the owner is a stray process left by a tereditor instance that is gone: the text a client confirms before asking the host to end it. Empty offers no quit.</param>
/// <param name="Progress">The host's inline status while it ends the stray owner, or why that failed; empty otherwise.</param>
public sealed record TerminalResumeOffer(TerminalRef Terminal, string Agent, string SessionId, bool OpenElsewhere = false,
    string OwnerText = "", string QuitConfirmation = "", string Progress = "");

/// <summary>The memory guard's banner of one tab: what it did there since the banner was last dismissed.</summary>
/// <param name="Text">The banner's line: the one notice, or for several a count with the latest.</param>
/// <param name="Lines">The notices, oldest first; the newest <see cref="MaxLines"/> of them.</param>
/// <param name="Count">How many notices there were, including those no longer in <paramref name="Lines"/>.</param>
/// <param name="Sequence">Rises with every notice on the host: a dismissal names the one it saw, and a newer notice shows the banner again.</param>
public sealed record TerminalGuardNotice(TerminalRef Terminal, string Text, IReadOnlyList<string> Lines, int Count, long Sequence)
{
    public const int MaxLines = 20;
}

/// <param name="Workspace">The created workspace's path.</param>
/// <param name="Creator">The terminal tab (a chat's id starts with <c>chat:</c>) whose <c>workspace_create</c> made it.</param>
public sealed record WorkspaceCreatorEntry(string Workspace, TerminalRef Creator);

/// <param name="Source">Who chose the title; a stronger source's title is never replaced by a weaker one's.</param>
public sealed record TerminalTitle(TerminalRef Terminal, string Title, TerminalTitleSource Source = TerminalTitleSource.User);

/// <summary>An open agent chat of the global tabs.</summary>
/// <param name="Scheme">The document scheme of the plugin that draws it.</param>
/// <param name="Id">The chat's id within the scheme.</param>
/// <param name="Title">The title it was opened with; a later one is in <see cref="HostState.TerminalTitles"/> under the home folder and this id.</param>
/// <param name="Opened">When it was opened (Unix milliseconds, the host's clock), which orders the tabs.</param>
public sealed record GlobalChat(string Scheme, string Id, string Title, long Opened)
{
    public const int Max = 64;
    public string Key => Scheme + ":" + Id;
}

/// <summary>Who titled a terminal tab. A user rename outranks an agent's title, which outranks the program's.</summary>
public enum TerminalTitleSource
{
    /// <summary>The user, renaming the tab. The default, so titles stored before sources existed stay as they were.</summary>
    User = 0,
    /// <summary>An agent, through the <c>set_title</c> tool.</summary>
    Agent = 1,
    /// <summary>The program in the terminal, through OSC 0 or OSC 2.</summary>
    Program = 2
}

/// <summary>
/// The permissions the user agreed to for one external plugin (<see cref="PluginPermissions"/>), and the plugin's folder at that moment.
/// Another folder with the same plugin id is another plugin, so it has to ask again. An empty folder, which only someone who writes the
/// state file by hand leaves, means any folder.
/// </summary>
public sealed record PluginGrant(string Folder, IReadOnlyList<string> Permissions);

public sealed record HostStateChange(string Kind, string Key = "", string Value = "")
{
    public const int RecentLimit = 10;

    public static HostStateChange Setting(string name, string value) => new("setting", name, value);
    /// <summary>Creates or replaces a custom keymap preset; the name must be a valid, unused one and never the built-in's, the bindings a <see cref="KeymapBindings"/> document.</summary>
    public static HostStateChange SaveKeymap(string name, string bindings) => new("keymap-save", name, bindings);
    /// <summary>Renames a custom keymap preset; the active choice follows it.</summary>
    public static HostStateChange RenameKeymap(string name, string next) => new("keymap-rename", name, next);
    /// <summary>Deletes a custom keymap preset; deleting the active one makes the built-in preset active.</summary>
    public static HostStateChange DeleteKeymap(string name) => new("keymap-delete", name);
    /// <summary>Makes a keymap preset active for every client; an empty name selects the built-in preset.</summary>
    public static HostStateChange SelectKeymap(string name) => Setting("keymap", name);
    /// <summary>An empty label restores the directory name.</summary>
    public static HostStateChange Label(string path, string label) => new("workspace-label", path, label);
    /// <summary>Re-points a workspace's review target; an empty ref, or its creation base, restores that base.</summary>
    public static HostStateChange DiffBase(string path, string reference) => new("workspace-diff-base", path, reference);
    /// <summary>Remembers that a project keeps its <c>.tereditor</c> directory in the repository, so it is not offered a local exclusion again.</summary>
    public static HostStateChange DeclineTereditorExclude(string projectRoot) => new("tereditor-exclude-declined", projectRoot);
    /// <summary>Persists the title of a terminal tab for every client.</summary>
    public static HostStateChange TitleTerminal(TerminalRef terminal, string title) => new("terminal-title", JsonSerializer.Serialize(terminal, HostAbstractionsJson.Default.TerminalRef), title);
    /// <summary>Records an agent chat as a global tab; one already open changes nothing. Protocol 37.</summary>
    public static HostStateChange OpenGlobalChat(string scheme, string id, string title) => new("global-chat-open", scheme + ":" + id, title);
    /// <summary>Removes a chat from the global tabs, with its title. The chat's owner ends its process. Protocol 37.</summary>
    public static HostStateChange CloseGlobalChat(string scheme, string id) => new("global-chat-close", scheme + ":" + id);
    /// <summary>Marks a workspace unread for a reason (blocked, failed, done or manual); a stronger reason already recorded stays.</summary>
    public static HostStateChange MarkUnread(string path, string reason) => new("workspace-unread", path, reason);
    /// <summary>Marks a workspace read. By hand it keeps a blocked agent's mark; <paramref name="seen"/> clears every mark.</summary>
    public static HostStateChange MarkRead(string path, bool seen = false) => new("workspace-read", path, seen ? "seen" : "");
    /// <summary>Renames a project for display only; its path and identity stay. A name equal to the folder name clears the label.</summary>
    public static HostStateChange RenameProject(string projectRoot, string name) => new("project-label", projectRoot, name);
    /// <summary>Remembers the remote the Forge pane shows for a project (<see cref="HostState.ForgeChoices"/>); an empty choice lets the pane choose again.</summary>
    public static HostStateChange ForgeChoice(string projectRoot, string choice) => new("forge-choice", projectRoot, choice);
    public static HostStateChange OpenProject(string path) => new("project-open", path);
    /// <summary>Moves an open project to the front of the recents.</summary>
    public static HostStateChange CloseProject(string path) => new("project-close", path);
    public static HostStateChange ForgetProject(string path) => new("project-forget", path);
    /// <summary>Merges a JSON object into one plugin's settings namespace; null resets the namespace.</summary>
    public static HostStateChange PluginSettings(string id, string? json) => new("plugin-settings", id, json ?? "");
    public static HostStateChange PluginEnabled(string id, bool enabled) => PluginSettings(id, enabled ? """{"enabled":true}""" : """{"enabled":false}""");
    /// <summary>
    /// Agrees to the permissions an external plugin asks for, as the user read them. The host stores those the plugin's manifest still
    /// asks for, in place of an earlier answer. Protocol 36.
    /// </summary>
    public static HostStateChange GrantPlugin(string id, IReadOnlyList<string> permissions) => new("plugin-grant", id, JsonSerializer.Serialize(permissions, HostAbstractionsJson.Default.IReadOnlyListString));
    /// <summary>Answers a pending <see cref="HostState.PendingEmigrations"/> request; an unknown or answered id changes nothing.</summary>
    public static HostStateChange AnswerEmigration(string id, bool approved) => new("terminal-emigration-answer", id, approved ? "approve" : "deny");
    /// <summary>Answers a revived tab's <see cref="HostState.ResumeOffers"/> entry: resume its session, or start a fresh one.</summary>
    public static HostStateChange AnswerResume(TerminalRef terminal, bool resume) => new("terminal-resume-answer", JsonSerializer.Serialize(terminal, HostAbstractionsJson.Default.TerminalRef), resume ? "resume" : "fresh");
    /// <summary>Answers a resume offer by ending its stray owner process, then resuming; the host re-checks that the process is still a stray owner.</summary>
    public static HostStateChange QuitOwnerAndResume(TerminalRef terminal) => new("terminal-resume-answer", JsonSerializer.Serialize(terminal, HostAbstractionsJson.Default.TerminalRef), "quit");
    /// <summary>Dismisses a tab's memory guard banner for every client, up to the notice <paramref name="sequence"/> the client showed.</summary>
    public static HostStateChange DismissGuardNotice(TerminalRef terminal, long sequence) => new("terminal-guard-dismiss", JsonSerializer.Serialize(terminal, HostAbstractionsJson.Default.TerminalRef), sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
    /// <summary>Asks the host to read the login shell's PATH again (the registry's on Windows). Protocol 32.</summary>
    public static HostStateChange RefreshToolPath() => new("tool-path-refresh");
    public static HostStateChange PluginPaths(IReadOnlyList<string> paths) => new("plugin-paths", Value: JsonSerializer.Serialize(paths, HostAbstractionsJson.Default.IReadOnlyListString));
}

public interface IHostStateService
{
    /// <summary>The host's protocol version, so a client shipped separately can detect drift.</summary>
    ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default);
    ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default);
    /// <summary>Applies the changes atomically and publishes one snapshot to every watcher.</summary>
    ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default);
    /// <summary>Yields the current snapshot, then every later one, until cancelled or disconnected.</summary>
    IAsyncEnumerable<HostState> WatchAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Yields each later project and workspace lifecycle change, after the snapshot that carries it was saved and
    /// published. Nothing is replayed: a client that reconnects rehydrates from <see cref="WatchAsync"/>.
    /// </summary>
    IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default);
}