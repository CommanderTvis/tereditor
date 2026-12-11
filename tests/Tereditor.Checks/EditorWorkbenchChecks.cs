using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Scintilla;
using Tereditor.UI;
using Tereditor.UI.Editor;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class EditorWorkbenchChecks
{
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
    private static void Pump(Func<bool> done)
    {
        var deadline = Awake.Now.AddSeconds(15);
        while (!done() && Awake.Now < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
        Dispatcher.UIThread.RunJobs();
        Require(done(), "Editor workbench operation timed out.");
    }
    private static void Await(Task task) { Pump(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static ScintillaEditor Editor(Window window) => window.GetLogicalDescendants().OfType<ScintillaEditor>().Single();
    private static bool Dotted(Window window, string tab) =>
        window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "DockTab_file_" + tab)
            .GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "ModifiedTab").IsVisible;
    private static void Answer(Window window, string label)
    {
        Pump(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Any(open => open.IsVisible));
        var dialog = Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Single(open => open.IsVisible);
        dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: var text } && text == label)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(() => !dialog.IsShown());
    }
    private static void AwaitConflict(Window window) =>
        Pump(() => Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Any(dialog => dialog.Tag as string == "SaveConflictDialog" && dialog.IsVisible));
    private static void Save(Window window, RawInputModifiers? command = null)
    {
        var chord = command ?? E2E.E2eWorkspace.Command;
        window.KeyPress(Key.S, chord, PhysicalKey.S, "s");
        window.KeyRelease(Key.S, chord, PhysicalKey.S, "s");
    }
    internal static void FileLinkPosition(string fixture)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var root = Path.Combine(fixture, "file-link-editor");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "missing"));
        File.WriteAllText(Path.Combine(root, "target.cs"), "// first\n// second\nclass Third {}\n");
        var window = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(root)), root,
            new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        window.Show(); Pump(() => window.WorkspaceMounted);
        try
        {
            Await(window.OpenDocumentAsync("target.cs", true, line: 2, raw: true, column: 4));
            window.UpdateLayout();
            Pump(() => Editor(window).Selection.StartLine == 2);
            Require(Editor(window).Selection.StartColumn == 4, "Terminal file position did not move the editor caret.");
        }
        finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    // A chat link such as options/locale/locale_en-US.json:760 opens the JSON tree by default; the line must still land in the code view.
    internal static void FileLinkJsonPosition(string fixture)
    {
        var root = Path.Combine(fixture, "file-link-json");
        Directory.CreateDirectory(Path.Combine(root, "options"));
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "missing"));
        File.WriteAllText(Path.Combine(root, "options", "locale.json"), "{\n  \"a\": 1,\n  \"bb\": 2,\n  \"c\": 3\n}\n");
        var window = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(root)), root,
            new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        window.Show(); Pump(() => window.WorkspaceMounted);
        try
        {
            Await(window.OpenDocumentAsync("options/locale.json", true, line: 3));
            window.UpdateLayout();
            Pump(() => window.GetLogicalDescendants().OfType<ScintillaEditor>().Any() && Editor(window).CaretLine == 3);
            Require(Editor(window).CaretLine == 3, "A .json file opened with a line did not put the caret on that line.");
            Await(window.OpenDocumentAsync("options/locale.json", true, line: 4, column: 5));
            Pump(() => Editor(window).Selection.StartLine == 4);
            Require(Editor(window).Selection.StartColumn == 5, "A .json file opened with a line and column did not put the caret there.");
        }
        finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    // A trackpad pinch (or a zooming wheel, a browser's pinch) over the code sizes the editor text continuously, not the window's page zoom, and the size it settles on is reported once.
    private static void EditorPinch(string fixture)
    {
        var root = Path.Combine(fixture, "pinch-editor");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "missing"));
        File.WriteAllText(Path.Combine(root, "pinch.cs"), "class Pinch {}\n");
        var window = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(root)), root,
            new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        var chosen = 0;
        void Chosen() => chosen++;
        ScintillaEditor.TextSizeChosen += Chosen;
        window.Show(); Pump(() => window.WorkspaceMounted);
        try
        {
            Await(window.OpenDocumentAsync("pinch.cs", true, raw: true));
            window.UpdateLayout();
            var editor = Editor(window);
            ScintillaEditor.TextSize = ScintillaEditor.DefaultTextSize;
            var page = window.Preferences.Zoom;
            bool Magnify(double delta)
            {
                var pinch = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, editor,
                    new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0,
                    new PointerPointProperties(), KeyModifiers.None, new Vector(delta, 0));
                editor.RaiseEvent(pinch);
                return pinch.Handled;
            }
            Require(Magnify(0.25) && Magnify(0.25), "The editor claims a trackpad pinch over the code.");
            Require(ScintillaEditor.TextSize == ScintillaEditor.DefaultTextSize * 1.5 && window.Preferences.Zoom == page,
                $"A pinch over the code sizes the editor text against its starting size and leaves the page zoom alone ({ScintillaEditor.TextSize}, {window.Preferences.Zoom}).");
            Magnify(10);
            Require(ScintillaEditor.TextSize == ScintillaEditor.MaximumTextSize, "A pinch stops at the largest text size.");
            Magnify(-0.1);
            Require(ScintillaEditor.TextSize < ScintillaEditor.MaximumTextSize, "Pinching back from the limit responds at once.");
            Require(chosen == 0, "The size is not reported while the pinch goes on.");
            E2E.E2eWorkspace.Settle(400);
            Require(chosen == 1, $"The size a pinch settles on is reported once ({chosen}).");
            var size = ScintillaEditor.TextSize;
            var top = editor.VerticalPixelOffset;
            TerminalFontZoomChecks.Wheel(window, editor, -2, KeyModifiers.Control);
            Require(ScintillaEditor.TextSize < size && editor.VerticalPixelOffset == top,
                $"Control with the wheel sizes the code instead of scrolling it ({size} then {ScintillaEditor.TextSize}).");
            E2E.E2eWorkspace.Settle(400);
            Require(chosen == 2 && window.Preferences.Zoom == page, $"A zooming wheel settles like a pinch, and the page zoom never moved ({chosen}, {window.Preferences.Zoom}).");
            Console.WriteLine("PASS workbench editor: a trackpad pinch and a zooming wheel size the code, not the page, and report the size they settle on");
        }
        finally
        {
            ScintillaEditor.TextSizeChosen -= Chosen;
            ScintillaEditor.TextSize = ScintillaEditor.DefaultTextSize;
            window.Close(); Dispatcher.UIThread.RunJobs();
        }
    }

    // The four answers to "the file changed on disk", driven with canned answers instead of dialogs.
    private static void SaveConflictChoices(string fixture)
    {
        var root = Path.Combine(fixture, "save-conflicts"); Directory.CreateDirectory(root);
        var file = Path.Combine(root, "note.txt");
        var host = new LocalProjectAdapter(new ProjectServices(root));
        CodeDocumentView Open(out List<string> log)
        {
            File.WriteAllText(file, "one\n");
            var document = Task.Run(() => host.ReadFileAsync("note.txt").AsTask()).GetAwaiter().GetResult();
            var view = new CodeDocumentView(document, root, host, () => { }, _ => { }, () => { }, error => throw error, find: false);
            view.Editor.ReplaceRange(0, view.Editor.Text.Length, "mine\n");
            File.WriteAllText(file, "theirs\n");
            log = [];
            return view;
        }
        Task<Exception?> Save(CodeDocumentView view, SaveConflictChoice first, List<string> log, bool confirm = true, SaveConflictChoice? second = null)
        {
            var answers = new Queue<SaveConflictChoice>([first, .. second is { } next ? [next] : Array.Empty<SaveConflictChoice>()]);
            return SaveConflicts.SaveAsync(view, () => { log.Add("ask"); return Task.FromResult(answers.Dequeue()); },
                () => { log.Add("confirm"); return Task.FromResult(confirm); }, text => { log.Add("compare:" + File.ReadAllText(file).Trim() + "->" + text.Trim()); return Task.CompletedTask; });
        }
        Exception? Result(Task<Exception?> task) { Pump(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }

        var view = Open(out var log);
        var outcome = Result(Save(view, SaveConflictChoice.Cancel, log));
        Require(outcome is SaveDeclinedException && view.Editor.IsModified && File.ReadAllText(file) == "theirs\n" && log.SequenceEqual(["ask"]),
            $"Cancel must change nothing: {outcome?.GetType().Name} {outcome?.Message}, modified {view.Editor.IsModified}, disk {File.ReadAllText(file).Trim()}, {string.Join("|", log)}.");
        Require(view.ChangedOnDisk, "A conflicting save marks the buffer as changed on disk.");
        view = Open(out log);
        Require(Result(Save(view, SaveConflictChoice.Compare, log)) is SaveDeclinedException && view.Editor.IsModified && File.ReadAllText(file) == "theirs\n"
            && log.SequenceEqual(["ask", "compare:theirs->mine"]), "Compare shows disk text against buffer text and keeps the edits: " + string.Join("|", log));
        view = Open(out log);
        Require(Result(Save(view, SaveConflictChoice.Overwrite, log)) is null && !view.Editor.IsModified && File.ReadAllText(file) == "mine\n" && !view.ChangedOnDisk, "Overwrite must save the buffer over the disk text.");
        view = Open(out log);
        Require(Result(Save(view, SaveConflictChoice.Reload, log, confirm: false, second: SaveConflictChoice.Cancel)) is SaveDeclinedException && view.Editor.Text == "mine\n" && view.Editor.IsModified
            && log.SequenceEqual(["ask", "confirm", "ask"]), "A declined reload confirmation keeps the edits and asks again: " + string.Join("|", log));
        view = Open(out log);
        Require(Result(Save(view, SaveConflictChoice.Reload, log)) is null && view.Editor.Text == "theirs\n" && !view.Editor.IsModified && File.ReadAllText(file) == "theirs\n"
            && log.SequenceEqual(["ask", "confirm"]), "A confirmed reload shows the disk text as a clean buffer.");
        Console.WriteLine("PASS save conflict choices: cancel keeps everything, compare diffs disk against buffer, overwrite saves, reload needs confirmation");
    }

    internal static void Run(string fixture)
    {
        if (!OperatingSystem.IsMacOS()) return;
        FileLinkPosition(fixture);
        EditorPinch(fixture);
        SaveConflictChoices(fixture);
        LargeDiff(fixture);
        Limits(fixture);
        var root = Path.Combine(fixture, "editor-workbench"); Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + Path.Combine(root, "missing"));
        File.WriteAllText(Path.Combine(root, "first.cs"), "class First {}\n");
        File.WriteAllText(Path.Combine(root, "second.cs"), "class Second {}\n");
        var host = new LocalProjectAdapter(new ProjectServices(root));
        var window = new WorkbenchWindow(host, root, new ProfileStore(Path.Combine(root, ".profile")), E2E.E2eTerminals.Plain);
        window.Show(); Pump(() => window.WorkspaceMounted);
        try
        {
            Await(window.OpenDocumentAsync("first.cs")); window.UpdateLayout();
            var editor = Editor(window); editor.Focus();
            window.KeyPress(Key.F, E2E.E2eWorkspace.Command, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, E2E.E2eWorkspace.Command, PhysicalKey.F, "f");
            var findInput = window.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "FindInput");
            Require(findInput.IsFocused, "Command+F in a file editor must focus Find.");
            findInput.Text = "First";
            Dispatcher.UIThread.RunJobs();
            Require(editor.Selection.Text == "First" && !editor.IsModified, "File Find must select without editing.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Require(editor.IsFocused, "Closing file Find must restore the editor focus.");
            editor.SelectRange(0, 0);
            window.KeyTextInput("// edited\n"); Dispatcher.UIThread.RunJobs();
            Require(editor.IsFocused, "Keeping an edited preview lost keyboard focus.");
            window.KeyTextInput("// continued typing\n"); Dispatcher.UIThread.RunJobs();
            Require(editor.Text.Contains("continued typing", StringComparison.Ordinal), "Typing stopped after keeping a preview.");
            var group = window.Layout.View.FocusedCenter;
            Require(editor.IsModified && window.Layout.Tabs(group).Single(tab => tab.Path == "first.cs").Preview == false,
                "Editing did not retain the preview tab.");
            Require(Dotted(window, "first.cs"), "Modified tab did not show the unsaved dot.");
            window.Layout.Close(group, "file:first.cs");
            Answer(window, "Cancel");
            Require(window.Layout.Tabs(group).Any(tab => tab.Path == "first.cs") && editor.IsModified, "Canceling the save prompt closed a dirty editor.");
            window.Close(); Answer(window, "Cancel");
            Require(window.IsVisible, "Window closed with unsaved editor text.");
            var edited = editor.Text;
            Await(window.OpenDocumentAsync("first.cs", true));
            Require(ReferenceEquals(editor, Editor(window)) && editor.Text == edited, "Reopening replaced the live editor buffer.");
            Await(window.OpenDocumentAsync("second.cs", true));
            Await(window.OpenDocumentAsync("first.cs", true));
            Require(ReferenceEquals(editor, Editor(window)) && editor.Text == edited, "Tab switching discarded edits.");
            editor.Focus();
            Save(window);
            Pump(() => !editor.IsModified);
            Require(File.ReadAllText(Path.Combine(root, "first.cs")) == edited, "Cmd+S did not save the workbench file.");
            Require(!Dotted(window, "first.cs"), "Saved tab kept the unsaved dot.");
            window.KeyTextInput("// ctrl\n"); Dispatcher.UIThread.RunJobs();
            Save(window, RawInputModifiers.Control);
            Pump(() => !editor.IsModified);
            edited = editor.Text;
            Require(File.ReadAllText(Path.Combine(root, "first.cs")) == edited, "Ctrl+S did not save the workbench file.");
            window.KeyTextInput("// conflict\n"); Dispatcher.UIThread.RunJobs();
            File.WriteAllText(Path.Combine(root, "first.cs"), "external change\n");
            var firstPath = Path.Combine(root, "first.cs");
            Save(window); AwaitConflict(window);
            var question = string.Join(" ", Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Single().GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));
            Require(question.Contains("first.cs changed on disk", StringComparison.Ordinal), "The conflict dialog did not name the file: " + question);
            var buttons = Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Single().GetLogicalDescendants().OfType<Button>().Select(button => (button.Content as TextBlock)?.Text).ToArray();
            Require(buttons.SequenceEqual(["Compare", "Reload from disk", "Overwrite file", "Cancel"]), "The conflict dialog actions were: " + string.Join(", ", buttons));
            Answer(window, "Cancel");
            Require(editor.IsModified && File.ReadAllText(firstPath) == "external change\n", "Cancel in the conflict dialog changed the file or lost the buffer.");
            Require(!window.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "WorkspaceError" && !string.IsNullOrEmpty(text.Text)), "Cancel in the conflict dialog still reported an error.");
            Require(window.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "FileChangedOnDisk").IsVisible, "A dirty editor whose file changed did not say so.");
            // Compare opens the read-only diff of the disk text against the buffer and leaves the edits alone.
            Save(window); AwaitConflict(window); Answer(window, "Compare");
            Pump(() => window.Layout.Tabs(group).Any(tab => tab.Kind == "proposed-diff"));
            Require(editor.IsModified && File.ReadAllText(firstPath) == "external change\n", "Compare changed the file or the buffer.");
            var diff = window.Layout.Tabs(group).Single(tab => tab.Kind == "proposed-diff");
            Require(diff.Title.Contains("disk vs. editor", StringComparison.Ordinal), "The compare tab is not titled as disk against editor: " + diff.Title);
            var unified = Tereditor.UI.TextDiff.Unified("first.cs", "external change\n", editor.Text);
            Require(unified.Contains("-external change", StringComparison.Ordinal) && unified.Contains("+// conflict", StringComparison.Ordinal), "The compare diff is not disk text against buffer text.");
            window.Layout.Close(group, diff.Id);
            Await(window.OpenDocumentAsync("first.cs", true)); editor.Focus();
            // Reload from disk throws the edits away, but only after a second confirmation; declining returns to the question.
            Save(window); AwaitConflict(window); Answer(window, "Reload from disk");
            Answer(window, "Cancel");
            AwaitConflict(window);
            Require(editor.IsModified, "Declining the reload confirmation still discarded the edits.");
            Answer(window, "Reload from disk");
            Answer(window, "Reload from disk");
            Pump(() => !editor.IsModified);
            Require(editor.Text == "external change\n" && File.ReadAllText(firstPath) == "external change\n" && !Dotted(window, "first.cs"), "Reload from disk did not show the disk text as a clean buffer.");
            // Overwrite saves the buffer over the disk version.
            window.KeyTextInput("// overwrite\n"); Dispatcher.UIThread.RunJobs();
            File.WriteAllText(firstPath, "external two\n");
            Save(window); AwaitConflict(window); Answer(window, "Overwrite file");
            Pump(() => !editor.IsModified);
            Require(File.ReadAllText(firstPath) == editor.Text && editor.Text.Contains("// overwrite", StringComparison.Ordinal), "Overwrite file did not write the buffer over the disk text.");
            edited = editor.Text;
            window.KeyTextInput("// dirty\n"); Dispatcher.UIThread.RunJobs();
            window.Layout.Close(group, "file:first.cs");
            Answer(window, "Don't Save");
            Require(window.Layout.Tabs(group).All(tab => tab.Path != "first.cs") && File.ReadAllText(firstPath) == edited,
                "Don't Save did not close the tab without writing.");
            Await(window.OpenDocumentAsync("second.cs", true)); window.UpdateLayout();
            Editor(window).Focus(); window.KeyTextInput("// saved on close\n"); Dispatcher.UIThread.RunJobs();
            window.Layout.Close(group, "file:second.cs");
            Answer(window, "Save");
            Pump(() => window.Layout.Tabs(group).All(tab => tab.Path != "second.cs"));
            Require(File.ReadAllText(Path.Combine(root, "second.cs")).StartsWith("// saved on close", StringComparison.Ordinal), "Save in the close prompt did not write the file.");
            // A save that fails during the close prompt names the file and workspace and offers a way out instead of a dead end.
            Await(window.OpenDocumentAsync("second.cs", true)); window.UpdateLayout();
            Editor(window).Focus(); window.KeyTextInput("// doomed\n"); Dispatcher.UIThread.RunJobs();
            File.WriteAllText(Path.Combine(root, "second.cs"), "external again\n");
            window.Close(); Answer(window, "Save");
            AwaitConflict(window);
            var failure = string.Join(" ", Tereditor.Plugins.UI.Kit.DialogWindow.On(window).OfType<DialogWindow>().Single().GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));
            Require(failure.Contains("second.cs", StringComparison.Ordinal) && failure.Contains("changed on disk", StringComparison.Ordinal),
                "The save failure dialog did not name the file and the reason: " + failure);
            Answer(window, "Cancel");
            Require(window.IsVisible && Editor(window).IsModified, "Canceling a failed save closed the window or lost the buffer.");
            window.Layout.Close(group, "file:second.cs"); Answer(window, "Save");
            AwaitConflict(window); Answer(window, "Reload from disk");
            Answer(window, "Reload from disk");
            Pump(() => window.Layout.Tabs(group).All(tab => tab.Path != "second.cs"));
            Require(File.ReadAllText(Path.Combine(root, "second.cs")) == "external again\n", "Reloading a conflicted file at close wrote it.");
            Console.WriteLine("PASS workbench editor preview retention, unsaved dot, save/don't save/cancel prompts, reopening, tab switching, Cmd/Ctrl+S and conflict recovery");
        }
        finally
        {
            foreach (var editor in window.GetLogicalDescendants().OfType<ScintillaEditor>()) editor.MarkSaved();
            window.Close();
        }
        ScrollBars(root);
    }

    // The dock separator's hit area overlaps the pane edge; the editor scrollbar must stay reachable there.
    private static void ScrollBars(string root)
    {
        File.WriteAllText(Path.Combine(root, "long.cs"), string.Join('\n', Enumerable.Range(0, 400).Select(line => $"// line {line}")));
        var window = new WorkbenchWindow(new LocalProjectAdapter(new ProjectServices(root)), root, new ProfileStore(Path.Combine(root, ".scroll-profile")), E2E.E2eTerminals.Plain);
        window.Show(); Pump(() => window.WorkspaceMounted);
        try
        {
            Await(window.OpenDocumentAsync("long.cs")); window.UpdateLayout();
            var bar = window.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Single(item => item.Name == "EditorVerticalScroll");
            Pump(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); return bar.IsVisible && bar.Bounds.Height > 0; });
            // Probe the thin resting indicator at the bar's outer edge, where the separator's hit area competes.
            var bottom = bar.TranslatePoint(new Point(bar.Bounds.Width - 2, bar.Bounds.Height - 24), window)!.Value;
            window.MouseMove(bottom); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var hit = window.InputHitTest(bottom) as Visual;
            Require(hit is not null && (hit == bar || hit.GetVisualAncestors().Contains(bar)), $"The editor scrollbar must receive the pointer at the pane edge (hit {hit?.GetType().Name}).");
            var value = bar.Value;
            window.MouseDown(bottom, MouseButton.Left); window.MouseUp(bottom, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            Require(bar.Value > value && Editor(window).FirstVisibleLine > 0, "Clicking the track below the thumb must page down.");
            Console.WriteLine("PASS workbench editor scrollbars stay reachable beside the pane separator and page in the pressed direction");
        }
        finally { window.Close(); }
    }

    // Laying the whole diff out as text blocks froze the app on large diffs; the Scintilla sides lay out only what is visible.
    private static readonly string Wide = string.Join(' ', Enumerable.Repeat("wrapping text", 40));

    private static void LargeDiff(string fixture)
    {
        const int lines = 50_000;
        var directory = E2E.IsolatedGit.Repository(Path.Combine(fixture, "large-diff"),
            ("big.txt", string.Concat(Enumerable.Range(0, lines).Select(index => $"original line {index}\n"))));
        using var app = new E2E.E2eWorkspace(directory, openFiles: false);
        // Wide enough that the diff opens split rather than inline.
        app.Window.Width = 1800;
        File.WriteAllText(Path.Combine(directory, "big.txt"), string.Concat(Enumerable.Range(0, lines).Select(index => $"changed line {index} {Wide}\n")));
        Await(app.Window.RefreshAsync());
        app.ShowTool("changes");
        Button Row() => app.Find<Control>("ChangesPanel").GetLogicalDescendants().OfType<Button>()
            .Single(button => Avalonia.Automation.AutomationProperties.GetName(button) == "big.txt");
        Pump(() => app.Find<Control>("ChangesPanel").GetLogicalDescendants().OfType<Button>()
            .Any(button => Avalonia.Automation.AutomationProperties.GetName(button) == "big.txt"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        app.Click(Row(), twice: true);
        ScintillaEditor Side(string name) => app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Single(editor => editor.Name == name);
        // Over 2000 changed lines the diff waits behind the expensive-diff notice until Show diff anyway.
        Pump(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "DiffShowAnyway" && button.IsEffectivelyVisible));
        app.Click(app.Window.GetLogicalDescendants().OfType<Button>().First(button => button.Name == "DiffShowAnyway" && button.IsEffectivelyVisible));
        Pump(() => app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Any(editor => editor.Name == "DiffNewText" && editor.IsEffectivelyVisible));
        app.Window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Require(clock.Elapsed < TimeSpan.FromSeconds(5), $"A {lines}-line diff took {clock.Elapsed.TotalSeconds:0.0}s to show.");
        Require(Side("DiffOldText").Text.Split('\n').Length == lines && Side("DiffNewText").Text.Contains($"changed line {lines - 1}", StringComparison.Ordinal),
            "Both sides of a large diff must hold every changed line.");
        var probe = Side("DiffNewText");
        Require(probe.Document.Send(ScintillaMessage.GetStyleAt, 0) != 0 && Side("DiffOldText").Document.Send(ScintillaMessage.GetStyleAt, 0) != 0,
            "Added and removed diff lines must carry their line style.");
        var oldSide = Side("DiffOldText");
        var center = probe.TranslatePoint(new Point(probe.Bounds.Width / 2, probe.Bounds.Height / 2), app.Window)!.Value;
        // The new side's rows wrap and the old side's do not: it must follow the document line and never pull back.
        var previous = probe.VerticalPixelOffset;
        for (var step = 0; step < 12; step++)
        {
            app.Window.MouseWheel(center, new Vector(0, -1.3)); Dispatcher.UIThread.RunJobs();
            Require(probe.VerticalPixelOffset > previous && oldSide.DocumentPosition.Line == probe.DocumentPosition.Line,
                $"Split diff sides must follow the scrolled side ({previous} -> {probe.VerticalPixelOffset}; lines {probe.DocumentPosition.Line} vs {oldSide.DocumentPosition.Line}).");
            previous = probe.VerticalPixelOffset;
        }
        Require(probe.WrapCount(probe.DocumentPosition.Line) > 1, "The large diff's new side must wrap for the scroll check.");
        Console.WriteLine($"PASS large diff: {lines} changed lines shown in {clock.ElapsedMilliseconds} ms");
    }

    // Oversized documents degrade to a cheaper viewer instead of stalling the window.
    private static void Limits(string fixture)
    {
        var markdown = "# Big\n\n" + string.Concat(Enumerable.Range(0, 40_000).Select(index => $"Paragraph {index} with some text.\n\n"));
        var directory = E2E.IsolatedGit.Repository(Path.Combine(fixture, "viewer-limits"), ("BIG.md", markdown));
        File.WriteAllText(Path.Combine(directory, "huge.txt"), new string('x', 33 * 1024 * 1024));
        File.WriteAllText(Path.Combine(directory, "BIG.md"), markdown + "Appended paragraph.\n");
        using var app = new E2E.E2eWorkspace(directory, openFiles: false);
        // Wide enough that the fallback source diff opens split rather than inline.
        app.Window.Width = 1800;
        T? Visible<T>(string name) where T : Control =>
            app.Window.GetLogicalDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible);

        Await(app.Window.OpenDocumentAsync("huge.txt"));
        Pump(() => Visible<TextBlock>("TooLargeNotice") is not null);
        Require(!app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Any(editor => editor.IsEffectivelyVisible),
            "A file past the Scintilla limit must show a notice instead of an editor.");

        Await(app.Window.OpenDocumentAsync("BIG.md"));
        Pump(() => app.Window.GetLogicalDescendants().OfType<ScintillaEditor>().Any(editor => editor.IsEffectivelyVisible && editor.Text.StartsWith("# Big", StringComparison.Ordinal)));

        E2E.ChangesFixture.ShowChanges(app);
        E2E.ChangesFixture.ClickRow(app, "BIG.md", twice: true);
        Pump(() => Visible<Avalonia.Controls.Primitives.ToggleButton>("DiffView_markdown") is { IsEnabled: false } &&
            Visible<ScintillaEditor>("DiffNewText")?.Text.Contains("Appended paragraph.", StringComparison.Ordinal) == true);
        // The headless mouse is shared; outlast the double-click interval so the next window's first click stays single.
        E2E.E2eWorkspace.Settle(550);
        Console.WriteLine("PASS viewer limits: oversized files show a notice, large Markdown opens as source and its rendered diff falls back to source");
    }
}