using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Agent.Host.Skills;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.ClaudeCode.Host.ClaudeConfig;

/// <summary>Resolves the configuration a Claude session started in a directory loads, with the provenance of every part.</summary>
internal static partial class ClaudeResolver
{
    private const int MaxImportDepth = 4;

    [GeneratedRegex(@"^\s*@([^\s`]+)\s*$", RegexOptions.Multiline)]
    private static partial Regex ImportLine();

    private static long? SizeOf(string path)
    {
        try { return new FileInfo(path) is { Exists: true } file ? file.Length : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IReadOnlyList<string> ListFiles(string directory, string extension)
    {
        try { return [.. Directory.GetFiles(directory).Where(path => path.EndsWith(extension, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IReadOnlyList<string> ListDirectories(string directory)
    {
        try { return [.. Directory.GetDirectories(directory).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<ClaudeContextLayer> ExpandImports(string path, ClaudeConfigScope scope, int depth, HashSet<string> seen)
    {
        if (depth >= MaxImportDepth) yield break;
        string body;
        try { body = File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (Match match in ImportLine().Matches(body))
        {
            var raw = match.Groups[1].Value;
            var target = raw.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(ClaudeEnvironment.Home(), raw[2..])
                : raw.StartsWith('/') ? raw : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, raw));
            if (!seen.Add(target)) continue;
            if (SizeOf(target) is not { } bytes) continue;
            yield return new(ClaudeContextKind.Import, Path.GetFileName(target), target, new(scope, target), bytes) { Depth = depth + 1 };
            foreach (var nested in ExpandImports(target, scope, depth + 1, seen)) yield return nested;
        }
    }

    private static ClaudeContextLayer? Layer(ClaudeContextKind kind, string label, ScopedPath entry) =>
        SizeOf(entry.Path) is { } bytes ? new(kind, label, entry.Path, new(entry.Scope, entry.Path), bytes) : null;

    private static List<ClaudeContextLayer> CollectContext(string root, IReadOnlyList<ClaudeContextLayer> rules, IReadOnlyList<string> promptFiles)
    {
        var layers = new List<ClaudeContextLayer>();
        // One file can be on the list under two scopes (a home-folder session reaches ~/.claude/CLAUDE.md both as the user file and as ./.claude/CLAUDE.md);
        // the first scope listed keeps it, so the user file is never shown again as a project file.
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ClaudePaths.InstructionPaths(root))
        {
            if (!listed.Add(Path.GetFullPath(entry.Path))) continue;
            var kind = entry.Path.EndsWith("CLAUDE.local.md", StringComparison.Ordinal) ? ClaudeContextKind.LocalInstructions : ClaudeContextKind.Instructions;
            if (Layer(kind, Path.GetFileName(entry.Path), entry) is not { } layer) continue;
            layers.Add(layer);
            layers.AddRange(ExpandImports(entry.Path, entry.Scope, 0, [entry.Path]));
        }
        layers.AddRange(rules);
        if (Layer(ClaudeContextKind.Memory, "MEMORY.md", new(ClaudeConfigScope.User, ClaudePaths.MemoryIndexPath(root))) is { } memory) layers.Add(memory);
        foreach (var path in promptFiles)
            if (Layer(ClaudeContextKind.SystemPrompt, Path.GetFileName(path), new(ClaudeConfigScope.Local, path)) is { } prompt) layers.Add(prompt);
        return layers;
    }

    // The first scope that switches something off; documents arrive highest precedence first.
    private static ClaudeConfigOrigin? SwitchedOffBy(IReadOnlyList<ScopedDocument> documents, string key, string name)
    {
        foreach (var document in documents)
            if (Json.StringList(document.Data[key]).Contains(name)) return document.Origin with { KeyPath = [key] };
        return null;
    }

    /// <summary>
    /// The names <c>deniedMcpServers</c> turns off. Claude Code reads only its <c>{"serverName": …}</c> entries; a plain string
    /// there is ignored (checked against claude 2.1.332), so it switches nothing off.
    /// </summary>
    internal static IEnumerable<string> DeniedServerNames(JsonNode? list) =>
        (list as JsonArray ?? []).OfType<JsonObject>().Select(entry => Json.String(entry["serverName"])).OfType<string>();

    private static ClaudeConfigOrigin? McpDenial(IReadOnlyList<ScopedDocument> documents, string name, bool fromProjectFile)
    {
        ClaudeConfigOrigin? denied = null;
        foreach (var document in documents)
            if (DeniedServerNames(document.Data["deniedMcpServers"]).Contains(name)) { denied = document.Origin with { KeyPath = ["deniedMcpServers"] }; break; }
        // .mcp.json servers answer to a second switch that no other server does.
        return denied is not null || !fromProjectFile ? denied : SwitchedOffBy(documents, "disabledMcpjsonServers", name);
    }

    // The highest file that names the skill wins, so an "on" there undoes an "off" below it.
    private static ClaudeConfigOrigin? SkillOverride(IReadOnlyList<ScopedDocument> documents, string name)
    {
        foreach (var document in documents)
            if (document.Data["skillOverrides"] is JsonObject overrides && overrides.ContainsKey(name))
                return Json.String(overrides[name]) == "off" ? document.Origin with { KeyPath = ["skillOverrides", name] } : null;
        return null;
    }

    private static List<ClaudeDenial> CollectDenials(string root, IReadOnlyList<ScopedDocument> documents)
    {
        var denials = new List<ClaudeDenial>();
        var overridden = new HashSet<string>(StringComparer.Ordinal);
        // In the home folder one file is both the project's and the user's: it counts once, as the user's.
        foreach (var document in documents.Reverse().DistinctBy(document => Path.GetFullPath(document.Origin.Path!)).Reverse())
        {
            ClaudeConfigOrigin At(params string[] key) => document.Origin with { KeyPath = key };
            // The pane writes only the user, project and local settings files; managed settings are the administrator's.
            var readOnly = document.Origin.Scope is not (ClaudeConfigScope.User or ClaudeConfigScope.Project or ClaudeConfigScope.Local);
            if (document.Data["permissions"] is JsonObject permissions)
                denials.AddRange(Json.StringList(permissions["deny"]).Select(rule => new ClaudeDenial(ClaudeDenialKind.Rule, rule, At("permissions", "deny")) { ReadOnly = readOnly }));
            if (document.Data["skillOverrides"] is JsonObject overrides)
                foreach (var (name, node) in overrides)
                    if (overridden.Add(name) && Json.String(node) is "off" or "user-invocable-only")
                        denials.Add(new(ClaudeDenialKind.SkillOverride, name, At("skillOverrides", name)) { Value = Json.String(node), ReadOnly = readOnly });
            denials.AddRange(DeniedServerNames(document.Data["deniedMcpServers"])
                .Select(name => new ClaudeDenial(ClaudeDenialKind.DeniedMcpServer, name, At("deniedMcpServers")) { ReadOnly = readOnly }));
            // No edit of the pane removes one of these, so the row says where it is.
            denials.AddRange(Json.StringList(document.Data["disabledMcpjsonServers"])
                .Select(name => new ClaudeDenial(ClaudeDenialKind.DisabledMcpjsonServer, name, At("disabledMcpjsonServers")) { ReadOnly = true }));
        }
        // What /mcp turns off for this project.
        var statePath = ClaudePaths.ClaudeStatePath();
        if (Json.ReadObject(statePath)?["projects"] is JsonObject projects && projects[root] is JsonObject project)
            denials.AddRange(Json.StringList(project["disabledMcpServers"]).Select(name => new ClaudeDenial(ClaudeDenialKind.DisabledMcpServer, name,
                new(ClaudeConfigScope.Local, statePath) { KeyPath = ["projects", root, "disabledMcpServers"] })
            { ReadOnly = true }));
        return denials;
    }

    // A skill is listed by its frontmatter name and overridden by its folder; a command by its path, folders joined with ":".
    private static List<ClaudeSkillFile> CollectSkillFiles(string root)
    {
        var files = new List<ClaudeSkillFile>();
        foreach (var directory in ClaudePaths.SkillDirectories(root))
            foreach (var folder in ListDirectories(directory.Path))
            {
                var file = Path.Combine(directory.Path, folder, "SKILL.md");
                if (!File.Exists(file)) continue;
                var name = PluginParts.Frontmatter(file).Name?.Trim();
                files.Add(new(string.IsNullOrEmpty(name) ? folder : name, folder, directory.Scope, file) { Files = OtherFiles(Path.Combine(directory.Path, folder)) });
            }
        foreach (var directory in ClaudePaths.CommandDirectories(root))
            foreach (var file in PluginParts.MarkdownIn(directory.Path, true))
            {
                var name = Path.GetRelativePath(directory.Path, file)[..^3].Replace(Path.DirectorySeparatorChar, ':');
                files.Add(new(name, name, directory.Scope, file));
            }
        return files;
    }

    // A skill folder's files besides SKILL.md, for the pane to open: links are left out (never followed), and so is
    // anything past 200 files or 4 folders down.
    private static IReadOnlyList<string> OtherFiles(string folder)
    {
        var found = new List<string>();
        void Walk(string directory, int depth)
        {
            IEnumerable<FileSystemInfo> children;
            try { children = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(child => child.Name, StringComparer.Ordinal)]; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            foreach (var child in children)
            {
                if (found.Count >= 200) return;
                if (child.LinkTarget is not null) continue;
                if (child is DirectoryInfo) { if (depth < 4) Walk(child.FullName, depth + 1); }
                else if (!(depth == 0 && child.Name == "SKILL.md")) found.Add(Path.GetRelativePath(folder, child.FullName));
            }
        }
        Walk(folder, 0);
        return found;
    }

    private static ClaudeCapability WithState(ClaudeCapability capability, ClaudeConfigOrigin? disabledBy) =>
        disabledBy is null ? capability : capability with { Enabled = false, DisabledBy = disabledBy };

    private static List<ClaudeCapability> CollectCapabilities(string root, IReadOnlyList<ScopedDocument> documents)
    {
        var capabilities = new List<ClaudeCapability>();
        foreach (var entry in ClaudePaths.McpPaths(root))
        {
            if (Json.ReadObject(entry.Path)?["mcpServers"] is not JsonObject servers) continue;
            foreach (var (name, config) in servers)
            {
                var transport = config is JsonObject server && server["type"] is { } type ? type.ToString() : "stdio";
                capabilities.Add(WithState(new(ClaudeCapabilityKind.Mcp, name, new(entry.Scope, entry.Path) { KeyPath = ["mcpServers", name] }, true) { Detail = transport },
                    McpDenial(documents, name, true)));
            }
        }

        // User-scope MCP servers live in ~/.claude.json, not in settings.json: the sharpest trap in the whole surface,
        // so the pane sources them from the file that actually holds them.
        var statePath = ClaudePaths.ClaudeStatePath();
        var state = Json.ReadObject(statePath);
        if (state?["mcpServers"] is JsonObject userServers)
            foreach (var (name, _) in userServers)
                capabilities.Add(WithState(new(ClaudeCapabilityKind.Mcp, name, new(ClaudeConfigScope.User, statePath) { KeyPath = ["mcpServers", name] }, true),
                    McpDenial(documents, name, false)));

        // The same file's per-project block is where Claude Code's "local" servers live.
        if (state?["projects"] is JsonObject projects && projects[root] is JsonObject project && project["mcpServers"] is JsonObject localServers)
            foreach (var (name, _) in localServers)
                capabilities.Add(WithState(new(ClaudeCapabilityKind.Mcp, name, new(ClaudeConfigScope.Local, statePath) { KeyPath = ["projects", root, "mcpServers", name] }, true), McpDenial(documents, name, false)));

        foreach (var directories in new[] { ClaudePaths.SkillDirectories(root), ClaudePaths.AgentDirectories(root) })
            foreach (var directory in directories)
            {
                var isSkill = directory.Path.EndsWith("skills", StringComparison.Ordinal);
                var names = isSkill ? ListDirectories(directory.Path) : ListFiles(directory.Path, ".md").Select(path => Path.GetFileName(path)).ToArray();
                var origins = isSkill ? SkillSources.From(names.Select(name => Path.Combine(directory.Path, name))) : new Dictionary<string, string>();
                foreach (var name in names)
                {
                    var label = name.EndsWith(".md", StringComparison.Ordinal) ? name[..^3] : name;
                    capabilities.Add(WithState(new(isSkill ? ClaudeCapabilityKind.Skill : ClaudeCapabilityKind.Agent, label,
                        new(directory.Scope, Path.Combine(directory.Path, name)), true)
                    { Detail = origins.GetValueOrDefault(Path.Combine(directory.Path, name)) }, isSkill ? SkillOverride(documents, label) : null));
                }
            }
        return capabilities;
    }

    // Hooks are the sharpest thing in this file (a matched event runs a shell command), so every one is listed with the
    // command it runs and the file it came from.
    private static List<ClaudeCapability> CollectHooks(IReadOnlyList<ScopedDocument> documents)
    {
        var off = documents.FirstOrDefault(document => Json.IsTrue(document.Data["disableAllHooks"]));
        var capabilities = new List<ClaudeCapability>();
        foreach (var document in documents)
        {
            if (document.Data["hooks"] is not JsonObject hooks) continue;
            foreach (var (@event, groups) in hooks)
            {
                if (groups is not JsonArray groupList) continue;
                foreach (var group in groupList.OfType<JsonObject>())
                {
                    var matcher = Json.String(group["matcher"]) ?? "";
                    foreach (var entry in group["hooks"] as JsonArray ?? [])
                    {
                        var command = entry is JsonObject hook ? Json.String(hook["command"]) ?? "" : "";
                        capabilities.Add(WithState(new(ClaudeCapabilityKind.Hook, matcher.Length == 0 ? @event : $"{@event} · {matcher}",
                            document.Origin with { KeyPath = ["hooks", @event] }, true)
                        { Detail = command.Length == 0 ? null : command },
                            off is null ? null : off.Origin with { KeyPath = ["disableAllHooks"] }));
                    }
                }
            }
        }
        return capabilities;
    }

    private static string? MarketplaceDetail(JsonNode? entry)
    {
        if (entry is not JsonObject record) return null;
        if (Json.String(record["source"]) is { } text) return text;
        if (record["source"] is not JsonObject source) return null;
        foreach (var key in new[] { "repo", "url", "path", "source" })
            if (Json.String(source[key]) is { Length: > 0 } value) return value;
        return null;
    }

    // The catalogs plugins come from, as first-class rows instead of flattened settings keys.
    private static List<ClaudeCapability> CollectMarketplaces(IReadOnlyList<ScopedDocument> documents)
    {
        var marketplaces = new List<ClaudeCapability>();
        var seen = new HashSet<string>();
        foreach (var document in documents)
        {
            if (document.Data["extraKnownMarketplaces"] is not JsonObject known) continue;
            foreach (var (name, entry) in known)
            {
                if (!seen.Add(name)) continue;
                marketplaces.Add(new(ClaudeCapabilityKind.Marketplace, name, document.Origin with { KeyPath = ["extraKnownMarketplaces", name] }, true)
                { Detail = MarketplaceDetail(entry) });
            }
        }
        return marketplaces;
    }

    private static List<ClaudeCapability> CollectPlugins(string root, IReadOnlyList<ScopedDocument> documents)
    {
        var plugins = new List<ClaudeCapability>();
        var seen = new HashSet<string>();
        foreach (var document in documents)
        {
            if (document.Data["enabledPlugins"] is not JsonObject enabled) continue;
            foreach (var (name, on) in enabled)
            {
                if (!seen.Add(name)) continue;
                var marketplace = name.Split('@') is { Length: > 1 } parts && parts[1].Length > 0 ? parts[1] : null;
                var origin = document.Origin with { KeyPath = ["enabledPlugins", name] };
                var isOn = Json.IsTrue(on);
                plugins.Add(new(ClaudeCapabilityKind.Plugin, name, origin, isOn) { Detail = marketplace, DisabledBy = isOn ? null : origin, Parts = PluginParts.Read(name, root) });
            }
        }
        return plugins;
    }

    private static List<ClaudeConfigProblem> DetectProblems(IReadOnlyList<ClaudeInspectedFile> inspected) =>
        [.. inspected.Where(entry => entry.Exists && entry.Path.EndsWith(".json", StringComparison.Ordinal) && Json.ReadObject(entry.Path) is null)
            .Select(entry => new ClaudeConfigProblem(ClaudeProblemSeverity.Warning, "Unreadable settings file",
                "This file is not valid JSON, so Claude Code cannot apply anything in it.") { Path = entry.Path })];

    /// <summary>Every file the snapshot names: the allowlist for reading and writing configuration through the plugin.</summary>
    public static IReadOnlyList<string> FilePaths(string workspaceId, string root, IReadOnlyList<string>? promptFiles = null)
    {
        var snapshot = Resolve(workspaceId, root, promptFiles);
        var allowed = new List<string>();
        void Add(string? path) { if (path is not null && !allowed.Contains(path)) allowed.Add(path); }
        foreach (var entry in snapshot.Inspected) Add(entry.Path);
        foreach (var layer in snapshot.Context) Add(layer.Path);
        foreach (var skill in snapshot.Skills)
        {
            Add(skill.Path);
            foreach (var file in skill.Files) Add(Path.Combine(Path.GetDirectoryName(skill.Path)!, file));
        }
        foreach (var capability in snapshot.Capabilities)
        {
            Add(capability.Origin.Path);
            // A skill's origin is its folder; the Context rows open its SKILL.md.
            if (capability.Kind == ClaudeCapabilityKind.Skill && capability.Origin.Path is { } folder) Add(Path.Combine(folder, "SKILL.md"));
            foreach (var part in capability.Parts ?? []) Add(part.Path);
        }
        foreach (var setting in snapshot.Settings)
        {
            Add(setting.Origin.Path);
            foreach (var shadow in setting.Shadowed) Add(shadow.Origin.Path);
        }
        return allowed;
    }

    /// <summary>The files a plugin ships: they open for reading and are never written from here.</summary>
    public static IReadOnlyList<string> PluginFilePaths(string workspaceId, string root, IReadOnlyList<string>? promptFiles = null) =>
        [.. Resolve(workspaceId, root, promptFiles).Capabilities.SelectMany(capability => capability.Parts ?? []).Select(part => part.Path).OfType<string>().Distinct()];

    // The last search of each session folder: its files open from the pane without searching the project again.
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> FoundBelow = new(StringComparer.Ordinal);

    /// <summary>The rules of the folders below <paramref name="root"/>; see <see cref="ClaudeRules.Below"/>.</summary>
    public static ClaudeNestedRules NestedRules(string root, IReadOnlySet<string> ignored, CancellationToken cancellationToken)
    {
        var found = ClaudeRules.Below(root, ignored, cancellationToken);
        FoundBelow[root] = [.. found.Rules.Select(layer => layer.Path)];
        return found;
    }

    /// <summary>The files the last <see cref="NestedRules"/> of this folder listed.</summary>
    public static IReadOnlyList<string> ListedNestedRules(string root) => FoundBelow.GetValueOrDefault(root) ?? [];

    private static string AllowedPath(string workspaceId, string root, string path, IReadOnlyList<string>? promptFiles) =>
        ListedNestedRules(root).Contains(path) || FilePaths(workspaceId, root, promptFiles).Contains(path) ? path : throw new InvalidOperationException("Not a file this workspace's Claude configuration reports");

    // The files a plugin ships open for reading; Claude Code installs and updates them, so they are never written from here.
    private static bool IsPluginFile(string workspaceId, string root, string path, IReadOnlyList<string>? promptFiles) =>
        Resolve(workspaceId, root, promptFiles).Capabilities.Any(capability => capability.Parts?.Any(part => part.Path == path) == true);

    public static FileContent ReadFile(string workspaceId, string root, string path, IReadOnlyList<string>? promptFiles = null) =>
        TextFile.Read(AllowedPath(workspaceId, root, path, promptFiles));

    public static FileWriteResult WriteFile(string workspaceId, string root, string path, string content, string baseHash, IReadOnlyList<string>? promptFiles = null) =>
        GeneratedInstructions.Owns(path) ? throw new UnauthorizedAccessException(GeneratedInstructions.Notice)
            : IsPluginFile(workspaceId, root, path, promptFiles) ? throw new UnauthorizedAccessException("A plugin's files belong to Claude Code's plugin cache and are read-only here")
            : TextFile.Write(AllowedPath(workspaceId, root, path, promptFiles), content, baseHash);

    public static ClaudeConfigSnapshot Resolve(string workspaceId, string root, IReadOnlyList<string>? promptFiles = null)
    {
        var scoped = ClaudePaths.SettingsPaths(root);
        IReadOnlyList<ClaudeInspectedFile> inspected = [.. scoped.Select(entry => new ClaudeInspectedFile(entry.Path, entry.Scope, File.Exists(entry.Path)))];
        var documents = new List<ScopedDocument>();
        foreach (var entry in scoped)
            if (Json.ReadObject(entry.Path) is { } data) documents.Add(new(new(entry.Scope, entry.Path), data));
        var (rules, cut) = ClaudeRules.Collect(root);
        var problems = DetectProblems(inspected);
        if (cut)
            problems.Add(new(ClaudeProblemSeverity.Warning, "Too many rule files", "Some files under .claude/rules are not listed here."));
        return new(workspaceId, root,
            CollectContext(root, rules, promptFiles ?? []),
            [.. SettingsMerge.Resolve(documents).Select(entry => ClaudeSettingsReference.Url(entry.Key) is { } url ? entry with { DocsUrl = url } : entry)],
            [.. CollectCapabilities(root, documents), .. CollectPlugins(root, documents), .. CollectMarketplaces(documents), .. CollectHooks(documents)],
            problems,
            inspected,
            ClaudeSettingsReference.Keys)
        { Denials = CollectDenials(root, documents), Skills = CollectSkillFiles(root) };
    }
}