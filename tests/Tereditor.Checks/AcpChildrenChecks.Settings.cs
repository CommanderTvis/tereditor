using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Antigravity.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Freehand;
using Tereditor.Plugins.Freehand.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Child-plugin settings deduplication: Antigravity and Freehand configure their ACP chat entries on their own Settings pages using the shared
/// controls (with install, mode/Bypass permissions, launch, environment, folder and account, and no duplicates), Agent pane links open each
/// child's own page, and the New ACP chat menu links to each active child's settings page too.
/// </summary>
internal static partial class AcpChildrenChecks
{
    private sealed class ChildSettingsChatSource(IPluginUIContext acpContext, AcpAgents agents, Action<AcpChildSettingsView>? created = null) : IAgentChatSource
    {
        public bool Serves(string pluginId) => agents.OfPlugin(pluginId) is not null;
        public string? IconOf(string pluginId) => null;
        public IReadOnlyList<AgentPermissionMode> PermissionModes(string pluginId) => [];
        public Task StartAsync(string workspaceId, string pluginId, AgentChatStart start, Control? anchor) => Task.CompletedTask;

        public Control? CreateSettings(string pluginId, AgentChatSettingsOptions? options = null)
        {
            var view = new AcpChildSettingsView(acpContext, agents, pluginId, options);
            created?.Invoke(view);
            return view;
        }
    }

