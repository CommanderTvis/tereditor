using System.Text.RegularExpressions;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// Which settings entries turn off a Context row, read from the snapshot's <see cref="ClaudeConfigSnapshot.Denials"/>.
/// "Denied" comes only from settings; whether <c>/context</c> still lists the item is a separate fact, so a denied row stays
/// listed either way. Rule forms: a bare tool name, <c>mcp__server</c>, <c>mcp__server__*</c>, <c>mcp__server__tool</c>,
/// any of these with <c>*</c> wildcards, bare <c>Skill</c>, and <c>Skill(name)</c>, <c>Skill(plugin:name)</c>,
/// <c>Skill(name *)</c> or <c>Skill(pattern*)</c>.
/// </summary>
/// <remarks>
/// Checked against claude 2.1.332: bare <c>Skill</c>, <c>Skill(*)</c> and an override of <c>off</c> or <c>user-invocable-only</c> drop
/// a skill from <c>/context</c>; <c>name-only</c>, <c>Skill(name)</c> and other skill patterns leave it listed. A newer CLI may drop those too.
/// </remarks>
internal sealed class ClaudeDenials(IReadOnlyList<ClaudeDenial> denials, IReadOnlyList<ClaudeSkillFile> skillFiles)
{
    public static readonly ClaudeDenials None = new([], []);

    public static ClaudeDenials From(ClaudeConfigSnapshot? snapshot) => snapshot is null ? None : new(snapshot.Denials, snapshot.Skills);

    public IReadOnlyList<ClaudeDenial> All => denials;

    /// <summary>The user's and the project's skill and command files.</summary>
    public IReadOnlyList<ClaudeSkillFile> SkillFiles => skillFiles;

    /// <summary>
    /// The key <c>skillOverrides</c> uses for a skill <c>/context</c> lists by <paramref name="name"/>: a skill folder's
    /// name when its SKILL.md names it otherwise, else the name itself (a command's path, a bundled skill).
    /// </summary>
    public string OverrideKey(string name, string? source = null) =>
        (skillFiles.FirstOrDefault(file => file.Name == name && ScopeSource(file.Scope) == source) ?? skillFiles.FirstOrDefault(file => file.Name == name))?.Key ?? name;

    /// <summary>The Source <c>/context</c> prints for a skill of this scope: "User" or "Project".</summary>
    public static string ScopeSource(ClaudeConfigScope scope) => scope.Name() is { Length: > 0 } name ? char.ToUpperInvariant(name[0]) + name[1..] : "";

    // The three lists that name an MCP server; a skill override names a skill, never a server.
    private static bool IsServerList(ClaudeDenial denial) =>
        denial.Kind is ClaudeDenialKind.DeniedMcpServer or ClaudeDenialKind.DisabledMcpjsonServer or ClaudeDenialKind.DisabledMcpServer;

    /// <summary>The skill's name as <c>/context</c> lists it, for a <c>skillOverrides</c> key.</summary>
    public string SkillName(string overrideKey) => skillFiles.FirstOrDefault(file => file.Key == overrideKey)?.Name ?? overrideKey;

    /// <summary>What hides the skill from Claude. <c>skillOverrides</c> skips a plugin's skills, so only rules reach those.</summary>
    public IReadOnlyList<ClaudeDenial> Skill(string name, bool plugin, string? source = null)
    {
        var key = OverrideKey(name, source);
        return [.. denials.Where(denial => denial.Kind switch
        {
            ClaudeDenialKind.Rule => SkillRuleMatches(denial.Rule, name),
            ClaudeDenialKind.SkillOverride => !plugin && denial.Rule == key,
            _ => false
        })];
    }

    /// <summary>What turns off every tool of the server, or stops it connecting.</summary>
    public IReadOnlyList<ClaudeDenial> Server(string server) =>
        [.. denials.Where(denial => denial.Kind == ClaudeDenialKind.Rule ? ServerRuleMatches(denial.Rule, server) : IsServerList(denial) && denial.Rule == server)];

    /// <summary>What hides one MCP tool (its server's denials included) or one built-in tool.</summary>
    public IReadOnlyList<ClaudeDenial> Tool(string tool, string? server = null) =>
        [.. denials.Where(denial => denial.Kind == ClaudeDenialKind.Rule ? ToolRuleMatches(denial.Rule, tool) : server is not null && IsServerList(denial) && denial.Rule == server)];

    /// <summary>The skill a rule or override names outright (no wildcard), so a bundled skill shows even when no run listed it.</summary>
    public IEnumerable<string> NamedSkills()
    {
        foreach (var denial in denials)
            if (denial.Kind == ClaudeDenialKind.SkillOverride) yield return SkillName(denial.Rule);
            else if (denial.Kind == ClaudeDenialKind.Rule && SkillArgument(denial.Rule) is { } inner && !inner.Contains('*')) yield return inner;
    }

