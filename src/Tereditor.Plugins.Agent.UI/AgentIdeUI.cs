using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The app's half of a terminal agent's IDE context (<see cref="AgentIdeContract"/>, omp and Antigravity): it answers the host's requests with the workspace's active file and selection (the
/// editor state Codex's <c>/ide</c> reads, <see cref="EditorContextTracker"/>), and keeps each terminal's switch as the host last said.
/// </summary>
public sealed class AgentIdeUI
{
    private readonly IPluginUIContext context;
    private readonly Dictionary<(string WorkspaceId, string TabKey), AgentIdeState> states = [];

    /// <summary>Raised on the UI thread when a terminal's switch or connection changed.</summary>
    public event Action? Changed;

    /// <summary>Answers the host's requests for the plugin of <paramref name="context"/>.</summary>
    public AgentIdeUI(IPluginUIContext context)
    {
        this.context = context;
        var tracker = new EditorContextTracker(context);
        context.Subscribe(AgentIdeContract.Request, request =>
        {
            // As for Codex: the active window answers focused while the app is; a background window showing the workspace answers unfocused.
            if (tracker.Read(request.WorkspaceId) is not { } shown) return;
            var reply = new AgentIdeReply(request.RequestId, request.WorkspaceId, shown.Focused, Selection(shown));
            _ = Reply();

            async Task Reply()
            {
                try { await context.RequestAsync(AgentIdeContract.Reply, reply); }
                catch (Exception) { }
            }
        });
        context.Subscribe(AgentIdeContract.Changed, Remember);
    }

    /// <summary>The active file editor and its selection; an editor with no file (a new, unsaved one) gives none, as for Codex.</summary>
    public static AgentIdeSelection? Selection(EditorContextSnapshot shown)
    {
        if (shown.Active is not { Path.Length: > 0 } active || !shown.Editors.Any(editor => editor.Id == active.Id)) return null;
        return shown.Selection is { } selection
            ? new(active.Path, selection.StartLine, selection.StartColumn, selection.EndLine, selection.EndColumn, selection.Text, selection.Mapped)
            : new(active.Path, 1, 1, 1, 1, "", true);
    }

    private void Remember(AgentIdeState state)
    {
        states[(state.WorkspaceId, state.TabKey)] = state;
        Changed?.Invoke();
    }

    /// <summary>The terminal's state as last heard; null before the host was asked.</summary>
    public AgentIdeState? State(string workspaceId, string tabKey) => states.GetValueOrDefault((workspaceId, tabKey));

    /// <summary>Reads the terminal's state from the host (<paramref name="enabled"/> null) or sets its switch, off the UI thread.</summary>
    public async Task SendAsync(string workspaceId, string tabKey, bool? enabled)
    {
        try { Remember(await context.RequestAsync(AgentIdeContract.Context, new AgentIdeToggle(workspaceId, tabKey, enabled))); }
        catch (Exception) when (enabled is null) { }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't change IDE context"); }
    }
}
