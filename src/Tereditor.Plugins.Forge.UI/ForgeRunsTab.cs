using System.Collections.ObjectModel;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The CI runs tab, laid out like a forge's own runs page: a sidebar of run groups with its own scroll (only for a forge that has groups), then a pinned header (title, subtitle, search) and
/// table header (count, auto-refresh, filters) above a virtualized run list. The list holds light <see cref="ForgeRun"/> records
/// only; a row exists as controls while it is in view. The host pages the data: the next page loads when the list scrolls near its end.
/// A poll reads page one and changes only the rows whose run changed.
/// </summary>
internal sealed class ForgeRunsTab : Border
{
    internal const int PageSize = 30;
    internal const int MaxRuns = 500;

    private sealed record Footer(string Text);

    private readonly IPluginUIContext? context;
    private readonly ForgeSite site;
    private readonly string workspace;
    private IReadOnlyList<ForgeLink> links = [];
    private string newGroupUrl = "";
    private readonly Button newGroup;
    private readonly Func<ForgeViewParams, CancellationToken, Task<ForgeView>> loadView;
    private readonly Func<DateTimeOffset> now;
    private readonly TimeZoneInfo zone;
    private readonly ObservableCollection<object> items = [];
    private readonly Dictionary<string, string> filters = [];
    private readonly DispatcherTimer poll = new();
    private readonly ScrollViewer scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Name = "ForgeRunScroll" };
    private readonly StackPanel sidebarItems = new() { Name = "ForgeGroups", Margin = new Thickness(8) };
    private readonly Border sidebar = new() { Name = "ForgeSidebar", Width = 240, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly Border collapsed = new() { IsVisible = false, Width = 40, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly TextBlock title;
    private readonly TextBlock subtitle = Ui.Text("", Ui.Muted, 13);
    private readonly TextBlock count = Ui.Text("", Ui.TextBrush, 13);
    private readonly Button refreshButton = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Name = "ForgeAutoRefresh" };
    private readonly List<Control> chips = [];
    private readonly WrapPanel tableHead = new() { Margin = new Thickness(12, 8), Background = Ui.Header, Name = "ForgeRunTableHeader" };
    private readonly TextBox search = new() { Name = "ForgeRunSearch", PlaceholderText = "Search runs" };
    private readonly ForgeFixButton fix;
    private readonly TextBlock centre = Ui.Text("Loading…", Ui.Muted, 14);
    private readonly ScrollViewer sidebarScroll;
    private IReadOnlyList<ForgeRunGroup> workflows = [];
    private string repoUrl = "";
    private int total;
    private int pages;
    private bool hasMore;
    private bool busy;
    private bool managementOpen;
    private int refreshSeconds = 30;
    private string? revision;
    private int generation;
    private CancellationTokenSource? lifetime;
    private readonly ForgeFreshness freshness;
    // Rows too narrow for columns put the branch and the times under the title.
    private const double WideRow = 680;
    private bool narrow;

    public ForgeRunsTab(IPluginUIContext? context, ForgeSite site, string workspace, Func<ForgeViewParams, CancellationToken, Task<ForgeView>>? loadView = null,
        Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null)
    {
        this.context = context;
        this.site = site;
        title = Ui.SelectableText(site.Forge.Words.AllRuns, Ui.TextBrush, 24);
        if (site.Forge.Capabilities.RunGroups) subtitle.Text = "Showing runs from all " + site.Forge.Words.RunGroup + "s";
        this.workspace = workspace;
        AvatarSource = ForgeAvatars.Source(context);
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.zone = zone ?? TimeZoneInfo.Local;
        this.loadView = loadView ?? ((request, token) => context is null ? Task.FromException<ForgeView>(new InvalidOperationException("No host.")) : context.RequestAsync(ForgeMethods.View, request, token).AsTask());
        Name = "ForgeRunsTab";
        title.FontWeight = FontWeight.SemiBold; title.TextWrapping = TextWrapping.Wrap; title.Name = "ForgeRunsTitle";
        centre.HorizontalAlignment = HorizontalAlignment.Center; centre.VerticalAlignment = VerticalAlignment.Center; centre.Name = "ForgeRunsCentre";
        sidebarScroll = new ScrollViewer { Content = sidebarItems, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Name = "ForgeSidebarScroll" };
        BuildSidebar();

        newGroup = Ui.Button("New " + site.Forge.Words.RunGroup, () => site.Open(newGroupUrl));
        newGroup.Name = "ForgeNewGroup";
        newGroup.IsVisible = false;
        var titleRow = new Grid { ColumnDefinitions = new("*,Auto") };
        titleRow.Children.Add(title); Grid.SetColumn(newGroup, 1); titleRow.Children.Add(newGroup);
        search.InnerRightContent = Ui.IconButton(ForgeIcons.Search, "Search runs", ApplySearch);
        search.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplySearch(); };
        var header = new StackPanel { Spacing = 8, Margin = new Thickness(24, 16, 24, 12), Children = { titleRow, subtitle, search } };

        // One wrapping row: the count, the auto-refresh button and every filter. A narrow pane moves what does not fit to the next line, so no two controls overlap or clip.
        count.VerticalAlignment = VerticalAlignment.Center; count.Margin = new Thickness(0, 0, 12, 0);
        refreshButton.VerticalAlignment = VerticalAlignment.Center;
        tableHead.Children.Add(count); tableHead.Children.Add(refreshButton);
        var headBorder = new Border { Background = Ui.Header, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = tableHead };

        var list = new ItemsControl
        {
            Name = "ForgeRuns",
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = Rows()
        };
        scroll.SizeChanged += (_, e) =>
        {
            if (narrow == e.NewSize.Width < WideRow) return;
            narrow = !narrow;
            list.ItemTemplate = Rows();
        };
        scroll.Content = list;
        scroll.ScrollChanged += (_, _) => MaybeMore();
        fix = new(context, site, workspace, () => _ = ReloadAsync()) { HorizontalAlignment = HorizontalAlignment.Center };
        var listArea = new Grid { Children = { scroll, new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { centre, fix } } } };
        var table = new Grid { RowDefinitions = new("Auto,*") };
        table.Children.Add(headBorder); Grid.SetRow(listArea, 1); table.Children.Add(listArea);
        var frame = new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ClipToBounds = true, Margin = new Thickness(24, 0, 24, 16), Child = table };

        var main = new Grid { RowDefinitions = new("Auto,*"), Name = "ForgeRunsMain" };
        main.Children.Add(header); Grid.SetRow(frame, 1); main.Children.Add(frame);
        var root = new Grid { ColumnDefinitions = new("Auto,*") };
        var side = new Grid { Children = { sidebar, collapsed }, IsVisible = site.Forge.Capabilities.RunGroups };
        root.Children.Add(side); Grid.SetColumn(main, 1); root.Children.Add(main);
        // A narrow pane gives the table all its width: the Workflow filter still picks a workflow.
        root.SizeChanged += (_, e) => side.IsVisible = site.Forge.Capabilities.RunGroups && e.NewSize.Width >= SidebarMinWidth;
        freshness = new(root, () => { if (!busy) _ = PollAsync(); }, ForgeWebLink.Key(site, workspace, ForgeMethods.Runs), site) { Fix = new(context, site, workspace, () => _ = ReloadAsync()) };
        Child = freshness;
        UpdateRefreshButton();

        poll.Tick += (_, _) => { if (!busy) _ = PollAsync(); };
        AttachedToVisualTree += (_, _) => { lifetime = new(); StartPolling(); revision = null; _ = ReloadAsync(); };
        DetachedFromVisualTree += (_, _) => { poll.Stop(); lifetime?.Cancel(); generation++; };
    }

    /// <summary>Where avatar bytes come from: the host. Checks replace it.</summary>
    internal Func<string, Task<byte[]?>>? AvatarSource { get; set; }

    internal ObservableCollection<object> Items => items;

    internal int RunCount => items.Count(item => item is ForgeRun);

    internal ScrollViewer Scroller => scroll;

    internal Action<ForgeRun>? RunOpened { get; set; }

    internal string Filter(string key) => filters.GetValueOrDefault(key, "");

    private void StartPolling()
    {
        poll.Stop();
        if (refreshSeconds <= 0) return;
        poll.Interval = TimeSpan.FromSeconds(refreshSeconds);
        poll.Start();
    }

    internal void SetAutoRefresh(int seconds) { refreshSeconds = seconds; UpdateRefreshButton(); if (lifetime is not null) StartPolling(); }

    internal bool Polling => poll.IsEnabled;

    private void UpdateRefreshButton()
    {
        refreshButton.Content = Ui.Text("Auto-refresh: " + (refreshSeconds > 0 ? refreshSeconds + "s" : "off") + " ▾", Ui.TextBrush, 13);
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(Ui.Menu("30s", () => SetAutoRefresh(30)));
        flyout.Items.Add(Ui.Menu("60s", () => SetAutoRefresh(60)));
        flyout.Items.Add(Ui.Menu("Off", () => SetAutoRefresh(0)));
        refreshButton.Flyout = flyout;
    }

    // Loading

    private ForgeViewParams Request(int page, string? known) =>
        new(workspace, ForgeMethods.Runs, "", [.. filters.Select(f => new ForgeFilterValue(f.Key, f.Value))], PageSize, known) { Page = page, Remote = site.Remote };

    /// <summary>Starts again from page one: after a filter, a workflow or a search changes.</summary>
    internal async Task ReloadAsync()
    {
        var mine = ++generation;
        busy = true;
        items.Clear(); pages = 0; hasMore = false; revision = null;
        scroll.Offset = default;
        centre.Text = "Loading…"; centre.IsVisible = true; fix.Problem = "";
        var view = await FetchAsync(1, null, mine);
        if (view is null) return;
        busy = false;
        freshness.Apply(view.Cached);
        if (view.Problem is not null) { Problem(view.Problem); return; }
        Header(view);
        pages = 1;
        revision = view.Revision;
        foreach (var run in view.Runs) items.Add(run);
        hasMore = view.HasMore;
        SetFooter();
        ShowEmpty();
        Dispatcher.UIThread.Post(MaybeMore, DispatcherPriority.Loaded);
    }

    // The forge pages runs before the words of a search are matched, so a page without a match says nothing about the ones after it.
    private void ShowEmpty()
    {
        centre.IsVisible = items.Count == 0;
        centre.Text = hasMore ? "Searching older runs… " + (pages * PageSize).ToString("N0", CultureInfo.InvariantCulture) + " of " + total.ToString("N0", CultureInfo.InvariantCulture)
            : "No " + site.Forge.Words.RunNoun + " matched your search.";
    }

    private async Task<ForgeView?> FetchAsync(int page, string? known, int mine)
    {
        var token = lifetime?.Token ?? CancellationToken.None;
        ForgeView view;
        try { view = await Task.Run(() => loadView(Request(page, known), token), token); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) { view = new(false, "", "", "", "none", [], [], [], false, "", error.Message); }
        if (mine != generation || token.IsCancellationRequested) return null;
        return view;
    }

    private void Problem(string text)
    {
        items.Clear();
        centre.Text = text; centre.IsVisible = true; fix.Problem = text;
    }

    internal async Task PollAsync()
    {
        var mine = generation;
        busy = true;
        var view = await FetchAsync(1, revision, mine);
        busy = false;
        if (view is not null) freshness.Apply(view.Cached);
        if (view is null || view.Problem is not null) return;
        if (!view.Unchanged)
        {
            revision = view.Revision;
            Header(view);
            MergeHead(view.Runs);
            hasMore = pages * PageSize < total;
            SetFooter();
            ShowEmpty();
        }
        // A page asked for during the poll was skipped.
        MaybeMore();
    }

    internal async Task MoreAsync()
    {
        if (busy || !hasMore || RunCount >= MaxRuns) return;
        var mine = generation;
        busy = true;
        SetFooter(true);
        var view = await FetchAsync(pages + 1, null, mine);
        busy = false;
        if (view is null) return;
        if (view.Problem is not null) { hasMore = false; SetFooter(); if (items.Count == 0) Problem(view.Problem); return; }
        pages++;
        var seen = items.OfType<ForgeRun>().Select(run => run.Id).ToHashSet();
        var at = items.Count > 0 && items[^1] is Footer ? items.Count - 1 : items.Count;
        foreach (var run in view.Runs.Where(run => seen.Add(run.Id)).Take(MaxRuns - RunCount)) items.Insert(at++, run);
        hasMore = view.HasMore;
        SetFooter();
        ShowEmpty();
        Dispatcher.UIThread.Post(MaybeMore, DispatcherPriority.Loaded);
    }

    private void MaybeMore()
    {
        if (busy || !hasMore || RunCount >= MaxRuns) return;
        if (items.Count == 0) { _ = MoreAsync(); return; }
        var left = scroll.Extent.Height - scroll.Offset.Y - scroll.Viewport.Height;
        if (scroll.Viewport.Height > 0 && scroll.Extent.Height > 0 && left < 400) _ = MoreAsync();
    }

    private void SetFooter(bool loading = false)
    {
        var had = items.Count > 0 && items[^1] is Footer;
        var capped = RunCount >= MaxRuns && total > RunCount;
        Footer? want = items.Count == 0 ? null : loading ? new("Loading more…") : capped ? new("Showing the latest " + MaxRuns + " runs. Refine the search to see others.") : hasMore ? new("") : null;
        if (had && want is not null) { if (!Equals(items[^1], want)) items[^1] = want; return; }
        if (had) items.RemoveAt(items.Count - 1);
        else if (want is not null) items.Add(want);
    }

    private void Header(ForgeView view)
    {
        total = view.Total;
        repoUrl = view.RepoUrl.Length > 0 ? view.RepoUrl : repoUrl;
        freshness.Url = repoUrl.Length > 0 ? site.PageUrl(site.RepoOf(repoUrl), ForgeMethods.Runs) : "";
        ForgeLink[] open = [.. view.Links.Where(link => site.Allows(link.Url))];
        if (open.Length > 0 && !open.SequenceEqual(links)) { links = open; BuildSidebar(); }
        if (view.NewGroupUrl.Length > 0) newGroupUrl = view.NewGroupUrl;
        // Some forges have groups but no page to add one.
        newGroup.IsVisible = site.Allows(newGroupUrl);
        title.Text = view.Title;
        subtitle.Text = view.Subtitle;
        count.Text = view.Summary;
        if (view.Groups.Count > 0 && !view.Groups.SequenceEqual(workflows)) { workflows = view.Groups; BuildSidebar(); }
        foreach (var chip in chips) tableHead.Children.Remove(chip);
        chips.Clear();
        foreach (var filter in view.Filters) { var chip = Dropdown(filter); chip.VerticalAlignment = VerticalAlignment.Center; chips.Add(chip); tableHead.Children.Add(chip); }
    }

    /// <summary>Applies a poll's page one: a run that did not change keeps its row, a changed one is replaced, a new one is inserted.</summary>
    internal void MergeHead(IReadOnlyList<ForgeRun> fresh)
    {
        var k = 0;
        foreach (var run in fresh)
        {
            if (k < items.Count && items[k] is ForgeRun at && at.Id == run.Id) { if (at != run) items[k] = run; k++; continue; }
            var later = -1;
            for (var i = k + 1; i < items.Count && later < 0; i++)
                if (items[i] is ForgeRun candidate && candidate.Id == run.Id) later = i;
            if (later > 0)
            {
                for (var drop = later - 1; drop >= k; drop--) items.RemoveAt(drop);
                if (items[k] is ForgeRun same && same != run) items[k] = run;
            }
            else items.Insert(k, run);
            k++;
        }
    }

    // Filters and search

    internal void Choose(string key, string value)
    {
        if (value.Length == 0) filters.Remove(key); else filters[key] = value;
        SyncSearch();
        BuildSidebar();
        _ = ReloadAsync();
    }

    /// <summary>Splits a runs search into the forge's qualifiers (<see cref="ForgeDefinition.RunQualifiers"/>) and free text the forge matches itself.</summary>
    internal static (Dictionary<string, string> Qualifiers, string Text) ParseSearch(string text, IReadOnlyList<string> qualifiers)
    {
        var found = new Dictionary<string, string>();
        var free = new List<string>();
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = token.IndexOf(':');
            if (colon > 0 && colon < token.Length - 1 && qualifiers.Contains(token[..colon].ToLowerInvariant())) found[token[..colon].ToLowerInvariant()] = token[(colon + 1)..];
            else free.Add(token);
        }
        return (found, string.Join(' ', free));
    }

    internal void ApplySearch(string text)
    {
        var (found, free) = ParseSearch(text, site.Forge.RunQualifiers);
        foreach (var key in site.Forge.RunQualifiers) filters.Remove(key);
        filters.Remove(ForgeMethods.SearchFilter);
        foreach (var (key, value) in found) filters[key] = value;
        if (free.Length > 0) filters[ForgeMethods.SearchFilter] = free;
        _ = ReloadAsync();
    }

    private void ApplySearch() => ApplySearch(search.Text ?? "");

    private void SyncSearch() =>
        search.Text = string.Join(' ', site.Forge.RunQualifiers.Where(filters.ContainsKey).Select(key => key + ":" + filters[key]).Concat(filters.TryGetValue(ForgeMethods.SearchFilter, out var q) ? [q] : []));

    private Control Dropdown(ForgeFilter filter)
    {
        var value = filter.Key == ForgeMethods.GroupFilter ? filter.Value : filters.GetValueOrDefault(filter.Key, "");
        var button = new Button
        {
            Name = "ForgeChip" + filter.Label,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4),
            Content = Ui.Text(filter.Label + (value.Length > 0 ? ": " + value : "") + " ▾", Ui.TextBrush, 13)
        };
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(Ui.Menu("Clear " + filter.Label.ToLowerInvariant(), () => Choose(filter.Key, "")));
        foreach (var option in filter.Options)
        {
            var item = Ui.Menu(option, () => Choose(filter.Key, option));
            // A chosen actor that no run on the page names still gets a circle, so the entries stay in line.
            if (filter.Key == "actor") ForgeAvatars.Show(item, filter.People.FirstOrDefault(p => p.Login == option) ?? new(option, ""), AvatarSource);
            flyout.Items.Add(item);
        }
        button.Flyout = flyout;
        return button;
    }

    // Sidebar

    private bool Selected(string id) => id.Length == 0
        ? !filters.ContainsKey(ForgeMethods.GroupFilter)
        : workflows.FirstOrDefault(w => w.Id == filters.GetValueOrDefault(ForgeMethods.GroupFilter, "\0") || w.Name == filters.GetValueOrDefault(ForgeMethods.GroupFilter, "\0")) is { } known && known.Id == id;

    private void BuildSidebar()
    {
        sidebarItems.Children.Clear();
        var words = site.Forge.Words;
        sidebarItems.Children.Add(SideItem(words.AllRuns, "ForgeGroupAll", ForgeIcons.PlayCircle, Selected(""), false, () => Choose(ForgeMethods.GroupFilter, "")));
        sidebarItems.Children.Add(new Border { Height = 1, Background = Ui.BorderBrush, Margin = new Thickness(0, 8) });
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 4) };
        label.Children.Add(Ui.Icon(ForgeIcons.NodeTree, Ui.Muted, 16)); label.Children.Add(Ui.Text(char.ToUpperInvariant(words.RunGroup[0]) + words.RunGroup[1..] + "s", Ui.Muted, 13));
        sidebarItems.Children.Add(label);
        foreach (var workflow in workflows)
            sidebarItems.Children.Add(SideItem(workflow.Name, "ForgeGroup" + workflow.Id, null, Selected(workflow.Id), workflow.State != "active", () => Choose(ForgeMethods.GroupFilter, workflow.Id)));

        var management = new StackPanel { Name = "ForgeManagementItems", IsVisible = managementOpen };
        foreach (var link in links)
            management.Children.Add(SideItem(link.Label, "ForgeManagement" + link.Label.Replace(" ", ""), null, false, false, () => site.Open(link.Url)));
        var managementHead = links.Count == 0 ? new Border() : SideItem("Management " + (managementOpen ? "▾" : "▸"), "ForgeManagement", ForgeIcons.Tools, false, false, () => { managementOpen = !managementOpen; BuildSidebar(); });
        var collapse = Ui.Button("Collapse sidebar", () => SetSidebar(false), ForgeIcons.LayoutLeft);
        collapse.Name = "ForgeCollapseSidebar"; collapse.Margin = new Thickness(8); collapse.HorizontalAlignment = HorizontalAlignment.Stretch;
        var bottom = new StackPanel { Margin = new Thickness(8, 0), Children = { new Border { Height = 1, Background = Ui.BorderBrush }, managementHead, management, collapse } };
        if (sidebar.Child is Grid old) old.Children.Clear();
        var grid = new Grid { RowDefinitions = new("*,Auto") };
        grid.Children.Add(sidebarScroll);
        Grid.SetRow(bottom, 1); grid.Children.Add(bottom);
        sidebar.Child = grid;
        collapsed.Child = new Border { Margin = new Thickness(4), VerticalAlignment = VerticalAlignment.Top, Child = Ui.IconButton(ForgeIcons.LayoutLeft, "Expand sidebar", () => SetSidebar(true)) };
    }

    private const double SidebarMinWidth = 560;

    internal void SetSidebar(bool open) { sidebar.IsVisible = open; collapsed.IsVisible = !open; }

    private static Control SideItem(string text, string name, string? icon, bool selected, bool muted, Action click)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*") };
        var bar = new Border { Width = 2, Background = selected ? Ui.Accent : Brushes.Transparent, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 2) };
        var inner = new Grid { ColumnDefinitions = new("Auto,*"), Margin = new Thickness(8, 4) };
        if (icon is not null) { var mark = Ui.Icon(icon, Ui.TextBrush, 16); mark.Margin = new Thickness(0, 0, 8, 0); inner.Children.Add(mark); }
        var label = Ui.Text(text, muted ? Ui.Muted : Ui.TextBrush, 14);
        label.TextTrimming = TextTrimming.CharacterEllipsis; ToolTip.SetTip(label, text);
        Grid.SetColumn(label, 1); inner.Children.Add(label);
        row.Children.Add(bar); Grid.SetColumn(inner, 1); row.Children.Add(inner);
        var border = new Border { Name = name, Child = row, Background = selected ? Ui.Selected : Brushes.Transparent, CornerRadius = new CornerRadius(4), Cursor = new Cursor(StandardCursorType.Hand) };
        border.PointerEntered += (_, _) => { label.TextDecorations = TextDecorations.Underline; label.Foreground = Ui.Accent; };
        border.PointerExited += (_, _) => { label.TextDecorations = null; label.Foreground = muted ? Ui.Muted : Ui.TextBrush; };
        border.PointerPressed += (_, e) => { if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) click(); };
        return border;
    }

    // Rows

    private FuncDataTemplate<object> Rows() => new((item, _) => item switch { ForgeRun run => RunRow(run), Footer footer => FooterRow(footer), _ => null });

    private Control FooterRow(Footer footer)
    {
        var text = Ui.Text(footer.Text, Ui.Muted, 13);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Name = "ForgeRunsFooter", Padding = new Thickness(12), Child = text };
    }

    private Control RunRow(ForgeRun run)
    {
        var grid = new Grid { ColumnDefinitions = new(narrow ? "Auto,*,Auto" : "Auto,*,160,200,Auto"), Margin = new Thickness(16, 12), Name = "ForgeRunGrid" };
        var icon = Ui.Icon(ForgeRuns.Glyph(run.State), ForgeRuns.Tone(run.State), 16);
        icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 12, 0);
        grid.Children.Add(icon);

        var heading = Ui.Text(run.Title.Length > 0 ? run.Title : run.Group, Ui.TextBrush, 16);
        heading.TextWrapping = TextWrapping.Wrap; heading.MaxLines = 2; heading.TextTrimming = TextTrimming.CharacterEllipsis; heading.Name = "ForgeRunTitle";
        heading.Cursor = new Cursor(StandardCursorType.Hand);
        heading.PointerEntered += (_, _) => { heading.TextDecorations = TextDecorations.Underline; heading.Foreground = Ui.Accent; };
        heading.PointerExited += (_, _) => { heading.TextDecorations = null; heading.Foreground = Ui.TextBrush; };
        var meta = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var workflow = Ui.Text(run.Group, Ui.Muted, 12); workflow.FontWeight = FontWeight.SemiBold;
        meta.Children.Add(workflow);
        meta.Children.Add(Ui.Text(" #" + run.Number.ToString(CultureInfo.InvariantCulture) + ": ", Ui.Muted, 12));
        Trigger(meta, run);
        var text = new StackPanel { Children = { heading, meta } };
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        var under = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (narrow) text.Children.Add(under);
        void Side(Control part, int column)
        {
            if (narrow) { part.Margin = new Thickness(0, 0, 12, 0); under.Children.Add(part); }
            else { Grid.SetColumn(part, column); grid.Children.Add(part); }
        }

        if (run.Branch.Length > 0)
        {
            var branch = Ui.Text(run.Branch, Ui.TextBrush, 12); branch.FontFamily = Ui.CodeFont;
            var chip = Ui.Chip(branch); chip.HorizontalAlignment = HorizontalAlignment.Left; chip.VerticalAlignment = VerticalAlignment.Top; chip.MaxWidth = 144; chip.Name = "ForgeRunBranch";
            Side(chip, 2);
        }

        var when = new StackPanel { Spacing = narrow ? 12 : 4, Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical };
        if (ForgeRuns.Started(run.Started, now(), zone) is { Length: > 0 } start)
        {
            var started = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            started.Children.Add(Ui.Icon(ForgeIcons.Calendar, Ui.Muted, 16)); started.Children.Add(Ui.Text(start, Ui.Muted, 12));
            when.Children.Add(started);
        }
        if (run.Duration.Length > 0)
        {
            var took = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            took.Children.Add(Ui.Icon(ForgeIcons.Timer, Ui.Muted, 16)); took.Children.Add(Ui.Text(run.Duration, Ui.Muted, 12));
            when.Children.Add(took);
        }
        Side(when, 3);

        if (run.FileUrl.Length > 0 && site.Allows(run.FileUrl))
        {
            var more = new Button { Name = "ForgeRunMore", Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(4), Content = Ui.Icon(ForgeIcons.MoreHorizontal, Ui.Muted, 16), VerticalAlignment = VerticalAlignment.Top };
            var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
            flyout.Items.Add(Ui.Menu("View " + site.Forge.Words.RunGroup + " file", () => site.Open(run.FileUrl)));
            more.Flyout = flyout;
            Grid.SetColumn(more, narrow ? 2 : 4); grid.Children.Add(more);
        }

        var border = new Border { Name = "ForgeRun" + run.Id, Child = grid, Background = Brushes.Transparent, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Cursor = new Cursor(StandardCursorType.Hand) };
        border.PointerPressed += (_, e) => { if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) OpenRun(run); };
        return border;
    }

    private void Trigger(Panel meta, ForgeRun run)
    {
        void Plain(string text) => meta.Children.Add(Ui.Text(text, Ui.Muted, 12));
        Control Person() => run.ActorUrl.Length > 0 ? ForgeRuns.Link(run.Actor, () => site.Open(run.ActorUrl)) : Ui.Text(run.Actor, Ui.Muted, 12);
        var change = site.Forge.Words.Change;
        switch (run.Trigger)
        {
            case "schedule": Plain("Scheduled"); break;
            case "manual": Plain("Manually run by "); meta.Children.Add(Person()); break;
            case "push" when run.Sha.Length >= 7:
                Plain("Commit ");
                meta.Children.Add(run.CommitUrl.Length > 0 ? ForgeRuns.Link(run.Sha[..7], () => site.Open(run.CommitUrl)) : Ui.Text(run.Sha[..7], Ui.Muted, 12));
                Plain(" pushed by "); meta.Children.Add(Person()); break;
            case "change": Plain(char.ToUpperInvariant(change[0]) + change[1..] + " by "); meta.Children.Add(Person()); break;
            default: Plain(run.Event.Replace('_', ' ') + " by "); meta.Children.Add(Person()); break;
        }
    }

    private void OpenRun(ForgeRun run)
    {
        RunOpened?.Invoke(run);
        if (context is null) return;
        _ = OpenAsync(run);
    }

    private async Task OpenAsync(ForgeRun run)
    {
        try { await context!.OpenDocumentAsync(workspace, site.Forge.Scheme, site.DocumentId("run:" + run.Id), ForgeUI.Title(site, "Run " + run.Title)); }
        catch (Exception error) when (error is not OperationCanceledException) { context!.Notify(PluginNotificationKind.Error, "Couldn't open " + site.Forge.Words.Forge, error.Message); }
    }
}