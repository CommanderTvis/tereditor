using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tereditor.Plugins.Api;

/// <summary>A folder an agent loads skills from: every folder in it with a <c>SKILL.md</c> is one skill.</summary>
/// <param name="AgentId">The id of the agent's plugin.</param>
/// <param name="Agent">The agent's name, as the user reads it.</param>
/// <param name="Scope"><see cref="User"/> or <see cref="Project"/>.</param>
/// <param name="Path">The folder's absolute path on the host. It may not exist yet.</param>
public sealed record AgentSkillFolder(string AgentId, string Agent, string Scope, string Path)
{
    /// <summary>The scope of a folder every project of the user shares.</summary>
    public const string User = "user";

    /// <summary>The scope of a folder inside the project.</summary>
    public const string Project = "project";

    /// <summary>Whether tereditor adds skills for this agent here. False for a folder the agent only reads as well, such as another agent's.</summary>
    public bool Own { get; init; } = true;
}

/// <summary>Names a workspace, and an agent where the answer is about one.</summary>
/// <param name="WorkspaceId">The workspace.</param>
/// <param name="AgentId">The agent's plugin id; empty for all agents.</param>
public sealed record AgentSkillQuery(string WorkspaceId, string AgentId = "");

/// <summary>The folders tereditor can add skills to in a workspace.</summary>
/// <param name="Folders">The folders of every agent whose plugin is on.</param>
public sealed record AgentSkillFolderList(IReadOnlyList<AgentSkillFolder> Folders);

/// <summary>Downloads a repository, or reads a folder, to see which skills it holds. Nothing from it runs and nothing is installed.</summary>
/// <param name="WorkspaceId">The workspace; a relative folder starts from its root.</param>
/// <param name="Id">A name the caller makes up (a GUID without dashes) for the later requests about this download.</param>
/// <param name="Source">What the user typed: owner/repo, a repository address, the address of a folder in one, or a local folder.</param>
public sealed record AgentSkillFetch(string WorkspaceId, string Id, string Source);

/// <summary>How a download is going.</summary>
/// <param name="Id">The download.</param>
/// <param name="Text">A few words for the user.</param>
public sealed record AgentSkillProgress(string Id, string Text);

/// <summary>One skill a download holds.</summary>
/// <param name="Folder">Its folder in the repository, with forward slashes; empty for the repository itself.</param>
/// <param name="Name">The folder name it is installed under.</param>
/// <param name="Description">What its <c>SKILL.md</c> says it is for.</param>
/// <param name="Files">How many files it has.</param>
/// <param name="Bytes">Their size.</param>
/// <param name="Problem">Why it cannot be added; empty when it can.</param>
public sealed record AgentSkillFound(string Folder, string Name, string Description, int Files, long Bytes, string Problem = "");

/// <summary>What a download holds.</summary>
/// <param name="Source">The repository or folder, in the short form the user reads.</param>
/// <param name="Commit">The commit that was read; empty for a local folder.</param>
/// <param name="Skills">The skills found.</param>
/// <param name="Notes">Sentences about what was left out.</param>
public sealed record AgentSkillFetched(string Source, string Commit, IReadOnlyList<AgentSkillFound> Skills, IReadOnlyList<string> Notes);

/// <summary>The skills of a download the user chose, and where they go.</summary>
/// <param name="WorkspaceId">The workspace.</param>
/// <param name="Id">The download.</param>
/// <param name="Skills">The <see cref="AgentSkillFound.Folder"/> of each chosen skill.</param>
/// <param name="Agents">The plugin ids of the chosen agents.</param>
/// <param name="Scope"><see cref="AgentSkillFolder.User"/> or <see cref="AgentSkillFolder.Project"/>.</param>
public sealed record AgentSkillChoice(string WorkspaceId, string Id, IReadOnlyList<string> Skills, IReadOnlyList<string> Agents, string Scope);

/// <summary>One file of a skill in the review.</summary>
/// <param name="Path">Its path in the skill's folder, with forward slashes.</param>
/// <param name="Change">One of <see cref="Added"/>, <see cref="Changed"/>, <see cref="Same"/> and <see cref="Removed"/>.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Program">Whether it is marked as a program that can be run.</param>
public sealed record AgentSkillFileChange(string Path, string Change, long Bytes, bool Program)
{
    /// <summary>The file is new.</summary>
    public const string Added = "added";

    /// <summary>The file replaces one with other content.</summary>
    public const string Changed = "changed";

    /// <summary>The file is there already with the same content.</summary>
    public const string Same = "same";

    /// <summary>The file is in the skill that is replaced and not in the new one.</summary>
    public const string Removed = "removed";
}

/// <summary>One folder an approval would write.</summary>
/// <param name="Skill">The skill's name.</param>
/// <param name="Path">The folder.</param>
/// <param name="Agents">The names of the chosen agents that load it.</param>
/// <param name="Exists">Whether something is there already, which is then replaced as a whole.</param>
/// <param name="Files">Every file that is written or removed.</param>
/// <param name="Warnings">What the user should know before approving.</param>
public sealed record AgentSkillTarget(string Skill, string Path, IReadOnlyList<string> Agents, bool Exists, IReadOnlyList<AgentSkillFileChange> Files, IReadOnlyList<string> Warnings);

/// <summary>Everything an approval would write.</summary>
/// <param name="Hash">Names exactly this plan: the new files and what is on the disk now.</param>
/// <param name="Targets">The folders.</param>
public sealed record AgentSkillPlan(string Hash, IReadOnlyList<AgentSkillTarget> Targets);

