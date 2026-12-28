using System.Security.Cryptography;
using System.Text;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>A folder an approval writes, with what the review showed: the hash of every file, new and old.</summary>
internal sealed record PlannedSkill(FoundSkill Skill, AgentSkillTarget Target, IReadOnlyDictionary<string, string> New, SkillOnDisk Old);

/// <summary>What is at a skill's place now.</summary>
/// <param name="Link">Where it leads when it is a link; its files are then not looked at, since only the link is replaced.</param>
/// <param name="Files">Each file by its path in the folder, with its size and hash. A link in it has its target for a hash.</param>
internal sealed record SkillOnDisk(bool Exists, string? Link, IReadOnlyDictionary<string, (long Bytes, string Hash)> Files);

/// <summary>Works out what adding skills writes, and writes it.</summary>
internal static class SkillPlan
{
    // A replaced skill is read whole for the review, so it is bounded too.
    private const int MaxOldFiles = 5000;
    private const long MaxOldBytes = 200 << 20;

    /// <summary>
    /// Chooses one folder per agent in the scope. An agent that also reads the folder of another chosen agent gets no second copy: it would load the
    /// skill twice, and Pi warns about that.
    /// </summary>
    public static IReadOnlyList<(string Folder, IReadOnlyList<string> Agents, IReadOnlyList<string> Others)> Folders(IReadOnlyList<AgentSkillFolder> all, IReadOnlyList<string> agents, string scope)
    {
        var folders = all.Where(folder => folder.Scope == scope).Select(folder => folder with { Path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Path)) }).ToArray();
        var own = agents.Distinct().Select(agent => folders.FirstOrDefault(folder => folder.Own && folder.AgentId == agent)).OfType<AgentSkillFolder>().ToArray();
        bool Reads(AgentSkillFolder folder, string path) => folders.Any(other => other.AgentId == folder.AgentId && other.Path == path);
        var kept = own.Where(folder => !own.Any(other => other.Path != folder.Path && Reads(folder, other.Path))).Select(folder => folder.Path).ToHashSet();
        foreach (var folder in own)
            if (!kept.Any(path => Reads(folder, path))) kept.Add(folder.Path);
        return
        [
            .. own.Select(folder => folder.Path).Where(kept.Contains).Distinct().Select(path =>
                (path,
                    (IReadOnlyList<string>)[.. own.Where(folder => Reads(folder, path)).Select(folder => folder.Agent).Distinct()],
                    (IReadOnlyList<string>)[.. folders.Where(folder => folder.Path == path && !agents.Contains(folder.AgentId)).Select(folder => folder.Agent).Distinct()]))
        ];
    }

    public static async Task<(AgentSkillPlan Plan, IReadOnlyList<PlannedSkill> Skills)> MakeAsync(ISkillTree tree, IReadOnlyList<FoundSkill> skills, IReadOnlyList<AgentSkillFolder> all, IReadOnlyList<string> agents,
        string scope, string root, CancellationToken cancellationToken)
    {
        var folders = Folders(all, agents, scope);
        var planned = new List<PlannedSkill>();
        foreach (var skill in skills)
        {
            var contents = await tree.ReadAsync([.. skill.Files.Select(file => file.Entry)], cancellationToken);
            var hashes = skill.Files.ToDictionary(file => file.Path, file => Hash(contents[file.Entry.Path]), StringComparer.Ordinal);
            var about = About(skill, contents);
            foreach (var (folder, names, others) in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(folder, skill.Name);
                var old = Look(path);
                var warnings = new List<string>();
                if (scope == AgentSkillFolder.Project && LeadsOutside(folder, root) is { } outside) warnings.Add($"The project's skills folder is a link. The files go to {outside}.");
                if (old.Link is not null) warnings.Add($"There is a link here now, to {old.Link}. Only the link is replaced. What it leads to stays.");
                if (others.Count > 0) warnings.Add($"{string.Join(", ", others)} {(others.Count == 1 ? "reads" : "read")} this folder too.");
                warnings.AddRange(about);
                AgentSkillFileChange[] files =
                [
                    .. skill.Files.Select(file => new AgentSkillFileChange(file.Path, !old.Files.TryGetValue(file.Path, out var was) ? AgentSkillFileChange.Added
                        : was.Hash == hashes[file.Path] ? AgentSkillFileChange.Same : AgentSkillFileChange.Changed, file.Bytes, file.Entry.Program)),
                    .. old.Files.Where(file => !hashes.ContainsKey(file.Key)).OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => new AgentSkillFileChange(file.Key, AgentSkillFileChange.Removed, file.Value.Bytes, false))
                ];
                planned.Add(new(skill, new(skill.Name, path, names, old.Exists, files, warnings), hashes, old));
            }
        }
        return (new(HashOf(planned), [.. planned.Select(skill => skill.Target)]), planned);
    }

    // What the reader should look at before approving, whichever folder it goes to.
    private static List<string> About(FoundSkill skill, IReadOnlyDictionary<string, byte[]> contents)
    {
        var warnings = new List<string>(skill.LeftOut);
        var programs = skill.Files.Count(file => file.Entry.Program);
        if (programs > 0) warnings.Add(programs == 1 ? "One file is a program the agent can run." : $"{programs} files are programs the agent can run.");
        foreach (var file in skill.Files)
        {
            var content = contents[file.Entry.Path];
            if (SkillText.IsLfsPointer(content)) warnings.Add($"{file.Path} is only a pointer to a large file. The large file is not downloaded.");
            else if (SkillText.Decode(content) is { } text && SkillText.HidesText(text)) warnings.Add($"{file.Path} has characters you cannot see. The review writes them out.");
        }
        return warnings;
    }

    /// <summary>Where a project's skills folder really is when a link on the way leads out of the project; null when it stays inside.</summary>
    private static string? LeadsOutside(string folder, string root)
    {
        var relative = Path.GetRelativePath(root, folder);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)) return folder;
        var (at, parts) = (root, relative.Split(Path.DirectorySeparatorChar));
        for (var index = 0; index < parts.Length; index++)
        {
            at = Path.Combine(at, parts[index]);
            if (new DirectoryInfo(at).LinkTarget is null) continue;
            var real = Directory.ResolveLinkTarget(at, returnFinalTarget: true)?.FullName ?? at;
            var inside = Path.GetRelativePath(root, real);
            if (inside == ".." || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(inside)) return Path.Combine([real, .. parts[(index + 1)..]]);
        }
        return null;
    }

    private static SkillOnDisk Look(string path)
    {
        var none = new Dictionary<string, (long, string)>();
        if (new DirectoryInfo(path).LinkTarget is { } link) return new(true, link, none);
        if (File.Exists(path)) throw new InvalidOperationException($"There is a file at {path}, not a folder. Move it away first.");
        if (!Directory.Exists(path)) return new(false, null, none);
        var (files, pending, total) = (new Dictionary<string, (long, string)>(StringComparer.Ordinal), new Stack<(DirectoryInfo, string)>([(new DirectoryInfo(path), "")]), 0L);
        while (pending.TryPop(out var next))
            foreach (var child in next.Item1.EnumerateFileSystemInfos())
            {
                var name = next.Item2 + child.Name;
                if (child.LinkTarget is { } target) files[name] = (0, "link " + target);
                else if (child is DirectoryInfo directory) pending.Push((directory, name + "/"));
                else if (child is FileInfo file)
                {
                    if (files.Count >= MaxOldFiles || (total += file.Length) > MaxOldBytes) throw new InvalidOperationException($"The folder {path} is too large to replace. Move it away first.");
                    using var stream = file.Length == 0 ? Stream.Null : file.OpenRead();
                    files[name] = (file.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
                }
            }
        return new(true, null, files);
    }

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    // Every value is written with its length, so no two plans can read the same.
    private static string HashOf(IReadOnlyList<PlannedSkill> skills)
    {
        var text = new StringBuilder();
        void Add(string value) => text.Append(value.Length).Append(':').Append(value);
        foreach (var skill in skills)
        {
            Add(skill.Target.Path);
            foreach (var file in skill.Skill.Files) { Add(file.Path); Add(skill.New[file.Path]); Add(file.Entry.Program ? "program" : "file"); }
            Add(skill.Old.Exists ? "there" : "new");
            Add(skill.Old.Link ?? "");
            foreach (var (name, (_, hash)) in skill.Old.Files.OrderBy(file => file.Key, StringComparer.Ordinal)) { Add(name); Add(hash); }
            foreach (var warning in skill.Target.Warnings) Add(warning);
        }
        return Hash(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>
    /// Writes an approved plan. Every skill is first written beside its place under another name, and only when all are there does each one move in with a
    /// rename, so an agent never sees half a skill. A failure puts back what was there.
    /// </summary>
    public static async Task WriteAsync(ISkillTree tree, IReadOnlyList<PlannedSkill> skills, Action<string> warn, CancellationToken cancellationToken)
    {
        var mark = Guid.NewGuid().ToString("N")[..8];
        var staged = new List<(string New, string Old, string Path)>();
        var moved = new List<(string New, string Old, string Path)>();
        try
        {
            foreach (var skill in skills)
            {
                var folder = Path.GetDirectoryName(skill.Target.Path)!;
                Directory.CreateDirectory(folder);
                var step = (New: Path.Combine(folder, $".{skill.Skill.Name}.new-{mark}"), Old: Path.Combine(folder, $".{skill.Skill.Name}.old-{mark}"), skill.Target.Path);
                staged.Add(step);
                var contents = await tree.ReadAsync([.. skill.Skill.Files.Select(file => file.Entry)], cancellationToken);
                foreach (var file in skill.Skill.Files)
                {
                    var content = contents[file.Entry.Path];
                    if (Hash(content) != skill.New[file.Path]) throw Changed();
                    var path = Path.GetFullPath(Path.Combine(step.New, file.Path));
                    if (!path.StartsWith(step.New + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException($"{file.Path} leaves the skill's folder.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
                    if (!OperatingSystem.IsWindows())
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                            | (file.Entry.Program ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0);
                    await using var stream = new FileStream(path, options);
                    await stream.WriteAsync(content, cancellationToken);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var step in staged)
            {
                moved.Add(step);
                if (Exists(step.Path)) Directory.Move(step.Path, step.Old);
                Directory.Move(step.New, step.Path);
            }
        }
        catch
        {
            foreach (var step in Enumerable.Reverse(moved))
            {
                try
                {
                    if (Exists(step.Old))
                    {
                        if (Exists(step.Path)) Directory.Move(step.Path, step.New);
                        Directory.Move(step.Old, step.Path);
                    }
                    // Nothing was there before: what is there now is the new skill, when its move got that far.
                    else if (!Exists(step.New) && Exists(step.Path)) Directory.Move(step.Path, step.New);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warn($"could not put back {step.Path}: {error.Message}"); }
            }
            foreach (var step in staged) Remove(step.New, warn);
            throw;
        }
        foreach (var step in staged) Remove(step.Old, warn);
    }

    public static InvalidOperationException Changed() => new("The files changed since you looked at them. Review them again.");

    // A link counts, also one that leads nowhere.
    private static bool Exists(string path) => new DirectoryInfo(path) is { } info && (info.Exists || info.LinkTarget is not null) || File.Exists(path);

    /// <summary>Deletes a folder, or a link without what it leads to.</summary>
    public static void Remove(string path, Action<string> warn)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            if (folder.LinkTarget is not null) { folder.Delete(); return; }
            if (!folder.Exists) return;
            // Windows does not delete a file marked read-only, and git marks its objects so.
            if (OperatingSystem.IsWindows())
                foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })) file.Attributes = FileAttributes.Normal;
            folder.Delete(recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warn($"could not delete {path}: {error.Message}"); }
    }
}