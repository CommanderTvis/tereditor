using System.Reflection;

namespace Tereditor.Host.Abstractions;

/// <summary>
/// The wire-compatibility counter of this build. It rises whenever a host operation or message changes
/// in a way an independently shipped client must know about. Each feature that an older host cannot serve
/// records the version that introduced it here, so a newer client can hide that feature.
/// A retired feature keeps its constant, so a newer host can still tell what an older client expects.
/// </summary>
public static class HostProtocol
{
    public const int Current = 38;

    /// <summary>A content search limited to one folder (<c>IProjectRpc.SearchAsync</c>'s scope). A host below it would search the whole workspace, so a client does not offer it there.</summary>
    public const int FolderSearch = 38;

    /// <summary>The <c>global-tabs</c> setting and the state's global chats, with their changes: terminals and agent chats above all projects. A host below it rejects the keys, so a client offers no global tabs there.</summary>
    public const int GlobalTabs = 37;

    /// <summary>The <c>plugin-grant</c> change and the roster's permissions: external plugins run in a sandbox, with what the user agreed to. A host below it rejects the change and runs external plugins without a sandbox, so a client says so there.</summary>
    public const int PluginPermissions = 36;

    /// <summary>Submodules: <c>IProjectRpc.ListSubmodulesAsync</c> and <c>ApplySubmoduleActionAsync</c>, their marks in listings, status and diffs, and the check-out in file changes. A host below it shows a submodule as one plain row, so a client offers nothing for it there.</summary>
    public const int Submodules = 35;
    /// <summary>The <c>forge-choice</c> change and the state's forge choices: the remote the Forge pane shows for a project. A host below it rejects the change, so a client keeps the choice for the session only.</summary>
    public const int ForgeChoices = 34;

    /// <summary>The <c>file-language:&lt;path&gt;</c> setting: the syntax the user picked for a file. A host below it rejects the key, so a client keeps the pick for the session only.</summary>
    public const int FileLanguages = 33;

    /// <summary>The <c>extra-path</c> setting, the <c>tool-path-refresh</c> change and the state's tool PATH: which PATH the host runs tools with. A host below it rejects both, so a client shows neither.</summary>
    public const int ToolPath = 32;

    /// <summary>The <c>developer-mode</c> setting: external plugins run, each in a plugin process of its own. A host below it rejects the key and runs no external plugin, so a client offers no switch there.</summary>
    public const int DeveloperMode = 31;

    /// <summary>The <c>changes-outline-width</c> setting: the width of the Changes review's file tree. A host below it rejects the key, so a client keeps the width for this session only.</summary>
    public const int ChangesOutlineWidth = 30;

    /// <summary>The <c>onboarding-done</c> and <c>default-agent</c> settings: the first-run guide's flag and the agent the user picked. A host below it rejects the keys, so a client offers no guide there.</summary>
    public const int Onboarding = 29;

    /// <summary>Custom layout presets left the shared state, with their <c>preset-save</c>, <c>preset-rename</c> and <c>preset-delete</c> changes (state field 3, retired). A client below it still offers them, and this host rejects the changes.</summary>
    public const int LayoutPresetsRemoved = 28;

    /// <summary>The <c>editor-soft-wrap</c> and <c>diff-soft-wrap</c> settings: long lines wrap at the pane edge in editors and diffs. A host below it rejects the keys, so a client leaves the choices disabled.</summary>
    public const int SoftWrapSettings = 27;

    /// <summary>The <c>agent-icons-colored</c> setting: agent icons in their brand colour. A host below it rejects the key, so a client offers no choice there.</summary>
    public const int AgentIconColors = 26;

    /// <summary>The terminals' memory guard is the Processes plugin's: its limits are that plugin's settings, no longer the <c>terminal-memory</c> host setting (wire member 34, retired). A host below it still holds them as that setting, so a client edits them there.</summary>
    public const int TerminalMemoryInPlugin = 24;

    /// <summary>
    /// Whether Projects groups a workspace under the terminal or chat that created it (<c>group-workspaces-under-creator</c>) is one host setting every
    /// client follows. A host below it serves none, so a client falls back to its own profile value there.
    /// </summary>
    public const int RailGroupingFollowsHost = 25;

