using System.Reflection;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Gitea;
using Tereditor.Plugins.Gitea.Host;
using Tereditor.Plugins.Gitea.UI;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.Host;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.UI.Panels;

using PluginDisposer = Tereditor.Plugins.Api.Host.PluginDisposer;

namespace Tereditor.Checks;

/// <summary>
/// Signing in to Gitea and GitHub in the app, over fake tea and gh programs that run as real processes and a fake server on this computer: the
/// real host halves and screens. A real sign-in is not covered.
/// </summary>
internal static partial class ForgeSignInChecks
{
    private const string Secret = "s3cr3t-token-value-0123456789";
    private const string Bearer = "token " + Secret;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Rig(SignInHostContext Host, SignInUiContext Ui, IPluginUIContext Context, PluginDisposer? End) : IAsyncDisposable
    {
        public ValueTask<T> Ask<P, T>(PluginMethod<P, T> method, P request) => Context.RequestAsync(method, request);
        public ValueTask DisposeAsync() => End?.Invoke() ?? ValueTask.CompletedTask;
    }

    private static async Task<Rig> Make(PluginHostModule module, string id, params (string Name, string Url)[] remotes)
    {
        var context = DispatchProxy.Create<IPluginHostContext, SignInHostContext>();
        var host = (SignInHostContext)(object)context;
        host.PluginId = id; host.Remotes = remotes;
        var end = await module.ActivateAsync(context);
        var ui = DispatchProxy.Create<IPluginUIContext, SignInUiContext>();
        var state = (SignInUiContext)(object)ui;
        state.PluginId = id; state.Host = host;
        return new(host, state, ui, end);
    }

    /// <summary>Asks a sign-in how it goes until <paramref name="done"/> says so.</summary>
    private static async Task<ForgeSignInFlow> Until(Rig rig, ForgeSignInFlow flow, Func<ForgeSignInFlow, bool> done, string what)
    {
        for (var i = 0; i < 600; i++)
        {
            if (done(flow)) return flow;
            if (flow.Ended) break;
            await Task.Delay(25);
            flow = await rig.Ask(ForgeSignInMethods.Flow, new ForgeSignInFlowQuery(flow.Id));
        }
        throw new InvalidOperationException($"{what}: the sign-in stands at {flow.State} \"{flow.Message}\"");
    }

    private static async Task<ForgeSignInFlow> End(Rig rig, ForgeStartSignIn start) => await Until(rig, await rig.Ask(ForgeSignInMethods.Start, start), f => f.Ended, start.Way);
    private static async Task<ForgeSignInFlow> Browser(Rig rig, ForgeStartSignIn start) => await Until(rig, await rig.Ask(ForgeSignInMethods.Start, start), f => f.State == ForgeSignInFlow.Waiting, "The browser page");

