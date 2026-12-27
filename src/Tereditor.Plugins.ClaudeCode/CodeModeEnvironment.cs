namespace Tereditor.Plugins.ClaudeCode;

/// <summary>
/// Claude Code's experimental code mode and the one variable that turns it on. A session started in code mode can be resumed
/// only with code mode on; Claude Code writes a <c>repl-mode</c> line to the session file. Tereditor never writes the user's
/// Claude settings: it sets the variable for the process it starts, and for a chat child also in the <c>env</c> block of a
/// <c>--settings</c> argument, because a headless run reads the variable only from there.
/// </summary>
/// <remarks>
/// Read from the 2.1.335 bundle and headless runs, not from a live code mode session. Resuming an ordinary session with the mode
/// on is no error: it goes on with the ordinary tools. So does a session where Claude Code refuses the mode (an API key helper,
/// a gateway, some policies).
/// </remarks>
public static class CodeModeEnvironment
{
    public const string Variable = "CLAUDE_CODE_EXPERIMENTAL_CODE_MODE";

    /// <summary>The value Claude Code documents for turning it on, and the off value its own messages name.</summary>
    public static string Value(bool on) => on ? "1" : "0";

    /// <summary>
    /// How Claude Code reads the variable: unset (null), on (1, true, yes, on), or off (empty, 0, false, no, off). Any other
    /// text it refuses, so it counts as unset here.
    /// </summary>
    public static bool? Parse(string? value)
    {
        if (value is null) return null;
        var text = value.Trim();
        if (text.Length == 0 || text is "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase) || text.Equals("no", StringComparison.OrdinalIgnoreCase)
            || text.Equals("off", StringComparison.OrdinalIgnoreCase)) return false;
        return text is "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase) || text.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || text.Equals("on", StringComparison.OrdinalIgnoreCase) ? true : null;
    }

    /// <summary>The value one source sets, with where it came from, as Settings names it.</summary>
    public static (bool On, string Source)? Configured(IReadOnlyDictionary<string, string> commandEnvironment, string? hostValue, string? settingsValue)
    {
        if (commandEnvironment.TryGetValue(Variable, out var assigned) && Parse(assigned) is { } fromCommand) return (fromCommand, "the launch command");
        if (Parse(hostValue) is { } fromHost) return (fromHost, "your environment");
        if (Parse(settingsValue) is { } fromSettings) return (fromSettings, "~/.claude/settings.json");
        return null;
    }

    /// <summary>The <c>--settings</c> argument that carries the variable to a headless run.</summary>
    public static string SettingsArgument(bool on) => $"{{\"env\":{{\"{Variable}\":\"{Value(on)}\"}}}}";
}