using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>
/// A detected Codex terminal's accessory row: the one model-and-effort chip that opens Codex's own /model picker, token totals, the plan,
/// the session-only IDE-context chip and the attach button. Ordinary terminals show nothing. The row rebuilds only when
/// what it shows changes.
/// </summary>
public sealed class CodexTerminalFacts : ContentControl
{
    private sealed class TerminalIo(ITerminalAccessoryApi terminal) : ICodexTerminalIo
    {
        public void Write(string data) => terminal.Write(data);
        public Task DelayAsync(TimeSpan delay) => Task.Delay(delay);
        public IDisposable HoldInput() => terminal.HoldInput();
    }

    private readonly IPluginUIContext context;
    private readonly CodexStore store;
    private readonly ITerminalAccessoryApi terminal;
    private readonly Func<ITerminalAccessoryApi, bool> startsWithIdeContext;
    private readonly TerminalIo io;
    private IDisposable? watch;
    private IDisposable? promptTarget;
    private bool isCodex;
    private ManualLaunchNotice? launchNotice;
    private bool ideCommandPending;
    private string shown = "";

    public CodexTerminalFacts(IPluginUIContext context, CodexStore store, ITerminalAccessoryApi terminal, Func<ITerminalAccessoryApi, bool> startsWithIdeContext)
    {
        this.context = context; this.store = store; this.terminal = terminal; this.startsWithIdeContext = startsWithIdeContext;
        io = new TerminalIo(terminal);
        SetValue(FileDrop.AcceptsProperty, () => isCodex);
        SetValue(FileDrop.InsertPathProperty, path => terminal.Write(TerminalFacts.QuoteAttachPath(path) + " "));
        // Codex takes plain paths, without the @ Claude Code needs.
        SetValue(FileDrop.AttachProperty, paths => terminal.Write(string.Join(" ", paths.Select(path => TerminalFacts.QuoteAttachPath(TerminalFacts.AttachPath(path, WorktreePath(), store.Session(terminal.WorkspaceId, terminal.TabKey)?.Cwd)))) + " "));
        Name = "CodexTerminalFacts";
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    private TerminalAgentRecord? Agent(PluginHostProjection host) =>
        host.Terminals.GetValueOrDefault(terminal.WorkspaceId)?.FirstOrDefault(tab => tab.TabKey == terminal.TabKey)?.Agent;

    private string? WorktreePath() =>
        context.Host().Workspaces.Values.SelectMany(list => list).FirstOrDefault(workspace => workspace.Id == terminal.WorkspaceId)?.Path;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        isCodex = Agent(context.Host())?.Kind == CodexManifest.Id;
        watch = context.WatchHost(host => (Agent(host)?.Kind, Agent(host)?.LaunchedByUi), (next, _) =>
        {
            isCodex = next.Kind == CodexManifest.Id;
            Update();
        });
        store.Changed += Update;
        // A button press in an A2UI surface reaches Codex through this tab: submitted only at an idle, empty prompt.
        promptTarget ??= AgentPrompts.Register(new TerminalPromptTarget(terminal, "Codex", () => isCodex,
            () => InputStatus(store.Session(terminal.WorkspaceId, terminal.TabKey)?.Status), CodexTerminalCommands.Prompt));
        Update();
    }

