using System.Text.RegularExpressions;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

internal sealed record ClaudeLaunchPreset(string Id, string Label, string Args, string? Model = null, ActionIcon? Icon = null);

internal sealed record ClaudeModel(string Id, string Label);

internal sealed record ClaudeModelSuggestion(string Id, string Description);

/// <summary>
/// The command lines a Claude Code session starts with. Every session tereditor starts appends its system prompt file
/// and, by default, turns off the CLI's own agent view, each in the syntax of the shell that will read it.
/// </summary>
internal static partial class ClaudeLaunch
{
    /// <summary>The model aliases the claude CLI accepts, one list for the launcher and the running session's chip.</summary>
    public static readonly IReadOnlyList<ClaudeModel> Models = [new("opus", "Opus"), new("fable", "Fable"), new("sonnet", "Sonnet"), new("haiku", "Haiku")];

    /// <summary>
    /// What the default model field offers: the aliases https://code.claude.com/docs/en/model-config lists, then full ids of the
    /// current family (the ids the chat's model chip shows). Suggestions only; any text is accepted and an empty value means default.
    /// </summary>
    public static readonly IReadOnlyList<ClaudeModelSuggestion> ModelSuggestions =
    [
        new("default", "Claude Code's default for your account"),
        new("best", "Same as opus"),
        new("fable", "Hardest and longest tasks"),
        new("sonnet", "Daily coding"),
        new("opus", "Complex reasoning"),
        new("haiku", "Fast, simple tasks"),
        new("sonnet[1m]", "Sonnet with a 1M token context"),
        new("opus[1m]", "Opus with a 1M token context"),
        new("opusplan", "Opus to plan, then Sonnet to build"),
        new("claude-opus-5-5", "Opus 5.5, pinned"),
        new("claude-sonnet-5-5", "Sonnet 5.5, pinned"),
        new("claude-haiku-5-5", "Haiku 5.5, pinned"),
        new("claude-fable-5-2", "Fable 5.2, pinned")
    ];

    /// <summary>The five options the default model field's drop-down shows on click; all are in <see cref="ModelSuggestions"/>.</summary>
    public static readonly IReadOnlyList<string> BasicModels = ["fable", "opus", "sonnet", "haiku", "opusplan"];

    /// <summary>
    /// The models <c>--advisor</c> accepts. The CLI's help hides the flag; its bundle lists fable, opus and sonnet as advisor
    /// candidates (each still subject to the account), so the launcher's model aliases less haiku are offered.
    /// </summary>
    public static readonly IReadOnlyList<ClaudeModel> Advisors = [.. Models.Where(model => model.Id != "haiku")];

    /// <summary>The launcher's context menu, in groups shown separated; each entry is the tail of a claude command line.</summary>
    public static readonly IReadOnlyList<IReadOnlyList<ClaudeLaunchPreset>> Menu =
    [
        [
            new("continue", "Continue the last conversation", "--continue", Icon: ActionIcon.Continue),
            new("resume", "Resume a session", "--resume", Icon: ActionIcon.Resume),
            new("resume-fork", "Resume as a new session", "--resume --fork-session"),
            new("teleport", "Teleport a session here", "--teleport")
        ],
        [.. Models.Select(model => new ClaudeLaunchPreset("model-" + model.Id, model.Label, "--model " + model.Id, model.Id))]
    ];

    /// <summary>Claude Code's own background-agent view, which tereditor's workspaces and terminals replace.</summary>
    public const string AgentViewVariable = "CLAUDE_CODE_DISABLE_AGENT_VIEW";

    private static bool Windows(HostPlatform? platform) => platform == HostPlatform.Windows;

    /// <summary>One variable, set for this command only, in the syntax of the shell that will read it.</summary>
    public static string WithLaunchEnvironment(string line, HostPlatform? platform = null, string? windowsShell = null) =>
        line.Length == 0 ? line : Assign(AgentViewVariable, "true", platform, windowsShell) + line;

    /// <summary>One <c>NAME=value</c> for the command that follows it, with a trailing space or its shell's own separator.</summary>
    public static string Assign(string name, string value, HostPlatform? platform = null, string? windowsShell = null) =>
        !Windows(platform) ? $"{name}={value} " : windowsShell == "cmd" ? $"set \"{name}={value}\" && " : $"$env:{name}='{value}'; ";

    /// <summary>Other plugins' launch contributions (a wrapper, variables, arguments) applied to the configured command; a custom command that is not <c>claude</c> is left alone.</summary>
    public static string Contribute(string command, IReadOnlyList<AgentLaunchContribution>? contributions, HostPlatform? platform, string? windowsShell = null, bool? codeMode = null)
    {
        // Leading NAME=value words stay in front: the contributions are applied to the command that starts at the executable,
        // and their variables follow the setting's, so they win.
        var line = ClaudeCommandLine.Parse(command);
        var applied = contributions is { Count: > 0 } ? AgentLaunchComposition.Apply(line.Rest, "claude", contributions, Windows(platform)) : line.Rest;
        // Code mode follows the setting's own assignments, so what the session needs wins over a value written there.
        var mode = codeMode is { } on ? Assign(CodeModeEnvironment.Variable, CodeModeEnvironment.Value(on), platform, windowsShell) : "";
        return applied.Length == 0 ? "" : line.ShellPrefix(Windows(platform), windowsShell) + mode + applied;
    }

