using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>Provides the GitHub repo hosting provider (H24): every <c>gh</c> call of the product runs here.</summary>
public sealed class GitHubHost : PluginHostModule
{
    public override PluginContract Contract => GitHubContract.Contract;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var provider = new GitHubProvider(context.RunToolAsync) { Log = message => context.Log.Warn(message) };
        context.RepoHost(provider);
        context.Method(ForgeMethods.SignIn, async (_, _, cancellationToken) =>
        {
            var status = await provider.SignInAsync(cancellationToken);
            return new ForgeSignIn(status.Connected, status.Detail);
        });
        var cache = context.StateDirectory is { } state ? new ForgeCache(Path.Combine(state, "cache"), () => context.Settings<ForgeSettings>().KeepCache) : null;
        var avatars = context.StateDirectory is { } root ? new ForgeAvatarStore(Path.Combine(root, "cache", "avatars"), () => context.Settings<ForgeSettings>().KeepCache, GitHubAvatarUrl.Normalize) : null;
        var browser = new GitHubBrowser(context.RunToolAsync, cache, avatars);
        async ValueTask<string> Directory(string workspaceId, CancellationToken cancellationToken) =>
            (await context.WorkspaceAsync(workspaceId, cancellationToken))?.Path ?? throw new InvalidOperationException("Unknown workspace: " + workspaceId);
        // The repository a request is about: the workspace's, or a submodule's that the host finds checked out now. Everything runs in its folder.
        async ValueTask<RepoHostFolder> At(string workspaceId, string remote, CancellationToken cancellationToken) =>
            await context.RepoHostFolderAsync(await Directory(workspaceId, cancellationToken), remote, cancellationToken);
        // The remotes the host routed to this plugin (H24 recognition), each with its repository and web host.
        context.Method(ForgeMethods.Remotes, async (p, _, ct) =>
        {
            var directory = await Directory(p.WorkspaceId, ct);
            IReadOnlyList<RepoHostRemote> routed = [.. await context.RepoHostRemotesAsync(directory, ct), .. await context.RepoHostSubmoduleRemotesAsync(directory, ct)];
            var served = new ForgeRemotes([.. routed.Where(r => r.Provider == GitHubContract.Id && GitHubBrowser.Slug(r.Url) is not null && GitHubBrowser.RemoteName(r.Name) is not null)
                .Select(r => new ForgeRemote(r.Name, GitHubProvider.Repository(r.Url) ?? GitHubBrowser.Slug(r.Url)!, "github.com") { PushOnly = r.PushOnly, Submodule = r.Submodule })]);
            foreach (var (folder, listed) in ForgeFolders.Listed(directory, routed, served.Remotes)) browser.RemotesListed(folder, listed);
            return served;
        });
        context.Method(ForgeMethods.List, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ListAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Detail, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.DetailAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.View, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ViewAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GitHubContract.ContributorStats, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ContributorsAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Post, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.PostAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.CreateIssue, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.CreateIssueAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Assignees, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.AssigneesAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Log, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.LogAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Info, async (p, _, ct) =>
        {
            var at = await At(p.WorkspaceId, p.Remote, ct);
            return await browser.InfoAsync(at.Directory, at.Remote, Math.Clamp(context.Settings<ForgeSettings>().PollSeconds, 15, 600), ct);
        });
        context.Method(ForgeMethods.Cache, async (p, _, _) => new ForgeCacheSize(p.Clear ? await browser.ClearCacheAsync() : await browser.CacheSizeAsync()));
        context.Method(ForgeMethods.Avatar, async (p, _, ct) => new ForgeAvatarData(await browser.AvatarAsync(p.Url, ct)));
        context.Method(ForgeMethods.HasCommit, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.HasCommitAsync(at.Directory, p.Sha, ct); });
        var signIn = new GitHubSignIn(context.RunToolAsync, browser);
        context.Method(GitHubContract.UseForGit, async (_, _, _) => await signIn.UseForGitAsync());
        // A github.com remote is always served, signed in or not, so the pane has nothing to offer here.
        return ValueTask.FromResult<PluginDisposer?>(ForgeSignInHost.Register(context, signIn.LoginsAsync, signIn.RunAsync, signIn.SignOutAsync, signIn.ChangedAsync,
            (p, _) => Task.FromResult(GitHubSignIn.FixFor(p.Problem)), (_, _) => Task.FromResult(new ForgeSignInOffers([]))));
    }
}