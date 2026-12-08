using System.Text.RegularExpressions;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Pi;

/// <summary>How a tereditor start presents Pi: the shared chat view over RPC (the default) or Pi's own terminal interface in a terminal tab.</summary>
public static class PiPresentations
{
    public const string Chat = "chat";
    public const string Terminal = "terminal";

    /// <summary>Whether a start runs Pi in a terminal: the setting says so and the host has a terminal for Pi (<see cref="PiStatus.NoTerminal"/>).</summary>
    public static bool InTerminal(PiSettings settings, PiStatus? status) =>
        settings.Presentation == Terminal && status?.NoTerminal is not { Length: > 0 };
}

/// <summary>What a terminal launch of Pi carries besides the program.</summary>
public sealed record PiLaunchOptions
{
    public bool Windows { get; init; }
    /// <summary>Marks the line as started by tereditor's UI (<see cref="PiLaunch.UiLaunchPrefix"/>), so the host can tell it from a typed <c>pi</c>.</summary>
    public bool UiLaunch { get; init; }
    /// <summary>The program is the pinned Pi's program, so a model source that starts its own Pi blocks the launch, as it blocks a chat.</summary>
    public bool Managed { get; init; }
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    public bool Codemode { get; init; }
    /// <summary>The host's copy of tereditor's MCP extension, loaded with <c>-e</c>; it reads the terminal's <c>THINKRAIL_MCP_URL</c>.</summary>
    public string? McpExtension { get; init; }
    /// <summary>A new or revived session's id (<c>--session-id</c>): Pi opens the project session with it, or creates one.</summary>
    public string? SessionId { get; init; }
    /// <summary>A session to resume by file path or id (<c>--session</c>); wins over <see cref="SessionId"/>.</summary>
    public string? ResumeSession { get; init; }
    /// <summary>Continue the newest session of the working directory (<c>-c</c>); wins over <see cref="Pick"/> and <see cref="SessionId"/>.</summary>
    public bool Continue { get; init; }
    /// <summary>Open Pi's session selector (<c>-r</c>); wins over <see cref="SessionId"/>, which Pi does not take with it.</summary>
    public bool Pick { get; init; }
    public string? SystemPrompt { get; init; }
    public string? InitialPrompt { get; init; }
    public IReadOnlyList<string> Images { get; init; } = [];
    /// <summary>Other plugins' launch contributions (a model source's agent directory, Air Gateway's extension), applied to the program word.</summary>
    public IReadOnlyList<AgentLaunchContribution> Contributions { get; init; } = [];
}

/// <summary>
/// The command line that runs Pi's terminal interface, shared by the launcher, the start action and the host's revive prefill. Flags are Pi's
/// documented ones (<c>docs/cli.md</c> in <c>@earendil-works/pi-coding-agent</c> 1.7.0; <c>--session-id</c> since 0.76.0, <c>+codemode</c> since 1.1.0).
/// </summary>
public static partial class PiLaunch
{
    /// <summary>A command-scoped marker distinguishing UI launches from a <c>pi</c> typed into a terminal.</summary>
    public const string UiLaunchPrefix = "TEREDITOR_UI_LAUNCH=pi";

    /// <summary>Where Pi comes from, for the Account tab's install link.</summary>
    public const string InstallUrl = "https://github.com/earendil-works/pi";

    public static string Executable(string command) => command.Trim() is { Length: > 0 } trimmed ? trimmed : "pi";

    public static string ShellQuote(string word) => SafeWord().IsMatch(word) ? word : "'" + word.Replace("'", "'\\''") + "'";

    /// <summary>
    /// The pinned Pi runs on Bun, so a model source that replaces the executable with its own launcher (a wrapper such as `tool run pi --`) cannot start it:
    /// the start is blocked with a sentence naming the source. JetBrains (Air Gateway) does not do this for Pi; it adds Central's extension instead.
    /// </summary>
    public static string? ManagedBlock(IReadOnlyList<AgentLaunchContribution> contributions) =>
        contributions.FirstOrDefault(contribution => contribution.ReplacesExecutable && contribution.Wrapper.Count > 0) is { } replacer
            ? $"{(replacer.Provider is { Length: > 0 } name ? name : "The chosen Model source")} starts Pi itself, so the pinned Pi cannot run with it. Switch Pi source to System command, or choose another Model source."
            : null;

