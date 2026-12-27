using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>
/// Read-only GitHub browsing through <c>gh api graphql</c>: issue and pull request lists in GitHub's own search syntax,
/// and a conversation with its timeline. It keeps only a revision (a hash of the last answer) per view, so a caller that
/// polls gets <c>Unchanged</c> instead of the same payload again. No ETag requests: the lists and conversations are GraphQL, which has none.
/// </summary>
public sealed partial class GitHubBrowser(ToolRunner run, ForgeCache? cache = null, ForgeAvatarStore? avatars = null)
{
    private readonly ForgeAnswers answers = new(cache);

    private static readonly TimeSpan Query = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RepoTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RemoteTtl = TimeSpan.FromMinutes(1);
    private const int TimelinePages = 5;
    private static readonly Dictionary<string, string?> GhEnvironment = new() { ["GH_PROMPT_DISABLED"] = "1", ["GIT_TERMINAL_PROMPT"] = "0", ["NO_COLOR"] = "1" };

    private readonly ConcurrentDictionary<string, string> revisions = new();
    private readonly ConcurrentDictionary<string, (RepoFacts Facts, long At)> repos = new();

    internal sealed record RepoFacts(string Owner, string Name, string Url, bool Discussions, string? NewIssueBlocked = null, bool CanPush = false)
    {
        public string Slug => Owner + "/" + Name;
    }

    /// <summary>How many views the host remembers a revision for.</summary>
    public int CachedRevisions => revisions.Count;

    private static bool Offline => Environment.GetEnvironmentVariable("TEREDITOR_GH_OFFLINE") == "1";

    private async Task<ForgeList> FetchListAsync(string directory, ForgeListParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return Empty("", "GitHub is switched off for this session.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            var kind = p.Kind == ForgeMethods.Changes ? "pr" : "issue";
            var user = p.Query.Trim();
            var baseQuery = $"repo:{repo.Slug} is:{kind} {StateQualifiers().Replace(user, "").Trim()}".Trim();
            var full = $"repo:{repo.Slug} is:{kind} {(user.Length == 0 ? "is:open" : user)}" + (user.Contains("sort:", StringComparison.Ordinal) ? "" : " sort:created-desc");
            var limit = Math.Clamp(p.Limit, 1, 100);
            using var json = await GraphQlAsync(directory, ListQuery, ct,
                ("q", full), ("open", baseQuery + " is:open"), ("closed", baseQuery + " is:closed"), ("first", limit), ("owner", repo.Owner), ("name", repo.Name));
            var data = json.RootElement.GetProperty("data");
            var list = data.GetProperty("list");
            var items = list.GetProperty("nodes").EnumerateArray().Where(node => node.ValueKind == JsonValueKind.Object && node.TryGetProperty("number", out _))
                .Select(Item).ToList();
            var key = $"list|{repo.Slug}|{kind}|{full}|{limit}";
            var result = new ForgeList(false, "", repo.Slug, items, data.GetProperty("open").GetProperty("issueCount").GetInt32(),
                data.GetProperty("closed").GetProperty("issueCount").GetInt32(), list.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                RepoLabels = data.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object ? Labels(labels) : [],
                NewIssueBlocked = kind == "issue" ? repo.NewIssueBlocked : null,
                NewIssueExtras = kind == "issue" && repo.NewIssueBlocked is null && repo.CanPush
            };
            var revision = Revise(key, JsonSerializer.Serialize(result, ForgeJson.Default.ForgeList));
            return p.Revision == revision ? result with { Unchanged = true, Revision = revision, Items = [] } : result with { Revision = revision };
        }
        catch (Exception error) when (IsExpected(error)) { return Empty("", Describe(error)); }
    }

