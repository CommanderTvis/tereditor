using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

/// <summary>
/// A git remote as git itself uses it: where it fetches from and every address it pushes to, with <c>insteadOf</c> and
/// <c>pushInsteadOf</c> applied. A remote with several URLs fetches from the first and pushes to all; one with a <c>pushurl</c> pushes
/// only there. So one remote can lead to two forges.
/// </summary>
internal sealed record GitRemote(string Name, string Fetch, IReadOnlyList<string> Push)
{
    /// <summary>Every address once: where it fetches from first, then where it pushes to.</summary>
    internal IReadOnlyList<string> Urls { get; } = [.. Push.Prepend(Fetch).Where(url => url.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The address that decides which forge holds the remote's branches: the first one a push reaches that <paramref name="served"/>
    /// accepts, else the fetch address when it does, else simply where a push goes.
    /// </summary>
    internal string BranchUrl(Func<string, bool> served) => Push.FirstOrDefault(served) ?? (Fetch.Length > 0 && served(Fetch) ? Fetch : Push.FirstOrDefault() ?? Fetch);
}

/// <summary>Reads and chooses git remotes. Names and URLs come from the repository's configuration, so a name shaped like an option is dropped.</summary>
internal static class GitRemotes
{
    /// <summary>The one command that lists every remote with all its addresses.</summary>
    internal static readonly string[] ListArguments = ["remote", "-v"];

    /// <summary>Parses <c>git remote -v</c>, in git's order. A line reads <c>name TAB url (fetch|push)</c>, with a filter in brackets after it in a partial clone.</summary>
    internal static IReadOnlyList<GitRemote> Parse(string output)
    {
        var order = new List<string>();
        var fetch = new Dictionary<string, string>();
        var push = new Dictionary<string, List<string>>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            var (name, rest) = (line[..tab], line[(tab + 1)..]);
            if (!Named(name)) continue;
            if (!order.Contains(name)) { order.Add(name); push[name] = []; }
            if (rest.LastIndexOf(" (push)", StringComparison.Ordinal) is > 0 and var end) push[name].Add(rest[..end]);
            else if (rest.LastIndexOf(" (fetch)", StringComparison.Ordinal) is > 0 and var at) fetch.TryAdd(name, rest[..at]);
        }
        return [.. order.Select(name => new GitRemote(name, fetch.GetValueOrDefault(name, ""), push[name]))];
    }

    /// <summary>Whether a remote's name can be handed to git: a safe ref part that no option parser can take for a flag.</summary>
    internal static bool Named(string name) => name.Length > 0 && !name.StartsWith('-') && GitRefs.IsSafe(name);

    /// <summary>
    /// The remote a branch belongs to: the one it pushes to or tracks, else <c>origin</c>, else the first by name that a forge serves,
    /// else the first by name; null without remotes.
    /// </summary>
    internal static GitRemote? Choose(IReadOnlyList<GitRemote> remotes, string tracked, Func<string, bool> served) =>
        remotes.FirstOrDefault(remote => tracked.Length > 0 && remote.Name == tracked)
        ?? remotes.FirstOrDefault(remote => remote.Name == "origin")
        ?? remotes.OrderBy(remote => remote.Urls.Any(served) ? 0 : 1).ThenBy(remote => remote.Name, StringComparer.Ordinal).FirstOrDefault();

    internal static async Task<IReadOnlyList<GitRemote>> ReadAsync(string root, CancellationToken ct) => Parse(await GitRepository.RunAsync(root, ct, ListArguments));

    /// <summary>The remote a branch is configured for: where it pushes (<c>pushRemote</c>, <c>remote.pushDefault</c>), else what it tracks; empty when nothing says.</summary>
    internal static async Task<string> TrackedAsync(string root, string branch, CancellationToken ct)
    {
        var line = await GitRepository.TryRunAsync(root, ct, "for-each-ref", "--format=%(push:remotename)%09%(upstream:remotename)", "refs/heads/" + branch) ?? "";
        return line.Trim('\r', '\n').Split('\t').FirstOrDefault(name => name.Length > 0) ?? "";
    }
}