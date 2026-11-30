using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The chips each ACP agent's chats hide: one choice per agent entry, kept in the plugin's settings (<see cref="AcpSettings.ChatHiddenChips"/>),
/// which the host stores for every client. A chat's agent comes from the tab icons, which know the chats this client started; for any other
/// chat (restored, or started on another client) the host is asked once, and the chat follows its agent's choice when the answer arrives.
/// Until then the chat shows the defaults, and a save waits for the answer so it never lands under another agent.
/// </summary>
internal sealed class AcpChipChoices(IPluginUIContext context, AcpTabIcons agents)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Task<IReadOnlyDictionary<string, string>>> lookups = [];

    public ChatChipChoices Choices => new(Hidden, SaveAsync, Watch);

    private IReadOnlyList<string>? Hidden(string workspaceId, string chatId) =>
        agents.AgentOf(workspaceId, chatId) is { } agent ? context.Settings<AcpSettings>().ChatHiddenChips.GetValueOrDefault(agent) : null;

    private async Task SaveAsync(string workspaceId, string chatId, IReadOnlyList<string> hidden)
    {
        var agent = agents.AgentOf(workspaceId, chatId) ?? await LookUpAsync(workspaceId, chatId)
            ?? throw new InvalidOperationException("The chat's agent is not known yet. Try again in a moment.");
        var settings = context.Settings<AcpSettings>();
        var all = new Dictionary<string, IReadOnlyList<string>>(settings.ChatHiddenChips) { [agent] = hidden };
        await context.UpdateSettingsAsync(ChatChipChoices.Member(settings with { ChatHiddenChips = all }, nameof(AcpSettings.ChatHiddenChips)));
    }

    private IDisposable Watch(string workspaceId, string chatId, Action changed)
    {
        var watch = new Watcher(context.OnSettings<AcpSettings>(_ => changed()));
        if (agents.AgentOf(workspaceId, chatId) is null) _ = FollowAsync(workspaceId, chatId, watch, changed);
        return watch;
    }

    private async Task FollowAsync(string workspaceId, string chatId, Watcher watch, Action changed)
    {
        if (await LookUpAsync(workspaceId, chatId) is not null && !watch.Disposed) changed();
    }

    // One question per workspace at a time; a chat the answer does not name is asked about again by its next watch or save.
    private async Task<string?> LookUpAsync(string workspaceId, string chatId)
    {
        Task<IReadOnlyDictionary<string, string>> lookup;
        lock (gate)
            if (!lookups.TryGetValue(workspaceId, out lookup!))
                lookups[workspaceId] = lookup = AskAsync(workspaceId);
        var chats = await lookup;
        lock (gate) if (lookups.GetValueOrDefault(workspaceId) == lookup) lookups.Remove(workspaceId);
        if (agents.SetAgents(workspaceId, chats)) Dispatcher.UIThread.Post(context.Invalidate);
        return agents.AgentOf(workspaceId, chatId);
    }

    private async Task<IReadOnlyDictionary<string, string>> AskAsync(string workspaceId)
    {
        try { return (await Task.Run(() => context.RequestAsync(AcpContract.ChatAgents, new AcpChatAgentsParams(workspaceId)).AsTask())).Agents; }
        catch (Exception error) when (error is not OperationCanceledException) { return new Dictionary<string, string>(); }
    }

    private sealed class Watcher(IDisposable settings) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            settings.Dispose();
        }
    }
}