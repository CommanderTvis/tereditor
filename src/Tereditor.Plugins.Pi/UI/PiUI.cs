using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Pi.UI;

/// <summary>
/// The Pi plugin's UI half: Settings › Pi, the side pane, the chat document, the launcher and its start action (a chat tab, or Pi's own interface in
/// a terminal tab when the Presentation setting says so), and the tab icon of terminals running Pi.
/// </summary>
public sealed class PiUI : PluginUIModule
{
    /// <summary>Said when a start finds the pinned Pi not downloaded: a start never downloads it.</summary>
    internal const string NotDownloaded = "Pi is not downloaded yet. Open Settings, choose Pi and press Download.";

    /// <summary>
    /// The terminal launch line with this host's settings (<see cref="PiLaunch.Line"/>): the chosen Pi, the Model source's contributions, tereditor's
    /// MCP extension and a new session id, or the session to resume. The pinned Pi starts through the program the host wrote for it; while the host
    /// has not said where that is, the line only says so, since the system <c>pi</c> must never stand in for it.
    /// </summary>
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, PiStatus? status, AgentLaunchPreset? preset = null)
    {
        var settings = context.Settings<PiSettings>();
        var windows = context.Host().HostPlatform == HostPlatform.Windows;
        var managed = settings.Source == PiSources.Managed;
        string executable;
        if (!managed) executable = settings.Command;
        else if (status is { Source: PiSources.Managed, LaunchCommand: { Length: > 0 } program }) executable = PiLaunch.ShellQuote(program);
        else return windows ? AgentLaunchComposition.BlockedWindowsCommand : AgentLaunchComposition.BlockedCommand("Pi is still being checked. Try again in a moment.");
        var resume = options.ResumeSessionId is { Length: > 0 } session ? session : null;
        return PiLaunch.Line(executable, new()
        {
            Windows = windows,
            UiLaunch = true,
            Managed = managed,
            Model = options.Model is { Length: > 0 } model ? model : settings.Model.Length > 0 ? settings.Model : null,
            Thinking = settings.Thinking.Length > 0 ? settings.Thinking : null,
            Codemode = settings.Codemode,
            McpExtension = status?.McpExtension is { Length: > 0 } extension ? extension : null,
            ResumeSession = resume,
            Continue = resume is null && preset?.Id == AgentLaunchMenu.Continue.Id,
            SessionId = resume is null && preset is null ? PiLaunch.NewSessionId() : null,
            SystemPrompt = options.SystemPrompt,
            InitialPrompt = options.InitialPrompt,
            Images = options.Images,
            Contributions = context.AgentLaunchContributions(PiManifest.Id)
        });
    }

    /// <summary>Whether the launcher can start Pi now. A terminal start also needs the pinned Pi's program and an unblocked Model source.</summary>
    internal static LauncherAvailability Availability(IPluginUIContext context, PiStatus? status)
    {
        var settings = context.Settings<PiSettings>();
        var missing = status is { Installed: false, Source: PiSources.System } ? "Pi is not installed; see " + PiLaunch.InstallUrl : null;
        if (!PiPresentations.InTerminal(settings, status) && status is { Installed: false, Source: PiSources.Managed }) return new(false, NotDownloaded, false);
        if (!PiPresentations.InTerminal(settings, status)) return missing is null ? new(true, null, status?.Installed) : new(false, missing, false);
        if (settings.Source == PiSources.Managed && status is not { Source: PiSources.Managed, LaunchCommand.Length: > 0 }) return new(false, "Pi is still being checked.");
        var contributions = context.AgentLaunchContributions(PiManifest.Id);
        if (settings.Source == PiSources.Managed && PiLaunch.ManagedBlock(contributions) is { } blocked) return new(false, blocked, status?.Installed);
        return LauncherAvailability.Of(contributions, missing, status?.Installed);
    }

    /// <summary>The start button's menu: continue the newest session, or pick an earlier one of this workspace from a list. Both presentations offer both.</summary>
    public static IReadOnlyList<AgentLaunchPreset> LaunchPresets { get; } = [AgentLaunchMenu.Continue, AgentLaunchMenu.Resume];

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        PiStatus? status = null;
        var client = new PluginChatClient(context);
        // Pi edits files itself and proposes nothing to diff, so there is no file to read for a proposal.
        var selections = ChatDocuments.Register(context, client, PiChat.For(context) with { CanStart = async (_, _, _) => !await RefusedAsync() }, (_, _) => Task.FromResult(""));
        var activity = new ChatActivityTracker(context);
        // A chat tab shows its activity; a terminal that runs Pi wears Pi's mark, as other agents' terminals wear theirs.
        context.TabDecoration(tab => activity.Decorate(tab, PiContract.DocumentScheme)
            ?? (AgentConfigPane.Runs(context, tab, PiManifest.Id) ? new TabDecoration { Icon = PiManifest.Icon } : null));
        // The state is kept on the UI thread, where launches and the availability read it.
        void Apply(PiStatus? read)
        {
            if (Dispatcher.UIThread.CheckAccess()) { status = read; context.Invalidate(); }
            else Dispatcher.UIThread.Post(() => { status = read; context.Invalidate(); });
        }
        async Task<PiStatus?> Probe()
        {
            try
            {
                var read = await Task.Run(async () => await context.RequestAsync(PiContract.Status, new PiNoParams()));
                Apply(read);
                return read;
            }
            catch (Exception error) when (error is not OperationCanceledException) { return null; }
        }
        // A terminal start reads the state again; a pinned Pi that is not downloaded is never downloaded by it: the start is skipped and a toast points to Download.
        async Task<PiStatus?> Prepare()
        {
            var current = await Probe() ?? status;
            if (current is { Source: PiSources.Managed, Installed: false })
            {
                context.Notify(PluginNotificationKind.Error, NotDownloaded);
                return null;
            }
            return current;
        }
        // Before a chat: a Pi that is neither downloaded nor on PATH gets no tab.
        async Task<bool> RefusedAsync()
        {
            if ((await Probe() ?? status) is not { Installed: false } current) return false;
            ChatDocuments.Refuse(context, "Pi", current.Source == PiSources.Managed ? NotDownloaded : "Pi is not installed; see " + PiLaunch.InstallUrl, PiManifest.Id);
            return true;
        }
        void OpenChat(string workspace, ChatOpenParams open, string? prompt = null, IReadOnlyList<string>? images = null, string title = "Pi") =>
            ChatDocuments.Open(context, PiChat.Agent, workspace, open.ChatId, title, open, prompt, images ?? []);
        bool InTerminal() => PiPresentations.InTerminal(context.Settings<PiSettings>(), status);
        var sessionPicker = new ChatSessionPicker(context);
        // What choosing a session does: one a Pi chat or terminal of this workspace already runs is focused; any other opens as the presentation says.
        async Task OpenSessionAsync(string workspace, string? group, ChatSessionInfo session)
        {
            if (session.ChatId is { } running)
            {
                ChatDocuments.Open(context, PiChat.Agent, workspace, running, session.Title);
                return;
            }
            var open = context.Host().Terminals.GetValueOrDefault(workspace)?.FirstOrDefault(tab =>
                tab.Agent is { Kind: PiManifest.Id, SessionId: { Length: > 0 } recorded } && PiLaunch.SessionMatches(recorded, session.SessionId));
            if (open is not null)
            {
                await context.OpenTerminalAsync(workspace, new() { TabKey = open.TabKey });
                return;
            }
            if (!InTerminal())
            {
                if (await RefusedAsync()) return;
                OpenChat(workspace, new ChatOpenParams(workspace, ChatDocuments.NewId()) { ResumeSessionId = session.SessionId }, title: session.Title);
                return;
            }
            if (await Prepare() is not { } ready) return;
            await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new() { ResumeSessionId = session.SessionId }, ready), GroupId = group });
        }
        async Task StartAsync(string workspace, string? group, AgentLaunchPreset? preset, Control anchor)
        {
            if (preset?.Id == AgentLaunchMenu.Resume.Id)
            {
                // The host reads the workspace's session files off the UI thread; the list is the chat's Past conversations list.
                await sessionPicker.ShowAsync(anchor, async token => (await context.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspace), token)).Sessions,
                    session => _ = OpenSessionAsync(workspace, group, session), "Pi has no earlier session in this workspace.");
                return;
            }
            if (!InTerminal())
            {
                if (await RefusedAsync()) return;
                string? resume = null;
                if (preset?.Id == AgentLaunchMenu.Continue.Id)
                {
                    // The host lists the workspace's sessions newest first; with none, the chat starts a new one.
                    try { resume = (await Task.Run(async () => await context.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspace)))).Sessions.FirstOrDefault()?.SessionId; }
                    catch (Exception error) when (error is not OperationCanceledException) { }
                    if (resume is null) context.Notify(PluginNotificationKind.Info, "Pi has no earlier session in this workspace, so a new one starts.");
                }
                OpenChat(workspace, new ChatOpenParams(workspace, ChatDocuments.NewId()) { ResumeSessionId = resume });
                return;
            }
            if (await Prepare() is not { } ready) return;
            await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready, preset), GroupId = group });
        }

        context.AgentPane(AgentConfigPane.Registration(context, PiManifest.Id, "Pi", PiManifest.Icon, workspace => new PiConfigPanel(context, workspace),
            () => status is not { Installed: false, Source: PiSources.System }, PiContract.DocumentScheme));
        context.SettingsSection(new("Pi", PiManifest.Icon, () => new PiSettingsView(context, () => status, Apply)));
        // The source, the command and the presentation all change what a start runs, so the state is read again.
        var settingsWatch = context.OnSettings<PiSettings>(changed => _ = Probe());
        context.Launcher(new AgentLauncher(PiManifest.Id, "Pi", PiManifest.Icon, options => LaunchLine(context, options, status), () => Availability(context, status))
        {
            // Every start that offers the launcher calls this first: the chat opens here, and in terminal mode the line is built once the state is read.
            Open = async (workspace, options) =>
            {
                if (!InTerminal())
                {
                    if (await RefusedAsync()) return true;
                    OpenChat(workspace, new ChatOpenParams(workspace, ChatDocuments.NewId()) { Model = options.Model, ResumeSessionId = options.ResumeSessionId }, options.InitialPrompt, options.Images);
                    return true;
                }
                return await Prepare() is null;
            },
            CreateIcon = (size, color) => PiGlyph.Create(size, color)
        });
        // Like Claude's start button, Pi starts from the strip of a workspace's tabs: a chat, or a terminal in terminal mode. Its right-click menu
        // continues the newest session (pi -c, or in a chat the newest session the host lists) or lists this workspace's earlier sessions to pick one
        // (a chat resumes it, a terminal runs pi --session <file>).
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("pi-chat", (workspace, group) =>
        {
            var button = AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi (early support)", PiGlyph.Create(16));
            AgentLaunchMenu.Attach(button, "PiLaunchMenu", "Start Pi", () => LaunchPresets, preset => _ = StartAsync(workspace, group, preset, button));
            return button;
        }));
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == PiManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (_, _) => context.Invalidate());
        _ = Probe();
        return () => { settingsWatch.Dispose(); selections.Dispose(); activity.Dispose(); };
    }
}