    /// <summary>Go to file (<c>IProjectRpc.FindFilesAsync</c>): files matched by name. A host below it answers <c>Unimplemented</c>, so a client offers no file-name search there.</summary>
    public const int FileNameSearch = 23;

    /// <summary>The terminal chips the user hid (<c>terminal-hidden-chips</c>). A host below it rejects the setting, so a client offers no chip choice there.</summary>
    public const int TerminalHiddenChips = 22;

    /// <summary>The <c>hidden</c> file-type icon style: no icon beside file and folder names. A host below it rejects the style, so a client does not offer it.</summary>
    public const int FileTypeIconsHidden = 20;

    /// <summary>The memory guard's notices as each terminal tab's banner in the shared state, dismissed with a state change, instead of lines in the terminal's output.</summary>
    public const int TerminalGuardNotices = 21;

    /// <summary>
    /// External plugins' views over the plugin service's surface session (<c>IPluginRpc.SurfaceAsync</c>). A host below
    /// it answers <c>Unimplemented</c>, and a client leaves such a plugin dormant.
    /// </summary>
    public const int IsolatedSurfaces = 19;

    /// <summary>Custom keymap presets and the active keymap in the shared state, with their state changes. A host below it keeps none, so a client offers no keymap editing there.</summary>
    public const int Keymaps = 18;

    /// <summary>
    /// The branch status carries the owning repo hosting plugin's id and the neutral pull request (field 14) instead of GitHub's own
    /// spellings (fields 12 and 13). A client below it reports no review; a host below it reports none to a client at or above it.
    /// </summary>
    public const int NeutralPullRequest = 15;

    /// <summary>The file-type icon style (plain, colored, material) beside the on/off toggle.</summary>
    public const int FileTypeIconStyle = 14;

    /// <summary>Listing any host directory by absolute path, for choosing a host file to attach to an agent.</summary>
    public const int HostDirectoryBrowse = 11;
    /// <summary>A save can overwrite a file that changed on disk (<c>FileSaveRequest.Overwrite</c>), and one that finds the file changed fails as <c>HostErrorCode.FileChangedOnDisk</c>.</summary>
    public const int SaveOverwrite = 17;
    /// <summary>The processes agents reported as their own (<c>owned_process_report</c>) in the shared state.</summary>
    public const int OwnedProcesses = 16;
    /// <summary>Pending <c>workspace_emigrate</c> requests in the shared state, answered with a state change.</summary>
    public const int TerminalEmigration = 12;
    /// <summary>Revived agent tabs offer their session in the shared state instead of resuming it, answered with a state change.</summary>
    public const int TerminalResumeOffers = 13;

    /// <summary>The host setting that turns Ghostty's shell integration off for shells started afterwards.</summary>
    public const int ShellIntegration = 10;

    /// <summary>
    /// Air Context is a plugin: its visibility switch and enabled workspaces left the host state and its operations left the
    /// typed project services, so a client below this version still reads and calls them where they were.
    /// </summary>
    public const int AirContextPlugin = 8;

    /// <summary>Excluding a project's <c>.tereditor</c> directory locally, and remembering that a project declined to.</summary>
    public const int TereditorExclude = 9;

    /// <summary>The core file-type icon setting, shared independently of the plugin roster.</summary>
    public const int FileTypeIcons = 7;

    /// <summary>All remote platforms use the multiplexed protobuf WebSocket protocol.</summary>
    public const int WebSocketTransport = 5;

    /// <summary>Revert and undo of a change, and the SHA-256 on both diff sides they depend on.</summary>
    public const int ChangeWritePath = 2;

    /// <summary>
    /// A mutation replayed under its request id runs once. A client replays only against a host that reports
    /// at least this version; against an older one a call lost with its connection still fails to the caller.
    /// </summary>
    public const int RequestReplay = 3;

    /// <summary>The build's own version, reported beside the protocol number.</summary>
    public static string BuildVersion => typeof(HostProtocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
}

/// <summary>What a host reports about itself; version 0 means the host predates the handshake.</summary>
public sealed record HostHandshake(int ProtocolVersion, string HostVersion)
{
    /// <summary>Whether this host serves a feature introduced at <paramref name="introducedAt"/>.</summary>
    public bool Supports(int introducedAt) => ProtocolVersion >= introducedAt;
}