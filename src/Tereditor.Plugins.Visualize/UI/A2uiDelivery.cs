using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// Button presses on their way to an agent tab of this client, per workspace and tab key. Each is offered to the tab's
/// <see cref="AgentPrompts"/> target in order: sent when the agent is idle at an empty prompt, put in unsent after a
/// draft or when the agent's state is unknown, and held while the agent works, shows a dialog or shows no prompt. Held
/// presses are offered again every second until they go or the user discards them. UI thread only.
/// </summary>
internal sealed class A2uiDelivery
{
    /// <summary>How often held presses are offered again.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long after a submit the next press waits, so the agent's hooks can report the turn it started.</summary>
    internal static readonly TimeSpan AfterSubmit = TimeSpan.FromSeconds(3);

    private sealed class Item(string text)
    {
        public string Text { get; } = text;
    }

    private sealed class Tab
    {
        public List<Item> Waiting { get; } = [];
        public string? Note { get; set; }
        public bool Pumping { get; set; }
        public DateTime SubmittedAt { get; set; } = DateTime.MinValue;
    }

    private readonly Dictionary<(string Workspace, string Tab), Tab> tabs = [];
    // Tabs the host has listed with surfaces; a chat that only shows inline A2UI is never listed.
    private readonly HashSet<(string Workspace, string Tab)> listed = [];
    private readonly Func<DateTime> now;
    private DispatcherTimer? timer;

    internal A2uiDelivery(Func<DateTime>? clock = null) => now = clock ?? (() => DateTime.UtcNow);

    /// <summary>Raised when a tab's note or its held presses change.</summary>
    internal event Action? Changed;

    /// <summary>Whether this client can deliver to the tab: a target for it is mounted here.</summary>
    internal static bool Delivers(string workspaceId, string tabKey) => AgentPrompts.Find(workspaceId, tabKey) is not null;

    /// <summary>What the pane says about the tab's last press, or null.</summary>
    internal string? Note(string workspaceId, string tabKey) => tabs.GetValueOrDefault((workspaceId, tabKey))?.Note;

    /// <summary>How many presses the tab holds.</summary>
    internal int Held(string workspaceId, string tabKey) => tabs.GetValueOrDefault((workspaceId, tabKey))?.Waiting.Count ?? 0;

    /// <summary>Queues a press for the tab and offers it now.</summary>
    internal Task Add(string workspaceId, string tabKey, string text)
    {
        var key = (workspaceId, tabKey);
        if (!tabs.TryGetValue(key, out var tab)) tabs[key] = tab = new Tab();
        tab.Waiting.Add(new Item(text));
        return Pump(key, tab);
    }

    /// <summary>Shows a note for the tab without a press of its own, such as the host typing one in unsent.</summary>
    internal void Say(string workspaceId, string tabKey, string text)
    {
        var key = (workspaceId, tabKey);
        if (!tabs.TryGetValue(key, out var tab)) tabs[key] = tab = new Tab();
        tab.Note = text;
        Changed?.Invoke();
    }

    /// <summary>Drops the tab's held presses and its note; nothing is written.</summary>
    internal void Discard(string workspaceId, string tabKey)
    {
        if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return;
        tab.Waiting.Clear();
        tab.Note = null;
        Changed?.Invoke();
        UpdateTimer();
    }

    /// <summary>The tab is gone: its held presses go with it.</summary>
    internal void Forget(string workspaceId, string tabKey)
    {
        if (tabs.Remove((workspaceId, tabKey), out var tab))
        {
            // A press being offered right now sees it is no longer wanted.
            tab.Waiting.Clear();
            Changed?.Invoke();
        }
        UpdateTimer();
    }