    /// <summary>The servers a denial names outright: server lists, and <c>mcp__server</c> or <c>mcp__server__*</c> rules (by tool prefix).</summary>
    public IEnumerable<string> NamedServers()
    {
        foreach (var denial in denials)
        {
            if (IsServerList(denial)) { yield return denial.Rule; continue; }
            if (denial.Kind != ClaudeDenialKind.Rule) continue;
            if (!denial.Rule.StartsWith("mcp__", StringComparison.Ordinal)) continue;
            var rest = denial.Rule[5..];
            if (rest.EndsWith("__*", StringComparison.Ordinal)) rest = rest[..^3];
            if (rest.Length > 0 && !rest.Contains('*') && !rest.Contains('(') && !rest.Contains("__", StringComparison.Ordinal)) yield return rest;
        }
    }

    /// <summary>The MCP tools a rule names outright, as full tool names.</summary>
    public IEnumerable<string> NamedTools() =>
        denials.Where(denial => denial.Kind == ClaudeDenialKind.Rule && denial.Rule.StartsWith("mcp__", StringComparison.Ordinal) &&
            !denial.Rule.Contains('*') && denial.Rule.IndexOf("__", 5, StringComparison.Ordinal) > 5).Select(denial => denial.Rule);

    // "Skill(x)" gives "x"; a bare "Skill" gives "*", every skill.
    private static string? SkillArgument(string rule) =>
        rule == "Skill" ? "*" : rule.StartsWith("Skill(", StringComparison.Ordinal) && rule.EndsWith(')') ? rule[6..^1].Trim() : null;

    internal static bool SkillRuleMatches(string rule, string name)
    {
        if (SkillArgument(rule) is not { } inner) return false;
        // "name *" is the skill run with any arguments; "plugin:*" the old prefix form, which the glob covers.
        if (inner.EndsWith(" *", StringComparison.Ordinal)) inner = inner[..^2].TrimEnd();
        return Glob(inner, name);
    }

    // A rule with a specifier, like Bash(rm *), limits a call and leaves the tool in Claude's context.
    internal static bool ToolRuleMatches(string rule, string tool) =>
        !rule.Contains('(') && (Glob(rule, tool) || rule.StartsWith("mcp__", StringComparison.Ordinal) && !rule.Contains('*') &&
            rule.IndexOf("__", 5, StringComparison.Ordinal) < 0 && tool.StartsWith(rule + "__", StringComparison.Ordinal));

    // A rule covers the whole server when it is mcp__server, or ends in a single "*" whose literal start the server's prefix begins with.
    internal static bool ServerRuleMatches(string rule, string server)
    {
        if (rule.Contains('(')) return false;
        var prefix = ClaudeConfigPanel.ServerToolPrefix(server);
        if (rule == prefix) return true;
        var star = rule.IndexOf('*');
        return star == rule.Length - 1 && (prefix + "__").StartsWith(rule[..star], StringComparison.Ordinal);
    }

    private static bool Glob(string pattern, string value) =>
        pattern.Contains('*') ? Regex.IsMatch(value, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.CultureInvariant)
            : pattern == value;

    /// <summary>The settings scope the pane writes for a denial it can remove, or null for one it only points at.</summary>
    public static ClaudeWritableScope? WritableScope(ClaudeDenial denial) => denial.ReadOnly ? null : denial.Origin.Scope switch
    {
        ClaudeConfigScope.User => ClaudeWritableScope.User,
        ClaudeConfigScope.Project => ClaudeWritableScope.Project,
        ClaudeConfigScope.Local => ClaudeWritableScope.Local,
        _ => null
    };

    /// <summary>The edit that removes exactly this entry, in the file that holds it; null when the pane cannot remove it.</summary>
    public static ClaudeEdit? Removal(ClaudeDenial denial) => WritableScope(denial) is null ? null : denial.Kind switch
    {
        ClaudeDenialKind.Rule => new DenyToolEdit(denial.Rule, false),
        ClaudeDenialKind.SkillOverride => new SkillEdit(denial.Rule, true),
        ClaudeDenialKind.DeniedMcpServer => new McpEdit(denial.Rule, true),
        _ => null
    };

    /// <summary>"Skill(*) in project settings", for a tooltip or a menu entry.</summary>
    public static string Describe(ClaudeDenial denial)
    {
        var what = denial.Kind switch
        {
            ClaudeDenialKind.Rule => $"the deny rule {denial.Rule}",
            ClaudeDenialKind.SkillOverride => $"skillOverrides \"{denial.Rule}\": \"{denial.Value}\"",
            ClaudeDenialKind.DeniedMcpServer => $"deniedMcpServers \"{denial.Rule}\"",
            ClaudeDenialKind.DisabledMcpjsonServer => $"disabledMcpjsonServers \"{denial.Rule}\"",
            _ => $"/mcp, which turned \"{denial.Rule}\" off for this project"
        };
        var where = denial.Kind == ClaudeDenialKind.DisabledMcpServer ? "~/.claude.json" : $"{denial.Origin.Scope.Name()} settings";
        return $"{what} in {where}";
    }
}