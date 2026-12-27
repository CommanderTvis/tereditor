using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Gitea.UI;

/// <summary>
/// What Gitea's issue and pull request pages have beyond the shared conversation. Under the title: Edit (title and description), and for a
/// pull request the Commits and Files changed tabs and the review form. At the end of the conversation, above the comment box: Gitea's merge box (the repository's merge styles
/// in Gitea's words, then a confirmation with the commit title, message and Delete branch, as Gitea asks). One box per item lives across
/// refreshes, so an open form or tab survives a poll. Everything it loads or sends runs off the UI thread; a write happens only on a click.
/// </summary>
internal sealed class GiteaDetailBox : StackPanel
{
    private static readonly Dictionary<string, GiteaDetailBox> Boxes = [];

    private readonly IPluginUIContext context;
    private readonly ForgeSite site;
    private readonly string workspace;
    private readonly int number;
    private readonly bool pull;
    private readonly ForgeFixButton editFix, reviewFix;
    private Action refresh = () => { };
    private ForgeDetail? detail;
    private string? seenRevision;
    private int generation;

    private readonly StackPanel editor = new() { Name = "GiteaEditor", Spacing = 8, IsVisible = false };
    private readonly TextBox editTitle = new() { Name = "GiteaEditTitle", PlaceholderText = "Title" };
    private readonly TextBox editBody = new() { Name = "GiteaEditBody", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, PlaceholderText = "Description" };
    private readonly TextBlock editProblem = new() { Name = "GiteaEditProblem", Foreground = Ui.Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel commits = new() { Name = "GiteaCommits", Spacing = 2, IsVisible = false };
    private readonly StackPanel files = new() { Name = "GiteaFiles", Spacing = 6, IsVisible = false };
    private bool commitsLoaded, filesLoaded;

    private readonly StackPanel review = new() { Name = "GiteaReview", Spacing = 8, IsVisible = false };
    private readonly TextBox reviewBody = new() { Name = "GiteaReviewBody", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, PlaceholderText = "Leave a review comment" };
    private readonly TextBlock reviewProblem = new() { Name = "GiteaReviewProblem", Foreground = Ui.Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private readonly Border mergeBox = new() { Name = "GiteaMergeBox", BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12), IsVisible = false };
    private GiteaMergeInfo? merge;
    private string chosenStyle = "";
    private bool confirming, merging;
    private readonly TextBox mergeTitle = new() { Name = "GiteaMergeTitle" };
    private readonly TextBox mergeMessage = new() { Name = "GiteaMergeMessage", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60 };
    private readonly CheckBox deleteBranch = new() { Name = "GiteaMergeDelete" };
    private string? mergeProblem;

    private GiteaDetailBox(IPluginUIContext context, ForgeSite site, string workspace, int number, bool pull)
    {
        this.context = context; this.site = site; this.workspace = workspace; this.number = number; this.pull = pull;
        Name = "GiteaDetailBox";
        editFix = Fix(null); reviewFix = Fix(null);
        Spacing = 10;
        var edit = Ui.Button("Edit", OpenEditor, ForgeIcons.Pencil); edit.Name = "GiteaEdit";
        var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var save = Ui.Button("Save", () => _ = SaveAsync()); save.Name = "GiteaEditSave";
        saveRow.Children.Add(save);
        saveRow.Children.Add(Ui.Button("Cancel", () => { editor.IsVisible = false; editProblem.IsVisible = false; }));
        editor.Children.Add(editTitle); editor.Children.Add(editBody); editor.Children.Add(editProblem); editor.Children.Add(editFix); editor.Children.Add(saveRow);
        tabs.Children.Add(edit);
        if (pull)
        {
            var commitsTab = Ui.Button("Commits", () => Toggle(commits, ref commitsLoaded, LoadCommitsAsync), ForgeIcons.GitCommit); commitsTab.Name = "GiteaCommitsTab";
            var filesTab = Ui.Button("Files changed", () => Toggle(files, ref filesLoaded, LoadFilesAsync), ForgeIcons.FileDiff); filesTab.Name = "GiteaFilesTab";
            var reviewTab = Ui.Button("Review", () => review.IsVisible = !review.IsVisible); reviewTab.Name = "GiteaReviewTab";
            tabs.Children.Add(commitsTab); tabs.Children.Add(filesTab); tabs.Children.Add(reviewTab);
            var verdicts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var (label, kind) in new[] { ("Approve", "approve"), ("Comment", "comment"), ("Request changes", "request-changes") })
            {
                var button = Ui.Button(label, () => _ = ReviewAsync(kind)); button.Name = "GiteaReview_" + kind;
                verdicts.Children.Add(button);
            }
            review.Children.Add(reviewBody); review.Children.Add(reviewProblem); review.Children.Add(reviewFix); review.Children.Add(verdicts);
        }
        Children.Add(tabs);
        Children.Add(editor);
        if (pull) { Children.Add(commits); Children.Add(files); Children.Add(review); }
    }

