using System.Text;

using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Scintilla;

namespace Tereditor.UI.Editor;

/// <summary>One row of the language results list, which the popup's compiled item template binds to.</summary>
internal sealed record LanguagePreviewRow(LanguageItem Item, string Location, string Description, string Code, byte[] Styles,
    int MatchStart, int MatchLength, bool StartsFile = false, int FileCount = 0)
{
    public bool HasDescription => Description.Length > 0;
    public string FileName => Path.GetFileName(Item.Path);
    public string Directory => Path.GetDirectoryName(Item.Path) ?? "";
    public int LineNumber => Item.Line + 1;
    public override string ToString() => $"{Location} {Description} {Code}";
}

/// <summary>
/// The language results chooser anchored to a code editor: declarations, implementations, usages, symbols, problems and
/// server status. The file editor and the diff view share it, so both read the same answers the same way. Declarations and usages
/// follow the public patterns of IntelliJ's GotoTargetHandler and ShowUsagesAction: an independent implementation, no JetBrains assets.
/// </summary>
internal sealed partial class LanguageResultsPopup : Popup
{
    private IReadOnlyList<LanguagePreviewRow> rows = [];
    private string scopedOperation = "";
    private bool updatingQuery;
    private readonly TextBlock heading, status, empty, selection, keys;
    private readonly ComboBox scope;
    private readonly TextBox query;
    private readonly ListBox list;
    private readonly Border results, footer;

    /// <summary>The editor the popup opens at and returns focus to.</summary>
    internal ScintillaEditor? Anchor { get; set; }

    /// <summary>Opens a chosen result; the owner decides how a target opens.</summary>
    internal Func<LanguageItem, Task>? Navigate { get; set; }

    /// <summary>Raised with an operation when the reader changes the scope, or presses Enter in a workspace symbol query, so the owner searches again.</summary>
    internal event Action<string>? Rerun;

    /// <summary>The scope the reader chose for usages, implementations and workspace symbols, as the host names it.</summary>
    internal string Scope => scope.SelectedIndex switch { 0 => "file", 2 => "dependencies", _ => "workspace" };

    /// <summary>Whether a workspace symbol search covers the whole workspace rather than this file.</summary>
    internal bool WholeWorkspace => scope.SelectedIndex != 0;

    /// <summary>The workspace symbol query the reader typed.</summary>
    internal string Query => query.Text ?? "";

    /// <summary>The status line, which the editor also uses for its own analysis state.</summary>
    internal TextBlock Status => status;

