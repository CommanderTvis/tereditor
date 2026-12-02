using System.Text.Json;
using System.Text.RegularExpressions;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>Where a set key sits in the Settings tab: alone under its title, or as a line of a family block.</summary>
/// <param name="Group">The family's key prefix, or null for a key shown on its own.</param>
/// <param name="Title">The row's hand-written title, or the line's label (a model's name, a variable, a plugin); null when nobody wrote one, and the heading is then the exact key.</param>
/// <param name="Detail">The field of the label's thing that is set ("Effort"), shown muted after the label.</param>
/// <param name="CodeTitle">The label is a name people type exactly (an environment variable), drawn in the code font.</param>
internal sealed record ClaudeSettingPlace(string? Group, string? Title, string? Detail, bool CodeTitle);

/// <summary>
/// Plain words for Claude Code's settings keys and values. Keys arrive flattened (<c>modelSettings.claude-opus-5-5.effortLevel</c>)
/// with their JSON key path; families of keys (per-model settings, environment variables, permissions, hooks, plugins,
/// marketplaces, skill overrides, MCP approvals and any object such as sandbox or statusLine) become one block each, a key
/// with no dot a row of its own. Display only: edits, removals, copies and the filter keep the exact key.
/// </summary>
internal static partial class ClaudeSettingWords
{
    /// <summary>The MCP keys that sit at the top level of a settings file but read as one family.</summary>
    private static readonly HashSet<string> McpKeys = new(StringComparer.Ordinal)
    {
        "enableAllProjectMcpServers", "enabledMcpjsonServers", "disabledMcpjsonServers", "allowedMcpServers", "deniedMcpServers"
    };

    private const string McpGroup = "mcp";

    /// <summary>The titles written by hand, the only titles a row has; for the check that none restates its key.</summary>
    internal static IReadOnlyDictionary<string, string> WrittenTitles => Titles;

