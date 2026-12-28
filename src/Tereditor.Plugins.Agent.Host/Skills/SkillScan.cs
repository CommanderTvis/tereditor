using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>One file a skill installs: where it goes in the skill's folder, and where it comes from.</summary>
internal sealed record SkillFile(string Path, SkillEntry Entry, long Bytes);

/// <summary>A skill found in a source.</summary>
/// <param name="Folder">Its folder in the source; empty for the source itself.</param>
/// <param name="Name">The folder name it installs under.</param>
/// <param name="LeftOut">What of its folder is not copied, as sentences.</param>
/// <param name="Problem">Why it cannot be added; empty when it can.</param>
internal sealed record FoundSkill(string Folder, string Name, string Description, IReadOnlyList<SkillFile> Files, IReadOnlyList<string> LeftOut, string Problem);

/// <summary>
/// Finds the skills of a source where the <c>skills</c> CLI looks for them (vercel-labs/skills 1.12, <c>src/skills/discovery.ts</c> and
/// <c>plugin-manifest.ts</c>), so a repository made for it works here. A folder with a <c>SKILL.md</c> is a skill, and what is below it belongs to it.
/// </summary>
internal static class SkillScan
{
    private const long MaxText = 256 << 10;

    private static readonly string[] Skipped = [".git", "node_modules", "__pycache__"];

    // The folders below the starting folder that hold skills, by convention or because an agent reads them.
    private static readonly string[] Containers =
    [
        "skills", "skills/.curated", "skills/.experimental", "skills/.system", ".agents/skills", ".claude/skills", ".codex/skills", ".pi/skills", ".omp/skills",
        ".gemini/skills", ".freehand/skills", ".aider-desk/skills", ".bob/skills", ".codeartsdoer/skills", ".codebuddy/skills", ".codemaker/skills", ".continue/skills",
        ".forge/skills", ".inferencesh/skills", ".jazz/skills", ".kode/skills", ".lingma/skills", ".moxby/skills", ".terramind/skills", ".tinycloud/skills",
        ".trae/skills", ".neovate/skills", ".adal/skills", "data/skills", "agent/skills"
    ];

    public static async Task<(IReadOnlyList<FoundSkill> Skills, IReadOnlyList<string> Notes)> FindAsync(ISkillTree tree, string start, string wanted, SkillLimits limits, CancellationToken cancellationToken)
    {
        start = start.Trim('/');
        var files = tree.Entries.Where(entry => entry.Kind == SkillEntryKind.File && Below(entry.Path, start)).ToArray();
        if (files.Length == 0) throw new InvalidOperationException(start.Length > 0 ? $"There is no folder {start} with files in it." : "There are no files in it.");
        var skills = new Dictionary<string, SkillEntry>(StringComparer.Ordinal);
        foreach (var file in files.Where(file => NameOf(file.Path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)))
            if (!skills.ContainsKey(FolderOf(file.Path)) || NameOf(file.Path) == "SKILL.md") skills[FolderOf(file.Path)] = file;

        var folders = Folders(skills.Keys, start, await ManifestsAsync(tree, files, start, cancellationToken));
        if (folders.Count == 0) folders = Under(skills.Keys, start, 5, [.. Skipped, "dist", "build"]);
        var (found, notes) = await ReadAsync(tree, skills, folders, wanted, limits, cancellationToken);
        // A skill asked for by name may be somewhere the search does not look.
        if (wanted.Length > 0 && found.Count == 0)
            (found, notes) = await ReadAsync(tree, skills, Under(skills.Keys, start, 5, [.. Skipped, "dist", "build"]), wanted, limits, cancellationToken);
        if (found.Count == 0) throw new InvalidOperationException(wanted.Length > 0 ? $"There is no skill {wanted} in it." : "There is no skill in it. A skill is a folder with a SKILL.md file.");
        return (found, notes);
    }

    private static List<string> Folders(IReadOnlyCollection<string> skills, string start, (IReadOnlyList<string> Plugins, IReadOnlyList<string> Paths) manifests)
    {
        if (skills.Contains(start)) return [start];
        var ownDepth = NameOf(start) == "skills" && !skills.Any(folder => Below(folder, Join(start, "skills"))) ? 3 : 1;
        IEnumerable<string> found =
        [
            .. Under(skills, start, ownDepth, Skipped),
            .. Containers.SelectMany(container => Under(skills, Join(start, container), 3, Skipped)),
            .. manifests.Plugins.SelectMany(folder => Under(skills, folder, 1, Skipped)),
            .. manifests.Paths.SelectMany(folder => Under(skills, folder, 3, Skipped))
        ];
        return [.. found.Distinct(StringComparer.Ordinal)];
    }

