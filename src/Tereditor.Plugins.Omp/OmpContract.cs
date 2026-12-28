using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Omp;

/// <summary>Where a context file applies: the omp user (or profile) directory, a directory above the launch directory, or the launch directory.</summary>
public enum OmpContextScope
{
    User,
    Ancestor,
    Project
}

/// <summary>The context files tereditor offers to create when missing.</summary>
public enum OmpContextTarget
{
    /// <summary><c>&lt;workspace&gt;/AGENTS.md</c>.</summary>
    [JsonStringEnumMemberName("agents")] Agents,
    /// <summary><c>&lt;workspace&gt;/.omp/RULES.md</c>.</summary>
    [JsonStringEnumMemberName("rules")] Rules,
    /// <summary><c>&lt;workspace&gt;/.omp/APPEND_SYSTEM.md</c>.</summary>
    [JsonStringEnumMemberName("append-system")] AppendSystem
}

/// <summary>Whether <c>omp</c> was found and which version it reports.</summary>
/// <param name="Installed">Whether <c>omp --version</c> ran and exited cleanly.</param>
public sealed record OmpStatus(bool Installed, string Command)
{
    public string? Version { get; init; }
    public string? Detail { get; init; }
    /// <summary>The source in use now (<see cref="OmpSources.System"/> or <see cref="OmpSources.Managed"/>), after <see cref="OmpSettings.Source"/> is resolved.</summary>
    public string Source { get; set; } = OmpSources.System;
    /// <summary>Whether omp can be started now: it is installed, or it is the managed one and Bun is there to download and run it. A managed omp that is not downloaded yet is usable.</summary>
    public bool Usable { get; init; }
    /// <summary>The executable word a launch line starts with: the host's <c>omp</c> program that runs the managed copy on Bun; empty when the system command is used.</summary>
    public string LaunchCommand { get; set; } = "";
    /// <summary>The version tereditor pins for the managed omp.</summary>
    public string PinnedVersion { get; set; } = "";
    /// <summary>The version of the downloaded copy, the pinned one or one from an earlier pin that an update replaces; empty when none is downloaded.</summary>
    public string ManagedVersion { get; set; } = "";
    /// <summary>Whether the pinned copy is downloading now.</summary>
    public bool Installing { get; init; }
    /// <summary>What the download is doing now, in plain words; empty when it is not running.</summary>
    public string Progress { get; set; } = "";
    /// <summary>Why the last download failed; empty when it did not.</summary>
    public string Error { get; set; } = "";
    /// <summary>A plain sentence about why the source in use is not the one chosen (Bun is missing, so the default fell back to the system command); empty otherwise.</summary>
    public string SourceNote { get; set; } = "";
    /// <summary>The tereditor profile's MCP file, when launches use the profile.</summary>
    public string? ProfileMcpPath { get; init; }
    /// <summary>tereditor's omp extension that adds the editor selection to prompts, which launch lines load with <c>--extension</c>; empty when it was not written.</summary>
    public string IdeExtension { get; set; } = "";
}

/// <summary>
/// One context file row. <paramref name="Depth"/> is zero for a discovered file and the import hop for an
/// <c>@</c>-import, which follows its importer in the list.
/// </summary>
/// <param name="Provider">The omp provider that discovers it: native, claude, agents, codex, gemini, opencode, github or agents-md; <c>import</c> for an import.</param>
public sealed record OmpContextFile(string Label, string Path, OmpContextScope Scope, string Provider, long Bytes, int Depth)
{
    /// <summary>A rough token estimate, about four bytes per token.</summary>
    public long Tokens => (Bytes + 3) / 4;
    /// <summary>Another provider at the same scope and depth wins, so omp does not read this file.</summary>
    public bool Shadowed { get; init; }
    /// <summary>For an import: whether it was skipped because it was already on the import chain.</summary>
    public bool Cycle { get; init; }
}

public sealed record OmpContextOffer(OmpContextTarget Target, string Label, string RelativePath);

/// <summary>The context files omp would read for a launch in <paramref name="Root"/>, most general first, with the offers for missing ones.</summary>
/// <param name="UserDirectory">The agent directory user-level files come from: the tereditor profile's when launches use it.</param>
public sealed record OmpContextSnapshot(string Root, string UserDirectory, IReadOnlyList<OmpContextFile> Files, IReadOnlyList<OmpContextOffer> Offers);

public sealed record OmpNoParams;

public sealed record OmpWorkspaceParams(string WorkspaceId);

public sealed record OmpCreateParams(string WorkspaceId, OmpContextTarget Target);

/// <summary>The outcome of copying the default omp profile's sign-in into tereditor's profile; the message carries no credentials.</summary>
public sealed record OmpSignInResult(bool Success, string Message);

