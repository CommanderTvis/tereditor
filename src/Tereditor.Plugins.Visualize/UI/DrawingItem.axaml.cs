using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// The tab's live drawing through the kit's card, reporting the render verdict back to the host once per shown revision. A new
/// revision draws out of sight and then takes the place, the zoom and the pan of the one before it.
/// </summary>
internal sealed partial class DrawingItem : PaneItem
{
    /// <summary>How long a revision that does not render waits for the host to take it back before the pane says why.</summary>
    private static readonly TimeSpan RollbackTime = TimeSpan.FromSeconds(1);

    private sealed class Revision(TerminalVisualization visualization, (int Life, int Revision) version)
    {
        public TerminalVisualization Visualization { get; } = visualization;
        public (int Life, int Revision) Version { get; } = version;
        public Control Card { get; set; } = null!;
        public bool Reported { get; set; }
        public bool Failed { get; set; }

        /// <summary>The host no longer has it; its picture stays until the pane drops the item or the agent draws again.</summary>
        public bool Gone { get; set; }
    }

    private readonly IPluginUIContext context;
    private readonly Drawings drawings;
    private readonly CompanionHost host;
    private readonly DrawingStack stack;
    private readonly TextBlock title;
    private Revision? shown;
    private Revision? next;
    private string selected = "";
    private string? reportedPath;
    private double limit = double.PositiveInfinity;

    public DrawingItem(IPluginUIContext context, Drawings drawings, CompanionHost host)
    {
        this.context = context; this.drawings = drawings; this.host = host;
        AvaloniaXamlLoader.Load(this);
        stack = this.FindControl<DrawingStack>("Drawing")!;
        title = this.FindControl<TextBlock>("DrawingTitle")!;
    }

    internal override void Refresh()
    {
        if (drawings.Get(host) is not { } visualization || drawings.Version(host) is not { } version)
        {
            Close();
            Forget();
            if (shown is not null) shown.Gone = true;
            return;
        }
        // A publish for another tab or another item leaves this drawing, and its zoom, alone.
        if (version == next?.Version) return;
        title.Text = visualization.Title;
        if (version == shown?.Version)
        {
            // The host took back a revision that did not render: the one before it still shows.
            if (next is null) return;
            Forget();
            ReportSelection();
            return;
        }
        Close();
        Forget();
        var revision = next = new Revision(visualization, version);
        revision.Card = VisualizationCard.Create(visualization.Args, interactive: true, error => Rendered(revision, error));
        Bound(revision);
        stack.Prepare(revision.Card);
        if (shown is null) Show(revision);
        else VisualizationCard.WhenDrawn(revision.Card, () => Drawn(revision));
    }

    private void Drawn(Revision revision)
    {
        if (revision != next) return;
        if (!revision.Failed || shown is not { Failed: false }) { Show(revision); return; }
        // The host answers a failed render by restoring the picture that shows. It stands only when nobody waited for the verdict.
        DispatcherTimer.RunOnce(() => { if (revision == next) Show(revision); }, RollbackTime);
    }

    private void Show(Revision revision)
    {
        var previous = shown;
        // Still out of sight: the new drawing gets its size, zoom and pan first, so the column never sees it smaller than it ends.
        if (previous is not null && this.IsAttachedToVisualTree()) VisualizationCard.Keep(previous.Card)(revision.Card);
        shown = revision;
        next = null;
        stack.Shown = revision.Card;
        if (previous is null) return;
        stack.Children.Remove(previous.Card);
        ReportSelection();
    }

    // The revision that was still drawing is not wanted any more.
    private void Forget()
    {
        if (next is not { } unwanted) return;
        next = null;
        stack.Children.Remove(unwanted.Card);
    }

    internal override void Place(bool alone, bool first, double limit)
    {
        base.Place(alone, first, limit);
        // Alone, the strip above the pane names the drawing.
        title.IsVisible = !alone;
        this.limit = alone ? double.PositiveInfinity : limit;
        if (shown is not null) Bound(shown);
        if (next is not null) Bound(next);
    }

    // A diagram pans and zooms in a box of its own; a comparison or Markdown shows whole and scrolls with the column.
    private void Bound(Revision revision) =>
        revision.Card.MaxHeight = VisualizationArgs.String(revision.Visualization.Args, "type") is "comparison" or "markdown" ? double.PositiveInfinity : limit;

    private string SelectedText => shown is { Gone: false } ? VisualizationCard.SelectedText(shown.Card) : "";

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
        // While the next revision draws the host has no use for a selection in this one; it is told once that one shows.
        if (shown is not { Gone: false, Visualization: var visualization, Card: var card } || next is not null) return;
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
        var path = card is null ? reportedPath : shown?.Visualization.SourcePath;
        if (path is null) return;
        var editor = new EditorRef("visualize:" + host.WorkspaceId + ":" + host.TabKey, host.WorkspaceId, path, EditorKind.File, false);
        if (card is null) { context.Editors.ReportSelection(editor, null); reportedPath = null; return; }
        var text = VisualizationCard.SelectedText(card);
        context.Editors.ReportSelection(editor, VisualizationCard.SelectedLines(card) is { } lines
            ? new EditorSelection(lines.Start, 1, lines.End + 1, 1, text) : new EditorSelection(1, 1, 1, 1, text) { Mapped = false });
        reportedPath = path;
    }

    private void Rendered(Revision revision, string? error)
    {
        revision.Failed = error is not null;
        if ((revision != next && revision != shown) || revision.Gone || revision.Reported) return;
        revision.Reported = true;
        _ = Send();

        async Task Send()
        {
            try { await context.RequestAsync(VisualizeContract.Report, new RenderReport(host.WorkspaceId, host.TabKey, revision.Version.Revision) { Error = error }); }
            catch (Exception failure) when (failure is PluginCallException or OperationCanceledException) { }
        }
    }
}