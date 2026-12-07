using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.A2ui.UI;

/// <summary>
/// The companion pane: the tab's shown surface, drawn by the A2UI renderer over this client's session, with a header to
/// close it. Actions, edits and media go to the host half; an action no tool call waits for lands in the chat's composer.
/// </summary>
internal sealed class A2uiPane : DockPanel
{
    private readonly IPluginUIContext context;
    private readonly A2uiClients clients;
    private readonly CompanionHost host;
    private readonly TextBlock title = new() { Classes = { "a2ui-pane-title" }, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
    private readonly ContentControl body = new();
    private readonly ViewHost viewHost;
    private A2uiSurfaceView? view;
    private (A2uiSession Session, string Surface)? shown;

    public A2uiPane(IPluginUIContext context, A2uiClients clients, CompanionHost host)
    {
        this.context = context; this.clients = clients; this.host = host;
        viewHost = new ViewHost(context, host, this);
        Name = "A2uiPane";
        var close = new Button { Content = "Close", Classes = { "a2ui-button" }, Margin = new Thickness(8, 0, 0, 0) };
        Avalonia.Automation.AutomationProperties.SetName(close, "Close this surface");
        close.Click += (_, _) => CloseShown();
        var header = new DockPanel { Margin = new Thickness(12, 8, 12, 4) };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(title);
        SetDock(header, Dock.Top);
        Children.Add(header);
        Children.Add(body);
    }

    internal A2uiSurfaceView? View => view;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        clients.Changed += Refresh;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        clients.Changed -= Refresh;
    }

    private void Refresh()
    {
        var client = clients.Get(host);
        var surface = client?.Shown;
        title.Text = surface is null ? "No surface" : A2uiClients.Title(surface);
        if (client is null || surface is null)
        {
            shown = null;
            view = null;
            body.Content = new TextBlock { Text = "The agent has closed its surfaces.", Classes = { "a2ui-status" }, Margin = new Thickness(12) };
            return;
        }
        // The same surface keeps its view, which patches itself on the session's change.
        if (shown is { } current && ReferenceEquals(current.Session, client.Session) && current.Surface == surface.Id) return;
        shown = (client.Session, surface.Id);
        view = new A2uiSurfaceView(client.Session, surface.Id, viewHost);
        body.Content = view;
    }

    private void CloseShown()
    {
        if (shown is not { } current) return;
        _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(A2uiContract.Close, new A2uiCloseParams(host.WorkspaceId, host.TabKey, current.Surface)); }
            catch (PluginCallException error) { context.Log.Debug("The surface was not closed: " + error.Message); }
        });
    }

    /// <summary>The renderer's way out: every call that waits goes through the host half off the UI thread.</summary>
    internal sealed class ViewHost(IPluginUIContext context, CompanionHost host, Control anchor) : IA2uiViewHost
    {
        public bool LoadWebMediaAutomatically => context.Settings<A2uiSettings>().LoadWebMedia;

        public void Send(IReadOnlyList<JsonObject> messages)
        {
            var array = new JsonArray([.. messages.Select(message => (JsonNode)message.DeepClone())]);
            _ = Task.Run(async () =>
            {
                A2uiSendResult result;
                try
                {
                    using var document = JsonDocument.Parse(array.ToJsonString());
                    result = await context.RequestAsync(A2uiContract.Send, new A2uiSendParams(host.WorkspaceId, host.TabKey, document.RootElement.Clone()));
                }
                catch (PluginCallException error)
                {
                    context.Log.Debug("The action did not reach the agent: " + error.Message);
                    return;
                }
                if (result.Prompt is { } prompt) Dispatcher.UIThread.Post(() => Prompt(prompt));
            });
        }

        private void Prompt(string text)
        {
            if (ChatPrompts.Insert(host.WorkspaceId, host.TabKey, text)) return;
            context.CopyText(text, "The action was copied. Paste it into the agent's prompt.");
        }

        public void Edited(string surfaceId, string path, JsonNode? value)
        {
            var json = value?.ToJsonString();
            _ = Task.Run(async () =>
            {
                try
                {
                    JsonElement? element = null;
                    if (json is not null)
                    {
                        using var document = JsonDocument.Parse(json);
                        element = document.RootElement.Clone();
                    }
                    await context.RequestAsync(A2uiContract.Edit, new A2uiEditParams(host.WorkspaceId, host.TabKey, surfaceId, path, element));
                }
                catch (PluginCallException error) { context.Log.Debug("The edit did not reach the host: " + error.Message); }
            });
        }

        public async Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token)
        {
            var result = await Task.Run(async () => await context.RequestAsync(A2uiContract.Media, new A2uiMediaParams(host.WorkspaceId, host.TabKey, url), token), token);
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
}