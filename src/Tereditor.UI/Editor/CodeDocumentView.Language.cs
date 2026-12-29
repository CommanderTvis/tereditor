using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;

namespace Tereditor.UI.Editor;

internal sealed partial class CodeDocumentView
{
    private readonly EditorFrame frame;
    private bool firstColorsPending = true;

    private async Task RevealCodeColorsAsync(bool semantic = false)
    {
        if (!semantic)
        {
            frame.DeferSyntaxColors = false;
            await frame.HighlightingReady;
        }
        if (disposed) return;
        firstColorsPending = false; frame.Opacity = 1;
    }
    private readonly string languageDocument = Guid.NewGuid().ToString("N");
    private readonly DispatcherTimer languageTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? languageRequest;
    private long languageVersion;
    private bool languageBusy;
    private LanguageResultsPopup Results => this.FindControl<LanguageResultsPopup>("LanguagePopup")!;

    /// <summary>One of the language chooser's controls, found in its own name scope.</summary>
    internal T LanguageControl<T>(string name) where T : Control => name == "LanguagePopup" ? (T)(Control)Results : Results.FindControl<T>(name)!;

    internal Func<LanguageItem, Task>? NavigateLanguage
    {
        get => Results.Navigate;
        set => Results.Navigate = value;
    }
    internal string LanguageSourceServer { get; set; } = "";

    /// <summary>Whether a server this host can run owns this file (a dependency source always counts); otherwise the editor offers nothing language-related.</summary>
    private bool ServesLanguage => LanguageSourceServer.Length > 0 || LanguageSupport.Serves(path);

    private void WireLanguage()
    {
        var results = Results;
        results.Anchor = Editor;
        results.Rerun += operation => _ = RunLanguageAsync(operation, wholeWorkspace: operation == "workspaceSymbols" && results.WholeWorkspace);
        results.Closed += (_, _) => languageRequest?.Cancel();
        languageTimer.Tick += async (_, _) => await InspectLanguageAsync();
        AttachedToVisualTree += (_, _) => { languageTimer.Start(); _ = InspectLanguageAsync(); };
        DetachedFromVisualTree += (_, _) => { SetLanguageAvailable(false); languageTimer.Stop(); languageRequest?.Cancel(); results.IsOpen = false; };
        Editor.TextChanged += (_, _) =>
        {
            languageVersion++; languageRequest?.Cancel();
            Editor.SetDiagnostics([], Ui.Danger.Color, Ui.Warning.Color, Ui.Accent.Color);
            results.Status.Text = "Analysis pending…";
        };
        Editor.ContextMenu = new ContextMenu { Placement = PlacementMode.Pointer };
        AddLanguageMenu(Editor.ContextMenu);
        LanguageKeys.Attach(Editor, LanguageOperations, () => ServesLanguage, RunLanguageOperation);
        Editor.CommandClicked += (_, _) => { if (ServesLanguage) RunLanguageOperation("definition"); };
        // Hover asks only a server that is already running for this file; it never starts one.
        Editor.HoverContent = async (point, token) =>
        {
            if (disposed || !LanguageAvailable || LanguageSourceServer.Length > 0 || Editor.Text.Length > 1_048_576) return null;
            var request = BufferRequest("hover", point.Line, point.Column);
            return await Task.Run(async () => LanguageResultsPopup.Hover(await host.LanguageAsync(request, token), path, token), token);
        };
        frame.ThemeApplied += () => { results.Recolor(); _ = InspectLanguageAsync(); };
    }

    /// <summary>The navigation actions, which diffs offer too.</summary>
    internal static readonly (string Label, string Operation, string ActionId)[] NavigationOperations =
    [
        ("Go to Declaration", "definition", KeymapActions.GoToDeclaration),
        ("Go to Type Declaration", "typeDefinition", KeymapActions.GoToTypeDeclaration), ("Go to Implementation", "implementation", KeymapActions.GoToImplementation),
        ("Find Usages", "references", KeymapActions.FindUsages)
    ];

    private static readonly (string Label, string Operation, string ActionId)[] ServerOperations =
    [
        ("Document Symbols", "symbols", KeymapActions.DocumentSymbols), ("Workspace Problems", "diagnostics", KeymapActions.WorkspaceProblems),
        // No keymap action: these three are menu items only, so an empty id never matches a chord.
        ("Language Server Status", "status", ""), ("Start / Retry Language Server", "retry", ""), ("Stop Language Server", "stop", "")
    ];

    /// <summary>The language actions the editor's context menu offers, in its order, each with its keymap action; the macOS menu bar lists the same ones.</summary>
    internal static IEnumerable<(string Label, string Operation, string ActionId)> LanguageOperations => NavigationOperations.Concat(ServerOperations);

    /// <summary>Whether the last language answer for this file named a running server, as the context menu requires; in memory only.</summary>
    internal bool LanguageAvailable { get; private set; }

