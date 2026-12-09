using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// Writes (comment, close, reopen, new issue, edit, review, merge, new pull request) and the pull request's files, commits and merge facts.
/// Only a click in the UI reaches a write; the body is JSON built here, so user text never becomes a command-line flag.
/// </summary>
public sealed partial class GiteaBrowser
{
    /// <summary>The longest text sent as one argument; a longer comment or description is refused with a clear line.</summary>
    internal const int MaxText = 60_000;

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) { writer.WriteStartObject(); write(writer); writer.WriteEndObject(); }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public async Task<ForgePostResult> PostAsync(string directory, ForgePostParams p, CancellationToken ct)
    {
        ForgeEvent? posted = null;
        try
        {
            var body = p.Body.Trim();
            if (p.Action == "comment" && body.Length == 0) return new(false, "Write a comment first.");
            if (body.Length > MaxText) return new(false, "The comment is too long to send from here.");
            if (p.Action is not ("comment" or "close" or "reopen")) return new(false, "Gitea cannot do that here.");
            var target = await TargetAsync(directory, p.Remote, ct);
            var number = p.Number.ToString(CultureInfo.InvariantCulture);
            if (body.Length > 0)
            {
                var answer = await WriteAsync(directory, target, "POST", $"{target.Api}/issues/{number}/comments", Json(w => w.WriteString("body", body)), ct);
                using var json = JsonDocument.Parse(answer.Body);
                var root = json.RootElement;
                posted = new("comment", Login(root, "user"), Text(root, "created_at"), Text(root, "body"), "") { Id = Long(root, "id").ToString(CultureInfo.InvariantCulture), AvatarUrl = Person(root, "user")?.AvatarUrl ?? "" };
            }
            if (p.Action is "close" or "reopen")
            {
                var state = p.Action == "close" ? "closed" : "open";
                try { await WriteAsync(directory, target, "PATCH", $"{target.Api}/issues/{number}", Json(w => w.WriteString("state", state)), ct); }
                catch (Exception error) when (IsExpected(error))
                {
                    return new(false, (posted is null ? "" : "The comment was posted, but the state did not change. ") + Describe(error), posted);
                }
                await ForgetListsAsync(directory, p.Remote, p.Kind == ForgeMethods.Changes ? "list:changes" : "list:issues");
                return new(true, null, posted, state);
            }
            return new(true, null, posted);
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The comment may have been posted. Refresh before you try again.", posted); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error), posted); }
    }

    /// <summary>
    /// Makes one issue. Gitea takes labels by id, so the names are looked up in the repository's labels; a name it does not have is reported, not
    /// sent. Labels and assignees are sent only by an account with write access (Gitea refuses or drops them otherwise).
    /// </summary>
    public async Task<ForgeCreateIssueResult> CreateIssueAsync(string directory, ForgeCreateIssueParams p, CancellationToken ct)
    {
        try
        {
            var title = p.Title.Trim();
            if (title.Length == 0) return new(false, "Write a title first.");
            if (p.Body.Length > MaxText) return new(false, "The description is too long to send from here.");
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct);
            if (!repo.Issues) return new(false, "Issues are turned off for this repository.");
            if (repo.Archived) return new(false, "This repository is archived. It is read-only, so it cannot take new issues.");
            var wantedLabels = Clean(p.Labels);
            var wantedPeople = Clean(p.Assignees);
            var ids = repo.CanPush ? wantedLabels.Select(name => repo.Labels.FirstOrDefault(l => string.Equals(l.Label.Name, name, StringComparison.OrdinalIgnoreCase)).Id).Where(id => id > 0).ToList() : [];
            var people = repo.CanPush ? wantedPeople : [];
            var body = Json(w =>
            {
                w.WriteString("title", title);
                w.WriteString("body", p.Body.TrimEnd());
                if (ids.Count > 0) { w.WriteStartArray("labels"); foreach (var id in ids) w.WriteNumberValue(id); w.WriteEndArray(); }
                if (people.Count > 0) { w.WriteStartArray("assignees"); foreach (var login in people) w.WriteStringValue(login); w.WriteEndArray(); }
            });
            var answer = await WriteAsync(directory, target, "POST", target.Api + "/issues", body, ct);
            await ForgetListsAsync(directory, p.Remote, "list:issues");
            try
            {
                using var json = JsonDocument.Parse(answer.Body);
                var item = Item(json.RootElement);
                var missingLabels = wantedLabels.Where(w => !item.Labels.Any(l => string.Equals(l.Name, w, StringComparison.OrdinalIgnoreCase))).ToList();
                var missingPeople = wantedPeople.Where(w => !item.Assignees.Any(a => string.Equals(a.Login, w, StringComparison.OrdinalIgnoreCase))).ToList();
                string? note = null;
                if (missingLabels.Count + missingPeople.Count > 0)
                {
                    var parts = new List<string>();
                    if (missingLabels.Count > 0) parts.Add((missingLabels.Count == 1 ? "label " : "labels ") + string.Join(", ", missingLabels));
                    if (missingPeople.Count > 0) parts.Add((missingPeople.Count == 1 ? "assignee " : "assignees ") + string.Join(", ", missingPeople));
                    note = "Not applied: " + string.Join(" and ", parts) + ". " + (repo.CanPush ? "Gitea did not set them." : "Your account needs write access to set them.") + " Set them on Gitea.";
                }
                return new(true, null, item) { Note = note };
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return new(true, "The issue was created, but Gitea's answer could not be read. Open the Issues list to find it.");
            }
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The issue may have been created. Check the Issues list before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error)); }
    }

    private static List<string> Clean(IReadOnlyList<string>? names) => [.. (names ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>People Gitea lists as assignable here, for the New issue form.</summary>
    public async Task<ForgeAssignees> AssigneesAsync(string directory, ForgeAssigneesParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct);
            return new([.. repo.Assignees.Take(100)]);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], Describe(error)); }
    }

    private async Task ForgetListsAsync(string directory, string remote, string group)
    {
        try { await answers.ForgetAsync(cache is null ? null : await ScopeAsync(directory, remote, CancellationToken.None), group); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Changes the title and description of an issue or pull request (<c>PATCH /issues/{n}</c>, which Gitea serves for both).</summary>
    public async Task<GiteaWriteResult> EditAsync(string directory, GiteaEditParams p, CancellationToken ct)
    {
        try
        {
            var title = p.Title.Trim();
            if (title.Length == 0) return new(false, "Write a title first.");
            if (p.Body.Length > MaxText) return new(false, "The description is too long to send from here.");
            var target = await TargetAsync(directory, p.Remote, ct);
            await WriteAsync(directory, target, "PATCH", $"{target.Api}/issues/{p.Number.ToString(CultureInfo.InvariantCulture)}", Json(w => { w.WriteString("title", title); w.WriteString("body", p.Body.TrimEnd()); }), ct);
            await ForgetListsAsync(directory, p.Remote, p.Kind == ForgeMethods.Changes ? "list:changes" : "list:issues");
            return new(true);
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The change may have been saved. Refresh before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error)); }
    }

    /// <summary>Submits a review: approve, request changes, or comment (Gitea's <c>APPROVED</c>, <c>REQUEST_CHANGES</c>, <c>COMMENT</c>).</summary>
    public async Task<GiteaWriteResult> ReviewAsync(string directory, GiteaReviewParams p, CancellationToken ct)
    {
        try
        {
            var kind = p.Event switch { "approve" => "APPROVED", "request-changes" => "REQUEST_CHANGES", "comment" => "COMMENT", _ => "" };
            if (kind.Length == 0) return new(false, "Not a review: " + p.Event);
            var body = p.Body.Trim();
            if (kind != "APPROVED" && body.Length == 0) return new(false, "Write what the review says first.");
            if (body.Length > MaxText) return new(false, "The review is too long to send from here.");
            var target = await TargetAsync(directory, p.Remote, ct);
            await WriteAsync(directory, target, "POST", $"{target.Api}/pulls/{p.Number.ToString(CultureInfo.InvariantCulture)}/reviews", Json(w => { w.WriteString("event", kind); w.WriteString("body", body); }), ct);
            return new(true);
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The review may have been posted. Refresh before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error)); }
    }

    /// <summary>What the merge box shows: the repository's allowed merge styles and default, and whether this pull request can merge now.</summary>
    public async Task<GiteaMergeInfo> MergeInfoAsync(string directory, GiteaPullParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct, fresh: true);
            var answer = await ApiAsync(directory, target, $"{target.Api}/pulls/{p.Number.ToString(CultureInfo.InvariantCulture)}", ct);
            using var json = JsonDocument.Parse(answer.Body);
            var pr = json.RootElement;
            var head = pr.TryGetProperty("head", out var h) ? h : default;
            var baseRef = pr.TryGetProperty("base", out var b) ? b : default;
            var same = Long(head, "repo_id") == Long(baseRef, "repo_id");
            var conflicts = !Bool(pr, "mergeable");
            string? blocked = Bool(pr, "merged") ? "This pull request is merged."
                : Text(pr, "state") == "closed" ? "This pull request is closed. Reopen it to merge."
                : !repo.CanPush ? "Your account cannot merge here. It needs write access to the base branch."
                : repo.MergeStyles.Count == 0 ? "This repository allows no merge style."
                : Bool(pr, "draft") ? "This pull request is marked as a work in progress. Remove the prefix from the title to merge."
                : conflicts ? "This branch has conflicts that must be resolved, or Gitea is still checking."
                : null;
            var style = repo.MergeStyles.Contains(repo.DefaultMergeStyle) ? repo.DefaultMergeStyle : repo.MergeStyles.FirstOrDefault() ?? "";
            return new(blocked is null, repo.MergeStyles, style, Text(head, "sha"), repo.DeleteBranchDefault, blocked) { Conflicts = conflicts, HeadBranch = Text(head, "ref"), SameRepository = same };
        }
        catch (Exception error) when (IsExpected(error)) { return new(false, [], "", "", false, null, Describe(error)); }
    }

    /// <summary>
    /// Merges with one of the allowed styles, bound to the head the user saw (<c>head_commit_id</c>, so a push since then refuses the merge).
    /// Gitea's answers: 405 not mergeable now, 409 the head moved.
    /// </summary>
    public async Task<GiteaWriteResult> MergeAsync(string directory, GiteaMergeParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct);
            if (!repo.MergeStyles.Contains(p.Style)) return new(false, "This repository does not allow that merge style.");
            if (p.Head.Length == 0) return new(false, "The pull request's head is not known. Refresh and try again.");
            var number = p.Number.ToString(CultureInfo.InvariantCulture);
            var answer = await WriteAsync(directory, target, "POST", $"{target.Api}/pulls/{number}/merge", Json(w =>
            {
                w.WriteString("Do", p.Style);
                w.WriteString("head_commit_id", p.Head);
                w.WriteBoolean("delete_branch_after_merge", p.DeleteBranch);
                if (p.Title.Trim().Length > 0) w.WriteString("MergeTitleField", p.Title.Trim());
                if (p.Message.Trim().Length > 0) w.WriteString("MergeMessageField", p.Message.Trim());
            }), ct, 405, 409);
            if (answer.Status == 405) return new(false, Tea.Refusal(405, answer.Body) is var why && why.StartsWith("Gitea answered", StringComparison.Ordinal) ? "Gitea cannot merge this pull request now." : why);
            if (answer.Status == 409) return new(false, "The pull request changed since you looked. Check it again before you merge.");
            await ForgetListsAsync(directory, p.Remote, "list:changes");
            return new(true);
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The pull request may have been merged. Refresh before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error)); }
    }

    /// <summary>
    /// A pull request's changed files with their part of the diff: the file list (<c>/pulls/{n}/files</c>) and the whole diff
    /// (<c>/pulls/{n}.diff</c>), split per file. At most 300 files and 2 MB of diff; the rest is counted, not sent.
    /// </summary>
    public async Task<GiteaFiles> FilesAsync(string directory, GiteaPullParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var number = p.Number.ToString(CultureInfo.InvariantCulture);
            var listed = await PagesAsync(directory, target, $"{target.Api}/pulls/{number}/files", 6, ct);
            var diff = await ApiAsync(directory, target, $"{target.Api}/pulls/{number}.diff", ct, 404);
            var patches = diff.Ok && diff.Body.Length <= 2 << 20 ? SplitDiff(diff.Body) : [];
            var files = listed.Select(f =>
            {
                var name = Text(f, "filename");
                return new GiteaFile(name, Text(f, "status"), Int(f, "additions"), Int(f, "deletions"), patches.GetValueOrDefault(name, "")) { Previous = Text(f, "previous_filename") };
            }).ToList();
            return new(files, 0, diff.Ok && diff.Body.Length > 2 << 20 ? "The diff is too large to show here. Open it on Gitea." : null);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], 0, Describe(error)); }
    }

    /// <summary>Splits a git diff into its files' hunks, keyed by the new path (the old one for a deleted file).</summary>
    internal static Dictionary<string, string> SplitDiff(string diff)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? name = null;
        var text = new StringBuilder();
        var hunks = false;
        void Flush() { if (name is not null) result[name] = text.ToString().TrimEnd('\n'); text.Clear(); hunks = false; }
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                var b = line.LastIndexOf(" b/", StringComparison.Ordinal);
                name = b > 0 ? line[(b + 3)..] : null;
                continue;
            }
            if (name is null) continue;
            if (!hunks)
            {
                if (line.StartsWith("+++ ", StringComparison.Ordinal) && line.Length > 6 && line[4..6] == "b/") name = line[6..];
                if (!line.StartsWith("@@", StringComparison.Ordinal)) continue;
                hunks = true;
            }
            text.Append(line).Append('\n');
        }
        Flush();
        return result;
    }

    /// <summary>A pull request's commits, oldest first (Gitea's Commits tab), without files or verification.</summary>
    public async Task<GiteaCommits> CommitsAsync(string directory, GiteaPullParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var listed = await PagesAsync(directory, target, $"{target.Api}/pulls/{p.Number.ToString(CultureInfo.InvariantCulture)}/commits?stat=false&verification=false&files=false", 4, ct);
            return new([.. listed.Select(c =>
            {
                var commit = c.TryGetProperty("commit", out var inner) ? inner : default;
                var author = commit.TryGetProperty("author", out var a) ? a : default;
                var login = Login(c, "author");
                return new GiteaCommit(Text(c, "sha"), Text(commit, "message").Split('\n')[0], login.Length > 0 ? login : Text(author, "name"), Person(c, "author")?.AvatarUrl ?? "",
                    Text(author, "date"), Text(c, "html_url"));
            })]);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], Describe(error)); }
    }

    /// <summary>The repository's branches (the default first) and this checkout's branch, for the New pull request form.</summary>
    public async Task<GiteaBranches> BranchesAsync(string directory, GiteaBranchesParams p, CancellationToken ct)
    {
        try
        {
            var target = await TargetAsync(directory, p.Remote, ct);
            var repo = await FactsAsync(directory, target, ct);
            var listed = await PagesAsync(directory, target, target.Api + "/branches", 2, ct);
            var names = listed.Select(b => Text(b, "name")).Where(n => n.Length > 0).OrderBy(n => n == repo.DefaultBranch ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal).ToList();
            var current = "";
            try
            {
                var head = await run("git", directory, ["rev-parse", "--abbrev-ref", "HEAD"], TimeSpan.FromSeconds(5), null, ct);
                if (head.ExitCode == 0 && head.Output.Trim() is { Length: > 0 } branch && branch != "HEAD") current = branch;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
            return new(names, repo.DefaultBranch, current);
        }
        catch (Exception error) when (IsExpected(error)) { return new([], "", "", Describe(error)); }
    }

    /// <summary>Opens a pull request from a branch of this repository into another (<c>POST /pulls</c>).</summary>
    public async Task<GiteaCreatePullResult> CreatePullAsync(string directory, GiteaCreatePullParams p, CancellationToken ct)
    {
        try
        {
            var title = p.Title.Trim();
            if (title.Length == 0) return new(false, "Write a title first.");
            if (p.Base.Trim().Length == 0 || p.Head.Trim().Length == 0) return new(false, "Choose both branches first.");
            if (p.Base.Trim() == p.Head.Trim()) return new(false, "These branches are equal. Choose another branch to compare.");
            if (p.Body.Length > MaxText) return new(false, "The description is too long to send from here.");
            var target = await TargetAsync(directory, p.Remote, ct);
            var answer = await WriteAsync(directory, target, "POST", target.Api + "/pulls", Json(w =>
            {
                w.WriteString("base", p.Base.Trim()); w.WriteString("head", p.Head.Trim()); w.WriteString("title", title); w.WriteString("body", p.Body.TrimEnd());
            }), ct, 409, 422);
            if (answer.Status == 409) return new(false, "A pull request between these branches already exists.");
            if (answer.Status == 422) return new(false, Tea.Refusal(422, answer.Body));
            await ForgetListsAsync(directory, p.Remote, "list:changes");
            using var json = JsonDocument.Parse(answer.Body);
            return new(true, null, Int(json.RootElement, "number"), Text(json.RootElement, "html_url"));
        }
        catch (TimeoutException) { return new(false, "Gitea did not answer in time. The pull request may have been created. Check the list before you try again."); }
        catch (Exception error) when (IsExpected(error)) { return new(false, Describe(error)); }
    }
}