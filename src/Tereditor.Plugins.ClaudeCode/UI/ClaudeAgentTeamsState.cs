using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>The host's last answer on agent teams (already on outside tereditor; teammates as terminals possible), read in the background.</summary>
internal static class ClaudeAgentTeamsState
{
    public static AgentTeamsProbe? Current { get; private set; }

    /// <summary>Whether a launch may open teammates as terminals; before the host answered, teammates stay in the lead.</summary>
    public static bool TeammateTerminals => Current?.TeammateTerminals ?? false;

    public static async Task<AgentTeamsProbe?> RefreshAsync(IPluginUIContext context)
    {
        try { Current = await context.RequestAsync(ClaudeCodeContract.AgentTeamsGet, new NoParams()); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return Current;
    }
}