using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>The renderer's way out: every call that waits goes through the host half off the UI thread. One per pane, shared by its surfaces.</summary>
internal sealed class SurfaceViewHost(IPluginUIContext context, CompanionHost host, A2uiDelivery delivery, Control anchor) : IA2uiViewHost
{
    // Edits and actions reach the host in the order the user made them, so a2ui_read ends on the final value.
    private Task tail = Task.CompletedTask;

    private void Enqueue(Func<Task> work)
    {
        var previous = tail;
        tail = Task.Run(async () =>
        {
            await previous;
            try { await work(); }
            catch (PluginCallException error) { context.Log.Debug("The surface did not reach the host: " + error.Message); }
        });
    }

    public bool LoadWebMediaAutomatically => context.Settings<VisualizeSettings>().LoadWebMedia;

    public void Send(IReadOnlyList<JsonObject> messages, bool userAction)
    {
        var json = new JsonArray([.. messages.Select(message => (JsonNode)message.DeepClone())]).ToJsonString();
        // Only the user's own press is sent on their behalf, and only where this client sees the agent's prompt.
        var delivers = userAction && A2uiDelivery.Delivers(host.WorkspaceId, host.TabKey);
        Enqueue(async () =>
        {
            JsonElement element;
            using (var document = JsonDocument.Parse(json)) element = document.RootElement.Clone();
            var result = await context.RequestAsync(VisualizeContract.Send, new A2uiSendParams(host.WorkspaceId, host.TabKey, element) { ClientDelivers = delivers });
            if (result.Prompt is { } prompt) Dispatcher.UIThread.Post(() => Deliver(prompt, delivers));
            else if (result.Typed && userAction) Dispatcher.UIThread.Post(() => delivery.Say(host.WorkspaceId, host.TabKey, A2uiDelivery.TypedNote));
        });
    }

    private void Deliver(string text, bool delivers)
    {
        if (delivers)
        {
            _ = delivery.Add(host.WorkspaceId, host.TabKey, text);
            return;
        }
        if (ChatPrompts.Insert(host.WorkspaceId, host.TabKey, text)) return;
        context.CopyText(text, "The action was copied. Paste it into the agent's prompt.");
    }

    public void Edited(string surfaceId, string path, JsonNode? value)
    {
        var json = value?.ToJsonString();
        Enqueue(async () =>
        {
            JsonElement? element = null;
            if (json is not null)
            {
                using var document = JsonDocument.Parse(json);
                element = document.RootElement.Clone();
            }
            await context.RequestAsync(VisualizeContract.Edit, new A2uiEditParams(host.WorkspaceId, host.TabKey, surfaceId, path, element));
        });
    }

    public async Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token)
    {
        var result = await Task.Run(async () => await context.RequestAsync(VisualizeContract.Media, new A2uiMediaParams(host.WorkspaceId, host.TabKey, url), token), token);
        if (result.Base64 is not { } base64) return null;
        return await Task.Run(() => new A2uiMediaBytes(Convert.FromBase64String(base64), result.MimeType), token);
    }

    public void OpenUrl(string url)
    {
        if (A2uiUrls.Link(url) is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && TopLevel.GetTopLevel(anchor)?.Launcher is { } launcher) _ = launcher.LaunchUriAsync(uri);
    }

    /// <summary>A video or audio card's Open: a web address opens in the browser, a local file is revealed.</summary>
    public void OpenMedia(string surfaceId, string url)
    {
        if (A2uiUrls.Media(url) is not { } media) return;
        switch (media.Kind)
        {
            case A2uiMediaKind.Web: OpenUrl(media.Url); break;
            case A2uiMediaKind.Absolute: _ = Reveal(media.Url); break;
            case A2uiMediaKind.Relative:
                if (context.Host().Workspaces.Values.SelectMany(list => list).FirstOrDefault(workspace => workspace.Id == host.WorkspaceId) is { } workspace)
                    _ = Reveal(Path.Combine(workspace.Path, media.Url));
                break;
        }
    }

    private async Task Reveal(string path)
    {
        try { await context.RevealAsync(path); }
        catch (Exception error) when (error is PluginCallException or IOException or InvalidOperationException) { context.Notify(PluginNotificationKind.Error, "Couldn't show the file", error.Message); }
    }
}
