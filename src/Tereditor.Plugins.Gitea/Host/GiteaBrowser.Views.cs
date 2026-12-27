using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>The generic views (Actions runs and one run, Releases, Labels, Milestones, Notifications) and one job's log.</summary>
public sealed partial class GiteaBrowser
{
    private const int LogStepLines = 5000;
    private const int LogTotalLines = 20000;
    private readonly ConcurrentDictionary<string, ForgeLog> logs = new();

    internal static readonly string[] RunEvents = ["push", "pull_request", "pull_request_target", "schedule", "workflow_dispatch", "release", "issues", "issue_comment"];
    internal static readonly string[] RunStatuses = ["success", "failure", "cancelled", "skipped", "running", "waiting", "blocked"];

    private async Task<ForgeView> FetchViewAsync(string directory, ForgeViewParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var filters = p.Filters.Where(f => f.Value.Length > 0).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.Last().Value);
            var limit = Math.Clamp(p.Limit, 1, 50);
            var view = (p.Kind, p.Id.Length > 0) switch
            {
                (ForgeMethods.Runs, false) => await RunsAsync(directory, target, filters, limit, Math.Max(1, p.Page), ct),
                (ForgeMethods.Runs, true) => await RunAsync(directory, target, p.Id, ct),
                ("releases", false) => await ReleasesAsync(directory, target, limit, ct),
                ("labels", false) => await LabelsAsync(directory, target, ct),
                ("milestones", false) => await MilestonesAsync(directory, target, filters, ct),
                ("notifications", false) => await NotificationsAsync(directory, target, filters, ct),
                _ => Problem("Gitea has no such page here: " + p.Kind)
            };
            if (view.Problem is not null) return view;
            if (view.RepoUrl.Length == 0) view.RepoUrl = target.Url;
            var revision = Revise($"view|{target.Slug}|{p.Kind}|{p.Id}|{string.Join(',', filters.Select(f => f.Key + "=" + f.Value))}|{limit}|{p.Page}", JsonSerializer.Serialize(view, ForgeJson.Default.ForgeView));
            return p.Revision == revision ? view with { Unchanged = true, Revision = revision, Rows = [], Cards = [], Runs = [], Groups = [] } : view with { Revision = revision };
        }
        catch (Exception error) when (IsExpected(error)) { return Problem(Describe(error)); }
    }

    internal static ForgeView Problem(string text) => new(false, "", "", "", "none", [], [], [], false, "", text);

    /// <summary>
    /// Actions: Gitea's runs API (<c>/actions/runs</c>, filters <c>event</c>, <c>branch</c>, <c>status</c>, <c>actor</c>, <c>head_sha</c>) and its
    /// workflows (<c>/actions/workflows</c>, a file name as id). A workflow filter lists that workflow's runs; free text is matched here.
    /// </summary>
    private async Task<ForgeView> RunsAsync(string directory, TeaTarget target, Dictionary<string, string> filters, int limit, int page, CancellationToken ct)
    {
        var repo = await FactsAsync(directory, target, ct);
        if (!repo.Actions) return Problem("Actions are turned off for this repository. Turn them on in the repository settings on Gitea.");
        var groups = new List<ForgeRunGroup>();
        // Every page needs them: a run names only its workflow's file, and the Workflow filter may hold a name.
        var listed = await ApiAsync(directory, target, target.Api + "/actions/workflows", ct, 404);
        if (listed.Ok)
        {
            using var json = JsonDocument.Parse(listed.Body);
            if (json.RootElement.TryGetProperty("workflows", out var list) && list.ValueKind == JsonValueKind.Array)
                groups.AddRange(list.EnumerateArray().Select(w => new ForgeRunGroup(Text(w, "id"), Text(w, "name") is { Length: > 0 } n ? n : Text(w, "id"), Text(w, "path"), Text(w, "state") is { Length: > 0 } s ? s : "active")));
        }
        var wanted = filters.GetValueOrDefault(ForgeMethods.GroupFilter, "");
        var workflow = wanted.Length == 0 ? null : groups.FirstOrDefault(w => w.Id == wanted || w.Name == wanted || w.Path == wanted);
        var scope = workflow?.Id ?? wanted;
        var path = new StringBuilder(scope.Length > 0 ? $"{target.Api}/actions/workflows/{Uri.EscapeDataString(scope)}/runs?" : $"{target.Api}/actions/runs?")
            .Append("limit=").Append(limit.ToString(CultureInfo.InvariantCulture)).Append("&page=").Append(page.ToString(CultureInfo.InvariantCulture));
        foreach (var key in new[] { "event", "branch", "status", "actor", "head_sha" })
            if (filters.TryGetValue(key, out var value)) path.Append('&').Append(key).Append('=').Append(Uri.EscapeDataString(value));
        var answer = await ApiAsync(directory, target, path.ToString(), ct, 404);
        // Forgejo (checked with 11.0.7) has Actions but no API that lists runs.
        if (answer.Status == 404) return Problem("This server has no API that lists Actions runs (Forgejo and older Gitea versions have none). Open Actions on the server to see them.");
        using var runsJson = JsonDocument.Parse(answer.Body);
        var root = runsJson.RootElement;
        var runs = root.TryGetProperty("workflow_runs", out var r) && r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToList() : [];
        var text = filters.GetValueOrDefault(ForgeMethods.SearchFilter, "");
        var items = runs.Select(run => Run(target, run, groups)).Where(run => text.Length == 0 || new[] { run.Title, run.Group, run.Branch, run.Actor }.Any(v => v.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
        var total = Int(root, "total_count") is > 0 and var t ? t : answer.Total >= 0 ? answer.Total : items.Count;
        IReadOnlyList<ForgeFilter> chips =
        [
            new(ForgeMethods.GroupFilter, "Workflow", [.. groups.Select(w => w.Name)], workflow?.Name ?? ""),
            new("event", "Event", RunEvents, filters.GetValueOrDefault("event", "")),
            new("status", "Status", RunStatuses, filters.GetValueOrDefault("status", "")),
            new("branch", "Branch", Distinct(runs.Select(run => Text(run, "head_branch")), filters.GetValueOrDefault("branch", "")), filters.GetValueOrDefault("branch", "")),
            new("actor", "Actor", Distinct(runs.Select(run => Login(run, "actor")), filters.GetValueOrDefault("actor", "")), filters.GetValueOrDefault("actor", ""))
            {
                People = [.. runs.Select(run => Person(run, "actor")).OfType<ForgePerson>().DistinctBy(person => person.Login)]
            },
        ];
        var url = target.Url;
        return new(false, "", workflow?.Name ?? "All workflows", workflow is null ? "Showing runs from all workflows" : "Showing runs from " + workflow.Name, "none", [], [], chips,
            page * limit < total, total.ToString("N0", CultureInfo.InvariantCulture) + (total == 1 ? " workflow run" : " workflow runs"))
        {
            Runs = items,
            Groups = groups,
            RepoUrl = url,
            // Gitea's Actions page has the runners under the repository's settings; it has no caches page.
            Links = repo.CanPush ? [new("Runners", url + "/settings/actions/runners")] : [],
            Total = total,
        };
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string> values, string chosen) =>
        [.. values.Append(chosen).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    internal static ForgeRun Run(TeaTarget target, JsonElement run, IReadOnlyList<ForgeRunGroup> groups)
    {
        var started = Time(run, "started_at") is { Length: > 0 } s ? s : Time(run, "created_at");
        var state = RunState(run);
        var file = Text(run, "path").Split('@')[0];
        var group = groups.FirstOrDefault(g => g.Id == file || g.Path.EndsWith("/" + file, StringComparison.Ordinal));
        var sha = Text(run, "head_sha");
        var actor = Login(run, "actor");
        return new ForgeRun(Long(run, "id").ToString(CultureInfo.InvariantCulture), Text(run, "display_title"), state, group?.Name ?? file, group?.Id ?? file, group?.Path ?? file,
            Int(run, "run_number"), Text(run, "event"), actor, sha, Text(run, "head_branch"), started,
            state is "success" or "failure" or "cancelled" or "skipped" or "unknown" ? Duration(started, Text(run, "completed_at")) : "", Text(run, "html_url"))
        {
            Trigger = Text(run, "event") switch { "schedule" => "schedule", "workflow_dispatch" => "manual", "push" => "push", "pull_request" or "pull_request_target" => "change", _ => "" },
            ActorUrl = actor.Length > 0 ? target.WebRoot + "/" + Uri.EscapeDataString(actor) : "",
            CommitUrl = sha.Length > 0 ? target.Url + "/commit/" + sha : "",
            FileUrl = group is { Path.Length: > 0 } ? target.Url + "/src/branch/" + Uri.EscapeDataString(Text(run, "head_branch") is { Length: > 0 } b ? b : "HEAD") + "/" + group.Path : "",
        };
    }

    /// <summary>The shared run state from Gitea's status and conclusion (GitHub-like values; Gitea adds waiting and blocked).</summary>
    internal static string RunState(JsonElement node) => (Text(node, "status"), Text(node, "conclusion")) switch
    {
        ("completed", "success") => "success",
        ("completed", "failure") => "failure",
        ("completed", "cancelled") => "cancelled",
        ("completed", "skipped") => "skipped",
        ("completed", _) => "unknown",
        ("in_progress" or "running", _) => "running",
        ("success" or "failure" or "cancelled" or "skipped", _) => Text(node, "status"),
        _ => "queued"
    };

    /// <summary>"1 release", "3 releases".</summary>
    internal static string Count(int n, string noun) => n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");

    /// <summary>A time of a run; empty while there is none, which Gitea sends as year 1 or 1970.</summary>
    private static string Time(JsonElement node, string name) =>
        DateTimeOffset.TryParse(Text(node, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time.Year >= 2000 ? Text(node, name) : "";

    internal static string Duration(string from, string to)
    {
        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            || !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end) || end < start || start.Year < 2000) return "";
        var span = end - start;
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{Math.Max(0, span.Seconds)}s";
    }

    private async Task<ForgeView> RunAsync(string directory, TeaTarget target, string id, CancellationToken ct)
    {
        if (!long.TryParse(id, CultureInfo.InvariantCulture, out var number) || number <= 0) return Problem("Not a run id: " + id);
        var key = number.ToString(CultureInfo.InvariantCulture);
        var run = await ApiAsync(directory, target, $"{target.Api}/actions/runs/{key}", ct, 404);
        if (run.Status == 404) return Problem("Gitea has no run " + key + " in this repository.");
        var jobs = await ApiAsync(directory, target, $"{target.Api}/actions/runs/{key}/jobs?limit=50", ct);
        using var runJson = JsonDocument.Parse(run.Body);
        using var jobsJson = JsonDocument.Parse(jobs.Body);
        var r = runJson.RootElement;
        var rows = new List<ForgeRow>();
        if (jobsJson.RootElement.TryGetProperty("jobs", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var job in list.EnumerateArray())
            {
                var jobId = Long(job, "id").ToString(CultureInfo.InvariantCulture);
                rows.Add(new(jobId, Text(job, "name"), RunState(job), "", [], Duration(Text(job, "started_at"), Text(job, "completed_at")), Text(job, "html_url"), Time(job, "started_at")));
                if (job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
                    foreach (var step in steps.EnumerateArray())
                        rows.Add(new(jobId + "/" + Int(step, "number").ToString(CultureInfo.InvariantCulture), Text(step, "name"), RunState(step), "", [],
                            Duration(Text(step, "started_at"), Text(step, "completed_at")), "", Time(step, "started_at"), 1));
            }
        var actor = Login(r, "actor");
        var branch = Text(r, "head_branch");
        var file = Text(r, "path").Split('@')[0];
        var trigger = Text(r, "event") switch { "push" => "pushed by " + actor, "pull_request" or "pull_request_target" => "pull request by " + actor, "schedule" => "scheduled", "workflow_dispatch" => "manually run by " + actor, var other => other + " by " + actor };
        return new(false, "", Text(r, "display_title") + " #" + Int(r, "run_number").ToString(CultureInfo.InvariantCulture),
            $"{file} · {trigger}" + (branch.Length > 0 ? " on " + branch : ""), RunState(r), rows, [], [], false, Text(r, "html_url"))
        { Actor = Person(r, "actor"), Triggered = Time(r, "created_at"), RepoUrl = target.Url };
    }

    /// <summary>Releases as Gitea lists them: newest first, tag and target, draft and pre-release badges, notes as Markdown, assets as links.</summary>
    private async Task<ForgeView> ReleasesAsync(string directory, TeaTarget target, int limit, CancellationToken ct)
    {
        var answer = await ApiAsync(directory, target, $"{target.Api}/releases?limit={limit.ToString(CultureInfo.InvariantCulture)}&page=1", ct);
        using var json = JsonDocument.Parse(answer.Body);
        var cards = new List<ForgeCard>();
        foreach (var release in json.RootElement.EnumerateArray())
        {
            var notes = new StringBuilder(Text(release, "body"));
            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array && assets.GetArrayLength() > 0)
            {
                notes.Append("\n\n**Assets**\n");
                foreach (var asset in assets.EnumerateArray())
                    notes.Append("\n- [").Append(Text(asset, "name").Replace("]", "", StringComparison.Ordinal)).Append("](").Append(Text(asset, "browser_download_url")).Append(") · ").Append(Size(Long(asset, "size")));
            }
            var badge = Bool(release, "draft") ? "Draft" : Bool(release, "prerelease") ? "Pre-release" : "Stable";
            var tag = Text(release, "tag_name");
            cards.Add(new ForgeCard(Text(release, "name") is { Length: > 0 } n ? n : tag, Login(release, "author"), Text(release, "published_at") is { Length: > 0 } at ? at : Text(release, "created_at"),
                tag + (Text(release, "target_commitish") is { Length: > 0 } on ? " · " + on : ""), notes.ToString(), badge, Text(release, "html_url"))
            { AvatarUrl = Person(release, "author")?.AvatarUrl ?? "" });
        }
        var total = answer.Total >= 0 ? answer.Total : cards.Count;
        return new(false, "", "Releases", "", "none", [], cards, [], total > cards.Count, Count(total, "release")) { RepoUrl = target.Url };
    }

    private static string Size(long bytes) => bytes >= 1 << 20 ? (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB"
        : bytes >= 1024 ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KiB" : bytes.ToString(CultureInfo.InvariantCulture) + " B";

    /// <summary>Labels as Gitea's Labels page shows them: the chip, its description, and how many open issues and pull requests carry it.</summary>
    private async Task<ForgeView> LabelsAsync(string directory, TeaTarget target, CancellationToken ct)
    {
        var labels = await PagesAsync(directory, target, target.Api + "/labels", 4, ct);
        var rows = labels.Select(l =>
        {
            var label = Label(l);
            var meta = new List<string>();
            if (label.Description.Length > 0) meta.Add(label.Description);
            if (label.Exclusive) meta.Add("Exclusive");
            if (Bool(l, "is_archived")) meta.Add("Archived");
            return new ForgeRow(Long(l, "id").ToString(CultureInfo.InvariantCulture), "", "none", string.Join(" · ", meta), [label], "",
                target.Url + "/issues?labels=" + Long(l, "id").ToString(CultureInfo.InvariantCulture));
        }).ToList();
        return new(false, "", "Labels", "", "none", rows, [], [], false, Count(rows.Count, "label")) { RepoUrl = target.Url };
    }

    /// <summary>Milestones as Gitea's Milestones page shows them: Open and Closed, the progress, open and closed counts, and the due date.</summary>
    private async Task<ForgeView> MilestonesAsync(string directory, TeaTarget target, Dictionary<string, string> filters, CancellationToken ct)
    {
        var state = filters.GetValueOrDefault("state", "open") == "closed" ? "closed" : "open";
        var list = await PagesAsync(directory, target, target.Api + "/milestones?state=" + state, 4, ct);
        var rows = list.Select(m =>
        {
            var open = Int(m, "open_issues");
            var closed = Int(m, "closed_issues");
            var percent = open + closed == 0 ? 0 : closed * 100 / (open + closed);
            var due = Text(m, "due_on");
            var meta = $"{open} Open · {closed} Closed" + (due.Length > 0 && !due.StartsWith("0001", StringComparison.Ordinal) ? " · Due " + due[..Math.Min(10, due.Length)] : "")
                + (Text(m, "description") is { Length: > 0 } description ? " · " + description.Split('\n')[0] : "");
            return new ForgeRow(Long(m, "id").ToString(CultureInfo.InvariantCulture), Text(m, "title"), Text(m, "state") == "closed" ? "closed" : "open", meta, [],
                percent.ToString(CultureInfo.InvariantCulture) + "% Completed", target.Url + "/milestone/" + Long(m, "id").ToString(CultureInfo.InvariantCulture), Text(m, "updated_at"));
        }).ToList();
        ForgeFilter[] chips = [new("state", "State", ["open", "closed"], state)];
        return new(false, "", "Milestones", "", "none", rows, [], chips, false, Count(rows.Count, state == "open" ? "open milestone" : "closed milestone")) { RepoUrl = target.Url };
    }

    /// <summary>The signed-in account's notifications for this repository (<c>/repos/…/notifications</c>): unread by default, or read ones. Reading here marks nothing.</summary>
    private async Task<ForgeView> NotificationsAsync(string directory, TeaTarget target, Dictionary<string, string> filters, CancellationToken ct)
    {
        var which = filters.GetValueOrDefault("status", "unread") == "read" ? "read" : "unread";
        var answer = await ApiAsync(directory, target, $"{target.Api}/notifications?status-types={which}&limit=50&page=1", ct);
        using var json = JsonDocument.Parse(answer.Body);
        var rows = new List<ForgeRow>();
        foreach (var thread in json.RootElement.EnumerateArray())
        {
            var subject = thread.TryGetProperty("subject", out var s) ? s : default;
            var type = Text(subject, "type");
            var state = Text(subject, "state") switch { "merged" => "merged", "closed" => "closed", "open" => "open", _ => "none" };
            rows.Add(new ForgeRow(Long(thread, "id").ToString(CultureInfo.InvariantCulture), Text(subject, "title"), state,
                type switch { "Pull" => "Pull request", "Issue" => "Issue", "Commit" => "Commit", "Repository" => "Repository", _ => type } + (Bool(thread, "pinned") ? " · Pinned" : ""),
                [], "", Text(subject, "html_url"), Text(thread, "updated_at")));
        }
        ForgeFilter[] chips = [new("status", "Status", ["unread", "read"], which)];
        return new(false, "", "Notifications", which == "unread" ? "Unread notifications for this repository" : "Read notifications for this repository", "none", rows, [], chips, false,
            rows.Count.ToString(CultureInfo.InvariantCulture) + " " + which)
        { RepoUrl = target.Url };
    }

    public async Task<ForgeLog> LogAsync(string directory, ForgeLogParams p, CancellationToken ct)
    {
        try
        {
            if (!long.TryParse(p.JobId, CultureInfo.InvariantCulture, out var id) || id <= 0) return new([], 0, "", "Not a job id: " + p.JobId);
            var target = await TargetAsync(directory, p.Remote, ct);
            var jobAnswer = await ApiAsync(directory, target, $"{target.Api}/actions/jobs/{p.JobId}", ct);
            using var job = JsonDocument.Parse(jobAnswer.Body);
            var url = Text(job.RootElement, "html_url");
            // A rerun keeps the job's id, so its start tells the logs apart.
            var key = target.Login.Name + "|" + target.Slug + "|" + p.JobId + "|" + Text(job.RootElement, "started_at");
            if (Text(job.RootElement, "status") is not ("completed" or "success" or "failure" or "cancelled" or "skipped"))
                return new([], 0, url, "This job is still running. Its log is available when it finishes. This tab keeps refreshing.", true);
            if (logs.TryGetValue(key, out var cached)) return cached;
            var answer = await tea.ApiAsync(directory, target.Login.Name, $"{target.Api}/actions/jobs/{p.JobId}/logs", ct, timeout: TimeSpan.FromSeconds(60), allow: [404, 410]);
            if (!answer.Ok) return new([], 0, url, "Gitea has no log for this job. It may have expired.");
            var log = ParseLog(answer.Body, url, StepStarts(job.RootElement));
            if (logs.Count > 40) logs.Clear();
            logs[key] = log;
            return log;
        }
        catch (Exception error) when (IsExpected(error)) { return new([], 0, "", Describe(error)); }
    }

    /// <summary>A step as Gitea's job lists it: its number (from 0), name and start.</summary>
    public readonly record struct StepStart(int Number, string Name, string Started);

    private static List<StepStart> StepStarts(JsonElement job) =>
        job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array
            ? [.. steps.EnumerateArray().Select(step => new StepStart(Int(step, "number"), Text(step, "name"), Text(step, "started_at")))]
            : [];

    private sealed class StepBuilder(int number, string name, DateTimeOffset? started)
    {
        public int Number { get; } = number;
        public string Name { get; } = name;
        public DateTimeOffset? Started { get; } = started;
        public bool Error { get; set; }
        public List<ForgeLogLine> Lines { get; } = [];
    }

    /// <summary>
    /// Splits a job log into its steps and keeps it bounded. Gitea's runner writes <c>::group::</c> and <c>::endgroup::</c> (and GitHub's
    /// <c>##[group]</c> form when a step prints it), <c>::error::</c> for errors, and an ISO time per line. A line belongs to the last step that
    /// started at or before its time; the lines before the first step (the runner's set up) stay with the first.
    /// </summary>
    public static ForgeLog ParseLog(string text, string url, IReadOnlyList<StepStart>? starts = null)
    {
        var steps = (starts is { Count: > 0 } ? starts : [new StepStart(0, "", "")])
            .Select(s => new StepBuilder(s.Number, s.Name, DateTimeOffset.TryParse(s.Started, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year > 2000 ? t : null))
            .OrderBy(s => s.Started ?? DateTimeOffset.MinValue).ThenBy(s => s.Number).ToList();
        var current = steps[0];
        var inGroup = false;
        foreach (var raw in text.Replace(((char)0xFEFF).ToString(), "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var time = "";
            if (Stamp().Match(line) is { Success: true } stamp)
            {
                time = stamp.Groups[2].Value;
                line = line[stamp.Length..];
                if (steps.Count > 1 && DateTimeOffset.TryParse(stamp.Groups[1].Value + "T" + time + "Z", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                    current = steps.LastOrDefault(s => s.Started is { } started && started <= at) ?? steps[0];
            }
            if (line.StartsWith("::endgroup::", StringComparison.Ordinal) || line.StartsWith("##[endgroup]", StringComparison.Ordinal)) { inGroup = false; continue; }
            var header = false;
            foreach (var mark in new[] { "::group::", "##[group]" })
                if (line.StartsWith(mark, StringComparison.Ordinal)) { line = line[mark.Length..]; header = true; inGroup = true; }
            var error = false;
            foreach (var mark in new[] { "::error::", "##[error]" })
                if (line.StartsWith(mark, StringComparison.Ordinal)) { line = line[mark.Length..]; error = true; current.Error = true; }
            if (line.Length == 0 && time.Length == 0) continue;
            current.Lines.Add(new ForgeLogLine(time, line) { Header = header, Grouped = inGroup && !header, Error = error });
        }
        var cut = 0;
        var kept = steps.OrderBy(s => s.Number).Select(s => (Step: s, Lines: s.Lines, Cut: 0)).ToList();
        for (var i = 0; i < kept.Count; i++)
        {
            var lines = kept[i].Lines;
            if (lines.Count > LogStepLines) { var drop = lines.Count - LogStepLines; cut += drop; kept[i] = (kept[i].Step, lines.GetRange(drop, LogStepLines), drop); }
        }
        var total = kept.Sum(s => s.Lines.Count);
        for (var i = 0; total > LogTotalLines && i < kept.Count; i++)
        {
            var drop = Math.Min(kept[i].Lines.Count, total - LogTotalLines);
            kept[i] = (kept[i].Step, kept[i].Lines.GetRange(drop, kept[i].Lines.Count - drop), kept[i].Cut + drop);
            total -= drop; cut += drop;
        }
        return new([.. kept.Select(s => new ForgeLogStep(s.Step.Number, s.Step.Name, s.Lines, s.Step.Error, s.Cut))], cut, url);
    }

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d)T(\d\d:\d\d:\d\d)[.\d]*Z ?")]
    private static partial Regex Stamp();
}