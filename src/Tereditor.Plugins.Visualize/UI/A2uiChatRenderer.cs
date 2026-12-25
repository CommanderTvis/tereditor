using System.Text.Json.Nodes;

using Avalonia.Controls;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// Draws A2UI in chat replies and tool results as live controls while the plugin is on. Each row owns a client engine
/// session and its surface views; a streamed payload that grows applies only its new messages. A button press goes to
/// the chat through <see cref="A2uiDelivery"/> like the pane's (sent when the chat is idle, held while it works or asks
/// something), with a notification when it waits; without a mounted chat it goes into the composer, unsent. Edits stay
/// local. Web images follow the plugin's setting; local files do not load here. UI thread only.
/// </summary>
internal sealed class A2uiChatRenderer(Func<bool> loadWebMedia, A2uiDelivery delivery, Action<string> notify) : ChatInlineRenderer
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 10 * 1024 * 1024 };

    internal sealed class Embed : StackPanel
    {
        public Embed(IA2uiViewHost host) { Spacing = 8; Host = host; }

        public IA2uiViewHost Host { get; }
        public A2uiSession Session { get; } = new();
        public string Payload { get; set; } = "";
        public Dictionary<string, A2uiSurfaceView> Views { get; } = new(StringComparer.Ordinal);
    }

    public override Control Create(IChatInlineHost host) => new Embed(new Host(host, loadWebMedia, delivery, notify));

    public override void Update(Control control, string payload)
    {
        var embed = (Embed)control;
        if (embed.Payload.Length > 0 && payload.StartsWith(embed.Payload + "\n", StringComparison.Ordinal))
            embed.Session.ProcessPayload(payload[(embed.Payload.Length + 1)..]);
        else
        {
            embed.Session.Restore(null);
            embed.Session.ProcessPayload(payload);
        }
        embed.Session.TakeOutbox();
        embed.Payload = payload;
        foreach (var gone in embed.Views.Keys.Where(surfaceId => embed.Session.Surface(surfaceId) is null).ToArray())
        {
            embed.Children.Remove(embed.Views[gone]);
            embed.Views.Remove(gone);
        }
        foreach (var surface in embed.Session.Surfaces)
            if (!embed.Views.ContainsKey(surface.Id))
            {
                var view = new A2uiSurfaceView(embed.Session, surface.Id, embed.Host, scrolls: false);
                embed.Views[surface.Id] = view;
                embed.Children.Add(view);
            }
    }

    /// <summary>One line, the same shape the host half types into a terminal.</summary>
    internal static string PromptText(JsonObject action)
    {
        var name = action["name"]?.GetValue<string>() ?? "";
        var text = $"[A2UI action \"{name}\" on surface {action["surfaceId"]?.GetValue<string>()}] {action.ToJsonString()}";
        text = new string([.. text.Select(character => char.IsControl(character) ? ' ' : character)]);
        return text.Length <= 4000 ? text : text[..4000] + "…";
    }

    private sealed class Host(IChatInlineHost chat, Func<bool> loadWebMedia, A2uiDelivery delivery, Action<string> notify) : IA2uiViewHost
    {
        public bool LoadWebMediaAutomatically => loadWebMedia();

        public void Send(IReadOnlyList<JsonObject> messages, bool userAction)
        {
            foreach (var message in messages)
            {
                if (message["action"] is not JsonObject action) continue;
                if (userAction && A2uiDelivery.Delivers(chat.WorkspaceId, chat.ChatId)) _ = Deliver(PromptText(action));
                else chat.Prompt(PromptText(action));
            }
        }

        private async Task Deliver(string text)
        {
            await delivery.Add(chat.WorkspaceId, chat.ChatId, text);
            if (delivery.Note(chat.WorkspaceId, chat.ChatId) is { } note) notify(note);
        }

        public void Edited(string surfaceId, string path, JsonNode? value) { }

        public async Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token)
        {
            if (A2uiUrls.Media(url) is not { Kind: A2uiMediaKind.Web } media) return null;
            return await Task.Run(async () =>
            {
                try
                {
                    using var response = await Http.GetAsync(media.Url, token);
                    if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) return null;
                    return new A2uiMediaBytes(await response.Content.ReadAsByteArrayAsync(token), response.Content.Headers.ContentType.MediaType);
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested) { return null; }
            }, token);
        }

        public void OpenUrl(string url) => chat.OpenUrl(url);

        public void OpenMedia(string surfaceId, string url)
        {
            if (A2uiUrls.Media(url) is { Kind: A2uiMediaKind.Web } media) OpenUrl(media.Url);
        }
    }
}