    /// <summary>Raised when <see cref="LanguageAvailable"/> changes.</summary>
    internal event Action? LanguageAvailabilityChanged;

    private void SetLanguageAvailable(bool available)
    {
        if (available == LanguageAvailable) return;
        LanguageAvailable = available;
        LanguageAvailabilityChanged?.Invoke();
    }

    private static bool Running(LanguageResult result) => LanguageResultsPopup.Running(result);

    /// <summary>Runs one of <see cref="LanguageOperations"/> as its context-menu item does.</summary>
    internal void RunLanguageOperation(string operation)
    {
        _ = RunLanguageAsync(operation, wholeWorkspace: operation == "diagnostics");
    }

    internal void AddLanguageMenu(ContextMenu menu) =>
        // The menu opens only once the status lookup has added or removed its language items.
        MenuFill.FillBeforeOpening(menu, Editor,
            async token => !ServesLanguage ? new LanguageResult("unavailable", "") : await host.LanguageAsync(new(workspace, LanguageSourceServer.Length > 0 ? "" : path, "status", Server: LanguageSourceServer), token),
            result =>
            {
                RemoveLanguageItems(menu);
                if (disposed) return;
                SetLanguageAvailable(Running(result));
                if (!Running(result)) return;
                menu.Items.Add(new Separator { Tag = "lsp" });
                foreach (var (label, operation, actionId) in LanguageOperations) menu.Items.Add(LanguageKeys.Item(label, operation, actionId, RunLanguageOperation));
            },
            _ => RemoveLanguageItems(menu));

    private static void RemoveLanguageItems(ContextMenu menu) => LanguageKeys.Remove(menu);

