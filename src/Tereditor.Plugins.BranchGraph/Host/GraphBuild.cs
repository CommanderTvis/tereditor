using System.Text;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.BranchGraph.Host;

/// <summary>Reads <c>git log</c> and <c>git worktree list</c> output into the graph the panel draws.</summary>
internal static class GraphBuild
{
    public const int Page = 400;
    // A refresh reads again as many commits as the reader has paged in, up to this many.
    public const int MostRows = 20_000;

    /// <summary>The commits a read returns: a page, or as many as <paramref name="take"/> asks for to refresh what is loaded.</summary>
    public static int Rows(int take) => Math.Clamp(take, Page, MostRows);
    private const char Separator = '\0';
    private const int Fields = 6;

    // Local branches only (--branches, not --all): stashes and fetched commits that no local branch holds stay out of the graph.
    public static IReadOnlyList<string> LogArgs(int skip, int take = 0) =>
    [
        "log", "--branches", "--decorate=full", "--date-order", $"--skip={Math.Max(0, skip)}",
        // One past the page, so whether there is more is answered by the same read.
        $"--max-count={Rows(take) + 1}",
        "--format=%H%x00%h%x00%P%x00%cI%x00%an%x00%D%x00%s",
        "--end-of-options", "--"
    ];

    // Text a commit's author wrote, minus the control and invisible characters that could disguise it; a message keeps its line breaks and tabs.
    private static string PlainText(string raw, bool multiline = false)
    {
        var text = new StringBuilder(raw.Length);
        foreach (var rune in raw.EnumerateRunes())
        {
            var code = rune.Value;
            if (multiline && code is '\n' or '\t') { text.Append(rune.ToString()); continue; }
            if (code < 0x20 || code == 0x7f || code is >= 0x80 and <= 0x9f || code is >= 0x200b and <= 0x200f || code is >= 0x202a and <= 0x202e ||
                code is >= 0x2066 and <= 0x2069 || code is 0x061c or 0xfeff or 0x00ad) continue;
            text.Append(rune.ToString());
        }
        return text.ToString();
    }

    // %D's full decoration list, minus the "HEAD -> " prefix git writes on the checked-out one: the labels shortened as git's short form
    // writes them, and the local branches among them.
    private static (string[] Refs, string[] Branches) Refs(string decoration)
    {
        var full = decoration.Split(',').Select(name => name.Trim()).Select(name => name.StartsWith("HEAD -> ", StringComparison.Ordinal) ? name["HEAD -> ".Length..] : name)
            .Where(name => name.Length > 0 && name != "HEAD").ToArray();
        static string Short(string name) =>
            name.StartsWith("tag: refs/tags/", StringComparison.Ordinal) ? "tag: " + name["tag: refs/tags/".Length..]
            : name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..]
            : name.StartsWith("refs/remotes/", StringComparison.Ordinal) ? name["refs/remotes/".Length..] : name;
        return ([.. full.Select(Short)], [.. full.Where(name => name.StartsWith("refs/heads/", StringComparison.Ordinal)).Select(Short)]);
    }

    public static (IReadOnlyList<GitGraphCommit> Commits, bool HasMore) ParseLog(string output, int take = 0)
    {
        var rows = Rows(take);
        var commits = new List<GitGraphCommit>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split(Separator);
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0) continue;
            string Part(int index) => index < parts.Length ? parts[index] : "";
            var (refs, branches) = Refs(Part(5));
            commits.Add(new(parts[0], parts[1], Part(2).Split(' ', StringSplitOptions.RemoveEmptyEntries), refs,
                PlainText(string.Join(Separator, parts.Skip(Fields))), PlainText(Part(4)), Part(3), branches));
        }
        var hasMore = commits.Count > rows;
        return (hasMore ? commits[..rows] : commits, hasMore);
    }

    // The longest message the hover card carries; a longer one is cut where it ends with an ellipsis.
    public const int MostBody = 4000;

    /// <summary>Whether a client's value is a hexadecimal object name; anything else is refused before Git runs.</summary>
    public static bool IsObjectName(string sha) => sha.Length is >= 4 and <= 64 && sha.All(Uri.IsHexDigit);

    public static IReadOnlyList<string> DetailsArgs(string sha) =>
        ["show", "-s", "--no-show-signature", "--format=%H%x00%P%x00%an%x00%ae%x00%aI%x00%cn%x00%ce%x00%cI%x00%B", "--end-of-options", sha];

    public static GitCommitDetails? ParseDetails(string output)
    {
        var parts = output.Split(Separator, 9);
        if (parts.Length < 9 || parts[0].Trim().Length == 0) return null;
        var message = PlainText(parts[8].Trim(), multiline: true).Replace("\r", "");
        var (subject, body) = message.Contains('\n') ? (message[..message.IndexOf('\n')].Trim(), message[(message.IndexOf('\n') + 1)..].Trim()) : (message, "");
        if (body.Length > MostBody) body = body[..MostBody].TrimEnd() + "…";
        return new(parts[0].Trim(), parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), subject, body, PlainText(parts[2]), PlainText(parts[3]),
            parts[4], PlainText(parts[5]), PlainText(parts[6]), parts[7]);
    }

    // Against the first parent, so a merge shows what it brought in; a root commit against nothing.
    public static IReadOnlyList<string> StatsArgs(string sha) => ["show", "--first-parent", "--numstat", "--format=", "--no-renames", "--end-of-options", sha];

    public static GitCommitStats ParseStats(string sha, string output)
    {
        int files = 0, added = 0, removed = 0;
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split('\t', 3);
            if (parts.Length < 3) continue;
            files++;
            // A binary file reports "-" for both counts.
            if (int.TryParse(parts[0], out var plus)) added += plus;
            if (int.TryParse(parts[1], out var minus)) removed += minus;
        }
        return new(sha, files, added, removed);
    }

    /// <summary>macOS hands out <c>/var/...</c> for a <c>/private/var/...</c> worktree, so paths are matched after resolution.</summary>
    public static string SamePathKey(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try { return Resolve(full, 40); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return full; }
    }

    // Resolves symbolic links in the path and every ancestor, the way realpath does; a loop stops at the depth.
    private static string Resolve(string path, int depth)
    {
        if (depth == 0 || Path.GetDirectoryName(path) is not { } parent) return path;
        var resolved = Path.Combine(Resolve(parent, depth), Path.GetFileName(path));
        return new FileInfo(resolved).LinkTarget is { } target ? Resolve(Path.GetFullPath(target, Path.GetDirectoryName(resolved)!), depth - 1) : resolved;
    }

    public static IReadOnlyList<GitGraphWorktree> ParseWorktrees(string output, IReadOnlyList<HostWorkspace> workspaces)
    {
        var known = new Dictionary<string, HostWorkspace>();
        foreach (var workspace in workspaces) known[SamePathKey(workspace.Path)] = workspace;
        var worktrees = new List<GitGraphWorktree>();
        string path = "", head = "";
        void Flush()
        {
            if (path.Length == 0 || head.Length == 0) return;
            var workspace = known.GetValueOrDefault(SamePathKey(path));
            worktrees.Add(new(head, workspace?.Name ?? path[(path.LastIndexOf('/') + 1)..], workspace?.Id));
            path = head = "";
        }
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) { Flush(); path = line["worktree ".Length..].Trim(); }
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal)) head = line["HEAD ".Length..].Trim();
        }
        Flush();
        return worktrees;
    }
}