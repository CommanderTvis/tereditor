using System.ComponentModel;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

using ProviderPullRequest = Tereditor.Plugins.Api.Host.PullRequest;

namespace Tereditor.Host.Core;

/// <summary>
/// The branch's remote state and its pull request's review facts and actions (ThinkRail #771 and #776). The host owns
/// the facts; every mutation is bound to the branch and commit the caller saw, and never force-pushes.
/// </summary>
public sealed partial class ProjectServices
{
    public async ValueTask<BranchStatus?> GetBranchStatusAsync(bool fresh, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        var branch = await CurrentBranchAsync(currentRoot, cancellationToken);
        if (branch is null || !GitRefs.IsSafe(branch)) return null;
        // An unborn branch has no commit to publish or review yet.
        if (!await RefExistsAsync(currentRoot, "HEAD", cancellationToken)) return null;
        var head = (await GitRepository.RunAsync(currentRoot, cancellationToken, "rev-parse", "HEAD")).Trim();
        var at = await BranchRemoteAsync(currentRoot, branch, cancellationToken);
        var (remote, tracking) = (at?.Name ?? "", at is null ? "" : at.Tracking(branch));
        var route = at?.Route;
        if (at is not null && fresh)
        {
            // Behind is only trustworthy against a ref that was just fetched; an unpublished branch has nothing to fetch.
            try
            {
                await ChildProcess.RunAsync("git", currentRoot, ["fetch", "--quiet", "--no-tags", "--end-of-options", remote, "+refs/heads/" + branch + ":" + tracking],
                    TimeSpan.FromSeconds(20), cancellationToken, GitPromptFree);
            }
            catch (Exception error) when (error is TimeoutException or IOException or Win32Exception) { }
        }
        var published = at is not null && await RefExistsAsync(currentRoot, tracking, cancellationToken);
        var ahead = published ? await CountAsync(currentRoot, $"{tracking}..HEAD") : -1;
        var behind = published ? await CountAsync(currentRoot, $"HEAD..{tracking}") : -1;
        var (baseRef, baseName) = await RemoteBaseAsync(currentRoot, remote, branch, cancellationToken);
        var aheadOfBase = baseRef.Length > 0 && baseName != branch ? await CountAsync(currentRoot, $"{baseRef}..HEAD") : 0;
        var request = route is null ? null : await LookupAsync(currentRoot, branch, at!, route, fresh, cancellationToken);
        branchStatusObserved?.Invoke(new(currentRoot, currentRoot, route?.PluginId ?? "", branch, published, ahead, behind, head, request) { Remote = remote });
        return new(branch, at is not null, route?.PluginId ?? "", published, ahead, behind, aheadOfBase, baseName == branch, baseName, head, ToWire(request)) { Remote = remote };
    }

    /// <summary>The remote a branch belongs to, the address that decides its forge, and that forge's provider. The remote's own first address may lead elsewhere (<see cref="GitRemote"/>).</summary>
    private sealed record BranchRemote(string Name, string Url, RepoHostRoute? Route, bool PushOnly)
    {
        internal string Tracking(string branch) => "refs/remotes/" + Name + "/" + branch;
        internal RepoHostBranch Target(string root, string branch, string baseName) => new(root, Url, branch, baseName) { Remote = Name, PushOnly = PushOnly };
    }

    private async Task<BranchRemote?> BranchRemoteAsync(string currentRoot, string branch, CancellationToken cancellationToken)
    {
        var remotes = await GitRemotes.ReadAsync(currentRoot, cancellationToken);
        if (remotes.Count == 0) return null;
        var tracked = await GitRemotes.TrackedAsync(currentRoot, branch, cancellationToken);
        if (GitRemotes.Choose(remotes, tracked, url => RouteFor(url) is not null) is not { Urls.Count: > 0 } remote) return null;
        var url = remote.BranchUrl(candidate => RouteFor(candidate) is not null);
        var route = RouteFor(url);
        return new(remote.Name, url, route, route is not null && RouteFor(remote.Fetch)?.PluginId != route.PluginId);
    }

