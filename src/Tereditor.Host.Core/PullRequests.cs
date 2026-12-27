using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

using ProviderPullRequest = Tereditor.Plugins.Api.Host.PullRequest;

namespace Tereditor.Host.Core;

public sealed partial class ProjectServices
{
    // Successful answers, empty ones included, are kept this long per worktree and branch. A push or a change to the request drops them.
    private static readonly TimeSpan LookupTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GhQuery = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ProviderMutation = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PushBudget = TimeSpan.FromSeconds(55);

    private sealed class Lookup(Task<(ProviderPullRequest? Review, bool Ok)> task)
    {
        internal Task<(ProviderPullRequest? Review, bool Ok)> Task { get; } = task;
        internal long CompletedAt;
        /// <summary>The address the answer is about; a branch that moved to another remote is asked again.</summary>
        internal string Url { get; init; } = "";
        /// <summary>The plugin that answered. Once it is off, another provider of the same address is asked itself.</summary>
        internal required string Plugin { get; init; }
    }

    private static readonly ConcurrentDictionary<string, Lookup> Lookups = new();

    /// <summary>The provider that owns a remote's address (H24): the seam's choice, else none (a plain remote).</summary>
    private RepoHostRoute? RouteFor(string url) => url.Length == 0 ? null : repoHosts?.Invoke(url);

    /// <summary>The branch's request from the owning provider, cached and shared between concurrent callers; failures are never cached.</summary>
    private async Task<ProviderPullRequest?> LookupAsync(string currentRoot, string branch, BranchRemote remote, RepoHostRoute route, bool fresh, CancellationToken cancellationToken)
    {
        var key = currentRoot + "\0" + branch;
        Lookup entry;
        lock (Lookups)
        {
            var now = Environment.TickCount64;
            if (Lookups.TryGetValue(key, out var existing) && existing.Url == remote.Url && existing.Plugin == route.PluginId &&
                (!existing.Task.IsCompleted || !fresh && existing.CompletedAt != 0 && now - existing.CompletedAt < LookupTtl.TotalMilliseconds))
                entry = existing;
            else
            {
                entry = new Lookup(Task.Run(() => LookupFromProviderAsync(currentRoot, branch, remote, route, fresh))) { Url = remote.Url, Plugin = route.PluginId };
                Lookups[key] = entry;
                var created = entry;
                _ = created.Task.ContinueWith(task =>
                {
                    lock (Lookups)
                    {
                        if (task.IsCompletedSuccessfully && task.CompletedResult().Ok) created.CompletedAt = Environment.TickCount64;
                        else Lookups.TryRemove(new KeyValuePair<string, Lookup>(key, created));
                    }
                }, TaskScheduler.Default);
            }
        }
        var (review, _) = await entry.Task.WaitAsync(cancellationToken);
        return review;
    }

    private static void DropLookups(string currentRoot, string branch) => Lookups.TryRemove(currentRoot + "\0" + branch, out _);

    private static async Task<(ProviderPullRequest? Review, bool Ok)> LookupFromProviderAsync(string currentRoot, string branch, BranchRemote remote, RepoHostRoute route, bool fresh)
    {
        try
        {
            var found = await FindWithinBudgetAsync(route, remote.Target(currentRoot, branch, ""), CancellationToken.None);
            if (found is null) return (null, true);
            if (found.State != "open") return (found, true);
            var tracking = remote.Tracking(branch);
            var unpushed = await CountAsync(currentRoot, $"{tracking}..HEAD");
            // Behind is only trustworthy against a ref that was just fetched.
            var behind = -1;
            if (fresh)
            {
                try
                {
                    var fetch = await ChildProcess.RunAsync("git", currentRoot, ["fetch", "--quiet", "--no-tags", "--end-of-options", remote.Name, branch],
                        TimeSpan.FromSeconds(20), CancellationToken.None, GitPromptFree);
                    if (fetch.ExitCode == 0) behind = await CountAsync(currentRoot, $"HEAD..{tracking}");
                }
                catch (Exception error) when (error is TimeoutException or IOException or Win32Exception) { }
            }
            return (found with { Unpushed = unpushed, Behind = behind }, true);
        }
        catch (Exception)
        {
            // A provider that throws or times out reads as no review.
            return (null, false);
        }
    }

