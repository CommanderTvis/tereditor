using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.GitHub.UI;

/// <summary>
/// The new issue form of the Issues tab, in GitHub's layout: a title, a description with Write and Preview, Cancel and Create. Nothing is
/// sent except by a click on Create, which needs a title. The draft (title, description and that the form is open) lives in
/// <see cref="GitHubDrafts"/> by workspace, so switching tabs, a refresh and a failed send keep it; it is cleared only when GitHub has made
/// the issue. One send at a time per workspace, however often Create is clicked. Cancel leaves the form, or, while a send runs, cancels it.
/// </summary>
internal sealed class GitHubNewIssue : Border
{
    internal const double Inset = 16;

    private static readonly HashSet<string> InFlight = [];

    private readonly string workspace;
    private readonly Func<string, string, CancellationToken, Task<GitHubCreateIssueResult>> create;
    private readonly Action<GitHubItem> created;
    private readonly Action leave;
    private readonly TextBox title = new() { Name = "GitHubIssueTitle", PlaceholderText = "Title" };
    private readonly GitHubMarkdownEditor editor;
    private readonly Button submit, cancel;
    private readonly TextBlock status = Ui.Text("", Ui.Muted, 13);
    private readonly ProgressBar progress = new() { Name = "GitHubIssueProgress", IsIndeterminate = true, IsVisible = false, Height = 4 };
    private CancellationTokenSource? sending;
    private bool canceled;

    public GitHubNewIssue(string workspace, GitHubLinker? linker, Func<string, string, CancellationToken, Task<GitHubCreateIssueResult>> create, Action<GitHubItem> created, Action leave)
    {
        this.workspace = workspace; this.create = create; this.created = created; this.leave = leave;
        Name = "GitHubNewIssue";
        editor = new("GitHubIssueBody", "Add a description", 220, linker);
        status.TextWrapping = TextWrapping.Wrap; status.TextTrimming = TextTrimming.None;
        var heading = Ui.Text("New issue", Ui.TextBrush, 22);
        heading.FontWeight = FontWeight.SemiBold;
        var titleLabel = Ui.Text("Add a title", Ui.TextBrush, 14); titleLabel.FontWeight = FontWeight.SemiBold;
        var bodyLabel = Ui.Text("Add a description", Ui.TextBrush, 14); bodyLabel.FontWeight = FontWeight.SemiBold;
        cancel = Ui.Button("Cancel", Cancel); cancel.Name = "GitHubIssueCancel";
        submit = Ui.Button("Create", () => _ = CreateAsync());
        submit.Name = "GitHubIssueCreate"; submit.Background = GitHubTab.Open; submit.Foreground = Brushes.White;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, submit } };
        Child = new StackPanel { Spacing = 8, Children = { heading, titleLabel, title, bodyLabel, editor, status, progress, buttons } };
        Padding = new Thickness(Inset);
        Margin = new Thickness(24, 16);
        MaxWidth = 1012;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        title.Text = GitHubDrafts.Get(TitleKey(workspace));
        editor.Text = GitHubDrafts.Get(BodyKey(workspace));
        // The property itself, not TextChanged: that event can arrive after the next click, and Create must follow the title at once.
        title.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { GitHubDrafts.Set(TitleKey(workspace), title.Text ?? ""); Update(); } };
        editor.Box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) GitHubDrafts.Set(BodyKey(workspace), editor.Text); };
        if (InFlight.Contains(workspace)) { status.Text = "Creating the issue…"; progress.IsVisible = true; }
        Update();
    }

    private static string TitleKey(string workspace) => workspace + "|new-issue|title";
    private static string BodyKey(string workspace) => workspace + "|new-issue|body";
    private static string OpenKey(string workspace) => workspace + "|new-issue|open";

    /// <summary>Whether the form is open for this workspace (it stays open across tab switches).</summary>
    public static bool IsOpen(string workspace) => GitHubDrafts.Get(OpenKey(workspace)).Length > 0;

    public static void SetOpen(string workspace, bool open) => GitHubDrafts.Set(OpenKey(workspace), open ? "1" : "");

    /// <summary>Whether a send for this workspace has not answered yet.</summary>
    public static bool Sending(string workspace)
    {
        lock (InFlight) return InFlight.Contains(workspace);
    }

    private bool Busy => sending is not null;

    private void Update()
    {
        var has = (title.Text ?? "").Trim().Length > 0;
        submit.IsEnabled = has && !Sending(workspace);
        title.IsEnabled = !Busy; editor.IsEnabled = !Busy;
        progress.IsVisible = Sending(workspace);
    }

    private void Cancel()
    {
        if (sending is { } running) { canceled = true; running.Cancel(); return; }
        SetOpen(workspace, false);
        leave();
    }

    private async Task CreateAsync()
    {
        var name = (title.Text ?? "").Trim();
        if (name.Length == 0) return;
        // Taken before the first await: a second click finds the workspace busy and does nothing.
        lock (InFlight) if (!InFlight.Add(workspace)) return;
        var run = sending = new CancellationTokenSource();
        canceled = false;
        status.Foreground = Ui.Muted; status.Text = "Creating the issue…";
        Update();
        GitHubCreateIssueResult result;
        try { result = await create(name, editor.Text, run.Token); }
        catch (OperationCanceledException) { result = new(false, "Canceled. The issue may already exist on GitHub. Check the Issues list before you try again."); }
        catch (Exception error) { result = new(false, error.Message); }
        lock (InFlight) InFlight.Remove(workspace);
        sending = null; run.Dispose();
        if (result.Ok && result.Item is { } item)
        {
            GitHubDrafts.Set(TitleKey(workspace), ""); GitHubDrafts.Set(BodyKey(workspace), ""); SetOpen(workspace, false);
            title.Text = ""; editor.Text = ""; status.Text = "";
            Update();
            created(item);
            return;
        }
        status.Foreground = canceled ? Ui.Muted : Ui.Danger;
        status.Text = result.Problem ?? "gh could not create the issue.";
        Update();
    }
}