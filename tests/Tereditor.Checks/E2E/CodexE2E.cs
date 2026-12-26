using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.Host;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;

namespace Tereditor.Checks.E2E;

// The fork's e2e/plugins/codex specs against the in-process host with real PTY terminals, the real Codex plugin halves,
// headless input, a fixture codex executable and Codex's real IDE-context IPC frames. The subscription notice spec is
// not translated: it invites the user to Pi, which tereditor excludes.
internal static class CodexE2E
{
    private static void Require(bool condition, string message) => E2eWorkspace.Require(condition, "Codex E2E: " + message);

    /// <summary>The fixture programs this executable doubles as; null when <paramref name="mode"/> is not one.</summary>
    internal static int? Fake(string mode, string[] args) => mode switch
    {
        "--fake-codex" => CodexChecks.FakeCodex(args),
        "--fake-codex-input" => FakeInput(),
        _ => null
    };

    private static void Out(string text)
    {
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(Encoding.UTF8.GetBytes(text));
        stdout.Flush();
    }

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint ReadInput(int descriptor, [Out] byte[] buffer, nuint count);

    private static void RawInput()
    {
        using var stty = Process.Start(new ProcessStartInfo("stty", ["raw", "-echo"]) { UseShellExecute = false })!;
        stty.WaitForExit();
        if (stty.ExitCode != 0) throw new InvalidOperationException("The Codex fixture requires a raw PTY.");
    }

    // e2e/fixtures/codex-command-input.ts: reports a Codex session, then echoes each command submitted with an Enter
    // that arrives on its own, as Codex's paste-burst handling requires.
    private static int FakeInput()
    {
        var typed = new StringBuilder();
        var last = Stopwatch.StartNew();
        var submitted = 0;
        using var stdout = Console.OpenStandardOutput();
        RawInput();
        Out("codex command input ready\r\n› Ask Codex to do anything\r\n");
        using (var http = new HttpClient())
            http.PostAsync(Environment.GetEnvironmentVariable("THINKRAIL_CODEX_STATUS_URL"),
                new StringContent("{\"hook_event_name\":\"SessionStart\",\"session_id\":\"codex-ide-command-test\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        var buffer = new byte[64];
        int read;
        while ((read = (int)ReadInput(0, buffer, (nuint)buffer.Length)) > 0)
            foreach (var character in Encoding.UTF8.GetString(buffer, 0, read))
            {
                if (character == '\x03') return 0;
                if (character == '\r' && last.ElapsedMilliseconds >= 100)
                {
                    submitted++;
                    Out($"\r\nSUBMITTED {submitted}: {JsonSerializer.Serialize(typed.ToString())}\r\n");
                    typed.Clear();
                }
                else
                {
                    typed.Append(character == '\r' ? '\n' : character);
                    last.Restart();
                }
            }
        return 0;
    }

    private static T One<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs(); (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return scope.GetLogicalDescendants().OfType<T>().Single(item => item.Name == name);
    }

    private static IReadOnlyList<T> All<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs(); (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return [.. scope.GetLogicalDescendants().OfType<T>().Where(item => item.Name == name && item.IsEffectivelyVisible)];
    }

    private static bool Has(Control scope, string name) => All<Control>(scope, name).Count > 0;

    private static string Texts(Control control) =>
        string.Join(" ", new[] { control }.Concat(control.GetLogicalDescendants().OfType<Control>()).Where(item => item.IsEffectivelyVisible && item is TextBlock { Name: not "PathTextBlock" } or PathText)
            .Select(item => item is PathText path ? path.FullText : ((TextBlock)item).Text));

    private sealed class Codex : IDisposable
    {
        public readonly E2eWorkspace App;
        public readonly string Home;
        private readonly string? previousHome;
        private readonly Microsoft.AspNetCore.Builder.WebApplication server;
        private readonly RemoteTerminalAdapter terminalAdapter;

        public Codex(string root, bool enable = true)
        {
            previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            Home = CodexChecks.ShortTemp("tr-codex-");
            Environment.SetEnvironmentVariable("CODEX_HOME", Home);
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "notes.txt"), "plain-text-fixture\n");
            // Its own repository marker, so Codex's AGENTS.md discovery stops here, not at the checkout holding the fixtures.
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            const string token = "codex-fixture";
            server = RemoteServer.Create(root, IPAddress.Loopback, 0, token, root + "-host");
            Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            var endpoint = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            terminalAdapter = new RemoteTerminalAdapter(endpoint, token);
            App = new E2eWorkspace(endpoint, token, root, root + "-profile", root, terminals: new E2eTerminals(terminalAdapter));
            E2eWorkspace.Until(() => App.Window.WorkspaceMounted);
            if (enable) Enable(true);
        }

        public Tereditor.UI.Plugins.PluginLoader Loader => App.Workbench.PluginLoader;

        public void Enable(bool on)
        {
            _ = App.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(CodexManifest.Id, on));
            E2eWorkspace.Until(() => Loader.Registry.Active.Contains(CodexManifest.Id) == on);
            E2eWorkspace.Settle(100);
        }

        public void Settings(object settings)
        {
            var json = JsonSerializer.Serialize(settings);
            _ = App.Workbench.State.ChangeAsync(HostStateChange.PluginSettings(CodexManifest.Id, json));
            E2eWorkspace.Until(() => JsonSerializer.SerializeToElement(settings).EnumerateObject()
                .All(member => App.Workbench.State.Current.PluginSettings.GetValueOrDefault(CodexManifest.Id) is { ValueKind: JsonValueKind.Object } stored &&
                    stored.TryGetProperty(member.Name, out var value) && value.GetRawText() == member.Value.GetRawText()));
        }

        public Control Panel()
        {
            AgentPaneChecks.Show(App, "codex");
            E2eWorkspace.Until(() => Has(App.Window, "CodexConfig"));
            return One<Control>(App.Window, "CodexConfig");
        }

        public void Surface(string name) => App.Click(One<ToggleButton>(App.Window, "AgentTab_" + name));

        public HostTerminal Terminal()
        {
            var count = App.Terminals.Views.Count;
            App.Window.Layout.NewTerminal(App.Center);
            E2eWorkspace.Until(() => App.Terminals.Views.Count > count);
            var terminal = App.Terminals.Views[^1];
            E2eWorkspace.Until(() => terminal.Started.IsCompleted);
            return terminal;
        }

        public void Hook(HostTerminal terminal, object body) =>
            terminal.Run($"curl -s -o /dev/null -H 'Content-Type: application/json' -d '{JsonSerializer.Serialize(body)}' \"$THINKRAIL_CODEX_STATUS_URL\"");

