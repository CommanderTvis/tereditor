using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Gitea;
using Tereditor.Plugins.Gitea.Host;
using Tereditor.Plugins.Gitea.UI;

namespace Tereditor.Checks;

/// <summary>
/// A fake <c>tea</c>: it answers from answers recorded against a real Gitea 28.4 (<c>Fixtures/gitea/tea-answers.json</c>, keyed by the
/// arguments without the JSON body) and records every call with its body. git and ssh answer for the checkout <c>alice/demo</c>.
/// </summary>
internal sealed class FakeTea
{
    private readonly Dictionary<string, string[]> answers;
    public readonly ConcurrentQueue<(string Tool, string[] Args)> Calls = new();
    public readonly ConcurrentQueue<string> Missing = new();
    public string Origin { get; set; } = "http://alice:secret@127.0.0.1:3300/alice/demo.git";
    public bool Installed { get; set; } = true;
    public Dictionary<string, string[]> Overrides { get; } = new(StringComparer.Ordinal);

    public FakeTea()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "gitea", "tea-answers.json");
        answers = JsonSerializer.Deserialize(File.ReadAllText(path), GiteaFixtureJson.Default.DictionaryStringStringArray)!;
    }

    public static string Key(IReadOnlyList<string> args) => string.Join(' ', args.Where((_, i) => !(i > 0 && args[i - 1] == "-d")));

    /// <summary>The JSON bodies sent to an endpoint, in order.</summary>
    public List<JsonElement> Bodies(string method, string endpoint) =>
        [.. Calls.Where(c => c.Tool == "tea" && c.Args.Contains(method) && c.Args[^1] == endpoint)
            .Select(c => JsonDocument.Parse(c.Args[Array.IndexOf(c.Args, "-d") + 1]).RootElement.Clone())];

    public ValueTask<RepoHostToolResult> Run(string tool, string directory, IReadOnlyList<string> args, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        Calls.Enqueue((tool, [.. args]));
        if (tool == "git")
            return ValueTask.FromResult(args switch
            {
                ["remote", "get-url", "origin"] => new RepoHostToolResult(0, Origin + "\n", ""),
                ["remote", "get-url", _] => new RepoHostToolResult(2, "", "error: No such remote"),
                ["rev-parse", ..] => new RepoHostToolResult(0, "fix\n", ""),
                ["cat-file", ..] => new RepoHostToolResult(0, "", ""),
                _ => new RepoHostToolResult(1, "", "unexpected git call"),
            });
        if (tool == "ssh") return ValueTask.FromResult(new RepoHostToolResult(0, args[^1] == "forge" ? "hostname 127.0.0.1\nport 22\n" : "hostname " + args[^1] + "\n", ""));
        if (tool != "tea") return ValueTask.FromResult(new RepoHostToolResult(1, "", "unexpected tool " + tool));
        if (!Installed) throw new Win32Exception(2, "No such file or directory");
        var key = Key(args);
        if (Overrides.TryGetValue(key, out var forced) || answers.TryGetValue(key, out forced))
            return ValueTask.FromResult(new RepoHostToolResult(int.Parse(forced[0], System.Globalization.CultureInfo.InvariantCulture), forced[1], forced[2]));
        Missing.Enqueue(key);
        return ValueTask.FromResult(new RepoHostToolResult(0, "{\"message\":\"not recorded\"}", "HTTP/1.1 404 Not Found\nContent-Type: application/json\n"));
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string[]>))]
internal sealed partial class GiteaFixtureJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>A plugin UI context whose requests run the real Gitea host half over <see cref="FakeTea"/>.</summary>
public class GiteaFakeContext : DispatchProxy
{
    internal GiteaBrowser? Browser;
    public PluginDocumentRegistration? Documents;
    public RepoHostUIRegistration? RepoHost;
    public readonly ConcurrentQueue<string> Opened = new();
    public readonly ConcurrentQueue<string> Notes = new();
    public readonly ConcurrentQueue<string> Methods = new();
    private const string Directory = "/checkout";

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        switch (method.Name)
        {
            case "Settings": return Activator.CreateInstance(method.GetGenericArguments()[0]);
            case "Document": Documents = (PluginDocumentRegistration)args![0]!; return null;
            case "RepoHostUI": RepoHost = (RepoHostUIRegistration)args![0]!; return null;
            case "OpenDocumentAsync": Opened.Enqueue(args![1] + ":" + args[2]); return ValueTask.CompletedTask;
            case "Notify": Notes.Enqueue(args![1] + " " + args[2]); return null;
            case "get_Id": return GiteaContract.Id;
            case "RequestAsync":
                Methods.Enqueue(((PluginMethodSpec)args![0]!).Name);
                return Activator.CreateInstance(method.ReturnType, Answer(args[1]!, (CancellationToken)args[2]!));
        }
        return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private object Answer(object request, CancellationToken ct)
    {
        var b = Browser!;
        return request switch
        {
            ForgeRemotesParams => Task.FromResult(new ForgeRemotes([new("origin", "alice/demo", "127.0.0.1") { WebRoot = "http://127.0.0.1:3300" }])),
            ForgeSignInQuery => Task.FromResult(new ForgeSignIn(true, "local: Signed in as alice")),
            ForgeListParams p => b.ListAsync(Directory, p, ct),
            ForgeDetailParams p => b.DetailAsync(Directory, p, ct),
            ForgeViewParams p => b.ViewAsync(Directory, p, ct),
            ForgeInfoParams p => b.InfoAsync(Directory, p.Remote, 60, ct),
            ForgePostParams p => b.PostAsync(Directory, p, ct),
            ForgeCreateIssueParams p => b.CreateIssueAsync(Directory, p, ct),
            ForgeAssigneesParams p => b.AssigneesAsync(Directory, p, ct),
            ForgeLogParams p => b.LogAsync(Directory, p, ct),
            ForgeCacheQuery => Task.FromResult(new ForgeCacheSize(0)),
            ForgeAvatarQuery => Task.FromResult(new ForgeAvatarData(null)),
            ForgeCommitQuery p => b.HasCommitAsync(Directory, p.Sha, ct),
            GiteaLoginsQuery => b.LoginsAsync(ct),
            GiteaPullParams p when Methods.Last() == "files" => b.FilesAsync(Directory, p, ct),
            GiteaPullParams p when Methods.Last() == "commits" => b.CommitsAsync(Directory, p, ct),
            GiteaPullParams p => b.MergeInfoAsync(Directory, p, ct),
            GiteaMergeParams p => b.MergeAsync(Directory, p, ct),
            GiteaEditParams p => b.EditAsync(Directory, p, ct),
            GiteaReviewParams p => b.ReviewAsync(Directory, p, ct),
            GiteaBranchesParams p => b.BranchesAsync(Directory, p, ct),
            GiteaCreatePullParams p => b.CreatePullAsync(Directory, p, ct),
            _ => throw new InvalidOperationException("Unexpected request " + request.GetType().Name),
        };
    }
}

