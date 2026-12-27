using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>Posting comments and closing or reopening, and reading one job's log. Only a click in the UI reaches PostAsync.
/// Re-running a run is not offered: it needs the <c>repo</c> write scope, and a run id does not fit the number of <c>ForgePostParams</c>.</summary>
public sealed partial class GitHubBrowser
{
    private const int LogStepLines = 5000;
    private const int LogTotalLines = 20000;
    private readonly ConcurrentDictionary<string, ForgeLog> logs = new();

    public async Task<ForgePostResult> PostAsync(string directory, ForgePostParams p, CancellationToken ct)
    {
        var discussion = p.Kind == "discussions";
        ForgeEvent? posted = null;
        try
        {
            if (Offline) return new(false, "GitHub is switched off for this session.");
            var body = p.Body.Trim();
            if (p.Action == "comment" && body.Length == 0) return new(false, "Write a comment first.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            if (discussion)
            {
                using var found = await GraphQlAsync(directory, "query($owner: String!, $name: String!, $number: Int!) { repository(owner: $owner, name: $name) { discussion(number: $number) { id } } }", ct, ("owner", repo.Owner), ("name", repo.Name), ("number", p.Number));
                var id = Text(found.RootElement.GetProperty("data").GetProperty("repository").GetProperty("discussion"), "id");
                using var made = await GraphQlAsync(directory, "mutation($id: ID!, $body: String!) { addDiscussionComment(input: {discussionId: $id, body: $body}) { comment { databaseId createdAt body author { login avatarUrl(size: 48) } } } }", ct, ("id", id), ("body", body));
                var comment = made.RootElement.GetProperty("data").GetProperty("addDiscussionComment").GetProperty("comment");
                return new(true, null, new("comment", Author(comment), Text(comment, "createdAt"), Text(comment, "body"), "") { Id = comment.GetProperty("databaseId").GetInt64().ToString(CultureInfo.InvariantCulture), AvatarUrl = AvatarOf(comment, "author") });
            }
            var number = p.Number.ToString(CultureInfo.InvariantCulture);
            if (body.Length > 0)
            {
                var result = await run("gh", directory, ["api", $"repos/{repo.Slug}/issues/{number}/comments", "-f", "body=" + body], Query, GhEnvironment, ct);
                if (result.ExitCode != 0) return new(false, WriteProblem(result.Error, "repo"));
                using var json = JsonDocument.Parse(result.Output);
                var root = json.RootElement;
                posted = new("comment", root.TryGetProperty("user", out var user) ? Text(user, "login") : "", Text(root, "created_at"), Text(root, "body"), "") { Id = root.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture), AvatarUrl = AvatarOf(root, "user") };
            }
            if (p.Action is "close" or "reopen")
            {
                var state = p.Action == "close" ? "closed" : "open";
                var result = await run("gh", directory, ["api", "-X", "PATCH", $"repos/{repo.Slug}/issues/{number}", "-f", "state=" + state], Query, GhEnvironment, ct);
                if (result.ExitCode != 0) return new(false, (posted is null ? "" : "The comment was posted, but the state did not change. ") + WriteProblem(result.Error, "repo"), posted);
                return new(true, null, posted, state);
            }
            return new(true, null, posted);
        }
        catch (Exception error) when (IsExpected(error)) { return new(false, WriteProblem(error is IOException ? error.Message : Describe(error), discussion ? "write:discussion" : "repo"), posted); }
    }

