namespace Tereditor.Plugins.Api;

/// <summary>
/// The static description of a plugin: identity, versioning, its two entry assemblies, and what it declares
/// before any of its code runs. A builtin plugin constructs this record in code; an external plugin ships the
/// same fields as <see cref="FileName"/> in its directory, read with <see cref="PluginJson.Options"/>.
/// <see cref="Contributes"/> exists because the file-open dispatcher and the layout need a contribution to be
/// known before the plugin's code runs; the control or finer predicate behind it is registered by the UI half
/// during activation.
/// </summary>
/// <param name="Id">The plugin's namespace for every method, channel, route, tool id and settings key. For an external plugin it must equal its directory name, unless the user added that very directory as a plugin folder.</param>
/// <param name="Label">Shown in the roster, Settings › Plugins and a dormant tool placeholder.</param>
/// <param name="Icon">A Remix Icon name (for example <c>puzzle-2-line</c>) or <c>asset:&lt;path&gt;</c> naming an SVG or PNG under <see cref="Assets"/>; an unknown name falls back to a generic glyph.</param>
/// <param name="Version">The plugin's own version, informational only.</param>
/// <param name="ApiGeneration">The <see cref="PluginApi.Generation"/> this plugin was built against; a mismatch is refused before load.</param>
/// <param name="WireVersion">Incremented whenever the plugin's methods or channels change, so a separately shipped half can detect drift.</param>
public sealed record PluginManifest(string Id, string Label, string Icon, string Version, int ApiGeneration, int WireVersion)
{
    /// <summary>The manifest file an external plugin ships at the root of its directory.</summary>
    public const string FileName = "tereditor-plugin.json";

    /// <summary>One sentence on what the plugin does, shown under its label in Settings.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// The group Settings › Plugins lists the plugin under, such as <see cref="PluginCategories.Python"/>: plugins of
    /// one language share a category (its language server and the plugin that activates its environments belong together). Any other name makes its own group, and a plugin without one is listed under
    /// <see cref="PluginCategories.Other"/>.
    /// </summary>
    public string? Category { get; init; }

    /// <summary>
    /// How complete the plugin's support is, such as <see cref="PluginSupportLevels.Early"/>; Settings › Plugins shows it
    /// as a badge on the card. Absent for fully supported plugins.
    /// </summary>
    public string? Support { get; init; }

    /// <summary>
    /// True for an agent plugin whose program tereditor can download itself as a pinned copy (Pi and omp, on the Runtimes plugin's Bun),
    /// so an agent that is not on PATH can still run. It only states what is possible: nothing downloads until the user asks.
    /// </summary>
    public bool ManagedDownload { get; init; }

    /// <summary>Honoured for a builtin plugin; an external plugin always arrives disabled regardless of this value.</summary>
    public bool EnabledByDefault { get; init; }

    /// <summary>
    /// The <see cref="HostKind"/>s the plugin cannot run on, such as <see cref="HostKind.PureWeb"/> for one that needs
    /// a shell or a process. A host of a listed kind refuses the plugin before any of its code loads, naming the kind,
    /// and its dependents are refused with it; Settings › Plugins shows the reason. Empty means it runs everywhere.
    /// </summary>
    public IReadOnlyList<HostKind> UnavailableOn { get; set; } = [];

    /// <summary>
    /// Whether the plugin works in headless tereditor, which has no window, terminal or agent of its own. A headless host
    /// runs only plugins that say <see cref="HeadlessSupport.Yes"/>, and refuses a dependent of a plugin it does not run.
    /// A builtin plugin must state it, so the default <see cref="HeadlessSupport.Undeclared"/> fails a check.
    /// </summary>
    public HeadlessSupport Headless { get; init; }

    /// <summary>
    /// Replaces <see cref="EnabledByDefault"/> on a headless host when set. A headless plugin still has to be enabled,
    /// and this lets one start on there although a desktop leaves it off.
    /// </summary>
    public bool? HeadlessEnabledByDefault { get; init; }

    /// <summary>Other plugins this one is built on, by id and exact wire version; see <see cref="PluginDependency"/>.</summary>
    public IReadOnlyList<PluginDependency> DependsOn { get; set; } = [];

    /// <summary>
    /// The host half's assembly, relative to the plugin directory, holding exactly one public concrete
    /// subclass of <c>PluginHostModule</c>. Absent when the plugin has no host half. A builtin plugin's host
    /// half is referenced by the host instead, and this field is informational.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>
    /// The UI half's assembly, relative to the plugin directory, holding exactly one public concrete subclass
    /// of <c>PluginUIModule</c>. Absent when the plugin has no UI half. A builtin plugin's UI half is
    /// referenced by the app instead, and this field is informational.
    /// </summary>
    public string? Ui { get; init; }

    /// <summary>
    /// A directory, relative to the plugin directory, whose files the host serves to the UI half through the
    /// plugin file read and hands to the host half as its assets directory.
    /// </summary>
    public string? Assets { get; init; }