/// <summary>
/// The Gitea plugin over a fake tea with answers recorded from a real Gitea: which remotes it takes, how it reads tea's answers, what it maps
/// them to, what every write sends, and its screens in Gitea's words.
/// </summary>
internal static class GiteaChecks
{
    private const string Checkout = "/checkout";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunHost()
    {
        Matching();
        await Tea();
        await Reads();
        await Writes();
        await Refusals();
        Console.WriteLine("PASS Gitea host: tea logins pick remotes strictly, answers come from tea api's status lines, reads map Gitea's API onto the Forge records, and writes send only JSON bodies to built endpoints");
    }

    private static void Matching()
    {
        TeaLogin sub = new("sub", "https://git.example.com:8443/code", "git.example.com:2222", "ann", false);
        TeaLogin home = new("home", "https://gitea.example.org", "", "ann", true);
        TeaLogin same = new("other", "https://gitea.example.org", "", "bob", false);
        IReadOnlyList<TeaLogin> logins = [sub, same, home];
        string? Alias(string host) => host == "forge" ? "git.example.com" : null;
        string Who(string url) => GiteaRemotes.Match(url, logins, Alias) is { } t ? t.Login.Name + " " + t.Slug + " " + t.WebRoot : "none";
        var cases = new (string Url, string Expected)[]
        {
            ("https://git.example.com:8443/code/o/r.git", "sub o/r https://git.example.com:8443/code"),
            ("https://ann:secret@git.example.com:8443/code/o/r", "sub o/r https://git.example.com:8443/code"),
            ("https://git.example.com/code/o/r.git", "none"),
            ("http://git.example.com:8443/code/o/r.git", "none"),
            ("https://git.example.com:8443/o/r.git", "none"),
            ("https://git.example.com:8443/code/o/r/extra", "none"),
            ("https://evil.example/git.example.com:8443/code/o/r", "none"),
            ("ssh://git@git.example.com:2222/o/r.git", "sub o/r https://git.example.com:8443/code"),
            ("git@git.example.com:o/r.git", "sub o/r https://git.example.com:8443/code"),
            ("git@forge:o/r.git", "sub o/r https://git.example.com:8443/code"),
            ("git@unknown.example:o/r.git", "none"),
            ("https://gitea.example.org/o/r", "home o/r https://gitea.example.org"),
            ("https://github.com/o/r.git", "none"),
            ("--upload-pack=x", "none"),
        };
        foreach (var (url, expected) in cases)
            Require(Who(url) == expected, "Remote " + url + " matched " + Who(url) + ", expected " + expected);
        Require(!GiteaRemotes.Describe("https://ann:secret@git.example.com/o/r").Contains("secret", StringComparison.Ordinal), "A remote's description leaves out its user info");
        Require(GiteaLinks.Parse("https://git.example.com:8443/code", "https://git.example.com:8443/code/o/r/pulls/12", "o/r") is ("change:12", _)
            && GiteaLinks.Parse("https://git.example.com:8443/code", "https://git.example.com:8443/code/o/r/actions/runs/7", "o/r") is ("run:7", _)
            && GiteaLinks.Parse("https://git.example.com:8443/code", "https://git.example.com:8443/o/r/issues/3", "o/r") is null
            && GiteaLinks.Parse("https://git.example.com:8443/code", "https://evil.example/code/o/r/issues/3", "o/r") is null,
            "Gitea's links under the server's root open as tabs; others do not");
        Require(GiteaAvatarUrl.Normalize("https://gitea.example.org/avatars/abc", h => h == "gitea.example.org") is { } a && a.Query.Contains("size=", StringComparison.Ordinal)
            && GiteaAvatarUrl.Normalize("https://evil.example/avatars/abc", h => h == "gitea.example.org") is null
            && GiteaAvatarUrl.Normalize("http://gitea.example.org/avatars/abc", h => h == "gitea.example.org") is null,
            "Avatars come only over https from a login's host or a known avatar service");
    }

