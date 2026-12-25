using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>The tab's live drawing through the kit's card, reporting the render verdict back to the host once per shown revision.</summary>
internal sealed partial class DrawingItem : PaneItem
{
    private readonly IPluginUIContext context;
    private readonly Drawings drawings;
    private readonly CompanionHost host;
    private readonly ContentControl drawing;
    private readonly TextBlock title;
    private TerminalVisualization? shown;
    private int? reported;
    private string selected = "";
    private string? reportedPath;
    private double limit = double.PositiveInfinity;

    public DrawingItem(IPluginUIContext context, Drawings drawings, CompanionHost host)
    {
        this.context = context; this.drawings = drawings; this.host = host;
        AvaloniaXamlLoader.Load(this);
        drawing = this.FindControl<ContentControl>("Drawing")!;
        title = this.FindControl<TextBlock>("DrawingTitle")!;
    }

    internal override void Refresh()
    {
        // A publish for another tab or another item leaves this drawing, and its zoom, alone.
        if (drawings.Get(host) is not { } visualization || visualization.Revision == shown?.Revision) return;
        Close();
        shown = visualization;
        reported = null;
        title.Text = visualization.Title;
        Bound();
        drawing.Content = VisualizationCard.Create(visualization.Args, interactive: true, error => Report(visualization.Revision, error));
    }

    internal override void Place(bool alone, bool first, double limit)
    {
        base.Place(alone, first, limit);
        // Alone, the strip above the pane names the drawing.
        title.IsVisible = !alone;
        this.limit = alone ? double.PositiveInfinity : limit;
        Bound();
    }

    // A diagram pans and zooms in a box of its own; a comparison or Markdown shows whole and scrolls with the column.
    private void Bound() => drawing.MaxHeight = shown is { } visualization && VisualizationArgs.String(visualization.Args, "type") is "comparison" or "markdown" ? double.PositiveInfinity : limit;

    private string SelectedText => drawing.Content is Control card ? VisualizationCard.SelectedText(card) : "";

    internal override bool HasSelection => SelectedText.Length > 0;

    internal override void ForgetSelection() => selected = "";

    internal override void Close()
    {
        if (selected.Length > 0) ReportEditorSelection(null);
        selected = "";
    }

    /// <summary>Tells the host what the user has selected, so the agent's visualize_read can act on "this node".</summary>
    internal override void ReportSelection()
    {
        if (shown is not { } visualization || drawing.Content is not Control card) return;
        var text = SelectedText;
        if (text == selected) return;
        selected = text;
        ReportEditorSelection(text.Length == 0 ? null : card);
        _ = Send();

        async Task Send()
        {
            try { await context.RequestAsync(VisualizeContract.Select, new SelectionReport(host.WorkspaceId, host.TabKey, visualization.Revision) { Text = text.Length == 0 ? null : text }); }
            catch (Exception failure) when (failure is PluginCallException or OperationCanceledException) { }
        }
    }

    // A Markdown drawing is backed by a file on the host, so its selection is an editor selection of that file, mapped to source lines
    // like the file preview's. Other kinds have no file and report only to visualize_read.
    private void ReportEditorSelection(Control? card)
    {
        if (reportedPath is null && card is null) return;
        var path = card is null ? reportedPath : shown?.SourcePath;
        if (path is null) return;
        var editor = new EditorRef("visualize:" + host.WorkspaceId + ":" + host.TabKey, host.WorkspaceId, path, EditorKind.File, false);
        if (card is null) { context.Editors.ReportSelection(editor, null); reportedPath = null; return; }
        var text = VisualizationCard.SelectedText(card);
        context.Editors.ReportSelection(editor, VisualizationCard.SelectedLines(card) is { } lines
            ? new EditorSelection(lines.Start, 1, lines.End + 1, 1, text) : new EditorSelection(1, 1, 1, 1, text) { Mapped = false });
        reportedPath = path;
    }

    private void Report(int revision, string? error)
    {
        if (shown?.Revision != revision || reported == revision) return;
        reported = revision;
        _ = Send();

        async Task Send()
        {
            try { await context.RequestAsync(VisualizeContract.Report, new RenderReport(host.WorkspaceId, host.TabKey, revision) { Error = error }); }
            catch (Exception failure) when (failure is PluginCallException or OperationCanceledException) { }
        }
    }
}
