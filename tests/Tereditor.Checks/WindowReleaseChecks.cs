using System.Runtime.CompilerServices;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

using Tereditor.Checks.E2E;
using Tereditor.UI;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

/// <summary>
/// A closed workbench window is garbage: nothing app-wide keeps it. A window left reachable stays subscribed to the
/// application's resources, so every later theme change walks its whole tree. In one process that runs many cases, the
/// leaked windows once made a theme change in a later case take longer than the case's time limit.
/// </summary>
internal static class WindowReleaseChecks
{
    internal static void Run(string root)
    {
        var directory = Path.Combine(root, "window-release");
        // Secure keyboard entry has a menu item only where the system offers it; a recording coordinator offers it everywhere.
        var saved = SecureInput.Shared;
        SecureInput.Shared = new(new RecordingSecureEventInput());
        try
        {
            var first = RunApp(directory);
            ForgetTooltipTarget();
            Released(first, "a closed app's last window, after the check disposed its host, to be collected");
        }
        finally { SecureInput.Shared = saved; }
        Console.WriteLine("PASS window release: a window closed with Settings open and its menu built, and a disposed app's last window, are collected");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunApp(string directory)
    {
        using var app = new E2eWorkspace(Path.Combine(directory, "workspace"), profileRoot: Path.Combine(directory, "profile"));
        var second = CloseSecond(app);
        Released(second, "a second window closed with Settings open, its menu built and last active, to be collected while the app runs on");
        return new WeakReference(app.Window);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CloseSecond(E2eWorkspace app)
    {
        var second = app.NewWindow().Window;
        // The menu bar's items follow app-wide toggles; Settings subscribes to theme and plugin changes while it is open.
        ApplicationMenu.Build(second, second.Commands);
        second.Activate();
        second.ShowSettings("Appearance");
        E2eWorkspace.Until(() => second.OpenSettingsViews.Any());
        second.Close();
        E2eWorkspace.Until(() => !second.IsVisible && !app.Workbench.Windows.Contains(second));
        return new WeakReference(second);
    }

    // Avalonia's tooltip service keeps the last control with a tip the pointer was over, in whatever window: one slot,
    // not a leak that grows. Hovering a control in a window of its own moves that slot off the workbench.
    private static void ForgetTooltipTarget()
    {
        var decoy = new Button { Content = "Decoy" };
        ToolTip.SetTip(decoy, "Decoy");
        var window = new Window { Width = 200, Height = 100, Content = decoy };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        window.MouseMove(decoy.Bounds.Center);
        Dispatcher.UIThread.RunJobs();
        window.Close();
    }

    private static void Released(WeakReference window, string waitingFor) =>
        // Posted work and the next frame may still name the window; once they ran, a collection must free it.
        E2eWorkspace.Until(() =>
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return !window.IsAlive;
        }, waitingFor);
}