using Avalonia.Controls;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.Scintilla;
using Tereditor.UI.Editor;

namespace Tereditor.UI.Rendering;

/// <summary>
/// What a source diff needs to answer language questions about its file. <paramref name="ModifiedText"/> reads the
/// whole modified side off the UI thread; <paramref name="ModifiedIsWorkingFile"/> says that side is the file on disk.
/// <paramref name="Editor"/> finds an open editor of the file, whose buffer the language server reads instead of the disk. It looks
/// only in the diff's own window: with an unsaved buffer in another window the host answers from that buffer while the diff maps against the disk.
/// </summary>
internal sealed record DiffLanguage(IProjectServices Host, string Workspace, string Path, bool ModifiedIsWorkingFile,
    Func<CancellationToken, Task<string>> ModifiedText, Func<CodeDocumentView?> Editor, Func<LanguageItem, Task> Navigate);

internal sealed partial class DiffView
{
    private readonly DiffLanguage? language;
    private LanguageResultsPopup? languageResults;
    private CancellationTokenSource? languageRequest;
    private (string Diff, Task<string> Text)? modifiedSide;
    // A request from this diff found the file's server running, so hovering may ask it.
    private bool languageRunning;
    private readonly Dictionary<ScintillaEditor, (EditorFrame Frame, LanguageRows Rows)> languageEditors = [];
    // The editor the chooser last answered for; a scope change searches there again.
    private (EditorFrame Frame, LanguageRows Rows)? lastLanguage;

    internal const string RemovedLine = "This line was removed, so it is not in the current file. Language features work on unchanged and added lines.";
    internal const string NotCode = "Place the caret on a line of code to use language features.";
    internal const string OutOfDate = "This diff is older than the file. It updates when the file changes; try again then.";
    internal const string UnsavedEdits = "This line has unsaved edits in the editor, so it cannot be matched to the text the language server reads.";
    internal const string NotInFile = "This line is not in the current file, so language features cannot resolve it from this diff.";

    private bool ServesLanguage => language is not null && LanguageSupport.Serves(language.Path);

    /// <summary>Whether this diff offers the navigation actions now, which the macOS menu bar follows.</summary>
    internal bool LanguageAvailable => ServesLanguage && !disposed;

    /// <summary>Runs a navigation action at the caret of <paramref name="editor"/>, one of this diff's editors, as its menu item does.</summary>
    internal void RunLanguageOperation(ScintillaEditor editor, string operation)
    {
        if (LanguageAvailable && languageEditors.TryGetValue(editor, out var target) && frames.Contains(target.Frame) &&
            CodeDocumentView.NavigationOperations.Any(entry => entry.Operation == operation))
            _ = RunLanguageAsync(target.Frame, target.Rows, operation);
    }

    /// <summary>The language chooser of this diff, once a language action has run; for checks.</summary>
    internal LanguageResultsPopup? LanguageResults => languageResults;

    private sealed record Resolved(LanguageRequest? Request, string? Text, string? Unavailable);

    private sealed record LanguageRows(IReadOnlyList<int?> Modified, IReadOnlyList<int> Prefixes, IReadOnlyList<string> Texts, IReadOnlyList<int> Kinds);

    // Gives one of this diff's editors the editor's language actions: its menu items and chords, Command-click and hover.
    // Rows that show a line of the modified side resolve against the current file; nothing is asked before the reader acts.
    private void AttachLanguage(EditorFrame frame, Side side, IReadOnlyList<int?> modified)
    {
        if (language is null) return;
        var editor = frame.Editor;
        var rows = new LanguageRows(modified, [.. side.Syntax.Select(line => line.PrefixLength)], side.Text.ToString().Split('\n'), side.Styles);
        languageEditors[editor] = (frame, rows);
        void Run(string operation) => _ = RunLanguageAsync(frame, rows, operation);
        LanguageKeys.Attach(editor, CodeDocumentView.NavigationOperations, () => ServesLanguage, Run);
        var menu = new ContextMenu { Name = "DiffLanguageMenu", Placement = PlacementMode.Pointer };
        menu.Opening += (_, e) =>
        {
            LanguageKeys.Remove(menu);
            if (!ServesLanguage || disposed) { e.Cancel = true; return; }
            foreach (var (label, operation, actionId) in CodeDocumentView.NavigationOperations) menu.Items.Add(LanguageKeys.Item(label, operation, actionId, Run));
        };
        editor.ContextMenu = menu;
        editor.CommandClicked += (_, _) => { if (ServesLanguage) Run("definition"); };
        // Hover never starts a server: it asks only once a request from here, or the file's editor, found it running.
        editor.HoverContent = async (point, token) =>
        {
            if (!ServesLanguage || disposed || !(languageRunning || language.Editor()?.LanguageAvailable == true)) return null;
            var resolved = await ResolveAsync(rows, point.Line, point.Column, "hover", token);
            if (resolved.Request is not { } request) return null;
            return await Task.Run(async () => LanguageResultsPopup.Hover(await language.Host.LanguageAsync(request, token), request.Path, token), token);
        };
    }