    private static IPluginUIContext SettingsContext(string id, object settings, Func<string, object?, object> request, List<string> opened, Action<object>? saved = null)
    {
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        var host = new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), null, null, null, null!,
            new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], null)
        {
            HostPlatform = HostPlatform.Linux
        };
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case "get_Id": return id;
                case nameof(IPluginUIContext.Host): return host;
                case nameof(IPluginUIContext.Settings): return settings;
                case nameof(IPluginUIContext.OpenSettings): lock (opened) opened.Add((string)args![0]!); return null;
                case nameof(IPluginUIContext.UpdateSettingsAsync): saved?.Invoke(args![0]!); return ValueTask.CompletedTask;
                case nameof(IPluginUIContext.SlotView): return new Border();
                case nameof(IPluginUIContext.RequestAsync):
                    {
                        var name = ((PluginMethodSpec)args![0]!).Name;
                        return Activator.CreateInstance(method.ReturnType, request(name, args[1]));
                    }
                case nameof(IPluginUIContext.OnSettings):
                case nameof(IPluginUIContext.Subscribe):
                    return Stream.Null;
                default:
                    return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
            }
        };
        return context;
    }

    private static void ChildSettingsUi(Window window)
    {
        AgentPaneSettingsLinks(window);
        AntigravityOwnSettings(window);
        FreehandOwnSettings(window);
        LaunchMenuSettingsLinks(window);
        Console.WriteLine("PASS ACP children settings: Antigravity and Freehand configure chats on their own Settings pages without duplicates, Agent pane and chat menu link there");
    }

    // Agent pane Settings tab opens each child plugin's own page (chat and terminal alike) while on, and Settings › ACP when off.
    private static void AgentPaneSettingsLinks(Window window)
    {
        var opened = new List<string>();
        var acpContext = SettingsContext(AcpManifest.Id, new AcpSettings(), (method, _) => method switch
        {
            "child" => new AcpChildInfo("Google Antigravity", new("q")),
            _ => new Ack()
        }, opened);
        var list = new AcpAgentList([Agy, new("freehand", "Freehand", "/bin/freehand"), new("plain", "Plain", "/bin/plain")])
        {
            Children = new Dictionary<string, string> { [Agy.Id] = "Google Antigravity", ["freehand"] = "Freehand" },
            ChildPlugins = new Dictionary<string, string> { [Agy.Id] = AntigravityManifest.Id, ["freehand"] = FreehandManifest.Id }
        };

        void Check(AcpAgentList current, string agentId, string expectedLabel, string expectedPage, string expectedIntro)
        {
            opened.Clear();
            var pane = Pane(acpContext, current, agentId, AgentPaneTab.Settings);
            window.Content = pane;
            Dispatcher.UIThread.RunJobs();
            var link = pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "AcpAgentSettings");
            var label = (link.Content as TextBlock)?.Text ?? link.Content as string;
            Require(label == expectedLabel, $"{agentId}: button reads '{label}', expected '{expectedLabel}'");
            var intro = pane.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Text?.Contains(expectedIntro, StringComparison.Ordinal) == true);
            Require(intro is not null, $"{agentId}: Settings tab intro mentions '{expectedIntro}'");
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(opened.SequenceEqual([expectedPage]), $"{agentId}: button opens '{string.Join(",", opened)}', expected '{expectedPage}'");
        }

        Check(list, Agy.Id, "Open Google Antigravity settings", UiPages.PluginSection(AntigravityManifest.Id), "Settings › Google Antigravity");
        Check(list, "freehand", "Open Freehand settings", UiPages.PluginSection(FreehandManifest.Id), "Settings › Freehand");
        Check(list, "plain", "Open ACP settings", UiPages.PluginSection(AcpManifest.Id), "Settings › ACP");
        // With the child plugin off, the same agent links back to Settings › ACP.
        Check(new AcpAgentList([Agy]), Agy.Id, "Open ACP settings", UiPages.PluginSection(AcpManifest.Id), "Settings › ACP");
    }

    // Settings › Google Antigravity: installs antigravity-acp when absent, then shows shared chat settings (including Bypass permissions
    // with live danger note, command override, args, env, folder, account) alongside Terminal settings without duplicates.
    private static void AntigravityOwnSettings(Window window)
    {
        var opened = new List<string>();
        var savedEntries = new List<AcpAgentEntry>();
        var installed = new List<AcpAgentEntry>();
        var registry = new AcpRegistryView([
            new(AntigravityProfile.AgentId, "Google Antigravity", "1.6.4", "Antigravity ACP server") { Installable = true, Kinds = ["binary"] }
        ], "built-in");
        AcpAgentList CurrentList() => new([.. installed])
        {
            Children = installed.ToDictionary(entry => entry.Id, _ => "Google Antigravity"),
            ChildPlugins = installed.ToDictionary(entry => entry.Id, _ => AntigravityManifest.Id),
            Bypass = [.. installed.Where(entry => entry.LaunchArgs().FirstOrDefault() == "acp").Select(entry => entry.Id)],
            ChildRegistrations = [new(AntigravityManifest.Id, "Google Antigravity", [AntigravityProfile.AgentId])]
        };

        var acpContext = SettingsContext(AcpManifest.Id, new AcpSettings(), (method, arg) => method switch
        {
            "agents" => CurrentList(),
            "registry" => registry,
            "icons" => new AcpIconSet(new Dictionary<string, string>()),
            "signIn" => new AcpSignInInfo(AntigravityProfile.AgentId, [], "", []),
            "installPlan" => new AcpInstallPlan(AntigravityProfile.AgentId, "Google Antigravity", "1.6.4", "binary"),
            "install" => ((Func<AcpAgentList>)(() =>
            {
                installed.Clear();
                installed.Add(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/opt/antigravity")
                {
                    Origin = "registry",
                    Version = "1.6.4",
                    Args = ["acp"],
                    KnownModes = [new("default", "Default"), new("plan", "Plan")]
                });
                return CurrentList();
            }))(),
            "addAgent" => ((Func<AcpAgentList>)(() =>
            {
                var entry = (AcpAgentEntry)arg!;
                savedEntries.Add(entry);
                installed.RemoveAll(existing => existing.Id == entry.Id);
                installed.Add(entry);
                return CurrentList();
            }))(),
            _ => new Ack()
        }, opened);

        var agents = new AcpAgents();
        agents.Take(acpContext, CurrentList());
        AcpChildSettingsView? childView = null;
        using var chatSource = AgentChats.Register(new ChildSettingsChatSource(acpContext, agents, view =>
        {
            childView = view;
            view.Confirm = _ => Task.FromResult(true);
        }));
        var agyContext = SettingsContext(AntigravityManifest.Id, new AntigravitySettings(), (_, _) => new AntigravityStatus(true, "agy") { Version = "1.6.4", Extras = true }, opened);
        var page = new AntigravitySettingsView(agyContext, () => new AntigravityStatus(true, "agy") { Version = "1.6.4", Extras = true }, _ => { }, _ => { }, () => { });
        window.Content = page;
        Dispatcher.UIThread.RunJobs();

        T? Named<T>(string name) where T : Control => page.GetLogicalDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
        // Not installed yet: the Chat section offers Install… right on Settings › Google Antigravity.
        E2E.E2eWorkspace.Until(() => Named<Button>("AcpInstallPane") is not null, "Antigravity Settings offers Install… for its ACP agent");
        Require(Named<Control>("AcpChildTrust") is not null && Named<Control>("AntigravityChatSection")!.IsVisible, "Chat section shows trust notice and Install…");
        Require(Named<TextBlock>("AntigravityPresentationNote")!.Text!.Contains("under Chat below", StringComparison.Ordinal), "Presentation note points to Chat below, not Settings › ACP");

        // Install from Settings › Google Antigravity: transitions immediately to full chat settings.
        Named<Button>("AcpInstallPane")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        E2E.E2eWorkspace.Until(() => Named<ComboBox>("AcpDefaultMode") is not null, "after install, chat settings appear in Settings › Google Antigravity");
        Require(childView is not null, "shared AcpChildSettingsView is mounted");
        Require(Named<CheckBox>("AcpEnabled") is not null && Named<CheckBox>("AcpIsDefault") is not null
            && Named<TextBox>("AcpCommandOverride") is not null && Named<CheckBox>("AcpUseDefaultArgs") is not null
            && Named<TextBox>("AcpArguments") is not null && Named<TextBox>("AcpEnvironment") is not null
            && Named<TextBox>("AcpDirectory") is not null && Named<Control>("AcpSignIn_" + AntigravityProfile.AgentId) is not null
            && Named<TextBlock>("AcpRuns") is not null && Named<Button>("AcpRemove") is null,
            "every per-agent ACP chat setting is present on Settings › Google Antigravity and Remove… is absent");
        // Terminal controls remain present alongside Chat with no duplicates.
        Require(Named<TextBox>("AntigravityCommand") is not null && Named<ComboBox>("AntigravityPermissionMode") is not null
            && page.GetLogicalDescendants().OfType<ComboBox>().Count(box => box.Name == "AcpDefaultMode") == 1
            && page.GetLogicalDescendants().OfType<ComboBox>().Count(box => box.Name == "AntigravityPermissionMode") == 1,
            "Chat and Terminal sections coexist without duplicate controls");

        // Picking Bypass permissions updates the danger note live and saves through ACP.
        var modeBox = Named<ComboBox>("AcpDefaultMode")!;
        var bypassChoice = modeBox.ItemsSource!.Cast<AcpKnownMode>().Single(choice => choice.Id == AcpPermissions.Bypass);
        modeBox.SelectedItem = bypassChoice;
        E2E.E2eWorkspace.Until(() => savedEntries.Any(entry => entry.DefaultMode == AcpPermissions.Bypass), "Bypass permissions saves on the ACP entry");
        var modeNote = Named<TextBlock>("AcpDefaultModeNote")!;
        Require(modeNote.Text!.Contains("skip all permission checks", StringComparison.Ordinal) && ReferenceEquals(modeNote.Foreground, Ui.Danger),
            "Mode for new chats updates its danger note live when Bypass permissions is chosen");

        // Editing command override, environment and working directory saves to ACP and updates Runs.
        var overrideBox = Named<TextBox>("AcpCommandOverride")!;
        overrideBox.Text = "/custom/agy";
        overrideBox.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        var envBox = Named<TextBox>("AcpEnvironment")!;
        envBox.Text = "FOO=bar";
        envBox.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        var dirBox = Named<TextBox>("AcpDirectory")!;
        dirBox.Text = "/work/sub";
        dirBox.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        E2E.E2eWorkspace.Until(() => savedEntries.Any(entry => entry.CommandOverride == "/custom/agy" && entry.Env.GetValueOrDefault("FOO") == "bar" && entry.Cwd == "/work/sub"),
            "chat launch override, environment and folder edits save through ACP");
        Require(Named<TextBlock>("AcpRuns")!.Text == "/custom/agy acp", "Runs reflects the edited command override: " + Named<TextBlock>("AcpRuns")!.Text);
    }

    // Settings › Freehand: embeds shared chat settings without duplicating launch command/args, hides Freehand's owned env vars and keeps them on save.
    private static void FreehandOwnSettings(Window window)
    {
        var opened = new List<string>();
        var savedEntries = new List<AcpAgentEntry>();
        var entry = new AcpAgentEntry(FreehandLaunch.AgentId, "Freehand", "/state/freehand/bin/freehand")
        {
            Origin = "custom",
            Args = ["--model", "m1", "acp"],
            Env = new Dictionary<string, string>
            {
                [FreehandLaunch.KeyHelperVariable] = "/state/providers/bin/provider-key",
                [FreehandLaunch.KeyProviderVariable] = "openai",
                ["MINE"] = "1"
            }
        };
        AcpAgentList CurrentList() => new([entry])
        {
            Children = new Dictionary<string, string> { [entry.Id] = "Freehand" },
            ChildPlugins = new Dictionary<string, string> { [entry.Id] = FreehandManifest.Id },
            ChildRegistrations = [new(FreehandManifest.Id, "Freehand", [FreehandLaunch.AgentId])]
        };

        var acpContext = SettingsContext(AcpManifest.Id, new AcpSettings(), (method, arg) => method switch
        {
            "agents" => CurrentList(),
            "signIn" => new AcpSignInInfo(entry.Id, [], "", []),
            "addAgent" => ((Func<AcpAgentList>)(() =>
            {
                entry = (AcpAgentEntry)arg!;
                savedEntries.Add(entry);
                return CurrentList();
            }))(),
            _ => new Ack()
        }, opened);

        var agents = new AcpAgents();
        agents.Take(acpContext, CurrentList());
        using var chatSource = AgentChats.Register(new ChildSettingsChatSource(acpContext, agents));
        var freehandContext = SettingsContext(FreehandManifest.Id, new FreehandSettings(), (_, _) => new FreehandStatus(true, "") { LaunchCommand = "/state/freehand/bin/freehand" }, opened);
        var page = new FreehandSettingsView(freehandContext, () => new FreehandStatus(true, "") { LaunchCommand = "/state/freehand/bin/freehand" }, _ => { });
        window.Content = page;
        Dispatcher.UIThread.RunJobs();

        T? Named<T>(string name) where T : Control => page.GetLogicalDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
        E2E.E2eWorkspace.Until(() => Named<Control>("FreehandChatSection")!.IsVisible && Named<TextBox>("AcpEnvironment") is not null, "Freehand Settings shows its Chat section");
        Require(Named<CheckBox>("AcpEnabled") is not null && Named<CheckBox>("AcpIsDefault") is not null
            && Named<TextBox>("AcpDirectory") is not null && Named<TextBlock>("AcpRuns") is not null
            && Named<TextBox>("AcpCommand") is null && Named<TextBox>("AcpCommandOverride") is null && Named<TextBox>("AcpArguments") is null,
            "Freehand Settings shows chat settings without duplicating launch command or arguments");
        var envBox = Named<TextBox>("AcpEnvironment")!;
        Require(envBox.Text == "MINE=1", "Freehand hides its internal owned env variables from the Environment box: " + envBox.Text);
        envBox.Text = "MINE=2";
        envBox.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        E2E.E2eWorkspace.Until(() => savedEntries.Any(saved => saved.Env.GetValueOrDefault("MINE") == "2"), "Freehand saves user env edits");
        var latest = savedEntries.Last();
        Require(latest.Env.GetValueOrDefault(FreehandLaunch.KeyHelperVariable) == "/state/providers/bin/provider-key"
            && latest.Env.GetValueOrDefault(FreehandLaunch.KeyProviderVariable) == "openai",
            "Freehand preserves its owned environment variables when user env edits save");
    }

    // New ACP chat menu links to each active child plugin's own Settings page alongside ACP settings, and drops those links when off.
    private static void LaunchMenuSettingsLinks(Window window)
    {
        var opened = new List<string>();
        var current = new AcpAgentList([Agy, new("plain", "Plain", "/bin/plain")])
        {
            Children = new Dictionary<string, string> { [Agy.Id] = "Google Antigravity" },
            ChildPlugins = new Dictionary<string, string> { [Agy.Id] = AntigravityManifest.Id }
        };
        WorkspaceScopedActionRegistration? action = null;
        var baseContext = SettingsContext(AcpManifest.Id, new AcpSettings(), (method, _) => method switch
        {
            "agents" => current,
            "icons" => new AcpIconSet(new Dictionary<string, string>()),
            _ => new Ack()
        }, opened);
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.WorkspaceAction)) { action = (WorkspaceScopedActionRegistration)args![0]!; return null; }
            if (method.Name == nameof(IPluginUIContext.Editors)) return null;
            return method.Invoke(baseContext, args);
        };
        var editorsProxy = DispatchProxy.Create<IPluginEditors, PiChecks.Stub>();
        ((PiChecks.Stub)(object)editorsProxy).Handle = (method, _) => method.ReturnType == typeof(IDisposable) ? Stream.Null : null;
        var wrapped = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)wrapped).Handle = (method, args) =>
            method.Name == "get_Editors" ? editorsProxy : method.Invoke(context, args);

        var disposer = new AcpUI().Activate(wrapped);
        try
        {
            Require(action is not null, "AcpUI registers its New ACP chat button");
            var button = (Button)action!.Create("/w", "center");
            window.Content = button;
            var menu = button.ContextMenu!;
            E2E.E2eWorkspace.Until(() => menu.Items.OfType<MenuItem>().Any(item => item.Name == "AcpLaunch_settings_" + AntigravityManifest.Id),
                "New ACP chat menu includes Google Antigravity settings while the child plugin is on");
            var childItem = menu.Items.OfType<MenuItem>().Single(item => item.Name == "AcpLaunch_settings_" + AntigravityManifest.Id);
            Require(childItem.Header as string == "Google Antigravity settings", "menu item reads 'Google Antigravity settings'");
            childItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Require(opened.SequenceEqual([UiPages.PluginSection(AntigravityManifest.Id)]), "clicking opens Settings › Google Antigravity");

            // With the child plugin off, only ACP settings stays.
            current = new AcpAgentList([Agy, new("plain", "Plain", "/bin/plain")]);
            window.UpdateLayout();
            var at = Avalonia.VisualExtensions.TranslatePoint(button, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, at, MouseButton.Right);
            Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, at, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            E2E.E2eWorkspace.Until(() => menu.Items.OfType<MenuItem>().All(item => item.Name != "AcpLaunch_settings_" + AntigravityManifest.Id)
                && menu.Items.OfType<MenuItem>().Any(item => item.Name == "AcpLaunch_settings"),
                "with the child plugin off, only ACP settings stays in the New ACP chat menu");
            menu.Close();
        }
        finally { disposer?.Invoke(); }
    }
}