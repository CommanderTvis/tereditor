using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Account tab's sign-in sources (<c>paths.py</c>, <c>server.py</c>): the two login files by existence only, never opened, read or listed for
/// the editor, and the credential variables by whether they are set. The agent picks the method; nothing here says which one it tries first.
/// </summary>
internal static class AntigravityAccount
{
    public static IReadOnlyList<AcpChildValue> Read(AntigravityPlace place, IReadOnlyList<string> set)
    {
        var values = new List<AcpChildValue>
        {
            Login(place, "acp_token.json", "Google login"),
            Login(place, "acp_business_token.json", "Gemini Enterprise login")
        };
        foreach (var (name, what) in Variables)
            values.Add(new("account", name, set.Contains(name) ? "Set" : "Not set") { Note = what, Open = false });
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

    // Existence only: the file holds the login's tokens.
    private static AcpChildValue Login(AntigravityPlace place, string name, string label)
    {
        var path = Path.Combine(place.AcpDirectory, name);
        return new("account", label, File.Exists(path) ? "Saved" : "None") { Path = path, Open = false };
    }
}