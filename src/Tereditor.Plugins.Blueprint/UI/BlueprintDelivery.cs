using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Blueprint.UI;

/// <summary>
/// Messages about the user's changes on their way to the author's terminal, per workspace and in order. Each is sent only when the agent
/// waits at an empty prompt (<see cref="AgentPrompts"/>): typed into a busy agent, its Enter could answer a permission request. Held
/// messages are offered again every second and go with the terminal when it closes; the file has the changes either way. UI thread only.
/// </summary>
internal sealed class BlueprintDelivery : IDisposable
{
    // The agent's hooks need a moment to report the turn a message started; until then it still looks idle.
    private static readonly TimeSpan AfterSubmit = TimeSpan.FromSeconds(3);

    private sealed class Queue(string tabKey)
    {
        public string TabKey { get; } = tabKey;
        public Queue<string> Waiting { get; } = new();
        public string? Note { get; set; }
        public bool Pumping { get; set; }
        public long SubmittedAt { get; set; }
    }

    private readonly IPluginUIContext context;
    private readonly Dictionary<string, Queue> queues = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public BlueprintDelivery(IPluginUIContext context)
    {
        this.context = context;
        timer.Tick += (_, _) => { foreach (var workspace in queues.Keys.ToArray()) _ = Pump(workspace); };
    }

    /// <summary>Raised with the workspace when its note changes.</summary>
    public event Action<string>? Changed;

    /// <summary>What the pane says about the last message, or null when it was sent.</summary>
    public string? Note(string workspace) => queues.GetValueOrDefault(workspace)?.Note;

    /// <summary>Whether the author's terminal is open.</summary>
    public bool Open(string workspace, BlueprintAuthor? author) => author is BlueprintTerminalAuthor { TabKey: var tab }
        && context.Host().Terminals.GetValueOrDefault(workspace)?.Any(terminal => terminal.TabKey == tab) == true;

    public void Add(string workspace, string tabKey, string message)
    {
        if (queues.GetValueOrDefault(workspace) is not { } queue || queue.TabKey != tabKey) queues[workspace] = queue = new(tabKey);
        queue.Waiting.Enqueue(message);
        _ = Pump(workspace);
    }

    private async Task Pump(string workspace)
    {
        if (queues.GetValueOrDefault(workspace) is not { Pumping: false } queue) return;
        queue.Pumping = true;
        try
        {
            while (queue.Waiting.TryPeek(out var message))
            {
                if (!Open(workspace, new BlueprintTerminalAuthor(queue.TabKey))) { queue.Waiting.Clear(); queue.Note = null; break; }
                if (AgentPrompts.Find(workspace, queue.TabKey) is not { } target)
                {
                    queue.Note = "The agent is not ready. It hears of your change when it is.";
                    break;
                }
                if (queue.SubmittedAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(queue.SubmittedAt) < AfterSubmit)
                {
                    queue.Note = $"{target.AgentName} is working. It hears of your change when it is done.";
                    break;
                }
                var step = await AgentPrompts.StepAsync(target, message, () => queues.GetValueOrDefault(workspace) == queue);
                queue.Note = step switch
                {
                    AgentSubmitStep.Submit => null,
                    AgentSubmitStep.InsertAfterDraft => $"Your draft is in {target.AgentName}'s prompt, so the message about your change was added after it. Press Enter there to send both.",
                    AgentSubmitStep.InsertUnknown => $"The message about your change is in {target.AgentName}'s prompt. Press Enter there to send it.",
                    AgentSubmitStep.WaitBusy => $"{target.AgentName} is working. It hears of your change when it is done.",
                    AgentSubmitStep.WaitDialog => $"{target.AgentName} is asking you something. It hears of your change after you answer.",
                    _ => $"{target.AgentName} is not at its prompt. It hears of your change when the prompt is back."
                };
                if (AgentPrompts.Waits(step)) break;
                queue.Waiting.Dequeue();
                if (step == AgentSubmitStep.Submit) queue.SubmittedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        finally
        {
            queue.Pumping = false;
            Changed?.Invoke(workspace);
            timer.IsEnabled = queues.Values.Any(waiting => waiting.Waiting.Count > 0);
        }
    }

    public void Forget(string workspace) => queues.Remove(workspace);

    public void Dispose()
    {
        timer.Stop();
        queues.Clear();
    }
}