using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.Visualize.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// A surface button press no tool call waits for is sent to the agent with Enter only when its own status says it is
/// idle at an empty prompt. Busy, a dialog, a screen without a prompt: nothing is written and the press waits, then goes
/// once the agent is idle. A draft, or a state nobody reported: the press goes in unsent after the draft. Only the
/// user's own press is delivered this way. Covers the rule, a Claude Code terminal (fake screens, the real classifier),
/// a mounted chat and the renderer's user-action flag.
/// </summary>
internal static class A2uiSubmitChecks
{
    private const string Workspace = "/work/a2ui-submit", Tab = "term-submit";
    private const string Box = "────────────────────────────";
    private static readonly string[] EmptyPrompt = ["● done", Box, "❯ Message @agent…", Box, "  ? for shortcuts"];
    private static readonly string[] DraftPrompt = ["● done", Box, "❯ fix the build", Box, "  ? for shortcuts"];
    private static readonly string[] Picker = ["Do you want to proceed?", "❯ 1. Yes", "  2. No"];

    internal static void Run()
    {
        Rule();
        Terminal();
        RealTerminal();
        ClaudeChatUiChecks.SubmitToChat();
        UserActionOnly();
        Console.WriteLine("PASS a2ui submit: idle sends with Enter; busy, a dialog or no prompt waits; a draft or an unknown state inserts unsent; only real presses");
    }

    private static void Rule()
    {
        foreach (var queues in new[] { false, true })
            foreach (var prompt in Enum.GetValues<PromptState>())
            {
                Require(AgentPrompts.Decide(AgentInputStatus.Dialog, queues, prompt) == AgentSubmitStep.WaitDialog, $"A dialog always waits ({prompt}, queues {queues}).");
                Require(AgentPrompts.Decide(AgentInputStatus.Busy, false, prompt) == AgentSubmitStep.WaitBusy, $"A busy agent that does not queue waits ({prompt}).");
            }
        Require(AgentPrompts.Decide(AgentInputStatus.Idle, false, PromptState.Empty) == AgentSubmitStep.Submit, "Idle at an empty prompt submits.");
        Require(AgentPrompts.Decide(AgentInputStatus.Busy, true, PromptState.Empty) == AgentSubmitStep.Submit, "A busy agent that queues safely takes it.");
        Require(AgentPrompts.Decide(AgentInputStatus.Idle, false, PromptState.Draft) == AgentSubmitStep.InsertAfterDraft &&
            AgentPrompts.Decide(AgentInputStatus.Busy, true, PromptState.Draft) == AgentSubmitStep.InsertAfterDraft &&
            AgentPrompts.Decide(AgentInputStatus.Unknown, false, PromptState.Draft) == AgentSubmitStep.InsertAfterDraft, "A draft is never submitted: the press goes after it, unsent.");
        Require(AgentPrompts.Decide(AgentInputStatus.Unknown, false, PromptState.Empty) == AgentSubmitStep.InsertUnknown, "An unknown state never gets Enter.");
        foreach (var status in new[] { AgentInputStatus.Idle, AgentInputStatus.Unknown })
            Require(AgentPrompts.Decide(status, false, PromptState.NotAtPrompt) == AgentSubmitStep.WaitPrompt, $"No prompt on screen waits ({status}).");

        Require(ClaudeTerminalAccessory.InputStatus(null) == AgentInputStatus.Unknown && ClaudeTerminalAccessory.InputStatus(ClaudeCodeStatus.Blocked) == AgentInputStatus.Dialog &&
            ClaudeTerminalAccessory.InputStatus(ClaudeCodeStatus.Running) == AgentInputStatus.Busy && ClaudeTerminalAccessory.InputStatus(ClaudeCodeStatus.Done) == AgentInputStatus.Idle &&
            ClaudeTerminalAccessory.InputStatus(ClaudeCodeStatus.Idle) == AgentInputStatus.Idle && ClaudeTerminalAccessory.InputStatus(ClaudeCodeStatus.Failed) == AgentInputStatus.Idle,
            "Claude Code's hook statuses map to idle, busy, dialog or unknown.");
        Require(CodexTerminalFacts.InputStatus(null) == AgentInputStatus.Unknown && CodexTerminalFacts.InputStatus(CodexStatus.Blocked) == AgentInputStatus.Dialog &&
            CodexTerminalFacts.InputStatus(CodexStatus.Running) == AgentInputStatus.Busy && CodexTerminalFacts.InputStatus(CodexStatus.Done) == AgentInputStatus.Idle,
            "Codex's statuses map the same way.");
        Require(ChatPrompts.InputStatus(ChatStatus.Idle, 1) == AgentInputStatus.Dialog && ChatPrompts.InputStatus(ChatStatus.AwaitingPermission, 0) == AgentInputStatus.Dialog &&
            ChatPrompts.InputStatus(ChatStatus.Running, 0) == AgentInputStatus.Busy && ChatPrompts.InputStatus(ChatStatus.Starting, 0) == AgentInputStatus.Busy &&
            ChatPrompts.InputStatus(ChatStatus.Idle, 0) == AgentInputStatus.Idle && ChatPrompts.InputStatus(ChatStatus.Exited, 0) == AgentInputStatus.Unknown,
            "A chat with a pending permission or question is a dialog.");
    }

