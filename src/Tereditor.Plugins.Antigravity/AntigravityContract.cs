using System.Text.Json.Serialization;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Antigravity;

/// <summary>How a tereditor start presents Antigravity: ACP's chat view (the default) or the <c>agy</c> CLI in a terminal tab.</summary>
public static class AntigravityPresentations
{
    public const string Chat = "chat";
    public const string Terminal = "terminal";
}

public sealed record AntigravitySettings
{
    /// <summary><see cref="AntigravityPresentations.Chat"/> (the default) or <see cref="AntigravityPresentations.Terminal"/>.</summary>
    public string Presentation { get; init; } = AntigravityPresentations.Chat;
    /// <summary>The executable a terminal start runs; the installation on PATH by default.</summary>
    public string Command { get; init; } = AntigravityLaunch.Program;
    /// <summary><c>--model</c>; blank uses Antigravity's default.</summary>
    public string Model { get; init; } = "";
    /// <summary><c>--effort</c>: one of <see cref="AntigravityLaunch.Efforts"/>; blank uses Antigravity's default.</summary>
    public string Effort { get; init; } = "";
    /// <summary>One of <see cref="AntigravityLaunch.PermissionModes"/> (<c>--mode</c>, or bypass); blank uses Antigravity's own setting.</summary>
    public string Mode { get; init; } = "";
    /// <summary>Give terminal sessions tereditor's MCP server, its instructions and the editor selection, from a folder tereditor owns.</summary>
    public bool Mcp { get; init; } = true;

    [JsonIgnore]
    public bool InTerminal => Presentation == AntigravityPresentations.Terminal;
}

/// <summary>Whether <c>agy</c> was found and what it can take.</summary>
/// <param name="Installed">Whether <c>agy --version</c> ran and exited cleanly.</param>
/// <param name="Command">The configured command.</param>
public sealed record AntigravityStatus(bool Installed, string Command)
{
    public string? Version { get; init; }
    /// <summary>Why the program is not usable; null when it is.</summary>
    public string? Detail { get; init; }
    /// <summary>Whether this version takes what tereditor adds to a launch (<see cref="AntigravityLaunch.ExtrasVersion"/>), on a system with a POSIX shell.</summary>
    public bool Extras { get; init; }
}

/// <summary>What an Antigravity terminal does, from the state its own title command reports.</summary>
public enum AntigravityActivity
{
    /// <summary>A state that says nothing about a turn: starting, signing in, or one tereditor does not know.</summary>
    Unknown,
    /// <summary>It waits at its prompt.</summary>
    Idle,
    /// <summary>It works on a turn.</summary>
    Running,
    /// <summary>It waits for the user's answer to a tool confirmation.</summary>
    Blocked,
    /// <summary>A turn ended and the user has not started another.</summary>
    Done,
    /// <summary>It reported an error.</summary>
    Failed
}

/// <summary>One report of an Antigravity terminal.</summary>
public sealed record AntigravityReport(string WorkspaceId, string TabKey, AntigravityActivity Activity)
{
    /// <summary>The conversation's id; null before the first message.</summary>
    public string? ConversationId { get; init; }
    public string? Title { get; init; }
    /// <summary>The model's name as Antigravity shows it.</summary>
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Cwd { get; init; }
    public AntigravityTokens? Tokens { get; init; }
}

/// <summary>The token counts Antigravity reports for its context window.</summary>
public sealed record AntigravityTokens(long Input, long Output, long CacheRead, long CacheWrite);

public sealed record AntigravityNoParams;

public sealed record AntigravityWorkspaceParams(string WorkspaceId);

public static class AntigravityContract
{
    public const int WireVersion = 2;

    public static readonly PluginMethod<AntigravityNoParams, AntigravityStatus> Status = new("status");
    /// <summary>The last report of each Antigravity terminal of a workspace.</summary>
    public static readonly PluginMethod<AntigravityWorkspaceParams, IReadOnlyList<AntigravityReport>> Reports = new("reports");
    /// <summary>An Antigravity terminal reported a state.</summary>
    public static readonly PluginChannel<AntigravityReport> Reported = PluginChannel<AntigravityReport>.Event("reported");

    /// <summary><see cref="ChatContract.Sessions"/> lists the conversations tereditor's terminals had in the workspace.</summary>
    public static readonly PluginContract Contract = PluginContract.Create<AntigravitySettings>(AntigravityManifest.Id, WireVersion,
        [Status, Reports, ChatContract.Sessions, AgentIdeContract.Reply, AgentIdeContract.Context],
        [Reported, AgentIdeContract.Request, AgentIdeContract.Changed], AntigravityJson.Default, ChatContract.Json, AgentIdeContract.Json);
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<AntigravityActivity>)])]
[JsonSerializable(typeof(AntigravitySettings))]
[JsonSerializable(typeof(AntigravityNoParams))]
[JsonSerializable(typeof(AntigravityStatus))]
[JsonSerializable(typeof(AntigravityWorkspaceParams))]
[JsonSerializable(typeof(IReadOnlyList<AntigravityReport>))]
[JsonSerializable(typeof(AntigravityReport))]
internal sealed partial class AntigravityJson : JsonSerializerContext;