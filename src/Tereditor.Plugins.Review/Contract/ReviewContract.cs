using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Review;

/// <summary>What the pane says about a workspace: whether it is a repository, its branch and how many files differ from HEAD.</summary>
public sealed record ReviewSummary(bool IsRepository, string Branch, int Changed);

public sealed record ReviewSummaryParams(string WorkspaceId);

public static class ReviewContract
{
    public static readonly PluginMethod<ReviewSummaryParams, ReviewSummary> Summary = new("summary");
    public static readonly PluginContract Contract = PluginContract.Create(ReviewPlugin.Id, 1, [Summary], [], ReviewJson.Default);
}

public static class ReviewPlugin
{
    public const string Id = "review";
    public const string Tool = "review";

    public static readonly PluginManifest Manifest = new(Id, "Review", "discuss-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.VersionControl,
        Description = "Summarizes workspace changes and reviews pull requests.",
        EnabledByDefault = false,
        Headless = HeadlessSupport.No,
        Host = "Tereditor.Plugins.Review.Host.dll",
        Ui = "Tereditor.Plugins.Review.UI.dll",
        Contributes = new()
        {
            SideTools = [new(Tool, "Review", "discuss-line", PluginToolSide.Right) { RequiresGit = true }]
        }
    };
}

[JsonSerializable(typeof(ReviewSummaryParams))]
[JsonSerializable(typeof(ReviewSummary))]
internal sealed partial class ReviewJson : JsonSerializerContext;