    /// <summary>
    /// The host's tabs with surfaces in a workspace: a tab it listed before and lists no more (closed, or its surfaces
    /// deleted) drops what waits. A tab it never listed, such as a chat with only inline A2UI, is left alone.
    /// </summary>
    internal void Keep(string workspaceId, IEnumerable<string> tabKeys)
    {
        var kept = tabKeys.Select(tab => (workspaceId, tab)).ToHashSet();
        foreach (var key in listed.Where(key => key.Workspace == workspaceId && !kept.Contains(key)).ToArray())
        {
            listed.Remove(key);
            Forget(key.Workspace, key.Tab);
        }
        listed.UnionWith(kept);
    }

    /// <summary>Offers every held press again; the timer calls it, and so can a check.</summary>
    internal async Task Retry()
    {
        foreach (var (key, tab) in tabs.ToArray())
            if (tab.Waiting.Count > 0) await Pump(key, tab);
    }

    private async Task Pump((string Workspace, string Tab) key, Tab tab)
    {
        if (tab.Pumping) return;
        tab.Pumping = true;
        try
        {
            while (tab.Waiting.Count > 0)
            {
                var item = tab.Waiting[0];
                if (AgentPrompts.Find(key.Workspace, key.Tab) is not { } target)
                {
                    tab.Note = Held(tab, "The agent's tab is not open here. The button press is sent when it is.");
                    break;
                }
                if (!target.SendsAtOnce && now() - tab.SubmittedAt < AfterSubmit)
                {
                    tab.Note = Held(tab, $"{target.AgentName} is starting on the last button press. This one is sent when it is done.");
                    break;
                }
                var step = await AgentPrompts.StepAsync(target, item.Text, () => tab.Waiting.Contains(item) && tabs.GetValueOrDefault(key) == tab);
                if (!tab.Waiting.Contains(item)) continue;
                tab.Note = Words(step, target.AgentName, tab);
                if (AgentPrompts.Waits(step)) break;
                tab.Waiting.Remove(item);
                if (step == AgentSubmitStep.Submit) tab.SubmittedAt = now();
            }
        }
        finally
        {
            tab.Pumping = false;
            Changed?.Invoke();
            UpdateTimer();
        }
    }

    /// <summary>The note when the host typed a press into a terminal this client cannot deliver to.</summary>
    internal const string TypedNote = "The button press was typed into the agent's prompt, unsent. Press Enter to send it.";

    private static string Held(Tab tab, string text) => tab.Waiting.Count > 1 ? $"{text} {tab.Waiting.Count} button presses wait." : text;

    /// <summary>The pane's note for a step.</summary>
    internal static string? Words(AgentSubmitStep step, string agent, int waiting = 1)
    {
        var text = step switch
        {
            AgentSubmitStep.Submit => null,
            AgentSubmitStep.InsertAfterDraft => $"Your draft is in {agent}'s prompt, so the button press was added after it, unsent. Press Enter to send both.",
            AgentSubmitStep.InsertUnknown => $"tereditor can't tell if {agent} is ready, so the button press was typed into its prompt, unsent. Press Enter to send it.",
            AgentSubmitStep.WaitBusy => $"{agent} is working. The button press is sent when it is done.",
            AgentSubmitStep.WaitDialog => $"{agent} is asking you something. The button press is sent after you answer and it is done.",
            _ => $"{agent} is not at its prompt. The button press is sent when the prompt is back."
        };
        return text is not null && AgentPrompts.Waits(step) && waiting > 1 ? $"{text} {waiting} button presses wait." : text;
    }

    private static string? Words(AgentSubmitStep step, string agent, Tab tab) => Words(step, agent, tab.Waiting.Count);

    private void UpdateTimer()
    {
        var waiting = tabs.Values.Any(tab => tab.Waiting.Count > 0);
        if (waiting && timer is null)
        {
            timer = new DispatcherTimer { Interval = RetryInterval };
            timer.Tick += (_, _) => _ = Retry();
            timer.Start();
        }
        else if (!waiting && timer is not null)
        {
            timer.Stop();
            timer = null;
        }
    }
}