    // Titles for keys whose generic words read badly or hide what the value means.
    private static readonly Dictionary<string, string> Titles = new(StringComparer.Ordinal)
    {
        ["alwaysThinkingEnabled"] = "Extended thinking",
        ["cleanupPeriodDays"] = "Keep transcripts (days)",
        ["includeCoAuthoredBy"] = "Co-Authored-By trailer",
        ["forceLoginMethod"] = "Sign-in method",
        ["tui"] = "Screen mode",
        ["editorMode"] = "Editor keys",
        ["viewMode"] = "Transcript view",
        ["voiceEnabled"] = "Voice dictation",
        ["preferredNotifChannel"] = "Notifications",
        ["askUserQuestionTimeout"] = "Unanswered question timeout",
        ["teammateMode"] = "Teammate display",
        ["skipDangerousModePermissionPrompt"] = "Skip the bypass mode warning",
        ["awaySummaryEnabled"] = "Session recap",
        ["bashOutputMaxChars"] = "Command output limit (characters)",
        ["availableModels"] = "Models people can pick",
        ["agent"] = "Start as agent",
        // Titles written by hand from each key's description. A key whose plain title would only restate it has none: it shows its exact key.
        ["agentPushNotifEnabled"] = "Phone notifications from Claude",
        ["inputNeededNotifEnabled"] = "Phone alert when Claude needs you",
        ["autoDreamEnabled"] = "Tidy memory in the background",
        ["allowAllClaudeAiMcps"] = "Claude.ai connectors with managed MCP",
        ["appendPlugins"] = "Organization mods run last",
        ["prependPlugins"] = "Organization mods run first",
        ["autoMode.classifyAllShell"] = "Check every shell command",
        ["availableModelsMatch"] = "Match exact model versions",
        ["axScreenReader"] = "Screen reader output",
        ["bashEditDiffEnabled"] = "Record files Bash changes",
        ["claudeMd"] = "Organization CLAUDE.md",
        ["claudeMdExcludes"] = "Skipped CLAUDE.md files",
        ["crossSessionInbound"] = "Messages from other sessions",
        ["desktopSessionCleanupPeriodDays"] = "Keep desktop transcripts (days)",
        ["dialogExpiry"] = "Dialog answer time limit",
        ["disableDeepLinkRegistration"] = "Turn off claude-cli:// links",
        ["emojiCompletionEnabled"] = "Emoji suggestions",
        ["enforceAvailableModels"] = "Keep default model in allowlist",
        ["fastModePerSessionOptIn"] = "Ask for fast mode each session",
        ["footerLinksRegexes"] = "Footer link patterns",
        ["forceLoginGatewayUrl"] = "Required sign-in gateway URL",
        ["forceLoginOrgUUID"] = "Required organization ID",
        ["forceRemoteSettingsRefresh"] = "Wait for managed settings at start",
        ["gcpAuthRefresh"] = "Google Cloud sign-in command",
        ["httpHookAllowedEnvVars"] = "Variables HTTP hooks may send",
        ["idleCompaction"] = "Compact while you are away",
        ["isolatePeerMachines"] = "Ask before messaging other machines",
        ["managedSourcesBehavior"] = "How managed sources combine",
        ["parentSettingsBehavior"] = "Host limits on managed settings",
        ["maxEffortLevel"] = "Highest effort allowed",
        ["maxProseWidth"] = "Reply text width limit",
        ["minimumVersion"] = "Oldest version for updates",
        ["otelHeadersHelper"] = "Telemetry headers command",
        ["permissions.blockReadsOutsideWorkingDirectories"] = "Block reads outside project folders",
        ["permissions.blockWritesOutsideWorkingDirectories"] = "Block writes outside project folders",
        ["pluginConfigs"] = "Saved plugin options",
        ["pluginSuggestionMarketplaces"] = "Marketplaces for plugin tips",
        ["policyHelper.refreshIntervalMs"] = "Refresh interval (milliseconds)",
        ["policyHelper.timeoutMs"] = "Wait time (milliseconds)",
        ["processWrapper"] = "Launcher for background processes",
        ["promptCacheTtl"] = "Prompt cache lifetime",
        ["subagentPromptCacheTtl"] = "Subagent prompt cache lifetime",
        ["prStatusFooterEnabled"] = "Pull request status badge",
        ["prUrlTemplate"] = "Pull request link template",
        ["remote.defaultEnvironmentId"] = "Default cloud environment",
        ["respondToBashCommands"] = "Reply after ! commands",
        ["sandbox.autoAllowBashIfSandboxed"] = "Skip prompts for sandboxed commands",
        ["sandbox.bwrapPath"] = "Bubblewrap path",
        ["sandbox.socatPath"] = "Proxy relay (socat) path",
        ["sandbox.credentials.awsPairs"] = "Credentials › AWS key pairs",
        ["sandbox.credentials.envVars"] = "Credentials › Environment variables",
        ["sandbox.credentials.sigv4"] = "Credentials › AWS signed requests",
        ["sandbox.credentials.allowPlaintextInject"] = "Credentials › Use on plain HTTP",
        ["sandbox.enableWeakerNestedSandbox"] = "Weaker sandbox in containers",
        ["sandbox.network.allowMachLookup"] = "Network › Allow macOS services",
        ["sandbox.network.tlsTerminate"] = "Network › Read HTTPS traffic",
        ["showClearContextOnPlanAccept"] = "Offer to clear context after a plan",
        ["skillListingBudgetFraction"] = "Skill list context share",
        ["skillListingMaxDescChars"] = "Skill description limit (characters)",
        ["skipWebFetchPreflight"] = "Skip the web fetch host check",
        ["sshConfigs"] = "Desktop SSH connections",
        ["sshHostCommands"] = "SSH hosts from a command",
        ["strictKnownMarketplaces"] = "Allowed plugin marketplaces",
        ["strictPluginOnlyCustomization"] = "Plugins only",
        ["syncClaudeAiPlugins"] = "Plugins from claude.ai",
        ["syncClaudeAiSkills"] = "Skills from claude.ai",
        ["taskOutputMaxChars"] = "Task output limit (characters)",
        ["terminalTitleFromRename"] = "Tab title follows rename",
        ["vimInsertModeRemaps"] = "Vim insert shortcuts",
        ["wheelScrollAccelerationEnabled"] = "Fast mouse-wheel scrolling",
        ["workflowKeywordTriggerEnabled"] = "Start workflows with a keyword",
        ["workflowSizeGuideline"] = "Workflow agent count",
        ["worktree.baseRef"] = "Branch start point",
        ["worktree.bgIsolation"] = "Isolate background sessions",
        ["worktree.sparsePaths"] = "Folders to check out",
        ["worktree.symlinkDirectories"] = "Linked large folders",
        ["wslInheritsWindowsSettings"] = "WSL uses Windows policy",
        // Families and their fields.
        ["env"] = "Environment variables",
        ["extraKnownMarketplaces"] = "Plugin marketplaces",
        [McpGroup] = "MCP servers from .mcp.json",
        ["permissions.ask"] = "Ask first",
        ["permissions.defaultMode"] = "Starting mode",
        ["permissions.additionalDirectories"] = "Extra folders",
        ["permissions.disableBypassPermissionsMode"] = "Block bypass mode",
        ["attribution.commit"] = "Commit trailer",
        ["attribution.pr"] = "Pull request line",
        ["enableAllProjectMcpServers"] = "Approve every server",
        ["enabledMcpjsonServers"] = "Approved servers",
        ["disabledMcpjsonServers"] = "Rejected servers",
        ["allowedMcpServers"] = "Allowlist",
        ["deniedMcpServers"] = "Denylist"
    };