    private static async Task Tea()
    {
        var fake = new FakeTea();
        var tea = new Tea(fake.Run);
        var logins = await tea.LoginsAsync(Checkout, CancellationToken.None);
        Require(logins.Count == 2 && logins.Any(l => l is { Name: "local", Default: true, User: "alice" }), "tea's logins are read from its JSON list: " + string.Join(", ", logins));
        var missing = await tea.ApiAsync(Checkout, "local", "/repos/alice/demo/issues/999", CancellationToken.None, allow: [404]);
        Require(missing.Status == 404, "A 404 from tea api, which exits 0, is read from its header lines: " + missing.Status);
        var refused = await Throws<TeaException>(() => tea.ApiAsync(Checkout, "local", "/repos/alice/demo/issues/999", CancellationToken.None));
        Require(refused.Status == 404, "A status that is not allowed throws with the status");
        var total = await tea.ApiAsync(Checkout, "local", "/repos/alice/demo/issues?type=issues&state=open&limit=1&page=1", CancellationToken.None);
        Require(total.Total == 1, "X-Total-Count gives a list's count: " + total.Total);
        foreach (var bad in new[] { "//evil.example/x", "https://evil.example/x", "repos/x" })
            await Throws<ArgumentException>(() => tea.ApiAsync(Checkout, "local", bad, CancellationToken.None));
        await Throws<TeaException>(() => tea.ApiAsync(Checkout, "--token=x", "/user", CancellationToken.None));
        Require(fake.Calls.Where(c => c.Tool == "tea" && c.Args[0] == "api").All(c => c.Args[1] == "--login" && !c.Args.Contains("-f") && !c.Args.Contains("-F")),
            "Every tea api call names its login and sends no -f or -F fields");
        fake.Overrides["api --login local --include /user"] = ["1", "", "Error: token abc123def secret; Authorization: token zzz; https://ann:pw@x.example/"];
        var scrubbed = await Throws<TeaException>(() => tea.ApiAsync(Checkout, "local", "/user", CancellationToken.None));
        Require(!scrubbed.Message.Contains("abc123def", StringComparison.Ordinal) && !scrubbed.Message.Contains("zzz", StringComparison.Ordinal) && !scrubbed.Message.Contains("pw@", StringComparison.Ordinal),
            "tea's error text loses anything that looks like a token or user info: " + scrubbed.Message);
        var gone = new FakeTea { Installed = false };
        var none = await Throws<TeaException>(() => new Tea(gone.Run).LoginsAsync(Checkout, CancellationToken.None));
        Require(none.Message.Contains("tea login add", StringComparison.Ordinal) && none.Message.Contains("gitea.com/gitea/tea", StringComparison.Ordinal), "No tea says how to get it: " + none.Message);
    }

