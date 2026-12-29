using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;

using Tereditor.UI.Resources;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private readonly HashSet<string> restoringDocuments = [];
    private readonly Dictionary<string, HashSet<string>> documentWorkspaces = [];

    private HashSet<string> LiveDocuments() => Layout.State.Workspaces.SelectMany(workspace =>
        workspace.Value.Documents.Values.SelectMany(tabs => tabs).Select(tab => workspace.Key + ":" + tab.Id)).Concat(GlobalDocumentKeys()).ToHashSet();

    private void PruneDocuments()
    {
        var live = LiveDocuments();
        ClosePluginDocuments(live);
        deletedDocuments.RemoveWhere(key => !live.Contains(key));
        foreach (var key in documents.Keys.Where(key => !live.Contains(DocumentOwner(key))).ToArray())
        { documents.Remove(key); DropDocumentContent(key); }
        foreach (var key in documentContent.Keys.Where(key => !live.Contains(key)).ToArray())
        {
            // A terminal tab closed here ends its host session; one the catalog removed was ended by whoever closed it, and
            // one closed for undo only detaches, leaving the host to keep its session for the undo timeout.
            if (documentContent[key] is Terminal.TerminalView terminal && !applyingTerminalCatalog && !undoableTerminalCloses.Contains(key)) terminal.Close();
            DropDocumentContent(key);
        }
        foreach (var key in proposedDiffs.Keys.Where(key => !live.Contains(key)).ToArray()) proposedDiffs.Remove(key);
        foreach (var key in tabViews.Keys.Where(key => !live.Contains(DocumentOwner(key))).ToArray()) tabViews.Remove(key);
        foreach (var key in diffGuards.Keys.Where(key => !live.Contains(DocumentOwner(key))).ToArray()) diffGuards.Remove(key);
        foreach (var key in reviewStates.Keys.Where(key => !live.Contains(key)).ToArray()) reviewStates.Remove(key);
    }

    internal void DropDocumentContent(string key)
    {
        pendingReveals.Remove(key);
        if (!documentContent.Remove(key, out var control)) return;
        if (control is IDisposable disposable) disposable.Dispose();
        // A plugin's images are the plugin's: they may be shared with its other tabs, so only the plugin releases them.
        else if (control is not ContentControl { Name: { } name } || !name.StartsWith("PluginMount_", StringComparison.Ordinal))
            foreach (var image in control.GetLogicalDescendants().OfType<Image>())
                (image.Source as Bitmap)?.Dispose();
    }

    private void ReleaseProjectDocuments(string project)
    {
        var roots = documentWorkspaces.GetValueOrDefault(project) ?? [];
        if (project == projectRoot)
        {
            roots.Add(workspaceRoot);
            if (WorkspaceMounted)
            {
                projectRequest++; switching.Cancel(); WorkspaceMounted = false;
                gitRefresh?.Cancel(); StopWatching();
            }
        }
        foreach (var workspace in roots)
        {
            var prefix = workspace + ":";
            foreach (var key in documents.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) documents.Remove(key);
            foreach (var key in documentContent.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !globalDocuments.Contains(key)).ToArray()) DropDocumentContent(key);
            deletedDocuments.RemoveWhere(key => key.StartsWith(prefix, StringComparison.Ordinal));
            selectionHistory.Remove(workspace);
        }
        documentWorkspaces.Remove(project);
        InvalidatePluginTools(project);
    }

    /// <summary>Reattaches every open terminal tab, for example with another renderer; shells keep running.</summary>
    internal void RestartTerminals()
    {
        foreach (var terminal in documentContent.Values.OfType<Terminal.TerminalView>().Where(terminal => !terminal.IsDetached && !terminal.IsWatching)) terminal.Restart();
    }

    /// <summary>Lets every open terminal re-claim or release secure input after its setting changed.</summary>
    internal void UpdateSecureInput()
    {
        foreach (var terminal in documentContent.Values.OfType<Terminal.TerminalView>()) terminal.UpdateSecureInput();
    }

    /// <summary>Applies the shared soft wrap settings to the open editors and diffs in place; no pane is rebuilt.</summary>
    private void ApplySoftWrap()
    {
        var settings = state.Current.Settings;
        foreach (var content in documentContent.Values)
            switch (content)
            {
                case Rendering.DiffView diff: diff.SoftWrap = settings.DiffSoftWrap; break;
                case ChangesReviewPane review: review.SetSoftWrap(settings.DiffSoftWrap); break;
                case Editor.CodeDocumentView view: view.Editor.WrapToPane = settings.EditorSoftWrap; break;
                case Tereditor.UI.Resources.ResourcePane pane:
                    if (pane.Find<Editor.CodeDocumentView>() is { } code) code.Editor.WrapToPane = settings.EditorSoftWrap;
                    if (pane.Find<Rendering.DiffView>() is { } nested) nested.SoftWrap = settings.DiffSoftWrap;
                    break;
            }
    }

    private void ClearDocumentContent(bool preserveDocuments = false)
    {
        foreach (var key in documentContent.Keys.ToArray())
            if (!preserveDocuments || documentContent[key] is not (Terminal.TerminalView or Tereditor.UI.Resources.ResourcePane)) DropDocumentContent(key);
            else if (documentContent[key] is Tereditor.UI.Resources.ResourcePane pane)
            {
                if (pane.Find<MarkdownPreviewBody>() is { } markdown)
                    markdown.Refresh(Rendering.MarkdownContexts.For(sessions.For(pane.Workspace), Preferences, FollowLink));
                pane.Reset(body => body is Editor.CodeDocumentView or MarkdownPreviewBody);
                if (pane.Find<Editor.CodeDocumentView>() is { } view) ApplyEditorPreferences(view);
            }
    }
}