    private static readonly Dictionary<string, string> ModelFields = new(StringComparer.Ordinal)
    {
        ["maxEffortLevel"] = "Effort cap"
    };

    private static readonly Dictionary<string, string> HookEvents = new(StringComparer.Ordinal)
    {
        ["PreToolUse"] = "Before a tool runs",
        ["PostToolUse"] = "After a tool runs",
        ["PostToolUseFailure"] = "After a tool fails",
        ["UserPromptSubmit"] = "When you send a prompt",
        ["Notification"] = "On a notification",
        ["Stop"] = "When Claude stops",
        ["SubagentStart"] = "When a subagent starts",
        ["SubagentStop"] = "When a subagent stops",
        ["SessionStart"] = "When a session starts",
        ["SessionEnd"] = "When a session ends",
        ["PreCompact"] = "Before compacting",
        ["PermissionRequest"] = "On a permission request"
    };

    // Words for values of keys whose set is closed but whose generic words mislead.
    private static readonly Dictionary<string, string> SkillModes = new(StringComparer.Ordinal)
    {
        ["on"] = "On",
        ["name-only"] = "Name only",
        ["user-invocable-only"] = "Only when you call it",
        ["off"] = "Off"
    };

    private static readonly Dictionary<string, string> SourceKinds = new(StringComparer.Ordinal)
    {
        ["github"] = "GitHub",
        ["git"] = "Git",
        ["directory"] = "Folder",
        ["url"] = "Web address",
        ["npm"] = "npm",
        ["file"] = "File"
    };

    private static readonly HashSet<string> CodeValues = new(StringComparer.Ordinal)
    {
        "apiKeyHelper", "awsAuthRefresh", "awsCredentialExport", "otelHeadersHelper", "statusLine.command", "autoMemoryDirectory",
        "permissions.allow", "permissions.ask", "permissions.deny", "permissions.additionalDirectories", "attribution.commit", "attribution.pr"
    };

    /// <summary>The key path the snapshot carries, so names with dots (a plugin, a model id) stay one segment.</summary>
    public static IReadOnlyList<string> PathOf(ClaudeSettingValue entry) => entry.Origin.KeyPath is { Count: > 0 } path ? path : entry.Key.Split('.');

    public static ClaudeSettingPlace Place(ClaudeSettingValue entry)
    {
        var path = PathOf(entry);
        var key = entry.Key;
        if (path.Count == 1) return McpKeys.Contains(key) ? new(McpGroup, Titles[key], null, false) : new(null, Titles.GetValueOrDefault(key), null, false);
        var head = path[0];
        var rest = path.Skip(1).ToArray();
        // A line without a written title is labeled with the rest of its exact key, in the code font.
        var tail = string.Join('.', rest);
        return head switch
        {
            "modelSettings" => new(head, ModelName(rest[0]), rest.Length > 1 ? string.Join(" › ", rest.Skip(1).Select(field => ModelFields.GetValueOrDefault(field) ?? field)) : null, false),
            "env" when rest.Length == 1 => new(head, rest[0], null, true),
            "hooks" when rest.Length == 1 => HookEvents.TryGetValue(rest[0], out var hook) ? new(head, hook, null, false) : new(head, rest[0], null, true),
            "enabledPlugins" when rest.Length == 1 => PluginPlace(rest[0]),
            "skillOverrides" when rest.Length == 1 => new(head, rest[0], null, false),
            "extraKnownMarketplaces" => new(head, rest[0], rest.Length > 1 ? MarketplaceField(rest.Skip(1).ToArray()) : null, false),
            _ => Titles.TryGetValue(key, out var written) ? new(head, written, null, false) : new(head, tail, null, true)
        };
    }

    private static ClaudeSettingPlace PluginPlace(string id)
    {
        var at = id.LastIndexOf('@');
        return at > 0 ? new("enabledPlugins", id[..at], "from " + id[(at + 1)..], false) : new("enabledPlugins", id, null, false);
    }

    private static string MarketplaceField(string[] field) => string.Join(".", field) switch
    {
        "source.source" => "Source",
        "source.repo" => "Repository",
        "source.path" => "Folder",
        "source.url" => "Address",
        "source.ref" => "Branch or tag",
        _ => string.Join(".", field)
    };

    /// <summary>The family block's title for a group key.</summary>
    public static string? GroupTitle(string group) => Titles.GetValueOrDefault(group);