    /// <summary>The Sign in button for a problem text, when signing in helps.</summary>
    private ForgeFixButton Fix(Action? again, string problem = "") => new(context, site, workspace, again) { Problem = problem };

    /// <summary>The box for the shown item, kept across refreshes of its tab: Edit, Commits, Files changed and Review under the title, as on Gitea.</summary>
    internal static Control? For(ForgeChangeContext change) => Box(change);

    /// <summary>The merge box at the end of a pull request's conversation, as on Gitea; the box under the title was asked for first and refreshed it.</summary>
    internal static Control? Merge(ForgeChangeContext change)
    {
        if (change.Detail is not { Kind: ForgeMethods.Changes } shown || shown.Problem is not null) return null;
        if (!Boxes.TryGetValue(Key(change, shown), out var box)) return null;
        (box.mergeBox.Parent as Panel)?.Children.Remove(box.mergeBox);
        return box.mergeBox;
    }

    private static string Key(ForgeChangeContext change, ForgeDetail shown) => change.Site.Key(change.Workspace) + "|" + shown.Kind + "|" + shown.Number;

    private static GiteaDetailBox? Box(ForgeChangeContext change)
    {
        if (change.Detail is not { } shown || shown.Problem is not null) return null;
        var pull = shown.Kind == ForgeMethods.Changes;
        var key = Key(change, shown);
        if (!Boxes.TryGetValue(key, out var box))
        {
            if (Boxes.Count > 50) Boxes.Clear();
            box = Boxes[key] = new GiteaDetailBox(change.Context, change.Site, change.Workspace, shown.Number, pull);
        }
        (box.Parent as Panel)?.Children.Remove(box);
        box.Update(shown, change.Refresh);
        return box;
    }

    private void Update(ForgeDetail shown, Action again)
    {
        detail = shown; refresh = again;
        if (!pull || shown.Revision == seenRevision) return;
        seenRevision = shown.Revision;
        commitsLoaded = false; filesLoaded = false;
        if (commits.IsVisible) _ = LoadCommitsAsync();
        if (files.IsVisible) _ = LoadFilesAsync();
        _ = LoadMergeAsync();
    }

    private void OpenEditor()
    {
        if (detail is null) return;
        editTitle.Text = detail.Title; editBody.Text = detail.Body;
        editProblem.IsVisible = false; editFix.Problem = "";
        editor.IsVisible = true;
    }

    private async Task SaveAsync()
    {
        if (detail is not { } shown) return;
        var request = new GiteaEditParams(workspace, shown.Kind, number, editTitle.Text ?? "", editBody.Text ?? "") { Remote = site.Remote };
        var result = await Call(ct => context.RequestAsync(GiteaContract.Edit, request, ct).AsTask(), new GiteaWriteResult(false, "Gitea could not be asked."));
        if (!result.Ok) { editProblem.Text = result.Problem; editProblem.IsVisible = true; editFix.Problem = result.Problem ?? ""; return; }
        editor.IsVisible = false;
        refresh();
    }

