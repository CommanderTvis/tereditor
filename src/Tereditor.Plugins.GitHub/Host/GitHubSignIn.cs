using System.ComponentModel;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>
/// Signing in to and out of github.com through gh, which keeps the accounts and tokens (checked against the source of gh 2.108.0). gh runs without
/// a terminal, so it asks nothing: it prints a one-time code and GitHub's page, and waits. It opens no browser, uploads no SSH key
/// (<c>--skip-ssh-key</c>), and changes neither its Git protocol setting nor the user's Git config, which it only offers in a terminal.
/// </summary>
public sealed partial class GitHubSignIn(ToolRunner run, GitHubBrowser browser)
{
    internal const string Page = "https://github.com/login/device";
    private const string HostName = "github.com";
    private const string FromEnvironment = "gh uses a token from the environment (GH_TOKEN or GITHUB_TOKEN), so tereditor cannot change the login. Remove that variable and restart tereditor to sign in here.";
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    // BROWSER is dropped too: the user's click opens the page, on the computer they sit at.
    private static readonly Dictionary<string, string?> GhEnvironment = new()
    {
        ["GH_PROMPT_DISABLED"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["NO_COLOR"] = "1",
        ["GH_NO_UPDATE_NOTIFIER"] = "1",
        ["GH_BROWSER"] = null,
        ["BROWSER"] = null
    };

    private static bool Offline => Environment.GetEnvironmentVariable("TEREDITOR_GH_OFFLINE") == "1";

    /// <summary>The program of a browser sign-in; a check names its fake.</summary>
    internal string Program { get; init; } = "gh";

    internal sealed record Account(string Name, string Source, bool Active, bool SignedIn, bool Refused, string Scopes)
    {
        // A login gh stores names a file or a key store; a token variable stands alone in upper case.
        public bool Stored => !Source.EndsWith("_TOKEN", StringComparison.Ordinal);
    }

    /// <summary>Every github.com account gh holds as a settings row. No account is an empty list, not a problem.</summary>
    public async Task<ForgeLogins> LoginsAsync(CancellationToken ct)
    {
        try
        {
            if (Offline) return new([], "GitHub is switched off for this session.");
            return new([.. (await AccountsAsync(ct)).Select(a => new ForgeLogin(a.Name, a.Name + " on GitHub", "https://" + HostName, a.SignedIn,
                a.Refused ? GitHubAccess.Refused : (a.SignedIn ? "Signed in" : "GitHub did not answer in time") + (a.Active ? " · in use" : " · not in use")
                + (a.Stored ? "" : " · from the environment variable " + a.Source) + (a.Scopes.Length > 0 ? " · permissions: " + a.Scopes : ""))
            { Refused = a.Refused, CanSignOut = a.Stored })]);
        }
        catch (Win32Exception) { return new([], GitHubAccess.NotInstalled, true); }
        catch (TimeoutException) { return new([], "gh did not answer in time."); }
    }

    /// <summary>One sign-in, for <see cref="ForgeSignInFlows"/>. Returns a note for the user, or an empty text.</summary>
    public async Task<string> RunAsync(ForgeStartSignIn request, Action<string, string> page, CancellationToken ct)
    {
        if (Offline) throw new ForgeSignInException("GitHub is switched off for this session.");
        IReadOnlyList<Account> before;
        try { before = await AccountsAsync(ct); }
        catch (Win32Exception) { throw new ForgeSignInException(GitHubAccess.NotInstalled); }
        catch (TimeoutException) { throw new ForgeSignInException("gh did not answer in time."); }
        if (before.Any(a => !a.Stored)) throw new ForgeSignInException(FromEnvironment);
        List<string> args = request.Way switch
        {
            // An account of its own can only ask for a permission once it exists; without one the sign-in asks for both.
            ForgeSignInWays.Access when !GitHubAccess.IsScope(request.Scope) => throw new ForgeSignInException("GitHub has no such permission."),
            ForgeSignInWays.Access when before.Count > 0 => ["auth", "refresh", "--hostname", HostName, "--scopes", request.Scope],
            ForgeSignInWays.Access => ["auth", "login", "--web", "--hostname", HostName, "--skip-ssh-key", "--scopes", request.Scope],
            ForgeSignInWays.Browser => ["auth", "login", "--web", "--hostname", HostName, "--skip-ssh-key"],
            _ => throw new ForgeSignInException("GitHub sign-in works in the browser only.")
        };
        RepoHostToolResult result;
        // Only GitHub's own page is ever offered, whatever gh prints.
        try { result = await ForgeSignInTool.RunAsync(Program, args, GhEnvironment, line => { if (line.Contains("one-time code", StringComparison.OrdinalIgnoreCase) && CodeRule().Match(line) is { Success: true } code) page(Page, code.Value); }, ct); }
        catch (Win32Exception) { throw new ForgeSignInException(GitHubAccess.NotInstalled); }
        if (result.ExitCode != 0) throw new ForgeSignInException(Reason(result.Error + result.Output));
        if (request.LoginId.Length == 0) return "";
        var after = await AccountsAsync(CancellationToken.None);
        return after.FirstOrDefault(a => a.Active) is { } active && !active.Name.Equals(request.LoginId, StringComparison.OrdinalIgnoreCase)
            ? $"You signed in as {active.Name}. The login of {request.LoginId} is still there and still needs a sign-in." : "";
    }

    /// <summary>Removes one account from gh. Other accounts stay, and gh switches to one of them.</summary>
    public async Task<ForgeChangeResult> SignOutAsync(string name)
    {
        try
        {
            if (Offline) return new(false, "GitHub is switched off for this session.");
            if (!NameRule().IsMatch(name)) return new(false, "tereditor cannot sign out an account with this name.");
            var result = await run("gh", Path.GetTempPath(), ["auth", "logout", "--hostname", HostName, "--user", name], Short, GhEnvironment, CancellationToken.None);
            return result.ExitCode == 0 ? new(true) : new(false, Reason(result.Error + result.Output));
        }
        catch (Win32Exception) { return new(false, GitHubAccess.NotInstalled); }
        catch (TimeoutException) { return new(false, "gh did not answer in time."); }
    }

    public Task ChangedAsync() { browser.ForgetLogins(); return Task.CompletedTask; }

    /// <summary>What helps against a problem text of this plugin.</summary>
    public static ForgeFix FixFor(string problem) =>
        problem.Contains(GitHubAccess.NotInstalled, StringComparison.Ordinal) ? new(ForgeFix.Install)
        : GitHubAccess.ScopeOf(problem) is { } scope ? new(ForgeFix.Access, Scope: scope)
        : problem.Contains(GitHubAccess.NotSignedIn, StringComparison.Ordinal) || problem.Contains(GitHubAccess.Refused, StringComparison.Ordinal) ? new(ForgeFix.SignIn)
        : new(ForgeFix.None);

    /// <summary>
    /// Lets Git use the GitHub login for pushes over https: <c>gh auth setup-git</c>, which adds gh as the credential helper of github.com to the
    /// user's Git config. Only the button that says so calls it.
    /// </summary>
    public async Task<ForgeChangeResult> UseForGitAsync()
    {
        try
        {
            if (Offline) return new(false, "GitHub is switched off for this session.");
            var result = await run("gh", Path.GetTempPath(), ["auth", "setup-git", "--hostname", HostName], Short, GhEnvironment, CancellationToken.None);
            return result.ExitCode == 0 ? new(true) : new(false, GitHubAccess.Plain(result.Error + result.Output, "gh could not change the Git settings."));
        }
        catch (Win32Exception) { return new(false, GitHubAccess.NotInstalled); }
        catch (TimeoutException) { return new(false, "gh did not answer in time."); }
    }

    private async Task<IReadOnlyList<Account>> AccountsAsync(CancellationToken ct)
    {
        var status = await run("gh", Path.GetTempPath(), ["auth", "status", "--hostname", HostName], Short, GhEnvironment, ct);
        return Accounts(status.Output + "\n" + status.Error);
    }

    /// <summary>The accounts in the text of gh auth status, in its order; the lines of older versions ("as NAME") too.</summary>
    internal static IReadOnlyList<Account> Accounts(string text)
    {
        var accounts = new List<Account>();
        foreach (var line in text.Split('\n'))
        {
            if (HeadRule().Match(line) is { Success: true } head)
            {
                var said = head.Groups[1].Value;
                accounts.Add(new(head.Groups[2].Value, head.Groups[3].Value, false, said.StartsWith("Logged", StringComparison.Ordinal), said.StartsWith("Failed", StringComparison.Ordinal), ""));
            }
            else if (accounts.Count == 0) continue;
            else if (line.Contains("Active account: true", StringComparison.Ordinal)) accounts[^1] = accounts[^1] with { Active = true };
            else if (line.IndexOf("Token scopes:", StringComparison.Ordinal) is >= 0 and var at) accounts[^1] = accounts[^1] with { Scopes = line[(at + 13)..].Replace("'", "", StringComparison.Ordinal).Trim() };
        }
        // Before gh kept several accounts it did not mark the one it uses.
        if (accounts.Count == 1) accounts[0] = accounts[0] with { Active = true };
        return accounts;
    }

    /// <summary>A plain reason for what gh printed; its own text names commands and is never shown.</summary>
    internal static string Reason(string text)
    {
        bool Says(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
        return Says("environment variable is being used") ? FromEnvironment
            : Says("access_denied", "authorization request was denied") ? "You declined the sign-in in the browser."
            : Says("expired") ? "The code expired. Start again for a new one."
            : WrongAccount().Match(text) is { Success: true } wrong ? $"You signed in as {wrong.Groups[1].Value} in the browser, which is not the account in use. Switch the account on github.com, then try again."
            : Says("unknown flag", "unknown command") ? "This version of gh is too old for this. Update gh, then try again."
            : Says("no such host", "connection refused", "dial tcp", "i/o timeout", "error connecting") ? "gh could not reach GitHub. Check your network."
            : Says("keyring", "key store") ? "gh could not save the login in this computer's key store."
            : Says("not logged in") ? "gh no longer has this login."
            : "gh could not finish. Try again.";
    }

    [GeneratedRegex(@"(Logged in|Failed to log in|Timeout trying to log in) to github\.com (?:account|as) (\S+)(?: \(([^)]*)\))?")]
    private static partial Regex HeadRule();

    [GeneratedRegex(@"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b")]
    private static partial Regex CodeRule();

    [GeneratedRegex(@"received credentials for ([A-Za-z0-9_-]{1,100})")]
    private static partial Regex WrongAccount();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,99}$")]
    private static partial Regex NameRule();
}