    /// <summary>
    /// <c>[TEREDITOR_UI_LAUNCH=pi] [VAR=value…] pi [contributed arguments] [--session &lt;file&gt; | -c | -r | --session-id &lt;id&gt;] [--model &lt;m&gt;]
    /// [--thinking &lt;level&gt;] [--tools +codemode] [-e &lt;extension&gt;] [--append-system-prompt &lt;text&gt;] [-- @image… prompt]</c>.
    /// The contributions follow <see cref="AgentLaunchComposition.Apply"/>: a custom command whose program is not named <c>pi</c> keeps its words.
    /// </summary>
    public static string Line(string executable, PiLaunchOptions options)
    {
        if (options.Managed && ManagedBlock(options.Contributions) is { } blocked)
            return options.Windows ? AgentLaunchComposition.BlockedWindowsCommand : AgentLaunchComposition.BlockedCommand(blocked);
        var program = Executable(executable);
        var start = options.Contributions.Count > 0 ? AgentLaunchComposition.Apply(program, "pi", options.Contributions, options.Windows) : program;
        // A blocked contribution turns the line into one that says why; Pi's own words would only follow it as unused arguments.
        if (start != program && AgentLaunchComposition.Blocked(options.Contributions) is not null) return start;
        var parts = new List<string> { start };
        // Pi refuses --session-id beside --session, -c or -r (docs/cli.md, Constraints), so a continued or picked session carries none.
        if (options.ResumeSession is { Length: > 0 } resume) parts.AddRange(["--session", ShellQuote(resume)]);
        else if (options.Continue) parts.Add("-c");
        else if (options.Pick) parts.Add("-r");
        else if (options.SessionId is { Length: > 0 } id) parts.AddRange(["--session-id", ShellQuote(id)]);
        if (options.Model is { Length: > 0 } model) parts.AddRange(["--model", ShellQuote(model)]);
        if (options.Thinking is { Length: > 0 } thinking) parts.AddRange(["--thinking", ShellQuote(thinking)]);
        if (options.Codemode) parts.AddRange(["--tools", "+codemode"]);
        if (options.McpExtension is { Length: > 0 } extension) parts.AddRange(["-e", ShellQuote(extension)]);
        if (options.SystemPrompt is { Length: > 0 } system) parts.AddRange(["--append-system-prompt", ShellQuote(system)]);
        // A resumed session continues where it stopped; an opening prompt belongs to a new one.
        var resuming = options.ResumeSession is { Length: > 0 } || options.Continue || options.Pick;
        if (!resuming && (options.Images.Count > 0 || options.InitialPrompt is { Length: > 0 }))
        {
            parts.Add("--");
            foreach (var image in options.Images) parts.Add(ShellQuote("@" + image));
            if (options.InitialPrompt is { Length: > 0 } prompt) parts.Add(ShellQuote(prompt));
        }
        var line = string.Join(" ", parts);
        return options.UiLaunch && !options.Windows ? UiLaunchPrefix + " " + line : line;
    }

    /// <summary>A new session id for one launch: letters and digits, as <c>--session-id</c> takes them.</summary>
    public static string NewSessionId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// The session a running Pi's command line names: the <c>--session-id</c> value, or the <c>--session</c> file; null when it names none.
    /// </summary>
    public static string? SessionOf(string arguments) =>
        SessionIdArgument().Match(arguments) is { Success: true } id ? id.Groups[1].Value
            : SessionFileArgument().Match(arguments) is { Success: true } file ? file.Groups[1].Value : null;

    /// <summary>Whether a recorded session is a session file rather than an id.</summary>
    public static bool IsSessionFile(string session) => session.EndsWith(".jsonl", StringComparison.Ordinal) || session.Contains('/') || session.Contains('\\');

    /// <summary>
    /// Whether the session a terminal's command line names (<see cref="SessionOf"/>: an id or a file) is the session stored in <paramref name="file"/>.
    /// Pi names its files <c>&lt;timestamp&gt;_&lt;id&gt;.jsonl</c>, so a recorded id matches the part after the first underscore.
    /// </summary>
    public static bool SessionMatches(string recorded, string file)
    {
        if (recorded.Length == 0 || file.Length == 0) return false;
        if (string.Equals(recorded.Replace('\\', '/'), file.Replace('\\', '/'), StringComparison.Ordinal)) return true;
        if (IsSessionFile(recorded)) return false;
        var name = Path.GetFileNameWithoutExtension(file);
        var underscore = name.IndexOf('_', StringComparison.Ordinal);
        return underscore >= 0 && string.Equals(name[(underscore + 1)..], recorded, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_./~+=:@%,-]+$")]
    private static partial Regex SafeWord();

    [GeneratedRegex(@"--session-id\s+'?([A-Za-z0-9][A-Za-z0-9._-]*)")]
    private static partial Regex SessionIdArgument();

    [GeneratedRegex(@"--session\s+'?(.+?\.jsonl)\b")]
    private static partial Regex SessionFileArgument();
}