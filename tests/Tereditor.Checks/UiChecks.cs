using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Markdig.Extensions.Tables;
using Markdig.Syntax;

using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Panels;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class UiChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Pump(Func<bool> complete, string message)
    {
        var timeout = Awake.Now.AddSeconds(15);
        while (!complete() && Awake.Now < timeout)
        {
            // The headless render timer never ticks by itself, and an animation frame waits for the frame before it.
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
        Dispatcher.UIThread.RunJobs();
        Require(complete(), message);
    }

    private static void Await(Task task)
    {
        Pump(() => task.IsCompleted, "UI operation timed out.");
        task.GetAwaiter().GetResult();
    }

    private static T Find<T>(Control window, string name) where T : Control
        => window.GetLogicalDescendants().OfType<T>().Distinct().Single(item => item.Name == name);

    private static Point Center(Visual window, Control control)
        => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void Click(Control scope, Control control)
    {
        var window = TopLevel.GetTopLevel(scope)!;
        Dispatcher.UIThread.RunJobs();
        if (!control.GetVisualAncestors().Contains(scope) && control.Name is not null)
            control = Find<Control>(scope, control.Name);
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Require(control.Bounds.Width > 0 && control.Bounds.Height > 0, "Click target has not been arranged.");
        // Fixtures created under the project root earlier can push a row below the visible tree.
        control.BringIntoView();
        window.UpdateLayout();
        var point = Center(window, control);
        window.MouseMove(point);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    internal static void RunWorkspaceSuites(string root)
    {
        Gate.Case("context-consent-ui", () => AirContextChecks.Ui(root));
        Gate.Case("tereditor-exclude-ui", () => TereditorExcludeChecks.Ui(root));
        Gate.Case("language-editor", () => LanguageChecks.UiChecks(root), slow: true);
        Gate.Case("ProjectsE2E", () => E2E.ProjectsE2E.Run(root));
        Gate.Case("windows-ui", () => WindowsChecks.RunUi(root));
        Gate.Case("gitless-panes", () => GitlessPaneChecks.Run(root));
        Gate.Case("settings-touch", () => SettingsTouchChecks.Run(root));
        Gate.Case("settings-navigation", () => SettingsNavigationChecks.Run(root));
        Gate.Case("global-jvm-provider-ui", () => GlobalJvmProviderChecks.RunUi(root));
        Gate.Case("settings-refresh", () => SettingsRefreshChecks.Run(root));
        Gate.Case("project-language-autostart-ui", () => ProjectLanguageAutostartChecks.RunUi(root));
        Gate.Case("project-panes", () => ProjectPaneChecks.RunUi(root));
        Gate.Case("ProjectPickerE2E", () => E2E.ProjectPickerE2E.Run(root));
        Gate.Case("NewWorkspaceShortcutE2E", () => E2E.NewWorkspaceShortcutE2E.Run(root));
        Gate.Case("WorkspaceActionsE2E", () => E2E.WorkspaceActionsE2E.Run(root));
        Gate.Case("RailGroupingE2E", () => E2E.RailGroupingE2E.Run(root));
        Gate.Case("RailEdgePillE2E", () => E2E.RailEdgePillE2E.Run(root));
        Gate.Case("WelcomeE2E", () => E2E.WelcomeE2E.Run(root));
        Gate.Case("SpecsPanelE2E", () => E2E.SpecsPanelE2E.Run(root));
        Gate.Case("DefaultWorkspaceE2E", () => E2E.DefaultWorkspaceE2E.Run(root));
        Gate.Case("WorkspaceLifecycleE2E", () => E2E.WorkspaceLifecycleE2E.Run(root));
        Gate.Case("WorkspaceResponsivenessE2E", () => E2E.WorkspaceResponsivenessE2E.Run(root));
        Gate.Case("ExternalWorkspaceE2E", () => E2E.ExternalWorkspaceE2E.Run(root));
        Gate.Case("NewWorkspaceE2E", () => E2E.NewWorkspaceE2E.Run(root));
        Gate.Case("ReloadNavigationE2E", () => E2E.ReloadNavigationE2E.Run(root));
        Gate.Case("FilesE2E", () => E2E.FilesE2E.Run(root));
        Gate.Case("file-transfer-actions", () => E2E.FilesE2E.Transfers(root));
        Gate.Case("ProjectContextE2E", () => E2E.ProjectContextE2E.Run(root));
        Gate.Case("ProjectPinE2E", () => E2E.ProjectPinE2E.Run(root));
        Gate.Case("WorkspaceUnreadE2E", () => E2E.WorkspaceUnreadE2E.Run(root));
        Gate.Case("MultiClientE2E", () => E2E.MultiClientE2E.Run(root));
        Gate.Case("ReconnectE2E", () => E2E.ReconnectE2E.Run(root));
        Gate.Case("BranchListE2E", () => E2E.BranchListE2E.Run(root));
        Gate.Case("SearchE2E", () => E2E.SearchE2E.Run(root));
        Gate.Case("CrossProjectTabsE2E", () => E2E.CrossProjectTabsE2E.Run(root));
        Gate.Case("RailRetentionChecks", () => E2E.RailRetentionChecks.Run(root));
        Gate.Case("GitHubTabCloseE2E", () => E2E.GitHubTabCloseE2E.Run(root));
        Gate.Case("StatusSwitchChecks", () => E2E.StatusSwitchChecks.Run(root));
        Gate.Case("StatusRefreshChecks", () => E2E.StatusRefreshChecks.Run(root));
        Gate.Case("StatusProjectChecks", () => E2E.StatusProjectChecks.Run(root));
    }

    // Avalonia allows one setup per process. Any check that needs the platform calls this, so the order of modes in one run does not matter.
    public static void EnsureHeadlessApp()
    {
        if (Avalonia.Application.Current is null)
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
    }

    public static void Run(string root, bool translations = true)
    {
        EnsureHeadlessApp();
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
        Gate.Case("CreateProjectChecks", () => CreateProjectChecks.Run(root));
        Gate.Case("ProcessesPaneChecks", ProcessesChecks.RunUi);
        // Needs the headless platform, so it runs here and not among the host cases.
        Gate.Case("processes-settings-ui", () => ProcessesSettingsUiChecks.Run(root));
        Gate.Case("SyntaxHighlightChecks", () => SyntaxHighlightChecks.Run());
        Gate.Case("EditorChecks", () => EditorChecks.Run());
        Gate.Case("EditorTextChecks", () => EditorTextChecks.Run());
        Gate.Case("EditorWorkbenchChecks", () => EditorWorkbenchChecks.Run(root));
        Gate.Case("SharedControlChecks", () => SharedControlChecks.Run());
        foreach (var weight in new[] { Ui.InterfaceWeight, FontWeight.Normal, FontWeight.Medium, FontWeight.SemiBold })
            Require(FontManager.Current.TryGetGlyphTypeface(new Typeface(Ui.InterfaceFont, weight: weight), out var face) && face.Weight == weight,
                $"Bundled Geist face {weight} fell back to a different weight.");
        var host = new LocalProjectAdapter(new ProjectServices(root));
        Gate.Case("SelectionChecks", () => SelectionChecks.Run(host));
        if (translations)
        {
            Gate.Case("workspace-tools-ui", () => WorkspaceToolChecks.RunUi(root));
            Gate.Case("AgentTabMarksE2E", () => E2E.AgentTabMarksE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("RemoteAgentMarksE2E", () => E2E.RemoteAgentMarksE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("TerminalSessionIdE2E", () => E2E.TerminalSessionIdE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("AgentLaunchNotices", () => AgentLaunchChecks.RunUi(Path.Combine(root, "upstream-e2e")));
            Gate.Case("TerminalChromeChecks", () => E2E.TerminalChromeChecks.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("LayoutSettingsE2E", () => E2E.LayoutSettingsE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ThemeE2E", () => E2E.ThemeE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("TopbarChromeE2E", () => E2E.TopbarChromeE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ShellChecks", () => ShellChecks.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ChangesE2E", () => E2E.ChangesE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ChangesScopeE2E", () => E2E.ChangesScopeE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ChangesDiffE2E", () => E2E.ChangesDiffE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("RenderedDiffE2E", () => E2E.RenderedDiffE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("ChangeActionChecks", () => ChangeActionChecks.Run(Path.Combine(root, "change-actions")));
            Gate.Case("ReviewChecks", () => ReviewChecks.Run(Path.Combine(root, "review")));
            Gate.Case("LiveRefreshE2E", () => E2E.LiveRefreshE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("WorkspaceTabsE2E", () => E2E.WorkspaceTabsE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("LocalBrowserApprovalE2E", () => E2E.LocalBrowserApprovalE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("HostServingE2E", () => E2E.HostServingE2E.Run(Path.Combine(root, "upstream-e2e")));
            RunWorkspaceSuites(Path.Combine(root, "upstream-e2e"));
            Gate.Case("SettingsGitHubE2E", () => E2E.SettingsGitHubE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("LineWidthE2E", () => E2E.LineWidthE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("TerminalRemountE2E", () => E2E.TerminalRemountE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("TerminalsE2E", () => E2E.TerminalsE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("BottomPanelE2E", () => E2E.BottomPanelE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("GhosttySkiaChecks", () => GhosttySkiaChecks.Run(root));
            Gate.Case("PreviewTabsE2E", () => E2E.PreviewTabsE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("MarkdownLinksE2E", () => E2E.MarkdownLinksE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("MarkdownAlertsE2E", () => E2E.MarkdownAlertsE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("MarkdownMermaidE2E", () => E2E.MarkdownMermaidE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("MarkdownDocumentE2E", () => E2E.MarkdownDocumentE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("EditorE2E", () => E2E.EditorE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("LayoutE2E", () => E2E.LayoutE2E.Run(Path.Combine(root, "upstream-e2e")));
            Gate.Case("VerticalTabsE2E", () => E2E.VerticalTabsE2E.Run(Path.Combine(root, "upstream-e2e")));
        }
        Gate.Case("workbench", () => Workbench(root));
        Gate.Case("NavigationChecks", () => NavigationChecks.Run(root));
        Gate.Case("StartupChecks", () => StartupChecks.Run(root));
        Gate.Case("terminal-commit-navigation", () => TerminalCommitLinkChecks.RunUi(root));
        Gate.Case("vector-icons", IconChecks.Run);
        Gate.Case("host-settings-icon", () => IconChecks.HostSettings(root));
        Gate.Case("DockInputChecks", () => DockInputChecks.Run(root));
        Gate.Case("AppCommandChecks", () => AppCommandChecks.Run(root));
        Gate.Case("AboutChecks", AboutChecks.Run);
        Gate.Case("MenuLayoutChecks", MenuLayoutChecks.Run);
        Gate.Case("menu-popups", MenuPopupChecks.InOwnProcess);
        Gate.Case("AuxiliaryInputChecks", () => AuxiliaryInputChecks.Run(root));
        Gate.Case("GitUiChecks", () => GitUiChecks.Run(root + "-git"));
        Gate.Case("ChangesBranchSwitchChecks", () => ChangesBranchSwitchChecks.Run(root + "-branch-switch"));
        Gate.Case("TerminalResumeHintChecks", TerminalResumeHintChecks.Run);
        Gate.Case("terminal-chips", TerminalChipChecks.Run);
        Gate.Case("ChangesReviewChecks", () => ChangesReviewChecks.Run(root));
        Gate.Case("DiffVirtualizationChecks", DiffVirtualizationChecks.Run);
        Console.WriteLine("PASS tabs, Markdown, pointer drag/cancel/drop, settings persistence, project and frame restoration");
    }

    private static void Workbench(string root)
    {
        root = E2E.IsolatedGit.Repository(Path.Combine(root, "workbench-project"),
            ("README.md", File.ReadAllText(Path.Combine(root, "README.md"))),
            ("hello.txt", File.ReadAllText(Path.Combine(root, "hello.txt"))));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        var store = DockFrames.Profile(Path.Combine(root, ".profile"));
        E2E.E2eWorkspace.EnableSpecPlugins(store.OpenState());
        var host = new LocalProjectAdapter(new ProjectServices(root));
        using (var frontmatterPreview = new MarkdownPreview("---\nid: private-metadata\ntitle: Internal title\n---\n\n# Visible heading\n\nVisible paragraph.",
            "metadata.md", MarkdownContexts.For(host, store.Data.Preferences, (_, _) => { })))
        {
            // Frontmatter is a properties block ahead of the prose, never a stray heading or paragraph in it.
            var blocks = ((StackPanel)frontmatterPreview.Content!).Children;
            var visibleText = blocks.Skip(1).SelectMany(block => block.GetLogicalDescendants().OfType<SelectableTextBlock>().Prepend(block as SelectableTextBlock))
                .OfType<SelectableTextBlock>().Select(text => text.Text ?? string.Concat(text.Inlines?.OfType<Run>().Select(run => run.Text) ?? []));
            var renderedText = string.Join("\n", visibleText);
            Require(renderedText.Contains("Visible heading", StringComparison.Ordinal) && renderedText.Contains("Visible paragraph.", StringComparison.Ordinal) &&
                !renderedText.Contains("private-metadata", StringComparison.Ordinal) && !renderedText.Contains("Internal title", StringComparison.Ordinal) &&
                blocks.Count == 3 && blocks[0].Name == "FrontmatterProperties" && frontmatterPreview.GetLogicalDescendants().OfType<Control>().All(control => control.Name != "SpecTitle"),
                "Markdown frontmatter must render as a properties block, not leak into the prose.");
        }
        foreach (var size in new[] { 14d, 24d })
        {
            using var linkPreview = new MarkdownPreview("Before [linked text](#anchor) after.", "link.md", MarkdownContexts.For(host,
                new Preferences { FontSize = size }, (_, _) => { }));
            var linkWindow = new Window { Width = 800, Height = 200, FontFamily = Ui.InterfaceFont, Content = linkPreview };
            linkWindow.Show(); Dispatcher.UIThread.RunJobs(); linkWindow.UpdateLayout();
            var paragraph = linkPreview.GetLogicalDescendants().OfType<SelectableTextBlock>().Single();
            var link = (Button)paragraph.Inlines!.OfType<InlineUIContainer>().Single().Child;
            var label = (TextBlock)link.Content!;
            var baseline = label.TranslatePoint(default, paragraph)!.Value.Y + label.TextLayout.TextLines[0].Baseline;
            Require(Math.Abs(baseline - paragraph.TextLayout.TextLines[0].Baseline) < 1,
                $"Markdown link baseline differs from surrounding text at font size {size}: {baseline}/{paragraph.TextLayout.TextLines[0].Baseline}.");
            linkWindow.Close();
        }
        foreach (var (size, prefix) in new[] { (14d, "- "), (24d, "- "), (14d, "1. "), (24d, "1. ") })
        {
            using var listPreview = new MarkdownPreview(prefix + string.Join(' ', Enumerable.Repeat("wrapped list content", 12)),
                "list.md", MarkdownContexts.For(host, new Preferences { FontSize = size }, (_, _) => { }));
            var listWindow = new Window { Width = 360, Height = 250, Content = listPreview };
            listWindow.Show(); Dispatcher.UIThread.RunJobs(); listWindow.UpdateLayout();
            var item = (Grid)((StackPanel)((StackPanel)listPreview.Content!).Children.Single()).Children.Single();
            var marker = (TextBlock)item.Children[0];
            var itemText = ((StackPanel)item.Children[1]).Children.OfType<SelectableTextBlock>().Single();
            Require(itemText.Bounds.Height > itemText.LineHeight * 2 &&
                Math.Abs(marker.TranslatePoint(default, item)!.Value.Y - itemText.TranslatePoint(default, item)!.Value.Y) < 1 &&
                marker.FontSize == itemText.FontSize,
                "Wrapped Markdown list marker does not align with the first text line.");
            listWindow.Close();
        }
        using (var scrollingPreview = new MarkdownPreview(string.Join("\n\n", Enumerable.Range(0, 40).Select(index => $"Paragraph {index}: scrollable Markdown content.")),
            "README.md", MarkdownContexts.For(host, store.Data.Preferences, (_, _) => { })))
        {
            var scrollingWindow = new Window { Width = 500, Height = 250, Content = scrollingPreview };
            scrollingWindow.Show(); Dispatcher.UIThread.RunJobs(); scrollingWindow.UpdateLayout();
            scrollingWindow.MouseWheel(Center(scrollingWindow, scrollingPreview), new Vector(0, -3));
            Dispatcher.UIThread.RunJobs(); scrollingWindow.UpdateLayout();
            Require(scrollingPreview.Extent.Height > scrollingPreview.Viewport.Height && scrollingPreview.Offset.Y > 0,
                "Mouse-wheel input did not scroll the Markdown preview.");
            scrollingWindow.Close();
        }
        File.WriteAllText(Path.Combine(root, "SPEC.md"), "---\nid: ui-smoke-goal\ntitle: Project goal\ntype: product-goal\n---\n# Goal\n");
        File.WriteAllText(Path.Combine(root, "src", "SPEC.md"), "---\nid: ui-smoke-architecture\ntitle: Architecture — components\nparent: ui-smoke-goal\ntype: module-design\n---\n# Architecture\n");
        Directory.CreateDirectory(Path.Combine(root, "earlier-fixture"));
        File.WriteAllText(Path.Combine(root, "earlier-fixture", "architecture.md"), "---\nid: architecture\ntitle: Separate architecture fixture\ntype: task-spec\n---\n# Fixture\n");
        File.WriteAllText(Path.Combine(root, "independent.md"), "---\nid: independent-leaf\ntype: task-spec\ntitle: An independent leaf\n---\n# Independent\n");
        var window = new WorkbenchWindow(host, root, store, E2E.E2eTerminals.Plain);
        window.Width = 1352; window.Height = 848;
        window.Show();
        Pump(() => window.WorkspaceMounted && window.Layout.Tools.Any(tool => tool.Id == DockState.ReviewTool), "The Git workspace did not mount.");
        Pump(() => window.GetLogicalDescendants().OfType<DrawnTree>().Any(tree => tree.Name == "SpecsTree"), "The spec dialect's Specs panel did not mount.");
        Pump(() => Find<DrawnTree>(window, "SpecsTree").Roots.Any(item => Equals(item.Tag, "SPEC.md") &&
            item.Children.Any(child => Equals(child.Tag, "src/SPEC.md"))), "Spec hierarchy did not render.");
        var specRoots = Find<DrawnTree>(window, "SpecsTree").Roots.ToArray();
        Require(Array.FindIndex(specRoots, item => Equals(item.Tag, "independent.md")) < Array.FindIndex(specRoots, item => Equals(item.Tag, "SPEC.md")) &&
            specRoots.Single(item => Equals(item.Tag, "independent.md")).Children.Count == 0,
            "An independent leaf sorts before the project hierarchy without hiding it.");
        {
            var specs = Find<DrawnTree>(window, "SpecsTree");
            var panel = (Control)specs.GetVisualParent()!;
            var rootItem = specRoots.Single(item => Equals(item.Tag, "SPEC.md"));
            var nested = rootItem.Children.Single(item => Equals(item.Tag, "src/SPEC.md"));
            var rootLabel = E2E.E2eWorkspace.TreeRow(specs, rootItem.Id);
            var nestedLabel = E2E.E2eWorkspace.TreeRow(specs, nested.Id);
            var rootIcon = rootLabel.Child!;
            var nestedIcon = nestedLabel.Child!;
            double X(Visual visual) => visual.TranslatePoint(default, panel)!.Value.X;
            Require(Math.Abs(X(rootIcon) - 28) <= 1 && X(nestedIcon) - X(rootIcon) == 12,
                "Spec icons retain the row inset and each level indents 12px.");
        }
        var controls = window.GetLogicalDescendants().OfType<Control>().Distinct().ToArray();
        Require(controls.Length > 100, "UI was flattened.");
        Require(Find<Control>(window, "ProjectsPanel").Bounds.Width > 200, "Projects geometry differs.");
        Require(Find<Control>(window, "ReviewPanel").Bounds.Width > 300, "Review geometry differs.");
        var projectTab = Find<Button>(window, "Tab_projects");
        var projectLabel = window.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "PaneTitle" && text.Text == "Projects");
        Require(projectTab.Bounds.Size == new Size(32, 32) && projectLabel.FontWeight == Ui.InterfaceWeight,
            "A tool's rail entry or its pane title differs from the reference.");
        {
            var pressPoint = projectTab.TranslatePoint(new Point(projectTab.Bounds.Width / 2, projectTab.Bounds.Height / 2), window)!.Value;
            window.MouseDown(pressPoint, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            var presenter = projectTab.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(item => item.Name == "PART_ContentPresenter");
            var pressed = projectTab.Classes.Contains(":pressed");
            var tinted = presenter.Background is ISolidColorBrush { Color.A: > 0 };
            var scaled = projectTab.RenderTransform is { Value.IsIdentity: false };
            // Released away from the entry, so the pressed (shown) entry does not fold its pane.
            window.MouseUp(pressPoint + new Vector(0, 400), MouseButton.Left); Dispatcher.UIThread.RunJobs();
            Require(pressed && !tinted && !scaled, $"Holding a tab must neither tint nor shrink it: pressed={pressed} background={presenter.Background} transform={projectTab.RenderTransform}.");
        }
        Require(Find<Grid>(window, "ProjectRow").Bounds.Height == 28,
            "Project row does not match the reference height.");
        var workspaceRows = Find<StackPanel>(window, "ProjectWorkspaces");
        Click(window, Find<Button>(window, "ProjectExpand"));
        Require(!workspaceRows.IsEffectivelyVisible && Equals(ToolTip.GetTip(Find<Button>(window, "ProjectExpand")), "Expand project"),
            "Collapsing a project did not hide its workspaces.");
        Require(Find<Button>(window, "ProjectExpand").IsFocused, "Project collapse lost keyboard focus.");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Dispatcher.UIThread.RunJobs();
        Require(workspaceRows.IsEffectivelyVisible && Equals(ToolTip.GetTip(Find<Button>(window, "ProjectExpand")), "Collapse project"),
            "Keyboard project expansion did not restore its workspaces.");
        Capture(window, "prototype-empty-headless.png");
        var specNode = Find<DrawnTree>(window, "SpecsTree").Roots.Single(item => Equals(item.Tag, "SPEC.md"));
        var child = specNode.Children.Single(item => Equals(item.Tag, "src/SPEC.md"));
        Require(child.Text == "Architecture · components", "Spec titles must compact spaced em dashes to middle dots.");
        // The entry already pressed would fold its pane.
        if (Find<ToggleButton>(window, "Tab_plugin_spec-dialect_specs").IsChecked != true) Click(window, Find<Button>(window, "Tab_plugin_spec-dialect_specs"));
        window.UpdateLayout();
        var specHeader = E2E.E2eWorkspace.TreeRow(Find<DrawnTree>(window, "SpecsTree"), specNode.Id);
        Require(!specHeader.RoleVisible && specNode.Role == "PRODUCT GOAL", "Spec type must initially be hidden.");
        window.MouseMove(Center(window, specHeader)); Dispatcher.UIThread.RunJobs();
        Require(specHeader.RoleVisible, "Spec type must be shown while hovering the row.");
        Click(window, specHeader);
        Pump(() => window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs)
            .Any(tab => tab.Path == "SPEC.md" && tab.Preview), "Single-clicking a spec did not preview its Markdown.");

        // Rail entries are a toolbar's toggle buttons: toggling the unchecked one shows its tool.
        var filesPeer = ControlAutomationPeer.CreatePeerForElement(Find<Button>(window, "Tab_files"))!;
        Require(filesPeer.GetAutomationControlType() == AutomationControlType.Button && filesPeer.GetName() == "Files" &&
            ((IToggleProvider)filesPeer).ToggleState == ToggleState.Off, "A tool's rail entry lacks accessible identity or pressed state.");
        ((IToggleProvider)filesPeer).Toggle();
        Dispatcher.UIThread.RunJobs();
        filesPeer = ControlAutomationPeer.CreatePeerForElement(Find<Button>(window, "Tab_files"))!;
        Require(((IToggleProvider)filesPeer).ToggleState == ToggleState.On &&
            window.Layout.State.Groups.Any(group => window.Layout.Selected(group.Id)?.Id == "files"),
            "Activating a rail entry did not show its tool and press it.");
        // The entry's frame paints its check; the toggle button's own checked fill stays clear.
        window.UpdateLayout();
        Require(Find<ToggleButton>(window, "Tab_files").GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .First(presenter => presenter.Name == "PART_ContentPresenter").Background is ISolidColorBrush { Color.A: 0 },
            "A checked rail entry must not paint the toggle button's checked fill.");
        var uncheckedEntry = window.GetLogicalDescendants().OfType<ToggleButton>().First(entry => entry.Classes.Contains("rail-entry") && entry.IsChecked != true);
        window.MouseMove(Center(window, uncheckedEntry)); Dispatcher.UIThread.RunJobs();
        Require(uncheckedEntry.IsPointerOver && uncheckedEntry.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .First(presenter => presenter.Name == "PART_ContentPresenter").Background is ISolidColorBrush { Color.A: 0 },
            "Hovering an unchecked rail entry must not paint the toggle button's hover fill.");
        window.MouseMove(new Point(window.Bounds.Width - 2, window.Bounds.Height - 2)); Dispatcher.UIThread.RunJobs();
        Require(Find<DrawnTree>(window, "FilesTree").Items.Count >= 3, "File tree is empty.");
        var filesTree = Find<DrawnTree>(window, "FilesTree");
        var readmeNode = filesTree.Rows.Single(item => item.Tag is Tereditor.Host.Abstractions.ProjectFile { Path: "README.md" });
        var readmeRow = E2E.E2eWorkspace.TreeRow(filesTree, readmeNode.Id);
        Click(window, readmeRow);
        var selectedFileRow = filesTree.ContainerFromItem(readmeNode)!.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
        Require(readmeRow.Bounds.Height == 24 && selectedFileRow.Background is SolidColorBrush selectedFill && selectedFill.Color == Ui.Hover.Color,
            "Selected file rows retain their 24px height and muted fill.");
        Pump(() => window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs)
            .Any(tab => tab.Path == "README.md" && tab.Preview), "File-tree click did not open its preview.");
        var primary = window.Layout.State.Center.Leaves().Single();
        Require(window.Layout.Selected(primary)?.Preview == true, "File preview slot failed.");
        var previewTab = Find<Button>(window, "Tab_markdown_README.md");
        var previewTitle = previewTab.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Text == "README.md");
        Require(previewTitle.FontSize == 14 && previewTitle.FontStyle == FontStyle.Italic && !previewTitle.ClipToBounds &&
            previewTitle.Bounds.Height < previewTab.Bounds.Height,
            "Italic preview label does not fit within its fixed-height tab.");
        var preview = Find<MarkdownPreview>(window, "MarkdownPreview");
        Require(preview.Document.Any(block => block is HeadingBlock) && preview.Document.Any(block => block is Table), "Markdown blocks were not parsed.");
        Require(preview.GetLogicalDescendants().OfType<SelectableTextBlock>().Any(), "Markdown text is not selectable.");
        var markdownBody = (StackPanel)preview.Content!;
        var headingFrame = (Border)markdownBody.Children[0];
        var headingText = (SelectableTextBlock)headingFrame.Child!;
        var paragraphText = (SelectableTextBlock)markdownBody.Children[1];
        Require(headingText.FontSize == 24 && headingText.LineHeight == 30 &&
            headingFrame.Margin.Bottom == 12 && paragraphText.Margin.Top == 0 &&
            double.IsNaN(paragraphText.LineHeight),
            "Markdown heading typography, adjacent spacing or natural linked-paragraph height differs from the reference.");
        var tabPoint = Center(window, Find<Button>(window, "Tab_markdown_README.md"));
        for (var click = 0; click < 2; click++)
        {
            window.MouseDown(tabPoint, MouseButton.Right); window.MouseUp(tabPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Find<Button>(window, "Tab_markdown_README.md").ContextMenu!.Close();
        }
        Require(window.Layout.Selected(primary)?.Preview == true,
            "Double right-clicking a preview must open its menu without keeping it.");
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(Application.Current!.PlatformSettings!.GetDoubleTapTime(PointerType.Mouse) + TimeSpan.FromMilliseconds(10));
        // The double clicks below are stamped (E2eWorkspace.StampedClick): the first click's open runs on the UI thread, which a loaded
        // runner stretched past the double-tap time once, so the second press counted as a new single click.
        var stamped = E2E.E2eWorkspace.HeadlessTimestamp(window);
        E2E.E2eWorkspace.StampedClick(window, tabPoint, stamped);
        E2E.E2eWorkspace.StampedClick(window, tabPoint, stamped + 2);
        window.UpdateLayout();
        Require(window.Layout.Selected(primary)?.Preview == false &&
            Find<Button>(window, "Tab_markdown_README.md").GetLogicalDescendants().OfType<TextBlock>()
                .Single(text => text.Text == "README.md").FontStyle == FontStyle.Normal,
            "Double-clicking a preview tab did not keep it and remove italic styling.");
        window.Layout.Close(primary, window.Layout.Selected(primary)!.Id);
        Await(window.OpenDocumentAsync("README.md"));
        Await(window.OpenDocumentAsync("hello.txt", true));
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Thread.Sleep(Application.Current!.PlatformSettings!.GetDoubleTapTime(PointerType.Mouse) + TimeSpan.FromMilliseconds(10));
        var inactivePreviewTab = Find<Button>(window, "Tab_markdown_README.md");
        tabPoint = Center(window, inactivePreviewTab);
        stamped = E2E.E2eWorkspace.HeadlessTimestamp(window);
        E2E.E2eWorkspace.StampedClick(window, tabPoint, stamped);
        Require(ReferenceEquals(inactivePreviewTab, Find<Button>(window, "Tab_markdown_README.md")),
            "Selecting a tab replaced its input target before the second click.");
        E2E.E2eWorkspace.StampedClick(window, tabPoint, stamped + 2);
        Require(window.Layout.Selected(primary) is { Path: "README.md", Preview: false },
            $"Double-clicking an inactive preview did not select and keep it: selected {window.Layout.Selected(primary)?.Path} (preview {window.Layout.Selected(primary)?.Preview}), tabs " +
            string.Join(", ", window.Layout.Tabs(primary).Select(tab => $"{tab.Path}{(tab.Preview ? " (preview)" : "")}")) + ".");
        window.Layout.Close(primary, window.Layout.Tabs(primary).Single(tab => tab.Path == "README.md").Id);
        window.Layout.Close(primary, window.Layout.Tabs(primary).Single(tab => tab.Path == "hello.txt").Id);
        Await(window.OpenDocumentAsync("README.md"));
        Await(window.OpenDocumentAsync("hello.txt"));
        Require(window.Layout.Tabs(primary).Count == 1, "Preview did not replace.");
        Await(window.OpenDocumentAsync("README.md", true));
        Require(window.Layout.Tabs(primary).Count == 2, "Kept tab missing.");
        Capture(window, "prototype-markdown.png");

        var filesGroup = window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == "files")).Id;
        // Hide folds the pane onto its rail: it keeps no interior strip and focus moves to its pressed entry's place.
        Click(window, Find<Button>(window, "HidePane_" + filesGroup));
        var restore = Find<Button>(window, "Tab_files");
        Require(window.Layout.Group(filesGroup).Folded && restore.IsFocused && restore.Tag is null &&
            !window.GetLogicalDescendants().OfType<Grid>().Any(grid => grid.Name == "GroupHeader_" + filesGroup),
            "Hiding a side pane must fold it onto its rail, move focus to its entry and keep no interior strip.");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Require(!window.Layout.Group(filesGroup).Folded && Find<Grid>(window, "GroupHeader_" + filesGroup).IsFocused &&
            Find<ToggleButton>(window, "Tab_files").IsChecked == true,
            "Keyboard activation of the entry did not unfold its pane and return focus to it.");
        window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Find<Button>(window, "Tab_files").Focus();
        window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null); Dispatcher.UIThread.RunJobs();
        Require(Find<Button>(window, "Tab_plugin_spec-dialect_specs").IsFocused, "Arrow keys must rove between a rail's entries.");
        var originalFocus = window.Layout.View.FocusedGroup;
        window.KeyPress(Key.F6, RawInputModifiers.Control, PhysicalKey.F6, null); Dispatcher.UIThread.RunJobs();
        window.KeyPress(Key.F6, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.F6, null); Dispatcher.UIThread.RunJobs();
        Require(window.Layout.View.FocusedGroup == originalFocus, "Reverse group traversal did not return to its starting pane.");

        // Cancelled pointer gestures must preserve the original placement and epoch.
        var surface = Find<DockSurface>(window, "WorkspaceWorkbench");
        var source = Find<Button>(window, "Tab_files");
        var point = Center(window, source);
        var epoch = window.Layout.Epoch;
        var originalGroup = window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == "files")).Id;
        window.MouseDown(point, MouseButton.Left);
        window.MouseMove(point + new Vector(30, 40));
        Dispatcher.UIThread.RunJobs();
        Require(surface.IsDragging, "Pointer drag did not start.");
        Await(window.RefreshAsync());
        Require(surface.IsDragging && window.Layout.Epoch == epoch, "Host refresh canceled a drag draft.");
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        window.MouseUp(point + new Vector(30, 40), MouseButton.Left);
        Require(!surface.IsDragging && window.Layout.Epoch == epoch &&
            window.Layout.Group(originalGroup).Tools.Any(tab => tab.Id == "files"), "Escape changed the source.");

        // Move a tool to the Projects tab strip, then verify a single canonical placement.
        source = Find<Button>(window, "Tab_files");
        var projects = Find<Button>(window, "Tab_projects");
        var from = Center(window, source);
        var to = projects.TranslatePoint(new Point(projects.Bounds.Width - 2, 16), window)!.Value;
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Vector(10, 10));
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var projectsGroup = window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == "projects"));
        Require(projectsGroup.Tools.Any(tab => tab.Id == "files"), "Pointer drop did not join the pane.");
        Require(window.Layout.State.Groups.SelectMany(group => group.Tools).Count(tab => tab.Id == "files") == 1, "Pointer drop copied a tool.");

        Click(window, Find<Button>(window, "Tab_projects"));
        window.UpdateLayout();
        source = Find<Button>(window, "Tab_markdown_README.md");
        var centerPanel = Find<Control>(window, "CenterPanel");
        from = Center(window, source);
        to = centerPanel.TranslatePoint(new Point(centerPanel.Bounds.Width - 6, centerPanel.Bounds.Height / 2), window)!.Value;
        window.MouseDown(from, MouseButton.Left); window.MouseMove(from + new Vector(10, 10));
        window.MouseMove(to); window.MouseUp(to, MouseButton.Left); Dispatcher.UIThread.RunJobs();
        Require(window.Layout.State.Center.IsLeaf, "A pointer drop on the main column's edge must not split it.");
        Require(window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Count(tab => tab.Path == "README.md") == 1,
            "A refused center drop duplicated a document.");

        window.UpdateLayout();
        var separator = window.GetLogicalDescendants().OfType<ResizeHandle>().First(handle => handle.Bounds.Height > 400);
        var originalWidth = window.Layout.State.LeftWidth;
        from = Center(window, separator); epoch = window.Layout.Epoch;
        window.MouseDown(from, MouseButton.Left); window.MouseMove(from + new Vector(30, 0));
        Require(separator.IsActive, "Resize draft did not start.");
        Await(window.RefreshAsync());
        Require(separator.IsActive && window.Layout.Epoch == epoch, "Host refresh canceled a resize draft.");
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(from + new Vector(30, 0), MouseButton.Left); Dispatcher.UIThread.RunJobs();
        Require(window.Layout.State.LeftWidth == originalWidth && window.Layout.Epoch == epoch, "Escape committed resize geometry.");
        var leftSeparator = Find<ResizeHandle>(window, "leftSeparator");
        var originalRightWidth = window.Layout.State.RightWidth;
        leftSeparator.Focus();
        window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Dispatcher.UIThread.RunJobs();
        Require(window.Layout.State.LeftWidth > originalWidth && window.Layout.State.RightWidth == originalRightWidth,
            "Keyboard side resize failed after initial arrange.");

        window.Preferences.ThemeMode = "fixed";
        var settings = new SettingsView(window, () => { });
        window.ShowInOverlay(settings);
        settings.ShowSection("Appearance");
        Dispatcher.UIThread.RunJobs();
        Capture(window, "prototype-settings.png");
        var light = Find<Button>(settings, "Theme_light");
        // The navigation column is 224 less its 1 px border; a scroll bar that does not hide takes its width only while the list overflows.
        var appearance = Find<Button>(settings, "Settings_Appearance");
        var navigationScroll = Find<ScrollViewer>(settings, "SettingsNavigationScroll");
        var navigationBar = navigationScroll.GetVisualDescendants().OfType<ScrollBar>().Single(bar => bar.Orientation == Orientation.Vertical);
        var overflows = navigationScroll.Extent.Height > navigationScroll.Viewport.Height + .5;
        Require(light.Bounds.Width > 500 && appearance.Bounds.Width == navigationScroll.Viewport.Width - 24 &&
            navigationScroll.Viewport.Width + (overflows ? navigationBar.Bounds.Width : 0) == 223 && navigationBar.IsVisible == overflows,
            $"Settings rows did not fill their reference columns: theme row {light.Bounds.Width}, navigation row {appearance.Bounds.Width}; " +
            $"navigation viewport {navigationScroll.Viewport}, extent {navigationScroll.Extent}, scroll bar visible {navigationBar.IsVisible}, width {navigationBar.Bounds.Width}.");
        Click(settings, light);
        Pump(() => store.Data.Preferences.Theme == "light", "Settings theme did not save.");
        settings.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Require(!settings.IsVisible, "Escape did not close settings.");
        var reloaded = new ProfileStore(Path.Combine(root, ".profile"));
        Require(reloaded.OpenState().Current.Settings.Theme == "light" && LayoutSession.IsValid(reloaded.Data.Windows[0].Layout), "Profile restore failed.");
        var other = root + "-other"; Directory.CreateDirectory(other); File.WriteAllText(Path.Combine(other, "note.md"), "# Other project");
        File.WriteAllText(Path.Combine(other, ".git"), "gitdir: " + Path.Combine(other, "nonexistent-git-directory"));
        var frameIds = window.Layout.State.Groups.Select(group => group.Id).ToArray();
        Await(window.OpenProjectAsync(other));
        Require(window.WorkspaceRoot == other && window.Layout.State.Groups.Select(group => group.Id).SequenceEqual(frameIds), "Project switch rewrote the frame.");
        Await(window.OpenProjectAsync(root));
        Require(window.Layout.State.Workspaces[root].Documents.Values.SelectMany(tabs => tabs).Any(tab => tab.Path == "README.md"), "Project switch lost tabs.");
        window.Close();
        var restored = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(root)), root,
            new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        restored.Show();
        Pump(() => restored.WorkspaceMounted && restored.GetLogicalDescendants().OfType<MarkdownPreview>().Any(),
            "Fresh process profile restoration left the document loading.");
        restored.ShowSettings();
        var liveSettings = restored.OpenSettingsViews.Single();
        var fontSize = liveSettings.GetLogicalDescendants().OfType<NumericUpDown>().Single();
        fontSize.Value = 24;
        Dispatcher.UIThread.RunJobs(); restored.UpdateLayout();
        Require(restored.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("dock-tab-title"))
            .All(text => text.FontSize == 14 && text.Bounds.Height < 32),
            "Changing content font size enlarged labels beyond the fixed tab header.");
        fontSize.Value = 14;
        liveSettings.ShowSection("Editor");
        {
            // Small-number fields are as wide as their digits plus stepper and padding and end on the row's right edge.
            liveSettings.UpdateLayout();
            foreach (var name in new[] { "EditorSize", "EditorTabWidth" })
            {
                var spin = Find<NumericUpDown>(liveSettings, name);
                var limit = SettingsView.DigitFieldWidth(spin, 24);
                Require(spin.Bounds.Width > 0 && spin.Bounds.Width <= limit + 0.5 && spin.Bounds.Width < 120, name + " is wider than its digits plus stepper: " + spin.Bounds.Width);
                var row = spin.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("settings-row"));
                var edge = spin.TranslatePoint(new Avalonia.Point(spin.Bounds.Width, 0), row)!.Value.X;
                Require(Math.Abs(edge - (row.Bounds.Width - row.Padding.Right - row.BorderThickness.Right)) < 1, name + " does not end on the row's right edge: " + edge + " vs " + row.Bounds.Width);
            }
            var languageInput = new NumericUpDown { Maximum = 2147483647 };
            Require(SettingsView.DigitFieldWidth(languageInput, 24) > 120, "A large-value field must keep a width fitting its digits.");
            // The zoom checkbox goes through the host and reaches the editors; a line-width row keeps every label whole at a narrow width.
            var zoomBox = Find<CheckBox>(liveSettings, "EditorZoomGestures");
            Require(zoomBox.IsChecked == true && Tereditor.Scintilla.ScintillaEditor.ZoomGestures, "Zoom gestures start on.");
            zoomBox.IsChecked = false;
            Pump(() => !Tereditor.Scintilla.ScintillaEditor.ZoomGestures, "Turning zoom gestures off did not reach the editors.");
            zoomBox.IsChecked = true;
            Pump(() => Tereditor.Scintilla.ScintillaEditor.ZoomGestures, "Turning zoom gestures on did not reach the editors.");
            foreach (var kind in new[] { "FileLineWidthControl", "MarkdownLineWidthControl" })
            {
                var rowControl = Find<Control>(liveSettings, kind);
                // A fixed width makes the parent's own layout pass produce the narrow layout; a manual Measure/Arrange is undone by it.
                rowControl.Width = 320; rowControl.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                liveSettings.UpdateLayout();
                var labels = rowControl.GetVisualDescendants().OfType<TextBlock>().Where(text => !string.IsNullOrEmpty(text.Text)).ToList();
                Require(labels.Count >= 4, kind + " lost its labels.");
                foreach (var label in labels)
                {
                    var origin = label.TranslatePoint(default, rowControl)!.Value;
                    Require(label.Bounds.Height >= label.FontSize && (label.TextWrapping != TextWrapping.NoWrap || label.TextTrimming == Avalonia.Media.TextTrimming.None || label.DesiredSize.Width <= label.Bounds.Width + 0.5) && origin.X >= 0 && origin.X + label.Bounds.Width <= 320.5 && (label.Bounds.Width >= label.DesiredSize.Width - 0.5),
                        $"{kind}: the label \"{label.Text}\" is clipped at a narrow width ({origin.X}+{label.Bounds.Width} of 320).");
                }
                var switchAt = Find<Switch>(rowControl, kind.Replace("Control", "Bounded")).TranslatePoint(default, rowControl)!.Value;
                var inputAt = Find<TextBox>(rowControl, kind.Replace("Control", "Input")).TranslatePoint(default, rowControl)!.Value;
                Require(switchAt.Y < inputAt.Y || switchAt.X < inputAt.X, kind + ": the switch comes before the number.");
                rowControl.ClearValue(Layoutable.WidthProperty); rowControl.ClearValue(Layoutable.HorizontalAlignmentProperty);
            }
        }
        var previewWidth = ((StackPanel)Find<MarkdownPreview>(restored, "MarkdownPreview").Content!).MaxWidth;
        var markdownWidth = Find<TextBox>(liveSettings, "MarkdownLineWidthInput");
        markdownWidth.Text = "60";
        markdownWidth.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        double PreviewWidth() { restored.UpdateLayout(); return ((StackPanel)Find<MarkdownPreview>(restored, "MarkdownPreview").Content!).MaxWidth; }
        // Measured against the width itself: the preview may still be at the font size chosen a moment ago.
        Require(previewWidth > 0, "The Markdown preview has no line width.");
        Pump(() => Math.Abs(PreviewWidth() - LineWidths.Markdown(60, true, 14)) < 0.5,
            "Line-width settings did not update the mounted Markdown preview.");
        var bounded = Find<Switch>(liveSettings, "MarkdownLineWidthBounded");
        Click(liveSettings, bounded);
        Pump(() => double.IsPositiveInfinity(PreviewWidth()), "Disabling bounded line width did not update the preview.");
        var savedProfile = new ProfileStore(Path.Combine(root, ".profile"));
        var savedAppearance = savedProfile.Data.Preferences;
        var savedShared = savedProfile.OpenState().Current.Settings;
        Require(savedAppearance.FontSize == 14 && savedShared.MarkdownLineWidth == 60 && !savedShared.MarkdownLineWidthBounded,
            "Live settings changes were not persisted.");
        liveSettings.Close();
        restored.Close();
        var blockedProfile = Path.Combine(root, "blocked-profile");
        var invalidProfile = Path.Combine(root, "invalid-profile");
        Directory.CreateDirectory(invalidProfile);
        File.WriteAllText(Path.Combine(invalidProfile, "profile.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                Projects = new string?[] { null, "relative", "\0", root },
                LastProject = "\0",
                GitSelections = new Dictionary<string, object?>
                {
                    ["relative"] = null,
                    [root] = new { Target = "\0", Scope = "Commit", Commit = new { Sha = "invalid", ShortSha = "invalid", Subject = "", Author = "", CommittedAt = "" } }
                }
            }));
        var normalized = new ProfileStore(invalidProfile);
        Require(normalized.OpenState().Current.Projects.SequenceEqual([root]) && normalized.Data.Windows[0].LastProject.Length == 0,
            "Invalid recent-project paths survived profile restoration.");
        Require(normalized.Data.GitSelections.Count == 1 && normalized.Data.GitSelections[root] is { Target: "", Scope: "All changes", Commit: null },
            "Malformed Git query state survived profile restoration.");
        File.WriteAllText(blockedProfile, "A file cannot be used as a profile directory.");
        var unsaved = new WorkbenchWindow(new ProjectServices(root), root, new ProfileStore(blockedProfile), E2E.E2eTerminals.Plain);
        unsaved.Show(); Pump(() => unsaved.WorkspaceMounted, "Read-only profile prevented project opening.");
        var saveError = Find<TextBlock>(unsaved, "WorkspaceError");
        Require(saveError.IsVisible && saveError.Text?.Contains("could not be saved", StringComparison.Ordinal) == true,
            "Profile save failure was silently hidden.");
        unsaved.Close();
    }

    private static void Capture(Control view, string path)
    {
        using var frame = TopLevel.GetTopLevel(view)!.CaptureRenderedFrame();
        Require(frame is not null, "No rendered screenshot.");
        frame!.Save(CheckRoot.Artifact(path), PngBitmapEncoderOptions.Default);
    }
}