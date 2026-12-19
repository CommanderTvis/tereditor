using Avalonia.Controls;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.Panels;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private bool askingToSave, closeConfirmed;
    private readonly Dictionary<string, string> dependencySourceServers = [];

    private static bool IsDependencySource(string path) => Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile;

    internal async Task OpenLanguageDocumentAsync(LanguageItem item, bool keep = false)
    {
        if (IsDependencySource(item.Path)) dependencySourceServers[workspaceRoot + "\0" + item.Path] = item.Source;
        await OpenDocumentAsync(item.Path, keep, line: item.Line + 1, column: item.Column + 1);
    }

    private async Task<FileDocument> ReadDependencySourceAsync(string path, CancellationToken token)
    {
        var sourceServer = dependencySourceServers.GetValueOrDefault(workspaceRoot + "\0" + path) ?? "";
        if (sourceServer.Length == 0) throw new IOException("Reopen this dependency from Go to declaration or Find usages in the current language-server session.");
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var result = await host.LanguageAsync(new(workspaceRoot, path, "source", Server: sourceServer, Offset: text.Length), token);
            if (result.State != "ready" || result.Locations.Count != 1) throw new IOException(result.Detail);
            var body = result.Locations[0].Body;
            if (body.Length == 0 && result.Truncated) throw new IOException("The language server returned no source continuation.");
            if (text.Length + body.Length > 1_048_576) throw new IOException("Dependency source exceeds the 1 Mi character limit.");
            text.Append(body);
            if (!result.Truncated) return new(path, text.ToString()) { ReadOnly = true };
        }
    }

    private double FileWrapWidth => LineWidths.File(Preferences.FileLineWidth, Preferences.FileLineWidthBounded);

    private void ApplyEditorPreferences(CodeDocumentView view)
    {
        view.Editor.WrapWidth = FileWrapWidth;
        view.Editor.WrapToPane = state.Current.Settings.EditorSoftWrap;
        view.Editor.ShowLineNumbers = Preferences.EditorLineNumbers;
        var settings = state.Current.Settings;
        view.IndentSettings = new(settings.EditorIndentWithTabs, Preferences.EditorTabWidth, settings.EditorDetectIndent);
    }

    private string? fileLanguagesJson;
    private Dictionary<string, string> fileLanguages = [];

    // The picks parse once per change of the setting, not per open editor.
    private Dictionary<string, string> FileLanguages()
    {
        var json = state.Current.Settings.FileLanguages;
        if (json == fileLanguagesJson) return fileLanguages;
        fileLanguagesJson = json;
        fileLanguages = [];
        if (json.Length == 0) return fileLanguages;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var entry in document.RootElement.EnumerateObject())
                    if (entry.Value.ValueKind == System.Text.Json.JsonValueKind.String) fileLanguages[entry.Name] = entry.Value.GetString()!;
        }
        catch (System.Text.Json.JsonException) { }
        return fileLanguages;
    }

    // A pick belongs to the file's absolute path as it is now, so a renamed file keeps asking under its new name.
    private static string LanguageKey(CodeDocumentView view) => Path.IsPathRooted(view.FilePath) ? view.FilePath : Path.Combine(view.Workspace, view.FilePath);

    private void ApplyFileLanguages()
    {
        var picks = FileLanguages();
        foreach (var view in documentContent.Keys.ToArray().Select(key => Body<CodeDocumentView>(key)).OfType<CodeDocumentView>())
            view.LanguageChoice = picks.GetValueOrDefault(LanguageKey(view));
    }

    private CodeDocumentView CodeDocument(FileDocument document, string tabId, string key, bool find)
    {
        var view = new CodeDocumentView(document, workspaceRoot, host, () =>
        {
            var group = Layout.State.Groups.FirstOrDefault(group => Layout.Tabs(group.Id).Any(item => item.Id == tabId && item.Preview));
            if (group is not null)
            {
                var editor = Body<CodeDocumentView>(key)?.Editor;
                bool focused = editor?.IsFocused == true;
                Layout.Keep(group.Id, tabId);
                if (focused) editor!.Focus();
            }
        }, text =>
        {
            // The record follows the saved text and any rename since it was opened. Its old hash no longer describes the
            // file, so it is dropped and comparisons fall back to the text until the next read brings the new one.
            var current = documents.GetValueOrDefault(key) ?? document;
            documents[key] = current with { Text = text, Info = current.Info is { } info ? info with { Sha256 = null, ByteLength = null } : null };
            EmitSaved(key);
        }, () => { surface.RefreshModified(); SaveStateChanged?.Invoke(); }, Report, find);
        view.TabId = tabId;
        view.IsUntitled = tabId.StartsWith("untitled:", StringComparison.Ordinal);
        // An untitled buffer has no file to read again: its text rides in the document record so a rebuilt view shows it (and still counts as unsaved).
        if (view.IsUntitled) view.Editor.TextChanged += (_, _) => documents[key] = (documents.GetValueOrDefault(key) ?? document) with { Text = view.Editor.Text };
        view.LanguageSourceServer = document.ReadOnly && IsDependencySource(document.Path) ? dependencySourceServers.GetValueOrDefault(workspaceRoot + "\0" + document.Path) ?? "" : "";
        ApplyEditorPreferences(view);
        if (FileLanguages().GetValueOrDefault(LanguageKey(view)) is { } picked) view.LanguageChoice = picked;
        view.LanguageChosen = scope =>
        {
            // A host below protocol 32 cannot keep the pick, so it lasts for this editor only.
            if (state.Supports(HostProtocol.FileLanguages)) _ = ShareAsync(HostStateChange.Setting("file-language:" + LanguageKey(view), scope ?? ""));
        };
        view.DeletedOnDisk = deletedDocuments.Contains(key);
        view.DiskRecheck = () => { if (view.Workspace == workspaceRoot) ScheduleWatchRefresh([view.FilePath], false); };
        ReportSelections(view.Editor, new DockTab(tabId, Path.GetFileName(document.Path), "file", document.Path));
        OfferFileActions(view.Editor, document.Path);
        if (view.Editor.ContextMenu is { } menu) view.AddLanguageMenu(menu);
        var workspace = workspaceRoot;
        view.NavigateLanguage = item => workspaceRoot == workspace
            ? OpenLanguageDocumentAsync(item) : Task.CompletedTask;
        return view;
    }

    private CodeDocumentView? PendingDocument(string workspace, string tabId) =>
        Body<CodeDocumentView>(workspace + ":" + tabId) is { HasPendingChanges: true } view ? view : null;

    private void WireEditorLifetime()
    {
        Layout.CanRemoveDocument = (workspace, tabId) => PendingDocument(workspace, tabId) is null && TerminalMayClose(workspace, tabId);
        Layout.RemovalBlocked += async (blocked, retry) =>
        {
            try
            {
                if (await ResolveTerminalsAsync(blocked) &&
                    await ResolvePendingAsync(blocked.Select(item => PendingDocument(item.Workspace, item.TabId)).OfType<CodeDocumentView>().ToArray()))
                    retry();
            }
            finally { approvedTerminalCloses.Clear(); }
        };
        surface.IsModified = tab => PendingDocument(workspaceRoot, tab.Id) is not null;
        surface.IsDeleted = tab => deletedDocuments.Contains(workspaceRoot + ":" + tab.Id);
        Closing += async (_, e) =>
        {
            if (closeConfirmed || workbench.ExitConfirmed) return;
            var pending = documentContent.Keys.Select(Body<CodeDocumentView>).OfType<CodeDocumentView>().Where(view => view.HasPendingChanges).ToArray();
            // Closing the last window, or quitting, ends every agent's turn.
            var exiting = (workbench.ShuttingDown || workbench.Windows.Count == 1) && (workbench.AgentInProgress || state.Current.OwnedProcesses.Count > 0);
            if (pending.Length == 0 && !exiting) return;
            e.Cancel = true;
            if (exiting && workbench.AskingToExit) return;
            if (pending.Length > 0 && !await ResolvePendingAsync(pending)) { workbench.ShuttingDown = false; return; }
            if (exiting && !await ConfirmExitAsync()) return;
            closeConfirmed = true;
            if (workbench.ShuttingDown) workbench.Commands.Shutdown(); else Close();
        };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.S || !(e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta) || e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))) return;
            e.Handled = true;
            await SaveSelectedAsync();
        }, Avalonia.Interactivity.RoutingStrategies.Bubble);
        Layout.SelectionChanged += _ => SaveStateChanged?.Invoke();
        Layout.Focused += () => SaveStateChanged?.Invoke();
        Layout.Changed += () => SaveStateChanged?.Invoke();
    }

    /// <summary>The focused center group's selected file editor, the one Command-S saves.</summary>
    // A window whose workspace has not mounted yet has no focused center group to read.
    private CodeDocumentView? SaveTarget =>
        Layout.State.Groups.Any(group => group.Id == Layout.View.FocusedCenter) && Layout.Selected(Layout.View.FocusedCenter) is { } tab
            ? Body<CodeDocumentView>(workspaceRoot + ":" + tab.Id) : null;

    /// <summary>Whether Command-S has unsaved changes to save; <see cref="SaveStateChanged"/> says when this may have changed.</summary>
    internal bool CanSave => SaveTarget is { HasPendingChanges: true };

    internal event Action? SaveStateChanged;

    /// <summary>Command-S: saves the focused center group's selected file editor.</summary>
    internal async Task SaveSelectedAsync()
    {
        if (SaveTarget is { } view) await SaveEditorAsync(view);
    }

    /// <summary>Saves one editor; a file changed on disk opens the Compare / Overwrite / Reload / Cancel question, any other failure goes to the status bar.</summary>
    internal async Task SaveEditorAsync(CodeDocumentView view)
    {
        if (await SaveResolvingAsync(view) is { } error && error is not SaveDeclinedException && !view.IsDisposed) ReportSave(error, view.FileName);
    }

    private Task<Exception?> SaveResolvingAsync(CodeDocumentView view)
    {
        if (view.IsUntitled) return SaveUntitledAsync(view);
        var label = $"{view.FileName}" + (view.Workspace == workspaceRoot ? "" : $" ({state.Label(view.Workspace)})");
        return SaveConflicts.SaveAsync(view,
            () => Dialogs.FileChangedOnDisk(this, label, view.Workspace == workspaceRoot && WorkspaceMounted),
            () => Dialogs.Confirm(this, "Discard your edits?", $"Reloading replaces the unsaved edits in {label} with what is on disk. This cannot be undone.", "Reload from disk", "SaveConflictReloadConfirm"),
            text => OpenDiskDiffAsync(view.Workspace, view.FilePath, text));
    }

    // Returns whether the app may exit with agents still working or reported processes still running.
    private async Task<bool> ConfirmExitAsync()
    {
        workbench.AskingToExit = true;
        try
        {
            var owned = OwnedProcessesNote(state.Current.OwnedProcesses.Count);
            var agent = workbench.AgentInProgress;
            if (await Dialogs.Confirm(this, agent ? "Quit with an agent working?" : "Quit with background processes running?",
                (agent ? "An agent is in the middle of a turn. Quitting ends its terminal session." : "No agent is mid-turn.") + owned, "Quit", "ExitWithAgentConfirm"))
            {
                workbench.ExitConfirmed = true;
                return true;
            }
            workbench.ShuttingDown = false;
            return false;
        }
        finally { workbench.AskingToExit = false; }
    }

    // Returns whether the documents may now be removed.
    private async Task<bool> ResolvePendingAsync(IReadOnlyList<CodeDocumentView> pending)
    {
        if (pending.Count == 0) return true;
        if (askingToSave) return false;
        askingToSave = true;
        try
        {
            var title = pending.Count == 1
                ? $"Do you want to save the changes you made to {pending[0].FileName}?"
                : $"Do you want to save the changes to {pending.Count} files?";
            var files = string.Join("\n", pending.Select(view => $"{view.FileName} ({state.Label(view.Workspace)})"));
            switch (await Dialogs.AskToSave(this, title, pending.Count > 1, files))
            {
                case Dialogs.SaveChoice.Save:
                    // Each buffer saves to its own workspace; a failure is named and offers discarding that file.
                    foreach (var view in pending)
                    {
                        if (await SaveResolvingAsync(view) is not { } error) continue;
                        if (error is SaveDeclinedException) return false;
                        if (!await Dialogs.DiscardUnsaved(this, view.FileName, state.Label(view.Workspace), workbench.RedactError(error.Message))) return false;
                        view.Discard();
                    }
                    return pending.All(view => !view.HasPendingChanges);
                case Dialogs.SaveChoice.DontSave:
                    foreach (var view in pending) view.Discard();
                    return true;
                default:
                    return false;
            }
        }
        finally { askingToSave = false; }
    }
}