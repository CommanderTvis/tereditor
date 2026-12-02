using System.Text.Json;

using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>
/// The layered keys as the kit's setting rows, read as words: a top-level key alone under its plain title, a table
/// (<c>features</c>, <c>tui</c>) or a named family (<c>profiles.&lt;name&gt;</c>, <c>projects.&lt;path&gt;</c>,
/// <c>model_providers.&lt;name&gt;</c>) as one block with a compact line per key. A value of an editable type opens the
/// shared value dialog (in choice mode for an enum key) and saves directly; "Add a setting" offers only the reference's documented keys.
/// </summary>
public static class CodexSettingsSurface
{
    public delegate void Save(CodexWritableScope scope, IReadOnlyList<string> keyPath, JsonElement? value);

    private const string DocsTitle = "What this setting does, in Codex's configuration reference";

    private static string Show(JsonElement value) => JsonSerializer.Serialize(value, CodexUIJson.Relaxed.JsonElement);

    private static ValueShape? Shape(string key) => CodexConfigDocs.ValueShape(key) switch
    {
        CodexValueShape.Text => ValueShape.Text,
        CodexValueShape.Number => ValueShape.Number,
        CodexValueShape.Switch => ValueShape.Switch,
        CodexValueShape.List => ValueShape.List,
        _ => null
    };

    // Tables whose second segment is a name: profiles, projects and every documented `<name>` family.
    private static readonly HashSet<string> Named = new([.. CodexConfigKeys.All.Select(pair => pair.Key.Split('.'))
        .Where(parts => parts.Length > 1 && parts[1].StartsWith('<')).Select(parts => parts[0]), "profiles"], StringComparer.Ordinal);

