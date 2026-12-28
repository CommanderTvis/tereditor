using System.Reflection;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Tereditor.Checks;
using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.Host;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.UI.Kit;

/// <summary>Signing Claude Code and Codex in from their Account tabs, with fake programs that behave as the real ones did without a terminal.</summary>
internal static class AgentSignInChecks
{
    private const string Page = "https://claude.ai/oauth/authorize?z-abc";
    private const string Good = "good-code#state";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // What claude auth login 2.1.358 wrote with no terminal: the page, a prompt without a line break, then what it made of each code.
    private const string FakeClaude = """
        #!/bin/sh
        dir=$(dirname "$0")
        printf '%s ' "$@" >> "$dir/args"; printf 'BROWSER=%s\n' "$BROWSER" >> "$dir/args"
        echo $$ > "$dir/pid"
        printf 'Opening browser to sign in…\n'
        printf 'If the browser didn'\''t open, visit:\nhttps://claude.ai/oauth/authorize?z-abc\n'
        printf 'Paste code here if prompted > '
        while read -r code; do
          case "$code" in
            good*) exit 0 ;;
            *'#'*) printf '\nCouldn'\''t log in: That code wasn'\''t accepted (%s).\n' "$code" >&2; exit 1 ;;
            *) printf '\nThat doesn'\''t look like the full code. Copy all of it, including the # in the middle.\n' >&2 ;;
          esac
        done
        exec sleep 600
        """;

    // codex-cli 0.180.0: login names its local server and the page on stderr; --device-auth a page and a one-time code, in colors.
    private const string FakeCodex = """
        #!/bin/sh
        dir=$(dirname "$0")
        printf '%s\n' "$*" >> "$dir/args"
        if [ "$2" = "--device-auth" ]; then
          printf '1. Open this link\n   \033[94mhttps://auth.openai.com/codex/device\033[0m\n\n2. Enter this one-time code\n   \033[94mO097-8IP83\033[0m\n'
        else
          printf 'Starting local login server on http://localhost:1455.\nIf your browser did not open, navigate to this URL to authenticate:\n\nhttps://auth.openai.com/oauth/authorize?state=x\n' >&2
        fi
        while [ ! -f "$dir/finish" ]; do sleep 0.05; done
        """;