    private async Task<ForgeDetail> FetchDetailAsync(string directory, ForgeDetailParams p, CancellationToken ct)
    {
        try
        {
            if (Offline) return Failed(p, "GitHub is switched off for this session.");
            var repo = await RepoAsync(directory, p.Remote, ct);
            var nodes = new List<JsonElement>();
            var documents = new List<JsonDocument>();
            string? after = null;
            var truncated = false;
            string? timelineProblem = null;
            try
            {
                var first = await GraphQlAsync(directory, HeadQuery, ct, ("owner", repo.Owner), ("name", repo.Name), ("number", p.Number));
                documents.Add(first);
                var head = first.RootElement.GetProperty("data").GetProperty("repository").GetProperty("issueOrPullRequest");
                if (head.ValueKind != JsonValueKind.Object) return Failed(p, "That number is not an issue or pull request here.");
                var pull = Text(head, "__typename") == "PullRequest";
                try
                {
                    for (var page = 0; page < TimelinePages; page++)
                    {
                        var json = await GraphQlAsync(directory, pull ? PullTimelineQuery : IssueTimelineQuery, ct, ("owner", repo.Owner), ("name", repo.Name), ("number", p.Number), ("after", after ?? ""));
                        documents.Add(json);
                        var timeline = json.RootElement.GetProperty("data").GetProperty("repository").GetProperty("issueOrPullRequest").GetProperty("timelineItems");
                        nodes.AddRange(timeline.GetProperty("nodes").EnumerateArray());
                        var info = timeline.GetProperty("pageInfo");
                        if (!info.GetProperty("hasNextPage").GetBoolean()) break;
                        after = info.GetProperty("endCursor").GetString();
                        truncated = page == TimelinePages - 1;
                    }
                }
                catch (Exception error) when (IsExpected(error)) { timelineProblem = "The conversation could not be loaded. " + Describe(error); }
                var author = Text(head.GetProperty("author"), "login");
                var detail = new ForgeDetail(false, "", repo.Slug, pull ? ForgeMethods.Changes : ForgeMethods.Issues, p.Number, Text(head, "title"), State(head), pull && Bool(head, "isDraft"), author,
                    Text(head, "createdAt"), Text(head, "url"), Text(head, "body"), Labels(head), Names(head, "assignees", "login"),
                    head.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.Object ? Text(milestone, "title") : null,
                    [.. nodes.Select(Event).OfType<ForgeEvent>()], truncated, pull ? Pull(head) : null)
                { TimelineProblem = timelineProblem, People = People(head), AuthorAvatarUrl = AvatarOf(head, "author"), Viewer = Person(first.RootElement.GetProperty("data"), "viewer") };
                var revision = Revise($"detail|{repo.Slug}|{p.Number}", JsonSerializer.Serialize(detail, ForgeJson.Default.ForgeDetail));
                return p.Revision == revision ? detail with { Unchanged = true, Revision = revision, Body = "", Timeline = [] } : detail with { Revision = revision };
            }
            finally { foreach (var document in documents) document.Dispose(); }
        }
        catch (Exception error) when (IsExpected(error)) { return Failed(p, Describe(error)); }
    }

    public async Task<ForgeInfo> InfoAsync(string directory, string remote, int pollSeconds, CancellationToken ct)
    {
        var account = "";
        var signedIn = false;
        try
        {
            var auth = await run("gh", directory, ["auth", "status"], TimeSpan.FromSeconds(10), GhEnvironment, ct);
            account = (auth.Output + auth.Error).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            signedIn = auth.ExitCode == 0;
            if (!signedIn) account = GitHubAccess.Plain(auth.Output + auth.Error, GitHubAccess.NotSignedIn);
        }
        catch (Win32Exception) { return new(false, GitHubAccess.NotInstalled, "", "", false, pollSeconds, CachedRevisions); }
        catch (TimeoutException) { return new(false, "gh did not respond.", "", "", false, pollSeconds, CachedRevisions); }
        if (!signedIn) return new(false, account, "", "", false, pollSeconds, CachedRevisions);
        try
        {
            var repo = await RepoAsync(directory, remote, ct);
            return new(true, account, repo.Slug, repo.Url, repo.Discussions, pollSeconds, CachedRevisions);
        }
        catch (Exception error) when (IsExpected(error)) { return new(true, account, "", "", false, pollSeconds, CachedRevisions, Describe(error)); }
    }