    public LanguageResultsPopup()
    {
        AvaloniaXamlLoader.Load(this);
        heading = this.FindControl<TextBlock>("LanguageHeading")!;
        status = this.FindControl<TextBlock>("LanguageStatus")!;
        empty = this.FindControl<TextBlock>("LanguageEmpty")!;
        selection = this.FindControl<TextBlock>("LanguageSelection")!;
        keys = this.FindControl<TextBlock>("LanguageKeys")!;
        scope = this.FindControl<ComboBox>("LanguageScope")!;
        query = this.FindControl<TextBox>("LanguageQuery")!;
        list = this.FindControl<ListBox>("LanguageItems")!;
        results = this.FindControl<Border>("LanguageResults")!;
        footer = this.FindControl<Border>("LanguageSelectionFooter")!;
        scope.SelectionChanged += (_, _) =>
        {
            if (IsOpen && scopedOperation.Length > 0) Rerun?.Invoke(scopedOperation);
        };
        this.FindControl<ContentControl>("LanguageHide")!.Content = Ui.IconButton("close", "Close", Dismiss);
        query.TextChanged += (_, _) =>
        {
            if (!updatingQuery && scopedOperation != "workspaceSymbols") Filter();
        };
        query.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (scopedOperation == "workspaceSymbols") Rerun?.Invoke("workspaceSymbols");
                else await NavigateSelectedAsync();
            }
            else if (e.Key == Key.Down)
            {
                e.Handled = true;
                list.Focus();
            }
        };
        results.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Dismiss(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        list.SelectionChanged += (_, _) => selection.Text = list.SelectedItem is LanguagePreviewRow row ? row.Location : "";
        list.DoubleTapped += async (_, _) => await NavigateSelectedAsync();
        list.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await NavigateSelectedAsync(); }
        };
        list.TextInput += (_, e) =>
        {
            if (scopedOperation == "workspaceSymbols" || string.IsNullOrEmpty(e.Text)) return;
            query.IsVisible = true;
            query.Text += e.Text; query.CaretIndex = query.Text.Length; query.Focus(); e.Handled = true;
        };
        results.BorderBrush = Ui.ControlBorder;
        status.Foreground = Ui.Muted;
    }

    /// <summary>Recolors the visible previews after a theme change.</summary>
    internal void Recolor()
    {
        foreach (var preview in list.GetVisualDescendants().OfType<TextBlock>().Where(control => control.Name == "LanguagePreview")) ColorPreview(preview);
    }

    /// <summary>Whether an operation answers in this chooser, rather than only by moving to a single target.</summary>
    internal static bool Chooses(string operation) => operation is not ("inspect" or "definition" or "typeDefinition" or "implementation");

    /// <summary>A hover answer as plain text: Markdown code fences go, their code stays. Null when there is nothing to show.</summary>
    internal static string? HoverText(LanguageResult result)
    {
        if (result.State != "ready") return null;
        var text = string.Join("\n\n", result.Locations.Select(item => item.Text).Where(text => !string.IsNullOrWhiteSpace(text)));
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(line => !line.TrimStart().StartsWith("```", StringComparison.Ordinal));
        var plain = string.Join("\n", lines).Trim();
        if (plain.Length > 4000) plain = plain[..4000] + "…";
        return plain.Length == 0 ? null : plain;
    }

    internal static bool Running(LanguageResult result) => result.Server.Length > 0 && result.State is "ready" or "initializing";

    /// <summary>
    /// Runs one non-inspect operation as the editor does: it waits while the server installs or starts, then lists the
    /// answers, or moves to the only target. <paramref name="current"/> says whether the answer still belongs to the text
    /// the request was made from; <paramref name="answered"/> sees every answer first. Returns the last answer, or null.
    /// </summary>
    internal async Task<LanguageResult?> RunAsync(IProjectServices host, string operation, LanguageRequest request, string path, string? localText,
        Func<bool> current, Action<LanguageResult> answered, CancellationToken token)
    {
        try
        {
            if (Chooses(operation))
            {
                scopedOperation = operation is "references" or "workspaceSymbols" ? operation : "";
                scope.IsVisible = scopedOperation.Length > 0;
                rows = []; Filter();
                heading.Text = Title(operation);
                status.IsVisible = true;
                status.Text = "Searching…";
                empty.Text = "Searching…";
                Show();
            }
            // The editor's own thread runs the host's first synchronous steps; the pool does instead.
            var result = await Task.Run(async () => await host.LanguageAsync(request, token), token);
            while (result.State is "installing" or "initializing")
            {
                if (token.IsCancellationRequested) return null;
                status.Text = result.Detail;
                await Task.Delay(500, token);
                var next = request with { Operation = operation == "retry" ? "status" : operation };
                result = await Task.Run(async () => await host.LanguageAsync(next, token), token);
            }
            if (token.IsCancellationRequested) return null;
            answered(result);
            if (!current()) return null;
            status.Text = result.Server + " · " + result.Detail + (operation == "diagnostics" ? $" · {result.Diagnostics.Count} problems ({result.Freshness})" : "");
            ToolTip.SetTip(status, result.Detail + "\nCoverage: " + result.Coverage);
            if (Chooses(operation) || result.Locations.Count != 1)
                await ListAsync(host, operation, result, path, localText, current, token);
            else if (Navigate is { } navigate) await navigate(result.Locations[0]);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return null;
            status.IsVisible = true;
            status.Text = error.Message;
            Show();
            return null;
        }
    }

    /// <summary>Opens the chooser with only a status line, such as why a request was not sent.</summary>
    internal void ShowMessage(string message, string title = "Language Server")
    {
        scopedOperation = "";
        scope.IsVisible = false;
        rows = []; Filter();
        empty.IsVisible = false;
        heading.Text = title;
        status.IsVisible = true;
        status.Text = message;
        Show();
    }

    private async Task ListAsync(IProjectServices host, string operation, LanguageResult result, string path, string? localText, Func<bool> current, CancellationToken token)
    {
        var found = operation == "diagnostics" ? result.Diagnostics : result.Locations;
        var items = found.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Line).ThenBy(item => item.Column).Take(200).ToArray();
        var labels = await Task.Run(async () =>
        {
            var files = new Dictionary<string, string[]>();
            var labels = new List<LanguagePreviewRow>();
            var highlighter = new TextMateHighlighter();
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (!files.TryGetValue(item.Path, out var lines))
                {
                    try { lines = (item.Path == path && localText is not null ? localText : (await host.ReadFileAsync(item.Path, token)).Text).Split('\n'); }
                    catch (OperationCanceledException) { throw; }
                    catch { lines = []; }
                    files[item.Path] = lines;
                }
                var sourceLine = item.Line >= 0 && item.Line < lines.Length ? lines[item.Line].TrimEnd('\r') : "";
                var indent = sourceLine.Length - sourceLine.TrimStart().Length;
                var preview = sourceLine.Trim();
                if (preview.Length > 200) preview = preview[..(char.IsHighSurrogate(preview[199]) ? 199 : 200)] + "…";
                labels.Add(new(item, $"{item.Path}:{item.Line + 1}:{item.Column + 1}",
                    operation == "diagnostics" || preview.Length == 0 ? item.Text : "", preview,
                    highlighter.Highlight(preview, item.Path, null, token), Math.Max(0, item.Column - indent),
                    item.EndLine == item.Line ? Math.Max(0, item.EndColumn - item.Column) : 0));
            }
            return labels.ToArray();
        }, token);
        if (token.IsCancellationRequested || !current()) return;
        rows = labels;
        scopedOperation = operation is "references" or "implementation" or "workspaceSymbols" ? operation : "";
        scope.IsVisible = scopedOperation.Length > 0;
        updatingQuery = true;
        if (operation != "workspaceSymbols") query.Text = "";
        query.PlaceholderText = operation == "workspaceSymbols" ? "Search workspace symbols, then press Enter" : "Type to filter results";
        updatingQuery = false;
        Filter();
        var total = operation == "diagnostics" ? found.Count : Math.Max(found.Count, result.Total);
        heading.Text = total == 0 && result.State == "ready" ? operation switch
        {
            "definition" => "No declaration found",
            "typeDefinition" => "No type declaration found",
            "implementation" => "No implementation found",
            "references" => "No usages found",
            "diagnostics" => "No problems reported",
            "symbols" or "workspaceSymbols" => "No symbols found",
            _ => Title(operation)
        } : Title(operation) + $" · {total}" + (total > items.Length ? $" (showing {items.Length})" : "");
        status.IsVisible = total > 0 || result.State != "ready" || result.Freshness != "current" || operation is "status" or "retry" or "stop";
        ToolTip.SetTip(heading, result.Coverage);
        Show();
        query.IsVisible = scopedOperation == "workspaceSymbols" || rows.Count > 6;
    }

    private void PreviewLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is TextBlock preview) ColorPreview(preview);
    }

    private void PreviewDataChanged(object? sender, EventArgs e)
    {
        if (sender is TextBlock preview) ColorPreview(preview);
    }

    private static void ColorPreview(TextBlock preview)
    {
        if (preview.DataContext is not LanguagePreviewRow row) return;
        preview.Inlines!.Clear();
        var bytes = Encoding.UTF8.GetBytes(row.Code);
        for (var start = 0; start < bytes.Length;)
        {
            var role = start < row.Styles.Length ? row.Styles[start] : 0;
            var matchStart = Encoding.UTF8.GetByteCount(row.Code.AsSpan(0, Math.Min(row.Code.Length, row.MatchStart)));
            var matchEnd = Encoding.UTF8.GetByteCount(row.Code.AsSpan(0, Math.Min(row.Code.Length, row.MatchStart + row.MatchLength)));
            var matched = start >= matchStart && start < matchEnd;
            var end = start + 1;
            while (end < bytes.Length && end < row.Styles.Length && row.Styles[end] == role && (end >= matchStart && end < matchEnd) == matched) end++;
            var roleName = TextMateHighlighter.ThemeKey(Math.Min(role, TextMateHighlighter.Roles.Length - 1));
            preview.Inlines.Add(new Run(Encoding.UTF8.GetString(bytes, start, end - start)) { Foreground = Ui.SyntaxBrush(roleName), FontWeight = matched ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal });
            start = end;
        }
    }

    private void Show()
    {
        if (Anchor is { } editor)
        {
            PlacementTarget = editor;
            PlacementRect = editor.CaretBounds;
        }
        var top = Anchor is null ? null : TopLevel.GetTopLevel(Anchor);
        results.Width = Math.Min(rows.Count == 0 ? 360 : 620, Math.Max(240, top?.ClientSize.Width - 32 ?? 620));
        results.MaxHeight = Math.Min(360, Math.Max(120, top?.ClientSize.Height - 32 ?? 360));
        IsOpen = true;
        if (list.ItemCount > 0) list.SelectedIndex = 0;
        list.Focus();
    }

    private static string Title(string operation) => operation switch
    {
        "references" => "Usages",
        "definition" => "Choose Declaration",
        "typeDefinition" => "Choose Type Declaration",
        "implementation" => "Choose Implementation",
        "diagnostics" => "Problems",
        "symbols" => "File Structure",
        "workspaceSymbols" => "Workspace Symbols",
        _ => "Language Server"
    };

    /// <summary>Closes the chooser and returns focus to its editor.</summary>
    internal void Dismiss()
    {
        IsOpen = false;
        Anchor?.Focus();
    }

    private async Task NavigateSelectedAsync()
    {
        if (list.SelectedItem is not LanguagePreviewRow row || Navigate is not { } navigate) return;
        Dismiss();
        await navigate(row.Item);
    }

    private void Filter()
    {
        var selected = (list.SelectedItem as LanguagePreviewRow)?.Item;
        var text = scopedOperation == "workspaceSymbols" ? "" : query.Text ?? "";
        var matching = rows.Where(row => row.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        var counts = matching.GroupBy(row => row.Item.Path, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        string? previous = null;
        var grouped = matching.Select(row =>
        {
            var first = row.Item.Path != previous; previous = row.Item.Path;
            return row with { StartsFile = first, FileCount = counts[row.Item.Path] };
        }).ToArray();
        list.ItemsSource = grouped;
        list.SelectedIndex = Array.FindIndex(grouped, row => row.Item == selected);
        if (list.SelectedIndex < 0 && grouped.Length > 0) list.SelectedIndex = 0;
        list.IsVisible = grouped.Length > 0;
        footer.IsVisible = grouped.Length > 0;
        keys.IsVisible = grouped.Length > 0;
        empty.IsVisible = grouped.Length == 0 && rows.Count > 0;
        empty.Text = rows.Count == 0 ? "No results in this scope" : "No matching results";
    }
}