using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Editor;
using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.Scintilla;

namespace Tereditor.Plugins.A2ui.UI;

/// <summary>
/// The companion pane: the tab's shown surface, drawn by the A2UI renderer over this client's session, with a header to
/// close it. Actions, edits and media go to the host half. A button press no tool call waits for comes back and goes to
/// the agent through <see cref="A2uiDelivery"/>; the note under the surface says when it waits or went in unsent. The Preview and
/// Source buttons (the Markdown view's) switch the body between the drawn surface and its JSON source, which follows the surface
/// while it shows.
/// </summary>
internal sealed partial class A2uiPane : DockPanel
{
    private readonly IPluginUIContext context;
    private readonly A2uiClients clients;
    private readonly A2uiDelivery delivery;
    private readonly CompanionHost host;
    private readonly TextBlock title;
    private readonly ContentControl body;
    private readonly DockPanel noteRow;
    private readonly TextBlock note;
    private readonly Button discard;
    private readonly ViewHost viewHost;
    private A2uiSurfaceView? view;
    private (A2uiSession Session, string Surface)? shown;
    private readonly Button previewMode;
    private readonly Button sourceMode;
    private bool showingSource;
    private Control? sourceBody;
    private A2uiSession? watched;
    private bool sourceScheduled;

    public A2uiPane(IPluginUIContext context, A2uiClients clients, A2uiDelivery delivery, CompanionHost host)
    {
        this.context = context; this.clients = clients; this.delivery = delivery; this.host = host;
        viewHost = new ViewHost(context, host, delivery, this);
        AvaloniaXamlLoader.Load(this);
        title = this.FindControl<TextBlock>("A2uiTitle")!;
        body = this.FindControl<ContentControl>("A2uiBody")!;
        noteRow = this.FindControl<DockPanel>("A2uiNoteRow")!;
        note = this.FindControl<TextBlock>("A2uiNote")!;
        discard = this.FindControl<Button>("A2uiDiscard")!;
        this.FindControl<Button>("A2uiClose")!.Click += (_, _) => CloseShown();
        previewMode = Ui.ModeButton("A2uiPreviewMode", "Preview");
        sourceMode = Ui.ModeButton("A2uiSourceMode", "Source");
        previewMode.Click += (_, _) => ShowSource(false);
        sourceMode.Click += (_, _) => ShowSource(true);
        this.FindControl<StackPanel>("A2uiModes")!.Children.AddRange([previewMode, sourceMode]);
        PaintModes();
        discard.Click += (_, _) => delivery.Discard(host.WorkspaceId, host.TabKey);
    }

    /// <summary>The note under the surface, or null when none shows (for checks).</summary>
    internal string? NoteText => noteRow.IsVisible ? note.Text : null;

    private void ShowNote()
    {
        var text = delivery.Note(host.WorkspaceId, host.TabKey);
        note.Text = text;
        noteRow.IsVisible = text is not null;
        // Discard drops presses that wait; with none waiting the same button only hides the note.
        var waiting = delivery.Held(host.WorkspaceId, host.TabKey) > 0;
        discard.Content = waiting ? "Discard" : "Dismiss";
        Avalonia.Automation.AutomationProperties.SetName(discard, waiting ? "Discard the button presses that wait" : "Dismiss this note");
    }

    internal A2uiSurfaceView? View => view;

    /// <summary>The Preview and Source buttons (for checks).</summary>
    internal (Button Preview, Button Source) Modes => (previewMode, sourceMode);

    /// <summary>The source control while the Source button is on (for checks), else null.</summary>
    internal Control? SourceBody => showingSource ? sourceBody : null;

    /// <summary>The JSON the source view shows now, or null when it is not showing (for checks).</summary>
    internal string? SourceText => showingSource ? shown is { } current ? current.Session.SourceText(current.Surface) : null : null;

    internal void ShowSource(bool source)
    {
        if (showingSource == source) return;
        showingSource = source;
        PaintModes();
        Show();
    }

