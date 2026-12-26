namespace Tereditor.Plugins.Gitea.Host;

/// <summary>What the browser remembers per login, dropped when the logins change.</summary>
public sealed partial class GiteaBrowser
{
    /// <summary>Forgets which login serves which remote, and what each login's account may do, so the next read uses the logins as they are now.</summary>
    internal void ForgetLogins()
    {
        targets.Clear();
        facts.Clear();
        viewers.Clear();
    }
}
