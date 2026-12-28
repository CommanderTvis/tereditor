using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>
/// Where skills come from, read from what the user typed. It takes the forms the <c>skills</c> CLI takes (vercel-labs/skills 1.12,
/// <c>src/sources/parser.ts</c>): <c>owner/repo</c>, <c>owner/repo/folder</c>, <c>owner/repo@skill</c>, <c>github:</c> and <c>gitlab:</c>, https and
/// ssh addresses, the web address of a folder in a repository, <c>#ref</c>, and a local folder. Not taken: its catalogs, archives and single files over
/// https. An address with a password in it is refused, since it would reach a command line.
/// </summary>
internal sealed partial record SkillSource(string Label)
{
    /// <summary>The address git fetches; empty for a local folder.</summary>
    public string Url { get; init; } = "";

    /// <summary>The branch, tag or commit; empty for the repository's default branch.</summary>
    public string Ref { get; init; } = "";

    /// <summary>The folder in the repository where the search starts; empty for all of it.</summary>
    public string Folder { get; init; } = "";

    /// <summary>Only the skill of this name; empty for all.</summary>
    public string Skill { get; init; } = "";

    /// <summary>The local folder; empty for a repository.</summary>
    public string Local { get; init; } = "";

    // What follows the ref marker in a web address. A branch may have slashes, so only the repository can tell where the ref ends.
    private IReadOnlyList<string> Tail { get; init; } = [];

    /// <summary>The (ref, folder) pairs to try, in order: a web address names a branch and a folder in one path.</summary>
    public IReadOnlyList<(string Ref, string Folder)> Attempts =>
        Tail.Count == 0 ? [(Ref, Folder)]
            : [.. Enumerable.Range(1, Math.Min(5, Tail.Count)).Select(count => (string.Join('/', Tail.Take(count)), string.Join('/', Tail.Skip(count)))).Where(pair => RefName().IsMatch(pair.Item1))];

    private static InvalidOperationException Refused(string message) => new(message);

    private const string Forms = "Type owner/repo, a repository address, the address of a folder in a repository, or a local folder.";

    /// <summary>Reads the text, or throws with a sentence for the user. <paramref name="root"/> is where a relative folder starts, <paramref name="home"/> what <c>~</c> is.</summary>
    public static SkillSource Parse(string typed, string root, string home)
    {
        var text = typed.Trim();
        if (text.Length == 0) throw Refused(Forms);
        if (text.Length > 2000 || text.Any(char.IsControl)) throw Refused("That is not an address or a folder. " + Forms);
        if (LocalFolder().IsMatch(text) || Path.IsPathFullyQualified(text))
        {
            var expanded = text == "~" ? home : text.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, text[2..]) : text;
            if (!Path.IsPathFullyQualified(expanded) && root.Length == 0) throw Refused("Type the full path of the folder. No project is open.");
            var full = Path.GetFullPath(expanded, root.Length > 0 ? root : home);
            return new SkillSource(full) { Local = full };
        }
        if (text.Any(char.IsWhiteSpace)) throw Refused("An address has no blanks. " + Forms);

        var (reference, skill) = ("", "");
        if (text.IndexOf('#') is var hash and >= 0)
        {
            var fragment = Uri.UnescapeDataString(text[(hash + 1)..]);
            text = text[..hash];
            var at = fragment.IndexOf('@');
            (reference, skill) = at < 0 ? (fragment, "") : (fragment[..at], fragment[(at + 1)..]);
        }
        if (text.StartsWith("github:", StringComparison.OrdinalIgnoreCase)) text = text["github:".Length..];
        else if (text.StartsWith("gitlab:", StringComparison.OrdinalIgnoreCase)) text = "https://gitlab.com/" + text["gitlab:".Length..];

