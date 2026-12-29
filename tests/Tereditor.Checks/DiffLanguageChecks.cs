using System.Collections.Concurrent;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;
using Tereditor.UI;
using Tereditor.UI.Editor;
using Tereditor.UI.Rendering;

namespace Tereditor.Checks;

/// <summary>
/// Language features in source diffs over a fake language server: which rows resolve, to which line of the current
/// file (the disk, or an editor's unsaved buffer), what is refused and why, and that opening a diff asks nothing.
/// </summary>
internal static class DiffLanguageChecks
{
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private const string Disk = "const alpha = 1;\nconst beta = 2;\nexport function use() { return alpha + beta; }\n";

    internal static void Run(string fixture)
    {
        LineMaps();
        ProposedDiff(Path.Combine(fixture, "diff-lsp-proposed"));
        WorkingFile(Path.Combine(fixture, "diff-lsp-working"));
    }

    private static void LineMaps()
    {
        string[] side = ["// header", "const alpha = 1;", "const beta = 3;", "export function use() {}", ""];
        string[] current = ["const alpha = 1;", "const beta = 2;", "export function use() {}", ""];
        var map = TextDiff.LineMap(side, current);
        Require(map.SequenceEqual([-1, 0, -1, 2, 3]), "Unchanged lines must map to their current lines and changed ones to none: " + string.Join(",", map));
        Require(TextDiff.LineMap(current, current).SequenceEqual([0, 1, 2, 3]), "Equal texts must map line for line.");
        var large = Enumerable.Range(0, 3000).Select(index => "a" + index).ToArray();
        var shuffled = Enumerable.Range(0, 3000).Select(index => "b" + index).ToArray();
        Require(TextDiff.LineMap(["x", .. large, "y"], ["x", .. shuffled, "y"]) is var bounded && bounded[0] == 0 && bounded[^1] == 3001 && bounded[1..^1].All(line => line == -1),
            "A large changed middle must map only the common prefix and suffix.");
        Console.WriteLine("PASS diff line map: unchanged lines follow their shift, changed lines and large changed middles do not map");
    }

    private static ScintillaEditor Editor(Control view, string name) =>
        view.GetLogicalDescendants().OfType<ScintillaEditor>().First(editor => editor.Name == name);

    private static void Caret(ScintillaEditor editor, int row, int column)
    {
        var lines = editor.Text.Split('\n');
        editor.SelectRange(lines.Take(row).Sum(line => line.Length + 1) + column, 0);
    }

