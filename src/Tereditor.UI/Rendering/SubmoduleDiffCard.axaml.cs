using System.Globalization;

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Rendering;

internal sealed record SubmoduleCommitRow(string Sha, string Subject, string Detail, string Tip);

/// <summary>A submodule's changed commit in place of a diff: both commits, what lies between them, and what a conflict means.</summary>
internal sealed partial class SubmoduleDiffCard : UserControl
{
    internal SubmoduleDiffCard(SubmoduleDiff diff)
    {
        var conflict = diff.Kind == "conflict";
        Heading = diff.Kind switch
        {
            "added" => "Submodule added",
            "removed" => "Submodule removed",
            "conflict" => "Submodule conflict",
            "repository" => "A repository of its own",
            _ => "Submodule moved to another commit"
        };
        Commits = diff.Kind switch
        {
            "added" => Short(diff.NewCommit),
            "removed" => Short(diff.OldCommit),
            "conflict" => string.Join("\n", new[] { ("Base  ", diff.BaseCommit), ("Ours  ", diff.OldCommit), ("Theirs", diff.NewCommit) }.Select(side => $"{side.Item1} {(side.Item2.Length == 0 ? "none" : Short(side.Item2))}")),
            "repository" => "",
            _ => Move(diff.OldCommit, diff.NewCommit)
        };
        Note = diff.Kind switch
        {
            "conflict" => "Both branches changed the commit of this submodule. Check out the commit you want in it, then stage it.",
            "repository" => "This folder has its own Git repository but is not a submodule of this project, so its files are not shown here.",
            "changed" when !diff.Known => "The commits between are not all on this computer. Fetch in the submodule to see them.",
            _ => ""
        };
        AddedTitle = diff.AddedCount == 0 ? "" : conflict ? $"Only in theirs: {Units.Count(diff.AddedCount, "commit")}" : Units.Count(diff.AddedCount, "new commit") + More(diff.AddedCount, diff.Added);
        RemovedTitle = diff.RemovedCount == 0 ? "" : conflict ? $"Only in ours: {Units.Count(diff.RemovedCount, "commit")}" : $"No longer included: {Units.Count(diff.RemovedCount, "commit")}" + More(diff.RemovedCount, diff.Removed);
        Added = [.. diff.Added.Select(Row)];
        Removed = [.. diff.Removed.Select(Row)];
        AvaloniaXamlLoader.Load(this);
        DataContext = this;
    }

    public string Heading { get; }
    public string Commits { get; }
    public string Note { get; }
    public string AddedTitle { get; }
    public string RemovedTitle { get; }
    public IReadOnlyList<SubmoduleCommitRow> Added { get; }
    public IReadOnlyList<SubmoduleCommitRow> Removed { get; }

    internal static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    /// <summary>Both sides of a changed commit, as rows and headers show them.</summary>
    internal static string Move(string old, string next) => old.Length == 0 ? "new at " + Short(next) : next.Length == 0 ? "was at " + Short(old) : $"{Short(old)} → {Short(next)}";

    private static string More(int count, IReadOnlyList<GitCommit> listed) => count > listed.Count ? $", the newest {listed.Count} shown" : "";

    private static SubmoduleCommitRow Row(GitCommit commit) => new(commit.ShortSha, commit.Subject.Length > 0 ? commit.Subject : "(no subject)",
        commit.Author + (DateTimeOffset.TryParse(commit.CommittedAt, CultureInfo.InvariantCulture, out var at) ? " · " + Ui.RelativeTime(at, DateTimeOffset.UtcNow) : ""), commit.Sha);
}