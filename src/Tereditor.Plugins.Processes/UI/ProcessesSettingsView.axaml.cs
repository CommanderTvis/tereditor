using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Processes.UI;

internal sealed partial class ProcessesSettingsView : StackPanel
{
    internal ProcessesSettingsView(IPluginUIContext context)
        : this(context, async token => (await context.RequestAsync(ProcessesContract.Limits, new MemoryLimitsParams(), token)).Automatic) { }

    /// <param name="context">The plugin's UI context.</param>
    /// <param name="automatic">Reads the guard's automatic limits from the host; checks substitute a host.</param>
    internal ProcessesSettingsView(IPluginUIContext context, Func<CancellationToken, Task<AutomaticMemoryLimits?>> automatic)
    {
        AvaloniaXamlLoader.Load(this);
        var stopChildren = this.FindControl<CheckBox>("ProcessesStopAgentChildren")!;
        stopChildren.Click += (_, _) => _ = UpdateAsync(stopChildren.IsChecked == true);
        async Task UpdateAsync(bool value)
        {
            try { await context.UpdateSettingsAsync(context.Settings<ProcessesSettings>() with { StopAgentChildren = value }); }
            catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't change the Processes setting"); }
        }

        async Task Save(Func<ProcessesSettings, ProcessesSettings> change)
        {
            try { await context.UpdateSettingsAsync(change(context.Settings<ProcessesSettings>())); }
            catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't change the Processes setting"); }
        }

        var guard = this.FindControl<Switch>("ProcessesMemoryGuard")!;
        var limits = this.FindControl<StackPanel>("ProcessesMemoryLimits")!;
        guard.CheckedChange += on => { if (on != context.Settings<ProcessesSettings>().MemoryGuard) _ = Save(settings => settings with { MemoryGuard = on }); };
        var syncing = false;
        // The host's automatic limits, once it has told them; until then the automatic choice is a neutral "Automatic".
        AutomaticMemoryLimits? known = null;
        // A limit is automatic (0) or a fixed size in GB, shown as one choice list.
        Action<ProcessesSettings> Limit(string name, Func<AutomaticMemoryLimits, string> automaticText, int[] gigabytes, Func<ProcessesSettings, int> read, Func<ProcessesSettings, int, ProcessesSettings> write, bool canBeOff = false)
        {
            var box = this.FindControl<ComboBox>(name)!;
            var sizes = new[] { 0 }.Concat(gigabytes.Select(gb => gb * 1024)).Concat(canBeOff ? [TerminalLimit.NoLimit] : []).ToArray();
            string[]? shown = null;
            box.SelectionChanged += (_, _) =>
            {
                if (syncing || box.SelectedIndex < 0) return;
                var size = sizes[box.SelectedIndex];
                if (read(context.Settings<ProcessesSettings>()) != size) _ = Save(settings => write(settings, size));
            };
            // Called while syncing, so replacing the labels never saves a choice the user did not make.
            return settings =>
            {
                var labels = Choices(known is null ? null : automaticText(known), gigabytes, known?.PhysicalBytes ?? 0, canBeOff);
                if (shown is null || !labels.SequenceEqual(shown)) box.ItemsSource = shown = labels;
                box.SelectedIndex = Math.Max(0, Array.IndexOf(sizes, read(settings)));
            };
        }
        var showPerTerminal = Limit("ProcessesMemoryPerTerminal", facts => facts.PerTerminal, [2, 4, 8, 16, 32, 64], settings => settings.PerTerminalMb, (settings, size) => settings with { PerTerminalMb = size });
        var showTotal = Limit("ProcessesMemoryTotal", facts => facts.Total, [8, 16, 32, 64, 128], settings => settings.TotalMb, (settings, size) => settings with { TotalMb = size }, canBeOff: true);
        var protect = this.FindControl<TextBox>("ProcessesMemoryProtect")!;
        string Names(ProcessesSettings settings) => string.Join(", ", settings.Protect);
        void Commit()
        {
            var names = (protect.Text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (string.Join(", ", names) != Names(context.Settings<ProcessesSettings>())) _ = Save(settings => settings with { Protect = names });
        }
        protect.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { protect.Text = Names(context.Settings<ProcessesSettings>()); e.Handled = true; }
            else if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
        };
        protect.LostFocus += (_, _) => Commit();

        // Settings arrive with the host's snapshot; the controls update in place.
        void Render(ProcessesSettings settings)
        {
            stopChildren.IsChecked = settings.StopAgentChildren;
            syncing = true;
            try
            {
                guard.IsChecked = settings.MemoryGuard;
                limits.IsVisible = settings.MemoryGuard;
                showPerTerminal(settings);
                showTotal(settings);
                if (!protect.IsFocused) protect.Text = Names(settings);
            }
            finally { syncing = false; }
        }
        Render(context.Settings<ProcessesSettings>());
        IDisposable? subscription = null;
        CancellationTokenSource? reading = null;
        AttachedToVisualTree += (_, _) =>
        {
            Render(context.Settings<ProcessesSettings>());
            subscription ??= context.OnSettings<ProcessesSettings>(Render);
            if (known is null && reading is null) _ = ReadAutomaticAsync((reading = new()).Token);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            subscription?.Dispose();
            subscription = null;
            reading?.Cancel(); reading?.Dispose(); reading = null;
        };

        // The host computes the automatic limits from its own memory (a remote or browser client never uses its own). The request leaves the UI
        // thread, since the embedded host answers on the caller's thread.
        async Task ReadAutomaticAsync(CancellationToken token)
        {
            AutomaticMemoryLimits? result;
            try { result = await Task.Run(() => automatic(token), token); }
            // An older host, or one without terminals or a known memory size: the neutral label stays.
            catch (Exception) { return; }
            if (token.IsCancellationRequested || result is null) return;
            known = result;
            Render(context.Settings<ProcessesSettings>());
        }
    }

    /// <summary>
    /// The labels of one limit's choice list: the automatic choice ("Automatic: 8 GB (a third of 24 GB)", or a plain "Automatic" while the host has
    /// not said), then each fixed size, marked when it is more than the host's memory.
    /// </summary>
    /// <param name="automatic">The host's automatic limit in words, or null while unknown.</param>
    /// <param name="gigabytes">The fixed sizes.</param>
    /// <param name="canBeOff">Whether the list ends with "Off" (no limit at all).</param>
    /// <param name="physical">The host's physical memory in bytes, 0 while unknown.</param>
    internal static string[] Choices(string? automatic, int[] gigabytes, long physical, bool canBeOff = false) =>
        [automatic is null ? "Automatic" : "Automatic: " + automatic,
            .. gigabytes.Select(gb => physical > 0 && (long)gb << 30 > physical ? $"{gb} GB (more than this host's {Gb(physical)})" : gb + " GB"),
            .. canBeOff ? new[] { "Off" } : []];

    // As the automatic labels name the host's memory: GiB with one decimal ("15.5 GB").
    private static string Gb(long bytes) => (bytes / (double)(1L << 30)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
}