using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>The Code Intelligence pane and the shared pane header from very narrow to wide: names never break inside a word, actions stay reachable and titles never run under their buttons.</summary>
internal static class LanguagePaneNarrowChecks
{
    private static readonly double[] Widths = [160, 220, 320, 480];

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    internal static void Run(string fixture)
    {
        Header(fixture);
        Rows(fixture);
        Dense(fixture);
        Churn(fixture);
        Hidden(fixture);
        Scrolls(fixture);
        Poll(fixture);
        Suggestion(fixture);
        NoPlugins(fixture);
        ServicesOff(fixture);
        Burst(fixture);
        UiThreadCalls(fixture);
        LanguageLifecycleLogChecks.Run(fixture);
    }

    /// <summary>A pane taller than its window scrolls and keeps its offset across refreshes (a selected row must not pull itself into view): the wheel over any part of it moves the one vertical ScrollViewer, the last row can be reached, and nothing is wider than the viewport.</summary>
    private static void Scrolls(string fixture)
    {
        var root = Path.Combine(fixture, "language-scroll"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 260, Height = 300, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            pane.ShowInventory(Enumerable.Range(0, 12).Select(index => new LanguageServerState($"fake-{index}", "file.x", "error", $"detail {index}", "1")).ToArray());
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var scroll = pane.FindControl<ScrollViewer>("PaneScroll")!;
            var servers = pane.FindControl<ListBox>("Servers")!;
            var section = pane.FindControl<StackPanel>("LanguageServersSection")!;
            Require(section.Children.OfType<Tereditor.UI.Panels.LanguageRunningView>().Count() == 1 && section.Children.IndexOf(section.Children.OfType<Tereditor.UI.Panels.LanguageRunningView>().Single()) > section.Children.IndexOf(servers),
                "The running servers list must sit in the Language servers section under the server list, above the plugin sections.");
            Require(scroll.Extent.Height > scroll.Viewport.Height + 1, $"The pane does not overflow (extent {scroll.Extent.Height}, viewport {scroll.Viewport.Height}).");
            Require(scroll.Extent.Width <= scroll.Viewport.Width + 0.5, $"The pane is wider than its viewport (extent {scroll.Extent.Width}, viewport {scroll.Viewport.Width}).");
            foreach (var point in new[] { new Point(130, 20), new Point(130, 150), new Point(130, 280) })
            {
                scroll.Offset = default; window.UpdateLayout();
                window.MouseWheel(point, new Vector(0, -3)); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                Require(scroll.Offset.Y > 0, $"The wheel at {point} did not scroll the pane (offset {scroll.Offset.Y}).");
            }
            scroll.Offset = new Vector(0, scroll.Extent.Height); window.UpdateLayout();
            var last = (Control)servers.ContainerFromIndex(servers.ItemCount - 1)!;
            var bottom = last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)!.Value.Y;
            Require(bottom <= scroll.Viewport.Height + 0.5, $"The last row ends at {bottom}, below the viewport {scroll.Viewport.Height}.");
            servers.SelectedIndex = 3; window.UpdateLayout();
            scroll.Offset = new Vector(0, scroll.Extent.Height); window.UpdateLayout();
            var before = scroll.Offset.Y;
            for (var round = 0; round < 3; round++)
            {
                pane.ShowInventory(Enumerable.Range(0, 12).Select(index => new LanguageServerState($"fake-{index}", "file.x", "error", $"detail {index} round {round}", "1")).ToArray());
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            }
            Require(scroll.Offset.Y >= before - 1, $"A refresh moved the scroll offset from {before} to {scroll.Offset.Y}.");
            Console.WriteLine("PASS The Code Intelligence pane scrolls with the wheel, reaches its last row and does not overflow horizontally");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>The "Suggested by file" line wraps onto as many lines as the file name needs instead of ending in an ellipsis, and Hide stays visible beside or below it.</summary>
    private static void Suggestion(string fixture)
    {
        var root = Path.Combine(fixture, "language-suggestion"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        var window = new Window { Width = 300, Height = 600, Content = pane };
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            var file = "src/Company.Product.Module/Company.Product.Module.Services.Implementation.csproj";
            foreach (var width in new double[] { 300, 700 })
            {
                window.Width = width;
                pane.ShowInventory([new LanguageServerState("fake-0", file, "idle", "detail", "1")]);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var row = (Control)pane.FindControl<ListBox>("Servers")!.ContainerFromIndex(0)!;
                var text = row.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Text == "Suggested by file: " + file);
                var lines = text.TextLayout.TextLines;
                Require(text.TextTrimming == Avalonia.Media.TextTrimming.None && lines.Sum(line => line.Length) >= text.Text!.Length,
                    $"At {width}px the suggestion is trimmed ({lines.Count} lines, {lines.Sum(line => line.Length)} of {text.Text!.Length} characters).");
                Require(lines.All(line => line.WidthIncludingTrailingWhitespace <= text.Bounds.Width + 0.5), $"At {width}px a suggestion line is wider than its block.");
                if (width < 400) Require(lines.Count > 1, "The long suggestion should wrap at the narrow width.");
                var hide = row.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ServerHideAction");
                var at = hide.TranslatePoint(default, row)!.Value;
                Require(hide.IsEffectivelyVisible && at.X >= 0 && at.X + hide.Bounds.Width <= row.Bounds.Width + 0.5 && at.Y + hide.Bounds.Height <= row.Bounds.Height + 0.5,
                    $"At {width}px Hide is not fully inside the row.");
            }
            Console.WriteLine("PASS The suggested-by line wraps instead of trimming and Hide stays visible at narrow and wide widths");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>The visible text blocks of the Language servers section (the path line and button labels excluded): a state shows at most two.</summary>
    private static int TextLines(Tereditor.UI.Panels.LanguagePanel pane) =>
        pane.FindControl<StackPanel>("LanguageServersSection")!.GetVisualDescendants().OfType<TextBlock>()
            .Count(text => text.IsEffectivelyVisible && text.FontSize < 16 && !string.IsNullOrEmpty(text.Text) && text.FindAncestorOfType<Button>() is null && text.FindAncestorOfType<ComboBox>() is null);

    /// <summary>With language services off the section is one short line and a Turn on action: no limits note, no state prefix, no no-plugins block, no server list. Turn on saves the setting through host state.</summary>
    private static void ServicesOff(string fixture)
    {
        var root = Path.Combine(fixture, "language-services-off"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        shared.ChangeAsync(HostStateChange.Setting("lsp-enabled", "false")).GetAwaiter().GetResult();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared, openPlugins: () => { });
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        var window = new Window { Width = 320, Height = 600, Content = pane };
        window.Show();
        try
        {
            var off = pane.FindControl<StackPanel>("ServicesOff")!;
            E2E.E2eWorkspace.Until(() => off.IsVisible && pane.Idle, "Switching language services off did not show the off line.");
            Require(pane.FindControl<TextBlock>("ServicesOffText")!.Text == "Language services are off.", "The off line is not the short sentence.");
            Require(TextLines(pane) == 1, "The off state shows more than one line of text: " + TextLines(pane));
            Require(!pane.FindControl<TextBlock>("LifetimeNote")!.IsVisible && !pane.FindControl<TextBlock>("Status")!.IsVisible && !pane.FindControl<StackPanel>("NoPlugins")!.IsVisible
                && !pane.FindControl<ListBox>("Servers")!.IsVisible && !pane.FindControl<ComboBox>("AddServer")!.IsVisible, "The off state still shows limits, status, no-plugins or the server list.");
            var turnOn = pane.FindControl<Button>("ServicesOffTurnOn")!;
            Require(turnOn.IsVisible, "The off state has no Turn on action.");
            turnOn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2E.E2eWorkspace.Until(() => shared.Current.Settings.LspEnabled && !off.IsVisible && pane.Idle, "Turn on did not switch language services on and clear the off line.");
            Require(pane.FindControl<TextBlock>("LifetimeNote")!.IsVisible, "The limits note did not return after Turn on.");
            Console.WriteLine("PASS the Language pane shows one short line and a Turn on action while language services are off");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>With no language server in the host's inventory (no plugin enabled) the pane says so and opens Settings › Plugins instead of showing an empty list and a greyed dropdown; a read still in flight and a non-empty inventory show the usual list.</summary>
    private static void NoPlugins(string fixture)
    {
        var root = Path.Combine(fixture, "language-no-plugins"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var opened = 0;
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared, openPlugins: () => opened++);
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        var window = new Window { Width = 320, Height = 600, Content = pane };
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            pane.ShowInventory([]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var message = pane.FindControl<StackPanel>("NoPlugins")!;
            Require(message.IsVisible && pane.FindControl<TextBlock>("NoPluginsText")!.Text == "No language server plugins are enabled. Turn one on in Settings › Plugins.", "An empty inventory did not show the no-plugins message.");
            Require(!pane.FindControl<ListBox>("Servers")!.IsVisible && !pane.FindControl<ComboBox>("AddServer")!.IsVisible, "The empty list and dropdown stay visible beside the no-plugins message.");
            Require(TextLines(pane) <= 1, "The no-plugins state shows more than one line of text: " + TextLines(pane) + " (status '" + pane.FindControl<TextBlock>("Status")!.Text + "').");
            var open = pane.FindControl<Button>("NoPluginsOpen")!;
            open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(opened == 1, "The no-plugins message did not open Settings › Plugins.");
            pane.ShowInventory([new LanguageServerState("fake-0", "file.x", "idle", "detail", "1")]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Require(!message.IsVisible && pane.FindControl<ListBox>("Servers")!.IsVisible && pane.FindControl<ComboBox>("AddServer")!.IsVisible, "A non-empty inventory still shows the no-plugins message.");
            pane.Retarget(Path.Combine(root, "other"));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Require(!message.IsVisible, "The no-plugins message shows while the next workspace is still being read.");
            Console.WriteLine("PASS the Language pane explains that no language server plugins are enabled and links to Settings › Plugins");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>The pane re-reads the host every few seconds and each reply carries freshly built arrays and lists; an unchanged server must keep its row container, or every poll rebuilds the rows and drops a click or drag in flight.</summary>
    private static void Poll(string fixture)
    {
        var root = Path.Combine(fixture, "language-poll"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 480, Height = 600, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            static LanguageServerState[] Reply() => Enumerable.Range(0, 3).Select(index => new LanguageServerState($"fake-{index}", "file.x", "idle", "detail", "1")
            {
                Presentation = new("Fake", [1, 2], "svg", ["compilerFlags"], ["other"]),
                Dependencies = [new("tool", "Tool", "found", "/bin/tool", "path", "")]
            }).ToArray();
            var servers = pane.FindControl<ListBox>("Servers")!;
            pane.ShowInventory(Reply());
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var first = Enumerable.Range(0, 3).Select(index => servers.ContainerFromIndex(index)).ToArray();
            for (var round = 0; round < 5; round++)
            {
                pane.ShowInventory(Reply());
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            }
            for (var index = 0; index < 3; index++)
                Require(ReferenceEquals(first[index], servers.ContainerFromIndex(index)), $"An unchanged server row {index} was rebuilt by a poll reply.");
            Console.WriteLine("PASS An unchanged inventory reply keeps the Code Intelligence rows in place");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>
    /// Starting Roslyn on a many-project solution: every poll carries a row whose detail joins one progress message per project still loading, a plugin state blob and
    /// changing usage. Each reply is UI-thread work (row replacement, text layout), so the slowest reply must stay inside the frame budget and a reply must not
    /// grow with the number of tokens the server has open.
    /// </summary>
    private static void Burst(string fixture)
    {
        var root = Path.Combine(fixture, "language-burst"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 320, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            var open = Enumerable.Range(0, 5000).ToDictionary(index => "t" + index, index => $"Loading project src/Company.Product.Module{index}/Company.Product.Module{index}.csproj");
            var line = Tereditor.Host.Core.Language.LanguageSession.ProgressDetail(open);
            Require(line.Length < 500 && line.EndsWith("(+4997 more)", StringComparison.Ordinal), $"The session's progress detail for 5000 open tokens is {line.Length} characters: {line[..Math.Min(80, line.Length)]}");
            Require(Tereditor.Host.Core.Language.LanguageSession.ProgressDetail(new Dictionary<string, string>()) == "Ready", "No open token is not Ready.");
            foreach (var tokens in new[] { 120, 2000 })
            {
                var slowest = 0.0; var total = 0.0;
                for (var round = 0; round < 20; round++)
                {
                    var detail = string.Join("; ", Enumerable.Range(0, tokens).Select(index => $"Loading project src/Company.Product.Module{index}/Company.Product.Module{index}.csproj ({round + index % 7}/{tokens})"));
                    var rows = new[] { "csharp", "typescript", "clangd", "shell", "python" }.Select(id => new LanguageServerState(id, "file.x", id == "csharp" ? "initializing" : "ready", id == "csharp" ? detail : "Ready", "1")
                    {
                        PluginState = "{\"kind\":\"info\",\"message\":\"" + new string('x', 2000) + round + "\"}",
                        Usage = new LanguageUsageSummary(round, round, 0, DateTime.UtcNow.ToString("O")),
                        Presentation = new("Fake", [1, 2], "svg", [], [])
                    }).ToArray();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    pane.ShowInventory(rows);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    watch.Stop();
                    slowest = Math.Max(slowest, watch.Elapsed.TotalMilliseconds); total += watch.Elapsed.TotalMilliseconds;
                }
                Console.WriteLine($"MEASURE burst with {tokens} open progress tokens: slowest reply {slowest:F0} ms, mean {total / 20:F0} ms");
                // The mean is the budget (one slow sample is machine noise); the slowest is reported.
                Require(total / 20 < 100, $"Poll replies with {tokens} open progress tokens took {total / 20:F0} ms on average on the UI thread (slowest {slowest:F0} ms, budget 100 ms).");
            }
            Console.WriteLine("PASS A Roslyn start burst keeps the average pane update inside the frame budget");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>Forwards to a target and records whether each call arrived on the UI thread.</summary>
    private class Recorder : System.Reflection.DispatchProxy
    {
        internal object? Target; internal Func<System.Reflection.MethodInfo, object?[]?, object?>? Fake;
        internal readonly System.Collections.Concurrent.ConcurrentBag<string> OnUi = [];
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && method!.Name is "LanguageAsync" or "LanguageTermsAsync" or "RequestAsync")
                OnUi.Add(method.Name + " " + (args?.FirstOrDefault() is LanguageRequest request ? request.Operation : ""));
            return Fake is not null ? Fake(method!, args) : method!.Invoke(Target, args);
        }
    }

    /// <summary>The Code Intelligence pane, its configuration view and Air Context's section poll the host: none of those calls may run on the UI thread, since an embedded host runs a handler on its caller's thread until its first real async step.</summary>
    private static void UiThreadCalls(string fixture)
    {
        var root = Path.Combine(fixture, "language-ui-thread"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var projects = System.Reflection.DispatchProxy.Create<IProjectServices, Recorder>();
        ((Recorder)(object)projects).Target = new LocalProjectAdapter(new ProjectServices(root, state));
        var plugins = System.Reflection.DispatchProxy.Create<Tereditor.Plugins.Api.UI.IPluginUIContext, Recorder>();
        var requests = 0;
        ((Recorder)(object)plugins).Fake = (method, _) =>
        {
            if (method.Name == "RequestAsync") Interlocked.Increment(ref requests);
            var type = method.ReturnType;
            if (type == typeof(IDisposable)) return null;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                var result = type.GetGenericArguments()[0];
                var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1\" height=\"1\"/>";
                object? value = result == typeof(string) ? svg : result == typeof(byte[]) ? System.Text.Encoding.UTF8.GetBytes(svg) : null;
                return type.GetConstructor([result])!.Invoke([value]);
            }
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        };
        var pane = new Tereditor.UI.Panels.LanguagePanel(projects, root, _ => Task.CompletedTask, shared);
        var air = new Tereditor.Plugins.AirContext.UI.AirContextPane(plugins, root, account: false);
        var view = new Tereditor.UI.Panels.LanguageConfigurationView(projects, root, new LanguageServerState("fake", "file.x", "idle", "", "1"));
        var panel = new StackPanel { Children = { pane, air, view } };
        var window = new Window { Width = 480, Height = 600, Content = panel };
        var observed = 0;
        Tereditor.Plugins.AirContext.UI.AirContextPane.RequestObserver = () =>
        {
            Interlocked.Increment(ref observed);
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) ((Recorder)(object)plugins).OnUi.Add("AirContext request");
        };
        window.Show();
        try
        {
            E2E.E2eWorkspace.Until(() => pane.Idle && Volatile.Read(ref requests) > 0, "The pane and Air Context did not finish their first requests.");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var onUi = ((Recorder)(object)projects).OnUi.Concat(((Recorder)(object)plugins).OnUi).ToArray();
            Require(onUi.Length == 0, "Host calls ran on the UI thread: " + string.Join(", ", onUi));
            Console.WriteLine($"PASS The Code Intelligence pane, its configuration view and Air Context start no host or plugin request on the UI thread ({requests} plugin requests)");
        }
        finally { Tereditor.Plugins.AirContext.UI.AirContextPane.RequestObserver = null; window.Close(); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>Hide removes a suggested row behind "1 hidden · Show", persists per project in host state, stops suggesting it, and Show/Unhide bring it back.</summary>
    private static void Hidden(string fixture)
    {
        var root = Path.Combine(fixture, "language-hidden"); Directory.CreateDirectory(Path.Combine(root, "scripts"));
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        File.WriteAllText(Path.Combine(root, "scripts", "window-probe.m"), "int main(void) { return 0; }");
        File.WriteAllText(Path.Combine(root, "Program.cs"), "class Program {}");
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 480, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            const string clangd = "C / C++ (clangd)";
            var servers = pane.FindControl<ListBox>("Servers")!;
            var toggle = pane.FindControl<Button>("HiddenToggle")!;
            ListBoxItem? Row(string name) => Enumerable.Range(0, servers.ItemCount).Where(index => servers.Items[index]?.ToString() == name)
                .Select(index => servers.ContainerFromIndex(index) as ListBoxItem).FirstOrDefault();
            void Click(ListBoxItem row, string name) => row.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == name && button.IsEffectivelyVisible)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2E.E2eWorkspace.Until(() => Row(clangd) is not null && !toggle.IsVisible, "The hidden-servers fixture did not suggest clangd.");
            for (var index = 0; index < servers.ItemCount; index++)
            {
                var needs = ((ListBoxItem)servers.ContainerFromIndex(index)!).GetLogicalDescendants().OfType<TextBlock>()
                    .Count(text => text.IsEffectivelyVisible && (text.Text ?? "").StartsWith("Needs ", StringComparison.Ordinal));
                Require(needs <= 1, $"'{servers.Items[index]}' showed Needs {needs} times.");
            }
            Click(Row(clangd)!, "ServerHideAction");
            E2E.E2eWorkspace.Until(() => Row(clangd) is null && toggle.IsVisible && toggle.Content as string == "1 hidden · Show", "Hide did not remove clangd behind 1 hidden · Show.");
            Require(state.Current.ProjectLanguageHidden.GetValueOrDefault(root) == "[\"clangd\"]", "Hide did not reach host state for the project.");
            Require(new HostStateStore(statePath).Current.ProjectLanguageHidden.GetValueOrDefault(root) == "[\"clangd\"]", "The hidden server did not survive reload.");
            Require(!(pane.FindControl<ComboBox>("AddServer")!.ItemsSource?.Cast<string>() ?? []).Contains("clangd"), "A hidden server was still offered.");
            Require(Row("C# (Roslyn)") is not null, "Hiding clangd hid another server.");
            Console.WriteLine("PASS Hide removes a suggested server behind 1 hidden · Show, persisted per project, and stops suggesting it");
            toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2E.E2eWorkspace.Until(() => Row(clangd) is { } row && row.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ServerUnhideAction" && button.IsEffectivelyVisible),
                "Show did not reveal the hidden server with Unhide.");
            Click(Row(clangd)!, "ServerUnhideAction");
            E2E.E2eWorkspace.Until(() => Row(clangd) is not null && !toggle.IsVisible && !state.Current.ProjectLanguageHidden.ContainsKey(root), "Unhide did not bring clangd back.");
            Console.WriteLine("PASS Show reveals hidden servers and Unhide restores them");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    /// <summary>Refreshing ~20 servers 50 times keeps one row per server: rows from the first refreshes are collected, so no scope or subscription retains them.</summary>
    private static void Churn(string fixture)
    {
        var root = Path.Combine(fixture, "language-churn"); Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 320, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            var servers = pane.FindControl<ListBox>("Servers")!;
            const int count = 20;
            var early = new List<WeakReference>();
            for (var round = 0; round < 50; round++)
            {
                pane.ShowInventory(Enumerable.Range(0, count).Select(index => new LanguageServerState($"fake-{index}", "file.x", round % 2 == 0 ? "ready" : "error", $"round {round}", "1")).ToArray());
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                if (round < 3) early.AddRange(servers.Items.Cast<object>().Select(item => new WeakReference(item)));
            }
            // The pane also asks the host for its real inventory when it opens; that reply may land mid-churn and replace the fake one
            // (the host is the truth), so settle that request and show the final inventory again before counting.
            E2E.E2eWorkspace.Until(() => pane.Idle, "The pane's own inventory request did not finish.");
            pane.ShowInventory(Enumerable.Range(0, count).Select(index => new LanguageServerState($"fake-{index}", "file.x", "ready", "final", "1")).ToArray());
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Require(servers.ItemCount == count, $"The pane showed {servers.ItemCount} rows for {count} servers.");
            for (var pass = 0; pass < 2; pass++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            var alive = early.Count(reference => reference.IsAlive);
            Require(alive == 0, $"{alive} of {early.Count} server rows from early refreshes were still reachable after 50 refreshes.");
            Console.WriteLine("PASS 50 refreshes of 20 servers leave one row per server and release replaced rows");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    private const double PlainSuggestedRowBudget = 56;

    /// <summary>The home folder reads as ~ in displayed paths only: whole-segment prefix, never a sibling, never outside it, never a Windows path (unless the switch is on).</summary>
    private static void HomeAbbreviation()
    {
        const string home = "/Users/someone";
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(home + "/Projects/x", home, false) == "~/Projects/x", "A path under the home must read ~/...");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(home, home, false) == "~" && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(home + "/", home, false) == "~/", "The home itself must read ~.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(home + "2/x", home, false) == home + "2/x", "A sibling that only shares the home's text must stay as it is.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate("/opt/x", home, false) == "/opt/x", "A path outside the home must stay as it is.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(home + "/a", null, false) == home + "/a" && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate("/home/me", null, false) == "/home/me", "Without the host's home nothing is guessed: the path stays in full.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate("/Users/other/x", home, false) == "/Users/other/x" && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate("/home/someone/x", home, false) == "/home/someone/x", "Another user's home stays in full.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate("/srv/h/p", "/srv/h/", false) == "~/p", "A trailing separator on the host's home does not matter.");
        const string windows = @"C:\Users\someone\Projects\x";
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.AbbreviateWindowsHome == false && Tereditor.Plugins.UI.Kit.ScopedSetting.AbbreviateHomePath(windows) == windows
            && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(windows, @"C:\Users\someone", false) == windows, "A Windows path must stay untouched while the switch is off.");
        Require(Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(windows, @"C:\Users\someone", true) == @"~\Projects\x" && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(windows, @"c:\users\SOMEONE", true) == @"~\Projects\x"
            && Tereditor.Plugins.UI.Kit.ScopedSetting.Abbreviate(@"C:\Users\someone2\x", @"C:\Users\someone", true) == @"C:\Users\someone2\x", "With the switch on a Windows path must read ~\\Projects\\x, case-blind, whole segments only.");
        var before = Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome;
        try
        {
            Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome = null;
            Require(Tereditor.Plugins.UI.Kit.PathLine.Label("/Users/someone/p") == "/Users/someone/p" && Tereditor.Plugins.UI.Kit.ScopedSetting.AbbreviateHomePath("/Users/someone/p") == "/Users/someone/p", "With no host home known the label shows the full path.");
            Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome = home;
            Require(Tereditor.Plugins.UI.Kit.PathLine.Label("/Users/someone/p") == "~/p" && Tereditor.Plugins.UI.Kit.ScopedSetting.AbbreviateHomePath("/Users/other/p") == "/Users/other/p", "The one-line label must show the host's home as ~.");
        }
        finally { Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome = before; }
    }

    /// <summary>The path line prints the whole path and trims whole middle segments to its width, keeping the last segment and the full path as tooltip.</summary>
    private static void PathLineTrims()
    {
        const string path = "/Users/someone/Projects/a-rather-long-organization-name/nested/deeper/still-deeper/the-project";
        var previousHome = Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome;
        Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome = "/Users/someone";
        var line = new Tereditor.Plugins.UI.Kit.PathLine { Path = path, Width = 220 };
        var window = new Window { Width = 300, Height = 60, Content = line };
        window.Show();
        try
        {
            window.UpdateLayout();
            var text = line.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "PathLineText");
            var shown = text.TextLayout.TextLines.Single();
            var printed = string.Concat(shown.TextRuns.Select(run => run.Text.ToString()));
            Require(text.Text == "~/Projects/a-rather-long-organization-name/nested/deeper/still-deeper/the-project" && shown.HasCollapsed && line.Bounds.Width <= 220 && printed.Contains('…') && printed.EndsWith("/the-project", StringComparison.Ordinal),
                $"A path wider than its line must lose middle segments and keep its end, but it printed '{printed}'.");
            Require(ToolTip.GetTip(line) as string == path, "The path line's tooltip is not the full path.");
            HomeAbbreviation();
            Console.WriteLine("PASS the path line trims a long path's middle segments to its width and keeps the full path as tooltip");
        }
        finally { window.Close(); Tereditor.Plugins.UI.Kit.ScopedSetting.HostHome = previousHome; }
    }

    /// <summary>Rows are dense and aligned: every detail line starts at the name's left edge, Hide shares the suggested-by line, a plain suggested row fits its height budget, and the path line is the shared control.</summary>
    private static void Dense(string fixture)
    {
        var root = Path.Combine(fixture, "language-dense"); Directory.CreateDirectory(Path.Combine(root, "scripts"));
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        File.WriteAllText(Path.Combine(root, "scripts", "window-probe.m"), "int main(void) { return 0; }");
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 480, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            Require(pane.FindControl<Tereditor.Plugins.UI.Kit.PathLine>("Workspace") is { Path: var path } && path == root, "The pane's path line is not the shared PathLine showing the workspace.");
            PathLineTrims();
            var servers = pane.FindControl<ListBox>("Servers")!;
            E2E.E2eWorkspace.Until(() => servers.Items.Any(item => item?.ToString() == "C / C++ (clangd)"), "The dense-layout fixture did not list clangd.");
            window.UpdateLayout();
            var index = Enumerable.Range(0, servers.ItemCount).First(i => servers.Items[i]?.ToString() == "C / C++ (clangd)");
            var row = (ListBoxItem)servers.ContainerFromIndex(index)!;
            double Left(Control part) => part.TranslatePoint(default, window)!.Value.X;
            double Top(Control part) => part.TranslatePoint(default, window)!.Value.Y;
            T Named<T>(string name) where T : Control => row.GetVisualDescendants().OfType<T>().First(control => control.Name == name && control.IsEffectivelyVisible);
            var name = Named<TextBlock>("ServerTitle");
            var source = Named<Button>("ServerSourceAction").GetVisualDescendants().OfType<TextBlock>().First();
            var hide = Named<Button>("ServerHideAction");
            Require(Math.Abs(Left(source) - Left(name)) < 0.5, $"The suggested-by line starts at {Left(source)} but the name at {Left(name)}.");
            Require(Math.Abs(Top(hide) + hide.Bounds.Height / 2 - (Top(source) + source.Bounds.Height / 2)) < 2, "Hide is not on the suggested-by line.");
            Require(Left(hide) > Left(source), "Hide is not after the suggested-by text.");
            Require(row.Bounds.Height <= PlainSuggestedRowBudget, $"A plain suggested row is {row.Bounds.Height} px tall, over {PlainSuggestedRowBudget}.");
            Console.WriteLine("PASS Language rows align their detail lines with the name, put Hide on the suggested-by line and stay within the row height budget");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    private static void Rows(string fixture)
    {
        var root = Path.Combine(fixture, "language-narrow"); Directory.CreateDirectory(Path.Combine(root, "scripts"));
        var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
        File.WriteAllText(Path.Combine(root, "scripts", "window-probe.m"), "int main(void) { return 0; }");
        File.WriteAllText(Path.Combine(root, "Program.cs"), "class Program {}");
        var disabled = Environment.GetEnvironmentVariable("TEREDITOR_LSP_DISABLE"); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
        var state = new HostStateStore(statePath);
        using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
        shared.Start();
        var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared);
        var window = new Window { Width = 480, Height = 900, Content = pane };
        var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
        window.Show();
        try
        {
            var servers = pane.FindControl<ListBox>("Servers")!;
            E2E.E2eWorkspace.Until(() => servers.Items.Any(item => item?.ToString() == "C / C++ (clangd)") && servers.Items.Any(item => item?.ToString() == "C# (Roslyn)"),
                "The narrow-layout fixture did not list clangd and Roslyn.");
            foreach (var width in Widths)
            {
                window.Width = width;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                double? settingsLeft = null, disclosureLeft = null;
                for (var index = 0; index < servers.ItemCount; index++)
                {
                    var row = (ListBoxItem)servers.ContainerFromIndex(index)!;
                    var name = row.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ServerTitle");
                    Require(name.TextLayout.TextLines.Count == 1, $"At {width}px the server name '{name.Text}' wrapped instead of trimming.");
                    var settings = row.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ServerSettingsAction");
                    var disclosure = row.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ServerDisclosure");
                    var icon = row.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "ServerLanguageIcon");
                    var status = row.GetLogicalDescendants().OfType<Control>().First(control => control.Name is "ServerStatusIcon" or "ServerBootSpinner" && control.IsEffectivelyVisible);
                    var nameCenter = CenterY(name, row);
                    foreach (var part in new Control[] { status, icon, settings, disclosure })
                        Require(Math.Abs(CenterY(part, row) - nameCenter) <= 3, $"At {width}px {part.Name} left the header line of '{name.Text}' ({CenterY(part, row):0} vs {nameCenter:0}).");
                    var left = settings.TranslatePoint(default, row)!.Value.X;
                    var actionLeft = disclosure.TranslatePoint(default, row)!.Value.X;
                    settingsLeft ??= left;
                    disclosureLeft ??= actionLeft;
                    Require(Math.Abs(left - settingsLeft.Value) <= 0.5 && Math.Abs(actionLeft - disclosureLeft.Value) <= 0.5,
                        $"At {width}px the action columns of '{name.Text}' did not align with the first row (settings at {left:0} vs {settingsLeft:0}).");
                    foreach (var text in row.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.TextWrapping != Avalonia.Media.TextWrapping.NoWrap && text.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(text.Text)))
                    {
                        var longest = text.Text!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Max(word => Measure(text, word));
                        // A wrapped text's bounds shrink to its widest line, so the width it was given is the one it was measured in.
                        var constraint = Avalonia.Layout.LayoutInformation.GetPreviousMeasureConstraint(text)?.Width ?? 0;
                        var given = Math.Max(text.Bounds.Width, double.IsFinite(constraint) ? constraint : 0);
                        Require(given + 1 >= Math.Min(longest, row.Bounds.Width * 0.6),
                            $"At {width}px '{text.Text}' was laid out {given:0}px wide, narrower than its longest word ({longest:0}px).");
                    }
                    foreach (var action in new Control[] { row.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ServerSettingsAction"),
                        row.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ServerDisclosure") })
                    {
                        Require(action.IsEffectivelyVisible && action.IsEnabled, $"At {width}px a server row action was hidden.");
                        var center = action.TranslatePoint(new Point(action.Bounds.Width / 2, action.Bounds.Height / 2), row)!.Value;
                        Require(center.X > 0 && center.X < row.Bounds.Width && center.Y > 0 && center.Y < row.Bounds.Height,
                            $"At {width}px a server row action {action.Name} was outside its row (center {center}, row {row.Bounds.Size}, grid row {Grid.GetRow((Control)action.GetVisualParent()!)}, surface {row.GetLogicalDescendants().OfType<Border>().First(b => b.Name == "ServerRowSurface").Bounds}).");
                    }
                }
                LanguageChecks.CaptureLsp(window, $"narrow-{width}");
            }
            Console.WriteLine("PASS Code Intelligence rows at 160-480 px keep one aligned header line, trimmed names and reachable actions");
        }
        finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", disabled); }
    }

    private static void Header(string fixture)
    {
        using var app = new E2E.E2eWorkspace(Path.Combine(fixture, "language-narrow-header"), openFiles: false);
        app.Click(app.Find<Button>("RailUnplaced_lsp"));
        E2E.E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "LspPanel" && control.IsEffectivelyVisible));
        var headers = app.Window.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Name?.StartsWith("GroupHeader_", StringComparison.Ordinal) == true && grid.IsEffectivelyVisible &&
            grid.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "PaneTitle")).ToArray();
        Require(headers.Length > 0, "No pane header was found.");
        foreach (var header in headers)
        {
            var frame = (Control)header.Parent!;
            foreach (var width in Widths)
            {
                frame.Width = width;
                app.Window.UpdateLayout();
                var title = header.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "PaneTitle");
                var actions = (Control)header.Children[1];
                var titleRight = title.TranslatePoint(new Point(title.Bounds.Width, 0), header)!.Value.X;
                var actionsLeft = actions.TranslatePoint(default, header)!.Value.X;
                Require(titleRight <= actionsLeft + 0.5, $"At {width}px the pane title '{title.Text}' ran under its buttons ({titleRight:0} > {actionsLeft:0}).");
            }
            frame.Width = double.NaN;
        }
        Console.WriteLine("PASS pane headers trim titles before their buttons at 160-480 px");
    }

    private static double CenterY(Control control, Visual row) => control.TranslatePoint(new Point(0, control.Bounds.Height / 2), row)!.Value.Y;

    private static double Measure(TextBlock source, string text)
    {
        var probe = new TextBlock { Text = text, FontSize = source.FontSize, FontFamily = source.FontFamily, FontWeight = source.FontWeight };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }
}