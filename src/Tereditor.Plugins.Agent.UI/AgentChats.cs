using Avalonia.Controls;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>What a start in the chat view does with the agent's earlier conversations.</summary>
public enum AgentChatStartKind
{
    /// <summary>Starts a new conversation.</summary>
    New,

    /// <summary>Continues the newest conversation of the workspace.</summary>
    Continue,

    /// <summary>Lists the workspace's earlier conversations to pick one.</summary>
    Resume
}

/// <summary>A permission mode a chat can start in: its id, its name and whether it skips the permission questions.</summary>
public sealed record AgentPermissionMode(string Id, string Name)
{
    /// <summary>The menus and pickers show it in the danger color.</summary>
    public bool Dangerous { get; init; }
}

/// <summary>One start of an agent in the chat view.</summary>
public sealed record AgentChatStart
{
    /// <summary>A new conversation, the newest one, or a pick from a list.</summary>
    public AgentChatStartKind Kind { get; init; }

    /// <summary>The model to start with; null keeps the agent's own.</summary>
    public string? Model { get; init; }

    /// <summary>The conversation to resume; null for none.</summary>
    public string? ResumeSessionId { get; init; }

    /// <summary>A first message to send; null for none.</summary>
    public string? Prompt { get; init; }

    /// <summary>Paths of images that go with the first message.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>The permission mode for this start: null follows the source's setting, empty leaves the agent's own.</summary>
    public string? PermissionMode { get; init; }
}

/// <summary>What an agent's own settings page asks of its shared chat-agent settings section.</summary>
public sealed record AgentChatSettingsOptions
{
    /// <summary>True when the agent's own page already owns the launch command and arguments (such as a managed source and model); those fields are then left out.</summary>
    public bool ManagesLaunch { get; init; }

    /// <summary>Environment variable names the plugin itself writes onto the chat agent: hidden from the Environment box and kept intact on save.</summary>
    public IReadOnlyList<string> ManagedEnvironment { get; init; } = [];
}

/// <summary>A plugin that owns the chat view of agents whose own plugin only starts them (ACP, for its child plugins).</summary>
public interface IAgentChatSource
{
    /// <summary>Whether an agent of <paramref name="pluginId"/> is set up and turned on, so a chat can start.</summary>
    bool Serves(string pluginId);

    /// <summary>The agent's own icon as SVG when the source has it on this computer; null otherwise.</summary>
    string? IconOf(string pluginId);

    /// <summary>The permission modes a new chat of the plugin's agent can start in, as far as they are known without starting it.</summary>
    IReadOnlyList<AgentPermissionMode> PermissionModes(string pluginId);

    /// <summary>Opens a chat tab, or the list of earlier conversations at <paramref name="anchor"/>. The source tells the user when it cannot.</summary>
    Task StartAsync(string workspaceId, string pluginId, AgentChatStart start, Control? anchor);

    /// <summary>Creates the shared chat-agent settings control for <paramref name="pluginId"/> (install, mode, launch, environment, folder, account), or <see langword="null"/> when this source provides none.</summary>
    Control? CreateSettings(string pluginId, AgentChatSettingsOptions? options = null) => null;
}

/// <summary>
/// The chat view as an agent's own plugin reaches it: a plugin may open only its own documents, so a child of ACP with a Presentation setting
/// asks here for its chat. UI thread only.
/// </summary>
public static class AgentChats
{
    private static readonly List<IAgentChatSource> sources = [];

    /// <summary>Raised when a source came or went, or the agents it serves changed.</summary>
    public static event Action? Changed;

    /// <summary>Adds a source while its plugin is on; dispose the result when it stops.</summary>
    public static IDisposable Register(IAgentChatSource source)
    {
        sources.Add(source);
        Changed?.Invoke();
        return new Registration(source);
    }

    /// <summary>Says that the agents a source serves, or their icons, changed.</summary>
    public static void Invalidate() => Changed?.Invoke();

    /// <summary>The source that can start a chat of the plugin's agent now, or null.</summary>
    public static IAgentChatSource? Find(string pluginId) => sources.LastOrDefault(source => source.Serves(pluginId));

    /// <summary>Creates the shared chat-agent settings section for <paramref name="pluginId"/>, or <see langword="null"/> when no chat source provides one.</summary>
    public static Control? CreateSettings(string pluginId, AgentChatSettingsOptions? options = null)
    {
        for (var i = sources.Count - 1; i >= 0; i--)
            if (sources[i].CreateSettings(pluginId, options) is { } view) return view;
        return null;
    }

    private sealed class Registration(IAgentChatSource source) : IDisposable
    {
        public void Dispose()
        {
            if (sources.Remove(source)) Changed?.Invoke();
        }
    }
}