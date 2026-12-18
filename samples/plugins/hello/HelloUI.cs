using System.Text;

using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Samples.Hello;

/// <summary>
/// The UI half: it runs in the same process as the host half, and tereditor shows what it draws. Its side tool reads a
/// file from the plugin's assets, shows the counter as the host half publishes it, and adds one with a button.
/// </summary>
public sealed class HelloUI : PluginUIModule
{
    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        context.SideTool(new("hello", _ => View(context)));
        return null;
    }

    private static Control View(IPluginUIContext context)
    {
        var note = Ui.Text("", Ui.Muted);
        var counter = Ui.Text("Counter: …", Ui.TextBrush);
        counter.Name = "HelloCounter";
        var add = Ui.Button("Add one", () => _ = AddOne(context));
        add.Name = "HelloAdd";
        var panel = new StackPanel { Name = "HelloView", Spacing = 8, Margin = new(12) };
        panel.Children.Add(Ui.Text("Hello", Ui.TextBrush, 16));
        panel.Children.Add(note);
        panel.Children.Add(counter);
        panel.Children.Add(add);
        var subscription = context.Subscribe(HelloContract.Counter, count => counter.Text = $"Counter: {count.Value}");
        panel.DetachedFromVisualTree += (_, _) => subscription.Dispose();
        _ = ReadNote(context, note);
        return panel;
    }

    // The UI half calls its own host half's method; the result also arrives on the channel, which updates the view.
    private static async Task AddOne(IPluginUIContext context)
    {
        try { await context.RequestAsync(HelloContract.Increment, new CountParams()); }
        catch (PluginCallException error) { context.Log.Error("Add one failed: " + error.Message); }
    }

    private static async Task ReadNote(IPluginUIContext context, TextBlock note)
    {
        try { note.Text = Encoding.UTF8.GetString(await context.ReadAssetAsync("note.txt")).Trim(); }
        catch (Exception error) { context.Log.Warn("The note could not be read: " + error.Message); }
    }
}