using System.Reflection;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;

namespace Tereditor.Checks;

/// <summary>
/// The agent panes' refresh button: it turns while the pane's reads run, stops when they succeed, fail or are canceled, takes no
/// second press meanwhile, and nothing else in the pane moves. The host's answers are held until the check gives them.
/// </summary>
internal static class RefreshButtonChecks
{
    internal static void Run()
    {
        Button();
        Claude();
        ClaudeAccountTab();
        Codex();
        Pi();
        Omp();
        RefreshLayoutChecks.Run();
        Console.WriteLine("PASS agent refresh button");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // The button alone: the icon turns about its center, a press is ignored while busy and a short run still ends on a whole turn.
    private static void Button()
    {
        var button = new RefreshButton { Tip = "Re-read it" };
        var pressed = 0;
        button.Click += (_, _) => pressed++;
        using var shown = new Shown(new StackPanel { Children = { button } }, 100);
        var icon = (Border)button.Content!;
        var box = new Rect(icon.TranslatePoint(default, button)!.Value, icon.Bounds.Size);
        Require(box.Center == new Rect(button.Bounds.Size).Center && box.Size == new Size(16, 16), $"The icon is whole and centered in the button, so it turns without wobble ({box} in {button.Bounds.Size}).");
        Require(!button.Turning && !Animated(icon), "An idle button animates nothing.");
        shown.Press(button);
        Require(pressed == 1, "An idle button takes a press.");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        button.Work = "Measuring";
        Require(button.Turning && Equals(ToolTip.GetTip(button), "Measuring") && AutomationProperties.GetName(button) == "Measuring", "A busy button turns and names the work.");
        shown.Press(button);
        button.Focus();
        shown.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        shown.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Require(pressed == 1, "A busy button ignores a press by pointer or key.");
        shown.Until(() => Animated(icon), "The icon rotates while busy.");
        button.Work = null;
        Require(button.Turning && Equals(ToolTip.GetTip(button), "Re-read it") && AutomationProperties.GetName(button) == "Re-read it",
            "A short run leaves the icon to finish its turn, and the button is idle at once.");
        shown.Until(() => !button.Turning, "The icon stops after its turn.");
        Require(clock.ElapsedMilliseconds >= 900, $"A short run shows a whole turn ({clock.ElapsedMilliseconds} ms).");
        Require(!Animated(icon), "A stopped icon is upright.");
        shown.Press(button);
        Require(pressed == 2, "The button takes presses again.");
    }

    private static bool Animated(Visual icon) => icon.RenderTransform is { } transform && !transform.Value.IsIdentity;

    private static readonly ClaudeContextBreakdown Breakdown = new("claude-opus", 24_000, 200_000, [new("System prompt", 4_000, 2), new("Free space", 176_000, 88)])
    {
        MemoryFiles = [new("/work/CLAUDE.md", "Project", 1_200)]
    };

    // A reading taken now, so the pane's hourly refresh is not due.
    private static ClaudeContextUsage Measured(bool running = false, string? error = null) =>
        new(running) { Breakdown = Breakdown, Error = error, MeasuredAt = DateTimeOffset.UtcNow.ToString("O") };

    private static ClaudeConfigSnapshot Config() => new("w", "/work", [], [], [], [], [], []);

    // The pane sends each read from the thread pool, so one can arrive after another. An answer given before its request is lost.
    private static void Asked(Shown shown, Host host, params PluginMethodSpec[] methods) =>
        shown.Until(() => methods.All(method => host.Pending(method) > 0), "The pane asks for " + string.Join(", ", methods.Select(method => method.Name)) + ".");

    private static void AnswerClaude(Shown shown, Host host, ClaudeContextUsage usage)
    {
        Asked(shown, host, ClaudeCodeContract.ContextUsageGet, ClaudeCodeContract.ConfigGet, ClaudeCodeContract.NestedRules);
        host.Answer(ClaudeCodeContract.ContextUsageGet, usage);
        host.Answer(ClaudeCodeContract.ConfigGet, Config());
        host.Answer(ClaudeCodeContract.McpList, new McpListResult([]));
        host.Answer(ClaudeCodeContract.NestedRules, new ClaudeNestedRules("/work", [], []));
    }

    private static void Claude()
    {
        var host = new Host();
        var panel = new ClaudeConfigPanel(host.Context, new ClaudeGlyph(host.Context), "w");
        using var shown = new Shown(panel, 360);
        var button = Find<RefreshButton>(panel, "ClaudeConfigRefresh");
        var status = () => Find<DockPanel>(panel, "ClaudeContextStatus");
        var measured = Measured();
        var measuring = Measured(running: true);

        Asked(shown, host, ClaudeCodeContract.ContextUsageGet, ClaudeCodeContract.ConfigGet);
        Require(button.Turning && button.Work == "Measuring", "The first measurement turns the icon.");
        Require(Equals(host.Scope(ClaudeCodeContract.ContextUsage), new StatusSnapshotParams("w")) && ClaudeCodeContract.ContextUsage.Snapshot == ClaudeCodeContract.ContextUsageSnapshot.Name,
            "The usage channel is a keyed state channel, so a run that ends while the pane subscribes is read again, not lost.");
        host.Answer(ClaudeCodeContract.ConfigGet, Config());
        host.Answer(ClaudeCodeContract.ContextUsageGet, new ClaudeContextUsage(true));
        shown.Until(() => Texts(panel).Contains("Measuring with claude /context…"), "A first measurement with nothing to show says so.");
        Require(button.Turning, "The icon turns beside that text.");
        host.Publish(ClaudeCodeContract.ContextUsage, new ContextUsageChanged("w"));
        shown.Until(() => host.Pending(ClaudeCodeContract.ContextUsageGet) == 1, "The host's news makes the pane read again.");
        // The news reads only the context. The first read's configuration was answered above and its nested rules are still held.
        Asked(shown, host, ClaudeCodeContract.ContextUsageGet, ClaudeCodeContract.NestedRules, ClaudeCodeContract.McpList);
        host.Answer(ClaudeCodeContract.ContextUsageGet, measured);
        host.Answer(ClaudeCodeContract.NestedRules, new ClaudeNestedRules("/work", [], []));
        host.Answer(ClaudeCodeContract.McpList, new McpListResult([]));
        shown.Until(() => button.Work is null && !button.Turning, "Success stops the icon.");
        Require(!status().IsVisible, "A finished measurement has no line.");
        var idle = shown.Layout(panel, button);
        shown.Capture("claude-idle");

        shown.Press(button);
        Require(button.Turning && button.Work == "Measuring", "A press measures again and turns the icon.");
        shown.Until(() => host.Pending(ClaudeCodeContract.ContextUsageGet) == 1, "A press asks the host.");
        var asked = host.Asked(ClaudeCodeContract.ContextUsageGet);
        var configs = host.Asked(ClaudeCodeContract.ConfigGet);
        shown.Press(button);
        Require(host.Asked(ClaudeCodeContract.ContextUsageGet) == asked && host.Asked(ClaudeCodeContract.ConfigGet) == configs, "A second press starts nothing.");
        // The request returns at once while the host measures on.
        AnswerClaude(shown, host, measuring);
        shown.Run(1200);
        Require(button.Turning && button.Work == "Measuring", "The icon turns for as long as the host measures, past the first turn.");
        Require(!status().IsVisible && !Texts(panel).Any(text => text.StartsWith("Measuring", StringComparison.Ordinal)), "No text line repeats what the icon shows.");
        Require(shown.Layout(panel, button) == idle, "Nothing moves while measuring.");
        shown.Capture("claude-busy");

        host.Publish(ClaudeCodeContract.ContextUsage, new ContextUsageChanged("w"));
        shown.Until(() => host.Pending(ClaudeCodeContract.ContextUsageGet) == 1, "The end of the run is read.");
        host.Answer(ClaudeCodeContract.ContextUsageGet, Measured(error: "no report"));
        shown.Until(() => !button.Turning && button.Work is null, "A failed measurement stops the icon.");
        var retry = Find<Button>(panel, "ClaudeContextRetry");
        Require(status().IsVisible && retry.IsVisible && retry.IsEnabled, "A failure says so, with Retry.");
        var failed = shown.Layout(panel, button);

        shown.Press(retry);
        shown.Until(() => host.Pending(ClaudeCodeContract.ContextUsageGet) == 1, "Retry asks the host.");
        Require(button.Turning && button.Work == "Measuring", "Retry turns the icon.");
        host.Answer(ClaudeCodeContract.ContextUsageGet, Measured(running: true, error: "no report"));
        // A pressed button shrinks for a moment, and its label with it: the places are compared once Retry is back at full size.
        shown.Until(() => !retry.IsEnabled && !retry.GetVisualDescendants().Any(Animated), "Retry cannot start a second run.");
        var again = shown.Layout(panel, button);
        Require(retry.IsVisible && again == failed, $"The failure stays in place while measuring again. Retry shown: {retry.IsVisible}.\nBefore:\n{failed}\nAfter:\n{again}");
        host.Publish(ClaudeCodeContract.ContextUsage, new ContextUsageChanged("w"));
        shown.Until(() => host.Pending(ClaudeCodeContract.ContextUsageGet) == 1, "The end of the retry is read.");
        host.Cancel(ClaudeCodeContract.ContextUsageGet);
        shown.Until(() => !button.Turning && button.Work is null, "A canceled read stops the icon.");

        // A canceled configuration read stops it too.
        shown.Press(button);
        Asked(shown, host, ClaudeCodeContract.ContextUsageGet, ClaudeCodeContract.ConfigGet, ClaudeCodeContract.NestedRules);
        host.Answer(ClaudeCodeContract.ContextUsageGet, measured);
        host.Cancel(ClaudeCodeContract.ConfigGet);
        host.Cancel(ClaudeCodeContract.NestedRules);
        shown.Until(() => !button.Turning && button.Work is null, "Canceled reads stop the icon.");
    }

    private static void ClaudeAccountTab()
    {
        var host = new Host();
        var panel = new ClaudeConfigPanel(host.Context, new ClaudeGlyph(host.Context), "w");
        using var shown = new Shown(panel, 360);
        var button = Find<RefreshButton>(panel, "ClaudeConfigRefresh");
        var account = new ClaudeAccount(true, [new("five_hour", "Session", 30, ClaudeUsageSeverity.Normal)]) { ProviderInternal = true, UsageFetchedAt = "2026-01-01T00:00:00Z" };
        AnswerClaude(shown, host, Measured());
        shown.Until(() => !button.Turning, "The pane is idle once read.");
        panel.ShowTab(AgentPaneTab.Account);
        shown.Until(() => host.Pending(ClaudeCodeContract.Account) == 1, "The Account tab reads the account.");
        Require(button.Turning && button.Work == "Refreshing", "The first account read turns the icon.");
        host.Answer(ClaudeCodeContract.Account, account);
        shown.Until(() => !button.Turning, "The account read stops it.");
        var idle = shown.Layout(panel, button);
        var host0 = button.Parent;
        // A failure comes last: the tab then shows its error in place of the reading.
        foreach (var end in new[] { "success", "cancel", "failure" })
        {
            shown.Press(button);
            shown.Until(() => host.Pending(ClaudeCodeContract.Account) == 1, "A press reads the account again.");
            button.Focus(NavigationMethod.Tab);
            // On the Account tab a press reads the configuration and the account, and no context.
            Asked(shown, host, ClaudeCodeContract.ConfigGet, ClaudeCodeContract.NestedRules);
            host.Answer(ClaudeCodeContract.ConfigGet, Config());
            host.Answer(ClaudeCodeContract.NestedRules, new ClaudeNestedRules("/work", [], []));
            shown.Run(100);
            Require(button.Turning && button.Work == "Refreshing", "The icon turns while the account is read.");
            Require(Texts(panel).Any(text => text.StartsWith("Claude Code read this ", StringComparison.Ordinal)) && !Texts(panel).Any(text => text.StartsWith("Asking", StringComparison.Ordinal)),
                "The shown reading and its age stay while the account is read.");
            Require(shown.Layout(panel, button) == idle, "Nothing moves on the Account tab.");
            if (end == "success") host.Answer(ClaudeCodeContract.Account, account);
            else if (end == "failure") host.Fail(ClaudeCodeContract.Account);
            else host.Cancel(ClaudeCodeContract.Account);
            shown.Run(100);
            Require(button.Parent == host0 && button.IsFocused && Equals(ToolTip.GetTip(button), "Refresh usage and context (also runs hourly)") == (button.Work is null),
                "A new reading builds the rows again and leaves the button, its focus and its tooltip.");
            shown.Until(() => !button.Turning && button.Work is null, "The icon stops after a " + end + ".");
        }
    }

    private static void Codex()
    {
        var host = new Host();
        var panel = CodexPanel.Create(host.Context, "w");
        using var shown = new Shown(panel, 360);
        var button = Find<RefreshButton>(panel, "CodexConfigRefresh");
        var config = new CodexConfigSnapshot("/work", "/home/.codex", [], [], [], [new(CodexInstructionsScope.Project, "/work/AGENTS.md", 100) { RelativePath = "AGENTS.md" }], true, false, false);
        shown.Until(() => host.Pending(CodexContract.ConfigGet) > 0, "The pane reads when shown.");
        Require(button.Turning, "The first read turns the icon.");
        host.Answer(CodexContract.ConfigGet, config);
        shown.Until(() => !button.Turning, "The read stops it.");
        var idle = shown.Layout(panel, button);
        shown.Capture("codex-idle");
        foreach (var end in new[] { "success", "cancel", "failure" })
        {
            shown.Press(button);
            shown.Until(() => host.Pending(CodexContract.ConfigGet) == 1, "A press reads again.");
            var asked = host.Asked(CodexContract.ConfigGet);
            shown.Press(button);
            shown.Run(100);
            Require(host.Asked(CodexContract.ConfigGet) == asked && button.Turning && button.Work == "Refreshing", "A second press starts nothing.");
            Require(shown.Layout(panel, button) == idle, "Nothing moves while reading.");
            if (end == "success") { shown.Capture("codex-busy"); host.Answer(CodexContract.ConfigGet, config); }
            else if (end == "failure") host.Fail(CodexContract.ConfigGet);
            else host.Cancel(CodexContract.ConfigGet);
            shown.Until(() => !button.Turning && button.Work is null, "The icon stops after a " + end + ".");
            if (end == "cancel") Require(!Texts(panel).Any(text => text.Contains("canceled", StringComparison.OrdinalIgnoreCase)), "A canceled read shows no error.");
            idle = shown.Layout(panel, button);
        }

        CodexPanel.ShowTab(panel, AgentPaneTab.Account);
        shown.Until(() => host.Pending(CodexContract.Account) == 1, "The Account tab reads the account.");
        Require(button.Turning, "The account read turns the icon.");
        var account = new CodexAccount(true, false, []) { Email = "someone@example.com", AuthMethod = "chatgpt" };
        host.Answer(CodexContract.Account, account);
        shown.Until(() => !button.Turning, "The account read stops it.");
        idle = shown.Layout(panel, button);
        foreach (var end in new[] { "success", "cancel", "failure" })
        {
            shown.Press(button);
            shown.Until(() => host.Pending(CodexContract.Account) == 1, "A press reads the account again.");
            shown.Run(100);
            Require(button.Turning && Texts(panel).Contains("someone@example.com") && shown.Layout(panel, button) == idle, "The shown account stays while it is read again.");
            if (end == "success") host.Answer(CodexContract.Account, account);
            else if (end == "failure") host.Fail(CodexContract.Account);
            else host.Cancel(CodexContract.Account);
            shown.Until(() => !button.Turning && button.Work is null, "The icon stops after a " + end + ".");
            if (end == "cancel") Require(shown.Layout(panel, button) == idle, "A canceled read leaves the account as it was.");
        }
    }

    private static void Pi()
    {
        var host = new Host();
        var panel = new PiConfigPanel(host.Context, "w");
        using var shown = new Shown(panel, 360);
        var button = Find<RefreshButton>(panel, "PiRefresh");
        var config = new PiConfigSnapshot("/work", "/agent", "trusted", "/agent/trust.json", [], [], [], false);
        void Answer()
        {
            host.Answer(PiContract.Config, config);
            shown.Until(() => host.Pending(PiContract.Status) == 1, "The version is asked next.");
            host.Answer(PiContract.Status, new PiStatus(true, "pi"));
        }
        shown.Until(() => host.Pending(PiContract.Config) == 1, "The pane reads when shown.");
        Require(button.Turning && button.Work == "Refreshing", "The first read turns the icon.");
        Answer();
        shown.Until(() => !button.Turning, "The read stops it.");
        var idle = shown.Layout(panel, button);
        shown.Capture("pi-idle");
        foreach (var end in new[] { "success", "cancel", "failure" })
        {
            shown.Press(button);
            shown.Until(() => host.Pending(PiContract.Config) == 1, "A press reads again.");
            var asked = host.Asked(PiContract.Config);
            shown.Press(button);
            shown.Run(100);
            Require(host.Asked(PiContract.Config) == asked && button.Turning, "A second press starts nothing.");
            Require(shown.Layout(panel, button) == idle, "Nothing moves while reading.");
            if (end == "success") { shown.Capture("pi-busy"); Answer(); }
            else if (end == "failure") { host.Fail(PiContract.Config); shown.Until(() => host.Pending(PiContract.Status) == 1, "The version is asked next."); host.Fail(PiContract.Status); }
            else host.Cancel(PiContract.Config);
            shown.Until(() => !button.Turning && button.Work is null, "The icon stops after a " + end + ".");
        }
    }

    private static void Omp()
    {
        var host = new Host();
        var panel = new OmpPanel(host.Context, "w");
        using var shown = new Shown(panel, 360);
        var button = Find<RefreshButton>(panel, "OmpRefresh");
        var status = new OmpStatus(true, "omp");
        var context = new OmpContextSnapshot("/work", "/home/.omp", [], []);
        var extensions = new OmpExtensionsSnapshot("", "/plugins", "/user", "/project", []);
        foreach (var end in new[] { "success", "failure", "cancel" })
        {
            if (end != "success") shown.Press(button);
            shown.Until(() => host.Pending(OmpContract.Status) == 1 && host.Pending(OmpContract.Extensions) == 1, "The pane reads.");
            Require(button.Turning && button.Work == "Refreshing", "The reads turn the icon.");
            host.Answer(OmpContract.Status, status);
            shown.Until(() => host.Pending(OmpContract.Context) == 1, "The context is asked next.");
            host.Answer(OmpContract.Context, context);
            shown.Run(100);
            Require(button.Work == "Refreshing", "The icon turns until every read ended.");
            if (end == "success") host.Answer(OmpContract.Extensions, extensions);
            else if (end == "failure") host.Fail(OmpContract.Extensions);
            else host.Cancel(OmpContract.Extensions);
            shown.Until(() => !button.Turning && button.Work is null, "The icon stops after a " + end + ".");
        }
    }

    private static T Find<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static string[] Texts(Control root) => [.. root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "")];

