using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// Commits one person's pushes attached to an issue or change request, as a forge's timeline shows them: a round commit icon on the line,
/// one header, then a row per commit with its subject, a button for the rest of the message, the forge's signature verdict and the short id.
/// </summary>
internal sealed partial class ForgeCommitGroup : Grid
{
    private readonly ForgeSite site;

    /// <param name="commits">Consecutive commit-ref events of one actor, oldest first.</param>
    /// <param name="noun">"issue" or the forge's word for a change request.</param>
    /// <param name="avatar">The actor's picture.</param>
    /// <param name="open">Opens a commit; called by its subject and its id.</param>
    /// <param name="expanded">The ids of the commits whose message is open; the tab keeps it, so a redraw leaves them open.</param>
    /// <param name="site">The forge and remote: its name for the signature tooltip, and which commit pages count as links.</param>
    internal ForgeCommitGroup(IReadOnlyList<ForgeEvent> commits, string noun, Control avatar, Action<ForgeEvent> open, HashSet<string> expanded, ForgeSite site)
    {
        this.site = site;
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ContentControl>("ForgeCommitGlyph")!.Content = Ui.Icon(ForgeIcons.GitCommit, Ui.Muted, 16);
        this.FindControl<ContentControl>("ForgeCommitAvatar")!.Content = avatar;
        var first = commits[0];
        var added = commits.Count == 1 ? "a commit that references" : commits.Count + " commits that reference";
        var phrase = this.FindControl<TextBlock>("ForgeCommitPhrase")!.Inlines!;
        phrase.Add(new Run(first.Author) { FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        phrase.Add(new Run($" added {added} this {noun} {ForgeListTab.Ago(first.At)}"));
        var rows = this.FindControl<Grid>("ForgeCommitRows")!;
        foreach (var commit in commits) Add(rows, commit, open, expanded);
    }

    private void Add(Grid rows, ForgeEvent commit, Action<ForgeEvent> open, HashSet<string> expanded)
    {
        var row = rows.RowDefinitions.Count;
        rows.RowDefinitions.Add(new(GridLength.Auto));
        var line = new DockPanel { Classes = { "commit-line" } };
        TextBlock? body = null;
        if (commit.Body.Length > 0)
        {
            var key = commit.Sha.Length > 0 ? commit.Sha : commit.Url;
            body = new TextBlock { Name = "ForgeCommitBody", Text = commit.Body, Classes = { "commit-mono", "commit-body" }, IsVisible = expanded.Contains(key) };
            var more = new Button { Name = "ForgeCommitMore", Content = Ui.Icon(ForgeIcons.More, Ui.Muted, 14), Classes = { "commit-more" } };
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
        subject.Name = "ForgeCommitLink";
        ToolTip.SetTip(subject, commit.Detail);
        line.Children.Add(subject);
        Place(rows, line, row, 0);
        if (commit.Signature is "verified" or "unverified")
        {
            var verified = commit.Signature == "verified";
            var badge = new Border { Name = "ForgeCommitSignature", Classes = { "commit-signature", commit.Signature }, Child = new TextBlock { Text = verified ? "Verified" : "Unverified" } };
            ToolTip.SetTip(badge, verified ? site.Forge.Words.Forge + " verified the signature of this commit." : site.Forge.Words.Forge + " could not verify the signature of this commit.");
            Place(rows, badge, row, 1);
        }
        if (commit.Ref.Length > 0)
        {
            var hash = Part(commit.Ref, "commit-hash", commit, open);
            hash.Name = "ForgeCommitHash";
            Place(rows, hash, row, 2);
        }
        if (body is null) return;
        rows.RowDefinitions.Add(new(GridLength.Auto));
        Place(rows, body, row + 1, 0);
        SetColumnSpan(body, 3);
    }

    /// <summary>A muted monospace text of a row; it is a link when the commit has a page on the site's web host.</summary>
    private TextBlock Part(string text, string style, ForgeEvent commit, Action<ForgeEvent> open)
    {
        // The color is local: the hover link remembers it as the one to return to.
        var block = new TextBlock { Text = text, Foreground = Ui.Muted, Classes = { "commit-mono", style } };
        if (!site.Allows(commit.Url)) return block;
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