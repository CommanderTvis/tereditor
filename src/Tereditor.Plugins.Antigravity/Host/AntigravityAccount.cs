using System.Globalization;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Account tab's sign-in sources: the files each login leaves behind, by existence and modification time only (never opened, read or
/// listed for the editor), and the credential variables by whether they are set. The agent picks the method; nothing here says which one it tries first.
/// Antigravity's docs say the CLI keeps a login in the system keychain, which is never queried, and does not store the API key.
/// </summary>
internal static class AntigravityAccount
{
    /// <summary>
    /// The files that mean "signed in with Google", relative to the home folder. The first is the one a real sign-in wrote (Antigravity CLI's token,
    /// seen on a Mac after a successful login); the second is where the ACP server's own code says it keeps its login.
    /// </summary>
    internal static readonly string[] GoogleFiles = ["antigravity-cli/antigravity-oauth-token", "antigravity-acp/acp_token.json"];

    /// <summary>Where the ACP server's code keeps the Gemini Enterprise login. No real sign-in with it has been seen, so this location is not confirmed.</summary>
    internal static readonly string[] EnterpriseFiles = ["antigravity-acp/acp_business_token.json"];

    public static IReadOnlyList<AcpChildValue> Read(AntigravityPlace place, IReadOnlyList<string> set)
    {
        var values = new List<AcpChildValue>
        {
            // First, as on every agent's Account tab. Antigravity takes no Model source.
            new("account", "Provider", "Antigravity's own provider (built in)") { Open = false },
            Login(place, GoogleFiles, "Google login", "A login kept in the system keychain is not seen."),
            Login(place, EnterpriseFiles, "Gemini Enterprise login", "The location of this login is not confirmed. A login kept in the system keychain is not seen.")
        };
        // The project and location alone sign nobody in: set, they are plain facts.
        foreach (var (name, what) in Variables)
            values.Add(new("account", name, set.Contains(name) ? "Set" : "Not set")
            {
                Note = what,
                Open = false,
                SignIn = !set.Contains(name) ? AcpSignInState.Absent : name.EndsWith("_API_KEY", StringComparison.Ordinal) ? AcpSignInState.SignedIn : AcpSignInState.None
            });
        return values;
    }

    /// <summary>The variables the agent's sign-in methods read, with what each is for.</summary>
    internal static readonly (string Name, string What)[] Variables =
    [
        ("GEMINI_API_KEY", "The Gemini API key method uses it."),
        ("GOOGLE_API_KEY", "The Agent Platform method uses it."),
        ("GOOGLE_CLOUD_PROJECT", "The Agent Platform method uses it with application default credentials."),
        ("GOOGLE_CLOUD_LOCATION", "The Agent Platform method uses it with the project.")
    ];

    // Existence and modification time only: the file holds the login's tokens.
    private static AcpChildValue Login(AntigravityPlace place, string[] files, string label, string missingNote)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(place.Home, file.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(path);
            if (!info.Exists) continue;
            return new("account", label, "Signed in on " + info.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            {
                Path = path,
                Open = false,
                Note = "Signed in on " + info.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ".",
                SignIn = AcpSignInState.SignedIn
            };
        }
        var shown = Path.Combine(place.Home, files[0].Replace('/', Path.DirectorySeparatorChar));
        return new("account", label, "Not signed in") { Path = shown, Open = false, Note = missingNote, SignIn = AcpSignInState.Absent };
    }
}