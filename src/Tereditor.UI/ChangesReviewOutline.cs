using System.ComponentModel;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI;

/// <summary>One changed file in a review's outline: its status, name, folder, line counts and whether it is viewed.</summary>
internal sealed class ReviewOutlineItem : INotifyPropertyChanged
{
    private GitChange change;
    private bool viewed;

    internal ReviewOutlineItem(GitChange change, bool viewed)
    {
        this.change = change; this.viewed = viewed;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path => change.Path;
    public string Name => System.IO.Path.GetFileName(change.Path);
    public string Directory => System.IO.Path.GetDirectoryName(change.Path)?.Replace('\\', '/') ?? "";
    public string Status => Kind switch { "added" => "A", "deleted" => "D", "renamed" => "R", "untracked" => "U", _ => "M" };
    public IBrush StatusBrush => Kind switch { "added" or "untracked" => Ui.Success, "deleted" => Ui.Danger, "renamed" => Ui.Info, _ => Ui.Warning };
    public string Added => change.Pointer is null ? "+" + change.Added : "";
    public string Removed => change.Pointer is null ? "−" + change.Removed : "";
    private string Size => change.Pointer is not { } pointer ? $"{Added} {Removed}" : pointer.Conflict ? "submodule conflict" : "submodule " + Rendering.SubmoduleDiffCard.Move(pointer.OldCommit, pointer.NewCommit);
    public bool Viewed => viewed;
    public double TextOpacity => viewed ? .6 : 1;
    public string Tip => (change.OriginalPath is { } from ? $"{from} → {change.Path}" : change.Path) + $"\n{Describe()} · {Size}" + (viewed ? " · Viewed" : "");
    public string AccessibleName => $"{change.Path}, {Describe().ToLowerInvariant()}, {(change.Pointer is null ? $"{change.Added} added, {change.Removed} removed" : Size)}" + (viewed ? ", viewed" : "");

    private string Kind =>
        change.IndexStatus == "?" || change.WorktreeStatus == "?" ? "untracked" :
        change.IndexStatus == "D" || change.WorktreeStatus == "D" ? "deleted" :
        change.IndexStatus == "A" || change.WorktreeStatus == "A" ? "added" :
        change.IndexStatus == "R" || change.WorktreeStatus == "R" || change.OriginalPath is not null ? "renamed" : "modified";

    private string Describe() => Kind switch
    {
        "added" => "Added",
        "deleted" => "Deleted",
        "renamed" => "Renamed",
        "untracked" => "Untracked",
        _ => "Modified"
    };

    internal void Update(GitChange next, bool isViewed)
    {
        var changed = next != change;
        var viewChanged = isViewed != viewed;
        change = next; viewed = isViewed;
        if (changed) Raise(null);
        else if (viewChanged)
            foreach (var name in new[] { nameof(Viewed), nameof(TextOpacity), nameof(Tip), nameof(AccessibleName) }) Raise(name);
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal sealed partial class ChangesReviewPane
{
    /// <summary>Below this pane width the outline does not take a column: its toggle opens it over the review as a drawer.</summary>
    internal const double OutlineColumnMinimum = 720;

    /// <summary>The file tree's width until the user resizes it.</summary>
    internal const double OutlineDefaultWidth = 260;
    /// <summary>The narrowest the file tree gets: a status mark, a file name's start and its counts still show.</summary>
    internal const double OutlineMinimumWidth = 200;
    /// <summary>The narrowest the review beside the tree gets, so the diff never collapses.</summary>
    internal const double OutlineReviewMinimum = 320;
    private const double OutlineSplitterWidth = 5;

    private readonly Border outline;
    private readonly GridSplitter outlineSplitter;
    private readonly Func<int>? outlineWidth;
    private readonly Action<int>? setOutlineWidth;
    // The width just committed, shown at once while the host's broadcast is on its way (and for good on a host that keeps none).
    private int? outlineWidthPending;
    private int outlineWidthLocal;
    private readonly ListBox outlineList;
    private readonly ToggleButton outlineToggle;
    private readonly TreeView outlineTree;
    private readonly Func<bool>? outlineTreeMode;
    private readonly Action<bool>? setOutlineTreeMode;
    private readonly Dictionary<string, TreeViewItem> treeNodes = [];
    private bool outlineTreeLocal;
    private bool treeStale = true;
    private readonly Func<bool>? outlineOpen;
    private readonly Action<bool>? setOutlineOpen;
    private readonly List<ReviewOutlineItem> outlineItems = [];
    private bool outlineOpenLocal = true;
    private bool drawerOpen;
    private bool syncingOutline;
    private string? outlinePath;

    /// <summary>Whether the outline is open as a column (the remembered choice) when the pane is wide enough.</summary>
    internal bool OutlinePreferred => outlineOpen?.Invoke() ?? outlineOpenLocal;
    /// <summary>Whether the outline shows folders (Tree) instead of a flat list; the remembered choice shared by every window.</summary>
    internal bool OutlineAsTree => outlineTreeMode?.Invoke() ?? outlineTreeLocal;
    /// <summary>The outline's tree, for checks.</summary>
    internal TreeView OutlineTreeView => outlineTree;
    /// <summary>Whether the pane is too narrow for the outline column, so it opens as a drawer.</summary>
    internal bool OutlineNarrow => Bounds.Width > 0 && Bounds.Width < OutlineColumnMinimum;

    /// <summary>The splitter between the file tree and the review, for checks.</summary>
    internal GridSplitter OutlineSplitter => outlineSplitter;
    /// <summary>The file tree's width now, as laid out.</summary>
    internal double OutlineActualWidth => outline.IsVisible ? outline.Bounds.Width : 0;
    /// <summary>The review's width beside the tree now.</summary>
    internal double OutlineReviewWidth => this.FindControl<Grid>("ReviewMain")!.ColumnDefinitions[2].ActualWidth;

    /// <summary>The width the user chose for the file tree (host state), or the default; 0 stored is the default.</summary>
    internal double OutlineWidthChoice
    {
        get { var stored = outlineWidthPending ?? outlineWidth?.Invoke() ?? outlineWidthLocal; return stored > 0 ? stored : OutlineDefaultWidth; }
    }

    /// <summary>Follows another window's change of the remembered width.</summary>
    internal void UpdateOutlineWidth()
    {
        if (outlineWidthPending == outlineWidth?.Invoke()) outlineWidthPending = null;
        LayoutOutline();
    }

    /// <summary>The widest the file tree gets in a pane this wide: the review keeps its minimum.</summary>
    internal static double OutlineMaximumWidth(double paneWidth) => paneWidth <= 0 ? HostSettings.MaxChangesOutlineWidth : Math.Max(OutlineMinimumWidth, paneWidth - OutlineReviewMinimum - OutlineSplitterWidth);

    /// <summary>Resizes the file tree to <paramref name="width"/> (clamped) and remembers it; 0 restores the default.</summary>
    internal void SetOutlineWidth(double width)
    {
        var stored = width <= 0 ? 0 : (int)Math.Round(Math.Clamp(width, OutlineMinimumWidth, Math.Max(OutlineMinimumWidth, OutlineMaximumWidth(Bounds.Width))));
        if (stored == (outlineWidthPending ?? outlineWidth?.Invoke() ?? outlineWidthLocal)) { LayoutOutline(); return; }
        outlineWidthPending = stored;
        if (setOutlineWidth is null) outlineWidthLocal = stored; else setOutlineWidth(stored);
        LayoutOutline();
    }

    /// <summary>Commits a width the splitter set: drag or keyboard.</summary>
    private void CommitOutlineWidth()
    {
        var columns = this.FindControl<Grid>("ReviewMain")!.ColumnDefinitions;
        var width = columns[0].ActualWidth;
        // The default is stored as 0, so a later change of the default reaches users who never resized.
        SetOutlineWidth(Math.Abs(width - OutlineDefaultWidth) < 0.5 ? 0 : width);
    }

    private void WireOutline()
    {
        var columns = this.FindControl<Grid>("ReviewMain")!.ColumnDefinitions;
        columns[2].MinWidth = OutlineReviewMinimum;
        outlineSplitter.DragCompleted += (_, _) => CommitOutlineWidth();
        outlineSplitter.KeyUp += (_, e) => { if (e.Key is Key.Left or Key.Right) CommitOutlineWidth(); };
        // The splitter handles its own presses, so the second press of a double click is read here, handled or not.
        outlineSplitter.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.ClickCount == 2 && e.GetCurrentPoint(outlineSplitter).Properties.IsLeftButtonPressed) { SetOutlineWidth(0); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        outlineToggle.Content = Ui.Icon("layoutLeft", size: 16);
        outlineToggle.Click += (_, _) => ToggleOutline();
        outlineList.SelectionChanged += (_, _) =>
        {
            if (syncingOutline || outlineList.SelectedItem is not ReviewOutlineItem item) return;
            outlinePath = item.Path;
            Reveal(item.Path, focusHeader: false);
        };
        outlineTree.SelectionChanged += (_, _) =>
        {
            if (syncingOutline || SelectedTreePath() is not { } path) return;
            outlinePath = path;
            Reveal(path, focusHeader: false);
        };
        this.FindControl<ToggleButton>("ReviewOutlineAsList")!.Click += (_, _) => SetOutlineTree(false);
        this.FindControl<ToggleButton>("ReviewOutlineAsTree")!.Click += (_, _) => SetOutlineTree(true);
        // A click on the row already selected still brings its file back into view; in the drawer it also closes it.
        void Tapped(object? _, Avalonia.Input.TappedEventArgs e)
        {
            if (e.Source is not Visual source) return;
            string? path = source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is ReviewOutlineItem item ? item.Path
                : source.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.Tag is GitChange change ? change.Path : null;
            if (path is null) return;
            if (drawerOpen) { CloseDrawer(focusReview: false); Reveal(path); }
            else if (path == state.ActivePath) Reveal(path, focusHeader: false);
        }
        outlineList.AddHandler(TappedEvent, Tapped);
        outlineTree.AddHandler(TappedEvent, Tapped);
        void Keys(object? _, KeyEventArgs e)
        {
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Enter && (outlineList.IsVisible ? (outlineList.SelectedItem as ReviewOutlineItem)?.Path : SelectedTreePath()) is { } path)
            {
                // Enter moves into the file: the drawer closes and focus goes to the file's header.
                if (drawerOpen) CloseDrawer(focusReview: false);
                Reveal(path);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && drawerOpen)
            {
                CloseDrawer(focusReview: true);
                e.Handled = true;
            }
        }
        outlineList.AddHandler(KeyDownEvent, Keys, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        outlineTree.AddHandler(KeyDownEvent, Keys, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => LayoutOutline();
    }

    private string? SelectedTreePath() => (outlineTree.SelectedItem as TreeViewItem)?.Tag is GitChange change ? change.Path : null;

    /// <summary>Picks List or Tree, remembers it for every window and shows it.</summary>
    private void SetOutlineTree(bool tree)
    {
        if (tree != OutlineAsTree)
        {
            if (setOutlineTreeMode is null) outlineTreeLocal = tree; else setOutlineTreeMode(tree);
        }
        ApplyOutlineMode();
        if (outline.IsVisible) FocusOutline();
    }

    /// <summary>Shows the list or the tree, building the tree's folders when the files changed since it was built.</summary>
    private void ApplyOutlineMode()
    {
        var tree = OutlineAsTree;
        outlineList.IsVisible = !tree;
        outlineTree.IsVisible = tree;
        this.FindControl<ToggleButton>("ReviewOutlineAsList")!.IsChecked = !tree;
        this.FindControl<ToggleButton>("ReviewOutlineAsTree")!.IsChecked = tree;
        if (tree && treeStale) BuildOutlineTree();
        SyncOutline(force: true);
    }

    private void BuildOutlineTree()
    {
        treeStale = false;
        syncingOutline = true;
        try
        {
            outlineTree.Items.Clear(); treeNodes.Clear();
            var byPath = outlineItems.ToDictionary(item => item.Path);
            var template = (Avalonia.Controls.Templates.IDataTemplate)this.FindResource("ReviewTreeRow")!;
            var nodes = ChangeTreeNodes.Build(files.Values, false,
                (change, _) => new ContentControl { Content = byPath[change.Path], ContentTemplate = template },
                (node, path) =>
                {
                    node.IsExpanded = !state.TreeCollapsed.Contains(path);
                    node.PropertyChanged += (_, e) =>
                    {
                        if (e.Property != TreeViewItem.IsExpandedProperty) return;
                        if (node.IsExpanded) state.TreeCollapsed.Remove(path); else state.TreeCollapsed.Add(path);
                    };
                }, trailing: 0).ToArray();
            ChangeTreeNodes.CapIndent(nodes, 12);
            foreach (var node in nodes) outlineTree.Items.Add(node);
            void Index(IEnumerable<TreeViewItem> level)
            {
                foreach (var node in level)
                {
                    if (node.Tag is GitChange change) treeNodes[change.Path] = node;
                    else Index(node.Items.OfType<TreeViewItem>());
                }
            }
            Index(nodes);
        }
        finally { syncingOutline = false; }
    }

    private void ToggleOutline()
    {
        if (OutlineNarrow)
        {
            if (drawerOpen) CloseDrawer(focusReview: false);
            else
            {
                drawerOpen = true; LayoutOutline();
                FocusOutline();
            }
            return;
        }
        var open = !OutlinePreferred;
        if (setOutlineOpen is null) outlineOpenLocal = open; else setOutlineOpen(open);
        LayoutOutline();
        if (open) FocusOutline();
    }

    private void FocusOutline()
    {
        SyncOutline(force: true);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (disposed || !outline.IsEffectivelyVisible) return;
            if (OutlineAsTree)
            {
                if (outlineTree.SelectedItem is TreeViewItem { IsEffectivelyVisible: true } node) node.Focus(NavigationMethod.Tab);
                else outlineTree.Focus(NavigationMethod.Tab);
            }
            else if (outlineList.SelectedItem is { } selected && outlineList.ContainerFromItem(selected) is { } container) container.Focus(NavigationMethod.Tab);
            else outlineList.Focus(NavigationMethod.Tab);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void CloseDrawer(bool focusReview)
    {
        if (!drawerOpen) return;
        drawerOpen = false; LayoutOutline();
        if (focusReview) outlineToggle.Focus(NavigationMethod.Tab);
    }

    /// <summary>Follows another window's change of the remembered outline choice.</summary>
    internal void UpdateOutline() { ApplyOutlineMode(); LayoutOutline(); }

    /// <summary>Places the outline as a column, as a drawer over the review, or hides it, from the pane width and the remembered choice.</summary>
    private void LayoutOutline()
    {
        var narrow = OutlineNarrow;
        if (!narrow) drawerOpen = false;
        var shown = files.Count > 0 && (narrow ? drawerOpen : OutlinePreferred);
        outline.IsVisible = shown;
        outline.Classes.Set("drawer", narrow);
        Grid.SetColumn(outline, narrow ? 2 : 0);
        Grid.SetColumnSpan(outline, 1);
        outline.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        // Wide, the tree takes the first column at the chosen width and the splitter sits on its edge. Narrow, the drawer floats over the
        // review at a fixed width and has no splitter, since there is no room to share.
        var columns = this.FindControl<Grid>("ReviewMain")!.ColumnDefinitions;
        var column = shown && !narrow;
        outlineSplitter.IsVisible = column;
        // The minimum applies only to a column the tree holds; a hidden or drawer tree leaves its column at zero.
        columns[0].MinWidth = column ? OutlineMinimumWidth : 0;
        columns[0].MaxWidth = column ? OutlineMaximumWidth(Bounds.Width) : double.PositiveInfinity;
        columns[0].Width = new GridLength(column ? Math.Clamp(OutlineWidthChoice, OutlineMinimumWidth, columns[0].MaxWidth) : 0);
        columns[2].Width = new GridLength(1, GridUnitType.Star);
        outline.Width = narrow ? Math.Max(160, Math.Min(300, Bounds.Width - 48)) : double.NaN;
        outlineToggle.IsChecked = shown;
        var tip = shown ? "Hide file list" : "Show file list";
        ToolTip.SetTip(outlineToggle, tip);
        outlineToggle.IsEnabled = files.Count > 0;
        if (shown) ApplyOutlineMode();
    }

    /// <summary>Rebuilds the outline's rows when the file list changed, else updates counts and viewed marks in place.</summary>
    private void UpdateOutlineItems()
    {
        if (outlineItems.Count == files.Count && outlineItems.Select(item => item.Path).SequenceEqual(files.Keys))
        {
            foreach (var item in outlineItems) item.Update(files[item.Path], state.Viewed.Contains(item.Path));
            return;
        }
        syncingOutline = true;
        try
        {
            outlineItems.Clear();
            outlineItems.AddRange(files.Values.Select(file => new ReviewOutlineItem(file, state.Viewed.Contains(file.Path))));
            outlineList.ItemsSource = outlineItems.ToArray();
            treeStale = true;
            outlinePath = null;
        }
        finally { syncingOutline = false; }
        LayoutOutline();
        if (!outline.IsVisible && OutlineAsTree) return;
        ApplyOutlineMode();
    }

    private void UpdateOutlineViewed()
    {
        foreach (var item in outlineItems)
            if (files.TryGetValue(item.Path, out var file)) item.Update(file, state.Viewed.Contains(item.Path));
    }

    /// <summary>Selects the active file's row and keeps it in view, without navigating.</summary>
    private void SyncOutline(bool force = false)
    {
        if (!force && outlinePath == state.ActivePath) return;
        outlinePath = state.ActivePath;
        if (!outline.IsVisible) return;
        var item = outlineItems.FirstOrDefault(entry => entry.Path == state.ActivePath);
        syncingOutline = true;
        try
        {
            if (OutlineAsTree)
            {
                treeNodes.TryGetValue(state.ActivePath ?? "", out var node);
                if (!ReferenceEquals(outlineTree.SelectedItem, node)) outlineTree.SelectedItem = node;
                if (node is { IsEffectivelyVisible: true })
                {
                    node.BringIntoView();
                    if (outlineTree.IsKeyboardFocusWithin && !node.IsFocused) node.Focus(NavigationMethod.Directional);
                }
                return;
            }
            if (!ReferenceEquals(outlineList.SelectedItem, item)) outlineList.SelectedItem = item;
            if (item is not null) outlineList.ScrollIntoView(item);
            // The list's arrow keys move from the focused row, so focus already in the list follows the mark.
            if (item is not null && outlineList.IsKeyboardFocusWithin && outlineList.ContainerFromItem(item) is { IsFocused: false } container)
                container.Focus(NavigationMethod.Directional);
        }
        finally { syncingOutline = false; }
    }

    // Toolbar overflow. Groups leave the row for the More menu in this order as the pane narrows; the decision reads
    // only the toolbar's width and each part's natural width, never what is shown now, so it is the same both ways.
    private enum Overflow { None, Options, Counts, DiffLayout, ReviewLayout }

    private Overflow overflow;
    internal string OverflowLevel => overflow.ToString();
    /// <summary>Whether a toolbar overflow decision is queued and not yet applied.</summary>
    internal bool OverflowPending => overflowQueued;

    private static double Natural(Panel group)
    {
        var width = 0.0;
        var count = 0;
        foreach (var child in group.Children.Where(child => child.IsVisible))
        {
            child.Measure(Size.Infinity);
            width += child.DesiredSize.Width;
            count++;
        }
        return width + (group is StackPanel stack ? stack.Spacing * Math.Max(0, count - 1) : 0);
    }

    private void UpdateOverflow()
    {
        var toolbar = this.FindControl<Grid>("ReviewToolbar")!;
        var available = toolbar.Bounds.Width;
        if (available <= 0) return;
        var source = SourceControlsAvailable;
        var toggle = outlineToggle.Margin.Left + outlineToggle.Margin.Right + 28;
        var scope = this.FindControl<TextBlock>("ReviewScope")!;
        // A detached copy measures the title's full width without disturbing the trimmed one in the row.
        var probe = new TextBlock { Text = scope.Text, FontSize = scope.FontSize, FontWeight = scope.FontWeight, FontFamily = scope.FontFamily };
        probe.Measure(Size.Infinity);
        var title = Math.Min(probe.DesiredSize.Width, 140);
        var counts = Natural(this.FindControl<StackPanel>("ReviewCounts")!) + 12;
        var layout = Natural(this.FindControl<StackPanel>("ReviewLayoutGroup")!);
        var diff = source ? Natural(this.FindControl<StackPanel>("ReviewDiffGroup")!) : 0;
        var options = source ? Natural(this.FindControl<StackPanel>("ReviewOptionsGroup")!) : 0;
        var navigate = Natural(this.FindControl<StackPanel>("ReviewNavigateGroup")!);
        const double more = 32;
        double Needed(Overflow level) => toggle + title + navigate
            + (level < Overflow.Counts ? counts : 0) + (level < Overflow.ReviewLayout ? layout : 0)
            + (level < Overflow.DiffLayout ? diff : 0) + (level < Overflow.Options ? options : 0)
            + (HasMenu(level, source) ? more : 0);
        var next = Overflow.None;
        while (next < Overflow.ReviewLayout && Needed(next) > available) next++;
        if (next == overflow && toolbarApplied) return;
        overflow = next; toolbarApplied = true;
        ApplyToolbar();
    }

    private bool toolbarApplied;

    private bool HasMenu(Overflow level, bool source) =>
        level >= Overflow.Counts || level >= Overflow.ReviewLayout || source && level >= Overflow.Options;

    /// <summary>Shows each toolbar group that is relevant and not moved to the More menu.</summary>
    private void ApplyToolbar()
    {
        var source = SourceControlsAvailable;
        this.FindControl<StackPanel>("ReviewCounts")!.IsVisible = overflow < Overflow.Counts;
        this.FindControl<StackPanel>("ReviewLayoutGroup")!.IsVisible = overflow < Overflow.ReviewLayout;
        this.FindControl<StackPanel>("ReviewDiffGroup")!.IsVisible = source && overflow < Overflow.DiffLayout;
        this.FindControl<StackPanel>("ReviewOptionsGroup")!.IsVisible = source && overflow < Overflow.Options;
        this.FindControl<Button>("ReviewMore")!.IsVisible = HasMenu(overflow, source);
        var scope = this.FindControl<TextBlock>("ReviewScope")!;
        ToolTip.SetTip(scope, overflow >= Overflow.Counts ? scope.Text + "\n" + CountsText() : null);
    }

    private string CountsText() => $"{summary.Text} {this.FindControl<TextBlock>("ReviewAdded")!.Text} {this.FindControl<TextBlock>("ReviewRemoved")!.Text}".Trim();

    /// <summary>The More menu: whatever the row has no room for, as check and radio items.</summary>
    private void OpenMore()
    {
        var button = this.FindControl<Button>("ReviewMore")!;
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        var source = SourceControlsAvailable;
        MenuItem Item(string label, bool selected, MenuItemToggleType type, Action action)
        {
            var item = new MenuItem { Header = label, ToggleType = type, IsChecked = selected };
            item.Click += (_, _) => action();
            return item;
        }
        if (overflow >= Overflow.Counts) menu.Items.Add(new MenuItem { Header = CountsText(), IsEnabled = false });
        if (overflow >= Overflow.ReviewLayout)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Item("Stacked", !single(), MenuItemToggleType.Radio, () => Mode(false)));
            menu.Items.Add(Item("One file", single(), MenuItemToggleType.Radio, () => Mode(true)));
        }
        if (source && overflow >= Overflow.DiffLayout)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Item("Split", state.Split, MenuItemToggleType.Radio, () => Presentation(true, state.IgnoreWhitespace)));
            menu.Items.Add(Item("Inline", !state.Split, MenuItemToggleType.Radio, () => Presentation(false, state.IgnoreWhitespace)));
        }
        if (source && overflow >= Overflow.Options)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Item("Hide whitespace", state.IgnoreWhitespace, MenuItemToggleType.CheckBox, () => Presentation(state.Split, !state.IgnoreWhitespace)));
            if (setSoftWrap is not null)
                menu.Items.Add(Item("Wrap lines", softWrap?.Invoke() ?? false, MenuItemToggleType.CheckBox, () => setSoftWrap(!(softWrap?.Invoke() ?? false))));
        }
        button.ContextMenu = menu;
        menu.Open(button);
    }

    private static Control RotatedIcon(string name, double angle)
    {
        var icon = Ui.Icon(name, size: 16);
        icon.RenderTransform = new RotateTransform(angle);
        return icon;
    }

    private void IconAction(string name, string icon, string label, double angle = 0)
    {
        var button = this.FindControl<Button>(name)!;
        button.Content = angle == 0 ? Ui.Icon(icon, size: 16) : RotatedIcon(icon, angle);
        ToolTip.SetTip(button, label); AutomationProperties.SetName(button, label);
    }
}