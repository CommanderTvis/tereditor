using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>
/// The row of a terminal running <c>agy</c>: its tokens, the IDE context switch and the attach button. It has no model chip: Antigravity's own
/// screen shows the model. It also registers the terminal as a place other parts of tereditor may send a prompt to. Other terminals show
/// nothing. The row is rebuilt only when what it shows changes.
/// </summary>
internal sealed partial class AntigravityTerminalFacts : ContentControl
{
    private const string Agent = AntigravityManifest.ShortName;
    private static readonly IReadOnlyList<TerminalChipKind> ChipKinds = TerminalFacts.Kinds("usage", "ide", "attach");

    private readonly IPluginUIContext context;
    private readonly AntigravityStore store;
    private readonly AgentIdeUI ide;
    private readonly ITerminalAccessoryApi terminal;
    private readonly StackPanel row;
    private readonly ManualLaunchNotice notice;
    private readonly WrapPanel facts;
    private IDisposable? watch, promptTarget;
    private bool runs, pending;
    private string shown = "";

    public AntigravityTerminalFacts(IPluginUIContext context, AntigravityStore store, AgentIdeUI ide, ITerminalAccessoryApi terminal)
    {
        this.context = context; this.store = store; this.ide = ide; this.terminal = terminal;
        AvaloniaXamlLoader.Load(this);
        Name = "AntigravityTerminalFacts";
        row = this.FindControl<StackPanel>("Row")!;
        notice = this.FindControl<ManualLaunchNotice>("TerminalManualLaunchNotice")!;
        facts = this.FindControl<WrapPanel>("TerminalAgentFacts")!;
        SetValue(FileDrop.AcceptsProperty, () => runs);
        SetValue(FileDrop.InsertPathProperty, path => terminal.Write(TerminalFacts.QuoteAttachPath(path) + " "));
        SetValue(FileDrop.AttachProperty, paths => terminal.Write(string.Join(" ", paths.Select(path => TerminalFacts.QuoteAttachPath(Relative(path)))) + " "));
    }

    private AntigravityReport? Report => store.Of(terminal.WorkspaceId, terminal.TabKey);

    private TerminalAgentRecord? Record(PluginHostProjection host) =>
        host.Terminals.GetValueOrDefault(terminal.WorkspaceId)?.FirstOrDefault(tab => tab.TabKey == terminal.TabKey)?.Agent;

    private string Relative(string path) => TerminalFacts.AttachPath(path,
        context.Host().Workspaces.Values.SelectMany(list => list).FirstOrDefault(workspace => workspace.Id == terminal.WorkspaceId)?.Path, Report?.Cwd);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(Record(context.Host())?.Kind);
        watch = context.WatchHost(host => (Record(host)?.Kind, Record(host)?.LaunchedByUi), (next, previous) =>
        {
            if (next.Kind != previous.Kind) Follow(next.Kind);
            Update();
        });
        store.Changed += Update;
        ide.Changed += Update;
        promptTarget = AgentPrompts.Register(new TerminalPromptTarget(terminal, Agent, () => runs, () => AntigravityPrompt.Status(Report?.Activity), AntigravityPrompt.Read));
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        watch?.Dispose();
        promptTarget?.Dispose();
        watch = promptTarget = null;
        store.Changed -= Update;
        ide.Changed -= Update;
    }

    private void Follow(string? kind)
    {
        runs = kind == AntigravityManifest.Id;
        if (!runs) return;
        store.Ensure(terminal.WorkspaceId);
        // The switch may have connected before the app subscribed.
        _ = ide.SendAsync(terminal.WorkspaceId, terminal.TabKey, null);
    }

    private void Update()
    {
        notice.IsVisible = runs && Record(context.Host())?.LaunchedByUi == false;
        var report = Report;
        var ideState = ide.State(terminal.WorkspaceId, terminal.TabKey);
        var signature = runs ? string.Join("\n", report?.Tokens, report?.Activity == AntigravityActivity.Running, ideState?.Connected, ideState?.Enabled) : "";
        if (signature == shown) return;
        shown = signature;
        row.IsVisible = runs;
        SetValue(TerminalChips.KindsProperty, runs ? ChipKinds : null);
        SetValue(TerminalChips.LinkProperty, runs ? new TerminalChipLink($"Open {Agent} settings", () => context.OpenSettings(UiPages.PluginSection(context.Id))) : null);
        facts.Children.Clear();
        if (!runs) return;
        void Add(string kind, Control? chip)
        {
            if (chip is not null) facts.Children.Add(TerminalChips.Tag(new ContentControl { Content = chip }, kind));
        }
        Add("usage", report?.Tokens is { } tokens ? TerminalFacts.UsageChip(Agent, new(tokens.Input, tokens.Output, tokens.CacheRead, tokens.CacheWrite)) : null);
        Add("ide", IdeChip(ideState));
        Add("attach", TerminalFacts.AttachButton($"Put a file or folder's path in front of {Agent}", async () => await context.PickFileAsync(),
            path => terminal.Write(Relative(path) + " "), error => context.Notify(PluginNotificationKind.Error, "Couldn't open the file picker", error.Message)));
    }

    private Button IdeChip(AgentIdeState? state)
    {
        var connected = state?.Connected == true;
        var chip = TerminalFacts.IdeContextChip(connected && state!.Enabled, () =>
        {
            if (pending || ide.State(terminal.WorkspaceId, terminal.TabKey) is not { Connected: true } current) return;
            pending = true;
            _ = Toggle(!current.Enabled);
        });
        if (connected) return chip;
        chip.IsEnabled = false;
        ToolTip.SetShowOnDisabled(chip, true);
        ToolTip.SetTip(chip, $"This {Agent} gets no IDE context: tereditor did not start it, its settings turn it off, or it has not reported yet");
        return chip;
    }

    private async Task Toggle(bool enabled)
    {
        try { await ide.SendAsync(terminal.WorkspaceId, terminal.TabKey, enabled); }
        finally { pending = false; }
    }
}