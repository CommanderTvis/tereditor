#if !ANDROID && !BROWSER
using Avalonia.Controls;
using Avalonia.VisualTree;

using Tereditor.Plugins.Chat;
using Tereditor.Scintilla;

namespace Tereditor.UI;

/// <summary>
/// What the app itself keeps that can grow over a long session, per owner: counts and estimated bytes, never names, paths or content.
/// Filled on the UI thread, which owns these collections; a pass reads lengths only, so it costs microseconds per thousand entries.
/// </summary>
internal sealed class MemoryOwners
{
    public long Windows, Documents, DocumentBytes, CodeViews, DiffViews, ChatViews, TerminalViews, OtherDocumentViews;
    public long Editors, EditorTextBytes, EditorUndoBytes, DiffTextBytes, ProposedDiffs, ProposedDiffBytes;
    public long ToolPanes, RetainedToolPanes, RetainedActionSets, RetainedWorkspaces, FolderListings, FolderEntries, FolderBytes;
    public ChatMemoryTally Transcripts, Composers;

    internal static MemoryOwners Measure(IEnumerable<Window> windows)
    {
        var owners = new MemoryOwners
        {
            Transcripts = ChatMemory.Measure(ChatMemory.Views),
            Composers = ChatMemory.Measure(ChatMemory.Composers)
        };
        foreach (var window in windows)
            if (window is WorkbenchWindow workbench) workbench.MeasureMemory(owners);
        return owners;
    }

    /// <summary>Counts the views and editors in one open document's content, itself included.</summary>
    internal void Add(Control content)
    {
        AddOne(content);
        foreach (var child in content.GetVisualDescendants()) AddOne(child);
    }

    private void AddOne(object control)
    {
        switch (control)
        {
            case Editor.CodeDocumentView: CodeViews++; break;
            case Rendering.DiffView diff:
                DiffViews++;
                DiffTextBytes += diff.RetainedTextBytes;
                break;
            case Terminal.TerminalView: TerminalViews++; break;
            case ScintillaEditor editor:
                Editors++;
                var (text, undo) = editor.RetainedBytes;
                EditorTextBytes += text;
                EditorUndoBytes += undo;
                break;
            default:
                // The chat view belongs to the chat plugins' shared assembly, which shows this one no internals.
                if (control.GetType().Name == "ChatView") ChatViews++;
                break;
        }
    }
}

public sealed partial class WorkbenchWindow
{
    /// <summary>Adds what this window keeps. UI thread.</summary>
    internal void MeasureMemory(MemoryOwners owners)
    {
        owners.Windows++;
        foreach (var document in documents.Values)
        {
            owners.Documents++;
            owners.DocumentBytes += document.Text.Length * 2L + (document.ImageData?.Length ?? 0);
        }
        foreach (var content in documentContent.Values)
        {
            var before = owners.CodeViews + owners.DiffViews + owners.ChatViews + owners.TerminalViews;
            owners.Add(content);
            if (before == owners.CodeViews + owners.DiffViews + owners.ChatViews + owners.TerminalViews) owners.OtherDocumentViews++;
        }
        foreach (var (diff, proposed) in proposedDiffs.Values)
        {
            owners.ProposedDiffs++;
            owners.ProposedDiffBytes += (diff.Length + proposed.Length) * 2L;
        }
        owners.ToolPanes += toolContent.Count;
        owners.RetainedToolPanes += cachedTools.Count;
        owners.RetainedActionSets += cachedActions.Count;
        owners.RetainedWorkspaces += cachedTools.Keys.Select(key => key.Workspace).Distinct().Count();
        foreach (var listing in folderCache.Values)
        {
            owners.FolderListings++;
            owners.FolderEntries += listing.Count;
            for (var index = 0; index < listing.Count; index++) owners.FolderBytes += 110 + (listing[index].Path.Length + listing[index].Name.Length) * 2L;
        }
    }
}
#endif