    /// <summary>What a family block says once: the reference's summary for the family, or for MCP approvals a sentence of its own.</summary>
    public static string? GroupDescription(string group) => group == McpGroup
        ? "Which servers in the project's .mcp.json Claude Code may start, and which servers people may add."
        : ClaudeSettingsReference.NoteFor(group)?.Summary;

    public static string? GroupDocs(string group, IEnumerable<ClaudeSettingValue> lines) =>
        group == McpGroup ? lines.Select(line => ClaudeSettingsReference.Url(line.Key)).FirstOrDefault(url => url is not null) : ClaudeSettingsReference.Url(group);


    /// <summary>
    /// How a text value reads: a model id as the model's name, a skill mode or marketplace source kind in words, a value
    /// of a documented closed set as its word; anything else (commands, paths, names, free text) keeps its spelling.
    /// </summary>
    public static Func<string, string>? Words(ClaudeSettingValue entry)
    {
        var path = PathOf(entry);
        var key = entry.Key;
        if (key is "model" or "advisorModel" or "availableModels") return ModelName;
        if (path[0] == "skillOverrides") return value => SkillModes.GetValueOrDefault(value) ?? value;
        if (path[0] == "extraKnownMarketplaces" && path[^1] == "source") return value => SourceKinds.GetValueOrDefault(value) ?? value;
        if (key == "statusLine.type") return SettingWords.Choice;
        if (key == "permissions.disableBypassPermissionsMode") return value => value == "disable" ? "Turned off" : value;
        if (key == "disableAutoMode") return value => value == "disable" ? "Turned off" : value;
        if (ClaudeSettingSuggestions.For(key) is { } choices) return value => choices.Contains(value) ? SettingWords.Choice(value) : value;
        return null;
    }

    /// <summary>Text people type exactly (commands, paths, permission rules, variables) is drawn in the code font.</summary>
    public static bool IsCode(ClaudeSettingValue entry)
    {
        var path = PathOf(entry);
        if (CodeValues.Contains(entry.Key) || path[0] is "env" or "hooks") return true;
        if (path[0] == "sandbox" && entry.Value.ValueKind == JsonValueKind.Array) return true;
        return entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is { } text && (text.Contains('/') || text.Contains('\\') || text.Contains('$'));
    }

    /// <summary>A hook event's matcher groups as pairs: which tools (or "Every tool"), then each command, address or prompt it runs.</summary>
    public static IReadOnlyList<(string Name, JsonElement Value)>? HookPairs(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return null;
        var pairs = new List<(string, JsonElement)>();
        foreach (var group in value.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("hooks", out var hooks) || hooks.ValueKind != JsonValueKind.Array) return null;
            var matcher = group.TryGetProperty("matcher", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } text ? text : "Every tool";
            foreach (var hook in hooks.EnumerateArray())
            {
                if (hook.ValueKind != JsonValueKind.Object) return null;
                var run = new[] { "command", "url", "prompt" }.Select(name => hook.TryGetProperty(name, out var part) ? part : default)
                    .FirstOrDefault(part => part.ValueKind == JsonValueKind.String);
                if (run.ValueKind != JsonValueKind.String) return null;
                pairs.Add((matcher, run));
            }
        }
        return pairs;
    }

    [GeneratedRegex(@"^claude-(?:(?<family>fable|opus|sonnet|haiku)-(?<major>\d+)(?:-(?<minor>\d{1,2}))?|(?<major>\d+)(?:-(?<minor>\d{1,2}))?-(?<family>fable|opus|sonnet|haiku))(?:-(?<date>\d{8}))?(?<tail>\[1m\])?$")]
    private static partial Regex ModelId();

    /// <summary>
    /// A model id or alias as people say it: <c>claude-fable-5-1</c> reads "Fable 5.1", <c>claude-3-5-sonnet-20241022</c>
    /// "Sonnet 3.5", <c>opus[1m]</c> "Opus (1M context)", <c>opusplan</c> "Opus plan mode". Anything else is returned as written.
    /// </summary>
    private static string Capital(string word) => char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();

    public static string ModelName(string id)
    {
        if (id.EndsWith("[1m]", StringComparison.OrdinalIgnoreCase)) return ModelName(id[..^4]) + " (1M context)";
        if (id is "fable" or "opus" or "sonnet" or "haiku" or "default" or "best") return Capital(id);
        if (id == "opusplan") return "Opus plan mode";
        var match = ModelId().Match(id);
        if (!match.Success) return id;
        var family = Capital(match.Groups["family"].Value);
        var version = match.Groups["minor"].Success ? $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}" : match.Groups["major"].Value;
        return $"{family} {version}";
    }
}