    private static void Press(ScintillaEditor editor, string action)
    {
        var gesture = ActiveKeymap.Gesture(action)!;
        editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = gesture.Key, KeyModifiers = gesture.KeyModifiers });
    }

    private static int Row(ScintillaEditor editor, string text) => Array.FindIndex(editor.Text.Split('\n'), line => line.TrimEnd('\r') == text);

    private static void RequireMessage(DiffView view, string message, ConcurrentQueue<LanguageRequest> requests, string what)
    {
        E2E.E2eWorkspace.Until(() => view.LanguageResults is { IsOpen: true } popup && popup.Status.Text == message);
        Require(requests.IsEmpty, what + " must not send a language request, sent " + string.Join(", ", requests.Select(request => request.Operation)));
        view.LanguageResults!.IsOpen = false;
    }

    private static Func<LanguageRequest, LanguageResult?> Server(ConcurrentQueue<LanguageRequest> requests) => request =>
    {
        if (request.Path != "Example.ts") return null;
        if (request.Operation is not ("inspect" or "status" or "close")) requests.Enqueue(request);
        return request.Operation switch
        {
            "definition" => new("ready", "Ready", "typescript") { Freshness = "current", Locations = [new("Example.ts", 0, 6, 0, 11, "alpha", "definition", "typescript")] },
            "references" => new("ready", "Ready", "typescript")
            {
                Freshness = "current",
                Locations = [new("Example.ts", 0, 6, 0, 11, "alpha"), new("Example.ts", 2, 31, 2, 36, "alpha")]
            },
            "hover" => new("ready", "Ready", "typescript") { Locations = [new("Example.ts", request.Line, request.Column, request.Line, request.Column, "```ts\nconst alpha: 1\n```", "hover", "typescript")] },
            _ => new("ready", "Ready", "typescript") { Freshness = "current" }
        };
    };

    private static string HoverShown(Func<Control>? content) => content is null ? "" : string.Join("\n",
        ((StackPanel)((ToolTip)content()).Content!).Children.OfType<TextBlock>().Select(block => string.Concat(block.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text))));

    // A proposed change is not on disk: its unchanged lines resolve against the file, its own lines are refused, and an
    // editor's unsaved buffer is what positions follow.
    private static void ProposedDiff(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Example.ts"), Disk);
        var requests = new ConcurrentQueue<LanguageRequest>();
        using var app = new E2E.E2eWorkspace(root, openFiles: false, prepare: host => host.LanguageReply = Server(requests));
        E2E.E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
        const string proposed = "// header\nconst alpha = 1;\nconst beta = 3;\nexport function use() { return alpha + beta; }\n";
        var open = app.Window.OpenProposedDiffAsync(app.Window.WorkspaceRoot, "Example.ts", proposed);
        E2E.E2eWorkspace.Until(() => open.IsCompleted); open.GetAwaiter().GetResult();
        E2E.E2eWorkspace.Until(() => app.Window.GetVisualDescendants().OfType<DiffView>().Any());
        var view = app.Window.GetVisualDescendants().OfType<DiffView>().Single();
        for (var round = 0; round < 20; round++) Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Require(requests.IsEmpty, "Opening a diff must not ask the language server anything.");

        view.SetPresentation(sideBySide: false, ignoreWhitespace: false);
        var inline = Editor(view, "DiffInlineText");
        // The unchanged "const alpha" row is line 2 of the proposal and line 1 of the file; the prefix column goes.
        Caret(inline, Row(inline, " const alpha = 1;"), 7);
        Press(inline, KeymapActions.GoToDeclaration);
        E2E.E2eWorkspace.Until(() => requests.Count == 1);
        requests.TryDequeue(out var definition);
        Require(definition is { Operation: "definition", Line: 0, Column: 6, Text: null }, $"An inline context row must ask about file line 0, column 6: {definition}");
        // One declaration opens like the editor's, and Back returns to the diff.
        E2E.E2eWorkspace.Until(() => app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter) is { Kind: "file", Path: "Example.ts" });
        var back = app.Window.GoBackAsync();
        E2E.E2eWorkspace.Until(() => back.IsCompleted && app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter)?.Kind == "proposed-diff");
        Console.WriteLine("PASS a diff's unchanged line goes to its declaration in the current file, and Back returns to the diff");

        inline = Editor(view, "DiffInlineText");
        Caret(inline, Row(inline, "-const beta = 2;"), 3);
        Press(inline, KeymapActions.GoToDeclaration);
        RequireMessage(view, DiffView.RemovedLine, requests, "A removed row");
        Caret(inline, Row(inline, "+// header"), 4);
        Press(inline, KeymapActions.GoToDeclaration);
        RequireMessage(view, DiffView.NotInFile, requests, "A line only the proposal has");
        Console.WriteLine("PASS removed lines and lines not in the current file say why and ask nothing");

        // Find Usages from the context menu lists both usages.
        Caret(inline, Row(inline, " export function use() { return alpha + beta; }"), 32);
        inline.RaiseEvent(new ContextRequestedEventArgs());
        E2E.E2eWorkspace.Until(() => inline.ContextMenu!.IsOpen);
        var usages = inline.ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Name == "Language_references");
        Require(inline.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(CodeDocumentView.NavigationOperations.Select(entry => "Language_" + entry.Operation)),
            "The diff menu must offer the editor's navigation actions.");
        usages.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        inline.ContextMenu!.Close();
        E2E.E2eWorkspace.Until(() => requests.Count == 1 && view.LanguageResults!.FindControl<ListBox>("LanguageItems")!.ItemCount == 2);
        requests.TryDequeue(out var references);
        Require(references is { Operation: "references", Line: 2, Column: 31, Scope: "workspace" }, $"Find Usages must ask about file line 2: {references}");
        Console.WriteLine("PASS Find Usages from a diff's menu lists the usages in the shared chooser");
        // Changing the scope searches once more, however many searches this diff ran before.
        for (var again = 0; again < 2; again++)
        {
            Press(inline, KeymapActions.FindUsages);
            E2E.E2eWorkspace.Until(() => requests.Count == 1);
            requests.TryDequeue(out _);
        }
        E2E.E2eWorkspace.Until(() => view.LanguageResults!.IsOpen && view.LanguageResults.FindControl<ComboBox>("LanguageScope")!.IsVisible);
        view.LanguageResults!.FindControl<ComboBox>("LanguageScope")!.SelectedIndex = 0;
        E2E.E2eWorkspace.Until(() => requests.Count >= 1);
        for (var round = 0; round < 40; round++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Require(requests.Count == 1 && requests.TryDequeue(out var scoped) && scoped is { Operation: "references", Scope: "file", Line: 2 },
            "A scope change must search exactly once with the new scope, sent " + requests.Count);
        view.LanguageResults!.FindControl<ComboBox>("LanguageScope")!.SelectedIndex = 1;
        E2E.E2eWorkspace.Until(() => requests.Count == 1);
        requests.TryDequeue(out _);
        view.LanguageResults!.IsOpen = false;
        Console.WriteLine("PASS a scope change in a diff's usages searches once, in the new scope");

        // Command-click (Ctrl-click off macOS) goes to the declaration under the pointer.
        var clickRow = Row(inline, " export function use() { return alpha + beta; }");
        var y = inline.LineTop(clickRow) + 4;
        var x = Enumerable.Range(0, 800).Select(step => step / 2.0).First(candidate => inline.PointAt(new(candidate, y)) is { Column: >= 33 });
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var command = Tereditor.Scintilla.PlatformCommand.Modifier;
        var raw = command == KeyModifiers.Meta ? RawInputModifiers.Meta : RawInputModifiers.Control;
        // Pointer positions are given in the window and read back relative to the editor.
        var top = TopLevel.GetTopLevel(inline)!;
        var at = inline.TranslatePoint(new(x, y), top)!.Value;
        inline.RaiseEvent(new PointerPressedEventArgs(inline, pointer, top, at, 1,
            new PointerPointProperties(raw | RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), command, 1));
        inline.RaiseEvent(new PointerReleasedEventArgs(inline, pointer, top, at, 2,
            new PointerPointProperties(raw, PointerUpdateKind.LeftButtonReleased), command, MouseButton.Left));
        for (var round = 0; round < 40 && requests.IsEmpty; round++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Require(!requests.IsEmpty, $"Command-click sent nothing: x={x} y={y} caret={inline.Selection.StartLine}:{inline.Selection.StartColumn} popup={view.LanguageResults?.IsOpen} {view.LanguageResults?.Status.Text} command={command}");
        requests.TryDequeue(out var clicked);
        Require(clicked is { Operation: "definition", Line: 2, Column: >= 32 }, $"Command-click must go to the declaration at the click: {clicked}");
        E2E.E2eWorkspace.Until(() => app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter) is { Kind: "file", Path: "Example.ts" });
        var backAgain = app.Window.GoBackAsync();
        E2E.E2eWorkspace.Until(() => backAgain.IsCompleted && app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter)?.Kind == "proposed-diff");
        inline = Editor(view, "DiffInlineText");
        Console.WriteLine("PASS Command-click in a diff goes to the declaration under the pointer");

        // Hover asks the server once a request found it running, and shows the answer.
        Caret(inline, 0, 0);
        var hover = inline.HoverContent!(new(Row(inline, " const alpha = 1;"), 8), CancellationToken.None);
        E2E.E2eWorkspace.Until(() => hover.IsCompleted);
        Require(HoverShown(hover.GetAwaiter().GetResult()) == "const alpha: 1", "Hover must show the server's answer without its code fence: " + HoverShown(hover.Result));
        requests.TryDequeue(out var hovered);
        Require(hovered is { Operation: "hover", Line: 0, Column: 7 }, $"Hover must ask about the mapped position: {hovered}");
        Console.WriteLine("PASS hover in a diff asks the running server about the mapped position and shows its code");

        // An editor with lines inserted above: the request carries its buffer and the shifted line.
        var file = app.Window.OpenDocumentAsync("Example.ts", true);
        E2E.E2eWorkspace.Until(() => file.IsCompleted); file.GetAwaiter().GetResult();
        var code = app.Window.GetVisualDescendants().OfType<CodeDocumentView>().Single();
        code.Editor.ReplaceRange(0, 0, "// one\n// two\n");
        var back3 = app.Window.GoBackAsync();
        E2E.E2eWorkspace.Until(() => back3.IsCompleted && app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter)?.Kind == "proposed-diff");
        while (requests.TryDequeue(out _)) { }
        inline = Editor(view, "DiffInlineText");
        Caret(inline, Row(inline, " const alpha = 1;"), 7);
        Press(inline, KeymapActions.GoToDeclaration);
        E2E.E2eWorkspace.Until(() => requests.Any(request => request.Operation == "definition"));
        var buffered = requests.First(request => request.Operation == "definition");
        Require(buffered is { Line: 2, Column: 6, Dirty: true } && buffered.Text == code.Editor.Text && buffered.DocumentId.Length > 0,
            $"With unsaved lines above, the request must carry the buffer and its line 2: {buffered with { Text = buffered.Text?.Length.ToString() }}");
        Console.WriteLine("PASS with an editor's unsaved edits the diff asks about the buffer's line, as the editor does");

        // The file editor hovers the same way, over its own buffer, once its server runs.
        while (requests.TryDequeue(out _)) { }
        E2E.E2eWorkspace.Until(() => code.LanguageAvailable);
        var editorHover = code.Editor.HoverContent!(new(2, 7), CancellationToken.None);
        E2E.E2eWorkspace.Until(() => editorHover.IsCompleted);
        Require(HoverShown(editorHover.GetAwaiter().GetResult()) == "const alpha: 1" && requests.TryDequeue(out var fromEditor) && fromEditor is { Operation: "hover", Line: 2, Column: 7 } && fromEditor.Text == code.Editor.Text,
            "The editor's hover must ask about its buffer at the pointer.");
        Console.WriteLine("PASS the file editor's hover asks about its buffer once its server runs");

        // A Changes review is a diff tab too: Back from a declaration returns to it.
        app.Window.Layout.Open(new Tereditor.UI.Docking.DockTab("changes:all:", "Changes", "changes", Scope: "all"), true);
        E2E.E2eWorkspace.Until(() => app.Window.Location.Tab == "changes:all:");
        var target = app.Window.OpenDocumentAsync("Example.ts", true);
        E2E.E2eWorkspace.Until(() => target.IsCompleted && app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter)?.Kind == "file");
        var toReview = app.Window.GoBackAsync();
        E2E.E2eWorkspace.Until(() => toReview.IsCompleted && app.Window.Layout.Selected(app.Window.Layout.View.FocusedCenter)?.Id == "changes:all:");
        Console.WriteLine("PASS Back returns to a Changes review tab");
    }

    // A diff whose new side is the working file maps rows line for line, and says so when the file moved on.
    private static void WorkingFile(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Example.ts"), Disk);
        var requests = new ConcurrentQueue<LanguageRequest>();
        using var app = new E2E.E2eWorkspace(root, openFiles: false, prepare: host => host.LanguageReply = Server(requests));
        E2E.E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
        var navigated = new ConcurrentQueue<LanguageItem>();
        var language = new DiffLanguage(app.Host, app.Window.WorkspaceRoot, "Example.ts", true,
            async token => (await app.Host.ReadFileAsync("Example.ts", token)).Text, () => null,
            item => { navigated.Enqueue(item); return Task.CompletedTask; });
        var diff = TextDiff.Unified("Example.ts", "const alpha = 0;\nexport function use() { return alpha + beta; }\n", Disk);
        var view = new DiffView(diff, "Example.ts", 1000, language: language);
        var window = new Window { Width = 1400, Height = 500, Content = view };
        window.Show(app.Window);
        try
        {
            view.SetPresentation(sideBySide: true, ignoreWhitespace: false);
            var next = Editor(view, "DiffNewText");
            Caret(next, Row(next, "const beta = 2;"), 6);
            Press(next, KeymapActions.GoToDeclaration);
            E2E.E2eWorkspace.Until(() => navigated.Count == 1);
            requests.TryDequeue(out var added);
            Require(added is { Operation: "definition", Line: 1, Column: 6, Text: null }, $"An added row of the working file must ask about its own line: {added}");
            Require(navigated.Single().Line == 0, "A single declaration must open through the diff's navigation.");
            Console.WriteLine("PASS a working-file diff resolves an added line directly against the file");

            // Side by side: an unchanged row of the old side resolves like the new side's.
            var old = Editor(view, "DiffOldText");
            Caret(old, Row(old, "export function use() { return alpha + beta; }"), 7);
            Press(old, KeymapActions.GoToDeclaration);
            E2E.E2eWorkspace.Until(() => navigated.Count == 2);
            requests.TryDequeue(out var fromOld);
            Require(fromOld is { Operation: "definition", Line: 2, Column: 7 }, $"An old-side unchanged row must ask about its current line: {fromOld}");
            Caret(old, Row(old, "const alpha = 0;"), 7);
            Press(old, KeymapActions.GoToDeclaration);
            RequireMessage(view, DiffView.RemovedLine, requests, "An old-side removed row");
            Console.WriteLine("PASS side by side: an old-side unchanged row resolves to its line in the current file, a removed one says why");

            File.WriteAllText(Path.Combine(root, "Example.ts"), "const alpha = 5;\n" + Disk);
            view.Update(diff + "\n");
            next = Editor(view, "DiffNewText");
            Caret(next, Row(next, "const beta = 2;"), 6);
            Press(next, KeymapActions.GoToDeclaration);
            RequireMessage(view, DiffView.OutOfDate, requests, "A diff older than the file");
            Console.WriteLine("PASS a working-file diff says so when the file moved on since the diff was read");
        }
        finally { window.Close(); view.Dispose(); }
    }
}