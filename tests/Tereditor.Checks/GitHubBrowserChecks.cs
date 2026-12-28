using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.Host;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>The GitHub issue and pull request browser against canned gh output; nothing reaches a network.</summary>
internal static partial class GitHubBrowserChecks
{
    private const string Repo = """{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":true}""";

    private const string RepoIssuesOff = """{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":false,"hasIssuesEnabled":false,"isArchived":false}""";
    private const string RepoArchived = """{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":true}""";
    private const string RepoWrite = """{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":false,"viewerPermission":"WRITE"}""";
    private const string RepoRead = """{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":false,"viewerPermission":"READ"}""";

    /// <summary>What GitHub answers to a new issue: the labels and assignees that were sent in <paramref name="args"/>, unless it drops them.</summary>
    private static string CreatedWith(IReadOnlyList<string> args, bool drop)
    {
        string[] Sent(string key) => [.. args.Where(a => a.StartsWith(key + "[]=", StringComparison.Ordinal)).Select(a => a[(key.Length + 3)..])];
        var labels = drop ? [] : Sent("labels");
        var people = drop ? [] : Sent("assignees");
        return CreatedIssue[..^1] + ",\"labels\":[" + string.Join(',', labels.Select(l => "{\"name\":\"" + l + "\",\"color\":\"d73a4a\"}")) + "],\"assignees\":["
            + string.Join(',', people.Select(a => "{\"login\":\"" + a + "\",\"avatar_url\":\"https://avatars.githubusercontent.com/u/2?s=48\"}")) + "]}";
    }

    private const string CreatedIssue = """{"number":12,"title":"Fix it","state":"open","html_url":"https://github.com/o/r/issues/12","created_at":"2026-11-05T10:00:00Z","updated_at":"2026-11-05T10:00:00Z","user":{"login":"me","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"}}""";

    private const string Item = """
        {"__typename":"PullRequest","number":7,"title":"Add b","state":"MERGED","url":"https://github.com/o/r/pull/7","createdAt":"2026-11-01T10:00:00Z","updatedAt":"2026-11-02T10:00:00Z","closedAt":"2026-11-02T10:00:00Z",
         "author":{"login":"ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48","name":"Ann Lee"},"labels":{"nodes":[{"name":"bug","color":"d73a4a"}]},"comments":{"totalCount":3},"isDraft":false,"reviewDecision":"APPROVED",
         "commits":{"nodes":[{"commit":{"statusCheckRollup":{"state":"SUCCESS"}}}]}}
        """;

    private static string ListJson(string extra = "") => """{"data":{"list":{"pageInfo":{"hasNextPage":true},"nodes":[""" + Item + extra + """]},"open":{"issueCount":4},"closed":{"issueCount":9}}}""";

    private static string DetailJson(bool more, string comment) => DetailTemplate.Replace("@MORE@", more ? "true" : "false").Replace("@COMMENT@", comment);

    private const string DetailTemplate = """
        {"data":{"viewer":{"login":"me","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"repository":{"issueOrPullRequest":{"__typename":"PullRequest","number":7,"title":"Add b","state":"OPEN","url":"https://github.com/o/r/pull/7","createdAt":"2026-11-01T10:00:00Z",
         "author":{"login":"ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"labels":{"nodes":[]},"comments":{"totalCount":1},"body":"Body text","assignees":{"nodes":[{"login":"bob"}]},"milestone":null,
         "baseRefName":"main","headRefName":"feature","additions":5,"deletions":2,"changedFiles":1,"mergeStateStatus":"BLOCKED","isDraft":true,"reviewDecision":"REVIEW_REQUIRED",
         "commits":{"nodes":[{"commit":{"statusCheckRollup":{"state":"FAILURE","contexts":{"nodes":[{"__typename":"CheckRun","name":"build","conclusion":"FAILURE","status":"COMPLETED"},{"__typename":"StatusContext","context":"ci","state":"SUCCESS"}]}}}}]},
         "timelineItems":{"pageInfo":{"hasNextPage":@MORE@,"endCursor":"c1"},"nodes":[
         {"__typename":"PullRequestCommit","commit":{"oid":"abcdef123456","messageHeadline":"Add b","authoredDate":"2026-11-01T10:01:00Z","author":{"name":"Ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48","user":{"login":"ann"}}}},
         {"__typename":"IssueComment","author":{"login":"bob","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"createdAt":"2026-11-01T11:00:00Z","body":"@COMMENT@","authorAssociation":"MEMBER"},
         {"__typename":"PullRequestReview","author":{"login":"bob","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"createdAt":"2026-11-01T12:00:00Z","state":"CHANGES_REQUESTED","body":"Fix","comments":{"nodes":[{"path":"b.txt","body":"Rename"}]}},
         {"__typename":"LabeledEvent","actor":{"login":"ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"createdAt":"2026-11-01T13:00:00Z","label":{"name":"bug","color":"d73a4a"}},
         {"__typename":"ReferencedEvent","actor":{"login":"ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"createdAt":"2026-11-01T13:30:00Z","isCrossRepository":true,"commitRepository":{"nameWithOwner":"o/other"},"commit":{"oid":"5d1e2f3aa0000000000000000000000000000000","signature":{"state":"VALID"},"abbreviatedOid":"5d1e2f3","messageHeadline":"Fix the thing","messageBody":"Longer text\n\nmore","url":"https://github.com/o/other/commit/5d1e2f3aa"}},
         {"__typename":"ConnectedEvent","actor":{"login":"ann"},"createdAt":"2026-11-01T13:31:00Z","subject":{"number":9,"title":"Linked"}},
         {"__typename":"MarkedAsDuplicateEvent","actor":{"login":"ann"},"createdAt":"2026-11-01T13:32:00Z","canonical":{"number":3,"title":"Original"}},
         {"__typename":"LockedEvent","actor":{"login":"ann"},"createdAt":"2026-11-01T13:33:00Z","lockReason":"TOO_HEATED"},
         {"__typename":"TransferredEvent","actor":{"login":"ann"},"createdAt":"2026-11-01T13:34:00Z","fromRepository":{"nameWithOwner":"o/old"}},
         {"__typename":"SomethingNew","createdAt":"2026-11-01T14:00:00Z"}]}}}}}
        """;

    private static readonly string JobLog = string.Join('\n',
        "2026-11-01T10:00:00.1234567Z ##[group]Run build",
        "2026-11-01T10:00:01.0000000Z \x1b[36;1mmake\x1b[0m",
        "2026-11-01T10:00:02.0000000Z ##[error]Process completed with exit code 2.",
        "2026-11-01T10:00:02.5000000Z ##[endgroup]",
        "2026-11-01T10:00:03.0000000Z Post job cleanup.");