    /// <summary>
    /// The review base for a branch of <paramref name="remote"/>, as a ref and as the branch's name there: the project's default base when it is on
    /// that remote, else the remote's own default branch, else the branch there with the default base's name. A base only another
    /// place has keeps its full ref as its name, so it never passes as a branch of this remote.
    /// </summary>
    private async Task<(string Ref, string Name)> RemoteBaseAsync(string currentRoot, string remote, string current, CancellationToken cancellationToken)
    {
        BranchCatalog catalog;
        try { catalog = await ListBranchesAsync(false, cancellationToken); }
        catch (IOException) { return ("", ""); }
        var preferred = catalog.DefaultBase;
        if (remote.Length == 0) return (preferred, preferred);
        var prefix = remote + "/";
        // A base recorded for a remote that lost its branch is still the base: the ref names it, as creation does.
        var owner = catalog.Remote.FirstOrDefault(branch => branch.Ref == preferred);
        if (owner is null ? preferred.StartsWith(prefix, StringComparison.Ordinal) && !catalog.Local.Contains(preferred) : owner.Remote == remote) return (preferred, preferred[prefix.Length..]);
        var head = (await GitRepository.TryRunAsync(currentRoot, cancellationToken, "symbolic-ref", "--quiet", "refs/remotes/" + remote + "/HEAD"))?.Trim();
        var known = "refs/remotes/" + prefix;
        if (head?.StartsWith(known, StringComparison.Ordinal) == true && catalog.Remote.Any(branch => branch.Remote == remote && branch.Name == head[known.Length..]))
            return (prefix + head[known.Length..], head[known.Length..]);
        var name = owner?.Name ?? preferred;
        // The checked out branch is only a guess for the base (nothing says which branch is the remote's default), so it is not made one of this remote's.
        return name != current && catalog.Remote.Any(branch => branch.Remote == remote && branch.Name == name) ? (prefix + name, name) : (preferred, preferred);
    }

    private static async Task<bool> RefExistsAsync(string currentRoot, string reference, CancellationToken ct)
    {
        return await GitRepository.TryRunAsync(currentRoot, ct, "rev-parse", "--verify", "-q", "--end-of-options", reference) is not null;
    }

