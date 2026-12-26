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
        // The remotes the host routed to this plugin (H24 recognition), each with its repository and web host.
        context.Method(ForgeMethods.Remotes, async (p, _, ct) =>
        {
            var directory = await Directory(p.WorkspaceId, ct);
            var routed = await context.RepoHostRemotesAsync(directory, ct);
            var served = new ForgeRemotes([.. routed.Where(r => r.Provider == GitHubContract.Id && GitHubBrowser.Slug(r.Url) is not null && GitHubBrowser.RemoteName(r.Name) is not null)
                .Select(r => new ForgeRemote(r.Name, GitHubProvider.Repository(r.Url) ?? GitHubBrowser.Slug(r.Url)!, "github.com") { PushOnly = r.PushOnly })]);
            browser.RemotesListed(directory, served.Remotes);
            return served;
        });
        context.Method(ForgeMethods.List, async (p, _, ct) => await browser.ListAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Detail, async (p, _, ct) => await browser.DetailAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.View, async (p, _, ct) => await browser.ViewAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GitHubContract.ContributorStats, async (p, _, ct) => await browser.ContributorsAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Post, async (p, _, ct) => await browser.PostAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.CreateIssue, async (p, _, ct) => await browser.CreateIssueAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Assignees, async (p, _, ct) => await browser.AssigneesAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Log, async (p, _, ct) => await browser.LogAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Info, async (p, _, ct) =>
            await browser.InfoAsync(await Directory(p.WorkspaceId, ct), p.Remote, Math.Clamp(context.Settings<ForgeSettings>().PollSeconds, 15, 600), ct));
        context.Method(ForgeMethods.Cache, async (p, _, _) => new ForgeCacheSize(p.Clear ? await browser.ClearCacheAsync() : await browser.CacheSizeAsync()));
        context.Method(ForgeMethods.Avatar, async (p, _, ct) => new ForgeAvatarData(await browser.AvatarAsync(p.Url, ct)));
        context.Method(ForgeMethods.HasCommit, async (p, _, ct) => await browser.HasCommitAsync(await Directory(p.WorkspaceId, ct), p.Sha, ct));
        var signIn = new GitHubSignIn(context.RunToolAsync, browser);
        context.Method(GitHubContract.UseForGit, async (_, _, _) => await signIn.UseForGitAsync());
        // A github.com remote is always served, signed in or not, so the pane has nothing to offer here.
        return ValueTask.FromResult<PluginDisposer?>(ForgeSignInHost.Register(context, signIn.LoginsAsync, signIn.RunAsync, signIn.SignOutAsync, signIn.ChangedAsync,
            (p, _) => Task.FromResult(GitHubSignIn.FixFor(p.Problem)), (_, _) => Task.FromResult(new ForgeSignInOffers([]))));
    }
}