using System.Text.RegularExpressions;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Omp;

public sealed record OmpLaunchOptions
{
    public bool Mcp { get; init; } = true;
    public bool Windows { get; init; }
    public bool UiLaunch { get; init; }
    public string? Model { get; init; }
    public string? ApprovalMode { get; init; }
    public bool Advisor { get; init; }
    public bool OwnCodeIntelligence { get; init; }
    /// <summary>The tab's own session directory name under <see cref="OmpLaunch.SessionsVariable"/>; null leaves omp's default.</summary>
    public string? SessionId { get; init; }
    /// <summary>An absolute session directory, for a host-built revive line; wins over <see cref="SessionId"/>.</summary>
    public string? SessionDirectory { get; init; }
    /// <summary>Continue the latest session in the session directory (<c>-c</c>).</summary>
    public bool Continue { get; init; }
    /// <summary>Resume this session file (<c>-r &lt;path&gt;</c>); wins over <see cref="Continue"/>.</summary>
    public string? ResumePath { get; init; }
    /// <summary>Open omp's own session picker (a bare <c>-r</c>); <see cref="ResumePath"/> wins over it and it wins over <see cref="Continue"/>.</summary>
    public bool Resume { get; init; }
    public string? SystemPrompt { get; init; }
    /// <summary>tereditor's IDE context extension (<see cref="OmpStatus.IdeExtension"/>), loaded with <c>--extension</c>; null or empty (and Windows) loads none.</summary>
    public string? IdeExtension { get; init; }
    public string? InitialPrompt { get; init; }
    public IReadOnlyList<string> Images { get; init; } = [];
    /// <summary>Other plugins' launch contributions, applied to the executable word.</summary>
    public IReadOnlyList<AgentLaunchContribution> Contributions { get; init; } = [];
}

/// <summary>The launch line, shared by the launcher and the host's revive prefill. Flags are omp's documented ones (https://omp.sh/docs/cli).</summary>
public static partial class OmpLaunch
{
    /// <summary>
    /// The profile whose <c>mcp.json</c> tereditor owns; see https://omp.sh/docs/mcp. omp has no flag or variable that names an MCP file for one
    /// launch, hence a profile. It replaces omp's whole global scope: such a launch has its own sign-in, settings and sessions.
    /// </summary>
    public const string Profile = "tereditor";
    /// <summary>
    /// The host-owned folder holding one session directory per launch, set in every terminal by the host. omp takes no session id from its
    /// caller, so the directory's name is the id the terminal's record keeps.
    /// </summary>
    public const string SessionsVariable = "TEREDITOR_OMP_SESSIONS";
    /// <summary>A command-scoped marker distinguishing UI launches from commands typed into a terminal.</summary>
    public const string UiLaunchPrefix = "TEREDITOR_UI_LAUNCH=omp";
    public const string InstallUrl = "https://omp.sh/";

    /// <summary>The <c>--approval-mode</c> values <c>omp --help</c> lists (omp 18.12.6).</summary>
    public static readonly IReadOnlyList<string> ApprovalModes = ["always-ask", "always-ask-cached", "write", "yolo"];

    /// <summary>
    /// Suggested <c>--model</c> values: the built-in roles as <c>@role</c> (https://omp.sh/docs/roles) and the example
    /// selectors those docs use. Suggestions only; any id omp resolves is accepted.
    /// </summary>
    public static readonly IReadOnlyList<string> ModelSuggestions =
    [
        "@default", "@smol", "@slow", "@plan",
        "anthropic/claude-sonnet-4-6", "anthropic/claude-opus-4-6:high", "anthropic/claude-haiku-4-5",
        "openai-codex/gpt-5.3-codex:high", "openai/gpt-5.4", "google/gemini-3-pro"
    ];

