using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Terminal;

/// <summary>
/// What every terminal's programs currently show its viewers, by host session: an OSC 9;4 progress and an unseen bell.
/// Lives on the UI thread; tab chrome observes it without being rebuilt. The host reads both from the PTY output rather than a
/// renderer's callbacks, so every renderer and remote client agrees.
/// </summary>
internal sealed class TerminalSignalBoard
{
    private readonly Dictionary<string, (TerminalProgressState State, int Percent)> progress = [];
    private readonly HashSet<string> bells = [];
    private HashSet<string> agents = [];
    private readonly Dictionary<string, (string Workspace, string Tab)> failed = [];

    /// <summary>Raised with the session whose progress or bell changed.</summary>
    public event Action<string>? Changed;

    /// <summary>
    /// The progress a session's tab, chip and Projects row show. A terminal with an agent record already wears its agent's
    /// own status (spinner, blocked, done, failed), so the agent CLI's OSC 9;4 working, indeterminate and paused reports are
    /// dropped there; an OSC 9;4 error still shows, since the agent's status may not report that failure.
    /// </summary>
    public (TerminalProgressState State, int Percent) Progress(string session) =>
        progress.GetValueOrDefault(session) is var shown && agents.Contains(session) && shown.State != TerminalProgressState.Error ? default : shown;
    public bool Bell(string session) => bells.Contains(session);

    public void SetProgress(string session, TerminalProgressState state, int percent)
    {
        if (state == TerminalProgressState.None ? !progress.Remove(session) : progress.GetValueOrDefault(session) == (state, percent)) return;
        if (state != TerminalProgressState.None) progress[session] = (state, percent);
        Changed?.Invoke(session);
    }

    /// <summary>The sessions whose terminals carry an agent record, as host state reports them.</summary>
    public void SetAgents(IEnumerable<string> sessions)
    {
        var next = sessions.ToHashSet();
        var changed = new HashSet<string>(agents);
        changed.SymmetricExceptWith(next);
        agents = next;
        // A closed or reset agent terminal no longer carries its failure.
        foreach (var session in failed.Keys.Where(session => !next.Contains(session)).ToArray()) failed.Remove(session);
        foreach (var session in changed) Changed?.Invoke(session);
    }

    /// <summary>Whether an agent in this session hit an error the user has not seen (cleared by a later result, reading the workspace, or the agent record going).</summary>
    public bool Failed(string session) => failed.ContainsKey(session);

    /// <summary>The terminals of a workspace whose agent failed unseen.</summary>
    public IReadOnlyList<string> FailedTabs(string workspace) => [.. failed.Values.Where(entry => entry.Workspace == workspace).Select(entry => entry.Tab)];

    public void SetFailed(string workspace, string tab)
    {
        var session = TerminalLaunch.SessionFor(workspace, tab);
        if (failed.TryAdd(session, (workspace, tab))) Changed?.Invoke(session);
    }

    public void ClearFailed(string workspace, string? tab = null)
    {
        foreach (var (session, entry) in failed.ToArray())
        {
            if (entry.Workspace != workspace || tab is not null && entry.Tab != tab) continue;
            failed.Remove(session);
            Changed?.Invoke(session);
        }
    }

    public void RingBell(string session) { if (bells.Add(session)) Changed?.Invoke(session); }
    public void ClearBell(string session) { if (bells.Remove(session)) Changed?.Invoke(session); }

    /// <summary>A host that restarted or reconnected sends every progress again; nothing it no longer reports survives.</summary>
    public void ResetProgress()
    {
        var sessions = progress.Keys.ToArray();
        progress.Clear();
        foreach (var session in sessions) Changed?.Invoke(session);
    }

    /// <summary>A thin bar along the bottom of a tab or chip, coloured by the progress state; null for a tab that is not a terminal.</summary>
    public Control? Strip(string workspace, Docking.DockTab tab) => tab.Kind == "terminal" ? new TerminalProgressStrip(this, TerminalLaunch.SessionFor(workspace, tab.Id)) : null;

    /// <summary>A bell beside the title until the terminal is viewed (Ghostty's bell title feature).</summary>
    public Control? BellMark(string workspace, Docking.DockTab tab) => tab.Kind == "terminal" ? new TerminalBellMark(this, TerminalLaunch.SessionFor(workspace, tab.Id)) : null;

    /// <summary>A danger dot beside an agent terminal's title while its agent's failure is unread; <paramref name="tip"/> names the agent.</summary>
    public Control? FailedMark(string workspace, Docking.DockTab tab, Func<string> tip) => tab.Kind == "terminal" ? new TerminalFailedMark(this, TerminalLaunch.SessionFor(workspace, tab.Id), tip) : null;
}

internal abstract class SignalObserver : Panel
{
    protected readonly TerminalSignalBoard Board;
    protected readonly string Session;

    protected SignalObserver(TerminalSignalBoard board, string session)
    {
        Board = board; Session = session; IsHitTestVisible = false;
        AttachedToVisualTree += (_, _) => { Board.Changed += Changed; Update(); };
        DetachedFromVisualTree += (_, _) => { Board.Changed -= Changed; Stop(); };
    }

