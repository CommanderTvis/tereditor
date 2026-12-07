using System.Text;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Pi.Host;

namespace Tereditor.Checks;

/// <summary>The host side of "@" in every chat: listing a directory (the four prefixes, spaces, a bound for a huge one, the host's own home) and what Pi is sent.</summary>
internal static class ChatMentionChecks
{
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static void Run(string root)
    {
        var directory = Path.Combine(root, "mentions");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        var cwd = Path.Combine(directory, "work", "project");
        var home = Path.Combine(directory, "home");
        var outside = Path.Combine(directory, "work", "My Docs");
        foreach (var folder in new[] { Path.Combine(cwd, "src"), Path.Combine(cwd, "My Folder"), home, Path.Combine(home, "Downloads"), outside }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(cwd, "readme.md"), "r");
        File.WriteAllText(Path.Combine(cwd, ".hidden"), "h");
        File.WriteAllText(Path.Combine(cwd, "My Folder", "a b.txt"), "ab");
        File.WriteAllText(Path.Combine(outside, "note.txt"), "n");
        File.WriteAllText(Path.Combine(home, "h.txt"), "h");
        var slash = directory.Replace('\\', '/');
        string List(string prefix, int take = 50) => string.Join(",", ChatFileSearch.ListPath(prefix, cwd, home, take, default).Entries.Select(entry => entry.Name + (entry.IsDirectory ? "/" : "")));

        Require(List("./") == "My Folder/,src/,readme.md", "./ lists the folder, directories first, hiding dot entries: " + List("./"));
        Require(List("../") == "My Docs/,project/", "../ lists the parent: " + List("../"));
        Require(List("~/") == "Downloads/,h.txt" && List("~") == "Downloads/,h.txt", "~ is the home of the machine the host runs on (not the client's): " + List("~/"));
        Require(List(slash + "/work/project/s") == "src/" && List(slash + "/work/My Docs/") == "note.txt", "An absolute path lists that folder, spaces included.");
        Require(List("./My Folder/") == "a b.txt" && List("./nothing/") == "" && List("./readme.md/") == "" && List("./\0") == "", "A folder with a space lists its files; a missing folder, a file or a bad path lists nothing.");
        Require(List("./", 1) == "My Folder/", "The answer is cut at the number asked for.");

        // A huge directory is not read to the end.
        var big = Path.Combine(directory, "big");
        Directory.CreateDirectory(big);
        for (var index = 0; index < ChatFileSearch.MaxScanned + 200; index++) File.WriteAllText(Path.Combine(big, "f" + index), "");
        Require(ChatFileSearch.ListPath(big.Replace('\\', '/') + "/", cwd, home, 5000, default).Entries.Count <= ChatFileSearch.MaxScanned, "A directory with thousands of entries is cut at the scan bound.");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var threw = false;
        try { ChatFileSearch.ListPath(big.Replace('\\', '/') + "/", cwd, home, 50, canceled.Token); } catch (OperationCanceledException) { threw = true; }
        Require(threw, "A listing can be canceled.");

        // What Pi is sent: each finished mention that exists is an absolute host path; the rest of the text is as typed.
        string Pi(string text) { var message = new StringBuilder(text); PiChatSession.AppendMentions(message, text, cwd); return message.ToString(); }
        var expected = "look @readme.md and @~/h.txt and @\"../My Docs/note.txt\" @missing.txt now";
        var realHome = Environment.GetEnvironmentVariable("HOME");
        string sent;
        try { Environment.SetEnvironmentVariable("HOME", home); sent = Pi(expected); }
        finally { Environment.SetEnvironmentVariable("HOME", realHome); }
        Require(sent == expected + "\n\nAttached: " + Path.Combine(cwd, "readme.md") + "\n\nAttached: " + Path.Combine(home, "h.txt") + "\n\nAttached: " + Path.Combine(outside, "note.txt"), "Pi gets absolute paths for ~, relative, outside and spaced mentions, and nothing for a missing file: " + sent);
        Require(Pi("see @readme.md and @./readme.md ") == "see @readme.md and @./readme.md \n\nAttached: " + Path.Combine(cwd, "readme.md"), "One file mentioned twice is attached once.");
    }
}