    private static IEnumerable<string> WithoutProfile(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] == "--profile" && index + 1 < arguments.Count) { index++; continue; }
            yield return arguments[index];
        }
    }

    public static string ShellQuote(string word) => SafeWord().IsMatch(word) ? word : "'" + word.Replace("'", "'\\''") + "'";

    /// <summary>The executable word of a launch line for the managed omp: the host's <c>omp</c> program (<see cref="OmpStatus.LaunchCommand"/>), quoted for the shell.</summary>
    public static string ManagedExecutable(string launchCommand) => ShellQuote(launchCommand);

    public static string Executable(string command) => command.Trim() is { Length: > 0 } trimmed ? trimmed : "omp";

    public static string Line(string command, OmpLaunchOptions options)
    {
        var executable = Executable(command);
        // A model source (Model providers) asks for the tereditor profile with --profile. That is a signal, not a word to place: the flag is written
        // once below, so it stays when a custom command keeps the contributions from being applied.
        var contributions = options.Contributions.Select(contribution => contribution.Arguments.Contains("--profile")
            ? contribution with { Arguments = [.. WithoutProfile(contribution.Arguments)] } : contribution).ToArray();
        var profile = options.Mcp || options.Contributions.Any(contribution => contribution.Arguments.Contains("--profile"));
        var parts = new List<string> { contributions.Length > 0 ? AgentLaunchComposition.Apply(executable, "omp", contributions, options.Windows) : executable };
        if (profile) parts.AddRange(["--profile", Profile]);
        // The per-launch session directory is expanded by the POSIX shell; Windows launches keep omp's default store.
        if (options.SessionDirectory is { Length: > 0 } directory) parts.AddRange(["--session-dir", ShellQuote(directory)]);
        else if (options.SessionId is { Length: > 0 } id && !options.Windows) parts.AddRange(["--session-dir", $"\"${SessionsVariable}/{id}\""]);
        // A bare -r takes no value when the next word starts with "-" (omp's flag table), so the flags after it are safe.
        if (options.ResumePath is { Length: > 0 } resume) parts.AddRange(["-r", ShellQuote(resume)]);
        else if (options.Resume) parts.Add("-r");
        else if (options.Continue) parts.Add("-c");
        if (options.Model is { Length: > 0 } model) parts.AddRange(["--model", ShellQuote(model)]);
        if (options.ApprovalMode is { Length: > 0 } approval) parts.AddRange(["--approval-mode", ShellQuote(approval)]);
        if (options.Advisor) parts.Add("--advisor");
        if (!options.OwnCodeIntelligence) parts.Add("--no-lsp");
        // Only lines tereditor composes load it; it reads the terminal's own address and does nothing without one. Windows launches load none:
        // the POSIX quoting would reach omp as part of the path. Never --trusted-extension, which turns off the user's own extensions.
        if (options.IdeExtension is { Length: > 0 } extension && !options.Windows) parts.AddRange(["--extension", ShellQuote(extension)]);
        if (options.SystemPrompt is { Length: > 0 } system) parts.AddRange(["--append-system-prompt", ShellQuote(system)]);
        var resuming = options.Continue || options.Resume || options.ResumePath is { Length: > 0 };
        if (!resuming)
        {
            foreach (var image in options.Images) parts.Add(ShellQuote("@" + image));
            if (options.InitialPrompt is { Length: > 0 } prompt) parts.Add(ShellQuote(prompt));
        }
        var line = string.Join(" ", parts);
        return options.UiLaunch && !options.Windows ? UiLaunchPrefix + " " + line : line;
    }

    /// <summary>A new session directory name for one launch.</summary>
    public static string NewSessionId() => Guid.NewGuid().ToString("N");

    /// <summary>The session directory name in a launch's arguments, as <see cref="Line"/> writes it; null when there is none.</summary>
    public static string? SessionIdOf(string arguments) => SessionDir().Match(arguments) is { Success: true } match ? match.Groups[1].Value : null;

    [GeneratedRegex(@"^[A-Za-z0-9_./~+=:@%-]+$")]
    private static partial Regex SafeWord();

    /// <summary>The per-launch folder name (32 hex digits) a session file lives in, or null for a session in omp's own store, whose folders are named after the project.</summary>
    public static string? LaunchFolderOf(string file)
    {
        var name = Path.GetFileName(Path.GetDirectoryName(file.Replace('\\', '/')));
        return name is { Length: 32 } && name.All(character => char.IsAsciiHexDigitLower(character)) ? name : null;
    }

    /// <summary>The folder a session file is in, cut at the last separator of either kind: a client's separators need not be the host's.</summary>
    public static string FolderOfFile(string file) => file[..Math.Max(file.LastIndexOfAny(['/', '\\']), 0)];

    [GeneratedRegex(@"--session-dir\s+(?:'[^']*?|\S*?)/([0-9a-f]{32})\b")]
    private static partial Regex SessionDir();
}