    // The skills at most this deep below a folder, the folder itself included. A skill hides those inside it.
    private static List<string> Under(IReadOnlyCollection<string> skills, string folder, int depth, string[] skipped)
    {
        var found = new List<string>();
        foreach (var skill in skills.Where(skill => skill == folder || Below(skill, folder)).OrderBy(skill => skill.Count(character => character == '/')).ThenBy(skill => skill, StringComparer.Ordinal))
        {
            var parts = skill == folder ? [] : (folder.Length == 0 ? skill : skill[(folder.Length + 1)..]).Split('/');
            if (parts.Length > depth || parts.Any(skipped.Contains) || found.Any(outer => outer.Length == 0 || Below(skill, outer))) continue;
            found.Add(skill);
        }
        return found;
    }

    /// <summary>The folders a Claude Code plugin manifest or a <c>skills.sh.json</c> names. A path must start with <c>./</c> and stay inside; anything else is ignored.</summary>
    private static async Task<(IReadOnlyList<string> Plugins, IReadOnlyList<string> Paths)> ManifestsAsync(ISkillTree tree, SkillEntry[] files, string start, CancellationToken cancellationToken)
    {
        SkillEntry[] manifests = [.. files.Where(file => file.Path == Join(start, ".claude-plugin/marketplace.json") || file.Path == Join(start, ".claude-plugin/plugin.json") || file.Path == Join(start, "skills.sh.json"))];
        var sizes = await tree.SizesAsync(manifests, cancellationToken);
        var contents = await tree.ReadAsync([.. manifests.Where(file => sizes.TryGetValue(file.Path, out var size) && size <= MaxText)], cancellationToken);
        JsonObject? Read(string path)
        {
            if (!contents.TryGetValue(Join(start, path), out var content)) return null;
            try { return JsonNode.Parse(content, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject; }
            catch (JsonException) { return null; }
        }
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        static string? Inside(string folder, string? path) =>
            path is not null && path.StartsWith("./", StringComparison.Ordinal) && !path.Contains('\\') && path[2..].Trim('/') is var rest && !rest.Split('/').Any(part => part is "." or "..") ? Join(folder, rest) : null;

        var (plugins, paths) = (new List<string>(), new List<string>());
        void Plugin(string folder, JsonNode? skills)
        {
            foreach (var path in (skills as JsonArray ?? []).Select(node => Inside(folder, Text(node))).OfType<string>()) plugins.Add(path);
            plugins.Add(Join(folder, "skills"));
        }
        if (Read(".claude-plugin/marketplace.json") is { } market && Root(market) is { } root)
            foreach (var plugin in (market["plugins"] as JsonArray ?? []).OfType<JsonObject>())
                if ((plugin["source"] is null ? root : Inside(root, Text(plugin["source"]))) is { } folder) Plugin(folder, plugin["skills"]);
        if (Read(".claude-plugin/plugin.json") is { } single) Plugin(start, single["skills"]);
        if (Read("skills.sh.json") is { } listed)
            paths.AddRange((listed["paths"] as JsonArray ?? []).Select(node => Inside(start, Text(node))).OfType<string>());
        return (plugins, paths);

        string? Root(JsonObject market) => (market["metadata"] as JsonObject)?["pluginRoot"] is { } given ? Inside(start, Text(given)) : start;
    }

    private static async Task<(IReadOnlyList<FoundSkill> Skills, IReadOnlyList<string> Notes)> ReadAsync(ISkillTree tree, Dictionary<string, SkillEntry> skills, List<string> folders, string wanted,
        SkillLimits limits, CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        if (folders.Count > limits.Skills)
        {
            notes.Add($"Only the first {limits.Skills} of {folders.Count} skills are shown. Type the address of a folder to see others.");
            folders = folders[..limits.Skills];
        }
        SkillEntry[] headers = [.. folders.Select(folder => skills[folder])];
        var sizes = await tree.SizesAsync(headers, cancellationToken);
        var texts = await tree.ReadAsync([.. headers.Where(file => sizes.TryGetValue(file.Path, out var size) && size <= MaxText)], cancellationToken);
        var members = await FilesAsync(tree, folders, cancellationToken);
        var (found, names, repeated) = (new List<FoundSkill>(), new HashSet<string>(StringComparer.Ordinal), 0);
        foreach (var folder in folders)
        {
            var text = texts.TryGetValue(skills[folder].Path, out var content) ? SkillText.Decode(content) : null;
            var header = text is null ? new("", "", false) : SkillText.Header(text);
            var name = SkillText.Folder(header.Name);
            var asked = wanted.Length > 0 && (header.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) || name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (wanted.Length > 0 ? !asked : header.Internal) continue;
            var problem = text is null ? "Its SKILL.md is too large or is not text."
                : header.Name.Length == 0 || header.Description.Length == 0 ? "Its SKILL.md has no name or no description."
                : name.Length == 0 ? "Its name cannot be a folder name." : "";
            if (problem.Length == 0 && !names.Add(name)) { repeated++; continue; }
            var (own, leftOut, wrong) = Files(members[folder], folder, skills[folder], limits);
            found.Add(new(folder, name.Length > 0 ? name : folder.Length > 0 ? NameOf(folder) : "?", SkillText.Reveal(header.Description), own, leftOut, problem.Length > 0 ? problem : wrong));
        }
        if (repeated > 0) notes.Add(repeated == 1 ? "One skill has the name of another and is left out." : $"{repeated} skills have the name of another and are left out.");
        return (found, notes);
    }

    // Every entry below each skill, with the sizes read in one go.
    private static async Task<Dictionary<string, List<(SkillEntry Entry, long? Bytes)>>> FilesAsync(ISkillTree tree, List<string> folders, CancellationToken cancellationToken)
    {
        var members = folders.ToDictionary(folder => folder, _ => new List<SkillEntry>(), StringComparer.Ordinal);
        foreach (var entry in tree.Entries)
        {
            // All the way up: a manifest may name a skill inside the folder of another, and the outer one is copied whole.
            for (var folder = FolderOf(entry.Path); ; folder = FolderOf(folder))
            {
                if (members.TryGetValue(folder, out var list)) list.Add(entry);
                if (folder.Length == 0) break;
            }
        }
        var sizes = await tree.SizesAsync([.. members.Values.SelectMany(list => list).Where(entry => entry.Kind == SkillEntryKind.File)], cancellationToken);
        return members.ToDictionary(pair => pair.Key, pair => pair.Value.ConvertAll(entry => (entry, sizes.TryGetValue(entry.Path, out var size) ? size : (long?)null)), StringComparer.Ordinal);
    }

    private static (IReadOnlyList<SkillFile> Files, IReadOnlyList<string> LeftOut, string Problem) Files(List<(SkillEntry Entry, long? Bytes)> members, string folder, SkillEntry header, SkillLimits limits)
    {
        var (files, leftOut, spellings, problem, total) = (new List<SkillFile>(), new List<string>(), new Dictionary<string, string>(StringComparer.Ordinal), "", 0L);
        void Refuse(string text) { if (problem.Length == 0) problem = text; }
        foreach (var (entry, bytes) in members)
        {
            var path = entry == header ? "SKILL.md" : folder.Length == 0 ? entry.Path : entry.Path[(folder.Length + 1)..];
            if (path.Split('/').Contains("__pycache__")) continue;
            var shown = SkillText.Reveal(path);
            if (entry.Kind != SkillEntryKind.File)
            {
                leftOut.Add(entry.Kind switch
                {
                    SkillEntryKind.Link => $"{shown} is a link and is left out.",
                    SkillEntryKind.Module => $"{shown} is another repository and is left out.",
                    _ => $"The folder {shown} is left out."
                });
                continue;
            }
            if (SkillText.PathProblem(path) is { } wrong) { Refuse($"It {wrong}: {shown}."); continue; }
            // On a disk that ignores case, one of two such files would silently replace the other.
            for (var at = path.IndexOf('/'); ; at = path.IndexOf('/', at + 1))
            {
                var prefix = at < 0 ? path : path[..at];
                if (!spellings.TryAdd(prefix.Normalize(NormalizationForm.FormC).ToLowerInvariant(), prefix) && spellings[prefix.Normalize(NormalizationForm.FormC).ToLowerInvariant()] != prefix)
                    Refuse($"Two of its files have the same name but for case: {shown}.");
                if (at < 0) break;
            }
            if (bytes is not { } size || size > limits.FileBytes) { Refuse($"{shown} is larger than {limits.FileBytes >> 10} KB."); continue; }
            total += size;
            files.Add(new(path, entry, size));
        }
        if (files.Count > limits.SkillFiles) Refuse($"It has more than {limits.SkillFiles} files.");
        if (total > limits.SkillBytes) Refuse($"It is larger than {limits.SkillBytes >> 20} MB.");
        if (leftOut.Count > 20) leftOut = [.. leftOut.Take(20), $"{leftOut.Count - 20} more links or folders are left out."];
        return ([.. files.OrderBy(file => file.Path != "SKILL.md").ThenBy(file => file.Path, StringComparer.Ordinal)], leftOut, problem);
    }

    private static bool Below(string path, string folder) => folder.Length == 0 ? path.Length > 0 : path.Length > folder.Length && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.Ordinal);

    private static string Join(string folder, string path) => folder.Length == 0 ? path : path.Length == 0 ? folder : folder + "/" + path;

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string FolderOf(string path) => path.LastIndexOf('/') is var cut and >= 0 ? path[..cut] : "";
}