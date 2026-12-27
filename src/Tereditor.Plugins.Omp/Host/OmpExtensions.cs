using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// The extensions omp would load for a launch in a workspace, read from omp's own files (omp 19.2.1 source:
/// <c>extensibility/plugins/loader.ts</c>, <c>discovery/builtin.ts</c>, <c>discovery/helpers.ts</c>, pi-utils <c>dirs.ts</c>).
/// Nothing here starts omp, runs extension code or reaches the network. Not followed: omp's limits on how far up it looks other than the home
/// directory, its older project folders, <c>PI_CODING_AGENT_DIR</c> and the <c>disabledExtensions</c> setting.
/// </summary>
public static partial class OmpExtensions
{
    /// <summary>The folders of one omp profile under a home directory.</summary>
    /// <param name="AgentDirectory">Holds the user's loose <c>extensions</c> folder and <c>settings.json</c>.</param>
    /// <param name="PluginsDirectory">Holds <c>package.json</c>, <c>node_modules</c>, <c>omp-plugins.lock.json</c> and <c>installed_plugins.json</c>.</param>
    public sealed record ProfilePaths(string AgentDirectory, string PluginsDirectory);

    /// <summary>
    /// The profile a launch uses: <c>tereditor</c> when tereditor passes <c>--profile tereditor</c>, otherwise the one omp takes from the
    /// environment (<c>OMP_PROFILE</c>, then <c>PI_PROFILE</c> only when <c>OMP_PROFILE</c> is unset), and empty for the default profile.
    /// An invalid name falls back to the default, as omp does at startup.
    /// </summary>
    public static string Profile(bool tereditorProfile, IDictionary environment)
    {
        if (tereditorProfile) return OmpLaunch.Profile;
        var value = environment.Contains("OMP_PROFILE") ? environment["OMP_PROFILE"] as string : environment["PI_PROFILE"] as string;
        var name = value?.Trim() ?? "";
        return ProfileName().IsMatch(name) ? name : "";
    }

