using System.Text.Json;

namespace Tereditor.Plugins.ClaudeCode.Host.Teams;

/// <summary>The host's side of an agent-teams launch: what a revival puts back, and whether the user already turned the feature on.</summary>
internal static class AgentTeamsLaunch
{
    public const string Variable = "CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS";

    /// <summary>
    /// The variables a revived session needs again when its command (read from the process table, which holds no environment)
    /// carries a teammate mode; empty otherwise.
    /// </summary>
    public static string RevivePrefix(string command)
    {
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? mode = null;
        for (var index = 0; index < words.Length; index++)
        {
            if (words[index].StartsWith("--teammate-mode=", StringComparison.Ordinal)) mode = words[index]["--teammate-mode=".Length..];
            else if (words[index] == "--teammate-mode" && index + 1 < words.Length) mode = words[index + 1];
        }
        if (mode is null) return "";
        var path = mode == "tmux" && !OperatingSystem.IsWindows()
            ? $"PATH=\"${{{TmuxShim.DirectoryVariable}:+${TmuxShim.DirectoryVariable}:}}$PATH\" " : "";
        return $"{Variable}=\"${{{Variable}-1}}\" {path}";
    }

    /// <summary>Where agent teams are already on outside tereditor (the host's environment or Claude's user settings), and whether the shim can run.</summary>
    public static AgentTeamsProbe Probe(string? shimDirectory)
    {
        string? enabledBy = null;
        if (Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value && value != "0") enabledBy = $"{Variable}={value} in tereditor's environment";
        else
            foreach (var file in new[] { "settings.json", "settings.local.json" })
            {
                var path = Path.Combine(ClaudeEnvironment.ClaudeHome(), file);
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("env", out var env) &&
                        env.ValueKind == JsonValueKind.Object && env.TryGetProperty(Variable, out var set) && set.ToString() is { Length: > 0 } text && text != "0")
                    {
                        enabledBy = $"{Variable} in {path}";
                        break;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            }
        return new AgentTeamsProbe(enabledBy) { TeammateTerminals = shimDirectory is not null && CurlOnPath() };
    }

    private static bool CurlOnPath() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(directory => Path.IsPathRooted(directory) && File.Exists(Path.Combine(directory, "curl")));
}