using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// The Forge methods for Gitea and Forgejo, all through <c>tea api</c> (Gitea's REST API, <c>/api/v1</c>): lists and conversations here, views,
/// logs and writes in the partial files. Each method takes a workspace's folder and a remote; the remote's URL is matched to a tea login
/// (<see cref="GiteaRemotes"/>) and every call names that login. It keeps a revision (a hash of the last answer) per view so a poll that finds
/// nothing new answers <c>Unchanged</c>, and the saved copy of answers goes through the shared <see cref="ForgeAnswers"/>.
/// The mapping was checked against Gitea 28.4 (its swagger and a live server) and Forgejo 11.0.7.
/// </summary>
public sealed partial class GiteaBrowser(ToolRunner run, GiteaRemotes remotes, ForgeCache? cache = null, ForgeAvatarStore? avatars = null)
{
    private readonly Tea tea = new(run);
    private readonly ForgeAnswers answers = new(cache);
    private static readonly TimeSpan TargetTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FactsTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ViewerTtl = TimeSpan.FromMinutes(10);
    private const int TimelinePage = 50;
    private const int TimelinePages = 10;

    private readonly ConcurrentDictionary<string, string> revisions = new();
    private readonly ConcurrentDictionary<string, (TeaTarget Target, long At)> targets = new();
    private readonly ConcurrentDictionary<string, (RepoFacts Facts, long At)> facts = new();
    private readonly ConcurrentDictionary<string, (ForgePerson? Viewer, long At)> viewers = new();

    /// <summary>What a list, the New issue form and the merge box need to know about a repository, read once every two minutes.</summary>
    internal sealed record RepoFacts(string Url, string DefaultBranch, bool Issues, bool Pulls, bool Actions, bool Releases, bool Archived, bool CanPush,
        IReadOnlyList<string> MergeStyles, string DefaultMergeStyle, bool DeleteBranchDefault, IReadOnlyList<(long Id, ForgeLabel Label)> Labels,
        IReadOnlyList<string> Milestones, IReadOnlyList<ForgePerson> Assignees);

    /// <summary>How many views the host remembers a revision for.</summary>
    public int CachedRevisions => revisions.Count;