    /// <summary>
    /// What an external plugin needs beyond its own folder and storage, by the names in <see cref="PluginPermissions"/>. The user
    /// agrees to them when they turn the plugin on. An unknown name refuses the plugin. A builtin plugin ignores this field.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; set; } = [];

    /// <summary>
    /// What an agent plugin accepts for its model (API kinds, how each is injected, whether it has its own sign-in).
    /// Absent for a plugin that is not an agent. Readable by any plugin through the roster, whether or not any plugin uses it.
    /// </summary>
    public AgentRouting? AgentRouting { get; init; }

    /// <summary>The statically known parts of what the plugin contributes: side tools and file viewers.</summary>
    public PluginContributions Contributes { get; set; } = new();

    /// <summary>
    /// Agent resources the ThinkRail manifest format declares for pi sessions. tereditor has no in-process
    /// agent, so the block is parsed for compatibility and otherwise ignored.
    /// </summary>
    public PluginPiBlock? Pi { get; init; }
}

/// <summary>
/// Declares that a plugin is built on another plugin, by id and exact wire version. A plugin whose dependency
/// is absent, disabled, failed, refused or at a different wire version is refused, naming the dependency.
/// Activation runs dependency-first and disposal dependent-first; a cycle is refused at load. At runtime a
/// dependency grants calls to its declared methods and subscriptions to its channels, and nothing more. Payloads cross as
/// JSON, so a plugin may carry its own copy of the dependency's contract. Declare one only for a particular plugin: a need any
/// provider could meet, such as an agent to start, belongs to a core registry.
/// </summary>
/// <param name="Id">The id of the plugin depended on.</param>
/// <param name="WireVersion">The exact wire version the dependency must be running.</param>
public sealed record PluginDependency(string Id, int WireVersion);

/// <summary>The ThinkRail manifest's pi block, read so a shared manifest parses; tereditor does not act on it.</summary>
public sealed record PluginPiBlock
{
    /// <summary>Extension entries for pi's resource loader.</summary>
    public IReadOnlyList<string> Extensions { get; set; } = [];

    /// <summary>Skill directories for pi's resource loader.</summary>
    public IReadOnlyList<string> Skills { get; set; } = [];

    /// <summary>Whether the extensions and skills also reach delegated sub-agent sessions.</summary>
    public bool ReachesSubagents { get; init; }

    /// <summary>Whether an extension appends to the agent's system prompt.</summary>
    public bool ModifiesSystemPrompt { get; init; }
}

/// <summary>The statically known parts of a plugin, declared in its manifest before any of its code runs.</summary>
public sealed record PluginContributions
{
    /// <summary>Side tools rendered under <c>plugin:&lt;id&gt;:&lt;tool&gt;</c> layout ids.</summary>
    public IReadOnlyList<PluginSideToolContribution> SideTools { get; set; } = [];

    /// <summary>File viewers, consulted in registration order when a file opens.</summary>
    public IReadOnlyList<PluginFileViewerContribution> FileViewers { get; set; } = [];
}

/// <summary>The rail side a plugin side tool is placed on when it is first revealed.</summary>
public enum PluginToolSide
{
    /// <summary>The left rail.</summary>
    Left,

    /// <summary>The right rail.</summary>
    Right
}

/// <summary>One side tool a manifest declares, rendered under a <c>plugin:&lt;id&gt;:&lt;tool&gt;</c> layout id.</summary>
/// <param name="Tool">The tool name, unique within the plugin.</param>
/// <param name="Label">The tab title.</param>
/// <param name="Icon">A Remix Icon name or <c>asset:&lt;path&gt;</c>, resolved like <see cref="PluginManifest.Icon"/>.</param>
/// <param name="DefaultSide">The rail the tool is placed on when first revealed.</param>
public sealed record PluginSideToolContribution(string Tool, string Label, string Icon, PluginToolSide DefaultSide)
{
    /// <summary>Withheld, like Changes and Review, in a workspace whose folder has no Git history to read.</summary>
    public bool RequiresGit { get; init; }
}

/// <summary>How the file-open path reads a file before a viewer renders it.</summary>
public enum PluginFileRead
{
    /// <summary>The file is read as text, as an ordinary file tab is.</summary>
    Text,

    /// <summary>Nothing is read; the viewer fetches what it needs itself.</summary>
    None
}

/// <summary>One file viewer a manifest declares: the extensions and names it claims, and how the file is read.</summary>
public sealed record PluginFileViewerContribution
{
    /// <summary>Claimed extensions without the dot, compared case-insensitively.</summary>
    public IReadOnlyList<string> Extensions { get; set; } = [];

    /// <summary>Claimed exact file names, such as <c>BLUEPRINT.md</c>.</summary>
    public IReadOnlyList<string> Names { get; set; } = [];

    /// <summary>The read strategy the open path uses before the viewer mounts.</summary>
    public PluginFileRead Read { get; set; } = PluginFileRead.Text;
}