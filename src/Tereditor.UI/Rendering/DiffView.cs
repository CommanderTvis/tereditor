using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.Scintilla;
using Tereditor.UI.Resources;

namespace Tereditor.UI.Rendering;

/// <summary>One view of a diff tab. The source diff is drawn by the pane itself and has no <paramref name="Render"/>.</summary>
internal sealed record DiffChoice(string Id, string Label, Func<CancellationToken, Task<Control?>>? Render)
{
    internal static DiffChoice Source { get; } = new(ResourceRegistry.Code, "Source", null);
}

internal sealed partial class DiffView : Grid, IDisposable
{
    private sealed record Hunk(int OldStart, int OldCount, int NewStart, string Header, List<string> Lines);

    private readonly Grid body = new();
    private readonly ToggleButton split = Toggle("DiffSplit", "layout", "Side-by-side diff");
    private readonly ToggleButton whitespace = Toggle("DiffWhitespace", "collapseVertical", "Hide whitespace changes");
    private readonly StackPanel segments = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Dictionary<string, ToggleButton> toggles = [];
    private readonly Button copy;
    private readonly ToggleButton outline = Ui.Segment("DiffOutline", "Outline").Standalone();
    private readonly double wrapWidth;
    private readonly Action<string>? selectedChanged;
    private IReadOnlyList<DiffChoice> choices;
    private DiffChoice current;
    private bool pending;
    private readonly Func<RevertTarget, Task>? revert;
    private readonly Button? revertFile;
    private bool reverting;
    private bool canRevert;
    private CancellationTokenSource? merge;
    private Control? merged;
    private readonly List<EditorFrame> frames = [];
    private bool disposed;
    private bool layoutPinned;
    // An added or deleted file: drawn inline unless the reader chose otherwise, since one half would be empty.
    private bool singleSided;
    private string text;

    /// <summary>Estimated bytes of the diff text itself; its editors are counted on their own.</summary>
    internal long RetainedTextBytes => text.Length * 2L;
    private readonly DiffTriage? triage;
    private bool naturalHeight;
    private readonly bool embedded;
    private readonly Grid header;
    private bool softWrap;
    private double? textSize;
    private IReadOnlyDictionary<RevertTarget, string> contentKeys = new Dictionary<RevertTarget, string>();
    private readonly string syntaxPath;
    internal event Action<string, EditorSelection?>? SelectionChanged;
    internal event Action? ViewChanged;
    internal bool HasSourcePresentation => !pending && !IsRendered && ScintillaEditor.IsSupported;
    internal string OriginalPath => OriginalFilePath(text, syntaxPath);

    internal static string OriginalFilePath(string diff, string fallback)
    {
        var header = diff.Split('\n').FirstOrDefault(line => line.StartsWith("--- ", StringComparison.Ordinal));
        if (header is null) return fallback;
        var path = header[4..].TrimEnd('\r');
        if (path.StartsWith('"') && path.EndsWith('"'))
        {
            // Git quotes UTF-8 bytes as octal escapes, unlike JSON's Unicode escapes.
            var bytes = new List<byte>();
            var plain = new StringBuilder();
            void Flush() { bytes.AddRange(Encoding.UTF8.GetBytes(plain.ToString())); plain.Clear(); }
            for (var index = 1; index < path.Length - 1; index++)
            {
                if (path[index] != '\\') { plain.Append(path[index]); continue; }
                Flush();
                if (++index >= path.Length - 1) return fallback;
                var character = path[index];
                if (character is >= '0' and <= '7' && index + 2 < path.Length - 1 &&
                    path[index + 1] is >= '0' and <= '7' && path[index + 2] is >= '0' and <= '7')
                {
                    bytes.Add((byte)((character - '0') * 64 + (path[index + 1] - '0') * 8 + path[index + 2] - '0'));
                    index += 2;
                }
                else bytes.Add((byte)(character switch { 'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n', 'v' => '\v', 'f' => '\f', 'r' => '\r', _ => character }));
            }
            Flush();
            path = Encoding.UTF8.GetString(bytes.ToArray());
        }
        return path.StartsWith("a/", StringComparison.Ordinal) ? path[2..] : fallback;
    }

    // Each half of a side-by-side diff needs room for typical source lines. Lines are written to about 80 columns, so
    // below 60 visible columns most lines are cut off and the view shows the diff inline. It returns to side by side
    // only at 72 columns, so a pane that hovers near the edge does not flip on every pixel of a drag.
    internal const int InlineBelowColumns = 60, SplitAgainColumns = 72;
    // What a half spends besides code, in pixels: the editor's left and right margins and its scrollbar.
    private const double SideMargins = 28;
    private bool narrowInline;
    private double sizedWidth;
    private int gutterDigits = 3;
    private (double Size, FontFamily Family, double Advance)? advance;
    private IReadOnlyList<Border>? reusable;
    private bool relaying;
    private (int? Old, int? New)? pendingAnchor;
    private readonly Dictionary<EditorFrame, IReadOnlyList<(int? Old, int? New)>> rowNumbers = [];