    /// <summary>What Codex's status reports say about its prompt: Blocked is an approval or another request waiting for the user.</summary>
    internal static AgentInputStatus InputStatus(CodexStatus? status) => status switch
    {
        CodexStatus.Idle or CodexStatus.Done => AgentInputStatus.Idle,
        CodexStatus.Running => AgentInputStatus.Busy,
        CodexStatus.Blocked => AgentInputStatus.Dialog,
        _ => AgentInputStatus.Unknown
    };

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        watch?.Dispose();
        watch = null;
        promptTarget?.Dispose();
        promptTarget = null;
        store.Changed -= Update;
    }

    // A click never appends a command to text already typed: the screen is read off the UI thread first.
    private Task<bool> MayTypeAsync()
    {
        var tab = terminal.TabKey;
        return PromptGuard.MayTypeAsync(terminal.ReadScreenTailAsync, CodexTerminalCommands.Prompt, () => isCodex && terminal.TabKey == tab,
            notice => context.Notify(PluginNotificationKind.Info, notice));
    }

    private void SendIdeCommand(bool enabled, bool guarded = true)
    {
        if (ideCommandPending) return;
        ideCommandPending = true;
        _ = Send();

        async Task Send()
        {
            try
            {
                if (guarded && !await MayTypeAsync()) return;
                await CodexTerminalCommands.SubmitAsync(io, "/ide " + (enabled ? "on" : "off"));
                store.SetIdeContext(terminal.WorkspaceId, terminal.TabKey, enabled);
            }
            catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't change IDE context"); }
            finally { ideCommandPending = false; }
        }
    }

    private void Update()
    {
        // Null means the origin is unknown (as on Windows), so only a certain "no" is called a manual launch.
        if (launchNotice is not null) launchNotice.IsVisible = isCodex && Agent(context.Host())?.LaunchedByUi == false;
        if (isCodex && store.IdeContext(terminal.WorkspaceId, terminal.TabKey) is null)
        {
            store.SetIdeContext(terminal.WorkspaceId, terminal.TabKey, false);
            if (startsWithIdeContext(terminal)) SendIdeCommand(true, guarded: false);
            return;
        }
        var state = store.Session(terminal.WorkspaceId, terminal.TabKey);
        var ide = store.IdeContext(terminal.WorkspaceId, terminal.TabKey) ?? false;
        var signature = !isCodex ? "" : string.Join("\n", state?.Model, state?.Effort, state?.Cwd, state?.Usage, state?.Plan is { } plan ? string.Join("|", plan) : null,
            ide, state?.Status);
        if (signature == shown) return;
        shown = signature;
        SetValue(TerminalChips.KindsProperty, isCodex ? ChipKinds : null);
        SetValue(TerminalChips.LinkProperty, isCodex ? new TerminalChipLink("Open Codex settings", () => context.OpenSettings(UiPages.PluginSection(context.Id))) : null);
        Content = isCodex ? Row(state, ide) : null;
    }

    // Every chip the row can show, present now or not, for the strip's chip menu; the model chip carries the effort too.
    private static readonly IReadOnlyList<TerminalChipKind> ChipKinds = TerminalFacts.Kinds("model", "usage", "plan", "ide", "attach");

    private Control Row(CodexSessionState? state, bool ide)
    {
        var row = new CodexTerminalRow();
        var facts = row.FindControl<WrapPanel>("TerminalAgentFacts")!;
        launchNotice = row.FindControl<ManualLaunchNotice>("LaunchNotice")!;
        launchNotice.Name = "TerminalManualLaunchNotice";
        launchNotice.IsVisible = Agent(context.Host())?.LaunchedByUi == false;
        void Fill(string name, Control? chip)
        {
            var slot = row.FindControl<ContentControl>(name)!;
            if (chip is null) facts.Children.Remove(slot);
            // The slot carries the chip's gap, so it is what the strip hides.
            else TerminalChips.Tag(slot, name.ToLowerInvariant()).Content = chip;
        }
        // One chip for model and effort: it shows what Codex last reported and a click only opens its own /model picker, where both are chosen.
        // Codex reports nothing until its first hook, so the chip stays reachable under a neutral label until then.
        var working = state?.Status == CodexStatus.Running;
        var label = state?.Model is { } model ? state.Effort is { } effort ? $"{model} \u00b7 {effort}" : model : state?.Effort ?? "model";
        Fill("Model", OpenerChip("model", label, state?.Model is null && state?.Effort is null
            ? "Change model and effort (/model); Codex has not reported them yet"
            : $"Change model and effort (/model); {label} as last reported by Codex's hooks", working));
        Fill("Usage", state?.Usage is { } usage ? TerminalFacts.UsageChip("Codex", new(usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite)) : null);
        Fill("Plan", state?.Plan is { Count: > 0 } plan
            ? TerminalFacts.Plan("Codex", [.. plan.Select(item => new TerminalTodo(item.Content, item.Status switch
            {
                CodexPlanStatus.Completed => TerminalTodoStatus.Completed,
                CodexPlanStatus.InProgress => TerminalTodoStatus.InProgress,
                _ => TerminalTodoStatus.Pending
            }))])
            : null);
        Fill("Ide", TerminalFacts.IdeContextChip(ide, () =>
        {
            SendIdeCommand(!(store.IdeContext(terminal.WorkspaceId, terminal.TabKey) ?? false));
        }));
        Fill("Attach", TerminalFacts.AttachButton("Put a file or folder's path in front of Codex", async () => await context.PickFileAsync(),
            path => terminal.Write(TerminalFacts.AttachPath(path, WorktreePath(), store.Session(terminal.WorkspaceId, terminal.TabKey)?.Cwd) + " "),
            error => context.Notify(PluginNotificationKind.Error, "Couldn't open the file picker", error.Message)));
        return row;
    }

    // Clicking only opens Codex's own /model picker; the user chooses inside it, and the chip keeps what Codex last reported.
    // A picker of tereditor's own would have to read the running session's choices off the screen: Codex offers no other live source.
    private Button OpenerChip(string kind, string label, string title, bool working) =>
        TerminalFacts.OpenerChip(kind, label, title, working, "Codex", "Codex", "/model", "model and effort", () => _ = OpenPickerAsync());

    private async Task OpenPickerAsync()
    {
        if (ideCommandPending || store.Session(terminal.WorkspaceId, terminal.TabKey)?.Status == CodexStatus.Running) return;
        try
        {
            if (!await MayTypeAsync()) return;
            await CodexTerminalCommands.SubmitAsync(io, "/model");
            terminal.Focus();
        }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't open the model picker"); }
    }
}