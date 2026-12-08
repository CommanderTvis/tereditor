using System.Text.Json.Nodes;

namespace Tereditor.A2ui.Avalonia;

/// <summary>The bytes of a media URL the host loaded, with its media type when known.</summary>
public sealed record A2uiMediaBytes(byte[] Bytes, string? MimeType);

/// <summary>
/// What a rendered surface needs from whoever shows it: where the user's actions and edits go, and how media and links
/// open. Every member is called on the UI thread and must not block it.
/// </summary>
public interface IA2uiViewHost
{
    /// <summary>Renderer-to-agent messages: actions, routed function calls and render errors.</summary>
    /// <param name="messages">The messages, in order.</param>
    /// <param name="userAction">
    /// True only for the messages a user's own press of a Button produced, never for what the surface emitted while it
    /// drew; only such an action may be submitted to the agent on the user's behalf.
    /// </param>
    void Send(IReadOnlyList<JsonObject> messages, bool userAction);

    /// <summary>A two-way binding wrote <paramref name="value"/> at <paramref name="path"/> of a surface's data model.</summary>
    void Edited(string surfaceId, string path, JsonNode? value);

    /// <summary>
    /// Loads a local or web media URL (data: URLs never come here). The host enforces where a local path may point and
    /// how large a download may be; null when it refuses or the load fails.
    /// </summary>
    Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token);

    /// <summary>Whether web images load without a click (the user's setting); local files and data: URLs always load.</summary>
    bool LoadWebMediaAutomatically { get; }

    /// <summary>Opens an http or https address the surface showed, after a user gesture.</summary>
    void OpenUrl(string url);

    /// <summary>Opens a Video or AudioPlayer URL outside the surface (there is no in-app player), after a user gesture.</summary>
    void OpenMedia(string surfaceId, string url);
}