    private static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static (FakeTea Fake, GiteaBrowser Browser, GiteaProvider Provider) Make()
    {
        var fake = new FakeTea();
        var remotes = new GiteaRemotes(fake.Run, new Tea(fake.Run));
        var browser = new GiteaBrowser(fake.Run, remotes);
        return (fake, browser, new GiteaProvider(fake.Run, remotes, browser));
    }

    private static async Task Reads()
    {
        var (fake, browser, provider) = Make();
        var ct = CancellationToken.None;
        var open = await browser.ListAsync(Checkout, new("w", "issues", "is:open"), ct);
        Require(open.Problem is null && open is { Open: 1, Closed: 1, Repo: "alice/demo" } && open.Items is [{ Number: 1, Title: "Crash on start", Milestone: "v1.0" } item]
            && item.Labels is [{ Name: "bug", Description: "Something is broken" }] && item.Assignees is [{ Login: "bob" }], "The open issues map with counts, labels, milestone and assignees: " + open.Problem);
        Require(open.Choices.Any(c => c is { Key: "milestone", Options: ["v1.0"] }) && open.Choices.Any(c => c.Key == "assignee" && c.Options.Contains("bob")), "The list offers Gitea's Milestone and Assignee choices");
        Require(open.RepoLabels.Any(l => l is { Name: "kind/feature", Exclusive: true }), "Scoped labels keep their exclusive flag");
        var bug = await browser.ListAsync(Checkout, new("w", "issues", "is:open label:bug"), ct);
        Require(bug.Items.Count == 1 && fake.Calls.Any(c => c.Args[^1].EndsWith("&labels=bug", StringComparison.Ordinal)), "label: becomes Gitea's labels parameter");
        var pulls = await browser.ListAsync(Checkout, new("w", "changes", "is:open"), ct);
        Require(pulls.Items.Select(i => (i.Number, i.Draft)).SequenceEqual([(4, true), (3, false)]), "Pull requests list, a WIP: title as a draft: " + string.Join(", ", pulls.Items.Select(i => i.Number + "/" + i.Draft)));

        var pull = await browser.DetailAsync(Checkout, new("w", "changes", 3), ct);
        Require(pull.Problem is null && pull.Change is { BaseRef: "main", HeadRef: "feature", Commits: 1 } && pull.Milestone == "v1.0", "A pull request maps its branches and milestone: " + pull.Problem);
        var kinds = pull.Timeline.Select(e => e.Kind).ToList();
        Require(kinds.Contains("review") && pull.Timeline.First(e => e.Kind == "review").Comments is { Count: > 0 }, "A review carries its inline comments: " + string.Join(", ", kinds));
        Require(pull.Timeline.Any(e => e.Kind == "milestoned" && e.Detail == "v1.0"), "Milestone events map: " + string.Join(", ", kinds));
        var issue = await browser.DetailAsync(Checkout, new("w", "issues", 1), ct);
        Require(issue.Problem is null && issue.Body.Contains("#2", StringComparison.Ordinal) && issue.Assignees.SequenceEqual(["bob"]), "An issue maps its body and assignees");

        var runs = await browser.ViewAsync(Checkout, new("w", "runs", "", []), ct);
        Require(runs.Problem is null && runs.Runs is [{ Id: "6", Group: "CI", GroupId: "ci.yml", Event: "push", State: "success" }, ..] && runs.Filters.Select(f => f.Label).SequenceEqual(["Workflow", "Event", "Status", "Branch", "Actor"]),
            "Runs map with their workflow, and Gitea's filters: " + string.Join(", ", runs.Filters.Select(f => f.Label)));
        var run = await browser.ViewAsync(Checkout, new("w", "runs", "6", []), ct);
        Require(run.Rows is [{ Id: "6", Title: "build" }, { Id: "6/0", Title: "Run echo hello", Indent: 1 }], "A run lists its job and the job's steps");
        var log = await browser.LogAsync(Checkout, new("w", "6"), ct);
        Require(log.Steps.Count > 0 && log.Steps.SelectMany(s => s.Lines).Any(l => l is { Header: true, Text: "Runner Information" }) && log.Steps.SelectMany(s => s.Lines).Any(l => l.Text == "hello"),
            "A job log splits ::group:: sections and keeps the output");
        var parsed = GiteaBrowser.ParseLog("2026-01-01T00:00:00Z ::group::Build\n2026-01-01T00:00:01Z make\n2026-01-01T00:00:02Z ::endgroup::\n2026-01-01T00:00:03Z ::error::It broke\n", "");
        Require(parsed.Steps.SelectMany(s => s.Lines).Any(l => l is { Error: true, Text: "It broke" }), "::error:: lines are errors");

        var releases = await browser.ViewAsync(Checkout, new("w", "releases", "", []), ct);
        Require(releases.Cards is [{ Title: "First", Badge: "Stable" }] && releases.Subtitle.Length == 0 && releases.Summary == "1 release", "Releases map onto cards: " + releases.Summary);
        var labels = await browser.ViewAsync(Checkout, new("w", "labels", "", []), ct);
        Require(labels.Rows.Count == 2 && labels.Summary == "2 labels", "Labels list with their descriptions");
        var milestones = await browser.ViewAsync(Checkout, new("w", "milestones", "", []), ct);
        Require(milestones.Rows is [{ Title: "v1.0", Right: "0% Completed" }] && milestones.Rows[0].Meta.StartsWith("2 Open", StringComparison.Ordinal), "Milestones show Gitea's counts and progress: " + milestones.Rows.FirstOrDefault()?.Meta);
        var notes = await browser.ViewAsync(Checkout, new("w", "notifications", "", []), ct);
        Require(notes.Rows.Count >= 3 && notes.Rows.Any(r => r.Meta == "Pull request"), "Notifications of this repository list");

        var info = await browser.MergeInfoAsync(Checkout, new("w", 3), ct);
        Require(info is { CanMerge: true, DefaultStyle: "merge", Head: "c708b92118a01d437941535a819caada2af5f944" } && info.Styles.SequenceEqual(["merge", "rebase", "rebase-merge", "squash", "fast-forward-only"]),
            "The merge box offers the styles the repository allows: " + string.Join(", ", info.Styles));
        var wip = await browser.MergeInfoAsync(Checkout, new("w", 4), ct);
        Require(wip is { CanMerge: false } && wip.Blocked!.Contains("work in progress", StringComparison.Ordinal), "A WIP pull request cannot be merged: " + wip.Blocked);
        var files = await browser.FilesAsync(Checkout, new("w", 3), ct);
        Require(files.Files.Select(f => (f.Name, f.Status)).SequenceEqual([("a.txt", "changed"), ("b.txt", "added")]) && files.Files[1].Patch.Contains("+new", StringComparison.Ordinal), "Files changed carry their patches");
        var commits = await browser.CommitsAsync(Checkout, new("w", 3), ct);
        Require(commits.Commits is [{ Subject: "Feature: more text", Author: "alice" }], "Commits list");
        var branches = await browser.BranchesAsync(Checkout, new("w"), ct);
        Require(branches is { Default: "main", Current: "fix" } && branches.Names.SequenceEqual(["main", "feature", "fix"]), "Branches list with the default and this checkout's");
        var checks = await provider.CommitChecksAsync(new(Checkout, "http://127.0.0.1:3300/alice/demo.git", "main", "main"), ["a8410c450ae82e0090549aba27f8cae62ed21b3f"], ct);
        Require(checks is [{ State: "success", Passed: 1, Total: 1 }], "Commit status maps onto the branch's checks");
        Require(await provider.FindAsync(new(Checkout, "http://127.0.0.1:3300/alice/demo.git", "fix", "main"), ct) is null, "A pull request on a plain http server is not offered as a link (the contract wants https)");
        Require(fake.Missing.IsEmpty, "Every call the checks make was recorded from the real server: " + string.Join(" | ", fake.Missing));
        Require(fake.Calls.Where(c => c.Tool == "tea").All(c => c.Args[0] is "api" or "login" && !c.Args.Contains("-X")), "Reads send no method");
    }

