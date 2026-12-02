using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>Renders the Language pane's quiet states (services off, no plugins) as light and dark PNGs at a narrow width, for review. Not part of the suite.</summary>
internal static class LanguagePaneRender
{
    internal static void Run(string fixture, string outDirectory)
    {
        Directory.CreateDirectory(outDirectory);
        foreach (var scenario in new[] { "off", "no-plugins" })
            foreach (var theme in new[] { "light", "dark" })
            {
                var root = Path.Combine(fixture, "render-" + scenario + "-" + theme); Directory.CreateDirectory(root);
                var statePath = Path.Combine(root, ".tools", "state"); Directory.CreateDirectory(statePath);
                Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "0");
                var state = new HostStateStore(statePath);
                using var shared = new SharedState(new LocalStateAdapter(state), new(), state.Current);
                shared.Start();
                if (scenario == "off") shared.ChangeAsync(HostStateChange.Setting("lsp-enabled", "false")).GetAwaiter().GetResult();
                Tereditor.Plugins.UI.Kit.Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var pane = new Tereditor.UI.Panels.LanguagePanel(new LocalProjectAdapter(new ProjectServices(root, state)), root, _ => Task.CompletedTask, shared, openPlugins: () => { });
                var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
                var window = new Window
                {
                    Width = 320,
                    Height = 260,
                    Background = Tereditor.Plugins.UI.Kit.Ui.Terminal,
                    Content = pane,
                    RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark
                };
                window.Show();
                try
                {
                    E2E.E2eWorkspace.Until(() => pane.Idle && (scenario != "off" || pane.FindControl<StackPanel>("ServicesOff")!.IsVisible), "The pane's own inventory request did not finish.");
                    if (scenario == "no-plugins") pane.ShowInventory([]);
                    Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
                    using var frame = window.CaptureRenderedFrame();
                    var path = Path.Combine(outDirectory, $"language-{scenario}-narrow-{theme}.png");
                    frame!.Save(path, PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + path);
                }
                finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); }
            }
    }
}