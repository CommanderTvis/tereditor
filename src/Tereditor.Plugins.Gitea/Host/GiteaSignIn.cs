using System.ComponentModel;
using System.Globalization;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// Signing in to and out of Gitea and Forgejo servers through tea, which keeps the logins and the tokens (checked against the source of tea
/// 0.16.0). A token goes to tea in the environment variable <c>GITEA_SERVER_TOKEN</c>, never in an argument, after the server at the typed address
/// said whose it is. A browser sign-in is <c>tea login add --oauth</c>: tea opens the browser and waits one minute on a port of this computer.
/// A login that is signed in again keeps its name and default mark where tea allows it, and never stays twice. tea's Git credential helper is
/// never asked for, so the user's Git settings stay as they are.
/// </summary>
public sealed class GiteaSignIn(ToolRunner run, GiteaRemotes remotes, GiteaBrowser browser)
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Adding = TimeSpan.FromSeconds(60);
    private readonly Tea tea = new(run);

    /// <summary>The program of a browser sign-in; a check names its fake.</summary>
    internal string Program { get; init; } = "tea";

    // Everything tea could read a login or a user's password from is removed, so only what this sign-in gives counts.
    private static Dictionary<string, string?> Environment(string? token = null) => new()
    {
        ["NO_COLOR"] = "1",
        ["TERM"] = "dumb",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GITEA_TOKEN"] = null,
        ["GITEA_INSTANCE_URL"] = null,
        ["GITEA_SERVER_URL"] = null,
        ["GITEA_SERVER_USER"] = null,
        ["GITEA_SERVER_PASSWORD"] = null,
        ["GITEA_SERVER_OTP"] = null,
        ["GITEA_SCOPES"] = null,
        ["GH_TOKEN"] = null,
        ["GITEA_SERVER_TOKEN"] = token,
    };

    /// <summary>Every login as a settings row.</summary>
    public async Task<ForgeLogins> LoginsAsync(CancellationToken ct)
    {
        var logins = await browser.LoginsAsync(ct);
        if (logins.Problem == Tea.NoLogin) return new([]);
        return new([.. logins.Logins.Select(l => new ForgeLogin(l.Name, (l.User.Length > 0 ? l.User + " on " : "") + Host(l.Url), l.Url, l.SignedIn,
            !l.SignedIn ? l.Detail : l.Detail + (l.Server.Length > 0 ? " · " + l.Server : "") + " · named " + l.Name + " in tea" + (l.Default ? ", the default" : ""))
        { Refused = l.Refused })], logins.Problem, logins.Problem == Tea.Missing);
    }

    /// <summary>One sign-in, for <see cref="ForgeSignInFlows"/>. Returns a note for the user, or an empty text.</summary>
    public async Task<string> RunAsync(ForgeStartSignIn request, Action<string, string> page, CancellationToken ct)
    {
        if (Tea.Offline) throw new ForgeSignInException("Gitea is switched off for this session.");
        await ReadLoginsAsync(ct);
        if (remotes.Problem == Tea.Missing) throw new ForgeSignInException(Tea.Missing);
        if (remotes.Problem is not null) throw new ForgeSignInException("tea could not list its logins.");
        TeaLogin? old = null;
        if (request.LoginId.Length > 0)
            old = remotes.Logins.FirstOrDefault(l => l.Name == request.LoginId) ?? throw new ForgeSignInException("tea no longer has this login. Add the server again.");
        var (root, problem) = ForgeAddress.Parse(old?.Url ?? request.Address);
        if (problem is not null) throw new ForgeSignInException(problem);
        if (ForgeAddress.Unencrypted(root) && !request.AllowHttp) throw new ForgeSignInException("This address is not encrypted. Use https, or agree to sign in without it.");
        var server = await GiteaServer.ProbeAsync(root, ct);
        return request.Way switch
        {
            ForgeSignInWays.Token => await TokenAsync(root, request.Token.Trim(), old, ct),
            ForgeSignInWays.Browser => await BrowserAsync(root, server, old, page, ct),
            _ => throw new ForgeSignInException("Gitea has no such sign-in.")
        };
    }

    private async Task<string> TokenAsync(string root, string token, TeaLogin? old, CancellationToken ct)
    {
        if (token.Length == 0) throw new ForgeSignInException("Paste an access token first.");
        if (token.Length > 1024 || token.Any(c => c is < '!' or > '~')) throw new ForgeSignInException("This is not an access token. Copy it again from the server's token page.");
        var user = await GiteaServer.UserAsync(root, token, ct);
        if (old is { User.Length: > 0 } && !old.User.Equals(user, StringComparison.OrdinalIgnoreCase))
            throw new ForgeSignInException($"This token belongs to {user}, but the login is for {old.User}. Use a token of {old.User}, or add {user} as another login.");
        old ??= Of(root, user);
        var name = old?.Name ?? NewName(root, user);
        ct.ThrowIfCancellationRequested();
        // tea refuses a second login of the same name, so the old one goes first. The server has just accepted the new token, and from here on the
        // two steps run to their end: a cancel between them would leave no login.
        if (old is not null) await TeaAsync(["login", "delete", Checked(name)], Short, Environment());
        try { await TeaAsync(["login", "add", "--name=" + Checked(name), "--url=" + root], Adding, Environment(token)); }
        catch (ForgeSignInException error) when (old is not null) { throw new ForgeSignInException(error.Message + " The old login was removed. Sign in again."); }
        if (old is { Default: true }) await TeaAsync(["login", "default", name], Short, Environment());
        return "";
    }

    private async Task<string> BrowserAsync(string root, GiteaServer.Facts server, TeaLogin? old, Action<string, string> page, CancellationToken ct)
    {
        if (!server.KnowsTea) throw new ForgeSignInException($"Gitea {server.Version} is too old for browser sign-in with tea. It needs 1.22 or later. Use an access token.");
        if (!await GiteaServer.TakesBrowserSignInAsync(root, ct)) throw new ForgeSignInException("This server has browser sign-in for apps turned off. Use an access token.");
        void Line(string line)
        {
            // Only the server's own page is ever offered; tea prints its address on a line of its own.
            if (line.Trim() is var text && text.StartsWith(root + "/login/oauth/authorize?", StringComparison.OrdinalIgnoreCase)) page(text, "");
        }
        if (old is not null)
        {
            // An OAuth login is renewed in place: its name and default mark stay.
            var renewed = await StreamAsync(["login", "oauth-refresh", Checked(old.Name)], Line, ct);
            if (renewed.ExitCode == 0)
            {
                var user = await UserOfAsync(old.Name, ct);
                return old.User.Length == 0 || user.Length == 0 || user.Equals(old.User, StringComparison.OrdinalIgnoreCase) ? ""
                    : $"You signed in as {user}. This login was for {old.User}. Sign out and add the server again to give each account its own login.";
            }
            if (!(renewed.Error + renewed.Output).Contains("does not have a refresh token", StringComparison.Ordinal)) throw new ForgeSignInException(Reason(renewed.Error + renewed.Output));
        }
        var name = NewName(root, "");
        var added = await StreamAsync(["login", "add", "--oauth", "--name=" + Checked(name), "--url=" + root], Line, ct);
        if (added.ExitCode != 0) throw new ForgeSignInException(Reason(added.Error + added.Output));
        await ReadLoginsAsync(CancellationToken.None);
        if (remotes.Logins.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } made) throw new ForgeSignInException("tea did not keep the login. Try again.");
        if (old is { User.Length: > 0 } && !old.User.Equals(made.User, StringComparison.OrdinalIgnoreCase))
            return $"You signed in as {made.User}. The login of {old.User} is still there and still needs a sign-in.";
        var replaced = old ?? remotes.Logins.FirstOrDefault(l => l.Name != made.Name && ForgeAddress.Same(l.Url, root) && l.User.Equals(made.User, StringComparison.OrdinalIgnoreCase));
        if (replaced is null) return "";
        await TeaAsync(["login", "delete", Checked(replaced.Name)], Short, Environment());
        if (replaced.Default) await TeaAsync(["login", "default", name], Short, Environment());
        return "";
    }

    /// <summary>Removes one login from tea. The token stays valid on the server until the user deletes it there.</summary>
    public async Task<ForgeChangeResult> SignOutAsync(string name)
    {
        try
        {
            if (Tea.Offline) return new(false, "Gitea is switched off for this session.");
            await TeaAsync(["login", "delete", Checked(name)], Short, Environment());
            return new(true);
        }
        catch (ForgeSignInException error) { return new(false, error.Message); }
    }

    /// <summary>Reads the logins again and drops what was remembered of the old ones.</summary>
    public async Task ChangedAsync()
    {
        await ReadLoginsAsync(CancellationToken.None);
        browser.ForgetLogins();
    }

    /// <summary>What helps against a problem text of this plugin: the login or the server of the remote it is about.</summary>
    public async Task<ForgeFix> FixAsync(string directory, ForgeFixQuery query, CancellationToken ct)
    {
        if (query.Problem.Contains(Tea.Missing, StringComparison.Ordinal)) return new(ForgeFix.Install);
        if (!Tea.SignInHelps(query.Problem)) return new(ForgeFix.None);
        try
        {
            if (GiteaBrowser.RemoteName(query.Remote) is not { } remote) return new(ForgeFix.SignIn);
            await remotes.RefreshAsync(ct);
            // As for a tab's requests: the address it fetches from first, then the ones it pushes to.
            var server = "";
            foreach (var args in new[] { new[] { "remote", "get-url", remote }, ["remote", "get-url", "--push", "--all", remote] })
            {
                var result = await run("git", directory, args, TimeSpan.FromSeconds(5), null, ct);
                if (result.ExitCode != 0) break;
                var urls = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (urls.Select(remotes.Match).FirstOrDefault(found => found is not null) is { } target) return new(ForgeFix.SignIn, target.WebRoot, target.Login.Name);
                if (server.Length == 0) server = urls.Select(Server).FirstOrDefault(address => address.Length > 0) ?? "";
            }
            return new(ForgeFix.SignIn, server);
        }
        catch (Exception error) when (GiteaBrowser.IsExpected(error)) { return new(ForgeFix.SignIn); }
    }

    /// <summary>The servers of remotes no forge serves, for the Forge pane's Sign in buttons. Known hosts of other forges are left out. Nothing is asked.</summary>
    internal static ForgeSignInOffers Offers(IReadOnlyList<RepoHostRemote> all) =>
        new([.. all.Where(r => r.Provider.Length == 0).Select(r => Server(r.Url)).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5)]);

    /// <summary>The likely web address of a remote's server, without user info: an http remote's own up to the repository, https on the host of an SSH one. Empty when it names none.</summary>
    internal static string Server(string remoteUrl)
    {
        if (GiteaRemotes.Parse(remoteUrl) is not { } remote || GiteaRemotes.IsOther(remote.Host)) return "";
        // A name without a dot is an SSH alias of this computer, not a web address.
        if (remote.Kind == "ssh") return remote.Host.Contains('.') && ForgeAddress.Parse(remote.Host) is { Problem: null, Root: var ssh } ? ssh : "";
        var parts = remote.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "";
        var host = remote.Host.Contains(':') && !remote.Host.StartsWith('[') ? "[" + remote.Host + "]" : remote.Host;
        var port = remote.Port == (remote.Scheme == "http" ? 80 : 443) ? "" : ":" + remote.Port.ToString(CultureInfo.InvariantCulture);
        return ForgeAddress.Parse(remote.Scheme + "://" + host + port + string.Concat(parts[..^2].Select(p => "/" + p))) is { Problem: null, Root: var root } ? root : "";
    }

    private async Task<string> UserOfAsync(string login, CancellationToken ct)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse((await tea.ApiAsync(Path.GetTempPath(), login, "/user", ct)).Body);
            return Tea.Text(json.RootElement, "login");
        }
        catch (Exception error) when (GiteaBrowser.IsExpected(error)) { return ""; }
    }

    // A read that was already running may have started before the change; the second one cannot have.
    private async Task ReadLoginsAsync(CancellationToken ct)
    {
        await remotes.RefreshAsync(ct, force: true);
        await remotes.RefreshAsync(ct, force: true);
    }

    private TeaLogin? Of(string root, string user) => remotes.Logins.FirstOrDefault(l => ForgeAddress.Same(l.Url, root) && l.User.Equals(user, StringComparison.OrdinalIgnoreCase));

    /// <summary>A free login name after the server, as tea makes them (<c>host</c>, then <c>host_user</c>), with a number when both are taken.</summary>
    private string NewName(string root, string user)
    {
        var uri = new Uri(root);
        var host = new string([.. (uri.IsDefaultPort ? uri.Host : uri.Host + "-" + uri.Port.ToString(CultureInfo.InvariantCulture)).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '-')]).Trim('-');
        bool Free(string name) => !remotes.Logins.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var names = new[] { host, host + "_" + user }.Where(n => !n.EndsWith('_')).Concat(Enumerable.Range(2, 1000).Select(n => host + "_" + n.ToString(CultureInfo.InvariantCulture)));
        return names.First(n => Free(n) && Tea.IsLoginName(n));
    }

    private static string Checked(string name) => Tea.IsLoginName(name) ? name : throw new ForgeSignInException("tereditor cannot change a login with this name.");

    private async Task TeaAsync(IReadOnlyList<string> args, TimeSpan timeout, Dictionary<string, string?> environment)
    {
        RepoHostToolResult result;
        try { result = await run("tea", Path.GetTempPath(), args, timeout, environment, CancellationToken.None); }
        catch (Win32Exception) { throw new ForgeSignInException(Tea.Missing); }
        catch (TimeoutException) { throw new ForgeSignInException("tea did not finish in time."); }
        if (result.ExitCode != 0) throw new ForgeSignInException(Reason(result.Error + result.Output));
    }

    private async Task<RepoHostToolResult> StreamAsync(IReadOnlyList<string> args, Action<string> line, CancellationToken ct)
    {
        try { return await ForgeSignInTool.RunAsync(Program, args, Environment(), line, ct); }
        catch (Win32Exception) { throw new ForgeSignInException(Tea.Missing); }
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority + uri.AbsolutePath.TrimEnd('/') : url;

    /// <summary>A plain reason for what tea printed. tea's own text is never shown: it names commands, and may repeat what it was given.</summary>
    internal static string Reason(string text)
    {
        bool Says(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
        return Says("flag provided but not defined", "No help topic") ? "This version of tea is too old for this sign-in. Update tea, or use an access token."
            : Says("timed out after") ? "The browser sign-in took longer than one minute. Try again."
            : Says("access_denied") ? "You declined the sign-in in the browser."
            : Says("Redirect URL not registered", "no authorization code", "invalid_client", "unauthorized_client") ? "The server does not know tea for browser sign-in. Use an access token."
            : Says("secure store") ? "tea could not save the login in this computer's key store. Use an access token."
            : Says("already been used", "already exists") ? "tea already has a login with this name or token. Sign out of it first."
            : Says("x509", "certificate") ? "The server's certificate is not trusted on this computer."
            : Says("no such host", "connection refused", "dial tcp", "i/o timeout") ? "tea could not reach the server."
            : Says("does not exist") ? "tea no longer has this login."
            : Says("token exchange failed", "failed to validate token") ? "The server did not complete the browser sign-in. Try again, or use an access token."
            : "tea could not finish the sign-in.";
    }
}