    private static Control? Named(Control root, string name) => root.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Headless: every icon the GitHub screens name resolves, and the pane, list rows, conversation and generic views build with fake data.</summary>
    public static void RunUi()
    {
        var names = typeof(ForgeIcons).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Require(names.Count > 10, "The GitHub icon list is not empty");
        foreach (var name in names)
            try { Ui.Icon(name); }
            catch (Exception error) { throw new InvalidOperationException($"The GitHub icon '{name}' does not resolve: {error.Message}"); }

        var pane = new ForgePaneContent(null!, GitHubUI.Site, "w");
        Require(pane.Children.Count == 9, "The GitHub pane builds its nine buttons");

        static ForgeItem Item(int number, string state, bool draft) => new(number, "Title " + number, state, draft, "ann", [new("bug", "d73a4a")], 2, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/pull/" + number, "passing", "APPROVED");
        foreach (var kind in new[] { ForgeListTab.Issues, ForgeListTab.Pulls })
        {
            var tab = new ForgeListTab(null!, GitHubUI.Site, "w", kind);
            tab.RenderList(new(false, "r", "o/r", [Item(1, "open", false), Item(2, "open", true), Item(3, "closed", false), Item(4, "merged", false)], 2, 2, true) { RepoLabels = [new("bug", "d73a4a")] });
            Require(Named(tab, "ForgeRows") is Panel { Children.Count: 5 }, "The " + kind + " list builds a row per item");
            Require(Named(tab, "ForgeRows")!.Parent is Border { ClipToBounds: true, CornerRadius.TopLeft: 5.5 }, "The " + kind + " list's rows are clipped to the frame's inner corners");
        }

        string[] eventKinds = ["comment", "review", "commit", "commit-ref", "demilestoned", "connected", "disconnected", "duplicate", "locked", "unlocked", "pinned", "unpinned", "transferred", "labeled", "unlabeled", "closed", "reopened", "merged", "assigned", "unassigned", "renamed", "milestoned", "referenced", "review-requested", "ready", "draft", "force-pushed", "branch-deleted", "SomethingNew"];
        var timeline = eventKinds.Select(k => new ForgeEvent(k, "bob", "2026-11-01T11:00:00Z", "Text", "abc", "d73a4a", [new("b.txt", "Rename")])).ToList();
        foreach (var kind in new[] { ForgeListTab.Issues, ForgeListTab.Pulls })
        {
            var tab = new ForgeListTab(null!, GitHubUI.Site, "w", kind);
            var pull = kind == ForgeListTab.Pulls ? new ForgeChangeFacts("main", "feature", 5, 2, 1, "APPROVED", "BLOCKED", "failing", [new("build", "failing"), new("ci", "passing"), new("lint", "pending")]) : null;
            tab.RenderDetail(new(false, "r", "o/r", kind, 7, "Add b", "open", true, "ann", "2026-11-01T10:00:00Z", "https://github.com/o/r/pull/7", "Body", [new("bug", "d73a4a")], ["bob"], "M1", timeline, true, pull));
            Require(Named(tab, "ForgeConversation") is Panel, "The " + kind + " conversation builds every timeline kind");
        }

        string[] states = ["success", "failure", "cancelled", "skipped", "running", "queued", "closed", "answered", "open", "none"];
        var rows = states.Select(s => new ForgeRow("9", "Row " + s, s, "meta", [new("chip", "238636")], "right", "https://github.com/o/r/actions/runs/9", "2026-11-01T10:00:00Z")).ToList();
        foreach (var kind in new[] { "runs", "discussions", "releases", "deployments", "packages" })
        {
            var tab = new ForgeViewTab(null!, GitHubUI.Site, "w", kind);
            tab.Render(new(false, "r", "Title", "Sub", "none", rows, [new("Card", "ann", "2026-11-01T10:00:00Z", "note", "## Notes")], [new("branch", "Branch", ["main"], "")], true, "https://github.com/o/r"));
            Require(Named(tab, "ForgeView") is Panel, "The " + kind + " view builds a row for every state");
        }
        foreach (var state in states)
        {
            var tab = new ForgeViewTab(null!, GitHubUI.Site, "w", "run:9");
            tab.Render(new(false, "r", "Run", "Sub", state, rows, [], [], false));
        }
        CommitReferenceRows();
        Console.WriteLine("PASS GitHub pane, rows, conversation and views render with every icon resolved");
        LinkHoverAndAvatars();
        AvatarCircles();
        AvatarPlaces();
        PlaceholdersAreCentred();
        ComposerPadding();
        ReactivatedTabKeepsItsView();
        OpenInBrowserLinks();
        SelectableTitles();
        NewIssueUi();
        GitHubActionsChecks.Run();
    }

    /// <summary>Every detail header's title can be selected and copied (drag, Ctrl/Cmd+C, Copy in the right-click menu) and looks as before.</summary>
    private static void SelectableTitles()
    {
        static SelectableTextBlock Title(Control tab, string name)
        {
            var found = Named(tab, name);
            Require(found is SelectableTextBlock, $"{name} is selectable text, got {found?.GetType().Name ?? "nothing"}");
            return (SelectableTextBlock)found!;
        }
        var timeline = new List<ForgeEvent>();
        foreach (var kind in new[] { ForgeListTab.Issues, ForgeListTab.Pulls })
        {
            var tab = new ForgeListTab(null!, GitHubUI.Site, "w", kind);
            tab.RenderDetail(new(false, "r", "o/r", kind, 71, "Bump the thing", "open", false, "ann", "2026-11-01T10:00:00Z", "https://github.com/o/r/pull/71", "Body", [], [], null, timeline, false, null));
            var page = Scroller(tab);
            var window = Show(page);
            var title = Title(page, "ForgeDetailTitle");
            Require(title is { FontSize: 24, FontWeight: FontWeight.SemiBold, TextWrapping: TextWrapping.Wrap } && title.Text == "Bump the thing #71", "The " + kind + " title keeps its size, weight and text");
            title.SelectAll();
            Require(title.SelectedText == "Bump the thing #71" && title.CanCopy, "The " + kind + " title can be selected and copied");
            // The right-click menu: opened the way a right click opens it, it holds a Copy item that is on while text is selected.
            title.SelectAll();
            var flyout = (MenuFlyout)title.ContextFlyout!;
            flyout.ShowAt(title); Frame(window);
            var copy = flyout.Items.OfType<MenuItem>().FirstOrDefault(item => item.Header as string == "Copy");
            Require(copy is not null && copy.IsEnabled && copy.Command?.CanExecute(null) != false, $"The {kind} title's right-click menu has Copy, on while text is selected");
            flyout.Hide(); Frame(window);
            // Ctrl+C copies the selection through the window's clipboard.
            title.Focus(); title.SelectAll(); Frame(window);
            window.KeyPress(Avalonia.Input.Key.C, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.C, "c"); Frame(window);
            var clip = window.Clipboard!.TryGetTextAsync();
            Settle(() => clip.IsCompleted, "the clipboard");
            var copied = clip.Result;
            Require(copied == "Bump the thing #71", $"Ctrl+C copies the {kind} title, got '{copied}'");
            window.Close();
        }
        SelectableTitleLooksTheSame();
        var discussion = new ForgeViewTab(null!, GitHubUI.Site, "w", "discussion:4");
        discussion.Render(new(false, "r", "How do I?", "Sub", "open", [], [new("Question", "bob", "2026-11-01T10:00:00Z", "asked", "Body")], [], false, "https://github.com/o/r/"));
        Title(discussion, "ForgeViewTitle");
        Title(discussion, "ForgeCardHeading");
        Title(new ForgeRunTab(null, GitHubUI.Site, "w", "run:9"), "ForgeRunTitle");
        Title(new ForgeRunsTab(null, GitHubUI.Site, "w", (_, _) => Task.FromResult(new ForgeView(false, "r", "T", "S", "none", [], [], [], false))), "ForgeRunsTitle");
        Console.WriteLine("PASS every GitHub detail header's title can be selected and copied");
    }

    /// <summary>Creating an issue through the host, with the fake gh: the exact gh call, refusals before any call, GitHub's reason, an unknown outcome and the New issue gate on the list.</summary>
    private static async Task CreateIssueHost(GitHubBrowser browser, List<string> calls, Action<bool> fails, Action<bool> slow, Action<bool> garbled, Action<bool> drop)
    {
        int Posts() => calls.Count(call => call.StartsWith("api -X POST repos/o/r/issues ", StringComparison.Ordinal));
        var made = await browser.CreateIssueAsync("/w", new("w", "  Fix it  ", "Steps\n"), default);
        Require(made is { Ok: true, Item: { Number: 12, Title: "Fix it", State: "open", Author: "me", Url: "https://github.com/o/r/issues/12" } } && made.Item.AuthorPerson?.Login == "me", "An issue is made through gh api and comes back as a list row");
        Require(calls.Last() == "api -X POST repos/o/r/issues -f title=Fix it -f body=Steps", "The call sends the trimmed title and the description as raw fields, never magic ones: " + calls.Last());
        var before = Posts();
        var noTitle = await browser.CreateIssueAsync("/w", new("w", "   ", "Body"), default);
        Require(!noTitle.Ok && noTitle.Problem == "Write a title first." && Posts() == before, "An empty title is refused before any call");
        var only = await browser.CreateIssueAsync("/w", new("w", "Only a title", ""), default);
        Require(only.Ok && calls.Last().EndsWith("-f body=", StringComparison.Ordinal), "A description may be empty");
        before = Posts();
        var off = await browser.ListAsync("/off", new("w", "issues", "is:open"), default);
        Require(off.NewIssueBlocked is { } offWhy && offWhy.Contains("turned off", StringComparison.Ordinal), "A repository with issues off says so on the issue list: " + off.NewIssueBlocked);
        var archived = await browser.ListAsync("/archived", new("w", "issues", "is:open"), default);
        Require(archived.NewIssueBlocked is { } archivedWhy && archivedWhy.Contains("archived", StringComparison.Ordinal), "An archived repository says so on the issue list: " + archived.NewIssueBlocked);
        Require((await browser.ListAsync("/off", new("w", "changes", "is:open"), default)).NewIssueBlocked is null, "The pull request list has no new issue note");
        Require((await browser.ListAsync("/w", new("w", "issues", "is:open"), default)).NewIssueBlocked is null, "A repository that can take issues, or a gh that does not say, shows the button");
        var refused = await browser.CreateIssueAsync("/off", new("w", "Fix it", ""), default);
        Require(!refused.Ok && refused.Problem!.Contains("turned off", StringComparison.Ordinal) && Posts() == before, "Creating where issues are off is refused before any call");
        fails(true);
        var rejected = await browser.CreateIssueAsync("/w", new("w", "Fix it", "Body"), default);
        Require(!rejected.Ok && rejected.Item is null && rejected.Problem == "gh: Validation Failed (HTTP 422)", "GitHub's reason comes back: " + rejected.Problem);
        fails(false);
        slow(true);
        var late = await browser.CreateIssueAsync("/w", new("w", "Fix it", "Body"), default);
        Require(!late.Ok && late.Problem!.Contains("may have been created", StringComparison.Ordinal), "A timeout says the issue may exist");
        slow(false);
        garbled(true);
        var unreadable = await browser.CreateIssueAsync("/w", new("w", "Fix it", "Body"), default);
        Require(unreadable is { Ok: true, Item: null } && unreadable.Problem!.Contains("was created", StringComparison.Ordinal), "A successful gh call with an unreadable answer still says the issue was made");
        garbled(false);

        // Labels and assignees: GitHub drops them without a word unless the account has push access.
        Require((await browser.ListAsync("/push", new("w", "issues", "is:open"), default)).NewIssueExtras, "An account with write access is offered labels and assignees");
        Require(!(await browser.ListAsync("/read", new("w", "issues", "is:open"), default)).NewIssueExtras && !(await browser.ListAsync("/w", new("w", "issues", "is:open"), default)).NewIssueExtras && !(await browser.ListAsync("/push", new("w", "changes", "is:open"), default)).NewIssueExtras,
            "Read access, an unknown right and the pull request list are not offered labels or assignees");
        var chosen = await browser.CreateIssueAsync("/push", new("w", "Fix it", "Body", ["bug", " bug ", "help wanted"], ["ann"]), default);
        Require(calls.Last() == "api -X POST repos/o/r/issues -f title=Fix it -f body=Body -f labels[]=bug -f labels[]=help wanted -f assignees[]=ann", "Labels and assignees go as raw array fields, once each: " + calls.Last());
        Require(chosen is { Ok: true, Note: null } && chosen.Item!.Labels.Select(l => l.Name).SequenceEqual(["bug", "help wanted"]), "A made issue carries what GitHub applied");
        var plain = await browser.CreateIssueAsync("/push", new("w", "Fix it", "Body", ["bug"], ["ann"]), default);
        Require(plain is { Ok: true, Note: null } && plain.Item!.Labels.Select(l => l.Name).SequenceEqual(["bug"]) && plain.Item.Assignees.Select(a => a.Login).SequenceEqual(["ann"]), "Applied labels and assignees come back on the row with no note");
        drop(true);
        var dropped = await browser.CreateIssueAsync("/push", new("w", "Fix it", "Body", ["bug"], ["ann", "bob"]), default);
        Require(dropped is { Ok: true } && dropped.Note == "Not applied: label bug and assignees ann, bob. GitHub dropped them. Set them on GitHub.", "Choices GitHub dropped are named on the new issue: " + dropped.Note);
        drop(false);
        var posts = Posts();
        var blind = await browser.CreateIssueAsync("/read", new("w", "Fix it", "Body", ["bug"], ["ann"]), default);
        Require(blind.Ok && Posts() == posts + 1 && !calls.Last().Contains("labels[]", StringComparison.Ordinal) && !calls.Last().Contains("assignees[]", StringComparison.Ordinal)
            && blind.Note == "Not applied: label bug and assignee ann. Your account needs write access to set them. Set them on GitHub.", "Without push access nothing is sent and the issue says so: " + blind.Note);
        var people = await browser.AssigneesAsync("/w", new("w"), default);
        Require(people.Problem is null && people.People.Select(p => p.Login).SequenceEqual(["ann", "bob"]) && calls.Last() == "api repos/o/r/assignees?per_page=100", "The people who can be assigned come from GitHub");
    }

    /// <summary>A selectable title paints exactly the pixels of the plain text it replaced, in both themes (no style that names TextBlock skips it).</summary>
    private static void SelectableTitleLooksTheSame()
    {
        static byte[] Paint(Func<TextBlock> make, string theme)
        {
            var text = make();
            text.TextWrapping = TextWrapping.Wrap; text.FontWeight = FontWeight.SemiBold;
            var window = Show(new Border { Width = 300, Padding = new Thickness(8), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Child = text }, 320, 160);
            window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
            window.Background = Ui.Terminal;
            Frame(window);
            using var frame = window.CaptureRenderedFrame();
            using var memory = new MemoryStream();
            frame!.Save(memory, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            window.Close();
            return memory.ToArray();
        }
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                const string words = "Bump the thing that is long enough to wrap onto a second line #71";
                var plain = Paint(() => Ui.Text(words, Ui.TextBrush, 24), theme);
                var selectable = Paint(() => Ui.SelectableText(words, Ui.TextBrush, 24), theme);
                Require(plain.AsSpan().SequenceEqual(selectable), $"A selectable title paints the same pixels as plain text in the {theme} theme");
            }
        }
        finally { Ui.Apply(original); }
    }

