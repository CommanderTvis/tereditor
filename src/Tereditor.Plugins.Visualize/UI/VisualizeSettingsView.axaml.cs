using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>The plugin's settings: whether web images in agent surfaces load without a click.</summary>
internal sealed partial class VisualizeSettingsView : UserControl
{
    private readonly IPluginUIContext context;
    private readonly Switch loadWebMedia;
    private readonly IDisposable watch;

    public VisualizeSettingsView(IPluginUIContext context)
    {
        this.context = context;
        AvaloniaXamlLoader.Load(this);
        loadWebMedia = this.FindControl<Switch>("VisualizeLoadWebMedia")!;
        loadWebMedia.IsChecked = context.Settings<VisualizeSettings>().LoadWebMedia;
        loadWebMedia.CheckedChange += next => _ = Update(context.Settings<VisualizeSettings>() with { LoadWebMedia = next });
        watch = context.OnSettings<VisualizeSettings>(settings => loadWebMedia.IsChecked = settings.LoadWebMedia);
        DetachedFromVisualTree += (_, _) => watch.Dispose();
    }

    private async Task Update(VisualizeSettings settings)
    {
        try { await context.UpdateSettingsAsync(settings); }
        catch (PluginCallException error) { context.Notify(PluginNotificationKind.Error, "Couldn't save the setting", error.Message); }
    }
}