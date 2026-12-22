using System.Text.Json;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// What Antigravity's ACP server loads besides rules, read as it reads them (antigravity-acp 1.5.2): skills (<c>resolve_skills_paths</c>), hooks
/// (<c>hooks.py</c>), MCP servers (<c>mcp_servers.py</c>), and plugins as the harness guide places them. Names, paths and programs only: a hook's or
/// server's arguments, a variable's value, a header's value and a URL's user and query never leave this class.
/// </summary>
internal static class AntigravityCapabilities
{
    private static readonly string[] HookFolders = [".agents", ".agent", "_agents", "_agent"];
    private static readonly string[] ToolEvents = ["PreToolUse", "PostToolUse"];
    private static readonly string[] Events = ["PreInvocation", "PostInvocation", "PreToolUse", "PostToolUse", "Stop"];

    public static IReadOnlyList<AcpChildItem> Read(AntigravityPlace place, string trust) =>
        [.. Skills(place), .. Hooks(place, trust), .. Servers(place), .. Plugins(place)];

    /// <summary>Skill folders in the agent's order: the home's config, the project's .gemini, the home's CLI folder, the project's .agents.</summary>
    public static IEnumerable<AcpChildItem> Skills(AntigravityPlace place)
    {
        (string Directory, string Scope)[] roots =
        [
            (Path.Combine(place.Config, "skills"), "user"),
            (Path.Combine(place.Folder, ".gemini", "skills"), "project"),
            (Path.Combine(place.Home, "antigravity-cli", "skills"), "user"),
            (Path.Combine(place.Folder, ".agents", "skills"), "project")
        ];
        foreach (var (directory, scope) in roots)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var skill in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
            {
                var file = Path.Combine(skill, "SKILL.md");
                if (!File.Exists(file)) continue;
                var (name, description) = FrontMatter(file);
                yield return new("skill", name.Length > 0 ? name : Path.GetFileName(skill), file, scope) { Detail = description.Length > 0 ? [Short(description)] : [] };
            }
        }
    }

    /// <summary>
    /// The <c>name</c> and <c>description</c> of a Markdown file's front matter; empty when absent. A value that goes on over indented lines
    /// (a YAML block such as <c>description: &gt;-</c>, or a plain wrapped one) reads as one line.
    /// </summary>
    internal static (string Name, string Description) FrontMatter(string file)
    {
        string name = "", description = "", key = "", value = "";
        using var reader = new StreamReader(file);
        if (reader.ReadLine()?.Trim() != "---") return (name, description);
        for (var line = reader.ReadLine(); line is not null && line.Trim() != "---"; line = reader.ReadLine())
        {
            if (line.Length == 0) continue;
            if (char.IsWhiteSpace(line[0])) { value = (value + " " + line.Trim()).Trim(); continue; }
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            Take();
            key = line[..colon].Trim();
            value = line[(colon + 1)..].Trim();
            if (value is ">" or "|" or ">-" or "|-" or ">+" or "|+") value = "";
        }
        Take();
        return (name, description);

        void Take()
        {
            var text = value.Trim('"', '\'');
            if (key == "name") name = text;
            else if (key == "description") description = text;
        }
    }

    private static string Short(string text) => text.Length <= 200 ? text : text[..199] + "…";

    /// <summary>
    /// The global hooks file, then the four workspace ones (no walk up), merged as the agent merges them (<c>merge_hooks_configs</c>): the workspace
    /// files in order, then the global file over them. A hook name defined again takes the later file's <c>enabled</c> (true unless given), and an event
    /// keeps the first file's handlers, so a later file's handlers for it are not loaded. Workspace hooks load only in a trusted workspace.
    /// </summary>
    public static IEnumerable<AcpChildItem> Hooks(AntigravityPlace place, string trust)
    {
        var global = HookFile(Path.Combine(place.Config, "hooks.json"), "user");
        var workspace = HookFolders.SelectMany(folder => HookFile(Path.Combine(place.Folder, folder, "hooks.json"), "project")).ToList();
        var trusted = trust == AntigravityTrust.Trusted;
        var loaded = trusted ? [.. workspace, .. global] : global;
        // The last definition's enabled, and the first definition of each event.
        var enabled = new Dictionary<string, bool>(StringComparer.Ordinal);
        var owner = new Dictionary<(string, string), RawHook>();
        foreach (var hook in loaded)
        {
            enabled[hook.Name] = hook.Enabled;
            foreach (var (name, _) in hook.Events) owner.TryAdd((hook.Name, name), hook);
        }
        foreach (var hook in global.Concat(workspace))
            foreach (var (name, entries) in hook.Events)
            {
                var mark = !trusted && hook.Scope == "project" ? "needs trust"
                    : owner[(hook.Name, name)] != hook ? "not loaded"
                    : !enabled[hook.Name] ? "off" : "";
                foreach (var item in Handlers(hook.Name, name, entries, Path.GetDirectoryName(hook.File)!, hook.File, hook.Scope, mark)) yield return item;
            }
    }

    private sealed record RawHook(string Name, bool Enabled, IReadOnlyList<(string Event, JsonElement[] Entries)> Events, string File, string Scope);

    // One file as the agent normalizes it (load_single_hooks_file).
    private static List<RawHook> HookFile(string file, string scope)
    {
        if (Read(file) is not { } document) return [];
        using (document)
        {
            var root = document.RootElement.Clone();
            if (root.ValueKind != JsonValueKind.Object) return [];
            // The Gemini CLI form: one hook named "default" made of the BeforeTool groups.
            if (root.TryGetProperty("hooks", out var cli) && cli.ValueKind == JsonValueKind.Object)
            {
                JsonElement[] groups = cli.TryGetProperty("BeforeTool", out var before) ? before.ValueKind == JsonValueKind.Array ? [.. before.EnumerateArray()] : [before] : [];
                return [new("default", true, [("PreToolUse", groups)], file, scope)];
            }
            var hooks = new List<RawHook>();
            foreach (var hook in root.EnumerateObject().Where(hook => hook.Value.ValueKind == JsonValueKind.Object))
            {
                var events = new List<(string, JsonElement[])>();
                foreach (var name in Events)
                    if (hook.Value.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                        events.Add((name, value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : [value]));
                hooks.Add(new(hook.Name, !hook.Value.TryGetProperty("enabled", out var flag) || Truthy(flag), events, file, scope));
            }
            return hooks;
        }
    }

    // Python's bool() of a JSON value, as the agent reads "enabled".
    private static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.False or JsonValueKind.Null => false,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => true
    };

    private static IEnumerable<AcpChildItem> Handlers(string hook, string name, JsonElement[] entries, string directory, string file, string scope, string mark)
    {
        foreach (var entry in entries.Where(entry => entry.ValueKind == JsonValueKind.Object))
        {
            var tool = ToolEvents.Contains(name);
            var matcher = tool && entry.TryGetProperty("matcher", out var pattern) && pattern.ValueKind == JsonValueKind.String ? pattern.GetString()! : tool ? "*" : "";
            var handlers = tool ? entry.TryGetProperty("hooks", out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : [] : new[] { entry };
            foreach (var handler in handlers.Where(handler => handler.ValueKind == JsonValueKind.Object))
            {
                var detail = new List<string> { tool ? $"{name}, tools matching {matcher}" : name };
                var type = handler.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString()! : "command";
                if (type != "command") detail.Add("A " + type + " handler");
                else if (handler.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String && Program(command.GetString()!, directory) is { Length: > 0 } program)
                    detail.Add("Runs " + program);
                yield return new("hook", hook, file, scope) { Detail = detail, Mark = mark };
            }
        }
    }

    /// <summary>The program of a command line split as a shell would split it; a <c>./</c> or <c>../</c> path is resolved against the hooks file's folder, as the agent does.</summary>
    internal static string Program(string command, string directory)
    {
        var text = command.TrimStart();
        if (text.Length == 0) return "";
        string first;
        if (text[0] is '"' or '\'')
        {
            var end = text.IndexOf(text[0], 1);
            first = end > 0 ? text[1..end] : text[1..];
        }
        else first = text.Split([' ', '\t'], 2)[0];
        return first.StartsWith("./", StringComparison.Ordinal) || first.StartsWith("../", StringComparison.Ordinal) ? Path.GetFullPath(Path.Combine(directory, first)) : first;
    }

    /// <summary>The servers of the home's <c>config/mcp_config.json</c>: <c>{"mcpServers": {...}}</c> or the map itself.</summary>
    public static IEnumerable<AcpChildItem> Servers(AntigravityPlace place)
    {
        var file = Path.Combine(place.Config, "mcp_config.json");
        if (Read(file) is not { RootElement: { ValueKind: JsonValueKind.Object } root } document) yield break;
        using (document)
        {
            var servers = root.TryGetProperty("mcpServers", out var map) ? map : root;
            if (servers.ValueKind != JsonValueKind.Object) yield break;
            foreach (var server in servers.EnumerateObject().Where(server => server.Value.ValueKind == JsonValueKind.Object))
            {
                var config = server.Value;
                if (config.TryGetProperty("command", out var command))
                {
                    // Only a string names a program; anything else could carry the arguments, so it is not shown.
                    var detail = new List<string> { command.ValueKind == JsonValueKind.String ? "Runs " + Program(command.GetString()!, Path.GetDirectoryName(file)!) : "Has a command that is not text." };
                    if (Names(config, "env") is { Length: > 0 } variables) detail.Add("Variables: " + variables);
                    yield return new("mcp", server.Name, file, "user") { Detail = detail };
                }
                else if (config.TryGetProperty("url", out var url))
                {
                    var detail = new List<string> { "Connects to " + SafeUrl(url.ValueKind == JsonValueKind.String ? url.GetString()! : "") };
                    if (Names(config, "headers") is { Length: > 0 } headers) detail.Add("Headers: " + headers);
                    yield return new("mcp", server.Name, file, "user") { Detail = detail };
                }
                else
                    yield return new("mcp", server.Name, file, "user")
                    {
                        Detail = [config.TryGetProperty("serverUrl", out _) ? "Has serverUrl, which the ACP server does not read; it needs url." : "Has no command or url."],
                        Mark = "not loaded"
                    };
            }
        }
    }

    private static string Names(JsonElement config, string property) =>
        config.TryGetProperty(property, out var map) && map.ValueKind == JsonValueKind.Object ? string.Join(", ", map.EnumerateObject().Select(pair => pair.Name)) : "";

    /// <summary>An address's scheme, host and port only: a user, password, path, query or fragment can hold a token.</summary>
    internal static string SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : "an address that is not http or https";

    /// <summary>Plugin bundles as the harness guide places them: <c>plugins/&lt;name&gt;/plugin.json</c> in the home's config and the project's .agents.</summary>
    public static IEnumerable<AcpChildItem> Plugins(AntigravityPlace place)
    {
        foreach (var (directory, scope) in new[] { (Path.Combine(place.Config, "plugins"), "user"), (Path.Combine(place.Folder, ".agents", "plugins"), "project") })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var bundle in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
            {
                var file = Path.Combine(bundle, "plugin.json");
                if (!File.Exists(file)) continue;
                string name = Path.GetFileName(bundle), description = "";
                if (Read(file) is { } document)
                    using (document)
                        if (document.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (document.RootElement.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } named) name = named;
                            if (document.RootElement.TryGetProperty("description", out var about) && about.ValueKind == JsonValueKind.String) description = about.GetString()!;
                        }
                yield return new("plugin", name, file, scope) { Detail = description.Length > 0 ? [Short(description)] : [], Mark = "not confirmed" };
            }
        }
    }

    /// <summary>A JSON file, or null when it is missing or not JSON (the agent skips such a file too).</summary>
    internal static JsonDocument? Read(string file)
    {
        if (!File.Exists(file)) return null;
        try { return JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }); }
        catch (JsonException) { return null; }
    }
}

