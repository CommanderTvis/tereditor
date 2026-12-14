using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Freehand.UI;

/// <summary>
/// The Freehand plugin's UI half: Settings › Freehand and the terminal launcher. The agent pane is ACP's: the Freehand agent's chip there shows what the
/// host half reads (SPEC.md).
/// </summary>
public sealed class FreehandUI : PluginUIModule
{
    /// <summary>The terminal line with this host's settings: tereditor's Freehand program, the Model source's flags and the model.</summary>
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, FreehandStatus? status)
    {
        if (status is not { LaunchCommand.Length: > 0 } ready) return AgentLaunchComposition.BlockedCommand(status?.Detail is { Length: > 0 } detail ? detail : "Freehand is still being checked.");
        var settings = context.Settings<FreehandSettings>();
        return FreehandLaunch.Line(ready.LaunchCommand, new()
        {
            Model = options.Model is { Length: > 0 } model ? model : settings.Model,
            ResumeSessionId = options.ResumeSessionId ?? "",
            Contributions = context.AgentLaunchContributions(FreehandManifest.Id)
        });
    }

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        FreehandStatus? status = null;
        void Apply(FreehandStatus read)
        {
            if (Dispatcher.UIThread.CheckAccess()) { status = read; context.Invalidate(); }
            else Dispatcher.UIThread.Post(() => { status = read; context.Invalidate(); });
        }
        async Task<FreehandStatus?> Probe()
        {
            try
            {
                // Off the UI thread: the embedded host would run the status read on the caller's thread until its first real await.
                var read = await Task.Run(async () => await context.RequestAsync(FreehandContract.Status, new FreehandNoParams()));
                Apply(read);
                return read;
            }
            catch (Exception) { return null; }
        }
        context.SettingsSection(new("Freehand", FreehandManifest.Icon, () => new FreehandSettingsView(context, () => status, Apply)));
        var settingsWatch = context.OnSettings<FreehandSettings>(changed => _ = Probe());
        context.Launcher(new AgentLauncher(FreehandManifest.Id, "Freehand", FreehandManifest.Icon, options => LaunchLine(context, options, status),
            () => FreehandLaunch.Unsupported(context.Host().HostPlatform == HostPlatform.Windows) is { } unsupported ? new LauncherAvailability(false, unsupported)
                : status is null ? new LauncherAvailability(false, "Freehand is still being checked.")
                : LauncherAvailability.Of(context.AgentLaunchContributions(FreehandManifest.Id), status.Usable ? null : status.Detail, status.Usable))
        {
            // Core's Create-workspace and Project Home starts call this first, so the line uses what the host found just now. A pinned copy that is
            // not downloaded is never downloaded by a start.
            Open = async (_, _) =>
            {
                if (await Probe() is { Usable: false, Source: FreehandSources.Managed } missing) context.Notify(PluginNotificationKind.Error, missing.Detail);
                return false;
            }
        });
        _ = Probe();
        return () => settingsWatch.Dispose();
    }
}