    private void Changed(string session) { if (session == Session) Update(); }
    protected abstract void Update();
    protected virtual void Stop() { }
}

internal sealed class TerminalBellMark : SignalObserver
{
    public TerminalBellMark(TerminalSignalBoard board, string session) : base(board, session)
    {
        Name = "TerminalBellMark";
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(4, 0, 0, 0);
        Children.Add(Ui.Icon("bell", Ui.Warning, 12));
        ToolTip.SetTip(this, "Bell");
        AutomationProperties.SetName(this, "Bell");
        IsVisible = false;
    }

    protected override void Update() => IsVisible = Board.Bell(Session);
}

internal sealed class TerminalFailedMark : SignalObserver
{
    private readonly Func<string> tip;

    public TerminalFailedMark(TerminalSignalBoard board, string session, Func<string> tip) : base(board, session)
    {
        this.tip = tip;
        Name = "TerminalFailedMark";
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(4, 0, 0, 0);
        Width = 8; Height = 8;
        IsHitTestVisible = true;
        Children.Add(new Border { Background = Ui.Danger, CornerRadius = new(4) });
        IsVisible = false;
    }

    protected override void Update()
    {
        IsVisible = Board.Failed(Session);
        if (!IsVisible) return;
        var text = tip();
        ToolTip.SetTip(this, text); AutomationProperties.SetName(this, text);
    }
}

/// <summary>
/// Ghostty's surface progress bar: a determinate fill for a percent, a bouncing quarter-width segment over a faint track
/// for a report without one, and a full bar for a paused report without a percent. Normal and indeterminate use the
/// accent, error the danger and paused the warning theme role.
/// </summary>
internal sealed class TerminalProgressStrip : SignalObserver
{
    private const double SegmentRatio = 0.25;
    private static readonly TimeSpan BounceTime = TimeSpan.FromSeconds(1.2);
    private readonly Border track = new();
    private readonly Border fill = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private DispatcherTimer? animation;
    private DateTime started, changed;

    /// <summary>
    /// How long a report that does not change keeps bouncing. Then the segment rests mid-track, still marking work in
    /// progress: a bounce redraws the window 30 times a second, and a program that leaves its report standing would keep
    /// that up for good (about 40 % of a core on a headless run).
    /// </summary>
    internal static TimeSpan BounceFor { get; set; } = TimeSpan.FromSeconds(30);

    public TerminalProgressStrip(TerminalSignalBoard board, string session) : base(board, session)
    {
        Name = "TerminalProgress";
        Height = 2;
        VerticalAlignment = VerticalAlignment.Bottom;
        ClipToBounds = true;
        Children.Add(track); Children.Add(fill);
        IsVisible = false;
        SizeChanged += (_, _) => Layout();
    }

    /// <summary>The state drawn, for checks.</summary>
    internal TerminalProgressState State { get; private set; }
    internal int Percent { get; private set; } = -1;
    internal bool Animating => animation?.IsEnabled == true;

    protected override void Update()
    {
        (State, Percent) = Board.Progress(Session);
        IsVisible = State != TerminalProgressState.None;
        var brush = State switch { TerminalProgressState.Error => Ui.Danger, TerminalProgressState.Paused => Ui.Warning, _ => Ui.Accent };
        fill.Background = brush;
        track.Background = State switch { TerminalProgressState.Error => Ui.DangerWash, TerminalProgressState.Paused => Ui.WarningWash, _ => Ui.PrimaryMuted };
        AutomationProperties.SetName(this, State switch
        {
            TerminalProgressState.Error => "Terminal progress - Error",
            TerminalProgressState.Paused => "Terminal progress - Paused",
            TerminalProgressState.Indeterminate => "Terminal progress - In progress",
            _ => "Terminal progress"
        });
        changed = DateTime.UtcNow;
        if (Bouncing) Start(); else Stop();
        Layout();
    }

    // A percent wins; paused without one reads as complete; any other report without one bounces.
    private bool Bouncing => State != TerminalProgressState.None && Percent < 0 && State != TerminalProgressState.Paused;

    private void Layout()
    {
        var width = Bounds.Width;
        track.IsVisible = Bouncing;
        if (Bouncing)
        {
            var now = DateTime.UtcNow;
            if (Animating && now - changed >= BounceFor) animation!.Stop();
            var phase = (now - started).TotalSeconds / BounceTime.TotalSeconds % 2;
            var position = phase <= 1 ? phase : 2 - phase;
            position = Animating ? position * position * (3 - 2 * position) : 0.5;
            fill.Width = width * SegmentRatio;
            fill.Margin = new Thickness(position * width * (1 - SegmentRatio), 0, 0, 0);
        }
        else
        {
            fill.Width = width * (Percent < 0 ? 100 : Percent) / 100;
            fill.Margin = default;
        }
    }

    private void Start()
    {
        if (animation is { IsEnabled: true }) return;
        started = DateTime.UtcNow;
        animation ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Layout());
        animation.Start();
    }

    protected override void Stop() => animation?.Stop();
}