    public async ValueTask<BranchActionResult> ApplyBranchActionAsync(BranchAction action, CancellationToken cancellationToken = default)
    {
        var currentRoot = root;
        var branch = await CurrentBranchAsync(currentRoot, cancellationToken);
        if (branch is null || branch != action.Branch || !GitRefs.IsSafe(branch) || branch.StartsWith('-'))
            throw new InvalidOperationException("The workspace is no longer on the branch this action was shown for.");
        var head = (await GitRepository.RunAsync(currentRoot, cancellationToken, "rev-parse", "HEAD")).Trim();
        if (head != action.Head) throw new InvalidOperationException("The branch moved since this action was shown; look again before acting.");
        var at = await BranchRemoteAsync(currentRoot, branch, cancellationToken) ?? throw new InvalidOperationException("This repository has no git remote.");
        var remote = at.Name;
        // The user agreed to one remote. When the branch belongs to another one by now, nothing goes there unasked.
        if (action.Remote.Length > 0 && action.Remote != remote)
            throw new InvalidOperationException($"The branch belongs to {remote} now, not {action.Remote}. Look again before acting.");
        var (_, baseName) = await RemoteBaseAsync(currentRoot, remote, branch, cancellationToken);
        try
        {
            switch (action.Kind)
            {
                case "push":
                    if (branch == baseName && !action.ConfirmBase) return new("confirmBase", $"This pushes {branch}, the branch other workspaces are based on.");
                    if (!action.ConfirmSubmodules && await SubmodulePush.MissingAsync(currentRoot, remote, cancellationToken) is { } missing) return new("confirmSubmodules", missing);
                    if (await PushAsync(currentRoot, remote, branch, cancellationToken) is not null) return new("authFailed", "git push could not authenticate.");
                    return new("done", $"Pushed {branch} to {remote}.");
                case "ready" or "merge" or "reopen" or "delete-remote":
                    {
                        if (branch == baseName) throw new InvalidOperationException("The base branch has no pull request of its own.");
                        var target = at.Target(currentRoot, branch, baseName);
                        var route = at.Route;
                        var details = route is null ? null : await FindLiveAsync(route, target, cancellationToken);
                        if (route is null || details is null) throw new InvalidOperationException($"No pull request was found for this branch on {remote}.");
                        if (!details.SameRepository) throw new InvalidOperationException("The pull request for this branch name comes from another repository.");
                        var number = details.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        budget.CancelAfter(ProviderMutation);
                        switch (action.Kind)
                        {
                            case "ready":
                                if (details is not { State: "open", Draft: true }) throw new InvalidOperationException("The pull request is not an open draft.");
                                await route.Provider.ReadyAsync(target, details, budget.Token);
                                return new("done", $"PR #{number} is ready for review.");
                            case "reopen":
                                if (details.State != "closed") throw new InvalidOperationException("Only a closed pull request can be reopened.");
                                await route.Provider.ReopenAsync(target, details, budget.Token);
                                return new("done", $"PR #{number} is open again.");
                            case "merge":
                                if (details.State != "open") throw new InvalidOperationException("The pull request is not open.");
                                if (!details.MergeMethods.Contains(action.Method)) throw new InvalidOperationException("The repository does not allow that merge method.");
                                await route.Provider.MergeAsync(target, details, action.Method, head, budget.Token);
                                DropLookups(currentRoot, branch);
                                if (!action.DeleteBranch) return new("done", $"PR #{number} merged.");
                                // A queued merge keeps its branch: deletion waits until the forge reports the merge.
                                if (await FindLiveAsync(route, target, cancellationToken) is not { State: "merged" })
                                    return new("done", $"PR #{number} is queued to merge; its branch stays until it lands.");
                                await DeleteRemoteBranchAsync(currentRoot, remote, branch, cancellationToken);
                                return new("done", $"PR #{number} merged and {remote}/{branch} deleted.");
                            default:
                                if (details.State != "merged") throw new InvalidOperationException("The remote branch is deleted only after its pull request merged.");
                                await DeleteRemoteBranchAsync(currentRoot, remote, branch, cancellationToken);
                                return new("done", $"Deleted {remote}/{branch}.");
                        }
                    }
                default: throw new ArgumentException("Unknown branch action " + action.Kind + ".");
            }
        }
        finally { DropLookups(currentRoot, branch); }
    }

    private static async Task<ProviderPullRequest?> FindLiveAsync(RepoHostRoute route, RepoHostBranch target, CancellationToken cancellationToken)
    {
        try { return await FindWithinBudgetAsync(route, target, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return null; }
    }

    /// <summary>Deletes the remote's branch through git, leased to the tip last fetched, so a newer push there is never lost. Never through the provider's own deletion.</summary>
    private static async Task DeleteRemoteBranchAsync(string currentRoot, string remote, string branch, CancellationToken ct)
    {
        var tip = (await GitRepository.RunAsync(currentRoot, ct, "rev-parse", "--verify", "-q", "--end-of-options", "refs/remotes/" + remote + "/" + branch)).Trim();
        var result = await ChildProcess.RunAsync("git", currentRoot, ["push", remote, $"--force-with-lease=refs/heads/{branch}:{tip}", "--delete", "refs/heads/" + branch],
            PushBudget, ct, GitPromptFree);
        if (result.ExitCode != 0) throw new IOException("Deleting the remote branch failed: " + result.Error.Trim());
    }
}