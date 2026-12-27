using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>Actions, Discussions, Releases, Deployments and Packages: generic rows and cards, read through gh.</summary>
public sealed partial class GitHubBrowser
{
    private static readonly string[] Events = ["push", "pull_request", "schedule", "workflow_dispatch", "release", "workflow_run"];
    private static readonly string[] Statuses = ["queued", "in_progress", "completed", "success", "failure", "cancelled", "skipped"];
    private static readonly string[] PackageTypes = ["container", "npm", "maven", "nuget", "rubygems"];

    private async Task<ForgeView> FetchViewAsync(string directory, ForgeViewParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return Problem("GitHub is switched off for this session.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            var filters = p.Filters.Where(f => f.Value.Length > 0).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.Last().Value);
            var limit = Math.Clamp(p.Limit, 1, 100);
            var view = (p.Kind, p.Id.Length > 0) switch
            {
                ("runs", false) => await RunsAsync(directory, repo, filters, limit, Math.Max(1, p.Page), ct),
                ("runs", true) => await RunAsync(directory, repo, p.Id, ct),
                ("discussions", false) => await DiscussionsAsync(directory, repo, filters, limit, ct),
                ("discussions", true) => await DiscussionAsync(directory, repo, p.Id, ct),
                ("releases", _) => await ReleasesAsync(directory, repo, limit, ct),
                ("deployments", _) => await DeploymentsAsync(directory, repo, limit, ct),
                ("packages", _) => await PackagesAsync(directory, repo, filters, ct),
                _ => Problem("Unknown view: " + p.Kind)
            };
            if (view.Problem is not null) return view;
            var key = $"view|{repo.Slug}|{p.Kind}|{p.Id}|{string.Join(',', filters.OrderBy(f => f.Key).Select(f => f.Key + "=" + f.Value))}|{limit}|{p.Page}";
            var revision = Revise(key, JsonSerializer.Serialize(view, ForgeJson.Default.ForgeView));
            return p.Revision == revision ? view with { Unchanged = true, Revision = revision, Rows = [], Cards = [], Runs = [], Groups = [] } : view with { Revision = revision };
        }
        catch (Exception error) when (IsExpected(error)) { return Problem(Describe(error)); }
    }

    private static ForgeView Problem(string message) => new(false, "", "", "", "none", [], [], [], false, "", message);

    private async Task<JsonDocument> RestAsync(string directory, string path, CancellationToken ct)
    {
        var result = await run("gh", directory, ["api", path], Query, GhEnvironment, ct);
        if (result.ExitCode != 0) throw new IOException(Trim(result.Error, "gh could not read GitHub."));
        return JsonDocument.Parse(result.Output);
    }

    private static string Enc(string value) => Uri.EscapeDataString(value);