    private void PaintModes()
    {
        Ui.PaintMode(previewMode, !showingSource);
        Ui.PaintMode(sourceMode, showingSource);
    }

    // The body is the drawn surface, or its source; the source follows the session's changes only while it shows.
    private void Show()
    {
        Watch(showingSource ? shown?.Session : null);
        if (shown is not { } current || view is null) return;
        if (!showingSource) { body.Content = view; return; }
        var text = current.Session.SourceText(current.Surface) ?? "";
        if (sourceBody is EditorFrame { } frame && frame.Editor.Text != text)
        {
            frame.Editor.IsReadOnly = false;
            frame.Editor.Text = text;
            frame.Editor.IsReadOnly = true;
        }
        else if (sourceBody is not EditorFrame) sourceBody = null;
        sourceBody ??= MakeSource(text);
        if (sourceBody is ScrollViewer { Tag: string held } && held != text) sourceBody = MakeSource(text);
        body.Content = sourceBody;
    }

    private static Control MakeSource(string text)
    {
        if (ScintillaEditor.IsSupported)
        {
            var frame = new EditorFrame(text, "A2uiSource");
            frame.Highlight("surface.json");
            frame.Editor.IsReadOnly = true;
            return frame;
        }
        return new ScrollViewer { Name = "A2uiSource", Tag = text, Content = MarkdownPreview.Code(text), Margin = new Thickness(12), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }

    private void Watch(A2uiSession? session)
    {
        if (ReferenceEquals(watched, session)) return;
        if (watched is not null) watched.Changed -= SourceChanged;
        watched = session;
        if (watched is not null) watched.Changed += SourceChanged;
    }

    private void SourceChanged()
    {
        if (sourceScheduled) return;
        sourceScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            sourceScheduled = false;
            if (showingSource) Show();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        clients.Changed += Refresh;
        delivery.Changed += ShowNote;
        Refresh();
        if (showingSource) Show();
        ShowNote();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        clients.Changed -= Refresh;
        delivery.Changed -= ShowNote;
        Watch(null);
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
            sourceBody = null;
            Watch(null);
            sourceMode.IsEnabled = previewMode.IsEnabled = false;
            body.Content = new TextBlock { Text = "The agent has closed its surfaces.", Classes = { "a2ui-status" }, Margin = new Thickness(12) };
            return;
        }
        // The same surface keeps its view, which patches itself on the session's change.
        if (shown is { } current && ReferenceEquals(current.Session, client.Session) && current.Surface == surface.Id) return;
        shown = (client.Session, surface.Id);
        view = new A2uiSurfaceView(client.Session, surface.Id, viewHost);
        sourceBody = null;
        sourceMode.IsEnabled = previewMode.IsEnabled = true;
        Show();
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
    internal sealed class ViewHost(IPluginUIContext context, CompanionHost host, A2uiDelivery delivery, Control anchor) : IA2uiViewHost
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
                catch (PluginCallException error) { context.Log.Debug("Agent UI did not reach the host: " + error.Message); }
            });
        }

        public bool LoadWebMediaAutomatically => context.Settings<A2uiSettings>().LoadWebMedia;

        public void Send(IReadOnlyList<JsonObject> messages, bool userAction)
        {
            var json = new JsonArray([.. messages.Select(message => (JsonNode)message.DeepClone())]).ToJsonString();
            // Only the user's own press is sent on their behalf, and only where this client sees the agent's prompt.
            var delivers = userAction && A2uiDelivery.Delivers(host.WorkspaceId, host.TabKey);
            Enqueue(async () =>
            {
                JsonElement element;
                using (var document = JsonDocument.Parse(json)) element = document.RootElement.Clone();
                var result = await context.RequestAsync(A2uiContract.Send, new A2uiSendParams(host.WorkspaceId, host.TabKey, element) { ClientDelivers = delivers });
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
                await context.RequestAsync(A2uiContract.Edit, new A2uiEditParams(host.WorkspaceId, host.TabKey, surfaceId, path, element));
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