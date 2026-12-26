using System.Text.RegularExpressions;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>
/// The sentences for a missing tool, a missing or refused login and a missing permission. gh's own errors name commands to run; these replace
/// them, and <see cref="GitHubSignIn"/> knows from the same sentences which button helps.
/// </summary>
internal static partial class GitHubAccess
{
    public const string NotInstalled = "The GitHub command-line tool gh is not installed on the computer that runs tereditor's host.";
    public const string NotSignedIn = "You are not signed in to GitHub.";
    public const string Refused = "GitHub did not accept the login. Sign in again.";

    /// <summary>The sentence for one missing permission (a token scope of GitHub).</summary>
    public static string Lacks(string scope) => "Your GitHub login may lack the " + scope + " permission.";

    /// <summary>The permission a sentence of <see cref="Lacks"/> names, or null.</summary>
    public static string? ScopeOf(string problem) => LacksRule().Match(problem) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Whether a text is a GitHub scope name, so it can be an argument of gh.</summary>
    public static bool IsScope(string scope) => ScopeRule().IsMatch(scope);

    /// <summary>gh's error as a sentence for the screen: about the login or a permission in words of this app, else gh's first line without commands.</summary>
    public static string Plain(string error, string fallback)
    {
        var text = error.Trim();
        if (text.Length == 0) return fallback;
        if (NeedsRule().Match(text) is { Success: true } needs) return Lacks(needs.Groups[1].Value);
        if (Says(text, "HTTP 401", "Bad credentials", "authentication token is invalid", "token is no longer valid", "The token in ")) return Refused;
        if (Says(text, "gh auth login", "not logged in", "no oauth token", "GH_TOKEN environment variable")) return NotSignedIn;
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.Contains("gh auth", StringComparison.Ordinal));
        return line ?? fallback;
    }

    private static bool Says(string text, params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"may lack the ([a-z][a-z_:]{1,39}) permission")]
    private static partial Regex LacksRule();

    [GeneratedRegex("^[a-z][a-z_:]{1,39}$")]
    private static partial Regex ScopeRule();

    // "This API operation needs the "read:packages" scope", "... requires one of the following scopes: ['read:org']", "gh auth refresh -s project".
    [GeneratedRegex(@"(?:needs the ""|following scopes: \[['""]|gh auth refresh (?:-h \S+ )?(?:-s|--scopes) )([a-z][a-z_:]{1,39})")]
    private static partial Regex NeedsRule();
}
