using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;

namespace Tereditor.UI.Editor;

/// <summary>What a fresh read of an open file means for its editor.</summary>
internal enum DiskVerdict
{
    /// <summary>The disk holds the text this buffer last loaded, saved or is saving: nothing changed for it.</summary>
    Same,
    /// <summary>The disk holds exactly the buffer's unsaved text, written by someone else; the buffer took it as saved.</summary>
    Adopted,
    /// <summary>Someone else changed the file: reload a clean buffer, or warn over unsaved edits.</summary>
    Changed,
    /// <summary>The read may predate one of this buffer's own saves or reloads; read again instead of judging it.</summary>
    Stale,
}

internal sealed partial class CodeDocumentView : UserControl, IDisposable
{
    private readonly IProjectServices host;
    private readonly string workspace;
    private string path;
    private readonly Action<Exception> report;
    private readonly Action<string> saved;
    private readonly Action modifiedChanged;
    private string original;
    private bool saving, disposed, modified, reloading;
    internal ScintillaEditor Editor { get; }
    internal string FileName => Path.GetFileName(path);
    /// <summary>The dock tab this buffer is shown in.</summary>
    internal string TabId { get; set; } = "";
    /// <summary>A new buffer with no file yet: its name is a placeholder, so it never saves to its own path; Save As gives it one.</summary>
    internal bool IsUntitled
    {
        get;
        // Nothing is on disk, whatever text a rebuilt view starts with: discarding goes back to empty.
        set { field = value; if (value) original = ""; }
    }
    /// <summary>The workspace-relative path this buffer saves to; a rename followed by <see cref="Retarget"/> changes it.</summary>
    internal string FilePath => path;
    /// <summary>The workspace root this buffer was opened in and saves to, whichever workspace the window shows.</summary>
    internal string Workspace => workspace;
    internal bool IsDisposed => disposed;
    internal bool HasPendingChanges => !disposed && (saving || Editor.IsModified || IsUntitled && Editor.Text.Length > 0);

    /// <summary>
    /// Advances whenever this buffer's own idea of the disk text may move: a save starting or ending, or a reload. A
    /// read of the file taken at one epoch is stale once the epoch moves, so <see cref="JudgeDisk"/> refuses to judge it.
    /// </summary>
    internal long DiskEpoch { get; private set; }

    /// <summary>Whether a save of this buffer is in flight.</summary>
    internal bool Saving => saving;

    /// <summary>Asks to read the file again; <see cref="RecheckAfterSave"/> calls it once the save in flight ends.</summary>
    internal Action? DiskRecheck { get; set; }
    private bool recheckWhenSaved;

    /// <summary>A read was dropped because a save was in flight; the file is read again when that save ends, so a change from someone else is not missed.</summary>
    internal void RecheckAfterSave() => recheckWhenSaved = true;

    /// <summary>
    /// The one place that decides whether this file changed on disk under its editor. <paramref name="disk"/> was read
    /// when <see cref="DiskEpoch"/> was <paramref name="epoch"/>. Text this buffer last loaded or saved, or now shows, is
    /// never an external change; anything else is, whoever wrote it.
    /// </summary>
    internal DiskVerdict JudgeDisk(FileDocument disk, long epoch)
    {
        if (disposed) return DiskVerdict.Same;
        // A save started, finished or a reload happened since the read: it may show the disk before our own write.
        if (saving || epoch != DiskEpoch) return DiskVerdict.Stale;
        if (disk.ImageData is null && disk.Info?.IsText != false)
        {
            if (disk.Text == original) return DiskVerdict.Same;
            // Another tereditor view or a tool wrote exactly what this buffer holds: adopt it as saved.
            if (disk.Text == Editor.Text) return DiskVerdict.Adopted;
        }
        return DiskVerdict.Changed;
    }

    /// <summary>Takes <paramref name="text"/>, equal to the buffer, as what is on disk now; the buffer becomes clean.</summary>
    internal void AdoptDisk(string text)
    {
        if (disposed || saving || Editor.Text != text) return;
        original = text;
        DiskEpoch++;
        Editor.MarkSaved();
        ChangedOnDisk = false;
        UpdateModified();
    }
    private readonly Border deletedBanner, changedBanner;
    private readonly DetectedIndent? detectedIndent;
    private EditorConfigIndent? editorConfig;

    /// <summary>The indentation settings this buffer resolves against; setting them re-applies its effective indentation.</summary>
    internal IndentSettings IndentSettings
    {
        get;
        set { field = value; ApplyIndentation(); }
    } = IndentSettings.Default;

    /// <summary>The indentation the editor uses: .editorconfig, then the file's own clear indentation, then <see cref="IndentSettings"/>.</summary>
    internal Indentation Indentation { get; private set; }

    /// <summary>The file on disk now differs from the text this buffer started from while it has unsaved edits; a banner says so until it is saved or reloaded.</summary>
    internal bool ChangedOnDisk { get => changedBanner.IsVisible; set => changedBanner.IsVisible = value; }

    /// <summary>The file is gone from disk; the buffer stays and a banner says so until the file returns.</summary>
    internal bool DeletedOnDisk { get => deletedBanner.IsVisible; set => deletedBanner.IsVisible = value; }

