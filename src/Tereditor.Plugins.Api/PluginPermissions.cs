namespace Tereditor.Plugins.Api;

/// <summary>
/// What an external plugin may ask for in its manifest (<see cref="PluginManifest.Permissions"/>), and how each reads to the user.
/// A plugin that asks for nothing can read its own folder and keep files in its own storage, and nothing else: the operating
/// system's sandbox around its process enforces that, and the host checks each call the plugin makes. The user agrees to the list
/// when they turn the plugin on, and again only when it grows. Builtin plugins ask for nothing.
/// </summary>
public static class PluginPermissions
{
    /// <summary>Read the files of the open projects and their workspaces.</summary>
    public const string ProjectsRead = "projects.read";

    /// <summary>Change those files; it includes <see cref="ProjectsRead"/>.</summary>
    public const string ProjectsWrite = "projects.write";

    /// <summary>Connect to other computers and to services on this one.</summary>
    public const string Network = "network";

    /// <summary>Start programs, which run in the same sandbox as the plugin.</summary>
    public const string Programs = "programs";

    /// <summary>Give tools to the agents the user runs.</summary>
    public const string Agents = "agents";

    /// <summary>Every permission, in the order the user reads them.</summary>
    public static IReadOnlyList<string> All { get; } = [ProjectsRead, ProjectsWrite, Network, Programs, Agents];

    /// <summary>What the permission allows, as one sentence the user agrees to.</summary>
    /// <param name="permission">The permission, as the manifest names it.</param>
    public static string Describe(string permission) => permission switch
    {
        ProjectsRead => "Read all files in your open projects, including any passwords or keys in them.",
        ProjectsWrite => "Read, change and delete files in your open projects. That includes code that you run later.",
        Network => "Use the network, including services on this computer.",
        Programs => "Start programs installed on this computer. They get the same limits as the plugin.",
        Agents => "Give tools to your agents. An agent reads what the plugin says and answers.",
        _ => permission,
    };

    /// <summary><paramref name="permissions"/> once each and in order, without what another one of them includes.</summary>
    /// <param name="permissions">Permissions as a manifest or a grant lists them. A name nobody knows is left out.</param>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> permissions)
    {
        var asked = permissions.ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(asked.Contains).Where(permission => permission != ProjectsRead || !asked.Contains(ProjectsWrite))];
    }

    /// <summary>Whether <paramref name="granted"/> allows <paramref name="permission"/>.</summary>
    /// <param name="granted">The permissions the user agreed to.</param>
    /// <param name="permission">The permission needed.</param>
    public static bool Allows(IReadOnlyCollection<string> granted, string permission) =>
        granted.Contains(permission) || permission == ProjectsRead && granted.Contains(ProjectsWrite);

    /// <summary>
    /// The manifest permission that covers a member of the plugin API marked with <see cref="PluginPermissionAttribute"/>, or null
    /// when an external plugin cannot get it.
    /// </summary>
    /// <param name="member">The attribute's name, such as <c>files.read</c>.</param>
    public static string? Covering(string member) => member switch
    {
        "files.read" => ProjectsRead,
        "files.write" => ProjectsWrite,
        "process" => Programs,
        "agent.instructions" => Agents,
        _ => null,
    };
}