    private sealed class FakeTerminal : ITerminalAccessoryApi
    {
        public List<string> Events { get; } = [];
        public string[] Screen { get; set; } = [];
        public int Holds { get; private set; }
        public int Held { get; private set; }

        /// <summary>When set, the next screen read waits for it, so the status can change during the read.</summary>
        public TaskCompletionSource? ReadGate { get; set; }

        public string WorkspaceId => Workspace;
        public string TabKey => Tab;
        public bool AcceptsInput { get; set; } = true;
        public void Write(string data) => Events.Add("write:" + data);
        public void Paste(string text) => Events.Add("paste:" + text);

        public async Task<IReadOnlyList<string>> ReadScreenTailAsync(int lines)
        {
            if (ReadGate is { } gate)
            {
                ReadGate = null;
                await gate.Task;
            }
            return Screen;
        }

        public IDisposable HoldInput()
        {
            Holds++;
            Held++;
            return new Release(() => Held--);
        }

        public void Focus() { }
        public void SetKeyEncoding(TerminalKeyEncoding encoding) { }

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private static void Terminal()
    {
        var terminal = new FakeTerminal { Screen = EmptyPrompt };
        var status = AgentInputStatus.Idle;
        var serves = true;
        var clock = DateTime.UtcNow;
        var delivery = new A2uiDelivery(() => clock);
        using var registration = AgentPrompts.Register(new TerminalPromptTarget(terminal, "Claude Code", () => serves, () => status, ClaudeTerminalAccessory.Prompt));
        string? Note() => delivery.Note(Workspace, Tab);
        int Held() => delivery.Held(Workspace, Tab);
        void Settle(Task task)
        {
            Until(() => task.IsCompleted);
            Require(terminal.Held == 0, "Every input hold ends.");
        }
        void Press(string text)
        {
            clock += TimeSpan.FromSeconds(10);
            Settle(delivery.Add(Workspace, Tab, text));
        }
        void Retry()
        {
            clock += TimeSpan.FromSeconds(10);
            Settle(delivery.Retry());
        }
        string[] Since(int from) => [.. terminal.Events.Skip(from)];

        Require(A2uiDelivery.Delivers(Workspace, Tab), "A terminal that runs the agent is a target.");

        // Idle at an empty prompt: a bracketed paste, then Enter on its own, under an input hold.
        Press("idle");
        Require(Since(0).SequenceEqual(["paste:idle", "write:\r"]) && Held() == 0 && Note() is null && terminal.Holds == 1,
            $"Idle at an empty prompt pastes the press and then sends Enter, got [{string.Join(", ", terminal.Events)}].");

        // Busy: nothing is written; it goes with Enter when the agent is idle again.
        var mark = terminal.Events.Count;
        status = AgentInputStatus.Busy;
        Press("busy");
        Require(Since(mark).Length == 0 && Held() == 1 && Note()?.Contains("Claude Code is working", StringComparison.Ordinal) == true, $"A busy agent gets nothing, got note '{Note()}'.");
        Retry();
        Require(Since(mark).Length == 0, "It still waits while the agent works.");
        status = AgentInputStatus.Idle;
        Retry();
        Require(Since(mark).SequenceEqual(["paste:busy", "write:\r"]) && Held() == 0 && Note() is null, "The held press is sent once the agent is idle.");

        // A dialog the hooks report (a permission request): nothing; then a question picker the hooks do not report
        // still shows no prompt, so nothing; then the prompt is back and the press goes.
        mark = terminal.Events.Count;
        status = AgentInputStatus.Dialog;
        Press("dialog");
        Require(Since(mark).Length == 0 && Note()?.Contains("is asking you something", StringComparison.Ordinal) == true, $"A permission request gets nothing, got note '{Note()}'.");
        status = AgentInputStatus.Idle;
        terminal.Screen = Picker;
        Retry();
        Require(Since(mark).Length == 0 && Held() == 1 && Note()?.Contains("not at its prompt", StringComparison.Ordinal) == true, $"An open picker gets nothing, got note '{Note()}'.");
        terminal.Screen = EmptyPrompt;
        Retry();
        Require(Since(mark).SequenceEqual(["paste:dialog", "write:\r"]), "Once the prompt is back the press goes.");

        // The status turns to a dialog while the screen is read: nothing is written.
        mark = terminal.Events.Count;
        var gate = new TaskCompletionSource();
        terminal.ReadGate = gate;
        clock += TimeSpan.FromSeconds(10);
        var racing = delivery.Add(Workspace, Tab, "race");
        status = AgentInputStatus.Dialog;
        gate.SetResult();
        Settle(racing);
        Require(Since(mark).Length == 0 && Held() == 1, "A dialog that opens during the read stops the write.");
        status = AgentInputStatus.Idle;
        Retry();
        Require(Since(mark).SequenceEqual(["paste:race", "write:\r"]), "It goes when the agent is idle again.");

        // A draft: the press goes after it, unsent, so the draft is never submitted.
        mark = terminal.Events.Count;
        terminal.Screen = DraftPrompt;
        Press("draft");
        Require(Since(mark).SequenceEqual(["paste: draft"]) && Held() == 0 && Note()?.Contains("Your draft", StringComparison.Ordinal) == true,
            $"A draft gets the press after it, without Enter, got [{string.Join(", ", Since(mark))}] and '{Note()}'.");

        // No status report yet (Claude's trust prompt comes before any hook): typed in unsent.
        mark = terminal.Events.Count;
        terminal.Screen = EmptyPrompt;
        status = AgentInputStatus.Unknown;
        Press("unknown");
        Require(Since(mark).SequenceEqual(["paste:unknown"]) && Note()?.Contains("can't tell", StringComparison.Ordinal) == true, "An unknown state never gets Enter.");

        // Two presses while busy: both wait, in order; the second waits for the first's turn.
        mark = terminal.Events.Count;
        status = AgentInputStatus.Busy;
        Press("first");
        Press("second");
        Require(Since(mark).Length == 0 && Held() == 2 && Note()?.Contains("2 button presses wait", StringComparison.Ordinal) == true, $"Held presses are counted, got '{Note()}'.");
        status = AgentInputStatus.Idle;
        Settle(delivery.Retry());
        Require(Since(mark).SequenceEqual(["paste:first", "write:\r"]) && Held() == 1, "Right after a submit the next press waits for the turn it started.");
        Retry();
        Require(Since(mark).SequenceEqual(["paste:first", "write:\r", "paste:second", "write:\r"]) && Held() == 0, "Then the next goes.");

        // Discard drops what waits; nothing is written later.
        mark = terminal.Events.Count;
        status = AgentInputStatus.Busy;
        Press("discarded");
        delivery.Discard(Workspace, Tab);
        status = AgentInputStatus.Idle;
        Retry();
        Require(Since(mark).Length == 0 && Held() == 0 && Note() is null, "A discarded press is never written.");

        // A view that only watches another client's terminal cannot write: no target, so the host types instead.
        terminal.AcceptsInput = false;
        Require(!A2uiDelivery.Delivers(Workspace, Tab), "A terminal this view cannot write to is not a target.");
        terminal.AcceptsInput = true;

        // The host's own unsent typing is said in the pane, and Dismiss hides it.
        delivery.Say(Workspace, Tab, A2uiDelivery.TypedNote);
        Require(Note() == A2uiDelivery.TypedNote && Held() == 0, "The host's unsent typing has a note.");
        delivery.Discard(Workspace, Tab);
        Require(Note() is null, "Dismiss hides the note.");

        // A tab the host never listed (a chat with only inline A2UI) keeps what waits when another tab publishes.
        status = AgentInputStatus.Busy;
        Press("inline");
        delivery.Keep(Workspace, ["other-tab"]);
        Require(Held() == 1, "A publish for another tab leaves an unlisted tab's presses alone.");
        delivery.Discard(Workspace, Tab);
        status = AgentInputStatus.Idle;

        // A terminal whose agent is gone is no target; a press held for it stays held.
        serves = false;
        Require(!A2uiDelivery.Delivers(Workspace, Tab), "A terminal without the agent is not a target.");
        Press("gone");
        Require(Since(mark).Length == 0 && Held() == 1, "A press for a tab without a target waits.");
        delivery.Keep(Workspace, [Tab]);
        delivery.Keep(Workspace, []);
        Require(Held() == 0, "A listed tab that lost its surfaces drops what waits.");
    }

