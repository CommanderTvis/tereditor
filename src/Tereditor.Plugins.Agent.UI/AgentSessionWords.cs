using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>How every agent's pane names the session it describes: a chat, a terminal tab, or none.</summary>
public static class AgentSessionWords
{
    /// <summary>Said when no terminal and no chat of the agent is open.</summary>
    public const string NoSession = "No session is open";

    /// <summary>Under <see cref="NoSession"/>: what the pane shows then.</summary>
    public const string WouldLoad = "Showing what a new session here would load";

    /// <summary>The heading over a chat's context; a chat has no title until its first message.</summary>
    public static string Chat(string agent, string? title) =>
        title is { Length: > 0 } ? $"Context of the {agent} chat {TabNames.Quote(title)}" : $"Context of this {agent} chat";

    /// <summary>The heading over the context of a session in a terminal tab.</summary>
    public static string Tab(string agent, string title) => $"Context of {agent} in tab {TabNames.Quote(title)}";

    /// <summary>What the chat's conversation takes up now, or null while the agent has reported nothing.</summary>
    public static string? ChatTokens(long? used, long? window) => used is > 0 and var tokens
        ? window is > 0 and var size
            ? $"{TokenAmount.Abbreviate(tokens)} of {TokenAmount.Abbreviate(size)} tokens in this chat's context"
            : $"{TokenAmount.Abbreviate(tokens)} tokens in this chat's context"
        : null;
}