/// <summary>Asks for the text of one file of the plan the user is reading.</summary>
/// <param name="Id">The download.</param>
/// <param name="Hash">The plan.</param>
/// <param name="Target">The target's folder.</param>
/// <param name="Path">The file's path in it.</param>
public sealed record AgentSkillFileQuery(string Id, string Hash, string Target, string Path);

/// <summary>One line of a file in the review.</summary>
/// <param name="Kind"><c>+</c> for a line that is written, <c>-</c> for one that goes, a blank for one that stays, <c>~</c> for lines left out.</param>
/// <param name="Text">The line.</param>
public sealed record AgentSkillLine(string Kind, string Text);

/// <summary>A file as the review shows it.</summary>
/// <param name="Lines">Its lines, as a change against what is there.</param>
/// <param name="Note">A sentence instead of or about the text, such as that it is not text; empty for none.</param>
public sealed record AgentSkillFileText(IReadOnlyList<AgentSkillLine> Lines, string Note = "");

/// <summary>Writes the plan the user approved.</summary>
/// <param name="Choice">The same choice the plan was made for.</param>
/// <param name="Hash">The plan's hash. When the files or the disk changed since, nothing is written.</param>
/// <param name="Replace">Whether the user agreed to replace skills that are there already.</param>
public sealed record AgentSkillApply(AgentSkillChoice Choice, string Hash, bool Replace);

/// <summary>The skill folders that were written.</summary>
/// <param name="Folders">Their paths.</param>
public sealed record AgentSkillApplied(IReadOnlyList<string> Folders);

/// <summary>Names a download that is stopped and deleted.</summary>
/// <param name="Id">The download.</param>
public sealed record AgentSkillDiscard(string Id);

/// <summary>A skill an agent has.</summary>
/// <param name="Name">The skill's folder name.</param>
/// <param name="Description">What it is for.</param>
/// <param name="Path">Its <c>SKILL.md</c>.</param>
/// <param name="Scope">The scope of the folder it is in.</param>
/// <param name="From">Where tereditor got it from, in words; empty when it did not add it.</param>
public sealed record AgentSkillInstalled(string Name, string Description, string Path, string Scope, string From);

/// <summary>The skills an agent has.</summary>
/// <param name="Skills">The skills, by folder.</param>
public sealed record AgentSkillInstalledList(IReadOnlyList<AgentSkillInstalled> Skills);

/// <summary>
/// The methods every agent plugin serves so its Capabilities tab can add skills from a repository. The user reads every file before
/// <see cref="Apply"/> writes one, and any agent's pane can add a skill for every agent. A contract merges the methods, <see cref="Progress"/>
/// and <see cref="Json"/> into its own.
/// </summary>
public static class AgentSkillsContract
{
    /// <summary>Lists the folders skills can go to.</summary>
    public static readonly PluginMethod<AgentSkillQuery, AgentSkillFolderList> Folders = new("skillFolders");

    /// <summary>Lists the skills one agent has.</summary>
    public static readonly PluginMethod<AgentSkillQuery, AgentSkillInstalledList> Installed = new("skillsInstalled");

    /// <summary>Downloads a source into a temporary folder and lists its skills.</summary>
    public static readonly PluginMethod<AgentSkillFetch, AgentSkillFetched> Fetch = new("skillFetch");

    /// <summary>Says what adding the chosen skills would write.</summary>
    public static readonly PluginMethod<AgentSkillChoice, AgentSkillPlan> Plan = new("skillPlan");

    /// <summary>Reads one file of a plan.</summary>
    public static readonly PluginMethod<AgentSkillFileQuery, AgentSkillFileText> File = new("skillFile");

    /// <summary>Writes an approved plan.</summary>
    public static readonly PluginMethod<AgentSkillApply, AgentSkillApplied> Apply = new("skillApply");

    /// <summary>Stops a download, if it runs, and deletes its temporary files.</summary>
    public static readonly PluginMethod<AgentSkillDiscard, AgentSkillDiscard> Discard = new("skillDiscard");

    /// <summary>All of the methods, for a contract to merge.</summary>
    public static readonly IReadOnlyList<PluginMethodSpec> Methods = [Folders, Installed, Fetch, Plan, File, Apply, Discard];

    /// <summary>How a download is going.</summary>
    public static readonly PluginChannel<AgentSkillProgress> Progress = PluginChannel<AgentSkillProgress>.Event("skillProgress");

    /// <summary>The JSON metadata of the types above.</summary>
    public static IJsonTypeInfoResolver Json => AgentSkillsJson.Default;
}

[JsonSerializable(typeof(AgentSkillQuery))]
[JsonSerializable(typeof(AgentSkillFolderList))]
[JsonSerializable(typeof(AgentSkillInstalledList))]
[JsonSerializable(typeof(AgentSkillFetch))]
[JsonSerializable(typeof(AgentSkillFetched))]
[JsonSerializable(typeof(AgentSkillChoice))]
[JsonSerializable(typeof(AgentSkillPlan))]
[JsonSerializable(typeof(AgentSkillFileQuery))]
[JsonSerializable(typeof(AgentSkillFileText))]
[JsonSerializable(typeof(AgentSkillApply))]
[JsonSerializable(typeof(AgentSkillApplied))]
[JsonSerializable(typeof(AgentSkillDiscard))]
[JsonSerializable(typeof(AgentSkillProgress))]
internal sealed partial class AgentSkillsJson : JsonSerializerContext;