    private sealed class Shown : IDisposable
    {
        internal Window Window { get; }

        internal Shown(Control content, double width)
        {
            Window = new Window { Width = width, Height = 420, Content = content };
            Window.Show();
            Settle();
        }

        private void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Window.UpdateLayout();
        }

        internal void Until(Func<bool> ready, string message)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                Settle();
                if (ready()) return;
                Require(DateTime.UtcNow < deadline, message);
                // The main loop, unlike RunJobs alone, also fires due timers.
                using var stop = new CancellationTokenSource(10);
                Dispatcher.UIThread.MainLoop(stop.Token);
            }
        }

        internal void Run(int milliseconds)
        {
            var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
            Until(() => DateTime.UtcNow >= end, "Time passes.");
        }

        internal void Press(Control control)
        {
            Settle();
            var at = control.TranslatePoint(new(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(at, MouseButton.Left);
            Window.MouseUp(at, MouseButton.Left);
            // Off the button, so a capture shows it at rest rather than hovered.
            Window.MouseMove(new(1, Window.Height - 1));
            Settle();
        }

        /// <summary>Where every visible text and the button are: equal before and during a read when nothing moved.</summary>
        internal string Layout(Control root, Control button)
        {
            Settle();
            Rect Box(Visual visual) => new(visual.TranslatePoint(default, root)!.Value, visual.Bounds.Size);
            return Box(button) + "\n" + string.Join('\n', root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text + " " + Box(text)));
        }

        internal void Capture(string name)
        {
            Settle();
            using var frame = Window.CaptureRenderedFrame();
            var path = CheckRoot.Artifact("agent-refresh", name + ".png");
            frame?.Save(path, PngBitmapEncoderOptions.Default);
            Console.WriteLine("RENDER " + path);
        }

        public void Dispose() => Window.Close();
    }

    // A stand-in for the app: every request waits until the check answers, fails or cancels it.
    private sealed class Host
    {
        private readonly Dictionary<string, List<Waiting>> waiting = [];
        private readonly Dictionary<string, int> asked = [];
        private readonly Dictionary<string, Delegate> handlers = [];
        private readonly Dictionary<string, object?> scopes = [];

        private sealed record Waiting(Action<object> Answer, Action<Exception> Fail);

        internal IPluginUIContext Context { get; }

        internal Host()
        {
            Context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)Context).Handle = Invoke;
        }

        private object? Invoke(MethodInfo method, object?[]? args)
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.Host):
                    return new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), "w", null, null, new PluginAppSettings("t", false, 80, false, 80, false, []),
                        new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], null);
                case nameof(IPluginUIContext.Settings):
                    return Activator.CreateInstance(method.ReturnType);
                case nameof(IPluginUIContext.Subscribe):
                    handlers[((PluginChannelSpec)args![0]!).Name] = (Delegate)args[1]!;
                    scopes[((PluginChannelSpec)args[0]!).Name] = args[2];
                    return Stream.Null;
                case nameof(IPluginUIContext.RequestAsync):
                    return typeof(Host).GetMethod(nameof(Hold), BindingFlags.Instance | BindingFlags.NonPublic)!
                        .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(this, [((PluginMethodSpec)args![0]!).Name]);
                case nameof(IPluginUIContext.AgentLaunchContributions):
                    return Array.Empty<AgentLaunchContribution>();
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            if (method.ReturnType == typeof(Control)) return new Control();
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        }

        private ValueTask<T> Hold<T>(string name)
        {
            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waiting)
            {
                asked[name] = asked.GetValueOrDefault(name) + 1;
                if (!waiting.TryGetValue(name, out var list)) waiting[name] = list = [];
                list.Add(new(value => source.TrySetResult((T)value), failure =>
                {
                    if (failure is OperationCanceledException) source.TrySetCanceled();
                    else source.TrySetException(failure);
                }));
            }
            return new(source.Task);
        }

        private List<Waiting> Take(PluginMethodSpec method)
        {
            lock (waiting) return waiting.Remove(method.Name, out var list) ? list : [];
        }

        internal int Asked(PluginMethodSpec method) { lock (waiting) return asked.GetValueOrDefault(method.Name); }
        internal int Pending(PluginMethodSpec method) { lock (waiting) return waiting.TryGetValue(method.Name, out var list) ? list.Count : 0; }
        internal void Answer(PluginMethodSpec method, object value) { foreach (var held in Take(method)) held.Answer(value); }
        internal void Fail(PluginMethodSpec method) { foreach (var held in Take(method)) held.Fail(new IOException("The host is gone.")); }
        internal void Cancel(PluginMethodSpec method) { foreach (var held in Take(method)) held.Fail(new OperationCanceledException()); }
        internal object? Scope<T>(PluginChannel<T> channel) => scopes[channel.Name];
        internal void Publish<T>(PluginChannel<T> channel, T payload) => ((Action<T>)handlers[channel.Name])(payload);
    }
}