    // A forced read of tea's logins answers for the moment it was asked: a run already under way started before what the caller
    // knows of (a login added, tea removed), so it is not the caller's answer. The file watcher starts such a run by itself.
    private static async Task ForcedReadSeesLaterChanges()
    {
        var answers = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<RepoHostToolResult>>();
        Tereditor.Plugins.Gitea.Host.ToolRunner run = (_, _, _, _, _, _) =>
        {
            var answer = new TaskCompletionSource<RepoHostToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            answers.Enqueue(answer);
            return new(answer.Task);
        };
        async Task<TaskCompletionSource<RepoHostToolResult>> Asked()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            TaskCompletionSource<RepoHostToolResult>? answer;
            while (!answers.TryDequeue(out answer))
            {
                Require(DateTime.UtcNow < deadline, "tea is run for the forced read");
                await Task.Yield();
            }
            return answer;
        }
        static RepoHostToolResult Listed(string name) => new(0, $$"""[{"name":"{{name}}","url":"https://git.example.com","user":"u"}]""", "");
        var held = Tea.OfflineOverride;
        Tea.OfflineOverride = false;
        try
        {
            var remotes = new GiteaRemotes(run, new Tea(run));
            var early = remotes.RefreshAsync(default, force: true);
            var first = await Asked();
            var late = remotes.RefreshAsync(default, force: true);
            var alsoLate = remotes.RefreshAsync(default, force: true);
            first.SetResult(Listed("before"));
            await early;
            var second = await Asked();
            Require(!late.IsCompleted && !alsoLate.IsCompleted, "A forced read does not take the answer of a run that started before it");
            second.SetResult(Listed("after"));
            await late; await alsoLate;
            Require(remotes.Logins is [{ Name: "after" }] && answers.IsEmpty, "The forced reads see what changed, and share one run: " + string.Join(", ", remotes.Logins.Select(login => login.Name)));
        }
        finally { Tea.OfflineOverride = held; }
    }

    internal static async Task RunHost()
    {
        Addresses();
        await ForcedReadSeesLaterChanges();
        if (OperatingSystem.IsWindows()) { Console.WriteLine("PASS Forge sign-in: addresses (the fake tea and gh need a POSIX shell, so the flows are not covered on Windows)"); return; }
        Tea.OfflineOverride = false;
        try
        {
            await GiteaToken();
            await GiteaBrowserFlow();
            await GitHubFlow();
        }
        finally { Tea.OfflineOverride = null; }
        Console.WriteLine("PASS Forge sign-in, host: a token reaches tea only in its environment and no other server, browser sign-in waits, cancels, fails and replaces without a duplicate, sign out removes one login, gh gets no Git or SSH change, and no text names a command");
    }

    private static void Addresses()
    {
        foreach (var (typed, root) in new[] { ("git.example.com", "https://git.example.com"), (" https://git.example.com:8443/code/ ", "https://git.example.com:8443/code"), ("http://localhost:3000", "http://localhost:3000") })
            Require(ForgeAddress.Parse(typed) is { Problem: null } parsed && parsed.Root == root, typed + " reads as " + ForgeAddress.Parse(typed));
        foreach (var bad in new[] { "", "ftp://x.example", "https://ann:pw@git.example.com", "https://git.example.com/?a=b", "--upload-pack=x y", "https://git.example.com\\evil", "javascript://x" })
            Require(ForgeAddress.Parse(bad) is { Problem: { } why, Root: "" } && !why.Contains("pw", StringComparison.Ordinal), "The address \"" + bad + "\" is refused");
        Require(!ForgeAddress.Unencrypted("http://127.0.0.1:3000") && ForgeAddress.Unencrypted("http://git.example.com") && !ForgeAddress.Unencrypted("https://git.example.com"), "Only http to another computer needs the user's word");
        foreach (var (remote, server) in new[]
        {
            ("https://ann:pw@git.example.com:8443/code/o/r.git", "https://git.example.com:8443/code"), ("git@git.example.com:o/r.git", "https://git.example.com"), ("ssh://git@git.example.com:2222/o/r.git", "https://git.example.com"),
            ("git@alias:o/r.git", ""), ("https://github.com/o/r", ""), ("--upload-pack=x", ""), ("/srv/git/r.git", "")
        })
            Require(GiteaSignIn.Server(remote) == server, "The server of " + remote + " is " + GiteaSignIn.Server(remote));
    }

    /// <summary>No text that reached the screen's side names a command or holds a token, and no argument, log line or environment of a wrong program does.</summary>
    private static void Clean(Rig rig, FakeSignInTools tools)
    {
        foreach (var answer in rig.Ui.Answers)
        {
            Require(!answer.Contains(Secret, StringComparison.Ordinal), "An answer to the screen holds the token: " + answer);
            Require(!CommandText().IsMatch(answer), "A text names a command: " + answer);
        }
        Require(rig.Host.Log.All(line => !line.Contains(Secret, StringComparison.Ordinal)), "A log line holds the token");
        Require(tools.Calls("tea").Concat(tools.Calls("gh")).All(line => !line.Contains(Secret, StringComparison.Ordinal)), "The token is an argument");
    }

    private static async Task GiteaToken()
    {
        using var tools = new FakeSignInTools();
        using var server = new FakeGiteaServer();
        using var other = new FakeGiteaServer();
        await using var rig = await Make(new GiteaHost(), GiteaContract.Id, ("origin", server.Root + "/alice/demo.git"));
        var changes = 0;
        rig.Host.Published += (channel, _) => { if (channel == ForgeMethods.RemotesChanged.Name) Interlocked.Increment(ref changes); };
        Require((await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery())) is { Problem: null, Logins.Count: 0, ToolMissing: false }, "No login is an empty list");
        Require((await rig.Ask(ForgeMethods.Remotes, new ForgeRemotesParams("w"))).Remotes.Count == 0, "A remote without a login is not served");
        Require((await rig.Ask(ForgeSignInMethods.Offers, new ForgeRemotesParams("w"))).Addresses.SequenceEqual([server.Root]), "The remote's server is offered for a sign-in");

        server.Tokens[Bearer] = (200, "{\"login\":\"alice\"}"); tools.TokenUser("alice");
        var token = new ForgeStartSignIn(ForgeSignInWays.Token) { Address = server.Root + "/", Token = Secret };
        Require(!token.ToString().Contains(Secret, StringComparison.Ordinal), "The request prints no token");
        var done = await End(rig, token);
        Require(done.State == ForgeSignInFlow.Done && changes > 0, "A good token signs in and the logins are told to have changed: " + done);
        Require(tools.TeaLogins() is [var login] && login.EndsWith(" alice " + Secret, StringComparison.Ordinal), "tea got the token in its environment: " + string.Join(", ", tools.TeaLogins()));
        var add = tools.Calls("tea").Single(call => call.StartsWith("tea\tlogin\tadd", StringComparison.Ordinal)).Split('\t');
        Require(add.Length == 5 && add[3].StartsWith("--name=127.0.0.1-", StringComparison.Ordinal) && add[4] == "--url=" + server.Root, "tea login add gets a name and the address only: " + string.Join(' ', add));
        Require(tools.Env("tea").Split("== ").Where(call => call.Contains(Secret, StringComparison.Ordinal)).All(call => call.StartsWith("login add", StringComparison.Ordinal)), "Only tea login add gets the token");
        Require(server.Requests.Where(r => r.Authorization.Length > 0).All(r => r.Path == "/api/v1/user") && server.Requests.First() is { Path: "/api/v1/version", Authorization: "" }, "The server is asked what it is before it gets the token");
        var logins = await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery());
        Require(logins.Logins is [{ SignedIn: true, Refused: false, CanSignOut: true } row] && row.Title.StartsWith("alice on 127.0.0.1:", StringComparison.Ordinal), "The row shows the new account: " + string.Join(", ", logins.Logins));
        Require((await rig.Ask(ForgeMethods.Remotes, new ForgeRemotesParams("w"))).Remotes is [{ Name: "origin", Repo: "alice/demo" }], "The remote is served without a restart");

        // A refused login: the row, the fix with the remote's own login, and a sign-in that replaces it, keeping its name, the default mark and the other account.
        var name = tools.TeaLogins()[0].Split(' ')[0];
        tools.TeaLogin("bob-login", server.Root, "bob");
        File.WriteAllText(Path.Combine(tools.Root, "tea", "refused", name), "");
        Require(tools.TeaDefault() == name, "The first login is tea's default");
        logins = await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery());
        Require(logins.Logins.Count == 2 && logins.Logins.Single(l => l.Id == name) is { Refused: true, SignedIn: false, Detail: var why } && why.Contains(Tea.Refused, StringComparison.Ordinal), "A login the server refuses says so");
        var fix = await rig.Ask(ForgeSignInMethods.Fix, new ForgeFixQuery("w", Tea.Refused));
        Require(fix.Kind == ForgeFix.SignIn && fix.Address == server.Root && fix.LoginId.Length > 0, "A refused login leads to its own server's form: " + fix);
        server.Tokens["token " + "bobs-token"] = (200, "{\"login\":\"bob\"}");
        var wrong = await End(rig, new(ForgeSignInWays.Token) { Address = server.Root, LoginId = name, Token = "bobs-token" });
        Require(wrong.State == ForgeSignInFlow.Failed && wrong.Message.Contains("belongs to bob", StringComparison.Ordinal) && tools.TeaLogins().Length == 2, "A token of another account replaces nothing: " + wrong.Message);
        done = await End(rig, new(ForgeSignInWays.Token) { Address = server.Root, LoginId = name, Token = Secret });
        Require(done.State == ForgeSignInFlow.Done && tools.TeaLogins().Length == 2 && tools.TeaLogins().Any(l => l.StartsWith(name + " ", StringComparison.Ordinal)) && tools.TeaDefault() == name, "Signing in again keeps one login of that name, the default mark and the other account: " + string.Join(", ", tools.TeaLogins()) + " / " + tools.TeaDefault());
        // The same account added again is the same login, not a second one.
        done = await End(rig, token);
        Require(done.State == ForgeSignInFlow.Done && tools.TeaLogins().Length == 2, "Adding an account that is there replaces it");

        var before = tools.Calls("tea").Count(call => call.Contains("login\tadd", StringComparison.Ordinal));
        async Task Fails(ForgeStartSignIn start, string expected, string what)
        {
            var end = await End(rig, start);
            Require(end.State == ForgeSignInFlow.Failed && end.Message.Contains(expected, StringComparison.Ordinal), what + ": " + end.State + " " + end.Message);
        }
        await Fails(token with { Token = "another" }, "did not accept the token", "A refused token");
        server.Tokens["token otp"] = (403, "{\"message\":\"Only signed in user is allowed, two-factor authentication required\"}");
        await Fails(token with { Token = "otp" }, "two-factor", "Two-factor");
        await Fails(token with { Token = "with space" }, "not an access token", "A pasted sentence");
        await Fails(token with { Address = "http://git.example.com" }, "not encrypted", "Plain http to another computer without the user's word");
        await Fails(token with { Address = "http://127.0.0.1:1" }, "could not reach", "An address nothing listens on");
        var asked = other.Requests.Count;
        server.RedirectTo = other.Root;
        await Fails(token, "sends visitors on", "A redirect");
        Require(other.Requests.Count == asked, "A redirect is not followed, so the other server gets nothing");
        server.RedirectTo = null; server.Plain = true;
        await Fails(token, "no Gitea or Forgejo server", "A web page that is not Gitea");
        server.Plain = false; server.Version = "1.21.4";
        await Fails(new(ForgeSignInWays.Browser) { Address = server.Root }, "1.22 or later", "A server without browser sign-in for tea");
        server.Version = "1.26.0"; server.OAuth = false;
        await Fails(new(ForgeSignInWays.Browser) { Address = server.Root }, "turned off", "A server with browser sign-in off");
        server.OAuth = true;
        Require(tools.Calls("tea").Count(call => call.Contains("login\tadd", StringComparison.Ordinal)) == before, "None of these reached tea login add");

        Require((await rig.Ask(ForgeSignInMethods.SignOut, new ForgeSignOutParams("--all"))) is { Ok: false }, "A login name cannot be an option");
        Require((await rig.Ask(ForgeSignInMethods.SignOut, new ForgeSignOutParams("bob-login"))).Ok && tools.TeaLogins() is [var left] && left.StartsWith(name + " ", StringComparison.Ordinal), "Sign out removes the one login");
        tools.Uninstall();
        logins = await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery());
        Require(logins is { ToolMissing: true, Problem: Tea.Missing }, "No tea is said plainly: " + logins.Problem);
        Require((await rig.Ask(ForgeSignInMethods.Fix, new ForgeFixQuery("w", Tea.Missing))).Kind == ForgeFix.Install, "No tea leads to its install page");
        await Fails(token, Tea.Missing, "A sign-in without tea");
        tools.Install();
        Clean(rig, tools);
    }

    private static async Task GiteaBrowserFlow()
    {
        using var tools = new FakeSignInTools();
        using var server = new FakeGiteaServer();
        await using var rig = await Make(new GiteaHost(), GiteaContract.Id, ("origin", server.Root + "/alice/demo.git"));
        var start = new ForgeStartSignIn(ForgeSignInWays.Browser) { Address = server.Root };
        var waiting = await Browser(rig, start);
        Require(waiting.Page.StartsWith(server.Root + "/login/oauth/authorize?", StringComparison.Ordinal) && waiting.Code.Length == 0 && tools.Waits("tea"), "The page of the typed server is offered while tea waits");
        await rig.Ask(ForgeSignInMethods.Flow, new ForgeSignInFlowQuery(waiting.Id, Cancel: true));
        var end = await Until(rig, waiting, f => f.Ended, "Cancel");
        Require(end.State == ForgeSignInFlow.Canceled && !tools.Waits("tea") && tools.TeaLogins().Length == 0, "Cancel stops tea and leaves no login");

        waiting = await Browser(rig, start);
        var second = await Browser(rig, start);
        Require((await Until(rig, waiting, f => f.Ended, "The first of two")).State == ForgeSignInFlow.Canceled, "A new sign-in ends the one before it");
        tools.Deny("tea");
        end = await Until(rig, second, f => f.Ended, "Declined");
        Require(end.State == ForgeSignInFlow.Failed && end.Message.Contains("declined", StringComparison.Ordinal), "A declined sign-in says so: " + end.Message);

        waiting = await Browser(rig, start); tools.Approve("tea", "alice");
        end = await Until(rig, waiting, f => f.Ended, "Approved");
        Require(end is { State: ForgeSignInFlow.Done, Message: "" } && tools.TeaLogins() is [var made] && made.Contains(" alice ", StringComparison.Ordinal), "The browser sign-in makes the login");
        var name = tools.TeaDefault();

        // Again: an OAuth login is renewed in place.
        File.WriteAllText(Path.Combine(tools.Root, "tea", "refused", name), "");
        waiting = await Browser(rig, start with { LoginId = name }); tools.Approve("tea", "alice");
        end = await Until(rig, waiting, f => f.Ended, "Renewed");
        Require(end is { State: ForgeSignInFlow.Done, Message: "" } && tools.TeaLogins().Length == 1 && tools.Calls("tea").Any(call => call == "tea\tlogin\toauth-refresh\t" + name), "An OAuth login is renewed under its name");

        // Again for a login made with a token: tea cannot renew it, so the new one takes its place and its default mark.
        tools.TeaLogin("mine", server.Root, "carol", isDefault: true, refused: true);
        waiting = await Browser(rig, start with { LoginId = "mine" }); tools.Approve("tea", "carol");
        end = await Until(rig, waiting, f => f.Ended, "Replaced");
        Require(end is { State: ForgeSignInFlow.Done, Message: "" } && tools.TeaLogins().Count(l => l.Contains(" carol ", StringComparison.Ordinal)) == 1 && tools.TeaLogins().Length == 2
            && tools.TeaLogins().Any(l => l.StartsWith(tools.TeaDefault() + " ", StringComparison.Ordinal) && l.Contains(" carol ", StringComparison.Ordinal)), "A replaced token login leaves no duplicate and stays the default: " + string.Join(", ", tools.TeaLogins()) + " / " + tools.TeaDefault());
        Require(tools.Calls("tea").All(call => !call.Contains("git-credentials", StringComparison.Ordinal)), "tea is never asked to change Git");
        Clean(rig, tools);
    }

    private static async Task GitHubFlow()
    {
        using var tools = new FakeSignInTools();
        await using var rig = await Make(new GitHubHost(), GitHubContract.Id, ("origin", "https://github.com/o/r.git"));
        Require((await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery())) is { Problem: null, Logins.Count: 0 }, "No account is an empty list");
        var list = await rig.Ask(ForgeMethods.View, new ForgeViewParams("w", "packages", "", []));
        Require(list.Problem == GitHubAccess.NotSignedIn && (await rig.Ask(ForgeSignInMethods.Fix, new ForgeFixQuery("w", list.Problem))).Kind == ForgeFix.SignIn, "Without a login a tab says so and offers a sign-in: " + list.Problem);

        var start = new ForgeStartSignIn(ForgeSignInWays.Browser);
        var waiting = await Browser(rig, start);
        Require(waiting is { Code: "AB12-CD34", Page: "https://github.com/login/device" }, "The code and GitHub's page are offered: " + waiting);
        await rig.Ask(ForgeSignInMethods.Flow, new ForgeSignInFlowQuery(waiting.Id, Cancel: true));
        Require((await Until(rig, waiting, f => f.Ended, "Cancel")).State == ForgeSignInFlow.Canceled && !tools.Waits("gh") && tools.GhAccounts().Length == 0, "Cancel stops gh and leaves no account");
        waiting = await Browser(rig, start); tools.Deny("gh");
        Require((await Until(rig, waiting, f => f.Ended, "Declined")) is { State: ForgeSignInFlow.Failed } no && no.Message.Contains("declined", StringComparison.Ordinal), "A declined sign-in says so");
        waiting = await Browser(rig, start); tools.Approve("gh", "ann");
        Require((await Until(rig, waiting, f => f.Ended, "Approved")).State == ForgeSignInFlow.Done && tools.GhAccounts().SequenceEqual(["ann"]), "The browser sign-in makes the account");
        Require(tools.Calls("gh").Where(call => call.StartsWith("gh\tauth\tlogin", StringComparison.Ordinal)).All(call => call == "gh\tauth\tlogin\t--web\t--hostname\tgithub.com\t--skip-ssh-key"), "gh auth login leaves the Git protocol and SSH keys alone");

        // One more permission, for the one named.
        list = await rig.Ask(ForgeMethods.View, new ForgeViewParams("w", "packages", "", []));
        var fix = await rig.Ask(ForgeSignInMethods.Fix, new ForgeFixQuery("w", list.Problem ?? ""));
        Require(fix is { Kind: ForgeFix.Access, Scope: "read:packages" }, "A missing permission is named and can be allowed: " + list.Problem + " → " + fix);
        waiting = await Browser(rig, new(ForgeSignInWays.Access) { Scope = fix.Scope }); tools.Approve("gh", "bob");
        Require((await Until(rig, waiting, f => f.Ended, "Another account")) is { State: ForgeSignInFlow.Failed } mixed && mixed.Message.Contains("signed in as bob", StringComparison.Ordinal), "Another account in the browser is named");
        waiting = await Browser(rig, new(ForgeSignInWays.Access) { Scope = fix.Scope }); tools.Approve("gh", "ann");
        Require((await Until(rig, waiting, f => f.Ended, "Allowed")).State == ForgeSignInFlow.Done && tools.Calls("gh").Any(call => call == "gh\tauth\trefresh\t--hostname\tgithub.com\t--scopes\tread:packages"), "Only the named permission is asked for");
        Require((await rig.Ask(ForgeMethods.View, new ForgeViewParams("w", "packages", "", []))).Problem is null, "The packages show once the permission is there");
        Require((await End(rig, new(ForgeSignInWays.Access) { Scope = "--insecure-storage" })).State == ForgeSignInFlow.Failed, "A permission name cannot be an option");

        // A refused account beside a good one, signed in again as somebody else, then as itself.
        tools.GhAccount("carol", refused: true);
        var logins = await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery());
        Require(logins.Logins.Count == 2 && logins.Logins.Single(l => l.Id == "carol") is { Refused: true, SignedIn: false } && logins.Logins.Single(l => l.Id == "ann") is { SignedIn: true, Refused: false }, "Each account has its own state: " + string.Join(", ", logins.Logins));
        waiting = await Browser(rig, start with { LoginId = "carol" }); tools.Approve("gh", "ann");
        Require((await Until(rig, waiting, f => f.Ended, "Somebody else")) is { State: ForgeSignInFlow.Done } note && note.Message.Contains("signed in as ann", StringComparison.Ordinal), "Signing in as another account is said");
        waiting = await Browser(rig, start with { LoginId = "carol" }); tools.Approve("gh", "carol");
        Require((await Until(rig, waiting, f => f.Ended, "Again")) is { State: ForgeSignInFlow.Done, Message: "" } && tools.GhAccounts().SequenceEqual(["ann", "carol"]), "Signing in again leaves no duplicate");
        Require((await rig.Ask(ForgeSignInMethods.SignOut, new ForgeSignOutParams("carol"))).Ok && tools.GhAccounts().SequenceEqual(["ann"]) && tools.Calls("gh").Any(call => call == "gh\tauth\tlogout\t--hostname\tgithub.com\t--user\tcarol"), "Sign out removes the one account");
        Require(!(await rig.Ask(ForgeSignInMethods.SignOut, new ForgeSignOutParams("--help"))).Ok, "An account name cannot be an option");
        Require(tools.Calls("gh").All(call => !call.Contains("setup-git", StringComparison.Ordinal) && !call.Contains("\tconfig", StringComparison.Ordinal)), "Signing in and out never touches Git's settings");
        Require((await rig.Ask(GitHubContract.UseForGit, new GitHubUseForGit())).Ok && tools.Calls("gh")[^1] == "gh\tauth\tsetup-git\t--hostname\tgithub.com", "Only the button that says so does");

        tools.Token(Secret);
        logins = await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery());
        Require(logins.Logins is [{ Id: "robot", CanSignOut: false }], "An account from the environment cannot be signed out here");
        Require((await End(rig, start)) is { State: ForgeSignInFlow.Failed } env && env.Message.Contains("GH_TOKEN", StringComparison.Ordinal), "A token in the environment is explained");
        tools.Token(null);
        tools.Uninstall();
        Require((await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery())) is { ToolMissing: true, Problem: GitHubAccess.NotInstalled }, "No gh is said plainly");
        tools.Install();
        Clean(rig, tools);
    }

    // A tool's subcommand, or an order to run something. "tea login add" is one; "tea no longer has this login" is not.
    [GeneratedRegex(@"\b(gh auth|gh repo|tea login|tea api|brew install|apt install|winget)\b|\b[Rr]un: ")]
    private static partial Regex CommandText();

    // ---- The screens ----

    internal static void RunUi()
    {
        if (OperatingSystem.IsWindows()) return;
        Tea.OfflineOverride = false;
        var open = ForgeSignInForm.OpenPage; var ask = ForgeSignInForm.Ask;
        List<string> pages = [];
        var quiet = ForgePane.Quiet;
        ForgePane.Quiet = TimeSpan.Zero;
        ForgeSignInForm.OpenPage = pages.Add; ForgeSignInForm.Ask = TimeSpan.FromMilliseconds(30);
        try { GiteaScreens(pages); GitHubScreens(pages); GiteaRows(); GitHubRows(); }
        finally { ForgeSignInForm.OpenPage = open; ForgeSignInForm.Ask = ask; ForgePane.Quiet = quiet; Tea.OfflineOverride = null; }
        Console.WriteLine("PASS Forge sign-in, screens: one form for both forges, a masked field that empties when sent, the browser only on a click, rows and the Forge pane that follow a change, and Sign in or Allow access… beside a problem");
    }

    private static Button Button(Control root, string name) => ForgeChecks.Named(root, name) as Button ?? throw new InvalidOperationException("No button " + name + " in: " + string.Join(" | ", ForgeChecks.Words(root)));

    private static void Click(Window window, Control root, string name)
    {
        var button = Button(root, name);
        Require(button.IsEffectivelyEnabled && button.IsVisible, name + " can be clicked");
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        ForgeChecks.Frame(window);
    }

    private static bool Shown(Control root, string name) => ForgeChecks.Named(root, name) is { IsEffectivelyVisible: true };
    private static bool Says(Control root, string text) => ForgeChecks.Words(root).Any(word => word.Contains(text, StringComparison.Ordinal));

    private static void NoCommand(Control root, string where)
    {
        foreach (var word in ForgeChecks.Words(root)) Require(!CommandText().IsMatch(word) && !word.Contains(Secret, StringComparison.Ordinal), where + " names a command or shows the token: " + word);
    }

    private static (Rig Rig, Control Page, Window Window) Settings(PluginHostModule host, PluginUIModule ui, string id, (string, string)[] remotes)
    {
        var rig = Task.Run(() => Make(host, id, remotes)).GetAwaiter().GetResult();
        ui.Activate(rig.Context);
        var page = rig.Ui.Section!.Create();
        return (rig, page, ForgeChecks.Show(Framed(page), 720, 620));
    }

    private static ScrollViewer Framed(Control page) => new() { Content = page, Padding = new Thickness(16), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    private static void GiteaScreens(List<string> pages)
    {
        using var tools = new FakeSignInTools();
        using var server = new FakeGiteaServer();
        var (rig, page, window) = Settings(new GiteaHost(), new GiteaUI(), GiteaContract.Id, [("origin", server.Root.Replace("http://", "http://ann:pw@", StringComparison.Ordinal) + "/alice/demo.git")]);
        ForgeChecks.Pump(() => Says(page, "You are not signed in."), "the empty account list");
        Save(window, "gitea-none");

        // The Forge pane says that no forge serves the project, and offers the remote's server.
        var registry = new Tereditor.UI.Plugins.PluginRegistry();
        registry.SetActive(GiteaContract.Id, true);
        registry.AddRepoHostUi(GiteaContract.Id, rig.Ui.RepoHost!);
        PaneBeside(rig, tools);
        var pane = new ForgePane(registry, () => "w", (_, create) => create(), new(() => "", _ => { }, () => ""));
        // The window passes a forge's notice on to the pane; there is no other way it hears of a login.
        rig.Ui.RepoHost!.Forge!.Changed += pane.Nudge;
        var paneWindow = ForgeChecks.Show(pane, 300, 400);
        ForgeChecks.Pump(() => Shown(pane, "ForgeSignInOffer"), "the pane's Sign in button");
        Require(Says(pane, ": You are not signed in to 127.0.0.1:") && !Says(pane, "pw@"), "The button names the server without the remote's user info");
        Save(paneWindow, "pane-offer");
        Click(paneWindow, pane, "ForgeSignInOffer");
        ForgeChecks.Frame(window);
        Require(rig.Ui.Settings.Contains(UiPages.PluginSection(GiteaContract.Id)) && ForgeChecks.Named(page, "ForgeSignInAddress") is TextBox { Text: var filled } && filled == server.Root, "It opens the settings with the server's address filled in");

        // The token way: a masked field that is empty the moment it is sent.
        Click(window, page, "ForgeSignInTokenPage");
        Require(pages.SequenceEqual([server.Root + "/user/settings/applications"]), "The link opens the server's own token page: " + string.Join(", ", pages));
        Click(window, page, "ForgeSignInUseToken");
        var field = (TextBox)ForgeChecks.Named(page, "ForgeSignInToken")!;
        Require(field.PasswordChar != '\0' && Says(page, "repository and issue"), "The token field is masked and the permissions are named");
        Save(window, "gitea-form");
        field.Text = "wrong";
        Click(window, page, "ForgeSignInSendToken");
        Require(string.IsNullOrEmpty(field.Text), "The field is empty the moment the token is sent");
        ForgeChecks.Pump(() => Says(page, "did not accept the token"), "the reason for a refused token");
        Save(window, "gitea-refused-token");
        server.Tokens[Bearer] = (200, "{\"login\":\"alice\"}"); tools.TokenUser("alice");
        field.Text = Secret;
        Click(window, page, "ForgeSignInSendToken");
        ForgeChecks.Pump(() => Says(page, "alice on 127.0.0.1:") && !Shown(page, "ForgeSignInForm"), "the new account's row");
        ForgeChecks.Pump(() => pane.Found.Count == 1 && Shown(pane, "ForgePaneContent"), "the Forge pane to show the remote without a restart");

        // Refused later: the row, a tab's button and the same form in the login's row. The browser way this time.
        var name = tools.TeaDefault();
        File.WriteAllText(Path.Combine(tools.Root, "tea", "refused", name), "");
        var tab = rig.Ui.Documents!.Create(new("w", "labels", "Labels"));
        var tabWindow = ForgeChecks.Show(tab, 720, 400);
        ForgeChecks.Pump(() => Shown(tab, "ForgeFixSignIn"), "Sign in beside a tab's problem");
        Require(Says(tab, Tea.Refused), "The tab says what is wrong");
        Save(tabWindow, "tab-refused");
        var again = Page(rig, out var againWindow);
        ForgeChecks.Pump(() => Shown(again, "ForgeSignInAgain") && Shown(again, "ForgeSignOut"), "Sign in again on the refused row");
        Save(againWindow, "gitea-refused");
        window.Close();
        Click(tabWindow, tab, "ForgeFixSignIn");
        ForgeChecks.Frame(againWindow);
        Require(!Shown(FormIn(againWindow, again, name), "ForgeSignInAddress"), "The fix lands in the login's row, with no address to change");
        pages.Clear();
        File.WriteAllText(Path.Combine(tools.Root, "tea", "refresh", name), "");
        Click(againWindow, again, "ForgeSignInBrowser");
        ForgeChecks.Pump(() => Shown(again, "ForgeSignInOpen"), "the wait for the browser");
        Require(pages.Count == 0, "The page opens again only on a click");
        Save(againWindow, "gitea-waiting");
        Click(againWindow, again, "ForgeSignInOpen");
        Require(pages is [var oauth] && oauth.StartsWith(server.Root + "/login/oauth/authorize?", StringComparison.Ordinal), "The click opens the server's page");
        Click(againWindow, again, "ForgeSignInCancel");
        ForgeChecks.Pump(() => !tools.Waits("tea") && Shown(again, "ForgeSignInBrowser"), "Cancel to stop tea and show the form again");
        Click(againWindow, again, "ForgeSignInBrowser");
        ForgeChecks.Pump(() => Shown(again, "ForgeSignInOpen"), "the wait for the browser");
        tools.Approve("tea", "alice");
        ForgeChecks.Pump(() => Says(again, "You are signed in.") && !Shown(again, "ForgeSignInAgain"), "the row to be good again");
        ForgeChecks.Pump(() => !Shown(tab, "ForgeFixSignIn") && !Says(tab, Tea.Refused), "the tab to load again by itself");

        Click(againWindow, again, "ForgeSignOut");
        Require(tools.TeaLogins().Length == 1 && Shown(again, "ForgeSignOutConfirm"), "Sign out… asks first");
        Save(againWindow, "gitea-sign-out");
        Click(againWindow, again, "ForgeSignOutCancel");
        Require(Shown(again, "ForgeSignOut") && tools.TeaLogins().Length == 1, "Cancel keeps the login");
        Click(againWindow, again, "ForgeSignOut"); Click(againWindow, again, "ForgeSignOutConfirm");
        ForgeChecks.Pump(() => tools.TeaLogins().Length == 0 && Says(again, "You are not signed in."), "the row to go");
        ForgeChecks.Pump(() => Shown(pane, "ForgeSignInOffer"), "the pane to offer the sign-in again");
        NoCommand(again, "The Gitea settings"); NoCommand(pane, "The Forge pane"); NoCommand(tab, "A tab");

        // On a host elsewhere tea's browser cannot come back, so only the token is offered, with the reason.
        rig.Ui.Local = false;
        Click(againWindow, again, "ForgeAddLogin");
        Require(!Shown(again, "ForgeSignInBrowser") && Shown(again, "ForgeSignInNoBrowser") && Shown(again, "ForgeSignInToken"), "A remote host offers the token only and says why");
        ((TextBox)ForgeChecks.Named(again, "ForgeSignInAddress")!).Text = "http://git.example.com";
        ForgeChecks.Frame(againWindow);
        Require(Shown(again, "ForgeSignInAllowHttp"), "Plain http to another computer shows a warning to agree to");
        Save(againWindow, "gitea-remote-host");
        Click(againWindow, again, "ForgeSignInClose");
        tools.Uninstall();
        var bare = Page(rig, out var bareWindow);
        ForgeChecks.Pump(() => Shown(bare, "ForgeInstallTool"), "the install button without tea");
        Save(bareWindow, "gitea-no-tool");
        pages.Clear(); Click(bareWindow, bare, "ForgeInstallTool");
        Require(pages is ["https://gitea.com/gitea/tea#installation"] && !Shown(bare, "ForgeAddLogin"), "It opens tea's install page");
        NoCommand(bare, "The settings without tea");
        tools.Install();
        Clean(rig, tools);
        foreach (var w in new[] { paneWindow, tabWindow, againWindow, bareWindow }) w.Close();
        Task.Run(async () => await rig.DisposeAsync()).GetAwaiter().GetResult();
    }

    /// <summary>The pane beside a forge that works: a server without a login and a forge that failed each have one line with the button that helps.</summary>
    private static void PaneBeside(Rig rig, FakeSignInTools tools)
    {
        var registry = new Tereditor.UI.Plugins.PluginRegistry();
        registry.SetActive(GiteaContract.Id, true); registry.SetActive("github", true);
        registry.AddRepoHostUi(GiteaContract.Id, rig.Ui.RepoHost!);
        registry.AddRepoHostUi("github", new(_ => new Border()) { Forge = new((_, _) => ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([new("upstream", "o/r") { Forge = "GitHub" }]), (_, _) => new TextBlock { Name = "WorkingForge", Text = "Issues" }) });
        var remotes = rig.Host.Remotes;
        // The remote GitHub serves, as the host routes it.
        rig.Host.Remotes = [.. remotes, ("upstream", "https://github.com/o/r.git")];
        rig.Host.Others["https://github.com/o/r.git"] = "github";
        var pane = new ForgePane(registry, () => "w", (_, create) => create(), new(() => "", _ => { }, () => ""));
        var window = ForgeChecks.Show(pane, 420, 260);
        ForgeChecks.Pump(() => Shown(pane, "WorkingForge") && ForgeChecks.Named(pane, "ForgeWaiting_gitea") is null, "the forge that works");
        Require(!Shown(pane, "ForgeSignInOffer"), "A person who never used tea is not told of a server that may not be Gitea's");
        tools.TeaWasUsed = true;
        pane.Sync(force: true);
        ForgeChecks.Pump(() => Shown(pane, "ForgeSignInOffer"), "Sign in on the line of the server without a login");
        Require(Shown(pane, "WorkingForge") && ForgeChecks.Named(pane, "ForgeSignedOut_gitea") is TextBlock { Text: { } line } && line.Contains("You are not signed in to 127.0.0.1:", StringComparison.Ordinal), "The line stands beside the working forge");
        Save(window, "pane-beside");
        tools.Uninstall();
        Task.Run(async () => await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery())).GetAwaiter().GetResult();
        pane.Sync(force: true);
        ForgeChecks.Pump(() => Shown(pane, "ForgeProblem_gitea") && Shown(pane, "ForgeRetry") && Shown(pane, "ForgeInstallTool"), "Retry and what helps on the line of the forge that failed");
        Require(Shown(pane, "WorkingForge") && Says(pane, Tea.Missing) && !Shown(pane, "ForgeSignInOffer"), "The failure gives its reason beside the working forge, in one line");
        Save(window, "pane-problem");
        NoCommand(pane, "The pane beside a working forge");
        window.Close();
        tools.Install(); tools.TeaWasUsed = false; rig.Host.Remotes = remotes;
        Task.Run(async () => await rig.Ask(ForgeSignInMethods.Logins, new ForgeLoginsQuery())).GetAwaiter().GetResult();
    }

    private static Control Page(Rig rig, out Window window)
    {
        var page = rig.Ui.Section!.Create();
        window = ForgeChecks.Show(Framed(page), 720, 620);
        return page;
    }

    private static void GitHubScreens(List<string> pages)
    {
        using var tools = new FakeSignInTools();
        var (rig, page, window) = Settings(new GitHubHost(), new GitHubUI(), GitHubContract.Id, [("origin", "https://github.com/o/r.git")]);
        ForgeChecks.Pump(() => Says(page, "You are not signed in."), "the empty account list");
        pages.Clear();
        Click(window, page, "ForgeAddLogin");
        ForgeChecks.Pump(() => ForgeChecks.Named(page, "ForgeSignInCode") is SelectableTextBlock { Text: "AB12-CD34" }, "the one-time code");
        Require(pages.Count == 0, "No browser opens before the click");
        Click(window, page, "ForgeSignInCopy"); Click(window, page, "ForgeSignInOpen");
        Require(rig.Ui.Copied.SequenceEqual(["AB12-CD34"]) && pages is ["https://github.com/login/device"], "Copy takes the code and the button opens GitHub's page");
        Save(window, "github-code");
        tools.Approve("gh", "ann");
        ForgeChecks.Pump(() => Says(page, "ann on GitHub") && Says(page, "You are signed in."), "the new account's row");
        Save(window, "github-signed-in");

        var tab = rig.Ui.Documents!.Create(new("w", "packages", "Packages"));
        var tabWindow = ForgeChecks.Show(tab, 720, 400);
        ForgeChecks.Pump(() => Shown(tab, "ForgeFixAccess"), "Allow access… beside a missing permission");
        Require(Says(tab, "Allow access…") && Says(tab, "read:packages"), "The tab names the permission");
        Save(tabWindow, "tab-access");
        NoCommand(tab, "The packages tab");
        Click(tabWindow, tab, "ForgeFixAccess");
        ForgeChecks.Pump(() => Shown(page, "ForgeSignInCode") && Says(page, "Allow the read:packages permission"), "the same flow for the permission");
        tools.Approve("gh", "ann");
        ForgeChecks.Pump(() => Says(page, "The permission is allowed.") && !Shown(tab, "ForgeFixAccess"), "the tab to load again");
        Require(tools.Calls("gh").Count(call => call.Contains("\trefresh\t", StringComparison.Ordinal)) == 1, "One request for the one permission");

        // Leaving the page ends a sign-in, so nothing waits behind the user's back.
        Click(window, page, "ForgeAddLogin");
        ForgeChecks.Pump(() => Shown(page, "ForgeSignInCode"), "a second account's code");
        window.Content = null; ForgeChecks.Frame(window);
        ForgeChecks.Pump(() => !tools.Waits("gh"), "gh to end with the page");
        NoCommand(page, "The GitHub settings");

        foreach (var problem in new[] { "unauthenticated", "missing", "pushAuth" }) SetupDialog(rig, tools, problem);
        Clean(rig, tools);
        window.Close(); tabWindow.Close();
        Task.Run(async () => await rig.DisposeAsync()).GetAwaiter().GetResult();
    }

    private static void SetupDialog(Rig rig, FakeSignInTools tools, string problem)
    {
        var owner = ForgeChecks.Show(new Border { Background = Ui.Terminal }, 720, 560);
        var asked = GitHubDialogs.SetupAsync(owner, new(problem, problem == "pushAuth" ? "" : "https://github.com/o/r/compare/a...b"), "linux", rig.Context);
        ForgeChecks.Frame(owner);
        var dialog = DialogWindow.On(owner).OfType<DialogWindow>().Single();
        NoCommand(dialog, "The PR guidance for " + problem);
        Save(dialog, "pr-" + problem);
        if (problem == "unauthenticated")
        {
            Click(owner, dialog, "ForgeSignInBrowser");
            ForgeChecks.Pump(() => ForgeChecks.Named(dialog, "ForgeSignInCode") is not null, "the code in the dialog");
            tools.Approve("gh", "ann");
            ForgeChecks.Pump(() => asked.IsCompleted, "the dialog to close by itself");
            Require(asked.Result == GitHubSetupChoice.Retry, "A sign-in in the dialog tries the PR again");
        }
        else
        {
            if (problem == "pushAuth")
            {
                Require(!tools.Calls("gh").Any(call => call.Contains("setup-git", StringComparison.Ordinal)) && Says(dialog, "This changes your Git settings"), "The change to Git is said before the click");
                Click(owner, dialog, "PrSetupUseLogin");
                ForgeChecks.Pump(() => Says(dialog, "Git now uses your GitHub login."), "Git to use the login");
            }
            else Require(ForgeChecks.Named(dialog, "ForgeInstallTool") is not null, "A missing gh leads to its install page");
            Click(owner, dialog, "PrSetupRetry");
            ForgeChecks.Pump(() => asked.IsCompleted, "the dialog to close");
        }
        owner.Close();
    }

    /// <summary>One screen, wide and narrow, light and dark, as PNG (RENDER paths).</summary>
    private static void Save(Window window, string name)
    {
        var (width, application, original) = (window.Width, Application.Current!, Ui.Theme);
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
                foreach (var (size, wide) in new[] { ("wide", width), ("narrow", 300.0) })
                {
                    Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                    application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                    window.Width = wide; window.Background = Ui.Terminal;
                    ForgeChecks.Frame(window);
                    using var frame = window.CaptureRenderedFrame();
                    var path = CheckRoot.Artifact("forge-sign-in", $"{name}-{size}-{theme}.png");
                    frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + path);
                    foreach (var control in window.GetLogicalDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c is TextBlock { Text.Length: > 0 } or Avalonia.Controls.Button))
                        if (control.TranslatePoint(new Point(control.Bounds.Width, 0), window) is { } end)
                            Require(end.X <= wide - (window is DialogWindow ? 40 : 0) + 1, $"{name} at {wide} px: {control.Name} {(control as TextBlock)?.Text} runs out of the window ({end.X})");
                }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
        window.Width = width;
        ForgeChecks.Frame(window);
    }
}