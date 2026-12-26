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
            var all = await context.RepoHostRemotesAsync(directory, ct);
            await remotes.ResolveAliasesAsync(directory, all.Where(r => r.Provider.Length == 0).Select(r => r.Url), ct);
            if (all.Any(r => r.Provider.Length == 0 && remotes.Match(r.Url) is not null)) all = await context.RepoHostRemotesAsync(directory, ct);
            var served = new List<ForgeRemote>();
            foreach (var remote in all)
                if (remote.Provider == GiteaContract.Id && GiteaBrowser.RemoteName(remote.Name) is not null && remotes.Match(remote.Url) is { } target)
                    served.Add(new(remote.Name, target.Slug, target.WebHost) { WebRoot = target.WebRoot, PushOnly = remote.PushOnly });
            // Logins that could not be read are not the same as no remote of ours: say so instead of answering with nothing.
            if (served.Count == 0 && remotes.Unanswered(all.Where(r => r.Provider.Length == 0).Select(r => r.Url)) is { } problem) throw new TeaException(problem);
            browser.RemotesListed(directory, served);
            return new ForgeRemotes(served);
        });
        context.Method(ForgeMethods.List, async (p, _, ct) => await browser.ListAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Detail, async (p, _, ct) => await browser.DetailAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.View, async (p, _, ct) => await browser.ViewAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Post, async (p, _, ct) => await browser.PostAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.CreateIssue, async (p, _, ct) => await browser.CreateIssueAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Assignees, async (p, _, ct) => await browser.AssigneesAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Log, async (p, _, ct) => await browser.LogAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(ForgeMethods.Info, async (p, _, ct) =>
            await browser.InfoAsync(await Directory(p.WorkspaceId, ct), p.Remote, Math.Clamp(context.Settings<ForgeSettings>().PollSeconds, 15, 600), ct));
        context.Method(ForgeMethods.Cache, async (p, _, _) => new ForgeCacheSize(p.Clear ? await browser.ClearCacheAsync() : await browser.CacheSizeAsync()));
        context.Method(ForgeMethods.Avatar, async (p, _, ct) => new ForgeAvatarData(await browser.AvatarAsync(p.Url, ct)));
        context.Method(ForgeMethods.HasCommit, async (p, _, ct) => await browser.HasCommitAsync(await Directory(p.WorkspaceId, ct), p.Sha, ct));
        context.Method(GiteaContract.Files, async (p, _, ct) => await browser.FilesAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.Commits, async (p, _, ct) => await browser.CommitsAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.MergeInfo, async (p, _, ct) => await browser.MergeInfoAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.Merge, async (p, _, ct) => await browser.MergeAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.Edit, async (p, _, ct) => await browser.EditAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.Review, async (p, _, ct) => await browser.ReviewAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.Branches, async (p, _, ct) => await browser.BranchesAsync(await Directory(p.WorkspaceId, ct), p, ct));
        context.Method(GiteaContract.CreatePull, async (p, _, ct) => await browser.CreatePullAsync(await Directory(p.WorkspaceId, ct), p, ct));
        var signIn = SignInMethods(context, remotes, browser, run, Directory);
        return ValueTask.FromResult<PluginDisposer?>(async () => { config.Dispose(); await signIn(); });
    }

    /// <summary>Signing in and out through tea, and which button helps against a problem.</summary>
    private static PluginDisposer SignInMethods(IPluginHostContext context, GiteaRemotes remotes, GiteaBrowser browser, ToolRunner run, Func<string, CancellationToken, ValueTask<string>> directory)
    {
        var signIn = new GiteaSignIn(run, remotes, browser);
        return ForgeSignInHost.Register(context, signIn.LoginsAsync, signIn.RunAsync, signIn.SignOutAsync, signIn.ChangedAsync,
            async (p, ct) => await signIn.FixAsync(await directory(p.WorkspaceId, ct), p, ct),
            async (p, ct) =>
            {
                var all = await context.RepoHostRemotesAsync(await directory(p.WorkspaceId, ct), ct);
                // Beside a forge that serves the project, only a person who uses tea is told of a server that may not be Gitea's at all.
                return all.Any(remote => remote.Provider.Length > 0) && !TeaConfig.Exists() ? new([]) : GiteaSignIn.Offers(all);
            });
    }
}
