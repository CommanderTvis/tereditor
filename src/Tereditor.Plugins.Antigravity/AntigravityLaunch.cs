using System.Text.RegularExpressions;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Antigravity;

/// <summary>What a terminal launch of Antigravity carries besides the program.</summary>
public sealed record AntigravityLaunchOptions
{
    public bool Windows { get; init; }
    /// <summary>Report the session's state to tereditor: the terminal's settings file (<see cref="AntigravityLaunch.SettingsFile"/>) goes in with <c>--settings</c>.</summary>
    public bool Report { get; init; }
    /// <summary>Give the session tereditor's tools, instructions and editor selection: the terminal's folder goes in with <c>--add-dir</c>.</summary>
    public bool Tools { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Mode { get; init; }
    /// <summary>Resume this conversation (<c>--conversation &lt;id&gt;</c>); wins over <see cref="Continue"/>.</summary>
    public string? Conversation { get; init; }
    /// <summary>Continue the newest conversation of the folder (<c>--continue</c>), as Antigravity itself records it.</summary>
    public bool Continue { get; init; }
    public string? SystemPrompt { get; init; }
    public string? InitialPrompt { get; init; }
    public IReadOnlyList<string> Images { get; init; } = [];
    /// <summary>What other plugins add to the launch.</summary>
    public IReadOnlyList<AgentLaunchContribution> Contributions { get; init; } = [];
}

/// <summary>
/// The command line that runs the Antigravity CLI in a terminal, shared by the launcher, the start button and the host's revive prefill. Every
/// flag is one <c>agy --help</c> lists (1.6.4, run with an empty home and nobody signed in). <see cref="SkipPermissions"/> is written only when the
/// user picked <see cref="AcpPermissions.Bypass"/>.
/// </summary>
public static partial class AntigravityLaunch
{
    public const string Program = "agy";

    /// <summary>A command-scoped marker distinguishing UI launches from an <c>agy</c> typed into a terminal.</summary>
    public const string UiLaunchPrefix = "TEREDITOR_UI_LAUNCH=antigravity";

    /// <summary>Where Antigravity's install instructions are.</summary>
    public const string InstallUrl = "https://antigravity.google/docs/install";

    /// <summary>The terminal variable naming the folder tereditor wrote for this terminal, in its own state directory.</summary>
    public const string DirectoryVariable = "TEREDITOR_ANTIGRAVITY_DIR";

    /// <summary>The session settings in that folder.</summary>
    public const string SettingsFile = "settings.json";

    /// <summary>The first version with every flag tereditor adds: <c>--no-server</c> came with 1.6.0 (the CLI's changelog).</summary>
    public static readonly Version ExtrasVersion = new(1, 6, 0);

    /// <summary>The <c>--mode</c> values <c>agy --help</c> lists.</summary>
    public static readonly IReadOnlyList<string> Modes = ["accept-edits", "auto", "plan"];

    /// <summary>The flag of <c>agy</c>, and of <c>agy acp</c>, that approves every tool without asking.</summary>
    public const string SkipPermissions = "--dangerously-skip-permissions";

    /// <summary>What a terminal can start in besides Antigravity's own setting, in the words the start menu and Settings show.</summary>
    public static readonly IReadOnlyList<(string Id, string Label)> PermissionModes =
        [("accept-edits", "Accept edits"), ("auto", "Auto"), ("plan", "Plan"), (AcpPermissions.Bypass, AcpPermissions.Label + " (dangerous)")];

    /// <summary>The <c>--effort</c> values <c>agy --help</c> lists.</summary>
    public static readonly IReadOnlyList<string> Efforts = ["none", "low", "medium", "high", "xhigh", "max"];

    public static string Executable(string command) => command.Trim() is { Length: > 0 } trimmed ? trimmed : Program;

    public static string ShellQuote(string word) => SafeWord().IsMatch(word) ? word : "'" + word.Replace("'", "'\\''") + "'";