    private static Window Show(Control content, double width = 800, double height = 600)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Frame(window);
        return window;
    }

    private static void Frame(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }

    /// <summary>A tab's scroller, taken out of the tab so a window can host it without the tab's refresh timer or host connection.</summary>
    private static ForgePage Scroller(Border tab)
    {
        var freshness = (ForgeFreshness)tab.Child!;
        var page = freshness.Children.OfType<ForgePage>().Single();
        freshness.Children.Remove(page);
        tab.Child = null;
        return page;
    }

    private static void LinkHoverAndAvatars()
    {
        var people = (int count) => (IReadOnlyList<ForgePerson>)[.. Enumerable.Range(0, count).Select(i => new ForgePerson("user" + i, ""))];
        ForgeItem Make(int number, int assignees, string color) =>
            new(number, "Title " + number, "open", false, "ann", [new("l", color)], 0, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "https://github.com/o/r/issues/" + number, "none", "none") { Assignees = people(assignees) };
        var tab = new ForgeListTab(null!, GitHubUI.Site, "w", ForgeListTab.Issues);
        tab.RenderList(new(false, "r", "o/r", [Make(1, 2, "ffffff"), Make(2, 0, "000000"), Make(3, 4, "d73a4a")], 3, 0, false));
        var window = Show(Scroller(tab));

        var title = (TextBlock)Named(window, "ForgeTitle1")!;
        var row = Named(window, "ForgeRow1")!;
        Require(title.TextDecorations is null && ReferenceEquals(title.Foreground, Ui.TextBrush), "A row title is plain text color at rest");
        var inside = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseMove(new Point(0, 0)); Frame(window);
        window.MouseMove(inside); Frame(window);
        Require(title.TextDecorations is { Count: > 0 } && ReferenceEquals(title.Foreground, Ui.Accent), "Hovering a row underlines its title and turns it accent");
        Require(row is Border { Background: var fill } && ReferenceEquals(fill, Ui.Hover), "Hovering a row also fills the row");
        window.MouseMove(new Point(0, 0)); Frame(window);
        Require(title.TextDecorations is null && ReferenceEquals(title.Foreground, Ui.TextBrush), "Leaving the row restores the title");

        Require(Named(window, "ForgeRow1")!.GetLogicalDescendants().OfType<Panel>().FirstOrDefault(p => p.Name == "ForgeAssignees") is { Children.Count: 2 }, "Two assignees show two avatars");
        Require(Named(window, "ForgeRow2")!.GetLogicalDescendants().All(c => c is not Control { Name: "ForgeAssignees" }), "No assignees show no avatars");
        var four = Named(window, "ForgeRow3")!.GetLogicalDescendants().OfType<Panel>().First(p => p.Name == "ForgeAssignees");
        Require(four.Children.Count == 4 && four.Children[3].GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "+1"), "Four assignees show three avatars and +1");
        Require(Named(window, "ForgeAvataruser0") is { } avatar && ToolTip.GetTip(avatar) as string == "user0", "An avatar's tooltip is the login");
        static IBrush? Ink(ForgeLabel label) => ((TextBlock)((Border)ForgeListTab.LabelChip(label)).Child!).Foreground;
        Require(ReferenceEquals(Ink(new("l", "ffffff")), Brushes.Black) && ReferenceEquals(Ink(new("l", "000000")), Brushes.White), "A light label has dark text and a dark label has light text");
        window.Close();
        Console.WriteLine("PASS GitHub row titles hover to accent and underline; assignee avatars and label chips render");
    }

    private static void ComposerPadding()
    {
        var composer = new ForgeComposer("padding-check", true, (_, _) => Task.FromResult(new ForgePostResult(true, null)), (_, _) => { }, null);
        var window = Show(new StackPanel { Children = { new TextBlock { Text = "above" }, composer } }, 600, 400);
        double Left(Control c) => c.TranslatePoint(new Point(0, 0), composer)!.Value.X;
        double Top(Control c) => c.TranslatePoint(new Point(0, 0), composer)!.Value.Y;
        var write = Named(composer, "ForgeWriteTab")!;
        var preview = Named(composer, "ForgePreviewTab")!;
        var box = Named(composer, "ForgeCommentBox")!;
        var submit = Named(composer, "ForgeComment")!;
        Require(Math.Abs(Left(write) - Left(box)) < 0.5, $"The Write button and the text box share a left inset: {Left(write)} and {Left(box)}");
        Require(Left(write) >= ForgeComposer.Inset - 1 && Top(write) >= ForgeComposer.Inset - 1, $"The Write button is inset from the card's left and top edges: {Left(write)}, {Top(write)}");
        Require(Math.Abs(composer.Bounds.Width - (Left(box) + box.Bounds.Width) - Left(box)) < 1 && Left(box) >= ForgeComposer.Inset, "The text box has the same inset on its right as on its left");
        Require(composer.Bounds.Width - (Left(submit) + submit.Bounds.Width) >= ForgeComposer.Inset - 1.5 && composer.Bounds.Height - (Top(submit) + submit.Bounds.Height) >= ForgeComposer.Inset - 1.5, "The Comment button is inset from the right and bottom edges");
        Require(Top(preview) == Top(write) && Left(preview) > Left(write), "Write and Preview sit on one row");
        Require(composer.Bounds.Top > 0 && composer.Margin.Top > 0, "The card keeps a gap above it");
        window.Close();
        Console.WriteLine("PASS GitHub composer: tabs, text box and buttons share one inset inside the card");
    }

    private static void PlaceholdersAreCentred()
    {
        foreach (var tab in new Border[] { new ForgeListTab(null!, GitHubUI.Site, "w", ForgeListTab.Issues), new ForgeViewTab(null!, GitHubUI.Site, "w", "runs") })
        {
            var scroll = Scroller(tab);
            var window = Show(scroll);
            var text = scroll.Scroll.GetLogicalDescendants().OfType<TextBlock>().First();
            var centre = text.TranslatePoint(new Point(text.Bounds.Width / 2, text.Bounds.Height / 2), window)!.Value;
            Require(Math.Abs(centre.X - window.Bounds.Width / 2) <= 1 && Math.Abs(centre.Y - window.Bounds.Height / 2) <= 1, tab.GetType().Name + " centers its loading text both ways, got " + centre);
            window.Close();
        }
        Console.WriteLine("PASS GitHub tabs center their loading text");
        PinnedHeader();
    }

    private static void PinnedHeader()
    {
        var items = Enumerable.Range(1, 40).Select(i => new ForgeItem(i, "Title " + i, "open", false, "ann", [], 0, "2026-11-01T10:00:00Z", "2026-11-02T10:00:00Z", null, "u", "none", "none")).ToList();
        var tab = new ForgeListTab(null!, GitHubUI.Site, "w", ForgeListTab.Issues);
        tab.RenderList(new(false, "r", "o/r", items, 40, 0, false));
        var page = Scroller(tab);
        var window = Show(page, 800, 400);
        var header = Named(window, ForgePage.HeaderName)!;
        Require(page.Scroll.Extent.Height > page.Scroll.Viewport.Height, "The list is longer than its viewport");
        Require(header.Bounds.Height > 0 && header.Bounds.Top == 0, "The header sits at the top");
        page.Scroll.Offset = new Vector(0, page.Scroll.Extent.Height); Frame(window);
        Require(page.Scroll.Offset.Y > 0 && header.TranslatePoint(new Point(0, 0), window)!.Value.Y == 0, "The header stays at the top after the list scrolls to the end");
        window.Close();
        Console.WriteLine("PASS GitHub list header stays pinned while the list scrolls");
    }

    /// <summary>Every type spread at the top of a timeline query must be a pinned member of that kind's GitHub union.</summary>
    private static void RequireTimelineSpreads()
    {
        static List<string> Spreads(string events)
        {
            var found = new List<string>();
            var depth = 0;
            for (var i = 0; i < events.Length; i++)
            {
                if (events[i] == '{') depth++;
                else if (events[i] == '}') depth--;
                else if (depth == 0 && string.CompareOrdinal(events, i, "... on ", 0, 7) == 0)
                {
                    var start = i + 7;
                    var end = start;
                    while (char.IsLetterOrDigit(events[end])) end++;
                    found.Add(events[start..end]);
                }
            }
            return found;
        }

        var issue = Spreads(GitHubBrowser.IssueEvents);
        var pull = Spreads(GitHubBrowser.SharedEvents + GitHubBrowser.PullEvents);
        Require(issue.Count > 5 && pull.Count > issue.Count, "The timeline queries spread their events");
        var wrongIssue = issue.Where(t => !GitHubTimelineSchema.IssueTimelineItems.Contains(t)).ToList();
        var wrongPull = pull.Where(t => !GitHubTimelineSchema.PullRequestTimelineItems.Contains(t)).ToList();
        Require(wrongIssue.Count == 0, "The issue timeline spreads only IssueTimelineItems members, not " + string.Join(", ", wrongIssue));
        Require(wrongPull.Count == 0, "The pull request timeline spreads only PullRequestTimelineItems members, not " + string.Join(", ", wrongPull));
        Require(GitHubBrowser.IssueTimelineQuery.Contains(GitHubBrowser.IssueEvents, StringComparison.Ordinal) && GitHubBrowser.PullTimelineQuery.Contains(GitHubBrowser.PullEvents, StringComparison.Ordinal), "Each kind queries its own event list");
    }

    public static async Task Run()
    {
        await CommitReferenceHost();
        var calls = new List<string>();
        string? comment = "first";
        var failing = false;
        var detailCalls = 0;
        var timelineFails = false;
        var posting = false;
        var createFails = false;
        var createSlow = false;
        var createGarbled = false;
        var dropExtras = false;
        var jobDone = false;
        var browser = new GitHubBrowser((tool, directory, args, timeout, environment, ct) =>
        {
            calls.Add(string.Join(' ', args));
            var text = string.Join('\n', args);
            if (failing) return ValueTask.FromResult(new RepoHostToolResult(1, "", "HTTP 401: bad credentials"));
            if (args[0] == "repo") return ValueTask.FromResult(new RepoHostToolResult(0, directory == "/off" ? RepoIssuesOff : directory == "/archived" ? RepoArchived : directory == "/push" ? RepoWrite : directory == "/read" ? RepoRead : Repo, ""));
            if (text.Contains("list: search", StringComparison.Ordinal)) return ValueTask.FromResult(new RepoHostToolResult(0, ListJson(), ""));
            if (text.Contains("issueOrPullRequest", StringComparison.Ordinal))
            {
                var timeline = text.Contains("timelineItems", StringComparison.Ordinal);
                if (timeline && timelineFails) return ValueTask.FromResult(new RepoHostToolResult(1, "", "gh: Fragment on ReviewRequestedEvent can't be spread inside IssueTimelineItems"));
                return ValueTask.FromResult(new RepoHostToolResult(0, DetailJson(timeline && detailCalls++ == 0 && comment == "first", comment ?? ""), ""));
            }
            static RepoHostToolResult Ok(string json) => new(0, json, "");
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/actions/runs/9/jobs", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"jobs":[{"id":1,"name":"build","status":"completed","conclusion":"failure","started_at":"2026-11-01T10:00:00Z","completed_at":"2026-11-01T10:02:05Z","html_url":"https://github.com/o/r/actions/runs/9/job/1","steps":[{"number":1,"name":"Checkout","status":"completed","conclusion":"success","started_at":"2026-11-01T10:00:00Z","completed_at":"2026-11-01T10:00:03Z"}]}]}"""));
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/actions/runs/9", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"id":9,"name":"CI","display_title":"Fix it","run_number":4,"event":"push","status":"in_progress","head_branch":"main","head_sha":"abcdef1234","actor":{"login":"ann","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},"created_at":"2026-11-01T10:00:00Z","html_url":"https://github.com/o/r/actions/runs/9"}"""));
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/actions/runs?", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"total_count":2500,"workflow_runs":[{"id":9,"name":"CI","display_title":"Fix it","run_number":4,"event":"push","status":"completed","conclusion":"failure","head_branch":"main","head_sha":"abcdef1234","actor":{"login":"ann","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},"workflow_id":5,"path":".github/workflows/ci.yml","run_started_at":"2026-11-01T10:00:00Z","created_at":"2026-11-01T10:00:00Z","updated_at":"2026-11-01T10:01:04Z","html_url":"https://github.com/o/r/actions/runs/9"}]}"""));
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/actions/workflows/5/runs?", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"total_count":3,"workflow_runs":[{"id":8,"name":"CI","display_title":"Other","run_number":3,"event":"schedule","status":"completed","conclusion":"success","head_branch":"main","head_sha":"abcdef1234","actor":{"login":"ann","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},"workflow_id":5,"path":".github/workflows/ci.yml","run_started_at":"2026-11-01T10:00:00Z","created_at":"2026-11-01T10:00:00Z","updated_at":"2026-11-01T10:00:30Z","html_url":"https://github.com/o/r/actions/runs/8"}]}"""));
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/actions/workflows?", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"total_count":2,"workflows":[{"id":6,"name":"Nightly","path":".github/workflows/nightly.yml","state":"disabled_manually"},{"id":5,"name":"CI","path":".github/workflows/ci.yml","state":"active"}]}"""));
            if (args[0] == "api" && args[1].StartsWith("repos/o/r/releases", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""[{"tag_name":"v2","name":"Two","draft":false,"prerelease":false,"published_at":"2026-11-01T10:00:00Z","author":{"login":"ann","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},"body":"## Notes","html_url":"https://github.com/o/r/releases/tag/v2","assets":[{"name":"a.zip","size":2097152}]}]"""));
            if (args[0] == "api" && args[1].StartsWith("orgs/o/packages", StringComparison.Ordinal))
                return ValueTask.FromResult(new RepoHostToolResult(1, "", "gh: You need at least read:packages scope to list packages. (HTTP 403)"));
            if (args[0] == "api" && args.Contains("repos/o/r/assignees?per_page=100"))
                return ValueTask.FromResult(Ok("""[{"login":"ann","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},{"login":"bob","avatar_url":""}]"""));
            if (args[0] == "api" && args.Contains("repos/o/r/issues") && args.Contains("POST"))
            {
                if (createSlow) throw new TimeoutException();
                if (createGarbled) return ValueTask.FromResult(Ok("not json"));
                return ValueTask.FromResult(createFails ? new RepoHostToolResult(1, "{\"message\":\"Validation Failed\"}", "gh: Validation Failed (HTTP 422)\nTitle is too long") : Ok(CreatedWith(args, dropExtras)));
            }
            if (args[0] == "api" && args.Contains("repos/o/r/issues/7/comments"))
                return ValueTask.FromResult(posting ? new RepoHostToolResult(1, "", "gh: Resource not accessible by personal access token (HTTP 403)") : Ok("""{"id":555,"user":{"login":"me","avatar_url":"https://avatars.githubusercontent.com/u/1?s=48"},"created_at":"2026-11-02T10:00:00Z","body":"Thanks"}"""));
            if (args[0] == "api" && args.Contains("repos/o/r/issues/7") && args.Contains("PATCH")) return ValueTask.FromResult(Ok("""{"state":"closed"}"""));
            if (text.Contains("mutation(", StringComparison.Ordinal)) return ValueTask.FromResult(Ok("""{"data":{"addDiscussionComment":{"comment":{"databaseId":901,"createdAt":"2026-11-02T10:00:00Z","body":"Hi","author":{"login":"me"}}}}}"""));
            if (text.Contains("discussion(number: $number) { id }", StringComparison.Ordinal)) return ValueTask.FromResult(Ok("""{"data":{"repository":{"discussion":{"id":"D_1"}}}}"""));
            if (args[0] == "api" && args[1] == "repos/o/r/actions/jobs/5") return ValueTask.FromResult(Ok(jobDone ? """{"status":"completed","html_url":"https://github.com/o/r/actions/runs/9/job/5","steps":[{"number":1,"name":"Build","started_at":"2026-11-01T10:00:00Z"},{"number":2,"name":"Post","started_at":"2026-11-01T10:00:03Z"}]}""" : """{"status":"in_progress","html_url":"https://github.com/o/r/actions/runs/9/job/5"}"""));
            if (args[0] == "api" && args[1] == "repos/o/r/actions/jobs/5/logs") return ValueTask.FromResult(Ok(JobLog));
            if (text.Contains("discussionCategories", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"data":{"repository":{"discussionCategories":{"nodes":[{"id":"C1","name":"Q&A","emoji":":pray:"}]}}}}"""));
            if (text.Contains("discussions(first", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"data":{"repository":{"discussions":{"totalCount":1,"pageInfo":{"hasNextPage":false},"nodes":[{"number":3,"title":"How?","url":"u","createdAt":"2026-11-01T10:00:00Z","author":{"login":"bob","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"category":{"name":"Q&A","emoji":":pray:"},"comments":{"totalCount":2},"answer":{"id":"A"},"closed":false,"upvoteCount":1}]}}}}"""));
            if (text.Contains("discussion(number", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"data":{"viewer":{"login":"me","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"repository":{"discussion":{"number":3,"title":"How?","body":"Q","url":"u","createdAt":"2026-11-01T10:00:00Z","author":{"login":"bob","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"category":{"name":"Q&A","emoji":":pray:"},"closed":false,"answer":{"id":"A"},"comments":{"nodes":[{"id":"A","author":{"login":"ann"},"createdAt":"2026-11-01T11:00:00Z","body":"Like this","replies":{"nodes":[{"author":{"login":"bob"},"createdAt":"2026-11-01T12:00:00Z","body":"Thanks"}]}}]}}}}}"""));
            if (text.Contains("deployments(first", StringComparison.Ordinal))
                return ValueTask.FromResult(Ok("""{"data":{"repository":{"deployments":{"totalCount":1,"pageInfo":{"hasNextPage":false},"nodes":[{"id":"D1","environment":"production","ref":{"name":"main"},"commit":{"abbreviatedOid":"abc1234"},"creator":{"login":"ann","avatarUrl":"https://avatars.githubusercontent.com/u/1?s=48"},"createdAt":"2026-11-01T10:00:00Z","latestStatus":{"state":"SUCCESS"}}]}}}}"""));
            return ValueTask.FromResult(new RepoHostToolResult(1, "", "unexpected"));
        });

        var list = await browser.ListAsync("/w", new("w", "changes", "is:closed label:bug"), default);
        Require(list.Problem is null && list.Repo == "o/r" && list.Items.Count == 1 && list.HasMore, "A list reads the repository and its rows");
        Require(list is { Open: 4, Closed: 9 }, "A list carries the open and closed counts");
        var row = list.Items[0];
        Require(row is { Number: 7, State: "merged", Author: "ann", Comments: 3, Checks: "passing", Review: "approved" } && row.Labels[0].Color == "d73a4a", "A pull request row carries state, checks and review");
        var search = calls.First(call => call.Contains("list: search", StringComparison.Ordinal));
        Require(search.Contains("q=repo:o/r is:pr is:closed label:bug sort:created-desc", StringComparison.Ordinal), "The user's query is passed in GitHub's syntax after the repository and kind");
        Require(search.Contains("open=repo:o/r is:pr label:bug is:open", StringComparison.Ordinal) && search.Contains("closed=repo:o/r is:pr label:bug is:closed", StringComparison.Ordinal),
            "The counts drop the state qualifier and ask for each state");
        var again = await browser.ListAsync("/w", new("w", "changes", "is:closed label:bug", 25, list.Revision), default);
        Require(again.Unchanged && again.Items.Count == 0 && again.Revision == list.Revision, "An unchanged list answers Unchanged without rows");

        var detail = await browser.DetailAsync("/w", new("w", "changes", 7), default);
        Require(detail.Problem is null && detail.Kind == "changes" && detail.Draft && detail.Body == "Body text" && detail.Assignees.SequenceEqual(["bob"]), "A detail carries the header and body");
        Require(detail.Change is { BaseRef: "main", Mergeability: "blocked", Review: "required", Checks: "failing" } && detail.Change.CheckRuns.Count == 2, "A pull request carries branches, merge state and check runs");
        Require(detail.Timeline.Select(e => e.Kind).SequenceEqual(["commit", "comment", "review", "labeled", "commit-ref", "connected", "duplicate", "locked", "transferred", "commit", "comment", "review", "labeled", "commit-ref", "connected", "duplicate", "locked", "transferred"]), "Timeline pages are joined and unknown events are skipped");
        Require(detail.Timeline[2] is { Detail: "changes-requested", Comments: [{ Path: "b.txt" }] }, "A review keeps its inline comments");
        Require(detail.Timeline[4] is { Kind: "commit-ref", Author: "ann", Detail: "Fix the thing", Body: "Longer text\n\nmore", Ref: "o/other@5d1e2f3", Url: "https://github.com/o/other/commit/5d1e2f3aa" }, "A commit reference keeps headline, body, id with its repository and address");
        Require(detail.Timeline[4] is { Sha: "5d1e2f3aa0000000000000000000000000000000", Signature: "verified", AvatarUrl: "https://avatars.githubusercontent.com/u/1?s=48" }, "A commit reference keeps the full id, GitHub's signature verdict and the actor's avatar");
        const string face = "https://avatars.githubusercontent.com/u/1?s=48";
        Require(row.AuthorPerson == new ForgePerson("ann", face) { Name = "Ann Lee" }, "A list row carries its author's picture and name");
        Require(detail.AuthorAvatarUrl == face && detail.Timeline.Take(4).All(e => e.AvatarUrl == face), "The description, commits, comments, reviews and events carry their person's picture");
        Require(detail.Timeline[5] is { Detail: "#9 Linked" } && detail.Timeline[6] is { Detail: "#3 Original" } && detail.Timeline[7] is { Detail: "too heated" } && detail.Timeline[8] is { Detail: "o/old" }, "Link, duplicate, lock and transfer events carry their detail");
        Require(!detail.Truncated, "Two pages are not truncated");
        var revision = detail.Revision;
        comment = "first";
        detailCalls = 0;
        var same = await browser.DetailAsync("/w", new("w", "changes", 7, revision), default);
        Require(same.Unchanged && same.Timeline.Count == 0, "An unchanged conversation answers Unchanged");
        comment = "second";
        var moved = await browser.DetailAsync("/w", new("w", "changes", 7, revision), default);
        Require(!moved.Unchanged && moved.Timeline.Any(e => e.Body == "second") && moved.Revision != revision, "A new comment changes the revision and comes back in full");
        Require(browser.CachedRevisions == 2, "Only revisions are cached");

        timelineFails = true;
        var halfLoaded = await browser.DetailAsync("/w", new("w", "changes", 7), default);
        Require(halfLoaded.Problem is null && halfLoaded.Body == "Body text" && halfLoaded.Timeline.Count == 0 && halfLoaded.TimelineProblem!.Contains("ReviewRequestedEvent", StringComparison.Ordinal),
            "A timeline error keeps the header and body and reports the error");
        timelineFails = false;
        RequireTimelineSpreads();

        var runs = await browser.ViewAsync("/w", new("w", "runs", "", [new("status", "failure")]), default);
        Require(runs.Problem is null && runs.Rows.Count == 0 && runs.Runs[0] is { State: "failure", Duration: "1m 4s", Group: "CI", Number: 4, Event: "push", Actor: "ann", Sha: "abcdef1234", Branch: "main", GroupPath: ".github/workflows/ci.yml" }, "A run carries state, workflow, trigger, branch and duration");
        Require(runs.Summary == "2,500 workflow runs" && runs.Total == 2500 && runs.HasMore && runs.Filters.Select(x => x.Key).SequenceEqual(["group", "event", "status", "branch", "actor"]) && runs.Filters[2].Value == "failure", "Runs offer the workflow, event, status, branch and actor filters");
        Require(runs.Groups.Select(w => w.Name).SequenceEqual(["CI", "Nightly"]) && runs.Groups[1].State == "disabled_manually" && runs.RepoUrl == "https://github.com/o/r", "Runs list the repository's workflows by name");
        Require(runs.Runs[0] is { Trigger: "push", ActorUrl: "https://github.com/ann", CommitUrl: "https://github.com/o/r/commit/abcdef1234", FileUrl: "https://github.com/o/r/blob/HEAD/.github/workflows/ci.yml" }
            && runs.Links.Select(link => link.Url).SequenceEqual(["https://github.com/o/r/actions/caches", "https://github.com/o/r/actions/runners", "https://github.com/o/r/actions/metrics/usage"])
            && runs.NewGroupUrl == "https://github.com/o/r/actions/new", "The host gives each run its shared trigger and its pages, and the runs page its management links");
        var filtered = await browser.ViewAsync("/w", new("w", "runs", "", [new("group", "CI"), new("q", "other"), new("branch", "main")]), default);
        Require(filtered.Title == "CI" && filtered.Subtitle == "Showing runs from CI" && filtered.Runs.Count == 1 && filtered.Runs[0].Id == "8" && calls.Any(call => call.Contains("repos/o/r/actions/workflows/5/runs?per_page=30&page=1&branch=main", StringComparison.Ordinal)), "A workflow filter reads that workflow's runs and keeps the other qualifiers");
        var none = await browser.ViewAsync("/w", new("w", "runs", "", [new("group", "5"), new("q", "nomatch")]), default);
        Require(none.Runs.Count == 0, "Free text is matched against the page that came back");
        var next = await browser.ViewAsync("/w", new("w", "runs", "", [], 30) { Page = 2 }, default);
        Require(calls.Any(call => call.Contains("repos/o/r/actions/runs?per_page=30&page=2", StringComparison.Ordinal)) && next.Groups.Count == 0, "A later page asks for its page and skips the workflow list");
        calls.Clear();
        var older = await browser.ViewAsync("/w", new("w", "runs", "", [new("group", "CI")], 30) { Page = 2 }, default);
        Require(older.Problem is null && calls.Any(call => call.Contains("repos/o/r/actions/workflows/5/runs?per_page=30&page=2", StringComparison.Ordinal)), "A later page of a workflow chosen by name asks for that workflow's id");
        calls.Clear();
        await browser.ViewAsync("/w", new("w", "runs", "", [new("status", "failure")], 30), default);
        Require(calls.Any(call => call.Contains("status=failure", StringComparison.Ordinal)), "A chosen status goes to the runs call");
        var runAgain = await browser.ViewAsync("/w", new("w", "runs", "", [new("status", "failure")], 30, runs.Revision), default);
        Require(runAgain.Unchanged && runAgain.Runs.Count == 0, "An unchanged runs list answers Unchanged");
        var run = await browser.ViewAsync("/w", new("w", "runs", "9", []), default);
        Require(run.State == "running" && run.Rows.Select(r => (r.Title, r.Indent)).SequenceEqual([("build", 0), ("Checkout", 1)]) && run.Rows[0].Right == "2m 5s" && run.Rows[1].Id == "1/1" && run.Rows[1].At == "2026-11-01T10:00:00Z" && run.Triggered == "2026-11-01T10:00:00Z" && !run.Subtitle.Contains("2026", StringComparison.Ordinal), "A run lists its jobs with their steps, keyed by job and step number");
        var discussions = await browser.ViewAsync("/w", new("w", "discussions", "", [new("category", "Q&A")]), default);
        Require(discussions.Rows[0] is { State: "answered" } && discussions.Filters[0].Options.SequenceEqual(["Q&A"]) && calls.Any(call => call.Contains("category=C1", StringComparison.Ordinal)), "Discussions filter by category id");
        Require(runs.Filters[4].People.SequenceEqual([new ForgePerson("ann", face)]) && run.Actor == new ForgePerson("ann", face), "The Actor filter and a run's page know the actor's picture");
        Require(discussions.Rows[0].Person == new ForgePerson("bob", face), "A discussion row carries its author's picture");
        var discussion = await browser.ViewAsync("/w", new("w", "discussions", "3", []), default);
        Require(discussion.Cards.Select(card => (card.Author, card.Badge, card.Note)).SequenceEqual([("bob", "", ""), ("ann", "Answer", ""), ("bob", "", "replied")]), "A discussion shows the question, the answer and replies");
        var releases = await browser.ViewAsync("/w", new("w", "releases", "", []), default);
        Require(releases.Cards[0] is { Badge: "Latest", Title: "Two" } && releases.Cards[0].Body.Contains("a.zip (2.0 MB)", StringComparison.Ordinal), "A release is a card with its notes and assets");
        var deployments = await browser.ViewAsync("/w", new("w", "deployments", "", []), default);
        Require(deployments.Rows[0] is { Title: "production", State: "success" }, "A deployment shows its environment and latest status");
        Require(detail.Viewer == new ForgePerson("me", face) && discussion.Viewer == new ForgePerson("me", face), "A conversation and a discussion know who is signed in, for the comment box");
        Require(discussion.Cards[0].AvatarUrl == face && releases.Cards[0].AvatarUrl == face && deployments.Rows[0].Person == new ForgePerson("ann", face), "Discussion posts, releases and deployments carry their person's picture");
        var packages = await browser.ViewAsync("/w", new("w", "packages", "", []), default);
        Require(packages.Problem is not null && packages.Problem.Contains("read:packages", StringComparison.Ordinal), "A missing packages scope is reported, not guessed");

        var ok = await browser.PostAsync("/w", new("w", "changes", 7, "comment", " Thanks "), default);
        Require(ok.Ok && ok.Event is { Id: "555", Author: "me", Body: "Thanks", AvatarUrl: face } && calls.Last().Contains("body=Thanks", StringComparison.Ordinal), "A comment posts through gh api and comes back with its id");
        Require(!(await browser.PostAsync("/w", new("w", "changes", 7, "comment", "   "), default)).Ok, "An empty comment is refused before any call");
        var closed = await browser.PostAsync("/w", new("w", "issues", 7, "close", "Done"), default);
        Require(closed is { Ok: true, State: "closed" } && calls.Any(call => call.Contains("-X PATCH repos/o/r/issues/7 -f state=closed", StringComparison.Ordinal)), "Close posts the comment first, then sets the state");
        posting = true;
        var denied = await browser.PostAsync("/w", new("w", "changes", 7, "comment", "Hi"), default);
        Require(!denied.Ok && denied.Event is null && GitHubAccess.ScopeOf(denied.Problem!) == "repo" && !denied.Problem!.Contains("gh auth", StringComparison.Ordinal), "A missing write permission is named, without a command: " + denied.Problem);
        posting = false;
        var reply = await browser.PostAsync("/w", new("w", "discussions", 3, "comment", "Hi"), default);
        Require(reply.Ok && reply.Event is { Id: "901" }, "A discussion comment goes through the GraphQL mutation");
        await CreateIssueHost(browser, calls, v => createFails = v, v => createSlow = v, v => createGarbled = v, v => dropExtras = v);
        var timeline = new ForgeEvent[] { new("comment", "me", "t", "Thanks", "") { Id = "555" } };
        Require(ForgePending.Remaining([ok.Event!], timeline).Count == 0 && ForgePending.Remaining([ok.Event!], []).Count == 1, "A posted comment is shown until the poll returns it, then once");
        ForgeDrafts.Set("w|pulls|7", "half a thought");
        Require(ForgeDrafts.Get("w|pulls|7") == "half a thought" && ForgeDrafts.Get("w|pulls|8") == "", "A draft is kept per tab across rebuilds");
        Require(GitHubLinks.Parse("https://github.com/o/r/pull/12#issuecomment-1", "o/r") is ("change:12", _) && GitHubLinks.Parse("https://github.com/o/r/actions/runs/99", "o/r") is ("run:99", _)
            && GitHubLinks.Parse("https://github.com/o/r/discussions/4", "o/r") is ("discussion:4", _) && GitHubLinks.Parse("https://github.com/o/r/releases/tag/v1", "o/r") is ("releases", _), "Links to this repository map to tabs");
        Require(GitHubLinks.Parse("https://github.com/x/y/issues/1", "o/r") is null && GitHubLinks.Parse("http://github.com/o/r/issues/1", "o/r") is null && GitHubLinks.Parse("javascript:alert(1)", "o/r") is null, "Other repositories, http and other schemes are not ours to open");
        Require(ForgeMarkdown.Rewrite("See #12 and `#13` but not a#14\n```\n#15\n```", "o/r", GitHubUI.Definition.IssueUrl) == "See [#12](https://github.com/o/r/issues/12) and `#13` but not a#14\n```\n#15\n```", "Bare #N becomes a link outside code");
        var running = await browser.LogAsync("/w", new("w", "5"), default);
        Require(running is { InProgress: true } && running.Problem!.Contains("still running", StringComparison.Ordinal), "A running job says its log is not ready");
        jobDone = true;
        var log = await browser.LogAsync("/w", new("w", "5"), default);
        Require(log.Problem is null && log.Steps.Count == 2 && log.Steps[0] is { Number: 1, Name: "Build", HasError: true } && log.Steps[0].Lines[0] is { Header: true, Text: "Run build", Time: "10:00:00" }
            && log.Steps[0].Lines[1] is { Time: "10:00:01", Grouped: true, Text: "\x1b[36;1mmake\x1b[0m" } && log.Steps[0].Lines[2] is { Error: true, Text: "Process completed with exit code 2." }, "A log is split into steps by time, groups are marked and color codes stay for the view");
        Require(log.Steps[1] is { Number: 2 } && log.Steps[1].Lines.Select(l => l.Text).SequenceEqual(["Post job cleanup."]), "A line after the next step started belongs to that step");
        var before = calls.Count;
        await browser.LogAsync("/w", new("w", "5"), default);
        Require(calls.Count == before, "A finished job's log is cached");
        var huge = GitHubBrowser.ParseLog(string.Join('\n', Enumerable.Range(0, 20000).Select(i => "2026-11-01T10:00:00.0000000Z line " + i)), "");
        Require(huge.Steps[0].Lines.Count == 5000 && huge.Cut == 15000 && huge.Steps[0].Cut == 15000 && huge.Steps[0].Lines[^1].Text == "line 19999", "A huge step keeps its last 5000 lines and counts what it cut");
        var many = GitHubBrowser.ParseLog(string.Join('\n', Enumerable.Range(0, 5).SelectMany(g => Enumerable.Range(0, 5000).Select(i => $"2026-11-01T10:0{g}:00.0000000Z x"))), "",
            [.. Enumerable.Range(0, 5).Select(g => new GitHubBrowser.StepStart(g + 1, "S" + g, $"2026-11-01T10:0{g}:00Z"))]);
        Require(many.Steps.Sum(s => s.Lines.Count) == 20000 && many.Cut == 5000 && many.Steps[0].Lines.Count == 0, "Many steps stay under the total cap of 20000 lines, the earliest lines go first");

        failing = true;
        var broken = await browser.ListAsync("/w", new("w", "issues", ""), default);
        Require(broken.Problem == "HTTP 401: bad credentials" || broken.Problem is not null, "A gh failure is a problem, not an exception");
        Console.WriteLine("PASS GitHub issue and pull request browsing through canned gh output");
    }
}