/// <summary>The workspace's trust, as the agent keeps it in <c>&lt;home&gt;/antigravity-acp/trusted_workspaces.json</c> (<c>workspace_trust.py</c>).</summary>
internal static class AntigravityTrust
{
    public const string Trusted = "trusted", Untrusted = "untrusted", Unknown = "unknown";

    /// <summary>The agent's verdict for the folder (its real path), or trusted when the environment turns trust off.</summary>
    public static string Of(AntigravityPlace place)
    {
        if (place.TrustOff) return Trusted;
        var canonical = Canonical(place.Folder);
        if (AntigravityCapabilities.Read(Path.Combine(place.AcpDirectory, "trusted_workspaces.json")) is not { RootElement: { ValueKind: JsonValueKind.Object } root } document) return Unknown;
        using (document)
        {
            bool Listed(string key) => root.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array &&
                list.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == canonical);
            return Listed(Trusted) ? Trusted : Listed(Untrusted) ? Untrusted : Unknown;
        }
    }

    /// <summary>The folder's absolute real path, every symbolic link on the way resolved, as the agent compares it (Python's <c>realpath</c>).</summary>
    internal static string Canonical(string folder)
    {
        var full = Path.GetFullPath(folder);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            var next = Path.Combine(current, parts[index]);
            FileSystemInfo info = new DirectoryInfo(next);
            if (!info.Exists) return Path.Combine([next, .. parts[(index + 1)..]]);
            current = info.ResolveLinkTarget(true)?.FullName ?? next;
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}