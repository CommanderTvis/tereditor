using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Blueprint.UI;

/// <summary>
/// The components of one blueprint as the pane holds them: one A2UI session every component view draws from. A value the user changes
/// shows at once and goes to the host, a choice or checkbox right away, text and sliders after a pause; until the host has it in the
/// file, an update from the host does not take it back. Buttons, media and links go the same way as in the Visualize pane.
/// </summary>
internal sealed class BlueprintLive : IA2uiViewHost
{
    private readonly IPluginUIContext context;
    private readonly string workspace;
    private readonly Control anchor;
    private readonly DispatcherTimer quiet = new() { Interval = TimeSpan.FromSeconds(1.5) };
    // Values the user changed: not sent yet, and sent but not answered yet. The newest wins.
    private readonly Dictionary<string, JsonNode> waiting = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, JsonNode>> sending = [];
    // What the user does reaches the host in the order they did it.
    private Task tail = Task.CompletedTask;
    private string? snapshot;
    private readonly Action<BlueprintAck, bool> answered;

    /// <param name="context">The plugin's context.</param>
    /// <param name="workspace">The blueprint's workspace.</param>
    /// <param name="anchor">The control links open from.</param>
    /// <param name="answered">Called on the UI thread with the host's answer, and whether it is for a button.</param>
    public BlueprintLive(IPluginUIContext context, string workspace, Control anchor, Action<BlueprintAck, bool> answered)
    {
        this.context = context; this.workspace = workspace; this.anchor = anchor; this.answered = answered;
        quiet.Tick += (_, _) => Flush();
    }

    public A2uiSession Session { get; } = new();

    /// <summary>The surface the file holds, or null when its tree cannot be read.</summary>
    public string? SurfaceId => Session.Surfaces.FirstOrDefault()?.Id;

    /// <summary>Whether a value the user changed is not in the file yet.</summary>
    internal bool Busy => waiting.Count > 0 || sending.Count > 0;

    public void Update(string? next)
    {
        if (next == snapshot) return;
        snapshot = next;
        Restore();
    }

    private void Restore()
    {
        Session.Restore(snapshot is null ? null : JsonNode.Parse(snapshot));
        if (SurfaceId is not { } surface) return;
        foreach (var (path, value) in sending.Append(waiting).SelectMany(batch => batch))
            try { Session.Write(surface, path, value.DeepClone()); }
            catch (A2uiException) { }
    }

    /// <summary>Runs a request off the UI thread after the ones before it, and says why when it fails.</summary>
    public void Enqueue(Func<Task> work)
    {
        var previous = tail;
        tail = Task.Run(async () =>
        {
            await previous;
            try { await work(); }
            catch (Exception error) when (error is PluginCallException or InvalidOperationException or IOException or OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() => context.Notify(PluginNotificationKind.Error, "Could not update Blueprint", error.Message));
            }
        });
    }

    public void Edited(string surfaceId, string path, JsonNode? value)
    {
        waiting[path] = value?.DeepClone() ?? JsonValue.Create("");
        quiet.Stop();
        if (value is JsonArray || value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False) Flush();
        else quiet.Start();
    }

    /// <summary>Sends the values the user changed since the last time.</summary>
    public void Flush()
    {
        quiet.Stop();
        if (waiting.Count == 0) return;
        var batch = new Dictionary<string, JsonNode>(waiting, StringComparer.Ordinal);
        waiting.Clear();
        sending.Add(batch);
        BlueprintValue[] values = [.. batch.Select(pair => new BlueprintValue(pair.Key, Element(pair.Value)))];
        Enqueue(async () =>
        {
            var saved = false;
            try
            {
                var taken = await context.RequestAsync(BlueprintContract.Set, new(workspace, values));
                saved = true;
                Dispatcher.UIThread.Post(() => answered(taken, false));
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    sending.Remove(batch);
                    // A refused value leaves the pane too: it shows what the file holds.
                    if (!saved) Restore();
                });
            }
        });
    }

    private static JsonElement Element(JsonNode value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }

    public void Send(IReadOnlyList<JsonObject> messages, bool userAction)
    {
        if (!userAction) return;
        foreach (var action in messages.Select(message => message["action"]).OfType<JsonObject>())
        {
            // The agent hears of the values first: a button often says "done with these".
            Flush();
            var component = action["sourceComponentId"]?.GetValue<string>() ?? "";
            var body = Element(action);
            Enqueue(async () =>
            {
                var taken = await context.RequestAsync(BlueprintContract.Act, new(workspace, component, body));
                Dispatcher.UIThread.Post(() => answered(taken, true));
            });
        }
    }

    // The file is often written by an agent, so nothing loads from the web until the user clicks it.
    public bool LoadWebMediaAutomatically => false;

    public async Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token)
    {
        var media = await Task.Run(async () => await context.RequestAsync(BlueprintContract.Media, new(workspace, url), token), token);
        return media.Base64 is { } base64 ? await Task.Run(() => new A2uiMediaBytes(Convert.FromBase64String(base64), media.MimeType), token) : null;
    }

    public void OpenUrl(string url)
    {
        if (A2uiUrls.Link(url) is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && TopLevel.GetTopLevel(anchor)?.Launcher is { } launcher) _ = launcher.LaunchUriAsync(uri);
    }

    public void OpenMedia(string surfaceId, string url)
    {
        if (A2uiUrls.Media(url) is not { } media) return;
        if (media.Kind == A2uiMediaKind.Web) OpenUrl(media.Url);
        else if (media.Kind == A2uiMediaKind.Absolute) _ = Reveal(media.Url);
        else if (media.Kind == A2uiMediaKind.Relative && context.Host().Workspaces.Values.SelectMany(list => list).FirstOrDefault(known => known.Id == workspace) is { } home)
            _ = Reveal(Path.Combine(home.Path, media.Url));
    }

    private async Task Reveal(string path)
    {
        try { await context.RevealAsync(path); }
        catch (Exception error) when (error is PluginCallException or IOException or InvalidOperationException) { context.Notify(PluginNotificationKind.Error, "Couldn't show the file", error.Message); }
    }
}