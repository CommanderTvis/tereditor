using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Agent.Host.Skills;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>The ACP plugin's host half: the agent list and the chat sessions over ACP agents' stdio.</summary>
public sealed class AcpHost : PluginHostModule
{
    /// <summary>Where the registry copy and installed agents live; the user's .tereditor/acp unless a check says otherwise.</summary>
    internal string? DataDirectory { get; init; }

    /// <summary>Starts an agent for a chat or a sign-in instead of running its program; only checks set it.</summary>
    internal Func<AcpAgentEntry, string, Task<IAcpTransport>>? Connect { get; init; }

    /// <summary>Reads the host's environment; a check gives an empty one so the machine's variables cannot change its answers.</summary>
    internal Func<string, string?> EnvironmentVariable { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>The user's home folder and the system folders searched for an installed program that tells the usage; a check sets both.</summary>
    internal string Home { get; init; } = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
    internal IReadOnlyList<string> SystemPrograms { get; init; } = OperatingSystem.IsWindows() ? [] : ["/opt/homebrew/bin", "/usr/local/bin"];

    public override PluginContract Contract => AcpContract.Contract;

    public override IJsonTypeInfoResolver Json => AcpHostJson.Default;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var chats = DataDirectory is { } directory
            ? new AcpChatHost(context, Connect) { DataDirectory = directory, EnvironmentVariable = EnvironmentVariable, Home = Home, SystemPrograms = SystemPrograms }
            : new AcpChatHost(context, Connect) { EnvironmentVariable = EnvironmentVariable, Home = Home, SystemPrograms = SystemPrograms };
        chats.Register();
        // The skill folders themselves are registered by the child plugins, which know the agent.
        var skills = AgentSkillInstaller.Serve(context);
        // Turning ACP off deletes what it downloaded; quitting does not. The disposer has already ended the chats, so no agent runs from these folders.
        context.OnUserDisabled(() =>
        {
            PluginDownloads.Purge(chats.Downloads);
            return ValueTask.CompletedTask;
        });
        return ValueTask.FromResult<PluginDisposer?>(() =>
        {
            skills.Dispose();
            return new ValueTask(chats.DisposeAsync());
        });
    }
}