    /// <summary>Whether this version takes what tereditor adds; a version that cannot be read does not.</summary>
    public static bool TakesExtras(string? version) => Version.TryParse(version?.TrimStart('v'), out var found) && found >= ExtrasVersion;

    /// <summary>
    /// <c>[TEREDITOR_UI_LAUNCH=antigravity] agy [--settings &lt;file&gt;] [--no-server --add-dir &lt;folder&gt;] [--conversation &lt;id&gt; | --continue]
    /// [--model &lt;m&gt;] [--effort &lt;e&gt;] [--mode &lt;m&gt; | --dangerously-skip-permissions] [--prompt-interactive &lt;text&gt;]</c>. The file and the folder come from
    /// <see cref="DirectoryVariable"/>, which the POSIX shell expands; a Windows line carries neither, nor the marker.
    /// </summary>
    public static string Line(string command, AntigravityLaunchOptions options)
    {
        var executable = Executable(command);
        var parts = new List<string> { options.Contributions.Count > 0 ? AgentLaunchComposition.Apply(executable, Program, options.Contributions, options.Windows) : executable };
        if (options.Report && !options.Windows) parts.AddRange(["--settings", $"\"${DirectoryVariable}/{SettingsFile}\""]);
        // A shared server the user turned on would not take this session's folder (Antigravity's Agent View docs), so the session runs its own.
        if (options.Tools && !options.Windows) parts.AddRange(["--no-server", "--add-dir", $"\"${DirectoryVariable}\""]);
        var resuming = options.Conversation is { Length: > 0 } || options.Continue;
        if (options.Conversation is { Length: > 0 } id) parts.AddRange(["--conversation", ShellQuote(id)]);
        else if (options.Continue) parts.Add("--continue");
        if (options.Model is { Length: > 0 } model) parts.AddRange(["--model", ShellQuote(model)]);
        if (options.Effort is { Length: > 0 } effort) parts.AddRange(["--effort", ShellQuote(effort)]);
        // Only agy's own names pass, so a hand-edited setting cannot put another word on the line.
        if (options.Mode is { Length: > 0 } mode && Modes.Contains(mode)) parts.AddRange(["--mode", mode]);
        else if (options.Mode == AcpPermissions.Bypass) parts.Add(SkipPermissions);
        if (!resuming && Opening(options) is { Length: > 0 } opening) parts.AddRange(["--prompt-interactive", ShellQuote(opening)]);
        var line = string.Join(" ", parts);
        return options.Windows ? line : UiLaunchPrefix + " " + line;
    }

    // agy has no flag for a session's own system text, so a start that brings one (a blueprint) says it at the head of its first message.
    // Images are named as @ paths at the head of the message, as in the other terminal agents. agy sends such a path as plain text; its model opens the file with its own tools.
    private static string Opening(AntigravityLaunchOptions options)
    {
        var message = string.Join(" ", options.Images.Select(image => "@" + image).Append(options.InitialPrompt ?? "").Where(part => part.Length > 0));
        return options.SystemPrompt is { Length: > 0 } system && message.Length > 0 ? system + "\n\n" + message : message;
    }

    /// <summary>The conversation id a running <c>agy</c>'s command line names, or null.</summary>
    public static string? ConversationOf(string arguments) => ConversationArgument().Match(arguments) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Whether a text has the shape of a conversation id (a UUID); nothing else is put on a command line or in a path.</summary>
    public static bool IsConversationId(string? id) => id is not null && ConversationId().IsMatch(id);

    [GeneratedRegex(@"^[A-Za-z0-9_./~+=:@%,-]+$")]
    private static partial Regex SafeWord();

    [GeneratedRegex(@"^[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$")]
    private static partial Regex ConversationId();

    // The flag of Go's flag package takes one or two dashes and a blank or an equals sign before its value.
    [GeneratedRegex(@"(?:^|\s)--?(?:conversation|resume|r)[=\s]['""]?([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\b")]
    private static partial Regex ConversationArgument();
}