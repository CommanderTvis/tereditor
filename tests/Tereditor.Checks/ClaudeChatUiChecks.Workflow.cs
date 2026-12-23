using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode.Host.Chat;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

internal static partial class ClaudeChatUiChecks
{
    private const string SmokeScript = "export const meta = {\n  name: 'env-smoke-test',\n  description: 'Small read-only fan-out that checks the tools of this machine',\n  phases: ['Check'],\n}\nphase('Check')";
    private static readonly string[] SmokeAgents = ["check:shell", "check:uv", "check:db", "check:git", "check:node", "check:net"];

    // The stream of a six-agent workflow, folded as the host folds it, and drawn: the card's line, chips and spinners, the strip above the
    // chat, and when "Jump to latest" shows.
    private static void WorkflowDisplay()
    {
        var folder = new ChatFolder();
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Running) };
        void Feed(object frame)
        {
            folder.Apply(JsonSerializer.SerializeToElement(frame));
            var (items, header, _) = folder.Drain();
            foreach (var item in items) chat.Push(Item(item));
            if (header is not null) chat.Push(new ChatHeaderPush(Workspace, Chat, header));
        }
        static object Progress(string latest, params string[] states) => new
        {
            type = "system",
            subtype = "task_progress",
            task_id = "wjhkw9m83",
            tool_use_id = "toolu_smoke",
            description = latest,
            last_tool_name = latest,
            usage = new { total_tokens = 10, tool_uses = 1, duration_ms = 11_000 },
            workflow_progress = states.Select((state, index) => (object)new Dictionary<string, object?>
            {
                ["type"] = "workflow_agent",
                ["index"] = index,
                ["label"] = SmokeAgents[index],
                ["phaseIndex"] = 0,
                ["phaseTitle"] = "Check",
                ["state"] = state,
                ["startedAt"] = 1000L,
                ["lastProgressAt"] = 3000L,
                ["lastToolSummary"] = state == "progress" ? "Run a version command" : null,
                ["resultPreview"] = state == "done" ? "found" : null,
                ["error"] = state == "error" ? "Database did not answer" : null
            }).Prepend(new { type = "workflow_phase", index = 0, title = "Check" }).ToArray()
        };

        Feed(new { type = "assistant", uuid = "sa", message = new { id = "sm", content = new object[] { new { type = "tool_use", id = "toolu_smoke", name = "Workflow", input = new { script = SmokeScript } } } }, parent_tool_use_id = (string?)null });
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 700, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window);
            Feed(new { type = "system", subtype = "task_started", task_id = "wjhkw9m83", task_type = "local_workflow", tool_use_id = "toolu_smoke", description = "Small read-only fan-out that checks the tools of this machine", is_backgrounded = true });
            Feed(Progress("check:uv", "progress", "progress", "progress", "done", "done", "done"));
            Frame(window); Frame(window);

            ChatToolItem Card() => (ChatToolItem)view.Transcript.Item("toolu_smoke")!;
            (string Text, List<ChatHit> Tips, int Spinners) Drawn(bool open, double width = 700)
            {
                using var layout = ChatRowLayout.Build(new ChatRow(Card(), 0, 1, open, null), width, true);
                Require(layout.OwnHits.All(hit => hit.Bounds.Right <= width + 0.5 && hit.Bounds.Left >= -0.5), $"A workflow card stays inside a {width} pixel pane.");
                return (string.Join("|", layout.Parts().Select(part => part.Text)), [.. layout.OwnHits.Where(hit => hit.Kind == ChatHitKind.Tip)], layout.Spinners.Count);
            }
            string Strip() => string.Join("|", view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatTask_wjhkw9m83").GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            int Turning() => view.List.GetVisualDescendants().Count(visual => visual.GetType().Name == "ChatSpinner");

            Require(ToolCards.Header(Card()) is { Name: "Workflow", Secondary: "env-smoke-test \u00B7 Check" } && ToolCards.Secondary(Card()) == "3/6 \u00B7 Running",
                $"The title names the workflow and its phase, and the line counts the agents ({ToolCards.Header(Card()).Secondary}; {ToolCards.Secondary(Card())}).");
            var closed = Drawn(false);
            Require(SmokeAgents.All(closed.Text.Contains) && closed.Spinners == 3, $"A closed card names all six agents, three of them turning ({closed.Spinners}): {closed.Text}");
            Require(!closed.Text.Contains("wjhkw9m83") && closed.Tips.Any(hit => hit.Arg == "Task wjhkw9m83"), "The task id is in the tooltip, not in the line.");
            Require(closed.Tips.Count(hit => SmokeAgents.Any(label => hit.Arg!.StartsWith(label, StringComparison.Ordinal))) == 6, "Every chip tells its agent's state in a tooltip.");
            var open = Drawn(true);
            Require(open.Text.Contains("check:shell: Run a version command") && open.Text.Contains("check:git: found (2\u00A0s)") && open.Spinners == 3, $"An open card says what each agent does or found: {open.Text}");
            Drawn(false, 240);
            Require(Turning() == 3, $"The list turns a spinner for each running agent ({Turning()}).");

            const string title = "Workflow: env-smoke-test|3/6";
            Require(Strip().EndsWith(title, StringComparison.Ordinal), $"The strip names the workflow and counts its agents ({Strip()}).");
            Feed(Progress("check:db", "progress", "progress", "progress", "done", "done", "done"));
            Frame(window);
            Require(Strip().EndsWith(title, StringComparison.Ordinal) && !Strip().Contains("check:"), $"The strip keeps its label when another agent reports ({Strip()}).");

            Feed(Progress("check:net", "progress", "done", "error", "done", "done", "done"));
            Frame(window); Frame(window);
            closed = Drawn(false);
            Require(closed.Text.Contains("check:db: Database did not answer") && ToolCards.Secondary(Card()) == "4/6 \u00B7 Running \u00B7 1 failed" && closed.Spinners == 1,
                $"A failure shows on the closed card: {closed.Text}");
            Require(Strip().EndsWith("Workflow: env-smoke-test|4/6|1 failed", StringComparison.Ordinal) && Turning() == 1, $"The strip counts the failure ({Strip()}).");

            var jump = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatJumpToLatest");
            var scroller = view.List.Scroller;
            Require(scroller.Extent.Height <= scroller.Viewport.Height && !jump.IsVisible, "Content that fits has no jump control.");
            view.RevealTask(chat.Snapshot.OfType<ChatHeaderPush>().Last().Header.Tasks.Single());
            Frame(window);
            Require(view.List.Stuck && !jump.IsVisible, "Showing a task's card in content that fits keeps following the end.");
            view.List.RestoreReading(("toolu_smoke", 0));
            Frame(window); Frame(window);
            Require(!view.List.Stuck && !jump.IsVisible, "A restored reading place in content that fits shows no jump control.");

            Feed(Progress("check:shell", "done", "done", "error", "done", "done", "done"));
            Feed(new { type = "system", subtype = "task_notification", task_id = "wjhkw9m83", tool_use_id = "toolu_smoke", status = "completed", summary = "Five of six checks passed", usage = new { total_tokens = 90, tool_uses = 6, duration_ms = 42_000 } });
            Frame(window); Frame(window);
            closed = Drawn(false);
            Require(ToolCards.Secondary(Card()) == "5/6 \u00B7 Done \u00B7 1 failed \u00B7 42\u00A0s" && ToolCards.Header(Card()).Secondary == "env-smoke-test" && closed.Spinners == 0,
                $"An ended workflow shows its result, counts and duration ({ToolCards.Secondary(Card())}).");
            Require(closed.Text.Contains("check:db: Database did not answer"), "The failure stays on the ended card.");
            Require(!view.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ChatTask_wjhkw9m83") && Turning() == 0, "The strip item and the spinners go when the workflow ends.");
            var failed = Card() with { TaskStatus = ChatTaskStatus.Failed, TaskSummary = "Script error: phase is not defined", WorkflowAgents = null, WorkflowPhases = null };
            using (var broken = ChatRowLayout.Build(new ChatRow(failed, 0, 1, false, null), 700, true))
                Require(ToolCards.Secondary(failed) == "Failed \u00B7 42\u00A0s" && broken.Parts().Any(part => part.Text == "Script error: phase is not defined"), "A run that failed as a whole says why without opening.");

            // A long chat: a small step up from the end shows no control, a real one does.
            view.List.JumpToLatest();
            for (var i = 0; i < 40; i++) chat.Push(Item(new ChatAssistantItem("long" + i, 1000 + i, "A reply of one line.")));
            Frame(window); Frame(window);
            var end = scroller.Extent.Height - scroller.Viewport.Height;
            Require(end > scroller.Viewport.Height / 2 && view.List.Stuck && !jump.IsVisible, "A long chat follows its end without the control.");
            scroller.Offset = new Vector(0, end - scroller.Viewport.Height * 0.1);
            Frame(window); Frame(window);
            Require(!view.List.Stuck && !jump.IsVisible, "A tenth of a screen above the end is not worth a control.");
            scroller.Offset = new Vector(0, end - scroller.Viewport.Height * 0.5);
            Frame(window); Frame(window);
            Require(jump.IsVisible, "Half a screen above the end shows the control.");
        }
        finally { window.Close(); }
    }
}