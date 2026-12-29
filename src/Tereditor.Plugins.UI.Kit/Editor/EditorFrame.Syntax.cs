using System.Text;

using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Scintilla;

namespace Tereditor.Plugins.UI.Kit.Editor;

public sealed partial class EditorFrame
{
    private string? syntaxPath;
    private IReadOnlyList<SyntaxLine>? syntaxLines;
    private IReadOnlyList<int>? syntaxLineStyles;
    private readonly SemaphoreSlim syntaxGate = new(1);
    private TextMateHighlighter? highlighter;
    private CancellationTokenSource? syntaxCancellation;
    private byte[]? syntaxStyles;
    private bool syntaxAttached, syntaxDisposed;
    private int syntaxVersion;
    private string? highlightedText;
    private readonly TaskCompletionSource firstHighlight = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes after the first syntax pass or its reported failure, before revealing the editor.</summary>
    public Task HighlightingReady => firstHighlight.Task;

    private bool deferSyntaxColors;
    private string? languageOverride;

    /// <summary>The grammar scope the user picked for this file, or null to detect one; it beats every automatic rule.</summary>
    public string? LanguageOverride
    {
        get => languageOverride;
        set
        {
            var next = string.IsNullOrEmpty(value) ? null : value;
            if (next == languageOverride) return;
            languageOverride = next; GrammarChanged();
        }
    }

    /// <summary>The grammar scope the last pass used (null for plain text); set on the UI thread before <see cref="LanguageDetected"/>.</summary>
    public string? DetectedLanguage { get; private set; }

    /// <summary>Raised on the UI thread when a pass finishes with a different grammar scope than the one before.</summary>
    public event EventHandler? LanguageDetected;

    /// <summary>Holds lexical style application until semantic tokens arrive, preserving existing native styles while results are pending.</summary>
    public bool DeferSyntaxColors
    {
        get => deferSyntaxColors;
        set { deferSyntaxColors = value; ApplySyntaxTheme(); }
    }

    private void RevealHighlighting()
    {
        this.FindControl<Avalonia.Controls.ContentControl>("EditorBody")!.Opacity = 1;
        firstHighlight.TrySetResult();
    }

    /// <summary>The longest pass the background colorer runs before it shows what it has and starts the next one.</summary>
    internal static TimeSpan PassBudget { get; set; } = TimeSpan.FromMilliseconds(250);

    private bool syntaxPartial, syntaxColoredOnce;

    /// <summary>Whether the text is too large to color, judged from its byte size first so a huge file is not copied to find out.</summary>
    private bool TooLargeToColor() =>
        Editor.ByteLength / 3 > TextMateHighlighter.MaximumCharacters
        || (Editor.ByteLength > TextMateHighlighter.MaximumCharacters && Editor.Text.Length > TextMateHighlighter.MaximumCharacters);

    // Style numbers from 40 up are free for text styles, and the default lines take one set of roles of their own.
    private static readonly int MaximumHighlightedLineStyles = (256 - 40) / TextMateHighlighter.Roles.Length - 1;

    /// <summary>Enables background TextMate highlighting, optionally projecting diff rows and their whole-line styles.</summary>
    public void Highlight(string path, IReadOnlyList<SyntaxLine>? lines = null, IReadOnlyList<int>? lineStyles = null)
    {
        if (lineStyles is not null && lineStyles.Any(style => style < -1 || style >= Editor.LineStyles.Count))
            throw new ArgumentException("Line style index is outside the editor palette.", nameof(lineStyles));
        // Every line style repeats the syntax roles in the editor's palette, which has a fixed size.
        if (lineStyles is not null) ArgumentOutOfRangeException.ThrowIfGreaterThan(Editor.LineStyles.Count, MaximumHighlightedLineStyles);
        if (lines is not null && lines.Any(line => line.PrefixLength < 0))
            throw new ArgumentException("Source prefix length cannot be negative.", nameof(lines));
        // A large text shows at once and takes its colors as they come; a small one waits for them to avoid a flash of plain text.
        if (!deferSyntaxColors && !firstHighlight.Task.IsCompleted && Editor.ByteLength <= TextMateHighlighter.HiddenUntilColoredCharacters)
            this.FindControl<Avalonia.Controls.ContentControl>("EditorBody")!.Opacity = 0;
        else if (Editor.ByteLength > TextMateHighlighter.HiddenUntilColoredCharacters) firstHighlight.TrySetResult();
        syntaxPath = path;
        syntaxLines = lines?.ToArray();
        syntaxLineStyles = lineStyles?.ToArray();
        syntaxStyles = null; syntaxPartial = false; syntaxColoredOnce = false;
        semanticStyles = null;
        RequestSyntax();
    }

