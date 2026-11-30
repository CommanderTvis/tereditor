using System.Reflection;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

/// <summary>
/// The chips under a chat's input, per agent (<c>--chat-chips</c>): each agent's popup lists only the chips its chats can show, a chip it does not
/// declare never shows, and each agent keeps its own choice in its plugin's settings, which the host stores and broadcasts to every chat of
/// that agent (ACP: one choice per configured agent).
/// </summary>
internal static partial class ClaudeChatUiChecks
{
    internal static void RunChips(string root)
    {
        T(nameof(ChipsPerAgent), ChipsPerAgent);
        T(nameof(AcpChipsFollowLateAgent), AcpChipsFollowLateAgent);
        T(nameof(ChipChoiceWritesItsMemberAlone), ChipChoiceWritesItsMemberAlone);
        T(nameof(ChipChoicesInHostState), () => ChipChoicesInHostState(root));
        Console.WriteLine("PASS chat chips per agent");
    }

    private static readonly string[] PiChips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Context, ChatChips.Usage];
    private static readonly string[] AcpChips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Mode, ChatChips.Context, ChatChips.Usage];

    private static bool Shows(ChatView view, string name) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);

    private static List<string> PopupToggles(ChatView view, Window window)
    {
        var gear = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatChipSettings");
        gear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Frame(window); Frame(window);
        var flyout = view.ChipSettingsFlyout ?? throw new InvalidOperationException("The gear opened no chip popup.");
        var names = ((Control)flyout.Content!).GetLogicalDescendants().OfType<CheckBox>().Select(box => box.Name!["ChatChipToggle_".Length..]).ToList();
        flyout.Hide();
        Frame(window);
        return names;
    }

    // A Pi or ACP chat offers toggles only for chips that can show there, and never shows Claude's launch facts or (Pi) a mode picker, even with
    // every chip turned on and a header that carries them.
    private static void ChipsPerAgent()
    {
        var header = new ChatHeader(ChatStatus.Idle)
        {
            Model = "m",
            PermissionMode = "default",
            Cwd = "/work/project",
            Advisor = "opus",
            Chrome = true,
            PermissionModes = [new ChatMode("default", "Ask", ""), new ChatMode("auto", "Auto", "")],
            Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 }
        };
        void Expect(ChatAgent agent, string[] offered, bool modePicker)
        {
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
            var choices = ChatChipChoices.InMemory();
            _ = choices.SaveAsync(Workspace, Chat, []);
            var view = new ChatView(new ChatEnvironment(chat, agent) { ChipChoices = choices }, Workspace, Chat);
            var window = new Window { Width = 1400, Height = 700, Content = view, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window); Frame(window);
                var toggles = PopupToggles(view, window);
                Require(toggles.SequenceEqual(offered), $"{agent.Name}: the chip popup lists {string.Join(",", offered)}, not {string.Join(",", toggles)}.");
                var advisor = offered.Contains(ChatChips.Advisor);
                Require(Shows(view, "TerminalAgentFact_advisor") == advisor && Shows(view, "TerminalAgentFact_chrome") == offered.Contains(ChatChips.Chrome),
                    $"{agent.Name}: the advisor and Chrome facts show only where the agent declares them.");
                Require(Shows(view, "TerminalAgentFact_permission") == modePicker, $"{agent.Name}: the mode picker shows only where the agent declares it.");
                Require(Shows(view, "TerminalAgentFact_cwd") && Shows(view, "TerminalIdeContextToggle") && Shows(view, "TerminalAttachFile"), $"{agent.Name}: the declared chips the user turned on show.");
                // A chip the agent does not declare cannot be turned on.
                view.SetChipShown(ChatChips.Chrome, true);
                Frame(window);
                Require(Shows(view, "TerminalAgentFact_chrome") == offered.Contains(ChatChips.Chrome), $"{agent.Name}: an undeclared chip stays off.");
            }
            finally { window.Close(); }
        }
        Expect(TestAgent, [.. ChatChips.All], true);
        Expect(PiChat.Agent, PiChips, false);
        Expect(AcpChat.Agent, AcpChips, true);
        Console.WriteLine("PASS chat chips per agent: each popup lists only the chips its agent can show");
    }

    // An ACP chat whose agent this client does not know yet (a restored tab, or one started elsewhere) shows the defaults, asks the host, and then
    // follows that agent's own choice; a save never lands under another agent.
    private static void AcpChipsFollowLateAgent()
    {
        var settings = new AcpSettings { ChatHiddenChips = new Dictionary<string, IReadOnlyList<string>> { ["Gemini.CLI_2"] = [ChatChips.Usage], ["junie"] = [ChatChips.Environment] } };
        var asked = 0;
        var writes = new List<string>();
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.Settings): return settings;
                case nameof(IPluginUIContext.UpdateSettingsAsync):
                    var written = PluginJson.SerializeToElement((System.Text.Json.Nodes.JsonObject)args![0]!);
                    writes.Add(string.Join(",", written.EnumerateObject().Select(member => member.Name)));
                    settings = settings with { ChatHiddenChips = PluginJson.Convert<AcpSettings>(written).ChatHiddenChips };
                    return ValueTask.CompletedTask;
                case nameof(IPluginUIContext.RequestAsync):
                    Interlocked.Increment(ref asked);
                    return Activator.CreateInstance(method.ReturnType, new AcpChatAgents(new Dictionary<string, string> { [Chat] = "Gemini.CLI_2" }));
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        var icons = new AcpTabIcons();
        var agent = AcpChat.For(new AcpChipChoices(context, icons));
        var header = new ChatHeader(ChatStatus.Idle) { Model = "m", Cwd = "/work/project", Usage = new ChatUsage { Input = 1200, Output = 300 } };
        var chat = new FakeChat { Header = header };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
        var view = new ChatView(new ChatEnvironment(chat, agent) { ChipChoices = agent.ChipChoices! }, Workspace, Chat);
        var window = new Window { Width = 1400, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window);
            E2eWorkspace.Until(() => icons.AgentOf(Workspace, Chat) == "Gemini.CLI_2");
            Frame(window); Frame(window);
            Require(asked == 1, $"The chat asked the host for its agent once ({asked}).");
            Require(Shows(view, "TerminalAgentFact_cwd") && !view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "ChatHint" && text.IsVisible),
                "Once the host names the agent, the chat follows that agent's choice (gemini shows the folder and hides the spending).");
            view.SetChipShown(ChatChips.Ide, false);
            Frame(window);
            Require(settings.ChatHiddenChips["Gemini.CLI_2"].SequenceEqual([ChatChips.Usage, ChatChips.Ide]) && settings.ChatHiddenChips["junie"].SequenceEqual([ChatChips.Environment]),
                "A toggle changes that agent's choice and keeps the other agent's.");
            Require(writes.SequenceEqual([ChatChips.SettingsMember]), $"A toggle writes the chip member alone: {string.Join(" / ", writes)}.");
            Require(!Shows(view, "TerminalIdeContextToggle"), "The toggle applies at once.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS ACP chips: a chat whose agent arrives late follows that agent's choice");
    }

    // A Claude or Pi toggle sends only the chip member, so it cannot put back another client's older command, model or mode.
    private static void ChipChoiceWritesItsMemberAlone()
    {
        _ = ClaudeCodeContract.Contract; _ = PiContract.Contract;
        static List<string> Writes<TSettings>(TSettings settings, Func<IPluginUIContext, ChatAgent> agent) where TSettings : class
        {
            var writes = new List<string>();
            var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)context).Handle = (method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IPluginUIContext.Settings): return settings;
                    case nameof(IPluginUIContext.UpdateSettingsAsync):
                        var written = PluginJson.SerializeToElement((System.Text.Json.Nodes.JsonObject)args![0]!);
                        writes.Add(string.Join(",", written.EnumerateObject().Select(member => member.Name + "=" + member.Value.GetRawText())));
                        return ValueTask.CompletedTask;
                }
                if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
                return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
            };
            agent(context).ChipChoices!.SaveAsync(Workspace, Chat, [ChatChips.Usage]).GetAwaiter().GetResult();
            return writes;
        }
        var expected = $"{ChatChips.SettingsMember}=[\"{ChatChips.Usage}\"]";
        var claude = Writes(new ClaudeCodeSettings { Command = "/opt/claude", Model = "opus" }, ClaudeChat.Agent);
        var pi = Writes(new PiSettings { Command = "/opt/pi", Model = "anthropic/x" }, PiChat.For);
        Require(claude.SequenceEqual([expected]) && pi.SequenceEqual([expected]), $"A toggle writes the chip member alone: Claude {string.Join(" / ", claude)}, Pi {string.Join(" / ", pi)}.");
        Console.WriteLine("PASS chat chips: a toggle writes the chip member alone");
    }

    // The choices live in each agent plugin's settings in host state: a toggle in a Pi chat changes Pi's namespace alone and reaches another open
    // Pi chat through the host's broadcast; Claude and each ACP agent keep their own.
    private static void ChipChoicesInHostState(string root)
    {
        _ = ClaudeCodeContract.Contract; _ = PiContract.Contract; _ = AcpContract.Contract;
        using var app = new E2eWorkspace(Path.Combine(root, "chat-chips"), openFiles: false);
        var loader = app.Workbench.PluginLoader!;
        PluginUIContext Context(string id)
        {
            var entry = loader.Registry.Entry(id) ?? throw new InvalidOperationException($"No roster entry for {id}.");
            return new PluginUIContext(loader, entry, new PluginActivation(entry));
        }
        var claude = Context(ClaudeCodeContract.Id);
        var pi = Context(PiManifest.Id);
        var acp = Context(AcpManifest.Id);
        JsonElement? Space(string id) => app.Workbench.State.Current.PluginSettings.TryGetValue(id, out var space) ? space : null;
        bool Holds(string id, string member) => Space(id) is { ValueKind: JsonValueKind.Object } space && space.TryGetProperty(member, out _);
        string[]? Stored(string id) => Space(id) is { ValueKind: JsonValueKind.Object } space && space.TryGetProperty("chatHiddenChips", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(item => item.GetString()!)] : null;
        var commandBefore = claude.Settings<ClaudeCodeSettings>().Command;
        // Pi and ACP run, so the host checks each write against the plugin's settings type as it does in a real chat; ACP's host knows no chats here.
        _ = app.Workbench.State.ChangeAsync(Tereditor.Host.Abstractions.HostStateChange.PluginEnabled(PiManifest.Id, true), Tereditor.Host.Abstractions.HostStateChange.PluginEnabled(AcpManifest.Id, true));
        E2eWorkspace.Until(() => app.Workbench.PluginRegistry.Active.Contains(PiManifest.Id) && app.Workbench.PluginRegistry.Active.Contains(AcpManifest.Id));

        var icons = new AcpTabIcons();
        icons.SetAgent(app.Root, "acp-junie", "junie");
        icons.SetAgent(app.Root, "acp-gemini", "Gemini.CLI_2");
        var notes = new List<string>();
        var header = new ChatHeader(ChatStatus.Idle) { Model = "m", PermissionMode = "default", Cwd = app.Root, Usage = new ChatUsage { Input = 1200, Output = 300 } };
        ChatView View(IPluginUIContext context, ChatAgent agent, string chatId)
        {
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(app.Root, chatId, header));
            var env = ChatDocuments.Environment(context, chat, agent, (_, _) => Task.FromResult(""), app.Root, new ChatDocuments.SelectionSource()) with
            {
                Notify = (_, title, text) => notes.Add(title + ": " + text)
            };
            return new ChatView(env, app.Root, chatId);
        }
        var piOne = View(pi, PiChat.For(pi), "pi-1");
        var piTwo = View(pi, PiChat.For(pi), "pi-2");
        var claudeView = View(claude, ClaudeChat.Agent(claude), "claude-1");
        var acpAgent = AcpChat.For(new AcpChipChoices(acp, icons));
        var junie = View(acp, acpAgent, "acp-junie");
        var gemini = View(acp, acpAgent, "acp-gemini");
        var stranger = View(acp, acpAgent, "acp-unknown");
        var panel = new StackPanel();
        foreach (var view in new[] { piOne, piTwo, claudeView, junie, gemini, stranger }) panel.Children.Add(view);
        var window = new Window { Width = 1400, Height = 2400, Content = new ScrollViewer { Content = panel }, Background = Ui.Surface };
        window.Show();
        try
        {
            void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Pump();
            Require(new[] { piOne, piTwo, claudeView, junie, gemini, stranger }.All(view => !Shows(view, "TerminalAgentFact_cwd")), "Every agent starts from the defaults: no folder chip.");

            piOne.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => Stored(PiManifest.Id) is { } hidden && !hidden.Contains(ChatChips.Cwd));
            E2eWorkspace.Until(() => Shows(piTwo, "TerminalAgentFact_cwd"));
            Require(Shows(piOne, "TerminalAgentFact_cwd"), "The Pi chat that toggled shows its folder chip.");
            Require(!Holds(ClaudeCodeContract.Id, "chatHiddenChips") && !Shows(claudeView, "TerminalAgentFact_cwd"), "A Pi toggle leaves Claude's choice alone.");

            claudeView.SetChipShown(ChatChips.Chrome, false);
            claudeView.SetChipShown(ChatChips.Usage, true);
            E2eWorkspace.Until(() => Stored(ClaudeCodeContract.Id) is { } hidden && hidden.Contains(ChatChips.Chrome) && !hidden.Contains(ChatChips.Usage));
            Require(claude.Settings<ClaudeCodeSettings>().Command == commandBefore, "A Claude toggle keeps the Claude settings it did not touch.");
            Require(Stored(PiManifest.Id) is { } piHidden && !piHidden.Contains(ChatChips.Chrome) && piHidden.Contains(ChatChips.Usage), "A Claude toggle leaves Pi's choice alone.");

            junie.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => acp.Settings<AcpSettings>().ChatHiddenChips.TryGetValue("junie", out var hidden) && !hidden.Contains(ChatChips.Cwd));
            Pump();
            Require(Shows(junie, "TerminalAgentFact_cwd") && !Shows(gemini, "TerminalAgentFact_cwd"), "Each ACP agent keeps its own choice.");
            Require(!acp.Settings<AcpSettings>().ChatHiddenChips.ContainsKey("Gemini.CLI_2"), "Gemini's choice stays unset.");

            // The host does not know this chat's agent, so the save is refused rather than stored under another agent.
            stranger.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => notes.Count > 0);
            Require(notes[0].StartsWith("Couldn't save the chip choice", StringComparison.Ordinal) && acp.Settings<AcpSettings>().ChatHiddenChips.Keys.SequenceEqual(["junie"]),
                $"A chat with no known agent saves nothing: {string.Join(" / ", notes)}.");
            Pump();
            Require(!Shows(stranger, "TerminalAgentFact_cwd"), "The refused choice does not show.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS chat chips in host state: one choice per agent, applied on the broadcast");
    }
}