    private static async Task<ProviderPullRequest?> FindWithinBudgetAsync(RepoHostRoute route, RepoHostBranch target, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GhQuery);
        return await route.Provider.FindAsync(target, budget.Token);
    }

    private static Abstractions.PullRequest? ToWire(ProviderPullRequest? request) => request is null ? null : new(request.Number, request.Title, request.Url, request.State, request.Draft,
        request.Checks, request.Review, request.Mergeability, request.MergeMethods, request.SameRepository, request.Unpushed, request.Behind);

    private static async Task<int> CountAsync(string currentRoot, string range)
    {
        try { return int.Parse((await GitRepository.RunAsync(currentRoot, CancellationToken.None, "rev-list", "--count", range)).Trim()); }
        catch (IOException) { return -1; }
    }

    private static readonly Dictionary<string, string?> GitPromptFree = new() { ["GIT_TERMINAL_PROMPT"] = "0" };

    public async ValueTask<PrDraft> PreviewPrAsync(CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        var branch = await CurrentBranchAsync(currentRoot, cancellationToken) ?? "";
        var body = "";
        try
        {
            var remote = branch.Length > 0 && GitRefs.IsSafe(branch) ? (await BranchRemoteAsync(currentRoot, branch, cancellationToken))?.Name ?? "" : "";
            var (baseRef, _) = await RemoteBaseAsync(currentRoot, remote, branch, cancellationToken);
            var subjects = (await GitRepository.RunAsync(currentRoot, cancellationToken, "log", "--format=- %s", "--max-count=20", "--end-of-options", $"{baseRef}..HEAD")).Trim();
            body = subjects;
        }
        catch (IOException) { }
        return new(branch, body);
    }

    public async ValueTask<PrResult> OpenPrAsync(PrRequest request, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        var branch = await CurrentBranchAsync(currentRoot, cancellationToken) ?? throw new InvalidOperationException("A detached HEAD has no branch to open a pull request for.");
        if (branch.StartsWith('-')) throw new ArgumentException("Refusing a branch name shaped like an option.");
        if (!GitRefs.IsSafe(branch)) throw new ArgumentException("The current branch name is not a valid ref.");
        var at = await BranchRemoteAsync(currentRoot, branch, cancellationToken) ?? throw new InvalidOperationException("A pull request needs a git remote. This repository has none.");
        if (request.Remote.Length > 0 && request.Remote != at.Name)
            throw new InvalidOperationException($"The branch belongs to {at.Name} now, not {request.Remote}. Look again before opening a pull request.");
        var (baseRef, baseName) = await RemoteBaseAsync(currentRoot, at.Name, branch, cancellationToken);
        if (baseRef == baseName || !baseRef.StartsWith(at.Name + "/", StringComparison.Ordinal))
            throw new InvalidOperationException($"The comparison base is not on {at.Name}; refusing to push for a pull request.");
        if (branch == baseName) throw new InvalidOperationException("Refusing to push the default branch; create a branch first.");
        var dirty = (await GitRepository.RunAsync(currentRoot, cancellationToken, "status", "--porcelain=v1", "-z", "--untracked-files=all"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Count(entry => entry.Length > 3 && entry[2] == ' ');
        if (await CurrentBranchAsync(currentRoot, cancellationToken) != branch)
            throw new InvalidOperationException("The workspace switched branches while the pull request was being prepared.");

        if (!request.ConfirmSubmodules && await SubmodulePush.MissingAsync(currentRoot, at.Name, cancellationToken) is { } missing) return new("confirmSubmodules", "", 0, dirty, missing);
        var pushed = await PushAsync(currentRoot, at.Name, branch, cancellationToken);
        DropLookups(currentRoot, branch);
        if (pushed is not null) return new("authFailed", "", 0, dirty, "");
        if (at.Route is not { } route) return new("pushed", "", 0, dirty, "");
        var target = at.Target(currentRoot, branch, baseName);
        var composed = new RepoHostRequest(request.Title, request.TitleEdited, request.Body, request.Draft);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ProviderMutation);
            var outcome = await route.Provider.CreateOrUpdateAsync(target, composed, budget.Token);
            if (outcome.Action is "created" or "updated") return new(outcome.Action, outcome.Url, outcome.Number, dirty, "");
            return new("compare", route.Provider.CompareUrl(target, composed), 0, dirty, outcome.Problem);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new("compare", route.Provider.CompareUrl(target, composed), 0, dirty, "");
        }
        finally { DropLookups(currentRoot, branch); }
    }

    /// <summary>Pushes the branch to one remote with prompts disabled; returns null on success and the stderr when authentication failed.</summary>
    private static async Task<string?> PushAsync(string currentRoot, string remote, string branch, CancellationToken ct)
    {
        var env = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_MESSAGES"] = "C" };
        // LC_ALL would override LC_MESSAGES, so its character-set meaning moves to LC_CTYPE.
        if (Environment.GetEnvironmentVariable("LC_ALL") is { Length: > 0 } all)
        {
            env["LC_ALL"] = null;
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LC_CTYPE"))) env["LC_CTYPE"] = all;
        }
        // Batch mode only when the user configured no SSH command of their own.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_SSH_COMMAND")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_SSH")) &&
            string.IsNullOrWhiteSpace(await ConfigAsync(currentRoot, "core.sshCommand", ct)))
            env["GIT_SSH_COMMAND"] = "ssh -oBatchMode=yes";
        ChildProcess.Result result;
        // A push never pushes submodules, whatever the user's Git configuration says.
        try { result = await ChildProcess.RunAsync("git", currentRoot, ["push", "--recurse-submodules=no", "--set-upstream", remote, "--end-of-options", branch], PushBudget, ct, env); }
        catch (TimeoutException) { throw new IOException("git push timed out; check the network and that your SSH keys are loaded."); }
        if (result.ExitCode == 0) return null;
        var text = result.Error;
        if (new[] { "publickey", "Username", "Authentication failed", "terminal prompts disabled", "Host key verification failed" }.Any(text.Contains))
            return text;
        throw new IOException("git push failed: " + text.Trim());
    }

    private static async Task<string> ConfigAsync(string currentRoot, string key, CancellationToken ct)
    {
        return await GitRepository.TryRunAsync(currentRoot, ct, "config", "--get", key) ?? "";
    }

    private static async Task<string?> CurrentBranchAsync(string currentRoot, CancellationToken ct)
    {
        var branch = (await GitRepository.TryRunAsync(currentRoot, ct, "symbolic-ref", "--short", "-q", "HEAD"))?.Trim();
        return string.IsNullOrEmpty(branch) ? null : branch;
    }
}