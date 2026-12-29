using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// No agent pane keeps a column for its refresh button: on every tab of every pane, at narrow, normal and wide widths, each row ends at the
/// pane's edge or at the inset of 8, and the button sits in one row, over no text. Renders each tab light and dark under the checks'
/// artifacts (<c>agent-refresh/</c>).
/// </summary>
internal static class RefreshLayoutChecks
{
    private const double Inset = 8;
    private static readonly double[] Widths = [260, 340, 600];

    private static readonly (AgentPaneTab Tab, string Name)[] Tabs =
        [(AgentPaneTab.Context, "context"), (AgentPaneTab.Settings, "settings"), (AgentPaneTab.Capabilities, "capabilities"), (AgentPaneTab.Account, "account")];

    internal static void Run()
    {
        FractionalHeading();
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var width in Widths) Panes(width, theme);
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent refresh layout: " + message);
    }

    // A font's line can be a fraction under the height layout gives its heading. The row below starts after the height, so the limit that
    // keeps the button out of that row counts from there. The line height is set here, so this holds whatever font the machine has.
    private static void FractionalHeading()
    {
        var heading = new TextBlock { Text = "ACCOUNT", FontSize = 10, LineHeight = 12.6 };
        var slot = new RefreshSlot(heading);
        var next = new Border { Height = 24 };
        var button = new RefreshButton();
        var host = new RefreshHost(new StackPanel { Spacing = 4, Children = { new Border { Height = 36 }, slot, next } });
        host.Take(button);
        using var shown = new Shown(host, 260);
        var line = heading.TextLayout.TextLines[0].Height;
        Require(line < slot.Bounds.Height && slot.Bounds.Height < 24, $"a heading {line} high by its text is {slot.Bounds.Height} high in layout");
        var at = button.Bounds;
        Require(at.Bottom == next.Bounds.Top && Math.Abs(at.Center.Y - (slot.Bounds.Top + line / 2)) <= 2,
            $"the button at {at} ends where the row at {next.Bounds} starts, level with the line {line} high at {slot.Bounds}");
    }

    private static void Panes(double width, string theme)
    {
        var claude = Claude(new ClaudeAccount(true, [new("five_hour", "Session", 30, ClaudeUsageSeverity.Normal), new("seven_day", "Weekly, all models", 81, ClaudeUsageSeverity.Warning)])
        { Email = "someone.with.a.long.address@example.com", Subscription = "max", Version = "2.1.0", ProviderInternal = true, Provider = "Claude's own sign-in", UsageFetchedAt = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("O") });
        Tabbed("claude", claude, tab => ((ClaudeConfigPanel)claude).ShowTab(tab), width, theme, button: true);
        var codex = AgentConsistencyChecks.Codex();
        Tabbed("codex", codex, tab => CodexPanel.ShowTab(codex, tab), width, theme, button: true);
        var pi = AgentConsistencyChecks.Pi();
        Tabbed("pi", pi, pi.ShowTab, width, theme, button: true);
        var omp = AgentConsistencyChecks.Omp();
        Tabbed("omp", omp, omp.ShowTab, width, theme, button: true);
        var requests = new List<string>();
        var acp = AcpChildrenChecks.Pane(AcpChildrenChecks.UiContext(requests, new Dictionary<string, Func<object>>()), AcpChildrenChecks.Listed(child: false), "plain", AgentPaneTab.Context);
        // Without a usage, the Account tab's button is at the Account heading and checks the sign-in again.
        Tabbed("acp", acp, acp.ShowTab, width, theme, button: false, account: true);

        // An ACP agent with a usage has Claude Code's button at that heading, on the Account tab only.
        var usage = new AcpChildUsage { Windows = [new("Session (5 hr)") { PercentUsed = 30, ResetsAt = DateTimeOffset.UtcNow.AddHours(3) }], FetchedAt = DateTimeOffset.UtcNow };
        var antigravity = AcpChildrenChecks.Pane(AcpChildrenChecks.UiContext([], new Dictionary<string, Func<object>>
        {
            [AcpContract.Child.Name] = () => new AcpChildInfo("Google Antigravity", new("q")) { HasUsage = true, Usage = usage },
            [AcpContract.ChildUsage.Name] = () => new AcpChildUsageInfo(usage),
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo(AcpChildrenChecks.Agy.Id, [], "", [])
        }), AcpChildrenChecks.Listed(), AcpChildrenChecks.Agy.Id, AgentPaneTab.Account);
        using (var shown = new Shown(antigravity, width))
        {
            shown.Settle(() => antigravity.GetVisualDescendants().OfType<RefreshButton>().Any(item => item.Work is null));
            Check(shown, antigravity, $"acp usage at {width}", button: true);
            shown.Capture($"acp-usage-{theme}-{width}");
        }

        // The other states of the Account tab: no usage, another plugin's account, and a source's problem.
        foreach (var (name, account) in new (string, ClaudeAccount)[]
        {
            ("claude-key", new ClaudeAccount(true, []) { Version = "2.1.0", Provider = "A gateway with a key" }),
            ("claude-governed", new ClaudeAccount(true, []) { Governed = new("Some source", "someone@example.com", "team", 12, 20, 0, null, null) }),
            ("claude-problem", new ClaudeAccount(true, []) { Governed = new("Some source", null, null, null, null, 0, null, "Sign in to the source again, then start a new session.") })
        })
        {
            var pane = (ClaudeConfigPanel)Claude(account);
            using var shown = new Shown(pane, width);
            pane.ShowTab(AgentPaneTab.Account);
            shown.Settle(() => pane.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name is "ClaudeAccountProvider" or "ClaudeGovernedProblem" || text.Text == "ACCOUNT" || text.Text == "SOME SOURCE ACCOUNT"));
            Check(shown, pane, $"{name} at {width}", button: true);
            shown.Capture($"{name}-{theme}-{width}");
        }
    }

    private static Control Claude(ClaudeAccount account)
    {
        var fixture = new AgentContextChecks.Fixture();
        static ClaudeConfigOrigin Origin(string file) => new(ClaudeConfigScope.Project, "/work/app/.claude/" + file);
        fixture.Answers[typeof(ClaudeConfigSnapshot)] = new ClaudeConfigSnapshot("ws", "/work/app", [],
            [new("model", JsonSerializer.SerializeToElement("opus"), Origin("settings.json"), []), new("env.A_LONG_VARIABLE_NAME", JsonSerializer.SerializeToElement("a long value that wraps in a narrow pane"), Origin("settings.json"), [])],
            [new(ClaudeCapabilityKind.Mcp, "files", Origin("../.mcp.json"), true), new(ClaudeCapabilityKind.Hook, "PreToolUse", Origin("settings.json"), true)], [], [], []);
        fixture.Answers[typeof(ClaudeContextUsage)] = new ClaudeContextUsage(false)
        {
            Breakdown = new("claude-opus", 24_000, 200_000, [new("System prompt", 4_000, 2), new("Free space", 176_000, 88)]) { MemoryFiles = [new("/work/app/CLAUDE.md", "Project", 1_200)] },
            MeasuredAt = DateTimeOffset.UtcNow.ToString("O")
        };
        fixture.Answers[typeof(McpListResult)] = new McpListResult([]);
        fixture.Answers[typeof(ClaudeNestedRules)] = new ClaudeNestedRules("/work/app", [], []);
        fixture.Answers[typeof(IReadOnlyList<ClaudeMcpStates>)] = Array.Empty<ClaudeMcpStates>();
        fixture.Answers[typeof(ClaudeAccount)] = account;
        fixture.Answers[typeof(ListedTools)] = new ListedTools([new("Workspaces", [new("set_title", "Titles a terminal.")])]);
        var context = fixture.Context();
        return new ClaudeConfigPanel(context, new ClaudeGlyph(context), "ws");
    }

    private static void Tabbed(string name, Control pane, Action<AgentPaneTab> show, double width, string theme, bool button, bool? account = null)
    {
        using var shown = new Shown(pane, width);
        foreach (var (tab, tabName) in Tabs)
        {
            show(tab);
            shown.Settle();
            Check(shown, pane, $"{name} {tabName} at {width}", tab == AgentPaneTab.Account ? account ?? button : button);
            shown.Capture($"{name}-{tabName}-{theme}-{width}");
        }
    }

    private static void Check(Shown shown, Control pane, string where, bool button)
    {
        Rect Box(Visual visual) => new(visual.TranslatePoint(default, pane)!.Value, visual.Bounds.Size);
        var rows = new List<Control>();
        Rows(pane, rows);
        Require(rows.Count > 0, $"{where}: rows are shown");
        foreach (var row in rows)
        {
            var gap = pane.Bounds.Width - Box(row).Right;
            Require(gap > -0.5 && gap < Inset + 0.5, $"{where}: {Describe(row)} ends {gap} short of the pane's edge");
        }
        var buttons = pane.GetVisualDescendants().OfType<RefreshButton>().Where(item => item.IsEffectivelyVisible).ToArray();
        Require(buttons.Length == (button ? 1 : 0), $"{where}: {buttons.Length} refresh buttons");
        if (!button) return;
        var at = Box(buttons[0]);
        // Claude Code's and Codex's title row of Capabilities ends with "+", and the refresh button sits just before it.
        var after = pane.GetVisualDescendants().OfType<Button>().Any(item => item.Name is "ClaudeAdd" or "CodexCapabilityAdd" && item.IsEffectivelyVisible) ? 24 : 0;
        Require(at.Size == new Size(24, 24) && at.Top >= 0 && Math.Abs(pane.Bounds.Width - at.Right - Inset - after) < 0.5, $"{where}: the button ends at the inset, not at {at} of {pane.Bounds.Width}");
        foreach (var other in pane.GetVisualDescendants().OfType<Control>().Where(item => item is TextBlock or TextBox or ProgressBar or Button && item != buttons[0] && item.IsEffectivelyVisible))
        {
            if (other.GetVisualAncestors().Contains(buttons[0])) continue;
            Require(!Box(other).Intersects(at), $"{where}: the button at {at} overlaps {Describe(other)} at {Box(other)}");
        }
        foreach (var slot in pane.GetVisualDescendants().OfType<RefreshSlot>().Where(item => item.IsEffectivelyVisible && item.Children.Count > 0))
        {
            var heading = slot.Children[0];
            Require(slot.Bounds.Height == Math.Max(slot.MinHeight, heading.DesiredSize.Height), $"{where}: the row is as high as {Describe(heading)} alone, not {slot.Bounds.Height}");
            var line = heading is TextBlock text ? text.TextLayout.TextLines[0].Height : heading.Bounds.Height;
            Require(Math.Abs(at.Center.Y - (Box(heading).Top + line / 2)) <= 2, $"{where}: the button at {at} is level with {Describe(heading)} at {Box(heading)}");
        }
    }

    private static string Describe(Control control) =>
        $"{control.GetType().Name} {control.Name} {(control as TextBlock)?.Text ?? control.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text}";

    // The rows of a tab: what the vertical stacks and top-docked columns under the pane lay out across their width.
    private static void Rows(Control control, List<Control> rows)
    {
        if (!control.IsVisible || control is RefreshButton) return;
        var column = control is StackPanel { Orientation: Orientation.Vertical }
            || control is DockPanel dock && dock.Children.Count > 0 && dock.Children.SkipLast(1).All(child => DockPanel.GetDock(child) == Dock.Top);
        if (column)
        {
            foreach (var child in ((Panel)control).Children)
            {
                if (!child.IsVisible || child.Bounds.Height == 0) continue;
                if (child.HorizontalAlignment == HorizontalAlignment.Stretch) rows.Add(child);
                Rows(child, rows);
            }
            return;
        }
        // Wrappers pass the width on; anything else is one row, whose own parts are not rows.
        if (control is RefreshSlot or Grid or DockPanel or WrapPanel or Button or TextBox) return;
        foreach (var child in control.GetVisualChildren().OfType<Control>()) Rows(child, rows);
    }

    private sealed class Shown : IDisposable
    {
        private readonly Window window;

        internal Shown(Control content, double width)
        {
            window = new Window { Width = width, Height = 720, Content = content, FontFamily = Ui.InterfaceFont };
            window.Show();
            Settle();
        }

        internal void Settle(Func<bool>? ready = null)
        {
            // Reads answer on the thread pool and post back; two quiet passes in a row follow the last of them.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            for (var pass = 0; pass < 20 || ready?.Invoke() == false; pass++)
            {
                Require(DateTime.UtcNow < deadline, "the pane draws its tab");
                using var stop = new CancellationTokenSource(5);
                Dispatcher.UIThread.MainLoop(stop.Token);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.UpdateLayout();
            }
        }

        internal void Capture(string name)
        {
            window.MouseMove(new(1, window.Height - 1), RawInputModifiers.None);
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(CheckRoot.Artifact("agent-refresh", name + ".png"), PngBitmapEncoderOptions.Default);
        }

        public void Dispose()
        {
            window.Close();
            window.Content = null;
        }
    }
}