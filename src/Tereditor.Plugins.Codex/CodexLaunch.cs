using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Codex;

public sealed record CodexLaunchPreset(string Id, string Label)
{
    public string? Subcommand { get; init; }
    public string? Args { get; init; }
    public string? Model { get; init; }
}

/// <summary>Whether a launch runs its own embedded server or attaches to the already-running shared daemon.</summary>
public enum CodexDaemonMode
{
    /// <summary><c>--no-daemon</c>.</summary>
    Standalone,
    /// <summary><c>--remote unix://</c>: the daemon's default Unix socket. tereditor never starts the daemon.</summary>
    Shared
}

public sealed record CodexLaunchOptions(bool Mcp, bool Windows)
{
    /// <summary>Null adds no flag; Shared falls back to standalone on Windows, which has no Unix socket.</summary>
    public CodexDaemonMode? Daemon { get; init; }
    /// <summary>Adds tereditor's developer instructions from <see cref="CodexLaunch.PromptJsonVariable"/>; ignored on Windows.</summary>
    public bool AppendSystemPrompt { get; init; }
    /// <summary>Marks this command as a UI launch independently of the prompt and MCP settings.</summary>
    public bool UiLaunch { get; init; }
    public string? PermissionMode { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? SystemPrompt { get; init; }
    public string? InitialPrompt { get; init; }
    public IReadOnlyList<string> Images { get; init; } = [];
    /// <summary>The user's own writable roots to keep beside the scratch folder; null means none are known, so only the scratch folder is passed.</summary>
    public CodexWritableRoots? WritableRoots { get; init; }
    /// <summary>A resume: of that session id, or with a null id of the last one.</summary>
    public bool Resume { get; init; }
    public string? ResumeSessionId { get; init; }
    public CodexLaunchPreset? Preset { get; init; }
    /// <summary>Other plugins' launch contributions, applied to the executable word.</summary>
    public IReadOnlyList<Tereditor.Plugins.Api.AgentLaunchContribution> Contributions { get; init; } = [];
}

/// <summary>The launch line, shared by the launcher and the host's revive prefill.</summary>
public static partial class CodexLaunch
{
    /// <summary>The developer instructions file's text as a JSON string, set in every terminal by the host.</summary>
    public const string PromptJsonVariable = "TEREDITOR_CODEX_PROMPT_JSON";
    /// <summary>The folder tereditor lists a project's workspaces from, set in every terminal of a project.</summary>
    public const string WorktreesVariable = "TEREDITOR_WORKTREES_DIR";
    /// <summary>The workspace's host-owned scratch directory, outside the project, set in every terminal and granted to the session as a writable root.</summary>
    public const string ScratchVariable = "TEREDITOR_SCRATCH_DIR";
    /// <summary>The config key listing extra writable roots of the workspace-write sandbox.</summary>
    public const string ScratchRootsKey = "sandbox_workspace_write.writable_roots";
    /// <summary>A command-scoped marker distinguishing UI launches from commands typed into a terminal.</summary>
    public const string UiLaunchPrefix = "TEREDITOR_UI_LAUNCH=codex";
    /// <summary>Tags the inherited status URL, so the first hook report says the session got tereditor's instructions.</summary>
    public const string PromptLaunchPrefix = "TEREDITOR_CODEX_STATUS_URL=\"$TEREDITOR_CODEX_STATUS_URL?tereditor_prompt=1\"";

    public static bool HasTereditorPrompt(string command) => command.StartsWith(PromptLaunchPrefix + " ", StringComparison.Ordinal);

    public static string ShellQuote(string word) => SafeWord().IsMatch(word) ? word : "'" + word.Replace("'", "'\\''") + "'";