    internal CodeDocumentView(FileDocument file, string workspace, IProjectServices host,
        Action changed, Action<string> saved, Action modifiedChanged, Action<Exception> report, bool find = true)
    {
        AvaloniaXamlLoader.Load(this);
        this.host = host; this.workspace = workspace; path = file.Path;
        original = file.Text; this.saved = saved; this.modifiedChanged = modifiedChanged; this.report = report;
        frame = new EditorFrame(file.Text, "CodeEditor") { DeferSyntaxColors = true };
        frame.Highlight(file.Path);
        frame.Opacity = 0;
        Editor = frame.Editor;
        Editor.IsReadOnly = file.ReadOnly;
        detectedIndent = EditorIndentation.Detect(file.Text);
        ApplyIndentation();
        if (!file.ReadOnly && !Path.IsPathRooted(file.Path) && !file.Path.Contains("://", StringComparison.Ordinal)) _ = ReadEditorConfigAsync();
        deletedBanner = this.FindControl<Border>("FileDeletedOnDisk")!;
        deletedBanner.Background = Ui.Elevated; deletedBanner.BorderBrush = Ui.Danger;
        changedBanner = this.FindControl<Border>("FileChangedOnDisk")!;
        changedBanner.Background = Ui.Elevated; changedBanner.BorderBrush = Ui.Danger;
        this.FindControl<ContentControl>("CodeBody")!.Content = frame;
        if (find)
        {
            var bar = new FindBar(() => Editor);
            this.FindControl<ContentControl>("CodeFindBody")!.Content = bar;
            bar.Attach(this);
        }

        Editor.TextChanged += (_, _) => { UpdateModified(); if (Editor.IsModified && !reloading) changed(); };
        Editor.OperationFailed += (_, error) => report(error);
        WireLanguage();
        WireSyntaxPicker();
    }

    internal async Task SaveAsync()
    {
        if (await TrySaveAsync() is { } error && !disposed) report(error);
    }

    /// <summary>Saves to this buffer's own workspace; returns why it failed (the buffer keeps its edits) or null.</summary>
    internal async Task<Exception?> TrySaveAsync(bool overwrite = false)
    {
        if (IsUntitled) return new InvalidOperationException("Choose a file name with Save As first.");
        if (saving || disposed || !Editor.IsModified) return null;
        saving = true;
        var text = Editor.Text;
        DiskEpoch++;
        try
        {
            await host.SaveFileAsync(new(workspace, path, original, text, overwrite));
            original = text;
            if (!disposed) ChangedOnDisk = false;
            if (!disposed)
            {
                if (Editor.Text == text) Editor.MarkSaved();
                saved(text);
            }
            return null;
        }
        catch (Exception error) { return error; }
        finally
        {
            saving = false; DiskEpoch++;
            if (!disposed) UpdateModified();
            if (recheckWhenSaved && !disposed) { recheckWhenSaved = false; DiskRecheck?.Invoke(); }
        }
    }

    /// <summary>
    /// Follows a rename of this file: saves go to <paramref name="next"/>, highlighting follows its extension and the
    /// language server closes the old document; the next inspection opens the new one. Text, selection, scroll and
    /// undo history stay because the buffer is the same.
    /// </summary>
    internal void Retarget(string next)
    {
        if (disposed || next == path) return;
        StopLanguage();
        path = next;
        frame.Highlight(next);
        if (IsEffectivelyVisible) languageTimer.Start();
    }

    private void ApplyIndentation()
    {
        Indentation = EditorIndentation.Resolve(IndentSettings, detectedIndent, editorConfig);
        Editor.UseTabs = Indentation.UseTabs; Editor.IndentSize = Indentation.Size; Editor.TabWidth = Indentation.TabWidth;
    }

    /// <summary>Reads the .editorconfig files above this file through the host, off the UI thread; a missing file is the usual case.</summary>
    private async Task ReadEditorConfigAsync()
    {
        var target = path;
        var files = await Task.Run(async () =>
        {
            var found = new List<(string Path, string Text)>();
            foreach (var candidate in EditorIndentation.ConfigPaths(target))
            {
                try { found.Add((candidate, (await host.ReadFileAsync(candidate)).Text)); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            return found;
        });
        if (disposed || target != path) return;
        editorConfig = EditorIndentation.Read(files, target);
        ApplyIndentation();
    }

    internal void Discard() { Editor.Text = original; ChangedOnDisk = false; UpdateModified(); }

    /// <summary>
    /// Throws away the unsaved edits and shows what is on disk now, after the user confirmed losing them; the read happens off the UI thread.
    /// </summary>
    internal async Task ReloadFromDiskAsync()
    {
        var file = await host.ReadFileAsync(path);
        if (disposed) return;
        var line = Editor.FirstVisibleLine;
        reloading = true;
        try { original = file.Text; DiskEpoch++; Editor.Text = file.Text; Editor.MarkSaved(); }
        finally { reloading = false; }
        Editor.ScrollToLine(line);
        ChangedOnDisk = false;
        saved(file.Text);
        UpdateModified();
    }

    /// <summary>
    /// Follows a change on disk while the buffer has no unsaved edits. A dirty buffer is kept;
    /// saving it later reports the conflict because the host compares against the stale original.
    /// </summary>
    internal bool Reload(string text)
    {
        if (disposed || HasPendingChanges || text == original) return false;
        var line = Editor.FirstVisibleLine;
        reloading = true;
        try { original = text; DiskEpoch++; Editor.Text = text; Editor.MarkSaved(); }
        finally { reloading = false; }
        Editor.ScrollToLine(line);
        UpdateModified();
        return true;
    }

    private void UpdateModified()
    {
        if (!HasPendingChanges && changedBanner.IsVisible) ChangedOnDisk = false;
        if (modified == HasPendingChanges) return;
        modified = HasPendingChanges;
        modifiedChanged();
    }

    public void Dispose() { if (disposed) return; disposed = true; StopLanguage(); Editor.Dispose(); }
}