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
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, PiStatus? status)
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
            SessionId = resume is null ? PiLaunch.NewSessionId() : null,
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
        var missing = status is { Installed: false, Source: PiSources.System } ? "Pi is not installed; see https://github.com/badlogic/pi-mono" : null;
        if (!PiPresentations.InTerminal(settings, status)) return missing is null ? new(true, null, status?.Installed) : new(false, missing, false);
        if (settings.Source == PiSources.Managed && status is not { Source: PiSources.Managed, LaunchCommand.Length: > 0 }) return new(false, "Pi is still being checked.");
        var contributions = context.AgentLaunchContributions(PiManifest.Id);
        if (settings.Source == PiSources.Managed && PiLaunch.ManagedBlock(contributions) is { } blocked) return new(false, blocked, status?.Installed);
        return LauncherAvailability.Of(contributions, missing, status?.Installed);
    }

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        PiStatus? status = null;
        var client = new PluginChatClient(context);
        // Pi edits files itself and proposes nothing to diff, so there is no file to read for a proposal.
        var selections = ChatDocuments.Register(context, client, PiChat.Agent, (_, _) => Task.FromResult(""));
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
        void OpenChat(string workspace, ChatOpenParams open, string? prompt = null, IReadOnlyList<string>? images = null) =>
            ChatDocuments.Open(context, PiChat.Agent, workspace, open.ChatId, "Pi", open, prompt, images ?? []);
        bool InTerminal() => PiPresentations.InTerminal(context.Settings<PiSettings>(), status);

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
                    OpenChat(workspace, new ChatOpenParams(workspace, ChatDocuments.NewId()) { Model = options.Model, ResumeSessionId = options.ResumeSessionId }, options.InitialPrompt, options.Images);
                    return true;
                }
                return await Prepare() is null;
            },
            CreateIcon = (size, color) => PiGlyph.Create(size, color)
        });
        // Like Claude's start button, Pi starts from the strip of a workspace's tabs: a chat, or a terminal in terminal mode.
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("pi-chat", (workspace, group) =>
        {
            var button = AgentConfigPane.StartButton("NewPi", "Start Pi", "Start Pi: a chat, or a terminal when Settings › Pi says so", PiGlyph.Create(16));
            button.Click += async (_, _) =>
            {
                if (!InTerminal())
                {
                    var id = ChatDocuments.NewId();
                    OpenChat(workspace, new ChatOpenParams(workspace, id));
                    return;
                }
                if (await Prepare() is not { } ready) return;
                await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready), GroupId = group });
            };
            return button;
        }));
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == PiManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (_, _) => context.Invalidate());
        _ = Probe();
        return () => { settingsWatch.Dispose(); selections.Dispose(); activity.Dispose(); };
    }
}