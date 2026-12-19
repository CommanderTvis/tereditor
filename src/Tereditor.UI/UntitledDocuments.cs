using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.Panels;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>The kind of a new empty document that has no file yet. Its text lives only in the editor until Save As names a file.</summary>
    internal const string UntitledKind = "untitled";

    private static bool IsUntitled(DockTab tab) => tab.Kind == UntitledKind;

    /// <summary>
    /// Mod+N: opens a new empty untitled tab in the focused center group and puts the caret in it. Nothing is written to disk until Save As.
    /// The workspace's own Project Home opens its workspace first, as opening a file does.
    /// </summary>
    internal async Task NewUntitledAsync()
    {
        if (!WorkspaceMounted) return;
        if (atHome) await OpenWorkspaceAsync(projectRoot, false);
        if (!WorkspaceMounted || atHome) return;
        var taken = Layout.State.Workspaces.GetValueOrDefault(workspaceRoot)?.Documents.Values.SelectMany(tabs => tabs)
            .Where(IsUntitled).Select(tab => tab.Id).ToHashSet() ?? [];
        var number = 1;
        while (taken.Contains("untitled:" + number)) number++;
        var name = number == 1 ? "Untitled" : "Untitled " + number;
        var tab = new DockTab("untitled:" + number, name, UntitledKind, name);
        var key = workspaceRoot + ":" + tab.Id;
        documents[key] = new FileDocument(name, "");
        DropDocumentContent(key);
        var destination = Layout.View.FocusedCenter;
        Layout.Open(tab, true, destination, activate: true);
        Dispatcher.UIThread.Post(() => (Body<CodeDocumentView>(key)?.Editor)?.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Save As for an untitled buffer: asks for a name inside its workspace, creates the file through the host (so a remote host works the
    /// same), writes the text and swaps the untitled tab for the file's own tab. Declining the name leaves the buffer as it was.
    /// </summary>
    private async Task<Exception?> SaveUntitledAsync(CodeDocumentView view)
    {
        var workspace = view.Workspace;
        var session = sessions.For(workspace);
        IReadOnlyList<ProjectFile> entries;
        try { entries = await session.ListFilesAsync("", lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException) { return error; }
        var text = view.Editor.Text;
        string? created = null, saved = null;
        await Dialogs.PathName(this, "Save as", "Untitled.txt", "Save",
            name => entries.Any(entry => entry.Path == name), async name =>
            {
                // A failed write leaves the empty file this dialog just made; a retry with the same name writes into it.
                if (created != name)
                {
                    await session.ApplyFileActionAsync(new("create-file", name) { WorkspaceRoot = workspace }, lifetime.Token);
                    created = name;
                }
                await session.SaveFileAsync(new(workspace, name, "", text), lifetime.Token);
                saved = name;
            }, explanation: "This file is saved in the project folder. Type a folder and a slash first to save it in a folder.");
        if (saved is null) return new SaveDeclinedException();
        if (workspace != workspaceRoot) view.Discard();
        else
        {
            // The text is on disk now: the tab closes without the unsaved-changes question.
            view.Editor.MarkSaved();
            view.IsUntitled = false;
            await OpenDocumentAsync(saved, true);
            foreach (var group in Layout.State.Groups.Select(group => group.Id).ToArray())
                if (Layout.Tabs(group).FirstOrDefault(tab => tab.Id == view.TabId) is { } tab) Layout.Close(group, tab.Id);
        }
        return null;
    }

    /// <summary>Whether the focused editor is an untitled buffer, for the Save As menu item.</summary>
    internal bool CanSaveAs => SaveTarget is { IsUntitled: true };

    /// <summary>Asks for a file name for the focused untitled buffer.</summary>
    internal async Task SaveAsSelectedAsync()
    {
        if (SaveTarget is { IsUntitled: true } view) await SaveEditorAsync(view);
    }
}