/// <summary>The kinds of row the Capabilities tab lists.</summary>
public static class OmpExtensionKinds
{
    /// <summary>A plugin package in a plugins folder (installed from npm or git, or a linked local folder).</summary>
    public const string Plugin = "plugin";
    /// <summary>A plugin installed from a marketplace (<c>name@marketplace</c>).</summary>
    public const string Marketplace = "marketplace";
    /// <summary>A loose file or folder in an <c>extensions</c> folder.</summary>
    public const string File = "file";
    /// <summary>A path named by the <c>extensions</c> list of a <c>settings.json</c>.</summary>
    public const string Setting = "setting";
}

/// <summary>The sources <c>omp plugin install</c> takes, as one argument.</summary>
public static class OmpExtensionSources
{
    /// <summary>
    /// Whether a typed source can be passed to omp as one argument: not empty, at most 500 characters, no surrounding blanks, no control
    /// characters, and not an option (omp's plugin parser drops any word that starts with '-').
    /// </summary>
    public static bool Valid(string source) => AgentArgument.Valid(source, 500, allowInnerBlanks: true);
}

/// <summary>What a change of the Capabilities tab does.</summary>
public static class OmpExtensionActions
{
    /// <summary><c>omp plugin install &lt;source&gt;</c>; the target is the source the user typed.</summary>
    public const string Install = "install";
    /// <summary><c>omp plugin uninstall &lt;id&gt;</c>.</summary>
    public const string Uninstall = "uninstall";
    /// <summary><c>omp plugin enable &lt;id&gt;</c>.</summary>
    public const string Enable = "enable";
    /// <summary><c>omp plugin disable &lt;id&gt;</c>.</summary>
    public const string Disable = "disable";
    /// <summary>Deletes a loose extension file, or only the link when it is one; the target is the row's id (its path).</summary>
    public const string Delete = "delete";
}

/// <summary>
/// One extension omp would load for the workspace. <paramref name="Id"/> is what the host acts on: the plugin name or
/// marketplace id omp's CLI takes, or the path of a loose file.
/// </summary>
/// <param name="Scope">"user" (the profile) or "project" (the workspace).</param>
public sealed record OmpExtensionItem(string Id, string Kind, string Scope, string Name, string Path)
{
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>False when omp's own records turn it off (the plugin lock file, the project's overrides or the marketplace registry).</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Whether omp can turn it on or off with <c>omp plugin enable|disable</c>.</summary>
    public bool CanToggle { get; init; }
    /// <summary>Whether the tab offers to remove it: uninstall for a plugin, delete for a loose file or link.</summary>
    public bool CanRemove { get; init; }
    /// <summary>The row is a symbolic link (a linked local plugin folder or a linked extension); removing it removes the link only.</summary>
    public bool Linked { get; init; }
    /// <summary>A project plugin of the same name wins over this one.</summary>
    public bool Shadowed { get; init; }
}

/// <summary>
/// What the Capabilities tab shows: the extensions omp would load in the workspace, read from files on the host (no omp process runs),
/// and the profile every change acts on. <paramref name="Profile"/> is the profile name, empty for omp's default profile.
/// </summary>
public sealed record OmpExtensionsSnapshot(string Profile, string PluginsDirectory, string UserExtensionsDirectory, string ProjectExtensionsDirectory, IReadOnlyList<OmpExtensionItem> Items)
{
    /// <summary>Why changes cannot run now (omp is not downloaded or not installed); empty when they can.</summary>
    public string Blocked { get; init; } = "";
    /// <summary>Whether a change is running on the host now.</summary>
    public bool Busy { get; init; }
}

/// <summary>A change of the Capabilities tab. <paramref name="Profile"/> is the profile the tab showed; the host refuses the change when launches now use another.</summary>
public sealed record OmpExtensionChangeParams(string WorkspaceId, string Action, string Target, string Profile);

/// <summary>Whether the change succeeded and the last lines omp printed, with the extensions read again afterwards.</summary>
public sealed record OmpExtensionChangeResult(bool Ok, string Output)
{
    public OmpExtensionsSnapshot? Snapshot { get; init; }
}

/// <summary>Where the omp that tereditor starts comes from.</summary>
public static class OmpSources
{
    /// <summary>The <c>omp</c> command from the settings, found on PATH by default.</summary>
    public const string System = "system";
    /// <summary>The pinned omp that tereditor downloads and runs on Bun (Runtimes for tooling).</summary>
    public const string Managed = "managed";

    /// <summary>
    /// The source a launch uses. A choice the user made stands; none (<c>""</c>) is managed while Bun is there or can be downloaded, and the system
    /// command otherwise.
    /// </summary>
    public static string Effective(string chosen, bool bunAvailable) => chosen switch
    {
        Managed => Managed,
        System => System,
        _ => bunAvailable ? Managed : System
    };
}