    // Titles written by hand for the last segment of a key, only where a plain title says more than the key does (an
    // abbreviation, a unit, jargon). A key with none shows its exact key. The reference's prose stays with OpenAI, so
    // these come from the key's own meaning, not from a local description.
    internal static readonly Dictionary<string, string> Titles = new(StringComparer.Ordinal)
    {
        ["notify"] = "Notification command",
        ["file_opener"] = "Open file links in",
        ["project_doc_fallback_filenames"] = "Fallback instruction files",
        ["project_doc_max_bytes"] = "Instruction size limit (bytes)",
        ["tui"] = "Terminal screen",
        ["otel"] = "OpenTelemetry",
        ["marketplaces"] = "Plugin marketplaces",
        ["openai_base_url"] = "OpenAI API address",
        ["chatgpt_base_url"] = "ChatGPT address",
        ["oss_provider"] = "Local model provider",
        ["model_auto_compact_token_limit"] = "Compaction limit (tokens)",
        ["model_auto_compact_token_limit_scope"] = "Compaction limit scope",
        ["mcp_elicitations"] = "MCP questions",
        ["exclude_tmpdir_env_var"] = "Exclude the TMPDIR folder",
        ["exclude_slash_tmp"] = "Exclude the /tmp folder",
        ["bundle_ids"] = "macOS app IDs",
        ["aumids"] = "Windows app IDs",
        ["exes"] = "Windows programs",
        ["log_dir"] = "Log folder",
        ["sqlite_home"] = "Database folder",
        ["max_context_tokens"] = "Context limit (tokens)",
        ["destructive_enabled"] = "Allow destructive tools",
        ["open_world_enabled"] = "Allow open-world tools",
        ["default_tools_approval_mode"] = "Default tool approval",
        ["approvals_reviewer"] = "Who reviews approvals",
        ["discoverables"] = "Suggested tools",
        ["limit_tokens"] = "Token limit",
        ["reminder_interval_tokens"] = "Tokens between reminders",
        ["sampling_token_weight"] = "Output token weight",
        ["prefill_token_weight"] = "Input token weight",
        ["async"] = "Run in background",
        ["commandWindows"] = "Command on Windows",
        ["additionalContextLimit"] = "Extra context limit",
        ["mcp_optional_startup_grace_ms"] = "Optional MCP startup wait (milliseconds)",
        ["env"] = "Environment variables",
        ["env_vars"] = "Passed-through variables",
        ["cwd"] = "Working folder",
        ["bearer_token_env_var"] = "Token variable name",
        ["env_http_headers"] = "Headers from variables",
        ["startup_timeout_sec"] = "Startup timeout (seconds)",
        ["startup_timeout_ms"] = "Startup timeout (milliseconds)",
        ["tool_timeout_sec"] = "Tool timeout (seconds)",
        ["output_token_limit"] = "Output limit (tokens)",
        ["max_threads"] = "Agent limit",
        ["max_concurrent_threads_per_session"] = "Concurrent agents per session",
        ["max_raw_memories_for_consolidation"] = "Memories merged at once",
        ["max_unused_days"] = "Forget after unused (days)",
        ["max_rollout_age_days"] = "Oldest session used (days)",
        ["max_rollouts_per_startup"] = "Sessions read per start",
        ["min_rollout_idle_hours"] = "Session idle time needed (hours)",
        ["min_rate_limit_remaining_percent"] = "Minimum rate limit left (percent)",
        ["unified_exec"] = "Unified shell tool",
        ["enable_socks5"] = "SOCKS5 proxy",
        ["enable_socks5_udp"] = "SOCKS5 UDP",
        ["env_key"] = "API key variable",
        ["env_key_instructions"] = "API key help text",
        ["requires_openai_auth"] = "Requires OpenAI sign-in",
        ["wire_api"] = "API protocol",
        ["query_params"] = "URL parameters",
        ["request_max_retries"] = "Request retries",
        ["stream_max_retries"] = "Stream retries",
        ["stream_idle_timeout_ms"] = "Stream idle timeout (milliseconds)",
        ["timeout_ms"] = "Timeout (milliseconds)",
        ["refresh_interval_ms"] = "Refresh interval (milliseconds)",
        ["ignore_default_excludes"] = "Skip default exclusions",
        ["experimental_use_profile"] = "Use the shell profile",
        ["tool_output_token_limit"] = "Tool output limit (tokens)",
        ["background_terminal_max_timeout"] = "Background terminal time limit",
        ["log_user_prompt"] = "Log your prompts",
        ["resume_cwd"] = "Resume folder",
        ["vim_mode_default"] = "Start in Vim mode",
        ["ref"] = "Branch or tag",
        ["sparse_paths"] = "Folders to check out",
        ["disable_paste_burst"] = "Turn off paste detection",
        ["windows_wsl_setup_acknowledged"] = "WSL setup notice seen",
        ["cli_auth_credentials_store"] = "Where sign-in is stored",
        ["mcp_oauth_credentials_store"] = "Where MCP sign-in is stored",
        ["forced_login_method"] = "Required sign-in method",
        ["forced_chatgpt_workspace_id"] = "Required ChatGPT workspace ID",
        ["glob_scan_max_depth"] = "Pattern search depth",
        ["supports_ssh"] = "Works over SSH"
    };

    private static string? Words(string segment) => Titles.GetValueOrDefault(segment);

    /// <summary>The documented key a set key is an instance of: <c>projects."/x".trust_level</c> is <c>projects.&lt;path&gt;.trust_level</c>, a profile's key the top-level one.</summary>
    internal static string DocumentedKey(CodexSetting setting)
    {
        var path = setting.KeyPath;
        if (path.Count < 3 || !Named.Contains(path[0])) return setting.Key;
        if (path[0] == "profiles") return string.Join('.', path.Skip(2));
        var tail = string.Join('.', path.Skip(2));
        return CodexConfigKeys.All.Select(pair => pair.Key).FirstOrDefault(key =>
        {
            var parts = key.Split('.', 3);
            return parts.Length == 3 && parts[0] == path[0] && parts[1].StartsWith('<') && parts[2] == tail;
        }) ?? setting.Key;
    }

    /// <summary>Where a key sits: its group (null alone), its title or line label, the field after the label, and whether the label is a path.</summary>
    internal static (string? Group, string? Title, string? Detail, bool Code) Place(CodexSetting setting)
    {
        var path = setting.KeyPath;
        if (path.Count == 1) return (null, Words(path[0]), null, false);
        if (Named.Contains(path[0]) && path.Count > 2)
        {
            var name = path[0] == "projects" ? ScopedSetting.AbbreviateHomePath(path[1]) : path[1];
            return (path[0], name, string.Join(" › ", path.Skip(2).Select(segment => Words(segment) ?? segment)), path[0] == "projects");
        }
        // A line with no written title is labeled with the rest of its exact key, in the code font.
        var written = path.Skip(1).Select(Words).ToArray();
        return written.All(title => title is not null) ? (path[0], string.Join(" › ", written), null, false) : (path[0], string.Join('.', path.Skip(1)), null, true);
    }

