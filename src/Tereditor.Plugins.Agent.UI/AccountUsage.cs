using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>One usage limit of a reading: a bar with the percent used, or <see cref="Value"/> in words when the agent gave no number.</summary>
/// <param name="Id">Tells the limits of one reading apart.</param>
/// <param name="Label">The limit's name.</param>
/// <param name="PercentUsed">How much of it is used, 0 to 100.</param>
public sealed record AccountUsageLimit(string Id, string Label, double? PercentUsed)
{
    /// <summary>What the row says without a percent.</summary>
    public string Value { get; init; } = "";
    /// <summary>When it starts again, when the agent said so.</summary>
    public DateTimeOffset? ResetsAt { get; init; }
    /// <summary>How alarmed the agent's own answer is.</summary>
    public AccountSeverity Severity { get; init; }
    /// <summary>A heading over the limits next to each other that name the same one, for an agent with limits per group of models; empty for none.</summary>
    public string Group { get; init; } = "";
    /// <summary>What the group covers, under its heading.</summary>
    public string GroupNote { get; init; } = "";
}

/// <summary>What an agent knows of its account's usage now.</summary>
/// <param name="Agent">The agent's name, for the words around the numbers.</param>
public sealed record AccountUsageReading(string Agent)
{
    /// <summary>The limits, in the order shown.</summary>
    public IReadOnlyList<AccountUsageLimit> Limits { get; init; } = [];
    /// <summary>The agent's own words when it answered without numbers; empty otherwise.</summary>
    public string Text { get; init; } = "";
    /// <summary>When the shown answer was read; null before the first.</summary>
    public DateTimeOffset? ReadAt { get; init; }
    /// <summary>The program that answered, for the tooltip of the reading's age; empty when it is the agent itself.</summary>
    public string Source { get; init; } = "";
    /// <summary>Why the latest read failed, as a sentence. Earlier numbers stay and are marked as old.</summary>
    public string? Error { get; init; }
    /// <summary>What stands in place of the limits when there are none; null for the words of a reading that is still to come.</summary>
    public string? Empty { get; init; }
}

/// <summary>
/// The Usage section of an agent's Account tab. Claude Code, Codex and the ACP agents all draw it with this control, so bars, words, reset times and
/// the loading, failed and out of date states are the same everywhere. The age and the reset times count on while it is shown. Names:
/// <c>&lt;prefix&gt;UsageWindow</c>, <c>UsagePercent</c>, <c>UsageReset</c>, <c>UsageCount</c>, <c>UsageGroup</c>, <c>UsageGroupNote</c>,
/// <c>UsageText</c>, <c>UsageEmpty</c>, <c>UsageAge</c> and <c>UsageStale</c>.
/// </summary>
public sealed class AccountUsage : StackPanel
{
    private readonly string prefix;
    private AccountUsageReading reading;
    private DispatcherTimer? minute;
    private long drawn;

    /// <summary>Creates the section with its heading, which a refresh button can claim (<see cref="RefreshSlot.Claim"/>).</summary>
    public AccountUsage(AccountUsageReading reading, string prefix)
    {
        this.reading = reading;
        this.prefix = prefix;
        Spacing = 8;
        Children.Add(Account.Heading("Usage"));
        Draw();
    }

