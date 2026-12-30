using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.ClaudeCode.Host.ClaudeConfig;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class ClaudeCodeChecks
{
    private static readonly string ScratchProbe = Path.Combine(Path.GetTempPath(), "tereditor-scratch-probe");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class IsolatedEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> previous = [];
        public IsolatedEnvironment(string directory)
        {
            foreach (var (name, path) in new Dictionary<string, string>
            {
                ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home"),
                ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state"),
                [AgentSessionOwnership.DirectoryVariable] = Path.Combine(directory, "agent-sessions"),
                [ClaudeCodeContract.ScratchVariable] = ScratchProbe,
                [ClaudeCodeContract.PluginDirectoryVariable] = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin")
            })
            {
                previous[name] = Environment.GetEnvironmentVariable(name);
                Directory.CreateDirectory(path);
                Environment.SetEnvironmentVariable(name, path);
            }
            // Checks run from a terminal tereditor started Claude in inherit its launch switch; the shells they start must not.
            previous[ClaudeLaunch.AgentViewVariable] = Environment.GetEnvironmentVariable(ClaudeLaunch.AgentViewVariable);
            Environment.SetEnvironmentVariable(ClaudeLaunch.AgentViewVariable, null);
        }
        public void Dispose()
        {
            foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class Terminals(TerminalRef terminal) : IPluginTerminalSeams
    {
        public Func<TerminalRef, IReadOnlyDictionary<string, string>>? EnvironmentContributor { get; set; }
        public Func<TerminalRef, CancellationToken, ValueTask>? EnvironmentPreparer { get; set; }
        public Action<TerminalEvent>? Lifecycle { get; set; }
        public Func<TerminalRef, TerminalPrefill?>? RevivePrefill { get; set; }
        public Func<TerminalRef, TerminalPrefill, Action?>? ReviveGate { get; set; }
        public Action<string, TerminalRef?>? SessionClosed { get; set; }
        public string Token(TerminalRef owner) => "claude-fixture-token";
        public TerminalRef? ForToken(string token) => token == "claude-fixture-token" ? terminal : null;
        public void Write(TerminalRef owner, string data) { }
        public IReadOnlyList<TerminalProcess> List() => [];
        public string? WorkspaceForProcess(int pid) => pid == Environment.ProcessId ? terminal.WorkspaceId : null;
    }

    /// <summary>The running spinner turns through a style animation on the composition thread, with no timer to start or stop.</summary>
    private static void Spinner()
    {
        var spinner = new ClaudeSpinner();
        var window = new Window { Width = 100, Height = 100, Content = spinner };
        var arc = (Avalonia.Controls.Shapes.Arc)spinner.Child!;
        Require(spinner.Styles.Count == 1 && spinner.Styles[0] is Avalonia.Styling.Style { Animations.Count: 1 }, "The spinner's rotation is a style animation.");
        window.Show();
        try
        {
            static void Advance() { Thread.Sleep(25); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            E2eWorkspace.Until(() => { Advance(); return arc.RenderTransform is not null; });
            var first = arc.RenderTransform!.Value;
            E2eWorkspace.Until(() => { Advance(); return arc.RenderTransform!.Value != first; });
        }
        finally { window.Close(); }
    }

    public static void RunUi(string root)
    {
        var directory = Path.Combine(root, "claude-ui");
        using var environment = new IsolatedEnvironment(directory);
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false, pluginTerminals: !OperatingSystem.IsWindows());
        E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        var registry = app.Workbench.PluginLoader!.Registry;
        Require(!registry.Active.Contains("claude-code") && registry.LauncherList.All(launcher => launcher.Id != "claude"),
            "A disabled Claude plugin exposes neither launcher nor configuration controls.");
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", "{\"enabled\":true,\"command\":\"/usr/bin/false\"}")]));
        E2eWorkspace.Until(() => registry.Active.Contains("claude-code"));
        Spinner();
        AccountRowGap();
        ClaudeContextChecks.Ui();
        var launcherIcon = registry.LauncherList.Single(launcher => launcher.Id == "claude").CreateIcon!;
        var firstIcon = (ContentControl)launcherIcon(14, Tereditor.Plugins.UI.Kit.Ui.Accent);
        var secondIcon = (ContentControl)launcherIcon(20, Tereditor.Plugins.UI.Kit.Ui.TextBrush);
        Require(!ReferenceEquals(firstIcon, secondIcon) && firstIcon.Width == 14 && secondIcon.Width == 20,
            "Claude's launcher icon factory creates independently mountable controls at the requested size.");
        E2eWorkspace.Until(() => firstIcon.Content is Tereditor.Plugins.UI.Kit.SvgAsset && secondIcon.Content is Tereditor.Plugins.UI.Kit.SvgAsset);
        app.Window.Layout.NewTerminal(app.Center, "claude-keyboard-check");
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Any(view =>
            view.Launch.TabKey == "claude-keyboard-check" && view.Backend?.Started.IsCompletedSuccessfully == true));
        var terminalView = app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Single(view => view.Launch.TabKey == "claude-keyboard-check");
        var backend = (HostTerminal)terminalView.Backend!;
        E2eWorkspace.Until(() => terminalView.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeTerminalAccessory"));
        var accessory = terminalView.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeTerminalAccessory");
        var terminalRef = new TerminalRef(app.Root, "claude-keyboard-check");
        bool Marked()
        {
            var tabs = app.Window.GetLogicalDescendants().OfType<Button>().Where(button =>
                button.Name == "Tab_claude-keyboard-check" || button.Name == "WorkspaceTabPreview" && Equals(button.Tag, terminalRef.TabKey)).ToArray();
            return tabs.Length > 0 && tabs.All(button => button.GetLogicalDescendants().OfType<Control>().Any(control => Equals(control.Tag, "asset:claude.svg")));
        }
        Require(!Marked(), "A plain shell must not wear the Claude mark.");
        app.State!.SetTerminalAgent(terminalRef, new("claude", "/usr/bin/false"));
        E2eWorkspace.Until(() => backend.AgentNewline && Marked());
        E2eWorkspace.Until(() => terminalView.ChipSettings.IsVisible);
        var claudeLink = ((Panel)terminalView.BuildChipMenu()).Children.OfType<Button>().Single(item => item.Name == "TerminalChipSettingsLink");
        claudeLink.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any());
        Require(app.Window.OpenSettingsViews.Single().Section == "plugin:claude-code:claude-code", "The chip menu's link opens Claude Code's own Settings page.");
        app.Window.OpenSettingsViews.Single().Close();
        string[] Mentions(FileActionTarget target) => [.. registry.FileActionsFor(target).Where(offer => offer.PluginId == "claude-code").Select(offer => offer.Label)];
        E2eWorkspace.Until(() => Mentions(new(app.Root, "README.md", false)) is ["Mention file in Claude Code"]);
        Require(Mentions(new(app.Root, "README.md", false) { StartLine = 2, EndLine = 4 }) is ["Mention lines 2–4 in Claude Code"] &&
            Mentions(new(app.Root, "README.md", false) { StartLine = 7, EndLine = 7 }) is ["Mention line 7 in Claude Code"] &&
            Mentions(new(app.Root, "styles", true)) is ["Mention folder in Claude Code"] && Mentions(new(app.Root + "-other", "README.md", false)).Length == 0,
            "A workspace running Claude offers to reference a file, a folder or the selected lines in its prompt.");
        SubmittedPromptKeepsChanges(app);
        CloseTabClosesOnlyClaudesTabs(app);
        Require(ReferenceEquals(accessory, terminalView.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeTerminalAccessory")),
            "An agent-record update retains the accessory and its active picker state.");
        app.State.SetTerminalAgent(terminalRef, null);
        E2eWorkspace.Until(() => !backend.AgentNewline && !Marked() && Mentions(new(app.Root, "README.md", false)).Length == 0);
        var launcher = registry.LauncherList.Single(candidate => candidate.Id == "claude");
        var withImage = launcher.TerminalCommand(new() { InitialPrompt = "Explain this", Images = ["/tmp/quoted image.png"] });
        Require(withImage.Contains("Explain this", StringComparison.Ordinal) && withImage.Contains("Read the attached image: /tmp/quoted image.png", StringComparison.Ordinal),
            "Claude receives image-reading instructions along with its initial prompt.");
        var line = launcher.TerminalCommand(new() { Model = "opus", SystemPrompt = "Keep paths with spaces", InitialPrompt = "Draft the design" });
        Require(line.StartsWith("TEREDITOR_UI_LAUNCH=claude CLAUDE_CODE_DISABLE_AGENT_VIEW=true /usr/bin/false --append-system-prompt-file", StringComparison.Ordinal) &&
            line.Contains("--model opus", StringComparison.Ordinal) && line.Contains("'Draft the design'", StringComparison.Ordinal) &&
            line.Contains("--append-system-prompt 'Keep paths with spaces'", StringComparison.Ordinal), "The launcher composes flags, prompt file and quoted caller prompts once.");
        Require(launcher.Models!().Select(model => model.Id).SequenceEqual(["opus", "fable", "sonnet", "haiku"]), "The launcher offers the fork's four model aliases.");
        File.WriteAllText(Path.Combine(app.Root, "CLAUDE.md"), "# Project\n\n@AGENTS.md\n");
        File.WriteAllText(Path.Combine(app.Root, "AGENTS.md"), "# Imported\n\nrules\n");
        File.WriteAllText(Path.Combine(app.Root, "CLAUDE.local.md"), "# Local instructions with a long enough row\n");
        AgentPaneChecks.Show(app, "claude");
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeConfigPanel"));
        // The pane sits in the layout from the start, so it read the folder before these files existed: reading again is the user's refresh.
        AgentPaneChecks.PressRefresh(app, app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh"));
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeContextTotal"));
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_capabilities"));
        // The list is read from the host when the tab is shown; the row then holds one count button for the whole list.
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(control => control.Name == TereditorToolsRow.OpenName));
        var claudeTools = app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == TereditorToolsRow.OpenName);
        Require(System.Text.RegularExpressions.Regex.IsMatch(Avalonia.Automation.AutomationProperties.GetName(claudeTools)!, @"^([3-9]|\d\d+) tools…$"),
            "Claude capabilities count the host's tools, at least the three language tools: " + Avalonia.Automation.AutomationProperties.GetName(claudeTools));
        AgentPaneChecks.ReachHeaderHoldsButtons(app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeConfigPanel"));
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_context"));
        var contextButton = app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "AgentTab_context");
        // Back on the Context tab the button leaves the heading row for the title's row.
        AgentPaneChecks.RefreshSharesTitle(app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeConfigPanel"), "ClaudeConfigScope", "ClaudeConfigRefresh");
        var tabStrip = contextButton.GetVisualAncestors().OfType<ScrollViewer>().First();
        tabStrip.Width = 180;
        E2eWorkspace.Settle();
        var scrollBar = tabStrip.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
            .Single(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal);
        Require(!scrollBar.IsVisible && tabStrip.Extent.Width > tabStrip.Viewport.Width,
            "The narrow Claude surface strip keeps its button height without a visible scrollbar.");
        tabStrip.Offset = new(tabStrip.Extent.Width - tabStrip.Viewport.Width, 0);
        E2eWorkspace.Settle();
        var accountButton = app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "AgentTab_account");
        Require(tabStrip.Offset.X > 0 && accountButton.TranslatePoint(new(accountButton.Bounds.Width, 0), tabStrip)!.Value.X <= tabStrip.Bounds.Width,
            "The narrow Claude surface strip can scroll to its last button.");
        tabStrip.ClearValue(Control.WidthProperty);
        E2eWorkspace.Settle();
        // The fixture sits inside this checkout, so Claude's ancestor walk also lists the checkout's own files.
        Control? ContextRow(string name) => app.Window.GetLogicalDescendants().OfType<Control>().SingleOrDefault(control => control.Name == "ClaudeContextLayer" &&
            control.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.EndsWith("/project/" + name, StringComparison.Ordinal) == true));
        E2eWorkspace.Until(() => ContextRow("AGENTS.md") is not null);
        var connectors = ContextRow("AGENTS.md")!.GetLogicalDescendants().OfType<Control>().Where(control => control.Name == "ClaudeContextConnector").ToArray();
        Require(connectors.Length == 1 && Equals(connectors[0].Tag, "last") &&
            connectors[0].GetLogicalDescendants().OfType<Border>().Any(arm => arm.Height == 1),
            "An imported instruction file is joined to its parent by an elbow, not merely pushed right.");
        var hints = app.Window.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Name == "ClaudeContextHint").ToArray();
        Require(hints.Length == 1 && hints[0].Text == "Right-click to turn off tool/skill to save tokens",
            "The Context pane shows the right-click hint once, with its exact text.");
        var imported = ContextRow("AGENTS.md")!;
        E2eWorkspace.Settle(500);
        AgentPaneChecks.PressRefresh(app, app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh"));
        E2eWorkspace.Settle(500);
        Require(ReferenceEquals(imported, ContextRow("AGENTS.md")), "An unchanged Claude configuration read must retain its context rows.");
        var rows = ((Panel)imported.Parent!).Children;
        Require(rows[rows.IndexOf(imported) - 1].GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeContextStem"),
            "A file that imports another draws the stem its branch hangs from.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts: an imported instruction file is drawn as a branch of the file that pulled it in");
        // tereditor's own instructions are chosen section by section, never edited: ticking writes the project's disable-list.
        Control? Sections() => app.Window.GetLogicalDescendants().OfType<Control>().SingleOrDefault(control => control.Name == "InstructionSections");
        Control Popup() => ((Tereditor.Plugins.Agent.UI.InstructionSectionsView)Sections()!).SectionsPanel;
        CheckBox? SectionBox(string id) => Popup().GetLogicalDescendants().OfType<CheckBox>().SingleOrDefault(box => box.Name == "InstructionSectionCheckbox" && Equals(box.Tag, id));
        // They are one context entry with the PROJECT chip, not a launch-flag file row beside a separate card.
        E2eWorkspace.Until(() => Sections() is not null);
        Require(!app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name is "ClaudeLaunchFlagChip" ||
                control.Name == "ClaudeContextLayer" && control.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("tereditor-prompt", StringComparison.Ordinal) == true)) &&
            Sections()!.GetLogicalDescendants().OfType<Border>().Any(chip => chip.Name == "InstructionSectionsScopeChip" && Equals(chip.Tag, "project")) &&
            !Sections()!.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "SHARED WITH THE TEAM"),
            "tereditor's instructions are a single context entry with the PROJECT chip.");
        // The row is a button that counts its sections; the checkboxes live only in its dialog, never inline in the table.
        TextBlock SectionCount() => Sections()!.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "InstructionSectionsCount");
        Button SectionsRow() => Sections()!.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "InstructionSectionsToggle");
        var view = (Tereditor.Plugins.Agent.UI.InstructionSectionsView)Sections()!;
        E2eWorkspace.Until(() => SectionCount() is { IsEffectivelyVisible: true, Text: { } count } && count.EndsWith(" sections · Choose…", StringComparison.Ordinal));
        Require(!Sections()!.GetLogicalDescendants().OfType<CheckBox>().Any() && SectionsRow().Flyout is null && !view.IsOpen && DialogWindow.On(app.Window).Count == 0,
            "The entry is one compact row with a section count; its sections open in a dialog.");
        app.Click(SectionsRow());
        E2eWorkspace.Until(() => view.IsOpen && SectionBox("core.workspaces") is { IsChecked: true, IsEnabled: true, IsEffectivelyVisible: true });
        Require(!app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ClaudeSystemPromptEditPane") &&
            !Popup().GetLogicalDescendants().OfType<TextBox>().Any() &&
            Popup().GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("Changes apply to new sessions.", StringComparison.Ordinal) == true) &&
            Popup().GetLogicalDescendants().OfType<SelectableTextBlock>().Any(text => text.Text?.Contains(Path.Combine(".tereditor", "instructions.toml"), StringComparison.Ordinal) == true),
            "The dialog lists tereditor's sections with the shared file and the restart note, and offers no way to edit text.");
        // It is an in-window overlay dialog like the settings editor: no popover, a fixed title and Close, a body that scrolls in a short window.
        var sectionsDialog = DialogWindow.On(app.Window).OfType<DialogWindow>().Single();
        Require(sectionsDialog.InOverlay && sectionsDialog.Tag is "InstructionSectionsDialog" && sectionsDialog.Surface!.GetVisualAncestors().OfType<Avalonia.Controls.Primitives.Popup>().Count() == 0,
            "tereditor's instructions open as an overlay dialog, not a popover.");
        var normalHeight = app.Window.Height;
        app.Window.Height = 320;
        E2eWorkspace.Settle(200);
        var sectionsScroll = sectionsDialog.GetLogicalDescendants().OfType<ScrollViewer>().Single(viewer => viewer.Name == "DialogFieldsScroll");
        var sectionsClose = sectionsDialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "InstructionSectionsClose");
        Require(sectionsScroll.Extent.Height > sectionsScroll.Viewport.Height && sectionsClose.IsEffectivelyVisible &&
            sectionsClose.TranslatePoint(new Point(0, sectionsClose.Bounds.Height), app.Window)!.Value.Y <= app.Window.Bounds.Height,
            "A long list scrolls inside a short window and the Close button stays reachable.");
        app.Window.Height = normalHeight;
        E2eWorkspace.Settle(200);
        var instructionsFile = Path.Combine(app.Root, ".tereditor", "instructions.toml");
        SectionBox("core.workspaces")!.IsChecked = false;
        E2eWorkspace.Until(() => File.Exists(instructionsFile) && File.ReadAllText(instructionsFile).Contains("\"core.workspaces\"", StringComparison.Ordinal));
        E2eWorkspace.Until(() => SectionBox("core.workspaces") is { IsChecked: false, IsEnabled: true });
        DialogWindow.On(app.Window).OfType<DialogWindow>().Single().KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        E2eWorkspace.Until(() => !view.IsOpen && DialogWindow.On(app.Window).Count == 0 && SectionCount().Text?.EndsWith(" sections · 1 off · Choose…", StringComparison.Ordinal) == true);
        app.Click(SectionsRow());
        E2eWorkspace.Until(() => view.IsOpen && SectionBox("core.workspaces") is { IsEffectivelyVisible: true });
        // Each section is compact: no preview box and no visible identifier, only a summary that discloses the text.
        Require(!Popup().GetLogicalDescendants().OfType<Expander>().Any() &&
            !Popup().GetLogicalDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible && text.Text is "core.workspaces" or "Preview") &&
            Equals(ToolTip.GetTip(SectionBox("core.workspaces")!), "core.workspaces"),
            "A section shows no Preview control and keeps its identifier to the tooltip.");
        SelectableTextBlock SectionText() => Popup().GetLogicalDescendants().OfType<SelectableTextBlock>().Single(text => text.Name == "InstructionSectionText" && Equals(text.Tag, "core.workspaces"));
        Require(!SectionText().IsVisible, "A section's text starts hidden behind its summary.");
        app.Click(Popup().GetLogicalDescendants().OfType<ToggleButton>().Single(toggle => toggle.Name == "InstructionSectionDisclosure" && Equals(toggle.Tag, "core.workspaces")));
        E2eWorkspace.Settle();
        Require(SectionText().IsVisible && SectionText().Text?.Contains("`workspace_create`", StringComparison.Ordinal) == true,
            "A section's summary discloses its text read-only.");
        // A change made elsewhere (another view, or the file on disk read by the host) reaches the view through the broadcast.
        SectionBox("core.workspaces")!.IsChecked = true;
        E2eWorkspace.Until(() => File.ReadAllText(instructionsFile).Contains("disabled = []", StringComparison.Ordinal));
        E2eWorkspace.Until(() => SectionBox("core.workspaces") is { IsChecked: true });
        DialogWindow.On(app.Window).OfType<DialogWindow>().Single().Close();
        E2eWorkspace.Until(() => !view.IsOpen);
        File.Delete(instructionsFile);
        Console.WriteLine("PASS instruction sections view: one PROJECT row counting its sections, a dialog of compact checkboxes with disclosed text, toggles write .tereditor/instructions.toml");
        // The generated file itself opens read-only under a notice that points to the toggles, and the host refuses to save it.
        var promptPath = Path.Combine(GeneratedInstructions.StateDirectory(), ClaudeCodeContract.Id, "tereditor-prompt-claude.md");
        E2eWorkspace.Until(() => File.Exists(promptPath));
        var openPrompt = app.Window.OpenDocumentAsync(promptPath, true);
        E2eWorkspace.Until(() => openPrompt.IsCompleted); openPrompt.GetAwaiter().GetResult();
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Border>().Any(border => border.Name == "ReadOnlyNotice" && border.IsEffectivelyVisible &&
            border.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == GeneratedInstructions.Notice)));
        var promptRead = app.Host.ReadFileAsync(promptPath).AsTask();
        E2eWorkspace.Until(() => promptRead.IsCompleted);
        Require(promptRead.Result is { ReadOnly: true, ReadOnlyNotice: GeneratedInstructions.Notice }, "The host serves the generated instructions read-only with the notice.");
        var promptSave = app.Host.SaveFileAsync(new(app.Root, promptPath, promptRead.Result.Text, "my own instructions\n")).AsTask();
        E2eWorkspace.Until(() => promptSave.IsCompleted);
        Require(promptSave.Exception?.InnerException is UnauthorizedAccessException && File.ReadAllText(promptPath) == promptRead.Result.Text,
            "Saving the generated instructions is refused.");
        Console.WriteLine("PASS generated instructions open read-only with the tereditor notice and cannot be saved");
        foreach (var tab in app.Tabs.Where(tab => tab.Path == promptPath).ToArray()) app.Window.Layout.Close(app.Center, tab.Id);
        E2eWorkspace.Settle();
        var pane = app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeConfigPanel");
        foreach (var width in new[] { 260, 280, 360, 480 })
        {
            pane.Width = width;
            E2eWorkspace.Settle();
            var layerRows = app.Window.GetLogicalDescendants().OfType<Control>().Where(control => control.Name == "ClaudeContextLayer").ToArray();
            Require(layerRows.Length > 0 && layerRows.All(row =>
            {
                var size = row.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeContextSize");
                var title = row.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeContextTitle");
                Rect Bounds(Control control) => new(control.TranslatePoint(new(0, 0), row)!.Value, control.Bounds.Size);
                var titleBounds = title.GetVisualDescendants().OfType<Control>().Where(part => part.IsVisible && part.Bounds.Width > 0)
                    .Select(part => new Rect(part.TranslatePoint(new(0, 0), row)!.Value, part.Bounds.Size)).Append(Bounds(title));
                return titleBounds.All(part => !part.Intersects(Bounds(size))) && Bounds(title).Right <= Bounds(size).X;
            }), $"At {width} px the size column of every context row is clear of its name and badge.");
        }
        pane.ClearValue(Control.WidthProperty);
        E2eWorkspace.Settle();
        Rules(app, pane);
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_account"));
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ClaudeAccount"));
        var refresh = app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh");
        AgentPaneChecks.PressRefresh(app, refresh);
        E2eWorkspace.Settle(500);
        AgentPaneChecks.PressRefresh(app, refresh);
        E2eWorkspace.Settle(500);
        Require(app.Window.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "ClaudeAccount") == 1,
            "The mounted account surface renders again after each read without renaming itself.");
        app.Window.ShowSettings("plugin:claude-code:claude-code");
        E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any());
        var window = app.Window.OpenSettingsViews.Single();
        var command = window.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "ClaudeCommandInput");
        command.Text = "custom-claude --verbose";
        command.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        E2eWorkspace.Until(() => app.State.Current.PluginSettings["claude-code"].GetProperty("command").GetString() == "custom-claude --verbose");
        var switcher = window.GetLogicalDescendants().OfType<CheckBox>().Single(control => control.Name == "ClaudeAppendSystemPrompt");
        switcher.IsChecked = false;
        E2eWorkspace.Until(() => !launcher.TerminalCommand(new()).Contains("--append-system-prompt-file", StringComparison.Ordinal));
        Require(!window.GetLogicalDescendants().OfType<Button>().Any(control => control.Name is "ClaudeSystemPromptEdit" or "ClaudeSystemPromptReset"),
            "Settings offer no way to edit tereditor's instructions.");
        var boxes = window.GetLogicalDescendants().OfType<CheckBox>().ToArray();
        var debug = boxes[^1];
        Require(debug.Name == "ClaudeDebugMode" && boxes.Length > 1, "Debug mode is the last row of the Claude Code page.");
        Require(debug.GetLogicalDescendants().OfType<TextBlock>().All(text => Equals(text.Foreground, Tereditor.Plugins.UI.Kit.Ui.Muted)), "Debug mode is drawn in the muted color, title and description.");
        Require(debug.IsEnabled && debug.Focusable, "Debug mode stays enabled and reachable by keyboard.");
        debug.IsChecked = true;
        E2eWorkspace.Until(() => app.State.Current.PluginSettings["claude-code"].GetProperty("debugMode").GetBoolean());
        debug.IsChecked = false;
        E2eWorkspace.Until(() => !app.State.Current.PluginSettings["claude-code"].GetProperty("debugMode").GetBoolean());
        window.Close();
        E2eWorkspace.Until(() => !app.Window.OpenSettingsViews.Any());
        var compose = SettingValueDialog.ShowAsync(app.Window, new("ClaudeCheck", "model", JsonSerializer.SerializeToElement("sonnet"), ["model"], "Review change"));
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeCheckValueDialog")));
        var composer = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(dialog => Equals(dialog.Tag, "ClaudeCheckValueDialog"));
        var value = composer.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "ClaudeCheckValueText");
        value.Text = "opus";
        app.Click(composer.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeCheckValueContinue"), freshGesture: false);
        E2eWorkspace.Until(() => compose.IsCompleted);
        Require(compose.GetAwaiter().GetResult() is { Key: "model", Value: var composed } && composed.GetString() == "opus",
            "The value composer opens as an owned dialog and returns the edited value for review.");
        SettingValueLinks(app);
        SuggestedSettingValues(app);
        UnsetDocumentedSettings(app);
        ContextEditReachesSettings(app);
        ScopeChoices(app);
        if (!OperatingSystem.IsWindows()) LaunchedSession(app, directory, launcher);
        if (!OperatingSystem.IsWindows()) ResumeOffers(app, directory);
        StateWrites.Wait(() => app.State.ChangeAsync([HostStateChange.PluginEnabled("claude-code", false)]));
        E2eWorkspace.Until(() => !registry.Active.Contains("claude-code") && registry.LauncherList.All(candidate => candidate.Id != "claude"));
        Require(registry.AgentPanes.All(row => row.PluginId != "claude-code"), "Disabling removes Claude controls and launcher together.");
        Console.WriteLine("PASS Claude Code UI: enable, configuration pane, model launcher, compiled settings and disable");
    }

    /// <summary>
    /// A submitted prompt makes the CLI send closeAllDiffTabs over the IDE bridge: a Changes tab grouped with the Claude
    /// terminal is the user's own and stays open, with no undo-close toast.
    /// </summary>
    /// <summary>
    /// close_tab closes only a tab Claude's own openFile newly opened, by its exact path: never the user's tab of the
    /// same file, nor a file elsewhere sharing its bare name.
    /// </summary>
    private static void CloseTabClosesOnlyClaudesTabs(E2eWorkspace app)
    {
        Directory.CreateDirectory(Path.Combine(app.Root, "close-tab", "other"));
        foreach (var file in new[] { "close-tab/foo.cs", "close-tab/bar.cs", "close-tab/other/bar.cs" }) File.WriteAllText(Path.Combine(app.Root, file), "class C {}\n");
        var loader = app.Workbench.PluginLoader!;
        var entry = loader.Registry.Entry("claude-code")!;
        var context = new Tereditor.UI.Plugins.PluginUIContext(loader, entry, new Tereditor.UI.Plugins.PluginActivation(entry));
        using var actions = new IdeActions(context);
        bool Open(string path) => context.Editors.List(app.Root).Any(editor => editor.Path == path);
        void Run(IdeActionKind kind, IdeActionParams parameters)
        {
            var handled = actions.HandleAsync(new("close-tab-" + kind, app.Root, kind, parameters));
            E2eWorkspace.Until(() => handled.IsCompleted);
        }
        var users = context.Editors.OpenAsync(app.Root, "close-tab/foo.cs").AsTask();
        E2eWorkspace.Until(() => users.IsCompleted && Open("close-tab/foo.cs"));
        var otherBar = context.Editors.OpenAsync(app.Root, "close-tab/other/bar.cs").AsTask();
        E2eWorkspace.Until(() => otherBar.IsCompleted && Open("close-tab/other/bar.cs"));
        Run(IdeActionKind.OpenFile, new() { Path = Path.Combine(app.Root, "close-tab/foo.cs") });
        Run(IdeActionKind.CloseTab, new() { TabName = Path.Combine(app.Root, "close-tab/foo.cs") });
        Run(IdeActionKind.CloseTab, new() { TabName = "foo.cs" });
        Require(Open("close-tab/foo.cs"), "close_tab must not close a tab the user had open before Claude's openFile.");
        Run(IdeActionKind.OpenFile, new() { Path = Path.Combine(app.Root, "close-tab/bar.cs") });
        E2eWorkspace.Until(() => Open("close-tab/bar.cs"));
        Run(IdeActionKind.CloseTab, new() { TabName = "bar.cs" });
        Require(Open("close-tab/bar.cs") && Open("close-tab/other/bar.cs"), "close_tab must not close a tab by its bare file name.");
        Run(IdeActionKind.CloseTab, new() { TabName = Path.Combine(app.Root, "close-tab/bar.cs") });
        E2eWorkspace.Until(() => !Open("close-tab/bar.cs"));
        Require(Open("close-tab/other/bar.cs") && Open("close-tab/foo.cs"), "close_tab must close only the tab Claude opened, by its exact path.");
        foreach (var editor in context.Editors.List(app.Root).Where(editor => editor.Path.StartsWith("close-tab/", StringComparison.Ordinal)).ToArray()) context.Editors.Close(editor.Id);
        foreach (var toast in app.Window.Toasts.Items.ToArray()) app.Window.Toasts.Dismiss(toast.Id);
    }

    /// <summary>The Context tab on <c>.claude/rules</c>: the offer while there are none, then which rules exist and when each loads.</summary>
    private static void Rules(E2eWorkspace app, Control pane)
    {
        void Refresh() => AgentPaneChecks.PressRefresh(app, app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh"));
        Button? Offer() => pane.GetLogicalDescendants().OfType<Button>().SingleOrDefault(button => button.Name == "ClaudeOfferRule");
        var general = Path.Combine(app.Root, ".claude", "rules", "general.md");
        E2eWorkspace.Until(() => Offer() is { IsEffectivelyVisible: true });
        Require(Offer()!.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "A rule is an instruction file that loads in every session or only for some files."),
            "The offer says what a rule file is.");
        Offer()!.BringIntoView();
        E2eWorkspace.Settle();
        app.Click(Offer()!);
        E2eWorkspace.Until(() => DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeEditDialog")));
        Require(!File.Exists(general), "Opening the offer writes nothing before the change is approved.");
        DialogWindow.On(app.Window).OfType<DialogWindow>().Single(dialog => Equals(dialog.Tag, "ClaudeEditDialog")).Close();
        E2eWorkspace.Until(() => DialogWindow.On(app.Window).Count == 0);

        var rules = Directory.CreateDirectory(Path.Combine(app.Root, ".claude", "rules", "frontend")).Parent!.FullName;
        File.WriteAllText(Path.Combine(rules, "style.md"), "# Style\n");
        File.WriteAllText(Path.Combine(rules, "frontend", "style.md"), "---\npaths:\n  - \"src/components/**/*.{ts,tsx}\"\n  - \"src/styles/a-very-long-folder-name/**/*.css\"\n---\n");
        Refresh();
        Control? Row(string label) => pane.GetLogicalDescendants().OfType<Control>().SingleOrDefault(control => control.Name == "ClaudeContextLayer" &&
            control.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeContextName" && text.Text == label));
        E2eWorkspace.Until(() => Row("style.md") is not null && Row("frontend/style.md") is not null);
        string[] Texts(string label) => [.. Row(label)!.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text ?? "")];
        Require(Texts("style.md").Contains("ALWAYS") && !Texts("style.md").Contains("ON DEMAND"), "A rule without paths is marked as always loaded.");
        Require(Texts("frontend/style.md").Contains("ON DEMAND") && !Texts("frontend/style.md").Contains("ALWAYS") &&
            Texts("frontend/style.md").Contains("Loads when Claude reads or edits: src/components/**/*.{ts,tsx}, src/styles/a-very-long-folder-name/**/*.css"),
            "An on-demand rule shows which files load it.");
        Require(pane.GetLogicalDescendants().OfType<TextBlock>().Count(text => text.Name == "ClaudeRulesHint") == 1, "The pane says once what rules are.");
        Require(Offer() is null, "A project with rules gets no offer to add one.");
        var docs = Path.Combine(app.Root, "docs");
        Directory.CreateDirectory(Path.Combine(docs, ".claude", "rules"));
        File.WriteAllText(Path.Combine(docs, ".claude", "rules", "writing.md"), "# Writing\n");
        Refresh();
        E2eWorkspace.Until(() => Row("writing.md") is not null);
        Require(Texts("writing.md").Contains("ON DEMAND") && Texts("writing.md").Contains("In docs/. Loads when Claude reads or edits a file there."),
            "A subfolder rule is marked on demand and names its folder. Got: " + string.Join(" | ", Texts("writing.md")));
        foreach (var width in new[] { 260, 280, 360, 480 })
        {
            pane.Width = width;
            E2eWorkspace.Settle();
            var row = Row("frontend/style.md")!;
            var size = row.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeContextSize");
            var when = row.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ClaudeRuleWhen");
            Require(when.IsEffectivelyVisible && when.Bounds.Width > 0 && when.TranslatePoint(new(when.Bounds.Width, 0), row)!.Value.X <= size.TranslatePoint(new(0, 0), row)!.Value.X,
                $"At {width} px a rule's loading line stays left of the size column.");
        }
        pane.ClearValue(Control.WidthProperty);
        Directory.Delete(rules, true);
        Refresh();
        E2eWorkspace.Until(() => Offer() is not null && Row("writing.md") is not null);
        Directory.Delete(docs, true);
        Refresh();
        E2eWorkspace.Until(() => Row("writing.md") is null);
        Console.WriteLine("PASS Claude Code rules in the Context tab: the offer, when each rule loads, subfolder names and narrow panes");
    }

    private static void SubmittedPromptKeepsChanges(E2eWorkspace app)
    {
        var changes = new Tereditor.UI.Docking.DockTab("changes:all:", "Changes · All changes", "changes", Scope: "all");
        app.Window.Layout.Open(changes, true, app.Center);
        E2eWorkspace.Until(() => app.Window.Layout.Tabs(app.Center).Any(tab => tab.Id == changes.Id));
        var loader = app.Workbench.PluginLoader!;
        var entry = loader.Registry.Entry("claude-code")!;
        var actions = new IdeActions(new Tereditor.UI.Plugins.PluginUIContext(loader, entry, new Tereditor.UI.Plugins.PluginActivation(entry)));
        var toasts = app.Window.Toasts.Items.Count;
        var handled = actions.HandleAsync(new("submitted-prompt", app.Root, IdeActionKind.CloseAllDiffTabs, new()));
        E2eWorkspace.Until(() => handled.IsCompleted);
        Require(app.Window.Layout.Tabs(app.Center).Any(tab => tab.Id == changes.Id) &&
            app.Window.Layout.Tabs(app.Center).Any(tab => tab.Id == "claude-keyboard-check") &&
            app.Window.Toasts.Items.Count == toasts && !app.Window.Toasts.Items.Any(toast => toast.Message.StartsWith("Closed ", StringComparison.Ordinal)),
            "A prompt submitted to Claude must not close the Changes tab beside its terminal or offer to undo a close.");
        app.Window.Layout.Close(app.Center, changes.Id);
    }

    /// <summary>A setting value that opens the editor is underlined in the link colour with a hand cursor; a read-only one is plain text.</summary>
    private static void SettingValueLinks(E2eWorkspace app)
    {
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_settings"));
        E2eWorkspace.Settle(500);
        var links = app.Window.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "ClaudeSettingChange").ToArray();
        // The fixture's settings decide whether a value is shown here at all; with none listed there is nothing to colour.
        foreach (var link in links)
        {
            var text = link.GetLogicalDescendants().OfType<TextBlock>().Single();
            Require(Equals(text.TextDecorations, Avalonia.Media.TextDecorations.Underline) && Equals(text.Foreground, Ui.Accent) && link.Cursor?.ToString() == new Cursor(StandardCursorType.Hand).ToString(),
                "A clickable setting value is underlined in the link color with a hand cursor.");
        }
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_context"));
        Console.WriteLine($"PASS Claude setting values: {links.Length} clickable value(s) underlined in the link color, read-only ones are not buttons or underlined");
    }

    /// <summary>
    /// Keys with a documented closed value set offer those values as chips, while the field still saves any string;
    /// a wildcard pattern matches one key segment, and a documented boolean is composed as on/off and written unquoted.
    /// </summary>
    private static void SuggestedSettingValues(E2eWorkspace app)
    {
        Window Composer() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(dialog => Equals(dialog.Tag, "ClaudeCheckValueDialog"));
        T Named<T>(string name) where T : Control => Composer().GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
        (string Key, JsonElement Value)? Compose(string key, JsonElement? value, Action fill)
        {
            var shown = SettingValueDialog.ShowAsync(app.Window, new("ClaudeCheck", key, value, ["permissions.defaultMode", "alwaysThinkingEnabled"], "Review change")
            {
                Suggestions = ClaudeSettingSuggestions.For,
                ShapeFor = ClaudeSettingSuggestions.ShapeFor
            });
            E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeCheckValueDialog")));
            fill();
            E2eWorkspace.Settle();
            app.Click(Named<Button>("ClaudeCheckValueContinue"), freshGesture: false);
            E2eWorkspace.Until(() => shown.IsCompleted);
            return shown.GetAwaiter().GetResult();
        }

        string[] offered = [];
        var picked = Compose("permissions.defaultMode", JsonSerializer.SerializeToElement("default"), () =>
        {
            offered = [.. Named<WrapPanel>("ClaudeCheckValueSuggestions").Children.OfType<Control>().Select(chip => chip.Name!["ClaudeCheckValueSuggestion_".Length..])];
            app.Click(Named<ToggleButton>("ClaudeCheckValueSuggestion_acceptEdits"), freshGesture: false);
        });
        Require(new[] { "default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions" }.All(offered.Contains)
            && picked is { Value: { ValueKind: JsonValueKind.String } chosen } && chosen.GetString() == "acceptEdits",
            "The permission mode composer offers the documented modes and a tapped one is saved as a string.");
        var custom = Compose("permissions.defaultMode", JsonSerializer.SerializeToElement("plan"), () => Named<TextBox>("ClaudeCheckValueText").Text = "someFutureMode");
        Require(custom is { Value: { ValueKind: JsonValueKind.String } typed } && typed.GetString() == "someFutureMode",
            "A value outside the suggestions still saves as typed.");
        Require(ClaudeSettingSuggestions.For("modelSettings.claude-opus-4-8.effortLevel") is { } levels && levels.Contains("xhigh")
            && ClaudeSettingSuggestions.For("modelSettings.effortLevel") is null && ClaudeSettingSuggestions.For("someUnknownKey") is null,
            "A wildcard pattern matches exactly one key segment; unknown keys get no suggestions.");
        var model = Compose("model", JsonSerializer.SerializeToElement("sonnet"), () =>
        {
            Require(Named<WrapPanel>("ClaudeCheckValueSuggestions").Children.OfType<Control>().Select(chip => chip.Name!["ClaudeCheckValueSuggestion_".Length..]).SequenceEqual(ClaudeSettingSuggestions.For("model")!),
                "The model composer chips are the shared model list.");
            Named<TextBox>("ClaudeCheckValueText").Text = "claude-opus-5-5";
        });
        Require(model is { Value: { ValueKind: JsonValueKind.String } modelValue } && modelValue.GetString() == "claude-opus-5-5",
            "A typed model id reaches the settings review exactly as typed.");
        var flag = Compose("", null, () =>
        {
            Named<AutoCompleteBox>("ClaudeCheckValueKey").Text = "alwaysThinkingEnabled";
            E2eWorkspace.Settle();
            // Both options show with none selected while the key is unset; a click selects, arrows move, the continue button follows.
            Require(Named<ToggleButton>("ClaudeCheckValueSwitch_true").IsChecked == false && Named<ToggleButton>("ClaudeCheckValueSwitch_false").IsChecked == false &&
                !Named<Button>("ClaudeCheckValueContinue").IsEnabled, "An unset boolean shows both options unselected.");
            app.Click(Named<ToggleButton>("ClaudeCheckValueSwitch_false"), freshGesture: false);
            Require(Named<ToggleButton>("ClaudeCheckValueSwitch_false").IsChecked == true && Named<Button>("ClaudeCheckValueContinue").IsEnabled, "Clicking an option selects it.");
            Named<ToggleButton>("ClaudeCheckValueSwitch_false").Focus();
            Named<StackPanel>("ClaudeCheckValueSwitch").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
            Require(Named<ToggleButton>("ClaudeCheckValueSwitch_true").IsChecked == true && Named<ToggleButton>("ClaudeCheckValueSwitch_false").IsChecked == false, "An arrow key moves the selection.");
        });
        Require(flag is { Key: "alwaysThinkingEnabled", Value.ValueKind: JsonValueKind.True },
            "A documented boolean key is composed as on/off and returned as a JSON boolean.");
        Console.WriteLine("PASS Claude setting suggestions: documented values offered, custom text kept, wildcard keys, typed booleans");
    }

    /// <summary>
    /// Searching the Settings tab lists the set keys first, then the documented keys no file sets, each linked to its own
    /// reference entry with its type and summary; Set composes the value with the editor its type implies (a list for
    /// permissions.deny) and hands it to the scoped review, which offers the files Claude Code reads it from.
    /// </summary>
    private static void UnsetDocumentedSettings(E2eWorkspace app)
    {
        Directory.CreateDirectory(Path.Combine(app.Root, ".claude"));
        var local = Path.Combine(app.Root, ".claude", "settings.local.json");
        File.WriteAllText(local, "{\"permissions\":{\"allow\":[\"Read\"]}}\n");
        Control[] Rows() => [.. app.Window.GetLogicalDescendants().OfType<Control>().Where(control => control.Name is "ClaudeSetting" or "ClaudeUnsetSetting")];
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_settings"));
        AgentPaneChecks.PressRefresh(app, app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh"));
        E2eWorkspace.Until(() => Rows().Any(row => row.Name == "ClaudeSetting" && Equals(row.Tag, "permissions.allow")));
        Require(!Rows().Any(row => row.Name == "ClaudeUnsetSetting") &&
            app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ClaudeSettingShowDocumented"),
            "Without a filter the unset documented keys wait behind one button.");
        app.Window.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "ClaudeSettingFilter").Text = "permissions";
        E2eWorkspace.Until(() => Rows().Any(row => row.Name == "ClaudeUnsetSetting"));
        var rows = Rows();
        var firstUnset = Array.FindIndex(rows, row => row.Name == "ClaudeUnsetSetting");
        var unsetKeys = rows.Where(row => row.Name == "ClaudeUnsetSetting").Select(row => (string)row.Tag!).ToArray();
        Require(rows[..firstUnset].All(row => row.Name == "ClaudeSetting") && rows[firstUnset..].All(row => row.Name == "ClaudeUnsetSetting") &&
            rows[..firstUnset].Any(row => Equals(row.Tag, "permissions.allow")) &&
            new[] { "permissions.deny", "permissions.ask", "permissions.additionalDirectories", "permissions.disableBypassPermissionsMode" }.All(unsetKeys.Contains) &&
            !unsetKeys.Contains("permissions.allow") && !unsetKeys.Contains("permissions"),
            "Searching \"permissions\" lists the set keys first, then the documented keys no file sets.");
        var deny = rows.Single(row => Equals(row.Tag, "permissions.deny"));
        Require(deny.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ClaudeSettingDocs").Tag as string == "https://code.claude.com/docs/en/settings-reference#permissions-deny" &&
            deny.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ClaudeUnsetType").Text!.Contains("permission rule strings", StringComparison.Ordinal) &&
            deny.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ClaudeUnsetSummary").Text is { Length: > 0 },
            "An unset key links to its own reference entry and shows its type and summary.");
        var allow = rows.Single(row => Equals(row.Tag, "permissions.allow"));
        var allowNote = ClaudeSettingsReference.NoteFor("permissions.allow");
        Require(allowNote is not null && allow.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ClaudeSettingSummary").Text == allowNote.Summary &&
            !allow.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeSettingHint") &&
            Avalonia.Automation.AutomationProperties.GetHelpText(allow)!.StartsWith(allowNote.Summary, StringComparison.Ordinal),
            "A set documented key shows its summary under it (its type stays with the unset keys), and says so to assistive tools.");
        var permissions = app.Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "ClaudeSettingGroup" && Equals(control.Tag, "permissions"));
        Require(permissions.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeGroupSettingTitle" && text.Text == "permissions") &&
            allow.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeSettingTitle" && text.Text == "allow") &&
            allow.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Read"),
            "The set permission rules read as the permissions block's allow line, its rule as written.");
        var spellcheck = ClaudeSettingsReference.NoteFor("spellcheck");
        var longType = Tereditor.Plugins.UI.Kit.ScopedSetting.SettingRow("Claude", "spellcheck", new TextBlock(), new("user", null), [], _ => { }, description: spellcheck!.Summary, hint: spellcheck.Hint, fallback: spellcheck.Default)
            .GetLogicalDescendants().OfType<TextBlock>().ToArray();
        var typeIndex = Array.FindIndex(longType, text => text.Name == "ClaudeSettingHint");
        Require(spellcheck is { Default: { Length: > 0 } } && spellcheck.Hint is { Length: > 100 } && !spellcheck.Hint.Contains("Default:", StringComparison.Ordinal) &&
            typeIndex >= 0 && longType[typeIndex + 1] is { Name: "ClaudeSettingDefault", TextWrapping: Avalonia.Media.TextWrapping.Wrap } preset &&
            preset.TextTrimming == Avalonia.Media.TextTrimming.None && preset.Text == "Default: " + spellcheck.Default,
            "A set key's default is its own wrapping line after its type, even when the type text is long.");
        var nested = ClaudeSettingsReference.NoteFor("modelSettings.opus.effortLevel");
        Require(nested is { Hint: null } && nested.Summary == ClaudeSettingsReference.Find("modelSettings")!.Summary &&
            ClaudeSettingsReference.NoteFor("zzNewerKey") is null && ClaudeSettingsReference.NoteFor("zzNewerKey.inner") is null,
            "A nested key uses its documented ancestor's summary with no type, and a key the reference does not list has no note.");
        Require(!Tereditor.Plugins.UI.Kit.ScopedSetting.SettingRow("Claude", "zzNewerKey", new TextBlock(), new("user", null), [], _ => { }).GetLogicalDescendants()
            .OfType<TextBlock>().Any(text => text.Name is "ClaudeSettingSummary" or "ClaudeSettingHint"), "A row with no note draws no description and no placeholder.");
        var marked = Tereditor.Plugins.UI.Kit.ScopedSetting.SettingRow("Claude", "model", new TextBlock(), new("user", null), [], _ => { }, overrideTip: ClaudeLaunchOverrides.Tooltip);
        var unmarked = Tereditor.Plugins.UI.Kit.ScopedSetting.SettingRow("Claude", "permissions.allow", new TextBlock(), new("user", null), [], _ => { });
        Require(marked.GetLogicalDescendants().OfType<Border>().Count(border => border.Name == "ClaudeOverrideMark" && Avalonia.Controls.ToolTip.GetTip(border) as string == ClaudeLaunchOverrides.Tooltip) == 1 &&
            !unmarked.GetLogicalDescendants().OfType<Border>().Any(border => border.Name == "ClaudeOverrideMark") &&
            marked.GetLogicalDescendants().OfType<Border>().Count(border => border.Name == "ClaudeScopeChip") == 1, "A row for an overridden key shows one info mark with its tip and no second chip; any other row has no mark.");
        foreach (var width in new[] { 240d, 600d }) { FooterFitsNarrowPane(true, width); FooterFitsNarrowPane(false, width); }
        app.Click(deny.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ClaudeSettingSet"));
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeValueDialog")));
        var composer = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(dialog => Equals(dialog.Tag, "ClaudeValueDialog"));
        E2eWorkspace.Settle();
        Require(composer.GetLogicalDescendants().OfType<StackPanel>().Any(control => control.Name == "ClaudeValueList") &&
            !composer.GetLogicalDescendants().OfType<Control>().Any(control => control.Name?.StartsWith("ClaudeValueShape_", StringComparison.Ordinal) == true),
            "Set composes a documented list key with the list editor and no shape switch.");
        composer.GetLogicalDescendants().OfType<TextBox>().First(control => control.Name == "ClaudeValueListEntry").Text = "Read(./.env)";
        E2eWorkspace.Settle();
        app.Click(composer.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeValueContinue"), freshGesture: false);
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeEditDialog")));
        var review = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(dialog => Equals(dialog.Tag, "ClaudeEditDialog"));
        E2eWorkspace.Settle();
        Require(review.GetLogicalDescendants().OfType<Button>().Count(button => button.Name?.StartsWith("ClaudeEditScope_", StringComparison.Ordinal) == true) == 3,
            "The composed value goes to the scoped review, which writes nothing until a scope's change is approved.");
        review.Dismiss();
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeEditDialog")));
        Require(!File.ReadAllText(local).Contains("deny", StringComparison.Ordinal), "Dismissing the review writes nothing.");
        app.Window.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "ClaudeSettingFilter").Text = "";
        File.Delete(local);
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_context"));
        Console.WriteLine($"PASS Claude unset settings: {unsetKeys.Length} documented permissions keys listed after the set ones, Set composes and reviews");
    }

    /// <summary>
    /// A change the host applies (here turning a skill off, as a Context row does) shows on the open Settings surface at once:
    /// the host announces the write and the pane reads the configuration again, with no refresh button and no reopening.
    /// </summary>
    private static void ContextEditReachesSettings(E2eWorkspace app)
    {
        var local = Path.Combine(app.Root, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, "{}\n");
        Control[] Rows() => [.. app.Window.GetLogicalDescendants().OfType<Control>().Where(control => control.Name is "ClaudeSetting")];
        void Surface(string name) => app.Click(app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "AgentTab_" + name));
        Surface("settings");
        AgentPaneChecks.PressRefresh(app, app.Window.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "ClaudeConfigRefresh"));
        E2eWorkspace.Settle(500);
        Require(!Rows().Any(row => Equals(row.Tag, "skillOverrides.dataviz")), "The skill is not overridden before the edit.");
        // The write goes through the host on its own, as a second view would make it: the pane runs no dialog and reloads nothing itself.
        var loader = app.Workbench.PluginLoader!;
        var entry = loader.Registry.Entry("claude-code")!;
        var context = new Tereditor.UI.Plugins.PluginUIContext(loader, entry, new Tereditor.UI.Plugins.PluginActivation(entry));
        var edit = new SkillEdit("dataviz", false);
        var plan = context.RequestAsync(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(app.Root, ClaudeWritableScope.Local, edit)).AsTask();
        E2eWorkspace.Until(() => plan.IsCompleted);
        var applied = context.RequestAsync(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(app.Root, ClaudeWritableScope.Local, edit, plan.GetAwaiter().GetResult().BaseHash)).AsTask();
        E2eWorkspace.Until(() => applied.IsCompleted);
        applied.GetAwaiter().GetResult();
        E2eWorkspace.Until(() => Rows().Any(row => Equals(row.Tag, "skillOverrides.dataviz")));
        // A denied row's way back is pinned to the file that holds the denial: the review offers only that scope and plans
        // it at once, with no scope to choose.
        var back = new PendingEdit(new SkillEdit("dataviz", true), "Turn \"dataviz\" back on") { Scope = ClaudeWritableScope.Local };
        var reviewing = ReviewDialogs.EditAsync(context, app.Window, app.Root, null, back);
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeEditDialog")));
        var pinned = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(dialog => Equals(dialog.Tag, "ClaudeEditDialog"));
        E2eWorkspace.Until(() => pinned.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ClaudeEditApply").IsEnabled);
        Require(pinned.GetLogicalDescendants().OfType<Button>().Where(button => button.Name?.StartsWith("ClaudeEditScope_", StringComparison.Ordinal) == true)
                .Select(button => button.Name).SequenceEqual(["ClaudeEditScope_local"]) &&
            pinned.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("dataviz", StringComparison.Ordinal) == true && text.Text.StartsWith("- ", StringComparison.Ordinal)),
            "Turning a denied skill back on reviews only the file that denies it, already planned as the removal of that one entry.");
        pinned.Dismiss();
        E2eWorkspace.Until(() => reviewing.IsCompleted);
        File.Delete(local);
        Surface("context");
        Console.WriteLine("PASS Claude configuration change: a write through the host reaches the open Settings surface without a refresh");
    }

    /// <summary>
    /// The edit dialog names the third scope "local", marks each option with the same scope chip the pane uses, and
    /// shows each option's description whole inside its option.
    /// </summary>
    /// <summary>At the narrowest pane the footer's path, chip and Remove all sit inside the row; Remove is fully visible and the path trims.</summary>
    private static void FooterFitsNarrowPane(bool marked, double narrow)
    {
        var path = "/Users/someone/.claude/a/very/long/folder/name/for/the/settings/file/settings.json";
        var row = Tereditor.Plugins.UI.Kit.ScopedSetting.SettingRow("Claude", "model", new TextBlock { Text = "\"fable\"" }, new("user", path), [], _ => { },
            [Tereditor.Plugins.UI.Kit.ScopedSetting.RowAction("ClaudeSettingRemove", "Remove", () => { }, danger: true)], overrideTip: marked ? ClaudeLaunchOverrides.Tooltip : null);
        var window = new Window { Width = narrow, Height = 200, Content = row };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        try
        {
            Rect In(Control control) => new(control.TranslatePoint(new(0, 0), row)!.Value, control.Bounds.Size);
            var all = row.GetLogicalDescendants().OfType<Control>().ToArray();
            var open = all.OfType<Button>().Single(button => button.Name == "ClaudeOpenSource");
            var chip = all.Single(control => control.Name == "ClaudeScopeChip");
            var remove = all.OfType<Button>().Single(button => button.Name == "ClaudeSettingRemove");
            var bounds = new Rect(row.Bounds.Size);
            var label = open.GetVisualDescendants().OfType<PathText>().Single();
            foreach (var part in new Control[] { open, chip, remove })
                Require(part.Bounds.Width > 0 && bounds.Contains(In(part).TopLeft) && In(part).Right <= bounds.Right + 0.5 && In(part).Bottom <= bounds.Bottom + 0.5,
                    $"Footer control {part.Name} must sit inside the row at {narrow}px (marked: {marked}): {In(part)} in {bounds}.");
            Require(remove.Bounds.Width >= remove.DesiredSize.Width - 0.5 && In(remove).Right <= bounds.Right + 0.5 && !In(open).Intersects(In(remove)) && !In(chip).Intersects(In(remove)),
                "Remove keeps its full size at the right and nothing overlaps it.");
            Require(label.Bounds.Width <= open.Bounds.Width + 0.5 && label.Shown!.Contains('…') && label.Shown.StartsWith("/Users", StringComparison.Ordinal) && Avalonia.Controls.ToolTip.GetTip(open) as string == path,
                $"The long path trims inside the space left and keeps the full path as its tip (shown '{label.Shown}', label {label.Bounds.Width}, button {open.Bounds.Width}, tip '{Avalonia.Controls.ToolTip.GetTip(open)}').");
            Require(all.Any(control => control.Name == "ClaudeOverrideMark") == marked && (!marked || In(all.Single(control => control.Name == "ClaudeOverrideMark")).Right <= bounds.Right + 0.5),
                "The info mark is inside the row for a marked key and absent otherwise.");
        }
        finally { window.Close(); }
    }

    // A long value (an organization name) must trim inside the row and leave a gap after its label, at any width.
    private static void AccountRowGap()
    {
        const string value = "someone@example.com's Organization with a very long name that cannot fit";
        foreach (var width in new[] { 200.0, 320.0 })
        {
            var row = Account.Row("Organization", value);
            row.Measure(new Size(width, double.PositiveInfinity));
            row.Arrange(new Rect(0, 0, width, row.DesiredSize.Height));
            var texts = row.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var label = texts.Single(text => text.Text == "Organization");
            var shown = texts.Single(text => text.Text == value);
            var gap = shown.TranslatePoint(new(0, 0), row)!.Value.X - (label.TranslatePoint(new(0, 0), row)!.Value.X + label.Bounds.Width);
            Require(gap >= 12 - 0.5 && shown.TranslatePoint(new(0, 0), row)!.Value.X + shown.Bounds.Width <= width + 0.5 && FullWidth(shown) > shown.Bounds.Width
                && Avalonia.Controls.ToolTip.GetTip(shown) as string == value,
                $"At {width} px a long account value trims, keeps a gap of at least 12 px after its label (got {gap}) and carries its full text as a tip.");
        }
    }

    private static double FullWidth(TextBlock text)
    {
        var probe = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    private static void ScopeChoices(E2eWorkspace app)
    {
        // Choosing a scope would ask the host for a plan; this only inspects the options, so no context is needed.
        _ = ReviewDialogs.EditAsync(null!, app.Window, "check", null, new(new SettingEdit("model", JsonSerializer.SerializeToElement("opus")), "Change \"model\""));
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(dialog => Equals(dialog.Tag, "ClaudeEditDialog")));
        var dialog = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(window => Equals(window.Tag, "ClaudeEditDialog"));
        E2eWorkspace.Settle();
        var options = dialog.GetLogicalDescendants().OfType<Button>().Where(button => button.Name?.StartsWith("ClaudeEditScope_", StringComparison.Ordinal) == true).ToArray();
        Require(options.Length == 3 && options.All(option =>
            {
                var scope = option.Name!["ClaudeEditScope_".Length..];
                var chip = option.GetLogicalDescendants().OfType<Border>().SingleOrDefault(border => border.Name == "ClaudeScopeChip");
                var description = option.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ClaudeEditScopeDescription");
                var at = description.TranslatePoint(new(0, 0), option)!.Value;
                return chip is not null && Equals(chip.Tag, scope) && at.Y >= 0 && at.Y + description.Bounds.Height <= option.Bounds.Height + 0.5;
            }) && options.Any(option => option.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Local project settings")),
            "Each scope option carries its scope chip, the third is called local, and its description fits inside the option.");
        dialog.Dismiss();
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(window => Equals(window.Tag, "ClaudeEditDialog")));
        Console.WriteLine("PASS Claude edit scopes: local wording, scope chips, descriptions unclipped");
    }

    /// <summary>
    /// A launched session runs as the terminal's program under the id tereditor chose: the agent record names that id
    /// before any hook reports, and when the agent exits the tab is an interactive shell in the same directory. The fake
    /// is a process named <c>claude</c> (bash under that name, so detection sees it) that logs its arguments and waits.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void LaunchedSession(E2eWorkspace app, string directory, AgentLauncher launcher)
    {
        var bin = Path.Combine(directory, "fake-bin");
        Directory.CreateDirectory(bin);
        var named = Path.Combine(bin, "claude");
        if (!File.Exists(named)) File.CreateSymbolicLink(named, "/bin/bash");
        var log = Path.Combine(directory, "launched.log");
        var pidFile = Path.Combine(directory, "launched.pid");
        var fake = Path.Combine(bin, "launch-claude");
        // The plugin also runs the command for its own queries (`mcp list` and others), which must not overwrite the launch's log and pid.
        File.WriteAllText(fake, $"#!/bin/bash\ncase \" $* \" in *\" --session-id \"*) ;; *) exit 0 ;; esac\nprintf '%s\\n' \"$@\" > '{log}.part' && mv '{log}.part' '{log}'\n" +
            $"exec -a claude '{named}' -c 'echo $$ > \"$0\"; sleep 600; :' '{pidFile}' \"$@\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = fake, appendSystemPrompt = false }))]));
        E2eWorkspace.Until(() => launcher.TerminalCommand(new()).Contains(fake, StringComparison.Ordinal));
        var line = launcher.TerminalCommand(new());
        var opened = app.Window.OpenPluginTerminalAsync(app.Root, new() { Command = line });
        E2eWorkspace.Until(() => opened.IsCompleted);
        var tab = new TerminalRef(app.Root, opened.GetAwaiter().GetResult());
        E2eWorkspace.Until(() => File.Exists(log) && File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0);
        var args = File.ReadAllLines(log);
        var at = Array.IndexOf(args, "--session-id");
        Require(at >= 0 && AgentResume.IsSessionId(args[at + 1]), "A new launch starts claude with a preassigned --session-id: " + string.Join(" ", args));
        var id = args[at + 1];
        E2eWorkspace.Until(() => app.State!.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == tab)?.Record.SessionId == id);
        Console.WriteLine("PASS Claude launch: the tab's agent record names the preassigned session before any hook reports");
        var view = app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Single(candidate => candidate.Launch.TabKey == tab.TabKey);
        Require(view.Launch.Program is null, "The launch program runs once; restarting the tab opens a plain shell.");
        using (var agent = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture)))
            agent.Kill(entireProcessTree: true);
        try { E2eWorkspace.Until(() => app.State!.Current.TerminalAgents.All(agent => agent.Terminal != tab)); }
        catch (InvalidOperationException)
        {
            // Show what the agent watch still sees.
            using var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ps", ["-Ao", "pid,ppid,pgid,stat,comm,args"]) { RedirectStandardOutput = true })!;
            var table = ps.StandardOutput.ReadToEnd();
            Console.WriteLine("Agent " + File.ReadAllText(pidFile).Trim() + " killed; processes:\n" +
                string.Join('\n', table.Split('\n').Where(line => line.Contains("claude", StringComparison.Ordinal) || line.Contains("bash", StringComparison.Ordinal) || line.Contains("sleep", StringComparison.Ordinal))));
            throw;
        }
        var marker = Path.Combine(directory, "after-agent");
        view.Write($"[ \"$PWD\" -ef '{app.Root}' ] && touch '{marker}'\r");
        E2eWorkspace.Until(() => File.Exists(marker));
        Require(view.Backend is { } backend && !backend.Exited.IsCompleted, "The terminal outlives its agent.");
        Console.WriteLine("PASS Claude launch: when the agent exits the tab is an interactive shell in the same directory");
    }

    /// <summary>
    /// A revived Claude tab never resumes on its own: its shell starts alone and the tab offers Resume and Start fresh. Resume
    /// launches <c>--resume</c> past a stale lock (dead pid); a session another tereditor holds the lock of, or a running
    /// process names, is refused as open elsewhere with only Start fresh left, which launches a new session id.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void ResumeOffers(E2eWorkspace app, string directory)
    {
        var bin = Path.Combine(directory, "resume-bin");
        Directory.CreateDirectory(bin);
        // Linux ps reports the executed file's name, not argv[0]: the bash link itself must be named claude to be detected.
        var agentBin = Path.Combine(directory, "resume-agent-bin");
        Directory.CreateDirectory(agentBin);
        var named = Path.Combine(agentBin, "claude");
        if (!File.Exists(named)) File.CreateSymbolicLink(named, "/bin/bash");
        var log = Path.Combine(directory, "resume.log");
        var pids = Path.Combine(directory, "resume.pids");
        var fake = Path.Combine(bin, "claude");
        File.WriteAllText(fake, "#!/bin/bash\ncase \" $* \" in *\" --session-id \"*|*\" --resume \"*) ;; *) exit 0 ;; esac\n" +
            $"echo \"$*\" >> '{log}'\nexec -a claude '{named}' -c 'echo $$ >> \"$0\"; sleep 600; :' '{pids}' \"$@\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string[] Launches() => File.Exists(log) ? File.ReadAllLines(log) : [];
        var agents = app.State!.AgentSessions;
        var others = new List<System.Diagnostics.Process>();
        var spawned = new List<int>();
        try
        {
            (TerminalRef Tab, Tereditor.UI.Terminal.TerminalView View) Revive(string key, string id)
            {
                var tab = new TerminalRef(app.Root, key);
                var transcript = Path.Combine(directory, "claude-home", "projects", "resume-offers", id + ".jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
                File.WriteAllText(transcript, "{}\n");
                app.State.SetTerminalAgent(tab, new("claude", fake + " --session-id " + id) { SessionId = id });
                var opened = app.Window.OpenPluginTerminalAsync(app.Root, new() { TabKey = key });
                E2eWorkspace.Until(() => opened.IsCompleted);
                E2eWorkspace.Until(() => app.State.Current.ResumeOffers.Any(offer => offer.Terminal == tab && offer.SessionId == id));
                var view = app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Terminal.TerminalView>().Single(candidate => candidate.Launch.TabKey == key);
                E2eWorkspace.Until(() => view.ResumeOffer is { Visible: true, Resume: true, Fresh: true });
                Require(view.ResumeOffer.Text?.Contains("Claude session " + id[..8], StringComparison.Ordinal) == true, "The offer names the session: " + view.ResumeOffer.Text);
                return (tab, view);
            }

            // The offer row is exactly a pane header strip tall, so its bottom border and the Files pane header's share one line,
            // whatever buttons it holds (Resume and Start fresh, or Start fresh alone for a session open elsewhere).
            void RequireAlignedWithPaneHeader(Tereditor.UI.Terminal.TerminalView view, string variant)
            {
                var row = view.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "TerminalResumeOffer");
                var filesGroup = app.Window.Layout.State.Groups.First(group => group.Tools.Any(tab => tab.Id == "files")).Id;
                var header = app.Find<Border>("TabStrip_" + filesGroup);
                double Bottom(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height), app.Window)!.Value.Y;
                Require(Math.Abs(row.Bounds.Height - header.Bounds.Height) < .01 && Math.Abs(Bottom(row) - Bottom(header)) < .01,
                    $"The resume offer ({variant}) must end on the Files pane header's bottom line: offer {Bottom(row)} (height {row.Bounds.Height}), header {Bottom(header)} (height {header.Bounds.Height}).");
            }

            // A stale lock (its process is gone) does not block Resume, which launches the recorded session.
            const string stale = "7d1c2b3a-1111-4c5d-8e9f-000000000001";
            var (first, firstView) = Revive("terminal:resume-offer-stale", stale);
            E2eWorkspace.Settle(1500);
            Require(Launches().Length == 0, "A revived tab does not launch its agent until asked: " + string.Join(" | ", Launches()));
            RequireAlignedWithPaneHeader(firstView, "resume and start fresh");
            Console.WriteLine("PASS Claude revival: the revived tab offers its session and launches nothing on its own");
            using (var gone = System.Diagnostics.Process.Start("/bin/sh", ["-c", "exit 0"])!)
            {
                gone.WaitForExit();
                Directory.CreateDirectory(agents.Directory);
                File.WriteAllText(agents.PathFor("claude", stale), AgentSessionOwnership.Content(gone.Id, 1, new("/elsewhere", "terminal:other")));
            }
            firstView.AnswerResumeOffer(true);
            E2eWorkspace.Until(() => Launches().Any(line => line.Contains("--resume " + stale, StringComparison.Ordinal)));
            E2eWorkspace.Until(() => app.State.Current.ResumeOffers.All(offer => offer.Terminal != first) && !firstView.ResumeOffer.Visible);
            Require(AgentSessionOwnership.Holder(agents.PathFor("claude", stale)) == Environment.ProcessId, "Resuming takes the session's lock over the stale one.");
            Console.WriteLine("PASS Claude revival: Resume launches --resume past a stale lock and takes the lock");

            // Another tereditor (a live process) holds the lock: the offer turns into "open elsewhere" with Start fresh only.
            const string held = "7d1c2b3a-2222-4c5d-8e9f-000000000002";
            var holder = System.Diagnostics.Process.Start("/bin/sleep", ["600"])!;
            others.Add(holder);
            File.WriteAllText(agents.PathFor("claude", held), AgentSessionOwnership.Content(holder.Id, AgentSessionOwnership.StartTicks(holder), new("/elsewhere", "terminal:other")));
            var (second, secondView) = Revive("terminal:resume-offer-held", held);
            var before = Launches().Length;
            secondView.AnswerResumeOffer(true);
            E2eWorkspace.Until(() => app.State.Current.ResumeOffers.Any(offer => offer.Terminal == second && offer.OpenElsewhere) &&
                secondView.ResumeOffer is { Visible: true, Resume: false, Fresh: true });
            Require(secondView.ResumeOffer.Text!.Contains("is open in another tereditor", StringComparison.Ordinal) && Launches().Length == before,
                "A session another tereditor holds is not resumed: " + secondView.ResumeOffer.Text);
            Require(!secondView.ResumeOffer.Quit && secondView.ResumeOffer.Text.Contains($"tereditor window/instance (pid {holder.Id}), tab terminal:other", StringComparison.Ordinal),
                "A live tereditor owner is named and never offered a quit: " + secondView.ResumeOffer.Text);
            RequireAlignedWithPaneHeader(secondView, "open elsewhere");
            Console.WriteLine("PASS Claude revival: a session locked by another live tereditor is refused as open elsewhere");
            secondView.AnswerResumeOffer(false);
            E2eWorkspace.Until(() => Launches().Length > before);
            var fresh = Launches()[before];
            Require(fresh.Contains("--session-id ", StringComparison.Ordinal) && !fresh.Contains(held, StringComparison.Ordinal) && !fresh.Contains("--resume", StringComparison.Ordinal),
                "Start fresh launches a new session: " + fresh);
            E2eWorkspace.Until(() => !secondView.ResumeOffer.Visible && app.State.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == second)?.Record.SessionId is { } next && next != held);
            Console.WriteLine("PASS Claude revival: Start fresh launches a new session id in the tab");

            // A process that names the session (a Claude started by hand, or by a tereditor without locks) also blocks it.
            const string running = "7d1c2b3a-3333-4c5d-8e9f-000000000003";
            others.Add(System.Diagnostics.Process.Start("/bin/bash", ["-c", "sleep 600; :", "claude", "--resume", running])!);
            var (third, thirdView) = Revive("terminal:resume-offer-running", running);
            before = Launches().Length;
            thirdView.AnswerResumeOffer(true);
            E2eWorkspace.Until(() => app.State.Current.ResumeOffers.Any(offer => offer.Terminal == third && offer.OpenElsewhere) && thirdView.ResumeOffer is { Resume: false });
            Require(Launches().Length == before, "A session a running process names is not resumed.");
            Require(!thirdView.ResumeOffer.Quit && thirdView.ResumeOffer.Text!.Contains("pid ", StringComparison.Ordinal), "A process under a live tereditor (this check run) is named and never offered a quit: " + thirdView.ResumeOffer.Text);
            Console.WriteLine("PASS Claude revival: a session a running process names is refused as open elsewhere");
            // A stray: nothing of a live tereditor above it, a dead holder's lock left behind, and it ignores TERM and HUP.
            // Only processes this check spawned are ever signalled.
            agents.QuitGrace = TimeSpan.FromMilliseconds(400);
            (int Pid, int Child) Stray(string id)
            {
                var pidFile = Path.Combine(directory, "stray-" + id + ".pid");
                File.Delete(pidFile);
                const string body = "trap '' TERM HUP; echo $$ > \"$0\"; sleep 600 & echo $! >> \"$0\"; while :; do sleep 1; done";
                using (var launcher = System.Diagnostics.Process.Start("/bin/sh", ["-c", "\"$@\" </dev/null >/dev/null 2>&1 & exit 0", "x", "/bin/sh", "-c", body, pidFile, "claude", "--resume", id])!)
                    launcher.WaitForExit();
                E2eWorkspace.Until(() => File.Exists(pidFile) && File.ReadAllLines(pidFile).Length >= 2);
                var pids = File.ReadAllLines(pidFile).Select(line => int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                spawned.AddRange(pids);
                using (var gone = System.Diagnostics.Process.Start("/bin/sh", ["-c", "exit 0"])!)
                {
                    gone.WaitForExit();
                    File.WriteAllText(agents.PathFor("claude", id), AgentSessionOwnership.Content(gone.Id, 1, new("/elsewhere", "terminal:gone")));
                }
                return (pids[0], pids[1]);
            }
            bool Alive(int pid) { try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; } catch (ArgumentException) { return false; } }

            // The owner of a tab's own shell tree is never quittable: here the stray is an ancestor of the asking shell.
            const string ancestor = "7d1c2b3a-5555-4c5d-8e9f-000000000005";
            var (ancestorPid, ancestorChild) = Stray(ancestor);
            var protectedOwner = agents.Inspect("claude", ancestor, [ancestorChild]);
            Require(protectedOwner is { Kind: SessionOwnerKind.Stray, CanQuit: false } && protectedOwner.Pid == ancestorPid, "A process that is an ancestor of the asking tab's shell is never quittable: " + protectedOwner);
            Console.WriteLine("PASS Claude revival: an ancestor of the asking tab's shell is not offered for quitting");

            const string stray = "7d1c2b3a-4444-4c5d-8e9f-000000000004";
            var (strayPid, strayChild) = Stray(stray);
            var (fourth, fourthView) = Revive("terminal:resume-offer-stray", stray);
            before = Launches().Length;
            fourthView.AnswerResumeOffer(true);
            E2eWorkspace.Until(() => fourthView.ResumeOffer is { Visible: true, Resume: false, Quit: true });
            Require(fourthView.ResumeOffer.Text!.Contains($"is still running in an earlier tereditor terminal, as pid {strayPid} (", StringComparison.Ordinal) &&
                fourthView.ResumeOffer.Text.Contains("tereditor run that started it has ended", StringComparison.Ordinal) && Launches().Length == before,
                "A stray owner is named by pid and offered a quit: " + fourthView.ResumeOffer.Text);
            Console.WriteLine("PASS Claude revival: a stray owner is named and offers Quit that process and resume");
            Require(fourthView.QuitResumeOffer(), "The quit button is pressable.");
            Button? quitConfirm = null;
            E2eWorkspace.Until(() => (quitConfirm = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).SelectMany(window => window.GetLogicalDescendants().OfType<Button>())
                .FirstOrDefault(button => button.Name == "QuitSessionOwnerConfirm")) is not null);
            Require(Alive(strayPid) && Alive(strayChild), "Nothing is signalled before the user confirms.");
            app.Click(quitConfirm!);
            E2eWorkspace.Until(() => Launches().Skip(before).Any(line => line.Contains("--resume " + stray, StringComparison.Ordinal)));
            E2eWorkspace.Until(() => !Alive(strayPid) && !Alive(strayChild));
            Require(AgentSessionOwnership.Holder(agents.PathFor("claude", stray)) == Environment.ProcessId, "The stale lock is replaced by this host's before resuming.");
            Console.WriteLine("PASS Claude revival: a confirmed quit ends a TERM- and HUP-ignoring tree by SIGKILL and resumes");
            foreach (var tab in new[] { fourth })
            {
                var closedStray = Task.Run(async () => await app.State.Terminals!.CloseTabAsync(tab.WorkspaceId, tab.TabKey));
                E2eWorkspace.Until(() => closedStray.IsCompleted);
            }

            foreach (var tab in new[] { first, second, third })
            {
                var closed = Task.Run(async () => await app.State.Terminals!.CloseTabAsync(tab.WorkspaceId, tab.TabKey));
                E2eWorkspace.Until(() => closed.IsCompleted);
            }
            E2eWorkspace.Until(() => AgentSessionOwnership.Holder(agents.PathFor("claude", stale)) is null);
            Console.WriteLine("PASS Claude revival: closing the tab releases its session lock");
        }
        finally
        {
            foreach (var other in others) { try { other.Kill(true); } catch (InvalidOperationException) { } other.Dispose(); }
            foreach (var pid in spawned)
                try { using var left = System.Diagnostics.Process.GetProcessById(pid); left.Kill(true); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
            if (File.Exists(pids))
                foreach (var line in File.ReadAllLines(pids))
                    try { using var agent = System.Diagnostics.Process.GetProcessById(int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)); agent.Kill(true); }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
        }
    }

    /// <summary>
    /// <c>workspace_emigrate</c>: a launched Claude tab may move only into a workspace it created, and only with the user's
    /// approval from the window's prompt. Refusals and a denial change nothing; an approval moves the tab into the target and
    /// relaunches the fake claude there resumed under the preassigned session id.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static void Emigrate(string root)
    {
        var directory = Path.Combine(root, "claude-emigrate");
        using var environment = new IsolatedEnvironment(directory);
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false, pluginTerminals: true);
        IsolatedGit.Run(app.Root, "init", "-b", "main");
        IsolatedGit.Run(app.Root, "add", ".");
        IsolatedGit.Run(app.Root, "commit", "-m", "Initial");
        E2eWorkspace.Until(() => app.Window.WorkspaceMounted && app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        var registry = app.Workbench.PluginLoader!.Registry;
        var bin = Path.Combine(directory, "fake-bin");
        var agentBin = Path.Combine(directory, "agent-bin");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(agentBin);
        var named = Path.Combine(agentBin, "claude");
        if (!File.Exists(named)) File.CreateSymbolicLink(named, "/bin/bash");
        var log = Path.Combine(directory, "launched.log");
        var pidFile = Path.Combine(directory, "launched.pid");
        var fake = Path.Combine(bin, "claude");
        // Logs the directory and arguments of a session launch (a preassigned id or a resume), then runs as a process named claude.
        File.WriteAllText(fake, "#!/bin/bash\ncase \" $* \" in *\" --session-id \"*|*\" --resume \"*) ;; *) exit 0 ;; esac\n" +
            $"{{ pwd -P; printf '%s\\n' \"$@\"; }} > '{log}.part' && mv '{log}.part' '{log}'\n" +
            $"exec -a claude '{named}' -c 'echo $$ > \"$0\"; sleep 600; :' '{pidFile}' \"$@\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = fake, appendSystemPrompt = false }))]));
        E2eWorkspace.Until(() => registry.LauncherList.FirstOrDefault(candidate => candidate.Id == "claude")?.TerminalCommand(new()).Contains(fake, StringComparison.Ordinal) == true);
        var opened = app.Window.OpenPluginTerminalAsync(app.Root, new() { Command = registry.LauncherList.Single(candidate => candidate.Id == "claude").TerminalCommand(new()) });
        E2eWorkspace.Until(() => opened.IsCompleted);
        var tab = new TerminalRef(app.Root, opened.GetAwaiter().GetResult());
        E2eWorkspace.Until(() => File.Exists(log) && File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0);
        var launched = File.ReadAllLines(log);
        var at = Array.IndexOf(launched, "--session-id");
        Require(at >= 0 && AgentResume.IsSessionId(launched[at + 1]), "The launch preassigns a session id: " + string.Join(" ", launched));
        var id = launched[at + 1];
        E2eWorkspace.Until(() => app.State!.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == tab)?.Record.SessionId == id);
        // The fake's process table shows bash's arguments; a real claude shows its own command, which the revival rebuilds from.
        app.State!.SetTerminalAgent(tab, app.State!.Current.TerminalAgents.Single(agent => agent.Terminal == tab).Record with { Command = fake + " --session-id " + id });
        // A saved conversation makes the relaunch a resume rather than a fresh start under the same id.
        Directory.CreateDirectory(Path.Combine(directory, "claude-home", "projects", "elsewhere"));
        File.WriteAllText(Path.Combine(directory, "claude-home", "projects", "elsewhere", id + ".jsonl"), "{}\n");

        var tools = new WorkspaceMcpTools(app.State) { EmigrationGrace = TimeSpan.FromMilliseconds(200) };
        (string Text, bool Error) Call(McpServer.McpTool tool, JsonObject arguments)
        {
            var call = Task.Run(async () => await tool.Call(arguments, default));
            E2eWorkspace.Until(() => call.IsCompleted);
            return call.GetAwaiter().GetResult();
        }
        string Created(JsonObject arguments, TerminalRef? creator)
        {
            var created = Call(tools.Create(app.Root, creator), arguments);
            Require(!created.Error, "workspace_create must succeed: " + created.Text);
            return JsonNode.Parse(created.Text)!["path"]!.GetValue<string>();
        }
        var target = Created(new JsonObject { ["description"] = "Emigration target" }, tab);
        var foreign = Created(new JsonObject { ["description"] = "Another terminal's workspace" }, new TerminalRef(app.Root, "another-terminal"));
        Require(app.State.WorkspaceCreator(target) == tab && app.State.WorkspaceCreator(foreign) != tab, "workspace_create records the calling terminal as the creator.");
        Require(app.State.WorkspaceCreator(Created(new JsonObject { ["description"] = "No terminal identity" }, null)) is null, "A workspace_create call without a terminal identity recorded a creator.");
        bool Unchanged() => app.State.Current.PendingEmigrations.Count == 0 && app.State.Current.TerminalAgents.Any(agent => agent.Terminal == tab) &&
            app.State.Terminals!.Catalog.Workspaces.GetValueOrDefault(app.Root)?.Any(known => known.Key == tab.TabKey) == true &&
            app.State.Terminals.Catalog.Workspaces.GetValueOrDefault(target)?.Any(known => known.Key == tab.TabKey) != true;
        foreach (var (caller, path, expected) in new[]
        {
            (tab, foreign, "created with workspace_create"),
            (tab, app.Root, "Default workspace"),
            (tab, Path.Combine(directory, "nowhere"), "not a tereditor workspace"),
            (new TerminalRef(app.Root, "plain-shell"), target, "only a Claude Code or Codex terminal")
        })
        {
            var refused = Call(tools.Emigrate(caller), new JsonObject { ["path"] = path });
            Require(refused.Error && refused.Text.Contains(expected, StringComparison.Ordinal) && Unchanged(), $"The tool refuses ({expected}) and changes nothing: {refused.Text}");
        }
        Console.WriteLine("PASS Workspace emigrate: refuses another terminal's workspace, Default, unknown paths and non-agent terminals");

        Toast Prompt() => app.Window.Toasts.Items.Single(toast => toast.Title == "Move agent terminal?");
        Task<(string Text, bool Error)> Ask() => Task.Run(async () => await tools.Emigrate(tab).Call(new JsonObject { ["path"] = target, ["reason"] = "The user asked for a new workspace" }, default));
        var denied = Ask();
        E2eWorkspace.Until(() => app.State.Current.PendingEmigrations.Count == 1 && app.Window.Toasts.Items.Any(toast => toast.Title == "Move agent terminal?"));
        Require(Prompt().Message.Contains(target, StringComparison.Ordinal) && Prompt().Message.Contains(app.Root, StringComparison.Ordinal) &&
            Prompt().Message.Contains("The user asked for a new workspace", StringComparison.Ordinal), "The prompt names both workspaces and the agent's reason: " + Prompt().Message);
        Prompt().Secondary!.Invoke();
        E2eWorkspace.Until(() => denied.IsCompleted);
        Require(denied.GetAwaiter().GetResult() is { Error: true } refusal && refusal.Text.Contains("denied", StringComparison.Ordinal) && Unchanged() && tools.LastEmigration is null,
            "A denial returns refused and changes nothing.");
        E2eWorkspace.Until(() => app.Window.Toasts.Items.All(toast => toast.Title != "Move agent terminal?"));
        Console.WriteLine("PASS Workspace emigrate: a denied prompt leaves the tab and its agent where they were");

        File.Delete(log);
        File.Delete(pidFile);
        var approved = Ask();
        E2eWorkspace.Until(() => app.Window.Toasts.Items.Any(toast => toast.Title == "Move agent terminal?"));
        Prompt().Action!.Invoke();
        E2eWorkspace.Until(() => approved.IsCompleted);
        Require(approved.GetAwaiter().GetResult() is { Error: false } reply && reply.Text.Contains("relaunched", StringComparison.Ordinal), "An approval tells the agent it will be relaunched.");
        E2eWorkspace.Until(() => tools.LastEmigration is { IsCompleted: true });
        Require(tools.LastEmigration!.IsCompletedSuccessfully, "The move completes.");
        var moved = new TerminalRef(target, tab.TabKey);
        var catalog = app.State.Terminals!.Catalog;
        Require(catalog.Workspaces.GetValueOrDefault(target)?.Any(known => known.Key == tab.TabKey) == true &&
            catalog.Workspaces.GetValueOrDefault(app.Root)?.Any(known => known.Key == tab.TabKey) != true, "The tab now belongs to the target workspace.");
        E2eWorkspace.Until(() => File.Exists(log) && File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0);
        var relaunched = File.ReadAllLines(log);
        var resume = Array.IndexOf(relaunched, "--resume");
        Require(resume > 0 && relaunched[resume + 1] == id, "The relaunch resumes the preassigned session: " + string.Join(" ", relaunched));
        Require(relaunched[0] == Real(target), $"The relaunch runs in the target workspace: {relaunched[0]} is not {Real(target)}");
        E2eWorkspace.Until(() => app.State.Current.TerminalAgents.FirstOrDefault(agent => agent.Terminal == moved)?.Record.SessionId == id &&
            app.State.Current.TerminalAgents.All(agent => agent.Terminal != tab));
        Console.WriteLine("PASS Workspace emigrate: an approved move relaunches the agent resumed in the target workspace's tab");
        var closed = Task.Run(async () => await app.State.Terminals.CloseTabAsync(target, tab.TabKey));
        E2eWorkspace.Until(() => closed.IsCompleted);

        static string Real(string path)
        {
            using var shell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", "cd \"$0\" && pwd -P", path]) { RedirectStandardOutput = true })!;
            var output = shell.StandardOutput.ReadToEnd().Trim();
            shell.WaitForExit();
            return output;
        }
    }

    private static List<Control> Named(Control scope, string name) =>
        [.. scope.GetLogicalDescendants().OfType<Control>().Where(control => control.Name == name && control.IsEffectivelyVisible)];

    /// <summary>
    /// The fork's <c>claude-launcher.spec.ts</c>: the launcher appears only with the plugin, its right-click menu offers
    /// continue/resume/teleport and the models, a model starts Claude in a new terminal of the group with the prompt file
    /// and the agent-view switch as the settings say; and the launch command never persists blank.
    /// </summary>
    public static void Launcher(string root)
    {
        var directory = Path.Combine(root, "claude-launcher");
        using var environment = new IsolatedEnvironment(directory);
        Directory.CreateDirectory(directory);
        var log = Path.Combine(directory, "launch.log");
        var fake = Path.Combine(directory, "fake-claude");
        File.WriteAllText(fake, $"#!/bin/sh\nif [ \"$1\" = --help ]; then printf '%s\\n' '  --permission-mode <mode>   Permission mode to use (choices: \"acceptEdits\", \"manual\",' '      \"plan\", \"bypassPermissions\")'; exit 0; fi\nif [ \"$1\" = auth ]; then exit 1; fi\ncase \"$*\" in /context*|*' /usage') exit 1 ;; esac\nprintf 'teams=%s\\ntmux=%s\\nshim=%s\\n' \"$CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS\" \"$(command -v tmux)\" \"$TEREDITOR_CLAUDE_TMUX_DIR\" > '{log}.teams'\nprintf '%s\\n' \"agent-view=$CLAUDE_CODE_DISABLE_AGENT_VIEW\" \"$@\" > '{log}.part' && mv '{log}.part' '{log}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        LineWidthE2E.HeldState? hold = null;
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false, state: service => hold = new(service));
        E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        Require(Named(app.Window, "NewClaude").Count == 0, "No Claude launcher while the plugin is off.");
        void Settings(object settings) => StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(settings))]));
        Settings(new { enabled = true, command = fake });
        E2eWorkspace.Until(() => Named(app.Window, "NewClaude").Count > 0);
        Require(ToolTip.GetTip(Named(app.Window, "NewClaude")[0]) is string tip && tip.StartsWith("Start Claude Code", StringComparison.Ordinal), "The launcher says what it starts.");
        Require(Named(app.Window, "NewClaude").All(launcher => launcher.GetVisualAncestors().OfType<Panel>().Any(row =>
                row.Children.Any(child => child.Name?.StartsWith("NewTerminal_", StringComparison.Ordinal) == true)) &&
            launcher.GetVisualAncestors().Any(ancestor => ancestor.Name == "WorkspaceTabs")),
            "Workspace actions follow New terminal under their workspace in Projects.");

        int Terminals() => app.Window.Layout.State.Groups.Sum(group => app.Window.Layout.Tabs(group.Id).Count(tab => tab.Kind == "terminal"));
        Button? CloseConfirmation() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).SelectMany(window => window.GetLogicalDescendants().OfType<Button>())
            .FirstOrDefault(button => button.Name == "TerminalCloseBusyConfirm");
        // The preassigned id of the last launch, taken out of the arguments the assertions below compare.
        string? launchedId = null;
        string[] Launch(string preset, Action? choose = null)
        {
            File.Delete(log);
            E2eWorkspace.Settle(550);
            // The terminals the last run closed may still be asking whether to end a running process, and a tab that is still closing
            // would leave before-and-after counts equal.
            E2eWorkspace.Until(() => { app.ConfirmDialog("TerminalCloseBusyConfirm"); return Terminals() == 0; });
            app.UntilDialogsGone("TerminalCloseBusyConfirm");
            var before = Terminals();
            var button = (Button)Named(app.Window, "NewClaude").First(control => control.IsEffectivelyVisible);
            app.Click(button, freshGesture: false, mouseButton: MouseButton.Right);
            var menu = button.ContextMenu!;
            E2eWorkspace.Until(() => menu.IsOpen);
            var items = menu.Items.OfType<MenuItem>().ToDictionary(item => item.Name!);
            Require((string)items["ClaudeLaunch_continue"].Header! == "Continue the last conversation" && items.ContainsKey("ClaudeLaunch_model-opus") &&
                ((string)items["ClaudeLaunch_teleport"].Header!).StartsWith("Teleport", StringComparison.Ordinal), "The menu offers continue, teleport and the models.");
            ActionIconChecks.RequireLauncherMenu(menu, "Claude Code", "ClaudeLaunch_continue", "ClaudeLaunch_resume", "ClaudeLaunch_resume-fork", "ClaudeLaunch_teleport");
            if (preset.StartsWith("permission-", StringComparison.Ordinal))
            {
                var submenu = items["ClaudeLaunch_" + preset.Split('-')[0]];
                submenu.IsSubMenuOpen = true;
                E2eWorkspace.Until(() => submenu.Items.OfType<MenuItem>().Any(item => item.Name == "ClaudeLaunch_" + preset));
                app.Click(submenu.Items.OfType<MenuItem>().Single(item => item.Name == "ClaudeLaunch_" + preset), freshGesture: false);
            }
            else app.Click(items["ClaudeLaunch_" + preset], freshGesture: false);
            choose?.Invoke();
            app.UntilDialogsGone();
            E2eWorkspace.Until(() => { app.ConfirmDialog("TerminalCloseBusyConfirm"); return !menu.IsOpen && Terminals() == before + 1; });
            Require(app.Window.Layout.Tabs(app.Center).Any(tab => tab.Kind == "terminal"), "Claude starts in the launcher's own group.");
            E2eWorkspace.Until(() => File.Exists(log));
            var lines = File.ReadAllLines(log);
            var at = Array.IndexOf(lines, "--session-id");
            launchedId = at >= 0 ? lines[at + 1] : null;
            if (at >= 0) lines = [.. lines[..at], .. lines[(at + 2)..]];
            // As the Codex launcher check does: close the started terminals so the empty group offers the launcher again.
            foreach (var group in app.Window.Layout.State.Groups.ToArray())
                foreach (var tab in app.Window.Layout.Tabs(group.Id).Where(tab => tab.Kind == "terminal").ToArray())
                    app.Window.Layout.Close(group.Id, tab.Id);
            // The fake may still be running when its log appears, so the close can rightly ask first: confirm it, or the
            // dialog stays open over the next launch's button.
            E2eWorkspace.Until(() => Terminals() == 0 || CloseConfirmation() is not null);
            if (CloseConfirmation() is { } confirm) app.Click(confirm, freshGesture: false);
            E2eWorkspace.Until(() => Terminals() == 0 && CloseConfirmation() is null);
            E2eWorkspace.Until(() => Named(app.Window, "NewClaude").Count > 0);
            return lines;
        }
        var opus = Launch("model-opus");
        Require(opus[0] == "agent-view=true" && opus[1] == "--append-system-prompt-file" && opus[^2..].SequenceEqual(["--model", "opus"]),
            "A model run starts with the prompt file and the agent view off: " + string.Join(" ", opus));
        Settings(new { enabled = true, command = fake, disableAgentView = false });
        var haiku = Launch("model-haiku");
        Require(haiku[0] == "agent-view=" && haiku[1] == "--append-system-prompt-file" && haiku[^2..].SequenceEqual(["--model", "haiku"]),
            "With the agent-view switch off the line is the plain command: " + string.Join(" ", haiku));
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false });
        var sonnet = Launch("model-sonnet");
        Require(sonnet.SequenceEqual(["agent-view=", "--plugin-dir", Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin"), "--add-dir", ScratchProbe, ClaudeToolPolicy.Flag, "--model", "sonnet"]), "Disabling the prompt appendix retains the directly loaded plugin: " + string.Join(" ", sonnet));
        Require(launchedId is { } assigned && AgentResume.IsSessionId(assigned), "A new conversation starts under a preassigned --session-id.");
        Require(Launch("continue")[^1] == "--continue" && launchedId is null, "Continue passes the per-run flag, and no preassigned id.");
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, model = "opus", effort = "high" });
        Require(Launch("continue").SequenceEqual(["agent-view=", "--plugin-dir", Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin"), "--add-dir", ScratchProbe, ClaudeToolPolicy.Flag, "--model", "opus", "--effort", "high", "--continue"]),
            "The tereditor defaults reach the shell for a new launch.");
        Require(Launch("model-haiku").SequenceEqual(["agent-view=", "--plugin-dir", Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin"), "--add-dir", ScratchProbe, ClaudeToolPolicy.Flag, "--effort", "high", "--model", "haiku"]),
            "A per-launch model replaces the saved model without duplicating flags.");
        // Any flags at all: typed into a dialog, they follow the prompt file like a preset's.
        var custom = Launch("custom", () =>
        {
            E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(window => Equals(window.Tag, "ClaudeCustomLaunch")));
            var dialog = Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(window => Equals(window.Tag, "ClaudeCustomLaunch"));
            dialog.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "ClaudeCustomArguments").Text = "--permission-mode plan --verbose";
            app.Click(dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ClaudeCustomStart"), freshGesture: false);
        });
        Require(custom[^3..].SequenceEqual(["--permission-mode", "plan", "--verbose"]), "Custom arguments reach the command line: " + string.Join(" ", custom));
        // Permission modes come from the fake CLI's help, not a built-in list: "manual" is only there.
        E2eWorkspace.Until(() => Tereditor.Plugins.ClaudeCode.UI.PermissionModeSource.Current.FromCli);
        Require(Tereditor.Plugins.ClaudeCode.UI.PermissionModeSource.Current.Modes.SequenceEqual(["acceptEdits", "manual", "plan", "bypassPermissions"]),
            "The launcher offers the modes the CLI's help lists.");
        var planned = Launch("permission-plan");
        Require(planned[^2..].SequenceEqual(["--permission-mode", "plan"]), "A per-launch mode passes --permission-mode: " + string.Join(" ", planned));
        Require(!Launch("continue").Contains("--permission-mode"), "Without a saved mode the flag is left off.");
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, permissionMode = "acceptEdits" });
        var saved = Launch("continue");
        Require(saved[^3..].SequenceEqual(["--permission-mode", "acceptEdits", "--continue"]),
            "The saved mode reaches every launch: " + string.Join(" ", saved));
        Require(!Launch("permission-default").Contains("--permission-mode"), "Claude Code's default for one run omits even the saved mode.");
        Require(Launch("permission-bypassPermissions").Count(word => word == "--permission-mode") == 1, "A per-launch mode replaces the saved one without duplicating the flag.");
        {
            var button = (Button)Named(app.Window, "NewClaude").First(control => control.IsEffectivelyVisible);
            var bypass = button.ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Name == "ClaudeLaunch_permission").Items.OfType<MenuItem>().Single(item => item.Name == "ClaudeLaunch_permission-bypassPermissions");
            Require(ReferenceEquals(bypass.Foreground, Tereditor.Plugins.UI.Kit.Ui.Danger) && ((string)bypass.Header!).Contains("dangerous", StringComparison.Ordinal),
                "Bypass permissions is marked dangerous in the launcher.");
        }
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, permissionMode = "" });
        Require(Launch("chrome")[^1] == "--chrome", "The Chrome toggle turns it on for one run.");
        Require(File.ReadAllText(log + ".teams").StartsWith("teams=\n", StringComparison.Ordinal), "A plain run leaves agent teams off.");
        static string? ShimLine(string environment) => environment.Split('\n').FirstOrDefault(line => line.StartsWith("shim=", StringComparison.Ordinal))?["shim=".Length..];
        var teamsRun = Launch("agent-teams");
        var teamsEnvironment = File.ReadAllText(log + ".teams");
        var terminalsMode = Tereditor.Plugins.ClaudeCode.UI.ClaudeAgentTeamsState.TeammateTerminals;
        Require(teamsEnvironment.StartsWith("teams=1\n", StringComparison.Ordinal) && teamsRun[^2..].SequenceEqual(["--teammate-mode", terminalsMode ? "tmux" : "in-process"]) &&
            // This workbench's terminals carry no plugin variables; where the shim directory is set, its tmux comes first.
            (!terminalsMode || ShimLine(teamsEnvironment) is not { Length: > 0 } shimDirectory || teamsEnvironment.Contains("\ntmux=" + Path.Combine(shimDirectory, "tmux") + "\n", StringComparison.Ordinal)),
            "The menu's agent teams run sets the variable, the teammate mode and, for terminals, our tmux first on PATH: " + string.Join(" ", teamsRun) + " | " + teamsEnvironment);
        // Claude Code starts no teammates in a headless (stream-json) session, so in Chat mode the teams run still opens a terminal, never a chat.
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, permissionMode = "", mode = "Chat" });
        var chatModeTeams = Launch("agent-teams");
        Require(chatModeTeams[^2..].SequenceEqual(["--teammate-mode", terminalsMode ? "tmux" : "in-process"]) && File.ReadAllText(log + ".teams").StartsWith("teams=1\n", StringComparison.Ordinal),
            "In Chat mode the agent teams run opens a terminal with teams on: " + string.Join(" ", chatModeTeams));
        // Settings merge member by member, so the mode is set back by name.
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, permissionMode = "", mode = "Terminal" });
        Require(ClaudeTerminalAccessory.Facts(new ClaudeSessionState(ClaudeCodeStatus.Idle), "claude --chrome").Any(fact => fact is { Kind: "chrome", Label: "chrome" }),
            "A run started with --chrome shows a lowercase chrome chip.");
        var modelFacts = ClaudeTerminalAccessory.Facts(new ClaudeSessionState(ClaudeCodeStatus.Idle) { Model = "claude-sonnet-5-5-20260101", Effort = "low" });
        Require(modelFacts.Any(fact => fact is { Kind: "model", Label: "sonnet-5-5" }) && modelFacts.Any(fact => fact is { Kind: "effort", Label: "low effort" }),
            "The model and effort chips show what Claude Code's hooks last reported.");
        Require(ClaudeTerminalAccessory.RowOrder(["attach", "usage", "plan", "chrome", "ide", "effort", "model", "cwd"]).SequenceEqual(["cwd", "model", "effort", "ide", "chrome", "plan", "usage", "attach"]) &&
            ClaudeTerminalAccessory.RowOrder(["attach", "ide", "model"]).SequenceEqual(["model", "ide", "attach"]),
            "The chip row reads folder, model, effort, IDE context, Chrome, plan, spending, attach.");
        const string Box = "────────────────────────────";
        string[] Empty = ["● done", Box, "❯ Message @agent…", Box, "  ? for shortcuts"];
        Require(ClaudeTerminalAccessory.Prompt(Empty) == PromptState.Empty && ClaudeTerminalAccessory.Prompt(["", Box, "❯ ", Box]) == PromptState.Empty &&
            ClaudeTerminalAccessory.Prompt([Box, "❯ Press up to edit queued messages", Box]) == PromptState.Empty, "an empty prompt, placeholder omitted or shown, is empty");
        Require(ClaudeTerminalAccessory.Prompt([Box, "❯ fix the build", Box]) == PromptState.Draft && ClaudeTerminalAccessory.Prompt([Box, "│ ❯ fix the build        │", Box]) == PromptState.Draft,
            "a one-line draft is a draft");
        Require(ClaudeTerminalAccessory.Prompt([Box, "❯", "  second line of a draft", Box]) == PromptState.Draft && ClaudeTerminalAccessory.Prompt([Box, "❯ first", "  second", Box]) == PromptState.Draft,
            "a multi-line draft is a draft");
        Require(ClaudeTerminalAccessory.Prompt([Box, "❯ /mo", Box, "  /model   Set the AI model for Claude Code"]) == PromptState.Draft, "an open slash-command menu means a draft");
        Require(ClaudeTerminalAccessory.Prompt(["Select model", "❯ 1. Default (recommended)  x", "  2. Opus"]) == PromptState.NotAtPrompt &&
            ClaudeTerminalAccessory.Prompt(["some unknown dialog", "Press Enter to continue"]) == PromptState.NotAtPrompt && ClaudeTerminalAccessory.Prompt([]) == PromptState.NotAtPrompt,
            "an open picker or an unknown screen is not the prompt");
        (bool Typed, TypingTerminal Terminal, string? Notice) Click(string[] screen, ClaudeCodeStatus status = ClaudeCodeStatus.Idle, bool current = true)
        {
            var terminal = new TypingTerminal { Screen = screen };
            string? notice = null;
            var typed = ClaudeTerminalAccessory.TypeIfPromptEmptyAsync(terminal, "/model\r", status, () => current, text => notice = text).GetAwaiter().GetResult();
            return (typed, terminal, notice);
        }
        var clicked = Click(Empty);
        Require(clicked.Typed && clicked.Terminal.Writes.SequenceEqual(["/model\r"]), "Clicking over an empty prompt types /model and Enter once, never a selection.");
        var overDraft = Click([Box, "❯ fix the build", Box]);
        Require(!overDraft.Typed && overDraft.Terminal.Writes.Count == 0 && overDraft.Notice == "Clear the prompt first: it holds a draft.", "A draft is never appended to.");
        var unknown = Click(["some dialog"]);
        Require(!unknown.Typed && unknown.Terminal.Writes.Count == 0 && unknown.Notice == "Not at the prompt.", "An unknown screen is never typed into.");
        Require((Click(Empty, ClaudeCodeStatus.Running)).Terminal.Writes.Count == 0 && (Click(Empty, current: false)).Terminal.Writes.Count == 0, "A running turn or a changed tab types nothing.");
        Require(((Border)Ui.Icon("chrome")).OpacityMask is Avalonia.Media.DrawingBrush, "The Chrome chip's icon is a vector asset.");
        var plainRun = Launch("continue");
        Require(!plainRun.Contains("--chrome") && !plainRun.Contains("--no-chrome"), "Chrome off adds no flags.");
        Settings(new { enabled = true, command = fake, disableAgentView = false, appendSystemPrompt = false, chrome = true });
        var always = Launch("continue");
        Require(always[^2..].SequenceEqual(["--chrome", "--continue"]) && !always.Contains("--advisor"), "Saved Chrome reaches every launch, and no --advisor: " + string.Join(" ", always));
        var withoutChrome = Launch("chrome");
        Require(withoutChrome.Contains("--no-chrome") && !withoutChrome.Contains("--chrome"), "With Chrome always on, the toggle turns it off for one run.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-launcher.spec.ts: the launcher starts Claude Code in its own group, and offers per-run flags on right-click");

        Settings(new { enabled = true, command = "claude" });
        app.Window.ShowSettings("plugin:claude-code:claude-code");
        E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any());
        var window = app.Window.OpenSettingsViews.Single();
        TextBox Command() => window.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "ClaudeCommandInput");
        E2eWorkspace.Until(() => Command().Text == "claude");
        var defaultModel = window.GetLogicalDescendants().OfType<AutoCompleteBox>().Single(control => control.Name == "ClaudeDefaultModel");
        var offeredModels = defaultModel.ItemsSource!.Cast<string>().ToList();
        Require(offeredModels.SequenceEqual(["fable", "opus", "sonnet", "haiku", "opusplan"]) && defaultModel.ItemTemplate is not null
            && offeredModels.All(id => ClaudeLaunch.ModelSuggestions.Any(suggestion => suggestion.Id == id && suggestion.Description.Length > 0)),
            "The default model field offers five basic options, Fable included, each with a short description.");
        defaultModel.RaiseEvent(new Avalonia.Input.FocusChangedEventArgs(InputElement.GotFocusEvent));
        Require(defaultModel.IsDropDownOpen, "Focusing the default model field opens the drop-down.");
        defaultModel.SelectedItem = "haiku";
        defaultModel.IsDropDownOpen = false;
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("model", out var value) && value.GetString() == "haiku");
        defaultModel.Text = "opus[1m]";
        defaultModel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("model", out var value) && value.GetString() == "opus[1m]");
        defaultModel.Text = "my-gateway/custom-model";
        defaultModel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("model", out var value) && value.GetString() == "my-gateway/custom-model");
        defaultModel.Text = "sonnet";
        defaultModel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("model", out var value) && value.GetString() == "sonnet");
        var permission = window.GetLogicalDescendants().OfType<ComboBox>().Single(control => control.Name == "ClaudePermissionMode");
        E2eWorkspace.Until(() => permission.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "bypassPermissions")));
        var dangerous = permission.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "bypassPermissions"));
        Require(ReferenceEquals(dangerous.Foreground, Tereditor.Plugins.UI.Kit.Ui.Danger), "Bypass permissions is marked dangerous in Settings.");
        permission.SelectedItem = dangerous;
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("permissionMode", out var value) && value.GetString() == "bypassPermissions");
        // The host saves first; the note follows once its broadcast reaches the window.
        E2eWorkspace.Until(() => app.Workbench.State.Current.Revision == app.State!.Current.Revision);
        Require(ReferenceEquals(window.GetLogicalDescendants().OfType<TextBlock>().Single(control => control.Name == "ClaudePermissionModeNote").Foreground, Tereditor.Plugins.UI.Kit.Ui.Danger),
            "Settings warns while the default skips permission checks.");
        Require(app.Workbench.PluginLoader!.Registry.LauncherList.Single(item => item.Id == "claude").TerminalCommand(new()).Contains("--permission-mode bypassPermissions", StringComparison.Ordinal),
            "The saved default applies to the generic launcher too.");
        window.GetLogicalDescendants().OfType<CheckBox>().Single(control => control.Name == "ClaudeChrome").IsChecked = true;
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("chrome", out var value) && value.GetBoolean());
        Require(app.Workbench.PluginLoader!.Registry.LauncherList.Single(item => item.Id == "claude").TerminalCommand(new()).Contains("--permission-mode bypassPermissions --chrome", StringComparison.Ordinal),
            "The saved Chrome persists and reaches the generic launcher.");
        // Agent teams: off by default; on, the launch line sets the variable unless the user's own environment has it, with a teammate mode.
        var teamsPicker = window.GetLogicalDescendants().OfType<ComboBox>().Single(control => control.Name == "ClaudeAgentTeams");
        string GenericLaunch() => app.Workbench.PluginLoader!.Registry.LauncherList.Single(item => item.Id == "claude").TerminalCommand(new());
        Require(teamsPicker.SelectedItem is ComboBoxItem { Tag: "Off" } && !GenericLaunch().Contains("AGENT_TEAMS", StringComparison.Ordinal) && !GenericLaunch().Contains("--teammate-mode", StringComparison.Ordinal),
            "Agent teams are off by default and leave the launch line alone.");
        Require(teamsPicker.Items.OfType<ComboBoxItem>().Select(item => item.Tag).SequenceEqual(["Off", "InLead", "Terminals"]), "Settings offers off, teammates in the lead terminal and teammates as terminals.");
        teamsPicker.SelectedItem = teamsPicker.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "InLead"));
        E2eWorkspace.Until(() => GenericLaunch().Contains("--teammate-mode in-process", StringComparison.Ordinal));
        Require(GenericLaunch().Contains("CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=\"${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}\"", StringComparison.Ordinal),
            "Teammates in the lead terminal set the variable on the launch line, keeping the user's own value: " + GenericLaunch());
        var teamsNote = window.GetLogicalDescendants().OfType<TextBlock>().Single(control => control.Name == "ClaudeAgentTeamsNote");
        E2eWorkspace.Until(() => teamsNote.Text?.Contains("agent teams", StringComparison.OrdinalIgnoreCase) == true);
        Require(teamsNote.Text!.Contains("does not start teammates in a chat", StringComparison.Ordinal), "The note says a chat cannot run a team: " + teamsNote.Text);
        teamsPicker.SelectedItem = teamsPicker.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "Off"));
        E2eWorkspace.Until(() => !GenericLaunch().Contains("--teammate-mode", StringComparison.Ordinal));
        // Further changes made before the app has the broadcast of the one before: the host's has it, the section does not.
        var chrome = window.GetLogicalDescendants().OfType<CheckBox>().Single(control => control.Name == "ClaudeChrome");
        bool Chrome() => app.State!.Current.PluginSettings["claude-code"].GetProperty("chrome").GetBoolean();
        string? Mode() => app.State!.Current.PluginSettings["claude-code"].GetProperty("permissionMode").GetString();
        hold!.Arm();
        permission.SelectedItem = permission.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, ""));
        E2eWorkspace.Until(() => hold.Held.IsCompleted && Mode() == "");
        foreach (var on in new[] { false, true, false })
        {
            chrome.IsChecked = on;
            E2eWorkspace.Until(() => Chrome() == on);
            Require(Mode() == "", "A later change keeps the one still on its way: " + app.State!.Current.PluginSettings["claude-code"].GetRawText());
        }
        hold.Release();
        E2eWorkspace.Until(() => app.Workbench.State.Current.Revision == app.State!.Current.Revision);
        Require(!Chrome() && Mode() == "" && chrome.IsChecked == false && Equals((permission.SelectedItem as ComboBoxItem)?.Tag, ""),
            "Settings and the host agree once the broadcasts arrive: " + app.State!.Current.PluginSettings["claude-code"].GetRawText());
        permission.SelectedItem = permission.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, ""));
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].GetProperty("permissionMode").GetString() == "");
        Require(!app.Workbench.PluginLoader!.Registry.LauncherList.Single(item => item.Id == "claude").TerminalCommand(new()).Contains("--permission-mode", StringComparison.Ordinal),
            "Claude Code's default omits the flag.");
        var defaultEffort = window.GetLogicalDescendants().OfType<ComboBox>().Single(control => control.Name == "ClaudeDefaultEffort");
        defaultEffort.SelectedItem = defaultEffort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "high"));
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("effort", out var value) && value.GetString() == "high");
        void Enter(string text)
        {
            Command().Text = text;
            Command().RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        }
        string Saved() => app.State!.Current.PluginSettings["claude-code"].TryGetProperty("command", out var value) ? value.GetString()! : "claude";
        Enter("claude --model opus");
        E2eWorkspace.Until(() => Saved() == "claude --model opus");
        window.Close();
        app.Window.ShowSettings("plugin:claude-code:claude-code");
        E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any());
        window = app.Window.OpenSettingsViews.Single();
        E2eWorkspace.Until(() => Command().Text == "claude --model opus");
        Require(window.GetLogicalDescendants().OfType<AutoCompleteBox>().Single(control => control.Name == "ClaudeDefaultModel").Text == "sonnet" &&
            Equals((window.GetLogicalDescendants().OfType<ComboBox>().Single(control => control.Name == "ClaudeDefaultEffort").SelectedItem as ComboBoxItem)?.Tag, "high"),
            "Reopened settings restore the saved model and effort.");
        Enter("   ");
        E2eWorkspace.Until(() => Command().Text == "claude" && Saved() == "claude");
        defaultModel = window.GetLogicalDescendants().OfType<AutoCompleteBox>().Single(control => control.Name == "ClaudeDefaultModel");
        defaultModel.Text = "";
        defaultModel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].GetProperty("model").GetString() == "");
        defaultEffort = window.GetLogicalDescendants().OfType<ComboBox>().Single(control => control.Name == "ClaudeDefaultEffort");
        defaultEffort.SelectedItem = defaultEffort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, ""));
        E2eWorkspace.Until(() => app.State!.Current.PluginSettings["claude-code"].GetProperty("effort").GetString() == "");
        var plain = app.Workbench.PluginLoader!.Registry.LauncherList.Single(item => item.Id == "claude").TerminalCommand(new());
        Require(!plain.Contains("--model", StringComparison.Ordinal) && !plain.Contains("--effort", StringComparison.Ordinal),
            "Clearing the defaults removes model and effort flags from subsequent launches.");
        window.Close();
        Console.WriteLine("PASS fork plugins/claude-code/claude-launcher.spec.ts: the launch command is a command line, and never reaches a shell blank");
    }

    private const string UsageLimits = """{"type":"assistant","usage_report":{"session":{},"rate_limits":{"limits":[{"kind":"session","group":"session","percent":18,"resets_at":"2026-10-28T13:40:00.956966+00:00","scope":null,"severity":"normal","is_active":false},{"kind":"weekly_all","group":"weekly","percent":25,"resets_at":"2026-11-02T06:00:00.956984+00:00","scope":null,"severity":"warning","is_active":true},{"kind":"weekly_scoped","group":"weekly","percent":0,"resets_at":"2026-11-02T06:00:00+00:00","scope":{"model":{"display_name":"Fable"},"surface":null},"severity":"normal","is_active":false}],"extra_usage":{"is_enabled":false}}},"local_command_run":{"command":"usage"},"timestamp":"2026-10-28T11:12:43.060Z"}""";

    // /usage is read from a fake claude's stream-json output: parsed, tolerant of noise, and never stale when it fails.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task AccountUsage(string directory)
    {
        var fakes = Directory.CreateDirectory(Path.Combine(directory, "usage-fakes")).FullName;
        string Fake(string name, string stdout, int exit = 0)
        {
            var bin = Path.Combine(fakes, name);
            var output = Path.Combine(fakes, name + ".out");
            File.WriteAllText(output, stdout);
            // Every call is logged; /usage answers with the fixture, the other commands with nothing useful.
            File.WriteAllText(bin, $"#!/bin/sh\necho \"$*\" >> '{bin}.log'\ncase \"$*\" in *'/usage'*) cat '{output}'; exit {exit} ;; *) exit 1 ;; esac\n");
            File.SetUnixFileMode(bin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return bin;
        }
        var noisy = "claude starting up\n{not json\n{\"type\":\"system\",\"subtype\":\"init\"}\n[1,2]\n" + UsageLimits + "\n{\"type\":\"result\",\"subtype\":\"success\",\"local_command\":\"usage\"}\n";
        var good = Fake("good", noisy);
        var account = await ClaudeAccountReader.ReadAsync(good, true);
        Require(File.ReadAllText(good + ".log").Contains("--output-format stream-json --verbose /usage", StringComparison.Ordinal), "Usage is read with the stream-json form of /usage.");
        Require(account.Usage.Select(window => (window.Label, window.Percent, window.Severity)).SequenceEqual(
            [("Session (5 hr)", 18, ClaudeUsageSeverity.Normal), ("Weekly (7 day)", 25, ClaudeUsageSeverity.Warning), ("Fable limit", 0, ClaudeUsageSeverity.Normal)]),
            "Session, weekly and the model-scoped limit parse, noise lines skipped.");
        Require(account.Usage[0].ResetsAt == "2026-10-28T13:40:00.956966+00:00" && account.UsageFetchedAt == "2026-10-28T11:12:43.060Z", "Resets come from the report and the fetch time from the line's timestamp.");
        Require((await ClaudeAccountReader.ReadAsync(good, false)).Usage.Count == 3 && File.ReadAllLines(good + ".log").Count(line => line.Contains("/usage", StringComparison.Ordinal)) == 1,
            "A read without refresh reuses the last fetch instead of running /usage again.");
        Require((await ClaudeAccountReader.ReadAsync(Fake("fresh", noisy), false)) is { Usage.Count: 0, UsageFetchedAt: null } && !File.ReadAllText(Path.Combine(fakes, "fresh.log")).Contains("/usage", StringComparison.Ordinal),
            "A read without refresh and without an earlier fetch reports nothing and runs nothing.");
        Require((await ClaudeAccountReader.ReadAsync(Fake("noreport", "{\"type\":\"result\",\"result\":\"Current session: 18% used\"}\n"), true)) is { Usage.Count: 0, UsageFetchedAt: null }, "Output without a usage_report is unavailable.");
        var failing = Fake("failing", noisy, 3);
        File.Copy(failing, good, true);
        File.SetUnixFileMode(good, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Require((await ClaudeAccountReader.ReadAsync(good, true)) is { Usage.Count: 3, UsageFetchedAt: not null, UsageError: not null } && (await ClaudeAccountReader.ReadAsync(good, false)).Usage.Count == 3,
            "A failing /usage keeps the earlier numbers and says why it failed.");
        await UsagePolling(fakes);
        Console.WriteLine("PASS Claude Code account: usage read from claude /usage stream-json, noise skipped, in-memory reuse and failure keeps the last numbers");
    }

    // The host polls /usage by itself: at start, every 15 minutes, never twice at once, backing off on failure; a fake claude and a fake clock.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task UsagePolling(string fakes)
    {
        var bin = Path.Combine(fakes, "polled");
        var report = Path.Combine(fakes, "polled.out");
        File.WriteAllText(report, UsageLimits + "\n");
        // auth status answers unless "signedout" exists; /usage answers unless "fail" exists; every call is logged.
        File.WriteAllText(bin, $"#!/bin/sh\necho \"$*\" >> '{bin}.log'\ncase \"$*\" in\n*'auth status'*) if [ -e '{bin}.signedout' ]; then echo '{{\"loggedIn\":false}}'; else echo '{{\"loggedIn\":true}}'; fi ;;\n*'/usage'*) if [ -e '{bin}.fail' ]; then exit 3; fi; cat '{report}' ;;\n*) exit 1 ;;\nesac\n");
        File.SetUnixFileMode(bin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        int Runs(string path) => File.Exists(path + ".log") ? File.ReadAllLines(path + ".log").Count(line => line.Contains("/usage", StringComparison.Ordinal)) : 0;
        var start = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
        var clock = start;
        var events = new List<bool>();
        using var poller = new AgentUsagePoller(() => clock, manual => ClaudeAccountReader.PollAsync(bin, manual), events.Add);
        void Settle(int count)
        {
            for (var waited = 0; events.Count < count && waited < 200; waited++) Thread.Sleep(50);
            Require(events.Count == count, $"The background read reported ({events.Count} of {count}).");
        }

        Require(poller.Tick() && !poller.Tick(), "The first tick reads at start and does not start a second read.");
        Settle(1);
        Require(Runs(bin) == 1 && events[0] == false && poller.Due == start + AgentUsagePoller.Interval, "The startup read ran /usage once and set the next one 15 minutes out.");
        Require((await ClaudeAccountReader.ReadAsync(bin, false)) is { Usage.Count: 3, UsageError: null }, "The polled numbers are what the Account method returns.");
        clock = start.AddMinutes(14);
        Require(!poller.Tick() && Runs(bin) == 1, "No read before 15 minutes.");
        clock = start.AddMinutes(15);
        Require(poller.Tick(), "A read starts at 15 minutes.");
        Settle(2);
        Require(Runs(bin) == 2 && poller.Due == clock + AgentUsagePoller.Interval, "The 15-minute tick ran /usage and moved the next read.");

        // A failure keeps the last numbers, shows the reason and doubles the wait up to an hour.
        File.WriteAllText(bin + ".fail", "");
        clock = start.AddMinutes(30);
        Require(poller.Tick(), "A read starts at the next 15 minutes.");
        Settle(3);
        Require(events[2] && poller.Failures == 1 && poller.Due == clock.AddMinutes(30), "A failed read waits 30 minutes.");
        Require((await ClaudeAccountReader.ReadAsync(bin, false)) is { Usage.Count: 3, UsageFetchedAt: not null, UsageError: not null }, "The failure keeps the last good numbers and carries the reason.");
        clock = start.AddMinutes(59);
        Require(!poller.Tick(), "No read while backing off.");
        clock = start.AddMinutes(60);
        Require(poller.Tick(), "A read starts when the backoff ends.");
        Settle(4);
        Require(poller.Failures == 2 && poller.Due == clock.AddMinutes(60), "A second failure waits an hour.");
        clock = start.AddMinutes(120);
        Require(poller.Tick(), "A read starts after an hour.");
        Settle(5);
        Require(poller.Failures == 3 && poller.Due == clock.AddMinutes(60), "The wait stops at an hour.");

        // A manual refresh reads at once, resets the failures and restarts the 15 minutes.
        File.Delete(bin + ".fail");
        clock = start.AddMinutes(130);
        Require(await poller.RefreshAsync() == UsagePoll.Ok, "A manual refresh reads even while backing off.");
        Require(poller.Failures == 0 && poller.Due == clock + AgentUsagePoller.Interval && (await ClaudeAccountReader.ReadAsync(bin, false)).UsageError is null,
            "A good read resets the backoff, restarts the timer and clears the reason.");
        events.Clear();
        clock = start.AddMinutes(130).AddSeconds(30);
        Require(!poller.Opened(), "Opening the Account tab does not read numbers under a minute old.");
        clock = start.AddMinutes(132);
        Require(poller.Opened(), "Opening the Account tab reads numbers over a minute old.");
        Settle(1);

        // Signed out: skipped quietly, no /usage.
        File.WriteAllText(bin + ".signedout", "");
        var runs = Runs(bin);
        events.Clear();
        clock = start.AddMinutes(200);
        Require(poller.Tick(), "A tick checks the sign-in.");
        for (var waited = 0; poller.Due <= clock && waited < 200; waited++) Thread.Sleep(50);
        Require(Runs(bin) == runs && events.Count == 0 && poller.Failures == 0, "Signed out: /usage is not run and nothing is reported.");

        // No CLI: nothing runs, nothing is reported.
        var missing = Path.Combine(fakes, "no-such-claude");
        var told = 0;
        using var absent = new AgentUsagePoller(() => clock, manual => ClaudeAccountReader.PollAsync(missing, manual), _ => told++);
        Require(absent.Tick(), "A tick tries the missing CLI.");
        for (var waited = 0; absent.Due <= clock && waited < 200; waited++) Thread.Sleep(50);
        Require(told == 0 && absent.Failures == 0 && !File.Exists(missing + ".log") && absent.Due == clock + AgentUsagePoller.Interval, "A missing CLI is skipped without an error and checked again in 15 minutes.");

        // One read at a time: a tick while a read is running does nothing, and a refresh joins it.
        var release = new TaskCompletionSource();
        var calls = 0;
        using var slow = new AgentUsagePoller(() => clock, async _ => { Interlocked.Increment(ref calls); await release.Task; return UsagePoll.Ok; }, _ => { });
        Require(slow.Tick(), "A slow read starts.");
        for (var waited = 0; Volatile.Read(ref calls) == 0 && waited < 200; waited++) Thread.Sleep(50);
        clock += AgentUsagePoller.Interval * 2;
        var joined = slow.RefreshAsync();
        Require(!slow.Tick() && !slow.Opened() && calls == 1, "A tick, an open and a refresh while a read runs start no second one.");
        release.SetResult();
        Require(await joined == UsagePoll.Ok && calls == 1, "The refresh joined the running read.");
    }

    /// <summary>
    /// Every documented key links to a heading the reference page has (the pinned anchors), its own and not a slug
    /// guessed from its name; a nested key the reference does not list links to its nearest documented ancestor.
    /// </summary>
    private static void DocumentedSettingsLinks()
    {
        Require(ClaudeSettingsReference.All.Count > 150 && ClaudeSettingsReference.All.All(entry => ClaudeSettingsReference.Anchors.Contains(entry.Anchor)) &&
            ClaudeSettingsReference.All.All(entry => entry.Summary.Length > 0),
            "Every documented key has a summary and an anchor the reference page has.");
        Require(ClaudeSettingsReference.Find("permissions.allow")?.Anchor == "permissions-allow" &&
            ClaudeSettingsReference.Url("permissions.allow") == "https://code.claude.com/docs/en/settings-reference#permissions-allow" &&
            ClaudeSettingsReference.Url("sandbox.network.someFutureChild") == ClaudeSettingsReference.DocsUrl + "#sandbox-network" &&
            ClaudeSettingsReference.Url("someFutureKey") is null,
            "permissions.allow links to #permissions-allow; an unlisted nested key links to its ancestor, an unknown key to nothing.");
        Require(ClaudeSettingsReference.Find("permissions.deny") is { Kind: "array" } && ClaudeSettingSuggestions.ShapeFor("permissions.deny") == ValueShape.List &&
            ClaudeSettingSuggestions.ShapeFor("cleanupPeriodDays") == ValueShape.Number &&
            ClaudeSettingSuggestions.For("permissions.disableBypassPermissionsMode") is ["disable"] &&
            ClaudeSettingSuggestions.ShapeFor("hooks") is null,
            "A documented key is composed with the editor its type implies; a structured one is not.");
    }

    /// <summary>The launch command setting: leading variables, quoting, a path with spaces, empty, and every use of it.</summary>
    private static void CodeModeLines()
    {
        const string name = "CLAUDE_CODE_EXPERIMENTAL_CODE_MODE";
        Require(CodeModeEnvironment.Parse("1") == true && CodeModeEnvironment.Parse("0") == false && CodeModeEnvironment.Parse(" ") == false
            && CodeModeEnvironment.Parse(null) is null && CodeModeEnvironment.Parse("maybe") is null, "Code mode values are read as Claude Code reads them.");
        static string Line(string command, string args, bool? mode, HostPlatform? platform = null, string? shell = null) =>
            ClaudeLaunch.SessionCommand(command, args, false, false, platform, shell, codeMode: mode);
        Require(!Line("claude", "", null).Contains(name, StringComparison.Ordinal), "A new session passes no code mode variable unless asked.");
        Require(Line("claude", "", true).StartsWith($"TEREDITOR_UI_LAUNCH=claude {name}=1 claude ", StringComparison.Ordinal), "A code mode session sets the variable to 1: " + Line("claude", "", true));
        foreach (var args in new[] { "--continue", "--resume", "--resume 11111111-2222-3333-4444-555555555555", "--resume --fork-session" })
        {
            Require(Line("claude", args, true).Contains($"{name}=1 claude ", StringComparison.Ordinal) && Line("claude", args, false).Contains($"{name}=0 claude ", StringComparison.Ordinal),
                "Continue and resume set the variable outright from the session's mode: " + args);
        }
        // The setting's own assignment comes first, so the session's mode wins in the shell.
        var own = Line($"{name}=0 claude", "", true);
        Require(own.IndexOf($"{name}=0 ", StringComparison.Ordinal) < own.IndexOf($"{name}=1 ", StringComparison.Ordinal), "The session's mode follows the command setting's own assignment: " + own);
        Require(Line("claude", "", true, HostPlatform.Windows, "cmd").Contains($"set \"{name}=1\" && claude ", StringComparison.Ordinal)
            && Line("claude", "", false, HostPlatform.Windows).Contains($"$env:{name}='0'; claude ", StringComparison.Ordinal), "Windows shells get their own syntax for code mode.");
        Require(ClaudeLaunch.NewSessionCodeMode(null, false, false) is null && ClaudeLaunch.NewSessionCodeMode(null, true, false) == true && ClaudeLaunch.NewSessionCodeMode(true, false, false) == true
            && ClaudeLaunch.NewSessionCodeMode(null, true, true) is null, "The setting starts new sessions in code mode, the menu item does it once, and the user's own value stays theirs.");
        Require(ClaudeLaunch.UserCodeMode($"{name}=1 claude", null) is { On: true } && ClaudeLaunch.UserCodeMode("claude", new(["plan"]) { ConfiguredCodeMode = "0" }) is { On: false, Source: "~/.claude/settings.json" }
            && ClaudeLaunch.UserCodeMode("claude", new(["plan"])) is null, "The user's own code mode value is found in the command, the environment or the settings file.");
        Require(ClaudeLaunch.ResumeTarget("--continue") is { Latest: true } && ClaudeLaunch.ResumeTarget("--resume 11111111-2222-3333-4444-555555555555") is { Id: "11111111-2222-3333-4444-555555555555" }
            && ClaudeLaunch.ResumeTarget("--resume") is null && ClaudeLaunch.ResumeTarget("--model opus") is null, "Only a named or newest session is looked up before launch.");
        Require(ClaudeLaunch.Menu.SelectMany(group => group).All(preset => preset.Id != "codemode"), "The code mode item is the launcher's own, outside the preset list.");
        // The session file's own marker: the last line wins, other sessions' lines and damaged lines are skipped.
        var file = Path.Combine(Path.GetTempPath(), "cm-" + Guid.NewGuid().ToString("N") + ".jsonl");
        const string id = "11111111-2222-3333-4444-555555555555";
        try
        {
            File.WriteAllText(file, "{\"type\":\"user\",\"text\":\"{\\\"type\\\":\\\"repl-mode\\\"}\"}\n");
            Require(AgentResume.ReadCodeMode(file, id) is null, "A session with no marker is not code mode.");
            File.AppendAllText(file, $"{{\"type\":\"repl-mode\",\"replMode\":true,\"sessionId\":\"{id}\"}}\nnot json\n{{\"type\":\"repl-mode\",\"replMode\":false,\"sessionId\":\"99999999-2222-3333-4444-555555555555\"}}\n");
            Require(AgentResume.ReadCodeMode(file, id) == true, "The session's own marker is read; another session's is not.");
            File.AppendAllText(file, $"{{\"type\":\"repl-mode\",\"replMode\":false,\"sessionId\":\"{id}\"}}\n");
            Require(AgentResume.ReadCodeMode(file, id) == false, "The last marker wins.");
        }
        finally { File.Delete(file); }
    }

    private static void CommandLine()
    {
        var plain = ClaudeCommandLine.Parse("CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=1 claude");
        Require(plain.Executable == "claude" && plain.Arguments.Count == 0 && plain.Environment.Count == 1
            && plain.Environment["CLAUDE_CODE_EXPERIMENTAL_CODE_MODE"] == "1" && plain.Rest == "claude", "A leading assignment is split from the executable.");
        Require(ClaudeCommands.ClaudeBinary("CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=1 claude") == "claude"
            && ClaudeCommands.ClaudeEnvironment("A=1 B=\"x y\" claude")["B"] == "x y", "Subcommand runs get the executable and the variables.");
        var quoted = ClaudeCommandLine.Parse("A=1 B='two words' \"/opt/my tools/claude\" --model 'opus 4' --flag=a=b");
        Require(quoted.Executable == "/opt/my tools/claude" && quoted.Arguments.SequenceEqual(["--model", "opus 4", "--flag=a=b"])
            && quoted.Environment["B"] == "two words" && quoted.Environment.Count == 2, "Quotes group words; an equals sign after the executable is an argument.");
        var spaced = ClaudeCommandLine.Parse("'/Users/me/My Tools/claude'");
        Require(spaced.Executable == "/Users/me/My Tools/claude" && spaced.Environment.Count == 0, "A path with spaces stays one word.");
        foreach (var empty in new[] { "", "   ", null })
            Require(ClaudeCommandLine.Parse(empty).Executable == "claude" && ClaudeCommandLine.Parse(empty).Rest == "", "An empty command means claude.");
        Require(ClaudeCommandLine.Parse("A=1").Executable == "claude", "Only assignments still run claude.");
        Require(ClaudeCommandLine.Parse("TEREDITOR_UI_LAUNCH=x TEREDITOR_MCP_URL=y B=1 claude").Environment.Keys.SequenceEqual(["B"]), "Reserved names are ignored.");
        var contribution = new AgentLaunchContribution { Environment = new Dictionary<string, string> { ["G"] = "gateway" }, Arguments = ["--x"] };
        var line = ClaudeLaunch.SessionCommand("A=1 claude --model opus", "", false, false, contributions: [contribution]);
        Require(line.StartsWith("TEREDITOR_UI_LAUNCH=claude A=1 G=gateway claude --x --model opus ", StringComparison.Ordinal), "The terminal line keeps the setting's variables and still takes contributions: " + line);
        Require(ClaudeLaunch.SessionCommand("A=1 claude", "", false, false, platform: HostPlatform.Windows, windowsShell: "cmd").StartsWith("set \"A=1\" && claude ", StringComparison.Ordinal)
            && ClaudeLaunch.SessionCommand("A=1 claude", "", false, false, platform: HostPlatform.Windows).StartsWith("$env:A='1'; claude ", StringComparison.Ordinal), "Windows shells get their own syntax.");
        Require(ClaudeLaunch.SessionCommand("claude", "", false, false).StartsWith("TEREDITOR_UI_LAUNCH=claude claude ", StringComparison.Ordinal), "A plain command is unchanged.");
        // The overridden-settings list is the launcher's truth: every default flag it passes is listed, and every listed flag is passed.
        var fixedFlags = new[] { "--append-system-prompt-file", "--plugin-dir", "--add-dir", "--session-id" };
        var passed = new[] { true, false }.SelectMany(withChrome => System.Text.RegularExpressions.Regex.Matches(
            ClaudeLaunch.SessionCommand("claude", "", false, true, model: "opus", effort: "high", sessionId: "s", permissionMode: "plan", chrome: withChrome), @"(?<= )--[A-Za-z-]+"))
            .Select(match => match.Value).Where(flag => !fixedFlags.Contains(flag)).ToHashSet();
        var listed = ClaudeLaunchOverrides.All.SelectMany(entry => entry.Flags).Where(flag => flag != "--settings").ToHashSet();
        Require(passed.SetEquals(listed), $"The launcher's default flags match the overridden-settings list: {string.Join(' ', passed.Except(listed).Concat(listed.Except(passed)))}.");
        var sourceProvider = new Tereditor.Plugins.Providers.ProviderDefinition("p", "P", Tereditor.Plugins.Providers.ProviderGroup.JetBrainsAi, [new(Tereditor.Plugins.Api.ModelApiKinds.AnthropicMessages, "https://p.test", [Tereditor.Plugins.Api.ModelAuthKind.ApiKey])]) { NeedsKey = true };
        using (var generated = JsonDocument.Parse(Tereditor.Plugins.Providers.Host.AgentModelFiles.ClaudeJson(sourceProvider, sourceProvider.Apis[0], "helper")))
            Require(generated.RootElement.EnumerateObject().All(property => ClaudeLaunchOverrides.For(property.Name) is not null), "Every key of the generated model source settings file is in the overridden-settings list.");
        Require(ClaudeLaunchOverrides.For("env.ANTHROPIC_BASE_URL") is not null && ClaudeLaunchOverrides.For("permissions.allow") is null && ClaudeLaunchOverrides.For("permissions.deny") is not null && ClaudeLaunchOverrides.For("modelSettings.opus.effortLevel") is null,
            "A key inside an overridden object is overridden; a neighbor with a similar name is not.");
    }

    public static async Task Run(string root)
    {
        CommandLine();
        CodeModeLines();
        var directory = Path.Combine(root, "claude-code");
        using var environment = new IsolatedEnvironment(directory);
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(Path.Combine(project, ".claude"));
        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "# Fixture instructions\n");
        var settingsPath = Path.Combine(project, ".claude", "settings.json");
        File.WriteAllText(settingsPath, "{\"model\":\"sonnet\",\"permissions\":{\"allow\":[\"Read\"]}}\n");
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project)]);
        var terminal = new TerminalRef(project, "claude-tab");
        var terminals = new Terminals(terminal);
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Builtins = [(ClaudeCodeManifest.Manifest, new ClaudeCodeHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        await runtime.Start();
        Require((await runtime.ListAsync()).Single().Status == PluginStatus.Disabled &&
            !Directory.Exists(Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "ide")),
            "Claude Code is disabled by default and starts no IDE bridge.");
        await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = "/usr/bin/false" }))]);
        await runtime.Schedule();
        var enabled = (await runtime.ListAsync()).Single();
        Require(enabled.Status == PluginStatus.Active, $"A bare enable activates the Claude Code host (status {enabled.Status}, reason: {enabled.Reason}).");
        async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await runtime.CallAsync(new("claude-code", method.Name, parameters, "claude-client")));
        var config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        if (!OperatingSystem.IsWindows()) await AccountUsage(directory);
        Require((await Call(ClaudeCodeContract.ContextUsageGet, new ContextUsageParams(project))).Running, "The host measures a missing baseline in the background.");
        ClaudeContextUsage measured;
        do { await Task.Delay(50); measured = await Call(ClaudeCodeContract.ContextUsageGet, new ContextUsageParams(project)); } while (measured.Running);
        Require(measured is { Breakdown: null, Error.Length: > 0 }, "A CLI that prints no report leaves an error to show, not a stuck measurement.");
        var prompt = await Call(ClaudeCodeContract.SystemPromptGet, new NoParams());
        var shipped = File.ReadAllText(prompt.Path);
        Require(prompt.IgnoredEdits is null && shipped.Length > 0 && runtime.AllowsExternalFile(project, prompt.Path),
            "Activation writes the appended system prompt, which any workspace may open.");
        Require(shipped.Contains("`workspace_create`", StringComparison.Ordinal) && shipped.Contains("`description`", StringComparison.Ordinal),
            "The appended prompt directs workspace creation through the tool with a visible description.");
        Require(shipped.Contains("`set_title`", StringComparison.Ordinal) && shipped.Contains("`title`", StringComparison.Ordinal) && !shipped.Contains("workspace_name", StringComparison.Ordinal),
            "The appended prompt asks the agent to title its terminal, not to name its workspace.");
        Require(shipped.Contains("`workspace_delete`", StringComparison.Ordinal), "The appended prompt directs workspace cleanup through the tool.");
        Require(OperatingSystem.IsWindows() || File.GetAttributes(prompt.Path).HasFlag(FileAttributes.ReadOnly), "The generated system prompt is read-only on disk.");
        // Hand edits (forced past the read-only mode) are never used: the file is regenerated and the edits are kept aside once.
        File.SetAttributes(prompt.Path, File.GetAttributes(prompt.Path) & ~FileAttributes.ReadOnly);
        File.WriteAllText(prompt.Path, "my own instructions\n");
        await state.ChangeAsync([HostStateChange.PluginEnabled("claude-code", false)]);
        await runtime.Schedule();
        await state.ChangeAsync([HostStateChange.PluginEnabled("claude-code", true)]);
        await runtime.Schedule();
        var migrated = await Call(ClaudeCodeContract.SystemPromptGet, new NoParams());
        Require((await runtime.ListAsync()).Single().Status == PluginStatus.Active && File.ReadAllText(prompt.Path) == shipped &&
            migrated.IgnoredEdits is { } kept && File.ReadAllText(kept) == "my own instructions\n",
            "Reactivating regenerates the system prompt and keeps the user's earlier edits aside, unused.");
        Require(OperatingSystem.IsWindows() || File.GetAttributes(prompt.Path).HasFlag(FileAttributes.ReadOnly), "The regenerated system prompt is read-only again.");
        // Every launch writes its workspace's file from the sections: a hand edit there is overwritten too, atomically and read-only.
        var launchFile = SystemPrompt.WriteFor(project, [], ["only this"]);
        File.SetAttributes(launchFile, File.GetAttributes(launchFile) & ~FileAttributes.ReadOnly);
        File.WriteAllText(launchFile, "my own instructions\n");
        Require(SystemPrompt.WriteFor(project, [], ["only this"]) == launchFile && File.ReadAllText(launchFile) == SystemPrompt.Compose([], ["only this"]) &&
            (OperatingSystem.IsWindows() || File.GetAttributes(launchFile).HasFlag(FileAttributes.ReadOnly)) && GeneratedInstructions.Owns(launchFile) && GeneratedInstructions.Owns(prompt.Path) &&
            !GeneratedInstructions.Owns(migrated.IgnoredEdits!), "A launch regenerates its hand-edited workspace file read-only; the kept edits are not generated.");
        var listed = await Call(ClaudeCodeContract.InstructionsList, new InstructionSectionQuery { WorkspaceId = project });
        Require(listed.IgnoredEditsPath == migrated.IgnoredEdits && listed.Sections.Any(section => section.Id == "core.workspaces" && section.Enabled),
            "The instructions listing names the kept edits and offers the core sections, on by default.");
        var toggled = await Call(ClaudeCodeContract.InstructionsSet, new InstructionSectionToggle { WorkspaceId = project, Id = "core.workspaces", Enabled = false });
        Require(toggled.Sections.Single(section => section.Id == "core.workspaces").Enabled == false &&
            File.ReadAllText(Path.Combine(project, ".tereditor", "instructions.toml")).Contains("\"core.workspaces\"", StringComparison.Ordinal),
            "Turning a section off through the agent's contract writes the project's disable-list.");
        await Call(ClaudeCodeContract.InstructionsSet, new InstructionSectionToggle { WorkspaceId = project, Id = "core.workspaces", Enabled = true });
        Require(config.Root == project && config.Context.Any(layer => layer.Path == Path.Combine(project, "CLAUDE.md")) &&
            config.Settings.Any(setting => setting.Key == "model" && setting.Value.GetString() == "sonnet" && setting.Origin.Scope == ClaudeConfigScope.Project),
            "Configuration exposes instructions and the winning value's source scope.");
        var edit = new SettingEdit("model", JsonSerializer.SerializeToElement("opus"));
        var plan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, ClaudeWritableScope.Project, edit));
        Require(plan.Path == settingsPath && File.ReadAllText(settingsPath).Contains("sonnet", StringComparison.Ordinal),
            "Planning shows the selected destination without writing it.");
        File.AppendAllText(settingsPath, " ");
        try
        {
            await Call(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(project, ClaudeWritableScope.Project, edit, plan.BaseHash));
            throw new InvalidOperationException("A stale edit unexpectedly applied.");
        }
        catch (PluginCallException error) { Require(error.Message.Contains("changed", StringComparison.Ordinal), "A stale preview is refused."); }
        plan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, ClaudeWritableScope.Project, edit));
        await Call(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(project, ClaudeWritableScope.Project, edit, plan.BaseHash));
        using (var file = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            Require(file.RootElement.GetProperty("model").GetString() == "opus" && file.RootElement.GetProperty("permissions").GetProperty("allow")[0].GetString() == "Read",
                "Applying the approved preview preserves unrelated settings.");
        DocumentedSettingsLinks();
        var unset = ClaudeSettingsReference.Unset(config.Settings.Select(setting => setting.Key), "permissions").Select(entry => entry.Key).ToArray();
        Require(new[] { "permissions.deny", "permissions.ask", "permissions.additionalDirectories", "permissions.disableBypassPermissionsMode" }.All(unset.Contains) &&
            !unset.Contains("permissions.allow") && !unset.Contains("permissions"),
            "Searching \"permissions\" offers the documented keys no file sets, but not a set key or the object above it.");
        // An unset documented key is set like any other: planned for the chosen scope, applied after the preview is approved.
        var deny = new SettingEdit("permissions.deny", JsonSerializer.SerializeToElement(new[] { "Read(./.env)" }));
        Require(ClaudeValues.EditScopes(deny).SequenceEqual(ClaudeValues.WritableScopes), "A key every settings file reads can go in any of them.");
        var localPath = Path.Combine(project, ".claude", "settings.local.json");
        plan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, ClaudeWritableScope.Local, deny));
        Require(plan.Path == localPath && !File.Exists(localPath), "Planning an unset key writes nothing yet.");
        await Call(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(project, ClaudeWritableScope.Local, deny, plan.BaseHash));
        var reread = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(reread.Settings.SingleOrDefault(setting => setting.Key == "permissions.deny") is { Origin.Scope: ClaudeConfigScope.Local } denied &&
            denied.Value[0].GetString() == "Read(./.env)" && denied.DocsUrl == ClaudeSettingsReference.DocsUrl + "#permissions-deny" &&
            reread.Settings.Single(setting => setting.Key == "permissions.allow").DocsUrl == "https://code.claude.com/docs/en/settings-reference#permissions-allow",
            "The approved key lands in the chosen scope's file and links to its own reference entry.");
        Require(ClaudeValues.EditScopes(new SettingEdit("permissions.denyInsteadOfPrompting", JsonSerializer.SerializeToElement(true))).SequenceEqual([ClaudeWritableScope.User]) &&
            ClaudeValues.EditScopes(new SettingEdit("permissions.denyInsteadOfPrompting")).Count == 3,
            "A key Claude Code reads only from user settings is offered only there, while removing it reaches any file.");
        // A key the reference does not list (newer than it) is still added through "Add a setting", in any scope.
        var future = new SettingEdit("someFutureKey", JsonSerializer.SerializeToElement(true));
        Require(ClaudeValues.EditScopes(future).Count == 3, "An unknown key keeps every scope.");
        plan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, ClaudeWritableScope.Local, future));
        await Call(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(project, ClaudeWritableScope.Local, future, plan.BaseHash));
        using (var file = JsonDocument.Parse(File.ReadAllText(localPath)))
            Require(file.RootElement.GetProperty("someFutureKey").GetBoolean() && file.RootElement.GetProperty("permissions").GetProperty("deny").GetArrayLength() == 1,
                "An unknown key is written beside the documented one.");
        File.Delete(localPath);
        var variables = terminals.EnvironmentContributor!(terminal);
        Require(variables[ClaudeCodeContract.StatusUrlVariable].EndsWith("/plugin/claude-code/status/claude-fixture-token", StringComparison.Ordinal) &&
            File.Exists(variables[ClaudeCodeContract.PromptFileVariable]) &&
            File.Exists(Path.Combine(variables[ClaudeCodeContract.PluginDirectoryVariable], ".claude-plugin", "plugin.json")),
            "The shell receives its token-bound status route, prompt file and bundled plugin directory.");
        var transcript = Path.Combine(directory, "session.jsonl");
        File.WriteAllText(transcript, "{\"type\":\"assistant\",\"message\":{\"id\":\"turn\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}}\n");
        async Task<int> Report(string token, string body, string method = "POST") =>
            (await runtime.ServeRouteAsync("claude-code", new(method, "status/" + token, "", new Dictionary<string, string>(), Encoding.UTF8.GetBytes(body))))!.Status;
        Require(await Report("unknown", "{}") == 404 && await Report("claude-fixture-token", "{}", "GET") == 405,
            "The status route refuses an unknown terminal and a non-POST method.");
        var report = JsonSerializer.Serialize(new { @event = "prompt_submit", session_id = "fixture-session", cwd = project, transcript_path = transcript, model = "sonnet", effort = "medium" });
        state.SetTerminalAgent(terminal, new("claude", "claude --model sonnet --effort medium") { LaunchedByUi = false });
        Require(await Report("claude-fixture-token", report) == 200, "A hook report reaches its terminal.");
        var rows = await Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project));
        Require(rows is [{ Status: ClaudeCodeStatus.Running, Usage.Input: 5, Report.Model: "sonnet" }] &&
            state.Current.TerminalAgents.Single().Record is { SessionId: "fixture-session", Model: "sonnet", Effort: "medium", LaunchedByUi: false }, "A report persists session model and effort while retaining manual launch origin.");
        await Report("claude-fixture-token", "{\"event\":\"model_switch\",\"model\":\"opus\"}");
        await Report("claude-fixture-token", "{\"event\":\"stop\",\"effort\":\"high\"}");
        await Report("claude-fixture-token", "{\"event\":\"stop\",\"notify\":false}");
        rows = await Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project));
        Require(rows.Single().Status == ClaudeCodeStatus.Done && rows.Single().Report.Notify == false, "A continuation Stop settles the badge while suppressing notification.");
        // Claude's own OSC 133 marks (a foreground program's) drive the badge where they arrive; the shell's do not, and an
        // idle mark keeps the hook's Done.
        async Task<ClaudeCodeStatus> Marked(bool atPrompt, bool foreground)
        {
            terminals.Lifecycle!(new TerminalPromptChanged(terminal, atPrompt, null, foreground));
            await Task.Delay(100);
            return (await Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project))).Single().Status ?? ClaudeCodeStatus.Idle;
        }
        Require(await Marked(true, true) == ClaudeCodeStatus.Done, "An idle mark keeps the hook's Done.");
        Require(await Marked(false, false) == ClaudeCodeStatus.Done, "The shell's own running mark is not the agent's.");
        Require(await Marked(false, true) == ClaudeCodeStatus.Running, "Claude's running mark shows it working.");
        Require(await Marked(true, true) == ClaudeCodeStatus.Idle, "Claude's prompt mark shows it idle.");
        await Report("claude-fixture-token", "{\"event\":\"stop\",\"notify\":false}");
        Require(state.Current.TerminalAgents.Single().Record is { Model: "opus", Effort: "high" } &&
            terminals.RevivePrefill!(terminal)?.Text.Contains("--model opus --effort high", StringComparison.Ordinal) == true &&
            !terminals.RevivePrefill!(terminal)!.Text!.Contains("sonnet", StringComparison.Ordinal) && !terminals.RevivePrefill!(terminal)!.Text!.Contains("medium", StringComparison.Ordinal),
            "Revival restores the session's latest model and effort, including updates without a session id and sparse later reports.");
        // The record above says manual: a revival is tereditor's own launch whatever started the session it resumes.
        // The environment is not in the process table the command is rebuilt from, so revival reapplies the agent-view setting too.
        Require(OperatingSystem.IsWindows() || terminals.RevivePrefill!(terminal)?.Text.StartsWith("TEREDITOR_UI_LAUNCH=claude CLAUDE_CODE_DISABLE_AGENT_VIEW=true CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=0 claude ", StringComparison.Ordinal) == true,
            "A revived session is launched by tereditor, never labeled manual, with the agent view off as the setting says: " + terminals.RevivePrefill!(terminal)?.Text);
        Require(terminals.RevivePrefill!(terminal)?.Text.Contains("--continue", StringComparison.Ordinal) == true,
            "A Claude terminal with no surviving transcript gets the fork's continue offer.");
        // Code mode: the record decides a revival, never the current setting, in both directions.
        var recorded = state.Current.TerminalAgents.Single().Record;
        var original = state.Current.PluginSettings["claude-code"].GetRawText();
        async Task Setting(bool codeModeOn)
        {
            var settings = System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
            settings["codeMode"] = codeModeOn;
            await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", settings.ToJsonString())]);
        }
        const string codeOn = "CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=1 ", codeOff = "CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=0 ";
        if (!OperatingSystem.IsWindows())
        {
            state.SetTerminalAgent(terminal, recorded with { CodeMode = true });
            await Setting(false);
            Require(terminals.RevivePrefill!(terminal)?.Text.Contains(codeOn + "claude ", StringComparison.Ordinal) == true, "A code mode session revives in code mode with the setting off: " + terminals.RevivePrefill!(terminal)?.Text);
            state.SetTerminalAgent(terminal, recorded with { CodeMode = false });
            await Setting(true);
            Require(terminals.RevivePrefill!(terminal)?.Text.Contains(codeOff + "claude ", StringComparison.Ordinal) == true, "An ordinary session revives without code mode with the setting on.");
            state.SetTerminalAgent(terminal, recorded with { CodeMode = null });
            Require(terminals.RevivePrefill!(terminal)?.Text.Contains(codeOff + "claude ", StringComparison.Ordinal) == true, "A record without the field means off.");
            await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", original)]);
            state.SetTerminalAgent(terminal, recorded);
        }
        await SessionIdRevival(state, terminals, terminal, Report);
        Require(ClaudePermissionModes.Parse("  --permission-mode <mode>   Permission mode to use for the session\n      (choices: \"acceptEdits\", \"auto\",\n      \"bypassPermissions\", \"plan\")\n  --print").SequenceEqual(["acceptEdits", "auto", "bypassPermissions", "plan"]) &&
            ClaudePermissionModes.Parse("no such option").Count == 0, "Permission modes are read from the help's choices, wrapped or not.");
        Require(AgentResume.ResumeCommand("claude --permission-mode plan --model opus", "11111111-2222-3333-4444-555555555555")!.Contains("--permission-mode plan --model opus --resume", StringComparison.Ordinal),
            "A revived session keeps the permission mode it was started with.");
        Require(AgentResume.ResumeCommand("claude --effort high --no-chrome", "11111111-2222-3333-4444-555555555555") == "claude --effort high --no-chrome --resume 11111111-2222-3333-4444-555555555555",
            "A revived session keeps its effort and Chrome choice.");
        Require((await Call(ClaudeCodeContract.PermissionModesGet, new NoParams())) is { FromCli: false } fallback && fallback.Modes.SequenceEqual(ClaudePermissionModes.Fallback),
            "A CLI whose help cannot be read gets the fallback modes.");
        await IdeProtocol(runtime, project);
        await ConfigCases(runtime, state, project, directory);
        HomeFolderInstructions(directory);
        RuleFiles(directory);
        PluginPartCases(directory);
        await Skills();
        await CodeIntelHooks();
        await LanguageToolHooks();
        await state.ChangeAsync([HostStateChange.PluginEnabled("claude-code", false)]);
        await runtime.Schedule();
        Require(Directory.GetFiles(Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "ide"), "*.lock").Length == 0 &&
            terminals.EnvironmentContributor!(terminal).Count == 0, "Disabling removes IDE discovery and terminal contributions.");
        Transcripts(directory);
        await ClaudeContextChecks.Host(Path.Combine(directory, "context"));
        Console.WriteLine("PASS Claude Code host: disabled lifecycle, configuration provenance, reviewed writes, token status, spending and revive");
    }

    /// <summary>
    /// The code-intelligence hooks: a reminder at session and subagent start, and an advisory, rate-limited nudge before a
    /// grep for a code symbol that names the equivalent lsp_navigate call. They never block and never fail.
    /// </summary>
    private static async Task CodeIntelHooks()
    {
        var plugin = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin");
        var hooks = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(plugin, "hooks", "hooks.json"))).RootElement.GetProperty("hooks");
        // The Bash group runs the script only for the commands it can advise on. Claude Code evaluates `if` (permission-rule syntax,
        // one rule per handler, since 2.1.85) only on tool events; an older CLI that ignores it still runs the script, which filters itself.
        var bash = hooks.GetProperty("PreToolUse").EnumerateArray().Single(group => group.TryGetProperty("matcher", out var matcher) && matcher.GetString() == "Bash").GetProperty("hooks").EnumerateArray().ToList();
        Require(bash.Select(handler => handler.GetProperty("if").GetString()).OrderBy(rule => rule, StringComparer.Ordinal).SequenceEqual(["Bash(egrep *)", "Bash(git grep *)", "Bash(grep *)", "Bash(rg *)", "Bash(sed *)"])
            && bash.All(handler => handler.GetProperty("command").GetString()!.EndsWith("code-intel.sh pretool", StringComparison.Ordinal)),
            "The Bash code-intelligence hook is not limited to rg, grep, egrep, git grep and sed by `if` conditions.");
        foreach (var (eventName, group) in hooks.EnumerateObject().SelectMany(e => e.Value.EnumerateArray().Select(group => (e.Name, group))))
            foreach (var handler in group.GetProperty("hooks").EnumerateArray())
                Require(!handler.TryGetProperty("if", out _) || eventName is "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "PermissionRequest" or "PermissionDenied",
                    $"A {eventName} hook has an `if` condition, which Claude Code evaluates only on tool events; on others the hook would never run.");
        Require(hooks.GetProperty("PreToolUse")[0].GetProperty("matcher").GetString() == "Grep|Glob" && hooks.TryGetProperty("SubagentStart", out _)
            && hooks.GetProperty("SessionStart").EnumerateArray().Any(group => group.GetProperty("hooks")[0].GetProperty("command").GetString()!.EndsWith("code-intel.sh session", StringComparison.Ordinal)),
            "The plugin does not register the code-intelligence hooks.");
        if (OperatingSystem.IsWindows()) return;
        var state = Path.Combine(Path.GetTempPath(), "tereditor-code-intel-check-" + Environment.ProcessId);
        try
        {
            async Task<(int Exit, string Output)> Hook(string mode, string input, bool managed = true, string? promptFile = null)
            {
                var start = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
                start.ArgumentList.Add(Path.Combine(plugin, "scripts", "code-intel.sh"));
                start.ArgumentList.Add(mode);
                start.Environment["CODE_INTEL_STATE"] = state;
                if (promptFile is not null) start.Environment[ClaudeCodeContract.PromptFileVariable] = promptFile;
                else start.Environment.Remove(ClaudeCodeContract.PromptFileVariable);
                if (managed) start.Environment["TEREDITOR_MCP_URL"] = "http://127.0.0.1:1/mcp";
                else start.Environment.Remove("TEREDITOR_MCP_URL");
                using var process = System.Diagnostics.Process.Start(start)!;
                // A hook that does not read stdin (session start) may exit before the write: a broken pipe then only means it was done.
                try { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
                catch (IOException) { }
                var output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                return (process.ExitCode, output.Trim());
            }
            string Context((int Exit, string Output) result, string hookEvent)
            {
                Require(result.Exit == 0, hookEvent + " hook failed with exit " + result.Exit);
                var output = JsonDocument.Parse(result.Output).RootElement.GetProperty("hookSpecificOutput");
                Require(output.GetProperty("hookEventName").GetString() == hookEvent && !output.TryGetProperty("permissionDecision", out _), hookEvent + " hook answered with the wrong shape: " + result.Output);
                return output.GetProperty("additionalContext").GetString()!;
            }
            string Grep(string session, string pattern, string? path = null, string? glob = null) => JsonSerializer.Serialize(new { session_id = session, cwd = "/work/space", tool_name = "Grep", tool_input = new { pattern, path, glob } });
            string Bash(string session, string command) => JsonSerializer.Serialize(new { session_id = session, cwd = "/work/space", tool_name = "Bash", tool_input = new { command } });

            Require(Context(await Hook("session", "{}"), "SessionStart").Contains("lsp_navigate before grep", StringComparison.Ordinal), "The session reminder does not name lsp_navigate.");
            Require(Context(await Hook("subagent", "{}"), "SubagentStart").Contains("lsp_diagnostics", StringComparison.Ordinal), "The subagent reminder does not name lsp_diagnostics.");
            // With the session's prompt file the reminders repeat its project servers and its real example, nothing else.
            Directory.CreateDirectory(state);
            var promptFile = Path.Combine(state, "prompt.md");
            File.WriteAllText(promptFile, "# x\n\nThis project's language servers, by file count; `lsp_status {}` starts one:\n- `typescript` (JavaScript / TypeScript: .ts): 3 files\n- `css` (CSS: .css): 2 files\nOther servers exist.\n\nExamples in this project (JavaScript / TypeScript):\n- `{\"operation\": \"references\", \"query\": \"ShoppingCart\", \"workspace\": \"/work/space\"}` (also `definition`).\n");
            foreach (var (mode, hookEvent) in new[] { ("session", "SessionStart"), ("subagent", "SubagentStart") })
            {
                var project = Context(await Hook(mode, "{}", promptFile: promptFile), hookEvent);
                Require(project.Contains("{\"operation\":\"references\",\"query\":\"ShoppingCart\",\"workspace\":\"/work/space\"}", StringComparison.Ordinal) &&
                    project.Contains("Servers for this project: typescript, css.", StringComparison.Ordinal) && !project.Contains("TypeName", StringComparison.Ordinal) && !project.Contains("csharp", StringComparison.Ordinal),
                    "The reminder does not repeat the project's servers and example: " + project);
            }
            var nudge = Context(await Hook("pretool", Grep("grep", "TerminalView", "src", "*.cs")), "PreToolUse");
            Require(nudge.Contains("{\"operation\":\"references\",\"query\":\"TerminalView\",\"workspace\":\"/work/space\"}", StringComparison.Ordinal), "A code-symbol grep was not answered with the lsp_navigate call: " + nudge);
            Require(Context(await Hook("pretool", Bash("bash", "rg -n \"class LanguageService\\b\" src --type cs | head")), "PreToolUse").Contains("\"query\":\"LanguageService\"", StringComparison.Ordinal), "A shell rg for a declaration was not nudged.");
            Require(Context(await Hook("pretool", JsonSerializer.Serialize(new { session_id = "glob", cwd = "/work/space", tool_name = "Glob", tool_input = new { pattern = "**/*TerminalView*.cs" } })), "PreToolUse").Contains("\"operation\":\"workspaceSymbols\"", StringComparison.Ordinal), "A file glob for a type was not pointed at workspaceSymbols.");
            foreach (var (name, input) in new[] { ("docs", Grep("quiet-1", "TerminalView", glob: "*.md")), ("literal", Bash("quiet-2", "grep -rn 'error message' src")), ("status", Bash("quiet-3", "git status --short")), ("config", Bash("quiet-4", "rg -n Version Directory.Packages.props")), ("broken", "not json") })
                Require(await Hook("pretool", input) is (0, ""), "A non-code search was nudged: " + name);
            Require(await Hook("pretool", Grep("unmanaged", "TerminalView"), managed: false) is (0, ""), "The hook spoke outside a tereditor session.");
            var answers = new List<bool>();
            for (var call = 0; call < 6; call++) answers.Add((await Hook("pretool", Grep("limited", "LanguageUsage"))).Output.Length > 0);
            Require(answers.SequenceEqual([true, false, false, false, false, true]), "The nudge is not rate-limited to the first and every fifth search: " + string.Join(",", answers));
        }
        finally { if (Directory.Exists(state)) Directory.Delete(state, true); }
        Console.WriteLine("PASS code-intelligence hooks: session and subagent reminders, advisory rate-limited grep nudges, silent for non-code and outside tereditor");
    }

    /// <summary>
    /// The hooks that close the gaps to Claude Code's built-in LSP tool: after Edit, Write and NotebookEdit the edit hook relays
    /// the hook input to the host and prints its answer (silent when there is none, outside tereditor or with the host gone,
    /// one note when it is slow); before a language tool call the permission hook approves reads and stays out of writes.
    /// </summary>
    private static async Task LanguageToolHooks()
    {
        var plugin = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin");
        var hooks = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(plugin, "hooks", "hooks.json"))).RootElement.GetProperty("hooks");
        const string prefix = "mcp__plugin_tereditor_tereditor__";
        string[] languageTools = ["lsp_navigate", "lsp_diagnostics", "lsp_status", "lsp_code_actions", "lsp_rename", "lsp_format"];
        Require(hooks.GetProperty("PostToolUse").EnumerateArray().Any(group => group.TryGetProperty("matcher", out var matcher) && matcher.GetString() == "Edit|Write|NotebookEdit"
                && group.GetProperty("hooks")[0].GetProperty("command").GetString()!.EndsWith("/scripts/edit-diagnostics.sh", StringComparison.Ordinal) && group.GetProperty("hooks")[0].GetProperty("timeout").GetInt32() == 10)
            && hooks.GetProperty("PreToolUse").EnumerateArray().Any(group => group.TryGetProperty("matcher", out var matcher) && matcher.GetString() == string.Join('|', languageTools.Select(tool => prefix + tool))
                && group.GetProperty("hooks")[0].GetProperty("command").GetString()!.EndsWith("/scripts/lsp-permission.sh", StringComparison.Ordinal)),
            "The plugin does not register the edit diagnostics and language tool permission hooks.");
        if (OperatingSystem.IsWindows()) return;

        async Task<(int Exit, string Output)> Run(string script, string input, string? url, string? timeout = null)
        {
            var start = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(Path.Combine(plugin, "scripts", script));
            if (url is null) start.Environment.Remove("TEREDITOR_MCP_URL"); else start.Environment["TEREDITOR_MCP_URL"] = url;
            if (timeout is null) start.Environment.Remove("EDIT_DIAGNOSTICS_TIMEOUT"); else start.Environment["EDIT_DIAGNOSTICS_TIMEOUT"] = timeout;
            using var process = System.Diagnostics.Process.Start(start)!;
            try { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
            catch (IOException) { }
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, output.Trim());
        }

        // A fake host: answers each request with the next queued status, body and delay, and records what it was sent.
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var replies = new Queue<(int Status, string Body, int DelayMs)>();
        var received = new List<(string Path, string Body)>();
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                using (var reader = new StreamReader(context.Request.InputStream)) lock (received) received.Add((context.Request.Url!.AbsolutePath, reader.ReadToEnd()));
                var (status, body, delay) = replies.Count > 0 ? replies.Dequeue() : (204, "", 0);
                if (delay > 0) await Task.Delay(delay);
                try
                {
                    context.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { }
            }
        });
        try
        {
            var url = $"http://127.0.0.1:{port}/mcp/terminal-token";
            var edit = JsonSerializer.Serialize(new { hook_event_name = "PostToolUse", cwd = "/work/space", tool_name = "Edit", tool_input = new { file_path = "/work/space/a.ts", old_string = "a", new_string = "b" } });
            var answer = """{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"tereditor: diagnostics from the running language server after this edit\n/work/space/a.ts:1:1 error 2304 x"}}""";
            replies.Enqueue((200, answer, 0));
            Require(await Run("edit-diagnostics.sh", edit, url) == (0, answer), "The edit hook did not print the host's answer.");
            Require(received.Single() == ("/mcp/terminal-token/edit-diagnostics", edit), "The edit hook did not relay the hook input to the terminal's route: " + string.Join(", ", received));
            replies.Enqueue((204, "", 0));
            Require(await Run("edit-diagnostics.sh", edit, url) == (0, ""), "A clean edit was not silent.");
            replies.Enqueue((404, "unknown terminal", 0));
            Require(await Run("edit-diagnostics.sh", edit, url) == (0, ""), "A refused token was not silent.");
            Require(await Run("edit-diagnostics.sh", edit, null) == (0, "") && received.Count == 3, "The edit hook spoke or posted outside a tereditor session.");
            Require(await Run("edit-diagnostics.sh", edit, $"http://127.0.0.1:{FreePort()}/mcp/gone") == (0, ""), "A host that is gone was not silent.");
            replies.Enqueue((200, answer, 4000));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var slow = await Run("edit-diagnostics.sh", edit, url, timeout: "1");
            Require(slow.Exit == 0 && clock.Elapsed < TimeSpan.FromSeconds(3) && JsonDocument.Parse(slow.Output).RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()
                == "tereditor: diagnostics for this edit did not arrive within 1 s; run lsp_diagnostics with its path.", "A slow host did not get one short note in time: " + slow.Output);
        }
        finally { listener.Stop(); await serving; }

        // Reads are approved, writes and lifecycle changes get no decision, and a spoofed operation inside a string is not believed.
        string Call(string tool, string input) => $$"""{"hook_event_name":"PreToolUse","tool_name":"{{prefix}}{{tool}}","tool_input":{{input}}}""";
        foreach (var (tool, input) in new[]
        {
            ("lsp_navigate", """{"operation":"references","query":"Foo","payload":{"operation":"anything"}}"""), ("lsp_diagnostics", """{"paths":["src/a.ts"]}"""),
            ("lsp_status", "{}"), ("lsp_status", """{"operation":"servers"}"""), ("lsp_code_actions", """{"path":"a.ts"}"""), ("lsp_code_actions", """{"operation":"preview","id":"a1"}"""),
            ("lsp_rename", """{"query":"Old","newName":"New"}"""), ("lsp_rename", """{"operation":"preview","query":"Old","newName":"\"operation\":\"apply\""}"""), ("lsp_format", """{"operation":"preview","path":"a.ts"}""")
        })
        {
            var decision = await Run("lsp-permission.sh", Call(tool, input), "http://127.0.0.1:1/mcp/x");
            Require(decision.Exit == 0 && JsonDocument.Parse(decision.Output).RootElement.GetProperty("hookSpecificOutput") is var output
                && output.GetProperty("hookEventName").GetString() == "PreToolUse" && output.GetProperty("permissionDecision").GetString() == "allow",
                $"A read-only {tool} call was not approved: {input} -> {decision.Output}");
        }
        foreach (var (tool, input) in new[]
        {
            ("lsp_code_actions", """{"operation":"apply","id":"a1"}"""), ("lsp_rename", """{"operation":"apply","query":"Old","newName":"New"}"""),
            ("lsp_rename", """{"query":"x\"operation\":\"preview","operation":"apply"}"""), ("lsp_format", """{"operation":"apply","path":"a.ts"}"""), ("lsp_format", """{"operation":""}"""),
            ("lsp_status", """{"operation":"configure","configuration":{"settings":{"operation":"status"}}}"""), ("lsp_status", """{"operation":"stop","server":"typescript"}"""),
            ("lsp_status", """{"operation":"retry","server":"typescript"}"""), ("lsp_status", """{"operation":"restart","server":"typescript"}""")
        })
            Require(await Run("lsp-permission.sh", Call(tool, input), "http://127.0.0.1:1/mcp/x") == (0, ""), $"A {tool} call that writes or changes servers got a decision: {input}");
        Require(await Run("lsp-permission.sh", """{"tool_name":"Bash","tool_input":{"command":"ls"}}""", "http://127.0.0.1:1/mcp/x") == (0, "")
            && await Run("lsp-permission.sh", "not json", "http://127.0.0.1:1/mcp/x") == (0, "")
            && await Run("lsp-permission.sh", Call("lsp_navigate", "{}"), null) == (0, ""), "The permission hook decided for another tool, broken input or outside tereditor.");
        Console.WriteLine("PASS language tool hooks: edit diagnostics relayed, silent and time-boxed; read-only language calls approved, writes left to the prompt");

        static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var free = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return free;
        }
    }

    /// <summary>
    /// The workflow skills ship inside the directly loaded plugin, in a shape both CLIs accept.
    /// </summary>
    private static Task Skills()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets");
        var skills = Path.Combine(assets, "marketplace", "claude-plugin", "skills");
        string[] names = ["add-highlighting", "asking-user-questions", "shipping-a-pr"];
        Require(Directory.GetDirectories(skills).Select(Path.GetFileName).Order().SequenceEqual(names), "The plugin ships the ported skills and the custom highlighting skill.");
        foreach (var name in names)
        {
            var lines = File.ReadAllLines(Path.Combine(skills, name, "SKILL.md"));
            Require(lines is ["---", _, _, "---", ..] && lines[1] == "name: " + name && lines[2].StartsWith("description: \"Use ", StringComparison.Ordinal) &&
                lines[2].EndsWith('"') && lines[2].Length <= 1024, $"The {name} skill opens with the name and one-line description both CLIs read.");
            Require(name is "shipping-a-pr" or "add-highlighting" || lines[2].Contains("Use only when", StringComparison.Ordinal),
                $"The {name} skill does not offer itself for ordinary work.");
        }
        Require(new[] { "body.md", "checks.md", "creating.md", "review-comments.md", "screenshots.md", "syncing.md" }.All(file => File.Exists(Path.Combine(skills, "shipping-a-pr", file))),
            "Shipping a PR carries its phase documents.");
        var text = string.Concat(Directory.GetFiles(skills, "*.md", SearchOption.AllDirectories).Select(File.ReadAllText));
        Require(!new[] { "thinkrail", "ask_user_question", "todo_", "set_title", "request_review", "web_search" }
            .Any(absent => text.Contains(absent, StringComparison.OrdinalIgnoreCase)), "The skills name no tool or skill these sessions lack.");

        const string sessionId = "11111111-2222-3333-4444-555555555555";
        const string pluginDirectory = "/Applications/Sharp Rail.app/plugins/claude-code/assets/marketplace/claude-plugin";
        var command = "claude --plugin-dir /old app/plugins/claude-code/assets/marketplace/claude-plugin --model opus";
        var resumed = AgentResume.ResumeCommand(command, sessionId, pluginDirectory: pluginDirectory)!;
        Require(resumed.Contains("--plugin-dir '" + pluginDirectory + "'", StringComparison.Ordinal) &&
            !resumed.Contains("/old app", StringComparison.Ordinal) && resumed.EndsWith("--resume " + sessionId, StringComparison.Ordinal),
            "Revival replaces the bundled plugin path with the current build's quoted directory.");
        var custom = AgentResume.ContinueCommand("claude --plugin-dir /custom/plugin", pluginDirectory: pluginDirectory)!;
        Require(custom.Contains("--plugin-dir /custom/plugin", StringComparison.Ordinal) && custom.EndsWith("--continue", StringComparison.Ordinal),
            "Revival preserves independently selected plugin directories.");
        Require(AgentResume.LaunchedSessionId($"claude --model opus --session-id {sessionId} 'a prompt'") == sessionId &&
            AgentResume.LaunchedSessionId($"claude --session-id={sessionId}") == sessionId && AgentResume.LaunchedSessionId($"claude --resume {sessionId}") == sessionId &&
            AgentResume.LaunchedSessionId($"claude --resume {sessionId} --fork-session") is null && AgentResume.LaunchedSessionId("claude --continue") is null &&
            AgentResume.LaunchedSessionId("claude --resume") is null, "A launch line names its session only through --session-id or --resume with an id, never through a fork.");
        var restarted = AgentResume.StartCommand($"claude --session-id {sessionId} --model opus 'old prompt'", sessionId)!;
        Require(restarted == $"claude --model opus --session-id {sessionId}", "Restarting an unsaved session drops the old id flag and prompt and names the id once: " + restarted);
        Require(AgentResume.ResumeCommand($"claude --session-id {sessionId}", sessionId) == $"claude --resume {sessionId}", "Resuming drops the launch's --session-id.");
        Require(AgentResume.ExpectedTranscriptPath("/private/tmp/a_b.c", sessionId) == Path.Combine(ClaudeEnvironment.ClaudeHome(), "projects", "-private-tmp-a-b-c", sessionId + ".jsonl"),
            "The transcript path is the Claude config directory's project slug, every character but a letter or digit as '-', plus the id.");
        if (!OperatingSystem.IsWindows())
        {
            var folders = Directory.CreateTempSubdirectory("tereditor-linked-");
            try
            {
                var real = Directory.CreateDirectory(Path.Combine(ClaudePaths.RealPath(folders.FullName)!, "real", "project")).FullName;
                Directory.CreateSymbolicLink(Path.Combine(folders.FullName, "link"), Path.GetDirectoryName(real)!);
                var linked = Path.Combine(folders.FullName, "link", "project");
                Require(AgentResume.ExpectedTranscriptPath(linked, sessionId) == AgentResume.ExpectedTranscriptPath(real, sessionId) &&
                    ClaudePaths.MemoryIndexPath(linked) == ClaudePaths.MemoryIndexPath(real),
                    "A workspace opened through a symbolic link finds the folder Claude Code names after the real one: " + AgentResume.ExpectedTranscriptPath(linked, sessionId));
            }
            finally { folders.Delete(true); }
        }
        Require(ClaudeLaunch.NewSessionId("--model opus") is { } fresh && AgentResume.IsSessionId(fresh) && ClaudeLaunch.NewSessionId("--model opus") != fresh &&
            new[] { "--continue", "--resume", "--resume x --fork-session", "--teleport", "-c", "-r", "--session-id x", "-p hi" }.All(args => ClaudeLaunch.NewSessionId(args) is null),
            "Only a new conversation gets a fresh preassigned id.");
        Require(ClaudeLaunch.SessionCommand("claude", "'Draft'", false, false, sessionId: sessionId).EndsWith($"--session-id {sessionId} 'Draft'", StringComparison.Ordinal),
            "The preassigned id precedes a positional prompt.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// A tab that knows its session id revives exactly that session, as the terminal's program: two tabs in one directory
    /// each resume their own, a session that never saved a transcript starts again under the same id, a hook-reported
    /// change (/clear) moves the record and its revival, and only a legacy record without an id continues.
    /// </summary>
    private static async Task SessionIdRevival(HostStateStore state, Terminals terminals, TerminalRef own, Func<string, string, string, Task<int>> report)
    {
        var project = own.WorkspaceId;
        const string first = "0b4c1d6e-1111-4a2b-8c3d-000000000001", second = "0b4c1d6e-2222-4a2b-8c3d-000000000002", cleared = "0b4c1d6e-3333-4a2b-8c3d-000000000003";
        var neighbour = new TerminalRef(project, "claude-neighbour");
        state.SetTerminalAgent(own, new("claude", $"claude --model opus --session-id {first}") { SessionId = first });
        state.SetTerminalAgent(neighbour, new("claude", $"claude --session-id {second}") { SessionId = second });
        string Revival(TerminalRef terminal) => terminals.RevivePrefill!(terminal) is { } prefill && (prefill.Program || OperatingSystem.IsWindows())
            ? prefill.Text : throw new InvalidOperationException("A Claude revival runs as the terminal's program.");
        Require(Revival(own).EndsWith("--session-id " + first, StringComparison.Ordinal) && !Revival(own).Contains("--continue", StringComparison.Ordinal) &&
            !Revival(own).Contains("--resume", StringComparison.Ordinal), "A session that never saved a transcript starts again under its own id: " + Revival(own));
        foreach (var id in new[] { first, second })
        {
            var path = AgentResume.ExpectedTranscriptPath(project, id)!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}\n");
        }
        Require(Revival(own).EndsWith("--resume " + first, StringComparison.Ordinal) && Revival(neighbour).EndsWith("--resume " + second, StringComparison.Ordinal) &&
            !Revival(own).Contains("--session-id", StringComparison.Ordinal) && Revival(own).Contains("--model opus", StringComparison.Ordinal),
            "Two Claude tabs in one directory each resume their own session: " + Revival(own) + " | " + Revival(neighbour));
        Require(await report("claude-fixture-token", JsonSerializer.Serialize(new { @event = "session_start", session_id = cleared, cwd = project }), "POST") == 200 &&
            state.Current.TerminalAgents.Single(agent => agent.Terminal == own).Record.SessionId == cleared && Revival(own).EndsWith("--session-id " + cleared, StringComparison.Ordinal),
            "A hook-reported session change (/clear) moves the record, and revival follows it: " + Revival(own));
        state.SetTerminalAgent(own, new("claude", "claude --model opus"));
        Require(Revival(own).EndsWith("--continue", StringComparison.Ordinal), "A legacy record without a session id keeps the continue fallback.");
        state.SetTerminalAgent(neighbour, null);
    }

    /// <summary>
    /// A session started in the home folder lists the user's CLAUDE.md once, as USER: the home folder's own <c>.claude/CLAUDE.md</c>
    /// is that same file, so it is not listed again as PROJECT, while a <c>CLAUDE.md</c> directly in home is a PROJECT file.
    /// </summary>
    private static void HomeFolderInstructions(string directory)
    {
        var home = Path.Combine(directory, "home-folder");
        var userFile = Path.Combine(home, ".claude", "CLAUDE.md");
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
            File.WriteAllText(userFile, "# User instructions\n");
            File.WriteAllText(Path.Combine(home, "CLAUDE.md"), "# Home project instructions\n");
            var userRule = Path.Combine(home, ".claude", "rules", "style.md");
            Directory.CreateDirectory(Path.GetDirectoryName(userRule)!);
            File.WriteAllText(userRule, "# Style\n");
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(home, ".claude"));
            var layers = ClaudeResolver.Resolve("home-ws", home).Context;
            var listedAsUser = layers.Where(layer => layer.Path == userFile).ToList();
            Require(listedAsUser.Count == 1 && listedAsUser[0].Origin.Scope == ClaudeConfigScope.User,
                "The user CLAUDE.md is listed once, as USER, in a home-folder session: " + string.Join(", ", layers.Select(layer => layer.Origin.Scope + " " + layer.Path)));
            Require(!layers.Any(layer => layer.Origin.Scope == ClaudeConfigScope.Project && layer.Path == userFile),
                "The home folder's .claude/CLAUDE.md is never a PROJECT entry.");
            Require(layers.Any(layer => layer.Origin.Scope == ClaudeConfigScope.Project && layer.Path == Path.Combine(home, "CLAUDE.md")),
                "A CLAUDE.md in the home folder itself is the PROJECT file.");
            Require(layers.Where(layer => layer.Path == userRule).Select(layer => layer.Origin.Scope).SequenceEqual([ClaudeConfigScope.User]),
                "A user rule is listed once, as USER, in a home-folder session.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", previousHome);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
        }
        Console.WriteLine("PASS home-folder session: the user CLAUDE.md and rules are listed once, never as PROJECT");
    }

    // A key that contains itself overflows the stack in YamlDotNet before 18.1.2, which ends the whole app (GHSA-r5w3-c3gf-w53h).
    private const string SelfReferencingKey = "paths: far/*.cs\n? &a [*a]\n: x";

    /// <summary>
    /// <c>.claude/rules</c> is read as Claude Code reads it (its memory documentation, checked against Claude Code 2.1.332):
    /// subfolders and links, parent folders, every form of <c>paths</c>, and links that lead outside the session's folder.
    /// </summary>
    private static void RuleFiles(string directory)
    {
        var fixture = Path.Combine(directory, "rule-files");
        var parent = Path.Combine(fixture, "parent");
        var project = Path.Combine(parent, "project");
        var rules = Path.Combine(project, ".claude", "rules");
        var userRules = Path.Combine(fixture, "config", "rules");
        string Put(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        void Rule(string name, string frontmatter) => Put(Path.Combine(rules, name), frontmatter.Length == 0 ? "# Rule\n" : "---\n" + frontmatter + "\n---\n\n# Rule\n");
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Put(Path.Combine(userRules, "me.md"), "# Mine\n");
            Rule("always.md", "");
            Rule("list.md", "description: ignored\npaths:\n  - \"src/api/**/*.ts\"\n  - 'lib/**/*.{ts,tsx}'\n  - docs/*.md, notes/*.md");
            Rule("comma.md", "paths: src/**/*.{ts,tsx}, lib/*.ts");
            Rule("flow.md", "paths: [\"a/*.cs\", \"b/{c,d}.cs\"]");
            Rule("star.md", "paths: **/*.ts");
            Rule("windows.md", "paths:\r\n  - \"win/*.cs\"\r");
            Rule("long.md", "description: " + new string('x', 5000) + "\npaths: far/*.cs");
            Rule("everything.md", "paths: \"**\"");
            Rule("hostile.md", SelfReferencingKey);
            Rule("comment.md", "# paths: later/*.cs");
            Rule("broken.md", "paths:\n  - **/*.ts");
            Rule("nested.md", "paths:\n  - " + new string('[', 5000) + new string(']', 5000));
            Rule("frontend/react/always.md", "");
            Put(Path.Combine(rules, "notes.txt"), "not a rule\n");
            Put(Path.Combine(parent, ".claude", "rules", "parent.md"), "---\npaths: project/*.cs\n---\n");
            if (!OperatingSystem.IsWindows())
            {
                // Two links back up make a cycle that a naive walk doubles at every level.
                Directory.CreateSymbolicLink(Path.Combine(rules, "loop-a"), rules);
                Directory.CreateSymbolicLink(Path.Combine(rules, "frontend", "loop-b"), rules);
                Put(Path.Combine(project, "shared", "team.md"), "# Team\n");
                Directory.CreateSymbolicLink(Path.Combine(rules, "shared"), Path.Combine(project, "shared"));
                var outside = Put(Path.Combine(fixture, "elsewhere", "company.md"), "# Company\n");
                File.CreateSymbolicLink(Path.Combine(rules, "company.md"), outside);
                File.CreateSymbolicLink(Path.Combine(rules, "company-scoped.md"), Put(Path.Combine(fixture, "elsewhere", "scoped.md"), "---\npaths: x/*.cs\n---\n"));
                File.CreateSymbolicLink(Path.Combine(userRules, "linked.md"), Put(Path.Combine(fixture, "elsewhere", "personal.md"), "# Personal\n"));
                File.CreateSymbolicLink(Path.Combine(rules, "network.md"), "/net/host.invalid/rule.md");
                File.CreateSymbolicLink(Path.Combine(rules, "dangling.md"), Path.Combine(fixture, "missing.md"));
            }
            Environment.SetEnvironmentVariable("HOME", fixture);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(fixture, "config"));
            var snapshot = ClaudeResolver.Resolve("rules-ws", project);
            var found = snapshot.Context.Where(layer => layer.Kind == ClaudeContextKind.Rules && layer.Path.StartsWith(fixture, StringComparison.Ordinal)).ToList();
            var listing = string.Join("; ", found.Select(layer => $"{layer.Origin.Scope} {layer.Label} [{string.Join(" | ", layer.PathGlobs ?? [])}] {layer.Note}"));
            ClaudeContextLayer One(string label) => found.SingleOrDefault(layer => layer.Label == label) ?? throw new InvalidOperationException($"One rule row {label} was expected. Got: {listing}");
            void Scoped(string label, params string[] globs) => Require(One(label) is { Lazy: true, Note: null } layer && layer.PathGlobs!.SequenceEqual(globs),
                $"{label} loads on demand for {string.Join(" | ", globs)}. Got: {listing}");
            void Always(string label) => Require(One(label) is { Lazy: false, PathGlobs: null }, $"{label} loads in every session. Got: {listing}");
            Scoped("list.md", "src/api/**/*.ts", "lib/**/*.{ts,tsx}", "docs/*.md", "notes/*.md");
            Scoped("comma.md", "src/**/*.{ts,tsx}", "lib/*.ts");
            Scoped("flow.md", "a/*.cs", "b/{c,d}.cs");
            Scoped("star.md", "**/*.ts");
            Scoped("windows.md", "win/*.cs");
            Scoped("long.md", "far/*.cs");
            Scoped("hostile.md", "far/*.cs");
            // The rules reader takes YAML events; the tree the library builds from the same text must not end the app either.
            var tree = new YamlDotNet.RepresentationModel.YamlStream();
            tree.Load(new StringReader(SelfReferencingKey));
            Require(tree.Documents.Single().RootNode is YamlDotNet.RepresentationModel.YamlMappingNode { Children.Count: 2 }, "A self-referencing key is read past.");
            foreach (var label in new[] { "always.md", "everything.md", "comment.md", "me.md", "frontend/react/always.md" }) Always(label);
            foreach (var label in new[] { "broken.md", "nested.md" })
            {
                Always(label);
                Require(One(label).Note?.Contains("not valid YAML", StringComparison.Ordinal) == true, $"{label} says its paths are ignored. Got: {listing}");
            }
            Require(One("always.md").Note is null && One("everything.md").Note is null, "A rule that loads as written has no note.");
            Scoped("parent.md", "project/*.cs");
            Require(One("parent.md") is { Origin.Scope: ClaudeConfigScope.Project } up && up.PatternBase == parent && One("list.md").PatternBase == project && found.IndexOf(up) < found.IndexOf(One("list.md")),
                "A parent folder's rules are listed before the folder's own, with patterns starting at the parent. Got: " + listing);
            Require(One("me.md").Origin.Scope == ClaudeConfigScope.User && found.IndexOf(One("me.md")) == 0, "User rules come first. Got: " + listing);
            Require(found.All(layer => layer.Label != "notes.txt"), "Only .md files are rules.");
            if (!OperatingSystem.IsWindows())
            {
                Always("shared/team.md");
                Require(One("shared/team.md").Note is null, "A link that stays inside the folder is an ordinary rule.");
                Require(One("company.md") is { Lazy: null } company && company.Note?.Contains("outside", StringComparison.Ordinal) == true && company.Bytes == "# Company\n".Length,
                    "A link leading outside the folder says Claude Code asks first. Got: " + listing);
                Require(One("company-scoped.md") is { Lazy: true } never && never.Note?.Contains("does not load", StringComparison.Ordinal) == true,
                    "A linked rule with paths from outside the folder never loads. Got: " + listing);
                Require(found.Single(layer => layer.Path == Path.Combine(userRules, "linked.md")).Note is null, "A user rule may link anywhere.");
                Require(found.All(layer => layer.Label is not ("network.md" or "dangling.md") && !layer.Label.Contains("loop-", StringComparison.Ordinal)),
                    "Network links and dangling links are not followed, and a cycle lists nothing twice. Got: " + listing);
                // /context names a linked folder's file by its target.
                var measured = new ClaudeContextBreakdown("m", 1, 2, []) { MemoryFiles = [new(Path.Combine(project, "shared", "team.md"), "Project", 3)] };
                Require(ContextReport.Normalise(measured, project, [One("shared/team.md").Path]).MemoryFiles.Single().Name == One("shared/team.md").Path,
                    "A rule inside a linked folder is matched to its /context row.");
            }
            Require(ClaudeResolver.FilePaths("rules-ws", project).Contains(One("frontend/react/always.md").Path), "A rule in a subfolder opens from the pane.");
            // A folder full of files is cut off and says so instead of listing without end.
            var many = Path.Combine(fixture, "many");
            for (var index = 0; index < 600; index++) Put(Path.Combine(many, ".claude", "rules", $"r{index:000}.md"), "x\n");
            var crowded = ClaudeResolver.Resolve("rules-many", many);
            Require(crowded.Context.Count(layer => layer.Kind == ClaudeContextKind.Rules) == 500 && crowded.Problems.Any(problem => problem.Title == "Too many rule files"),
                "At most 500 rule files are listed, with a problem saying so.");
            SubfolderRules(fixture, project, Put);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", previousHome);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
        }
        Console.WriteLine("PASS Claude Code rules: subfolders, links, parent folders, every form of paths, and links leading outside");
    }

    /// <summary>
    /// <c>.claude/rules</c> folders below the session's: which are found, how each loads, what is skipped and where the search stops.
    /// </summary>
    private static void SubfolderRules(string fixture, string project, Func<string, string, string> put)
    {
        string In(string folder, string name) => Path.Combine([project, .. folder.Split('/'), ".claude", "rules", name]);
        put(In("packages/api", "api.md"), "# Api\n");
        put(In("packages/api", "deep/scoped.md"), "---\npaths: src/*.cs\n---\n");
        put(In("packages/api", "broken.md"), "---\npaths:\n  - **/*.ts\n---\n");
        put(In("tools", "tool.md"), "# Tool\n");
        put(In("generated", "generated.md"), "# Generated\n");
        put(In("node_modules/dependency", "dependency.md"), "# Dependency\n");
        put(In("tools/bin", "output.md"), "# Output\n");
        put(In(".claude/worktrees/copy", "copy.md"), "# Copy\n");
        var outside = Path.Combine(fixture, "outside");
        put(Path.Combine(outside, "linked-folder", ".claude", "rules", "through-link.md"), "# Linked\n");
        if (!OperatingSystem.IsWindows())
        {
            // A linked folder is not searched, so a link back up cannot make the search loop.
            Directory.CreateSymbolicLink(Path.Combine(project, "packages", "linked-folder"), Path.Combine(outside, "linked-folder"));
            Directory.CreateSymbolicLink(Path.Combine(project, "packages", "loop"), project);
            File.CreateSymbolicLink(In("packages/api", "out.md"), put(Path.Combine(outside, "out.md"), "# Out\n"));
            File.CreateSymbolicLink(In("packages/api", "network.md"), "/net/host.invalid/rule.md");
            put(Path.Combine(outside, "folder", "from-folder.md"), "# From a folder\n");
            Directory.CreateDirectory(Path.Combine(project, "web", ".claude"));
            Directory.CreateSymbolicLink(Path.Combine(project, "web", ".claude", "rules"), Path.Combine(outside, "folder"));
            put(Path.Combine(outside, "config", "rules", "asks.md"), "# Asks\n");
            put(Path.Combine(outside, "config", "rules", "never.md"), "---\npaths: x/*.cs\n---\n");
            Directory.CreateDirectory(Path.Combine(project, "web2"));
            Directory.CreateSymbolicLink(Path.Combine(project, "web2", ".claude"), Path.Combine(outside, "config"));
            // A link back to the rules the session starts with lists nothing twice.
            Directory.CreateDirectory(Path.Combine(project, "web3", ".claude"));
            Directory.CreateSymbolicLink(Path.Combine(project, "web3", ".claude", "rules"), Path.Combine(project, ".claude", "rules"));
        }
        HashSet<string> ignored = [Path.Combine(project, "generated")];
        var found = ClaudeResolver.NestedRules(project, ignored, CancellationToken.None);
        var listing = string.Join("; ", found.Rules.Select(layer => $"{layer.Folder} {layer.Label} {layer.Lazy} {layer.Note}"));
        ClaudeContextLayer One(string label) => found.Rules.SingleOrDefault(layer => layer.Label == label) ?? throw new InvalidOperationException($"One subfolder rule {label} was expected. Got: {listing}");
        Require(found.Root == project && found.Problems.Count == 0, "A small project is searched whole. Got: " + string.Join("; ", found.Problems.Select(problem => problem.Detail)));
        Require(One("api.md") is { Folder: "packages/api", Lazy: true, PathGlobs: null, Note: null, Origin.Scope: ClaudeConfigScope.Project },
            "A subfolder rule without paths loads on demand and names its folder. Got: " + listing);
        Require(One("deep/scoped.md") is { Folder: "packages/api", Lazy: true, Note: null } scoped && scoped.PathGlobs!.SequenceEqual(["src/*.cs"]) &&
            scoped.PatternBase == Path.Combine(project, "packages", "api"), "A subfolder rule's patterns start at the folder holding its .claude. Got: " + listing);
        Require(One("broken.md") is { Lazy: true, PathGlobs: null } broken && broken.Note?.Contains("not valid YAML", StringComparison.Ordinal) == true,
            "A subfolder rule with unreadable settings says its paths are ignored. Got: " + listing);
        Require(found.Rules.ToList().IndexOf(One("tool.md")) < found.Rules.ToList().IndexOf(One("api.md")), "Shallower folders come first. Got: " + listing);
        Require(found.Rules.All(layer => layer.Folder is not null && layer.Label is not ("generated.md" or "dependency.md" or "output.md" or "copy.md" or "through-link.md" or "always.md" or "network.md")),
            "Ignored, dependency, build, worktree and linked folders are not searched, and the session's own rules are not repeated. Got: " + listing);
        Require(ClaudeResolver.NestedRules(project, new HashSet<string>(), CancellationToken.None).Rules.Any(layer => layer.Label == "generated.md"), "A folder nobody ignores is searched.");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var label in new[] { "out.md", "from-folder.md" })
                Require(One(label) is { Lazy: null } barred && barred.Note?.StartsWith("Claude Code does not load", StringComparison.Ordinal) == true,
                    $"{label}: on demand, a link leading outside the session's folder never loads. Got: {listing}");
            Require(One("asks.md") is { Folder: "web2", Lazy: null } asks && asks.Note?.Contains("allow external imports", StringComparison.Ordinal) == true &&
                One("never.md") is { Lazy: true } never && never.Note?.Contains("does not load", StringComparison.Ordinal) == true,
                "A linked .claude folder waits for approval, and its rules with paths never load. Got: " + listing);
            Require(found.Rules.All(layer => layer.Folder != "web3"), "A link back to a listed rule is not listed again. Got: " + listing);
        }
        var api = One("api.md").Path;
        Require(!ClaudeResolver.FilePaths("rules-ws", project).Contains(api) && ClaudeResolver.ReadFile("rules-ws", project, api).Content == "# Api\n",
            "A listed subfolder rule opens from the pane without the snapshot searching subfolders.");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try { ClaudeResolver.NestedRules(project, ignored, canceled.Token); Require(false, "A canceled search stops."); }
            catch (OperationCanceledException) { }
        }
        var home = ClaudeResolver.NestedRules(fixture, ignored, CancellationToken.None);
        Require(home.Rules.Count == 0 && home.Problems.Single() is { Severity: ClaudeProblemSeverity.Info }, "The home folder is not searched, and the pane says so.");
        void Cut(string root, string why)
        {
            var cut = ClaudeResolver.NestedRules(root, new HashSet<string>(), CancellationToken.None);
            Require(cut.Problems.SingleOrDefault() is { Severity: ClaudeProblemSeverity.Warning, Title: "Some rules in subfolders are not listed" }, why);
        }
        var crowded = Path.Combine(fixture, "crowded");
        for (var index = 0; index < 600; index++) put(Path.Combine(crowded, "sub", ".claude", "rules", $"r{index:000}.md"), "x\n");
        Cut(crowded, "A list cut at 500 subfolder rules says so.");
        var tall = Path.Combine(fixture, "tall");
        Directory.CreateDirectory(Path.Combine([tall, .. Enumerable.Repeat("d", 40)]));
        Cut(tall, "A search cut by depth says so.");
    }

    /// <summary>
    /// Deleting a skill folder, command file or subagent file through the host: only the user's and the project's own
    /// entries, a link removed as a link, and nothing outside the skill touched, whatever its links point to. A skill folder's
    /// other files reach the pane and open through it.
    /// </summary>
    private static async Task EntryDeletes(PluginRuntime runtime, string project, string directory)
    {
        async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await runtime.CallAsync(new("claude-code", method.Name, parameters, "claude-client")));
        Task<EntryDeleteInfo> Plan(ClaudeEntryKind kind, string path) => Call(ClaudeCodeContract.EntryDeletePlan, new EntryDeleteParams(project, kind, path));
        Task<EntryDeleteInfo> Delete(ClaudeEntryKind kind, string path) => Call(ClaudeCodeContract.EntryDelete, new EntryDeleteParams(project, kind, path));
        var skills = Path.Combine(project, ".claude", "skills");
        var userSkills = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "skills");
        var outside = Directory.CreateDirectory(Path.Combine(directory, "outside-skill")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep\n");
        var skill = Directory.CreateDirectory(Path.Combine(skills, "ponytail")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: ponytail\ndescription: P\n---\nbody\n");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));
        File.WriteAllText(Path.Combine(skill, "scripts", "run.sh"), "echo\n");
        File.CreateSymbolicLink(Path.Combine(skill, "shared"), outside);
        File.CreateSymbolicLink(Path.Combine(skill, "scripts", "keep.txt"), Path.Combine(outside, "keep.txt"));
        var linked = Path.Combine(userSkills, "linked");
        Directory.CreateDirectory(userSkills);
        Directory.CreateSymbolicLink(linked, outside);
        var agents = Directory.CreateDirectory(Path.Combine(project, ".claude", "agents")).FullName;
        File.WriteAllText(Path.Combine(agents, "helper.md"), "---\nname: helper\n---\nhelp\n");
        var commands = Directory.CreateDirectory(Path.Combine(project, ".claude", "commands", "grp")).FullName;
        File.WriteAllText(Path.Combine(commands, "gamma.md"), "gamma\n");
        try
        {
            var config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
            var listed = config.Skills.Single(file => file.Key == "ponytail");
            Require(listed.Files.SequenceEqual([Path.Combine("scripts", "run.sh")]),
                "A skill folder's other files reach the pane, its links left out. Got: " + string.Join(", ", listed.Files));
            Require((await Call(ClaudeCodeContract.ReadFile, new ReadFileParams(project, Path.Combine(skill, "scripts", "run.sh")))).Content == "echo\n",
                "A skill's other file opens through the pane.");

            var plan = await Plan(ClaudeEntryKind.Skill, skill);
            Require(plan is { Problem: null, Link: false, Files: 4 } && plan.Path == skill && ReviewDialogs.DeleteWording(ClaudeEntryKind.Skill, plan).Contains("and the 4 files in it", StringComparison.Ordinal),
                "Deleting a skill names its folder and counts its files and links, without following a link. Got: " + plan);
            foreach (var (kind, path, why) in new[]
            {
                (ClaudeEntryKind.Skill, Path.Combine(directory, "plugins", "cache", "x", "skills", "review"), "a plugin's skill"),
                (ClaudeEntryKind.Skill, Path.Combine(skill, "scripts"), "a folder inside a skill"),
                (ClaudeEntryKind.Skill, Path.Combine(skills, "..", "settings.json"), "a path that leaves the skills folder"),
                (ClaudeEntryKind.Agent, Path.Combine(project, ".claude", "settings.json"), "a settings file as a subagent"),
                (ClaudeEntryKind.Command, "relative/gamma.md", "a relative path")
            })
                Require((await Plan(kind, path)).Problem is { Length: > 0 }, $"The host refuses {why}.");
            await Delete(ClaudeEntryKind.Skill, skill);
            Require(!Directory.Exists(skill) && File.ReadAllText(Path.Combine(outside, "keep.txt")) == "keep\n",
                "The skill folder is gone and what its links pointed to is untouched.");

            var link = await Plan(ClaudeEntryKind.Skill, linked);
            Require(link is { Problem: null, Link: true } && ReviewDialogs.DeleteWording(ClaudeEntryKind.Skill, link).Contains("stays", StringComparison.Ordinal),
                "A skill that is a link is deleted as a link, and the dialog says what it points to stays.");
            await Delete(ClaudeEntryKind.Skill, linked);
            Require(new DirectoryInfo(linked).LinkTarget is null && !Directory.Exists(linked) && File.Exists(Path.Combine(outside, "keep.txt")),
                "Only the link goes.");

            await Delete(ClaudeEntryKind.Agent, Path.Combine(agents, "helper.md"));
            await Delete(ClaudeEntryKind.Command, Path.Combine(commands, "gamma.md"));
            Require(!File.Exists(Path.Combine(agents, "helper.md")) && !File.Exists(Path.Combine(commands, "gamma.md")) && Directory.Exists(commands),
                "A subagent file and a command file are deleted, and nothing else.");
            config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
            Require(config.Skills.All(file => file.Key is not ("ponytail" or "grp:gamma")) && config.Capabilities.All(item => item.Name != "helper"),
                "The snapshot no longer lists what was deleted.");
            Console.WriteLine("PASS claude-code: skills, commands and subagents are deleted through the host, links as links, nothing outside touched");
        }
        finally
        {
            if (Directory.Exists(skill)) Directory.Delete(skill, true);
            if (new DirectoryInfo(linked).LinkTarget is not null) Directory.Delete(linked);
            Directory.Delete(outside, true);
            Directory.Delete(agents, true);
            Directory.Delete(Path.Combine(project, ".claude", "commands"), true);
        }
    }

    /// <summary>
    /// Every entry that denies a skill, tool or MCP server reaches the pane with the file that holds it, and the pane's way
    /// back removes exactly that entry: a rule, a skill override under the skill's folder name, a deniedMcpServers object.
    /// A plain string in deniedMcpServers is ignored by Claude Code, so it denies nothing.
    /// </summary>
    private static async Task DeniedEntries(Func<PluginMethod<WorkspaceParams, ClaudeConfigSnapshot>, WorkspaceParams, Task<ClaudeConfigSnapshot>> call,
        Func<ClaudeWritableScope, ClaudeEdit, Task<ClaudeEditPlan>> apply, Func<string, JsonElement> read, string project)
    {
        var local = Path.Combine(project, ".claude", "settings.local.json");
        var shared = Path.Combine(project, ".claude", "settings.json");
        var user = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "settings.json");
        var skill = Path.Combine(project, ".claude", "skills", "beta");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: beta-named\ndescription: Beta\n---\nbody\n");
        Directory.CreateDirectory(Path.Combine(project, ".claude", "commands", "grp"));
        File.WriteAllText(Path.Combine(project, ".claude", "commands", "grp", "gamma.md"), "---\ndescription: Gamma\n---\nbody\n");
        var keptLocal = File.Exists(local) ? File.ReadAllText(local) : null;
        var keptShared = File.Exists(shared) ? File.ReadAllText(shared) : null;
        var keptUser = File.Exists(user) ? File.ReadAllText(user) : null;
        try
        {
            File.WriteAllText(local, """{"permissions":{"deny":["Skill(*)","WebSearch"]},"deniedMcpServers":[{"serverName":"notes"},"inert",{"serverName":"other"}]}""");
            File.WriteAllText(shared, """{"skillOverrides":{"beta":"off","grp:gamma":"on"}}""");
            File.WriteAllText(user, """{"permissions":{"deny":["Skill(dataviz)"]},"skillOverrides":{"grp:gamma":"off"}}""");
            var config = await call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
            var denials = config.Denials;
            Require(denials.Any(denial => denial is { Kind: ClaudeDenialKind.Rule, Rule: "Skill(*)", ReadOnly: false, Origin.Scope: ClaudeConfigScope.Local } && denial.Origin.Path == local) &&
                denials.Any(denial => denial is { Kind: ClaudeDenialKind.Rule, Rule: "Skill(dataviz)", Origin.Scope: ClaudeConfigScope.User }) &&
                denials.Any(denial => denial is { Kind: ClaudeDenialKind.SkillOverride, Rule: "beta", Value: "off", Origin.Scope: ClaudeConfigScope.Project }) &&
                // The project's "on" is above the user's "off", so the command stays on.
                !denials.Any(denial => denial is { Kind: ClaudeDenialKind.SkillOverride, Rule: "grp:gamma" }) &&
                denials.Where(denial => denial.Kind == ClaudeDenialKind.DeniedMcpServer).Select(denial => denial.Rule).SequenceEqual(["notes", "other"]),
                "The snapshot lists every denying entry with its file; an \"on\" above an \"off\" wins, and a plain deniedMcpServers string denies nothing. Got: " +
                string.Join(", ", denials.Select(denial => $"{denial.Kind}:{denial.Rule}@{denial.Origin.Scope}")));
            Require(config.Skills.Any(file => file is { Name: "beta-named", Key: "beta", Scope: ClaudeConfigScope.Project }) &&
                config.Skills.Any(file => file is { Name: "grp:gamma", Key: "grp:gamma", Scope: ClaudeConfigScope.Project }) &&
                config.Capabilities.Single(item => item is { Kind: ClaudeCapabilityKind.Mcp, Name: "notes" }) is { Enabled: false, DisabledBy.Scope: ClaudeConfigScope.Local },
                "Skill files carry the name /context lists and the folder skillOverrides uses; commands are listed by path.");
            await apply(ClaudeWritableScope.Local, new DenyToolEdit("Skill(*)", false));
            await apply(ClaudeWritableScope.Local, new McpEdit("notes", true));
            await apply(ClaudeWritableScope.Project, new SkillEdit("beta", true));
            var after = read(local);
            Require(after.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(rule => rule.GetString()).SequenceEqual(["WebSearch"]) &&
                after.GetProperty("deniedMcpServers").GetRawText().Replace(" ", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal) == """["inert",{"serverName":"other"}]""" &&
                !read(shared).GetProperty("skillOverrides").TryGetProperty("beta", out _) && read(shared).GetProperty("skillOverrides").TryGetProperty("grp:gamma", out _),
                "Turning back on removes exactly the one entry and leaves every other rule, server and override in place. Got: " + after.GetRawText());
            config = await call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
            Require(config.Denials.Any(denial => denial.Rule == "Skill(dataviz)") && !config.Denials.Any(denial => denial.Rule is "Skill(*)" or "beta" or "notes"),
                "After the local and project entries go, the user's own deny rule still denies its skill.");
            Console.WriteLine("PASS claude-code: denied skills, tools and servers reach the pane with their files, and the way back removes only that entry");
        }
        finally
        {
            foreach (var (path, kept) in new[] { (local, keptLocal), (shared, keptShared), (user, keptUser) })
                if (kept is null) File.Delete(path); else File.WriteAllText(path, kept);
            Directory.Delete(skill, true);
            Directory.Delete(Path.Combine(project, ".claude", "commands"), true);
        }
    }

    /// <summary>
    /// The host halves of the fork's <c>claude-config.spec.ts</c> mutation cases, driven through the same plan/apply
    /// methods the pane's composers call: an import drawn under its importer, an MCP server added then denied, a skill,
    /// hook and plugin each written to their scope, Claude's CLI-only servers, and a local override of a user setting.
    /// </summary>
    private static async Task ConfigCases(PluginRuntime runtime, HostStateStore state, string project, string directory)
    {
        async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await runtime.CallAsync(new("claude-code", method.Name, parameters, "claude-client")));
        async Task<ClaudeEditPlan> Apply(ClaudeWritableScope scope, ClaudeEdit edit)
        {
            var plan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, scope, edit));
            await Call(ClaudeCodeContract.ApplyEdit, new ClaudeApplyRequest(project, scope, edit, plan.BaseHash));
            return plan;
        }
        string Diff(ClaudeEditPlan plan) => string.Join("\n", plan.Diff.Select(line => line.Text));
        JsonElement Read(string path) { using var document = JsonDocument.Parse(File.ReadAllText(path)); return document.RootElement.Clone(); }

        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "# Project\n\n@AGENTS.md\n");
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "# Imported\n\nrules\n");
        var config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Context.Any(layer => layer.Path == Path.Combine(project, "AGENTS.md") && layer.Kind == ClaudeContextKind.Import && layer.Depth == 1),
            "An @-imported instruction file is a depth-one branch of the file that pulled it in.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts (host): an imported instruction file is drawn as a branch of the file that pulled it in");

        var rulePath = Path.Combine(project, ".claude", "rules", "general.md");
        var rulePlan = await Call(ClaudeCodeContract.PlanEdit, new ClaudeEditRequest(project, ClaudeWritableScope.Project, new FileEdit(ClaudeFileTemplate.ProjectRule)));
        Require(rulePlan.Path == rulePath && !File.Exists(rulePath), "Planning a new rule names .claude/rules and writes nothing: " + rulePlan.Path);
        await Apply(ClaudeWritableScope.Project, new FileEdit(ClaudeFileTemplate.ProjectRule));
        config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Context.Single(layer => layer.Path == rulePath) is { Kind: ClaudeContextKind.Rules, Lazy: false, Note: null },
            "An added rule loads in every session.");
        File.Delete(rulePath);

        // Through the host, the folders Git ignores are left out of the subfolder search.
        string[] made = [Path.Combine(project, "sub"), Path.Combine(project, "generated"), Path.Combine(project, ".git")];
        foreach (var folder in made[..2])
        {
            Directory.CreateDirectory(Path.Combine(folder, ".claude", "rules"));
            File.WriteAllText(Path.Combine(folder, ".claude", "rules", Path.GetFileName(folder) + ".md"), "# Rule\n");
        }
        File.WriteAllText(Path.Combine(project, ".gitignore"), "generated/\n");
        IsolatedGit.Run(project, "init", "-b", "main");
        var nestedRules = await Call(ClaudeCodeContract.NestedRules, new WorkspaceParams(project));
        Require(nestedRules.Rules.Select(layer => layer.Label).SequenceEqual(["sub.md"]),
            "The host lists subfolder rules and skips what Git ignores. Got: " + string.Join(", ", nestedRules.Rules.Select(layer => layer.Path)));
        foreach (var folder in made) Directory.Delete(folder, true);
        File.Delete(Path.Combine(project, ".gitignore"));

        var add = new McpAddEdit("notes", new(ClaudeMcpTransport.Stdio) { Command = "notes-mcp", Args = ["--root", "."] });
        Require(Diff(await Apply(ClaudeWritableScope.Project, add)).Contains("notes-mcp", StringComparison.Ordinal) &&
            Read(Path.Combine(project, ".mcp.json")).GetProperty("mcpServers").GetProperty("notes").GetProperty("command").GetString() == "notes-mcp",
            "An MCP server is written to the project's own .mcp.json.");
        config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Capabilities.Single(item => item is { Kind: ClaudeCapabilityKind.Mcp, Name: "notes" }).Enabled, "The added server is on.");
        Require(Diff(await Apply(ClaudeWritableScope.Local, new McpEdit("notes", false))).Contains("deniedMcpServers", StringComparison.Ordinal),
            "Switching the server off previews a local deny list.");
        config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Capabilities.Single(item => item is { Kind: ClaudeCapabilityKind.Mcp, Name: "notes" }) is { Enabled: false, DisabledBy.Scope: ClaudeConfigScope.Local } &&
            Read(Path.Combine(project, ".claude", "settings.local.json")).GetProperty("deniedMcpServers").EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.Object ? item.GetProperty("serverName").GetString() : null).SequenceEqual(["notes"]),
            "The local deny list switches the row off and names its scope, as the {\"serverName\": …} entry Claude Code reads.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts (host): an MCP server is added to the project's own file, then switched off locally");
        await DeniedEntries(Call, Apply, Read, project);
        await EntryDeletes(runtime, project, directory);

        // Removing a server: from each scope's own file, with the list following; refused where no file declares it.
        foreach (var scope in new[] { ClaudeWritableScope.Project, ClaudeWritableScope.User, ClaudeWritableScope.Local })
        {
            var keep = new McpAddEdit("keeper", new(ClaudeMcpTransport.Stdio) { Command = "keeper-mcp" });
            var drop = new McpAddEdit("dropped", new(ClaudeMcpTransport.Stdio) { Command = "dropped-mcp" });
            await Apply(scope, keep);
            await Apply(scope, drop);
            var before = (await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project))).Capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Mcp).Select(item => item.Name).ToArray();
            Require(before.Contains("dropped", StringComparer.Ordinal), $"The {scope.Name()} server is listed before it is removed.");
            var plan = await Apply(scope, new McpRemoveEdit("dropped"));
            Require(Diff(plan).Contains("dropped-mcp", StringComparison.Ordinal) && plan.Summary.Contains("dropped", StringComparison.Ordinal) && plan.Summary.Contains(scope.Name(), StringComparison.Ordinal),
                $"The {scope.Name()} removal names the server and the scope.");
            var after = (await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project))).Capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Mcp).Select(item => item.Name).ToArray();
            Require(!after.Contains("dropped", StringComparer.Ordinal) && after.Contains("keeper", StringComparer.Ordinal),
                $"After a {scope.Name()} removal the list drops that server and keeps the other.");
            var refused = false;
            try { await Apply(scope, new McpRemoveEdit("dropped")); }
            catch (Exception) { refused = true; }
            Require(refused, $"Removing a server the {scope.Name()} file does not declare is refused.");
            await Apply(scope, new McpRemoveEdit("keeper"));
        }
        var connectorRefused = false;
        try { await Apply(ClaudeWritableScope.User, new McpRemoveEdit("claude.ai Gmail")); }
        catch (Exception) { connectorRefused = true; }
        Require(connectorRefused, "A claude.ai connector or plugin server has no file entry, so removing it is refused.");
        Console.WriteLine("PASS claude-code: an MCP server is removed from the project, user and local scope, and a server no file declares is refused");

        Require(Diff(await Apply(ClaudeWritableScope.Project, new SkillCreateEdit("Reviewing A Migration", "Use when a change moves data between schema versions.")))
            .Contains("reviewing-a-migration", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(project, ".claude", "skills", "reviewing-a-migration", "SKILL.md")).Contains("name: reviewing-a-migration", StringComparison.Ordinal),
            "A skill is slugged and written under the project's skills.");
        var settingsPath = Path.Combine(project, ".claude", "settings.json");
        Require(Diff(await Apply(ClaudeWritableScope.Project, new HookEdit(ClaudeHookEvent.PostToolUse, "Edit|Write", "./format.sh"))).Contains("./format.sh", StringComparison.Ordinal) &&
            Read(settingsPath).GetProperty("hooks").GetProperty("PostToolUse").GetArrayLength() == 1, "A hook is written to the project settings.");
        Require(Diff(await Apply(ClaudeWritableScope.Project, new DenyToolEdit("WebSearch", true))).Contains("WebSearch", StringComparison.Ordinal) &&
            Read(settingsPath).GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(item => item.GetString()).SequenceEqual(["WebSearch"]),
            "A deny rule is added to permissions.deny.");
        await Apply(ClaudeWritableScope.Project, new DenyToolEdit("WebSearch", true));
        await Apply(ClaudeWritableScope.Project, new DenyToolEdit("WebSearch", false));
        Require(!(Read(settingsPath).TryGetProperty("permissions", out var permissions) && permissions.TryGetProperty("deny", out _)), "Turning it back on removes the rule and the empty list.");
        Require(Diff(await Apply(ClaudeWritableScope.Project, new PluginAddEdit("claude-code-plugins", new GithubMarketplaceSource("anthropics/claude-code"), "typescript-lsp")))
            .Contains("anthropics/claude-code", StringComparison.Ordinal) &&
            Read(settingsPath).GetProperty("enabledPlugins").GetProperty("typescript-lsp@claude-code-plugins").GetBoolean(), "A plugin is enabled in the project settings with its marketplace.");
        config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Capabilities.Any(item => item.Kind == ClaudeCapabilityKind.Hook && (item.Name + item.Detail).Contains("PostToolUse", StringComparison.Ordinal)) &&
            config.Capabilities.Any(item => item is { Kind: ClaudeCapabilityKind.Plugin, Name: "typescript-lsp@claude-code-plugins" }), "The hook and plugin appear as rows.");
        var fake = Path.Combine(directory, "fake-claude");
        var log = Path.Combine(directory, "claude-cli.log");
        File.WriteAllText(fake, $"#!/bin/sh\nif [ \"$1 $2\" = \"mcp list\" ]; then\n  echo 'Checking MCP server health…'\n  echo ''\n" +
            "  echo 'claude.ai Uber Eats: https://mcp.ubereats.com/eats-claude/mcp - ⊘ Disabled for this project (re-enable via /mcp)'\n" +
            "  echo 'claude.ai Gmail: https://gmailmcp.googleapis.com/mcp/v1 - ✔ Connected'\n" +
            "  echo 'filed: https://filed.example/mcp (HTTP) - ! Needs authentication'\n" +
            "  echo 'plugin:cloudflare:cloudflare: https://mcp.cloudflare.com/mcp (HTTP) - ! Needs authentication'\n  exit 0\nfi\n" +
            $"echo \"$@\" >> '{log}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(log, "");
        await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = fake }))]);
        await runtime.Schedule();
        var move = await Call(ClaudeCodeContract.PluginMovePlan, new PluginMovePlanParams(project, "typescript-lsp@claude-code-plugins", ClaudeWritableScope.Project, ClaudeWritableScope.User));
        Require(move.Commands.Select(command => string.Join(" ", command)).SequenceEqual([
            $"{fake} plugin install typescript-lsp@claude-code-plugins --scope user --yes",
            $"{fake} plugin uninstall typescript-lsp@claude-code-plugins --scope project --yes"]), "A move is install at the target, then uninstall at the source.");
        await Call(ClaudeCodeContract.PluginMove, new PluginMoveParams(project, "typescript-lsp@claude-code-plugins", ClaudeWritableScope.Project, ClaudeWritableScope.User));
        Require(File.ReadAllText(log).Contains("plugin install typescript-lsp@claude-code-plugins --scope user --yes\nplugin uninstall typescript-lsp@claude-code-plugins --scope project --yes", StringComparison.Ordinal),
            "The move runs both commands, in order.");
        var market = await Call(ClaudeCodeContract.MarketplacePlan, new MarketplacePlanParams(project, new AddMarketplace("acme/other", ClaudeWritableScope.Project)));
        Require(string.Join(" ", market.Command) == $"{fake} plugin marketplace add acme/other --scope project", "A marketplace add previews Claude's command.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts (host): a skill, a hook and a plugin are each composed, then written where the scope says; moves and marketplaces run Claude's CLI");

        var filed = Path.Combine(project, ".mcp.json");
        var filedBefore = File.Exists(filed) ? File.ReadAllText(filed) : null;
        File.WriteAllText(filed, "{\"mcpServers\":{\"filed\":{\"type\":\"http\",\"url\":\"https://filed.example/mcp\"}}}");
        var listed = await Call(ClaudeCodeContract.McpList, new WorkspaceParams(project));
        if (filedBefore is null) File.Delete(filed); else File.WriteAllText(filed, filedBefore);
        Require(listed.Declared.SequenceEqual([new("filed", ClaudeMcpStatus.NeedsAuth)]) && listed.Capabilities.All(item => item.Name != "filed"),
            "A server a file declares gets its state from the health check, and no second row.");
        var servers = listed.Capabilities;
        Require(servers.Single(item => item.Name == "claude.ai Gmail") is { Enabled: true } gmail && gmail.Status == ClaudeMcpStatus.Connected && !(gmail.Detail ?? "").Contains("Connected", StringComparison.Ordinal) &&
            servers.Single(item => item.Name == "claude.ai Uber Eats") is { Enabled: false } &&
            servers.Single(item => item.Name == "plugin:cloudflare:cloudflare").Status == ClaudeMcpStatus.NeedsAuth,
            "Claude's connectors and plugin servers are parsed from its health check.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts (host): claude.ai connectors and plugin servers appear as rows from Claude's own health check");

        var userPath = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "settings.json");
        var source = "{\"cleanupPeriodDays\":30}";
        File.WriteAllText(userPath, source);
        var local = Path.Combine(project, ".claude", "settings.local.json");
        Require(Diff(await Apply(ClaudeWritableScope.Local, new SettingEdit("cleanupPeriodDays", JsonSerializer.SerializeToElement(7)))).Contains("\"cleanupPeriodDays\": 7", StringComparison.Ordinal),
            "The local override previews the new value.");
        config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Settings.Single(item => item.Key == "cleanupPeriodDays") is { Origin.Scope: ClaudeConfigScope.Local } winner && winner.Value.GetInt32() == 7 &&
            winner.Shadowed.Any(item => item.Origin.Scope == ClaudeConfigScope.User && item.Value.GetInt32() == 30) &&
            Read(local).GetProperty("cleanupPeriodDays").GetInt32() == 7 && File.ReadAllText(userPath) == source,
            "A local override wins, shows the user value it shadows, and leaves the user file untouched.");
        Console.WriteLine("PASS fork plugins/claude-code/claude-config.spec.ts (host): a user setting can be overridden locally without changing its source");
        await SkillMoves(runtime, project, directory);
    }

    /// <summary>
    /// A skill folder moves between <c>~/.claude/skills</c> and <c>&lt;project&gt;/.claude/skills</c> through the plan and run methods:
    /// both ways, nothing overwritten, plugin skills and bad names refused, links moved as links, and a failed copy leaves no trace.
    /// </summary>
    private static async Task SkillMoves(PluginRuntime runtime, string project, string directory)
    {
        async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await runtime.CallAsync(new("claude-code", method.Name, parameters, "claude-client")));
        var user = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "skills");
        var local = Path.Combine(project, ".claude", "skills");
        Directory.CreateDirectory(user);
        Directory.CreateDirectory(local);
        var elsewhere = Path.Combine(directory, "skill-move-elsewhere");
        Directory.CreateDirectory(elsewhere);
        const ClaudeWritableScope User = ClaudeWritableScope.User, Project = ClaudeWritableScope.Project;
        static void Write(string path, string text, UnixFileMode? mode = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            if (mode is { } bits && !OperatingSystem.IsWindows()) File.SetUnixFileMode(path, bits);
        }
        async Task<string?> Refusal(string name, ClaudeWritableScope from, ClaudeWritableScope to)
        {
            var planned = await Call(ClaudeCodeContract.SkillMovePlan, new SkillMoveParams(project, name, from, to));
            string? thrown = null;
            try { await Call(ClaudeCodeContract.SkillMove, new SkillMoveParams(project, name, from, to)); }
            catch (Exception error) { thrown = error.Message; }
            Require((planned.Problem is null) == (thrown is null), $"The plan and the run agree about \"{name}\": {planned.Problem} / {thrown}");
            return planned.Problem;
        }
        UnixFileMode script = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

        // User to project and back, with files, a nested folder and an executable script.
        Write(Path.Combine(user, "ponytail", "SKILL.md"), "---\nname: ponytail\n---\n");
        Write(Path.Combine(user, "ponytail", "scripts", "run.sh"), "#!/bin/sh\n", script);
        var plan = await Call(ClaudeCodeContract.SkillMovePlan, new SkillMoveParams(project, "ponytail", User, Project));
        Require(plan == new SkillMoveInfo(Path.Combine(user, "ponytail"), Path.Combine(local, "ponytail"), null),
            "The plan names both full paths on the host and no problem: " + plan);
        await Call(ClaudeCodeContract.SkillMove, new SkillMoveParams(project, "ponytail", User, Project));
        Require(!Directory.Exists(Path.Combine(user, "ponytail")) && File.ReadAllText(Path.Combine(local, "ponytail", "SKILL.md")).Contains("ponytail", StringComparison.Ordinal) &&
            (OperatingSystem.IsWindows() || File.GetUnixFileMode(Path.Combine(local, "ponytail", "scripts", "run.sh")) == script),
            "A user skill moves to the project with its files and their modes.");
        var config = await Call(ClaudeCodeContract.ConfigGet, new WorkspaceParams(project));
        Require(config.Capabilities.Single(item => item is { Kind: ClaudeCapabilityKind.Skill, Name: "ponytail" }).Origin.Scope == ClaudeConfigScope.Project,
            "The skill is listed with its new scope after the move.");
        await Call(ClaudeCodeContract.SkillMove, new SkillMoveParams(project, "ponytail", Project, User));
        Require(Directory.Exists(Path.Combine(user, "ponytail")) && !Directory.Exists(Path.Combine(local, "ponytail")), "A project skill moves back to the user folder.");

        // Nothing is overwritten, and what is not a skill folder here is refused with a reason.
        Write(Path.Combine(user, "dup", "SKILL.md"), "user copy");
        Write(Path.Combine(local, "dup", "SKILL.md"), "project copy");
        Require((await Refusal("dup", User, Project))?.Contains("already exists", StringComparison.Ordinal) == true &&
            File.ReadAllText(Path.Combine(user, "dup", "SKILL.md")) == "user copy" && File.ReadAllText(Path.Combine(local, "dup", "SKILL.md")) == "project copy",
            "An existing target is refused and both copies stay as they were.");
        Require((await Refusal("review-from-a-plugin", User, Project))?.Contains("plugins or managed settings", StringComparison.Ordinal) == true,
            "A skill that is no folder here (a plugin's or a managed one) is refused.");
        Require((await Refusal("../escape", User, Project)) == "That is not a skill name." && (await Refusal("", Project, User)) == "That is not a skill name." &&
            (await Refusal("ponytail", User, ClaudeWritableScope.Local)) is not null && (await Refusal("ponytail", User, User)) is not null,
            "A name that is a path, and a move to a scope that is no skills folder, are refused.");

        // A link moves as a link; its target is never followed, copied or touched.
        if (!OperatingSystem.IsWindows())
        {
            var shared = Path.Combine(elsewhere, "synced");
            Write(Path.Combine(shared, "SKILL.md"), "shared");
            Directory.CreateSymbolicLink(Path.Combine(user, "synced"), shared);
            Require((await Call(ClaudeCodeContract.SkillMovePlan, new SkillMoveParams(project, "synced", User, Project))).Problem is null, "An absolute link can move.");
            await Call(ClaudeCodeContract.SkillMove, new SkillMoveParams(project, "synced", User, Project));
            Require(new DirectoryInfo(Path.Combine(local, "synced")).LinkTarget == shared && new DirectoryInfo(Path.Combine(user, "synced")).LinkTarget is null &&
                !Directory.Exists(Path.Combine(user, "synced")) && File.ReadAllText(Path.Combine(shared, "SKILL.md")) == "shared",
                "A linked skill moves as the link, with its target text unchanged and its target untouched.");
            File.CreateSymbolicLink(Path.Combine(user, "gone"), Path.Combine(elsewhere, "missing"));
            await Call(ClaudeCodeContract.SkillMove, new SkillMoveParams(project, "gone", User, Project));
            Require(new FileInfo(Path.Combine(local, "gone")).LinkTarget == Path.Combine(elsewhere, "missing") && new FileInfo(Path.Combine(user, "gone")).LinkTarget is null,
                "A link that already points nowhere moves as it is.");
            Directory.CreateSymbolicLink(Path.Combine(user, "relative"), "../../skill-move-elsewhere/synced");
            Require((await Refusal("relative", User, Project))?.Contains("relative", StringComparison.Ordinal) == true && new DirectoryInfo(Path.Combine(user, "relative")).LinkTarget is not null &&
                !Path.Exists(Path.Combine(local, "relative")), "A relative link would point elsewhere after the move, so it stays where it is with the reason said.");
            Write(Path.Combine(user, "leaky", "SKILL.md"), "x");
            Directory.CreateSymbolicLink(Path.Combine(user, "leaky", "refs"), "../../skill-move-elsewhere/synced");
            Require((await Refusal("leaky", User, Project))?.Contains("leaves the skill folder", StringComparison.Ordinal) == true && Directory.Exists(Path.Combine(user, "leaky")),
                "A folder with a relative link out of it is refused: the link would break.");
        }

        // The copy path (another disk): modes, links inside and the original removed last.
        Write(Path.Combine(user, "big", "SKILL.md"), "big");
        Write(Path.Combine(user, "big", "tools", "check.sh"), "#!/bin/sh\n", script);
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(user, "big", "inner"), "SKILL.md");
        var copied = ClaudeSkillMove.Run(project, "big", User, Project, new() { ForceCopy = true });
        Require(copied.To == Path.Combine(local, "big") && !Directory.Exists(Path.Combine(user, "big")) && File.ReadAllText(Path.Combine(local, "big", "SKILL.md")) == "big" &&
            (OperatingSystem.IsWindows() || File.GetUnixFileMode(Path.Combine(local, "big", "tools", "check.sh")) == script && new FileInfo(Path.Combine(local, "big", "inner")).LinkTarget == "SKILL.md") &&
            !Directory.EnumerateFileSystemEntries(local, ".moving-*").Any(), "A copied move keeps modes and inner links, removes the original and leaves no temporary folder.");

        // A copy that fails part-way leaves the skill where it was and removes the partial copy.
        Write(Path.Combine(user, "faulty", "a.txt"), "a");
        Write(Path.Combine(user, "faulty", "b.txt"), "b");
        Write(Path.Combine(user, "faulty", "c", "c.txt"), "c");
        var copies = 0;
        string? failure = null;
        try { ClaudeSkillMove.Run(project, "faulty", User, Project, new() { ForceCopy = true, BeforeCopy = _ => { if (++copies == 2) throw new IOException("The disk is full."); } }); }
        catch (InvalidOperationException error) { failure = error.Message; }
        Require(failure is not null && failure.Contains("disk is full", StringComparison.Ordinal) && failure.Contains("Nothing was changed", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(user, "faulty", "b.txt")) == "b" && Directory.Exists(Path.Combine(user, "faulty", "c")) && !Path.Exists(Path.Combine(local, "faulty")) &&
            !Directory.EnumerateFileSystemEntries(local, ".moving-*").Any(), "A failed copy keeps the original whole and leaves neither the target nor a partial copy.");
        Console.WriteLine("PASS Claude Code skills: a skill folder moves between user and project scope, refuses overwrites, plugin skills and broken links, and a failed copy leaves no trace");
    }

    /// <summary>
    /// A plugin lists what it adds, read from a fake plugin cache: default folders, the manifest's own paths, a marketplace
    /// entry that declares servers inline, missing files, a file over the cap and a disabled plugin. Nothing secret leaves.
    /// </summary>
    private static void PluginPartCases(string directory)
    {
        const string Secret = "ghp_SECRETTOKEN123";
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!;
        var cache = Path.Combine(directory, "plugin-cache");
        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        var full = Path.Combine(cache, "full");
        Write(Path.Combine(full, ".claude-plugin", "plugin.json"), JsonSerializer.Serialize(new JsonObject
        {
            ["name"] = "full",
            ["skills"] = new JsonArray("./extra/skills", "../outside"),
            ["commands"] = "./cmds",
            ["agents"] = new JsonArray("./custom/agents/helper.md"),
            ["outputStyles"] = "./styles",
            ["lspServers"] = "./lsp/servers.json",
            ["mcpServers"] = new JsonObject { ["inline-srv"] = new JsonObject { ["type"] = "sse", ["url"] = "https://example.test/?key=" + Secret } },
            ["hooks"] = new JsonObject { ["PreToolUse"] = new JsonArray(new JsonObject { ["matcher"] = "Bash", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "echo " + Secret }) }) }
        }));
        Write(Path.Combine(full, "skills", "alpha", "SKILL.md"), "---\nname: alpha\ndescription: \"Alpha does a thing\"\n---\nbody\n");
        Write(Path.Combine(full, "skills", "beta", "SKILL.md"), "---\ndescription: >\n  Beta folds\n  two lines\n---\n");
        Write(Path.Combine(full, "skills", "huge", "SKILL.md"), "---\ndescription: never read\n---\n" + new string('x', 1100 * 1024));
        Write(Path.Combine(full, "extra", "skills", "gamma", "SKILL.md"), "---\ndescription: From a manifest path\n---\n");
        Write(Path.Combine(directory, "plugin-cache", "outside", "evil", "SKILL.md"), "---\ndescription: Outside the plugin\n---\n");
        Write(Path.Combine(full, "commands", "ignored.md"), "---\ndescription: the manifest replaces this folder\n---\n");
        Write(Path.Combine(full, "cmds", "deploy.md"), "---\ndescription: Ship it\n---\n");
        Write(Path.Combine(full, "agents", "ignored.md"), "---\ndescription: replaced\n---\n");
        Write(Path.Combine(full, "custom", "agents", "helper.md"), "---\nname: helper\ndescription: Helps out\n---\n");
        Write(Path.Combine(full, "hooks", "hooks.json"), "{\"hooks\":{\"Stop\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"echo " + Secret + "\"}]}]}}");
        Write(Path.Combine(full, ".mcp.json"), "{\"mcpServers\":{\"gh\":{\"type\":\"http\",\"url\":\"https://api.example.test/\",\"headers\":{\"Authorization\":\"Bearer " + Secret + "\"}},"
            + "\"local\":{\"command\":\"node\",\"args\":[\"--token=" + Secret + "\"],\"env\":{\"API_KEY\":\"" + Secret + "\"}}}}");
        Write(Path.Combine(full, ".lsp.json"), "{\"ts\":{\"command\":\"tsls\",\"env\":{\"K\":\"" + Secret + "\"},\"extensionToLanguage\":{\".ts\":\"typescript\",\".tsx\":\"typescriptreact\"}}}");
        Write(Path.Combine(full, "lsp", "servers.json"), "{\"go\":{\"command\":\"gopls\",\"extensionToLanguage\":{\".go\":\"go\"}}}");
        Write(Path.Combine(full, "styles", "terse.md"), "---\nname: Terse\ndescription: Short answers\n---\n");
        Write(Path.Combine(full, "output-styles", "ignored.md"), "---\ndescription: replaced\n---\n");
        var off = Path.Combine(cache, "off");
        Write(Path.Combine(off, "skills", "quiet", "SKILL.md"), "---\ndescription: Switched off with its plugin\n---\n");
        var empty = Path.Combine(cache, "empty");
        Directory.CreateDirectory(empty);
        string Entry(string path) => "[{\"scope\":\"user\",\"installPath\":" + JsonSerializer.Serialize(path) + "}]";
        Write(Path.Combine(home, "plugins", "installed_plugins.json"), "{\"version\":2,\"plugins\":{\"full@fake-market\":" + Entry(full) + ",\"off@fake-market\":" + Entry(off)
            + ",\"empty@fake-market\":" + Entry(empty) + ",\"gone@fake-market\":" + Entry(Path.Combine(cache, "not-there")) + ",\"lsponly@fake-market\":" + Entry(Path.Combine(cache, "lsponly")) + "}}");
        Directory.CreateDirectory(Path.Combine(cache, "lsponly"));
        Write(Path.Combine(home, "plugins", "marketplaces", "fake-market", ".claude-plugin", "marketplace.json"),
            "{\"plugins\":[{\"name\":\"lsponly\",\"strict\":false,\"lspServers\":{\"rust\":{\"command\":\"ra\",\"extensionToLanguage\":{\".rs\":\"rust\"}}}}]}");

        var parts = PluginParts.Read("full@fake-market", directory)!;
        string[] Names(ClaudePluginPartKind kind) => [.. parts.Where(part => part.Kind == kind).Select(part => part.Name)];
        Require(Names(ClaudePluginPartKind.Skill).OrderBy(name => name).SequenceEqual(["full:alpha", "full:beta", "full:gamma", "full:huge"]),
            "Skills come from the default folder and the manifest's paths, named as Claude Code names them, and a path outside the plugin is ignored: " + string.Join(", ", Names(ClaudePluginPartKind.Skill)));
        Require(parts.Single(part => part.Name == "full:alpha").Description == "Alpha does a thing" && parts.Single(part => part.Name == "full:beta").Description == "Beta folds two lines" &&
            parts.Single(part => part.Name == "full:alpha").Path == Path.Combine(full, "skills", "alpha", "SKILL.md"), "A skill shows its frontmatter description on one line and opens its file.");
        Require(parts.Single(part => part.Name == "full:huge").Description == "File too large to read", "A file over the cap is not read.");
        Require(Names(ClaudePluginPartKind.Command).SequenceEqual(["full:deploy"]) && Names(ClaudePluginPartKind.Agent).SequenceEqual(["full:helper"]) &&
            Names(ClaudePluginPartKind.OutputStyle).SequenceEqual(["full:Terse"]), "A manifest path replaces the default commands, agents and output-styles folders.");
        Require(Names(ClaudePluginPartKind.Hook).OrderBy(name => name).SequenceEqual(["PreToolUse · Bash", "Stop"]) &&
            parts.Where(part => part.Kind == ClaudePluginPartKind.Hook).All(part => part.Description == "command hook"), "Hooks show their event and type from the file and the manifest.");
        Require(Names(ClaudePluginPartKind.Mcp).OrderBy(name => name).SequenceEqual(["plugin:full:gh", "plugin:full:inline-srv", "plugin:full:local"]) &&
            parts.Single(part => part.Name == "plugin:full:gh").Description == "http" && parts.Single(part => part.Name == "plugin:full:local").Description == "stdio" &&
            parts.Single(part => part.Name == "plugin:full:inline-srv").Description == "sse", "MCP servers show their name and transport only.");
        Require(Names(ClaudePluginPartKind.Lsp).OrderBy(name => name).SequenceEqual(["plugin:full:go", "plugin:full:ts"]) &&
            parts.Single(part => part.Name == "plugin:full:ts").Description == "language server for .ts, .tsx", "LSP servers show their name and file types from the default file and the manifest's.");
        Require(!JsonSerializer.Serialize(parts).Contains(Secret, StringComparison.Ordinal) && !JsonSerializer.Serialize(parts).Contains("echo", StringComparison.Ordinal),
            "No token, header, argument, env value or hook command appears in what a plugin lists.");
        Require(PluginParts.Read("gone@fake-market", directory) is null && PluginParts.Read("unknown@fake-market", directory) is null && PluginParts.Read("empty@fake-market", directory) is { Count: 0 },
            "A plugin whose files are missing lists nothing and says so; one that adds nothing lists an empty set.");
        Require(PluginParts.Read("lsponly@fake-market", directory) is [{ Kind: ClaudePluginPartKind.Lsp, Name: "plugin:lsponly:rust" }],
            "A server a marketplace entry declares inline is listed for a plugin with no files of its own.");

        var project = Path.Combine(directory, "plugin-project");
        Write(Path.Combine(project, ".claude", "settings.json"), "{\"enabledPlugins\":{\"full@fake-market\":true,\"off@fake-market\":false,\"gone@fake-market\":true}}");
        var snapshot = ClaudeResolver.Resolve("plugin-ws", project);
        var plugins = snapshot.Capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Plugin).ToDictionary(item => item.Name);
        Require(plugins["full@fake-market"].Parts is { Count: > 10 } && !plugins["off@fake-market"].Enabled && plugins["off@fake-market"].Parts is [{ Name: "off:quiet" }] &&
            plugins["gone@fake-market"].Parts is null, "A snapshot carries the parts of every plugin, a disabled one included, and none for a plugin without files.");
        var skillFile = Path.Combine(full, "skills", "alpha", "SKILL.md");
        Require(ClaudeResolver.ReadFile("plugin-ws", project, skillFile).Content.Contains("body", StringComparison.Ordinal), "A plugin's file opens for reading.");
        // A user or project skill's SKILL.md opens (Context lists it, whatever folder it lives in); a file no row names does not.
        var ownSkill = Path.Combine(project, ".claude", "skills", "mine", "SKILL.md");
        Write(ownSkill, "---\nname: mine\n---\nown body\n");
        var unlisted = Path.Combine(directory, "unlisted", "SKILL.md");
        Write(unlisted, "---\nname: unlisted\n---\n");
        var unlistedRefused = false;
        try { ClaudeResolver.ReadFile("plugin-ws", project, unlisted); }
        catch (InvalidOperationException) { unlistedRefused = true; }
        Require(ClaudeResolver.FilePaths("plugin-ws", project).Contains(ownSkill) && ClaudeResolver.ReadFile("plugin-ws", project, ownSkill).Content.Contains("own body", StringComparison.Ordinal) &&
            unlistedRefused && !ClaudeResolver.FilePaths("plugin-ws", project).Contains(unlisted),
            "A listed skill's SKILL.md opens for the editor; a SKILL.md no row lists is still refused.");
        var ownHash = ClaudeResolver.ReadFile("plugin-ws", project, ownSkill).Hash;
        ClaudeResolver.WriteFile("plugin-ws", project, ownSkill, "---\nname: mine\n---\nedited body\n", ownHash);
        Require(File.ReadAllText(ownSkill).Contains("edited body", StringComparison.Ordinal), "A project skill's SKILL.md saves.");
        var refused = false;
        try { ClaudeResolver.WriteFile("plugin-ws", project, skillFile, "changed", ClaudeResolver.ReadFile("plugin-ws", project, skillFile).Hash); }
        catch (UnauthorizedAccessException) { refused = true; }
        Require(refused && File.ReadAllText(skillFile).Contains("body", StringComparison.Ordinal), "A plugin's file is never written from the pane.");
        Console.WriteLine("PASS Claude Code plugin contents: a plugin lists its skills, commands, agents, hooks, MCP and LSP servers and output styles without secrets, with missing files, a huge file and a disabled plugin");
    }

    private static async Task IdeProtocol(PluginRuntime runtime, string project)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lockPath = Directory.GetFiles(Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "ide"), "*.lock").Single();
        using var discovery = JsonDocument.Parse(File.ReadAllText(lockPath));
        var port = Path.GetFileNameWithoutExtension(lockPath);
        var endpoint = new Uri($"ws://127.0.0.1:{port}/");
        using (var denied = new ClientWebSocket())
        {
            try
            {
                await denied.ConnectAsync(endpoint, timeout.Token);
                throw new InvalidOperationException("The IDE bridge accepted a connection without its token.");
            }
            catch (WebSocketException) { }
        }
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("x-claude-code-ide-authorization", discovery.RootElement.GetProperty("authToken").GetString());
        // As the CLI does: a client that asks for the mcp subprotocol drops a handshake that does not confirm it.
        socket.Options.AddSubProtocol("mcp");
        await socket.ConnectAsync(endpoint, timeout.Token);
        Require(socket.SubProtocol == "mcp", "The IDE bridge confirms the mcp subprotocol the CLI requests.");
        async Task Send(object message) => await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message)), WebSocketMessageType.Text, true, timeout.Token);
        async Task<JsonElement> Receive()
        {
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            WebSocketReceiveResult chunk;
            do { chunk = await socket.ReceiveAsync(buffer, timeout.Token); body.Write(buffer, 0, chunk.Count); } while (!chunk.EndOfMessage);
            return JsonSerializer.Deserialize<JsonElement>(body.ToArray());
        }
        await Send(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        var initialized = await Receive();
        Require(initialized.GetProperty("result").GetProperty("protocolVersion").GetString() == "2024-11-05", "The authenticated bridge answers the CLI's MCP initialization.");
        await Send(new { jsonrpc = "2.0", id = 2, method = "tools/list" });
        var catalogue = (await Receive()).GetProperty("result").GetProperty("tools");
        Require(catalogue.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "openFile") &&
            catalogue.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "getCurrentSelection"), "The IDE catalog exposes its editor actions and selections.");
        await runtime.CallAsync(new("claude-code", "selectionChanged", new IdeSelectionChanged(project, "CLAUDE.md", "Fixture", new(1, 1, 1, 8)), "claude-client"));
        await Send(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "getCurrentSelection", arguments = new { } } });
        var content = (await Receive()).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        var selected = JsonSerializer.Deserialize<JsonElement>(content);
        Require(selected.GetProperty("text").GetString() == "Fixture" && selected.GetProperty("filePath").GetString() == Path.Combine(project, "CLAUDE.md"),
            "Editor selection reaches the IDE protocol with the host's absolute file path.");
        var range = selected.GetProperty("selection");
        Require(range.GetProperty("start").GetProperty("line").GetInt32() == 0 && range.GetProperty("start").GetProperty("character").GetInt32() == 0 &&
            range.GetProperty("end").GetProperty("line").GetInt32() == 0 && range.GetProperty("end").GetProperty("character").GetInt32() == 7 &&
            !range.GetProperty("isEmpty").GetBoolean(), "The protocol counts lines and columns from zero; the plugin's contract from one.");
        // A selection in a plugin's own document (a Visualize drawing's file outside the workspace) is the current selection with its absolute path and lines, until a real editor takes over.
        var drawing = Path.Combine(Path.GetDirectoryName(project)!, "state", "visualize", "abc.md");
        async Task<JsonElement> Current(int id)
        {
            await Send(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = "getCurrentSelection", arguments = new { } } });
            return JsonSerializer.Deserialize<JsonElement>((await Receive()).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        }
        await runtime.CallAsync(new("claude-code", "selectionChanged", new IdeSelectionChanged(project, drawing, "First paragraph\n", new(3, 1, 5, 1)), "claude-client"));
        var fromDocument = await Current(30);
        Require(fromDocument.GetProperty("filePath").GetString() == drawing && fromDocument.GetProperty("text").GetString() == "First paragraph\n" &&
            fromDocument.GetProperty("selection").GetProperty("start").GetProperty("line").GetInt32() == 2 && fromDocument.GetProperty("selection").GetProperty("end").GetProperty("line").GetInt32() == 4,
            "A plugin document's selection reaches getCurrentSelection with its path and zero-based lines.");
        await runtime.CallAsync(new("claude-code", "selectionChanged", new IdeSelectionChanged(project, drawing, "", new(1, 1, 1, 1)), "claude-client"));
        Require((await Current(31)).GetProperty("selection").GetProperty("isEmpty").GetBoolean(), "Collapsing the document's selection clears it.");
        await runtime.CallAsync(new("claude-code", "selectionChanged", new IdeSelectionChanged(project, "CLAUDE.md", "Fixture", new(1, 1, 1, 8)), "claude-client"));
        Require((await Current(32)).GetProperty("filePath").GetString() == Path.Combine(project, "CLAUDE.md"), "A later selection in a real editor takes over.");
        await using var owner = runtime.SubscribeAsync(new("claude-code", "ideAction", null, "claude-client"), timeout.Token).GetAsyncEnumerator(timeout.Token);
        await using var peer = runtime.SubscribeAsync(new("claude-code", "ideAction", null, "other-client"), timeout.Token).GetAsyncEnumerator(timeout.Token);
        var next = owner.MoveNextAsync().AsTask();
        var peerNext = peer.MoveNextAsync().AsTask();
        await Send(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "openFile", arguments = new { filePath = Path.Combine(project, "CLAUDE.md"), preview = true } } });
        Require(await next.WaitAsync(timeout.Token), "The IDE action reaches the owning app client.");
        var action = PluginJson.Convert<IdeActionRequest>(owner.Current);
        Require(action.Kind == IdeActionKind.OpenFile && action.WorkspaceId == project && action.Params.Preview == true && !peerNext.IsCompleted,
            "IDE actions are addressed to the client that reported editor context, not broadcast.");
        await runtime.CallAsync(new("claude-code", "actionReply", new IdeActionReply(action.Id, new(true) { Value = JsonSerializer.SerializeToElement(new { success = true }) }), "claude-client"));
        var reply = await Receive();
        Require(reply.GetProperty("id").GetInt32() == 4 &&
            reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() == "Opened file: " + Path.Combine(project, "CLAUDE.md"),
            "The client's action result returns to the requesting CLI as MCP content.");
        async Task<string> Tool(int id, string name, object arguments, object? result)
        {
            await Send(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments } });
            if (result is not null)
            {
                Require(await owner.MoveNextAsync().AsTask().WaitAsync(timeout.Token), $"{name} reaches the owning client.");
                var request = PluginJson.Convert<IdeActionRequest>(owner.Current);
                Require(request.WorkspaceId == project, $"{name} acts in the session's workspace.");
                await runtime.CallAsync(new("claude-code", "actionReply", new IdeActionReply(request.Id, new(true) { Value = JsonSerializer.SerializeToElement(result) }), "claude-client"));
            }
            var answer = await Receive();
            Require(answer.TryGetProperty("id", out var answered) && answered.GetInt32() == id, $"{name} is answered before anything else is sent.");
            return answer.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        Require(await Tool(5, "close_tab", new { tab_name = "✻ [Claude Code] CLAUDE.md" }, new { closed = 1 }) == "TAB_CLOSED" &&
            await Tool(6, "close_tab", new { tab_name = "gone" }, new { closed = 0 }) == "Tab not found" &&
            await Tool(7, "closeAllDiffTabs", new { }, new { closed = 2 }) == "CLOSED_2_DIFF_TABS",
            "The tab tools answer with the words the CLI compares.");
        // The session names its own process; from then on it hears about its workspace and no other.
        await Send(new { jsonrpc = "2.0", method = "ide_connected", @params = new { pid = Environment.ProcessId } });
        async Task<int> Mention(string workspace) => PluginJson.Convert<IdeAtMentionResult>(await runtime.CallAsync(new("claude-code", "atMention",
            new IdeAtMention(workspace, "CLAUDE.md") { StartLine = 3, EndLine = 5 }, "claude-client"))).Sessions;
        Require(await Mention(Path.Combine(project, "elsewhere")) == 0, "A reference for another workspace reaches no session of this one.");
        var taken = 0;
        while (taken == 0) { taken = await Mention(project); if (taken == 0) await Task.Delay(20, timeout.Token); }
        var mention = await Receive();
        Require(taken == 1 && mention.GetProperty("method").GetString() == "at_mentioned" &&
            mention.GetProperty("params").GetProperty("filePath").GetString() == Path.Combine(project, "CLAUDE.md") &&
            mention.GetProperty("params").GetProperty("lineStart").GetInt32() == 2 && mention.GetProperty("params").GetProperty("lineEnd").GetInt32() == 4,
            "A file reference reaches the workspace's session with an absolute path and zero-based lines.");
        await runtime.CallAsync(new("claude-code", "documentClosed", new IdeDocumentClosed(project, "CLAUDE.md"), "claude-client"));
        Require(JsonSerializer.Deserialize<JsonElement>(await Tool(8, "getCurrentSelection", new { }, null)).GetProperty("success").GetBoolean() == false,
            "A closed tab's selection is forgotten, and the protocol is sent no notification about it.");
        socket.Abort();
        await timeout.CancelAsync();
        try { await peerNext; } catch (OperationCanceledException) { }
        Console.WriteLine("PASS Claude Code IDE: token authorization, initialization, catalog, zero-based selection, addressed action replies and file references");
    }

    private sealed class TypingTerminal : Tereditor.Plugins.Api.UI.ITerminalAccessoryApi
    {
        public List<string> Writes { get; } = [];
        public int Focused { get; private set; }
        public string[] Screen { get; init; } = [];
        public string WorkspaceId => "workspace";
        public string TabKey => "tab";
        public void Write(string data) => Writes.Add(data);
        public Task<IReadOnlyList<string>> ReadScreenTailAsync(int lines) => Task.FromResult<IReadOnlyList<string>>(Screen);
        public IDisposable HoldInput() => throw new NotSupportedException();
        public void Focus() => Focused++;
        public void SetKeyEncoding(Tereditor.Plugins.Api.UI.TerminalKeyEncoding encoding) { }
    }

    private static void Transcripts(string directory)
    {
        var path = Path.Combine(directory, "usage.jsonl");
        static string Turn(string id, int input, int output) => JsonSerializer.Serialize(new
        { type = "assistant", message = new { id, usage = new { input_tokens = input, output_tokens = output } } }) + "\n";
        File.WriteAllText(path, Turn("one", 10, 1) + Turn("one", 10, 3));
        var usage = new TranscriptUsage();
        Require(usage.Read(path) == new AgentTokenUsage(10, 3, 0, 0) { Context = 10 }, "Streaming blocks count once per message at their last usage.");
        var tail = Turn("two", 4, 2);
        File.AppendAllText(path, tail[..^1]);
        Require(usage.Read(path).Input == 10, "Incomplete transcript lines wait for completion.");
        File.AppendAllText(path, "\n");
        var subagents = Path.Combine(path[..^6], "subagents");
        Directory.CreateDirectory(subagents);
        File.WriteAllText(Path.Combine(subagents, "agent-one.jsonl"), Turn("child", 7, 6));
        Require(usage.Read(path) == new AgentTokenUsage(21, 11, 0, 0) { Context = 4 }, "Appended turns and subagent spending are included without recounting prior messages.");
        // A long session keeps its sum, not a record per message: only the latest messages can still get another line.
        var many = Path.Combine(directory, "many.jsonl");
        File.WriteAllText(many, string.Concat(Enumerable.Range(0, 5000).Select(index => Turn("m" + index, 2, 1) + Turn("m" + index, 2, 3))));
        var session = new TranscriptUsage();
        Require(session.Read(many) is { Input: 10_000, Output: 15_000 } && session.Held is { Files: 1, Messages: TranscriptUsage.RecentMessages },
            $"A session of 5000 messages keeps its sum and only its latest messages: {session.Read(many)}, {session.Held}.");
        File.AppendAllText(many, Turn("m4990", 2, 10));
        Require(session.Read(many).Output == 15_007, "A late line of a recent message still replaces its usage.");
        session.Forget(many);
        Require(session.Held == (0, 0), "A transcript no terminal shows any more holds nothing.");
        // A long transcript is read in chunks: the first read never holds the file, its text and its lines at once.
        var large = MemoryWorkloadMeasure.WriteTranscript(Path.Combine(directory, "large.jsonl"), 8 * 1024 * 1024);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Require(new TranscriptUsage().Read(large).Output > 0, "A long transcript's usage was not read.");
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Require(allocated < new FileInfo(large).Length / 2, $"Reading a long transcript's usage allocated {allocated >> 20} MB.");
        var stamp = DateTimeOffset.UtcNow;
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "user", timestamp = stamp, message = new { content = "[Request interrupted by user]" } }) +
            "\n{\"type\":\"file-history-snapshot\"}\n");
        Require(InterruptWatch.InterruptedSince(path, stamp.AddSeconds(-1)) && !InterruptWatch.InterruptedSince(path, stamp.AddSeconds(1)),
            "Interrupt detection ignores bookkeeping and rejects an older turn's marker.");
        // The poll runs every second per running tab: a long transcript (its tail starts mid-line) and the empty piece after
        // the final newline must not cost a thrown exception each time.
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(Turn("long", 1, 1), 2000)) +
            JsonSerializer.Serialize(new { type = "user", timestamp = stamp, message = new { content = "[Request interrupted by user]" } }) + "\n");
        var thrown = 0;
        var thread = Environment.CurrentManagedThreadId;
        // The event is process-wide: count only this thread's exceptions, so other work running meanwhile cannot fail the check.
        void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is JsonException && Environment.CurrentManagedThreadId == thread) thrown++;
        }
        AppDomain.CurrentDomain.FirstChanceException += Count;
        bool interrupted;
        try { interrupted = InterruptWatch.InterruptedSince(path, stamp.AddSeconds(-1)); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Count; }
        Require(interrupted && thrown == 0, $"Interrupt polling reads a long transcript's tail without exceptions ({thrown} thrown).");
        var store = new ClaudeCodeStore();
        store.Apply(new("workspace", "tab", new("stop") { Model = "sonnet", Todos = [new("Task", AgentTodoStatus.Pending)] }, ClaudeCodeStatus.Done) { Usage = new(10, 3, 0, 0) });
        store.Apply(new("workspace", "tab", new("model_switch") { Model = "opus" }));
        Require(store.Session("workspace", "tab") is { Status: ClaudeCodeStatus.Done, Model: "opus", Usage.Input: 10, Todos.Count: 1 },
            "A facts-only push retains the status, plan and usage in the client store.");
    }
}