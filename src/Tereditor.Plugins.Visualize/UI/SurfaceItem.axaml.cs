using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Editor;
using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.Scintilla;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// One A2UI surface in the pane, drawn by the A2UI renderer over this client's session, with one header row: the title,
/// Preview and Source, and a × that closes the surface (the agent hears of it). The Preview and Source buttons (the Markdown
/// view's) switch the body between the drawn surface and its JSON source, which follows the surface while it shows. Text the
/// user selects in the drawn surface is reported like a selection in a file (<see cref="ReportSelection"/>).
/// </summary>
internal sealed partial class SurfaceItem : PaneItem
{
    private readonly IPluginUIContext context;
    private readonly A2uiClients clients;
    private readonly CompanionHost host;
    private readonly string surfaceId;
    private readonly SurfaceViewHost viewHost;
    private readonly Action closed;
    private readonly TextBlock title;
    private readonly ContentControl body;
    private readonly Button previewMode;
    private readonly Button sourceMode;
    private A2uiSurfaceView? view;
    private A2uiSession? session;
    private bool showingSource;
    private Control? sourceBody;
    private double sourceHeight = double.NaN;
    private A2uiSession? watched;
    private bool sourceScheduled;
    private string selectedText = "";
    private string? reportedPath;
    private int selectionVersion;

    public SurfaceItem(IPluginUIContext context, A2uiClients clients, CompanionHost host, string surfaceId, SurfaceViewHost viewHost, Action closed)
    {
        this.context = context; this.clients = clients; this.host = host; this.surfaceId = surfaceId; this.viewHost = viewHost; this.closed = closed;
        AvaloniaXamlLoader.Load(this);
        title = this.FindControl<TextBlock>("A2uiTitle")!;
        body = this.FindControl<ContentControl>("A2uiBody")!;
        var close = this.FindControl<Button>("A2uiClose")!;
        close.Content = Ui.Icon("close");
        close.Click += (_, _) => CloseSurface();
        previewMode = Ui.ModeButton("A2uiPreviewMode", "Preview");
        sourceMode = Ui.ModeButton("A2uiSourceMode", "Source");
        previewMode.Click += (_, _) => ShowSource(false);
        sourceMode.Click += (_, _) => ShowSource(true);
        this.FindControl<StackPanel>("A2uiModes")!.Children.AddRange([previewMode, sourceMode]);
        PaintModes();
    }

    internal A2uiSurfaceView? View => view;

    /// <summary>The Preview and Source buttons (for checks).</summary>
    internal (Button Preview, Button Source) Modes => (previewMode, sourceMode);

    /// <summary>The source control while the Source button is on (for checks), else null.</summary>
    internal Control? SourceBody => showingSource ? sourceBody : null;

    internal void ShowSource(bool source)
    {
        if (showingSource == source) return;
        showingSource = source;
        PaintModes();
        ReportSelection();
        Show();
    }

    internal override void Place(bool alone, bool first, double limit)
    {
        base.Place(alone, first, limit);
        // The source editor scrolls by itself, so in the column it gets a height of its own.
        sourceHeight = alone ? double.NaN : limit;
        body.Height = showingSource ? sourceHeight : double.NaN;
    }

    // Text the view only holds for a surface that is gone is no longer there to select.
    private A2uiSelection? Selection => !showingSource && view is { HoldsLast: false } && session?.Surface(surfaceId) is not null ? view?.ReadSelection() : null;

    internal override bool HasSelection => Selection is { Text.Length: > 0 };

    internal override void ForgetSelection() => selectedText = "";