    // -c replaces the user's own roots, so theirs come first and the scratch folder is added; none are passed when the user's roots cannot be kept.
    private static string? ScratchRootsOverride(CodexWritableRoots? roots)
    {
        if (roots is { Add: false }) return null;
        if (roots is not { Roots.Count: > 0 }) return $"-c \"{ScratchRootsKey}=[\\\"${ScratchVariable}\\\"]\"";
        var kept = string.Join(",", roots.Roots.Select(root => JsonSerializer.Serialize(root, CodexTextJson.Relaxed.String)));
        // Single quotes keep the user's text from the shell; the scratch variable alone sits in double quotes to expand.
        return $"-c '{ScratchRootsKey}=[" + kept.Replace("'", "'\\''") + ",'\"\\\"$" + ScratchVariable + "\\\"\"']'";
    }

    /// <summary>The <c>--profile</c> a command or preset arguments select, or null.</summary>
    public static string? ProfileOf(params string?[] sources)
    {
        var words = sources.SelectMany(source => ArgumentWord().Matches(source ?? "")).Select(match => match.Value).ToList();
        string? profile = null;
        for (var index = 0; index < words.Count; index++)
        {
            if (words[index] is "--profile" or "-p" && index + 1 < words.Count) profile = words[++index].Trim('"', '\'');
            else if (words[index].StartsWith("--profile=", StringComparison.Ordinal)) profile = words[index]["--profile=".Length..].Trim('"', '\'');
        }
        return profile is { Length: > 0 } ? profile : null;
    }

    private static string ConfigArg(string key, string value) => "-c " + ShellQuote(key + "=" + JsonSerializer.Serialize(value, CodexTextJson.Relaxed.String));

    // The MCP URL is minted per terminal by core, so it is left for the shell to expand. Air Context's tools are approved even while that
    // plugin is off, since it can be turned on during the session; the user's Codex config stays untouched. The line continuation keeps
    // each line under the terminal's canonical input limit, so a launch does not depend on the shell already reading in raw mode.
    public const string McpOverride = "-c \"mcp_servers.tereditor.url=\\\"$TEREDITOR_MCP_URL\\\"\"" +
        " -c 'mcp_servers.tereditor.tools.set_title.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.blueprint_check.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.lsp_navigate.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.lsp_diagnostics.approval_mode=\"approve\"'" +
        " \\\n -c 'mcp_servers.tereditor.tools.lsp_status.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.lsp_code_actions.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.lsp_rename.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.lsp_format.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.context_search.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.context_status.approval_mode=\"approve\"'" +
        " -c 'mcp_servers.tereditor.tools.context_index.approval_mode=\"approve\"'";