    /// <summary>
    /// The repository of a remote. For an origin that fetches from GitHub (empty), gh's own choice for the folder; for another remote, and for an origin that
    /// fetches from another forge and only pushes to GitHub, the github.com repository its URL names (a submodule's origin is always named), so gh never falls back to its default repository.
    /// </summary>
    private async Task<RepoFacts> RepoAsync(string directory, string remote, CancellationToken ct)
    {
        // The key carries the repository the remote names, so a remote pointed elsewhere never answers with the old one's facts.
        var slug = await RemoteSlugAsync(directory, remote, ct);
        var key = directory + "\0" + remote + "\0" + slug;
        if (repos.TryGetValue(key, out var cached) && Environment.TickCount64 - cached.At < RepoTtl.TotalMilliseconds) return cached.Facts;
        List<string> args = ["repo", "view"];
        if (remote.Length > 0 || await PushOnlyAsync(directory, ct))
            args.Add(slug ?? throw new IOException("The remote " + remote + " is not a GitHub repository."));
        args.AddRange(["--json", "owner,name,url,hasDiscussionsEnabled,hasIssuesEnabled,isArchived,viewerPermission"]);
        var result = await run("gh", directory, args, Query, GhEnvironment, ct);
        if (result.ExitCode != 0) throw new IOException(Trim(result.Error, "This folder has no GitHub repository."));
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        var facts = new RepoFacts(Text(root.GetProperty("owner"), "login"), Text(root, "name"), Text(root, "url"), Bool(root, "hasDiscussionsEnabled"), NewIssueBlocked(root), Text(root, "viewerPermission") is "ADMIN" or "MAINTAIN" or "WRITE");
        repos[key] = (facts, Environment.TickCount64);
        return facts;
    }

    /// <summary>Why a new issue cannot be made here, from what <c>gh repo view</c> says; null when it can or when gh does not say. Only an explicit "off" blocks.</summary>
    private static string? NewIssueBlocked(JsonElement root) =>
        Bool(root, "isArchived") ? "This repository is archived. It is read-only, so it cannot take new issues."
        : root.TryGetProperty("hasIssuesEnabled", out var issues) && issues.ValueKind == JsonValueKind.False ? "Issues are turned off for this repository. Turn them on in the repository settings on GitHub."
        : null;

    private async Task<JsonDocument> GraphQlAsync(string directory, string query, CancellationToken ct, params (string Name, object Value)[] variables)
    {
        var args = new List<string> { "api", "graphql", "-f", "query=" + query };
        foreach (var (name, value) in variables)
        {
            // -F only for numbers: it reads a text that starts with @ as a file and converts true, false and digits. Typed text goes with -f.
            if (value is int number) { args.Add("-F"); args.Add(name + "=" + number.ToString(CultureInfo.InvariantCulture)); }
            else if (value is string text && text.Length == 0 && name == "after") continue;
            else { args.Add("-f"); args.Add(name + "=" + value); }
        }
        var result = await run("gh", directory, args, Query, GhEnvironment, ct);
        if (result.ExitCode != 0) throw new IOException(Trim(result.Error, "gh could not read GitHub."));
        var json = JsonDocument.Parse(result.Output);
        if (json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && !(json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object))
        {
            var message = Text(errors[0], "message");
            json.Dispose();
            throw new IOException(message.Length == 0 ? "GitHub rejected the query." : message);
        }
        return json;
    }