    /// <summary>
    /// Tells the agents what the user selected in the drawn surface, as they hear of a selection in a file. The host keeps the surface's
    /// text in a file and the selection is reported against it, on the lines of the text blocks it touches; an empty selection, a patch
    /// that rewrote the selected text, the source view and a closed surface report none. Selection stays inside one text component or
    /// table cell at a time.
    /// </summary>
    internal override void ReportSelection()
    {
        var current = Selection;
        var text = current?.Text ?? "";
        if (text == selectedText) return;
        selectedText = text;
        var version = ++selectionVersion;
        if (current is not { Text.Length: > 0 } selection) { ClearReported(); return; }
        _ = Send();

        async Task Send()
        {
            string? path = null;
            try { path = (await context.RequestAsync(VisualizeContract.Transcript, new A2uiTranscriptParams(host.WorkspaceId, host.TabKey, surfaceId, selection.Transcript))).Path; }
            catch (Exception failure) when (failure is PluginCallException or OperationCanceledException) { }
            // A newer selection, or none, came while the host wrote the file.
            if (version != selectionVersion || path is null) return;
            reportedPath = path;
            context.Editors.ReportSelection(Editor(path), new EditorSelection(selection.StartLine, 1, selection.EndLine + 1, 1, selection.Text));
        }
    }

    // Each surface is an editor of its own: one that clears its selection leaves the selection of another alone.
    private EditorRef Editor(string path) => new("visualize:" + host.WorkspaceId + ":" + host.TabKey + ":" + surfaceId, host.WorkspaceId, path, EditorKind.File, false);

    private void ClearReported()
    {
        if (reportedPath is not { } path) return;
        reportedPath = null;
        context.Editors.ReportSelection(Editor(path), null);
    }

    internal override void Close()
    {
        Watch(null);
        EndSelection();
    }

    private void EndSelection()
    {
        selectedText = "";
        selectionVersion++;
        ClearReported();
    }

    private void PaintModes()
    {
        Ui.PaintMode(previewMode, !showingSource);
        Ui.PaintMode(sourceMode, showingSource);
    }

    // The body is the drawn surface, or its source; the source follows the session's changes only while it shows.
    private void Show()
    {
        Watch(showingSource ? session : null);
        body.Height = showingSource ? sourceHeight : double.NaN;
        if (session is null || view is null) return;
        if (!showingSource) { body.Content = view; return; }
        // A surface that is gone keeps the source it had, as the view keeps its picture.
        if (session.SourceText(surfaceId) is not { } text)
        {
            if (sourceBody is not null) return;
            text = "";
        }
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

    private void Watch(A2uiSession? next)
    {
        if (ReferenceEquals(watched, next)) return;
        if (watched is not null) watched.Changed -= SourceChanged;
        watched = next;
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
        if (showingSource) Show();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(null);
    }

    internal override void Refresh()
    {
        if (clients.Get(host) is not { } client || client.Session.Surface(surfaceId) is not { } surface) { EndSelection(); return; }
        title.Text = A2uiClients.Title(surface);
        // The same surface keeps its view, which patches itself on the session's change.
        if (ReferenceEquals(session, client.Session)) return;
        session = client.Session;
        view = new A2uiSurfaceView(session, surfaceId, viewHost) { KeepsLast = true };
        view.Refreshed += ReportSelection;
        // The link question sits at the surface's top and a modal in its middle; in the column either may be out of sight.
        foreach (var layer in view.Children.OfType<Border>())
            layer.PropertyChanged += (_, change) =>
            {
                if (change.Property == IsVisibleProperty && layer.IsVisible) Dispatcher.UIThread.Post(() =>
                {
                    // It was hidden a moment ago and has no place until a layout pass, which a busy renderer may put off.
                    layer.UpdateLayout();
                    (layer.Child ?? layer).BringIntoView();
                }, DispatcherPriority.Loaded);
            };
        sourceBody = null;
        Show();
    }

    private void CloseSurface()
    {
        closed();
        _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(VisualizeContract.Close, new A2uiCloseParams(host.WorkspaceId, host.TabKey, surfaceId)); }
            catch (PluginCallException error) { context.Log.Debug("The surface was not closed: " + error.Message); }
        });
    }
}