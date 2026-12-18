using System.Globalization;

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Tereditor.Plugins.BranchGraph.UI;

/// <summary>The hover card's text: what the row already knows at once, the message and people when the host answers, the file counts last.</summary>
internal sealed partial class GraphHoverCard : Border
{
    internal GraphHoverCard() => AvaloniaXamlLoader.Load(this);

    private string Text(string name) => this.FindControl<TextBlock>(name)!.Text ?? "";
    private void Set(string name, string text) => this.FindControl<TextBlock>(name)!.Text = text;

    internal string Subject => Text("HoverSubject");
    internal string Body => Text("HoverBody");
    internal string Author => Text("HoverAuthor");
    internal string Committer => Text("HoverCommitter");
    internal string Hash => Text("HoverHash");
    internal string Parents => Text("HoverParents");
    internal string Refs => Text("HoverRefs");
    internal string Changes => Text("HoverChanges");

    /// <summary>Shows what the graph row carries; the rest reads "Loading…" until the host answers.</summary>
    internal void Start(GitGraphCommit commit, DateTimeOffset now)
    {
        Set("HoverSubject", commit.Subject);
        Set("HoverBody", "");
        this.FindControl<TextBlock>("HoverBody")!.IsVisible = false;
        Set("HoverAuthor", commit.Author);
        Set("HoverCommitter", GraphTime.Both(commit.CommittedAt, now));
        Set("HoverHash", commit.Sha);
        Set("HoverParents", ParentList(commit.Parents));
        Set("HoverRefs", commit.Refs.Count == 0 ? "none" : string.Join(", ", commit.Refs));
        Set("HoverChanges", "Loading…");
    }

    internal void Fill(GitCommitDetails details, DateTimeOffset now)
    {
        Set("HoverSubject", details.Subject);
        Set("HoverBody", details.Body);
        this.FindControl<TextBlock>("HoverBody")!.IsVisible = details.Body.Length > 0;
        Set("HoverAuthor", Person(details.AuthorName, details.AuthorEmail) + "\n" + GraphTime.Both(details.AuthoredAt, now));
        Set("HoverCommitter", Person(details.CommitterName, details.CommitterEmail) + "\n" + GraphTime.Both(details.CommittedAt, now));
        Set("HoverHash", details.Sha);
        Set("HoverParents", ParentList(details.Parents));
    }

    internal void Fill(GitCommitStats stats) => Set("HoverChanges", Summary(stats));

    internal void Fail() => Set("HoverChanges", "Could not read the changes.");

    internal static string Summary(GitCommitStats stats) => stats.Files == 0 ? "No files changed"
        : string.Create(CultureInfo.InvariantCulture, $"{stats.Files} {(stats.Files == 1 ? "file" : "files")} changed, +{stats.Insertions} −{stats.Deletions}");

    private static string Person(string name, string email) => email.Length == 0 ? name : $"{name} <{email}>";

    private static string ParentList(IReadOnlyList<string> parents) => parents.Count == 0 ? "none (first commit)" : string.Join("\n", parents);
}