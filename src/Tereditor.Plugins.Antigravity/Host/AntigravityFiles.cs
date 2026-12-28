using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// Where Antigravity keeps its files, from the values ACP sent: the home folder (<c>$GEMINI_HOME</c> when set and not empty, else <c>~/.gemini</c>)
/// and the agent's working folder. Only paths, sizes and names are read here, never a file's content beyond what a later reader parses.
/// </summary>
internal sealed record AntigravityPlace(string Home, string Folder)
{
    public static AntigravityPlace From(AcpChildAsk ask, string userHome) =>
        new(HomeOf(ask.Variables.GetValueOrDefault(AntigravityProfile.HomeVariable), userHome),
            Path.GetFullPath(ask.Folder))
        {
            TrustOff = ask.Variables.TryGetValue(AntigravityProfile.TrustOffVariable, out var off) && off.Trim().ToLowerInvariant() is "1" or "true" or "yes"
        };

    /// <summary>Whether the agent's environment turns workspace trust off (<c>AGY_ACP_DISABLE_WORKSPACE_TRUST</c>), so it treats every workspace as trusted.</summary>
    public bool TrustOff { get; init; }

    /// <summary>The agent's home folder: what its variable says, else <c>~/.gemini</c>.</summary>
    public static string HomeOf(string? variable, string userHome) =>
        variable is { Length: > 0 } ? Path.GetFullPath(Expand(variable, userHome)) : Path.Combine(userHome, ".gemini");

    // A leading ~ is the user's home, as the agent expands it.
    private static string Expand(string path, string userHome) =>
        path == "~" ? userHome : path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(userHome, path[2..]) : path;

    public string Config => Path.Combine(Home, "config");
    public string AcpDirectory => Path.Combine(Home, "antigravity-acp");
}

/// <summary>
/// The instruction files Antigravity reads (its harness guide): the global <c>GEMINI.md</c>, then each folder from the repository root down to the
/// working folder. Its ACP server passes no rule paths to the harness, so for a chat this is not confirmed.
/// </summary>
internal static class AntigravityFiles
{
    /// <summary>Antigravity cuts each rule file at this many bytes (its harness guide).</summary>
    public const int Cut = 24_000;

    /// <summary>The folders from the repository root (the nearest one up that has <c>.git</c>) down to the folder; only the folder itself when there is no repository.</summary>
    public static IReadOnlyList<string> Walk(string folder)
    {
        var chain = new List<string>();
        for (var current = new DirectoryInfo(folder); current is not null; current = current.Parent)
        {
            chain.Add(current.FullName);
            if (Directory.Exists(Path.Combine(current.FullName, ".git")) || File.Exists(Path.Combine(current.FullName, ".git")))
            {
                chain.Reverse();
                return chain;
            }
        }
        return [folder];
    }

    public static (IReadOnlyList<AcpChildFile> Files, IReadOnlyList<AcpChildOffer> Offers) Context(AntigravityPlace place)
    {
        var files = new List<AcpChildFile>();
        if (Describe(Path.Combine(place.Home, "GEMINI.md"), "GEMINI.md", "user") is { } global) files.Add(global);
        var walk = Walk(place.Folder);
        var top = walk[0];
        foreach (var directory in walk)
        {
            foreach (var name in new[] { "GEMINI.md", "AGENTS.md" })
                if (Describe(Path.Combine(directory, name), Label(top, Path.Combine(directory, name)), "project") is { } file) files.Add(file);
            var rules = Path.Combine(directory, ".agents", "rules");
            if (!Directory.Exists(rules)) continue;
            foreach (var rule in Directory.EnumerateFiles(rules, "*.md").Order(StringComparer.Ordinal))
                if (Describe(rule, Label(top, rule), "project") is { } file) files.Add(file);
        }
        IReadOnlyList<AcpChildOffer> offers = File.Exists(Path.Combine(place.Folder, "AGENTS.md")) || File.Exists(Path.Combine(place.Folder, "GEMINI.md")) ? [] :
            [new("Add AGENTS.md", "Rules Antigravity reads in this project.", Path.Combine(place.Folder, "AGENTS.md"))];
        return (files, offers);
    }

    private static string Label(string top, string path) => Path.GetRelativePath(top, path).Replace('\\', '/');

    private static AcpChildFile? Describe(string path, string label, string scope)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        return new(label, path, scope, info.Length)
        {
            Note = info.Length > Cut ? $"Antigravity reads only the first {Cut:N0} bytes of this file." : ""
        };
    }
}