    // Closed sets the reference types as plain strings.
    private static readonly Dictionary<string, string[]> Choices = new(StringComparer.Ordinal) { ["trust_level"] = ["trusted", "untrusted"] };

    private static Func<string, string>? ValueWords(CodexSetting setting) =>
        (CodexConfigDocs.EnumValues(DocumentedKey(setting)) ?? Choices.GetValueOrDefault(setting.KeyPath[^1])) is { } choices
            ? value => choices.Contains(value) ? SettingWords.Choice(value) : value : null;

    private static bool IsCode(CodexSetting setting) => setting.Value.ValueKind switch
    {
        JsonValueKind.String => setting.Value.GetString() is { } text && (text.Contains('/') || text.Contains('\\') || text.Contains('$') || text.Contains('.') && !text.Contains(' ')),
        JsonValueKind.Array => setting.Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
        _ => false
    };

    public static Control Create(bool projectTrusted, IReadOnlyList<CodexSetting> settings, Save onSave, Action<string> onOpen, Action<string>? onCopy = null)
    {
        var frame = new CodexSettingsList();
        frame.FindControl<TextBlock>("TrustText")!.Text = projectTrusted
            ? "Codex trusts this project, so its .codex/config.toml applies."
            : "Codex does not trust this project yet. Its .codex/config.toml is ignored until you trust it when Codex asks.";
        var rows = frame.FindControl<StackPanel>("Rows")!;
        var none = frame.FindControl<TextBlock>("NoKeys")!;
        var query = "";
        CodexWritableScope ScopeOf(string key) => settings.FirstOrDefault(entry => entry.Key == key)?.Scope == CodexScope.Project ? CodexWritableScope.Project : CodexWritableScope.User;

        async Task Compose(Control anchor, string key, IReadOnlyList<string> keyPath, JsonElement? value)
        {
            if (TopLevel.GetTopLevel(anchor) is not Window owner) return;
            var result = await SettingValueDialog.ShowAsync(owner, new("Codex", key, value, CodexConfigDocs.AddableKeys, "Save")
            {
                Choices = CodexConfigDocs.EnumValues,
                ShapeFor = Shape,
                KnownKeysOnly = true,
                KeyPlaceholder = "model_reasoning_effort"
            });
            if (result is null) return;
            onSave(ScopeOf(result.Value.Key), key.Length > 0 ? keyPath : result.Value.Key.Split('.'), result.Value.Value);
        }

        Control Value(CodexSetting setting)
        {
            var cell = new CodexSettingValue();
            var change = cell.FindControl<Button>("CodexSettingChange")!;
            var text = cell.FindControl<TextBlock>("StaticValue")!;
            var words = ValueWords(setting);
            var plain = setting.Value.ValueKind == JsonValueKind.Array && setting.Value.EnumerateArray().All(item => item.ValueKind != JsonValueKind.Object)
                ? string.Join("\n", setting.Value.EnumerateArray().Select(item => SettingWords.Plain(item, words))) : SettingWords.Plain(setting.Value, words);
            if (setting.Scope != CodexScope.System && SettingValueDialog.ShapeOf(setting.Value) is not null)
            {
                cell.Children.Remove(text);
                var shown = cell.FindControl<TextBlock>("ChangeText")!;
                shown.Text = plain;
                if (IsCode(setting)) shown.FontFamily = Ui.CodeFont;
                ToolTip.SetTip(change, "Change · " + Show(setting.Value));
                Avalonia.Automation.AutomationProperties.SetName(change, $"Edit {setting.Key}");
                change.Click += (_, _) => _ = Compose(change, setting.Key, setting.KeyPath, setting.Value);
            }
            else if (setting.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                cell.Children.Remove(change);
                cell.Children.Remove(text);
                cell.Children.Add(ScopedSetting.ValueView(setting.Value, words, IsCode(setting)));
            }
            else
            {
                cell.Children.Remove(change);
                text.Text = plain;
                if (IsCode(setting)) text.FontFamily = Ui.CodeFont;
                ToolTip.SetTip(text, Show(setting.Value));
            }
            return cell;
        }

        Control? Actions(CodexSetting setting)
        {
            if (setting.Scope == CodexScope.System) return null;
            var actions = new CodexSettingActions();
            if (SettingValueDialog.ShapeOf(setting.Value) is not null) actions.Children.Remove(actions.FindControl<TextBlock>("EditAsFile")!);
            var scope = setting.Scope == CodexScope.Project ? CodexWritableScope.Project : CodexWritableScope.User;
            actions.FindControl<ContentControl>("Remove")!.Content = ScopedSetting.RowAction("CodexSettingRemove", "Remove", () => onSave(scope, setting.KeyPath, null), danger: true);
            return actions;
        }

        SettingEntry Entry(CodexSetting setting, (string? Group, string? Title, string? Detail, bool Code) place) =>
            new(setting.Key, Value(setting), new(setting.Scope.ToString().ToLowerInvariant(), setting.Path))
            {
                Title = place.Title,
                Detail = place.Detail is { Length: > 0 } detail ? detail : null,
                CodeTitle = place.Code,
                ValueBelow = setting.Value.ValueKind switch
                {
                    JsonValueKind.Array => setting.Value.GetArrayLength() > 1 || setting.Value.EnumerateArray().Any(item => item.ValueKind is JsonValueKind.Object or JsonValueKind.Array),
                    JsonValueKind.Object => setting.Value.EnumerateObject().Any(),
                    _ => false
                },
                Shadowed = [.. setting.Shadowed.Select(shadow => new ScopedSettingShadow(shadow.Scope.ToString().ToLowerInvariant(), shadow.Path, SettingWords.Plain(shadow.Value, ValueWords(setting))))],
                Actions = Actions(setting) is { } actions ? [actions] : [],
                DocsUrl = CodexConfigDocs.DocsUrl(DocumentedKey(setting)),
                DocsTitle = DocsTitle,
                RawValue = Show(setting.Value),
                Words = SettingWords.Plain(setting.Value, ValueWords(setting)),
                OnOpen = onOpen
            };

        var placed = settings.Select(setting => (Setting: setting, Place: Place(setting))).ToArray();
        var blocks = placed.Where(item => item.Place.Group is null).Select(item => (Title: item.Place.Title, Key: item.Setting.Key, Group: (string?)null, Lines: new[] { item }))
            .Concat(placed.Where(item => item.Place.Group is not null).GroupBy(item => item.Place.Group!, StringComparer.Ordinal)
                .Select(group => (Title: Words(group.Key), Key: group.Key, Group: (string?)group.Key, Lines: group.ToArray())))
            .OrderBy(block => block.Title ?? block.Key, StringComparer.OrdinalIgnoreCase).ToArray();

        void Render()
        {
            rows.Children.Clear();
            var shown = 0;
            foreach (var block in blocks)
            {
                var whole = block.Group is not null && SettingWords.Matches(query, block.Title, block.Group);
                var lines = block.Lines.Where(line => whole || SettingWords.Matches(query, line.Setting.Key, line.Place.Title, line.Place.Detail,
                    SettingWords.Plain(line.Setting.Value, ValueWords(line.Setting)), line.Setting.Value.ToString())).ToArray();
                if (lines.Length == 0) continue;
                shown += lines.Length;
                if (block.Group is not { } group)
                {
                    rows.Children.Add(ScopedSetting.SettingRow("Codex", Entry(lines[0].Setting, lines[0].Place), onCopy));
                    continue;
                }
                var docs = CodexConfigDocs.DocsUrl(group);
                rows.Children.Add(ScopedSetting.SettingGroup("Codex", new SettingGroupInfo(group, block.Title)
                {
                    DocsUrl = docs,
                    DocsTitle = DocsTitle,
                    OnOpen = onOpen
                }, [.. lines.Select(line => Entry(line.Setting, line.Place) is var entry && entry.DocsUrl == docs ? entry with { DocsUrl = null } : entry)], onCopy));
            }
            none.IsVisible = shown == 0;
        }

        var toolbar = frame.FindControl<ContentControl>("Toolbar")!;
        toolbar.Content = ScopedSetting.SettingsToolbar("Codex", query, next => { query = next; Render(); },
            () => _ = Compose(toolbar, "", [], null));
        Render();
        return frame;
    }
}