    public static string Line(string command, CodexLaunchOptions options)
    {
        var executable = command.Trim() is { Length: > 0 } trimmed ? trimmed : "codex";
        var parts = new List<string> { options.Contributions.Count > 0 ? Tereditor.Plugins.Api.AgentLaunchComposition.Apply(executable, "codex", options.Contributions, options.Windows) : executable };
        // Codex (0.163.0) takes no session id for a new session: the id comes from its hooks and rollout, and --last stands in without one.
        if (options.Resume) parts.AddRange(["resume", options.ResumeSessionId is { Length: > 0 } id ? ShellQuote(id) : "--last"]);
        else if (options.Preset?.Subcommand is { } subcommand) parts.Add(subcommand);
        static bool IsRemote(Match match) => match.Value is "--remote" || match.Value.StartsWith("--remote=", StringComparison.Ordinal);
        var remote = ArgumentWord().Matches(executable + " " + options.Preset?.Args).Any(IsRemote);
        if (options.Daemon is { } daemon && !ArgumentWord().Matches(options.Preset?.Args ?? "").Any(match => match.Value is "--no-daemon" || IsRemote(match)))
        {
            remote |= daemon == CodexDaemonMode.Shared && !options.Windows;
            parts.Add(daemon == CodexDaemonMode.Shared && !options.Windows ? "--remote unix://" : "--no-daemon");
        }
        if (options.Mcp && !options.Windows) parts.Add(McpOverride);
        if (options.Model is { Length: > 0 } model && !ArgumentWord().Matches(options.Preset?.Args ?? "").Any(match =>
                match.Value is "--model" or "-m" || match.Value.StartsWith("--model=", StringComparison.Ordinal) ||
                match.Value.StartsWith("-m", StringComparison.Ordinal) && !match.Value.StartsWith("--", StringComparison.Ordinal)))
            parts.AddRange(["--model", ShellQuote(model)]);
        if (options.Effort is { Length: > 0 } effort) parts.Add(ConfigArg("model_reasoning_effort", effort));
        var permissions = PermissionModes.FirstOrDefault(mode => mode.Id == options.PermissionMode);
        if (permissions?.Args is { } permissionArgs && PermissionModes.All(mode => mode.Id != options.Preset?.Id)) parts.Add(permissionArgs);
        if (options.Preset?.Args is { } args) parts.Add(args);
        var append = options.AppendSystemPrompt && !options.Windows;
        if (append)
        {
            // The shell expands the JSON string; a launcher prompt continues it, so Codex gets one override, not two.
            parts.Add("-c " + (options.SystemPrompt is { Length: > 0 } extra
                ? $"\"developer_instructions=${{{PromptJsonVariable}%\\\"}}\"" + ShellQuote(JsonSerializer.Serialize("\n\n" + extra, CodexTextJson.Relaxed.String)[1..])
                : $"\"developer_instructions=${PromptJsonVariable}\""));
        }
        else if (options.SystemPrompt is { Length: > 0 } system) parts.Add(ConfigArg("developer_instructions", system));
        // A config override, not --add-dir: Codex exits with an error on --add-dir under a read-only sandbox, and ignores this there.
        // Codex rejects this override together with --remote; the server's own config holds the roots then.
        if (append && !remote && ScratchRootsOverride(options.WritableRoots) is { } scratchRoots) parts.Add(scratchRoots);
        foreach (var image in options.Images) parts.AddRange(["--image", ShellQuote(image)]);
        if (options.InitialPrompt is { Length: > 0 } prompt && !options.Resume)
        {
            if (options.Images.Count > 0) parts.Add("--");
            parts.Add(ShellQuote(prompt));
        }
        var line = string.Join(" ", parts);
        if (options.UiLaunch && !options.Windows) line = UiLaunchPrefix + " " + line;
        return append ? PromptLaunchPrefix + " " + line : line;
    }

    /// <summary>The launcher's right-click menu in Codex's own vocabulary, grouped; there is no <c>--yolo</c> preset.</summary>
    public static IReadOnlyList<IReadOnlyList<CodexLaunchPreset>> Menu(Func<string, IReadOnlyList<string>?> enumValues) =>
    [
        .. new IReadOnlyList<CodexLaunchPreset>[]
        {
            [
                new("resume-last", "Continue the last session") { Subcommand = "resume --last" },
                new("resume", "Resume a session…") { Subcommand = "resume" },
                new("fork", "Fork a session…") { Subcommand = "fork" }
            ],
            [.. (enumValues("sandbox_mode") ?? []).Select(mode => new CodexLaunchPreset($"sandbox-{mode}", $"Sandbox: {mode}") { Args = $"-s {mode}" })],
            [new("full-auto", "Workspace write (approval on request)") { Args = "--sandbox workspace-write --ask-for-approval on-request" }],
            [new("search", "With live web search") { Args = "--search" }]
        }.Where(group => group.Count > 0)
    ];

    public static readonly IReadOnlyList<CodexLaunchPreset> PermissionModes =
    [
        new("default", "Use Codex configuration"),
        .. Menu(CodexConfigDocs.EnumValues).SelectMany(group => group).Where(preset => preset.Id.StartsWith("sandbox-", StringComparison.Ordinal) || preset.Id == "full-auto")
    ];

    [GeneratedRegex(@"^[A-Za-z0-9_./~+=:@%-]+$")]
    private static partial Regex SafeWord();

    [GeneratedRegex("""(?:[^\s"'\\;|&<>`$()]|\\.|"(?:[^"\\]|\\.)*"|'[^']*')+""")]
    private static partial Regex ArgumentWord();
}