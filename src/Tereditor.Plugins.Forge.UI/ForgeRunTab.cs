using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// One workflow run (<c>run:ID</c>): jobs on the left, the selected job's steps on the right. A step opens to its log, a virtualized
/// line list. What is open lives in <see cref="ForgeRunState"/>, keyed by run, job and step, so a poll or a redraw keeps it.
/// </summary>
internal sealed class ForgeRunTab : Border
{
    private readonly IPluginUIContext? context;
    private readonly string workspace;
    private readonly string runId;
    private readonly Func<ForgeViewParams, CancellationToken, Task<ForgeView>> loadView;
    private readonly Func<string, CancellationToken, Task<ForgeLog>> loadLog;
    private readonly Func<DateTimeOffset> now;
    private readonly TimeZoneInfo zone;
    private readonly ScrollViewer steps;
    private string renderedJob = "";
    private readonly ForgeRunState state = new();
    private readonly Dictionary<string, ForgeLog> logs = [];
    private readonly HashSet<string> loading = [];
    private readonly DispatcherTimer poll = new();
    private readonly TextBlock title = Ui.SelectableText("", Ui.TextBrush, 20);
    private readonly TextBlock subtitle = Ui.Text("", Ui.Muted, 13);
    private readonly TextBlock status = Ui.Text("", Ui.Muted, 14);
    private readonly ContentControl actor = new() { Name = "ForgeRunActor", Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly StackPanel jobsPanel = new() { Name = "ForgeJobs" };
    private readonly StackPanel stepsPanel = new() { Name = "ForgeSteps" };
    private readonly TextBlock jobTitle = Ui.Text("", Ui.TextBrush, 16);
    private readonly Border content = new();
    private ForgeView? shown;
    private string? revision;
    private string selectedJob = "";
    private int generation;
    private CancellationTokenSource? lifetime;
    private readonly ForgeFreshness freshness;

    /// <summary>Where avatar bytes come from: the host. Checks replace it.</summary>
    internal Func<string, Task<byte[]?>>? AvatarSource { get; set; }

    private readonly ForgeSite site;

    public ForgeRunTab(IPluginUIContext? context, ForgeSite site, string workspace, string id, Func<ForgeViewParams, CancellationToken, Task<ForgeView>>? loadView = null,
        Func<string, CancellationToken, Task<ForgeLog>>? loadLog = null, Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null)
    {
        this.zone = zone ?? TimeZoneInfo.Local;
        this.context = context;
        this.site = site;
        this.workspace = workspace;
        AvatarSource = ForgeAvatars.Source(context);
        runId = id.Contains(':') ? id[(id.IndexOf(':') + 1)..] : id;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.loadView = loadView ?? ((request, token) => context is null ? Task.FromException<ForgeView>(new InvalidOperationException("No host.")) : context.RequestAsync(ForgeMethods.View, request, token).AsTask());
        this.loadLog = loadLog ?? ((job, token) => context is null ? Task.FromException<ForgeLog>(new InvalidOperationException("No host.")) : context.RequestAsync(ForgeMethods.Log, new ForgeLogParams(workspace, job) { Remote = site.Remote }, token).AsTask());
        Name = "ForgeRunTab";
        title.FontWeight = FontWeight.SemiBold; title.TextWrapping = TextWrapping.Wrap; title.Name = "ForgeRunTitle";
        subtitle.TextWrapping = TextWrapping.Wrap; subtitle.TextTrimming = TextTrimming.None;
        var triggered = new Grid { ColumnDefinitions = new("Auto,*"), Children = { actor, subtitle } };
        Grid.SetColumn(subtitle, 1);
        var top = new StackPanel { Spacing = 4, Margin = new Thickness(24, 16, 24, 12), Children = { title, triggered, status } };
        var left = new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(8), Children = { jobsPanel } } } };
        var bar = new Grid { ColumnDefinitions = new("*,Auto,Auto"), Margin = new Thickness(16, 8) };
        bar.Children.Add(jobTitle);
        var expand = Ui.Button("Expand all", () => SetAll(true)); expand.Name = "ForgeExpandAll";
        var collapse = Ui.Button("Collapse all", () => SetAll(false)); collapse.Name = "ForgeCollapseAll";
        collapse.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(expand, 1); Grid.SetColumn(collapse, 2);
        bar.Children.Add(expand); bar.Children.Add(collapse);
        var right = new Grid { RowDefinitions = new("Auto,*") };
        right.Children.Add(bar);
        steps = new ScrollViewer { Name = "ForgeStepsScroll", Content = new Border { Margin = new Thickness(16, 0), Child = stepsPanel }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(steps, 1); right.Children.Add(steps);
        var body = new Grid { ColumnDefinitions = new("260,*"), Margin = new Thickness(0) };
        body.Children.Add(left); Grid.SetColumn(right, 1); body.Children.Add(right);
        var root = new Grid { RowDefinitions = new("Auto,*") };
        root.Children.Add(top); Grid.SetRow(body, 1); root.Children.Add(body);
        content.Child = root;
        freshness = new(content, Refresh, ForgeWebLink.Key(site, workspace, id), site) { Fix = new(context, site, workspace, Refresh) };
        Child = freshness;
        poll.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            lifetime = new();
            poll.Interval = TimeSpan.FromSeconds(Math.Clamp(context?.Settings<ForgeSettings>().PollSeconds ?? 60, 15, 600));
            poll.Start(); Refresh();
        };
        DetachedFromVisualTree += (_, _) => { poll.Stop(); lifetime?.Cancel(); generation++; };
    }

    internal string SelectedJob => selectedJob;

    private void Refresh() { if (lifetime is not null) _ = LoadAsync(); }

    /// <summary>Asks for the run once and shows it; a check calls it with its own loader.</summary>
    internal async Task LoadAsync()
    {
        var mine = ++generation;
        var token = lifetime?.Token ?? CancellationToken.None;
        ForgeView view;
        try { view = await Task.Run(() => loadView(new ForgeViewParams(workspace, ForgeMethods.Runs, runId, [], 30, revision) { Remote = site.Remote }, token), token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { if (mine == generation) { revision = null; Show(error.Message); } return; }
        if (mine != generation || token.IsCancellationRequested) return;
        freshness.Apply(view.Cached);
        if (view.Problem is not null) { revision = null; Show(view.Problem); stepsPanel.Children.Add(new ForgeFixButton(context, site, workspace, Refresh) { Problem = view.Problem }); return; }
        if (view.Unchanged) return;
        revision = view.Revision;
        Apply(view);
    }

    private void Show(string message)
    {
        stepsPanel.Children.Clear();
        var line = Ui.Text(message, Ui.Muted, 14); line.TextWrapping = TextWrapping.Wrap; line.TextTrimming = TextTrimming.None;
        stepsPanel.Children.Add(line);
    }

    /// <summary>The jobs of the run, each with the step rows that follow it.</summary>
    private List<(ForgeRow Job, List<ForgeRow> Steps)> Jobs()
    {
        var jobs = new List<(ForgeRow, List<ForgeRow>)>();
        foreach (var row in shown?.Rows ?? [])
        {
            if (row.Indent == 0) jobs.Add((row, []));
            else if (jobs.Count > 0) jobs[^1].Item2.Add(row);
        }
        return jobs;
    }

    internal void Apply(ForgeView view)
    {
        var started = Jobs().Select(job => job.Job).DistinctBy(job => job.Id).ToDictionary(job => job.Id, job => job.At);
        shown = view;
        freshness.Url = site.Allows(view.Summary) ? view.Summary : "";
        title.Text = view.Title;
        var triggered = ForgeRuns.Started(view.Triggered, now(), zone);
        subtitle.Text = view.Subtitle + (triggered.Length > 0 ? " · triggered " + triggered.Replace("Today", "today", StringComparison.Ordinal) : "");
        actor.Content = view.Actor is { } who ? ForgeAvatars.Avatar(who, AvatarSource, 20) : null;
        actor.IsVisible = view.Actor is not null;
        status.Text = ForgeRuns.StateText(view.State);
        status.Foreground = ForgeRuns.Tone(view.State);
        var jobs = Jobs();
        // A rerun can keep a job's id, so a log belongs to the start it was read for.
        foreach (var (job, _) in jobs)
            if (logs.TryGetValue(job.Id, out var old) && (old.InProgress || job.State is "running" or "queued" || started.GetValueOrDefault(job.Id) != job.At)) logs.Remove(job.Id);
        if (!jobs.Any(job => job.Job.Id == selectedJob)) selectedJob = (jobs.FirstOrDefault(job => job.Job.State == "failure").Job ?? jobs.FirstOrDefault().Job)?.Id ?? "";
        Render();
    }

    private void Render()
    {
        // The place in one job's steps means nothing in another's; a refresh of the same job keeps it.
        if (renderedJob != selectedJob) { renderedJob = selectedJob; steps.Offset = default; }
        var jobs = Jobs();
        jobsPanel.Children.Clear();
        stepsPanel.Children.Clear();
        foreach (var (job, _) in jobs) jobsPanel.Children.Add(JobRow(job));
        var current = jobs.FirstOrDefault(job => job.Job.Id == selectedJob);
        if (current.Job is null) { jobTitle.Text = ""; if (jobs.Count == 0) stepsPanel.Children.Add(Ui.Text("This run has no jobs yet.", Ui.Muted, 14)); return; }
        jobTitle.Text = current.Job.Title;
        var anyOpen = current.Steps.Any(step => state.StepOpen(Key(current.Job, step), step.State == "failure"));
        if (anyOpen && !logs.ContainsKey(current.Job.Id) && current.Job.State is not ("running" or "queued")) _ = EnsureLogAsync(current.Job.Id);
        foreach (var step in current.Steps) stepsPanel.Children.Add(StepBlock(current.Job, step));
        if (site.Allows(current.Job.Url))
        {
            var open = Ui.Button("Open full log on " + site.Forge.Words.Forge, () => site.Open(current.Job.Url), ForgeIcons.ExternalLink);
            open.HorizontalAlignment = HorizontalAlignment.Left; open.Margin = new Thickness(0, 8);
            stepsPanel.Children.Add(open);
        }
    }

    private string Key(ForgeRow job, ForgeRow step) => ForgeRunState.StepKey(runId, job.Id, StepNumber(step));

    private static int StepNumber(ForgeRow step) => int.TryParse(step.Id[(step.Id.LastIndexOf('/') + 1)..], out var number) ? number : 0;

    private Control JobRow(ForgeRow job)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Margin = new Thickness(8, 8) };
        var icon = Ui.Icon(ForgeRuns.Glyph(job.State), ForgeRuns.Tone(job.State), 16);
        row.Children.Add(icon);
        var name = Ui.Text(job.Title, Ui.TextBrush, 14); name.Margin = new Thickness(8, 0);
        Grid.SetColumn(name, 1); row.Children.Add(name);
        if (job.Right.Length > 0) { var time = Ui.Text(job.Right, Ui.Muted, 12); Grid.SetColumn(time, 2); row.Children.Add(time); }
        var border = new Border
        {
            Name = "ForgeJob" + job.Id,
            Child = row,
            CornerRadius = new CornerRadius(4),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = job.Id == selectedJob ? Ui.Selected : Brushes.Transparent
        };
        border.PointerPressed += (_, e) => { if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) Select(job.Id); };
        return border;
    }

    /// <summary>Shows the steps of a job.</summary>
    internal void Select(string jobId) { selectedJob = jobId; Render(); }

    private Control StepBlock(ForgeRow job, ForgeRow step)
    {
        var key = Key(job, step);
        var open = state.StepOpen(key, step.State == "failure");
        var line = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto"), Margin = new Thickness(8, 8) };
        line.Children.Add(Ui.Icon(open ? ForgeIcons.ArrowDown : ForgeIcons.ArrowRight, Ui.Muted, 16));
        var icon = Ui.Icon(ForgeRuns.Glyph(step.State), ForgeRuns.Tone(step.State), 16); icon.Margin = new Thickness(8, 0);
        Grid.SetColumn(icon, 1); line.Children.Add(icon);
        var name = Ui.Text(step.Title, Ui.TextBrush, 14); Grid.SetColumn(name, 2); line.Children.Add(name);
        var time = step.Right.Length > 0 ? step.Right : step.State == "running" ? ForgeRuns.Elapsed(step.At, now()) : "";
        if (time.Length > 0) { var duration = Ui.Text(time, Ui.Muted, 12); Grid.SetColumn(duration, 3); line.Children.Add(duration); }
        var header = new Border { Name = "ForgeStep" + step.Id.Replace('/', '_'), Child = line, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        header.PointerPressed += (_, e) => { if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) ToggleStep(job.Id, StepNumber(step)); };
        var block = new StackPanel { Name = "ForgeStepBlock" + step.Id.Replace('/', '_') };
        block.Children.Add(header);
        if (open) block.Children.Add(StepLog(job, step, key));
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = block };
    }

    private Control StepLog(ForgeRow job, ForgeRow step, string key)
    {
        var margin = new Thickness(40, 0, 0, 8);
        Control Note(string text) { var note = Ui.Text(text, Ui.Muted, 13); note.Margin = margin; note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None; return note; }
        if (!logs.TryGetValue(job.Id, out var log)) return Note(job.State is "running" or "queued" ? NotReady() : "Loading the log…");
        if (log.InProgress) return Note(NotReady());
        if (log.Problem is not null) return ForgeFixButton.Under(Note(log.Problem), log.Problem, context, site, workspace, () => { logs.Remove(job.Id); Refresh(); });
        var found = log.Steps.FirstOrDefault(s => s.Number == StepNumber(step)) ?? (log.Steps.Count == 1 && log.Steps[0].Number == 0 ? log.Steps[0] : null);
        if (found is null || found.Lines.Count == 0) return Note(step.State is "skipped" ? "This step was skipped." : "This step wrote no log lines.");
        var view = new ForgeLogView(found, key, state) { Margin = margin };
        if (found.Cut > 0)
        {
            var panel = new StackPanel { Children = { Note(found.Cut + (found.Cut == 1 ? " earlier line was" : " earlier lines were") + " left out to keep this short."), view } };
            return panel;
        }
        return view;
    }

    private static string NotReady() => "Not ready yet. The log is available when the job finishes.";

    /// <summary>Opens or closes one step; the choice is kept by key across redraws and polls.</summary>
    internal void ToggleStep(string jobId, int number)
    {
        var job = Jobs().FirstOrDefault(j => j.Job.Id == jobId);
        var step = job.Steps?.FirstOrDefault(s => StepNumber(s) == number);
        if (step is null) return;
        var key = Key(job.Job, step);
        state.SetStep(key, !state.StepOpen(key, step.State == "failure"));
        selectedJob = jobId;
        Render();
    }

    /// <summary>Expand all and Collapse all: every step of the selected job.</summary>
    internal void SetAll(bool open)
    {
        var job = Jobs().FirstOrDefault(j => j.Job.Id == selectedJob);
        if (job.Job is null) return;
        foreach (var step in job.Steps) state.SetStep(Key(job.Job, step), open);
        Render();
    }

    internal void ApplyLog(string jobId, ForgeLog log) { logs[jobId] = log; Render(); }

    private async Task EnsureLogAsync(string jobId)
    {
        if (!loading.Add(jobId)) return;
        var token = lifetime?.Token ?? CancellationToken.None;
        ForgeLog log;
        try { log = await Task.Run(() => loadLog(jobId, token), token); }
        catch (OperationCanceledException) { loading.Remove(jobId); return; }
        catch (Exception error) { log = new([], 0, "", error.Message); }
        loading.Remove(jobId);
        if (token.IsCancellationRequested) return;
        logs[jobId] = log;
        Render();
    }

    /// <summary>A check's way to wait for the log a step asked for.</summary>
    internal async Task SettleAsync() { while (loading.Count > 0) await Task.Delay(10); }
}