using System.Globalization;
using System.Text.RegularExpressions;

using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

public sealed partial class ProjectServices
{
    [GeneratedRegex(@"(\d+) insertion")]
    private static partial Regex Insertions();

    [GeneratedRegex(@"(\d+) deletion")]
    private static partial Regex Deletions();

    /// <summary>
    /// Line totals for a workspace row's badge, over the range its Changes panel opens on: the merge base of the
    /// workspace's review target and its HEAD to the working tree, or HEAD itself without a target. The target comes from host state, not from
    /// the client. Untracked files are not counted.
    /// </summary>
    public async ValueTask<DiffStats?> GetDiffStatsAsync(string workspacePath, CancellationToken cancellationToken = default)
    {
        var target = Path.GetFullPath(workspacePath);
        // A worktree whose folder is gone has no totals; Git is not asked.
        if (!FolderProbe.Exists(target)) return null;
        // A folder that is no repository has no totals.
        if (await GitRepository.TryRunAsync(root, cancellationToken, "worktree", "list", "--porcelain", "-z") is not { } listing) return null;
        var worktrees = GitRepository.ParseWorktrees(listing);
        if (!worktrees.Any(tree => tree.Path == target))
            throw new UnauthorizedAccessException("Only this project's workspaces have change totals.");
        var comparison = state?.Current.DiffBase(target) ?? "";
        var from = comparison.Length > 0 ? await GitRepository.ComparisonBaseAsync(target, comparison, cancellationToken) : "HEAD";
        // Exit 128 is a HEAD that does not exist yet: a repository with no commits has no totals.
        // A submodule's changed commit is no line of the project; the lines changed inside it are read there.
        var links = await Submodules.LinksAsync(target, cancellationToken);
        var run = await GitRepository.ProbeAsync(target, cancellationToken, ["diff", "--shortstat", .. links.Count > 0 ? new[] { "--ignore-submodules=all" } : [], "--end-of-options", from, "--"]);
        if (run.ExitCode == 128) return null;
        if (!run.Succeeded) throw GitRepository.Failure(run);
        var summary = run.Output;
        var inner = links.Count == 0 ? default : await SubmoduleChanges.LinesAsync(target, cancellationToken);
        return new(Count(Insertions().Match(summary)) + inner.Added, Count(Deletions().Match(summary)) + inner.Removed);

        static int Count(Match match) => match.Success ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : 0;
    }
}