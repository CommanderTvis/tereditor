using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// The repo hosting provider (H24) for remotes on a tea login's server: recognition from tea's logins only (no unknown host is asked), the
/// branch's pull request for the branch status, create and update, ready, reopen and merge through Gitea's API, the compare link, and commit
/// statuses for the Git Graph. A pull request whose page is not https is left out, as the host requires.
/// </summary>
public sealed class GiteaProvider(ToolRunner run, GiteaRemotes remotes, GiteaBrowser browser) : RepoHostProvider
{
    private readonly Tea tea = new(run);
    private readonly ConcurrentDictionary<string, (CommitChecks? Checks, long Until)> checks = new();
    private long quietUntil;

    public Action<string>? Log { get; init; }

    // Gitea's default prefixes that mark a pull request as a work in progress (setting WORK_IN_PROGRESS_PREFIXES).
    private static readonly string[] WorkInProgress = ["WIP:", "[WIP]"];

    public override bool Recognizes(string remoteUrl) => remotes.Match(remoteUrl) is not null;

    public override async ValueTask<RepoHostSignIn> SignInAsync(CancellationToken cancellationToken)
    {
        var logins = await browser.LoginsAsync(cancellationToken);
        if (logins.Problem is { } problem) return new(false, problem);
        var lines = logins.Logins.Select(l => l.Name + ": " + (l.SignedIn ? l.Detail + " on " + l.Url : "not signed in on " + l.Url + ". " + l.Detail));
        return new(logins.Logins.Any(l => l.SignedIn), string.Join("\n", lines));
    }

    private TeaTarget Target(RepoHostBranch branch) => remotes.Match(branch.RemoteUrl) ?? throw new TeaException("This remote is not on a server tea has a login for.");

