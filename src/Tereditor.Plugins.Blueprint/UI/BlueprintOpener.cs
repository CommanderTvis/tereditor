using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Blueprint.UI;

internal sealed class BlueprintOpener(IPluginUIContext context, BlueprintStore store)
{
    public const string AuthorTab = "blueprint-author";
    private readonly Dictionary<string, Task> opening = [];

    public Task Open(string workspace)
    {
        if (opening.TryGetValue(workspace, out var pending)) return pending;
        var next = OpenOnce(workspace);
        opening[workspace] = next;
        _ = Forget(workspace, next);
        return next;
    }

    private async Task Forget(string workspace, Task operation)
    {
        try { await operation; }
        catch (Exception) { }
        finally { opening.Remove(workspace); }
    }

    // Resumes only the session the record names, with the agent that started it: a guessed "continue the last session", or another agent's
    // session, would hand the file to a conversation that knows nothing of it. Without a recorded session a fresh author starts.
    private async Task OpenOnce(string workspace)
    {
        var state = store.Get(workspace);
        if (state is null)
        {
            state = (await context.RequestAsync(BlueprintContract.Get, new(workspace))).State;
            store.Set(workspace, state);
        }
        if (state?.Author is BlueprintTerminalAuthor author)
        {
            if (context.Host().Terminals.GetValueOrDefault(workspace)?.Any(tab => tab.TabKey == author.TabKey) == true)
            {
                await context.OpenTerminalAsync(workspace, new() { TabKey = author.TabKey });
                context.FocusCompanion(new(workspace, author.TabKey), "blueprint");
                return;
            }
            if (author.AgentSessionId is { Length: > 0 } sessionId && context.Launchers().FirstOrDefault(launcher => launcher.Id == LauncherId(state.AgentId)) is { } launcher)
            {
                await context.OpenTerminalAsync(workspace, new() { TabKey = author.TabKey, Command = launcher.TerminalCommand(new() { ResumeSessionId = sessionId }) });
                context.FocusCompanion(new(workspace, author.TabKey), "blueprint");
                return;
            }
        }
        await Start(workspace, state?.Source ?? new BlueprintProduct(), Agent(state));
    }

    internal static string AgentName(BlueprintAgentId agentId) => agentId == BlueprintAgentId.Codex ? "Codex" : "Claude Code";

    internal static string LauncherId(BlueprintAgentId agentId) => agentId == BlueprintAgentId.Codex ? "codex" : "claude";

    /// <summary>The agent that opening this blueprint starts: its author's, or the user's default for a file no agent here has written.</summary>
    internal BlueprintAgentId Agent(BlueprintState? state) => state?.Author is not null ? state.AgentId : DefaultAgent();

    /// <summary>The user's default agent when it can author a blueprint and is available; otherwise Claude Code if available, then Codex, then Claude Code.</summary>
    private BlueprintAgentId DefaultAgent() => Preferred(context.Host().AppSettings.DefaultAgent) is { } preferred &&
        context.Launchers().Any(launcher => launcher.Id == LauncherId(preferred) && launcher.Availability().Available) ? preferred
        : context.Launchers().Any(launcher => launcher.Id == "claude" && launcher.Availability().Available)
        ? BlueprintAgentId.Claude : context.Launchers().Any(launcher => launcher.Id == "codex" && launcher.Availability().Available)
            ? BlueprintAgentId.Codex : BlueprintAgentId.Claude;

    /// <summary>The blueprint author for a default agent's plugin id, or null for an agent that cannot author one.</summary>
    internal static BlueprintAgentId? Preferred(string pluginId) => pluginId switch
    {
        "claude-code" => BlueprintAgentId.Claude,
        "codex" => BlueprintAgentId.Codex,
        _ => null
    };

    public async Task Start(string workspace, BlueprintSource source, BlueprintAgentId agentId = BlueprintAgentId.Claude)
    {
        var launcher = context.Launchers().FirstOrDefault(candidate => candidate.Id == LauncherId(agentId))
            ?? throw new InvalidOperationException($"Turn on the {AgentName(agentId)} plugin first. It writes the blueprint.");
        var availability = launcher.Availability();
        if (!availability.Available) throw new InvalidOperationException(availability.Reason ?? $"{launcher.Label} is unavailable on this host.");
        var opened = await context.RequestAsync(BlueprintContract.Open, new(workspace, source, agentId));
        store.Set(workspace, opened.State);
        var command = launcher.TerminalCommand(new() { SystemPrompt = opened.SystemPrompt, InitialPrompt = opened.Opening });
        await context.OpenTerminalAsync(workspace, new() { TabKey = AuthorTab, Command = command });
        await context.RequestAsync(BlueprintContract.SetAuthor, new(workspace, new BlueprintTerminalAuthor(AuthorTab)));
        store.Follow(workspace);
        context.FocusCompanion(new(workspace, AuthorTab), "blueprint");
    }
}