    private void SyntaxChanged(object? sender, EventArgs e) { syntaxStyles = null; RequestSyntax(); }
    private void GrammarChanged() { syntaxStyles = null; RequestSyntax(); }

#pragma warning disable TDT001 // An editor change starts highlighting; nothing awaits it, so a failure reaches the UI error guard.
    private async void RequestSyntax()
#pragma warning restore TDT001
    {
        syntaxCancellation?.Cancel();
        if (!syntaxAttached || syntaxDisposed || syntaxPath is null) return;
        var cancellation = new CancellationTokenSource();
        syntaxCancellation = cancellation;
        var token = cancellation.Token;
        var version = ++syntaxVersion;
        if (TooLargeToColor())
        {
            if (syntaxLineStyles is null) Editor.ClearTextStyles();
            else Editor.StyleLines(syntaxLineStyles);
            RevealHighlighting();
            syntaxCancellation = null;
            cancellation.Dispose();
            return;
        }
        var text = Editor.Text;
        if (syntaxStyles is not null && highlightedText == text && !syntaxPartial)
        {
            ApplySyntaxTheme(); RevealHighlighting();
            syntaxCancellation = null; cancellation.Dispose();
            return;
        }
        var path = syntaxPath;
        var lines = syntaxLines;
        var lineStyles = syntaxLineStyles;
        var forced = languageOverride;
        string? detected = null;
        var complete = true;
        // Once a whole pass has landed, later passes run to the end: a cut would blank colors the file already has.
        var coloredOnce = syntaxColoredOnce;
        try
        {
            var styles = await Task.Run(async () =>
            {
                // Typing is debounced; a mounted editor's first pass starts at once so scrolled-in code is not held back.
                if (firstHighlight.Task.IsCompleted) await Task.Delay(60, token).ConfigureAwait(false);
                await syntaxGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    highlighter ??= new TextMateHighlighter();
                    var result = highlighter.Highlight(text, path, lines, token, forced, sniff: lines is null && lineStyles is null, budget: lines is null && lineStyles is null && !coloredOnce ? PassBudget : null);
                    detected = highlighter.Detected;
                    complete = highlighter.Complete;
                    if (lineStyles is not null)
                    {
                        var row = 0;
                        var offset = 0;
                        var byteOffset = 0;
                        for (var index = 0; index < text.Length; index++)
                        {
                            if (text[index] is not ('\r' or '\n')) continue;
                            var end = index + (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1);
                            var bytes = Encoding.UTF8.GetByteCount(text.AsSpan(offset, end - offset));
                            AddLineStyle(result, row++, byteOffset, bytes, lineStyles);
                            byteOffset += bytes;
                            offset = end;
                            index = end - 1;
                        }
                        AddLineStyle(result, row, byteOffset, Encoding.UTF8.GetByteCount(text.AsSpan(offset)), lineStyles);
                    }
                    return result;
                }
                finally { syntaxGate.Release(); }
            }, token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || !syntaxAttached || version != syntaxVersion) return;
                syntaxStyles = styles; highlightedText = text; syntaxPartial = !complete; syntaxColoredOnce |= complete;
                if (DetectedLanguage != detected) { DetectedLanguage = detected; LanguageDetected?.Invoke(this, EventArgs.Empty); }
                ApplySyntaxTheme(); RevealHighlighting();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested && syntaxAttached && version == syntaxVersion)
                {
                    syntaxPartial = false;
                    Editor.ClearTextStyles(); RevealHighlighting();
                    Editor.ReportOperationFailure(error);
                }
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var current = ReferenceEquals(syntaxCancellation, cancellation);
                if (current) syntaxCancellation = null;
                cancellation.Dispose();
                // A pass that stopped at its budget is followed by the next one, which resumes after the lines it colored.
                if (current && syntaxPartial && syntaxAttached && !syntaxDisposed && version == syntaxVersion) RequestSyntax();
            });
        }
    }

    private static void AddLineStyle(byte[] styles, int row, int offset, int count, IReadOnlyList<int> lineStyles)
    {
        var kind = row < lineStyles.Count ? lineStyles[row] : -1;
        if (kind < 0) return;
        for (var i = offset; i < offset + count; i++) styles[i] += (byte)((kind + 1) * TextMateHighlighter.Roles.Length);
    }

    private void ApplySyntaxTheme()
    {
        // Stale results are dropped without touching the document: its current styles (inserted text inherits its
        // neighbour's) stay painted until the pending pass lands, so colours never blink off while typing.
        if (syntaxStyles is not null && highlightedText != Editor.Text) syntaxStyles = null;
        if (semanticStyles is not null && semanticText != Editor.Text) RebaseSemanticStyles(Editor.Text);
        if (syntaxDisposed || (deferSyntaxColors && semanticStyles is null) || (syntaxStyles is null && semanticStyles is null)) return;
        // Semantic roles wait for the syntax pass: painted first, they would leave the rest of the text plain.
        if (syntaxStyles is null && syntaxPath is not null && !deferSyntaxColors && !TooLargeToColor()) return;
        var palette = new List<ScintillaLineStyle>();
        for (var kind = -1; kind < (syntaxLineStyles is null ? 0 : Editor.LineStyles.Count); kind++)
        {
            var line = kind < 0 ? null : Editor.LineStyles[kind];
            for (var index = 0; index < TextMateHighlighter.Roles.Length; index++)
            {
                var role = TextMateHighlighter.Roles[index];
                var key = TextMateHighlighter.ThemeKey(index);
                var foreground = role == "foreground" && line is not null ? line.Foreground
                    : Ui.Theme.Syntax.GetValueOrDefault(key, Ui.TextBrush.Color);
                var font = Ui.Theme.SyntaxStyles.GetValueOrDefault(key);
                if (role == TextMateHighlighter.BoldItalic) font |= Ui.Theme.SyntaxStyles.GetValueOrDefault("markupItalic");
                palette.Add(new(foreground, line?.Background)
                {
                    Bold = font.HasFlag(SyntaxStyle.Bold),
                    Italic = font.HasFlag(SyntaxStyle.Italic),
                    Underline = font.HasFlag(SyntaxStyle.Underline),
                    Strikethrough = font.HasFlag(SyntaxStyle.Strikethrough),
                });
            }
        }
        if (semanticStyles is not null && syntaxLineStyles is null)
            palette.AddRange(palette.ToArray().Select(style => style with { Italic = true }));
        var styles = syntaxStyles ?? new byte[semanticStyles!.Length];
        if (semanticStyles is { } semantic && semantic.Length == styles.Length && syntaxLineStyles is null)
        {
            styles = (byte[])styles.Clone();
            for (var index = 0; index < styles.Length; index++)
                if (semantic[index] != byte.MaxValue) styles[index] = semantic[index];
        }
        Editor.StyleText(styles, palette);
    }

    private void AttachSyntax()
    {
        syntaxAttached = true;
        Editor.TextChanged += SyntaxChanged;
        CustomHighlighting.Changed += GrammarChanged;
        RequestSyntax();
    }

    private void DetachSyntax()
    {
        if (syntaxDisposed) firstHighlight.TrySetResult();
        syntaxAttached = false;
        syntaxVersion++;
        syntaxCancellation?.Cancel();
        Editor.TextChanged -= SyntaxChanged;
        CustomHighlighting.Changed -= GrammarChanged;
    }
}