    public Task<ForgeList> ListAsync(string directory, ForgeListParams p, CancellationToken ct) =>
        answers.ListAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchListAsync(directory, q, token), ct);

    public Task<ForgeDetail> DetailAsync(string directory, ForgeDetailParams p, CancellationToken ct) =>
        answers.DetailAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchDetailAsync(directory, q, token), ct);

    public Task<ForgeView> ViewAsync(string directory, ForgeViewParams p, CancellationToken ct) =>
        answers.ViewAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchViewAsync(directory, q, token), ct);

    /// <summary>Bytes the local copy takes on disk.</summary>
    public async Task<long> CacheSizeAsync() => (cache is null ? 0 : await cache.SizeAsync()) + (avatars is null ? 0 : await avatars.SizeAsync());

    /// <summary>Deletes the local copy; returns the bytes freed.</summary>
    public async Task<long> ClearCacheAsync() => (cache is null ? 0 : await cache.ClearAsync()) + (avatars is null ? 0 : await avatars.ClearAsync());

    /// <summary>One avatar image, from a login's server or Gravatar only.</summary>
    public Task<byte[]?> AvatarAsync(string url, CancellationToken ct) => avatars is null ? Task.FromResult<byte[]?>(null) : avatars.GetAsync(url, ct);

    /// <summary>The login and repository a saved answer belongs to; null when the remote is not known (then nothing is saved).</summary>
    private async Task<ForgeScope?> ScopeAsync(string directory, string remote, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, remote, ct);
            return new ForgeScope(target.Login.Name + "@" + target.WebRoot, target.Slug.ToLowerInvariant());
        }
        catch (Exception error) when (IsExpected(error)) { return null; }
    }

    /// <summary>The tea login and repository of a workspace's remote (origin when empty), matched by <see cref="GiteaRemotes"/>.</summary>
    internal async Task<TeaTarget> TargetAsync(string directory, string remote, CancellationToken ct)
    {
        var name = RemoteName(remote) ?? throw new TeaException("Not a remote name: " + remote);
        var key = directory + "\0" + name;
        if (targets.TryGetValue(key, out var known) && Environment.TickCount64 - known.At < TargetTtl.TotalMilliseconds) return known.Target;
        await remotes.RefreshAsync(ct);
        // The address it fetches from decides, else the first of ours it pushes to (a second URL or a pushurl).
        TeaTarget? target = null;
        var host = "";
        foreach (var args in new[] { new[] { "remote", "get-url", name }, ["remote", "get-url", "--push", "--all", name] })
        {
            RepoHostToolResult result;
            try { result = await run("git", directory, args, TimeSpan.FromSeconds(5), null, ct); }
            catch (Win32Exception) { throw new TeaException("git was not found on PATH."); }
            if (result.ExitCode != 0) throw new TeaException("This folder has no git remote named " + name + ".");
            var urls = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await remotes.ResolveAliasesAsync(directory, urls, ct);
            target = urls.Select(remotes.Match).FirstOrDefault(found => found is not null);
            if (target is not null) break;
            // The server to name when none matches: one that could be ours before one that runs something else.
            if (host.Length == 0 || GiteaRemotes.IsOther(host)) host = urls.Select(url => GiteaRemotes.Parse(url)?.Host ?? "").FirstOrDefault(name => name.Length > 0 && !GiteaRemotes.IsOther(name)) ?? (host.Length > 0 ? host : GiteaRemotes.Parse(urls.FirstOrDefault() ?? "")?.Host ?? "");
        }
        if (target is null) throw new TeaException(remotes.Problem ?? (remotes.Logins.Count == 0
            ? Tea.NoLogin
            : Tea.NoLoginFor + (host.Length > 0 ? host : "the server of the remote " + name) + "."));
        targets[key] = (target, Environment.TickCount64);
        return target;
    }

    /// <summary>Drops what is remembered of a workspace's remotes that were renamed, removed or pointed at another repository, so open tabs follow at once.</summary>
    internal void RemotesListed(string directory, IReadOnlyList<ForgeRemote> listed)
    {
        foreach (var (key, known) in targets)
            if (key.StartsWith(directory + "\0", StringComparison.Ordinal)
                && !listed.Any(remote => key == directory + "\0" + remote.Name && remote.Repo == known.Target.Slug && remote.WebRoot == known.Target.WebRoot))
                targets.TryRemove(key, out _);
    }

    /// <summary>The remote's name as git takes it, origin for an empty one; null for a name that could read as an option or a path trick.</summary>
    internal static string? RemoteName(string remote) =>
        remote.Length == 0 ? "origin" : RemoteNameRule().IsMatch(remote) && !remote.StartsWith('-') && !remote.Contains("..", StringComparison.Ordinal) ? remote : null;

    internal Task<TeaAnswer> ApiAsync(string directory, TeaTarget target, string path, CancellationToken ct, params int[] allow) =>
        tea.ApiAsync(directory, target.Login.Name, path, ct, allow: allow);

    internal Task<TeaAnswer> WriteAsync(string directory, TeaTarget target, string method, string path, string json, CancellationToken ct, params int[] allow) =>
        tea.ApiAsync(directory, target.Login.Name, path, ct, method, json, Tea.Write, allow);

    internal async Task<RepoFacts> FactsAsync(string directory, TeaTarget target, CancellationToken ct, bool fresh = false)
    {
        var key = target.Login.Name + "\0" + target.WebRoot + "\0" + target.Slug;
        if (!fresh && facts.TryGetValue(key, out var known) && Environment.TickCount64 - known.At < FactsTtl.TotalMilliseconds) return known.Facts;
        var repo = await ApiAsync(directory, target, target.Api, ct);
        using var json = JsonDocument.Parse(repo.Body);
        var root = json.RootElement;
        var labels = await PagesAsync(directory, target, target.Api + "/labels", 2, ct);
        var milestones = await PagesAsync(directory, target, target.Api + "/milestones?state=all", 1, ct);
        var people = Bool(root, "has_issues") ? await PagesAsync(directory, target, target.Api + "/assignees", 1, ct, allowMissing: true) : [];
        var styles = new List<string>();
        foreach (var (flag, style) in new[] { ("allow_merge_commits", "merge"), ("allow_rebase", "rebase"), ("allow_rebase_explicit", "rebase-merge"), ("allow_squash_merge", "squash"), ("allow_fast_forward_only_merge", "fast-forward-only"), ("allow_manual_merge", "manually-merged") })
            if (Bool(root, flag)) styles.Add(style);
        var permissions = root.TryGetProperty("permissions", out var p) ? p : default;
        var result = new RepoFacts(Text(root, "html_url"), Text(root, "default_branch"), Bool(root, "has_issues"), Bool(root, "has_pull_requests"),
            !root.TryGetProperty("has_actions", out var actions) || actions.ValueKind != JsonValueKind.False, !root.TryGetProperty("has_releases", out var releases) || releases.ValueKind != JsonValueKind.False,
            Bool(root, "archived"), Bool(permissions, "push") || Bool(permissions, "admin"), styles, Text(root, "default_merge_style"), Bool(root, "default_delete_branch_after_merge"),
            [.. labels.Select(l => (Long(l, "id"), Label(l)))], [.. milestones.Select(m => Text(m, "title")).Where(t => t.Length > 0)],
            [.. people.Select(a => Person(a)).OfType<ForgePerson>()]);
        facts[key] = (result, Environment.TickCount64);
        return result;
    }

    /// <summary>The signed-in account of a login (<c>/user</c>), kept ten minutes; null when the server does not say.</summary>
    internal async Task<ForgePerson?> ViewerAsync(string directory, TeaTarget target, CancellationToken ct)
    {
        var key = target.Login.Name + "\0" + target.WebRoot;
        if (viewers.TryGetValue(key, out var known) && Environment.TickCount64 - known.At < ViewerTtl.TotalMilliseconds) return known.Viewer;
        ForgePerson? viewer = null;
        try
        {
            var answer = await ApiAsync(directory, target, "/user", ct);
            using var json = JsonDocument.Parse(answer.Body);
            viewer = Person(json.RootElement);
        }
        catch (Exception error) when (IsExpected(error)) { }
        viewers[key] = (viewer, Environment.TickCount64);
        return viewer;
    }

    /// <summary>Reads up to <paramref name="pages"/> pages of 50 from a list endpoint; elements are cloned, so the documents can go.</summary>
    internal async Task<List<JsonElement>> PagesAsync(string directory, TeaTarget target, string path, int pages, CancellationToken ct, bool allowMissing = false)
    {
        var all = new List<JsonElement>();
        for (var page = 1; page <= pages; page++)
        {
            var answer = await ApiAsync(directory, target, path + (path.Contains('?') ? "&" : "?") + "limit=50&page=" + page.ToString(CultureInfo.InvariantCulture), ct, allowMissing ? [403, 404] : []);
            if (!answer.Ok) return all;
            using var json = JsonDocument.Parse(answer.Body);
            if (json.RootElement.ValueKind != JsonValueKind.Array) break;
            var count = 0;
            foreach (var element in json.RootElement.EnumerateArray()) { all.Add(element.Clone()); count++; }
            if (count < 50) break;
        }
        return all;
    }

    /// <summary>The shared query text split into Gitea's list parameters: state, author, label, milestone, assignee, sort and free text.</summary>
    internal sealed record ListQuery(string State, string Author, IReadOnlyList<string> Labels, string Milestone, string Assignee, string Sort, string Text);

    internal static ListQuery ParseQuery(string query)
    {
        string state = "open", author = "", milestone = "", assignee = "", sort = "";
        var labels = new List<string>();
        var words = new List<string>();
        foreach (Match token in QueryToken().Matches(query))
        {
            var key = token.Groups[1].Value.ToLowerInvariant();
            var value = token.Groups[2].Success ? token.Groups[2].Value.Trim('"') : "";
            switch (key)
            {
                case "is" when value is "open" or "closed": state = value; break;
                case "is" when value == "merged": state = "closed"; break;
                case "author": author = value; break;
                case "label": labels.Add(value); break;
                case "milestone": milestone = value; break;
                case "assignee": assignee = value; break;
                case "sort": sort = value; break;
                case "": words.Add(token.Value.Trim('"')); break;
                default: words.Add(token.Value); break;
            }
        }
        return new(state, author, labels, milestone, assignee, sort, string.Join(' ', words).Trim());
    }

    private async Task<ForgeList> FetchListAsync(string directory, ForgeListParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct);
            var pulls = p.Kind == ForgeMethods.Changes;
            if (pulls && !repo.Pulls) return Empty(target.Slug, "Pull requests are turned off for this repository.");
            if (!pulls && !repo.Issues) return Empty(target.Slug, "Issues are turned off for this repository. Turn them on in the repository settings on Gitea.");
            var q = ParseQuery(p.Query);
            var limit = Math.Clamp(p.Limit, 1, 100);
            var newest = q.Sort is "" or "created-desc";
            // Gitea's issue list has no sort parameter: it answers newest first. Another order is applied to the first 100 matches.
            var path = ListPath(target, pulls, q, q.State, newest ? limit : 100);
            var answer = await ApiAsync(directory, target, path, ct);
            using var json = JsonDocument.Parse(answer.Body);
            var items = json.RootElement.EnumerateArray().Select(Item).ToList();
            if (!newest) items = [.. Sorted(items, q.Sort).Take(limit)];
            var total = answer.Total >= 0 ? answer.Total : items.Count;
            var other = await ApiAsync(directory, target, ListPath(target, pulls, q, q.State == "open" ? "closed" : "open", 1), ct);
            var otherTotal = Math.Max(0, other.Total);
            var result = new ForgeList(false, "", target.Slug, items, q.State == "open" ? total : otherTotal, q.State == "open" ? otherTotal : total, total > items.Count)
            {
                RepoLabels = [.. repo.Labels.Select(l => l.Label)],
                NewIssueBlocked = pulls ? null : repo.Archived ? "This repository is archived. It is read-only, so it cannot take new issues." : null,
                NewIssueExtras = !pulls && !repo.Archived && repo.CanPush,
                Choices =
                [
                    new("milestone", "Milestone", repo.Milestones, q.Milestone),
                    new("assignee", "Assignee", [.. repo.Assignees.Select(a => a.Login)], q.Assignee) { People = repo.Assignees },
                ],
            };
            var revision = Revise($"list|{target.Slug}|{p.Kind}|{p.Query}|{limit}", JsonSerializer.Serialize(result, ForgeJson.Default.ForgeList));
            return p.Revision == revision ? result with { Unchanged = true, Revision = revision, Items = [] } : result with { Revision = revision };
        }
        catch (Exception error) when (IsExpected(error)) { return Empty("", Describe(error)); }
    }

    private static string ListPath(TeaTarget target, bool pulls, ListQuery q, string state, int limit)
    {
        var path = new StringBuilder(target.Api).Append("/issues?type=").Append(pulls ? "pulls" : "issues").Append("&state=").Append(state)
            .Append("&limit=").Append(limit.ToString(CultureInfo.InvariantCulture)).Append("&page=1");
        if (q.Text.Length > 0) path.Append("&q=").Append(Uri.EscapeDataString(q.Text));
        if (q.Labels.Count > 0) path.Append("&labels=").Append(Uri.EscapeDataString(string.Join(',', q.Labels)));
        if (q.Milestone.Length > 0) path.Append("&milestones=").Append(Uri.EscapeDataString(q.Milestone));
        if (q.Author.Length > 0) path.Append("&created_by=").Append(Uri.EscapeDataString(q.Author));
        if (q.Assignee.Length > 0) path.Append("&assigned_by=").Append(Uri.EscapeDataString(q.Assignee));
        return path.ToString();
    }

    private static IEnumerable<ForgeItem> Sorted(IEnumerable<ForgeItem> items, string sort) => sort switch
    {
        "created-asc" => items.OrderBy(i => i.CreatedAt, StringComparer.Ordinal),
        "updated-desc" => items.OrderByDescending(i => i.UpdatedAt, StringComparer.Ordinal),
        "updated-asc" => items.OrderBy(i => i.UpdatedAt, StringComparer.Ordinal),
        "comments-desc" => items.OrderByDescending(i => i.Comments),
        "comments-asc" => items.OrderBy(i => i.Comments),
        _ => items.OrderByDescending(i => i.CreatedAt, StringComparer.Ordinal),
    };

    private static ForgeList Empty(string repo, string problem) => new(false, "", repo, [], 0, 0, false, problem);

    internal static ForgeItem Item(JsonElement node)
    {
        var pull = node.TryGetProperty("pull_request", out var meta) && meta.ValueKind == JsonValueKind.Object;
        var state = pull && Bool(meta, "merged") ? "merged" : Text(node, "state") == "closed" ? "closed" : "open";
        return new(Int(node, "number"), Text(node, "title"), state, pull && Bool(meta, "draft"), Login(node, "user"), Labels(node), Int(node, "comments"),
            Text(node, "created_at"), Text(node, "updated_at"), state == "merged" && Text(meta, "merged_at") is { Length: > 0 } merged ? merged : NullableText(node, "closed_at"),
            Text(node, "html_url"), "none", "none")
        {
            Assignees = People(node, "assignees"),
            AuthorPerson = Person(node, "user"),
            Milestone = node.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.Object ? Text(milestone, "title") : "",
        };
    }

    private async Task<ForgeDetail> FetchDetailAsync(string directory, ForgeDetailParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var number = p.Number.ToString(CultureInfo.InvariantCulture);
            var head = await ApiAsync(directory, target, target.Api + "/issues/" + number, ct, 404);
            if (head.Status == 404) return Failed(p, "That number is not an issue or pull request here.");
            using var issueJson = JsonDocument.Parse(head.Body);
            var issue = issueJson.RootElement;
            var pull = issue.TryGetProperty("pull_request", out var meta) && meta.ValueKind == JsonValueKind.Object;
            ForgeChangeFacts? change = null;
            var reviewStates = new Dictionary<long, (string State, int Comments)>();
            var state = pull && Bool(meta, "merged") ? "merged" : Text(issue, "state") == "closed" ? "closed" : "open";
            var baseRef = "";
            if (pull)
            {
                var pr = await ApiAsync(directory, target, target.Api + "/pulls/" + number, ct);
                using var prJson = JsonDocument.Parse(pr.Body);
                var reviews = await PagesAsync(directory, target, target.Api + "/pulls/" + number + "/reviews", 2, ct);
                foreach (var review in reviews) reviewStates[Long(review, "id")] = (Text(review, "state"), Int(review, "comments_count"));
                var sha = prJson.RootElement.TryGetProperty("head", out var h) ? Text(h, "sha") : "";
                var checks = new List<ForgeCheck>();
                var rollup = "none";
                if (sha.Length > 0)
                {
                    var status = await ApiAsync(directory, target, target.Api + "/commits/" + Uri.EscapeDataString(sha) + "/status", ct, 404);
                    if (status.Ok)
                    {
                        using var statusJson = JsonDocument.Parse(status.Body);
                        rollup = CheckState(Text(statusJson.RootElement, "state"));
                        if (statusJson.RootElement.TryGetProperty("statuses", out var list) && list.ValueKind == JsonValueKind.Array)
                            checks.AddRange(list.EnumerateArray().Select(s => new ForgeCheck(Text(s, "context"), CheckState(Text(s, "status") is { Length: > 0 } st ? st : Text(s, "state")))));
                    }
                }
                // Gitea's pull request has no commit count; the commit list's X-Total-Count gives it.
                var commits = await ApiAsync(directory, target, target.Api + "/pulls/" + number + "/commits?stat=false&verification=false&files=false&limit=1", ct, 404);
                change = Change(prJson.RootElement, reviews, rollup, checks) with { Commits = commits.Ok ? commits.Total : -1 };
                baseRef = change.BaseRef;
            }
            var events = new List<ForgeEvent>();
            var truncated = false;
            string? timelineProblem = null;
            try
            {
                for (var page = 1; page <= TimelinePages; page++)
                {
                    var answer = await ApiAsync(directory, target, $"{target.Api}/issues/{number}/timeline?limit={TimelinePage}&page={page}", ct);
                    using var json = JsonDocument.Parse(answer.Body);
                    var count = 0;
                    foreach (var node in json.RootElement.EnumerateArray())
                    {
                        count++;
                        if (await EventAsync(directory, target, node, pull, number, baseRef, reviewStates, ct) is { } e) events.Add(e);
                    }
                    if (count < TimelinePage) break;
                    truncated = page == TimelinePages;
                }
            }
            catch (Exception error) when (IsExpected(error)) { timelineProblem = "The conversation could not be loaded. " + Describe(error); }
            var milestone = issue.TryGetProperty("milestone", out var m) && m.ValueKind == JsonValueKind.Object ? Text(m, "title") : null;
            var people = People(issue, "assignees");
            var detail = new ForgeDetail(false, "", target.Slug, pull ? ForgeMethods.Changes : ForgeMethods.Issues, p.Number, Text(issue, "title"), state, pull && Bool(meta, "draft"),
                Login(issue, "user"), Text(issue, "created_at"), Text(issue, "html_url"), Text(issue, "body"), Labels(issue), [.. people.Select(a => a.Login)], milestone,
                events, truncated, change)
            {
                TimelineProblem = timelineProblem,
                People = people,
                AuthorAvatarUrl = Person(issue, "user")?.AvatarUrl ?? "",
                Viewer = await ViewerAsync(directory, target, ct)
            };
            var revision = Revise($"detail|{target.Slug}|{p.Number}", JsonSerializer.Serialize(detail, ForgeJson.Default.ForgeDetail));
            return p.Revision == revision ? detail with { Unchanged = true, Revision = revision, Body = "", Timeline = [] } : detail with { Revision = revision };
        }
        catch (Exception error) when (IsExpected(error)) { return Failed(p, Describe(error)); }
    }

    private static ForgeDetail Failed(ForgeDetailParams p, string problem) =>
        new(false, "", "", p.Kind, p.Number, "", "", false, "", "", "", "", [], [], null, [], false, null, problem);

    private static ForgeChangeFacts Change(JsonElement pr, IReadOnlyList<JsonElement> reviews, string rollup, IReadOnlyList<ForgeCheck> checks)
    {
        // The latest review that counts, per reviewer: approvals and change requests; comments and dismissed reviews do not change the verdict.
        var verdicts = reviews.Where(r => !Bool(r, "dismissed") && !Bool(r, "stale") && Text(r, "state") is "APPROVED" or "REQUEST_CHANGES")
            .GroupBy(r => Login(r, "user")).Select(g => Text(g.OrderBy(r => Text(r, "submitted_at"), StringComparer.Ordinal).Last(), "state")).ToList();
        var review = verdicts.Contains("REQUEST_CHANGES") ? "changes-requested" : verdicts.Contains("APPROVED") ? "approved" : "none";
        var merged = Bool(pr, "merged");
        var mergeability = merged || Text(pr, "state") == "closed" ? "unknown" : Bool(pr, "mergeable") ? "clean" : "conflicting";
        var baseRef = pr.TryGetProperty("base", out var b) ? Text(b, "ref") : "";
        var headRef = pr.TryGetProperty("head", out var h) ? Text(h, "ref") : "";
        return new(baseRef, headRef, Int(pr, "additions"), Int(pr, "deletions"), Int(pr, "changed_files"), review, mergeability, rollup, checks);
    }

    internal static string CheckState(string state) => state switch
    {
        "success" => "passing",
        "failure" or "error" => "failing",
        "pending" or "running" or "queued" or "waiting" => "pending",
        "warning" => "passing",
        _ => "none"
    };

    /// <summary>One entry of Gitea's timeline (<c>/issues/{n}/timeline</c>, a list of comments with a type) as a shared event, in Gitea's words where it has its own.</summary>
    private async Task<ForgeEvent?> EventAsync(string directory, TeaTarget target, JsonElement node, bool pull, string number, string baseRef,
        Dictionary<long, (string State, int Comments)> reviews, CancellationToken ct)
    {
        var actor = Login(node, "user");
        var at = Text(node, "created_at");
        var avatar = Person(node, "user")?.AvatarUrl ?? "";
        ForgeEvent Make(string kind, string detail = "", string color = "") => new(kind, actor, at, "", detail, color) { AvatarUrl = avatar };
        ForgeEvent Note(string sentence) => Make("note", sentence);
        string Ref(JsonElement owner) => owner.TryGetProperty("ref_issue", out var r) && r.ValueKind == JsonValueKind.Object ? "#" + Int(r, "number") + " " + Text(r, "title") : "";
        switch (Text(node, "type"))
        {
            case "comment":
                return new("comment", actor, at, Text(node, "body"), "") { Id = Long(node, "id").ToString(CultureInfo.InvariantCulture), AvatarUrl = avatar };
            case "review":
                {
                    var id = Long(node, "review_id");
                    var (state, comments) = reviews.TryGetValue(id, out var known) ? known : ("COMMENT", 0);
                    IReadOnlyList<ForgeReviewComment>? inline = null;
                    if (comments > 0 && id > 0)
                    {
                        var answer = await ApiAsync(directory, target, $"{target.Api}/pulls/{number}/reviews/{id.ToString(CultureInfo.InvariantCulture)}/comments", ct, 404);
                        if (answer.Ok)
                        {
                            using var json = JsonDocument.Parse(answer.Body);
                            inline = [.. json.RootElement.EnumerateArray().Select(c => new ForgeReviewComment(Text(c, "path"), Text(c, "body")))];
                        }
                    }
                    var verdict = state switch { "APPROVED" => "approved", "REQUEST_CHANGES" => "changes-requested", "REQUEST_REVIEW" => "", _ => "commented" };
                    return verdict.Length == 0 ? null : new("review", actor, at, Text(node, "body"), verdict, "", inline) { AvatarUrl = avatar };
                }
            case "code": return null;
            case "close": return Make("closed");
            case "reopen": return Make("reopened");
            case "merge_pull": return Make("merged", baseRef);
            case "label":
                return node.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.Object
                    ? Make(Text(node, "body") == "1" ? "labeled" : "unlabeled", Text(label, "name"), Text(label, "color").TrimStart('#')) : null;
            case "milestone":
                return node.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.Object
                    ? Make("milestoned", Text(milestone, "title"))
                    : node.TryGetProperty("old_milestone", out var old) && old.ValueKind == JsonValueKind.Object ? Make("demilestoned", Text(old, "title")) : null;
            case "assignees":
                {
                    var who = Login(node, "assignee");
                    return Bool(node, "removed_assignee") ? Make("unassigned", who) : Make("assigned", who);
                }
            case "change_title": return Note($"changed title from {Text(node, "old_title")} to {Text(node, "new_title")}");
            case "delete_branch": return Make("branch-deleted", Text(node, "old_ref"));
            case "pull_push":
                {
                    try
                    {
                        using var json = JsonDocument.Parse(Text(node, "body"));
                        var ids = json.RootElement.TryGetProperty("commit_ids", out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
                        if (Bool(json.RootElement, "is_force_push")) return Make("force-pushed");
                        return Note(ids == 1 ? "added 1 commit" : $"added {ids} commits");
                    }
                    catch (JsonException) { return Note("pushed commits"); }
                }
            case "commit_ref":
                {
                    var sha = Text(node, "ref_commit_sha");
                    var message = StripTags(Text(node, "body")).Trim();
                    var lines = message.Split('\n', 2);
                    return new("commit-ref", actor, at, lines.Length > 1 ? lines[1].Trim() : "", lines[0])
                    {
                        Sha = sha,
                        Ref = sha.Length >= 10 ? sha[..10] : sha,
                        Url = sha.Length > 0 ? target.Url + "/commit/" + sha : "",
                        AvatarUrl = avatar
                    };
                }
            case "issue_ref" or "pull_ref" or "comment_ref": return Ref(node) is { Length: > 0 } reference ? Make("referenced", reference) : Note("referenced this");
            case "change_target_branch": return Note($"changed target branch from {Text(node, "old_ref")} to {Text(node, "new_ref")}");
            case "review_request":
                {
                    var who = Login(node, "assignee") is { Length: > 0 } person ? person : node.TryGetProperty("assignee_team", out var team) && team.ValueKind == JsonValueKind.Object ? Text(team, "name") : "";
                    return Bool(node, "removed_assignee") ? Note("removed review request for " + who) : Make("review-requested", who);
                }
            case "lock": return Make("locked");
            case "unlock": return Make("unlocked");
            case "pin": return Make("pinned");
            case "unpin": return Make("unpinned");
            case "dismiss_review": return Note("dismissed a review");
            case "add_dependency": return Note("added a new dependency");
            case "remove_dependency": return Note("removed a dependency");
            case "start_tracking": return Note("started working");
            case "stop_tracking": return Note("stopped working");
            case "add_time_manual": return Note("added spent time");
            case "cancel_tracking": return Note("canceled time tracking");
            case "deadline" or "modified_deadline" or "removed_deadline": return Note("changed the due date");
            case "change_issue_ref": return Note("changed the branch reference");
            case "project" or "project_board": return Note("changed the project");
            case "pull_scheduled_merge": return Note("scheduled this pull request to merge when all checks succeed");
            case "pull_cancel_scheduled_merge": return Note("canceled the automatic merge");
            case "change_time_estimate": return Note("changed the time estimate");
            default:
                var kind = Text(node, "type");
                return kind.Length == 0 ? null : Note(kind.Replace('_', ' '));
        }
    }

    public async Task<ForgeInfo> InfoAsync(string directory, string remote, int pollSeconds, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, remote, ct);
            var viewer = await ViewerAsync(directory, target, ct);
            if (viewer is null) return new(false, Tea.Refused, target.Slug, target.Url, false, pollSeconds, CachedRevisions);
            var repo = await FactsAsync(directory, target, ct);
            return new(true, viewer.Login + " on " + target.WebRoot + " (named " + target.Login.Name + " in tea)", target.Slug, repo.Url.Length > 0 ? repo.Url : target.Url, false, pollSeconds, CachedRevisions);
        }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error), "", "", false, pollSeconds, CachedRevisions, Describe(error)); }
    }

    /// <summary>
    /// Every tea login with whether its server accepts it now (<c>/user</c>) and which server it is (<c>/version</c>: a version with
    /// <c>+gitea-</c> is Forgejo). The logins are asked at once, each within ten seconds.
    /// </summary>
    public async Task<GiteaLogins> LoginsAsync(CancellationToken ct)
    {
        try
        {
            await remotes.RefreshAsync(ct, force: true);
            if (remotes.Problem is { } problem) return new([], problem);
            var logins = remotes.Logins;
            if (logins.Count == 0) return new([], Tea.NoLogin);
            var directory = Path.GetTempPath();
            var checks = logins.Select(async login =>
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    var user = await tea.ApiAsync(directory, login.Name, "/user", deadline.Token);
                    using var json = JsonDocument.Parse(user.Body);
                    var server = "";
                    var version = await tea.ApiAsync(directory, login.Name, "/version", deadline.Token, allow: [404]);
                    if (version.Ok)
                    {
                        using var v = JsonDocument.Parse(version.Body);
                        var text = Text(v.RootElement, "version");
                        server = text.Contains("+gitea-", StringComparison.Ordinal) ? "Forgejo " + text.Split('+')[0] : "Gitea " + text;
                    }
                    return new GiteaLogin(login.Name, login.Url, login.User, login.Default, true, "Signed in as " + Text(json.RootElement, "login")) { Server = server };
                }
                catch (Exception error) when (IsExpected(error))
                {
                    return new GiteaLogin(login.Name, login.Url, login.User, login.Default, false, Describe(error)) { Refused = error is TeaException refused && (refused.Status is 401 or 403 || refused.Message == Tea.Gone) };
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new GiteaLogin(login.Name, login.Url, login.User, login.Default, false, "The server did not answer in time."); }
            });
            return new([.. await Task.WhenAll(checks)]);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], Describe(error)); }
    }

    public async Task<ForgeCommitFound> HasCommitAsync(string directory, string sha, CancellationToken ct)
    {
        if (!Sha().IsMatch(sha)) return new(false);
        try
        {
            var result = await run("git", directory, ["cat-file", "-e", sha + "^{commit}"], TimeSpan.FromSeconds(5), null, ct);
            return new(result.ExitCode == 0);
        }
        catch (Exception error) when (error is Win32Exception or TimeoutException or IOException) { return new(false); }
    }

    private string Revise(string key, string content)
    {
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..16];
        revisions[key] = revision;
        return revision;
    }

    internal static bool IsExpected(Exception error) =>
        error is IOException or TimeoutException or JsonException or Win32Exception or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException;

    internal static string Describe(Exception error) => error switch
    {
        TimeoutException => "Gitea did not answer in time.",
        JsonException or KeyNotFoundException or InvalidOperationException or FormatException => "Gitea's answer could not be read.",
        _ => Tea.Scrub(error.Message)
    };

    internal static string Text(JsonElement node, string name) => Tea.Text(node, name);

    internal static string? NullableText(JsonElement node, string name) => Text(node, name) is { Length: > 0 } text ? text : null;

    internal static bool Bool(JsonElement node, string name) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static int Int(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    internal static long Long(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : 0;

    internal static string Login(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var who) && who.ValueKind == JsonValueKind.Object ? Text(who, "login") : "";

    /// <summary>A Gitea user object as a person; null when it names none.</summary>
    internal static ForgePerson? Person(JsonElement who) =>
        who.ValueKind == JsonValueKind.Object && Text(who, "login") is { Length: > 0 } login ? new(login, Text(who, "avatar_url")) { Name = Text(who, "full_name") } : null;

    internal static ForgePerson? Person(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var who) ? Person(who) : null;

    internal static IReadOnlyList<ForgePerson> People(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(Person).OfType<ForgePerson>()] : [];

    internal static ForgeLabel Label(JsonElement label) =>
        new(Text(label, "name"), Text(label, "color").TrimStart('#').ToLowerInvariant()) { Exclusive = Bool(label, "exclusive"), Description = Text(label, "description") };

    internal static IReadOnlyList<ForgeLabel> Labels(JsonElement node) =>
        node.TryGetProperty("labels", out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(Label)] : [];

    internal static string StripTags(string html) => System.Net.WebUtility.HtmlDecode(Tags().Replace(html, ""));

    [GeneratedRegex(@"^[A-Za-z0-9._/-]{1,100}$")]
    private static partial Regex RemoteNameRule();

    [GeneratedRegex("(\\w+):(\"[^\"]*\"|\\S+)|\"[^\"]*\"|\\S+")]
    private static partial Regex QueryToken();

    [GeneratedRegex("^[0-9a-f]{7,64}$")]
    private static partial Regex Sha();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();
}