    private static IReadOnlyList<string> Distinct(IEnumerable<string> values, string current) =>
        [.. values.Append(current).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string Duration(string from, string to)
    {
        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, out var start) || !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, out var end) || end < start) return "";
        var span = end - start;
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m {span.Seconds}s" : span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{span.Seconds}s";
    }

    private static string RunState(JsonElement run) => Text(run, "status") switch
    {
        "completed" => Text(run, "conclusion") switch { "success" => "success", "cancelled" => "cancelled", "skipped" or "neutral" => "skipped", _ => "failure" },
        "queued" or "waiting" or "requested" or "pending" => "queued",
        _ => "running"
    };

    private static string Describe(string eventName, string actor, JsonElement run) => eventName switch
    {
        "schedule" => "Scheduled",
        "pull_request" or "pull_request_target" => "Pull request " + PullNumber(run) + "by " + actor,
        "workflow_dispatch" => "Manually run by " + actor,
        "push" => "Commit " + Short(Text(run, "head_sha")) + "pushed by " + actor,
        _ => eventName.Replace('_', ' ') + " by " + actor
    };

    private static string PullNumber(JsonElement run) =>
        run.TryGetProperty("pull_requests", out var pulls) && pulls.ValueKind == JsonValueKind.Array && pulls.GetArrayLength() > 0 ? "#" + pulls[0].GetProperty("number").GetInt32() + " " : "";

    private static string Count(int n, string noun) => n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");

    private static string Short(string sha) => sha.Length >= 7 ? sha[..7] + " " : "";

    private static readonly string[] RunQualifiers = ["branch", "event", "actor", "status", "created", "head_sha"];

    private async Task<IReadOnlyList<ForgeRunGroup>> WorkflowsAsync(string directory, RepoFacts repo, CancellationToken ct)
    {
        try
        {
            using var json = await RestAsync(directory, $"repos/{repo.Slug}/actions/workflows?per_page=100", ct);
            return [.. json.RootElement.GetProperty("workflows").EnumerateArray()
                .Select(w => new ForgeRunGroup(w.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture), Text(w, "name"), Text(w, "path"), Text(w, "state")))
                .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception error) when (IsExpected(error)) { return []; }
    }

    /// <summary>
    /// The runs API filters by branch, event, actor, status, created and head_sha only; it has no title or free-text search, so the "q" filter
    /// is matched here against the title, workflow, branch and actor of the page that came back.
    /// </summary>
    private async Task<ForgeView> RunsAsync(string directory, RepoFacts repo, Dictionary<string, string> filters, int limit, int page, CancellationToken ct)
    {
        var wanted = filters.GetValueOrDefault("group", "");
        // The Workflow filter holds a name, which the API does not take, so every page looks up its id.
        var workflows = page == 1 || wanted.Any(c => !char.IsAsciiDigit(c)) ? await WorkflowsAsync(directory, repo, ct) : [];
        var workflow = wanted.Length == 0 ? null : workflows.FirstOrDefault(w => w.Id == wanted || w.Name == wanted || w.Path == wanted);
        var scope = workflow is not null ? workflow.Id : wanted;
        var path = new StringBuilder(scope.Length > 0 ? $"repos/{repo.Slug}/actions/workflows/{Enc(scope)}/runs?" : $"repos/{repo.Slug}/actions/runs?").Append("per_page=").Append(limit).Append("&page=").Append(page);
        foreach (var (key, value) in filters)
            if (RunQualifiers.Contains(key)) path.Append('&').Append(key).Append('=').Append(Enc(value));
        using var json = await RestAsync(directory, path.ToString(), ct);
        var root = json.RootElement;
        var runs = root.GetProperty("workflow_runs").EnumerateArray().ToList();
        var text = filters.GetValueOrDefault("q", "");
        var items = runs.Select(run =>
        {
            var actor = run.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.Object ? Text(a, "login") : "";
            var started = Text(run, "run_started_at") is { Length: > 0 } s ? s : Text(run, "created_at");
            var state = RunState(run);
            var file = Text(run, "path");
            return new ForgeRun(run.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture), Text(run, "display_title"), state, Text(run, "name"),
                run.TryGetProperty("workflow_id", out var wid) && wid.ValueKind == JsonValueKind.Number ? wid.GetInt64().ToString(CultureInfo.InvariantCulture) : "", file,
                run.GetProperty("run_number").GetInt32(), Text(run, "event"), actor, Text(run, "head_sha"), Text(run, "head_branch"), started,
                state is "success" or "failure" or "cancelled" or "skipped" ? Duration(started, Text(run, "updated_at")) : "", Text(run, "html_url"))
            {
                Trigger = Text(run, "event") switch { "schedule" => "schedule", "workflow_dispatch" => "manual", "push" => "push", "pull_request" or "pull_request_target" => "change", _ => "" },
                ActorUrl = actor.Length > 0 ? "https://github.com/" + Uri.EscapeDataString(actor) : "",
                CommitUrl = Text(run, "head_sha") is { Length: > 0 } sha && repo.Url.Length > 0 ? repo.Url + "/commit/" + sha : "",
                FileUrl = file.Split('@')[0] is { Length: > 0 } source && !source.StartsWith("dynamic/", StringComparison.Ordinal) && repo.Url.Length > 0 ? repo.Url + "/blob/HEAD/" + source : "",
            };
        }).Where(r => text.Length == 0 || new[] { r.Title, r.Group, r.Branch, r.Actor }.Any(v => v.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
        var total = root.GetProperty("total_count").GetInt32();
        IReadOnlyList<ForgeFilter> chips =
        [
            new("group", "Workflow", [.. workflows.Select(w => w.Name)], workflow?.Name ?? ""),
            new("event", "Event", Events, filters.GetValueOrDefault("event", "")),
            new("status", "Status", Statuses, filters.GetValueOrDefault("status", "")),
            new("branch", "Branch", Distinct(runs.Select(r => Text(r, "head_branch")), filters.GetValueOrDefault("branch", "")), filters.GetValueOrDefault("branch", "")),
            new("actor", "Actor", Distinct(runs.Select(r => r.TryGetProperty("actor", out var a) ? Text(a, "login") : ""), filters.GetValueOrDefault("actor", "")), filters.GetValueOrDefault("actor", ""))
            {
                People = [.. runs.Select(r => Person(r, "actor")).OfType<ForgePerson>().DistinctBy(p => p.Login)]
            }
        ];
        return new(false, "", workflow?.Name ?? "All workflows", workflow is null ? "Showing runs from all workflows" : "Showing runs from " + workflow.Name, "none", [], [], chips, page * limit < total, total.ToString("N0", CultureInfo.InvariantCulture) + (total == 1 ? " workflow run" : " workflow runs"))
        {
            Runs = items,
            Groups = workflows,
            RepoUrl = repo.Url,
            Links = repo.Url.Length == 0 ? [] : [new("Caches", repo.Url + "/actions/caches"), new("Runners", repo.Url + "/actions/runners"), new("Usage metrics", repo.Url + "/actions/metrics/usage")],
            NewGroupUrl = repo.Url.Length == 0 ? "" : repo.Url + "/actions/new",
            Total = total
        };
    }

    private async Task<ForgeView> RunAsync(string directory, RepoFacts repo, string id, CancellationToken ct)
    {
        if (!long.TryParse(id, CultureInfo.InvariantCulture, out var number)) return Problem("Not a run id: " + id);
        using var run = await RestAsync(directory, $"repos/{repo.Slug}/actions/runs/{number}", ct);
        using var jobs = await RestAsync(directory, $"repos/{repo.Slug}/actions/runs/{number}/jobs?per_page=100", ct);
        var r = run.RootElement;
        var actor = r.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.Object ? Text(a, "login") : "";
        var rows = new List<ForgeRow>();
        foreach (var job in jobs.RootElement.GetProperty("jobs").EnumerateArray())
        {
            rows.Add(new(job.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture), Text(job, "name"), RunState(job), "", [], Duration(Text(job, "started_at"), Text(job, "completed_at")), Text(job, "html_url"), Text(job, "started_at")));
            if (job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
                foreach (var step in steps.EnumerateArray())
                    rows.Add(new(job.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture) + "/" + step.GetProperty("number").GetInt32(), Text(step, "name"), RunState(step), "", [], Duration(Text(step, "started_at"), Text(step, "completed_at")), "", Text(step, "started_at"), 1));
        }
        var state = RunState(r);
        var branch = Text(r, "head_branch");
        return new(false, "", Text(r, "display_title") + " #" + r.GetProperty("run_number").GetInt32(), $"{Text(r, "name")} · {Describe(Text(r, "event"), actor, r).Trim()}" + (branch.Length > 0 ? " on " + branch : ""),
            state, rows, [], [], false, Text(r, "html_url"))
        { Actor = Person(r, "actor"), Triggered = Text(r, "created_at") };
    }

    private async Task<ForgeView> DiscussionsAsync(string directory, RepoFacts repo, Dictionary<string, string> filters, int limit, CancellationToken ct)
    {
        if (!repo.Discussions) return Problem("Discussions are not turned on for this repository.");
        using var categories = await GraphQlAsync(directory, "query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) { discussionCategories(first: 25) { nodes { id name emoji } } } }", ct, ("owner", repo.Owner), ("name", repo.Name));
        var found = categories.RootElement.GetProperty("data").GetProperty("repository").GetProperty("discussionCategories").GetProperty("nodes").EnumerateArray().Select(n => (Id: Text(n, "id"), Name: Text(n, "name"))).ToList();
        var wanted = filters.GetValueOrDefault("category", "");
        var categoryId = found.FirstOrDefault(c => c.Name == wanted).Id;
        var variables = new List<(string, object)> { ("owner", repo.Owner), ("name", repo.Name), ("first", limit) };
        if (!string.IsNullOrEmpty(categoryId)) variables.Add(("category", categoryId));
        using var json = await GraphQlAsync(directory, "query($owner: String!, $name: String!, $first: Int!, $category: ID) { repository(owner: $owner, name: $name) { discussions(first: $first, categoryId: $category, orderBy: {field: CREATED_AT, direction: DESC}) { totalCount pageInfo { hasNextPage } nodes { number title url createdAt author { login avatarUrl(size: 48) } category { name emoji } comments { totalCount } answer { id } closed upvoteCount } } } }", ct, [.. variables]);
        var list = json.RootElement.GetProperty("data").GetProperty("repository").GetProperty("discussions");
        var rows = list.GetProperty("nodes").EnumerateArray().Select(n => new ForgeRow(n.GetProperty("number").GetInt32().ToString(CultureInfo.InvariantCulture), Text(n, "title"),
            n.TryGetProperty("answer", out var answer) && answer.ValueKind == JsonValueKind.Object ? "answered" : Bool(n, "closed") ? "closed" : "open",
            $"#{n.GetProperty("number").GetInt32()} opened by {Author(n)} in {Text(n.GetProperty("category"), "emoji")} {Text(n.GetProperty("category"), "name")}".Replace("  ", " "),
            [], Count(n.GetProperty("comments").GetProperty("totalCount").GetInt32(), "comment") + " · " + Count(n.GetProperty("upvoteCount").GetInt32(), "upvote"), Text(n, "url"), Text(n, "createdAt"))
        { Person = Person(n, "author") }).ToList();
        ForgeFilter[] chips = [new("category", "Category", [.. found.Select(c => c.Name)], wanted)];
        return new(false, "", "Discussions", "", "none", rows, [], chips, list.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean(), Count(list.GetProperty("totalCount").GetInt32(), "discussion"));
    }

    private async Task<ForgeView> DiscussionAsync(string directory, RepoFacts repo, string id, CancellationToken ct)
    {
        if (!int.TryParse(id, CultureInfo.InvariantCulture, out var number)) return Problem("Not a discussion number: " + id);
        using var json = await GraphQlAsync(directory, "query($owner: String!, $name: String!, $number: Int!) { viewer { login avatarUrl(size: 48) } repository(owner: $owner, name: $name) { discussion(number: $number) { number title body url createdAt author { login avatarUrl(size: 48) } category { name emoji } closed answer { id } "
            + "comments(first: 50) { nodes { id databaseId author { login avatarUrl(size: 48) } createdAt body replies(first: 30) { nodes { author { login avatarUrl(size: 48) } createdAt body } } } } } } }", ct, ("owner", repo.Owner), ("name", repo.Name), ("number", number));
        var d = json.RootElement.GetProperty("data").GetProperty("repository").GetProperty("discussion");
        if (d.ValueKind != JsonValueKind.Object) return Problem("That discussion does not exist.");
        var answerId = d.TryGetProperty("answer", out var answer) && answer.ValueKind == JsonValueKind.Object ? Text(answer, "id") : "";
        var cards = new List<ForgeCard> { new("", Author(d), Text(d, "createdAt"), "", Text(d, "body")) { AvatarUrl = AvatarOf(d, "author") } };
        foreach (var comment in d.GetProperty("comments").GetProperty("nodes").EnumerateArray())
        {
            cards.Add(new("", Author(comment), Text(comment, "createdAt"), "", Text(comment, "body"), Text(comment, "id") == answerId ? "Answer" : "") { Id = comment.TryGetProperty("databaseId", out var dbid) && dbid.ValueKind == JsonValueKind.Number ? dbid.GetInt64().ToString(CultureInfo.InvariantCulture) : "", AvatarUrl = AvatarOf(comment, "author") });
            foreach (var reply in comment.GetProperty("replies").GetProperty("nodes").EnumerateArray()) cards.Add(new("", Author(reply), Text(reply, "createdAt"), "replied", Text(reply, "body")) { AvatarUrl = AvatarOf(reply, "author") });
        }
        return new(false, "", Text(d, "title") + " #" + number, $"{Author(d)} started this discussion in {Text(d.GetProperty("category"), "emoji")} {Text(d.GetProperty("category"), "name")}", answerId.Length > 0 ? "answered" : Bool(d, "closed") ? "closed" : "open", [], cards, [], false, Text(d, "url"))
        { Viewer = Person(json.RootElement.GetProperty("data"), "viewer") };
    }

    private async Task<ForgeView> ReleasesAsync(string directory, RepoFacts repo, int limit, CancellationToken ct)
    {
        using var json = await RestAsync(directory, $"repos/{repo.Slug}/releases?per_page={limit}", ct);
        var items = json.RootElement.EnumerateArray().ToList();
        var cards = items.Select((r, index) =>
        {
            var body = new StringBuilder(Text(r, "body"));
            if (r.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array && assets.GetArrayLength() > 0)
            {
                body.Append("\n\n**Assets** ").Append(assets.GetArrayLength()).Append('\n');
                foreach (var asset in assets.EnumerateArray()) body.Append("\n- ").Append(Text(asset, "name")).Append(" (").Append(Size(asset.GetProperty("size").GetInt64())).Append(')');
            }
            var tag = Text(r, "tag_name");
            var name = Text(r, "name") is { Length: > 0 } n ? n : tag;
            var badge = Bool(r, "draft") ? "Draft" : Bool(r, "prerelease") ? "Pre-release" : r.Equals(items.FirstOrDefault(i => !Bool(i, "draft") && !Bool(i, "prerelease"))) ? "Latest" : "";
            return new ForgeCard(name, r.TryGetProperty("author", out var a) ? Text(a, "login") : "", Text(r, "published_at") is { Length: > 0 } p ? p : Text(r, "created_at"), "released this · " + tag, body.ToString(), badge, Text(r, "html_url")) { AvatarUrl = AvatarOf(r, "author") };
        }).ToList();
        return new(false, "", "Releases", "", "none", [], cards, [], items.Count >= limit, items.Count + " releases");
    }

    private static string Size(long bytes) => bytes >= 1 << 20 ? (bytes / (double)(1 << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB" : (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";

    private async Task<ForgeView> DeploymentsAsync(string directory, RepoFacts repo, int limit, CancellationToken ct)
    {
        using var json = await GraphQlAsync(directory, "query($owner: String!, $name: String!, $first: Int!) { repository(owner: $owner, name: $name) { deployments(first: $first, orderBy: {field: CREATED_AT, direction: DESC}) { totalCount pageInfo { hasNextPage } nodes { id environment ref { name } commit { abbreviatedOid } creator { login avatarUrl(size: 48) } createdAt latestStatus { state } } } } }", ct, ("owner", repo.Owner), ("name", repo.Name), ("first", limit));
        var list = json.RootElement.GetProperty("data").GetProperty("repository").GetProperty("deployments");
        var rows = list.GetProperty("nodes").EnumerateArray().Select(n =>
        {
            var status = n.TryGetProperty("latestStatus", out var s) && s.ValueKind == JsonValueKind.Object ? Text(s, "state") : "";
            var state = status switch { "SUCCESS" or "ACTIVE" => "success", "FAILURE" or "ERROR" => "failure", "INACTIVE" => "skipped", "IN_PROGRESS" => "running", "QUEUED" or "PENDING" or "WAITING" => "queued", _ => "none" };
            var branch = n.TryGetProperty("ref", out var rf) && rf.ValueKind == JsonValueKind.Object ? Text(rf, "name") : "";
            var sha = n.TryGetProperty("commit", out var cm) && cm.ValueKind == JsonValueKind.Object ? Text(cm, "abbreviatedOid") : "";
            return new ForgeRow(Text(n, "id"), Text(n, "environment"), state, $"{(n.TryGetProperty("creator", out var cr) ? Text(cr, "login") : "")} deployed {sha}", branch.Length > 0 ? [new(branch, "")] : [], status.Length > 0 ? status.ToLowerInvariant().Replace('_', ' ') : "no status", "", Text(n, "createdAt"))
            { Person = Person(n, "creator") };
        }).ToList();
        return new(false, "", "Deployments", "", "none", rows, [], [], list.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean(), list.GetProperty("totalCount").GetInt32() + " deployments");
    }

    private async Task<ForgeView> PackagesAsync(string directory, RepoFacts repo, Dictionary<string, string> filters, CancellationToken ct)
    {
        var type = filters.GetValueOrDefault("type", "container");
        JsonDocument? json = null;
        foreach (var owner in new[] { "orgs", "users" })
        {
            try { json = await RestAsync(directory, $"{owner}/{repo.Owner}/packages?package_type={Enc(type)}&per_page=100", ct); break; }
            catch (IOException error) when (GitHubAccess.ScopeOf(error.Message) is not null || error.Message.Contains("read:packages", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("scope", StringComparison.OrdinalIgnoreCase))
            {
                return Problem(GitHubAccess.Lacks("read:packages"));
            }
            catch (IOException) when (owner == "orgs") { }
        }
        if (json is null) return Problem("GitHub did not list packages for " + repo.Owner + ".");
        using (json)
        {
            var rows = json.RootElement.EnumerateArray()
                .Where(p => p.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object && string.Equals(Text(r, "full_name"), repo.Slug, StringComparison.OrdinalIgnoreCase))
                .Select(p => new ForgeRow(Text(p, "name"), Text(p, "name"), "none", Text(p, "visibility"), [new(type, "")], p.TryGetProperty("version_count", out var v) ? Count(v.GetInt32(), "version") : "", Text(p, "html_url"), Text(p, "updated_at"))).ToList();
            return new(false, "", "Packages", "Packages of this repository, by type", "none", rows, [], [new("type", "Type", PackageTypes, type)], false, Count(rows.Count, "package"));
        }
    }
}