    /// <summary>Whether Split is chosen but the pane is too narrow, so the diff is drawn inline.</summary>
    internal bool InlineForWidth => narrowInline && split.IsChecked == true && !singleSided && !IsRendered;

    /// <summary>Raised on the UI thread when <see cref="InlineForWidth"/> changes.</summary>
    internal event Action? WidthLayoutChanged;

    /// <summary>The code columns each half would show at this pane width: the half (the pane without the lane of the block actions), less margins, the line-number gutter and its padding.</summary>
    internal double VisibleSplitColumns(double paneWidth)
    {
        var size = textSize ?? Tereditor.Scintilla.ScintillaEditor.TextSize;
        if (advance is not { } cached || cached.Size != size || !ReferenceEquals(cached.Family, Ui.CodeFont))
            advance = cached = (size, Ui.CodeFont, LineWidths.Code(1) * size / Tereditor.Scintilla.ScintillaEditor.DefaultTextSize);
        return ((paneWidth - 1 - ActionLane) / 2 - SideMargins) / cached.Advance - (gutterDigits + 2);
    }

    // Changes the narrow state only across the hysteresis band. Returns whether it changed.
    private bool UpdateNarrow()
    {
        if (!ScintillaEditor.IsSupported || embeddedWidthUnknown) return false;
        var columns = VisibleSplitColumns(Bounds.Width);
        var next = narrowInline ? columns < SplitAgainColumns : columns < InlineBelowColumns;
        if (next == narrowInline) return false;
        narrowInline = next;
        return true;
    }

    private bool embeddedWidthUnknown => Bounds.Width <= 0;

    // Draws the same diff in the other layout and keeps the reader's place: each hunk keeps its host (the review's
    // scroll anchor), and a diff that scrolls itself returns to the file line at its top.
    private void Relayout((int? Old, int? New)? anchor = null)
    {
        if (disposed) return;
        pendingAnchor = anchor ?? TopLine();
        reusable = slots.Count > 0 ? slots.Select(slot => slot.Host).ToList() : null;
        relaying = true;
        try { Render(); }
        finally { relaying = false; }
    }

    private (int? Old, int? New)? TopLine()
    {
        if (frames.Count == 0 || naturalHeight || !rowNumbers.TryGetValue(frames[0], out var numbers)) return null;
        for (var row = frames[0].Editor.DocumentPosition.Line; row < numbers.Count; row++)
            if (numbers[row] != (null, null)) return numbers[row];
        return null;
    }

    // Both halves hold the same number of rows, so the row found in one scrolls them all. The editors may not have measured
    // their content yet, which would clamp the scroll to the top, so it waits for them a few turns.
    private void RestoreTopLine((int? Old, int? New) anchor, int attempts = 20) => Dispatcher.UIThread.Post(() =>
    {
        if (disposed || frames.Count == 0) return;
        var row = -1;
        foreach (var frame in frames)
        {
            if (!rowNumbers.TryGetValue(frame, out var numbers)) continue;
            row = numbers.ToList().FindIndex(pair => anchor.Old is { } old && pair.Old == old || anchor.New is { } @new && pair.New == @new);
            if (row >= 0) break;
        }
        if (row < 0) return;
        if (frames.Any(frame => frame.Editor.Bounds.Height <= 0 || frame.Editor.VerticalScroll.Maximum <= 0) && attempts > 0) { RestoreTopLine(anchor, attempts - 1); return; }
        foreach (var frame in frames) frame.Editor.ScrollToDocumentPosition(row, 0);
    }, DispatcherPriority.Background);

    private void ShowWidthHint()
    {
        var hint = InlineForWidth;
        split.Opacity = hint ? .55 : 1;
        var tip = hint ? "Too narrow for side by side" : "Side-by-side diff";
        ToolTip.SetTip(split, tip);
        AutomationProperties.SetName(split, tip);
    }

    /// <summary>Whether a unified diff says Git saw bytes it will not show as lines.</summary>
    internal static bool IsBinaryDiff(string diff) => diff.Contains("Binary files ", StringComparison.Ordinal) && !diff.Contains("\n@@", StringComparison.Ordinal);

    /// <summary>Whether a unified diff is about a submodule's commit, or a folder that is a repository of its own.</summary>
    internal static bool IsSubmoduleDiff(string diff) => diff.Contains(" file mode 160000\n", StringComparison.Ordinal) ||
        diff.Contains("\n-Subproject commit ", StringComparison.Ordinal) || diff.Contains("\n+Subproject commit ", StringComparison.Ordinal);

