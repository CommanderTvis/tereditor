namespace Tereditor.Plugins.GitHub.Host;

/// <summary>What the browser remembers of the login, dropped when the logins change.</summary>
public sealed partial class GitHubBrowser
{
    /// <summary>Forgets whose login it is and what it may do in each repository, so the next read asks again.</summary>
    internal void ForgetLogins()
    {
        account = null;
        repos.Clear();
    }
}
