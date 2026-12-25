using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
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
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Every agent's Context list is the shared <c>AgentContextList</c>: Claude Code, Codex, omp and Pi are built here on stub hosts with
/// the same kind of files, and each must draw its rows, heading and offers with the shared component, open a file from the path link and
/// keep what only it can do (omp's and Codex's offers create their file). With <c>TEREDITOR_CHECKS_KEEP=1</c> each agent's tab is saved
/// beside Claude Code's, light and dark, at a wide and a narrow width, under the checks' artifacts.
/// </summary>
internal static class AgentContextChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent context: " + message);
    }

    private const string Work = "/work/app";
    private const string Home = "/home/dev";

    internal sealed class Fixture
    {
        internal List<string> Opened { get; } = [];
        internal List<string> Asked { get; } = [];
        internal List<Delegate> Subscribed { get; } = [];
        internal Dictionary<Type, object> Answers { get; } = [];
        internal object? Settings(Type type) => type.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(type) : null;

        internal IPluginUIContext Context()
        {
            var editors = DispatchProxy.Create<IPluginEditors, PiChecks.Stub>();
            ((PiChecks.Stub)(object)editors).Handle = (method, args) =>
            {
                if (method.Name == nameof(IPluginEditors.OpenAsync)) Opened.Add((string)args![1]!);
                return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
            };
            var projection = new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), null, null, null,
                new PluginAppSettings("default", false, 100, false, 100, false, []), new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(),
                new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], HostPlatform.Linux);
            var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)context).Handle = (method, args) =>
            {
                switch (method.Name)
                {
                    case "get_Editors": return editors;
                    case nameof(IPluginUIContext.Host): return projection;
                    case nameof(IPluginUIContext.Settings): return Settings(method.ReturnType);
                    case nameof(IPluginUIContext.RequestAsync):
                        lock (Asked) Asked.Add(((PluginMethodSpec)args![0]!).Name);
                        var result = method.ReturnType.GetGenericArguments()[0];
                        return Activator.CreateInstance(method.ReturnType, Answers.TryGetValue(result, out var answer) ? answer : Settings(result));
                }
                if (method.Name == nameof(IPluginUIContext.Subscribe)) Subscribed.Add((Delegate)args![1]!);
                if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
                if (method.ReturnType == typeof(void)) return null;
                if (method.ReturnType.IsValueType) return Activator.CreateInstance(method.ReturnType);
                if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericArguments().Length == 1 && method.ReturnType.IsAssignableFrom(method.ReturnType.GetGenericArguments()[0].MakeArrayType()))
                    return Array.CreateInstance(method.ReturnType.GetGenericArguments()[0], 0);
                return null;
            };
            return context;
        }
    }

    private static void Pump(Func<bool>? ready = null)
    {
        for (var pass = 0; pass < 300 && !(ready?.Invoke() ?? false); pass++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Dispatcher.UIThread.RunJobs();
    }

    private static List<T> Find<T>(Control root, Func<T, bool> where) where T : Control => [.. root.GetLogicalDescendants().OfType<T>().Where(where)];

    private static Control Claude(Fixture fixture)
    {
        static ClaudeConfigOrigin Origin(ClaudeConfigScope scope, string path) => new(scope, path);
        fixture.Answers[typeof(ClaudeConfigSnapshot)] = new ClaudeConfigSnapshot("ws", Work,
            [new(ClaudeContextKind.Instructions, "CLAUDE.md", Work + "/CLAUDE.md", Origin(ClaudeConfigScope.Project, Work + "/CLAUDE.md"), 4200),
             new(ClaudeContextKind.Import, "docs/style.md", Work + "/docs/style.md", Origin(ClaudeConfigScope.Project, Work + "/docs/style.md"), 800) { Depth = 1 },
             new(ClaudeContextKind.Instructions, "CLAUDE.md", Home + "/.claude/CLAUDE.md", Origin(ClaudeConfigScope.User, Home + "/.claude/CLAUDE.md"), 900)],
            [], [], [], [], []);
        fixture.Answers[typeof(ClaudeContextUsage)] = new ClaudeContextUsage(false)
        {
            Breakdown = new ClaudeContextBreakdown("sonnet", 20_000, 200_000, [new("System prompt", 3_000, 1.5)])
            {
                MemoryFiles = [new(Work + "/CLAUDE.md", "Project", 1_050), new(Work + "/docs/style.md", "Project", 200), new(Home + "/.claude/CLAUDE.md", "User", 225)]
            },
            MeasuredAt = DateTimeOffset.UtcNow.ToString("o")
        };
        var context = fixture.Context();
        return new ClaudeConfigPanel(context, new ClaudeGlyph(context), "ws");
    }

    private static Control Omp(Fixture fixture)
    {
        fixture.Answers[typeof(OmpContextSnapshot)] = new OmpContextSnapshot(Work, Home + "/.omp",
            [new("AGENTS.md", Work + "/AGENTS.md", OmpContextScope.Project, "native", 4200, 0),
             new("style.md", Work + "/docs/style.md", OmpContextScope.Project, "native", 800, 1),
             new("AGENTS.md", Home + "/.omp/AGENTS.md", OmpContextScope.User, "native", 900, 0)],
            [new(OmpContextTarget.Rules, "Add .omp/RULES.md", ".omp/RULES.md")]);
        return new OmpPanel(fixture.Context(), "ws");
    }

    private static Control Codex(Fixture fixture)
    {
        fixture.Answers[typeof(CodexConfigSnapshot)] = new CodexConfigSnapshot(Work, Home + "/.codex", [], [], [],
            [new(CodexInstructionsScope.Global, Home + "/.codex/AGENTS.md", 900), new(CodexInstructionsScope.Project, Work + "/AGENTS.md", 4200) { RelativePath = "AGENTS.md" }],
            true, false, false);
        return CodexPanel.Create(fixture.Context(), "ws");
    }

    private static Control Pi(Fixture fixture)
    {
        fixture.Answers[typeof(PiConfigSnapshot)] = new PiConfigSnapshot(Work, Home + "/.pi/agent", "trusted", Home + "/.pi/agent/trust.json",
            [new PiConfigItem(PiConfigKinds.Context, PiScopes.User, "AGENTS.md", Home + "/.pi/agent/AGENTS.md", true, ""),
             new PiConfigItem(PiConfigKinds.Context, PiScopes.Project, "AGENTS.md", Work + "/AGENTS.md", true, "")], [], [], false);
        return new PiConfigPanel(fixture.Context(), "ws");
    }

    internal static void Run()
    {
        var keep = Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1";
        if (!keep) { RunAgents(); return; }
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                RunAgents();
                foreach (var (name, build) in Agents.Where(agent => agent.Name != "claude"))
                    foreach (var (width, size) in new[] { (460.0, "wide"), (300.0, "narrow") })
                        Beside(name, build, theme, width, size);
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }

    private static readonly (string Name, Func<Fixture, Control> Build)[] Agents = [("claude", Claude), ("codex", Codex), ("omp", Omp), ("pi", Pi)];

    // The agent's Context tab on the right of Claude Code's, one window, for a person to compare.
    private static void Beside(string name, Func<Fixture, Control> build, string theme, double width, string size)
    {
        var claude = Claude(new Fixture());
        var other = build(new Fixture());
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*"), Background = Ui.Surface };
        Grid.SetColumn(claude, 0);
        Grid.SetColumn(other, 2);
        grid.Children.Add(claude);
        grid.Children.Add(other);
        var window = new Window { Width = width * 2 + 16, Height = 560, Content = grid, Background = Ui.Surface };
        window.Show();
        try
        {
            Pump(() => other.GetLogicalDescendants().OfType<Control>().Any(item => item.Classes.Contains(AgentContextList.HeadingClass)) &&
                claude.GetLogicalDescendants().OfType<Control>().Any(item => item.Classes.Contains(AgentContextList.HeadingClass)));
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(CheckRoot.Artifact("agent-context", $"claude-beside-{name}-{theme}-{size}.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    private static void RunAgents()
    {
        foreach (var (name, build) in Agents)
        {
            var fixture = new Fixture();
            var panel = build(fixture);
            var window = new Window { Width = 480, Height = 600, Content = panel };
            window.Show();
            try
            {
                Pump(() => panel.GetLogicalDescendants().OfType<Control>().Any(item => item.Classes.Contains(AgentContextList.RowClass)));
                var rows = Find<Control>(panel, item => item.Classes.Contains(AgentContextList.RowClass));
                Require(rows.Count >= 2, $"{name}: the file rows are the shared component's, found {rows.Count}");
                var headings = Find<Control>(panel, item => item.Classes.Contains(AgentContextList.HeadingClass));
                Require(headings.Count == 1 && headings[0].GetLogicalDescendants().OfType<AgentContextLabel>().Count() == 1, $"{name}: one shared heading with the CONTEXT label");
                var first = rows[0];
                Require(first.GetLogicalDescendants().OfType<Border>().Any(border => border.Tag is string && border.Name?.EndsWith("ScopeChip", StringComparison.Ordinal) == true
                    || border.Name?.EndsWith("ContextScope", StringComparison.Ordinal) == true || border.Name?.EndsWith("InstructionsScope", StringComparison.Ordinal) == true),
                    $"{name}: a row carries a scope chip");
                // The path link opens that file; the title does not.
                var link = first.GetLogicalDescendants().OfType<Button>().First();
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(() => fixture.Opened.Count > 0);
                Require(fixture.Opened.Count == 1 && fixture.Opened[0].EndsWith(name == "codex" ? "AGENTS.md" : ".md", StringComparison.Ordinal), $"{name}: the path link opens its file, opened {string.Join(",", fixture.Opened)}");
                var offers = Find<Button>(panel, item => item.Classes.Contains(AgentContextList.OfferClass));
                Require(offers.Count > 0 || name == "pi", $"{name}: offers for missing files are the shared flat rows");
                Require(offers.All(offer => offer.BorderThickness == new Thickness(0, 0, 0, 1) && offer.Parent is Panel), $"{name}: an offer is a flat row with a bottom rule, not a bordered button");
                if (name is "omp" or "codex")
                {
                    fixture.Asked.Clear();
                    offers[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var create = name == "omp" ? OmpContract.CreateContextFile.Name : CodexContract.CreateInstructions.Name;
                    Pump(() => fixture.Asked.Contains(create));
                    Require(fixture.Asked.Contains(create), $"{name}: pressing an offer asks the host to create the file, asked {string.Join(",", fixture.Asked)}");
                }
                if (name == "pi") Require(offers.Count == 0, "Pi offers no file: it has no way to create one");
                Narrow(window, panel, name);
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS agent context: Claude Code, Codex, omp and Pi draw one shared Context list");
    }

    // At a narrow width the label shortens, the size loses its unit's tail and no row grows past the window.
    private static void Narrow(Window window, Control panel, string name)
    {
        window.Width = 280;
        Pump();
        var label = panel.GetLogicalDescendants().OfType<AgentContextLabel>().Single();
        Require(label.Text is "CTX" or "CONTEXT", $"{name}: the heading label draws");
        foreach (var row in Find<Control>(panel, item => item.Classes.Contains(AgentContextList.RowClass)))
            Require(row.Bounds.Width <= 280.5, $"{name}: a row is {row.Bounds.Width} wide in a 280 window");
        window.Width = 480;
        Pump();
    }
}