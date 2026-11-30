using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Providers;
using Tereditor.UI.Browser;

namespace Tereditor.Browser.Checks;

// The seam between Settings › Plugins › Model providers and the Pi inside a Playground tab, driven the way the pages drive it:
// plugin calls on the tab's own host. tabpi-browser.mjs records what leaves the page.
internal static partial class BrowserChecks
{
    private const string Client = "browser-checks";

    private static IPluginService TabPlugins => BrowserSession.Current!.Workbench!.Plugins!;

    private static async Task<object?> Call(string plugin, string method, object parameters) =>
        await TabPlugins.CallAsync(new PluginCallRequest(plugin, method, parameters, Client));

    [JSExport]
    public static async Task SaveModelKey(string id, string key) => await Call("providers", "saveModelKey", new SaveModelKeyParams(id, key));

    [JSExport]
    public static async Task RemoveModelKey(string id) => await Call("providers", "removeModelKey", new ModelProviderParams(id));

    [JSExport]
    public static async Task SetModelSource(string agent, string? provider) => await Call("providers", "setModelSource", new SetModelSourceParams(agent, provider));

    /// <summary>Opens (or reuses) a Pi chat in the tab's project and sends it a message.</summary>
    [JSExport]
    public static async Task PiSay(string chatId, string text)
    {
        await Call("pi", "chatOpen", new ChatOpenParams(TabHost.ProjectRoot, chatId));
        await Call("pi", "chatSend", new ChatSendParams(TabHost.ProjectRoot, chatId, text));
    }

    /// <summary>Everything the chat has shown, each push with its own fields.</summary>
    [JSExport]
    public static async Task<string> PiChatText(string chatId)
    {
        var pushes = (IEnumerable<ChatPush>)PluginJsonConvert(await Call("pi", "chatSnapshot", new ChatKey(TabHost.ProjectRoot, chatId)));
        return string.Join("\n", pushes.Select(push => JsonSerializer.Serialize(push, push.GetType())));
    }

    [JSExport]
    public static async Task<bool> TabFileExists(string path) => await Task.Run(() => File.Exists(path));

    [JSExport]
    public static Task<string> TabHome() => Task.FromResult(Environment.GetEnvironmentVariable("HOME") ?? "");

    [JSExport]
    public static async Task SaveTabDisk() => await TabGit.SaveAsync();

    private static IReadOnlyList<ChatPush> PluginJsonConvert(object? value) => Tereditor.Plugins.Api.PluginJson.Convert<IReadOnlyList<ChatPush>>(value);
}
