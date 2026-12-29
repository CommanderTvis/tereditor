using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>The ACP plugin's UI half (Early support): the chat document and the button that starts a chat with one of the configured agents.</summary>
public sealed class AcpUI : PluginUIModule
{
    public const string Label = "New ACP chat";

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        var client = new PluginChatClient(context);
        // The agent edits files through the client methods the host serves, so the diff of a proposal has no file to read here.
        AcpTabIcons tabIcons = null!;
        tabIcons = new AcpTabIcons { AskAgents = workspace => _ = LoadTabIconsAsync(context, tabIcons, workspace) };
        var selections = ChatDocuments.Register(context, client, AcpChat.For(new AcpChipChoices(context, tabIcons)) with
        {
            CanStart = async (workspace, chat, agent) => (agent ?? tabIcons.AgentOf(workspace, chat)) is not { } id || !await RefusedAsync(context, id)
        }, (_, _) => Task.FromResult(""), request => AcpSignInSection.ChatRequestAsync(context, request));
        var activity = new ChatActivityTracker(context);
        context.TabDecoration(tab => tabIcons.Decorate(tab) is { } icon
            ? activity.Decorate(tab, AcpContract.DocumentScheme) is { } mark ? icon with { Adornment = mark.Adornment } : icon
            : activity.Decorate(tab, AcpContract.DocumentScheme));
        _ = LoadTabIconsAsync(context, tabIcons, null);
        var agents = new AcpAgents { DefaultId = context.Settings<AcpSettings>().DefaultAgent };
        activity.Moved += (push, before) =>
        {
            var name = agents.Find(tabIcons.AgentOf(push.WorkspaceId, push.ChatId))?.Name ?? "The agent";
            if (AcpAttention.For(push, before, name, () => activity.Of(push.WorkspaceId, push.ChatId)) is { } notification) context.NotifyAttention(notification);
        };
        context.SettingsSection(new("ACP", AcpManifest.Manifest.Icon, () => new AcpSettingsView(context)
        {
            Listed = list => agents.Take(context, list),
            IconsRead = svgs => { if (tabIcons.AddIcons(svgs)) IconsChanged(context); }
        }));
        agents.Refresh(context);
        // A child plugin with a Presentation setting starts its agent's chat here: only ACP may open its documents.
        var chats = AgentChats.Register(new Chats(context, agents, tabIcons));
        agents.Changed += AgentChats.Invalidate;
        context.AgentPane(PaneRegistration(context, agents, tabIcons));
        // The default agent comes first among the ACP chips.
        var settingsWatch = context.OnSettings<AcpSettings>(settings =>
        {
            if (settings.DefaultAgent == agents.DefaultId) return;
            agents.DefaultId = settings.DefaultAgent;
            context.Invalidate();
        });
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("acp-chat", (workspace, group) =>
        {
            var button = new Button
            {
                Name = "NewAcp",
                Content = AcpGlyph.Create(16),
                Width = 32,
                Height = 32,
                Padding = new Avalonia.Thickness(8),
                Background = Brushes.Transparent,
                BorderThickness = new Avalonia.Thickness(0)
            };
            Tereditor.Plugins.UI.Kit.Ui.AsIconButton(button);
            AutomationProperties.SetName(button, Label);
            ToolTip.SetTip(button, Label);
            var menu = new ContextMenu { Name = "AcpLaunchMenu", Placement = PlacementMode.BottomEdgeAlignedLeft };
            // A touch screen has no right click: a tap opens the menu, which lists every agent.
            if (OperatingSystem.IsAndroid()) button.Click += (_, _) => menu.Open(button);
            else
            {
                ToolTip.SetTip(button, Label + " (right-click to choose an agent)");
                button.Click += (_, _) => _ = LaunchAsync(context, button, workspace, tabIcons, agents);
            }
            menu.Opening += (_, _) => _ = FillMenuAsync(context, menu, button, workspace, tabIcons, agents);
            _ = FillMenuAsync(context, menu, button, workspace, tabIcons, agents);
            button.ContextMenu = menu;
            return button;
        }));
        var buffers = context.Subscribe(AcpContract.Buffer, request => _ = AnswerBufferAsync(context, request));
        // A child plugin came or went: the list says which agents it serves now, so the pane shows or drops its sections.
        var children = context.Subscribe(AcpContract.ChildrenChanged, _ => agents.Refresh(context));
        return () => { chats.Dispose(); agents.Changed -= AgentChats.Invalidate; selections.Dispose(); buffers.Dispose(); children.Dispose(); activity.Dispose(); settingsWatch.Dispose(); };
    }

    /// <summary>
    /// The Agent pane's registration: each configured agent is its own chip beside the other agents, named and drawn as the agent, and a
    /// focused ACP chat selects its agent's chip. Settings › ACP keeps what is not about one agent (adding agents, the registry), and every
    /// tab leads there; the pane's gear opens Settings, Plugins. The chips read the list and the icons already in memory: nothing starts, downloads or signs in.
    /// </summary>
    internal static AgentPaneRegistration PaneRegistration(IPluginUIContext context, AcpAgents agents, AcpTabIcons tabIcons) =>
        new("acp", "ACP", AcpManifest.Manifest.Icon, workspace => new AcpAgentPane(context, agents, workspace, tabIcons))
        {
            Agents = _ => [.. agents.Chips().Select(agent => new AgentPaneAgent(agent.Id, agent.Name, tabIcons.IconOf(agent.Id)))],
            AddLabel = "Add an ACP agent",
            // A child's agent in a terminal tab shows what its chat shows.
            Owns = tab => tab is PluginDocumentTabRef { Scheme: AcpContract.DocumentScheme } || agents.OfTerminal(KindOf(context, tab)) is not null,
            AgentOf = tab => tab is PluginDocumentTabRef { Scheme: AcpContract.DocumentScheme } chat ? tabIcons.AgentOf(chat.WorkspaceId, chat.Id) : agents.OfTerminal(KindOf(context, tab))?.Id,
            SelectAgent = (pane, id) => (pane as AcpAgentPane)?.Select(id),
            Retarget = (pane, workspace) => pane is AcpAgentPane acp && acp.Retarget(workspace),
            ShowTab = (pane, tab) => (pane as AcpAgentPane)?.ShowTab(tab),
            Focus = (pane, tab) => (pane as AcpAgentPane)?.Focus(tab)
        };

    // The agents' icons are also worn by the terminals of child plugins, which read them through AgentChats.
    private static void IconsChanged(IPluginUIContext context)
    {
        context.Invalidate();
        if (Dispatcher.UIThread.CheckAccess()) AgentChats.Invalidate();
        else Dispatcher.UIThread.Post(AgentChats.Invalidate);
    }

    private static string? KindOf(IPluginUIContext context, TabRef tab) => tab is TerminalTabRef terminal
        ? context.Host().Terminals.GetValueOrDefault(terminal.WorkspaceId)?.FirstOrDefault(item => item.TabKey == terminal.TabKey)?.Agent?.Kind : null;

    /// <summary>The chats of the agents child plugins serve, as <see cref="AgentChats"/> offers them: the same starts as the New ACP chat menu's.</summary>
    private sealed class Chats(IPluginUIContext context, AcpAgents agents, AcpTabIcons tabIcons) : IAgentChatSource
    {
        public bool Serves(string pluginId) => agents.OfPlugin(pluginId) is not null;

        public string? IconOf(string pluginId) => agents.OfPlugin(pluginId) is { } agent ? tabIcons.IconOf(agent.Id) : null;

        public IReadOnlyList<AgentPermissionMode> PermissionModes(string pluginId) => agents.OfPlugin(pluginId) is not { } agent ? [] :
        [
            .. agent.KnownModes.Select(mode => new AgentPermissionMode(mode.Id, mode.Name)),
            .. agents.SkipsPermissions(agent.Id) ? [new AgentPermissionMode(AcpPermissions.Bypass, AcpPermissions.Label) { Dangerous = true }] : Array.Empty<AgentPermissionMode>()
        ];

        public async Task StartAsync(string workspaceId, string pluginId, AgentChatStart start, Control? anchor)
        {
            if (agents.OfPlugin(pluginId) is not { } agent) return;
            if (start.Kind == AgentChatStartKind.Continue) await ContinueAsync(context, workspaceId, agent, tabIcons);
            else if (start.Kind == AgentChatStartKind.Resume && anchor is not null) await ResumeAsync(context, anchor, workspaceId, agent, tabIcons);
            else await AcpUI.StartAsync(context, workspaceId, agent, tabIcons, start.ResumeSessionId is { } id ? new ChatSessionInfo(id, agent.Name, "") : null, start);
        }

        public Control? CreateSettings(string pluginId, AgentChatSettingsOptions? options = null) =>
            new AcpChildSettingsView(context, agents, pluginId, options)
            {
                IconsRead = svgs => { if (tabIcons.AddIcons(svgs)) IconsChanged(context); }
            };
    }

    /// <summary>Answers the host's read of a file: the unsaved text of the editor that holds it, or nothing. Always replies.</summary>
    private static async Task AnswerBufferAsync(IPluginUIContext context, AcpBufferRequest request)
    {
        string? text = null;
        try
        {
            if (context.Editors.List(request.WorkspaceId).FirstOrDefault(editor => editor.Kind == EditorKind.File && editor.Path == request.Path) is { Dirty: true } editor)
                text = context.Editors.UnsavedText(editor.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
        try { await context.RequestAsync(AcpContract.BufferReply, new AcpBufferReply(request.Id, text)); }
        catch (Exception error) when (error is PluginCallException or InvalidOperationException) { }
    }

    /// <summary>Fills the right-click menu with every configured agent, the default marked, and a way to the settings. It shows the last list at once and refreshes while it opens.</summary>
    private static async Task FillMenuAsync(IPluginUIContext context, ContextMenu menu, Control anchor, string workspace, AcpTabIcons tabIcons, AcpAgents agents)
    {
        AcpAgentList list;
        try { list = await Task.Run(() => context.RequestAsync(AcpContract.Agents, new AcpNoParams()).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException) { return; }
        var icons = await CachedIconsAsync(context);
        if (tabIcons.SetIcons(icons)) Dispatcher.UIThread.Post(() => IconsChanged(context));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            agents.Take(context, list);
            var defaultId = context.Settings<AcpSettings>().DefaultAgent;
            menu.Items.Clear();
            foreach (var (agent, isDefault) in AcpLauncher.MenuEntries(defaultId, list.Agents))
            {
                var item = new MenuItem { Name = "AcpLaunch_" + agent.Id, Header = isDefault ? agent.Name + " (default)" : agent.Name, Icon = AcpGlyph.For(icons.GetValueOrDefault(agent.Id), 14) };
                item.Click += (_, _) => _ = StartAsync(context, workspace, agent, tabIcons);
                menu.Items.Add(item);
            }
            // Resume is offered only for an agent known to open earlier conversations; before its first start it is not known, and nothing is shown.
            var resumable = AcpLauncher.Resumable(list.Agents);
            if (resumable.Count > 0) menu.Items.Add(new Separator());
            foreach (var agent in resumable)
            {
                var (continueLabel, resumeLabel) = AcpLauncher.ResumeLabels(agent, resumable.Count > 1);
                var again = new MenuItem { Name = "AcpContinue_" + agent.Id, Header = continueLabel, Icon = AcpGlyph.For(icons.GetValueOrDefault(agent.Id), 14) };
                again.Click += (_, _) => _ = ContinueAsync(context, workspace, agent, tabIcons);
                menu.Items.Add(again);
                var pick = new MenuItem { Name = "AcpResume_" + agent.Id, Header = resumeLabel, Icon = AcpGlyph.For(icons.GetValueOrDefault(agent.Id), 14) };
                pick.Click += (_, _) => _ = ResumeAsync(context, anchor, workspace, agent, tabIcons);
                menu.Items.Add(pick);
            }
            if (list.Agents.Count > 0) menu.Items.Add(new Separator());
            foreach (var (pluginId, label) in list.Agents
                .Where(agent => list.ChildPlugins.ContainsKey(agent.Id))
                .Select(agent => (PluginId: list.ChildPlugins[agent.Id], Label: list.Children.GetValueOrDefault(agent.Id, agent.Name)))
                .DistinctBy(item => item.PluginId))
            {
                var childSettings = new MenuItem { Name = "AcpLaunch_settings_" + pluginId, Header = label + " settings" };
                childSettings.Click += (_, _) => context.OpenSettings(UiPages.PluginSection(pluginId));
                menu.Items.Add(childSettings);
            }
            var settings = new MenuItem { Name = "AcpLaunch_settings", Header = "ACP settings" };
            settings.Click += (_, _) => context.OpenSettings(UiPages.PluginSection(AcpManifest.Id));
            menu.Items.Add(settings);
        });
    }

    /// <summary>A left click: the default agent starts at once. Without a usable default it is the picker, or the only agent when there is just one.</summary>
    private static async Task LaunchAsync(IPluginUIContext context, Button anchor, string workspace, AcpTabIcons tabIcons, AcpAgents agents)
    {
        AcpAgentList list;
        try { list = await Task.Run(() => context.RequestAsync(AcpContract.Agents, new AcpNoParams()).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't list ACP agents", error.Message);
            return;
        }
        Dispatcher.UIThread.Post(() => agents.Take(context, list));
        var choice = AcpLauncher.Resolve(context.Settings<AcpSettings>().DefaultAgent, list.Agents);
        if (choice is { Kind: "start", Agent: { } agent }) { await StartAsync(context, workspace, agent, tabIcons); return; }
        var icons = await CachedIconsAsync(context);
        if (tabIcons.SetIcons(icons)) Dispatcher.UIThread.Post(() => IconsChanged(context));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (choice.Kind == "none")
            {
                context.Notify(PluginNotificationKind.Info, "No ACP agent yet", "Add an agent in Settings under ACP.");
                return;
            }
            var menu = new ContextMenu { Name = "AcpAgentMenu", Placement = PlacementMode.BottomEdgeAlignedLeft, PlacementTarget = anchor };
            foreach (var agent in AcpLauncher.Enabled(list.Agents))
            {
                var item = new MenuItem { Header = agent.Name, Icon = AcpGlyph.For(icons.GetValueOrDefault(agent.Id), 14) };
                item.Click += (_, _) => _ = StartAsync(context, workspace, agent, tabIcons);
                menu.Items.Add(item);
            }
            menu.Open(anchor);
        });
    }

    /// <summary>Reads the icons on disk and, for a workspace, the agent of each of its chats, so restored chat tabs show their agent's logo.</summary>
    private static async Task LoadTabIconsAsync(IPluginUIContext context, AcpTabIcons tabIcons, string? workspace)
    {
        var changed = tabIcons.SetIcons(await CachedIconsAsync(context));
        if (workspace is not null)
            try
            {
                var chats = await Task.Run(() => context.RequestAsync(AcpContract.ChatAgents, new AcpChatAgentsParams(workspace)).AsTask());
                changed |= tabIcons.SetAgents(workspace, chats.Agents);
            }
            catch (Exception error) when (error is not OperationCanceledException) { }
        if (changed) Dispatcher.UIThread.Post(() => IconsChanged(context));
    }

    /// <summary>Asks the host for the icon of an agent whose chat just started (it fetches one the disk lacks) and refreshes the tabs when it arrives. Never awaited by the chat.</summary>
    private static async Task FetchAgentIconAsync(IPluginUIContext context, AcpTabIcons tabIcons, string agentId)
    {
        try
        {
            var set = await Task.Run(() => context.RequestAsync(AcpContract.AgentIcon, new AcpAgentIconParams(agentId)).AsTask());
            if (tabIcons.AddIcons(set.Svgs)) Dispatcher.UIThread.Post(() => IconsChanged(context));
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    /// <summary>The icons already on disk. The menu never waits for the network: an agent without one shows the generic glyph.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> CachedIconsAsync(IPluginUIContext context)
    {
        try { return (await Task.Run(() => context.RequestAsync(AcpContract.Icons, new AcpIconParams(false, true)).AsTask())).Svgs; }
        catch (Exception error) when (error is not OperationCanceledException) { return new Dictionary<string, string>(); }
    }

    /// <summary>The agent's earlier conversations in this workspace, newest first; null (after telling the user) when the host could not list them.</summary>
    private static async Task<IReadOnlyList<ChatSessionInfo>?> SessionsOfAsync(IPluginUIContext context, string workspace, AcpAgentEntry agent)
    {
        try { return (await Task.Run(() => context.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspace) { AgentId = agent.Id }).AsTask())).Sessions; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't list sessions", error.Message);
            return null;
        }
    }

    /// <summary>What choosing a session does: one a chat here runs is focused; any other opens in a new chat tab of its agent.</summary>
    private static async Task OpenSessionAsync(IPluginUIContext context, string workspace, AcpAgentEntry agent, AcpTabIcons tabIcons, ChatSessionInfo session)
    {
        if (session.ChatId is { } running) await Dispatcher.UIThread.InvokeAsync(() => ChatDocuments.Open(context, AcpChat.Agent, workspace, running, session.Title));
        else await StartAsync(context, workspace, agent, tabIcons, session);
    }

    // The one gate of every ACP chat start: the button, both menus, the picker, a child plugin's start and an earlier conversation.
    private static async Task<bool> RefusedAsync(IPluginUIContext context, string agentId)
    {
        AcpStartCheck check;
        try { check = await Task.Run(() => context.RequestAsync(AcpContract.StartCheck, new AcpStartCheckParams(agentId)).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
        if (check.Reason is not { } reason) return false;
        ChatDocuments.Refuse(context, check.Name, reason, check.PluginId ?? AcpManifest.Id);
        return true;
    }

    private static async Task ContinueAsync(IPluginUIContext context, string workspace, AcpAgentEntry agent, AcpTabIcons tabIcons)
    {
        if (await RefusedAsync(context, agent.Id)) return;
        if (await SessionsOfAsync(context, workspace, agent) is not { } found) return;
        if (found.Count == 0) { context.Notify(PluginNotificationKind.Info, agent.Name + " has no earlier conversation in this folder."); return; }
        await OpenSessionAsync(context, workspace, agent, tabIcons, found[0]);
    }

    private static async Task ResumeAsync(IPluginUIContext context, Control anchor, string workspace, AcpAgentEntry agent, AcpTabIcons tabIcons)
    {
        if (await RefusedAsync(context, agent.Id)) return;
        if (await SessionsOfAsync(context, workspace, agent) is not { } found) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var flyout = new Avalonia.Controls.Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            var width = Math.Clamp(TopLevel.GetTopLevel(anchor)?.ClientSize.Width - 32 ?? ChatView.MenuMaxWidth, 280, ChatView.MenuMaxWidth);
            flyout.Content = ChatView.BuildSessionList(found, session =>
            {
                flyout.Hide();
                _ = OpenSessionAsync(context, workspace, agent, tabIcons, session);
            }, DateTime.Now, null, "", 360, width).Panel;
            ChatPopup.Show(flyout, anchor);
        });
    }

    private static async Task StartAsync(IPluginUIContext context, string workspace, AcpAgentEntry agent, AcpTabIcons tabIcons, ChatSessionInfo? resume = null, AgentChatStart? start = null)
    {
        if (await RefusedAsync(context, agent.Id)) return;
        var id = ChatDocuments.NewId();
        try { await Task.Run(() => context.RequestAsync(AcpContract.Choose, new AcpChooseParams(workspace, id, agent.Id)).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't start the chat", error.Message);
            return;
        }
        tabIcons.SetAgent(workspace, id, agent.Id);
        if (agent.Origin == "registry") _ = FetchAgentIconAsync(context, tabIcons, agent.Id);
        var open = new ChatOpenParams(workspace, id) { ResumeSessionId = resume?.SessionId, Model = start?.Model, PermissionMode = start?.PermissionMode };
        await Dispatcher.UIThread.InvokeAsync(() => ChatDocuments.Open(context, AcpChat.Agent, workspace, id, resume?.Title ?? agent.Name, open, start?.Prompt, start?.Images ?? []));
    }
}