    private LanguageResultsPopup Results()
    {
        if (languageResults is { } existing) return existing;
        var results = languageResults = new LanguageResultsPopup { Name = "DiffLanguagePopup", Navigate = language!.Navigate };
        Children.Add(results);
        results.Closed += (_, _) => languageRequest?.Cancel();
        results.Rerun += operation =>
        {
            if (lastLanguage is { } last && frames.Contains(last.Frame)) _ = RunLanguageAsync(last.Frame, last.Rows, operation);
        };
        return results;
    }

    private async Task RunLanguageAsync(EditorFrame frame, LanguageRows rows, string operation)
    {
        if (disposed || language is null) return;
        languageRequest?.Cancel();
        var cancellation = languageRequest = new CancellationTokenSource();
        var token = cancellation.Token;
        var results = Results();
        results.Anchor = frame.Editor;
        lastLanguage = (frame, rows);
        var diff = text;
        var selection = frame.Editor.Selection;
        try
        {
            var resolved = await ResolveAsync(rows, selection.StartLine - 1, selection.StartColumn - 1, operation, token);
            if (disposed || token.IsCancellationRequested || diff != text || !frames.Contains(frame)) return;
            if (resolved.Request is not { } request) { results.ShowMessage(resolved.Unavailable!); return; }
            if (operation is "references" or "implementation") request = request with { Scope = results.Scope };
            await results.RunAsync(language.Host, operation, request, language.Path, resolved.Text, () => !disposed && diff == text && frames.Contains(frame),
                result => languageRunning |= LanguageResultsPopup.Running(result), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (!disposed && !token.IsCancellationRequested) { results.ShowMessage(error.Message); }
        finally
        {
            if (ReferenceEquals(languageRequest, cancellation)) languageRequest = null;
            cancellation.Dispose();
        }
    }

    // Maps a zero-based row and column of a diff editor to the current file. Reads happen off the UI thread; the open
    // editor's buffer is read here, in memory, because that is the text the server knows.
    private async Task<Resolved> ResolveAsync(LanguageRows rows, int row, int column, string operation, CancellationToken token)
    {
        if (row < 0 || row >= rows.Modified.Count || rows.Modified[row] is not { } number)
            return new(null, null, row >= 0 && row < rows.Kinds.Count && rows.Kinds[row] == (int)LineKind.Removed ? RemovedLine : NotCode);
        var prefix = rows.Prefixes[row];
        var content = rows.Texts[row].TrimEnd('\r');
        content = content.Length >= prefix ? content[prefix..] : "";
        column = Math.Max(0, column - prefix);
        var lsp = language!;
        var view = lsp.Editor();
        var buffer = view?.LanguageText;
        var bufferRequest = view?.BufferRequest(operation, 0, 0);
        var side = ModifiedSide();
        var (current, line) = await Task.Run(async () =>
        {
            var modified = await side.WaitAsync(token);
            var sideLines = Lines(modified);
            if (number - 1 >= sideLines.Length || sideLines[number - 1] != content) return ((string?)null, -2);
            var current = buffer ?? (lsp.ModifiedIsWorkingFile ? modified : (await lsp.Host.ReadFileAsync(lsp.Path, token)).Text);
            if (current == modified) return (current, number - 1);
            return (current, TextDiff.LineMap(sideLines, Lines(current))[number - 1]);
        }, token);
        if (line == -2) return new(null, null, OutOfDate);
        if (line < 0) return new(null, null, lsp.ModifiedIsWorkingFile && buffer is not null ? UnsavedEdits : NotInFile);
        var request = (bufferRequest ?? new LanguageRequest(lsp.Workspace, lsp.Path, operation)) with { Operation = operation, Line = line, Column = column };
        return new(request, current, null);
    }

    // One read of the modified side per diff text; a new diff reads it again.
    private Task<string> ModifiedSide()
    {
        if (modifiedSide is { } cached && cached.Diff == text && !cached.Text.IsFaulted && !cached.Text.IsCanceled) return cached.Text;
        var read = language!.ModifiedText;
        var task = Task.Run(async () => await read(CancellationToken.None));
        modifiedSide = (text, task);
        return task;
    }

    private static string[] Lines(string text) => [.. text.Split('\n').Select(line => line.TrimEnd('\r'))];

    private void DropLanguage()
    {
        languageRequest?.Cancel();
        if (languageResults is not null) languageResults.IsOpen = false;
        languageEditors.Clear();
        lastLanguage = null;
    }
}