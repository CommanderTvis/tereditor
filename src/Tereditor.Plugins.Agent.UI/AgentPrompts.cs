using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>What an agent's own status reports say it is doing, as far as sending it a prompt goes.</summary>
public enum AgentInputStatus
{
    /// <summary>No report yet, or one that says nothing about the prompt.</summary>
    Unknown,

    /// <summary>Waiting at its prompt for the user.</summary>
    Idle,

    /// <summary>Working on a turn.</summary>
    Busy,

    /// <summary>Showing a permission request, a question or another dialog that Enter would answer.</summary>
    Dialog
}

/// <summary>What happened to text offered to an agent (<see cref="AgentPrompts.StepAsync"/>).</summary>
public enum AgentSubmitStep
{
    /// <summary>Sent: put in the prompt and submitted with Enter, or sent as a chat message.</summary>
    Submit,

    /// <summary>Put after the user's draft, unsent, so the draft is never sent with it.</summary>
    InsertAfterDraft,

    /// <summary>Put in the prompt, unsent, because the agent's state is unknown.</summary>
    InsertUnknown,

    /// <summary>Nothing written: the agent is working and does not queue safely.</summary>
    WaitBusy,

    /// <summary>Nothing written: the agent shows a dialog.</summary>
    WaitDialog,

    /// <summary>Nothing written: no prompt is recognizable on the screen.</summary>
    WaitPrompt
}

/// <summary>
/// An agent tab that can take text on the user's behalf: a terminal running an agent, or a chat. Its plugin registers
/// it while the tab is mounted in this client (<see cref="AgentPrompts.Register"/>). Members other than
/// <see cref="ReadPromptAsync"/> read in-memory state and run on the UI thread.
/// </summary>
public interface IAgentPromptTarget
{
    /// <summary>The tab's workspace.</summary>
    string WorkspaceId { get; }

    /// <summary>The tab's key: a terminal's tab key or a chat's id.</summary>
    string TabKey { get; }

    /// <summary>The agent's name for notices, such as "Claude Code".</summary>
    string AgentName { get; }

    /// <summary>Whether this plugin's agent runs in the tab now; a terminal accessory exists for every terminal.</summary>
    bool Serves { get; }

    /// <summary>The agent's status as its own hooks or protocol last reported it.</summary>
    AgentInputStatus Status { get; }

    /// <summary>Whether a prompt submitted while the agent works is queued safely rather than read as an answer.</summary>
    bool QueuesWhileBusy { get; }

    /// <summary>
    /// Whether a send is taken at once, whatever the agent is doing, with no draft or screen to read: a chat (the host steers the running turn,
    /// or stops it and runs the message first). Only a dialog still holds it. A terminal never does.
    /// </summary>
    bool SendsAtOnce => false;

    /// <summary>Sends the text at once, as <see cref="SendsAtOnce"/> says; other queued messages keep their place behind it.</summary>
    Task SubmitNowAsync(string text) => SubmitAsync(text);

    /// <summary>Reads what the prompt shows, off the UI thread. A chat answers <see cref="PromptState.Empty"/>: its draft never joins a sent message.</summary>
    Task<PromptState> ReadPromptAsync();

    /// <summary>Holds the user's keys out of the prompt while it is read and written; dispose to end the hold.</summary>
    IDisposable HoldInput();

    /// <summary>Sends the text as its own prompt (bracketed paste, then Enter in a terminal), under the caller's input hold.</summary>
    Task SubmitAsync(string text);

    /// <summary>Puts the text in the prompt unsent, after a space when it follows a draft.</summary>
    void Insert(string text, bool afterDraft);
}

/// <summary>
/// The agent tabs of this client that can take text, and the one rule for when text may be sent with Enter: only when
/// the agent's own status says it waits at its prompt (or it queues safely while busy) and its prompt holds no draft. A
/// dialog, a busy agent that does not queue, or a screen without a prompt writes nothing; a draft or an unknown state
/// puts the text in unsent. UI thread only.
/// </summary>
public static class AgentPrompts
{
    private static readonly List<IAgentPromptTarget> targets = [];

    /// <summary>Adds a target while its tab is mounted; dispose the result when it goes.</summary>
    public static IDisposable Register(IAgentPromptTarget target)
    {
        targets.Add(target);
        return new Registration(target);
    }

    private sealed class Registration(IAgentPromptTarget target) : IDisposable
    {
        public void Dispose() => targets.Remove(target);
    }

    /// <summary>The target serving that tab now, or null.</summary>
    public static IAgentPromptTarget? Find(string workspaceId, string tabKey) =>
        targets.LastOrDefault(target => target.WorkspaceId == workspaceId && target.TabKey == tabKey && target.Serves);

