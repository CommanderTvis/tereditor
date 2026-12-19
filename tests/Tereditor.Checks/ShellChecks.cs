using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>The window shell's own checks: the header's location bar and application-level behaviour.</summary>
internal static class ShellChecks
{
    internal static void Run(string root)
    {
        LocationBarChecks.Run(root);
        UnifiedChromeChecks.Run(root);
        Menu(Path.Combine(root, "shell-menu"));
        if (OperatingSystem.IsMacOS()) MenuBar(Path.Combine(root, "shell-menu-bar"));
        Chrome(Path.Combine(root, "shell-chrome"));
        RegionErrors();
        RunConnectionErrors(root);
        ArrangementIsolation(Path.Combine(root, "shell-isolation"));
        Navigation(Path.Combine(root, "shell-navigation"));
        ProjectPicker(Path.Combine(root, "shell-project-picker"));
        CommitMenu(Path.Combine(root, "shell-commit-menu"));
        InertLinks(Path.Combine(root, "shell-inert-links"));
        DrawerChecks.Run(root);
        DrawerChecks.Pages(root);
        DrawerChecks.TabGroups(root);
        DrawerChecks.Wide(root);
    }

    private static void ProjectPicker(string directory)
    {
        using var git = new IsolatedGit(directory + "-git");
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var first = app.Root;
        var single = WorkspaceFixture.OpenNewWorkspaceDialog(app);
        Require(!single.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "WsProjectTrigger") &&
            WorkspaceFixture.Text(WorkspaceFixture.Named<StackPanel>(single, "WsProjectPicker")).Contains("sample-project", StringComparison.Ordinal),
            "With one open project the dialog names it and offers no picker.");
        WorkspaceFixture.Press(single, Key.Escape);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());

        var second = IsolatedGit.Repository(Path.Combine(directory, "second-project"));
        WorkspaceFixture.Git(second, "branch", "only-in-second");
        WorkspaceFixture.AddProject(app, "Open project…", second);
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == second && app.Window.WorkspaceMounted);
        WorkspaceFixture.GoProjectHome(app, first);
        Until(() => app.Window.ProjectRoot == first);

        var dialog = WorkspaceFixture.OpenNewWorkspaceDialog(app);
        var trigger = WorkspaceFixture.Named<Button>(dialog, "WsProjectTrigger");
        string Shown() => WorkspaceFixture.Text(WorkspaceFixture.Named<StackPanel>(dialog, "WsProjectPicker"));
        Require(Shown().Contains("sample-project", StringComparison.Ordinal), "The dialog opens on the window's project.");
        app.Click(trigger);
        Until(() => trigger.ContextMenu!.IsOpen);
        var options = trigger.ContextMenu!.Items.OfType<MenuItem>().ToArray();
        Require(options.Select(item => item.Tag).SequenceEqual(app.State!.Current.Projects) && options.Single(item => item.IsChecked).Tag is string current && current == first,
            "The picker lists every open project and checks the dialog's own.");
        app.Click(options.Single(item => Equals(item.Tag, second)), freshGesture: false);
        Until(() => Shown().Contains("second-project", StringComparison.Ordinal));
        Require(app.Window.ProjectRoot == first && app.Window.AtProjectHome, "Picking a project in the dialog does not move the window.");
        app.Click(WorkspaceFixture.Named<Button>(dialog, "WsBranchPicker"));
        Until(() => dialog.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "BranchOption") ||
            WorkspaceFixture.Named<Button>(dialog, "WsBranchPicker").Flyout is Avalonia.Controls.Flyout { Content: Control list } &&
            list.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "BranchOption" && button.Tag is "only-in-second"));
        WorkspaceFixture.Press(dialog, Key.Escape);
        Settle(200);
        if (!dialog.IsShown()) throw new InvalidOperationException("Escape in the branch list must return to the dialog, not dismiss it.");
        app.Click(WorkspaceFixture.Named<Button>(dialog, "WsCreate"));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && app.Window.WorkspaceMounted && !app.Window.AtProjectHome && app.Window.ProjectRoot == second);
        var created = app.Window.WorkspaceRoot;
        Require(created != second && WorkspaceFixture.Git(second, "worktree", "list").Contains(created, StringComparison.Ordinal) &&
            !WorkspaceFixture.Git(first, "worktree", "list").Contains(created, StringComparison.Ordinal),
            "Create makes the workspace in the picked project and opens it there.");
        Console.WriteLine("PASS shell: the Create workspace dialog picks among open projects without moving the window");
    }

    private static void CommitMenu(string directory)
    {
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        Require(Ui.RelativeTime(now.AddSeconds(-59), now) == "just now" && Ui.RelativeTime(now.AddMinutes(-5), now) == "5m ago" &&
            Ui.RelativeTime(now.AddHours(-3), now) == "3h ago" && Ui.RelativeTime(now.AddDays(-2), now) == "2d ago" &&
            Ui.RelativeTime(now.AddMinutes(1), now) == "just now", "Relative time is measured against the given now.");

        using var git = new IsolatedGit(directory + "-git");
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var workspace = WorkspaceFixture.CreateWorkspaceViaDialog(app);
        for (var index = 0; index < 40; index++)
            IsolatedGit.Run(workspace, "commit", "--allow-empty", "-m", $"commit {index} " + string.Concat(Enumerable.Repeat("with a long subject ", 8)));
        app.ShowTool("changes");
        _ = app.Window.RefreshAsync();
        Button Scope() => WorkspaceFixture.Buttons(app).Single(button => button.Name == "ChangesScope");
        MenuItem[] Commits() => Scope().ContextMenu!.Items.OfType<MenuItem>().Where(item => item.Name?.StartsWith("ChangesCommit_", StringComparison.Ordinal) == true).ToArray();
        Until(() => WorkspaceFixture.Buttons(app).Any(button => button.Name == "ChangesScope"));
        // The menu reads its commit rows when it opens.
        var scope = Scope();
        app.Click(scope);
        Until(() => scope.ContextMenu!.IsOpen && Commits().Length == 40);
        Require(Commits().All(item => WorkspaceFixture.Text((Control)item.Header!).Contains(" · just now", StringComparison.Ordinal)),
            "A commit row shows how long ago it was committed.");
        var menu = scope.ContextMenu!;
        TopLevel.GetTopLevel(menu)!.UpdateLayout();
        var scroller = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(menu).OfType<ScrollViewer>().First();
        Require(menu.Bounds.Height is > 0 and <= 480 && menu.Bounds.Width <= 420, $"A long menu stays inside its bounds: {menu.Bounds.Size}.");
        Require(scroller.Extent.Height > scroller.Viewport.Height + 100 && scroller.Extent.Width <= scroller.Viewport.Width + 1,
            $"A long menu scrolls vertically and hides horizontal overflow: extent {scroller.Extent}, viewport {scroller.Viewport}.");
        WorkspaceFixture.CloseMenu(menu);
        Console.WriteLine("PASS shell: long commit menus are bounded and scroll, and commit rows carry relative time");
    }

    private static void InertLinks(string directory)
    {
        Require(MarkdownPreview.ResolveLink("docs/guide/a.md", "../b.md#part") == "docs/b.md" && MarkdownPreview.ResolveLink("docs/a.md", "./x/../c%20d.md") == "docs/c d.md" &&
            MarkdownPreview.ResolveLink("docs/a.md", "/SPEC.md") == "SPEC.md" && MarkdownPreview.ResolveLink("a.md", "#top") == "#top" &&
            MarkdownPreview.ResolveLink("a.md", "https://example.com/x") == "https://example.com/x",
            "Relative links resolve against the document inside the worktree.");
        foreach (var escaping in new[] { "../outside.md", "docs/../../outside.md", "%2E%2E/outside.md", "..\\outside.md", "docs/%zz.md", "bad%", "nul%00.md" })
            Require(MarkdownPreview.ResolveLink("a.md", escaping) is null, "A link that leaves the worktree or does not decode cannot be followed: " + escaping);

        using var app = new E2eWorkspace(directory);
        File.WriteAllText(Path.Combine(app.Root, "INERT.md"), "# Inert links\n\nSee [outside the tree](../../outside.md), [broken encoding](docs/%zz.md) and [the spec](SPEC.md).\n");
        _ = app.Window.RefreshAsync();
        Until(() => app.Find<DrawnTree>("FilesTree").Rows.Any(item => item.Tag is Tereditor.Host.Abstractions.ProjectFile { Path: "INERT.md" }));
        app.Open("INERT.md", true);
        var preview = app.Find<MarkdownPreview>("MarkdownPreview");
        var blocks = preview.GetLogicalDescendants().OfType<SelectableTextBlock>().ToArray();
        var links = blocks.SelectMany(text => text.Inlines?.OfType<Avalonia.Controls.Documents.InlineUIContainer>() ?? [])
            .Select(inline => inline.Child).OfType<Button>().Select(button => (button.Content as TextBlock)?.Text).ToArray();
        var runs = blocks.SelectMany(text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? []).Select(run => run.Text).ToArray();
        Require(links.SequenceEqual(["the spec"]) && runs.Contains("outside the tree") && runs.Contains("broken encoding"),
            "Only the followable link is a control; the others are plain text: " + string.Join("|", links));
        Console.WriteLine("PASS shell: links that leave the worktree or do not decode render inert");
    }

    private static void Navigation(string directory)
    {
        WindowLocation[] locations = [WindowLocation.Main, new("/srv/my project"), new("/srv/p", "/srv/p-worktrees/ws 1"),
            new("/srv/p", "/srv/p", "docs/Über 100%.md")];
        Require(locations.All(location => WindowLocation.Parse(location.Serialize()) == location) &&
            locations[3].Serialize() == "#/v1/projects/%2Fsrv%2Fp/workspaces/%2Fsrv%2Fp/resources/docs%2F%C3%9Cber%20100%25.md",
            "Every location survives its link, one encoded segment per id.");
        foreach (var invalid in new[] { "", "#/v2/projects/a", "#/v1/projects/", "#/v1/projects/a/extra", "#/v1/projects/a/workspaces/b/chats/c",
            "#/v1/projects/a/resources/b", "#/v1/projects/a/workspaces/b/resources/c/more/d", "#/v1/projects/%zz", "/v1/projects/a%" })
            Require(WindowLocation.Parse(invalid) == WindowLocation.Main, "An invalid link means Welcome: " + invalid);

        var list = new NavigationHistory();
        list.Push(locations[0]); list.Push(locations[1]); list.Push(locations[1]); list.Push(locations[2]);
        Require(list.Move(-1) == locations[1] && list.Move(-1) == locations[0] && list.Move(-1) is null && !list.CanGoBack && list.CanGoForward,
            "Back steps through distinct locations and stops at the first.");
        list.Move(1); list.Push(locations[3]);
        Require(!list.CanGoForward && list.Current == locations[3] && list.Move(-1) == locations[1], "A new navigation drops the entries ahead of it.");

        using var git = new IsolatedGit(directory + "-git");
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var window = app.Window;
        var root = app.Root;
        var removed = WorkspaceFixture.CreateWorkspaceViaDialog(app);
        var gone = window.Location.Serialize();
        Require(window.Location == new WindowLocation(root, removed), "A workspace without a selected file is a workspace location.");
        app.Click(WorkspaceFixture.Select(app, root));
        Until(() => WorkspaceFixture.Active(app, root));
        app.ShowTool("files");
        app.Open("README.md", true); app.Open("notes.txt", true);
        Require(window.Location == new WindowLocation(root, root, "notes.txt"), "The selected file is part of the location.");
        var link = window.Location.Serialize();

        void WaitForNavigation(Task navigation)
        {
            Until(() => navigation.IsCompleted);
            navigation.GetAwaiter().GetResult();
        }

        string? Selected() => window.Layout.Selected(window.Layout.View.FocusedCenter)?.Path;
        WaitForNavigation(window.GoBackAsync());
        Until(() => Selected() == "README.md" && window.CanGoForward);
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Alt;
        void Chord(bool back)
        {
            app.Find<Button>("Tab_files").Focus();
            if (OperatingSystem.IsMacOS()) window.KeyPress(back ? Key.OemOpenBrackets : Key.OemCloseBrackets, command, back ? PhysicalKey.BracketLeft : PhysicalKey.BracketRight, null);
            else window.KeyPress(back ? Key.Left : Key.Right, command, back ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight, null);
        }
        Chord(back: false);
        Until(() => Selected() == "notes.txt" && !window.CanGoForward);
        Chord(back: true);
        Until(() => Selected() == "README.md" && window.CanGoForward);
        while (window.CanGoBack && !WorkspaceFixture.Active(app, removed)) WaitForNavigation(window.GoBackAsync());
        Require(WorkspaceFixture.Active(app, removed), "Back reaches the workspace visited before this one.");
        WaitForNavigation(window.GoBackAsync());
        Until(() => window.AtProjectHome && window.WorkspaceMounted);
        Require(window.Location == new WindowLocation(root), "Back from the workspace is the Project Home it was created from.");
        WaitForNavigation(window.GoBackAsync());
        Require(WorkspaceFixture.Active(app, root) && !window.CanGoBack, "Back stops at the initial workspace.");
        WaitForNavigation(window.GoForwardAsync());
        Until(() => window.AtProjectHome && window.WorkspaceMounted);

        WaitForNavigation(window.NavigateAsync(link));
        Until(() => WorkspaceFixture.Active(app, root) && Selected() == "notes.txt");
        Require(!window.CanGoForward && window.CanGoBack, "Opening a link is a navigation of its own.");
        WaitForNavigation(window.GoBackAsync());
        Until(() => window.AtProjectHome && window.WorkspaceMounted);

        WorkspaceFixture.Git(root, "worktree", "remove", "--force", removed);
        WaitForNavigation(window.NavigateAsync(gone));
        Until(() => window.WorkspaceMounted && window.CanGoBack); Settle();
        Require(window.AtProjectHome && window.Location == new WindowLocation(root), "A link to a workspace that is gone lands on its Project Home.");
        WaitForNavigation(window.NavigateAsync("#/v1/projects/%2Fnot%2Fopen"));
        Until(() => window.ShowsWelcome && !window.WorkspaceMounted && window.Location == WindowLocation.Main);
        WaitForNavigation(window.GoBackAsync());
        Until(() => window.AtProjectHome && window.WorkspaceMounted && window.ProjectRoot == root);
        Console.WriteLine("PASS shell: Back and Forward step through locations and links open a project, workspace or file");
    }

    private static string[] Headers(NativeMenu menu) => menu.Items.Select(item => item is NativeMenuItem entry ? entry.Header ?? "" : "-").ToArray();

    private static NativeMenuItem Entry(NativeMenu menu, string header) => menu.Items.OfType<NativeMenuItem>().Single(item => item.Header == header);

    private static void Pick(NativeMenu menu, string header)
    {
        ((INativeMenuItemExporterEventsImplBridge)Entry(menu, header)).RaiseClicked();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Menu(string directory)
    {
        using var app = new E2eWorkspace(directory);
        var box = new TextBox { Text = "hello" };
        var dialog = new Window { Content = box, Width = 240, Height = 120 };
        using (ApplicationMenu.Install(Application.Current!, app.Window.Commands)) dialog.Show();
        var bar = NativeMenu.GetMenu(dialog);
        Require(bar is not null && Headers(bar).SequenceEqual(["Edit", "Window"]), "Every window that opens gets the Edit and Window menus.");
        var edit = Entry(bar!, "Edit").Menu!;
        var windows = Entry(bar!, "Window").Menu!;
        Require(Headers(edit).SequenceEqual(["Undo", "Redo", "-", "Cut", "Copy", "Paste", "Delete", "Select All"]) &&
            Headers(windows).SequenceEqual(["Minimize", "Zoom", "Close", "-", "Bring All to Front"]),
            "The menus carry the standard editing and window commands.");
        // The Edit and Window menus are macOS menus with the Command modifier; only Close comes from the shared table, whose modifier is the platform's.
        Require(Entry(edit, "Copy").Gesture is { Key: Key.C, KeyModifiers: KeyModifiers.Meta } &&
            Entry(edit, "Redo").Gesture is { Key: Key.Z, KeyModifiers: KeyModifiers.Meta | KeyModifiers.Shift } &&
            Entry(windows, "Close").Gesture is { Key: Key.W } close && close.KeyModifiers == CommandKeys.Modifier &&
            Entry(windows, "Minimize").Gesture is { Key: Key.M, KeyModifiers: KeyModifiers.Meta } && Entry(edit, "Delete").Gesture is null,
            "Menu items show their platform chords.");
        Require(Entry(windows, "Close").Gesture is { } closeChord && closeChord.Equals(WindowShortcuts.Close), "The Close item shows the shared close chord.");

        box.Focus();
        Pick(edit, "Select All");
        Require(box.SelectionStart == 0 && box.SelectionEnd == 5, "Select All reaches the focused text box.");
        Pick(edit, "Cut");
        Until(() => box.Text is null or "");
        var cut = dialog.Clipboard!.TryGetTextAsync();
        Until(() => cut.IsCompleted);
        Require(cut.Result == "hello", "Cut moves the selection to the clipboard.");
        Pick(edit, "Paste");
        Until(() => box.Text == "hello");
        Pick(edit, "Select All"); Pick(edit, "Delete");
        Require(box.Text is null or "", "Delete removes the selection.");

        var chords = new List<(Key Key, KeyModifiers Modifiers, string? Symbol)>();
        var other = new Button { Content = "target" };
        other.KeyDown += (_, e) => chords.Add((e.Key, e.KeyModifiers, e.KeySymbol));
        dialog.Content = other; Dispatcher.UIThread.RunJobs(); other.Focus();
        Pick(edit, "Copy"); Pick(edit, "Redo"); Pick(edit, "Delete");
        Require(chords.SequenceEqual([(Key.C, KeyModifiers.Meta, "c"), (Key.Z, KeyModifiers.Meta | KeyModifiers.Shift, "Z")]),
            "Outside a text box an editing command arrives as its chord, and Delete is not forwarded: " + string.Join(" ", chords));

        Pick(windows, "Zoom");
        Require(dialog.WindowState == WindowState.Maximized, "Zoom maximizes the window.");
        Pick(windows, "Zoom");
        Require(dialog.WindowState == WindowState.Normal, "Zoom restores a maximized window.");
        Pick(windows, "Close");
        Until(() => !dialog.IsShown());

        var workbench = Entry(ApplicationMenu.Build(app.Window, app.Window.Commands), "Window").Menu!;
        app.Open("README.md", true);
        app.Window.Layout.Focus(app.Center);
        Pick(Entry(ApplicationMenu.Build(app.Window, app.Window.Commands), "File").Menu!, "Close Tab");
        Until(() => app.Tabs.All(tab => tab.Path != "README.md"));
        Require(app.Window.IsVisible, "Close Tab in a workbench window closes the selected tab through the app command, never the window.");
        Pick(workbench, "Minimize");
        Require(app.Window.WindowState == WindowState.Minimized, "Minimize minimizes the window.");
        app.Window.WindowState = WindowState.Normal;
        Console.WriteLine("PASS shell: the application menu routes editing and window commands to their existing paths");
    }

    /// <summary>A workbench window's menu bar: only secondary ways into commands the window already has, each through its own path.</summary>
    private static void MenuBar(string directory)
    {
        var serverState = "idle";
        var operations = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var app = new E2eWorkspace(directory, prepare: host => host.LanguageReply = request =>
        {
            operations.Enqueue(request.Operation);
            return request.Operation is "inspect" or "status" or "references" ? new(serverState, "Fixture status", "typescript") : null;
        });
        File.WriteAllText(Path.Combine(directory, "Example.ts"), "const example = 1;");
        var window = app.Window;
        var bar = ApplicationMenu.Build(window, window.Commands);
        Require(Headers(bar).SequenceEqual(["File", "Edit", "View", "Window", "Help"]), "A workbench window gets File, Edit, View, Window and Help: " + string.Join(", ", Headers(bar)));
        var file = Entry(bar, "File").Menu!;
        var edit = Entry(bar, "Edit").Menu!;
        var view = Entry(bar, "View").Menu!;
        var windows = Entry(bar, "Window").Menu!;
        var help = Entry(bar, "Help").Menu!;
        string[] language = ["Go to Declaration", "Go to Type Declaration", "Go to Implementation", "Find Usages", "Document Symbols", "Workspace Problems",
            "Language Server Status", "Start / Retry Language Server", "Stop Language Server"];
        Require(Headers(file).SequenceEqual(["New Workspace", "New Window", "-", "Open Project…", "Clone Repository…", "Create Project…", "Open Recent", "-", "Close Tab", "Close Window", "-", "Save"]),
            "File: " + string.Join(", ", Headers(file)));
        Require(Headers(edit).SequenceEqual(["Undo", "Redo", "-", "Cut", "Copy", "Paste", "Delete", "Select All", "-", "Undo Close Tab", "-", "Find", "Go to File…", "-", .. language, "-", "Secure Keyboard Entry"]),
            "Edit: " + string.Join(", ", Headers(edit)));
        // The only way to Ghostty's toggle_secure_input; checks run against a counting fake, never the real call.
        Pick(edit, "Secure Keyboard Entry");
        Require(Tereditor.UI.Terminal.SecureInput.Shared.Manual && Entry(edit, "Secure Keyboard Entry").IsChecked, "The Edit menu toggles secure keyboard entry on and checks it.");
        Pick(edit, "Secure Keyboard Entry");
        Require(!Tereditor.UI.Terminal.SecureInput.Shared.Manual && !Tereditor.UI.Terminal.SecureInput.Shared.Enabled, "Picking it again turns it off.");
        Require(Headers(view).SequenceEqual(["Zoom In", "Zoom Out", "Actual Size"]), "View: " + string.Join(", ", Headers(view)));
        Require(Headers(windows).SequenceEqual(["Minimize", "Zoom", "-", "Host Settings…", "Connect to a Tailscale Host…", "-", "Bring All to Front"]), "Window: " + string.Join(", ", Headers(windows)));
        Require(Headers(help).SequenceEqual([ApplicationMenu.OnboardingMenuHeader, "Report an Issue…"]), "Help: " + string.Join(", ", Headers(help)));
        // Help opens the first-run guide again, above the workbench; Set up later closes it.
        Pick(help, ApplicationMenu.OnboardingMenuHeader);
        Require(window.OpenOnboarding is { Step: 0 }, "Help › Set Up tereditor… opens the first-run guide on its first step.");
        window.OpenOnboarding!.SetUpLater();
        Require(window.OpenOnboarding is null, "Set up later closes the guide.");
        // Help: About's Report an issue path (`--about` clicks the link through the same launch).
        var launched = new List<(TopLevel Top, Uri Uri)>();
        var launch = Tereditor.UI.Panels.LanguageProviderLinks.Launch;
        Tereditor.UI.Panels.LanguageProviderLinks.Launch = (top, uri) => { launched.Add((top, uri)); return Task.CompletedTask; };
        try { Pick(help, "Report an Issue…"); }
        finally { Tereditor.UI.Panels.LanguageProviderLinks.Launch = launch; }
        Require(launched.Count == 1 && launched[0].Top == window && launched[0].Uri.AbsoluteUri == AboutInfo.NewIssue, "Report an Issue… must take About's Report an issue path.");

        // Every chord is the one the window already answers to.
        static bool Shows(NativeMenu menu, string header, KeyGesture? gesture) => Equals(Entry(menu, header).Gesture, gesture);
        Require(Shows(file, "New File", WindowShortcuts.NewFile.Gesture) && Shows(file, "Save As…", null) && Shows(help, "Keyboard Shortcuts", WindowShortcuts.KeyboardShortcuts.Gesture is { Key: Key.None } ? null : WindowShortcuts.KeyboardShortcuts.Gesture),
            "New File, Save As… and Keyboard Shortcuts are in the menus with their chords.");
        Require(Shows(file, "New Workspace", WindowShortcuts.NewWorkspace.Gesture) && Shows(file, "New Window", WindowShortcuts.NewWindow.Gesture) &&
            Shows(file, "Open Project…", WindowShortcuts.OpenProject.Gesture) && Shows(file, "Clone Repository…", null) && Shows(file, "Create Project…", null) &&
            Shows(file, "Close Tab", WindowShortcuts.Close) && Shows(file, "Close Window", new KeyGesture(Key.W, KeyModifiers.Meta | KeyModifiers.Shift)) &&
            Shows(file, "Save", new KeyGesture(Key.S, KeyModifiers.Meta)) &&
            Shows(edit, "Find", new KeyGesture(Key.F, KeyModifiers.Meta)) && Shows(edit, "Undo Close Tab", WindowShortcuts.UndoClose.Gesture) &&
            Shows(edit, "Go to File…", WindowShortcuts.GoToFile.Gesture) && Shows(edit, "Go to Declaration", new KeyGesture(Key.B, KeyModifiers.Meta)) &&
            Shows(edit, "Find Usages", new KeyGesture(Key.F7, KeyModifiers.Alt)) && Shows(edit, "Go to Implementation", new KeyGesture(Key.B, KeyModifiers.Meta | KeyModifiers.Alt)) &&
            Shows(view, "Zoom In", WindowShortcuts.ZoomIn.Gesture) && Shows(view, "Zoom Out", WindowShortcuts.ZoomOut.Gesture) && Shows(view, "Actual Size", WindowShortcuts.ZoomReset.Gesture),
            "Menu items show the window's own chords.");
        var closeWindow = new KeyGesture(Key.W, KeyModifiers.Meta | KeyModifiers.Shift);
        Require(window.ShortcutFor(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = closeWindow.Key, KeyModifiers = closeWindow.KeyModifiers }) is null,
            "Close Window's chord must not collide with a window chord.");

        // File: the add-project menu's own commands.
        var picked = 0;
        window.FolderPicker = () => { picked++; return Task.FromResult<string?>(null); };
        Pick(file, "Open Project…");
        Until(() => picked == 1);
        foreach (var (header, title) in new[] { ("Clone Repository…", "Clone repository"), ("Create Project…", "Create project") })
        {
            Pick(file, header);
            Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 1);
            var dialog = (Window)Tereditor.Plugins.UI.Kit.DialogWindow.On(window)[0];
            Require(dialog.Title == title, $"{header} opens the {title} dialog, opened {dialog.Title}.");
            dialog.Dismiss(); Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 0);
        }
        Pick(file, "New Workspace");
        Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 1);
        Tereditor.Plugins.UI.Kit.DialogWindow.On(window)[0].Dismiss(); Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 0);

        // View: the zoom chords' own steps.
        Pick(view, "Actual Size");
        Pick(view, "Zoom In");
        Require(window.Preferences.Zoom > 1, "Zoom In steps the interface zoom up.");
        Pick(view, "Actual Size");
        Require(window.Preferences.Zoom == 1, "Actual Size resets the interface zoom.");
        Pick(view, "Zoom Out");
        Require(window.Preferences.Zoom < 1, "Zoom Out steps the interface zoom down.");
        Pick(view, "Actual Size");

        // Window: Settings opened on its Host page.
        Pick(windows, "Host Settings…");
        Until(() => window.OpenSettingsViews.Any());
        var settings = window.OpenSettingsViews.Single();
        Require(settings.Section == "Host", "Host Settings opens Settings › Host, opened " + settings.Section);
        var launches = 0;
        var launcher = Tereditor.UI.Panels.SettingsView.ConnectTailscale;
        Tereditor.UI.Panels.SettingsView.ConnectTailscale = _ => launches++;
        try
        {
            settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "HostTailscaleConnect").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            settings.Close(); Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count == 0);
            Pick(windows, "Connect to a Tailscale Host…");
            Require(launches == 2, "The Tailscale item starts the same client as Settings › Host's button.");
        }
        finally { Tereditor.UI.Panels.SettingsView.ConnectTailscale = launcher; }

        // Edit: Find arrives as its chord; the language items follow the focused editor's running server.
        var chords = new List<(Key Key, KeyModifiers Modifiers)>();
        var target = app.Find<Button>("Tab_files");
        target.KeyDown += (_, e) => chords.Add((e.Key, e.KeyModifiers));
        target.Focus();
        Pick(edit, "Find");
        Require(chords.Contains((Key.F, KeyModifiers.Meta)), "Find reaches the focused control as Command-F.");
        Require(language.All(header => !Entry(edit, header).IsEnabled), "Language items are disabled without a focused editor.");
        var open = window.OpenDocumentAsync("Example.ts", true);
        Until(() => open.IsCompleted); open.GetAwaiter().GetResult();
        var code = window.GetVisualDescendants().OfType<Tereditor.UI.Editor.CodeDocumentView>().Single();
        code.Editor.Focus(); Settle();
        Require(language.All(header => !Entry(edit, header).IsEnabled), "Language items stay disabled while the file has no running server.");
        serverState = "ready";
        Until(() => language.All(header => Entry(edit, header).IsEnabled));
        operations.Clear();
        Pick(edit, "Find Usages");
        Until(() => operations.Contains("references"));
        code.LanguageControl<Avalonia.Controls.Primitives.Popup>("LanguagePopup")!.IsOpen = false;
        code.Editor.Focus();
        serverState = "stopped";
        Until(() => language.All(header => !Entry(edit, header).IsEnabled));
        serverState = "ready";
        Until(() => language.All(header => Entry(edit, header).IsEnabled));
        target.Focus(); Settle();
        Require(language.All(header => !Entry(edit, header).IsEnabled), "Leaving the editor disables the language items.");

        // Save is Command-S's save of the selected editor, enabled only while it has unsaved changes.
        var save = Entry(file, "Save");
        code.Editor.Focus(); Settle();
        Require(!save.IsEnabled, "Save is disabled while the editor has no unsaved changes.");
        code.Editor.ReplaceRange(0, 0, "// menu\n");
        Until(() => save.IsEnabled);
        Pick(file, "Save");
        Until(() => !save.IsEnabled && File.ReadAllText(Path.Combine(directory, "Example.ts")).StartsWith("// menu\n", StringComparison.Ordinal));
        code.Editor.ReplaceRange(0, 0, "// chord\n");
        Until(() => save.IsEnabled);
        code.Editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Meta });
        Until(() => !save.IsEnabled && File.ReadAllText(Path.Combine(directory, "Example.ts")).StartsWith("// chord\n", StringComparison.Ordinal));
        target.Focus(); Settle();

        // Close Tab is the tab-close command; Close Window closes this window only.
        app.Open("README.md", true);
        window.Layout.Focus(app.Center);
        Pick(file, "Close Tab");
        Until(() => app.Tabs.All(tab => tab.Path != "README.md"));
        var second = app.NewWindow();
        Pick(Entry(ApplicationMenu.Build(second.Window, second.Window.Commands), "File").Menu!, "Close Window");
        Until(() => !second.Window.IsVisible);
        Require(window.IsVisible, "Close Window closes only its own window.");
        // Open Recent is the host's recents outside the open projects, and follows the broadcast.
        var recent = directory + "-recent"; Directory.CreateDirectory(recent);
        var recents = Entry(file, "Open Recent").Menu!;
        Require(!Headers(recents).Contains(recent), "A project that never closed is not recent.");
        var change = Task.Run(async () => { await app.State!.ChangeAsync([HostStateChange.OpenProject(recent)]); await app.State!.ChangeAsync([HostStateChange.CloseProject(recent)]); });
        Until(() => change.IsCompleted && Headers(recents).Contains(recent));
        change.GetAwaiter().GetResult();
        Pick(recents, recent);
        Until(() => app.State!.Current.Projects.Contains(recent) && !Headers(recents).Contains(recent));

        Console.WriteLine("PASS shell: the workbench menu bar mirrors existing commands with their chords and follows recents, language and save state");
    }

    private static void Chrome(string directory)
    {
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        using var app = new E2eWorkspace(directory, openFiles: false);
        var window = app.Window;
        var header = app.Find<Grid>("MainHeader");
        var inset = OperatingSystem.IsMacOS() ? 80 : 12;
        Require(app.Find<LayoutTransformControl>("HeaderZoom").Margin.Left == inset, "A windowed header leaves room for the native window controls.");
        window.WindowState = WindowState.FullScreen; Dispatcher.UIThread.RunJobs();
        Require(app.Find<LayoutTransformControl>("HeaderZoom").Margin.Left == 12, "Full screen hides the traffic lights, so the header drops their inset.");
        window.TitleBarDoubleClick(null);
        Require(window.WindowState == WindowState.FullScreen, "A title-bar double-click does nothing in full screen.");
        window.WindowState = WindowState.Normal; Dispatcher.UIThread.RunJobs();
        Require(app.Find<LayoutTransformControl>("HeaderZoom").Margin.Left == inset, "Leaving full screen restores the inset.");

        Require(!MacWindowChrome.WantsToolbar(new Version(15, 6), WindowState.Normal) && MacWindowChrome.WantsToolbar(new Version(26, 0), WindowState.Normal) &&
            MacWindowChrome.WantsToolbar(new Version(26, 7, 1), WindowState.Normal) && !MacWindowChrome.WantsToolbar(new Version(27, 0), WindowState.Normal),
            "Only macOS 26 gets the toolbar that selects the larger system corner radius; 27 and earlier trust the system.");
        Require(MacWindowChrome.WantsToolbar(new Version(26, 1), WindowState.Maximized) && MacWindowChrome.WantsToolbar(new Version(26, 1), WindowState.Minimized) &&
            !MacWindowChrome.WantsToolbar(new Version(26, 1), WindowState.FullScreen) && !MacWindowChrome.WantsToolbar(new Version(27, 0), WindowState.FullScreen),
            "Full screen drops the macOS 26 toolbar, which AppKit would draw as an empty bar over the content; other states keep it.");
        Require(WorkbenchWindow.TitleBarActionFor(null) == TitleBarAction.Zoom && WorkbenchWindow.TitleBarActionFor("Maximize") == TitleBarAction.Zoom &&
            WorkbenchWindow.TitleBarActionFor("Fill") == TitleBarAction.Zoom && WorkbenchWindow.TitleBarActionFor("Minimize") == TitleBarAction.Minimize &&
            WorkbenchWindow.TitleBarActionFor("None") == TitleBarAction.None, "The double-click preference maps to zoom, minimize or nothing.");
        var work = new Avalonia.PixelRect(0, 0, 1920, 1040);
        Require(WorkbenchWindow.ClampToWorkArea(new(-300, -40, 1440, 920), work) == new Avalonia.PixelRect(0, 0, 1440, 920) &&
            WorkbenchWindow.ClampToWorkArea(new(1800, 1000, 1440, 920), work) == new Avalonia.PixelRect(480, 120, 1440, 920) &&
            WorkbenchWindow.ClampToWorkArea(new(10, 10, 2400, 1300), work) == work &&
            WorkbenchWindow.ClampToWorkArea(new(100, 100, 800, 600), work) == new Avalonia.PixelRect(100, 100, 800, 600),
            "A window that spawns off screen, under the taskbar or larger than the screen is moved into the work area.");
        window.TitleBarDoubleClick("None");
        Require(window.WindowState == WindowState.Normal, "A None preference leaves the window alone.");
        window.TitleBarDoubleClick("Fill");
        Require(window.WindowState == WindowState.Maximized, "Fill zooms the window.");
        window.TitleBarDoubleClick("Maximize");
        Require(window.WindowState == WindowState.Normal, "A second double-click restores it.");
        window.TitleBarDoubleClick("Minimize");
        Require(window.WindowState == WindowState.Minimized, "Minimize minimizes the window.");
        window.WindowState = WindowState.Normal; Dispatcher.UIThread.RunJobs();

        // An Android desktop window's header draws into the caption bar: clear of the system's controls at both sides, never
        // shorter than the caption, and only its buttons take the caption's touches, so its blank space still drags the window.
        Require(CaptionBar.FromPixels(0, 2560, [(2200, 2560)], 2) is null, "Without a caption bar the header stays as it is.");
        Require(CaptionBar.FromPixels(96, 2560, [(0, 2560)], 2) is null, "A caption whose controls leave no room keeps the header below it.");
        Require(CaptionBar.FromPixels(96, 2560, [(1000, 1600)], 2) is null, "Controls across the center line keep the header below the caption.");
        Require(CaptionBar.FromPixels(96, 2560, [(0, 200), (1200, 1400)], 2) is null, "Any control across the center line keeps the header below the caption.");
        Require(CaptionBar.FromPixels(96, 2560, [], 2) == new CaptionBar(48, CaptionBar.AssumedLeft, CaptionBar.AssumedRight),
            "A caption that does not say where its controls are is drawn into with the usual room reserved at both sides.");
        Require(CaptionBar.FromPixels(96, 400, [], 2) == new CaptionBar(48, 80, 80), "The assumed room never takes more than 40% of a narrow window per side.");
        Require(CaptionBar.FromPixels(96, 2560, [(0, 100), (100, 200), (2000, 2100), (2100, 2560)], 2) == new CaptionBar(48, 100, 280),
            "With several controls on a side the outermost edge decides.");
        Require(CaptionBar.FromPixels(96, 2560, [(2200, 2560)], 2) == new CaptionBar(48, 0, 180), "Controls on one side only reserve nothing at the other.");
        var caption = CaptionBar.FromPixels(96, 2560, [(0, 200), (2200, 2380), (2380, 2560)], 2);
        Require(caption == new CaptionBar(48, 100, 180), "The caption's controls reserve their room at the side they sit on, in dp.");
        IReadOnlyList<Rect>? captionParts = null;
        window.CaptionClaimed = parts => captionParts = parts;
        window.Caption = caption; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Require(app.Find<LayoutTransformControl>("HeaderZoom").Margin == new Thickness(100, 0, 180, 0), "The header keeps clear of the caption's controls.");
        Require(app.Find<Grid>("WorkbenchRoot").RowDefinitions[0].Height.Value == 48, "The header row is as tall as the caption bar.");
        var gear = app.Find<Button>("SettingsButton");
        var gearBounds = new Rect(gear.Bounds.Size).TransformToAABB(gear.TransformToVisual(window)!.Value);
        Require(captionParts is { Count: > 0 } && captionParts.Any(part => part.Intersects(gearBounds)) && captionParts.All(part => part.Bottom <= 48),
            "The header's buttons take the caption's touches, within the caption.");
        var headerBounds = new Rect(header.Bounds.Size).TransformToAABB(header.TransformToVisual(window)!.Value);
        Require(captionParts!.Sum(part => part.Width * part.Height) < headerBounds.Width * Math.Min(48, headerBounds.Height),
            "The header's blank space stays the system's, which drags the window.");
        window.Caption = null; window.CaptionClaimed = null; Dispatcher.UIThread.RunJobs();
        Require(app.Find<LayoutTransformControl>("HeaderZoom").Margin.Left == inset && app.Find<Grid>("WorkbenchRoot").RowDefinitions[0].Height.Value >= 40,
            "Without the caption the header gets its own inset back.");

        bool Zoomed(double factor) => Math.Abs(window.Preferences.Zoom - factor) < 1e-9 && Math.Abs(InterfaceZoom.Current - factor) < 1e-9;
        Require(Zoomed(1), "The zoom fixture starts at 100%.");
        double LabelHeight() { window.UpdateLayout(); var label = window.FindControl<TextBlock>("ProjectLabel")!; return label.Bounds.Height * label.TransformToVisual(window)!.Value.M22; }
        var labelAt100 = LabelHeight();
        Require(WorkbenchWindow.HeaderScale(0.5, 600, 900) == 1 && WorkbenchWindow.HeaderScale(1.5, 600, 900) == 1.5 && WorkbenchWindow.HeaderScale(1.5, 600, 300) == 1.5,
            "A header that fits stays at 100% when zooming out and zooms in as usual.");
        Require(WorkbenchWindow.HeaderScale(0.5, 600, 450) is var narrow && narrow == 0.75 && WorkbenchWindow.HeaderScale(0.5, 600, 200) == 0.5,
            "A header that does not fit takes the largest scale between the zoom and 100% that does, and no less than the zoom.");
        window.PinchZoom(0.1); window.PinchZoom(0.1);
        Require(Zoomed(1.2), $"A pinch applies its accumulated scale to the starting factor and may rest between the steps: {window.Preferences.Zoom}.");
        window.PinchZoom(5);
        Require(Zoomed(2), "A pinch stops at 200%.");
        window.PinchZoom(-5.9);
        Require(Zoomed(0.5), "A pinch stops at 50%.");
        if (OperatingSystem.IsMacOS())
            Require(window.FindControl<Grid>("WorkbenchRoot")!.RowDefinitions[0].Height.Value * 0.5 >= LayoutRoles.TopbarRow - 1e-9, "The macOS top rail stays as tall as the traffic lights at 50%.");
        if (OperatingSystem.IsMacOS())
            Require(Math.Abs(LabelHeight() - labelAt100) < 0.5, $"The macOS header content keeps its 100% size at 50% zoom: {LabelHeight()} against {labelAt100}.");
        window.PinchZoom(0.9);
        Require(Zoomed(1.2), "Within one gesture every scale is taken against the same baseline.");
        Settle(400);
        Require(Math.Abs(new ProfileStore(app.Root + "-profile").Data.Preferences.Zoom - 1.2) < 1e-9, "The factor a pinch ends on persists.");
        window.KeyPress(Key.OemPlus, command, PhysicalKey.Equal, null); Dispatcher.UIThread.RunJobs();
        Require(Zoomed(1.25), "The zoom chords step to the adjacent factor from a value between the steps.");

        void Magnify(Control source, double delta) => source.RaiseEvent(new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, source,
            new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0, new PointerPointProperties(), KeyModifiers.None, new Vector(delta, 0)));
        Magnify(header, 0.2);
        Require(Zoomed(1.5), "A trackpad magnify gesture anywhere in the window drives the page zoom.");
        Settle(400);
        var claimed = app.Find<Border>("WindowTitleBar");
        void Claim(object? sender, PointerDeltaEventArgs e) => e.Handled = true;
        claimed.AddHandler(InputElement.PointerTouchPadGestureMagnifyEvent, Claim);
        Magnify(header, 0.2);
        claimed.RemoveHandler(InputElement.PointerTouchPadGestureMagnifyEvent, Claim);
        Require(Zoomed(1.5), "Content that claims the gesture keeps it.");
        window.KeyPress(Key.D0, command, PhysicalKey.Digit0, null); Dispatcher.UIThread.RunJobs();
        Require(Zoomed(1), "Mod+0 resets a pinched zoom.");

        // Over a terminal the same gestures size that terminal's font; the app zoom chords still win with it focused.
        var terminal = TerminalFontZoomChecks.Create("shell-font-zoom");
        var host = window.FindControl<Grid>("WorkbenchRoot")!;
        Grid.SetRowSpan(terminal, host.RowDefinitions.Count);
        host.Children.Add(terminal);
        Until(() => terminal.Backend is { Started.IsCompletedSuccessfully: true } backend && backend.View.Bounds.Height > 0);
        var surface = ((SkiaTerminal)terminal.Backend!).Terminal;
        Magnify(surface, 0.2);
        TerminalFontZoomChecks.Wheel(window, surface, 1, command == RawInputModifiers.Meta ? KeyModifiers.Meta : KeyModifiers.Control);
        Require(Zoomed(1) && terminal.FontSizeOffset == 3, $"A pinch and a zooming wheel over a terminal size its font, not the app: {window.Preferences.Zoom}, {terminal.FontSizeOffset}.");
        terminal.FocusTerminal(); Dispatcher.UIThread.RunJobs();
        Require(surface.IsKeyboardFocusWithin, "The terminal holds the keyboard.");
        window.KeyPress(Key.OemPlus, command, PhysicalKey.Equal, null); Dispatcher.UIThread.RunJobs();
        Require(Zoomed(1.1) && terminal.FontSizeOffset == 3, "Mod+= zooms the app even with a terminal focused.");
        window.KeyPress(Key.OemMinus, command, PhysicalKey.Minus, null); Dispatcher.UIThread.RunJobs();
        Require(Zoomed(1), "Mod+- zooms the app out with a terminal focused.");
        window.KeyPress(Key.OemPlus, command, PhysicalKey.Equal, null); window.KeyPress(Key.D0, command, PhysicalKey.Digit0, null); Dispatcher.UIThread.RunJobs();
        Require(Zoomed(1) && terminal.FontSizeOffset == 3, "Mod+0 resets the app zoom, not the terminal's font.");
        AndroidZoomChords("a terminal");
        Require(terminal.FontSizeOffset == 3, "Android's zoom chords leave the terminal's font alone.");
        terminal.ResetFontSize(); terminal.Dispose(); host.Children.Remove(terminal);
        Settle(400);
        var opened = window.OpenDocumentAsync("notes.txt", true);
        Until(() => opened.IsCompleted); opened.GetAwaiter().GetResult();
        var editor = window.GetVisualDescendants().OfType<Tereditor.UI.Editor.CodeDocumentView>().Single().Editor;
        editor.Focus(); Settle();
        Require(editor.IsKeyboardFocusWithin, "The editor holds the keyboard.");
        AndroidZoomChords("an editor");

        // The key data Avalonia.Android 12.1.4 delivers for a hardware keyboard: KEYCODE_EQUALS has no Avalonia key, so = and Shift+=
        // arrive as Key.None on PhysicalKey.Equal; minus, the numpad keys and 0 map. With Ctrl held the key has no character, so no KeySymbol.
        void AndroidZoomChords(string focus)
        {
            void Press(Key key, PhysicalKey physical, RawInputModifiers extra = RawInputModifiers.None) { window.KeyPress(key, command | extra, physical, null); Dispatcher.UIThread.RunJobs(); }
            Press(Key.None, PhysicalKey.Equal);
            Require(Zoomed(1.1), $"Android's Ctrl+= zooms in with {focus} focused: {window.Preferences.Zoom}.");
            Press(Key.None, PhysicalKey.Equal, RawInputModifiers.Shift);
            Require(Zoomed(1.25), $"Android's Ctrl+Shift+= (plus) zooms in with {focus} focused.");
            Press(Key.Add, PhysicalKey.NumPadAdd);
            Require(Zoomed(1.5), $"Android's Ctrl+numpad plus zooms in with {focus} focused.");
            Press(Key.OemMinus, PhysicalKey.Minus);
            Require(Zoomed(1.25), $"Android's Ctrl+- zooms out with {focus} focused.");
            Press(Key.Subtract, PhysicalKey.NumPadSubtract);
            Require(Zoomed(1.1), $"Android's Ctrl+numpad minus zooms out with {focus} focused.");
            Press(Key.D0, PhysicalKey.Digit0);
            Require(Zoomed(1), $"Android's Ctrl+0 resets the zoom with {focus} focused.");
            Press(Key.None, PhysicalKey.Equal); Press(Key.NumPad0, PhysicalKey.NumPad0);
            Require(Zoomed(1), $"Android's Ctrl+numpad 0 resets the zoom with {focus} focused.");
        }
        Console.WriteLine("PASS shell: full-screen inset, title-bar double-click preference, pinch zoom and terminal font zoom");
    }

    private sealed class FailingLayout : Control
    {
        protected override Size MeasureOverride(Size availableSize) => throw new InvalidOperationException("measure failed");
    }

    internal static void RunConnectionErrors(string root)
    {
        ConnectionErrors(Path.Combine(root, "connection-errors"));
        SubscriptionErrors();
    }

    private static void SubscriptionErrors()
    {
        var service = new FailingSubscription();
        var subscription = new SharedState(service, new Preferences()) { RetryDelay = TimeSpan.FromSeconds(10) };
        Exception? received = null;
        subscription.ConnectionFailed += failure => received = failure;
        subscription.Start();
        Dispatcher.UIThread.RunJobs();
        Require(ReferenceEquals(received, service.Failure), "The real subscription failure reaches the status surface.");
        subscription.Dispose();
        Dispatcher.UIThread.RunJobs();
        Require(ReferenceEquals(received, service.Failure), "Disposal cancellation does not replace the reported failure.");

        var disposed = new SharedState(new FailingSubscription(new ObjectDisposedException("Tereditor.Host.Client.RpcChannel")), new Preferences()) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        disposed.Start();
        Dispatcher.UIThread.RunJobs();
        Until(() => disposed.Watching?.IsCompleted == true);
        Require(disposed.Watching!.IsCompletedSuccessfully, "A subscription on a disposed channel stops instead of retrying for as long as its owner lives.");
        disposed.Dispose();
    }

    private sealed class FailingSubscription(Exception? failure = null) : Tereditor.Host.Abstractions.IHostStateService
    {
        public Exception Failure { get; } = failure ?? new IOException("WebSocket host subscription disconnected");
        public ValueTask<Tereditor.Host.Abstractions.HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<Tereditor.Host.Abstractions.HostState> GetStateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<Tereditor.Host.Abstractions.HostState> ChangeAsync(IReadOnlyList<Tereditor.Host.Abstractions.HostStateChange> changes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<Tereditor.Host.Abstractions.HostState> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            if (!cancellationToken.IsCancellationRequested) throw Failure;
            yield break;
        }
        public IAsyncEnumerable<Tereditor.Host.Abstractions.LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static void ConnectionErrors(string directory)
    {
        using var app = WorkspaceFixture.OpenFixtureProject(directory);
        var button = app.Find<Button>("ConnectionButton");
        Require(!button.IsHitTestVisible, "A healthy local status stays inert.");
        app.Window.Report(new IOException("Host replied: permission denied for notes.txt"));
        Require(button.IsHitTestVisible, "An error can be opened without hover.");
        app.Click(button);
        var menu = button.ContextMenu;
        Require(menu is not null, "The status exposes its error menu.");
        var details = menu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Error details…"));
        details.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());
        var dialog = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single();
        Require(dialog.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Host replied: permission denied for notes.txt"),
            "The details display the actual failure without inventing a connectivity cause.");
        dialog.Dismiss();
        var retry = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Retry"));
        retry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Until(() => !app.Find<TextBlock>("WorkspaceError").IsVisible);
        Require(!button.IsHitTestVisible, "A successful retry clears the error action.");
        Console.WriteLine("PASS shell: error details and retry are accessible without hover");
    }

    private static void RegionErrors()
    {
        var session = new LayoutSession();
        session.SwitchWorkspace("one");
        var center = session.State.Center.Leaves().Single();
        session.Open(new("bad-build", "Bad", "file", "bad.txt"), true);
        var failing = session.State.Groups.First(group => group.Region != "center" && group.Tools.Count > 0);
        var healthy = session.State.Groups.First(group => group.Region != "center" && group.Tools.Count > 0 && group.Region != failing.Region);
        session.Visible(failing.Region, true); session.Visible(healthy.Region, true);
        var broken = failing.Tools[0].Id;
        session.Select(failing.Id, broken); session.Select(healthy.Id, healthy.Tools[0].Id);
        var surface = new DockSurface(session, tab => tab?.Id == "bad-build" ? throw new InvalidOperationException("build failed")
            : tab?.Id == broken ? new FailingLayout() : new TextBlock { Name = "Healthy", Text = tab?.Title ?? "empty" });
        var window = new Window { Content = surface, Width = 1200, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Border Body(string group) => window.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "DockBody_" + group);
        string Notice(string group) => Body(group).Child is StackPanel { Name: "RegionError" } notice
            ? string.Join("\n", notice.Children.OfType<TextBlock>().Select(text => text.Text)) : "";
        Require(Notice(center).Contains("build failed", StringComparison.Ordinal), "A body that fails to build shows its error in its own region.");
        Require(Notice(failing.Id).Contains("measure failed", StringComparison.Ordinal), "A body that fails during layout shows its error in its own region.");
        Require(window.IsVisible && Body(healthy.Id).Child is TextBlock { Name: "Healthy", Bounds.Width: > 0 }, "Sibling regions and the window carry on.");
        session.Open(new("good", "Good", "file", "good.txt"), true);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Require(Body(session.View.FocusedCenter).Child is TextBlock { Text: "Good" }, "The region shows the next body that works.");
        window.Close();
        Console.WriteLine("PASS shell: a failing body is contained to its own region");
    }

    private static void ArrangementIsolation(string directory)
    {
        using var app = new E2eWorkspace(directory, prepare: _ => WorkspaceTabsE2E.Git(directory, "init", "-q", "-b", "main"));
        Until(() => app.Window.Layout.Tools.Any(tool => tool.Id == DockState.ReviewTool));
        app.Open("README.md", true); app.Open("notes.txt", true);
        var surface = app.Find<DockSurface>("WorkspaceWorkbench");
        var detached = new List<string>();
        Dictionary<string, Control> Mounted(string prefix) => app.Window.GetLogicalDescendants().OfType<Border>()
            .Where(border => border.Name?.StartsWith(prefix, StringComparison.Ordinal) == true && border.Child is not null)
            .ToDictionary(border => border.Name!, border => border.Child!);
        var bodies = Mounted("DockBody_");
        var strips = Mounted("TabStrip_");
        Require(bodies.Count >= 3 && strips.Count >= bodies.Count, "The fixture mounts bodies in several groups.");
        foreach (var (name, mounted) in bodies) mounted.DetachedFromVisualTree += (_, _) => detached.Add(name);
        bool Same(Dictionary<string, Control> before, string prefix, string? except = null) =>
            Mounted(prefix) is var now && before.All(entry => entry.Key == except || ReferenceEquals(now.GetValueOrDefault(entry.Key), entry.Value));
        void Untouched(string message, string? except = null) => Require(
            detached.All(name => name == except) && Same(bodies, "DockBody_", except) && Same(strips, "TabStrip_", except),
            message + " Detached: " + string.Join(",", detached));

        var tab = app.Tab("notes.txt");
        var start = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), app.Window)!.Value;
        app.Window.MouseMove(start); app.Window.MouseDown(start, MouseButton.Left);
        app.Window.MouseMove(start + new Vector(12, 8)); Settle();
        var body = app.Find<Border>("DockBody_" + app.Center);
        app.Window.MouseMove(body.TranslatePoint(new Point(body.Bounds.Width * .9, body.Bounds.Height / 2), app.Window)!.Value); Settle();
        Require(surface.IsDragging, "The fixture must hold an active tab drag.");
        Untouched("A tab drag and its drop preview must keep every mounted body and strip.");
        app.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        app.Window.MouseUp(start, MouseButton.Left); Settle();
        Require(!surface.IsDragging, "Escape cancels the drag.");
        Untouched("Canceling a drag must keep every mounted body and strip.");

        var separator = app.Find<ResizeHandle>("rightSeparator");
        var grip = separator.TranslatePoint(new Point(separator.Bounds.Width / 2, separator.Bounds.Height / 2), app.Window)!.Value;
        app.Window.MouseMove(grip); app.Window.MouseDown(grip, MouseButton.Left);
        app.Window.MouseMove(grip + new Vector(-60, 0)); Settle();
        Require(separator.IsActive, "The fixture must hold an active side resize.");
        Untouched("A resize preview must keep every mounted body and strip.");
        app.Window.MouseUp(grip + new Vector(-60, 0), MouseButton.Left); Settle();
        Require(Same(bodies, "DockBody_"), "Committing a resize re-mounts the same bodies rather than rebuilding them.");
        detached.Clear(); strips = Mounted("TabStrip_");

        var centerBody = "DockBody_" + app.Center;
        app.Click(app.Tab("README.md"));
        Until(() => app.Window.Layout.Selected(app.Center)?.Path == "README.md");
        Settle();
        Require(detached.Contains(centerBody), "Selecting another tab swaps that group's own body.");
        Untouched("Selecting a tab in one group must leave sibling bodies mounted.", centerBody);
        Require(Same(strips, "TabStrip_"), "Selecting a tab must keep every group's strip, its own included.");
        detached.Clear(); bodies = Mounted("DockBody_");
        foreach (var group in app.Window.Layout.State.Groups.Where(group => !group.Folded)) app.Window.Layout.Focus(group.Id);
        app.Window.Layout.Focus(app.Center); Settle();
        Untouched("Focusing a group must leave every body and strip untouched.");
        Console.WriteLine("PASS shell: drag and resize previews, selection and focus keep sibling bodies and chrome mounted");
    }
}