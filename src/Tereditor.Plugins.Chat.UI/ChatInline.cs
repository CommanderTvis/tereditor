using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Chat;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>What a chat view gives an inline renderer: the composer and the link opener.</summary>
public interface IChatInlineHost
{
    /// <summary>Puts text in the composer for the user to send; nothing is sent.</summary>
    void Prompt(string text);

    /// <summary>The chat's workspace, so a renderer can send through its <c>AgentPrompts</c> target.</summary>
    string WorkspaceId { get; }

    /// <summary>The chat's id, its tab key.</summary>
    string ChatId { get; }

    /// <summary>Opens an http or https link the user confirmed.</summary>
    void OpenUrl(string url);
}

/// <summary>
/// Draws the A2UI payload (<see cref="ChatA2ui"/>) a reply or tool result carried, as a live control under the row. The
/// Visualize plugin registers one while it is on (<see cref="ChatInlineRenderers"/>); without one the chat shows the
/// payload as plain text. UI thread only.
/// </summary>
public abstract class ChatInlineRenderer
{
    /// <summary>A new control for one row.</summary>
    public abstract Control Create(IChatInlineHost host);

    /// <summary>Brings a control this renderer made up to date with the row's payload; a streamed payload only grows.</summary>
    public abstract void Update(Control control, string payload);
}

/// <summary>The inline renderer plugins registered. Chat views follow a change at once. UI thread only.</summary>
public static class ChatInlineRenderers
{
    private static readonly List<ChatInlineRenderer> registered = [];

    /// <summary>The A2UI renderer, or null while no plugin provides one.</summary>
    public static ChatInlineRenderer? A2ui => registered.Count > 0 ? registered[^1] : null;

    /// <summary>Raised when <see cref="A2ui"/> changes.</summary>
    public static event Action? Changed;

    /// <summary>Registers an A2UI renderer until the result is disposed.</summary>
    public static IDisposable RegisterA2ui(ChatInlineRenderer renderer)
    {
        registered.Add(renderer);
        Changed?.Invoke();
        return new Registration(renderer);
    }

    private sealed class Registration(ChatInlineRenderer renderer) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            registered.Remove(renderer);
            Changed?.Invoke();
        }
    }
}

/// <summary>The payload as text, for a chat with no A2UI renderer: nothing is parsed, loaded or run.</summary>
internal sealed class ChatPlainPayload : ChatInlineRenderer
{
    internal const int MaxChars = 4000;

    public override Control Create(IChatInlineHost host) =>
        new SelectableTextBlock { Classes = { "chat-a2ui-plain" }, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.CodeFont, FontSize = 12, Foreground = Ui.Muted };

    public override void Update(Control control, string payload) =>
        ((SelectableTextBlock)control).Text = payload.Length <= MaxChars ? payload : payload[..MaxChars] + "…";
}

/// <summary>
/// The rows' inline payloads, each drawn by the registered renderer (or as plain text) in a slot the row layout reserves.
/// An embed is kept across layouts so input, focus and caret survive; a renderer change makes them again.
/// </summary>
internal sealed class ChatInline(IChatInlineHost host)
{
    internal const int MaxRows = 50;
    private static readonly ChatPlainPayload Plain = new();

    internal sealed class Embed : Decorator
    {
        public Embed(ChatInlineRenderer renderer) { Renderer = renderer; Classes.Add("chat-a2ui"); }

        public ChatInlineRenderer Renderer { get; }
        public string Payload { get; set; } = "";
        public double Reported { get; set; } = -1;
    }

    private readonly Dictionary<string, Embed> embeds = new(StringComparer.Ordinal);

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
        var renderer = ChatInlineRenderers.A2ui ?? Plain;
        if (embeds.TryGetValue(id, out var embed) && !ReferenceEquals(embed.Renderer, renderer))
        {
            Drop(id, parent);
            embed = null;
        }
        if (embed is null)
        {
            if (embeds.Count >= MaxRows) return null;
            embeds[id] = embed = new Embed(renderer) { Child = renderer.Create(host) };
            parent.Children.Add(embed);
        }
        if (embed.Payload == payload) return embed;
        renderer.Update(embed.Child!, payload);
        embed.Payload = payload;
        return embed;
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
}