    // The real terminal view: a paste and Enter written under an input hold reach the shell (the hold keeps out only the
    // user's own keys), and a view that only watches writes nothing and says so.
    private static void RealTerminal()
    {
        var backend = new FileDropChecks.RecordingTerminal();
        using var terminal = new Tereditor.UI.Terminal.TerminalView(_ => backend, new(Workspace, "a2ui-submit-real", "", "a2ui-submit-client"));
        var window = new Window { Content = terminal, Width = 400, Height = 200 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Require(terminal.AcceptsInput, "A started terminal this view holds accepts input.");
            using (terminal.HoldInput())
            {
                Require(terminal.InputHeld, "The hold is on.");
                terminal.Paste("[A2UI action]");
                terminal.Write("\r");
            }
            Require(backend.Writes.SequenceEqual(["[A2UI action]", "\r"]), $"A paste and Enter under a hold reach the shell, got [{string.Join("|", backend.Writes)}].");
            backend.Displace();
            Until(() => !terminal.AcceptsInput, "a view that only watches does not accept input");
            terminal.Write("late");
            Require(backend.Writes.Count == 2, "A view that only watches writes nothing.");
        }
        finally { window.Close(); }
    }

    private sealed class FlagHost : IA2uiViewHost
    {
        public List<(string Kind, bool UserAction)> Sent { get; } = [];
        public bool LoadWebMediaAutomatically => false;
        public void Send(IReadOnlyList<JsonObject> messages, bool userAction) => Sent.AddRange(messages.Select(message => (message.ContainsKey("action") ? "action" : "other", userAction)));
        public void Edited(string surfaceId, string path, JsonNode? value) { }
        public Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token) => Task.FromResult<A2uiMediaBytes?>(null);
        public void OpenUrl(string url) { }
        public void OpenMedia(string surfaceId, string url) { }
    }

