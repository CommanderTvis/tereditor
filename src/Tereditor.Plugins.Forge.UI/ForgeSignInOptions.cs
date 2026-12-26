namespace Tereditor.Plugins.Forge.UI;

/// <summary>How a forge signs in, for the shared accounts section and form. The forge's host half does the work through <see cref="ForgeSignInMethods"/>.</summary>
/// <param name="Tool">The command-line tool that keeps the logins, as a name in a sentence.</param>
/// <param name="InstallPage">The page that says how to install the tool.</param>
/// <param name="AddFirst">The button's label while there is no account.</param>
/// <param name="AddMore">The button's label when there is one.</param>
public sealed record ForgeSignInOptions(string Tool, string InstallPage, string AddFirst, string AddMore)
{
    /// <summary>What the forge calls its account place in a sentence ("Sign in to …") when the form asks for no address.</summary>
    public string Place { get; init; } = "";

    /// <summary>The form asks which server; false for a forge with one.</summary>
    public bool ServerChoice { get; init; }

    /// <summary>The page of a server where a user makes an access token, given the server's root; null when the forge takes no token.</summary>
    public Func<string, string>? TokenPage { get; init; }

    /// <summary>One line that names the permissions the token needs.</summary>
    public string TokenPermissions { get; init; } = "";

    /// <summary>The tool opens the browser and waits for it on the host's own computer, so the browser way is offered only when that is this one.</summary>
    public bool BrowserOnHost { get; init; }

    /// <summary>A line under the wait for the browser, such as a time limit of the tool.</summary>
    public string BrowserNote { get; init; } = "";
}