    private static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Makes one issue (<c>gh api -X POST repos/{repo}/issues</c>, title and body as raw fields). Only a click on Create in the UI reaches this.
    /// On success the saved issue lists and any list request already in flight are dropped, so the next list read is live. A timeout is an
    /// unknown outcome: the answer says so, because the issue may exist.
    /// </summary>
    public async Task<ForgeCreateIssueResult> CreateIssueAsync(string directory, ForgeCreateIssueParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return new(false, "GitHub is switched off for this session.");
            var title = p.Title.Trim();
            if (title.Length == 0) return new(false, "Write a title first.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            if (repo.NewIssueBlocked is { } blocked) return new(false, blocked);
            // GitHub drops labels and assignees without a word unless the account has push access, so they are sent only when it has.
            var labels = repo.CanPush ? Clean(p.Labels) : [];
            var assignees = repo.CanPush ? Clean(p.Assignees) : [];
            var args = new List<string> { "api", "-X", "POST", $"repos/{repo.Slug}/issues", "-f", "title=" + title, "-f", "body=" + p.Body.TrimEnd() };
            foreach (var label in labels) { args.Add("-f"); args.Add("labels[]=" + label); }
            foreach (var login in assignees) { args.Add("-f"); args.Add("assignees[]=" + login); }
            var result = await run("gh", directory, args, CreateTimeout, GhEnvironment, ct);
            if (result.ExitCode != 0) return new(false, WriteProblem(result.Error, "repo"));
            // gh answered with success: the issue exists, whatever is made of the answer below.
            await ForgetIssueListsAsync(directory, p.Remote);
            try
            {
                using var json = JsonDocument.Parse(result.Output);
                var root = json.RootElement;
                var applied = root.TryGetProperty("labels", out var made) && made.ValueKind == JsonValueKind.Array ? made.EnumerateArray().Select(l => new ForgeLabel(Text(l, "name"), Text(l, "color"))).ToList() : [];
                var people = root.TryGetProperty("assignees", out var who) && who.ValueKind == JsonValueKind.Array ? who.EnumerateArray().Select(a => new ForgePerson(Text(a, "login"), Text(a, "avatar_url"))).ToList() : [];
                var item = new ForgeItem(root.GetProperty("number").GetInt32(), Text(root, "title"), "open", false, root.TryGetProperty("user", out var user) ? Text(user, "login") : "", applied, 0,
                    Text(root, "created_at"), Text(root, "updated_at"), null, Text(root, "html_url"), "none", "none")
                { AuthorPerson = Person(root, "user"), Assignees = people };
                return new(true, null, item) { Note = NotApplied(p, labels, assignees, applied, people) };
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return new(true, "The issue was created, but GitHub's answer could not be read. Open the Issues list to find it.");
            }
        }
        catch (TimeoutException) { return new(false, "GitHub did not answer in time. The issue may have been created. Check the Issues list before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, WriteProblem(error is IOException ? error.Message : Describe(error), "repo")); }
    }

    private static IReadOnlyList<string> Clean(IReadOnlyList<string>? names) => [.. (names ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Says what the user chose and the issue does not have: choices the host did not send (no push access) and ones GitHub dropped.</summary>
    private static string? NotApplied(ForgeCreateIssueParams p, IReadOnlyList<string> sentLabels, IReadOnlyList<string> sentAssignees, IReadOnlyList<ForgeLabel> labels, IReadOnlyList<ForgePerson> people)
    {
        var wantedLabels = Clean(p.Labels); var wantedPeople = Clean(p.Assignees);
        var missingLabels = wantedLabels.Where(w => !labels.Any(l => string.Equals(l.Name, w, StringComparison.OrdinalIgnoreCase))).ToList();
        var missingPeople = wantedPeople.Where(w => !people.Any(a => string.Equals(a.Login, w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missingLabels.Count == 0 && missingPeople.Count == 0) return null;
        var parts = new List<string>();
        if (missingLabels.Count > 0) parts.Add((missingLabels.Count == 1 ? "label " : "labels ") + string.Join(", ", missingLabels));
        if (missingPeople.Count > 0) parts.Add((missingPeople.Count == 1 ? "assignee " : "assignees ") + string.Join(", ", missingPeople));
        var sent = sentLabels.Count + sentAssignees.Count > 0;
        return "Not applied: " + string.Join(" and ", parts) + ". " + (sent ? "GitHub dropped them." : "Your account needs write access to set them.") + " Set them on GitHub.";
    }

    /// <summary>People GitHub lists as assignable here (the first 100), for the New issue form.</summary>
    public async Task<ForgeAssignees> AssigneesAsync(string directory, ForgeAssigneesParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return new([], "GitHub is switched off for this session.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            var result = await run("gh", directory, ["api", $"repos/{repo.Slug}/assignees?per_page=100"], Query, GhEnvironment, ct);
            if (result.ExitCode != 0) return new([], Trim(result.Error, "gh could not list the people who can be assigned."));
            using var json = JsonDocument.Parse(result.Output);
            return new([.. json.RootElement.EnumerateArray().Select(e => new ForgePerson(Text(e, "login"), Text(e, "avatar_url"))).Where(p => p.Login.Length > 0)]);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], Describe(error)); }
    }

    /// <summary>Drops the saved copies of this repository's issue lists and the list requests still running, so the next read goes to GitHub.</summary>
    private async Task ForgetIssueListsAsync(string directory, string remote)
    {
        try
        {
            await answers.ForgetAsync(cache is null ? null : await ScopeAsync(directory, remote, CancellationToken.None), "list:issues");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string WriteProblem(string error, string scope)
    {
        var text = GitHubAccess.Plain(error, "gh could not post.");
        if (GitHubAccess.ScopeOf(text) is not null) return text;
        return text.Contains("scope", StringComparison.OrdinalIgnoreCase) || text.Contains("403", StringComparison.Ordinal) || text.Contains("not accessible", StringComparison.OrdinalIgnoreCase)
            ? text.TrimEnd('.') + ". " + GitHubAccess.Lacks(scope)
            : text;
    }

    public async Task<ForgeLog> LogAsync(string directory, ForgeLogParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return new([], 0, "", "GitHub is switched off for this session.");
            if (!long.TryParse(p.JobId, CultureInfo.InvariantCulture, out var id)) return new([], 0, "", "Not a job id: " + p.JobId);
            if (logs.TryGetValue(p.JobId, out var cached)) return cached;
            var repo = await RepoAsync(directory, p.Remote, ct);
            using var job = await RestAsync(directory, $"repos/{repo.Slug}/actions/jobs/{id}", ct);
            var url = Text(job.RootElement, "html_url");
            if (Text(job.RootElement, "status") != "completed") return new([], 0, url, "This job is still running. Its log is available when it finishes. This tab keeps refreshing.", true);
            var result = await run("gh", directory, ["api", $"repos/{repo.Slug}/actions/jobs/{id}/logs"], TimeSpan.FromSeconds(60), GhEnvironment, ct);
            if (result.ExitCode != 0) return new([], 0, url, Trim(result.Error, "gh could not read the log. It may have expired."));
            var log = ParseLog(result.Output, url, StepStarts(job.RootElement));
            if (logs.Count > 40) logs.Clear();
            logs[p.JobId] = log;
            return log;
        }
        catch (Exception error) when (IsExpected(error)) { return new([], 0, "", Describe(error)); }
    }

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d)T(\d\d:\d\d:\d\d)[.\d]*Z ?")]
    private static partial Regex Stamp();

    /// <summary>A step as the jobs API lists it: its number, name and start (second precision, ISO).</summary>
    public readonly record struct StepStart(int Number, string Name, string Started);

    private sealed class StepBuilder(int number, string name, DateTimeOffset? started)
    {
        public int Number { get; } = number;
        public string Name { get; } = name;
        public DateTimeOffset? Started { get; } = started;
        public bool Error { get; set; }
        public List<ForgeLogLine> Lines { get; } = [];
    }

    private static List<StepStart> StepStarts(JsonElement job)
    {
        var list = new List<StepStart>();
        if (job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            foreach (var step in steps.EnumerateArray()) list.Add(new(step.GetProperty("number").GetInt32(), Text(step, "name"), Text(step, "started_at")));
        return list;
    }

    /// <summary>
    /// Splits a job log into its steps and keeps it bounded. A line belongs to the last step that started at or before the line's time
    /// (steps carry second precision, the log finer); lines with no time stay with the step before. Colour codes stay in the text.
    /// </summary>
    public static ForgeLog ParseLog(string text, string url, IReadOnlyList<StepStart>? starts = null)
    {
        var steps = (starts is { Count: > 0 } ? starts : [new StepStart(0, "", "")])
            .Select(s => new StepBuilder(s.Number, s.Name, DateTimeOffset.TryParse(s.Started, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null))
            .OrderBy(s => s.Started ?? DateTimeOffset.MinValue).ThenBy(s => s.Number).ToList();
        var current = steps[0];
        var inGroup = false;
        foreach (var raw in text.Replace(((char)0xFEFF).ToString(), "").Split('\n'))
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
            if (line.StartsWith("##[endgroup]", StringComparison.Ordinal)) { inGroup = false; continue; }
            var header = line.StartsWith("##[group]", StringComparison.Ordinal);
            if (header) { line = line["##[group]".Length..]; inGroup = true; }
            var error = line.StartsWith("##[error]", StringComparison.Ordinal);
            if (error) { line = line["##[error]".Length..]; current.Error = true; }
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
}