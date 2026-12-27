using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Omp.UI;

/// <summary>
/// The omp plugin's UI half: Settings › omp, the side tool, the agent launcher and its start action, the tab
/// icon of terminals running omp and their IDE context switch.
/// </summary>
public sealed class OmpUI : PluginUIModule
{
    /// <summary>
    /// The launch line with this host's settings; every new launch gets its own session folder. A resume <paramref name="preset"/> keeps omp's own
    /// session store instead: a new folder holds nothing to continue or pick from. <paramref name="resumeFile"/> opens that session file
    /// (<c>-r &lt;file&gt;</c>); one inside a per-launch folder of tereditor runs in that folder again, so the tab keeps its session record.
    /// </summary>
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, OmpStatus? status = null, AgentLaunchPreset? preset = null, string? resumeFile = null)
    {
        var settings = context.Settings<OmpSettings>();
        var resume = options.ResumeSessionId;
        // The managed omp starts through the program the host wrote for it, which keeps the word "omp" other plugins' launch contributions look for.
        var executable = status is { Source: OmpSources.Managed, LaunchCommand: { Length: > 0 } program } ? OmpLaunch.ManagedExecutable(program) : settings.Command;
        return OmpLaunch.Line(executable, new()
        {
            Mcp = settings.Mcp,
            Windows = context.Host().HostPlatform == HostPlatform.Windows,
            UiLaunch = true,
            Model = options.Model is { Length: > 0 } model ? model : settings.Model,
            ApprovalMode = settings.ApprovalMode,
            Advisor = settings.Advisor,
            OwnCodeIntelligence = settings.OwnCodeIntelligence,
            SessionId = preset is not null || resumeFile is not null ? null : resume ?? OmpLaunch.NewSessionId(),
            SessionDirectory = resumeFile is not null && OmpLaunch.LaunchFolderOf(resumeFile) is not null ? OmpLaunch.FolderOfFile(resumeFile) : null,
            ResumePath = resumeFile,
            Continue = resumeFile is null && (resume is not null || preset?.Id == AgentLaunchMenu.Continue.Id),
            Resume = resumeFile is null && preset?.Id == AgentLaunchMenu.Resume.Id,
            SystemPrompt = options.SystemPrompt,
            IdeExtension = status?.IdeExtension,
            InitialPrompt = options.InitialPrompt,
            Images = options.Images,
            Contributions = context.AgentLaunchContributions(OmpManifest.Id)
        });
    }

    /// <summary>The start button's menu: <c>-c</c> continues the project's newest session; "Resume a session…" lists this workspace's sessions and runs <c>-r &lt;file&gt;</c> on the chosen one (omp 19.2.1).</summary>
    public static IReadOnlyList<AgentLaunchPreset> LaunchPresets { get; } = [AgentLaunchMenu.Continue, AgentLaunchMenu.Resume];

    /// <summary>The Capabilities tab's sentence naming the profile its changes act on (empty for omp's default profile).</summary>
    public static string ExtensionsProfileLine(string profile) => OmpPanel.ProfileLine(profile);

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        OmpStatus? status = null;
        OmpGlyph.Reset();
        // The state is read on the UI thread, where launches and the availability read it.
        void Apply(OmpStatus read)
        {
            if (Dispatcher.UIThread.CheckAccess()) { status = read; context.Invalidate(); }
            else Dispatcher.UIThread.Post(() => { status = read; context.Invalidate(); });
        }
        async Task<OmpStatus?> Probe()
        {
            try
            {
                // Off the UI thread: the embedded host would run the status read on the caller's thread until its first real await.
                var read = await Task.Run(async () => await context.RequestAsync(OmpContract.Status, new OmpNoParams()));
                Apply(read);
                return read;
            }
            catch (Exception) { return null; }
        }
        // A managed omp that is not downloaded yet is never downloaded by a start: the start is skipped and the toast points to the Download button.
        async Task<OmpStatus?> Prepare()
        {
            var current = await Probe();
            if (current is { Source: OmpSources.Managed, Installed: false })
            {
                context.Notify(PluginNotificationKind.Error, "omp is not downloaded yet. Open Settings, choose omp and press Download.");
                return null;
            }
            return current;
        }
        context.SettingsSection(new("omp", OmpManifest.Icon, () => new OmpSettingsView(context, () => status, Apply)));
        // The source, the command and the profile all change what a launch runs, so the state is read again.
        var settingsWatch = context.OnSettings<OmpSettings>(changed => _ = Probe());
        context.AgentPane(AgentConfigPane.Registration(context, OmpManifest.Id, "omp", OmpManifest.Icon, workspace => new OmpPanel(context, workspace),
            () => status is not { Usable: false }));
        context.Launcher(new AgentLauncher(OmpManifest.Id, "omp", OmpManifest.Icon, options => LaunchLine(context, options, status),
            () => status is null && context.Settings<OmpSettings>().Source != OmpSources.System
                ? new LauncherAvailability(false, "omp is still being checked.")
                : LauncherAvailability.Of(context.AgentLaunchContributions(OmpManifest.Id),
                    status is { Usable: false } ? status.Source == OmpSources.Managed ? status.Detail : "omp is not installed; see " + OmpLaunch.InstallUrl : null, status?.Usable))
        {
            // Core's Create-workspace and Project Home starts call this first, so the source is settled before the terminal line is built. It never downloads.
            Open = async (workspace, options) =>
            {
                await Prepare();
                return false;
            },
            CreateIcon = (size, color) => new OmpGlyph(context, size, color as ISolidColorBrush),
            Models = () => [.. OmpLaunch.ModelSuggestions.Select(model => new LauncherModel(model, model))]
        });
        var sessionPicker = new ChatSessionPicker(context);
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("omp-launch", (workspace, group) =>
        {
            var button = AgentConfigPane.StartButton("NewOmp", "Start omp", "Start omp (early support)", new OmpGlyph(context, 16));
            async Task Start(AgentLaunchPreset? preset)
            {
                if (preset?.Id == AgentLaunchMenu.Resume.Id)
                {
                    // The host reads omp's session files off the UI thread; the list is the chat's Past conversations list.
                    await sessionPicker.ShowAsync(button, async token => (await context.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspace), token)).Sessions,
                        session => _ = OpenSessionAsync(workspace, group, session), "omp has no earlier session in this workspace.");
                    return;
                }
                if (await Prepare() is not { } ready) return;
                await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready, preset), GroupId = group });
            }
            // A session a terminal of this workspace runs is focused, never started twice: tereditor's own starts record the folder they run in.
            // A session in omp's own store has no such folder, so a second start on one is not noticed.
            async Task OpenSessionAsync(string workspace, string? group, ChatSessionInfo session)
            {
                if (OmpLaunch.LaunchFolderOf(session.SessionId) is { } folder && context.Host().Terminals.GetValueOrDefault(workspace)?.FirstOrDefault(tab =>
                        tab.Agent is { Kind: OmpManifest.Id } && tab.Agent.SessionId == folder) is { } open)
                {
                    await context.OpenTerminalAsync(workspace, new() { TabKey = open.TabKey });
                    return;
                }
                if (await Prepare() is not { } ready) return;
                await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready, null, session.SessionId), GroupId = group });
            }
            // Items are named OmpLaunch_continue and OmpLaunch_resume; a tap opens the menu on a touch screen, as for Pi.
            AgentLaunchMenu.Attach(button, "OmpLaunch", "Start omp", () => LaunchPresets, preset => _ = Start(preset));
            return button;
        }));
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == OmpManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (_, _) => context.Invalidate());
        context.TabDecoration(tab => AgentConfigPane.Runs(context, tab, OmpManifest.Id) ? new TabDecoration { Icon = OmpManifest.Icon } : null);
        var ide = new AgentIdeUI(context);
        context.TerminalAccessory(new(terminal => new OmpTerminalFacts(context, ide, terminal)));
        _ = Probe();
        return () => settingsWatch.Dispose();
    }
}