        public void Dispose()
        {
            App.Dispose();
            terminalAdapter.Dispose();
            Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            try { Directory.Delete(Home, true); } catch (IOException) { }
        }
    }

    internal static void RunTerminals(string root)
    {
        Directory.CreateDirectory(root);
        ModelPicker(Path.Combine(root, "codex-model-picker"));
        Status(Path.Combine(root, "codex-status"));
        Console.WriteLine("PASS Codex terminal checks: hooks, IDE commands, model picker opener, token totals and plan");
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        Account(Path.Combine(root, "codex-account"));
        ConfigFile(Path.Combine(root, "codex-config-file"));
        Context(Path.Combine(root, "codex-context"));
        Capabilities(Path.Combine(root, "codex-capabilities"));
        IdeContext(Path.Combine(root, "codex-ide"));
        DiffIdeContext(Path.Combine(root, "codex-diff-ide"));
        Launcher(Path.Combine(root, "codex-launcher"));
        if (!OperatingSystem.IsWindows()) LaunchInstructions(Path.Combine(root, "codex-launch-instructions"));
        ModelPicker(Path.Combine(root, "codex-model-picker"));
        Status(Path.Combine(root, "codex-status"));
        Console.WriteLine("PASS Codex plugin E2E: account, config file, context, IDE context, launcher, launch instructions, model picker opener, status");
    }

    private static string FakeExecutable(string directory, CodexChecks.FakeControl control, out string controlPath, out string log)
    {
        Directory.CreateDirectory(directory);
        controlPath = Path.Combine(directory, "control.json");
        log = Path.Combine(directory, "requests.jsonl");
        CodexChecks.WriteControl(controlPath, control);
        File.WriteAllText(log, "");
        return CodexChecks.FakeCodexExecutable(Path.Combine(directory, "codex-fixture"), controlPath, log);
    }

    private static int LastPid(string log) =>
        File.ReadAllLines(log).Select(line => JsonDocument.Parse(line).RootElement).Last(entry => entry.TryGetProperty("pid", out _)).GetProperty("pid").GetInt32();

    private static bool Running(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    // codex-account.spec.ts
    private static void Account(string root)
    {
        using var codex = new Codex(root, enable: false);
        var identity = JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email = "codex@example.test", planType = "pro" }, requiresOpenaiAuth = true });
        // The reset lies ahead of whatever today is, so the window always reads "Resets in", never "Reset since this reading".
        var resetsAt = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
        JsonElement Limits(double used) => JsonSerializer.SerializeToElement(new
        {
            rateLimits = new
            {
                limitId = "codex",
                limitName = "Codex",
                primary = new { usedPercent = used, windowDurationMins = 300, resetsAt },
                secondary = new { usedPercent = 80, windowDurationMins = 10080, resetsAt = (long?)null }
            }
        });
        var executable = FakeExecutable(Path.Combine(root, "fixture"), new() { Account = identity, Limits = Limits(25), ErrorMessage = "Usage temporarily unavailable" },
            out var control, out var log);
        void Set(CodexChecks.FakeControl next) => CodexChecks.WriteControl(control, next with { ErrorMessage = "Usage temporarily unavailable" });
        codex.Settings(new { command = executable });
        codex.Enable(true);
        var panel = codex.Panel();
        codex.Surface("account");
        E2eWorkspace.Until(() => Has(panel, "CodexAccount"));
        var account = One<Control>(panel, "CodexAccount");
        Require(Texts(account).Contains("codex@example.test", StringComparison.Ordinal) && Texts(account).Contains("pro", StringComparison.Ordinal), "identity: " + Texts(account));
        var windows = All<Control>(panel, "CodexUsageWindow");
        Require(windows.Count == 2, "two usage windows");
        Require(Texts(One<Control>(panel, "CodexAccountSection")).Contains("Email", StringComparison.Ordinal) &&
            Texts(One<Control>(panel, "CodexAccountSection")).Contains("Plan", StringComparison.Ordinal) &&
            !Texts(One<Control>(panel, "CodexAccountSection")).Contains("Version", StringComparison.Ordinal), "the account section has labeled rows, no version");
        Require(Texts(One<Control>(panel, "CodexCliSection")).Contains("Version", StringComparison.Ordinal) && Texts(One<Control>(panel, "CodexCliSection")).Contains("1.0.0", StringComparison.Ordinal),
            "the CLI version has its own section");
        Require(Texts(windows[0]).Contains("25%", StringComparison.Ordinal) && windows[0].GetLogicalDescendants().OfType<ProgressBar>().Single().Value == 25 &&
            Texts(windows[0]).Contains(Units.Pair("5", "hr"), StringComparison.Ordinal) && Texts(windows[0]).Contains("Resets", StringComparison.Ordinal), "the first window: " + Texts(windows[0]));
        Require(Texts(windows[1]).Contains("80%", StringComparison.Ordinal), "the second window");
        var pid = LastPid(log);

        Set(new() { Account = identity, Limits = Limits(40) });
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => All<Control>(panel, "CodexUsageWindow") is { Count: > 0 } now && Texts(now[0]).Contains("40%", StringComparison.Ordinal));
        Require(All<Control>(panel, "CodexUsageWindow")[0].GetLogicalDescendants().OfType<ProgressBar>().Single().Value == 40, "the bar follows");
        Require(LastPid(log) == pid, "refresh reuses the server");

        Set(new() { Account = identity, Limits = Limits(40), Error = "account/rateLimits/read" });
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => Has(panel, "CodexUsageError"));
        Require(One<TextBlock>(panel, "CodexUsageError").Text!.Contains("Usage temporarily unavailable", StringComparison.Ordinal) &&
            Texts(One<Control>(panel, "CodexAccount")).Contains("codex@example.test", StringComparison.Ordinal) && All<Control>(panel, "CodexUsageWindow").Count == 0,
            "an error keeps the identity, never the old usage");

        Set(new() { Account = JsonSerializer.SerializeToElement(new { account = new { type = "apiKey" }, requiresOpenaiAuth = true }) });
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => Has(panel, "CodexUsageEmpty") && One<TextBlock>(panel, "CodexUsageEmpty").Text!.Contains("ChatGPT accounts", StringComparison.Ordinal));
        Set(new() { Account = JsonSerializer.SerializeToElement(new { account = (object?)null, requiresOpenaiAuth = true }) });
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => Has(panel, "CodexAccountSignedOut") && Has(panel, "AgentSignInStart") && One<TextBlock>(panel, "CodexAccountSignedOut").Text == "Not signed in.");

        // A changed command closes the old server and starts a new one; disabling closes it too.
        codex.Settings(new { command = executable + " --model changed" });
        Set(new() { Account = identity, Limits = Limits(25) });
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => Has(panel, "CodexAccount") && Texts(One<Control>(panel, "CodexAccount")).Contains("codex@example.test", StringComparison.Ordinal));
        var replacement = LastPid(log);
        Require(replacement != pid, "a new command starts a new server");
        E2eWorkspace.Until(() => !Running(pid));
        codex.Enable(false);
        E2eWorkspace.Until(() => !Running(replacement));
    }

    private static DialogWindow Dialog(E2eWorkspace app)
    {
        E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Any(window => Equals(window.Tag, "CodexValueDialog")));
        return Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).OfType<DialogWindow>().Single(window => Equals(window.Tag, "CodexValueDialog"));
    }

    private static Control SettingRow(Control panel, string key)
    {
        Dispatcher.UIThread.RunJobs();
        return panel.GetLogicalDescendants().OfType<Control>().Single(item => item.Name == "CodexSetting" && Equals(item.Tag, key));
    }

    // codex-config-file.spec.ts
    private static void ConfigFile(string root)
    {
        using var codex = new Codex(root, enable: false);
        var path = Path.Combine(codex.Home, "config.toml");
        File.WriteAllText(path, "model = \"config-link-fixture\"\napproval_policy = \"on-request\"\n[features]\nhooks = true\n");
        codex.Enable(true);
        var panel = codex.Panel();
        codex.Surface("settings");
        E2eWorkspace.Until(() => panel.GetLogicalDescendants().OfType<Control>().Any(item => item.Name == "CodexSetting" && Equals(item.Tag, "features.hooks")));
        Require(One<Button>(SettingRow(panel, "features.hooks"), "CodexSettingChange").GetLogicalParent()?.GetType().Name == "CodexSettingValue" &&
            Has(panel, "CodexProjectTrust") && One<Control>(panel, "CodexProjectTrust").GetLogicalParent()?.GetType().Name == "CodexSettingsList",
            "setting values and the trust line come from compiled frames");

        void Toggle(bool from)
        {
            codex.App.Click(One<Button>(SettingRow(panel, "features.hooks"), "CodexSettingChange"));
            var dialog = Dialog(codex.App);
            Require(One<ToggleButton>(dialog, "CodexValueSwitch_true").IsChecked == from && One<ToggleButton>(dialog, "CodexValueSwitch_false").IsChecked == !from, "both options show and the current one is selected");
            codex.App.Click(One<ToggleButton>(dialog, from ? "CodexValueSwitch_false" : "CodexValueSwitch_true"), freshGesture: false);
            Require(One<ToggleButton>(dialog, "CodexValueSwitch_true").IsChecked == !from, "the other option is selected");
            codex.App.Click(One<Button>(dialog, "CodexValueContinue"), freshGesture: false);
            E2eWorkspace.Until(() => File.ReadAllText(path).Contains($"hooks = {(!from).ToString().ToLowerInvariant()}", StringComparison.Ordinal));
            E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(codex.App.Window).Any());
        }
        Toggle(true);
        E2eWorkspace.Until(() => SettingRow(panel, "features.hooks").GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Off"));
        Toggle(false);

        codex.App.Click(One<Button>(SettingRow(panel, "model"), "CodexSettingChange"));
        var text = Dialog(codex.App);
        Require(One<TextBox>(text, "CodexValueText").Text == "config-link-fixture", "a text value");
        text.Close();
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(codex.App.Window).Any());
        codex.App.Click(One<Button>(SettingRow(panel, "approval_policy"), "CodexSettingChange"));
        var choice = Dialog(codex.App);
        Require(Has(choice, "CodexValueChoice_on-request") && Has(choice, "CodexValueChoice_never"), "an enum key picks from its choices");
        choice.Close();
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(codex.App.Window).Any());

        // The source link opens the external file in an editor tab; only the plugin's exact files are readable.
        codex.App.Click(One<Button>(SettingRow(panel, "model"), "CodexOpenSource"));
        E2eWorkspace.Until(() => codex.App.Window.Layout.State.Groups.Any(group => codex.App.Window.Layout.Tabs(group.Id).Any(tab => tab.Path == path)));
        Require(Task.Run(async () => (await codex.App.Host.ReadFileAsync(path)).Text).GetAwaiter().GetResult().Contains("config-link-fixture", StringComparison.Ordinal),
            "the config file reads through the host");
        bool Refused(string file)
        {
            try { Task.Run(async () => await codex.App.Host.ReadFileAsync(file)).GetAwaiter().GetResult(); return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (Tereditor.Host.Protocol.RpcException error) when (error.StatusCode == Tereditor.Host.Protocol.StatusCode.FailedPrecondition && error.Status.Detail == "The path is outside this workspace.") { return true; }
        }
        File.WriteAllText(Path.Combine(codex.Home, "auth.json"), "{}");
        Require(Refused(Path.Combine(codex.Home, "auth.json")), "an unrelated file in CODEX_HOME stays outside");
        codex.Enable(false);
        Require(Refused(path), "a disabled plugin exposes nothing");
    }

    // codex-context.spec.ts
    private static void Context(string root)
    {
        using var codex = new Codex(root);
        var panel = codex.Panel();
        E2eWorkspace.Until(() => Has(panel, "CodexOffer_project"));
        codex.App.Click(One<Button>(panel, "CodexOffer_project"));
        E2eWorkspace.Until(() => codex.App.Tabs.Any(tab => tab.Path == "AGENTS.md"));
        var agents = Path.Combine(codex.App.Window.WorkspaceRoot, "AGENTS.md");
        E2eWorkspace.Until(() => Has(panel, "CodexInstructions"));
        Require(!Has(panel, "CodexOffer_project") && Has(panel, "CodexOffer_project_override") && Has(panel, "CodexOffer_global"),
            "creating project instructions removes only the fulfilled offer");
        var row = All<Control>(panel, "CodexInstructions").Single();
        Require(One<Border>(row, "CodexInstructionsScope").Tag as string == "project" && Texts(row).Contains("AGENTS.md", StringComparison.Ordinal), "the project's file and scope");
        var source = One<Button>(row, "CodexInstructionsSource");
        Require(Equals(ToolTip.GetTip(source), agents) && Texts(source) == ScopedSetting.AbbreviateHomePath(agents), "the source path, full in its tooltip");
        var size = One<TextBlock>(row, "CodexInstructionsSize").Text;
        Require(Texts(One<Control>(panel, "CodexContextTotal")).Contains(size!, StringComparison.Ordinal), "the summed context");
        // tereditor's instructions are chosen section by section for the project, never edited.
        var sections = (Tereditor.Plugins.Agent.UI.InstructionSectionsView)One<Control>(panel, "InstructionSections");
        CheckBox? SectionBox(string id) => sections.SectionsPanel.GetLogicalDescendants().OfType<CheckBox>().SingleOrDefault(box => box.Name == "InstructionSectionCheckbox" && Equals(box.Tag, id));
        Require(One<Border>(panel, "InstructionSectionsScopeChip").Tag as string == "project" && !panel.GetLogicalDescendants().OfType<CheckBox>().Any(box => box.Name == "InstructionSectionCheckbox"),
            "tereditor's instructions are one compact entry with the PROJECT chip, its sections in a dialog");
        codex.App.Click(One<Button>(panel, "InstructionSectionsToggle"));
        E2eWorkspace.Until(() => sections.IsOpen && SectionBox("core.push-and-signing") is { IsChecked: true, IsEnabled: true, IsEffectivelyVisible: true });
        Require(!Has(panel, "CodexSystemPromptEditPane") && !sections.SectionsPanel.GetLogicalDescendants().OfType<TextBox>().Any(),
            "the instructions dialog offers no way to edit text");
        var instructionsFile = Path.Combine(codex.App.Window.WorkspaceRoot, ".tereditor", "instructions.toml");
        SectionBox("core.push-and-signing")!.IsChecked = false;
        E2eWorkspace.Until(() => File.Exists(instructionsFile) && File.ReadAllText(instructionsFile).Contains("\"core.push-and-signing\"", StringComparison.Ordinal));
        E2eWorkspace.Until(() => SectionBox("core.push-and-signing") is { IsChecked: false, IsEnabled: true });
        DialogWindow.On(codex.App.Window).OfType<DialogWindow>().Single().Close();
        E2eWorkspace.Until(() => !sections.IsOpen && One<TextBlock>(panel, "InstructionSectionsCount").Text?.Contains(" · 1 off", StringComparison.Ordinal) == true);
        File.Delete(instructionsFile);
        var body = One<ScrollViewer>(panel, "Body");
        var contextBody = body.Content;
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Settle(500);
        Require(ReferenceEquals(contextBody, body.Content), "an unchanged Codex configuration read retains the context body");
        var group = codex.App.Window.Layout.State.Groups.First(item => codex.App.Window.Layout.Tabs(item.Id).Any(tab => tab.Path == "AGENTS.md"));
        codex.App.Window.Layout.Close(group.Id, codex.App.Window.Layout.Tabs(group.Id).First(tab => tab.Path == "AGENTS.md").Id);
        E2eWorkspace.Until(() => !codex.App.Tabs.Any(tab => tab.Path == "AGENTS.md"));
        codex.App.Click(One<Button>(panel, "CodexInstructionsSource"));
        E2eWorkspace.Until(() => codex.App.Window.Layout.Selected(codex.App.Center)?.Path == "AGENTS.md");

        codex.App.Click(One<Button>(panel, "CodexOffer_project_override"));
        E2eWorkspace.Until(() => codex.App.Tabs.Any(tab => tab.Path == "AGENTS.override.md") && !Has(panel, "CodexOffer_project_override"));
        Require(All<Control>(panel, "CodexInstructions").Count == 1 && Texts(One<Control>(panel, "CodexInstructions")).Contains("AGENTS.override.md", StringComparison.Ordinal),
            "the override replaces the project's ordinary instruction row");
        codex.App.Click(One<Button>(panel, "CodexOffer_global"));
        E2eWorkspace.Until(() => All<Control>(panel, "CodexInstructions").Count == 2 && !Has(panel, "CodexOffer_global"));
        var global = All<Control>(panel, "CodexInstructions").Single(item => Equals(item.Tag, Path.Combine(codex.Home, "AGENTS.md")));
        Require(One<Border>(global, "CodexInstructionsScope").Tag as string == "user", "global instructions use the user's scope chip");
        codex.App.Click(One<Button>(global, "CodexInstructionsSource"));
        E2eWorkspace.Until(() => codex.App.Window.Layout.Selected(codex.App.Center)?.Path == Path.Combine(codex.Home, "AGENTS.md"));
    }

    private static void Capabilities(string root)
    {
        using var codex = new Codex(root, enable: false);
        var config = Path.Combine(codex.Home, "config.toml");
        File.WriteAllText(config, "[mcp_servers.reader]\ncommand = \"fixture-reader\"\n");
        codex.Enable(true);
        var panel = codex.Panel();
        codex.Surface("capabilities");
        E2eWorkspace.Until(() => Has(panel, "CodexInstallHooks"));
        Control Hooks() => All<Control>(panel, "CodexCapabilityRow").Single(row => Equals(row.Tag, "hooks"));
        Control Server() => All<Control>(panel, "CodexCapabilityRow").Single(row => Equals(row.Tag, "mcp"));
        Require(Texts(Hooks()).Contains("Inert outside a tereditor terminal", StringComparison.Ordinal), "uninstalled hooks explain their terminal ownership");
        Require(Texts(Server()).Contains("reader", StringComparison.Ordinal) && Texts(Server()).Contains("fixture-reader", StringComparison.Ordinal) &&
            One<Border>(Server(), "CodexCapabilityScope").Tag as string == "user", "configured MCP capability has its target and scope");
        Require(Equals(ToolTip.GetTip(One<Button>(Server(), "CodexCapabilityPath")), config), "the capability's source path has the full tooltip");
        // The list is read from the host when the tab is shown, so the row first says it is reading, then shows the one count button for the whole list.
        E2eWorkspace.Until(() => Has(panel, Tereditor.Plugins.Agent.UI.TereditorToolsRow.OpenName));
        Require(All<Control>(panel, Tereditor.Plugins.Agent.UI.TereditorToolsRow.ControlName).Count == 1 && Texts(panel).Contains("Provided", StringComparison.Ordinal), "the shared tereditor tools row shows its status");
        var codexTools = One<Button>(panel, Tereditor.Plugins.Agent.UI.TereditorToolsRow.OpenName);
        Require(System.Text.RegularExpressions.Regex.IsMatch((string)Avalonia.Automation.AutomationProperties.GetName(codexTools)!, @"^([3-9]|\d\d+) tools…$"),
            "Codex capabilities count the host's tools, at least the three language tools: " + Avalonia.Automation.AutomationProperties.GetName(codexTools));
        codex.App.Click(One<Button>(Hooks(), "CodexInstallHooks"));
        E2eWorkspace.Until(() => !Has(panel, "CodexInstallHooks") && Texts(Hooks()).Contains("Installed; waiting", StringComparison.Ordinal));
        Require(One<Border>(Hooks(), "CodexCapabilityScope").Tag as string == "user" && Has(panel, "CodexConfigProblem"), "installed hooks retain the trust warning and user scope");
        Require(One<Control>(panel, "CodexConfigProblem").GetType().Name == "CodexProblemNotice", "configuration notices are compiled frames");
        var hookPath = Path.Combine(codex.Home, "hooks.json");
        Require(File.Exists(hookPath) && !File.ReadAllText(config).Contains("hooks.state", StringComparison.Ordinal), "installing hooks does not grant trust");
        File.AppendAllText(config, "\n[hooks.state]\n" + JsonSerializer.Serialize(hookPath + ":fixture") + " = \"trusted\"\n");
        AgentPaneChecks.PressRefresh(codex.App, One<Button>(panel, "CodexConfigRefresh"));
        E2eWorkspace.Until(() => Texts(Hooks()).Contains("Installed and trusted.", StringComparison.Ordinal) && !Has(panel, "CodexConfigProblem"));
        codex.App.Click(One<Button>(Server(), "CodexCapabilityPath"));
        E2eWorkspace.Until(() => codex.App.Window.Layout.Selected(codex.App.Center)?.Path == config);
    }

    private static JsonElement Ide(string home, string workspaceRoot)
    {
        var request = Task.Run(() => CodexChecks.IdeRequest(Path.Combine(home, "ipc", "ipc.sock"), workspaceRoot));
        E2eWorkspace.Until(() => request.IsCompleted);
        return JsonSerializer.SerializeToElement(request.GetAwaiter().GetResult());
    }

    private static void DiffIdeContext(string root)
    {
        if (!Tereditor.Scintilla.ScintillaEditor.IsSupported) return;
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "plain-text-fixture\n");
        File.WriteAllText(Path.Combine(root, "README.md"), "# Diff context\n\nold context\n");
        ChangesFixture.Git(root, "init");
        ChangesFixture.Git(root, "add", "notes.txt", "README.md");
        ChangesFixture.Commit(root, "diff context fixture");
        using var codex = new Codex(root);
        var app = codex.App;
        var workspace = app.Window.WorkspaceRoot;
        var events = new List<EditorEvent>();
        using var observe = codex.Loader.Editors.On(events.Add);
        JsonElement Active() => Ide(codex.Home, workspace).GetProperty("result").GetProperty("ideContext").GetProperty("activeFile");
        void Selected(string path, string text)
        {
            E2eWorkspace.Until(() =>
            {
                var active = Active();
                return active.ValueKind == JsonValueKind.Object && active.GetProperty("path").GetString() == path &&
                    active.GetProperty("activeSelectionContent").GetString() == text;
            });
        }
        File.WriteAllText(Path.Combine(root, "notes.txt"), "selected diff context\n");
        var sourceTab = new Tereditor.UI.Docking.DockTab("diff-context-source", "Diff", "diff", "notes.txt", Scope: "uncommitted");
        app.Window.Layout.Open(sourceTab, true, app.Center);
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>()
            .Any(editor => editor.IsEffectivelyVisible && editor.Text.Contains("selected diff context", StringComparison.Ordinal)));
        var source = app.Window.GetLogicalDescendants().OfType<Tereditor.Scintilla.ScintillaEditor>()
            .First(editor => editor.IsEffectivelyVisible && editor.Text.Contains("selected diff context", StringComparison.Ordinal));
        source.Focus();
        source.SelectRange(source.Text.IndexOf("selected diff context", StringComparison.Ordinal), "selected diff context".Length);
        Selected("notes.txt", "selected diff context");
        Require(events.OfType<EditorSelectionEvent>().Last().Editor.Kind == EditorKind.Diff && source.IsReadOnly,
            "a real source diff reports selection through the shared stream without becoming editable");
        var terminal = codex.Terminal();
        terminal.FocusTerminal();
        Selected("notes.txt", "selected diff context");
        app.Window.Layout.Close(app.Center, sourceTab.Id);
        E2eWorkspace.Until(() => Active().ValueKind == JsonValueKind.Null);
        Require(events.OfType<EditorLifecycleEvent>().Any(change => change.Editor.Id == workspace + ":" + sourceTab.Id && change.Lifecycle == EditorLifecycle.Closed),
            "closing the diff drops retained IDE context through its owner lifecycle");

        File.WriteAllText(Path.Combine(root, "README.md"), "# Diff context\n\nupdated context\n");
        var renderedTab = new Tereditor.UI.Docking.DockTab("diff-context-rendered", "Diff", "diff", "README.md", Scope: "uncommitted");
        app.Window.Layout.Open(renderedTab, true, app.Center);
        E2eWorkspace.Until(() => Has(app.Window, "RenderedDiff"));
        var preview = One<MarkdownPreview>(app.Window, "RenderedDiff");
        var block = preview.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .First(text => (text.Text ?? text.Inlines?.Text ?? "").Contains("updated", StringComparison.Ordinal));
        var words = block.Text ?? block.Inlines?.Text ?? "";
        block.SelectionStart = words.IndexOf("updated", StringComparison.Ordinal);
        block.SelectionEnd = block.SelectionStart + "updated".Length;
        var renderedEvent = events.OfType<EditorSelectionEvent>().LastOrDefault();
        Require(preview.SelectedText == "updated" && preview.SelectedLines == (3, 3) &&
            renderedEvent is { Editor.Path: "README.md", Selection.Text: "updated" },
            $"rendered selection wiring: words={words}; range={block.SelectionStart}-{block.SelectionEnd}; block={block.SelectedText}; " +
            $"preview={preview.SelectedText}; lines={preview.SelectedLines}; event={renderedEvent}; active={app.Window.Layout.Selected(app.Center)}; IPC={Active()}");
        Selected("README.md", "updated");
        Require(events.OfType<EditorSelectionEvent>().Last().Selection is { StartLine: 3, StartColumn: 1, EndLine: 4, EndColumn: 1 },
            "a real rendered diff reports its modified source-block bounds");
        block.SelectionEnd = block.SelectionStart;
        Selected("README.md", "");
        app.Window.Layout.Close(app.Center, renderedTab.Id);
        E2eWorkspace.Until(() => Active().ValueKind == JsonValueKind.Null);
        Console.WriteLine("PASS Codex diff IDE context: real source/rendered selection, read-only state, terminal focus, clear and close");
    }

    private static string IdeResult(string home, string workspaceRoot)
    {
        try { return Ide(home, workspaceRoot).GetProperty("resultType").GetString()!; }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or OperationCanceledException or AggregateException) { return "unavailable"; }
    }

    // codex-ide.spec.ts. The Scintilla editor reports no selections yet (UI/Plugins/SPEC.md), so the selection enters
    // the editor-event stream the way a plugin's own document reports one.
    private static void IdeContext(string root)
    {
        using var codex = new Codex(root);
        var workspace = codex.App.Window.WorkspaceRoot;
        codex.App.Open("notes.txt", keep: true);
        var tab = codex.App.Tabs.Single(item => item.Path == "notes.txt");
        var editor = new EditorRef(workspace + ":" + tab.Id, workspace, "notes.txt", EditorKind.File, false);
        codex.Loader.Editors.Emit(new EditorSelectionEvent(editor, new EditorSelection(1, 1, 2, 1, "plain-text-fixture\n")));
        JsonElement context = default;
        E2eWorkspace.Until(() =>
        {
            try { context = Ide(codex.Home, workspace); }
            catch (Exception) { return false; }
            return context.GetProperty("resultType").GetString() == "success" &&
                context.GetProperty("result").GetProperty("ideContext").GetProperty("activeFile") is { ValueKind: JsonValueKind.Object } active &&
                active.GetProperty("activeSelectionContent").GetString()!.Contains("plain-text-fixture", StringComparison.Ordinal);
        });
        var ide = context.GetProperty("result").GetProperty("ideContext");
        Require(ide.GetProperty("openTabs")[0].GetProperty("path").GetString() == "notes.txt" && ide.GetProperty("activeFile").GetProperty("path").GetString() == "notes.txt",
            "the open file, relative to the workspace");
        var selection = ide.GetProperty("activeFile").GetProperty("selection");
        Require(selection.GetProperty("start").GetProperty("line").GetInt32() == 0 && selection.GetProperty("start").GetProperty("character").GetInt32() == 0 &&
            selection.GetProperty("end").GetProperty("line").GetInt32() == 1 && selection.GetProperty("end").GetProperty("character").GetInt32() == 0, "zero-based positions");
        Require(IdeResult(codex.Home, workspace + "-other") == "error", "a sibling directory is another workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "nested"));
        Require(Ide(codex.Home, Path.Combine(workspace, "nested")).GetProperty("result").GetProperty("ideContext").GetProperty("activeFile").GetProperty("path").GetString() ==
            Path.Combine("..", "notes.txt"), "paths are rebased onto a nested directory");

        // A second window that is active but shows no part of this workspace leaves the background window to answer.
        using (var peer = codex.App.NewWindow())
        {
            peer.Window.Activate();
            E2eWorkspace.Until(() => ReferenceEquals(codex.App.Workbench.ActiveWindow, peer.Window));
            _ = peer.Window.OpenProjectHomeAsync(codex.App.Window.ProjectRoot);
            E2eWorkspace.Until(() => peer.Window.ShowsWelcome);
            Require(Ide(codex.Home, workspace).GetProperty("result").GetProperty("ideContext").GetProperty("activeFile").GetProperty("path").GetString() == "notes.txt",
                "a background window showing the workspace answers through the unfocused fallback");
            peer.Window.Close();
        }
        codex.App.Window.Activate();

        var group = codex.App.Window.Layout.State.Groups.First(item => codex.App.Window.Layout.Tabs(item.Id).Any(tab => tab.Path == "notes.txt"));
        codex.App.Window.Layout.Close(group.Id, codex.App.Window.Layout.Tabs(group.Id).First(tab => tab.Path == "notes.txt").Id);
        E2eWorkspace.Until(() =>
        {
            try
            {
                var empty = Ide(codex.Home, workspace).GetProperty("result").GetProperty("ideContext");
                return empty.GetProperty("openTabs").GetArrayLength() == 0 && empty.GetProperty("activeFile").ValueKind == JsonValueKind.Null;
            }
            catch (Exception) { return false; }
        });
        // A selection in a plugin's own document, such as a Visualize Markdown drawing's file outside the workspace, is the active selection too.
        var drawing = Path.Combine(root, "visualize-state", "abc.md");
        codex.Loader.Editors.Emit(new EditorSelectionEvent(new EditorRef("visualize:" + workspace + ":t1", workspace, drawing, EditorKind.File, false),
            new EditorSelection(3, 1, 5, 1, "First paragraph\n")));
        E2eWorkspace.Until(() =>
        {
            try
            {
                var file = Ide(codex.Home, workspace).GetProperty("result").GetProperty("ideContext").GetProperty("activeFile");
                return file.ValueKind == JsonValueKind.Object && file.GetProperty("path").GetString() == drawing
                    && file.GetProperty("activeSelectionContent").GetString() == "First paragraph\n" && file.GetProperty("selection").GetProperty("start").GetProperty("line").GetInt32() == 2;
            }
            catch (Exception) { return false; }
        });
        codex.Enable(false);
        E2eWorkspace.Until(() => IdeResult(codex.Home, workspace) != "success");
        codex.Enable(true);
        E2eWorkspace.Until(() => IdeResult(codex.Home, workspace) == "success");
    }

    // codex-launcher.spec.ts: tereditor's added instructions have a setting and an inspectable launch source.
    private static void LaunchInstructions(string root)
    {
        using var codex = new Codex(root, enable: false);
        var argsLog = Path.Combine(root, "args.json");
        var executable = FakeExecutable(Path.Combine(root, "fixture"), new() { ArgsLog = argsLog, ReportSession = true }, out _, out _);
        codex.Settings(new { command = executable, appendSystemPrompt = true });
        // The user's own writable roots survive: the launch adds the scratch folder after them.
        Directory.CreateDirectory(codex.Home);
        File.WriteAllText(Path.Combine(codex.Home, "config.toml"), "[sandbox_workspace_write]\nwritable_roots = [\"/user/one\", \"/user/two words\"]\n");
        codex.Enable(true);
        var panel = codex.Panel();
        Require(!Has(panel, "CodexLaunchSource"), "no launch source before a session");
        E2eWorkspace.Until(() => Has(codex.App.Window, "NewCodex"));
        // The launcher reads the user's roots through the host first; a launch before that answer passes no roots override.
        E2eWorkspace.Settle(500);
        codex.App.Click(One<Button>(codex.App.Window, "NewCodex"));
        E2eWorkspace.Until(() => Args(argsLog).Length > 0);
        var args = WithoutLauncherMcp(Args(argsLog));
        var content = File.ReadAllText(CodexSystemPrompt.FilePath());
        // The session gets the file's text with the checkout and Code Intelligence sections composed for its own workspace.
        static string Shared(string text) => System.Text.RegularExpressions.Regex.Replace(text.Split("\n## Code intelligence")[0], @"\n*This session runs in [^\n]*", "");
        var launched = args.Length > 1 && args[1].StartsWith("developer_instructions=", StringComparison.Ordinal) ? JsonSerializer.Deserialize<string>(args[1]["developer_instructions=".Length..]) ?? "" : "";
        Require(args.Length == 4 && args[0] == "-c" && args[2] == "-c" && Shared(launched) == Shared(content) && (launched == content || !launched.Contains("<absolute path>", StringComparison.Ordinal)),
            "launch arguments: " + string.Join(" | ", args));
        // The agent is granted the host-side scratch directory: it exists, lies under the state directory's scratch area and is writable.
        var scratchPrefix = CodexLaunch.ScratchRootsKey + "=[\"/user/one\",\"/user/two words\",\"";
        var scratchRoot = args[3].StartsWith(scratchPrefix, StringComparison.Ordinal) && args[3].EndsWith("\"]", StringComparison.Ordinal) ? args[3][scratchPrefix.Length..^2] : "";
        Require(Directory.Exists(scratchRoot) && scratchRoot.Contains(Path.DirectorySeparatorChar + "scratch" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !scratchRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal), "the scratch grant joins the user's own writable roots, never --add-dir: " + args[3]);
        File.WriteAllText(Path.Combine(scratchRoot, "probe.md"), "x");
        Require(!Directory.Exists(Path.Combine(root, ".tereditor")), "tereditor created nothing in the project's .tereditor.");
        Require(content.Contains("`workspace_create`", StringComparison.Ordinal) && content.Contains("`description`", StringComparison.Ordinal),
            "The launch instructions direct workspace creation through the tool with a visible description.");
        Require(content.Contains("`set_title`", StringComparison.Ordinal) && content.Contains("`title`", StringComparison.Ordinal) && !content.Contains("workspace_name", StringComparison.Ordinal),
            "The launch instructions ask the agent to title its terminal, not to name its workspace.");
        Require(content.Contains("`workspace_delete`", StringComparison.Ordinal), "The launch instructions direct workspace cleanup through the tool.");
        E2eWorkspace.Until(() => Has(panel, "CodexLaunchSource"));
        Require(Equals(ToolTip.GetTip(One<Button>(panel, "CodexLaunchSource")), CodexSystemPrompt.FilePath()) &&
            !All<Control>(panel, "CodexInstructions").Any(row => Texts(row).Contains("thinkrail-prompt-codex.md", StringComparison.Ordinal)),
            "the launch file is tereditor's instructions entry, not a separate file row");
        var app = codex.App;
        var terminal = app.Window.Layout.Tabs(app.Center).Single(tab => tab.Kind == "terminal");
        // The shell may name its tab at any time, so the title is the one the tab has now.
        string Title() => app.Window.Layout.Tabs(app.Center).Single(tab => tab.Id == terminal.Id).Title;
        _ = app.Workbench.State.ChangeAsync(HostStateChange.TitleTerminal(new Tereditor.Plugins.Api.TerminalRef(app.Root, terminal.Id), "Named later"));
        E2eWorkspace.Until(() => Title() == "Named later");
        app.Window.Layout.Open(new("file:notes.txt", "notes.txt", "file", "notes.txt"), true, app.Center);
        E2eWorkspace.Until(() => !Has(panel, "CodexLaunchSource"));
        app.Window.Layout.GroupTabs(app.Center, terminal.Id, "file:notes.txt", "horizontal");
        app.Window.Layout.Select(app.Center, "file:notes.txt");
        E2eWorkspace.Until(() => Has(panel, "CodexLaunchSource") &&
            One<TextBlock>(panel, "CodexConfigScopeHeading").Text == "Context of Codex in tab “" + Title() + "”");
        Require(app.Window.Layout.Selected(app.Center)?.Id == "file:notes.txt", "Codex context follows a visible terminal beside the selected editor.");
        AgentPaneChecks.RefreshSharesTitle(panel, "CodexConfigScope", "CodexConfigRefresh");
        File.WriteAllText(Path.Combine(app.Root, "other.txt"), "another editor");
        app.Window.Layout.Open(new("file:other.txt", "other.txt", "file", "other.txt"), true, app.Center);
        E2eWorkspace.Until(() => !Has(panel, "CodexLaunchSource"));
        app.Window.Layout.Select(app.Center, "file:notes.txt");
        E2eWorkspace.Until(() => Has(panel, "CodexLaunchSource"));
    }

    private static string[] Args(string log) => File.Exists(log) && File.ReadAllText(log) is { Length: > 0 } text ? JsonSerializer.Deserialize<string[]>(text)! : [];

    private static string[] WithoutLauncherMcp(string[] args)
    {
        // With the shared-daemon setting off (the default) every launch starts standalone.
        if (args.Length > 0 && args[0] == "--no-daemon") args = args[1..];
        string[] tools = ["set_title", "blueprint_check", "lsp_navigate", "lsp_diagnostics", "lsp_status", "lsp_code_actions", "lsp_rename", "lsp_format", "context_search", "context_status", "context_index"];
        var count = 2 + tools.Length * 2;
        Require(args.Length >= count && args[0] == "-c" && args[1].StartsWith("mcp_servers.tereditor.url=", StringComparison.Ordinal),
            "launcher MCP URL: " + string.Join(" | ", args));
        for (var index = 0; index < tools.Length; index++)
            Require(args[2 + index * 2] == "-c" && args[3 + index * 2] == $"mcp_servers.tereditor.tools.{tools[index]}.approval_mode=\"approve\"",
                "launcher always allows " + tools[index]);
        return args[count..];
    }

    // codex-launcher.spec.ts. tereditor's Start work dialog takes neither a prompt nor a model, so its case is the
    // registered launcher's command, read from the registry.
    private static void Launcher(string root)
    {
        using var codex = new Codex(root, enable: false);
        var argsLog = Path.Combine(root, "fixture", "args.json");
        var models = JsonSerializer.SerializeToElement(new object[]
        {
            new { model = "gpt-6-astra", displayName = "GPT-6 Astra" }, new { model = "gpt-5.6-sol", displayName = "GPT-5.6 Sol" },
            new { model = "gpt-5.6-terra", displayName = "GPT-5.6 Terra" }, new { model = "gpt-5.6-luna", displayName = "GPT-5.6 Luna" }
        });
        var executable = FakeExecutable(Path.Combine(root, "fixture"), new() { Models = models, ArgsLog = argsLog }, out _, out _);
        Require(!Has(codex.App.Window, "NewCodex"), "no launcher while Codex is off");
        codex.Settings(new { command = executable, appendSystemPrompt = false });
        codex.Enable(true);
        var app = codex.App;

        void Launch(Action start, params string[] expected)
        {
            File.Delete(argsLog);
            start();
            try { E2eWorkspace.Until(() => Args(argsLog).Length > 0); }
            catch (InvalidOperationException error)
            {
                var command = app.Workbench.State.Current.PluginSettings.GetValueOrDefault(CodexManifest.Id);
                throw new InvalidOperationException("Codex fixture launch did not report arguments: " + command.GetRawText(), error);
            }
            var args = WithoutLauncherMcp(Args(argsLog));
            Require(args.SequenceEqual(expected), "launch arguments: " + string.Join(" ", args));
            // The fixture exits after it logs its arguments, but not at once; closing a terminal while it still runs asks first.
            E2eWorkspace.Until(() =>
            {
                var checks = TerminalsE2E.TerminalTabs(app).Select(tab => TerminalsE2E.View(app, tab).IsBusyAsync().AsTask()).ToArray();
                E2eWorkspace.Until(() => checks.All(check => check.IsCompleted));
                return checks.All(check => !check.Result);
            }, "the Codex fixture's process has exited");
            // Closing a live terminal resolves asynchronously and ignores closes asked meanwhile, so ask until none remain.
            E2eWorkspace.Until(() =>
            {
                var open = app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)
                    .Where(tab => tab.Kind == "terminal").Select(tab => (Group: group.Id, Tab: tab.Id))).ToArray();
                foreach (var (group, tab) in open) app.Window.Layout.Close(group, tab);
                return open.Length == 0 && Has(app.Window, "NewCodex");
            });
        }
        void Menu(string preset)
        {
            var button = One<Button>(app.Window, "NewCodex");
            app.Click(button, mouseButton: Avalonia.Input.MouseButton.Right);
            var menu = button.ContextMenu!;
            E2eWorkspace.Until(() => menu.IsOpen);
            app.Click(menu.Items.OfType<MenuItem>().Single(item => item.Name == "CodexLaunch_" + preset), freshGesture: false);
        }

        E2eWorkspace.Until(() => Has(app.Window, "NewCodex"));
        Launch(() => app.Click(One<Button>(app.Window, "NewCodex")));
        E2eWorkspace.Until(() => codex.Loader.Registry.Active.Contains(CodexManifest.Id));
        // The model catalog arrives from the host after the plugin is active, and the menu is built from what is there when it opens.
        var launcher = codex.Loader.Registry.LauncherList.Single(item => item.Id == CodexManifest.Id);
        E2eWorkspace.Until(() => launcher.Models!().Count == 4);
        var launcherButton = One<Button>(app.Window, "NewCodex");
        app.Click(launcherButton, mouseButton: Avalonia.Input.MouseButton.Right);
        E2eWorkspace.Until(() => launcherButton.ContextMenu!.IsOpen);
        var labels = launcherButton.ContextMenu!.Items.OfType<MenuItem>().Where(item => item.Name!.StartsWith("CodexLaunch_model-", StringComparison.Ordinal))
            .Select(item => (string)item.Header!).ToArray();
        Require(labels.SequenceEqual(["GPT-6 Astra", "GPT-5.6 Sol", "GPT-5.6 Terra", "GPT-5.6 Luna"]), "the catalog's models: " + string.Join(",", labels));
        ActionIconChecks.RequireLauncherMenu(launcherButton.ContextMenu, "Codex", "CodexLaunch_resume-last", "CodexLaunch_resume", "CodexLaunch_fork");
        launcherButton.ContextMenu.Close();
        Launch(() => Menu("model-gpt-6-astra"), "--model", "gpt-6-astra");

        Window CustomArguments()
        {
            Menu("custom");
            E2eWorkspace.Until(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(window => Equals(window.Tag, "CodexCustomLaunch")));
            return Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Single(window => Equals(window.Tag, "CodexCustomLaunch"));
        }
        const string customArguments = "--model custom-model --add-dir '../other project'";
        Launch(() =>
        {
            var dialog = CustomArguments();
            One<TextBox>(dialog, "CodexCustomArguments").Text = customArguments;
            app.Click(One<Button>(dialog, "CodexCustomStart"), freshGesture: false);
        }, "--model", "custom-model", "--add-dir", "../other project");
        File.Delete(argsLog);
        var cancelled = CustomArguments();
        Require(One<TextBox>(cancelled, "CodexCustomArguments").Text == customArguments, "Custom launch remembers the last submitted arguments.");
        One<TextBox>(cancelled, "CodexCustomArguments").Text = "--model canceled";
        app.Click(One<Button>(cancelled, "CodexCustomCancel"), freshGesture: false);
        E2eWorkspace.Settle();
        Require(!File.Exists(argsLog) && !app.Window.Layout.State.Groups.Any(group => app.Window.Layout.Tabs(group.Id).Any(tab => tab.Kind == "terminal")),
            "Canceling custom arguments starts no terminal.");
        var reopened = CustomArguments();
        Require(One<TextBox>(reopened, "CodexCustomArguments").Text == customArguments, "Canceled edits do not replace the last submitted arguments.");
        reopened.Dismiss();

        // Start work: the launcher's command with a picked model, the saved permissions and the prompt.
        codex.Settings(new { permissionMode = "full-auto" });
        var firstIcon = (ContentControl)launcher.CreateIcon!(14, Ui.Accent);
        var secondIcon = (ContentControl)launcher.CreateIcon!(20, Ui.TextBrush);
        Require(!ReferenceEquals(firstIcon, secondIcon) && firstIcon.Width == 14 && secondIcon.Width == 20,
            "the launcher icon factory returns fresh controls at the requested sizes");
        E2eWorkspace.Until(() => firstIcon.Content is SvgAsset && secondIcon.Content is SvgAsset);
        Require(launcher.Models!().Select(model => model.Id).SequenceEqual(["gpt-6-astra", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna"]), "the launcher's models");
        Require(launcher.TerminalCommand(new() { Model = "gpt-5.6-sol", InitialPrompt = "probe the build" }) ==
            $"{CodexLaunch.UiLaunchPrefix} {executable} --no-daemon {CodexLaunch.McpOverride} --model gpt-5.6-sol --sandbox workspace-write --ask-for-approval on-request 'probe the build'", "Start work with a model");
        Require(launcher.TerminalCommand(new() { InitialPrompt = "probe the build" }) ==
            $"{CodexLaunch.UiLaunchPrefix} {executable} --no-daemon {CodexLaunch.McpOverride} --sandbox workspace-write --ask-for-approval on-request 'probe the build'", "Start work with the default model");

        // Settings persist the default permissions; a menu permission preset overrides them for one launch.
        codex.Settings(new { permissionMode = "default" });
        app.Window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any());
        var settings = app.Window.OpenSettingsViews.Single();
        E2eWorkspace.Until(() => Has(settings, "Settings_plugin_codex_codex"));
        settings.ShowSection("plugin:codex:codex");
        var ide = One<CheckBox>(settings, "CodexIdeContextToggle");
        Require(ide.IsChecked == false, "IDE context starts off");
        app.Click(ide, freshGesture: false);
        E2eWorkspace.Until(() => codex.App.Workbench.State.Current.PluginSettings[CodexManifest.Id].TryGetProperty("ideContext", out var value) && value.GetBoolean());
        var section = One<StackPanel>(settings, "SettingsCodex");
        var parent = (ContentControl)section.Parent!;
        parent.Content = null;
        codex.Settings(new { ideContext = false });
        parent.Content = section;
        E2eWorkspace.Until(() => ide.IsChecked == false);
        codex.Settings(new { ideContext = true });
        E2eWorkspace.Until(() => ide.IsChecked == true);
        var picker = One<ComboBox>(settings, "CodexPermissionMode");
        var defaultModel = One<TextBox>(settings, "CodexDefaultModel");
        defaultModel.Text = "gpt-5.6-sol";
        defaultModel.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings[CodexManifest.Id].TryGetProperty("model", out var value) && value.GetString() == "gpt-5.6-sol");
        var defaultEffort = One<ComboBox>(settings, "CodexDefaultEffort");
        defaultEffort.SelectedItem = defaultEffort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "high"));
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings[CodexManifest.Id].TryGetProperty("effort", out var value) && value.GetString() == "high");
        defaultModel.Text = "";
        defaultModel.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings[CodexManifest.Id].GetProperty("model").GetString() == "");
        defaultEffort.SelectedItem = defaultEffort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, ""));
        E2eWorkspace.Until(() => app.Workbench.State.Current.PluginSettings[CodexManifest.Id].GetProperty("effort").GetString() == "");
        E2eWorkspace.Until(() => string.IsNullOrEmpty(defaultModel.Text) && Equals((defaultEffort.SelectedItem as ComboBoxItem)?.Tag, ""));
        Require((picker.SelectedItem as ComboBoxItem)?.Content as string == "Use Codex configuration", "the default mode");
        app.Click(picker, freshGesture: false);
        E2eWorkspace.Until(() => picker.IsDropDownOpen);
        app.Click(picker.Items.OfType<ComboBoxItem>().Single(item => item.Name == "CodexPermissionMode_sandbox-danger-full-access"), freshGesture: false);
        E2eWorkspace.Until(() => codex.App.Workbench.State.Current.PluginSettings[CodexManifest.Id].TryGetProperty("permissionMode", out var value) &&
            value.GetString() == "sandbox-danger-full-access");
        Require((picker.SelectedItem as ComboBoxItem)?.Content as string == "Sandbox: danger-full-access", "the picker shows the saved mode");
        Require(!settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name is "CodexSystemPromptEdit" or "CodexSystemPromptReset"),
            "settings offer no way to edit tereditor's instructions");
        app.Window.OpenSettingsViews.Single().Close();
        E2eWorkspace.Until(() => !app.Window.OpenSettingsViews.Any());
        E2eWorkspace.Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());
        Launch(() => app.Click(One<Button>(app.Window, "NewCodex")), "-s", "danger-full-access");
        Launch(() => Menu("sandbox-read-only"), "-s", "read-only");
        codex.Settings(new { ideContext = false, permissionMode = "default" });
        codex.Settings(new { model = "gpt-5.6-sol", effort = "high" });
        Launch(() => app.Click(One<Button>(app.Window, "NewCodex")), "--model", "gpt-5.6-sol", "-c", "model_reasoning_effort=\"high\"");
        Launch(() => Menu("model-gpt-6-astra"), "-c", "model_reasoning_effort=\"high\"", "--model", "gpt-6-astra");
        Require(launcher.TerminalCommand(new() { Model = "gpt-6-astra" }).Contains("--model gpt-6-astra -c 'model_reasoning_effort=\"high\"'", StringComparison.Ordinal),
            "a generic launcher choice overrides the default model while retaining default effort");
    }

    private static string ScreenOf(HostTerminal terminal)
    {
        Dispatcher.UIThread.RunJobs();
        return terminal.Text;
    }

    private static string Self()
    {
        var self = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(self) == "dotnet" ? $"'{self}' '{typeof(CodexE2E).Assembly.Location}'" : $"'{self}'";
    }

    // codex-model-picker.spec.ts
    private static void ModelPicker(string root)
    {
        using var codex = new Codex(root, enable: false);
        var models = JsonSerializer.SerializeToElement(new object[]
        {
            new { model = "gpt-6-astra", displayName = "GPT-6 Astra" }, new { model = "gpt-5.6-sol", displayName = "GPT-5.6 Sol" },
            new { model = "gpt-5.6-terra", displayName = "GPT-5.6 Terra" }, new { model = "gpt-5.6-luna", displayName = "GPT-5.6 Luna" }
        });
        var executable = FakeExecutable(Path.Combine(root, "fixture"), new() { Models = models }, out _, out _);
        codex.Settings(new { command = executable });
        codex.Enable(true);
        var terminal = codex.Terminal();
        codex.Hook(terminal, new { hook_event_name = "SessionStart", session_id = "codex-model-test", model = "gpt-5.6-luna" });
        Button? Find(string kind) => codex.App.Window.GetLogicalDescendants().OfType<Button>().SingleOrDefault(item => item.Name == "TerminalAgentFact_" + kind && item.IsEffectivelyVisible);
        Button Chip() => Find("model")!;
        E2eWorkspace.Until(() => Find("model") is { } model && Texts(model).Trim() == "gpt-5.6-luna");
        Require(Find("effort") is null, "model and effort are one chip, never two");
        codex.Hook(terminal, new { hook_event_name = "PostToolUse", session_id = "codex-model-test", reasoning_effort = "high" });
        E2eWorkspace.Until(() => Texts(Chip()).Trim() == "gpt-5.6-luna \u00b7 high");
        Require(Find("effort") is null, "still one chip once an effort is reported");
        Require((ToolTip.GetTip(Chip()) as string) is { } tip && tip.Contains("Change model and effort (/model)", StringComparison.Ordinal) &&
            tip.Contains("as last reported by Codex's hooks", StringComparison.Ordinal), "the chip says what a click does and that it is not a live read");
        Require(Chip().GetLogicalAncestors().Any(ancestor => ancestor.GetType().Name == "CodexTerminalRow"), "the accessory row is a compiled frame");

        // The strip's gear lists the row's chip kinds, and the shared setting hides one in the real workbench.
        var view = Chip().GetLogicalAncestors().OfType<Tereditor.UI.Terminal.TerminalView>().First();
        E2eWorkspace.Until(() => view.ChipSettings.IsVisible);
        Require(new[] { "model", "usage", "plan", "ide", "attach" }.All(id => view.ChipKinds().Any(kind => kind.Id == id)), "the gear lists every Codex chip kind");
        var codexLink = ((Panel)view.BuildChipMenu()).Children.OfType<Button>().Single(item => item.Name == "TerminalChipSettingsLink");
        codexLink.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        E2eWorkspace.Until(() => codex.App.Window.OpenSettingsViews.Any());
        Require(Texts(codexLink).Trim() == "Open Codex settings" && codex.App.Window.OpenSettingsViews.Single().Section == "plugin:codex:codex",
            "the chip menu's link opens Codex's own Settings page");
        codex.App.Window.OpenSettingsViews.Single().Close();
        _ = codex.App.Workbench.State.ChangeAsync(HostStateChange.Setting("terminal-hidden-chips", "model"));
        E2eWorkspace.Until(() => Find("model") is null);
        _ = codex.App.Workbench.State.ChangeAsync(HostStateChange.Setting("terminal-hidden-chips", ""));
        E2eWorkspace.Until(() => Find("model") is not null);

        terminal.Run($"stty raw -echo; {Self()} --fake-codex-input; stty sane");
        E2eWorkspace.Until(() => ScreenOf(terminal).Contains("codex command input ready", StringComparison.Ordinal));
        // The PostToolUse above left Codex working, which disables the chip; the fixture reports its own session (idle)
        // only after it prints, so a click must wait for that report.
        E2eWorkspace.Until(() => Chip().IsEnabled);
        var chip = Chip();
        Require(chip.ContextMenu is null, "the chip has no menu: Codex's own picker does the choosing");
        codex.App.Click(chip);
        E2eWorkspace.Until(() => ScreenOf(terminal).Contains("SUBMITTED 1: \"/model\"", StringComparison.Ordinal));
        E2eWorkspace.Settle(400);
        Require(!ScreenOf(terminal).Contains("SUBMITTED 2", StringComparison.Ordinal) && Texts(Chip()).Trim() == "gpt-5.6-luna \u00b7 high",
            "one click types /model once and the chip keeps the reported model and effort");
    }

    // codex-status.spec.ts. tereditor does not adopt terminal titles, so the title half of the action-required case,
    // and the remount half of the IDE chip case (a terminal's body survives tab switches), have no counterpart.
    private static void Status(string root)
    {
        using var codex = new Codex(root);
        var app = codex.App;

        // IDE chips submit commands separately from text.
        var terminal = codex.Terminal();
        terminal.Run($"stty raw -echo; {Self()} --fake-codex-input; stty sane");
        E2eWorkspace.Until(() => ScreenOf(terminal).Contains("codex command input ready", StringComparison.Ordinal));
        Button Ide() => app.Window.GetLogicalDescendants().OfType<Button>().Single(item => item.Name == "TerminalIdeContextToggle" && item.IsEffectivelyVisible);
        E2eWorkspace.Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(item => item.Name == "TerminalIdeContextToggle" && item.IsEffectivelyVisible));
        Require(Equals(Ide().Tag, false), "IDE context starts off");
        app.Click(Ide(), twice: true);
        E2eWorkspace.Until(() => ScreenOf(terminal).Contains("SUBMITTED 1: \"/ide on\"", StringComparison.Ordinal));
        E2eWorkspace.Until(() => Equals(Ide().Tag, true));
        E2eWorkspace.Settle(400);
        Require(!ScreenOf(terminal).Contains("SUBMITTED 2", StringComparison.Ordinal), "a click while the command is sent is ignored");
        app.Click(Ide());
        E2eWorkspace.Until(() => ScreenOf(terminal).Contains("SUBMITTED 2: \"/ide off\"", StringComparison.Ordinal));
        E2eWorkspace.Until(() => Equals(Ide().Tag, false));
        terminal.Send("\x03");

        // Action required is accessible on the single tab in Projects.
        var blocked = codex.Terminal();
        codex.Hook(blocked, new { hook_event_name = "PermissionRequest", session_id = "codex-status-test" });
        Control[] Badges() => [.. app.Window.GetLogicalDescendants().OfType<Control>().Where(item => item.Name == "TerminalCodexStatus" && item.IsEffectivelyVisible)];
        E2eWorkspace.Until(() => Badges() is { Length: 1 } badges && badges.All(badge => Equals(badge.Tag, "blocked")));
        Require(Badges().All(badge => Equals(ToolTip.GetTip(badge), "Codex: Action required") && Avalonia.Automation.AutomationProperties.GetName(badge) == "Codex: Action required"),
            "the Projects tab badge names the status");
        codex.Hook(blocked, new { hook_event_name = "PostToolUse", session_id = "codex-status-test" });
        E2eWorkspace.Until(() => Badges() is { Length: 1 } badges && badges.All(badge => Equals(badge.Tag, "running")));

        // A Codex terminal shows its session's token totals and plan from its rollout.
        var rollout = Path.Combine(root, "rollout.jsonl");
        File.WriteAllText(rollout, string.Concat(new object[]
        {
            new { type = "response_item", payload = new { type = "function_call", name = "update_plan",
                arguments = JsonSerializer.Serialize(new { plan = new object[] { new { step = "Read the code", status = "completed" }, new { step = "Fix it", status = "in_progress" } } }) } },
            new { type = "event_msg", payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = 23_611, cached_input_tokens = 11_008, cache_write_input_tokens = 0, output_tokens = 33 } } } }
        }.Select(line => JsonSerializer.Serialize(line) + "\n")));
        codex.Hook(blocked, new { hook_event_name = "PostToolUse", session_id = "codex-usage-test", transcript_path = rollout });
        Control? Usage() => app.Window.GetLogicalDescendants().OfType<Control>().SingleOrDefault(item => item.Name == "TerminalAgentFact_usage" && item.IsEffectivelyVisible);
        E2eWorkspace.Until(() => Usage() is { } usage && Texts(usage) == "↑13k · ↓33 · R11k");
        Require((ToolTip.GetTip(Usage()!) as string)?.Contains("Tokens this Codex session has spent", StringComparison.Ordinal) == true, "the totals explain themselves");
        var toggle = app.Window.GetLogicalDescendants().OfType<Button>().Single(item => item.Name == "TerminalPlanToggle" && item.IsEffectivelyVisible);
        Require(Texts(toggle) == "1/2", "the plan's progress");
        app.Click(toggle);
        var plan = (Flyout)toggle.Flyout!;
        E2eWorkspace.Until(() => plan.IsOpen);
        Require((ToolTip.GetTip(toggle) as string)?.StartsWith("Hide", StringComparison.Ordinal) == true, "an open plan offers to hide itself");
        var steps = ((Control)plan.Content!).GetLogicalDescendants().OfType<Control>().Where(item => item.Name == "TerminalPlanItem").Select(Texts).ToArray();
        Require(steps.SequenceEqual(["Read the code", "Fix it"]), "the plan's steps: " + string.Join(",", steps));
        toggle.Focus();
        plan.Hide();
        E2eWorkspace.Until(() => !plan.IsOpen);
        Require((ToolTip.GetTip(toggle) as string)?.StartsWith("Show", StringComparison.Ordinal) == true, "a closed plan offers to show itself");
        Require(toggle.IsFocused, "closing the plan returns focus to its toggle");
    }
}