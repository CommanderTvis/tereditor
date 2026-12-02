using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Omp.UI;

/// <summary>
/// The omp plugin's UI half: Settings › omp, the side tool, the agent launcher and its start action, the tab
/// icon of terminals running omp and their IDE context switch.
/// </summary>
public sealed class OmpUI : PluginUIModule
{
    /// <summary>
    /// The launch line with this host's settings; every new launch gets its own session folder. A resume <paramref name="preset"/> keeps omp's own
    /// session store instead: a new folder holds nothing to continue or pick from.
    /// </summary>
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, OmpStatus? status = null, AgentLaunchPreset? preset = null)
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
            SessionId = preset is not null ? null : resume ?? OmpLaunch.NewSessionId(),
            Continue = resume is not null || preset?.Id == AgentLaunchMenu.Continue.Id,
            Resume = preset?.Id == AgentLaunchMenu.Resume.Id,
            SystemPrompt = options.SystemPrompt,
            IdeExtension = status?.IdeExtension,
            InitialPrompt = options.InitialPrompt,
            Images = options.Images,
            Contributions = context.AgentLaunchContributions(OmpManifest.Id)
        });
    }

    /// <summary>The start button's menu: <c>-c</c> continues the project's newest session, a bare <c>-r</c> opens omp's own picker in the terminal (omp 19.2.1).</summary>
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
            // Core's Create-workspace and Project Home starts call this first: the download finishes before the terminal line is built.
            Open = async (workspace, options) =>
            {
                await Prepare();
                return false;
            },
            CreateIcon = (size, color) => new OmpGlyph(context, size, color as ISolidColorBrush),
            Models = () => [.. OmpLaunch.ModelSuggestions.Select(model => new LauncherModel(model, model))]
        });
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("omp-launch", (workspace, group) =>
        {
            var button = AgentConfigPane.StartButton("NewOmp", "Start omp", "Start omp (early support)", new OmpGlyph(context, 16));
            async Task Start(AgentLaunchPreset? preset)
            {
                if (await Prepare() is not { } ready) return;
                await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready, preset), GroupId = group });
            }
            // Items are named OmpLaunch_continue and OmpLaunch_resume; a tap opens the menu on a touch screen, as for Pi.
            AgentLaunchMenu.Attach(button, "OmpLaunch", "Start omp", () => LaunchPresets, preset => _ = Start(preset));
            return button;
        }));
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == OmpManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (_, _) => context.Invalidate());
        context.TabDecoration(tab => AgentConfigPane.Runs(context, tab, OmpManifest.Id) ? new TabDecoration { Icon = OmpManifest.Icon } : null);
        var ide = new OmpIdeUI(context);
        context.TerminalAccessory(new(terminal => new OmpTerminalFacts(context, ide, terminal)));
        _ = Probe();
        return () => settingsWatch.Dispose();
    }
}