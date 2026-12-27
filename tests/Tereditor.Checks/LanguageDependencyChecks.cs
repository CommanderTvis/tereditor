using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Language;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>System dependencies of language servers: probed per declared tool with a fake PATH, shown on the row before any start, and fulfilled by a host-wide path.</summary>
internal static class LanguageDependencyChecks
{
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static string Tool(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static void Run(string fixture)
    {
        var root = Path.Combine(fixture, "lsp-dependencies");
        var workspace = Path.Combine(root, "workspace"); Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "main.go"), "package main\n");
        var bin = Path.Combine(root, "bin"); Directory.CreateDirectory(bin);
        var savedPath = Environment.GetEnvironmentVariable("PATH"); var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE");
        Environment.SetEnvironmentVariable("PATH", bin); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        try
        {
            Links();
            Host(root, workspace, bin);
            Ui(root, workspace);
            RuntimesOff(root, workspace);
            Settings(root, bin, savedPath);
        }
        finally { Environment.SetEnvironmentVariable("PATH", savedPath); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>URLs in hint text are links to the right target, the words around them stay plain, and trailing punctuation is left out.</summary>
    private static void Links()
    {
        var text = new Tereditor.Plugins.UI.Kit.LinkedTextBlock { Source = "Get it from https://aka.ms/powershell or your package manager." };
        var links = text.Inlines!.OfType<Avalonia.Controls.Documents.InlineUIContainer>().Select(inline => (Control)inline.Child!).ToArray();
        Require(links.Length == 1 && Avalonia.Automation.AutomationProperties.GetName(links[0]) == "https://aka.ms/powershell", "The hint's URL did not become one link named by the URL.");
        Require(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text).SequenceEqual(["Get it from ", " or your package manager."]), "The words around the link were not plain text.");
        links[0].Measure(Avalonia.Size.Infinity);
        Require(TextBlock.GetBaselineOffset(links[0]) is > 0 and var baseline && baseline < links[0].DesiredSize.Height, "The link did not name its text baseline, so it would sit above the line.");
        Uri? opened = null;
        text.LinkClicked += (_, e) => opened = e.Url;
        links[0].RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter, Source = links[0] });
        Require(opened?.AbsoluteUri == "https://aka.ms/powershell" && links[0].Focusable && links[0].Cursor is not null, "Clicking the link did not raise it with the right target, focusable with a pointer cursor.");
        static string[] Urls(string value) => Tereditor.Plugins.UI.Kit.LinkedTextBlock.Split(value).Where(part => part.Url is not null).Select(part => part.Text).ToArray();
        Require(Urls("See https://a.example/x. Then (https://b.example/y), or https://c.example/z?q=(1).").SequenceEqual(["https://a.example/x", "https://b.example/y", "https://c.example/z?q=(1)"]),
            "Trailing punctuation became part of a link, or two URLs in one hint were not both found.");
        Require(Urls("no links here, not even http or xhttps://x").Length == 0 && new Tereditor.Plugins.UI.Kit.LinkedTextBlock { Source = "Needs Go" }.Text == "Needs Go", "Plain text was changed.");
        Console.WriteLine("PASS URLs in hints are links with the right target, plain words around them, and no trailing punctuation");
    }

    private static LanguageServerState Row(HostStateStore state, string workspace, string id) =>
        state.Languages.ExecuteAsync(new(workspace, Operation: "servers")).AsTask().GetAwaiter().GetResult().Servers.Single(row => row.Id == id);

    private static void Host(string root, string workspace, string bin)
    {
        var statePath = Path.Combine(root, "state");
        var state = new HostStateStore(statePath);
        var go = Row(state, workspace, "go").Dependencies!.Single();
        Require(go is { Executable: "go", State: "missing", Required: true, Override: false }, $"go was not reported missing and required: {go}.");
        var typescript = Row(state, workspace, "typescript").Dependencies!;
        Require(typescript.Select(item => item.Executable).SequenceEqual(["bun"]) && typescript.All(item => item.State == "download" && item.Problem.Contains("downloaded on first use", StringComparison.Ordinal)), "TypeScript did not declare bun as downloaded on first use.");
        state.Languages.ExecuteAsync(new(workspace, Operation: "retry", Server: "go")).AsTask().GetAwaiter().GetResult();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var detail = "";
        while (DateTime.UtcNow < deadline && !(detail = Row(state, workspace, "go").Detail).Contains("Needs Go", StringComparison.Ordinal)) Thread.Sleep(100);
        Require(detail.Contains("Needs Go", StringComparison.Ordinal), "A start without go did not name the missing dependency: " + detail);
        Require(Row(state, workspace, "go").State == "error", "A start without go did not end in the error state.");
        Require(new Tereditor.UI.Panels.LanguageDependencyList.DependencyRow(new("bun", "Bun", "found", "/cache/bun", "managed", "", ""), true).Text == "bun: /cache/bun (downloaded by tereditor)", "A downloaded tool is named as one from PATH.");
        Console.WriteLine("PASS dependency probe reports each declared tool missing on an empty PATH and a start names it");

        // The pane polls "servers" every few seconds: in steady state the poll walks no tree and searches no PATH, and an explicit action starts afresh.
        var service = (LanguageService)state.Languages;
        Row(state, workspace, "go");
        var walks = service.CensusWalks; var runs = service.ServerProbeRuns;
        for (var poll = 0; poll < 25; poll++) Row(state, workspace, "go");
        Require(service.CensusWalks == walks && service.ServerProbeRuns == runs, $"25 polls walked the tree {service.CensusWalks - walks} times and probed {service.ServerProbeRuns - runs} times.");
        state.Languages.ExecuteAsync(new(workspace, Operation: "stop", Server: "go")).AsTask().GetAwaiter().GetResult();
        Row(state, workspace, "go");
        Require(service.CensusWalks > walks && service.ServerProbeRuns > runs, "A stop did not make the next listing walk and probe again.");
        Console.WriteLine("PASS steady-state polls walk no tree and probe no tool; an explicit action refreshes both");

        var onPath = Tool(bin, "bun");
        state.Languages.ExecuteAsync(new(workspace, Operation: "stop", Server: "go")).AsTask().GetAwaiter().GetResult();
        var node = Row(state, workspace, "typescript").Dependencies!.Single(item => item.Executable == "bun");
        Require(node is { State: "found", Source: "path" } && node.Path == onPath, $"bun on PATH was not found: {node}.");
        Console.WriteLine("PASS a tool that appears on PATH is found without a restart");

        var mine = Tool(Path.Combine(root, "mine"), "go");
        StateWrites.Wait(() => state.ChangeAsync([HostStateChange.Setting("language-tool:go", mine)]));
        Require(LanguageServers.ParseTools(state.Current.Settings.LanguageTools).GetValueOrDefault("go") == mine, "The go path did not reach host state.");
        go = Row(state, workspace, "go").Dependencies!.Single();
        Require(go is { State: "found", Source: "override", Override: true } && go.Path == mine, $"The probe ignored the go path: {go}.");
        var servers = new LanguageServers(Path.Combine(root, "language")) { ToolPaths = () => state.Current.Settings.LanguageTools };
        var installation = servers.InstallationFor(LanguageServers.Catalog.Single(item => item.Id == "go"), workspace, "");
        Require(installation.RequireTool("go") == mine, "The launch did not use the go path.");
        Require(LanguageServers.ParseTools(new HostStateStore(statePath).Current.Settings.LanguageTools).GetValueOrDefault("go") == mine, "The go path was not persisted.");
        var refused = false;
        try { StateWrites.Wait(() => state.ChangeAsync([HostStateChange.Setting("language-tool:go", "relative/go")])); } catch (ArgumentException) { refused = true; }
        Require(refused, "A relative tool path was accepted.");
        StateWrites.Wait(() => state.ChangeAsync([HostStateChange.Setting("language-tool:go", "")]));
        Require(state.Current.Settings.LanguageTools.Length == 0, "Clearing the go path left it in host state.");
        go = Row(state, workspace, "go").Dependencies!.Single();
        Require(go is { State: "missing", Override: false }, $"Clearing the go path did not revert to PATH discovery: {go}.");
        refused = false;
        try { installation.RequireTool("go"); } catch (IOException) { refused = true; }
        Require(refused, "The launch still found go after its path was cleared.");
        Console.WriteLine("PASS a host-wide tool path persists, is probed and launched, and clearing it reverts to PATH");
    }

    private static void Ui(string root, string workspace)
    {
        var state = new HostStateStore(Path.Combine(root, "ui-state"));
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var host = System.Reflection.DispatchProxy.Create<IProjectServices, HeldReads>();
        var reads = (HeldReads)(object)host;
        reads.Inner = new LocalProjectAdapter(new ProjectServices(workspace, state));
        var pane = new Tereditor.UI.Panels.LanguagePanel(host, workspace, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 520, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            var servers = pane.FindControl<ListBox>("Servers")!;
            ListBoxItem GoRow()
            {
                for (var index = 0; index < servers.ItemCount; index++)
                    if (servers.Items[index]?.ToString() == "Go (gopls)" && servers.ContainerFromIndex(index) is ListBoxItem item) return item;
                return null!;
            }
            TextBlock Needs() => GoRow().GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ServerNeeds");
            bool Shows(string name, string text) => GoRow() is { } row && row.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Name == name && block.IsEffectivelyVisible && (block.Text ?? "").Contains(text, StringComparison.Ordinal));
            E2E.E2eWorkspace.Until(() => GoRow() is not null && Shows("ServerNeeds", "Needs Go"), "The Go row did not show Needs Go before any start.");
            Require(GoRow().GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "DependencyUsePath" && button.IsEffectivelyVisible), "The Go row offered no Use path….");
            Require(GoRow().GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "DependencyCopyHint" && button.IsEffectivelyVisible), "The Go row offered no install hint.");
            Require(Needs().Text == "Needs Go" && GoRow().GetLogicalDescendants().OfType<TextBlock>().Count(text => text.IsEffectivelyVisible && (text.Text ?? "").StartsWith("Needs ", StringComparison.Ordinal)) == 1,
                "The Go row did not show Needs Go exactly once.");
            Console.WriteLine("PASS the Go row shows Needs Go once, with Use path… and the install hint before any start");
            Require(Tereditor.UI.Panels.LanguageDependencyList.RepeatsNeeds("Needs Go. Get it from https://go.dev/dl/ or your package manager.", "Needs Go")
                && !Tereditor.UI.Panels.LanguageDependencyList.RepeatsNeeds("", "Needs Go"), "A failed start's detail repeating Needs Go was not recognized, so the row would show it twice.");
            Console.WriteLine("PASS a failed row whose detail opens with Needs Go drops the short line");
            var mine = Tool(Path.Combine(root, "ui-mine"), "go");
            StateWrites.Wait(() => shared.ChangeAsync(HostStateChange.Setting("language-tool:go", mine)));
            E2E.E2eWorkspace.Until(() => GoRow() is not null && !Needs().IsEffectivelyVisible, "The Go row kept Needs Go after its path was set.");
            StateWrites.Wait(() => shared.ChangeAsync(HostStateChange.Setting("language-tool:go", "")));
            E2E.E2eWorkspace.Until(() => Shows("ServerNeeds", "Needs Go"), "The Go row did not show Needs Go again after the path was cleared.");
            Console.WriteLine("PASS the row follows the host-wide go path on broadcast, set and cleared");
            // From here the pane's own awaits must return to the UI thread, as in the app.
            SynchronizationContext.SetSynchronizationContext(previous);
            // A Start pressed while the pane reads waits its turn; the row then leaves its old state together with the message.
            E2E.E2eWorkspace.Until(() => pane.Idle);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Hold = release.Task;
            pane.RefreshNow();
            Require(!pane.Idle, "The pane's read was not held.");
            servers.SelectedItem = GoRow().Content;
            servers.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            reads.Hold = Task.CompletedTask;
            release.SetResult();
            E2E.E2eWorkspace.Until(() => ((Tereditor.UI.Panels.LanguagePanel.ServerRow)GoRow().Content!).Server is { State: "error" } failed && failed.Detail.StartsWith("Needs Go.", StringComparison.Ordinal), "The Go row did not leave its starting state after Needs Go.");
            Console.WriteLine("PASS a start without go ends in the error state, not in installing");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); }
    }

    /// <summary>The project services with the pane's own list reads held back while <see cref="Hold"/> is open.</summary>
    public class HeldReads : System.Reflection.DispatchProxy
    {
        internal IProjectServices Inner { get; set; } = null!;
        internal Task Hold { get; set; } = Task.CompletedTask;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IProjectServices.LanguageAsync) && args![0] is LanguageRequest { Operation: "servers" } request && !Hold.IsCompleted) return Read(request, (CancellationToken)args[1]!);
            return method.Invoke(Inner, args);
        }

        private async ValueTask<LanguageResult> Read(LanguageRequest request, CancellationToken token)
        {
            await Hold.WaitAsync(token);
            return await Inner.LanguageAsync(request, token);
        }
    }

    /// <summary>A Bun that is missing only because Runtimes is off shows Turn it on; the click switches the plugin on through host state and tells the row to start again. A missing tool of any other kind shows none.</summary>
    private static void RuntimesOff(string root, string unused)
    {
        var state = new HostStateStore(Path.Combine(root, "runtimes-off-state"));
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var list = new Tereditor.UI.Panels.LanguageDependencyList
        {
            Dependencies = [
            new("bun", "Bun", "missing", "", "managed", "Install Bun", "Bun is not installed and Runtimes is off."),
            new("go", "Go", "missing", "", "", "Install Go")]
        };
        Tereditor.UI.Panels.LanguageDependencyList.SetHostState(list, shared);
        var turned = 0;
        list.AddHandler(Tereditor.UI.Panels.LanguageDependencyList.TurnedOnEvent, (_, _) => turned++);
        var window = new Window { Width = 520, Height = 400, Content = list };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var buttons = list.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "DependencyTurnOn" && button.IsEffectivelyVisible).ToArray();
            Require(buttons.Length == 1 && buttons[0].DataContext is Tereditor.UI.Panels.LanguageDependencyList.DependencyRow { Dependency.Executable: "bun" }, "Turn it on shows once, on the Bun row only.");
            Require(!(shared.Current.PluginSettings.TryGetValue("runtimes", out var before) && before.ToString().Contains("true", StringComparison.Ordinal)), "Runtimes was on before the click.");
            buttons[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2E.E2eWorkspace.Until(() => turned == 1 && shared.Current.PluginSettings.TryGetValue("runtimes", out var after) && after.ToString().Contains("true", StringComparison.Ordinal), "Turn it on did not switch Runtimes on and tell the row.");
            Console.WriteLine("PASS a missing Bun while Runtimes is off offers Turn it on, and the click switches the plugin on and restarts the row");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); }
    }

    /// <summary>Settings › Code Intelligence shows the same rows as the pane, marks the server in its rail, and both follow one host-wide path.</summary>
    private static void Settings(string root, string bin, string? savedPath)
    {
        // The workbench runs Git and the Go row must stay missing. A runner keeps go beside git (/usr/bin), so then git alone gets a directory of its own.
        var git = (savedPath ?? "").Split(Path.PathSeparator).Where(directory => directory.Length > 0).Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "git.exe" : "git")).FirstOrDefault(File.Exists);
        if (git is not null)
        {
            var directory = Path.GetDirectoryName(git)!;
            if (!File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "go.exe" : "go"))) Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + directory);
            else if (!OperatingSystem.IsWindows())
            {
                directory = Path.Combine(root, "git-only"); Directory.CreateDirectory(directory);
                File.CreateSymbolicLink(Path.Combine(directory, "git"), git);
                Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + directory);
            }
        }
        using var app = new E2E.E2eWorkspace(Path.Combine(root, "settings-workspace"), openFiles: false);
        var shared = app.Workbench.State;
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(app.Root, app.State!)), app.Root, _ => Task.CompletedTask, shared);
        File.WriteAllText(Path.Combine(app.Root, "main.go"), "package main\n");
        var paneWindow = new Window { Width = 520, Height = 900, Content = pane };
        paneWindow.Show();
        var settings = new Tereditor.UI.Panels.SettingsView(app.Window, () => { }, section: "Code Intelligence");
        app.Window.ShowInOverlay(settings);
        try
        {
            T Find<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            var rail = Find<ListBox>("LspServer");
            E2E.E2eWorkspace.Until(() => rail.ItemCount == LanguageServers.Catalog.Count, "The settings rail did not list the catalog.");
            void Select(string id) => rail.SelectedItem = rail.Items.Cast<object>().First(item => item?.ToString() == id);
            bool Marked(string id) => rail.ContainerFromItem(rail.Items.Cast<object>().First(item => item?.ToString() == id)!) is { } item
                && item.GetLogicalDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Any(marker => marker.Name == "LspMissingMarker" && marker.IsVisible);
            bool Shows(string text) => Find<StackPanel>("LspDependencySection").IsVisible
                && settings.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Name == "DependencyState" && block.IsEffectivelyVisible && (block.Text ?? "").Contains(text, StringComparison.Ordinal));
            Select("go");
            E2E.E2eWorkspace.Until(() => Shows("Needs Go") && Marked("go"), "Settings did not show Needs Go and its rail marker before any start.");
            Require(settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "DependencyUsePath" && button.IsEffectivelyVisible), "Settings offered no Use path… for go.");
            Require(settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "DependencyCopyHint" && button.IsEffectivelyVisible), "Settings offered no install hint for go.");
            Require(!Marked("clangd"), "A server with no system dependencies carries the missing marker.");
            Select("clangd");
            E2E.E2eWorkspace.Until(() => Find<TextBlock>("LspServerHeading").Text == "clangd" && !Find<StackPanel>("LspDependencySection").IsVisible, "A server with no system dependencies showed the section.");
            Require(!settings.GetLogicalDescendants().OfType<CheckBox>().Any(control => control.Content?.ToString() == "Allow this server to start"), "The per-server allow checkbox came back.");
            Console.WriteLine("PASS Settings shows Needs Go with the rail marker before any start, and nothing for a server without dependencies");
            Select("go");
            var launched = new List<Uri>();
            var launcher = Tereditor.Plugins.CodeIntelligence.UI.ProviderLinks.Launch;
            Tereditor.Plugins.CodeIntelligence.UI.ProviderLinks.Launch = (_, uri) => { launched.Add(uri); return Task.CompletedTask; };
            try
            {
                E2E.E2eWorkspace.Until(() => Shows("Needs Go"), "The Go row was not shown.");
                var hint = settings.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.LinkedTextBlock>().Single(block => block.Name == "DependencyHint" && block.IsEffectivelyVisible);
                var link = hint.Inlines!.OfType<Avalonia.Controls.Documents.InlineUIContainer>().Single().Child!;
                link.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter, Source = link });
                Require(launched.Select(uri => uri.AbsoluteUri).SequenceEqual(["https://go.dev/dl/"]), "The Go hint's URL did not open through the app's launcher.");
            }
            finally { Tereditor.Plugins.CodeIntelligence.UI.ProviderLinks.Launch = launcher; }
            var servers = pane.FindControl<ListBox>("Servers")!;
            bool PaneNeeds() => Enumerable.Range(0, servers.ItemCount).Any(index => servers.Items[index]?.ToString() == "Go (gopls)" && servers.ContainerFromIndex(index) is ListBoxItem row
                && row.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Name == "ServerNeeds" && block.IsEffectivelyVisible));
            E2E.E2eWorkspace.Until(PaneNeeds, "The pane did not show Needs Go next to Settings.");
            var mine = Tool(Path.Combine(root, "settings-mine"), "go");
            var update = Task.Run(async () => await shared.ChangeAsync(HostStateChange.Setting("language-tool:go", mine)));
            E2E.E2eWorkspace.Until(() => update.IsCompleted && Shows(mine + " (your path)") && !Marked("go") && !PaneNeeds(), "Setting the go path through the host did not update both Settings and the pane.");
            update.GetAwaiter().GetResult();
            var clear = settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "DependencyClearPath" && button.IsEffectivelyVisible);
            clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2E.E2eWorkspace.Until(() => app.State!.Current.Settings.LanguageTools.Length == 0 && Shows("Needs Go") && Marked("go") && PaneNeeds(), "Clear path in Settings did not revert both surfaces to Needs Go.");
            Console.WriteLine("PASS a go path set through the host and cleared from Settings updates Settings, its rail marker and the pane");
        }
        finally { settings.Close(); paneWindow.Close(); }
    }
}