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
    private static readonly ForgeItem NewItem = new(12, "Fix it", "open", false, "me", [], 0, "2026-11-05T10:00:00Z", "2026-11-05T10:00:00Z", null, "https://github.com/o/r/issues/12", "none", "none");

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
        static ForgeItem Row(int number) => new(number, "Title " + number, "open", false, "ann", [], 0, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/issues/" + number, "none", "none");
        // The button shows on the issue list only where creating can work; otherwise a plain note says why.
        var issues = new ForgeListTab(null!, GitHubUI.Site, "w-gate", ForgeListTab.Issues);
        issues.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Require(Named(issues, "ForgeNewIssue") is Button { IsVisible: true } && Named(issues, "ForgeNewIssueWhy") is null, "The issue list has a New issue button");
        var pulls = new ForgeListTab(null!, GitHubUI.Site, "w-gate", ForgeListTab.Pulls);
        pulls.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Require(Named(pulls, "ForgeNewIssue") is null && Named(pulls, "ForgeNewIssueWhy") is null, "The pull request list has no New issue button");
        var off = new ForgeListTab(null!, GitHubUI.Site, "w-gate", ForgeListTab.Issues);
        off.RenderList(new(false, "r", "o/r", [], 0, 0, false) { NewIssueBlocked = "Issues are turned off for this repository." });
        Require(Named(off, "ForgeNewIssue") is null && Named(off, "ForgeNewIssueWhy") is TextBlock { Text: var why } && why!.Contains("turned off", StringComparison.Ordinal), "Where issues are off there is no button, only the reason");

        // Opening the form; the draft survives a new tab object (a switch of tabs) and the form stays open.
        var quiet = DispatchProxy.Create<IPluginUIContext, GitHubFakeContext>();
        var tab = new ForgeListTab(quiet, GitHubUI.Site, "w-form", ForgeListTab.Issues);
        tab.RenderList(new(false, "r", "o/r", [Row(1)], 1, 0, false));
        Click(tab, "ForgeNewIssue");
        Require(Named(tab, "ForgeNewIssue") is ForgeNewIssue && Named(tab, "ForgeIssueTitle") is TextBox, "New issue opens the form in the same tab");
        var create = (Button)Named(tab, "ForgeIssueCreate")!;
        Require(!create.IsEnabled, "Create is disabled without a title");
        var title = (TextBox)Named(tab, "ForgeIssueTitle")!;
        title.Text = "   "; Require(!create.IsEnabled, "A blank title does not enable Create");
        title.Text = "Crash on save"; Require(create.IsEnabled, "A title enables Create");
        ((TextBox)Named(tab, "ForgeIssueBody")!).Text = "Steps to reproduce";
        Require(Named(tab, "ForgeWriteTab") is not null && Named(tab, "ForgePreviewTab") is not null, "The description has Write and Preview");
        var again = new ForgeListTab(quiet, GitHubUI.Site, "w-form", ForgeListTab.Issues);
        Require(Named(again, "ForgeNewIssue") is ForgeNewIssue && ((TextBox)Named(again, "ForgeIssueTitle")!).Text == "Crash on save" && ((TextBox)Named(again, "ForgeIssueBody")!).Text == "Steps to reproduce", "A tab shown again keeps the form open with its draft");
        Click(again, "ForgeIssueCancel");
        Require(ForgeDrafts.Get(GitHubUI.Site.Key("w-form") + "|new-issue|title") == "Crash on save" && !ForgeNewIssue.IsOpen(GitHubUI.Site.Key("w-form")), "Cancel leaves the form and keeps the draft");
        ForgeDrafts.Set(GitHubUI.Site.Key("w-form") + "|new-issue|title", ""); ForgeDrafts.Set(GitHubUI.Site.Key("w-form") + "|new-issue|body", "");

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
        TaskCompletionSource<ForgeCreateIssueResult>? gate = null;
        CancellationToken seen = default;
        ForgeItem? made = null;
        var left = 0;
        var answers = 0;
        var form = new ForgeNewIssue("w-send", null, (draft, ct) => { calls.Add((draft.Title, draft.Body)); seen = ct; gate = new(TaskCreationOptions.RunContinuationsAsynchronously); ct.Register(() => gate.TrySetCanceled(ct)); return gate.Task; }, result => { made = result.Item; answers++; }, () => left++);
        var title = (TextBox)Named(form, "ForgeIssueTitle")!;
        var body = (TextBox)Named(form, "ForgeIssueBody")!;
        var submit = (Button)Named(form, "ForgeIssueCreate")!;
        var progress = (ProgressBar)Named(form, "ForgeIssueProgress")!;
        title.Text = "  Crash on save "; body.Text = "Steps";
        Click(form, "ForgeIssueCreate"); Click(form, "ForgeIssueCreate");
        Require(calls.Count == 1 && calls[0] == ("Crash on save", "Steps"), "Two clicks on Create send one request with the trimmed title: " + calls.Count);
        Require(!submit.IsEnabled && progress.IsVisible && !title.IsEnabled && ForgeNewIssue.Sending("w-send"), "While sending, Create is off, the draft is locked and progress shows");
        var twinAnswers = 0;
        var twin = new ForgeNewIssue("w-send", null, (_, _) => throw new InvalidOperationException("second send"), _ => twinAnswers++, () => { });
        Click(twin, "ForgeIssueCreate");
        Require(Named(twin, "ForgeIssueProgress") is ProgressBar { IsVisible: true } && !((Button)Named(twin, "ForgeIssueCreate")!).IsEnabled && calls.Count == 1, "A form made while a send runs shows it as busy and cannot send a second one");
        // A failure keeps the draft and shows GitHub's reason; Create works again.
        gate!.SetResult(new(false, "gh: Validation Failed (HTTP 422)"));
        Settle(() => submit.IsEnabled, "the failed send");
        var status = form.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == "gh: Validation Failed (HTTP 422)");
        Require(title.Text == "  Crash on save " && body.Text == "Steps" && made is null && !progress.IsVisible && ReferenceEquals(status.Foreground, Ui.Danger), "A failure keeps the draft and shows GitHub's reason");
        Require(ForgeDrafts.Get("w-send|new-issue|title").Length > 0, "The failed send keeps the saved draft");
        Require(twin.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "gh: Validation Failed (HTTP 422)") && ((Button)Named(twin, "ForgeIssueCreate")!).IsEnabled, "The second form hears the same answer");
        // Cancel while sending cancels the request, says the issue may exist, and keeps the draft.
        Click(form, "ForgeIssueCreate");
        Require(calls.Count == 2, "Create after a failure sends again");
        Click(form, "ForgeIssueCancel");
        Require(seen.IsCancellationRequested && left == 0, "Cancel during a send cancels the request and does not leave the form");
        Settle(() => submit.IsEnabled, "the canceled send");
        Require(form.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("may already exist", StringComparison.Ordinal) == true) && title.Text!.Length > 0, "A canceled send says the issue may exist and keeps the draft");
        // Success clears the draft and hands over the new issue once.
        Click(form, "ForgeIssueCreate");
        var lateAnswers = 0;
        _ = new ForgeNewIssue("w-send", null, (_, _) => throw new InvalidOperationException("third send"), _ => lateAnswers++, () => { });
        gate!.SetResult(new(true, null, NewItem));
        Settle(() => made is not null, "the created issue");
        Require(answers == 1 && lateAnswers == 1 && twinAnswers == 0, "Every form that was showing a send hears its success once");
        Require(made!.Number == 12 && (title.Text ?? "") == "" && ForgeDrafts.Get("w-send|new-issue|title") == "" && ForgeDrafts.Get("w-send|new-issue|body") == "" && !ForgeNewIssue.IsOpen("w-send") && !ForgeNewIssue.Sending("w-send"), "Success clears the draft and the form's open flag");
        // Cancel when idle leaves the form.
        Click(form, "ForgeIssueCancel");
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
        var sent = new List<ForgeNewIssue.Draft>();
        TaskCompletionSource<ForgeCreateIssueResult>? gate = null;
        var made = 0;
        ForgeNewIssue Make(Func<CancellationToken, Task<ForgeAssignees>>? people = null) =>
            new("w-pick", null, (draft, _) => { sent.Add(draft); gate = new(TaskCreationOptions.RunContinuationsAsynchronously); return gate.Task; }, _ => made++, () => { },
                people ?? (_ => Task.FromResult(new ForgeAssignees([new("ann", ""), new("bob", "")]))));
        ForgeLabel[] labels = [new("bug", "d73a4a"), new("help wanted", "008672")];
        var form = Make();
        Require(Named(form, "ForgeIssueExtras") is { IsVisible: false }, "Labels and assignees are hidden until the account is known to have push access");
        form.SetChoices(labels, false);
        Require(Named(form, "ForgeIssueExtras") is { IsVisible: false }, "They stay hidden without push access");
        ((TextBox)Named(form, "ForgeIssueTitle")!).Text = "Crash";
        form.SetChoices(labels, true);
        Require(Named(form, "ForgeIssueExtras") is { IsVisible: true } && form.LabelList.Items.Count == 2 && form.PeopleList.Items.Count == 2, "With push access the form offers the repository's labels and the assignable people");
        Tick(form.LabelList, "bug"); Tick(form.LabelList, "help wanted"); Tick(form.PeopleList, "bob");
        Require(Named(form, "ForgeIssueChosen") is WrapPanel { Children.Count: 3 }, "What is chosen is shown as chips");
        Require(ForgeDrafts.Get("w-pick|new-issue|labels").Split('\n').Order().SequenceEqual(["bug", "help wanted"]) && ForgeDrafts.Get("w-pick|new-issue|assignees") == "bob", "The choices are part of the draft");
        form.LabelList.SelectedItems!.Remove(form.LabelList.Items.OfType<ListBoxItem>().First(i => (string?)i.Tag == "help wanted"));
        Require(Named(form, "ForgeIssueChosen") is WrapPanel { Children.Count: 2 } && ForgeDrafts.Get("w-pick|new-issue|labels") == "bug", "Unticking a row takes it off the chips and the draft");
        Require(sent.Count == 0, "Choosing sends nothing");

        // A form made later (a tab shown again) has the same choices, ticked, and Cancel keeps them.
        var again = Make();
        again.SetChoices(labels, true);
        Require(Named(again, "ForgeIssueChosen") is WrapPanel { Children.Count: 2 } && again.LabelList.SelectedItems!.Count == 1 && again.PeopleList.SelectedItems!.Count == 1, "A form shown again keeps the choices, chosen and ticked");
        Click(again, "ForgeIssueCancel");
        Require(ForgeDrafts.Get("w-pick|new-issue|labels") == "bug" && ForgeDrafts.Get("w-pick|new-issue|assignees") == "bob", "Cancel keeps the choices");

        // Create sends them as lists; a failure keeps them; success clears them.
        Click(again, "ForgeIssueCreate");
        Require(sent.Count == 1 && sent[0].Labels.SequenceEqual(["bug"]) && sent[0].Assignees.SequenceEqual(["bob"]), "Create sends the title, the description and the choices");
        gate!.SetResult(new(false, "gh: Validation Failed (HTTP 422)"));
        Settle(() => ((Button)Named(again, "ForgeIssueCreate")!).IsEnabled, "the failed send");
        Require(ForgeDrafts.Get("w-pick|new-issue|labels") == "bug" && Named(again, "ForgeIssueChosen") is WrapPanel { Children.Count: 2 }, "A failure keeps the choices");
        Click(again, "ForgeIssueCreate");
        gate!.SetResult(new(true, null, NewItem));
        Settle(() => made == 1, "the created issue");
        Require(ForgeDrafts.Get("w-pick|new-issue|labels") == "" && ForgeDrafts.Get("w-pick|new-issue|assignees") == "" && Named(again, "ForgeIssueChosen") is WrapPanel { Children.Count: 0 } && again.LabelList.SelectedItems!.Count == 0, "Success clears the choices");

        // Not allowed: whatever the draft holds is not sent.
        ForgeDrafts.Set("w-pick|new-issue|labels", "bug");
        var plain = Make();
        plain.SetChoices(labels, false);
        ((TextBox)Named(plain, "ForgeIssueTitle")!).Text = "Crash";
        Click(plain, "ForgeIssueCreate");
        Require(sent.Count == 3 && sent[2].Labels.Count == 0 && sent[2].Assignees.Count == 0, "Without push access no label or assignee is sent");
        gate!.SetResult(new(false, "stop"));
        Settle(() => !ForgeNewIssue.Sending("w-pick"), "the last send");
        ForgeDrafts.Set("w-pick|new-issue|labels", ""); ForgeDrafts.Set("w-pick|new-issue|title", "");
    }

    /// <summary>A made issue opens in the tab, the list shows it until GitHub's search has it, and a poll never replaces the open form.</summary>
    private static void CreatedIssueReachesTheTab()
    {
        var context = DispatchProxy.Create<IPluginUIContext, GitHubFakeContext>();
        var fake = (GitHubFakeContext)(object)context;
        fake.Detail = new(false, "rev1", "o/r", ForgeListTab.Issues, 12, "Fix it", "open", false, "me", "2026-11-05T10:00:00Z", "https://github.com/o/r/issues/12", "Body", [], [], null, [], false, null);
        var tab = new ForgeListTab(context, GitHubUI.Site, "w-open", ForgeListTab.Issues);
        tab.IssueCreated(new(true, null, NewItem));
        Settle(() => Named(tab, "ForgeConversation") is not null, "the new issue to open");
        Require(Volatile.Read(ref fake.Requests) == 1, "Making an issue opens it with one request");
        // What GitHub did not apply is said on the new issue.
        var noted = new ForgeListTab(context, GitHubUI.Site, "w-note", ForgeListTab.Issues);
        noted.IssueCreated(new(true, null, NewItem) { Note = "Not applied: label bug. GitHub dropped them. Set them on GitHub." });
        Settle(() => Named(noted, "ForgeConversation") is not null, "the noted issue to open");
        Require(Named(noted, "ForgeCreatedNote") is TextBlock { Text: var noteText } && noteText!.StartsWith("Not applied: label bug", StringComparison.Ordinal), "A choice GitHub dropped is named on the new issue");
        var stale = new ForgeList(false, "r1", "o/r", [new(3, "Old", "open", false, "ann", [], 0, "2026-11-01T10:00:00Z", "2026-11-01T10:00:00Z", null, "https://github.com/o/r/issues/3", "none", "none")], 1, 0, false);
        var merged = tab.WithCreated(stale);
        Require(merged.Items.Select(i => i.Number).SequenceEqual([12, 3]) && merged.Open == 2, "A list that search has not caught up with shows the new issue first");
        var caught = tab.WithCreated(stale with { Items = [NewItem, .. stale.Items] });
        Require(caught.Items.Count == 2 && tab.WithCreated(stale).Items.Count == 1, "Once the list has the issue it is not added again or later");

        // GitHub made the issue but the answer could not be read: no item, back to a live list; nothing says it failed.
        ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-garbled"), true);
        var garbled = new ForgeListTab(context, GitHubUI.Site, "w-garbled", ForgeListTab.Issues);
        ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-garbled"), false);
        var lists = Volatile.Read(ref fake.Lists);
        var details = Volatile.Read(ref fake.Requests);
        garbled.IssueCreated(new(true, "The issue was created, but GitHub's answer could not be read."));
        Settle(() => Volatile.Read(ref fake.Lists) > lists, "the live list after an unreadable answer");
        Require(Volatile.Read(ref fake.Requests) == details, "An issue made with an unreadable answer goes back to a live list, not to a conversation");

        // An open form is not replaced by the refresh that runs when the tab is shown.
        ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-poll"), true);
        var form = new ForgeListTab(context, GitHubUI.Site, "w-poll", ForgeListTab.Issues);
        // Showing the tab asks GitHub once, for the labels and the account's rights the form needs; it never reloads the list or an issue, and the form stays.
        var requests = Volatile.Read(ref fake.Requests);
        var listsBefore = Volatile.Read(ref fake.Lists);
        var window = Show(form);
        Settle(() => Volatile.Read(ref fake.Lists) > listsBefore, "the form's one request for labels");
        Frame(window);
        Require(Named(form, "ForgeNewIssue") is ForgeNewIssue && Volatile.Read(ref fake.Requests) == requests && Volatile.Read(ref fake.Lists) == listsBefore + 1, "Showing a tab with an open form keeps the form and asks GitHub only for the form's choices");
        window.Close();
        ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-poll"), false);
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
                var open = new ForgeListTab(null!, GitHubUI.Site, "w-r1", ForgeListTab.Issues);
                open.RenderList(new(false, "r", "o/r", [new(1, "Crash on save", "open", false, "ann", [new("bug", "d73a4a")], 2, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/issues/1", "none", "none")], 1, 0, false));
                var off = new ForgeListTab(null!, GitHubUI.Site, "w-r2", ForgeListTab.Issues);
                off.RenderList(new(false, "r", "o/r", [], 0, 0, false) { NewIssueBlocked = "Issues are turned off for this repository. Turn them on in the repository settings on GitHub." });
                ForgeDrafts.Set(GitHubUI.Site.Key("w-r3") + "|new-issue|title", "Crash on save");
                ForgeDrafts.Set(GitHubUI.Site.Key("w-r3") + "|new-issue|body", "Open a file.\n\n- Press **Save**\n- The app closes");
                ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-r3"), true);
                var formed = new ForgeListTab(null!, GitHubUI.Site, "w-r3", ForgeListTab.Issues);
                var window = Show(new Grid { ColumnDefinitions = new("*,*"), Width = 1500, Children = { Scroller(open), Wrap(Scroller(off), 1) } }, 1500, 520);
                window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                window.Background = Ui.Terminal;
                Frame(window);
                Save(window, "list-" + theme);
                window.Close();

                var failed = new ForgeNewIssue("w-r4", null, (_, _) => Task.FromResult(new ForgeCreateIssueResult(false, "gh: Validation Failed (HTTP 422)")), _ => { }, () => { });
                ((TextBox)Named(failed, "ForgeIssueTitle")!).Text = "Crash on save";
                Click(failed, "ForgeIssueCreate");
                Settle(() => !ForgeNewIssue.Sending("w-r4"), "the failed send");
                var second = Show(new Grid { ColumnDefinitions = new("*,*"), Width = 1500, Children = { Scroller(formed), Wrap(failed, 1) } }, 1500, 640);
                second.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                second.Background = Ui.Terminal;
                Frame(second);
                Save(second, "form-" + theme);
                second.Close();
                ForgeNewIssue.SetOpen(GitHubUI.Site.Key("w-r3"), false);
                var picks = new ForgeNewIssue("w-r5", null, (_, _) => Task.FromResult(new ForgeCreateIssueResult(false, "stop")), _ => { }, () => { }, _ => Task.FromResult(new ForgeAssignees([new("ann", ""), new("bob", "")])));
                ((TextBox)Named(picks, "ForgeIssueTitle")!).Text = "Crash on save";
                picks.SetChoices([new("bug", "d73a4a"), new("help wanted", "008672"), new("good first issue", "7057ff")], true);
                Tick(picks.LabelList, "bug"); Tick(picks.LabelList, "good first issue"); Tick(picks.PeopleList, "bob");
                var third = Show(picks, 900, 640);
                third.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                third.Background = Ui.Terminal;
                Frame(third);
                Save(third, "choices-" + theme);
                third.Close();
                ForgeDrafts.Set("w-r5|new-issue|title", ""); ForgeDrafts.Set("w-r5|new-issue|labels", ""); ForgeDrafts.Set("w-r5|new-issue|assignees", "");
                ForgeDrafts.Set(GitHubUI.Site.Key("w-r3") + "|new-issue|title", ""); ForgeDrafts.Set(GitHubUI.Site.Key("w-r3") + "|new-issue|body", "");
                ForgeDrafts.Set("w-r4|new-issue|title", "");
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