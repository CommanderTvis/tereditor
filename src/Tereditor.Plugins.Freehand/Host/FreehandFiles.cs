using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Freehand.Host;

/// <summary>
/// What the Freehand child tells ACP's pane about one folder, read the way Freehand 0.1.5 reads it (<c>session.py</c>, <c>mcp.py</c>, <c>hooks.py</c>):
/// paths, names, descriptions and values only. Freehand's <c>auth.json</c> is never opened; the Account tab comes from <c>freehand status</c>.
/// </summary>
internal static class FreehandFiles
{
    /// <summary>Freehand reads at most this many characters of each instructions file (<c>context_block</c>).</summary>
    public const int MaxChars = 40000;

    public const string RunsFreely = "Freehand runs every command without asking. It has no sandbox and no approval prompt.";

    /// <summary>The repository root: the nearest folder up with <c>.git</c>, else the folder itself (Freehand asks git; this reads the disk only).</summary>
    public static string RootOf(string folder)
    {
        for (var at = new DirectoryInfo(folder); at is not null; at = at.Parent)
            if (Directory.Exists(Path.Combine(at.FullName, ".git")) || File.Exists(Path.Combine(at.FullName, ".git"))) return at.FullName;
        return folder;
    }

    public static JsonObject ReadConfig(string home)
    {
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config.json"))) as JsonObject ?? []; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Whether the user trusts the folder's project in Freehand (<c>projects</c> in config.json, keyed by repository root): true, false or null (not asked yet). Only the terminal interface asks; an ACP session loads no project files or skills until then.</summary>
    public static bool? Trust(JsonObject config, string folder) =>
        (config["projects"] as JsonObject)?[RootOf(folder)] is JsonValue value && value.TryGetValue<string>(out var level)
            ? level switch { "trusted" => true, "untrusted" => false, _ => null } : null;

    public static AcpChildAnswer Answer(AcpChildAsk ask, string home, string instructions, string hook, IReadOnlyList<AcpChildValue> account)
    {
        var config = ReadConfig(home);
        var trusted = Trust(config, ask.Folder) == true;
        return new(ask.QueryId)
        {
            Files = Context(ask.Folder, home, instructions, trusted),
            Offers = Offers(ask.Folder),
            Items = [.. Skills(ask.Folder, home, trusted), .. Servers(config, Path.Combine(home, "config.json")), .. Hooks(config, Path.Combine(home, "config.json"), hook)],
            Values = [.. Settings(config, home, ask.Folder), .. account],
            Notes = Gaps
        };
    }

    /// <summary>The instruction files a new session's first message carries, in Freehand's order: the home's AGENTS.md, then one per folder from the repository root down.</summary>
    public static IReadOnlyList<AcpChildFile> Context(string folder, string home, string instructions, bool trusted)
    {
        var files = new List<AcpChildFile>();
        if (File.Exists(instructions))
            files.Add(new("tereditor's instructions", instructions, "user", new FileInfo(instructions).Length)
            {
                Note = "tereditor's hook adds this to each session's system prompt. A chat gets this workspace's version; a terminal gets this file."
            });
        var user = Path.Combine(home, "AGENTS.md");
        if (File.Exists(user)) files.Add(Row(user, "user", ""));
        var root = RootOf(folder);
        var chain = new List<string>();
        for (var at = new DirectoryInfo(folder); at is not null; at = at.Parent)
        {
            chain.Add(at.FullName);
            if (string.Equals(at.FullName.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal)) break;
        }
        chain.Reverse();
        var untrusted = trusted ? "" : "Freehand reads this only in a folder you trust. A chat never asks; start Freehand in a terminal once to answer.";
        foreach (var directory in chain)
            if (new[] { "AGENTS.md", "CLAUDE.md" }.Select(name => Path.Combine(directory, name)).FirstOrDefault(System.IO.File.Exists) is { } found)
                files.Add(Row(found, "project", untrusted));
        return files;
    }

    private static AcpChildFile Row(string path, string scope, string note)
    {
        var size = new FileInfo(path).Length;
        var cut = size > MaxChars ? $"Freehand reads only the first {MaxChars:N0} characters." : "";
        return new(Path.GetFileName(path), path, scope, size) { Note = string.Join(' ', new[] { note, cut }.Where(text => text.Length > 0)) };
    }

    private static IReadOnlyList<AcpChildOffer> Offers(string folder) =>
        System.IO.File.Exists(Path.Combine(folder, "AGENTS.md")) || System.IO.File.Exists(Path.Combine(folder, "CLAUDE.md")) ? []
            : [new("Create AGENTS.md", "Freehand reads AGENTS.md (or CLAUDE.md) in each folder from the repository root down.", Path.Combine(folder, "AGENTS.md"))];

    /// <summary>Skills: <c>&lt;home&gt;/skills</c>, then in a trusted folder <c>.agents/skills</c> and <c>.freehand/skills</c> of the repository root and the folder; a later one replaces an earlier one of the same name.</summary>
    public static IReadOnlyList<AcpChildItem> Skills(string folder, string home, bool trusted)
    {
        var found = new Dictionary<string, AcpChildItem>(StringComparer.Ordinal);
        var places = new List<(string Path, string Scope)> { (Path.Combine(home, "skills"), "user") };
        foreach (var basePath in new[] { RootOf(folder), folder }.Distinct(StringComparer.Ordinal))
            places.AddRange([(Path.Combine(basePath, ".agents", "skills"), "project"), (Path.Combine(basePath, ".freehand", "skills"), "project")]);
        foreach (var (directory, scope) in places)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var skill in Directory.EnumerateFiles(directory, "SKILL.md", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1 }).Order(StringComparer.Ordinal))
            {
                var meta = FrontMatter(skill);
                var name = meta.GetValueOrDefault("name") is { Length: > 0 } named ? named : Path.GetFileName(Path.GetDirectoryName(skill)!);
                found[name] = new("skill", name, skill, scope)
                {
                    Detail = meta.GetValueOrDefault("description") is { Length: > 0 } description ? [description.Length > 500 ? description[..500] : description] : [],
                    Mark = scope == "project" && !trusted ? "needs trust" : ""
                };
            }
        }
        return [.. found.Values];
    }

    /// <summary>The <c>key: value</c> lines between the opening <c>---</c> lines, as Freehand's <c>front_matter</c> reads them (name and description only matter).</summary>
    private static Dictionary<string, string> FrontMatter(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines;
        try
        {
            var text = System.IO.File.ReadAllText(path);
            lines = (text.Length > 8000 ? text[..8000] : text).Split('\n');
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return values; }
        if (lines.Length == 0 || lines[0].Trim() != "---") return values;
        string? key = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.Trim() == "---") break;
            if (key is not null && line.Length > 0 && line[0] is ' ' or '\t') { values[key] = (values[key] + " " + line.Trim()).Trim(); continue; }
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.TrimStart().StartsWith('#')) continue;
            key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            values[key] = value is ">" or "|" or ">-" or "|-" ? "" : value.Trim('"', '\'');
        }
        return values;
    }

    /// <summary>The home's MCP servers: the program or the address's scheme, host and port, and the names of the variables or headers; never an argument, a value or a path.</summary>
    public static IReadOnlyList<AcpChildItem> Servers(JsonObject config, string path)
    {
        if (config["mcp_servers"] is not JsonObject servers) return [];
        var items = new List<AcpChildItem>();
        foreach (var (name, node) in servers)
        {
            if (node is not JsonObject server) continue;
            var detail = new List<string>();
            if (Text(server["url"]) is { Length: > 0 } url)
            {
                detail.Add(Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}" : "an address");
                if (server["headers"] is JsonObject headers && headers.Count > 0) detail.Add("Headers: " + string.Join(", ", headers.Select(pair => pair.Key)));
            }
            else if (Text(server["command"]) is { Length: > 0 } command)
            {
                detail.Add(name == FreehandHome.ServerName ? "tereditor's tools for this session (tereditor keeps this entry)" : "Runs " + Path.GetFileName(command));
                if (server["env"] is JsonObject env && env.Count > 0 && name != FreehandHome.ServerName) detail.Add("Variables: " + string.Join(", ", env.Select(pair => pair.Key)));
            }
            else continue;
            items.Add(new("mcp", name, path, "user") { Detail = detail });
        }
        return items;
    }

    /// <summary>The home's hooks: the event and the program only (the first word of the command), never its arguments.</summary>
    public static IReadOnlyList<AcpChildItem> Hooks(JsonObject config, string path, string hook)
    {
        if (config["hooks"] is not JsonObject hooks) return [];
        var items = new List<AcpChildItem>();
        foreach (var (eventName, node) in hooks)
        {
            var entries = node switch { JsonArray list => list.ToArray(), JsonNode one => [one], _ => [] };
            foreach (var entry in entries)
            {
                var command = Text(entry) ?? Text((entry as JsonObject)?["command"]);
                if (command is not { Length: > 0 }) continue;
                var first = command.Trim().Split(' ', 2)[0].Trim('\'', '"');
                var ours = first == hook;
                items.Add(new("hook", eventName, path, "user") { Detail = [$"Runs {Path.GetFileName(first)}" + (ours ? " (tereditor's: adds its instructions to the session)" : "")] });
            }
        }
        return items;
    }

    /// <summary>The Settings tab: what new sessions use, from the home's config.json, and the folder's trust.</summary>
    public static IReadOnlyList<AcpChildValue> Settings(JsonObject config, string home, string folder)
    {
        var file = Path.Combine(home, "config.json");
        string Value(string key) => Text(config[key]) ?? "";
        var values = new List<AcpChildValue>
        {
            new("settings", "Home", home) { Path = home, Note = "tereditor's Freehand home. Your own ~/.freehand is not used." },
            new("settings", "Provider", Value("provider") is { Length: > 0 } provider ? provider : "openai-responses (Freehand's default)") { Path = file },
            new("settings", "Model", Value("model") is { Length: > 0 } model ? model : "Freehand's default") { Path = file },
        };
        if (Value("reasoning_effort") is { Length: > 0 } effort) values.Add(new("settings", "Reasoning effort", effort) { Path = file });
        if (Value("api_base") is { Length: > 0 } baseUrl && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            values.Add(new("settings", "API address", $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}") { Path = file });
        values.Add(new("settings", "This project", Trust(config, folder) switch { true => "Trusted", false => "Not trusted", null => "Not asked yet" })
        {
            Path = file,
            Note = "Freehand loads a project's AGENTS.md and skills only when you trust it."
        });
        values.Add(new("settings", "Commands", "Run without asking") { Note = RunsFreely });
        return values;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>What Freehand cannot do that the Claude Code plugin can, or what is not confirmed, by tab.</summary>
    public static IReadOnlyList<AcpChildNote> Gaps { get; } =
    [
        new("context", "Freehand puts these files in the first message of a session, not in the system prompt. Files they import are not listed."),
        new("capabilities", RunsFreely + " Freehand has one tool, bash: it reaches MCP servers through `freehand mcp` commands, so the agent decides when to list and call tereditor's tools."),
        new("capabilities", "tereditor cannot turn these on or off. Edit the files, or use `freehand mcp` and `freehand skills` in a terminal."),
        new("settings", "Shown, never changed. Freehand changes its own settings when you pick a model or trust a folder in its terminal interface."),
        new("account", "Freehand keeps its sign-in in tereditor's Freehand home. A sign-in of your own Freehand does not count there. Settings › Freehand shows the command that signs in."),
        new("account", "No usage or quota numbers: Freehand's ACP server sends none.")
    ];
}