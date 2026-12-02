using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>What one app shows of a workspace for an agent's IDE context.</summary>
/// <param name="Editors">The workspace's open editors, plus a plugin document holding the standing selection.</param>
/// <param name="Active">The editor the user means: a plugin document's standing selection, else the active editor, else the workspace's last one.</param>
/// <param name="Selection">The active editor's last selection; <see langword="null"/> when there is none or it maps to no lines in a file editor.</param>
/// <param name="Focused">Whether this app shows the workspace in its active window while the app has focus.</param>
public sealed record EditorContextSnapshot(IReadOnlyList<EditorRef> Editors, EditorRef? Active, EditorSelection? Selection, bool Focused);

/// <summary>
/// The editor state the agents' IDE context reads (Codex's <c>/ide</c>, omp's prompt context): open editors, the active one and its
/// selection, retained per workspace so focusing a terminal keeps its context. A closed editor drops its selection; a selection in a plugin's
/// own document (a Visualize Markdown drawing's file) counts as the active one while it stands (<see cref="PluginDocumentSelection"/>).
/// </summary>
public sealed class EditorContextTracker
{
    private readonly IPluginUIContext context;
    private readonly Dictionary<string, EditorSelection?> selections = [];
    private readonly Dictionary<string, EditorRef> activeEditors = [];
    private readonly PluginDocumentSelection documents = new();

    /// <summary>Starts following the context's editors for the plugin's lifetime.</summary>
    /// <param name="context">The plugin's UI context.</param>
    public EditorContextTracker(IPluginUIContext context)
    {
        this.context = context;
        RememberActive();
        context.WatchHost(host => host.ActiveEditor, (_, _) => RememberActive());
        context.Editors.OnEvent(change =>
        {
            documents.Observe(change, editor => context.Editors.List(editor.WorkspaceId).Any(listed => listed.Id == editor.Id));
            switch (change)
            {
                case EditorSelectionEvent selected:
                    selections[selected.Editor.Id] = selected.Selection is { Mapped: false } ? null : selected.Selection;
                    activeEditors[selected.Editor.WorkspaceId] = selected.Editor;
                    break;
                case EditorLifecycleEvent { Lifecycle: EditorLifecycle.Closed } closed:
                    selections.Remove(closed.Editor.Id);
                    if (activeEditors.GetValueOrDefault(closed.Editor.WorkspaceId)?.Id == closed.Editor.Id) activeEditors.Remove(closed.Editor.WorkspaceId);
                    break;
            }
        });
    }

    private void RememberActive()
    {
        if (context.Host().ActiveEditor is { } active) activeEditors[active.WorkspaceId] = active;
    }

    /// <summary>Whether a window of the app is active.</summary>
    public static bool AppFocused() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.Windows.Any(window => window.IsActive);

    /// <summary>
    /// What this app shows of the workspace, read from memory on the UI thread; <see langword="null"/> when the app does not show it (not active,
    /// no editors and no terminal tabs of it), so another app answers.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    public EditorContextSnapshot? Read(string workspaceId)
    {
        var host = context.Host();
        var shownActive = host.ActiveWorkspaceId == workspaceId;
        var editors = context.Editors.List(workspaceId);
        if (!shownActive && editors.Count == 0 && host.ShownTerminalTabKeys.GetValueOrDefault(workspaceId) is not { Count: > 0 }) return null;
        var document = documents.For(workspaceId);
        var active = document?.Editor ?? (shownActive ? host.ActiveEditor : null) ?? activeEditors.GetValueOrDefault(workspaceId);
        if (document is { } held) editors = [.. editors, held.Editor];
        return new(editors, active, active is null ? null : selections.GetValueOrDefault(active.Id), shownActive && AppFocused());
    }
}