    /// <summary>
    /// A diff tab's pane. <paramref name="choices"/> are the resource renderers that match the file, in rank order,
    /// and become the view toggle; source views also offer one side-by-side toggle. A choice that
    /// renders null cannot show this content, and the next one takes over. A <paramref name="pending"/> pane waits
    /// for <see cref="SetChoices"/> before it draws anything.
    /// A diff whose modified side is the worktree passes <paramref name="revert"/>, which never throws: the header
    /// offers Revert file and each change block of a source view its own Revert, while <see cref="CanRevert"/> holds.
    /// </summary>
    internal DiffView(string text, string path, double wrapWidth,
        IReadOnlyList<DiffChoice>? choices = null, string? selected = null, Action<string>? selectedChanged = null, bool pending = false,
        Func<RevertTarget, Task>? revert = null, bool canRevert = true, DiffTriage? triage = null, bool naturalHeight = false, bool embedded = false, Control? pathIcon = null, DiffGuardMemory? guard = null, bool softWrap = false,
        DiffLanguage? language = null)
    {
        this.language = language;
        this.softWrap = softWrap;
        // In Changes review the pane zooms every diff it holds together; a diff tab zooms alone.
        if (!embedded) new TextZoomClaim(size => TextSize = size).Attach(this);
        this.guard = guard ?? new DiffGuardMemory();
        this.triage = triage;
        this.naturalHeight = naturalHeight;
        this.embedded = embedded;
        this.revert = revert;
        this.canRevert = canRevert;
        this.text = text;
        singleSided = IsSingleSided(text);
        syntaxPath = path;
        this.wrapWidth = wrapWidth;
        this.selectedChanged = selectedChanged;
        this.pending = pending;
        this.choices = choices is { Count: > 0 } ? choices : [DiffChoice.Source];
        current = this.choices.FirstOrDefault(choice => choice.Id == selected) ?? this.choices[0];
        Name = "DiffPane";
        RowDefinitions = new RowDefinitions("32,*");
        Control chipContent = Ui.Text(path, Ui.TextBrush, 12);
        if (pathIcon is not null)
        {
            var labelled = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            labelled.Children.Add(pathIcon); labelled.Children.Add(chipContent);
            chipContent = labelled;
        }
        var chip = Ui.Chip(chipContent);
        chip.IsVisible = !embedded;
        chip.Name = "DiffPath";
        chip.HorizontalAlignment = HorizontalAlignment.Left;
        chip.VerticalAlignment = VerticalAlignment.Center;
        copy = new Button
        {
            Name = "DiffCopy",
            Content = Ui.Icon("file", size: 14),
            Width = 28,
            Height = 20,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(copy, "Copy diff");
        ToolTip.SetTip(copy, "Copy diff");
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(this.text);
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        if (revert is not null)
        {
            revertFile = RevertButton("DiffRevertFile", "Revert file", new RevertTarget());
            revertFile.Width = 28;
            controls.Children.Add(revertFile);
        }
        controls.Children.AddRange([outline, split, whitespace, copy, segments]);
        header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 0, 0, 0) };
        Ui.Place(header, chip); Ui.Place(header, controls, 0, 1);
        Ui.Place(this, header);
        Ui.Place(this, body, 1);
        if (this.choices.Any(choice => choice.Render is not null))
        {
            var find = new FindBar(() => IsRendered ? merged : null);
            Ui.Place(this, find, 1);
            find.Attach(this);
        }
        split.IsChecked = !singleSided;
        split.Click += (_, _) => { layoutPinned = true; Render(); };
        // The toggle always shows the reader's choice. When a half would be too narrow the diff is drawn inline, and
        // the toggle only dims and says why. Only a real width change looks again.
        SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || Math.Abs(args.NewSize.Width - sizedWidth) < .5) return;
            sizedWidth = args.NewSize.Width;
            if (!UpdateNarrow()) return;
            ShowWidthHint();
            if (split.IsChecked == true && !singleSided && !IsRendered && !pending) Relayout();
            WidthLayoutChanged?.Invoke();
        };
        whitespace.Click += (_, _) => Render();
        EffectiveViewportChanged += OnEffectiveViewport;
        BuildSegments();
        Render();
    }

    internal bool IsRendered => current.Render is not null;

    internal void SetPresentation(bool sideBySide, bool ignoreWhitespace)
    {
        layoutPinned = true;
        if (split.IsChecked == sideBySide && whitespace.IsChecked == ignoreWhitespace) return;
        split.IsChecked = sideBySide; whitespace.IsChecked = ignoreWhitespace;
        if (!IsRendered) Relayout();
    }

    /// <summary>How many times the body was drawn again. Checks use it to prove a switch reuses the view.</summary>
    internal int RenderCount { get; private set; }
    internal bool IsDisposed => disposed;

    /// <summary>
    /// Switches between growing with its content (Stacked review) and filling the room it is given (One file) without
    /// a new view: the loaded diff stays, and only the body draws again, keeping the reader's place.
    /// </summary>
    internal void SetNaturalHeight(bool value)
    {
        if (naturalHeight == value || disposed) return;
        var anchor = TopLine();
        naturalHeight = value;
        if (pending) return;
        Relayout(anchor);
    }

    /// <summary>The code text size of this diff alone, null for the shared editor size; it never changes another editor.</summary>
    internal double? TextSize
    {
        get => textSize;
        set
        {
            if (textSize == value) return;
            textSize = value;
            foreach (var frame in frames) frame.Editor.OwnTextSize = value;
        }
    }

    /// <summary>Whether long lines wrap at the pane edge; changing it re-wraps the editors in place, without rebuilding the diff.</summary>
    internal bool SoftWrap
    {
        get => softWrap;
        set
        {
            if (softWrap == value) return;
            softWrap = value;
            foreach (var frame in frames) frame.Editor.WrapToPane = value || double.IsFinite(frame.Editor.WrapWidth);
        }
    }

    /// <summary>Whether the host can take a revert now; the controls go while it cannot and return in place.</summary>
    internal bool CanRevert
    {
        get => canRevert;
        set { if (canRevert != value) { canRevert = value; Render(); } }
    }

    /// <summary>What the choices were resolved from, for a pane whose content is identified by more than its diff text.</summary>
    internal string? Identity { get; private set; }
    /// <summary>Whether this diff is drawn from its sides' metadata, which it has or still waits for.</summary>
    internal bool DescribedBySides => pending || Identity is not null;

    /// <summary>What a byte diff changed, such as "Added · 12 KB", for the card header that replaces the line counts; null for a text diff.</summary>
    internal string? Summary { get; private set; }

    internal void SetChoices(IReadOnlyList<DiffChoice> next, string? selected, string? identity, string? summary = null)
    {
        choices = next; pending = false; Identity = identity;
        if (Summary != summary) { Summary = summary; ViewChanged?.Invoke(); }
        current = choices.FirstOrDefault(choice => choice.Id == selected) ?? choices[0];
        BuildSegments();
        Render();
    }

    internal void ShowError(string message)
    {
        pending = false;
        merge?.Cancel(); merge?.Dispose(); merge = null;
        ShowBody(Placeholder("DiffError", message, Ui.Danger));
    }

    private void BuildSegments()
    {
        segments.Children.Clear(); toggles.Clear();
        if (choices.Count < 2) return;
        foreach (var choice in choices)
        {
            var toggle = ResourcePane.Segment("DiffView_" + choice.Id[(choice.Id.LastIndexOf('/') + 1)..], choice.Label);
            toggle.Click += (_, _) => Choose(choice);
            toggles[choice.Id] = toggle;
            segments.Children.Add(toggle);
        }
    }

    private Button RevertButton(string name, string label, RevertTarget target)
    {
        var button = new Button
        {
            Name = name,
            Tag = target,
            Content = Ui.Icon("arrowGoBack", size: 14),
            Height = 20,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        button.Click += async (_, _) =>
        {
            if (reverting) return;
            reverting = true; button.IsEnabled = false;
            try { await revert!(target); }
            finally { reverting = false; button.IsEnabled = true; }
        };
        return button;
    }

    private const double KeepWidth = 52, RevertWidth = 24, ActionSpacing = 4;

    /// <summary>The width beside the code that belongs to the block actions, so they never cover a line; 0 without actions.</summary>
    private double ActionLane
    {
        get
        {
            var buttons = (triage is null ? 0 : KeepWidth + ActionSpacing) + (revert is null || !canRevert ? 0 : RevertWidth + ActionSpacing);
            return buttons == 0 ? 0 : buttons + ActionSpacing;
        }
    }

    // One Revert per change block, kept on the block's first row as the editor scrolls. Buttons are made when their
    // row first comes into view, so a diff with thousands of blocks costs nothing up front. The lane takes the last
    // column of the grid that holds the frame.
    private void AddBlockActions(Grid columns, EditorFrame frame, List<(int Row, RevertTarget Target)> blocks, params ScintillaEditor[] scrolledWith)
    {
        if (ActionLane == 0 || blocks.Count == 0) return;
        var overlay = new Canvas { Name = "DiffBlockActions", ClipToBounds = true, Margin = frame.Margin, Width = ActionLane, Background = Ui.Surface };
        var buttons = new StackPanel?[blocks.Count];
        void Place()
        {
            if (disposed || !frames.Contains(frame)) return;
            for (var index = 0; index < blocks.Count; index++)
            {
                var top = frame.Editor.LineTop(blocks[index].Row);
                var visible = top > -20 && top < overlay.Bounds.Height;
                if (buttons[index] is null)
                {
                    if (!visible) continue;
                    var actions = buttons[index] = new StackPanel { Orientation = Orientation.Horizontal, Spacing = ActionSpacing };
                    var target = blocks[index].Target;
                    if (triage is not null && contentKeys.TryGetValue(target, out var key))
                    {
                        var keep = new Button { Name = "DiffKeepBlock", Tag = key, Width = KeepWidth, Height = 20, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, Content = triage.IsKept(key) ? "Kept" : "Keep" };
                        AutomationProperties.SetName(keep, "Keep this change");
                        keep.Click += (_, _) =>
                        {
                            var next = !triage.IsKept(key);
                            triage.SetKept(key, next, contentKeys.Values.ToArray());
                            keep.Content = next ? "Kept" : "Keep";
                        };
                        actions.Children.Add(keep);
                    }
                    if (revert is not null && canRevert && target.Original!.Start > 0 && target.Modified!.Start > 0)
                    {
                        var button = RevertButton("DiffRevertBlock", "Revert this change", target);
                        button.Width = RevertWidth;
                        actions.Children.Add(button);
                    }
                    Canvas.SetLeft(actions, ActionSpacing);
                    overlay.Children.Add(actions);
                }
                buttons[index]!.IsVisible = visible;
                Canvas.SetTop(buttons[index]!, top);
            }
        }
        foreach (var editor in scrolledWith.Append(frame.Editor))
        {
            editor.VerticalOffsetChanged += (_, _) => Place();
            editor.ScrollChanged += (_, _) => Place();
        }
        overlay.SizeChanged += (_, _) => Place();
        columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Ui.Place(columns, overlay, 0, columns.ColumnDefinitions.Count - 1);
    }

    private static Dictionary<int, RevertTarget> Blocks(Hunk hunk, bool includeWhole = false)
    {
        var blocks = new Dictionary<int, RevertTarget>();
        // A file that is all added or all deleted has no line range to restore; only Revert file applies.
        if (!includeWhole && (hunk.OldStart == 0 || hunk.NewStart == 0)) return blocks;
        int old = hunk.OldStart, @new = hunk.NewStart;
        for (var index = 0; index < hunk.Lines.Count;)
        {
            if (hunk.Lines[index] is not ['-' or '+', ..])
            {
                if (!hunk.Lines[index].StartsWith('\\')) { old++; @new++; }
                index++;
                continue;
            }
            int start = index, removed = 0, added = 0;
            for (; index < hunk.Lines.Count && hunk.Lines[index] is ['-' or '+' or '\\', ..]; index++)
            {
                if (hunk.Lines[index][0] == '-') removed++;
                else if (hunk.Lines[index][0] == '+') added++;
            }
            blocks[start] = new(new(old, removed), new(@new, added));
            old += removed; @new += added;
        }
        return blocks;
    }

    internal void Update(string diff)
    {
        if (diff == text) return;
        text = diff;
        var nextSingleSided = IsSingleSided(diff);
        if (singleSided != nextSingleSided)
        {
            singleSided = nextSingleSided;
            if (!layoutPinned) split.IsChecked = !singleSided;
        }
        if (IsRendered) StartMerge(keepCurrent: true);
        else Render();
    }

    private static bool IsSingleSided(string diff) => diff.Split('\n')
        .TakeWhile(line => !line.StartsWith("@@", StringComparison.Ordinal))
        .Any(line => line.TrimEnd('\r') is "--- /dev/null" or "+++ /dev/null" ||
            line.StartsWith("new file mode ", StringComparison.Ordinal) || line.StartsWith("deleted file mode ", StringComparison.Ordinal));

    private void Choose(DiffChoice choice)
    {
        if (choice == current) { Check(); return; }
        current = choice;
        selectedChanged?.Invoke(choice.Id);
        Render();
    }

    private void Check()
    {
        foreach (var (id, toggle) in toggles) toggle.IsChecked = id == current.Id;
    }

    // Merges run off the UI thread; a newer merge or leaving the rendered view cancels the stale one.
    private void StartMerge(bool keepCurrent)
    {
        merge?.Cancel(); merge?.Dispose();
        var cancellation = merge = new CancellationTokenSource();
        var render = current.Render!;
        if (!keepCurrent || merged is null) ShowBody(Placeholder("RenderedDiffLoading", "Rendering diff…", Ui.Muted));
        _ = Complete();

        async Task Complete()
        {
            Control? result;
            try { result = await render(cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (cancellation.IsCancellationRequested || disposed) return;
                Console.Error.WriteLine(error);
                result = Placeholder("RenderedDiffError", "The rendered diff failed. Use the Source view.", Ui.Danger);
            }
            if (cancellation.IsCancellationRequested || disposed) { (result as IDisposable)?.Dispose(); return; }
            if (ReferenceEquals(merge, cancellation)) { merge = null; cancellation.Dispose(); }
            if (result is null) { RenderedUnavailable(); return; }
            if (merged is MarkdownPreview previous && result is MarkdownPreview next) next.Offset = previous.Offset;
            // A card in the review shows a picture on its own: the card header says what changed, so the switch has nothing to add.
            var picture = result is ImageDiffView or SubmoduleDiffCard;
            ShowBody(result is MarkdownPreview document ? WithOutline(document) : result, grows: result is MarkdownPreview or ImageDiffView or SubmoduleDiffCard);
            header.IsVisible = !(embedded && picture);
            RowDefinitions[0].Height = new GridLength(header.IsVisible ? 32 : 0);
            merged = result;
        }
    }

    // Leaves the tab's choice alone, so reopening it after the content changes renders again.
    private void RenderedUnavailable()
    {
        if (toggles.GetValueOrDefault(current.Id) is { } toggle)
        {
            toggle.IsEnabled = false;
            ToolTip.SetTip(toggle, "This view cannot show the content");
        }
        var fallback = choices.SkipWhile(choice => choice != current).Skip(1).Concat(choices)
            .FirstOrDefault(choice => choice != current && toggles.GetValueOrDefault(choice.Id)?.IsEnabled != false);
        if (fallback is null) { ShowBody(Placeholder("DiffError", "This content cannot be shown.", Ui.Muted)); return; }
        current = fallback;
        Render();
    }

    // The rendered diff carries the Markdown outline; it scrolls by heading anchor.
    private Grid WithOutline(MarkdownPreview document)
    {
        var entries = new StackPanel { Margin = new Thickness(8), Spacing = 2 };
        Outline.Fill(entries, document, "", null);
        var column = new Border
        {
            Name = "DiffOutlineColumn",
            Width = 220,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer { Content = entries, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            [!IsVisibleProperty] = outline[!ToggleButton.IsCheckedProperty]
        };
        if (naturalHeight) document.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var split = new Grid { Name = "DiffWithOutline", ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Ui.Place(split, column);
        Ui.Place(split, document, 0, 1);
        return split;
    }

    private void ShowBody(Control content, bool grows = false)
    {
        DropMerged();
        body.Height = naturalHeight && !grows && IsRendered ? 480 : double.NaN;
        Ui.Place(body, content);
    }

    private void DropMerged()
    {
        if (frames.Count > 0 || merged is not null) SelectionChanged?.Invoke(syntaxPath, null);
        preparing?.Cancel(); preparing?.Dispose(); preparing = null;
        DropLanguage();
        body.Children.Clear();
        foreach (var frame in frames) frame.Editor.Dispose();
        frames.Clear();
        rowNumbers.Clear();
        ClearHunks();
        IsGuarded = IsBounded = false;
        (merged as IDisposable)?.Dispose();
        merged = null;
    }

    private static Control Placeholder(string name, string message, IBrush color)
    {
        var text = Ui.Text(message, color, 12);
        text.Name = name;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        return text;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        merge?.Cancel(); merge?.Dispose(); merge = null;
        DropMerged();
    }

    private static ToggleButton Toggle(string name, string icon, string tooltip)
    {
        var button = new ToggleButton
        {
            Name = name,
            Content = Ui.Icon(icon, size: 14),
            Width = 28,
            Height = 20,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent
        };
        AutomationProperties.SetName(button, tooltip);
        ToolTip.SetTip(button, tooltip);
        return button;
    }

    private void Render()
    {
        RenderCount++;
        if (!relaying) { reusable = null; pendingAnchor = null; }
        Check();
        UpdateNarrow();
        ShowWidthHint();
        split.IsVisible = !embedded && !IsRendered && ScintillaEditor.IsSupported;
        whitespace.IsVisible = !embedded && !IsRendered && ScintillaEditor.IsSupported;
        copy.IsVisible = choices.Any(choice => choice.Render is null);
        outline.IsVisible = current.Id == ResourceRegistry.Markdown;
        ViewChanged?.Invoke();
        // Identical sides leave nothing to restore.
        if (revertFile is not null) revertFile.IsVisible = canRevert && !string.IsNullOrWhiteSpace(text);
        header.IsVisible = true;
        RowDefinitions[0].Height = new GridLength(32);
        if (pending) { ShowBody(Placeholder("DiffLoading", "Loading…", Ui.Muted)); return; }
        if (IsRendered) { StartMerge(keepCurrent: false); return; }
        merge?.Cancel(); merge?.Dispose(); merge = null;
        DropMerged();
        body.Height = double.NaN;
        if (text.Length > ViewerLimits.Scintilla) { Ui.Place(body, ViewerLimits.TooLarge("diff", text.Length)); return; }
        RenderSource();
    }

    private enum LineKind { Context, Added, Removed, Header, Meta, Gap, Filler }

    private sealed class Side
    {
        internal readonly StringBuilder Text = new();
        internal readonly List<int> Styles = [];
        internal readonly List<SyntaxLine> Syntax = [];
        // The old and new file line numbers each row shows in its gutter.
        internal readonly List<(int? Old, int? New)> Numbers = [];

        internal void Add(string line, LineKind kind, int? old = null, int? @new = null, int prefix = 0)
        {
            if (Styles.Count > 0) Text.Append('\n');
            Text.Append(line);
            Styles.Add((int)kind);
            Numbers.Add((old, @new));
            Syntax.Add(new(prefix, old is not null, @new is not null, kind is LineKind.Header or LineKind.Gap));
        }

        internal void AddGap(int hidden) { if (hidden > 0) Add($"⋯ {hidden} hidden {(hidden == 1 ? "line" : "lines")}", LineKind.Gap); }

        internal string?[] Labels(bool old, bool @new)
        {
            var width = Numbers.Max(pair => Math.Max(pair.Old ?? 0, pair.New ?? 0)).ToString(CultureInfo.InvariantCulture).Length;
            string Column(int? number) => (number?.ToString(CultureInfo.InvariantCulture) ?? "").PadLeft(width);
            return Numbers.Select(pair => pair is (null, null) ? null
                : old && @new ? Column(pair.Old) + " " + Column(pair.New)
                : Column(old ? pair.Old : pair.New)).ToArray();
        }
    }

    // Indexed by LineKind; Scintilla needs opaque colours, so the washes are composited over the surface.
    private static ScintillaLineStyle[] LineStyles() =>
    [
        new(Ui.Muted.Color),
        new(Ui.Success.Color, Ui.Over(Ui.SuccessWash.Color, Ui.Surface.Color)),
        new(Ui.Danger.Color, Ui.Over(Ui.DangerWash.Color, Ui.Surface.Color)),
        new(Ui.Accent.Color),
        new(Ui.Muted.Color),
        new(Ui.Hint.Color),
        new(Ui.Muted.Color)
    ];

    private Grid InlineBody(List<string> preamble, List<Hunk> hunks, Hunk? previous)
    {
        var side = new Side();
        var blocks = new List<(int Row, RevertTarget Target)>();
        foreach (var line in preamble) side.Add(line, LineKind.Meta);
        foreach (var hunk in hunks)
        {
            side.AddGap(Gap(previous, hunk));
            side.Add(hunk.Header, LineKind.Header);
            int old = hunk.OldStart, @new = hunk.NewStart;
            var starts = Blocks(hunk, includeWhole: triage is not null);
            for (var index = 0; index < hunk.Lines.Count; index++)
            {
                var line = hunk.Lines[index];
                if (starts.TryGetValue(index, out var target)) blocks.Add((side.Styles.Count, target));
                if (line.StartsWith('+')) side.Add(line, LineKind.Added, null, @new++, 1);
                else if (line.StartsWith('-')) side.Add(line, LineKind.Removed, old++, prefix: 1);
                else if (line.StartsWith('\\')) side.Add(line, LineKind.Meta);
                else side.Add(line, LineKind.Context, old++, @new++, 1);
            }
            previous = hunk;
        }
        var frame = Code("DiffInlineText", side, side.Labels(true, true), [.. side.Numbers.Select(pair => pair.New)]);
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*") };
        Ui.Place(columns, frame);
        AddBlockActions(columns, frame, blocks);
        return columns;
    }

    private Grid SplitBody(List<Hunk> hunks, Hunk? previous)
    {
        var oldSide = new Side();
        var newSide = new Side();
        var blocks = new List<(int Row, RevertTarget Target)>();
        foreach (var hunk in hunks)
        {
            var gap = Gap(previous, hunk);
            oldSide.AddGap(gap); newSide.AddGap(gap);
            int old = hunk.OldStart, @new = hunk.NewStart;
            var removed = new List<string>(); var added = new List<string>();
            var starts = Blocks(hunk, includeWhole: triage is not null);
            RevertTarget? block = null;
            void Flush()
            {
                if (block is not null) blocks.Add((newSide.Styles.Count, block));
                block = null;
                for (var index = 0; index < Math.Max(removed.Count, added.Count); index++)
                {
                    if (index < removed.Count) oldSide.Add(removed[index], LineKind.Removed, old++); else oldSide.Add("", LineKind.Filler);
                    if (index < added.Count) newSide.Add(added[index], LineKind.Added, null, @new++); else newSide.Add("", LineKind.Filler);
                }
                removed.Clear(); added.Clear();
            }
            for (var index = 0; index < hunk.Lines.Count; index++)
            {
                var line = hunk.Lines[index];
                if (starts.TryGetValue(index, out var target)) block = target;
                if (line.StartsWith('-')) removed.Add(line[1..]);
                else if (line.StartsWith('+')) added.Add(line[1..]);
                else if (line.StartsWith('\\')) continue;
                else
                {
                    Flush();
                    var content = line.Length > 0 ? line[1..] : "";
                    oldSide.Add(content, LineKind.Context, old++);
                    newSide.Add(content, LineKind.Context, null, @new++);
                }
            }
            Flush();
            previous = hunk;
        }
        // An unchanged row of the old side is also a line of the new side, which the language features resolve.
        var oldFrame = Code("DiffOldText", oldSide, oldSide.Labels(true, false),
            [.. oldSide.Styles.Select((kind, row) => kind == (int)LineKind.Context ? newSide.Numbers[row].New : null)]);
        var newFrame = Code("DiffNewText", newSide, newSide.Labels(false, true), [.. newSide.Numbers.Select(pair => pair.New)]);
        // Both sides hold the same number of document lines: fillers pad uneven runs, and following by line depends on it.
        Follow(oldFrame.Editor, newFrame.Editor); Follow(newFrame.Editor, oldFrame.Editor);
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1,*") };
        Ui.Place(columns, oldFrame);
        Ui.Place(columns, new Border { Width = 1, Background = Ui.BorderBrush }, 0, 1);
        Ui.Place(columns, newFrame, 0, 2);
        AddBlockActions(columns, newFrame, blocks, oldFrame.Editor);
        return columns;

        // Rows wrap differently on each side, so the side being scrolled places the same document line at the other's
        // top. Only the scrolled side drives: the follower's own clamping never pulls it back.
        static void Follow(ScintillaEditor from, ScintillaEditor to) => from.VerticalOffsetChanged += (_, _) =>
        {
            var (line, offset) = from.DocumentPosition;
            to.ScrollToDocumentPosition(line, offset);
        };
    }

    private EditorFrame Code(string name, Side side, string?[] labels, IReadOnlyList<int?> modified)
    {
        var frame = new EditorFrame(side.Text.ToString(), name, Ui.Surface) { Margin = new Thickness(0, 8, 0, 0) };
        var editor = frame.Editor;
        editor.LabelLines(labels);
        editor.IsReadOnly = true;
        editor.SelectionChanged += (_, _) =>
        {
            var selected = editor.Selection;
            var value = SourceSelection(side.Numbers, side.Syntax.Select(line => line.PrefixLength).ToArray(), selected.StartLine, selected.StartColumn,
                selected.EndLine, selected.EndColumn, selected.Text);
            SelectionChanged?.Invoke(value.Original ? OriginalPath : syntaxPath, value.Selection);
        };
        editor.WrapWidth = embedded ? double.PositiveInfinity : wrapWidth;
        // The two sides scroll together, so a line width is a maximum here: a side narrower than it wraps at its edge.
        editor.WrapToPane = softWrap || double.IsFinite(editor.WrapWidth);
        editor.ZoomsItself = false;
        editor.OwnTextSize = textSize;
        editor.LineStyles = LineStyles();
        editor.StyleLines(side.Styles);
        frame.Highlight(syntaxPath, side.Syntax, side.Styles);
        frame.ThemeApplied += () => editor.LineStyles = LineStyles();
        frames.Add(frame);
        rowNumbers[frame] = side.Numbers;
        AttachLanguage(frame, side, modified);
        if (IsBounded) frame.Height = BoundedViewportHeight;
        else if (naturalHeight)
        {
            frame.MinHeight = 40;
            void Resize()
            {
                if (disposed || !frames.Contains(frame)) return;
                var height = Math.Max(40, editor.ContentHeight + 4);
                if (Math.Abs(frame.Height - height) > .5 || double.IsNaN(frame.Height)) frame.Height = height;
            }
            frame.SizeChanged += (_, _) => Resize();
            editor.ScrollChanged += (_, _) => Resize();
            Resize();
        }
        return frame;
    }

    /// <summary>
    /// Maps selected rows to the file they show: lines of the modified side, or of the original (and its path, for a renamed file) when
    /// only deleted rows are selected. Columns leave out the unified diff's prefix; header and gap rows belong to no file.
    /// </summary>
    internal static (bool Original, EditorSelection? Selection) SourceSelection(IReadOnlyList<(int? Old, int? New)> numbers,
        IReadOnlyList<int> prefixes, int startLine, int startColumn, int endLine, int endColumn, string text)
    {
        if (text.Length == 0 || startLine < 1 || startLine > numbers.Count) return (false, null);
        var last = Math.Min(numbers.Count, endColumn == 1 && endLine > startLine ? endLine - 1 : endLine);
        var rows = Enumerable.Range(startLine - 1, Math.Max(0, last - startLine + 1)).ToArray();
        var original = rows.All(row => numbers[row].New is null);
        var mapped = rows.Where(row => (original ? numbers[row].Old : numbers[row].New) is not null).ToArray();
        if (mapped.Length == 0) return (original, null);
        var first = mapped[0]; var final = mapped[^1];
        var start = (original ? numbers[first].Old : numbers[first].New)!.Value;
        var end = (original ? numbers[final].Old : numbers[final].New)!.Value;
        return (original, new(start, first == startLine - 1 ? Math.Max(1, startColumn - prefixes[first]) : 1,
            endColumn == 1 && endLine > startLine ? end + 1 : end,
            endColumn == 1 && endLine > startLine ? 1 : Math.Max(1, endColumn - prefixes[final]), text));
    }

    private static int Gap(Hunk? previous, Hunk next) =>
        previous is null ? Math.Max(0, next.OldCount == 0 ? next.OldStart : next.OldStart - 1)
            : next.OldStart - (previous.OldStart + previous.OldCount);

    private static (List<string> Preamble, List<Hunk> Hunks) Parse(string diff)
    {
        var preamble = new List<string>();
        var hunks = new List<Hunk>();
        var lines = diff.Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        Hunk? current = null;
        for (var index = 0; index < count; index++)
        {
            var line = lines[index].TrimEnd('\r');
            var match = HunkHeader().Match(line);
            if (match.Success)
            {
                current = new(int.Parse(match.Groups[1].Value), match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1, int.Parse(match.Groups[3].Value), line, []);
                hunks.Add(current);
            }
            else if (current is null) preamble.Add(line);
            else current.Lines.Add(line);
        }
        return (preamble, hunks);
    }

    private static void IgnoreWhitespace(Hunk hunk)
    {
        var lines = hunk.Lines;
        for (var index = 0; index < lines.Count; index++)
        {
            if (!lines[index].StartsWith('-')) continue;
            var removedEnd = index;
            while (removedEnd < lines.Count && lines[removedEnd].StartsWith('-')) removedEnd++;
            var addedEnd = removedEnd;
            while (addedEnd < lines.Count && lines[addedEnd].StartsWith('+')) addedEnd++;
            var removed = removedEnd - index;
            if (addedEnd - removedEnd == removed &&
                Enumerable.Range(0, removed).All(offset => Strip(lines[index + offset]) == Strip(lines[removedEnd + offset])))
            {
                var context = Enumerable.Range(0, removed).Select(offset => " " + lines[removedEnd + offset][1..]).ToArray();
                lines.RemoveRange(index, addedEnd - index);
                lines.InsertRange(index, context);
                index += removed - 1;
            }
            else index = addedEnd - 1;
        }
    }

    private static string Strip(string line) => WhitespaceRun().Replace(line[1..], "");

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}