    private sealed class Tools : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "tereditor-sign-in-" + Guid.NewGuid().ToString("N"));
        public string Claude => Path.Combine(Root, "claude");
        public string Codex => Path.Combine(Root, "codex");
        public string Args => File.Exists(Path.Combine(Root, "args")) ? File.ReadAllText(Path.Combine(Root, "args")) : "";

        public Tools()
        {
            Directory.CreateDirectory(Root);
            foreach (var (path, text) in new[] { (Claude, FakeClaude), (Codex, FakeCodex) })
            {
                File.WriteAllText(path, text.ReplaceLineEndings("\n") + "\n");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public bool Runs()
        {
            if (!int.TryParse(File.ReadAllText(Path.Combine(Root, "pid")).Trim(), out var pid)) return false;
            try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static AgentSignInFlows ClaudeFlows(string program, Action? signedIn = null) =>
        new(request => ClaudeCodeActivation.SignInCommand(program, request), () => { signedIn?.Invoke(); return Task.CompletedTask; });

    private static async Task<AgentSignIn> Until(AgentSignInFlows flows, string id, Func<AgentSignIn, bool> done, string what)
    {
        AgentSignIn state = new(id, "");
        for (var i = 0; i < 600; i++)
        {
            state = await flows.HandleAsync(new(AgentSignInParams.Read, id));
            if (done(state)) return state;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("Timed out waiting for " + what + ": " + state.State + " " + state.Message);
    }

    internal static async Task RunHost()
    {
        if (OperatingSystem.IsWindows()) return;
        using var tools = new Tools();
        var told = 0;
        using (var flows = ClaudeFlows(tools.Claude, () => told++))
        {
            Require((await flows.HandleAsync(new(AgentSignInParams.Read))).State == AgentSignIn.None, "Nothing runs before a start");
            var started = await flows.HandleAsync(new(AgentSignInParams.Start));
            var waiting = await Until(flows, started.Id, state => state.AsksCode, "the prompt for a code");
            Require(waiting is { State: AgentSignIn.Waiting, Page: Page, PageCode: "" }, "The page and the prompt are read: " + waiting.State + " " + waiting.Page);
            Require((await flows.HandleAsync(new(AgentSignInParams.Read))).Id == started.Id, "A new view takes up the sign-in that runs");
            await flows.HandleAsync(new(AgentSignInParams.SendCode, started.Id) { Code = "half" });
            var refused = await Until(flows, started.Id, state => state.Message.Length > 0, "the note about a half code");
            Require(refused.State == AgentSignIn.Waiting && refused.Message.StartsWith("That doesn't look like the full code", StringComparison.Ordinal), refused.Message);
            await flows.HandleAsync(new(AgentSignInParams.SendCode, started.Id) { Code = "  " + Good + " " });
            await Until(flows, started.Id, state => state.State == AgentSignIn.Done, "the end of the sign-in");
            Require(told == 1, "The account is read again once");
            Require(tools.Args.StartsWith("auth login --claudeai ", StringComparison.Ordinal), tools.Args);
            Require(!tools.Args.Contains("good", StringComparison.Ordinal) && !tools.Args.Contains("half", StringComparison.Ordinal), "A code is never an argument");

            started = await flows.HandleAsync(new(AgentSignInParams.Start) { Kind = "console", Remote = true });
            await Until(flows, started.Id, state => state.AsksCode, "the prompt");
            Require(tools.Args.Contains("auth login --console BROWSER=true", StringComparison.Ordinal), "For a user elsewhere the host opens no browser: " + tools.Args);
            await flows.HandleAsync(new(AgentSignInParams.SendCode, started.Id) { Code = "wrong#secret" });
            var failed = await Until(flows, started.Id, state => state.Ended, "the refusal");
            Require(failed.State == AgentSignIn.Failed && failed.Message.StartsWith("Couldn't log in", StringComparison.Ordinal) && !failed.Message.Contains("wrong#secret", StringComparison.Ordinal), "The reason is plain and without the code: " + failed.Message);

            started = await flows.HandleAsync(new(AgentSignInParams.Start));
            await Until(flows, started.Id, state => state.AsksCode, "the prompt");
            await flows.HandleAsync(new(AgentSignInParams.Cancel, started.Id));
            await Until(flows, started.Id, state => state.State == AgentSignIn.Canceled, "the cancel");
            Require(!tools.Runs(), "Cancel stops the program");
        }
        using (var flows = new AgentSignInFlows(request => ClaudeCodeActivation.SignInCommand(tools.Claude, request), () => Task.CompletedTask) { Unasked = TimeSpan.FromMilliseconds(300) })
        {
            var started = await flows.HandleAsync(new(AgentSignInParams.Start));
            await Until(flows, started.Id, state => state.AsksCode, "the prompt");
            await Task.Delay(1500);
            await Until(flows, started.Id, state => state.State == AgentSignIn.Canceled, "an unwatched sign-in to end");
        }
        using (var flows = ClaudeFlows(Path.Combine(tools.Root, "missing")))
        {
            var started = await flows.HandleAsync(new(AgentSignInParams.Start));
            var missing = await Until(flows, started.Id, state => state.Ended, "a missing program");
            Require(missing.State == AgentSignIn.Failed && missing.Message.Contains("not found", StringComparison.Ordinal), missing.Message);
        }
        using (var flows = new AgentSignInFlows(request => CodexHost.SignInCommand(tools.Codex, request), () => Task.CompletedTask))
        {
            var started = await flows.HandleAsync(new(AgentSignInParams.Start) { Remote = true });
            var device = await Until(flows, started.Id, state => state.State == AgentSignIn.Waiting, "the one-time code");
            Require(device is { Page: "https://auth.openai.com/codex/device", PageCode: "O097-8IP83", AsksCode: false }, "The device page and code: " + device.Page + " " + device.PageCode);
            started = await flows.HandleAsync(new(AgentSignInParams.Start));
            var local = await Until(flows, started.Id, state => state.State == AgentSignIn.Waiting, "the browser page");
            Require(local is { Page: "https://auth.openai.com/oauth/authorize?state=x", PageCode: "" }, "The https page, not the local server: " + local.Page);
            File.WriteAllText(Path.Combine(tools.Root, "finish"), "");
            await Until(flows, started.Id, state => state.State == AgentSignIn.Done, "the end");
            Require(tools.Args.Contains("login --device-auth\n", StringComparison.Ordinal) && tools.Args.Contains("\nlogin\n", StringComparison.Ordinal), tools.Args);
        }
        Require(!new AgentSignInParams(AgentSignInParams.SendCode) { Code = "secret" }.ToString().Contains("secret", StringComparison.Ordinal), "A request never prints its code");
        Console.WriteLine("PASS agent sign-in, host: the page, the code on stdin, a refusal in plain words, cancel and time limit, Codex with and without a one-time code");
    }

    /// <summary>A Claude account that is signed out until the fake program ends well.</summary>
    public class Context : DispatchProxy
    {
        internal AgentSignInFlows Flows = null!;
        internal bool Local = true, SignedIn;
        internal List<string> Copied = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "RevealLabel" => Local ? "Reveal in Finder" : null,
            "CopyText" => Copy((string)args![0]!),
            "Subscribe" => new CancellationTokenSource(),
            "RequestAsync" => args![1] switch
            {
                AgentSignInParams request => Flows.HandleAsync(request),
                AccountParams => new ValueTask<ClaudeAccount>(new ClaudeAccount(SignedIn, []) { Email = SignedIn ? "ann@example.com" : null, Version = "2.1.358", ProviderInternal = true, Provider = "Claude sign-in (built in)" }),
                CodexNoParams => new ValueTask<CodexAccount>(new CodexAccount(SignedIn, true, []) { Version = "0.180.0", Provider = "OpenAI sign-in (built in)" }),
                var other => throw new InvalidOperationException("Unexpected request " + other)
            },
            _ => throw new NotSupportedException(method.Name)
        };

        private object? Copy(string text) { Copied.Add(text); return null; }
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible)
        ?? throw new InvalidOperationException("No visible " + name + " among: " + string.Join(" | ", ForgeChecks.Words(root)));

    private static bool Shown(Control root, string name) => root.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsEffectivelyVisible);

    private static void Click(Window window, string name)
    {
        Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ForgeChecks.Frame(window);
    }

    internal static void Save(Window window, string name, string folder = "agent-sign-in")
    {
        var (application, original) = (Avalonia.Application.Current!, Ui.Theme);
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                window.Background = Ui.Terminal;
                ForgeChecks.Frame(window);
                using var frame = window.CaptureRenderedFrame();
                var path = CheckRoot.Artifact(folder, $"{name}-{theme}.png");
                frame?.Save(path, PngBitmapEncoderOptions.Default);
                Console.WriteLine("RENDER " + path);
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
        ForgeChecks.Frame(window);
    }

    internal static void RunUi()
    {
        if (OperatingSystem.IsWindows()) return;
        var open = AgentSignInView.OpenPage; var ask = AgentSignInView.Ask;
        List<string> pages = [];
        AgentSignInView.OpenPage = pages.Add; AgentSignInView.Ask = TimeSpan.FromMilliseconds(20);
        try
        {
            foreach (var width in new[] { 300, 700 })
            {
                Screens(width, pages);
                CodexScreens(width, pages);
            }
        }
        finally { AgentSignInView.OpenPage = open; AgentSignInView.Ask = ask; }
        Console.WriteLine("PASS agent sign-in, Account tab: a Sign in button, the link with Copy, a code field that keeps its text, Cancel, a reason, and the account read again");
    }

    private static void Screens(int width, List<string> pages)
    {
        using var tools = new Tools();
        pages.Clear();
        var context = DispatchProxy.Create<IPluginUIContext, Context>();
        var fake = (Context)context;
        fake.Flows = ClaudeFlows(tools.Claude, () => fake.SignedIn = true);
        using var flows = fake.Flows;
        var surface = new ClaudeAccountSurface(context) { Margin = new(8), Spacing = 16 };
        var window = ForgeChecks.Show(new ScrollViewer { Content = surface, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, width, 620);
        surface.Read(refresh: false);
        ForgeChecks.Pump(() => Shown(window, "AgentSignInStart"), "the Sign in button");
        Require(!ForgeChecks.Words(surface).Any(word => word.Contains("claude auth", StringComparison.Ordinal) || word.Contains("terminal", StringComparison.Ordinal)), "Nothing sends the user to a terminal");
        Save(window, "claude-signed-out-" + width);

        Click(window, "AgentSignInStart");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInCode"), "the code field");
        Require(Find<TextBlock>(window, "AgentSignInLink").Text == Page && pages.Count == 0, "The link shows and no page opens by itself");
        Click(window, "AgentSignInCopy");
        Click(window, "AgentSignInOpen");
        Require(fake.Copied.SequenceEqual([Page]) && pages.SequenceEqual([Page]), "Copy and Open use the program's page");
        var box = Find<TextBox>(window, "AgentSignInCode");
        box.Text = "half";
        // The surface draws again (its minute tick, a usage push): the half typed code stays.
        surface.Read(refresh: false);
        for (var i = 0; i < 20; i++) { ForgeChecks.Frame(window); Thread.Sleep(10); }
        Require(Find<TextBox>(window, "AgentSignInCode").Text == "half", "A redraw keeps the typed code");
        Click(window, "AgentSignInSend");
        Require(string.IsNullOrEmpty(box.Text), "The field is empty once the code is sent");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInSaid"), "the note about a half code");
        Save(window, "claude-waiting-" + width);
        foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible && button.Name?.StartsWith("AgentSignIn", StringComparison.Ordinal) == true))
            Require(button.Bounds.Width > 0 && Avalonia.VisualExtensions.TranslatePoint(button, new(button.Bounds.Width, 0), window)!.Value.X <= width, button.Name + " fits at " + width);

        Click(window, "AgentSignInCancel");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInStart") && !tools.Runs(), "Cancel to stop the program and show the button");
        Click(window, "AgentSignInStart");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInCode"), "the code field again");
        Find<TextBox>(window, "AgentSignInCode").Text = "wrong#code";
        Click(window, "AgentSignInSend");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInProblem") && Shown(window, "AgentSignInStart"), "the reason for a failure");
        Save(window, "claude-failed-" + width);
        Click(window, "AgentSignInStart");
        ForgeChecks.Pump(() => Shown(window, "AgentSignInCode"), "the code field once more");
        Find<TextBox>(window, "AgentSignInCode").Text = Good;
        Click(window, "AgentSignInSend");
        ForgeChecks.Pump(() => ForgeChecks.Words(surface).Contains("ann@example.com") && !Shown(window, "AgentSignInStart"), "the signed-in account");
        window.Close();
    }

    // A user on another computer than the host: Codex gives a one-time code to enter on its page.
    private static void CodexScreens(int width, List<string> pages)
    {
        using var tools = new Tools();
        pages.Clear();
        var context = DispatchProxy.Create<IPluginUIContext, Context>();
        var fake = (Context)context;
        fake.Local = false;
        fake.Flows = new(request => CodexHost.SignInCommand(tools.Codex, request), () => { fake.SignedIn = true; return Task.CompletedTask; });
        using var flows = fake.Flows;
        var window = ForgeChecks.Show(new ScrollViewer { Content = CodexAccountSurface.Create(context), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, width, 520);
        ForgeChecks.Pump(() => Shown(window, "AgentSignInStart"), "Codex's Sign in button");
        Require(!ForgeChecks.Words((Control)window.Content!).Any(word => word.Contains("codex login", StringComparison.Ordinal)), "Codex names no command to type");
        Click(window, "AgentSignInStart");
        ForgeChecks.Pump(() => { ForgeChecks.Frame(window); return Shown(window, "AgentSignInPageCode"); }, "the one-time code");
        Require(Find<SelectableTextBlock>(window, "AgentSignInPageCode").Text == "O097-8IP83" && !Shown(window, "AgentSignInCode") && pages.Count == 0, "The code to enter shows, with no field and no page opened");
        Click(window, "AgentSignInCopyCode");
        Require(fake.Copied.SequenceEqual(["O097-8IP83"]), "Copy code copies it");
        Save(window, "codex-waiting-" + width);
        File.WriteAllText(Path.Combine(tools.Root, "finish"), "");
        ForgeChecks.Pump(() => { ForgeChecks.Frame(window); return !Shown(window, "AgentSignInStart") && !Shown(window, "AgentSignInCancel"); }, "the signed-in Codex account");
        window.Close();
    }
}