    /// <summary>Shows a newer reading. The heading stays, so a refresh button keeps its place. UI thread.</summary>
    public void Show(AccountUsageReading next)
    {
        reading = next;
        Draw();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Shown again after a while: the age moved on. Not in this call, which still walks the children.
        if (Environment.TickCount64 - drawn > 60_000) Dispatcher.UIThread.Post(Draw);
        minute ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => Draw());
        minute.Start();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        minute?.Stop();
    }

    private void Draw()
    {
        drawn = Environment.TickCount64;
        Children.RemoveRange(1, Children.Count - 1);
        var group = "";
        foreach (var limit in reading.Limits)
        {
            if (limit.Group != group && (group = limit.Group).Length > 0)
            {
                var heading = Named(Ui.Note(group, Ui.Muted, 12), "UsageGroup");
                heading.FontWeight = FontWeight.SemiBold;
                Children.Add(heading);
                if (limit.GroupNote.Length > 0) Children.Add(Named(Ui.Note(limit.GroupNote, Ui.Hint, 12), "UsageGroupNote"));
            }
            Children.Add(limit.PercentUsed is { } used ? Account.UsageWindow(limit.Id, limit.Label, used, limit.ResetsAt, prefix, limit.Severity) : Count(limit));
        }
        if (reading.Text.Length > 0)
        {
            var words = Named(Ui.Note(reading.Text, Ui.Muted, 12), "UsageText");
            words.FontFamily = Ui.CodeFont;
            Children.Add(words);
        }
        else if (reading.Limits.Count == 0)
            Children.Add(Named(Ui.Note(reading.Empty ?? $"No usage reading yet. {reading.Agent} is asked for one in the background.", Ui.Muted, 13), "UsageEmpty"));
        if (reading.ReadAt is { } at)
        {
            var age = Account.Reading(reading.Agent, at, prefix + "UsageAge");
            if (reading.Source.Length > 0) ToolTip.SetTip(age, ToolTip.GetTip(age) + "\n" + reading.Source);
            Children.Add(age);
        }
        if (reading.Error is { Length: > 0 } error)
        {
            if (error[^1] is not ('.' or '!' or '?' or '…')) error += ".";
            Children.Add(Named(Ui.Note(reading.ReadAt is null ? error : error + " These numbers may be out of date.", Ui.Warning, 12), "UsageStale"));
        }
    }

    private StackPanel Count(AccountUsageLimit limit)
    {
        var row = new StackPanel { Name = prefix + "UsageCount", Tag = limit.Label, Spacing = 2 };
        row.Children.Add(Account.Row(limit.Label, limit.Value));
        if (limit.ResetsAt is { } at && Account.ResetLabel(at) is { } reset) row.Children.Add(Named(Ui.Note(reset, Ui.Hint, 12), "UsageReset"));
        return row;
    }

    private TextBlock Named(TextBlock text, string name)
    {
        text.Name = prefix + name;
        return text;
    }
}

/// <summary>
/// Reads usage by itself while <paramref name="view"/> is on screen: <paramref name="opened"/> once each time it comes on screen, then
/// <paramref name="tick"/> each minute while its window is active. A view that is attached but hidden, in a closed side pane for example, asks
/// nothing. Both run on the UI thread and must only start work.
/// </summary>
public sealed class AccountUsageWatch(Control view, Action opened, Action tick)
{
    private DispatcherTimer? minute;
    private bool shown;

    /// <summary>Whether the view is on screen. Its own <c>IsEffectivelyVisible</c> also says so of a view in no window.</summary>
    public bool Shown => shown;

    /// <summary>Starts watching; call it once, before the view is shown or while it is.</summary>
    public void Start()
    {
        view.AttachedToVisualTree += (_, _) => Attach();
        view.DetachedFromVisualTree += (_, _) => Detach();
        if (TopLevel.GetTopLevel(view) is not null) Attach();
    }

    private void Attach()
    {
        view.LayoutUpdated -= Look;
        view.LayoutUpdated += Look;
        minute ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => Tick());
        minute.Start();
        Look(null, EventArgs.Empty);
    }

    private void Detach()
    {
        view.LayoutUpdated -= Look;
        minute?.Stop();
        shown = false;
    }

    // A hidden parent raises no event of its own on the view; every show and hide lays out again. Reads one property, so it is cheap.
    private void Look(object? sender, EventArgs e)
    {
        var now = view.IsEffectivelyVisible;
        if (now == shown) return;
        shown = now;
        if (now) opened();
    }

    private void Tick()
    {
        if (view.IsEffectivelyVisible && TopLevel.GetTopLevel(view) is not Window { IsActive: false } and not Window { WindowState: WindowState.Minimized }) tick();
    }
}