        var source = Https(text) ?? Ssh(text) ?? Short(text) ?? throw Refused(Forms);
        if (source.Ref.Length == 0 && source.Tail.Count == 0) source = source with { Ref = reference };
        if (source.Skill.Length == 0) source = source with { Skill = skill };
        if (source.Ref.Length > 0 && !RefName().IsMatch(source.Ref)) throw Refused("That is not the name of a branch, a tag or a commit.");
        if (source.Attempts.Count == 0) throw Refused("That is not the name of a branch, a tag or a commit.");
        if ((source.Folder.Length > 0 ? source.Folder.Split('/') : []).Concat(source.Tail).Any(part => part is "." or ".." || part.Contains('\\') || part.Any(char.IsControl)))
            throw Refused("The folder must be inside the repository.");
        return source;
    }

    // owner/repo on GitHub, with a folder after it, or @ and a version or a skill's name.
    private static SkillSource? Short(string text)
    {
        if (Shorthand().Match(text) is not { Success: true } match) return null;
        var (owner, repo) = (match.Groups["owner"].Value, match.Groups["repo"].Value);
        repo = WithoutGit(repo);
        if (repo is "" or "." or "..") return null;
        var source = new SkillSource($"{owner}/{repo}") { Url = $"https://github.com/{owner}/{repo}.git", Folder = match.Groups["folder"].Value.Trim('/') };
        var pin = match.Groups["pin"].Value;
        return pin.Length == 0 ? source : Version().IsMatch(pin) ? source with { Ref = pin } : source with { Skill = pin };
    }

    private static SkillSource? Https(string text)
    {
        var bare = BareHost().IsMatch(text) ? "https://" + text : text;
        if (!bare.Contains("://", StringComparison.Ordinal) || bare.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)) return null;
        if (bare.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) throw Refused("tereditor downloads only over https or ssh. Type the https address.");
        if (!bare.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw Refused("tereditor downloads only over https or ssh.");
        if (!Uri.TryCreate(bare, UriKind.Absolute, out var uri) || uri.Host.Length == 0) throw Refused("That is not an address. " + Forms);
        if (uri.UserInfo.Length > 0) throw Refused("Remove the user name and password from the address. git uses the sign-in it has saved.");
        // Uri would resolve "..", so the path is read from the text.
        var path = bare[(bare.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var mark = path.IndexOf('?');
        var query = mark >= 0 ? path[(mark + 1)..] : "";
        if (mark >= 0) path = path[..mark];
        string[] parts = [.. path.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(Uri.UnescapeDataString)];
        var host = uri.IdnHost.ToLowerInvariant() + (uri.IsDefaultPort ? "" : ":" + uri.Port);
        if (host is "www.github.com" or "www.gitlab.com") host = host[4..];
        if (parts.Length == 0) throw Refused("The address names no repository.");

        SkillSource Repository(IEnumerable<string> names, IReadOnlyList<string> tail)
        {
            string[] all = [.. names];
            all[^1] = WithoutGit(all[^1]);
            if (all.Any(name => name is "" or "." or "..")) throw Refused("The address names no repository.");
            var short_ = string.Join('/', all);
            var address = $"https://{host}/" + string.Join('/', all.Select(Uri.EscapeDataString)) + (all.Contains("_git") ? "" : ".git");
            return new SkillSource(host == "github.com" ? short_ : host + "/" + short_) { Url = address, Tail = tail };
        }
        // The page of a file names the file's folder: only a SKILL.md page makes sense here.
        static IReadOnlyList<string> Place(string kind, string[] rest) =>
            kind == "blob" && rest.Length > 0 && rest[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) ? rest[..^1] : rest;

        // Azure Repos: /org/project/_git/repo?path=/folder&version=GBbranch
        if (Array.IndexOf(parts, "_git") is var azure and > 0 && parts.Length > azure + 1)
        {
            var values = query.Split('&').Select(pair => pair.Split('=', 2)).Where(pair => pair.Length == 2)
                .GroupBy(pair => pair[0]).ToDictionary(group => group.Key, group => Uri.UnescapeDataString(group.First()[1]));
            var version = values.GetValueOrDefault("version", "");
            return Repository(parts[..(azure + 2)], []) with
            {
                Ref = version.StartsWith("GB", StringComparison.Ordinal) || version.StartsWith("GT", StringComparison.Ordinal) ? version[2..] : "",
                Folder = values.GetValueOrDefault("path", "").Trim('/')
            };
        }
        // GitLab: /group/subgroup/repo/-/tree/ref/folder
        if (Array.IndexOf(parts, "-") is var dash and >= 2)
            return Repository(parts[..dash], parts.Length > dash + 2 && parts[dash + 1] is "tree" or "blob" ? Place(parts[dash + 1], parts[(dash + 2)..]) : []);
        // GitHub and GitHub Enterprise: /owner/repo/tree/ref/folder. Gitea and Forgejo: /owner/repo/src/branch/ref/folder.
        if (parts.Length > 3 && parts[2] is "tree" or "blob") return Repository(parts[..2], Place(parts[2], parts[3..]));
        if (parts.Length > 4 && parts[2] == "src" && parts[3] is "branch" or "tag" or "commit") return Repository(parts[..2], parts[4..]);
        if (host == "github.com") return parts.Length < 2 ? throw Refused("The address names no repository.") : Repository(parts[..2], []);
        return Repository(parts, []);
    }

    private static SkillSource? Ssh(string text)
    {
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !HostName().IsMatch(uri.Host) || uri.AbsolutePath.Trim('/').Length == 0) throw Refused("That is not an ssh address. " + Forms);
            if (uri.UserInfo.Contains(':') || uri.UserInfo.Length > 0 && !HostName().IsMatch(uri.UserInfo)) throw Refused("Remove the password from the address. ssh uses your keys.");
            var user = uri.UserInfo.Length > 0 ? uri.UserInfo + "@" : "";
            return new SkillSource(uri.Host + WithoutGit(uri.AbsolutePath)) { Url = $"ssh://{user}{uri.Host}{(uri.Port > 0 ? ":" + uri.Port : "")}{uri.AbsolutePath}" };
        }
        if (ScpAddress().Match(text) is not { Success: true } match) return null;
        var (host, path) = (match.Groups["host"].Value, match.Groups["path"].Value);
        IReadOnlyList<string> tail = [];
        if (path.IndexOf("/tree/", StringComparison.Ordinal) is var tree and > 0) (path, tail) = (path[..tree], path[(tree + 6)..].Split('/', StringSplitOptions.RemoveEmptyEntries));
        var name = WithoutGit(path);
        return new SkillSource(host == "github.com" ? name : host + "/" + name) { Url = $"{match.Groups["user"].Value}@{host}:{path}", Tail = tail };
    }

    private static string WithoutGit(string name) => name.TrimEnd('/') is var trimmed && trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;

    [GeneratedRegex(@"^(\.\.?$|\.\.?[/\\]|~$|~/|[A-Za-z]:[/\\])")]
    private static partial Regex LocalFolder();

    [GeneratedRegex(@"^(?<owner>[A-Za-z0-9][A-Za-z0-9-]*)/(?<repo>[A-Za-z0-9._-]+)(?:@(?<pin>[^/\s@]+)|/(?<folder>[^@]+))?$")]
    private static partial Regex Shorthand();

    [GeneratedRegex(@"^(www\.)?(github|gitlab)\.com/", RegexOptions.IgnoreCase)]
    private static partial Regex BareHost();

    // The first character of each part rules out an option: git and ssh would read "-oProxyCommand=…" as one.
    [GeneratedRegex(@"^(?<user>[A-Za-z0-9_][A-Za-z0-9._-]*)@(?<host>[A-Za-z0-9][A-Za-z0-9.-]*):(?<path>[A-Za-z0-9_~/][^\s:]*)$")]
    private static partial Regex ScpAddress();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]*$")]
    private static partial Regex HostName();

    // No leading dash or plus, no "..", and none of the characters a refspec gives a meaning.
    [GeneratedRegex(@"^(?!.*(\.\.|//|@\{))[A-Za-z0-9_][A-Za-z0-9._/@+-]{0,250}$")]
    private static partial Regex RefName();

    [GeneratedRegex(@"^(v?\d+(\.\d+)+([-+][0-9A-Za-z.+-]+)?|[0-9a-f]{40})$")]
    private static partial Regex Version();
}