public sealed record OmpSettings
{
    /// <summary>The executable the system source runs; the installation on PATH by default.</summary>
    public string Command { get; set; } = "omp";
    /// <summary>
    /// <see cref="OmpSources.Managed"/> runs the pinned omp tereditor downloads on Bun, <see cref="OmpSources.System"/> runs <see cref="Command"/>.
    /// Blank (the default) is the managed one while Bun from Runtimes for tooling is available, the system command otherwise.
    /// </summary>
    public string Source { get; set; } = "";
    /// <summary><c>--model</c>: a model id, <c>provider/model</c> or <c>@role</c>; blank uses omp's default.</summary>
    public string Model { get; set; } = "";
    /// <summary><c>--approval-mode</c>: <c>always-ask</c>, <c>always-ask-cached</c>, <c>write</c> or <c>yolo</c>; blank uses omp's configuration.</summary>
    public string ApprovalMode { get; set; } = "";
    /// <summary><c>--advisor</c>.</summary>
    public bool Advisor { get; init; }
    /// <summary>Launch with tereditor's profile, whose MCP file names tereditor's server.</summary>
    public bool Mcp { get; set; } = true;
    /// <summary>Keep omp's own language servers; off passes <c>--no-lsp</c> so sessions use tereditor's.</summary>
    public bool OwnCodeIntelligence { get; init; }
}

public static class OmpContract
{
    /// <summary>The wire version; 4 added the shared chat contract's session list, which the launcher's Resume reads.</summary>
    public const int WireVersion = 7;

    public static readonly PluginMethod<OmpNoParams, OmpStatus> Status = new("status");
    public static readonly PluginMethod<OmpWorkspaceParams, OmpContextSnapshot> Context = new("context");
    public static readonly PluginMethod<OmpCreateParams, OmpContextSnapshot> CreateContextFile = new("createContextFile");
    /// <summary>Pipes <c>omp auth export</c> (default profile) into <c>omp --profile tereditor auth import -</c> on the host.</summary>
    public static readonly PluginMethod<OmpNoParams, OmpSignInResult> ImportSignIn = new("importSignIn");

    /// <summary>Downloads the pinned omp now and answers when it is done, failed or canceled. One download runs at a time.</summary>
    public static readonly PluginMethod<OmpNoParams, OmpStatus> Install = new("install");

    /// <summary>Cancels the running download.</summary>
    public static readonly PluginMethod<OmpNoParams, OmpStatus> CancelInstall = new("cancelInstall");

    /// <summary>Deletes the downloaded omp.</summary>
    public static readonly PluginMethod<OmpNoParams, OmpStatus> Remove = new("remove");

    /// <summary>The extensions omp would load in the workspace and the profile changes act on, read from files on the host.</summary>
    public static readonly PluginMethod<OmpWorkspaceParams, OmpExtensionsSnapshot> Extensions = new("extensions");

    /// <summary>Installs, uninstalls, enables or disables a plugin with omp, or deletes a loose extension file. One change runs at a time.</summary>
    public static readonly PluginMethod<OmpExtensionChangeParams, OmpExtensionChangeResult> ChangeExtension = new("changeExtension");

    /// <summary>Stops the running change.</summary>
    public static readonly PluginMethod<OmpNoParams, OmpNoParams> CancelExtensionChange = new("cancelExtensionChange");

    public static readonly PluginContract Contract = PluginContract.Create<OmpSettings>(OmpManifest.Id, WireVersion,
        [Status, Context, CreateContextFile, ImportSignIn, Install, CancelInstall, Remove, Extensions, ChangeExtension, CancelExtensionChange,
            AgentIdeContract.Reply, AgentIdeContract.Context, ChatContract.Sessions, AgentToolsContract.Tools, .. AgentSkillsContract.Methods],
        [AgentIdeContract.Request, AgentIdeContract.Changed, AgentToolsContract.Changed, AgentSkillsContract.Progress], OmpJson.Default, ChatContract.Json, AgentToolsContract.Json, AgentSkillsContract.Json, AgentIdeContract.Json);
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<OmpContextScope>), typeof(PluginJson.EnumConverter<OmpContextTarget>)])]
[JsonSerializable(typeof(OmpSettings))]
[JsonSerializable(typeof(OmpNoParams))]
[JsonSerializable(typeof(OmpStatus))]
[JsonSerializable(typeof(OmpWorkspaceParams))]
[JsonSerializable(typeof(OmpContextSnapshot))]
[JsonSerializable(typeof(OmpCreateParams))]
[JsonSerializable(typeof(OmpSignInResult))]
[JsonSerializable(typeof(OmpExtensionsSnapshot))]
[JsonSerializable(typeof(OmpExtensionChangeParams))]
[JsonSerializable(typeof(OmpExtensionChangeResult))]
internal sealed partial class OmpJson : JsonSerializerContext;