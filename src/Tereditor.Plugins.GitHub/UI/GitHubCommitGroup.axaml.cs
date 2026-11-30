using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.GitHub.UI;

/// <summary>
/// Commits one person's pushes attached to an issue or pull request, as GitHub's timeline shows them: a round commit icon on the line,
/// one header, then a row per commit with its subject, a button for the rest of the message, GitHub's signature verdict and the short id.
/// </summary>
internal sealed partial class GitHubCommitGroup : Grid
{
    /// <param name="commits">Consecutive commit-ref events of one actor, oldest first.</param>
    /// <param name="noun">"issue" or "pull request".</param>
    /// <param name="avatar">The actor's picture.</param>
    /// <param name="open">Opens a commit; called by its subject and its id.</param>
    /// <param name="expanded">The ids of the commits whose message is open; the tab keeps it, so a redraw leaves them open.</param>
    internal GitHubCommitGroup(IReadOnlyList<GitHubEvent> commits, string noun, Control avatar, Action<GitHubEvent> open, HashSet<string> expanded)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ContentControl>("GitHubCommitGlyph")!.Content = Ui.Icon(GitHubIcons.GitCommit, Ui.Muted, 16);
        this.FindControl<ContentControl>("GitHubCommitAvatar")!.Content = avatar;
        var first = commits[0];
        var added = commits.Count == 1 ? "a commit that references" : commits.Count + " commits that reference";
        var phrase = this.FindControl<TextBlock>("GitHubCommitPhrase")!.Inlines!;
        phrase.Add(new Run(first.Author) { FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        phrase.Add(new Run($" added {added} this {noun} {GitHubTab.Ago(first.At)}"));
        var rows = this.FindControl<Grid>("GitHubCommitRows")!;
        foreach (var commit in commits) Add(rows, commit, open, expanded);
    }

    private static void Add(Grid rows, GitHubEvent commit, Action<GitHubEvent> open, HashSet<string> expanded)
    {
        var row = rows.RowDefinitions.Count;
        rows.RowDefinitions.Add(new(GridLength.Auto));
        var line = new DockPanel { Classes = { "commit-line" } };
        TextBlock? body = null;
        if (commit.Body.Length > 0)
        {
            var key = commit.Sha.Length > 0 ? commit.Sha : commit.Url;
            body = new TextBlock { Name = "GitHubCommitBody", Text = commit.Body, Classes = { "commit-mono", "commit-body" }, IsVisible = expanded.Contains(key) };
            var more = new Button { Name = "GitHubCommitMore", Content = Ui.Icon(GitHubIcons.MoreHorizontal, Ui.Muted, 14), Classes = { "commit-more" } };
            ToolTip.SetTip(more, "Show the rest of the commit message");
            AutomationProperties.SetName(more, "Show the rest of the commit message");
            more.Click += (_, _) =>
            {
                body.IsVisible = !body.IsVisible;
                if (body.IsVisible) expanded.Add(key); else expanded.Remove(key);
            };
            DockPanel.SetDock(more, Dock.Right);
            line.Children.Add(more);
        }
        // The last child of the line takes the room the button leaves, so a long subject is cut and the button stays.
        var subject = Part(commit.Detail, "commit-subject", commit, open);
        subject.Name = "GitHubCommitLink";
        ToolTip.SetTip(subject, commit.Detail);
        line.Children.Add(subject);
        Place(rows, line, row, 0);
        if (commit.Signature is "verified" or "unverified")
        {
            var verified = commit.Signature == "verified";
            var badge = new Border { Name = "GitHubCommitSignature", Classes = { "commit-signature", commit.Signature }, Child = new TextBlock { Text = verified ? "Verified" : "Unverified" } };
            ToolTip.SetTip(badge, verified ? "GitHub verified the signature of this commit." : "GitHub could not verify the signature of this commit.");
            Place(rows, badge, row, 1);
        }
        if (commit.Ref.Length > 0)
        {
            var hash = Part(commit.Ref, "commit-hash", commit, open);
            hash.Name = "GitHubCommitHash";
            Place(rows, hash, row, 2);
        }
        if (body is null) return;
        rows.RowDefinitions.Add(new(GridLength.Auto));
        Place(rows, body, row + 1, 0);
        SetColumnSpan(body, 3);
    }

    /// <summary>A muted monospace text of a row; it is a link when the commit has a github.com page.</summary>
    private static TextBlock Part(string text, string style, GitHubEvent commit, Action<GitHubEvent> open)
    {
        // The colour is local: the hover link remembers it as the one to return to.
        var block = new TextBlock { Text = text, Foreground = Ui.Muted, Classes = { "commit-mono", style } };
        if (!commit.Url.StartsWith("https://github.com/", StringComparison.Ordinal)) return block;
        block.Tag = commit.Url;
        HoverLink.Apply(block, activate: () => open(commit));
        block.PointerPressed += (_, e) => { if (e.GetCurrentPoint(block).Properties.IsLeftButtonPressed) { e.Handled = true; open(commit); } };
        return block;
    }

    private static void Place(Grid rows, Control control, int row, int column)
    {
        SetRow(control, row);
        SetColumn(control, column);
        rows.Children.Add(control);
    }
}