    private static async Task Writes()
    {
        var (fake, browser, _) = Make();
        var ct = CancellationToken.None;
        var comment = await browser.PostAsync(Checkout, new("w", "issues", 2, "comment", "Hello \"there\"\n-f x"), ct);
        Require(comment.Ok && fake.Bodies("POST", "/repos/alice/demo/issues/2/comments") is [var c] && c.GetProperty("body").GetString() == "Hello \"there\"\n-f x", "A comment sends its text in a JSON body");
        await browser.PostAsync(Checkout, new("w", "issues", 2, "close", ""), ct);
        await browser.PostAsync(Checkout, new("w", "issues", 2, "reopen", ""), ct);
        var states = fake.Bodies("PATCH", "/repos/alice/demo/issues/2").Select(b => b.GetProperty("state").GetString()).ToList();
        Require(states.SequenceEqual(["closed", "open"]), "Close and reopen send the state: " + string.Join(", ", states));
        var edit = await browser.EditAsync(Checkout, new("w", "issues", 2, "New title", "New body"), ct);
        Require(edit.Ok && fake.Bodies("PATCH", "/repos/alice/demo/issues/2")[^1] is var e && e.GetProperty("title").GetString() == "New title" && e.GetProperty("body").GetString() == "New body", "Edit sends title and body");
        var created = await browser.CreateIssueAsync(Checkout, new("w", "Made here", "Body", ["bug"], ["alice"]), ct);
        Require(created.Ok && fake.Bodies("POST", "/repos/alice/demo/issues") is [var n] && n.GetProperty("labels").EnumerateArray().Select(x => x.GetInt64()).SequenceEqual([1L])
            && n.GetProperty("assignees").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["alice"]), "A new issue sends label ids and assignees");
        var review = await browser.ReviewAsync(Checkout, new("w", 4, "comment", "Fine"), ct);
        Require(fake.Bodies("POST", "/repos/alice/demo/pulls/4/reviews") is [var r] && r.GetProperty("event").GetString() == "COMMENT", "A review sends Gitea's event name");
        Require(!review.Ok && review.Problem!.Contains("approve your own pull", StringComparison.Ordinal), "A refused review says what Gitea said: " + review.Problem);
        Require(!(await browser.ReviewAsync(Checkout, new("w", 4, "comment", "  "), ct)).Ok && fake.Bodies("POST", "/repos/alice/demo/pulls/4/reviews").Count == 1, "An empty comment review is not sent");
        var merged = await browser.MergeAsync(Checkout, new("w", 3, "squash", "c708b92118a01d437941535a819caada2af5f944", true, "Squash feature (#3)", "Body"), ct);
        Require(merged.Ok && fake.Bodies("POST", "/repos/alice/demo/pulls/3/merge") is [var m] && m.GetProperty("Do").GetString() == "squash"
            && m.GetProperty("head_commit_id").GetString() == "c708b92118a01d437941535a819caada2af5f944" && m.GetProperty("delete_branch_after_merge").GetBoolean()
            && m.GetProperty("MergeTitleField").GetString() == "Squash feature (#3)", "A merge sends the style, the head it was shown for, the branch choice and the commit text");
        fake.Overrides["api --login local --include -X POST -d /repos/alice/demo/pulls/3/merge"] = ["0", "{\"message\":\"head out of date\"}", "HTTP/1.1 409 Conflict\n"];
        var stale = await browser.MergeAsync(Checkout, new("w", 3, "merge", "0000000000000000000000000000000000000000", false, "", ""), ct);
        Require(!stale.Ok && stale.Problem!.Length > 0, "A merge of a moved branch is refused with a reason");
        Require(!(await browser.MergeAsync(Checkout, new("w", 3, "drop-table", "c708b92118a01d437941535a819caada2af5f944", false, "", ""), ct)).Ok, "An unknown merge style is not sent");
        var exists = await browser.CreatePullAsync(Checkout, new("w", "main", "fix", "Fix", ""), ct);
        Require(!exists.Ok && exists.Problem!.Contains("already exists", StringComparison.Ordinal) && fake.Bodies("POST", "/repos/alice/demo/pulls") is [var p]
            && p.GetProperty("base").GetString() == "main" && p.GetProperty("head").GetString() == "fix", "A new pull request sends base and head; an existing one is named");
        Require(fake.Calls.Where(c => c.Tool == "tea" && c.Args.Contains("-X")).All(c => c.Args[^1].StartsWith("/repos/alice/demo/", StringComparison.Ordinal)), "Writes go only to the matched repository");
    }

    private static async Task Refusals()
    {
        var (fake, browser, provider) = Make();
        fake.Origin = "https://github.com/o/r.git";
        var list = await browser.ListAsync(Checkout, new("w", "issues", "is:open"), CancellationToken.None);
        Require(list.Problem is { } why && why.Contains("tea", StringComparison.Ordinal), "A remote on a host tea has no login for says so: " + list.Problem);
        Require(fake.Calls.Where(c => c.Tool == "tea").All(c => c.Args[0] == "login"), "A remote on an unknown host is never asked about: " + string.Join(" | ", fake.Calls.Select(c => string.Join(' ', c.Args))));
        Require(!provider.Recognizes("https://github.com/o/r.git"), "Another host is not recognized");
        var (fake2, browser2, _) = Make();
        fake2.Overrides["api --login local --include /repos/alice/demo"] = ["0", "{\"message\":\"token is required\"}", "HTTP/1.1 401 Unauthorized\n"];
        var denied = await browser2.ListAsync(Checkout, new("w", "issues", "is:open"), CancellationToken.None);
        Require(denied.Problem is { } no && no.Contains("tea login", StringComparison.Ordinal), "A 401 says to sign in again with tea: " + denied.Problem);
    }

    /// <summary>The screens, run on the headless dispatcher: the real host half answers over the fake tea.</summary>
    internal static void RunUi()
    {
        var (fake, browser, _) = Make();
        var context = DispatchProxy.Create<IPluginUIContext, GiteaFakeContext>();
        var proxy = (GiteaFakeContext)(object)context;
        proxy.Browser = browser;
        new GiteaUI().Activate(context);
        Require(proxy.Documents?.Scheme == GiteaContract.Scheme && proxy.RepoHost?.Forge is not null, "Gitea registers its document scheme and its Forge part");

        var pane = proxy.RepoHost!.Forge!.Create("w", "origin");
        var tabs = pane.GetLogicalDescendants().OfType<Button>().Select(button => ForgeChecks.Words(button).FirstOrDefault(word => word.Length > 0) ?? "").ToList();
        Require(tabs.SequenceEqual(["Issues", "Pull requests", "Actions", "Releases", "Milestones", "Labels", "Notifications", "Settings"]), "The pane lists Gitea's tabs in its order: " + string.Join(", ", tabs));
        NoGitHub(pane, "The pane");

        var issues = Document(proxy, "issues");
        var window = ForgeChecks.Show(issues);
        ForgeChecks.Pump(() => ForgeChecks.Words(issues).Any(w => w.Contains("Crash on start", StringComparison.Ordinal)), "the Gitea issue list");
        var said = ForgeChecks.Words(issues);
        Require(said.Any(w => w.Contains("#1 opened", StringComparison.Ordinal) && w.Contains("by alice", StringComparison.Ordinal)), "Rows read as on Gitea: " + string.Join(" | ", said.Take(40)));
        foreach (var chip in new[] { "Label", "Milestone", "Poster", "Assignee", "Sort" })
            Require(said.Any(w => w.StartsWith(chip, StringComparison.Ordinal)), "The filter bar has " + chip + ": " + string.Join(" | ", said.Take(40)));
        NoGitHub(issues, "The issue list");
        Save(window, "issues");

        var pulls = Document(proxy, "changes");
        window.Content = pulls;
        ForgeChecks.Pump(() => ForgeChecks.Words(pulls).Any(w => w.Contains("Feature: more text", StringComparison.Ordinal)), "the Gitea pull requests");
        Require(ForgeChecks.Named(pulls, "GiteaNewPull") is Button, "The pull request list offers New pull request");
        NoGitHub(pulls, "The pull request list");

        var detail = Document(proxy, "change:3");
        window.Content = detail;
        ForgeChecks.Pump(() => ForgeChecks.Named(detail, "GiteaMergeStart") is Button, "the merge box");
        Require(ForgeChecks.Words(detail).Contains("Create merge commit"), "The merge box names Gitea's default style");
        Click(ForgeChecks.Named(detail, "GiteaMergeStart") as Button);
        ForgeChecks.Pump(() => ForgeChecks.Named(detail, "GiteaMergeConfirm") is Button, "the merge confirmation");
        Require(fake.Bodies("POST", "/repos/alice/demo/pulls/3/merge").Count == 0, "Nothing merges before the confirmation");
        Click(ForgeChecks.Named(detail, "GiteaMergeConfirm") as Button);
        ForgeChecks.Pump(() => fake.Bodies("POST", "/repos/alice/demo/pulls/3/merge").Count == 1, "the merge request");
        var body = fake.Bodies("POST", "/repos/alice/demo/pulls/3/merge")[0];
        Require(body.GetProperty("Do").GetString() == "merge" && body.GetProperty("head_commit_id").GetString() == "c708b92118a01d437941535a819caada2af5f944", "The confirmed merge sends the shown head and style");
        Click(ForgeChecks.Named(detail, "GiteaFilesTab") as Button);
        ForgeChecks.Pump(() => ForgeChecks.Words(detail).Contains("b.txt"), "the files changed");
        Save(window, "pull");
        NoGitHub(detail, "The pull request");

        var runs = Document(proxy, "runs");
        window.Content = runs;
        ForgeChecks.Pump(() => ForgeChecks.Words(runs).Any(w => w.Contains("Add a.txt and CI", StringComparison.Ordinal)), "the Gitea runs");
        NoGitHub(runs, "The runs list");
        Save(window, "runs");

        var milestones = Document(proxy, "milestones");
        window.Content = milestones;
        ForgeChecks.Pump(() => ForgeChecks.Words(milestones).Contains("v1.0"), "the milestones");

        var compare = Document(proxy, "compare");
        window.Content = compare;
        ForgeChecks.Pump(() => ForgeChecks.Named(compare, "GiteaPullBase") is ComboBox { SelectedItem: "main" } && ForgeChecks.Named(compare, "GiteaPullHead") is ComboBox { SelectedItem: "fix" }, "the compare form");
        Require(fake.Bodies("POST", "/repos/alice/demo/pulls").Count == 0, "The compare form sends nothing until Create");
        Save(window, "compare");
        Click(ForgeChecks.Named(compare, "GiteaPullCreate") as Button);
        ForgeChecks.Pump(() => ForgeChecks.Named(compare, "GiteaPullProblem") is TextBlock { IsVisible: true }, "the create answer");
        Require(((TextBlock)ForgeChecks.Named(compare, "GiteaPullProblem")!).Text!.Contains("already exists", StringComparison.Ordinal), "An existing pull request is named");
        window.Close();
        Console.WriteLine("PASS Gitea screens: Gitea's tabs, filter bar and row wording, the merge box with its confirm step, files changed, runs, milestones and the compare form");
    }

    private static void Save(Window window, string name)
    {
        window.Width = 1100; window.Height = 900; window.Background = Tereditor.Plugins.UI.Kit.Ui.Terminal;
        ForgeChecks.Frame(window);
        using var frame = window.CaptureRenderedFrame();
        var path = CheckRoot.Artifact("gitea", name + ".png");
        frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }

    private static void Click(Button? button)
    {
        Require(button is { IsEnabled: true }, "An enabled button is there to click");
        button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    private static Control Document(GiteaFakeContext proxy, string id) => proxy.Documents!.Create(new PluginDocumentProps("w", id, id));

    private static void NoGitHub(Control root, string what)
    {
        var found = ForgeChecks.Words(root).Where(word => word.Contains("GitHub", StringComparison.Ordinal) || word.Contains("gh ", StringComparison.Ordinal)).ToList();
        Require(found.Count == 0, what + " shows GitHub's words: " + string.Join(" | ", found));
    }
}