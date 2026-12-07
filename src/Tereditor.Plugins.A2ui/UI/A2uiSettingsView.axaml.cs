using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.A2ui.UI;

/// <summary>The plugin's settings: whether web images in agent surfaces load without a click.</summary>
internal sealed partial class A2uiSettingsView : UserControl
{
    private readonly IPluginUIContext context;
    private readonly Switch loadWebMedia;
    private readonly IDisposable watch;

    public A2uiSettingsView(IPluginUIContext context)
    {
        this.context = context;
        AvaloniaXamlLoader.Load(this);
        loadWebMedia = this.FindControl<Switch>("A2uiLoadWebMedia")!;
        loadWebMedia.IsChecked = context.Settings<A2uiSettings>().LoadWebMedia;
        loadWebMedia.CheckedChange += next => _ = Update(context.Settings<A2uiSettings>() with { LoadWebMedia = next });
        watch = context.OnSettings<A2uiSettings>(settings => loadWebMedia.IsChecked = settings.LoadWebMedia);
        DetachedFromVisualTree += (_, _) => watch.Dispose();
    }

    private async Task Update(A2uiSettings settings)
    {
        try { await context.UpdateSettingsAsync(settings); }
        catch (PluginCallException error) { context.Notify(PluginNotificationKind.Error, "Couldn't save the setting", error.Message); }
    }
}