    // Only the user's press of a Button is flagged as theirs; what the surface reports while it draws is not.
    private static void UserActionOnly()
    {
        var session = new A2uiSession();
        session.Process([
            JsonNode.Parse($$$"""{"version":"1.0","createSurface":{"surfaceId":"s","catalogId":"{{{A2uiProtocol.BasicCatalogId}}}"}}"""),
            JsonNode.Parse("""{"version":"1.0","updateComponents":{"surfaceId":"s","components":[{"id":"root","component":"Button","child":"t","action":{"event":{"name":"go"}}},{"id":"t","component":"Text","text":"Go"}]}}""")]);
        session.TakeOutbox();
        var host = new FlagHost();
        var view = new A2uiSurfaceView(session, "s", host);
        var window = new Window { Width = 400, Height = 300, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            session.ReportError("EXPRESSION_ERROR", "drawn", "s");
            view.Refresh();
            Require(host.Sent.SequenceEqual([("other", false)]), $"A message the surface emits while drawing is not a user action, got {string.Join(", ", host.Sent)}.");
            var button = (Button)view.ControlFor("root")!;
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(host.Sent.Count == 2 && host.Sent[1] == ("action", true), $"The user's press is, got {string.Join(", ", host.Sent)}.");
        }
        finally { window.Close(); }
    }
}