    private static void Toggle(StackPanel section, ref bool loaded, Func<Task> load)
    {
        section.IsVisible = !section.IsVisible;
        if (section.IsVisible && !loaded) { loaded = true; _ = load(); }
    }

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> request, T failed)
    {
        try { return await Task.Run(() => request(CancellationToken.None)); }
        catch (Exception error) when (error is not OperationCanceledException) { return failed; }
    }

    private async Task LoadCommitsAsync()
    {
        var mine = ++generation;
        commits.Children.Clear(); commits.Children.Add(Ui.Status("Loading…"));
        var answer = await Call(ct => context.RequestAsync(GiteaContract.Commits, new GiteaPullParams(workspace, number) { Remote = site.Remote }, ct).AsTask(), new GiteaCommits([], "Gitea could not be asked."));
        if (mine != generation) return;
        commits.Children.Clear();
        if (answer.Problem is { } problem) { commits.Children.Add(Ui.Note(problem, Ui.Danger, 13)); commits.Children.Add(Fix(() => _ = LoadCommitsAsync(), problem)); return; }
        commits.Children.Add(Ui.Text(answer.Commits.Count == 1 ? "1 commit" : answer.Commits.Count + " commits", Ui.Muted, 13));
        foreach (var commit in answer.Commits)
        {
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Margin = new Thickness(0, 2) };
            var face = ForgeAvatars.Avatar(new(commit.Author, commit.AvatarUrl), ForgeAvatars.Source(context), 20);
            row.Children.Add(face);
            var subject = Ui.Text(commit.Subject, Ui.TextBrush, 13); subject.Margin = new Thickness(8, 0); subject.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(subject, 1); row.Children.Add(subject);
            var sha = Ui.Text(commit.Sha.Length >= 10 ? commit.Sha[..10] : commit.Sha, Ui.Muted, 12); sha.FontFamily = Ui.CodeFont;
            Grid.SetColumn(sha, 2); row.Children.Add(sha);
            ToolTip.SetTip(row, commit.Author + " · " + commit.At);
            commits.Children.Add(row);
        }
    }

    private async Task LoadFilesAsync()
    {
        var mine = ++generation;
        files.Children.Clear(); files.Children.Add(Ui.Status("Loading…"));
        var answer = await Call(ct => context.RequestAsync(GiteaContract.Files, new GiteaPullParams(workspace, number) { Remote = site.Remote }, ct).AsTask(), new GiteaFiles([], 0, "Gitea could not be asked."));
        if (mine != generation) return;
        files.Children.Clear();
        var added = answer.Files.Sum(f => f.Additions); var removed = answer.Files.Sum(f => f.Deletions);
        files.Children.Add(Ui.Text($"{Units.Count(answer.Files.Count, "changed file")} with {Units.Count(added, "addition")} and {Units.Count(removed, "deletion")}", Ui.Muted, 13));
        if (answer.Problem is { } problem) { files.Children.Add(Ui.Note(problem, Ui.Danger, 13)); files.Children.Add(Fix(() => _ = LoadFilesAsync(), problem)); }
        foreach (var file in answer.Files) files.Children.Add(File(file));
    }

    private const int ShownLines = 400;

    private static Control File(GiteaFile file)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Text(file.Status switch { "added" => "Added", "deleted" => "Deleted", "renamed" => "Renamed", _ => "Changed" }, Ui.Muted, 12));
        var name = Ui.Text(file.Previous.Length > 0 && file.Previous != file.Name ? file.Previous + " → " + file.Name : file.Name, Ui.TextBrush, 13);
        name.FontFamily = Ui.CodeFont;
        head.Children.Add(name);
        head.Children.Add(Ui.Text("+" + file.Additions, ForgeColors.Open, 12));
        head.Children.Add(Ui.Text("-" + file.Deletions, ForgeColors.Closed, 12));
        var body = new StackPanel { Name = "GiteaPatch", Spacing = 0 };
        var lines = file.Patch.Split('\n');
        if (file.Patch.Length == 0) body.Children.Add(Ui.Text("Binary file or diff not shown.", Ui.Muted, 12));
        foreach (var line in lines.Take(ShownLines))
        {
            var (fill, ink) = line.StartsWith('+') ? (Ui.Alpha(Colors.Green, 18), (IBrush)Ui.TextBrush) : line.StartsWith('-') ? (Ui.Alpha(Colors.Red, 18), Ui.TextBrush) : line.StartsWith("@@", StringComparison.Ordinal) ? (Ui.Alpha(Colors.SteelBlue, 18), Ui.Muted) : (Colors.Transparent, Ui.TextBrush);
            var text = new SelectableTextBlock { Text = line.Length == 0 ? " " : line, FontFamily = Ui.CodeFont, FontSize = 12, Foreground = ink, TextWrapping = TextWrapping.NoWrap };
            body.Children.Add(new Border { Background = new SolidColorBrush(fill), Padding = new Thickness(8, 0), Child = text });
        }
        if (lines.Length > ShownLines) body.Children.Add(Ui.Text($"{lines.Length - ShownLines} more lines. Open the file on Gitea to see them.", Ui.Muted, 12));
        var scroller = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = body };
        return new Expander { Header = head, Content = scroller, HorizontalAlignment = HorizontalAlignment.Stretch, IsExpanded = file.Additions + file.Deletions <= 200 };
    }

    private async Task ReviewAsync(string kind)
    {
        var request = new GiteaReviewParams(workspace, number, kind, reviewBody.Text ?? "") { Remote = site.Remote };
        var result = await Call(ct => context.RequestAsync(GiteaContract.Review, request, ct).AsTask(), new GiteaWriteResult(false, "Gitea could not be asked."));
        if (!result.Ok) { reviewProblem.Text = result.Problem; reviewProblem.IsVisible = true; reviewFix.Problem = result.Problem ?? ""; return; }
        reviewProblem.IsVisible = false; reviewFix.Problem = ""; reviewBody.Text = ""; review.IsVisible = false;
        refresh();
    }

    /// <summary>Gitea's own names of its merge styles, as its merge button says them.</summary>
    internal static string StyleLabel(string style) => style switch
    {
        "merge" => "Create merge commit",
        "rebase" => "Rebase then fast-forward",
        "rebase-merge" => "Rebase then create merge commit",
        "squash" => "Create squash commit",
        "fast-forward-only" => "Fast-forward only",
        "manually-merged" => "Mark as manually merged",
        _ => style
    };

    private async Task LoadMergeAsync()
    {
        if (detail is not { State: "open" }) { mergeBox.IsVisible = false; return; }
        var answer = await Call(ct => context.RequestAsync(GiteaContract.MergeInfo, new GiteaPullParams(workspace, number) { Remote = site.Remote }, ct).AsTask(), new GiteaMergeInfo(false, [], "", "", false, null, "Gitea could not be asked."));
        // A newer head than the confirmation was made for closes it, so a merge never goes out for commits the user did not see.
        if (merge is not null && answer.Head != merge.Head) confirming = false;
        merge = answer;
        if (!answer.Styles.Contains(chosenStyle)) chosenStyle = answer.DefaultStyle;
        RenderMerge();
    }

    private void RenderMerge()
    {
        if (merge is not { } info || detail is not { State: "open" }) { mergeBox.IsVisible = false; return; }
        mergeBox.IsVisible = true;
        var panel = new StackPanel { Spacing = 8 };
        var (icon, brush, line) = info.Problem is { } problem ? (ForgeIcons.AlertImportant, Ui.Danger, problem)
            : info.Blocked is { } blocked ? (ForgeIcons.AlertImportant, info.Conflicts ? ForgeColors.Closed : ForgeColors.Neutral, blocked)
            : (ForgeIcons.CheckboxCircle, ForgeColors.Open, "This pull request can be merged automatically.");
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        status.Children.Add(Ui.Icon(icon, brush, 16));
        var statusText = Ui.Text(line, Ui.TextBrush, 13); statusText.Name = "GiteaMergeStatus"; statusText.TextWrapping = TextWrapping.Wrap;
        status.Children.Add(statusText);
        panel.Children.Add(status);
        if (info.Problem is { } reason) panel.Children.Add(Fix(() => _ = LoadMergeAsync(), reason));
        if (info.CanMerge && info.Styles.Count > 0)
        {
            if (!confirming)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var start = Ui.Button(StyleLabel(chosenStyle), () => { confirming = true; mergeTitle.Text = DefaultTitle(); mergeMessage.Text = ""; deleteBranch.IsChecked = info.DeleteBranchDefault && info.SameRepository; RenderMerge(); });
                start.Name = "GiteaMergeStart"; start.Background = ForgeColors.Open; start.Foreground = Brushes.White; start.BorderBrush = ForgeColors.Open;
                row.Children.Add(start);
                if (info.Styles.Count > 1)
                {
                    var styles = new ComboBox { Name = "GiteaMergeStyle", ItemsSource = info.Styles.Select(StyleLabel).ToList(), SelectedIndex = Math.Max(0, info.Styles.ToList().IndexOf(chosenStyle)) };
                    styles.SelectionChanged += (_, _) =>
                    {
                        if (styles.SelectedIndex >= 0 && styles.SelectedIndex < info.Styles.Count && info.Styles[styles.SelectedIndex] != chosenStyle) { chosenStyle = info.Styles[styles.SelectedIndex]; RenderMerge(); }
                    };
                    row.Children.Add(styles);
                }
                panel.Children.Add(row);
            }
            else
            {
                var manual = chosenStyle == "manually-merged";
                if (!manual && chosenStyle is not ("rebase" or "fast-forward-only"))
                {
                    panel.Children.Add(mergeTitle.Parent is Panel p1 ? Detach(mergeTitle, p1) : mergeTitle);
                    panel.Children.Add(mergeMessage.Parent is Panel p2 ? Detach(mergeMessage, p2) : mergeMessage);
                }
                if (!manual && info.SameRepository && info.HeadBranch.Length > 0)
                {
                    deleteBranch.Content = "Delete branch \"" + info.HeadBranch + "\"";
                    panel.Children.Add(deleteBranch.Parent is Panel p3 ? Detach(deleteBranch, p3) : deleteBranch);
                }
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var confirm = Ui.Button(merging ? "Merging…" : StyleLabel(chosenStyle), () => _ = MergeAsync());
                confirm.Name = "GiteaMergeConfirm"; confirm.IsEnabled = !merging; confirm.Background = ForgeColors.Open; confirm.Foreground = Brushes.White; confirm.BorderBrush = ForgeColors.Open;
                buttons.Children.Add(confirm);
                var cancel = Ui.Button("Cancel", () => { confirming = false; mergeProblem = null; RenderMerge(); }); cancel.Name = "GiteaMergeCancel"; cancel.IsEnabled = !merging;
                buttons.Children.Add(cancel);
                panel.Children.Add(buttons);
            }
        }
        if (mergeProblem is { } why) { var text = Ui.Text(why, Ui.Danger, 13); text.Name = "GiteaMergeProblem"; text.TextWrapping = TextWrapping.Wrap; panel.Children.Add(text); panel.Children.Add(Fix(() => { mergeProblem = null; _ = LoadMergeAsync(); }, why)); }
        mergeBox.Child = panel;
    }

    private static Control Detach(Control control, Panel parent) { parent.Children.Remove(control); return control; }

    // Gitea's default title of a merge commit: "Merge pull request '<title>' (#N) from <head> into <base>"; a squash keeps the title and number.
    private string DefaultTitle() => detail is not { } d ? "" : chosenStyle == "squash"
        ? d.Title + " (#" + d.Number + ")"
        : "Merge pull request '" + d.Title + "' (#" + d.Number + ") from " + (d.Change?.HeadRef ?? "") + " into " + (d.Change?.BaseRef ?? "");

    private async Task MergeAsync()
    {
        if (merging || merge is not { } info) return;
        merging = true; mergeProblem = null; RenderMerge();
        var request = new GiteaMergeParams(workspace, number, chosenStyle, info.Head, deleteBranch.IsChecked == true && info.SameRepository, mergeTitle.Text ?? "", mergeMessage.Text ?? "") { Remote = site.Remote };
        var result = await Call(ct => context.RequestAsync(GiteaContract.Merge, request, ct).AsTask(), new GiteaWriteResult(false, "Gitea could not be asked. The pull request may have been merged. Refresh before you try again."));
        merging = false;
        if (!result.Ok) { mergeProblem = result.Problem; RenderMerge(); return; }
        confirming = false;
        context.Notify(PluginNotificationKind.Info, "Pull request merged", "#" + number + " was merged with " + StyleLabel(chosenStyle).ToLowerInvariant() + ".");
        refresh();
    }
}