    /// <summary>The rule, as a pure function over the agent's status and its prompt.</summary>
    public static AgentSubmitStep Decide(AgentInputStatus status, bool queuesWhileBusy, PromptState prompt) => status switch
    {
        AgentInputStatus.Dialog => AgentSubmitStep.WaitDialog,
        AgentInputStatus.Busy when !queuesWhileBusy => AgentSubmitStep.WaitBusy,
        _ when prompt == PromptState.NotAtPrompt => AgentSubmitStep.WaitPrompt,
        _ when prompt == PromptState.Draft => AgentSubmitStep.InsertAfterDraft,
        AgentInputStatus.Unknown => AgentSubmitStep.InsertUnknown,
        _ => AgentSubmitStep.Submit
    };

    /// <summary>Whether the step left the text unwritten, to be offered again later.</summary>
    public static bool Waits(AgentSubmitStep step) => step is AgentSubmitStep.WaitBusy or AgentSubmitStep.WaitDialog or AgentSubmitStep.WaitPrompt;

    /// <summary>
    /// Offers text to the target once: reads its prompt off the UI thread under an input hold, decides again with the
    /// status as it is after the read, and writes only then. Call from the UI thread and await it.
    /// </summary>
    /// <param name="target">The tab.</param>
    /// <param name="text">One line of text.</param>
    /// <param name="stillWanted">Whether the text should still go after the read (not discarded, tab unchanged).</param>
    /// <returns>What happened; a waiting step wrote nothing.</returns>
    public static async Task<AgentSubmitStep> StepAsync(IAgentPromptTarget target, string text, Func<bool> stillWanted)
    {
        if (target.SendsAtOnce)
        {
            if (target.Status == AgentInputStatus.Dialog) return AgentSubmitStep.WaitDialog;
            if (!target.Serves || !stillWanted()) return AgentSubmitStep.WaitPrompt;
            await target.SubmitNowAsync(text);
            return AgentSubmitStep.Submit;
        }
        // A dialog or a busy agent needs no screen read to know nothing may be written.
        var early = Decide(target.Status, target.QueuesWhileBusy, PromptState.Empty);
        if (early is AgentSubmitStep.WaitBusy or AgentSubmitStep.WaitDialog) return early;
        using (target.HoldInput())
        {
            PromptState prompt;
            try { prompt = await target.ReadPromptAsync(); }
            catch (Exception error) when (error is not OperationCanceledException) { prompt = PromptState.NotAtPrompt; }
            if (!target.Serves || !stillWanted()) return AgentSubmitStep.WaitPrompt;
            var step = Decide(target.Status, target.QueuesWhileBusy, prompt);
            if (step == AgentSubmitStep.Submit) await target.SubmitAsync(text);
            else if (step is AgentSubmitStep.InsertAfterDraft or AgentSubmitStep.InsertUnknown) target.Insert(text, step == AgentSubmitStep.InsertAfterDraft);
            return step;
        }
    }
}

/// <summary>
/// A terminal running an agent, as a prompt target: its prompt is read from the screen's bottom rows with the agent's
/// classifier, text is pasted (bracketed where the agent asked for it) and Enter is a separate carriage return.
/// </summary>
/// <param name="terminal">The terminal accessory's handle.</param>
/// <param name="agentName">The agent's name for notices.</param>
/// <param name="serves">Whether the agent runs in the terminal now.</param>
/// <param name="status">The agent's status from its hooks.</param>
/// <param name="classify">The agent's prompt classifier over the screen tail.</param>
public sealed class TerminalPromptTarget(ITerminalAccessoryApi terminal, string agentName, Func<bool> serves, Func<AgentInputStatus> status, Func<IReadOnlyList<string>, PromptState> classify) : IAgentPromptTarget
{
    /// <inheritdoc />
    public string WorkspaceId => terminal.WorkspaceId;

    /// <inheritdoc />
    public string TabKey => terminal.TabKey;

    /// <inheritdoc />
    public string AgentName => agentName;

    /// <summary>Whether the agent runs in the terminal and this view can write to it (not while it only watches another client's).</summary>
    public bool Serves => serves() && terminal.AcceptsInput;

    /// <inheritdoc />
    public AgentInputStatus Status => status();

    /// <summary>
    /// Never: an agent that queues typed prompts could still open a permission dialog between the screen read and Enter,
    /// and Enter would answer it. A terminal waits for the agent to be idle.
    /// </summary>
    public bool QueuesWhileBusy => false;

    /// <inheritdoc />
    public async Task<PromptState> ReadPromptAsync() => classify(await terminal.ReadScreenTailAsync(PromptGuard.TailLines));

    /// <inheritdoc />
    public IDisposable HoldInput() => terminal.HoldInput();

    /// <summary>
    /// Pastes the text, lets the agent's paste handling settle, then writes Enter on its own: a carriage return in the
    /// same burst as the text can be read as part of the paste (Codex's paste-burst handling, Claude Code's paste detection).
    /// </summary>
    public async Task SubmitAsync(string text)
    {
        terminal.Paste(text);
        await Task.Delay(EnterDelay);
        terminal.Write("\r");
    }

    /// <summary>How long Enter waits after the paste.</summary>
    public static readonly TimeSpan EnterDelay = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public void Insert(string text, bool afterDraft) => terminal.Paste(afterDraft ? " " + text : text);
}