using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Omp.UI;

/// <summary>
/// A terminal running omp shows the IDE context switch, as Codex and Claude Code terminals do. It reads "IDE context on" only once the
/// omp in the tab said hello through tereditor's extension; an omp tereditor did not start (or one without the extension) gets no context,
/// and the chip says so and does nothing. Other terminals show nothing.
/// </summary>
public sealed class OmpTerminalFacts : ContentControl
{
    private static readonly IReadOnlyList<TerminalChipKind> ChipKinds = TerminalFacts.Kinds("ide");

    private readonly IPluginUIContext context;
    private readonly AgentIdeUI ide;
    private readonly ITerminalAccessoryApi terminal;
    private IDisposable? watch;
    private bool isOmp;
    private bool pending;
    private string shown = "";

    public OmpTerminalFacts(IPluginUIContext context, AgentIdeUI ide, ITerminalAccessoryApi terminal)
    {
        this.context = context; this.ide = ide; this.terminal = terminal;
        Name = "OmpTerminalFacts";
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    private TerminalAgentRecord? Agent(PluginHostProjection host) =>
        host.Terminals.GetValueOrDefault(terminal.WorkspaceId)?.FirstOrDefault(tab => tab.TabKey == terminal.TabKey)?.Agent;

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        isOmp = Agent(context.Host())?.Kind == OmpManifest.Id;
        watch = context.WatchHost(host => Agent(host)?.Kind, (kind, previous) =>
        {
            isOmp = kind == OmpManifest.Id;
            // A new omp in the tab: the host's state is read again, since a hello may have come before the app subscribed.
            if (isOmp) _ = ide.SendAsync(terminal.WorkspaceId, terminal.TabKey, null);
            Update();
        });
        ide.Changed += Update;
        if (isOmp) _ = ide.SendAsync(terminal.WorkspaceId, terminal.TabKey, null);
        Update();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        watch?.Dispose();
        watch = null;
        ide.Changed -= Update;
    }

    private void Update()
    {
        var state = ide.State(terminal.WorkspaceId, terminal.TabKey);
        var signature = isOmp ? $"{state?.Connected}|{state?.Enabled}" : "";
        if (signature == shown) return;
        shown = signature;
        SetValue(TerminalChips.KindsProperty, isOmp ? ChipKinds : null);
        SetValue(TerminalChips.LinkProperty, isOmp ? new TerminalChipLink("Open omp settings", () => context.OpenSettings(UiPages.PluginSection(context.Id))) : null);
        Content = isOmp ? Row(state) : null;
    }

    private Control Row(AgentIdeState? state)
    {
        var connected = state?.Connected == true;
        var enabled = connected && state!.Enabled;
        var chip = TerminalFacts.IdeContextChip(enabled, () =>
        {
            if (pending || ide.State(terminal.WorkspaceId, terminal.TabKey) is not { Connected: true } current) return;
            pending = true;
            _ = Toggle(!current.Enabled);
        });
        if (!connected)
        {
            chip.IsEnabled = false;
            ToolTip.SetShowOnDisabled(chip, true);
            ToolTip.SetTip(chip, "This omp gets no IDE context: tereditor did not start it, or it has not loaded tereditor's extension yet");
        }
        chip.Margin = Chips.Gap;
        var facts = new WrapPanel { Name = "TerminalAgentFacts", Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0) };
        facts.Children.Add(TerminalChips.Tag(chip, "ide"));
        return facts;
    }

    private async Task Toggle(bool enabled)
    {
        try { await ide.SendAsync(terminal.WorkspaceId, terminal.TabKey, enabled); }
        finally { pending = false; }
    }
}