    public override async ValueTask<PullRequest?> FindAsync(RepoHostBranch branch, CancellationToken cancellationToken)
    {
        try
        {
            var target = Target(branch);
            var directory = branch.Directory;
            var repo = await browser.FactsAsync(directory, target, cancellationToken);
            JsonElement? found = null;
            foreach (var state in new[] { "open", "all" })
            {
                var listed = await browser.PagesAsync(directory, target, $"{target.Api}/pulls?state={state}&sort=recentupdate", 2, cancellationToken);
                var match = listed.Where(p => p.TryGetProperty("head", out var h) && GiteaBrowser.Text(h, "ref") == branch.Branch && GiteaBrowser.Long(h, "repo_id") == RepoId(p))
                    .OrderByDescending(p => GiteaBrowser.Int(p, "number")).ToList();
                if (match.Count > 0) { found = match[0]; break; }
            }
            if (found is not { } pr) return null;
            var url = GiteaBrowser.Text(pr, "html_url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps) return null;
            var merged = GiteaBrowser.Bool(pr, "merged");
            var stateName = merged ? "merged" : GiteaBrowser.Text(pr, "state") == "closed" ? "closed" : "open";
            var sha = pr.TryGetProperty("head", out var head) ? GiteaBrowser.Text(head, "sha") : "";
            var rollup = "none";
            if (sha.Length > 0)
            {
                var status = await tea.ApiAsync(directory, target.Login.Name, $"{target.Api}/commits/{Uri.EscapeDataString(sha)}/status", cancellationToken, allow: [404]);
                if (status.Ok) { using var json = JsonDocument.Parse(status.Body); rollup = GiteaBrowser.CheckState(GiteaBrowser.Text(json.RootElement, "state")); }
            }
            var methods = repo.MergeStyles.Where(s => s is "merge" or "squash" or "rebase").ToList();
            return new PullRequest(GiteaBrowser.Int(pr, "number"), GiteaBrowser.Text(pr, "title"), url, stateName, GiteaBrowser.Bool(pr, "draft"), rollup, "none",
                stateName != "open" ? "unknown" : GiteaBrowser.Bool(pr, "mergeable") ? "clean" : "conflicting", methods, true);
        }
        catch (Exception error) when (GiteaBrowser.IsExpected(error)) { Log?.Invoke("pull request lookup failed: " + GiteaBrowser.Describe(error)); return null; }
    }

    private static long RepoId(JsonElement pr) => pr.TryGetProperty("base", out var b) ? GiteaBrowser.Long(b, "repo_id") : -1;

    public override async ValueTask<RepoHostOutcome> CreateOrUpdateAsync(RepoHostBranch branch, RepoHostRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var target = Target(branch);
            var existing = await FindAsync(branch, cancellationToken);
            var title = request.Draft && !WorkInProgress.Any(p => request.Title.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? "WIP: " + request.Title : request.Title;
            if (existing is { State: "open" })
            {
                var body = Json(w => { if (request.TitleEdited) w.WriteString("title", title); w.WriteString("body", request.Body); });
                await tea.ApiAsync(branch.Directory, target.Login.Name, $"{target.Api}/pulls/{existing.Number.ToString(CultureInfo.InvariantCulture)}", cancellationToken, "PATCH", body, Tea.Write);
                return new("updated", existing.Url, existing.Number);
            }
            var repo = await browser.FactsAsync(branch.Directory, target, cancellationToken);
            var answer = await tea.ApiAsync(branch.Directory, target.Login.Name, target.Api + "/pulls", cancellationToken, "POST",
                Json(w => { w.WriteString("base", branch.BaseName.Length > 0 ? branch.BaseName : repo.DefaultBranch); w.WriteString("head", branch.Branch); w.WriteString("title", title); w.WriteString("body", request.Body); }), Tea.Write);
            using var json = JsonDocument.Parse(answer.Body);
            return new("created", GiteaBrowser.Text(json.RootElement, "html_url"), GiteaBrowser.Int(json.RootElement, "number"));
        }
        catch (TeaException error) when (error.Message == Tea.Missing) { return new("failed", "", 0, "missing"); }
        catch (TeaException error) when (error.Status == 401) { return new("failed", "", 0, "unauthenticated"); }
        catch (Exception error) when (GiteaBrowser.IsExpected(error)) { Log?.Invoke("creating the pull request failed: " + GiteaBrowser.Describe(error)); return new("failed", "", 0); }
    }

    /// <summary>Gitea marks a draft by a title prefix; ready removes it.</summary>
    public override async ValueTask ReadyAsync(RepoHostBranch branch, PullRequest request, CancellationToken cancellationToken)
    {
        var target = Target(branch);
        var title = request.Title;
        foreach (var prefix in WorkInProgress)
            if (title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) title = title[prefix.Length..].TrimStart();
        await tea.ApiAsync(branch.Directory, target.Login.Name, $"{target.Api}/pulls/{request.Number.ToString(CultureInfo.InvariantCulture)}", cancellationToken, "PATCH", Json(w => w.WriteString("title", title)), Tea.Write);
    }

    public override async ValueTask ReopenAsync(RepoHostBranch branch, PullRequest request, CancellationToken cancellationToken)
    {
        var target = Target(branch);
        await tea.ApiAsync(branch.Directory, target.Login.Name, $"{target.Api}/pulls/{request.Number.ToString(CultureInfo.InvariantCulture)}", cancellationToken, "PATCH", Json(w => w.WriteString("state", "open")), Tea.Write);
    }

    public override async ValueTask MergeAsync(RepoHostBranch branch, PullRequest request, string method, string head, CancellationToken cancellationToken)
    {
        if (method is not ("merge" or "squash" or "rebase")) throw new ArgumentException("Not a merge method: " + method);
        var result = await browser.MergeAsync(branch.Directory, new GiteaMergeParams("", request.Number, method, head, false) { Remote = branch.Remote }, cancellationToken);
        if (!result.Ok) throw new IOException(result.Problem ?? "Gitea did not merge the pull request.");
    }

    public override string CompareUrl(RepoHostBranch branch, RepoHostRequest request) =>
        remotes.Match(branch.RemoteUrl) is { } target && target.WebRoot.StartsWith("https://", StringComparison.Ordinal)
            ? target.Url + "/compare/" + Uri.EscapeDataString(branch.BaseName.Length > 0 ? branch.BaseName : "HEAD") + "..." + Uri.EscapeDataString(branch.Branch)
            : "";

    /// <summary>
    /// Each commit's combined status (<c>/commits/{sha}/status</c>), four at a time. Finished results are kept ten minutes, pending ones 30 seconds,
    /// commits without statuses two minutes; after a failed call nothing is asked for two minutes.
    /// </summary>
    public override async ValueTask<IReadOnlyList<CommitChecks>> CommitChecksAsync(RepoHostBranch repository, IReadOnlyList<string> shas, CancellationToken cancellationToken)
    {
        if (Tea.Offline || remotes.Match(repository.RemoteUrl) is not { } target) return [];
        var now = Environment.TickCount64;
        var result = new List<CommitChecks>();
        var missing = new List<string>();
        foreach (var sha in shas.Take(50))
        {
            if (checks.TryGetValue(target.Url + "\0" + sha, out var known) && known.Until > now) { if (known.Checks is not null) result.Add(known.Checks); }
            else missing.Add(sha);
        }
        if (missing.Count == 0 || now < Interlocked.Read(ref quietUntil)) return result;
        using var gate = new SemaphoreSlim(4);
        var asked = await Task.WhenAll(missing.Select(async sha =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var answer = await tea.ApiAsync(repository.Directory, target.Login.Name, $"{target.Api}/commits/{Uri.EscapeDataString(sha)}/status", cancellationToken, allow: [404]);
                if (!answer.Ok) return (sha, (CommitChecks?)null, true);
                using var json = JsonDocument.Parse(answer.Body);
                var statuses = json.RootElement.TryGetProperty("statuses", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
                if (statuses.Count == 0) return (sha, null, true);
                var states = statuses.Select(s => GiteaBrowser.Text(s, "status") is { Length: > 0 } st ? st : GiteaBrowser.Text(s, "state")).ToList();
                var overall = GiteaBrowser.Text(json.RootElement, "state") switch { "success" => "success", "failure" or "error" => "failure", "pending" => "pending", _ => "neutral" };
                var attention = statuses.Where(s => (GiteaBrowser.Text(s, "status") is { Length: > 0 } st ? st : GiteaBrowser.Text(s, "state")) is not ("success" or "warning")).Select(s => GiteaBrowser.Text(s, "context")).ToList();
                var link = statuses.Select(s => GiteaBrowser.Text(s, "target_url")).FirstOrDefault(u => u.StartsWith("https://", StringComparison.Ordinal)) ?? "";
                return (sha, new CommitChecks(sha, overall, states.Count(s => s is "success" or "warning"), states.Count, attention, link), true);
            }
            catch (Exception error) when (GiteaBrowser.IsExpected(error)) { Log?.Invoke("commit statuses failed: " + GiteaBrowser.Describe(error)); return (sha, null, false); }
            finally { gate.Release(); }
        }));
        if (asked.Any(a => !a.Item3)) Interlocked.Exchange(ref quietUntil, Environment.TickCount64 + 120_000);
        foreach (var (sha, found, ok) in asked)
        {
            if (!ok) continue;
            var ttl = found is null ? 120_000 : found.State == "pending" ? 30_000 : 600_000;
            checks[target.Url + "\0" + sha] = (found, Environment.TickCount64 + ttl);
            if (found is not null) result.Add(found);
        }
        return result;
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) { writer.WriteStartObject(); write(writer); writer.WriteEndObject(); }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}