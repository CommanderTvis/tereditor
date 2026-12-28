using Tereditor.Plugins.Agent.Host.Skills;

namespace Tereditor.Plugins.ClaudeCode.Host.ClaudeConfig;

/// <summary>
/// Deletes a skill folder, a command file or a subagent file from the user's or the project's <c>.claude</c> folder. The
/// path must be one of those entries: a plugin's, a managed or a bundled one is refused with where it comes from. A link
/// is removed as a link and what it points to stays. Inside a skill folder a link is removed, never followed, so nothing
/// outside the skill is touched.
/// </summary>
internal static class ClaudeEntryDelete
{
    private static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static string Trimmed(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsInside(string path, string folder) => Trimmed(path).StartsWith(Trimmed(folder) + Path.DirectorySeparatorChar, PathComparison);

    private static string Noun(ClaudeEntryKind kind) => kind switch { ClaudeEntryKind.Skill => "skill", ClaudeEntryKind.Command => "command", _ => "subagent" };

    private static IReadOnlyList<ScopedPath> Homes(string root, ClaudeEntryKind kind) => kind switch
    {
        ClaudeEntryKind.Skill => ClaudePaths.SkillDirectories(root),
        ClaudeEntryKind.Command => ClaudePaths.CommandDirectories(root),
        _ => ClaudePaths.AgentDirectories(root)
    };

    /// <summary>What deleting <paramref name="path"/> would remove, or why it cannot; reads the disk, writes nothing.</summary>
    public static EntryDeleteInfo Plan(string root, ClaudeEntryKind kind, string path)
    {
        EntryDeleteInfo Refuse(string problem) => new(path, false, 0, problem);
        if (path.Length == 0 || !Path.IsPathRooted(path) || path.Contains('\0', StringComparison.Ordinal)) return Refuse("That is not a path on this host.");
        var full = Trimmed(path);
        var home = Homes(root, kind).FirstOrDefault(entry => IsInside(full, entry.Path));
        if (home is null)
            return Refuse($"Only your own and the project's {Noun(kind)}s can be deleted here. This one comes from a plugin, managed settings or Claude Code itself.");
        var parent = Path.GetDirectoryName(full)!;
        // A skill and a subagent sit right in their folder; a command may be in a subfolder (its name then has a ":").
        if (kind != ClaudeEntryKind.Command && !string.Equals(Trimmed(parent), Trimmed(home.Path), PathComparison))
            return Refuse($"That is not a {Noun(kind)} of {home.Path}.");
        if (kind != ClaudeEntryKind.Skill && !full.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return Refuse($"A {Noun(kind)} is a .md file.");
        // A folder link between the commands folder and the file would lead the delete somewhere else.
        for (var folder = parent; IsInside(folder, home.Path); folder = Path.GetDirectoryName(folder)!)
            if (new DirectoryInfo(folder).LinkTarget is not null) return Refuse($"{folder} is a link, so the {Noun(kind)} is not inside {home.Path}.");
        FileSystemInfo entry = kind == ClaudeEntryKind.Skill ? new DirectoryInfo(full) : new FileInfo(full);
        if (entry.LinkTarget is { } target) return new(full, true, 0, null) { LinkTarget = target };
        if (!entry.Exists) return Refuse($"{full} no longer exists.");
        return new(full, false, entry is DirectoryInfo folderEntry ? Count(folderEntry) : 1, null);
    }

    // Files and links count; a link is never followed.
    private static int Count(DirectoryInfo folder)
    {
        var count = 0;
        foreach (var child in folder.EnumerateFileSystemInfos())
            count += child is DirectoryInfo directory && child.LinkTarget is null ? Count(directory) : 1;
        return count;
    }

    /// <summary>Deletes what <see cref="Plan"/> describes, planning again first so a path that changed since is checked anew.</summary>
    public static EntryDeleteInfo Run(string root, ClaudeEntryKind kind, string path)
    {
        var plan = Plan(root, kind, path);
        if (plan.Problem is { } problem) throw new InvalidOperationException(problem);
        if (plan.Link || kind != ClaudeEntryKind.Skill) RemoveEntry(new FileInfo(plan.Path).LinkTarget is not null || File.Exists(plan.Path) ? new FileInfo(plan.Path) : new DirectoryInfo(plan.Path));
        else RemoveTree(new DirectoryInfo(plan.Path));
        if (kind == ClaudeEntryKind.Skill)
        {
            // The skill is gone either way; a record that stays only matters to another skill of the same name here.
            try { SkillSources.Forget(plan.Path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return plan;
    }

    // A link goes as a link (a directory link through Directory.Delete without recursion, which removes the link only).
    private static void RemoveEntry(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null && (entry is DirectoryInfo || Directory.Exists(entry.FullName))) Directory.Delete(entry.FullName, false);
        else entry.Delete();
    }

    private static void RemoveTree(DirectoryInfo folder)
    {
        foreach (var child in folder.EnumerateFileSystemInfos())
        {
            if (child.LinkTarget is not null) RemoveEntry(child);
            else if (child is DirectoryInfo directory) RemoveTree(directory);
            else
            {
                child.Attributes &= ~FileAttributes.ReadOnly;
                child.Delete();
            }
        }
        folder.Delete(false);
    }
}