    private async Task InspectLanguageAsync()
    {
        if (disposed || languageBusy || languageRequest is not null || !IsEffectivelyVisible || Results.IsOpen) return;
        if (!ServesLanguage)
        {
            // No server owns this file here: the editor shows its plain colors and asks the host nothing.
            SetLanguageAvailable(false);
            if (firstColorsPending) await RevealCodeColorsAsync();
            return;
        }
        languageBusy = true;
        try
        {
            if (firstColorsPending && LanguageSourceServer.Length == 0 && Editor.Text.Length <= 1_048_576)
            {
                using var initial = new CancellationTokenSource();
                languageRequest = initial;
                try
                {
                    var mode = await Task.Run(async () => await host.LanguageAsync(new(workspace, path, "status"), initial.Token), initial.Token);
                    if (disposed || initial.IsCancellationRequested) return;
                    await RevealCodeColorsAsync(mode.SemanticColoring || mode.State is "installing" or "initializing");
                    if (initial.IsCancellationRequested) return;
                }
                finally { if (ReferenceEquals(languageRequest, initial)) languageRequest = null; }
            }
            if (!disposed) await RunLanguageAsync("inspect");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!disposed) { report(error); await RevealCodeColorsAsync(); } }
        finally { languageBusy = false; }
    }

    private async Task RunLanguageAsync(string operation, bool wholeWorkspace = false)
    {
        if (disposed) return;
        languageRequest?.Cancel();
        var results = Results;
        if (operation != "inspect" && firstColorsPending) await RevealCodeColorsAsync(semantic: true);
        var text = Editor.Text;
        if (!wholeWorkspace && text.Length > 1_048_576)
        {
            results.Status.Text = "Language analysis is limited to 1 Mi characters per document.";
            await RevealCodeColorsAsync();
            return;
        }
        if (LanguageSourceServer.Length > 0 && operation == "inspect")
        {
            results.Status.Text = "Read-only dependency source";
            await RevealCodeColorsAsync();
            return;
        }
        var cancellation = new CancellationTokenSource(); languageRequest = cancellation;
        var token = cancellation.Token;
        var version = languageVersion;
        var selection = Editor.Selection;
        var request = BufferRequest(operation, selection.StartLine - 1, selection.StartColumn - 1, wholeWorkspace) with
        {
            Query = operation == "workspaceSymbols" ? results.Query : "",
            Scope = operation is "references" or "implementation" or "workspaceSymbols" ? results.Scope : ""
        };
        try
        {
            if (operation != "inspect")
            {
                var answer = await results.RunAsync(host, operation, request, path, text, () => !disposed && version == languageVersion,
                    result => { if (!disposed) SetLanguageAvailable(Running(result)); }, token);
                if (answer is null || answer.State is "ready" or "installing" or "initializing" || disposed || token.IsCancellationRequested) return;
                await frame.ApplySemanticTokensAsync(text, []);
                if (disposed || token.IsCancellationRequested || version != languageVersion) return;
                Editor.SetDiagnostics([], Ui.Danger.Color, Ui.Warning.Color, Ui.Accent.Color);
                return;
            }
            var result = await host.LanguageAsync(request, token);
            if (disposed || token.IsCancellationRequested) return;
            SetLanguageAvailable(Running(result));
            if (version != languageVersion) return;
            results.Status.Text = result.Server + " · " + result.Detail + $" · {result.Diagnostics.Count} problems ({result.Freshness})";
            ToolTip.SetTip(results.Status, result.Detail + "\nCoverage: " + result.Coverage);
            if (result.State is "installing" or "initializing") await RevealCodeColorsAsync(semantic: true);
            if (result.State != "ready")
            {
                if (result.State is not ("installing" or "initializing"))
                {
                    await RevealCodeColorsAsync();
                    await frame.ApplySemanticTokensAsync(text, []);
                }
                if (disposed || token.IsCancellationRequested || version != languageVersion) return;
                Editor.SetDiagnostics([], Ui.Danger.Color, Ui.Warning.Color, Ui.Accent.Color);
                return;
            }
            var semantic = result.SemanticColoring || result.Tokens.Count > 0;
            frame.DeferSyntaxColors = semantic;
            await RevealCodeColorsAsync(semantic);
            await frame.HighlightingReady;
            await frame.ApplySemanticTokensAsync(text, result.Tokens.Select(item => new SemanticToken(item.Line, item.Column, item.EndColumn - item.Column, item.Kind) { Italic = item.Kind is "enumMember" or "extensionMethod" or "extensionFunction" || item.Modifiers.Split(' ').Any(modifier => modifier is "static" or "extension") && item.Kind is "method" or "function" or "property" or "variable" }).ToArray());
            if (disposed || token.IsCancellationRequested || version != languageVersion) return;
            var underlines = await Task.Run(() => Diagnostics(text, result.Diagnostics), token);
            if (disposed || token.IsCancellationRequested || version != languageVersion) return;
            Editor.SetDiagnostics(underlines, Ui.Danger.Color, Ui.Warning.Color, Ui.Accent.Color);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed && !token.IsCancellationRequested)
            {
                results.Status.IsVisible = true;
                results.Status.Text = error.Message;
                await RevealCodeColorsAsync();
            }
        }
        finally
        {
            if (operation == "inspect" && !token.IsCancellationRequested && firstColorsPending) await RevealCodeColorsAsync();
            if (ReferenceEquals(languageRequest, cancellation)) languageRequest = null;
            cancellation.Dispose();
        }
    }

    /// <summary>
    /// A request at a zero-based position in this buffer, carrying the buffer as the editor's own requests do, so a diff of
    /// the same file asks about the text the server knows.
    /// </summary>
    internal LanguageRequest BufferRequest(string operation, int line, int column, bool wholeWorkspace = false) =>
        new(workspace, wholeWorkspace ? "" : path, operation, line, column,
            wholeWorkspace || LanguageSourceServer.Length > 0 ? null : Editor.Text, languageDocument, languageVersion,
            Dirty: Editor.IsModified, Server: LanguageSourceServer);

    /// <summary>The text this editor's language requests carry for its file.</summary>
    internal string LanguageText => Editor.Text;

    private static ScintillaDiagnostic[] Diagnostics(string text, IReadOnlyList<LanguageItem> items)
    {
        var starts = new List<int> { 0 };
        var bytes = new int[text.Length + 1];
        for (var index = 0; index < text.Length;)
        {
            var count = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
            if (count == 2) bytes[index + 1] = bytes[index];
            bytes[index + count] = bytes[index] + Encoding.UTF8.GetByteCount(text.AsSpan(index, count));
            if (text[index] == '\n') starts.Add(index + 1);
            index += count;
        }
        var result = new List<ScintillaDiagnostic>();
        foreach (var item in items)
        {
            var start = Offset(item.Line, item.Column); var end = Offset(item.EndLine, item.EndColumn);
            if (start >= 0 && end >= start)
            {
                var severity = int.TryParse(item.Kind, out var value) ? value : 1;
                var label = severity switch { 2 => "Warning", 3 => "Information", 4 => "Hint", _ => "Error" };
                var source = item.Source.Length > 0 ? " · " + item.Source : "";
                result.Add(new(bytes[start], bytes[end] - bytes[start], severity, label + source + "\n" + item.Text));
            }
        }
        return result.ToArray();
        int Offset(int line, int column)
        {
            if (line < 0 || column < 0 || line >= starts.Count) return -1;
            var end = line + 1 < starts.Count ? starts[line + 1] - 1 : text.Length;
            return column <= end - starts[line] ? starts[line] + column : -1;
        }
    }

    private void StopLanguage()
    {
        languageTimer.Stop(); languageRequest?.Cancel(); Results.IsOpen = false;
        if (LanguageSourceServer.Length > 0) return;
        // A rename changes the path right after this, and the old document is the one to close.
        var closing = path;
        _ = Task.Run(async () =>
        {
            try { await host.LanguageAsync(new(workspace, closing, "close", DocumentId: languageDocument)); }
            catch (Exception) { }
        });
    }
}