    /// <summary>
    /// What a launch that starts a new conversation passes for code mode: the run's own choice (the menu's code mode item), else the setting
    /// unless the user's own command, environment or Claude settings already name a value (then it stays theirs). Null passes nothing.
    /// </summary>
    public static bool? NewSessionCodeMode(bool? chosen, bool setting, bool userSets) => chosen ?? (setting && !userSets ? true : null);

    /// <summary>The value the user's own launch command, environment or Claude settings give for code mode, with where it is set.</summary>
    public static (bool On, string Source)? UserCodeMode(string command, PermissionModesResult? host) =>
        CodeModeEnvironment.Configured(ClaudeCommandLine.Parse(command).Environment, host?.HostCodeMode, host?.ConfiguredCodeMode);

    /// <summary>The mode an open terminal recorded for this session (tereditor saw it run), for a resume built where no host call can wait; null when no tab knows it.</summary>
    public static bool? KnownSessionMode(IPluginUIContext context, string sessionId) =>
        context.Host().Terminals.Values.SelectMany(tabs => tabs).Select(tab => tab.Agent)
            .FirstOrDefault(agent => agent is { Kind: "claude" } && string.Equals(agent.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))?.CodeMode;

    /// <summary>The existing conversation a launch's arguments pick: the newest of the folder (<c>--continue</c>), a named id (<c>--resume &lt;id&gt;</c>), or null for a new one or the picker.</summary>
    public static (bool Latest, string? Id)? ResumeTarget(string args)
    {
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Contains("--continue") || words.Contains("-c")) return (true, null);
        for (var index = 0; index + 1 < words.Length; index++)
            if (words[index] is "--resume" or "-r" && Guid.TryParse(words[index + 1].Trim('\'', '"'), out var id)) return (false, id.ToString());
        return null;
    }

    // Arguments that pick an existing conversation, or leave its id to the CLI, rather than start a new one.
    private static readonly string[] SessionChoices = ["--continue", "-c", "--resume", "-r", "--teleport", "--session-id", "--fork-session", "--print", "-p"];

    /// <summary>
    /// A fresh id for a new conversation, so tereditor knows the session before any hook reports it; null when the
    /// arguments continue, resume, fork or teleport one, or print and exit.
    /// </summary>
    public static string? NewSessionId(string args) => SessionChoices.Any(choice => HasOption(args, choice)) ? null : Guid.NewGuid().ToString();

    public static string LaunchCommand(string command, string args = "")
    {
        var head = command.Trim();
        var tail = args.Trim();
        if (head.Length == 0) return "";
        return tail.Length > 0 ? $"{head} {tail}" : head;
    }

    [GeneratedRegex(@"^[\w./~+=:@%-]+$")]
    private static partial Regex ShellWord();

    /// <summary>A picked path as one shell word: the setting is a command line, so a path with a space must arrive quoted.</summary>
    public static string ShellQuotePath(string path) => ShellWord().IsMatch(path) ? path : $"'{path.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    private static string EnvironmentReference(string name, HostPlatform? platform, string? windowsShell) =>
        !Windows(platform) ? $"\"${name}\"" : windowsShell == "cmd" ? $"\"%{name}%\"" : $"$env:{name}";

    /// <summary>
    /// A whole session line: the prompt file first, so it can never be read as the value of <c>--resume</c> or
    /// <c>--teleport</c>, then the caller's arguments, then the agent-view prefix unless the setting turned it off.
    /// <paramref name="codeMode"/> null leaves code mode to the user's own environment; a value sets <c>CLAUDE_CODE_EXPERIMENTAL_CODE_MODE</c> to 1 or 0.
    /// </summary>
    public static string SessionCommand(string command, string args, bool disableAgentView = true, bool appendSystemPrompt = true,
        HostPlatform? platform = null, string? windowsShell = null, string? model = null, string? effort = null,
        IReadOnlyList<AgentLaunchContribution>? contributions = null, string? sessionId = null,
        string? permissionMode = null, string? advisor = null, bool? chrome = null, bool? codeMode = null,
        ClaudeAgentTeams agentTeams = ClaudeAgentTeams.Off, bool teammateTerminals = false)
    {
        var promptFile = appendSystemPrompt ? $"--append-system-prompt-file {EnvironmentReference(ClaudeCodeContract.PromptFileVariable, platform, windowsShell)}" : "";
        var defaults = string.Join(' ', new[]
        {
            ClaudeToolPolicy.FlagFor([ClaudeCommandLine.Parse(command).Rest, args]) ?? "",
            model is { Length: > 0 } && !HasOption(args, "--model") ? "--model " + ShellQuotePath(model) : "",
            effort is { Length: > 0 } && !HasOption(args, "--effort") ? "--effort " + ShellQuotePath(effort) : "",
            sessionId is { Length: > 0 } ? "--session-id " + ShellQuotePath(sessionId) : "",
            permissionMode is { Length: > 0 } && !HasOption(args, "--permission-mode") && !HasOption(args, "--dangerously-skip-permissions")
                ? "--permission-mode " + ShellQuotePath(permissionMode) : "",
            advisor is { Length: > 0 } && !HasOption(args, "--advisor") ? "--advisor " + ShellQuotePath(advisor) : "",
            chrome is { } withChrome && !HasOption(args, "--chrome") && !HasOption(args, "--no-chrome") ? withChrome ? "--chrome" : "--no-chrome" : "",
            TeammateModeFlag(agentTeams, args, platform, teammateTerminals)
        }.Where(part => part.Length > 0));
        var line = LaunchCommand(Contribute(command, contributions, platform, windowsShell, codeMode), string.Join(' ', new[] { promptFile, "--plugin-dir " + EnvironmentReference(ClaudeCodeContract.PluginDirectoryVariable, platform, windowsShell), "--add-dir " + EnvironmentReference(ClaudeCodeContract.ScratchVariable, platform, windowsShell), defaults, args }.Where(part => part.Length > 0)));
        if (disableAgentView) line = WithLaunchEnvironment(line, platform, windowsShell);
        line = WithAgentTeams(line, agentTeams, args, platform, windowsShell, teammateTerminals);
        return !Windows(platform) && line.Length > 0 ? "TEREDITOR_UI_LAUNCH=claude " + line : line;
    }

    /// <summary>Claude Code's switch for agent teams (experimental), set for the one command tereditor starts.</summary>
    public const string AgentTeamsVariable = "CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS";

    /// <summary>
    /// The teammate mode a launch with agent teams passes, unless the arguments name one: in the lead's terminal (in-process),
    /// or as terminals (<c>tmux</c>, answered by tereditor's shim). A Windows host, or one whose shim cannot run, keeps teammates
    /// in the lead. <c>tmux</c> rather than <c>auto</c>: auto picks tmux only when <c>TMUX</c> is set, and a set <c>TMUX</c>
    /// changes how Claude Code draws (256 colors, wrapped escape sequences), so tereditor leaves it unset.
    /// </summary>
    public static string TeammateModeFlag(ClaudeAgentTeams agentTeams, string args, HostPlatform? platform, bool teammateTerminals) =>
        agentTeams == ClaudeAgentTeams.Off || HasOption(args, "--teammate-mode") ? ""
            : agentTeams == ClaudeAgentTeams.Terminals && teammateTerminals && !Windows(platform) ? "--teammate-mode tmux" : "--teammate-mode in-process";

    /// <summary>
    /// The variables a launch with agent teams sets in front of the command: the feature switch, kept when the user's own
    /// environment already sets it, and for teammates as terminals the shim directory first on PATH, for this command only.
    /// </summary>
    public static string WithAgentTeams(string line, ClaudeAgentTeams agentTeams, string args, HostPlatform? platform, string? windowsShell, bool teammateTerminals)
    {
        if (line.Length == 0 || agentTeams == ClaudeAgentTeams.Off) return line;
        if (Windows(platform))
            return windowsShell == "cmd"
                ? $"if not defined {AgentTeamsVariable} set \"{AgentTeamsVariable}=1\" & {line}"
                : $"if (-not $env:{AgentTeamsVariable}) {{ $env:{AgentTeamsVariable}='1' }}; {line}";
        var path = TeammateModeFlag(agentTeams, args, platform, teammateTerminals) == "--teammate-mode tmux" || HasTmuxMode(args) && teammateTerminals
            ? $"PATH=\"${{{ClaudeCodeContract.TmuxShimDirectoryVariable}:+${ClaudeCodeContract.TmuxShimDirectoryVariable}:}}$PATH\" " : "";
        return $"{AgentTeamsVariable}=\"${{{AgentTeamsVariable}-1}}\" {path}{line}";
    }

    private static bool HasTmuxMode(string args) => ArgumentWord().Matches(args).Select(match => match.Value).ToArray() is var words &&
        Enumerable.Range(0, words.Length).Any(index => words[index] == "--teammate-mode=tmux" || words[index] == "--teammate-mode" && index + 1 < words.Length && words[index + 1] == "tmux");

    private static bool HasOption(string args, string name) => ArgumentWord().Matches(args)
        .Any(match => match.Value == name || match.Value.StartsWith(name + "=", StringComparison.Ordinal));

    [GeneratedRegex("""(?:[^\s"'\\;|&<>`$()]|\\.|"(?:[^"\\]|\\.)*"|'[^']*')+""")]
    private static partial Regex ArgumentWord();
}