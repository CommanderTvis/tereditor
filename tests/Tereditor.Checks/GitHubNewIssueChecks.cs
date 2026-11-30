using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>Headless: the New issue button and its gate, the form (draft, Create, Cancel, one send at a time, failures) and its pictures in both themes.</summary>
internal static partial class GitHubBrowserChecks
{
    private static readonly GitHubItem NewItem = new(12, "Fix it", "open", false, "me", [], 0, "2026-11-05T10:00:00Z", "2026-11-05T10:00:00Z", null, "https://github.com/o/r/issues/12", "none", "none");

    private static void Click(Control root, string name)
    {
        var button = Named(root, name) as Button ?? throw new InvalidOperationException("No button " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Settle(Func<bool> done, string what)
    {
        for (var i = 0; i < 500 && !done(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Require(done(), "Timed out waiting for " + what);
    }

    private static void NewIssueUi()
    {
        static GitHubItem Row(int number) => new(number, "Title " + number, "open", false, "ann", [], 0, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/issues/" + number, "none", "none");
        // The button shows on the issue list only where creating can work; otherwise a plain note says why.
        var issues = new GitHubTab(null!, "w-gate", GitHubTab.Issues);
        issues.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Require(Named(issues, "GitHubNewIssue") is Button { IsVisible: true } && Named(issues, "GitHubNewIssueWhy") is null, "The issue list has a New issue button");
        var pulls = new GitHubTab(null!, "w-gate", GitHubTab.Pulls);
        pulls.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Require(Named(pulls, "GitHubNewIssue") is null && Named(pulls, "GitHubNewIssueWhy") is null, "The pull request list has no New issue button");
        var off = new GitHubTab(null!, "w-gate", GitHubTab.Issues);
        off.RenderList(new(false, "r", "o/r", [], 0, 0, false) { NewIssueBlocked = "Issues are turned off for this repository." });
        Require(Named(off, "GitHubNewIssue") is null && Named(off, "GitHubNewIssueWhy") is TextBlock { Text: var why } && why!.Contains("turned off", StringComparison.Ordinal), "Where issues are off there is no button, only the reason");

        // Opening the form; the draft survives a new tab object (a switch of tabs) and the form stays open.
        var quiet = DispatchProxy.Create<IPluginUIContext, GitHubFakeContext>();
        var tab = new GitHubTab(quiet, "w-form", GitHubTab.Issues);
        tab.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Click(tab, "GitHubNewIssue");
        Require(Named(tab, "GitHubNewIssue") is GitHubNewIssue && Named(tab, "GitHubIssueTitle") is TextBox, "New issue opens the form in the same tab");
        var create = (Button)Named(tab, "GitHubIssueCreate")!;
        Require(!create.IsEnabled, "Create is disabled without a title");
        var title = (TextBox)Named(tab, "GitHubIssueTitle")!;
        title.Text = "   "; Require(!create.IsEnabled, "A blank title does not enable Create");
        title.Text = "Crash on save"; Require(create.IsEnabled, "A title enables Create");
        ((TextBox)Named(tab, "GitHubIssueBody")!).Text = "Steps to reproduce";
        Require(Named(tab, "GitHubWriteTab") is not null && Named(tab, "GitHubPreviewTab") is not null, "The description has Write and Preview");
        var again = new GitHubTab(quiet, "w-form", GitHubTab.Issues);
        Require(Named(again, "GitHubNewIssue") is GitHubNewIssue && ((TextBox)Named(again, "GitHubIssueTitle")!).Text == "Crash on save" && ((TextBox)Named(again, "GitHubIssueBody")!).Text == "Steps to reproduce", "A tab shown again keeps the form open with its draft");
        Click(again, "GitHubIssueCancel");
        Require(GitHubDrafts.Get("w-form|new-issue|title") == "Crash on save" && !GitHubNewIssue.IsOpen("w-form"), "Cancel leaves the form and keeps the draft");
        GitHubDrafts.Set("w-form|new-issue|title", ""); GitHubDrafts.Set("w-form|new-issue|body", "");

        FormSends();
        FormChoices();
        CreatedIssueReachesTheTab();
        NewIssueRenders();
        Console.WriteLine("PASS GitHub New issue: gate, form, draft, one send at a time, failure keeps the draft, Cancel, and the new issue opens");
    }

    /// <summary>The form with a gated fake host: one request for two clicks, a failure keeps the draft and shows the reason, Cancel stops a send, success clears the draft.</summary>
    private static void FormSends()
    {
        var calls = new List<(string Title, string Body)>();
        TaskCompletionSource<GitHubCreateIssueResult>? gate = null;
        CancellationToken seen = default;
        GitHubItem? made = null;
        var left = 0;
        var answers = 0;
        var form = new GitHubNewIssue("w-send", null, (draft, ct) => { calls.Add((draft.Title, draft.Body)); seen = ct; gate = new(TaskCreationOptions.RunContinuationsAsynchronously); ct.Register(() => gate.TrySetCanceled(ct)); return gate.Task; }, result => { made = result.Item; answers++; }, () => left++);
        var title = (TextBox)Named(form, "GitHubIssueTitle")!;
        var body = (TextBox)Named(form, "GitHubIssueBody")!;
        var submit = (Button)Named(form, "GitHubIssueCreate")!;
        var progress = (ProgressBar)Named(form, "GitHubIssueProgress")!;
        title.Text = "  Crash on save "; body.Text = "Steps";
        Click(form, "GitHubIssueCreate"); Click(form, "GitHubIssueCreate");
        Require(calls.Count == 1 && calls[0] == ("Crash on save", "Steps"), "Two clicks on Create send one request with the trimmed title: " + calls.Count);
        Require(!submit.IsEnabled && progress.IsVisible && !title.IsEnabled && GitHubNewIssue.Sending("w-send"), "While sending, Create is off, the draft is locked and progress shows");
        var twinAnswers = 0;
        var twin = new GitHubNewIssue("w-send", null, (_, _) => throw new InvalidOperationException("second send"), _ => twinAnswers++, () => { });
        Click(twin, "GitHubIssueCreate");
        Require(Named(twin, "GitHubIssueProgress") is ProgressBar { IsVisible: true } && !((Button)Named(twin, "GitHubIssueCreate")!).IsEnabled && calls.Count == 1, "A form made while a send runs shows it as busy and cannot send a second one");
        // A failure keeps the draft and shows GitHub's reason; Create works again.
        gate!.SetResult(new(false, "gh: Validation Failed (HTTP 422)"));
        Settle(() => submit.IsEnabled, "the failed send");
        var status = form.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == "gh: Validation Failed (HTTP 422)");
        Require(title.Text == "  Crash on save " && body.Text == "Steps" && made is null && !progress.IsVisible && ReferenceEquals(status.Foreground, Ui.Danger), "A failure keeps the draft and shows GitHub's reason");
        Require(GitHubDrafts.Get("w-send|new-issue|title").Length > 0, "The failed send keeps the saved draft");
        Require(twin.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "gh: Validation Failed (HTTP 422)") && ((Button)Named(twin, "GitHubIssueCreate")!).IsEnabled, "The second form hears the same answer");
        // Cancel while sending cancels the request, says the issue may exist, and keeps the draft.
        Click(form, "GitHubIssueCreate");
        Require(calls.Count == 2, "Create after a failure sends again");
        Click(form, "GitHubIssueCancel");
        Require(seen.IsCancellationRequested && left == 0, "Cancel during a send cancels the request and does not leave the form");
        Settle(() => submit.IsEnabled, "the canceled send");
        Require(form.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("may already exist", StringComparison.Ordinal) == true) && title.Text!.Length > 0, "A canceled send says the issue may exist and keeps the draft");
        // Success clears the draft and hands over the new issue once.
        Click(form, "GitHubIssueCreate");
        var lateAnswers = 0;
        _ = new GitHubNewIssue("w-send", null, (_, _) => throw new InvalidOperationException("third send"), _ => lateAnswers++, () => { });
        gate!.SetResult(new(true, null, NewItem));
        Settle(() => made is not null, "the created issue");
        Require(answers == 1 && lateAnswers == 1 && twinAnswers == 0, "Every form that was showing a send hears its success once");
        Require(made!.Number == 12 && (title.Text ?? "") == "" && GitHubDrafts.Get("w-send|new-issue|title") == "" && GitHubDrafts.Get("w-send|new-issue|body") == "" && !GitHubNewIssue.IsOpen("w-send") && !GitHubNewIssue.Sending("w-send"), "Success clears the draft and the form's open flag");
        // Cancel when idle leaves the form.
        Click(form, "GitHubIssueCancel");
        Require(left == 1, "Cancel with nothing sent leaves the form");
    }

    private static void Tick(ListBox list, string name)
    {
        var item = list.Items.OfType<ListBoxItem>().First(i => (string?)i.Tag == name);
        list.SelectedItems!.Add(item);
    }

    /// <summary>Labels and assignees: offered only with push access, shown as chosen, kept in the draft across forms, failures and Cancel, sent as lists, cleared only by success.</summary>
    private static void FormChoices()
    {
        var sent = new List<GitHubNewIssue.Draft>();
        TaskCompletionSource<GitHubCreateIssueResult>? gate = null;
        var made = 0;
        GitHubNewIssue Make(Func<CancellationToken, Task<GitHubAssignees>>? people = null) =>
            new("w-pick", null, (draft, _) => { sent.Add(draft); gate = new(TaskCreationOptions.RunContinuationsAsynchronously); return gate.Task; }, _ => made++, () => { },
                people ?? (_ => Task.FromResult(new GitHubAssignees([new("ann", ""), new("bob", "")]))));
        GitHubLabel[] labels = [new("bug", "d73a4a"), new("help wanted", "008672")];
        var form = Make();
        Require(Named(form, "GitHubIssueExtras") is { IsVisible: false }, "Labels and assignees are hidden until the account is known to have push access");
        form.SetChoices(labels, false);
        Require(Named(form, "GitHubIssueExtras") is { IsVisible: false }, "They stay hidden without push access");
        ((TextBox)Named(form, "GitHubIssueTitle")!).Text = "Crash";
        form.SetChoices(labels, true);
        Require(Named(form, "GitHubIssueExtras") is { IsVisible: true } && form.LabelList.Items.Count == 2 && form.PeopleList.Items.Count == 2, "With push access the form offers the repository's labels and the assignable people");
        Tick(form.LabelList, "bug"); Tick(form.LabelList, "help wanted"); Tick(form.PeopleList, "bob");
        Require(Named(form, "GitHubIssueChosen") is WrapPanel { Children.Count: 3 }, "What is chosen is shown as chips");
        Require(GitHubDrafts.Get("w-pick|new-issue|labels").Split('\n').Order().SequenceEqual(["bug", "help wanted"]) && GitHubDrafts.Get("w-pick|new-issue|assignees") == "bob", "The choices are part of the draft");
        form.LabelList.SelectedItems!.Remove(form.LabelList.Items.OfType<ListBoxItem>().First(i => (string?)i.Tag == "help wanted"));
        Require(Named(form, "GitHubIssueChosen") is WrapPanel { Children.Count: 2 } && GitHubDrafts.Get("w-pick|new-issue|labels") == "bug", "Unticking a row takes it off the chips and the draft");
        Require(sent.Count == 0, "Choosing sends nothing");

        // A form made later (a tab shown again) has the same choices, ticked, and Cancel keeps them.
        var again = Make();
        again.SetChoices(labels, true);
        Require(Named(again, "GitHubIssueChosen") is WrapPanel { Children.Count: 2 } && again.LabelList.SelectedItems!.Count == 1 && again.PeopleList.SelectedItems!.Count == 1, "A form shown again keeps the choices, chosen and ticked");
        Click(again, "GitHubIssueCancel");
        Require(GitHubDrafts.Get("w-pick|new-issue|labels") == "bug" && GitHubDrafts.Get("w-pick|new-issue|assignees") == "bob", "Cancel keeps the choices");

        // Create sends them as lists; a failure keeps them; success clears them.
        Click(again, "GitHubIssueCreate");
        Require(sent.Count == 1 && sent[0].Labels.SequenceEqual(["bug"]) && sent[0].Assignees.SequenceEqual(["bob"]), "Create sends the title, the description and the choices");
        gate!.SetResult(new(false, "gh: Validation Failed (HTTP 422)"));
        Settle(() => ((Button)Named(again, "GitHubIssueCreate")!).IsEnabled, "the failed send");
        Require(GitHubDrafts.Get("w-pick|new-issue|labels") == "bug" && Named(again, "GitHubIssueChosen") is WrapPanel { Children.Count: 2 }, "A failure keeps the choices");
        Click(again, "GitHubIssueCreate");
        gate!.SetResult(new(true, null, NewItem));
        Settle(() => made == 1, "the created issue");
        Require(GitHubDrafts.Get("w-pick|new-issue|labels") == "" && GitHubDrafts.Get("w-pick|new-issue|assignees") == "" && Named(again, "GitHubIssueChosen") is WrapPanel { Children.Count: 0 } && again.LabelList.SelectedItems!.Count == 0, "Success clears the choices");

        // Not allowed: whatever the draft holds is not sent.
        GitHubDrafts.Set("w-pick|new-issue|labels", "bug");
        var plain = Make();
        plain.SetChoices(labels, false);
        ((TextBox)Named(plain, "GitHubIssueTitle")!).Text = "Crash";
        Click(plain, "GitHubIssueCreate");
        Require(sent.Count == 3 && sent[2].Labels.Count == 0 && sent[2].Assignees.Count == 0, "Without push access no label or assignee is sent");
        gate!.SetResult(new(false, "stop"));
        Settle(() => !GitHubNewIssue.Sending("w-pick"), "the last send");
        GitHubDrafts.Set("w-pick|new-issue|labels", ""); GitHubDrafts.Set("w-pick|new-issue|title", "");
    }

    /// <summary>A made issue opens in the tab, the list shows it until GitHub's search has it, and a poll never replaces the open form.</summary>
    private static void CreatedIssueReachesTheTab()
    {
        var context = DispatchProxy.Create<IPluginUIContext, GitHubFakeContext>();
        var fake = (GitHubFakeContext)(object)context;
        fake.Detail = new(false, "rev1", "o/r", GitHubTab.Issues, 12, "Fix it", "open", false, "me", "2026-11-05T10:00:00Z", "https://github.com/o/r/issues/12", "Body", [], [], null, [], false, null);
        var tab = new GitHubTab(context, "w-open", GitHubTab.Issues);
        tab.IssueCreated(new(true, null, NewItem));
        Settle(() => Named(tab, "GitHubConversation") is not null, "the new issue to open");
        Require(Volatile.Read(ref fake.Requests) == 1, "Making an issue opens it with one request");
        // What GitHub did not apply is said on the new issue.
        var noted = new GitHubTab(context, "w-note", GitHubTab.Issues);
        noted.IssueCreated(new(true, null, NewItem) { Note = "Not applied: label bug. GitHub dropped them. Set them on GitHub." });
        Settle(() => Named(noted, "GitHubConversation") is not null, "the noted issue to open");
        Require(Named(noted, "GitHubCreatedNote") is TextBlock { Text: var noteText } && noteText!.StartsWith("Not applied: label bug", StringComparison.Ordinal), "A choice GitHub dropped is named on the new issue");
        var stale = new GitHubList(false, "r1", "o/r", [new(3, "Old", "open", false, "ann", [], 0, "2026-11-01T10:00:00Z", "2026-11-01T10:00:00Z", null, "https://github.com/o/r/issues/3", "none", "none")], 1, 0, false);
        var merged = tab.WithCreated(stale);
        Require(merged.Items.Select(i => i.Number).SequenceEqual([12, 3]) && merged.Open == 2, "A list that search has not caught up with shows the new issue first");
        var caught = tab.WithCreated(stale with { Items = [NewItem, .. stale.Items] });
        Require(caught.Items.Count == 2 && tab.WithCreated(stale).Items.Count == 1, "Once the list has the issue it is not added again or later");

        // GitHub made the issue but the answer could not be read: no item, back to a live list; nothing says it failed.
        GitHubNewIssue.SetOpen("w-garbled", true);
        var garbled = new GitHubTab(context, "w-garbled", GitHubTab.Issues);
        GitHubNewIssue.SetOpen("w-garbled", false);
        var lists = Volatile.Read(ref fake.Lists);
        var details = Volatile.Read(ref fake.Requests);
        garbled.IssueCreated(new(true, "The issue was created, but GitHub's answer could not be read."));
        Settle(() => Volatile.Read(ref fake.Lists) > lists, "the live list after an unreadable answer");
        Require(Volatile.Read(ref fake.Requests) == details, "An issue made with an unreadable answer goes back to a live list, not to a conversation");

        // An open form is not replaced by the refresh that runs when the tab is shown.
        GitHubNewIssue.SetOpen("w-poll", true);
        var form = new GitHubTab(context, "w-poll", GitHubTab.Issues);
        // Showing the tab asks GitHub once, for the labels and the account's rights the form needs; it never reloads the list or an issue, and the form stays.
        var requests = Volatile.Read(ref fake.Requests);
        var listsBefore = Volatile.Read(ref fake.Lists);
        var window = Show(form);
        Settle(() => Volatile.Read(ref fake.Lists) > listsBefore, "the form's one request for labels");
        Frame(window);
        Require(Named(form, "GitHubNewIssue") is GitHubNewIssue && Volatile.Read(ref fake.Requests) == requests && Volatile.Read(ref fake.Lists) == listsBefore + 1, "Showing a tab with an open form keeps the form and asks GitHub only for the form's choices");
        window.Close();
        GitHubNewIssue.SetOpen("w-poll", false);
    }

    /// <summary>The list header, the reason note and the form with an error, in both themes (kept with TEREDITOR_CHECKS_KEEP=1).</summary>
    private static void NewIssueRenders()
    {
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var open = new GitHubTab(null!, "w-r1", GitHubTab.Issues);
                open.RenderList(new(false, "r", "o/r", [new(1, "Crash on save", "open", false, "ann", [new("bug", "d73a4a")], 2, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/issues/1", "none", "none")], 1, 0, false));
                var off = new GitHubTab(null!, "w-r2", GitHubTab.Issues);
                off.RenderList(new(false, "r", "o/r", [], 0, 0, false) { NewIssueBlocked = "Issues are turned off for this repository. Turn them on in the repository settings on GitHub." });
                GitHubDrafts.Set("w-r3|new-issue|title", "Crash on save");
                GitHubDrafts.Set("w-r3|new-issue|body", "Open a file.\n\n- Press **Save**\n- The app closes");
                GitHubNewIssue.SetOpen("w-r3", true);
                var formed = new GitHubTab(null!, "w-r3", GitHubTab.Issues);
                var window = Show(new Grid { ColumnDefinitions = new("*,*"), Width = 1500, Children = { Scroller(open), Wrap(Scroller(off), 1) } }, 1500, 520);
                window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                window.Background = Ui.Terminal;
                Frame(window);
                Save(window, "list-" + theme);
                window.Close();

                var failed = new GitHubNewIssue("w-r4", null, (_, _) => Task.FromResult(new GitHubCreateIssueResult(false, "gh: Validation Failed (HTTP 422)")), _ => { }, () => { });
                ((TextBox)Named(failed, "GitHubIssueTitle")!).Text = "Crash on save";
                Click(failed, "GitHubIssueCreate");
                Settle(() => !GitHubNewIssue.Sending("w-r4"), "the failed send");
                var second = Show(new Grid { ColumnDefinitions = new("*,*"), Width = 1500, Children = { Scroller(formed), Wrap(failed, 1) } }, 1500, 640);
                second.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                second.Background = Ui.Terminal;
                Frame(second);
                Save(second, "form-" + theme);
                second.Close();
                GitHubNewIssue.SetOpen("w-r3", false);
                var picks = new GitHubNewIssue("w-r5", null, (_, _) => Task.FromResult(new GitHubCreateIssueResult(false, "stop")), _ => { }, () => { }, _ => Task.FromResult(new GitHubAssignees([new("ann", ""), new("bob", "")])));
                ((TextBox)Named(picks, "GitHubIssueTitle")!).Text = "Crash on save";
                picks.SetChoices([new("bug", "d73a4a"), new("help wanted", "008672"), new("good first issue", "7057ff")], true);
                Tick(picks.LabelList, "bug"); Tick(picks.LabelList, "good first issue"); Tick(picks.PeopleList, "bob");
                var third = Show(picks, 900, 640);
                third.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                third.Background = Ui.Terminal;
                Frame(third);
                Save(third, "choices-" + theme);
                third.Close();
                GitHubDrafts.Set("w-r5|new-issue|title", ""); GitHubDrafts.Set("w-r5|new-issue|labels", ""); GitHubDrafts.Set("w-r5|new-issue|assignees", "");
                GitHubDrafts.Set("w-r3|new-issue|title", ""); GitHubDrafts.Set("w-r3|new-issue|body", "");
                GitHubDrafts.Set("w-r4|new-issue|title", "");
            }
        }
        finally { Ui.Apply(original); }
    }

    private static Control Wrap(Control control, int column)
    {
        Grid.SetColumn(control, column);
        return control;
    }

    private static void Save(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        var path = CheckRoot.Artifact("github-new-issue", name + ".png");
        frame?.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }
}