    /// <summary>
    /// Where a profile keeps its files. The plugins folder follows omp's XDG rule (Linux and macOS): the default profile uses
    /// <c>$XDG_DATA_HOME/omp/plugins</c> once that <c>omp</c> folder exists, a named profile <c>$XDG_DATA_HOME/omp/profiles/&lt;name&gt;/plugins</c>
    /// once that profile folder exists; otherwise both live under <c>~/.omp</c> (or <c>$PI_CONFIG_DIR</c>).
    /// </summary>
    public static ProfilePaths Paths(string home, string profile, IDictionary environment)
    {
        var configName = environment["PI_CONFIG_DIR"] as string is { Length: > 0 } custom ? custom : ".omp";
        var root = Path.Combine(home, configName);
        var configRoot = profile.Length > 0 ? Path.Combine(root, "profiles", profile) : root;
        var data = configRoot;
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && environment["XDG_DATA_HOME"] as string is { Length: > 0 } xdg)
        {
            var app = Path.Combine(xdg, "omp");
            var candidate = profile.Length > 0 ? Path.Combine(app, "profiles", profile) : app;
            if (Directory.Exists(candidate)) data = candidate;
        }
        return new(Path.Combine(configRoot, "agent"), Path.Combine(data, "plugins"));
    }

    /// <summary>
    /// The project plugins folder omp uses for <paramref name="root"/>: <c>&lt;dir&gt;/.omp/plugins</c> of the nearest folder at or above it with a
    /// <c>.omp</c> folder, else of the nearest Git root; none above the home directory. Null when there is neither.
    /// </summary>
    public static string? ProjectPluginsDirectory(string root, string home)
    {
        string? gitRoot = null;
        var ceiling = Path.GetFullPath(home);
        for (var dir = Path.GetFullPath(root); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (SamePath(dir, ceiling)) break;
            if (Directory.Exists(Path.Combine(dir, ".omp"))) return Path.Combine(dir, ".omp", "plugins");
            if (gitRoot is null && Path.Exists(Path.Combine(dir, ".git"))) gitRoot = dir;
        }
        return gitRoot is null ? null : Path.Combine(gitRoot, ".omp", "plugins");
    }

    /// <summary>Everything omp would load for a launch in <paramref name="root"/> with <paramref name="profile"/>, user rows first.</summary>
    public static OmpExtensionsSnapshot Read(string root, string home, string profile, IDictionary environment)
    {
        var paths = Paths(home, profile, environment);
        var disabled = ProjectDisabled(root);
        var items = new List<OmpExtensionItem>();
        var user = PluginsAt(paths.PluginsDirectory, "user", disabled);
        var projectRoot = ProjectPluginsDirectory(root, home);
        var project = projectRoot is not null && !SamePath(projectRoot, paths.PluginsDirectory) ? PluginsAt(projectRoot, "project", disabled) : [];
        var projectNames = project.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        items.AddRange(user.Select(item => projectNames.Contains(item.Name) ? item with { Shadowed = true } : item));
        items.AddRange(project);
        Marketplace(items, paths.PluginsDirectory, "user");
        if (projectRoot is not null && !SamePath(projectRoot, paths.PluginsDirectory)) Marketplace(items, projectRoot, "project");

        var userExtensions = Path.Combine(paths.AgentDirectory, "extensions");
        var projectExtensions = Path.Combine(root, ".omp", "extensions");
        items.AddRange(Files(userExtensions, "user"));
        // omp skips the project folder when the launch directory is the home directory.
        if (!SamePath(root, home)) items.AddRange(Files(projectExtensions, "project"));
        items.AddRange(Settings(Path.Combine(paths.AgentDirectory, "settings.json"), "user", root, home));
        if (!SamePath(root, home)) items.AddRange(Settings(Path.Combine(root, ".omp", "settings.json"), "project", root, home));
        return new(profile, paths.PluginsDirectory, userExtensions, projectExtensions, items);
    }

    // collectPluginsAtRoot: dependencies ∪ lock-file plugins, each resolved from node_modules; only packages with an omp (or pi) manifest load.
    private static List<OmpExtensionItem> PluginsAt(string root, string scope, IReadOnlySet<string> projectDisabled)
    {
        var modules = Path.Combine(root, "node_modules");
        if (!Directory.Exists(modules)) return [];
        var manifest = ReadJson(Path.Combine(root, "package.json"));
        var dependencies = (manifest?["dependencies"] as JsonObject)?.Select(pair => pair.Key).ToList() ?? [];
        var lockPlugins = ReadJson(Path.Combine(root, "omp-plugins.lock.json"))?["plugins"] as JsonObject;
        var names = dependencies.Concat(lockPlugins?.Select(pair => pair.Key) ?? []).Distinct(StringComparer.Ordinal).ToList();
        var rows = new List<OmpExtensionItem>();
        foreach (var name in names)
        {
            if (!PackageName().IsMatch(name)) continue;
            var path = Path.Combine(modules, name);
            var linked = IsLink(path);
            if (manifest is not null && !dependencies.Contains(name) && !linked) continue;
            if (ReadJson(Path.Combine(path, "package.json")) is not { } package) continue;
            var own = (package["omp"] ?? package["pi"]) as JsonObject;
            if (own is null) continue;
            var state = lockPlugins?[name] as JsonObject;
            var enabled = state?["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || on;
            rows.Add(new(name, OmpExtensionKinds.Plugin, scope, name, path)
            {
                Version = Text(package["version"]),
                Description = Text(own["description"]) is { Length: > 0 } described ? described : Text(package["description"]),
                Enabled = enabled && !projectDisabled.Contains(name),
                // omp's CLI changes only the profile's own plugins folder, and enable/disable need the lock file's entry.
                CanToggle = scope == "user" && state is not null,
                CanRemove = scope == "user",
                Linked = linked
            });
        }
        return rows;
    }

    // installed_plugins.json (version 2): { plugins: { "name@marketplace": [ { scope, installPath, version, enabled? } ] } }. A marketplace plugin
    // that also sits in node_modules takes over that row, so the CLI gets the id it knows.
    private static void Marketplace(List<OmpExtensionItem> items, string pluginsRoot, string scope)
    {
        if (ReadJson(Path.Combine(pluginsRoot, "installed_plugins.json"))?["plugins"] is not JsonObject plugins) return;
        foreach (var (id, value) in plugins)
        {
            if (value is not JsonArray entries || !MarketplaceId().IsMatch(id)) continue;
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var entryScope = Text(entry["scope"]) is { Length: > 0 } recorded ? recorded : "user";
                if (entryScope != scope) continue;
                var installPath = Text(entry["installPath"]);
                var enabled = entry["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || on;
                var row = new OmpExtensionItem(id, OmpExtensionKinds.Marketplace, scope, id, installPath)
                {
                    Version = Text(entry["version"]),
                    Enabled = enabled,
                    CanToggle = scope == "user",
                    CanRemove = scope == "user"
                };
                var real = RealPath(installPath);
                var index = items.FindIndex(item => item.Kind == OmpExtensionKinds.Plugin && item.Scope == scope && real is not null && RealPath(item.Path) == real);
                if (index >= 0) items[index] = row with { Description = items[index].Description, Enabled = enabled && items[index].Enabled, Path = items[index].Path };
                else items.Add(row);
            }
        }
    }

    // discoverExtensionModulePaths: top-level *.ts and *.js files, and folders (also linked ones) with an index.ts/index.js or a package.json that
    // declares extensions. One row per top-level entry; its path is the file omp loads, or the folder.
    private static IEnumerable<OmpExtensionItem> Files(string directory, string scope)
    {
        if (!Directory.Exists(directory)) yield break;
        IEnumerable<FileSystemInfo> entries;
        try { entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal)]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var entry in entries)
        {
            if (entry.Name.StartsWith('.')) continue;
            var linked = entry.LinkTarget is not null;
            var isFile = File.Exists(entry.FullName);
            string? loads = null;
            if (isFile)
            {
                if (entry.Name.EndsWith(".ts", StringComparison.Ordinal) || entry.Name.EndsWith(".js", StringComparison.Ordinal)) loads = entry.FullName;
            }
            else if (Directory.Exists(entry.FullName))
            {
                var package = ReadJson(Path.Combine(entry.FullName, "package.json"));
                var declared = ((package?["omp"] ?? package?["pi"]) as JsonObject)?["extensions"] as JsonArray;
                if (declared is { Count: > 0 }) loads = entry.FullName;
                else if (File.Exists(Path.Combine(entry.FullName, "index.ts"))) loads = Path.Combine(entry.FullName, "index.ts");
                else if (File.Exists(Path.Combine(entry.FullName, "index.js"))) loads = Path.Combine(entry.FullName, "index.js");
            }
            if (loads is null) continue;
            var name = isFile ? Path.GetFileNameWithoutExtension(entry.Name) : entry.Name;
            // Only a single file or a link is offered for deletion; a real folder is the user's to remove.
            yield return new(entry.FullName, OmpExtensionKinds.File, scope, name, loads) { CanRemove = isFile || linked, Linked = linked };
        }
    }

    // The legacy settings.json "extensions" list (paths relative to the launch directory, "~" for home). config.yml's list is not read.
    private static IEnumerable<OmpExtensionItem> Settings(string settingsPath, string scope, string root, string home)
    {
        if (ReadJson(settingsPath)?["extensions"] is not JsonArray list) yield break;
        foreach (var entry in list)
        {
            if (Text(entry) is not { Length: > 0 } raw) continue;
            var expanded = raw == "~" ? home : raw.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, raw[2..]) : raw;
            var full = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(root, expanded));
            yield return new(full, OmpExtensionKinds.Setting, scope, Path.GetFileNameWithoutExtension(full.TrimEnd(Path.DirectorySeparatorChar)), full)
            {
                Description = "Listed in " + settingsPath
            };
        }
    }

    // The project's plugin-overrides.json turns plugins off for this project only.
    private static HashSet<string> ProjectDisabled(string root) =>
        ReadJson(Path.Combine(root, ".omp", "plugin-overrides.json"))?["disabled"] is JsonArray list
            ? list.Select(Text).Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal)
            : [];

    private static JsonObject? ReadJson(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget is not null || new FileInfo(path).LinkTarget is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? RealPath(string path)
    {
        if (path.Length == 0) return null;
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return null;
            return (info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // pi-utils dirs.ts PROFILE_NAME_RE.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex ProfileName();

    // An npm package name, scoped or not; anything else in a lock file is not a folder name to join.
    [GeneratedRegex(@"^(@[a-z0-9~-][a-z0-9._~-]*/)?[a-z0-9~-][a-z0-9._~-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageName();

    [GeneratedRegex(@"^[^\s/\\]+@[^\s/\\]+$")]
    private static partial Regex MarketplaceId();
}