using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The A2UI surfaces a reply or a tool result carried (<see cref="ChatA2ui"/>), drawn inline under the row. Each row
/// owns a client engine session and live renderer views, kept across layouts so input, focus and caret survive; a
/// streamed payload that grows applies only its new messages. An action goes into the composer, unsent. Edits stay
/// local. Web images wait for a click; local files do not load here. UI thread only.
/// </summary>
internal sealed class ChatInlineA2ui(Action<string> prompt)
{
    internal const int MaxRows = 50;

    internal sealed class Embed : StackPanel
    {
        public Embed() { Spacing = 8; Classes.Add("chat-a2ui"); }

        public A2uiSession Session { get; } = new();
        public string Payload { get; set; } = "";
        public double Reported { get; set; } = -1;
        public Dictionary<string, A2uiSurfaceView> Views { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Embed> embeds = new(StringComparer.Ordinal);
    private readonly Host host = new(prompt);

    /// <summary>Raised when an embed's height changes after its row was laid out (a tab switch, a validation message).</summary>
    internal event Action<string>? Resized;

    internal static string? PayloadOf(ChatItem item) => item switch
    {
        ChatAssistantItem { A2ui: { Length: > 0 } payload } => payload,
        ChatToolItem { A2ui: { Length: > 0 } payload } => payload,
        _ => null
    };

    internal IEnumerable<(string Id, Embed Control)> All => embeds.Select(pair => (pair.Key, pair.Value));

    internal Embed? Get(string id) => embeds.GetValueOrDefault(id);

    /// <summary>The row's embed, brought up to date with the item's payload; null when the item carries none.</summary>
    internal Embed? For(string id, ChatItem item, Panel parent)
    {
        if (PayloadOf(item) is not { } payload)
        {
            Drop(id, parent);
            return null;
        }
        if (!embeds.TryGetValue(id, out var embed))
        {
            if (embeds.Count >= MaxRows) return null;
            embeds[id] = embed = new Embed();
            parent.Children.Add(embed);
        }
        if (embed.Payload == payload) return embed;
        if (embed.Payload.Length > 0 && payload.StartsWith(embed.Payload + "\n", StringComparison.Ordinal))
            embed.Session.ProcessPayload(payload[(embed.Payload.Length + 1)..]);
        else
        {
            embed.Session.Restore(null);
            embed.Session.ProcessPayload(payload);
        }
        embed.Session.TakeOutbox();
        embed.Payload = payload;
        Sync(embed);
        return embed;
    }

    private void Sync(Embed embed)
    {
        foreach (var gone in embed.Views.Keys.Where(surfaceId => embed.Session.Surface(surfaceId) is null).ToArray())
        {
            embed.Children.Remove(embed.Views[gone]);
            embed.Views.Remove(gone);
        }
        foreach (var surface in embed.Session.Surfaces)
            if (!embed.Views.ContainsKey(surface.Id))
            {
                var view = new A2uiSurfaceView(embed.Session, surface.Id, host, scrolls: false);
                embed.Views[surface.Id] = view;
                embed.Children.Add(view);
            }
    }

    /// <summary>The embed's height at a width, measured now; the list reserves it in the row.</summary>
    internal static double Measure(Embed embed, double width)
    {
        embed.Measure(new Size(Math.Max(0, width), double.PositiveInfinity));
        embed.Reported = Math.Ceiling(embed.DesiredSize.Height);
        return embed.Reported;
    }

    /// <summary>Places an embed in its row's slot, or hides it; a height that moved since layout asks for the row again.</summary>
    internal void Arrange(string id, Embed embed, Rect? slot)
    {
        embed.IsVisible = slot is not null;
        if (slot is not { } bounds) return;
        embed.Measure(new Size(bounds.Width, double.PositiveInfinity));
        var height = Math.Ceiling(embed.DesiredSize.Height);
        embed.Arrange(bounds.WithHeight(Math.Max(height, bounds.Height)));
        if (Math.Abs(height - embed.Reported) > 0.5) Dispatcher.UIThread.Post(() => Resized?.Invoke(id));
    }

    internal void Drop(string id, Panel parent)
    {
        if (!embeds.Remove(id, out var embed)) return;
        parent.Children.Remove(embed);
    }

    internal void Clear(Panel parent)
    {
        foreach (var embed in embeds.Values) parent.Children.Remove(embed);
        embeds.Clear();
    }

    /// <summary>Whether a control sits inside an embed, so the list leaves its pointer and keys alone.</summary>
    internal static bool Inside(object? source) => source is Visual visual && visual.FindAncestorOfType<Embed>(includeSelf: true) is not null;

    /// <summary>One line, the same shape the Agent UI pane types into a terminal.</summary>
    internal static string PromptText(JsonObject action)
    {
        var name = action["name"]?.GetValue<string>() ?? "";
        var text = $"[A2UI action \"{name}\" on surface {action["surfaceId"]?.GetValue<string>()}] {action.ToJsonString()}";
        text = new string([.. text.Select(character => char.IsControl(character) ? ' ' : character)]);
        return text.Length <= 4000 ? text : text[..4000] + "…";
    }

    private sealed class Host(Action<string> prompt) : IA2uiViewHost
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 10 * 1024 * 1024 };

        public bool LoadWebMediaAutomatically => false;

        public void Send(IReadOnlyList<JsonObject> messages)
        {
            foreach (var message in messages)
                if (message["action"] is JsonObject action) prompt(PromptText(action));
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

        public void OpenUrl(string url) => Opener?.Invoke(url);

        public void OpenMedia(string surfaceId, string url)
        {
            if (A2uiUrls.Media(url) is { Kind: A2uiMediaKind.Web } media) OpenUrl(media.Url);
        }

        public Action<string>? Opener { get; set; }
    }

    /// <summary>Opens a confirmed http or https link (the view's launcher).</summary>
    internal Action<string>? Opener { get => host.Opener; set => host.Opener = value; }
}