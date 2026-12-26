using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>The host half: every <c>tea</c> call of the product runs here, for remotes on a server tea has a login for.</summary>
public sealed class GiteaHost : PluginHostModule
{
    public override PluginContract Contract => GiteaContract.Contract;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        ToolRunner run = context.RunToolAsync;
        var remotes = new GiteaRemotes(run, new Tea(run));
        var cache = context.StateDirectory is { } state ? new ForgeCache(Path.Combine(state, "cache"), () => context.Settings<ForgeSettings>().KeepCache) : null;
        var avatars = context.StateDirectory is { } root
            ? new ForgeAvatarStore(Path.Combine(root, "cache", "avatars"), () => context.Settings<ForgeSettings>().KeepCache, url => GiteaAvatarUrl.Normalize(url, remotes.IsLoginHost))
            : null;
        var browser = new GiteaBrowser(run, remotes, cache, avatars);
        var provider = new GiteaProvider(run, remotes, browser) { Log = message => context.Log.Warn(message) };
        // Read tea's logins once now, off the activation path, so the host's first recognition already knows them, and again when tea's own file changes.
        var config = new TeaConfig(() => _ = remotes.RefreshAsync(CancellationToken.None, force: true));
        remotes.Changed += () =>
        {
            browser.ForgetLogins();
            context.Publish(ForgeMethods.RemotesChanged, new ForgeRemotesChanged());
        };
        _ = Task.Run(() =>
        {
            config.Watch();
            return remotes.RefreshAsync(CancellationToken.None);
        });
        context.RepoHost(provider);
        async ValueTask<string> Directory(string workspaceId, CancellationToken cancellationToken) =>
            (await context.WorkspaceAsync(workspaceId, cancellationToken))?.Path ?? throw new InvalidOperationException("Unknown workspace: " + workspaceId);
        // The repository a request is about: the workspace's, or a submodule's that the host finds checked out now. Everything runs in its folder.
        async ValueTask<RepoHostFolder> At(string workspaceId, string remote, CancellationToken cancellationToken) =>
            await context.RepoHostFolderAsync(await Directory(workspaceId, cancellationToken), remote, cancellationToken);
        context.Method(ForgeMethods.SignIn, async (_, _, ct) =>
        {
            var status = await provider.SignInAsync(ct);
            return new ForgeSignIn(status.Connected, status.Detail);
        });
        // The remotes the host routed to this plugin (H24), each with its repository and where its pages live. The logins are read and SSH
        // aliases resolved first, so a cold start does not read as "no forge".
        context.Method(ForgeMethods.Remotes, async (p, _, ct) =>
        {
            var directory = await Directory(p.WorkspaceId, ct);
            await remotes.RefreshAsync(ct);
            config.Watch();
            async Task<IReadOnlyList<RepoHostRemote>> All() => [.. await context.RepoHostRemotesAsync(directory, ct), .. await context.RepoHostSubmoduleRemotesAsync(directory, ct)];
            var all = await All();
            await remotes.ResolveAliasesAsync(directory, all.Where(r => r.Provider.Length == 0).Select(r => r.Url), ct);
            if (all.Any(r => r.Provider.Length == 0 && remotes.Match(r.Url) is not null)) all = await All();
            var served = new List<ForgeRemote>();
            foreach (var remote in all)
                if (remote.Provider == GiteaContract.Id && GiteaBrowser.RemoteName(remote.Name) is not null && remotes.Match(remote.Url) is { } target)
                    served.Add(new(remote.Name, target.Slug, target.WebHost) { WebRoot = target.WebRoot, PushOnly = remote.PushOnly, Submodule = remote.Submodule });
            // Logins that could not be read are not the same as no remote of ours: say so instead of answering with nothing.
            if (served.Count == 0 && remotes.Unanswered(all.Where(r => r.Provider.Length == 0).Select(r => r.Url)) is { } problem) throw new TeaException(problem);
            foreach (var (folder, listed) in ForgeFolders.Listed(directory, all, served)) browser.RemotesListed(folder, listed);
            return new ForgeRemotes(served);
        });
        context.Method(ForgeMethods.List, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ListAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.Detail, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.DetailAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(ForgeMethods.View, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ViewAsync(at.Directory, p with { Remote = at.Remote }, ct); });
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
        context.Method(GiteaContract.Files, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.FilesAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.Commits, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.CommitsAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.MergeInfo, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.MergeInfoAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.Merge, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.MergeAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.Edit, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.EditAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.Review, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.ReviewAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.Branches, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.BranchesAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        context.Method(GiteaContract.CreatePull, async (p, _, ct) => { var at = await At(p.WorkspaceId, p.Remote, ct); return await browser.CreatePullAsync(at.Directory, p with { Remote = at.Remote }, ct); });
        var signIn = SignInMethods(context, remotes, browser, run, Directory, At);
        return ValueTask.FromResult<PluginDisposer?>(async () => { config.Dispose(); await signIn(); });
    }

    /// <summary>Signing in and out through tea, and which button helps against a problem.</summary>
    private static PluginDisposer SignInMethods(IPluginHostContext context, GiteaRemotes remotes, GiteaBrowser browser, ToolRunner run, Func<string, CancellationToken, ValueTask<string>> directory,
        Func<string, string, CancellationToken, ValueTask<RepoHostFolder>> at)
    {
        var signIn = new GiteaSignIn(run, remotes, browser);
        return ForgeSignInHost.Register(context, signIn.LoginsAsync, signIn.RunAsync, signIn.SignOutAsync, signIn.ChangedAsync,
            async (p, ct) => { var asked = await at(p.WorkspaceId, p.Remote, ct); return await signIn.FixAsync(asked.Directory, p with { Remote = asked.Remote }, ct); },
            async (p, ct) =>
            {
                var folder = await directory(p.WorkspaceId, ct);
                // The project's own servers come first in the offers, then its submodules'.
                IReadOnlyList<RepoHostRemote> all = [.. await context.RepoHostRemotesAsync(folder, ct), .. await context.RepoHostSubmoduleRemotesAsync(folder, ct)];
                // Beside a forge that serves the project, only a person who uses tea is told of a server that may not be Gitea's at all.
                return all.Any(remote => remote.Provider.Length > 0) && !TeaConfig.Exists() ? new([]) : GiteaSignIn.Offers(all);
            });
    }
}