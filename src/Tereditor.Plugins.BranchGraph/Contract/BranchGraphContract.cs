using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.BranchGraph;

/// <summary>One commit as the graph draws it: its parents are the edges, its refs the labels.</summary>
/// <param name="Refs">Ref names pointing here, as <c>%D</c> reports them, already split.</param>
/// <param name="Branches">The local branches among <paramref name="Refs"/>; remote-tracking branches and tags are not in it.</param>
public sealed record GitGraphCommit(string Sha, string ShortSha, IReadOnlyList<string> Parents, IReadOnlyList<string> Refs,
    string Subject, string Author, string CommittedAt, IReadOnlyList<string>? Branches = null);

/// <summary>A worktree sitting on a commit; the workspace is absent for one tereditor does not list.</summary>
public sealed record GitGraphWorktree(string Sha, string Name, string? WorkspaceId = null);

/// <param name="HasMore">True when older commits follow this page.</param>
public sealed record GitGraph(IReadOnlyList<GitGraphCommit> Commits, IReadOnlyList<GitGraphWorktree> Worktrees, bool HasMore);

/// <param name="Take">How many commits to read when more than a page: a refresh asks for as many as are loaded, so a reader deep in history stays there.</param>
public sealed record GitGraphParams(string ProjectId, int Skip = 0, int Take = 0);

public sealed record GitPatchParams(string ProjectId, string Sha);

public sealed record GitPatch(string Patch);

public sealed record GitGraphChecksParams(string ProjectId, IReadOnlyList<string> Shas);

/// <summary>One commit's CI checks. State is success, failure, pending or neutral; Attention names the failing or running checks the host read.</summary>
public sealed record GitGraphCheck(string Sha, string State, int Passed, int Total, IReadOnlyList<string> Attention, string Url);

/// <summary>The checks of the commits that have any; empty when the repository has no supported host, or it is off, signed out or limited.</summary>
public sealed record GitGraphChecks(IReadOnlyList<GitGraphCheck> Commits);

public sealed record GitCommitParams(string ProjectId, string Sha);

/// <summary>What the hover card shows beyond a graph row: the whole message, who wrote and committed it, and when (ISO 8601).</summary>
public sealed record GitCommitDetails(string Sha, IReadOnlyList<string> Parents, string Subject, string Body, string AuthorName, string AuthorEmail,
    string AuthoredAt, string CommitterName, string CommitterEmail, string CommittedAt);

/// <summary>The files a commit changed against its first parent, with the lines added and removed; a binary file counts as a file only.</summary>
public sealed record GitCommitStats(string Sha, int Files, int Insertions, int Deletions);

public static class BranchGraphContract
{
    public static readonly PluginMethod<GitGraphParams, GitGraph> Graph = new("graph");
    public static readonly PluginMethod<GitPatchParams, GitPatch> Patch = new("patch");
    public static readonly PluginMethod<GitGraphChecksParams, GitGraphChecks> Checks = new("checks");
    public static readonly PluginMethod<GitCommitParams, GitCommitDetails> Details = new("details");
    public static readonly PluginMethod<GitCommitParams, GitCommitStats> Stats = new("stats");
    public static readonly PluginContract Contract = PluginContract.Create(BranchGraphPlugin.Id, 1, [Graph, Patch, Checks, Details, Stats], [], BranchGraphJson.Default);
}

public static class BranchGraphPlugin
{
    public const string Id = "branch-graph";
    public const string Tool = "graph";

    public static readonly PluginManifest Manifest = new(Id, "Git Graph", "git-branch", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.VersionControl,
        Description = "Shows the project's branch graph as a side tool.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        Host = "Tereditor.Plugins.BranchGraph.Host.dll",
        Ui = "Tereditor.Plugins.BranchGraph.UI.dll",
        Contributes = new()
        {
            SideTools = [new(Tool, "Git Graph", "git-branch", PluginToolSide.Right) { RequiresGit = true }]
        }
    };
}

[JsonSerializable(typeof(GitGraphParams))]
[JsonSerializable(typeof(GitGraph))]
[JsonSerializable(typeof(GitPatchParams))]
[JsonSerializable(typeof(GitPatch))]
[JsonSerializable(typeof(GitGraphChecksParams))]
[JsonSerializable(typeof(GitGraphChecks))]
[JsonSerializable(typeof(GitCommitParams))]
[JsonSerializable(typeof(GitCommitDetails))]
[JsonSerializable(typeof(GitCommitStats))]
internal sealed partial class BranchGraphJson : JsonSerializerContext;