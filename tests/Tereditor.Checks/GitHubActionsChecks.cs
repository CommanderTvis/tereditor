using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>Headless: the Actions tab and a run's page with fake data: sidebar, pinned header, virtualized run list and log lines, paging, polls and expand state.</summary>
internal static partial class GitHubActionsChecks
{
    private const int Count = 5000;
    private static readonly string[] Workflows = ["5", "6", "7"];

    [GeneratedRegex(@"^ForgeRun\d+$")]
    private static partial Regex RowName();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump(Func<bool> done, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(20);
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow > end) throw new InvalidOperationException("Timed out waiting for " + what);
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Layout(Window window)
    {
        for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    }

    private static Control? Named(Control root, string name) => root.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);

    private static List<Border> LiveRows(Control root) => [.. root.GetVisualDescendants().OfType<Border>().Where(b => b.Name is { } n && RowName().IsMatch(n) && b.IsEffectivelyVisible)];

    private static string Text(Control root) => string.Concat(root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Inlines is { Count: > 0 } ? string.Concat(t.Inlines.OfType<Run>().Select(r => r.Text)) : t.Text));

    // The links and the shared trigger word come from the host half (GitHubViews), as it fills them for each run.
    private static ForgeRun Make(int index, string suffix = "") => Linked(Raw(index, suffix));

    private static ForgeRun Linked(ForgeRun run) => run with
    {
        Trigger = run.Event switch { "schedule" => "schedule", "workflow_dispatch" => "manual", "push" => "push", "pull_request" or "pull_request_target" => "change", _ => "" },
        ActorUrl = "https://github.com/" + run.Actor,
        CommitUrl = run.Sha.Length > 0 ? "https://github.com/o/r/commit/" + run.Sha : "",
        FileUrl = run.GroupPath.StartsWith("dynamic/", StringComparison.Ordinal) ? "" : "https://github.com/o/r/blob/HEAD/" + run.GroupPath,
    };

    private static ForgeRun Raw(int index, string suffix)
    {
        var id = (9000 - index).ToString();
        return index switch
        {
            0 => new(id, "Fix the thing", "running", "CI", "5", ".github/workflows/ci.yml", 400, "push", "ann", "abcdef1234", "main", "2026-11-18T13:33:00Z", "", "https://github.com/o/r/actions/runs/" + id),
            1 => new(id, "Break the thing", "failure", "Nightly", "7", ".github/workflows/nightly.yml", 12, "schedule", "bob", "1234567abc", "main", "2026-11-17T20:42:00Z", "1m 4s", "https://github.com/o/r/actions/runs/" + id),
            2 => new(id, string.Join(' ', Enumerable.Repeat("A very long run title that has to wrap", 8)), "success", "CI", "5", ".github/workflows/ci.yml", 399, "push", "ann", "9999999abc", "feature/long-branch-name", "2026-11-17T09:00:00Z", "2m 5s", "https://github.com/o/r/actions/runs/" + id),
            3 => new(id, "Update dependencies", "success", "Dependabot Updates", "6", "dynamic/dependabot/dependabot-updates", 77, "dynamic", "dependabot[bot]", "", "main", "2026-11-16T09:00:00Z", "30s", "https://github.com/o/r/actions/runs/" + id),
            _ => new(id, "Run " + index + suffix, index % 7 == 0 ? "failure" : "success", "CI", "5", ".github/workflows/ci.yml", 400 - index, "pull_request", "ann", "abcdef1234", "main", "2026-11-10T09:00:00Z", "1m 1s", "https://github.com/o/r/actions/runs/" + id)
        };
    }

    /// <summary>The widths the filter-row sweep visits, from a wide pane down to the narrowest the workbench allows.</summary>
    internal static readonly int[] SweepWidths = [1280, 1000, 800, 640, 520, 440, 380, 320];

    /// <summary>Asserts that no two visible children of a row intersect and none is cut off by the row or by its own box.</summary>
    internal static List<string> Overlaps(Panel row, string where)
    {
        var problems = new List<string>();
        Action<bool, string> Check = (ok, message) => { if (!ok) problems.Add(where + ": " + message); };
        static string Name(Control c) => c.Name ?? c.GetType().Name;
        var kids = row.Children.Where(c => c.IsVisible && c.Bounds.Width > 0).ToList();
        Check(kids.Count > 0, "the row has controls");
        foreach (var kid in kids)
        {
            Check(kid.Bounds.Left >= -0.5 && kid.Bounds.Right <= row.Bounds.Width + 0.5, Name(kid) + " fits in the row (" + kid.Bounds + " of " + row.Bounds.Width + ")");
            Check(kid.DesiredSize.Deflate(kid.Margin) is var want && want.Width <= kid.Bounds.Width + 0.5 && want.Height <= kid.Bounds.Height + 0.5, Name(kid) + " is not clipped (wants " + kid.DesiredSize.Deflate(kid.Margin) + ", has " + kid.Bounds.Size + ")");
        }
        for (var a = 0; a < kids.Count; a++)
            for (var b = a + 1; b < kids.Count; b++)
                Check(!kids[a].Bounds.Deflate(0.5).Intersects(kids[b].Bounds.Deflate(0.5)), Name(kids[a]) + " and " + Name(kids[b]) + " overlap");
        return problems;
    }

    /// <summary>Headless Skia: the runs header at every width wraps its count, auto-refresh and filters without overlap, and saves PNGs (wide and narrow, light and dark).</summary>
    internal static void RunSweep()
    {
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
        static Task<ForgeView> Load(ForgeViewParams p, CancellationToken token)
        {
            var runs = Enumerable.Range(0, 3).Select(i => Make(i, "")).ToList();
            ForgeRunGroup[] known = [new("5", "CI", ".github/workflows/ci.yml", "active"), new("6", "Dependabot Updates", "dynamic/dependabot/dependabot-updates", "active")];
            return Task.FromResult(new ForgeView(false, "r", "All workflows", "Showing runs from all workflows", "none", [], [],
                [new("group", "Workflow", [.. known.Select(w => w.Name)], ""), new("event", "Event", ["push"], ""), new("status", "Status", ["failure"], ""), new("branch", "Branch", ["main"], ""), new("actor", "Actor", ["ann"], "")], false, "5,000 workflow runs")
            { Runs = runs, Groups = known, RepoUrl = "https://github.com/o/r", Total = 3 });
        }
        var problems = new List<string>();
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                foreach (var width in SweepWidths)
                {
                    var tab = new ForgeRunsTab(null, GitHubUI.Site, "w", Load, () => DateTimeOffset.Parse("2026-11-18T14:00:00Z"), TimeZoneInfo.Utc);
                    var window = new Window { Width = width, Height = 600, Content = tab, Background = Ui.Terminal, RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark };
                    window.Show();
                    Pump(() => tab.RunCount >= 3 && Named(tab, "ForgeChipActor") is not null, "the runs at " + width);
                    Layout(window);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    if (width is 1280 or 520 or 320)
                    {
                        using var frame = window.CaptureRenderedFrame();
                        var path = CheckRoot.Artifact("forge-runs-filter-row", theme + "-" + width + ".png");
                        frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + path);
                    }
                    foreach (var name in tab.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "ForgeRunTitle" && t.Text!.Length < 20))
                        if (name.Bounds.Width <= 0 || name.TextLayout.TextLines.Count > 1 || name.TextLayout.TextLines.Any(line => line.HasCollapsed)) problems.Add(theme + " " + width + "px: the title " + name.Text + " is cut (" + name.Bounds + ")");
                    problems.AddRange(Overlaps((Panel)Named(tab, "ForgeRunTableHeader")!, theme + " " + width + "px"));
                    window.Close();
                }
            }
        }
        finally { Ui.Apply(original); }
        Require(problems.Count == 0, string.Join("\n", problems));
        Console.WriteLine("PASS Actions filter row: no two controls overlap and none is clipped from " + SweepWidths[0] + " down to " + SweepWidths[^1] + " px, in both themes");
    }

    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
        var utc = TimeZoneInfo.Utc;
        var plus = TimeZoneInfo.CreateCustomTimeZone("plus", TimeSpan.FromHours(1), "plus", "plus");
        var clock = DateTimeOffset.Parse("2026-11-18T14:00:00Z");
        Require(ForgeRuns.Started("2026-11-18T13:33:00Z", clock, plus) == "Today at 2:33 PM", "A run from today reads 'Today at 2:33 PM'");
        Require(ForgeRuns.Started("1970-01-01T00:00:00Z", clock, utc).Length == 0 && ForgeRuns.Started("0001-01-01T00:00:00Z", clock, utc).Length == 0, "No time reads as nothing, not as Jan 1");
        Require(ForgeRuns.StateText("unknown") == "Unknown result" && !ReferenceEquals(ForgeRuns.Tone("unknown"), Ui.Success), "An unknown result says so");
        Require(ForgeRuns.Started("2026-11-17T20:42:00Z", clock, plus) == "Nov 17, 9:42 PM GMT+1", "An older run reads the date, the time and the zone offset");
        var (found, free) = ForgeRunsTab.ParseSearch("branch:main status:failure fix bug nosuch:x", GitHubUI.Definition.RunQualifiers);
        Require(found.Count == 2 && found["branch"] == "main" && found["status"] == "failure" && free == "fix bug nosuch:x", "The search box splits runs qualifiers from free text");
        Require(ForgeLogView.Plain("\x1b[36;1mmake\x1b[0m done") == "make done" && ForgeLogView.Runs("\x1b[31mred\x1b[0m plain", Ui.TextBrush).ToList() is [{ Text: "red" } red, { Text: " plain" }] && ReferenceEquals(red.Foreground, Ui.Danger),
            "Color codes become runs in the theme's own colors");

        var version = 0;
        var requests = new List<ForgeViewParams>();
        Task<ForgeView> Load(ForgeViewParams p, CancellationToken token)
        {
            requests.Add(p);
            var revision = $"v{version}-{p.Page}-{string.Join(',', p.Filters.Select(f => f.Key + f.Value))}";
            if (p.Revision == revision) return Task.FromResult(new ForgeView(true, revision, "", "", "none", [], [], [], false) { Total = Count });
            var runs = Enumerable.Range((p.Page - 1) * p.Limit, p.Limit).Where(i => i < Count).Select(i => Make(i, i == 9 && version > 0 ? " changed" : "")).ToList();
            var workflow = p.Filters.FirstOrDefault(f => f.Key == "group")?.Value ?? "";
            ForgeRunGroup[] known = [new("5", "CI", ".github/workflows/ci.yml", "active"), new("6", "Dependabot Updates", "dynamic/dependabot/dependabot-updates", "active"), new("7", "Slow checks", ".github/workflows/slow.yml", "disabled_manually")];
            return Task.FromResult(new ForgeView(false, revision, known.FirstOrDefault(w => w.Id == workflow)?.Name ?? "All workflows", workflow.Length > 0 ? "Showing runs from CI" : "Showing runs from all workflows", "none", [], [],
                [new("group", "Workflow", [.. known.Select(w => w.Name)], known.FirstOrDefault(w => w.Id == workflow)?.Name ?? ""), new("event", "Event", ["push"], ""), new("status", "Status", ["failure"], ""), new("branch", "Branch", ["main"], ""), new("actor", "Actor", ["ann"], "")],
                p.Page * p.Limit < Count, Count.ToString("N0") + " workflow runs")
            { Runs = runs, Groups = p.Page == 1 ? known : [], RepoUrl = "https://github.com/o/r", Total = Count });
        }

        var baseline = GC.GetAllocatedBytesForCurrentThread();
        var tab = new ForgeRunsTab(null, GitHubUI.Site, "w", Load, () => clock, utc);
        var window = new Window { Width = 1100, Height = 700, Content = tab };
        window.Show();
        Pump(() => tab.RunCount >= ForgeRunsTab.PageSize, "the first page of runs");
        Layout(window);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
        Require(allocated < 256L * 1024 * 1024, "Building the first page allocates under 256 MB on the UI thread (" + allocated / 1024 / 1024 + " MB)");
        Require(requests[0].Page == 1 && requests[0].Limit == ForgeRunsTab.PageSize, "The first request asks for one page");
        Require(Named(tab, ForgeWebLink.ButtonName) is Button { IsVisible: true, Tag: "https://github.com/o/r/actions" } open && ToolTip.GetTip(open) is string && AutomationProperties.GetName(open) == "Open in browser", "The Actions list offers Open in browser to https://github.com/o/r/actions");
        Require(Named(tab, "ForgeGroupAll") is { } && Named(tab, "ForgeGroup5") is { } && Named(tab, "ForgeGroup7") is { }, "The sidebar lists All workflows and every workflow");
        Require(Named(tab, "ForgeGroupAll") is Border { Background: var all } && ReferenceEquals(all, Ui.Selected), "All workflows is selected at first");
        Require(Text(tab).Contains("Showing runs from all workflows", StringComparison.Ordinal) && Text(tab).Contains("5,000 workflow runs", StringComparison.Ordinal) && Text(tab).Contains("Auto-refresh: 30s", StringComparison.Ordinal), "The header shows the subtitle, the count and the auto-refresh choice");
        Require(Named(tab, "ForgeRunSearch") is TextBox { PlaceholderText: "Search runs" }, "The search box says Search runs");
        Require(Named(tab, "ForgeChipWorkflow") is { } && Named(tab, "ForgeChipActor") is { }, "The table header offers the filter dropdowns");
        Require(tab.Polling, "Auto-refresh runs by default");
        tab.SetAutoRefresh(0);
        Require(!tab.Polling, "Auto-refresh off stops the poll");
        tab.SetAutoRefresh(60);
        Require(tab.Polling, "Auto-refresh 60s polls again");

        var running = Named(tab, "ForgeRun9000");
        var failed = Named(tab, "ForgeRun8999");
        var longRun = Named(tab, "ForgeRun8998");
        Require(running is not null && failed is not null && longRun is not null, "The running, failed and long runs are in view");
        Require(Text(running!).Contains("Fix the thing", StringComparison.Ordinal) && Text(running!).Contains("CI #400: Commit abcdef1 pushed by ann", StringComparison.Ordinal) && Text(running!).Contains("Today at 1:33 PM", StringComparison.Ordinal), "A running run shows its title, trigger and start");
        Require(Text(failed!).Contains("Nightly #12: Scheduled", StringComparison.Ordinal) && Text(failed!).Contains("1m 4s", StringComparison.Ordinal) && Text(failed!).Contains("Nov 17, 8:42 PM GMT+0", StringComparison.Ordinal), "A failed run shows its schedule, duration and date");
        Require(Named(failed!, "ForgeRunBranch") is not null && Named(running!, "ForgeRunMore") is not null, "A run row has a branch chip and a menu");
        var heading = (TextBlock)Named(longRun!, "ForgeRunTitle")!;
        Require(heading is { MaxLines: 2, TextWrapping: TextWrapping.Wrap } && heading.Bounds.Height <= heading.FontSize * 1.7 * 2 && heading.Bounds.Height > heading.FontSize * 1.7, "A long title wraps to two lines and ends with an ellipsis");

        var header = Named(tab, "ForgeRunTableHeader")!;
        var top = header.TranslatePoint(new Point(0, 0), tab)!.Value.Y;
        var title = Named(tab, "ForgeRunSearch")!.TranslatePoint(new Point(0, 0), tab)!.Value.Y;
        var guard = 0;
        while (tab.RunCount < ForgeRunsTab.MaxRuns && guard++ < 60)
        {
            var before = tab.RunCount;
            tab.Scroller.ScrollToEnd();
            Layout(window);
            Pump(() => tab.RunCount > before || guard > 55, "the next page");
            Layout(window);
        }
        Require(tab.RunCount == ForgeRunsTab.MaxRuns, "Paging stops at the cap of " + ForgeRunsTab.MaxRuns + " runs (got " + tab.RunCount + ")");
        Require(requests.Max(r => r.Page) == ForgeRunsTab.MaxRuns / ForgeRunsTab.PageSize + 1 || requests.Max(r => r.Page) == ForgeRunsTab.MaxRuns / ForgeRunsTab.PageSize, "Pages are read one at a time as the list is scrolled");
        tab.Scroller.ScrollToEnd(); Layout(window);
        Require(header.TranslatePoint(new Point(0, 0), tab)!.Value.Y == top && Named(tab, "ForgeRunSearch")!.TranslatePoint(new Point(0, 0), tab)!.Value.Y == title, "The header, search and table header stay pinned after scrolling to the end");
        Require(tab.Items[^1] is not ForgeRun && Text(tab).Contains("Showing the latest 500 runs", StringComparison.Ordinal), "The capped list says to refine the search");
        var live = LiveRows(tab);
        Require(live.Count is > 0 and < 60, "At the end of 500 runs only " + live.Count + " row controls are live (under 60)");
        var viewport = tab.Scroller.Viewport.Height;
        tab.Scroller.Offset = new Vector(0, (tab.Scroller.Extent.Height - viewport) / 2);
        Layout(window);
        live = LiveRows(tab);
        var indexes = live.Select(row => tab.Items.ToList().FindIndex(item => item is ForgeRun run && "ForgeRun" + run.Id == row.Name)).ToList();
        Require(live.Count is > 0 and < 60 && indexes.All(i => i >= 0), "In the middle only " + live.Count + " row controls are live (under 60)");
        Require(Math.Abs(indexes.Average() - tab.RunCount / 2.0) < 60, "The rows in view in the middle are the middle items (mean index " + indexes.Average() + ")");
        Require(live.All(row => Text(row).Contains("Run " + indexes[live.IndexOf(row)], StringComparison.Ordinal) || indexes[live.IndexOf(row)] < 4), "Each live row shows its own item");

        var events = new List<NotifyCollectionChangedEventArgs>();
        tab.Items.CollectionChanged += (_, e) => events.Add(e);
        version = 1;
        var poll = tab.PollAsync();
        Pump(() => poll.IsCompleted, "a poll");
        Require(events.Count == 1 && events[0].Action == NotifyCollectionChangedAction.Replace && ((ForgeRun)events[0].NewItems![0]!).Title == "Run 9 changed", "A poll with one changed run replaces one row");
        var again = tab.PollAsync();
        Pump(() => again.IsCompleted, "a second poll");
        Require(events.Count == 1, "A poll with nothing new changes no row");

        tab.Choose("group", "5");
        Pump(() => requests.Any(r => r.Filters.Any(f => f is { Key: "group", Value: "5" })) && tab.RunCount > 0 && tab.RunCount <= ForgeRunsTab.PageSize, "the filtered list");
        Layout(window);
        Require(Text(tab).Contains("Showing runs from CI", StringComparison.Ordinal) && Named(tab, "ForgeGroup5") is Border { Background: var picked } && ReferenceEquals(picked, Ui.Selected), "Choosing a workflow filters the list and selects it in the sidebar");
        tab.SetSidebar(false); Layout(window);
        Require(Named(tab, "ForgeSidebar") is { IsEffectivelyVisible: false }, "Collapse sidebar hides the sidebar");
        tab.SetSidebar(true);
        window.Close();
        Console.WriteLine("PASS GitHub Actions tab: sidebar, pinned header, paging, virtualized rows, polls (" + (allocated / 1024 / 1024) + " MB allocated on the UI thread for the first page)");

        SparseSearch();
        RunPage();
    }

    /// <summary>The words of a search are matched page by page, so the list goes on past pages without a match until it finds one or the runs end.</summary>
    private static void SparseSearch()
    {
        foreach (var (match, found) in new[] { (4, true), (99, false) })
        {
            var pages = new List<int>();
            var tab = new ForgeRunsTab(null, GitHubUI.Site, "w", (p, token) =>
            {
                lock (pages) pages.Add(p.Page);
                return Task.FromResult(new ForgeView(false, "s", "All workflows", "", "none", [], [], [], p.Page < 6, "180 workflow runs") { Runs = p.Page == match ? [Make(100, "")] : [], RepoUrl = "https://github.com/o/r", Total = 180 });
            }, () => DateTimeOffset.Parse("2026-11-18T14:00:00Z"), TimeZoneInfo.Utc);
            var window = new Window { Width = 1100, Height = 700, Content = tab };
            window.Show();
            var centre = (TextBlock)Named(tab, "ForgeRunsCentre")!;
            Pump(() => { lock (pages) return pages.Count == 6; }, "every page of the search");
            Pump(() => tab.RunCount == (found ? 1 : 0) && (found ? !centre.IsVisible : centre is { IsVisible: true, Text: "No workflow runs matched your search." }), "the end of the search");
            Require(pages.SequenceEqual([1, 2, 3, 4, 5, 6]), "A search reads each page once, in order: " + string.Join(", ", pages));
            window.Close();
        }
        Console.WriteLine("PASS Actions search: pages without a match do not end the search");
    }

    private static ForgeView RunView(string revision, string jobState, string started = "2026-11-01T10:00:00Z")
    {
        ForgeRow[] rows =
        [
            new("1", "build", jobState, "", [], "2m 5s", "https://github.com/o/r/actions/runs/9/job/1", started),
            new("1/1", "Set up job", "success", "", [], "1s", "", "2026-11-01T10:00:00Z", 1),
            new("1/2", "Build", jobState == "running" ? "running" : "failure", "", [], jobState == "running" ? "" : "1m", "", "2026-11-01T10:00:03Z", 1),
            new("1/3", "Post job", jobState == "running" ? "queued" : "skipped", "", [], "", "", "", 1),
            new("2", "lint", "success", "", [], "10s", "https://github.com/o/r/actions/runs/9/job/2", "2026-11-01T10:00:00Z"),
            new("2/1", "Lint", "success", "", [], "10s", "", "2026-11-01T10:00:00Z", 1)
        ];
        return new(false, revision, "Fix it #4", "CI · Commit abcdef1 pushed by ann", jobState == "running" ? "running" : "failure", rows, [], [], false, "https://github.com/o/r/actions/runs/9") { Triggered = "2026-11-01T09:55:00Z" };
    }

    private static ForgeLog BigLog(int lines)
    {
        var setup = new ForgeLogStep(1, "Set up job", [new ForgeLogLine("10:00:00", "Runner started")], false, 0);
        var build = new List<ForgeLogLine> { new("10:00:03", "Run make") { Header = true } };
        build.AddRange(Enumerable.Range(0, lines).Select(i => new ForgeLogLine("10:00:04", i == lines - 1 ? "boom" : "\x1b[32mline " + i + "\x1b[0m") { Grouped = true, Error = i == lines - 1 }));
        return new([setup, new ForgeLogStep(2, "Build", build, true, 0), new ForgeLogStep(3, "Post job", [], false, 0)], 0, "https://github.com/o/r/actions/runs/9/job/1");
    }

    private static void RunPage()
    {
        var revision = 0;
        var logRequests = new List<string>();
        var clock = DateTimeOffset.Parse("2026-11-01T10:00:20Z");
        var state = "failure";
        var started = "2026-11-01T10:00:00Z";
        var tab = new ForgeRunTab(null, GitHubUI.Site, "w", "run:9", (p, token) => Task.FromResult(RunView("r" + revision, state, started)),
            (job, token) => { logRequests.Add(job); return Task.FromResult(state == "running" ? new ForgeLog([], 0, "", "This job is still running.", true) : BigLog(100_000)); }, () => clock, TimeZoneInfo.Utc);
        var window = new Window { Width = 1100, Height = 700, Content = tab };
        window.Show();
        var load = tab.LoadAsync();
        Pump(() => load.IsCompleted, "the run");
        Layout(window);
        Require(Text(tab).Contains("Fix it #4", StringComparison.Ordinal) && Named(tab, "ForgeJob1") is { } && Named(tab, "ForgeJob2") is { }, "The run page lists its jobs");
        Require(tab.SelectedJob == "1" && Named(tab, "ForgeStep1_2") is not null, "The failed job is selected and shows its steps");
        Require(Named(tab, ForgeWebLink.ButtonName) is Button { IsVisible: true, Tag: "https://github.com/o/r/actions/runs/9" } open && ToolTip.GetTip(open) is string && AutomationProperties.GetName(open) == "Open in browser", "A run page offers Open in browser to https://github.com/o/r/actions/runs/9");
        Pump(() => logRequests.Count > 0 && Named(tab, "ForgeStepLog") is not null, "the failed step's log");
        Layout(window);
        Require(tab.GetVisualDescendants().OfType<ForgeLogView>().Count() == 1, "Only the failed step is open at first");
        var log = tab.GetVisualDescendants().OfType<ForgeLogView>().Single();
        Require(log.Rows.Count == 100_001 && log.Height < 500, "A 100,000 line log is data: one row per line, a bounded viewport");
        var rows = log.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.FontFamily == Ui.CodeFont).ToList();
        Require(rows.Count is > 0 and < 60, "Only the visible log lines are controls (" + rows.Count + ")");
        Require(Text(log).Contains("Run make", StringComparison.Ordinal) && Text(log).Contains("line 0", StringComparison.Ordinal) && !Text(log).Contains('\x1b'), "Log lines show with line numbers and no raw color codes");
        log.Toggle(0, false);
        Layout(window);
        Require(log.Rows.Count == 1, "Closing a group hides its lines");
        log.Toggle(0, true);

        tab.ToggleStep("1", 1);
        Layout(window);
        Require(tab.GetVisualDescendants().OfType<ForgeLogView>().Count() == 2, "A click opens a step and shows its log lines");
        revision++;
        var refresh = tab.LoadAsync();
        Pump(() => refresh.IsCompleted, "a refresh");
        Layout(window);
        Require(tab.GetVisualDescendants().OfType<ForgeLogView>().Count() == 2, "Open steps stay open after a refresh");
        tab.SetAll(false);
        Layout(window);
        Require(!tab.GetVisualDescendants().OfType<ForgeLogView>().Any(), "Collapse all hides every log");
        revision++;
        var later = tab.LoadAsync();
        Pump(() => later.IsCompleted, "a refresh after collapsing");
        Layout(window);
        Require(!tab.GetVisualDescendants().OfType<ForgeLogView>().Any(), "A collapsed failed step stays collapsed after a refresh");
        tab.SetAll(true);
        Layout(window);
        Require(tab.GetVisualDescendants().OfType<ForgeLogView>().Count() == 2, "Expand all opens the steps that have lines");
        tab.Select("2"); Layout(window);
        Require(Named(tab, "ForgeStep2_1") is not null && Named(tab, "ForgeStep1_2") is null, "Choosing a job shows that job's steps");
        Require(Text(tab).Contains("pushed by ann · triggered today at 9:55 AM", StringComparison.Ordinal), "The page words the trigger time: " + Text(tab));

        // Another job starts at its top; a refresh of the same job stays where it is.
        window.Height = 300;
        tab.Select("1"); Layout(window);
        var steps = (ScrollViewer)Named(tab, "ForgeStepsScroll")!;
        steps.Offset = new Vector(0, 200); Layout(window);
        revision++;
        var same = tab.LoadAsync();
        Pump(() => same.IsCompleted, "a refresh of a scrolled job");
        Layout(window);
        Require(steps.Offset.Y == 200, "A refresh keeps the place in the job's steps (" + steps.Offset.Y + ")");
        tab.Select("2"); Layout(window);
        tab.Select("1"); Layout(window);
        Require(steps.Offset.Y == 0, "Choosing another job starts at the top of its steps");

        // A rerun under the same job id has its own log.
        var asked = logRequests.Count(job => job == "1");
        started = "2026-11-01T11:00:00Z"; revision++;
        var rerun = tab.LoadAsync();
        Pump(() => rerun.IsCompleted && logRequests.Count(job => job == "1") == asked + 1, "the log of the rerun");
        window.Close();

        state = "running";
        revision++;
        var running = new ForgeRunTab(null, GitHubUI.Site, "w", "run:9", (p, token) => Task.FromResult(RunView("r" + revision, state)), (job, token) => Task.FromResult(new ForgeLog([], 0, "", "This job is still running.", true)), () => clock);
        var second = new Window { Width = 1100, Height = 700, Content = running };
        second.Show();
        var wait = running.LoadAsync();
        Pump(() => wait.IsCompleted, "the running run");
        running.ToggleStep("1", 2);
        running.SettleAsync().GetAwaiter().GetResult();
        Layout(second);
        Require(Text(running).Contains("Not ready yet", StringComparison.Ordinal) && Text(running).Contains("17s", StringComparison.Ordinal) && !Text(running).Contains("Step time so far", StringComparison.Ordinal),
            "A running step shows its elapsed time in the row without repeating it in the log notice");
        second.Close();
        Console.WriteLine("PASS GitHub run page: jobs, steps, virtualized logs, expand state across refreshes, Collapse all, running job");
    }
}