    private string Revise(string key, string content)
    {
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..16];
        revisions[key] = revision;
        return revision;
    }

    private static ForgeItem Item(JsonElement node)
    {
        var pull = Text(node, "__typename") == "PullRequest";
        return new(node.GetProperty("number").GetInt32(), Text(node, "title"), State(node), pull && Bool(node, "isDraft"), Author(node), Labels(node),
            node.TryGetProperty("comments", out var comments) ? comments.GetProperty("totalCount").GetInt32() : 0,
            Text(node, "createdAt"), Text(node, "updatedAt"), node.TryGetProperty("closedAt", out var closed) && closed.ValueKind == JsonValueKind.String ? closed.GetString() : null,
            Text(node, "url"), pull ? RollupState(node) : "none", pull ? ReviewState(node) : "none")
        { Assignees = People(node), AuthorPerson = Person(node, "author") };
    }

    /// <summary>The person a node names, from GraphQL or REST; null when it names none.</summary>
    private static ForgePerson? Person(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var who) && who.ValueKind == JsonValueKind.Object && Text(who, "login") is { Length: > 0 } login
            ? new(login, Text(who, "avatarUrl") is { Length: > 0 } avatar ? avatar : Text(who, "avatar_url")) { Name = Text(who, "name") }
            : null;

    private static string AvatarOf(JsonElement node, string property) => Person(node, property)?.AvatarUrl ?? "";

    private static IReadOnlyList<ForgePerson> People(JsonElement node) =>
        node.TryGetProperty("assignees", out var items) ? [.. items.GetProperty("nodes").EnumerateArray().Select(i => new ForgePerson(Text(i, "login"), Text(i, "avatarUrl")))] : [];

    private static ForgeChangeFacts Pull(JsonElement node)
    {
        var runs = new List<ForgeCheck>();
        var rollup = Rollup(node);
        if (rollup.ValueKind == JsonValueKind.Object && rollup.TryGetProperty("contexts", out var contexts))
            foreach (var context in contexts.GetProperty("nodes").EnumerateArray())
            {
                if (Text(context, "__typename") == "CheckRun") runs.Add(new(Text(context, "name"), CheckState(Text(context, "conclusion"), Text(context, "status"))));
                else runs.Add(new(Text(context, "context"), Text(context, "state") switch { "SUCCESS" => "passing", "PENDING" or "EXPECTED" => "pending", _ => "failing" }));
            }
        return new(Text(node, "baseRefName"), Text(node, "headRefName"), node.GetProperty("additions").GetInt32(), node.GetProperty("deletions").GetInt32(),
            node.GetProperty("changedFiles").GetInt32(), ReviewState(node),
            Text(node, "mergeStateStatus") switch { "CLEAN" or "UNSTABLE" or "HAS_HOOKS" => "clean", "BLOCKED" => "blocked", "BEHIND" => "behind", "DIRTY" => "conflicting", _ => "unknown" },
            RollupState(node), runs);
    }

    private static JsonElement Rollup(JsonElement node) =>
        node.TryGetProperty("commits", out var commits) && commits.TryGetProperty("nodes", out var list) && list.GetArrayLength() > 0
        && list[0].GetProperty("commit").TryGetProperty("statusCheckRollup", out var rollup) ? rollup : default;

    private static string RollupState(JsonElement node) => Rollup(node) is { ValueKind: JsonValueKind.Object } rollup
        ? Text(rollup, "state") switch { "SUCCESS" => "passing", "FAILURE" or "ERROR" => "failing", "PENDING" or "EXPECTED" => "pending", _ => "none" }
        : "none";

    private static string ReviewState(JsonElement node) => Text(node, "reviewDecision") switch
    {
        "APPROVED" => "approved",
        "CHANGES_REQUESTED" => "changes-requested",
        "REVIEW_REQUIRED" => "required",
        _ => "none"
    };

    private static string CheckState(string conclusion, string status) =>
        conclusion is "FAILURE" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE" ? "failing"
        : status.Length > 0 && status != "COMPLETED" ? "pending" : "passing";

    private static string Subject(JsonElement node, string name) =>
        node.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("number", out var n) ? "#" + n.GetInt32() + " " + Text(s, "title") : "";

    private static ForgeEvent? Event(JsonElement node)
    {
        var at = Text(node, "createdAt");
        var actor = node.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.Object ? Text(a, "login") : "";
        var avatar = AvatarOf(node, "actor");
        ForgeEvent Simple(string kind, string detail = "", string color = "") => new(kind, actor, at, "", detail, color) { AvatarUrl = avatar };
        switch (Text(node, "__typename"))
        {
            case "IssueComment": return new("comment", Author(node), at, Text(node, "body"), Text(node, "authorAssociation")) { Id = node.TryGetProperty("databaseId", out var dbid) && dbid.ValueKind == JsonValueKind.Number ? dbid.GetInt64().ToString(CultureInfo.InvariantCulture) : "", AvatarUrl = AvatarOf(node, "author") };
            case "LabeledEvent": return Simple("labeled", Text(node.GetProperty("label"), "name"), Text(node.GetProperty("label"), "color"));
            case "UnlabeledEvent": return Simple("unlabeled", Text(node.GetProperty("label"), "name"), Text(node.GetProperty("label"), "color"));
            case "ClosedEvent": return Simple("closed");
            case "ReopenedEvent": return Simple("reopened");
            case "AssignedEvent": return Simple("assigned", Login(node, "assignee"));
            case "UnassignedEvent": return Simple("unassigned", Login(node, "assignee"));
            case "RenamedTitleEvent": return Simple("renamed", Text(node, "previousTitle") + " to " + Text(node, "currentTitle"));
            case "MilestonedEvent": return Simple("milestoned", Text(node, "milestoneTitle"));
            case "CrossReferencedEvent":
                var source = node.GetProperty("source");
                return Simple("referenced", source.ValueKind == JsonValueKind.Object ? "#" + source.GetProperty("number").GetInt32() + " " + Text(source, "title") : "");
            case "DemilestonedEvent": return Simple("demilestoned", Text(node, "milestoneTitle"));
            case "ReferencedEvent":
                var ref0 = node.TryGetProperty("commit", out var c0) && c0.ValueKind == JsonValueKind.Object ? c0 : default;
                if (ref0.ValueKind != JsonValueKind.Object) return null;
                var repo0 = node.TryGetProperty("commitRepository", out var cr) && cr.ValueKind == JsonValueKind.Object ? Text(cr, "nameWithOwner") : "";
                var cross = node.TryGetProperty("isCrossRepository", out var x) && x.ValueKind == JsonValueKind.True;
                return new("commit-ref", actor, at, Text(ref0, "messageBody").Trim(), Text(ref0, "messageHeadline"))
                {
                    Url = Text(ref0, "url"),
                    Ref = (cross && repo0.Length > 0 ? repo0 + "@" : "") + Text(ref0, "abbreviatedOid"),
                    Sha = Text(ref0, "oid"),
                    Signature = ref0.TryGetProperty("signature", out var signature) ? SignatureState(Text(signature, "state")) : "",
                    AvatarUrl = avatar
                };
            case "ConnectedEvent": return Simple("connected", Subject(node, "subject"));
            case "DisconnectedEvent": return Simple("disconnected", Subject(node, "subject"));
            case "MarkedAsDuplicateEvent": return Simple("duplicate", Subject(node, "canonical"));
            case "LockedEvent": return Simple("locked", Text(node, "lockReason").Replace('_', ' ').ToLowerInvariant());
            case "UnlockedEvent": return Simple("unlocked");
            case "PinnedEvent": return Simple("pinned");
            case "UnpinnedEvent": return Simple("unpinned");
            case "TransferredEvent": return Simple("transferred", node.TryGetProperty("fromRepository", out var from) && from.ValueKind == JsonValueKind.Object ? Text(from, "nameWithOwner") : "");
            case "ReviewRequestedEvent": return Simple("review-requested", Login(node, "requestedReviewer"));
            case "MergedEvent": return Simple("merged", Text(node, "mergeRefName"));
            case "ReadyForReviewEvent": return Simple("ready");
            case "ConvertToDraftEvent": return Simple("draft");
            case "HeadRefForcePushedEvent": return Simple("force-pushed");
            case "HeadRefDeletedEvent": return Simple("branch-deleted", Text(node, "headRefName"));
            case "PullRequestReview":
                var comments = node.GetProperty("comments").GetProperty("nodes").EnumerateArray().Select(c => new ForgeReviewComment(Text(c, "path"), Text(c, "body"))).ToList();
                return new("review", Author(node), at, Text(node, "body"), Text(node, "state") switch
                {
                    "APPROVED" => "approved",
                    "CHANGES_REQUESTED" => "changes-requested",
                    "DISMISSED" => "dismissed",
                    _ => "commented"
                }, "", comments)
                { AvatarUrl = AvatarOf(node, "author") };
            case "PullRequestCommit":
                var commit = node.GetProperty("commit");
                var who = commit.GetProperty("author").TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") : Text(commit.GetProperty("author"), "name");
                return new("commit", who, Text(commit, "authoredDate"), Text(commit, "messageHeadline"), Text(commit, "oid") is { Length: >= 7 } oid ? oid[..7] : "")
                { AvatarUrl = Text(commit.GetProperty("author"), "avatarUrl") };
            default: return null;
        }
    }

    /// <summary>What GitHub's <c>GitSignatureState</c> lets the tab say: verified, unverified, or nothing for an unsigned commit, a check GitHub could not finish and any value this version does not know.</summary>
    internal static string SignatureState(string state) => state switch
    {
        "VALID" => "verified",
        "BAD_CERT" or "BAD_EMAIL" or "EXPIRED_KEY" or "INVALID" or "MALFORMED_SIG" or "NOT_SIGNING_KEY" or "NO_USER" or "OCSP_REVOKED"
            or "UNKNOWN_KEY" or "UNKNOWN_SIG_TYPE" or "UNVERIFIED_EMAIL" => "unverified",
        _ => ""
    };

    /// <summary>Whether this clone holds the commit, asked when its link is clicked: it opens in the app if so and on github.com if not.</summary>
    public async Task<ForgeCommitFound> HasCommitAsync(string directory, string sha, CancellationToken ct)
    {
        if (!FullSha().IsMatch(sha)) return new(false);
        try { return new((await run("git", directory, ["cat-file", "-e", sha + "^{commit}"], TimeSpan.FromSeconds(5), GhEnvironment, ct)).ExitCode == 0); }
        catch (Exception error) when (IsExpected(error)) { return new(false); }
    }

    private static string Login(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, "login") : "";

    private static string Author(JsonElement node) =>
        node.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object ? Text(author, "login") : "ghost";

    private static string State(JsonElement node) => Text(node, "state") switch { "OPEN" => "open", "MERGED" => "merged", _ => "closed" };

    private static IReadOnlyList<ForgeLabel> Labels(JsonElement node) =>
        node.TryGetProperty("labels", out var labels) ? [.. labels.GetProperty("nodes").EnumerateArray().Select(l => new ForgeLabel(Text(l, "name"), Text(l, "color")))] : [];

    private static IReadOnlyList<string> Names(JsonElement node, string list, string property) =>
        node.TryGetProperty(list, out var items) ? [.. items.GetProperty("nodes").EnumerateArray().Select(i => Text(i, property))] : [];

    private static string Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Bool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Trim(string error, string fallback) => GitHubAccess.Plain(error, fallback);

    private static bool IsExpected(Exception error) => error is IOException or TimeoutException or Win32Exception or JsonException or KeyNotFoundException or InvalidOperationException;

    private static string Describe(Exception error) => error switch
    {
        Win32Exception => GitHubAccess.NotInstalled,
        TimeoutException => "GitHub did not answer in time.",
        JsonException or KeyNotFoundException or InvalidOperationException => "GitHub answered in a form this version does not read.",
        _ => error.Message
    };

    private static ForgeList Empty(string repo, string problem) => new(false, "", repo, [], 0, 0, false, problem);

    private static ForgeDetail Failed(ForgeDetailParams p, string problem) =>
        new(false, "", "", p.Kind, p.Number, "", "open", false, "", "", "", "", [], [], null, [], false, null, problem);

    [GeneratedRegex("^([0-9a-f]{40}|[0-9a-f]{64})$")]
    private static partial Regex FullSha();

    [GeneratedRegex(@"(^|\s)-?(is|state):(open|closed|merged)(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex StateQualifiers();

    private const string Common = "number title state url createdAt updatedAt closedAt author { login avatarUrl(size: 48) ... on User { name } } labels(first: 10) { nodes { name color } } assignees(first: 10) { nodes { login avatarUrl(size: 48) } } comments { totalCount }";
    private const string PullList = "isDraft reviewDecision commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }";

    private const string ListQuery = "query($q: String!, $open: String!, $closed: String!, $first: Int!, $owner: String!, $name: String!) { "
        + "list: search(query: $q, type: ISSUE, first: $first) { pageInfo { hasNextPage } nodes { __typename ... on Issue { " + Common + " } ... on PullRequest { " + Common + " " + PullList + " } } } "
        + "labels: repository(owner: $owner, name: $name) { labels(first: 100) { nodes { name color } } } "
        + "open: search(query: $open, type: ISSUE) { issueCount } closed: search(query: $closed, type: ISSUE) { issueCount } }";

    /// <summary>Events both timelines have. Every spread here must be a member of both IssueTimelineItems and PullRequestTimelineItems (checked against GitHubTimelineSchema).</summary>
    internal const string SharedEvents = "... on IssueComment { databaseId author { login avatarUrl(size: 48) } createdAt body authorAssociation } "
        + "... on LabeledEvent { actor { login avatarUrl(size: 48) } createdAt label { name color } } ... on UnlabeledEvent { actor { login avatarUrl(size: 48) } createdAt label { name color } } "
        + "... on ClosedEvent { actor { login avatarUrl(size: 48) } createdAt } ... on ReopenedEvent { actor { login avatarUrl(size: 48) } createdAt } "
        + "... on AssignedEvent { actor { login avatarUrl(size: 48) } createdAt assignee { ... on User { login } } } ... on UnassignedEvent { actor { login avatarUrl(size: 48) } createdAt assignee { ... on User { login } } } "
        + "... on RenamedTitleEvent { actor { login avatarUrl(size: 48) } createdAt previousTitle currentTitle } ... on MilestonedEvent { actor { login avatarUrl(size: 48) } createdAt milestoneTitle } "
        + "... on ReferencedEvent { actor { login avatarUrl(size: 48) } createdAt isCrossRepository commitRepository { nameWithOwner } commit { oid abbreviatedOid messageHeadline messageBody url signature { state } } } "
        + "... on DemilestonedEvent { actor { login avatarUrl(size: 48) } createdAt milestoneTitle } "
        + "... on ConnectedEvent { actor { login avatarUrl(size: 48) } createdAt subject { ... on Issue { number title } ... on PullRequest { number title } } } "
        + "... on DisconnectedEvent { actor { login avatarUrl(size: 48) } createdAt subject { ... on Issue { number title } ... on PullRequest { number title } } } "
        + "... on MarkedAsDuplicateEvent { actor { login avatarUrl(size: 48) } createdAt canonical { ... on Issue { number title } ... on PullRequest { number title } } } "
        + "... on LockedEvent { actor { login avatarUrl(size: 48) } createdAt lockReason } ... on UnlockedEvent { actor { login avatarUrl(size: 48) } createdAt } "
        + "... on PinnedEvent { actor { login avatarUrl(size: 48) } createdAt } ... on UnpinnedEvent { actor { login avatarUrl(size: 48) } createdAt } "
        + "... on TransferredEvent { actor { login avatarUrl(size: 48) } createdAt fromRepository { nameWithOwner } } "
        + "... on CrossReferencedEvent { actor { login avatarUrl(size: 48) } createdAt source { ... on Issue { number title } ... on PullRequest { number title } } } ";

    /// <summary>Events only a pull request timeline has (PullRequestTimelineItems, not IssueTimelineItems).</summary>
    internal const string PullEvents = "... on ReviewRequestedEvent { actor { login avatarUrl(size: 48) } createdAt requestedReviewer { ... on User { login } } } "
        + "... on MergedEvent { actor { login avatarUrl(size: 48) } createdAt mergeRefName } ... on ReadyForReviewEvent { actor { login avatarUrl(size: 48) } createdAt } ... on ConvertToDraftEvent { actor { login avatarUrl(size: 48) } createdAt } "
        + "... on HeadRefForcePushedEvent { actor { login avatarUrl(size: 48) } createdAt } ... on HeadRefDeletedEvent { actor { login avatarUrl(size: 48) } createdAt headRefName } "
        + "... on PullRequestReview { author { login avatarUrl(size: 48) } createdAt state body comments(first: 50) { nodes { path body } } } "
        + "... on PullRequestCommit { commit { oid messageHeadline authoredDate author { name avatarUrl(size: 48) user { login } } } } ";

    internal const string IssueEvents = SharedEvents;

    private const string TimelineHead = "timelineItems(first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { __typename ";

    internal const string IssueTimelineQuery = "query($owner: String!, $name: String!, $number: Int!, $after: String) { repository(owner: $owner, name: $name) { issueOrPullRequest(number: $number) { __typename "
        + "... on Issue { " + TimelineHead + IssueEvents + "} } } } } }";

    internal const string PullTimelineQuery = "query($owner: String!, $name: String!, $number: Int!, $after: String) { repository(owner: $owner, name: $name) { issueOrPullRequest(number: $number) { __typename "
        + "... on PullRequest { " + TimelineHead + SharedEvents + PullEvents + "} } } } } }";

    private const string HeadQuery = "query($owner: String!, $name: String!, $number: Int!) { viewer { login avatarUrl(size: 48) } repository(owner: $owner, name: $name) { issueOrPullRequest(number: $number) { __typename "
        + "... on Issue { " + Common + " body milestone { title } } "
        + "... on PullRequest { " + Common + " " + PullList + " body milestone { title } baseRefName headRefName additions deletions changedFiles mergeStateStatus "
        + "commits(last: 1) { nodes { commit { statusCheckRollup { state contexts(first: 50) { nodes { __typename ... on CheckRun { name conclusion status } ... on StatusContext { context state } } } } } } } } } } }";
}